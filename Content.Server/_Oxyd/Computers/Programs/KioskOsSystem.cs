using Content.Server._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.PDA;
using Content.Shared.Popups;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server logic for <see cref="KioskOsProgramComponent"/>:
/// locks the OS shell so unauthorized users can only interact with the configured kiosk app,
/// and reboots into the full OS when an authorized ID card is swiped.
/// </summary>
public sealed partial class KioskOsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private SharedIdCardSystem _idCard = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;

    private static readonly SoundPathSpecifier SwipeSound = new("/Audio/Machines/id_swipe.ogg");
    private static readonly ProtoId<AccessLevelPrototype> AccessSystemAdmin = "SystemAdmin";
    private static readonly ProtoId<AccessLevelPrototype>[] DefaultKioskAdminAccess =
    {
        "Service",
        "Engineering",
        "Command",
        "SystemAdmin"
    };

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<KioskOsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnKioskBuiOpened);
            subs.Event<KioskOsSwipeAuthMessage>(OnKioskSwipeAuth);
        });
    }

    [SubscribeLocalEvent]
    private void OnKioskStartup(Entity<KioskOsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (!ent.Comp.DefaultAppLaunched &&
            _computerQuery.TryComp(args.ComputerUid, out var comp))
        {
            ent.Comp.DefaultAppLaunched = true;
            var appPath = !string.IsNullOrWhiteSpace(ent.Comp.ConfiguredAppPath)
                ? ent.Comp.ConfiguredAppPath
                : comp.EmbeddedDefaultAppPath;

            if (!string.IsNullOrWhiteSpace(appPath))
            {
                _computer.TryLaunchExecutable(args.ComputerUid, appPath, out _, out _, comp: comp);
            }
        }

        UpdateKioskUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnKioskActivated(Entity<KioskOsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateKioskUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnKioskHardwareChanged(Entity<KioskOsProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateKioskUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnKioskActiveChildChanged(Entity<KioskOsProgramComponent> ent, ref OsActiveChildChangedEvent args)
    {
        UpdateKioskUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnKioskCardScanned(Entity<KioskOsProgramComponent> ent, ref ProgramCardScannedEvent args)
    {
        args.Handled = true;
        TryUnlockKioskWithCard(ent, args.ComputerUid, args.Card, args.User);
    }

    private void OnKioskBuiOpened(Entity<KioskOsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateKioskUi(ent.Owner);
    }

    private void OnKioskSwipeAuth(Entity<KioskOsProgramComponent> ent, ref KioskOsSwipeAuthMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        TrySwipeAuthFromActor(ent, args.Actor);
    }

    public void TrySwipeAuthFromActor(Entity<KioskOsProgramComponent> ent, EntityUid actor)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) ||
            prog.Computer is not { Valid: true } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        var hostUid = comp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : compUid;
        if (!_statsQuery.TryComp(compUid, out var stats) || !stats.HasModuleSink(ComputerDevicePorts.SinkModuleIdReader))
        {
            ent.Comp.StatusMessage = "No ID card reader installed.";
            UpdateKioskUi(ent.Owner);
            return;
        }

        if (!_interaction.InRangeUnobstructed(actor, hostUid))
        {
            ent.Comp.StatusMessage = "Move closer to swipe an ID card.";
            UpdateKioskUi(ent.Owner);
            return;
        }

        EntityUid? cardUid = null;
        if (_hands.TryGetActiveItem(actor, out var held))
        {
            if (HasComp<IdCardComponent>(held.Value))
                cardUid = held.Value;
            else if (TryComp<PdaComponent>(held.Value, out var heldPda) &&
                     heldPda.ContainedId is { Valid: true } pdaCard &&
                     Exists(pdaCard))
                cardUid = pdaCard;
        }

        if (cardUid == null && _computer.TryGetInsertedIdCard(compUid, out var inserted))
            cardUid = inserted;

        if (cardUid == null && _idCard.TryFindIdCard(actor, out var wornCard))
            cardUid = wornCard.Owner;

        if (cardUid == null || !Exists(cardUid.Value))
        {
            ent.Comp.StatusMessage = "Hold or wear an authorized ID card to unlock OS.";
            UpdateKioskUi(ent.Owner);
            return;
        }

        _audio.PlayPvs(SwipeSound, hostUid);
        TryUnlockKioskWithCard(ent, compUid, cardUid.Value, actor);
    }

    private void TryUnlockKioskWithCard(
        Entity<KioskOsProgramComponent> ent,
        EntityUid compUid,
        EntityUid cardUid,
        EntityUid actor)
    {
        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        var hostUid = comp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : compUid;
        var cardTags = _accessReader.FindAccessTags(cardUid);

        var authorized = cardTags.Contains(AccessSystemAdmin);
        if (!authorized)
        {
            if (comp.RequiredAccessTags.Count > 0)
            {
                authorized = comp.RequiredAccessTags.Exists(tag => cardTags.Contains(tag));
            }
            else if (TryComp<AccessReaderComponent>(hostUid, out var hostAccess))
            {
                authorized = _accessReader.IsAllowed(cardUid, hostUid, hostAccess);
            }
            else
            {
                foreach (var tag in DefaultKioskAdminAccess)
                {
                    if (cardTags.Contains(tag))
                    {
                        authorized = true;
                        break;
                    }
                }
            }
        }

        if (!authorized)
        {
            ent.Comp.StatusMessage = "Access denied: unauthorized ID card.";
            Dirty(ent);
            _popup.PopupEntity("Access denied.", hostUid, actor);
            UpdateKioskUi(ent.Owner);
            return;
        }

        comp.BootExecutableOverride = string.IsNullOrWhiteSpace(ent.Comp.UnlockedOsPath)
            ? "/bin/embedded_os.ntos"
            : ent.Comp.UnlockedOsPath;
        _popup.PopupEntity("Authorized: rebooting into OS...", hostUid, actor);
        _computer.RebootComputer(compUid, comp);
        _computer.AuthenticateOsSession(compUid, cardUid, actor, comp);
    }

    private void UpdateKioskUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<KioskOsProgramComponent>(progUid, out var kiosk) ||
            !_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { Valid: true } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        var hostName = comp.HostMachine is { Valid: true } hm && Exists(hm)
            ? MetaData(hm).EntityName
            : MetaData(compUid).EntityName;

        var hasReader = _statsQuery.TryComp(compUid, out var stats) && stats.HasModuleSink(ComputerDevicePorts.SinkModuleIdReader);
        NetEntity? activeChild = comp.ActiveProgram is { Valid: true } active &&
                                 active != progUid &&
                                 Exists(active)
            ? GetNetEntity(active)
            : null;

        var state = new KioskOsUiState(
            prog.Title,
            hostName,
            activeChild,
            hasReader,
            kiosk.StatusMessage);

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
