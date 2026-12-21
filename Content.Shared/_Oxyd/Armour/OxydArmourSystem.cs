using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;
using Content.Shared.Inventory;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.GameStates;
using Robust.Shared.Map.Events;

namespace Content.Shared._Oxyd.Armour;

/// <summary>
/// Limb-targeted flat-block armour system with piece-level HP and Kevlar/Metallic/Ceramic degradation models.
/// Registers into <see cref="OxydDamageStage.Armour"/> (between Shield and Body).
/// </summary>
public sealed partial class OxydArmourSystem : EntitySystem
{
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private SharedAudioSystem _audio = default!;

    private EntityQuery<OxydArmourComponent> _armourQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;

    private const SlotFlags ArmourInventorySlots = SlotFlags.WITHOUT_POCKET & ~(SlotFlags.SUITSTORAGE | SlotFlags.IDCARD);

    private static readonly SoundSpecifier DefaultKevlarSound = new SoundCollectionSpecifier("WeakHit");
    private static readonly SoundSpecifier DefaultMetallicSound = new SoundCollectionSpecifier("MetalThud");

    private OxydDamageHandlerDelegate _pieceHandler = default!;

    public override void Initialize()
    {
        base.Initialize();
        _armourQuery = GetEntityQuery<OxydArmourComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
        _pieceHandler = HandlePieceDamage;
    }

    private static float GetCurrentHealth(OxydArmourComponent comp)
        => comp.Health < 0f ? comp.MaxHealth : comp.Health;

    [SubscribeLocalEvent]
    private void OnArmourInit(Entity<OxydArmourComponent> ent, ref ComponentInit args)
    {
        if (ent.Comp.Runtime.CoveredLimbs == OxydLimb.None && ent.Comp.Layers.Count > 0)
            ent.Comp.Runtime = OxydArmourCompiler.Compile(ent.Comp.Layers);
    }

    [SubscribeLocalEvent]
    private void OnArmourMapInit(Entity<OxydArmourComponent> ent, ref MapInitEvent args)
    {
        if (ent.Comp.Health < 0f)
            ent.Comp.Health = ent.Comp.MaxHealth;

        if (ent.Comp.Layers.Count > 0)
        {
            if (ent.Comp.Runtime.CoveredLimbs == OxydLimb.None)
                ent.Comp.Runtime = OxydArmourCompiler.Compile(ent.Comp.Layers);
            ent.Comp.Layers.Clear();
        }
    }

    [SubscribeLocalEvent]
    private void OnGetState(Entity<OxydArmourComponent> ent, ref ComponentGetState args)
    {
        args.State = new OxydArmourComponentState(GetCurrentHealth(ent.Comp), ent.Comp.MaxHealth, ent.Comp.Runtime.Clone());
    }

    [SubscribeLocalEvent]
    private void OnHandleState(Entity<OxydArmourComponent> ent, ref ComponentHandleState args)
    {
        if (args.Current is not OxydArmourComponentState state)
            return;

        ent.Comp.Health = state.Health;
        ent.Comp.MaxHealth = state.MaxHealth;
        ent.Comp.Runtime = state.Runtime.Clone();
    }

    [SubscribeLocalEvent]
    private void OnBeforeSerialization(BeforeSerializationEvent ev)
    {
        foreach (var uid in ev.Entities)
        {
            if (!_armourQuery.TryComp(uid, out var comp))
                continue;

            if (comp.Layers.Count == 0 ||
                (_metaQuery.TryComp(uid, out var meta) && meta.EntityLifeStage >= EntityLifeStage.MapInitialized))
            {
                comp.Layers = OxydArmourCompiler.Decompile(comp.Runtime);
            }
        }
    }

    [SubscribeLocalEvent]
    private void OnAfterSerialization(AfterSerializationEvent ev)
    {
        foreach (var uid in ev.Entities)
        {
            if (!_armourQuery.TryComp(uid, out var comp))
                continue;

            if (_metaQuery.TryComp(uid, out var meta) && meta.EntityLifeStage >= EntityLifeStage.MapInitialized)
                comp.Layers.Clear();
        }
    }

