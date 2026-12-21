using Content.Client._Oxyd.UI;
using Content.Shared._Oxyd.Limbs;
using Robust.Client.Player;
using Robust.Client.UserInterface;

namespace Content.Client._Oxyd.Limbs;

/// <summary>
/// Stores the local player's currently selected limb masks directly on the system (no component needed).
/// Servers never store limb targets; clients forward <see cref="OxydLimb"/> statelessly on every event.
/// </summary>
public sealed class ClientLimbTargetSystem : EntitySystem
{
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IUserInterfaceManager _uiManager = default!;

    public OxydLimb SelfTarget { get; private set; } = OxydLimb.Chest;
    public OxydLimb OtherTarget { get; private set; } = OxydLimb.Chest;

    public override void Initialize()
    {
        base.Initialize();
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
