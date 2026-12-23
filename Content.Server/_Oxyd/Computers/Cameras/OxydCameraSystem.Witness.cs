using System.Linq;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Damage;
using Content.Shared.Chat;
using Content.Shared.CombatMode;
using Content.Shared.Damage.Components;
using Content.Shared.IdentityManagement;
using Content.Shared.Physics;
using Content.Shared.Throwing;
using Content.Shared.Weapons.Melee.Events;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Events;

namespace Content.Server._Oxyd.Computers.Cameras;

public sealed partial class OxydCameraSystem
{
    [SubscribeLocalEvent]
    private void OnCameraVisionStartCollide(Entity<SurveillanceCameraLogComponent> ent, ref StartCollideEvent args)
    {
        if (args.OurFixtureId != CameraVisionFixtureId)
            return;

        var other = args.OtherEntity;
        if (!IsTrackableWitnessSubject(other))
            return;

        ent.Comp.TrackedEntities.Add(other);
        EnsureComp<ActiveSeenByComponent>(other).Cameras.Add(ent.Owner);

        if (_mobStateQuery.HasComp(other) &&
            IsCameraOperational(ent.Owner) &&
            !ent.Comp.VisibleMobs.Contains(other) &&
            TryLogMobSighting(ent, other, _timing.CurTime))
        {
            ent.Comp.VisibleMobs.Add(other);
        }
    }

    [SubscribeLocalEvent]
    private void OnCameraVisionEndCollide(Entity<SurveillanceCameraLogComponent> ent, ref EndCollideEvent args)
    {
        if (args.OurFixtureId != CameraVisionFixtureId)
            return;

        var other = args.OtherEntity;
        if (HasOtherTouchingFixture(ent.Owner, args.OurFixture, other, args.OtherFixtureId))
            return;

        ent.Comp.TrackedEntities.Remove(other);
        ent.Comp.RecentSightings.Remove(other);
        if (ent.Comp.VisibleMobs.Remove(other) && _mobStateQuery.HasComp(other) && IsCameraOperational(ent.Owner))
            TryLogMobExit(ent, other);

        if (_seenByQuery.TryComp(other, out var seenBy))
        {
            seenBy.Cameras.Remove(ent.Owner);
            if (seenBy.Cameras.Count == 0 && !TerminatingOrDeleted(other))
                RemCompDeferred<ActiveSeenByComponent>(other);
        }
    }

    [SubscribeLocalEvent]
    private void OnGunShot(EntityUid uid, TransformComponent xform, ref GunShotEvent args)
    {
        var shooter = args.User;
        if (!Exists(shooter))
            return;

        var shooterName = Identity.Name(shooter, EntityManager);
        var gunName = MetaData(uid).EntityName;
        AppendWitnessLogForSubjects("WEAPON", $"{shooterName} fired {gunName}", shooter, uid);
    }

    [SubscribeLocalEvent]
    private void OnMeleeHit(EntityUid uid, TransformComponent xform, MeleeHitEvent args)
    {
        if (!Exists(args.User))
            return;

        var attackerName = Identity.Name(args.User, EntityManager);
        var weaponName = uid == args.User ? "unarmed strike" : MetaData(uid).EntityName;

        // Prefer a mob victim if present; otherwise log any valid attacked entity (door, window, machine, etc.).
        var victim = args.HitEntities.FirstOrDefault(e => Exists(e) && e != args.User && _mobStateQuery.HasComp(e));
        if (!victim.Valid)
            victim = args.HitEntities.FirstOrDefault(e => Exists(e) && e != args.User);
        if (!victim.Valid)
            victim = args.HitEntities.FirstOrDefault(e => Exists(e));

        var anchorUid = victim.Valid ? victim : args.User;
        var msg = victim.Valid
            ? $"{attackerName} attacked {Identity.Name(victim, EntityManager)} with {weaponName}"
            : $"{attackerName} swung {weaponName}";

        AppendWitnessLogForSubjects("WEAPON", msg, anchorUid, args.User, losPrimary: anchorUid, losSecondary: args.User);
    }

    [SubscribeLocalEvent]
    private void OnDisarmed(EntityUid uid, TransformComponent xform, ref DisarmedEvent args)
    {
        if (!Exists(args.Source) || !Exists(args.Target) || args.Source == args.Target)
            return;

        var sourceName = Identity.Name(args.Source, EntityManager);
        var targetName = Identity.Name(args.Target, EntityManager);
        AppendWitnessLogForSubjects("COMBAT", $"{sourceName} disarmed/shoved {targetName}", args.Target, args.Source);
    }

    [SubscribeLocalEvent]
    private void OnItemThrown(EntityUid uid, TransformComponent xform, ref ThrownEvent args)
    {
        if (args.User is not { Valid: true } thrower || !Exists(thrower) || !Exists(args.Thrown))
            return;

        var throwerName = Identity.Name(thrower, EntityManager);
        var itemName = MetaData(args.Thrown).EntityName;
        AppendWitnessLogForSubjects("THROW", $"{throwerName} threw {itemName}", thrower, args.Thrown);
    }

