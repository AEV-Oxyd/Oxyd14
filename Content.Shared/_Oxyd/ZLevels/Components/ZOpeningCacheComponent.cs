using System.Numerics;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Unified event-driven 8x8 tile chunk cache on every <c>MapGridComponent</c>.
/// Maintained identically on client and server from replicated grid tiles, occluders, and stairs with zero extra network traffic.
/// Serves client rendering (<c>ScalingViewport</c>, <c>GridStencilSystem</c>, <c>RoofOverlay</c>, <c>ZLightTransmissionOverlay</c>),
/// generalized tile visibility (<c>TileVisibilitySystem</c>), and server multi-Z PVS (<c>ZVisibilityPvsSystem</c>).
/// </summary>
[RegisterComponent, UnsavedComponent]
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
    /// Cached grid tile size used to compute immutable per-chunk local bounds and cached stencil rectangles.
    /// </summary>
    [ViewVariables]
    public float TileSize = 1f;

    /// <summary>
    /// Monotonically incremented whenever any chunk's tile masks, occluder mask, or stair sets change.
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

    public static (int Lx, int Ly) BitIndexToLocal(int bitIndex)
    {
        return (bitIndex & 7, bitIndex >> 3);
    }

    public static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        var r = value % divisor;
        if (r != 0 && ((r < 0) ^ (divisor < 0)))
            q--;
        return q;
    }

    /// <summary>
    /// Computes the tile-coordinate clamp intersecting <paramref name="localBounds"/> (inclusive min/max tile indices).
    /// Returns false if <paramref name="clampToGridBounds"/> is true and the box does not overlap <see cref="GridTileBounds"/>.
    /// </summary>
    public bool TryComputeTileRange(
        Box2 localBounds,
        float tileSize,
        bool clampToGridBounds,
        out int minTileX,
        out int minTileY,
        out int maxTileX,
        out int maxTileY)
    {
        minTileX = minTileY = maxTileX = maxTileY = 0;
        if (tileSize <= 0f)
            return false;

        minTileX = (int) MathF.Floor(localBounds.Left / tileSize);
        minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize);
        maxTileX = (int) MathF.Floor(localBounds.Right / tileSize);
        maxTileY = (int) MathF.Floor(localBounds.Top / tileSize);

        if (clampToGridBounds)
        {
            if (!HasAnyTiles || Chunks.Count == 0)
                return false;

            minTileX = Math.Max(minTileX, GridTileBounds.Left);
            minTileY = Math.Max(minTileY, GridTileBounds.Bottom);
            maxTileX = Math.Min(maxTileX, GridTileBounds.Right - 1);
            maxTileY = Math.Min(maxTileY, GridTileBounds.Top - 1);
        }

        return minTileX <= maxTileX && minTileY <= maxTileY;
    }

    /// <summary>
    /// Zero-allocation iterator over every 8x8 chunk intersecting <paramref name="localBounds"/>.
    /// </summary>
    public ZChunkRegionEnumerator EnumerateChunksInLocalBounds(
        Box2 localBounds,
        float tileSize,
        bool clampToGridBounds = true,
        bool includeMissingChunks = false)
    {
        if (!TryComputeTileRange(localBounds, tileSize, clampToGridBounds, out var minTileX, out var minTileY, out var maxTileX, out var maxTileY))
            return ZChunkRegionEnumerator.Empty;

        return new ZChunkRegionEnumerator(this, minTileX, minTileY, maxTileX, maxTileY, includeMissingChunks);
    }

    /// <summary>
    /// Zero-allocation iterator over every 8x8 chunk intersecting the inclusive tile range
    /// <c>[minTileX..maxTileX] x [minTileY..maxTileY]</c>.
    /// </summary>
    public ZChunkRegionEnumerator EnumerateChunksInTileRange(
        int minTileX,
        int minTileY,
        int maxTileX,
        int maxTileY,
        bool includeMissingChunks = false)
    {
        if (minTileX > maxTileX || minTileY > maxTileY)
            return ZChunkRegionEnumerator.Empty;

        return new ZChunkRegionEnumerator(this, minTileX, minTileY, maxTileX, maxTileY, includeMissingChunks);
    }

    /// <summary>
    /// Populates <paramref name="results"/> with all 8x8 chunk slices intersecting <paramref name="localBounds"/> at once.
    /// </summary>
    public void GetChunksInLocalBounds(
        Box2 localBounds,
        float tileSize,
        List<ZChunkSlice> results,
        bool clampToGridBounds = true,
        bool includeMissingChunks = false)
    {
        results.Clear();
        var enumerator = EnumerateChunksInLocalBounds(localBounds, tileSize, clampToGridBounds, includeMissingChunks);
        while (enumerator.MoveNext(out var slice))
        {
            results.Add(slice);
        }
    }

    /// <summary>
    /// Allocates and returns a list of all 8x8 chunk slices intersecting <paramref name="localBounds"/>.
    /// Prefer the list-reusing overload or <see cref="EnumerateChunksInLocalBounds"/> in hot paths.
    /// </summary>
    public List<ZChunkSlice> GetChunksInLocalBounds(
        Box2 localBounds,
        float tileSize,
        bool clampToGridBounds = true,
        bool includeMissingChunks = false)
    {
        var results = new List<ZChunkSlice>();
        GetChunksInLocalBounds(localBounds, tileSize, results, clampToGridBounds, includeMissingChunks);
        return results;
    }
}

