using Content.Shared._Oxyd.Limbs;

namespace Content.Shared._Oxyd.Damage;

/// <summary>
/// Strictly enforced damage resolution order: Shield (10) -> Armour (20) -> Body (30).
/// </summary>
public enum OxydDamageStage : byte
{
    Shield = 10,
    Armour = 20,
    Body   = 30,
}

public readonly struct OxydDamageHandlerContext
{
    public readonly EntityUid Target;
    public readonly OxydLimb Limb;
    public readonly EntityUid? Origin;
    public readonly EntityUid? Source;
    public readonly bool IgnoreShields;
    public readonly bool IgnoreArmor;
    public readonly bool IgnoreModifiers;
    public readonly bool SimulateOnly;

    public OxydDamageHandlerContext(
        EntityUid target,
        OxydLimb limb,
        EntityUid? origin,
        EntityUid? source,
        bool ignoreShields,
        bool ignoreArmor,
        bool simulateOnly,
        bool ignoreModifiers = false)
    {
        Target = target;
        Limb = limb;
        Origin = origin;
        Source = source;
        IgnoreShields = ignoreShields;
        IgnoreArmor = ignoreArmor;
        IgnoreModifiers = ignoreModifiers;
        SimulateOnly = simulateOnly;
    }
}

public delegate void OxydDamageHandlerDelegate(
    EntityUid handlerEntity,
    in OxydDamageHandlerContext context,
    ref OxydDamage[] damages);

public readonly struct OxydDamageHandlerEntry
{
    public readonly OxydDamageStage Stage;
    public readonly int Priority;
    public readonly EntityUid HandlerEntity;
    public readonly OxydDamageHandlerDelegate Handler;

    public OxydDamageHandlerEntry(
        OxydDamageStage stage,
        int priority,
        EntityUid handlerEntity,
        OxydDamageHandlerDelegate handler)
    {
        Stage = stage;
        Priority = priority;
        HandlerEntity = handlerEntity;
        Handler = handler;
    }
}

[ByRefEvent]
public struct OxydCollectDamageHandlersEvent
{
    public readonly OxydDamageHandlerContext Context;
    public readonly List<OxydDamageHandlerEntry> Handlers;

    public OxydCollectDamageHandlersEvent(
        in OxydDamageHandlerContext context,
        List<OxydDamageHandlerEntry> handlers)
    {
        Context = context;
        Handlers = handlers;
    }

    public readonly void Add(
        OxydDamageStage stage,
        int priority,
        EntityUid handlerEntity,
        OxydDamageHandlerDelegate handler)
    {
        Handlers.Add(new OxydDamageHandlerEntry(stage, priority, handlerEntity, handler));
    }
}
