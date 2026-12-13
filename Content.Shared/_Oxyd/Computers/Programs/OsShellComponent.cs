using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// Shared operating system shell component attached to every interactive OS boot program
/// (NTOS Desktop, Embedded OS, PDA OS, Server OS, Network Core OS).
/// Centralizes common OS view state, child-app lifecycle, hardware/network actions,
/// and auth BUI handling in a single system instead of duplicating handlers across each OS.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class OsShellComponent : Component
{
    [DataField]
    public OsShellView CurrentView = OsShellView.Home;

    [DataField]
    public bool DefaultAppLaunched;

    /// <summary>
    /// Toast source title used for generic OS shell notifications (e.g. "NTOS", "PDA OS", "SERVER OS").
    /// </summary>
    [DataField]
    public string SourceTitle = "NTOS";

    /// <summary>
    /// When true, switching views respects the host machine's physical <c>LockComponent</c>
    /// (keeping the locked machine pinned on <see cref="OsShellView.ActiveApp"/>).
    /// </summary>
    [DataField]
    public bool RespectHostLock;

    /// <summary>
    /// When true, leaving <see cref="OsShellView.ActiveApp"/> switches <c>ActiveProgram</c> back to the boot OS
    /// instead of only raising <see cref="ProgramDeactivatedEvent"/> on the child.
    /// </summary>
    [DataField]
    public bool SwitchToBootOnNonAppView;

    /// <summary>
    /// When true, view tab management is handled by the specialized OS component (e.g. Network Core OS 4-tab layout).
    /// </summary>
    [DataField]
    public bool UseCustomViewTabs;
}

/// <summary>
/// Raised locally on an OS boot program entity whenever its UI state needs to be rebuilt and sent to open clients.
/// </summary>
[ByRefEvent]
public readonly record struct OsShellRefreshUiEvent(EntityUid ProgramUid, EntityUid ComputerUid);

/// <summary>
/// Raised locally on an OS boot program entity before closing a child program via the OS shell.
/// Specialized OS systems (e.g. Server OS <c>/sys/boot.cfg</c> always-run guard) may set <see cref="Cancelled"/> to true.
/// </summary>
[ByRefEvent]
public record struct OsShellBeforeCloseProgramEvent(EntityUid ComputerUid, EntityUid TargetProgramUid, EntityUid Actor)
{
    public bool Cancelled;
}
