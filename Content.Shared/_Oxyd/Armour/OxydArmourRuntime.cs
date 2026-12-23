using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Armour;

/// <summary>
/// Shared metadata for a compiled armour layer (degradation model and config).
/// Referenced directly by <see cref="OxydArmourReduction"/> entries across limbs and damage types.
/// </summary>
[Serializable, NetSerializable]
public sealed class OxydArmourRuntimeLayer : IEquatable<OxydArmourRuntimeLayer>
{
    public OxydArmourDegradationModel DegradationModel;
    public OxydArmourModelConfig? ModelConfig;

    public OxydArmourRuntimeLayer Clone() => new()
    {
        DegradationModel = DegradationModel,
        ModelConfig = ModelConfig?.Clone(),
    };

    public bool Equals(OxydArmourRuntimeLayer? other)
        => other is not null &&
           DegradationModel == other.DegradationModel &&
           Equals(ModelConfig, other.ModelConfig);

    public override bool Equals(object? obj) => obj is OxydArmourRuntimeLayer other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine((byte)DegradationModel, ModelConfig?.GetHashCode() ?? 0);
}

/// <summary>
/// Single flat-block armour reduction entry paired with a direct reference to its owning
/// <see cref="OxydArmourRuntimeLayer"/>.
/// </summary>
[Serializable, NetSerializable]
public sealed class OxydArmourReduction
{
    public float Reduction;
    public OxydArmourRuntimeLayer Layer = default!;

    public OxydArmourReduction()
    {
    }

    public OxydArmourReduction(float reduction, OxydArmourRuntimeLayer layer)
    {
        Reduction = reduction;
        Layer = layer;
    }
}

/// <summary>
/// Wire-compact reduction entry referencing a layer by index in <see cref="OxydArmourNetRuntime.Layers"/>
/// so shared <see cref="OxydArmourRuntimeLayer"/> configs are not duplicated across the network.
/// </summary>
[Serializable, NetSerializable]
public readonly record struct OxydArmourNetReduction(float Reduction, int LayerIndex);

/// <summary>
/// Sandbox-safe reference-equality comparer for <typeparamref name="T"/>.
/// Avoids <c>ReferenceEqualityComparer</c> / <c>RuntimeHelpers.GetHashCode</c>, which are not whitelisted
/// in <c>Robust.Shared.Sandboxing</c>.
/// </summary>
internal sealed class SandboxReferenceComparer<T> : IEqualityComparer<T> where T : class
{
    public static readonly SandboxReferenceComparer<T> Instance = new();

    public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

    public int GetHashCode(T obj) => obj.GetHashCode();
}

/// <summary>
/// Wire DTO for networking <see cref="OxydArmourRuntime"/> without duplicating shared layer objects
/// and without transmitting server-only reverse-index structures.
/// </summary>
[Serializable, NetSerializable]
public sealed class OxydArmourNetRuntime
{
    public OxydArmourRuntimeLayer[] Layers = Array.Empty<OxydArmourRuntimeLayer>();
    public Dictionary<OxydLimb, Dictionary<OxydDamageType, List<OxydArmourNetReduction>>> ByLimb = new();

    public static OxydArmourNetRuntime FromRuntime(OxydArmourRuntime runtime)
    {
        var layerList = new List<OxydArmourRuntimeLayer>();
        var layerIndices = new Dictionary<OxydArmourRuntimeLayer, int>(SandboxReferenceComparer<OxydArmourRuntimeLayer>.Instance);
        var byLimb = new Dictionary<OxydLimb, Dictionary<OxydDamageType, List<OxydArmourNetReduction>>>(runtime.ByLimb.Count);

        foreach (var (limb, byType) in runtime.ByLimb)
        {
            if (byType.Count == 0)
                continue;

            var netByType = new Dictionary<OxydDamageType, List<OxydArmourNetReduction>>(byType.Count);
            foreach (var (dmgType, reductions) in byType)
            {
                if (reductions.Count == 0)
                    continue;

                var netList = new List<OxydArmourNetReduction>(reductions.Count);
                for (var i = 0; i < reductions.Count; i++)
                {
                    var entry = reductions[i];
                    if (entry.Reduction <= 0f)
                        continue;

                    if (!layerIndices.TryGetValue(entry.Layer, out var layerIdx))
                    {
                        layerIdx = layerList.Count;
                        layerIndices[entry.Layer] = layerIdx;
                        layerList.Add(entry.Layer.Clone());
                    }

                    netList.Add(new OxydArmourNetReduction(entry.Reduction, layerIdx));
                }

                if (netList.Count > 0)
                    netByType[dmgType] = netList;
            }

            if (netByType.Count > 0)
                byLimb[limb] = netByType;
        }

        return new OxydArmourNetRuntime
        {
            Layers = layerList.ToArray(),
            ByLimb = byLimb,
        };
    }

