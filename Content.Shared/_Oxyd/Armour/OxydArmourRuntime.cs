using System.Runtime.CompilerServices;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Armour;

[Serializable, NetSerializable]
public sealed class OxydArmourRuntimeLayer : IEquatable<OxydArmourRuntimeLayer>
{
    public OxydArmourDegradationModel DegradationModel;
    public OxydFlatBlocks FlatBlocks;
    public OxydArmourModelConfig? ModelConfig;

    public OxydArmourRuntimeLayer Clone() => new()
    {
        DegradationModel = DegradationModel,
        FlatBlocks = FlatBlocks.Clone(),
        ModelConfig = ModelConfig?.Clone(),
    };

    public bool Equals(OxydArmourRuntimeLayer? other)
        => other is not null &&
           DegradationModel == other.DegradationModel &&
           FlatBlocks.Equals(other.FlatBlocks) &&
           Equals(ModelConfig, other.ModelConfig);

    public override bool Equals(object? obj) => obj is OxydArmourRuntimeLayer other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine((byte)DegradationModel, FlatBlocks.GetHashCode(), ModelConfig?.GetHashCode() ?? 0);
}

[Serializable, NetSerializable]
public struct OxydArmourLimbBucket
{
    public OxydDamageType CombinedMask;
    public OxydArmourRuntimeLayer[] Layers;

    public readonly bool IsEmpty => Layers is null || Layers.Length == 0 || CombinedMask == OxydDamageType.None;
}

/// <summary>
/// Limb-indexed runtime armour form (<see cref="ByLimb"/>[0..8]).
/// This is the ONLY runtime representation and the ONLY layer data networked between client and server.
/// </summary>
[Serializable, NetSerializable]
public sealed class OxydArmourRuntime
{
    public OxydLimb CoveredLimbs;
    public OxydDamageType AllDamageMask;
    public OxydArmourLimbBucket[] ByLimb = new OxydArmourLimbBucket[OxydLimbExtensions.LimbCount];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref readonly OxydArmourLimbBucket GetLimbBucket(OxydLimb singleLimb)
        => ref ByLimb[singleLimb.ToBitIndex()];

    public OxydArmourRuntime Clone()
    {
        var copy = new OxydArmourRuntime
        {
            CoveredLimbs = CoveredLimbs,
            AllDamageMask = AllDamageMask,
            ByLimb = new OxydArmourLimbBucket[OxydLimbExtensions.LimbCount],
        };

        for (var i = 0; i < OxydLimbExtensions.LimbCount; i++)
        {
            var src = ByLimb[i];
            if (src.Layers is null || src.Layers.Length == 0)
                continue;

            var layersCopy = new OxydArmourRuntimeLayer[src.Layers.Length];
            for (var l = 0; l < src.Layers.Length; l++)
                layersCopy[l] = src.Layers[l].Clone();

            copy.ByLimb[i] = new OxydArmourLimbBucket
            {
                CombinedMask = src.CombinedMask,
                Layers = layersCopy,
            };
        }

        return copy;
    }
}

public static class OxydArmourCompiler
{
    private readonly struct PreparedDefinition
    {
        public readonly OxydArmourDegradationModel Model;
        public readonly OxydLimb CoveredLimbs;
        public readonly OxydFlatBlocks Blocks;
        public readonly OxydArmourModelConfig? Config;

        public PreparedDefinition(
            OxydArmourDegradationModel model,
            OxydLimb coveredLimbs,
            OxydFlatBlocks blocks,
            OxydArmourModelConfig? config)
        {
            Model = model;
            CoveredLimbs = coveredLimbs;
            Blocks = blocks;
            Config = config;
        }
    }

