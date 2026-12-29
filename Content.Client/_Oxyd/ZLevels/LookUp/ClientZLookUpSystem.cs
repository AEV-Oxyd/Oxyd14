using System.Numerics;
using Content.Client.Mapping;
using Content.Shared._Oxyd.Visibility;
using Content.Shared._Oxyd.ZLevels.LookUp;
using Content.Shared.Input;
using Robust.Client.Player;
using Robust.Client.State;
using Robust.Shared.Graphics;
using Robust.Shared.Input.Binding;
using Robust.Shared.Map;

namespace Content.Client._Oxyd.ZLevels.LookUp;

/// <summary>
/// Client Look-Up keybind handler (<c>L</c>) and viewport visibility/preview query helper.
/// </summary>
public sealed partial class ClientZLookUpSystem : SharedZLookUpSystem
{
    // 1. EntitySystem dependencies
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IStateManager _state = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private TileVisibilitySystem _tileVisibility = default!;

    // 6. Overrides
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

    // 7. Methods
    private void HandleLookUpKey()
    {
        if (_state.CurrentState is MappingState)
            return;

        if (_player.LocalEntity is not { Valid: true } local || !LookUpQuery.HasComp(local))
            return;

        RaiseNetworkEvent(new ZLookUpToggleRequestEvent());
    }

    /// <summary>
    /// Returns true when Look-Up view blockage and 3D view-angle occlusion must be enforced
    /// (normal players with FOV enabled; ghosts and observers with FOV disabled remain unoccluded).
    /// </summary>
    public bool ShouldApplyLookUpOcclusion(IEye? eye)
    {
        if (eye == null || !eye.DrawFov)
            return false;

        if (_player.LocalEntity is not { Valid: true } local)
            return false;

        return !GhostQuery.HasComp(local);
    }

    /// <summary>
    /// Returns true when the local player is actively looking up in either <see cref="ZLookUpMode.Overlay"/>
    /// or <see cref="ZLookUpMode.EyeAbove"/> mode on the deck currently rendered by <paramref name="viewportMapId"/>.
    /// </summary>
    public bool IsViewportLookingUp(MapId viewportMapId)
    {
        if (viewportMapId == MapId.Nullspace)
            return false;

        if (CurrentMode == ZLookUpMode.Overlay)
            return TryGetLocalLookUpOverlay(out _, out _, out _, out var lowerMapId) && lowerMapId == viewportMapId;

        return TryGetLocalLookUpEyeAbove(out _, out _, out _, out var upperMapId, out _) && upperMapId == viewportMapId;
    }

    /// <summary>
    /// Returns true when the local player is actively looking up in <see cref="ZLookUpMode.Overlay"/> mode
    /// and a valid Deck <c>+1</c> map exists directly above their current deck.
    /// </summary>
    public bool TryGetLocalLookUpOverlay(out EntityUid upperMapUid, out MapId upperMapId, out int upperDepth)
    {
        return TryGetLocalLookUpOverlay(out upperMapUid, out upperMapId, out upperDepth, out _);
    }

    /// <summary>
    /// Returns true when the local player is actively looking up in <see cref="ZLookUpMode.Overlay"/> mode
    /// and resolves both their Deck <c>0</c> map ID and the Deck <c>+1</c> map above them.
    /// </summary>
    public bool TryGetLocalLookUpOverlay(
        out EntityUid upperMapUid,
        out MapId upperMapId,
        out int upperDepth,
        out MapId lowerMapId)
    {
        upperMapUid = EntityUid.Invalid;
        upperMapId = MapId.Nullspace;
        upperDepth = 0;
        lowerMapId = MapId.Nullspace;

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
        lowerMapId = xform.MapID;
        return true;
    }

    /// <summary>
    /// Returns true when the local player is actively looking up in <see cref="ZLookUpMode.EyeAbove"/> mode
    /// and resolves both their Deck <c>0</c> position and the Deck <c>+1</c> map being viewed.
    /// </summary>
    public bool TryGetLocalLookUpEyeAbove(
        out EntityUid lowerMapUid,
        out MapId lowerMapId,
        out EntityUid upperMapUid,
        out MapId upperMapId,
        out Vector2 playerWorldPos)
    {
        lowerMapUid = EntityUid.Invalid;
        lowerMapId = MapId.Nullspace;
        upperMapUid = EntityUid.Invalid;
        upperMapId = MapId.Nullspace;
        playerWorldPos = Vector2.Zero;

        if (CurrentMode != ZLookUpMode.EyeAbove)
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

        lowerMapUid = curMapUid;
        lowerMapId = xform.MapID;
        upperMapId = upperMap.MapId;
        playerWorldPos = _transform.GetWorldPosition(xform);
        return true;
    }

    /// <summary>
    /// Returns true if clicking <paramref name="clickCoords"/> while looking up in Overlay mode targets
    /// a visible Deck <c>+1</c> tile (prevents clicking/examining through solid roofs, Deck 0 walls, or occluded angles).
    /// </summary>
    public bool IsLookUpClickVisible(MapCoordinates clickCoords, MapId upperMapId, Vector2 eyeWorldPos, IEye? eye)
    {
        if (!ShouldApplyLookUpOcclusion(eye))
            return true;

        var viewerWorldPos = eyeWorldPos;
        if (_player.LocalEntity is { Valid: true } local &&
            XformQuery.TryComp(local, out var xform) &&
            xform.MapID == clickCoords.MapId)
        {
            viewerWorldPos = _transform.GetWorldPosition(xform);
        }

        return _tileVisibility.IsWorldPosVisibleLookingUp(clickCoords.MapId, upperMapId, viewerWorldPos, clickCoords.Position);
    }
}
