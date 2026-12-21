namespace Content.Client._Oxyd.OxydGunSystem;

/// <summary>
/// Active marker component for revolvers with unconfirmed client optimistic rotations/shots
/// pending tick-ordered replay in <see cref="ClientOxydGunSystem"/>.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveClientRevolverOpsComponent : Component;
