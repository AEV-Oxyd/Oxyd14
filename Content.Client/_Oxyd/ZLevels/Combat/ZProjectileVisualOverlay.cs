using System.Numerics;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Combat;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.ZLevels.Combat;

/// <summary>
/// Renders ground-plane bullet shadow streaks, Z-crossing pulse ripples, and ground-projected
/// hitscan shadows so players can immediately read every projectile's live local Z-height in
/// strictly aligned top-down projection.
/// </summary>
public sealed class ZProjectileVisualOverlay : Overlay
{
    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowEntities;

    private readonly IEntityManager _entMan;
    private readonly IGameTiming _timing;
    private readonly SharedTransformSystem _transform;

    private readonly List<ZCrossRipple> _ripples = new();
    private readonly List<ZHitscanShadow> _hitscanShadows = new();

    private const float RippleLifetimeSeconds = 0.18f;
    private const float HitscanShadowLifetimeSeconds = 0.36f;

    private readonly record struct ZCrossRipple(MapId MapId, Vector2 WorldPos, TimeSpan CreatedAt, bool GoingUp);
    private readonly record struct ZHitscanShadow(MapId MapId, Vector2 StartPos, Vector2 EndPos, TimeSpan CreatedAt);

    public ZProjectileVisualOverlay(IEntityManager entMan, IGameTiming timing, SharedTransformSystem transform)
    {
        _entMan = entMan;
        _timing = timing;
        _transform = transform;
    }

    public void AddCrossingRipple(MapId mapId, Vector2 worldPos, bool goingUp)
    {
        _ripples.Add(new ZCrossRipple(mapId, worldPos, _timing.RealTime, goingUp));
    }

    public void AddHitscanShadow(MapId mapId, Vector2 startPos, Vector2 endPos)
    {
        _hitscanShadows.Add(new ZHitscanShadow(mapId, startPos, endPos, _timing.RealTime));
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (args.MapId == MapId.Nullspace)
            return false;

        return _ripples.Count > 0 ||
               _hitscanShadows.Count > 0 ||
               _entMan.Count<OxydProjectileComponent>() > 0;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (args.MapId == MapId.Nullspace)
            return;

        var handle = args.WorldHandle;
        var now = _timing.RealTime;

        // 1) Ground-plane shadow dots/streaks directly at each active projectile's true physics (x, y)
        var query = _entMan.EntityQueryEnumerator<OxydProjectileComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var proj, out var xform))
        {
            if (xform.MapID != args.MapId || !proj.HasZTrajectory)
                continue;

            var worldPos = _transform.GetWorldPosition(xform);
            if (!args.WorldAABB.Contains(worldPos))
                continue;

            var localZ = Math.Clamp(SharedZBallisticSystem.GetLocalZ(proj.CurrentZ), 0f, 1f);
            // Higher bullets cast a slightly smaller, softer shadow; ground-level bullets cast a crisp dark shadow
            var radius = MathHelper.Lerp(0.085f, 0.055f, localZ);
            var alpha = MathHelper.Lerp(0.42f, 0.24f, localZ);
            var shadowColor = new Color(0f, 0f, 0f, alpha);

            handle.DrawCircle(worldPos, radius, shadowColor, filled: true);

            // Short directional velocity shadow streak
            var velSq = proj.initialMovement.LengthSquared();
            if (velSq > 1e-4f)
            {
                var dir = proj.initialMovement / MathF.Sqrt(velSq);
                handle.DrawLine(worldPos - dir * 0.14f, worldPos + dir * 0.06f, shadowColor);
            }
        }

        // 2) Z-crossing pulse ripples when projectiles enter/exit open stairwells or floor cutouts
        for (var i = _ripples.Count - 1; i >= 0; i--)
        {
            var r = _ripples[i];
            var age = (float) (now - r.CreatedAt).TotalSeconds;
            if (age >= RippleLifetimeSeconds)
            {
                _ripples.RemoveAt(i);
                continue;
            }

            if (r.MapId != args.MapId)
                continue;

            var t = Math.Clamp(age / RippleLifetimeSeconds, 0f, 1f);
            var radius = MathHelper.Lerp(0.08f, 0.32f, t);
            var color = (r.GoingUp ? new Color(0.75f, 0.92f, 1.0f, 0.65f * (1f - t)) : new Color(1.0f, 0.85f, 0.55f, 0.65f * (1f - t)));
            handle.DrawCircle(r.WorldPos, radius, color, filled: false);
        }

        // 3) Ground-projected shadow lines for 3D hitscan beams
        for (var i = _hitscanShadows.Count - 1; i >= 0; i--)
        {
            var s = _hitscanShadows[i];
            var age = (float) (now - s.CreatedAt).TotalSeconds;
            if (age >= HitscanShadowLifetimeSeconds)
            {
                _hitscanShadows.RemoveAt(i);
                continue;
            }

            if (s.MapId != args.MapId)
                continue;

            var alpha = 0.22f * (1f - Math.Clamp(age / HitscanShadowLifetimeSeconds, 0f, 1f));
            handle.DrawLine(s.StartPos, s.EndPos, new Color(0f, 0f, 0f, alpha));
        }
    }
}
