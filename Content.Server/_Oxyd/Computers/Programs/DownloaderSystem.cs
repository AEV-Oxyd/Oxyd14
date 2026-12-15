using System.Linq;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Network file transfer application for downloading executables (.nte), blueprints (.lathe),
/// databases (.db), and uploading local files across the station router's shared per-router transfer queue.
/// </summary>
public sealed partial class DownloaderSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<DataServerComponent> _dataServerQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<DownloaderProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<DownloaderActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<DownloaderProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp, ent.Comp.LastActor);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<DownloaderProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp, ent.Comp.LastActor);
    }

    [SubscribeLocalEvent]
    private void OnHardwareChanged(Entity<DownloaderProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp, ent.Comp.LastActor);
    }

    [SubscribeLocalEvent]
    private void OnCardReaderChanged(Entity<DownloaderProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp, ent.Comp.LastActor);
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<DownloaderProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp, ent.Comp.LastActor);
    }

    [SubscribeLocalEvent]
    private void OnFileSystemChanged(Entity<DownloaderProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        // Avoid recursive rebuild spam on system.log activity entries emitted during transfers.
        if (args.Path.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase))
            return;

        UpdateUi(ent.Owner, compUid, ent.Comp, ent.Comp.LastActor);
    }

    [SubscribeLocalEvent]
    private void OnTerminated(Entity<DownloaderProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner, "Downloader closed.");
    }

    private void OnBuiOpened(Entity<DownloaderProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        ent.Comp.LastActor = args.Actor;
        ent.Comp.ManuallyDisconnected = false;
        UpdateUi(ent.Owner, compUid, ent.Comp, args.Actor);
    }

    private void OnUiAction(Entity<DownloaderProgramComponent> ent, ref DownloaderActionMessage args)
    {
        var dlRateKey = args.Action is DownloaderAction.DownloadItem or DownloaderAction.UploadFile
            ? ComputerRateLimitSystem.KeyNetworkTransfer
            : ComputerRateLimitSystem.KeyGeneral;
        if (!_rateLimit.TryConsume(args.Actor, dlRateKey))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        ent.Comp.LastActor = args.Actor;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateUi(ent.Owner, compUid, ent.Comp, args.Actor);
            return;
        }

        var sendToast = true;
        switch (args.Action)
        {
            case DownloaderAction.Refresh:
                ent.Comp.StatusMessage = "Refreshed repository index.";
                break;

            case DownloaderAction.SelectCategory:
                ent.Comp.CurrentCategory = string.IsNullOrWhiteSpace(args.Parameter)
                    ? "All"
                    : ComputerRateLimitSystem.Clamp(args.Parameter.Trim(), 48);
                sendToast = false;
                break;

            case DownloaderAction.SelectServer:
                ent.Comp.ManuallyDisconnected = false;
                ent.Comp.SelectedServerGuid = string.IsNullOrWhiteSpace(args.Parameter)
                    ? null
                    : ComputerRateLimitSystem.Clamp(args.Parameter.Trim().ToUpperInvariant(), 48);
                ent.Comp.StatusMessage = "Switched repository server.";
                sendToast = false;
                break;

            case DownloaderAction.DisconnectServer:
                var onlineRepos = _dataServer.GetOnlineRepositoryServers(compUid, out _);
                if (onlineRepos.Count == 1)
                {
                    ent.Comp.ManuallyDisconnected = false;
                    ent.Comp.SelectedServerGuid = onlineRepos[0].Guid;
                    ent.Comp.StatusMessage = $"Reconnected to {onlineRepos[0].Name} — only 1 repository server available on the network.";
                }
                else
                {
                    ent.Comp.ManuallyDisconnected = true;
                    ent.Comp.StatusMessage = "Disconnected from repository server.";
                }
                break;

            case DownloaderAction.DownloadItem:
                BeginTransfer(ent.Owner, compUid, ent.Comp, args.Parameter, isUpload: false, args.Actor);
                break;

            case DownloaderAction.UploadFile:
                BeginTransfer(ent.Owner, compUid, ent.Comp, args.Parameter, isUpload: true, args.Actor);
                break;

            case DownloaderAction.CancelTransfer:
                var cancelled = _bandwidth.CancelTransfersForProgram(ent.Owner, "Transfer cancelled by user.");
                ent.Comp.StatusMessage = cancelled > 0 ? $"Cancelled {cancelled} transfer(s)." : "No active transfers to cancel.";
                break;

            case DownloaderAction.CancelItem:
                var cancelledOne = _bandwidth.CancelTransferForProgramByPath(ent.Owner, args.Parameter, "Transfer cancelled by user.");
                ent.Comp.StatusMessage = cancelledOne ? $"Cancelled '{args.Parameter}'." : "Transfer not active.";
                break;
        }

        if (sendToast)
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);

        UpdateUi(ent.Owner, compUid, ent.Comp, args.Actor);
    }

    private bool CanDownloadFile(
        EntityUid compUid,
        EntityUid? actor,
        EntityUid serverHostOrComp,
        VirtualFile file,
        out List<string> requiredLabels)
    {
        requiredLabels = new List<string>();
        var serverAuthorized = _dataServer.IsClientAuthenticatedToServer(compUid, serverHostOrComp);
        if (!serverAuthorized && !_dataServer.IsFilePublicAccess(serverHostOrComp, file))
        {
            requiredLabels.Add("Server Auth");
            return false;
        }

        var requiredTags = _dataServer.GetRequiredDownloadAccess(serverHostOrComp, file);
        if (requiredTags.Count == 0)
            return true;

        foreach (var reqTag in requiredTags)
        {
            if (_proto.TryIndex(reqTag, out var accProto))
                requiredLabels.Add(accProto.GetAccessLevelName());
            else
                requiredLabels.Add(reqTag.Id);
        }

        return _computer.HasAnyAccessTag(compUid, actor, requiredTags, out _, includeSystemAdmin: true);
    }

    private void BeginTransfer(EntityUid progUid, EntityUid compUid, DownloaderProgramComponent dlComp, string path, bool isUpload, EntityUid? actor = null)
    {
        if (!_dataServer.TryGetOnlineRepositoryServer(compUid, dlComp.SelectedServerGuid, out var srvHostUid, out var srvCompUid, out var srvDriveUid, out var srvFs, out var netErr))
        {
            dlComp.StatusMessage = $"Network error: {netErr}";
            return;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var localDriveUid, out var localFs))
        {
            dlComp.StatusMessage = "Transfer failed: No local hard drive installed.";
            return;
        }

        var cleanPath = SharedFileSystemSystem.NormalizePath(path);
        var srcFs = isUpload ? localFs : srvFs;
        if (!srcFs.Files.TryGetValue(cleanPath, out var sourceFile))
        {
            dlComp.StatusMessage = $"File '{cleanPath}' not found on {(isUpload ? "local drive" : "repository server")}.";
            return;
        }

        if (_fileSystem.IsCopyProtected(sourceFile))
        {
            dlComp.StatusMessage = "Transfer refused: copy-protected files cannot be transferred.";
            return;
        }

        if (isUpload && !_dataServer.IsClientAuthenticatedToServer(compUid, srvHostUid))
        {
            dlComp.StatusMessage = "Upload denied: remote authentication to target server is required.";
            return;
        }

        if (!isUpload && !_dataServer.IsFileAvailableForDownload(srvHostUid, cleanPath))
        {
            dlComp.StatusMessage = $"Download refused: '{cleanPath}' is not published by the repository server.";
            return;
        }

        if (!isUpload && !CanDownloadFile(compUid, actor, srvHostUid, sourceFile, out var requiredLabels))
        {
            dlComp.StatusMessage = $"Download denied: requires {string.Join(" / ", requiredLabels)} access.";
            return;
        }

        // Security: disallow unauthenticated overwriting of existing server system/database files via public uploads.
        if (isUpload && srvFs.Files.TryGetValue(cleanPath, out var existingSrvFile))
        {
            if (existingSrvFile.IsReadOnly ||
                existingSrvFile is ProgramVirtualFile or DatabaseVirtualFile ||
                cleanPath.StartsWith("/bin/", StringComparison.OrdinalIgnoreCase) ||
                cleanPath.StartsWith("/records/", StringComparison.OrdinalIgnoreCase))
            {
                dlComp.StatusMessage = $"Upload refused: '{cleanPath}' is protected on the repository server.";
                return;
            }
        }

        var router = _router.FindNearestRouter(compUid) ?? _router.FindNearestRouter(srvCompUid);
        if (router == null)
        {
            dlComp.StatusMessage = "Transfer failed: no operational station router reachable.";
            return;
        }

        if (_bandwidth.HasActiveTransferForProgramPath(progUid, cleanPath, isUpload))
        {
            dlComp.StatusMessage = $"'{cleanPath}' is already queued.";
            return;
        }

        var srcComp = isUpload ? compUid : srvCompUid;
        var dstComp = isUpload ? srvCompUid : compUid;
        var targetDrive = isUpload ? srvDriveUid!.Value : localDriveUid!.Value;
        var totalBytes = Math.Max(64, sourceFile.Size);
        var fileClone = sourceFile.Clone();

        var editableEntries = new Dictionary<string, string>();
        var isEditable = false;
        if (fileClone is DatabaseVirtualFile dbFile)
        {
            isEditable = true;
            foreach (var (k, v) in dbFile.Data)
            {
                if (!k.StartsWith("__"))
                    editableEntries[k] = v;
            }
        }
        else if (fileClone is TextVirtualFile txtFile)
        {
            isEditable = true;
            editableEntries["content"] = txtFile.TextContent;
        }

        var pktMeta = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _router.EnsureDeviceGuid(srcComp),
            TargetAddress = _router.EnsureDeviceGuid(dstComp),
            Protocol = isUpload ? "TCP/UPLOAD" : "TCP/DOWNLOAD",
            PayloadSummary = $"{(isUpload ? "PUT" : "GET")} {cleanPath} ({ComputerSizeFormat.FormatStorageQb(totalBytes)})",
            IsPlayerRelevant = isEditable,
            IsEditable = isEditable,
            FilePath = cleanPath,
            EditableEntries = editableEntries,
            ByteSize = totalBytes,
            Timestamp = _timing.CurTime
        };

        var xfer = new QueuedRouterTransfer
        {
            Protocol = pktMeta.Protocol,
            TargetPath = cleanPath,
            Description = $"{(isUpload ? "Upload" : "Download")} {cleanPath}",
            IsUpload = isUpload,
            SourceCompUid = srcComp,
            TargetCompUid = dstComp,
            InitiatorProgramUid = progUid,
            TotalBytes = totalBytes,
            PayloadFile = fileClone,
            PacketMetadata = pktMeta,
            OnProgress = t =>
            {
                if (!Exists(progUid) || !TryComp<DownloaderProgramComponent>(progUid, out var c))
                    return;
                var pct = t.TotalBytes > 0 ? t.TransferredBytes * 100 / t.TotalBytes : 100;
                c.StatusMessage = $"{(t.IsUpload ? "Uploading" : "Downloading")} {t.TargetPath}... {pct}% ({ComputerSizeFormat.FormatStorageQb(t.TransferredBytes)} / {ComputerSizeFormat.FormatStorageQb(t.TotalBytes)})";
                UpdateUi(progUid, compUid, c, c.LastActor);
            },
            OnCompleted = t =>
            {
                if (!Exists(progUid) || !TryComp<DownloaderProgramComponent>(progUid, out var c))
                    return;

                if (Exists(targetDrive) && TryComp<FileSystemComponent>(targetDrive, out var fs) && t.PayloadFile != null)
                {
                    if (_fileSystem.TryWriteFile(targetDrive, t.PayloadFile.Clone(), fs))
                    {
                        _fileSystem.LogSystemActivity(targetDrive, t.IsUpload ? "UPLOAD" : "DOWNLOAD", $"Stored {t.TargetPath} ({ComputerSizeFormat.FormatStorageQb(t.TotalBytes)})");
                        c.StatusMessage = $"{(t.IsUpload ? "Uploaded" : "Downloaded")} '{t.TargetPath}' successfully.";
                    }
                    else
                    {
                        c.StatusMessage = "Transfer failed: Target storage full or read-only.";
                    }
                }
                else
                {
                    c.StatusMessage = "Transfer failed: Target storage missing.";
                }

                UpdateUi(progUid, compUid, c, c.LastActor);
                _computer.SendProgramActionToast(progUid, c.StatusMessage, c.LastActor);
            },
            OnAborted = (t, reason) =>
            {
                if (!Exists(progUid) || !TryComp<DownloaderProgramComponent>(progUid, out var c))
                    return;

                c.StatusMessage = reason;
                UpdateUi(progUid, compUid, c, c.LastActor);
                _computer.SendProgramActionToast(progUid, c.StatusMessage, c.LastActor);
            }
        };

        if (!_bandwidth.EnqueueRouterTransfer(router.Value, xfer))
        {
            dlComp.StatusMessage = "Transfer failed: router offline.";
            return;
        }

        dlComp.StatusMessage = $"Queued {(isUpload ? "upload" : "download")} of {cleanPath} on router ({totalBytes} B)...";
    }

    public void UpdateUi(EntityUid progUid, EntityUid compUid, DownloaderProgramComponent dlComp, EntityUid? actor = null)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var effectiveActor = actor ?? dlComp.LastActor;
        if (effectiveActor != null && !Exists(effectiveActor.Value))
            effectiveActor = null;

        var hasNic = _router.HasActiveNetworkCard(compUid);
        var servers = _dataServer.GetOnlineRepositoryServers(compUid, out var err);
        var serverOnline = !dlComp.ManuallyDisconnected && servers.Count > 0;
        DataServerSystem.RepositoryServerInfo? selectedServer = null;
        if (serverOnline)
        {
            selectedServer = servers[0];
            if (!string.IsNullOrWhiteSpace(dlComp.SelectedServerGuid))
            {
                foreach (var srv in servers)
                {
                    if (srv.Guid.Equals(dlComp.SelectedServerGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedServer = srv;
                        break;
                    }
                }
            }

            dlComp.SelectedServerGuid = selectedServer.Value.Guid;
        }

        var srvUid = selectedServer?.ServerUid ?? EntityUid.Invalid;
        var srvCompUid = selectedServer?.ServerCompUid ?? EntityUid.Invalid;
        var srvFs = selectedServer?.ServerFs;
        var routerOnline = hasNic && _router.IsNetworkConnected(compUid);

        var stats = CompOrNull<ComputerStatsComponent>(compUid);
        var downBps = stats?.NetworkBandwidthBps ?? 0;
        var upBps = stats?.NetworkUploadBandwidthBps ?? 0;

        _fileSystem.TryFindFileSystem(compUid, out var localDriveUid, out var localFs);

        var items = new List<RepositoryItemDto>();
        if (serverOnline && srvFs != null)
        {
            foreach (var (path, file) in srvFs.Files)
            {
                if (_fileSystem.IsCopyProtected(file))
                    continue;

                if (!_dataServer.IsFileAvailableForDownload(srvUid, path))
                    continue;

                var cat = file switch
                {
                    ProgramVirtualFile => "Programs",
                    RecipeBlueprintFile => "Blueprints",
                    DatabaseVirtualFile => "Databases",
                    _ => "Documents"
                };

                if (dlComp.CurrentCategory != "All" && !dlComp.CurrentCategory.Equals(cat, StringComparison.OrdinalIgnoreCase))
                    continue;

                var downloaded = localFs != null && localFs.Files.ContainsKey(path);
                var protoId = file is ProgramVirtualFile pf ? pf.ProgramId : string.Empty;
                var title = file is ProgramVirtualFile pfTitle && !string.IsNullOrEmpty(pfTitle.Title) ? pfTitle.Title : $"{file.Name}.{file.Extension}";
                var hasAccess = CanDownloadFile(compUid, effectiveActor, srvUid, file, out var reqLabels);
                var reqSummary = reqLabels.Count > 0 ? string.Join(" / ", reqLabels) : string.Empty;

                items.Add(new RepositoryItemDto(
                    path,
                    title,
                    cat,
                    $"{file.Directory} | {ComputerSizeFormat.FormatStorageQb(file.Size)}",
                    path,
                    file.Size,
                    downloaded,
                    protoId,
                    hasDownloadAccess: hasAccess,
                    requiredAccessSummary: reqSummary));
            }
        }
        else if (dlComp.StatusMessage == "Ready")
        {
            dlComp.StatusMessage = err;
        }

        items.Sort((a, b) =>
        {
            var cmp = a.IsDownloaded.CompareTo(b.IsDownloaded);
            return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        var localUploadables = new List<LocalUploadCandidateDto>();
        if (localFs != null)
        {
            foreach (var (path, file) in localFs.Files)
            {
                if (_fileSystem.IsCopyProtected(file))
                    continue;

                if (file is TextVirtualFile or RecipeBlueprintFile or TaskListVirtualFile or DatabaseVirtualFile)
                    localUploadables.Add(new LocalUploadCandidateDto(path, file.Size));
            }
        }

        var activeTransfers = _bandwidth.GetTransfersForProgram(progUid)
            .Select(t => new DownloaderTransferDto(t.TargetPath, t.IsUpload, t.TransferredBytes, t.TotalBytes))
            .ToList();

        _computer.SetProgramDynamicCpuBonus(progUid, activeTransfers.Count * 15f);

        var availableServers = servers
            .Select(s => new DownloaderServerDto(s.Guid, s.Name))
            .ToList();

        var state = new DownloaderUiState(
            selectedServer?.Name ?? "OFFLINE",
            selectedServer?.Guid ?? "---",
            routerOnline,
            serverOnline,
            downBps,
            upBps,
            dlComp.StatusMessage,
            dlComp.CurrentCategory,
            items,
            localUploadables,
            activeTransfers,
            availableServers);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
