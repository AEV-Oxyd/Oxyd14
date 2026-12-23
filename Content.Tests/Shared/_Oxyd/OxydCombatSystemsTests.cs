using System.Collections.Generic;
using Content.Shared._Oxyd.Armour;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;
using NUnit.Framework;
using Robust.Shared.Audio;

namespace Content.Tests.Shared._Oxyd;

[TestFixture]
public sealed class OxydCombatSystemsTests
{
    [Test]
    public void OxydLimb_FlagHelpers_WorkAsExpected()
    {
        Assert.That(OxydLimb.Chest.IsSingleLimb(), Is.True);
        Assert.That((OxydLimb.Head | OxydLimb.Eyes).IsSingleLimb(), Is.False);
        Assert.That((OxydLimb.Head | OxydLimb.Eyes).CountLimbs(), Is.EqualTo(2));
        Assert.That(OxydLimb.None.Sanitize(), Is.EqualTo(OxydLimb.Chest));
        Assert.That(OxydLimb.RightLeg.ToBitIndex(), Is.EqualTo(8));

        var seen = new List<OxydLimb>();
        foreach (var limb in (OxydLimb.Head | OxydLimb.LeftArm | OxydLimb.RightLeg).EnumerateLimbs())
            seen.Add(limb);

        Assert.That(seen, Is.EqualTo(new[] { OxydLimb.Head, OxydLimb.LeftArm, OxydLimb.RightLeg }));
    }

    [Test]
    public void OxydDamageHelpers_CombineDoesNotSum_AndInPlaceMutatesSafely()
    {
        var a = new[]
        {
            new OxydDamage(OxydDamageType.Blunt, new[] { new OxydDamageEntry(10f, 2f) }),
            new OxydDamage(OxydDamageType.Heat, new[] { new OxydDamageEntry(5f, 0f) }),
        };
        var b = new[]
        {
            new OxydDamage(OxydDamageType.Blunt, new[] { new OxydDamageEntry(20f, 4f) }),
        };

        var combined = OxydDamageHelpers.CombineByType(a, b);
        Assert.That(combined.Length, Is.EqualTo(2));
        Assert.That(combined[0].Type, Is.EqualTo(OxydDamageType.Blunt));
        Assert.That(combined[0].Entries.Length, Is.EqualTo(2));
        Assert.That(OxydDamageHelpers.SumOfMask(combined, OxydDamageType.Blunt), Is.EqualTo(30f).Within(1e-4f));
        Assert.That(OxydDamageHelpers.SumOfGroup(combined, OxydDamageGroup.Physical), Is.EqualTo(35f).Within(1e-4f));

        // Mutating copy must NOT touch source arrays
        OxydDamageHelpers.MultiplyAllInPlace(combined, 2f);
        Assert.That(a[0].Entries[0].Amount, Is.EqualTo(10f).Within(1e-4f));
        Assert.That(OxydDamageHelpers.SumAll(combined), Is.EqualTo(70f).Within(1e-4f));

        OxydDamageHelpers.DivideAllInPlace(combined, 2f);
        Assert.That(OxydDamageHelpers.SumAll(combined), Is.EqualTo(35f).Within(1e-4f));

        OxydDamageHelpers.SubtractFromMaskInPlace(combined, OxydDamageType.Heat, 10f);
        OxydDamageHelpers.PruneZeroInPlace(ref combined);
        Assert.That(combined.Length, Is.EqualTo(1));
        Assert.That(combined[0].Type, Is.EqualTo(OxydDamageType.Blunt));
    }