    /// <summary>Registers innate armour mounted directly on the target entity.</summary>
    [SubscribeLocalEvent]
    private void OnCollectInnateArmour(Entity<OxydArmourComponent> ent, ref OxydCollectDamageHandlersEvent args)
    {
        if (args.Context.IgnoreArmor || !args.Context.Limb.IsSingleLimb())
            return;

        if (GetCurrentHealth(ent.Comp) <= 0f || (ent.Comp.Runtime.CoveredLimbs & args.Context.Limb) == OxydLimb.None)
            return;

        var prio = ent.Comp.LayerPriority != 0 ? ent.Comp.LayerPriority : 0;
        args.Add(OxydDamageStage.Armour, prio, ent.Owner, _pieceHandler);
    }

    /// <summary>Registers equipped inventory armour pieces (outer -> inner priority).</summary>
    [SubscribeLocalEvent]
    private void OnCollectInventoryArmour(Entity<InventoryComponent> ent, ref OxydCollectDamageHandlersEvent args)
    {
        if (args.Context.IgnoreArmor || !args.Context.Limb.IsSingleLimb())
            return;

        var targetLimb = args.Context.Limb;
        var enumerator = _inventory.GetSlotEnumerator((ent.Owner, ent.Comp), ArmourInventorySlots);
        while (enumerator.NextItem(out var item, out var slotDef))
        {
            if (!_armourQuery.TryComp(item, out var comp))
                continue;
            if (GetCurrentHealth(comp) <= 0f || (comp.Runtime.CoveredLimbs & targetLimb) == OxydLimb.None)
                continue;

            var priority = comp.LayerPriority != 0 ? comp.LayerPriority : InferSlotPriority(slotDef.SlotFlags);
            args.Add(OxydDamageStage.Armour, priority, item, _pieceHandler);
        }
    }

    private static int InferSlotPriority(SlotFlags flags)
    {
        if ((flags & (SlotFlags.OUTERCLOTHING | SlotFlags.HEAD | SlotFlags.MASK | SlotFlags.EYES | SlotFlags.GLOVES | SlotFlags.LEGS | SlotFlags.FEET)) != 0)
            return 20;
        if ((flags & (SlotFlags.NECK | SlotFlags.BELT | SlotFlags.BACK | SlotFlags.EARS)) != 0)
            return 15;
        return 10;
    }

    private void HandlePieceDamage(EntityUid pieceUid, in OxydDamageHandlerContext context, ref OxydDamage[] damages)
    {
        if (!_armourQuery.TryComp(pieceUid, out var comp))
            return;

        ProcessPieceInPlace((pieceUid, comp), context.Limb, ref damages, context.SimulateOnly, out _, out _, context.Target);
    }

    private void CollectSortedPieces(
        EntityUid target,
        OxydLimb singleLimb,
        List<(Entity<OxydArmourComponent> Piece, int Priority)> pieces)
    {
        if (_armourQuery.TryComp(target, out var innate) &&
            GetCurrentHealth(innate) > 0f &&
            (innate.Runtime.CoveredLimbs & singleLimb) != OxydLimb.None)
        {
            var prio = innate.LayerPriority != 0 ? innate.LayerPriority : 0;
            pieces.Add(((target, innate), prio));
        }

        var enumerator = _inventory.GetSlotEnumerator(target, ArmourInventorySlots);
        while (enumerator.NextItem(out var item, out var slotDef))
        {
            if (!_armourQuery.TryComp(item, out var comp) || GetCurrentHealth(comp) <= 0f)
                continue;
            if ((comp.Runtime.CoveredLimbs & singleLimb) == OxydLimb.None)
                continue;

            var priority = comp.LayerPriority != 0 ? comp.LayerPriority : InferSlotPriority(slotDef.SlotFlags);
            pieces.Add(((item, comp), priority));
        }

        pieces.Sort(static (a, b) => b.Priority.CompareTo(a.Priority));
    }

