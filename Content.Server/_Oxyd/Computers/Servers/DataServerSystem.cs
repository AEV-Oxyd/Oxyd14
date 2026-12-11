using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Chat.Managers;
using Content.Server.CrewManifest;
using Content.Server.MassMedia.Systems;
using Content.Server.Power.EntitySystems;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Content.Shared.Access.Systems;
using Content.Shared.CriminalRecords;
using Content.Shared.DeviceNetwork.Events;
using Content.Shared.DeviceNetwork.Systems;
using Content.Shared.GameTicking;
using Content.Shared.Ghost.Components;
using Content.Shared.Humanoid;
using Content.Shared.Lock;
using Content.Shared.Mind.Components;
using Content.Shared.Security;
using Content.Shared.StationRecords;
using Content.Shared.StationRecords.Systems;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server._Oxyd.Computers.Servers;

/// <summary>
/// Physical mainframe server hosting station repository files, blueprints, executables (.nte),
/// and databases on its physical hard drive entity.
/// </summary>
public sealed partial class DataServerSystem : EntitySystem
{
    [Dependency] private DeviceNetworkSystem _deviceNet = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private PowerReceiverSystem _power = default!;
    [Dependency] private MetaDataSystem _meta = default!;
    [Dependency] private ServerStationSystem _station = default!;
    [Dependency] private CrewManifestSystem _crewManifest = default!;
    [Dependency] private StationRecordsSystem _records = default!;
    [Dependency] private NewsSystem _news = default!;
    [Dependency] private SharedIdCardSystem _idCard = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private IChatManager _chat = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    [Dependency] private EntityQuery<DataServerComponent> _serverQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<TerminalProgramComponent> _terminalQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;

    public const string GpsServiceId = "GpsService";

    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";
    private const string PasswordAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int ShiftStartPasswordLength = 8;
    private const int MaxDownloadAccessRules = 128;
    private const int MaxDownloadAccessTagsPerRule = 32;
    private const int MaxDownloadAccessPathLength = 192;

#if DEBUG
    private static readonly EntProtoId DebugDataServerPrototype = "BaseDataServer";
    public const string DebugServerName = "DEV DEBUG SERVER";

    private EntityUid _debugServerHost;
    private EntityUid _debugServerComp;
    private MapId _debugServerMapId = MapId.Nullspace;
    private bool _spawningDebugServer;
    private bool _ensuringDebugServer;
    private bool _flushingEntities;

    private MapId ResolveDebugServerMapId()
    {
        foreach (var station in _station.GetStationsSet())
        {
            if (TryComp<Content.Shared.Station.Components.StationDataComponent>(station, out var stData))
            {
                foreach (var grid in stData.Grids)
                {
                    if (Exists(grid))
                    {
                        var mapId = Transform(grid).MapID;
                        if (mapId != MapId.Nullspace)
                            return mapId;
                    }
                }
            }
        }

        foreach (var mapId in _map.GetAllMapIds())
        {
            if (mapId != MapId.Nullspace)
                return mapId;
        }

        if (_debugServerMapId == MapId.Nullspace || !_map.MapExists(_debugServerMapId))
            _map.CreateMap(out _debugServerMapId);

        return _debugServerMapId;
    }

    public void EnsureDebugServerOnMap(MapId targetMapId)
    {
        if (targetMapId == MapId.Nullspace || !Exists(_debugServerHost) || TerminatingOrDeleted(_debugServerHost))
            return;

        if (Transform(_debugServerHost).MapID != targetMapId)
            EntityManager.System<SharedTransformSystem>().SetMapCoordinates(_debugServerHost, new MapCoordinates(10000f, 10000f, targetMapId));
    }
#endif

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<DataServerComponent, MapInitEvent>(OnDataServerMapInit);

#if DEBUG
        EntityManager.BeforeEntityFlush += OnBeforeEntityFlush;
        EntityManager.AfterEntityFlush += OnAfterEntityFlush;
#endif
    }

    private void OnDataServerMapInit(Entity<DataServerComponent> ent, ref MapInitEvent args)
    {
        EnforceUniqueNetworkProtocols(ent);
        EnsureShiftStartPassword(ent.Owner);
        EnsureInitialRecordSlotsPrefilled(ent.Owner, ent.Comp);
        EnsureDownloadAccessComponent(ent.Owner);
    }

    private void EnforceUniqueNetworkProtocols(Entity<DataServerComponent> ent)
    {
        if (ent.Comp.ServerProtocols.Count == 0 || IsDebugFallbackServer(ent.Owner))
            return;

        List<string>? toRemove = null;
        foreach (var protoId in ent.Comp.ServerProtocols)
        {
            if (_router.IsUniqueNetworkService(protoId) &&
                _router.HasOtherServerWithServiceOnNetwork(ent.Owner, protoId, out _))
            {
                toRemove ??= new List<string>();
                toRemove.Add(protoId);
            }
        }

        if (toRemove == null)
            return;

        foreach (var protoId in toRemove)
            ent.Comp.ServerProtocols.Remove(protoId);

        Dirty(ent);
        _router.UpdateDeviceGroupingTags(ent.Owner);
    }

    public void EnsureShiftStartPassword(EntityUid serverHostOrComp)
    {
        EntityUid compUid;
        if (TryComp<EmbeddedComputerHostComponent>(serverHostOrComp, out var host))
        {
            if (!_computer.EnsureComputerBoundToHost((serverHostOrComp, host), out compUid))
                return;
        }
        else if (_computerQuery.HasComp(serverHostOrComp))
        {
            compUid = serverHostOrComp;
        }
        else
        {
            return;
        }

        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        if (!string.IsNullOrEmpty(comp.SshPassword) || !string.IsNullOrEmpty(comp.LockPassword))
            return;

        var chars = new char[ShiftStartPasswordLength];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = PasswordAlphabet[_random.Next(PasswordAlphabet.Length)];

        var password = new string(chars);
        comp.SshPassword = password;
        Dirty(compUid, comp);

#if DEBUG
        if (!_spawningDebugServer && !IsDebugFallbackServer(serverHostOrComp))
        {
            var guid = _router.EnsureDeviceGuid(compUid);
            _chat.DispatchServerAnnouncement($"[DEBUG] Data Server '{MetaData(serverHostOrComp).EntityName}' [{guid}] password: {password}");
        }
#endif
    }

    public void EnsureInitialRecordSlotsPrefilled(EntityUid uid, DataServerComponent? srv = null)
    {
        if (!_serverQuery.Resolve(uid, ref srv, false) || srv.RecordSlotsPrefilled || !srv.AutoSyncRecords || IsDebugFallbackServer(uid))
            return;

        var driveUid = GetServerDrive(uid, out var fs);
        if (driveUid == null || fs == null)
            return;

        var station = _station.GetOwningStation(uid)
                      ?? (Transform(uid).GridUid is { } uidGrid ? _station.GetOwningStation(uidGrid) : null)
                      ?? _station.GetStationsSet().FirstOrDefault();
        var targets = new (string Path, string TableName, string Name)[]
        {
            (CrewManifestProgramComponent.CacheFilePath, "crew_manifest", "crew_manifest"),
            (StationRecordsProgramComponent.CacheFilePath, "station_records", "station_records"),
            (CriminalRecordsProgramComponent.CacheFilePath, "criminal_records", "criminal_records")
        };

        foreach (var (path, tableName, fileName) in targets)
        {
            if (fs.Files.ContainsKey(path))
                continue;

            var liveHash = "EMPTY";
            var data = station != EntityUid.Invalid
                ? BuildLiveRecordSnapshot(path, station, out liveHash, out _, out _, out _)
                : null;
            if (string.IsNullOrEmpty(liveHash))
                liveHash = "EMPTY";

            data ??= new Dictionary<string, string>();
            var db = new DatabaseVirtualFile(data)
            {
                Name = fileName,
                Extension = "db",
                Directory = "/records/",
                TableName = tableName
            };
            RecordsDbCodec.EnsurePrefilledSlots(db, srv.PrefilledRecordSlots);
            db.SetEntry("__source_hash", liveHash);
            db.Size = Math.Max(128, db.Data.Count * 48);
            _fileSystem.TryWriteFile(driveUid.Value, db, fs);
        }

        srv.RecordSlotsPrefilled = true;
    }

