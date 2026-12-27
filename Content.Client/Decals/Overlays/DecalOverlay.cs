using System.Numerics;
using Content.Shared.Decals;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Client.Decals.Overlays
{
    public sealed class DecalOverlay : GridOverlay
    {
        private readonly SpriteSystem _sprites;
        private readonly IEntityManager _entManager;
        private readonly IPrototypeManager _prototypeManager;
        private readonly DecalSystem _decalSystem;
        private readonly ChunkEntitySystem _chunkEntities;
        private readonly EntityQuery<DecalChunkComponent> _decalQuery;
        private readonly EntityQuery<ChunkEntityComponent> _chunkEntityQuery;

        private readonly Dictionary<string, (Texture Texture, bool SnapCardinals)> _cachedTextures = new(64);

        private readonly List<(DecalIndex Index, Decal Decal)> _decals = new();

        public DecalOverlay(
            SpriteSystem sprites,
            IEntityManager entManager,
            IPrototypeManager prototypeManager,
            DecalSystem decalSystem)
        {
            _sprites = sprites;
            _entManager = entManager;
            _prototypeManager = prototypeManager;
            _decalSystem = decalSystem;
            _chunkEntities = _entManager.System<ChunkEntitySystem>();
            _decalQuery = _entManager.GetEntityQuery<DecalChunkComponent>();
            _chunkEntityQuery = _entManager.GetEntityQuery<ChunkEntityComponent>();
        }

        protected override void Draw(in OverlayDrawArgs args)
        {
            if (args.MapId == MapId.Nullspace)
                return;

            var owner = Grid.Owner;

            if (!_entManager.TryGetComponent(owner, out TransformComponent? xform))
            {
                return;
            }

            if (xform.MapID != args.MapId)
                return;

            // Shouldn't need to clear cached textures unless the prototypes get reloaded.
            var handle = args.WorldHandle;
            var xformSystem = _entManager.System<TransformSystem>();
            var eyeAngle = args.Viewport.Eye?.Rotation ?? Angle.Zero;

            var gridAABB = xformSystem.GetInvWorldMatrix(xform).TransformBox(args.WorldBounds.Enlarged(1f));
            _decals.Clear();

            foreach (var chunkEnt in _chunkEntities.GetChunksIntersecting(owner, gridAABB))
            {
                if (!_decalQuery.TryComp(chunkEnt.Owner, out var chunk))
                    continue;

                foreach (var (id, decal) in chunk.Decals)
                {
                    if (!gridAABB.Contains(decal.Coordinates))
                        continue;

                    _decals.Add((new DecalIndex(chunkEnt.Comp.Chunk, id), decal));
                }
            }

            // Fallback for nullspace decal chunk entities that arrived in the same game state before
            // their root grid got MapGridComponent (so ChunkEntitySystem.AddChunk skipped registering them).
            if (_decalSystem.TryGetTrackedDecalChunks(owner, out var trackedChunks))
            {
                foreach (var chunkUid in trackedChunks)
                {
                    if (!_decalSystem.IsChunkEntityAvailable(chunkUid) ||
                        !_chunkEntityQuery.TryComp(chunkUid, out var chunkEnt) ||
                        chunkEnt.Root != owner ||
                        !_decalQuery.TryComp(chunkUid, out var chunk))
                    {
                        continue;
                    }

                    if (_chunkEntities.TryGetChunk(owner, chunkEnt.Chunk, out var registered) &&
                        registered.Value.Owner == chunkUid)
                    {
                        continue;
                    }

                    var chunkOrigin = (Vector2) (chunkEnt.Chunk * ChunkEntitySystem.ChunkSize);
                    var chunkBounds = new Box2(chunkOrigin, chunkOrigin + new Vector2(ChunkEntitySystem.ChunkSize));
                    if (!chunkBounds.Intersects(gridAABB))
                        continue;

                    foreach (var (id, decal) in chunk.Decals)
                    {
                        if (!gridAABB.Contains(decal.Coordinates))
                            continue;

                        _decals.Add((new DecalIndex(chunkEnt.Chunk, id), decal));
                    }
                }
            }

            if (_decals.Count == 0)
                return;

            _decals.Sort((x, y) =>
            {
                var zComp = x.Decal.ZIndex.CompareTo(y.Decal.ZIndex);

                if (zComp != 0)
                    return zComp;

                return CompareDecalIndex(x.Index, y.Index);
            });

            var (_, worldRot, worldMatrix) = xformSystem.GetWorldPositionRotationMatrix(xform);
            handle.SetTransform(worldMatrix);

            foreach (var (_, decal) in _decals)
            {
                if (!_cachedTextures.TryGetValue(decal.Id, out var cache))
                {
                    // Nothing to cache someone messed up
                    if (!_prototypeManager.TryIndex<DecalPrototype>(decal.Id, out var decalProto))
                    {
                        continue;
                    }

                    cache = (_sprites.Frame0(decalProto.Sprite), decalProto.SnapCardinals);
                    _cachedTextures[decal.Id] = cache;
                }

                var cardinal = Angle.Zero;

                if (cache.SnapCardinals)
                {
                    var worldAngle = eyeAngle + worldRot;
                    cardinal = worldAngle.GetCardinalDir().ToAngle();
                }

                var angle = decal.Angle - cardinal;

                if (angle.Equals(Angle.Zero))
                    handle.DrawTexture(cache.Texture, decal.Coordinates, decal.Color);
                else
                    handle.DrawTexture(cache.Texture, decal.Coordinates, angle, decal.Color);
            }

            handle.SetTransform(Matrix3x2.Identity);
            RequiresFlush = true;
        }

        private static int CompareDecalIndex(DecalIndex x, DecalIndex y)
        {
            var xCompare = x.Chunk.X.CompareTo(y.Chunk.X);

            if (xCompare != 0)
                return xCompare;

            var chunkYCompare = x.Chunk.Y.CompareTo(y.Chunk.Y);

            if (chunkYCompare != 0)
                return chunkYCompare;

            return x.Id.CompareTo(y.Id);
        }
    }
}
