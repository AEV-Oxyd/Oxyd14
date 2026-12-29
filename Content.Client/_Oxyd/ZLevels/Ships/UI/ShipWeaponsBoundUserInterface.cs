using Content.Shared._Oxyd.ZLevels.Ships;
using JetBrains.Annotations;
using Robust.Client.UserInterface;

namespace Content.Client._Oxyd.ZLevels.Ships.UI;

[UsedImplicitly]
public sealed class ShipWeaponsBoundUserInterface : BoundUserInterface
{
    [ViewVariables]
    private ShipWeaponsWindow? _window;

    public ShipWeaponsBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();

        _window = this.CreateWindow<ShipWeaponsWindow>();
        _window.OnTargetDepthSelected += depth =>
        {
            SendMessage(new ShipWeaponsSelectTargetZMessage(depth));
        };
        _window.OnFireWeapons += (worldTarget, targetDepth, weapons) =>
        {
            SendMessage(new ShipWeaponFireRequestMessage(worldTarget, targetDepth, weapons));
        };
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);

        if (state is ShipWeaponsRadarState radarState)
            _window?.UpdateState(radarState);
    }
}
