using OpenDreamRuntime.Map;
using OpenDreamRuntime.Procs;
using OpenDreamShared.Dream;

namespace OpenDreamRuntime.Objects.Types;

public sealed class DreamObjectTurf : DreamObjectAtom {
    public readonly int X, Y, Z;
    public readonly TurfContentsList Contents;
    public ImmutableAppearance Appearance;
    public IDreamMapManager.Cell Cell;
    public bool IsDense;

    private bool _removedFromMap;
    private static int _lifetimeReports;

    /// <summary>
    /// A turf lives as long as its map cell, which holds a reference to it for that whole time, so reference counting
    /// never gets to destroy one; <see cref="RemoveFromMap"/> is the one way a turf really goes away.
    /// </summary>
    public override bool ShouldGarbageCollect => false;

    public DreamObjectTurf(DreamObjectDefinition objectDefinition, int x, int y, int z) : base(objectDefinition) {
        X = x;
        Y = y;
        Z = z;

        Cell = default!; // NEEDS to be set by DreamMapManager after creation
        Appearance = default!; // This will be set by DreamMapManager
        Contents = new TurfContentsList(ObjectTree.List.ObjectDefinition, this);
    }

    public override void Initialize(DreamProcArguments args) {
        base.Initialize(args);

        ObjectDefinition.TryGetVariable("density", out var density);
        IsDense = density.IsTruthy();
    }

    public void SetTurfType(DreamObjectDefinition objectDefinition) {
        if (!objectDefinition.IsSubtypeOf(ObjectTree.Turf))
            throw new DMException($"Cannot set turf's type to {objectDefinition.Type}");

        ObjectDefinition = objectDefinition;

        if (Variables != null) {
            foreach (var varValue in Variables.Values)
                varValue.DecRef();

            Variables?.Clear();
        }

        Initialize(new());
    }

    public void OnAreaChange(DreamObjectArea oldArea) {
        if (Cell == null!)
            return;

        using var newAppearance = Appearance.ToMutable();

        newAppearance.Overlays.Remove(oldArea.Appearance);
        DreamMapManager.SetTurfAppearance(this, newAppearance);
    }

    protected override void HandleDeletion() {
        Contents.DecRef();
        Contents.Delete();
        base.HandleDeletion();
    }

    /// <summary>
    /// Destroys this turf for real because its map cell is going away (the world shrank). Only the map manager calls this.
    /// </summary>
    public void RemoveFromMap() {
        _removedFromMap = true;
        Delete();
    }

    /// <summary>
    /// del() on a placed turf behaves as in BYOND: the turf becomes the world's default turf type and stays on the map.
    /// Destroying the object would leave a dead reference in its cell for every later range(), view() or var read to trip over.
    /// </summary>
    protected override bool ReplaceInsteadOfDelete() {
        if (_removedFromMap || Cell == null!)
            return false;

        if (_lifetimeReports++ < 10)
            Logger.GetSawmill("opendream.map").Warning($"del() on placed turf {ObjectDefinition.Type} at ({X},{Y},{Z}); it becomes the world's default turf");

        DreamMapManager.ResetTurf(this);
        return true;
    }

    protected override void OnRefCountZero() {
        // The cell's own reference keeps the count above zero, so reaching zero means a reference was released twice.
        if (_lifetimeReports++ < 10)
            Logger.GetSawmill("opendream.map").Warning($"Reference count of placed turf {ObjectDefinition.Type} at ({X},{Y},{Z}) dropped to zero; last release: {Environment.StackTrace}");
    }

    protected override bool TryGetVar(string varName, out DreamValue value) {
        switch (varName) {
            case "x":
                value = new(X);
                return true;
            case "y":
                value = new(Y);
                return true;
            case "z":
                value = new(Z);
                return true;
            case "loc":
                Cell.Area.IncRef();
                value = new(Cell.Area);
                return true;
            case "density":
                value = IsDense ? DreamValue.True : DreamValue.False;
                return true;
            case "contents":
                Contents.IncRef();
                value = new(Contents);
                return true;
            default:
                return base.TryGetVar(varName, out value);
        }
    }

    protected override void SetVar(string varName, DreamValue value) {
        switch (varName) {
            case "density":
                IsDense = value.IsTruthy();
                break;
            case "contents":
                Contents.Cut();

                if (value.TryGetValueAsDreamList(out var valueList)) {
                    foreach (DreamValue contentValue in valueList.Enumerate()) {
                        Contents.Add(contentValue);
                    }
                }

                break;
            default:
                base.SetVar(varName, value);
                break;
        }
    }
}
