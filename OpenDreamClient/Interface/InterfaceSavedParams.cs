using System.Linq;
using OpenDreamClient.Interface.Controls;
using OpenDreamShared.Interface.Descriptors;
using OpenDreamShared.Interface.DMF;
using Robust.Client.Graphics;
using Robust.Shared.ContentPack;
using Robust.Shared.Utility;

namespace OpenDreamClient.Interface;

/// <summary>
/// The skin's saved-params. BYOND keeps the parameters a control lists there between sessions, per game: a window's
/// size, position and maximized state, a splitter's position, the map's zoom mode. A player who maximizes the game
/// finds it maximized the next time. They are kept in the client's own data folder, one small text file per game.
/// </summary>
internal sealed class InterfaceSavedParams(IResourceManager resourceManager, IClyde clyde, ISawmill sawmill) {
    private static readonly ResPath SaveDirectory = new("/skin_saved");
    private const float CheckSeconds = 2f;

    private ResPath? _file;
    private readonly Dictionary<string, string> _values = new();
    private float _sinceCheck;

    /// <summary>Applies what was saved for this game's skin. Call once its windows and controls exist.</summary>
    /// <param name="manager">The interface whose skin has just been loaded.</param>
    /// <param name="suffix">Added to the file's name: the self-test keeps its own file, away from the player's.</param>
    public void Load(DreamInterfaceManager manager, string suffix = "") {
        _values.Clear();
        _file = null;
        _sinceCheck = 0f;
        if (manager.DefaultWindow == null)
            return;

        _file = SaveDirectory / (GameKey(manager.DefaultWindow) + suffix + ".txt");
        // Nothing saved yet (not even the folder) is the usual first run, and never a reason to fail
        string text;
        try {
            if (!resourceManager.UserData.Exists(_file.Value))
                return;

            text = resourceManager.UserData.ReadAllText(_file.Value);
        } catch (Exception e) {
            sawmill.Warning($"saved-params: could not read {_file}: {e.Message}");
            return;
        }

        var saved = new Dictionary<string, string>();
        foreach (var rawLine in text.Split('\n')) {
            var line = rawLine.Trim();
            var separator = line.IndexOf('=');
            if (separator > 0)
                saved[line[..separator]] = line[(separator + 1)..];
        }

        foreach (var (element, id, parameters) in SavingElements(manager)) {
            // A window: its size first, then where it is, then maximized (so it un-maximizes to that size)
            foreach (var parameter in parameters.OrderBy(ApplyOrder)) {
                if (!saved.TryGetValue(id + "." + parameter, out var value))
                    continue;
                if (!ShouldApply(element, parameter, value))
                    continue;

                try {
                    element.SetProperty(parameter, value, manualWinset: true);
                    _values[id + "." + parameter] = value;
                } catch (Exception e) {
                    sawmill.Warning($"saved-params: could not set {id}.{parameter} to \"{value}\": {e.Message}");
                }
            }
        }
    }

    /// <summary>Writes the file again when a saved parameter has changed. Cheap: it looks every two seconds.</summary>
    public void FrameUpdate(DreamInterfaceManager manager, float deltaSeconds) {
        if (_file == null)
            return;

        _sinceCheck += deltaSeconds;
        if (_sinceCheck < CheckSeconds)
            return;
        _sinceCheck = 0f;

        var current = new Dictionary<string, string>();
        foreach (var (element, id, parameters) in SavingElements(manager)) {
            foreach (var parameter in parameters) {
                if (parameter == "is-minimized")
                    continue; // nobody wants the game to start minimized
                if (!element.TryGetProperty(parameter, out var value))
                    continue;

                current[id + "." + parameter] = value.AsRaw();
            }
        }

        // A maximized or minimized window keeps the size and position it had before
        foreach (var (element, id, _) in SavingElements(manager)) {
            if (element is not ControlWindow)
                continue;

            var held = current.GetValueOrDefault(id + ".is-maximized") == "true" ||
                       (element.TryGetProperty("is-minimized", out var minimized) && minimized.AsRaw() == "true");
            if (!held)
                continue;

            foreach (var parameter in new[] { "size", "pos" }) {
                var key = id + "." + parameter;
                if (_values.TryGetValue(key, out var before))
                    current[key] = before;
                else
                    current.Remove(key);
            }
        }

        if (current.Count == _values.Count && current.All(pair => _values.GetValueOrDefault(pair.Key) == pair.Value))
            return;

        _values.Clear();
        foreach (var pair in current)
            _values[pair.Key] = pair.Value;

        try {
            resourceManager.UserData.CreateDir(SaveDirectory);
            resourceManager.UserData.WriteAllText(_file.Value,
                string.Join("\n", current.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value)) + "\n");
        } catch (Exception e) {
            sawmill.Warning($"saved-params: could not write {_file}: {e.Message}");
        }
    }

    /// <summary>Every window and control whose skin entry lists saved-params, with its full id and the list.</summary>
    private static IEnumerable<(InterfaceElement Element, string Id, string[] Parameters)> SavingElements(DreamInterfaceManager manager) {
        foreach (var window in manager.Windows.Values) {
            if (!window.WindowDescriptor.IsPane.Value && SavedList(window.ElementDescriptor) is { } windowParameters)
                yield return (window, window.Id.AsRaw(), windowParameters);

            foreach (var control in window.ChildControls) {
                if (SavedList(control.ElementDescriptor) is { } controlParameters)
                    yield return (control, window.Id.AsRaw() + "." + control.Id.AsRaw(), controlParameters);
            }
        }
    }

    private static string[]? SavedList(ElementDescriptor descriptor) {
        if (descriptor is not ControlDescriptor control)
            return null;

        var list = control.SavedParams.AsRaw();
        if (string.IsNullOrWhiteSpace(list))
            return null;

        var parameters = list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parameters.Length == 0 ? null : parameters;
    }

    private static int ApplyOrder(string parameter) => parameter switch {
        "size" => 0,
        "pos" => 1,
        "is-maximized" => 3,
        _ => 2
    };

    /// <summary>
    /// A window is never put back where no screen is (a monitor that has gone) and never started minimized.
    /// </summary>
    private bool ShouldApply(InterfaceElement element, string parameter, string value) {
        if (element is not ControlWindow)
            return true;

        switch (parameter) {
            case "is-minimized":
                return false;
            case "size": {
                var size = new DMFPropertySize(value);
                return size.X >= 320 && size.Y >= 240;
            }
            case "pos": {
                var pos = new DMFPropertyPos(value);
                int width = 0, height = 0;
                foreach (var monitor in clyde.EnumerateMonitors()) {
                    width += monitor.Size.X;
                    height = Math.Max(height, monitor.Size.Y);
                }

                // Monitors are taken to sit side by side from the left; a spot outside them is not restored
                return pos.X >= -16 && pos.Y >= -16 && pos.X < width - 100 && pos.Y < height - 100;
            }
            default:
                return true;
        }
    }

    /// <summary>The game's name as a file name: the main window's title, letters and digits only.</summary>
    private static string GameKey(ControlWindow mainWindow) {
        var title = mainWindow.WindowDescriptor.Title.AsRaw() ?? string.Empty;
        var key = new System.Text.StringBuilder(title.Length);
        foreach (var character in title) {
            if (character is >= 'a' and <= 'z' or >= '0' and <= '9')
                key.Append(character);
            else if (character is >= 'A' and <= 'Z')
                key.Append((char)(character + 32));
            else if (key.Length > 0 && key[^1] != '_')
                key.Append('_');
        }

        var name = key.ToString().Trim('_');
        return name.Length == 0 ? "game" : name;
    }
}
