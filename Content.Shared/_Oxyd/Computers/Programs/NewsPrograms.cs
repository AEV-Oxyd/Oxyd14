using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared.MassMedia.Systems;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

// ============================================================================
// News Database Codec (/news/articles.db)
// ============================================================================

/// <summary>
/// Sandbox-safe encoder/decoder for the networked station news database (<c>/news/articles.db</c>).
/// Each article row is stored under key <c>art_&lt;index&gt;</c> as
/// <c>Title\tAuthor\tShareTimeTicks\tContent</c>.
/// </summary>
public static class NewsDbCodec
{
    public const string CacheFilePath = "/news/articles.db";
    public const string TableName = "station_news";
    public const string Directory = "/news/";
    public const string FileName = "articles";

    public const int MaxArticles = 64;
    public const int MaxTitleLength = 64;
    public const int MaxContentLength = 2048;

    public static string SanitizeHeaderField(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var cleaned = value
            .Replace('\t', ' ')
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    public static string SanitizeContentField(string? value, int maxLength = MaxContentLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var cleaned = value
            .Replace('\t', ' ')
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Trim();

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    public static List<NewsArticle> DecodeArticles(DatabaseVirtualFile? db)
    {
        var articles = new List<NewsArticle>();
        if (db == null)
            return articles;

        var keyed = new List<(int SortIndex, string RawKey, string Value)>();
        foreach (var (k, v) in db.Data)
        {
            if (!k.StartsWith("art_", StringComparison.Ordinal))
                continue;

            var parsed = int.TryParse(k.AsSpan(4), out var idx) ? idx : int.MaxValue;
            keyed.Add((parsed, k, v));
        }

        keyed.Sort((a, b) =>
        {
            var cmp = a.SortIndex.CompareTo(b.SortIndex);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.RawKey, b.RawKey);
        });

        foreach (var (_, _, v) in keyed)
        {
            var cols = v.Split('\t', 4);
            if (cols.Length < 4)
                continue;

            long.TryParse(cols[2], out var ticks);
            articles.Add(new NewsArticle
            {
                Title = cols[0],
                Author = cols[1],
                ShareTime = TimeSpan.FromTicks(ticks),
                Content = cols[3]
            });
        }

        return articles;
    }

    public static DatabaseVirtualFile EncodeArticles(IReadOnlyList<NewsArticle> articles)
    {
        var data = new Dictionary<string, string>(articles.Count);
        var estimatedBytes = 128;

        for (var i = 0; i < articles.Count; i++)
        {
            var a = articles[i];
            var title = SanitizeHeaderField(a.Title, MaxTitleLength);
            if (string.IsNullOrEmpty(title))
                title = "Untitled";

            var author = SanitizeHeaderField(a.Author, 64);
            if (string.IsNullOrEmpty(author))
                author = "Anonymous";

            var content = SanitizeContentField(a.Content, MaxContentLength);
            var row = $"{title}\t{author}\t{a.ShareTime.Ticks}\t{content}";
            data[$"art_{i}"] = row;
            estimatedBytes += row.Length + 16;
        }

        return new DatabaseVirtualFile(data)
        {
            Name = FileName,
            Extension = "db",
            Directory = Directory,
            TableName = TableName,
            Size = Math.Max(128, estimatedBytes)
        };
    }
}

// ============================================================================
// News Reader Program (/news/articles.db)
// ============================================================================

[RegisterComponent]
public sealed partial class NewsReaderProgramComponent : Component
{
    public const string CacheFilePath = NewsDbCodec.CacheFilePath;

    [DataField]
    public bool NotificationOn = true;

    [DataField]
    public int ArticleNumber;
}

[Serializable, NetSerializable]
public enum NewsReaderUiAction : byte
{
    Next,
    Prev,
    NotificationSwitch,
    SyncNetwork
}

[Serializable, NetSerializable]
public sealed class NewsReaderActionMessage : BoundUserInterfaceMessage
{
    public NewsReaderUiAction Action { get; }

    public NewsReaderActionMessage(NewsReaderUiAction action)
    {
        Action = action;
    }
}

[Serializable, NetSerializable]
public sealed class NewsReaderBoundUserInterfaceState : BoundUserInterfaceState
{
    public NewsArticle? Article { get; }
    public int TargetNum { get; }
    public int TotalNum { get; }
    public bool NotificationOn { get; }
    public string StatusMessage { get; }
    public TimeSpan? FileTimestamp { get; }

