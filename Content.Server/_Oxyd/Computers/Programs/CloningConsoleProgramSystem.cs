using Content.Server._Oxyd.Computers.Network;
using Content.Server.Cloning;
using Content.Server.Cloning.Components;
using Content.Server.Medical.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Cloning;
using Content.Shared.Cloning.CloningConsole;
using Content.Shared.IdentityManagement;
using Content.Shared.Mind;
using Content.Shared.Mobs.Components;
using Robust.Server.Player;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for /bin/cloning_console.nte (Cloning Console).
/// Interfaces with the host machine's <see cref="CloningConsoleComponent"/> and networked cloning pods.
/// </summary>
public sealed partial class CloningConsoleProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private CloningConsoleSystem _cloningConsole = default!;
    [Dependency] private CloningPodSystem _cloningPod = default!;
    [Dependency] private PowerReceiverSystem _power = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private SharedMindSystem _mindSystem = default!;
    [Dependency] private IPlayerManager _playerManager = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<CloningConsoleComponent> _cloningQuery = default!;
    [Dependency] private EntityQuery<CloningPodComponent> _podQuery = default!;
    [Dependency] private EntityQuery<MedicalScannerComponent> _scannerQuery = default!;
    [Dependency] private EntityQuery<ActiveCloningPodComponent> _activePodQuery = default!;
    [Dependency] private EntityQuery<MobStateComponent> _mobStateQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<CloningConsoleProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<CloningConsoleProgramActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<CloningConsoleProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<CloningConsoleProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCloningConsoleUpdated(CloningConsoleUpdatedEvent ev)
    {
        var query = EntityQueryEnumerator<CloningConsoleProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
                continue;

            if (prog.Computer is not { } compUid || !_computerQuery.TryComp(compUid, out var cComp))
                continue;

            if (cComp.HostMachine == ev.ConsoleUid)
                UpdateUi(progUid, compUid, comp);
        }
    }

    private void OnBuiOpened(Entity<CloningConsoleProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnUiAction(Entity<CloningConsoleProgramComponent> ent, ref CloningConsoleProgramActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { Valid: true } hostUid ||
            !_cloningQuery.TryComp(hostUid, out var console))
        {
            ent.Comp.StatusMessage = "No Cloning Console hardware host detected.";
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (args.Action == CloningConsoleProgramAction.SelectPod)
        {
            ent.Comp.TargetPodGuid = string.IsNullOrWhiteSpace(args.TargetPodGuid) ? null : args.TargetPodGuid.Trim();
            ent.Comp.StatusMessage = string.Empty;
            Dirty(ent);
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (args.Action == CloningConsoleProgramAction.Refresh)
        {
            _cloningConsole.RecheckConnections(hostUid, console.CloningPod, console.GeneticScanner, console);
            ent.Comp.StatusMessage = string.Empty;
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (args.Action == CloningConsoleProgramAction.Clone)
        {
            if (!_power.IsPowered(hostUid))
            {
                ent.Comp.StatusMessage = "Cloning console is unpowered.";
                UpdateUi(ent.Owner, compUid, ent.Comp);
                return;
            }

            if (console.GeneticScanner != null &&
                TryResolveTargetPod(compUid, console, ent.Comp, out var podUid, out var podComp, out var isNetworked))
            {
                if (!isNetworked)
                {
                    _cloningConsole.TryClone(hostUid, podUid, console.GeneticScanner.Value, podComp, consoleComponent: console);
                }
                else if (console.GeneticScannerInRange &&
                         _scannerQuery.TryComp(console.GeneticScanner.Value, out var scannerComp) &&
                         Transform(podUid).Anchored &&
                         Transform(console.GeneticScanner.Value).Anchored &&
                         _power.IsPowered(podUid) &&
                         scannerComp.BodyContainer.ContainedEntity is { } body &&
                         _mindSystem.TryGetMind(body, out var mindId, out var mind) &&
                         mind.UserId != null &&
                         _playerManager.ValidSessionId(mind.UserId.Value))
                {
                    _cloningPod.TryCloning(podUid, body, (mindId, mind), podComp, scannerComp.CloningFailChanceMultiplier);
                }
                _cloningConsole.UpdateUserInterface(hostUid, console);
            }

            ent.Comp.StatusMessage = string.Empty;
            UpdateUi(ent.Owner, compUid, ent.Comp);
        }
    }

    private List<(EntityUid Uid, CloningPodComponent Comp, bool IsNetworked)> CollectCandidatePods(
        EntityUid compUid,
        CloningConsoleComponent console)
    {
        var candidates = new List<(EntityUid Uid, CloningPodComponent Comp, bool IsNetworked)>();
        var seen = new HashSet<EntityUid>();

        foreach (var dev in _router.GetReachableDevicesWithComp<CloningPodComponent>(compUid))
        {
            if (seen.Add(dev.Owner))
                candidates.Add((dev.Owner, dev.Comp, true));
        }

        if (console.CloningPod is { } linkedPod &&
            !seen.Contains(linkedPod) &&
            _podQuery.TryComp(linkedPod, out var linkedComp))
        {
            candidates.Add((linkedPod, linkedComp, false));
        }

        var originCoords = Transform(compUid).Coordinates;
        candidates.Sort((a, b) =>
        {
            var da = originCoords.TryDistance(EntityManager, Transform(a.Uid).Coordinates, out var distA) ? distA : float.MaxValue;
            var db = originCoords.TryDistance(EntityManager, Transform(b.Uid).Coordinates, out var distB) ? distB : float.MaxValue;
            return da.CompareTo(db);
        });

        return candidates;
    }

    private bool TryResolveTargetPod(
        EntityUid compUid,
        CloningConsoleComponent console,
        CloningConsoleProgramComponent comp,
        out EntityUid podUid,
        out CloningPodComponent podComp,
        out bool isNetworked)
    {
        podUid = EntityUid.Invalid;
        podComp = null!;
        isNetworked = false;

        var candidates = CollectCandidatePods(compUid, console);
        if (!string.IsNullOrWhiteSpace(comp.TargetPodGuid))
        {
            foreach (var c in candidates)
            {
                if (string.Equals(_router.EnsureDeviceGuid(c.Uid), comp.TargetPodGuid, StringComparison.OrdinalIgnoreCase))
                {
                    podUid = c.Uid;
                    podComp = c.Comp;
                    isNetworked = c.IsNetworked && c.Uid != console.CloningPod;
                    return true;
                }
            }
        }

        // Automatically select the closest pod based on distance.
        if (candidates.Count > 0)
        {
            var closest = candidates[0];
            podUid = closest.Uid;
            podComp = closest.Comp;
            isNetworked = closest.IsNetworked && closest.Uid != console.CloningPod;
            return true;
        }

        return false;
    }

    private void UpdateUi(EntityUid progUid, EntityUid compUid, CloningConsoleProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { Valid: true } hostUid ||
            !_cloningQuery.TryComp(hostUid, out var console))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new CloningConsoleProgramUiState(
                hasHostConsole: false,
                powered: false,
                scannerBodyInfo: null,
                clonerBodyInfo: null,
                mindPresent: false,
                cloningStatus: ClonerStatus.NoClonerDetected,
                scannerConnected: false,
                scannerInRange: false,
                clonerConnected: false,
                clonerInRange: false,
                statusMessage: string.IsNullOrEmpty(comp.StatusMessage)
                    ? "No Cloning Console hardware host connected."
                    : comp.StatusMessage));
            return;
        }

        var powered = _power.IsPowered(hostUid);
        var baseState = _cloningConsole.GetUserInterfaceState(console);
        var candidates = CollectCandidatePods(compUid, console);
        var availablePods = new List<CloningPodTargetDto>(candidates.Count);
        foreach (var c in candidates)
        {
            var guid = _router.EnsureDeviceGuid(c.Uid);
            var occupant = c.Comp.BodyContainer.ContainedEntity;
            var occupied = _activePodQuery.HasComp(c.Uid) || occupant != null;
            var occName = occupant != null ? Identity.Name(occupant.Value, EntityManager) : string.Empty;
            availablePods.Add(new CloningPodTargetDto(
                guid,
                Name(c.Uid),
                _power.IsPowered(c.Uid),
                occupied,
                occName));
        }

        var targetPodGuid = string.Empty;
        var targetPodName = string.Empty;
        var clonerBodyInfo = baseState.ClonerBodyInfo;
        var mindPresent = baseState.MindPresent;
        var clonerConnected = baseState.ClonerConnected;
        var clonerInRange = baseState.ClonerInRange;
        var cloningStatus = baseState.CloningStatus;

        if (TryResolveTargetPod(compUid, console, comp, out var podUid, out var podComp, out var isNetworked))
        {
            targetPodGuid = _router.EnsureDeviceGuid(podUid);
            targetPodName = Name(podUid);

            if (isNetworked || podUid != console.CloningPod)
            {
                if (Transform(podUid).Anchored)
                {
                    clonerConnected = true;
                    clonerInRange = true;
                    var cloneBody = podComp.BodyContainer.ContainedEntity;
                    mindPresent = podComp.Status == CloningPodStatus.Cloning;
                    if (_activePodQuery.HasComp(podUid))
                    {
                        clonerBodyInfo = cloneBody != null
                            ? Identity.Name(cloneBody.Value, EntityManager)
                            : Loc.GetString("generic-unknown");
                        cloningStatus = ClonerStatus.ClonerOccupied;
                    }
                    else
                    {
                        clonerBodyInfo = Loc.GetString("generic-unknown");
                        // Re-evaluate scanner status if baseState had NoClonerDetected
                        if (cloningStatus == ClonerStatus.NoClonerDetected)
                            cloningStatus = EvaluateScannerStatus(console);
                    }
                }
                else
                {
                    clonerConnected = false;
                    clonerInRange = false;
                    cloningStatus = ClonerStatus.NoClonerDetected;
                }
            }
        }

        var state = new CloningConsoleProgramUiState(
            hasHostConsole: true,
            powered: powered,
            scannerBodyInfo: baseState.ScannerBodyInfo,
            clonerBodyInfo: clonerBodyInfo,
            mindPresent: mindPresent,
            cloningStatus: cloningStatus,
            scannerConnected: baseState.ScannerConnected,
            scannerInRange: baseState.ScannerInRange,
            clonerConnected: clonerConnected,
            clonerInRange: clonerInRange,
            statusMessage: comp.StatusMessage,
            targetPodGuid: targetPodGuid,
            targetPodName: targetPodName,
            availablePods: availablePods);

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private ClonerStatus EvaluateScannerStatus(CloningConsoleComponent console)
    {
        if (console.GeneticScanner == null || !_scannerQuery.TryComp(console.GeneticScanner.Value, out var scanner))
            return ClonerStatus.ScannerEmpty;

        var scanBody = scanner.BodyContainer.ContainedEntity;
        if (scanBody == null || !_mobStateQuery.HasComp(scanBody.Value))
            return ClonerStatus.ScannerEmpty;

        if (!_mindSystem.TryGetMind(scanBody.Value, out _, out var mind) ||
            mind.UserId == null ||
            !_playerManager.TryGetSessionById(mind.UserId.Value, out _))
        {
            return ClonerStatus.NoMindDetected;
        }

        return ClonerStatus.Ready;
    }
}
