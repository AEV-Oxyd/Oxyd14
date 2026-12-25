using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared.Throwing;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Gives thrown items/grenades on Z-maps a realistic upward vertical arc impulse so they clear
/// railings/tables and fall cleanly down open balconies and stairwells onto lower decks.
/// </summary>
public sealed partial class ZThrowingSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZPhysicsSystem _zPhysics = default!;

    public const float ThrowUpwardZVelocity = 1.5f;

    [SubscribeLocalEvent]
    private void OnThrown(ref ThrownEvent args)
    {
        if (_timing.ApplyingState)
            return;

        if (!TryComp<TransformComponent>(args.Thrown, out var xform) ||
            xform.MapUid is not { } mapUid ||
            !_zLevels.TryGetZNetwork(mapUid, out _))
        {
            return;
        }

        var zPhys = EnsureComp<ZPhysicsComponent>(args.Thrown);
        if (zPhys.LocalPosition < 0.25f)
            zPhys.LocalPosition = 0.25f;

        _zPhysics.AddZVelocity(args.Thrown, ThrowUpwardZVelocity, zPhys);
    }
}
