using Content.Client._Oxyd.UI;
using Content.Client._Oxyd.UI.Style;
using Content.Client.CharacterInfo;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Sanity;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Shared.Player;

namespace Content.Client._Oxyd.Sanity;

public sealed partial class ClientSanityUIHandler : SharedSanitySystem
{
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IUserInterfaceManager _uiManager = default!;

    private EntityQuery<SanityComponent> _sanityQuery;

    public const string SanityPanelKey = "Sanity";
    public const string FocusInsightButtonId = "fins";
    private const int MaxSanityIconState = 6;

    private SanityMenu? _activeMenu;
    private ContentStandardButton? _focusButton;

    public override void Initialize()
    {
        base.Initialize();
        _sanityQuery = GetEntityQuery<SanityComponent>();
    }

    [SubscribeLocalEvent]
    private void OnGetCharacterInfoControls(ref CharacterInfoSystem.GetCharacterInfoControlsEvent ev)
    {
        if (!_sanityQuery.TryComp(ev.Entity, out var sanityComponent))
            return;

        var menu = new SanityMenu(ev.Entity, sanityComponent);
        _activeMenu = menu;
        ev.PanelControls[SanityPanelKey] = menu;
    }

    [SubscribeLocalEvent]
    private void OnPanelRequest(Entity<SanityComponent> ent, ref CollectEntityPanels ev)
    {
        var button = new ContentStandardButton
        {
            Name = FocusInsightButtonId,
            Text = Loc.GetString("sanity-focus-button-text"),
            TooltipDelay = 0f,
        };
        button.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButton);
        button.OnPressed += _ => RaiseNetworkEvent(new RequestInternalFocusEvent());

        _focusButton = button;
        UpdateFocusButton(ent.Comp);
        UpdateStatusBar(ent.Comp);

        if (!ev.adding.TryGetValue("IC", out var panel))
        {
            panel = new List<Control>();
            ev.adding["IC"] = panel;
        }

        panel.Add(button);
    }

    [SubscribeLocalEvent]
    private void OnSanityStateChanged(Entity<SanityComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        if (_activeMenu is { Disposed: false } menu && menu.TargetEntity == ent.Owner)
            menu.UpdateState(ent.Comp);

        if (_playerManager.LocalEntity == ent.Owner)
        {
            UpdateFocusButton(ent.Comp);
            UpdateStatusBar(ent.Comp);
        }
    }

    [SubscribeLocalEvent]
    private void OnLocalPlayerAttached(LocalPlayerAttachedEvent ev)
    {
        if (_sanityQuery.TryComp(ev.Entity, out var sanity))
        {
            UpdateFocusButton(sanity);
            UpdateStatusBar(sanity);
        }
        else
        {
            ResetStatusBar();
        }
    }

    [SubscribeLocalEvent]
    private void OnLocalPlayerDetached(LocalPlayerDetachedEvent ev)
    {
        _focusButton = null;
        ResetStatusBar();
    }

    private void UpdateFocusButton(SanityComponent comp)
    {
        if (_focusButton is not { Disposed: false } button)
            return;

        if (comp.RestCompleted > 0)
        {
            button.Disabled = false;
            button.ToolTip = Loc.GetString("sanity-focus-button-tooltip-ready");
        }
        else if (CanFocusInsight(comp))
        {
            button.Disabled = false;
            button.ToolTip = Loc.GetString("sanity-focus-button-tooltip-early");
        }
        else
        {
            button.Disabled = true;
            button.ToolTip = Loc.GetString("sanity-focus-button-tooltip-unavailable");
        }
    }

    private void UpdateStatusBar(SanityComponent comp)
    {
        if (_uiManager.ActiveScreen is ErisUIGameScreen screen)
            screen.StatusBar.SetSanityState(GetSanityIconStateIndex(comp, MaxSanityIconState));
    }

    private void ResetStatusBar()
    {
        if (_uiManager.ActiveScreen is ErisUIGameScreen screen)
            screen.StatusBar.SetSanityState(0);
    }
}
