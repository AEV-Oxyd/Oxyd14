using Content.Server.DoAfter;
using Content.Shared.Administration.Logs;
using Content.Shared.Database;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Damage.Systems;
using Content.Shared.DoAfter;
using Content.Shared.Examine;
using System.Linq;
using Content.Server.Body.Components;
using Content.Shared._Oxyd.Medical;
using Content.Shared.Atmos;
using Content.Shared.Temperature.Components;
using Robust.Shared.Prototypes;
using Content.Shared.Body;
using Content.Shared.Body.Components;
using Content.Shared.Body.Systems;
using Content.Shared.Buckle.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Events;
using Content.Shared.Damage;
using Content.Shared.DragDrop;
using Content.Shared.Interaction;
using Content.Shared.Mobs.Systems;
using Content.Shared.Popups;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Verbs;
using Robust.Server.Containers;
using Robust.Server.GameObjects;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Medical;

/// <summary>
/// Ports the Eris handheld health scanner readout (tools/medical scanners): an organ table with
/// wounds, plus vitals, pain, NSA load and blood volume. The window is hosted on the patient.
/// </summary>
public sealed partial class OxydMedicalScannerSystem : EntitySystem
{
    [Dependency] private DamageableSystem _damage = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private OxydWoundSystem _wounds = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private MobStateSystem _mobs = default!;
    [Dependency] private BloodstreamSystem _bloodstream = default!;

    [SubscribeLocalEvent]
    private void OnScannerInteract(Entity<OxydScannerItemComponent> ent, ref AfterInteractEvent args)
    {
        if (args.Handled || args.Target is not { } target)
            return;

        // Eris bodyscanner: using the scanner on an occupied pod scans the patient inside.
        if (HasComp<OxydScannerPodComponent>(target))
        {
            if (OxydScannerPodSystem.FindOccupant(EntityManager, target) is not { } occupant)
                return;
            target = occupant;
        }

        if (!HasComp<BodyComponent>(target))
            return;

        args.Handled = true;
        OpenScanUi(args.User, target);
    }

    /// <summary>The BUI lives on the patient; each scan diagnoses every organ, unlocking
    /// wound details in the surgery UI (Eris diagnosed flag).</summary>
    public void OpenScanUi(EntityUid user, EntityUid patient)
    {
        _wounds.DiagnoseAll(patient);
        EnsureComp<UserInterfaceComponent>(patient);
        if (!_ui.HasUi(patient, OxydScannerUiKey.Key))
        {
            _ui.SetUi(patient, OxydScannerUiKey.Key,
                new InterfaceData("OxydScannerBoundUserInterface", 0f, false));
        }
        _ui.SetUiState(patient, OxydScannerUiKey.Key, BuildState(patient));
        _ui.OpenUi(patient, OxydScannerUiKey.Key, user);
    }

