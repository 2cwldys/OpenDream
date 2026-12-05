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

    private SecondaryMapView _secondaryView = default!;

    /// <summary>
    /// A map control other than the main one: the picture the view overlay draws of the screen objects placed on it,
    /// fitted to the control. A whole-number zoom keeps the pixels even, as BYOND's normal zoom mode does.
    /// </summary>
    private sealed class SecondaryMapView : Control {
        public string MapId = string.Empty;
        public bool Letterbox = true;

        private DreamViewOverlay? _overlay;

        protected override void EnteredTree() {
            base.EnteredTree();
            if (!string.IsNullOrEmpty(MapId))
                Overlay()?.SecondaryMaps.Add(MapId);
        }

        protected override void ExitedTree() {
            base.ExitedTree();
            Overlay()?.SecondaryMaps.Remove(MapId);
        }

        protected override void VisibilityChanged(bool newVisible) {
            base.VisibilityChanged(newVisible);
            if (string.IsNullOrEmpty(MapId))
                return;
            if (newVisible)
                Overlay()?.SecondaryMaps.Add(MapId);
            else
                Overlay()?.SecondaryMaps.Remove(MapId);
        }

        private DreamViewOverlay? Overlay() {
            if (_overlay == null) {
                var overlays = IoCManager.Resolve<IOverlayManager>();
                if (overlays.HasOverlay<DreamViewOverlay>())
                    _overlay = overlays.GetOverlay<DreamViewOverlay>();
            }

            return _overlay;
        }

        protected override void Draw(DrawingHandleScreen handle) {
            base.Draw(handle);

            var overlay = Overlay();
            if (overlay == null || string.IsNullOrEmpty(MapId))
                return;

            overlay.SecondaryMaps.Add(MapId);
            if (!overlay.SecondaryMapTextures.TryGetValue(MapId, out var picture))
                return;

            var available = PixelSize;
            var source = picture.Size;
            if (available.X <= 0 || available.Y <= 0 || source.X <= 0 || source.Y <= 0)
                return;

            var fit = Math.Min(available.X / (float)source.X, available.Y / (float)source.Y);
            if (!Letterbox)
                fit = Math.Max(available.X / (float)source.X, available.Y / (float)source.Y);
            var scale = fit >= 1f ? MathF.Floor(fit) : fit;
            var drawn = (Vector2)source * scale;
            var topLeft = ((Vector2)available - drawn) / 2f;
            handle.DrawTextureRect(picture.Texture, UIBox2.FromDimensions(topLeft, drawn));
        }
    }

    private ClientObjectReference? _atomUnderMouse;

    [Dependency] private Robust.Client.Input.IInputManager _inputManager = default!;
    [Dependency] private IUserInterfaceManager _uiManager = default!;

    // The hover lookup reads the mouse map back from the GPU, so mouse events only mark it due; it runs once per frame.
    private bool _hoverDue;
    private float _sinceHoverCheck;
    private const float HoverRecheckSeconds = 0.25f;

    protected override void UpdateElementDescriptor() {
        base.UpdateElementDescriptor();

        // Only the main map is a viewport of the world; any other shows the screen objects placed on it
        Viewport.Visible = MapDescriptor.IsDefault.Value;
        _secondaryView.Visible = !MapDescriptor.IsDefault.Value;
        _secondaryView.MapId = Id.AsRaw();
        _secondaryView.Letterbox = MapDescriptor.Letterbox.Value;

        Viewport.Letterbox = MapDescriptor.Letterbox.Value;

        // BYOND applies the map control's style to all maptext.
        if (MapDescriptor.IsDefault.Value) {
            OpenDreamClient.Interface.Html.Tags.HtmlStyleTag.SetStylesheet(MapDescriptor.Style.Value);
            // ...and its font is the default for maptext that names none.
            OpenDreamClient.Interface.Html.MaptextFonts.DefaultFamily = MapDescriptor.FontFamily.Value;
            OpenDreamClient.Interface.Html.MaptextFonts.DefaultSize =
                MapDescriptor.FontSize.Value > 0 ? (int)MathF.Round(MapDescriptor.FontSize.Value) : null;
        }

        switch (MapDescriptor.ZoomMode.Value) {
            case "blur":
                // The map at its own size, stretched with bilinear sampling: soft at any zoom
                Viewport.RenderScaleMode = ScalingViewportRenderScaleMode.Fixed;
                Viewport.FixedRenderScale = 1;
                Viewport.StretchMode = ScalingViewportStretchMode.Bilinear;
                break;
            case "distort":
                // Point sampling at any zoom: no blending, pixels of uneven size at zooms that are not whole
                Viewport.RenderScaleMode = ScalingViewportRenderScaleMode.CeilInt;
                Viewport.StretchMode = ScalingViewportStretchMode.Nearest;
                break;
            default:
                // "normal": "tries to keep the look of individual pixels, but will adjust to non-integer zooms
                // (like 1.1x) by blending neighboring pixels". Whole pixels up to the next whole zoom, then
                // blended down to the real one; at a whole zoom nothing is blended.
                Viewport.RenderScaleMode = ScalingViewportRenderScaleMode.CeilInt;
                Viewport.StretchMode = ScalingViewportStretchMode.Bilinear;
                break;
        }

        UpdateViewRange(InterfaceManager.View);
    }

    public void UpdateViewRange(ViewRange view) {
        var viewWidth = Math.Max(view.Width, 1);
        var viewHeight = Math.Max(view.Height, 1);

        Viewport.ViewportSize = new Vector2i(viewWidth, viewHeight) * InterfaceManager.IconSize;

        // zoom: screen pixels per icon pixel; 0 stretches the view to the control. icon-size is its older form, in
        // pixels per icon. (BYOND takes a negative icon-size to flip the view; a positive one is enforced here.)
        var zoom = MapDescriptor.Zoom.Value;
        if (zoom == 0 && MapDescriptor.IconSize.Value != 0)
            zoom = Math.Max(MapDescriptor.IconSize.Value, 1) / (float)InterfaceManager.IconSize;

        // The control always takes the room it is given: a zoomed map is centred in it and cut off at its edges
        Viewport.FixedZoom = Math.Max(zoom, 0);
        Viewport.SetWidth = float.NaN;
        Viewport.SetHeight = float.NaN;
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

        _secondaryView = new SecondaryMapView { Visible = false };
        return new PanelContainer { StyleClasses = {"MapBackground"}, Children = { Viewport, _secondaryView } };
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