    [Test]
    public void OxydFlatBlocks_MinimalPackingAndRankIndexing()
    {
        var blocks = OxydFlatBlocks.FromSpan(new[]
        {
            (OxydDamageType.Heat, 12f),
            (OxydDamageType.Blunt, 8f),
            (OxydDamageType.Slash, 0f), // omitted
            (OxydDamageType.Piercing, 15f),
        });

        Assert.That(blocks.Count, Is.EqualTo(3));
        Assert.That(blocks.Blocks(OxydDamageType.Slash), Is.False);
        Assert.That(blocks.GetRankIndex(OxydDamageType.Blunt), Is.EqualTo(0));
        Assert.That(blocks.GetRankIndex(OxydDamageType.Piercing), Is.EqualTo(1));
        Assert.That(blocks.GetRankIndex(OxydDamageType.Heat), Is.EqualTo(2));
        Assert.That(blocks.GetBlockOrZero(OxydDamageType.Piercing), Is.EqualTo(15f).Within(1e-4f));
        Assert.That(blocks.GetBlockOrZero(OxydDamageType.Cold), Is.EqualTo(0f));

        var extra = OxydFlatBlocks.FromSpan(new[]
        {
            (OxydDamageType.Blunt, 2f),
            (OxydDamageType.Cold, 7f),
        });
        blocks.MergeAdd(in extra);
        Assert.That(blocks.Count, Is.EqualTo(4));
        Assert.That(blocks.GetBlockOrZero(OxydDamageType.Blunt), Is.EqualTo(10f).Within(1e-4f));
        Assert.That(blocks.GetBlockOrZero(OxydDamageType.Cold), Is.EqualTo(7f).Within(1e-4f));

        blocks.ScaleAll(0.5f);
        Assert.That(blocks.GetBlockOrZero(OxydDamageType.Blunt), Is.EqualTo(5f).Within(1e-4f));
    }

    [Test]
    public void OxydArmourRuntime_CompilesAndDecompilesByLimbIndex()
    {
        var layers = new List<OxydArmourLayerDefinition>
        {
            new()
            {
                CoveredLimbs = OxydLimb.Chest | OxydLimb.Groin,
                DegradationModel = OxydArmourDegradationModel.Kevlar,
                FlatBlocks = new Dictionary<OxydDamageType, float>
                {
                    [OxydDamageType.Blunt] = 10f,
                    [OxydDamageType.Piercing] = 14f,
                },
            },
            new()
            {
                CoveredLimbs = OxydLimb.Chest,
                DegradationModel = OxydArmourDegradationModel.Metallic,
                FlatBlocks = new Dictionary<OxydDamageType, float>
                {
                    [OxydDamageType.Piercing] = 20f,
                },
            },
        };

        var serverIndex = new OxydArmourServerIndex();
        var runtime = OxydArmourCompiler.Compile(layers, serverIndex);
        Assert.That(runtime.TryGetReductions(OxydLimb.Chest, OxydDamageType.Piercing, out var chestPierce), Is.True);
        Assert.That(chestPierce!.Count, Is.EqualTo(2));
        Assert.That(runtime.TryGetReductions(OxydLimb.Groin, OxydDamageType.Piercing, out var groinPierce), Is.True);
        Assert.That(groinPierce!.Count, Is.EqualTo(1));
        Assert.That(runtime.TryGetLimbMap(OxydLimb.Head, out _), Is.False);

        // Server bidirectional index: layer -> mapped reductions and reduction -> layer.
        var kevlarLayer = chestPierce[0].Layer;
        Assert.That(serverIndex.TryGetMappedReductions(kevlarLayer, out var mapped), Is.True);
        Assert.That(mapped!.Count, Is.EqualTo(4)); // Chest(Blunt,Piercing) + Groin(Blunt,Piercing)
        Assert.That(serverIndex.TryGetLayer(chestPierce[0], out var reverseLayer), Is.True);
        Assert.That(ReferenceEquals(reverseLayer, kevlarLayer), Is.True);

        // Wire round-trip preserves shared layer references.
        var netRoundTrip = OxydArmourNetRuntime.FromRuntime(runtime).ToRuntime();
        Assert.That(netRoundTrip.TryGetReductions(OxydLimb.Chest, OxydDamageType.Blunt, out var netChestBlunt), Is.True);
        Assert.That(netRoundTrip.TryGetReductions(OxydLimb.Groin, OxydDamageType.Blunt, out var netGroinBlunt), Is.True);
        Assert.That(ReferenceEquals(netChestBlunt![0].Layer, netGroinBlunt![0].Layer), Is.True);

        var decompiled = OxydArmourCompiler.Decompile(runtime);
        Assert.That(decompiled.Count, Is.EqualTo(2));
    }