    public void SimulateDamageInPlace(EntityUid target, OxydLimb singleLimb, ref OxydDamage[] ownedCopy)
    {
        if (!singleLimb.IsSingleLimb() || ownedCopy.Length == 0)
            return;

        var pieces = new List<(Entity<OxydArmourComponent> Piece, int Priority)>(4);
        CollectSortedPieces(target, singleLimb, pieces);

        for (var i = 0; i < pieces.Count; i++)
            ProcessPieceInPlace(pieces[i].Piece, singleLimb, ref ownedCopy, simulateOnly: true, out _, out _, target);
    }

    public void ApplyDamageInPlace(
        EntityUid target,
        OxydLimb singleLimb,
        ref OxydDamage[] ownedCopy,
        out float totalBlocked,
        out float totalDegraded)
    {
        totalBlocked = 0f;
        totalDegraded = 0f;
        if (!singleLimb.IsSingleLimb() || ownedCopy.Length == 0)
            return;

        var pieces = new List<(Entity<OxydArmourComponent> Piece, int Priority)>(4);
        CollectSortedPieces(target, singleLimb, pieces);

        for (var i = 0; i < pieces.Count; i++)
        {
            ProcessPieceInPlace(pieces[i].Piece, singleLimb, ref ownedCopy, simulateOnly: false, out var blocked, out var degraded, target);
            totalBlocked += blocked;
            totalDegraded += degraded;
        }
    }

    public OxydArmourCalculationResult SimulateDamage(EntityUid target, OxydLimb singleLimb, ReadOnlySpan<OxydDamage> damages)
        => SimulateDamageAfterAllArmour(target, singleLimb, damages);

    public OxydArmourCalculationResult SimulateDamageAfterAllArmour(
        EntityUid target,
        OxydLimb singleLimb,
        ReadOnlySpan<OxydDamage> damages)
    {
        var copy = OxydDamageHelpers.CombineByType(damages);
        var before = OxydDamageHelpers.SumAll(copy);
        SimulateDamageInPlace(target, singleLimb, ref copy);
        var after = OxydDamageHelpers.SumAll(copy);
        return new OxydArmourCalculationResult(copy, before - after, 0f);
    }

    public OxydArmourCalculationResult ApplyDamageAfterAllArmour(
        EntityUid target,
        OxydLimb singleLimb,
        ReadOnlySpan<OxydDamage> damages)
    {
        var copy = OxydDamageHelpers.CombineByType(damages);
        ApplyDamageInPlace(target, singleLimb, ref copy, out var totalBlocked, out var totalDegraded);
        return new OxydArmourCalculationResult(copy, totalBlocked, totalDegraded);
    }

