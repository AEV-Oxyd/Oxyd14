using Content.Client._Oxyd.ZLevels.LookUp;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Client.Player;
using Robust.Shared.Graphics;
using Robust.Shared.Map;

namespace Content.Client._Oxyd.ZLevels.Systems;

/// <summary>
/// Local event raised by <c>ScalingViewport.PixelToMap</c> so viewport coordinate remapping
/// (Look-Up Overlay, ladder preview, stair portals) lives in systems rather than UI controls.
/// </summary>
[ByRefEvent]
public record struct ResolveViewportMapCoordsEvent(
    MapCoordinates MapCoords,
    IEye Eye);

/// <summary>
/// Client-side concrete implementation of <see cref="SharedZLevelsSystem"/>,
/// handling viewport cursor-to-deck coordinate resolution across Look-Up, ladders, and stairs.
/// </summary>
public sealed partial class ClientZLevelsSystem : SharedZLevelsSystem
{
    // 1. EntitySystem dependencies
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private ClientZLookUpSystem _lookUp = default!;
    [Dependency] private SharedZLadderSystem _ladders = default!;
    [Dependency] private SharedZStairSystem _stairs = default!;

    // 7. Methods
    [SubscribeLocalEvent]
    private void OnResolveViewportMapCoords(ref ResolveViewportMapCoordsEvent args)
    {
        var mapCoords = args.MapCoords;
        if (mapCoords.MapId == MapId.Nullspace)
            return;

        // 1) Look-Up active (Overlay or EyeAbove): suppress ladder/stair preview cursor remapping while looking up.
        // In Overlay mode, clicks on visible Deck +1 tiles resolve onto Deck +1; occluded clicks stay un-remapped.
        if (_lookUp.IsViewportLookingUp(mapCoords.MapId))
        {
            if (_lookUp.TryGetLocalLookUpOverlay(out _, out var upperLookUpMapId, out _) &&
                _lookUp.IsLookUpClickVisible(mapCoords, upperLookUpMapId, args.Eye.Position.Position, args.Eye))
            {
                args.MapCoords = new MapCoordinates(mapCoords.Position, upperLookUpMapId);
            }

            return;
        }

        // 2) Ladder 3-tile preview: clicking within the visible preview ring (including the above/below ladder
        // shown in the preview, which triggers climbing up/down via the local ladder) resolves to Deck ±1.
        if (_player.LocalEntity is { Valid: true } localPlayer &&
            _ladders.TryResolveCursorThroughLadderPreview(localPlayer, mapCoords, out var ladderTargetCoords, allowLadderTileTarget: true))
        {
            args.MapCoords = ladderTargetCoords;
            return;
        }

        // 3) Upward stair portal cone: clicking inside the stair portal resolves onto Deck +1.
        if (_stairs.TryResolveCursorThroughUpwardStairPortal(mapCoords, args.Eye.Position.Position, out var upperCoords))
        {
            args.MapCoords = upperCoords;
        }
    }
}
