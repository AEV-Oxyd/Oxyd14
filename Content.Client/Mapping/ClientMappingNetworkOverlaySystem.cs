using System.Numerics;
using Content.Shared.Mapping;
using Robust.Client.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Client.Mapping;

/// <summary>
/// Manages client-side state, interactive network selection, and network subscriptions
/// for the mapping Power, Atmos, and Router overlays.
/// </summary>
public sealed partial class ClientMappingNetworkOverlaySystem : EntitySystem
{
    [Dependency] private IOverlayManager _overlays = default!;
    [Dependency] private SharedMapSystem _maps = default!;

    private const float ClickHitRadiusSq = 0.65f * 0.65f;
    private const float AtmosDeviceClickHitRadiusSq = 0.45f * 0.45f;
    private const float AirAlarmClickHitRadiusSq = 0.55f * 0.55f;
    private const float RouterClickHitRadiusSq = 0.85f * 0.85f;
    private const float OverlapTieEpsilonSq = 0.02f;

    private MappingNetworkOverlay? _overlay;
    private NetEntity _selectedAtmosAnchor;
    private string _selectedAtmosNodeName = string.Empty;
    private Vector2? _selectedAtmosClickWorld;
    private readonly List<MappingAtmosDeviceData> _selectedAtmosDevices = new();
    private readonly HashSet<NetEntity> _selectedAtmosDeviceIds = new();
    private NetEntity _selectedAirAlarmEntity;
    private Vector2? _selectedAirAlarmClickWorld;
    private readonly List<Vector2> _selectedGasTileCenters = new();
    private readonly List<MappingGasTileTarget> _selectedGasTileTargets = new();
    private readonly HashSet<MappingGasTileTarget> _selectedGasTileKeys = new();
    private List<Entity<MapGridComponent>> _gasSelectGrids = new();
    private MapId _selectedGasTilesMapId = MapId.Nullspace;
    private MapId _atmosDragMapId = MapId.Nullspace;
    private Box2? _atmosDragWorldBox;
    private NetEntity _selectedPowerAnchor;
    private string _selectedPowerNodeName = string.Empty;
    private MappingPowerVoltage _selectedPowerVoltage;
    private Vector2? _selectedPowerClickWorld;
    private NetEntity _selectedRouterEntity;
    private Vector2? _selectedRouterClickWorld;
    private NetEntity _selectedMachineEntity;
    private Vector2? _selectedMachineClickWorld;

