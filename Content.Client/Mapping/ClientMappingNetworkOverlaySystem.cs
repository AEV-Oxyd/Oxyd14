using Content.Shared.Mapping;
using Robust.Client.Graphics;

namespace Content.Client.Mapping;

/// <summary>
/// Manages client-side state and network subscriptions for the mapping Power, Atmos, and Router overlays.
/// </summary>
public sealed partial class ClientMappingNetworkOverlaySystem : EntitySystem
{
    [Dependency] private IOverlayManager _overlays = default!;

    private MappingNetworkOverlay? _overlay;

    public MappingNetworkOverlayFlags ActiveFlags { get; private set; }
    public MappingNetworkOverlaySnapshotEvent? LatestSnapshot { get; private set; }

    public event Action<MappingNetworkOverlaySnapshotEvent?>? SnapshotUpdated;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<MappingNetworkOverlaySnapshotEvent>(OnSnapshot);
    }

    public override void Shutdown()
    {
        base.Shutdown();
        ClearAllOverlays(sendToServer: false);
    }

    public void SetFlag(MappingNetworkOverlayFlags flag, bool enabled)
    {
        var next = enabled ? (ActiveFlags | flag) : (ActiveFlags & ~flag);
        if (next == ActiveFlags)
            return;

        ActiveFlags = next;
        RaiseNetworkEvent(new MappingNetworkOverlayToggleEvent(ActiveFlags));

        if (ActiveFlags == MappingNetworkOverlayFlags.None)
        {
            RemoveOverlay();
            LatestSnapshot = null;
            SnapshotUpdated?.Invoke(null);
        }
        else
        {
            EnsureOverlay();
        }
    }

    public void ClearAllOverlays(bool sendToServer = true)
    {
        var hadFlags = ActiveFlags != MappingNetworkOverlayFlags.None;
        ActiveFlags = MappingNetworkOverlayFlags.None;
        LatestSnapshot = null;
        RemoveOverlay();

        if (sendToServer && hadFlags)
            RaiseNetworkEvent(new MappingNetworkOverlayToggleEvent(MappingNetworkOverlayFlags.None));

        SnapshotUpdated?.Invoke(null);
    }

    private void OnSnapshot(MappingNetworkOverlaySnapshotEvent ev)
    {
        if (ActiveFlags == MappingNetworkOverlayFlags.None)
            return;

        LatestSnapshot = ev;
        SnapshotUpdated?.Invoke(ev);
    }

    private void EnsureOverlay()
    {
        if (_overlay != null)
            return;

        _overlay = new MappingNetworkOverlay(this);
        _overlays.AddOverlay(_overlay);
    }

    private void RemoveOverlay()
    {
        if (_overlay == null)
            return;

        _overlays.RemoveOverlay(_overlay);
        _overlay = null;
    }
}
