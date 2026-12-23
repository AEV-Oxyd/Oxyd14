using System.Linq;
using Content.Client._Oxyd.UI;
using Content.Client.CharacterInfo;
using Content.Client.Gameplay;
using Content.Client.Stylesheets;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.Systems.Character.Controls;
using Content.Client.UserInterface.Systems.Character.Windows;
using Content.Client.UserInterface.Systems.Objectives.Controls;
using Content.Shared.Input;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Content.Shared.Roles;
using JetBrains.Annotations;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input.Binding;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using static Content.Client.CharacterInfo.CharacterInfoSystem;
using static Robust.Client.UserInterface.Controls.BaseButton;

namespace Content.Client.UserInterface.Systems.Character;

[UsedImplicitly]
public sealed partial class CharacterUIController : UIController, IOnStateEntered<GameplayState>, IOnStateExited<GameplayState>, IOnSystemChanged<CharacterInfoSystem>
{
    [Dependency] private IEntityManager _ent = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;

    [UISystemDependency] private readonly CharacterInfoSystem _characterInfo = default!;
    [UISystemDependency] private readonly SpriteSystem _sprite = default!;
    [UISystemDependency] private StatusPanelSystem statPanel = default!;

    private static readonly StyleBoxFlat ObjectiveCardStyle = new()
    {
        BackgroundColor = Color.FromHex("#222429"),
        BorderColor = Color.FromHex("#383B44"),
        BorderThickness = new Thickness(1),
        ContentMarginTopOverride = 6,
        ContentMarginBottomOverride = 6,
        ContentMarginLeftOverride = 8,
        ContentMarginRightOverride = 8,
    };

