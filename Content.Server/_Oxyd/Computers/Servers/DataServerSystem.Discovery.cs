using System.Diagnostics.CodeAnalysis;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Servers;

namespace Content.Server._Oxyd.Computers.Servers;

public sealed partial class DataServerSystem
{
    private bool HasOperationalGpsHardware(EntityUid compUid)
    {
        if (_computerQuery.TryComp(compUid, out var comp) &&
            (!comp.IsBooted || comp.NetworkWireCut || comp.PowerWireCut || comp.NetworkDisconnected))
        {
            return false;
        }

        return _statsQuery.TryComp(compUid, out var stats) && stats.IsBooted && stats.HasModuleSink(ComputerDevicePorts.SinkModuleGps);
    }

    /// <summary>
    /// Checks whether an operational GPS service (<c>GpsService</c>) with an installed
    /// <see cref="ComputerGpsModuleComponent"/> is available locally or reachable on the network.
    /// </summary>
    public bool IsGpsServiceAvailable(EntityUid originCompUid, out string error)
    {
        return TryFindAvailableGpsServer(originCompUid, out _, out error);
    }

    /// <summary>
    /// Resolves an operational GPS service (<c>GpsService</c>) host (local or remote on the network)
    /// that has required apps and operational GPS telemetry hardware.
    /// </summary>
    public bool TryFindAvailableGpsServer(EntityUid originCompUid, out EntityUid serverUid, out string error)
    {
        serverUid = EntityUid.Invalid;
        error = string.Empty;

        if (TryGetDataServer(originCompUid, out var selfDs) &&
            selfDs.Comp.ServerProtocols.Contains(GpsServiceId))
        {
            var selfCompUid = _router.UnwrapComputerEntity(selfDs.Owner);
            _fileSystem.TryFindFileSystem(selfDs.Owner, out _, out var selfFs);
            if (!HasRequiredAppsForService(selfFs, GpsServiceId))
            {
                error = $"Service '{GpsServiceId}' on {GetServerDisplayName(selfDs.Owner)} is missing required application(s).";
                return false;
            }

            if (!HasOperationalGpsHardware(selfCompUid))
            {
                error = $"GPS service on {GetServerDisplayName(selfDs.Owner)} is missing required GPS telemetry hardware.";
                return false;
            }

            serverUid = selfDs.Owner;
            return true;
        }

        if (!_router.HasActiveNetworkCard(originCompUid))
        {
            error = "No active network card installed.";
            return false;
        }

        var originGuid = _router.EnsureDeviceGuid(originCompUid);
        if (_router.IsGuidBlacklisted(originCompUid, originGuid))
        {
            error = "Station network router unreachable or blacklisted.";
            return false;
        }

        if (!_router.IsNetworkConnected(originCompUid))
        {
            error = "Network offline or router unreachable.";
            return false;
        }

        var resolvedGuid = _router.ResolveDns(originCompUid, GpsServiceId);
        if (string.IsNullOrEmpty(resolvedGuid))
        {
            error = $"DNS record for '{GpsServiceId}' not found on router.";
            return false;
        }

        if (_router.IsGuidBlacklisted(originCompUid, resolvedGuid))
        {
            error = $"GPS server [{resolvedGuid}] is blacklisted on router.";
            return false;
        }

        Entity<DataServerComponent>? matchedServer = null;
        foreach (var (uid, srvComp) in _router.GetReachableDevicesByTagWithComp<DataServerComponent>(originCompUid, GpsServiceId))
        {
            var compUid = _router.UnwrapComputerEntity(uid);
            if (string.Equals(_router.EnsureDeviceGuid(compUid), resolvedGuid, StringComparison.OrdinalIgnoreCase))
            {
                matchedServer = (uid, srvComp);
                break;
            }
        }

        if (matchedServer is not { } srvEnt)
        {
            error = $"GPS server [{resolvedGuid}] with '{GpsServiceId}' service not reachable.";
            return false;
        }

        var cUid = _router.UnwrapComputerEntity(srvEnt.Owner);
        if (!_router.IsRouterOperational(srvEnt.Owner) || !_router.HasActiveNetworkCard(cUid))
        {
            error = $"GPS server {GetServerDisplayName(srvEnt.Owner)} is offline.";
            return false;
        }

        if (!_router.CanConnect(originCompUid, cUid, out _, out _, out var connErr))
        {
            error = $"GPS server {GetServerDisplayName(srvEnt.Owner)} unreachable ({connErr}).";
            return false;
        }

        _fileSystem.TryFindFileSystem(srvEnt.Owner, out _, out var fsComp);
        if (!HasRequiredAppsForService(fsComp, GpsServiceId))
        {
            error = $"Service '{GpsServiceId}' on {GetServerDisplayName(srvEnt.Owner)} is missing required application(s).";
            return false;
        }

        if (!HasOperationalGpsHardware(cUid))
        {
            error = $"GPS service on {GetServerDisplayName(srvEnt.Owner)} is missing required GPS telemetry hardware.";
            return false;
        }

        serverUid = srvEnt.Owner;
        return true;
    }

