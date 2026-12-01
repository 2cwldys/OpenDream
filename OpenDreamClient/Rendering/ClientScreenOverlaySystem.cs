using OpenDreamShared.Rendering;

namespace OpenDreamClient.Rendering;

internal sealed partial class ClientScreenOverlaySystem : SharedScreenOverlaySystem {
    // Network ids, resolved when read: the add event for an object created in the same server tick can arrive before
    // the object itself, and resolving it then gave an invalid id, so the object never showed until it was re-added.
    private readonly HashSet<NetEntity> _screenObjects = new();
    private readonly List<EntityUid> _resolved = new();

    [Dependency] private IEntityManager _entityManager = default!;

    /// <summary>The screen objects that exist on this client right now.</summary>
    public IReadOnlyList<EntityUid> ScreenObjects {
        get {
            _resolved.Clear();
            foreach (var netEntity in _screenObjects) {
                if (_entityManager.TryGetEntity(netEntity, out var entity))
                    _resolved.Add(entity.Value);
            }

            return _resolved;
        }
    }

    public override void Initialize() {
        SubscribeNetworkEvent<AddScreenObjectEvent>(OnAddScreenObject);
        SubscribeNetworkEvent<RemoveScreenObjectEvent>(OnRemoveScreenObject);
    }

    public override void Shutdown() {
        _screenObjects.Clear();
        _resolved.Clear();
    }

    private void OnAddScreenObject(AddScreenObjectEvent e) {
        _screenObjects.Add(e.ScreenObject);
    }

    private void OnRemoveScreenObject(RemoveScreenObjectEvent e) {
        _screenObjects.Remove(e.ScreenObject);
    }
}