    [Test]
    public void OxydArmour_StructuralSoundEquality_AndOrderPreservingDecompile()
    {
        var cfg1 = new OxydArmourModelConfig
        {
            BlockSound = new SoundCollectionSpecifier("MetalThud"),
            CeramicThresholds = new[]
            {
                new OxydCeramicThreshold { MinDamage = 10f, MaxDamage = 30f, Degradation = 50f, Sound = new SoundCollectionSpecifier("GlassSmack") },
            },
        };
        var cfg2 = new OxydArmourModelConfig
        {
            BlockSound = new SoundCollectionSpecifier("MetalThud"),
            CeramicThresholds = new[]
            {
                new OxydCeramicThreshold { MinDamage = 10f, MaxDamage = 30f, Degradation = 50f, Sound = new SoundCollectionSpecifier("GlassSmack") },
            },
        };
        Assert.That(cfg1.Equals(cfg2), Is.True);

        // Two limbs with inverted layer orders must round-trip without reversing either limb's stack
        var runtime = new OxydArmourRuntime();
        var ceramic = new OxydArmourRuntimeLayer
        {
            DegradationModel = OxydArmourDegradationModel.Ceramic,
            ModelConfig = cfg1.Clone(),
        };
        var kevlar = new OxydArmourRuntimeLayer
        {
            DegradationModel = OxydArmourDegradationModel.Kevlar,
        };

        OxydArmourCompiler.AddOrMergeReduction(runtime, null, OxydLimb.Head, OxydDamageType.Piercing, 15f, ceramic);
        OxydArmourCompiler.AddOrMergeReduction(runtime, null, OxydLimb.Head, OxydDamageType.Piercing, 8f, kevlar);
        OxydArmourCompiler.AddOrMergeReduction(runtime, null, OxydLimb.Chest, OxydDamageType.Piercing, 8f, kevlar);
        OxydArmourCompiler.AddOrMergeReduction(runtime, null, OxydLimb.Chest, OxydDamageType.Piercing, 15f, ceramic);
        OxydArmourCompiler.RefreshMasks(runtime);

        var decompiled = OxydArmourCompiler.Decompile(runtime);
        var recompiled = OxydArmourCompiler.Compile(decompiled);

        Assert.That(recompiled.TryGetReductions(OxydLimb.Head, OxydDamageType.Piercing, out var headPierce), Is.True);
        Assert.That(headPierce![0].Layer.DegradationModel, Is.EqualTo(OxydArmourDegradationModel.Ceramic));
        Assert.That(headPierce[1].Layer.DegradationModel, Is.EqualTo(OxydArmourDegradationModel.Kevlar));
        Assert.That(recompiled.TryGetReductions(OxydLimb.Chest, OxydDamageType.Piercing, out var chestPierce), Is.True);
        Assert.That(chestPierce![0].Layer.DegradationModel, Is.EqualTo(OxydArmourDegradationModel.Kevlar));
        Assert.That(chestPierce[1].Layer.DegradationModel, Is.EqualTo(OxydArmourDegradationModel.Ceramic));
    }

    [Test]
    public void OxydFlatBlocks_NonAliasingMerge_AndMultiBitGuards()
    {
        var empty = OxydFlatBlocks.Empty;
        var src = OxydFlatBlocks.FromSpan(new[] { (OxydDamageType.Blunt, 10f), (OxydDamageType.Heat, 5f) });
        empty.MergeAdd(in src);
        empty.Set(OxydDamageType.Blunt, 25f);
        Assert.That(src.GetBlockOrZero(OxydDamageType.Blunt), Is.EqualTo(10f).Within(1e-4f));
        Assert.That(empty.GetBlockOrZero(OxydDamageType.Blunt), Is.EqualTo(25f).Within(1e-4f));

        // Multi-bit masks must return false / 0 from single-type queries instead of OOB
        Assert.That(empty.TryGetBlock(OxydDamageType.BruteMask, out _), Is.False);
        Assert.That(empty.GetBlockOrZero(OxydDamageType.All), Is.EqualTo(0f));

        // Removing a bit compacts Values[]
        empty.Set(OxydDamageType.Blunt, 0f);
        Assert.That(empty.Count, Is.EqualTo(1));
        Assert.That(empty.GetBlockOrZero(OxydDamageType.Heat), Is.EqualTo(5f).Within(1e-4f));
    }
}
