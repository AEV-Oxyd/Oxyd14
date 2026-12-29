using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Content.Client.Decals.Overlays;
using Content.Shared.Decals;
using Content.Shared._Oxyd.TileBorder;
using Content.Shared.Maps;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Client.Decals
{
    public sealed partial class DecalSystem : SharedDecalSystem
    {
        [Dependency] private IOverlayManager _overlayManager = default!;
        [Dependency] private SpriteSystem _sprites = default!;
        [Dependency] private SharedMapSystem _mapSystem = default!;
        [Dependency] private SharedTransformSystem _transform = default!;
        [Dependency] private TurfSystem _turf = default!;

        [Dependency] private EntityQuery<MapGridComponent> _gridQuery;
        [Dependency] private EntityQuery<ChunkEntityComponent> _chunkEntityQuery;
        [Dependency] private EntityQuery<MetaDataComponent> _metaQuery;

        private readonly Dictionary<EntityUid, HashSet<EntityUid>> _decalChunksByRoot = new();
        private readonly Dictionary<EntityUid, EntityUid> _trackedChunkRoot = new();
        private readonly HashSet<EntityUid> _unresolvedDecalChunks = new();
        private DecalOverlay? _overlay;

        public override void Initialize()
        {
            base.Initialize();

            _overlay = new DecalOverlay(_sprites, EntityManager, ProtoMan, this);
            _overlayManager.AddOverlay(_overlay);
        }

        protected override void OnChunkStartup(Entity<DecalChunkComponent> ent, ref ComponentStartup args)
        {
            base.OnChunkStartup(ent, ref args);
            TrackDecalChunk(ent.Owner);
        }

        [SubscribeLocalEvent]
        private void OnDecalAfterState(EntityUid uid, DecalChunkComponent component, ref AfterAutoHandleStateEvent args)
        {
            component.NextPredictedDecal = ushort.MaxValue;
            TrackDecalChunk(uid);
        }

        [SubscribeLocalEvent]
        private void OnDecalChunkShutdown(Entity<DecalChunkComponent> ent, ref ComponentShutdown args)
        {
            UntrackDecalChunk(ent.Owner);
        }

        [SubscribeLocalEvent]
        private void OnDecalChunkTerminating(Entity<DecalChunkComponent> ent, ref EntityTerminatingEvent args)
        {
            UntrackDecalChunk(ent.Owner);
        }

        private void TrackDecalChunk(EntityUid uid)
        {
            if (!_chunkEntityQuery.TryComp(uid, out var chunkEnt) || !chunkEnt.Root.IsValid())
            {
                _unresolvedDecalChunks.Add(uid);
                return;
            }

            _unresolvedDecalChunks.Remove(uid);

            if (_trackedChunkRoot.TryGetValue(uid, out var prevRoot))
            {
                if (prevRoot == chunkEnt.Root)
                    return;

                if (_decalChunksByRoot.TryGetValue(prevRoot, out var prevSet))
                {
                    prevSet.Remove(uid);
                    if (prevSet.Count == 0)
                        _decalChunksByRoot.Remove(prevRoot);
                }
            }

            if (!_decalChunksByRoot.TryGetValue(chunkEnt.Root, out var set))
            {
                set = new HashSet<EntityUid>();
                _decalChunksByRoot[chunkEnt.Root] = set;
            }

            set.Add(uid);
            _trackedChunkRoot[uid] = chunkEnt.Root;
        }

        private void UntrackDecalChunk(EntityUid uid)
        {
            _unresolvedDecalChunks.Remove(uid);

            if (!_trackedChunkRoot.Remove(uid, out var root))
                return;

            if (_decalChunksByRoot.TryGetValue(root, out var set))
            {
                set.Remove(uid);
                if (set.Count == 0)
                    _decalChunksByRoot.Remove(root);
            }
        }

        private void ResolvePendingDecalChunks()
        {
            if (_unresolvedDecalChunks.Count == 0)
                return;

            var snapshot = new List<EntityUid>(_unresolvedDecalChunks);
            foreach (var uid in snapshot)
            {
                if (TerminatingOrDeleted(uid) || !DecalChunkQuery.HasComp(uid))
                {
                    _unresolvedDecalChunks.Remove(uid);
                    continue;
                }

                if (_chunkEntityQuery.TryComp(uid, out var chunkEnt) && chunkEnt.Root.IsValid())
                    TrackDecalChunk(uid);
            }
        }

        /// <summary>
        /// Returns all client-known <see cref="DecalChunkComponent"/> chunk entities whose <see cref="ChunkEntityComponent.Root"/>
        /// matches <paramref name="root"/>, including nullspace chunk entities that arrived before their root grid received
        /// <see cref="MapGridComponent"/> in the same game state.
        /// </summary>
        public bool TryGetTrackedDecalChunks(EntityUid root, [NotNullWhen(true)] out HashSet<EntityUid>? chunks)
        {
            ResolvePendingDecalChunks();
            return _decalChunksByRoot.TryGetValue(root, out chunks) && chunks.Count > 0;
        }

        public bool IsChunkEntityAvailable(EntityUid uid)
        {
            return _metaQuery.TryComp(uid, out var meta) &&
                   !Deleted(uid, meta) &&
                   (meta.Flags & MetaDataFlags.Detached) == 0;
        }

        public override HashSet<(DecalIndex Index, Decal Decal)> GetDecalsIntersecting(EntityUid gridUid, Box2 bounds)
        {
            var decalIds = base.GetDecalsIntersecting(gridUid, bounds);

            if (!TryGetTrackedDecalChunks(gridUid, out var tracked))
                return decalIds;

            foreach (var chunkUid in tracked)
            {
                if (!IsChunkEntityAvailable(chunkUid) ||
                    !_chunkEntityQuery.TryComp(chunkUid, out var chunkEnt) ||
                    chunkEnt.Root != gridUid ||
                    !DecalChunkQuery.TryComp(chunkUid, out var decalChunk))
                {
                    continue;
                }

                // Skip chunks already registered in ChunkContainer (handled by base.GetDecalsIntersecting).
                if (ChunkEntities.TryGetChunk(gridUid, chunkEnt.Chunk, out var registered) &&
                    registered.Value.Owner == chunkUid)
                {
                    continue;
                }

                var chunkOrigin = (Vector2) (chunkEnt.Chunk * ChunkEntitySystem.ChunkSize);
                var chunkBounds = new Box2(chunkOrigin, chunkOrigin + new Vector2(ChunkEntitySystem.ChunkSize));
                if (!chunkBounds.Intersects(bounds))
                    continue;

                foreach (var (id, decal) in decalChunk.Decals)
                {
                    if (!bounds.Contains(decal.Coordinates))
                        continue;

                    decalIds.Add((new DecalIndex(chunkEnt.Chunk, id), decal));
                }
            }

            return decalIds;
        }

        protected override void OnDecalPlacementRequest(RequestDecalPlacementEvent ev, EntitySessionEventArgs eventArgs)
        {
            var coordinates = GetCoordinates(ev.Coordinates);
            if (!coordinates.IsValid(EntityManager))
                return;

            TryAddDecal(ev.Decal, coordinates, out _);
        }

        public override bool TryAddDecal(Decal decal, EntityCoordinates coordinates, out DecalIndex decalId)
        {
            decalId = default;

            if (!ProtoMan.HasIndex<DecalPrototype>(decal.Id))
                return false;

            var gridUid = _transform.GetGrid(coordinates);
            if (gridUid == null || !_gridQuery.TryComp(gridUid.Value, out var grid))
                return false;

            var tileRef = _mapSystem.GetTileRef(gridUid.Value, grid, coordinates);
            if ((_turf.IsSpace(tileRef) || _turf.IsTileOpenFloorZ(tileRef.Tile))
                && !TileBorderDecals.IsGenerated(decal.Id))
                return false;

            var chunk = ChunkEntities.GetOrCreateChunk(gridUid.Value, ChunkEntitySystem.GetChunkIndices(decal.Coordinates));
            var decals = EnsureComp<DecalChunkComponent>(chunk.Owner);

            if (!TryAllocatePredictedDecalId(decals, out var predictedDecalId))
                return false;

            decals.Decals[predictedDecalId] = decal;
            DirtyField(chunk.Owner, decals, nameof(DecalChunkComponent.Decals));
            decalId = new DecalIndex(ChunkEntitySystem.GetChunkIndices(decal.Coordinates), predictedDecalId);
            return true;
        }

        protected override void OnDecalRemovalRequest(RequestDecalRemovalEvent ev, EntitySessionEventArgs eventArgs)
        {
            var coordinates = GetCoordinates(ev.Coordinates);
            if (!coordinates.IsValid(EntityManager))
                return;

            var gridUid = _transform.GetGrid(coordinates);
            if (gridUid == null)
                return;

            foreach (var (decalId, _) in GetDecalsInRange(gridUid.Value, ev.Coordinates.Position))
            {
                RemoveDecal(gridUid.Value, decalId);
            }
        }

        private bool TryAllocatePredictedDecalId(DecalChunkComponent decals, out ushort decalId)
        {
            // Iterate top-down to find next free index.
            for (var i = 0; i < DecalChunkComponent.PredictedDecalCount; i++)
            {
                var next = decals.NextPredictedDecal;
                decals.NextPredictedDecal = next == DecalChunkComponent.MinPredictedDecalId
                    ? ushort.MaxValue
                    : (ushort) (next - 1);

                if (decals.Decals.ContainsKey(next))
                    continue;

                decalId = next;
                return true;
            }

            decalId = default;
            return false;
        }

        public override bool RemoveDecal(EntityUid gridId, DecalIndex decal)
        {
            if (!ChunkEntities.TryGetChunk(gridId, decal.Chunk, out var chunkEnt) ||
                !DecalChunkQuery.TryComp(chunkEnt.Value.Owner, out var decals) ||
                !decals.Decals.Remove(decal.Id))
            {
                return false;
            }

            DirtyField(chunkEnt.Value.Owner, decals, nameof(DecalChunkComponent.Decals));
            return true;
        }

        public void ToggleOverlay()
        {
            if (_overlay == null)
                return;

            if (_overlayManager.HasOverlay<DecalOverlay>())
            {
                _overlayManager.RemoveOverlay(_overlay);
            }
            else
            {
                _overlayManager.AddOverlay(_overlay);
            }
        }

        public override void Shutdown()
        {
            base.Shutdown();

            _decalChunksByRoot.Clear();
            _trackedChunkRoot.Clear();
            _unresolvedDecalChunks.Clear();

            if (_overlay == null)
                return;

            _overlayManager.RemoveOverlay(_overlay);
        }
    }
}
