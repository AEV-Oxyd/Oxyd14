using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Servers;

/// <summary>
/// Well-known server service protocols advertised by <see cref="DataServerComponent"/>
/// and defined as <see cref="ServerServicePrototype"/> IDs.
/// </summary>
[Serializable, NetSerializable]
public enum ServerProtocol : byte
{
    None = 0,
    ResearchService = 1,
    ManifestService = 2,
    StationRecordsService = 3,
    DownloadService = 4,
    NewsService = 5,
    GpsService = 6,
}

public static class ServerProtocolExtensions
{
    public static string ToProtocolId(this ServerProtocol protocol) => protocol switch
    {
        ServerProtocol.ResearchService => nameof(ServerProtocol.ResearchService),
        ServerProtocol.ManifestService => nameof(ServerProtocol.ManifestService),
        ServerProtocol.StationRecordsService => nameof(ServerProtocol.StationRecordsService),
        ServerProtocol.DownloadService => nameof(ServerProtocol.DownloadService),
        ServerProtocol.NewsService => nameof(ServerProtocol.NewsService),
        ServerProtocol.GpsService => nameof(ServerProtocol.GpsService),
        _ => string.Empty,
    };

    public static bool TryParse(string? protocolId, out ServerProtocol protocol)
    {
        if (string.IsNullOrWhiteSpace(protocolId))
        {
            protocol = ServerProtocol.None;
            return false;
        }

        return Enum.TryParse(protocolId.Trim(), ignoreCase: true, out protocol) && protocol != ServerProtocol.None;
    }
}
