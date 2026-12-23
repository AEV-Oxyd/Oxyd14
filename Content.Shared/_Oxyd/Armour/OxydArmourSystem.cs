using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;
using Content.Shared.Inventory;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.GameStates;
using Robust.Shared.Map.Events;
using Robust.Shared.Network;

namespace Content.Shared._Oxyd.Armour;

/// <summary>
/// Limb-targeted flat-block armour system with piece-level HP and Kevlar/Metallic/Ceramic degradation models.
/// Registers into <see cref="OxydDamageStage.Armour"/> (between Shield and Body).
/// </summary>
public sealed partial class OxydArmourSystem : EntitySystem
{
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private INetManager _net = default!;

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

    private OxydArmourServerIndex? EnsureServerIndex(OxydArmourComponent comp)
    {
        if (!_net.IsServer)
            return null;

        if (comp.ServerIndex is null)
        {
            comp.ServerIndex = new OxydArmourServerIndex();
            comp.ServerIndex.RebuildFrom(comp.Runtime);
        }

        return comp.ServerIndex;
    }

    [SubscribeLocalEvent]
    private void OnArmourInit(Entity<OxydArmourComponent> ent, ref ComponentInit args)
    {
        if (ent.Comp.Runtime.CoveredLimbs == OxydLimb.None && ent.Comp.Layers.Count > 0)
        {
            var serverIndex = _net.IsServer ? (ent.Comp.ServerIndex ??= new OxydArmourServerIndex()) : null;
            ent.Comp.Runtime = OxydArmourCompiler.Compile(ent.Comp.Layers, serverIndex);
        }
        else if (_net.IsServer)
        {
            EnsureServerIndex(ent.Comp);
        }
    }

    [SubscribeLocalEvent]
    private void OnArmourMapInit(Entity<OxydArmourComponent> ent, ref MapInitEvent args)
    {
        if (ent.Comp.Health < 0f)
            ent.Comp.Health = ent.Comp.MaxHealth;

        if (ent.Comp.Layers.Count > 0)
        {
            if (ent.Comp.Runtime.CoveredLimbs == OxydLimb.None)
            {
                var serverIndex = _net.IsServer ? (ent.Comp.ServerIndex ??= new OxydArmourServerIndex()) : null;
                ent.Comp.Runtime = OxydArmourCompiler.Compile(ent.Comp.Layers, serverIndex);
            }
            ent.Comp.Layers.Clear();
        }
    }

    [SubscribeLocalEvent]
    private void OnGetState(Entity<OxydArmourComponent> ent, ref ComponentGetState args)
    {
        args.State = new OxydArmourComponentState(
            GetCurrentHealth(ent.Comp),
            ent.Comp.MaxHealth,
            OxydArmourNetRuntime.FromRuntime(ent.Comp.Runtime));
    }