    private OxydScannerState BuildState(EntityUid patient)
    {
        var state = new OxydScannerState
        {
            HasScan = true,
            PatientName = Name(patient),
            Alive = _mobs.IsAlive(patient),
            Critical = _mobs.IsCritical(patient),
            Temperature = TryComp<TemperatureComponent>(patient, out var temp)
                ? temp.Temperature
                : Atmospherics.T20C,
        };

        if (TryComp<DamageableComponent>(patient, out var dmg))
        {
            var spec = _damage.GetPositiveDamage((patient, dmg));
            state.Health = spec.GetTotal().Float();
            state.BruteLoss = OxydDamageTypes.Sum(spec, OxydDamageTypes.Brute);
            state.BurnLoss = OxydDamageTypes.Sum(spec, OxydDamageTypes.Burn);
            state.ToxinLoss = OxydDamageTypes.Sum(spec, OxydDamageTypes.Toxin);
            state.OxyLoss = OxydDamageTypes.Sum(spec, OxydDamageTypes.Airloss);
        }

        if (TryComp<PainComponent>(patient, out var pain))
            state.Pain = pain.CurrentPain;

        if (TryComp<OxydNsaComponent>(patient, out var nsa))
            state.Nsa = nsa.Current;

        state.Pulse = _wounds.ClassifyPulse(patient, state.Critical, !state.Alive);

        if (_solutions.TryGetSolution(patient, BloodstreamComponent.DefaultBloodSolutionName, out _, out var blood))
        {
            state.BloodLevel = blood.Volume.Float();
            // GetBloodLevel is 0..MaxVolumeModifier vs the real bloodstream max; the
            // solution's own MaxVolume is just container capacity (reads ~50% full).
            state.BloodMax = blood.Volume.Float() / MathF.Max(_bloodstream.GetBloodLevel(patient), 0.0001f);
        }

        foreach (var (orgUid, organ, surg) in _wounds.GetOrgans(patient))
        {
            var status = new List<string>();
            if (surg.Fractured)
                status.Add(Loc.GetString("oxyd-medical-scan-fractured"));
            if (surg is { Incision: not OxydIncisionStage.None, Clamped: false })
                status.Add(Loc.GetString("oxyd-medical-scan-bleeding"));
            if (surg.Incision != OxydIncisionStage.None)
                status.Add(Loc.GetString("oxyd-medical-scan-incision"));
            if (surg.Robotic)
                status.Add(Loc.GetString("oxyd-medical-scan-robotic"));
            if (surg.EmbeddedItems.Count > 0)
                status.Add(Loc.GetString("oxyd-medical-scan-embedded", ("count", surg.EmbeddedItems.Count)));

            state.Organs.Add(new OxydScannerOrgan
            {
                Name = Name(orgUid),
                Status = status.Count == 0
                    ? Loc.GetString("oxyd-medical-scan-normal")
                    : string.Join(", ", status),
                Damage = surg.OrganDamage,
                Fractured = surg.Fractured,
                Bleeding = surg is { Incision: not OxydIncisionStage.None, Clamped: false },
            });
        }

        return state;
    }
}

/// <summary>
/// Ports the Eris IV drip (machinery/iv_drip.dm): attach to a patient to transfer blood,
/// detach to stop. Ticks transfer a few units between the attached beaker and the bloodstream.
/// Attach/detach by dragging either the drip onto the patient or the patient onto the drip.
/// </summary>
public sealed partial class OxydIvDripSystem : EntitySystem
{
    [Dependency] private ContainerSystem _container = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private DoAfterSystem _doAfter = default!;
    [Dependency] private ISharedAdminLogManager _adminLogger = default!;
    [Dependency] private IGameTiming _timing = default!;

    /// <summary>Max distance the drip can be from the patient before the line detaches.</summary>
    private const float IvRange = 1.5f;

    /// <summary>Eris examine: reports the loaded tank and attached vessel + the mode.</summary>
    [SubscribeLocalEvent]
    private void OnExamine(EntityUid uid, OxydIvDripComponent comp, ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return;
        if (BeakerSlot(uid).ContainedEntity is { } beaker)
            args.PushMarkup(Loc.GetString("oxyd-medical-iv-examine-tank", ("tank", Name(beaker))));
        else
            args.PushMarkup(Loc.GetString("oxyd-medical-iv-examine-no-tank"));
        if (TryComp<OxydActiveIvDripComponent>(uid, out var active) &&
            !TerminatingOrDeleted(GetEntity(active.AttachedTo)))
            args.PushMarkup(Loc.GetString("oxyd-medical-iv-examine-vessel", ("vessel", Name(GetEntity(active.AttachedTo)))));
        else
            args.PushMarkup(Loc.GetString("oxyd-medical-iv-examine-no-vessel"));
        args.PushMarkup(Loc.GetString(comp.DrainMode
            ? "oxyd-medical-iv-examine-mode-draw"
            : "oxyd-medical-iv-examine-mode-inject", ("amount", comp.TransferPerTick)));
    }

    [SubscribeLocalEvent]
    private void OnInit(EntityUid uid, OxydIvDripComponent comp, ComponentInit args)
    {
        _container.EnsureContainer<ContainerSlot>(uid, OxydIvDripComponent.BeakerContainerId);
    }

    private ContainerSlot BeakerSlot(EntityUid uid) =>
        _container.EnsureContainer<ContainerSlot>(uid, OxydIvDripComponent.BeakerContainerId);

