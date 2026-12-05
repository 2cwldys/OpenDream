using System.Diagnostics.CodeAnalysis;
using OpenDreamClient.Resources;
using OpenDreamClient.Resources.ResourceTypes;
using OpenDreamShared.Interface.Descriptors;
using OpenDreamShared.Interface.DMF;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace OpenDreamClient.Interface.Controls;

public sealed partial class ControlWindow : InterfaceControl {
    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IUserInterfaceManager _uiMgr = default!;

    private readonly ISawmill _sawmill = Logger.GetSawmill("opendream.window");

    // NOTE: a "window" in BYOND does not necessarily map 1:1 to OS windows.
    // Just like in win32 (which is definitely what this is inspired by let's be real),
    // windows can be embedded into other windows as a way to do nesting.

    public readonly List<InterfaceControl> ChildControls = new();

    public string Title => WindowDescriptor.Title.Value;
    public InterfaceMacroSet Macro => InterfaceManager.MacroSets[WindowDescriptor.Macro.AsRaw()];

    public WindowDescriptor WindowDescriptor => (WindowDescriptor)ElementDescriptor;

    private PanelContainer _menuContainer = default!;
    private LayoutContainer _canvas = default!;

    // The window's own background-color and image (image-mode center, stretch or tile), drawn behind its controls.
    // A real OS window also gets the colour on its root; a pane only has these.
    private PanelContainer _background = default!;
    private TextureRect _backgroundImage = default!;
    private string _loadedImage = string.Empty;

    private (OSWindow? osWindow, IClydeWindow? clydeWindow) _myWindow;

    private string _currentStatus = string.Empty;

    public ControlWindow(WindowDescriptor windowDescriptor) : base(windowDescriptor, null) {
        IoCManager.InjectDependencies(this);
    }

    public IClydeWindow? GetClydeWindow() {
        return _myWindow.osWindow is null ? _myWindow.clydeWindow : _myWindow.osWindow.ClydeWindow;
    }

    protected override void UpdateElementDescriptor() {
        // Don't call base.UpdateElementDescriptor();

        UpdateBackground();

        _menuContainer.RemoveAllChildren();
        if (InterfaceManager.Menus.TryGetValue(WindowDescriptor.Menu.Value, out var menu)) {
            _menuContainer.AddChild(menu.MenuBar);
            _menuContainer.Visible = true;
        } else {
            _menuContainer.Visible = false;
        }

        if(!WindowDescriptor.IsPane.Value)
            UpdateWindowAttributes(_myWindow);

        if (WindowDescriptor.IsDefault.Value) {
            Macro.SetActive();
        }
    }

    /// <summary>
    /// Closes the window if it is a child window. No effect if it is either a default window or a pane
    /// </summary>
    public void CloseChildWindow() {
        if(_myWindow.osWindow is not null)
            _myWindow.osWindow.Close();
    }

    public OSWindow CreateWindow() {
        if(_myWindow.osWindow is not null)
            return _myWindow.osWindow;

        OSWindow window = new();
        if(UIElement.Parent is not null)
            UIElement.Orphan();
        window.Children.Add(UIElement);

        if (ControlDescriptor.Size.X == 0)
            window.SetWidth = window.MaxWidth;
        else
            window.SetWidth = ControlDescriptor.Size.X;
        if (ControlDescriptor.Size.Y == 0)
            window.SetHeight = window.MaxHeight;
        else
            window.SetHeight = ControlDescriptor.Size.Y;

        window.Closing += _ => {
            // A window can have a command set to be run when it's closed
            if (!string.IsNullOrWhiteSpace(WindowDescriptor.OnClose.Value)) {
                InterfaceManager.RunCommand(WindowDescriptor.OnClose.Value);
            }

            _myWindow = (null, _myWindow.clydeWindow);
        };
        window.StartupLocation = WindowStartupLocation.CenterOwner;
        window.Owner = _clyde.MainWindow;
        // titlebar=false: the window has none (tgui windows and FS13's say box draw their own)
        window.WindowStyles = WindowDescriptor.TitleBar.Value ? OSWindowStyles.None : OSWindowStyles.NoTitleBar;
        _appliedTitleBar = WindowDescriptor.TitleBar.Value;
        _appliedCanResize = true; // made resizable; UpdateWindowAttributes applies can-resize=false below

        _myWindow = (window, _myWindow.clydeWindow);
        window.Create();
        if (_pendingPosition is { } position && window.ClydeWindow != null)
            window.ClydeWindow.Position = position;
        _pendingPosition = null;
        UpdateWindowAttributes(_myWindow);
        return window;
    }

