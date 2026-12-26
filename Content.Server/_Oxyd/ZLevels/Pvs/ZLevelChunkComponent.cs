using Robust.Shared.GameStates;

namespace Content.Server._Oxyd.ZLevels.Pvs;

/// <summary>
/// Compact 256-bit mask covering one 16x16 <see cref="ChunkEntitySystem.ChunkSize"/> tile chunk
/// (4 <see cref="ulong"/> words, 4 rows of 16 tiles per word).
/// </summary>
public struct ZChunkBitMask256 : IEquatable<ZChunkBitMask256>
{
    public const int ChunkSize = ChunkEntitySystem.ChunkSize;

    public static readonly ZChunkBitMask256 Zero = default;
    public static readonly ZChunkBitMask256 AllOnes = new(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);

    public ulong B0;
    public ulong B1;
    public ulong B2;
    public ulong B3;

    public ZChunkBitMask256(ulong b0, ulong b1, ulong b2, ulong b3)
    {
        B0 = b0;
        B1 = b1;
        B2 = b2;
        B3 = b3;
    }

    public readonly bool IsZero => (B0 | B1 | B2 | B3) == 0UL;
    public readonly bool IsAllOnes => (B0 & B1 & B2 & B3) == ulong.MaxValue;

    public void SetBit(int lx, int ly)
    {
        var bit = 1UL << (((ly & 3) << 4) | lx);
        switch (ly >> 2)
        {
            case 0: B0 |= bit; break;
            case 1: B1 |= bit; break;
            case 2: B2 |= bit; break;
            default: B3 |= bit; break;
        }
    }

    public void ClearBit(int lx, int ly)
    {
        var bit = 1UL << (((ly & 3) << 4) | lx);
        switch (ly >> 2)
        {
            case 0: B0 &= ~bit; break;
            case 1: B1 &= ~bit; break;
            case 2: B2 &= ~bit; break;
            default: B3 &= ~bit; break;
        }
    }

    public readonly bool GetBit(int lx, int ly)
    {
        var bit = 1UL << (((ly & 3) << 4) | lx);
        return (ly >> 2) switch
        {
            0 => (B0 & bit) != 0UL,
            1 => (B1 & bit) != 0UL,
            2 => (B2 & bit) != 0UL,
            _ => (B3 & bit) != 0UL,
        };
    }

    /// <summary>
    /// Creates a mask with bits set for every local tile in inclusive bounds <c>[lx0..lx1] x [ly0..ly1]</c>.
    /// </summary>
    public static ZChunkBitMask256 CreateRectMask(int lx0, int ly0, int lx1, int ly1)
    {
        if (lx0 <= 0 && ly0 <= 0 && lx1 >= ChunkSize - 1 && ly1 >= ChunkSize - 1)
            return AllOnes;

        if (lx0 > lx1 || ly0 > ly1 || lx1 < 0 || ly1 < 0 || lx0 >= ChunkSize || ly0 >= ChunkSize)
            return Zero;

        lx0 = Math.Max(0, lx0);
        ly0 = Math.Max(0, ly0);
        lx1 = Math.Min(ChunkSize - 1, lx1);
        ly1 = Math.Min(ChunkSize - 1, ly1);

        var width = lx1 - lx0 + 1;
        var rowBits = width == ChunkSize ? 0xFFFFUL : ((1UL << width) - 1UL) << lx0;

        ulong b0 = 0UL, b1 = 0UL, b2 = 0UL, b3 = 0UL;
        for (var ly = ly0; ly <= ly1; ly++)
        {
            var shifted = rowBits << ((ly & 3) << 4);
            switch (ly >> 2)
            {
                case 0: b0 |= shifted; break;
                case 1: b1 |= shifted; break;
                case 2: b2 |= shifted; break;
                default: b3 |= shifted; break;
            }
        }

        return new ZChunkBitMask256(b0, b1, b2, b3);
    }

    public static ZChunkBitMask256 operator &(in ZChunkBitMask256 a, in ZChunkBitMask256 b)
        => new(a.B0 & b.B0, a.B1 & b.B1, a.B2 & b.B2, a.B3 & b.B3);

    public static ZChunkBitMask256 operator |(in ZChunkBitMask256 a, in ZChunkBitMask256 b)
        => new(a.B0 | b.B0, a.B1 | b.B1, a.B2 | b.B2, a.B3 | b.B3);