    [SubscribeLocalEvent]
    private void OnCanDropOntoPatient(EntityUid uid, BodyComponent comp, ref CanDropTargetEvent args)
    {
        if (args.Handled || !HasComp<OxydIvDripComponent>(args.Dragged))
            return;
        args.CanDrop = true;
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnDragOntoPatient(EntityUid uid, BodyComponent comp, DragDropTargetEvent args)
    {
        if (args.Handled || !TryComp<OxydIvDripComponent>(args.Dragged, out var drip))
            return;

        args.Handled = true;
        ToggleAttach(args.Dragged, drip, uid, args.User);
    }

    [SubscribeLocalEvent]
    private void OnAttachDoAfter(Entity<OxydIvDripComponent> ent, ref OxydIvAttachDoAfterEvent args)
    {
        if (args.Handled)
            return;
        args.Handled = true;
        if (args.Cancelled)
            return;

        var (uid, comp) = ent;
        if (args.Target is not { } patient || TerminatingOrDeleted(patient))
            return;
        if (HasComp<OxydActiveIvDripComponent>(uid) || !_transform.InRange(uid, patient, IvRange))
            return;

        var active = EnsureComp<OxydActiveIvDripComponent>(uid);
        active.AttachedTo = GetNetEntity(patient);
        active.AttachedBy = GetNetEntity(args.User);
        Dirty(uid, active);
        _popup.PopupEntity(Loc.GetString("oxyd-medical-iv-attached", ("patient", Name(patient))),
            uid, args.User);
        _adminLogger.Add(LogType.ForceFeed, LogImpact.Medium,
            $"{ToPrettyString(args.User):user} attached {ToPrettyString(uid):using} to {ToPrettyString(patient):target}");
    }

    [SubscribeLocalEvent]
    private void OnCanDropPatientOnDrip(EntityUid uid, OxydIvDripComponent comp, ref CanDropTargetEvent args)
    {
        if (args.Handled || !HasComp<BodyComponent>(args.Dragged))
            return;
        args.CanDrop = true;
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnDropPatientOnDrip(EntityUid uid, OxydIvDripComponent comp, DragDropTargetEvent args)
    {
        if (args.Handled || !HasComp<BodyComponent>(args.Dragged))
            return;

        args.Handled = true;
        ToggleAttach(uid, comp, args.Dragged, args.User);
    }

    private void ToggleAttach(EntityUid dripUid, OxydIvDripComponent drip, EntityUid patient, EntityUid user)
    {
        if (TryComp<OxydActiveIvDripComponent>(dripUid, out var active) &&
            GetEntity(active.AttachedTo) == patient)
        {
            Detach(dripUid, drip, user);
            return;
        }

        if (HasComp<OxydActiveIvDripComponent>(dripUid) || !_transform.InRange(dripUid, patient, IvRange))
            return;

        // Mirror the stock injector: inject blockers (jugsuits etc.) veto the jab
        // before the do-after even starts.
        var injectEv = new TargetBeforeInjectEvent(user, dripUid, patient);
        RaiseLocalEvent(patient, ref injectEv);
        if (injectEv.Cancelled)
        {
            var userMessage = Loc.GetString("injector-component-blocked-user");
            var otherMessage = Loc.GetString("injector-component-blocked-other",
                ("target", patient), ("user", user));
            _popup.PopupEntity(userMessage, otherMessage, patient, user, PopupType.SmallCaution);
            return;
        }

        // Attach takes a do-after like an injector jab: it is not instant and the
        // patient can move away or be damaged out of it.
        _doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, user, drip.AttachDelay,
            new OxydIvAttachDoAfterEvent(), dripUid, target: patient, used: dripUid)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
        });
        _popup.PopupEntity(Loc.GetString("oxyd-medical-iv-attaching", ("patient", Name(patient))),
            dripUid, user);
    }

    private void Detach(EntityUid dripUid, OxydIvDripComponent drip, EntityUid user)
    {
        var previous = TryComp<OxydActiveIvDripComponent>(dripUid, out var active)
            ? GetEntity(active.AttachedTo)
            : (EntityUid?) null;
        RemComp<OxydActiveIvDripComponent>(dripUid);
        _popup.PopupEntity(Loc.GetString("oxyd-medical-iv-detached"), dripUid, user);
        if (previous is { } patient && !TerminatingOrDeleted(patient))
        {
            _adminLogger.Add(LogType.ForceFeed, LogImpact.Low,
                $"{ToPrettyString(user):user} detached {ToPrettyString(dripUid):using} from {ToPrettyString(patient):target}");
        }
    }

    [SubscribeLocalEvent]
    private void AddIvVerbs(EntityUid uid, OxydIvDripComponent comp, GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract)
            return;

        if (HasComp<OxydActiveIvDripComponent>(uid))
        {
            args.Verbs.Add(new AlternativeVerb
            {
                Act = () => Detach(uid, comp, args.User),
                Text = Loc.GetString("oxyd-medical-iv-verb-detach"),
            });
        }

        args.Verbs.Add(new AlternativeVerb
        {
            Act = () =>
            {
                comp.DrainMode = !comp.DrainMode;
                Dirty(uid, comp);
                _adminLogger.Add(LogType.ForceFeed, LogImpact.Low,
                    $"{ToPrettyString(args.User):user} set {ToPrettyString(uid):using} to {(comp.DrainMode ? "draw" : "inject")}");
            },
            Text = comp.DrainMode
                ? Loc.GetString("oxyd-medical-iv-verb-inject")
                : Loc.GetString("oxyd-medical-iv-verb-draw"),
        });

        // Attaching is drag-drop only (drip onto patient or patient onto drip): an
        // explicit target plus the attach do-after, never an arbitrary nearby body.

        // Eris "Set IV transfer amount": cycles through the usual drip rates.
        args.Verbs.Add(new AlternativeVerb
        {
            Act = () =>
            {
                var rates = OxydIvDripComponent.TransferRates;
                var idx = Array.IndexOf(rates, comp.TransferPerTick);
                comp.TransferPerTick = rates[(idx + 1) % rates.Length];
                Dirty(uid, comp);
                _popup.PopupEntity(Loc.GetString("oxyd-medical-iv-amount-set",
                    ("amount", comp.TransferPerTick)), uid, args.User);
            },
            Text = Loc.GetString("oxyd-medical-iv-verb-amount", ("amount", comp.TransferPerTick)),
        });
    }

    /// <summary>Eris attackby: clicking the drip with a beaker/bloodpack loads it.</summary>
    [SubscribeLocalEvent]
    private void OnInteractUsing(EntityUid uid, OxydIvDripComponent comp, InteractUsingEvent args)
    {
        if (args.Handled || BeakerSlot(uid).ContainedEntity != null)
            return;
        if (!_solutions.TryGetSolution(args.Used, "beaker", out _, out _))
            return;

        args.Handled = true;
        _container.Insert(args.Used, BeakerSlot(uid));
    }

    [SubscribeLocalEvent]
    private void AddInsertBeakerVerb(EntityUid uid, OxydIvDripComponent comp, GetVerbsEvent<InteractionVerb> args)
    {
        if (!args.CanInteract)
            return;

        // Eject whatever is loaded (no held item needed), or load the held beaker.
        if (BeakerSlot(uid).ContainedEntity is { } loaded)
        {
            var b = loaded;
            args.Verbs.Add(new InteractionVerb
            {
                Act = () => _container.Remove(b, BeakerSlot(uid)),
                Text = Loc.GetString("oxyd-medical-iv-verb-eject-beaker"),
            });
            return;
        }

        if (args.Using == null ||
            !_solutions.TryGetSolution(args.Using.Value, "beaker", out _, out _))
            return;

        var beaker = args.Using.Value;
        args.Verbs.Add(new InteractionVerb
        {
            Act = () => _container.Insert(beaker, BeakerSlot(uid)),
            Text = Loc.GetString("oxyd-medical-iv-verb-insert-beaker"),
        });
    }

    public override void Update(float frameTime)
    {
        var query = EntityQueryEnumerator<OxydActiveIvDripComponent, OxydIvDripComponent>();
        while (query.MoveNext(out var uid, out var active, out var comp))
        {
            var now = _timing.CurTime;
            if (now < comp.NextTick)
                continue;
            comp.NextTick = now + TimeSpan.FromSeconds(comp.TickInterval);

            var patient = GetEntity(active.AttachedTo);
            if (TerminatingOrDeleted(patient))
            {
                RemComp<OxydActiveIvDripComponent>(uid);
                continue;
            }

            // Rollers: a patient strapped to a wheeled bed keeps the line as
            // long as the *bed* stays in range — rolling away doesn't snap it.
            var anchor = patient;
            if (TryComp<BuckleComponent>(patient, out var buckle) && buckle.BuckledTo is { } mounted)
                anchor = mounted;
            if (!_transform.InRange(uid, anchor, IvRange))
            {
                RemComp<OxydActiveIvDripComponent>(uid);
                continue;
            }

            // Clothing/implants that veto injections (jugsuits etc.) force the
            // line back out — re-checked every tick so mid-infusion gear
            // changes are caught, not just the attach-time check.
            var injectEv = new TargetBeforeInjectEvent(GetEntity(active.AttachedBy), uid, patient);
            RaiseLocalEvent(patient, ref injectEv);
            if (injectEv.Cancelled)
            {
                RemComp<OxydActiveIvDripComponent>(uid);
                _popup.PopupEntity(Loc.GetString("oxyd-medical-iv-forced-out", ("patient", Name(patient))),
                    uid, patient, PopupType.SmallCaution);
                continue;
            }

            if (BeakerSlot(uid).ContainedEntity is not { } beaker ||
                !_solutions.TryGetSolution(beaker, "beaker", out var beakerSolEnt, out var beakerSol) ||
                !_solutions.TryGetSolution(patient, BloodstreamComponent.DefaultBloodSolutionName,
                    out var bloodEnt, out var blood))
                continue;

            if (comp.DrainMode)
            {
                // Draw: pull blood out of the patient into the beaker. Capped by the
                // beaker's free volume inside TryTransferSolution — nothing is lost.
                var before = blood.Volume;
                if (!_solutions.TryTransferSolution(beakerSolEnt.Value, blood, comp.TransferPerTick))
                    continue;
                // TryTransferSolution refreshes the destination; the source entity
                // needs its own UpdateChemicals for the client to see it shrink.
                _solutions.UpdateChemicals(bloodEnt.Value);
                var moved = before - blood.Volume;
                _adminLogger.Add(LogType.ForceFeed, LogImpact.Low,
                    $"{ToPrettyString(uid):using} drew {moved}u from {ToPrettyString(patient):target} " +
                    $"into {ToPrettyString(beaker):used}");
            }
            else
            {
                // Inject: push beaker contents into the bloodstream, capped by the
                // bloodstream's free volume so overflow can't delete reagents.
                var before = beakerSol.Volume;
                if (!_solutions.TryTransferSolution(bloodEnt.Value, beakerSol, comp.TransferPerTick))
                    continue;
                _solutions.UpdateChemicals(beakerSolEnt.Value);
                var moved = before - beakerSol.Volume;
                _adminLogger.Add(LogType.ForceFeed, LogImpact.Low,
                    $"{ToPrettyString(uid):using} injected {ToPrettyString(patient):target} " +
                    $"with {moved}u from {ToPrettyString(beaker):used}");
            }
        }
    }
}

