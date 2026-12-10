namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// Centralized static holder of all default computer, OS, and host machine action strings.
/// </summary>
public static class ComputerActions
{
    // Core OS / hardware actions
    public const string EjectDisk = "eject_disk";
    public const string SelectAcc = "select_acc";
    public const string SwipeAuth = "swipe_auth";
    public const string LogoutAuth = "logout_auth";

    // PDA / handheld host actions
    public const string EjectId = "eject_id";
    public const string EjectPen = "eject_pen";
    public const string EjectPai = "eject_pai";
    public const string ToggleFlashlight = "toggle_flashlight";
    public const string ShowRingtone = "show_ringtone";
    public const string ShowMusic = "show_music";
    public const string ShowUplink = "show_uplink";
    public const string LockUplink = "lock_uplink";

    // Common device control & telemetry actions
    public const string Status = "status";
    public const string StatusRequest = "status_request";

    // Server OS download access & record sync actions
    public const string SetDownloadAccess = "set_download_access";
    public const string ClearDownloadAccess = "clear_download_access";
    public const string ToggleDataServerAutoSync = "toggle_dataserver_autosync";
    public const string ResyncDataServerRecords = "resync_dataserver_records";
}
