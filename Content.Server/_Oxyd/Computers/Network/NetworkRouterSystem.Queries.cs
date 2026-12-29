using System.Linq;
using System.Numerics;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Power.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.APC;
using Content.Shared.Lathe;
using Content.Shared.Lock;
using Content.Shared.Mapping;
using Content.Shared.StationRecords;
using Content.Shared.SurveillanceCamera.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Network;

public sealed partial class NetworkRouterSystem
{
    /// <summary>
    /// Queries all reachable devices on the origin computer's active station router that advertise
    /// themselves as discoverable (<see cref="OxydComputerComponent.NetworkDiscoverable"/> or operational Wi-Fi cameras).
    /// Used by both the terminal <c>netprobe</c>/<c>netquery</c> command and the NetNavigator app.
    /// </summary>
    public List<DiscoverableNetworkDeviceDto> QueryDiscoverableDevices(
        EntityUid originCompUid,
        out string routerGuid,
        out string error,
        string? filter = null)
    {
        routerGuid = "OFFLINE";
        error = string.Empty;
        var results = new List<DiscoverableNetworkDeviceDto>();

        var compUid = UnwrapComputerEntity(originCompUid);
        if (!HasActiveNetworkCard(compUid))
        {
            error = "No active network card installed (or network wire severed).";
            return results;
        }

        var router = FindNearestRouter(compUid);
        if (router == null)
        {
            error = "No operational station network router reachable.";
            return results;
        }

        var localGuid = EnsureDeviceGuid(compUid);
        routerGuid = EnsureDeviceGuid(router.Value.Owner);
        if (router.Value.Comp.BlacklistedGuids.Contains(localGuid))
        {
            error = "This device GUID is blacklisted on the station network router.";
            return results;
        }

        RefreshDnsDirectory(router.Value);
        RefreshRouterDevices(router.Value);

        // Build reverse DNS lookup so extra info can display registered DNS aliases cleanly.
        var dnsByGuid = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, targetGuid) in router.Value.Comp.DnsRecords)
        {
            if (!dnsByGuid.TryGetValue(targetGuid, out var list))
            {
                list = new List<string>();
                dnsByGuid[targetGuid] = list;
            }
            if (!list.Contains(alias, StringComparer.OrdinalIgnoreCase))
                list.Add(alias);
        }

        var seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanFilter = (filter ?? string.Empty).Trim();

        bool MatchesFilter(DiscoverableNetworkDeviceDto dto)
        {
            if (string.IsNullOrEmpty(cleanFilter))
                return true;

            return dto.Guid.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase) ||
                   dto.Name.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase) ||
                   dto.DeviceType.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase) ||
                   dto.AuthSummary.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase) ||
                   dto.ExtraInfo.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase);
        }

        // 1) Reachable discoverable OxydComputer devices on the same router (via router device cache)
        foreach (var (targetCompUid, targetComp) in GetReachableDevicesWithComp<OxydComputerComponent>(compUid))
        {
            if (TerminatingOrDeleted(targetCompUid))
                continue;

            if (!targetComp.NetworkDiscoverable)
                continue;

            if (!HasActiveNetworkCard(targetCompUid))
                continue;

            if (!targetComp.IsBooted || targetComp.PowerWireCut || targetComp.NetworkWireCut ||
                (targetComp.RequirePowerToBoot && !targetComp.IsPowered))
            {
                continue;
            }

            if (!CanConnect(router.Value, targetCompUid))
                continue;

            var targetGuid = EnsureDeviceGuid(targetCompUid);
            if (!seenGuids.Add(targetGuid))
                continue;

            var hostUid = targetComp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : (EntityUid?) null;
            var displayName = hostUid != null ? MetaData(hostUid.Value).EntityName : MetaData(targetCompUid).EntityName;
            var deviceType = ClassifyComputerDeviceType(targetCompUid, targetComp, hostUid);
            ResolveDeviceAuthMetadata(targetCompUid, targetComp, hostUid, out var authRequired, out var authSummary);

            var sinkCount = _computer.GetMirroredPorts(targetCompUid).Count(p => !p.IsSource);
            var extras = new List<string>();
            if (targetCompUid == compUid)
                extras.Add("SELF");

            if (hostUid != null && TryComp<DataServerComponent>(hostUid.Value, out var srvComp) && srvComp.ServerProtocols.Count > 0)
                extras.Add($"Services: {string.Join(", ", srvComp.ServerProtocols)}");
            else if (TryComp<DataServerComponent>(targetCompUid, out var directSrv) && directSrv.ServerProtocols.Count > 0)
                extras.Add($"Services: {string.Join(", ", directSrv.ServerProtocols)}");

            if (dnsByGuid.TryGetValue(targetGuid, out var aliases))
            {
                var interestingAliases = aliases
                    .Where(a => !a.Equals(displayName, StringComparison.OrdinalIgnoreCase))
                    .Take(3)
                    .ToList();
                if (interestingAliases.Count > 0)
                    extras.Add($"DNS: {string.Join(", ", interestingAliases)}");
            }

            if (sinkCount > 0)
                extras.Add($"Ports: {sinkCount}");

            if (_computer.IsRemoteControlAllowed(targetCompUid, targetComp))
                extras.Add("SSH");

            var dto = new DiscoverableNetworkDeviceDto(
                targetGuid,
                displayName,
                deviceType,
                authRequired,
                authSummary,
                string.Join(" | ", extras),
                sinkCount,
                isLocal: targetCompUid == compUid);

            if (MatchesFilter(dto))
                results.Add(dto);
        }

        // 2) Reachable operational Surveillance Cameras connected to this router (via router device cache)
        foreach (var (camUid, camComp) in GetReachableDevicesWithComp<SurveillanceCameraComponent>(compUid))
        {
            if (TerminatingOrDeleted(camUid) || !_cameras.IsCameraOperational(camUid, camComp))
                continue;

            var camGuid = _guid.GetGuid(camUid);
            if (string.IsNullOrEmpty(camGuid) || !seenGuids.Add(camGuid))
                continue;

            var camName = _cameras.GetCameraDisplayName(camUid);
            var zone = _cameras.GetCameraZone(camUid);
            var hasMic = TryComp<SurveillanceCameraLogComponent>(camUid, out var logComp) && logComp.HasMicrophoneUpgrade;
            var camExtras = new List<string> { $"Zone: {zone}" };
            if (hasMic)
                camExtras.Add("Mic");

            var camDto = new DiscoverableNetworkDeviceDto(
                camGuid,
                camName,
                "Camera",
                authRequired: true,
                authSummary: "ID",
                extraInfo: string.Join(" | ", camExtras),
                sinkPortCount: 0,
                isLocal: false);

            if (MatchesFilter(camDto))
                results.Add(camDto);
        }

        // Log a lightweight NET/PROBE discovery frame on the router bus.
        var probePkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = localGuid,
            TargetAddress = routerGuid,
            Protocol = "NET/PROBE",
            PayloadSummary = string.IsNullOrEmpty(cleanFilter)
                ? $"Discovery query -> {results.Count} device(s)"
                : $"Discovery query '{cleanFilter}' -> {results.Count} device(s)",
            ByteSize = 96,
            Timestamp = _timing.CurTime
        };
        _bandwidth.StorePacket(compUid, probePkt);
        _bandwidth.LogPacketToSpecificRouter(router.Value, probePkt);

        results.Sort((a, b) =>
        {
            var localCmp = b.IsLocal.CompareTo(a.IsLocal);
            if (localCmp != 0)
                return localCmp;

            var typeCmp = string.Compare(a.DeviceType, b.DeviceType, StringComparison.OrdinalIgnoreCase);
            if (typeCmp != 0)
                return typeCmp;

            var nameCmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return nameCmp != 0 ? nameCmp : string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
        });

        return results;
    }

    public string ClassifyComputerDeviceType(EntityUid compUid, OxydComputerComponent comp, EntityUid? hostUid)
    {
        if (hostUid is { Valid: true } hm)
        {
            if (_routerQuery.HasComp(hm))
                return "Router";
            if (HasComp<DataServerComponent>(hm))
                return "Data Server";
            if (HasComp<ApcComponent>(hm))
                return "APC";
            if (HasComp<AirAlarmComponent>(hm))
                return "Air Alarm";
            if (HasComp<LatheComponent>(hm))
                return "Autolathe";
        }

        if (_routerQuery.HasComp(compUid))
            return "Router";
        if (HasComp<DataServerComponent>(compUid))
            return "Data Server";

        return comp.Template switch
        {
            ComputerTemplate.Pda => "PDA",
            ComputerTemplate.Desktop => "Workstation",
            _ => "Embedded"
        };
    }

    private void ResolveDeviceAuthMetadata(
        EntityUid compUid,
        OxydComputerComponent comp,
        EntityUid? hostUid,
        out bool authRequired,
        out string authSummary)
    {
        if (!_computer.IsRemoteControlAllowed(compUid, comp))
        {
            authRequired = true;
            authSummary = "DISABLED";
            return;
        }

        var isDataServer = TryComp<DataServerComponent>(compUid, out var srvComp) ||
                           (hostUid is { Valid: true } srvHost && TryComp(srvHost, out srvComp));
        if (isDataServer && srvComp != null && !srvComp.AllowRemoteAuth)
        {
            var hasRemoteCred = !string.IsNullOrEmpty(comp.SshPassword) ||
                                !string.IsNullOrEmpty(comp.LockPassword) ||
                                !string.IsNullOrEmpty(comp.LockKeySecret);
            authRequired = true;
            authSummary = hasRemoteCred ? "PASS + ADMIN" : "LOCAL ONLY";
            return;
        }

        var methods = new List<string>();
        var hasPassword = !string.IsNullOrEmpty(comp.LockPassword) || !string.IsNullOrEmpty(comp.SshPassword);
        var hasKey = !string.IsNullOrEmpty(comp.LockKeySecret);
        var hasHostIdLock = hostUid is { Valid: true } hm &&
                            (HasComp<LockComponent>(hm) || HasComp<AccessReaderComponent>(hm));
        var hasSoftIdLock = comp.RequiredAccessTags.Count > 0;

        if (hasPassword)
            methods.Add("AUTH");
        if (hasKey)
            methods.Add("KEY");
        if (hasHostIdLock || hasSoftIdLock)
            methods.Add("ID");
        else if (!hasPassword && !hasKey && comp.RemoteLocked)
            methods.Add("ID");

        if (methods.Count > 0)
        {
            authRequired = true;
            authSummary = string.Join(" / ", methods);
            return;
        }

        authRequired = false;
        authSummary = "OPEN";
    }

    public void RefreshDnsDirectory(Entity<NetworkRouterComponent> router)
    {
        var candidates = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var keyCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void RecordCandidate(string key, string guid)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            keyCase.TryAdd(key, key);
            if (!candidates.TryGetValue(key, out var guids))
            {
                guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                candidates[key] = guids;
            }
            guids.Add(guid);
        }

        foreach (var (sUid, sComp) in GetReachableDevicesWithComp<DataServerComponent>(router.Owner))
        {
            var targetComp = UnwrapComputerEntity(sUid);
            if (!HasActiveNetworkCard(targetComp))
                continue;

            var guid = EnsureDeviceGuid(targetComp);
            var serverName = _dataServer.GetServerDisplayName(sUid);
            RecordCandidate(serverName, guid);
            foreach (var proto in sComp.ServerProtocols)
                RecordCandidate(proto, guid);
        }

        foreach (var (keyLower, displayKey) in keyCase)
        {
            if (router.Comp.RemovedDnsKeys.Contains(keyLower.ToLowerInvariant()))
                continue;

            if (candidates.TryGetValue(keyLower, out var realGuids) && realGuids.Count > 0)
            {
                foreach (var guid in realGuids)
                {
                    SetDnsRecordCaseInsensitive(router.Comp.DnsRecords, displayKey, guid);
                    break;
                }
            }
        }

        SyncSharedDnsAcrossNetwork(router, GetRouterNetwork(router.Owner));
    }

    public EntityUid UnwrapComputerEntity(EntityUid uid)
    {
        if (_hostQuery.TryComp(uid, out var host) && host.ComputerEntity is { } cUid && Exists(cUid))
            return cUid;
        return uid;
    }

    public EntityUid ResolveComputerFromProgram(EntityUid uid)
    {
        if (_programQuery.TryComp(uid, out var prog) && prog.Computer is { } cUid && Exists(cUid))
            return cUid;
        return UnwrapComputerEntity(uid);
    }

    public bool HasActiveNetworkCard(EntityUid uid)
    {
        var compUid = UnwrapComputerEntity(uid);
        if (_computerQuery.TryComp(compUid, out var comp))
        {
            if (comp.NetworkWireCut || (comp.RequirePowerToBoot && !comp.IsPowered))
                return false;

            return _statsQuery.TryComp(compUid, out var stats) && stats.HasNetworkCard && stats.NetworkBandwidthBps > 0;
        }

        if (TryComp<NetworkBandwidthComponent>(compUid, out var bw))
            return bw.MaxBps > 0;

        return false;
    }

    public string EnsureDeviceGuid(EntityUid uid)
    {
        var target = UnwrapComputerEntity(uid);
        return _guid.GetGuid(target);
    }

    public bool TryFindDeviceByGuid(string guid, out EntityUid foundUid)
    {
        foundUid = EntityUid.Invalid;
        if (string.IsNullOrWhiteSpace(guid))
            return false;

        var clean = guid.Trim().ToUpperInvariant();
        if (_guid.TryGetEntityByGuid(clean, out var res) && res.HasValue)
        {
            foundUid = UnwrapComputerEntity(res.Value);
            return true;
        }

        return false;
    }

    public List<Entity<TComp>> GetCachedDevicesForRouterWithComp<TComp>(
        Entity<NetworkRouterComponent> router,
        float maxRange = RouterLookupRange)
        where TComp : IComponent
    {
        var result = new List<Entity<TComp>>();
        if (!Exists(router.Owner) || TerminatingOrDeleted(router.Owner))
            return result;

        var cache = EnsureComp<RouterDeviceCacheComponent>(router.Owner);
        if (!cache.CacheInitialized)
            RebuildRouterDeviceCache(router.Owner);

        var compQuery = GetEntityQuery<TComp>();
        var candidates = cache.CachedDevicesByCompType.TryGetValue(typeof(TComp), out var typedBucket)
            ? typedBucket
            : cache.CachedDevices;

        foreach (var devUid in candidates)
        {
            if (cache.PendingRemovalDevices.Contains(devUid))
                continue;
            if (!Exists(devUid) || TerminatingOrDeleted(devUid))
                continue;
            if (!compQuery.TryComp(devUid, out var comp))
                continue;
            if (!CanConnect(router, devUid))
                continue;

            result.Add((devUid, comp));
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesWithComp<TComp>(EntityUid originUid)
        where TComp : IComponent
    {
        return GetReachableDevicesWithComp<TComp>(originUid, out _);
    }

    public List<Entity<TComp>> GetReachableDevicesWithComp<TComp>(
        EntityUid originUid,
        out Entity<NetworkRouterComponent>? router)
        where TComp : IComponent
    {
        router = FindNearestRouter(originUid);
        if (router == null)
            return new List<Entity<TComp>>();

        var network = GetRouterNetwork(router.Value.Owner);
        if (network == null)
        {
            var fallbackCandidates = GetCachedDevicesForRouterWithComp<TComp>(router.Value, RouterLookupRange);
            var fallbackResult = new List<Entity<TComp>>(fallbackCandidates.Count);
            foreach (var candidate in fallbackCandidates)
            {
                if (CanConnect(router.Value, candidate.Owner))
                    fallbackResult.Add(candidate);
            }

            return fallbackResult;
        }

        var originComp = UnwrapComputerEntity(originUid);
        if (IsDeviceBlacklistedOnRouter(router.Value.Owner, originComp))
            return new List<Entity<TComp>>();

        var compQuery = GetEntityQuery<TComp>();
        var buckets = network.GetBucketsForCompType(typeof(TComp));
        var hasBlacklist = NetworkHasAnyBlacklist(network);
        var seen = new HashSet<EntityUid>();
        var result = new List<Entity<TComp>>();

        for (var i = 0; i < buckets.Count; i++)
        {
            var bucket = buckets[i];
            if (!_routerQuery.TryComp(bucket.RouterUid, out var bucketRouter) ||
                !IsRouterOperational(bucket.RouterUid))
            {
                continue;
            }

            var bucketRouterEnt = (bucket.RouterUid, bucketRouter);

            foreach (var devUid in bucket.Devices)
            {
                if (bucket.Cache.PendingRemovalDevices.Contains(devUid))
                    continue;
                if (seen.Contains(devUid))
                    continue;
                if (!Exists(devUid) || TerminatingOrDeleted(devUid))
                    continue;
                if (!compQuery.TryComp(devUid, out var comp))
                    continue;
                if (bucket.Cache.MobileEndpoints.Contains(devUid) && !IsEntityWithinRouterRange(bucket.RouterUid, devUid))
                    continue;
                if (!CanConnect(bucketRouterEnt, devUid))
                    continue;

                if (hasBlacklist)
                {
                    if (!network.TryFindRoute(
                            router.Value.Owner,
                            bucket.RouterUid,
                            out _,
                            hop => IsRouterOperational(hop) &&
                                   !IsDeviceBlacklistedOnRouter(hop, originComp) &&
                                   !IsDeviceBlacklistedOnRouter(hop, devUid)))
                    {
                        continue;
                    }
                }

                seen.Add(devUid);
                result.Add((devUid, comp));
            }
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesWithComp<TComp>(
        EntityUid originUid,
        NetworkConnectionCredentials credentials)
        where TComp : IComponent
    {
        var all = GetReachableDevicesWithComp<TComp>(originUid);
        var filtered = new List<Entity<TComp>>(all.Count);
        foreach (var dev in all)
        {
            if (HasDeviceAccess(dev.Owner, credentials))
                filtered.Add(dev);
        }

        return filtered;
    }

    public List<EntityUid> GetReachableDevicesByTag(EntityUid originUid, string groupingTag)
    {
        var result = new List<EntityUid>();
        if (string.IsNullOrWhiteSpace(groupingTag))
            return result;

        var router = FindNearestRouter(originUid);
        if (router == null)
            return result;

        var network = GetRouterNetwork(router.Value.Owner);
        if (network == null)
        {
            var cache = EnsureComp<RouterDeviceCacheComponent>(router.Value.Owner);
            if (!cache.CacheInitialized)
                RebuildRouterDeviceCache(router.Value.Owner);

            if (!cache.CachedDevicesByTag.TryGetValue(groupingTag, out var tagged))
                return result;

            foreach (var devUid in tagged)
            {
                if (cache.PendingRemovalDevices.Contains(devUid) || !Exists(devUid) || TerminatingOrDeleted(devUid))
                    continue;
                if (cache.MobileEndpoints.Contains(devUid) && !IsEntityWithinRouterRange(router.Value.Owner, devUid))
                    continue;
                if (!CanConnect(router.Value, devUid))
                    continue;

                result.Add(devUid);
            }

            return result;
        }

        var originComp = UnwrapComputerEntity(originUid);
        if (IsDeviceBlacklistedOnRouter(router.Value.Owner, originComp))
            return result;

        var hasBlacklist = NetworkHasAnyBlacklist(network);
        var seen = new HashSet<EntityUid>();

        for (var i = 0; i < network.TagBuckets.Count; i++)
        {
            var bucket = network.TagBuckets[i];
            if (!bucket.DevicesByTag.TryGetValue(groupingTag, out var tagged))
                continue;
            if (!_routerQuery.TryComp(bucket.RouterUid, out var bucketRouter) ||
                !IsRouterOperational(bucket.RouterUid))
            {
                continue;
            }

            var bucketRouterEnt = (bucket.RouterUid, bucketRouter);

            foreach (var devUid in tagged)
            {
                if (bucket.Cache.PendingRemovalDevices.Contains(devUid) || seen.Contains(devUid))
                    continue;
                if (!Exists(devUid) || TerminatingOrDeleted(devUid))
                    continue;
                if (bucket.Cache.MobileEndpoints.Contains(devUid) && !IsEntityWithinRouterRange(bucket.RouterUid, devUid))
                    continue;
                if (!CanConnect(bucketRouterEnt, devUid))
                    continue;

                if (hasBlacklist)
                {
                    if (!network.TryFindRoute(
                            router.Value.Owner,
                            bucket.RouterUid,
                            out _,
                            hop => IsRouterOperational(hop) &&
                                   !IsDeviceBlacklistedOnRouter(hop, originComp) &&
                                   !IsDeviceBlacklistedOnRouter(hop, devUid)))
                    {
                        continue;
                    }
                }

                seen.Add(devUid);
                result.Add(devUid);
            }
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(EntityUid originUid, string groupingTag)
        where TComp : IComponent
    {
        var result = new List<Entity<TComp>>();
        foreach (var devUid in GetReachableDevicesByTag(originUid, groupingTag))
        {
            if (TryComp<TComp>(devUid, out var comp))
                result.Add((devUid, comp));
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(
        EntityUid originUid,
        string groupingTag,
        NetworkConnectionCredentials credentials)
        where TComp : IComponent
    {
        var result = new List<Entity<TComp>>();
        foreach (var devUid in GetReachableDevicesByTag(originUid, groupingTag))
        {
            if (TryComp<TComp>(devUid, out var comp) && HasDeviceAccess(devUid, credentials))
                result.Add((devUid, comp));
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(
        EntityUid originUid,
        string groupingTag,
        AccessCodesVirtualFile accessFile)
        where TComp : IComponent
    {
        return GetReachableDevicesByTagWithComp<TComp>(originUid, groupingTag, new NetworkConnectionCredentials { AccessFile = accessFile });
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(
        EntityUid originUid,
        string groupingTag,
        EntityUid idCardUid)
        where TComp : IComponent
    {
        return GetReachableDevicesByTagWithComp<TComp>(originUid, groupingTag, new NetworkConnectionCredentials { IdCardUid = idCardUid });
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(
        EntityUid originUid,
        string groupingTag,
        IReadOnlyCollection<ProtoId<AccessLevelPrototype>> accessTags)
        where TComp : IComponent
    {
        return GetReachableDevicesByTagWithComp<TComp>(originUid, groupingTag, new NetworkConnectionCredentials { AccessTags = accessTags });
    }

    public bool HasDeviceAccess(EntityUid deviceUid, NetworkConnectionCredentials credentials)
    {
        if (!Exists(deviceUid) || TerminatingOrDeleted(deviceUid))
            return false;

        var heldTags = CollectCredentialTags(credentials);
        if (credentials.IncludeSystemAdmin && heldTags.Contains(SystemAdminAccess))
            return true;

        var compUid = UnwrapComputerEntity(deviceUid);
        if (_computerQuery.TryComp(compUid, out var targetComp) && targetComp.RequiredAccessTags.Count > 0)
        {
            if (targetComp.RequiredAccessTags.Any(t => heldTags.Contains(t)))
                return true;
        }

        if (_netDeviceQuery.TryComp(deviceUid, out var netDev) && netDev.RequiredAccess.Count > 0)
        {
            return netDev.RequiredAccess.Any(t => heldTags.Contains(t));
        }

        if (_accessReaderQuery.TryComp(deviceUid, out var reader) && reader.AccessLists.Count > 0)
        {
            if (credentials.IdCardUid is { Valid: true } cardUid && Exists(cardUid) &&
                _accessReader.IsAllowed(cardUid, deviceUid, reader))
            {
                return true;
            }

            return _accessReader.IsAllowed(heldTags, Array.Empty<StationRecordKey>(), deviceUid, reader);
        }

        if (_computerQuery.TryComp(compUid, out var cComp) && cComp.RequiredAccessTags.Count > 0)
            return false;

        return true;
    }

    private HashSet<ProtoId<AccessLevelPrototype>> CollectCredentialTags(NetworkConnectionCredentials credentials)
    {
        var tags = new HashSet<ProtoId<AccessLevelPrototype>>();

        if (credentials.AccessTags != null)
        {
            foreach (var tag in credentials.AccessTags)
                tags.Add(tag);
        }

        if (credentials.AccessFile is { IsEncrypted: false } accFile)
        {
            foreach (var tag in accFile.AccessTags)
                tags.Add(tag);
        }

        if (credentials.IdCardUid is { Valid: true } cardUid && Exists(cardUid))
        {
            foreach (var tag in _accessReader.FindAccessTags(cardUid))
                tags.Add(tag);
        }

        return tags;
    }

    private List<Entity<ComputerNetworkCardComponent>> GetInstalledNetworkCards(EntityUid compUid)
    {
        var cards = new List<Entity<ComputerNetworkCardComponent>>();
        if (!Exists(compUid) || !TryComp<ContainerManagerComponent>(compUid, out var manager))
            return cards;

        foreach (var container in manager.Containers.Values)
        {
            foreach (var ent in container.ContainedEntities)
            {
                if (_nicQuery.TryComp(ent, out var nic))
                    cards.Add((ent, nic));
            }
        }

        return cards;
    }

    private bool IsConnectionTypeAllowed(EntityUid endpointUid, NetworkConnectionType connectionType, bool outbound)
    {
        var compUid = UnwrapComputerEntity(endpointUid);
        if (_computerQuery.HasComp(compUid))
        {
            var cards = GetInstalledNetworkCards(compUid);
            if (cards.Count > 0)
            {
                var anyAllowed = false;
                foreach (var card in cards)
                {
                    var policy = outbound ? card.Comp.AllowedOutboundConnections : card.Comp.AllowedInboundConnections;
                    if (policy.Count == 0 || policy.Contains(connectionType))
                    {
                        anyAllowed = true;
                        break;
                    }
                }

                if (!anyAllowed)
                    return false;
            }
        }

        if (_netDeviceQuery.TryComp(endpointUid, out var netDev))
        {
            var policy = outbound ? netDev.AllowedOutboundConnections : netDev.AllowedInboundConnections;
            if (policy.Count > 0 && !policy.Contains(connectionType))
                return false;
        }

        return true;
    }

    public Entity<NetworkRouterComponent>? FindNearestRouter(EntityUid origin)
    {
        var carrier = GetCarrierEntity(origin);
        var originCoords = _transform.GetMapCoordinates(carrier);
        Entity<NetworkRouterComponent>? best = null;
        var bestDist = float.MaxValue;

        if (originCoords.MapId != MapId.Nullspace)
        {
            var compUid = UnwrapComputerEntity(origin);
            _computerQuery.TryComp(compUid, out var oxyd);

            foreach (var rEnt in GetRoutersCoveringEntity(origin))
            {
                if (IsDeviceBlacklistedOnRouter(rEnt.Owner, origin))
                    continue;

                if (oxyd != null && !CanRouterAcceptCredentials(rEnt, oxyd))
                    continue;

                var dist = (_transform.GetMapCoordinates(rEnt.Owner).Position - originCoords.Position).LengthSquared();
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = rEnt;
                }
            }
        }

        return best;
    }

    private Entity<NetworkRouterComponent>? FindActiveRouter(EntityUid origin)
    {
        if (TryComp<OxydComputerComponent>(origin, out var oxyd) && oxyd.HostMachine is { } hm && TryComp<NetworkRouterComponent>(hm, out var hmRouter))
            return (hm, hmRouter);

        return FindNearestRouter(origin);
    }

    public bool IsRouterOperational(EntityUid routerHostOrComp)
    {
        if (_routerQuery.TryComp(routerHostOrComp, out var rComp))
        {
            if (_mobileRouterQuery.TryComp(routerHostOrComp, out var mobileComp))
                return IsRouterOperational((routerHostOrComp, mobileComp, rComp));

            if (_crossGridRouterQuery.TryComp(routerHostOrComp, out var crossGridComp))
                return IsRouterOperational((routerHostOrComp, crossGridComp, rComp));

            if (_staticRouterQuery.TryComp(routerHostOrComp, out var staticComp))
                return IsRouterOperational((routerHostOrComp, staticComp, rComp));

            if (!_xformQuery.TryComp(routerHostOrComp, out var fallbackXform) ||
                !fallbackXform.Anchored ||
                fallbackXform.GridUid is not { Valid: true })
            {
                return false;
            }
        }

        return IsRouterHardwareOperational(routerHostOrComp);
    }

    public bool IsRouterOperational(Entity<StaticRouterComponent, NetworkRouterComponent> ent)
    {
        if (!_xformQuery.TryComp(ent.Owner, out var rXform) ||
            !rXform.Anchored ||
            rXform.GridUid is not { Valid: true })
        {
            return false;
        }

        return IsRouterHardwareOperational(ent.Owner);
    }

    public bool IsRouterOperational(Entity<CrossGridRouterComponent, NetworkRouterComponent> ent)
    {
        if (!_xformQuery.TryComp(ent.Owner, out var rXform) || !rXform.Anchored)
            return false;

        return IsRouterHardwareOperational(ent.Owner);
    }

    public bool IsRouterOperational(Entity<MobileRouterComponent, NetworkRouterComponent> ent)
    {
        return IsRouterHardwareOperational(ent.Owner);
    }

    private bool IsRouterHardwareOperational(EntityUid routerHostOrComp)
    {
        if (_powerQuery.TryComp(routerHostOrComp, out var apc) && !apc.Powered)
            return false;

        var routerComp = UnwrapComputerEntity(routerHostOrComp);
        if (_computerQuery.TryComp(routerComp, out var comp))
        {
            if (comp.NetworkWireCut || comp.PowerWireCut || comp.NetworkDisconnected)
                return false;

            if (_statsQuery.TryComp(routerComp, out var stats) && !stats.HasNetworkCard)
                return false;
        }

        return true;
    }

    public bool IsNetworkConnected(EntityUid uid)
    {
        var compUid = UnwrapComputerEntity(uid);
        if (!HasActiveNetworkCard(compUid))
            return false;

        if (!TryGetAnyReachableRouter(compUid, out var router))
            return false;

        var guid = EnsureDeviceGuid(compUid);
        if (router.Comp.BlacklistedGuids.Contains(guid))
            return false;

        RegisterDeviceOnRouter(router, guid);
        return true;
    }

    public bool IsGuidBlacklisted(EntityUid contextUid, string guid)
    {
        var router = FindNearestRouter(contextUid);
        return router != null && router.Value.Comp.BlacklistedGuids.Contains(guid.Trim().ToUpperInvariant());
    }

    public bool IsUniqueNetworkService(string serviceId)
    {
        if (string.IsNullOrWhiteSpace(serviceId))
            return false;

        if (_proto.TryIndex<ServerServicePrototype>(serviceId, out var svcProto))
            return svcProto.UniqueInNetwork;

        foreach (var proto in _proto.EnumeratePrototypes<ServerServicePrototype>())
        {
            if (string.Equals(proto.ID, serviceId, StringComparison.OrdinalIgnoreCase))
                return proto.UniqueInNetwork;
        }

        return false;
    }

    public bool HasOtherServerWithServiceOnNetwork(EntityUid serverUid, string serviceId, out EntityUid existingServerUid)
    {
        existingServerUid = EntityUid.Invalid;
        if (string.IsNullOrWhiteSpace(serviceId))
            return false;

        var selfComp = UnwrapComputerEntity(serverUid);
        foreach (var (uid, _) in GetReachableDevicesByTagWithComp<DataServerComponent>(serverUid, serviceId))
        {
            if (uid == serverUid || UnwrapComputerEntity(uid) == selfComp)
                continue;

            if (TerminatingOrDeleted(uid))
                continue;

            existingServerUid = uid;
            return true;
        }

        return false;
    }

    private static bool TryGetDnsRecordCaseInsensitive(Dictionary<string, string> records, string key, out string value)
    {
        if (records.TryGetValue(key, out value!))
            return true;

        foreach (var (k, v) in records)
        {
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static void SetDnsRecordCaseInsensitive(Dictionary<string, string> records, string key, string value)
    {
        RemoveDnsRecordCaseInsensitive(records, key);
        records[key] = value;
    }

    private static void RemoveDnsRecordCaseInsensitive(Dictionary<string, string> records, string key)
    {
        if (records.Remove(key))
            return;

        string? matched = null;
        foreach (var existingKey in records.Keys)
        {
            if (existingKey.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                matched = existingKey;
                break;
            }
        }

        if (matched != null)
            records.Remove(matched);
    }

    private bool IsDnsKeyRemovedInNetwork(Entity<NetworkRouterComponent> originRouter, RouterNetwork? network, string loweredKey)
    {
        if (network == null)
            return originRouter.Comp.RemovedDnsKeys.Contains(loweredKey);

        foreach (var rUid in network.Routers)
        {
            if (_routerQuery.TryComp(rUid, out var rComp) && rComp.RemovedDnsKeys.Contains(loweredKey))
                return true;
        }

        return false;
    }

    private bool HasDnsMappingConflictInNetwork(
        Entity<NetworkRouterComponent> router,
        string dnsKey,
        string targetGuid,
        out string conflictGuid)
    {
        conflictGuid = string.Empty;
        var network = GetRouterNetwork(router.Owner);

        if (network != null)
        {
            foreach (var rUid in network.Routers)
            {
                if (_routerQuery.TryComp(rUid, out var rComp) &&
                    TryGetDnsRecordCaseInsensitive(rComp.DnsRecords, dnsKey, out var existingGuid) &&
                    !string.Equals(existingGuid, targetGuid, StringComparison.OrdinalIgnoreCase))
                {
                    conflictGuid = existingGuid;
                    return true;
                }
            }
        }
        else if (TryGetDnsRecordCaseInsensitive(router.Comp.DnsRecords, dnsKey, out var existingGuid) &&
                 !string.Equals(existingGuid, targetGuid, StringComparison.OrdinalIgnoreCase))
        {
            conflictGuid = existingGuid;
            return true;
        }

        foreach (var (srvUid, _) in GetReachableDevicesByTagWithComp<DataServerComponent>(router.Owner, dnsKey))
        {
            if (TerminatingOrDeleted(srvUid))
                continue;

            var srvGuid = EnsureDeviceGuid(UnwrapComputerEntity(srvUid));
            if (!string.Equals(srvGuid, targetGuid, StringComparison.OrdinalIgnoreCase))
            {
                conflictGuid = srvGuid;
                return true;
            }
        }

        return false;
    }

    private void SyncMergedDnsRecordsOnNetwork(RouterNetwork network)
    {
        if (network.Routers.Count <= 1)
            return;

        var mergedRemoved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mergedRecords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rUid in network.Routers)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                continue;

            foreach (var rmKey in rComp.RemovedDnsKeys)
                mergedRemoved.Add(rmKey.ToLowerInvariant());
        }

        foreach (var rUid in network.Routers)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                continue;

            foreach (var (k, v) in rComp.DnsRecords)
            {
                if (mergedRemoved.Contains(k.ToLowerInvariant()))
                    continue;

                mergedRecords.TryAdd(k, v);
            }
        }

        foreach (var rUid in network.Routers)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                continue;

            rComp.RemovedDnsKeys.Clear();
            foreach (var rmKey in mergedRemoved)
                rComp.RemovedDnsKeys.Add(rmKey);

            rComp.DnsRecords.Clear();
            foreach (var (k, v) in mergedRecords)
                rComp.DnsRecords[k] = v;

        }
    }

    private void SyncSharedDnsAcrossNetwork(Entity<NetworkRouterComponent> sourceRouter, RouterNetwork? network)
    {
        if (network == null || network.Routers.Count <= 1)
            return;

        foreach (var rUid in network.Routers)
        {
            if (rUid == sourceRouter.Owner || !_routerQuery.TryComp(rUid, out var rComp))
                continue;

            rComp.RemovedDnsKeys.Clear();
            foreach (var rmKey in sourceRouter.Comp.RemovedDnsKeys)
                rComp.RemovedDnsKeys.Add(rmKey);

            rComp.DnsRecords.Clear();
            foreach (var (k, v) in sourceRouter.Comp.DnsRecords)
                rComp.DnsRecords[k] = v;

        }
    }

    public string? ResolveDns(EntityUid origin, string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return null;

        if (!_routerQuery.HasComp(origin) && !HasActiveNetworkCard(origin))
            return null;

        var router = FindNearestRouter(origin);
        if (router == null)
            return null;

        var trimmed = serviceName.Trim();
        var lowered = trimmed.ToLowerInvariant();
        var network = GetRouterNetwork(router.Value.Owner);

        if (IsDnsKeyRemovedInNetwork(router.Value, network, lowered))
            return null;

        // Check explicit DnsRecords on the router (and synced network) first.
        if (router.Value.Comp.DnsRecords.TryGetValue(lowered, out var explicitGuid) &&
            !string.IsNullOrWhiteSpace(explicitGuid) &&
            TryFindDeviceByGuid(explicitGuid, out var explicitDev) &&
            CanConnect(origin, explicitDev, out _, out _, out _))
        {
            return explicitGuid;
        }

        // Tag-based lookup across the current network (RouterNetwork.TagBuckets).
        foreach (var devUid in GetReachableDevicesByTag(origin, trimmed))
        {
            return EnsureDeviceGuid(UnwrapComputerEntity(devUid));
        }

        return null;
    }

    public void RegisterDeviceOnRouter(Entity<NetworkRouterComponent> router, string guid)
    {
        var clean = guid.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(clean) && !router.Comp.ConnectedDevices.Contains(clean))
        {
            router.Comp.ConnectedDevices.Add(clean);
        }
    }

    public void RefreshRouterDevices(Entity<NetworkRouterComponent> router)
    {
        router.Comp.ConnectedDevices.Clear();

        void TryRegisterEndpoint(EntityUid epCompUid)
        {
            if (!Exists(epCompUid) || TerminatingOrDeleted(epCompUid) || !HasActiveNetworkCard(epCompUid))
                return;

            var guid = EnsureDeviceGuid(epCompUid);
            if (!router.Comp.ConnectedDevices.Contains(guid))
                router.Comp.ConnectedDevices.Add(guid);
        }

        if (_regRouterQuery.TryComp(router.Owner, out var reg))
        {
            foreach (var (gridUid, chunkIdx) in reg.Chunks)
            {
                if (!_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) ||
                    !_netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
                {
                    continue;
                }

                foreach (var epUid in netChunk.StaticDevices)
                {
                    if (_computerQuery.HasComp(epUid))
                        TryRegisterEndpoint(epUid);
                }
            }
        }

        if (_routerCacheQuery.TryComp(router.Owner, out var cache) && cache.MobileEndpoints.Count > 0)
        {
            foreach (var mobileCompUid in cache.MobileEndpoints)
            {
                if (_computerQuery.HasComp(mobileCompUid))
                    TryRegisterEndpoint(mobileCompUid);
            }
        }

        foreach (var (sUid, _) in GetReachableDevicesWithComp<DataServerComponent>(router.Owner))
        {
            var sComp = UnwrapComputerEntity(sUid);
            if (!HasActiveNetworkCard(sComp))
                continue;

            var guid = EnsureDeviceGuid(sComp);
            if (!router.Comp.ConnectedDevices.Contains(guid))
                router.Comp.ConnectedDevices.Add(guid);
        }
    }

    /// <summary>
    /// Populates mapping router overlay data (routers, peer links, and predicted device-to-router
    /// connections) for <paramref name="mapId"/>, including paused/uninitialized mapping grids.
    /// </summary>
    public void PopulateMappingRouterOverlayData(MapId mapId, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        var seenNetworks = new HashSet<int>();
        var seenRouters = new HashSet<EntityUid>();
        var seenLinks = new HashSet<(EntityUid, EntityUid)>();
        var routersOnMap = new List<(EntityUid Uid, NetworkRouterComponent Comp, MappingRouterNodeData Node, EntityUid? GridUid, bool IsCrossGrid, bool IsMobile)>();

        void AddRouter(EntityUid routerUid, NetworkRouterComponent rComp, TransformComponent xform, int topologyNetId, int cachedDevices)
        {
            var worldPos = _transform.GetWorldPosition(xform);
            var range = GetRouterRange(routerUid, rComp);
            var label = !string.IsNullOrWhiteSpace(rComp.NetworkId)
                ? rComp.NetworkId
                : (MetaData(routerUid).EntityName);

            var node = new MappingRouterNodeData
            {
                RouterEntity = GetNetEntity(routerUid),
                NetworkId = topologyNetId,
                Label = label,
                DeviceGuid = EnsureDeviceGuid(routerUid),
                RouterSsid = rComp.NetworkId,
                RouterPassword = rComp.NetworkPassword,
                WorldPosition = worldPos,
                Range = range,
                Operational = IsRouterOperational(routerUid),
                CachedDeviceCount = cachedDevices,
            };

            snapshot.Routers.Add(node);
            routersOnMap.Add((
                routerUid,
                rComp,
                node,
                xform.GridUid,
                _crossGridRouterQuery.HasComp(routerUid),
                _mobileRouterQuery.HasComp(routerUid)));
        }

        // 1. Pull connected RouterNetwork topologies
        foreach (var net in GetAllRouterNetworks())
        {
            var hasRouterOnMap = false;

            foreach (var routerUid in net.Routers)
            {
                if (!_xformQuery.TryComp(routerUid, out var xform) || xform.MapID != mapId)
                    continue;

                if (!_routerQuery.TryComp(routerUid, out var rComp))
                    continue;

                hasRouterOnMap = true;
                seenRouters.Add(routerUid);

                var cachedDevices = net.RouterCaches.TryGetValue(routerUid, out var cache)
                    ? cache.CachedDevices.Count
                    : 0;

                AddRouter(routerUid, rComp, xform, net.NetworkId, cachedDevices);

                if (!net.Adjacency.TryGetValue(routerUid, out var peers))
                    continue;

                var worldPos = _transform.GetWorldPosition(xform);
                foreach (var peerUid in peers)
                {
                    if (!_xformQuery.TryComp(peerUid, out var peerXform) || peerXform.MapID != mapId)
                        continue;

                    var edge = routerUid.Id < peerUid.Id ? (routerUid, peerUid) : (peerUid, routerUid);
                    if (!seenLinks.Add(edge))
                        continue;

                    snapshot.RouterLinks.Add(new MappingRouterLinkData
                    {
                        NetworkId = net.NetworkId,
                        FromWorld = worldPos,
                        ToWorld = _transform.GetWorldPosition(peerXform),
                    });
                }
            }

            if (hasRouterOnMap)
                seenNetworks.Add(net.NetworkId);
        }

        // 2. Include paused / non-operational / standalone routers on this map via AllEntityQuery
        var routerQuery = AllEntityQuery<NetworkRouterComponent, TransformComponent>();
        while (routerQuery.MoveNext(out var routerUid, out var rComp, out var xform))
        {
            if (xform.MapID != mapId || !seenRouters.Add(routerUid))
                continue;

            AddRouter(routerUid, rComp, xform, topologyNetId: 0, cachedDevices: 0);
        }

        snapshot.TotalRouterNetworks = seenNetworks.Count;

        // 3. Predict which router each networked device on this map would connect to
        var seenCarriers = new HashSet<EntityUid>();

        void EvaluateDevice(EntityUid carrierUid, EntityUid? compUid, OxydComputerComponent? oxyd, string deviceKind)
        {
            if (seenRouters.Contains(carrierUid) || !seenCarriers.Add(carrierUid))
                return;

            if (!_xformQuery.TryComp(carrierUid, out var xform) || xform.MapID != mapId)
                return;

            var devicePos = _transform.GetWorldPosition(xform);
            var deviceGrid = xform.GridUid;
            var carrierGuid = _guid.GetGuid(carrierUid);
            var compGuid = compUid != null && compUid.Value != carrierUid ? _guid.GetGuid(compUid.Value) : string.Empty;

            int bestIdx = -1;
            var bestDistSq = float.MaxValue;

            for (var i = 0; i < routersOnMap.Count; i++)
            {
                var r = routersOnMap[i];

                if (!r.IsCrossGrid && !r.IsMobile)
                {
                    if (deviceGrid is not { Valid: true } || r.GridUid != deviceGrid)
                        continue;
                }

                var distSq = (r.Node.WorldPosition - devicePos).LengthSquared();
                if (distSq > r.Node.Range * r.Node.Range)
                    continue;

                if ((!string.IsNullOrEmpty(carrierGuid) && r.Comp.BlacklistedGuids.Contains(carrierGuid)) ||
                    (!string.IsNullOrEmpty(compGuid) && r.Comp.BlacklistedGuids.Contains(compGuid)))
                {
                    continue;
                }

                if (oxyd != null && !CanRouterAcceptCredentials((r.Uid, r.Comp), oxyd))
                    continue;

                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIdx = i;
                }
            }

            var name = MetaData(carrierUid).EntityName;
            if (bestIdx >= 0)
            {
                var matched = routersOnMap[bestIdx];
                matched.Node.PredictedDeviceCount++;
                snapshot.RouterDeviceLinks.Add(new MappingRouterDeviceLinkData
                {
                    RouterEntity = matched.Node.RouterEntity,
                    NetworkId = matched.Node.NetworkId,
                    DeviceName = name,
                    DeviceKind = deviceKind,
                    DeviceWorldPosition = devicePos,
                    RouterWorldPosition = matched.Node.WorldPosition,
                    HasRouter = true,
                });
            }
            else
            {
                snapshot.RouterDeviceLinks.Add(new MappingRouterDeviceLinkData
                {
                    RouterEntity = NetEntity.Invalid,
                    NetworkId = 0,
                    DeviceName = name,
                    DeviceKind = deviceKind,
                    DeviceWorldPosition = devicePos,
                    RouterWorldPosition = devicePos,
                    HasRouter = false,
                });
            }
        }

        // 3a. Computers (standalone and embedded)
        var compQuery = AllEntityQuery<OxydComputerComponent>();
        while (compQuery.MoveNext(out var cUid, out var cComp))
        {
            var hostUid = cComp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : (EntityUid?) null;
            var carrier = hostUid ?? cUid;
            var kind = ClassifyComputerDeviceType(cUid, cComp, hostUid);
            EvaluateDevice(carrier, cUid, cComp, kind);
        }

        // 3b. Embedded computer hosts whose internal computer entity may not be initialized yet on paused maps
        var hostQuery = AllEntityQuery<EmbeddedComputerHostComponent>();
        while (hostQuery.MoveNext(out var hUid, out var hComp))
        {
            if (hComp.ComputerEntity is { Valid: true } cUid && _computerQuery.TryComp(cUid, out var cComp))
            {
                var kind = ClassifyComputerDeviceType(cUid, cComp, hUid);
                EvaluateDevice(hUid, cUid, cComp, kind);
            }
            else
            {
                EvaluateDevice(hUid, null, null, "Embedded Host");
            }
        }

        // 3c. Surveillance cameras
        var camQuery = AllEntityQuery<SurveillanceCameraComponent>();
        while (camQuery.MoveNext(out var camUid, out _))
        {
            EvaluateDevice(camUid, null, null, "Camera");
        }

        // 3d. Standalone Oxyd network devices
        var netDevQuery = AllEntityQuery<OxydNetworkDeviceComponent>();
        while (netDevQuery.MoveNext(out var devUid, out _))
        {
            EvaluateDevice(devUid, null, null, "Network Device");
        }
    }
}