/// <summary>
/// A single 8x8 chunk overlapping a queried box, together with its clamped local tile coordinates <c>[Lx0..Lx1] x [Ly0..Ly1]</c>.
/// </summary>
public readonly struct ZChunkSlice
{
    public readonly Vector2i ChunkCoords;
    public readonly ZOpeningChunk Chunk;
    public readonly int ChunkBaseX;
    public readonly int ChunkBaseY;
    public readonly int Lx0;
    public readonly int Ly0;
    public readonly int Lx1;
    public readonly int Ly1;
    public readonly bool Exists;

    public bool CoversFullChunk => Lx0 == 0 && Ly0 == 0 && Lx1 == ZOpeningCacheComponent.ChunkSize - 1 && Ly1 == ZOpeningCacheComponent.ChunkSize - 1;

    public ZChunkSlice(
        Vector2i chunkCoords,
        in ZOpeningChunk chunk,
        int chunkBaseX,
        int chunkBaseY,
        int lx0,
        int ly0,
        int lx1,
        int ly1,
        bool exists)
    {
        ChunkCoords = chunkCoords;
        Chunk = chunk;
        ChunkBaseX = chunkBaseX;
        ChunkBaseY = chunkBaseY;
        Lx0 = lx0;
        Ly0 = ly0;
        Lx1 = lx1;
        Ly1 = ly1;
        Exists = exists;
    }
}

/// <summary>
/// Zero-allocation value-type enumerator over all 8x8 chunks overlapping a tile rectangle.
/// </summary>
public struct ZChunkRegionEnumerator
{
    public static readonly ZChunkRegionEnumerator Empty = default;

    private readonly ZOpeningCacheComponent? _cache;
    private readonly int _minTileX;
    private readonly int _minTileY;
    private readonly int _maxTileX;
    private readonly int _maxTileY;
    private readonly int _minChunkX;
    private readonly int _maxChunkX;
    private readonly int _maxChunkY;
    private readonly bool _includeMissing;

    private int _cx;
    private int _cy;
    private int _chunkBaseY;
    private int _ly0;
    private int _ly1;