    public void ProcessPieceInPlace(
        Entity<OxydArmourComponent> piece,
        OxydLimb targetLimb,
        ref OxydDamage[] damages,
        bool simulateOnly,
        out float totalBlocked,
        out float totalDegraded,
        EntityUid? audioTarget = null)
    {
        totalBlocked = 0f;
        totalDegraded = 0f;

        if (!targetLimb.IsSingleLimb() || damages is null || damages.Length == 0)
            return;

        var comp = piece.Comp;
        var startHealth = GetCurrentHealth(comp);
        var health = startHealth;
        if (health <= 0f || comp.MaxHealth <= 0f)
            return;
        if ((comp.Runtime.CoveredLimbs & targetLimb) == OxydLimb.None)
            return;

        var incomingMask = OxydDamageHelpers.GetTypeMask(damages);
        if ((comp.Runtime.AllDamageMask & incomingMask) == OxydDamageType.None)
            return;

        ref readonly var bucket = ref comp.Runtime.GetLimbBucket(targetLimb);
        if (bucket.IsEmpty || (bucket.CombinedMask & incomingMask) == OxydDamageType.None)
            return;

        SoundSpecifier? bestSound = null;
        var bestSoundImpact = -1f;

        for (var l = 0; l < bucket.Layers.Length; l++)
        {
            if (health <= 0f)
                break;

            var layer = bucket.Layers[l];
            var overlap = layer.FlatBlocks.Mask & incomingMask;
            if (overlap == OxydDamageType.None || layer.FlatBlocks.Values is null)
                continue;

            var cfg = layer.ModelConfig;
            for (var d = 0; d < damages.Length; d++)
            {
                if (health <= 0f)
                    break;

                ref var dmgBucket = ref damages[d];
                if (!dmgBucket.Type.IsSingleType() || (overlap & dmgBucket.Type) == OxydDamageType.None)
                    continue;

                var entries = dmgBucket.Entries;
                if (entries is null || entries.Length == 0)
                    continue;

                var baseFlatBlock = layer.FlatBlocks.Values[layer.FlatBlocks.GetRankIndex(dmgBucket.Type)];
                for (var j = 0; j < entries.Length; j++)
                {
                    if (health <= 0f)
                        break;

                    ref var entry = ref entries[j];
                    if (entry.Amount <= 0f)
                        continue;

                    var integrity = Math.Clamp(health / comp.MaxHealth, 0f, 1f);
                    var maxBlock = baseFlatBlock * integrity;
                    var effectiveBlock = MathF.Max(0f, maxBlock - entry.ArmorPen);
                    var blocked = MathF.Min(entry.Amount, effectiveBlock);
                    var afterLayer = entry.Amount - blocked;
                    var pierced = afterLayer > 0f;

                    var baseDeg = entry.Amount + entry.ArmorPen;
                    float degradation;
                    SoundSpecifier? hitSound;

                    switch (layer.DegradationModel)
                    {
                        case OxydArmourDegradationModel.Kevlar:
                            degradation = baseDeg * (cfg?.KevlarMultiplier ?? 1.0f);
                            hitSound = cfg?.BlockSound ?? DefaultKevlarSound;
                            break;

                        case OxydArmourDegradationModel.Metallic:
                            degradation = pierced
                                ? (cfg?.MetallicPierceMultiplier ?? 3.0f) * entry.Amount
                                : baseDeg * (cfg?.MetallicNonPierceMultiplier ?? 0.1f);
                            hitSound = cfg?.BlockSound ?? DefaultMetallicSound;
                            break;

                        case OxydArmourDegradationModel.Ceramic:
                            (degradation, hitSound) = ResolveCeramicThreshold(cfg?.CeramicThresholds, baseDeg);
                            break;

                        default:
                            degradation = 0f;
                            hitSound = null;
                            break;
                    }

                    var actualDeg = MathF.Min(health, MathF.Max(0f, degradation));
                    health -= actualDeg;
                    entry.Amount = afterLayer;
                    totalBlocked += blocked;
                    totalDegraded += actualDeg;

                    if (hitSound != null && baseDeg > bestSoundImpact)
                    {
                        bestSoundImpact = baseDeg;
                        bestSound = hitSound;
                    }
                }
            }
        }

        if (simulateOnly)
            return;

        if (MathF.Abs(health - startHealth) > 1e-5f)
        {
            var prev = startHealth;
            comp.Health = health;
            Dirty(piece);

            if (bestSound != null)
                _audio.PlayPvs(bestSound, audioTarget ?? piece.Owner);

            var degradedEv = new OxydArmourDegradedEvent(piece.Owner, targetLimb, prev, health);
            RaiseLocalEvent(piece.Owner, ref degradedEv);

            if (health <= 0f)
            {
                var brokenEv = new OxydArmourBrokenEvent(piece.Owner, targetLimb);
                RaiseLocalEvent(piece.Owner, ref brokenEv);
            }
        }
    }

