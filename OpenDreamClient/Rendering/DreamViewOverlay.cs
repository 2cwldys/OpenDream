using System.Linq;
using OpenDreamClient.Interface;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Map;
using OpenDreamShared.Dream;
using Robust.Shared.Console;
using Robust.Shared.Prototypes;
using OpenDreamShared.Rendering;
using OpenDreamClient.Rendering.Particles;
using Robust.Client.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Profiling;
using Matrix3x2 = System.Numerics.Matrix3x2;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface.RichText;
using Robust.Shared.Enums;

namespace OpenDreamClient.Rendering;

/// <summary>
/// Overlay for rendering world atoms
/// </summary>
internal sealed partial class DreamViewOverlay : Overlay {
    public static ShaderInstance ColorInstance = default!;

    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowWorld;

    public bool ScreenOverlayEnabled = true;
    public bool MouseMapRenderEnabled;

    public int IconSize => _interfaceManager.IconSize;
    public Texture? MouseMap => _mouseMapRenderTarget?.Texture;
    public readonly Dictionary<int, DreamPlane> Planes = new();
    public readonly ShaderInstance BlockColorInstance;
    public readonly Dictionary<Color, RendererMetaData> MouseMapLookup = new();

    /// <summary>What a mouse map colour stood for in the frame a hover readback was taken from.</summary>
    public readonly record struct MouseMapHit(EntityUid ClickUid, Vector2 Position, bool IsScreen);

    // One pending hover readback: the mouse map pixel, and who wants the answer
    private (Vector2i Pixel, Action<MouseMapHit?> Callback)? _hoverReadback;

    /// <summary>
    /// Asks for what is at a mouse map pixel, answered a frame or so later from an asynchronous one-pixel readback.
    /// A newer request replaces one not yet taken.
    /// </summary>
    public void RequestMouseMapPixel(Vector2i pixel, Action<MouseMapHit?> callback) {
        _hoverReadback = (pixel, callback);
    }

    private void IssueHoverReadback() {
        if (_hoverReadback is not { } request || _mouseMapRenderTarget == null)
            return;

        _hoverReadback = null;
        var size = _mouseMapRenderTarget.Size;
        if (request.Pixel.X < 0 || request.Pixel.Y < 0 || request.Pixel.X >= size.X || request.Pixel.Y >= size.Y) {
            request.Callback(null);
            return;
        }

        // The colour table is rebuilt every frame and its entries are reused, so keep what this frame's colours mean
        var snapshot = new Dictionary<Color, MouseMapHit>(MouseMapLookup.Count);
        foreach (var (color, data) in MouseMapLookup)
            snapshot[color] = new MouseMapHit(data.ClickUid, data.Position, data.IsScreen);

        _mouseMapRenderTarget.CopyPixelsToMemory<SixLabors.ImageSharp.PixelFormats.Rgba32>(image => {
            // (Robust's span helper: the content sandbox does not allow ImageSharp's pixel indexer)
            var pixel = Robust.Client.Utility.ImageSharpExt.GetPixelSpan(image)[0];
            var color = new Color(pixel.R, pixel.G, pixel.B, pixel.A);
            request.Callback(snapshot.TryGetValue(color, out var hit) ? hit : null);
        }, UIBox2i.FromDimensions(request.Pixel, Vector2i.One));
    }
    public readonly Dictionary<string, IRenderTexture> RenderSourceLookup = new();
    public readonly HashSet<EntityUid> EntitiesInView = new();

    /// <summary>The eye and what the last frame had in view, as text (for the interface self-test).</summary>
    public string LastViewSummary = "nothing drawn yet";

    /// <summary>The entities of the last frame that the eye could see (in view(), not just on screen).</summary>
    public readonly HashSet<EntityUid> EntitiesSeen = new();

    private const LookupFlags MapLookupFlags = LookupFlags.Approximate | LookupFlags.Uncontained;

    [Dependency] private IDreamInterfaceManager _interfaceManager = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IEntityManager _entityManager = default!;
    [Dependency] private ParticlesManager _particlesManager = default!;
    [Dependency] private IEntitySystemManager _entitySystemManager = default!;
    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IPrototypeManager _protoManager = default!;
    [Dependency] private ProfManager _prof = default!;
    [Dependency] private IResourceCache _resourceCache = default!;
    [Dependency] private MarkupTagManager _tagManager = default!;
    [Dependency] private Robust.Shared.Configuration.IConfigurationManager _cfg = default!;

    private readonly ISawmill _sawmill = Logger.GetSawmill("opendream.view");

    private readonly TransformSystem _transformSystem;
    private readonly MapSystem _mapSystem;
    private readonly EntityLookupSystem _lookupSystem;
    private readonly ClientAppearanceSystem _appearanceSystem;
    private readonly ClientScreenOverlaySystem _screenOverlaySystem;
    private readonly ClientImagesSystem _imagesSystem;
    private readonly DMISpriteSystem _spriteSystem;

    private readonly EntityQuery<DMISpriteComponent> _spriteQuery;
    private readonly EntityQuery<TransformComponent> _xformQuery;
    private readonly EntityQuery<DreamMobSightComponent> _mobSightQuery;

    private readonly List<RendererMetaData> _spriteContainer = new();

    private readonly Dictionary<BlendMode, ShaderInstance> _blendModeInstances;

    private IRenderTexture? _mouseMapRenderTarget;
    private IRenderTexture? _baseRenderTarget;
    private readonly RenderTargetPool _renderTargetPool;
    // Copies of icons drawn with a transform: these render targets are sampled bilinearly
    private RenderTargetPool? _smoothRenderTargetPool;
    private bool _smoothTransforms = true;
    private readonly Stack<RendererMetaData> _rendererMetaDataRental = new();
    private readonly Stack<RendererMetaData> _rendererMetaDataToReturn = new();
    private readonly MapTextRenderer _mapTextRenderer;

    private static readonly Matrix3x2 FlipMatrix = Matrix3x2.Identity with {
        M22 = -1
    };

    //Used for supressing the "No Literals" warning on shader index lookups
    private static class OdShaderId {
        public const string
            BlockColor = "blockcolor",
            Color = "color",
            BlendOverlay = "blend_overlay",
            BlendAdd = "blend_add",
            BlendSubtract = "blend_subtract",
            BlendMultiply = "blend_multiply",
            BlendInsetOverlay = "blend_inset_overlay";
    }

    public DreamViewOverlay(RenderTargetPool renderTargetPool) {
        IoCManager.InjectDependencies(this);
        _renderTargetPool = renderTargetPool;
        _cfg.OnValueChanged(RenderingCVars.SmoothTransforms, value => _smoothTransforms = value, true);
        _transformSystem = _entitySystemManager.GetEntitySystem<TransformSystem>();
        _mapSystem = _entitySystemManager.GetEntitySystem<MapSystem>();
        _lookupSystem = _entitySystemManager.GetEntitySystem<EntityLookupSystem>();
        _appearanceSystem = _entitySystemManager.GetEntitySystem<ClientAppearanceSystem>();
        _screenOverlaySystem = _entitySystemManager.GetEntitySystem<ClientScreenOverlaySystem>();
        _imagesSystem = _entitySystemManager.GetEntitySystem<ClientImagesSystem>();
        _spriteSystem = _entitySystemManager.GetEntitySystem<DMISpriteSystem>();

        _spriteQuery = _entityManager.GetEntityQuery<DMISpriteComponent>();
        _xformQuery = _entityManager.GetEntityQuery<TransformComponent>();
        _mobSightQuery = _entityManager.GetEntityQuery<DreamMobSightComponent>();

        _sawmill.Debug("Loading shaders...");
        BlockColorInstance = _protoManager.Index<ShaderPrototype>(OdShaderId.BlockColor).InstanceUnique();
        ColorInstance = _protoManager.Index<ShaderPrototype>(OdShaderId.Color).InstanceUnique();
        _blendModeInstances = new(6) {
            {BlendMode.Default, _protoManager.Index<ShaderPrototype>(OdShaderId.BlendOverlay).InstanceUnique()}, //BLEND_DEFAULT (Same as BLEND_OVERLAY when there's no parent)
            {BlendMode.Overlay, _protoManager.Index<ShaderPrototype>(OdShaderId.BlendOverlay).InstanceUnique()}, //BLEND_OVERLAY
            {BlendMode.Add, _protoManager.Index<ShaderPrototype>(OdShaderId.BlendAdd).InstanceUnique()}, //BLEND_ADD
            {BlendMode.Subtract, _protoManager.Index<ShaderPrototype>(OdShaderId.BlendSubtract).InstanceUnique()}, //BLEND_SUBTRACT
            {BlendMode.Multiply, _protoManager.Index<ShaderPrototype>(OdShaderId.BlendMultiply).InstanceUnique()}, //BLEND_MULTIPLY
            {BlendMode.InsertOverlay, _protoManager.Index<ShaderPrototype>(OdShaderId.BlendInsetOverlay).InstanceUnique()} //BLEND_INSET_OVERLAY //TODO
        };

        // Set the default parameters for each blend mode
        foreach (var shader in _blendModeInstances.Values) {
            shader.SetParameter("colorMatrix", ColorMatrix.Identity.GetMatrix4());
            shader.SetParameter("offsetVector", ColorMatrix.Identity.GetOffsetVector());
            shader.SetParameter("isPlaneMaster", false);
        }

        _mapTextRenderer = new(_resourceCache, _tagManager);
    }