    [SubscribeLocalEvent]
    private void OnHandleState(Entity<OxydArmourComponent> ent, ref ComponentHandleState args)
    {
        if (args.Current is not OxydArmourComponentState state)
            return;

        ent.Comp.Health = state.Health;
        ent.Comp.MaxHealth = state.MaxHealth;
        ent.Comp.Runtime = state.Runtime.ToRuntime();
        ent.Comp.ServerIndex = null;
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

        if (!comp.Runtime.TryGetLimbMap(targetLimb, out var byDamageType) || byDamageType.Count == 0)
            return;

        SoundSpecifier? bestSound = null;
        var bestSoundImpact = -1f;

        for (var d = 0; d < damages.Length; d++)
        {
            if (health <= 0f)
                break;

            ref var dmgBucket = ref damages[d];
            if (!dmgBucket.Type.IsSingleType() ||
                !byDamageType.TryGetValue(dmgBucket.Type, out var reductions) ||
                reductions.Count == 0)
                continue;

            var entries = dmgBucket.Entries;
            if (entries is null || entries.Length == 0)
                continue;

            for (var r = 0; r < reductions.Count; r++)
            {
                if (health <= 0f)
                    break;

                var reduction = reductions[r];
                var baseFlatBlock = reduction.Reduction;
                if (baseFlatBlock <= 0f)
                    continue;

                var layer = reduction.Layer;
                var cfg = layer.ModelConfig;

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

    public OxydArmourRuntimeLayer AddRuntimeLayer(
        Entity<OxydArmourComponent> ent,
        OxydLimb limbs,
        OxydArmourRuntimeLayer layer,
        IReadOnlyDictionary<OxydDamageType, float> flatBlocks)
    {
        var serverIndex = EnsureServerIndex(ent.Comp);
        var cfg = layer.ModelConfig?.Clone();
        if (cfg?.CeramicThresholds is { Length: > 1 } thresholds)
            Array.Sort(thresholds, static (a, b) => a.MinDamage.CompareTo(b.MinDamage));

        var runtimeLayer = new OxydArmourRuntimeLayer
        {
            DegradationModel = layer.DegradationModel,
            ModelConfig = cfg,
        };

        // Reuse an existing server-indexed layer with matching (DegradationModel, ModelConfig) if present.
        if (serverIndex is not null)
        {
            foreach (var existing in serverIndex.LayerToReductions.Keys)
            {
                if (existing.Equals(runtimeLayer))
                {
                    runtimeLayer = existing;
                    break;
                }
            }
        }

        foreach (var limb in limbs.EnumerateLimbs())
        {
            foreach (var (dmgType, blockVal) in flatBlocks)
            {
                if (blockVal <= 0f || !dmgType.IsSingleType())
                    continue;

                OxydArmourCompiler.AddOrMergeReduction(
                    ent.Comp.Runtime,
                    serverIndex,
                    limb,
                    dmgType,
                    blockVal,
                    runtimeLayer);
            }
        }

        OxydArmourCompiler.RefreshMasks(ent.Comp.Runtime);
        Dirty(ent);
        return runtimeLayer;
    }

    /// <summary>
    /// Removes all mapped reductions belonging to <paramref name="layer"/> in O(entries in layer)
    /// using the server-side reverse index without iterating all limbs or damage types.
    /// </summary>
    public bool RemoveRuntimeLayer(Entity<OxydArmourComponent> ent, OxydArmourRuntimeLayer layer)
    {
        var serverIndex = EnsureServerIndex(ent.Comp);
        if (serverIndex is null || !serverIndex.TryGetMappedReductions(layer, out var mapped))
            return false;

        for (var i = 0; i < mapped.Count; i++)
        {
            var m = mapped[i];
            serverIndex.ReductionToLayer.Remove(m.Entry);

            if (ent.Comp.Runtime.ByLimb.TryGetValue(m.Limb, out var byType) &&
                byType.TryGetValue(m.DamageType, out var list))
            {
                list.Remove(m.Entry);
                if (list.Count == 0)
                    byType.Remove(m.DamageType);
                if (byType.Count == 0)
                    ent.Comp.Runtime.ByLimb.Remove(m.Limb);
            }
        }

        serverIndex.LayerToReductions.Remove(layer);
        OxydArmourCompiler.RefreshMasks(ent.Comp.Runtime);
        Dirty(ent);
        return true;
    }

    /// <summary>
    /// Scales every mapped reduction belonging to <paramref name="layer"/> in-place in O(entries in layer)
    /// using the server-side reverse index without scanning the full runtime dictionary.
    /// </summary>
    public bool ScaleRuntimeLayer(Entity<OxydArmourComponent> ent, OxydArmourRuntimeLayer layer, float multiplier)
    {
        if (float.IsNaN(multiplier) || multiplier <= 0f)
            return RemoveRuntimeLayer(ent, layer);

        var serverIndex = EnsureServerIndex(ent.Comp);
        if (serverIndex is null || !serverIndex.TryGetMappedReductions(layer, out var mapped))
            return false;

        for (var i = 0; i < mapped.Count; i++)
            mapped[i].Entry.Reduction *= multiplier;

        Dirty(ent);
        return true;
    }

    public void ModifyLimbFlatBlock(
        Entity<OxydArmourComponent> ent,
        OxydLimb limbs,
        OxydDamageType typeMask,
        float delta,
        int layerIndex = 0)
    {
        if (layerIndex < 0 || float.IsNaN(delta) || MathF.Abs(delta) < 1e-6f)
            return;

        var serverIndex = EnsureServerIndex(ent.Comp);

        foreach (var limb in limbs.EnumerateLimbs())
        {
            if (!ent.Comp.Runtime.ByLimb.TryGetValue(limb, out var byType))
                continue;

            foreach (var dmgType in typeMask.EnumerateTypes())
            {
                if (!byType.TryGetValue(dmgType, out var list) || layerIndex >= list.Count)
                    continue;

                var entry = list[layerIndex];
                entry.Reduction += delta;
                if (entry.Reduction <= 0f)
                {
                    list.RemoveAt(layerIndex);
                    serverIndex?.Unregister(entry);
                }
            }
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