    public ZChunkRegionEnumerator(
        ZOpeningCacheComponent cache,
        int minTileX,
        int minTileY,
        int maxTileX,
        int maxTileY,
        bool includeMissing)
    {
        _cache = cache;
        _minTileX = minTileX;
        _minTileY = minTileY;
        _maxTileX = maxTileX;
        _maxTileY = maxTileY;
        _includeMissing = includeMissing;

        _minChunkX = ZOpeningCacheComponent.FloorDiv(minTileX, ZOpeningCacheComponent.ChunkSize);
        var minChunkY = ZOpeningCacheComponent.FloorDiv(minTileY, ZOpeningCacheComponent.ChunkSize);
        _maxChunkX = ZOpeningCacheComponent.FloorDiv(maxTileX, ZOpeningCacheComponent.ChunkSize);
        _maxChunkY = ZOpeningCacheComponent.FloorDiv(maxTileY, ZOpeningCacheComponent.ChunkSize);

        _cx = _minChunkX;
        _cy = minChunkY;
        _chunkBaseY = _cy * ZOpeningCacheComponent.ChunkSize;
        _ly0 = Math.Max(0, _minTileY - _chunkBaseY);
        _ly1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, _maxTileY - _chunkBaseY);
    }

    public bool MoveNext(out ZChunkSlice slice)
    {
        if (_cache == null)
        {
            slice = default;
            return false;
        }

        while (_cy <= _maxChunkY)
        {
            while (_cx <= _maxChunkX)
            {
                var cx = _cx++;
                var coords = new Vector2i(cx, _cy);
                var exists = _cache.Chunks.TryGetValue(coords, out var chunk);
                if (!exists && !_includeMissing)
                    continue;

                var chunkBaseX = cx * ZOpeningCacheComponent.ChunkSize;
                var lx0 = Math.Max(0, _minTileX - chunkBaseX);
                var lx1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, _maxTileX - chunkBaseX);
                slice = new ZChunkSlice(coords, in chunk, chunkBaseX, _chunkBaseY, lx0, _ly0, lx1, _ly1, exists);
                return true;
            }

            _cy++;
            if (_cy > _maxChunkY)
                break;

            _cx = _minChunkX;
            _chunkBaseY = _cy * ZOpeningCacheComponent.ChunkSize;
            _ly0 = Math.Max(0, _minTileY - _chunkBaseY);
            _ly1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, _maxTileY - _chunkBaseY);
        }

        slice = default;
        return false;
    }
}

/// <summary>
/// Bitmask state for one 8x8 tile chunk plus cached immovable chunk bounds, cached solid stencil rectangles,
/// tight open-tile bounds, anchored stairs, and chunk revision.
/// </summary>
public struct ZOpeningChunk
{
    public const int Size = ZOpeningCacheComponent.ChunkSize;

    /// <summary>
    /// Immutable 8x8 chunk coordinates.
    /// </summary>
    public Vector2i ChunkCoords;

    /// <summary>
    /// Cached grid-local bounding box covering the entire 8x8 chunk (computed once since chunks never move).
    /// </summary>
    public Box2 ChunkLocalBounds;

    /// <summary>
    /// Bit (ly * 8 + lx) is 1 iff the tile allows downward Z-visibility (empty space, cutout, glass floor, lattice, stairwell).
    /// </summary>
    public ulong OpenTileMask;

    /// <summary>
    /// Bit (ly * 8 + lx) is 1 iff the tile is non-empty and not flagged as space (<c>!TurfSystem.IsSpace(tile)</c>).
    /// Used by <c>RoofOverlay</c> and <c>BeforeLightTargetOverlay</c>.
    /// </summary>
    public ulong NonSpaceMask;

    /// <summary>
    /// Bit (ly * 8 + lx) is 1 iff the tile is non-empty, not space, and NOT an open floor cutout
    /// (<c>!tile.IsEmpty &amp;&amp; !TurfSystem.IsSpace(tile) &amp;&amp; !TurfSystem.IsTileOpenFloorZ(tile)</c>).
    /// Trusted directly by <c>GridStencilSystem</c> with zero per-frame tile validation.
    /// </summary>
    public ulong SolidNonSpaceMask;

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
    /// Cached grid-local rectangles covering every set bit in <see cref="SolidNonSpaceMask"/> (greedy 2D merged).
    /// Rebuilt only when <see cref="SolidNonSpaceMask"/> changes so stencil draws do zero per-frame box reconstruction.
    /// </summary>
    public Box2[] SolidNonSpaceRects;

    /// <summary>
    /// Anchored upward-leading stairs (<c>!IsUpper</c>) located in this 8x8 chunk (lazily allocated only when non-empty).
    /// </summary>
    public HashSet<EntityUid>? LowerStairs;

    /// <summary>
    /// Anchored downward-leading stairwells (<c>IsUpper</c>) located in this 8x8 chunk (lazily allocated only when non-empty).
    /// </summary>
    public HashSet<EntityUid>? UpperStairs;

    /// <summary>
    /// Per-chunk revision incremented on any mask or stair change.
    /// </summary>
    public int Revision;