    [SubscribeLocalEvent]
    private void OnThrowDoHit(EntityUid uid, TransformComponent xform, ref ThrowDoHitEvent args)
    {
        if (!Exists(args.Thrown) || !Exists(args.Target))
            return;

        if (!_mobStateQuery.HasComp(args.Target) &&
            !HasComp<OxydDamageableComponent>(args.Target) &&
            !HasComp<DamageableComponent>(args.Target))
            return;

        var throwerUid = args.Component.Thrower is { Valid: true } t && Exists(t) ? t : (EntityUid?) null;
        var byStr = throwerUid != null ? $" (thrown by {Identity.Name(throwerUid.Value, EntityManager)})" : string.Empty;
        var itemName = MetaData(args.Thrown).EntityName;
        var targetName = Identity.Name(args.Target, EntityManager);
        var losSecondary = throwerUid ?? args.Thrown;

        AppendWitnessLogForSubjects("COMBAT", $"{itemName} hit {targetName}{byStr}", args.Target, losSecondary);
    }

    private bool CanCameraWitness(Entity<SurveillanceCameraLogComponent> cam, EntityUid primary, EntityUid? secondary = null)
    {
        if (!IsCameraOperational(cam.Owner))
            return false;

        if (HasCameraLineOfSight(cam, primary, secondary))
            return true;

        if (secondary is { Valid: true } sec && sec != primary && HasCameraLineOfSight(cam, sec, primary))
            return true;

        return false;
    }

    private bool HasCameraLineOfSight(Entity<SurveillanceCameraLogComponent> cam, EntityUid target, EntityUid? otherActor = null)
    {
        if (!Exists(target))
            return false;

        var camCoords = _transform.GetMapCoordinates(cam.Owner);
        var targetCoords = _transform.GetMapCoordinates(target);
        if (camCoords.MapId == MapId.Nullspace || camCoords.MapId != targetCoords.MapId)
            return false;

        return _examine.InRangeUnOccluded(
            camCoords,
            targetCoords,
            cam.Comp.WitnessRange,
            (cam.Owner, target, otherActor ?? EntityUid.Invalid, camCoords.Position, _transform),
            static (entity, state) =>
            {
                if (entity == state.Owner || entity == state.target || entity == state.Item3)
                    return true;

                // Wallmount surveillance cameras sit on or flush against their mounting wall tile;
                // ignore occluders within 0.65 tiles of the camera's own anchor while still allowing
                // intervening walls between rooms to block line of sight.
                var entPos = state._transform.GetMapCoordinates(entity).Position;
                return (entPos - state.Position).LengthSquared() <= 0.65f * 0.65f;
            });
    }

    private void EnsureCameraVisionFixture(Entity<SurveillanceCameraLogComponent> ent)
    {
        if (TerminatingOrDeleted(ent.Owner) || !_physicsQuery.TryComp(ent.Owner, out var body))
            return;

        var fixtures = EnsureComp<FixturesComponent>(ent.Owner);
        if (fixtures.Fixtures.ContainsKey(CameraVisionFixtureId))
            return;

        var range = MathF.Max(0.5f, ent.Comp.WitnessRange);
        var shape = new PhysShapeCircle(range);
        if (_fixtures.TryCreateFixture(
                ent.Owner,
                shape,
                CameraVisionFixtureId,
                density: 0f,
                hard: false,
                collisionLayer: (int) (CollisionGroup.MidImpassable |
                                       CollisionGroup.LowImpassable |
                                       CollisionGroup.HighImpassable |
                                       CollisionGroup.MobLayer |
                                       CollisionGroup.SmallMobLayer |
                                       CollisionGroup.LargeMobLayer |
                                       CollisionGroup.FlyingMobLayer),
                collisionMask: (int) (CollisionGroup.MobMask |
                                      CollisionGroup.MobLayer |
                                      CollisionGroup.SmallMobLayer |
                                      CollisionGroup.LargeMobLayer |
                                      CollisionGroup.FlyingMobLayer |
                                      CollisionGroup.ItemMask),
                body: body,
                manager: fixtures))
        {
            _physics.SetCanCollide(ent.Owner, true, manager: fixtures, body: body);
            _physics.RegenerateContacts((ent.Owner, body));
        }
    }

