using System.IO;
using System.Text.Json;
using DMCompiler.Bytecode;
using DMCompiler.Json;
using DMCompiler.Compiler;
using OpenDreamRuntime.Map;
using OpenDreamRuntime.Objects;
using OpenDreamRuntime.Objects.Types;
using OpenDreamRuntime.Procs;
using OpenDreamRuntime.Procs.Native;
using OpenDreamRuntime.Resources;
using OpenDreamShared;
using OpenDreamShared.Dream;
using Robust.Server;
using Robust.Server.Player;
using Robust.Shared.Asynchronous;
using Robust.Shared.Timing;
using System.Diagnostics.CodeAnalysis;

namespace OpenDreamRuntime;

public sealed partial class DreamManager {
    /// <summary>
    /// The DM world object.
    /// </summary>
    public DreamObjectWorld WorldInstance { get; set; }
    public Exception? LastDMException { get; set; }

    public event EventHandler<Exception>? OnException;

    // Global state that may not really (really really) belong here
    public DreamValue[] Globals { get; set; } = Array.Empty<DreamValue>();
    public List<string> GlobalNames { get; private set; } = new();
    public HashSet<DreamObject> Clients { get; } = new();

    public Random Random { get; set; } = new();
    public DreamProc ImageConstructor, ImageFactoryProc;
    public int ListPoolThreshold, ListPoolSize;
    public Dictionary<WarningCode, ErrorLevel> OptionalErrors { get; private set; } = new();
    public bool Initialized { get; private set; }
    public GameTick InitializedTick { get; private set; }
    public bool IsShutDown { get; private set; }

    /// <summary>
    /// A millisecond count of when the current tick started.
    /// Set to Environment.TickCount64 at the beginning of every tick.
    /// </summary>
    public long CurrentTickStart { get; private set; }

    /// <summary>How long DM ran in the last tick (procs, world.Tick(), map and stat updates).</summary>
    public TimeSpan LastDmDuration { get; private set; }

    private ISawmill _sawmill = default!;

    // The slow tick log (cvar opendream.slowtick_ms): the last Update's start, and the GC state at that moment
    private ISawmill _slowTickSawmill = default!;
    private int _slowTickMs;
    private long _lastUpdateStart;
    private TimeSpan _lastGcPause;
    private int _lastGcCount;
    private TimeSpan _lastInputTime, _lastFrameUpdateTime;

    // The slow tick log's summary of the last minute
    private long _summaryStart;
    private int _summaryTicks, _summarySlowGaps;
    private TimeSpan _summaryLongestGap, _summaryLongestGcPause, _summaryGcPauseAtStart;
    private int _summaryGen0AtStart, _summaryGen1AtStart, _summaryGen2AtStart;
    private int _summaryDrops;
    private bool? _worldTickOverridden;
    private TimeSpan _lastFrameStart;
    private TimeSpan _summaryDropped;

    [Dependency] private AtomManager _atomManager = default!;
    [Dependency] private DreamRefManager _refManager = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IDreamMapManager _dreamMapManager = default!;
    [Dependency] private ProcScheduler _procScheduler = default!;
    [Dependency] private DreamResourceManager _dreamResourceManager = default!;
    [Dependency] private ITaskManager _taskManager = default!;
    [Dependency] private IGameTiming _gameTiming = default!;
    [Dependency] private DreamObjectTree _objectTree = default!;
    [Dependency] private IEntityManager _entityManager = default!;
    [Dependency] private IBaseServer _baseServer = default!;

