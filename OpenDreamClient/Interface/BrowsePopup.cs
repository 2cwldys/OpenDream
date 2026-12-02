using OpenDreamClient.Interface.Controls;
using OpenDreamShared.Interface.Descriptors;
using OpenDreamShared.Interface.DMF;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;

namespace OpenDreamClient.Interface;

internal sealed class BrowsePopup {
    public event Action? Closed;

    public readonly ControlBrowser Browser;
    public readonly ControlWindow WindowElement;

    private readonly OSWindow _window;

    public BrowsePopup(
        string name,
        Vector2i size,
        IClydeWindow ownerWindow,
        IReadOnlyDictionary<string, string>? windowProperties = null) {
        WindowDescriptor popupWindowDescriptor = new WindowDescriptor(name,
            new() {
                new ControlDescriptorBrowser {
                    Id = new DMFPropertyString("browser"),
                    Size = new DMFPropertySize(size),
                    Anchor1 = new DMFPropertyPos(0, 0),
                    Anchor2 = new DMFPropertyPos(100, 100)
                }
            }) {
                Size = new DMFPropertySize(size)
            };

        // browse()'s window options (no title bar and so on) before the window is made
        if (windowProperties != null) {
            if (windowProperties.TryGetValue("titlebar", out var titleBar))
                popupWindowDescriptor.TitleBar = new DMFPropertyBool(titleBar);
            if (windowProperties.TryGetValue("can-resize", out var canResize))
                popupWindowDescriptor.CanResize = new DMFPropertyBool(canResize);
            if (windowProperties.TryGetValue("can-minimize", out var canMinimize))
                popupWindowDescriptor.CanMinimize = new DMFPropertyBool(canMinimize);
            if (windowProperties.TryGetValue("can-close", out var canClose))
                popupWindowDescriptor.CanClose = new DMFPropertyBool(canClose);
        }

        WindowElement = new ControlWindow(popupWindowDescriptor);
        WindowElement.CreateChildControls();

        _window = WindowElement.CreateWindow();
        _window.StartupLocation = WindowStartupLocation.CenterOwner;
        _window.Owner = ownerWindow;
        _window.Closed += OnWindowClosed;

        Browser = (ControlBrowser)WindowElement.ChildControls[0];
    }

    public void Open() {
        _window.Show();
        // _window.Focus();
    }

    public void Close() {
        _window.Close();
    }

    private void OnWindowClosed() {
        Closed?.Invoke();
    }
}