    public OxydArmourRuntime ToRuntime()
    {
        var runtime = new OxydArmourRuntime();
        if (Layers.Length == 0 || ByLimb.Count == 0)
            return runtime;

        var clonedLayers = new OxydArmourRuntimeLayer[Layers.Length];
        for (var i = 0; i < Layers.Length; i++)
            clonedLayers[i] = Layers[i].Clone();

        foreach (var (limb, netByType) in ByLimb)
        {
            if (netByType.Count == 0)
                continue;

            var byType = new Dictionary<OxydDamageType, List<OxydArmourReduction>>(netByType.Count);
            foreach (var (dmgType, netList) in netByType)
            {
                if (netList.Count == 0)
                    continue;

                var list = new List<OxydArmourReduction>(netList.Count);
                for (var i = 0; i < netList.Count; i++)
                {
                    var item = netList[i];
                    if (item.Reduction <= 0f || (uint)item.LayerIndex >= (uint)clonedLayers.Length)
                        continue;

                    list.Add(new OxydArmourReduction(item.Reduction, clonedLayers[item.LayerIndex]));
                }

                if (list.Count > 0)
                    byType[dmgType] = list;
            }

            if (byType.Count > 0)
                runtime.ByLimb[limb] = byType;
        }

        OxydArmourCompiler.RefreshMasks(runtime);
        return runtime;
    }
}

/// <summary>
/// Server-side mapping record linking a <see cref="OxydArmourRuntimeLayer"/> directly to its
/// <see cref="OxydArmourReduction"/> entry inside <see cref="OxydArmourRuntime.ByLimb"/>.
/// </summary>
public readonly record struct OxydArmourMappedReduction(
    OxydLimb Limb,
    OxydDamageType DamageType,
    OxydArmourReduction Entry);

/// <summary>
/// Non-networked server-side bidirectional index:
/// <list type="bullet">
/// <item><see cref="LayerToReductions"/>: <c>layer -> mapped reductions</c> for O(entries in layer) updates/removals.</item>
/// <item><see cref="ReductionToLayer"/>: <c>mapped reduction -> layer</c> for O(1) reverse lookup.</item>
/// </list>
/// </summary>
public sealed class OxydArmourServerIndex
{
    public readonly Dictionary<OxydArmourRuntimeLayer, List<OxydArmourMappedReduction>> LayerToReductions =
        new(SandboxReferenceComparer<OxydArmourRuntimeLayer>.Instance);

    public readonly Dictionary<OxydArmourReduction, OxydArmourRuntimeLayer> ReductionToLayer =
        new(SandboxReferenceComparer<OxydArmourReduction>.Instance);

    public void Clear()
    {
        LayerToReductions.Clear();
        ReductionToLayer.Clear();
    }

    public void Register(OxydLimb limb, OxydDamageType damageType, OxydArmourReduction entry)
    {
        if (!LayerToReductions.TryGetValue(entry.Layer, out var list))
        {
            list = new List<OxydArmourMappedReduction>();
            LayerToReductions[entry.Layer] = list;
        }

        list.Add(new OxydArmourMappedReduction(limb, damageType, entry));
        ReductionToLayer[entry] = entry.Layer;
    }

    public void Unregister(OxydArmourReduction entry)
    {
        if (!ReductionToLayer.Remove(entry, out var layer))
            return;

        if (!LayerToReductions.TryGetValue(layer, out var list))
            return;

        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i].Entry, entry))
            {
                list.RemoveAt(i);
                break;
            }
        }

        if (list.Count == 0)
            LayerToReductions.Remove(layer);
    }

    public bool TryGetMappedReductions(
        OxydArmourRuntimeLayer layer,
        [NotNullWhen(true)] out List<OxydArmourMappedReduction>? mapped)
        => LayerToReductions.TryGetValue(layer, out mapped);

    public bool TryGetLayer(
        OxydArmourReduction reduction,
        [NotNullWhen(true)] out OxydArmourRuntimeLayer? layer)
        => ReductionToLayer.TryGetValue(reduction, out layer);

    public void RebuildFrom(OxydArmourRuntime runtime)
    {
        Clear();
        foreach (var (limb, byType) in runtime.ByLimb)
        {
            foreach (var (dmgType, reductions) in byType)
            {
                for (var i = 0; i < reductions.Count; i++)
                    Register(limb, dmgType, reductions[i]);
            }
        }
    }
}

