using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Power.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access.Systems;
using Content.Shared.APC;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.Lock;
using Content.Shared.Popups;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Pure DeviceLink + Hard-Drive file systems for APC Control, Air Alarm Control, and Autolathe Control.
/// Supports both local embedded host control and remote station APC / Atmos control with per-APC
/// authorization via .acc files or ID card swipes.
/// </summary>
public sealed partial class DeviceProgramsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ApcComponent> _apcQuery = default!;
    [Dependency] private EntityQuery<AirAlarmComponent> _airAlarmQuery = default!;

    private static readonly ProtoId<SourcePortPrototype> PortComputerCommandSender = "ComputerCommandSender";
    private const float ApcPollInterval = 1.0f;
    private float _apcPollAccum;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<ApcControlProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnApcBuiOpened);
            subs.Event<ApcControlActionMessage>(OnApcUiAction);
        });

        Subs.BuiEvents<AtmosControlProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnAtmosBuiOpened);
            subs.Event<AtmosControlActionMessage>(OnAtmosUiAction);
            subs.Event<AtmosUpdateVentMessage>(OnAtmosUpdateVent);
            subs.Event<AtmosUpdateScrubberMessage>(OnAtmosUpdateScrubber);
            subs.Event<AtmosUpdateSensorThresholdMessage>(OnAtmosUpdateSensorThreshold);
            subs.Event<AtmosSaveTemplateMessage>(OnAtmosSaveTemplate);
            subs.Event<AtmosDeleteTemplateMessage>(OnAtmosDeleteTemplate);
            subs.Event<AtmosApplyTemplateMessage>(OnAtmosApplyTemplate);
        });

        Subs.BuiEvents<LatheControlProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnLatheBuiOpened);
            subs.Event<LatheControlActionMessage>(OnLatheUiAction);
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        _apcPollAccum += frameTime;
        if (_apcPollAccum < ApcPollInterval)
            return;
        _apcPollAccum = 0f;

        var query = EntityQueryEnumerator<ApcControlProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var uid, out var apcComp, out var prog))
        {
            if (prog.Computer is not { } compUid || !_ui.IsUiOpen(uid, ProgramUiKey.Key))
                continue;

            UpdateApcUi(uid, compUid, apcComp);
        }
    }
}
