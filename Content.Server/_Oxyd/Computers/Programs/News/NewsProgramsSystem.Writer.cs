using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Database;
using Content.Shared.MassMedia.Systems;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class NewsProgramsSystem
{
    [SubscribeLocalEvent]
    private void OnNewsWriterStartup(Entity<NewsWriterProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (_ui.HasUi(ent.Owner, ProgramUiKey.Key) && _ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
            SyncAndSendNewsWriter(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNewsWriterActivated(Entity<NewsWriterProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        if (_ui.HasUi(ent.Owner, ProgramUiKey.Key) && _ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
            SyncAndSendNewsWriter(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNewsWriterCardScanned(Entity<NewsWriterProgramComponent> ent, ref ProgramCardScannedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncAndSendNewsWriter(ent.Owner, compUid, ent.Comp);
    }

    private void OnNewsWriterBuiOpened(Entity<NewsWriterProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncAndSendNewsWriter(ent.Owner, compUid, ent.Comp);
    }

    private void OnNewsWriterBuiClosed(Entity<NewsWriterProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key) &&
            _programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid)
        {
            _router.CloseRecordSubscriptionsForProgram(compUid, ent.Owner, "News writer closed.");
        }
    }

    [SubscribeLocalEvent]
    private void OnNewsWriterTerminated(Entity<NewsWriterProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner);
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner, "News writer terminated.");
    }

    [SubscribeLocalEvent]
    private void OnNewsWriterConnectionClosed(Entity<NewsWriterProgramComponent> ent, ref NetworkConnectionClosedEvent args)
    {
        if (args.ProgramUid != ent.Owner || args.ConnectionType != NetworkConnectionType.RecordSubscription)
            return;

        if (_programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid &&
            _ui.HasUi(ent.Owner, ProgramUiKey.Key) &&
            _ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
        {
            SendNewsWriterFromLocalCache(ent.Owner, compUid, ent.Comp, $"News server disconnected ({args.Reason}).");
        }
    }

    private void OnNewsWriterAction(Entity<NewsWriterProgramComponent> ent, ref NewsWriterActionMessage msg)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor, ComputerToastSeverity.Warning);
            SendNewsWriterFromLocalCache(ent.Owner, compUid, ent.Comp, blockReason);
            return;
        }

        switch (msg.Action)
        {
            case NewsWriterUiAction.SyncNetwork:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyNetworkTransfer))
                    return;
                SyncAndSendNewsWriter(ent.Owner, compUid, ent.Comp);
                return;

            case NewsWriterUiAction.SaveDraft:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                ent.Comp.DraftTitle = NewsDbCodec.SanitizeHeaderField(msg.Title, NewsDbCodec.MaxTitleLength);
                ent.Comp.DraftContent = NewsDbCodec.SanitizeContentField(msg.Content, NewsDbCodec.MaxContentLength);
                ent.Comp.StatusMessage = "Draft saved.";
                SendNewsWriterFromLocalCache(ent.Owner, compUid, ent.Comp, ent.Comp.StatusMessage);
                return;

            case NewsWriterUiAction.ClearDraft:
                ent.Comp.DraftTitle = string.Empty;
                ent.Comp.DraftContent = string.Empty;
                ent.Comp.StatusMessage = "Draft cleared.";
                SendNewsWriterFromLocalCache(ent.Owner, compUid, ent.Comp, ent.Comp.StatusMessage);
                return;

            case NewsWriterUiAction.Publish:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyNetworkTransfer))
                    return;
                HandlePublishArticle(ent.Owner, compUid, ent.Comp, msg.Actor, msg.Title, msg.Content);
                return;

            case NewsWriterUiAction.DeleteArticle:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyNetworkTransfer))
                    return;
                HandleDeleteArticle(ent.Owner, compUid, ent.Comp, msg.Actor, msg.ArticleIndex);
                return;
        }
    }

    private void HandlePublishArticle(
        EntityUid progUid,
        EntityUid compUid,
        NewsWriterProgramComponent comp,
        EntityUid actor,
        string rawTitle,
        string rawContent)
    {
        if (!CanModifyNews(compUid))
        {
            const string denied = "Access denied — swipe a Service, Command, or SystemAdmin ID card.";
            comp.StatusMessage = denied;
            _computer.SendProgramActionToast(progUid, denied, actor, ComputerToastSeverity.Warning);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, denied);
            return;
        }

        if (_timing.CurTime < comp.NextPublish)
        {
            var remaining = Math.Ceiling((comp.NextPublish - _timing.CurTime).TotalSeconds);
            var coolMsg = $"Publish cooldown active ({remaining:0}s remaining).";
            comp.StatusMessage = coolMsg;
            _computer.SendProgramActionToast(progUid, coolMsg, actor, ComputerToastSeverity.Warning);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, coolMsg);
            return;
        }

        var title = NewsDbCodec.SanitizeHeaderField(rawTitle, NewsDbCodec.MaxTitleLength);
        var content = NewsDbCodec.SanitizeContentField(rawContent, NewsDbCodec.MaxContentLength);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(content))
        {
            const string emptyMsg = "Title and article body are required.";
            comp.StatusMessage = emptyMsg;
            _computer.SendProgramActionToast(progUid, emptyMsg, actor, ComputerToastSeverity.Warning);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, emptyMsg);
            return;
        }

        var author = ResolveAuthorName(compUid, actor);
        var newArticle = new NewsArticle
        {
            Title = title,
            Content = content,
            Author = author,
            ShareTime = _ticker.RoundDuration()
        };

        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
        if (!_dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.NewsService,
                NewsDbCodec.CacheFilePath,
                station,
                out var srvCompUid,
                out var currentDb,
                out var resolveErr))
        {
            var errMsg = string.IsNullOrWhiteSpace(resolveErr)
                ? "News server unreachable on network."
                : resolveErr;
            comp.StatusMessage = errMsg;
            _computer.SendProgramActionToast(progUid, errMsg, actor, ComputerToastSeverity.Error);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, errMsg);
            return;
        }

        var articles = NewsDbCodec.DecodeArticles(currentDb);
        articles.Add(newArticle);
        while (articles.Count > NewsDbCodec.MaxArticles)
            articles.RemoveAt(0);

        var updatedDb = NewsDbCodec.EncodeArticles(articles);
        updatedDb.Size = updatedDb.CalculateRealSize(_proto);

        comp.NextPublish = _timing.CurTime + TimeSpan.FromSeconds(comp.PublishCooldownSeconds);
        comp.DraftTitle = string.Empty;
        comp.DraftContent = string.Empty;

        CommitNewsUpdateToServer(
            progUid,
            compUid,
            srvCompUid,
            comp,
            actor,
            updatedDb,
            articles,
            $"Publish News: {title}",
            () =>
            {
                _adminLogger.Add(
                    LogType.Chat,
                    LogImpact.Medium,
                    $"{ToPrettyString(actor):actor} published NTOS news article '{newArticle.Title}' by {newArticle.Author}: {newArticle.Content}");
            });
    }

    private void HandleDeleteArticle(
        EntityUid progUid,
        EntityUid compUid,
        NewsWriterProgramComponent comp,
        EntityUid actor,
        int articleIndex)
    {
        if (!CanModifyNews(compUid))
        {
            const string denied = "Access denied — swipe a Service, Command, or SystemAdmin ID card.";
            comp.StatusMessage = denied;
            _computer.SendProgramActionToast(progUid, denied, actor, ComputerToastSeverity.Warning);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, denied);
            return;
        }

        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
        if (!_dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.NewsService,
                NewsDbCodec.CacheFilePath,
                station,
                out var srvCompUid,
                out var currentDb,
                out var resolveErr))
        {
            var errMsg = string.IsNullOrWhiteSpace(resolveErr)
                ? "News server unreachable on network."
                : resolveErr;
            comp.StatusMessage = errMsg;
            _computer.SendProgramActionToast(progUid, errMsg, actor, ComputerToastSeverity.Error);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, errMsg);
            return;
        }

        var articles = NewsDbCodec.DecodeArticles(currentDb);
        if (articleIndex < 0 || articleIndex >= articles.Count)
        {
            const string missing = "Selected article no longer exists.";
            comp.StatusMessage = missing;
            SendNewsWriterFromLocalCache(progUid, compUid, comp, missing);
            return;
        }

        var removed = articles[articleIndex];
        articles.RemoveAt(articleIndex);

        var updatedDb = NewsDbCodec.EncodeArticles(articles);
        updatedDb.Size = updatedDb.CalculateRealSize(_proto);

        CommitNewsUpdateToServer(
            progUid,
            compUid,
            srvCompUid,
            comp,
            actor,
            updatedDb,
            articles,
            $"Delete News: {removed.Title}",
            () =>
            {
                _adminLogger.Add(
                    LogType.Chat,
                    LogImpact.Medium,
                    $"{ToPrettyString(actor):actor} deleted NTOS news article '{removed.Title}' by {removed.Author}.");
            });
    }

    private void CommitNewsUpdateToServer(
        EntityUid progUid,
        EntityUid compUid,
        EntityUid srvCompUid,
        NewsWriterProgramComponent comp,
        EntityUid actor,
        DatabaseVirtualFile updatedDb,
        List<NewsArticle> articles,
        string actionDescription,
        Action onCommitted)
    {
        var serverName = _dataServer.GetServerDisplayName(srvCompUid);

        // Local host write (News Writer running directly on the News Server itself)
        if (_dataServer.IsLocalServiceProvider(compUid, ServerProtocol.NewsService) ||
            _router.UnwrapComputerEntity(compUid) == _router.UnwrapComputerEntity(srvCompUid))
        {
            if (!_dataServer.TryWriteRecordCopyToHost(compUid, ServerProtocol.NewsService, NewsDbCodec.CacheFilePath, updatedDb, out var writtenHost, out var writeErr))
            {
                comp.StatusMessage = $"Write failed: {writeErr}";
                _computer.SendProgramActionToast(progUid, comp.StatusMessage, actor, ComputerToastSeverity.Error);
                SendNewsWriterFromLocalCache(progUid, compUid, comp, comp.StatusMessage);
                return;
            }

            MirrorArticlesToStationNews(writtenHost, articles);
            onCommitted();
            comp.StatusMessage = $"{actionDescription} committed to {serverName}.";
            _computer.SendProgramActionToast(progUid, comp.StatusMessage, actor, ComputerToastSeverity.Success);
            NotifyNewsSubscribers(writtenHost);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, comp.StatusMessage);
            return;
        }

        var router = _router.FindNearestRouter(compUid);
        if (router == null || !_router.HasActiveNetworkCard(compUid) || !_router.IsNetworkConnected(compUid))
        {
            const string offlineErr = "Network offline — cannot upload to News Server.";
            comp.StatusMessage = offlineErr;
            _computer.SendProgramActionToast(progUid, offlineErr, actor, ComputerToastSeverity.Error);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, offlineErr);
            return;
        }

        var pkt = BuildNewsPacket(compUid, srvCompUid, updatedDb, $"{actionDescription} -> [{serverName}]");
        var transfer = new QueuedRouterTransfer
        {
            Protocol = pkt.Protocol,
            TargetPath = NewsDbCodec.CacheFilePath,
            Description = actionDescription,
            IsUpload = true,
            SourceCompUid = compUid,
            TargetCompUid = srvCompUid,
            InitiatorProgramUid = progUid,
            TotalBytes = Math.Max(64, pkt.ByteSize),
            PayloadFile = updatedDb,
            PacketMetadata = pkt,
            OnCompleted = _ =>
            {
                if (!Exists(progUid) || !_writerQuery.TryComp(progUid, out var liveComp))
                    return;

                if (!_dataServer.TryWriteRecordCopyToHost(compUid, ServerProtocol.NewsService, NewsDbCodec.CacheFilePath, updatedDb, out var writtenHost, out var writeErr))
                {
                    liveComp.StatusMessage = $"Upload rejected by server: {writeErr}";
                    _computer.SendProgramActionToast(progUid, liveComp.StatusMessage, actor, ComputerToastSeverity.Error);
                    SendNewsWriterFromLocalCache(progUid, compUid, liveComp, liveComp.StatusMessage);
                    return;
                }

                WriteLocalNewsCache(compUid, updatedDb);
                MirrorArticlesToStationNews(writtenHost, articles);
                onCommitted();
                liveComp.StatusMessage = $"{actionDescription} published to {serverName}.";
                _computer.SendProgramActionToast(progUid, liveComp.StatusMessage, actor, ComputerToastSeverity.Success);
                NotifyNewsSubscribers(writtenHost);
                SendNewsWriterFromLocalCache(progUid, compUid, liveComp, liveComp.StatusMessage);
            },
            OnAborted = (_, reason) =>
            {
                if (!Exists(progUid) || !_writerQuery.TryComp(progUid, out var liveComp))
                    return;

                liveComp.StatusMessage = $"Upload failed ({reason}).";
                _computer.SendProgramActionToast(progUid, liveComp.StatusMessage, actor, ComputerToastSeverity.Error);
                SendNewsWriterFromLocalCache(progUid, compUid, liveComp, liveComp.StatusMessage);
            }
        };

        if (_bandwidth.EnqueueRouterTransfer(router.Value, transfer))
        {
            comp.StatusMessage = $"Uploading to {serverName}...";
        }
        else
        {
            comp.StatusMessage = "Network route rejected upload.";
            _computer.SendProgramActionToast(progUid, comp.StatusMessage, actor, ComputerToastSeverity.Error);
        }

        SendNewsWriterFromLocalCache(progUid, compUid, comp, comp.StatusMessage);
    }

    private void SyncAndSendNewsWriter(EntityUid progUid, EntityUid compUid, NewsWriterProgramComponent comp)
    {
        if (_bandwidth.GetTransfersForProgram(progUid).Count > 0)
        {
            SendNewsWriterFromLocalCache(progUid, compUid, comp, "News transfer in progress...");
            return;
        }

        string status;
        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();

        if (_dataServer.IsLocalServiceProvider(compUid, ServerProtocol.NewsService) &&
            _dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.NewsService,
                NewsDbCodec.CacheFilePath,
                station,
                out var localSrvUid,
                out _,
                out _))
        {
            var localName = _dataServer.GetServerDisplayName(localSrvUid);
            SendNewsWriterFromLocalCache(progUid, compUid, comp, $"Connected locally to {localName}.", isOnline: true, serverName: localName);
            return;
        }

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            var router = _router.FindNearestRouter(compUid);
            var resolveErr = string.Empty;
            if (router != null &&
                _dataServer.TryGetLocalRecordCopyFromHost(
                    compUid,
                    ServerProtocol.NewsService,
                    NewsDbCodec.CacheFilePath,
                    station,
                    out var srvCompUid,
                    out var serverCopy,
                    out resolveErr))
            {
                _router.EnsureRecordSubscription(compUid, srvCompUid, progUid, "Station News Writer");

                var serverName = _dataServer.GetServerDisplayName(srvCompUid);
                var pkt = BuildNewsPacket(srvCompUid, compUid, serverCopy, $"Station News [{serverName}]");
                var count = pkt.EditableEntries.Count;
                var transfer = new QueuedRouterTransfer
                {
                    Protocol = pkt.Protocol,
                    TargetPath = NewsDbCodec.CacheFilePath,
                    Description = "Sync Station News",
                    IsUpload = false,
                    SourceCompUid = srvCompUid,
                    TargetCompUid = compUid,
                    InitiatorProgramUid = progUid,
                    TotalBytes = Math.Max(64, pkt.ByteSize),
                    PayloadFile = serverCopy,
                    PacketMetadata = pkt,
                    OnCompleted = _ =>
                    {
                        if (!Exists(progUid) || !_writerQuery.TryComp(progUid, out var liveComp))
                            return;

                        WriteLocalNewsCache(compUid, serverCopy);
                        SendNewsWriterFromLocalCache(progUid, compUid, liveComp, $"Synced {count} article(s) from {serverName}.", isOnline: true, serverName: serverName);
                    },
                    OnAborted = (_, reason) =>
                    {
                        if (!Exists(progUid) || !_writerQuery.TryComp(progUid, out var liveComp))
                            return;

                        SendNewsWriterFromLocalCache(progUid, compUid, liveComp, $"Sync failed ({reason}).", isOnline: false);
                    }
                };

                status = _bandwidth.EnqueueRouterTransfer(router.Value, transfer)
                    ? $"Syncing news from {serverName}..."
                    : "Network route rejected.";
                SendNewsWriterFromLocalCache(progUid, compUid, comp, status, isOnline: true, serverName: serverName);
                return;
            }

            _router.CloseRecordSubscriptionsForProgram(compUid, progUid, "News server unavailable.");
            status = router == null
                ? "No router reachable."
                : string.IsNullOrWhiteSpace(resolveErr) ? "News server unavailable." : resolveErr;
        }
        else
        {
            _router.CloseRecordSubscriptionsForProgram(compUid, progUid, "Offline.");
            status = "Network offline.";
        }

        SendNewsWriterFromLocalCache(progUid, compUid, comp, status, isOnline: false);
    }

    public void SendNewsWriterFromLocalCache(
        EntityUid progUid,
        EntityUid compUid,
        NewsWriterProgramComponent comp,
        string status,
        bool? isOnline = null,
        string? serverName = null)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key))
            return;

        _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs);

        List<NewsArticle> articles;
        TimeSpan? fileTimestamp = null;

        if (driveUid != null && fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, NewsDbCodec.CacheFilePath, out var db, fs))
        {
            fileTimestamp = db.LastModified;
            articles = NewsDbCodec.DecodeArticles(db);
        }
        else
        {
            articles = new List<NewsArticle>();
        }

        var online = isOnline ?? (_dataServer.IsLocalServiceProvider(compUid, ServerProtocol.NewsService) ||
                                  (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid)));
        var resolvedServerName = serverName ?? string.Empty;
        if (string.IsNullOrEmpty(resolvedServerName) && online &&
            _dataServer.TryFindRecordHostComputer(compUid, ServerProtocol.NewsService, NewsDbCodec.CacheFilePath, out _, out var hostComp, out _, out _, out _))
        {
            resolvedServerName = _dataServer.GetServerDisplayName(hostComp);
        }

        var canModify = CanModifyNews(compUid);
        var publishEnabled = online && canModify && _timing.CurTime >= comp.NextPublish;

        _ui.SetUiState(progUid, ProgramUiKey.Key, new NewsWriterUiState(
            articles,
            online,
            canModify,
            publishEnabled,
            comp.NextPublish,
            comp.DraftTitle,
            comp.DraftContent,
            resolvedServerName,
            status,
            fileTimestamp));
    }
}
