using Content.Shared._Oxyd.Sanity;
using Content.Shared.EntityEffects;

namespace Content.Server._Oxyd.SanityInsightAndResting;

public sealed partial class GiveSanityEffectSystem : EntityEffectSystem<SanityComponent, GiveSanityEffect>
{
    [Dependency] private SanitySystem _sanity = default!;

    protected override void Effect(Entity<SanityComponent> entity, ref EntityEffectEvent<GiveSanityEffect> args)
    {
        _sanity.ApplySanityDelta(entity, args.Effect.SanityType, args.Effect.SanityDelta * args.Scale);
    }
}
