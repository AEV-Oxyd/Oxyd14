using System.Numerics;
using Content.Server._Oxyd.ZLevels.Atmos;
using Content.Server._Oxyd.ZLevels.Power;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Light.EntitySystems;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Conveyors;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Prototypes;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Atmos.Components;
using Content.Shared.Disposal.Tube;
using Content.Shared.Gravity;
using Content.Shared.Light.Components;
using Content.Shared.NodeContainer;
using Content.Shared.Parallax;
using Content.Shared.Shuttles.Components;
using Content.Shared.Station.Components;
using Robust.Server.GameStates;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Placement;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._Oxyd.ZLevels.Systems;

/// <summary>
/// Server-authoritative lifecycle management for Z-level map networks (<see cref="ZMapNetworkComponent"/>)
/// and aligned multi-Z grid assemblies (<see cref="MultiZGridComponent"/>), including prototype loading,
/// full Multi-Z map saving/loading, and vertical grid expansion.
/// </summary>
public sealed partial class ServerZLevelsSystem : SharedZLevelsSystem
{
    [Dependency] private PvsOverrideSystem _pvsOverride = default!;
    [Dependency] private MapLoaderSystem _mapLoader = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private MetaDataSystem _meta = default!;
    [Dependency] private SpaceLightSystem _spaceLight = default!;
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ITileDefinitionManager _tileDefs = default!;

    private EntityQuery<ZUnsavedTransientComponent> _unsavedTransientQuery;
    private EntityQuery<ZNetworkRiserComponent> _riserQuery;
    private EntityQuery<DisposalVerticalTubeComponent> _disposalVerticalQuery;
    private EntityQuery<VerticalConveyorComponent> _verticalConveyorQuery;
    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<ZLadderComponent> _ladderQuery;
    private EntityQuery<ZLevelHighGroundComponent> _highGroundQuery;
    private EntityQuery<NodeContainerComponent> _nodeContainerQuery;

    private const string OpenSpaceTileId = "OpenSpace";

    public override void Initialize()
    {
        base.Initialize();

        _unsavedTransientQuery = GetEntityQuery<ZUnsavedTransientComponent>();
        _riserQuery = GetEntityQuery<ZNetworkRiserComponent>();
        _disposalVerticalQuery = GetEntityQuery<DisposalVerticalTubeComponent>();
        _verticalConveyorQuery = GetEntityQuery<VerticalConveyorComponent>();
        _stairQuery = GetEntityQuery<ZStairComponent>();
        _ladderQuery = GetEntityQuery<ZLadderComponent>();
        _highGroundQuery = GetEntityQuery<ZLevelHighGroundComponent>();
        _nodeContainerQuery = GetEntityQuery<NodeContainerComponent>();
        _mapLoader.OnIsSerializable += OnCheckSerializable;

        InitializeGameMap();
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _mapLoader.OnIsSerializable -= OnCheckSerializable;
    }

    private void OnCheckSerializable(Entity<MetaDataComponent> ent, ref bool serializable)
    {
        if (_unsavedTransientQuery.HasComp(ent.Owner))
            serializable = false;
    }

    protected override void OnNetworkStartup(Entity<ZMapNetworkComponent> ent, ref ComponentStartup args)
    {
        base.OnNetworkStartup(ent, ref args);
        _pvsOverride.AddGlobalOverride(ent.Owner);
        RewireMapLinks(ent.Comp);
    }

    protected override void OnMultiZGridStartup(Entity<MultiZGridComponent> ent, ref ComponentStartup args)
    {
        base.OnMultiZGridStartup(ent, ref args);
        _pvsOverride.AddGlobalOverride(ent.Owner);
        RewireDeckLinks(ent.Comp);
        ent.Comp.PhysicsMassDirty = true;

        // Notify AtmosphereSystem and other deck observers when a Multi-Z assembly is loaded from YAML.
        if (ent.Comp.Decks.Count > 0 &&
            ent.Comp.MasterDeck.IsValid() &&
            !TerminatingOrDeleted(ent.Comp.MasterDeck) &&
            XformQuery.TryComp(ent.Comp.MasterDeck, out var masterXform) &&
            masterXform.MapUid is { Valid: true } masterMapUid)
        {
            var deckEv = new MultiZGridDeckChangedEvent(
                ent.Owner,
                ent.Comp.MasterDeck,
                GetDepth(masterMapUid),
                Added: true);
            RaiseLocalEvent(ref deckEv);
        }
    }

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
        {
            assembly.MasterDeck = gridUid;
            assembly.OriginDepth = depth;
        }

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
    /// Saves every deck grid in <paramref name="assemblyUid"/> (or inferred from a member deck grid UID)
    /// into the folder-based Multi-Z format (<c>&lt;folder&gt;/&lt;name&gt;.yml</c> + <c>levels/&lt;depth&gt;.yml</c>).
    /// </summary>
    public int SaveMultiZAssembly(EntityUid assemblyUid, ResPath directoryPath)
    {
        return TrySaveMultiZAssembly(assemblyUid, directoryPath, out _, out var saved) ? saved : 0;
    }