    public MappingNetworkOverlayFlags ActiveFlags { get; private set; }
    public MappingNetworkOverlaySnapshotEvent? LatestSnapshot { get; private set; }
    public MappingAtmosNetData? SelectedAtmosNet { get; private set; }
    public IReadOnlyList<MappingAtmosDeviceData> SelectedAtmosDevices => _selectedAtmosDevices;
    public bool HasSelectedAtmosDevices => _selectedAtmosDevices.Count > 0;
    public MappingAirAlarmData? SelectedAirAlarm { get; private set; }
    public string? AirAlarmLinkStatus { get; private set; }
    public bool AirAlarmLinkSuccess { get; private set; }
    public bool GasEditModeActive { get; private set; }
    public IReadOnlyList<Vector2> SelectedGasTileCenters => _selectedGasTileCenters;
    public MapId SelectedGasTilesMapId => _selectedGasTilesMapId;
    public string? TileGasStatus { get; private set; }
    public bool TileGasSuccess { get; private set; }
    public int AtmosDeviceConfigRevision { get; private set; }
    public string? AtmosDeviceConfigStatus { get; private set; }
    public bool AtmosDeviceConfigSuccess { get; private set; }
    public MapId AtmosDragMapId => _atmosDragMapId;
    public Box2? AtmosDragWorldBox => _atmosDragWorldBox;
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
        if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0)
        {
            ClearAtmosDragSelectionBox();
            if (SelectedAtmosNet != null)
            {
                ClearAtmosSelectionInternal();
                selectionCleared = true;
            }

            if (_selectedAtmosDevices.Count > 0)
            {
                ClearAtmosDevicesSelectionInternal();
                selectionCleared = true;
            }

            if (SelectedAirAlarm != null)
            {
                ClearAirAlarmSelectionInternal();
                selectionCleared = true;
            }

            if (GasEditModeActive)
            {
                GasEditModeActive = false;
                ClearGasTileSelectionInternal();
                selectionCleared = true;
            }

            if ((ActiveFlags & MappingNetworkOverlayFlags.AtmosGas) != 0)
            {
                ActiveFlags &= ~MappingNetworkOverlayFlags.AtmosGas;
                RaiseNetworkEvent(new MappingNetworkOverlayToggleEvent(ActiveFlags));
            }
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
        var hadSelection = SelectedAtmosNet != null ||
                           _selectedAtmosDevices.Count > 0 ||
                           SelectedAirAlarm != null ||
                           GasEditModeActive ||
                           SelectedPowerNet != null ||
                           SelectedRouter != null ||
                           SelectedMachine != null;

        ActiveFlags = MappingNetworkOverlayFlags.None;
        LatestSnapshot = null;
        GasEditModeActive = false;
        ClearAtmosDragSelectionBox();
        ClearAtmosSelectionInternal();
        ClearAtmosDevicesSelectionInternal();
        ClearAirAlarmSelectionInternal();
        ClearGasTileSelectionInternal();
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
        if (SelectedAtmosNet == null &&
            _selectedAtmosDevices.Count == 0 &&
            SelectedAirAlarm == null &&
            !GasEditModeActive &&
            SelectedPowerNet == null &&
            SelectedRouter == null &&
            SelectedMachine == null)
        {
            return;
        }

        GasEditModeActive = false;
        ClearAtmosDragSelectionBox();
        ClearAtmosSelectionInternal();
        ClearAtmosDevicesSelectionInternal();
        ClearAirAlarmSelectionInternal();
        ClearGasTileSelectionInternal();
        ClearPowerSelectionInternal();
        ClearRouterSelectionInternal();
        ClearMachineSelectionInternal();
        SelectionChanged?.Invoke();
    }

    public void SetGasEditMode(bool enabled)
    {
        if (GasEditModeActive == enabled)
            return;

        GasEditModeActive = enabled;
        TileGasStatus = null;
        TileGasSuccess = false;

        if (enabled)
        {
            ClearAtmosSelectionInternal();
            ClearAtmosDevicesSelectionInternal();
            ClearAirAlarmSelectionInternal();
            ClearPowerSelectionInternal();
            ClearRouterSelectionInternal();
            ClearMachineSelectionInternal();

            if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0)
                SetFlag(MappingNetworkOverlayFlags.Atmos, true);
            if ((ActiveFlags & MappingNetworkOverlayFlags.AtmosGas) == 0)
                SetFlag(MappingNetworkOverlayFlags.AtmosGas, true);
        }
        else
        {
            ClearGasTileSelectionInternal();
        }

        SelectionChanged?.Invoke();
    }

    public int SelectGasTileAt(MapId mapId, Vector2 worldPos, bool additive = false)
    {
        if (!GasEditModeActive)
            return 0;

        if (!_maps.TryFindGridAt(mapId, worldPos, out var gridUid, out var gridComp))
        {
            if (!additive && _selectedGasTileTargets.Count > 0)
            {
                ClearGasTileSelectionInternal();
                SelectionChanged?.Invoke();
            }

            return _selectedGasTileTargets.Count;
        }

        var tileIdx = _maps.WorldToTile(gridUid, gridComp, worldPos);
        if (!_maps.TryGetTileRef(gridUid, gridComp, tileIdx, out var tileRef) || tileRef.Tile.IsEmpty)
        {
            if (!additive && _selectedGasTileTargets.Count > 0)
            {
                ClearGasTileSelectionInternal();
                SelectionChanged?.Invoke();
            }

            return _selectedGasTileTargets.Count;
        }

        if (_selectedGasTilesMapId != mapId)
        {
            _selectedGasTileCenters.Clear();
            _selectedGasTileTargets.Clear();
            _selectedGasTileKeys.Clear();
            _selectedGasTilesMapId = mapId;
        }

        var key = new MappingGasTileTarget(GetNetEntity(gridUid), tileIdx);
        var center = _maps.GridTileToWorldPos(gridUid, gridComp, tileIdx);

        if (!additive)
        {
            _selectedGasTileCenters.Clear();
            _selectedGasTileTargets.Clear();
            _selectedGasTileKeys.Clear();
        }

        if (additive && _selectedGasTileKeys.Remove(key))
        {
            for (var i = _selectedGasTileTargets.Count - 1; i >= 0; i--)
            {
                if (_selectedGasTileTargets[i] == key)
                {
                    _selectedGasTileTargets.RemoveAt(i);
                    _selectedGasTileCenters.RemoveAt(i);
                    break;
                }
            }
        }
        else if (_selectedGasTileKeys.Add(key))
        {
            _selectedGasTileTargets.Add(key);
            _selectedGasTileCenters.Add(center);
        }

        TileGasStatus = null;
        SelectionChanged?.Invoke();
        return _selectedGasTileTargets.Count;
    }

    public int SelectGasTilesInBox(MapId mapId, Box2 worldBox, bool additive = false)
    {
        if (!GasEditModeActive)
            return 0;

        if (_selectedGasTilesMapId != mapId || !additive)
        {
            _selectedGasTileCenters.Clear();
            _selectedGasTileTargets.Clear();
            _selectedGasTileKeys.Clear();
            _selectedGasTilesMapId = mapId;
        }

        _gasSelectGrids.Clear();
        _maps.FindGridsIntersecting(mapId, worldBox, ref _gasSelectGrids);

        const int maxTilesPerBox = 4096;
        for (var g = 0; g < _gasSelectGrids.Count && _selectedGasTileTargets.Count < maxTilesPerBox; g++)
        {
            var grid = _gasSelectGrids[g];
            var gridNet = GetNetEntity(grid.Owner);

            foreach (var tileRef in _maps.GetTilesIntersecting(grid.Owner, grid.Comp, worldBox, ignoreEmpty: true))
            {
                if (_selectedGasTileTargets.Count >= maxTilesPerBox)
                    break;

                var key = new MappingGasTileTarget(gridNet, tileRef.GridIndices);
                if (_selectedGasTileKeys.Add(key))
                {
                    _selectedGasTileTargets.Add(key);
                    _selectedGasTileCenters.Add(_maps.GridTileToWorldPos(grid.Owner, grid.Comp, tileRef.GridIndices));
                }
            }
        }

        TileGasStatus = null;
        SelectionChanged?.Invoke();
        return _selectedGasTileTargets.Count;
    }

    public void ClearSelectedGasTiles()
    {
        if (_selectedGasTileTargets.Count == 0)
            return;

        ClearGasTileSelectionInternal();
        SelectionChanged?.Invoke();
    }

    public void ApplySelectedTileGasMixture(float temperatureK, float[] moles, bool replace)
    {
        if (_selectedGasTileTargets.Count == 0 || _selectedGasTilesMapId == MapId.Nullspace)
            return;

        RaiseNetworkEvent(new MappingSetTileGasEvent(
            _selectedGasTilesMapId,
            new List<MappingGasTileTarget>(_selectedGasTileTargets),
            temperatureK,
            moles,
            replace));
    }

    public void LinkSelectedAtmosNetToAlarm(NetEntity alarmEntity, bool replaceExisting = false)
    {
        if (SelectedAtmosNet is not { } net || !net.AnchorEntity.IsValid() || !alarmEntity.IsValid())
            return;

        RaiseNetworkEvent(new MappingLinkAtmosDevicesToAlarmEvent(
            alarmEntity,
            deviceEntities: null,
            pipeNetAnchor: net.AnchorEntity,
            pipeNetAnchorNodeName: net.AnchorNodeName,
            replaceExisting: replaceExisting));
    }

    public void LinkSelectedAtmosDevicesToAlarm(NetEntity alarmEntity, bool replaceExisting = false)
    {
        if (_selectedAtmosDevices.Count == 0 || !alarmEntity.IsValid())
            return;

        var ids = new List<NetEntity>(_selectedAtmosDevices.Count);
        for (var i = 0; i < _selectedAtmosDevices.Count; i++)
        {
            if (_selectedAtmosDevices[i].Entity.IsValid())
                ids.Add(_selectedAtmosDevices[i].Entity);
        }

        if (ids.Count == 0)
            return;

        RaiseNetworkEvent(new MappingLinkAtmosDevicesToAlarmEvent(
            alarmEntity,
            deviceEntities: ids,
            replaceExisting: replaceExisting));
    }

    public bool IsAtmosDeviceSelected(NetEntity entity)
    {
        return _selectedAtmosDeviceIds.Contains(entity);
    }

    public void SetAtmosDragSelectionBox(MapId mapId, Box2? worldBox)
    {
        _atmosDragMapId = worldBox.HasValue ? mapId : MapId.Nullspace;
        _atmosDragWorldBox = worldBox;
    }

    public void ClearAtmosDragSelectionBox()
    {
        _atmosDragMapId = MapId.Nullspace;
        _atmosDragWorldBox = null;
    }

    public bool TrySelectAtWorldPos(MapId mapId, Vector2 worldPos, bool additive = false)
    {
        var snapshot = LatestSnapshot;
        if (snapshot == null || snapshot.MapId != mapId)
            return false;

        MappingAtmosDeviceData? bestAtmosDevice = null;
        var bestAtmosDeviceDistSq = AtmosDeviceClickHitRadiusSq;
        MappingAirAlarmData? bestAirAlarm = null;
        var bestAirAlarmDistSq = AirAlarmClickHitRadiusSq;

        if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) != 0)
        {
            foreach (var device in snapshot.AtmosDevices)
            {
                if (!device.IsOnCurrentMap)
                    continue;

                var distSq = (device.WorldPosition - worldPos).LengthSquared();
                if (distSq <= bestAtmosDeviceDistSq)
                {
                    bestAtmosDeviceDistSq = distSq;
                    bestAtmosDevice = device;
                }
            }

            foreach (var alarm in snapshot.AirAlarms)
            {
                var distSq = (alarm.WorldPosition - worldPos).LengthSquared();
                if (distSq <= bestAirAlarmDistSq)
                {
                    bestAirAlarmDistSq = distSq;
                    bestAirAlarm = alarm;
                }
            }
        }

        if (additive)
        {
            if (bestAtmosDevice == null)
                return false;

            ClearAtmosSelectionInternal();
            ClearPowerSelectionInternal();
            ClearRouterSelectionInternal();
            ClearMachineSelectionInternal();

            if (_selectedAtmosDeviceIds.Remove(bestAtmosDevice.Entity))
            {
                for (var i = _selectedAtmosDevices.Count - 1; i >= 0; i--)
                {
                    if (_selectedAtmosDevices[i].Entity == bestAtmosDevice.Entity)
                    {
                        _selectedAtmosDevices.RemoveAt(i);
                        break;
                    }
                }
            }
            else
            {
                _selectedAtmosDeviceIds.Add(bestAtmosDevice.Entity);
                _selectedAtmosDevices.Add(bestAtmosDevice);
            }

            AtmosDeviceConfigStatus = null;
            AtmosDeviceConfigSuccess = false;
            AtmosDeviceConfigRevision++;
            SelectionChanged?.Invoke();
            return true;
        }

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
            bestPower = SelectBestPowerNetAt(snapshot.PowerNets, worldPos, out bestPowerDistSq);
        }

        MappingAtmosNetData? bestAtmos = null;
        var bestAtmosDistSq = ClickHitRadiusSq;

        if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) != 0)
        {
            bestAtmos = SelectBestAtmosNetAt(snapshot.AtmosNets, worldPos, out bestAtmosDistSq);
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

        if (bestAtmosDevice == null && bestAirAlarm == null && bestRouter == null && bestPower == null && bestAtmos == null && bestMachine == null)
            return false;

        // Clicking an Air Alarm in Atmos mode selects it for linking pipe net vents/scrubbers
        if (bestAirAlarm != null &&
            (bestAtmosDevice == null || bestAirAlarmDistSq <= bestAtmosDeviceDistSq) &&
            (bestRouter == null || bestAirAlarmDistSq <= bestRouterDistSq) &&
            (bestMachine == null || bestMachine.Entity == bestAirAlarm.Entity || bestAirAlarmDistSq <= bestMachineDistSq))
        {
            ClearAtmosSelectionInternal();
            ClearAtmosDevicesSelectionInternal();
            ClearPowerSelectionInternal();
            ClearRouterSelectionInternal();
            ClearMachineSelectionInternal();
            SelectedAirAlarm = bestAirAlarm;
            _selectedAirAlarmEntity = bestAirAlarm.Entity;
            _selectedAirAlarmClickWorld = worldPos;
            AirAlarmLinkStatus = null;
            SelectionChanged?.Invoke();
            return true;
        }

        // When Atmos overlay is active and the user clicks directly on a vent or scrubber,
        // select it for vent/scrubber configuration unless a closer distinct router/machine was clicked.
        if (bestAtmosDevice != null &&
            (bestRouter == null || bestAtmosDeviceDistSq <= bestRouterDistSq) &&
            (bestMachine == null || bestMachine.Entity == bestAtmosDevice.Entity || bestAtmosDeviceDistSq <= bestMachineDistSq))
        {
            ClearAtmosSelectionInternal();
            ClearAirAlarmSelectionInternal();
            ClearPowerSelectionInternal();
            ClearRouterSelectionInternal();
            ClearMachineSelectionInternal();

            _selectedAtmosDevices.Clear();
            _selectedAtmosDeviceIds.Clear();
            _selectedAtmosDevices.Add(bestAtmosDevice);
            _selectedAtmosDeviceIds.Add(bestAtmosDevice.Entity);
            AtmosDeviceConfigStatus = null;
            AtmosDeviceConfigSuccess = false;
            AtmosDeviceConfigRevision++;
            SelectionChanged?.Invoke();
            return true;
        }

        if (bestMachine != null &&
            (bestRouter == null || bestMachineDistSq < bestRouterDistSq) &&
            (bestPower == null || bestMachineDistSq <= bestPowerDistSq + 0.04f) &&
            (bestAtmos == null || bestMachineDistSq <= bestAtmosDistSq + 0.04f))
        {
            ClearAtmosSelectionInternal();
            ClearAtmosDevicesSelectionInternal();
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
            ClearAtmosDevicesSelectionInternal();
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
            ClearAtmosDevicesSelectionInternal();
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
            ClearAtmosDevicesSelectionInternal();
            ClearAirAlarmSelectionInternal();
            ClearRouterSelectionInternal();
            ClearMachineSelectionInternal();
            SelectedPowerNet = bestPower;
            _selectedPowerAnchor = bestPower.AnchorEntity;
            _selectedPowerNodeName = bestPower.AnchorNodeName;
            _selectedPowerVoltage = bestPower.Voltage;
            _selectedPowerClickWorld = worldPos;
        }

        SelectionChanged?.Invoke();
        return true;
    }

    public int SelectAtmosDevicesInBox(MapId mapId, Box2 worldBox, bool additive = false)
    {
        if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0)
            return 0;

        var snapshot = LatestSnapshot;
        if (snapshot == null || snapshot.MapId != mapId)
            return 0;

        var matches = new List<MappingAtmosDeviceData>();
        foreach (var device in snapshot.AtmosDevices)
        {
            if (device.IsOnCurrentMap && worldBox.Contains(device.WorldPosition))
                matches.Add(device);
        }

        if (matches.Count == 0)
        {
            if (!additive && _selectedAtmosDevices.Count > 0)
            {
                ClearAtmosDevicesSelectionInternal();
                SelectionChanged?.Invoke();
            }

            return 0;
        }

        ClearAtmosSelectionInternal();
        ClearPowerSelectionInternal();
        ClearRouterSelectionInternal();
        ClearMachineSelectionInternal();

        if (!additive)
        {
            _selectedAtmosDevices.Clear();
            _selectedAtmosDeviceIds.Clear();
        }

        var added = 0;
        foreach (var device in matches)
        {
            if (_selectedAtmosDeviceIds.Add(device.Entity))
            {
                _selectedAtmosDevices.Add(device);
                added++;
            }
        }

        if (!additive || added > 0)
        {
            AtmosDeviceConfigStatus = null;
            AtmosDeviceConfigSuccess = false;
            AtmosDeviceConfigRevision++;
            SelectionChanged?.Invoke();
        }

        return matches.Count;
    }

    public bool SelectAtmosDevicesOnNet(int netId, MappingAtmosDeviceKind? kindFilter = null)
    {
        if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0)
            return false;

        var snapshot = LatestSnapshot;
        if (snapshot == null)
            return false;

        var matches = new List<MappingAtmosDeviceData>();
        foreach (var device in snapshot.AtmosDevices)
        {
            if (!device.PipeNetIds.Contains(netId))
                continue;

            if (kindFilter.HasValue && device.Kind != kindFilter.Value)
                continue;

            matches.Add(device);
        }

        if (matches.Count == 0)
            return false;

        ClearAtmosSelectionInternal();
        ClearPowerSelectionInternal();
        ClearRouterSelectionInternal();
        ClearMachineSelectionInternal();

        _selectedAtmosDevices.Clear();
        _selectedAtmosDeviceIds.Clear();
        foreach (var device in matches)
        {
            if (_selectedAtmosDeviceIds.Add(device.Entity))
                _selectedAtmosDevices.Add(device);
        }

        AtmosDeviceConfigStatus = null;
        AtmosDeviceConfigSuccess = false;
        AtmosDeviceConfigRevision++;
        SelectionChanged?.Invoke();
        return true;
    }

    public bool FilterSelectedAtmosDevices(MappingAtmosDeviceKind kind)
    {
        if (_selectedAtmosDevices.Count == 0)
            return false;

        var filtered = new List<MappingAtmosDeviceData>();
        foreach (var device in _selectedAtmosDevices)
        {
            if (device.Kind == kind)
                filtered.Add(device);
        }

        if (filtered.Count == 0 || filtered.Count == _selectedAtmosDevices.Count)
            return false;

        _selectedAtmosDevices.Clear();
        _selectedAtmosDeviceIds.Clear();
        foreach (var device in filtered)
        {
            _selectedAtmosDevices.Add(device);
            _selectedAtmosDeviceIds.Add(device.Entity);
        }

        AtmosDeviceConfigStatus = null;
        AtmosDeviceConfigSuccess = false;
        AtmosDeviceConfigRevision++;
        SelectionChanged?.Invoke();
        return true;
    }

    public bool SelectAtmosNetById(int netId)
    {
        if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0)
            return false;

        var snapshot = LatestSnapshot;
        if (snapshot == null)
            return false;

        foreach (var net in snapshot.AtmosNets)
        {
            if (net.NetId != netId)
                continue;

            ClearAtmosDevicesSelectionInternal();
            ClearPowerSelectionInternal();
            ClearRouterSelectionInternal();
            ClearMachineSelectionInternal();
            SelectedAtmosNet = net;
            _selectedAtmosAnchor = net.AnchorEntity;
            _selectedAtmosNodeName = net.AnchorNodeName;
            _selectedAtmosClickWorld = net.LabelWorldPosition;
            SelectionChanged?.Invoke();
            return true;
        }

        return false;
    }

    public void ConfigureSelectedAtmosDevices(
        MappingAtmosVentPatch? ventPatch,
        MappingAtmosScrubberPatch? scrubberPatch)
    {
        if (_selectedAtmosDevices.Count == 0)
            return;

        var entities = new List<NetEntity>(_selectedAtmosDevices.Count);
        for (var i = 0; i < _selectedAtmosDevices.Count; i++)
        {
            var entity = _selectedAtmosDevices[i].Entity;
            if (entity.IsValid())
                entities.Add(entity);
        }

        if (entities.Count == 0)
            return;

        RaiseNetworkEvent(new MappingConfigureAtmosDevicesEvent(entities, ventPatch, scrubberPatch));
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

    [SubscribeNetworkEvent]
    private void OnMachineInspectData(MappingMachineInspectDataEvent ev)
    {
        if (SelectedMachine == null || SelectedMachine.Entity != ev.Entity)
            return;

        SelectedMachineInspect = ev;
        SelectionChanged?.Invoke();
    }

    [SubscribeNetworkEvent]
    private void OnUpdateMachineConfigResult(MappingUpdateMachineConfigResultEvent ev)
    {
        if (SelectedMachine == null || SelectedMachine.Entity != ev.Entity)
            return;

        MachineConfigSuccess = ev.Success;
        MachineConfigStatus = ev.Message;
        SelectionChanged?.Invoke();
    }

    [SubscribeNetworkEvent]
    private void OnConfigureAtmosDevicesResult(MappingConfigureAtmosDevicesResultEvent ev)
    {
        if (_selectedAtmosDevices.Count == 0)
            return;

        AtmosDeviceConfigSuccess = ev.Success;
        AtmosDeviceConfigStatus = ev.Message;
        if (ev.Success)
            AtmosDeviceConfigRevision++;

        SelectionChanged?.Invoke();
    }

    [SubscribeNetworkEvent]
    private void OnConfigureRouterResult(MappingConfigureRouterResultEvent ev)
    {
        if (SelectedRouter == null || SelectedRouter.RouterEntity != ev.RouterEntity)
            return;

        RouterConfigSuccess = ev.Success;
        RouterConfigStatus = ev.Message;
        SelectionChanged?.Invoke();
    }

    [SubscribeNetworkEvent]
    private void OnLinkAtmosDevicesToAlarmResult(MappingLinkAtmosDevicesToAlarmResultEvent ev)
    {
        AirAlarmLinkSuccess = ev.Success;
        AirAlarmLinkStatus = ev.Message;
        SelectionChanged?.Invoke();
    }

    [SubscribeNetworkEvent]
    private void OnSetTileGasResult(MappingSetTileGasResultEvent ev)
    {
        TileGasSuccess = ev.Success;
        TileGasStatus = ev.Message;
        SelectionChanged?.Invoke();
    }

    [SubscribeNetworkEvent]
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

        if (_selectedAtmosDevices.Count > 0)
        {
            if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0)
            {
                ClearAtmosDevicesSelectionInternal();
            }
            else
            {
                var lookup = new Dictionary<NetEntity, MappingAtmosDeviceData>(ev.AtmosDevices.Count);
                for (var i = 0; i < ev.AtmosDevices.Count; i++)
                {
                    var dev = ev.AtmosDevices[i];
                    lookup[dev.Entity] = dev;
                }

                var kept = new List<MappingAtmosDeviceData>(_selectedAtmosDevices.Count);
                var removedAny = false;
                for (var i = 0; i < _selectedAtmosDevices.Count; i++)
                {
                    var id = _selectedAtmosDevices[i].Entity;
                    if (lookup.TryGetValue(id, out var fresh))
                        kept.Add(fresh);
                    else
                        removedAny = true;
                }

                _selectedAtmosDevices.Clear();
                _selectedAtmosDeviceIds.Clear();
                for (var i = 0; i < kept.Count; i++)
                {
                    _selectedAtmosDevices.Add(kept[i]);
                    _selectedAtmosDeviceIds.Add(kept[i].Entity);
                }

                if (removedAny)
                {
                    AtmosDeviceConfigRevision++;
                    if (_selectedAtmosDevices.Count == 0)
                    {
                        AtmosDeviceConfigStatus = null;
                        AtmosDeviceConfigSuccess = false;
                    }
                }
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
                        if (net.AnchorEntity == _selectedPowerAnchor &&
                            string.Equals(net.AnchorNodeName, _selectedPowerNodeName, StringComparison.Ordinal) &&
                            net.Voltage == _selectedPowerVoltage)
                        {
                            matched = net;
                            break;
                        }
                    }

                    // Fallback if anchor entity remained the same voltage but node name changed
                    if (matched == null)
                    {
                        foreach (var net in ev.PowerNets)
                        {
                            if (net.AnchorEntity == _selectedPowerAnchor &&
                                net.Voltage == _selectedPowerVoltage)
                            {
                                matched = net;
                                break;
                            }
                        }
                    }
                }

                if (matched == null && _selectedPowerClickWorld is { } clickPos)
                {
                    var bestSameVoltageDistSq = ClickHitRadiusSq;
                    MappingPowerNetData? bestSameVoltage = null;
                    var bestAnyDistSq = ClickHitRadiusSq;
                    MappingPowerNetData? bestAny = null;

                    foreach (var net in ev.PowerNets)
                    {
                        var distSq = FindMinDistSq(net.NodeWorldPositions, clickPos);
                        if (distSq <= bestAnyDistSq)
                        {
                            bestAnyDistSq = distSq;
                            bestAny = net;
                        }

                        if (net.Voltage == _selectedPowerVoltage && distSq <= bestSameVoltageDistSq)
                        {
                            bestSameVoltageDistSq = distSq;
                            bestSameVoltage = net;
                        }
                    }

                    matched = bestSameVoltage ?? bestAny;
                }
            }

            if (matched != null)
            {
                SelectedPowerNet = matched;
                _selectedPowerAnchor = matched.AnchorEntity;
                _selectedPowerNodeName = matched.AnchorNodeName;
                _selectedPowerVoltage = matched.Voltage;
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

        if (SelectedAirAlarm != null)
        {
            MappingAirAlarmData? matched = null;
            if ((ActiveFlags & MappingNetworkOverlayFlags.Atmos) != 0)
            {
                if (_selectedAirAlarmEntity.IsValid())
                {
                    foreach (var alarm in ev.AirAlarms)
                    {
                        if (alarm.Entity == _selectedAirAlarmEntity)
                        {
                            matched = alarm;
                            break;
                        }
                    }
                }

                if (matched == null && _selectedAirAlarmClickWorld is { } clickPos)
                {
                    var bestDistSq = AirAlarmClickHitRadiusSq;
                    foreach (var alarm in ev.AirAlarms)
                    {
                        var distSq = (alarm.WorldPosition - clickPos).LengthSquared();
                        if (distSq <= bestDistSq)
                        {
                            bestDistSq = distSq;
                            matched = alarm;
                        }
                    }
                }
            }

            if (matched != null)
            {
                SelectedAirAlarm = matched;
                _selectedAirAlarmEntity = matched.Entity;
            }
            else
            {
                ClearAirAlarmSelectionInternal();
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

    private void ClearAtmosDevicesSelectionInternal()
    {
        if (_selectedAtmosDevices.Count > 0)
            AtmosDeviceConfigRevision++;

        _selectedAtmosDevices.Clear();
        _selectedAtmosDeviceIds.Clear();
        AtmosDeviceConfigStatus = null;
        AtmosDeviceConfigSuccess = false;
    }

    private void ClearAirAlarmSelectionInternal()
    {
        SelectedAirAlarm = null;
        _selectedAirAlarmEntity = NetEntity.Invalid;
        _selectedAirAlarmClickWorld = null;
        AirAlarmLinkStatus = null;
        AirAlarmLinkSuccess = false;
    }

    private void ClearGasTileSelectionInternal()
    {
        _selectedGasTileCenters.Clear();
        _selectedGasTileTargets.Clear();
        _selectedGasTileKeys.Clear();
        _selectedGasTilesMapId = MapId.Nullspace;
        TileGasStatus = null;
        TileGasSuccess = false;
    }

    private void ClearPowerSelectionInternal()
    {
        SelectedPowerNet = null;
        _selectedPowerAnchor = NetEntity.Invalid;
        _selectedPowerNodeName = string.Empty;
        _selectedPowerVoltage = default;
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

    private MappingPowerNetData? SelectBestPowerNetAt(
        List<MappingPowerNetData> nets,
        Vector2 worldPos,
        out float bestDistSq)
    {
        bestDistSq = ClickHitRadiusSq;
        List<(MappingPowerNetData Net, float DistSq)>? candidates = null;

        foreach (var net in nets)
        {
            var distSq = FindMinDistSq(net.NodeWorldPositions, worldPos);
            if (distSq > ClickHitRadiusSq)
                continue;

            if (distSq < bestDistSq)
                bestDistSq = distSq;

            candidates ??= new List<(MappingPowerNetData, float)>(4);
            candidates.Add((net, distSq));
        }

        if (candidates == null || candidates.Count == 0)
            return null;

        var tied = new List<MappingPowerNetData>(candidates.Count);
        var threshold = bestDistSq + OverlapTieEpsilonSq;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].DistSq <= threshold)
                tied.Add(candidates[i].Net);
        }

        if (tied.Count == 1)
            return tied[0];

        // Deterministic order: LV -> MV -> HV, then NetId so clicking an APC or overlapping cables
        // selects LV first and cycles cleanly through overlapping nets on repeated clicks.
        tied.Sort(static (a, b) =>
        {
            var vCmp = b.Voltage.CompareTo(a.Voltage);
            return vCmp != 0 ? vCmp : a.NetId.CompareTo(b.NetId);
        });

        if (SelectedPowerNet != null)
        {
            for (var i = 0; i < tied.Count; i++)
            {
                if (IsSamePowerNet(tied[i], SelectedPowerNet))
                    return tied[(i + 1) % tied.Count];
            }
        }

        return tied[0];
    }

    private MappingAtmosNetData? SelectBestAtmosNetAt(
        List<MappingAtmosNetData> nets,
        Vector2 worldPos,
        out float bestDistSq)
    {
        bestDistSq = ClickHitRadiusSq;
        List<(MappingAtmosNetData Net, float DistSq)>? candidates = null;

        foreach (var net in nets)
        {
            var distSq = FindMinDistSq(net.PipeWorldPositions, worldPos);
            if (distSq > ClickHitRadiusSq)
                continue;

            if (distSq < bestDistSq)
                bestDistSq = distSq;

            candidates ??= new List<(MappingAtmosNetData, float)>(4);
            candidates.Add((net, distSq));
        }

        if (candidates == null || candidates.Count == 0)
            return null;

        var tied = new List<MappingAtmosNetData>(candidates.Count);
        var threshold = bestDistSq + OverlapTieEpsilonSq;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].DistSq <= threshold)
                tied.Add(candidates[i].Net);
        }

        if (tied.Count == 1)
            return tied[0];

        tied.Sort(static (a, b) => a.NetId.CompareTo(b.NetId));

        if (SelectedAtmosNet != null)
        {
            for (var i = 0; i < tied.Count; i++)
            {
                if (tied[i].AnchorEntity == SelectedAtmosNet.AnchorEntity &&
                    string.Equals(tied[i].AnchorNodeName, SelectedAtmosNet.AnchorNodeName, StringComparison.Ordinal))
                {
                    return tied[(i + 1) % tied.Count];
                }
            }
        }

        return tied[0];
    }

    private static bool IsSamePowerNet(MappingPowerNetData a, MappingPowerNetData b)
    {
        return ReferenceEquals(a, b) ||
               (a.AnchorEntity == b.AnchorEntity &&
                string.Equals(a.AnchorNodeName, b.AnchorNodeName, StringComparison.Ordinal) &&
                a.Voltage == b.Voltage);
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
