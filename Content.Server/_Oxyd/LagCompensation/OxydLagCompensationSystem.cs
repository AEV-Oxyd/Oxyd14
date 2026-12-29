using System.Numerics;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.LagCompensation;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared.Damage.Components;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.LagCompensation;

/// <summary>
/// Records per-tick entity positions and fixture snapshots into <see cref="Content.Shared._Oxyd.Framework.Collections.TickRollingDictionary{TValue}"/>
/// strictly using discrete server ticks (zero tick fractions). Provides exact analytical swept-segment
/// intersection checks (including Minkowski rounded polygon corners) for server-side hit validation and bullet warp.
/// </summary>
public sealed partial class OxydLagCompensationSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZBallisticSystem _zBallistic = default!;

    private EntityQuery<OxydPositionHistoryComponent> _historyQuery;
    private EntityQuery<FixturesComponent> _fixturesQuery;
    private EntityQuery<RequireProjectileTargetComponent> _requireTargetQuery;

    private int _historyMaxTicks = OxydCvars.HistoryMaxTicks.DefaultValue;

    public override void Initialize()
    {
        base.Initialize();
        UpdatesAfter.Add(typeof(SharedPhysicsSystem));

        _historyQuery = GetEntityQuery<OxydPositionHistoryComponent>();
        _fixturesQuery = GetEntityQuery<FixturesComponent>();
        _requireTargetQuery = GetEntityQuery<RequireProjectileTargetComponent>();

        Subs.CVar(_cfg, OxydCvars.HistoryMaxTicks, OnHistoryMaxTicksChanged, true);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var curTick = _timing.CurTick;
        var query = EntityQueryEnumerator<ActiveOxydPositionHistoryComponent, OxydPositionHistoryComponent, TransformComponent, PhysicsComponent>();

        while (query.MoveNext(out var uid, out _, out var history, out var xform, out var phys))
        {
            if (xform.MapID == MapId.Nullspace || !_fixturesQuery.TryComp(uid, out var fixtures))
                continue;

            var (worldPos, worldRot) = _transform.GetWorldPositionRotation(xform);
            EnsureFixtureCache(history, fixtures);

            var requiresTarget = _requireTargetQuery.TryComp(uid, out var req) && req.Active;
            _zBallistic.TryGetWorldZBounds(uid, out var zMin, out var zMax, out var isProne);
            var snapshot = new EntityPhysicsSnapshot(
                xform.MapID,
                worldPos,
                worldRot,
                phys.LinearVelocity,
                phys.CanCollide,
                requiresTarget,
                history.CachedLocalAabb,
                history.CachedFixtures,
                zMin,
                zMax,
                isProne);

            history.TickHistory.Set(curTick, snapshot);
        }
    }

    private void OnHistoryMaxTicksChanged(int value)
    {
        _historyMaxTicks = Math.Max(4, value);
        var query = EntityQueryEnumerator<OxydPositionHistoryComponent>();
        while (query.MoveNext(out _, out var history))
            history.TickHistory.Limit = _historyMaxTicks;
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<OxydLagCompensatedComponent> ent, ref ComponentStartup args)
        => RefreshActive(ent.Owner);

    [SubscribeLocalEvent]
    private void OnShutdown(Entity<OxydLagCompensatedComponent> ent, ref ComponentShutdown args)
    {
        RemCompDeferred<ActiveOxydPositionHistoryComponent>(ent.Owner);
        RemCompDeferred<OxydPositionHistoryComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnPlayerAttached(Entity<OxydLagCompensatedComponent> ent, ref PlayerAttachedEvent args)
        => RefreshActive(ent.Owner);

    [SubscribeLocalEvent]
    private void OnInserted(Entity<OxydLagCompensatedComponent> ent, ref EntGotInsertedIntoContainerMessage args)
    {
        RemCompDeferred<ActiveOxydPositionHistoryComponent>(ent.Owner);
        if (_historyQuery.TryComp(ent.Owner, out var history))
            history.TickHistory.Clear();
    }

    [SubscribeLocalEvent]
    private void OnRemoved(Entity<OxydLagCompensatedComponent> ent, ref EntGotRemovedFromContainerMessage args)
        => RefreshActive(ent.Owner);

    [SubscribeLocalEvent]
    private void OnPaused(Entity<OxydLagCompensatedComponent> ent, ref EntityPausedEvent args)
        => RemCompDeferred<ActiveOxydPositionHistoryComponent>(ent.Owner);

    [SubscribeLocalEvent]
    private void OnUnpaused(Entity<OxydLagCompensatedComponent> ent, ref EntityUnpausedEvent args)
        => RefreshActive(ent.Owner);

    [SubscribeLocalEvent]
    private void OnParentChanged(Entity<OxydLagCompensatedComponent> ent, ref EntParentChangedMessage args)
    {
        if (args.OldMapId != args.Transform.MapUid && _historyQuery.TryComp(ent.Owner, out var history))
            history.TickHistory.Clear();
        RefreshActive(ent.Owner);
    }

    private void RefreshActive(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid))
            return;

        var xform = Transform(uid);
        var active = !Paused(uid) &&
                     !_containers.IsEntityInContainer(uid) &&
                     xform.MapID != MapId.Nullspace &&
                     HasComp<PhysicsComponent>(uid) &&
                     HasComp<FixturesComponent>(uid);

        if (active)
        {
            var history = EnsureComp<OxydPositionHistoryComponent>(uid);
            history.TickHistory.Limit = _historyMaxTicks;
            EnsureComp<ActiveOxydPositionHistoryComponent>(uid);
        }
        else
        {
            RemCompDeferred<ActiveOxydPositionHistoryComponent>(uid);
        }
    }

    /// <summary>
    /// Rebuilds the cached fixture snapshots only when <see cref="FixturesComponent"/> has been dirtied
    /// (RobustToolbox has no general FixtureChangedEvent — <c>FixtureUpdate</c> only raises
    /// <c>CollisionLayerChangeEvent</c> when the aggregate layer mask changes, while all fixture mutations
    /// dirty <see cref="FixturesComponent"/> and advance <see cref="Component.LastModifiedTick"/>).
    /// </summary>
    private static void EnsureFixtureCache(OxydPositionHistoryComponent history, FixturesComponent fixtures)
    {
        if (history.CachedFixturesInitialized &&
            fixtures.LastModifiedTick == history.CachedFixtureModifiedTick &&
            fixtures.FixtureCount == history.CachedFixtureCount)
            return;

        history.CachedFixturesInitialized = true;
        history.CachedFixtureModifiedTick = fixtures.LastModifiedTick;
        history.CachedFixtureCount = fixtures.FixtureCount;
        if (fixtures.Fixtures.Count == 0)
        {
            history.CachedFixtures = Array.Empty<FixtureSnapshot>();
            history.CachedLocalAabb = Box2.UnitCentered;
            return;
        }

        var arr = new FixtureSnapshot[fixtures.Fixtures.Count];
        var union = Box2.UnitCentered;
        var hasUnion = false;
        var idx = 0;

        foreach (var fix in fixtures.Fixtures.Values)
        {
            Box2 localBox;
            FixtureSnapshot snap;
            switch (fix.Shape)
            {
                case PhysShapeCircle circle:
                    localBox = new Box2(
                        circle.Position - new Vector2(circle.Radius),
                        circle.Position + new Vector2(circle.Radius));
                    snap = new FixtureSnapshot(
                        ShapeType.Circle,
                        fix.Hard,
                        fix.CollisionLayer,
                        fix.CollisionMask,
                        circle.Position,
                        circle.Radius,
                        null,
                        null);
                    break;

                case PolygonShape poly:
                {
                    if (poly.VertexCount <= 0)
                        continue;

                    var verts = new Vector2[poly.VertexCount];
                    var norms = new Vector2[poly.VertexCount];
                    Array.Copy(poly.Vertices, verts, poly.VertexCount);
                    Array.Copy(poly.Normals, norms, poly.VertexCount);
                    localBox = poly.ComputeAABB(Robust.Shared.Physics.Transform.Empty, 0);
                    snap = new FixtureSnapshot(
                        ShapeType.Polygon,
                        fix.Hard,
                        fix.CollisionLayer,
                        fix.CollisionMask,
                        Vector2.Zero,
                        poly.Radius,
                        verts,
                        norms);
                    break;
                }

                case PhysShapeAabb aabb:
                {
                    var b = aabb.LocalBounds;
                    localBox = b.Enlarged(aabb.Radius);
                    var verts = new[]
                    {
                        b.BottomLeft,
                        b.BottomRight,
                        b.TopRight,
                        b.TopLeft,
                    };
                    var norms = new[]
                    {
                        new Vector2(0f, -1f),
                        new Vector2(1f, 0f),
                        new Vector2(0f, 1f),
                        new Vector2(-1f, 0f),
                    };
                    snap = new FixtureSnapshot(
                        ShapeType.Polygon,
                        fix.Hard,
                        fix.CollisionLayer,
                        fix.CollisionMask,
                        Vector2.Zero,
                        aabb.Radius,
                        verts,
                        norms);
                    break;
                }

                default:
                    continue;
            }

            arr[idx++] = snap;
            union = hasUnion ? union.Union(localBox) : localBox;
            hasUnion = true;
        }

        if (idx < arr.Length)
            Array.Resize(ref arr, idx);

        history.CachedFixtures = arr;
        history.CachedLocalAabb = hasUnion ? union : Box2.UnitCentered;
    }

    public bool TryGetSnapshotAtTick(
        EntityUid uid,
        GameTick tick,
        out EntityPhysicsSnapshot snapshot,
        uint maxTickTolerance = 1)
    {
        if (!_historyQuery.TryComp(uid, out var history))
        {
            snapshot = default;
            return false;
        }

        if (history.TickHistory.TryGetValue(tick, out snapshot))
            return true;

        return history.TickHistory.TryGetNearestWithin(tick, maxTickTolerance, out _, out snapshot);
    }

    public bool TestSweptSegmentAgainstSnapshot(
        in EntityPhysicsSnapshot snapshot,
        MapId rayMapId,
        Vector2 worldP0,
        Vector2 worldP1,
        float sweptRadius,
        int projectileCollisionMask,
        out float hitFraction,
        out Vector2 worldHitPoint)
    {
        hitFraction = 1f;
        worldHitPoint = worldP1;

        if (snapshot.MapId != rayMapId || !snapshot.CanCollide || snapshot.Fixtures.Length == 0)
            return false;

        var xform = new Robust.Shared.Physics.Transform(snapshot.WorldPosition, snapshot.WorldRotation);
        var localP0 = Robust.Shared.Physics.Transform.MulT(xform, worldP0);
        var localP1 = Robust.Shared.Physics.Transform.MulT(xform, worldP1);

        if (!SegmentIntersectsAabb(localP0, localP1, snapshot.LocalAabb.Enlarged(sweptRadius), out _))
            return false;

        var found = false;
        var bestT = float.MaxValue;

        for (var i = 0; i < snapshot.Fixtures.Length; i++)
        {
            var fix = snapshot.Fixtures[i];
            if (!fix.Hard || (fix.CollisionLayer & projectileCollisionMask) == 0)
                continue;

            var hit = false;
            var t = 1f;

            if (fix.ShapeType == ShapeType.Circle)
            {
                hit = SegmentIntersectsCircle(localP0, localP1, fix.LocalCenter, fix.Radius + sweptRadius, out t);
            }
            else if (fix.ShapeType == ShapeType.Polygon && fix.Vertices is not null && fix.Normals is not null)
            {
                hit = SegmentIntersectsExpandedPolygon(localP0, localP1, fix.Vertices, fix.Normals, fix.Radius + sweptRadius, out t);
            }

            if (hit && t < bestT)
            {
                bestT = t;
                found = true;
            }
        }

        if (!found)
            return false;

        hitFraction = Math.Clamp(bestT, 0f, 1f);
        worldHitPoint = Vector2.Lerp(worldP0, worldP1, hitFraction);
        return true;
    }

    /// <summary>
    /// Swept-segment vs AABB check delegating to RobustToolbox's <see cref="Ray.Intersects(Box2, out float, out Vector2)"/>
    /// (with a guard for zero-length or exact axis-aligned edge-grazing segments where <c>0 * Inf</c> would yield NaN).
    /// Note: RobustToolbox's <c>RayCastSystem</c> public APIs only query the live broadphase at the current tick, and its
    /// per-shape ray/shape-cast helpers (<c>RayCastSystem.Geometry.cs</c>) are <c>private</c>/<c>internal</c>, so circle
    /// and Minkowski-expanded polygon intersections against historical snapshots must be evaluated analytically below.
    /// </summary>
    private static bool SegmentIntersectsAabb(Vector2 p0, Vector2 p1, Box2 box, out float tEnter)
    {
        if (box.Contains(p0))
        {
            tEnter = 0f;
            return true;
        }

        var d = p1 - p0;
        var lenSq = d.LengthSquared();
        if (lenSq < 1e-12f)
        {
            tEnter = 1f;
            return false;
        }

        var len = MathF.Sqrt(lenSq);
        var dir = d / len;

        // Guard exact axis-aligned rays (Ray.Intersects computes 0 * Inf = NaN when lying on a box edge).
        if (MathF.Abs(dir.X) < 1e-6f)
        {
            if (p0.X < box.Left || p0.X > box.Right)
            {
                tEnter = 1f;
                return false;
            }

            var t1 = (box.Bottom - p0.Y) / d.Y;
            var t2 = (box.Top - p0.Y) / d.Y;
            if (t1 > t2) (t1, t2) = (t2, t1);
            var tMin = MathF.Max(0f, t1);
            var tMax = MathF.Min(1f, t2);
            if (tMin > tMax)
            {
                tEnter = 1f;
                return false;
            }

            tEnter = tMin;
            return true;
        }

        if (MathF.Abs(dir.Y) < 1e-6f)
        {
            if (p0.Y < box.Bottom || p0.Y > box.Top)
            {
                tEnter = 1f;
                return false;
            }

            var t1 = (box.Left - p0.X) / d.X;
            var t2 = (box.Right - p0.X) / d.X;
            if (t1 > t2) (t1, t2) = (t2, t1);
            var tMin = MathF.Max(0f, t1);
            var tMax = MathF.Min(1f, t2);
            if (tMin > tMax)
            {
                tEnter = 1f;
                return false;
            }

            tEnter = tMin;
            return true;
        }

        var ray = new Ray(p0, dir);
        if (!ray.Intersects(box, out var distance, out _) || distance > len)
        {
            tEnter = 1f;
            return false;
        }

        tEnter = distance / len;
        return true;
    }

    private static bool SegmentIntersectsCircle(Vector2 p0, Vector2 p1, Vector2 center, float radius, out float fraction)
    {
        var m = p0 - center;
        var r2 = radius * radius;
        var c = Vector2.Dot(m, m) - r2;
        if (c <= 0f)
        {
            fraction = 0f;
            return true;
        }

        var d = p1 - p0;
        var a = Vector2.Dot(d, d);
        if (a < 1e-8f)
        {
            fraction = 1f;
            return false;
        }

        var b = Vector2.Dot(m, d);
        var disc = b * b - a * c;
        if (disc < 0f)
        {
            fraction = 1f;
            return false;
        }

        var t = (-b - MathF.Sqrt(disc)) / a;
        if (t >= 0f && t <= 1f)
        {
            fraction = t;
            return true;
        }

        fraction = 1f;
        return false;
    }

    private static bool SegmentIntersectsConvexPolygon(
        Vector2 p0,
        Vector2 p1,
        Vector2[] verts,
        Vector2[] normals,
        out float fraction)
    {
        var d = p1 - p0;
        var tEnter = 0f;
        var tExit = 1f;

        for (var i = 0; i < verts.Length; i++)
        {
            var n = normals[i];
            var num = Vector2.Dot(n, p0 - verts[i]);
            var den = Vector2.Dot(n, d);

            if (MathF.Abs(den) < 1e-7f)
            {
                if (num > 0f)
                {
                    fraction = 1f;
                    return false;
                }
            }
            else
            {
                var t = -num / den;
                if (den < 0f)
                {
                    if (t > tEnter)
                        tEnter = t;
                }
                else
                {
                    if (t < tExit)
                        tExit = t;
                }

                if (tEnter > tExit)
                {
                    fraction = 1f;
                    return false;
                }
            }
        }

        fraction = tEnter;
        return true;
    }

    /// <summary>
    /// Exact Minkowski sum (convex polygon ⊕ disk(radius)) intersection:
    /// union of interior polygon, outward edge rectangles, and rounded vertex disks.
    /// </summary>
    private static bool SegmentIntersectsExpandedPolygon(
        Vector2 p0,
        Vector2 p1,
        Vector2[] verts,
        Vector2[] normals,
        float radius,
        out float fraction)
    {
        fraction = 1f;
        if (verts.Length == 0 || normals.Length < verts.Length)
            return false;

        if (radius <= 1e-6f)
            return SegmentIntersectsConvexPolygon(p0, p1, verts, normals, out fraction);

        var found = false;
        var bestT = float.MaxValue;

        // 1. Interior convex polygon.
        if (SegmentIntersectsConvexPolygon(p0, p1, verts, normals, out var tPoly))
        {
            bestT = tPoly;
            found = true;
            if (bestT <= 0f)
            {
                fraction = 0f;
                return true;
            }
        }

        // 2. Outward edge rectangles [0..edgeLen] x [0..radius] along each edge (a, b) with outward normal n.
        for (var i = 0; i < verts.Length; i++)
        {
            var a = verts[i];
            var b = verts[(i + 1) % verts.Length];
            var edge = b - a;
            var edgeLen = edge.Length();
            if (edgeLen > 1e-6f)
            {
                var u = edge / edgeLen;
                var n = normals[i];
                var q0 = new Vector2(Vector2.Dot(p0 - a, u), Vector2.Dot(p0 - a, n));
                var q1 = new Vector2(Vector2.Dot(p1 - a, u), Vector2.Dot(p1 - a, n));
                if (SegmentIntersectsAabb(q0, q1, new Box2(0f, 0f, edgeLen, radius), out var tEdge) && tEdge < bestT)
                {
                    bestT = tEdge;
                    found = true;
                }
            }

            // 3. Rounded vertex disk at verts[i].
            if (SegmentIntersectsCircle(p0, p1, a, radius, out var tVert) && tVert < bestT)
            {
                bestT = tVert;
                found = true;
            }
        }

        if (!found)
            return false;

        fraction = Math.Clamp(bestT, 0f, 1f);
        return true;
    }
}
