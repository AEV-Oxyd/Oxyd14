using Content.Client.Sandbox;

namespace Content.Client._Oxyd.UI.PanelHandlers;

/// <summary>
/// Availability handler for the "OOC" category.
/// Listens for sandbox availability changes and evaluates each OOC entry individually.
/// </summary>
public sealed partial class OocCategoryHandler : StatPanelCategoryHandler
{
    public const string CategoryName = "OOC";

    [Dependency] private SandboxSystem _sandboxSystem = default!;

    public override string Category => CategoryName;

    public OocCategoryHandler()
    {
        IoCManager.Resolve<IEntitySystemManager>().DependencyCollection.InjectDependencies(this);
    }

    protected override void OnActivate(StatusPanelSystem panelSystem)
    {
        _sandboxSystem.SandboxEnabled += NotifyAvailabilityChanged;
        _sandboxSystem.SandboxDisabled += NotifyAvailabilityChanged;
    }

    protected override void OnDeactivate()
    {
        _sandboxSystem.SandboxEnabled -= NotifyAvailabilityChanged;
        _sandboxSystem.SandboxDisabled -= NotifyAvailabilityChanged;
    }
}
