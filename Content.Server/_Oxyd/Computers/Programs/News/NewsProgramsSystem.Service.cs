using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Database;
using Content.Shared.MassMedia.Systems;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class NewsProgramsSystem
{
    [SubscribeLocalEvent]
    private void OnNewsServiceStartup(Entity<NewsServiceProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (_dataServer.TryGetDataServer(args.ComputerUid, out _))
            EnsureLocalNewsDatabaseOnServer(args.ComputerUid);

        UpdateNewsServiceUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnNewsServiceActivated(Entity<NewsServiceProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateNewsServiceUi(ent.Owner);
    }

    private void OnNewsServiceBuiOpened(Entity<NewsServiceProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateNewsServiceUi(ent.Owner);
    }

    private void OnNewsServiceAction(Entity<NewsServiceProgramComponent> ent, ref NewsServiceActionMessage msg)
    {
        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor, ComputerToastSeverity.Warning);
            return;
        }

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            ent.Comp.StatusMessage = "This host is not a Data Server.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Warning);
            UpdateNewsServiceUi(ent.Owner);
            return;
        }

        var svcId = ServerProtocol.NewsService.ToProtocolId();
        var svcName = _proto.TryIndex<ServerServicePrototype>(svcId, out var svcProto) && !string.IsNullOrWhiteSpace(svcProto.Name)
            ? svcProto.Name
            : svcId;

        switch (msg.Action)
        {
            case NewsServiceAction.Refresh:
                ent.Comp.StatusMessage = "News Feed Service status refreshed.";
                break;

            case NewsServiceAction.ToggleEnabled:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;

                var enabled = !dsEnt.Comp.ServerProtocols.Contains(svcId);
                if (enabled)
                {
                    if (svcProto != null &&
                        svcProto.UniqueInNetwork &&
                        _router.HasOtherServerWithServiceOnNetwork(dsEnt.Owner, svcId, out _))
                    {
                        ent.Comp.StatusMessage = $"'{svcName}' is already active on another server on this network.";
                        _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Warning);
                        UpdateNewsServiceUi(ent.Owner);
                        return;
                    }

                    dsEnt.Comp.ServerProtocols.Add(svcId);
                    EnsureLocalNewsDatabaseOnServer(compUid);
                }
                else
                {
                    dsEnt.Comp.ServerProtocols.Remove(svcId);
                }

                Dirty(dsEnt);
                _router.UpdateDeviceGroupingTags(dsEnt.Owner);
                _router.RefreshAllRouterProgramUis(_router.FindNearestRouter(compUid)?.Owner);

                ent.Comp.StatusMessage = enabled ? $"{svcName} ENABLED." : $"{svcName} DISABLED.";
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Info);
                break;

            case NewsServiceAction.DeleteArticle:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;

                var db = EnsureLocalNewsDatabaseOnServer(compUid);
                var articles = NewsDbCodec.DecodeArticles(db);
                if (msg.ArticleIndex < 0 || msg.ArticleIndex >= articles.Count)
                {
                    ent.Comp.StatusMessage = "Article index out of range.";
                    break;
                }

                var removed = articles[msg.ArticleIndex];
                articles.RemoveAt(msg.ArticleIndex);
                if (_fileSystem.TryFindFileSystem(compUid, out var delDrive, out var delFs))
                {
                    var updated = NewsDbCodec.EncodeArticles(articles);
                    updated.Size = updated.CalculateRealSize(_proto);
                    _fileSystem.TryWriteFile(delDrive.Value, updated, delFs);
                    MirrorArticlesToStationNews(compUid, articles);
                    _adminLogger.Add(
                        LogType.Chat,
                        LogImpact.Medium,
                        $"{ToPrettyString(msg.Actor):actor} deleted news article '{removed.Title}' from News Server.");
                    ent.Comp.StatusMessage = $"Deleted article '{removed.Title}'.";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Info);
                    NotifyNewsSubscribers(compUid);
                }
                break;

            case NewsServiceAction.ClearAllArticles:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;

                if (_fileSystem.TryFindFileSystem(compUid, out var clrDrive, out var clrFs))
                {
                    var empty = NewsDbCodec.EncodeArticles(Array.Empty<NewsArticle>());
                    empty.Size = empty.CalculateRealSize(_proto);
                    _fileSystem.TryWriteFile(clrDrive.Value, empty, clrFs);
                    MirrorArticlesToStationNews(compUid, Array.Empty<NewsArticle>());
                    _adminLogger.Add(
                        LogType.Chat,
                        LogImpact.Medium,
                        $"{ToPrettyString(msg.Actor):actor} cleared all articles on News Server.");
                    ent.Comp.StatusMessage = "Cleared all hosted news articles.";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Warning);
                    NotifyNewsSubscribers(compUid);
                }
                break;
        }

        UpdateNewsServiceUi(ent.Owner);
    }

    public void UpdateNewsServiceUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!_serviceQuery.TryComp(progUid, out var svcComp))
            return;

        var supported = false;
        var enabled = false;
        var subscriberCount = 0;
        var articles = new List<NewsArticle>();
        TimeSpan? fileTimestamp = null;

        if (_programQuery.TryComp(progUid, out var prog) &&
            prog.Computer is { } compUid &&
            _dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            supported = true;
            enabled = dsEnt.Comp.ServerProtocols.Contains(ServerProtocol.NewsService.ToProtocolId());
            subscriberCount = _router.CountRecordSubscribers(compUid);

            if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) &&
                _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, NewsDbCodec.CacheFilePath, out var db, fs))
            {
                fileTimestamp = db.LastModified;
                articles = NewsDbCodec.DecodeArticles(db);
            }
        }

        _ui.SetUiState(progUid, ProgramUiKey.Key, new NewsServiceUiState(
            supported,
            enabled,
            subscriberCount,
            articles,
            svcComp.StatusMessage,
            fileTimestamp));
    }
}
