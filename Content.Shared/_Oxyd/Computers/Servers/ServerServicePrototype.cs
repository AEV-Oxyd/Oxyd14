using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Computers.Servers;

/// <summary>
/// Declares a logical service that a Server OS can provide and the executable paths
/// required on the server's filesystem to fulfill requests for that service.
/// </summary>
[Prototype]
public sealed partial class ServerServicePrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = string.Empty;

    [DataField]
    public string Name { get; private set; } = string.Empty;

    [DataField]
    public string Description { get; private set; } = string.Empty;

    /// <summary>
    /// Executable paths (e.g. "/bin/research_console.nte") required on the server
    /// to fulfill requests for this service.
    /// </summary>
    [DataField]
    public List<string> RequiredApps { get; private set; } = new();

    /// <summary>
    /// Whether only one server on a network may advertise/fulfill this service at a time.
    /// </summary>
    [DataField]
    public bool UniqueInNetwork { get; private set; }
}
