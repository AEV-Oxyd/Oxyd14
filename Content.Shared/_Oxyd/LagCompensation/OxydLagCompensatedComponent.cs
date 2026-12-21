using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.LagCompensation;

/// <summary>
/// Marker component identifying entities whose historical positions and fixtures
/// are recorded per tick on the server for lag-compensated hit claim validation.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class OxydLagCompensatedComponent : Component;