    protected override void Draw(in OverlayDrawArgs args) {
        using var _ = _prof.Group("Dream View Overlay");

        EntityUid? eye = _playerManager.LocalSession?.AttachedEntity;
        if (eye == null)
            return;

        //Main drawing of sprites happens here
        try {
            var viewportSize = (Vector2i)(args.Viewport.Size / args.Viewport.RenderScale);

            DrawAll(args, eye.Value, viewportSize);
        } catch (Exception e) {
            _sawmill.Error($"Error occurred while rendering frame. Error details:\n{e.Message}\n{e.StackTrace}");
        }

        try {
            DrawSecondaryMaps(args.WorldHandle, eye.Value);
        } catch (Exception e) {
            _sawmill.Error($"Error occurred while rendering a secondary map. Error details:\n{e.Message}\n{e.StackTrace}");
        }

        _appearanceSystem.CleanUpUnusedFilters();
        _appearanceSystem.ResetFilterUsageFlags();

        RenderSourceLookup.Clear();

        _renderTargetPool.HandleEndOfFrame();
        _smoothRenderTargetPool?.HandleEndOfFrame();

        //RendererMetaData objects get reused instead of garbage collected
        while (_rendererMetaDataToReturn.Count > 0)
            _rendererMetaDataRental.Push(_rendererMetaDataToReturn.Pop());
    }

    private void DrawAll(OverlayDrawArgs args, EntityUid eye, Vector2i viewportSize) {
        if (!_xformQuery.TryGetComponent(eye, out var eyeTransform))
            return;

        var eyeCoords = _transformSystem.GetMapCoordinates(eye, eyeTransform);
        if (!_mapSystem.TryFindGridAt(eyeCoords, out var gridUid, out var grid))
            return;

        _mobSightQuery.TryGetComponent(eye, out var mobSight);
        var seeVis = mobSight?.SeeInvisibility ?? 127;
        var sight = mobSight?.Sight ?? 0;

        var worldHandle = args.WorldHandle;
        var worldAABB = args.WorldAABB;

        using (_prof.Group("lookup")) {
            //TODO use a sprite tree.
            //the scaling is to attempt to prevent pop-in, by getting sprites that are *just* offscreen
            _lookupSystem.GetEntitiesIntersecting(args.MapId, worldAABB.Scale(1.2f), EntitiesInView, MapLookupFlags);
        }

        var eyeTile = _mapSystem.GetTileRef(gridUid, grid, eyeCoords);
        var tiles = CalculateTileVisibility(gridUid, grid, eyeTile, seeVis);

        // For the interface self-test's state line
        var visibleTiles = 0;
        foreach (var tile in tiles) {
            if (tile?.IsVisible is true)
                visibleTiles++;
        }

        LastViewSummary = $"eye={eye} parent={eyeTransform.ParentUid} grid={gridUid} map={eyeCoords.MapId} at={eyeCoords.Position.X:F1},{eyeCoords.Position.Y:F1} " +
                          $"sight={sight} see_invisible={seeVis} tiles-visible={visibleTiles}/{tiles.Length} in-view={EntitiesInView.Count} seen={EntitiesSeen.Count}";

        RefreshRenderTargets(args.WorldHandle, viewportSize);

        CollectVisibleSprites(tiles, gridUid, grid, eyeTile, seeVis, sight, worldAABB);
        ClearPlanes();
        ProcessSprites(worldHandle, viewportSize, worldAABB);

        //Final draw
        DrawPlanes(worldHandle, worldAABB);

        //At this point all the sprites have been rendered to the base target, now we just draw it to the viewport!
        worldHandle.DrawTexture(
            MouseMapRenderEnabled ? _mouseMapRenderTarget!.Texture : _baseRenderTarget!.Texture,
            args.WorldAABB.BottomLeft);
    }

    /// <summary>The map controls besides the main one that are on screen, by id (registered by ControlMap).</summary>
    public readonly HashSet<string> SecondaryMaps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each secondary map's picture this frame, sized to the tiles its screen objects cover; none when empty.</summary>
    public readonly Dictionary<string, IRenderTexture> SecondaryMapTextures = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<RendererMetaData> _secondarySprites = new();