    private bool IsTrackableWitnessSubject(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid))
            return false;

        if (_mobStateQuery.HasComp(uid))
            return true;

        return _physicsQuery.TryComp(uid, out var body) &&
               body.BodyType != BodyType.Static &&
               !Transform(uid).Anchored;
    }

    private static bool HasOtherTouchingFixture(
        EntityUid cameraUid,
        Fixture ourFixture,
        EntityUid otherUid,
        string excludedOtherFixtureId)
    {
        foreach (var contact in ourFixture.Contacts.Values)
        {
            if (!contact.IsTouching)
                continue;

            if (contact.OtherEnt(cameraUid) != otherUid)
                continue;

            var (otherFixtureId, _) = contact.OtherFixture(cameraUid);
            if (otherFixtureId != excludedOtherFixtureId)
                return true;
        }

        return false;
    }

    private void ClearCameraTrackedEntities(Entity<SurveillanceCameraLogComponent> ent)
    {
        foreach (var subject in ent.Comp.TrackedEntities)
        {
            if (_seenByQuery.TryComp(subject, out var seenBy))
            {
                seenBy.Cameras.Remove(ent.Owner);
                if (seenBy.Cameras.Count == 0 && !TerminatingOrDeleted(subject))
                    RemCompDeferred<ActiveSeenByComponent>(subject);
            }
        }

        ent.Comp.TrackedEntities.Clear();
        ent.Comp.VisibleMobs.Clear();
    }

    private void DetachSubjectFromAllCameras(Entity<ActiveSeenByComponent> ent)
    {
        foreach (var camUid in ent.Comp.Cameras)
        {
            if (_logQuery.TryComp(camUid, out var logComp))
            {
                logComp.TrackedEntities.Remove(ent.Owner);
                logComp.VisibleMobs.Remove(ent.Owner);
                logComp.RecentSightings.Remove(ent.Owner);
            }
        }

        ent.Comp.Cameras.Clear();
    }

    private void LogTrackedSightings(Entity<SurveillanceCameraLogComponent> cam)
    {
        if (!IsCameraOperational(cam.Owner) || cam.Comp.TrackedEntities.Count == 0)
            return;

        var curTime = _timing.CurTime;
        foreach (var subject in cam.Comp.TrackedEntities.ToList())
        {
            if (!Exists(subject) || TerminatingOrDeleted(subject))
            {
                cam.Comp.TrackedEntities.Remove(subject);
                cam.Comp.VisibleMobs.Remove(subject);
                continue;
            }

            if (_mobStateQuery.HasComp(subject) &&
                !cam.Comp.VisibleMobs.Contains(subject) &&
                TryLogMobSighting(cam, subject, curTime))
            {
                cam.Comp.VisibleMobs.Add(subject);
            }
        }
    }

    private bool TryLogMobSighting(Entity<SurveillanceCameraLogComponent> cam, EntityUid mob, TimeSpan curTime)
    {
        if (cam.Comp.RecentSightings.TryGetValue(mob, out var nextAllowed) && curTime < nextAllowed)
            return false;

        if (!HasCameraLineOfSight(cam, mob))
            return false;

        cam.Comp.RecentSightings[mob] = curTime + TimeSpan.FromSeconds(MobSightingCooldownSeconds);
        AppendCameraLog(cam, "SIGHT", $"{Identity.Name(mob, EntityManager)} spotted in view.");
        return true;
    }

    private void TryLogMobExit(Entity<SurveillanceCameraLogComponent> cam, EntityUid mob)
    {
        if (!Exists(mob) || TerminatingOrDeleted(mob))
            return;

        AppendCameraLog(cam, "SIGHT", $"{Identity.Name(mob, EntityManager)} left view.");
    }

    private void AppendWitnessLogForSubjects(
        string category,
        string message,
        EntityUid primary,
        EntityUid? secondary = null,
        EntityUid? losPrimary = null,
        EntityUid? losSecondary = null)
    {
        var losA = losPrimary ?? primary;
        var losB = losSecondary ?? secondary;
        _seenByQuery.TryComp(primary, out var primarySeenBy);
        if (primarySeenBy != null)
        {
            foreach (var camUid in primarySeenBy.Cameras)
            {
                if (_logQuery.TryComp(camUid, out var logComp) && CanCameraWitness((camUid, logComp), losA, losB))
                    AppendCameraLog((camUid, logComp), category, message);
            }
        }

        if (secondary is { Valid: true } sec &&
            sec != primary &&
            _seenByQuery.TryComp(sec, out var secSeenBy))
        {
            foreach (var camUid in secSeenBy.Cameras)
            {
                if (primarySeenBy != null && primarySeenBy.Cameras.Contains(camUid))
                    continue;

                if (_logQuery.TryComp(camUid, out var logComp) && CanCameraWitness((camUid, logComp), losA, losB))
                    AppendCameraLog((camUid, logComp), category, message);
            }
        }
    }

    private string GetSpeakerVoiceName(EntityUid speaker)
    {
        if (!Exists(speaker))
            return "Unknown";

        var baseName = Identity.Name(speaker, EntityManager);
        var ev = new TransformSpeakerNameEvent(speaker, baseName);
        RaiseLocalEvent(speaker, ev);
        return string.IsNullOrWhiteSpace(ev.VoiceName) ? baseName : ev.VoiceName;
    }
}