/// <summary>
/// Ports Eris adv_med.dm bodyscanner: a powered pod that holds one living patient.
/// Players climb in themselves (move_inside verb) or are placed inside by another
/// crew member dragging them onto the pod; the occupant exits via the pod's verb.
/// The handheld scanner can then be used on the pod to scan the occupant.
/// </summary>
public sealed partial class OxydScannerPodSystem : EntitySystem
{
    [Dependency] private ContainerSystem _container = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private DoAfterSystem _doAfter = default!;
    [Dependency] private MobStateSystem _mobs = default!;
    [Dependency] private SharedPowerReceiverSystem _receiver = default!;

    /// <summary>Eris MouseDrop_T: placing a patient inside takes a few seconds.</summary>
    private static readonly TimeSpan InsertDelay = TimeSpan.FromSeconds(2.5f);

    [SubscribeLocalEvent]
    private void OnInit(Entity<OxydScannerPodComponent> ent, ref ComponentInit args)
        => _container.EnsureContainer<Container>(ent, OxydScannerPodComponent.OccupantContainerId);

    private Container OccupantContainer(EntityUid uid)
        => _container.EnsureContainer<Container>(uid, OxydScannerPodComponent.OccupantContainerId);

    /// <summary>The mob inside the pod, or null. Shared with the scanner item handler.</summary>
    public static EntityUid? FindOccupant(EntityManager entMan, EntityUid pod)
    {
        if (!entMan.TryGetComponent<ContainerManagerComponent>(pod, out var mgr) ||
            !mgr.Containers.TryGetValue(OxydScannerPodComponent.OccupantContainerId, out var cont))
            return null;
        return cont.ContainedEntities.Count > 0 ? cont.ContainedEntities[0] : null;
    }

