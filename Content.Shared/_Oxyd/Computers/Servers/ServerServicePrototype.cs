using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Computers.Servers;

/// <summary>
/// Declares a logical service that a Server OS can fulfill and the executable paths
/// that must always remain running while that service is active.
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
    /// Executable paths (e.g. "/bin/research_console.nte") that must always run on servers
    /// fulfilling this service.
    /// </summary>
    [DataField]
    public List<string> AlwaysRunApps { get; private set; } = new();
}
