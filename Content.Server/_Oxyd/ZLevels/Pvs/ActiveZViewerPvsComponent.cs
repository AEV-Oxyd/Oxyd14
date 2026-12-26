using System.Numerics;
using Robust.Shared.Player;

namespace Content.Server._Oxyd.ZLevels.Pvs;

/// <summary>
/// Server-only active component attached to a player-controlled entity tracked by <see cref="ZVisibilityPvsSystem"/>.
/// Maintains at most one pooled full-PVS <see cref="PooledDeckEye"/> per visible Z-depth
/// (zero entity spawn/delete churn), chunk-proximity dirty tracking, movement deadbands, and hysteresis timers.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveZViewerPvsComponent : Component
{
    public ICommonSession? Session;

    public EntityUid LastAnchorUid;
    public EntityUid? LastMapUid;
    public EntityUid? LastGridUid;
    public Vector2i LastAnchorTile;
    public Vector2i LastChunkIndices;
    public int LastChunkViewRadius = 2;
    public float LastAnchorPvsScale = 1f;
    public TimeSpan NextEvalTime;
    public bool ForceDirty = true;
    public bool LookUpActive;
    public bool LastLookUpActive;

    /// <summary>
    /// At most one pooled full-PVS deck eye keyed by integer Z-depth.
    /// </summary>
    public readonly Dictionary<int, PooledDeckEye> EyesByDepth = new();
}

/// <summary>
/// One pooled server-side full-PVS view-subscriber eye entity for a visible Z-level deck.
/// </summary>
public sealed class PooledDeckEye
{
    public EntityUid EyeUid;
    public bool Subscribed;
    public bool Active;
    public bool SeenInCurrentEval;
    public TimeSpan LastSeenTime;
    public TimeSpan InactiveSince;
    public float LastPvsScale = 1f;
    public EntityUid? ParentGridUid;
    public EntityUid? LastMapUid;
    public Vector2 LastLocalPos;
}