    public void RegisterOnClydeWindow(IClydeWindow window) {
        // todo: listen for closed.
        if(_myWindow.osWindow is not null){
            _myWindow.osWindow.Close();
            UIElement.Orphan();
        }

        _myWindow = (null, window);
        UpdateWindowAttributes(_myWindow);
    }

    public void UpdateAnchors() {
        var windowSize = Size;
        if (windowSize.X == 0)
            windowSize.X = _canvas.PixelWidth;
        if (windowSize.Y == 0)
            windowSize.Y = _canvas.PixelHeight;

        for (int i = 0; i < ChildControls.Count; i++) {
            InterfaceControl control = ChildControls[i];
            var element = control.UIElement;
            var elementPos = control.Pos;
            var elementSize = control.Size;

            if (control.Anchor1.HasValue) {
                var anchorTo = control.AnchorPosition;

                // Defaults to anchoring relative to the DMF-defined size
                if (anchorTo.X == 0)
                    anchorTo.X = Size.X;
                if (anchorTo.Y == 0)
                    anchorTo.Y = Size.Y;

                var offset1X = elementPos.X - (anchorTo.X * control.Anchor1.Value.X / 100f);
                var offset1Y = elementPos.Y - (anchorTo.Y * control.Anchor1.Value.Y / 100f);
                var left = (_canvas.Width * control.Anchor1.Value.X / 100) + offset1X;
                var top = (_canvas.Height * control.Anchor1.Value.Y / 100) + offset1Y;
                LayoutContainer.SetMarginLeft(element, Math.Max(left, 0));
                LayoutContainer.SetMarginTop(element, Math.Max(top, 0));

                if (control.Anchor2.HasValue) {
                    if (control.Anchor2.Value.X < control.Anchor1.Value.X ||
                        control.Anchor2.Value.Y < control.Anchor1.Value.Y) {
                        _sawmill.Warning($"Invalid anchor2 value in DMF for element {control.Id}. Ignoring.");
                    } else {
                        var offset2X = (elementPos.X + elementSize.X) -
                                       (anchorTo.X * control.Anchor2.Value.X / 100);
                        var offset2Y = (elementPos.Y + elementSize.Y) -
                                       (anchorTo.Y * control.Anchor2.Value.Y / 100);
                        var width = (_canvas.Width * control.Anchor2.Value.X / 100) + offset2X - left;
                        var height = (_canvas.Height * control.Anchor2.Value.Y / 100) + offset2Y - top;
                        element.SetWidth = Math.Max(width, 0);
                        element.SetHeight = Math.Max(height, 0);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Updates the control's anchoring position to the window's current size.
    /// Also updates other controls' anchoring position if they have a size of 0.
    /// </summary>
    /// <param name="control">The control triggering the anchor update</param>
    public void UpdateAnchorPosition(InterfaceControl control) {
        // The canvas of the size last asked of this window: the window's own layout is behind right after a size
        // winset, and stays behind for as long as the window is hidden. The frame around the canvas (menu, status
        // bar) is the same in a stale layout, so it is taken from there.
        var canvasSize = _canvas.PixelSize;
        if (_requestedSize is { } requested)
            canvasSize = requested - (UIElement.PixelSize - _canvas.PixelSize);
        control.AnchorPosition = canvasSize;

        // Also update the anchor position for anything with a size of 0
        foreach (var child in ChildControls) {
            if (child.UIElement.SetWidth == 0)
                child.AnchorPosition = child.AnchorPosition with {X = canvasSize.X + child.Size.X};
            if (child.UIElement.SetHeight == 0)
                child.AnchorPosition = child.AnchorPosition with {Y = canvasSize.Y + child.Size.Y};
        }

        UpdateAnchors();
    }

    // The size the last size winset asked for, until the window is laid out at it. A control sized after it
    // ("tgui_say.size=462x30;tgui_say.browser.size=462x30") anchors to that size; anchored to the size the window
    // was last laid out at, it came out wider than the window by the difference at the next resize.
    private Vector2i? _requestedSize;

    private void UpdateWindowAttributes((OSWindow? osWindow, IClydeWindow? clydeWindow) windowRoot) {
        // TODO: this would probably be cleaner if an OSWindow for MainWindow was available.
        var (osWindow, clydeWindow) = windowRoot;

        //if our window is null or closed, we need to create a new one. Otherwise we need to update the existing one.
        if(osWindow == null && clydeWindow == null) {
            CreateWindow();
            return; //we return because CreateWindow() calls UpdateWindowAttributes() again.
        }

        if (osWindow != null) osWindow.Title = Title;
        else if (clydeWindow != null) clydeWindow.Title = Title;

        WindowRoot? root = null;
        if (osWindow?.Window != null)
            root = _uiMgr.GetWindowRoot(osWindow.Window);
        else if (clydeWindow != null)
            root = _uiMgr.GetWindowRoot(clydeWindow);

        if (root != null) {
            root.BackgroundColor = (WindowDescriptor.BackgroundColor.Value != Color.Transparent)
                ? WindowDescriptor.BackgroundColor.Value
                : DreamStylesheet.DefaultBackgroundColor;
        }

        if (osWindow != null && osWindow.ClydeWindow != null) {
            osWindow.ClydeWindow.IsVisible = WindowDescriptor.IsVisible.Value;

            // titlebar and can-resize can change after the window exists (browse() options, winset)
            if (_appliedTitleBar != WindowDescriptor.TitleBar.Value) {
                _appliedTitleBar = WindowDescriptor.TitleBar.Value;
                osWindow.ClydeWindow.SetBordered(_appliedTitleBar);
            }

            if (_appliedCanResize != WindowDescriptor.CanResize.Value) {
                _appliedCanResize = WindowDescriptor.CanResize.Value;
                osWindow.ClydeWindow.SetResizable(_appliedCanResize);
            }
        } else if (clydeWindow != null) {
            clydeWindow.IsVisible = WindowDescriptor.IsVisible.Value;
        }

        if (clydeWindow != null && clydeWindow == _clyde.MainWindow) {
            UpdateMainWindowMode();
            UpdateMainWindowMaximized();
        }
    }

    private bool _madeFullscreen;

    // The frame the OS window has now (set when it is created, changed when the descriptor changes)
    private bool _appliedTitleBar = true;
    private bool _appliedCanResize = true;

    /// <summary>
    /// BYOND's pos is where a window's frame starts, title bar included; the engine places the inside of the window.
    /// A popup with a title bar is moved down by the title bar's height (Windows at 100%), so the skin's "pos=281,0"
    /// no longer puts the title bar above the screen. The main window keeps the inside: FS13 docks its say box to it.
    /// </summary>
    private int TitleBarAllowance => WindowDescriptor.TitleBar.Value && !WindowDescriptor.IsDefault.Value ? 31 : 0;

    // A pos winset before the OS window exists, applied when it is created
    private Vector2i? _pendingPosition;

    /// <summary>
    /// The main window without a titlebar and maximized fills the screen with no border, as in BYOND (FS13's Toggle
    /// Fullscreen winsets titlebar=false;is-maximized=true). The engine's borderless desktop fullscreen does that.
    /// Only a fullscreen this window turned on is turned off again, so a player's own setting is left alone.
    /// </summary>
    private void UpdateMainWindowMode() {
        var fullscreen = !WindowDescriptor.TitleBar.Value && WindowDescriptor.IsMaximized.Value;
        if (fullscreen == _madeFullscreen)
            return;

        var cfg = IoCManager.Resolve<Robust.Shared.Configuration.IConfigurationManager>();
        cfg.SetCVar(Robust.Shared.CVars.DisplayWindowMode, (int)(fullscreen ? WindowMode.Fullscreen : WindowMode.Windowed));
        _madeFullscreen = fullscreen;
    }

    private bool _appliedMaximized;

    /// <summary>
    /// is-maximized with the title bar on: an ordinary maximized window. Applied when the parameter changes, so a
    /// window the player maximized or restored by hand is left as they put it.
    /// </summary>
    private void UpdateMainWindowMaximized() {
        var maximized = WindowDescriptor.TitleBar.Value && WindowDescriptor.IsMaximized.Value;
        if (maximized == _appliedMaximized)
            return;

        _appliedMaximized = maximized;
        GetClydeWindow()?.SetMaximized(maximized);
    }

    public void CreateChildControls() {
        foreach (ControlDescriptor controlDescriptor in WindowDescriptor.ControlDescriptors) {
            AddChild(controlDescriptor);
        }
    }

    public override void AddChild(ElementDescriptor descriptor) {
        if (descriptor is not ControlDescriptor controlDescriptor)
            throw new Exception($"Attempted to add {descriptor} to a window, but it was not a control");
        if (controlDescriptor is WindowDescriptor)
            throw new Exception("Cannot add a window to a window");

        InterfaceControl control = controlDescriptor switch {
            ControlDescriptorChild => new ControlChild(controlDescriptor, this),
            ControlDescriptorInput => new ControlInput(controlDescriptor, this),
            ControlDescriptorButton => new ControlButton(controlDescriptor, this),
            ControlDescriptorOutput => new ControlOutput(controlDescriptor, this),
            ControlDescriptorInfo => new ControlInfo(controlDescriptor, this),
            ControlDescriptorMap => new ControlMap(controlDescriptor, this),
            ControlDescriptorBrowser => new ControlBrowser(controlDescriptor, this),
            ControlDescriptorLabel => new ControlLabel(controlDescriptor, this),
            ControlDescriptorGrid => new ControlGrid(controlDescriptor, this),
            ControlDescriptorTab => new ControlTab(controlDescriptor, this),
            ControlDescriptorBar => new ControlBar(controlDescriptor, this),
            _ => throw new Exception($"Invalid descriptor {controlDescriptor.GetType()}")
        };

        // Can't have out-of-order components, so make sure they're ordered properly
        if (ChildControls.Count > 0) {
            var prevPos = ChildControls[^1].Pos;
            var curPos = control.Pos;
            if (prevPos.X <= curPos.X && prevPos.Y <= curPos.Y)
                ChildControls.Add(control);
            else {
                _sawmill.Warning(
                    $"Out of order component {control.Id}. Elements should be defined in order of position. Attempting to fix automatically.");

                int i = 0;
                while (i < ChildControls.Count) {
                    prevPos = ChildControls[i].Pos;
                    if (prevPos.X <= curPos.X && prevPos.Y <= curPos.Y)
                        i++;
                    else
                        break;
                }

                ChildControls.Insert(i, control);
            }
        } else
            ChildControls.Add(control);

        _canvas.Children.Add(control.UIElement);
    }

    private void UpdateBackground() {
        var color = WindowDescriptor.BackgroundColor.Value;
        _background.PanelOverride = new StyleBoxFlat(color != Color.Transparent ? color : Color.Transparent);

        _backgroundImage.Stretch = WindowDescriptor.ImageMode.Value switch {
            "center" => TextureRect.StretchMode.KeepCentered,
            "tile" => TextureRect.StretchMode.Tile,
            _ => TextureRect.StretchMode.Scale
        };

        var image = WindowDescriptor.Image.AsRaw().Replace("\\", "/");
        if (image == _loadedImage)
            return;

        _loadedImage = image;
        if (string.IsNullOrEmpty(image)) {
            _backgroundImage.Texture = null;
            _backgroundImage.Visible = false;
            return;
        }

        var resourceManager = IoCManager.Resolve<IDreamResourceManager>();
        resourceManager.LookupResourceAsync(image,
            resourceId => resourceManager.LoadResourceAsync<DMIResource>(resourceId, dmi => {
                if (_loadedImage != image)
                    return; // replaced while loading
                _backgroundImage.Texture = dmi.Texture;
                _backgroundImage.Visible = true;
            }),
            () => _sawmill.Warning($"Window {ElementDescriptor.Id.AsRaw()}: image {image} not found"));
    }

    // Because of how windows are not always real windows,
    // UIControl contains the *contents* of the window, not the actual OS window itself.
    protected override Control CreateUIElement() {
        _backgroundImage = new TextureRect {
            RectClipContent = true,
            Visible = false,
            MouseFilter = Control.MouseFilterMode.Ignore
        };

        var container = new BoxContainer {
            RectClipContent = true,
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            Children = {
                (_menuContainer = new PanelContainer {
                    PanelOverride = new StyleBoxFlat(Color.White),
                    HorizontalExpand = true
                }),
                (_background = new PanelContainer {
                    VerticalExpand = true,
                    HorizontalExpand = true,
                    Children = {
                        _backgroundImage,
                        (_canvas = new LayoutContainer {
                            InheritChildMeasure = false,
                            VerticalExpand = true
                        })
                    }
                })
            }
        };

        _canvas.OnResized += CanvasOnResized;

        return container;
    }

    private void CanvasOnResized() {
        _requestedSize = null;
        UpdateAnchors();
    }

    public override bool TryGetProperty(string property, [NotNullWhen(true)] out IDMFProperty? value) {
        switch (property) {
            case "size": // ControlWindow has its own getter for this because it doesn't use SetSize
                value = new DMFPropertySize(UIElement.Size);
                return true;
            case "inner-size":
                value = new DMFPropertySize((int)_canvas.Width, (int)_canvas.Height);
                return true;
            case "outer-size":
                if (_myWindow.osWindow is not null) {
                    value = new DMFPropertySize((int)_myWindow.osWindow.Width, (int)_myWindow.osWindow.Height);
                    return true;
                } else if (_myWindow.clydeWindow is not null) {
                    value = new DMFPropertySize(_myWindow.clydeWindow.Size);
                    return true;
                } else {
                    value = new DMFPropertySize(UIElement.Size);
                    return true;
                }
            case "is-minimized":
                if (_myWindow.osWindow?.ClydeWindow != null) {
                    value = new DMFPropertyBool(_myWindow.osWindow.ClydeWindow.IsMinimized);
                    return true;
                } else if (_myWindow.clydeWindow is not null) {
                    value = new DMFPropertyBool(_myWindow.clydeWindow.IsMinimized);
                    return true;
                } else {
                    value = new DMFPropertyBool(false);
                    return true;
                }
            case "is-maximized":
                value = new DMFPropertyBool(_madeFullscreen || (GetClydeWindow()?.IsMaximized ?? false));
                return true;
            case "pos":
                if (!WindowDescriptor.IsPane.Value && GetClydeWindow() is { } posWindow) {
                    value = new DMFPropertyPos(posWindow.Position.X, posWindow.Position.Y - TitleBarAllowance);
                    return true;
                }

                return base.TryGetProperty(property, out value);
            default:
                return base.TryGetProperty(property, out value);
        }
    }

    public override void SetProperty(string property, string value, bool manualWinset = false) {
        switch (property) {
            case "size":
                if (_myWindow.osWindow is {ClydeWindow: not null}) {
                    var size = new DMFPropertySize(value);
                    var uiScale = _myWindow.osWindow.UIScale;
                    size.X = (int)(size.X * uiScale); // TODO: RT should probably do this itself
                    size.Y = (int)(size.Y * uiScale);
                    _requestedSize = size.Vector;
                    _myWindow.osWindow.ClydeWindow.Size = size.Vector;
                } else if (manualWinset && WindowDescriptor.IsDefault.Value && GetClydeWindow() is { } mainWindow) {
                    // The game window itself, resized by a winset (the skin's own size is BYOND's first-run size:
                    // the window keeps the size the engine opened it with)
                    var size = new DMFPropertySize(value);
                    if (size.X > 0 && size.Y > 0)
                        mainWindow.Size = size.Vector;
                }

                return;
            case "pos":
                // Moves a real window on the desktop, as in BYOND; a pane is placed by its container instead
                // (a skin's pos only when it gives one: 0,0 is the default, and such windows open centred)
                if (!WindowDescriptor.IsPane.Value) {
                    var given = new DMFPropertyPos(value).Vector;
                    var givenByTheSkin = given != Vector2i.Zero;
                    var position = given + new Vector2i(0, TitleBarAllowance);
                    if (GetClydeWindow() is { } clydeWindow) {
                        if (manualWinset)
                            clydeWindow.Position = position;
                    } else if (manualWinset || givenByTheSkin) {
                        _pendingPosition = position;
                    }
                }

                return;
        }

        base.SetProperty(property, value, manualWinset);
    }

    // TODO: This needs to bubble up through to parent windows
    public void SetStatus(string status) {
        if (_currentStatus == status)
            return;

        _currentStatus = status;

        var onStatusCommand = WindowDescriptor.OnStatus.AsRaw();
        if (string.IsNullOrWhiteSpace(onStatusCommand))
            return;

        onStatusCommand = onStatusCommand.Replace("[[*]]", new DMFPropertyString(status).AsArg());
        InterfaceManager.RunCommand(onStatusCommand);
    }
}
