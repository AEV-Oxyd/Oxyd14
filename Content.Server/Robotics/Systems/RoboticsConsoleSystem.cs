using Content.Server.Administration.Logs;
using Content.Shared.DeviceNetwork.Systems;
using Content.Server.Radio.EntitySystems;
using Content.Shared.Lock;
using Content.Shared.Database;
using Content.Shared.DeviceNetwork;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.Robotics;
using Content.Shared.Robotics.Components;
using Content.Shared.Robotics.Systems;
using Robust.Server.GameObjects;
using Robust.Shared.Timing;
using Content.Shared.DeviceNetwork.Events;

namespace Content.Server.Research.Systems;

/// <summary>
/// Handles UI and state receiving for the robotics control console.
/// <c>BorgTransponderComponent<c/> broadcasts state from the station's borgs to consoles.
/// </summary>
public sealed partial class RoboticsConsoleSystem : SharedRoboticsConsoleSystem
{
    [Dependency] private DeviceNetworkSystem _deviceNetwork = default!;
    [Dependency] private IAdminLogManager _adminLogger = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private RadioSystem _radio = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;

    [Dependency] private EntityQuery<DeviceNetworkComponent> _deviceNetworkComp = default!;

    // almost never timing out more than 1 per tick so initialize with that capacity
    private List<DeviceAddress> _removing = new(1);

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<RoboticsConsoleComponent>(RoboticsConsoleUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnOpened);
            subs.Event<RoboticsConsoleDisableMessage>(OnDisable);
            subs.Event<RoboticsConsoleDestroyMessage>(OnDestroy);
            // TODO: camera stuff
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var now = _timing.CurTime;
        var query = EntityQueryEnumerator<RoboticsConsoleComponent>();
        while (query.MoveNext(out var uid, out var comp))
        {
            // remove cyborgs that havent pinged in a while
            _removing.Clear();
            foreach (var (address, ent) in comp.CyborgsAddresses)
            {
                if (now >= comp.Cyborgs[ent].Timeout)
                    _removing.Add(address);
            }

            // needed to prevent modifying while iterating it
            foreach (var address in _removing)
            {
                if (!comp.CyborgsAddresses.Remove(address, out var ent))
                    continue;

                comp.Cyborgs.Remove(ent);
            }

            if (_removing.Count > 0)
                UpdateUserInterface((uid, comp));
        }
    }

    [SubscribeLocalEvent]
    private void OnPacketReceived(Entity<RoboticsConsoleComponent> ent, ref DeviceNetworkPacketEvent<RoboticsCyborgDataPayload> args)
    {
        var data = args.Data.Data;
        data.Timeout = _timing.CurTime + ent.Comp.Timeout;
        ent.Comp.CyborgsAddresses[args.SenderAddress] = args.Sender;
        ent.Comp.Cyborgs[args.Sender] = data;

        UpdateUserInterface(ent);
    }

    private void OnOpened(Entity<RoboticsConsoleComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateUserInterface(ent);
    }

    private void OnDisable(Entity<RoboticsConsoleComponent> ent, ref RoboticsConsoleDisableMessage args)
    {
        if (_lock.IsLocked(ent.Owner))
            return;

        TryDisableCyborg(ent, args.Address, args.Actor, out _);
    }

    private void OnDestroy(Entity<RoboticsConsoleComponent> ent, ref RoboticsConsoleDestroyMessage args)
    {
        if (_lock.IsLocked(ent.Owner))
            return;

        TryDestroyCyborg(ent, args.Address, args.Actor, out _);
    }

    public bool TryDisableCyborg(Entity<RoboticsConsoleComponent> ent, DeviceAddress address, EntityUid actor, out string status)
    {
        if (!ent.Comp.AllowBorgControl)
        {
            status = "Remote borg control is disabled on this console.";
            return false;
        }

        if (!ent.Comp.CyborgsAddresses.Remove(address, out var uid) ||
            !ent.Comp.Cyborgs.Remove(uid, out var data))
        {
            status = "Selected cyborg is no longer registered.";
            return false;
        }

        var payload = new RoboticsCyborgDisablePayload();
        _deviceNetwork.SendPacket(ent.Owner, address, ref payload);

        _adminLogger.Add(LogType.Action, LogImpact.High, $"{ToPrettyString(actor):user} disabled borg {data.Name} with address {address}");
        status = $"Sent disable command to {data.Name}.";
        UpdateUserInterface(ent);
        return true;
    }

    public bool TryDestroyCyborg(Entity<RoboticsConsoleComponent> ent, DeviceAddress address, EntityUid actor, out string status)
    {
        if (!ent.Comp.AllowBorgControl)
        {
            status = "Remote borg control is disabled on this console.";
            return false;
        }

        var now = _timing.CurTime;
        if (now < ent.Comp.NextDestroy)
        {
            var remaining = (int) Math.Ceiling((ent.Comp.NextDestroy - now).TotalSeconds);
            status = $"Self-destruct on cooldown ({remaining}s remaining).";
            return false;
        }

        if (!ent.Comp.CyborgsAddresses.Remove(address, out var uid) ||
            !ent.Comp.Cyborgs.Remove(uid, out var data))
        {
            status = "Selected cyborg is no longer registered.";
            return false;
        }

        var payload = new RoboticsCyborgDestroyPayload();
        _deviceNetwork.SendPacket(ent.Owner, address, ref payload);

        var message = Loc.GetString(ent.Comp.DestroyMessage, ("name", data.Name));
        _radio.SendRadioMessage(ent, message, ent.Comp.RadioChannel, ent);
        _adminLogger.Add(LogType.Action, LogImpact.Extreme, $"{ToPrettyString(actor):user} destroyed borg {data.Name} with address {address}");

        ent.Comp.NextDestroy = now + ent.Comp.DestroyCooldown;
        Dirty(ent, ent.Comp);
        status = $"Sent self-destruct command to {data.Name}.";
        UpdateUserInterface(ent);
        return true;
    }

    public List<(string Address, CyborgControlData Data)> GetCyborgEntries(RoboticsConsoleComponent comp)
    {
        var list = new List<(string Address, CyborgControlData Data)>(comp.Cyborgs.Count);
        foreach (var (addr, uid) in comp.CyborgsAddresses)
        {
            if (comp.Cyborgs.TryGetValue(uid, out var data))
                list.Add((addr.ToString(), data));
        }

        return list;
    }

    public bool TryFindAddress(RoboticsConsoleComponent comp, string addressStr, out DeviceAddress address)
    {
        foreach (var addr in comp.CyborgsAddresses.Keys)
        {
            if (string.Equals(addr.ToString(), addressStr, StringComparison.OrdinalIgnoreCase))
            {
                address = addr;
                return true;
            }
        }

        address = default;
        return false;
    }

    private void UpdateUserInterface(Entity<RoboticsConsoleComponent> ent)
    {
        var dict = new Dictionary<LocDeviceAddress, CyborgControlData>(ent.Comp.Cyborgs.Count);
        foreach (var (uid, data) in ent.Comp.Cyborgs)
        {
            if (!_deviceNetworkComp.TryComp(uid, out var deviceComp))
                continue;

            dict.Add(deviceComp, data);
        }

        var state = new RoboticsConsoleState(dict, ent.Comp.AllowBorgControl);
        _ui.SetUiState(ent.Owner, RoboticsConsoleUiKey.Key, state);

        var ev = new RoboticsConsoleUpdatedEvent(ent.Owner);
        RaiseLocalEvent(ref ev);
    }
}

[ByRefEvent]
public readonly record struct RoboticsConsoleUpdatedEvent(EntityUid ConsoleUid);