    public readonly record struct RepositoryServerInfo(
        EntityUid ServerUid,
        EntityUid ServerCompUid,
        EntityUid ServerDriveUid,
        FileSystemComponent ServerFs,
        string Guid,
        string Name);

    public List<RepositoryServerInfo> GetOnlineRepositoryServers(
        EntityUid originCompUid,
        out string error)
    {
        error = string.Empty;
        var servers = new List<RepositoryServerInfo>();

        if (!_router.HasActiveNetworkCard(originCompUid))
        {
            error = "No active network card installed.";
            return servers;
        }

        var originGuid = _router.EnsureDeviceGuid(originCompUid);
        if (_router.IsGuidBlacklisted(originCompUid, originGuid))
        {
            error = "Station network router unreachable or blacklisted.";
            return servers;
        }

        if (_router.IsNetworkConnected(originCompUid))
        {
            var downloadServiceId = ServerProtocol.DownloadService.ToProtocolId();
            foreach (var (uid, srvComp) in _router.GetReachableDevicesByTagWithComp<DataServerComponent>(originCompUid, downloadServiceId))
            {
                var cUid = _router.UnwrapComputerEntity(uid);
                if (cUid == originCompUid)
                    continue;

                if (_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp) &&
                    HasRequiredAppsForService(fsComp, downloadServiceId))
                {
                    var srvGuid = _router.EnsureDeviceGuid(cUid);
                    var srvName = GetServerDisplayName(uid);
                    servers.Add(new RepositoryServerInfo(uid, cUid, dUid.Value, fsComp, srvGuid, srvName));
                }
            }
        }
        else
        {
            error = "Station network router unreachable or blacklisted.";
            return servers;
        }

        servers.Sort((a, b) =>
        {
            var cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
        });

        if (servers.Count > 0)
            return servers;

        error = "No online Data Server reachable on station network.";
        return servers;
    }

    public bool TryGetOnlineRepositoryServer(
        EntityUid originCompUid,
        string? preferredServerGuid,
        out EntityUid serverUid,
        out EntityUid serverCompUid,
        [NotNullWhen(true)] out EntityUid? serverDriveUid,
        [NotNullWhen(true)] out FileSystemComponent? serverFs,
        out string error)
    {
        serverUid = EntityUid.Invalid;
        serverCompUid = EntityUid.Invalid;
        serverDriveUid = null;
        serverFs = null;

        var servers = GetOnlineRepositoryServers(originCompUid, out error);
        if (servers.Count == 0)
            return false;

        var chosen = servers[0];
        if (!string.IsNullOrWhiteSpace(preferredServerGuid))
        {
            foreach (var srv in servers)
            {
                if (srv.Guid.Equals(preferredServerGuid, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = srv;
                    break;
                }
            }
        }

        serverUid = chosen.ServerUid;
        serverCompUid = chosen.ServerCompUid;
        serverDriveUid = chosen.ServerDriveUid;
        serverFs = chosen.ServerFs;
        return true;
    }

    public bool TryGetFirstOnlineRepositoryServer(
        EntityUid originCompUid,
        out EntityUid serverUid,
        out EntityUid serverCompUid,
        [NotNullWhen(true)] out EntityUid? serverDriveUid,
        [NotNullWhen(true)] out FileSystemComponent? serverFs,
        out string error)
    {
        return TryGetOnlineRepositoryServer(
            originCompUid,
            null,
            out serverUid,
            out serverCompUid,
            out serverDriveUid,
            out serverFs,
            out error);
    }
}
