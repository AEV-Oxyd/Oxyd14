using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Supermatter;

/// <summary>
/// Attached to <see cref="Content.Shared._Oxyd.OxydGunSystem.OxydProjectileComponent"/> laser beams
/// to specify which light frequency they deliver when impacting a <see cref="SupermatterCrystalComponent"/>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class SupermatterLaserFrequencyComponent : Component
{
    [DataField(required: true), AutoNetworkedField]
    public SupermatterFrequency Frequency = SupermatterFrequency.Universal;

    /// <summary>
    /// Charge added to the matching frequency (or all frequencies if Universal) on impact.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float ChargeAmount = 12f;
}