    private static (float Degradation, SoundSpecifier? Sound) ResolveCeramicThreshold(
        OxydCeramicThreshold[]? thresholds,
        float baseDeg)
    {
        if (thresholds is null || thresholds.Length == 0)
            return (0f, null);

        OxydCeramicThreshold? best = null;
        OxydCeramicThreshold? fallback = null;
        for (var i = 0; i < thresholds.Length; i++)
        {
            var t = thresholds[i];
            if (baseDeg >= t.MinDamage)
            {
                fallback = t;
                if (t.MaxDamage is null || baseDeg <= t.MaxDamage.Value)
                    best = t;
            }
        }

        var matched = best ?? fallback;
        return matched is { } m ? (m.Degradation, m.Sound) : (0f, null);
    }

    public void AddRuntimeLayer(
        Entity<OxydArmourComponent> ent,
        OxydLimb limbs,
        OxydArmourRuntimeLayer layer)
    {
        if (layer.FlatBlocks.IsEmpty)
            return;

        var cfg = layer.ModelConfig?.Clone();
        if (cfg?.CeramicThresholds is { Length: > 1 } thresholds)
            Array.Sort(thresholds, static (a, b) => a.MinDamage.CompareTo(b.MinDamage));

        foreach (var limb in limbs.EnumerateLimbs())
        {
            var idx = limb.ToBitIndex();
            var bucket = ent.Comp.Runtime.ByLimb[idx];
            var existingLayers = bucket.Layers;

            if (existingLayers is not null)
            {
                var merged = false;
                for (var i = 0; i < existingLayers.Length; i++)
                {
                    if (existingLayers[i].DegradationModel == layer.DegradationModel &&
                        Equals(existingLayers[i].ModelConfig, cfg))
                    {
                        existingLayers[i].FlatBlocks.MergeAdd(in layer.FlatBlocks);
                        merged = true;
                        break;
                    }
                }

                if (merged)
                    continue;

                var expanded = new OxydArmourRuntimeLayer[existingLayers.Length + 1];
                Array.Copy(existingLayers, expanded, existingLayers.Length);
                expanded[^1] = new OxydArmourRuntimeLayer
                {
                    DegradationModel = layer.DegradationModel,
                    FlatBlocks = layer.FlatBlocks.Clone(),
                    ModelConfig = cfg?.Clone(),
                };
                bucket.Layers = expanded;
            }
            else
            {
                bucket.Layers = new[]
                {
                    new OxydArmourRuntimeLayer
                    {
                        DegradationModel = layer.DegradationModel,
                        FlatBlocks = layer.FlatBlocks.Clone(),
                        ModelConfig = cfg?.Clone(),
                    },
                };
            }

            ent.Comp.Runtime.ByLimb[idx] = bucket;
        }

        OxydArmourCompiler.RefreshMasks(ent.Comp.Runtime);
        Dirty(ent);
    }

    public void ModifyLimbFlatBlock(
        Entity<OxydArmourComponent> ent,
        OxydLimb limbs,
        OxydDamageType typeMask,
        float delta,
        int layerIndex = 0)
    {
        foreach (var limb in limbs.EnumerateLimbs())
        {
            var bucket = ent.Comp.Runtime.ByLimb[limb.ToBitIndex()];
            if (bucket.Layers is null || layerIndex < 0 || layerIndex >= bucket.Layers.Length)
                continue;
            bucket.Layers[layerIndex].FlatBlocks.Add(typeMask, delta);
        }

        OxydArmourCompiler.RefreshMasks(ent.Comp.Runtime);
        Dirty(ent);
    }

    public void RepairArmour(Entity<OxydArmourComponent> ent, float amount)
    {
        if (amount <= 0f)
            return;
        ent.Comp.Health = Math.Clamp(GetCurrentHealth(ent.Comp) + amount, 0f, ent.Comp.MaxHealth);
        Dirty(ent);
    }
}
