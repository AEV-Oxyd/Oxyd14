using Content.Shared._Oxyd.Limbs;
using Content.Shared.Mobs;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Damage;

/// <summary>
/// Mob state thresholds driven directly by <see cref="OxydDamageableComponent"/> totals and optional per-limb lethal thresholds.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydMobThresholdsComponent : Component
{
    [DataField, AutoNetworkedField]
    public Dictionary<float, MobState> Thresholds = new()
    {
        [0f] = MobState.Alive,
        [100f] = MobState.Critical,
        [200f] = MobState.Dead,
    };

    [DataField, AutoNetworkedField]
    public bool AllowRevives = true;

    [DataField, AutoNetworkedField]
    public Dictionary<OxydLimb, float>? LimbDeadThresholds;
}
