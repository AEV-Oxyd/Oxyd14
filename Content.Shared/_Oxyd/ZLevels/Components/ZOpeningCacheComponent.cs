namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Event-driven 8x8 tile chunk cache on every <c>MapGridComponent</c> (matching <c>PvsSystem.ChunkSize = 8</c>).
/// Maintained identically on client and server from replicated grid tiles and occluders with zero extra network traffic.
/// Consumed by Phase 2 (ScalingViewport indoor fast-path) and Phase 3 (ZVisibilityPvsSystem shadowcast & cascade).
/// </summary>
[RegisterComponent]
public sealed partial class ZOpeningCacheComponent : Component
{
    public const int ChunkSize = 8;

    /// <summary>
    /// Chunk map keyed by floor-divided 8x8 chunk coordinates.
    /// </summary>
    [ViewVariables]
    public readonly Dictionary<Vector2i, ZOpeningChunk> Chunks = new();

    /// <summary>
    /// Coarse bounding box of all non-empty tiles present on the grid (tile coordinates, inclusive min, exclusive max).
    /// </summary>
    [ViewVariables]
    public Box2i GridTileBounds;

    /// <summary>
    /// True once at least one non-empty tile has been recorded in <see cref="GridTileBounds"/>.
    /// </summary>
    [ViewVariables]
    public bool HasAnyTiles;

    /// <summary>
    /// Monotonically incremented whenever any chunk's <see cref="ZOpeningChunk.OpenTileMask"/>
    /// or <see cref="ZOpeningChunk.OccluderMask"/> changes.
    /// </summary>
    [ViewVariables]
    public int Revision;

    public static Vector2i TileToChunk(Vector2i tile)
    {
        return new Vector2i(FloorDiv(tile.X, ChunkSize), FloorDiv(tile.Y, ChunkSize));
    }

    public static Vector2i TileToLocal(Vector2i tile, Vector2i chunk)
    {
        return new Vector2i(tile.X - chunk.X * ChunkSize, tile.Y - chunk.Y * ChunkSize);
    }

    public static int LocalToBitIndex(int lx, int ly)
    {
        return (ly << 3) | lx;
    }

    public static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        var r = value % divisor;
        if (r != 0 && ((r < 0) ^ (divisor < 0)))
            q--;
        return q;
    }
}

/// <summary>
/// Bitmask state for one 8x8 tile chunk plus tight open-tile bounds and chunk revision.
/// </summary>
public struct ZOpeningChunk
{
    /// <summary>
    /// Bit (ly * 8 + lx) is 1 iff the tile allows downward Z-visibility (empty space, cutout, glass floor, lattice, stairwell).
    /// </summary>
    public ulong OpenTileMask;

    /// <summary>
    /// Bit (ly * 8 + lx) is 1 iff the tile is non-empty and not flagged as space (<c>!TurfSystem.IsSpace(tile)</c>).
    /// Used by <c>RoofOverlay</c> for O(chunk) roof shading without per-tile grid queries.
    /// </summary>
    public ulong NonSpaceMask;

    /// <summary>
    /// Bit (ly * 8 + lx) is 1 iff the tile is non-empty (<c>!tile.IsEmpty</c>, including Lattice and OpenSpace).
    /// Used for fast lower-deck content presence checks.
    /// </summary>
    public ulong NonEmptyMask;

    /// <summary>
    /// Bit (ly * 8 + lx) is 1 iff the tile has at least one enabled anchored OccluderComponent blocking 2D line of sight.
    /// </summary>
    public ulong OccluderMask;

    /// <summary>
    /// Tight inclusive-min / exclusive-max bounds in local [0..8] coordinates of all set bits in <see cref="OpenTileMask"/>.
    /// </summary>
    public Box2i OpenBounds;

    /// <summary>
    /// Per-chunk revision incremented on any bit change.
    /// </summary>
    public int Revision;

    public void RecomputeOpenBounds()
    {
        if (OpenTileMask == 0UL)
        {
            OpenBounds = default;
            return;
        }

        if (OpenTileMask == ulong.MaxValue)
        {
            OpenBounds = new Box2i(0, 0, ZOpeningCacheComponent.ChunkSize, ZOpeningCacheComponent.ChunkSize);
            return;
        }

        var minX = ZOpeningCacheComponent.ChunkSize;
        var minY = ZOpeningCacheComponent.ChunkSize;
        var maxX = -1;
        var maxY = -1;

        var mask = OpenTileMask;
        while (mask != 0UL)
        {
            var bit = System.Numerics.BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1UL;

            var lx = bit & 7;
            var ly = bit >> 3;
            if (lx < minX) minX = lx;
            if (ly < minY) minY = ly;
            if (lx > maxX) maxX = lx;
            if (ly > maxY) maxY = ly;
        }

        OpenBounds = new Box2i(minX, minY, maxX + 1, maxY + 1);
    }
}
