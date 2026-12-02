using OpenDreamRuntime.Procs;
using OpenDreamRuntime.Rendering;
using OpenDreamShared.Dream;
using Robust.Shared.Map;

namespace OpenDreamRuntime.Objects.Types;

[Virtual]
public class DreamObjectMovable : DreamObjectAtom {
    public EntityUid Entity;
    public readonly DMISpriteComponent SpriteComponent;
    public DreamObjectAtom? Loc;

    // TODO: Cache this shit. GetWorldPosition is slow.
    public Vector2i Position => (Vector2i?)TransformSystem?.GetWorldPosition(_transformComponent) ?? (0, 0);
    public int X => Position.X;
    public int Y => Position.Y;
    public int Z => (int)_transformComponent.MapID;

    private readonly TransformComponent _transformComponent;
    private readonly MovableContentsList _contents;

    /// <summary>
    /// The movables inside this one, in the order they entered, which is the order BYOND's contents list keeps.
    /// The transform's children are a hash set: after removals it reuses freed slots last-first, so reading contents
    /// from it reversed or shuffled the order (a refilled crate came back reversed).
    /// </summary>
    internal readonly List<DreamObjectMovable> ContentsOrder = new();

    // The bounding box (bound_x/bound_y/bound_width/bound_height; width/height -1 = one tile). As in BYOND, an object
    // whose box reaches past its own tile is also in the contents of every other turf the box covers (the wide
    // airlocks of FS13 block air on their second tile that way).
    private int _boundX, _boundY, _boundWidth = -1, _boundHeight = -1;
    private List<DreamObjectTurf>? _overlapTurfs;
    private string? _screenLoc;

    private string? ScreenLoc {
        get => _screenLoc;
        set => SetScreenLoc(value);
    }

    public DreamObjectParticles? Particles {
        get;
        set {
            if(field == value)
                return;

            if(field is not null) {
                field.DecRef();
                field.RemoveOwner(this);
            }

            field = value;

            if(value is not null) {
                value.AddOwner(this);
                value.IncRef();
            }
        }
    }

    public DreamObjectMovable(DreamObjectDefinition objectDefinition) : base(objectDefinition) {
        Entity = AtomManager.CreateMovableEntity(this);
        SpriteComponent = EntityManager.GetComponent<DMISpriteComponent>(Entity);
        AtomManager.SetSpriteAppearance((Entity, SpriteComponent), AtomManager.GetAppearanceFromDefinition(ObjectDefinition));

        _transformComponent = EntityManager.GetComponent<TransformComponent>(Entity);
        _contents = new MovableContentsList(ObjectTree.List.ObjectDefinition, this, _transformComponent);
    }

    public override void Initialize(DreamProcArguments args) {
        base.Initialize(args);

        ObjectDefinition.Variables["screen_loc"].TryGetValueAsString(out var screenLoc);
        ScreenLoc = screenLoc;

        if (EntityManager.TryGetComponent(Entity, out MetaDataComponent? metaData)) {
            MetaDataSystem?.SetEntityName(Entity, GetDisplayName(), metaData);
            MetaDataSystem?.SetEntityDescription(Entity, GetRTEntityDesc(), metaData);
        }

        _boundX = DefinitionBound("bound_x", 0);
        _boundY = DefinitionBound("bound_y", 0);
        _boundWidth = DefinitionBound("bound_width", -1);
        _boundHeight = DefinitionBound("bound_height", -1);

        args.GetArgument(0).TryGetValueAsDreamObject<DreamObjectAtom>(out var loc);
        SetLoc(loc); //loc is set before /New() is ever called
    }

    protected override void HandleDeletion() {
        SetLoc(null);
        WalkManager.StopWalks(this);
        Particles = null;
        // What is attached under this entity for its vis_contents must not be deleted with it
        DreamVisContentsList.DetachAllFrom(Entity, TransformSystem, MapManager.GetMapOrInvalid(MapId.Nullspace));
        DreamVisContentsList.ForgetAttached(Entity);
        AtomManager.DeleteMovableEntity(this);

        _contents.DecRef();
        _contents.Delete();
        base.HandleDeletion();
    }

    private int DefinitionBound(string varName, int unset) {
        return ObjectDefinition.Variables.TryGetValue(varName, out var defined) && defined.TryGetValueAsFloat(out var number)
            ? (int)number
            : unset;
    }

    private static int FloorDiv(int a, int b) => (int)Math.Floor(a / (double)b);

    private bool IsSingleTile => _boundX == 0 && _boundY == 0 &&
                                 (_boundWidth < 0 || _boundWidth == DreamManager.WorldInstance.IconSize) &&
                                 (_boundHeight < 0 || _boundHeight == DreamManager.WorldInstance.IconSize);

