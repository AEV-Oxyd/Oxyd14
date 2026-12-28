using Content.Client.CombatMode;
using Content.Client.Interaction;
using Content.Client.Mapping;
using Content.Shared._Oxyd.ZLevels.Movement;
using Content.Shared.Input;
using Content.Shared.Interaction;
using Robust.Client.Player;
using Robust.Client.State;
using Robust.Shared.Input;
using Robust.Shared.Input.Binding;
using Robust.Shared.Player;

namespace Content.Client._Oxyd.ZLevels.Movement;

/// <summary>
/// Client input bindings for Z-level movement (<c>PageUp</c>/<c>PageDown</c>) and clicking a Deck <c>+1</c> tile
/// to climb up when standing on a climbed table/chair/support while Looking Up.
/// </summary>
public sealed partial class ClientZMovementSystem : SharedZMovementSystem
{
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IStateManager _state = default!;
    [Dependency] private CombatModeSystem _combatMode = default!;

    public override void Initialize()
    {
        base.Initialize();

        CommandBinds.Builder
            .Bind(ContentKeyFunctions.ZMoveUp, InputCmdHandler.FromDelegate(_ => HandleZMoveKey(+1), handle: false))
            .Bind(ContentKeyFunctions.ZMoveDown, InputCmdHandler.FromDelegate(_ => HandleZMoveKey(-1), handle: false))
            .BindBefore(
                EngineKeyFunctions.Use,
                new PointerInputCmdHandler(HandleLookUpSupportClimbClick, outsidePrediction: true),
                [typeof(DragDropSystem), typeof(SharedInteractionSystem)])
            .Register<ClientZMovementSystem>();
    }

    public override void Shutdown()
    {
        base.Shutdown();
        CommandBinds.Unregister<ClientZMovementSystem>();
    }

    private void HandleZMoveKey(int deltaZ)
    {
        // MappingState binds ZMoveUp/Down directly for admin mapping navigation.
        if (_state.CurrentState is MappingState)
            return;

        if (_player.LocalEntity is not { Valid: true })
            return;

        RaisePredictiveEvent(new ZMoveRequestEvent(deltaZ));
    }

    private bool HandleLookUpSupportClimbClick(in PointerInputCmdHandler.PointerInputCmdArgs args)
    {
        if (args.State != BoundKeyState.Down || _combatMode.IsInCombatMode())
            return false;

        if (_player.LocalEntity is not { Valid: true } user)
            return false;

        if (!ZLookUpQuery.TryComp(user, out var lookUp) || !lookUp.Active)
            return false;

        if (!IsOnClimbSupport(user) || Gravity.IsWeightless(user))
            return false;

        if (!CanClimbUpOntoTile(user, args.Coordinates, out _, out _))
            return false;

        RaisePredictiveEvent(new ZClimbUpTileRequestEvent(GetNetCoordinates(args.Coordinates)));
        return true;
    }
}
