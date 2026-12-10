using Content.Shared.Atmos;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// NTOS Embedded Thermomachine program (/bin/thermomachine.nte) for Freezer and Heater units.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class ThermomachineProgramComponent : Component
{
    [DataField]
    public string StatusMessage = string.Empty;
}

[Serializable, NetSerializable]
public sealed class ThermomachineProgramUiState : BoundUserInterfaceState
{
    public bool HasHost { get; }
    public bool Powered { get; }
    public bool PowerDisabled { get; }
    public bool IsHeater { get; }
    public float TargetTemperature { get; }
    public float MinTemperature { get; }
    public float MaxTemperature { get; }
    public float LastEnergyDelta { get; }
    public string StatusMessage { get; }

    public ThermomachineProgramUiState(
        bool hasHost,
        bool powered,
        bool powerDisabled,
        bool isHeater,
        float targetTemperature,
        float minTemperature,
        float maxTemperature,
        float lastEnergyDelta,
        string statusMessage = "")
    {
        HasHost = hasHost;
        Powered = powered;
        PowerDisabled = powerDisabled;
        IsHeater = isHeater;
        TargetTemperature = targetTemperature;
        MinTemperature = minTemperature;
        MaxTemperature = maxTemperature;
        LastEnergyDelta = lastEnergyDelta;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum ThermomachineProgramAction : byte
{
    Refresh,
    TogglePower,
    SetTemperature
}

[Serializable, NetSerializable]
public sealed class ThermomachineProgramActionMessage : BoundUserInterfaceMessage
{
    public ThermomachineProgramAction Action { get; }
    public float Temperature { get; }

    public ThermomachineProgramActionMessage(ThermomachineProgramAction action, float temperature = Atmospherics.T20C)
    {
        Action = action;
        Temperature = temperature;
    }
}