    //TODO This arg is awful and temporary until RT supports cvar overrides in unit tests
    public void PreInitialize(string? jsonPath) {
        _sawmill = Logger.GetSawmill("opendream");
        ListPoolThreshold = _config.GetCVar(OpenDreamCVars.ListPoolThreshold);
        ListPoolSize = _config.GetCVar(OpenDreamCVars.ListPoolSize);
        _slowTickSawmill = Logger.GetSawmill("opendream.slowtick");
        _config.OnValueChanged(OpenDreamCVars.ExtLogThread, value => ExtLogWriter.Enabled = value, true);
        _config.OnValueChanged(OpenDreamCVars.SlowTickMs, value => {
            _slowTickMs = value;
            _lastUpdateStart = 0;
            _summaryStart = 0;
            ProcTimeLog.Enabled = value > 0;
            ProcTimeLog.Clear();
        }, true);
        _config.OnValueChanged(OpenDreamCVars.CatchUpTicks, value => _baseServer.MaxQueuedTicks = value, true);
        _config.OnValueChanged(OpenDreamCVars.CatchUpBudgetMs,
            value => _baseServer.CatchUpBudget = TimeSpan.FromMilliseconds(Math.Max(0, value)), true);
        _config.OnValueChanged(OpenDreamCVars.CatchUpSkipSends, value => _baseServer.SkipStateSendWhileCatchingUp = value, true);
        _baseServer.TickDebtDropped += OnTickDebtDropped;
        _config.OnValueChanged(OpenDreamCVars.GcLowLatency, value => {
            System.Runtime.GCSettings.LatencyMode = value
                ? System.Runtime.GCLatencyMode.SustainedLowLatency
                : System.Runtime.GCLatencyMode.Interactive;
        }, true);
        ByondApi.ByondApi.Initialize(this, _refManager, _atomManager, _dreamMapManager, _objectTree);

        InitializeConnectionManager();
        _dreamResourceManager.PreInitialize();

        if (!LoadJson(jsonPath)) {
            _taskManager.RunOnMainThread(() => { IoCManager.Resolve<IBaseServer>().Shutdown("Error while loading the compiled json. The opendream.json_path CVar may be empty, or points to a file that doesn't exist"); });
        }
    }

    public void StartWorld() {
        using (Profiler.BeginZone("StartWorld", color: (uint)Color.OrangeRed.ToArgb())) {
            // It is now OK to call user code, like /New procs.
            Initialized = true;
            InitializedTick = _gameTiming.CurTick;
            CurrentTickStart = System.Diagnostics.Stopwatch.GetTimestamp();

            // Call global <init> with waitfor=FALSE
            _objectTree.GlobalInitProc?.Spawn(WorldInstance, new()).Dispose();

            // Call New() on all /area and /turf that exist, each with waitfor=FALSE separately. If <global init> created any /area, call New a SECOND TIME
            // new() up /objs and /mobs from compiled-in maps [order: (1,1) then (2,1) then (1,2) then (2,2)]
            _dreamMapManager.InitializeAtoms();

            // Call world.New()
            WorldInstance.SpawnProc("New").Dispose();
        }
    }

    public void Shutdown() {
        WorldInstance.DecRef();
        WorldInstance.Delete();
        WorldInstance = null!;

        ShutdownConnectionManager();
        Initialized = false;
        IsShutDown = true;
    }

