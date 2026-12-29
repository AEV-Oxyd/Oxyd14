using Content.Client.SubFloor;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared.Atmos.Piping;
using Content.Shared.SubFloor;
using Robust.Client.GameObjects;

namespace Content.Client._Oxyd.ZLevels.Visualizers;

/// <summary>
/// Renders up/down connection indicator overlay layers on vertical Z-level risers
/// (cables, atmospheric pipes, and fiber optic trunks) when connected to adjacent decks.
/// </summary>
public sealed partial class ZRiserVisualizerSystem : EntitySystem
{
    [Dependency] private SpriteSystem _sprite = default!;

    private EntityQuery<SpriteComponent> _spriteQuery;
    private EntityQuery<SubFloorHideComponent> _subFloorQuery;

    public override void Initialize()
    {
        base.Initialize();

        _spriteQuery = GetEntityQuery<SpriteComponent>();
        _subFloorQuery = GetEntityQuery<SubFloorHideComponent>();
    }

    [SubscribeLocalEvent]
    private void OnInit(Entity<ZRiserVisualizerComponent> ent, ref ComponentInit args)
    {
        if (!_spriteQuery.TryComp(ent.Owner, out var sprite))
            return;

        ConfigureLayer((ent.Owner, sprite), ZRiserVisualLayers.Up, ent.Comp.RsiPath, ent.Comp.UpState, ent.Comp.UpColor);
        ConfigureLayer((ent.Owner, sprite), ZRiserVisualLayers.Down, ent.Comp.RsiPath, ent.Comp.DownState, ent.Comp.DownColor);
    }

    [SubscribeLocalEvent(after: [typeof(SubFloorHideSystem)])]
    private void OnAppearanceChange(Entity<ZRiserVisualizerComponent> ent, ref AppearanceChangeEvent args)
    {
        if (args.Sprite == null || !args.Sprite.Visible)
            return;

        if (!args.TryGetData<ZRiserConnectionFlags>(ZRiserVisuals.ConnectedDirections, out var flags))
            flags = ZRiserConnectionFlags.None;

        var hasSubFloor = _subFloorQuery.HasComp(ent.Owner);
        Color? pipeColor = ent.Comp.UsePipeColor && args.TryGetData<Color>(PipeColorVisuals.Color, out var colorData)
            ? colorData
            : null;

        UpdateLayer(
            (ent.Owner, args.Sprite),
            ZRiserVisualLayers.Up,
            flags.HasFlag(ZRiserConnectionFlags.Up),
            hasSubFloor,
            pipeColor ?? ent.Comp.UpColor);

        UpdateLayer(
            (ent.Owner, args.Sprite),
            ZRiserVisualLayers.Down,
            flags.HasFlag(ZRiserConnectionFlags.Down),
            hasSubFloor,
            pipeColor ?? ent.Comp.DownColor);
    }

    private void ConfigureLayer(
        Entity<SpriteComponent?> ent,
        ZRiserVisualLayers layerKey,
        Robust.Shared.Utility.ResPath rsiPath,
        string state,
        Color? color)
    {
        var layer = _sprite.LayerMapReserve(ent, layerKey);
        _sprite.LayerSetRsi(ent, layer, rsiPath);
        _sprite.LayerSetRsiState(ent, layer, state);
        if (color is { } c)
            _sprite.LayerSetColor(ent, layer, c);
        _sprite.LayerSetVisible(ent, layer, false);
    }

    private void UpdateLayer(
        Entity<SpriteComponent> ent,
        ZRiserVisualLayers layerKey,
        bool connected,
        bool hasSubFloor,
        Color? tint)
    {
        if (!_sprite.LayerMapTryGet(ent.AsNullable(), layerKey, out var idx, false))
            return;

        var layer = ent.Comp[idx];
        layer.Visible = hasSubFloor ? layer.Visible && connected : connected;

        if (tint is { } color)
            layer.Color = color.WithAlpha(layer.Color.A);
    }
}
