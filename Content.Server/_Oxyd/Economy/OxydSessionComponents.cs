using Content.Shared._Oxyd.Economy;

namespace Content.Server._Oxyd.Economy;

/// <summary>
/// Trade cart lines for a trade terminal entity.
/// </summary>
[RegisterComponent]
public sealed partial class OxydTradeCartComponent : Component
{
    public List<OxydTradeCartLineRuntime> Lines = new();
}

/// <summary>
/// PIN-bruteforce state for one user entity. Counts failures in a rolling
/// window measured from the FIRST failure; reaching the cap locks the user out.
/// </summary>
[RegisterComponent]
public sealed partial class OxydLoginFailuresComponent : Component
{
    public OxydLoginThrottle Throttle = new();
}