#if DEBUG
    public override void Shutdown()
    {
        base.Shutdown();
        EntityManager.BeforeEntityFlush -= OnBeforeEntityFlush;
        EntityManager.AfterEntityFlush -= OnAfterEntityFlush;
    }

    private void OnBeforeEntityFlush()
    {
        _flushingEntities = true;
        _debugServerHost = EntityUid.Invalid;
        _debugServerComp = EntityUid.Invalid;
        _debugServerMapId = MapId.Nullspace;
    }

    private void OnAfterEntityFlush()
    {
        _flushingEntities = false;
    }

    [SubscribeLocalEvent]
    private void OnRoundRestartCleanup(RoundRestartCleanupEvent ev)
    {
        _debugServerHost = EntityUid.Invalid;
        _debugServerComp = EntityUid.Invalid;
        _debugServerMapId = MapId.Nullspace;
    }

    [SubscribeLocalEvent]
    private void OnPlayerSpawnCompleteDebug(PlayerSpawnCompleteEvent ev)
    {
        if (_flushingEntities || ev.Player == null)
            return;

        if (!TryEnsureDebugRepositoryServer(out _, out var dbgCompUid, out _, out _))
            return;

        if (!_computerQuery.TryComp(dbgCompUid, out var dbgComp) || string.IsNullOrEmpty(dbgComp.SshPassword))
            return;

        var guid = _router.EnsureDeviceGuid(dbgCompUid);
        _chat.DispatchServerMessage(
            ev.Player,
            $"[DEBUG] {DebugServerName} [{guid}] — Password: {dbgComp.SshPassword} (connect with SystemAdmin ID + Password)");
    }