    public void Update() {
        if (!Initialized)
            return;

        using (Profiler.BeginZone("Tick", color: (uint)Color.OrangeRed.ToArgb())) {
            // The engine's tick began before this (network input, timers): tick_usage counts from there
            var dmStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_slowTickMs > 0)
                LogSlowTick(dmStart);
            var engineTickStart = _baseServer.TickStartTimestamp;
            CurrentTickStart = engineTickStart != 0 && engineTickStart <= dmStart ? engineTickStart : dmStart;

            // The first tick of a loop pass also counts that pass's network input (Topic and input() replies run
            // there), as BYOND counts client input in its tick; catch-up ticks after it count from their own start
            var frameStart = _gameTiming.FrameStartTime;
            if (frameStart != _lastFrameStart) {
                _lastFrameStart = frameStart;
                var sinceFrameStart = _gameTiming.RealTime - frameStart;
                var frameStartTimestamp = dmStart - (long)(sinceFrameStart.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
                if (frameStartTimestamp > 0 && frameStartTimestamp < CurrentTickStart)
                    CurrentTickStart = frameStartTimestamp;
            }

            using (Profiler.BeginZone("DM Execution", color: (uint)Color.LightPink.ToArgb()))
                _procScheduler.Process();

            // The default world.Tick() is empty: spawned only when the game overrides it
            _worldTickOverridden ??= WorldInstance.ObjectDefinition.TryGetProc("Tick", out var tickProc) && tickProc.SuperProc != null;
            if (_worldTickOverridden.Value) {
                using (Profiler.BeginZone("World/Tick()", color: (uint)Color.IndianRed.ToArgb())) {
                    WorldInstance.SpawnProc("Tick").Dispose();
                }
            }

            using (Profiler.BeginZone("Map Update", color: (uint)Color.LightPink.ToArgb())) {
                UpdateStat();
                _dreamMapManager.UpdateTiles();
            }

            using (Profiler.BeginZone("ByondApi Thread Syncs & Temp Refs"))
                ByondApi.ByondApi.Update();

            using (Profiler.BeginZone("Disk IO", color: (uint)Color.LightPink.ToArgb()))
                DreamObjectSavefile.FlushAllUpdates();

            WorldInstance.Cpu = WorldInstance.TickUsage;
            LastDmDuration = System.Diagnostics.Stopwatch.GetElapsedTime(dmStart);
        }

        Profiler.EmitFrameMark();
    }

    /// <summary>
    /// The slow tick log: when this Update starts long after the last one did, says how long the gap was, how much
    /// of it the last tick, its DM part and the garbage collector took, and which procs ran longest in it.
    /// </summary>
    private void LogSlowTick(long now) {
        var gcPause = GC.GetTotalPauseDuration();
        var gcCount = GC.CollectionCount(0);

        if (_lastUpdateStart != 0) {
            var gap = System.Diagnostics.Stopwatch.GetElapsedTime(_lastUpdateStart, now);
            if (gap.TotalMilliseconds >= _slowTickMs) {
                _summarySlowGaps++;
                _slowTickSawmill.Info(
                    $"{gap.TotalMilliseconds:F0} ms between ticks: last tick {_baseServer.LastTickDuration.TotalMilliseconds:F0} ms, " +
                    $"its DM part {LastDmDuration.TotalMilliseconds:F0} ms, garbage collector {(gcPause - _lastGcPause).TotalMilliseconds:F0} ms " +
                    $"in {gcCount - _lastGcCount} runs{DescribeLastGc(gcCount - _lastGcCount)}; " +
                    $"network input {(_baseServer.TotalInputTime - _lastInputTime).TotalMilliseconds:F0} ms, " +
                    $"frame updates {(_baseServer.TotalFrameUpdateTime - _lastFrameUpdateTime).TotalMilliseconds:F0} ms; {ProcTimeLog.Report(6)}");
            }

            _summaryTicks++;
            if (gap > _summaryLongestGap)
                _summaryLongestGap = gap;
            if (gcPause - _lastGcPause > _summaryLongestGcPause)
                _summaryLongestGcPause = gcPause - _lastGcPause;
        }

        if (_summaryStart == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(_summaryStart, now).TotalSeconds >= 60) {
            if (_summaryStart != 0) {
                var memory = GC.GetGCMemoryInfo();
                _slowTickSawmill.Info(
                    $"last minute: {_summaryTicks} ticks, {_summarySlowGaps} slow gaps, longest gap {_summaryLongestGap.TotalMilliseconds:F0} ms; " +
                    $"garbage collector runs gen0 {GC.CollectionCount(0) - _summaryGen0AtStart} gen1 {GC.CollectionCount(1) - _summaryGen1AtStart} " +
                    $"gen2 {GC.CollectionCount(2) - _summaryGen2AtStart}, paused {(gcPause - _summaryGcPauseAtStart).TotalMilliseconds:F0} ms in all, " +
                    $"longest in one tick {_summaryLongestGcPause.TotalMilliseconds:F0} ms; heap {memory.HeapSizeBytes / 1048576} MB, " +
                    $"committed {memory.TotalCommittedBytes / 1048576} MB; dropped ticks {_summaryDrops} times, " +
                    $"{_summaryDropped.TotalMilliseconds:F0} ms in all");
            }

            _summaryStart = now;
            _summaryTicks = 0;
            _summarySlowGaps = 0;
            _summaryLongestGap = TimeSpan.Zero;
            _summaryLongestGcPause = TimeSpan.Zero;
            _summaryGcPauseAtStart = gcPause;
            _summaryGen0AtStart = GC.CollectionCount(0);
            _summaryGen1AtStart = GC.CollectionCount(1);
            _summaryGen2AtStart = GC.CollectionCount(2);
            _summaryDrops = 0;
            _summaryDropped = TimeSpan.Zero;
        }

        ProcTimeLog.Clear();
        _lastUpdateStart = now;
        _lastGcPause = gcPause;
        _lastGcCount = gcCount;
        _lastInputTime = _baseServer.TotalInputTime;
        _lastFrameUpdateTime = _baseServer.TotalFrameUpdateTime;
    }

