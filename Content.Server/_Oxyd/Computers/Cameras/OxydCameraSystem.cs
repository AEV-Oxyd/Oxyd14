using System.Linq;
using System.Numerics;
using System.Text;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.Power.Components;
using Content.Server.SurveillanceCamera;
using Content.Server.SurveillanceCamera.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.ActionBlocker;
using Content.Shared.Chat;
using Content.Shared.Clock;
using Content.Shared.CombatMode;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Damage.Components;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.Emp;
using Content.Shared.Examine;
using Content.Shared.IdentityManagement;
using Content.Shared.Interaction;
using Content.Shared.Labels.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.PDA;
using Content.Shared.Physics;
using Content.Shared.Popups;
using Content.Shared.Power;
using Content.Shared.Speech;
using Content.Shared.Speech.Components;
using Content.Shared.StationRecords;
using Content.Shared.SurveillanceCamera.Components;
using Content.Shared.Throwing;
using Content.Shared.Verbs;
using Content.Shared.Weapons.Melee.Events;
using Content.Shared.Weapons.Ranged.Systems;
using Content.Shared.Wires;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Cameras;

/// <summary>
/// Unified Oxyd Wi-Fi Surveillance Camera System:
/// 1) Connects every camera wirelessly to its closest operational <c>StationNetworkRouter</c> via <c>ChunkEntitySystem</c>.
/// 2) Manages the physical <c>CameraMicrophoneUpgrade</c> slot (behind open <c>WiresPanel</c>) to enable hearing &amp; audio logging.
/// 3) Maintains a bounded timestamped witness log ring buffer per camera (sightings, combat, weapons, tampering, speech),
///    tracked via a non-hard circle physics vision sensor (<see cref="ActiveSeenByComponent"/>) with zero per-tick scans.
/// 4) Drives <see cref="SurveillanceCameraProgramComponent"/> BUI with full camera Examine support.
/// </summary>
public sealed partial class OxydCameraSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private SharedDeviceGuidSystem _guid = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private SurveillanceCameraSystem _cameras = default!;
    [Dependency] private SurveillanceCameraMicrophoneSystem _cameraMic = default!;
    [Dependency] private FixtureSystem _fixtures = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private ExamineSystemShared _examine = default!;
    [Dependency] private ActionBlockerSystem _actionBlocker = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private ItemSlotsSystem _itemSlots = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedClockSystem _clock = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<SurveillanceCameraComponent> _cameraQuery = default!;
    [Dependency] private EntityQuery<SurveillanceCameraLogComponent> _logQuery = default!;
    [Dependency] private EntityQuery<ApcPowerReceiverComponent> _powerQuery = default!;
    [Dependency] private EntityQuery<EmpDisabledComponent> _empQuery = default!;
    [Dependency] private EntityQuery<WiresPanelComponent> _panelQuery = default!;
    [Dependency] private EntityQuery<IdCardComponent> _idCardQuery = default!;
    [Dependency] private EntityQuery<PhysicsComponent> _physicsQuery = default!;
    [Dependency] private EntityQuery<MobStateComponent> _mobStateQuery = default!;
    [Dependency] private EntityQuery<ActiveSeenByComponent> _seenByQuery = default!;

    private const float CameraWifiRange = 512f;
    private const float MobSightingCooldownSeconds = 1f;
    private const float SightCheckIntervalSeconds = 0.25f;
    private const int MaxLiveAudioLines = 12;
    private const string CameraVisionFixtureId = "oxyd-camera-vision";
    // dont duplicate in ram just use this to save up.
    public const string CameraEMPString = "#$)$@##$U%^*@sfM!@$%^KGFD!@#";

    private static readonly SoundPathSpecifier DiskDumpSound = new("/Audio/Machines/terminal_insert_disc.ogg");

    private float _sightCheckAccumulator;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<SurveillanceCameraProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnProgramBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnProgramBuiClosed);
            subs.Event<SurveillanceCameraActionMessage>(OnProgramAction);
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        _sightCheckAccumulator += frameTime;
        if (_sightCheckAccumulator < SightCheckIntervalSeconds)
            return;

        _sightCheckAccumulator = 0f;
        var curTime = _timing.CurTime;

        var query = EntityQueryEnumerator<ActiveSeenByComponent, MobStateComponent>();
        while (query.MoveNext(out var mobUid, out var seenBy, out _))
        {
            foreach (var camUid in seenBy.Cameras)
            {
                if (!_logQuery.TryComp(camUid, out var logComp))
                    continue;

                var cam = (camUid, logComp);
                if (!IsCameraOperational(camUid))
                {
                    logComp.VisibleMobs.Remove(mobUid);
                    continue;
                }

                var inSight = HasCameraLineOfSight(cam, mobUid);
                if (inSight)
                {
                    if (!logComp.VisibleMobs.Contains(mobUid) && TryLogMobSighting(cam, mobUid, curTime))
                        logComp.VisibleMobs.Add(mobUid);
                }
                else if (logComp.VisibleMobs.Remove(mobUid))
                {
                    TryLogMobExit(cam, mobUid);
                }
            }
        }
    }

    // =========================================================================
    // CAMERA LIFECYCLE, MICROPHONE UPGRADE SLOT & LOCAL DISK LOG EXTRACTION
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnCameraMapInit(Entity<SurveillanceCameraLogComponent> ent, ref MapInitEvent args)
    {
        _router.EnsureDeviceGuid(ent.Owner);
        SyncMicrophoneSlotLock(ent.Owner);
        SyncMicrophoneUpgradeState(ent);
        EnsureCameraVisionFixture(ent);
        RefreshCameraWitnessActive(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraAnchorChanged(Entity<SurveillanceCameraLogComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (TerminatingOrDeleted(ent.Owner))
            return;

        if (args.Anchored && _physicsQuery.TryComp(ent.Owner, out var body))
        {
            EnsureCameraVisionFixture(ent);
            _physics.RegenerateContacts((ent.Owner, body));
            LogTrackedSightings(ent);
        }
        else if (!args.Anchored)
        {
            ClearCameraTrackedEntities(ent);
        }
    }

    [SubscribeLocalEvent]
    private void OnCameraLogShutdown(Entity<SurveillanceCameraLogComponent> ent, ref ComponentShutdown args)
    {
        ClearCameraTrackedEntities(ent);
    }

    [SubscribeLocalEvent]
    private void OnCameraLogTerminating(Entity<SurveillanceCameraLogComponent> ent, ref EntityTerminatingEvent args)
    {
        ClearCameraTrackedEntities(ent);
    }

    [SubscribeLocalEvent]
    private void OnSeenByShutdown(Entity<ActiveSeenByComponent> ent, ref ComponentShutdown args)
    {
        DetachSubjectFromAllCameras(ent);
    }

    [SubscribeLocalEvent]
    private void OnSeenByTerminating(Entity<ActiveSeenByComponent> ent, ref EntityTerminatingEvent args)
    {
        DetachSubjectFromAllCameras(ent);
    }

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
    private void OnCameraPowerChanged(Entity<SurveillanceCameraLogComponent> ent, ref PowerChangedEvent args)
    {
        if (TerminatingOrDeleted(ent.Owner))
            return;

        AppendCameraLog(ent, "SYS", args.Powered ? "Camera power restored." : "Camera power lost.", allowWhenUnpowered: true);
        RefreshCameraWitnessActive(ent.Owner);
        RefreshOpenCameraPrograms(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraEmpPulse(Entity<SurveillanceCameraLogComponent> ent, ref EmpPulseEvent args)
    {
        AppendCameraLog(ent, "ALERT", CameraEMPString, allowWhenUnpowered: true);
        RefreshCameraWitnessActive(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraEmpRemoved(Entity<SurveillanceCameraLogComponent> ent, ref EmpDisabledRemovedEvent args)
    {
        RefreshCameraWitnessActive(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraPanelChanged(Entity<SurveillanceCameraLogComponent> ent, ref PanelChangedEvent args)
    {
        SyncMicrophoneSlotLock(ent.Owner);
        AppendCameraLog(ent, "ALERT", args.Open ? "Maintenance panel opened." : "Maintenance panel closed.");
    }

    [SubscribeLocalEvent]
    private void OnCameraItemInserted(Entity<SurveillanceCameraLogComponent> ent, ref EntInsertedIntoContainerMessage args)
    {
        if (args.Container.ID != SurveillanceCameraLogComponent.MicrophoneSlotId)
            return;

        SyncMicrophoneUpgradeState(ent);
        AppendCameraLog(ent, "SYS", "Audio microphone module installed.");
        RefreshProgramsViewingCamera(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraItemRemoved(Entity<SurveillanceCameraLogComponent> ent, ref EntRemovedFromContainerMessage args)
    {
        if (args.Container.ID != SurveillanceCameraLogComponent.MicrophoneSlotId)
            return;

        SyncMicrophoneUpgradeState(ent);
        AppendCameraLog(ent, "SYS", "Audio microphone module removed.");
        RefreshProgramsViewingCamera(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraExamined(Entity<SurveillanceCameraLogComponent> ent, ref ExaminedEvent args)
    {
        var guid = _router.EnsureDeviceGuid(ent.Owner);
        args.PushMarkup($"[color=#00D4FF]Wi-Fi GUID:[/color] {guid}");
    }

    [SubscribeLocalEvent]
    private void OnCameraInteractUsing(Entity<SurveillanceCameraLogComponent> ent, ref InteractUsingEvent args)
    {
        if (args.Handled)
            return;

        if (!HasComp<FileSystemComponent>(args.Used))
            return;

        if (TryInteractDumpCameraLogsToDisk(ent, args.User, args.Used))
            args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnCameraGetVerbs(Entity<SurveillanceCameraLogComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanInteract || !args.CanAccess || args.Using is not { } used || !HasComp<FileSystemComponent>(used))
            return;

        var user = args.User;
        args.Verbs.Add(new AlternativeVerb
        {
            Text = "Extract Camera Logs to Disk",
            Act = () => TryInteractDumpCameraLogsToDisk(ent, user, used)
        });
    }

    private bool TryInteractDumpCameraLogsToDisk(Entity<SurveillanceCameraLogComponent> ent, EntityUid user, EntityUid used)
    {
        if (!Exists(ent.Owner) || TerminatingOrDeleted(ent.Owner) ||
            !Exists(user) || TerminatingOrDeleted(user) ||
            !Exists(used) || TerminatingOrDeleted(used))
        {
            return false;
        }

        if (!_actionBlocker.CanInteract(user, ent.Owner) ||
            !_interaction.InRangeUnobstructed(user, ent.Owner))
        {
            return false;
        }

        if (!TryComp<FileSystemComponent>(used, out var diskFs))
            return false;

        if (TryDumpCameraLogsToDrive(ent, used, diskFs, out var savedPath))
        {
            _audio.PlayPvs(DiskDumpSound, ent.Owner);
            _popup.PopupEntity($"Extracted {ent.Comp.Entries.Count} camera log(s) -> {savedPath}", ent.Owner, user);
        }
        else
        {
            _popup.PopupEntity("Failed to extract camera logs: disk full or read-only.", ent.Owner, user);
        }

        return true;
    }

    [SubscribeLocalEvent]
    private void OnCameraHeardSpeech(Entity<SurveillanceCameraLogComponent> ent, ref ListenEvent args)
    {
        if (!ent.Comp.HasMicrophoneUpgrade || !IsCameraOperational(ent.Owner))
            return;

        if (args.Source == ent.Owner)
            return;

        var speaker = GetSpeakerVoiceName(args.Source);
        AppendCameraLog(ent, "AUDIO", $"{speaker}: \"{args.Message}\"");
    }

    // =========================================================================
    // WORLD WITNESS EVENT CAPTURE (PHYSICS SENSOR + LOS, ZERO LOOKUPS)
    // =========================================================================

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

        if (!_mobStateQuery.HasComp(args.Target) && !HasComp<DamageableComponent>(args.Target))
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

    public void AppendCameraLog(
        Entity<SurveillanceCameraLogComponent> cam,
        string category,
        string message,
        bool allowWhenUnpowered = false)
    {
        if (TerminatingOrDeleted(cam.Owner))
            return;

        if (!allowWhenUnpowered && !IsCameraOperational(cam.Owner))
            return;

        var cleanMsg = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrEmpty(cleanMsg))
            return;

        var byteSize = Math.Max(32, 24 + cleanMsg.Length);
        var entry = new CameraLogEntry
        {
            Timestamp = _clock.GetStationTime(),
            Category = category,
            Message = cleanMsg,
            ByteSize = byteSize
        };

        while (cam.Comp.Entries.Count > 0 && cam.Comp.UsedMemoryBytes + byteSize > cam.Comp.MaxMemoryBytes)
        {
            var oldest = cam.Comp.Entries[0];
            cam.Comp.Entries.RemoveAt(0);
            cam.Comp.UsedMemoryBytes = Math.Max(0, cam.Comp.UsedMemoryBytes - oldest.ByteSize);
            cam.Comp.DroppedEntries++;
        }

        cam.Comp.Entries.Add(entry);
        cam.Comp.UsedMemoryBytes += byteSize;
        Dirty(cam);
        RefreshProgramsViewingCamera(cam.Owner);
    }

    public bool TryDumpCameraLogsToDrive(
        Entity<SurveillanceCameraLogComponent> cam,
        EntityUid driveUid,
        FileSystemComponent fs,
        out string savedPath)
    {
        var camName = GetCameraDisplayName(cam.Owner);
        var safeSlug = SanitizeSlug(camName);
        var fileName = $"cam_{safeSlug}";
        savedPath = $"/logs/{fileName}.txt";

        var sb = new StringBuilder();
        sb.AppendLine($"=== CAMERA WITNESS LOG: {camName} [{_router.EnsureDeviceGuid(cam.Owner)}] ===");
        sb.AppendLine($"Zone: {GetCameraZone(cam.Owner)} | Mic: {(cam.Comp.HasMicrophoneUpgrade ? "INSTALLED" : "NONE")} | Memory: {cam.Comp.UsedMemoryBytes}/{cam.Comp.MaxMemoryBytes} B (Dropped: {cam.Comp.DroppedEntries})");
        sb.AppendLine();

        if (cam.Comp.Entries.Count == 0)
        {
            sb.AppendLine("(No witnessed events recorded)");
        }
        else
        {
            foreach (var e in cam.Comp.Entries)
            {
                var ts = TimeSpan.FromSeconds(Math.Truncate(e.Timestamp.TotalSeconds)).ToString(@"hh\:mm\:ss");
                sb.Append('[').Append(ts).Append("] [").Append(e.Category).Append("] ").AppendLine(e.Message);
            }
        }

        var content = sb.ToString();
        var file = new TextVirtualFile
        {
            Name = fileName,
            Extension = "txt",
            Directory = "/logs/",
            TextContent = content,
            Size = Math.Max(64, content.Length)
        };

        return _fileSystem.TryWriteFile(driveUid, file, fs);
    }

    // =========================================================================
    // WI-FI ROUTER DISCOVERY (DELEGATED TO NETWORK ROUTER CACHE)
    // =========================================================================

    public int CountCamerasForRouter(Entity<NetworkRouterComponent> router)
    {
        var coords = _transform.GetMapCoordinates(router.Owner);
        if (coords.MapId == MapId.Nullspace)
            return 0;

        var count = 0;
        foreach (var cam in _router.GetCachedDevicesForRouterWithComp<SurveillanceCameraComponent>(router, CameraWifiRange))
        {
            if (!IsCameraOperational(cam.Owner, cam.Comp))
                continue;

            var closest = _router.FindClosestRouterForDevice(cam.Owner, CameraWifiRange);
            if (closest != null && closest.Value.Owner == router.Owner)
                count++;
        }
        return count;
    }

    private List<Entity<SurveillanceCameraComponent>> GetReachableCamerasForComputer(EntityUid compUid, out Entity<NetworkRouterComponent>? router)
    {
        var result = _router.GetReachableDevicesWithComp<SurveillanceCameraComponent>(compUid, out router);
        result.Sort((a, b) => string.Compare(GetCameraDisplayName(a.Owner), GetCameraDisplayName(b.Owner), StringComparison.OrdinalIgnoreCase));
        return result;
    }

    // =========================================================================
    // SURVEILLANCE CAMERA APP (/bin/cameras.nte)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnProgramStartup(Entity<SurveillanceCameraProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateProgramUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnProgramActivated(Entity<SurveillanceCameraProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateProgramUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnProgramDeactivated(Entity<SurveillanceCameraProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        DisconnectAllCameras(ent, args.ComputerUid);
        ent.Comp.IsAuthorized = false;
        ent.Comp.AuthorizedByLabel = string.Empty;
        ent.Comp.StatusMessage = string.Empty;
        Dirty(ent);
        UpdateProgramUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnProgramTerminated(Entity<SurveillanceCameraProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        DisconnectAllCameras(ent, args.ComputerUid);
        ent.Comp.ActiveViewers.Clear();
        ent.Comp.IsAuthorized = false;
        ent.Comp.AuthorizedByLabel = string.Empty;
        ent.Comp.StatusMessage = string.Empty;
        Dirty(ent);
    }

    [SubscribeLocalEvent]
    private void OnProgramShutdown(Entity<SurveillanceCameraProgramComponent> ent, ref ComponentShutdown args)
    {
        var compUid = _programQuery.TryComp(ent.Owner, out var prog) ? prog.Computer : null;
        DisconnectAllCameras(ent, compUid);
        ent.Comp.ActiveViewers.Clear();
    }

    [SubscribeLocalEvent]
    private void OnActiveCameraViewerDetached(Entity<ActiveCameraViewerComponent> ent, ref PlayerDetachedEvent args)
    {
        var uid = ent.Owner;
        var monitorCandidates = ent.Comp.ActiveMonitors.ToList();
        foreach (var camNet in ent.Comp.ActiveCameras.ToList())
        {
            var camUid = GetEntity(camNet);
            if (Exists(camUid))
                _cameras.RemoveActiveViewerSession(camUid, args.Player, uid);
        }

        foreach (var monitorUid in monitorCandidates)
        {
            if (!TryComp<SurveillanceCameraProgramComponent>(monitorUid, out var camProg))
                continue;

            if (!camProg.ActiveViewers.Remove(uid))
                continue;

            PruneInvalidViewers(camProg);
            if (camProg.ActiveViewers.Count == 0)
            {
                var compUid = _programQuery.TryComp(monitorUid, out var prog) ? prog.Computer : null;
                DisconnectAllCameras((monitorUid, camProg), compUid);
                Dirty(monitorUid, camProg);
            }
        }
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<SurveillanceCameraProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        RevalidateActiveCamerasAuth(ent, compUid);
        Dirty(ent);
        UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCardReaderChanged(Entity<SurveillanceCameraProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        RevalidateActiveCamerasAuth(ent, compUid, cardRemoved: args.CardRemoved);
        Dirty(ent);
        UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNetworkConnectionClosed(Entity<SurveillanceCameraProgramComponent> ent, ref NetworkConnectionClosedEvent ev)
    {
        if (ev.ConnectionType != NetworkConnectionType.CameraFeed)
            return;

        var camUid = ev.PeerUid;
        if (!ent.Comp.ActiveCameraUids.Contains(camUid) && ent.Comp.ActiveCameraUid != camUid)
            return;

        var camName = Exists(camUid) ? GetCameraDisplayName(camUid) : "camera";
        DisconnectSingleCamera(ent, camUid, notifyRouter: false);
        ent.Comp.StatusMessage = $"Camera feed closed ({camName}): {ev.Reason}";
        Dirty(ent);

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    private NetworkConnectionCredentials BuildOsCameraCredentials(EntityUid compUid, out string authLabel, EntityUid? actor = null, EntityUid? progUid = null, string? description = null)
    {
        _computer.GetEffectiveSessionCredentials(compUid, out var heldTags, out var sessionLabel, includeBareMetalPassiveAcc: true);
        authLabel = heldTags.Count > 0
            ? (string.IsNullOrWhiteSpace(sessionLabel) ? "OS Auth" : $"OS Auth ({sessionLabel})")
            : string.Empty;

        return new NetworkConnectionCredentials
        {
            AccessTags = heldTags,
            Actor = actor,
            InitiatorProgramUid = progUid,
            Description = description
        };
    }

    private void RevalidateActiveCamerasAuth(Entity<SurveillanceCameraProgramComponent> ent, EntityUid compUid, bool cardRemoved = false)
    {
        var creds = BuildOsCameraCredentials(compUid, out var authLabel);
        ent.Comp.IsAuthorized = !string.IsNullOrEmpty(authLabel);
        ent.Comp.AuthorizedByLabel = authLabel;

        var disconnectedCount = 0;
        for (var i = ent.Comp.ActiveCameraUids.Count - 1; i >= 0; i--)
        {
            var camUid = ent.Comp.ActiveCameraUids[i];
            if (!Exists(camUid) || !_router.HasDeviceAccess(camUid, creds))
            {
                DisconnectSingleCamera(ent, camUid, compUid);
                disconnectedCount++;
            }
        }

        if (cardRemoved && (disconnectedCount > 0 || !ent.Comp.IsAuthorized))
        {
            ent.Comp.StatusMessage = disconnectedCount > 0
                ? $"ID card removed from slot — disconnected {disconnectedCount} unauthorized camera feed(s)."
                : "ID card removed from slot — camera authorization updated.";
        }
        else if (disconnectedCount > 0)
        {
            ent.Comp.StatusMessage = $"Credentials changed — disconnected {disconnectedCount} unauthorized camera feed(s).";
        }
    }

    [SubscribeLocalEvent]
    private void OnCameraDeactivated(Entity<SurveillanceCameraProgramComponent> ent, ref SurveillanceCameraDeactivateEvent ev)
    {
        if (!ent.Comp.ActiveCameraUids.Contains(ev.Camera) && ent.Comp.ActiveCameraUid != ev.Camera)
            return;

        var camName = Exists(ev.Camera) ? GetCameraDisplayName(ev.Camera) : "camera";
        DisconnectSingleCamera(ent, ev.Camera);
        ent.Comp.StatusMessage = $"Camera signal lost: {camName}.";
        Dirty(ent);

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCameraSpeechReceived(Entity<SurveillanceCameraProgramComponent> ent, ref SurveillanceCameraSpeechSendEvent ev)
    {
        var camUid = ev.Camera is { } c && ent.Comp.ActiveCameraUids.Contains(c)
            ? c
            : ent.Comp.ActiveCameraUid;

        if (camUid == null)
            return;

        var speaker = GetSpeakerVoiceName(ev.Speaker);
        var line = new CameraAudioLineDto(_clock.GetStationTime(), speaker, ev.Message);

        if (!ent.Comp.LiveAudioByCamera.TryGetValue(camUid.Value, out var camLines))
        {
            camLines = new List<CameraAudioLineDto>();
            ent.Comp.LiveAudioByCamera[camUid.Value] = camLines;
        }

        camLines.Add(line);
        while (camLines.Count > MaxLiveAudioLines)
            camLines.RemoveAt(0);

        if (ent.Comp.ActiveCameraUid == camUid.Value)
        {
            ent.Comp.LiveAudioFeed.Clear();
            ent.Comp.LiveAudioFeed.AddRange(camLines);
        }

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnProgramBuiOpened(Entity<SurveillanceCameraProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        ent.Comp.ActiveViewers.Add(args.Actor);
        foreach (var camUid in ent.Comp.ActiveCameraUids)
        {
            if (Exists(camUid) && IsCameraOperational(camUid))
                _cameras.AddActiveViewer(camUid, args.Actor, ent.Owner);
        }

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
        {
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
        }
    }

    private void PruneInvalidViewers(SurveillanceCameraProgramComponent comp)
    {
        comp.ActiveViewers.RemoveWhere(v => !Exists(v) || TerminatingOrDeleted(v) || !HasComp<ActorComponent>(v));
    }

    private void OnProgramBuiClosed(Entity<SurveillanceCameraProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        ent.Comp.ActiveViewers.Remove(args.Actor);
        PruneInvalidViewers(ent.Comp);

        var monitorToRemove = ent.Comp.ActiveViewers.Count == 0 ? ent.Owner : (EntityUid?) null;
        foreach (var camUid in ent.Comp.ActiveCameraUids.ToList())
        {
            if (Exists(camUid))
                _cameras.RemoveActiveViewer(camUid, args.Actor, monitorToRemove);
        }

        if (ent.Comp.ActiveViewers.Count == 0)
        {
            var compUid = _programQuery.TryComp(ent.Owner, out var prog) ? prog.Computer : null;
            DisconnectAllCameras(ent, compUid);
            Dirty(ent);
            if (compUid != null)
                UpdateProgramUi(ent.Owner, compUid.Value, ent.Comp);
        }
    }

    private void OnProgramAction(Entity<SurveillanceCameraProgramComponent> ent, ref SurveillanceCameraActionMessage msg)
    {
        var camRateKey = msg.Action switch
        {
            SurveillanceCameraAction.DownloadLogs => ComputerRateLimitSystem.KeyNetworkTransfer,
            SurveillanceCameraAction.Refresh => ComputerRateLimitSystem.KeyScan,
            _ => ComputerRateLimitSystem.KeyGeneral
        };
        if (!_rateLimit.TryConsume(msg.Actor, camRateKey))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        ent.Comp.ActiveViewers.Add(msg.Actor);

        switch (msg.Action)
        {
            case SurveillanceCameraAction.Refresh:
                ent.Comp.StatusMessage = "Camera directory refreshed.";
                break;

            case SurveillanceCameraAction.SelectZone:
                ent.Comp.SelectedZone = string.IsNullOrWhiteSpace(msg.Zone)
                    ? "All"
                    : ComputerRateLimitSystem.Clamp(msg.Zone.Trim(), 48);
                break;

            case SurveillanceCameraAction.SelectCamera:
                if (msg.CameraEntity is { } camNet && TryGetEntity(camNet, out var camUid) && Exists(camUid.Value))
                    ConnectToCamera(ent, compUid, camUid.Value, msg.Actor);
                break;

            case SurveillanceCameraAction.SelectSingleCamera:
                if (msg.CameraEntity is { } singleCamNet && TryGetEntity(singleCamNet, out var singleCamUid) && Exists(singleCamUid.Value))
                {
                    if (!ent.Comp.ActiveCameraUids.Contains(singleCamUid.Value))
                        DisconnectAllCameras(ent, compUid);
                    ConnectToCamera(ent, compUid, singleCamUid.Value, msg.Actor);
                }
                break;

            case SurveillanceCameraAction.FocusCamera:
                if (msg.CameraEntity is { } focusNet &&
                    TryGetEntity(focusNet, out var focusUid) &&
                    ent.Comp.ActiveCameraUids.Contains(focusUid.Value))
                {
                    SetFocusedCamera(ent, focusUid.Value);
                    ent.Comp.StatusMessage = $"Focused {GetCameraDisplayName(focusUid.Value)}.";
                }
                break;

            case SurveillanceCameraAction.DisconnectCamera:
                if (msg.CameraEntity is { } discNet &&
                    TryGetEntity(discNet, out var discUid) &&
                    ent.Comp.ActiveCameraUids.Contains(discUid.Value))
                {
                    var name = Exists(discUid.Value) ? GetCameraDisplayName(discUid.Value) : "camera";
                    DisconnectSingleCamera(ent, discUid.Value);
                    ent.Comp.StatusMessage = $"Closed {name} ({ent.Comp.ActiveCameraUids.Count}/{SurveillanceCameraProgramComponent.MaxActiveCameras} active).";
                }
                break;

            case SurveillanceCameraAction.Disconnect:
                DisconnectAllCameras(ent);
                ent.Comp.StatusMessage = "Disconnected from all camera feeds.";
                break;

            case SurveillanceCameraAction.DownloadLogs:
                var dlTarget = ResolveTargetCamera(ent, msg.CameraEntity);
                HandleRemoteDownloadLogs(ent, compUid, dlTarget, msg.Actor);
                break;

            case SurveillanceCameraAction.ClearLogs:
                var clrTarget = ResolveTargetCamera(ent, msg.CameraEntity);
                if (clrTarget is { } clrCam && _logQuery.TryComp(clrCam, out var clrLog))
                {
                    if (!IsCameraOperational(clrCam))
                    {
                        ent.Comp.StatusMessage = "Cannot clear logs: camera is offline.";
                        break;
                    }

                    var clrCreds = BuildOsCameraCredentials(compUid, out _, msg.Actor, ent.Owner);
                    if (!_router.AttemptConnection(
                            compUid,
                            clrCam,
                            NetworkConnectionType.Command,
                            clrCreds,
                            out _,
                            out _,
                            out var clrErr,
                            registerPersistentConnection: false))
                    {
                        ent.Comp.StatusMessage = $"Cannot clear logs: {clrErr}";
                        break;
                    }

                    clrLog.Entries.Clear();
                    clrLog.UsedMemoryBytes = 0;
                    clrLog.DroppedEntries = 0;
                    AppendCameraLog((clrCam, clrLog), "SYS", $"Witness memory cleared remotely by [{_guid.GetGuid(compUid)}].");
                    ent.Comp.StatusMessage = "Cleared camera witness memory.";
                }
                break;
        }

        Dirty(ent);
        if (msg.Action != SurveillanceCameraAction.Refresh && msg.Action != SurveillanceCameraAction.SelectZone)
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
        UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    private EntityUid? ResolveTargetCamera(Entity<SurveillanceCameraProgramComponent> ent, NetEntity? requested)
    {
        if (requested is { } net && TryGetEntity(net, out var uid) && Exists(uid.Value))
            return uid.Value;

        return ent.Comp.ActiveCameraUid;
    }

    private void ConnectToCamera(Entity<SurveillanceCameraProgramComponent> ent, EntityUid compUid, EntityUid camUid, EntityUid actor)
    {
        if (!_cameraQuery.TryComp(camUid, out var camComp) || !IsCameraOperational(camUid, camComp))
        {
            ent.Comp.StatusMessage = "Camera offline, unpowered, or EMP-disabled.";
            return;
        }

        var camName = GetCameraDisplayName(camUid);
        var creds = BuildOsCameraCredentials(compUid, out _, actor, ent.Owner, $"Camera feed: {camName}");
        if (!_router.AttemptConnection(
                compUid,
                camUid,
                NetworkConnectionType.CameraFeed,
                creds,
                out _,
                out _,
                out var connErr,
                registerPersistentConnection: true))
        {
            ent.Comp.StatusMessage = connErr;
            return;
        }

        ent.Comp.ActiveViewers.Add(actor);

        if (ent.Comp.ActiveCameraUids.Contains(camUid))
        {
            SetFocusedCamera(ent, camUid);
            foreach (var viewer in ent.Comp.ActiveViewers)
            {
                if (Exists(viewer))
                    _cameras.AddActiveViewer(camUid, viewer, ent.Owner, camComp);
            }

            ent.Comp.StatusMessage = $"Focused {camName} ({ent.Comp.ActiveCameraUids.Count}/{SurveillanceCameraProgramComponent.MaxActiveCameras} active).";
            return;
        }

        if (ent.Comp.ActiveCameraUids.Count >= SurveillanceCameraProgramComponent.MaxActiveCameras)
        {
            var clientGuidFull = _guid.GetGuid(compUid);
            var camGuidFull = _guid.GetGuid(camUid);
            _router.UnregisterActiveConnection(compUid, $"{NetworkConnectionType.CameraFeed.ToProtocolTag()}-{clientGuidFull}-{camGuidFull}");
            ent.Comp.StatusMessage = $"Camera grid full ({SurveillanceCameraProgramComponent.MaxActiveCameras}/{SurveillanceCameraProgramComponent.MaxActiveCameras}) — close a feed first.";
            return;
        }

        ent.Comp.ActiveCameraUids.Add(camUid);
        ent.Comp.ActiveCameras.Add(GetNetEntity(camUid));
        SetFocusedCamera(ent, camUid);

        foreach (var viewer in ent.Comp.ActiveViewers)
        {
            if (Exists(viewer))
                _cameras.AddActiveViewer(camUid, viewer, ent.Owner, camComp);
        }

        _computer.SetProgramDynamicCpuBonus(ent.Owner, ent.Comp.ActiveCameraUids.Count * 25f);
        ent.Comp.StatusMessage = $"Connected to {camName} ({ent.Comp.ActiveCameraUids.Count}/{SurveillanceCameraProgramComponent.MaxActiveCameras} active).";
    }

    private void SetFocusedCamera(Entity<SurveillanceCameraProgramComponent> ent, EntityUid? camUid)
    {
        ent.Comp.ActiveCameraUid = camUid;
        ent.Comp.ActiveCamera = camUid is { } valid && Exists(valid) ? GetNetEntity(valid) : null;
        ent.Comp.LiveAudioFeed.Clear();
        if (camUid is { } uid && ent.Comp.LiveAudioByCamera.TryGetValue(uid, out var lines))
            ent.Comp.LiveAudioFeed.AddRange(lines);
    }

    private void DisconnectSingleCamera(Entity<SurveillanceCameraProgramComponent> ent, EntityUid camUid, EntityUid? compUid = null, bool notifyRouter = true)
    {
        if (Exists(camUid))
            _cameras.RemoveActiveViewers(camUid, new HashSet<EntityUid>(ent.Comp.ActiveViewers), ent.Owner);

        if (notifyRouter)
        {
            var cu = compUid ?? (_programQuery.TryComp(ent.Owner, out var prog) ? prog.Computer : null);
            if (cu is { Valid: true } validComp && Exists(validComp) && Exists(camUid))
            {
                var clientGuid = _guid.GetGuid(validComp);
                var camGuid = _guid.GetGuid(camUid);
                _router.UnregisterActiveConnection(validComp, $"{NetworkConnectionType.CameraFeed.ToProtocolTag()}-{clientGuid}-{camGuid}");
            }
        }

        ent.Comp.ActiveCameraUids.Remove(camUid);
        ent.Comp.LiveAudioByCamera.Remove(camUid);
        SyncActiveCameraNetList(ent);

        if (ent.Comp.ActiveCameraUid == camUid)
        {
            var nextFocus = ent.Comp.ActiveCameraUids.Count > 0 ? ent.Comp.ActiveCameraUids[^1] : (EntityUid?) null;
            SetFocusedCamera(ent, nextFocus);
        }

        _computer.SetProgramDynamicCpuBonus(ent.Owner, ent.Comp.ActiveCameraUids.Count * 25f);
        Dirty(ent);
    }

    private void DisconnectAllCameras(Entity<SurveillanceCameraProgramComponent> ent, EntityUid? compUid = null)
    {
        var cu = compUid ?? (_programQuery.TryComp(ent.Owner, out var prog) ? prog.Computer : null);
        var clientGuid = cu is { Valid: true } validComp && Exists(validComp) ? _guid.GetGuid(validComp) : string.Empty;
        var viewersCopy = new HashSet<EntityUid>(ent.Comp.ActiveViewers);
        foreach (var oldCam in ent.Comp.ActiveCameraUids)
        {
            if (Exists(oldCam))
            {
                _cameras.RemoveActiveViewers(oldCam, viewersCopy, ent.Owner);
                if (!string.IsNullOrEmpty(clientGuid) && cu != null)
                {
                    var camGuid = _guid.GetGuid(oldCam);
                    _router.UnregisterActiveConnection(cu.Value, $"{NetworkConnectionType.CameraFeed.ToProtocolTag()}-{clientGuid}-{camGuid}");
                }
            }
        }

        ent.Comp.ActiveCameraUids.Clear();
        ent.Comp.ActiveCameras.Clear();
        ent.Comp.LiveAudioByCamera.Clear();
        SetFocusedCamera(ent, null);
        _computer.SetProgramDynamicCpuBonus(ent.Owner, 0f);
        Dirty(ent);
    }

    private void SyncActiveCameraNetList(Entity<SurveillanceCameraProgramComponent> ent)
    {
        ent.Comp.ActiveCameras.Clear();
        foreach (var uid in ent.Comp.ActiveCameraUids)
        {
            if (Exists(uid))
                ent.Comp.ActiveCameras.Add(GetNetEntity(uid));
        }
    }

    private void HandleRemoteDownloadLogs(Entity<SurveillanceCameraProgramComponent> ent, EntityUid compUid, EntityUid? targetCamUid, EntityUid actor)
    {
        if (targetCamUid is not { } camUid || !_logQuery.TryComp(camUid, out var logComp))
        {
            ent.Comp.StatusMessage = "Connect to a camera first to download its witness logs.";
            return;
        }

        if (!IsCameraOperational(camUid))
        {
            ent.Comp.StatusMessage = "Download failed: camera is offline.";
            return;
        }

        var creds = BuildOsCameraCredentials(compUid, out _, actor, ent.Owner);
        if (!_router.AttemptConnection(
                compUid,
                camUid,
                NetworkConnectionType.FileDownload,
                creds,
                out _,
                out var router,
                out var connErr,
                registerPersistentConnection: false) || router == null)
        {
            ent.Comp.StatusMessage = $"Download failed: {connErr}";
            return;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var localDrive, out _))
        {
            ent.Comp.StatusMessage = "Download failed: no local hard drive installed.";
            return;
        }

        if (_bandwidth.GetTransfersForProgram(ent.Owner).Count > 0)
        {
            ent.Comp.StatusMessage = "A camera log download is already in progress.";
            return;
        }

        var camGuid = _guid.GetGuid(camUid);
        var clientGuid = _guid.GetGuid(compUid);
        var byteSize = Math.Max(128, logComp.UsedMemoryBytes);
        var camName = GetCameraDisplayName(camUid);
        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = camGuid,
            TargetAddress = clientGuid,
            Protocol = "TCP/CAMLOG",
            PayloadSummary = $"Camera Witness Logs ({logComp.Entries.Count} entries) [{camName}]",
            ByteSize = byteSize,
            Timestamp = _timing.CurTime
        };

        var progUid = ent.Owner;
        var driveUid = localDrive.Value;
        var routerCompUid = _router.UnwrapComputerEntity(router.Value.Owner);

        _bandwidth.EnqueueRouterTransfer(router.Value, new QueuedRouterTransfer
        {
            Protocol = "TCP/CAMLOG",
            TargetPath = $"/logs/cam_{camGuid.ToLowerInvariant()}.txt",
            Description = $"Camera Logs [{camName}]",
            IsUpload = false,
            SourceCompUid = routerCompUid,
            TargetCompUid = compUid,
            InitiatorProgramUid = progUid,
            TotalBytes = byteSize,
            AllowDebugFallback = _router.IsUsingDebugFallbackRouter(router.Value),
            PacketMetadata = pkt,
            OnCompleted = _ =>
            {
                if (!Exists(progUid) || !TryComp<SurveillanceCameraProgramComponent>(progUid, out var curProg))
                    return;

                if (!Exists(camUid) || !_logQuery.TryComp(camUid, out var curLog) ||
                    !Exists(driveUid) || !TryComp<FileSystemComponent>(driveUid, out var curFs))
                {
                    curProg.StatusMessage = "Download failed: camera or local hard drive missing.";
                    UpdateProgramUi(progUid, compUid, curProg);
                    return;
                }

                if (TryDumpCameraLogsToDrive((camUid, curLog), driveUid, curFs, out var savedPath))
                    curProg.StatusMessage = $"Downloaded {curLog.Entries.Count} log(s) -> {savedPath}";
                else
                    curProg.StatusMessage = "Download failed: local hard drive full.";

                Dirty(progUid, curProg);
                UpdateProgramUi(progUid, compUid, curProg);
            },
            OnAborted = (_, reason) =>
            {
                if (!Exists(progUid) || !TryComp<SurveillanceCameraProgramComponent>(progUid, out var curProg))
                    return;

                curProg.StatusMessage = $"Log download aborted: {reason}";
                Dirty(progUid, curProg);
                UpdateProgramUi(progUid, compUid, curProg);
            }
        });

        ent.Comp.StatusMessage = $"Queued witness log download from {camName} ({byteSize} B)...";
    }

    public void UpdateProgramUi(EntityUid progUid, EntityUid compUid, SurveillanceCameraProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var online = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid);
        var hasGps = online && _dataServer.IsGpsServiceAvailable(compUid, out _);
        var routerLabel = "OFFLINE";
        var dirEntries = new List<CameraDirectoryEntryDto>();
        var zoneSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "All" };
        var creds = BuildOsCameraCredentials(compUid, out var effectiveAuthLabel);
        var anyAuthedCamera = false;

        if (online)
        {
            var cams = GetReachableCamerasForComputer(compUid, out var router);
            if (router != null)
            {
                routerLabel = $"{MetaData(router.Value.Owner).EntityName} [{_guid.GetGuid(router.Value.Owner)}]";
            }

            foreach (var cam in cams)
            {
                var zone = GetCameraZone(cam.Owner);
                zoneSet.Add(zone);
                var isOp = IsCameraOperational(cam.Owner, cam.Comp);
                var isAuthed = _router.HasDeviceAccess(cam.Owner, creds);
                if (isAuthed)
                    anyAuthedCamera = true;
                var hasLog = _logQuery.TryComp(cam.Owner, out var lc);
                var hasMic = hasLog ? lc!.HasMicrophoneUpgrade : HasComp<SurveillanceCameraMicrophoneComponent>(cam.Owner);

                NetEntity? camGridNet = null;
                var camLocalPos = Vector2.Zero;
                if (hasGps)
                {
                    var camXform = Transform(cam.Owner);
                    camGridNet = camXform.GridUid is { Valid: true } gUid ? GetNetEntity(gUid) : null;
                    camLocalPos = camXform.GridUid is { Valid: true } g2
                        ? Vector2.Transform(_transform.GetWorldPosition(camXform), _transform.GetInvWorldMatrix(g2))
                        : _transform.GetWorldPosition(camXform);
                }

                dirEntries.Add(new CameraDirectoryEntryDto(
                    GetNetEntity(cam.Owner),
                    _guid.GetGuid(cam.Owner),
                    GetCameraDisplayName(cam.Owner),
                    zone,
                    isOp,
                    hasMic,
                    hasLog ? lc!.Entries.Count : 0,
                    hasLog ? lc!.UsedMemoryBytes : 0,
                    hasLog ? lc!.MaxMemoryBytes : 4096,
                    camGridNet,
                    camLocalPos,
                    isAuthed));
            }
        }
        else if (comp.ActiveCameraUids.Count > 0 || comp.ActiveCameraUid != null)
        {
            DisconnectAllCameras((progUid, comp));
        }

        var zones = zoneSet.OrderBy(z => z == "All" ? string.Empty : z, StringComparer.OrdinalIgnoreCase).ToList();

        if (comp.ActiveCameraUid != null && !comp.ActiveCameraUids.Contains(comp.ActiveCameraUid.Value))
        {
            var fallback = comp.ActiveCameraUids.Count > 0 ? comp.ActiveCameraUids[0] : (EntityUid?) null;
            SetFocusedCamera((progUid, comp), fallback);
        }
        else if (comp.ActiveCameraUid == null && comp.ActiveCameraUids.Count > 0)
        {
            SetFocusedCamera((progUid, comp), comp.ActiveCameraUids[0]);
        }

        var activeFeeds = new List<ActiveCameraFeedDto>(comp.ActiveCameraUids.Count);
        foreach (var camUid in comp.ActiveCameraUids)
        {
            if (!Exists(camUid))
                continue;

            var hasLog = _logQuery.TryComp(camUid, out var lc);
            var hasMic = hasLog ? lc!.HasMicrophoneUpgrade : HasComp<SurveillanceCameraMicrophoneComponent>(camUid);
            var camAudio = comp.LiveAudioByCamera.TryGetValue(camUid, out var lines)
                ? new List<CameraAudioLineDto>(lines)
                : new List<CameraAudioLineDto>();

            activeFeeds.Add(new ActiveCameraFeedDto(
                GetNetEntity(camUid),
                _guid.GetGuid(camUid),
                GetCameraDisplayName(camUid),
                GetCameraZone(camUid),
                hasMic,
                hasLog ? lc!.Entries.Count : 0,
                hasLog ? lc!.UsedMemoryBytes : 0,
                hasLog ? lc!.MaxMemoryBytes : 4096,
                hasLog ? lc!.DroppedEntries : 0,
                camAudio));
        }

        NetEntity? activeNet = null;
        var activeName = string.Empty;
        var activeGuid = string.Empty;
        var activeZone = string.Empty;
        var activeHasMic = false;
        var activeUsed = 0;
        var activeMax = 4096;
        var activeDropped = 0;
        var activeLogs = new List<CameraLogEntryDto>();

        if (comp.ActiveCameraUid is { } aUid && Exists(aUid) && IsCameraOperational(aUid))
        {
            activeNet = GetNetEntity(aUid);
            activeName = GetCameraDisplayName(aUid);
            activeGuid = _guid.GetGuid(aUid);
            activeZone = GetCameraZone(aUid);
            if (_logQuery.TryComp(aUid, out var aLog))
            {
                activeHasMic = aLog.HasMicrophoneUpgrade;
                activeUsed = aLog.UsedMemoryBytes;
                activeMax = aLog.MaxMemoryBytes;
                activeDropped = aLog.DroppedEntries;
                for (var i = aLog.Entries.Count - 1; i >= 0; i--)
                {
                    var e = aLog.Entries[i];
                    activeLogs.Add(new CameraLogEntryDto(e.Timestamp, e.Category, e.Message));
                }
            }
            else
            {
                activeHasMic = HasComp<SurveillanceCameraMicrophoneComponent>(aUid);
            }
        }

        var accFiles = GetAvailableAccFilePaths(compUid, ref comp.SelectedAccFilePath);
        var anchorUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        NetEntity? stationGrid = Transform(anchorUid).GridUid is { Valid: true } anchorGridUid ? GetNetEntity(anchorGridUid) : null;
        var effectiveAuth = anyAuthedCamera || !string.IsNullOrEmpty(effectiveAuthLabel);
        comp.IsAuthorized = effectiveAuth;
        comp.AuthorizedByLabel = effectiveAuthLabel;

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new SurveillanceCameraUiState(
                online,
                routerLabel,
                comp.StatusMessage,
                comp.SelectedZone,
                activeNet,
                activeName,
                activeGuid,
                activeZone,
                activeHasMic,
                activeUsed,
                activeMax,
                activeDropped,
                zones,
                dirEntries,
                activeLogs,
                new List<CameraAudioLineDto>(comp.LiveAudioFeed),
                activeFeeds,
                SurveillanceCameraProgramComponent.MaxActiveCameras,
                effectiveAuth,
                effectiveAuthLabel,
                comp.SelectedAccFilePath,
                accFiles,
                hasGps ? stationGrid : null,
                hasGps));
        }
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private List<string> GetAvailableAccFilePaths(EntityUid compUid, ref string? selectedPath)
    {
        var paths = _computer.GetAccessibleAccFiles(compUid)
            .Select(x => x.Key)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrEmpty(selectedPath) && paths.Count > 0)
            selectedPath = paths[0];

        return paths;
    }

    private void SyncMicrophoneSlotLock(EntityUid cameraUid)
    {
        if (!_panelQuery.TryComp(cameraUid, out var panel))
            return;

        if (_itemSlots.TryGetSlot(cameraUid, SurveillanceCameraLogComponent.MicrophoneSlotId, out var slot))
            _itemSlots.SetLock(cameraUid, slot, !panel.Open);
    }

    private void SyncMicrophoneUpgradeState(Entity<SurveillanceCameraLogComponent> ent)
    {
        var hasMicSlot = _itemSlots.TryGetSlot(ent.Owner, SurveillanceCameraLogComponent.MicrophoneSlotId, out var slot);
        var hasInsertedUpgrade = hasMicSlot &&
                                 slot!.Item is { Valid: true } item &&
                                 HasComp<CameraMicrophoneUpgradeComponent>(item);

        // Preserve built-in microphones (e.g. wireless cameras that pre-declare hasMicrophoneUpgrade: true).
        if (hasMicSlot)
        {
            ent.Comp.HasMicrophoneUpgrade = hasInsertedUpgrade;
            if (hasInsertedUpgrade)
            {
                var range = TryComp<CameraMicrophoneUpgradeComponent>(slot!.Item!.Value, out var upg) ? upg.HearingRange : 10f;
                var mic = EnsureComp<SurveillanceCameraMicrophoneComponent>(ent.Owner);
                _cameraMic.SetEnabled(ent.Owner, true, mic);
                EnsureComp<ActiveListenerComponent>(ent.Owner).Range = range;
            }
            else if (TryComp<SurveillanceCameraMicrophoneComponent>(ent.Owner, out var existingMic))
            {
                _cameraMic.SetEnabled(ent.Owner, false, existingMic);
                RemCompDeferred<ActiveListenerComponent>(ent.Owner);
            }
        }
        else if (ent.Comp.HasMicrophoneUpgrade)
        {
            var mic = EnsureComp<SurveillanceCameraMicrophoneComponent>(ent.Owner);
            _cameraMic.SetEnabled(ent.Owner, true, mic);
            EnsureComp<ActiveListenerComponent>(ent.Owner).Range = mic.Range;
        }

        Dirty(ent);
    }

    private void RefreshCameraWitnessActive(EntityUid camUid)
    {
        if (!_logQuery.TryComp(camUid, out var logComp))
            return;

        if (IsCameraOperational(camUid))
        {
            EnsureCameraVisionFixture((camUid, logComp));
            LogTrackedSightings((camUid, logComp));
        }
        else
        {
            logComp.VisibleMobs.Clear();
        }
    }

    private void RefreshProgramsViewingCamera(EntityUid camUid)
    {
        var q = EntityQueryEnumerator<SurveillanceCameraProgramComponent, ProgramComponent>();
        while (q.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
                continue;

            if ((comp.ActiveCameraUid == camUid || comp.ActiveCameraUids.Contains(camUid)) &&
                prog.Computer is { } compUid)
            {
                UpdateProgramUi(progUid, compUid, comp);
            }
        }
    }

    private void RefreshOpenCameraPrograms(EntityUid camUid)
    {
        var q = EntityQueryEnumerator<SurveillanceCameraProgramComponent, ProgramComponent>();
        while (q.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
                continue;

            if ((comp.ActiveViewers.Count > 0 || comp.ActiveCameraUid == camUid || comp.ActiveCameraUids.Contains(camUid)) &&
                prog.Computer is { } compUid)
            {
                UpdateProgramUi(progUid, compUid, comp);
            }
        }
    }

    public bool IsCameraOperational(EntityUid camUid, SurveillanceCameraComponent? camComp = null)
    {
        if (TerminatingOrDeleted(camUid) || !_cameraQuery.Resolve(camUid, ref camComp, false))
            return false;

        if (!camComp.Active || _empQuery.HasComp(camUid))
            return false;

        if (_powerQuery.TryComp(camUid, out var power) && !power.Powered)
            return false;

        return true;
    }

    public string GetCameraDisplayName(EntityUid camUid)
    {
        if (TryComp<LabelComponent>(camUid, out var labelComp) &&
            !string.IsNullOrWhiteSpace(labelComp.CurrentLabel))
        {
            return labelComp.CurrentLabel;
        }

        var meta = MetaData(camUid);
        var protoName = meta.EntityPrototype?.Name;

        if (_cameraQuery.TryComp(camUid, out var cam))
        {
            var camId = cam.CameraId;
            if (!cam.UseEntityNameAsCameraId &&
                !string.IsNullOrWhiteSpace(camId) &&
                (cam.NameSet ||
                 (!string.Equals(camId, "camera", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(camId, "Unnamed", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(camId, "surveillance camera", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(camId, "security camera", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(camId, protoName, StringComparison.OrdinalIgnoreCase))))
            {
                return camId;
            }
        }

        var entityName = meta.EntityName;
        if (!string.IsNullOrWhiteSpace(entityName))
            return entityName;

        return _guid.GetGuid(camUid);
    }

    public string GetCameraZone(EntityUid camUid)
    {
        var tag = _router.GetPrimaryGroupingTag(camUid, "General");
        if (tag.StartsWith("SurveillanceCamera", StringComparison.OrdinalIgnoreCase) && tag.Length > "SurveillanceCamera".Length)
            return tag["SurveillanceCamera".Length..];

        return tag;
    }

    private static string SanitizeSlug(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
            else if (ch is ' ' or '-' or '_')
                sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "camera";
    }
}