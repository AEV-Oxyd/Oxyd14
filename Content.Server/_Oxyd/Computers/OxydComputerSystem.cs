using System.Linq;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.ScreenSharing;
using Content.Server.Power.Components;
using Content.Server.Power.NodeGroups;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Framework;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.APC;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Lathe;
using Content.Shared.Lock;
using Content.Shared.PDA;
using Content.Shared.Popups;
using Content.Shared.Power;
using Content.Shared.UserInterface;
using Robust.Server.GameStates;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers;

/// <summary>
/// Event raised locally on a computer entity whenever its installed hardware parts or capabilities change.
/// </summary>
[ByRefEvent]
public readonly record struct ComputerHardwareChangedEvent(EntityUid ComputerUid);

/// <summary>
/// Event raised locally on a computer and its running programs whenever the OS-level authenticated user session changes.
/// </summary>
[ByRefEvent]
public readonly record struct ComputerOsAuthChangedEvent(EntityUid ComputerUid);

/// <summary>
/// Server-only component tracking PVS overrides granted to local computer viewers
/// so swapped drives, closed programs, and disconnecting sessions are always revoked cleanly.
/// </summary>
[RegisterComponent]
public sealed partial class ComputerViewerPvsTrackingComponent : Component
{
    public Dictionary<ICommonSession, HashSet<EntityUid>> TrackedOverrides = new();
}

/// <summary>
/// Core server system managing encapsulated NTOS computers, physical hardware slot validation,
/// boot-first-.nte execution, entity-based Program BUI lifecycle, and full DeviceLink port mirroring.
/// </summary>
public sealed partial class OxydComputerSystem : EntitySystem
{
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private SharedDeviceGuidSystem _guid = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private ItemSlotsSystem _itemSlots = default!;
    [Dependency] private PvsOverrideSystem _pvsOverride = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private AccessReaderSystem _access = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private ServerRemoteScreenSystem _remoteScreen = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedIdCardSystem _idCard = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedOxydHelpers _help = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private NetworkRouterSystem _router = default!;

    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<EmbeddedComputerHostComponent> _hostQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<DeviceLinkSourceComponent> _sourceQuery = default!;
    [Dependency] private EntityQuery<DeviceLinkSinkComponent> _sinkQuery = default!;

    private static readonly ProtoId<SourcePortPrototype> PortComputerCommandSender = "ComputerCommandSender";
    private static readonly ProtoId<SinkPortPrototype> PortComputerStatusReceiver = "ComputerStatusReceiver";
    private static readonly ProtoId<SourcePortPrototype> PortMachineStatusSender = "MachineStatusSender";
    private static readonly ProtoId<SinkPortPrototype> PortMachineCommandReceiver = "MachineCommandReceiver";
    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

    private static readonly SoundPathSpecifier OsSwipeSound = new("/Audio/Machines/id_swipe.ogg");
    private static readonly string[] HostDiskSlotIds = ["disk_slot", SharedLatheSystem.diskSlot];

    [SubscribeLocalEvent]
    private void OnHostMapInit(Entity<EmbeddedComputerHostComponent> ent, ref MapInitEvent args)
    {
        EnsureComputerBoundToHost(ent, out _);
    }

    [SubscribeLocalEvent]
    private void OnHostShutdown(Entity<EmbeddedComputerHostComponent> ent, ref ComponentShutdown args)
    {
        if (ent.Comp.ComputerEntity is { } compUid && Exists(compUid))
        {
            var hostCoords = Transform(ent.Owner).Coordinates;
            foreach (var part in GetInstalledHardwareEntities(compUid))
            {
                if (TryComp<ComputerIdCardSlotModuleComponent>(part, out var reader) &&
                    reader.Mode == ComputerCardReaderMode.Slot &&
                    TryGetSlotSafe(part, reader.CardSlotId, out var slot) &&
                    slot.Item != null &&
                    _itemSlots.TryEject(part, slot, null, out var ejected, excludeUserAudio: true) &&
                    Exists(ejected.Value))
                {
                    Transform(ejected.Value).Coordinates = hostCoords;
                }
            }

            QueueDel(compUid);
        }
    }

