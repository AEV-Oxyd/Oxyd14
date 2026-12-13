using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Power.EntitySystems;
using Content.Server.Radio.EntitySystems;
using Content.Server.Research.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Emag.Systems;
using Content.Shared.IdentityManagement;
using Content.Shared.Radio;
using Content.Shared.Radio.Components;
using Content.Shared.Research.Components;
using Content.Shared.Research.Prototypes;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for /bin/research_console.nte (R&amp;D Console).
/// Connects over the network to an available R&amp;D Server (EmbeddedComputerHost + ResearchServer)
/// to inspect the tech tree and unlock technologies, which generates .ntrsf blueprint files on the server.
/// </summary>
public sealed partial class ResearchConsoleProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private ResearchSystem _research = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private RadioSystem _radio = default!;
    [Dependency] private IdentitySystem _identity = default!;
    [Dependency] private EmagSystem _emag = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ResearchServerComponent> _serverQuery = default!;
    [Dependency] private EntityQuery<TechnologyDatabaseComponent> _techDbQuery = default!;
    [Dependency] private EntityQuery<AccessReaderComponent> _accessQuery = default!;

    private static readonly ProtoId<RadioChannelPrototype> ScienceChannel = "Science";

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<ResearchConsoleProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnBuiClosed);
            subs.Event<ResearchConsoleActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<ResearchConsoleProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<ResearchConsoleProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnHardwareChanged(Entity<ResearchConsoleProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnTerminated(Entity<ResearchConsoleProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.ResearchSubscription, "Research console terminated.");
    }

    [SubscribeLocalEvent]
    private void OnServiceSubscriptionChanged(Entity<ResearchConsoleProgramComponent> ent, ref NetworkServiceSubscriptionChangedEvent args)
    {
        if (args.ServiceType != NetworkConnectionType.ResearchSubscription)
            return;

        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnServerUpdated(ref ResearchServerUpdatedEvent ev)
    {
        _router.ForEachServiceSubscriber(
            ev.Server,
            NetworkConnectionType.ResearchSubscription,
            (progUid, compUid) =>
            {
                if (TryComp<ResearchConsoleProgramComponent>(progUid, out var comp))
                    UpdateUi(progUid, compUid, comp);
            });
    }

    private void OnBuiOpened(Entity<ResearchConsoleProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        ent.Comp.ManuallyDisconnected = false;
        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnBuiClosed(Entity<ResearchConsoleProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key) &&
            _programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid)
        {
            _router.UnsubscribeFromService(compUid, ent.Owner, NetworkConnectionType.ResearchSubscription, "Research console closed.");
        }
    }

    private void OnUiAction(Entity<ResearchConsoleProgramComponent> ent, ref ResearchConsoleActionMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (args.Action)
        {
            case ResearchConsoleAction.Refresh:
                ent.Comp.StatusMessage = "Synchronized with R&D network.";
                break;

            case ResearchConsoleAction.SelectServer:
                var targetGuid = (args.Argument ?? string.Empty).Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(targetGuid))
                    break;

                ent.Comp.ManuallyDisconnected = false;
                ent.Comp.SelectedServerGuid = targetGuid;
                if (TryResolveConnectedServer(compUid, ent.Comp, out var srvUid, out var srvComp, out _))
                    ent.Comp.StatusMessage = $"Connected to {srvComp.ServerName} [{targetGuid}].";
                else
                    ent.Comp.StatusMessage = $"R&D Server [{targetGuid}] is unreachable.";
                break;

            case ResearchConsoleAction.DisconnectServer:
                var onlineServers = DiscoverResearchServers(compUid).Where(s => s.Online).ToList();
                if (onlineServers.Count == 1)
                {
                    var onlySrv = onlineServers[0];
                    ent.Comp.ManuallyDisconnected = false;
                    ent.Comp.SelectedServerGuid = onlySrv.Guid;
                    ent.Comp.StatusMessage = $"Reconnected to {onlySrv.Server.ServerName} — only 1 R&D Server available on the network.";
                }
                else
                {
                    ent.Comp.ManuallyDisconnected = true;
                    _router.UnsubscribeFromService(compUid, ent.Owner, NetworkConnectionType.ResearchSubscription, "Disconnected from R&D Server.");
                    ent.Comp.StatusMessage = "Disconnected from R&D Server.";
                }
                break;

            case ResearchConsoleAction.UnlockTechnology:
                HandleUnlockTechnology(ent.Owner, compUid, ent.Comp, args.Actor, args.Argument);
                break;
        }

        _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void HandleUnlockTechnology(
        EntityUid progUid,
        EntityUid compUid,
        ResearchConsoleProgramComponent comp,
        EntityUid actor,
        string techId)
    {
        var trimmedId = (techId ?? string.Empty).Trim();
        if (!_proto.TryIndex<TechnologyPrototype>(trimmedId, out var techProto))
        {
            comp.StatusMessage = "Unknown technology prototype.";
            return;
        }

        if (_computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hostUid)
        {
            if (_accessQuery.TryComp(hostUid, out var access) && !_accessReader.IsAllowed(actor, hostUid, access))
            {
                comp.StatusMessage = Loc.GetString("research-console-no-access-popup");
                return;
            }
        }

        if (!TryResolveConnectedServer(compUid, comp, out var srvUid, out var srvComp, out var srvDb))
        {
            comp.StatusMessage = "No R&D Server connected.";
            return;
        }

        if (!_research.IsTechnologyAvailable(srvDb, techProto))
        {
            comp.StatusMessage = $"Technology '{Loc.GetString(techProto.Name)}' is not currently available.";
            return;
        }

        if (srvComp.Points < techProto.Cost)
        {
            comp.StatusMessage = $"Insufficient points: need {techProto.Cost}, server has {srvComp.Points}.";
            return;
        }

        _research.AddTechnology(srvUid, techProto, srvDb);
        _research.TrySetMainDiscipline(techProto, srvUid);
        _research.ModifyServerPoints(srvUid, -techProto.Cost, srvComp);
        _research.UpdateTechnologyCards(srvUid, srvDb);

        if (_computerQuery.TryComp(compUid, out cComp) &&
            cComp.HostMachine is { } radioHost &&
            HasComp<ActiveRadioComponent>(radioHost) &&
            !_emag.CheckFlag(radioHost, EmagType.Interaction))
        {
            var message = Loc.GetString(
                "research-console-unlock-technology-radio-broadcast",
                ("technology", Loc.GetString(techProto.Name)),
                ("amount", techProto.Cost),
                ("approver", _identity.GetIdentityShortInfo(actor, radioHost) ?? string.Empty));
            _radio.SendRadioMessage(radioHost, message, ScienceChannel, radioHost, escapeMarkup: false);
        }

        comp.StatusMessage = $"Unlocked '{Loc.GetString(techProto.Name)}' — generated /research/{techProto.ID}.ntrsf on {srvComp.ServerName}.";
    }

    private List<(EntityUid ServerUid, ResearchServerComponent Server, TechnologyDatabaseComponent Db, string Guid, bool Online)>
        DiscoverResearchServers(EntityUid compUid)
    {
        var results = new List<(EntityUid, ResearchServerComponent, TechnologyDatabaseComponent, string, bool)>();
        if (!_router.IsNetworkConnected(compUid))
            return results;

        foreach (var (srvUid, srvComp) in _router.GetReachableDevicesWithComp<ResearchServerComponent>(compUid))
        {
            if (!TryComp<TechnologyDatabaseComponent>(srvUid, out var srvDb))
                continue;

            var srvCompUid = _router.UnwrapComputerEntity(srvUid);
            var guid = _router.EnsureDeviceGuid(srvCompUid);
            var powered = this.IsPowered(srvUid, EntityManager);
            var netOk = !HasComp<EmbeddedComputerHostComponent>(srvUid) ||
                        (_router.IsRouterOperational(srvUid) && _router.IsNetworkConnected(srvUid));
            var online = powered && netOk;

            results.Add((srvUid, srvComp, srvDb, guid, online));
        }

        results.Sort((a, b) =>
        {
            var onlineCmp = b.Item5.CompareTo(a.Item5);
            return onlineCmp != 0
                ? onlineCmp
                : string.Compare(a.Item2.ServerName, b.Item2.ServerName, StringComparison.OrdinalIgnoreCase);
        });

        return results;
    }

    private bool TryResolveConnectedServer(
        EntityUid compUid,
        ResearchConsoleProgramComponent comp,
        out EntityUid srvUid,
        [NotNullWhen(true)] out ResearchServerComponent? srvComp,
        [NotNullWhen(true)] out TechnologyDatabaseComponent? srvDb)
    {
        srvUid = EntityUid.Invalid;
        srvComp = null;
        srvDb = null;

        if (comp.ManuallyDisconnected)
            return false;

        var servers = DiscoverResearchServers(compUid);
        if (servers.Count == 0)
            return false;

        if (!string.IsNullOrWhiteSpace(comp.SelectedServerGuid))
        {
            foreach (var entry in servers)
            {
                if (entry.Online && string.Equals(entry.Guid, comp.SelectedServerGuid, StringComparison.OrdinalIgnoreCase))
                {
                    srvUid = entry.ServerUid;
                    srvComp = entry.Server;
                    srvDb = entry.Db;
                    return true;
                }
            }
            return false;
        }

        foreach (var entry in servers)
        {
            if (entry.Online)
            {
                comp.SelectedServerGuid = entry.Guid;
                srvUid = entry.ServerUid;
                srvComp = entry.Server;
                srvDb = entry.Db;
                return true;
            }
        }

        return false;
    }

    public void UpdateUi(EntityUid progUid, EntityUid compUid, ResearchConsoleProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (_computer.IsHostLocked(compUid))
        {
            _router.UnsubscribeFromService(compUid, progUid, NetworkConnectionType.ResearchSubscription, "Terminal locked.");
            _ui.SetUiState(progUid, ProgramUiKey.Key, new ResearchConsoleUiState(
                isLocked: true,
                isNetworkConnected: false,
                string.Empty,
                string.Empty,
                new List<ResearchServerSummaryDto>(),
                0,
                null,
                new List<string>(),
                new List<string>(),
                new List<string>(),
                "LOCKED — Swipe authorized ID card to unlock."));
            return;
        }

        var isNetConnected = _router.IsNetworkConnected(compUid);
        var discovered = DiscoverResearchServers(compUid);
        var serverSummaries = discovered
            .Select(s => new ResearchServerSummaryDto(
                s.Guid,
                s.Server.ServerName,
                s.Server.Points,
                s.Db.UnlockedTechnologies.Count,
                s.Online))
            .ToList();

        var connected = TryResolveConnectedServer(compUid, comp, out var srvUid, out var srvComp, out var srvDb);
        if (!comp.ManuallyDisconnected)
        {
            _router.SubscribeToService(
                compUid,
                progUid,
                NetworkConnectionType.ResearchSubscription,
                "Research Console Subscription",
                preferredServerUid: connected ? srvUid : null);
        }

        var supportedDisciplines = connected
            ? srvDb!.SupportedDisciplines.Select(d => d.Id).ToList()
            : new List<string>();
        var currentCards = connected
            ? new List<string>(srvDb!.CurrentTechnologyCards)
            : new List<string>();
        var unlockedTechs = connected
            ? srvDb!.UnlockedTechnologies.Select(t => t.Id).ToList()
            : new List<string>();

        var status = comp.StatusMessage;
        if (!isNetConnected)
            status = "Network offline — install or enable a network card and connect to a station router.";
        else if (!connected && serverSummaries.Count == 0)
            status = "No R&D Server found on the network.";

        var state = new ResearchConsoleUiState(
            isLocked: false,
            isNetworkConnected: isNetConnected,
            connectedServerGuid: connected ? comp.SelectedServerGuid : string.Empty,
            connectedServerName: connected ? srvComp!.ServerName : string.Empty,
            availableServers: serverSummaries,
            points: connected ? srvComp!.Points : 0,
            mainDiscipline: connected ? srvDb!.MainDiscipline?.Id : null,
            supportedDisciplines: supportedDisciplines,
            currentTechnologyCards: currentCards,
            unlockedTechnologies: unlockedTechs,
            statusMessage: status);

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
