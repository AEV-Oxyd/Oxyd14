using Content.Server.Atmos.EntitySystems;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.IgnitionSource;
using Content.Shared.Maps;
using Robust.Shared.Map;

namespace Content.Server.IgnitionSource;

public sealed partial class IgnitionSourceSystem : SharedIgnitionSourceSystem
{
    [Dependency] private AtmosphereSystem _atmosphere = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private TurfSystem _turf = default!;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var query = EntityQueryEnumerator<IgnitionSourceComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var comp, out var xform))
        {
            if (!comp.Ignited)
                continue;

            if (xform.GridUid is { } gridUid)
            {
                var position = _transform.GetGridOrMapTilePosition(uid, xform);
                // TODO: Should this be happening every single tick?
                _atmosphere.HotspotExpose(gridUid, position, comp.Temperature, 50, uid, true);

                // Rising heat/sparks through an open floor above can also ignite flammable gas on Deck(z + 1).
                if (_zLevels.TryResolveAlignedTile(gridUid, position, +1, out var aboveGridUid, out var aboveGrid, out var abovePos) &&
                    (!_map.TryGetTile(aboveGrid, abovePos, out var aboveTile) || !_turf.IsTileAirtightFloor(aboveTile)))
                {
                    _atmosphere.HotspotExpose(aboveGridUid, abovePos, comp.Temperature, 50, uid, true);
                }
            }
        }
    }
}
