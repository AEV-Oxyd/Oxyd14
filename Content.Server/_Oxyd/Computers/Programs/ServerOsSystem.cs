using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Robust.Server.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for the Universal Server OS (<see cref="DataServerOsProgramComponent"/> / <c>/bin/server_os.ntos</c>).
/// Generic OS shell behavior is handled by <see cref="OsProgramSystem"/> via <see cref="OsShellComponent"/>;
/// this system manages declared <see cref="ServerServicePrototype"/> services, <c>/sys/boot.cfg</c>
/// always-run protection, and server-specific configuration.
/// </summary>
public sealed partial class ServerOsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private OsProgramSystem _osPrograms = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;

    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<OsShellComponent> _shellQuery = default!;

    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<DataServerOsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<ServerOsSetNameMessage>(OnSetServerName);
            subs.Event<ServerOsToggleServiceMessage>(OnToggleService);
            subs.Event<ServerOsToggleBootAppMessage>(OnToggleBootApp);
            subs.Event<ServerOsToggleRemoteControlMessage>(OnToggleRemoteControl);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<DataServerOsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (_shellQuery.TryComp(ent.Owner, out var shell) &&
            !shell.DefaultAppLaunched &&
            _computerQuery.TryComp(args.ComputerUid, out var comp))
        {
            shell.DefaultAppLaunched = true;
            LaunchServiceAndStartupApps(args.ComputerUid, comp);
        }

        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRefreshUi(Entity<DataServerOsProgramComponent> ent, ref OsShellRefreshUiEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnBeforeCloseProgram(Entity<DataServerOsProgramComponent> ent, ref OsShellBeforeCloseProgramEvent args)
    {
        if (_programQuery.TryComp(args.TargetProgramUid, out var targetProg) &&
            IsBootAlwaysRunApp(args.ComputerUid, targetProg.ExecutablePath))
        {
            _computer.SendProgramActionToast(
                ent.Owner,
                $"Cannot close '{targetProg.Title}' — configured as an always-run app in /sys/boot.cfg.",
                args.Actor,
                ComputerToastSeverity.Warning);
            args.Cancelled = true;
        }
    }

    private void OnSetServerName(Entity<DataServerOsProgramComponent> ent, ref ServerOsSetNameMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _) ||
            !HasServerAdminAccess(compUid, args.Actor, ent.Owner))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            _computer.SendProgramActionToast(ent.Owner, "No DataServer component bound to this host.", args.Actor, ComputerToastSeverity.Warning);
            return;
        }

        var cleaned = ComputerRateLimitSystem.Clamp((args.ServerName ?? string.Empty).Trim(), 48);
        dsEnt.Comp.ServerName = cleaned;
        Dirty(dsEnt);

        _router.RefreshAllRouterProgramUis();
        var display = _dataServer.GetServerDisplayName(dsEnt.Owner);
        _computer.SendProgramActionToast(
            ent.Owner,
            string.IsNullOrEmpty(cleaned) ? $"Server advertised name reset to '{display}'." : $"Server advertised name set to '{display}'.",
            args.Actor,
            ComputerToastSeverity.Success);
        UpdateUi(ent.Owner);
    }

    private void OnToggleService(Entity<DataServerOsProgramComponent> ent, ref ServerOsToggleServiceMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _) ||
            !HasServerAdminAccess(compUid, args.Actor, ent.Owner))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!_proto.TryIndex<ServerServicePrototype>(args.ServiceId, out var svcProto))
            return;

        if (!_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            _computer.SendProgramActionToast(ent.Owner, "No DataServer component bound to this host.", args.Actor, ComputerToastSeverity.Warning);
            return;
        }

        var svcName = string.IsNullOrWhiteSpace(svcProto.Name) ? svcProto.ID : svcProto.Name;
        var enabled = !dsEnt.Comp.ServerProtocols.Contains(svcProto.ID);
        if (enabled)
        {
            if (svcProto.UniqueInNetwork &&
                _router.HasOtherServerWithServiceOnNetwork(dsEnt.Owner, svcProto.ID, out _))
            {
                _computer.SendProgramActionToast(
                    ent.Owner,
                    $"Service '{svcName}' is already provided by another server on this network.",
                    args.Actor,
                    ComputerToastSeverity.Warning);
                UpdateUi(ent.Owner);
                return;
            }

            dsEnt.Comp.ServerProtocols.Add(svcProto.ID);
        }
        else
        {
            dsEnt.Comp.ServerProtocols.Remove(svcProto.ID);
            ent.Comp.DeclaredServices.RemoveAll(id => string.Equals(id.Id, svcProto.ID, StringComparison.OrdinalIgnoreCase));
            Dirty(ent);
        }

        Dirty(dsEnt);
        _router.UpdateDeviceGroupingTags(dsEnt.Owner);
        _router.RefreshAllRouterProgramUis();

        _computer.SendProgramActionToast(
            ent.Owner,
            enabled ? $"Enabled service '{svcName}'." : $"Disabled service '{svcName}'.",
            args.Actor,
            ComputerToastSeverity.Info);
        UpdateUi(ent.Owner);
    }

    private void OnToggleBootApp(Entity<DataServerOsProgramComponent> ent, ref ServerOsToggleBootAppMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _) ||
            !HasServerAdminAccess(compUid, args.Actor, ent.Owner))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) || driveUid == null || fs == null)
        {
            _computer.SendProgramActionToast(ent.Owner, "No hard drive available.", args.Actor, ComputerToastSeverity.Error);
            return;
        }

        var normalized = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args.ExecutablePath, 192));
        if (!fs.Files.TryGetValue(normalized, out var file) ||
            file is not ProgramVirtualFile pvf ||
            !SharedFileSystemSystem.IsAppExecutable(pvf))
        {
            _computer.SendProgramActionToast(ent.Owner, $"Executable '{normalized}' not found on drive.", args.Actor, ComputerToastSeverity.Warning);
            return;
        }

        var apps = _fileSystem.GetBootAlwaysRunApps(fs);
        var idx = apps.FindIndex(a => string.Equals(a, normalized, StringComparison.OrdinalIgnoreCase));
        var added = idx < 0;
        if (added)
            apps.Add(normalized);
        else
            apps.RemoveAt(idx);

        if (!_fileSystem.SetBootAlwaysRunApps(driveUid.Value, fs, apps))
        {
            _computer.SendProgramActionToast(ent.Owner, "Failed to update /sys/boot.cfg (drive full or read-only).", args.Actor, ComputerToastSeverity.Error);
            return;
        }

        _computer.SendProgramActionToast(
            ent.Owner,
            added ? $"Added '{normalized}' to /sys/boot.cfg always-run." : $"Removed '{normalized}' from /sys/boot.cfg always-run.",
            args.Actor,
            ComputerToastSeverity.Info);
        UpdateUi(ent.Owner);
    }

    private void OnToggleRemoteControl(Entity<DataServerOsProgramComponent> ent, ref ServerOsToggleRemoteControlMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!_computer.IsJailbrokenOs(compUid, comp) &&
            !_computer.HasAnyAccessTag(
                compUid,
                args.Actor,
                new[] { SystemAdminAccess },
                out _,
                comp: comp,
                includeSystemAdmin: true))
        {
            _computer.SendProgramActionToast(ent.Owner, "Permission denied (SystemAdmin clearance required).", args.Actor, ComputerToastSeverity.Error);
            UpdateUi(ent.Owner);
            return;
        }

        comp.AllowRemoteControl = !comp.AllowRemoteControl;
        Dirty(compUid, comp);

        _computer.SendProgramActionToast(
            ent.Owner,
            comp.AllowRemoteControl ? "Remote control enabled." : "Remote control disabled.",
            args.Actor,
            ComputerToastSeverity.Info);
        UpdateUi(ent.Owner);
    }

    public HashSet<string> ResolveEnabledServiceIds(DataServerOsProgramComponent osComp, EntityUid compUid)
    {
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in osComp.DeclaredServices)
        {
            if (!string.IsNullOrWhiteSpace(id))
                enabled.Add(id);
        }

        if (_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            foreach (var protoId in dsEnt.Comp.ServerProtocols)
            {
                if (!string.IsNullOrWhiteSpace(protoId))
                    enabled.Add(protoId);
            }
        }

        return enabled;
    }

    private bool IsBootAlwaysRunApp(EntityUid compUid, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        if (!_fileSystem.TryFindFileSystem(compUid, out _, out var fs) || fs == null)
            return false;

        var normalized = SharedFileSystemSystem.NormalizePath(executablePath);
        foreach (var appPath in _fileSystem.GetBootAlwaysRunApps(fs))
        {
            if (string.Equals(appPath, normalized, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private bool HasServerAdminAccess(EntityUid compUid, EntityUid actor, EntityUid progUid)
    {
        if (_computer.IsJailbrokenOs(compUid) ||
            _computer.HasAnyAccessTag(compUid, actor, new[] { SystemAdminAccess }, out _, includeSystemAdmin: true))
        {
            return true;
        }

        _computer.SendProgramActionToast(progUid, "Permission denied (SystemAdmin clearance required).", actor, ComputerToastSeverity.Error);
        return false;
    }

    private void LaunchServiceAndStartupApps(EntityUid compUid, OxydComputerComponent comp)
    {
        var launched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryLaunch(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !launched.Add(path))
                return;

            _computer.TryLaunchExecutable(compUid, path, out _, out _);
        }

        if (_fileSystem.TryFindFileSystem(compUid, out _, out var fs) && fs != null)
        {
            foreach (var appPath in _fileSystem.GetBootAlwaysRunApps(fs))
                TryLaunch(appPath);
        }

        foreach (var startupPath in comp.EmbeddedStartupApps)
            TryLaunch(startupPath);

        if (!string.IsNullOrWhiteSpace(comp.EmbeddedDefaultAppPath))
            TryLaunch(comp.EmbeddedDefaultAppPath);
    }

    public void UpdateUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<DataServerOsProgramComponent>(progUid, out var osComp) ||
            !_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        var currentView = _shellQuery.TryComp(progUid, out var shell) ? shell.CurrentView : OsShellView.Home;
        var stats = _statsQuery.CompOrNull(compUid) ?? EnsureComp<ComputerStatsComponent>(compUid);
        var (installed, running) = _osPrograms.BuildProgramLists(compUid, comp);
        var ports = _computer.GetMirroredPorts(compUid, comp);
        var hwSummary = _osPrograms.BuildHardwareSummary(compUid, comp, stats);

        string? diskName = null;
        if (_computer.TryGetInsertedDisk(compUid, out _, out _, out var insDiskName))
            diskName = insDiskName;

        _fileSystem.TryFindFileSystem(compUid, out _, out var fs);
        var bootAlwaysRunApps = _fileSystem.GetBootAlwaysRunApps(fs);
        var enabledIds = ResolveEnabledServiceIds(osComp, compUid);
        var services = _proto.EnumeratePrototypes<ServerServicePrototype>()
            .OrderBy(s => string.IsNullOrWhiteSpace(s.Name) ? s.ID : s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new ServerServiceEntryDto(
                s.ID,
                string.IsNullOrWhiteSpace(s.Name) ? s.ID : s.Name,
                s.Description,
                new List<string>(s.RequiredApps),
                enabledIds.Contains(s.ID),
                _dataServer.HasRequiredAppsForService(fs, s.ID)))
            .ToList();

        var serverName = _dataServer.TryGetDataServer(compUid, out var dsEnt)
            ? dsEnt.Comp.ServerName
            : string.Empty;

        var authLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);

        NetEntity? activeChild = comp.ActiveProgram is { } ap && Exists(ap) && ap != progUid
            ? GetNetEntity(ap)
            : null;

        _ui.SetUiState(progUid, ProgramUiKey.Key, new ServerOsUiState(
            comp.HostTitle,
            comp.HostSubtitle,
            comp.BorderColor,
            serverName,
            diskName,
            currentView,
            activeChild,
            services,
            bootAlwaysRunApps,
            installed,
            running,
            ports,
            hwSummary,
            string.IsNullOrWhiteSpace(authLabel) ? null : authLabel));
    }
}
