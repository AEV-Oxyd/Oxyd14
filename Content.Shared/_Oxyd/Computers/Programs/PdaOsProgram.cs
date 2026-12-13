using Robust.Shared.GameStates;
using Robust.Shared.Maths;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// Dedicated handheld Operating System program for PDAs (/bin/pda_os.nte -> OxydPdaOsProgram).
/// Provides a pocket-first dashboard for PDA hardware slots, station status, utilities,
/// quick-launch apps, and full child program hosting.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class PdaOsProgramComponent : Component
{
}

[Serializable, NetSerializable]
public sealed class PdaOsUiState : BoundUserInterfaceState
{
    public string HostTitle { get; }
    public string HostSubtitle { get; }
    public string BorderColor { get; }
    public string? OwnerName { get; }
    public string? OwnerJob { get; }
    public string? StationName { get; }
    public string? StationAlertLevel { get; }
    public Color StationAlertColor { get; }
    public string? InsertedIdName { get; }
    public string? InsertedPenName { get; }
    public string? InsertedPaiName { get; }
    public string? InsertedDiskName { get; }
    public bool FlashlightOn { get; }
    public bool HasRinger { get; }
    public bool HasInstrument { get; }
    public bool HasUplinkUnlocked { get; }
    public OsShellView CurrentView { get; }
    public NetEntity? ActiveChildProgram { get; }
    public List<OsProgramEntryDto> InstalledExecutables { get; }
    public List<OsProgramEntryDto> RunningPrograms { get; }
    public List<MirroredDevicePortInfo> DevicePorts { get; }
    public OsHardwareSummaryDto Hardware { get; }
    public string? OsAuthLabel { get; }

    public PdaOsUiState(
        string hostTitle,
        string hostSubtitle,
        string borderColor,
        string? ownerName,
        string? ownerJob,
        string? stationName,
        string? stationAlertLevel,
        Color stationAlertColor,
        string? insertedIdName,
        string? insertedPenName,
        string? insertedPaiName,
        string? insertedDiskName,
        bool flashlightOn,
        bool hasRinger,
        bool hasInstrument,
        bool hasUplinkUnlocked,
        OsShellView currentView,
        NetEntity? activeChildProgram,
        List<OsProgramEntryDto> installedExecutables,
        List<OsProgramEntryDto> runningPrograms,
        List<MirroredDevicePortInfo> devicePorts,
        OsHardwareSummaryDto hardware,
        string? osAuthLabel = null)
    {
        HostTitle = hostTitle;
        HostSubtitle = hostSubtitle;
        BorderColor = borderColor;
        OwnerName = ownerName;
        OwnerJob = ownerJob;
        StationName = stationName;
        StationAlertLevel = stationAlertLevel;
        StationAlertColor = stationAlertColor;
        InsertedIdName = insertedIdName;
        InsertedPenName = insertedPenName;
        InsertedPaiName = insertedPaiName;
        InsertedDiskName = insertedDiskName;
        FlashlightOn = flashlightOn;
        HasRinger = hasRinger;
        HasInstrument = hasInstrument;
        HasUplinkUnlocked = hasUplinkUnlocked;
        CurrentView = currentView;
        ActiveChildProgram = activeChildProgram;
        InstalledExecutables = installedExecutables;
        RunningPrograms = runningPrograms;
        DevicePorts = devicePorts;
        Hardware = hardware;
        OsAuthLabel = osAuthLabel;
    }
}
