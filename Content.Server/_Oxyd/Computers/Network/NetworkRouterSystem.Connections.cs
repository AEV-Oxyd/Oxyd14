using System.Linq;
using Content.Server._Oxyd.Computers.ScreenSharing;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Research.Components;
using Robust.Shared.GameObjects;

namespace Content.Server._Oxyd.Computers.Network;

public sealed partial class NetworkRouterSystem
{
    public bool AttemptConnection(
        EntityUid sourceUid,
        EntityUid targetUid,
        NetworkConnectionType connectionType,
        NetworkConnectionCredentials credentials,
        out string connectionId,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out string error,
        bool registerPersistentConnection = true)
    {
        return AttemptConnection(
            sourceUid,
            targetUid,
            connectionType,
            credentials,
            out connectionId,
            out sharedRouter,
            out _,
            out error,
            registerPersistentConnection);
    }

    public bool AttemptConnection(
        EntityUid sourceUid,
        EntityUid targetUid,
        NetworkConnectionType connectionType,
        NetworkConnectionCredentials credentials,
        out string connectionId,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out RouterRoute? route,
        out string error,
        bool registerPersistentConnection = true)
    {
        connectionId = string.Empty;
        sharedRouter = null;
        route = null;
        error = string.Empty;

        var sComp = UnwrapComputerEntity(sourceUid);
        var tComp = UnwrapComputerEntity(targetUid);

        if (!CanConnect(sourceUid, targetUid, out sharedRouter, out route, out error) || sharedRouter == null || route == null)
            return false;

        if (!IsConnectionTypeAllowed(sourceUid, connectionType, outbound: true))
        {
            error = $"Outbound {connectionType} connections are disabled on this network adapter.";
            return false;
        }

        if (!IsConnectionTypeAllowed(targetUid, connectionType, outbound: false))
        {
            error = $"Target device does not permit inbound {connectionType} connections.";
            return false;
        }

        if (_computerQuery.TryComp(tComp, out var targetComp))
        {
            var isDataServer = _dataServer.TryGetDataServer(tComp, out _);

            if (!credentials.AllowPublicRead && !_computer.IsRemoteControlAllowed(tComp, targetComp))
            {
                error = "Remote control is disabled on target device.";
                return false;
            }

            if (connectionType != NetworkConnectionType.DeviceControl &&
                !IsServiceSubscriptionType(connectionType) &&
                _computer.IsHostLocked(tComp, targetComp))
            {
                error = "Target host machine is physically locked.";
                return false;
            }

            var authed = false;

            if (isDataServer && !credentials.AllowPublicRead)
            {
                if (!_dataServer.CanAuthenticateRemotely(tComp))
                {
                    error = "Target data server does not accept remote authentication.";
                    return false;
                }

                if (Exists(sComp) && _dataServer.IsClientAuthenticatedToServer(sComp, tComp))
                    authed = true;
            }

            if (!authed && credentials.AllowPublicRead)
                authed = true;

            if (!authed && OxydComputerSystem.HasSoftwareLockConfigured(targetComp))
            {
                var tokenMatches =
                    (!string.IsNullOrEmpty(targetComp.SshPassword) && string.Equals(credentials.AuthToken, targetComp.SshPassword, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(targetComp.LockPassword) && string.Equals(credentials.AuthToken, targetComp.LockPassword, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(targetComp.LockKeySecret) && string.Equals(credentials.AuthToken, targetComp.LockKeySecret, StringComparison.Ordinal));

                if (tokenMatches)
                {
                    if (isDataServer &&
                        !credentials.AllowPublicRead &&
                        _dataServer.TryGetDataServer(tComp, out var dsEnt) &&
                        !dsEnt.Comp.AllowRemoteAuth)
                    {
                        var hasSysAdmin = (Exists(sComp) && _dataServer.HasSystemAdminAccess(sComp, credentials.Actor)) ||
                                          CollectCredentialTags(credentials).Contains("SystemAdmin");
                        if (!hasSysAdmin)
                        {
                            error = "Access denied: target data server requires System Administrator ID + password.";
                            return false;
                        }
                    }

                    authed = true;
                }
                else
                {
                    error = "Authentication failed: invalid password or access key.";
                    return false;
                }
            }

            if (!authed && credentials.RequirePassword && targetComp.RemoteLocked)
            {
                var heldTags = CollectCredentialTags(credentials);
                if (targetComp.RemoteAccessTags.Count > 0 && targetComp.RemoteAccessTags.Any(t => heldTags.Contains(t)))
                    authed = true;
                else
                {
                    error = "Access denied: target device requires remote authorization.";
                    return false;
                }
            }

            if (!authed && isDataServer)
            {
                if (!Exists(sComp) || !_dataServer.IsClientAuthenticatedToServer(sComp, tComp))
                {
                    error = "Access denied: client session not authenticated to data server.";
                    return false;
                }
                authed = true;
            }

            if (!authed && connectionType == NetworkConnectionType.DeviceControl && !HasDeviceAccess(targetUid, credentials))
            {
                error = "Access denied: insufficient clearance for target device.";
                return false;
            }
        }
        else
        {
            if (!HasDeviceAccess(targetUid, credentials))
            {
                error = "Access denied: insufficient access clearance for target device.";
                return false;
            }
        }

        var srcGuid = EnsureDeviceGuid(sComp);
        var dstGuid = EnsureDeviceGuid(targetUid);
        var protoTag = connectionType.ToProtocolTag();
        var connId = IsServiceSubscriptionType(connectionType) &&
                     credentials.InitiatorProgramUid is { Valid: true } subProgUid
            ? $"{protoTag}-{srcGuid}-{dstGuid}-{subProgUid.Id}"
            : $"{protoTag}-{srcGuid}-{dstGuid}";
        connectionId = connId;

        RegisterDeviceOnRouter(sharedRouter.Value, srcGuid);
        if (_computerQuery.HasComp(tComp))
        {
            if (route.EndRouter != sharedRouter.Value.Owner && _routerQuery.TryComp(route.EndRouter, out var endRouterComp))
                RegisterDeviceOnRouter((route.EndRouter, endRouterComp), dstGuid);
            else
                RegisterDeviceOnRouter(sharedRouter.Value, dstGuid);
        }

        if (registerPersistentConnection)
        {
            var desc = string.IsNullOrWhiteSpace(credentials.Description)
                ? $"{protoTag}: {MetaData(targetUid).EntityName}"
                : credentials.Description;

            RegisterRoutedConnection(
                connId,
                sComp,
                targetUid,
                srcGuid,
                dstGuid,
                connectionType,
                desc,
                route,
                credentials.InitiatorProgramUid,
                protoTag);
        }

        return true;
    }

    public bool AreEndpointsConnected(
        EntityUid sourceUid,
        EntityUid targetUid,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out string error)
    {
        return AreEndpointsConnected(sourceUid, targetUid, out sharedRouter, out _, out error);
    }

    public bool AreEndpointsConnected(
        EntityUid sourceUid,
        EntityUid targetUid,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out RouterRoute? route,
        out string error)
    {
        sharedRouter = null;
        route = null;
        error = string.Empty;

        var sComp = UnwrapComputerEntity(sourceUid);
        var tComp = UnwrapComputerEntity(targetUid);

        if (!Exists(sComp) || TerminatingOrDeleted(sComp))
        {
            error = "Source computer offline.";
            return false;
        }

        if (!Exists(tComp) || TerminatingOrDeleted(tComp))
        {
            error = "Target device offline.";
            return false;
        }

        if (!HasActiveNetworkCard(sComp))
        {
            error = "No active network card installed on this computer.";
            return false;
        }

        if (!HasActiveNetworkCard(tComp))
        {
            error = "Target device has no active network connection.";
            return false;
        }

        if (_computerQuery.TryComp(tComp, out var tOxyd) &&
            (!tOxyd.IsBooted || tOxyd.PowerWireCut || tOxyd.NetworkWireCut || (tOxyd.RequirePowerToBoot && !tOxyd.IsPowered)))
        {
            error = "Target device is powered off or disconnected.";
            return false;
        }

        var sourceRouters = GetConnectableRoutersForEntity(sComp);
        if (sourceRouters.Count == 0)
        {
            error = "No operational station network router reachable from this computer.";
            return false;
        }

        var targetRouters = GetConnectableRoutersForEntity(tComp);
        if (targetRouters.Count == 0)
        {
            error = "Target device is not connected to an operational station network router.";
            return false;
        }

        if (!TryFindBestRouteBetweenCoveringRouters(sComp, tComp, sourceRouters, targetRouters, out var startRouter, out route, out error) ||
            startRouter == null ||
            route == null)
        {
            return false;
        }

        var sGuid = EnsureDeviceGuid(sComp);
        var tGuid = EnsureDeviceGuid(tComp);
        RegisterDeviceOnRouter(startRouter.Value, sGuid);
        if (_routerQuery.TryComp(route.EndRouter, out var endRouterComp))
            RegisterDeviceOnRouter((route.EndRouter, endRouterComp), tGuid);

        sharedRouter = startRouter;
        return true;
    }

    public bool RecordAndValidatePacket(EntityUid sender, EntityUid target, NetworkDataPacket packet)
    {
        var sComp = UnwrapComputerEntity(sender);
        var tComp = UnwrapComputerEntity(target);

        if (!AreEndpointsConnected(sComp, tComp, out var router, out var route, out _) || router == null)
            return false;

        var transferBps = _bandwidth.GetEffectiveTransferRateBps(sComp, tComp, router.Value.Owner, routeHops: route?.Hops);
        if (transferBps <= 0)
            return false;

        _bandwidth.RecordDataTransmitted(sComp, packet.ByteSize, isUpload: true);
        _bandwidth.RecordDataTransmitted(tComp, packet.ByteSize, isUpload: false);
        _bandwidth.StorePacket(sComp, packet);
        if (tComp != sComp)
            _bandwidth.StorePacket(tComp, packet);
        if (route is { HopCount: > 1 })
        {
            foreach (var hopUid in route.Hops)
            {
                if (_routerQuery.TryComp(hopUid, out var hopRouter))
                    _bandwidth.LogPacketToSpecificRouter((hopUid, hopRouter), packet);
            }
        }
        else
        {
            _bandwidth.LogPacketToSpecificRouter(router.Value, packet);
        }

        return true;
    }

    public void AttachEndpointConnectionRecords(
        string connectionId,
        EntityUid sourceUid,
        EntityUid targetUid,
        EntityUid routerUid,
        NetworkConnectionType connectionType,
        string description,
        EntityUid? programUid = null,
        EntityUid? endRouterUid = null,
        IReadOnlyList<EntityUid>? routeHops = null)
    {
        var targetRouterUid = endRouterUid ?? routerUid;

        void AddRecord(EntityUid localUid, EntityUid peerUid, EntityUid localRouterUid, EntityUid peerRouterUid, bool isInitiator)
        {
            if (!Exists(localUid) || TerminatingOrDeleted(localUid))
                return;

            var comp = EnsureComp<ActiveNetworkConnectionsComponent>(localUid);
            comp.Connections.RemoveAll(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            comp.Connections.Add(new ActiveNetworkConnectionEndpointRecord
            {
                ConnectionId = connectionId,
                LocalUid = localUid,
                PeerUid = peerUid,
                RouterUid = localRouterUid,
                PeerRouterUid = peerRouterUid,
                RouteHops = routeHops,
                ConnectionType = connectionType,
                Description = description,
                ProgramUid = programUid,
                IsInitiator = isInitiator
            });
        }

        AddRecord(sourceUid, targetUid, routerUid, targetRouterUid, isInitiator: true);
        if (targetUid != sourceUid)
            AddRecord(targetUid, sourceUid, targetRouterUid, routerUid, isInitiator: false);
    }

    public void RegisterRoutedConnection(
        string connectionId,
        EntityUid sourceUid,
        EntityUid targetUid,
        string sourceGuid,
        string targetGuid,
        NetworkConnectionType connectionType,
        string description,
        RouterRoute route,
        EntityUid? programUid = null,
        string? connectionTypeTag = null)
    {
        var protoTag = string.IsNullOrWhiteSpace(connectionTypeTag) ? connectionType.ToProtocolTag() : connectionTypeTag;
        var startRouterUid = route.StartRouter;
        var endRouterUid = route.EndRouter;

        // Clean up any stale transit refs if this connectionId is being re-registered on a new path.
        RemoveConnectionFromAllRouters(startRouterUid, connectionId, cancelTransfers: false, reason: string.Empty);

        void AddRouterRecord(EntityUid rUid)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                return;

            rComp.ActiveConnections.RemoveAll(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            rComp.ActiveConnections.Add(new ActiveNetworkConnectionRecord
            {
                ConnectionId = connectionId,
                SourceGuid = sourceGuid,
                TargetGuid = targetGuid,
                ConnectionType = protoTag,
                Description = description
            });
        }

        // Startpoint and endpoint routers keep the standard ActiveConnections framework.
        AddRouterRecord(startRouterUid);
        if (endRouterUid != startRouterUid)
            AddRouterRecord(endRouterUid);

        RefreshAllRouterProgramUis(startRouterUid);
        // Middle-man routers strictly between start and end ONLY hold this ref (not ActiveConnections).
        if (route.IsCrossRouter)
        {
            var routeRef = new RouterTransitConnectionRef
            {
                ConnectionId = connectionId,
                OwnerRouterUid = startRouterUid,
                EndRouterUid = endRouterUid,
                SourceUid = sourceUid,
                TargetUid = targetUid,
                SourceGuid = sourceGuid,
                TargetGuid = targetGuid,
                RouteHops = route.Hops
            };

            foreach (var hopUid in route.Hops)
            {
                if (!Exists(hopUid) || TerminatingOrDeleted(hopUid))
                    continue;

                var transit = EnsureComp<ActiveRouterTransitConnectionsComponent>(hopUid);
                transit.Connections[connectionId] = routeRef;
            }
        }

        AttachEndpointConnectionRecords(
            connectionId,
            sourceUid,
            targetUid,
            startRouterUid,
            connectionType,
            description,
            programUid,
            endRouterUid,
            route.Hops);
    }

    public void UpdateRoutedConnectionDescription(EntityUid routerUid, string connectionId, string newDescription)
    {
        var routers = CollectRoutersForConnection(routerUid, connectionId, out _);
        foreach (var rUid in routers)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                continue;

            for (var i = 0; i < rComp.ActiveConnections.Count; i++)
            {
                if (string.Equals(rComp.ActiveConnections[i].ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                {
                    rComp.ActiveConnections[i].Description = newDescription;
                    break;
                }
            }
        }
    }

    public void RemoveRoutedConnectionState(EntityUid routerUid, string connectionId, EntityUid sourceUid, EntityUid targetUid)
    {
        RemoveConnectionFromAllRouters(routerUid, connectionId, cancelTransfers: false, reason: string.Empty);
        DetachEndpointConnectionRecords(connectionId, sourceUid, targetUid);
    }

    private HashSet<EntityUid> CollectRoutersForConnection(
        EntityUid hintRouterUid,
        string connectionId,
        out RouterTransitConnectionRef? routeRef)
    {
        routeRef = null;
        var routers = new HashSet<EntityUid>();
        if (hintRouterUid.Valid)
            routers.Add(hintRouterUid);

        if (hintRouterUid.Valid &&
            _transitConnQuery.TryComp(hintRouterUid, out var transit) &&
            transit.Connections.TryGetValue(connectionId, out var foundRef))
        {
            routeRef = foundRef;
            if (foundRef.OwnerRouterUid.Valid)
                routers.Add(foundRef.OwnerRouterUid);
            if (foundRef.EndRouterUid.Valid)
                routers.Add(foundRef.EndRouterUid);
            foreach (var hop in foundRef.RouteHops)
            {
                if (hop.Valid)
                    routers.Add(hop);
            }
        }

        return routers;
    }

    private RouterTransitConnectionRef? RemoveConnectionFromAllRouters(
        EntityUid hintRouterUid,
        string connectionId,
        bool cancelTransfers,
        string reason)
    {
        var routers = CollectRoutersForConnection(hintRouterUid, connectionId, out var routeRef);

        // Detach transit refs first to prevent any re-entrant loops during transfer cancellation.
        foreach (var rUid in routers)
        {
            if (!Exists(rUid) || !_transitConnQuery.TryComp(rUid, out var transit))
                continue;

            if (transit.Connections.Remove(connectionId) && transit.Connections.Count == 0)
                RemCompDeferred<ActiveRouterTransitConnectionsComponent>(rUid);
        }

        var anyRemoved = false;
        foreach (var rUid in routers)
        {
            if (!Exists(rUid) || !_routerQuery.TryComp(rUid, out var rComp))
                continue;

            if (cancelTransfers)
                _bandwidth.CancelRouterTransferByConnectionId((rUid, rComp), connectionId, reason);

            if (rComp.ActiveConnections.RemoveAll(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                anyRemoved = true;
            }
        }

        if (anyRemoved)
            RefreshAllRouterProgramUis(hintRouterUid);

        return routeRef;
    }

    public void DetachEndpointConnectionRecords(string connectionId, EntityUid sourceUid, EntityUid targetUid)
    {
        void RemoveRecord(EntityUid uid)
        {
            if (!Exists(uid) || !_activeConnQuery.TryComp(uid, out var comp))
                return;

            comp.Connections.RemoveAll(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            if (comp.Connections.Count == 0)
                RemCompDeferred<ActiveNetworkConnectionsComponent>(uid);
        }

        RemoveRecord(sourceUid);
        if (targetUid != sourceUid)
            RemoveRecord(targetUid);
    }

    public bool HasActiveConnection(EntityUid sourceUid, EntityUid targetUid, NetworkConnectionType? connectionType = null)
    {
        var sComp = UnwrapComputerEntity(sourceUid);
        if (!_activeConnQuery.TryComp(sComp, out var conns))
            return false;

        foreach (var rec in conns.Connections)
        {
            if ((rec.PeerUid == targetUid || UnwrapComputerEntity(rec.PeerUid) == UnwrapComputerEntity(targetUid)) &&
                (connectionType == null || rec.ConnectionType == connectionType.Value))
            {
                return true;
            }
        }

        return false;
    }

    public void CloseConnectionsBetween(
        EntityUid sourceUid,
        EntityUid targetUid,
        NetworkConnectionType? connectionType = null,
        string reason = "Connection closed.")
    {
        var sComp = UnwrapComputerEntity(sourceUid);
        if (!_activeConnQuery.TryComp(sComp, out var conns))
            return;

        var tComp = UnwrapComputerEntity(targetUid);
        var toClose = new List<(EntityUid RouterUid, string ConnectionId)>();
        foreach (var rec in conns.Connections)
        {
            if ((rec.PeerUid == targetUid || UnwrapComputerEntity(rec.PeerUid) == tComp) &&
                (connectionType == null || rec.ConnectionType == connectionType.Value))
            {
                toClose.Add((rec.RouterUid, rec.ConnectionId));
            }
        }

        foreach (var (routerUid, connId) in toClose)
            CloseConnection(routerUid, connId, reason);
    }

    public string RegisterActiveConnection(EntityUid origin, string sourceGuid, string targetGuid, string connectionType, string description)
    {
        var router = FindNearestRouter(origin);
        if (router == null)
            return string.Empty;

        var connId = $"{connectionType}-{sourceGuid}-{targetGuid}";
        var srcUid = UnwrapComputerEntity(origin);
        var parsedType = ParseConnectionType(connectionType);

        if (TryFindDeviceByGuid(targetGuid, out var dstUid))
        {
            if (!TryFindRoute(srcUid, dstUid, out var route, out _) || route == null)
            {
                var singleNet = GetRouterNetwork(router.Value.Owner);
                route = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { router.Value.Owner });
            }

            RegisterRoutedConnection(
                connId,
                srcUid,
                dstUid,
                sourceGuid,
                targetGuid,
                parsedType,
                description,
                route,
                connectionTypeTag: connectionType);
            return connId;
        }

        router.Value.Comp.ActiveConnections.RemoveAll(c => c.ConnectionId == connId);
        router.Value.Comp.ActiveConnections.Add(new ActiveNetworkConnectionRecord
        {
            ConnectionId = connId,
            SourceGuid = sourceGuid,
            TargetGuid = targetGuid,
            ConnectionType = connectionType,
            Description = description
        });
        RefreshAllRouterProgramUis(router.Value.Owner);
        return connId;
    }

    public void UnregisterActiveConnection(EntityUid origin, string connectionId)
    {
        var sComp = UnwrapComputerEntity(origin);
        if (_activeConnQuery.TryComp(sComp, out var conns))
        {
            var match = conns.Connections.FirstOrDefault(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                RemoveRoutedConnectionState(match.RouterUid, connectionId, match.LocalUid, match.PeerUid);
                return;
            }
        }

        var router = FindNearestRouter(origin);
        if (router == null)
            return;

        RemoveConnectionFromAllRouters(router.Value.Owner, connectionId, cancelTransfers: false, reason: string.Empty);
    }

    public void CloseConnection(EntityUid routerUid, string connectionId, string reason = "Connection closed by router.")
    {
        EntityUid? singleHopSource = null;
        EntityUid? singleHopTarget = null;
        if (_routerQuery.TryComp(routerUid, out var rComp))
        {
            foreach (var rec in rComp.ActiveConnections)
            {
                if (!string.Equals(rec.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (TryFindDeviceByGuid(rec.SourceGuid, out var srcUid))
                    singleHopSource = srcUid;
                if (TryFindDeviceByGuid(rec.TargetGuid, out var dstUid))
                    singleHopTarget = dstUid;
                break;
            }
        }

        var routeRef = RemoveConnectionFromAllRouters(routerUid, connectionId, cancelTransfers: true, reason: reason);

        var notified = new List<ActiveNetworkConnectionEndpointRecord>();

        void StripFromEntity(EntityUid uid)
        {
            if (!Exists(uid))
                return;

            void StripSingle(EntityUid candidate)
            {
                if (!Exists(candidate) || !_activeConnQuery.TryComp(candidate, out var activeConns))
                    return;

                for (var i = activeConns.Connections.Count - 1; i >= 0; i--)
                {
                    var rec = activeConns.Connections[i];
                    if (!string.Equals(rec.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    notified.Add(rec);
                    activeConns.Connections.RemoveAt(i);
                }

                if (activeConns.Connections.Count == 0)
                    RemCompDeferred<ActiveNetworkConnectionsComponent>(candidate);
            }

            StripSingle(uid);
            var unwrapped = UnwrapComputerEntity(uid);
            if (unwrapped != uid)
                StripSingle(unwrapped);
        }

        if (routeRef != null)
        {
            StripFromEntity(routeRef.SourceUid);
            if (routeRef.TargetUid != routeRef.SourceUid)
                StripFromEntity(routeRef.TargetUid);
        }
        else
        {
            if (singleHopSource is { Valid: true } sUid)
                StripFromEntity(sUid);
            if (singleHopTarget is { Valid: true } tUid && tUid != singleHopSource)
                StripFromEntity(tUid);
        }

        foreach (var rec in notified)
            NotifyEndpointConnectionClosed(rec, reason);
    }

    public static bool IsServiceSubscriptionType(NetworkConnectionType type) =>
        type == NetworkConnectionType.ResearchSubscription ||
        type == NetworkConnectionType.RecordSubscription ||
        type == NetworkConnectionType.GpsSubscription;

    public static bool TryGetServiceTypeForComponent(Type compType, out NetworkConnectionType serviceType)
    {
        if (compType == typeof(ResearchServerComponent))
        {
            serviceType = NetworkConnectionType.ResearchSubscription;
            return true;
        }

        if (compType == typeof(DataServerComponent))
        {
            serviceType = NetworkConnectionType.RecordSubscription;
            return true;
        }

        serviceType = default;
        return false;
    }

    /// <summary>
    /// Registers (or updates) a program's network-level subscription to a service type.
    /// Always succeeds as a subscription even when no server is currently reachable;
    /// when a server later comes online or joins the network, the router automatically
    /// binds it and raises <see cref="NetworkServiceSubscriptionChangedEvent"/> on the program.
    /// Returns the currently bound server entity, or null if none is reachable yet.
    /// </summary>
    public EntityUid? SubscribeToService(
        EntityUid clientCompUid,
        EntityUid programUid,
        NetworkConnectionType serviceType,
        string description,
        EntityUid? preferredServerUid = null)
    {
        var sComp = UnwrapComputerEntity(clientCompUid);
        if (!Exists(sComp) || TerminatingOrDeleted(sComp) || !Exists(programUid) || TerminatingOrDeleted(programUid))
            return null;

        var subs = EnsureComp<NetworkServiceSubscriptionsComponent>(sComp);
        NetworkServiceSubscriptionEntry? entry = null;
        foreach (var existing in subs.Subscriptions)
        {
            if (existing.ProgramUid == programUid && existing.ServiceType == serviceType)
            {
                entry = existing;
                break;
            }
        }

        if (entry == null)
        {
            entry = new NetworkServiceSubscriptionEntry
            {
                ProgramUid = programUid,
                ServiceType = serviceType,
                Description = description,
                PreferredServerUid = preferredServerUid
            };
            subs.Subscriptions.Add(entry);
        }
        else
        {
            entry.Description = description;
            entry.PreferredServerUid = preferredServerUid;
        }

        var reg = GetOrCreateRegistry();
        if (reg != null)
        {
            if (!reg.ServiceSubscribersByType.TryGetValue(serviceType, out var set))
            {
                set = new HashSet<EntityUid>();
                reg.ServiceSubscribersByType[serviceType] = set;
            }
            set.Add(sComp);
        }

        TryBindServiceSubscription(sComp, entry, notifyOnChange: false, reason: "Service subscription initialized.");
        return entry.BoundServerUid;
    }

    /// <summary>
    /// Removes a program's network-level subscription to a service type and closes any active
    /// underlying persistent connection without raising a spurious disconnect event.
    /// </summary>
    public void UnsubscribeFromService(
        EntityUid clientCompUid,
        EntityUid programUid,
        NetworkConnectionType serviceType,
        string reason = "Service subscriber closed.")
    {
        var sComp = UnwrapComputerEntity(clientCompUid);
        if (!Exists(sComp))
            return;

        if (_serviceSubQuery.TryComp(sComp, out var subs))
        {
            for (var i = subs.Subscriptions.Count - 1; i >= 0; i--)
            {
                var entry = subs.Subscriptions[i];
                if (entry.ProgramUid == programUid && entry.ServiceType == serviceType)
                {
                    entry.BoundServerUid = null;
                    subs.Subscriptions.RemoveAt(i);
                }
            }

            var stillHasType = false;
            foreach (var remaining in subs.Subscriptions)
            {
                if (remaining.ServiceType == serviceType)
                {
                    stillHasType = true;
                    break;
                }
            }

            if (!stillHasType && TryGetRegistry(out var reg) && reg != null &&
                reg.ServiceSubscribersByType.TryGetValue(serviceType, out var set))
            {
                set.Remove(sComp);
            }

            if (subs.Subscriptions.Count == 0)
                RemCompDeferred<NetworkServiceSubscriptionsComponent>(sComp);
        }

        CloseServiceSubscriptionsForProgram(sComp, programUid, serviceType, reason);
    }

    /// <summary>
    /// Returns true if the program's subscription to <paramref name="serviceType"/> is currently bound
    /// to an operational server (lazily attempting a bind if currently unbound).
    /// </summary>
    public bool TryGetSubscribedServiceServer(
        EntityUid clientCompUid,
        EntityUid programUid,
        NetworkConnectionType serviceType,
        out EntityUid serverUid)
    {
        serverUid = EntityUid.Invalid;
        var sComp = UnwrapComputerEntity(clientCompUid);
        if (!Exists(sComp) || !_serviceSubQuery.TryComp(sComp, out var subs))
            return false;

        foreach (var entry in subs.Subscriptions)
        {
            if (entry.ProgramUid != programUid || entry.ServiceType != serviceType)
                continue;

            if (entry.BoundServerUid is { Valid: true } bound &&
                Exists(bound) &&
                !TerminatingOrDeleted(bound) &&
                HasActiveServiceConnection(sComp, programUid, serviceType, bound))
            {
                serverUid = bound;
                return true;
            }

            if (TryBindServiceSubscription(sComp, entry, notifyOnChange: false, reason: "Service server connected.") &&
                entry.BoundServerUid is { Valid: true } newlyBound)
            {
                serverUid = newlyBound;
                return true;
            }

            return false;
        }

        return false;
    }

    public bool HasBoundServiceSubscription(
        EntityUid clientCompUid,
        EntityUid programUid,
        NetworkConnectionType serviceType)
    {
        return TryGetSubscribedServiceServer(clientCompUid, programUid, serviceType, out _);
    }

    private bool HasActiveServiceConnection(
        EntityUid sComp,
        EntityUid programUid,
        NetworkConnectionType serviceType,
        EntityUid serverUid)
    {
        var tComp = UnwrapComputerEntity(serverUid);
        if (!_activeConnQuery.TryComp(sComp, out var activeConns))
            return false;

        foreach (var rec in activeConns.Connections)
        {
            if (rec.ConnectionType == serviceType &&
                rec.ProgramUid == programUid &&
                rec.PeerUid == tComp)
            {
                return true;
            }
        }

        return false;
    }

    private EntityUid? FindAvailableServiceServer(
        EntityUid sComp,
        NetworkConnectionType serviceType,
        EntityUid? preferredServerUid)
    {
        if (!IsNetworkConnected(sComp))
            return null;

        bool IsServerOperational(EntityUid srvUid)
        {
            if (!Exists(srvUid) || TerminatingOrDeleted(srvUid))
                return false;

            if (_powerQuery.TryComp(srvUid, out var apc) && !apc.Powered)
                return false;

            if (_hostQuery.HasComp(srvUid) && (!IsRouterOperational(srvUid) || !IsNetworkConnected(srvUid)))
                return false;

            var srvComp = UnwrapComputerEntity(srvUid);
            return srvComp != sComp && CanConnect(sComp, srvComp, out _, out _, out _);
        }

        if (serviceType == NetworkConnectionType.ResearchSubscription)
        {
            EntityUid? fallback = null;
            foreach (var (srvUid, _) in GetReachableDevicesWithComp<ResearchServerComponent>(sComp))
            {
                if (!IsServerOperational(srvUid))
                    continue;

                if (preferredServerUid is { Valid: true } pref &&
                    (srvUid == pref || UnwrapComputerEntity(srvUid) == UnwrapComputerEntity(pref)))
                {
                    return srvUid;
                }

                fallback ??= srvUid;
            }

            return fallback;
        }

        if (serviceType == NetworkConnectionType.RecordSubscription)
        {
            EntityUid? fallback = null;
            foreach (var (srvUid, _) in GetReachableDevicesWithComp<DataServerComponent>(sComp))
            {
                if (!IsServerOperational(srvUid))
                    continue;

                if (preferredServerUid is { Valid: true } pref &&
                    (srvUid == pref || UnwrapComputerEntity(srvUid) == UnwrapComputerEntity(pref)))
                {
                    return srvUid;
                }

                fallback ??= srvUid;
            }

            return fallback;
        }

        if (serviceType == NetworkConnectionType.GpsSubscription)
        {
            if (_dataServer.TryFindAvailableGpsServer(sComp, out var gpsSrvUid, out _))
            {
                var gpsSrvComp = UnwrapComputerEntity(gpsSrvUid);
                if (gpsSrvComp != sComp && IsServerOperational(gpsSrvUid))
                    return gpsSrvUid;
            }

            return null;
        }

        return null;
    }

    private bool TryBindServiceSubscription(
        EntityUid sComp,
        NetworkServiceSubscriptionEntry entry,
        bool notifyOnChange,
        string reason = "Service server connected.")
    {
        if (!Exists(sComp) || TerminatingOrDeleted(sComp) ||
            !Exists(entry.ProgramUid) || TerminatingOrDeleted(entry.ProgramUid))
        {
            entry.BoundServerUid = null;
            return false;
        }

        var prevBound = entry.BoundServerUid;
        var targetSrv = FindAvailableServiceServer(sComp, entry.ServiceType, entry.PreferredServerUid);

        if (targetSrv is not { Valid: true } srvUid)
        {
            if (prevBound != null)
            {
                entry.BoundServerUid = null;
                CloseServiceSubscriptionsForProgram(sComp, entry.ProgramUid, entry.ServiceType, reason);
                if (notifyOnChange)
                    RaiseServiceSubscriptionChanged(entry.ProgramUid, entry.ServiceType, sComp, null, reason);
            }

            return false;
        }

        var tComp = UnwrapComputerEntity(srvUid);
        if (prevBound is { Valid: true } existingSrv &&
            UnwrapComputerEntity(existingSrv) == tComp &&
            HasActiveServiceConnection(sComp, entry.ProgramUid, entry.ServiceType, existingSrv))
        {
            entry.BoundServerUid = srvUid;
            return true;
        }

        // Clear BoundServerUid before closing the previous connection so NotifyEndpointConnectionClosed
        // does not fire an intermediate disconnect event during an intentional switch.
        entry.BoundServerUid = null;
        CloseServiceSubscriptionsForProgram(sComp, entry.ProgramUid, entry.ServiceType, "Switching service subscription.");

        var creds = new NetworkConnectionCredentials
        {
            AllowPublicRead = true,
            RequirePassword = false,
            InitiatorProgramUid = entry.ProgramUid,
            Description = entry.Description
        };

        var ok = AttemptConnection(
            sComp,
            tComp,
            entry.ServiceType,
            creds,
            out _,
            out _,
            out _,
            out _,
            registerPersistentConnection: true);

        if (!ok)
        {
            if (prevBound != null && notifyOnChange)
                RaiseServiceSubscriptionChanged(entry.ProgramUid, entry.ServiceType, sComp, null, reason);
            return false;
        }

        entry.BoundServerUid = srvUid;
        if (notifyOnChange && prevBound != srvUid)
            RaiseServiceSubscriptionChanged(entry.ProgramUid, entry.ServiceType, sComp, srvUid, reason);

        return true;
    }

    private void RaiseServiceSubscriptionChanged(
        EntityUid programUid,
        NetworkConnectionType serviceType,
        EntityUid computerUid,
        EntityUid? serverUid,
        string reason)
    {
        if (!Exists(programUid) || TerminatingOrDeleted(programUid))
            return;

        var ev = new NetworkServiceSubscriptionChangedEvent(serviceType, computerUid, serverUid, reason);
        RaiseLocalEvent(programUid, ref ev);
    }

    private bool IsEntityReachableFromRouterOrNetwork(EntityUid entityUid, EntityUid? routerUid, RouterNetwork? network)
    {
        foreach (var rEnt in GetConnectableRoutersForEntity(entityUid))
        {
            if (routerUid != null && rEnt.Owner == routerUid.Value)
                return true;

            if (network == null)
                continue;

            var hopUid = _mobileRouterQuery.TryComp(rEnt.Owner, out var mobile)
                ? ResolveMobileRouterUplink((rEnt.Owner, mobile, rEnt.Comp))?.Owner
                : rEnt.Owner;

            if (hopUid != null && network.Routers.Contains(hopUid.Value))
                return true;
        }

        return false;
    }

    public void ReconcileServiceSubscribers(
        EntityUid serverUid,
        NetworkConnectionType serviceType,
        string reason = "Service state changed.")
    {
        if (!TryGetRegistry(out var reg) || reg == null ||
            !reg.ServiceSubscribersByType.TryGetValue(serviceType, out var subscribers) ||
            subscribers.Count == 0)
        {
            return;
        }

        var routerUid = FindNearestRouter(serverUid)?.Owner;
        var serverNet = routerUid != null ? GetRouterNetwork(routerUid.Value) : null;
        var snapshot = subscribers.ToList();
        foreach (var compUid in snapshot)
        {
            if (!Exists(compUid) || TerminatingOrDeleted(compUid) ||
                !_serviceSubQuery.TryComp(compUid, out var subs))
            {
                subscribers.Remove(compUid);
                continue;
            }

            if (routerUid != null && !IsEntityReachableFromRouterOrNetwork(compUid, routerUid, serverNet))
                continue;

            var entriesSnapshot = subs.Subscriptions.ToList();
            foreach (var entry in entriesSnapshot)
            {
                if (entry.ServiceType != serviceType)
                    continue;

                TryBindServiceSubscription(compUid, entry, notifyOnChange: true, reason: reason);
            }
        }
    }

    private void ReconcileServiceSubscribersForNewServer(
        EntityUid routerUid,
        EntityUid serverUid,
        NetworkConnectionType serviceType)
    {
        if (!TryGetRegistry(out var reg) || reg == null ||
            !reg.ServiceSubscribersByType.TryGetValue(serviceType, out var subscribers) ||
            subscribers.Count == 0)
        {
            return;
        }

        var serverNet = GetRouterNetwork(routerUid);
        var snapshot = subscribers.ToList();
        foreach (var compUid in snapshot)
        {
            if (!Exists(compUid) || TerminatingOrDeleted(compUid) ||
                !_serviceSubQuery.TryComp(compUid, out var subs))
            {
                subscribers.Remove(compUid);
                continue;
            }

            if (!IsEntityReachableFromRouterOrNetwork(compUid, routerUid, serverNet))
                continue;

            var entriesSnapshot = subs.Subscriptions.ToList();
            foreach (var entry in entriesSnapshot)
            {
                if (entry.ServiceType != serviceType)
                    continue;

                if (entry.BoundServerUid == null ||
                    (entry.PreferredServerUid is { Valid: true } pref &&
                     (pref == serverUid || UnwrapComputerEntity(pref) == UnwrapComputerEntity(serverUid)) &&
                     entry.BoundServerUid != serverUid))
                {
                    TryBindServiceSubscription(compUid, entry, notifyOnChange: true, reason: "Service server connected.");
                }
            }
        }
    }

    private void ReconcileServiceSubscriptionsForComputer(EntityUid compUid, string reason = "Network connected.")
    {
        var sComp = UnwrapComputerEntity(compUid);
        if (!Exists(sComp) || TerminatingOrDeleted(sComp) ||
            !_serviceSubQuery.TryComp(sComp, out var subs) ||
            subs.Subscriptions.Count == 0)
        {
            return;
        }

        var snapshot = subs.Subscriptions.ToList();
        foreach (var entry in snapshot)
        {
            if (entry.BoundServerUid == null)
                TryBindServiceSubscription(sComp, entry, notifyOnChange: true, reason: reason);
        }
    }

    private void ReconcileUnboundServiceSubscribersInNetwork(RouterNetwork network)
    {
        if (!TryGetRegistry(out var reg) || reg == null || reg.ServiceSubscribersByType.Count == 0)
            return;

        foreach (var (serviceType, subscribers) in reg.ServiceSubscribersByType)
        {
            if (subscribers.Count == 0)
                continue;

            var snapshot = subscribers.ToList();
            foreach (var compUid in snapshot)
            {
                if (!Exists(compUid) || TerminatingOrDeleted(compUid) ||
                    !_serviceSubQuery.TryComp(compUid, out var subs))
                {
                    subscribers.Remove(compUid);
                    continue;
                }

                if (!IsEntityReachableFromRouterOrNetwork(compUid, null, network))
                    continue;

                var entriesSnapshot = subs.Subscriptions.ToList();
                foreach (var entry in entriesSnapshot)
                {
                    if (entry.ServiceType == serviceType && entry.BoundServerUid == null)
                        TryBindServiceSubscription(compUid, entry, notifyOnChange: true, reason: "Network topology merged.");
                }
            }
        }
    }

    public bool EnsureServiceSubscription(
        EntityUid clientCompUid,
        EntityUid serverCompUid,
        EntityUid programUid,
        NetworkConnectionType subscriptionType,
        string description)
    {
        var bound = SubscribeToService(clientCompUid, programUid, subscriptionType, description, preferredServerUid: serverCompUid);
        return bound is { Valid: true };
    }

    public bool HasServiceSubscription(
        EntityUid clientCompUid,
        EntityUid programUid,
        NetworkConnectionType subscriptionType)
    {
        return HasBoundServiceSubscription(clientCompUid, programUid, subscriptionType);
    }

    public void CloseServiceSubscriptionsForProgram(
        EntityUid compUid,
        EntityUid programUid,
        NetworkConnectionType subscriptionType,
        string reason = "Service subscriber closed.")
    {
        var sComp = UnwrapComputerEntity(compUid);
        if (!Exists(sComp) || !_activeConnQuery.TryComp(sComp, out var conns) || conns.Connections.Count == 0)
            return;

        List<(EntityUid RouterUid, string ConnectionId)>? toClose = null;
        foreach (var rec in conns.Connections)
        {
            if (rec.ConnectionType == subscriptionType &&
                rec.ProgramUid == programUid)
            {
                toClose ??= new List<(EntityUid, string)>();
                toClose.Add((rec.RouterUid, rec.ConnectionId));
            }
        }

        if (toClose == null)
            return;

        foreach (var (routerUid, connId) in toClose)
            CloseConnection(routerUid, connId, reason);
    }

    public void ForEachServiceSubscriber(
        EntityUid serverCompUid,
        NetworkConnectionType subscriptionType,
        Action<EntityUid, EntityUid> onSubscriber,
        bool requireOpenUi = true)
    {
        var tComp = UnwrapComputerEntity(serverCompUid);
        if (!Exists(tComp) || !_activeConnQuery.TryComp(tComp, out var conns) || conns.Connections.Count == 0)
            return;

        var snapshot = conns.Connections.ToList();
        var visited = new HashSet<EntityUid>();
        foreach (var rec in snapshot)
        {
            if (rec.ConnectionType != subscriptionType)
                continue;

            var progUid = rec.ProgramUid;
            var clientCompUid = rec.PeerUid;
            if (progUid is not { Valid: true } validProg ||
                !Exists(validProg) ||
                TerminatingOrDeleted(validProg) ||
                !Exists(clientCompUid) ||
                TerminatingOrDeleted(clientCompUid) ||
                (requireOpenUi && (!_ui.HasUi(validProg, ProgramUiKey.Key) || !_ui.IsUiOpen(validProg, ProgramUiKey.Key))) ||
                !CanConnect(clientCompUid, tComp, out _, out _, out _))
            {
                CloseConnection(rec.RouterUid, rec.ConnectionId, "Service subscriber unreachable or closed.");
                continue;
            }

            if (visited.Add(validProg))
                onSubscriber(validProg, clientCompUid);
        }
    }

    public bool EnsureRecordSubscription(
        EntityUid clientCompUid,
        EntityUid serverCompUid,
        EntityUid programUid,
        string description)
    {
        return EnsureServiceSubscription(
            clientCompUid,
            serverCompUid,
            programUid,
            NetworkConnectionType.RecordSubscription,
            description);
    }

    public void CloseRecordSubscriptionsForProgram(
        EntityUid compUid,
        EntityUid programUid,
        string reason = "Record viewer closed.")
    {
        UnsubscribeFromService(
            compUid,
            programUid,
            NetworkConnectionType.RecordSubscription,
            reason);
    }

    public void ForEachRecordSubscriber(
        EntityUid serverCompUid,
        Action<EntityUid, EntityUid> onSubscriber)
    {
        ForEachServiceSubscriber(
            serverCompUid,
            NetworkConnectionType.RecordSubscription,
            onSubscriber,
            requireOpenUi: true);
    }

    public int CountRecordSubscribers(EntityUid serverCompUid)
    {
        var count = 0;
        ForEachRecordSubscriber(serverCompUid, (_, _) => count++);
        return count;
    }

    public void CloseAllConnectionsForEntity(EntityUid entityUid, string reason = "Endpoint disconnected.")
    {
        if (!Exists(entityUid))
            return;

        _bandwidth.CancelTransfersForEndpoint(entityUid, reason);

        if (!_activeConnQuery.TryComp(entityUid, out var conns) || conns.Connections.Count == 0)
            return;

        var snapshot = conns.Connections.ToList();
        foreach (var rec in snapshot)
        {
            var localUid = rec.LocalUid;
            var peerUid = rec.PeerUid;
            RemoveConnectionFromAllRouters(rec.RouterUid, rec.ConnectionId, cancelTransfers: true, reason: reason);
            DetachEndpointConnectionRecords(rec.ConnectionId, localUid, peerUid);

            NotifyEndpointConnectionClosed(rec, reason);
            if (peerUid != localUid)
            {
                var peerRec = new ActiveNetworkConnectionEndpointRecord
                {
                    ConnectionId = rec.ConnectionId,
                    LocalUid = peerUid,
                    PeerUid = localUid,
                    RouterUid = rec.PeerRouterUid ?? rec.RouterUid,
                    PeerRouterUid = rec.RouterUid,
                    RouteHops = rec.RouteHops,
                    ConnectionType = rec.ConnectionType,
                    Description = rec.Description,
                    ProgramUid = rec.ProgramUid,
                    IsInitiator = !rec.IsInitiator
                };
                NotifyEndpointConnectionClosed(peerRec, reason);
            }
        }
    }

    private void CloseConnectionsForDeviceOnRouter(Entity<NetworkRouterComponent> router, EntityUid deviceUid, string reason)
    {
        if (!_activeConnQuery.TryComp(deviceUid, out var conns) || conns.Connections.Count == 0)
            return;

        var snapshot = conns.Connections.Where(c => c.RouterUid == router.Owner).ToList();
        foreach (var rec in snapshot)
        {
            CloseConnection(router.Owner, rec.ConnectionId, reason);
        }
    }

    private void CloseAllConnectionsOnRouter(Entity<NetworkRouterComponent> router, string reason)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessionPairs = new List<(string SrcGuid, string DstGuid)>();

        foreach (var conn in router.Comp.ActiveConnections)
        {
            if (ids.Add(conn.ConnectionId))
                sessionPairs.Add((conn.SourceGuid, conn.TargetGuid));
        }

        if (_transitConnQuery.TryComp(router.Owner, out var transit))
        {
            foreach (var (connId, routeRef) in transit.Connections)
            {
                if (ids.Add(connId))
                    sessionPairs.Add((routeRef.SourceGuid, routeRef.TargetGuid));
            }
        }

        foreach (var id in ids)
            CloseConnection(router.Owner, id, reason);

        foreach (var (srcGuid, dstGuid) in sessionPairs)
        {
            if (!string.IsNullOrEmpty(srcGuid) && !string.IsNullOrEmpty(dstGuid))
                TerminateSessionsForConnection(srcGuid, dstGuid);
        }
    }

    private void NotifyEndpointConnectionClosed(ActiveNetworkConnectionEndpointRecord rec, string reason)
    {
        if (!Exists(rec.LocalUid) || TerminatingOrDeleted(rec.LocalUid))
            return;

        var compUid = UnwrapComputerEntity(rec.LocalUid);

        if (rec.IsInitiator &&
            rec.ProgramUid is { Valid: true } progUid &&
            IsServiceSubscriptionType(rec.ConnectionType) &&
            _serviceSubQuery.TryComp(compUid, out var subs))
        {
            var peerComp = UnwrapComputerEntity(rec.PeerUid);
            foreach (var entry in subs.Subscriptions)
            {
                if (entry.ProgramUid == progUid &&
                    entry.ServiceType == rec.ConnectionType &&
                    entry.BoundServerUid is { Valid: true } boundSrv &&
                    (boundSrv == rec.PeerUid || UnwrapComputerEntity(boundSrv) == peerComp))
                {
                    entry.BoundServerUid = null;
                    TryBindServiceSubscription(compUid, entry, notifyOnChange: false, reason: reason);
                    RaiseServiceSubscriptionChanged(progUid, rec.ConnectionType, compUid, entry.BoundServerUid, reason);
                    break;
                }
            }
        }

        var ev = new NetworkConnectionClosedEvent(
            rec.ConnectionId,
            rec.LocalUid,
            rec.PeerUid,
            rec.RouterUid,
            rec.ConnectionType,
            rec.ProgramUid,
            reason);

        if (_computerQuery.HasComp(compUid))
        {
            _computer.RelayEvent(compUid, ref ev);
        }
        else
        {
            RaiseLocalEvent(rec.LocalUid, ref ev);
        }
    }

    private static NetworkConnectionType ParseConnectionType(string tag) => tag.ToUpperInvariant() switch
    {
        "CMD" => NetworkConnectionType.Command,
        "DOWNLOAD" => NetworkConnectionType.FileDownload,
        "UPLOAD" => NetworkConnectionType.FileUpload,
        "DELETE" => NetworkConnectionType.FileDelete,
        "CAM" => NetworkConnectionType.CameraFeed,
        "DEVCTRL" => NetworkConnectionType.DeviceControl,
        "SSH" => NetworkConnectionType.Ssh,
        "SCREEN" => NetworkConnectionType.ScreenShare,
        "SVC" => NetworkConnectionType.ServiceRequest,
        _ => NetworkConnectionType.Generic
    };

    public void CloseConnectionById(Entity<NetworkRouterComponent> router, string connectionId)
    {
        var sessionPairs = new List<(string SrcGuid, string DstGuid)>();
        foreach (var rec in router.Comp.ActiveConnections)
        {
            if (string.Equals(rec.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                sessionPairs.Add((rec.SourceGuid, rec.TargetGuid));
        }

        if (_transitConnQuery.TryComp(router.Owner, out var transit) &&
            transit.Connections.TryGetValue(connectionId, out var routeRef))
        {
            sessionPairs.Add((routeRef.SourceGuid, routeRef.TargetGuid));
        }

        CloseConnection(router.Owner, connectionId, "Connection terminated by router administrator.");

        foreach (var (srcGuid, dstGuid) in sessionPairs)
            TerminateSessionsForConnection(srcGuid, dstGuid);
    }

    public void BlacklistGuid(Entity<NetworkRouterComponent> router, string guid)
    {
        var clean = guid.Trim().ToUpperInvariant();
        if (router.Comp.BlacklistedGuids.Add(clean))

        _bandwidth.CancelTransfersForGuid(router, clean, "Device blacklisted on station router.");
        if (TryFindDeviceByGuid(clean, out var blacklistedUid))
            CloseConnectionsForDeviceOnRouter(router, blacklistedUid, "Device blacklisted on station router.");

        if (_transitConnQuery.TryComp(router.Owner, out var transit))
        {
            var transitIds = new List<string>();
            foreach (var (connId, routeRef) in transit.Connections)
            {
                if (string.Equals(routeRef.SourceGuid, clean, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(routeRef.TargetGuid, clean, StringComparison.OrdinalIgnoreCase))
                {
                    transitIds.Add(connId);
                }
            }

            foreach (var connId in transitIds)
                CloseConnection(router.Owner, connId, "Device blacklisted on intermediate station router.");
        }

        TerminateAllSessionsForGuid(clean);
    }

    public void UnblacklistGuid(Entity<NetworkRouterComponent> router, string guid)
    {
        var clean = guid.Trim().ToUpperInvariant();
        router.Comp.BlacklistedGuids.Remove(clean);
    }

    public void TerminateAllSessionsForGuid(string guid)
    {
        var screenSys = _remoteScreen;
        var visited = new HashSet<EntityUid>();

        void TerminateTerminal(EntityUid progUid, EntityUid? compUid, TerminalProgramComponent term, bool isLocalBlacklisted)
        {
            if (!visited.Add(progUid))
                return;

            var prevRemote = term.ConnectedRemoteGuid;
            EntityUid? prevTargetUid = prevRemote != null && TryFindDeviceByGuid(prevRemote, out var rt) ? rt : null;

            _terminal.SetConnectedRemoteGuid(progUid, term, null);
            term.IsScreenAttached = false;
            term.History.Add($"[NETWORK] Session terminated by router firewall ({guid} blacklisted).");

            if (prevTargetUid != null)
                screenSys.DetachViewer(progUid, targetComputerUid: prevTargetUid);

            if (isLocalBlacklisted)
                DetachComputerViewers(screenSys, progUid, compUid, prevTargetUid);

            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _terminal.UpdateTerminalUi(progUid);
        }

        if (TryFindDeviceByGuid(guid, out var directTarget))
        {
            screenSys.DetachViewer(EntityUid.Invalid, targetComputerUid: directTarget);
            _computer.ForEachRunningProgramOnHost<TerminalProgramComponent>(directTarget, (progUid, hostCompUid, term) =>
            {
                TerminateTerminal(progUid, hostCompUid, term, isLocalBlacklisted: true);
            }, onlyOpenUi: false);
        }

        var activeQuery = EntityQueryEnumerator<ActiveRemoteTerminalSessionComponent, TerminalProgramComponent, ProgramComponent>();
        while (activeQuery.MoveNext(out var progUid, out _, out var term, out var prog))
        {
            if (term.ConnectedRemoteGuid == guid)
                TerminateTerminal(progUid, prog.Computer, term, isLocalBlacklisted: false);
        }
    }

    private void TerminateSessionsForConnection(string srcGuid, string dstGuid)
    {
        var screenSys = _remoteScreen;
        var visited = new HashSet<EntityUid>();

        void TerminateMatchingOnEndpoint(string localGuid, string peerGuid)
        {
            if (!TryFindDeviceByGuid(localGuid, out var hostUid))
                return;

            _computer.ForEachRunningProgramOnHost<TerminalProgramComponent>(hostUid, (progUid, hostCompUid, term) =>
            {
                if (!visited.Add(progUid))
                    return;

                if (term.ConnectedRemoteGuid != peerGuid)
                    return;

                EntityUid? prevTargetUid = TryFindDeviceByGuid(peerGuid, out var rt) ? rt : null;

                _terminal.SetConnectedRemoteGuid(progUid, term, null);
                term.IsScreenAttached = false;
                term.History.Add("[NETWORK] Connection forcefully dropped by station router.");

                DetachComputerViewers(screenSys, progUid, hostCompUid, prevTargetUid);

                if (_ui.HasUi(progUid, ProgramUiKey.Key))
                    _terminal.UpdateTerminalUi(progUid);
            }, onlyOpenUi: false);
        }

        TerminateMatchingOnEndpoint(srcGuid, dstGuid);
        if (!string.Equals(srcGuid, dstGuid, StringComparison.OrdinalIgnoreCase))
            TerminateMatchingOnEndpoint(dstGuid, srcGuid);
    }

    private void DetachComputerViewers(ServerRemoteScreenSystem screenSys, EntityUid progUid, EntityUid? compUid, EntityUid? targetCompUid)
    {
        var actors = new HashSet<EntityUid>();
        if (TryComp<UserInterfaceComponent>(progUid, out var pUi))
        {
            foreach (var actorSet in pUi.Actors.Values)
            {
                foreach (var act in actorSet)
                    actors.Add(act);
            }
        }

        if (compUid is { } cUid && TryComp<UserInterfaceComponent>(cUid, out var cUi))
        {
            foreach (var actorSet in cUi.Actors.Values)
            {
                foreach (var act in actorSet)
                    actors.Add(act);
            }
        }

        foreach (var act in actors)
            screenSys.DetachViewer(progUid, act, targetCompUid);
    }
}
