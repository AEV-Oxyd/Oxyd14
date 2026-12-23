using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Framework.RadialMenu;
using Robust.Client.UserInterface;
using Robust.Client.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Frameworks.RadialMenu;

public sealed partial class ClientRadialMenuSystem : SharedRadialMenuSystem
{
    [Dependency] private IUserInterfaceManager _ui = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IGameTiming _timing = default!;

    private readonly Dictionary<Guid, SimpleRadialMenu> _openMenus = new();

    [SubscribeNetworkEvent]
    private void OnOpenRadial(RadialMenuOpenEvent ev)
    {
        OpenMenu(ev.RequestId, ev.Options, ev.ForceChoice, GetEntity(ev.Target));
    }

    [SubscribeNetworkEvent]
    private void OnCloseRadial(RadialMenuCloseEvent ev)
    {
        if (!_openMenus.Remove(ev.RequestId, out var menu))
            return;

        if (!menu.Disposed && menu.IsOpen)
            menu.Close();
    }

    public override Guid? ShowRadial(
        ICommonSession player,
        List<RadialMenuOption> options,
        Action<RadialBaseSelection> callback,
        EntityUid? target = null,
        bool server = true,
        bool client = true,
        bool forceChoice = false,
        Action? onCancel = null)
    {
        if (!client)
            return null;

        if (player == _playerManager.LocalSession)
        {
            OpenMenu(Guid.Empty, options, forceChoice, target);
        }

        return null;
    }

    protected override void OpenMenu(Guid requestId, List<RadialMenuOption> options, bool forceChoice = false, EntityUid? target = null)
    {
        if (!_timing.IsFirstTimePredicted)
            return;

        var menu = _ui.CreateWindow<SimpleRadialMenu>();
        if (forceChoice)
            menu.ForceChoices();

        if (target != null)
            menu.Track(target.Value);

        var selectionSent = false;
        if (requestId != Guid.Empty)
            _openMenus[requestId] = menu;

        menu.OnClose += () =>
        {
            var wasTracked = requestId != Guid.Empty && _openMenus.Remove(requestId);
            if (!selectionSent && wasTracked)
            {
                RaiseNetworkEvent(new RadialMenuCancelEvent { RequestId = requestId });
            }
        };

        var menuOptions = new List<RadialMenuOptionBase>();
        for (var i = 0; i < options.Count; i++)
        {
            var index = i;
            var opt = options[i];
            var option = new RadialMenuActionOption<int>(
                selectedIndex =>
                {
                    selectionSent = true;
                    if (requestId != Guid.Empty)
                    {
                        RaiseNetworkEvent(new RadialMenuSelectionEvent
                        {
                            RequestId = requestId,
                            SelectedIndex = selectedIndex,
                        });
                    }
                    menu.Close();
                },
                index
            )
            {
                ToolTip = opt.Tooltip
            };

            if (opt is EntityRadialMenuOption entityOpt)
            {
                option.IconSpecifier = RadialMenuIconSpecifier.With(GetEntity(entityOpt.Entity));
            }
            else if (opt is SpriteRadialMenuOption spriteOpt)
            {
                option.IconSpecifier = RadialMenuIconSpecifier.With(spriteOpt.Sprite);
            }
            else if (opt is PrototypeRadialMenuOption protoOpt)
            {
                option.IconSpecifier = RadialMenuIconSpecifier.With(new EntProtoId(protoOpt.Prototype));
            }

            menuOptions.Add(option);
        }

        menu.SetButtons(menuOptions);

        if (target != null)
        {
            menu.UpdatePosition();
        }
        else
        {
            menu.OpenOverMouseScreenPosition();
        }
    }
}