    public Dictionary<string, Control> panels = new();
    private readonly Dictionary<string, ContentButton> _panelTabButtons = new();
    private string? _activePanelKey;
    private string? _pendingPanelKey;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<MindRoleTypeChangedEvent>(OnRoleTypeChanged);
    }

    // oxyd
    public void setPanel(string key, Control content)
    {
        panels[key] = content;
        // will be handled in init
        if (_window is null)
            return;

        if (_panelTabButtons.ContainsKey(key))
            return;

        var tabButton = new ContentButton(key)
        {
            ToggleMode = true,
            MinWidth = 76,
        };
        tabButton.OnPressed += _ => SelectPanel(key);

        _panelTabButtons[key] = tabButton;
        _window.CategoryButton.AddChild(tabButton);
    }

    // oxyd
    public void removePanel(string key)
    {
        panels.Remove(key);
        if (_panelTabButtons.Remove(key, out var button))
            button.Orphan();

        if (_activePanelKey == key)
            _activePanelKey = null;
    }

    /// <summary>
    /// Opens the Character Info window and selects the specified right-side panel tab (e.g. "Sanity", "Skills").
    /// </summary>
    public void OpenPanel(string key)
    {
        _pendingPanelKey = key;

        if (_window == null)
            return;

        if (_window.IsOpen)
        {
            if (panels.ContainsKey(key))
            {
                SelectPanel(key);
                _pendingPanelKey = null;
            }
            else
            {
                _characterInfo.RequestCharacterInfo();
            }

            _window.MoveToFront();
            return;
        }

        CharacterButton?.SetClickPressed(true);
        _characterInfo.RequestCharacterInfo();
        _window.Open();
    }

    private void SelectPanel(string key)
    {
        if (_window == null || !panels.TryGetValue(key, out var content))
            return;

        _activePanelKey = key;

        foreach (var (tabKey, button) in _panelTabButtons)
        {
            button.Pressed = tabKey == key;
        }

        _window.CategoryContent.RemoveAllChildren();
        content.Orphan();
        content.HorizontalExpand = true;
        content.VerticalExpand = true;
        _window.CategoryContent.AddChild(content);
    }

    private void ClearPanels()
    {
        panels.Clear();
        _panelTabButtons.Clear();
        _window?.CategoryButton.RemoveAllChildren();
        _window?.CategoryContent.RemoveAllChildren();
    }

    private CharacterWindow? _window;
    private MenuButton? CharacterButton => UIManager.GetActiveUIWidgetOrNull<MenuBar.Widgets.GameTopMenuBar>()?.CharacterButton;

    public void OnStateEntered(GameplayState state)
    {
        DebugTools.Assert(_window == null);

        _window = UIManager.CreateWindow<CharacterWindow>();
        _panelTabButtons.Clear();

        foreach (var (key, content) in panels)
        {
            content.Orphan();
            setPanel(key, content);
        }

        LayoutContainer.SetAnchorPreset(_window, LayoutContainer.LayoutPreset.CenterTop);

        _window.OnClose += DeactivateButton;
        _window.OnOpen += ActivateButton;

        statPanel.addStatCatButton("IC", "Character Info", CharacterButtonPressed);

        CommandBinds.Builder
            .Bind(ContentKeyFunctions.OpenCharacterMenu,
                InputCmdHandler.FromDelegate(_ => ToggleWindow()))
            .Register<CharacterUIController>();
    }

    public void OnStateExited(GameplayState state)
    {
        if (_window != null)
        {
            _window.Close();
            _window = null;
        }

        _panelTabButtons.Clear();
        _activePanelKey = null;
        _pendingPanelKey = null;

        CommandBinds.Unregister<CharacterUIController>();
    }

    public void OnSystemLoaded(CharacterInfoSystem system)
    {
        system.OnCharacterUpdate += CharacterUpdated;
        _player.LocalPlayerDetached += CharacterDetached;
    }

    public void OnSystemUnloaded(CharacterInfoSystem system)
    {
        system.OnCharacterUpdate -= CharacterUpdated;
        _player.LocalPlayerDetached -= CharacterDetached;
    }

    public void UnloadButton()
    {
        if (CharacterButton == null)
        {
            return;
        }

        CharacterButton.OnPressed -= CharacterButtonPressed;
    }

    public void LoadButton()
    {
        if (CharacterButton == null)
        {
            return;
        }

        CharacterButton.OnPressed += CharacterButtonPressed;
    }

    private void DeactivateButton()
    {
        if (CharacterButton == null)
        {
            return;
        }

        CharacterButton.Pressed = false;
    }

    private void ActivateButton()
    {
        if (CharacterButton == null)
        {
            return;
        }

        CharacterButton.Pressed = true;
    }

    private void CharacterUpdated(CharacterData data)
    {
        if (_window == null)
        {
            return;
        }

        var (entity, objectives, briefing, jobId, entityName) = data;

        _window.SpriteView.SetEntity(entity);

        UpdateRoleType();
        var job = _prototypeManager.Index(jobId);
        _window.NameLabel.Text = entityName;
        _window.SubText.Text = job != null ? Loc.GetString(job.Name) : null;
        _window.Objectives.RemoveAllChildren();
        _window.ObjectivesLabel.Visible = objectives.Any();

        foreach (var (groupId, conditions) in objectives)
        {
            var card = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = ObjectiveCardStyle,
            };

            var objectiveControl = new CharacterObjectiveControl
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
            };
            objectiveControl.Group.Visible = false;

            var objectiveText = new FormattedMessage();
            objectiveText.TryAddMarkup(groupId, out _);

            var objectiveLabel = new RichTextLabel
            {
                StyleClasses = { StyleClass.TooltipTitle }
            };
            objectiveLabel.SetMessage(objectiveText);

            objectiveControl.AddChild(objectiveLabel);

            foreach (var condition in conditions)
            {
                var conditionControl = new ObjectiveConditionsControl();
                conditionControl.ProgressTexture.Texture = _sprite.Frame0(condition.Icon);
                conditionControl.ProgressTexture.Progress = condition.Progress;
                var titleMessage = new FormattedMessage();
                var descriptionMessage = new FormattedMessage();
                titleMessage.AddText(condition.Title);
                descriptionMessage.AddText(condition.Description);

                conditionControl.Title.SetMessage(titleMessage);
                conditionControl.Description.SetMessage(descriptionMessage);

                objectiveControl.AddChild(conditionControl);
            }

            card.AddChild(objectiveControl);
            _window.Objectives.AddChild(card);
        }

        if (briefing != null)
        {
            var card = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = ObjectiveCardStyle,
            };
            var briefingControl = new ObjectiveBriefingControl();
            var text = new FormattedMessage();
            text.PushColor(Color.FromHex("#F6D365"));
            text.AddText(briefing);
            briefingControl.Label.SetMessage(text);
            card.AddChild(briefingControl);
            _window.Objectives.AddChild(card);
        }

        var info = _characterInfo.GetCharacterInfoControls(entity);
        foreach (var control in info.Controls)
        {
            _window.Objectives.AddChild(control);
        }

        ClearPanels();
        foreach (var (key, content) in info.PanelControls)
        {
            setPanel(key, content);
        }

        if (!info.PanelControls.Any())
        {
            _window.MinWidth = 400;
            _window.PanelSide.Visible = false;
            _pendingPanelKey = null;
        }
        else
        {
            _window.MinWidth = 960;
            _window.PanelSide.Visible = true;

            string selectedKey;
            if (_pendingPanelKey != null && panels.ContainsKey(_pendingPanelKey))
                selectedKey = _pendingPanelKey;
            else if (_activePanelKey != null && panels.ContainsKey(_activePanelKey))
                selectedKey = _activePanelKey;
            else
                selectedKey = info.PanelControls.Keys.First();

            _pendingPanelKey = null;
            SelectPanel(selectedKey);
        }

        _window.RolePlaceholder.Visible = briefing == null && !info.Controls.Any() && !objectives.Any();
    }

    private void OnRoleTypeChanged(MindRoleTypeChangedEvent ev, EntitySessionEventArgs _)
    {
        UpdateRoleType();
    }

    private void UpdateRoleType()
    {
        if (_window == null || !_window.IsOpen)
            return;

        if (!_ent.TryGetComponent<MindContainerComponent>(_player.LocalEntity, out var container)
            || container.Mind is null)
            return;

        if (!_ent.TryGetComponent<MindComponent>(container.Mind.Value, out var mind))
            return;

        if (!_prototypeManager.TryIndex(mind.RoleType, out var proto))
            Log.Error($"Player '{_player.LocalSession}' has invalid Role Type '{mind.RoleType}'. Displaying default instead");

        _window.RoleType.Text = Loc.GetString(proto?.Name ?? "role-type-crew-aligned-name");
        _window.RoleType.FontColorOverride = proto?.Color ?? Color.White;
    }

    private void CharacterDetached(EntityUid uid)
    {
        CloseWindow();
    }

    private void CharacterButtonPressed(ButtonEventArgs args)
    {
        ToggleWindow();
    }

    private void CloseWindow()
    {
        _window?.Close();
    }

    private void ToggleWindow()
    {
        if (_window == null)
            return;

        CharacterButton?.SetClickPressed(!_window.IsOpen);

        if (_window.IsOpen)
        {
            CloseWindow();
        }
        else
        {
            _characterInfo.RequestCharacterInfo();
            _window.Open();
        }
    }
}
