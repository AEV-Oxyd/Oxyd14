using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class NewsProgramsSystem
{
    [SubscribeLocalEvent]
    private void OnNewsReaderStartup(Entity<NewsReaderProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (_ui.HasUi(ent.Owner, ProgramUiKey.Key) && _ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
            SyncAndSendNewsReader(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNewsReaderActivated(Entity<NewsReaderProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        if (_ui.HasUi(ent.Owner, ProgramUiKey.Key) && _ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
            SyncAndSendNewsReader(ent.Owner, args.ComputerUid, ent.Comp);
    }

    private void OnNewsReaderBuiOpened(Entity<NewsReaderProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncAndSendNewsReader(ent.Owner, compUid, ent.Comp);
    }

    private void OnNewsReaderBuiClosed(Entity<NewsReaderProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key) &&
            _programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid)
        {
            _router.CloseRecordSubscriptionsForProgram(compUid, ent.Owner, "News reader closed.");
        }
    }

    [SubscribeLocalEvent]
    private void OnNewsReaderTerminated(Entity<NewsReaderProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner);
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner, "News reader terminated.");
    }

    [SubscribeLocalEvent]
    private void OnNewsReaderConnectionClosed(Entity<NewsReaderProgramComponent> ent, ref NetworkConnectionClosedEvent args)
    {
        if (args.ProgramUid != ent.Owner || args.ConnectionType != NetworkConnectionType.RecordSubscription)
            return;

        if (_programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid &&
            _ui.HasUi(ent.Owner, ProgramUiKey.Key) &&
            _ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
        {
            SendNewsReaderFromLocalCache(ent.Owner, compUid, ent.Comp, $"News server link lost ({args.Reason}) — reading cached articles.");
        }
    }

    private void OnNewsReaderAction(Entity<NewsReaderProgramComponent> ent, ref NewsReaderActionMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _, checkHostLock: false))
            return;

        switch (args.Action)
        {
            case NewsReaderUiAction.Next:
                ent.Comp.ArticleNumber++;
                SendNewsReaderFromLocalCache(ent.Owner, compUid, ent.Comp, "Reading cached articles.");
                return;

            case NewsReaderUiAction.Prev:
                ent.Comp.ArticleNumber--;
                SendNewsReaderFromLocalCache(ent.Owner, compUid, ent.Comp, "Reading cached articles.");
                return;

            case NewsReaderUiAction.NotificationSwitch:
                ent.Comp.NotificationOn = !ent.Comp.NotificationOn;
                SendNewsReaderFromLocalCache(ent.Owner, compUid, ent.Comp, ent.Comp.NotificationOn ? "News notifications ON." : "News notifications OFF.");
                return;

            case NewsReaderUiAction.SyncNetwork:
                if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyNetworkTransfer))
                    return;
                SyncAndSendNewsReader(ent.Owner, compUid, ent.Comp);
                return;
        }
    }

    private void SyncAndSendNewsReader(EntityUid progUid, EntityUid compUid, NewsReaderProgramComponent comp)
    {
        if (_bandwidth.GetTransfersForProgram(progUid).Count > 0)
        {
            SendNewsReaderFromLocalCache(progUid, compUid, comp, "News sync already in progress...");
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
            SendNewsReaderFromLocalCache(progUid, compUid, comp, $"Synced from local {localName}.");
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
                _router.EnsureRecordSubscription(compUid, srvCompUid, progUid, "Station News Feed");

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
                        if (!Exists(progUid) || !_readerQuery.TryComp(progUid, out var liveComp))
                            return;

                        WriteLocalNewsCache(compUid, serverCopy);
                        SendNewsReaderFromLocalCache(progUid, compUid, liveComp, $"Synced {count} article(s) from {serverName}.");
                    },
                    OnAborted = (_, reason) =>
                    {
                        if (!Exists(progUid) || !_readerQuery.TryComp(progUid, out var liveComp))
                            return;

                        SendNewsReaderFromLocalCache(progUid, compUid, liveComp, $"Sync failed ({reason}) — reading cached articles.");
                    }
                };

                status = _bandwidth.EnqueueRouterTransfer(router.Value, transfer)
                    ? $"Syncing news from {serverName}..."
                    : "Network route rejected — reading cached articles.";
            }
            else
            {
                _router.CloseRecordSubscriptionsForProgram(compUid, progUid, "News server unavailable.");
                status = router == null
                    ? "No router — reading cached articles."
                    : $"{(string.IsNullOrWhiteSpace(resolveErr) ? "News server unavailable" : resolveErr)} — reading cached articles.";
            }
        }
        else
        {
            _router.CloseRecordSubscriptionsForProgram(compUid, progUid, "Offline.");
            status = "Offline — reading cached articles.";
        }

        SendNewsReaderFromLocalCache(progUid, compUid, comp, status);
    }

    public void SendNewsReaderFromLocalCache(EntityUid progUid, EntityUid compUid, NewsReaderProgramComponent comp, string status)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key))
            return;

        _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs);

        List<Shared.MassMedia.Systems.NewsArticle> articles;
        TimeSpan? fileTimestamp = null;

        if (driveUid != null && fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, NewsDbCodec.CacheFilePath, out var db, fs))
        {
            fileTimestamp = db.LastModified;
            articles = NewsDbCodec.DecodeArticles(db);
        }
        else
        {
            articles = new List<Shared.MassMedia.Systems.NewsArticle>();
        }

        if (articles.Count == 0)
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new NewsReaderBoundUserInterfaceState(
                null,
                0,
                0,
                comp.NotificationOn,
                status,
                fileTimestamp));
            return;
        }

        if (comp.ArticleNumber >= articles.Count)
            comp.ArticleNumber = 0;
        if (comp.ArticleNumber < 0)
            comp.ArticleNumber = articles.Count - 1;

        _ui.SetUiState(progUid, ProgramUiKey.Key, new NewsReaderBoundUserInterfaceState(
            articles[comp.ArticleNumber],
            comp.ArticleNumber + 1,
            articles.Count,
            comp.NotificationOn,
            status,
            fileTimestamp));
    }
}
