using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Guns;

/// <summary>
/// Server-only Active Component marker keeping a wall-stopped player bullet alive in Nullspace
/// briefly so valid late client hit claims can still resolve.
/// </summary>
[RegisterComponent]
public sealed partial class DormantOxydProjectileComponent : Component
{
    public GameTick DeleteAtTick;
}