/// <summary>
/// Runtime armour form:
/// <c>Dictionary&lt;OxydLimb, Dictionary&lt;OxydDamageType, List&lt;OxydArmourReduction&gt;&gt;&gt;</c>.
/// Each reduction stores its flat block amount and a reference to its owning <see cref="OxydArmourRuntimeLayer"/>.
/// </summary>
public sealed class OxydArmourRuntime
{
    public OxydLimb CoveredLimbs;
    public OxydDamageType AllDamageMask;
    public Dictionary<OxydLimb, Dictionary<OxydDamageType, List<OxydArmourReduction>>> ByLimb = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetLimbMap(
        OxydLimb singleLimb,
        [NotNullWhen(true)] out Dictionary<OxydDamageType, List<OxydArmourReduction>>? byDamageType)
        => ByLimb.TryGetValue(singleLimb, out byDamageType);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetReductions(
        OxydLimb singleLimb,
        OxydDamageType singleType,
        [NotNullWhen(true)] out List<OxydArmourReduction>? reductions)
    {
        if (ByLimb.TryGetValue(singleLimb, out var byType))
            return byType.TryGetValue(singleType, out reductions);

        reductions = null;
        return false;
    }

    public OxydArmourRuntime Clone()
    {
        var copy = new OxydArmourRuntime
        {
            CoveredLimbs = CoveredLimbs,
            AllDamageMask = AllDamageMask,
            ByLimb = new Dictionary<OxydLimb, Dictionary<OxydDamageType, List<OxydArmourReduction>>>(ByLimb.Count),
        };

        var layerMap = new Dictionary<OxydArmourRuntimeLayer, OxydArmourRuntimeLayer>(SandboxReferenceComparer<OxydArmourRuntimeLayer>.Instance);

        foreach (var (limb, byType) in ByLimb)
        {
            var byTypeCopy = new Dictionary<OxydDamageType, List<OxydArmourReduction>>(byType.Count);
            foreach (var (dmgType, reductions) in byType)
            {
                var listCopy = new List<OxydArmourReduction>(reductions.Count);
                for (var i = 0; i < reductions.Count; i++)
                {
                    var src = reductions[i];
                    if (!layerMap.TryGetValue(src.Layer, out var clonedLayer))
                    {
                        clonedLayer = src.Layer.Clone();
                        layerMap[src.Layer] = clonedLayer;
                    }

                    listCopy.Add(new OxydArmourReduction(src.Reduction, clonedLayer));
                }

                byTypeCopy[dmgType] = listCopy;
            }

            copy.ByLimb[limb] = byTypeCopy;
        }

        return copy;
    }
}

public static class OxydArmourCompiler
{
    public static OxydArmourRuntime Compile(
        IReadOnlyList<OxydArmourLayerDefinition> definitions,
        OxydArmourServerIndex? serverIndex = null)
    {
        var runtime = new OxydArmourRuntime();
        serverIndex?.Clear();

        if (definitions.Count == 0)
            return runtime;

        var uniqueLayers = new List<OxydArmourRuntimeLayer>(definitions.Count);

        for (var d = 0; d < definitions.Count; d++)
        {
            var def = definitions[d];
            var covered = def.CoveredLimbs & OxydLimb.All;
            if (covered == OxydLimb.None || def.FlatBlocks.Count == 0)
                continue;

            var cfg = def.ModelConfig?.Clone();
            if (cfg?.CeramicThresholds is { Length: > 1 } thresholds)
                Array.Sort(thresholds, static (a, b) => a.MinDamage.CompareTo(b.MinDamage));

            // Reuse existing layer ref when (DegradationModel, ModelConfig) match.
            OxydArmourRuntimeLayer? layer = null;
            for (var i = 0; i < uniqueLayers.Count; i++)
            {
                if (uniqueLayers[i].DegradationModel == def.DegradationModel &&
                    Equals(uniqueLayers[i].ModelConfig, cfg))
                {
                    layer = uniqueLayers[i];
                    break;
                }
            }

            if (layer is null)
            {
                layer = new OxydArmourRuntimeLayer
                {
                    DegradationModel = def.DegradationModel,
                    ModelConfig = cfg,
                };
                uniqueLayers.Add(layer);
            }

            foreach (var limb in covered.EnumerateLimbs())
            {
                foreach (var (dmgType, blockVal) in def.FlatBlocks)
                {
                    if (blockVal <= 0f || !dmgType.IsSingleType())
                        continue;

                    AddOrMergeReduction(runtime, serverIndex, limb, dmgType, blockVal, layer);
                }
            }
        }

        RefreshMasks(runtime);
        return runtime;
    }

