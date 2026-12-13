using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.ScreenSharing;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.ScreenSharing;
using Content.Shared._Oxyd.Computers.Tools;
using Content.Shared.Access.Systems;
using Content.Shared.Lock;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Programs;

[RegisterComponent]
public sealed partial class ActivePhysicalTerminalLinkComponent : Component
{
    public TimeSpan NextCheck;
}

/// <summary>
/// Interactive NTOS shell, SSH client, network file transfer (scp/put),
/// DeviceLink terminal CLI, and live remote Screen-Sharing host.
/// Delivers direct BUI states on <see cref="ProgramUiKey.Key"/>.
/// </summary>
public sealed partial class TerminalSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private SharedDeviceGuidSystem _guid = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private ServerRemoteScreenSystem _remoteScreen = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private AccessReaderSystem _access = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<PhysicalDebugControllerComponent> _debugControllerQuery = default!;

    private const int MaxPasswordLength = 64;
    private const int MaxCommandLength = 512;
    private const int MaxHistoryLineLength = 512;
    private const int MaxHistoryTotalChars = 16384;
    private const int MaxKeyLabelLength = 64;
    private const int MaxRemoteUserLength = 32;
    private const int MaxDirectoryLength = 128;

    private readonly HashSet<EntityUid> _updating = new();

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<TerminalProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<TerminalExecuteCommandMessage>(OnExecuteCommand);
            subs.Event<TerminalRemoteScreenActionMessage>(OnRemoteScreenAction);
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnBuiClosed);
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var now = _timing.CurTime;
        var query = EntityQueryEnumerator<ActivePhysicalTerminalLinkComponent, TerminalProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var active, out var comp, out var prog))
        {
            if (now < active.NextCheck)
                continue;

            active.NextCheck = now + TimeSpan.FromSeconds(0.25);

            if (!comp.IsPhysicalLink ||
                comp.PhysicalTargetComputer is not { Valid: true } ||
                prog.Computer is not { Valid: true } localCompUid ||
                !Exists(localCompUid))
            {
                RemCompDeferred<ActivePhysicalTerminalLinkComponent>(progUid);
                continue;
            }

            if (!IsPhysicalLinkActive(localCompUid, comp, out _, out var physErr))
            {
                DetachRemoteScreenSession(progUid, comp, forceDetachAll: true);
                comp.IsPhysicalLink = false;
                comp.PhysicalTargetComputer = null;
                SetConnectedRemoteGuid(progUid, comp, null);
                comp.AwaitingPassword = false;
                comp.PendingAuthGuid = null;
                comp.PendingAuthUser = null;
                comp.SshLocalMode = false;
                comp.History.Add($"jtag: {physErr}");

                if (_computerQuery.TryComp(localCompUid, out var localOxyd) &&
                    localOxyd.HostMachine is { Valid: true } ctrlHost &&
                    _debugControllerQuery.TryComp(ctrlHost, out var dbgCtrl) &&
                    dbgCtrl.LinkedTargetComputer != null)
                {
                    dbgCtrl.LinkedTargetComputer = null;
                    Dirty(ctrlHost, dbgCtrl);
                }

                RemCompDeferred<ActivePhysicalTerminalLinkComponent>(progUid);
                UpdateTerminalUi(progUid);
            }
        }
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<TerminalProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateTerminalUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<TerminalProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateTerminalUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnDeactivated(Entity<TerminalProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        DetachRemoteScreenSession(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnTerminated(Entity<TerminalProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        DetachRemoteScreenSession(ent.Owner, ent.Comp);
        _bandwidth.CancelTransfersForProgram(ent.Owner);
        RemCompDeferred<ActivePhysicalTerminalLinkComponent>(ent.Owner);
    }

    private void OnBuiOpened(Entity<TerminalProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateTerminalUi(ent.Owner);
    }

    private void OnBuiClosed(Entity<TerminalProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        DetachRemoteScreenSession(ent.Owner, ent.Comp, args.Actor);
        UpdateTerminalUi(ent.Owner);
    }

    private void DetachRemoteScreenSession(
        EntityUid progUid,
        TerminalProgramComponent comp,
        EntityUid? actor = null,
        bool forceDetachAll = false)
    {
        comp.ActiveViewers.RemoveWhere(v => !Exists(v) || TerminatingOrDeleted(v));

        EntityUid targetUid = default;
        var hasTarget = comp.IsPhysicalLink && comp.PhysicalTargetComputer is { Valid: true } physTarget && Exists(physTarget);
        if (hasTarget)
        {
            targetUid = comp.PhysicalTargetComputer!.Value;
        }
        else if (comp.ConnectedRemoteGuid != null && _router.TryFindDeviceByGuid(comp.ConnectedRemoteGuid, out targetUid))
        {
            hasTarget = true;
        }

        if (forceDetachAll || actor == null)
        {
            if (hasTarget)
            {
                if (actor != null)
                    _remoteScreen.DetachViewer(progUid, actor, targetUid);

                foreach (var v in comp.ActiveViewers)
                    _remoteScreen.DetachViewer(progUid, v, targetUid);

                _remoteScreen.DetachViewer(progUid, null, targetUid);
            }

            comp.ActiveViewers.Clear();
            comp.IsScreenAttached = false;
            _computer.SetProgramDynamicCpuBonus(progUid, 0f);
            return;
        }

        if (hasTarget)
            _remoteScreen.DetachViewer(progUid, actor, targetUid);

        comp.ActiveViewers.Remove(actor.Value);
        if (comp.ActiveViewers.Count == 0)
        {
            comp.IsScreenAttached = false;
            _computer.SetProgramDynamicCpuBonus(progUid, 0f);
        }
    }

    /// <summary>
    /// Attaches a Terminal directly to a target computer over a physical diagnostic JTAG link
    /// (no Network Card or Station Network Router required).
    /// </summary>
    public bool ConnectPhysicalTarget(
        EntityUid progUid,
        EntityUid localCompUid,
        EntityUid targetCompUid,
        EntityUid user,
        float maxRange,
        out string message)
    {
        message = string.Empty;
        if (!TryComp<TerminalProgramComponent>(progUid, out var comp) ||
            !_computerQuery.TryComp(targetCompUid, out var targetOxyd))
        {
            message = "Target does not contain a compatible computer controller.";
            return false;
        }

        if (TryComp<ComputerDataPortComponent>(targetCompUid, out var port) && !port.Enabled)
        {
            message = "Target diagnostic data port is disabled.";
            return false;
        }

        if (targetOxyd.PowerWireCut)
        {
            message = "Target computer power bus is severed.";
            return false;
        }

        DetachRemoteScreenSession(progUid, comp, forceDetachAll: true);

        var targetGuid = _guid.GetGuid(targetCompUid);
        var targetName = targetOxyd.HostMachine is { Valid: true } hm && Exists(hm)
            ? MetaData(hm).EntityName
            : MetaData(targetCompUid).EntityName;

        comp.IsPhysicalLink = true;
        comp.PhysicalTargetComputer = targetCompUid;
        comp.PhysicalMaxRange = Math.Max(1.5f, maxRange);
        comp.SshLocalMode = false;
        comp.RemoteDirectory = "/";

        if (Exists(user))
            comp.ActiveViewers.Add(user);

        // Respect explicit software lock on target (prompt for password unless unlocked via ID/key).
        if (targetOxyd.SoftwareLocked)
        {
            var hasKey = !string.IsNullOrEmpty(targetOxyd.LockKeySecret) &&
                         _computer.TryFindMatchingKeyFile(localCompUid, targetOxyd.LockKeySecret, includeLocalHdd: true, out _);
            var hasId = targetOxyd.RequiredAccessTags.Count > 0 &&
                        OxydComputerSystem.SatisfiesRequiredAccess(targetOxyd, _computer.CollectAvailableAccessTags(localCompUid, user));

            if (!hasKey && !hasId)
            {
                if (!string.IsNullOrEmpty(targetOxyd.LockPassword) ||
                    !string.IsNullOrEmpty(targetOxyd.SshPassword) ||
                    !string.IsNullOrEmpty(targetOxyd.LockKeySecret))
                {
                    SetConnectedRemoteGuid(progUid, comp, null);
                    comp.PendingAuthGuid = targetGuid;
                    comp.PendingAuthUser = "diag";
                    comp.AwaitingPassword = true;
                    comp.History.Add($"=== JTAG LINK: {targetName} [{targetGuid}] ===");
                    comp.History.Add($"diag@{targetGuid}'s password:");
                    EnsureComp<ActivePhysicalTerminalLinkComponent>(progUid).NextCheck = _timing.CurTime + TimeSpan.FromSeconds(0.25);
                    UpdateTerminalUi(progUid);
                    message = $"Linked to {targetName} (authentication required).";
                    return true;
                }

                comp.IsPhysicalLink = false;
                comp.PhysicalTargetComputer = null;
                SetConnectedRemoteGuid(progUid, comp, null);
                comp.History.Add($"jtag: {targetName} [{targetGuid}] is software-locked (required ID clearance missing).");
                UpdateTerminalUi(progUid);
                message = $"{targetName} is locked — insufficient clearance.";
                return false;
            }
        }

        comp.AwaitingPassword = false;
        comp.PendingAuthGuid = null;
        comp.PendingAuthUser = null;
        SetConnectedRemoteGuid(progUid, comp, targetGuid);
        comp.ConnectedRemoteUser = "diag";
        comp.ConnectedRemoteLockEpoch = targetOxyd.LockEpoch;

        if (_fileSystem.TryFindFileSystem(targetCompUid, out var remDrive, out _))
            _fileSystem.LogSystemActivity(remDrive.Value, "JTAG-IN", $"Physical diagnostic link opened by {_guid.GetGuid(localCompUid)}");

        comp.History.Add("=== PHYSICAL DIAGNOSTIC LINK ESTABLISHED ===");
        comp.History.Add($"Connected via JTAG data port to {targetName} [{targetGuid}].");
        comp.History.Add("Type 'help' for commands, 'screen open' for live display, or 'exit' to disconnect.");
        EnsureComp<ActivePhysicalTerminalLinkComponent>(progUid).NextCheck = _timing.CurTime + TimeSpan.FromSeconds(0.25);
        UpdateTerminalUi(progUid);

        message = $"Linked diagnostic terminal to {targetName} [{targetGuid}].";
        return true;
    }

    private EntityUid ResolvePhysicalAnchor(EntityUid compUid)
    {
        if (_computerQuery.TryComp(compUid, out var comp) &&
            comp.HostMachine is { Valid: true } hm &&
            Exists(hm))
        {
            return hm;
        }

        return compUid;
    }

    private bool IsPhysicalLinkActive(
        EntityUid localCompUid,
        TerminalProgramComponent comp,
        out EntityUid targetUid,
        out string error)
    {
        targetUid = default;
        error = string.Empty;

        if (!comp.IsPhysicalLink || comp.PhysicalTargetComputer is not { Valid: true } phys || !Exists(phys))
        {
            error = "Physical link inactive or target lost.";
            return false;
        }

        if (!_computerQuery.TryComp(phys, out var targetOxyd))
        {
            error = "Target computer unavailable.";
            return false;
        }

        if (TryComp<ComputerDataPortComponent>(phys, out var port) && !port.Enabled)
        {
            error = "Target diagnostic data port disabled.";
            return false;
        }

        if (targetOxyd.PowerWireCut)
        {
            error = "Target computer power bus severed.";
            return false;
        }

        var localAnchor = ResolvePhysicalAnchor(localCompUid);
        var targetAnchor = ResolvePhysicalAnchor(phys);
        var localCoords = _transform.GetMapCoordinates(localAnchor);
        var targetCoords = _transform.GetMapCoordinates(targetAnchor);
        if (localCoords.MapId != targetCoords.MapId ||
            (localCoords.Position - targetCoords.Position).Length() > comp.PhysicalMaxRange)
        {
            error = "Physical cable link disconnected (moved out of range).";
            return false;
        }

        targetUid = phys;
        return true;
    }

    private void OnExecuteCommand(Entity<TerminalProgramComponent> ent, ref TerminalExecuteCommandMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computerQuery.TryComp(compUid, out var oxydComp))
            return;

        var isLocalExecution = ent.Comp.ConnectedRemoteGuid == null || ent.Comp.SshLocalMode;
        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason, checkHostLock: isLocalExecution))
        {
            ent.Comp.History.Add(blockReason);
            UpdateTerminalUi(ent.Owner);
            return;
        }

        if (oxydComp.DisableLocalShell && isLocalExecution)
        {
            ent.Comp.History.Add("LOCAL SHELL DISABLED ON THIS CONTROLLER.");
            UpdateTerminalUi(ent.Owner);
            return;
        }

        var input = ComputerRateLimitSystem.Clamp((args.CommandText ?? string.Empty).Trim(), MaxCommandLength);
        if (string.IsNullOrEmpty(input))
            return;

        var firstToken = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        var termRateKey = firstToken switch
        {
            "reboot" or "run" or "kill" or "boot" or "write" or "rm" or "keygen" => ComputerRateLimitSystem.KeyEntityAction,
            "scan" or "arp" or "netprobe" or "netquery" => ComputerRateLimitSystem.KeyScan,
            "scp" or "fetch" or "upload" or "put" => ComputerRateLimitSystem.KeyNetworkTransfer,
            _ => ComputerRateLimitSystem.KeyGeneral
        };
        if (!_rateLimit.TryConsume(args.Actor, termRateKey))
            return;

        if (Exists(args.Actor))
            ent.Comp.ActiveViewers.Add(args.Actor);

        var comp = ent.Comp;
        var localGuid = _guid.GetGuid(compUid);

        if (comp.AwaitingPassword)
        {
            comp.History.Add("********");
            HandlePasswordAuth(ent.Owner, compUid, comp, input, args.Actor);
            UpdateTerminalUi(ent.Owner);
            return;
        }

        var prompt = BuildPrompt(localGuid, comp);
        comp.History.Add($"{prompt}{input}");

        if (comp.ConnectedRemoteGuid != null && !comp.SshLocalMode)
            HandleRemoteSshCommand(ent.Owner, compUid, comp, input, args.Actor);
        else
            HandleLocalCommand(ent.Owner, compUid, comp, input, args.Actor);

        UpdateTerminalUi(ent.Owner);
    }

    private void OnRemoteScreenAction(Entity<TerminalProgramComponent> ent, ref TerminalRemoteScreenActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            return;
        }

        if (args.Action == "detach")
        {
            DetachRemoteScreenSession(ent.Owner, ent.Comp, args.Actor, forceDetachAll: true);
            if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid && ent.Comp.ConnectedRemoteGuid != null)
            {
                var localGuid = _guid.GetGuid(compUid);
                _router.UnregisterActiveConnection(compUid, $"SCREEN-{localGuid}-{ent.Comp.ConnectedRemoteGuid}");
                ent.Comp.History.Add($"Remote display stream detached from [{ent.Comp.ConnectedRemoteGuid}].");
            }
            UpdateTerminalUi(ent.Owner);
        }
    }

    public void SetConnectedRemoteGuid(EntityUid progUid, TerminalProgramComponent comp, string? targetGuid)
    {
        comp.ConnectedRemoteGuid = targetGuid;
        if (!string.IsNullOrEmpty(targetGuid))
            EnsureComp<ActiveRemoteTerminalSessionComponent>(progUid);
        else
            RemCompDeferred<ActiveRemoteTerminalSessionComponent>(progUid);
    }

    public void UpdateTerminalUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!_updating.Add(progUid))
            return;

        try
        {
            if (!TryComp<TerminalProgramComponent>(progUid, out var comp) ||
                !_programQuery.TryComp(progUid, out var prog) ||
                prog.Computer is not { } compUid)
            {
                return;
            }

            for (var i = 0; i < comp.History.Count; i++)
            {
                if (comp.History[i].Length > MaxHistoryLineLength)
                    comp.History[i] = comp.History[i][..MaxHistoryLineLength];
            }

            while (comp.History.Count > 100)
                comp.History.RemoveAt(0);

            var totalChars = 0;
            for (var i = 0; i < comp.History.Count; i++)
                totalChars += comp.History[i].Length;

            while (totalChars > MaxHistoryTotalChars && comp.History.Count > 1)
            {
                totalChars -= comp.History[0].Length;
                comp.History.RemoveAt(0);
            }

            var localGuid = _guid.GetGuid(compUid);
            RemoteScreenState? remoteScreen = null;

            var viewer = comp.ActiveViewers.FirstOrDefault(v => Exists(v));
            if (comp.IsScreenAttached &&
                comp.ConnectedRemoteGuid != null &&
                viewer.IsValid())
            {
                EntityUid screenTargetUid = default;
                var hasScreenTarget = comp.IsPhysicalLink &&
                                      IsPhysicalLinkActive(compUid, comp, out screenTargetUid, out _);
                if (!hasScreenTarget && !comp.IsPhysicalLink)
                    hasScreenTarget = _router.TryFindDeviceByGuid(comp.ConnectedRemoteGuid, out screenTargetUid);

                if (hasScreenTarget && _remoteScreen.TryBuildRemoteScreenState(progUid, screenTargetUid, viewer, out remoteScreen, out _))
                {
                    if (!comp.IsPhysicalLink)
                        _bandwidth.RecordScreenSharingBandwidth(screenTargetUid, compUid, 256);
                }
                else
                {
                    comp.IsScreenAttached = false;
                    _computer.SetProgramDynamicCpuBonus(progUid, 0f);
                }
            }

            var hasNic = _router.HasActiveNetworkCard(compUid);
            var routerOnline = hasNic && _router.IsNetworkConnected(compUid);
            var networkLabel = comp.IsPhysicalLink && comp.ConnectedRemoteGuid != null
                ? $"JTAG CABLE -> {comp.ConnectedRemoteGuid}"
                : routerOnline
                    ? _router.GetConnectedNetworkLabel(compUid)
                    : null;

            var state = new TerminalUiState(
                new List<string>(comp.History),
                BuildPrompt(localGuid, comp),
                localGuid,
                comp.ConnectedRemoteGuid,
                comp.AwaitingPassword,
                comp.SshLocalMode,
                comp.IsScreenAttached,
                hasNic,
                routerOnline,
                remoteScreen,
                networkLabel,
                comp.IsPhysicalLink);

            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _ui.SetUiState(progUid, ProgramUiKey.Key, state);
        }
        finally
        {
            _updating.Remove(progUid);
        }
    }
}
