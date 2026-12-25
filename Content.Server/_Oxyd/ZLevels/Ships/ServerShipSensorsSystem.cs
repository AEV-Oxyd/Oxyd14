using System.Numerics;
using Content.Server._Oxyd.Guns;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ships;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Robust.Server.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.ZLevels.Ships;

/// <summary>
/// Server-authoritative zero-PVS-leak multi-Z sensor feed for <see cref="ShipWeaponsConsoleComponent"/>.
/// Caches simplified collinear hull perimeter edge segments per <see cref="MapGridComponent"/> (rebuilt
/// only when <c>LastTileModifiedTick</c> advances) and pushes compact <see cref="ShipWeaponsRadarState"/>
/// snapshots to active consoles via the Active Component pattern (<see cref="ActiveShipWeaponsUiComponent"/>).
/// </summary>
public sealed partial class ServerShipSensorsSystem : EntitySystem
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedShuttleSystem _shuttles = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private IGameTiming _timing = default!;

    private EntityQuery<ShipWeaponsConsoleComponent> _consoleQuery;
    private EntityQuery<ShipWeaponMountComponent> _weaponQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<IFFComponent> _iffQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<MultiZGridDeckComponent> _deckQuery;
    private EntityQuery<MultiZGridComponent> _assemblyQuery;
    private EntityQuery<MapComponent> _mapCompQuery;

    private static readonly (DirectionFlag Dir, Vector2i Offset)[] CardinalOffsets =
    [
        (DirectionFlag.South, new Vector2i(0, -1)),
        (DirectionFlag.East, new Vector2i(1, 0)),
        (DirectionFlag.North, new Vector2i(0, 1)),
        (DirectionFlag.West, new Vector2i(-1, 0)),
    ];

    private readonly Dictionary<EntityUid, CachedHullOutline> _hullCache = new();
    private List<Entity<MapGridComponent>> _gridsScratch = new(32);
    private readonly HashSet<Vector2i> _tileSetScratch = new(256);
    private readonly List<Vector2i> _tileListScratch = new(256);
    private readonly List<(Vector2 Start, Vector2 End)> _edgesScratch = new(256);

    public override void Initialize()
    {
        base.Initialize();

        _consoleQuery = GetEntityQuery<ShipWeaponsConsoleComponent>();
        _weaponQuery = GetEntityQuery<ShipWeaponMountComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
        _iffQuery = GetEntityQuery<IFFComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _deckQuery = GetEntityQuery<MultiZGridDeckComponent>();
        _assemblyQuery = GetEntityQuery<MultiZGridComponent>();
        _mapCompQuery = GetEntityQuery<MapComponent>();

        Subs.BuiEvents<ShipWeaponsConsoleComponent>(ShipWeaponsUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnConsoleUiOpened);
            subs.Event<BoundUIClosedEvent>(OnConsoleUiClosed);
            subs.Event<ShipWeaponsSelectTargetZMessage>(OnSelectTargetZ);
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var curTime = _timing.CurTime;
        var query = EntityQueryEnumerator<ActiveShipWeaponsUiComponent, ShipWeaponsConsoleComponent>();
        while (query.MoveNext(out var uid, out _, out var console))
        {
            if (!_ui.IsUiOpen(uid, ShipWeaponsUiKey.Key))
            {
                RemCompDeferred<ActiveShipWeaponsUiComponent>(uid);
                continue;
            }

            if (curTime < console.NextUpdateTime)
                continue;

            console.NextUpdateTime = curTime + TimeSpan.FromSeconds(MathF.Max(0.05f, console.UpdateIntervalSeconds));
            PushRadarState(uid, console);
        }
    }

    [SubscribeLocalEvent]
    private void OnGridTerminating(Entity<MapGridComponent> ent, ref EntityTerminatingEvent args)
    {
        _hullCache.Remove(ent.Owner);
    }

    private void OnConsoleUiOpened(Entity<ShipWeaponsConsoleComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<ActiveShipWeaponsUiComponent>(ent.Owner);
        ent.Comp.NextUpdateTime = TimeSpan.Zero;
        PushRadarState(ent.Owner, ent.Comp);
    }

    private void OnConsoleUiClosed(Entity<ShipWeaponsConsoleComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ShipWeaponsUiKey.Key))
            RemCompDeferred<ActiveShipWeaponsUiComponent>(ent.Owner);
    }

    private void OnSelectTargetZ(Entity<ShipWeaponsConsoleComponent> ent, ref ShipWeaponsSelectTargetZMessage args)
    {
        ent.Comp.SelectedTargetDepth = args.TargetDepth;
        Dirty(ent);
        PushRadarState(ent.Owner, ent.Comp);
    }

    /// <summary>
    /// Computes and pushes the latest zero-PVS-leak <see cref="ShipWeaponsRadarState"/> to all open
    /// UI sessions on <paramref name="consoleUid"/>.
    /// </summary>
    public void PushRadarState(EntityUid consoleUid, ShipWeaponsConsoleComponent? console = null)
    {
        if (!Resolve(consoleUid, ref console, false))
            return;

        if (!_ui.HasUi(consoleUid, ShipWeaponsUiKey.Key))
            return;

        var state = BuildRadarState(consoleUid, console);
        _ui.SetUiState(consoleUid, ShipWeaponsUiKey.Key, state);
    }

    /// <summary>
    /// Builds a compact, zero-PVS-leak multi-Z tactical snapshot centered on <paramref name="consoleUid"/>.
    /// Scans every Z-level in the console's <see cref="ZMapNetworkComponent"/> (or single map if unstacked)
    /// without subscribing the viewer's PVS to enemy grids or interiors.
    /// </summary>
    public ShipWeaponsRadarState BuildRadarState(EntityUid consoleUid, ShipWeaponsConsoleComponent? console = null)
    {
        var state = new ShipWeaponsRadarState();
        if (!Resolve(consoleUid, ref console, false) || !_xformQuery.TryComp(consoleUid, out var consoleXform))
            return state;

        var (originPos, originRot) = _transform.GetWorldPositionRotation(consoleXform);
        var range = MathF.Max(16f, console.SensorRange);
        var ownMapUid = consoleXform.MapUid;
        var ownGridUid = consoleXform.GridUid;
        var ownDepth = ownMapUid != null ? _zLevels.GetDepth(ownMapUid.Value) : 0;

        EntityUid? ownAssemblyUid = null;
        MultiZGridComponent? ownAssembly = null;
        if (ownGridUid is { } gUid && _deckQuery.TryComp(gUid, out var ownDeck) &&
            _assemblyQuery.TryComp(ownDeck.AssemblyUid, out var asm))
        {
            ownAssemblyUid = ownDeck.AssemblyUid;
            ownAssembly = asm;
            originRot = _transform.GetWorldRotation(gUid);
        }

        state.OriginWorldPos = originPos;
        state.OriginWorldRot = originRot;
        state.OwnDepth = ownDepth;
        state.TargetDepth = console.SelectedTargetDepth;
        state.MaxRange = range;
        state.OwnAssemblyUid = ownAssemblyUid != null ? GetNetEntity(ownAssemblyUid.Value) : null;

        // Collect all Z-levels in the active network (or single current map if not on a Z-network)
        var mapsToScan = new List<(int Depth, EntityUid MapUid, MapId MapId, string DeckName)>(8);
        if (ownMapUid != null && _zLevels.TryGetZNetwork(ownMapUid.Value, out var net))
        {
            for (var depth = net.Comp.MinDepth; depth <= net.Comp.MaxDepth; depth++)
            {
                if (!net.Comp.TryGetMapAtDepth(depth, out var mapUid) ||
                    !_mapCompQuery.TryComp(mapUid, out var mapComp))
                {
                    continue;
                }

                var deckName = TryComp<ZMapComponent>(mapUid, out var zMap) && !string.IsNullOrWhiteSpace(zMap.DeckName)
                    ? zMap.DeckName
                    : $"Deck {depth:+#;-#;0}";
                mapsToScan.Add((depth, mapUid, mapComp.MapId, deckName));
            }
        }
        else if (ownMapUid != null && _mapCompQuery.TryComp(ownMapUid.Value, out var singleMapComp))
        {
            mapsToScan.Add((0, ownMapUid.Value, singleMapComp.MapId, "Main Deck"));
        }

        var sweepBox = new Box2(originPos - new Vector2(range), originPos + new Vector2(range));

        // 1) Scan simplified hull outlines across all Z-levels (never streams enemy interior entities!)
        for (var m = 0; m < mapsToScan.Count; m++)
        {
            var (depth, _, mapId, deckName) = mapsToScan[m];
            _gridsScratch.Clear();
            _map.FindGridsIntersecting(mapId, sweepBox, ref _gridsScratch, approx: true, includeMap: false);

            var deckContactCount = 0;
            for (var i = 0; i < _gridsScratch.Count; i++)
            {
                var grid = _gridsScratch[i];
                var gridUid = grid.Owner;
                if (TerminatingOrDeleted(gridUid) || !_physQuery.TryComp(gridUid, out var body))
                    continue;

                _iffQuery.TryComp(gridUid, out var iff);
                var isSelf = gridUid == ownGridUid ||
                             (ownAssemblyUid != null &&
                              _deckQuery.TryComp(gridUid, out var gridDeckSelf) &&
                              gridDeckSelf.AssemblyUid == ownAssemblyUid.Value);

                if (!isSelf && !_shuttles.CanDraw(gridUid, body, iff))
                    continue;

                var outline = GetOrBuildHullOutline(gridUid, grid.Comp);
                if (outline.Segments.Length == 0)
                    continue;

                var (gridPos, gridRot) = _transform.GetWorldPositionRotation(gridUid);
                EntityUid? contactAssembly = null;
                string? label = null;
                if (_deckQuery.TryComp(gridUid, out var contactDeck) &&
                    _assemblyQuery.TryComp(contactDeck.AssemblyUid, out var contactAsm))
                {
                    contactAssembly = contactDeck.AssemblyUid;
                    if (!string.IsNullOrWhiteSpace(contactAsm.Name))
                        label = contactAsm.Name;
                }

                label ??= _shuttles.GetIFFLabel(gridUid, self: isSelf, iff) ?? MetaData(gridUid).EntityName;
                var iffColor = _shuttles.GetIFFColor(gridUid, self: isSelf, iff);

                state.Contacts.Add(new ShipRadarContact
                {
                    GridUid = GetNetEntity(gridUid),
                    AssemblyUid = contactAssembly != null ? GetNetEntity(contactAssembly.Value) : null,
                    Depth = depth,
                    WorldPosition = gridPos,
                    WorldRotation = gridRot,
                    Label = label,
                    IffColor = iffColor,
                    IsSelf = isSelf,
                    LocalBounds = outline.LocalBounds,
                    HullSegments = outline.Segments,
                });

                if (!isSelf)
                    deckContactCount++;
            }

            state.Decks.Add(new ShipDeckSummary
            {
                Depth = depth,
                DeckName = deckName,
                ContactCount = deckContactCount,
            });
        }

        // 2) Gather own ship's weapon mounts across all decks of the MultiZGrid assembly (or single grid)
        var curTime = _timing.CurTime;
        var weaponQuery = EntityQueryEnumerator<ShipWeaponMountComponent, TransformComponent>();
        while (weaponQuery.MoveNext(out var weaponUid, out var mount, out var wXform))
        {
            if (TerminatingOrDeleted(weaponUid) || !wXform.Anchored || wXform.GridUid is not { } wGrid)
                continue;

            var belongsToOwnShip = wGrid == ownGridUid ||
                                   (ownAssembly != null &&
                                    _deckQuery.TryComp(wGrid, out var wDeck) &&
                                    wDeck.AssemblyUid == ownAssemblyUid);
            if (!belongsToOwnShip)
                continue;

            var wDepth = wXform.MapUid != null ? _zLevels.GetDepth(wXform.MapUid.Value) : 0;
            var cooldownRem = MathF.Max(0f, (float) (mount.NextFireTime - curTime).TotalSeconds);

            state.Weapons.Add(new ShipWeaponMountSummary
            {
                MountUid = GetNetEntity(weaponUid),
                Name = mount.MountName,
                Depth = wDepth,
                WorldPosition = _transform.GetWorldPosition(wXform),
                MuzzleLocalZ = mount.MuzzleLocalZ,
                MinElevationDeg = mount.MinElevationDeg,
                MaxElevationDeg = mount.MaxElevationDeg,
                MaxRange = mount.MaxRange,
                IsHitscan = mount.IsHitscan,
                CooldownRemaining = cooldownRem,
            });
        }

        // 3) Gather live 3D ballistic projectile blips within sensor range across scanned Z-levels
        var rangeSq = range * range;
        var projQuery = EntityQueryEnumerator<ActiveOxydProjectileComponent, OxydProjectileComponent, TransformComponent>();
        while (projQuery.MoveNext(out var projUid, out _, out var proj, out var pXform))
        {
            if (TerminatingOrDeleted(projUid) || pXform.MapUid is not { } pMapUid)
                continue;

            // Only show projectiles inside the same Z-network (or same map)
            var inNetwork = false;
            for (var m = 0; m < mapsToScan.Count; m++)
            {
                if (mapsToScan[m].MapUid == pMapUid)
                {
                    inNetwork = true;
                    break;
                }
            }

            if (!inNetwork)
                continue;

            var pos = _transform.GetWorldPosition(pXform);
            if ((pos - originPos).LengthSquared() > rangeSq)
                continue;

            var vel = _physQuery.TryComp(projUid, out var pBody) ? pBody.LinearVelocity : proj.initialMovement;
            var worldZ = proj.HasZTrajectory
                ? proj.CurrentZ
                : _zLevels.GetDepth(pMapUid) + 0.5f;

            state.Projectiles.Add(new ShipProjectileBlip
            {
                WorldPosition = pos,
                WorldZ = worldZ,
                VelocityXY = vel,
                ZDeltaPerMeter = proj.HasZTrajectory ? proj.ZDeltaPerMeter : 0f,
            });
        }

        return state;
    }

    /// <summary>
    /// Returns cached simplified perimeter edges for <paramref name="gridUid"/>, rebuilding lazily
    /// only when <see cref="MapGridComponent.LastTileModifiedTick"/> changes.
    /// </summary>
    public CachedHullOutline GetOrBuildHullOutline(EntityUid gridUid, MapGridComponent grid)
    {
        if (_hullCache.TryGetValue(gridUid, out var existing) &&
            existing.LastModifiedTick == grid.LastTileModifiedTick)
        {
            return existing;
        }

        _tileSetScratch.Clear();
        _tileListScratch.Clear();
        _edgesScratch.Clear();

        var tileSize = grid.TileSize;
        var rator = _map.GetAllTiles(gridUid, grid);
        while (rator.MoveNext(out var tileRef))
        {
            if (tileRef.Value.Tile.IsEmpty)
                continue;

            var idx = tileRef.Value.GridIndices;
            _tileSetScratch.Add(idx);
            _tileListScratch.Add(idx);
        }

        for (var i = 0; i < _tileListScratch.Count; i++)
        {
            var idx = _tileListScratch[i];
            var bl = new Vector2(idx.X * tileSize, idx.Y * tileSize);
            var br = bl + new Vector2(tileSize, 0f);
            var tr = bl + new Vector2(tileSize, tileSize);
            var tl = bl + new Vector2(0f, tileSize);

            for (var d = 0; d < CardinalOffsets.Length; d++)
            {
                var (dir, offset) = CardinalOffsets[d];
                if (_tileSetScratch.Contains(idx + offset))
                    continue;

                var edge = dir switch
                {
                    DirectionFlag.South => (bl, br),
                    DirectionFlag.East => (br, tr),
                    DirectionFlag.North => (tr, tl),
                    DirectionFlag.West => (tl, bl),
                    _ => (bl, br),
                };

                _edgesScratch.Add(edge);
            }
        }

        // Merge collinear contiguous perimeter segments to keep network snapshots compact
        var merged = true;
        while (merged)
        {
            merged = false;
            for (var i = 0; i < _edgesScratch.Count; i++)
            {
                var (start, end) = _edgesScratch[i];
                for (var j = i + 1; j < _edgesScratch.Count; j++)
                {
                    var (nStart, nEnd) = _edgesScratch[j];
                    if (!end.Equals(nStart))
                        continue;

                    var d1 = end - start;
                    var d2 = nEnd - nStart;
                    if (MathF.Abs(d1.X * d2.Y - d1.Y * d2.X) > 1e-4f)
                        continue;

                    _edgesScratch[i] = (start, nEnd);
                    _edgesScratch.RemoveAt(j);
                    merged = true;
                    break;
                }
            }
        }

        var segments = new Vector2[_edgesScratch.Count * 2];
        for (var i = 0; i < _edgesScratch.Count; i++)
        {
            segments[i * 2] = _edgesScratch[i].Start;
            segments[i * 2 + 1] = _edgesScratch[i].End;
        }

        var cached = new CachedHullOutline(grid.LastTileModifiedTick, grid.LocalAABB, segments);
        _hullCache[gridUid] = cached;
        return cached;
    }

    public readonly record struct CachedHullOutline(
        GameTick LastModifiedTick,
        Box2 LocalBounds,
        Vector2[] Segments);
}
