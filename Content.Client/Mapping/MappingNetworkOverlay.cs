using System.Globalization;
using System.Numerics;
using System.Text;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Client.Resources;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Piping.Unary.Components;
using Content.Shared.Mapping;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client.Mapping;

/// <summary>
/// Renders colored Power, Atmos, and Router network overlays in mapping mode,
/// including in-world labels for power max supply, atmos scrubber/vent counts, and router networks.
/// </summary>
public sealed partial class MappingNetworkOverlay : Overlay
{
    private static readonly ProtoId<ShaderPrototype> UnshadedShader = "unshaded";

    private static readonly Color[] AtmosPalette =
    [
        Color.FromHex("#29B6F6"), // sky blue
        Color.FromHex("#EF5350"), // red
        Color.FromHex("#66BB6A"), // green
        Color.FromHex("#AB47BC"), // purple
        Color.FromHex("#FFA726"), // orange
        Color.FromHex("#26C6DA"), // cyan
        Color.FromHex("#EC407A"), // pink
        Color.FromHex("#D4E157"), // lime
    ];

    public static readonly Color ApcHighlightColor = Color.FromHex("#00E5FF");
    public static readonly Color SmesHighlightColor = Color.FromHex("#E040FB");
    public static readonly Color GeneratorHighlightColor = Color.FromHex("#76FF03");
    public static readonly Color ConsumerHighlightColor = Color.FromHex("#FFAB40");
    public static readonly Color ConsumerDisabledColor = Color.FromHex("#FF7043");
    public static readonly Color UncoveredDeviceColor = Color.FromHex("#FF5252");

    private static readonly Color[] RouterPalette =
    [
        Color.FromHex("#00E5FF"),
        Color.FromHex("#7C4DFF"),
        Color.FromHex("#00E676"),
        Color.FromHex("#FF4081"),
        Color.FromHex("#FFEA00"),
        Color.FromHex("#40C4FF"),
    ];

    [Dependency] private IInputManager _input = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceCache _resources = default!;
    [Dependency] private IUserInterfaceManager _ui = default!;

    private readonly ClientMappingNetworkOverlaySystem _system;
    private readonly ShaderInstance _shader;
    private readonly Font _font;

    public override OverlaySpace Space => OverlaySpace.WorldSpace | OverlaySpace.ScreenSpace;

    public MappingNetworkOverlay(ClientMappingNetworkOverlaySystem system)
    {
        IoCManager.InjectDependencies(this);

        _system = system;
        _shader = _prototypes.Index(UnshadedShader).Instance();
        _font = _resources.GetFont("/Fonts/NotoSans/NotoSans-Regular.ttf", 11);
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (args.MapId == MapId.Nullspace || args.Viewport.Eye is OxydZEye { IsPrimary: false })
            return false;

        var snapshot = _system.LatestSnapshot;
        if (snapshot == null || snapshot.MapId != args.MapId)
            return false;

        return base.BeforeDraw(in args);
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (args.Viewport.Eye is OxydZEye { IsPrimary: false })
            return;

        var snapshot = _system.LatestSnapshot;
        if (snapshot == null || snapshot.MapId != args.MapId)
            return;

        if (args.Space == OverlaySpace.WorldSpace)
        {
            DrawWorld(args, snapshot);
        }
        else if (args.Space == OverlaySpace.ScreenSpace)
        {
            DrawScreenLabels(args, snapshot);
        }
    }

    private void DrawWorld(in OverlayDrawArgs args, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var handle = args.WorldHandle;
        handle.UseShader(_shader);
        handle.SetTransform(Matrix3x2.Identity);

        var flags = _system.ActiveFlags;

        if ((flags & MappingNetworkOverlayFlags.AtmosGas) != 0)
            DrawAtmosGasWorld(handle, args.WorldBounds, args.MapId, snapshot, _system);

        if ((flags & MappingNetworkOverlayFlags.Power) != 0)
            DrawPowerWorld(handle, args.WorldBounds, snapshot, _system.SelectedPowerNet);

        if ((flags & MappingNetworkOverlayFlags.Atmos) != 0)
            DrawAtmosWorld(handle, args.WorldBounds, args.MapId, snapshot, _system);

        if ((flags & MappingNetworkOverlayFlags.Router) != 0)
            DrawRouterWorld(handle, args.WorldBounds, snapshot, _system.SelectedRouter);

        if ((flags & MappingNetworkOverlayFlags.Machines) != 0)
            DrawMachinesWorld(handle, args.WorldBounds, snapshot, _system.SelectedMachine);

        handle.UseShader(null);
    }

    private static void DrawAtmosGasWorld(
        DrawingHandleWorld handle,
        Box2Rotated worldBounds,
        MapId mapId,
        MappingNetworkOverlaySnapshotEvent snapshot,
        ClientMappingNetworkOverlaySystem system)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(1.5f);

        for (var i = 0; i < snapshot.GasTiles.Count; i++)
        {
            var tile = snapshot.GasTiles[i];
            if (!bounds.Contains(tile.WorldCenter))
                continue;

            var rect = Box2.CenteredAround(tile.WorldCenter, new Vector2(0.96f, 0.96f));
            handle.DrawRect(rect, tile.Color, filled: true);
            if (tile.IsVacuum)
                handle.DrawRect(rect, Color.FromHex("#7E57C288"), filled: false);
        }