    public static void AddOrMergeReduction(
        OxydArmourRuntime runtime,
        OxydArmourServerIndex? serverIndex,
        OxydLimb singleLimb,
        OxydDamageType singleType,
        float reduction,
        OxydArmourRuntimeLayer layer)
    {
        if (reduction <= 0f || !singleLimb.IsSingleLimb() || !singleType.IsSingleType())
            return;

        if (!runtime.ByLimb.TryGetValue(singleLimb, out var byType))
        {
            byType = new Dictionary<OxydDamageType, List<OxydArmourReduction>>();
            runtime.ByLimb[singleLimb] = byType;
        }

        if (!byType.TryGetValue(singleType, out var list))
        {
            list = new List<OxydArmourReduction>();
            byType[singleType] = list;
        }

        // Compound with an existing entry sharing the same layer (by reference or matching model/config).
        for (var i = 0; i < list.Count; i++)
        {
            var existing = list[i];
            if (ReferenceEquals(existing.Layer, layer) || existing.Layer.Equals(layer))
            {
                existing.Reduction += reduction;
                return;
            }
        }

        var entry = new OxydArmourReduction(reduction, layer);
        list.Add(entry);
        serverIndex?.Register(singleLimb, singleType, entry);
    }

    public static List<OxydArmourLayerDefinition> Decompile(OxydArmourRuntime runtime)
    {
        var output = new List<OxydArmourLayerDefinition>();
        var outputBlocks = new List<OxydFlatBlocks>();

        for (var i = 0; i < OxydLimbExtensions.LimbCount; i++)
        {
            var limb = OxydLimbExtensions.AllSingleLimbs[i];
            if (!runtime.ByLimb.TryGetValue(limb, out var byType) || byType.Count == 0)
                continue;

            // Gather ordered distinct layers on this limb along with their per-damage-type flat blocks.
            var limbLayers = new List<OxydArmourRuntimeLayer>();
            var limbLayerBlocks = new List<Dictionary<OxydDamageType, float>>();
            var layerLookup = new Dictionary<OxydArmourRuntimeLayer, int>(SandboxReferenceComparer<OxydArmourRuntimeLayer>.Instance);

            foreach (var (dmgType, reductions) in byType)
            {
                if (!dmgType.IsSingleType())
                    continue;

                for (var r = 0; r < reductions.Count; r++)
                {
                    var entry = reductions[r];
                    if (entry.Reduction <= 0f)
                        continue;

                    if (!layerLookup.TryGetValue(entry.Layer, out var idx))
                    {
                        idx = limbLayers.Count;
                        layerLookup[entry.Layer] = idx;
                        limbLayers.Add(entry.Layer);
                        limbLayerBlocks.Add(new Dictionary<OxydDamageType, float>());
                    }

                    var dict = limbLayerBlocks[idx];
                    dict[dmgType] = dict.TryGetValue(dmgType, out var prev) ? prev + entry.Reduction : entry.Reduction;
                }
            }

            // Preserve exact per-limb layer order during round-trip compilation by only merging into
            // entries strictly after the previous matched index for this limb.
            var lastMatchedIndex = -1;

            for (var l = 0; l < limbLayers.Count; l++)
            {
                var layer = limbLayers[l];
                var blocks = OxydFlatBlocks.FromDictionary(limbLayerBlocks[l]);
                if (blocks.IsEmpty)
                    continue;

                var matchedIdx = -1;
                for (var o = lastMatchedIndex + 1; o < output.Count; o++)
                {
                    var existing = output[o];
                    if ((existing.CoveredLimbs & limb) == OxydLimb.None &&
                        existing.DegradationModel == layer.DegradationModel &&
                        Equals(existing.ModelConfig, layer.ModelConfig) &&
                        outputBlocks[o].Equals(blocks))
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
                        FlatBlocks = blocks.ToDictionary(),
                        ModelConfig = layer.ModelConfig?.Clone(),
                    });
                    outputBlocks.Add(blocks);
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
        List<OxydLimb>? emptyLimbs = null;

        foreach (var (limb, byType) in runtime.ByLimb)
        {
            List<OxydDamageType>? emptyTypes = null;
            var limbMask = OxydDamageType.None;

            foreach (var (dmgType, reductions) in byType)
            {
                for (var r = reductions.Count - 1; r >= 0; r--)
                {
                    if (reductions[r].Reduction <= 0f)
                        reductions.RemoveAt(r);
                }

                if (reductions.Count == 0)
                {
                    emptyTypes ??= new List<OxydDamageType>();
                    emptyTypes.Add(dmgType);
                }
                else
                {
                    limbMask |= dmgType;
                }
            }

            if (emptyTypes is not null)
            {
                for (var i = 0; i < emptyTypes.Count; i++)
                    byType.Remove(emptyTypes[i]);
            }

            if (byType.Count == 0 || limbMask == OxydDamageType.None)
            {
                emptyLimbs ??= new List<OxydLimb>();
                emptyLimbs.Add(limb);
            }
            else
            {
                covered |= limb;
                allMask |= limbMask;
            }
        }

        if (emptyLimbs is not null)
        {
            for (var i = 0; i < emptyLimbs.Count; i++)
                runtime.ByLimb.Remove(emptyLimbs[i]);
        }

        runtime.CoveredLimbs = covered;
        runtime.AllDamageMask = allMask;
    }
}
