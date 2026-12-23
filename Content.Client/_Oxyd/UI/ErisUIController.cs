using System.Linq;
using Content.Client.Gameplay;
using Content.Client.Inventory;
using Robust.Client.UserInterface.Controllers;

namespace Content.Client._Oxyd.UI;

public sealed partial class ErisUIController : UIController, IOnStateChanged<GameplayState>
{
    [Dependency] private OxTagController _tags = default!;

    public void OnStateEntered(GameplayState state)
    {
    }

    public void OnStateExited(GameplayState state)
    {
        if (EntityManager.TrySystem<ClientInventorySystem>(out var inventory))
            inventory.ClearQuickStorage();

        foreach (var ctrl in _tags.GetControls(OxTags.QuickStorage))
        {
            foreach (var child in ctrl.Children.ToList())
            {
                if (child is OxTag)
                    continue;

                ctrl.RemoveChild(child);
            }
        }
    }
}