    /// <summary>The turfs the bounding box covers when standing on the given turf (that turf included).</summary>
    private IEnumerable<DreamObjectTurf> CoveredTurfs(DreamObjectTurf turf) {
        if (IsSingleTile) {
            yield return turf;
            yield break;
        }

        int tile = DreamManager.WorldInstance.IconSize;
        int width = Math.Max(_boundWidth < 0 ? tile : _boundWidth, 1);
        int height = Math.Max(_boundHeight < 0 ? tile : _boundHeight, 1);
        int x0 = turf.X + FloorDiv(_boundX, tile), x1 = turf.X + FloorDiv(_boundX + width - 1, tile);
        int y0 = turf.Y + FloorDiv(_boundY, tile), y1 = turf.Y + FloorDiv(_boundY + height - 1, tile);
        for (int y = y0; y <= y1; y++) {
            for (int x = x0; x <= x1; x++) {
                if (DreamMapManager.TryGetTurfAt((x, y), turf.Z, out var covered))
                    yield return covered;
            }
        }
    }

    /// <summary>Puts this object in the contents of the other turfs its bounding box covers, and out of the old ones.</summary>
    private void UpdateOverlapTurfs() {
        if (_overlapTurfs != null) {
            foreach (var old in _overlapTurfs)
                old.Cell.Movables.Remove(this);
            _overlapTurfs = null;
        }

        if (Loc is not DreamObjectTurf turf || IsSingleTile)
            return;

        foreach (var covered in CoveredTurfs(turf)) {
            if (covered == turf)
                continue;
            covered.Cell.Movables.Add(this);
            (_overlapTurfs ??= new()).Add(covered);
        }
    }

    protected override bool TryGetVar(string varName, out DreamValue value) {
        switch (varName) {
            // BYOND reports 0,0,0 for anything not standing directly on a turf (inside another object, or nowhere).
            case "x":
                value = new(Loc is DreamObjectTurf ? X : 0);
                return true;
            case "y":
                value = new(Loc is DreamObjectTurf ? Y : 0);
                return true;
            case "z":
                value = new(Loc is DreamObjectTurf ? Z : 0);
                return true;
            case "loc":
                Loc?.IncRef();
                value = new(Loc);
                return true;
            // The bounding box is stored as set; unset it is one tile at the object's own position, as in BYOND.
            // Movement and collision still use loc only; locs below lists the tiles the box covers.
            case "bound_x":
                value = new(_boundX);
                return true;
            case "bound_y":
                value = new(_boundY);
                return true;
            case "bound_width":
                value = new(_boundWidth < 0 ? DreamManager.WorldInstance.IconSize : _boundWidth);
                return true;
            case "bound_height":
                value = new(_boundHeight < 0 ? DreamManager.WorldInstance.IconSize : _boundHeight);
                return true;
            case "screen_loc":
                value = (ScreenLoc != null) ? new(ScreenLoc) : DreamValue.Null;
                return true;
            case "contents":
                _contents.IncRef();
                value = new(_contents);
                return true;
            case "locs": {
                // Every turf the bounding box covers when standing on a turf (FS13's wide doors block their other
                // tiles through this); otherwise just loc, and nothing when nowhere.
                DreamList locs = ObjectTree.CreateList();
                if (Loc is DreamObjectTurf turf) {
                    foreach (var covered in CoveredTurfs(turf))
                        locs.Add(new(covered));
                } else if (Loc != null) {
                    locs.Add(new(Loc));
                }

                value = new DreamValue(locs);
                return true;
            }
            case "particles":
                Particles?.IncRef();
                value = new(Particles);
                return true;
            default:
                return base.TryGetVar(varName, out value);
        }
    }

