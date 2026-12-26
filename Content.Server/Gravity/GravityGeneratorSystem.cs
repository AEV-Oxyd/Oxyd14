using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Gravity;
using Content.Shared.Power.Components;

namespace Content.Server.Gravity;

public sealed partial class GravityGeneratorSystem : SharedGravityGeneratorSystem
{
    [Dependency] private GravitySystem _gravitySystem = default!;
    [Dependency] private SharedPointLightSystem _lights = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<GravityGeneratorComponent, EntParentChangedMessage>(OnParentChanged);
        SubscribeLocalEvent<GravityGeneratorComponent, ChargedMachineActivatedEvent>(OnActivated);
        SubscribeLocalEvent<GravityGeneratorComponent, ChargedMachineDeactivatedEvent>(OnDeactivated);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var query = EntityQueryEnumerator<GravityGeneratorComponent, PowerChargeComponent>();
        while (query.MoveNext(out var uid, out var grav, out var charge))
        {
            if (!_lights.TryGetLight(uid, out var pointLight))
                continue;

            _lights.SetEnabled(uid, charge.Charge > 0, pointLight);
            _lights.SetRadius(uid, MathHelper.Lerp(grav.LightRadiusMin, grav.LightRadiusMax, charge.Charge),
                pointLight);
        }
    }

    private void OnActivated(Entity<GravityGeneratorComponent> ent, ref ChargedMachineActivatedEvent args)
    {
        ent.Comp.GravityActive = true;
        Dirty(ent, ent.Comp);

        var xform = Transform(ent);

        if (ent.Comp.AssemblyWide && xform.GridUid is { Valid: true } gridUid &&
            _zLevels.TryGetMultiZAssembly(gridUid, out var assembly))
        {
            foreach (var (_, deckUid) in assembly.Comp.Decks)
            {
                if (TryComp(deckUid, out GravityComponent? deckGrav))
                    _gravitySystem.EnableGravity(deckUid, deckGrav);
            }
            return;
        }

        if (TryComp(xform.ParentUid, out GravityComponent? gravity))
        {
            _gravitySystem.EnableGravity(xform.ParentUid, gravity);
        }
    }

    private void OnDeactivated(Entity<GravityGeneratorComponent> ent, ref ChargedMachineDeactivatedEvent args)
    {
        ent.Comp.GravityActive = false;
        Dirty(ent, ent.Comp);

        var xform = Transform(ent);

        if (ent.Comp.AssemblyWide && xform.GridUid is { Valid: true } gridUid &&
            _zLevels.TryGetMultiZAssembly(gridUid, out var assembly))
        {
            foreach (var (_, deckUid) in assembly.Comp.Decks)
            {
                if (TryComp(deckUid, out GravityComponent? deckGrav))
                    _gravitySystem.RefreshGravity(deckUid, deckGrav);
            }
            return;
        }

        if (TryComp(xform.ParentUid, out GravityComponent? gravity))
        {
            _gravitySystem.RefreshGravity(xform.ParentUid, gravity);
        }
    }

    private void OnParentChanged(EntityUid uid, GravityGeneratorComponent component, ref EntParentChangedMessage args)
    {
        if (!component.GravityActive || args.OldParent is not { Valid: true } oldParent)
            return;

        if (component.AssemblyWide && _zLevels.TryGetMultiZAssembly(oldParent, out var assembly))
        {
            foreach (var (_, deckUid) in assembly.Comp.Decks)
            {
                if (TryComp(deckUid, out GravityComponent? deckGrav))
                    _gravitySystem.RefreshGravity(deckUid, deckGrav);
            }
            return;
        }

        if (TryComp(oldParent, out GravityComponent? gravity))
        {
            _gravitySystem.RefreshGravity(oldParent, gravity);
        }
    }
}
