---
name: computer-networking
description: >-
  USE FOR: Any C# task involving Oxyd computer networking, device discovery, routing,
  packet logging, or bandwidth transfers via NetworkRouterSystem (_router) and NetworkBandwidthSystem (_bandwidth).
---

# Oxyd Computer Networking (`NetworkRouterSystem` / `_router`)

All network discovery, routing, access checks, and connection tracking in `Content.Server._Oxyd.Computers` MUST go through `NetworkRouterSystem` (`[Dependency] private NetworkRouterSystem _router = default!;`).

**Never** use global `EntityQueryEnumerator<T>()` or `EntityLookupSystem` to find networked devices or servers, and **never** compare `FindNearestRouter(a) == FindNearestRouter(b)` manually — that breaks multi-router `RouterNetwork` topologies, router blacklists, `CanConnect`, and chunk-backed router caches.

---

## 1. Device Discovery & Caching

Use `_router` discovery methods instead of `EntityQueryEnumerator`:

| Method | Purpose |
| :--- | :--- |
| `GetReachableDevicesWithComp<TComp>(EntityUid originUid)` | Returns `List<Entity<TComp>>` of all devices with `TComp` reachable from `originUid` across its `RouterNetwork` (respects `CanConnect`, blacklists, and routes). Overloads: `out Entity<NetworkRouterComponent>? router`, or `NetworkConnectionCredentials` to filter by access. |
| `GetReachableDevicesByTag(EntityUid originUid, string groupingTag)` | Returns `List<EntityUid>` of reachable devices matching `groupingTag` (case-insensitive) using `RouterNetwork.TagBuckets`. |
| `GetReachableDevicesByTagWithComp<TComp>(EntityUid originUid, string groupingTag, ...)` | Same as above, filtered to entities with `TComp` (with optional `NetworkConnectionCredentials`, `FileSystemComponent` access file, `IdCardUid`, or `AccessTags`). |
| `GetCachedDevicesForRouterWithComp<TComp>(Entity<NetworkRouterComponent> router, float maxRange, EntityUid? fallbackOrigin)` | Single-router cache lookup (used internally and for single-router / debug-nullspace fallback). |
| `QueryDiscoverableDevices(...)` | High-level DTO query used by NetNavigator UI. |