    protected override void SetVar(string varName, DreamValue value) {
        switch (varName) {
            case "bound_x":
            case "bound_y":
            case "bound_width":
            case "bound_height": {
                base.SetVar(varName, value);
                int number = value.TryGetValueAsFloat(out var f) ? (int)f : 0;
                switch (varName) {
                    case "bound_x": _boundX = number; break;
                    case "bound_y": _boundY = number; break;
                    case "bound_width": _boundWidth = value.IsNull ? -1 : number; break;
                    default: _boundHeight = value.IsNull ? -1 : number; break;
                }

                UpdateOverlapTurfs();
                break;
            }
            case "x":
            case "y":
            case "z": {
                // As in BYOND: null (or any non-number) counts as 0, which is off the map, so the object goes to
                // nullspace; the other two axes are what DM reads, which is 0 when not standing on a turf.
                bool onTurf = Loc is DreamObjectTurf;
                int newValue = value.TryGetValueAsFloat(out var number) ? (int)number : 0;
                int x = (varName == "x") ? newValue : (onTurf ? X : 0);
                int y = (varName == "y") ? newValue : (onTurf ? Y : 0);
                int z = (varName == "z") ? newValue : (onTurf ? Z : 0);

                DreamMapManager.TryGetTurfAt((x, y), z, out var newLoc);
                SetLoc(newLoc);
                break;
            }
            case "loc": {
                if (!value.TryGetValueAsDreamObject<DreamObjectAtom>(out var newLoc) && !value.IsNull)
                    throw new DMException($"Invalid loc {value}");

                SetLoc(newLoc);
                break;
            }
            case "name":
            case "desc": {
                base.SetVar(varName, value); // Let DreamObjectAtom do its own name/desc handling

                if (varName == "name") {
                    MetaDataSystem?.SetEntityName(Entity, GetDisplayName());
                } else {
                    value.TryGetValueAsString(out string? valueStr);

                    MetaDataSystem?.SetEntityDescription(Entity, valueStr ?? string.Empty);
                }

                break;
            }
            case "screen_loc":
                value.TryGetValueAsString(out var screenLoc);

                ScreenLoc = screenLoc;
                break;
            case "particles":
                value.TryGetValueAsDreamObject<DreamObjectParticles>(out var particles);

                Particles = particles;
                break;
            default:
                base.SetVar(varName, value);
                break;
        }
    }

    public void SetLoc(DreamObjectAtom? loc) {
        var oldLoc = Loc;

        loc?.IncRef();
        Loc?.DecRef();
        Loc = loc;
        if (oldLoc is DreamObjectMovable oldMovable)
            oldMovable.ContentsOrder.Remove(this);
        if (loc is DreamObjectMovable newMovable)
            newMovable.ContentsOrder.Add(this);
        if (_overlapTurfs != null || (loc is DreamObjectTurf && !IsSingleTile))
            UpdateOverlapTurfs();
        if (TransformSystem == null)
            return;

        if (DreamMapManager.TryGetCellAt(Position, Z, out var oldMapCell))
            oldMapCell.Movables.Remove(this);

        if (loc is DreamObjectArea area) { // Puts the atom on the area's first turf
            loc = null; // Nullspace if we can't find a turf

            // We don't actually keep track of area turfs currently
            // So do the classic BYOND trick of looping through every turf and checking its area :)
            // TODO: Remove this monstrosity
            for (int z = 1; z <= DreamMapManager.Levels; z++) {
                for (int x = 1; x <= DreamMapManager.Size.X; x++) {
                    for (int y = 1; y <= DreamMapManager.Size.Y; y++) {
                        if (!DreamMapManager.TryGetCellAt((x, y), z, out var cell))
                            continue;

                        if (cell.Area == area) {
                            loc = cell.Turf;
                            break;
                        }
                    }
                }
            }
        }

        switch (loc) {
            case DreamObjectTurf turf:
                TransformSystem.SetParent(Entity, DreamMapManager.GetZLevelEntity(turf.Z));
                TransformSystem.SetWorldPosition(Entity, new Vector2(turf.X, turf.Y));

                turf.Cell.Movables.Add(this);
                if (oldLoc is null)
                    IncRef();
                break;
            case DreamObjectMovable movable:
                TransformSystem.SetParent(Entity, movable.Entity);
                TransformSystem.SetLocalPosition(Entity, Vector2.Zero);
                if (oldLoc is null)
                    IncRef();
                break;
            case null:
                // Nowhere; an object attached under the owner of a vis_contents list it is in stays there (it is
                // sent to players with that owner)
                if (DreamVisContentsList.TryGetVisOwner(Entity, out var visOwner) && EntityManager.EntityExists(visOwner)) {
                    TransformSystem.SetParent(Entity, visOwner);
                    TransformSystem.SetLocalPosition(Entity, Vector2.Zero);
                } else {
                    TransformSystem.SetParent(Entity, MapManager.GetMapOrInvalid(MapId.Nullspace));
                }

                if (oldLoc is not null)
                    DecRef();
                break;
            default:
                throw new ArgumentException($"Invalid loc {loc}");
        }
    }

    private void SetScreenLoc(string? screenLoc) {
        _screenLoc = screenLoc;
        // No screen_loc means not drawn, as in BYOND (games hide HUD objects by nulling it); it used to become
        // (0,0) and draw one tile beyond the bottom-left corner of the view.
        AtomManager.SetMovableScreenLoc(this, !string.IsNullOrEmpty(screenLoc) ? new ScreenLocation(screenLoc) : null);
    }
}
