using System.Diagnostics.CodeAnalysis;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Power.EntitySystems;
using Content.Server.Research.Systems;
using Content.Server.Xenoarchaeology.Artifact;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.Popups;
using Content.Shared.Power;
using Content.Shared.Research.Components;
using Content.Shared.Xenoarchaeology.Artifact.Components;
using Content.Shared.Xenoarchaeology.Equipment;
using Content.Shared.Xenoarchaeology.Equipment.Components;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for /bin/analysis_console.nte (Xenoarchaeology Analysis Console).
/// Connects to a DeviceLink-linked Artifact Analyzer pad and extracts research points
/// directly to the console's selected R&amp;D Server on the station network.
/// </summary>
public sealed partial class AnalysisConsoleProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private ResearchSystem _research = default!;
    [Dependency] private XenoArtifactSystem _xenoArtifact = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private PowerReceiverSystem _power = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<AnalysisConsoleComponent> _consoleQuery = default!;
    [Dependency] private EntityQuery<ArtifactAnalyzerComponent> _analyzerQuery = default!;
    [Dependency] private EntityQuery<DeviceLinkSourceComponent> _sourceQuery = default!;
    [Dependency] private EntityQuery<DeviceLinkSinkComponent> _sinkQuery = default!;
    [Dependency] private EntityQuery<XenoArtifactComponent> _artifactQuery = default!;

    private static readonly ProtoId<SourcePortPrototype> AnalyzerSenderPort = "ArtifactAnalyzerSender";

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<AnalysisConsoleProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnBuiClosed);
            subs.Event<AnalysisConsoleActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<AnalysisConsoleProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<AnalysisConsoleProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnHardwareChanged(Entity<AnalysisConsoleProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnTerminated(Entity<AnalysisConsoleProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.ResearchSubscription, "Analysis console terminated.");
    }

    [SubscribeLocalEvent]
    private void OnServiceSubscriptionChanged(Entity<AnalysisConsoleProgramComponent> ent, ref NetworkServiceSubscriptionChangedEvent args)
    {
        if (args.ServiceType != NetworkConnectionType.ResearchSubscription)
            return;

        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCardReaderChanged(Entity<AnalysisConsoleProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<AnalysisConsoleProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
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
                if (TryComp<AnalysisConsoleProgramComponent>(progUid, out var comp))
                    UpdateUi(progUid, compUid, comp);
            });
    }

    [SubscribeLocalEvent]
    private void OnAnalyzerStateChanged(ref ArtifactAnalyzerStateChangedEvent ev)
    {
        RefreshLinkedConsolesForAnalyzer(ev.Entity);
    }

    [SubscribeLocalEvent]
    private void OnAnalyzerPowerChanged(Entity<ArtifactAnalyzerComponent> ent, ref PowerChangedEvent args)
    {
        RefreshLinkedConsolesForAnalyzer(ent.Owner);
    }

    private void OnBuiOpened(Entity<AnalysisConsoleProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        ent.Comp.ManuallyDisconnected = false;
        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnBuiClosed(Entity<AnalysisConsoleProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key) &&
            _programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid)
        {
            _router.UnsubscribeFromService(compUid, ent.Owner, NetworkConnectionType.ResearchSubscription, "Analysis console closed.");
        }
    }

    private void OnUiAction(Entity<AnalysisConsoleProgramComponent> ent, ref AnalysisConsoleActionMessage args)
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

        var sendToast = true;
        switch (args.Action)
        {
            case AnalysisConsoleAction.Refresh:
                ent.Comp.StatusMessage = "Synchronized analyzer and R&D network.";
                sendToast = false;
                break;

            case AnalysisConsoleAction.SelectServer:
                var targetGuid = (args.Argument ?? string.Empty).Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(targetGuid))
                    break;

                ent.Comp.ManuallyDisconnected = false;
                ent.Comp.SelectedServerGuid = targetGuid;
                if (TryResolveConnectedServer(compUid, ent.Comp, out _, out var srvComp))
                    ent.Comp.StatusMessage = $"Target R&D Server: {srvComp.ServerName} [{targetGuid}].";
                else
                    ent.Comp.StatusMessage = $"R&D Server [{targetGuid}] is unreachable.";
                break;

            case AnalysisConsoleAction.DisconnectServer:
                var onlineServers = DiscoverResearchServers(compUid).FindAll(s => s.Online);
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

            case AnalysisConsoleAction.ExtractPoints:
                HandleExtractPoints(compUid, ent.Comp, args.Actor);
                break;
        }

        if (sendToast)
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);

        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void HandleExtractPoints(EntityUid compUid, AnalysisConsoleProgramComponent comp, EntityUid actor)
    {
        if (!TryResolveAnalyzer(compUid, out var analyzer, out var isPowered) || !isPowered)
        {
            comp.StatusMessage = "No powered artifact analyzer connected.";
            return;
        }

        if (analyzer.Value.Comp.CurrentArtifact is not { } artUid || !_artifactQuery.TryComp(artUid, out var artComp))
        {
            comp.StatusMessage = "No artifact present on analyzer pad.";
            return;
        }

        if (!TryResolveConnectedServer(compUid, comp, out var srvUid, out var srvComp))
        {
            comp.StatusMessage = "No R&D Server selected or reachable on the network.";
            return;
        }

        var sumResearch = 0;
        var entries = new List<AnalysisExtractionEntryDto>();
        foreach (var node in _xenoArtifact.GetAllNodes((artUid, artComp)))
        {
            var research = _xenoArtifact.GetResearchValue(node);
            if (research > 0)
            {
                var nodeId = _xenoArtifact.GetNodeId(node);
                entries.Add(new AnalysisExtractionEntryDto(nodeId.ToString(), research));
            }

            _xenoArtifact.SetConsumedResearchValue(node, node.Comp.ConsumedResearchValue + research);
            sumResearch += research;
        }

        comp.ExtractionSequence++;
        comp.LastExtractionSum = Math.Max(0, sumResearch);
        comp.LastExtractionEntries = entries;

        if (sumResearch <= 0)
        {
            comp.StatusMessage = "No unlocked nodes have any points left to extract.";
            return;
        }

        _research.ModifyServerPoints(srvUid, sumResearch, srvComp);
        _audio.PlayPvs(comp.ExtractSound, artUid);
        _popup.PopupEntity(Loc.GetString("analyzer-artifact-extract-popup"), artUid, PopupType.Large);
        comp.StatusMessage = $"Extracted {sumResearch} research points to {srvComp.ServerName}.";
    }

    private bool TryResolveAnalyzer(
        EntityUid compUid,
        [NotNullWhen(true)] out Entity<ArtifactAnalyzerComponent>? analyzer,
        out bool isPowered)
    {
        analyzer = null;
        isPowered = false;

        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine is { } hostUid &&
            TryResolveAnalyzerFromSource(hostUid, out analyzer, out isPowered))
        {
            return true;
        }

        return TryResolveAnalyzerFromSource(compUid, out analyzer, out isPowered);
    }

    private bool TryResolveAnalyzerFromSource(
        EntityUid sourceUid,
        [NotNullWhen(true)] out Entity<ArtifactAnalyzerComponent>? analyzer,
        out bool isPowered)
    {
        analyzer = null;
        isPowered = false;

        if (_consoleQuery.TryComp(sourceUid, out var consoleComp) &&
            consoleComp.AnalyzerEntity is { } directAnalyzer &&
            _analyzerQuery.TryComp(directAnalyzer, out var directAnalyzerComp))
        {
            analyzer = (directAnalyzer, directAnalyzerComp);
            isPowered = _power.IsPowered(directAnalyzer);
            return true;
        }

        if (_sourceQuery.TryComp(sourceUid, out var srcComp))
        {
            foreach (var sink in _deviceLink.GetLinkedSinks((sourceUid, srcComp), AnalyzerSenderPort))
            {
                if (_analyzerQuery.TryComp(sink, out var sinkAnalyzerComp))
                {
                    analyzer = (sink, sinkAnalyzerComp);
                    isPowered = _power.IsPowered(sink);
                    return true;
                }
            }
        }

        return false;
    }

    private List<(EntityUid ServerUid, ResearchServerComponent Server, string Guid, bool Online)>
        DiscoverResearchServers(EntityUid compUid)
    {
        var results = new List<(EntityUid, ResearchServerComponent, string, bool)>();
        if (!_router.IsNetworkConnected(compUid))
            return results;

        foreach (var (srvUid, srvComp) in _router.GetReachableDevicesWithComp<ResearchServerComponent>(compUid))
        {

            var srvCompUid = _router.UnwrapComputerEntity(srvUid);
            var guid = _router.EnsureDeviceGuid(srvCompUid);
            var powered = this.IsPowered(srvUid, EntityManager);
            var netOk = !HasComp<EmbeddedComputerHostComponent>(srvUid) ||
                        (_router.IsRouterOperational(srvUid) && _router.IsNetworkConnected(srvUid));
            var online = powered && netOk;

            results.Add((srvUid, srvComp, guid, online));
        }

        results.Sort((a, b) =>
        {
            var onlineCmp = b.Item4.CompareTo(a.Item4);
            return onlineCmp != 0
                ? onlineCmp
                : string.Compare(a.Item2.ServerName, b.Item2.ServerName, StringComparison.OrdinalIgnoreCase);
        });

        return results;
    }

    private bool TryResolveConnectedServer(
        EntityUid compUid,
        AnalysisConsoleProgramComponent comp,
        out EntityUid srvUid,
        [NotNullWhen(true)] out ResearchServerComponent? srvComp)
    {
        srvUid = EntityUid.Invalid;
        srvComp = null;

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
                return true;
            }
        }

        return false;
    }

    private void RefreshLinkedConsolesForAnalyzer(EntityUid analyzerUid)
    {
        if (!_sinkQuery.TryComp(analyzerUid, out var sink) || sink.LinkedSources.Count == 0)
            return;

        foreach (var linkedSource in sink.LinkedSources)
        {
            _computer.ForEachRunningProgramOnHost<AnalysisConsoleProgramComponent>(
                linkedSource,
                (progUid, compUid, comp) => UpdateUi(progUid, compUid, comp));
        }
    }

    public void UpdateUi(EntityUid progUid, EntityUid compUid, AnalysisConsoleProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (_computer.IsHostLocked(compUid))
        {
            _router.UnsubscribeFromService(compUid, progUid, NetworkConnectionType.ResearchSubscription, "Terminal locked.");
            _ui.SetUiState(progUid, ProgramUiKey.Key, new AnalysisConsoleUiState(
                isLocked: true,
                isNetworkConnected: false,
                string.Empty,
                string.Empty,
                0,
                new List<AnalysisServerSummaryDto>(),
                hasAnalyzer: false,
                isAnalyzerPowered: false,
                artifactNetEntity: null,
                statusMessage: "TERMINAL LOCKED — Swipe authorized ID card to unlock.",
                extractionSequence: comp.ExtractionSequence,
                lastExtractionSum: comp.LastExtractionSum,
                lastExtractionEntries: new List<AnalysisExtractionEntryDto>()));
            return;
        }

        var isNetConnected = _router.IsNetworkConnected(compUid);
        var discovered = DiscoverResearchServers(compUid);
        var serverSummaries = new List<AnalysisServerSummaryDto>(discovered.Count);
        foreach (var s in discovered)
        {
            serverSummaries.Add(new AnalysisServerSummaryDto(s.Guid, s.Server.ServerName, s.Server.Points, s.Online));
        }

        var connected = TryResolveConnectedServer(compUid, comp, out var srvUid, out var srvComp);
        if (!comp.ManuallyDisconnected)
        {
            _router.SubscribeToService(
                compUid,
                progUid,
                NetworkConnectionType.ResearchSubscription,
                "Analysis Console Subscription",
                preferredServerUid: connected ? srvUid : null);
        }
        var hasAnalyzer = TryResolveAnalyzer(compUid, out var analyzer, out var isAnalyzerPowered);

        NetEntity? artifactNet = null;
        if (hasAnalyzer &&
            isAnalyzerPowered &&
            analyzer!.Value.Comp.CurrentArtifact is { } artUid &&
            _artifactQuery.HasComp(artUid))
        {
            artifactNet = GetNetEntity(artUid);
        }

        var status = comp.StatusMessage;
        if (!isNetConnected)
            status = "Network offline — install or enable a network card to reach an R&D Server.";
        else if (!connected && serverSummaries.Count == 0)
            status = "No R&D Server found on the network.";

        var state = new AnalysisConsoleUiState(
            isLocked: false,
            isNetworkConnected: isNetConnected,
            connectedServerGuid: connected ? comp.SelectedServerGuid : string.Empty,
            connectedServerName: connected ? srvComp!.ServerName : string.Empty,
            serverPoints: connected ? srvComp!.Points : 0,
            availableServers: serverSummaries,
            hasAnalyzer: hasAnalyzer,
            isAnalyzerPowered: isAnalyzerPowered,
            artifactNetEntity: artifactNet,
            statusMessage: status,
            extractionSequence: comp.ExtractionSequence,
            lastExtractionSum: comp.LastExtractionSum,
            lastExtractionEntries: new List<AnalysisExtractionEntryDto>(comp.LastExtractionEntries));

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