### Caching by Component Type or Tag
Router caches (`RouterDeviceCacheComponent`) maintain two fast-lookup indices:
1. **By Component Type (`CachedDevicesByCompType` / `RouterNetwork.CompTypeBuckets`)**:
   - Populated via `ComponentTypeSubscriptionHelper` for all types in `_indexedCompTypes`.
   - When adding a new component type that will be queried via `GetReachableDevicesWithComp<TComp>()`, either:
     - Implement `IRouterIndexedComponent` (`Content.Shared._Oxyd.Computers.Network`) on the component (preferred for `_Oxyd` components), or
     - Add `typeof(TComp)` to `StaticIndexedComponentTypes` in `NetworkRouterSystem.cs` (for upstream/shared components you shouldn't modify).
   - If a type is not indexed, `RouterNetwork.GetBucketsForCompType` falls back to scanning `DeviceBuckets`.
2. **By Grouping Tag (`CachedDevicesByTag` / `RouterNetwork.TagBuckets`)**:
   - Populated from `GetDeviceGroupingTags(deviceUid)`. Call `UpdateDeviceGroupingTags(deviceUid)` if a device's tags change dynamically, and query with `GetReachableDevicesByTag*`.

---

## 2. Endpoint Resolution, Status & Identity

- `UnwrapComputerEntity(EntityUid uid)` — If `uid` is an `EmbeddedComputerHostComponent`, returns its `ComputerEntity`; otherwise returns `uid`. Always unwrap before checking `OxydComputerComponent` / NICs / GUIDs.
- `ResolveComputerFromProgram(EntityUid uid)` — Resolves the host `OxydComputerComponent` entity from a `ProgramComponent` entity.
- `HasActiveNetworkCard(EntityUid uid)` — Checks if the computer has an operational/installed NIC.
- `IsNetworkConnected(EntityUid uid)` — Checks NIC, computer power/wire state, and reachability to an operational router.
- `IsRouterOperational(EntityUid routerHostOrComp)` — Checks whether a router host/comp is booted, powered, and un-cut.
- `IsGuidBlacklisted(EntityUid contextUid, string guid)` — Checks router blacklist for `guid`.
- `EnsureDeviceGuid(EntityUid uid)` / `TryFindDeviceByGuid(string guid, out EntityUid foundUid)` — Persistent GUID assignment and lookup.
- `ResolveDns(EntityUid origin, string serviceName)` — Resolves a DNS name/protocol (e.g. `"DownloadService"`) on `origin`'s router to a target GUID.

---

## 3. Router & Multi-Router Topology

- `FindNearestRouter(EntityUid origin)` — Returns the closest operational `Entity<NetworkRouterComponent>?` covering `origin` (honoring blacklists and SSID/password credentials; includes `#if DEBUG` nullspace fallback).
- `FindClosestRouterForDevice(EntityUid deviceUid, float maxRange)` — Finds the closest operational router for a target device.
- `GetRoutersCoveringEntity(EntityUid entity, ...)` — Lists all routers whose range covers `entity`.
- `GetRouterNetwork(EntityUid routerUid)` / `GetNetworkForDevice(EntityUid deviceUid)` — Returns the consolidated `RouterNetwork` connected component.
- `LinkRouters(routerA, routerB)` / `UnlinkRouters(routerA, routerB)` — Links/unlinks peer routers and marks topology dirty (`MarkRouterNetworkTopologyDirty`).

---

## 4. Connectivity, Routing & Access Control

- `CanConnect(Entity<NetworkRouterComponent> router, EntityUid deviceUid)` — Checks whether `router` can physically/logically reach `deviceUid` (range, chunk/mobile status, blacklist).
- `CanConnect(EntityUid sourceUid, EntityUid targetUid, out sharedRouter, out route, out error)` — Validates full source-to-target connectivity and computes `RouterRoute`.
- `AreEndpointsConnected(EntityUid sourceUid, EntityUid targetUid, out sharedRouter, [out route], out error)` — Verifies both endpoints have active NICs, are powered/booted, and have a valid un-blacklisted route.
- `TryFindRoute(EntityUid sourceUid, EntityUid targetUid, out RouterRoute? route, out string error)` — Computes shortest-path `RouterRoute` (`Hops`, `StartRouter`, `EndRouter`, `TransitRouters`) across `RouterNetwork`, rejecting hops with blacklisted GUIDs.
- `IsRouteValid(RouterRoute route, EntityUid sourceUid, EntityUid targetUid)` — Re-validates an existing route.
- `HasDeviceAccess(EntityUid deviceUid, NetworkConnectionCredentials credentials)` — Validates `AccessFile`, `IdCardUid`, `AccessTags`, or `AllowPublicRead` against the target's `AccessReaderComponent` / lock state.
- `AttemptConnection(sourceUid, targetUid, connectionType, credentials, out connectionId, out sharedRouter, [out route], out error, registerPersistentConnection = true)` — Full connection handshake: validates route, outbound/inbound `NetworkConnectionType` permissions, remote-control/host-lock/auth rules, and optionally registers a persistent routed connection.

---

## 5. Active Connections, Packets & Bandwidth

### Connection Lifecycle (`NetworkRouterSystem`)
- `RegisterRoutedConnection(connectionId, sourceUid, targetUid, sourceGuid, targetGuid, connectionType, description, route, programUid, connectionTypeTag)` — Registers `ActiveConnections` on start/end routers and transit refs on middle-man `TransitRouters`.
- `RegisterActiveConnection(origin, sourceGuid, targetGuid, connectionType, description)` / `UnregisterActiveConnection(origin, connectionId)`
- `HasActiveConnection(sourceUid, targetUid, NetworkConnectionType? connectionType = null)`
- `CloseConnection(routerUid, connectionId, reason)` / `CloseConnectionById(router, connectionId)` / `CloseConnectionsBetween(sourceUid, targetUid, reason, connectionType)` / `CloseAllConnectionsForEntity(entityUid, reason)`
- `RecordAndValidatePacket(EntityUid sender, EntityUid target, NetworkDataPacket packet)` — Logs packet to routers and validates rate limits / active connection state.

### Bandwidth & Queued Transfers (`NetworkBandwidthSystem` / `_bandwidth`)
- `StorePacket(...)` / `LogPacketToRouters(pkt, senderUid)` / `LogPacketToSpecificRouter(router, pkt)` — Records `NetworkDataPacket`s for packet sniffers (`RouterPacketRecordedEvent`).
- `EnqueueRouterTransfer(router, QueuedRouterTransfer)` — Queues bandwidth-throttled file/data transfers on a router.
- `HasActiveTransferForProgram(programUid)` / `GetTransfersForProgram(programUid)` / `CancelTransfersForProgram(programUid, reason)` / `CancelTransfersForEndpoint(endpointUid, reason)`.
- `GetEffectiveTransferRateBps(...)` / `RecordDataTransmitted(...)` / `RecordScreenSharingBandwidth(...)`.
