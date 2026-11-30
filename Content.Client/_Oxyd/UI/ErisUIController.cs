using System.Linq;
using Content.Client._Oxyd.UI;
using Content.Client.Gameplay;
using Content.Client.Inventory;
using Robust.Client.UserInterface.Controllers;

namespace Content.Client;

public sealed class ErisUIController : UIController, IOnStateChanged<GameplayState>
{
    [Dependency] private OxTagController tags = default!;
    public void OnStateEntered(GameplayState state)
    {
    }

    public void OnStateExited(GameplayState state)
    {
        var ctrl = tags.getControl("quickStorage");
        foreach (var control in ctrl.Children.ToList())
        {
            if (control is OxTag)
                continue;
            ctrl.RemoveChild(control);
        } 
    }
}