    /// <summary>
    /// Ensures <paramref name="gridUid"/> and its map belong to a <see cref="ZMapNetworkComponent"/> and
    /// <see cref="MultiZGridComponent"/> assembly, promoting a single-Z grid on demand without breaking its existing pressurization.
    /// </summary>
    public Entity<MultiZGridComponent>? EnsureGridMultiZAssembly(
        EntityUid gridUid,
        bool? forceIsShip = null,
        bool preserveLegacyImplicitCeiling = true)
    {
        if (TerminatingOrDeleted(gridUid) || !GridQuery.HasComp(gridUid) || !XformQuery.TryComp(gridUid, out var xform))
            return null;

        if (TryGetMultiZAssembly(gridUid, out var existingAssembly))
            return existingAssembly;

        if (xform.MapUid is not { } mapUid)
            return null;

        var hadLegacyRoof = preserveLegacyImplicitCeiling && HasComp<ImplicitRoofComponent>(gridUid);

        EntityUid networkUid;
        int depth;
        if (TryGetZNetwork(mapUid, out var existingNet))
        {
            networkUid = existingNet.Owner;
            depth = GetDepth(mapUid);
        }
        else
        {
            var net = CreateZNetwork();
            networkUid = net.Owner;
            depth = 0;
            AddMapToNetwork(networkUid, mapUid, depth, "Deck 0");
        }

        var isShip = forceIsShip ?? (HasComp<ShuttleComponent>(gridUid) &&
                                     TryComp<PhysicsComponent>(gridUid, out var phys) &&
                                     phys.BodyType == BodyType.Dynamic &&
                                     !HasComp<StationMemberComponent>(gridUid) &&
                                     !HasComp<BecomesStationComponent>(gridUid));

        var name = MetaData(gridUid).EntityName;
        var assembly = CreateMultiZGridAssembly(networkUid, isShip, name);
        assembly.Comp.OriginDepth = depth;
        var deck = AttachDeckGrid(assembly.Owner, gridUid, depth, makeMaster: true);

        if (hadLegacyRoof)
        {
            deck.Comp.ImplicitCeiling = true;
            Dirty(deck);
        }

        return assembly;
    }

