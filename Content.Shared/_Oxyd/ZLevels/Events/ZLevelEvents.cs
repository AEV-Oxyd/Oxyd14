namespace Content.Shared._Oxyd.ZLevels.Events;

/// <summary>
/// Raised directed on an entity immediately before it crosses between Z-level maps
/// (e.g. walking up/down stairs or falling through open floor). Handlers may cancel the move.
/// </summary>
[ByRefEvent]
public record struct ZLevelBeforeMapMoveEvent(
    EntityUid OldMap,
    EntityUid TargetMap,
    int OldDepth,
    int NewDepth,
    bool Cancelled = false);

/// <summary>
/// Raised directed on an entity immediately after it moves between Z-level maps.
/// </summary>
[ByRefEvent]
public readonly record struct ZLevelAfterMapMoveEvent(
    EntityUid OldMap,
    EntityUid NewMap,
    int OldDepth,
    int NewDepth);

/// <summary>
/// Raised directed on an entity when it impacts a solid floor after falling at speed.
/// </summary>
[ByRefEvent]
public readonly record struct ZLevelFallImpactEvent(
    float ImpactSpeed,
    int DecksFallen);

/// <summary>
/// Broadcast event raised whenever a deck grid is attached to or detached from a <c>MultiZGridComponent</c>.
/// </summary>
[ByRefEvent]
public readonly record struct MultiZGridDeckChangedEvent(
    EntityUid AssemblyUid,
    EntityUid DeckGridUid,
    int Depth,
    bool Added);

/// <summary>
/// Broadcast event raised whenever an 8x8 chunk in <c>ZOpeningCacheComponent</c> changes
/// its <c>OpenTileMask</c> or <c>OccluderMask</c>.
/// </summary>
[ByRefEvent]
public readonly record struct ZOpeningCacheChangedEvent(
    EntityUid GridUid,
    Vector2i ChunkCoords);

/// <summary>
/// Broadcast event raised whenever a <c>ZStairComponent</c> starts up, shuts down, terminates,
/// changes anchor state, or changes parent so server chunk indices stay synchronized.
/// </summary>
[ByRefEvent]
public readonly record struct ZStairStateChangedEvent(
    EntityUid StairUid,
    bool Removed);
