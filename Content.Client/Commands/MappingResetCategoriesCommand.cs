using Content.Client.Mapping;
using Content.Shared.Administration;
using JetBrains.Annotations;
using Robust.Client.State;
using Robust.Shared.Console;
using Robust.Shared.ContentPack;
using Robust.Shared.Prototypes;

namespace Content.Client.Commands;

[UsedImplicitly, AnyCommand]
public sealed partial class MappingResetCategoriesCommand : LocalizedCommands
{
    [Dependency] private ILogManager _log = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceManager _resources = default!;
    [Dependency] private IStateManager _stateManager = default!;

    public override string Command => "mappingresetcategories";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length != 0)
        {
            shell.WriteError(Help);
            return;
        }

        int rootCount;
        if (_stateManager.CurrentState is MappingState mappingState)
        {
            rootCount = mappingState.ResetCategoriesToDefaults();
        }
        else
        {
            var store = new MappingCategoryStore(_resources, _log.GetSawmill("mapping"));
            store.ResetToDefaults(_prototypes);
            rootCount = store.Categories.Count;
        }

        shell.WriteLine(LocalizationManager.GetString("cmd-mappingresetcategories-success", ("count", rootCount)));
    }
}