    /// <summary>
    /// Ensures an aligned sibling deck grid exists at <paramref name="targetDepth"/> for <paramref name="anchorGridUid"/>,
    /// creating the Z-map and aligned grid on demand. Enforces the 6-level player limit (+1 above, -5 below)
    /// when <paramref name="enforcePlayerLimits"/> is true.
    /// </summary>
    public bool TryExpandGridZLevel(
        EntityUid anchorGridUid,
        int targetDepth,
        out EntityUid targetGridUid,
        out string? failReason,
        bool enforcePlayerLimits = true,
        bool preserveLegacyImplicitCeiling = true,
        bool failIfDeckExists = false)
    {
        targetGridUid = EntityUid.Invalid;
        failReason = null;

        if (TerminatingOrDeleted(anchorGridUid) || !GridQuery.TryComp(anchorGridUid, out var anchorGrid) || !XformQuery.TryComp(anchorGridUid, out var anchorXform))
        {
            failReason = "Invalid grid.";
            return false;
        }

        if (enforcePlayerLimits && !CanPlayerExpandGridToDepth(anchorGridUid, targetDepth, out failReason))
            return false;

        var assemblyNullable = EnsureGridMultiZAssembly(
            anchorGridUid,
            preserveLegacyImplicitCeiling: preserveLegacyImplicitCeiling);
        if (assemblyNullable is not { } assembly)
        {
            failReason = "Unable to initialize Multi-Z grid assembly.";
            return false;
        }

        if (assembly.Comp.Decks.TryGetValue(targetDepth, out var existingDeck) && Exists(existingDeck))
        {
            if (failIfDeckExists)
            {
                failReason = $"A deck already exists at depth {targetDepth}.";
                return false;
            }

            targetGridUid = existingDeck;
            return true;
        }

        if (enforcePlayerLimits && !CanPlayerExpandGridToDepth(anchorGridUid, targetDepth, out failReason))
            return false;

        var (masterPos, masterRot) = TransformSys.GetWorldPositionRotation(
            Exists(assembly.Comp.MasterDeck) ? assembly.Comp.MasterDeck : anchorGridUid);

        // Safety check: if a sibling Z-map already exists at targetDepth, make sure we don't spawn
        // an overlapping grid on top of an existing grid at this location.
        if (TryGetMapAtDepth(assembly.Comp.NetworkUid, targetDepth, out var existingTargetMapUid) &&
            TryComp<MapComponent>(existingTargetMapUid, out var existingTargetMapComp) &&
            HasOverlappingGridOnMap(existingTargetMapComp.MapId, anchorGridUid, anchorGrid, masterPos))
        {
            failReason = $"An existing grid already occupies Deck {(targetDepth > 0 ? $"+{targetDepth}" : targetDepth.ToString())} at this location.";
            return false;
        }

        var sourceMapUid = anchorXform.MapUid ?? EntityUid.Invalid;
        var runMapInit = sourceMapUid.IsValid() && TryComp<MapComponent>(sourceMapUid, out var srcMapComp) && MapSys.IsInitialized(srcMapComp.MapId);
        var targetZMap = EnsureMapAtDepth(assembly.Comp.NetworkUid, targetDepth, runMapInit: runMapInit);
        var targetMapComp = Comp<MapComponent>(targetZMap.Owner);

        if (sourceMapUid.IsValid())
        {
            CopyMapEnvironmentToSibling(sourceMapUid, targetZMap.Owner, targetMapComp.MapId);
            if (!runMapInit)
                MapSys.SetPaused(targetMapComp.MapId, MapSys.IsPaused(Comp<MapComponent>(sourceMapUid).MapId));
        }

        var newGrid = MapSys.CreateGridEntity(targetMapComp.MapId);
        var baseName = string.IsNullOrWhiteSpace(assembly.Comp.Name) ? MetaData(anchorGridUid).EntityName : assembly.Comp.Name;
        var depthLabel = targetDepth > 0 ? $"Deck +{targetDepth}" : $"Deck {targetDepth}";
        _meta.SetEntityName(newGrid.Owner, $"{baseName} ({depthLabel})");

        TransformSys.SetWorldPositionRotation(newGrid.Owner, masterPos, masterRot);

        if (TryComp<GravityComponent>(anchorGridUid, out var anchorGrav))
        {
            var newGrav = EnsureComp<GravityComponent>(newGrid.Owner);
            newGrav.Enabled = anchorGrav.Enabled;
            newGrav.Inherent = anchorGrav.Inherent;
            Dirty(newGrid.Owner, newGrav);
        }

        if (assembly.Comp.IsShip && TryComp<PhysicsComponent>(newGrid.Owner, out var newPhys))
        {
            _physics.SetBodyType(newGrid.Owner, BodyType.Dynamic, body: newPhys);
            _physics.SetFixedRotation(newGrid.Owner, false, body: newPhys);
            if (TryComp<PhysicsComponent>(anchorGridUid, out var anchorPhys))
            {
                _physics.SetLinearDamping(newGrid.Owner, newPhys, anchorPhys.LinearDamping);
                _physics.SetAngularDamping(newGrid.Owner, newPhys, anchorPhys.AngularDamping);
                _physics.SetLinearVelocity(newGrid.Owner, anchorPhys.LinearVelocity, body: newPhys);
                _physics.SetAngularVelocity(newGrid.Owner, anchorPhys.AngularVelocity, body: newPhys);
            }
        }

        AttachDeckGrid(assembly.Owner, newGrid.Owner, targetDepth);

        if (TryComp<StationMemberComponent>(anchorGridUid, out var stationMember))
            _station.AddGridToStation(stationMember.Station, newGrid.Owner);

        targetGridUid = newGrid.Owner;
        return true;
    }

    /// <summary>
    /// Copies lighting, atmosphere, and parallax properties from an existing Z-map onto a newly created sibling Z-map.
    /// </summary>
    public void CopyMapEnvironmentToSibling(EntityUid sourceMapUid, EntityUid targetMapUid, MapId targetMapId)
    {
        if (HasComp<SpaceLightComponent>(sourceMapUid))
        {
            _spaceLight.ApplySpaceLightToMap(targetMapUid, targetMapId);
        }
        else if (TryComp<MapLightComponent>(sourceMapUid, out var srcLight))
        {
            var dstLight = EnsureComp<MapLightComponent>(targetMapUid);
            dstLight.AmbientLightColor = srcLight.AmbientLightColor;
            Dirty(targetMapUid, dstLight);
        }

        if (TryComp<MapAtmosphereComponent>(sourceMapUid, out var srcAtmos))
        {
            _atmos.SetMapAtmosphere(targetMapUid, srcAtmos.Space, srcAtmos.Mixture);
        }

        if (TryComp<ParallaxComponent>(sourceMapUid, out var srcParallax))
        {
            var dstParallax = EnsureComp<ParallaxComponent>(targetMapUid);
            dstParallax.Parallax = srcParallax.Parallax;
            Dirty(targetMapUid, dstParallax);
        }
    }

