using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.GameTicking;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared.CCVar;
using Content.Shared.Light.Components;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.Light.EntitySystems;

/// <summary>
/// Applies `starlight` to space maps (and companion Multi-Z sibling maps in space Z-networks)
/// while preserving explicit per-map light setups.
/// </summary>
public sealed partial class SpaceLightSystem : EntitySystem
{
    // This really just exists to avoid doing mapping changes for all of them.

    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private SharedMapSystem _map = default!;

    private Color _spaceLightColor;
    private readonly HashSet<MapId> _spaceLightMaps = new();

    public override void Initialize()
    {
        base.Initialize();

        Subs.CVar(_cfg, CCVars.SpaceLightColor, OnSpaceLightColorChanged, true);

        SubscribeLocalEvent<PostGameMapLoad>(OnPostGameMapLoad);
        SubscribeLocalEvent<MultiZGameMapLoadedEvent>(OnMultiZGameMapLoaded, after: [typeof(ServerMultiZDebugMapSystem)]);
        SubscribeLocalEvent<MultiZMapNetworkInitializedEvent>(OnMultiZMapNetworkInitialized);
        SubscribeLocalEvent<MultiZGridDeckChangedEvent>(OnMultiZGridDeckChanged);
        SubscribeLocalEvent<MapRemovedEvent>(OnMapRemoved);
    }

    private void OnPostGameMapLoad(PostGameMapLoad ev)
    {
        if (!_map.TryGetMap(ev.Map, out var mapUid))
            return;

        // MapLight is often intentionally set for planet/salvage/arena maps, so don't overwrite it.
        if (HasComp<MapLightComponent>(mapUid.Value))
            return;

        ApplySpaceLightToMap(mapUid.Value, ev.Map);

        if (TryComp<ZMapComponent>(mapUid.Value, out var zMap) && zMap.NetworkUid.IsValid())
            PropagateSpaceLightToNetwork(zMap.NetworkUid);
    }

    private void OnMultiZGameMapLoaded(ref MultiZGameMapLoadedEvent ev)
    {
        PropagateSpaceLightToNetwork(ev.NetworkUid);
    }

    private void OnMultiZMapNetworkInitialized(ref MultiZMapNetworkInitializedEvent ev)
    {
        PropagateSpaceLightToNetwork(ev.NetworkUid);
    }

    private void OnMultiZGridDeckChanged(ref MultiZGridDeckChangedEvent ev)
    {
        if (!ev.Added)
            return;

        if (TryComp<MultiZGridComponent>(ev.AssemblyUid, out var assembly) && assembly.NetworkUid.IsValid())
            PropagateSpaceLightToNetwork(assembly.NetworkUid);
    }

    /// <summary>
    /// Ensures every sibling map in a space-lit <see cref="ZMapNetworkComponent"/> shares the same
    /// <see cref="SpaceLightComponent"/> and starlight ambient color without overwriting explicit
    /// per-map <see cref="MapLightComponent"/> setups.
    /// </summary>
    public void PropagateSpaceLightToNetwork(EntityUid networkUid)
    {
        if (!TryComp<ZMapNetworkComponent>(networkUid, out var net))
            return;

        var networkUsesSpaceLight = false;
        foreach (var mapUid in net.ZLevels.Values)
        {
            if (HasComp<SpaceLightComponent>(mapUid))
            {
                networkUsesSpaceLight = true;
                break;
            }
        }

        if (!networkUsesSpaceLight)
            return;

        foreach (var mapUid in net.ZLevels.Values)
        {
            if (TerminatingOrDeleted(mapUid) || HasComp<MapLightComponent>(mapUid))
                continue;

            if (!TryComp<MapComponent>(mapUid, out var mapComp) || mapComp.MapId == MapId.Nullspace)
                continue;

            ApplySpaceLightToMap(mapUid, mapComp.MapId);
        }
    }

    /// <summary>
    /// Marks <paramref name="mapUid"/> as space-starlight lit and assigns the current space ambient light color.
    /// </summary>
    public void ApplySpaceLightToMap(EntityUid mapUid, MapId mapId)
    {
        EnsureComp<SpaceLightComponent>(mapUid);
        _spaceLightMaps.Add(mapId);
        _map.SetAmbientLight(mapId, _spaceLightColor);
    }

    private void OnMapRemoved(MapRemovedEvent ev)
    {
        _spaceLightMaps.Remove(ev.MapId);
    }

    private void OnSpaceLightColorChanged(string value)
    {
        _spaceLightColor = ParseSpaceLightColor(value);

        foreach (var mapId in _spaceLightMaps)
        {
            if (!_map.MapExists(mapId))
                continue;

            _map.SetAmbientLight(mapId, _spaceLightColor);
        }
    }

    private static Color ParseSpaceLightColor(string value)
    {
        if (!Color.TryFromHex(value, out var color))
            color = Color.FromHex(CCVars.DefaultSpaceLightColor);

        return Color.FromSrgb(color);
    }
}
