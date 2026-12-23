using Content.Client._Oxyd.UI;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.Limbs;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Shared.Configuration;

namespace Content.Client._Oxyd.Limbs;

/// <summary>
/// Stores the local player's currently selected limb masks directly on the system (no component needed).
/// Servers never store limb targets; clients forward <see cref="OxydLimb"/> statelessly on every event.
/// </summary>
public sealed partial class ClientLimbTargetSystem : EntitySystem
{
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IUserInterfaceManager _uiManager = default!;

    private bool _autoResetSelfLimb = OxydCvars.AutoResetSelfLimb.DefaultValue;

    public OxydLimb SelfTarget { get; private set; } = OxydLimb.Chest;
    public OxydLimb OtherTarget { get; private set; } = OxydLimb.Chest;

    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_cfg, OxydCvars.AutoResetSelfLimb, v => _autoResetSelfLimb = v, true);
        var ui = _uiManager.GetUIController<ZoneSelectionUIController>();
        SelfTarget = ui.GetSelected(ZoneSelectorKind.Self).Sanitize();
        OtherTarget = ui.GetSelected(ZoneSelectorKind.Other).Sanitize();
        ui.ZoneChanged += OnZoneChanged;
    }

    public override void Shutdown()
    {
        _uiManager.GetUIController<ZoneSelectionUIController>().ZoneChanged -= OnZoneChanged;
        base.Shutdown();
    }

    private void OnZoneChanged(ZoneSelectorKind kind, OxydLimb limbs)
    {
        var sanitized = limbs.Sanitize();
        if (kind == ZoneSelectorKind.Self)
            SelfTarget = sanitized;
        else
            OtherTarget = sanitized;
    }

    public OxydLimb GetTargetLimbs(EntityUid? target)
        => (target != null && target == _playerManager.LocalEntity ? SelfTarget : OtherTarget).Sanitize();

    public OxydLimb GetSelfTarget() => SelfTarget.Sanitize();
    public OxydLimb GetOtherTarget() => OtherTarget.Sanitize();

    /// <summary>
    /// Resolves the limb(s) the user is acting with:
    /// <list type="bullet">
    /// <item>If <see cref="SelfTarget"/> is set to anything other than <see cref="OxydLimb.Chest"/>, uses <see cref="SelfTarget"/>
    /// (and resets it back to <see cref="OxydLimb.Chest"/> when <see cref="OxydCvars.AutoResetSelfLimb"/> is enabled).</item>
    /// <item>If <see cref="SelfTarget"/> is left on <see cref="OxydLimb.Chest"/>, automatically maps the active hand
    /// in the hands bar (<see cref="HandLocation.Left"/> -> <see cref="OxydLimb.LeftArm"/>,
    /// <see cref="HandLocation.Right"/> -> <see cref="OxydLimb.RightArm"/>, fallback <see cref="OxydLimb.Arms"/>).</item>
    /// </list>
    /// </summary>
    public OxydLimb ResolveUsingLimbs(EntityUid? user = null, bool consumeAutoReset = true)
    {
        var self = SelfTarget.Sanitize();
        if (self != OxydLimb.Chest)
        {
            if (consumeAutoReset && _autoResetSelfLimb)
                _uiManager.GetUIController<ZoneSelectionUIController>().SetZone(ZoneSelectorKind.Self, OxydLimb.Chest);

            return self;
        }

        var actor = user ?? _playerManager.LocalEntity;
        return actor is { } uid ? ResolveActiveHandLimb(uid) : OxydLimb.Arms;
    }

    private OxydLimb ResolveActiveHandLimb(EntityUid user)
    {
        if (!TryComp<HandsComponent>(user, out var hands))
            return OxydLimb.Arms;

        var activeHandId = _hands.GetActiveHand((user, hands));
        if (!_hands.TryGetHand((user, hands), activeHandId, out var activeHand))
            return OxydLimb.Arms;

        return activeHand.Value.Location switch
        {
            HandLocation.Left => OxydLimb.LeftArm,
            HandLocation.Right => OxydLimb.RightArm,
            _ => OxydLimb.Arms,
        };
    }

    /// <summary>
    /// Resolves a strictly single limb for interactions that forbid multi-limb targets (e.g., bullets).
    /// </summary>
    public bool TryGetSingleOtherTarget(out OxydLimb singleLimb)
    {
        var current = OtherTarget.Sanitize();
        if (current.IsSingleLimb())
        {
            singleLimb = current;
            return true;
        }

        singleLimb = OxydLimb.None;
        return false;
    }

    public OxydLimb GetSingleOtherTarget(OxydLimb fallback = OxydLimb.Chest)
        => TryGetSingleOtherTarget(out var single) ? single : fallback;
}