    public static OxydArmourRuntime Compile(IReadOnlyList<OxydArmourLayerDefinition> definitions)
    {
        var runtime = new OxydArmourRuntime();
        if (definitions.Count == 0)
            return runtime;

        // Pre-convert dictionaries and sort ceramic thresholds once outside the 9-limb loop.
        var prepared = new List<PreparedDefinition>(definitions.Count);
        for (var d = 0; d < definitions.Count; d++)
        {
            var def = definitions[d];
            if ((def.CoveredLimbs & OxydLimb.All) == OxydLimb.None)
                continue;

            var blocks = OxydFlatBlocks.FromDictionary(def.FlatBlocks);
            if (blocks.IsEmpty)
                continue;

            var cfg = def.ModelConfig?.Clone();
            if (cfg?.CeramicThresholds is { Length: > 1 } thresholds)
                Array.Sort(thresholds, static (a, b) => a.MinDamage.CompareTo(b.MinDamage));

            prepared.Add(new PreparedDefinition(def.DegradationModel, def.CoveredLimbs, blocks, cfg));
        }

        if (prepared.Count == 0)
            return runtime;

        var scratch = new List<OxydArmourRuntimeLayer>(prepared.Count);

        for (var i = 0; i < OxydLimbExtensions.LimbCount; i++)
        {
            var limb = OxydLimbExtensions.AllSingleLimbs[i];
            scratch.Clear();

            for (var d = 0; d < prepared.Count; d++)
            {
                var def = prepared[d];
                if ((def.CoveredLimbs & limb) == OxydLimb.None)
                    continue;

                // Compound layers sharing exact (DegradationModel, ModelConfig).
                var merged = false;
                for (var s = 0; s < scratch.Count; s++)
                {
                    var existing = scratch[s];
                    if (existing.DegradationModel == def.Model && Equals(existing.ModelConfig, def.Config))
                    {
                        existing.FlatBlocks.MergeAdd(in def.Blocks);
                        merged = true;
                        break;
                    }
                }

                if (!merged)
                {
                    scratch.Add(new OxydArmourRuntimeLayer
                    {
                        DegradationModel = def.Model,
                        FlatBlocks = def.Blocks.Clone(),
                        ModelConfig = def.Config?.Clone(),
                    });
                }
            }

            if (scratch.Count > 0)
            {
                runtime.ByLimb[i] = new OxydArmourLimbBucket
                {
                    Layers = scratch.ToArray(),
                };
            }
        }

        RefreshMasks(runtime);
        return runtime;
    }

    public static List<OxydArmourLayerDefinition> Decompile(OxydArmourRuntime runtime)
    {
        var output = new List<OxydArmourLayerDefinition>();
        var outputBlocks = new List<OxydFlatBlocks>();

        for (var i = 0; i < OxydLimbExtensions.LimbCount; i++)
        {
            var limb = OxydLimbExtensions.AllSingleLimbs[i];
            var bucket = runtime.ByLimb[i];
            if (bucket.Layers is null || bucket.Layers.Length == 0)
                continue;

            // Preserve exact per-limb layer order during round-trip compilation by only merging into
            // entries strictly after the previous matched index for this limb.
            var lastMatchedIndex = -1;

            for (var l = 0; l < bucket.Layers.Length; l++)
            {
                var layer = bucket.Layers[l];
                if (layer.FlatBlocks.IsEmpty)
                    continue;

                var matchedIdx = -1;
                for (var o = lastMatchedIndex + 1; o < output.Count; o++)
                {
                    var existing = output[o];
                    if ((existing.CoveredLimbs & limb) == OxydLimb.None &&
                        existing.DegradationModel == layer.DegradationModel &&
                        Equals(existing.ModelConfig, layer.ModelConfig) &&
                        outputBlocks[o].Equals(layer.FlatBlocks))
                    {
                        matchedIdx = o;
                        break;
                    }
                }

                if (matchedIdx >= 0)
                {
                    output[matchedIdx].CoveredLimbs |= limb;
                    lastMatchedIndex = matchedIdx;
                }
                else
                {
                    output.Add(new OxydArmourLayerDefinition
                    {
                        DegradationModel = layer.DegradationModel,
                        CoveredLimbs = limb,
                        FlatBlocks = layer.FlatBlocks.ToDictionary(),
                        ModelConfig = layer.ModelConfig?.Clone(),
                    });
                    outputBlocks.Add(layer.FlatBlocks);
                    lastMatchedIndex = output.Count - 1;
                }
            }
        }

        return output;
    }

    public static void RefreshMasks(OxydArmourRuntime runtime)
    {
        var covered = OxydLimb.None;
        var allMask = OxydDamageType.None;

        for (var i = 0; i < OxydLimbExtensions.LimbCount; i++)
        {
            var bucket = runtime.ByLimb[i];
            var limbMask = OxydDamageType.None;
            if (bucket.Layers is not null)
            {
                for (var l = 0; l < bucket.Layers.Length; l++)
                    limbMask |= bucket.Layers[l].FlatBlocks.Mask;
            }

            bucket.CombinedMask = limbMask;
            runtime.ByLimb[i] = bucket;

            if (limbMask != OxydDamageType.None)
            {
                covered |= OxydLimbExtensions.AllSingleLimbs[i];
                allMask |= limbMask;
            }
        }

        runtime.CoveredLimbs = covered;
        runtime.AllDamageMask = allMask;
    }
}
