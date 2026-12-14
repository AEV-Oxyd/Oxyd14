using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Chat.Managers;
using Content.Server.CrewManifest;
using Content.Server.MassMedia.Systems;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Content.Shared.Access.Systems;
using Content.Shared.DeviceNetwork.Events;
using Content.Shared.DeviceNetwork.Systems;
using Content.Shared.StationRecords.Systems;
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
    [Dependency] private ServerStationSystem _station = default!;
    [Dependency] private CrewManifestSystem _crewManifest = default!;
    [Dependency] private StationRecordsSystem _records = default!;
    [Dependency] private NewsSystem _news = default!;
    [Dependency] private SharedIdCardSystem _idCard = default!;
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

    [SubscribeLocalEvent]
    private void OnDataServerMapInit(Entity<DataServerComponent> ent, ref MapInitEvent args)
    {
        EnforceUniqueNetworkProtocols(ent);
        EnsureShiftStartPassword(ent.Owner);
        EnsureInitialRecordSlotsPrefilled(ent.Owner, ent.Comp);
        EnsureDownloadAccessComponent(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnComputerHardwareChanged(Entity<OxydComputerComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        if (TryGetDataServer(ent.Owner, out var dsEnt) && dsEnt.Comp.ServerProtocols.Contains(GpsServiceId))
        {
            _router.ReconcileServiceSubscribers(
                dsEnt.Owner,
                NetworkConnectionType.GpsSubscription,
                "GPS server hardware changed.");
        }
    }

    private void EnforceUniqueNetworkProtocols(Entity<DataServerComponent> ent)
    {
        if (ent.Comp.ServerProtocols.Count == 0)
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

#if DEBUG
        var guid = _router.EnsureDeviceGuid(compUid);
        _chat.DispatchServerAnnouncement($"[DEBUG] Data Server '{MetaData(serverHostOrComp).EntityName}' [{guid}] password: {password}");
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

        if (args.Data.ServiceName == ServerProtocol.ManifestService.ToProtocolId())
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

    public bool HasRequiredAppsForService(FileSystemComponent? fs, ServerProtocol protocol)
    {
        return HasRequiredAppsForService(fs, protocol.ToProtocolId());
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

    public bool IsLocalServiceProvider(EntityUid compUid, ServerProtocol protocol)
    {
        return IsLocalServiceProvider(compUid, protocol.ToProtocolId());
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

    public EntityUid? GetServerDrive(EntityUid serverUid, out FileSystemComponent? fs)
    {
        fs = null;
        if (_fileSystem.TryFindFileSystem(serverUid, out var driveUid, out fs))
            return driveUid;

        return null;
    }
}
