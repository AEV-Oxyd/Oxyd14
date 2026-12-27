using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.LookUp;
using Content.Shared.Mobs;
using Content.Shared.Popups;
using Robust.Shared.Configuration;
using Robust.Shared.Console;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._Oxyd.ZLevels.LookUp;

/// <summary>
/// Server Look-Up coordinator supporting both switchable Look-Up variants:
/// <list type="bullet">
///   <item><see cref="ZLookUpMode.Overlay"/> (0): streams Deck +1 via <c>ActiveZViewerPvsComponent.LookUpActive</c>
///         while the client overlays Deck +1 onto Deck 0.</item>
///   <item><see cref="ZLookUpMode.EyeAbove"/> (1): maintains a grid-aligned unsaved eye anchor on Deck +1
///         and redirects the player's <c>EyeComponent.Target</c> onto Deck +1.</item>
/// </list>
/// </summary>
public sealed partial class ServerZLookUpSystem : SharedZLookUpSystem
{
    [Dependency] private SharedEyeSystem _eye = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPopupSystem _popup = default!;

    private EntityQuery<ActiveZViewerPvsComponent> _pvsViewerQuery;
    private EntityQuery<EyeComponent> _eyeQuery;

    public override void Initialize()
    {
        base.Initialize();

        _pvsViewerQuery = GetEntityQuery<ActiveZViewerPvsComponent>();
        _eyeQuery = GetEntityQuery<EyeComponent>();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (CurrentMode != ZLookUpMode.EyeAbove)
            return;

        // Active Component pattern: ONLY iterates players actively looking up in EyeAbove mode.
        var query = EntityQueryEnumerator<ActiveZLookUpComponent, ZLookUpComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var comp, out var xform))
        {
            if (!comp.Active || TerminatingOrDeleted(uid))
            {
                RemCompDeferred<ActiveZLookUpComponent>(uid);
                continue;
            }

            if (xform.MapUid is not { } curMapUid ||
                !ZLevels.TryGetMapOffset(curMapUid, +1, out var upperMapUid) ||
                !MapQuery.TryComp(upperMapUid, out var upperMap))
            {
                SetLookUp((uid, comp), false, notify: false);
                continue;
            }

            EnsureAndSyncEyeAnchor(uid, comp, xform, upperMap.MapId);
        }
    }

    protected override void OnModeUpdated(ZLookUpMode newMode)
    {
        var query = EntityQueryEnumerator<ZLookUpComponent>();
        while (query.MoveNext(out var uid, out var comp))
        {
            if (!comp.Active)
                continue;

            ApplyActiveModeState((uid, comp), newMode);
        }
    }

    [SubscribeLocalEvent]
    private void OnLookUpAction(Entity<ZLookUpComponent> ent, ref ZLookUpActionEvent args)
    {
        if (args.Handled)
            return;

        args.Handled = SetLookUp(ent, !ent.Comp.Active, notify: true);
    }

    [SubscribeNetworkEvent]
    private void OnLookUpToggleRequest(ZLookUpToggleRequestEvent ev, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { Valid: true } entity)
            return;

        if (!LookUpQuery.TryComp(entity, out var comp))
            return;

        SetLookUp((entity, comp), !comp.Active, notify: true);
    }

    [SubscribeLocalEvent]
    private void OnAfterZMove(Entity<ZLookUpComponent> ent, ref ZLevelAfterMapMoveEvent args)
    {
        if (ent.Comp.Active)
            SetLookUp(ent, false, notify: false);
    }

    [SubscribeLocalEvent]
    private void OnMobStateChanged(Entity<ZLookUpComponent> ent, ref MobStateChangedEvent args)
    {
        if (ent.Comp.Active && args.NewMobState != MobState.Alive)
            SetLookUp(ent, false, notify: false);
    }

    [SubscribeLocalEvent]
    private void OnPlayerDetached(Entity<ZLookUpComponent> ent, ref PlayerDetachedEvent args)
    {
        if (ent.Comp.Active)
            SetLookUp(ent, false, notify: false);
    }

    [SubscribeLocalEvent]
    private void OnTerminating(Entity<ZLookUpComponent> ent, ref EntityTerminatingEvent args)
    {
        CleanupEyeAnchor(ent.Owner, ent.Comp);
    }

    public bool SetLookUp(Entity<ZLookUpComponent> ent, bool active, bool notify = true)
    {
        if (TerminatingOrDeleted(ent.Owner) || !XformQuery.TryComp(ent.Owner, out var xform))
            return false;

        if (active)
        {
            if (xform.MapUid is not { } curMapUid ||
                !ZLevels.TryGetMapOffset(curMapUid, +1, out var upperMapUid) ||
                !MapQuery.HasComp(upperMapUid))
            {
                if (notify)
                    _popup.PopupEntity("There is nothing above you.", ent.Owner, ent.Owner);
                return false;
            }
        }

        if (ent.Comp.Active == active)
            return true;

        ent.Comp.Active = active;
        Actions.SetToggled(ent.Comp.LookUpActionEntity, active);

        if (_pvsViewerQuery.TryComp(ent.Owner, out var pvsViewer))
        {
            pvsViewer.LookUpActive = active;
            pvsViewer.ForceDirty = true;
        }

        if (active)
        {
            ApplyActiveModeState(ent, CurrentMode);
            if (notify)
            {
                var modeName = CurrentMode == ZLookUpMode.EyeAbove ? "Eye-Above" : "Overlay";
                _popup.PopupEntity($"Looking up ({modeName} mode).", ent.Owner, ent.Owner);
            }
        }
        else
        {
            CleanupEyeAnchor(ent.Owner, ent.Comp);
            RemCompDeferred<ActiveZLookUpComponent>(ent.Owner);
        }

        Dirty(ent);
        return true;
    }

    private void ApplyActiveModeState(Entity<ZLookUpComponent> ent, ZLookUpMode mode)
    {
        if (mode == ZLookUpMode.EyeAbove)
        {
            if (!XformQuery.TryComp(ent.Owner, out var xform) ||
                xform.MapUid is not { } curMapUid ||
                !ZLevels.TryGetMapOffset(curMapUid, +1, out var upperMapUid) ||
                !MapQuery.TryComp(upperMapUid, out var upperMap))
            {
                SetLookUp(ent, false, notify: false);
                return;
            }

            EnsureAndSyncEyeAnchor(ent.Owner, ent.Comp, xform, upperMap.MapId);
            EnsureComp<ActiveZLookUpComponent>(ent.Owner);
            if (ent.Comp.EyeAnchor is { Valid: true } anchor)
                _eye.SetTarget(ent.Owner, anchor);
        }
        else
        {
            CleanupEyeAnchor(ent.Owner, ent.Comp);
            RemCompDeferred<ActiveZLookUpComponent>(ent.Owner);
        }

        Dirty(ent);
    }

    private void EnsureAndSyncEyeAnchor(
        EntityUid viewerUid,
        ZLookUpComponent comp,
        TransformComponent viewerXform,
        MapId upperMapId)
    {
        if (comp.EyeAnchor is not { Valid: true } anchor || TerminatingOrDeleted(anchor))
        {
            anchor = Spawn(null, MapCoordinates.Nullspace);
            EnsureComp<ZUnsavedTransientComponent>(anchor);
            comp.EyeAnchor = anchor;
            Dirty(viewerUid, comp);
        }

        if (viewerXform.GridUid is { Valid: true } srcGrid &&
            viewerXform.ParentUid == srcGrid &&
            ZLevels.TryGetDeckGridOffset(srcGrid, +1, out var upperGrid))
        {
            _transform.SetCoordinates(anchor, new EntityCoordinates(upperGrid, viewerXform.LocalPosition));
        }
        else
        {
            var worldPos = _transform.GetWorldPosition(viewerXform);
            _transform.SetMapCoordinates(anchor, new MapCoordinates(worldPos, upperMapId));
        }

        if (_eyeQuery.TryComp(viewerUid, out var eyeComp) && eyeComp.Target != anchor)
            _eye.SetTarget(viewerUid, anchor, eyeComp);
    }

    private void CleanupEyeAnchor(EntityUid viewerUid, ZLookUpComponent comp)
    {
        if (comp.EyeAnchor is not { Valid: true } anchor)
            return;

        if (!TerminatingOrDeleted(viewerUid) &&
            _eyeQuery.TryComp(viewerUid, out var eyeComp) &&
            eyeComp.Target == anchor)
        {
            _eye.SetTarget(viewerUid, null, eyeComp);
        }

        if (!TerminatingOrDeleted(anchor))
            QueueDel(anchor);

        comp.EyeAnchor = null;
    }
}

