using System;
using Robust.Shared.Configuration;

namespace OpenDreamShared;

[CVarDefs]
public abstract class OpenDreamCVars {
    public static readonly CVarDef<string> JsonPath =
        CVarDef.Create("opendream.json_path", string.Empty, CVar.SERVERONLY);

    public static readonly CVarDef<int> DownloadTimeout =
        CVarDef.Create("opendream.download_timeout", 30, CVar.CLIENTONLY);

    public static readonly CVarDef<bool> AlwaysShowExceptions =
        CVarDef.Create("opendream.always_show_exceptions", false, CVar.SERVERONLY);

    public static readonly CVarDef<int> DebugAdapterLaunched =
        CVarDef.Create("opendream.debug_adapter_launched", 0, CVar.SERVERONLY);

    /// <summary>
    /// Older versions of BYOND used Internet Explorer. Set this if you need to spoof the old user agent.
    /// </summary>
    public static readonly CVarDef<bool> SpoofIEUserAgent =
        CVarDef.Create("opendream.spoof_ie_user_agent", false, CVar.CLIENTONLY);

    public static readonly CVarDef<string> WorldParams =
        CVarDef.Create("opendream.world_params", string.Empty, CVar.SERVERONLY);

    public static readonly CVarDef<ushort> TopicPort =
        CVarDef.Create<ushort>("opendream.topic_port", 25567, CVar.SERVERONLY);

    /// <summary>
    /// How large a /list's capacity has to be before it will be held in the list pool
    /// </summary>
    public static readonly CVarDef<int> ListPoolThreshold =
        CVarDef.Create("opendream.list_pool_threshold", 2048, CVar.SERVERONLY);

    /// <summary>
    /// The maximum amount of lists kept in the list pool
    /// </summary>
    public static readonly CVarDef<int> ListPoolSize =
        CVarDef.Create("opendream.list_pool_size", 256, CVar.SERVERONLY);

    /// <summary>
    /// Make a library's log_write calls (rust_g's log files) from a writer thread, so a log line never waits for
    /// the disk on the game thread. Off: the call is made in place, as BYOND does.
    /// </summary>
    public static readonly CVarDef<bool> ExtLogThread =
        CVarDef.Create("opendream.ext_log_thread", true, CVar.SERVERONLY);

    /// <summary>
    /// Log every gap between two server ticks that is at least this many milliseconds long, with the procs that took
    /// the time (sawmill opendream.slowtick). 0 turns it off; while on, every proc run is timed.
    /// </summary>
    public static readonly CVarDef<int> SlowTickMs =
        CVarDef.Create("opendream.slowtick_ms", 0, CVar.SERVERONLY);

    /// <summary>
    /// After a hitch, how many ticks the server may run back to back to catch up (10 = a third of a second at 30
    /// ticks a second). Anything further behind is dropped.
    /// </summary>
    public static readonly CVarDef<int> CatchUpTicks =
        CVarDef.Create("opendream.catchup_ticks", 10, CVar.SERVERONLY);

    /// <summary>
    /// How many milliseconds one burst of catch-up ticks may take. Past that the rest is dropped and the next tick
    /// starts late, as BYOND does when it cannot keep up: game time slows down instead of ticks piling up.
    /// 0: no limit besides opendream.catchup_ticks.
    /// </summary>
    public static readonly CVarDef<int> CatchUpBudgetMs =
        CVarDef.Create("opendream.catchup_budget_ms", 70, CVar.SERVERONLY);

    /// <summary>
    /// While catching up, only the last tick of a burst sends game states to the players (each gets every change
    /// since the last state it acknowledged either way).
    /// </summary>
    public static readonly CVarDef<bool> CatchUpSkipSends =
        CVarDef.Create("opendream.catchup_skip_sends", true, CVar.SERVERONLY);

    /// <summary>
    /// Run the server's garbage collector in sustained low latency mode: full collections run in the background
    /// instead of stopping the game (one such stop took 6 s), unless memory runs short. Off: .NET's default mode.
    /// </summary>
    public static readonly CVarDef<bool> GcLowLatency =
        CVarDef.Create("opendream.gc_low_latency", true, CVar.SERVERONLY);

    /// <summary>
    /// If Tracy should be enabled. ONLY FUNCTIONS IN TOOLS BUILD.
    /// </summary>
    public static readonly CVarDef<bool> TracyEnable =
        CVarDef.Create("opendream.enable_tracy", false, CVar.SERVERONLY);

    /*
    * INFOLINKS
    */

    /// <summary>
    /// Link to Discord server to show in the launcher.
    /// </summary>
    public static readonly CVarDef<string> InfoLinksDiscord =
        CVarDef.Create("infolinks.discord", "", CVar.SERVER | CVar.REPLICATED);

    /// <summary>
    /// Link to forum to show in the launcher.
    /// </summary>
    public static readonly CVarDef<string> InfoLinksForum =
        CVarDef.Create("infolinks.forum", "", CVar.SERVER | CVar.REPLICATED);

    /// <summary>
    /// Link to GitHub page to show in the launcher.
    /// </summary>
    public static readonly CVarDef<string> InfoLinksGithub =
        CVarDef.Create("infolinks.github", "", CVar.SERVER | CVar.REPLICATED);

    /// <summary>
    /// Link to website to show in the launcher.
    /// </summary>
    public static readonly CVarDef<string> InfoLinksWebsite =
        CVarDef.Create("infolinks.website", "", CVar.SERVER | CVar.REPLICATED);

    /// <summary>
    /// Link to wiki to show in the launcher.
    /// </summary>
    public static readonly CVarDef<string> InfoLinksWiki =
        CVarDef.Create("infolinks.wiki", "", CVar.SERVER | CVar.REPLICATED);
}
