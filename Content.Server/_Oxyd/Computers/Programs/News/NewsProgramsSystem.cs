using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.Administration.Logs;
using Content.Server.GameTicking;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Content.Shared.Database;
using Content.Shared.IdentityManagement;
using Content.Shared.Lock;
using Content.Shared.MassMedia.Components;
using Content.Shared.MassMedia.Systems;
using Robust.Server.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Consolidated server runtime for the networked NTOS News ecosystem:
/// <list type="bullet">
/// <item><see cref="NewsServiceProgramComponent"/> (<c>/bin/news_service.nte</c>) — News Feed Service daemon on <c>StationNewsServer</c>.</item>
/// <item><see cref="NewsWriterProgramComponent"/> (<c>/bin/news_writer.nte</c>) — Authenticated article publisher &amp; editor.</item>
/// <item><see cref="NewsReaderProgramComponent"/> (<c>/bin/news_reader.nte</c>) — Network-subscribed reader caching <c>/news/articles.db</c>.</item>
/// </list>
/// All live updates propagate strictly over active router subscriptions (<see cref="NetworkRouterSystem.ForEachRecordSubscriber"/>)
/// without global entity scans.
/// </summary>
public sealed partial class NewsProgramsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private ServerStationSystem _station = default!;
    [Dependency] private ServerGameTicker _ticker = default!;
    [Dependency] private IdentitySystem _identity = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private IAdminLogManager _adminLogger = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IGameTiming _timing = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<NewsReaderProgramComponent> _readerQuery = default!;
    [Dependency] private EntityQuery<NewsWriterProgramComponent> _writerQuery = default!;
    [Dependency] private EntityQuery<NewsServiceProgramComponent> _serviceQuery = default!;

    private static readonly ProtoId<AccessLevelPrototype> ServiceAccess = "Service";
    private static readonly ProtoId<AccessLevelPrototype> CommandAccess = "Command";
    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

    private static readonly ProtoId<AccessLevelPrototype>[] PublishAccessLevels =
    {
        ServiceAccess,
        CommandAccess,
        SystemAdminAccess
    };

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<NewsReaderProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnNewsReaderBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnNewsReaderBuiClosed);
            subs.Event<NewsReaderActionMessage>(OnNewsReaderAction);
        });

        Subs.BuiEvents<NewsWriterProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnNewsWriterBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnNewsWriterBuiClosed);
            subs.Event<NewsWriterActionMessage>(OnNewsWriterAction);
        });

        Subs.BuiEvents<NewsServiceProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnNewsServiceBuiOpened);
            subs.Event<NewsServiceActionMessage>(OnNewsServiceAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnLegacyNewsPublished(ref NewsArticlePublishedEvent args)
    {
        SyncExternalNewsEventToNewsServers(args.Article);
    }

    [SubscribeLocalEvent]
    private void OnLegacyNewsDeleted(ref NewsArticleDeletedEvent args)
    {
        SyncExternalNewsEventToNewsServers(null);
    }

    /// <summary>
    /// Refreshes any running News Reader, News Writer, or News Service UI on a target computer
    /// directly from its local HDD <c>/news/articles.db</c> (for example after packet delivery or tampering).
    /// </summary>
    public void RefreshNewsProgramsFromLocalCache(EntityUid compUid, string filePath)
    {
        if (!filePath.Equals(NewsDbCodec.CacheFilePath, StringComparison.OrdinalIgnoreCase))
            return;

        _computer.ForEachRunningProgramOnHost<NewsReaderProgramComponent>(
            compUid,
            (progUid, hostCompUid, readerComp) =>
                SendNewsReaderFromLocalCache(progUid, hostCompUid, readerComp, $"Updated from network packet -> {filePath}"),
            onlyOpenUi: false);

        _computer.ForEachRunningProgramOnHost<NewsWriterProgramComponent>(
            compUid,
            (progUid, hostCompUid, writerComp) =>
                SendNewsWriterFromLocalCache(progUid, hostCompUid, writerComp, $"Updated from network packet -> {filePath}"),
            onlyOpenUi: false);

        _computer.ForEachRunningProgramOnHost<NewsServiceProgramComponent>(
            compUid,
            (progUid, _, _) => UpdateNewsServiceUi(progUid),
            onlyOpenUi: true);
    }

    /// <summary>
    /// Notifies all network-subscribed News Readers, News Writers, and local News Service daemons
    /// connected to <paramref name="newsServerCompUid"/> that <c>/news/articles.db</c> changed.
    /// </summary>
    public void NotifyNewsSubscribers(EntityUid newsServerCompUid)
    {
        var serverComp = _router.UnwrapComputerEntity(newsServerCompUid);
        if (!Exists(serverComp))
            return;

        // Refresh open news apps running directly on the news server host itself.
        _computer.ForEachRunningProgramOnHost<NewsServiceProgramComponent>(
            serverComp,
            (progUid, _, _) => UpdateNewsServiceUi(progUid),
            onlyOpenUi: true);

        _computer.ForEachRunningProgramOnHost<NewsReaderProgramComponent>(
            serverComp,
            (progUid, hostCompUid, readerComp) => SyncAndSendNewsReader(progUid, hostCompUid, readerComp),
            onlyOpenUi: true);

        _computer.ForEachRunningProgramOnHost<NewsWriterProgramComponent>(
            serverComp,
            (progUid, hostCompUid, writerComp) => SyncAndSendNewsWriter(progUid, hostCompUid, writerComp),
            onlyOpenUi: true);

        // Push-sync ONLY open remote subscribers connected to this exact News Server.
        _router.ForEachRecordSubscriber(serverComp, (progUid, clientCompUid) =>
        {
            if (_readerQuery.TryComp(progUid, out var readerComp))
            {
                SyncAndSendNewsReader(progUid, clientCompUid, readerComp);
            }
            else if (_writerQuery.TryComp(progUid, out var writerComp))
            {
                SyncAndSendNewsWriter(progUid, clientCompUid, writerComp);
            }
        });
    }

    private void SyncExternalNewsEventToNewsServers(NewsArticle? addedArticle)
    {
        // Only iterate active NewsService daemon instances (0-1 per station), never all news readers!
        var query = EntityQueryEnumerator<NewsServiceProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out _, out var prog))
        {
            if (prog.Computer is not { Valid: true } serverCompUid || !Exists(serverCompUid))
                continue;

            if (!_dataServer.TryGetDataServer(serverCompUid, out var dsEnt) ||
                !dsEnt.Comp.ServerProtocols.Contains(ServerProtocol.NewsService.ToProtocolId()))
                continue;

            if (!_fileSystem.TryFindFileSystem(serverCompUid, out var driveUid, out var fs))
                continue;

            if (fs.Files.TryGetValue(NewsDbCodec.CacheFilePath, out var existingRaw) &&
                existingRaw is DatabaseVirtualFile existingDb &&
                existingDb.Data.TryGetValue("__tampered", out var tamp) &&
                tamp == "1")
            {
                continue;
            }

            if (addedArticle != null)
            {
                var current = existingRaw is DatabaseVirtualFile db ? NewsDbCodec.DecodeArticles(db) : new List<NewsArticle>();
                if (!current.Any(a =>
                        string.Equals(a.Title, addedArticle.Value.Title, StringComparison.Ordinal) &&
                        a.ShareTime == addedArticle.Value.ShareTime))
                {
                    current.Add(addedArticle.Value);
                    while (current.Count > NewsDbCodec.MaxArticles)
                        current.RemoveAt(0);

                    var updatedDb = NewsDbCodec.EncodeArticles(current);
                    updatedDb.Size = updatedDb.CalculateRealSize(_proto);
                    _fileSystem.TryWriteFile(driveUid.Value, updatedDb, fs);
                }
            }

            UpdateNewsServiceUi(progUid);
            NotifyNewsSubscribers(serverCompUid);
        }
    }

    private DatabaseVirtualFile EnsureLocalNewsDatabaseOnServer(EntityUid serverCompUid)
    {
        if (_fileSystem.TryFindFileSystem(serverCompUid, out var driveUid, out var fs))
        {
            if (fs.Files.TryGetValue(NewsDbCodec.CacheFilePath, out var existingRaw) &&
                existingRaw is DatabaseVirtualFile existingDb)
            {
                return existingDb;
            }

            var initialArticles = new List<NewsArticle>();
            var station = _station.GetOwningStation(serverCompUid) ?? _station.GetStationsSet().FirstOrDefault();
            if (station != EntityUid.Invalid && TryComp<StationNewsComponent>(station, out var stNews))
                initialArticles.AddRange(stNews.Articles);

            var created = NewsDbCodec.EncodeArticles(initialArticles);
            created.Size = created.CalculateRealSize(_proto);
            _fileSystem.TryWriteFile(driveUid.Value, created, fs);
            return created;
        }

        return NewsDbCodec.EncodeArticles(Array.Empty<NewsArticle>());
    }

    private NetworkDataPacket BuildNewsPacket(
        EntityUid srcCompUid,
        EntityUid dstCompUid,
        DatabaseVirtualFile db,
        string summary)
    {
        var editableEntries = new Dictionary<string, string>();
        var parameters = new Dictionary<string, string>();
        foreach (var (k, v) in db.Data)
        {
            if (!k.StartsWith("art_", StringComparison.Ordinal))
                continue;
            var cols = v.Split('\t', 4);
            if (cols.Length < 4)
                continue;

            editableEntries[cols[0]] = cols[3];
            parameters[$"meta:{cols[0]}"] = $"{cols[1]}\t{cols[2]}";
        }

        var size = Math.Max(64, db.CalculateRealSize(_proto));
        return new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _router.EnsureDeviceGuid(srcCompUid),
            TargetAddress = _router.EnsureDeviceGuid(dstCompUid),
            Protocol = "TCP/NEWS",
            PayloadSummary = $"{summary} ({editableEntries.Count} articles)",
            RawPayload = string.Join("; ", editableEntries.Select(kv => $"{kv.Key}={kv.Value}")),
            IsPlayerRelevant = true,
            IsEditable = true,
            FilePath = NewsDbCodec.CacheFilePath,
            EditableEntries = editableEntries,
            Parameters = parameters,
            ByteSize = size,
            Timestamp = _timing.CurTime
        };
    }

    private void WriteLocalNewsCache(EntityUid compUid, DatabaseVirtualFile serverCopy)
    {
        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
            return;

        var localFile = (DatabaseVirtualFile) serverCopy.Clone();
        localFile.RemoveEntry("__tampered");
        localFile.RemoveEntry("__source_hash");
        localFile.Size = Math.Max(64, localFile.CalculateRealSize(_proto));
        _fileSystem.TryWriteFile(driveUid.Value, localFile, fs);
    }

    private bool CanModifyNews(EntityUid compUid)
    {
        if (_computerQuery.TryComp(compUid, out var comp) && comp.HostMachine is { } hostUid)
        {
            if (HasComp<LockComponent>(hostUid))
                return !_lock.IsLocked(hostUid);
        }

        return _computer.CheckProgramAccess(compUid, PublishAccessLevels, out _, comp: comp);
    }

    private string ResolveAuthorName(EntityUid compUid, EntityUid actor)
    {
        if (_computerQuery.TryComp(compUid, out var comp))
        {
            var osLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);
            if (!string.IsNullOrWhiteSpace(osLabel))
                return NewsDbCodec.SanitizeHeaderField(osLabel, 64);
        }

        var identity = _identity.GetIdentityShortInfo(actor, compUid);
        if (!string.IsNullOrWhiteSpace(identity))
            return NewsDbCodec.SanitizeHeaderField(identity, 64);

        return "Anonymous";
    }

    private void MirrorArticlesToStationNews(EntityUid anchorUid, IReadOnlyList<NewsArticle> articles)
    {
        var station = _station.GetOwningStation(anchorUid) ?? _station.GetStationsSet().FirstOrDefault();
        if (station == EntityUid.Invalid || !Exists(station))
            return;

        var stNews = EnsureComp<StationNewsComponent>(station);
        stNews.Articles.Clear();
        stNews.Articles.AddRange(articles);
    }
}
