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

        args.GetArgument(0).TryGetValueAsDreamObject<DreamObjectAtom>(out var loc);
        SetLoc(loc); //loc is set before /New() is ever called
    }

    protected override void HandleDeletion() {
        SetLoc(null);
        WalkManager.StopWalks(this);
        Particles = null;
        AtomManager.DeleteMovableEntity(this);

        _contents.DecRef();
        _contents.Delete();
        base.HandleDeletion();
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
            case "bound_width":
            case "bound_height":
                value = new(DreamManager.WorldInstance.IconSize); // TODO: Custom bounds support
                return true;
            case "screen_loc":
                value = (ScreenLoc != null) ? new(ScreenLoc) : DreamValue.Null;
                return true;
            case "contents":
                _contents.IncRef();
                value = new(_contents);
                return true;
            case "locs":
                // TODO: Unimplemented; just returns a list containing src.loc
                DreamList locs = ObjectTree.CreateList();
                locs.Add(new(Loc));

                value = new DreamValue(locs);
                return true;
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
                TransformSystem.SetParent(Entity, MapManager.GetMapOrInvalid(MapId.Nullspace));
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
