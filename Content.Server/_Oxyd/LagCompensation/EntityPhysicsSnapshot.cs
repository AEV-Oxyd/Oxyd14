using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Physics.Collision.Shapes;

namespace Content.Server._Oxyd.LagCompensation;

public readonly record struct FixtureSnapshot
{
    public readonly ShapeType ShapeType;
    public readonly bool Hard;
    public readonly int CollisionLayer;
    public readonly int CollisionMask;
    public readonly Vector2 LocalCenter;
    public readonly float Radius;
    public readonly Vector2[]? Vertices;
    public readonly Vector2[]? Normals;

    public FixtureSnapshot(
        ShapeType shapeType,
        bool hard,
        int collisionLayer,
        int collisionMask,
        Vector2 localCenter,
        float radius,
        Vector2[]? vertices,
        Vector2[]? normals)
    {
        ShapeType = shapeType;
        Hard = hard;
        CollisionLayer = collisionLayer;
        CollisionMask = collisionMask;
        LocalCenter = localCenter;
        Radius = radius;
        Vertices = vertices;
        Normals = normals;
    }
}

public readonly record struct EntityPhysicsSnapshot
{
    public readonly MapId MapId;
    public readonly Vector2 WorldPosition;
    public readonly Angle WorldRotation;
    public readonly Vector2 LinearVelocity;
    public readonly bool CanCollide;
    public readonly bool RequiresProjectileTarget;
    public readonly Box2 LocalAabb;
    public readonly FixtureSnapshot[] Fixtures;
    public readonly float ZMin;
    public readonly float ZMax;
    public readonly bool IsProne;

    public EntityPhysicsSnapshot(
        MapId mapId,
        Vector2 worldPosition,
        Angle worldRotation,
        Vector2 linearVelocity,
        bool canCollide,
        bool requiresProjectileTarget,
        Box2 localAabb,
        FixtureSnapshot[] fixtures,
        float zMin = 0f,
        float zMax = 1f,
        bool isProne = false)
    {
        MapId = mapId;
        WorldPosition = worldPosition;
        WorldRotation = worldRotation;
        LinearVelocity = linearVelocity;
        CanCollide = canCollide;
        RequiresProjectileTarget = requiresProjectileTarget;
        LocalAabb = localAabb;
        Fixtures = fixtures;
        ZMin = zMin;
        ZMax = zMax;
        IsProne = isProne;
    }
}
