using System.Numerics;
using Robust.Shared.Player;

namespace Content.Server._Oxyd.ZLevels.Pvs;

/// <summary>
/// Server-only active component attached to a player-controlled entity tracked by <see cref="ZVisibilityPvsSystem"/>.
/// Maintains pooled <c>ZApertureEye</c> view subscribers per Z-depth (zero entity spawn/delete churn),
/// movement/revision dirty tracking, hysteresis timers, and surgical <c>ExpandPvsEvent</c> entities.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveZViewerPvsComponent : Component
{
    public ICommonSession? Session;

    public EntityUid LastAnchorUid;
    public EntityUid? LastMapUid;
    public EntityUid? LastGridUid;
    public Vector2i LastAnchorTile;
    public int LastCacheRevision = -1;
    public TimeSpan NextEvalTime;
    public bool ForceDirty = true;
    public bool LookUpActive;

    /// <summary>
    /// Pooled aperture eyes keyed by integer Z-depth.
    /// </summary>
    public readonly Dictionary<int, List<PooledApertureEye>> EyesByDepth = new();

    /// <summary>
    /// Surgical entity list injected via <c>ExpandPvsEvent</c> (e.g., entities at an upward stair landing).
    /// </summary>
    public readonly List<EntityUid> ExpandPvsEntities = new();
}

/// <summary>
/// One pooled server-side aperture eye entity for visibility-filtered multi-Z PVS streaming.
/// </summary>
public sealed class PooledApertureEye
{
    public EntityUid EyeUid;
    public bool Subscribed;
    public TimeSpan LastSeenTime;
    public float LastPvsScale;
    public EntityUid? ParentGridUid;
    public Vector2 LastLocalPos;
    public float LastCoveredHalfExtent;
}