        if (system.GasEditModeActive)
        {
            var selected = system.SelectedGasTileCenters;
            for (var i = 0; i < selected.Count; i++)
            {
                var pos = selected[i];
                if (!bounds.Contains(pos))
                    continue;

                var rect = Box2.CenteredAround(pos, new Vector2(0.98f, 0.98f));
                handle.DrawRect(rect, Color.FromHex("#FFD54F38"), filled: true);
                handle.DrawRect(rect, Color.FromHex("#FFD54FF0"), filled: false);
            }

            if (system.AtmosDragMapId == mapId && system.AtmosDragWorldBox is { } dragBox)
            {
                handle.DrawRect(dragBox, Color.FromHex("#4FC3F728"), filled: true);
                handle.DrawRect(dragBox, Color.FromHex("#FFD54FF0"), filled: false);
            }
        }
    }

    private static void DrawMachinesWorld(
        DrawingHandleWorld handle,
        Box2Rotated worldBounds,
        MappingNetworkOverlaySnapshotEvent snapshot,
        MappingMachineNodeData? selectedMachine)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(1.5f);

        foreach (var machine in snapshot.Machines)
        {
            if (!bounds.Contains(machine.WorldPosition))
                continue;

            var isSelected = selectedMachine != null && machine.Entity == selectedMachine.Entity;
            var dimmed = selectedMachine != null && !isSelected;
            var accent = GetMachineCategoryColor(machine.Categories);

            var half = isSelected ? 0.48f : 0.40f;
            var box = Box2.CenteredAround(machine.WorldPosition, new Vector2(half * 2f, half * 2f));
            var fill = accent.WithAlpha(dimmed ? 0.08f : (isSelected ? 0.38f : 0.20f));
            var border = isSelected
                ? Color.White.WithAlpha(0.98f)
                : accent.WithAlpha(dimmed ? 0.25f : 0.85f);

            handle.DrawRect(box, fill, filled: true);
            handle.DrawRect(box, border, filled: false);
        }
    }

    private static Color GetMachineCategoryColor(MappingMachineCategoryFlags categories)
    {
        if ((categories & MappingMachineCategoryFlags.Power) != 0)
            return Color.FromHex("#FFB74D");
        if ((categories & MappingMachineCategoryFlags.Atmos) != 0)
            return Color.FromHex("#4FC3F7");
        if ((categories & MappingMachineCategoryFlags.DoorLock) != 0)
            return Color.FromHex("#81C784");
        if ((categories & MappingMachineCategoryFlags.Conveyor) != 0)
            return Color.FromHex("#BA68C8");
        if ((categories & MappingMachineCategoryFlags.Light) != 0)
            return Color.FromHex("#FFF176");
        return Color.FromHex("#90A4AE");
    }

    private static void DrawPowerWorld(
        DrawingHandleWorld handle,
        Box2Rotated worldBounds,
        MappingNetworkOverlaySnapshotEvent snapshot,
        MappingPowerNetData? selectedPower)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(1.5f);

        // Draw unselected nets in HV -> MV -> LV order so overlapping trunks stay legible,
        // then draw the selected net on top.
        for (var pass = 0; pass < 4; pass++)
        {
            foreach (var net in snapshot.PowerNets)
            {
                var isSelected = ReferenceEquals(net, selectedPower);
                if (pass < 3)
                {
                    if (isSelected)
                        continue;

                    var targetVoltage = pass switch
                    {
                        0 => MappingPowerVoltage.HV,
                        1 => MappingPowerVoltage.MV,
                        _ => MappingPowerVoltage.LV,
                    };

                    if (net.Voltage != targetVoltage)
                        continue;
                }
                else if (!isSelected)
                {
                    continue;
                }

                var dimmed = selectedPower != null && !isSelected;
                var baseColor = GetPowerColor(net.Voltage, net.NetId);
                var lineWidth = GetPowerLineWidth(net.Voltage, isSelected, dimmed);

                // Draw cable/node connection lines
                var segments = net.ConnectionSegments;
                if (segments.Count >= 2)
                {
                    var lineColor = baseColor.WithAlpha(dimmed ? 0.24f : (isSelected ? 0.96f : 0.86f));
                    var highlightColor = Color.White.WithAlpha(0.85f);

                    for (var i = 0; i + 1 < segments.Count; i += 2)
                    {
                        var a = segments[i];
                        var b = segments[i + 1];
                        if (!SegmentIntersectsBounds(bounds, a, b))
                            continue;

                        if (isSelected)
                            DrawThickLine(handle, a, b, lineWidth + 0.08f, highlightColor, extendCaps: true);

                        DrawThickLine(handle, a, b, lineWidth, lineColor, extendCaps: !dimmed);
                    }
                }
                else if (net.DeviceWorldPositions.Count == 0)
                {
                    // Isolated single cable with no neighbors: show a small node dot instead of a box
                    var dotColor = baseColor.WithAlpha(dimmed ? 0.25f : 0.90f);
                    foreach (var pos in net.NodeWorldPositions)
                    {
                        if (!bounds.Contains(pos))
                            continue;

                        handle.DrawCircle(pos, isSelected ? 0.16f : 0.12f, dotColor);
                        if (isSelected)
                            handle.DrawCircle(pos, 0.21f, Color.White.WithAlpha(0.92f), filled: false);
                    }
                }

                // Draw boxes ONLY for real power devices/machines (APCs, SMES, substations, generators, consumers)
                var boxFill = baseColor.WithAlpha(dimmed ? 0.10f : (isSelected ? 0.42f : 0.28f));
                var boxBorder = isSelected
                    ? Color.White.WithAlpha(0.96f)
                    : baseColor.WithAlpha(dimmed ? 0.28f : 0.90f);
                var boxSize = isSelected ? 0.76f : 0.68f;

                foreach (var pos in net.DeviceWorldPositions)
                {
                    if (!bounds.Contains(pos))
                        continue;

                    var rect = Box2.CenteredAround(pos, new Vector2(boxSize, boxSize));
                    handle.DrawRect(rect, boxFill);
                    handle.DrawRect(rect, boxBorder, filled: false);
                }
            }
        }

        if (selectedPower == null)
            return;

        foreach (var consumer in selectedPower.Consumers)
        {
            if (!consumer.IsOnCurrentMap || !bounds.Contains(consumer.WorldPosition))
                continue;

            var color = consumer.IsEnabled ? ConsumerHighlightColor : ConsumerDisabledColor;
            handle.DrawCircle(consumer.WorldPosition, 0.34f, color.WithAlpha(0.42f));
            handle.DrawCircle(consumer.WorldPosition, 0.34f, color.WithAlpha(0.95f), filled: false);
            handle.DrawCircle(consumer.WorldPosition, 0.46f, Color.White.WithAlpha(0.75f), filled: false);
        }

        foreach (var device in selectedPower.HighlightDevices)
        {
            if (!device.IsOnCurrentMap || !bounds.Contains(device.WorldPosition))
                continue;

            var color = GetPowerDeviceColor(device.Kind);
            handle.DrawCircle(device.WorldPosition, 0.56f, color.WithAlpha(0.45f));
            handle.DrawCircle(device.WorldPosition, 0.56f, color, filled: false);
            handle.DrawCircle(device.WorldPosition, 0.72f, color.WithAlpha(0.95f), filled: false);
            handle.DrawCircle(device.WorldPosition, 0.80f, Color.White.WithAlpha(0.92f), filled: false);
        }
    }

    private static void DrawAtmosWorld(
        DrawingHandleWorld handle,
        Box2Rotated worldBounds,
        MapId mapId,
        MappingNetworkOverlaySnapshotEvent snapshot,
        ClientMappingNetworkOverlaySystem system)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(1.5f);
        var selectedAtmos = system.SelectedAtmosNet;
        var hasSelectedDevices = system.HasSelectedAtmosDevices;
        var dragBox = system.AtmosDragMapId == mapId ? system.AtmosDragWorldBox : null;

        // Draw unselected pipe nets first, then the selected pipe net on top
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var net in snapshot.AtmosNets)
            {
                var isSelected = ReferenceEquals(net, selectedAtmos);
                if ((pass == 0 && isSelected) || (pass == 1 && !isSelected))
                    continue;

                var dimmed = (selectedAtmos != null && !isSelected) || hasSelectedDevices;
                var baseColor = AtmosPalette[Math.Abs(net.NetId - 1) % AtmosPalette.Length];
                var lineWidth = isSelected ? 0.14f : (dimmed ? 0.08f : 0.115f);

                // Draw pipe connection lines
                var segments = net.ConnectionSegments;
                if (segments.Count >= 2)
                {
                    var lineColor = baseColor.WithAlpha(dimmed ? 0.24f : (isSelected ? 0.96f : 0.86f));
                    var highlightColor = Color.FromHex("#FFD54F").WithAlpha(0.90f);

                    for (var i = 0; i + 1 < segments.Count; i += 2)
                    {
                        var a = segments[i];
                        var b = segments[i + 1];
                        if (!SegmentIntersectsBounds(bounds, a, b))
                            continue;

                        if (isSelected)
                            DrawThickLine(handle, a, b, lineWidth + 0.08f, highlightColor, extendCaps: true);

                        DrawThickLine(handle, a, b, lineWidth, lineColor, extendCaps: !dimmed);
                    }
                }
                else if (net.DeviceWorldPositions.Count == 0 &&
                         net.VentWorldPositions.Count == 0 &&
                         net.ScrubberWorldPositions.Count == 0)
                {
                    // Isolated single pipe segment with no neighbors: small dot instead of a box
                    var dotColor = baseColor.WithAlpha(dimmed ? 0.25f : 0.90f);
                    foreach (var pos in net.PipeWorldPositions)
                    {
                        if (!bounds.Contains(pos))
                            continue;

                        handle.DrawCircle(pos, isSelected ? 0.16f : 0.12f, dotColor);
                        if (isSelected)
                            handle.DrawCircle(pos, 0.21f, Color.FromHex("#FFD54F").WithAlpha(0.92f), filled: false);
                    }
                }

                // Draw boxes ONLY for real atmos devices/machines (pumps, valves, mixers, filters, sensors, thermo machines)
                var boxFill = baseColor.WithAlpha(dimmed ? 0.10f : (isSelected ? 0.42f : 0.28f));
                var boxBorder = isSelected
                    ? Color.White.WithAlpha(0.95f)
                    : baseColor.WithAlpha(dimmed ? 0.25f : 0.88f);

                foreach (var pos in net.DeviceWorldPositions)
                {
                    if (!bounds.Contains(pos))
                        continue;

                    var rect = Box2.CenteredAround(pos, new Vector2(0.68f, 0.68f));
                    handle.DrawRect(rect, boxFill);
                    handle.DrawRect(rect, boxBorder, filled: false);

                    if (isSelected)
                    {
                        var outer = Box2.CenteredAround(pos, new Vector2(0.80f, 0.80f));
                        handle.DrawRect(outer, Color.FromHex("#FFD54F").WithAlpha(0.92f), filled: false);
                    }
                }
            }
        }

        var ventColor = Color.FromHex("#00E5FF");
        var scrubberColor = Color.FromHex("#FF5252");

        if (snapshot.AtmosDevices.Count > 0)
        {
            foreach (var device in snapshot.AtmosDevices)
            {
                if (!device.IsOnCurrentMap || !bounds.Contains(device.WorldPosition))
                    continue;

                var isSelected = system.IsAtmosDeviceSelected(device.Entity);
                var inDragBox = dragBox is { } box && box.Contains(device.WorldPosition);
                var inSelectedNet = selectedAtmos != null && device.PipeNetIds.Contains(selectedAtmos.NetId);
                var dimmed = (selectedAtmos != null && !inSelectedNet) ||
                             (hasSelectedDevices && !isSelected && !inDragBox);

                var accent = device.Kind == MappingAtmosDeviceKind.Vent ? ventColor : scrubberColor;
                var radius = isSelected ? 0.38f : 0.34f;
                var fillAlpha = isSelected ? 0.62f : (dimmed ? 0.20f : 0.45f);
                var outlineAlpha = isSelected ? 1f : (dimmed ? 0.35f : 1f);

                handle.DrawCircle(device.WorldPosition, radius, accent.WithAlpha(fillAlpha));
                handle.DrawCircle(device.WorldPosition, radius, accent.WithAlpha(outlineAlpha), filled: false);

                var isEnabled = device.Kind == MappingAtmosDeviceKind.Vent
                    ? device.Vent?.Enabled ?? true
                    : device.Scrubber?.Enabled ?? true;
                if (!isEnabled)
                {
                    handle.DrawCircle(device.WorldPosition, 0.14f, Color.FromHex("#0B111AE8"));
                    handle.DrawCircle(device.WorldPosition, 0.08f, Color.FromHex("#90A4AE").WithAlpha(dimmed ? 0.45f : 0.95f));
                }

                if (isSelected)
                {
                    handle.DrawCircle(device.WorldPosition, 0.45f, Color.White.WithAlpha(0.98f), filled: false);
                    handle.DrawCircle(device.WorldPosition, 0.56f, Color.FromHex("#FFD54F").WithAlpha(0.95f), filled: false);
                }
                else if (inDragBox)
                {
                    handle.DrawCircle(device.WorldPosition, 0.48f, Color.FromHex("#76FF03").WithAlpha(0.95f), filled: false);
                }
            }
        }
        else
        {
            foreach (var net in snapshot.AtmosNets)
            {
                var isSelected = ReferenceEquals(net, selectedAtmos);
                var dimmed = (selectedAtmos != null && !isSelected) || hasSelectedDevices;
                var alpha = dimmed ? 0.20f : 0.45f;
                var outlineAlpha = dimmed ? 0.35f : 1f;

                foreach (var pos in net.VentWorldPositions)
                {
                    if (!bounds.Contains(pos))
                        continue;

                    handle.DrawCircle(pos, 0.34f, ventColor.WithAlpha(alpha));
                    handle.DrawCircle(pos, 0.34f, ventColor.WithAlpha(outlineAlpha), filled: false);
                }

                foreach (var pos in net.ScrubberWorldPositions)
                {
                    if (!bounds.Contains(pos))
                        continue;

                    handle.DrawCircle(pos, 0.34f, scrubberColor.WithAlpha(alpha));
                    handle.DrawCircle(pos, 0.34f, scrubberColor.WithAlpha(outlineAlpha), filled: false);
                }
            }
        }

        // Draw Air Alarms so mappers can click them to open UI (bypassing power/lock) or link devices
        var selectedAlarm = system.SelectedAirAlarm;
        var alarmBaseColor = Color.FromHex("#76FF03");
        foreach (var alarm in snapshot.AirAlarms)
        {
            if (!bounds.Contains(alarm.WorldPosition))
                continue;

            var isSelected = selectedAlarm != null && alarm.Entity == selectedAlarm.Entity;
            var rect = Box2.CenteredAround(alarm.WorldPosition, new Vector2(isSelected ? 0.74f : 0.62f, isSelected ? 0.74f : 0.62f));
            handle.DrawRect(rect, alarmBaseColor.WithAlpha(isSelected ? 0.45f : 0.25f), filled: true);
            handle.DrawRect(rect, isSelected ? Color.White : alarmBaseColor.WithAlpha(0.95f), filled: false);
            if (isSelected)
            {
                var outer = Box2.CenteredAround(alarm.WorldPosition, new Vector2(0.88f, 0.88f));
                handle.DrawRect(outer, Color.FromHex("#FFD54F").WithAlpha(0.95f), filled: false);
            }
        }

        if (dragBox is { } activeDrag)
        {
            handle.DrawRect(activeDrag, Color.FromHex("#4FC3F7").WithAlpha(0.16f), filled: true);
            handle.DrawRect(activeDrag, Color.FromHex("#FFD54F").WithAlpha(0.95f), filled: false);
        }
    }

    private static void DrawRouterWorld(
        DrawingHandleWorld handle,
        Box2Rotated worldBounds,
        MappingNetworkOverlaySnapshotEvent snapshot,
        MappingRouterNodeData? selectedRouter)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(2f);
        var routerColors = new Dictionary<NetEntity, Color>(snapshot.Routers.Count);
        for (var i = 0; i < snapshot.Routers.Count; i++)
        {
            var r = snapshot.Routers[i];
            routerColors[r.RouterEntity] = GetRouterColor(r.NetworkId, r.Operational, i);
        }

        // Draw links between peered routers
        foreach (var link in snapshot.RouterLinks)
        {
            var color = GetRouterColor(link.NetworkId, operational: true);
            var alpha = selectedRouter != null ? 0.25f : 0.85f;
            handle.DrawLine(link.FromWorld, link.ToWorld, color.WithAlpha(alpha));
        }

        // Draw predicted device-to-router connections
        foreach (var devLink in snapshot.RouterDeviceLinks)
        {
            if (selectedRouter != null)
            {
                if (!devLink.HasRouter || devLink.RouterEntity != selectedRouter.RouterEntity)
                    continue;

                var color = routerColors.TryGetValue(devLink.RouterEntity, out var rc)
                    ? rc
                    : GetRouterColor(devLink.NetworkId, operational: true);

                handle.DrawLine(devLink.DeviceWorldPosition, devLink.RouterWorldPosition, color.WithAlpha(0.75f));

                if (bounds.Contains(devLink.DeviceWorldPosition))
                {
                    handle.DrawCircle(devLink.DeviceWorldPosition, 0.30f, color.WithAlpha(0.45f));
                    handle.DrawCircle(devLink.DeviceWorldPosition, 0.30f, Color.White.WithAlpha(0.90f), filled: false);
                }

                continue;
            }

            if (devLink.HasRouter)
            {
                var color = routerColors.TryGetValue(devLink.RouterEntity, out var rc)
                    ? rc
                    : GetRouterColor(devLink.NetworkId, operational: true);

                handle.DrawLine(devLink.DeviceWorldPosition, devLink.RouterWorldPosition, color.WithAlpha(0.28f));

                if (bounds.Contains(devLink.DeviceWorldPosition))
                {
                    handle.DrawCircle(devLink.DeviceWorldPosition, 0.22f, color.WithAlpha(0.45f));
                    handle.DrawCircle(devLink.DeviceWorldPosition, 0.22f, color.WithAlpha(0.90f), filled: false);
                }
            }
            else if (bounds.Contains(devLink.DeviceWorldPosition))
            {
                handle.DrawCircle(devLink.DeviceWorldPosition, 0.26f, UncoveredDeviceColor.WithAlpha(0.35f));
                handle.DrawCircle(devLink.DeviceWorldPosition, 0.26f, UncoveredDeviceColor.WithAlpha(0.95f), filled: false);
            }
        }

        // Draw router nodes and coverage circles
        for (var i = 0; i < snapshot.Routers.Count; i++)
        {
            var router = snapshot.Routers[i];
            var isSelected = selectedRouter != null && router.RouterEntity == selectedRouter.RouterEntity;
            var dimmed = selectedRouter != null && !isSelected;
            var color = GetRouterColor(router.NetworkId, router.Operational, i);

            if (router.Range > 0.5f)
            {
                var visualRadius = MathF.Min(router.Range, 64f);
                var fillAlpha = dimmed ? 0.02f : (isSelected ? 0.11f : 0.06f);
                var ringAlpha = dimmed ? 0.12f : (isSelected ? 0.70f : 0.35f);
                handle.DrawCircle(router.WorldPosition, visualRadius, color.WithAlpha(fillAlpha));
                handle.DrawCircle(router.WorldPosition, visualRadius, color.WithAlpha(ringAlpha), filled: false);
            }

            if (!bounds.Contains(router.WorldPosition))
                continue;

            handle.DrawCircle(router.WorldPosition, 0.55f, color.WithAlpha(dimmed ? 0.18f : 0.45f));
            handle.DrawCircle(router.WorldPosition, 0.55f, color.WithAlpha(dimmed ? 0.35f : 1f), filled: false);

            if (isSelected)
            {
                handle.DrawCircle(router.WorldPosition, 0.74f, color.WithAlpha(0.95f), filled: false);
                handle.DrawCircle(router.WorldPosition, 0.84f, Color.White.WithAlpha(0.95f), filled: false);
            }
        }
    }

    private void DrawScreenLabels(in OverlayDrawArgs args, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var handle = args.ScreenHandle;
        var viewport = args.ViewportControl;
        if (viewport == null)
            return;

        var flags = _system.ActiveFlags;
        var worldBounds = args.WorldBounds.CalcBoundingBox().Enlarged(1f);

        if ((flags & MappingNetworkOverlayFlags.Power) != 0)
        {
            var selectedPower = _system.SelectedPowerNet;
            foreach (var net in snapshot.PowerNets)
            {
                if (!worldBounds.Contains(net.LabelWorldPosition))
                    continue;

                if (selectedPower != null && !ReferenceEquals(net, selectedPower))
                    continue;

                var screenPos = viewport.WorldToScreen(net.LabelWorldPosition);
                var text = $"{net.Voltage} #{net.NetId} | Max: {FormatPower(net.MaxSupplyW)} | Pot: {FormatPower(net.PotentialConsumptionW)}";
                DrawBadge(handle, screenPos, text, GetPowerColor(net.Voltage, net.NetId));
            }

            if (selectedPower != null)
            {
                foreach (var consumer in selectedPower.Consumers)
                {
                    if (!consumer.IsOnCurrentMap || !worldBounds.Contains(consumer.WorldPosition))
                        continue;

                    var screenPos = viewport.WorldToScreen(consumer.WorldPosition);
                    var offTag = consumer.IsEnabled ? string.Empty : " [OFF]";
                    var text = $"{consumer.Name} ({FormatPower(consumer.PotentialLoadW)}){offTag}";
                    var color = consumer.IsEnabled ? ConsumerHighlightColor : ConsumerDisabledColor;
                    DrawBadge(handle, screenPos + new Vector2(0, 14), text, color);
                }

                foreach (var device in selectedPower.HighlightDevices)
                {
                    if (!device.IsOnCurrentMap || !worldBounds.Contains(device.WorldPosition))
                        continue;

                    var screenPos = viewport.WorldToScreen(device.WorldPosition);
                    var tag = GetPowerDeviceTag(device.Kind);
                    var text = string.IsNullOrWhiteSpace(device.Name) ||
                               string.Equals(device.Name, tag, StringComparison.OrdinalIgnoreCase)
                        ? $"[{tag}]"
                        : $"[{tag}] {device.Name}";
                    DrawBadge(handle, screenPos + new Vector2(0, -20), text, GetPowerDeviceColor(device.Kind));
                }
            }
        }

        if ((flags & MappingNetworkOverlayFlags.Atmos) != 0)
        {
            if (_system.HasSelectedAtmosDevices)
            {
                var drawn = 0;
                const int maxSelectedDeviceBadges = 24;
                var selectedDevices = _system.SelectedAtmosDevices;
                for (var i = 0; i < selectedDevices.Count && drawn < maxSelectedDeviceBadges; i++)
                {
                    var device = selectedDevices[i];
                    if (!device.IsOnCurrentMap || !worldBounds.Contains(device.WorldPosition))
                        continue;

                    var screenPos = viewport.WorldToScreen(device.WorldPosition);
                    var accent = device.Kind == MappingAtmosDeviceKind.Vent
                        ? Color.FromHex("#00E5FF")
                        : Color.FromHex("#FF5252");
                    DrawBadge(handle, screenPos + new Vector2(0, -18), FormatAtmosDeviceBadge(device), accent);
                    drawn++;
                }
            }
            else
            {
                var selectedAtmos = _system.SelectedAtmosNet;
                foreach (var net in snapshot.AtmosNets)
                {
                    if (!worldBounds.Contains(net.LabelWorldPosition))
                        continue;

                    if (selectedAtmos != null && !ReferenceEquals(net, selectedAtmos))
                        continue;

                    var screenPos = viewport.WorldToScreen(net.LabelWorldPosition);
                    var text = $"Pipe #{net.NetId} | Vents: {net.VentCount} | Scrubbers: {net.ScrubberCount}";
                    var color = AtmosPalette[Math.Abs(net.NetId - 1) % AtmosPalette.Length];
                    DrawBadge(handle, screenPos + new Vector2(0, 18), text, color);
                }
            }

            foreach (var alarm in snapshot.AirAlarms)
            {
                if (!worldBounds.Contains(alarm.WorldPosition))
                    continue;

                var screenPos = viewport.WorldToScreen(alarm.WorldPosition);
                var text = $"[ALARM] {alarm.Name} ({alarm.LinkedDeviceCount})";
                DrawBadge(handle, screenPos + new Vector2(0, -20), text, Color.FromHex("#76FF03"));
            }
        }

        if ((flags & MappingNetworkOverlayFlags.AtmosGas) != 0)
            DrawHoveredGasTooltip(handle, snapshot, args.MapId);

        if ((flags & MappingNetworkOverlayFlags.Router) != 0)
        {
            var selectedRouter = _system.SelectedRouter;
            for (var i = 0; i < snapshot.Routers.Count; i++)
            {
                var router = snapshot.Routers[i];
                if (!worldBounds.Contains(router.WorldPosition))
                    continue;

                if (selectedRouter != null && router.RouterEntity != selectedRouter.RouterEntity)
                    continue;

                var screenPos = viewport.WorldToScreen(router.WorldPosition);
                var status = router.Operational ? $"Net #{router.NetworkId}" : "PAUSED/OFF";
                var guidTag = string.IsNullOrEmpty(router.DeviceGuid) ? string.Empty : $" [{router.DeviceGuid}]";
                var lockTag = string.IsNullOrEmpty(router.RouterPassword) ? string.Empty : " [LOCKED]";
                var text = $"{router.Label}{guidTag} ({status}, {router.PredictedDeviceCount} dev){lockTag}";
                DrawBadge(handle, screenPos + new Vector2(0, -18), text, GetRouterColor(router.NetworkId, router.Operational, i));
            }

            if (selectedRouter != null)
            {
                var selectedColor = GetRouterColor(selectedRouter.NetworkId, selectedRouter.Operational);
                foreach (var devLink in snapshot.RouterDeviceLinks)
                {
                    if (!devLink.HasRouter || devLink.RouterEntity != selectedRouter.RouterEntity)
                        continue;

                    if (!worldBounds.Contains(devLink.DeviceWorldPosition))
                        continue;

                    var screenPos = viewport.WorldToScreen(devLink.DeviceWorldPosition);
                    var text = string.IsNullOrWhiteSpace(devLink.DeviceKind)
                        ? devLink.DeviceName
                        : $"[{devLink.DeviceKind}] {devLink.DeviceName}";
                    DrawBadge(handle, screenPos + new Vector2(0, 14), text, selectedColor);
                }
            }
        }

        if ((flags & MappingNetworkOverlayFlags.Machines) != 0 &&
            _system.SelectedMachine is { } selectedMachine &&
            worldBounds.Contains(selectedMachine.WorldPosition))
        {
            var screenPos = viewport.WorldToScreen(selectedMachine.WorldPosition);
            DrawBadge(handle, screenPos + new Vector2(0, -18), selectedMachine.Name, GetMachineCategoryColor(selectedMachine.Categories));
        }
    }

    private void DrawHoveredGasTooltip(
        DrawingHandleScreen handle,
        MappingNetworkOverlaySnapshotEvent snapshot,
        MapId mapId)
    {
        if (snapshot.GasTiles.Count == 0)
            return;

        var mousePos = _input.MouseScreenPosition;
        if (!mousePos.IsValid || _ui.MouseGetControl(mousePos) is not IViewportControl vpControl)
            return;

        var mapCoords = vpControl.PixelToMap(mousePos.Position);
        if (mapCoords.MapId != mapId)
            return;

        MappingGasTileData? hovered = null;
        var bestDistSq = 0.55f * 0.55f;
        for (var i = 0; i < snapshot.GasTiles.Count; i++)
        {
            var tile = snapshot.GasTiles[i];
            var dSq = (tile.WorldCenter - mapCoords.Position).LengthSquared();
            if (dSq <= bestDistSq)
            {
                bestDistSq = dSq;
                hovered = tile;
            }
        }

        if (hovered == null)
            return;

        var sb = new StringBuilder();
        if (hovered.IsVacuum)
        {
            sb.Append($"Vacuum | {hovered.TemperatureK:0.#} K");
        }
        else
        {
            var tempC = hovered.TemperatureK - Atmospherics.T0C;
            sb.Append($"{hovered.PressureKpa:0.#} kPa | {hovered.TemperatureK:0.#} K ({tempC:0.#} C)");
            if (hovered.Moles != null && hovered.TotalMoles > 0f)
            {
                for (var g = 0; g < hovered.Moles.Length && g < Atmospherics.TotalNumberOfGases; g++)
                {
                    var m = hovered.Moles[g];
                    if (m <= Atmospherics.GasMinMoles)
                        continue;

                    var pct = m / hovered.TotalMoles * 100f;
                    sb.Append($" | {FormatGasShort((Gas) g)}:{pct:0.#}%");
                }
            }
        }

        DrawBadge(handle, mousePos.Position + new Vector2(0, 24), sb.ToString(), Color.FromHex("#4FC3F7"));
    }

    private static string FormatGasShort(Gas gas)
    {
        return gas switch
        {
            Gas.Oxygen => "O2",
            Gas.Nitrogen => "N2",
            Gas.CarbonDioxide => "CO2",
            Gas.Plasma => "PL",
            Gas.Tritium => "TR",
            Gas.WaterVapor => "H2O",
            Gas.Ammonia => "NH3",
            Gas.NitrousOxide => "N2O",
            Gas.Frezon => "FRZ",
            _ => gas.ToString(),
        };
    }

    private void DrawBadge(DrawingHandleScreen handle, Vector2 screenPos, string text, Color accent)
    {
        if (!float.IsFinite(screenPos.X) || !float.IsFinite(screenPos.Y))
            return;

        var size = handle.GetDimensions(_font, text, 1f);
        var pad = new Vector2(5f, 2f);
        var rect = UIBox2.FromDimensions(screenPos - new Vector2(size.X * 0.5f, size.Y * 0.5f) - pad, size + pad * 2f);
        handle.DrawRect(rect, Color.FromHex("#0B111AD8"));
        handle.DrawRect(rect, accent.WithAlpha(0.9f), filled: false);
        handle.DrawString(_font, rect.TopLeft + pad, text, Color.White);
    }

    public static Color GetPowerDeviceColor(MappingPowerDeviceKind kind)
    {
        return kind switch
        {
            MappingPowerDeviceKind.Apc => ApcHighlightColor,
            MappingPowerDeviceKind.Smes => SmesHighlightColor,
            _ => GeneratorHighlightColor,
        };
    }

    private static string GetPowerDeviceTag(MappingPowerDeviceKind kind)
    {
        return kind switch
        {
            MappingPowerDeviceKind.Apc => "APC",
            MappingPowerDeviceKind.Smes => "SMES",
            _ => "GEN",
        };
    }

    private static float GetPowerLineWidth(MappingPowerVoltage voltage, bool isSelected, bool dimmed)
    {
        if (dimmed)
        {
            return voltage switch
            {
                MappingPowerVoltage.HV => 0.10f,
                MappingPowerVoltage.MV => 0.08f,
                _ => 0.06f,
            };
        }

        if (isSelected)
        {
            return voltage switch
            {
                MappingPowerVoltage.HV => 0.18f,
                MappingPowerVoltage.MV => 0.15f,
                _ => 0.12f,
            };
        }

        return voltage switch
        {
            MappingPowerVoltage.HV => 0.16f,
            MappingPowerVoltage.MV => 0.12f,
            _ => 0.085f,
        };
    }

    private static bool SegmentIntersectsBounds(Box2 bounds, Vector2 a, Vector2 b)
    {
        if (bounds.Contains(a) || bounds.Contains(b))
            return true;

        var segBounds = new Box2(Vector2.Min(a, b), Vector2.Max(a, b));
        return bounds.Intersects(segBounds);
    }

    private static void DrawThickLine(
        DrawingHandleWorld handle,
        Vector2 start,
        Vector2 end,
        float width,
        Color color,
        bool extendCaps)
    {
        var delta = end - start;
        var lenSq = delta.LengthSquared();
        if (lenSq < 0.00001f)
            return;

        var invLen = 1f / MathF.Sqrt(lenSq);
        var dir = delta * invLen;
        var halfWidth = width * 0.5f;
        var perp = new Vector2(-dir.Y, dir.X) * halfWidth;

        if (extendCaps)
        {
            start -= dir * halfWidth;
            end += dir * halfWidth;
        }

        Vector2[] verts =
        [
            start - perp,
            start + perp,
            end - perp,
            end + perp,
        ];
        handle.DrawPrimitives(DrawPrimitiveTopology.TriangleStrip, verts, color);
    }

    private static Color GetPowerColor(MappingPowerVoltage voltage, int netId)
    {
        return voltage switch
        {
            MappingPowerVoltage.HV => (netId % 2 == 0) ? Color.FromHex("#FF7043") : Color.FromHex("#FF9800"),
            MappingPowerVoltage.MV => (netId % 2 == 0) ? Color.FromHex("#FFD54F") : Color.FromHex("#FFEE58"),
            _ => (netId % 2 == 0) ? Color.FromHex("#4DD0E1") : Color.FromHex("#80DEEA"),
        };
    }

    private static Color GetRouterColor(int networkId, bool operational, int fallbackIndex = 0)
    {
        if (networkId > 0)
            return RouterPalette[Math.Abs(networkId - 1) % RouterPalette.Length];

        if (!operational)
            return RouterPalette[Math.Abs(fallbackIndex) % RouterPalette.Length];

        return Color.FromHex("#9E9E9E");
    }

    public static string FormatPower(float watts)
    {
        var abs = MathF.Abs(watts);
        if (abs >= 1_000_000f)
            return $"{watts / 1_000_000f:0.##} MW";
        if (abs >= 1_000f)
            return $"{watts / 1_000f:0.#} kW";
        return $"{watts:0} W";
    }

    private static string FormatAtmosDeviceBadge(MappingAtmosDeviceData device)
    {
        if (device.Kind == MappingAtmosDeviceKind.Vent && device.Vent is { } vent)
        {
            if (!vent.Enabled)
                return "VENT [OFF]";

            var dirTag = vent.PumpDirection == VentPumpDirection.Releasing ? "OUT" : "SIPHON";
            var extBound = (vent.PressureChecks & VentPressureBound.ExternalBound) != 0;
            var intBound = (vent.PressureChecks & VentPressureBound.InternalBound) != 0;
            var boundTag = (extBound, intBound) switch
            {
                (true, true) => $"E:{vent.ExternalPressureBound.ToString("0.#", CultureInfo.InvariantCulture)} I:{vent.InternalPressureBound.ToString("0.#", CultureInfo.InvariantCulture)}",
                (true, false) => $"{vent.ExternalPressureBound.ToString("0.#", CultureInfo.InvariantCulture)} kPa",
                (false, true) => $"Int:{vent.InternalPressureBound.ToString("0.#", CultureInfo.InvariantCulture)} kPa",
                _ => "NoBound",
            };
            var ovrTag = vent.PressureLockoutOverride ? " +OVR" : string.Empty;
            return $"VENT [{dirTag} {boundTag}{ovrTag}]";
        }

        if (device.Kind == MappingAtmosDeviceKind.Scrubber && device.Scrubber is { } scrubber)
        {
            if (!scrubber.Enabled)
                return "SCRUB [OFF]";

            var modeTag = scrubber.PumpDirection == ScrubberPumpDirection.Siphoning
                ? "SIPHON"
                : (scrubber.WideNet ? "WIDE" : "SCRUB");
            var rateText = scrubber.TransferRate.ToString("0.#", CultureInfo.InvariantCulture);
            return scrubber.PumpDirection == ScrubberPumpDirection.Siphoning
                ? $"SCRUB [{modeTag} {rateText} L/s]"
                : $"SCRUB [{modeTag} {rateText} L/s | {scrubber.FilterGases.Count}g]";
        }

        return device.Name;
    }
}
