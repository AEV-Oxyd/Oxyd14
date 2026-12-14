using System.Linq;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server.Solar.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.AlertLevel;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class StationAppsSystem
{
    // =========================================================================
    // COMMUNICATIONS CONSOLE (/bin/comms_console.nte)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnCommsStartup(Entity<CommsConsoleProgramComponent> ent, ref ProgramStartupEvent args) => UpdateCommsUi(ent.Owner, args.ComputerUid, ent.Comp, null);
    [SubscribeLocalEvent]
    private void OnCommsActivated(Entity<CommsConsoleProgramComponent> ent, ref ProgramActivatedEvent args) => UpdateCommsUi(ent.Owner, args.ComputerUid, ent.Comp, null);

    [SubscribeLocalEvent]
    private void OnCommsDeactivated(Entity<CommsConsoleProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        if (ent.Comp.AuthorizedBySwipedCard || !string.IsNullOrEmpty(ent.Comp.StatusMessage))
        {
            ent.Comp.AuthorizedBySwipedCard = false;
            ent.Comp.StatusMessage = string.Empty;
        }
        UpdateCommsUi(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCommsTerminated(Entity<CommsConsoleProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        if (ent.Comp.AuthorizedBySwipedCard || !string.IsNullOrEmpty(ent.Comp.StatusMessage))
        {
            ent.Comp.AuthorizedBySwipedCard = false;
            ent.Comp.StatusMessage = string.Empty;
        }
    }

    [SubscribeLocalEvent]
    private void OnCommsCardReaderChanged(Entity<CommsConsoleProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        if (!HasCommsAccess(compUid, ent.Comp) && _computer.GetInsertedIdCards(compUid).Count == 0)
            ent.Comp.StatusMessage = "ID card removed from slot — Command authorization locked.";

        UpdateCommsUi(ent.Owner, compUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCommsOsAuthChanged(Entity<CommsConsoleProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        UpdateCommsUi(ent.Owner, compUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCommsCardScanned(Entity<CommsConsoleProgramComponent> ent, ref ProgramCardScannedEvent scanned)
    {
        if (scanned.Handled)
            return;

        if (_accessReader.FindAccessTags(scanned.Card).Contains(CommandAccess))
        {
            if (scanned.Retained)
            {
                ent.Comp.StatusMessage = $"Authorized Command broadcast via ID Slot ({MetaData(scanned.Card).EntityName}) while inserted.";
            }
            else
            {
                ent.Comp.AuthorizedBySwipedCard = true;
                ent.Comp.StatusMessage = $"Authorized Command broadcast via swiped ID ({MetaData(scanned.Card).EntityName}).";
            }
            _popup.PopupEntity("Communications console authorized.", scanned.HostUid, scanned.User);
        }
        else
        {
            ent.Comp.StatusMessage = "Access denied: Swiped ID card lacks Command clearance.";
            _popup.PopupEntity("Access denied: Command clearance required.", scanned.HostUid, scanned.User);
        }

        scanned.Handled = true;
        UpdateCommsUi(ent.Owner, scanned.ComputerUid, ent.Comp, scanned.User);
    }

    private void OnCommsBuiOpened(Entity<CommsConsoleProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateCommsUi(ent.Owner, compUid, ent.Comp, args.Actor);
    }

    private void OnCommsAction(Entity<CommsConsoleProgramComponent> ent, ref CommsConsoleActionMessage msg)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            UpdateCommsUi(ent.Owner, compUid, ent.Comp, msg.Actor);
            return;
        }

        if (!_router.HasActiveNetworkCard(compUid) || !_router.IsNetworkConnected(compUid))
        {
            ent.Comp.StatusMessage = "Network offline — active Station Network Router connection required.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            UpdateCommsUi(ent.Owner, compUid, ent.Comp, msg.Actor);
            return;
        }

        var canBroadcast = HasCommsAccess(compUid, ent.Comp);
        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();

        switch (msg.Action)
        {
            case CommsConsoleAction.BroadcastAnnouncement:
                if (!canBroadcast)
                {
                    ent.Comp.StatusMessage = "Access denied: Command authorization required.";
                    break;
                }
                if (_timing.CurTime < ent.Comp.NextAnnouncementAllowed)
                {
                    var rem = Math.Ceiling((ent.Comp.NextAnnouncementAllowed - _timing.CurTime).TotalSeconds);
                    ent.Comp.StatusMessage = $"Broadcast cooldown active ({rem:0}s remaining).";
                    break;
                }
                var text = (msg.Text ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(text))
                {
                    ent.Comp.StatusMessage = "Announcement message cannot be empty.";
                    break;
                }
                if (text.Length > MaxAnnouncementLength)
                    text = text[..MaxAnnouncementLength];
                ent.Comp.NextAnnouncementAllowed = _timing.CurTime + AnnouncementCooldown;
                var sender = msg.Actor.IsValid() && Exists(msg.Actor) ? MetaData(msg.Actor).EntityName : "Command";
                _chat.DispatchStationAnnouncement(station != EntityUid.Invalid ? station : compUid, text, sender);
                ent.Comp.StatusMessage = $"Broadcasted announcement ({text.Length} chars).";
                break;

            case CommsConsoleAction.SetAlertLevel:
                if (!canBroadcast)
                {
                    ent.Comp.StatusMessage = "Access denied: Command authorization required.";
                    break;
                }
                if (station != EntityUid.Invalid && !string.IsNullOrWhiteSpace(msg.Text))
                {
                    _alertLevel.SetLevel(station, msg.Text.Trim(), true, true);
                    ent.Comp.StatusMessage = $"Station alert level set to {msg.Text.Trim()}.";
                }
                break;

            case CommsConsoleAction.RevokeAuth:
                ent.Comp.AuthorizedBySwipedCard = false;
                ent.Comp.StatusMessage = _computer.TryLogoutOsSession(compUid, msg.Actor, out var revokeMsg)
                    ? "Card authorization revoked."
                    : revokeMsg;
                break;
        }

        _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
        UpdateCommsUi(ent.Owner, compUid, ent.Comp, msg.Actor);
    }

    private bool HasCommsAccess(EntityUid compUid, CommsConsoleProgramComponent comp)
    {
        if (_computer.IsHostLocked(compUid))
            return false;

        if (comp.AuthorizedBySwipedCard)
            return true;

        return _computer.CheckProgramAccess(compUid, new[] { CommandAccess }, out _);
    }

    private void UpdateCommsUi(EntityUid progUid, EntityUid compUid, CommsConsoleProgramComponent comp, EntityUid? actor)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var isOnline = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid);
        var canBroadcast = isOnline && HasCommsAccess(compUid, comp);
        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
        var currentLevel = string.Empty;
        var levels = new List<string>();

        if (canBroadcast)
        {
            currentLevel = "green";
            levels = new List<string> { "green", "blue", "red" };
            if (station != EntityUid.Invalid && TryComp<AlertLevelComponent>(station, out var alertComp))
            {
                currentLevel = alertComp.CurrentAlertLevel.Id;
                var selectable = _alertLevel.GetSelectableAlertLevels((station, alertComp));
                if (selectable.Count > 0)
                    levels = selectable.Select(l => l.Id).ToList();
            }
        }

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new CommsConsoleUiState(
                canBroadcast,
                currentLevel,
                levels,
                isOnline ? comp.StatusMessage : "Network offline — active Station Network Router connection required.",
                comp.AuthorizedBySwipedCard,
                isOnline));
        }
    }

    // =========================================================================
    // SOLAR CONTROL CONSOLE (/bin/solar_control.nte)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnSolarStartup(Entity<SolarControlProgramComponent> ent, ref ProgramStartupEvent args) => UpdateSolarUi(ent.Owner, args.ComputerUid, ent.Comp);
    [SubscribeLocalEvent]
    private void OnSolarActivated(Entity<SolarControlProgramComponent> ent, ref ProgramActivatedEvent args) => UpdateSolarUi(ent.Owner, args.ComputerUid, ent.Comp);

    private void OnSolarBuiOpened(Entity<SolarControlProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateSolarUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnSolarAction(Entity<SolarControlProgramComponent> ent, ref SolarControlActionMessage msg)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            UpdateSolarUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!_router.HasActiveNetworkCard(compUid) || !_router.IsNetworkConnected(compUid))
        {
            ent.Comp.StatusMessage = "Network offline — active Station Network Router connection required.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            UpdateSolarUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (msg.Action != SolarControlAction.Refresh && !HasSolarAccess(compUid))
        {
            ent.Comp.StatusMessage = "Access denied: Engineering or Command clearance required (insert ID or .acc key).";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            UpdateSolarUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (msg.Action)
        {
            case SolarControlAction.SetAngle:
                if (float.IsFinite(msg.ValueDegrees))
                {
                    _solar.TargetPanelRotation = Angle.FromDegrees(msg.ValueDegrees).Reduced();
                    ent.Comp.StatusMessage = $"Set solar array target angle to {msg.ValueDegrees:0.0}°.";
                }
                break;

            case SolarControlAction.SetVelocity:
                if (float.IsFinite(msg.ValueDegrees))
                {
                    var clamped = Math.Clamp(msg.ValueDegrees, (float) -PowerSolarSystem.MaxPanelVelocityDegrees, (float) PowerSolarSystem.MaxPanelVelocityDegrees);
                    _solar.TargetPanelVelocity = Angle.FromDegrees(clamped);
                    ent.Comp.StatusMessage = $"Set solar array tracking velocity to {clamped:0.00}°/min.";
                }
                break;
        }

        if (msg.Action != SolarControlAction.Refresh)
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
        UpdateSolarUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnSolarOsAuthChanged(Entity<SolarControlProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        UpdateSolarUi(ent.Owner, compUid, ent.Comp);
    }

    private bool HasSolarAccess(EntityUid compUid)
    {
        if (_computer.CheckProgramAccess(compUid, new[] { EngineeringAccess, CommandAccess }, out _))
            return true;

        // Dedicated unlocked solar consoles remain operable directly when unlocked.
        return _computerQuery.TryComp(compUid, out var comp) &&
               string.Equals(comp.EmbeddedDefaultAppPath, "/bin/solar_control.nte", StringComparison.OrdinalIgnoreCase) &&
               !_computer.IsHostLocked(compUid);
    }

    private void UpdateSolarUi(EntityUid progUid, EntityUid compUid, SolarControlProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var isOnline = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid);
        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new SolarControlUiState(
                isOnline ? (float) _solar.TargetPanelRotation.Degrees : 0f,
                isOnline ? (float) _solar.TargetPanelVelocity.Degrees : 0f,
                isOnline ? (float) _solar.TowardsSun.Degrees : 0f,
                isOnline ? _solar.TotalPanelPower : 0f,
                isOnline ? comp.StatusMessage : "Network offline — active Station Network Router connection required.",
                isOnline));
        }
    }
}