    /// <summary>
    /// The main loop gave up queued tick time: it fell further behind than catching up allows, and the next tick
    /// starts late. Counted for the slow tick log's minute summary; a drop as long as a slow gap gets its own line.
    /// </summary>
    private void OnTickDebtDropped(TimeSpan dropped) {
        if (_slowTickMs <= 0)
            return;

        _summaryDrops++;
        _summaryDropped += dropped;
        if (dropped.TotalMilliseconds >= _slowTickMs)
            _slowTickSawmill.Info($"behind by more than catching up allows: dropped {dropped.TotalMilliseconds:F0} ms of ticks");
    }

    /// <summary>For the slow tick log: the last garbage collection's generation, kind and promoted size.</summary>
    private static string DescribeLastGc(int runs) {
        if (runs <= 0)
            return string.Empty;

        var last = GC.GetGCMemoryInfo(GCKind.Any);
        return $" (last: gen{last.Generation}{(last.Concurrent ? " background" : "")}{(last.Compacted ? " compacting" : "")}, " +
               $"{last.PromotedBytes / 1048576} MB promoted)";
    }

    public bool TryGetGlobalProc(string name, [NotNullWhen(true)] out DreamProc? proc) {
        return _objectTree.TryGetGlobalProc(name, out proc);
    }

    public bool LoadJson(string? jsonPath) {
        if (string.IsNullOrEmpty(jsonPath) || !File.Exists(jsonPath))
            return false;

        string jsonSource = File.ReadAllText(jsonPath);
        DreamCompiledJson? json = JsonSerializer.Deserialize<DreamCompiledJson>(jsonSource);
        if (json == null)
            return false;

        if (!json.Metadata.Version.Equals(OpcodeVerifier.GetOpcodesHash())) {
            _sawmill.Error("Compiler opcode version does not match the runtime version!");
        }

        OptionalErrors = json.OptionalErrors;

        var rootPath = Path.GetFullPath(Path.GetDirectoryName(jsonPath)!);
        var resources = json.Resources ?? Array.Empty<string>();
        _dreamResourceManager.Initialize(rootPath, resources, json.Interface);

        _refManager.Initialize();
        _objectTree.LoadJson(json);
        DreamProcNative.SetupNativeProcs(_objectTree);
        ImageConstructor = _objectTree.Image.ObjectDefinition.GetProc("New");
        _objectTree.TryGetGlobalProc("image", out ImageFactoryProc!);

        _dreamMapManager.Initialize();
        WorldInstance = new DreamObjectWorld(_objectTree.World.ObjectDefinition);

        // Call /world/<init>. This is an IMPLEMENTATION DETAIL and non-DMStandard should NOT be run here.
        WorldInstance.InitSpawn(new());

        if (json.Globals is { } jsonGlobals) {
            Globals = new DreamValue[jsonGlobals.GlobalCount];
            GlobalNames = jsonGlobals.Names;

            for (int i = 0; i < jsonGlobals.GlobalCount; i++) {
                var globalJson = jsonGlobals.Globals.GetValueOrDefault(i, null);
                using var globalValue = _objectTree.GetDreamValueFromJsonElement(globalJson);

                SetGlobal(i, globalValue);
            }
        }

        _dreamMapManager.LoadMaps(json.Maps);
        return true;
    }

