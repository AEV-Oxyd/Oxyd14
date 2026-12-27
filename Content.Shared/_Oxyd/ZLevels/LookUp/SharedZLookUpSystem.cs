using Content.Shared._Oxyd;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Actions;
using Content.Shared.Ghost.Components;
using Robust.Shared.Configuration;
using Robust.Shared.Map.Components;

namespace Content.Shared._Oxyd.ZLevels.LookUp;

/// <summary>
/// Shared Look-Up controller managing the toggleable <c>ActionZLookUp</c> action and replicated
/// <see cref="ZLookUpMode"/> configuration (<c>oxyd.zlevels.lookup_mode</c>: 0 = Overlay, 1 = EyeAbove).
/// </summary>
public abstract partial class SharedZLookUpSystem : EntitySystem
{
    [Dependency] protected SharedActionsSystem Actions = default!;
    [Dependency] protected SharedZLevelsSystem ZLevels = default!;
    [Dependency] protected IConfigurationManager Cfg = default!;

    protected EntityQuery<ZLookUpComponent> LookUpQuery;
    protected EntityQuery<GhostComponent> GhostQuery;
    protected EntityQuery<MapComponent> MapQuery;
    protected EntityQuery<TransformComponent> XformQuery;

    public ZLookUpMode CurrentMode { get; private set; } = ZLookUpMode.Overlay;

    public override void Initialize()
    {
        base.Initialize();

        LookUpQuery = GetEntityQuery<ZLookUpComponent>();
        GhostQuery = GetEntityQuery<GhostComponent>();
        MapQuery = GetEntityQuery<MapComponent>();
        XformQuery = GetEntityQuery<TransformComponent>();

        Subs.CVar(Cfg, OxydCvars.ZLookUpMode, OnLookUpModeChanged, true);
    }

    private void OnLookUpModeChanged(int rawMode)
    {
        CurrentMode = rawMode == (int) ZLookUpMode.EyeAbove
            ? ZLookUpMode.EyeAbove
            : ZLookUpMode.Overlay;
        OnModeUpdated(CurrentMode);
    }

    protected virtual void OnModeUpdated(ZLookUpMode newMode)
    {
    }

    [SubscribeLocalEvent]
    private void OnMapInit(Entity<ZLookUpComponent> ent, ref MapInitEvent args)
    {
        if (GhostQuery.HasComp(ent.Owner))
            return;

        Actions.AddAction(ent.Owner, ref ent.Comp.LookUpActionEntity, ent.Comp.LookUpAction);
        Dirty(ent);
    }

    [SubscribeLocalEvent]
    private void OnShutdown(Entity<ZLookUpComponent> ent, ref ComponentShutdown args)
    {
        Actions.RemoveAction(ent.Owner, ent.Comp.LookUpActionEntity);
    }
}
