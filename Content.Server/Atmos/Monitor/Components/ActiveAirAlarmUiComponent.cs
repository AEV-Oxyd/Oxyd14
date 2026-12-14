namespace Content.Server.Atmos.Monitor.Components;

/// <summary>
/// Active marker component present on an <see cref="AirAlarmComponent"/> while its bound UI is open,
/// enabling periodic device polling without scanning closed air alarms.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveAirAlarmUiComponent : Component
{
    public float Accumulator;
}