    [SubscribeLocalEvent]
    private void OnComputerMapInit(Entity<OxydComputerComponent> ent, ref MapInitEvent args)
    {
        _container.EnsureContainer<Container>(ent.Owner, ModularComputerComponent.ContainerHardware);
        _container.EnsureContainer<Container>(ent.Owner, OxydComputerComponent.ContainerPrograms);
        _guid.GetGuid(ent.Owner);

        EnsureHardwareSlotsAndDefaults(ent.Owner, ent.Comp);
        RecalculateHardwareStats(ent.Owner, ent.Comp);
        RefreshComputerBootState(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnComputerShutdown(Entity<OxydComputerComponent> ent, ref ComponentShutdown args)
    {
        RevokeAllTrackedPvsForComputer(ent.Owner);
        ShutDownComputer(ent.Owner, ent.Comp, updateUi: false);
    }

    [SubscribeLocalEvent]
    private void OnHostPowerChanged(Entity<EmbeddedComputerHostComponent> ent, ref PowerChangedEvent args)
    {
        var powered = args.Powered || ComputeHostPowerState(ent.Owner);
        _router.NotifyHostPowerChanged(ent.Owner, ent.Comp.ComputerEntity, powered);

        if (ent.Comp.ComputerEntity is not { } compUid || !_computerQuery.TryComp(compUid, out var comp))
            return;

        ApplyComputerPowerChange(compUid, comp, powered);
    }

    [SubscribeLocalEvent]
    private void OnComputerPowerChanged(Entity<OxydComputerComponent> ent, ref PowerChangedEvent args)
    {
        ApplyComputerPowerChange(ent.Owner, ent.Comp, args.Powered);
    }

    [SubscribeLocalEvent]
    private void OnComputerFileSystemChanged(Entity<OxydComputerComponent> ent, ref FileSystemChangedEvent args)
    {
        if (_statsQuery.TryComp(ent.Owner, out var stats) &&
            stats.PrimaryDriveUid == args.DriveUid &&
            TryComp<FileSystemComponent>(args.DriveUid, out var fs))
        {
            stats.UsedStorageBytes = fs.UsedStorageBytes;
            Dirty(ent.Owner, stats);
        }

        RelayFileSystemChangedToPrograms(ent.Comp, ref args);
    }

    [SubscribeLocalEvent]
    private void OnHostFileSystemChanged(Entity<EmbeddedComputerHostComponent> ent, ref FileSystemChangedEvent args)
    {
        if (ent.Comp.ComputerEntity is not { Valid: true } compUid || !_computerQuery.TryComp(compUid, out var comp))
            return;

        // Avoid double-relaying if the drive is already inside compUid (which already received the event on its way up).
        if (TryComp<TransformComponent>(args.DriveUid, out var driveXform) && driveXform.ParentUid == compUid)
            return;

        RelayFileSystemChangedToPrograms(comp, ref args);
    }

    private void RelayFileSystemChangedToPrograms(OxydComputerComponent comp, ref FileSystemChangedEvent args)
    {
        if (comp.RunningPrograms.Count == 0)
            return;

        foreach (var progUid in comp.RunningPrograms.ToArray())
        {
            if (Exists(progUid))
                RaiseLocalEvent(progUid, ref args, broadcast: false);
        }
    }

    private bool ComputeHostPowerState(EntityUid hostUid, ApcPowerReceiverComponent? apcRecv = null)
    {
        if (apcRecv == null && !TryComp(hostUid, out apcRecv))
            return true;

        if (apcRecv.Powered || (!apcRecv.NeedsPower && !apcRecv.PowerDisabled))
            return true;

        // Machines with a PowerSwitch (such as Freezers/Heaters that start with powerDisabled: true)
        // still have an active embedded computer as long as they are in range of a powered APC.
        if (apcRecv.PowerDisabled &&
            HasComp<PowerSwitchComponent>(hostUid) &&
            apcRecv.Provider?.Net is ApcNet apcNet)
        {
            foreach (var apc in apcNet.Apcs)
            {
                if (!apc.MainBreakerEnabled || apc.TripFlag)
                    continue;

                if (apc.LastChargeState != ApcChargeState.Lack ||
                    apc.LastExternalState != ApcExternalPowerState.None ||
                    (TryComp<PowerNetworkBatteryComponent>(apc.Owner, out var netBat) &&
                     netBat.NetworkBattery.CurrentStorage > 0f))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool SyncHostPowerState(EntityUid compUid, OxydComputerComponent comp)
    {
        if (comp.HostMachine is { Valid: true } hostUid &&
            TryComp<ApcPowerReceiverComponent>(hostUid, out var apcRecv))
        {
            var powered = ComputeHostPowerState(hostUid, apcRecv);
            if (comp.IsPowered != powered)
            {
                comp.IsPowered = powered;
                Dirty(compUid, comp);
                return true;
            }
        }

        return false;
    }

    public bool IsComputerUnpowered(EntityUid compUid, OxydComputerComponent? comp = null, ComputerStatsComponent? stats = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        SyncHostPowerState(compUid, comp);
        stats ??= _statsQuery.CompOrNull(compUid);
        return comp.RequirePowerToBoot && !comp.IsPowered && (stats == null || stats.BatteryCharge <= 0f);
    }

    private void ApplyComputerPowerChange(EntityUid compUid, OxydComputerComponent comp, bool powered)
    {
        comp.IsPowered = powered;
        Dirty(compUid, comp);
        RecalculateHardwareStats(compUid, comp);

        if (!powered && IsComputerUnpowered(compUid, comp))
        {
            HandlePowerLoss(compUid, comp);
            return;
        }

        RefreshComputerBootState(compUid, comp);
    }

    private void HandlePowerLoss(EntityUid compUid, OxydComputerComponent comp)
    {
        var viewers = GetAllComputerViewers(compUid, comp);

        // Detach any remote screen viewers before shutting down and closing all computer UIs.
        _remoteScreen.DetachViewer(EntityUid.Invalid, targetComputerUid: compUid);

        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) && driveUid != null)
            _fileSystem.LogSystemActivity(driveUid.Value, "POWER", "Power lost — immediate system shutdown.", comp: fs);

        ShutDownComputer(compUid, comp, updateUi: false, manualShutdown: false);

        comp.BootState = ComputerBootState.NoPower;
        comp.IsBooted = false;
        comp.BootError = "POST ERROR 0x02: Insufficient power to boot computer.";
        Dirty(compUid, comp);

        if (_statsQuery.TryComp(compUid, out var stats))
        {
            stats.IsBooted = false;
            stats.BootError = comp.BootError;
            Dirty(compUid, stats);
        }

        _ui.CloseUis(compUid);
        foreach (var viewer in viewers)
            RevokeViewerPvsOverrides(compUid, viewer, comp);
    }

    [SubscribeLocalEvent]
    private void OnHostActivated(Entity<EmbeddedComputerHostComponent> ent, ref EmbeddedComputerHostActivatedEvent args)
    {
        if (HasComp<DataServerComponent>(ent.Owner) ||
            HasComp<NetworkRouterComponent>(ent.Owner))
        {
            _popup.PopupEntity("Direct local access unavailable — connect remotely over the network.", ent.Owner, args.User);
            return;
        }

        // Devices with a LockComponent (e.g., APCs and Air Alarms) always open their UI regardless of access,
        // displaying their locked status and gating all actions until unlocked by swiping an authorized ID card.
        if (!HasComp<LockComponent>(ent.Owner) &&
            TryComp<AccessReaderComponent>(ent.Owner, out var access) &&
            !_access.IsAllowed(args.User, ent.Owner, access))
        {
            _popup.PopupEntity(Loc.GetString("apc-component-insufficient-access"), ent.Owner, args.User);
            return;
        }

        if (!EnsureComputerBoundToHost(ent, out var compUid))
            return;

        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        if (IsComputerUnpowered(compUid, comp))
        {
            _ui.CloseUis(compUid);
            _popup.PopupEntity("No power.", ent.Owner, args.User);
            return;
        }

        var key = GetPrimaryUiKey(compUid, comp);
        if (_ui.IsUiOpen(compUid, key, args.User))
        {
            if (_remoteScreen.IsRemoteScreenAuthorized(args.User, compUid))
            {
                // Keep the computer & child program BUIs open for active remote viewers and bring
                // any locally closed (stashed) window back onto the player's screen.
                UpdateComputerDisplayUi(compUid, comp);
                _remoteScreen.HandleLocalOpenWhileViewing(compUid, key, args.User);
                return;
            }

            CloseComputerForActor(compUid, args.User, key);
            return;
        }

        OpenComputerForActor(compUid, args.User, comp);
    }

    [SubscribeLocalEvent]
    private void OnComputerUiClosed(Entity<OxydComputerComponent> ent, ref BoundUIClosedEvent args)
    {
        var key = GetPrimaryUiKey(ent.Owner, ent.Comp);
        if (!key.Equals(args.UiKey))
            return;

        if (_remoteScreen.IsRemoteScreenAuthorized(args.Actor, ent.Owner))
        {
            // Keep child program BUIs and remote stream alive if user closes a popped-out target window locally;
            // only genuinely tear down when ServerRemoteScreenSystem initiates a detach.
            if (!_remoteScreen.IsDetachingViewer(args.Actor, ent.Owner))
                _remoteScreen.HandleTargetUiClosedWhileViewing(ent.Owner, args.Actor);
            else
                CloseChildProgramUisForActor(ent.Owner, args.Actor, ent.Comp);
            return;
        }

        CloseChildProgramUisForActor(ent.Owner, args.Actor, ent.Comp);
        RevokeViewerPvsOverrides(ent.Owner, args.Actor, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnHardwareOrProgramInserted(Entity<OxydComputerComponent> ent, ref EntInsertedIntoContainerMessage args)
    {
        if (args.Container.ID == OxydComputerComponent.ContainerPrograms || ent.Comp.InitializingHardware)
            return;

        RecalculateHardwareStats(ent.Owner, ent.Comp);
        RefreshComputerBootState(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnHardwareOrProgramRemoved(Entity<OxydComputerComponent> ent, ref EntRemovedFromContainerMessage args)
    {
        if (args.Container.ID == OxydComputerComponent.ContainerPrograms)
            return;

        RecalculateHardwareStats(ent.Owner, ent.Comp);
        RefreshComputerBootState(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnComputerUserDetached(Entity<UserInterfaceUserComponent> ent, ref PlayerDetachedEvent args)
    {
        RevokeAllTrackedPvsForSession(args.Player);
        _ui.CloseUserUis<ComputerUiKey>((ent.Owner, ent.Comp));
        _ui.CloseUserUis<PdaUiKey>((ent.Owner, ent.Comp));
        _ui.CloseUserUis<ProgramUiKey>((ent.Owner, ent.Comp));
    }

    public void OnRemoteControlCut(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        if (comp.RemoteControlWireCut)
            _remoteScreen.DetachViewer(EntityUid.Invalid, targetComputerUid: compUid);

        UpdateComputerDisplayUi(compUid, comp);
        if (!IsHostLocked(compUid, comp))
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
    }

    /// <summary>
    /// Sanitizes an arbitrary label into a safe lowercase virtual filesystem filename slug.
    /// </summary>
    public static string SanitizeFileName(
        string? raw,
        string fallback = "file",
        int maxLength = 48,
        bool allowDash = true,
        bool collapseUnderscores = false)
    {
        return SharedFileSystemSystem.SanitizeFileName(raw, fallback, maxLength, allowDash, collapseUnderscores);
    }
}
