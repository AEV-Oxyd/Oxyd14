using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Programs;
using Content.Server._Oxyd.Computers.ScreenSharing;
using Content.Server.Construction.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Disks;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.ScreenSharing;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Framework;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Computer;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.DeviceNetwork.Systems;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Content.Shared.Lathe;
using Content.Shared.Lock;
using Content.Shared.PDA;
using Content.Shared.Popups;
using Content.Shared.Power;
using Content.Shared.UserInterface;
using Content.Shared.Wires;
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
    [Dependency] private ISharedPlayerManager _player = default!;
    [Dependency] private AccessReaderSystem _access = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private DeviceNetworkSystem _deviceNet = default!;
    [Dependency] private ServerRemoteScreenSystem _remoteScreen = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedIdCardSystem _idCard = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedOxydHelpers _help = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;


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
        EntityManager.System<NetworkRouterSystem>().NotifyHostPowerChanged(ent.Owner, ent.Comp.ComputerEntity, powered);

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

    private bool ComputeHostPowerState(EntityUid hostUid, Content.Server.Power.Components.ApcPowerReceiverComponent? apcRecv = null)
    {
        if (apcRecv == null && !TryComp(hostUid, out apcRecv))
            return true;

        if (apcRecv.Powered || (!apcRecv.NeedsPower && !apcRecv.PowerDisabled))
            return true;

        // Machines with a PowerSwitch (such as Freezers/Heaters that start with powerDisabled: true)
        // still have an active embedded computer as long as they are in range of a powered APC.
        if (apcRecv.PowerDisabled &&
            HasComp<Content.Server.Power.Components.PowerSwitchComponent>(hostUid) &&
            apcRecv.Provider?.Net is Content.Server.Power.NodeGroups.ApcNet apcNet)
        {
            foreach (var apc in apcNet.Apcs)
            {
                if (!apc.MainBreakerEnabled || apc.TripFlag)
                    continue;

                if (apc.LastChargeState != Content.Shared.APC.ApcChargeState.Lack ||
                    apc.LastExternalState != Content.Shared.APC.ApcExternalPowerState.None ||
                    (TryComp<Content.Server.Power.Components.PowerNetworkBatteryComponent>(apc.Owner, out var netBat) &&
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
            TryComp<Content.Server.Power.Components.ApcPowerReceiverComponent>(hostUid, out var apcRecv))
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
        if (HasComp<Content.Shared._Oxyd.Computers.Servers.DataServerComponent>(ent.Owner) ||
            HasComp<Content.Shared._Oxyd.Computers.Network.NetworkRouterComponent>(ent.Owner))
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
    private void OnRetryBootMessage(Entity<OxydComputerComponent> ent, ref ComputerRetryBootMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (ent.Comp.IsBooted || ent.Comp.SoftwareLocked || IsHostLocked(ent.Owner, ent.Comp))
            return;

        ent.Comp.ManuallyShutDown = false;
        RecalculateHardwareStats(ent.Owner, ent.Comp);
        RefreshComputerBootState(ent.Owner, ent.Comp);
        OpenRunningProgramUisForCurrentViewers(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnUnlockWithPassword(Entity<OxydComputerComponent> ent, ref ComputerUnlockWithPasswordMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!ent.Comp.SoftwareLocked)
            return;

        var candidate = ComputerRateLimitSystem.Clamp((args.Secret ?? string.Empty).Trim(), 128);
        var matchesPassword =
            !string.IsNullOrEmpty(ent.Comp.LockPassword) &&
            string.Equals(ent.Comp.LockPassword, candidate, StringComparison.Ordinal);
        var matchesKey =
            !string.IsNullOrEmpty(ent.Comp.LockKeySecret) &&
            string.Equals(ent.Comp.LockKeySecret, candidate, StringComparison.Ordinal);

        if (matchesPassword || matchesKey)
        {
            UnlockSoftwareLock(ent.Owner, ent.Comp, matchesKey ? "Unlocked via key secret." : "Unlocked via password.");
            return;
        }

        ent.Comp.LockStatusMessage = "Authentication failed: invalid password or key.";
        Dirty(ent);
        UpdateComputerDisplayUi(ent.Owner, ent.Comp);
        SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Error, "SECURITY", args.Actor, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnUnlockWithKeyFile(Entity<OxydComputerComponent> ent, ref ComputerUnlockWithKeyFileMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!ent.Comp.SoftwareLocked)
            return;

        if (!string.IsNullOrEmpty(ent.Comp.LockKeySecret) &&
            TryFindMatchingKeyFile(ent.Owner, ent.Comp.LockKeySecret, includeLocalHdd: true, out var matchedPath))
        {
            UnlockSoftwareLock(ent.Owner, ent.Comp, $"Unlocked via key file {matchedPath}.");
            SendComputerToast(ent.Owner, $"Unlocked via key file {matchedPath}.", ComputerToastSeverity.Success, "SECURITY", args.Actor, ent.Comp);
            return;
        }

        if (ent.Comp.RequiredAccessTags.Count > 0 &&
            TryFindMatchingAccFileForLock(ent.Owner, ent.Comp, out var accPath))
        {
            UnlockSoftwareLock(ent.Owner, ent.Comp, $"Unlocked via access codes {accPath}.");
            SendComputerToast(ent.Owner, $"Unlocked via access codes {accPath}.", ComputerToastSeverity.Success, "SECURITY", args.Actor, ent.Comp);
            return;
        }

        ent.Comp.LockStatusMessage = "No matching .key or authorized .acc file found on inserted disk / drive.";
        Dirty(ent);
        UpdateComputerDisplayUi(ent.Owner, ent.Comp);
        SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Warning, "SECURITY", args.Actor, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnUnlockWithId(Entity<OxydComputerComponent> ent, ref ComputerUnlockWithIdMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!ent.Comp.SoftwareLocked)
            return;

        if (ent.Comp.RequiredAccessTags.Count == 0)
        {
            ent.Comp.LockStatusMessage = "This computer is not configured for ID access unlock.";
            Dirty(ent);
            UpdateComputerDisplayUi(ent.Owner, ent.Comp);
            SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Warning, "SECURITY", args.Actor, ent.Comp);
            return;
        }

        var cards = GetInsertedIdCards(ent.Owner);
        if (cards.Count == 0)
        {
            ent.Comp.LockStatusMessage = "No ID card inserted in computer ID slot (or swipe an ID card on a card scanner).";
            Dirty(ent);
            UpdateComputerDisplayUi(ent.Owner, ent.Comp);
            SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Warning, "SECURITY", args.Actor, ent.Comp);
            return;
        }

        foreach (var cardUid in cards)
        {
            if (TryUnlockWithCard(ent.Owner, cardUid, out _))
                return;
        }

        ent.Comp.LockStatusMessage = "Access denied: inserted ID card lacks required clearance.";
        Dirty(ent);
        UpdateComputerDisplayUi(ent.Owner, ent.Comp);
        SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Error, "SECURITY", args.Actor, ent.Comp);
    }

    public bool TryUnlockWithCard(EntityUid compUid, EntityUid cardUid, out string message)
    {
        message = string.Empty;
        if (!_computerQuery.TryComp(compUid, out var comp) || !comp.SoftwareLocked)
            return false;

        if (comp.RequiredAccessTags.Count == 0)
        {
            message = "This computer does not accept ID card unlock.";
            return false;
        }

        var cardTags = _access.FindAccessTags(cardUid);
        if (SatisfiesRequiredAccess(comp, cardTags))
        {
            var cardName = MetaData(cardUid).EntityName;
            UnlockSoftwareLock(compUid, comp, $"Unlocked via ID card ({cardName}).");
            message = $"Computer unlocked ({cardName}).";
            return true;
        }

        comp.LockStatusMessage = "Access denied: ID card lacks required access clearance.";
        Dirty(compUid, comp);
        UpdateComputerDisplayUi(compUid, comp);
        message = "Access denied: ID card lacks required clearance.";
        return false;
    }

    public bool TryFindMatchingKeyFile(EntityUid compUid, string expectedSecret, bool includeLocalHdd, out string matchedPath)
    {
        matchedPath = string.Empty;
        if (string.IsNullOrEmpty(expectedSecret))
            return false;

        // Check inserted removable disk (PDA disk slot or modular computer disk bay) first.
        if (_computerQuery.TryComp(compUid, out var comp) &&
            comp.HostMachine is { Valid: true } hostUid &&
            TryComp<PdaComponent>(hostUid, out var pda))
        {
            var pdaDisk = pda.DiskSlot.ContainerSlot != null ? pda.DiskSlot.Item : pda.ContainedDisk;
            if (pdaDisk is { Valid: true } pd && Exists(pd) && TryComp<FileSystemComponent>(pd, out var pdaDiskFs))
            {
                foreach (var kf in _fileSystem.GetFilesByType<PasswordKeyVirtualFile>(pd, pdaDiskFs))
                {
                    if (string.Equals(kf.KeySecret, expectedSecret, StringComparison.Ordinal))
                    {
                        matchedPath = kf.FullPath;
                        return true;
                    }
                }
            }
        }

        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotDiskModule, out var diskSlot) &&
            diskSlot.Item is { Valid: true } diskUid &&
            Exists(diskUid) &&
            TryComp<FileSystemComponent>(diskUid, out var diskFs))
        {
            foreach (var kf in _fileSystem.GetFilesByType<PasswordKeyVirtualFile>(diskUid, diskFs))
            {
                if (string.Equals(kf.KeySecret, expectedSecret, StringComparison.Ordinal))
                {
                    matchedPath = kf.FullPath;
                    return true;
                }
            }
        }

        if (includeLocalHdd &&
            _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) &&
            driveUid != null && fs != null)
        {
            foreach (var kf in _fileSystem.GetFilesByType<PasswordKeyVirtualFile>(driveUid.Value, fs))
            {
                if (string.Equals(kf.KeySecret, expectedSecret, StringComparison.Ordinal))
                {
                    matchedPath = kf.FullPath;
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryFindMatchingAccFileForLock(EntityUid compUid, OxydComputerComponent comp, out string matchedPath)
    {
        matchedPath = string.Empty;
        var drivesToCheck = new List<(EntityUid Uid, FileSystemComponent Fs)>();

        if (comp.HostMachine is { Valid: true } hostUid && TryComp<PdaComponent>(hostUid, out var pda))
        {
            var pdaDisk = pda.DiskSlot.ContainerSlot != null ? pda.DiskSlot.Item : pda.ContainedDisk;
            if (pdaDisk is { Valid: true } pd && Exists(pd) && TryComp<FileSystemComponent>(pd, out var pdaDiskFs))
                drivesToCheck.Add((pd, pdaDiskFs));
        }

        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotDiskModule, out var diskSlot) &&
            diskSlot.Item is { Valid: true } diskUid &&
            Exists(diskUid) &&
            TryComp<FileSystemComponent>(diskUid, out var diskFs))
        {
            drivesToCheck.Add((diskUid, diskFs));
        }

        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) && driveUid != null && fs != null)
            drivesToCheck.Add((driveUid.Value, fs));

        foreach (var (dUid, dFs) in drivesToCheck)
        {
            foreach (var acc in _fileSystem.GetFilesByType<AccessCodesVirtualFile>(dUid, dFs))
            {
                if (acc.IsEncrypted)
                    continue;

                if (SatisfiesRequiredAccess(comp, acc.AccessTags))
                {
                    matchedPath = acc.FullPath;
                    return true;
                }
            }
        }

        return false;
    }

    private static readonly ProtoId<Content.Shared.Access.AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

    /// <summary>
    /// Returns true if the computer's active BootProgram is a jailbroken OS kernel.
    /// </summary>
    public bool IsJailbrokenOs(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        return comp.BootProgram is { Valid: true } bootUid &&
               _programQuery.TryComp(bootUid, out var bootProg) &&
               bootProg.IsJailbrokenOs;
    }

    /// <summary>
    /// Returns true if remote control (SSH / remote screen / remote commands) is permitted on this computer.
    /// Jailbroken OS installations always disable all remote control.
    /// </summary>
    public bool IsRemoteControlAllowed(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (!comp.AllowRemoteControl || comp.RemoteControlWireCut || comp.PowerWireCut)
            return false;

        if (IsJailbrokenOs(compUid, comp))
            return false;

        return true;
    }

    /// <summary>
    /// Collects all available access tags from the computer's physically inserted ID cards,
    /// active OS-level authenticated session, unencrypted /keys/*.acc files (HDD and inserted disk),
    /// and optionally an explicitly swiped <see cref="IdCardComponent"/> entity.
    /// Never reads worn/unauthenticated ID cards from an actor mob.
    /// </summary>
    public HashSet<ProtoId<AccessLevelPrototype>> CollectAvailableAccessTags(
        EntityUid compUid,
        EntityUid? actor = null,
        OxydComputerComponent? comp = null)
    {
        var tags = new HashSet<ProtoId<AccessLevelPrototype>>();
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return tags;

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
            {
                foreach (var t in _access.FindAccessTags(cardUid))
                    tags.Add(t);
            }
        }

        foreach (var t in comp.OsAuthAccessTags)
            tags.Add(t);

        if (actor is { Valid: true } cardEntity && Exists(cardEntity) && HasComp<IdCardComponent>(cardEntity))
        {
            foreach (var t in _access.FindAccessTags(cardEntity))
                tags.Add(t);
        }

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out _, out var activeAcc))
        {
            foreach (var t in activeAcc.AccessTags)
                tags.Add(t);
        }
        else if (string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath))
        {
            foreach (var (_, acc) in GetAccessibleAccFiles(compUid))
            {
                foreach (var t in acc.AccessTags)
                    tags.Add(t);
            }
        }

        return tags;
    }

    /// <summary>
    /// Checks whether the computer or acting user possesses ANY tag in <paramref name="requiredTags"/>
    /// (also returning a descriptive credential source label).
    /// </summary>
    public bool HasAnyAccessTag(
        EntityUid compUid,
        EntityUid? actor,
        IEnumerable<ProtoId<AccessLevelPrototype>> requiredTags,
        out string matchedSourceLabel,
        bool includeSystemAdmin = false,
        OxydComputerComponent? comp = null)
    {
        matchedSourceLabel = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        var reqSet = new HashSet<ProtoId<AccessLevelPrototype>>(requiredTags);
        if (includeSystemAdmin)
            reqSet.Add(SystemAdminAccess);
        if (reqSet.Count == 0)
            return false;

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
            {
                var cardTags = _access.FindAccessTags(cardUid);
                if (reqSet.Any(cardTags.Contains))
                {
                    matchedSourceLabel = TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName)
                        ? idCard.FullName
                        : MetaData(cardUid).EntityName;
                    return true;
                }
            }
        }

        if (comp.OsAuthAccessTags.Count > 0 && reqSet.Any(comp.OsAuthAccessTags.Contains))
        {
            matchedSourceLabel = !string.IsNullOrWhiteSpace(comp.OsAuthLabel)
                ? $"OS Session ({comp.OsAuthLabel})"
                : "OS Session";
            return true;
        }

        if (actor is { Valid: true } cardEntity && Exists(cardEntity) && HasComp<IdCardComponent>(cardEntity))
        {
            var cardTags = _access.FindAccessTags(cardEntity);
            if (reqSet.Any(cardTags.Contains))
            {
                matchedSourceLabel = TryComp<IdCardComponent>(cardEntity, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName)
                    ? idCard.FullName
                    : MetaData(cardEntity).EntityName;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out _, out var activeAcc))
        {
            if (reqSet.Any(activeAcc.AccessTags.Contains))
            {
                matchedSourceLabel = string.IsNullOrWhiteSpace(activeAcc.OwnerName) ? activeAcc.FullPath : activeAcc.OwnerName;
                return true;
            }
            return false;
        }

        foreach (var (_, acc) in GetAccessibleAccFiles(compUid))
        {
            if (reqSet.Any(acc.AccessTags.Contains))
            {
                matchedSourceLabel = string.IsNullOrWhiteSpace(acc.OwnerName) ? acc.FullPath : acc.OwnerName;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Collects all distinct access level tags currently held by the computer's active
    /// authentication context (inserted ID card, OS auth session, actor ID card, or .acc file).
    /// </summary>
    public List<ProtoId<AccessLevelPrototype>> GetEffectiveAccessTags(
        EntityUid compUid,
        EntityUid? actor,
        OxydComputerComponent? comp = null)
    {
        var result = new List<ProtoId<AccessLevelPrototype>>();
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return result;

        var seen = new HashSet<ProtoId<AccessLevelPrototype>>();
        void AddRange(IEnumerable<ProtoId<AccessLevelPrototype>> tags)
        {
            foreach (var tag in tags)
            {
                if (seen.Add(tag))
                    result.Add(tag);
            }
        }

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
                AddRange(_access.FindAccessTags(cardUid));
        }

        if (comp.OsAuthAccessTags.Count > 0)
            AddRange(comp.OsAuthAccessTags);

        if (actor is { Valid: true } cardEntity && Exists(cardEntity) && HasComp<IdCardComponent>(cardEntity))
            AddRange(_access.FindAccessTags(cardEntity));

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out _, out var activeAcc))
        {
            AddRange(activeAcc.AccessTags);
        }
        else
        {
            foreach (var (_, acc) in GetAccessibleAccFiles(compUid))
                AddRange(acc.AccessTags);
        }

        return result;
    }

    /// <summary>
    /// Writes /sys/boot.cfg to select an installed .ntos or .nte executable as the computer's boot target
    /// and optionally triggers a clean reboot.
    /// </summary>
    public bool TrySetBootExecutable(
        EntityUid compUid,
        string executablePathOrName,
        out string message,
        bool rebootNow = true,
        OxydComputerComponent? comp = null)
    {
        message = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
        {
            message = "Computer unavailable.";
            return false;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) || driveUid == null || fs == null)
        {
            message = "No hard drive available.";
            return false;
        }

        if (!TryResolveExecutable(fs, executablePathOrName, out var resolvedPath, out var execFile, allowOs: true))
        {
            message = $"Executable not found: '{executablePathOrName}'.";
            return false;
        }

        var alwaysRunApps = _fileSystem.GetBootAlwaysRunApps(fs);
        var cfgContent = alwaysRunApps.Count > 0
            ? $"{resolvedPath}\n{string.Join('\n', alwaysRunApps)}"
            : resolvedPath;

        var cfgFile = new TextVirtualFile
        {
            Name = "boot",
            Extension = "cfg",
            Directory = "/sys/",
            TextContent = cfgContent,
            Size = Math.Max(32, cfgContent.Length)
        };

        if (!_fileSystem.TryWriteFile(driveUid.Value, cfgFile, fs))
        {
            message = "Failed to write /sys/boot.cfg (drive full or read-only).";
            return false;
        }

        _fileSystem.LogSystemActivity(driveUid.Value, "BOOT-CFG", $"Set boot executable to {resolvedPath} ({execFile.Title})");
        message = $"Boot executable set to '{resolvedPath}'.";

        if (rebootNow)
        {
            comp.ManuallyShutDown = false;
            RefreshComputerBootState(compUid, comp);
        }

        return true;
    }

    /// <summary>
    /// Returns true if the computer has any software lock credential configured
    /// (password, key-based password, or required ID access set).
    /// </summary>
    public static bool HasSoftwareLockConfigured(OxydComputerComponent comp)
    {
        return !string.IsNullOrEmpty(comp.LockPassword) ||
               !string.IsNullOrEmpty(comp.SshPassword) ||
               !string.IsNullOrEmpty(comp.LockKeySecret) ||
               comp.RequiredAccessTags.Count > 0;
    }

    /// <summary>
    /// Authenticates an OS-level user session on this computer from a swiped ID card.
    /// Read/control apps (Cameras, APC, Atmos, Station Records, Comms, Downloader) inherit these access tags
    /// without requiring the card to remain physically inserted in a slot.
    /// </summary>
    public bool AuthenticateOsSession(
        EntityUid compUid,
        EntityUid cardUid,
        EntityUid? user = null,
        OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false) || !Exists(cardUid))
            return false;

        if (comp.Template == ComputerTemplate.Pda)
            return false;

        var tags = _access.FindAccessTags(cardUid);
        comp.OsAuthAccessTags.Clear();
        foreach (var t in tags)
            comp.OsAuthAccessTags.Add(t);

        var fullName = string.Empty;
        var jobTitle = string.Empty;
        if (TryComp<IdCardComponent>(cardUid, out var idCard))
        {
            fullName = idCard.FullName ?? string.Empty;
            jobTitle = idCard.LocalizedJobTitle ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(fullName))
            fullName = MetaData(cardUid).EntityName;

        comp.OsSuppressInsertedIdCards = false;
        comp.OsAuthUserName = fullName;
        comp.OsAuthJobTitle = jobTitle;
        comp.OsAuthLabel = !string.IsNullOrWhiteSpace(jobTitle) ? $"{fullName} ({jobTitle})" : fullName;
        Dirty(compUid, comp);

        RaiseOsAuthChanged(compUid, comp);
        return true;
    }

    /// <summary>
    /// Authenticates the OS-level session from the actor's held ID/PDA, an inserted slot ID card,
    /// or the actor's worn ID card (when physically in range and the device has an ID reader/slot or is a PDA).
    /// </summary>
    public bool TryAuthenticateOsSessionFromActor(
        EntityUid compUid,
        EntityUid actor,
        out string message,
        OxydComputerComponent? comp = null)
    {
        message = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false) || !comp.IsBooted)
        {
            message = "Computer is not running.";
            return false;
        }

        var hostUid = comp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : compUid;
        if (comp.Template == ComputerTemplate.Pda)
        {
            message = "PDAs use their inserted ID card.";
            return false;
        }

        var hasReader = _statsQuery.TryComp(compUid, out var stats) && stats.HasIdSlotModule;
        if (!hasReader)
        {
            message = "No ID card reader installed.";
            _popup.PopupEntity(message, hostUid, actor);
            return false;
        }

        var inPhysicalRange = Exists(actor) &&
                              (comp.Template == ComputerTemplate.Pda || _interaction.InRangeUnobstructed(actor, hostUid));

        EntityUid? cardUid = null;

        // 1) Active held item (loose ID card or PDA containing an ID card) when in physical range.
        if (inPhysicalRange && _hands.TryGetActiveItem(actor, out var held))
        {
            if (HasComp<IdCardComponent>(held.Value))
            {
                cardUid = held.Value;
            }
            else if (TryComp<PdaComponent>(held.Value, out var heldPda) &&
                     heldPda.ContainedId is { Valid: true } pdaCard &&
                     Exists(pdaCard))
            {
                cardUid = pdaCard;
            }
        }

        // 2) Card currently inserted in this device's physical ID slot or PDA ID slot.
        if (cardUid == null && TryGetInsertedIdCard(compUid, out var insertedCard))
            cardUid = insertedCard;

        // 3) Actor's worn/carried ID card when physically in range.
        if (cardUid == null && inPhysicalRange && _idCard.TryFindIdCard(actor, out var foundCard))
            cardUid = foundCard.Owner;

        if (cardUid == null || !Exists(cardUid.Value))
        {
            message = inPhysicalRange
                ? "Hold, wear, or insert an ID card to authenticate."
                : "No ID card inserted in remote device.";
            _popup.PopupEntity(message, hostUid, actor);
            return false;
        }

        if (!AuthenticateOsSession(compUid, cardUid.Value, actor, comp))
        {
            message = "Unable to read ID card.";
            return false;
        }

        _audio.PlayPvs(OsSwipeSound, hostUid);
        message = $"Authenticated: {comp.OsAuthLabel}";
        _popup.PopupEntity(message, hostUid, actor);
        return true;
    }

    /// <summary>
    /// Clears any active OS-level user authentication session on this computer (swiped ID and selected .acc).
    /// As long as an ID card is still physically in a slot, the computer will not log out.
    /// </summary>
    public bool ClearOsSession(EntityUid compUid, OxydComputerComponent? comp = null, bool suppressInsertedCards = false)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (GetInsertedIdCards(compUid).Count > 0)
        {
            if (comp.OsSuppressInsertedIdCards)
            {
                comp.OsSuppressInsertedIdCards = false;
                Dirty(compUid, comp);
                RaiseOsAuthChanged(compUid, comp);
            }

            return false;
        }

        var hadSession = !string.IsNullOrEmpty(comp.OsAuthLabel) ||
                         comp.OsAuthAccessTags.Count > 0 ||
                         !string.IsNullOrEmpty(comp.OsActiveAccFilePath) ||
                         comp.OsSuppressInsertedIdCards ||
                         comp.AuthenticatedRemoteServerGuids.Count > 0;
        if (!hadSession)
            return true;

        comp.OsAuthUserName = string.Empty;
        comp.OsAuthJobTitle = string.Empty;
        comp.OsAuthLabel = string.Empty;
        comp.OsAuthAccessTags.Clear();
        comp.OsActiveAccFilePath = null;
        comp.OsSuppressInsertedIdCards = false;
        comp.AuthenticatedRemoteServerGuids.Clear();
        Dirty(compUid, comp);

        RaiseOsAuthChanged(compUid, comp);
        return true;
    }

    /// <summary>
    /// Logs out the OS-level user authentication session. If any ID card is physically inserted
    /// in a slot, attempts to eject it into the user's hands first; as long as an ID card remains
    /// physically in a slot, the session will not log out.
    /// </summary>
    public bool TryLogoutOsSession(
        EntityUid compUid,
        EntityUid? actor,
        out string message,
        OxydComputerComponent? comp = null)
    {
        message = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
        {
            message = "Computer unavailable.";
            return false;
        }

        if (comp.Template == ComputerTemplate.Pda)
        {
            message = "PDAs use their inserted ID card.";
            return false;
        }

        var insertedBefore = GetInsertedIdCards(compUid);
        var ejectedCount = 0;
        if (insertedBefore.Count > 0)
            TryEjectInsertedIdCards(compUid, actor, out ejectedCount, comp);

        if (GetInsertedIdCards(compUid).Count > 0)
        {
            message = "Cannot log out while an ID card is still inserted.";
            return false;
        }

        ClearOsSession(compUid, comp);
        message = ejectedCount > 0
            ? "Ejected ID card and logged out."
            : "OS session logged out.";
        return true;
    }

    private bool IsUserPhysicallyNearHost(EntityUid compUid, EntityUid? hostUid, EntityUid user)
    {
        var anchor = hostUid is { Valid: true } h && Exists(h) ? h : compUid;
        var current = anchor;
        while (_container.TryGetContainingContainer((current, null), out var container))
        {
            if (container.Owner == user)
                return true;
            current = container.Owner;
        }

        return _interaction.InRangeUnobstructed(user, current);
    }

    public bool TryEjectInsertedIdCards(
        EntityUid compUid,
        EntityUid? actor,
        out int ejectedCount,
        OxydComputerComponent? comp = null)
    {
        ejectedCount = 0;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (actor is not { Valid: true } user || !Exists(user))
            return GetInsertedIdCards(compUid).Count == 0;

        if (!IsUserPhysicallyNearHost(compUid, comp.HostMachine, user))
            return GetInsertedIdCards(compUid).Count == 0;

        if (comp.HostMachine is { } hostUid && Exists(hostUid))
        {
            if (TryComp<PdaComponent>(hostUid, out var pda) &&
                pda.IdSlot.ContainerSlot != null &&
                pda.IdSlot.Item is { Valid: true } pdaCard &&
                Exists(pdaCard) &&
                HasComp<IdCardComponent>(pdaCard) &&
                _itemSlots.TryEjectToHands(hostUid, pda.IdSlot, user))
            {
                ejectedCount++;
            }

            if (TryComp<ItemSlotsComponent>(hostUid, out var hostSlots))
            {
                foreach (var slot in hostSlots.Slots.Values)
                {
                    if (slot.Item is { Valid: true } sId &&
                        Exists(sId) &&
                        HasComp<IdCardComponent>(sId) &&
                        _itemSlots.TryEjectToHands(hostUid, slot, user))
                    {
                        ejectedCount++;
                    }
                }
            }
        }

        var orderedParts = new List<EntityUid>();
        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotIdModule, out var idMod1) && idMod1.Item is { Valid: true } p1)
            orderedParts.Add(p1);
        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotIdModuleSecondary, out var idMod2) && idMod2.Item is { Valid: true } p2)
            orderedParts.Add(p2);
        foreach (var extra in GetInstalledHardwareEntities(compUid).OrderBy(e => e.Id))
        {
            if (!orderedParts.Contains(extra))
                orderedParts.Add(extra);
        }

        foreach (var part in orderedParts)
        {
            if (TryComp<ComputerIdCardSlotModuleComponent>(part, out var reader) &&
                reader.Mode == ComputerCardReaderMode.Slot &&
                TryGetSlotSafe(part, reader.CardSlotId, out var cardSlot) &&
                cardSlot.Item is { Valid: true } slotCard &&
                Exists(slotCard) &&
                HasComp<IdCardComponent>(slotCard) &&
                _itemSlots.TryEjectToHands(part, cardSlot, user))
            {
                ejectedCount++;
            }
        }

        return GetInsertedIdCards(compUid).Count == 0;
    }

    public bool TrySelectOsAccFile(EntityUid compUid, string? pathOrKey, out string message, OxydComputerComponent? comp = null)
    {
        message = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
        {
            message = "Computer unavailable.";
            return false;
        }

        if (comp.Template == ComputerTemplate.Pda)
        {
            message = "PDAs use their inserted ID card.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(pathOrKey))
        {
            if (comp.OsActiveAccFilePath == null)
                return true;

            comp.OsActiveAccFilePath = null;
            Dirty(compUid, comp);
            RaiseOsAuthChanged(compUid, comp);
            message = "Cleared .acc session credential.";
            return true;
        }

        if (!TryResolveAccFile(compUid, pathOrKey, out var resolvedKey, out var accFile))
        {
            message = $"Valid unencrypted .acc file not found: '{pathOrKey}'.";
            return false;
        }

        comp.OsActiveAccFilePath = resolvedKey;
        comp.OsSuppressInsertedIdCards = false;
        Dirty(compUid, comp);
        RaiseOsAuthChanged(compUid, comp);

        var holder = string.IsNullOrWhiteSpace(accFile.OwnerName) ? resolvedKey : accFile.OwnerName;
        message = $"Loaded credentials from {holder} ({resolvedKey}).";
        return true;
    }

    public bool SetOsSessionFromCredentials(
        EntityUid compUid,
        IEnumerable<ProtoId<AccessLevelPrototype>> tags,
        string userName,
        string jobTitle,
        string label,
        OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (comp.Template == ComputerTemplate.Pda)
            return false;

        comp.OsAuthAccessTags.Clear();
        foreach (var tag in tags)
            comp.OsAuthAccessTags.Add(tag);

        comp.OsAuthUserName = userName ?? string.Empty;
        comp.OsAuthJobTitle = jobTitle ?? string.Empty;
        comp.OsAuthLabel = label ?? string.Empty;
        comp.OsSuppressInsertedIdCards = false;
        Dirty(compUid, comp);

        RaiseOsAuthChanged(compUid, comp);
        return true;
    }

    public string GetEffectiveOsAuthDisplayLabel(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return string.Empty;

        if (!string.IsNullOrWhiteSpace(comp.OsAuthLabel))
            return comp.OsAuthLabel;

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out var key, out var acc))
        {
            return string.IsNullOrWhiteSpace(acc.OwnerName) ? key : $"{acc.OwnerName} (.acc)";
        }

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
            {
                if (TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName))
                {
                    return !string.IsNullOrWhiteSpace(idCard.LocalizedJobTitle)
                        ? $"{idCard.FullName} ({idCard.LocalizedJobTitle})"
                        : idCard.FullName;
                }

                var name = MetaData(cardUid).EntityName;
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }

        return string.Empty;
    }

    public void GetEffectiveSessionCredentials(
        EntityUid compUid,
        out HashSet<ProtoId<AccessLevelPrototype>> tags,
        out string label,
        bool includeBareMetalPassiveAcc = true,
        OxydComputerComponent? comp = null)
    {
        tags = new HashSet<ProtoId<AccessLevelPrototype>>();
        label = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        var labelParts = new List<string>();

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
            {
                foreach (var t in _access.FindAccessTags(cardUid))
                    tags.Add(t);

                var cardName = TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName)
                    ? idCard.FullName
                    : MetaData(cardUid).EntityName;
                if (!string.IsNullOrWhiteSpace(cardName))
                    labelParts.Add(cardName);
            }
        }

        if (comp.Template == ComputerTemplate.Pda)
        {
            label = string.Join(", ", labelParts.Distinct());
            return;
        }

        if (comp.OsAuthAccessTags.Count > 0)
        {
            foreach (var t in comp.OsAuthAccessTags)
                tags.Add(t);

            if (!string.IsNullOrWhiteSpace(comp.OsAuthLabel))
                labelParts.Add(comp.OsAuthLabel);
        }

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out var accKey, out var activeAcc))
        {
            foreach (var t in activeAcc.AccessTags)
                tags.Add(t);

            labelParts.Add(string.IsNullOrWhiteSpace(activeAcc.OwnerName) ? accKey : activeAcc.OwnerName);
        }
        else if (includeBareMetalPassiveAcc &&
                 !(comp.BootProgram is { Valid: true } bootUid &&
                   _programQuery.TryComp(bootUid, out var bootProg) &&
                   bootProg.IsOperatingSystem))
        {
            foreach (var (key, acc) in GetAccessibleAccFiles(compUid))
            {
                foreach (var t in acc.AccessTags)
                    tags.Add(t);
                labelParts.Add(string.IsNullOrWhiteSpace(acc.OwnerName) ? key : acc.OwnerName);
            }
        }

        label = string.Join(", ", labelParts.Distinct());
    }

    public bool CheckProgramAccess(
        EntityUid compUid,
        IEnumerable<ProtoId<AccessLevelPrototype>> requiredAnyTags,
        out string authorizedByLabel,
        bool includeSystemAdmin = true,
        OxydComputerComponent? comp = null)
    {
        authorizedByLabel = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        GetEffectiveSessionCredentials(compUid, out var heldTags, out authorizedByLabel, includeBareMetalPassiveAcc: true, comp);
        if (heldTags.Count == 0)
            return false;

        if (includeSystemAdmin && heldTags.Contains(SystemAdminAccess))
            return true;

        foreach (var req in requiredAnyTags)
        {
            if (heldTags.Contains(req))
                return true;
        }

        authorizedByLabel = string.Empty;
        return false;
    }

    public bool CheckProgramTargetAccess(
        EntityUid compUid,
        EntityUid targetDevice,
        out string authorizedByLabel,
        bool includeSystemAdmin = true,
        OxydComputerComponent? comp = null)
    {
        authorizedByLabel = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false) || !Exists(targetDevice))
            return false;

        if (!TryComp<AccessReaderComponent>(targetDevice, out var reader) || !reader.Enabled)
        {
            authorizedByLabel = "Unrestricted";
            return true;
        }

        GetEffectiveSessionCredentials(compUid, out var heldTags, out authorizedByLabel, includeBareMetalPassiveAcc: true, comp);
        if (heldTags.Count == 0)
            return false;

        if (includeSystemAdmin && heldTags.Contains(SystemAdminAccess))
            return true;

        if (_access.AreAccessTagsAllowed(heldTags, reader))
            return true;

        authorizedByLabel = string.Empty;
        return false;
    }

    private void ClearCardBackedOsSessionAuth(EntityUid compUid, OxydComputerComponent comp)
    {
        if (IsJailbrokenOs(compUid))
            return;

        if (comp.OsAuthAccessTags.Count == 0 && string.IsNullOrEmpty(comp.OsAuthLabel))
            return;

        var remainingCards = GetInsertedIdCards(compUid);
        if (remainingCards.Count == 0)
        {
            comp.OsAuthAccessTags.Clear();
            comp.OsAuthLabel = string.Empty;
            comp.OsAuthUserName = string.Empty;
            comp.OsAuthJobTitle = string.Empty;
            Dirty(compUid, comp);
            return;
        }

        // Rebuild card-sourced session tags from whatever card(s) remain inserted.
        comp.OsAuthAccessTags.Clear();
        var names = new List<string>();
        foreach (var cardUid in remainingCards)
        {
            foreach (var t in _access.FindAccessTags(cardUid))
                comp.OsAuthAccessTags.Add(t);

            var name = TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName)
                ? idCard.FullName
                : MetaData(cardUid).EntityName;
            if (!string.IsNullOrWhiteSpace(name))
                names.Add(name);
        }

        comp.OsAuthLabel = string.Join(", ", names.Distinct());
        Dirty(compUid, comp);
    }

    [SubscribeLocalEvent]
    private void OnCardReaderChanged(Entity<OxydComputerComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        if (ent.Comp.OsSuppressInsertedIdCards)
        {
            ent.Comp.OsSuppressInsertedIdCards = false;
            Dirty(ent);
        }

        if (args.CardRemoved)
            ClearCardBackedOsSessionAuth(ent.Owner, ent.Comp);

        RaiseOsAuthChanged(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnHostLockToggled(Entity<EmbeddedComputerHostComponent> ent, ref LockToggledEvent args)
    {
        if (ent.Comp.ComputerEntity is not { } compUid || !_computerQuery.TryComp(compUid, out var comp))
            return;

        if (args.Locked)
        {
            ClearOsSession(compUid, comp, suppressInsertedCards: false);
            foreach (var progUid in comp.RunningPrograms.ToList())
            {
                if (Exists(progUid))
                    _ui.CloseUis(progUid);

                if (progUid == comp.BootProgram || !Exists(progUid))
                    continue;

                var deactEv = new ProgramDeactivatedEvent(compUid, progUid);
                RaiseLocalEvent(progUid, ref deactEv);
            }
        }
        else if (!comp.SoftwareLocked)
        {
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
        }

        UpdateComputerDisplayUi(compUid, comp);
        RaiseOsAuthChanged(compUid, comp);
    }

    [SubscribeLocalEvent]
    private void OnHostContainerChanged(Entity<EmbeddedComputerHostComponent> ent, ref EntInsertedIntoContainerMessage args)
    {
        HandleHostSlotChanged(ent, args.Container.ID, args.Entity, removed: false);
    }

    [SubscribeLocalEvent]
    private void OnHostContainerRemoved(Entity<EmbeddedComputerHostComponent> ent, ref EntRemovedFromContainerMessage args)
    {
        HandleHostSlotChanged(ent, args.Container.ID, args.Entity, removed: true);
    }

    private void HandleHostSlotChanged(Entity<EmbeddedComputerHostComponent> ent, string containerId, EntityUid item, bool removed)
    {
        if (containerId == EmbeddedComputerHostComponent.ContainerBoard ||
            ent.Comp.ComputerEntity is not { Valid: true } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        if (HasComp<IdCardComponent>(item))
        {
            comp.OsSuppressInsertedIdCards = false;
            Dirty(compUid, comp);

            if (removed)
                ClearCardBackedOsSessionAuth(compUid, comp);

            RaiseOsAuthChanged(compUid, comp);

            var readerEv = new ComputerCardReaderChangedEvent(compUid, removed);
            RelayEvent(compUid, ref readerEv);
        }
        else if (HasComp<DiskComponent>(item) || HasComp<FileSystemComponent>(item))
        {
            RaiseOsAuthChanged(compUid, comp);
        }
    }

    [SubscribeLocalEvent]
    private void OnComputerUserDetached(Entity<UserInterfaceUserComponent> ent, ref PlayerDetachedEvent args)
    {
        RevokeAllTrackedPvsForSession(args.Player);
        _ui.CloseUserUis<ComputerUiKey>((ent.Owner, ent.Comp));
        _ui.CloseUserUis<PdaUiKey>((ent.Owner, ent.Comp));
        _ui.CloseUserUis<ProgramUiKey>((ent.Owner, ent.Comp));
    }

    /// <summary>
    /// Relays an event from a computer or any of its installed hardware modules through the OS and
    /// optionally to running programs and/or higher up the hierarchy chain (host machine / parent computer).
    /// The boot OS receives an <see cref="OsRelayEventIntercept{TEvent}"/> first so it may decide whether
    /// to forward the event to child programs or escalate it upward.
    /// </summary>
    public void RelayEvent<TEvent>(
        EntityUid hardwareOrCompUid,
        ref TEvent ev,
        bool relayToPrograms = true,
        bool relayToParent = false)
        where TEvent : notnull
    {
        EntityUid compUid;
        OxydComputerComponent? comp;
        if (_computerQuery.TryComp(hardwareOrCompUid, out comp))
        {
            compUid = hardwareOrCompUid;
        }
        else if (GetComputerOfHardware(hardwareOrCompUid, out var resolved) && resolved != null)
        {
            compUid = resolved.Value.Owner;
            comp = resolved.Value.Comp;
        }
        else
        {
            var parent = Transform(hardwareOrCompUid).ParentUid;
            if (!parent.IsValid() || !_computerQuery.TryComp(parent, out comp))
                return;
            compUid = parent;
        }

        RaiseLocalEvent(compUid, ref ev);

        var forwardPrograms = relayToPrograms;
        var forwardParent = relayToParent;
        if (comp.BootProgram is { Valid: true } bootProg && Exists(bootProg))
        {
            var intercept = new OsRelayEventIntercept<TEvent>(compUid, ev, forwardPrograms, forwardParent);
            RaiseLocalEvent(bootProg, ref intercept);
            ev = intercept.Event;
            forwardPrograms = intercept.RelayToPrograms;
            forwardParent = intercept.RelayToParent;
        }

        if (forwardPrograms)
        {
            var notified = new HashSet<EntityUid>();
            if (comp.BootProgram is { Valid: true } bootUid && Exists(bootUid) && notified.Add(bootUid))
                RaiseLocalEvent(bootUid, ref ev);

            foreach (var progUid in comp.RunningPrograms.ToList())
            {
                if (Exists(progUid) && !TerminatingOrDeleted(progUid) && notified.Add(progUid))
                    RaiseLocalEvent(progUid, ref ev);
            }
        }

        if (forwardParent && comp.HostMachine is { Valid: true } hostUid && Exists(hostUid))
        {
            RaiseLocalEvent(hostUid, ref ev);
            if (GetComputerOfHardware(hostUid, out var parentComp) &&
                parentComp != null &&
                parentComp.Value.Owner != compUid)
            {
                RelayEvent(parentComp.Value.Owner, ref ev, relayToPrograms, relayToParent: true);
            }
        }
    }

    private void RaiseOsAuthChanged(EntityUid compUid, OxydComputerComponent comp)
    {
        var ev = new ComputerOsAuthChangedEvent(compUid);
        RelayEvent(compUid, ref ev);
    }

    /// <summary>
    /// Engages the computer's software lock and advances <see cref="OxydComputerComponent.LockEpoch"/>
    /// so any previously opened remote SSH sessions must re-authenticate.
    /// </summary>
    public void EngageSoftwareLock(EntityUid compUid, OxydComputerComponent comp)
    {
        comp.SoftwareLocked = true;
        comp.LockStatusMessage = string.Empty;
        comp.LockEpoch++;
        Dirty(compUid, comp);

        ClearOsSession(compUid, comp);

        foreach (var progUid in comp.RunningPrograms.ToList())
        {
            if (Exists(progUid))
                _ui.CloseUis(progUid);

            if (progUid == comp.BootProgram || !Exists(progUid))
                continue;

            var deactEv = new ProgramDeactivatedEvent(compUid, progUid);
            RaiseLocalEvent(progUid, ref deactEv);
        }
    }

    public static bool SatisfiesRequiredAccess(OxydComputerComponent comp, ICollection<ProtoId<Content.Shared.Access.AccessLevelPrototype>> heldTags)
    {
        if (comp.RequiredAccessTags.Count == 0)
            return false;

        if (comp.LockRequiresAllAccess)
            return comp.RequiredAccessTags.All(req => heldTags.Contains(req));

        return comp.RequiredAccessTags.Any(req => heldTags.Contains(req));
    }

    private void UnlockSoftwareLock(EntityUid compUid, OxydComputerComponent comp, string logReason)
    {
        comp.SoftwareLocked = false;
        comp.LockStatusMessage = string.Empty;
        Dirty(compUid, comp);

        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) && driveUid != null)
            _fileSystem.LogSystemActivity(driveUid.Value, "SEC-LOCK", logReason, comp: fs);

        UpdateComputerDisplayUi(compUid, comp);
        if (!IsHostLocked(compUid, comp))
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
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
    private void OnHostPacketReceived(Entity<EmbeddedComputerHostComponent> ent, ref SignalReceivedEvent<ComputerPacket> args)
    {
        if (ent.Comp.ComputerEntity is { } compUid)
            RelayDeviceLinkToPrograms(compUid, ent.Owner, args.Port, args.Trigger, null, args.Data, null);
    }

    [SubscribeLocalEvent]
    private void OnHostDeviceLinkPayloadReceived(Entity<EmbeddedComputerHostComponent> ent, ref SignalReceivedEvent<ComputerDeviceLinkPayload> args)
    {
        if (ent.Comp.ComputerEntity is { } compUid)
            RelayDeviceLinkToPrograms(compUid, ent.Owner, args.Port, args.Trigger, args.Data, null, null);
    }

    [SubscribeLocalEvent]
    private void OnHostBoolSignalReceived(Entity<EmbeddedComputerHostComponent> ent, ref SignalReceivedEvent args)
    {
        if (ent.Comp.ComputerEntity is { } compUid)
            RelayDeviceLinkToPrograms(compUid, ent.Owner, args.Port, args.Trigger, null, null, true);
    }

    [SubscribeLocalEvent]
    private void OnComputerPacketReceived(Entity<OxydComputerComponent> ent, ref SignalReceivedEvent<ComputerPacket> args)
    {
        RelayDeviceLinkToPrograms(ent.Owner, ent.Owner, args.Port, args.Trigger, null, args.Data, null);
    }

    [SubscribeLocalEvent]
    private void OnComputerDeviceLinkPayloadReceived(Entity<OxydComputerComponent> ent, ref SignalReceivedEvent<ComputerDeviceLinkPayload> args)
    {
        RelayDeviceLinkToPrograms(ent.Owner, ent.Owner, args.Port, args.Trigger, args.Data, null, null);
    }

    [SubscribeLocalEvent]
    private void OnComputerBoolSignalReceived(Entity<OxydComputerComponent> ent, ref SignalReceivedEvent args)
    {
        RelayDeviceLinkToPrograms(ent.Owner, ent.Owner, args.Port, args.Trigger, null, null, true);
    }

    public Enum GetPrimaryUiKey(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (_computerQuery.Resolve(compUid, ref comp, false) && comp.Template == ComputerTemplate.Pda && _ui.HasUi(compUid, PdaUiKey.Key))
            return PdaUiKey.Key;

        if (_ui.HasUi(compUid, ComputerUiKey.Key))
            return ComputerUiKey.Key;

        return _ui.HasUi(compUid, PdaUiKey.Key) ? PdaUiKey.Key : ComputerUiKey.Key;
    }

    public bool EnsureComputerBoundToHost(Entity<EmbeddedComputerHostComponent> host, out EntityUid compUid)
    {
        if (host.Comp.ComputerEntity is { } existing && Exists(existing))
        {
            compUid = existing;
            if (_computerQuery.TryComp(existing, out var existingComp) && SyncHostPowerState(existing, existingComp))
            {
                RecalculateHardwareStats(existing, existingComp);
                RefreshComputerBootState(existing, existingComp);
            }
            return true;
        }

        // Guard against re-entrant binding on the host component (e.g. remote APC discovery while booting).
        if (host.Comp.BindingInProgress)
        {
            compUid = default;
            return false;
        }

        host.Comp.BindingInProgress = true;
        try
        {
            var slot = _container.EnsureContainer<ContainerSlot>(host.Owner, EmbeddedComputerHostComponent.ContainerBoard);
            if (slot.ContainedEntity is { } contained && Exists(contained))
            {
                compUid = contained;
            }
            else
            {
                compUid = Spawn(host.Comp.ComputerPrototype, Transform(host.Owner).Coordinates);
                _container.Insert(compUid, slot);
            }

        host.Comp.ComputerEntity = compUid;
        Dirty(host.Owner, host.Comp);

        if (_computerQuery.TryComp(compUid, out var comp))
        {
            comp.HostMachine = host.Owner;
            comp.HostTitle = host.Comp.Title;
            comp.HostSubtitle = host.Comp.Subtitle;
            comp.BorderColor = host.Comp.BorderColor;
            comp.AccentHColor = host.Comp.AccentHColor;
            comp.AccentVColor = host.Comp.AccentVColor;
            comp.DockInViewport = ShouldDockInViewport(compUid, comp);

            if (!string.IsNullOrEmpty(host.Comp.EmbeddedDefaultAppPath))
                comp.EmbeddedDefaultAppPath = host.Comp.EmbeddedDefaultAppPath;

            if (host.Comp.EmbeddedStartupApps.Count > 0)
                comp.EmbeddedStartupApps = new List<string>(host.Comp.EmbeddedStartupApps);

            if (!string.IsNullOrEmpty(host.Comp.NetworkSsid))
                comp.NetworkSsid = host.Comp.NetworkSsid;

            if (!string.IsNullOrEmpty(host.Comp.NetworkPassword))
                comp.NetworkPassword = host.Comp.NetworkPassword;

            if (host.Comp.DefaultHardware.Count > 0)
            {
                ClearHardwareParts(compUid, comp);
                comp.DefaultHardware = new List<EntProtoId>(host.Comp.DefaultHardware);
                EnsureHardwareSlotsAndDefaults(compUid, comp);
            }

            if (TryComp<Content.Server.Power.Components.ApcPowerReceiverComponent>(host.Owner, out var apcRecv))
                comp.IsPowered = ComputeHostPowerState(host.Owner, apcRecv);

            Dirty(compUid, comp);
            BindHostDeviceLinks(host.Owner, compUid);
            RecalculateHardwareStats(compUid, comp);
            RefreshComputerBootState(compUid, comp);
            SendPacketToHost(compUid, "MachineCommandReceiver", new ComputerPacket("status"));
        }

        return true;
        }
        finally
        {
            host.Comp.BindingInProgress = false;
        }
    }

    public bool IsHostLocked(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        return _computerQuery.Resolve(compUid, ref comp, false) &&
               comp.HostMachine is { } hm &&
               Exists(hm) &&
               _lock.IsLocked(hm);
    }

    /// <summary>
    /// Central server validation guard for program BUI actions: ensures the program is still running on a booted,
    /// powered computer with intact power bus, and optionally verifies the host machine is not hardware-locked.
    /// </summary>
    public bool CanExecuteProgramAction(
        EntityUid progUid,
        EntityUid? actor,
        out string blockReason,
        bool checkHostLock = true)
    {
        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { } compUid || !_computerQuery.TryComp(compUid, out var comp))
        {
            blockReason = "Program is not bound to an active computer.";
            return false;
        }

        if (!comp.IsBooted || comp.PowerWireCut || (comp.RequirePowerToBoot && !comp.IsPowered))
        {
            blockReason = "Computer is powered off or not booted.";
            return false;
        }

        if (!comp.RunningPrograms.Contains(progUid))
        {
            blockReason = "Program is no longer running.";
            return false;
        }

        if (comp.SoftwareLocked)
        {
            blockReason = "Access denied: Computer is locked. Authenticate on the lock screen to unlock.";
            return false;
        }

        if (checkHostLock && IsHostLocked(compUid, comp))
        {
            blockReason = "Access denied: Host console is hardware-locked. Swipe authorized ID to unlock.";
            return false;
        }

        blockReason = string.Empty;
        return true;
    }

    /// <summary>
    /// Connects the computer entity to ALL source and sink ports on its represented host machine via DeviceLinkSystem.
    /// </summary>
    public void BindHostDeviceLinks(EntityUid hostUid, EntityUid compUid)
    {
        _deviceLink.EnsureSourcePort(compUid, PortComputerCommandSender);
        _deviceLink.EnsureSinkPort(compUid, PortComputerStatusReceiver);

        if (_sinkQuery.TryComp(compUid, out var compSink))
            _deviceLink.SetInvokeLimit((compUid, compSink), 64);

        var outLinks = new List<DeviceLink>();
        if (_sinkQuery.TryComp(hostUid, out var hostSinks))
        {
            _deviceLink.SetInvokeLimit((hostUid, hostSinks), 64);
            foreach (var sinkPort in hostSinks.Ports)
            {
                outLinks.Add(new DeviceLink(PortComputerCommandSender, sinkPort));
            }
        }
        if (outLinks.Count > 0)
            _deviceLink.SaveLinks(null, compUid, hostUid, outLinks);

        if (_sourceQuery.TryComp(hostUid, out var hostSources))
        {
            var hasDedicatedStatusSource = false;
            foreach (var srcPort in hostSources.Ports)
            {
                if (srcPort == "ApcStatusSource" ||
                    srcPort == "AirAlarmStatusSource" ||
                    srcPort == "PdaFlashlightStatusSource" ||
                    srcPort == "VendingMachineStatusSource" ||
                    srcPort == "ChemDispenserStatusSource" ||
                    srcPort == "ChemMasterStatusSource" ||
                    srcPort == "CryoPodStatusSource")
                {
                    hasDedicatedStatusSource = true;
                    break;
                }
            }

            var inLinks = new List<DeviceLink>();
            foreach (var srcPort in hostSources.Ports)
            {
                if (hasDedicatedStatusSource && srcPort == PortMachineStatusSender)
                    continue;

                inLinks.Add(new DeviceLink(srcPort, PortComputerStatusReceiver));
            }
            if (inLinks.Count > 0)
                _deviceLink.SaveLinks(null, hostUid, compUid, inLinks);
        }
    }

    private void ClearHardwareParts(EntityUid compUid, OxydComputerComponent comp)
    {
        foreach (var item in GetInstalledHardwareEntities(compUid))
        {
            if (_container.TryGetContainingContainer(compUid, item, out var containing))
                _container.Remove(item, containing, force: true);
            QueueDel(item);
        }

        if (TryComp<ModularComputerComponent>(compUid, out var mod))
        {
            foreach (var item in mod.InstalledParts.ToList())
            {
                if (Exists(item))
                    QueueDel(item);
            }
            mod.InstalledParts.Clear();
            Dirty(compUid, mod);
        }
    }

    private void EnsureHardwareSlotsAndDefaults(EntityUid compUid, OxydComputerComponent comp)
    {
        var hwContainer = _container.EnsureContainer<Container>(compUid, ModularComputerComponent.ContainerHardware);
        if (GetInstalledHardwareEntities(compUid).Count > 0)
            return;

        if (comp.DefaultHardware.Count == 0)
            return;

        comp.InitializingHardware = true;
        try
        {
            var coords = Transform(compUid).Coordinates;
            foreach (var protoId in comp.DefaultHardware)
            {
                if (!_proto.HasIndex<EntityPrototype>(protoId))
                    continue;

                var partUid = Spawn(protoId, coords);
                if (!TryInsertHardwarePartIntoSlot(compUid, partUid))
                    _container.Insert(partUid, hwContainer);
            }
        }
        finally
        {
            comp.InitializingHardware = false;
        }
    }

    public bool TryInsertHardwarePartIntoSlot(EntityUid compUid, EntityUid partUid)
    {
        if (TryComp<ModularComputerComponent>(compUid, out var mod))
        {
            if (TryComp<ComputerCpuComponent>(partUid, out var cpu) && cpu.Size > mod.MaxCpuSize)
                return false;
            if (TryComp<ComputerRamComponent>(partUid, out var ram))
            {
                if (ram.Size > mod.MaxRamSize)
                    return false;
                if (mod.MaxRamSlots > 0 && GetInstalledHardwareEntities(compUid).Count(HasComp<ComputerRamComponent>) >= mod.MaxRamSlots)
                    return false;
            }
            if (TryComp<ComputerHardDriveComponent>(partUid, out var hdd))
            {
                if (hdd.Size > mod.MaxHardDriveSize)
                    return false;
                if (mod.MaxHardDriveSlots > 0 && GetInstalledHardwareEntities(compUid).Count(HasComp<ComputerHardDriveComponent>) >= mod.MaxHardDriveSlots)
                    return false;
            }
            if (TryComp<ComputerNetworkCardComponent>(partUid, out var nic) && nic.Size > mod.MaxNetworkCardSize)
                return false;
            if (TryComp<ComputerBatteryModuleComponent>(partUid, out var bat) && bat.Size > mod.MaxBatterySize)
                return false;
            if (HasComp<ComputerIdCardSlotModuleComponent>(partUid) &&
                mod.MaxIdModuleSlots > 0 &&
                GetInstalledHardwareEntities(compUid).Count(HasComp<ComputerIdCardSlotModuleComponent>) >= mod.MaxIdModuleSlots)
            {
                return false;
            }
        }

        if (!TryComp<ItemSlotsComponent>(compUid, out var itemSlots))
            return false;

        foreach (var slot in itemSlots.Slots.Values)
        {
            if (slot.Item != null)
                continue;

            if (_itemSlots.CanInsert(compUid, slot, partUid, null, swap: false))
                return _itemSlots.TryInsert(compUid, slot, partUid, null);
        }

        return false;
    }

    public List<EntityUid> GetInstalledHardwareEntities(EntityUid compUid)
    {
        var result = new List<EntityUid>();
        if (!TryComp<ContainerManagerComponent>(compUid, out var containerMgr))
            return result;

        foreach (var container in containerMgr.Containers.Values)
        {
            if (container.ID == OxydComputerComponent.ContainerPrograms)
                continue;

            foreach (var ent in container.ContainedEntities)
            {
                if (Exists(ent) && !TerminatingOrDeleted(ent))
                    result.Add(ent);
            }
        }

        return result;
    }

    public bool GetComputerOfHardware(EntityUid hardware,[NotNullWhen(true)] out Entity<OxydComputerComponent>? computer)
    {
        computer = null;
        if (_help.GetParentWithComp<OxydComputerComponent>(hardware, out var holder))
        {
            computer = holder;
            return true;
        }
        return false;
    }

    public void RecalculateHardwareStats(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        var stats = EnsureComp<ComputerStatsComponent>(compUid);
        var parts = GetInstalledHardwareEntities(compUid);

        stats.HasCpu = false;
        stats.CpuFrequencyMhz = 0;
        stats.MaxConcurrentPrograms = 0;
        stats.CpuCapacity = 0f;
        stats.UsedCpuUnits = 0f;
        stats.HasRam = false;
        stats.RamMb = 0;
        stats.HasHardDrive = false;
        stats.PrimaryDriveUid = null;
        stats.StorageBytes = 0;
        stats.UsedStorageBytes = 0;
        stats.HasNetworkCard = false;
        stats.NetworkBandwidthBps = 0;
        stats.NetworkUploadBandwidthBps = 0;
        stats.HasBattery = false;
        stats.BatteryCharge = 0f;
        stats.BatteryMaxCharge = 0f;
        stats.HasSensorModule = false;
        stats.HasHealthScannerModule = false;
        stats.HasGpsModule = false;
        stats.HasPrinterModule = false;
        stats.HasIdSlotModule = false;
        stats.HasDiskSlotModule = false;
        stats.HasDataPort = TryComp<ComputerDataPortComponent>(compUid, out var dp) && dp.Enabled;

        var modComp = CompOrNull<ModularComputerComponent>(compUid);
        if (modComp != null)
            modComp.InstalledParts.Clear();

        var nicBufferLimit = 50;

        foreach (var part in parts)
        {
            modComp?.InstalledParts.Add(part);

            if (TryComp<ComputerCpuComponent>(part, out var cpu))
            {
                stats.HasCpu = true;
                stats.CpuFrequencyMhz = Math.Max(stats.CpuFrequencyMhz, cpu.FrequencyMhz);
                stats.MaxConcurrentPrograms += Math.Max(1, cpu.MaxConcurrentPrograms);
                stats.CpuCapacity += ComputerMetricsHelper.GetCpuCapacity(cpu);
            }

            if (TryComp<ComputerRamComponent>(part, out var ram))
            {
                stats.HasRam = true;
                stats.RamMb += Math.Max(0, ram.SizeMb);
            }

            if (HasComp<ComputerHardDriveComponent>(part) && TryComp<FileSystemComponent>(part, out var fs))
            {
                stats.HasHardDrive = true;
                stats.PrimaryDriveUid ??= part;
                stats.StorageBytes += Math.Max(0, fs.MaxStorageBytes);
                stats.UsedStorageBytes += fs.UsedStorageBytes;
            }

            if (TryComp<ComputerNetworkCardComponent>(part, out var nic) && !comp.NetworkWireCut)
            {
                stats.HasNetworkCard = true;
                stats.NetworkBandwidthBps += Math.Max(0, nic.BandwidthBps);
                stats.NetworkUploadBandwidthBps += Math.Max(0, nic.MaxUploadBps);
                nicBufferLimit = Math.Max(nicBufferLimit, nic.BufferQueueLimit);
            }

            if (TryComp<ComputerBatteryModuleComponent>(part, out var bat))
            {
                stats.HasBattery = true;
                stats.BatteryCharge += bat.CurrentCharge;
                stats.BatteryMaxCharge += bat.MaxCharge;
            }

            if (HasComp<ComputerSensorModuleComponent>(part))
                stats.HasSensorModule = true;
            if (HasComp<ComputerHealthScannerModuleComponent>(part))
                stats.HasHealthScannerModule = true;
            if (HasComp<ComputerGpsModuleComponent>(part))
                stats.HasGpsModule = true;
            if (HasComp<ComputerPrinterModuleComponent>(part))
                stats.HasPrinterModule = true;
            if (HasComp<ComputerIdCardSlotModuleComponent>(part))
                stats.HasIdSlotModule = true;
            if (HasComp<ComputerDiskSlotModuleComponent>(part))
                stats.HasDiskSlotModule = true;
        }

        // Sync running resource footprint.
        var usedRam = 0;
        var cpuUnits = 0f;
        foreach (var progUid in comp.RunningPrograms)
        {
            if (!_programQuery.TryComp(progUid, out var prog))
                continue;

            usedRam += ComputerMetricsHelper.GetProgramRamUsageMb(prog);
            cpuUnits += ComputerMetricsHelper.GetProgramCpuUnits(prog);
        }
        stats.UsedRamMb = usedRam;
        stats.UsedCpuUnits = cpuUnits;
        stats.CurrentCpuLoadPercent = stats.CpuCapacity > 0f
            ? MathF.Min(999f, (cpuUnits / stats.CpuCapacity) * 100f)
            : 0f;

        // Sync NetworkBandwidth & DeviceNetwork state based strictly on physical NetworkCard + NetworkWire.
        if (stats.HasNetworkCard && !comp.NetworkWireCut && comp.IsPowered)
        {
            var bw = EnsureComp<NetworkBandwidthComponent>(compUid);
            bw.MaxBps = Math.Max(1024, stats.NetworkBandwidthBps);
            bw.MaxUploadBps = Math.Max(1024, stats.NetworkUploadBandwidthBps);
            bw.BufferQueueLimit = nicBufferLimit;
            Dirty(compUid, bw);

            EnsureComp<DeviceNetworkComponent>(compUid);
        }
        else
        {
            if (TryComp<NetworkBandwidthComponent>(compUid, out var bw))
            {
                bw.MaxBps = 0;
                bw.MaxUploadBps = 0;
                Dirty(compUid, bw);
            }
        }

        if (comp.HostMachine is { Valid: true } hostUid &&
            _hostQuery.TryComp(hostUid, out var hostComp) &&
            hostComp.HasIdReaderHardware != stats.HasIdSlotModule)
        {
            hostComp.HasIdReaderHardware = stats.HasIdSlotModule;
            Dirty(hostUid, hostComp);
        }

        if (modComp != null)
            Dirty(compUid, modComp);
        Dirty(compUid, stats);

        var hwEv = new ComputerHardwareChangedEvent(compUid);
        RaiseLocalEvent(compUid, ref hwEv);
        var notified = new HashSet<EntityUid>();
        if (comp.BootProgram is { } bootUid && Exists(bootUid) && notified.Add(bootUid))
            RaiseLocalEvent(bootUid, ref hwEv);
        foreach (var progUid in comp.RunningPrograms.ToList())
        {
            if (Exists(progUid) && notified.Add(progUid))
                RaiseLocalEvent(progUid, ref hwEv);
        }
    }

    public void RefreshComputerBootState(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        SyncHostPowerState(compUid, comp);

        if (!_statsQuery.TryComp(compUid, out var stats))
        {
            RecalculateHardwareStats(compUid, comp);
            stats = Comp<ComputerStatsComponent>(compUid);
        }

        if (comp.ManuallyShutDown)
        {
            comp.BootExecutableOverride = null;
            FailBoot(compUid, comp, ComputerBootState.Off, "System powered off. Click Boot to power on.");
            return;
        }

        if (comp.PowerWireCut)
        {
            comp.BootExecutableOverride = null;
            FailBoot(compUid, comp, ComputerBootState.WireCut, "POST ERROR 0x01: Motherboard power bus severed.");
            return;
        }

        if (comp.RequirePowerToBoot && !comp.IsPowered && stats.BatteryCharge <= 0f)
        {
            comp.BootExecutableOverride = null;
            FailBoot(compUid, comp, ComputerBootState.NoPower, "POST ERROR 0x02: Insufficient power to boot computer.");
            return;
        }

        if (!stats.HasCpu)
        {
            FailBoot(compUid, comp, ComputerBootState.NoCpu, "POST ERROR 0x05: No CPU module installed.");
            return;
        }

        if (!stats.HasRam || stats.RamMb <= 0)
        {
            FailBoot(compUid, comp, ComputerBootState.NoRam, "POST ERROR 0x03: No system memory (RAM) installed.");
            return;
        }

        if (comp.StorageWireCut)
        {
            FailBoot(compUid, comp, ComputerBootState.WireCut, "POST ERROR 0x04: Storage controller wire severed.");
            return;
        }

        if (!stats.HasHardDrive || !_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            FailBoot(compUid, comp, ComputerBootState.NoHardDrive, "BOOT FAILURE: No hard drive installed.");
            return;
        }

        string firstPath;
        ProgramVirtualFile? execFile;
        if (!string.IsNullOrWhiteSpace(comp.BootExecutableOverride) &&
            _fileSystem.TryGetFile<ProgramVirtualFile>(driveUid.Value, comp.BootExecutableOverride, out var overrideExec, fs))
        {
            firstPath = comp.BootExecutableOverride;
            execFile = overrideExec;
        }
        else if (_fileSystem.TryGetFirstExecutable(driveUid.Value, out var firstExecPath, out var firstExec, fs))
        {
            firstPath = firstExecPath;
            execFile = firstExec;
        }
        else
        {
            FailBoot(compUid, comp, ComputerBootState.NoBootProgram, "BOOT FAILURE: No bootable .ntos or .nte executable found on hard drive.");
            return;
        }

        if (!_proto.TryIndex<EntityPrototype>(execFile.ProgramId, out var execProto))
        {
            FailBoot(compUid, comp, ComputerBootState.NoBootProgram, $"BOOT FAILURE: Executable '{firstPath}' references invalid program '{execFile.ProgramId}'.");
            return;
        }

        var bootRam = execFile.RamUsageMb;
        var bootCpuUnits = Math.Max(0.5f, execFile.CpuUsagePercent);
        if (execProto.TryComp<ProgramComponent>(out var defProg, EntityManager.ComponentFactory))
        {
            bootRam = Math.Max(1, defProg.RamUsageMb);
            bootCpuUnits = Math.Max(0.5f, defProg.CpuUsagePercent);
        }

        if (bootRam > stats.RamMb)
        {
            FailBoot(compUid, comp, ComputerBootState.NoRam, $"BOOT FAILURE: '{firstPath}' requires {bootRam} QB RAM ({stats.RamMb} QB installed).");
            return;
        }

        if (bootCpuUnits > stats.CpuCapacity)
        {
            FailBoot(compUid, comp, ComputerBootState.NoCpu, $"BOOT FAILURE: '{firstPath}' requires {bootCpuUnits:0} CPU units ({stats.CpuCapacity:0} available).");
            return;
        }

        // If already booted on the exact same boot file and running, just validate running programs still fit hardware.
        if (comp.IsBooted &&
            comp.BootProgram is { } existingBoot &&
            Exists(existingBoot) &&
            _programQuery.TryComp(existingBoot, out var bootProgComp) &&
            bootProgComp.ExecutablePath == firstPath)
        {
            TrimExcessProgramsToHardware(compUid, comp, stats);
            comp.BootState = ComputerBootState.Running;
            comp.BootError = string.Empty;
            stats.IsBooted = true;
            stats.BootError = string.Empty;
            Dirty(compUid, comp);
            Dirty(compUid, stats);
            UpdateComputerDisplayUi(compUid, comp);
            return;
        }

        // Clean boot of the first .nte program on the hard drive!
        ShutDownComputer(compUid, comp, updateUi: false);

        var progContainer = _container.EnsureContainer<Container>(compUid, OxydComputerComponent.ContainerPrograms);
        var bootUid = Spawn(execFile.ProgramId, Transform(compUid).Coordinates);
        _container.Insert(bootUid, progContainer);

        var pComp = EnsureComp<ProgramComponent>(bootUid);
        pComp.Computer = compUid;
        pComp.Prototype = execFile.ProgramId;
        pComp.IsBootProgram = true;
        pComp.ExecutablePath = firstPath;
        if (!string.IsNullOrEmpty(execFile.Title))
            pComp.Title = execFile.Title;
        Dirty(bootUid, pComp);

        comp.BootProgram = bootUid;
        comp.ActiveProgram = null;
        comp.RunningPrograms.Add(bootUid);
        comp.IsBooted = true;
        comp.BootState = ComputerBootState.Running;
        comp.BootError = string.Empty;

        // Force re-authentication on every clean boot whenever a password/key/ID lock is configured.
        // DataServers have a shift-start SshPassword for remote SSH and use their hardware LockComponent for local access
        // unless an explicit software lock (LockPassword/LockKeySecret/RequiredAccessTags) is configured.
        var isDataServerSshOnly = comp.HostMachine is { } lockHostUid &&
                                  HasComp<Content.Shared._Oxyd.Computers.Servers.DataServerComponent>(lockHostUid) &&
                                  string.IsNullOrEmpty(comp.LockPassword) &&
                                  string.IsNullOrEmpty(comp.LockKeySecret) &&
                                  comp.RequiredAccessTags.Count == 0;
        if (HasSoftwareLockConfigured(comp) && !isDataServerSshOnly)
            EngageSoftwareLock(compUid, comp);

        stats.IsBooted = true;
        stats.BootError = string.Empty;
        stats.UsedRamMb = ComputerMetricsHelper.GetProgramRamUsageMb(pComp);
        stats.UsedCpuUnits = ComputerMetricsHelper.GetProgramCpuUnits(pComp);
        stats.CurrentCpuLoadPercent = stats.CpuCapacity > 0f
            ? MathF.Min(999f, (stats.UsedCpuUnits / stats.CpuCapacity) * 100f)
            : 0f;
        Dirty(compUid, comp);
        Dirty(compUid, stats);

        _fileSystem.LogSystemActivity(driveUid.Value, "BOOT", $"Booted first executable {firstPath} ({pComp.Title})");

        var startEv = new ProgramStartupEvent(compUid, bootUid);
        RaiseLocalEvent(bootUid, ref startEv);
        var actEv = new ProgramActivatedEvent(compUid, bootUid);
        RaiseLocalEvent(bootUid, ref actEv);

        UpdateComputerDisplayUi(compUid, comp);
        OpenRunningProgramUisForCurrentViewers(compUid, comp);
    }

    private void FailBoot(EntityUid compUid, OxydComputerComponent comp, ComputerBootState failState, string message)
    {
        ShutDownComputer(compUid, comp, updateUi: false);

        comp.BootState = failState;
        comp.IsBooted = false;
        comp.BootError = message;
        Dirty(compUid, comp);

        if (_statsQuery.TryComp(compUid, out var stats))
        {
            stats.IsBooted = false;
            stats.BootError = message;
            Dirty(compUid, stats);
        }

        UpdateComputerDisplayUi(compUid, comp);
        if (!IsHostLocked(compUid, comp))
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
    }

    public void ShutDownComputer(EntityUid compUid, OxydComputerComponent? comp = null, bool updateUi = true, bool manualShutdown = false)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        foreach (var progUid in comp.RunningPrograms.ToList())
        {
            if (!Exists(progUid))
                continue;

            _remoteScreen.RevokeClosedProgramForRemoteViewers(progUid);
            _ui.CloseUis(progUid);
            var termEv = new ProgramTerminatedEvent(compUid, progUid);
            RaiseLocalEvent(progUid, ref termEv);
            QueueDel(progUid);
        }

        comp.RunningPrograms.Clear();
        comp.BootProgram = null;
        comp.ActiveProgram = null;
        comp.IsBooted = false;
        comp.BootState = ComputerBootState.Off;
        comp.OsAuthUserName = string.Empty;
        comp.OsAuthJobTitle = string.Empty;
        comp.OsAuthLabel = string.Empty;
        comp.OsAuthAccessTags.Clear();
        comp.OsActiveAccFilePath = null;
        comp.OsSuppressInsertedIdCards = false;
        if (manualShutdown)
        {
            comp.ManuallyShutDown = true;
            comp.BootError = "System powered off. Click Boot to power on.";
        }
        Dirty(compUid, comp);

        if (_statsQuery.TryComp(compUid, out var stats))
        {
            stats.UsedRamMb = 0;
            stats.CurrentCpuLoadPercent = 0f;
            stats.IsBooted = false;
            if (manualShutdown)
                stats.BootError = comp.BootError;
            Dirty(compUid, stats);
        }

        if (updateUi)
            UpdateComputerDisplayUi(compUid, comp);
        if (!IsHostLocked(compUid, comp))
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
    }

    public void RebootComputer(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        comp.ManuallyShutDown = false;
        ShutDownComputer(compUid, comp, updateUi: false);
        RecalculateHardwareStats(compUid, comp);
        RefreshComputerBootState(compUid, comp);
    }

    /// <summary>
    /// Updates a running program's dynamic runtime CPU workload bonus and recalculates computer CPU load.
    /// </summary>
    public void SetProgramDynamicCpuBonus(EntityUid progUid, float bonus)
    {
        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { Valid: true } compUid)
            return;

        var clamped = Math.Max(0f, bonus);
        if (MathF.Abs(prog.DynamicCpuUsageBonus - clamped) < 0.01f)
            return;

        prog.DynamicCpuUsageBonus = clamped;
        Dirty(progUid, prog);
        RecalculateHardwareStats(compUid);
    }

    private void TrimExcessProgramsToHardware(EntityUid compUid, OxydComputerComponent comp, ComputerStatsComponent stats)
    {
        var nonBoot = comp.RunningPrograms.Where(p => p != comp.BootProgram).ToList();
        while (nonBoot.Count > 0 &&
               (stats.UsedCpuUnits > stats.CpuCapacity ||
                stats.UsedRamMb > stats.RamMb ||
                (stats.MaxConcurrentPrograms > 0 && nonBoot.Count > stats.MaxConcurrentPrograms)))
        {
            var victim = nonBoot[^1];
            nonBoot.RemoveAt(nonBoot.Count - 1);
            CloseProgram(compUid, victim, comp);
            RecalculateHardwareStats(compUid, comp);
        }
    }

    /// <summary>
    /// Launches an executable .nte file from the computer's hard drive into a program entity
    /// and opens its BoundUserInterface for all current viewers so the Boot OS can parent its UI.
    /// </summary>
    public bool TryLaunchExecutable(
        EntityUid compUid,
        string executablePathOrName,
        [NotNullWhen(true)] out EntityUid? launchedUid,
        out string error,
        EntityUid? actor = null,
        OxydComputerComponent? comp = null)
    {
        launchedUid = null;
        error = string.Empty;

        if (!_computerQuery.Resolve(compUid, ref comp, false) || !comp.IsBooted)
        {
            error = "Computer is not booted.";
            return false;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            error = "No hard drive available.";
            return false;
        }

        if (!TryResolveExecutable(fs, executablePathOrName, out var resolvedPath, out var execFile, allowOs: false))
        {
            if (TryResolveExecutable(fs, executablePathOrName, out var osPath, out _, allowOs: true))
                error = $"'{osPath}' is an operating system kernel (.ntos) and cannot run as a child program. Use 'boot {osPath}' to switch OS.";
            else
                error = $"Executable not found on hard drive: '{executablePathOrName}'.";
            return false;
        }

        // If already running, focus existing process entity!
        foreach (var existing in comp.RunningPrograms)
        {
            if (!_programQuery.TryComp(existing, out var exProg))
                continue;

            if (exProg.ExecutablePath == resolvedPath || exProg.Prototype == execFile.ProgramId)
            {
                SwitchActiveProgram(compUid, existing, comp);
                launchedUid = existing;
                return true;
            }
        }

        if (!_proto.TryIndex<EntityPrototype>(execFile.ProgramId, out var progProto))
        {
            error = $"Invalid program prototype '{execFile.ProgramId}'.";
            return false;
        }

        if (progProto.TryComp<ProgramComponent>(out var defComp, EntityManager.ComponentFactory) &&
            defComp.IsOperatingSystem)
        {
            error = $"'{resolvedPath}' is an operating system kernel and cannot run as a child program. Use 'boot {resolvedPath}' to switch OS.";
            return false;
        }

        var ramNeeded = execFile.RamUsageMb;
        var cpuUnitsNeeded = Math.Max(0.5f, execFile.CpuUsagePercent);
        if (defComp != null)
        {
            ramNeeded = Math.Max(1, defComp.RamUsageMb);
            cpuUnitsNeeded = Math.Max(0.5f, defComp.CpuUsagePercent);
        }

        RecalculateHardwareStats(compUid, comp);
        var stats = Comp<ComputerStatsComponent>(compUid);

        var nonBootCount = comp.RunningPrograms.Count(p => p != comp.BootProgram);
        if (stats.MaxConcurrentPrograms > 0 && nonBootCount >= stats.MaxConcurrentPrograms)
        {
            error = $"Maximum concurrent programs reached ({stats.MaxConcurrentPrograms}). Close another app first.";
            return false;
        }

        if (stats.UsedCpuUnits + cpuUnitsNeeded > stats.CpuCapacity)
        {
            error = $"Insufficient CPU capacity: needs {cpuUnitsNeeded:0} units, only {Math.Max(0f, stats.CpuCapacity - stats.UsedCpuUnits):0} available (CPU load {stats.CurrentCpuLoadPercent:0}%).";
            return false;
        }

        if (stats.UsedRamMb + ramNeeded > stats.RamMb)
        {
            error = $"Insufficient RAM: needs {ramNeeded} QB, only {Math.Max(0, stats.RamMb - stats.UsedRamMb)} QB free.";
            return false;
        }

        var progContainer = _container.EnsureContainer<Container>(compUid, OxydComputerComponent.ContainerPrograms);
        var progUid = Spawn(execFile.ProgramId, Transform(compUid).Coordinates);
        _container.Insert(progUid, progContainer);

        var pComp = EnsureComp<ProgramComponent>(progUid);
        pComp.Computer = compUid;
        pComp.Prototype = execFile.ProgramId;
        pComp.ExecutablePath = resolvedPath;
        pComp.IsBootProgram = false;
        if (!string.IsNullOrEmpty(execFile.Title))
            pComp.Title = execFile.Title;
        Dirty(progUid, pComp);

        comp.RunningPrograms.Add(progUid);
        Dirty(compUid, comp);
        RecalculateHardwareStats(compUid, comp);

        _fileSystem.LogSystemActivity(driveUid.Value, "EXEC", $"Launched {resolvedPath} (PID {progUid.Id})");

        var startEv = new ProgramStartupEvent(compUid, progUid);
        RaiseLocalEvent(progUid, ref startEv);

        SwitchActiveProgram(compUid, progUid, comp, actor);
        launchedUid = progUid;
        return true;
    }

    public bool SwitchActiveProgram(EntityUid compUid, EntityUid targetProgUid, OxydComputerComponent? comp = null, EntityUid? actor = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (!comp.RunningPrograms.Contains(targetProgUid))
            return false;

        if (comp.ActiveProgram is { } oldActive && oldActive != targetProgUid && Exists(oldActive))
        {
            var deactEv = new ProgramDeactivatedEvent(compUid, oldActive);
            RaiseLocalEvent(oldActive, ref deactEv);
        }

        comp.ActiveProgram = targetProgUid == comp.BootProgram ? null : targetProgUid;
        Dirty(compUid, comp);

        OpenProgramUiForAllComputerViewers(compUid, targetProgUid, actor);

        var actEv = new ProgramActivatedEvent(compUid, targetProgUid);
        RaiseLocalEvent(targetProgUid, ref actEv);

        // Notify Boot OS program to switch active viewport and show child UI.
        if (comp.BootProgram is { } bootUid && Exists(bootUid))
        {
            var childEv = new OsActiveChildChangedEvent(compUid, comp.ActiveProgram);
            RaiseLocalEvent(bootUid, ref childEv);
        }

        UpdateComputerDisplayUi(compUid, comp);
        return true;
    }

    public bool CloseProgram(EntityUid compUid, EntityUid targetProgUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (comp.BootProgram == targetProgUid)
            return false;

        if (!comp.RunningPrograms.Remove(targetProgUid))
            return false;

        if (comp.ActiveProgram == targetProgUid)
        {
            var fallback = comp.RunningPrograms.LastOrDefault(p => p != comp.BootProgram);
            comp.ActiveProgram = fallback != EntityUid.Invalid ? fallback : null;
        }
        Dirty(compUid, comp);

        if (Exists(targetProgUid))
        {
            _remoteScreen.RevokeClosedProgramForRemoteViewers(targetProgUid);
            _ui.CloseUis(targetProgUid);
            var termEv = new ProgramTerminatedEvent(compUid, targetProgUid);
            RaiseLocalEvent(targetProgUid, ref termEv);
            QueueDel(targetProgUid);
        }

        RecalculateHardwareStats(compUid, comp);

        if (comp.BootProgram is { } bootUid && Exists(bootUid))
        {
            var childEv = new OsActiveChildChangedEvent(compUid, comp.ActiveProgram, FromClose: true);
            RaiseLocalEvent(bootUid, ref childEv);
        }

        UpdateComputerDisplayUi(compUid, comp);
        return true;
    }

    private bool TryResolveExecutable(
        FileSystemComponent fs,
        string query,
        [NotNullWhen(true)] out string? fullPath,
        [NotNullWhen(true)] out ProgramVirtualFile? execFile,
        bool allowOs = false)
    {
        fullPath = null;
        execFile = null;

        if (string.IsNullOrWhiteSpace(query))
            return false;

        bool IsAllowed(ProgramVirtualFile prog) =>
            allowOs ? SharedFileSystemSystem.IsBootableExecutable(prog) : SharedFileSystemSystem.IsAppExecutable(prog);

        var trimmed = query.Trim();
        if (fs.Files.TryGetValue(trimmed, out var direct) && direct is ProgramVirtualFile dProg && IsAllowed(dProg))
        {
            fullPath = trimmed;
            execFile = dProg;
            return true;
        }

        var normalizedName = trimmed;
        if (normalizedName.EndsWith(".nte", StringComparison.OrdinalIgnoreCase))
            normalizedName = normalizedName[..^4];
        else if (allowOs && normalizedName.EndsWith(".ntos", StringComparison.OrdinalIgnoreCase))
            normalizedName = normalizedName[..^5];

        foreach (var (path, file) in fs.Files)
        {
            if (file is not ProgramVirtualFile prog || !IsAllowed(prog))
                continue;

            if (path.Equals($"/bin/{normalizedName}.{prog.Extension}", StringComparison.OrdinalIgnoreCase) ||
                prog.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase) ||
                prog.ProgramId.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                prog.Title.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                fullPath = path;
                execFile = prog;
                return true;
            }
        }

        return false;
    }

    public void OpenComputerForActor(EntityUid compUid, EntityUid actor, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        if (!_statsQuery.TryComp(compUid, out var stats))
        {
            RecalculateHardwareStats(compUid, comp);
            stats = Comp<ComputerStatsComponent>(compUid);
        }

        if (IsComputerUnpowered(compUid, comp, stats))
        {
            _ui.CloseUis(compUid);
            return;
        }

        if (!comp.IsBooted && comp.AutoBootWhenPowered)
            RefreshComputerBootState(compUid, comp);

        GrantViewerPvsOverrides(compUid, actor, comp, stats);

        var key = GetPrimaryUiKey(compUid, comp);
        _ui.OpenUi(compUid, key, actor);
        UpdateComputerDisplayUi(compUid, comp);

        if (!comp.SoftwareLocked && !IsHostLocked(compUid, comp))
        {
            foreach (var progUid in comp.RunningPrograms)
            {
                if (Exists(progUid))
                    _ui.OpenUi(progUid, ProgramUiKey.Key, actor);
            }
        }
    }

    public void CloseComputerForActor(EntityUid compUid, EntityUid actor, Enum? keyOverride = null)
    {
        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        var key = keyOverride ?? GetPrimaryUiKey(compUid, comp);
        _ui.CloseUi(compUid, key, actor);
        CloseChildProgramUisForActor(compUid, actor, comp);
    }

    private void CloseChildProgramUisForActor(EntityUid compUid, EntityUid actor, OxydComputerComponent comp)
    {
        foreach (var progUid in comp.RunningPrograms)
        {
            if (Exists(progUid))
                _ui.CloseUi(progUid, ProgramUiKey.Key, actor);
        }
    }

    private void OpenRunningProgramUisForCurrentViewers(EntityUid compUid, OxydComputerComponent comp)
    {
        if (comp.SoftwareLocked || IsHostLocked(compUid, comp))
            return;

        foreach (var actor in GetAllComputerViewers(compUid, comp))
        {
            if (TryComp<ActorComponent>(actor, out var actorComp))
                GrantViewerPvsOverrides(compUid, actor, comp, CompOrNull<ComputerStatsComponent>(compUid));

            foreach (var progUid in comp.RunningPrograms)
            {
                if (Exists(progUid))
                    _ui.OpenUi(progUid, ProgramUiKey.Key, actor);
            }
        }
    }

    private void OpenProgramUiForAllComputerViewers(EntityUid compUid, EntityUid progUid, EntityUid? extraActor = null)
    {
        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        _remoteScreen.AuthorizeNewProgramForRemoteViewers(compUid, progUid);

        if (comp.SoftwareLocked || IsHostLocked(compUid, comp))
            return;

        var viewers = GetAllComputerViewers(compUid, comp);
        var primaryKey = GetPrimaryUiKey(compUid, comp);
        if (extraActor is { } extra &&
            !viewers.Contains(extra) &&
            (_ui.IsUiOpen(compUid, primaryKey, extra) || _remoteScreen.IsRemoteScreenAuthorized(extra, compUid)))
        {
            viewers.Add(extra);
        }

        foreach (var viewer in viewers)
        {
            if (TryComp<ActorComponent>(viewer, out var actorComp))
                TrackAndGrantPvsOverride(compUid, progUid, actorComp.PlayerSession);

            _ui.OpenUi(progUid, ProgramUiKey.Key, viewer);
        }
    }

    public List<EntityUid> GetAllComputerViewers(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        var result = new List<EntityUid>();
        if (TryComp<UserInterfaceComponent>(compUid, out var ui))
        {
            foreach (var actorSet in ui.Actors.Values)
            {
                foreach (var actor in actorSet)
                {
                    if (Exists(actor) && !result.Contains(actor))
                        result.Add(actor);
                }
            }
        }

        // Include anyone remotely viewing via ServerRemoteScreenSystem.
        var compNet = GetNetEntity(compUid);
        var remQuery = EntityQueryEnumerator<ActiveRemoteScreenViewerComponent>();
        while (remQuery.MoveNext(out var viewerUid, out var rem))
        {
            if (rem.AuthorizedTargets.Contains(compNet) && Exists(viewerUid) && !result.Contains(viewerUid))
                result.Add(viewerUid);
        }

        return result;
    }

    private void TrackAndGrantPvsOverride(EntityUid compUid, EntityUid targetUid, ICommonSession session)
    {
        if (!Exists(targetUid))
            return;

        var tracking = EnsureComp<ComputerViewerPvsTrackingComponent>(compUid);
        if (!tracking.TrackedOverrides.TryGetValue(session, out var set))
        {
            set = new HashSet<EntityUid>();
            tracking.TrackedOverrides[session] = set;
        }

        if (set.Add(targetUid))
            _pvsOverride.AddSessionOverride(targetUid, session);
    }

    private void RevokeAllTrackedPvsForComputer(EntityUid compUid)
    {
        if (!TryComp<ComputerViewerPvsTrackingComponent>(compUid, out var tracking))
            return;

        foreach (var (session, set) in tracking.TrackedOverrides)
        {
            foreach (var target in set)
            {
                if (Exists(target))
                    _pvsOverride.RemoveSessionOverride(target, session);
            }
        }

        tracking.TrackedOverrides.Clear();
        RemCompDeferred<ComputerViewerPvsTrackingComponent>(compUid);
    }

    private void RevokeAllTrackedPvsForSession(ICommonSession session)
    {
        var query = EntityQueryEnumerator<ComputerViewerPvsTrackingComponent>();
        while (query.MoveNext(out var compUid, out var tracking))
        {
            if (!tracking.TrackedOverrides.Remove(session, out var set))
                continue;

            foreach (var target in set)
            {
                if (Exists(target))
                    _pvsOverride.RemoveSessionOverride(target, session);
            }

            if (tracking.TrackedOverrides.Count == 0)
                RemCompDeferred<ComputerViewerPvsTrackingComponent>(compUid);
        }
    }

    public void GrantViewerPvsOverrides(EntityUid compUid, EntityUid actor, OxydComputerComponent? comp = null, ComputerStatsComponent? stats = null)
    {
        if (!TryComp<ActorComponent>(actor, out var actorComp))
            return;

        var session = actorComp.PlayerSession;
        TrackAndGrantPvsOverride(compUid, compUid, session);

        if (stats?.PrimaryDriveUid is { } driveUid && Exists(driveUid))
            TrackAndGrantPvsOverride(compUid, driveUid, session);

        if (_computerQuery.Resolve(compUid, ref comp, false))
        {
            foreach (var progUid in comp.RunningPrograms)
            {
                if (Exists(progUid))
                    TrackAndGrantPvsOverride(compUid, progUid, session);
            }
        }
    }

    public void RevokeViewerPvsOverrides(EntityUid compUid, EntityUid actor, OxydComputerComponent? comp = null)
    {
        if (!TryComp<ActorComponent>(actor, out var actorComp))
            return;

        var session = actorComp.PlayerSession;
        if (TryComp<ComputerViewerPvsTrackingComponent>(compUid, out var tracking) &&
            tracking.TrackedOverrides.Remove(session, out var trackedSet))
        {
            foreach (var target in trackedSet)
            {
                if (Exists(target))
                    _pvsOverride.RemoveSessionOverride(target, session);
            }

            if (tracking.TrackedOverrides.Count == 0)
                RemCompDeferred<ComputerViewerPvsTrackingComponent>(compUid);
        }

        _pvsOverride.RemoveSessionOverride(compUid, session);

        if (_statsQuery.TryComp(compUid, out var stats) && stats.PrimaryDriveUid is { } driveUid && Exists(driveUid))
            _pvsOverride.RemoveSessionOverride(driveUid, session);

        if (_computerQuery.Resolve(compUid, ref comp, false))
        {
            foreach (var progUid in comp.RunningPrograms)
            {
                if (Exists(progUid))
                    _pvsOverride.RemoveSessionOverride(progUid, session);
            }
        }
    }

    public void UpdateComputerDisplayUi(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        var dockInViewport = ShouldDockInViewport(compUid, comp);
        if (comp.DockInViewport != dockInViewport)
        {
            comp.DockInViewport = dockInViewport;
            Dirty(compUid, comp);
        }

        var requiredAccessTags = new List<ProtoId<AccessLevelPrototype>>(comp.RequiredAccessTags);

        var keyLabelDisplay = !string.IsNullOrEmpty(comp.LockKeySecret)
            ? (!string.IsNullOrWhiteSpace(comp.LockKeyId) ? $"{comp.LockKeyLabel} [{comp.LockKeyId}]" : comp.LockKeyLabel)
            : string.Empty;

        var hostDisplayName = comp.HostMachine is { Valid: true } displayHost && Exists(displayHost)
            ? MetaData(displayHost).EntityName
            : MetaData(compUid).EntityName;
        var isHostLocked = IsHostLocked(compUid, comp);

        var stats = CompOrNull<ComputerStatsComponent>(compUid) ?? EnsureComp<ComputerStatsComponent>(compUid);
        var state = new ComputerDisplayUiState(
            MetaData(compUid).EntityName,
            _guid.GetGuid(compUid),
            comp.HostTitle,
            comp.HostSubtitle,
            comp.BorderColor,
            comp.AccentHColor,
            comp.AccentVColor,
            comp.DefaultScreenSize,
            comp.IsBooted,
            comp.BootError,
            comp.BootProgram is { } bp && Exists(bp) ? GetNetEntity(bp) : null,
            comp.ActiveProgram is { } ap && Exists(ap) ? GetNetEntity(ap) : null,
            comp.HostMachine is { } hm && Exists(hm) ? GetNetEntity(hm) : null,
            stats.CpuFrequencyMhz,
            stats.UsedRamMb,
            stats.RamMb,
            stats.UsedStorageBytes,
            stats.StorageBytes,
            stats.HasCpu,
            stats.HasRam,
            stats.HasHardDrive,
            stats.HasNetworkCard,
            stats.HasDataPort,
            dockInViewport,
            comp.SoftwareLocked,
            !string.IsNullOrEmpty(comp.LockPassword) || !string.IsNullOrEmpty(comp.SshPassword),
            !string.IsNullOrEmpty(comp.LockKeySecret),
            keyLabelDisplay,
            requiredAccessTags,
            comp.LockRequiresAllAccess,
            comp.LockStatusMessage,
            isHostLocked,
            hostDisplayName);

        UpdateHostScreenVisuals(compUid, comp);

        var key = GetPrimaryUiKey(compUid, comp);
        if (_ui.HasUi(compUid, key))
            _ui.SetUiState(compUid, key, state);
    }

    private void UpdateHostScreenVisuals(EntityUid compUid, OxydComputerComponent comp)
    {
        if (comp.HostMachine is not { } hostUid || !Exists(hostUid))
            return;

        var desiredScreen = string.Empty;
        var fgUid = comp.ActiveProgram ?? comp.BootProgram;
        if (comp.IsBooted &&
            fgUid is { } activeUid &&
            Exists(activeUid) &&
            _programQuery.TryComp(activeUid, out var activeProg) &&
            !string.IsNullOrWhiteSpace(activeProg.ScreenState))
        {
            desiredScreen = activeProg.ScreenState;
        }

        _appearance.SetData(hostUid, ComputerVisuals.ScreenState, desiredScreen);
    }

    /// <summary>
    /// Sends an overlapping OS toast popup to any player viewing the computer's primary display UI.
    /// </summary>
    public void SendComputerToast(
        EntityUid compUid,
        string message,
        ComputerToastSeverity severity = ComputerToastSeverity.Info,
        string sourceTitle = "",
        EntityUid? actor = null,
        OxydComputerComponent? comp = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        if (TryComp<EmbeddedComputerHostComponent>(compUid, out var hostComp) && hostComp.ComputerEntity is { } unwrapped)
            compUid = unwrapped;

        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        var key = GetPrimaryUiKey(compUid, comp);
        if (!_ui.HasUi(compUid, key))
            return;

        var msg = new ComputerToastMessage(message.Trim(), severity, sourceTitle);
        if (actor != null)
            _ui.ServerSendUiMessage(compUid, key, msg, actor.Value);
        else
            _ui.ServerSendUiMessage(compUid, key, msg);
    }

    /// <summary>
    /// Sends an overlapping OS toast popup sourced from <paramref name="progUid"/>'s enclosing computer UI.
    /// </summary>
    public void SendProgramActionToast(
        EntityUid progUid,
        string message,
        EntityUid? actor = null,
        ComputerToastSeverity? severity = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { } compUid)
            return;

        var title = !string.IsNullOrWhiteSpace(prog.Title)
            ? prog.Title
            : MetaData(progUid).EntityName;
        SendComputerToast(compUid, message, severity ?? InferToastSeverity(message), title, actor);
    }

    public static ComputerToastSeverity InferToastSeverity(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return ComputerToastSeverity.Info;

        if (message.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("refused", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unable", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerToastSeverity.Error;
        }

        if (message.Contains("missing", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("insufficient", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("offline", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("empty", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("signal lost", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerToastSeverity.Warning;
        }

        if (message.Contains("saved", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("created", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("updated", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unlocked", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("authorized", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("authenticated", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("successfully", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("uploaded", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("downloaded", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("exported", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("printed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cleared", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("bound", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("granted", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("approved", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("broadcast", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("withdrew", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerToastSeverity.Success;
        }

        return ComputerToastSeverity.Info;
    }

    /// <summary>
    /// Determines whether this computer's display UI should dock inside the client's <c>ViewportContainer</c>
    /// and pause normal world rendering while open locally.
    /// Enabled for stationary consoles, workstations, data servers, and station routers;
    /// always disabled for handheld PDAs, tablets, loose boards, and small embedded subsystem panels.
    /// </summary>
    private bool ShouldDockInViewport(EntityUid compUid, OxydComputerComponent comp)
    {
        if (comp.Template == ComputerTemplate.Pda)
            return false;

        if (comp.HostMachine is not { } host || !Exists(host))
            return false;

        if (HasComp<ItemComponent>(host) || HasComp<PdaComponent>(host))
            return false;

        if (TryComp<EmbeddedComputerHostComponent>(host, out var hostComp) && hostComp.DockInViewport.HasValue)
            return hostComp.DockInViewport.Value;

        return comp.Template == ComputerTemplate.Desktop
            || HasComp<ComputerComponent>(host)
            || HasComp<DataServerComponent>(host)
            || HasComp<NetworkRouterComponent>(host);
    }

    /// <summary>
    /// Collects all DeviceLink source and sink ports from both the represented host machine
    /// and the encapsulated computer entity so programs have unified port visibility.
    /// </summary>
    public List<MirroredDevicePortInfo> GetMirroredPorts(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        var result = new List<MirroredDevicePortInfo>();
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return result;

        if (comp.HostMachine is { } hostUid && Exists(hostUid))
            CollectEntityPorts(hostUid, isHost: true, result);

        CollectEntityPorts(compUid, isHost: false, result);
        return result;
    }

    private void CollectEntityPorts(EntityUid ownerUid, bool isHost, List<MirroredDevicePortInfo> output)
    {
        var ownerName = MetaData(ownerUid).EntityName;
        var ownerNet = GetNetEntity(ownerUid);

        if (_sourceQuery.TryComp(ownerUid, out var srcComp))
        {
            foreach (var portId in _deviceLink.GetSourcePortIds((ownerUid, srcComp)))
            {
                var linked = new List<string>();
                foreach (var sinkEnt in _deviceLink.GetLinkedSinks((ownerUid, srcComp), portId))
                {
                    if (!Exists(sinkEnt))
                        continue;

                    foreach (var link in _deviceLink.GetLinks((ownerUid, srcComp), sinkEnt))
                    {
                        if (link.Source == portId)
                            linked.Add($"{MetaData(sinkEnt).EntityName}:{link.Sink}");
                    }
                }

                var portName = _proto.TryIndex<SourcePortPrototype>(portId, out var p) ? Loc.GetString(p.Name) : portId.Id;
                output.Add(new MirroredDevicePortInfo(ownerNet, ownerName, portId.Id, portName, isSource: true, isHostPort: isHost, linked));
            }
        }

        if (_sinkQuery.TryComp(ownerUid, out var sinkComp))
        {
            foreach (var portId in _deviceLink.GetSinkPortIds((ownerUid, sinkComp)))
            {
                var linked = new List<string>();
                foreach (var srcEnt in sinkComp.LinkedSources)
                {
                    if (Exists(srcEnt))
                        linked.Add(MetaData(srcEnt).EntityName);
                }

                var portName = _proto.TryIndex<SinkPortPrototype>(portId, out var p) ? Loc.GetString(p.Name) : portId.Id;
                output.Add(new MirroredDevicePortInfo(ownerNet, ownerName, portId.Id, portName, isSource: false, isHostPort: isHost, linked));
            }
        }
    }

    /// <summary>
    /// Invokes a mirrored DeviceLink port strictly through DeviceLink connectivity.
    /// </summary>
    public bool TryInvokeDeviceLinkPort(
        EntityUid compUid,
        string portId,
        bool isHostPort,
        string command,
        string argument,
        out string error,
        EntityUid? actor = null,
        ComputerPacket? packet = null,
        OxydComputerComponent? comp = null)
    {
        error = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
        {
            error = "Invalid computer entity.";
            return false;
        }

        if (!comp.AllowDeviceLink || comp.DeviceLinkWireCut)
        {
            error = "DeviceLink bus disabled or wire severed.";
            return false;
        }

        if (comp.LockedDeviceLinkPorts.Contains(portId))
        {
            error = $"Port '{portId}' is locked by motherboard security.";
            return false;
        }

        var srcPortProto = new ProtoId<SourcePortPrototype>(portId);
        var sinkPortProto = new ProtoId<SinkPortPrototype>(portId);
        var senderGuid = _guid.GetGuid(compUid);
        var payload = new ComputerDeviceLinkPayload(command, argument, senderGuid);

        if (isHostPort)
        {
            if (comp.HostMachine is not { } hostUid || !Exists(hostUid))
            {
                error = "Computer has no represented host device.";
                return false;
            }

            // If target port is a source port on the host, invoke external DeviceLink subscribers on that source port.
            if (_sourceQuery.TryComp(hostUid, out var hostSrc) && _deviceLink.GetSourcePorts((hostUid, hostSrc)).Contains(srcPortProto))
            {
                if (packet != null)
                {
                    _deviceLink.InvokeDirect(hostUid, srcPortProto, packet);
                    LogDeviceLinkPacketTraffic(compUid, hostUid, portId, isOutgoing: true, packet.PacketType, packet, null);
                }
                else
                {
                    _deviceLink.InvokeDirect(hostUid, srcPortProto, payload);
                    if (string.IsNullOrEmpty(command))
                        _deviceLink.SendSignal(hostUid, srcPortProto, true);
                    LogDeviceLinkPacketTraffic(compUid, hostUid, portId, isOutgoing: true, command, null, payload);
                }
                return true;
            }

            // Verify there is an active DeviceLink connection from ComputerCommandSender -> host sink port!
            if (_sinkQuery.TryComp(hostUid, out var hostSink) && Array.Exists(_deviceLink.GetSinkPortIds((hostUid, hostSink)), p => p == sinkPortProto))
            {
                if (!_sourceQuery.TryComp(compUid, out var compSrc) ||
                    !_deviceLink.GetLinks((compUid, compSrc), hostUid).Any(pair => pair.Source == PortComputerCommandSender && pair.Sink == sinkPortProto))
                {
                    error = $"Computer is not DeviceLinked to host sink port '{portId}'.";
                    return false;
                }

                if (packet != null)
                {
                    if (actor != null)
                        packet.SetReference("Actor", actor.Value);
                    LogDeviceLinkPacketTraffic(compUid, hostUid, portId, isOutgoing: true, packet.PacketType, packet, null);
                    _deviceLink.InvokeDirect(compUid, hostUid, sinkPortProto, packet);
                }
                else
                {
                    LogDeviceLinkPacketTraffic(compUid, hostUid, portId, isOutgoing: true, command, null, payload);
                    _deviceLink.InvokeDirect(compUid, hostUid, sinkPortProto, payload);
                }
                return true;
            }

            error = $"Host device does not expose port '{portId}'.";
            return false;
        }

        // Port on the computer entity itself.
        if (_sourceQuery.TryComp(compUid, out var ownSrc) && _deviceLink.GetSourcePorts((compUid, ownSrc)).Contains(srcPortProto))
        {
            if (packet != null)
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, packet.PacketType, packet, null);
                _deviceLink.InvokePort((compUid, ownSrc), srcPortProto, ref packet);
            }
            else if (!string.IsNullOrEmpty(command))
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, command, null, payload);
                _deviceLink.InvokePort((compUid, ownSrc), srcPortProto, ref payload);
            }
            else
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, "signal", null, payload);
                _deviceLink.SendSignal((compUid, ownSrc), srcPortProto, true);
            }

            return true;
        }

        if (_sinkQuery.TryComp(compUid, out var ownSink) && Array.Exists(_deviceLink.GetSinkPortIds((compUid, ownSink)), p => p == sinkPortProto))
        {
            if (packet != null)
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, packet.PacketType, packet, null);
                var sigPkt = new SignalReceivedEvent<ComputerPacket>(sinkPortProto, packet, actor);
                RaiseLocalEvent(compUid, ref sigPkt);
            }
            else
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, command, null, payload);
                var sigPayload = new SignalReceivedEvent<ComputerDeviceLinkPayload>(sinkPortProto, payload, actor);
                RaiseLocalEvent(compUid, ref sigPayload);
            }

            return true;
        }

        error = $"Computer does not expose port '{portId}'.";
        return false;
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

    public bool SendPacketToHost(
        EntityUid compUid,
        string hostSinkPortId,
        ComputerPacket packet,
        EntityUid? actor = null)
    {
        return TryInvokeDeviceLinkPort(
            compUid,
            hostSinkPortId,
            isHostPort: true,
            command: packet.PacketType,
            argument: string.Empty,
            out _,
            actor: actor,
            packet: packet);
    }

    /// <summary>
    /// Resolves an ID card currently inserted into this computer's host PDA, host ID slot,
    /// or modular computer ID slot hardware.
    /// </summary>
    public bool TryGetInsertedIdCard(EntityUid compUid, out EntityUid idCardUid)
    {
        idCardUid = EntityUid.Invalid;
        var cards = GetInsertedIdCards(compUid);
        if (cards.Count == 0)
            return false;

        idCardUid = cards[0];
        return true;
    }

    private bool TryGetSlotSafe(EntityUid uid, string slotId, [NotNullWhen(true)] out ItemSlot? slot)
    {
        slot = null;
        return TryComp<ItemSlotsComponent>(uid, out var slots) &&
               _itemSlots.TryGetSlot((uid, slots), slotId, out slot);
    }

    public List<EntityUid> GetInsertedIdCards(EntityUid compUid)
    {
        var results = new List<EntityUid>();
        if (!_computerQuery.TryComp(compUid, out var comp))
            return results;

        if (comp.HostMachine is { } hostUid && Exists(hostUid))
        {
            if (TryComp<PdaComponent>(hostUid, out var pda))
            {
                var pdaCard = pda.IdSlot.ContainerSlot != null ? pda.IdSlot.Item : pda.ContainedId;
                if (pdaCard is { Valid: true } pId && Exists(pId) && HasComp<IdCardComponent>(pId) && !results.Contains(pId))
                    results.Add(pId);
            }

            if (TryComp<ItemSlotsComponent>(hostUid, out var hostSlots))
            {
                foreach (var slot in hostSlots.Slots.Values)
                {
                    if (slot.Item is { Valid: true } sId && Exists(sId) && HasComp<IdCardComponent>(sId) && !results.Contains(sId))
                        results.Add(sId);
                }
            }
        }

        // ID cards retained by card slot hardware modules (deterministic slot order: SlotIdModule, SlotIdModuleSecondary, then any others).
        var orderedParts = new List<EntityUid>();
        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotIdModule, out var idMod1) && idMod1.Item is { Valid: true } p1)
            orderedParts.Add(p1);
        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotIdModuleSecondary, out var idMod2) && idMod2.Item is { Valid: true } p2)
            orderedParts.Add(p2);
        foreach (var extra in GetInstalledHardwareEntities(compUid).OrderBy(e => e.Id))
        {
            if (!orderedParts.Contains(extra))
                orderedParts.Add(extra);
        }

        foreach (var part in orderedParts)
        {
            if (TryComp<ComputerIdCardSlotModuleComponent>(part, out var reader) &&
                reader.Mode == ComputerCardReaderMode.Slot &&
                TryGetSlotSafe(part, reader.CardSlotId, out var cardSlot) &&
                cardSlot.Item is { Valid: true } slotCard &&
                Exists(slotCard) &&
                HasComp<IdCardComponent>(slotCard) &&
                !results.Contains(slotCard))
            {
                results.Add(slotCard);
            }
        }

        return results;
    }

    /// <summary>
    /// Resolves any physical data disk inserted into the computer's modular disk bay,
    /// its host PDA disk slot, or a host machine's <c>disk_slot</c> / <c>disk</c> slot.
    /// </summary>
    public bool TryGetInsertedDisk(
        EntityUid compUid,
        out EntityUid diskUid,
        [NotNullWhen(true)] out FileSystemComponent? diskFs,
        out string diskName)
    {
        diskUid = EntityUid.Invalid;
        diskFs = null;
        diskName = "Data Disk";

        if (!_computerQuery.TryComp(compUid, out var comp))
            return false;

        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotDiskModule, out var modSlot) &&
            modSlot.Item is { Valid: true } modItem &&
            Exists(modItem))
        {
            if (HasComp<DiskComponent>(modItem) && TryComp<FileSystemComponent>(modItem, out diskFs))
            {
                diskUid = modItem;
                diskName = MetaData(modItem).EntityName;
                return true;
            }

            if (HasComp<ComputerDiskSlotModuleComponent>(modItem) &&
                TryComp<ItemSlotsComponent>(modItem, out var readerSlots))
            {
                foreach (var innerSlot in readerSlots.Slots.Values)
                {
                    if (innerSlot.Item is { Valid: true } innerDisk &&
                        Exists(innerDisk) &&
                        TryComp<FileSystemComponent>(innerDisk, out diskFs))
                    {
                        diskUid = innerDisk;
                        diskName = MetaData(innerDisk).EntityName;
                        return true;
                    }
                }
            }
        }

        if (comp.HostMachine is { Valid: true } hostUid && Exists(hostUid))
        {
            if (TryComp<PdaComponent>(hostUid, out var pda))
            {
                var pdaDisk = pda.DiskSlot.ContainerSlot != null ? pda.DiskSlot.Item : pda.ContainedDisk;
                if (pdaDisk is { Valid: true } pd && Exists(pd) && TryComp<FileSystemComponent>(pd, out diskFs))
                {
                    diskUid = pd;
                    diskName = MetaData(pd).EntityName;
                    return true;
                }
            }

            foreach (var slotId in HostDiskSlotIds)
            {
                if (TryGetSlotSafe(hostUid, slotId, out var hostDiskSlot) &&
                    hostDiskSlot.Item is { Valid: true } hostDisk &&
                    Exists(hostDisk) &&
                    TryComp<FileSystemComponent>(hostDisk, out diskFs))
                {
                    diskUid = hostDisk;
                    diskName = MetaData(hostDisk).EntityName;
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryEjectInsertedDisk(EntityUid compUid, EntityUid? actor, out string message)
    {
        message = string.Empty;
        if (!_computerQuery.TryComp(compUid, out var comp))
        {
            message = "Computer unavailable.";
            return false;
        }

        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotDiskModule, out var modSlot) &&
            modSlot.Item is { Valid: true } modItem &&
            Exists(modItem))
        {
            if (HasComp<DiskComponent>(modItem) && _itemSlots.TryEjectToHands(compUid, modSlot, actor))
            {
                message = $"Ejected {MetaData(modItem).EntityName}.";
                RecalculateHardwareStats(compUid, comp);
                RaiseOsAuthChanged(compUid, comp);
                return true;
            }

            if (HasComp<ComputerDiskSlotModuleComponent>(modItem) &&
                TryComp<ItemSlotsComponent>(modItem, out var readerSlots))
            {
                foreach (var innerSlot in readerSlots.Slots.Values)
                {
                    if (innerSlot.Item is { Valid: true } innerDisk &&
                        _itemSlots.TryEjectToHands(modItem, innerSlot, actor))
                    {
                        message = $"Ejected {MetaData(innerDisk).EntityName}.";
                        RaiseOsAuthChanged(compUid, comp);
                        return true;
                    }
                }
            }
        }

        if (comp.HostMachine is { Valid: true } hostUid && Exists(hostUid))
        {
            if (TryComp<PdaComponent>(hostUid, out var pda) &&
                pda.DiskSlot.Item is { Valid: true } pdaDisk &&
                _itemSlots.TryEjectToHands(hostUid, pda.DiskSlot, actor))
            {
                message = $"Ejected {MetaData(pdaDisk).EntityName}.";
                RaiseOsAuthChanged(compUid, comp);
                return true;
            }

            foreach (var slotId in HostDiskSlotIds)
            {
                if (TryGetSlotSafe(hostUid, slotId, out var hostSlot) &&
                    hostSlot.Item is { Valid: true } hostDisk &&
                    _itemSlots.TryEjectToHands(hostUid, hostSlot, actor))
                {
                    message = $"Ejected {MetaData(hostDisk).EntityName}.";
                    RaiseOsAuthChanged(compUid, comp);
                    return true;
                }
            }
        }

        message = "No data disk inserted.";
        return false;
    }

    public List<(string Key, AccessCodesVirtualFile File)> GetAccessibleAccFiles(EntityUid compUid)
    {
        var results = new List<(string Key, AccessCodesVirtualFile File)>();

        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) && driveUid != null && fs != null)
        {
            foreach (var acc in _fileSystem.GetFilesByType<AccessCodesVirtualFile>(driveUid.Value, fs))
            {
                if (!acc.IsEncrypted)
                    results.Add((acc.FullPath, acc));
            }
        }

        if (TryGetInsertedDisk(compUid, out var diskUid, out var diskFs, out _))
        {
            foreach (var acc in _fileSystem.GetFilesByType<AccessCodesVirtualFile>(diskUid, diskFs))
            {
                if (!acc.IsEncrypted)
                    results.Add(($"disk:{acc.FullPath}", acc));
            }
        }

        return results;
    }

    public bool TryResolveAccFile(
        EntityUid compUid,
        string? pathOrKey,
        out string resolvedKey,
        [NotNullWhen(true)] out AccessCodesVirtualFile? accFile)
    {
        resolvedKey = string.Empty;
        accFile = null;
        if (string.IsNullOrWhiteSpace(pathOrKey))
            return false;

        var trimmed = pathOrKey.Trim();
        var entries = GetAccessibleAccFiles(compUid);
        foreach (var (key, file) in entries)
        {
            if (key.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                file.FullPath.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                file.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                resolvedKey = key;
                accFile = file;
                return true;
            }
        }

        return false;
    }

    public void LogDeviceLinkPacketTraffic(
        EntityUid sourceCompUid,
        EntityUid targetUid,
        string portId,
        bool isOutgoing,
        string command,
        ComputerPacket? packet = null,
        ComputerDeviceLinkPayload? payload = null)
    {
        if (!Exists(sourceCompUid))
            return;

        var effectiveCmd = !string.IsNullOrWhiteSpace(packet?.PacketType)
            ? packet.PacketType
            : !string.IsNullOrWhiteSpace(command)
                ? command
                : "signal";

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SinkPort"] = portId,
            ["Command"] = effectiveCmd
        };
        var editableEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var argDisplayParts = new List<string>();

        if (packet != null)
        {
            foreach (var (k, v) in packet.Data)
            {
                if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                    continue;

                var strVal = ComputerRateLimitSystem.Clamp(v?.ToString() ?? string.Empty, 2048);
                if (string.IsNullOrEmpty(strVal) && k.Equals("Argument", StringComparison.OrdinalIgnoreCase))
                    continue;

                var safeKey = ComputerRateLimitSystem.Clamp(k, 64);
                parameters[safeKey] = strVal;
                editableEntries[safeKey] = strVal;

                var clipped = strVal.Length > 72 ? $"{strVal[..69]}..." : strVal;
                argDisplayParts.Add($"{safeKey}={clipped}");
            }
        }
        else if (payload != null && !string.IsNullOrWhiteSpace(payload.Argument))
        {
            var safeArg = ComputerRateLimitSystem.Clamp(payload.Argument, 256);
            parameters["Argument"] = safeArg;
            editableEntries["Argument"] = safeArg;
            var clippedArg = safeArg.Length > 72 ? $"{safeArg[..69]}..." : safeArg;
            argDisplayParts.Add($"Argument={clippedArg}");
        }

        var isStatusPolling =
            effectiveCmd.Equals("status", StringComparison.OrdinalIgnoreCase) ||
            effectiveCmd.Equals("status_request", StringComparison.OrdinalIgnoreCase) ||
            effectiveCmd.EndsWith("Status", StringComparison.OrdinalIgnoreCase);

        if (isOutgoing && !isStatusPolling)
            editableEntries["Command"] = effectiveCmd;

        var argsText = argDisplayParts.Count > 0 ? $" [{string.Join(", ", argDisplayParts)}]" : string.Empty;
        var summary = ComputerRateLimitSystem.Clamp(
            isOutgoing
                ? $"Sends '{effectiveCmd}' -> {portId}{argsText}"
                : $"Packet received on {portId} ({effectiveCmd}){argsText}",
            512);

        // Persist packet traffic in the computer's /sys/system.log so players can inspect device packet flow.
        if (_fileSystem.TryFindFileSystem(sourceCompUid, out var driveUid, out var fs) && driveUid != null)
        {
            if (!isStatusPolling)
            {
                var tag = isOutgoing ? "PKT-OUT" : "PKT-IN";
                _fileSystem.LogSystemActivity(driveUid.Value, tag, summary, comp: fs);
            }
        }

        var compGuid = _guid.GetGuid(sourceCompUid);
        var targetGuid = Exists(targetUid) ? _guid.GetGuid(targetUid) : "HOST";
        var rawKv = string.Join(";", parameters.Select(kv => $"{kv.Key}={kv.Value}"));

        var netPkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = isOutgoing ? compGuid : targetGuid,
            TargetAddress = isOutgoing ? targetGuid : compGuid,
            Protocol = isOutgoing ? $"DEVLINK:{portId}" : $"DEVLINK-RX:{portId}",
            PayloadSummary = summary,
            RawPayload = rawKv,
            ByteSize = Math.Max(64, summary.Length * 2 + 32),
            Timestamp = _timing.CurTime,
            IsPlayerRelevant = !isStatusPolling,
            IsEditable = isOutgoing && !isStatusPolling,
            Parameters = parameters,
            EditableEntries = editableEntries
        };

        _bandwidth.StorePacket(sourceCompUid, netPkt);

        if (_computerQuery.TryComp(sourceCompUid, out var comp) &&
            _statsQuery.TryComp(sourceCompUid, out var stats) &&
            stats.HasNetworkCard &&
            !comp.NetworkWireCut &&
            comp.IsPowered)
        {
            _bandwidth.LogPacketToRouters(netPkt, senderUid: sourceCompUid);
        }
    }

    private void RelayDeviceLinkToPrograms(
        EntityUid compUid,
        EntityUid sourceEntity,
        string port,
        EntityUid? trigger,
        ComputerDeviceLinkPayload? payload,
        ComputerPacket? packet,
        bool? boolSignal)
    {
        if (!_computerQuery.TryComp(compUid, out var comp) || !comp.IsBooted)
            return;

        if (!comp.AllowDeviceLink || comp.DeviceLinkWireCut)
            return;

        if (packet != null || payload != null)
        {
            var sender = trigger is { Valid: true } trig ? trig : sourceEntity;
            LogDeviceLinkPacketTraffic(compUid, sender, port, isOutgoing: false, packet?.PacketType ?? payload?.Command ?? "signal", packet, payload);
        }

        if (packet != null)
            RaiseLocalEvent(new ComputerSinkPacketReceivedEvent(compUid, sourceEntity, port, packet));

        var ev = new ProgramDeviceLinkReceivedEvent(compUid, sourceEntity, port, trigger, payload, packet, boolSignal);
        foreach (var progUid in comp.RunningPrograms.ToList())
        {
            if (Exists(progUid))
                RaiseLocalEvent(progUid, ref ev);
        }
    }

    public bool ExecuteComputerCommand(EntityUid compUid, string commandText, out string output, EntityUid? actor = null)
    {
        output = string.Empty;
        if (!_computerQuery.TryComp(compUid, out var comp))
            return false;

        var parts = commandText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        var cmd = parts[0].ToLowerInvariant();
        if (cmd is "ports" or "who-linked" or "devlink" or "port")
        {
            if (parts.Length == 1 || cmd == "ports" || (parts.Length > 1 && parts[1].ToLowerInvariant() is "list" or "scan"))
            {
                var ports = GetMirroredPorts(compUid, comp);
                if (ports.Count == 0)
                {
                    output = "No DeviceLink ports exposed on computer or host device.";
                    return true;
                }

                var lines = new List<string> { $"DeviceLink Ports ({ports.Count}):" };
                foreach (var p in ports)
                {
                    var scope = p.IsHostPort ? "HOST" : "COMP";
                    var dir = p.IsSource ? "OUT" : "IN ";
                    var links = p.LinkedTargets.Count > 0 ? string.Join(", ", p.LinkedTargets) : "(unlinked)";
                    lines.Add($"  [{scope} {dir}] {p.PortId} - {p.PortName} -> {links}");
                }
                output = string.Join("\n", lines);
                return true;
            }

            var sub = parts[1].ToLowerInvariant();
            if (sub is "trigger" or "send" && parts.Length >= 3)
            {
                var portName = parts[2];
                var portCmd = parts.Length >= 4 ? parts[3] : string.Empty;
                var portArg = parts.Length >= 5 ? string.Join(" ", parts.Skip(4)) : string.Empty;

                var mirrored = GetMirroredPorts(compUid, comp);
                var match = mirrored.FirstOrDefault(p => p.PortId.Equals(portName, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                {
                    output = $"devlink: unknown port '{portName}'.";
                    return true;
                }

                var pkt = BuildCommandPacket(portCmd, portArg);
                if (TryInvokeDeviceLinkPort(compUid, match.PortId, match.IsHostPort, portCmd, portArg, out var err, actor, pkt))
                {
                    output = $"Invoked {(match.IsHostPort ? "host" : "computer")} port '{match.PortId}'.";
                }
                else
                {
                    output = $"devlink error: {err}";
                }
                return true;
            }

            if (sub == "rebind")
            {
                if (comp.HostMachine is { } hm && Exists(hm))
                {
                    BindHostDeviceLinks(hm, compUid);
                    output = "Rebound internal DeviceLink bridge between computer and host device.";
                }
                else
                {
                    output = "Computer has no host device to bind.";
                }
                return true;
            }

            output = "Usage: devlink [list | trigger <port> | send <port> <cmd> [arg] | rebind]";
            return true;
        }

        if (cmd is "apc" or "atmos" or "lathe" or "cryo" or "clone")
        {
            var sinkPort = cmd switch
            {
                "apc" => "ApcCommandSink",
                "atmos" => "AirAlarmCommandSink",
                "cryo" => "CryoPodCommandSink",
                "clone" => "MachineCommandReceiver",
                _ => "AutolatheCommandSink"
            };
            var action = parts.Length > 1 ? parts[1] : "status";
            var arg = parts.Length > 2 ? string.Join(" ", parts.Skip(2)) : string.Empty;

            var pkt = BuildCommandPacket(action, arg);
            if (TryInvokeDeviceLinkPort(compUid, sinkPort, isHostPort: true, action, arg, out var err, actor, pkt))
                output = $"Dispatched DeviceLink '{action}' -> {sinkPort}.";
            else
                output = $"DeviceLink error ({sinkPort}): {err}";
            return true;
        }

        var ev = new ExecuteComputerCommandEvent(compUid, commandText);
        RaiseLocalEvent(compUid, ref ev);
        if (ev.Handled)
        {
            output = ev.Output;
            return true;
        }

        return false;
    }

    private static ComputerPacket? BuildCommandPacket(string command, string rawArg)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var pkt = new ComputerPacket(command);
        if (string.IsNullOrWhiteSpace(rawArg))
            return pkt;

        var positional = new List<string>();
        var tokens = rawArg.Split(new[] { ' ', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var tok in tokens)
        {
            var eqIdx = tok.IndexOf('=');
            if (eqIdx > 0)
            {
                var k = tok[..eqIdx].Trim();
                var v = tok[(eqIdx + 1)..].Trim();
                if (!string.IsNullOrEmpty(k))
                    pkt.Set(k, v);
            }
            else
            {
                positional.Add(tok);
            }
        }

        if (positional.Count > 0)
            pkt.Set("Argument", string.Join(" ", positional));

        return pkt;
    }
}
