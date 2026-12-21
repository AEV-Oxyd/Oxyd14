using Content.Shared._Oxyd.Framework.Collections;

namespace Content.Server._Oxyd.Guns;

/// <summary>
/// Tracks per-tick recoil history for server-side lag-compensated accuracy checks.
/// </summary>
[RegisterComponent]
public sealed partial class PlayerRecoilBacktrackerComponent : Component
{
    [ViewVariables]
    public TickRollingDictionary<float> Recoils = new(Math.Max(1, ServerOxydGunSystem.MaxTicksIncosistencyBehind * 2));
}
