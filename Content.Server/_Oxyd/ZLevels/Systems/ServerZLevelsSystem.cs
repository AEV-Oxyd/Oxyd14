using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Prototypes;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Light.Components;
using Robust.Server.GameStates;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._Oxyd.ZLevels.Systems;

/// <summary>
/// Server-authoritative lifecycle management for Z-level map networks (<see cref="ZMapNetworkComponent"/>)
/// and aligned multi-Z grid assemblies (<see cref="MultiZGridComponent"/>), including prototype loading and saving.
/// </summary>
public sealed partial class ServerZLevelsSystem : SharedZLevelsSystem
{
    [Dependency] private PvsOverrideSystem _pvsOverride = default!;
    [Dependency] private MapLoaderSystem _mapLoader = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    /// <summary>
    /// Creates a new nullspace <see cref="ZMapNetworkComponent"/> with a global PVS override.
    /// </summary>
    public Entity<ZMapNetworkComponent> CreateZNetwork()
    {
        var uid = Spawn(null, MapCoordinates.Nullspace);
        var net = AddComp<ZMapNetworkComponent>(uid);
        _pvsOverride.AddGlobalOverride(uid);
        Dirty(uid, net);
        return (uid, net);
    }

    /// <summary>
    /// Registers an existing map entity at <paramref name="depth"/> inside <paramref name="networkUid"/>,
    /// updating neighbor <c>MapAbove</c> / <c>MapBelow</c> links across the stack.
    /// </summary>
    public Entity<ZMapComponent> AddMapToNetwork(
        EntityUid networkUid,
        EntityUid mapUid,
        int depth,
        string? deckName = null)
    {
        var net = Comp<ZMapNetworkComponent>(networkUid);

        var zMap = EnsureComp<ZMapComponent>(mapUid);
        zMap.NetworkUid = networkUid;
        zMap.Depth = depth;
        if (deckName != null)
            zMap.DeckName = deckName;

        net.ZLevels[depth] = mapUid;
        net.RebuildDerivedCaches();

        RewireMapLinks(net);
        Dirty(networkUid, net);
        return (mapUid, zMap);
    }

    /// <summary>
    /// Ensures a map exists at <paramref name="depth"/> in <paramref name="networkUid"/>, creating one if absent.
    /// </summary>
    public Entity<ZMapComponent> EnsureMapAtDepth(
        EntityUid networkUid,
        int depth,
        string? deckName = null,
        bool runMapInit = true)
    {
        if (TryGetMapAtDepth(networkUid, depth, out var existing))
        {
            var existingComp = Comp<ZMapComponent>(existing);
            if (deckName != null && string.IsNullOrWhiteSpace(existingComp.DeckName))
            {
                existingComp.DeckName = deckName;
                Dirty(existing, existingComp);
            }

            return (existing, existingComp);
        }

        var mapUid = MapSys.CreateMap(out _, runMapInit: runMapInit);
        return AddMapToNetwork(networkUid, mapUid, depth, deckName);
    }

    /// <summary>
    /// Creates a new nullspace <see cref="MultiZGridComponent"/> assembly bound to <paramref name="networkUid"/>.
    /// </summary>
    public Entity<MultiZGridComponent> CreateMultiZGridAssembly(
        EntityUid networkUid,
        bool isShip,
        string name = "")
    {
        var uid = Spawn(null, MapCoordinates.Nullspace);
        var assembly = AddComp<MultiZGridComponent>(uid);
        assembly.NetworkUid = networkUid;
        assembly.IsShip = isShip;
        assembly.Name = name;

        _pvsOverride.AddGlobalOverride(uid);
        Dirty(uid, assembly);
        return (uid, assembly);
    }

    /// <summary>
    /// Attaches a grid entity to <paramref name="assemblyUid"/> at <paramref name="depth"/>,
    /// enforcing world-origin and rotation alignment with the assembly's MasterDeck and wiring <c>GridAbove</c>/<c>GridBelow</c>.
    /// </summary>
    public Entity<MultiZGridDeckComponent> AttachDeckGrid(
        EntityUid assemblyUid,
        EntityUid gridUid,
        int depth,
        bool makeMaster = false)
    {
        var assembly = Comp<MultiZGridComponent>(assemblyUid);

        var deck = EnsureComp<MultiZGridDeckComponent>(gridUid);
        deck.AssemblyUid = assemblyUid;
        deck.Depth = depth;

        // Multi-Z decks do not use explicit roof components; roofs are physical floor tiles on decks above.
        RemComp<ImplicitRoofComponent>(gridUid);
        RemComp<RoofComponent>(gridUid);

        // Align world pose to existing MasterDeck if present
        if (assembly.MasterDeck.IsValid() && Exists(assembly.MasterDeck) && assembly.MasterDeck != gridUid)
        {
            var (masterPos, masterRot) = TransformSys.GetWorldPositionRotation(assembly.MasterDeck);
            TransformSys.SetWorldPositionRotation(gridUid, masterPos, masterRot);
        }

        assembly.Decks[depth] = gridUid;
        if (makeMaster || !assembly.MasterDeck.IsValid() || !Exists(assembly.MasterDeck))
            assembly.MasterDeck = gridUid;

        assembly.PhysicsMassDirty = true;
        assembly.RebuildSortedDecks();

        RewireDeckLinks(assembly);
        Dirty(assemblyUid, assembly);

        var ev = new MultiZGridDeckChangedEvent(assemblyUid, gridUid, depth, Added: true);
        RaiseLocalEvent(ref ev);

        return (gridUid, deck);
    }

    /// <summary>
    /// Detaches a deck grid from its <see cref="MultiZGridComponent"/> assembly (e.g. on grid deletion or split).
    /// </summary>
    public void DetachDeckGrid(EntityUid assemblyUid, EntityUid gridUid)
    {
        if (!MultiZGridQuery.TryComp(assemblyUid, out var assembly))
            return;

        if (!MultiZDeckQuery.TryComp(gridUid, out var deck))
            return;

        var depth = deck.Depth;
        if (assembly.Decks.TryGetValue(depth, out var registered) && registered == gridUid)
            assembly.Decks.Remove(depth);

        RemComp<MultiZGridDeckComponent>(gridUid);

        if (assembly.MasterDeck == gridUid)
        {
            assembly.MasterDeck = EntityUid.Invalid;
            if (assembly.Decks.TryGetValue(0, out var deckZero))
                assembly.MasterDeck = deckZero;
            else
            {
                foreach (var (_, candidate) in assembly.Decks)
                {
                    assembly.MasterDeck = candidate;
                    break;
                }
            }
        }

        assembly.PhysicsMassDirty = true;
        assembly.RebuildSortedDecks();
        RewireDeckLinks(assembly);
        Dirty(assemblyUid, assembly);

        var ev = new MultiZGridDeckChangedEvent(assemblyUid, gridUid, depth, Added: false);
        RaiseLocalEvent(ref ev);
    }

    /// <summary>
    /// Loads a stacked multi-Z station or ship from a <see cref="MultiZMapPrototype"/> into an existing or new Z-network.
    /// </summary>
    public Entity<MultiZGridComponent>? LoadMultiZPrototype(
        ProtoId<MultiZMapPrototype> protoId,
        EntityUid? existingNetworkUid = null,
        Vector2 worldOffset = default,
        Angle rotation = default,
        bool runMapInit = true)
    {
        if (!_proto.TryIndex(protoId, out var proto))
        {
            Log.Error($"Unknown MultiZMapPrototype '{protoId}'.");
            return null;
        }

        var networkUid = existingNetworkUid ?? CreateZNetwork().Owner;
        var assembly = CreateMultiZGridAssembly(networkUid, proto.IsShip, proto.Name);

        var opts = new DeserializationOptions { InitializeMaps = runMapInit };
        var sortedDepths = new List<int>(proto.Decks.Keys);
        sortedDepths.Sort();

        foreach (var depth in sortedDepths)
        {
            var path = proto.Decks[depth];
            proto.DeckNames.TryGetValue(depth, out var deckName);

            var zMap = EnsureMapAtDepth(networkUid, depth, deckName, runMapInit);
            var mapId = Comp<MapComponent>(zMap.Owner).MapId;

            if (!_mapLoader.TryLoadGrid(mapId, path, out var loadedGrid, opts, worldOffset, rotation) ||
                loadedGrid == null)
            {
                Log.Error($"Failed to load deck {depth} grid '{path}' for MultiZMapPrototype '{protoId}'.");
                continue;
            }

            var isMaster = depth == proto.MasterDepth;
            AttachDeckGrid(assembly.Owner, loadedGrid.Value.Owner, depth, makeMaster: isMaster);
        }

        return assembly;
    }

    /// <summary>
    /// Saves every deck grid in <paramref name="assemblyUid"/> to <c>{directoryPath}/deck_{depth}.yml</c>.
    /// </summary>
    public int SaveMultiZAssembly(EntityUid assemblyUid, ResPath directoryPath)
    {
        if (!MultiZGridQuery.TryComp(assemblyUid, out var assembly))
            return 0;

        var saved = 0;
        foreach (var (depth, gridUid) in assembly.SortedDecks)
        {
            if (!Exists(gridUid))
                continue;

            var filePath = directoryPath / $"deck_{depth}.yml";
            if (_mapLoader.TrySaveGrid(gridUid, filePath))
                saved++;
        }

        return saved;
    }

    [SubscribeLocalEvent]
    private void OnDeckTerminating(Entity<MultiZGridDeckComponent> ent, ref EntityTerminatingEvent args)
    {
        if (!TerminatingOrDeleted(ent.Comp.AssemblyUid))
            DetachDeckGrid(ent.Comp.AssemblyUid, ent.Owner);
    }

    private void RewireMapLinks(ZMapNetworkComponent net)
    {
        foreach (var (depth, mapUid) in net.ZLevels)
        {
            if (!ZMapQuery.TryComp(mapUid, out var zMap))
                continue;

            zMap.MapAbove = net.ZLevels.TryGetValue(depth + 1, out var above) ? above : null;
            zMap.MapBelow = net.ZLevels.TryGetValue(depth - 1, out var below) ? below : null;
            Dirty(mapUid, zMap);
        }
    }

    private void RewireDeckLinks(MultiZGridComponent assembly)
    {
        foreach (var (depth, gridUid) in assembly.Decks)
        {
            if (!MultiZDeckQuery.TryComp(gridUid, out var deck))
                continue;

            deck.GridAbove = assembly.Decks.TryGetValue(depth + 1, out var above) ? above : null;
            deck.GridBelow = assembly.Decks.TryGetValue(depth - 1, out var below) ? below : null;
            Dirty(gridUid, deck);
        }
    }
}