    public readonly bool HasOpenings => OpenTileMask != 0UL;
    public readonly bool HasNonEmptyTiles => NonEmptyMask != 0UL;
    public readonly bool HasLowerStairs => LowerStairs is { Count: > 0 };
    public readonly bool HasUpperStairs => UpperStairs is { Count: > 0 };
    public readonly bool HasStairs => HasLowerStairs || HasUpperStairs;

    public static ZOpeningChunk CreateEmpty(Vector2i chunkCoords, float tileSize)
    {
        var baseX = chunkCoords.X * Size;
        var baseY = chunkCoords.Y * Size;
        return new ZOpeningChunk
        {
            ChunkCoords = chunkCoords,
            ChunkLocalBounds = new Box2(
                baseX * tileSize,
                baseY * tileSize,
                (baseX + Size) * tileSize,
                (baseY + Size) * tileSize),
            OpenTileMask = ulong.MaxValue,
            NonSpaceMask = 0UL,
            SolidNonSpaceMask = 0UL,
            NonEmptyMask = 0UL,
            OccluderMask = 0UL,
            OpenBounds = new Box2i(0, 0, Size, Size),
            SolidNonSpaceRects = Array.Empty<Box2>(),
            Revision = 0,
        };
    }

    // --- Readable 8x8 bitmask helpers (each bit index = ly * 8 + lx) ---

    public static ulong BitForLocal(int lx, int ly)
    {
        return 1UL << ((ly << 3) | lx);
    }

    public static bool GetBit(ulong mask, int lx, int ly)
    {
        return (mask & BitForLocal(lx, ly)) != 0UL;
    }

    public static void SetBit(ref ulong mask, int lx, int ly, bool value)
    {
        var bit = BitForLocal(lx, ly);
        if (value)
            mask |= bit;
        else
            mask &= ~bit;
    }

    /// <summary>
    /// Returns an 8-bit row mask with bits set for inclusive local X columns <c>[lx0..lx1]</c>.
    /// </summary>
    public static uint GetRowClampMask(int lx0, int lx1)
    {
        if (lx0 > lx1)
            return 0u;

        return ((1u << (lx1 - lx0 + 1)) - 1u) << lx0;
    }

    /// <summary>
    /// Extracts the 8-bit row at local Y = <paramref name="ly"/> clamped to columns <c>[lx0..lx1]</c>.
    /// </summary>
    public static uint GetRowBits(ulong mask, int ly, int lx0 = 0, int lx1 = Size - 1)
    {
        return (uint) ((mask >> (ly << 3)) & 0xFFUL) & GetRowClampMask(lx0, lx1);
    }

    /// <summary>
    /// Returns a 64-bit chunk mask with bits set for every local tile in inclusive bounds <c>[lx0..lx1] x [ly0..ly1]</c>.
    /// </summary>
    public static ulong CreateRectMask(int lx0, int ly0, int lx1, int ly1)
    {
        if (lx0 <= 0 && ly0 <= 0 && lx1 >= Size - 1 && ly1 >= Size - 1)
            return ulong.MaxValue;

        if (lx0 > lx1 || ly0 > ly1 || lx1 < 0 || ly1 < 0 || lx0 >= Size || ly0 >= Size)
            return 0UL;

        lx0 = Math.Max(0, lx0);
        ly0 = Math.Max(0, ly0);
        lx1 = Math.Min(Size - 1, lx1);
        ly1 = Math.Min(Size - 1, ly1);

        var rowBits = (ulong) GetRowClampMask(lx0, lx1);
        var result = 0UL;
        for (var ly = ly0; ly <= ly1; ly++)
        {
            result |= rowBits << (ly << 3);
        }

        return result;
    }

    /// <summary>
    /// Returns true if every bit inside inclusive bounds <c>[lx0..lx1] x [ly0..ly1]</c> is set in <paramref name="mask"/>.
    /// </summary>
    public static bool IsRectFullySet(ulong mask, int lx0, int ly0, int lx1, int ly1)
    {
        if (mask == ulong.MaxValue)
            return true;

        var expected = CreateRectMask(lx0, ly0, lx1, ly1);
        return (mask & expected) == expected;
    }

