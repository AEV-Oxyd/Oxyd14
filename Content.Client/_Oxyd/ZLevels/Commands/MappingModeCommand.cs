using Content.Client.Administration.Managers;
using Content.Client.Gameplay;
using Content.Client.Mapping;
using Content.Shared.Administration;
using Robust.Client.State;
using Robust.Shared.Console;

namespace Content.Client._Oxyd.ZLevels.Commands;

/// <summary>
/// Toggles the client between <see cref="MappingState"/> (Mapping Mode UI with Z-level toolbar)
/// and <see cref="GameplayState"/>.
/// </summary>
public sealed class MappingModeCommand : LocalizedCommands
{
    [Dependency] private IClientAdminManager _admin = default!;
    [Dependency] private IStateManager _stateManager = default!;

    public override string Command => "mappingmode";
    public override string Description => "Toggles Mapping Mode UI (with Multi-Z deck controls).";
    public override string Help => "Usage: mappingmode";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (!_admin.HasFlag(AdminFlags.Mapping))
        {
            shell.WriteError("You need Mapping admin permissions to enter Mapping Mode.");
            return;
        }

        if (_stateManager.CurrentState is MappingState)
        {
            _stateManager.RequestStateChange<GameplayState>();
            shell.WriteLine("Exited Mapping Mode UI.");
        }
        else
        {
            _stateManager.RequestStateChange<MappingState>();
            shell.WriteLine("Entered Mapping Mode UI.");
        }
    }
}
