using System.Numerics;
using Content.Client.Resources;
using Content.Shared.Mapping;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Enums;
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

    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceCache _resources = default!;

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

    protected override void Draw(in OverlayDrawArgs args)
    {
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

        if ((flags & MappingNetworkOverlayFlags.Power) != 0)
            DrawPowerWorld(handle, args.WorldBounds, snapshot, _system.SelectedPowerNet);

        if ((flags & MappingNetworkOverlayFlags.Atmos) != 0)
            DrawAtmosWorld(handle, args.WorldBounds, snapshot, _system.SelectedAtmosNet);

        if ((flags & MappingNetworkOverlayFlags.Router) != 0)
            DrawRouterWorld(handle, args.WorldBounds, snapshot, _system.SelectedRouter);

        if ((flags & MappingNetworkOverlayFlags.Machines) != 0)
            DrawMachinesWorld(handle, args.WorldBounds, snapshot, _system.SelectedMachine);

        handle.UseShader(null);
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

        foreach (var net in snapshot.PowerNets)
        {
            var isSelected = ReferenceEquals(net, selectedPower);
            var dimmed = selectedPower != null && !isSelected;

            var baseColor = GetPowerColor(net.Voltage, net.NetId);
            var fill = baseColor.WithAlpha(dimmed ? 0.10f : (isSelected ? 0.44f : 0.32f));
            var border = isSelected
                ? Color.White.WithAlpha(0.95f)
                : baseColor.WithAlpha(dimmed ? 0.25f : 0.85f);

            foreach (var pos in net.NodeWorldPositions)
            {
                if (!bounds.Contains(pos))
                    continue;

                var rect = Box2.CenteredAround(pos, new Vector2(0.82f, 0.82f));
                handle.DrawRect(rect, fill);
                handle.DrawRect(rect, border, filled: false);
            }
        }

        if (selectedPower == null)
            return;

        foreach (var consumer in selectedPower.Consumers)
        {
            if (!bounds.Contains(consumer.WorldPosition))
                continue;

            var color = consumer.IsEnabled ? ConsumerHighlightColor : ConsumerDisabledColor;
            handle.DrawCircle(consumer.WorldPosition, 0.34f, color.WithAlpha(0.42f));
            handle.DrawCircle(consumer.WorldPosition, 0.34f, color.WithAlpha(0.95f), filled: false);
            handle.DrawCircle(consumer.WorldPosition, 0.46f, Color.White.WithAlpha(0.75f), filled: false);
        }

        foreach (var device in selectedPower.HighlightDevices)
        {
            if (!bounds.Contains(device.WorldPosition))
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
        MappingNetworkOverlaySnapshotEvent snapshot,
        MappingAtmosNetData? selectedAtmos)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(1.5f);

        foreach (var net in snapshot.AtmosNets)
        {
            var isSelected = ReferenceEquals(net, selectedAtmos);
            var dimmed = selectedAtmos != null && !isSelected;

            var baseColor = AtmosPalette[Math.Abs(net.NetId - 1) % AtmosPalette.Length];
            var fill = baseColor.WithAlpha(dimmed ? 0.10f : (isSelected ? 0.46f : 0.30f));
            var border = isSelected
                ? Color.White.WithAlpha(0.95f)
                : baseColor.WithAlpha(dimmed ? 0.25f : 0.85f);

            foreach (var pos in net.PipeWorldPositions)
            {
                if (!bounds.Contains(pos))
                    continue;

                var rect = Box2.CenteredAround(pos, new Vector2(0.72f, 0.72f));
                handle.DrawRect(rect, fill);
                handle.DrawRect(rect, border, filled: false);

                if (isSelected)
                {
                    var outer = Box2.CenteredAround(pos, new Vector2(0.86f, 0.86f));
                    handle.DrawRect(outer, Color.FromHex("#FFD54F").WithAlpha(0.92f), filled: false);
                }
            }

            // Highlight Vents (bright cyan circle)
            var ventColor = Color.FromHex("#00E5FF");
            var ventAlpha = dimmed ? 0.20f : 0.45f;
            var ventOutlineAlpha = dimmed ? 0.35f : 1f;
            foreach (var pos in net.VentWorldPositions)
            {
                if (!bounds.Contains(pos))
                    continue;

                handle.DrawCircle(pos, 0.34f, ventColor.WithAlpha(ventAlpha));
                handle.DrawCircle(pos, 0.34f, ventColor.WithAlpha(ventOutlineAlpha), filled: false);
            }

            // Highlight Scrubbers (bright red-orange circle)
            var scrubberColor = Color.FromHex("#FF5252");
            var scrubberAlpha = dimmed ? 0.20f : 0.45f;
            var scrubberOutlineAlpha = dimmed ? 0.35f : 1f;
            foreach (var pos in net.ScrubberWorldPositions)
            {
                if (!bounds.Contains(pos))
                    continue;

                handle.DrawCircle(pos, 0.34f, scrubberColor.WithAlpha(scrubberAlpha));
                handle.DrawCircle(pos, 0.34f, scrubberColor.WithAlpha(scrubberOutlineAlpha), filled: false);
            }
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
                    if (!worldBounds.Contains(consumer.WorldPosition))
                        continue;

                    var screenPos = viewport.WorldToScreen(consumer.WorldPosition);
                    var offTag = consumer.IsEnabled ? string.Empty : " [OFF]";
                    var text = $"{consumer.Name} ({FormatPower(consumer.PotentialLoadW)}){offTag}";
                    var color = consumer.IsEnabled ? ConsumerHighlightColor : ConsumerDisabledColor;
                    DrawBadge(handle, screenPos + new Vector2(0, 14), text, color);
                }

                foreach (var device in selectedPower.HighlightDevices)
                {
                    if (!worldBounds.Contains(device.WorldPosition))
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

    private void DrawBadge(DrawingHandleScreen handle, Vector2 screenPos, string text, Color accent)
    {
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
}
