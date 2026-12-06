using OpenDreamShared.Dream;
using OpenDreamShared.Rendering;
using Robust.Shared.GameStates;

namespace OpenDreamRuntime.Rendering;

public sealed partial class DMISpriteSystem : EntitySystem {
    [Dependency] private ServerAppearanceSystem _appearance = default!;

    public override void Initialize() {
        SubscribeLocalEvent<DMISpriteComponent, ComponentGetState>(GetComponentState);
    }

    private void GetComponentState(EntityUid uid, DMISpriteComponent component, ref ComponentGetState args) {
        // Runs in the game state workers, for every player: an appearance that is already registered is its own
        // entry in the lookup, so its ID is used without taking the appearance lock
        uint? appearanceId = null;
        if (component.Appearance != null && !component.Appearance.TryGetId(out appearanceId))
            appearanceId = _appearance.AddAppearance(component.Appearance).MustGetId();

        args.State = new SharedDMISpriteComponent.DMISpriteComponentState(appearanceId, component.ScreenLocation);
    }

    public void SetSpriteAppearance(Entity<DMISpriteComponent> ent, MutableAppearance appearance, bool dirty = true) {
        DMISpriteComponent component = ent.Comp;
        component.Appearance = new ImmutableAppearance(appearance, _appearance);
        if(dirty)
            Dirty(ent, component);
    }

    public void SetSpriteAppearance(Entity<DMISpriteComponent> ent, ImmutableAppearance appearance) {
        ent.Comp.Appearance = appearance;
        Dirty(ent, ent.Comp);
    }

    public void SetSpriteScreenLocation(Entity<DMISpriteComponent> ent, ScreenLocation? screenLocation) {
        DMISpriteComponent component = ent.Comp;
        component.ScreenLocation = screenLocation;
        Dirty(ent, component);
    }
}