    private bool CanEnter(EntityUid user, EntityUid pod)
    {
        // Eris: living carbon only — no abiotic load, no dead bodies.
        if (!HasComp<BodyComponent>(user) || !_mobs.IsAlive(user))
            return false;
        if (HasComp<BuckleComponent>(user))
            return false;
        if (!_receiver.IsPowered(pod))
            return false;
        return FindOccupant(EntityManager, pod) == null;
    }

    private void TryEnter(EntityUid user, EntityUid pod)
    {
        if (!CanEnter(user, pod))
            return;
        _container.Insert(user, OccupantContainer(pod));
        _appearance.SetData(pod, OxydMachineVisuals.Occupied, true);
    }

    private void TryExit(EntityUid pod)
    {
        if (FindOccupant(EntityManager, pod) is not { } occupant)
            return;
        _container.Remove(occupant, OccupantContainer(pod));
        _transform.SetCoordinates(occupant, Transform(pod).Coordinates);
        _appearance.SetData(pod, OxydMachineVisuals.Occupied, false);
    }

    [SubscribeLocalEvent]
    private void AddPodVerbs(Entity<OxydScannerPodComponent> ent, ref GetVerbsEvent<InteractionVerb> args)
    {
        if (!args.CanInteract)
            return;

        var occupant = FindOccupant(EntityManager, ent);
        if (occupant == null)
        {
            var user = args.User;
            if (!CanEnter(user, ent))
                return;
            args.Verbs.Add(new InteractionVerb
            {
                Act = () => TryEnter(user, ent),
                Text = Loc.GetString("oxyd-medical-scannerpod-verb-enter"),
            });
        }
        else if (occupant == args.User)
        {
            args.Verbs.Add(new InteractionVerb
            {
                Act = () => TryExit(ent),
                Text = Loc.GetString("oxyd-medical-scannerpod-verb-exit"),
            });
        }
    }