    /// <summary>
    /// Draws the screen objects placed on other map controls (screen_loc "name:x,y", FS13's character preview). As in
    /// BYOND, such a map shows the tiles from its lowest to its highest object, and the control fits that to its size.
    /// </summary>
    private void DrawSecondaryMaps(DrawingHandleWorld handle, EntityUid eye) {
        if (SecondaryMaps.Count == 0)
            return;

        _mobSightQuery.TryGetComponent(eye, out var mobSight);
        var seeVis = mobSight?.SeeInvisibility ?? 127;
        var view = _interfaceManager.View;

        foreach (var mapId in SecondaryMaps) {
            _secondarySprites.Clear();
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;

            foreach (EntityUid uid in _screenOverlaySystem.ScreenObjects) {
                if (!_entityManager.TryGetComponent(uid, out DMISpriteComponent? sprite) || sprite.ScreenLocation is not { } location)
                    continue;
                if (location.MapControl == null || !location.MapControl.Equals(mapId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!_spriteSystem.IsVisible(sprite, null, seeVis, null))
                    continue;

                Vector2i dmiIconSize = sprite.Icon.DMI?.IconSize ?? new(IconSize, IconSize);
                Vector2 position = location.GetViewPosition(Vector2.Zero, view, IconSize, dmiIconSize);
                Vector2 iconSize = sprite.Icon.DMI == null ? Vector2.One : sprite.Icon.DMI.IconSize / (float)IconSize;

                int repeatX = 1, repeatY = 1;
                var lastX = location.X;
                var lastY = location.Y;
                if (location.Range is { } range) {
                    Vector2 end = range.GetViewPosition(Vector2.Zero, view, IconSize, dmiIconSize);
                    repeatX = Math.Max(1, (int)MathF.Floor((end.X - position.X) / iconSize.X + 0.001f) + 1);
                    repeatY = Math.Max(1, (int)MathF.Floor((end.Y - position.Y) / iconSize.Y + 0.001f) + 1);
                    lastX = Math.Max(lastX, range.X);
                    lastY = Math.Max(lastY, range.Y);
                }

                minX = Math.Min(minX, location.X);
                minY = Math.Min(minY, location.Y);
                maxX = Math.Max(maxX, lastX + Math.Max(1, (int)MathF.Ceiling(iconSize.X)) - 1);
                maxY = Math.Max(maxY, lastY + Math.Max(1, (int)MathF.Ceiling(iconSize.Y)) - 1);

                for (int x = 0; x < repeatX; x++) {
                    for (int y = 0; y < repeatY; y++) {
                        var tieBreaker = 0;
                        ProcessIconComponents(sprite.Icon, position + iconSize * new Vector2(x, y), uid, true, false, ref tieBreaker, _secondarySprites, seeVis);
                    }
                }
            }

            if (_secondarySprites.Count == 0) {
                if (SecondaryMapTextures.Remove(mapId, out var unused))
                    unused.Dispose();
                continue;
            }

            _secondarySprites.Sort();

            var size = new Vector2i((maxX - minX + 1) * IconSize, (maxY - minY + 1) * IconSize);
            if (!SecondaryMapTextures.TryGetValue(mapId, out var target) || target.Size != size) {
                target?.Dispose();
                target = _clyde.CreateRenderTarget(size, new(RenderTargetColorFormat.Rgba8Srgb), name: $"Map {mapId}");
                SecondaryMapTextures[mapId] = target;
            }

            // Drawn as the keep-together groups are: the icons into a scratch target, then copied through the flip
            // matrix so the picture is upright like any other texture
            var origin = new Vector2(-minX, -minY);
            var scratch = _renderTargetPool.Rent(size);
            handle.RenderInRenderTarget(scratch, () => {
                foreach (var sprite in _secondarySprites) {
                    if (sprite.IsPlaneMaster || !string.IsNullOrEmpty(sprite.RenderTarget))
                        continue; // planes and render targets belong to the main map
                    DrawIcon(handle, scratch.Size, sprite, origin);
                }
            }, Color.Transparent);

            handle.RenderInRenderTarget(target, () => {
                handle.UseShader(null);
                handle.SetTransform(CreateRenderTargetFlipMatrix(target.Size, Vector2.Zero));
                handle.DrawTextureRect(scratch.Texture, new Box2(Vector2.Zero, scratch.Size));
            }, Color.Transparent);

            _renderTargetPool.ReturnAtEndOfFrame(scratch);
        }
    }

    //handles underlays, overlays, appearance flags, images. Adds them to the result list, so they can be sorted and drawn with DrawIcon()
    // Set while an override client image is drawn in place of its atom (see ProcessIconComponents).
    private bool _drawingOverrideImage;

    private void ProcessIconComponents(
        DreamIcon icon,
        Vector2 position,
        EntityUid uid,
        bool isScreen,
        bool isVisChild, // DIRECT vis_contents child
        ref int tieBreaker,
        List<RendererMetaData> result,
        sbyte seeVis,
        RendererMetaData? parentIcon = null,
        bool keepTogether = false,
        Vector3? turfCoords = null,
        ClientAppearanceSystem.Flick? flick = null
    ) {
        if (icon.Appearance is null) //in the event that appearance hasn't loaded yet
            return;
        if ((isVisChild || (parentIcon?.IsVisContent ?? false)) && (icon.Appearance.VisFlags & VisFlags.Hide) != 0)
            return;

        // An override client image replaces the atom's whole appearance, its underlays, overlays and vis_contents
        // included, as in BYOND: draw the image (with its own overlays) in place of the atom. Swapping only the main
        // icon left a hidden mob's clothes, hair and held items on screen (games hide mobs this way).
        if (parentIcon == null && !_drawingOverrideImage && _imagesSystem.TryGetClientImages(uid, turfCoords, out List<NetEntity>? overrideCandidates)) {
            foreach (NetEntity candidate in overrideCandidates) {
                EntityUid imageEntity = _entityManager.GetEntity(candidate);
                if (!_spriteQuery.TryGetComponent(imageEntity, out var imageSprite) || imageSprite.Icon.Appearance is not { Override: true })
                    continue;

                _drawingOverrideImage = true;
                try {
                    ProcessIconComponents(imageSprite.Icon, position, uid, isScreen, isVisChild, ref tieBreaker, result, seeVis, null, keepTogether, turfCoords, flick);
                } finally {
                    _drawingOverrideImage = false;
                }

                return;
            }
        }

        result.EnsureCapacity(result.Count + icon.Underlays.Count + icon.Overlays.Count + 1);
        RendererMetaData current = RentRendererMetaData();
        current.MainIcon = icon;
        current.Position = position + (icon.Appearance.TotalPixelOffset / (float)IconSize);
        current.Uid = uid;
        current.ClickUid = uid;
        current.IsScreen = isScreen;
        current.TieBreaker = tieBreaker;
        current.RenderSource = icon.Appearance.RenderSource;
        current.RenderTarget = icon.Appearance.RenderTarget;
        current.VisFlags = icon.Appearance.VisFlags;
        current.IsVisContent = parentIcon?.IsVisContent ?? false;
        current.AppearanceFlags = icon.Appearance.AppearanceFlags;
        current.BlendMode = icon.Appearance.BlendMode;
        current.Flick = flick;

        //reverse rotation transforms because of 180 flip from RenderTarget->world transform
        Matrix3x2 iconAppearanceTransformMatrix = new Matrix3x2(
            icon.Appearance.Transform[0], -icon.Appearance.Transform[2],
            -icon.Appearance.Transform[1], icon.Appearance.Transform[3],
            icon.Appearance.Transform[4], icon.Appearance.Transform[5]
        );

        if (parentIcon != null) {
            if(isVisChild) {
                current.IsVisContent = true;
                var visFlags = current.VisFlags;
                current.ClickUid = (visFlags & VisFlags.InheritId) != 0 ? parentIcon.ClickUid : current.ClickUid;
                current.MouseOpacity = (visFlags & VisFlags.InheritId) != 0 ? parentIcon.MouseOpacity : icon.Appearance.MouseOpacity;

                if((visFlags & (VisFlags.InheritIcon | VisFlags.InheritIconState | VisFlags.InheritDir)) != 0) {
                    var usedIcon = (visFlags & VisFlags.InheritIcon) != 0 ? parentIcon.MainIcon! : current.MainIcon;
                    var usedIconState = (visFlags & VisFlags.InheritIconState) != 0 ? parentIcon.MainIcon!.Appearance!.IconState : current.MainIcon.Appearance.IconState;
                    var usedDir = (visFlags & VisFlags.InheritDir) != 0 ? parentIcon.MainIcon!.Appearance!.Direction : current.MainIcon.Appearance.Direction;

                    current.TextureOverride = usedIcon.DMI?.GetState(usedIconState)?.GetFrames(usedDir).ElementAtOrDefault(usedIcon.GetAnimationFrame(usedIconState, usedDir));
                }
            } else {
                current.ClickUid = parentIcon.ClickUid;
                current.MouseOpacity = parentIcon.MouseOpacity;
            }

            if ((icon.Appearance.AppearanceFlags & AppearanceFlags.ResetColor) != 0 || keepTogether) { //RESET_COLOR
                current.ColorToApply = icon.Appearance.Color;
                current.ColorMatrixToApply = icon.Appearance.ColorMatrix;
            } else if (icon.Appearance.ColorMatrix.Equals(ColorMatrix.Identity) &&
                       parentIcon.ColorMatrixToApply.Equals(ColorMatrix.Identity)) {
                // Plain colours only: they multiply in any order
                current.ColorToApply = parentIcon.ColorToApply * icon.Appearance.Color;
                current.ColorMatrixToApply = ColorMatrix.Identity;
            } else {
                // A matrix somewhere in the chain: as in BYOND, the overlay's own colour applies first, then the
                // parent's (its matrix, then its plain colour), so all of it folds into one matrix. FS13's health doll:
                // a green damage overlay under the doll's green/blue swap draws blue.
                var ownMatrix = icon.Appearance.ColorMatrix;
                var ownColor = new ColorMatrix(icon.Appearance.Color);
                ColorMatrix.Multiply(in ownMatrix, in ownColor, out var own);
                ColorMatrix.Multiply(in own, in parentIcon.ColorMatrixToApply, out var withParentMatrix);
                var parentColor = new ColorMatrix(parentIcon.ColorToApply);
                ColorMatrix.Multiply(in withParentMatrix, in parentColor, out current.ColorMatrixToApply);
                current.ColorToApply = Color.White;
            }

            if ((icon.Appearance.AppearanceFlags & AppearanceFlags.ResetAlpha) != 0 || keepTogether) //RESET_ALPHA
                current.AlphaToApply = icon.Appearance.Alpha / 255.0f;
            else
                current.AlphaToApply = parentIcon.AlphaToApply * (icon.Appearance.Alpha / 255.0f);

            if ((icon.Appearance.AppearanceFlags & AppearanceFlags.ResetTransform) != 0 || keepTogether) //RESET_TRANSFORM
                current.TransformToApply = iconAppearanceTransformMatrix;
            else
                current.TransformToApply = iconAppearanceTransformMatrix * parentIcon.TransformToApply;

            var effectivePlane = (isVisChild && (current.VisFlags & VisFlags.InheritPlane) != 0) ? parentIcon.Plane : icon.Appearance.Plane;
            var effectiveLayer = (isVisChild && (current.VisFlags & VisFlags.InheritLayer) != 0) ? parentIcon.Layer : icon.Appearance.Layer;

            if ((effectivePlane < -10000)) //FLOAT_PLANE - Note: yes, this really is how it works. Yes it's dumb as shit.
                current.Plane = parentIcon.Plane + (effectivePlane + 32767);
            else
                current.Plane = effectivePlane;

            //FLOAT_LAYER - if this icon's layer is negative, it's a float layer so set it's layer equal to the parent object and sort through the float_layer shit later
            current.Layer = (effectiveLayer < 0) ? parentIcon.Layer : effectiveLayer;

            if (current.BlendMode == BlendMode.Default)
                current.BlendMode = parentIcon.BlendMode;
        } else {
            current.ColorToApply = icon.Appearance.Color;
            current.ColorMatrixToApply = icon.Appearance.ColorMatrix;

            // client.color colours the view through every plane master that lacks NO_CLIENT_COLOR, after the plane
            // master's own colour, as in BYOND (HUD and fullscreen planes set the flag and stay untinted).
            if ((icon.Appearance.AppearanceFlags & AppearanceFlags.PlaneMaster) != 0 &&
                (icon.Appearance.AppearanceFlags & AppearanceFlags.NoClientColor) == 0) {
                var clientColor = _interfaceManager.ClientColor;
                if (!clientColor.Equals(ColorMatrix.Identity))
                    ColorMatrix.Multiply(in icon.Appearance.ColorMatrix, in clientColor, out current.ColorMatrixToApply);
            }

            current.AlphaToApply = icon.Appearance.Alpha / 255.0f;
            current.TransformToApply = iconAppearanceTransformMatrix;
            current.Plane = icon.Appearance.Plane;
            current.Layer = Math.Max(0, icon.Appearance.Layer); //float layers are invalid for icons with no parent
            current.MouseOpacity = icon.Appearance.MouseOpacity;
        }

        //special handling for EFFECTS_LAYER and BACKGROUND_LAYER
        //SO IT TURNS OUT EFFECTS_LAYER IS JUST A LIE *scream
        //and BACKGROUND_LAYER is basically the same behaviour as FLOAT_PLANE
        if (current.Layer >= 20000) {
            current.Layer -= 40000;
            current.IsScreen = false; //BACKGROUND_LAYER renders behind everything on that plane
        }

        keepTogether |= ((current.AppearanceFlags & AppearanceFlags.KeepTogether) != 0); //KEEP_TOGETHER

        // If the render-target starts with *, we don't render it to the base render target.
        // If it doesn't we create a placeholder RenderMetaData to position it correctly.
        // Ignore plane masters here, they're handled in DrawPlanes()
        if (!string.IsNullOrEmpty(current.RenderTarget) && current.RenderTarget[0] != '*' && !current.IsPlaneMaster) {
            RendererMetaData renderTargetPlaceholder = RentRendererMetaData();

            //transform, color, alpha, filters - they should all already have been applied, so we leave them null in the placeholder
            renderTargetPlaceholder.MainIcon = current.MainIcon;
            renderTargetPlaceholder.Position = current.Position;
            renderTargetPlaceholder.Uid = current.Uid;
            renderTargetPlaceholder.ClickUid = current.Uid;
            renderTargetPlaceholder.IsScreen = current.IsScreen;
            renderTargetPlaceholder.TieBreaker = current.TieBreaker;
            renderTargetPlaceholder.Plane = current.Plane;
            renderTargetPlaceholder.Layer = current.Layer;
            renderTargetPlaceholder.RenderSource = current.RenderTarget;
            renderTargetPlaceholder.MouseOpacity = current.MouseOpacity;
            renderTargetPlaceholder.AppearanceFlags = current.AppearanceFlags;
            result.Add(renderTargetPlaceholder);
        }

        // vis_contents are split with VIS_UNDERLAY, so we need to do this early
        var visContents = icon.Appearance.VisContents;
        List<EntityUid>? underContents = null;
        List<EntityUid>? overContents = null;
        foreach(var visContent in visContents) {
            EntityUid visContentEntity = _entityManager.GetEntity(visContent);
            if (!_spriteQuery.TryGetComponent(visContentEntity, out var sprite))
                continue;

            var appearance = sprite.Icon.Appearance;
            if(appearance is null || (appearance.VisFlags & VisFlags.Hide) != 0) // don't waste our time
                continue;
            if (!_spriteSystem.IsVisible(sprite, null, seeVis, null))
                continue;

            if((appearance.VisFlags & VisFlags.Underlay) == 0)
                (overContents ??= new(visContents.Length)).Add(visContentEntity);
            else
                (underContents ??= new(visContents.Length)).Add(visContentEntity);
        }

        //underlay vis_contents are rendered first, before the underlays even
        if(underContents is not null) {
            foreach(var visContentEntity in underContents) {
                var sprite = _spriteQuery.GetComponent(visContentEntity);
                ProcessIconComponents(sprite.Icon, position, visContentEntity, false, true, ref tieBreaker, result, seeVis, current, keepTogether);
            }
        }

        //underlays - colour, alpha, and transform are inherited, but filters aren't
        //underlays are sorted in reverse order to overlays
        for(int underlayIndex = icon.Underlays.Count-1; underlayIndex >= 0; underlayIndex--) {
            DreamIcon underlay = icon.Underlays[underlayIndex];
            if (underlay.Appearance == null)
                continue;

            tieBreaker++;

            // KEEP_APART flag or on a different plane than the parent atom (implicitly treated as KEEP_APART)
            var keepApart = underlay.Appearance.Plane != icon.Appearance.Plane ||
                            (underlay.Appearance.AppearanceFlags & AppearanceFlags.KeepApart) != 0;

            if (!keepTogether || keepApart) { //KEEP_TOGETHER wasn't set on our parent, or KEEP_APART
                ProcessIconComponents(underlay, current.Position, uid, isScreen, false, ref tieBreaker, result, seeVis, current);
            } else {
                current.KeepTogetherGroup ??= new();
                ProcessIconComponents(underlay, current.Position, uid, isScreen, false, ref tieBreaker, current.KeepTogetherGroup, seeVis, current, keepTogether);
            }
        }

        tieBreaker++;
        current.TieBreaker = tieBreaker;

        //overlays - colour, alpha, and transform are inherited, but filters aren't
        foreach (DreamIcon overlay in icon.Overlays) {
            if (overlay.Appearance == null)
                continue;

            tieBreaker++;

            // KEEP_APART flag or on a different plane than the parent atom (implicitly treated as KEEP_APART)
            var keepApart = overlay.Appearance.Plane != icon.Appearance.Plane ||
                            (overlay.Appearance.AppearanceFlags & AppearanceFlags.KeepApart) != 0;

            if (!keepTogether || keepApart) { //KEEP_TOGETHER wasn't set on our parent, or KEEP_APART
                ProcessIconComponents(overlay, current.Position, uid, isScreen, false, ref tieBreaker, result, seeVis, current);
            } else {
                current.KeepTogetherGroup ??= new();
                ProcessIconComponents(overlay, current.Position, uid, isScreen, false, ref tieBreaker, current.KeepTogetherGroup, seeVis, current, keepTogether);
            }
        }

        //client images act as either an overlay or replace the main icon
        //notably they cannot be applied to overlays, so don't check for them if this is an under/overlay
        //note also that we use turfCoords and not current.Position because we want world-coordinates, not screen coordinates. This is only used for turfs.
        if(parentIcon == null && _imagesSystem.TryGetClientImages(current.Uid, turfCoords, out List<NetEntity>? attachedClientImages)){
            foreach(NetEntity ciNetEntity in attachedClientImages) {
                EntityUid imageEntity = _entityManager.GetEntity(ciNetEntity);
                if (!_spriteQuery.TryGetComponent(imageEntity, out var sprite))
                    continue;
                if(sprite.Icon.Appearance == null)
                    continue;
                if(sprite.Icon.Appearance.Override) {
                    // Drawn in place of the whole atom at the top of this method; only additive images remain here.
                    continue;
                } else
                    ProcessIconComponents(sprite.Icon, current.Position, uid, isScreen, false, ref tieBreaker, result, seeVis, current);
            }
        }

        // overlay vis_contents are rendered last
        if(overContents is not null) {
            foreach(var visContentEntity in overContents) {
                var sprite = _spriteQuery.GetComponent(visContentEntity);
                ProcessIconComponents(sprite.Icon, position, visContentEntity, false, true, ref tieBreaker, result, seeVis, current, keepTogether);
            }
        }

        //maptext is basically just an image of rendered text added as an overlay
        if(icon.Appearance.Maptext != null){ //if has maptext
            RendererMetaData maptext = RentRendererMetaData();
            maptext.MainIcon = icon;
            maptext.Position = current.Position;
            maptext.Uid = current.Uid;
            maptext.ClickUid = current.Uid;
            maptext.IsScreen = current.IsScreen;
            tieBreaker++;
            maptext.TieBreaker = tieBreaker;
            maptext.Plane = current.Plane;
            maptext.Layer = current.Layer;
            maptext.RenderSource = null;
            maptext.RenderTarget = null;
            maptext.MouseOpacity = current.MouseOpacity;
            maptext.TransformToApply = current.TransformToApply;
            maptext.ColorToApply = current.ColorToApply;
            maptext.ColorMatrixToApply = current.ColorMatrixToApply;
            maptext.AlphaToApply = current.AlphaToApply;
            maptext.BlendMode = current.BlendMode;

            maptext.AppearanceFlags = current.AppearanceFlags;
            maptext.AppearanceFlags &= ~AppearanceFlags.PlaneMaster; //doesn't make sense for maptext

            maptext.Maptext = icon.Appearance.Maptext;
            maptext.MaptextSize = icon.Appearance.MaptextSize;
            maptext.Position += icon.Appearance.MaptextOffset/(float)IconSize;
            result.Add(maptext);
        }

        //query entity for particles component - check for parent to make sure this is the top level entity
        if(parentIcon is null && _particlesManager.TryGetParticleSystem(uid, out var particlesSystem)){
            current.Particles = particlesSystem;
        }

        //flatten KeepTogetherGroup. Done here so we get implicit recursive iteration down the tree.
        if (current.KeepTogetherGroup?.Count > 0) {
            List<RendererMetaData> flatKeepTogetherGroup = new List<RendererMetaData>(current.KeepTogetherGroup.Count);

            foreach (RendererMetaData ktItem in current.KeepTogetherGroup) {
                if (ktItem.KeepTogetherGroup != null)
                    flatKeepTogetherGroup.AddRange(ktItem.KeepTogetherGroup);

                flatKeepTogetherGroup.Add(ktItem);
                ktItem.KeepTogetherGroup = null; //might need to be Clear()
            }

            current.KeepTogetherGroup = flatKeepTogetherGroup;
        }

        result.Add(current);
    }

    public ShaderInstance GetBlendAndColorShader(RendererMetaData iconMetaData, bool ignoreColor = false, bool useOverlayMode = false) {
        BlendMode blendMode = useOverlayMode ? BlendMode.Overlay : iconMetaData.BlendMode;

        ColorMatrix colorMatrix;
        if (ignoreColor)
            colorMatrix = ColorMatrix.Identity;
        else
            colorMatrix = iconMetaData.ColorMatrixToApply;

        var blendAndColor = _blendModeInstances[blendMode];
        if (!iconMetaData.IsPlaneMaster && colorMatrix.Equals(ColorMatrix.Identity)) // We can get away with no duplication
            return blendAndColor;

        // RT's batching is a little broken and so we must duplicate the shader if we modify its parameters
        blendAndColor = blendAndColor.Duplicate();
        blendAndColor.SetParameter("colorMatrix", colorMatrix.GetMatrix4());
        blendAndColor.SetParameter("offsetVector", colorMatrix.GetOffsetVector());
        blendAndColor.SetParameter("isPlaneMaster", iconMetaData.IsPlaneMaster);
        return blendAndColor;
    }

    public void DrawIcon(DrawingHandleWorld handle, Vector2i renderTargetSize, RendererMetaData iconMetaData, Vector2 positionOffset) {
        DreamIcon? icon = iconMetaData.MainIcon;
        if (icon == null)
            return;

        //KEEP_TOGETHER groups
        if (iconMetaData.KeepTogetherGroup?.Count > 0) {
            // Big enough for every overlay and underlay of the group: the farthest one's offset plus its own size on
            // each side of the main icon, and at least 128 pixels (room for transforms), capped at 32 tiles a side.
            Vector2 farthest = Vector2.Zero;
            foreach (var ktItem in iconMetaData.KeepTogetherGroup) {
                var itemSize = (Vector2)(ktItem.MainIcon?.DMI?.IconSize ?? new Vector2i(IconSize, IconSize));
                var offset = Vector2.Abs((ktItem.Position + ktItem.RenderPosOffset - iconMetaData.Position) * IconSize
                                         + (ktItem.MainIcon?.TextureRenderOffset ?? Vector2.Zero));
                farthest = Vector2.Max(farthest, offset + itemSize);
            }

            int tilesX = Math.Clamp((int)MathF.Ceiling(farthest.X / IconSize) + 1, 4, 32);
            int tilesY = Math.Clamp((int)MathF.Ceiling(farthest.Y / IconSize) + 1, 4, 32);
            Vector2i ktSize = new Vector2i(tilesX * 2 * IconSize, tilesY * 2 * IconSize) + (iconMetaData.MainIcon?.DMI?.IconSize ?? (0,0));
            iconMetaData.TextureOverride = ProcessKeepTogether(handle, iconMetaData, ktSize);
            iconMetaData.RenderPosOffset -= ((ktSize/IconSize) - Vector2.One) * new Vector2(0.5f); //correct for KT group texture offset
        }

        //Maptext
        if (!string.IsNullOrWhiteSpace(iconMetaData.Maptext)) {
            var maptextSize = iconMetaData.MaptextSize!.Value;
            if (maptextSize.X == 0)
                maptextSize.X = 32;
            if (maptextSize.Y == 0)
                maptextSize.Y = 32;

            var renderTarget = _renderTargetPool.Rent(maptextSize);

            _mapTextRenderer.RenderToTarget(handle, renderTarget, iconMetaData.Maptext);
            _renderTargetPool.ReturnAtEndOfFrame(renderTarget);
            iconMetaData.TextureOverride = renderTarget.Texture;
        }

        var frame = iconMetaData.GetTexture(this, handle);
        var pixelPosition = (iconMetaData.Position + (positionOffset + iconMetaData.RenderPosOffset)) * IconSize;

        //if frame is null, this doesn't require a draw, so return NOP
        if (frame == null)
            return;

        if (iconMetaData.MainIcon != null)
            pixelPosition += iconMetaData.MainIcon.TextureRenderOffset;

        // BYOND samples an icon bilinearly when its transform rotates, scales or skews it, unless the icon itself
        // has PIXEL_SCALE (not inherited by overlays). The icon is copied into a bilinear render target with one
        // transparent pixel around it, so its edges blend and no neighbouring frame of the DMI bleeds in.
        if (_smoothTransforms && NeedsBilinearSampling(iconMetaData)) {
            frame = SmoothCopy(handle, frame);
            pixelPosition -= Vector2.One;
        }

        handle.UseShader(GetBlendAndColorShader(iconMetaData, ignoreColor: true));

        handle.SetTransform(CalculateDrawingMatrix(iconMetaData.TransformToApply, pixelPosition, frame.Size, renderTargetSize));

        Color colorToApply = iconMetaData.ColorToApply;
        colorToApply.A *= iconMetaData.AlphaToApply;

        handle.DrawTextureRect(frame, Box2.FromDimensions(Vector2.Zero, frame.Size), colorToApply);

        if (iconMetaData.Particles is not null) {
            handle.UseShader(GetBlendAndColorShader(iconMetaData, ignoreColor: true));
            iconMetaData.Particles.Draw(handle, CalculateDrawingMatrix(iconMetaData.TransformToApply, pixelPosition, iconMetaData.Particles.RenderSize, renderTargetSize));
        }
    }

    private static bool NeedsBilinearSampling(RendererMetaData iconMetaData) {
        if ((iconMetaData.AppearanceFlags & AppearanceFlags.PixelScale) != 0)
            return false;

        var transform = iconMetaData.TransformToApply;
        const float epsilon = 0.0001f;
        return MathF.Abs(transform.M11 - 1) > epsilon || MathF.Abs(transform.M12) > epsilon ||
               MathF.Abs(transform.M21) > epsilon || MathF.Abs(transform.M22 - 1) > epsilon;
    }

    private Texture SmoothCopy(DrawingHandleWorld handle, Texture frame) {
        _smoothRenderTargetPool ??= new RenderTargetPool(_clyde, filtered: true);

        var copy = _smoothRenderTargetPool.Rent(frame.Size + new Vector2i(2, 2));
        handle.RenderInRenderTarget(copy, () => {
            handle.UseShader(null);
            handle.SetTransform(CreateRenderTargetFlipMatrix(copy.Size, Vector2.One));
            handle.DrawTextureRect(frame, new Box2(Vector2.Zero, frame.Size));
        }, Color.Black.WithAlpha(0)); // Color.Transparent is white: blended into the edges it drew a light halo

        _smoothRenderTargetPool.ReturnAtEndOfFrame(copy);
        return copy.Texture;
    }

    /// <summary>
    /// Recreate all our render targets if our viewport size has changed.
    /// Also clears the mouse map and base render target.
    /// </summary>
    private void RefreshRenderTargets(DrawingHandleWorld handle, Vector2i size) {
        if (_baseRenderTarget == null || _baseRenderTarget.Size != size) {
            _baseRenderTarget?.Dispose();
            _mouseMapRenderTarget?.Dispose();
            _baseRenderTarget = _clyde.CreateRenderTarget(size, new(RenderTargetColorFormat.Rgba8Srgb), name: "Base Render Target");
            _mouseMapRenderTarget = _clyde.CreateRenderTarget(size, new(RenderTargetColorFormat.Rgba8Srgb), name: "MouseMap");

            foreach (var (planeId, plane) in Planes) {
                plane.SetMainRenderTarget(_clyde.CreateRenderTarget(size, new(RenderTargetColorFormat.Rgba8Srgb), name: $"Plane {planeId}"));
            }
        } else {
            // Clear the mouse map lookup dictionary
            MouseMapLookup.Clear();
        }
    }

    private void ClearPlanes() {
        foreach (var pair in Planes) {
            var plane = pair.Value;

            // We can remove the plane if there was nothing on it last frame
            if (plane.Sprites.Count == 0 && plane.Master == null) {
                plane.Dispose();
                Planes.Remove(pair.Key);
                continue;
            }

            plane.Clear();
        }
    }

    private DreamPlane GetPlane(int planeIndex, Vector2i viewportSize) {
        if (Planes.TryGetValue(planeIndex, out var plane))
            return plane;

        var renderTarget = _clyde.CreateRenderTarget(viewportSize, new(RenderTargetColorFormat.Rgba8Srgb), name: $"Plane {planeIndex}");

        plane = new(renderTarget);
        Planes.Add(planeIndex, plane);
        _sawmill.Verbose($"Created plane {planeIndex}");
        return plane;
    }

    private void ProcessSprites(DrawingHandleWorld handle, Vector2i viewportSize, Box2 worldAABB) {
        using var _ = _prof.Group("process sprites / draw render targets");

        //all sprites with render targets get handled first - these are ordered by sprites.Sort(), so we can just iterate normally
        foreach (var sprite in _spriteContainer) {
            var plane = GetPlane(sprite.Plane, viewportSize);

            if (!string.IsNullOrEmpty(sprite.RenderTarget)) {
                //if this sprite has a render target, draw it to a slate instead. If it needs to be drawn on the map, a second sprite instance will already have been created for that purpose
                if (!RenderSourceLookup.TryGetValue(sprite.RenderTarget, out var tmpRenderTarget)) {
                    var size = sprite.IsPlaneMaster ? viewportSize : sprite.MainIcon?.DMI?.IconSize ?? viewportSize;
                    tmpRenderTarget = _renderTargetPool.Rent(size);
                    RenderSourceLookup.Add(sprite.RenderTarget, tmpRenderTarget);
                    _renderTargetPool.ReturnAtEndOfFrame(tmpRenderTarget);
                }

                if (sprite.IsPlaneMaster) { //if this is also a plane master
                    sprite.Position = Vector2.Zero; //plane masters should not have a position offset
                    plane.Master = sprite;
                    plane.SetTemporaryRenderTarget(tmpRenderTarget);
                } else { //if not a plane master, draw the sprite to the render target
                    //note we don't draw this to the mouse-map because that's handled when the RenderTarget is used as a source later
                    DrawOnRenderTarget(handle, tmpRenderTarget, sprite);
                }
            } else { //We are no longer dealing with RenderTargets, just regular old planes, so we collect the draw actions for batching
                //if this is a plane master then we don't render it, we just set it as the plane's master
                if (sprite.IsPlaneMaster) {
                    sprite.Position = Vector2.Zero; //plane masters should not have a position offset
                    plane.Master = sprite;

                    continue;
                }

                //add this sprite for rendering
                plane.Sprites.Add(sprite);
            }
        }
    }

    /// <summary>
    /// Used by <see cref="ProcessSprites"/> to render an icon onto its render_target.
    /// In a separate method to prevent unused closure allocations.
    /// </summary>
    private void DrawOnRenderTarget(DrawingHandleWorld handle, IRenderTarget renderTarget, RendererMetaData sprite) {
        handle.RenderInRenderTarget(renderTarget, () => {
            //draw the sprite centered on the RenderTarget
            DrawIcon(handle, renderTarget.Size, sprite, -sprite.Position);
        }, new Color());
    }

    /// <summary>
    /// The planes in the order their contents must be rendered: a plane that reads another plane's render target
    /// (a relay sprite's render_source, or a plane master filter's render_source such as an alpha mask) comes after
    /// that plane, whatever their numbers; otherwise by plane number. Rendering strictly by number gave a lower
    /// plane the previous frame of a higher one (the HUD relayed one frame late, light masks a frame behind).
    /// </summary>
    private List<int> OrderPlanesByRenderSources() {
        var producer = new Dictionary<string, int>();
        foreach (var (index, plane) in Planes) {
            if (plane.Master?.RenderTarget is { Length: > 0 } target)
                producer[target] = index;
        }

        var dependsOn = new Dictionary<int, HashSet<int>>();
        void AddDependency(int consumer, string? source) {
            if (string.IsNullOrEmpty(source) || !producer.TryGetValue(source, out var source_plane) || source_plane == consumer)
                return;
            if (!dependsOn.TryGetValue(consumer, out var set))
                dependsOn[consumer] = set = new HashSet<int>();
            set.Add(source_plane);
        }

        foreach (var (index, plane) in Planes) {
            foreach (var sprite in plane.Sprites) {
                if (sprite.HasRenderSource)
                    AddDependency(index, sprite.RenderSource);
            }

            if (plane.Master?.MainIcon?.Appearance?.Filters is { } filters) {
                foreach (var filter in filters) {
                    AddDependency(index, filter switch {
                        DreamFilterAlpha alpha => alpha.RenderSource,
                        DreamFilterDisplace displace => displace.RenderSource,
                        DreamFilterLayer layer => layer.RenderSource,
                        _ => null
                    });
                }
            }
        }

        var order = new List<int>(Planes.Count);
        var done = new HashSet<int>();
        var remaining = Planes.Keys.Order().ToList();
        while (remaining.Count > 0) {
            var next = remaining.FindIndex(index => !dependsOn.TryGetValue(index, out var needs) || needs.All(done.Contains));
            if (next < 0)
                next = 0; // a dependency loop: fall back to plane order for what is left
            order.Add(remaining[next]);
            done.Add(remaining[next]);
            remaining.RemoveAt(next);
        }

        return order;
    }

    private void DrawPlanes(DrawingHandleWorld handle, Box2 worldAABB) {
        using (var _ = _prof.Group("draw planes map")) {
            // Each plane's contents first, sources before the planes that read them...
            foreach (int planeIndex in OrderPlanesByRenderSources())
                Planes[planeIndex].Draw(this, handle, worldAABB);

            // ...then composited onto the map by plane number, which is the layering.
            handle.RenderInRenderTarget(_baseRenderTarget!, () => {
                foreach (int planeIndex in Planes.Keys.Order()) {
                    var plane = Planes[planeIndex];

                    if (plane.Master != null) {
                        // Don't draw this to the base render target if it has a RenderTarget starting with '*'
                        if (plane.Master.RenderTarget?.StartsWith('*') is true)
                            continue;

                        plane.Master.TextureOverride = plane.RenderTarget.Texture;
                        DrawIcon(handle, _baseRenderTarget!.Size, plane.Master, Vector2.Zero);
                    } else {
                        handle.UseShader(null);
                        handle.SetTransform(CreateRenderTargetFlipMatrix(_baseRenderTarget!.Size, Vector2.Zero));
                        handle.DrawTextureRect(plane.RenderTarget.Texture, Box2.FromTwoPoints(Vector2.Zero, _baseRenderTarget.Size));
                    }
                }
            }, new Color());
        }

        // TODO: Can this only be done once the user clicks?
        using (_prof.Group("draw planes mouse map")) {
            handle.RenderInRenderTarget(_mouseMapRenderTarget!, () => {
                foreach (int planeIndex in Planes.Keys.Order())
                    Planes[planeIndex].DrawMouseMap(handle, this, _mouseMapRenderTarget!.Size, worldAABB);
            }, new Color());
        }

        IssueHoverReadback();
    }

    private void CollectVisibleSprites(ViewAlgorithm.Tile?[,] tiles, EntityUid gridUid, MapGridComponent grid, TileRef eyeTile, sbyte seeVis, SightFlags sight, Box2 worldAABB) {
        _spriteContainer.Clear();

        // This exists purely because the tiebreaker var needs to exist somewhere
        // It's set to 0 again before every unique call to ProcessIconComponents
        int tValue;

        // sight & BLIND: nothing of the map is drawn, only screen objects (the HUD), as in BYOND.
        var blind = (sight & SightFlags.Blind) != 0;

        // Visible turf sprites
        foreach (var tile in tiles) {
            if (tile == null || blind)
                continue;
            if (!tile.IsVisible && (sight & SightFlags.SeeTurfs) == 0)
                continue;

            Vector2i tilePos = eyeTile.GridIndices + (tile.DeltaX, tile.DeltaY);
            TileRef tileRef = _mapSystem.GetTileRef(gridUid, grid, tilePos);
            MapCoordinates worldPos = _mapSystem.GridTileToWorld(gridUid, grid, tilePos);
            var flick = _appearanceSystem.GetTurfFlick(tilePos.X, tilePos.Y, (int) worldPos.MapId);

            tValue = 0;
            //pass the turf coords for client.images lookup
            Vector3 turfCoords = new Vector3(tileRef.X, tileRef.Y, (int) worldPos.MapId);
            ProcessIconComponents(_appearanceSystem.GetTurfIcon((uint)tileRef.Tile.TypeId), worldPos.Position - Vector2.One, EntityUid.Invalid, false, false, ref tValue, _spriteContainer, seeVis, turfCoords: turfCoords, flick: flick);
        }

        // Visible entities
        using (var _ = _prof.Group("process entities")) {
            EntitiesSeen.Clear();
            foreach (EntityUid entity in EntitiesInView) {
                // TODO use a sprite tree.
                if (!_spriteQuery.TryGetComponent(entity, out var sprite))
                    continue;
                if (blind)
                    continue;

                var transform = _xformQuery.GetComponent(entity);
                if (!_spriteSystem.IsVisible(sprite, transform, seeVis, worldAABB))
                    continue;

                var worldPos = _transformSystem.GetWorldPosition(transform);

                // Check for visibility if the eye doesn't have SEE_OBJS or SEE_MOBS
                // TODO: Differentiate between objs and mobs
                if ((sight & (SightFlags.SeeObjs|SightFlags.SeeMobs)) == 0 && _tileInfo != null) {
                    var tilePos = _mapSystem.WorldToTile(gridUid, grid, worldPos) - eyeTile.GridIndices + _interfaceManager.View.Center + 1;
                    if (tilePos.X < 0 || tilePos.Y < 0 || tilePos.X >= _tileInfo.GetLength(0) || tilePos.Y >= _tileInfo.GetLength(1))
                        continue;

                    var tile = tiles[tilePos.X, tilePos.Y];
                    if (tile?.IsVisible is not true)
                        continue;
                }

                var flick = _appearanceSystem.GetMovableFlick(entity);

                EntitiesSeen.Add(entity);
                tValue = 0;
                ProcessIconComponents(sprite.Icon, worldPos - new Vector2(0.5f), entity, false, false, ref tValue, _spriteContainer, seeVis, flick: flick);
            }
        }

        // Screen objects
        if (ScreenOverlayEnabled) {
            using var _ = _prof.Group("screen objects");

            // Tiles cut off at each side when the map is drawn bigger than its control (LEFT/TOP/... follow the visible edge).
            var view = _interfaceManager.View;
            var visible = _interfaceManager.DefaultMap?.Viewport.VisibleFraction ?? Vector2.One;
            var hiddenTiles = new Vector2(view.Width * (1f - visible.X) / 2f, view.Height * (1f - visible.Y) / 2f);

            foreach (EntityUid uid in _screenOverlaySystem.ScreenObjects) {
                if (!_entityManager.TryGetComponent(uid, out DMISpriteComponent? sprite) || sprite.ScreenLocation == null)
                    continue;
                if (!_spriteSystem.IsVisible(sprite, null, seeVis, null))
                    continue;
                if (sprite.ScreenLocation.MapControl != null) // Don't render screen objects meant for other map controls
                    continue;

                Vector2i dmiIconSize = sprite.Icon.DMI?.IconSize ?? new(IconSize, IconSize);
                Vector2 position = sprite.ScreenLocation.GetViewPosition(worldAABB.BottomLeft, view, IconSize, dmiIconSize, hiddenTiles);
                Vector2 iconSize = sprite.Icon.DMI == null ? Vector2.Zero : sprite.Icon.DMI.IconSize / (float)IconSize;

                // "A to B": BYOND resolves both ends with their anchors ("WEST,SOUTH to EAST,NORTH" spans the whole
                // view) and tiles the icon between them. Counting from the raw offsets gave one tile for any
                // anchored range.
                int repeatX = 1, repeatY = 1;
                if (sprite.ScreenLocation.Range is { } range && iconSize.X > 0 && iconSize.Y > 0) {
                    Vector2 end = range.GetViewPosition(worldAABB.BottomLeft, view, IconSize, dmiIconSize, hiddenTiles);
                    repeatX = Math.Max(1, (int)MathF.Floor((end.X - position.X) / iconSize.X + 0.001f) + 1);
                    repeatY = Math.Max(1, (int)MathF.Floor((end.Y - position.Y) / iconSize.Y + 0.001f) + 1);
                }

                for (int x = 0; x < repeatX; x++) {
                    for (int y = 0; y < repeatY; y++) {
                        tValue = 0;
                        ProcessIconComponents(sprite.Icon, position + iconSize * new Vector2(x, y), uid, true, false, ref tValue, _spriteContainer, seeVis);
                    }
                }
            }
        }

        using (_prof.Group("sort sprites")) {
            _spriteContainer.Sort();
        }
    }

    private RendererMetaData RentRendererMetaData() {
        RendererMetaData result;
        if (_rendererMetaDataRental.Count == 0)
            result = new RendererMetaData();
        else {
            result = _rendererMetaDataRental.Pop();
            result.Reset();
        }

        _rendererMetaDataToReturn.Push(result);
        return result;
    }

    /// <summary>
    /// Collect all of an icon's keep-together group and render them into one texture.
    /// </summary>
    private Texture ProcessKeepTogether(DrawingHandleWorld handle, RendererMetaData iconMetaData, Vector2i size) {
        //store the parent's transform, color, blend, and alpha - then clear them for drawing to the render target
        Matrix3x2 ktParentTransform = iconMetaData.TransformToApply;
        Color ktParentColor = iconMetaData.ColorToApply;
        float ktParentAlpha = iconMetaData.AlphaToApply;
        BlendMode ktParentBlendMode = iconMetaData.BlendMode;

        iconMetaData.TransformToApply = Matrix3x2.Identity;
        iconMetaData.ColorToApply = Color.White;
        iconMetaData.AlphaToApply = 1f;
        iconMetaData.BlendMode = BlendMode.Default;

        List<RendererMetaData> ktItems = new List<RendererMetaData>(iconMetaData.KeepTogetherGroup!.Count + 1) {
            iconMetaData
        };
        ktItems.AddRange(iconMetaData.KeepTogetherGroup);
        iconMetaData.KeepTogetherGroup.Clear();

        ktItems.Sort();
        //draw it onto an additional render target that we can return immediately for correction of transform
        IRenderTexture tempTexture = _renderTargetPool.Rent(size);

        handle.RenderInRenderTarget(tempTexture, () => {
            foreach (RendererMetaData ktItem in ktItems) {
                //draw the icon in the centre of the KT render target, based on the main icon position
                DrawIcon(handle, tempTexture.Size, ktItem, -iconMetaData.Position+((tempTexture.Size/IconSize) - Vector2.One) * new Vector2(0.5f));
            }
        }, Color.Transparent);

        //but keep the handle to the final KT group's render target so we don't override it later in the render cycle
        IRenderTexture ktTexture = _renderTargetPool.Rent(tempTexture.Size);
        handle.RenderInRenderTarget(ktTexture, () => {
            handle.UseShader(null);
            handle.SetTransform(CreateRenderTargetFlipMatrix(tempTexture.Size, Vector2.Zero));
            handle.DrawTextureRect(tempTexture.Texture, new Box2(Vector2.Zero, tempTexture.Size));
        }, Color.Transparent);

        _renderTargetPool.ReturnAtEndOfFrame(tempTexture);

        //now restore the original color, alpha, blend, and transform so they can be applied to the render target as a whole
        iconMetaData.TransformToApply = ktParentTransform;
        iconMetaData.ColorToApply = ktParentColor;
        iconMetaData.AlphaToApply = ktParentAlpha;
        iconMetaData.BlendMode = ktParentBlendMode;

        _renderTargetPool.ReturnAtEndOfFrame(ktTexture);
        return ktTexture.Texture;
    }

    /// <summary>
    /// Creates a transformation matrix that counteracts RT's
    /// <see cref="DrawingHandleBase.RenderInRenderTarget(IRenderTarget,Action,System.Nullable{Robust.Shared.Maths.Color})"/> quirks
    /// <br/>
    /// If you are using render targets, you will almost certainly want to use this
    /// </summary>
    /// <param name="renderTargetSize">Size of the render target</param>
    /// <param name="renderPosition">The translation to draw the icon at</param>
    /// <remarks>Due to RT applying transformations out of order, render the icon at Vector2.Zero</remarks>
    public static Matrix3x2 CreateRenderTargetFlipMatrix(Vector2i renderTargetSize, Vector2 renderPosition) {
        // RT flips the texture when doing a RenderInRenderTarget(), so we use _flipMatrix to reverse it
        // We must also handle translations here, since RT applies its own transform in an unexpected order
        return FlipMatrix * Matrix3x2.CreateTranslation(renderPosition.X, renderTargetSize.Y - renderPosition.Y);
    }

    public static Matrix3x2 CalculateDrawingMatrix(Matrix3x2 transform, Vector2 pixelPosition, Vector2i frameSize, Vector2i renderTargetSize) {
        //extract scale component of transform
        Vector2 scaleFactors = new Vector2(
            MathF.Sqrt(MathF.Pow(transform.M11,2) + MathF.Pow(transform.M12,2)),
            MathF.Sqrt(MathF.Pow(transform.M21,2) + MathF.Pow(transform.M22,2))
        );
        transform.M11 /= scaleFactors.X;
        transform.M12 /= scaleFactors.X;
        transform.M21 /= scaleFactors.Y;
        transform.M22 /= scaleFactors.Y;

        // BYOND's transform is x' = a*x + b*y + c: the translation (c, f) is not scaled. Taken out here and added
        // after the scale; left inside, a scaled-and-moved icon moved by translation times scale.
        var translation = new Vector2(transform.M31, transform.M32);
        transform.M31 = 0;
        transform.M32 = 0;

        return
            Matrix3x2.CreateTranslation(-frameSize/2)  //translate to origin
            * transform                                       //rotate
            * Matrix3x2.CreateTranslation(frameSize/2)       //translate back to original position
            * Matrix3x2.CreateScale(scaleFactors)               //scale
            * Matrix3x2.CreateTranslation(translation)          //the transform's own translation, unscaled
            * CreateRenderTargetFlipMatrix(renderTargetSize, pixelPosition-((scaleFactors-Vector2.One)*frameSize/2)); //flip and apply scale-corrected translation
    }
}

#region Render Toggle Commands
public sealed class ToggleScreenOverlayCommand : IConsoleCommand {
    // ReSharper disable once StringLiteralTypo
    public string Command => "togglescreenoverlay";
    public string Description => "Toggle rendering of screen objects";
    public string Help => "";

