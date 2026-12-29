using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Client.Light;
using Content.Client._Oxyd.ZLevels.LookUp;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Client.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Threading;

namespace Content.Client.Viewport;

public sealed partial class ScalingViewport
{
    private const string ZStairPortalShaderId = "ZStairPortalComposite";
    private const int ZStairPortalSlices = 128;
    private const int ZStairPortalMaxSlices = 256;
    private const int ZStairPortalExtraSlicesPerMergedStair = 48;
    private const int ZStairParallelMinRays = 64;
    private const int ZStairParallelMinBatchSize = 24;
    private const int ZStairParallelMaxBatchSize = 48;
    private const float ZStairPortalWorldBoxMargin = 1.0f;
    private const float ZStairRayOriginHalfTileMargin = 0.495f;
    private const float ZStairHighlightNearRampDist = 0.28f;
    private const float ZStairHighlightOuterShadowZero = -0.075f;
    private const float ZStairHighlightOuterShadowPeak = -0.020f;
    private const float ZStairHighlightCoreInward = 0.015f;
    private const float ZStairHighlightInnerGlowZero = 0.115f;
    private const float ZStairHighlightMaxMiterScale = 1.5f;
    private const float ZStairHighlightMinPointDistSq = 1e-4f;

    private static readonly Vector3 UpwardPortalColorScale = new(1.03f, 1.05f, 1.08f);
    private static readonly Color UpwardPortalRimCoreColor =
        Color.FromSrgb(new Color(0.84f, 0.93f, 1.00f, 1f)).WithAlpha(0.52f);
    private static readonly Color UpwardPortalRimOuterColor =
        Color.FromSrgb(new Color(0.06f, 0.10f, 0.16f, 1f)).WithAlpha(0.36f);
    private static readonly Color DownwardPortalRimCoreColor =
        Color.FromSrgb(new Color(0.72f, 0.80f, 0.90f, 1f)).WithAlpha(0.42f);
    private static readonly Color DownwardPortalRimOuterColor =
        Color.FromSrgb(new Color(0.04f, 0.06f, 0.10f, 1f)).WithAlpha(0.38f);

    private ShaderInstance? _zUpwardPortalShader;
    private ShaderInstance? _zDownwardPortalShader;
    private SharedZStairSystem? _zStairSys;
    private readonly List<StairPortalDraw> _visibleUpwardPortals = new();
    private readonly List<StairPortalDraw> _visibleDownwardPortals = new();
    private readonly List<Entity<ZStairComponent>> _stairUpCandidates = new();
    private readonly List<Entity<ZStairComponent>> _stairDownCandidates = new();
    private readonly List<StairPortalFrustum> _compoundStairFrustums = new();
    private readonly List<StairPortalRayJobDesc> _stairPortalJobDescs = new(8);
    private readonly StairPortalRayMarchJob _stairPortalRayJob = new();
    private StairPortalRaySample[] _zStairRaySamples = Array.Empty<StairPortalRaySample>();
    private readonly List<StairHighlightPoint> _zStairHighlightPolyline = new(160);
    private DrawVertexUV2DColor[] _zStairPortalVertices = Array.Empty<DrawVertexUV2DColor>();
    private DrawVertexUV2DColor[] _zStairHighlightVertices = Array.Empty<DrawVertexUV2DColor>();
    private DrawVertexUV2DColor[] _zStairDownPortalVertices = Array.Empty<DrawVertexUV2DColor>();
    private DrawVertexUV2DColor[] _zStairDownHighlightVertices = Array.Empty<DrawVertexUV2DColor>();
    private int _zStairUpVertCount;
    private int _zStairUpHighlightVertCount;
    private int _zStairUpVertGeomVersion;
    private Matrix3x2 _zStairUpVertMatrix;
    private int _zStairDownVertCount;
    private int _zStairDownHighlightVertCount;
    private int _zStairDownVertGeomVersion;
    private Matrix3x2 _zStairDownVertMatrix;
    private int _stairGeometryVersion;
    private EntityUid _cachedUpperStairMapUid;
    private MapId _cachedUpperStairMapId;
    private EntityUid _cachedLowerStairMapUid;
    private MapId _cachedLowerStairMapId;
    private EntityUid _stairCacheMapUid;
    private Vector2 _stairCacheEyePos;
    private Angle _stairCacheEyeRot;
    private Box2 _stairCacheWorldBounds;
    private bool _stairCacheDrawFov;
    private int _stairCacheStairCount;
    private int _stairCacheRevisionHash;
    private readonly List<EntityUid> _stairCacheWatchedGrids = new(4);

    internal readonly record struct StairPortalRaySample(
        Vector2 NearWorld,
        Vector2 FarWorld,
        float RayLength,
        float NearDistToSide,
        float FarDistToSide,
        float OpenAirEnd);

    internal readonly record struct StairPortalRayJobDesc(
        int SampleOffset,
        int SampleCount,
        int Slices,
        float InvSlices,
        Vector2 OriginWorld,
        Vector2 RightWorld,
        Vector2 ForwardWorld,
        float EffectiveHalfWidth,
        float LeftAngle,
        float RightAngle,
        float MaxRange,
        float VisibilityAlpha,
        Vector2 NearLeftWorld,
        Vector2 NearRightWorld,
        Vector2 LeftInwardNormal,
        Vector2 RightInwardNormal,
        ZOpeningCacheComponent? TargetCache,
        Matrix3x2 TargetInvMatrix,
        float TileSize,
        bool IsUpward);

    internal sealed class StairPortalRayMarchJob : IParallelBulkRobustJob
    {
        public int MinimumBatchParallel => 1;
        public int BatchSize { get; set; } = ZStairParallelMinBatchSize;

        public List<StairPortalRayJobDesc> Portals = default!;
        public int PortalCount;
        public StairPortalRaySample[] Samples = Array.Empty<StairPortalRaySample>();

