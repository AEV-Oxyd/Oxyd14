using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Maps;
using Content.Shared.Physics;
using JetBrains.Annotations;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Shared.Construction.Conditions;

[UsedImplicitly]
[DataDefinition]
public sealed partial class TileNotBlocked : IConstructionCondition
{
    [DataField("filterMobs")] private bool _filterMobs = false;
    [DataField("failIfSpace")] private bool _failIfSpace = true;
    [DataField("failIfNotSturdy")] private bool _failIfNotSturdy = true;
    [DataField("allowOpenFloorAdjacentToSolid")] private bool _allowOpenFloorAdjacentToSolid = false;

    public bool AllowOpenFloorAdjacentToSolid => _allowOpenFloorAdjacentToSolid;

    public bool Condition(EntityUid user, EntityCoordinates location, Direction direction)
    {
        var entMan = IoCManager.Resolve<IEntityManager>();
        if (!entMan.TrySystem<TurfSystem>(out var turfSystem))
            return false;

        var mask = _filterMobs ? CollisionGroup.MobMask : CollisionGroup.Impassable;

        if (!turfSystem.TryGetTileRef(location, out var tileRef))
        {
            if (!_allowOpenFloorAdjacentToSolid ||
                !entMan.TrySystem<SharedZLevelsSystem>(out var edgeZLevels) ||
                !edgeZLevels.TryFindAdjacentGridForEdgePlacement(location, out var edgeGridUid, out var edgeGrid, out var edgeTileIdx))
            {
                return false;
            }

            return !turfSystem.IsTileBlocked(edgeGridUid, edgeTileIdx, mask, edgeGrid);
        }

        var allowedOnAdjacentOpen = false;
        if (_allowOpenFloorAdjacentToSolid &&
            entMan.TrySystem<SharedZLevelsSystem>(out var zLevels) &&
            zLevels.IsVerticalPassageTileOpen(tileRef.Value.Tile) &&
            entMan.TryGetComponent<MapGridComponent>(tileRef.Value.GridUid, out var grid))
        {
            allowedOnAdjacentOpen = zLevels.CanPlaceOnOpenOrSolidTile(tileRef.Value.GridUid, grid, tileRef.Value.GridIndices);
        }

        if (!allowedOnAdjacentOpen)
        {
            if (turfSystem.IsSpace(tileRef.Value) && _failIfSpace)
            {
                return false;
            }

            if (!turfSystem.GetContentTileDefinition(tileRef.Value).Sturdy && _failIfNotSturdy)
            {
                return false;
            }
        }

        return !turfSystem.IsTileBlocked(tileRef.Value, mask);
    }

    public ConstructionGuideEntry GenerateGuideEntry()
    {
        return new ConstructionGuideEntry
        {
            Localization = "construction-step-condition-tile-not-blocked",
        };
    }
}