    public void Execute(IConsoleShell shell, string argStr, string[] args) {
        if (args.Length != 0) {
            shell.WriteError("This command does not take any arguments!");
            return;
        }

        IOverlayManager overlayManager = IoCManager.Resolve<IOverlayManager>();
        if (overlayManager.TryGetOverlay(typeof(DreamViewOverlay), out var overlay) &&
            overlay is DreamViewOverlay screenOverlay) {
            screenOverlay.ScreenOverlayEnabled = !screenOverlay.ScreenOverlayEnabled;
        }
    }
}

public sealed class ToggleMouseOverlayCommand : IConsoleCommand {
    // ReSharper disable once StringLiteralTypo
    public string Command => "togglemouseoverlay";
    public string Description => "Toggle rendering of mouse click area for screen objects";
    public string Help => "";

    public void Execute(IConsoleShell shell, string argStr, string[] args) {
        if (args.Length != 0) {
            shell.WriteError("This command does not take any arguments!");
            return;
        }

        IOverlayManager overlayManager = IoCManager.Resolve<IOverlayManager>();
        if (overlayManager.TryGetOverlay(typeof(DreamViewOverlay), out var overlay) &&
            overlay is DreamViewOverlay screenOverlay) {
            screenOverlay.MouseMapRenderEnabled = !screenOverlay.MouseMapRenderEnabled;
        }
    }
}
#endregion
