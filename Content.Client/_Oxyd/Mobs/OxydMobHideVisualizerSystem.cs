using Content.Shared._Oxyd.Mobs;
using Robust.Client.GameObjects;

namespace Content.Client._Oxyd.Mobs;

/// <summary>
/// Generalized client visualizer for <see cref="OxydMobHideComponent"/>. Swaps sprite draw depth
/// whenever <see cref="OxydMobHideVisuals.Hidden"/> changes on any hide-capable mob.
/// </summary>
public sealed partial class OxydMobHideVisualizerSystem : EntitySystem
{
    [Dependency] private SpriteSystem _sprite = default!;
    [Dependency] private AppearanceSystem _appearance = default!;

    [SubscribeLocalEvent]
    private void OnAppearanceChange(Entity<OxydMobHideComponent> ent, ref AppearanceChangeEvent args)
    {
        if (args.Sprite == null)
            return;

        if (!_appearance.TryGetData<bool>(ent.Owner, OxydMobHideVisuals.Hidden, out var hidden, args.Component))
            return;

        var depth = hidden
            ? (int) ent.Comp.HiddenDrawDepth
            : (int) ent.Comp.NormalDrawDepth;
        _sprite.SetDrawDepth((ent.Owner, args.Sprite), depth);
    }
}
