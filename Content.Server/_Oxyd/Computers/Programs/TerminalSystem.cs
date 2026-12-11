using System.Linq;
using System.Numerics;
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
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Lock;
using Content.Shared.StationRecords;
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
                comp.ConnectedRemoteGuid = null;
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
                    comp.ConnectedRemoteGuid = null;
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
                comp.ConnectedRemoteGuid = null;
                comp.History.Add($"jtag: {targetName} [{targetGuid}] is software-locked (required ID clearance missing).");
                UpdateTerminalUi(progUid);
                message = $"{targetName} is locked — insufficient clearance.";
                return false;
            }
        }

        comp.AwaitingPassword = false;
        comp.PendingAuthGuid = null;
        comp.PendingAuthUser = null;
        comp.ConnectedRemoteGuid = targetGuid;
        comp.ConnectedRemoteUser = "diag";
        comp.ConnectedRemoteLockEpoch = targetOxyd.LockEpoch;

        if (_fileSystem.TryFindFileSystem(targetCompUid, out var remDrive, out _))
            _fileSystem.LogSystemActivity(remDrive.Value, "JTAG-IN", $"Physical diagnostic link opened by {_guid.GetGuid(localCompUid)}");

        comp.History.Add($"=== PHYSICAL DIAGNOSTIC LINK ESTABLISHED ===");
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

    private void HandlePasswordAuth(EntityUid progUid, EntityUid compUid, TerminalProgramComponent comp, string password, EntityUid actor)
    {
        comp.AwaitingPassword = false;
        var targetGuid = comp.PendingAuthGuid;
        var targetUser = comp.PendingAuthUser ?? "admin";
        comp.PendingAuthGuid = null;
        comp.PendingAuthUser = null;

        EntityUid targetUid;
        if (comp.IsPhysicalLink)
        {
            if (!IsPhysicalLinkActive(compUid, comp, out targetUid, out var physErr))
            {
                comp.IsPhysicalLink = false;
                comp.PhysicalTargetComputer = null;
                comp.History.Add($"jtag: {physErr}");
                return;
            }
        }
        else
        {
            if (string.IsNullOrEmpty(targetGuid) || !_router.TryFindDeviceByGuid(targetGuid, out targetUid))
            {
                comp.History.Add("ssh: Host lost during authentication.");
                return;
            }

            if (!_router.AreEndpointsConnected(compUid, targetUid, out _, out var connErr))
            {
                comp.History.Add($"ssh: {connErr}");
                return;
            }
        }

        if (!_computerQuery.TryComp(targetUid, out var targetOxyd))
        {
            comp.History.Add("Permission denied, please try again.");
            return;
        }

        if (!comp.IsPhysicalLink && !_computer.IsRemoteControlAllowed(targetUid, targetOxyd))
        {
            comp.History.Add($"ssh: connect to {targetGuid} refused (remote control disabled).");
            return;
        }

        if (!comp.IsPhysicalLink && !_dataServer.CanAuthenticateRemotely(targetUid))
        {
            comp.History.Add($"ssh: connect to {targetGuid} refused (server disallows remote authentication).");
            return;
        }

        if (!comp.IsPhysicalLink &&
            _dataServer.TryGetDataServer(targetUid, out var targetDataServer) &&
            !targetDataServer.Comp.AllowRemoteAuth &&
            !_dataServer.HasSystemAdminAccess(compUid, actor))
        {
            comp.History.Add("Permission denied (Data Server requires System Administrator access + password).");
            return;
        }

        var validPassword =
            (!string.IsNullOrEmpty(targetOxyd.SshPassword) && string.Equals(targetOxyd.SshPassword, password, StringComparison.Ordinal)) ||
            (!string.IsNullOrEmpty(targetOxyd.LockPassword) && string.Equals(targetOxyd.LockPassword, password, StringComparison.Ordinal)) ||
            (!string.IsNullOrEmpty(targetOxyd.LockKeySecret) && string.Equals(targetOxyd.LockKeySecret, password, StringComparison.Ordinal));

        if (!validPassword)
        {
            comp.History.Add("Permission denied, please try again.");
            return;
        }

        if (comp.IsPhysicalLink)
        {
            comp.ConnectedRemoteGuid = targetGuid;
            comp.ConnectedRemoteUser = targetUser;
            comp.ConnectedRemoteLockEpoch = targetOxyd.LockEpoch;
            comp.SshLocalMode = false;
            comp.RemoteDirectory = "/";
            comp.History.Add($"Physical diagnostic link authenticated to {MetaData(targetUid).EntityName} [{targetGuid}].");
            comp.History.Add("Type 'help' for commands or 'screen open' to stream live display.");
            return;
        }

        EstablishSshSession(progUid, compUid, comp, targetUid, targetGuid!, targetUser);
    }

    private void EstablishSshSession(EntityUid progUid, EntityUid compUid, TerminalProgramComponent comp, EntityUid targetUid, string targetGuid, string user)
    {
        var localGuid = _guid.GetGuid(compUid);

        if (comp.ConnectedRemoteGuid != null && !comp.ConnectedRemoteGuid.Equals(targetGuid, StringComparison.OrdinalIgnoreCase))
        {
            DetachRemoteScreenSession(progUid, comp);
            _router.UnregisterActiveConnection(compUid, $"SSH-{localGuid}-{comp.ConnectedRemoteGuid}");
            _router.UnregisterActiveConnection(compUid, $"SCREEN-{localGuid}-{comp.ConnectedRemoteGuid}");
        }

        comp.IsPhysicalLink = false;
        comp.PhysicalTargetComputer = null;
        comp.ConnectedRemoteGuid = targetGuid;
        comp.ConnectedRemoteUser = user;
        comp.ConnectedRemoteLockEpoch = _computerQuery.TryComp(targetUid, out var targetOxydComp)
            ? targetOxydComp.LockEpoch
            : 0;
        comp.SshLocalMode = false;
        comp.RemoteDirectory = "/";

        if (_computerQuery.TryComp(compUid, out var localOxyd))
            localOxyd.AuthenticatedRemoteServerGuids.Add(targetGuid);

        _router.RegisterActiveConnection(compUid, localGuid, targetGuid, "SSH", $"SSH ({user}@{targetGuid})");

        if (_fileSystem.TryFindFileSystem(compUid, out var localDrive, out _))
            _fileSystem.LogSystemActivity(localDrive.Value, "SSH-OUT", $"Opened SSH session to {targetGuid}");
        if (_fileSystem.TryFindFileSystem(targetUid, out var remDrive, out _))
            _fileSystem.LogSystemActivity(remDrive.Value, "SSH-IN", $"Accepted SSH session from {localGuid}");

        comp.History.Add($"Connected to {MetaData(targetUid).EntityName} [{targetGuid}].");
        comp.History.Add("Type 'help' for remote commands or 'screen open' to stream live display.");
    }

    private bool RequireNetwork(EntityUid compUid, TerminalProgramComponent comp)
    {
        if (!_router.HasActiveNetworkCard(compUid))
        {
            comp.History.Add("net: No active network card installed (or network wire severed).");
            return false;
        }

        if (!_router.IsNetworkConnected(compUid))
        {
            comp.History.Add("net: Network unreachable — router offline or GUID blacklisted.");
            return false;
        }

        return true;
    }

    private void HandleLocalCommand(EntityUid progUid, EntityUid compUid, TerminalProgramComponent comp, string input, EntityUid actor)
    {
        var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();
        var localGuid = _guid.GetGuid(compUid);

        switch (cmd)
        {
            case "help":
                comp.History.Add("NTOS Local Commands:");
                comp.History.Add("  ls [dir] | cd <dir> | pwd       - Browse drive");
                comp.History.Add("  cat <f> | write <f> <txt> | rm  - Read, write, delete files");
                comp.History.Add("  fpos <file> <pos|up|down|...>   - Reorder files on drive");
                comp.History.Add("  disk [ls|pull|push|cat|eject]   - Access inserted disk");
                comp.History.Add("  run <f.nte> | ps | kill <id>    - Run/manage programs");
                comp.History.Add("  view [app|pid|boot] | boot <os> - Screen focus / switch OS");
                comp.History.Add("  hw | lock | reboot              - Hardware, lock, reboot");
                comp.History.Add("  devlink | apc | atmos | lathe | cryo | clone - DeviceLink control");
                comp.History.Add("  ifconfig | ping <guid> | scan   - Network diagnostics");
                comp.History.Add("  locate <guid|dns>               - Query GPS grid-local coordinates");
                comp.History.Add("  net [list|auto|<ssid> [pw]]     - Connect to wireless network");
                comp.History.Add("  netprobe | netquery | discoverable - Probe & visibility");
                comp.History.Add("  ssh <guid> | auth <guid> [...]  - Remote shell & ID auth");
                comp.History.Add("  passwd [pass] | keygen          - SSH password & key files");
                comp.History.Add("  switch | clear | exit           - Remote context / clear / exit");
                break;

            case "clear":
                comp.History.Clear();
                break;

            case "switch":
            case "remote":
                if (comp.ConnectedRemoteGuid != null)
                {
                    comp.SshLocalMode = false;
                    comp.History.Add($"Switched context to remote host [{comp.ConnectedRemoteGuid}].");
                }
                else
                {
                    comp.History.Add("No active SSH session.");
                }
                break;

            case "pwd":
                comp.History.Add(comp.CurrentDirectory);
                break;

            case "cd":
                comp.CurrentDirectory = NormalizeDir(comp.CurrentDirectory, parts.Length > 1 ? parts[1] : "/");
                break;

            case "ls":
                var dirFilter = parts.Length > 1 ? NormalizeDir(comp.CurrentDirectory, parts[1]) : comp.CurrentDirectory;
                AppendDirectoryListing(compUid, dirFilter, comp);
                break;

            case "cat" when parts.Length > 1:
                AppendCatFile(compUid, ResolvePath(comp.CurrentDirectory, parts[1]), comp);
                break;

            case "write" when parts.Length >= 3:
                WriteTextFileCmd(compUid, compUid, ResolvePath(comp.CurrentDirectory, parts[1]), string.Join(" ", parts.Skip(2)), comp, actor);
                break;

            case "rm" when parts.Length > 1:
                DeleteFileCmd(compUid, compUid, ResolvePath(comp.CurrentDirectory, parts[1]), comp, actor);
                break;

            case "fpos":
            case "order":
            case "mvpos":
                HandleFilePositionCommand(compUid, compUid, parts.Skip(1).ToArray(), comp.CurrentDirectory, comp, actor);
                break;

            case "disk":
                HandleDiskCommand(compUid, compUid, parts.Skip(1).ToArray(), comp.CurrentDirectory, comp, actor);
                break;

            case "pull":
                HandleDiskCommand(compUid, compUid, new[] { "pull" }.Concat(parts.Skip(1)).ToArray(), comp.CurrentDirectory, comp, actor);
                break;

            case "dlaccess":
                HandleDownloadAccessCommand(compUid, compUid, parts.Skip(1).ToArray(), comp, actor);
                break;

            case "ps":
            case "tasks":
                AppendProcessList(compUid, comp, localGuid);
                break;

            case "kill" when parts.Length > 1:
                if (int.TryParse(parts[1], out var pid) &&
                    _computerQuery.TryComp(compUid, out var kComp))
                {
                    var match = kComp.RunningPrograms.FirstOrDefault(p => p.Id == pid);
                    if (match.IsValid() && _computer.CloseProgram(compUid, match, kComp))
                        comp.History.Add($"Terminated PID {pid}.");
                    else
                        comp.History.Add($"Unable to terminate PID {pid} (boot process is protected).");
                }
                break;

            case "run" when parts.Length > 1:
                if (_computer.TryLaunchExecutable(compUid, parts[1], out var launched, out var runErr, actor))
                    comp.History.Add($"Started {parts[1]} (PID {launched.Value.Id}).");
                else
                    comp.History.Add($"exec: {runErr}");
                break;

            case "view":
            case "fg":
            case "show":
                HandleViewCommand(compUid, comp, parts.Skip(1).ToArray(), actor);
                break;

            case "reboot":
                _computer.RebootComputer(compUid);
                comp.History.Add("System rebooted.");
                break;

            case "lock":
                if (_computerQuery.TryComp(compUid, out var lockComp))
                {
                    if (!OxydComputerSystem.HasSoftwareLockConfigured(lockComp))
                    {
                        comp.History.Add("lock: No password, key, or ID access lock configured.");
                    }
                    else
                    {
                        _computer.EngageSoftwareLock(compUid, lockComp);
                        _computer.UpdateComputerDisplayUi(compUid, lockComp);
                        comp.History.Add("Computer locked.");
                    }
                }
                break;

            case "hw":
            case "top":
            case "stat":
                AppendHardwareMetrics(compUid, comp, localGuid);
                break;

            case "ifconfig":
                var stats = CompOrNull<ComputerStatsComponent>(compUid);
                var nicOn = _router.HasActiveNetworkCard(compUid);
                var rOnline = nicOn && _router.IsNetworkConnected(compUid);
                var netLabel = rOnline ? _router.GetConnectedNetworkLabel(compUid) : null;
                var rText = rOnline ? (string.IsNullOrEmpty(netLabel) ? "ONLINE" : $"ONLINE ({netLabel})") : "OFFLINE";
                comp.History.Add($"eth0: GUID={localGuid} NIC={(nicOn ? "UP" : "MISSING/CUT")} ROUTER={rText}");
                comp.History.Add($"      DL={stats?.NetworkBandwidthBps ?? 0} B/s  UL={stats?.NetworkUploadBandwidthBps ?? 0} B/s");
                break;

            case "net":
            case "wifi":
            case "netconnect":
                HandleNetCommand(compUid, comp, parts, actor);
                break;

            case "ping" when parts.Length > 1:
                if (!RequireNetwork(compUid, comp))
                    break;
                HandlePingCommand(compUid, comp, string.Join(" ", parts.Skip(1)));
                break;

            case "locate":
                if (parts.Length < 2)
                {
                    comp.History.Add("Usage: locate <guid|dns>");
                    break;
                }
                if (!RequireNetwork(compUid, comp))
                    break;
                HandleLocateCommand(compUid, comp, string.Join(" ", parts.Skip(1)));
                break;

            case "scan":
            case "arp":
                if (!RequireNetwork(compUid, comp))
                    break;
                AppendNetworkScan(compUid, comp);
                break;

            case "netprobe":
            case "netquery":
                if (!RequireNetwork(compUid, comp))
                    break;
                AppendNetworkProbeQuery(compUid, comp, parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : null);
                break;

            case "discoverable":
                HandleDiscoverableCommand(compUid, comp, parts.Length > 1 ? parts[1] : null);
                break;

            case "passwd":
                if (_computerQuery.TryComp(compUid, out var pwComp))
                {
                    if (!_computer.IsJailbrokenOs(compUid, pwComp) &&
                        !_computer.HasAnyAccessTag(compUid, actor, new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") }, out _, comp: pwComp))
                    {
                        comp.History.Add("passwd: System Admin authorization required.");
                        break;
                    }

                    var newPw = parts.Length > 1 ? parts[1] : string.Empty;
                    if (newPw.Length > MaxPasswordLength)
                    {
                        comp.History.Add($"passwd: Password too long (max {MaxPasswordLength} chars).");
                        break;
                    }
                    pwComp.SshPassword = newPw;
                    pwComp.LockPassword = newPw;
                    Dirty(compUid, pwComp);
                    comp.History.Add(string.IsNullOrEmpty(pwComp.SshPassword)
                        ? "Password cleared."
                        : "Password updated.");
                }
                break;

            case "keygen":
                if (_computerQuery.TryComp(compUid, out var keyComp))
                {
                    if (!_computer.IsJailbrokenOs(compUid, keyComp) &&
                        !_computer.HasAnyAccessTag(compUid, actor, new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") }, out _, comp: keyComp))
                    {
                        comp.History.Add("keygen: System Admin authorization required.");
                        break;
                    }

                    if (!_fileSystem.TryFindFileSystem(compUid, out var kDriveUid, out var kFs) || kDriveUid == null || kFs == null)
                    {
                        comp.History.Add("keygen: No hard drive installed.");
                        break;
                    }

                    var keyLabel = ComputerRateLimitSystem.Clamp(
                        parts.Length > 1 ? string.Join(" ", parts.Skip(1)).Trim() : $"{MetaData(compUid).EntityName} Key",
                        MaxKeyLabelLength);
                    var slug = SecurityLockSystem.SanitizeKeyFileName(keyLabel);
                    var keyId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
                    var keySecret = Guid.NewGuid().ToString("N")[..24].ToUpperInvariant();

                    var keyFile = new PasswordKeyVirtualFile
                    {
                        Name = slug,
                        Extension = "key",
                        Directory = "/keys/",
                        KeyLabel = keyLabel,
                        KeyId = keyId,
                        KeySecret = keySecret,
                        TargetGuid = localGuid,
                        Size = 512
                    };

                    if (_fileSystem.TryWriteFile(kDriveUid.Value, keyFile, kFs))
                    {
                        keyComp.LockKeyLabel = keyLabel;
                        keyComp.LockKeyId = keyId;
                        keyComp.LockKeySecret = keySecret;
                        Dirty(compUid, keyComp);
                        comp.History.Add($"Generated key: {keyFile.FullPath} [{keyId}]");
                    }
                    else
                    {
                        comp.History.Add("keygen: Failed to write key file (insufficient disk space).");
                    }
                }
                break;

            case "boot":
                if (parts.Length <= 1)
                {
                    comp.History.Add("Usage: boot <file.ntos>");
                    break;
                }
                if (_computer.TrySetBootExecutable(compUid, parts[1], out var bootMsg, rebootNow: true))
                    comp.History.Add(bootMsg);
                else
                    comp.History.Add($"boot: {bootMsg}");
                break;

            case "ssh" when parts.Length > 1:
                if (!RequireNetwork(compUid, comp))
                    break;
                InitiateSsh(progUid, compUid, comp, parts[1], localGuid, actor);
                break;

            case "auth":
            case "authorize":
                if (parts.Length < 2)
                {
                    comp.History.Add("Usage: auth <guid|dns> [unlock|lock|toggle|status] [file.acc]");
                    comp.History.Add("  Uses inserted ID card automatically, or an .acc file built with ID Access Encoder.");
                    break;
                }
                if (!RequireNetwork(compUid, comp))
                    break;
                ParseAuthArgs(parts, startIndex: 2, out var localAuthAction, out var localAuthFile);
                HandleRemoteAuthCommand(compUid, comp, parts[1], localAuthAction, localAuthFile);
                break;

            case "exit":
            case "quit":
                if (comp.ConnectedRemoteGuid != null)
                {
                    comp.SshLocalMode = false;
                    HandleRemoteSshCommand(progUid, compUid, comp, "exit", actor);
                }
                else
                {
                    _computer.CloseProgram(compUid, progUid);
                }
                break;

            default:
                if (_computer.ExecuteComputerCommand(compUid, input, out var dlOut, actor) && !string.IsNullOrEmpty(dlOut))
                    comp.History.Add(dlOut);
                else
                    comp.History.Add($"sh: command not found: '{cmd}'.");
                break;
        }
    }

    private void HandleRemoteSshCommand(EntityUid progUid, EntityUid localCompUid, TerminalProgramComponent comp, string input, EntityUid actor)
    {
        var targetGuid = comp.ConnectedRemoteGuid!;
        var localGuid = _guid.GetGuid(localCompUid);

        EntityUid targetUid;
        OxydComputerComponent? targetOxyd;

        if (comp.IsPhysicalLink)
        {
            if (!IsPhysicalLinkActive(localCompUid, comp, out targetUid, out var physErr) ||
                !_computerQuery.TryComp(targetUid, out targetOxyd))
            {
                comp.History.Add($"jtag: {physErr}");
                DetachRemoteScreenSession(progUid, comp, actor, forceDetachAll: true);
                comp.ConnectedRemoteGuid = null;
                comp.IsPhysicalLink = false;
                comp.PhysicalTargetComputer = null;
                return;
            }
        }
        else
        {
            if (!RequireNetwork(localCompUid, comp) ||
                _router.IsGuidBlacklisted(localCompUid, localGuid) ||
                _router.IsGuidBlacklisted(localCompUid, targetGuid))
            {
                comp.History.Add($"ssh: Session to {targetGuid} dropped by network/firewall.");
                DetachRemoteScreenSession(progUid, comp, actor);
                comp.ConnectedRemoteGuid = null;
                return;
            }

            if (!_router.TryFindDeviceByGuid(targetGuid, out targetUid) ||
                !_router.AreEndpointsConnected(localCompUid, targetUid, out _, out _) ||
                !_computerQuery.TryComp(targetUid, out targetOxyd) ||
                !_computer.IsRemoteControlAllowed(targetUid, targetOxyd))
            {
                comp.History.Add($"ssh: Connection reset by peer {targetGuid}.");
                DetachRemoteScreenSession(progUid, comp, actor);
                comp.ConnectedRemoteGuid = null;
                return;
            }
        }

        var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();

        // If the remote host was locked or rebooted into a locked state after this session authenticated,
        // immediately drop the session and refuse all remote commands until re-authenticated!
        if (cmd is not ("exit" or "quit" or "logout" or "local" or "switch") &&
            targetOxyd.SoftwareLocked &&
            comp.ConnectedRemoteLockEpoch != targetOxyd.LockEpoch)
        {
            DetachRemoteScreenSession(progUid, comp, actor, forceDetachAll: true);
            if (!comp.IsPhysicalLink)
            {
                _router.UnregisterActiveConnection(localCompUid, $"SSH-{localGuid}-{targetGuid}");
                _router.UnregisterActiveConnection(localCompUid, $"SCREEN-{localGuid}-{targetGuid}");
            }
            comp.ConnectedRemoteGuid = null;
            comp.IsPhysicalLink = false;
            comp.PhysicalTargetComputer = null;
            comp.SshLocalMode = false;
            comp.History.Add($"Remote host [{targetGuid}] is locked — re-authentication required.");
            return;
        }

        switch (cmd)
        {
            case "exit":
            case "quit":
            case "logout":
                DetachRemoteScreenSession(progUid, comp, actor);
                if (!comp.IsPhysicalLink)
                {
                    _router.UnregisterActiveConnection(localCompUid, $"SSH-{localGuid}-{targetGuid}");
                    _router.UnregisterActiveConnection(localCompUid, $"SCREEN-{localGuid}-{targetGuid}");
                }
                comp.History.Add(comp.IsPhysicalLink
                    ? $"Physical diagnostic link to {targetGuid} closed."
                    : $"Connection to {targetGuid} closed.");
                comp.ConnectedRemoteGuid = null;
                comp.IsPhysicalLink = false;
                comp.PhysicalTargetComputer = null;
                comp.SshLocalMode = false;
                break;

            case "help":
                comp.History.Add($"Remote Commands on [{targetGuid}]:");
                comp.History.Add("  ls | cd | pwd | cat | write | rm - Manage remote files");
                comp.History.Add("  fpos <file> <pos|up|down|...>    - Reorder remote files");
                comp.History.Add("  disk [ls|pull|push|cat|eject]    - Access remote disk");
                comp.History.Add("  run <f.nte> | ps | kill | view   - Run/manage remote programs");
                comp.History.Add("  screen [open|close|info]         - Live remote GUI stream");
                comp.History.Add("  auth [unlock|lock|status] [acc]  - Authorize via ID or .acc");
                comp.History.Add("  scp <file> | upload <file>       - Transfer files (fetch/put)");
                comp.History.Add("  devlink | apc | atmos | lathe | cryo | clone - Remote DeviceLink");
                comp.History.Add("  top | hw | packets | reboot      - Telemetry, sniff, reboot");
                comp.History.Add("  local | clear | exit             - Local shell / clear / exit");
                break;

            case "clear":
                comp.History.Clear();
                break;

            case "local":
            case "switch":
                comp.SshLocalMode = true;
                comp.History.Add("Switched shell context to [LOCAL] (type 'switch' to return remote).");
                break;

            case "pwd":
                comp.History.Add(comp.RemoteDirectory);
                break;

            case "cd":
                comp.RemoteDirectory = NormalizeDir(comp.RemoteDirectory, parts.Length > 1 ? parts[1] : "/");
                break;

            case "ls":
                AppendDirectoryListing(targetUid, parts.Length > 1 ? NormalizeDir(comp.RemoteDirectory, parts[1]) : comp.RemoteDirectory, comp);
                break;

            case "cat" when parts.Length > 1:
                AppendCatFile(targetUid, ResolvePath(comp.RemoteDirectory, parts[1]), comp);
                break;

            case "write" when parts.Length >= 3:
                WriteTextFileCmd(targetUid, localCompUid, ResolvePath(comp.RemoteDirectory, parts[1]), string.Join(" ", parts.Skip(2)), comp, actor);
                break;

            case "rm" when parts.Length > 1:
                DeleteFileCmd(targetUid, localCompUid, ResolvePath(comp.RemoteDirectory, parts[1]), comp, actor);
                break;

            case "fpos":
            case "order":
            case "mvpos":
                HandleFilePositionCommand(targetUid, localCompUid, parts.Skip(1).ToArray(), comp.RemoteDirectory, comp, actor);
                break;

            case "disk":
                HandleDiskCommand(targetUid, localCompUid, parts.Skip(1).ToArray(), comp.RemoteDirectory, comp, actor);
                break;

            case "pull":
                HandleDiskCommand(targetUid, localCompUid, new[] { "pull" }.Concat(parts.Skip(1)).ToArray(), comp.RemoteDirectory, comp, actor);
                break;

            case "dlaccess":
                HandleDownloadAccessCommand(targetUid, localCompUid, parts.Skip(1).ToArray(), comp, actor);
                break;

            case "ps":
            case "tasks":
                AppendProcessList(targetUid, comp, targetGuid);
                break;

            case "kill" when parts.Length > 1:
                if (int.TryParse(parts[1], out var rPid))
                {
                    var match = targetOxyd.RunningPrograms.FirstOrDefault(p => p.Id == rPid);
                    if (match.IsValid() && _computer.CloseProgram(targetUid, match, targetOxyd))
                        comp.History.Add($"Terminated remote PID {rPid}.");
                    else
                        comp.History.Add($"Unable to terminate remote PID {rPid}.");
                }
                break;

            case "run" when parts.Length > 1:
                if (_computer.TryLaunchExecutable(targetUid, parts[1], out var rLaunched, out var rErr, actor, targetOxyd))
                    comp.History.Add($"Launched '{parts[1]}' on [{targetGuid}] as PID {rLaunched.Value.Id}.");
                else
                    comp.History.Add($"remote exec: {rErr}");
                break;

            case "view":
            case "fg":
            case "show":
                HandleViewCommand(targetUid, comp, parts.Skip(1).ToArray(), actor);
                break;

            case "hw":
            case "top":
            case "stat":
                AppendHardwareMetrics(targetUid, comp, targetGuid);
                break;

            case "netprobe":
            case "netquery":
                AppendNetworkProbeQuery(targetUid, comp, parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : null);
                break;

            case "discoverable":
                HandleDiscoverableCommand(targetUid, comp, parts.Length > 1 ? parts[1] : null);
                break;

            case "packets":
            case "tcpdump":
                if (TryComp<NetworkBandwidthComponent>(targetUid, out var remBw) && remBw.StoredPackets.Count > 0)
                {
                    foreach (var p in remBw.StoredPackets.TakeLast(8))
                        comp.History.Add(NetworkRouterSystem.GetPacketReadableSummary(p));
                }
                else
                {
                    comp.History.Add("Packet buffer empty.");
                }
                break;

            case "reboot":
                _computer.RebootComputer(targetUid, targetOxyd);
                if (targetOxyd.SoftwareLocked)
                {
                    DetachRemoteScreenSession(progUid, comp, actor, forceDetachAll: true);
                    _router.UnregisterActiveConnection(localCompUid, $"SSH-{localGuid}-{targetGuid}");
                    _router.UnregisterActiveConnection(localCompUid, $"SCREEN-{localGuid}-{targetGuid}");
                    comp.ConnectedRemoteGuid = null;
                    comp.SshLocalMode = false;
                    comp.IsPhysicalLink = false;
                    comp.PhysicalTargetComputer = null;
                    RemCompDeferred<ActivePhysicalTerminalLinkComponent>(progUid);
                    comp.History.Add($"Remote computer [{targetGuid}] rebooted. Session closed (re-authentication required).");
                }
                else
                {
                    comp.History.Add($"Remote computer [{targetGuid}] rebooted.");
                }
                break;

            case "scp" when parts.Length > 1:
            case "fetch" when parts.Length > 1:
                TransferFileAcrossNetwork(progUid, targetUid, localCompUid, ResolvePath(comp.RemoteDirectory, parts[1]), isUpload: false, comp);
                break;

            case "upload" when parts.Length > 1:
            case "put" when parts.Length > 1:
                TransferFileAcrossNetwork(progUid, localCompUid, targetUid, ResolvePath(comp.CurrentDirectory, parts[1]), isUpload: true, comp);
                break;

            case "screen":
                var sub = parts.Length > 1 ? parts[1].ToLowerInvariant() : "open";
                if (sub is "close" or "off" or "detach")
                {
                    DetachRemoteScreenSession(progUid, comp, actor, forceDetachAll: true);
                    _router.UnregisterActiveConnection(localCompUid, $"SCREEN-{localGuid}-{targetGuid}");
                    comp.History.Add($"Closed remote display stream for [{targetGuid}].");
                }
                else if (sub == "info")
                {
                    comp.History.Add($"Remote Display [{targetGuid}]: Attached={comp.IsScreenAttached}, Booted={targetOxyd.IsBooted}, ActiveProgs={targetOxyd.RunningPrograms.Count}");
                }
                else
                {
                    comp.IsScreenAttached = true;
                    if (Exists(actor))
                        comp.ActiveViewers.Add(actor);
                    _remoteScreen.AttachViewer(progUid, actor, targetUid);
                    _computer.SetProgramDynamicCpuBonus(progUid, 20f);
                    if (!comp.IsPhysicalLink)
                        _router.RegisterActiveConnection(localCompUid, localGuid, targetGuid, "SCREEN", $"Screen ({targetGuid})");
                    comp.History.Add($"Attached live Screen View to {MetaData(targetUid).EntityName} [{targetGuid}].");
                }
                break;

            case "auth":
            case "authorize":
                ParseAuthArgs(parts, startIndex: 1, out var remoteAuthAction, out var remoteAuthFile);
                HandleRemoteAuthCommand(localCompUid, comp, targetGuid, remoteAuthAction, remoteAuthFile);
                break;

            default:
                if (_computer.ExecuteComputerCommand(targetUid, input, out var remOut, actor) && !string.IsNullOrEmpty(remOut))
                    comp.History.Add(remOut);
                else
                    comp.History.Add($"remote sh: command not found: '{cmd}'.");
                break;
        }
    }

    private void TransferFileAcrossNetwork(EntityUid progUid, EntityUid srcComp, EntityUid dstComp, string srcPath, bool isUpload, TerminalProgramComponent comp)
    {
        if (!_fileSystem.TryFindFileSystem(srcComp, out _, out var srcFs) || !srcFs.Files.TryGetValue(srcPath, out var file))
        {
            comp.History.Add($"transfer: source file '{srcPath}' not found on hard drive.");
            return;
        }

        if (_fileSystem.IsCopyProtected(file))
        {
            comp.History.Add("transfer: copy-protected files cannot be transferred.");
            return;
        }

        if (!_fileSystem.TryFindFileSystem(dstComp, out var dstDriveUid, out var dstFs))
        {
            comp.History.Add("transfer: destination has no hard drive.");
            return;
        }

        if (comp.IsPhysicalLink)
        {
            var directClone = file.Clone();
            var directBytes = Math.Max(64, file.Size);
            if (_fileSystem.TryWriteFile(dstDriveUid.Value, directClone, dstFs))
                comp.History.Add($"Transferred '{srcPath}' ({directBytes} B) over JTAG cable -> destination HDD.");
            else
                comp.History.Add($"transfer: failed writing '{srcPath}' (destination drive missing or full).");
            return;
        }

        if (!_router.AreEndpointsConnected(srcComp, dstComp, out var sharedRouter, out var connErr) || sharedRouter == null)
        {
            comp.History.Add($"transfer: {connErr}");
            return;
        }

        var byteSize = Math.Max(64, file.Size);
        var cloned = file.Clone();
        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _guid.GetGuid(srcComp),
            TargetAddress = _guid.GetGuid(dstComp),
            Protocol = isUpload ? "SCP/PUT" : "SCP/GET",
            PayloadSummary = $"{srcPath} ({byteSize} B)",
            ByteSize = byteSize,
            Timestamp = _timing.CurTime
        };

        var transfer = new QueuedRouterTransfer
        {
            Protocol = pkt.Protocol,
            TargetPath = srcPath,
            Description = $"{pkt.Protocol} {srcPath}",
            IsUpload = isUpload,
            SourceCompUid = srcComp,
            TargetCompUid = dstComp,
            InitiatorProgramUid = progUid,
            TotalBytes = byteSize,
            PayloadFile = cloned,
            PacketMetadata = pkt,
            OnCompleted = _ =>
            {
                if (!Exists(progUid) || !TryComp<TerminalProgramComponent>(progUid, out var liveComp))
                    return;

                if (_fileSystem.TryFindFileSystem(dstComp, out var dstDrive, out var dstFs) &&
                    _fileSystem.TryWriteFile(dstDrive.Value, cloned, dstFs))
                {
                    liveComp.History.Add($"Transferred '{srcPath}' ({byteSize} B) across router -> destination HDD.");
                }
                else
                {
                    liveComp.History.Add($"transfer: failed writing '{srcPath}' (destination drive missing or full).");
                }

                UpdateTerminalUi(progUid);
            },
            OnAborted = (_, reason) =>
            {
                if (!Exists(progUid) || !TryComp<TerminalProgramComponent>(progUid, out var liveComp))
                    return;
                liveComp.History.Add($"transfer aborted '{srcPath}': {reason}");
                UpdateTerminalUi(progUid);
            }
        };

        if (_bandwidth.EnqueueRouterTransfer(sharedRouter.Value, transfer))
            comp.History.Add($"Queued {pkt.Protocol} '{srcPath}' ({byteSize} B) via station router...");
        else
            comp.History.Add("transfer: rejected by router queue.");
    }

    private static void ParseAuthArgs(string[] parts, int startIndex, out string action, out string? fileArg)
    {
        action = "toggle";
        fileArg = null;

        if (parts.Length <= startIndex)
            return;

        var first = parts[startIndex];
        var firstLower = first.ToLowerInvariant();
        if (firstLower is "unlock" or "lock" or "toggle" or "status" or "os" or "login" or "logout")
        {
            action = firstLower;
            if (parts.Length > startIndex + 1)
                fileArg = parts[startIndex + 1];
        }
        else
        {
            fileArg = first;
        }
    }

    private void HandleRemoteAuthCommand(
        EntityUid localCompUid,
        TerminalProgramComponent comp,
        string rawTarget,
        string action,
        string? fileArg)
    {
        var localGuid = _guid.GetGuid(localCompUid);
        var resolvedGuid = _router.ResolveDns(localCompUid, rawTarget) ?? rawTarget.ToUpperInvariant();

        if (_router.IsGuidBlacklisted(localCompUid, localGuid) || _router.IsGuidBlacklisted(localCompUid, resolvedGuid))
        {
            comp.History.Add($"auth: blocked by router blacklist ({resolvedGuid}).");
            return;
        }

        if (!_router.TryFindDeviceByGuid(resolvedGuid, out var targetUid) ||
            !_computerQuery.TryComp(targetUid, out var targetComp))
        {
            comp.History.Add($"auth: Could not resolve host '{rawTarget}'.");
            return;
        }

        if (!_router.AreEndpointsConnected(localCompUid, targetUid, out _, out var authConnErr))
        {
            comp.History.Add($"auth: Host [{resolvedGuid}] unreachable ({authConnErr}).");
            return;
        }

        if (!_computer.IsRemoteControlAllowed(targetUid, targetComp))
        {
            comp.History.Add($"auth: Connection to [{resolvedGuid}] refused (remote control disabled).");
            return;
        }

        EntityUid? targetHostUid = targetComp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : null;
        LockComponent? targetLock = targetHostUid != null && TryComp<LockComponent>(targetHostUid.Value, out var lk) ? lk : null;
        var hostName = targetHostUid != null ? MetaData(targetHostUid.Value).EntityName : MetaData(targetUid).EntityName;

        if (action == "status")
        {
            var osAuth = _computer.GetEffectiveOsAuthDisplayLabel(targetUid, targetComp);
            var osPart = string.IsNullOrWhiteSpace(osAuth) ? "OS=UNAUTHENTICATED" : $"OS={osAuth}";
            var lockPart = targetLock != null ? $", Lock={(targetLock.Locked ? "LOCKED" : "UNLOCKED")}" : string.Empty;
            comp.History.Add($"auth: [{resolvedGuid}] ({hostName}) status: {osPart}{lockPart}.");
            return;
        }

        if (action == "logout")
        {
            if (_computer.ClearOsSession(targetUid, targetComp))
            {
                comp.History.Add($"auth: Logged out OS session on [{resolvedGuid}] ({hostName}).");
                if (_fileSystem.TryFindFileSystem(targetUid, out var remLogDrive, out _))
                    _fileSystem.LogSystemActivity(remLogDrive.Value, "ID-AUTH", $"Remote OS logout by {localGuid}");
            }
            else
            {
                comp.History.Add($"auth: Cannot log out [{resolvedGuid}] ({hostName}): an ID card is physically inserted.");
            }
            return;
        }

        // Resolve credentials: explicit access codes file (.acc) if given, inserted ID card on local device, or local OS session.
        EntityUid? insertedCardUid = null;
        AccessCodesVirtualFile? accFile = null;
        var authTags = new HashSet<ProtoId<AccessLevelPrototype>>();
        var authUser = string.Empty;
        var authJob = string.Empty;
        var authLabel = string.Empty;
        string sourceDesc;
        string packetSummary;

        if (!string.IsNullOrWhiteSpace(fileArg))
        {
            if (!TryResolveAccessCodesFile(localCompUid, comp.CurrentDirectory, fileArg, out var resolvedPath, out accFile, out var resolveErr))
            {
                comp.History.Add(resolveErr);
                return;
            }

            if (accFile!.IsEncrypted)
            {
                comp.History.Add($"auth: Access codes file '{resolvedPath}' is encrypted.");
                return;
            }

            foreach (var t in accFile.AccessTags)
                authTags.Add(t);
            authUser = string.IsNullOrWhiteSpace(accFile.OwnerName) ? accFile.Name : accFile.OwnerName;
            authLabel = string.IsNullOrWhiteSpace(accFile.OwnerName) ? resolvedPath : $"{accFile.OwnerName} (.acc)";
            sourceDesc = $"access file '{resolvedPath}' ({accFile.AccessTags.Count} codes)";
            packetSummary = $"Remote Auth ({action}) via {resolvedPath}";
        }
        else if (_computer.TryGetInsertedIdCard(localCompUid, out var cardUid))
        {
            insertedCardUid = cardUid;
            foreach (var t in _access.FindAccessTags(cardUid))
                authTags.Add(t);
            if (TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName))
            {
                authUser = idCard.FullName;
                authJob = idCard.LocalizedJobTitle ?? string.Empty;
                authLabel = !string.IsNullOrWhiteSpace(authJob) ? $"{authUser} ({authJob})" : authUser;
            }
            else
            {
                authUser = MetaData(cardUid).EntityName;
                authLabel = authUser;
            }
            sourceDesc = $"inserted ID ({authLabel})";
            packetSummary = $"Remote Auth ({action}) via inserted ID";
        }
        else
        {
            _computer.GetEffectiveSessionCredentials(localCompUid, out var localTags, out var localLabel);
            if (localTags.Count > 0)
            {
                foreach (var t in localTags)
                    authTags.Add(t);
                authUser = string.IsNullOrWhiteSpace(localLabel) ? localGuid : localLabel;
                authLabel = authUser;
                sourceDesc = $"local OS session ({authLabel})";
                packetSummary = $"Remote Auth ({action}) via local OS session";
            }
            else
            {
                comp.History.Add("auth: No credentials available on local device. Insert an ID card, log into local OS, or pass an access codes file (e.g. auth /keys/engineering.acc).");
                return;
            }
        }

        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = localGuid,
            TargetAddress = resolvedGuid,
            Protocol = "ID/AUTH",
            PayloadSummary = packetSummary,
            ByteSize = 192,
            Timestamp = _timing.CurTime
        };

        if (!_router.RecordAndValidatePacket(localCompUid, targetUid, pkt))
        {
            comp.History.Add("auth: Authorization packet dropped by router or firewall.");
            return;
        }

        // OS-level remote authentication (explicit `auth os`/`auth login`, or target has no physical LockComponent).
        if (action is "os" or "login" || targetLock == null || targetHostUid == null)
        {
            _computer.SetOsSessionFromCredentials(targetUid, authTags, authUser, authJob, authLabel, targetComp);
            comp.History.Add($"auth: Authenticated OS session on [{resolvedGuid}] ({hostName}) as {authLabel} using {sourceDesc}.");
            if (_fileSystem.TryFindFileSystem(localCompUid, out var localOsDrive, out _))
                _fileSystem.LogSystemActivity(localOsDrive.Value, "ID-AUTH", $"OS-AUTH {resolvedGuid} ({hostName}) via {sourceDesc}");
            if (_fileSystem.TryFindFileSystem(targetUid, out var remOsDrive, out _))
                _fileSystem.LogSystemActivity(remOsDrive.Value, "ID-AUTH", $"Remote OS-AUTH by {localGuid} as {authLabel}");
            return;
        }

        if (targetLock.UseAccess)
        {
            var allowed = false;
            if (insertedCardUid != null)
            {
                allowed = _lock.HasUserAccess((targetHostUid.Value, targetLock), insertedCardUid.Value, quiet: true);
            }
            else if (authTags.Count > 0)
            {
                if (!TryComp<AccessReaderComponent>(targetHostUid.Value, out var reader))
                {
                    allowed = true;
                }
                else if (_access.IsAllowed(authTags, Array.Empty<StationRecordKey>(), targetHostUid.Value, reader))
                {
                    allowed = true;
                    var logAccessor = accFile != null
                        ? (string.IsNullOrWhiteSpace(accFile.OwnerName) ? $"REMOTE-KEY:{accFile.Name}" : $"{accFile.OwnerName} (Remote Key)")
                        : $"{authLabel} (Remote)";
                    _access.LogAccess((targetHostUid.Value, reader), logAccessor);
                }
            }

            if (!allowed)
            {
                comp.History.Add($"auth: ACCESS DENIED on [{resolvedGuid}] ({hostName}) using {sourceDesc}.");
                return;
            }
        }

        var wantLock = action switch
        {
            "lock" => true,
            "unlock" => false,
            _ => !targetLock.Locked
        };

        if (wantLock)
        {
            if (targetLock.Locked)
            {
                comp.History.Add($"auth: [{resolvedGuid}] ({hostName}) is already LOCKED.");
                return;
            }

            if (!targetLock.AllowRepeatedLocking)
            {
                comp.History.Add($"auth: [{resolvedGuid}] ({hostName}) cannot be re-locked.");
                return;
            }

            _lock.Lock(targetHostUid.Value, null, targetLock);
            _computer.ClearOsSession(targetUid, targetComp);
            comp.History.Add($"auth: LOCKED [{resolvedGuid}] ({hostName}) using {sourceDesc}.");
        }
        else
        {
            if (!targetLock.Locked)
            {
                _computer.SetOsSessionFromCredentials(targetUid, authTags, authUser, authJob, authLabel, targetComp);
                comp.History.Add($"auth: [{resolvedGuid}] ({hostName}) is already UNLOCKED; authenticated OS session as {authLabel}.");
                return;
            }

            _lock.Unlock(targetHostUid.Value, null, targetLock);
            _computer.SetOsSessionFromCredentials(targetUid, authTags, authUser, authJob, authLabel, targetComp);
            comp.History.Add($"auth: UNLOCKED & authenticated OS on [{resolvedGuid}] ({hostName}) using {sourceDesc}.");
        }

        var stateVerb = wantLock ? "LOCKED" : "UNLOCKED";
        if (_fileSystem.TryFindFileSystem(localCompUid, out var localDrive, out _))
            _fileSystem.LogSystemActivity(localDrive.Value, "ID-AUTH", $"{stateVerb} {resolvedGuid} ({hostName}) via {sourceDesc}");
        if (_fileSystem.TryFindFileSystem(targetUid, out var remDrive, out _))
            _fileSystem.LogSystemActivity(remDrive.Value, "ID-AUTH", $"Remote {stateVerb} by {localGuid} via {sourceDesc}");
    }

    private bool TryResolveAccessCodesFile(
        EntityUid compUid,
        string currentDir,
        string rawArg,
        out string resolvedPath,
        out AccessCodesVirtualFile? accFile,
        out string error)
    {
        resolvedPath = string.Empty;
        accFile = null;
        error = string.Empty;

        if (!_fileSystem.TryFindFileSystem(compUid, out _, out var fs) || fs == null)
        {
            error = "auth: No hard drive installed on local device.";
            return false;
        }

        var candidates = new List<string> { ResolvePath(currentDir, rawArg) };
        if (!rawArg.EndsWith(".acc", StringComparison.OrdinalIgnoreCase))
            candidates.Add(ResolvePath(currentDir, rawArg + ".acc"));

        if (!rawArg.StartsWith('/'))
        {
            candidates.Add(AccessEncoderProgramComponent.DefaultDirectory + rawArg);
            if (!rawArg.EndsWith(".acc", StringComparison.OrdinalIgnoreCase))
                candidates.Add(AccessEncoderProgramComponent.DefaultDirectory + rawArg + ".acc");
        }

        VirtualFile? found = null;
        foreach (var candidate in candidates)
        {
            if (fs.Files.TryGetValue(candidate, out found))
            {
                resolvedPath = candidate;
                break;
            }

            foreach (var (k, v) in fs.Files)
            {
                if (k.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedPath = k;
                    found = v;
                    break;
                }
            }

            if (found != null)
                break;
        }

        if (found == null)
        {
            error = $"auth: Access codes file '{rawArg}' not found on local hard drive.";
            return false;
        }

        if (found is not AccessCodesVirtualFile typed)
        {
            error = $"auth: '{resolvedPath}' is not an access codes (.acc) file.";
            return false;
        }

        accFile = typed;
        return true;
    }

    private void InitiateSsh(EntityUid progUid, EntityUid localCompUid, TerminalProgramComponent comp, string rawTarget, string localGuid, EntityUid actor)
    {
        var targetQuery = ComputerRateLimitSystem.Clamp(rawTarget.Contains('@') ? rawTarget.Split('@', 2)[1] : rawTarget, 64);
        var targetUser = ComputerRateLimitSystem.Clamp(rawTarget.Contains('@') ? rawTarget.Split('@', 2)[0] : "admin", MaxRemoteUserLength);
        if (string.IsNullOrWhiteSpace(targetUser))
            targetUser = "admin";

        var resolvedGuid = _router.ResolveDns(localCompUid, targetQuery) ?? targetQuery.ToUpperInvariant();
        if (_router.IsGuidBlacklisted(localCompUid, localGuid) || _router.IsGuidBlacklisted(localCompUid, resolvedGuid))
        {
            comp.History.Add($"ssh: blocked by router blacklist ({resolvedGuid}).");
            return;
        }

        if (!_router.TryFindDeviceByGuid(resolvedGuid, out var targetUid) || !_computerQuery.TryComp(targetUid, out var targetComp))
        {
            comp.History.Add($"ssh: Could not resolve host '{rawTarget}'.");
            return;
        }

        if (targetUid == localCompUid)
        {
            comp.History.Add("ssh: cannot connect to local host.");
            return;
        }

        if (!_router.AreEndpointsConnected(localCompUid, targetUid, out _, out var connErr))
        {
            comp.History.Add($"ssh: host {resolvedGuid} unreachable ({connErr}).");
            return;
        }

        if (!_computer.IsRemoteControlAllowed(targetUid, targetComp))
        {
            comp.History.Add($"ssh: connect to {resolvedGuid} refused (remote control disabled).");
            return;
        }

        if (!_dataServer.CanAuthenticateRemotely(targetUid))
        {
            comp.History.Add($"ssh: connect to {resolvedGuid} refused (Data Server has no remote password configured; physical terminal required).");
            return;
        }

        if (_dataServer.TryGetDataServer(targetUid, out var targetDataServer) && !targetDataServer.Comp.AllowRemoteAuth)
        {
            if (!_dataServer.HasRemoteCredentialsConfigured(targetUid))
            {
                comp.History.Add($"ssh: connect to {resolvedGuid} refused (Data Server requires a configured password + System Administrator access).");
                return;
            }

            if (!_dataServer.HasSystemAdminAccess(localCompUid, actor))
            {
                comp.History.Add("ssh: Permission denied (Data Server remote access requires System Administrator access + password).");
                return;
            }

            if (!string.IsNullOrEmpty(targetComp.LockKeySecret) &&
                _computer.TryFindMatchingKeyFile(localCompUid, targetComp.LockKeySecret, includeLocalHdd: true, out var matchedDataKey))
            {
                comp.History.Add($"Authenticated to Data Server [{resolvedGuid}] via key file '{matchedDataKey}'.");
                EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
                return;
            }

            comp.AwaitingPassword = true;
            comp.PendingAuthGuid = resolvedGuid;
            comp.PendingAuthUser = targetUser;
            comp.History.Add(!string.IsNullOrEmpty(targetComp.LockKeySecret)
                ? $"{targetUser}@{resolvedGuid}'s password or key:"
                : $"{targetUser}@{resolvedGuid}'s password:");
            return;
        }

        // If the target computer has a password, key-based password, or ID access lock configured,
        // ALWAYS require satisfying that lock BEFORE establishing an SSH session (never bypass a password lock!).
        if (OxydComputerSystem.HasSoftwareLockConfigured(targetComp))
        {
            if (!string.IsNullOrEmpty(targetComp.LockKeySecret) &&
                _computer.TryFindMatchingKeyFile(localCompUid, targetComp.LockKeySecret, includeLocalHdd: true, out var matchedKeyPath))
            {
                comp.History.Add($"Authenticated to [{resolvedGuid}] via key file '{matchedKeyPath}'.");
                EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
                return;
            }

            if (targetComp.RequiredAccessTags.Count > 0)
            {
                var availableTags = _computer.CollectAvailableAccessTags(localCompUid, actor);
                if (OxydComputerSystem.SatisfiesRequiredAccess(targetComp, availableTags))
                {
                    comp.History.Add($"Authenticated to [{resolvedGuid}] via authorized ID access.");
                    EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
                    return;
                }
            }

            if (!string.IsNullOrEmpty(targetComp.SshPassword) ||
                !string.IsNullOrEmpty(targetComp.LockPassword) ||
                !string.IsNullOrEmpty(targetComp.LockKeySecret))
            {
                comp.AwaitingPassword = true;
                comp.PendingAuthGuid = resolvedGuid;
                comp.PendingAuthUser = targetUser;
                comp.History.Add(!string.IsNullOrEmpty(targetComp.LockKeySecret)
                    ? $"{targetUser}@{resolvedGuid}'s password or key:"
                    : $"{targetUser}@{resolvedGuid}'s password:");
                return;
            }

            comp.History.Add($"ssh: Permission denied ({resolvedGuid} requires authorized ID access).");
            return;
        }

        // Standard (non-jailbroken) operating systems without a software lock permit remote management
        // by authorized remote access holders (default: SystemAdmin).
        if (!_computer.IsJailbrokenOs(targetUid, targetComp) &&
            _computer.HasAnyAccessTag(localCompUid, actor, targetComp.RemoteAccessTags, out var matchedAdminSource, includeSystemAdmin: true))
        {
            comp.History.Add($"Authenticated to [{resolvedGuid}] via {matchedAdminSource}.");
            EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
            return;
        }

        if (targetComp.RemoteLocked)
        {
            comp.History.Add($"ssh: Permission denied ({resolvedGuid} requires remote authorization).");
            return;
        }

        EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
    }

    private void HandlePingCommand(EntityUid localCompUid, TerminalProgramComponent comp, string target)
    {
        var guid = _router.ResolveDns(localCompUid, target) ?? target.ToUpperInvariant();
        if (!_router.TryFindDeviceByGuid(guid, out var tUid) || !_router.HasActiveNetworkCard(tUid))
        {
            comp.History.Add($"PING {target}: Request timed out / unreachable.");
            return;
        }

        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _guid.GetGuid(localCompUid),
            TargetAddress = guid,
            Protocol = "ICMP/ECHO",
            PayloadSummary = $"Ping {guid}",
            ByteSize = 64,
            Timestamp = _timing.CurTime
        };

        if (_router.RecordAndValidatePacket(localCompUid, tUid, pkt))
            comp.History.Add($"64 bytes from {guid} ({MetaData(tUid).EntityName}): icmp_seq=1 time=1.2 ms");
        else
            comp.History.Add($"PING {guid}: Dropped by router firewall.");
    }

    private void HandleLocateCommand(EntityUid localCompUid, TerminalProgramComponent comp, string rawTarget)
    {
        if (!_dataServer.IsGpsServiceAvailable(localCompUid, out var gpsErr))
        {
            comp.History.Add($"locate: {gpsErr}");
            return;
        }

        var target = rawTarget.Trim();
        var guid = _router.ResolveDns(localCompUid, target) ?? target.ToUpperInvariant();
        if (_router.IsGuidBlacklisted(localCompUid, guid))
        {
            comp.History.Add($"locate: {guid} blocked by router blacklist.");
            return;
        }

        if (!_router.TryFindDeviceByGuid(guid, out var tUid) || !Exists(tUid))
        {
            comp.History.Add($"locate: Could not find entity '{target}'.");
            return;
        }

        if (tUid != localCompUid && !_router.CanConnect(localCompUid, tUid, out _, out _, out var connErr))
        {
            comp.History.Add($"locate: {guid} unreachable ({connErr}).");
            return;
        }

        var physUid = _computerQuery.TryComp(tUid, out var targetComp) &&
                      targetComp.HostMachine is { Valid: true } hostUid &&
                      Exists(hostUid)
            ? hostUid
            : tUid;

        var xform = Transform(physUid);
        var entityName = MetaData(physUid).EntityName;
        if (xform.GridUid is { Valid: true } gridUid && Exists(gridUid))
        {
            var gridName = MetaData(gridUid).EntityName;
            var localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gridUid));
            comp.History.Add($"GPS [{guid}] {entityName}: Grid '{gridName}' ({localPos.X:0.0}, {localPos.Y:0.0})");
        }
        else
        {
            var mapCoords = _transform.GetMapCoordinates(physUid, xform);
            comp.History.Add($"GPS [{guid}] {entityName}: Space/Map {mapCoords.MapId} ({mapCoords.X:0.0}, {mapCoords.Y:0.0})");
        }
    }

    private void AppendNetworkScan(EntityUid localCompUid, TerminalProgramComponent comp)
    {
        var router = _router.FindNearestRouter(localCompUid);
        if (router == null)
        {
            comp.History.Add("scan: No reachable station router.");
            return;
        }

        _router.RefreshRouterDevices(router.Value);
        var netLabel = _router.GetConnectedNetworkLabel(localCompUid);
        var routerGuid = _router.EnsureDeviceGuid(router.Value.Owner);
        var headerPrefix = string.IsNullOrEmpty(netLabel)
            ? $"Router [{routerGuid}]"
            : $"Global Debug Router [{routerGuid}] ({netLabel})";
        comp.History.Add($"{headerPrefix} Active Network Hosts ({router.Value.Comp.ConnectedDevices.Count}):");
        foreach (var dGuid in router.Value.Comp.ConnectedDevices)
        {
            if (_router.TryFindDeviceByGuid(dGuid, out var dUid))
            {
                var blocked = router.Value.Comp.BlacklistedGuids.Contains(dGuid) ? " [BLACKLISTED]" : "";
                comp.History.Add($"  {dGuid}  {MetaData(dUid).EntityName}{blocked}");
            }
        }
    }

    private void AppendNetworkProbeQuery(EntityUid originCompUid, TerminalProgramComponent comp, string? filter)
    {
        var devices = _router.QueryDiscoverableDevices(originCompUid, out var routerGuid, out var err, filter);
        if (!string.IsNullOrEmpty(err))
        {
            comp.History.Add($"netprobe: {err}");
            return;
        }

        var filterSuffix = string.IsNullOrWhiteSpace(filter) ? string.Empty : $" (filter: '{filter.Trim()}')";
        comp.History.Add($"NETPROBE Router [{routerGuid}] — {devices.Count} discoverable device(s){filterSuffix}:");
        if (devices.Count == 0)
        {
            comp.History.Add("  (no matching discoverable devices responded)");
            return;
        }

        comp.History.Add("  GUID      TYPE          AUTH                NAME | DETAILS");
        foreach (var dev in devices)
        {
            var extraPart = string.IsNullOrEmpty(dev.ExtraInfo) ? string.Empty : $" | {dev.ExtraInfo}";
            comp.History.Add($"  {dev.Guid,-9} {dev.DeviceType,-13} {dev.AuthSummary,-19} {dev.Name}{extraPart}");
        }
    }

    private void HandleNetCommand(EntityUid compUid, TerminalProgramComponent comp, string[] parts, EntityUid actor)
    {
        if (!_computerQuery.TryComp(compUid, out var oxydComp))
            return;

        if (!_router.HasActiveNetworkCard(compUid))
        {
            comp.History.Add("net: No active network card installed (or network wire severed).");
            return;
        }

        if (parts.Length == 1 ||
            parts[1].Equals("status", StringComparison.OrdinalIgnoreCase) ||
            parts[1].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            var ssidText = string.IsNullOrEmpty(oxydComp.NetworkSsid) ? "Auto (Open)" : oxydComp.NetworkSsid;
            var pwTag = string.IsNullOrEmpty(oxydComp.NetworkPassword) ? string.Empty : " [Password Set]";
            var linked = _router.IsNetworkConnected(compUid);
            var linkLabel = oxydComp.NetworkDisconnected
                ? "DISCONNECTED"
                : linked ? (_router.GetConnectedNetworkLabel(compUid) ?? "ONLINE") : "OFFLINE";
            comp.History.Add($"net: Configured SSID={ssidText}{pwTag} | Link={linkLabel}");

            var available = _router.GetAvailableNetworksForComputer(compUid);
            if (available.Count == 0)
            {
                comp.History.Add("  No networks detected in range.");
            }
            else
            {
                comp.History.Add("  Available networks:");
                foreach (var net in available)
                {
                    var lockTag = net.RequiresPassword ? "[SECURED]" : "[OPEN]";
                    var connTag = net.IsConnected ? " *" : string.Empty;
                    comp.History.Add($"    {net.NetworkId} {lockTag}{connTag}");
                }
            }
            return;
        }

        if (parts[1].Equals("disconnect", StringComparison.OrdinalIgnoreCase))
        {
            if (!_computer.IsJailbrokenOs(compUid, oxydComp) &&
                !_computer.HasAnyAccessTag(compUid, actor,
                    new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") },
                    out _,
                    comp: oxydComp,
                    includeSystemAdmin: true))
            {
                comp.History.Add("net: Permission denied (SystemAdmin clearance required to disconnect).");
                return;
            }

            oxydComp.NetworkDisconnected = true;
            Dirty(compUid, oxydComp);
            _router.RefreshAllRouterProgramUis();
            if (oxydComp.BootProgram is { } dBootUid && Exists(dBootUid))
                RefreshOsUiAfterNetChange(compUid, dBootUid);
            comp.History.Add("net: Disconnected from network.");
            return;
        }

        string newSsid;
        string newPw;
        if (parts[1].Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            newSsid = string.Empty;
            newPw = string.Empty;
        }
        else if (parts[1].Equals("connect", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length < 3)
            {
                comp.History.Add("Usage: net [list|auto|disconnect|connect <ssid> [password]|<ssid> [password]]");
                return;
            }
            newSsid = parts[2];
            newPw = parts.Length > 3 ? parts[3] : string.Empty;
        }
        else
        {
            newSsid = parts[1];
            newPw = parts.Length > 2 ? parts[2] : string.Empty;
        }

        oxydComp.NetworkSsid = ComputerRateLimitSystem.Clamp(newSsid.Trim(), 48);
        oxydComp.NetworkPassword = ComputerRateLimitSystem.Clamp(newPw.Trim(), 64);
        oxydComp.NetworkDisconnected = false;
        Dirty(compUid, oxydComp);

        _router.RefreshAllRouterProgramUis();
        if (oxydComp.BootProgram is { } bootUid && Exists(bootUid))
            RefreshOsUiAfterNetChange(compUid, bootUid);

        var connected = _router.IsNetworkConnected(compUid);
        var label = _router.GetConnectedNetworkLabel(compUid);
        comp.History.Add(string.IsNullOrEmpty(oxydComp.NetworkSsid)
            ? (connected ? $"Network set to Auto (Connected: {label})." : "Network set to Auto (Offline).")
            : (connected ? $"Connected to network '{oxydComp.NetworkSsid}'." : $"Configured SSID '{oxydComp.NetworkSsid}' (Offline / Check password)."));
    }

    private void HandleDiscoverableCommand(EntityUid compUid, TerminalProgramComponent comp, string? arg)
    {
        if (!_computerQuery.TryComp(compUid, out var oxydComp))
            return;

        if (string.IsNullOrWhiteSpace(arg) || arg.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            comp.History.Add($"discoverable: {(oxydComp.NetworkDiscoverable ? "ON (visible to netprobe)" : "OFF (hidden from netprobe)")}");
            return;
        }

        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase) || arg.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            oxydComp.NetworkDiscoverable = true;
            Dirty(compUid, oxydComp);
            comp.History.Add("discoverable: ON — this device now advertises itself to network probes.");
            return;
        }

        if (arg.Equals("off", StringComparison.OrdinalIgnoreCase) || arg.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            oxydComp.NetworkDiscoverable = false;
            Dirty(compUid, oxydComp);
            comp.History.Add("discoverable: OFF — this device is now hidden from network probes.");
            return;
        }

        comp.History.Add("Usage: discoverable [on|off|status]");
    }

    private void AppendDirectoryListing(EntityUid compUid, string dir, TerminalProgramComponent comp)
    {
        if (!_fileSystem.TryFindFileSystem(compUid, out _, out var fs))
        {
            comp.History.Add("No hard drive installed.");
            return;
        }

        var normDir = dir.TrimEnd('/');
        var matches = fs.Files
            .Where(kv => dir == "/" || kv.Value.Directory.TrimEnd('/').Equals(normDir, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            comp.History.Add($"(empty directory: {dir})");
            return;
        }

        foreach (var (path, f) in matches)
            comp.History.Add($"  {path,-28} {f.Size,6} B  [{f.LastModified:hh\\:mm\\:ss}]{(f.IsReadOnly ? " [RO]" : "")}");
    }

    private void AppendCatFile(EntityUid compUid, string path, TerminalProgramComponent comp)
    {
        if (!_fileSystem.TryFindFileSystem(compUid, out _, out var fs) || !fs.Files.TryGetValue(path, out var file))
        {
            comp.History.Add($"cat: {path}: No such file.");
            return;
        }

        var rendered = file.ToCatString(compUid, maxEntries: 20);
        if (string.IsNullOrEmpty(rendered))
            return;

        foreach (var line in rendered.Split('\n'))
            comp.History.Add(line);
    }

    private bool CanModifyProtectedFile(EntityUid targetCompUid, EntityUid authCompUid, EntityUid actor, string path, VirtualFile? existing)
    {
        var isProtected = path.StartsWith("/sys/", StringComparison.OrdinalIgnoreCase) || (existing?.IsReadOnly == true);
        if (!isProtected)
            return true;

        return _computer.IsJailbrokenOs(targetCompUid) ||
               _computer.IsJailbrokenOs(authCompUid) ||
               _computer.HasAnyAccessTag(authCompUid, actor, new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") }, out _, includeSystemAdmin: true);
    }

    private void WriteTextFileCmd(EntityUid targetCompUid, EntityUid authCompUid, string path, string text, TerminalProgramComponent comp, EntityUid actor)
    {
        if (!_fileSystem.TryFindFileSystem(targetCompUid, out var driveUid, out var fs))
        {
            comp.History.Add("write: No hard drive installed.");
            return;
        }

        fs.Files.TryGetValue(path, out var existing);
        if (!CanModifyProtectedFile(targetCompUid, authCompUid, actor, path, existing))
        {
            comp.History.Add($"write: Permission denied modifying '{path}' (requires System Administrator access or Jailbroken OS).");
            return;
        }

        if (existing is { } rawExisting && rawExisting is not TextVirtualFile)
        {
            comp.History.Add($"write: '{path}' is not a text file.");
            return;
        }

        var idx = path.LastIndexOf('/');
        var dir = idx >= 0 ? path[..(idx + 1)] : "/";
        var fullName = idx >= 0 ? path[(idx + 1)..] : path;
        var dot = fullName.LastIndexOf('.');
        var name = dot > 0 ? fullName[..dot] : fullName;
        var ext = dot > 0 ? fullName[(dot + 1)..] : "txt";

        var preserveRo = existing?.IsReadOnly == true && !path.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase);
        if (existing != null)
            existing.IsReadOnly = false;

        var newFile = new TextVirtualFile
        {
            Name = name,
            Extension = ext,
            Directory = dir,
            TextContent = text,
            Size = Math.Max(32, text.Length),
            IsReadOnly = preserveRo
        };

        var ok = _fileSystem.TryWriteFile(driveUid.Value, newFile, fs);
        if (ok && path.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase))
        {
            fs.LogEntries = null;
            fs.LogHeader = null;
        }

        comp.History.Add(ok ? $"Wrote {path}." : "write: Failed (read-only or full).");
    }

    private void DeleteFileCmd(EntityUid targetCompUid, EntityUid authCompUid, string path, TerminalProgramComponent comp, EntityUid actor)
    {
        if (!_fileSystem.TryFindFileSystem(targetCompUid, out var driveUid, out var fs))
        {
            comp.History.Add($"rm: Failed to delete '{path}' (no hard drive).");
            return;
        }

        fs.Files.TryGetValue(path, out var existing);
        if (!CanModifyProtectedFile(targetCompUid, authCompUid, actor, path, existing))
        {
            comp.History.Add($"rm: Permission denied deleting '{path}' (requires System Administrator access or Jailbroken OS).");
            return;
        }

        if (existing != null)
            existing.IsReadOnly = false;

        if (_fileSystem.TryDeleteFile(driveUid.Value, path, fs))
        {
            if (path.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase))
            {
                fs.LogEntries = null;
                fs.LogHeader = null;
            }
            comp.History.Add($"Deleted {path}.");
        }
        else
        {
            comp.History.Add($"rm: Failed to delete '{path}'.");
        }
    }

    private static string? ResolveExistingFilePath(FileSystemComponent fs, string curDir, string rawArg)
    {
        var curResolved = ResolvePath(curDir, rawArg);
        if (fs.Files.ContainsKey(curResolved))
            return curResolved;

        var rootResolved = ResolvePath("/", rawArg);
        if (fs.Files.ContainsKey(rootResolved))
            return rootResolved;

        if (!rawArg.Contains('/'))
        {
            foreach (var (path, file) in fs.Files)
            {
                var fullName = $"{file.Name}.{file.Extension}";
                if (fullName.Equals(rawArg, StringComparison.OrdinalIgnoreCase))
                    return path;
            }
        }

        return null;
    }

    private void HandleFilePositionCommand(
        EntityUid targetCompUid,
        EntityUid authCompUid,
        string[] args,
        string curDir,
        TerminalProgramComponent comp,
        EntityUid actor)
    {
        if (!_fileSystem.TryFindFileSystem(targetCompUid, out var driveUid, out var fs))
        {
            comp.History.Add("fpos: No hard drive installed.");
            return;
        }

        if (args.Length == 0)
        {
            if (fs.Files.Count == 0)
            {
                comp.History.Add("fpos: Hard drive is empty.");
                return;
            }

            var pos = 1;
            foreach (var (path, f) in fs.Files)
            {
                comp.History.Add($"  {pos,2}: {path,-28} {f.Size,6} B{(f.IsReadOnly ? " [RO]" : "")}");
                pos++;
            }

            comp.History.Add("Usage: fpos <file> <pos|top|bottom|up|down|before <target>|after <target>>");
            return;
        }

        var filePath = ResolveExistingFilePath(fs, curDir, args[0]);
        if (filePath == null)
        {
            comp.History.Add($"fpos: '{args[0]}': No such file.");
            return;
        }

        if (args.Length == 1)
        {
            var curIdx = _fileSystem.GetFilePosition(fs, filePath);
            comp.History.Add($"{filePath}: position {curIdx + 1}/{fs.Files.Count}.");
            return;
        }

        if (filePath.StartsWith("/sys/", StringComparison.OrdinalIgnoreCase) &&
            !CanModifyProtectedFile(targetCompUid, authCompUid, actor, filePath, fs.Files[filePath]))
        {
            comp.History.Add($"fpos: Permission denied reordering '{filePath}' (requires System Administrator access or Jailbroken OS).");
            return;
        }

        var op = args[1].ToLowerInvariant();
        bool ok;
        switch (op)
        {
            case "top":
            case "first":
                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, 0, fs);
                break;

            case "bottom":
            case "last":
                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, fs.Files.Count - 1, fs);
                break;

            case "up":
            {
                var curIdx = _fileSystem.GetFilePosition(fs, filePath);
                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, Math.Max(0, curIdx - 1), fs);
                break;
            }

            case "down":
            {
                var curIdx = _fileSystem.GetFilePosition(fs, filePath);
                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, Math.Min(fs.Files.Count - 1, curIdx + 1), fs);
                break;
            }

            case "before":
            case "above":
            {
                if (args.Length < 3)
                {
                    comp.History.Add("Usage: fpos <file> before <targetFile>");
                    return;
                }

                var targetPath = ResolveExistingFilePath(fs, curDir, args[2]);
                if (targetPath == null)
                {
                    comp.History.Add($"fpos: Target '{args[2]}': No such file.");
                    return;
                }

                ok = _fileSystem.TryMoveFileBefore(driveUid.Value, filePath, targetPath, fs);
                break;
            }

            case "after":
            case "below":
            {
                if (args.Length < 3)
                {
                    comp.History.Add("Usage: fpos <file> after <targetFile>");
                    return;
                }

                var targetPath = ResolveExistingFilePath(fs, curDir, args[2]);
                if (targetPath == null)
                {
                    comp.History.Add($"fpos: Target '{args[2]}': No such file.");
                    return;
                }

                ok = _fileSystem.TryMoveFileAfter(driveUid.Value, filePath, targetPath, fs);
                break;
            }

            default:
                if (!int.TryParse(args[1], out var pos1Based))
                {
                    comp.History.Add("Usage: fpos <file> <pos|top|bottom|up|down|before <target>|after <target>>");
                    return;
                }

                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, pos1Based - 1, fs);
                break;
        }

        if (ok)
        {
            var newIdx = _fileSystem.GetFilePosition(fs, filePath);
            comp.History.Add($"Moved '{filePath}' to position {newIdx + 1}/{fs.Files.Count}.");
        }
        else
        {
            comp.History.Add($"fpos: Failed to reorder '{filePath}'.");
        }
    }

    private static void ApplyDestinationPath(VirtualFile clone, string rawDest, string baseDir)
    {
        var resolvedDest = ResolvePath(baseDir, rawDest);
        if (rawDest.EndsWith('/') || resolvedDest == "/")
        {
            clone.Directory = SharedFileSystemSystem.NormalizeDirectory(resolvedDest);
            return;
        }

        var slash = resolvedDest.LastIndexOf('/');
        var destDir = slash >= 0 ? resolvedDest[..(slash + 1)] : "/";
        var destNameFull = slash >= 0 ? resolvedDest[(slash + 1)..] : resolvedDest;
        var dot = destNameFull.LastIndexOf('.');
        if (dot > 0)
        {
            clone.Directory = destDir;
            clone.Name = destNameFull[..dot];
            clone.Extension = destNameFull[(dot + 1)..];
        }
        else if (!string.IsNullOrWhiteSpace(destNameFull))
        {
            clone.Directory = destDir;
            clone.Name = destNameFull;
        }
    }

    private void HandleDiskCommand(
        EntityUid targetCompUid,
        EntityUid authCompUid,
        string[] args,
        string curDir,
        TerminalProgramComponent comp,
        EntityUid actor)
    {
        if (!_computer.TryGetInsertedDisk(targetCompUid, out var diskUid, out var diskFs, out var diskName))
        {
            comp.History.Add("disk: No data disk inserted.");
            return;
        }

        var sub = args.Length == 0 ? "ls" : args[0].ToLowerInvariant();
        switch (sub)
        {
            case "ls":
            case "dir":
            case "list":
            {
                var filterDir = args.Length > 1 ? SharedFileSystemSystem.NormalizeDirectory(args[1]) : "/";
                var normFilter = filterDir.TrimEnd('/');
                var matches = diskFs.Files
                    .Where(kv => filterDir == "/" || kv.Value.Directory.TrimEnd('/').Equals(normFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                comp.History.Add($"Disk [{diskName}] ({diskFs.UsedStorageBytes}/{diskFs.MaxStorageBytes} B):");
                if (matches.Count == 0)
                {
                    comp.History.Add("  (empty)");
                    return;
                }

                foreach (var (path, f) in matches)
                    comp.History.Add($"  {path,-28} {f.Size,6} B{(f.IsReadOnly ? " [RO]" : "")}");
                break;
            }

            case "cat":
            {
                if (args.Length < 2)
                {
                    comp.History.Add("Usage: disk cat <file>");
                    return;
                }

                var diskPath = ResolveExistingFilePath(diskFs, "/", args[1]);
                if (diskPath == null || !diskFs.Files.TryGetValue(diskPath, out var diskFile))
                {
                    comp.History.Add($"disk cat: '{args[1]}': No such file on disk.");
                    return;
                }

                var rendered = diskFile.ToCatString(diskUid, maxEntries: 20);
                if (!string.IsNullOrEmpty(rendered))
                {
                    foreach (var line in rendered.Split('\n'))
                        comp.History.Add(line);
                }
                break;
            }

            case "pull":
            case "get":
            case "cp":
            {
                if (args.Length < 2)
                {
                    comp.History.Add("Usage: disk pull <diskFile> [hddDest]");
                    return;
                }

                if (!_fileSystem.TryFindFileSystem(targetCompUid, out var hddUid, out var hddFs))
                {
                    comp.History.Add("disk pull: No hard drive installed.");
                    return;
                }

                var srcPath = ResolveExistingFilePath(diskFs, "/", args[1]);
                if (srcPath == null || !diskFs.Files.TryGetValue(srcPath, out var srcFile))
                {
                    comp.History.Add($"disk pull: '{args[1]}': No such file on disk.");
                    return;
                }

                if (_fileSystem.IsCopyProtected(srcFile))
                {
                    comp.History.Add("disk pull: Cannot pull copy-protected file.");
                    return;
                }

                var clone = srcFile.Clone();
                clone.IsReadOnly = false;

                if (args.Length >= 3)
                    ApplyDestinationPath(clone, args[2], curDir);

                var destFullPath = SharedFileSystemSystem.NormalizePath(clone.FullPath);
                hddFs.Files.TryGetValue(destFullPath, out var existingHdd);
                if (!CanModifyProtectedFile(targetCompUid, authCompUid, actor, destFullPath, existingHdd))
                {
                    comp.History.Add($"disk pull: Permission denied writing '{destFullPath}' (requires System Administrator access or Jailbroken OS).");
                    return;
                }

                if (_fileSystem.TryWriteFile(hddUid.Value, clone, hddFs))
                {
                    _fileSystem.LogSystemActivity(hddUid.Value, "DISK-PULL", $"Pulled {srcPath} from {diskName}", fileName: destFullPath);
                    comp.History.Add($"Pulled '{srcPath}' from {diskName} -> '{destFullPath}'.");
                }
                else
                {
                    comp.History.Add($"disk pull: Failed to write '{destFullPath}' (hard drive full or read-only).");
                }
                break;
            }

            case "push":
            case "put":
            {
                if (args.Length < 2)
                {
                    comp.History.Add("Usage: disk push <hddFile> [diskDest]");
                    return;
                }

                if (!_fileSystem.TryFindFileSystem(targetCompUid, out _, out var hddFs))
                {
                    comp.History.Add("disk push: No hard drive installed.");
                    return;
                }

                var srcPath = ResolveExistingFilePath(hddFs, curDir, args[1]);
                if (srcPath == null || !hddFs.Files.TryGetValue(srcPath, out var srcFile))
                {
                    comp.History.Add($"disk push: '{args[1]}': No such file on hard drive.");
                    return;
                }

                if (_fileSystem.IsCopyProtected(srcFile))
                {
                    comp.History.Add("disk push: Cannot copy protected file.");
                    return;
                }

                var clone = srcFile.Clone();
                if (args.Length >= 3)
                    ApplyDestinationPath(clone, args[2], "/");

                var destFullPath = SharedFileSystemSystem.NormalizePath(clone.FullPath);
                if (_fileSystem.TryWriteFile(diskUid, clone, diskFs))
                    comp.History.Add($"Pushed '{srcPath}' -> {diskName}:'{destFullPath}'.");
                else
                    comp.History.Add($"disk push: Failed to write '{destFullPath}' (disk full or read-only).");
                break;
            }

            case "eject":
                if (_computer.TryEjectInsertedDisk(targetCompUid, actor, out var ejectMsg))
                    comp.History.Add(ejectMsg);
                else
                    comp.History.Add($"disk eject: {ejectMsg}");
                break;

            default:
                comp.History.Add("Usage: disk [ls [dir] | pull <diskFile> [hddDest] | push <hddFile> [diskDest] | cat <file> | eject]");
                break;
        }
    }

    private void HandleDownloadAccessCommand(
        EntityUid targetCompUid,
        EntityUid authCompUid,
        string[] args,
        TerminalProgramComponent comp,
        EntityUid actor)
    {
        if (!_dataServer.TryGetDataServer(targetCompUid, out var srv))
        {
            comp.History.Add("dlaccess: Target computer is not a DataServer.");
            return;
        }

        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        if (sub == "list")
        {
            var rules = _dataServer.GetAllDownloadAccessRules(srv.Owner);
            if (rules.Count == 0)
            {
                comp.History.Add("dlaccess: No download access restrictions configured.");
                return;
            }

            comp.History.Add("=== SERVER DOWNLOAD ACCESS RULES ===");
            foreach (var (path, tags) in rules.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var summary = tags.Count == 0 ? "PUBLIC" : string.Join(", ", tags.Select(t => t.Id));
                comp.History.Add($"  {path} -> {summary}");
            }
            return;
        }

        if (!_computer.HasAnyAccessTag(authCompUid, actor, new[] { new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>("SystemAdmin") }, out _, includeSystemAdmin: true))
        {
            comp.History.Add("dlaccess: Permission denied (SystemAdmin clearance required).");
            return;
        }

        if (sub == "clear" && args.Length >= 2)
        {
            var path = SharedFileSystemSystem.NormalizePath(args[1]);
            _dataServer.ClearDownloadAccessRule(srv.Owner, path);
            comp.History.Add($"dlaccess: Cleared download access restriction for '{path}' (now PUBLIC).");
            return;
        }

        if (sub == "set" && args.Length >= 3)
        {
            var path = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args[1], 192));
            var rawTags = ComputerRateLimitSystem.Clamp(args[2], 256)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var tags = new List<Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>>();
            foreach (var rawTag in rawTags)
            {
                if (!_proto.HasIndex<Content.Shared.Access.AccessLevelPrototype>(rawTag))
                {
                    comp.History.Add($"dlaccess: Unknown access level '{rawTag}'.");
                    return;
                }
                tags.Add(new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>(rawTag));
            }
            _dataServer.SetDownloadAccessRule(srv.Owner, path, tags);
            comp.History.Add($"dlaccess: Set '{path}' -> {(tags.Count == 0 ? "PUBLIC" : string.Join(", ", tags.Select(t => t.Id)))}.");
            return;
        }

        if (sub == "add" && args.Length >= 3)
        {
            var path = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args[1], 192));
            var rawTag = ComputerRateLimitSystem.Clamp(args[2].Trim(), 64);
            if (!_proto.HasIndex<Content.Shared.Access.AccessLevelPrototype>(rawTag))
            {
                comp.History.Add($"dlaccess: Unknown access level '{rawTag}'.");
                return;
            }
            var tag = new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>(rawTag);
            _dataServer.AddDownloadAccessTag(srv.Owner, path, tag);
            comp.History.Add($"dlaccess: Added '{tag.Id}' to '{path}'.");
            return;
        }

        if (sub == "remove" && args.Length >= 3)
        {
            var path = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args[1], 192));
            var rawTag = ComputerRateLimitSystem.Clamp(args[2].Trim(), 64);
            if (!_proto.HasIndex<Content.Shared.Access.AccessLevelPrototype>(rawTag))
            {
                comp.History.Add($"dlaccess: Unknown access level '{rawTag}'.");
                return;
            }
            var tag = new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>(rawTag);
            var removed = _dataServer.RemoveDownloadAccessTag(srv.Owner, path, tag);
            comp.History.Add(removed
                ? $"dlaccess: Removed '{tag.Id}' from '{path}'."
                : $"dlaccess: Tag '{tag.Id}' not found on '{path}'.");
            return;
        }

        comp.History.Add("Usage: dlaccess <list|set <path> <Tag1,Tag2>|add <path> <Tag>|remove <path> <Tag>|clear <path>>");
    }

    private void RefreshOsUiAfterNetChange(EntityUid compUid, EntityUid bootUid)
    {
        var hwEv = new ComputerHardwareChangedEvent(compUid);
        RaiseLocalEvent(bootUid, ref hwEv);
        if (HasComp<PdaOsProgramComponent>(bootUid))
            EntityManager.System<PdaOsSystem>().UpdatePdaOsUi(bootUid);
    }

    private void AppendProcessList(EntityUid compUid, TerminalProgramComponent comp, string guid)
    {
        if (!_computerQuery.TryComp(compUid, out var oxyd))
            return;

        var viewed = oxyd.ActiveProgram ?? oxyd.BootProgram;
        comp.History.Add($"Processes on [{guid}] ({oxyd.RunningPrograms.Count}):");
        foreach (var pUid in oxyd.RunningPrograms)
        {
            if (!TryComp<ProgramComponent>(pUid, out var p))
                continue;
            var flags = (p.IsBootProgram ? " [BOOT]" : "") + (pUid == viewed ? " [VIEW]" : "");
            comp.History.Add($"  {pUid.Id,-5} {p.Title,-20} {p.RamUsageMb,3}QB{flags,-15} {p.ExecutablePath}");
        }
    }

    private void HandleViewCommand(EntityUid targetCompUid, TerminalProgramComponent comp, string[] args, EntityUid actor)
    {
        if (!_computerQuery.TryComp(targetCompUid, out var oxyd))
        {
            comp.History.Add("view: Computer unavailable.");
            return;
        }

        var current = oxyd.ActiveProgram ?? oxyd.BootProgram;
        if (args.Length == 0)
        {
            var curTitle = current is { } curUid && TryComp<ProgramComponent>(curUid, out var curProg)
                ? $"{curProg.Title} (PID {curUid.Id}, {curProg.ExecutablePath})"
                : "(none)";
            comp.History.Add($"Current view: {curTitle}");
            AppendProcessList(targetCompUid, comp, _guid.GetGuid(targetCompUid));
            comp.History.Add("Usage: view <app|pid|boot>");
            return;
        }

        var query = string.Join(" ", args).Trim();
        EntityUid matched = EntityUid.Invalid;

        if ((query.Equals("boot", StringComparison.OrdinalIgnoreCase) ||
             query.Equals("default", StringComparison.OrdinalIgnoreCase)) &&
            oxyd.BootProgram is { } bootUid &&
            Exists(bootUid))
        {
            matched = bootUid;
        }
        else if (int.TryParse(query, out var pid))
        {
            matched = oxyd.RunningPrograms.FirstOrDefault(p => p.Id == pid);
        }
        else
        {
            var normalizedBin = query.StartsWith("/", StringComparison.Ordinal)
                ? query
                : query.EndsWith(".nte", StringComparison.OrdinalIgnoreCase)
                    ? $"/bin/{query}"
                    : $"/bin/{query}.nte";

            foreach (var pUid in oxyd.RunningPrograms)
            {
                if (!TryComp<ProgramComponent>(pUid, out var p))
                    continue;

                var fileName = p.ExecutablePath.Contains('/')
                    ? p.ExecutablePath[(p.ExecutablePath.LastIndexOf('/') + 1)..]
                    : p.ExecutablePath;
                var stem = fileName.EndsWith(".nte", StringComparison.OrdinalIgnoreCase)
                    ? fileName[..^4]
                    : fileName;

                if (p.ExecutablePath.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                    p.ExecutablePath.Equals(normalizedBin, StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                    stem.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                    p.Title.Equals(query, StringComparison.OrdinalIgnoreCase))
                {
                    matched = pUid;
                    break;
                }
            }

            if (!matched.IsValid())
            {
                foreach (var pUid in oxyd.RunningPrograms)
                {
                    if (!TryComp<ProgramComponent>(pUid, out var p))
                        continue;

                    if (p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        p.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = pUid;
                        break;
                    }
                }
            }
        }

        if (!matched.IsValid() || !TryComp<ProgramComponent>(matched, out var matchedProg))
        {
            comp.History.Add($"view: No running program matching '{query}'. Run 'ps' to list active PIDs.");
            return;
        }

        if (_computer.SwitchActiveProgram(targetCompUid, matched, oxyd, actor))
            comp.History.Add($"Screen view set to '{matchedProg.Title}' (PID {matched.Id}, {matchedProg.ExecutablePath}).");
        else
            comp.History.Add($"view: Failed to switch display to '{query}'.");
    }

    private void AppendHardwareMetrics(EntityUid compUid, TerminalProgramComponent comp, string guid)
    {
        var s = CompOrNull<ComputerStatsComponent>(compUid);
        if (s == null)
        {
            comp.History.Add("Hardware telemetry unavailable.");
            return;
        }

        comp.History.Add($"Hardware Telemetry [{guid}]:");
        comp.History.Add($"  CPU: {(s.HasCpu ? $"{s.CpuFrequencyMhz} MHz (load {s.CurrentCpuLoadPercent:0.#}%, {s.UsedCpuUnits:0.#}/{s.CpuCapacity:0} units)" : "NONE")}");
        comp.History.Add($"  RAM: {s.UsedRamMb} / {s.RamMb} QB");
        comp.History.Add($"  HDD: {ComputerSizeFormat.FormatStorageQb(s.UsedStorageBytes)} / {ComputerSizeFormat.FormatStorageQb(s.StorageBytes)} ({(s.HasHardDrive ? "ONLINE" : "MISSING")})");
        comp.History.Add($"  NIC: {(s.HasNetworkCard ? $"DL={ComputerSizeFormat.FormatRateQb(s.NetworkBandwidthBps)} UL={ComputerSizeFormat.FormatRateQb(s.NetworkUploadBandwidthBps)}" : "NONE")}");
    }

    private static string NormalizeDir(string current, string target)
    {
        if (string.IsNullOrWhiteSpace(target) || target == "/")
            return "/";
        if (target == "~")
            return "/notes/";
        var combined = target.StartsWith('/') ? target : $"{current.TrimEnd('/')}/{target}";
        var segments = combined.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>();
        foreach (var seg in segments)
        {
            if (seg == ".")
                continue;
            if (seg == "..")
            {
                if (stack.Count > 0)
                    stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(seg);
        }
        var result = stack.Count == 0 ? "/" : "/" + string.Join('/', stack) + "/";
        return result.Length > MaxDirectoryLength ? "/" : result;
    }

    private static string ResolvePath(string currentDir, string path)
    {
        var combined = path.StartsWith('/')
            ? path
            : (currentDir == "/" ? "/" + path : $"{currentDir.TrimEnd('/')}/{path}");
        return SharedFileSystemSystem.NormalizePath(combined);
    }

    private static string BuildPrompt(string localGuid, TerminalProgramComponent comp)
    {
        if (comp.ConnectedRemoteGuid != null)
        {
            if (comp.SshLocalMode)
                return $"[LOCAL {localGuid}]$ ";
            if (comp.IsPhysicalLink)
                return $"[JTAG:{comp.ConnectedRemoteGuid}:{comp.RemoteDirectory}]$ ";
            return $"{comp.ConnectedRemoteUser ?? "admin"}@{comp.ConnectedRemoteGuid}:{comp.RemoteDirectory}$ ";
        }
        return $"[{localGuid}:{comp.CurrentDirectory}]$ ";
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