        public void ExecuteRange(int startIndex, int endIndex)
        {
            if (startIndex >= endIndex || PortalCount <= 0)
                return;

            var portalIdx = 0;
            while (portalIdx < PortalCount &&
                   startIndex >= Portals[portalIdx].SampleOffset + Portals[portalIdx].SampleCount)
            {
                portalIdx++;
            }

            var chunkCache = StairOccluderChunkCache.Create();
            ZOpeningCacheComponent? cachedTargetCache = null;

            var idx = startIndex;
            while (idx < endIndex && portalIdx < PortalCount)
            {
                var portal = Portals[portalIdx];
                var portalEnd = portal.SampleOffset + portal.SampleCount;
                var segEnd = Math.Min(endIndex, portalEnd);

                var targetCache = portal.TargetCache;
                if (!ReferenceEquals(targetCache, cachedTargetCache))
                {
                    chunkCache = StairOccluderChunkCache.Create();
                    cachedTargetCache = targetCache;
                }

                var invSlices = portal.InvSlices;
                var slices = portal.Slices;
                var leftAngle = portal.LeftAngle;
                var rightAngle = portal.RightAngle;
                var originWorld = portal.OriginWorld;
                var rightWorld = portal.RightWorld;
                var forwardWorld = portal.ForwardWorld;
                var effectiveHalfWidth = portal.EffectiveHalfWidth;
                var maxRange = portal.MaxRange;
                var nearLeftWorld = portal.NearLeftWorld;
                var nearRightWorld = portal.NearRightWorld;
                var leftInwardNormal = portal.LeftInwardNormal;
                var rightInwardNormal = portal.RightInwardNormal;
                var targetInvMatrix = portal.TargetInvMatrix;
                var tileSize = portal.TileSize;
                var samples = Samples;

                for (var globalIdx = idx; globalIdx < segEnd; globalIdx++)
                {
                    var localIdx = globalIdx - portal.SampleOffset;
                    var u = localIdx * invSlices;
                    var sideParam = 2f * u - 1f;
                    var angle = MathHelper.Lerp(leftAngle, rightAngle, u);
                    var cosA = MathF.Cos(angle);
                    var sinA = MathF.Sin(angle);

                    var nearWorld = originWorld + rightWorld * (sideParam * effectiveHalfWidth);
                    var rayDirWorld = forwardWorld * cosA + rightWorld * sinA;

                    var rayDist = maxRange;
                    var hitWall = false;
                    if (targetCache != null)
                    {
                        var originLocal = Vector2.Transform(nearWorld, targetInvMatrix);
                        var dirLocal = Vector2.TransformNormal(rayDirWorld, targetInvMatrix);
                        var dirLen = dirLocal.Length();
                        if (dirLen > 1e-6f)
                        {
                            dirLocal /= dirLen;
                            rayDist = SharedZStairSystem.RayCastTargetDeckWallLocal(
                                targetCache,
                                tileSize,
                                originLocal,
                                dirLocal,
                                maxRange,
                                ref chunkCache,
                                out hitWall);
                        }
                    }

                    var farWorld = nearWorld + rayDirWorld * rayDist;

                    float nearDistToSide;
                    float farDistToSide;
                    if (localIdx == 0 || localIdx == slices)
                    {
                        nearDistToSide = 0f;
                        farDistToSide = 0f;
                    }
                    else
                    {
                        nearDistToSide = MathF.Max(0f, MathF.Min(
                            Vector2.Dot(nearWorld - nearLeftWorld, leftInwardNormal),
                            Vector2.Dot(nearWorld - nearRightWorld, rightInwardNormal)));
                        farDistToSide = MathF.Max(0f, MathF.Min(
                            Vector2.Dot(farWorld - nearLeftWorld, leftInwardNormal),
                            Vector2.Dot(farWorld - nearRightWorld, rightInwardNormal)));
                    }

                    samples[globalIdx] = new StairPortalRaySample(
                        nearWorld,
                        farWorld,
                        rayDist,
                        nearDistToSide,
                        farDistToSide,
                        hitWall ? 0f : 1f);
                }

                idx = segEnd;
                portalIdx++;
            }
        }
    }

    private readonly record struct StairHighlightPoint(
        Vector2 WorldPos,
        float Strength);

    private readonly record struct StairPortalDraw(
        int SampleOffset,
        int SampleCount,
        float VisibilityAlpha,
        Box2 WorldBounds);

    partial void DisposeZStairResources()
    {
        _zUpwardPortalShader?.Dispose();
        _zUpwardPortalShader = null;

        _zDownwardPortalShader?.Dispose();
        _zDownwardPortalShader = null;

        _zStairSys = null;
        _visibleUpwardPortals.Clear();
        _visibleDownwardPortals.Clear();
        _stairUpCandidates.Clear();
        _stairDownCandidates.Clear();
        _compoundStairFrustums.Clear();
        _stairPortalJobDescs.Clear();
        _stairPortalRayJob.PortalCount = 0;
        _stairPortalRayJob.Samples = Array.Empty<StairPortalRaySample>();
        _zStairHighlightPolyline.Clear();
        _stairCacheMapUid = EntityUid.Invalid;
        _stairCacheWatchedGrids.Clear();
        _zStairUpVertGeomVersion = -1;
        _zStairDownVertGeomVersion = -1;
    }

    private int ComputeStairCacheRevisionHash(ZOpeningCacheSystem openingCache, SharedTransformSystem xformSys)
    {
        var hash = new HashCode();
        for (var i = 0; i < _stairCacheWatchedGrids.Count; i++)
        {
            var g = _stairCacheWatchedGrids[i];
            hash.Add(g);
            if (!g.IsValid() || !_entityManager.TryGetComponent<MapGridComponent>(g, out var grid))
                continue;

            var cache = openingCache.EnsureCache(g, grid);
            hash.Add(cache.Revision);
            var (pos, rot) = xformSys.GetWorldPositionRotation(g);
            hash.Add((int) MathF.Round(pos.X * 100f));
            hash.Add((int) MathF.Round(pos.Y * 100f));
            hash.Add((int) MathF.Round((float) rot.Theta * 1000f));
        }

        return hash.ToHashCode();
    }

    private void TrackStairCacheGrid(EntityUid gridUid)
    {
        if (!gridUid.IsValid())
            return;

        for (var i = 0; i < _stairCacheWatchedGrids.Count; i++)
        {
            if (_stairCacheWatchedGrids[i] == gridUid)
                return;
        }

        _stairCacheWatchedGrids.Add(gridUid);
    }

    partial void ClearVisibleStairPortals()
    {
        _visibleUpwardPortals.Clear();
        _visibleDownwardPortals.Clear();
        _stairCacheMapUid = EntityUid.Invalid;
    }

