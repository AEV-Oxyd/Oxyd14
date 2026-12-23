using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Medical.SuitSensors;
using Content.Shared.Mobs;
using Content.Shared.StationRecords;
using Robust.Shared.Map.Components;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class StationAppsSystem
{
    // =========================================================================
    // CREW MONITOR (/bin/crew_monitor.nte)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnCrewMonitorStartup(Entity<CrewMonitorProgramComponent> ent, ref ProgramStartupEvent args)
    {
        _router.SubscribeToService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Crew Monitor GPS Subscription");
        UpdateCrewMonitorUi(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnCrewMonitorActivated(Entity<CrewMonitorProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        _router.SubscribeToService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Crew Monitor GPS Subscription");
        UpdateCrewMonitorUi(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnCrewMonitorDeactivated(Entity<CrewMonitorProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Crew monitor deactivated.");
    }

    [SubscribeLocalEvent]
    private void OnCrewMonitorTerminated(Entity<CrewMonitorProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Crew monitor terminated.");
    }

    [SubscribeLocalEvent]
    private void OnCrewMonitorHardwareChanged(Entity<CrewMonitorProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateCrewMonitorUi(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnCrewMonitorServiceSubscriptionChanged(Entity<CrewMonitorProgramComponent> ent, ref NetworkServiceSubscriptionChangedEvent args)
    {
        if (args.ServiceType != NetworkConnectionType.GpsSubscription)
            return;

        UpdateCrewMonitorUi(ent.Owner, args.ComputerUid);
    }

    private void OnCrewMonitorBuiOpened(Entity<CrewMonitorProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        var active = EnsureComp<ActiveCrewMonitorComponent>(ent.Owner);
        active.NextSync = _timing.CurTime + TimeSpan.FromSeconds(1.0);
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
        {
            _router.SubscribeToService(compUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Crew Monitor GPS Subscription");
            UpdateCrewMonitorUi(ent.Owner, compUid);
        }
    }

    private void OnCrewMonitorBuiClosed(Entity<CrewMonitorProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.HasUi(ent.Owner, ProgramUiKey.Key) || !_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
        {
            RemCompDeferred<ActiveCrewMonitorComponent>(ent.Owner);
            if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
                _router.UnsubscribeFromService(compUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Crew monitor closed.");
        }
    }

    private void OnCrewMonitorRefresh(Entity<CrewMonitorProgramComponent> ent, ref CrewMonitorRefreshMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyScan))
            return;
        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _, checkHostLock: false))
            return;
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateCrewMonitorUi(ent.Owner, compUid);
    }

    private void UpdateCrewMonitorUi(EntityUid progUid, EntityUid compUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var isOnline = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid);
        var hasGps = isOnline && _dataServer.IsGpsServiceAvailable(compUid, out _);
        var anchorUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        var station = _station.GetOwningStation(anchorUid) ?? _station.GetStationsSet().FirstOrDefault();
        var stationName = station != EntityUid.Invalid && Exists(station) ? MetaData(station).EntityName : "Station Telemetry";

        if (!isOnline)
        {
            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _ui.SetUiState(progUid, ProgramUiKey.Key, new CrewMonitorUiState(stationName, new List<CrewSensorEntryDto>(), null, isOnline: false, hasGpsService: false));
            return;
        }

        var anchorXform = Transform(anchorUid);
        var anchorMap = anchorXform.MapID;

        EntityUid? fallbackGridUid = anchorXform.GridUid is { Valid: true } ag ? ag : null;
        if (fallbackGridUid == null &&
            station != EntityUid.Invalid &&
            TryComp<Content.Shared.Station.Components.StationDataComponent>(station, out var stationData))
        {
            foreach (var stGrid in stationData.Grids)
            {
                if (Exists(stGrid) && Transform(stGrid).MapID == anchorMap)
                {
                    fallbackGridUid = stGrid;
                    break;
                }
            }
        }
        if (fallbackGridUid == null &&
            _router.FindNearestRouter(compUid) is { } nearestRouter &&
            Transform(nearestRouter.Owner).GridUid is { Valid: true } rGrid)
        {
            fallbackGridUid = rGrid;
        }
        NetEntity? stationGridNet = fallbackGridUid is { Valid: true } sg ? GetNetEntity(sg) : null;

        var recordsByName = new Dictionary<string, GeneralStationRecord>(StringComparer.OrdinalIgnoreCase);
        if (station != EntityUid.Invalid && Exists(station))
        {
            foreach (var (_, genRec) in _records.GetRecordsOfType<GeneralStationRecord>(station))
            {
                if (!string.IsNullOrWhiteSpace(genRec.Name))
                    recordsByName[genRec.Name] = genRec;
            }
        }

        var list = new List<CrewSensorEntryDto>();
        var sensorEntities = new HashSet<Entity<SuitSensorComponent>>();
        _lookup.GetEntitiesOnMap(anchorMap, sensorEntities);
        foreach (var sensorEnt in sensorEntities)
        {
            var sensor = sensorEnt.Comp;
            if (sensor.Mode == SuitSensorMode.SensorOff || sensor.User is not { Valid: true } wearer || !Exists(wearer))
                continue;

            var name = MetaData(wearer).EntityName;
            var jobTitle = "Crew";
            var jobIcon = "JobIconNoId";

            if (_idCard.TryFindIdCard(wearer, out var idCard))
            {
                if (!string.IsNullOrWhiteSpace(idCard.Value.Comp.FullName))
                    name = idCard.Value.Comp.FullName;
                if (!string.IsNullOrWhiteSpace(idCard.Value.Comp.LocalizedJobTitle))
                    jobTitle = idCard.Value.Comp.LocalizedJobTitle;
                if (!string.IsNullOrWhiteSpace(idCard.Value.Comp.JobIcon))
                    jobIcon = idCard.Value.Comp.JobIcon;
            }

            if (recordsByName.TryGetValue(name, out var genRec))
            {
                if (!string.IsNullOrWhiteSpace(genRec.JobTitle))
                    jobTitle = genRec.JobTitle;
                if (!string.IsNullOrWhiteSpace(genRec.JobIcon))
                    jobIcon = genRec.JobIcon;
            }

            var alive = !_mobState.IsDead(wearer);
            var hasVitals = sensor.Mode >= SuitSensorMode.SensorVitals;
            var isCrit = hasVitals && _mobState.IsCritical(wearer);
            var dmg = 0;
            if (hasVitals)
            {
                if (TryComp<OxydDamageableComponent>(wearer, out var oxydDmg))
                    dmg = (int) MathF.Round(_oxydDamage.GetTotalDamage((wearer, oxydDmg)));
                else if (TryComp<DamageableComponent>(wearer, out var dmgComp))
                    dmg = (int) _damageable.GetTotalDamage((wearer, dmgComp)).Int();
            }

            var healthRatio = 1f;
            if (!alive)
            {
                healthRatio = 0f;
            }
            else if (hasVitals)
            {
                var critLimit = 100f;
                if (_oxydMobThreshold.TryGetThresholdForState(wearer, MobState.Critical, out var oxydCrit) &&
                    oxydCrit > 0f)
                {
                    critLimit = oxydCrit;
                }
                else if (_mobThreshold.TryGetThresholdForState(wearer, MobState.Critical, out var critThresh) &&
                    critThresh is { } ct &&
                    ct.Float() > 0f)
                {
                    critLimit = ct.Float();
                }
                healthRatio = Math.Clamp(1f - dmg / critLimit, 0f, 1f);
            }

            var hasCoords = hasGps && sensor.Mode == SuitSensorMode.SensorCords;
            var coords = sensor.Mode == SuitSensorMode.SensorCords && !hasGps ? "No GPS" : "Hidden";
            NetEntity? gridNet = null;
            var localPos = Vector2.Zero;
            if (hasCoords)
            {
                var wearerXform = Transform(wearer);
                if (wearerXform.GridUid is { Valid: true } gUid)
                {
                    gridNet = GetNetEntity(gUid);
                    stationGridNet ??= gridNet;
                    localPos = Vector2.Transform(_transform.GetWorldPosition(wearerXform), _transform.GetInvWorldMatrix(gUid));
                    coords = $"({localPos.X:0.0}, {localPos.Y:0.0})";
                }
                else
                {
                    localPos = _transform.GetWorldPosition(wearerXform);
                    coords = $"({localPos.X:0.0}, {localPos.Y:0.0})";
                }
            }

            list.Add(new CrewSensorEntryDto(
                name,
                jobTitle,
                alive,
                dmg,
                coords,
                hasCoords ? GetNetEntity(wearer) : null,
                gridNet,
                localPos,
                hasCoords,
                jobIcon,
                hasVitals,
                isCrit,
                healthRatio));
        }

        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, new CrewMonitorUiState(stationName, list, hasGps ? stationGridNet : null, isOnline: true, hasGpsService: hasGps));
    }
}
