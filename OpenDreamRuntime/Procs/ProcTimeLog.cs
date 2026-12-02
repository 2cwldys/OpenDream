using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenDreamRuntime.Procs;

/// <summary>
/// Time spent in each proc's own code (the native calls it makes included, the procs it calls excluded) since the
/// last <see cref="Clear"/>. Used by the slow tick log (cvar opendream.slowtick_ms); costs nothing while
/// <see cref="Enabled"/> is false.
/// </summary>
public static class ProcTimeLog {
    public static bool Enabled;

    [ThreadStatic] private static Dictionary<DreamProc, Entry>? _times;
    [ThreadStatic] private static DreamProc? _running;
    [ThreadStatic] private static long _since;

    private struct Entry {
        public long Ticks;
        public int Runs;
    }

    /// <summary>
    /// The thread goes from running one proc's code to another's (or to none): the time since the last switch is
    /// charged to the proc that was running.
    /// </summary>
    public static void Switch(DreamProc? next) {
        var now = Stopwatch.GetTimestamp();

        if (_running != null) {
            _times ??= new();
            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_times, _running, out _);
            entry.Ticks += now - _since;
            entry.Runs++;
        }

        _running = next;
        _since = now;
    }

    /// <summary>Total proc time and the procs that took the most of it, as one line of text.</summary>
    public static string Report(int top) {
        if (_times == null || _times.Count == 0)
            return "no proc ran";

        var total = 0L;
        foreach (var entry in _times.Values)
            total += entry.Ticks;

        var text = new StringBuilder();
        text.Append($"procs {Stopwatch.GetElapsedTime(0, total).TotalMilliseconds:F0} ms in all");
        foreach (var (proc, entry) in _times.OrderByDescending(pair => pair.Value.Ticks).Take(top))
            text.Append($"; {proc} {Stopwatch.GetElapsedTime(0, entry.Ticks).TotalMilliseconds:F0} ms in {entry.Runs} runs");

        return text.ToString();
    }

    public static void Clear() {
        _times?.Clear();
    }
}
