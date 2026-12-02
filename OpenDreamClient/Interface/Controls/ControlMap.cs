using Robust.Shared.Timing;
using System.Diagnostics.CodeAnalysis;
using OpenDreamClient.Input;
using OpenDreamClient.Interface.Controls.UI;
using OpenDreamShared.Interface.Descriptors;
using OpenDreamShared.Interface.DMF;
using OpenDreamClient.Rendering;
using OpenDreamShared.Dream;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;

namespace OpenDreamClient.Interface.Controls;

public sealed partial class ControlMap(ControlDescriptor controlDescriptor, ControlWindow window) : InterfaceControl(controlDescriptor, window) {
    public ScalingViewport Viewport { get; private set; }

    [Dependency] private IEntitySystemManager _entitySystemManager = default!;
    private MouseInputSystem? _mouseInput;
    private ClientAppearanceSystem? _appearanceSystem;

    private ControlDescriptorMap MapDescriptor => (ControlDescriptorMap)ElementDescriptor;

    private ClientObjectReference? _atomUnderMouse;

    [Dependency] private Robust.Client.Input.IInputManager _inputManager = default!;
    [Dependency] private IUserInterfaceManager _uiManager = default!;

    // The hover lookup reads the mouse map back from the GPU, so mouse events only mark it due; it runs once per frame.
    private bool _hoverDue;
    private float _sinceHoverCheck;
    private const float HoverRecheckSeconds = 0.25f;

    protected override void UpdateElementDescriptor() {
        base.UpdateElementDescriptor();

        // Don't attempt to render any non-main viewports
        Viewport.Visible = MapDescriptor.IsDefault.Value;

        Viewport.Letterbox = MapDescriptor.Letterbox.Value;

        // BYOND applies the map control's style to all maptext.
        if (MapDescriptor.IsDefault.Value) {
            OpenDreamClient.Interface.Html.Tags.HtmlStyleTag.SetStylesheet(MapDescriptor.Style.Value);
            // ...and its font is the default for maptext that names none.
            OpenDreamClient.Interface.Html.MaptextFonts.DefaultFamily = MapDescriptor.FontFamily.Value;
            OpenDreamClient.Interface.Html.MaptextFonts.DefaultSize =
                MapDescriptor.FontSize.Value > 0 ? (int)MathF.Round(MapDescriptor.FontSize.Value) : null;
        }

        Viewport.StretchMode = MapDescriptor.ZoomMode.Value switch {
            "blur" => ScalingViewportStretchMode.Bilinear,
            "distort" => ScalingViewportStretchMode.Nearest,

            // TODO: "tries to keep the look of individual pixels,
            //          but will adjust to non-integer zooms (like 1.1x) by blending neighboring pixels"
            "normal" or _ => ScalingViewportStretchMode.Nearest
        };

        UpdateViewRange(InterfaceManager.View);
    }

    public void UpdateViewRange(ViewRange view) {
        var viewWidth = Math.Max(view.Width, 1);
        var viewHeight = Math.Max(view.Height, 1);

        Viewport.ViewportSize = new Vector2i(viewWidth, viewHeight) * InterfaceManager.IconSize;
        if (MapDescriptor.IconSize.Value != 0) {
            // BYOND supports a negative number here (flips the view), but we're gonna enforce a positive number instead
            var iconSize = Math.Max(MapDescriptor.IconSize.Value, 1);

            Viewport.SetWidth = iconSize * viewWidth;
            Viewport.SetHeight = iconSize * viewHeight;
        } else {
            // icon-size of 0 means stretch to fit the available space
            Viewport.SetWidth = float.NaN;
            Viewport.SetHeight = float.NaN;
        }
    }

    protected override Control CreateUIElement() {
        Viewport = new ScalingViewport {
            MouseFilter = Control.MouseFilterMode.Stop,
            ControlId = Window != null ? $"{Window.Id.AsRaw()}.{Id.AsRaw()}" : Id.AsRaw()
        };
        Viewport.OnKeyBindDown += OnViewportKeyBindEvent;
        Viewport.OnKeyBindUp += OnViewportKeyBindEvent;
        Viewport.OnMouseMove += OnViewportMouseMoveEvent;
        Viewport.OnMouseExited += OnViewportMouseExitedEvent;
        Viewport.OnFrameUpdate += OnViewportFrameUpdate;
        Viewport.OnVisibilityChanged += (args) => {
            if (args.Visible) {
                OnShowEvent();
            } else {
                OnHideEvent();
            }
        };

        if(ControlDescriptor.IsVisible.Value)
            OnShowEvent();
        else
            OnHideEvent();

        UpdateViewRange(InterfaceManager.View);

        return new PanelContainer { StyleClasses = {"MapBackground"}, Children = { Viewport } };
    }

