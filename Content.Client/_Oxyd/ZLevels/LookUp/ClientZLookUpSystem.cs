using Content.Client.Mapping;
using Content.Shared._Oxyd.ZLevels.LookUp;
using Content.Shared.Input;
using Robust.Client.Player;
using Robust.Client.State;
using Robust.Shared.Input.Binding;
using Robust.Shared.Map;

namespace Content.Client._Oxyd.ZLevels.LookUp;

/// <summary>
/// Client Look-Up keybind handler (<c>L</c>) and viewport overlay query helper.
/// </summary>
public sealed partial class ClientZLookUpSystem : SharedZLookUpSystem
{
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IStateManager _state = default!;

    public override void Initialize()
    {
        base.Initialize();

        CommandBinds.Builder
            .Bind(ContentKeyFunctions.ZLookUp, InputCmdHandler.FromDelegate(_ => HandleLookUpKey(), handle: false))
            .Register<ClientZLookUpSystem>();
    }

    public override void Shutdown()
    {
        base.Shutdown();
        CommandBinds.Unregister<ClientZLookUpSystem>();
    }

    private void HandleLookUpKey()
    {
        if (_state.CurrentState is MappingState)
            return;

        if (_player.LocalEntity is not { Valid: true } local || !LookUpQuery.HasComp(local))
            return;

        RaiseNetworkEvent(new ZLookUpToggleRequestEvent());
    }

    /// <summary>
    /// Returns true when the local player is actively looking up in <see cref="ZLookUpMode.Overlay"/> mode
    /// and a valid Deck <c>+1</c> map exists directly above their current deck.
    /// </summary>
    public bool TryGetLocalLookUpOverlay(out EntityUid upperMapUid, out MapId upperMapId, out int upperDepth)
    {
        upperMapUid = EntityUid.Invalid;
        upperMapId = MapId.Nullspace;
        upperDepth = 0;

        if (CurrentMode != ZLookUpMode.Overlay)
            return false;

        if (_player.LocalEntity is not { Valid: true } local ||
            !LookUpQuery.TryComp(local, out var lookUp) ||
            !lookUp.Active ||
            !XformQuery.TryComp(local, out var xform) ||
            xform.MapUid is not { } curMapUid)
        {
            return false;
        }

        if (!ZLevels.TryGetMapOffset(curMapUid, +1, out upperMapUid) ||
            !MapQuery.TryComp(upperMapUid, out var upperMap))
        {
            return false;
        }

        upperMapId = upperMap.MapId;
        upperDepth = ZLevels.GetDepth(upperMapUid);
        return true;
    }
}