#endif

    public bool IsDebugFallbackServer(EntityUid uid)
    {
#if DEBUG
        return uid != EntityUid.Invalid &&
            (uid == _debugServerHost || uid == _debugServerComp || HasComp<DebugFallbackNetworkEntityComponent>(uid));
#else
        return false;
#endif
    }

    public bool TryGetDataServer(EntityUid hostOrComp, out Entity<DataServerComponent> server)
    {
        if (_serverQuery.TryComp(hostOrComp, out var direct))
        {
            server = (hostOrComp, direct);
            return true;
        }

        if (_computerQuery.TryComp(hostOrComp, out var comp) &&
            comp.HostMachine is { Valid: true } hostUid &&
            _serverQuery.TryComp(hostUid, out var hostSrv))
        {
            server = (hostUid, hostSrv);
            return true;
        }

        server = default;
        return false;
    }

    public bool HasRemoteCredentialsConfigured(EntityUid serverHostOrComp)
    {
        if (!TryGetDataServer(serverHostOrComp, out _))
            return false;

        var sCompUid = _router.UnwrapComputerEntity(serverHostOrComp);
        return _computerQuery.TryComp(sCompUid, out var sComp) &&
               (!string.IsNullOrEmpty(sComp.SshPassword) ||
                !string.IsNullOrEmpty(sComp.LockPassword) ||
                !string.IsNullOrEmpty(sComp.LockKeySecret));
    }

    public bool HasSystemAdminAccess(EntityUid clientCompUid, EntityUid? actor)
    {
        var cUid = _router.UnwrapComputerEntity(clientCompUid);
        return _computer.HasAnyAccessTag(
            cUid,
            actor,
            new[] { SystemAdminAccess },
            out _,
            includeSystemAdmin: true);
    }

    public bool CanAuthenticateRemotely(EntityUid serverHostOrComp)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return true;

        return srv.Comp.AllowRemoteAuth || HasRemoteCredentialsConfigured(serverHostOrComp);
    }

    public bool IsClientAuthenticatedToServer(EntityUid clientCompUid, EntityUid serverHostOrComp)
    {
        var cUid = _router.UnwrapComputerEntity(clientCompUid);
        var sUid = _router.UnwrapComputerEntity(serverHostOrComp);
        if (cUid == sUid)
            return true;

        if (!CanAuthenticateRemotely(serverHostOrComp))
            return false;

        var sGuid = _router.EnsureDeviceGuid(sUid);
        if (!_computerQuery.TryComp(cUid, out var cComp))
            return false;

        if (cComp.AuthenticatedRemoteServerGuids.Contains(sGuid))
            return true;

        foreach (var progUid in cComp.RunningPrograms)
        {
            if (_terminalQuery.TryComp(progUid, out var term) &&
                !term.IsPhysicalLink &&
                term.ConnectedRemoteGuid != null &&
                term.ConnectedRemoteGuid.Equals(sGuid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsFilePublicAccess(EntityUid serverHostOrComp, VirtualFile file)
    {
        if (file.IsPublic.HasValue)
            return file.IsPublic.Value;

        if (TryGetDataServer(serverHostOrComp, out var srv) && !srv.Comp.AcceptsPublicReads)
            return false;

        if (file is ProgramVirtualFile or RecipeBlueprintFile)
            return true;

        var fullPath = file.FullPath;
        return fullPath.StartsWith("/repo/", StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith("/bin/", StringComparison.OrdinalIgnoreCase) ||
               fullPath.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase) ||
               fullPath.Equals("/records/manifest.db", StringComparison.OrdinalIgnoreCase) ||
               fullPath.Equals(WantedListProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ensures the DataServer's <see cref="DataServerDownloadAccessComponent"/> has been seeded with
    /// initial download access rules from hosted <see cref="ProgramVirtualFile"/> prototypes.
    /// </summary>
    public DataServerDownloadAccessComponent EnsureDownloadAccessComponent(EntityUid serverHostOrComp)
    {
        var serverUid = TryGetDataServer(serverHostOrComp, out var srv) ? srv.Owner : serverHostOrComp;
        var accessComp = EnsureComp<DataServerDownloadAccessComponent>(serverUid);
        if (accessComp.DefaultsSeeded)
            return accessComp;

        accessComp.DefaultsSeeded = true;

        // Normalize any prototype-configured paths in AccessRules, DisabledFiles, and AllowedFiles.
        if (accessComp.AccessRules.Count > 0)
        {
            var normalizedRules = new Dictionary<string, List<ProtoId<AccessLevelPrototype>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, tags) in accessComp.AccessRules)
            {
                var normKey = key.StartsWith('/') ? SharedFileSystemSystem.NormalizePath(key) : key.Trim();
                if (!string.IsNullOrWhiteSpace(normKey))
                    normalizedRules[normKey] = tags;
            }
            accessComp.AccessRules = normalizedRules;
        }

        if (accessComp.DisabledFiles.Count > 0)
        {
            var normalizedDisabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in accessComp.DisabledFiles)
            {
                var norm = SharedFileSystemSystem.NormalizePath(path);
                if (!string.IsNullOrWhiteSpace(norm))
                    normalizedDisabled.Add(norm);
            }
            accessComp.DisabledFiles = normalizedDisabled;
        }

        if (accessComp.AllowedFiles.Count > 0)
        {
            var normalizedAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in accessComp.AllowedFiles)
            {
                var norm = SharedFileSystemSystem.NormalizePath(path);
                if (!string.IsNullOrWhiteSpace(norm))
                    normalizedAllowed.Add(norm);
            }
            accessComp.AllowedFiles = normalizedAllowed;
        }

        var compUid = _router.UnwrapComputerEntity(serverUid);
        if (_fileSystem.TryFindFileSystem(compUid, out _, out var fsComp) && fsComp != null)
        {
            foreach (var (path, file) in fsComp.Files)
            {
                if (file is not ProgramVirtualFile pvf ||
                    string.IsNullOrWhiteSpace(pvf.ProgramId) ||
                    !_proto.TryIndex<EntityPrototype>(pvf.ProgramId, out var progProto) ||
                    !progProto.TryComp<ProgramComponent>(out var defProg, EntityManager.ComponentFactory) ||
                    defProg.RequiredDownloadAccess.Count == 0)
                {
                    continue;
                }

                var normPath = SharedFileSystemSystem.NormalizePath(path);
                if (!accessComp.AccessRules.ContainsKey(normPath))
                    accessComp.AccessRules[normPath] = new List<ProtoId<AccessLevelPrototype>>(defProg.RequiredDownloadAccess);
            }
        }

        return accessComp;
    }

    public IReadOnlyList<ProtoId<AccessLevelPrototype>> GetRequiredDownloadAccess(EntityUid serverHostOrComp, VirtualFile file)
    {
        var accessComp = EnsureDownloadAccessComponent(serverHostOrComp);
        var normPath = SharedFileSystemSystem.NormalizePath(file.FullPath);

        if (accessComp.AccessRules.TryGetValue(normPath, out var byPath))
            return byPath;

        if (file is ProgramVirtualFile pvf && !string.IsNullOrWhiteSpace(pvf.ProgramId))
        {
            if (accessComp.AccessRules.TryGetValue(pvf.ProgramId, out var byProto))
                return byProto;

            if (_proto.TryIndex<EntityPrototype>(pvf.ProgramId, out var progProto) &&
                progProto.TryComp<ProgramComponent>(out var defProg, EntityManager.ComponentFactory) &&
                defProg.RequiredDownloadAccess.Count > 0)
            {
                var seeded = new List<ProtoId<AccessLevelPrototype>>(defProg.RequiredDownloadAccess);
                accessComp.AccessRules[normPath] = seeded;
                return seeded;
            }
        }

        return Array.Empty<ProtoId<AccessLevelPrototype>>();
    }

    public bool SetDownloadAccessRule(EntityUid serverHostOrComp, string filePath, List<ProtoId<AccessLevelPrototype>> tags)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return false;

        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath) || normPath.Length > MaxDownloadAccessPathLength)
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        if (!accessComp.AccessRules.ContainsKey(normPath) && accessComp.AccessRules.Count >= MaxDownloadAccessRules)
            return false;

        var validTags = new List<ProtoId<AccessLevelPrototype>>();
        foreach (var tag in tags.Distinct())
        {
            if (validTags.Count >= MaxDownloadAccessTagsPerRule)
                break;
            if (_proto.HasIndex(tag))
                validTags.Add(tag);
        }

        accessComp.AccessRules[normPath] = validTags;
        return true;
    }

    public bool AddDownloadAccessTag(EntityUid serverHostOrComp, string filePath, ProtoId<AccessLevelPrototype> tag)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv) || !_proto.HasIndex(tag))
            return false;

        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath) || normPath.Length > MaxDownloadAccessPathLength)
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        if (!accessComp.AccessRules.TryGetValue(normPath, out var list))
        {
            if (accessComp.AccessRules.Count >= MaxDownloadAccessRules)
                return false;
            list = new List<ProtoId<AccessLevelPrototype>>();
            accessComp.AccessRules[normPath] = list;
        }

        if (!list.Contains(tag))
        {
            if (list.Count >= MaxDownloadAccessTagsPerRule)
                return false;
            list.Add(tag);
        }
        return true;
    }

    public bool RemoveDownloadAccessTag(EntityUid serverHostOrComp, string filePath, ProtoId<AccessLevelPrototype> tag)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (!accessComp.AccessRules.TryGetValue(normPath, out var list))
            return false;

        return list.Remove(tag);
    }

    public bool ClearDownloadAccessRule(EntityUid serverHostOrComp, string filePath)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return false;

        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath) || normPath.Length > MaxDownloadAccessPathLength)
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        if (!accessComp.AccessRules.ContainsKey(normPath) && accessComp.AccessRules.Count >= MaxDownloadAccessRules)
            return false;

        accessComp.AccessRules[normPath] = new List<ProtoId<AccessLevelPrototype>>();
        return true;
    }

    public Dictionary<string, List<ProtoId<AccessLevelPrototype>>> GetAllDownloadAccessRules(EntityUid serverHostOrComp)
    {
        var result = new Dictionary<string, List<ProtoId<AccessLevelPrototype>>>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return result;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        foreach (var (path, tags) in accessComp.AccessRules)
            result[path] = new List<ProtoId<AccessLevelPrototype>>(tags);

        return result;
    }

    public bool IsFileAvailableForDownload(EntityUid serverHostOrComp, string filePath)
    {
        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath))
            return false;

        var accessComp = EnsureDownloadAccessComponent(serverHostOrComp);
        if (accessComp.DisabledFiles.Contains(normPath))
            return false;

        if (accessComp.WhitelistOnly)
            return accessComp.AllowedFiles.Contains(normPath);

        return true;
    }

    public bool SetFileAvailableForDownload(EntityUid serverHostOrComp, string filePath, bool available)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return false;

        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath) || normPath.Length > MaxDownloadAccessPathLength)
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        if (available)
        {
            accessComp.DisabledFiles.Remove(normPath);
            if (accessComp.WhitelistOnly)
                accessComp.AllowedFiles.Add(normPath);
        }
        else
        {
            accessComp.DisabledFiles.Add(normPath);
            accessComp.AllowedFiles.Remove(normPath);
        }

        return true;
    }

#if DEBUG
    /// <summary>
    /// Ensures the #if DEBUG fallback central server ("DEV DEBUG SERVER") is spawned, booted, and populated.
    /// </summary>
    public void EnsureDebugRepositoryServer()
    {
        TryEnsureDebugRepositoryServer(out _, out _, out _, out _);
    }