    /// <summary>
    /// Collects all visible upward (<c>!IsUpper</c> -> Deck <c>+1</c>) and downward (<c>IsUpper</c> -> Deck <c>-1</c>)
    /// viewer-oriented perspective cone stair portals on the current deck in a single entity query pass,
    /// raycasting each cone against target-deck walls/occluders so walls clip vision accurately.
    /// Reuses cached clipped ray samples across frames while camera pose, stair count, and watched grid caches are unchanged.
    /// </summary>
    partial void CollectVisibleStairPortals(EntityUid currentMapUid, Box2 worldBounds)
    {
        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
        {
            _visibleUpwardPortals.Clear();
            _visibleDownwardPortals.Clear();
            _stairCacheMapUid = EntityUid.Invalid;
            return;
        }

        var stairCount = _entityManager.Count<ZStairComponent>();
        if (stairCount == 0)
        {
            _visibleUpwardPortals.Clear();
            _visibleDownwardPortals.Clear();
            _stairCacheMapUid = EntityUid.Invalid;
            return;
        }

        var openingCache = _zOpeningCacheSys ??= _entityManager.System<ZOpeningCacheSystem>();
        var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();
        var eyeWorldPos = _eye.Position.Position;
        var eyeRot = _eye.Rotation;
        var checkOcclusion = _eye.DrawFov;

        if (_stairCacheMapUid == currentMapUid &&
            _stairCacheStairCount == stairCount &&
            _stairCacheDrawFov == checkOcclusion &&
            _stairCacheWorldBounds == worldBounds &&
            Vector2.DistanceSquared(eyeWorldPos, _stairCacheEyePos) < 1e-6f &&
            MathF.Abs((float) (eyeRot - _stairCacheEyeRot)) < 1e-4f &&
            ComputeStairCacheRevisionHash(openingCache, xformSys) == _stairCacheRevisionHash)
        {
            return;
        }

        _visibleUpwardPortals.Clear();
        _visibleDownwardPortals.Clear();
        _stairPortalJobDescs.Clear();
        _stairCacheWatchedGrids.Clear();
        _cachedUpperStairMapUid = EntityUid.Invalid;
        _cachedUpperStairMapId = MapId.Nullspace;
        _cachedLowerStairMapUid = EntityUid.Invalid;
        _cachedLowerStairMapId = MapId.Nullspace;

        var zLevels = _zLevelsSys ??= _entityManager.System<SharedZLevelsSystem>();
        MapComponent? upperMapComp = null;
        MapComponent? lowerMapComp = null;
        var hasUpperMap = zLevels.TryGetMapOffset(currentMapUid, 1, out var upperMapUid) &&
                          _entityManager.TryGetComponent(upperMapUid, out upperMapComp);
        var hasLowerMap = zLevels.TryGetMapOffset(currentMapUid, -1, out var lowerMapUid) &&
                          _entityManager.TryGetComponent(lowerMapUid, out lowerMapComp);
        if (!hasUpperMap && !hasLowerMap)
        {
            _stairCacheMapUid = currentMapUid;
            _stairCacheEyePos = eyeWorldPos;
            _stairCacheEyeRot = eyeRot;
            _stairCacheWorldBounds = worldBounds;
            _stairCacheDrawFov = checkOcclusion;
            _stairCacheStairCount = stairCount;
            _stairCacheRevisionHash = 0;
            return;
        }

        if (hasUpperMap)
        {
            _cachedUpperStairMapUid = upperMapUid;
            _cachedUpperStairMapId = upperMapComp!.MapId;
        }

        if (hasLowerMap)
        {
            _cachedLowerStairMapUid = lowerMapUid;
            _cachedLowerStairMapId = lowerMapComp!.MapId;
        }

        var stairSys = _zStairSys ??= _entityManager.System<SharedZStairSystem>();
        var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();

        var currentMapId = _eye.Position.MapId;

        EntityUid eyeGridUid = default;
        MapGridComponent? eyeGrid = null;
        ZOpeningCacheComponent? eyeCache = null;
        Vector2i eyeTile = default;
        var hasEyeGrid = checkOcclusion && mapSys.TryFindGridAt(currentMapId, eyeWorldPos, out eyeGridUid, out eyeGrid);
        if (hasEyeGrid)
        {
            eyeTile = mapSys.WorldToTile(eyeGridUid, eyeGrid!, eyeWorldPos);
            eyeCache = openingCache.EnsureCache(eyeGridUid, eyeGrid!);
            TrackStairCacheGrid(eyeGridUid);
        }

        var eyeChunkCache = StairOccluderChunkCache.Create();
        _stairUpCandidates.Clear();
        _stairDownCandidates.Clear();

        var query = _entityManager.EntityQueryEnumerator<ZStairComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var stair, out var xform))
        {
            if (!xform.Anchored || xform.MapID != currentMapId)
                continue;

            if (stair.IsUpper)
            {
                if (!hasLowerMap)
                    continue;
            }
            else if (!hasUpperMap)
            {
                continue;
            }

            var pos = xformSys.GetWorldPosition(xform);
            if (!worldBounds.Enlarged(stair.PortalPeekDepth + 1.5f).Contains(pos))
                continue;

            // Skip stairs hidden behind Deck 0 opaque walls (occluders) when FOV is active
            if (hasEyeGrid && eyeCache != null && xform.GridUid == eyeGridUid)
            {
                var stairTile = mapSys.LocalToTile(eyeGridUid, eyeGrid!, xform.Coordinates);
                if (!IsTileVisibleOnDeck(eyeCache, ref eyeChunkCache, eyeTile, stairTile))
                    continue;
            }

            if (stair.IsUpper)
                _stairDownCandidates.Add((uid, stair));
            else
                _stairUpCandidates.Add((uid, stair));
        }

        // Compound adjacent co-planar same-facing staircases into single extended vision polygons
        // so side-by-side stairs merge cleanly without overlapping renders or crossing highlights.
        // Stage all upward + downward portals into one flat parallel ray-march batch so every frame
        // during movement pays at most a single worker dispatch across all visible staircases.
        var totalSamples = 0;

        if (_stairUpCandidates.Count > 0)
        {
            stairSys.BuildCompoundStairFrustums(_stairUpCandidates, eyeWorldPos, _compoundStairFrustums);
            for (var i = 0; i < _compoundStairFrustums.Count; i++)
            {
                var frustum = _compoundStairFrustums[i];
                if (frustum.TargetMapId != _cachedUpperStairMapId)
                    continue;

                TrackStairCacheGrid(frustum.TargetGridUid);
                StageStairPortalJobDesc(frustum, openingCache, xformSys, isUpward: true, ref totalSamples);
            }
        }

        if (_stairDownCandidates.Count > 0)
        {
            stairSys.BuildCompoundStairFrustums(_stairDownCandidates, eyeWorldPos, _compoundStairFrustums);
            for (var i = 0; i < _compoundStairFrustums.Count; i++)
            {
                var frustum = _compoundStairFrustums[i];
                if (frustum.TargetMapId != _cachedLowerStairMapId)
                    continue;

                TrackStairCacheGrid(frustum.TargetGridUid);
                StageStairPortalJobDesc(frustum, openingCache, xformSys, isUpward: false, ref totalSamples);
            }
        }

        if (totalSamples > 0)
        {
            if (_zStairRaySamples.Length < totalSamples)
                _zStairRaySamples = new StairPortalRaySample[Math.Max(totalSamples, Math.Max(512, _zStairRaySamples.Length * 2))];

            _stairPortalRayJob.Portals = _stairPortalJobDescs;
            _stairPortalRayJob.PortalCount = _stairPortalJobDescs.Count;
            _stairPortalRayJob.Samples = _zStairRaySamples;

            var workerCount = _parallel.ParallelProcessCount;
            if (workerCount > 1 && totalSamples >= ZStairParallelMinRays)
            {
                _stairPortalRayJob.BatchSize = ComputeStairRayBatchSize(totalSamples, workerCount);
                _parallel.ProcessNow(_stairPortalRayJob, totalSamples);
            }
            else
            {
                _stairPortalRayJob.ExecuteRange(0, totalSamples);
            }

            for (var i = 0; i < _stairPortalJobDescs.Count; i++)
            {
                var desc = _stairPortalJobDescs[i];
                if (desc.SampleCount < 2)
                    continue;

                var minX = float.PositiveInfinity;
                var minY = float.PositiveInfinity;
                var maxX = float.NegativeInfinity;
                var maxY = float.NegativeInfinity;

                var end = desc.SampleOffset + desc.SampleCount;
                for (var s = desc.SampleOffset; s < end; s++)
                {
                    var sample = _zStairRaySamples[s];
                    AccumulatePoint(sample.NearWorld, ref minX, ref minY, ref maxX, ref maxY);
                    AccumulatePoint(sample.FarWorld, ref minX, ref minY, ref maxX, ref maxY);
                }

                var portalDraw = new StairPortalDraw(
                    desc.SampleOffset,
                    desc.SampleCount,
                    desc.VisibilityAlpha,
                    new Box2(minX, minY, maxX, maxY));

                if (desc.IsUpward)
                    _visibleUpwardPortals.Add(portalDraw);
                else
                    _visibleDownwardPortals.Add(portalDraw);
            }

            _stairPortalJobDescs.Clear();
            _stairPortalRayJob.PortalCount = 0;
        }

        _stairCacheMapUid = currentMapUid;
        _stairCacheEyePos = eyeWorldPos;
        _stairCacheEyeRot = eyeRot;
        _stairCacheWorldBounds = worldBounds;
        _stairCacheDrawFov = checkOcclusion;
        _stairCacheStairCount = stairCount;
        _stairCacheRevisionHash = ComputeStairCacheRevisionHash(openingCache, xformSys);
        _stairGeometryVersion++;
    }

    internal static int ComputeStairRayBatchSize(int totalSamples, int parallelProcessCount)
    {
        var workers = Math.Max(1, parallelProcessCount);
        var targetBatch = (totalSamples + workers - 1) / workers;
        return Math.Clamp(targetBatch, ZStairParallelMinBatchSize, ZStairParallelMaxBatchSize);
    }

    private void StageStairPortalJobDesc(
        in StairPortalFrustum frustum,
        ZOpeningCacheSystem openingCache,
        SharedTransformSystem xformSys,
        bool isUpward,
        ref int totalSamples)
    {
        var sampleOffset = totalSamples;
        var slices = Math.Clamp(
            ZStairPortalSlices + Math.Max(0, frustum.StairCount - 1) * ZStairPortalExtraSlicesPerMergedStair,
            ZStairPortalSlices,
            ZStairPortalMaxSlices);
        var sampleCount = slices + 1;

        MapGridComponent? targetGrid = null;
        var hasTargetGrid = frustum.TargetGridUid.IsValid() &&
                            _entityManager.TryGetComponent(frustum.TargetGridUid, out targetGrid) &&
                            targetGrid.TileSize > 0f;
        var targetCache = hasTargetGrid ? openingCache.EnsureCache(frustum.TargetGridUid, targetGrid!) : null;
        var targetInvMatrix = hasTargetGrid ? xformSys.GetInvWorldMatrix(frustum.TargetGridUid) : Matrix3x2.Identity;
        var tileSize = hasTargetGrid ? targetGrid!.TileSize : 1f;
        var maxAllowedHalfWidth = (Math.Max(0, frustum.StairCount - 1) * 0.5f + ZStairRayOriginHalfTileMargin) * tileSize;
        var effectiveHalfWidth = hasTargetGrid
            ? MathF.Min(frustum.HalfWidth, maxAllowedHalfWidth)
            : frustum.HalfWidth;

        // Exact inward unit normals of the left and right cone edges in world space so the shader
        // applies uniform world-space side feathering regardless of distance from the staircase.
        var nearLeftWorld = frustum.OriginWorld - frustum.RightWorld * effectiveHalfWidth;
        var nearRightWorld = frustum.OriginWorld + frustum.RightWorld * effectiveHalfWidth;
        var leftEdgeDir = frustum.ForwardWorld * MathF.Cos(frustum.LeftAngle) +
                          frustum.RightWorld * MathF.Sin(frustum.LeftAngle);
        var rightEdgeDir = frustum.ForwardWorld * MathF.Cos(frustum.RightAngle) +
                           frustum.RightWorld * MathF.Sin(frustum.RightAngle);
        var leftInwardNormal = new Vector2(leftEdgeDir.Y, -leftEdgeDir.X);
        var rightInwardNormal = new Vector2(-rightEdgeDir.Y, rightEdgeDir.X);

        _stairPortalJobDescs.Add(new StairPortalRayJobDesc(
            sampleOffset,
            sampleCount,
            slices,
            1f / slices,
            frustum.OriginWorld,
            frustum.RightWorld,
            frustum.ForwardWorld,
            effectiveHalfWidth,
            frustum.LeftAngle,
            frustum.RightAngle,
            frustum.MaxRange,
            frustum.VisibilityAlpha,
            nearLeftWorld,
            nearRightWorld,
            leftInwardNormal,
            rightInwardNormal,
            targetCache,
            targetInvMatrix,
            tileSize,
            isUpward));

        totalSamples += sampleCount;
    }

    partial void ExtendWorldBoxWithDownwardStairPortals(ref Box2 worldBox)
    {
        if (_visibleDownwardPortals.Count == 0)
            return;

        if (TryComputeStairPortalsWorldBox(_visibleDownwardPortals, out var portalBox))
            worldBox = worldBox.Union(portalBox);
    }

    /// <summary>
    /// Renders visually continuous bidirectional dynamic-cone stair portal insets on Deck 0:
    /// downward portals (<c>IsUpper</c> -> Deck <c>-1</c>, reusing <see cref="_zAuxViewport"/> when Deck <c>-1</c>
    /// was already rendered in the lower-deck stack for 0 extra render passes) and upward portals
    /// (<c>!IsUpper</c> -> Deck <c>+1</c>, rendered into a tight-cropped 1x-scale <see cref="_zStairAuxViewport"/>).
    /// </summary>
    partial void RenderStairPortals(
        IRenderHandle handle,
        EntityUid currentMapUid,
        bool hasReusableDeckNeg1,
        ZCropRegion reusableDeckNeg1Crop)
    {
        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
            return;

        var lookUpSys = _zLookUpSys ??= _entityManager.System<ClientZLookUpSystem>();
        if (lookUpSys.IsViewportLookingUp(_eye.Position.MapId))
            return;

        if (_entityManager.Count<ZStairComponent>() == 0)
            return;

        if (_visibleDownwardPortals.Count == 0 && _visibleUpwardPortals.Count == 0)
            return;

        var zLevels = _zLevelsSys ??= _entityManager.System<SharedZLevelsSystem>();
        var downscale = ComputeAuxDownscaleFactor();
        var currentLightingActive = IsDeckLightingActive(currentMapUid, _eye);
        var currentLightSize = _viewport.LightRenderTarget.Size;
        var canTransmitFromCurrent = currentLightingActive && currentLightSize.X > 0 && currentLightSize.Y > 0;
        var currentWorldToLocal = Matrix3x2.Identity;
        Texture? currentSubtractTex = null;
        Texture? currentAmbientTex = null;
        var currentAmbOffset = Vector2.Zero;
        var currentAmbScale = Vector2.One;
        if (canTransmitFromCurrent)
        {
            var lightScale = currentLightSize / (Vector2) _viewport.Size;
            currentWorldToLocal = _viewport.LightRenderTarget.GetWorldToLocalMatrix(
                _eye,
                _viewport.RenderScale * lightScale);
            if (_overlayManager.TryGetOverlay<ZLightTransmissionOverlay>(out var zLightOverlay))
            {
                zLightOverlay.TryGetTransmittedTexture(
                    _viewport,
                    _eye.Position.MapId,
                    requireUpwardOnly: true,
                    out currentSubtractTex);
            }

            if (_overlayManager.TryGetOverlay<BeforeLightTargetOverlay>(out var beforeLightOverlay))
            {
                beforeLightOverlay.TryGetAmbientTexture(
                    _viewport,
                    _eye.Position.MapId,
                    currentLightSize,
                    out currentAmbientTex,
                    out currentAmbOffset,
                    out currentAmbScale);
            }
        }

        // 1) Downward stair portals (standing on upper deck looking DOWN into Deck -1)
        if (_visibleDownwardPortals.Count > 0 && _cachedLowerStairMapUid.IsValid())
        {
            var darkenScale = ComputeLinearDarkenScale(_zDarkenAlpha, 1);
            var downwardColorScale = new Vector3(darkenScale, darkenScale, darkenScale);

            if (hasReusableDeckNeg1 && _zAuxViewport != null)
            {
                // Deck -1 was just rendered into _zAuxViewport covering reusableDeckNeg1Crop (including these portals)!
                CompositeStairPortalBatch(
                    handle,
                    _visibleDownwardPortals,
                    _zAuxViewport.RenderTarget.Texture,
                    reusableDeckNeg1Crop,
                    ref _zDownwardPortalShader,
                    downwardColorScale,
                    DownwardPortalRimCoreColor,
                    DownwardPortalRimOuterColor,
                    isUpward: false);
            }
            else if (TryComputeStairPortalsWorldBox(_visibleDownwardPortals, out var downWorldBox))
            {
                if (TryReuseCachedStairAux(ZStairAuxCacheKind.DownwardStair, _cachedLowerStairMapId, downWorldBox, out var downCrop))
                {
                    CompositeStairPortalBatch(
                        handle,
                        _visibleDownwardPortals,
                        _zStairAuxViewport!.RenderTarget.Texture,
                        downCrop,
                        ref _zDownwardPortalShader,
                        downwardColorScale,
                        DownwardPortalRimCoreColor,
                        DownwardPortalRimOuterColor,
                        isUpward: false);
                }
                else if (TryComputeZCropRegion(downWorldBox, downscale, _zStairAuxViewport?.Size ?? Vector2i.Zero, ref _zStairShrinkStartTime, out downCrop))
                {
                    var stairAux = EnsureZAuxViewport(ref _zStairAuxViewport, downCrop.AuxSize, downCrop.AuxRenderScale, "zlevels-stair-aux");
                    var lowerDepth = zLevels.GetDepth(_cachedLowerStairMapUid);
                    _zAuxEye.CopyAlignedCroppedFrom(
                        _eye,
                        _cachedLowerStairMapId,
                        lowerDepth,
                        downCrop.CropCenterWorld,
                        isPrimary: false,
                        drawParallax: false);
                    stairAux.ClearColor = new Color(0f, 0f, 0f, 0f);
                    stairAux.Eye = _zAuxEye;

                    ZLevelRenderContext.ActiveLightSource = canTransmitFromCurrent
                        ? new ZLightTransmissionSource(
                            currentMapUid,
                            _eye.Position.MapId,
                            _viewport.LightRenderTarget.Texture,
                            currentSubtractTex,
                            currentAmbientTex,
                            currentAmbOffset,
                            currentAmbScale,
                            currentWorldToLocal,
                            currentLightSize,
                            DepthSteps: 1,
                            IsDownwardFromAbove: true)
                        : null;
                    try
                    {
                        stairAux.Render();
                    }
                    finally
                    {
                        ZLevelRenderContext.ActiveLightSource = null;
                    }

                    StoreStairAuxCache(ZStairAuxCacheKind.DownwardStair, _cachedLowerStairMapId, downCrop);

                    CompositeStairPortalBatch(
                        handle,
                        _visibleDownwardPortals,
                        stairAux.RenderTarget.Texture,
                        downCrop,
                        ref _zDownwardPortalShader,
                        downwardColorScale,
                        DownwardPortalRimCoreColor,
                        DownwardPortalRimOuterColor,
                        isUpward: false);
                }
            }
        }

        // 2) Upward stair portals (standing on lower deck looking UP into Deck +1)
        if (_visibleUpwardPortals.Count > 0 && _cachedUpperStairMapUid.IsValid() &&
            TryComputeStairPortalsWorldBox(_visibleUpwardPortals, out var upWorldBox))
        {
            if (TryReuseCachedStairAux(ZStairAuxCacheKind.UpwardStair, _cachedUpperStairMapId, upWorldBox, out var upCrop))
            {
                CompositeStairPortalBatch(
                    handle,
                    _visibleUpwardPortals,
                    _zStairAuxViewport!.RenderTarget.Texture,
                    upCrop,
                    ref _zUpwardPortalShader,
                    UpwardPortalColorScale,
                    UpwardPortalRimCoreColor,
                    UpwardPortalRimOuterColor,
                    isUpward: true);
            }
            else if (TryComputeZCropRegion(upWorldBox, downscale, _zStairAuxViewport?.Size ?? Vector2i.Zero, ref _zStairShrinkStartTime, out upCrop))
            {
                var stairAux = EnsureZAuxViewport(ref _zStairAuxViewport, upCrop.AuxSize, upCrop.AuxRenderScale, "zlevels-stair-aux");
                var upperDepth = zLevels.GetDepth(_cachedUpperStairMapUid);
                _zAuxEye.CopyAlignedCroppedFrom(
                    _eye,
                    _cachedUpperStairMapId,
                    upperDepth,
                    upCrop.CropCenterWorld,
                    isPrimary: false,
                    drawParallax: false);
                stairAux.ClearColor = new Color(0f, 0f, 0f, 0f);
                stairAux.Eye = _zAuxEye;

                // Transmit light from Deck 0 upward through Deck +1's stairwell opening into the upward portal render.
                ZLevelRenderContext.ActiveLightSource = canTransmitFromCurrent
                    ? new ZLightTransmissionSource(
                        currentMapUid,
                        _eye.Position.MapId,
                        _viewport.LightRenderTarget.Texture,
                        null,
                        currentAmbientTex,
                        currentAmbOffset,
                        currentAmbScale,
                        currentWorldToLocal,
                        currentLightSize,
                        DepthSteps: 1,
                        IsDownwardFromAbove: false)
                    : null;
                try
                {
                    stairAux.Render();
                }
                finally
                {
                    ZLevelRenderContext.ActiveLightSource = null;
                }

                StoreStairAuxCache(ZStairAuxCacheKind.UpwardStair, _cachedUpperStairMapId, upCrop);

                CompositeStairPortalBatch(
                    handle,
                    _visibleUpwardPortals,
                    stairAux.RenderTarget.Texture,
                    upCrop,
                    ref _zUpwardPortalShader,
                    UpwardPortalColorScale,
                    UpwardPortalRimCoreColor,
                    UpwardPortalRimOuterColor,
                    isUpward: true);
            }
        }
    }

    private void CompositeStairPortalBatch(
        IRenderHandle handle,
        List<StairPortalDraw> portals,
        Texture auxTexture,
        in ZCropRegion crop,
        ref ShaderInstance? shaderSlot,
        Vector3 colorScale,
        Color rimCoreColor,
        Color rimOuterColor,
        bool isUpward)
    {
        if (_viewport == null || crop.CoverWidthPx <= 0 || crop.CoverHeightPx <= 0)
            return;

        var worldToLocal = _viewport.GetWorldToLocalMatrix();
        ref var portalVerts = ref (isUpward ? ref _zStairPortalVertices : ref _zStairDownPortalVertices);
        ref var highlightVerts = ref (isUpward ? ref _zStairHighlightVertices : ref _zStairDownHighlightVertices);
        ref var cachedVertCount = ref (isUpward ? ref _zStairUpVertCount : ref _zStairDownVertCount);
        ref var cachedHighlightCount = ref (isUpward ? ref _zStairUpHighlightVertCount : ref _zStairDownHighlightVertCount);
        ref var cachedVersion = ref (isUpward ? ref _zStairUpVertGeomVersion : ref _zStairDownVertGeomVersion);
        ref var cachedMatrix = ref (isUpward ? ref _zStairUpVertMatrix : ref _zStairDownVertMatrix);

        if (cachedVersion != _stairGeometryVersion || cachedMatrix != worldToLocal)
        {
            var totalSlices = 0;
            for (var i = 0; i < portals.Count; i++)
            {
                totalSlices += Math.Max(0, portals[i].SampleCount - 1);
            }

            if (totalSlices <= 0)
            {
                cachedVertCount = 0;
                cachedHighlightCount = 0;
                cachedVersion = _stairGeometryVersion;
                cachedMatrix = worldToLocal;
                return;
            }

            var requiredVerts = totalSlices * 6;
            if (portalVerts.Length < requiredVerts)
                portalVerts = new DrawVertexUV2DColor[requiredVerts];

            var vertCount = 0;

            for (var p = 0; p < portals.Count; p++)
            {
                var portal = portals[p];
                var sliceCount = portal.SampleCount - 1;
                if (sliceCount <= 0)
                    continue;

                var portalColor = new Color(1f, 1f, 1f, portal.VisibilityAlpha);

                for (var s = 0; s < sliceCount; s++)
                {
                    var r0 = _zStairRaySamples[portal.SampleOffset + s];
                    var r1 = _zStairRaySamples[portal.SampleOffset + s + 1];

                    var sNear0 = Vector2.Transform(r0.NearWorld, worldToLocal);
                    var sNear1 = Vector2.Transform(r1.NearWorld, worldToLocal);
                    var sFar0 = Vector2.Transform(r0.FarWorld, worldToLocal);
                    var sFar1 = Vector2.Transform(r1.FarWorld, worldToLocal);

                    var vNear0 = new DrawVertexUV2DColor(sNear0, new Vector2(r0.NearDistToSide, r0.OpenAirEnd), portalColor)
                    {
                        UV2 = new Vector2(0f, r0.RayLength),
                    };
                    var vNear1 = new DrawVertexUV2DColor(sNear1, new Vector2(r1.NearDistToSide, r1.OpenAirEnd), portalColor)
                    {
                        UV2 = new Vector2(0f, r1.RayLength),
                    };
                    var vFar1 = new DrawVertexUV2DColor(sFar1, new Vector2(r1.FarDistToSide, r1.OpenAirEnd), portalColor)
                    {
                        UV2 = new Vector2(r1.RayLength, 0f),
                    };
                    var vFar0 = new DrawVertexUV2DColor(sFar0, new Vector2(r0.FarDistToSide, r0.OpenAirEnd), portalColor)
                    {
                        UV2 = new Vector2(r0.RayLength, 0f),
                    };

                    // Choose diagonal toward the longer ray so depth discontinuities at wall corners
                    // always align with the grazing shadow ray instead of protruding behind the wall.
                    if (r0.RayLength <= r1.RayLength)
                    {
                        portalVerts[vertCount++] = vNear0;
                        portalVerts[vertCount++] = vNear1;
                        portalVerts[vertCount++] = vFar1;
                        portalVerts[vertCount++] = vNear0;
                        portalVerts[vertCount++] = vFar1;
                        portalVerts[vertCount++] = vFar0;
                    }
                    else
                    {
                        portalVerts[vertCount++] = vNear0;
                        portalVerts[vertCount++] = vNear1;
                        portalVerts[vertCount++] = vFar0;
                        portalVerts[vertCount++] = vNear1;
                        portalVerts[vertCount++] = vFar1;
                        portalVerts[vertCount++] = vFar0;
                    }
                }
            }

            cachedVertCount = vertCount;
            cachedHighlightCount = vertCount > 0
                ? BuildStairPortalHighlightVertices(portals, worldToLocal, rimCoreColor, rimOuterColor, ref highlightVerts)
                : 0;
            cachedVersion = _stairGeometryVersion;
            cachedMatrix = worldToLocal;
        }

        if (cachedVertCount == 0)
            return;

        var invCoverW = 1f / crop.CoverWidthPx;
        var invCoverH = 1f / crop.CoverHeightPx;

        shaderSlot ??= _prototypeManager.Index<ShaderPrototype>(ZStairPortalShaderId).InstanceUnique();

        var glOriginX = (float) crop.LeftPx;
        var glOriginY = (float) (_viewport.Size.Y - (crop.TopPx + crop.CoverHeightPx));
        shaderSlot.SetParameter("portalTexOriginPx", new Vector2(glOriginX, glOriginY));
        shaderSlot.SetParameter("invPortalTexSize", new Vector2(invCoverW, invCoverH));
        shaderSlot.SetParameter("portalColorScale", colorScale);

        var activeShader = shaderSlot;
        var drawPortalVerts = portalVerts;
        var drawPortalCount = cachedVertCount;
        var drawHighlightVerts = highlightVerts;
        var drawHighlightCount = cachedHighlightCount;
        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screenHandle = handle.DrawingHandleScreen;
            screenHandle.SetTransform(Matrix3x2.Identity);
            screenHandle.UseShader(activeShader);
            screenHandle.DrawPrimitives(
                DrawPrimitiveTopology.TriangleList,
                auxTexture,
                drawPortalVerts.AsSpan(0, drawPortalCount));
            screenHandle.UseShader(null);

            if (drawHighlightCount > 0)
            {
                screenHandle.DrawPrimitives(
                    DrawPrimitiveTopology.TriangleList,
                    Texture.White,
                    drawHighlightVerts.AsSpan(0, drawHighlightCount));
            }
        }, clearColor: null);
    }

    /// <summary>
    /// Builds a continuous anti-aliased world-space perimeter highlight ribbon tracing each stair portal's
    /// left edge, wall-clipped far contour, and right edge (emerging smoothly from the stair mouth with no bar
    /// across the steps). Uses a subtle dark outer contrast edge paired with a luminous inner rim and soft glow.
    /// </summary>
    private int BuildStairPortalHighlightVertices(
        List<StairPortalDraw> portals,
        in Matrix3x2 worldToLocal,
        Color rimCoreColor,
        Color rimOuterColor,
        ref DrawVertexUV2DColor[] destVertices)
    {
        if (_viewport == null || portals.Count == 0)
            return 0;

        var vertCount = 0;
        var rimCoreZero = rimCoreColor.WithAlpha(0f);
        var rimOuterZero = rimOuterColor.WithAlpha(0f);

        for (var p = 0; p < portals.Count; p++)
        {
            var portal = portals[p];
            if (portal.SampleCount < 2 || portal.VisibilityAlpha <= 0.001f)
                continue;

            _zStairHighlightPolyline.Clear();

            var first = _zStairRaySamples[portal.SampleOffset];
            var last = _zStairRaySamples[portal.SampleOffset + portal.SampleCount - 1];

            // Left cone edge emerging smoothly from stair mouth (fade 0 -> 1 over ZStairHighlightNearRampDist).
            _zStairHighlightPolyline.Add(new StairHighlightPoint(first.NearWorld, 0f));
            if (first.RayLength > ZStairHighlightNearRampDist + 0.02f)
            {
                var leftDir = (first.FarWorld - first.NearWorld) / first.RayLength;
                var rampPt = first.NearWorld + leftDir * ZStairHighlightNearRampDist;
                AppendHighlightPolylinePoint(rampPt, 1f);
            }

            // Continuous far perimeter across all clipped wall edges, corner shadows, and open-air arc.
            for (var i = 0; i < portal.SampleCount; i++)
            {
                var sample = _zStairRaySamples[portal.SampleOffset + i];
                var nearFade = SmoothStep01(sample.RayLength / ZStairHighlightNearRampDist);
                var edgeStrength = MathHelper.Lerp(1.0f, 0.72f, sample.OpenAirEnd) * nearFade;
                AppendHighlightPolylinePoint(sample.FarWorld, edgeStrength);
            }

            // Right cone edge tapering smoothly back into the right stair edge.
            if (last.RayLength > ZStairHighlightNearRampDist + 0.02f)
            {
                var rightDir = (last.FarWorld - last.NearWorld) / last.RayLength;
                var rampPt = last.NearWorld + rightDir * ZStairHighlightNearRampDist;
                AppendHighlightPolylinePoint(rampPt, 1f);
            }

            AppendHighlightPolylinePoint(last.NearWorld, 0f);

            var ptCount = _zStairHighlightPolyline.Count;
            if (ptCount < 2)
                continue;

            // 3 quad bands (outer AA shadow, boundary contrast-to-core, inner soft glow) = 18 vertices per segment.
            var needed = vertCount + (ptCount - 1) * 18;
            if (destVertices.Length < needed)
                Array.Resize(ref destVertices, Math.Max(needed, destVertices.Length * 2));

            var prevR0 = default(Vector2);
            var prevR1 = default(Vector2);
            var prevR2 = default(Vector2);
            var prevR3 = default(Vector2);
            var prevOuterCol = default(Color);
            var prevCoreCol = default(Color);

            for (var k = 0; k < ptCount; k++)
            {
                var cur = _zStairHighlightPolyline[k];
                var inwardMiter = ComputeInwardMiter(k, ptCount);

                var r0 = Vector2.Transform(cur.WorldPos + inwardMiter * ZStairHighlightOuterShadowZero, worldToLocal);
                var r1 = Vector2.Transform(cur.WorldPos + inwardMiter * ZStairHighlightOuterShadowPeak, worldToLocal);
                var r2 = Vector2.Transform(cur.WorldPos + inwardMiter * ZStairHighlightCoreInward, worldToLocal);
                var r3 = Vector2.Transform(cur.WorldPos + inwardMiter * ZStairHighlightInnerGlowZero, worldToLocal);

                var alphaMul = cur.Strength * portal.VisibilityAlpha;
                var outerCol = rimOuterColor.WithAlpha(rimOuterColor.A * alphaMul);
                var coreCol = rimCoreColor.WithAlpha(rimCoreColor.A * alphaMul);

                if (k > 0)
                {
                    EmitHighlightQuad(destVertices, ref vertCount, prevR0, r0, r1, prevR1, rimOuterZero, rimOuterZero, outerCol, prevOuterCol);
                    EmitHighlightQuad(destVertices, ref vertCount, prevR1, r1, r2, prevR2, prevOuterCol, outerCol, coreCol, prevCoreCol);
                    EmitHighlightQuad(destVertices, ref vertCount, prevR2, r2, r3, prevR3, prevCoreCol, coreCol, rimCoreZero, rimCoreZero);
                }

                prevR0 = r0;
                prevR1 = r1;
                prevR2 = r2;
                prevR3 = r3;
                prevOuterCol = outerCol;
                prevCoreCol = coreCol;
            }
        }

        return vertCount;
    }

    private void AppendHighlightPolylinePoint(Vector2 worldPos, float strength)
    {
        var count = _zStairHighlightPolyline.Count;
        if (count > 0)
        {
            var prev = _zStairHighlightPolyline[count - 1];
            if (Vector2.DistanceSquared(prev.WorldPos, worldPos) < ZStairHighlightMinPointDistSq)
            {
                _zStairHighlightPolyline[count - 1] = new StairHighlightPoint(prev.WorldPos, MathF.Max(prev.Strength, strength));
                return;
            }
        }

        _zStairHighlightPolyline.Add(new StairHighlightPoint(worldPos, strength));
    }

    private Vector2 ComputeInwardMiter(int index, int count)
    {
        // Because the polyline winds clockwise in world space (NearLeft -> Far[0..N] -> NearRight),
        // rotating any segment tangent T clockwise by 90 degrees ((T.Y, -T.X)) always points inward.
        var hasPrev = index > 0;
        var hasNext = index < count - 1;
        var nPrev = Vector2.Zero;
        var nNext = Vector2.Zero;

        if (hasPrev)
        {
            var d = _zStairHighlightPolyline[index].WorldPos - _zStairHighlightPolyline[index - 1].WorldPos;
            var len = d.Length();
            if (len > 1e-5f)
                nPrev = new Vector2(d.Y / len, -d.X / len);
            else
                hasPrev = false;
        }

        if (hasNext)
        {
            var d = _zStairHighlightPolyline[index + 1].WorldPos - _zStairHighlightPolyline[index].WorldPos;
            var len = d.Length();
            if (len > 1e-5f)
                nNext = new Vector2(d.Y / len, -d.X / len);
            else
                hasNext = false;
        }

        if (!hasPrev)
            return hasNext ? nNext : Vector2.UnitY;

        if (!hasNext)
            return nPrev;

        var sum = nPrev + nNext;
        var sumLenSq = sum.LengthSquared();
        if (sumLenSq <= 1e-4f)
            return nPrev;

        var avg = sum / MathF.Sqrt(sumLenSq);
        var denom = Vector2.Dot(avg, nPrev);
        var scale = denom > 0.25f ? MathF.Min(ZStairHighlightMaxMiterScale, 1f / denom) : ZStairHighlightMaxMiterScale;
        return avg * scale;
    }

    private static void EmitHighlightQuad(
        DrawVertexUV2DColor[] destVertices,
        ref int vertCount,
        Vector2 p0,
        Vector2 p1,
        Vector2 p2,
        Vector2 p3,
        Color c0,
        Color c1,
        Color c2,
        Color c3)
    {
        var v0 = new DrawVertexUV2DColor(p0, Vector2.Zero, c0);
        var v1 = new DrawVertexUV2DColor(p1, Vector2.Zero, c1);
        var v2 = new DrawVertexUV2DColor(p2, Vector2.Zero, c2);
        var v3 = new DrawVertexUV2DColor(p3, Vector2.Zero, c3);

        destVertices[vertCount++] = v0;
        destVertices[vertCount++] = v1;
        destVertices[vertCount++] = v2;
        destVertices[vertCount++] = v0;
        destVertices[vertCount++] = v2;
        destVertices[vertCount++] = v3;
    }

    private static float SmoothStep01(float x)
    {
        var t = Math.Clamp(x, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static bool TryComputeStairPortalsWorldBox(List<StairPortalDraw> portals, out Box2 box)
    {
        box = default;
        if (portals.Count == 0)
            return false;

        box = portals[0].WorldBounds;
        for (var i = 1; i < portals.Count; i++)
        {
            box = box.Union(portals[i].WorldBounds);
        }

        if (box.IsEmpty())
            return false;

        // Provide a full 1-tile world margin around the portal bounds so aux LightBlur and BlurOntoWalls
        // illuminate walls on the portal perimeter evenly without crop-border clamping.
        box = box.Enlarged(ZStairPortalWorldBoxMargin);
        return true;
    }

    private static void AccumulatePoint(Vector2 pt, ref float minX, ref float minY, ref float maxX, ref float maxY)
    {
        if (pt.X < minX) minX = pt.X;
        if (pt.Y < minY) minY = pt.Y;
        if (pt.X > maxX) maxX = pt.X;
        if (pt.Y > maxY) maxY = pt.Y;
    }

    private static bool IsTileVisibleOnDeck(
        ZOpeningCacheComponent cache,
        ref StairOccluderChunkCache chunkCache,
        Vector2i fromTile,
        Vector2i toTile)
    {
        var chunks = cache.Chunks;
        if (chunks.Count == 0)
            return true;

        var x0 = fromTile.X;
        var y0 = fromTile.Y;
        var x1 = toTile.X;
        var y1 = toTile.Y;

        var dx = Math.Abs(x1 - x0);
        var dy = Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var err = dx - dy;

        while (x0 != x1 || y0 != y1)
        {
            if ((x0 != fromTile.X || y0 != fromTile.Y) &&
                chunkCache.IsTileOccluded(chunks, x0, y0))
            {
                return false;
            }

            var e2 = 2 * err;
            if (e2 > -dy)
            {
                err -= dy;
                x0 += sx;
            }

            if (e2 < dx)
            {
                err += dx;
                y0 += sy;
            }
        }

        return true;
    }
}