    public static ZChunkBitMask256 operator ~(in ZChunkBitMask256 a)
        => new(~a.B0, ~a.B1, ~a.B2, ~a.B3);

    public readonly bool Equals(ZChunkBitMask256 other)
        => B0 == other.B0 && B1 == other.B1 && B2 == other.B2 && B3 == other.B3;

    public override readonly bool Equals(object? obj)
        => obj is ZChunkBitMask256 other && Equals(other);

    public override readonly int GetHashCode()
        => HashCode.Combine(B0, B1, B2, B3);

    public static bool operator ==(ZChunkBitMask256 left, ZChunkBitMask256 right) => left.Equals(right);
    public static bool operator !=(ZChunkBitMask256 left, ZChunkBitMask256 right) => !left.Equals(right);
}

/// <summary>
/// Server-only component attached sparsely to <see cref="ChunkEntityComponent"/> entities
/// (16x16 <c>PvsSystem.ChunkSize</c> chunks) that contain either downward tile openings,
/// partial floor coverage, or anchored <c>ZStairComponent</c> entities.
/// Chunks with a populated <c>MapChunk</c> and no <see cref="ZLevelChunkComponent"/> are guaranteed
/// 100% solid and stair-free; chunks without a <c>MapChunk</c> are 100% empty exterior space.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ZLevelChunkComponent : Component
{
    /// <summary>
    /// 16x16 bitmask: bit is 1 iff the tile allows downward Z-visibility
    /// (empty space, OpenSpace, FloorGlass, Lattice, StairwellOpen).
    /// </summary>
    public ZChunkBitMask256 OpenTileMask = ZChunkBitMask256.AllOnes;

    /// <summary>
    /// 16x16 bitmask: bit is 1 iff the tile is non-empty (<c>!tile.IsEmpty</c>).
    /// </summary>
    public ZChunkBitMask256 NonEmptyMask = ZChunkBitMask256.Zero;

    /// <summary>
    /// Anchored upward-leading stairs (<c>!IsUpper</c>) located in this 16x16 chunk (reveal Deck +1).
    /// </summary>
    public readonly HashSet<EntityUid> LowerStairs = new();

    /// <summary>
    /// Anchored downward-leading stairwells (<c>IsUpper</c>) located in this 16x16 chunk (reveal Deck -1).
    /// </summary>
    public readonly HashSet<EntityUid> UpperStairs = new();

    /// <summary>
    /// Monotonically incremented whenever tile masks or stair sets in this chunk change.
    /// </summary>
    public int Revision;

    public bool HasOpenings => !OpenTileMask.IsZero;
    public bool HasNonEmptyTiles => !NonEmptyMask.IsZero;
    public bool HasLowerStairs => LowerStairs.Count > 0;
    public bool HasUpperStairs => UpperStairs.Count > 0;
    public bool HasStairs => LowerStairs.Count > 0 || UpperStairs.Count > 0;

    /// <summary>
    /// True when this chunk matches either the implicit 100%-solid state or the implicit 100%-empty state
    /// and carries no anchored stairs, allowing removal from the <see cref="ChunkEntityComponent"/>.
    /// </summary>
    public bool CanPrune =>
        !HasStairs &&
        ((OpenTileMask.IsZero && NonEmptyMask.IsAllOnes) ||
         (OpenTileMask.IsAllOnes && NonEmptyMask.IsZero));
}

/// <summary>
/// Tracks which <see cref="ChunkEntityComponent"/> currently indexes an anchored <c>ZStairComponent</c>
/// so unanchoring, reparenting, or deletion cleans up in O(1).
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class RegisteredZStairChunkComponent : Component
{
    public EntityUid GridUid;
    public Vector2i Chunk;
    public bool IsUpper;
}

/// <summary>
/// Active component marker attached to a grid during deserialization when saved
/// <see cref="ChunkEntityComponent"/> entities on that grid have not finished starting up yet,
/// preventing duplicate chunk entity creation.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class PendingZLevelChunkRebuildComponent : Component;

/// <summary>
/// Broadcast event raised whenever a 16x16 <see cref="ZLevelChunkComponent"/> changes its
/// opening bitmasks or stair index.
/// </summary>
[ByRefEvent]
public readonly record struct ZLevelChunkChangedEvent(
    EntityUid GridUid,
    Vector2i ChunkIndices);
