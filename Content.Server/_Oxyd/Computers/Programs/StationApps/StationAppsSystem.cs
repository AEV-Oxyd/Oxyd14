using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.Access.Systems;
using Content.Server.Cargo.Systems;
using Content.Server.Chat.Systems;
using Content.Server.Solar.EntitySystems;
using Content.Server.Stack;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Damage;
using Content.Shared.Access;
using Content.Shared.Access.Systems;
using Content.Shared.AlertLevel;
using Content.Shared.Damage.Systems;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Labels.EntitySystems;
using Content.Shared.Mobs.Systems;
using Content.Shared.Paper;
using Content.Shared.Popups;
using Content.Shared.Stacks;
using Content.Shared.StationRecords.Systems;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Active-component marker added while a Crew Monitor UI has at least one open viewer,
/// so periodic suit-sensor auto-sync only runs for active open monitors.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveCrewMonitorComponent : Component
{
    [ViewVariables]
    public TimeSpan NextSync;
}

/// <summary>
/// Consolidated server systems for migrated station &amp; PDA NTOS applications:
/// Notekeeper (.txt), NanoTask (.tsk), CrewManifest (.db), WantedList (.db),
/// NewsReader (.db), NetProbe (.db), LogProbe (.db), MedTek, AstroNav,
/// CargoOrders (Bank Account ID + PIN auth &amp; withdrawal), CrewMonitor, CommsConsole, and SolarControl.
/// Every program delivers BUI states directly on its Program Entity and persists
/// boot-resistant state on the computer's Hard Drive FileSystemComponent.
/// </summary>
public sealed partial class StationAppsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ServerStationSystem _station = default!;
    [Dependency] private CargoSystem _cargo = default!;
    [Dependency] private StackSystem _stack = default!;
    [Dependency] private OxydDamageSystem _oxydDamage = default!;
    [Dependency] private OxydMobThresholdSystem _oxydMobThreshold = default!;
    [Dependency] private AlertLevelSystem _alertLevel = default!;
    [Dependency] private ChatSystem _chat = default!;
    [Dependency] private PowerSolarSystem _solar = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private IdCardSystem _idCard = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private MobThresholdSystem _mobThreshold = default!;
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private StationRecordsSystem _records = default!;
    [Dependency] private PaperSystem _paper = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private LabelSystem _label = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private RecordsProgramsSystem _recordsPrograms = default!;
    [Dependency] private NewsProgramsSystem _newsPrograms = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;

    private static readonly ProtoId<AccessLevelPrototype> CommandAccess = "Command";
    private static readonly ProtoId<AccessLevelPrototype> EngineeringAccess = "Engineering";
    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";
    private static readonly ProtoId<StackPrototype> CreditStackProto = "Credit";

    private const int MaxAnnouncementLength = 512;
    private const int MaxDatabaseEditLength = 16384;
    private const int MaxPaperPrintContentLength = 8192;
    private const int MaxPaperLabelLength = 64;
    private const int MaxCargoOrdersPerAccount = 40;
    private const int MaxCargoRequesterLength = 64;
    private const int MaxCargoReasonLength = 128;
    private const int MaxCargoWithdrawAmount = 100000;
    private static readonly TimeSpan AnnouncementCooldown = TimeSpan.FromSeconds(15);

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<NotekeeperProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<NotekeeperActionMessage>(OnNotekeeperAction);
        });

        Subs.BuiEvents<NanoTaskProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<NanoTaskActionMessage>(OnNanoTaskAction);
        });

        Subs.BuiEvents<CrewManifestProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnCrewManifestBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnCrewManifestBuiClosed);
            subs.Event<CrewManifestRefreshMessage>(OnCrewManifestRefresh);
        });

        Subs.BuiEvents<WantedListProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnWantedBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnWantedBuiClosed);
            subs.Event<WantedListRefreshMessage>(OnWantedRefresh);
        });

        Subs.BuiEvents<NetProbeProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<NetProbeClearMessage>(OnNetProbeClear);
        });

        Subs.BuiEvents<LogProbeProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<LogProbePrintMessage>(OnLogProbePrint);
        });

        Subs.BuiEvents<CargoOrdersProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnCargoOrdersBuiOpened);
            subs.Event<CargoOrdersActionMessage>(OnCargoOrdersAction);
        });

        Subs.BuiEvents<CrewMonitorProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnCrewMonitorBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnCrewMonitorBuiClosed);
            subs.Event<CrewMonitorRefreshMessage>(OnCrewMonitorRefresh);
        });

        Subs.BuiEvents<CommsConsoleProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnCommsBuiOpened);
            subs.Event<CommsConsoleActionMessage>(OnCommsAction);
        });

        Subs.BuiEvents<SolarControlProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnSolarBuiOpened);
            subs.Event<SolarControlActionMessage>(OnSolarAction);
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var now = _timing.CurTime;
        var crewQuery = EntityQueryEnumerator<ActiveCrewMonitorComponent, CrewMonitorProgramComponent, ProgramComponent>();
        while (crewQuery.MoveNext(out var progUid, out var active, out _, out var prog))
        {
            if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            {
                RemCompDeferred<ActiveCrewMonitorComponent>(progUid);
                continue;
            }

            if (now < active.NextSync)
                continue;

            active.NextSync = now + TimeSpan.FromSeconds(1.0);
            if (prog.Computer is { } compUid && Exists(compUid))
                UpdateCrewMonitorUi(progUid, compUid);
        }
    }
}