    public void WriteWorldLog(string message, LogLevel level = LogLevel.Info, string sawmill = "world.log") {
        using var worldLog = WorldInstance.GetVariable("log");
        if (!worldLog.TryGetValueAsDreamResource(out var logRsc)) {
            logRsc = new ConsoleOutputResource();
            WorldInstance.SetVariableValue("log", new DreamValue(logRsc));
            _sawmill.Log(LogLevel.Error, $"Failed to write to the world log, falling back to console output. Original log message follows: [{LogMessage.LogLevelToName(level)}] world.log: {message}");
        }

        if (logRsc is ConsoleOutputResource consoleOut) { // Output() on ConsoleOutputResource uses LogLevel.Info
            consoleOut.WriteConsole(level, sawmill, message);
        } else {
            logRsc.Output(new DreamValue($"[{LogMessage.LogLevelToName(level)}] {sawmill}: {message}"));

            if (_config.GetCVar(OpenDreamCVars.AlwaysShowExceptions)) {
                Logger.GetSawmill(sawmill).Log(level, message);
            }
        }
    }

    public DreamObject? GetFromClientReference(DreamConnection connection, ClientObjectReference reference) {
        switch (reference.Type) {
            case ClientObjectReference.RefType.Client:
                return connection.Client;
            case ClientObjectReference.RefType.Entity:
                _atomManager.TryGetMovableFromEntity(_entityManager.GetEntity(reference.Entity), out var atom);
                return atom;
            case ClientObjectReference.RefType.Turf:
                _dreamMapManager.TryGetTurfAt((reference.TurfX, reference.TurfY), reference.TurfZ, out var turf);
                return turf;
        }

        return null;
    }

    public ClientObjectReference GetClientReference(DreamObjectAtom atom) {
        if (atom is DreamObjectMovable movable) {
            return new(_entityManager.GetNetEntity(movable.Entity));
        } else if (atom is DreamObjectTurf turf) {
            return new((turf.X, turf.Y), turf.Z);
        } else {
            throw new NotImplementedException($"Cannot create a client reference for {atom}");
        }
    }

    public void HandleException(Exception e, string msg = "", string file = "", int line = 0, bool inWorldError = false) {
        if (string.IsNullOrEmpty(msg)) { // Just print the C# exception if we don't override the message
            msg = e.Message;
        }

        LastDMException = e;
        OnException?.Invoke(this, e);

        // Invoke world.Error()
        var obj = CreateException(e, file, line);
        obj.Desc = new DreamValue(msg);
        if (!inWorldError) // if an error occurs in /world/Error(), don't call it again
            WorldInstance.SpawnProc("Error", usr: null, new DreamValue(obj)).Dispose();
        else {
            _sawmill.Error("CRITICAL: An error occurred in /world/Error()");
            WriteWorldLog(msg);
        }

        obj.DecRef();
    }

    // Creates the /exception for a runtime error, without calling New()
    public DreamObjectException CreateException(Exception e, string file, int line) {
        var obj = _objectTree.CreateObject<DreamObjectException>(_objectTree.Exception);
        if (e is DMThrowException throwException)
            obj.Name = throwException.Value;
        else
            obj.Name = new DreamValue(e.Message);
        obj.Line = new DreamValue(line);
        obj.File = new DreamValue(file);
        return obj;
    }

    public void OptionalException<T>(WarningCode code, string exceptionText) where T : Exception {
        if (OptionalErrors.TryGetValue(code, out var level) && level == ErrorLevel.Error) {
            T exception = (T)Activator.CreateInstance(typeof(T), exceptionText)!;
            throw exception;
        }
    }

    public void SetGlobal(int id, DreamValue value) {
        value.IncRef();
        Globals[id].Dispose();
        Globals[id] = value;
    }
}