/// <summary>
/// Convenience command to inspect or switch the Look-Up mode between Overlay (0) and EyeAbove (1).
/// </summary>
public sealed class ZLookUpModeCommand : LocalizedCommands
{
    [Dependency] private IConfigurationManager _cfg = default!;

    public override string Command => "zlookup_mode";
    public override string Description => "Gets or sets Multi-Z Look-Up mode (0/overlay or 1/eye).";
    public override string Help => "Usage: zlookup_mode [0|1|overlay|eye]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length == 0)
        {
            var cur = (ZLookUpMode) _cfg.GetCVar(OxydCvars.ZLookUpMode);
            shell.WriteLine($"Current Look-Up mode: {(int) cur} ({cur}).");
            return;
        }

        var arg = args[0].Trim().ToLowerInvariant();
        int newMode;
        if (arg is "0" or "overlay")
            newMode = (int) ZLookUpMode.Overlay;
        else if (arg is "1" or "eye" or "eyeabove")
            newMode = (int) ZLookUpMode.EyeAbove;
        else
        {
            shell.WriteError(Help);
            return;
        }

        _cfg.SetCVar(OxydCvars.ZLookUpMode, newMode);
        shell.WriteLine($"Set Look-Up mode to {newMode} ({(ZLookUpMode) newMode}).");
    }
}
