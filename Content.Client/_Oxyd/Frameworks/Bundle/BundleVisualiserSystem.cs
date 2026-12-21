using System.Numerics;
using Content.Shared;
using Content.Shared._Oxyd.Framework.Bundles;
using Robust.Client.GameObjects;

namespace Content.Client._Oxyd.Framework.Bundle;

/// <summary>
/// Re-bakes bundled item sprite layers with zero frame delay by running after <see cref="AppearanceSystem"/>
/// and flushing deduplicated dirty bundles in <see cref="FrameUpdate"/>.
/// Ready to swap directly to AfterAppearanceChangedEvent once RobustToolbox is bumped.
/// </summary>
public sealed partial class BundleVisualiserSystem : VisualizerSystem<BundableComponent>
{
    [Dependency] private ContainerSystem _containers = default!;
    [Dependency] private OxydPredContainerSystem _predCont = default!;

    private const string LayerPrefix = "bundle_layer_";

    private readonly HashSet<EntityUid> _dirtyBundles = new();

    public override void Initialize()
    {
        base.Initialize();
        UpdatesAfter.Add(typeof(AppearanceSystem));
    }

    protected override void OnAppearanceChange(EntityUid uid, BundableComponent component, ref AppearanceChangeEvent args)
    {
        base.OnAppearanceChange(uid, component, ref args);
        if (_containers.TryGetContainingContainer(uid, out var container) && HasComp<BundleComponent>(container.Owner))
            _dirtyBundles.Add(container.Owner);
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);
        if (_dirtyBundles.Count == 0)
            return;

        foreach (var thing in _dirtyBundles)
        {
            if (TerminatingOrDeleted(thing) || EntityManager.IsQueuedForDeletion(thing))
                continue;
            if (!TryComp<BundleComponent>(thing, out _))
                continue;
            if (!TryComp<SpriteComponent>(thing, out var selfSprite))
                continue;

            RebuildBundleSprite((thing, selfSprite));
        }

        _dirtyBundles.Clear();
    }

    public void MarkDirty(EntityUid uid) => _dirtyBundles.Add(uid);

    [SubscribeLocalEvent]
    private void OnBundleStartup(Entity<BundleComponent> ent, ref ComponentStartup args)
        => _dirtyBundles.Add(ent.Owner);

    [SubscribeLocalEvent]
    private void OnBundleAfterState(Entity<BundleComponent> ent, ref AfterAutoHandleStateEvent args)
        => _dirtyBundles.Add(ent.Owner);

    private void RebuildBundleSprite(Entity<SpriteComponent> target)
    {
        Entity<SpriteComponent?> targetOpt = (target.Owner, target.Comp);

        // Clear previous managed layers.
        var layerIdx = 0;
        while (SpriteSystem.TryGetLayer(targetOpt, LayerPrefix + layerIdx, out _, false))
        {
            SpriteSystem.RemoveLayer(targetOpt, LayerPrefix + layerIdx, false);
            layerIdx++;
        }

        if (!_predCont.GetContainer(target.Owner, BundleSystem.storeKey, out var cont))
            return;

        var outIndex = 0;
        var netBundle = GetNetEntity(target.Owner);
        for (var i = 0; i < cont.contained.Count; i++)
        {
            var ent = cont.contained[i];
            if (TerminatingOrDeleted(ent) || !TryComp<SpriteComponent>(ent, out var sprite))
                continue;

            var offset = ComputeDeterministicOffset(netBundle, GetNetEntity(ent));
            foreach (var rawLayer in sprite.AllLayers)
            {
                if (rawLayer is not SpriteComponent.Layer layerData)
                    continue;

                var key = LayerPrefix + outIndex;
                var protoData = layerData.ToPrototypeData();
                // ToPrototypeData() omits BaseRSI, raw Texture, and Offset; set RsiPath before LayerSetData so
                // resolving State never logs a missing-RSI error on blank layers.
                if (layerData.ActualRsi is { } actualRsi)
                {
                    protoData.RsiPath = actualRsi.Path.ToString();
                }
                else
                {
                    protoData.State = null;
                }

                var layerIndex = SpriteSystem.LayerMapReserve(targetOpt, key);
                SpriteSystem.LayerSetData(targetOpt, layerIndex, protoData);

                if (layerData.ActualRsi is null && layerData.Texture is { } tex)
                {
                    SpriteSystem.LayerSetTexture(targetOpt, layerIndex, tex);
                }

                SpriteSystem.LayerSetOffset(targetOpt, layerIndex, layerData.Offset + offset);
                outIndex++;
            }
        }
    }

    private static Vector2 ComputeDeterministicOffset(NetEntity bundle, NetEntity item)
    {
        var hash = HashCode.Combine(bundle.Id, item.Id);
        var ox = (((hash & 0xFF) / 255f) - 0.5f) * 0.08f;
        var oy = ((((hash >> 8) & 0xFF) / 255f) - 0.5f) * 0.08f;
        return new Vector2(ox, oy);
    }
}
