using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.Power.Components;
using Content.Server.SurveillanceCamera;
using Content.Server.SurveillanceCamera.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.ActionBlocker;
using Content.Shared.Clock;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Emp;
using Content.Shared.Examine;
using Content.Shared.Interaction;
using Content.Shared.Mobs.Components;
using Content.Shared.Popups;
using Content.Shared.Power;
using Content.Shared.Speech;
using Content.Shared.SurveillanceCamera.Components;
using Content.Shared.Verbs;
using Content.Shared.Wires;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Cameras;

/// <summary>
/// Active-component marker placed on entities currently intersecting the non-hard vision
/// sensor fixture of one or more operational surveillance cameras.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveSeenByComponent : Component
{
    [ViewVariables]
    public HashSet<EntityUid> Cameras = new();
}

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
    [Dependency] private DeviceGuidSystem _guid = default!;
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
    [Dependency] private EntityQuery<PhysicsComponent> _physicsQuery = default!;
    [Dependency] private EntityQuery<MobStateComponent> _mobStateQuery = default!;
    [Dependency] private EntityQuery<ActiveSeenByComponent> _seenByQuery = default!;

    private const float CameraWifiRange = 512f;
    private const float MobSightingCooldownSeconds = 1f;
    private const float SightCheckIntervalSeconds = 0.25f;
    private const int MaxLiveAudioLines = 12;
    private const string CameraVisionFixtureId = "oxyd-camera-vision";

    // Reused constant string for EMP log bursts to avoid repeated allocations.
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
}
