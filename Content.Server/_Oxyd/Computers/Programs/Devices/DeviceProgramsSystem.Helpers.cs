using System.Linq;
using System.Numerics;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Power.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.APC;
using Content.Shared.DeviceLinking;
using Content.Shared.Lock;
using Content.Shared.StationRecords;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class DeviceProgramsSystem
{
    private string GetDeviceOrHostGuid(EntityUid deviceUid)
    {
        if (TryComp<EmbeddedComputerHostComponent>(deviceUid, out var host) &&
            _computer.EnsureComputerBoundToHost((deviceUid, host), out var compUid))
        {
            return _router.EnsureDeviceGuid(compUid);
        }

        return _router.EnsureDeviceGuid(deviceUid);
    }

    private EntityUid? ResolveGoverningApc(
        EntityUid alarmUid,
        List<(EntityUid Uid, EntityUid? GridUid, Vector2 MapPos)>? cachedApcs = null)
    {
        if (TryComp<ApcPowerReceiverComponent>(alarmUid, out var recv) &&
            recv.Provider is { } provider &&
            Exists(provider.Owner) &&
            _apcQuery.HasComp(provider.Owner))
        {
            return provider.Owner;
        }

        var alarmXform = Transform(alarmUid);
        EntityUid? bestApc = null;
        var bestDistSq = float.MaxValue;
        var alarmCoords = _transform.GetMapCoordinates(alarmUid, alarmXform);

        if (cachedApcs != null)
        {
            foreach (var (apcUid, apcGrid, apcPos) in cachedApcs)
            {
                if (alarmXform.GridUid != null && apcGrid != null && apcGrid != alarmXform.GridUid)
                    continue;

                var dSq = (apcPos - alarmCoords.Position).LengthSquared();
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestApc = apcUid;
                }
            }

            return bestApc;
        }

        foreach (var apc in _router.GetReachableDevicesWithComp<ApcComponent>(alarmUid))
        {
            var apcXform = Transform(apc.Owner);
            if (alarmXform.GridUid != null && apcXform.GridUid != null && apcXform.GridUid != alarmXform.GridUid)
                continue;

            var dSq = (_transform.GetMapCoordinates(apc.Owner, apcXform).Position - alarmCoords.Position).LengthSquared();
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestApc = apc.Owner;
            }
        }

        return bestApc;
    }

    private bool EnsureRemoteDeviceConnection(EntityUid clientCompUid, EntityUid targetHostUid, EntityUid? actor, out string error)
    {
        error = string.Empty;
        if (_computerQuery.TryComp(clientCompUid, out var cComp) && cComp.HostMachine == targetHostUid)
            return true;

        if (_router.HasActiveConnection(clientCompUid, targetHostUid, NetworkConnectionType.DeviceControl))
        {
            if (_router.CanConnect(clientCompUid, targetHostUid, out _, out error))
                return true;

            _router.CloseConnectionsBetween(clientCompUid, targetHostUid, NetworkConnectionType.DeviceControl, error);
            return false;
        }

        if (TryComp<EmbeddedComputerHostComponent>(targetHostUid, out var host) &&
            _computer.EnsureComputerBoundToHost((targetHostUid, host), out var targetCompUid) &&
            _computerQuery.TryComp(targetCompUid, out var targetComp))
        {
            if (!targetComp.AllowRemoteControl || targetComp.RemoteControlWireCut || targetComp.PowerWireCut)
            {
                error = "Target remote control disabled or wire severed.";
                return false;
            }
        }

        _computer.GetEffectiveSessionCredentials(clientCompUid, out var heldTags, out _, includeBareMetalPassiveAcc: true);
        var creds = new NetworkConnectionCredentials
        {
            AccessTags = heldTags,
            Actor = actor,
            AllowPublicRead = true,
            Description = $"DeviceControl: {MetaData(targetHostUid).EntityName}"
        };

        return _router.AttemptConnection(
            clientCompUid,
            targetHostUid,
            NetworkConnectionType.DeviceControl,
            creds,
            out _,
            out _,
            out error,
            registerPersistentConnection: true);
    }

    private bool IsTargetRemoteControlEnabled(EntityUid clientCompUid, EntityUid targetHostUid)
    {
        if (_computerQuery.TryComp(clientCompUid, out var cComp) && cComp.HostMachine == targetHostUid)
            return true;

        if (TryComp<EmbeddedComputerHostComponent>(targetHostUid, out var host) &&
            _computer.EnsureComputerBoundToHost((targetHostUid, host), out var targetCompUid) &&
            _computerQuery.TryComp(targetCompUid, out var targetComp))
        {
            return targetComp.AllowRemoteControl && !targetComp.RemoteControlWireCut && !targetComp.PowerWireCut;
        }

        return true;
    }

    private List<RemoteApcTargetDto> GetAvailableApcTargets(
        EntityUid compUid,
        ApcControlProgramComponent comp,
        out EntityUid? selectedApcUid,
        out string selectedGuid,
        bool hasGps = true)
    {
        selectedApcUid = null;
        selectedGuid = string.Empty;

        var anchorUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        var anchorXform = Transform(anchorUid);
        var entries = new List<(EntityUid Uid, string Guid, RemoteApcTargetDto Dto)>();
        var seen = new HashSet<EntityUid>();

        // Hoist filesystem/session credential resolution once outside the per-APC loop.
        _computer.GetEffectiveSessionCredentials(compUid, out var heldTags, out _, includeBareMetalPassiveAcc: true, cComp);

        void AddApcCandidate(EntityUid apcUid, ApcComponent apcComp)
        {
            if (!seen.Add(apcUid))
                return;

            if (!IsTargetRemoteControlEnabled(compUid, apcUid))
                return;

            var guid = GetDeviceOrHostGuid(apcUid);
            var isAuth = IsApcTargetAuthorized(compUid, comp, apcUid, guid, heldTags);
            var isLocalHost = cComp?.HostMachine == apcUid;
            var pct = 0f;
            var load = 0;
            var breakerEnabled = false;
            if (isAuth || isLocalHost)
            {
                breakerEnabled = apcComp.MainBreakerEnabled;
                if (TryComp<PowerNetworkBatteryComponent>(apcUid, out var netBat) && netBat.NetworkBattery.Capacity > 0)
                {
                    pct = Math.Clamp(netBat.NetworkBattery.CurrentStorage / netBat.NetworkBattery.Capacity * 100f, 0f, 100f);
                    load = (int) MathF.Ceiling(netBat.NetworkBattery.CurrentSupply);
                }
            }

            NetEntity? gridNet = null;
            var localPos = Vector2.Zero;
            if (hasGps)
            {
                var apcXform = Transform(apcUid);
                gridNet = apcXform.GridUid is { Valid: true } gUid ? GetNetEntity(gUid) : null;
                localPos = apcXform.GridUid is { Valid: true } g2
                    ? Vector2.Transform(_transform.GetWorldPosition(apcXform), _transform.GetInvWorldMatrix(g2))
                    : _transform.GetWorldPosition(apcXform);
            }

            entries.Add((apcUid, guid, new RemoteApcTargetDto(
                guid,
                MetaData(apcUid).EntityName,
                isAuth,
                breakerEnabled,
                pct,
                load,
                GetNetEntity(apcUid),
                gridNet,
                localPos)));
        }

        if (cComp?.HostMachine is { } hostApc && _apcQuery.TryComp(hostApc, out var hostApcComp))
            AddApcCandidate(hostApc, hostApcComp);

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            foreach (var apc in _router.GetReachableDevicesWithComp<ApcComponent>(compUid))
            {
                var xform = Transform(apc.Owner);
                if (anchorXform.GridUid != null && xform.GridUid != null && xform.GridUid != anchorXform.GridUid)
                    continue;

                AddApcCandidate(apc.Owner, apc.Comp);
            }
        }

        if (entries.Count == 0)
            return new List<RemoteApcTargetDto>();

        var match = entries.FirstOrDefault(e => string.Equals(e.Guid, comp.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase));
        if (match.Uid == EntityUid.Invalid)
        {
            match = entries[0];
            comp.SelectedTargetGuid = match.Guid;
        }

        selectedApcUid = match.Uid;
        selectedGuid = match.Guid;
        return entries.Select(e => e.Dto).ToList();
    }

    private List<RemoteAtmosTargetDto> GetAvailableAtmosTargets(
        EntityUid compUid,
        AtmosControlProgramComponent comp,
        out EntityUid? selectedAlarmUid,
        out string selectedAlarmGuid,
        out EntityUid? selectedApcUid,
        out string selectedApcGuid,
        bool hasGps = true)
    {
        selectedAlarmUid = null;
        selectedAlarmGuid = string.Empty;
        selectedApcUid = null;
        selectedApcGuid = string.Empty;

        var anchorUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        var anchorXform = Transform(anchorUid);
        var entries = new List<(EntityUid AlarmUid, string AlarmGuid, EntityUid? ApcUid, string ApcGuid, RemoteAtmosTargetDto Dto)>();
        var seen = new HashSet<EntityUid>();

        // Hoist session credential lookup once outside the per-alarm loop and lazily cache
        // router-indexed reachable APC positions for alarms without a direct power provider.
        _computer.GetEffectiveSessionCredentials(compUid, out var heldTags, out _, includeBareMetalPassiveAcc: true, cComp);
        List<(EntityUid Uid, EntityUid? GridUid, Vector2 MapPos)>? cachedApcs = null;

        List<(EntityUid Uid, EntityUid? GridUid, Vector2 MapPos)> GetCachedApcs()
        {
            if (cachedApcs != null)
                return cachedApcs;

            cachedApcs = new List<(EntityUid, EntityUid?, Vector2)>();
            foreach (var apc in _router.GetReachableDevicesWithComp<ApcComponent>(compUid))
            {
                var ax = Transform(apc.Owner);
                cachedApcs.Add((apc.Owner, ax.GridUid, _transform.GetMapCoordinates(apc.Owner, ax).Position));
            }
            return cachedApcs;
        }

        void AddAlarmCandidate(EntityUid alarmUid)
        {
            if (!seen.Add(alarmUid))
                return;

            if (!IsTargetRemoteControlEnabled(compUid, alarmUid))
                return;

            var alarmGuid = GetDeviceOrHostGuid(alarmUid);
            EntityUid? apcUid = null;
            if (TryComp<ApcPowerReceiverComponent>(alarmUid, out var recv) &&
                recv.Provider is { } provider &&
                Exists(provider.Owner) &&
                _apcQuery.HasComp(provider.Owner))
            {
                apcUid = provider.Owner;
            }
            else
            {
                apcUid = ResolveGoverningApc(alarmUid, GetCachedApcs());
            }

            var apcGuid = apcUid != null ? GetDeviceOrHostGuid(apcUid.Value) : alarmGuid;
            var isAuth = IsAtmosTargetAuthorized(compUid, comp, alarmUid, alarmGuid, apcGuid, apcUid, heldTags);

            var isLocalHost = cComp?.HostMachine == alarmUid;
            var level = isAuth || isLocalHost ? "Normal" : "LOCKED";
            var pres = 0f;
            var temp = 0f;
            if ((isAuth || isLocalHost) &&
                TryComp<EmbeddedComputerHostComponent>(alarmUid, out var host) &&
                host.ComputerEntity is { } alarmCompUid &&
                _computerQuery.TryComp(alarmCompUid, out var alarmComp))
            {
                foreach (var pUid in alarmComp.RunningPrograms)
                {
                    if (TryComp<AtmosControlProgramComponent>(pUid, out var embeddedAtmos) && embeddedAtmos.HasTelemetry)
                    {
                        level = embeddedAtmos.AlarmLevel;
                        pres = embeddedAtmos.PressureKpa;
                        temp = embeddedAtmos.TemperatureCelsius;
                        break;
                    }
                }
            }

            var areaLabel = MetaData(alarmUid).EntityName;

            NetEntity? gridNet = null;
            var localPos = Vector2.Zero;
            if (hasGps)
            {
                var alarmXform = Transform(alarmUid);
                gridNet = alarmXform.GridUid is { Valid: true } gUid ? GetNetEntity(gUid) : null;
                localPos = alarmXform.GridUid is { Valid: true } g2
                    ? Vector2.Transform(_transform.GetWorldPosition(alarmXform), _transform.GetInvWorldMatrix(g2))
                    : _transform.GetWorldPosition(alarmXform);
            }

            entries.Add((alarmUid, alarmGuid, apcUid, apcGuid, new RemoteAtmosTargetDto(
                alarmGuid,
                apcGuid,
                areaLabel,
                isAuth,
                level,
                pres,
                temp,
                GetNetEntity(alarmUid),
                gridNet,
                localPos)));
        }

        if (cComp?.HostMachine is { } hostAlarm && _airAlarmQuery.HasComp(hostAlarm))
            AddAlarmCandidate(hostAlarm);

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            foreach (var alarm in _router.GetReachableDevicesWithComp<AirAlarmComponent>(compUid))
            {
                var xform = Transform(alarm.Owner);
                if (anchorXform.GridUid != null && xform.GridUid != null && xform.GridUid != anchorXform.GridUid)
                    continue;

                AddAlarmCandidate(alarm.Owner);
            }
        }

        if (entries.Count == 0)
            return new List<RemoteAtmosTargetDto>();

        var match = entries.FirstOrDefault(e =>
            string.Equals(e.AlarmGuid, comp.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.ApcGuid, comp.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase));
        if (match.AlarmUid == EntityUid.Invalid)
        {
            match = entries[0];
            comp.SelectedTargetGuid = match.AlarmGuid;
        }

        selectedAlarmUid = match.AlarmUid;
        selectedAlarmGuid = match.AlarmGuid;
        selectedApcUid = match.ApcUid;
        selectedApcGuid = match.ApcGuid;
        return entries.Select(e => e.Dto).ToList();
    }

    private bool IsApcTargetAuthorized(
        EntityUid compUid,
        ApcControlProgramComponent comp,
        EntityUid targetApcUid,
        string targetGuid,
        HashSet<ProtoId<AccessLevelPrototype>>? precomputedHeldTags = null)
    {
        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine == targetApcUid &&
            !_lock.IsLocked(targetApcUid))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(targetGuid) && comp.AuthorizedTargetGuids.Contains(targetGuid))
            return true;

        var heldTags = precomputedHeldTags;
        if (heldTags == null)
            _computer.GetEffectiveSessionCredentials(compUid, out heldTags, out _, includeBareMetalPassiveAcc: true, cComp);

        if (heldTags.Count > 0 && CanTagsAuthorizeDevice(heldTags, targetApcUid))
            return true;

        return false;
    }

    private bool IsAtmosTargetAuthorized(
        EntityUid compUid,
        AtmosControlProgramComponent comp,
        EntityUid targetAlarmUid,
        string targetAlarmGuid,
        string apcGuid,
        EntityUid? precomputedApcUid = null,
        HashSet<ProtoId<AccessLevelPrototype>>? precomputedHeldTags = null)
    {
        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine == targetAlarmUid &&
            !_lock.IsLocked(targetAlarmUid))
        {
            return true;
        }

        if ((!string.IsNullOrEmpty(apcGuid) && comp.AuthorizedTargetGuids.Contains(apcGuid)) ||
            (!string.IsNullOrEmpty(targetAlarmGuid) && comp.AuthorizedTargetGuids.Contains(targetAlarmGuid)))
        {
            return true;
        }

        var apcUid = precomputedApcUid ?? ResolveGoverningApc(targetAlarmUid);
        var heldTags = precomputedHeldTags;
        if (heldTags == null)
            _computer.GetEffectiveSessionCredentials(compUid, out heldTags, out _, includeBareMetalPassiveAcc: true, cComp);

        if (heldTags.Count > 0 &&
            (CanTagsAuthorizeDevice(heldTags, targetAlarmUid) ||
             (apcUid != null && CanTagsAuthorizeDevice(heldTags, apcUid.Value))))
        {
            return true;
        }

        return false;
    }

    private List<ProtoId<AccessLevelPrototype>> GetEmbeddedComputerAccessRequirements(EntityUid targetDeviceUid)
    {
        if (TryComp<EmbeddedComputerHostComponent>(targetDeviceUid, out var host))
        {
            if (host.ComputerEntity is { Valid: true } boundComp && _computerQuery.TryComp(boundComp, out var oxyd))
                return oxyd.RequiredAccessTags.Count > 0 ? oxyd.RequiredAccessTags : oxyd.RemoteAccessTags;

            if (host.ComputerPrototype is { } protoId &&
                _proto.TryIndex<EntityPrototype>(protoId, out var compProto) &&
                compProto.TryComp<OxydComputerComponent>(out var defOxyd, EntityManager.ComponentFactory))
            {
                return defOxyd.RequiredAccessTags.Count > 0 ? defOxyd.RequiredAccessTags : defOxyd.RemoteAccessTags;
            }
        }

        if (_computerQuery.TryComp(targetDeviceUid, out var directOxyd))
            return directOxyd.RequiredAccessTags.Count > 0 ? directOxyd.RequiredAccessTags : directOxyd.RemoteAccessTags;

        return new List<ProtoId<AccessLevelPrototype>>();
    }

    private bool CanTagsAuthorizeDevice(
        ICollection<ProtoId<AccessLevelPrototype>> tags,
        EntityUid targetDeviceUid)
    {
        if (TryComp<AccessReaderComponent>(targetDeviceUid, out var reader) && reader.AccessLists.Count > 0)
            return _accessReader.IsAllowed(tags, Array.Empty<StationRecordKey>(), targetDeviceUid, reader);

        var required = GetEmbeddedComputerAccessRequirements(targetDeviceUid);
        return required.Count == 0 || tags.Any(t => required.Contains(t));
    }

    private void GrantEngineeringApcAuthorization(
        EntityUid compUid,
        string apcGuid,
        EntityUid apcOrDeviceUid,
        EntityUid? actor,
        string? secondaryGuid = null,
        EntityUid? secondaryDeviceUid = null)
    {
        if (!_computerQuery.TryComp(compUid, out var cComp))
            return;

        // Only physically unlock a device if this computer is embedded directly inside that device.
        // Remote console authorization stays strictly session-scoped so wall panels remain locked.
        if (cComp.HostMachine == apcOrDeviceUid && Exists(apcOrDeviceUid) && HasComp<LockComponent>(apcOrDeviceUid) && _lock.IsLocked(apcOrDeviceUid))
            _lock.Unlock(apcOrDeviceUid, actor);

        if (secondaryDeviceUid is { Valid: true } secUid && cComp.HostMachine == secUid && Exists(secUid) && HasComp<LockComponent>(secUid) && _lock.IsLocked(secUid))
            _lock.Unlock(secUid, actor);

        foreach (var progUid in cComp.RunningPrograms)
        {
            if (cComp.ActiveProgram is { Valid: true } activeProg && progUid != activeProg)
                continue;

            if (TryComp<ApcControlProgramComponent>(progUid, out var apcProg))
            {
                if (!string.IsNullOrEmpty(apcGuid))
                    apcProg.AuthorizedTargetGuids.Add(apcGuid);
                if (!string.IsNullOrEmpty(secondaryGuid))
                    apcProg.AuthorizedTargetGuids.Add(secondaryGuid);
            }

            if (TryComp<AtmosControlProgramComponent>(progUid, out var atmosProg))
            {
                if (!string.IsNullOrEmpty(apcGuid))
                    atmosProg.AuthorizedTargetGuids.Add(apcGuid);
                if (!string.IsNullOrEmpty(secondaryGuid))
                    atmosProg.AuthorizedTargetGuids.Add(secondaryGuid);
            }
        }
    }

    private bool CanIdCardAuthorizeDevice(EntityUid cardUid, EntityUid targetDeviceUid)
    {
        if (TryComp<AccessReaderComponent>(targetDeviceUid, out var reader) && reader.AccessLists.Count > 0)
            return _accessReader.IsAllowed(cardUid, targetDeviceUid, reader);

        var tags = _accessReader.FindAccessTags(cardUid);
        var required = GetEmbeddedComputerAccessRequirements(targetDeviceUid);
        return required.Count == 0 || tags.Any(t => required.Contains(t));
    }

    private bool CanAccFileAuthorizeDevice(AccessCodesVirtualFile accFile, EntityUid targetDeviceUid)
    {
        if (accFile.IsEncrypted)
            return false;

        if (TryComp<AccessReaderComponent>(targetDeviceUid, out var reader) && reader.AccessLists.Count > 0)
            return _accessReader.IsAllowed(accFile.AccessTags, Array.Empty<StationRecordKey>(), targetDeviceUid, reader);

        var required = GetEmbeddedComputerAccessRequirements(targetDeviceUid);
        return required.Count == 0 || accFile.AccessTags.Any(t => required.Contains(t));
    }

    private List<string> GetAvailableAccFilePaths(EntityUid compUid, ref string? selectedPath)
    {
        var paths = _computer.GetAccessibleAccFiles(compUid)
            .Select(x => x.Key)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrEmpty(selectedPath) && paths.Count > 0)
            selectedPath = paths[0];

        return paths;
    }

    private void DispatchPacketToRemoteHost(EntityUid sourceCompUid, EntityUid remoteHostUid, string sinkPortId, ComputerPacket packet, EntityUid? actor)
    {
        if (!EnsureRemoteDeviceConnection(sourceCompUid, remoteHostUid, actor, out _))
            return;

        if (TryComp<EmbeddedComputerHostComponent>(remoteHostUid, out var host))
            _computer.EnsureComputerBoundToHost((remoteHostUid, host), out _);

        if (actor is { Valid: true } act)
            packet.SetReference("Actor", act);

        var sinkPort = new ProtoId<SinkPortPrototype>(sinkPortId);
        _deviceLink.EnsureSourcePort(sourceCompUid, PortComputerCommandSender);
        _deviceLink.EnsureSinkPort(remoteHostUid, sinkPort);
        _computer.LogDeviceLinkPacketTraffic(sourceCompUid, remoteHostUid, sinkPortId, isOutgoing: true, packet.PacketType, packet);
        _deviceLink.InvokeDirect(sourceCompUid, remoteHostUid, sinkPort, packet);
    }

    private void SyncApcTelemetryFromTarget(EntityUid compUid, ApcControlProgramComponent comp, EntityUid targetApcUid, string targetGuid)
    {
        if (!_apcQuery.TryComp(targetApcUid, out var apcComp))
            return;

        var isAuth = IsApcTargetAuthorized(compUid, comp, targetApcUid, targetGuid);
        var pct = 0f;
        var load = 0;
        if (TryComp<PowerNetworkBatteryComponent>(targetApcUid, out var netBat) && netBat.NetworkBattery.Capacity > 0)
        {
            pct = Math.Clamp(netBat.NetworkBattery.CurrentStorage / netBat.NetworkBattery.Capacity * 100f, 0f, 100f);
            load = (int) MathF.Ceiling(netBat.NetworkBattery.CurrentSupply);
        }

        comp.HasTelemetry = true;
        comp.AreaName = MetaData(targetApcUid).EntityName;
        comp.MainBreakerEnabled = apcComp.MainBreakerEnabled;
        comp.BreakerTripped = apcComp.TripFlag;
        comp.Locked = !isAuth;
        comp.ChargePercent = pct;
        comp.LoadWatts = load;
        comp.ExternalPowerState = apcComp.LastExternalState.ToString();
    }

    private void SyncAtmosTelemetryFromTarget(
        EntityUid compUid,
        AtmosControlProgramComponent comp,
        EntityUid targetAlarmUid,
        string targetAlarmGuid,
        string targetApcGuid)
    {
        if (!Exists(targetAlarmUid))
            return;

        if (TryComp<EmbeddedComputerHostComponent>(targetAlarmUid, out var host) &&
            _computer.EnsureComputerBoundToHost((targetAlarmUid, host), out var alarmCompUid) &&
            _computerQuery.TryComp(alarmCompUid, out var alarmComp))
        {
            // Ensure status packet has been emitted to the alarm's embedded program via DeviceLinkSystem
            DispatchPacketToRemoteHost(compUid, targetAlarmUid, "AirAlarmCommandSink", new ComputerPacket("status"), null);

            foreach (var pUid in alarmComp.RunningPrograms)
            {
                if (!TryComp<AtmosControlProgramComponent>(pUid, out var embedded) || ReferenceEquals(embedded, comp))
                    continue;

                comp.HasTelemetry = embedded.HasTelemetry;
                comp.AlarmLevel = embedded.AlarmLevel;
                comp.CurrentMode = embedded.CurrentMode;
                comp.AutoMode = embedded.AutoMode;
                comp.PressureKpa = embedded.PressureKpa;
                comp.TemperatureCelsius = embedded.TemperatureCelsius;
                comp.VentCount = embedded.VentCount;
                comp.ScrubberCount = embedded.ScrubberCount;
                comp.SensorCount = embedded.SensorCount;
                comp.GasSummary = embedded.GasSummary;
                comp.Vents = new List<AtmosVentEntryDto>(embedded.Vents);
                comp.Scrubbers = new List<AtmosScrubberEntryDto>(embedded.Scrubbers);
                comp.Sensors = new List<AtmosSensorEntryDto>(embedded.Sensors);
                break;
            }
        }

        comp.Locked = !IsAtmosTargetAuthorized(compUid, comp, targetAlarmUid, targetAlarmGuid, targetApcGuid);
    }
}
