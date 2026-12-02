using Robust.Shared.Configuration;

namespace OpenDreamClient.Interface;

[CVarDefs]
public abstract class InterfaceSelfTestCVars {
    /// <summary>
    /// Steps for the interface self-test, separated by '|': a command to run as if typed or bound to a key
    /// (".say"), "state" to log the interface state, or "quit". Empty (the default) runs nothing.
    /// They start 20 seconds after the interface has loaded and run 3 seconds apart; results go to the log.
    /// </summary>
    public static readonly CVarDef<string> SelfTest =
        CVarDef.Create("opendream.selftest", string.Empty, CVar.CLIENTONLY);
}