    [SubscribeLocalEvent]
    private void OnDeckTerminating(Entity<MultiZGridDeckComponent> ent, ref EntityTerminatingEvent args)
    {
        if (!TerminatingOrDeleted(ent.Comp.AssemblyUid))
            DetachDeckGrid(ent.Comp.AssemblyUid, ent.Owner);
    }

    private bool HasOverlappingGridOnMap(MapId targetMapId, EntityUid anchorGridUid, MapGridComponent anchorGrid, Vector2 fallbackWorldPos)
    {
        if (MapSys.TryFindGridAt(targetMapId, fallbackWorldPos, out _, out _))
            return true;

        if (anchorGrid.LocalAABB.IsEmpty())
            return false;

        var worldBounds = TransformSys.GetWorldMatrix(anchorGridUid).TransformBox(anchorGrid.LocalAABB);
        var intersecting = new List<Entity<MapGridComponent>>();
        MapSys.FindGridsIntersecting(targetMapId, worldBounds, ref intersecting);
        return intersecting.Count > 0;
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

    /// <summary>
    /// Ensures an <c>OpenSpace</c> tile is stamped on demand when placing a riser, connector, or edge-allowed
    /// structure onto a never-tiled edge adjacent to a solid floor (or aligned with an adjacent Multi-Z deck).
    /// Existing non-empty tiles (including <c>Lattice</c> or solid plating) are left untouched.
    /// </summary>
    public bool TryStampOpenSpaceOnDemand(
        EntityCoordinates location,
        out EntityCoordinates snappedGridCoords,
        bool allowVerticalDeckSupport = false)
    {
        snappedGridCoords = location;

        if (!TryFindAdjacentGridForEdgePlacement(
                location,
                out var gridUid,
                out var grid,
                out var tileIdx,
                allowVerticalDeckSupport))
        {
            return false;
        }

        if (!MapSys.TryGetTile(grid, tileIdx, out var existing) || existing.IsEmpty)
        {
            if (!_tileDefs.TryGetDefinition(OpenSpaceTileId, out var openSpaceDef))
                return false;

            MapSys.SetTile(gridUid, grid, tileIdx, new Tile(openSpaceDef.TileId));
        }

        snappedGridCoords = MapSys.GridTileToLocal(gridUid, grid, tileIdx);
        return true;
    }

    [SubscribeLocalEvent]
    private void OnPlacementEntity(PlacementEntityEvent ev)
    {
        if (ev.PlacementEventAction != PlacementEventAction.Create)
            return;

        var entity = ev.EditedEntity;
        if (TerminatingOrDeleted(entity) || !IsZConnectorEntity(entity))
            return;

        if (!XformQuery.TryComp(entity, out var xform))
            return;

        // Already anchored on an existing non-empty tile -> nothing to stamp.
        if (xform.Anchored &&
            xform.GridUid is { Valid: true } curGridUid &&
            GridQuery.TryComp(curGridUid, out var curGrid) &&
            MapSys.TryGetTile(curGrid, MapSys.LocalToTile(curGridUid, curGrid, xform.Coordinates), out var curTile) &&
            !curTile.IsEmpty)
        {
            return;
        }

        if (!TryStampOpenSpaceOnDemand(ev.Coordinates, out var snappedCoords, allowVerticalDeckSupport: true))
            return;

        TransformSys.SetCoordinates(entity, xform, snappedCoords, xform.LocalRotation);
        if (!xform.Anchored)
            TransformSys.AnchorEntity(entity, xform);
    }

    private bool IsZConnectorEntity(EntityUid uid)
    {
        if (_riserQuery.HasComp(uid) ||
            _disposalVerticalQuery.HasComp(uid) ||
            _verticalConveyorQuery.HasComp(uid) ||
            _stairQuery.HasComp(uid) ||
            _ladderQuery.HasComp(uid) ||
            _highGroundQuery.HasComp(uid))
        {
            return true;
        }

        if (_nodeContainerQuery.TryComp(uid, out var container))
        {
            foreach (var node in container.Nodes.Values)
            {
                if (node is VerticalCableNode or VerticalPipeNode)
                    return true;
            }
        }

        return false;
    }
}
