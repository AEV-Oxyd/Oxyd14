using System.Numerics;
using Content.Shared.Mapping;
using Robust.Client.Graphics;
using Robust.Shared.Map;

namespace Content.Client.Mapping;

/// <summary>
/// Manages client-side state, interactive network selection, and network subscriptions
/// for the mapping Power, Atmos, and Router overlays.
/// </summary>
public sealed partial class ClientMappingNetworkOverlaySystem : EntitySystem
{
    [Dependency] private IOverlayManager _overlays = default!;

    private const float ClickHitRadiusSq = 0.65f * 0.65f;
    private const float RouterClickHitRadiusSq = 0.85f * 0.85f;

    private MappingNetworkOverlay? _overlay;
    private NetEntity _selectedAtmosAnchor;
    private string _selectedAtmosNodeName = string.Empty;
    private Vector2? _selectedAtmosClickWorld;
    private NetEntity _selectedPowerAnchor;
    private Vector2? _selectedPowerClickWorld;
    private NetEntity _selectedRouterEntity;
    private Vector2? _selectedRouterClickWorld;
    private NetEntity _selectedMachineEntity;
    private Vector2? _selectedMachineClickWorld;

    public MappingNetworkOverlayFlags ActiveFlags { get; private set; }
    public MappingNetworkOverlaySnapshotEvent? LatestSnapshot { get; private set; }
    public MappingAtmosNetData? SelectedAtmosNet { get; private set; }
    public MappingPowerNetData? SelectedPowerNet { get; private set; }
    public MappingRouterNodeData? SelectedRouter { get; private set; }
    public MappingMachineNodeData? SelectedMachine { get; private set; }
    public MappingMachineInspectDataEvent? SelectedMachineInspect { get; private set; }
    public string? RouterConfigStatus { get; private set; }
    public bool RouterConfigSuccess { get; private set; }
    public string? MachineConfigStatus { get; private set; }
    public bool MachineConfigSuccess { get; private set; }

    public event Action<MappingNetworkOverlaySnapshotEvent?>? SnapshotUpdated;
    public event Action? SelectionChanged;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<MappingNetworkOverlaySnapshotEvent>(OnSnapshot);
        SubscribeNetworkEvent<MappingConfigureRouterResultEvent>(OnConfigureRouterResult);
        SubscribeNetworkEvent<MappingMachineInspectDataEvent>(OnMachineInspectData);
        SubscribeNetworkEvent<MappingUpdateMachineConfigResultEvent>(OnUpdateMachineConfigResult);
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

