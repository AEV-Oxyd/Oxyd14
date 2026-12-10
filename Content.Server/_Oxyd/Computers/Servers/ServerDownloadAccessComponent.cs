using Content.Shared.Access;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Servers;

/// <summary>
/// Server-only component attached to <c>DataServer</c> entities storing the runtime-configurable
/// download access rules per repository file path or program ID.
/// </summary>
[RegisterComponent]
public sealed partial class ServerDownloadAccessComponent : Component
{
    /// <summary>
    /// Maps a normalized file path (e.g. "/bin/cameras.nte") or program prototype ID to the list of
    /// access tags permitted to download it. An empty list grants public download access.
    /// </summary>
    [DataField]
    public Dictionary<string, List<ProtoId<AccessLevelPrototype>>> AccessRules = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Normalized file paths explicitly disabled/hidden from the DownloadService repository.
    /// </summary>
    [DataField]
    public HashSet<string> DisabledFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When true, only files explicitly listed in <see cref="AllowedFiles"/> (and not in <see cref="DisabledFiles"/>)
    /// are available for download by default.
    /// </summary>
    [DataField]
    public bool WhitelistOnly;

    /// <summary>
    /// Normalized file paths explicitly permitted for download when <see cref="WhitelistOnly"/> is enabled.
    /// </summary>
    [DataField]
    public HashSet<string> AllowedFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Tracks whether default download access rules have been seeded from hosted repository programs.
    /// </summary>
    public bool DefaultsSeeded;
}