    /// <summary>
    /// Returns true if any bit inside inclusive bounds <c>[lx0..lx1] x [ly0..ly1]</c> is set in <paramref name="mask"/>.
    /// </summary>
    public static bool IsAnyBitSetInRect(ulong mask, int lx0, int ly0, int lx1, int ly1)
    {
        if (mask == 0UL)
            return false;

        return (mask & CreateRectMask(lx0, ly0, lx1, ly1)) != 0UL;
    }

    public readonly bool IsTileOpen(int lx, int ly) => GetBit(OpenTileMask, lx, ly);
    public readonly bool IsTileNonSpace(int lx, int ly) => GetBit(NonSpaceMask, lx, ly);
    public readonly bool IsTileSolidNonSpace(int lx, int ly) => GetBit(SolidNonSpaceMask, lx, ly);
    public readonly bool IsTileNonEmpty(int lx, int ly) => GetBit(NonEmptyMask, lx, ly);
    public readonly bool IsTileOccluded(int lx, int ly) => GetBit(OccluderMask, lx, ly);

    public void RecomputeOpenBounds()
    {
        if (OpenTileMask == 0UL)
        {
            OpenBounds = default;
            return;
        }

        if (OpenTileMask == ulong.MaxValue)
        {
            OpenBounds = new Box2i(0, 0, Size, Size);
            return;
        }

        var minX = Size;
        var minY = Size;
        var maxX = -1;
        var maxY = -1;

        var mask = OpenTileMask;
        while (mask != 0UL)
        {
            var bit = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1UL;

            var (lx, ly) = ZOpeningCacheComponent.BitIndexToLocal(bit);
            if (lx < minX) minX = lx;
            if (ly < minY) minY = ly;
            if (lx > maxX) maxX = lx;
            if (ly > maxY) maxY = ly;
        }

        OpenBounds = new Box2i(minX, minY, maxX + 1, maxY + 1);
    }

    /// <summary>
    /// Rebuilds the cached greedy 2D-merged grid-local rectangles for <see cref="SolidNonSpaceMask"/>.
    /// Called only when a chunk's solid tile mask changes, eliminating per-frame box reconstruction.
    /// </summary>
    public void RecomputeSolidNonSpaceRects(float tileSize, List<Box2> scratch)
    {
        if (SolidNonSpaceMask == 0UL || tileSize <= 0f)
        {
            SolidNonSpaceRects = Array.Empty<Box2>();
            return;
        }

        if (SolidNonSpaceMask == ulong.MaxValue)
        {
            SolidNonSpaceRects = new[] { ChunkLocalBounds };
            return;
        }

        scratch.Clear();
        var baseX = ChunkCoords.X * Size;
        var baseY = ChunkCoords.Y * Size;
        var remaining = SolidNonSpaceMask;

        // Greedy 2D maximal-rectangle decomposition over the 8x8 bitmask.
        for (var ly = 0; ly < Size && remaining != 0UL; ly++)
        {
            var rowBits = GetRowBits(remaining, ly);
            var x = 0;
            while (x < Size && rowBits != 0u)
            {
                if ((rowBits & (1u << x)) == 0u)
                {
                    x++;
                    continue;
                }

                var runStart = x;
                while (x < Size && (rowBits & (1u << x)) != 0u)
                    x++;

                var spanMask = (ulong) GetRowClampMask(runStart, x - 1);
                var runEndY = ly + 1;
                while (runEndY < Size && ((remaining >> (runEndY << 3)) & spanMask) == spanMask)
                    runEndY++;

                for (var clearY = ly; clearY < runEndY; clearY++)
                    remaining &= ~(spanMask << (clearY << 3));

                rowBits &= ~(uint) spanMask;

                scratch.Add(new Box2(
                    (baseX + runStart) * tileSize,
                    (baseY + ly) * tileSize,
                    (baseX + x) * tileSize,
                    (baseY + runEndY) * tileSize));
            }
        }

        SolidNonSpaceRects = scratch.Count == 0 ? Array.Empty<Box2>() : scratch.ToArray();
        scratch.Clear();
    }
}

/// <summary>
/// Tracks which 8x8 <see cref="ZOpeningChunk"/> currently indexes an anchored <c>ZStairComponent</c>
/// so unanchoring, reparenting, or deletion cleans up in O(1).
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class RegisteredZStairChunkComponent : Component
{
    public EntityUid GridUid;
    public Vector2i Chunk;
    public bool IsUpper;
}
