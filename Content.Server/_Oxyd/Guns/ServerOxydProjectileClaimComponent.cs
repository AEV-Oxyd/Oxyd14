using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Guns;

/// <summary>
/// Server-only validation and warp state attached exclusively to player-fired server bullets.
/// </summary>
[RegisterComponent]
public sealed partial class ServerOxydProjectileClaimComponent : Component
{
    public EntityUid Shooter;
    public uint ClientProjectileId;
    public GameTick FiredServerTick;
    public MapCoordinates SpawnPosition;
    public Vector2? WallStopPosition;
    public int ConfirmedLagCompHits;
    public float WarpDurationSeconds;
    public uint WarpTicks;
}
