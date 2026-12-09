using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Content.Shared.Medical.HealthAnalyzer;
using Content.Shared.MedicalScanner;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// NTOS Embedded CryoPod program (/bin/cryopod.nte) with local host and network access.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class CryoPodProgramComponent : Component
{
    [DataField]
    public string? TargetGuid;

    [DataField]
    public string StatusMessage = string.Empty;
}

[Serializable, NetSerializable]
public sealed class CryoPodTargetDto
{
    public string Guid { get; }
    public string Name { get; }
    public bool Powered { get; }
    public bool HasPatient { get; }
    public string PatientName { get; }

    public CryoPodTargetDto(string guid, string name, bool powered, bool hasPatient, string patientName = "")
    {
        Guid = guid;
        Name = name;
        Powered = powered;
        HasPatient = hasPatient;
        PatientName = patientName;
    }
}

[Serializable, NetSerializable]
public sealed class CryoPodProgramUiState : BoundUserInterfaceState
{
    public bool HasTarget { get; }
    public bool IsRemoteHost { get; }
    public string TargetGuid { get; }
    public string TargetName { get; }
    public List<CryoPodTargetDto> AvailableTargets { get; }
    public bool Powered { get; }
    public bool Locked { get; }
    public GasMixEntry? GasMix { get; }
    public HealthAnalyzerUiState? Health { get; }
    public FixedPoint2? BeakerCapacity { get; }
    public List<ReagentQuantity>? Beaker { get; }
    public List<ReagentQuantity>? Injecting { get; }
    public bool HasDamage { get; }
    public string StatusMessage { get; }

    public CryoPodProgramUiState(
        bool hasTarget,
        bool isRemoteHost,
        string targetGuid,
        string targetName,
        List<CryoPodTargetDto> availableTargets,
        bool powered,
        bool locked,
        GasMixEntry? gasMix,
        HealthAnalyzerUiState? health,
        FixedPoint2? beakerCapacity,
        List<ReagentQuantity>? beaker,
        List<ReagentQuantity>? injecting,
        bool hasDamage,
        string statusMessage = "")
    {
        HasTarget = hasTarget;
        IsRemoteHost = isRemoteHost;
        TargetGuid = targetGuid;
        TargetName = targetName;
        AvailableTargets = availableTargets;
        Powered = powered;
        Locked = locked;
        GasMix = gasMix;
        Health = health;
        BeakerCapacity = beakerCapacity;
        Beaker = beaker;
        Injecting = injecting;
        HasDamage = hasDamage;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum CryoPodProgramAction : byte
{
    Refresh,
    SelectTarget,
    EjectPatient,
    EjectBeaker,
    Inject
}

[Serializable, NetSerializable]
public sealed class CryoPodProgramActionMessage : BoundUserInterfaceMessage
{
    public CryoPodProgramAction Action { get; }
    public string TargetGuid { get; }
    public FixedPoint2 Quantity { get; }

    public CryoPodProgramActionMessage(
        CryoPodProgramAction action,
        string targetGuid = "",
        FixedPoint2 quantity = default)
    {
        Action = action;
        TargetGuid = targetGuid;
        Quantity = quantity;
    }
}
