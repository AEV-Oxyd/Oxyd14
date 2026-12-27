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
            DrawPowerWorld(handle, args.WorldBounds, snapshot);

        if ((flags & MappingNetworkOverlayFlags.Atmos) != 0)
            DrawAtmosWorld(handle, args.WorldBounds, snapshot);

        if ((flags & MappingNetworkOverlayFlags.Router) != 0)
            DrawRouterWorld(handle, args.WorldBounds, snapshot);

        handle.UseShader(null);
    }

    private static void DrawPowerWorld(DrawingHandleWorld handle, Box2Rotated worldBounds, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(1.5f);

        foreach (var net in snapshot.PowerNets)
        {
            var baseColor = GetPowerColor(net.Voltage, net.NetId);
            var fill = baseColor.WithAlpha(0.32f);
            var border = baseColor.WithAlpha(0.85f);

            foreach (var pos in net.NodeWorldPositions)
            {
                if (!bounds.Contains(pos))
                    continue;

                var rect = Box2.CenteredAround(pos, new Vector2(0.82f, 0.82f));
                handle.DrawRect(rect, fill);
                handle.DrawRect(rect, border, filled: false);
            }
        }
    }

    private static void DrawAtmosWorld(DrawingHandleWorld handle, Box2Rotated worldBounds, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(1.5f);

        foreach (var net in snapshot.AtmosNets)
        {
            var baseColor = AtmosPalette[Math.Abs(net.NetId - 1) % AtmosPalette.Length];
            var fill = baseColor.WithAlpha(0.30f);
            var border = baseColor.WithAlpha(0.85f);

            foreach (var pos in net.PipeWorldPositions)
            {
                if (!bounds.Contains(pos))
                    continue;

                var rect = Box2.CenteredAround(pos, new Vector2(0.72f, 0.72f));
                handle.DrawRect(rect, fill);
                handle.DrawRect(rect, border, filled: false);
            }

            // Highlight Vents (bright cyan circle)
            var ventColor = Color.FromHex("#00E5FF");
            foreach (var pos in net.VentWorldPositions)
            {
                if (!bounds.Contains(pos))
                    continue;

                handle.DrawCircle(pos, 0.34f, ventColor.WithAlpha(0.45f));
                handle.DrawCircle(pos, 0.34f, ventColor, filled: false);
            }

            // Highlight Scrubbers (bright red-orange circle)
            var scrubberColor = Color.FromHex("#FF5252");
            foreach (var pos in net.ScrubberWorldPositions)
            {
                if (!bounds.Contains(pos))
                    continue;

                handle.DrawCircle(pos, 0.34f, scrubberColor.WithAlpha(0.45f));
                handle.DrawCircle(pos, 0.34f, scrubberColor, filled: false);
            }
        }
    }

    private static void DrawRouterWorld(DrawingHandleWorld handle, Box2Rotated worldBounds, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var bounds = worldBounds.CalcBoundingBox().Enlarged(2f);

        // Draw links between peered routers
        foreach (var link in snapshot.RouterLinks)
        {
            var color = GetRouterColor(link.NetworkId, operational: true);
            handle.DrawLine(link.FromWorld, link.ToWorld, color.WithAlpha(0.85f));
        }

        // Draw router nodes and coverage circles
        foreach (var router in snapshot.Routers)
        {
            var color = GetRouterColor(router.NetworkId, router.Operational);

            if (router.Range > 0.5f)
            {
                var visualRadius = MathF.Min(router.Range, 64f);
                handle.DrawCircle(router.WorldPosition, visualRadius, color.WithAlpha(0.06f));
                handle.DrawCircle(router.WorldPosition, visualRadius, color.WithAlpha(0.35f), filled: false);
            }

            if (!bounds.Contains(router.WorldPosition))
                continue;

            handle.DrawCircle(router.WorldPosition, 0.55f, color.WithAlpha(0.45f));
            handle.DrawCircle(router.WorldPosition, 0.55f, color, filled: false);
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
            foreach (var net in snapshot.PowerNets)
            {
                if (!worldBounds.Contains(net.LabelWorldPosition))
                    continue;

                var screenPos = viewport.WorldToScreen(net.LabelWorldPosition);
                var text = $"{net.Voltage} #{net.NetId} | Max: {FormatPower(net.MaxSupplyW)}";
                DrawBadge(handle, screenPos, text, GetPowerColor(net.Voltage, net.NetId));
            }
        }

        if ((flags & MappingNetworkOverlayFlags.Atmos) != 0)
        {
            foreach (var net in snapshot.AtmosNets)
            {
                if (!worldBounds.Contains(net.LabelWorldPosition))
                    continue;

                var screenPos = viewport.WorldToScreen(net.LabelWorldPosition);
                var text = $"Pipe #{net.NetId} | Vents: {net.VentCount} | Scrubbers: {net.ScrubberCount}";
                var color = AtmosPalette[Math.Abs(net.NetId - 1) % AtmosPalette.Length];
                DrawBadge(handle, screenPos + new Vector2(0, 18), text, color);
            }
        }

        if ((flags & MappingNetworkOverlayFlags.Router) != 0)
        {
            foreach (var router in snapshot.Routers)
            {
                if (!worldBounds.Contains(router.WorldPosition))
                    continue;

                var screenPos = viewport.WorldToScreen(router.WorldPosition);
                var status = router.Operational ? $"Net #{router.NetworkId}" : "OFFLINE";
                var text = $"{router.Label} ({status}, {router.CachedDeviceCount} dev)";
                DrawBadge(handle, screenPos + new Vector2(0, -18), text, GetRouterColor(router.NetworkId, router.Operational));
            }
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

    private static Color GetPowerColor(MappingPowerVoltage voltage, int netId)
    {
        return voltage switch
        {
            MappingPowerVoltage.HV => (netId % 2 == 0) ? Color.FromHex("#FF7043") : Color.FromHex("#FF9800"),
            MappingPowerVoltage.MV => (netId % 2 == 0) ? Color.FromHex("#FFD54F") : Color.FromHex("#FFEE58"),
            _ => (netId % 2 == 0) ? Color.FromHex("#4DD0E1") : Color.FromHex("#80DEEA"),
        };
    }

    private static Color GetRouterColor(int networkId, bool operational)
    {
        if (!operational || networkId <= 0)
            return Color.FromHex("#9E9E9E");

        return RouterPalette[Math.Abs(networkId - 1) % RouterPalette.Length];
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
