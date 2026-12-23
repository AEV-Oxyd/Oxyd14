using Content.Client.Administration.Managers;
using Robust.Client.Console;

namespace Content.Client._Oxyd.UI.PanelHandlers;

/// <summary>
/// Availability handler for the "Admin" category.
/// Listens for admin status changes and evaluates each admin entry individually.
/// </summary>
public sealed partial class AdminCategoryHandler : StatPanelCategoryHandler
{
    public const string CategoryName = "Admin";

    [Dependency] private IClientAdminManager _adminManager = default!;
    [Dependency] private IClientConGroupController _conGroups = default!;

    public override string Category => CategoryName;

    public AdminCategoryHandler()
    {
        IoCManager.InjectDependencies(this);
    }

    protected override void OnActivate(StatusPanelSystem panelSystem)
    {
        _adminManager.AdminStatusUpdated += NotifyAvailabilityChanged;
    }

    protected override void OnDeactivate()
    {
        _adminManager.AdminStatusUpdated -= NotifyAvailabilityChanged;
    }

    public override bool IsEntryAvailable(StatPanelEntry entry)
    {
        if (entry.IsAvailable != null)
            return entry.IsAvailable();

        return _conGroups.CanAdminMenu();
    }
}