#endif

    [SubscribeLocalEvent]
    private void OnServiceRequest(Entity<DataServerComponent> ent, ref DeviceNetworkPacketEvent<ServiceRequestPayload> args)
    {
        if (!_router.IsRouterOperational(ent.Owner) || !_router.HasActiveNetworkCard(ent.Owner))
            return;

        if (!ent.Comp.AcceptsPublicReads && args.Data.AuthToken != ent.Comp.NetworkMasterKey)
            return;

        if (!ent.Comp.ServerProtocols.Contains(args.Data.ServiceName))
            return;

        var driveUid = GetServerDrive(ent.Owner, out var fs);
        if (driveUid == null || fs == null)
            return;

        if (!HasRequiredAppsForService(fs, args.Data.ServiceName))
            return;

        if (args.Data.ServiceName == "ManifestService")
        {
            var station = _station.GetOwningStation(ent.Owner) ?? _station.GetStationsSet().FirstOrDefault();
            if (!_fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, CrewManifestProgramComponent.CacheFilePath, out var manifestFile, fs) &&
                !_fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, "/records/manifest.db", out manifestFile, fs) &&
                station != EntityUid.Invalid)
            {
                var snap = BuildLiveRecordSnapshot(CrewManifestProgramComponent.CacheFilePath, station, out var liveHash, out var tableName, out var dir, out var name);
                if (snap != null)
                {
                    snap["__source_hash"] = liveHash;
                    manifestFile = new DatabaseVirtualFile(snap)
                    {
                        Name = name,
                        Extension = "db",
                        Directory = dir,
                        TableName = tableName,
                        Size = Math.Max(128, snap.Count * 64)
                    };
                    _fileSystem.TryWriteFile(driveUid.Value, manifestFile, fs);
                }
            }

            if (manifestFile != null)
            {
                var content = manifestFile.ToKeyValuePayloadString();
                var senderAddr = args.SenderAddress;
                var freq = args.Frequency;
                var authToken = args.Data.AuthToken;
                var dir = manifestFile.Directory;
                var name = manifestFile.Name;
                var ext = manifestFile.Extension;
                var size = Math.Max(64, manifestFile.Size);

                var router = _router.FindNearestRouter(ent.Owner);
                if (router != null && Exists(args.Sender))
                {
                    var dstComp = _router.UnwrapComputerEntity(args.Sender);
                    _bandwidth.EnqueueRouterTransfer(router.Value, new QueuedRouterTransfer
                    {
                        Protocol = "DEVNET/MANIFEST",
                        TargetPath = manifestFile.FullPath,
                        Description = "Manifest Sync",
                        IsUpload = true,
                        SourceCompUid = _router.UnwrapComputerEntity(ent.Owner),
                        TargetCompUid = dstComp,
                        TotalBytes = size,
                        OnCompleted = _ =>
                        {
                            if (!Exists(ent.Owner))
                                return;
                            var response = new FileTransferPayload
                            {
                                Path = dir,
                                FileName = name,
                                Extension = ext,
                                FileContent = content,
                                AuthToken = authToken
                            };
                            _deviceNet.SendPacket(ent.Owner, senderAddr, ref response, freq);
                        }
                    });
                }
                else
                {
                    _bandwidth.RecordDataTransmitted(ent.Owner, size, isUpload: true);
                    var response = new FileTransferPayload
                    {
                        Path = dir,
                        FileName = name,
                        Extension = ext,
                        FileContent = content,
                        AuthToken = authToken
                    };
                    _deviceNet.SendPacket(ent.Owner, senderAddr, ref response, freq);
                }
            }
        }
    }

    /// <summary>
    /// Resolves the online computer-backed network handler (protocol-matching DataServer computer,
    /// general DataServer computer, operational StationNetworkRouter computer, or #if DEBUG server computer)
    /// that serves local VFS copies of station databases.
    /// </summary>
    public bool TryFindRecordHostComputer(
        EntityUid originCompUid,
        string serviceProtocol,
        string filePath,
        out EntityUid hostUid,
        out EntityUid hostCompUid,
        [NotNullWhen(true)] out EntityUid? hostDriveUid,
        [NotNullWhen(true)] out FileSystemComponent? hostFs,
        out string error)
    {
        hostUid = EntityUid.Invalid;
        hostCompUid = EntityUid.Invalid;
        hostDriveUid = null;
        hostFs = null;
        error = string.Empty;

        if (!string.IsNullOrEmpty(serviceProtocol) &&
            TryGetDataServer(originCompUid, out var selfDs) &&
            selfDs.Comp.ServerProtocols.Contains(serviceProtocol) &&
            _fileSystem.TryFindFileSystem(selfDs.Owner, out var selfDrive, out var selfFs))
        {
            EnsureInitialRecordSlotsPrefilled(selfDs.Owner, selfDs.Comp);
            if (!HasRequiredAppsForService(selfFs, serviceProtocol))
            {
                error = $"Service '{serviceProtocol}' on {GetServerDisplayName(selfDs.Owner)} is missing required application(s).";
                return false;
            }

            hostUid = selfDs.Owner;
            hostCompUid = _router.UnwrapComputerEntity(selfDs.Owner);
            hostDriveUid = selfDrive;
            hostFs = selfFs;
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

        var router = _router.FindNearestRouter(originCompUid);

        // If the active router computer itself has a tampered local override for this file, it serves its own copy!
        if (router != null &&
            !_router.IsUsingDebugFallbackRouter(router.Value) &&
            _fileSystem.TryFindFileSystem(router.Value.Owner, out var rDrive, out var rFs) &&
            rFs.Files.TryGetValue(filePath, out var rRaw) &&
            rRaw is DatabaseVirtualFile rDb &&
            rDb.Data.TryGetValue("__tampered", out var rTamp) &&
            rTamp == "1")
        {
            hostUid = router.Value.Owner;
            hostCompUid = _router.UnwrapComputerEntity(router.Value.Owner);
            hostDriveUid = rDrive;
            hostFs = rFs;
            return true;
        }

        if (_router.IsNetworkConnected(originCompUid))
        {
            // 1. Prefer an online real DataServer computer tagged with this service protocol.
            //    Unique network services must resolve unambiguously via network DNS.
            string? missingAppServerName = null;
            if (!string.IsNullOrEmpty(serviceProtocol))
            {
                var isUniqueSvc = _router.IsUniqueNetworkService(serviceProtocol);
                var resolvedGuid = isUniqueSvc ? _router.ResolveDns(originCompUid, serviceProtocol) : null;
                if (!isUniqueSvc || !string.IsNullOrEmpty(resolvedGuid))
                {
                    foreach (var (uid, srvComp) in _router.GetReachableDevicesByTagWithComp<DataServerComponent>(originCompUid, serviceProtocol))
                    {
                        if (IsDebugFallbackServer(uid))
                            continue;

                        var cUid = _router.UnwrapComputerEntity(uid);
                        if (cUid == originCompUid)
                            continue;

                        if (isUniqueSvc &&
                            !string.Equals(_router.EnsureDeviceGuid(cUid), resolvedGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!_router.IsRouterOperational(uid) || !_router.HasActiveNetworkCard(cUid))
                            continue;

                        EnsureInitialRecordSlotsPrefilled(uid, srvComp);

                        if (!_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp))
                            continue;

                        if (!HasRequiredAppsForService(fsComp, serviceProtocol))
                        {
                            missingAppServerName ??= GetServerDisplayName(uid);
                            continue;
                        }

                        hostUid = uid;
                        hostCompUid = cUid;
                        hostDriveUid = dUid;
                        hostFs = fsComp;
                        return true;
                    }
                }
            }

            if (missingAppServerName != null)
            {
                error = $"Service '{serviceProtocol}' on {missingAppServerName} is missing required application(s).";
                return false;
            }

            // 2. Any online real DataServer computer with an HDD.
            foreach (var (uid, srvComp) in _router.GetReachableDevicesWithComp<DataServerComponent>(originCompUid))
            {
                if (IsDebugFallbackServer(uid))
                    continue;

                var cUid = _router.UnwrapComputerEntity(uid);
                if (cUid == originCompUid)
                    continue;

                if (!_router.IsRouterOperational(uid) || !_router.HasActiveNetworkCard(cUid))
                    continue;

                EnsureInitialRecordSlotsPrefilled(uid, srvComp);

                if (!_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp))
                    continue;

                hostUid = uid;
                hostCompUid = cUid;
                hostDriveUid = dUid;
                hostFs = fsComp;
                return true;
            }

            // 3. Operational real StationNetworkRouter computer acting as local network file handler!
            if (router != null &&
                !_router.IsUsingDebugFallbackRouter(router.Value) &&
                _fileSystem.TryFindFileSystem(router.Value.Owner, out var routerDrive, out var routerFs))
            {
                hostUid = router.Value.Owner;
                hostCompUid = _router.UnwrapComputerEntity(router.Value.Owner);
                hostDriveUid = routerDrive;
                hostFs = routerFs;
                return true;
            }
        }

#if DEBUG
        if (TryEnsureDebugRepositoryServer(out hostUid, out hostCompUid, out hostDriveUid, out hostFs))
            return true;
#else
        if (!_router.IsNetworkConnected(originCompUid))
        {
            error = "Station network router unreachable or blacklisted.";
            return false;
        }
#endif

        error = "No online Data Server or Router computer reachable on station network.";
        return false;
    }

    /// <summary>
    /// Retrieves a clone of the local record database stored on the network server/router computer's own HDD.
    /// Seeds the server/router computer's local copy from live station records on first access (or when live
    /// station records change and the host's local copy has not been manually edited/tampered).
    /// Always serves from the host computer's local VFS copy.
    /// </summary>
    public bool TryGetLocalRecordCopyFromHost(
        EntityUid originCompUid,
        string serviceProtocol,
        string filePath,
        EntityUid station,
        out EntityUid hostCompUid,
        [NotNullWhen(true)] out DatabaseVirtualFile? localCopy,
        out string error)
    {
        hostCompUid = EntityUid.Invalid;
        localCopy = null;

        if (!TryFindRecordHostComputer(originCompUid, serviceProtocol, filePath, out _, out hostCompUid, out var hostDriveUid, out var hostFs, out error))
            return false;

        var effectiveStation = station;
        if (effectiveStation == EntityUid.Invalid)
        {
            effectiveStation = _station.GetOwningStation(hostCompUid)
                               ?? (Transform(hostCompUid).GridUid is { } hostGrid ? _station.GetOwningStation(hostGrid) : null)
                               ?? _station.GetOwningStation(originCompUid)
                               ?? (Transform(originCompUid).GridUid is { } origGrid ? _station.GetOwningStation(origGrid) : null)
                               ?? _station.GetStationsSet().FirstOrDefault();
        }

        if (hostFs.Files.TryGetValue(filePath, out var existingRaw) && existingRaw is DatabaseVirtualFile existingDb)
        {
            var isTampered = existingDb.Data.TryGetValue("__tampered", out var tVal) && tVal == "1";
            var hasSourceHash = existingDb.Data.TryGetValue("__source_hash", out var prevHash);

            // Fast path: preserve tampered or manually created local copies without running an expensive
            // full-world humanoid/record snapshot scan.
            if (isTampered || !hasSourceHash)
            {
                localCopy = (DatabaseVirtualFile) existingDb.Clone();
                return true;
            }

            var liveSnapshot = BuildLiveRecordSnapshot(filePath, effectiveStation, out var liveHash, out var tableName, out var dir, out var name);
            if (prevHash == liveHash || liveSnapshot == null)
            {
                localCopy = (DatabaseVirtualFile) existingDb.Clone();
                return true;
            }

            // Station records updated naturally on an untampered seeded file -> refresh the host computer's local copy.
            var refreshed = new DatabaseVirtualFile(liveSnapshot)
            {
                Name = name,
                Extension = "db",
                Directory = dir,
                TableName = tableName,
                Size = Math.Max(128, liveSnapshot.Count * 64)
            };
            RecordsDbCodec.EnsurePrefilledSlots(refreshed);
            refreshed.SetEntry("__source_hash", liveHash);
            _fileSystem.TryWriteFile(hostDriveUid.Value, refreshed, hostFs);
            localCopy = (DatabaseVirtualFile) refreshed.Clone();
            return true;
        }

        // Respect deletions of prefilled DataServer /records/*.db files once initial prefill has completed.
        if (TryGetDataServer(hostCompUid, out var hostSrv) &&
            hostSrv.Comp.RecordSlotsPrefilled &&
            (filePath.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase) ||
             filePath.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase) ||
             filePath.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"Record database '{filePath}' not found on server.";
            return false;
        }

        // First access on this server/router computer: materialize its local VFS copy on its HDD!
        var seedSnapshot = BuildLiveRecordSnapshot(filePath, effectiveStation, out var seedHash, out var seedTableName, out var seedDir, out var seedName);
        var seedData = seedSnapshot ?? new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(seedHash))
            seedData["__source_hash"] = seedHash;

        var created = new DatabaseVirtualFile(seedData)
        {
            Name = seedName,
            Extension = "db",
            Directory = seedDir,
            TableName = seedTableName,
            Size = Math.Max(128, seedData.Count * 64)
        };
        _fileSystem.TryWriteFile(hostDriveUid.Value, created, hostFs);
        localCopy = (DatabaseVirtualFile) created.Clone();
        return true;
    }

    private Dictionary<string, string>? BuildLiveRecordSnapshot(
        string filePath,
        EntityUid station,
        out string sourceHash,
        out string tableName,
        out string dir,
        out string name)
    {
        sourceHash = string.Empty;
        tableName = "records";
        dir = "/records/";
        name = "records";

        if (filePath.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "crew_manifest";
            dir = "/records/";
            name = "crew_manifest";

            if (station == EntityUid.Invalid)
                return null;

            var (stName, liveEntries) = _crewManifest.GetCrewManifest(station);
            if (string.IsNullOrWhiteSpace(stName) && Exists(station))
                stName = MetaData(station).EntityName;

            var data = new Dictionary<string, string> { ["__station"] = stName };
            var sb = new StringBuilder(stName);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<string>();

            if (liveEntries?.Entries != null)
            {
                foreach (var entry in liveEntries.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name) || !seenNames.Add(entry.Name))
                        continue;

                    var row = $"{RecordsDbCodec.SanitizeField(entry.Name)}\t{RecordsDbCodec.SanitizeField(entry.JobTitle)}\t{RecordsDbCodec.SanitizeField(entry.JobPrototype)}\t{RecordsDbCodec.SanitizeField(entry.JobIcon)}";
                    rows.Add(row);
                }
            }

            foreach (var (_, gen) in _records.GetRecordsOfType<GeneralStationRecord>(station).OrderBy(r => r.Item1))
            {
                if (string.IsNullOrWhiteSpace(gen.Name) || !seenNames.Add(gen.Name))
                    continue;

                var row = $"{RecordsDbCodec.SanitizeField(gen.Name)}\t{RecordsDbCodec.SanitizeField(gen.JobTitle)}\t{RecordsDbCodec.SanitizeField(gen.JobPrototype)}\t{RecordsDbCodec.SanitizeField(gen.JobIcon)}";
                rows.Add(row);
            }

            // Also include living player/mind-inhabited or ID-carrying crew physically present on the station
            // (handles dev/sandbox spawns where StationRecords did not formally register the character).
            MapId? stationMap = null;
            if (TryComp<Content.Shared.Station.Components.StationDataComponent>(station, out var stData))
            {
                foreach (var stGrid in stData.Grids)
                {
                    if (Exists(stGrid))
                    {
                        stationMap = Transform(stGrid).MapID;
                        break;
                    }
                }
            }

            var mobQuery = EntityQueryEnumerator<HumanoidProfileComponent, MetaDataComponent>();
            while (mobQuery.MoveNext(out var mobUid, out _, out var mobMeta))
            {
                if (TerminatingOrDeleted(mobUid) || HasComp<GhostComponent>(mobUid))
                    continue;

                var mobStation = _station.GetOwningStation(mobUid);
                if (mobStation != null && mobStation != station)
                    continue;
                if (mobStation == null && (stationMap == null || Transform(mobUid).MapID != stationMap.Value))
                    continue;

                var hasMindOrActor = (TryComp<MindContainerComponent>(mobUid, out var mind) && mind.HasMind) ||
                                     HasComp<ActorComponent>(mobUid);
                var hasCard = _idCard.TryFindIdCard(mobUid, out var cardEnt) &&
                              !string.IsNullOrWhiteSpace(cardEnt.Comp.FullName);
                if (!hasMindOrActor && !hasCard)
                    continue;

                var personName = hasCard ? cardEnt!.Comp.FullName! : mobMeta.EntityName;
                if (string.IsNullOrWhiteSpace(personName) || !seenNames.Add(personName))
                    continue;

                var jobTitle = hasCard && !string.IsNullOrWhiteSpace(cardEnt!.Comp.LocalizedJobTitle)
                    ? cardEnt.Comp.LocalizedJobTitle!
                    : "Passenger";
                var jobIcon = hasCard && !string.IsNullOrWhiteSpace(cardEnt!.Comp.JobIcon.Id)
                    ? cardEnt.Comp.JobIcon.Id
                    : "JobIconPassenger";

                var row = $"{RecordsDbCodec.SanitizeField(personName)}\t{RecordsDbCodec.SanitizeField(jobTitle)}\t\t{RecordsDbCodec.SanitizeField(jobIcon)}";
                rows.Add(row);
            }

            var slotIdx = 1;
            foreach (var row in rows)
            {
                data[(slotIdx++).ToString(CultureInfo.InvariantCulture)] = row;
                sb.Append('\n').Append(row);
            }
            for (; slotIdx <= RecordsDbCodec.DefaultPrefilledRecordSlots; slotIdx++)
                data[slotIdx.ToString(CultureInfo.InvariantCulture)] = RecordsDbCodec.WaitingSlotValue;

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        if (filePath.Equals(WantedListProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "wanted_list";
            dir = "/records/";
            name = "wanted_list";

            if (station == EntityUid.Invalid)
                return null;

            var data = new Dictionary<string, string>();
            var sb = new StringBuilder();
            var records = _records.GetRecordsOfType<CriminalRecord>(station)
                .Where(cr => cr.Item2.Status is not SecurityStatus.None || cr.Item2.History.Count > 0)
                .ToList();

            var idx = 0;
            foreach (var (recId, rec) in records)
            {
                var key = new StationRecordKey(recId, station);
                if (_records.TryGetRecord(key, out GeneralStationRecord? gen))
                {
                    var row = $"{gen.Name}\t{gen.JobTitle}\t{rec.Status}\t{rec.Reason ?? ""}\t{rec.InitiatorName ?? ""}";
                    data[$"rec_{idx++}"] = row;
                    sb.Append('\n').Append(row);
                }
            }

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        if (filePath.Equals(NewsReaderProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "station_news";
            dir = "/news/";
            name = "articles";

            if (station == EntityUid.Invalid || !_news.TryGetNewsArticles(station, out var liveArticles))
                return null;

            var data = new Dictionary<string, string>();
            var sb = new StringBuilder();
            for (var i = 0; i < liveArticles.Count; i++)
            {
                var a = liveArticles[i];
                var row = $"{a.Title}\t{a.Author ?? "Anonymous"}\t{a.ShareTime.Ticks}\t{a.Content.Replace('\t', ' ')}";
                data[$"art_{i}"] = row;
                sb.Append('\n').Append(row);
            }

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        if (filePath.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "station_records";
            dir = "/records/";
            name = "station_records";

            if (station == EntityUid.Invalid)
                return null;

            var stName = Exists(station) ? MetaData(station).EntityName : "Unknown Station";
            var data = new Dictionary<string, string> { ["__station"] = stName };
            var sb = new StringBuilder(stName);
            var slotIdx = 1;
            var records = _records.GetRecordsOfType<GeneralStationRecord>(station).OrderBy(r => r.Item1).ToList();
            foreach (var (recId, gen) in records)
            {
                var row = RecordsDbCodec.EncodeStationRecordRow(
                    gen.Name,
                    gen.JobTitle,
                    gen.JobPrototype,
                    gen.JobIcon,
                    gen.Age,
                    gen.Species,
                    gen.Gender.ToString(),
                    gen.Fingerprint ?? string.Empty,
                    gen.DNA ?? string.Empty);
                data[(slotIdx++).ToString(CultureInfo.InvariantCulture)] = row;
                sb.Append('\n').Append(recId).Append(':').Append(row);
            }
            for (; slotIdx <= RecordsDbCodec.DefaultPrefilledRecordSlots; slotIdx++)
                data[slotIdx.ToString(CultureInfo.InvariantCulture)] = RecordsDbCodec.WaitingSlotValue;

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        if (filePath.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "criminal_records";
            dir = "/records/";
            name = "criminal_records";

            if (station == EntityUid.Invalid)
                return null;

            var data = new Dictionary<string, string>();
            var sb = new StringBuilder();
            var slotIdx = 1;
            var generalRecords = _records.GetRecordsOfType<GeneralStationRecord>(station).OrderBy(r => r.Item1).ToList();
            foreach (var (recId, gen) in generalRecords)
            {
                var key = new StationRecordKey(recId, station);
                var status = SecurityStatus.None;
                var reason = string.Empty;
                var initiator = string.Empty;
                var histList = new List<CrimeHistoryEntryDto>();

                if (_records.TryGetRecord(key, out CriminalRecord? crim))
                {
                    status = crim.Status;
                    reason = crim.Reason ?? string.Empty;
                    initiator = crim.InitiatorName ?? string.Empty;
                    for (var i = 0; i < crim.History.Count; i++)
                    {
                        var h = crim.History[i];
                        var ts = TimeSpan.FromSeconds(Math.Truncate(h.AddTime.TotalSeconds)).ToString(@"hh\:mm\:ss");
                        histList.Add(new CrimeHistoryEntryDto(i, ts, h.Crime, h.InitiatorName ?? string.Empty));
                    }
                }

                var row = RecordsDbCodec.EncodeCriminalRecordRow(gen.Name, gen.JobTitle, status, reason, initiator, histList);
                data[(slotIdx++).ToString(CultureInfo.InvariantCulture)] = row;
                sb.Append('\n').Append(recId).Append(':').Append(row);
            }
            for (; slotIdx <= RecordsDbCodec.DefaultPrefilledRecordSlots; slotIdx++)
                data[slotIdx.ToString(CultureInfo.InvariantCulture)] = RecordsDbCodec.WaitingSlotValue;

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        return null;
    }

    /// <summary>
    /// Writes an updated authoritative record database back to the serving DataServer / Router computer's HDD.
    /// Marks <c>__authoritative = "1"</c> (or removes stale <c>__source_hash</c>) so manual/app edits persist
    /// and are not clobbered by background station snapshots.
    /// </summary>
    public bool TryWriteRecordCopyToHost(
        EntityUid originCompUid,
        string serviceProtocol,
        string filePath,
        DatabaseVirtualFile updatedFile,
        out EntityUid hostCompUid,
        out string error)
    {
        hostCompUid = EntityUid.Invalid;
        if (!TryFindRecordHostComputer(originCompUid, serviceProtocol, filePath, out _, out hostCompUid, out var hostDriveUid, out var hostFs, out error))
            return false;

        var toWrite = (DatabaseVirtualFile) updatedFile.Clone();
        toWrite.RemoveEntry("__source_hash");
        if (!_fileSystem.TryWriteFile(hostDriveUid.Value, toWrite, hostFs))
        {
            error = "Host data server storage full or read-only.";
            return false;
        }

        _fileSystem.LogSystemActivity(hostDriveUid.Value, "DB-WRITE", $"Updated {filePath} ({toWrite.Size} B)");
        return true;
    }

    /// <summary>
    /// Locates the best operational DataServer HDD for the Network Core OS to write records to,
    /// falling back to the Network Core Router's own HDD if no dedicated DataServer is online.
    /// </summary>
    public bool TryGetCoreRecordDrive(
        EntityUid coreRouterHostOrComp,
        string serviceProtocol,
        out EntityUid hostCompUid,
        [NotNullWhen(true)] out EntityUid? hostDriveUid,
        [NotNullWhen(true)] out FileSystemComponent? hostFs)
    {
        hostCompUid = EntityUid.Invalid;
        hostDriveUid = null;
        hostFs = null;

        if (!string.IsNullOrEmpty(serviceProtocol))
        {
            var isUniqueSvc = _router.IsUniqueNetworkService(serviceProtocol);
            var resolvedGuid = isUniqueSvc ? _router.ResolveDns(coreRouterHostOrComp, serviceProtocol) : null;
            if (!isUniqueSvc || !string.IsNullOrEmpty(resolvedGuid))
            {
                foreach (var (uid, srvComp) in _router.GetReachableDevicesByTagWithComp<DataServerComponent>(coreRouterHostOrComp, serviceProtocol))
                {
                    if (IsDebugFallbackServer(uid))
                        continue;

                    var cUid = _router.UnwrapComputerEntity(uid);
                    if (isUniqueSvc &&
                        !string.Equals(_router.EnsureDeviceGuid(cUid), resolvedGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!_router.IsRouterOperational(uid) || !_router.HasActiveNetworkCard(cUid))
                        continue;

                    EnsureInitialRecordSlotsPrefilled(uid, srvComp);

                    if (!_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp))
                        continue;

                    hostCompUid = cUid;
                    hostDriveUid = dUid;
                    hostFs = fsComp;
                    return true;
                }
            }
        }

        foreach (var (uid, srvComp) in _router.GetReachableDevicesWithComp<DataServerComponent>(coreRouterHostOrComp))
        {
            if (IsDebugFallbackServer(uid))
                continue;

            var cUid = _router.UnwrapComputerEntity(uid);
            if (!_router.IsRouterOperational(uid) || !_router.HasActiveNetworkCard(cUid))
                continue;

            EnsureInitialRecordSlotsPrefilled(uid, srvComp);

            if (!_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp))
                continue;

            hostCompUid = cUid;
            hostDriveUid = dUid;
            hostFs = fsComp;
            return true;
        }

        var routerComp = _router.UnwrapComputerEntity(coreRouterHostOrComp);
#if DEBUG
        if ((HasComp<DebugFallbackNetworkEntityComponent>(coreRouterHostOrComp) ||
             HasComp<DebugFallbackNetworkEntityComponent>(routerComp)) &&
            TryEnsureDebugRepositoryServer(out _, out hostCompUid, out hostDriveUid, out hostFs))
        {
            return true;
        }
#endif
        if (_fileSystem.TryFindFileSystem(routerComp, out var rDrive, out var rFs))
        {
            hostCompUid = routerComp;
            hostDriveUid = rDrive;
            hostFs = rFs;
            return true;
        }

        return false;
    }

    public string GetServerDisplayName(EntityUid serverHostOrComp)
    {
        if (TryGetDataServer(serverHostOrComp, out var dsEnt) &&
            !string.IsNullOrWhiteSpace(dsEnt.Comp.ServerName))
        {
            return dsEnt.Comp.ServerName;
        }

        if (_computerQuery.TryComp(serverHostOrComp, out var comp) &&
            comp.HostMachine is { } host &&
            Exists(host))
        {
            return MetaData(host).EntityName;
        }

        return MetaData(serverHostOrComp).EntityName;
    }

    public bool HasRequiredAppsForService(FileSystemComponent? fs, string serviceProtocol)
    {
        if (string.IsNullOrWhiteSpace(serviceProtocol))
            return true;

        if (!_proto.TryIndex<ServerServicePrototype>(serviceProtocol, out var svcProto) ||
            svcProto.RequiredApps.Count == 0)
        {
            return true;
        }

        if (fs == null)
            return false;

        foreach (var appPath in svcProto.RequiredApps)
        {
            var normalized = SharedFileSystemSystem.NormalizePath(appPath);
            if (!fs.Files.TryGetValue(normalized, out var file) || file is not ProgramVirtualFile)
                return false;
        }

        return true;
    }

    public bool IsLocalServiceProvider(EntityUid compUid, string serviceProtocol)
    {
        if (string.IsNullOrWhiteSpace(serviceProtocol))
            return false;

        if (!TryGetDataServer(compUid, out var dsEnt))
            return false;

        if (!dsEnt.Comp.ServerProtocols.Contains(serviceProtocol))
            return false;

        if (!_fileSystem.TryFindFileSystem(dsEnt.Owner, out _, out var fs) || fs == null)
            return false;

        return HasRequiredAppsForService(fs, serviceProtocol);
    }

    private bool HasOperationalGpsHardware(EntityUid compUid)
    {
        if (_computerQuery.TryComp(compUid, out var comp) &&
            (!comp.IsBooted || comp.NetworkWireCut || comp.PowerWireCut || comp.NetworkDisconnected))
        {
            return false;
        }

        return _statsQuery.TryComp(compUid, out var stats) && stats.IsBooted && stats.HasGpsModule;
    }

    /// <summary>
    /// Checks whether an operational GPS service (<c>GpsService</c>) with an installed
    /// <see cref="ComputerGpsModuleComponent"/> is available locally or reachable on the network.
    /// </summary>
    public bool IsGpsServiceAvailable(EntityUid originCompUid, out string error)
    {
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
            if (IsDebugFallbackServer(uid))
                continue;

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

        return true;
    }

    public EntityUid? GetServerDrive(EntityUid serverUid, out FileSystemComponent? fs)
    {
        fs = null;
        if (_fileSystem.TryFindFileSystem(serverUid, out var driveUid, out fs))
            return driveUid;

        return null;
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
            foreach (var (uid, srvComp) in _router.GetReachableDevicesByTagWithComp<DataServerComponent>(originCompUid, "DownloadService"))
            {
                if (IsDebugFallbackServer(uid))
                    continue;

                var cUid = _router.UnwrapComputerEntity(uid);
                if (cUid == originCompUid)
                    continue;

                if (!_router.IsRouterOperational(uid) || !_router.HasActiveNetworkCard(cUid))
                    continue;

                if (!_router.AreEndpointsConnected(originCompUid, cUid, out _, out _, out _))
                    continue;

                if (_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp) &&
                    HasRequiredAppsForService(fsComp, "DownloadService"))
                {
                    var srvGuid = _router.EnsureDeviceGuid(cUid);
                    var srvName = GetServerDisplayName(uid);
                    servers.Add(new RepositoryServerInfo(uid, cUid, dUid.Value, fsComp, srvGuid, srvName));
                }
            }
        }

        servers.Sort((a, b) =>
        {
            var cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
        });

        if (servers.Count > 0)
            return servers;

#if DEBUG
        if (!IsDebugFallbackServer(originCompUid) &&
            TryEnsureDebugRepositoryServer(out var dbgUid, out var dbgCompUid, out var dbgDriveUid, out var dbgFs) &&
            dbgCompUid != originCompUid)
        {
            var dbgGuid = _router.EnsureDeviceGuid(dbgCompUid);
            var dbgName = MetaData(dbgUid).EntityName;
            servers.Add(new RepositoryServerInfo(dbgUid, dbgCompUid, dbgDriveUid.Value, dbgFs, dbgGuid, dbgName));
            return servers;
        }
#else
        if (!_router.IsNetworkConnected(originCompUid))
        {
            error = "Station network router unreachable or blacklisted.";
            return servers;
        }
#endif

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

#if DEBUG
    private bool TryEnsureDebugRepositoryServer(
        out EntityUid serverUid,
        out EntityUid serverCompUid,
        [NotNullWhen(true)] out EntityUid? serverDriveUid,
        [NotNullWhen(true)] out FileSystemComponent? serverFs)
    {
        serverUid = EntityUid.Invalid;
        serverCompUid = EntityUid.Invalid;
        serverDriveUid = null;
        serverFs = null;

        if (_flushingEntities)
            return false;

        if (_ensuringDebugServer)
        {
            if (Exists(_debugServerHost) && !TerminatingOrDeleted(_debugServerHost) &&
                Exists(_debugServerComp) && !TerminatingOrDeleted(_debugServerComp) &&
                _fileSystem.TryFindFileSystem(_debugServerComp, out var existingDrive, out var existingFs))
            {
                serverUid = _debugServerHost;
                serverCompUid = _debugServerComp;
                serverDriveUid = existingDrive;
                serverFs = existingFs;
                return true;
            }

            return false;
        }

        _ensuringDebugServer = true;
        try
        {
            var newlySpawned = !Exists(_debugServerHost) || TerminatingOrDeleted(_debugServerHost);
            if (newlySpawned)
            {
                var targetMapId = ResolveDebugServerMapId();

                _spawningDebugServer = true;
                try
                {
                    _debugServerHost = Spawn(DebugDataServerPrototype, new MapCoordinates(10000f, 10000f, targetMapId));
                }
                finally
                {
                    _spawningDebugServer = false;
                }

                _meta.SetEntityName(_debugServerHost, DebugServerName);
                _power.SetNeedsPower(_debugServerHost, false);
                EnsureComp<DebugFallbackNetworkEntityComponent>(_debugServerHost).IsServer = true;
            }

            if (TryComp<LockComponent>(_debugServerHost, out var lockComp) && lockComp.Locked)
                _lock.Unlock(_debugServerHost, null, lockComp);

            if (!TryComp<EmbeddedComputerHostComponent>(_debugServerHost, out var host) ||
                !_computer.EnsureComputerBoundToHost((_debugServerHost, host), out var compUid))
            {
                return false;
            }

            _debugServerComp = compUid;
            _meta.SetEntityName(compUid, DebugServerName);
            EnsureComp<DebugFallbackNetworkEntityComponent>(compUid).IsServer = true;
            EnsureShiftStartPassword(_debugServerHost);
            if (newlySpawned && _computerQuery.TryComp(compUid, out var newlyComp) && !string.IsNullOrEmpty(newlyComp.SshPassword))
            {
                var dbgGuid = _router.EnsureDeviceGuid(compUid);
                _chat.DispatchServerAnnouncement($"[DEBUG] {DebugServerName} [{dbgGuid}] password: {newlyComp.SshPassword}");
            }

            if (TryComp<OxydComputerComponent>(compUid, out var comp) &&
                (newlySpawned || !comp.IsPowered || !comp.IsBooted))
            {
                comp.IsPowered = true;
                Dirty(compUid, comp);
                _computer.RecalculateHardwareStats(compUid, comp);
                if (!comp.IsBooted)
                    _computer.RefreshComputerBootState(compUid, comp);
            }

            if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fsComp))
                return false;

            EnsureDebugRepositoryCatalog(driveUid.Value, fsComp);

            serverUid = _debugServerHost;
            serverCompUid = compUid;
            serverDriveUid = driveUid;
            serverFs = fsComp;
            return true;
        }
        finally
        {
            _ensuringDebugServer = false;
        }
    }

    private void EnsureDebugRepositoryCatalog(EntityUid driveUid, FileSystemComponent fs)
    {
        (string Path, string Name, string Ext, string ProtoId, string Title)[] catalog =
        [
            ("/bin/notekeeper.nte", "notekeeper", "nte", "NotekeeperProgram", "Notekeeper"),
            ("/bin/download_server.nte", "download_server", "nte", "DownloadServerProgram", "Download Service"),
            ("/bin/news_service.nte", "news_service", "nte", "NewsServiceProgram", "News Feed Service"),
            ("/bin/file_browser.nte", "file_browser", "nte", "OxydFileBrowserProgram", "File Browser"),
            ("/bin/nanotask.nte", "nanotask", "nte", "NanoTaskProgram", "Tasks"),
            ("/bin/crew_manifest.nte", "crew_manifest", "nte", "CrewManifestProgram", "Crew Manifest"),
            ("/bin/station_records.nte", "station_records", "nte", "StationRecordsProgram", "Station Records"),
            ("/bin/criminal_records.nte", "criminal_records", "nte", "CriminalRecordsProgram", "Criminal Records"),
            ("/bin/wanted_list.nte", "wanted_list", "nte", "WantedListProgram", "Wanted List"),
            ("/bin/cameras.nte", "cameras", "nte", "SurveillanceCameraProgram", "Surveillance Cameras"),
            ("/bin/news_reader.nte", "news_reader", "nte", "NewsReaderProgram", "News Reader"),
            ("/bin/netprobe.nte", "netprobe", "nte", "NetProbeProgram", "NetProbe"),
            ("/bin/logprobe.nte", "logprobe", "nte", "LogProbeProgram", "LogProbe"),
            ("/bin/net_navigator.nte", "net_navigator", "nte", "OxydNetNavigatorProgram", "NetNavigator"),
            ("/bin/net_master.nte", "net_master", "nte", "OxydNetworkMasterProgram", "Network Master"),
            ("/bin/security_lock.nte", "security_lock", "nte", "OxydSecurityLockProgram", "Security Lock"),
            ("/bin/packet_sniffer.nte", "packet_sniffer", "nte", "OxydPacketSnifferProgram", "Packet Sniffer"),
            ("/bin/medtek.nte", "medtek", "nte", "MedTekProgram", "MedTek"),
            ("/bin/astronav.nte", "astronav", "nte", "AstroNavProgram", "AstroNav"),
            ("/bin/access_encoder.nte", "access_encoder", "nte", "AccessEncoderProgram", "ID Access Encoder"),
            ("/bin/id_console.nte", "id_console", "nte", "IdModifierProgram", "ID Access Modifier"),
            ("/bin/research_console.nte", "research_console", "nte", "OxydResearchConsoleProgram", "R&D Console"),
            ("/bin/analysis_console.nte", "analysis_console", "nte", "OxydAnalysisConsoleProgram", "Analysis Console"),
            ("/bin/robotics_console.nte", "robotics_console", "nte", "OxydRoboticsControlProgram", "Robotics Control"),
            ("/bin/pda_os.ntos", "pda_os", "ntos", "OxydPdaOsProgram", "NTOS Pocket"),
            ("/bin/downloader.nte", "downloader", "nte", "OxydDownloaderProgram", "Downloader"),
        ];

        foreach (var entry in catalog)
        {
            if (fs.Files.ContainsKey(entry.Path))
                continue;

            _fileSystem.TryWriteFile(driveUid, new ProgramVirtualFile
            {
                Name = entry.Name,
                Extension = entry.Ext,
                Directory = "/bin/",
                Size = 4096,
                ProgramId = entry.ProtoId,
                Title = entry.Title,
                RamUsageMb = 8
            }, fs);
        }
    }
#endif
}