    private void OnViewportKeyBindEvent(GUIBoundKeyEventArgs e) {
        if (e.Function == EngineKeyFunctions.Use || e.Function == EngineKeyFunctions.TextCursorSelect ||
            e.Function == EngineKeyFunctions.UIRightClick || e.Function == OpenDreamKeyFunctions.MouseMiddle) {
            _entitySystemManager.Resolve(ref _mouseInput);

            if (_mouseInput.HandleViewportEvent(Viewport, e, ControlDescriptor)) {
                e.Handle();
            }
        }
    }

    // The map has the keyboard when no text box or page does: keys then run macros. Giving it the keyboard takes it
    // from whichever control had it (the skin's Tab macro and tgui say winset map.focus=true to hand it back).
    protected override bool HasFocus() => _uiManager.KeyboardFocused == null || _uiManager.KeyboardFocused == Viewport;

    protected override void GrabFocus() {
        _uiManager.KeyboardFocused?.ReleaseKeyboardFocus();
    }

    private void OnViewportMouseMoveEvent(GUIMouseMoveEventArgs e) {
        _hoverDue = true;
    }

    private void OnViewportMouseExitedEvent(GUIMouseHoverEventArgs e) {
        _hoverDue = false;
        UpdateAtomUnderMouse(null, Vector2.Zero, Vector2i.Zero);
    }

    private void OnViewportFrameUpdate(FrameEventArgs args) {
        _sinceHoverCheck += args.DeltaSeconds;

        // The map no longer has the mouse (another control, another window, or off the screen): nothing is hovered
        if (_uiManager.CurrentlyHovered != Viewport) {
            _hoverDue = false;
            if (_atomUnderMouse != null)
                UpdateAtomUnderMouse(null, Vector2.Zero, Vector2i.Zero);
            return;
        }

        // Look up on a mouse move, and now and then while it rests (what is under it moves too)
        if (!_hoverDue && _sinceHoverCheck < HoverRecheckSeconds)
            return;

        _hoverDue = false;
        _sinceHoverCheck = 0f;
        _entitySystemManager.Resolve(ref _mouseInput);

        var global = _inputManager.MouseScreenPosition;
        var relative = global.Position - Viewport.GlobalPixelPosition;
        _mouseInput.GetAtomUnderMouseAsync(Viewport, relative, global, underMouse => {
            // The mouse may have left the map while the readback was on its way
            if (_uiManager.CurrentlyHovered != Viewport)
                return;

            UpdateAtomUnderMouse(underMouse?.Atom, relative, underMouse?.IconPosition ?? Vector2i.Zero);
        });
    }

    public void OnShowEvent() {
        ControlDescriptorMap controlDescriptor = (ControlDescriptorMap)ControlDescriptor;
        if (!string.IsNullOrWhiteSpace(controlDescriptor.OnShowCommand.Value)) {
            InterfaceManager.RunCommand(controlDescriptor.OnShowCommand.AsRaw());
        }
    }

    public void OnHideEvent() {
        ControlDescriptorMap controlDescriptor = (ControlDescriptorMap)ControlDescriptor;
        if (!string.IsNullOrWhiteSpace(controlDescriptor.OnHideCommand.Value)) {
            InterfaceManager.RunCommand(controlDescriptor.OnHideCommand.AsRaw());
        }
    }

    public override bool TryGetProperty(string property, [NotNullWhen(true)] out IDMFProperty? value) {
        switch (property) {
            case "view-size": // Size of the final viewport (resized and all) rather than the whole container
                value = new DMFPropertyVec2(Viewport.GetDrawBox().Size);
                return true;
            case "mouse-pos":
            case "inner-mouse-pos":
                var mousePos = IoCManager.Resolve<IUserInterfaceManager>().MousePositionScaled.Position;
                mousePos -= Viewport.GlobalPosition;

                value = new DMFPropertyVec2(mousePos);
                return true;
            default:
                return base.TryGetProperty(property, out value);
        }
    }

    private void UpdateAtomUnderMouse(ClientObjectReference? atom, Vector2 relativePos, Vector2i iconPos) {
        if (!_atomUnderMouse.Equals(atom)) {
            _entitySystemManager.Resolve(ref _appearanceSystem);
            var name = (atom != null) ? _appearanceSystem.GetNameUnformatted(atom.Value) : string.Empty;
            Window?.SetStatus(name);

            if (_atomUnderMouse != null)
                _mouseInput?.HandleAtomMouseExited(Viewport, _atomUnderMouse.Value);
            if (atom != null) {
                _mouseInput?.HandleAtomMouseEntered(Viewport, relativePos, atom.Value, iconPos);
            }
        } else if (atom.HasValue) {
            _mouseInput?.HandleAtomMouseMove(Viewport, relativePos, atom.Value, iconPos);
        }

        _atomUnderMouse = atom;
    }
}