    [SubscribeLocalEvent]
    private void OnCanDropOntoPod(Entity<OxydScannerPodComponent> ent, ref CanDropTargetEvent args)
    {
        if (args.Handled || args.Dragged == ent.Owner || FindOccupant(EntityManager, ent) != null)
            return;
        if (!CanEnter(args.Dragged, ent))
            return;
        args.CanDrop = true;
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnDropOntoPod(Entity<OxydScannerPodComponent> ent, ref DragDropTargetEvent args)
    {
        if (args.Handled || args.Dragged == ent.Owner || FindOccupant(EntityManager, ent) != null)
            return;
        if (!CanEnter(args.Dragged, ent))
            return;

        args.Handled = true;
        _popup.PopupEntity(Loc.GetString("oxyd-medical-scannerpod-inserting",
            ("patient", Name(args.Dragged))), ent, args.User);
        _doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, args.User, InsertDelay, new OxydScannerPodDoAfterEvent(),
            ent, target: args.Dragged, used: ent)
        {
            BreakOnDamage = true,
            BreakOnMove = true,
        });
    }

    [SubscribeLocalEvent]
    private void OnPodDoAfter(Entity<OxydScannerPodComponent> ent, ref OxydScannerPodDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled || args.Target is not { } patient)
            return;
        args.Handled = true;
        TryEnter(patient, ent);
    }
}