        var selectionCleared = false;
        if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0 && SelectedAtmosNet != null)
        {
            ClearAtmosSelectionInternal();
            selectionCleared = true;
        }

        if ((ActiveFlags & MappingNetworkOverlayFlags.Power) == 0 && SelectedPowerNet != null)
        {
            ClearPowerSelectionInternal();
            selectionCleared = true;
        }

        if ((ActiveFlags & MappingNetworkOverlayFlags.Router) == 0 && SelectedRouter != null)
        {
            ClearRouterSelectionInternal();
            selectionCleared = true;
        }

        if ((ActiveFlags & MappingNetworkOverlayFlags.Machines) == 0 && SelectedMachine != null)
        {
            ClearMachineSelectionInternal();
            selectionCleared = true;
        }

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

        if (selectionCleared)
            SelectionChanged?.Invoke();
    }

    public void ClearAllOverlays(bool sendToServer = true)
    {
        var hadFlags = ActiveFlags != MappingNetworkOverlayFlags.None;
        var hadSelection = SelectedAtmosNet != null || SelectedPowerNet != null || SelectedRouter != null || SelectedMachine != null;

        ActiveFlags = MappingNetworkOverlayFlags.None;
        LatestSnapshot = null;
        ClearAtmosSelectionInternal();
        ClearPowerSelectionInternal();
        ClearRouterSelectionInternal();
        ClearMachineSelectionInternal();
        RemoveOverlay();

        if (sendToServer && hadFlags)
            RaiseNetworkEvent(new MappingNetworkOverlayToggleEvent(MappingNetworkOverlayFlags.None));

        SnapshotUpdated?.Invoke(null);
        if (hadSelection)
            SelectionChanged?.Invoke();
    }

    public void ClearSelection()
    {
        if (SelectedAtmosNet == null && SelectedPowerNet == null && SelectedRouter == null && SelectedMachine == null)
            return;

        ClearAtmosSelectionInternal();
        ClearPowerSelectionInternal();
        ClearRouterSelectionInternal();
        ClearMachineSelectionInternal();
        SelectionChanged?.Invoke();
    }

    public bool TrySelectAtWorldPos(MapId mapId, Vector2 worldPos)
    {
        var snapshot = LatestSnapshot;
        if (snapshot == null || snapshot.MapId != mapId)
            return false;

        MappingRouterNodeData? bestRouter = null;
        var bestRouterDistSq = RouterClickHitRadiusSq;

        if ((ActiveFlags & MappingNetworkOverlayFlags.Router) != 0)
        {
            foreach (var router in snapshot.Routers)
            {
                var distSq = (router.WorldPosition - worldPos).LengthSquared();
                if (distSq <= bestRouterDistSq)
                {
                    bestRouterDistSq = distSq;
                    bestRouter = router;
                }
            }
        }

        MappingPowerNetData? bestPower = null;
        var bestPowerDistSq = ClickHitRadiusSq;

        if ((ActiveFlags & MappingNetworkOverlayFlags.Power) != 0)
        {
            foreach (var net in snapshot.PowerNets)
            {
                var distSq = FindMinDistSq(net.NodeWorldPositions, worldPos);
                if (distSq <= bestPowerDistSq)
                {
                    bestPowerDistSq = distSq;
                    bestPower = net;
                }
            }
        }

        MappingAtmosNetData? bestAtmos = null;
        var bestAtmosDistSq = ClickHitRadiusSq;

        if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) != 0)
        {
            foreach (var net in snapshot.AtmosNets)
            {
                var distSq = FindMinDistSq(net.PipeWorldPositions, worldPos);
                if (distSq <= bestAtmosDistSq)
                {
                    bestAtmosDistSq = distSq;
                    bestAtmos = net;
                }
            }
        }

        MappingMachineNodeData? bestMachine = null;
        var bestMachineDistSq = ClickHitRadiusSq;

        if ((ActiveFlags & MappingNetworkOverlayFlags.Machines) != 0)
        {
            foreach (var machine in snapshot.Machines)
            {
                var distSq = (machine.WorldPosition - worldPos).LengthSquared();
                if (distSq <= bestMachineDistSq)
                {
                    bestMachineDistSq = distSq;
                    bestMachine = machine;
                }
            }
        }

        if (bestRouter == null && bestPower == null && bestAtmos == null && bestMachine == null)
            return false;

        if (bestMachine != null &&
            (bestRouter == null || bestMachineDistSq < bestRouterDistSq) &&
            (bestPower == null || bestMachineDistSq <= bestPowerDistSq + 0.04f) &&
            (bestAtmos == null || bestMachineDistSq <= bestAtmosDistSq + 0.04f))
        {
            ClearAtmosSelectionInternal();
            ClearPowerSelectionInternal();
            ClearRouterSelectionInternal();
            if (_selectedMachineEntity != bestMachine.Entity)
            {
                SelectedMachineInspect = null;
                MachineConfigStatus = null;
            }

            SelectedMachine = bestMachine;
            _selectedMachineEntity = bestMachine.Entity;
            _selectedMachineClickWorld = worldPos;
            RaiseNetworkEvent(new MappingInspectMachineEvent(bestMachine.Entity));
            SelectionChanged?.Invoke();
            return true;
        }

        // If a router is directly clicked and is at least as close as any cable/pipe, select the router
        if (bestRouter != null &&
            (bestPower == null || bestRouterDistSq <= bestPowerDistSq + 0.04f) &&
            (bestAtmos == null || bestRouterDistSq <= bestAtmosDistSq + 0.04f))
        {
            ClearAtmosSelectionInternal();
            ClearPowerSelectionInternal();
            ClearMachineSelectionInternal();
            if (_selectedRouterEntity != bestRouter.RouterEntity)
                RouterConfigStatus = null;
            SelectedRouter = bestRouter;
            _selectedRouterEntity = bestRouter.RouterEntity;
            _selectedRouterClickWorld = worldPos;
            SelectionChanged?.Invoke();
            return true;
        }

        bool pickAtmos;
        if (bestAtmos != null && bestPower != null)
        {
            if (MathF.Abs(bestAtmosDistSq - bestPowerDistSq) < 0.02f)
            {
                // If clicking a tile that has both a pipe and a cable, toggle between them
                pickAtmos = SelectedAtmosNet == null;
            }
            else
            {
                pickAtmos = bestAtmosDistSq < bestPowerDistSq;
            }
        }
        else
        {
            pickAtmos = bestAtmos != null;
        }

        if (pickAtmos && bestAtmos != null)
        {
            ClearPowerSelectionInternal();
            ClearRouterSelectionInternal();
            ClearMachineSelectionInternal();
            SelectedAtmosNet = bestAtmos;
            _selectedAtmosAnchor = bestAtmos.AnchorEntity;
            _selectedAtmosNodeName = bestAtmos.AnchorNodeName;
            _selectedAtmosClickWorld = worldPos;
        }
        else if (bestPower != null)
        {
            ClearAtmosSelectionInternal();
            ClearRouterSelectionInternal();
            ClearMachineSelectionInternal();
            SelectedPowerNet = bestPower;
            _selectedPowerAnchor = bestPower.AnchorEntity;
            _selectedPowerClickWorld = worldPos;
        }

        SelectionChanged?.Invoke();
        return true;
    }

    public void ColorSelectedAtmosNet(Color color)
    {
        if (SelectedAtmosNet is not { } net || !net.AnchorEntity.IsValid())
            return;

        RaiseNetworkEvent(new MappingColorAtmosNetEvent(
            net.AnchorEntity,
            net.AnchorNodeName,
            color.WithAlpha(1f)));
    }

    public void ConfigureSelectedRouter(string deviceGuid, string networkId, string networkPassword)
    {
        if (SelectedRouter is not { } router || !router.RouterEntity.IsValid())
            return;

        RaiseNetworkEvent(new MappingConfigureRouterEvent(
            router.RouterEntity,
            deviceGuid,
            networkId,
            networkPassword));
    }

    public void UpdateSelectedMachineConfig(List<MappingMachineFieldUpdate> updates)
    {
        if (SelectedMachine is not { } machine || !machine.Entity.IsValid() || updates.Count == 0)
            return;

        RaiseNetworkEvent(new MappingUpdateMachineConfigEvent(machine.Entity, updates));
    }

    private void OnMachineInspectData(MappingMachineInspectDataEvent ev)
    {
        if (SelectedMachine == null || SelectedMachine.Entity != ev.Entity)
            return;

        SelectedMachineInspect = ev;
        SelectionChanged?.Invoke();
    }

    private void OnUpdateMachineConfigResult(MappingUpdateMachineConfigResultEvent ev)
    {
        if (SelectedMachine == null || SelectedMachine.Entity != ev.Entity)
            return;

        MachineConfigSuccess = ev.Success;
        MachineConfigStatus = ev.Message;
        SelectionChanged?.Invoke();
    }

    private void OnConfigureRouterResult(MappingConfigureRouterResultEvent ev)
    {
        if (SelectedRouter == null || SelectedRouter.RouterEntity != ev.RouterEntity)
            return;

        RouterConfigSuccess = ev.Success;
        RouterConfigStatus = ev.Message;
        SelectionChanged?.Invoke();
    }

    private void OnSnapshot(MappingNetworkOverlaySnapshotEvent ev)
    {
        if (ActiveFlags == MappingNetworkOverlayFlags.None)
            return;

        LatestSnapshot = ev;
        var selectionUpdated = ReconcileSelections(ev);

        SnapshotUpdated?.Invoke(ev);
        if (selectionUpdated)
            SelectionChanged?.Invoke();
    }

    private bool ReconcileSelections(MappingNetworkOverlaySnapshotEvent ev)
    {
        var updated = false;

        if (SelectedAtmosNet != null)
        {
            MappingAtmosNetData? matched = null;
            if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) != 0)
            {
                if (_selectedAtmosAnchor.IsValid())
                {
                    foreach (var net in ev.AtmosNets)
                    {
                        if (net.AnchorEntity == _selectedAtmosAnchor &&
                            string.Equals(net.AnchorNodeName, _selectedAtmosNodeName, StringComparison.Ordinal))
                        {
                            matched = net;
                            break;
                        }
                    }
                }

                if (matched == null && _selectedAtmosClickWorld is { } clickPos)
                {
                    var bestDistSq = ClickHitRadiusSq;
                    foreach (var net in ev.AtmosNets)
                    {
                        var distSq = FindMinDistSq(net.PipeWorldPositions, clickPos);
                        if (distSq <= bestDistSq)
                        {
                            bestDistSq = distSq;
                            matched = net;
                        }
                    }
                }
            }

            if (matched != null)
            {
                SelectedAtmosNet = matched;
                _selectedAtmosAnchor = matched.AnchorEntity;
                _selectedAtmosNodeName = matched.AnchorNodeName;
            }
            else
            {
                ClearAtmosSelectionInternal();
            }

            updated = true;
        }

        if (SelectedPowerNet != null)
        {
            MappingPowerNetData? matched = null;
            if ((ActiveFlags & MappingNetworkOverlayFlags.Power) != 0)
            {
                if (_selectedPowerAnchor.IsValid())
                {
                    foreach (var net in ev.PowerNets)
                    {
                        if (net.AnchorEntity == _selectedPowerAnchor)
                        {
                            matched = net;
                            break;
                        }
                    }
                }

                if (matched == null && _selectedPowerClickWorld is { } clickPos)
                {
                    var bestDistSq = ClickHitRadiusSq;
                    foreach (var net in ev.PowerNets)
                    {
                        var distSq = FindMinDistSq(net.NodeWorldPositions, clickPos);
                        if (distSq <= bestDistSq)
                        {
                            bestDistSq = distSq;
                            matched = net;
                        }
                    }
                }
            }

            if (matched != null)
            {
                SelectedPowerNet = matched;
                _selectedPowerAnchor = matched.AnchorEntity;
            }
            else
            {
                ClearPowerSelectionInternal();
            }

            updated = true;
        }

        if (SelectedRouter != null)
        {
            MappingRouterNodeData? matched = null;
            if ((ActiveFlags & MappingNetworkOverlayFlags.Router) != 0)
            {
                if (_selectedRouterEntity.IsValid())
                {
                    foreach (var router in ev.Routers)
                    {
                        if (router.RouterEntity == _selectedRouterEntity)
                        {
                            matched = router;
                            break;
                        }
                    }
                }

                if (matched == null && _selectedRouterClickWorld is { } clickPos)
                {
                    var bestDistSq = RouterClickHitRadiusSq;
                    foreach (var router in ev.Routers)
                    {
                        var distSq = (router.WorldPosition - clickPos).LengthSquared();
                        if (distSq <= bestDistSq)
                        {
                            bestDistSq = distSq;
                            matched = router;
                        }
                    }
                }
            }

            if (matched != null)
            {
                SelectedRouter = matched;
                _selectedRouterEntity = matched.RouterEntity;
            }
            else
            {
                ClearRouterSelectionInternal();
            }

            updated = true;
        }

        if (SelectedMachine != null)
        {
            MappingMachineNodeData? matched = null;
            if ((ActiveFlags & MappingNetworkOverlayFlags.Machines) != 0)
            {
                if (_selectedMachineEntity.IsValid())
                {
                    foreach (var machine in ev.Machines)
                    {
                        if (machine.Entity == _selectedMachineEntity)
                        {
                            matched = machine;
                            break;
                        }
                    }
                }

                if (matched == null && _selectedMachineClickWorld is { } clickPos)
                {
                    var bestDistSq = ClickHitRadiusSq;
                    foreach (var machine in ev.Machines)
                    {
                        var distSq = (machine.WorldPosition - clickPos).LengthSquared();
                        if (distSq <= bestDistSq)
                        {
                            bestDistSq = distSq;
                            matched = machine;
                        }
                    }
                }
            }

            if (matched != null)
            {
                SelectedMachine = matched;
                _selectedMachineEntity = matched.Entity;
            }
            else
            {
                ClearMachineSelectionInternal();
            }

            updated = true;
        }

        return updated;
    }

    private void ClearAtmosSelectionInternal()
    {
        SelectedAtmosNet = null;
        _selectedAtmosAnchor = NetEntity.Invalid;
        _selectedAtmosNodeName = string.Empty;
        _selectedAtmosClickWorld = null;
    }

    private void ClearPowerSelectionInternal()
    {
        SelectedPowerNet = null;
        _selectedPowerAnchor = NetEntity.Invalid;
        _selectedPowerClickWorld = null;
    }

    private void ClearRouterSelectionInternal()
    {
        SelectedRouter = null;
        _selectedRouterEntity = NetEntity.Invalid;
        _selectedRouterClickWorld = null;
        RouterConfigStatus = null;
        RouterConfigSuccess = false;
    }

    private void ClearMachineSelectionInternal()
    {
        SelectedMachine = null;
        SelectedMachineInspect = null;
        _selectedMachineEntity = NetEntity.Invalid;
        _selectedMachineClickWorld = null;
        MachineConfigStatus = null;
        MachineConfigSuccess = false;
    }

    private static float FindMinDistSq(List<Vector2> points, Vector2 target)
    {
        var best = float.PositiveInfinity;
        for (var i = 0; i < points.Count; i++)
        {
            var distSq = (points[i] - target).LengthSquared();
            if (distSq < best)
                best = distSq;
        }

        return best;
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