    public NewsReaderBoundUserInterfaceState(
        NewsArticle? article,
        int targetNum,
        int totalNum,
        bool notificationOn,
        string statusMessage = "",
        TimeSpan? fileTimestamp = null)
    {
        Article = article;
        TargetNum = targetNum;
        TotalNum = totalNum;
        NotificationOn = notificationOn;
        StatusMessage = statusMessage;
        FileTimestamp = fileTimestamp;
    }
}

// ============================================================================
// News Writer Program (/bin/news_writer.nte)
// ============================================================================

[RegisterComponent]
public sealed partial class NewsWriterProgramComponent : Component
{
    [DataField]
    public string DraftTitle = string.Empty;

    [DataField]
    public string DraftContent = string.Empty;

    [DataField]
    public TimeSpan NextPublish = TimeSpan.Zero;

    [DataField]
    public float PublishCooldownSeconds = 5f;

    [DataField]
    public string StatusMessage = "Ready.";
}

[Serializable, NetSerializable]
public enum NewsWriterUiAction : byte
{
    SyncNetwork,
    Publish,
    DeleteArticle,
    SaveDraft,
    ClearDraft
}

[Serializable, NetSerializable]
public sealed class NewsWriterActionMessage : BoundUserInterfaceMessage
{
    public NewsWriterUiAction Action { get; }
    public string Title { get; }
    public string Content { get; }
    public int ArticleIndex { get; }

    public NewsWriterActionMessage(
        NewsWriterUiAction action,
        string title = "",
        string content = "",
        int articleIndex = -1)
    {
        Action = action;
        Title = title;
        Content = content;
        ArticleIndex = articleIndex;
    }
}

[Serializable, NetSerializable]
public sealed class NewsWriterUiState : BoundUserInterfaceState
{
    public List<NewsArticle> Articles { get; }
    public bool IsOnline { get; }
    public bool CanModify { get; }
    public bool PublishEnabled { get; }
    public TimeSpan NextPublish { get; }
    public string DraftTitle { get; }
    public string DraftContent { get; }
    public string ServerName { get; }
    public string StatusMessage { get; }
    public TimeSpan? FileTimestamp { get; }

    public NewsWriterUiState(
        List<NewsArticle> articles,
        bool isOnline,
        bool canModify,
        bool publishEnabled,
        TimeSpan nextPublish,
        string draftTitle,
        string draftContent,
        string serverName,
        string statusMessage,
        TimeSpan? fileTimestamp = null)
    {
        Articles = articles;
        IsOnline = isOnline;
        CanModify = canModify;
        PublishEnabled = publishEnabled;
        NextPublish = nextPublish;
        DraftTitle = draftTitle;
        DraftContent = draftContent;
        ServerName = serverName;
        StatusMessage = statusMessage;
        FileTimestamp = fileTimestamp;
    }
}

// ============================================================================
// News Feed Service Daemon Program (/bin/news_service.nte)
// ============================================================================

/// <summary>
/// Dedicated always-running server service application for <c>NewsService</c>
/// on <c>StationNewsServer</c>. Controls service activation, hosts the authoritative
/// <c>/news/articles.db</c>, tracks subscribed network clients, and allows server-side
/// article moderation.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class NewsServiceProgramComponent : Component
{
    [DataField]
    public string StatusMessage = "News Feed Service ready.";
}

[Serializable, NetSerializable]
public enum NewsServiceAction : byte
{
    Refresh,
    ToggleEnabled,
    DeleteArticle,
    ClearAllArticles
}

[Serializable, NetSerializable]
public sealed class NewsServiceActionMessage : BoundUserInterfaceMessage
{
    public NewsServiceAction Action { get; }
    public int ArticleIndex { get; }

    public NewsServiceActionMessage(NewsServiceAction action, int articleIndex = -1)
    {
        Action = action;
        ArticleIndex = articleIndex;
    }
}

[Serializable, NetSerializable]
public sealed class NewsServiceUiState : BoundUserInterfaceState
{
    public bool Supported { get; }
    public bool ServiceEnabled { get; }
    public int SubscriberCount { get; }
    public List<NewsArticle> Articles { get; }
    public string StatusMessage { get; }
    public TimeSpan? FileTimestamp { get; }

    public NewsServiceUiState(
        bool supported,
        bool serviceEnabled,
        int subscriberCount,
        List<NewsArticle> articles,
        string statusMessage,
        TimeSpan? fileTimestamp = null)
    {
        Supported = supported;
        ServiceEnabled = serviceEnabled;
        SubscriberCount = subscriberCount;
        Articles = articles;
        StatusMessage = statusMessage;
        FileTimestamp = fileTimestamp;
    }
}
