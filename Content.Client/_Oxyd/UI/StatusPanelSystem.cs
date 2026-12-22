using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Client._Oxyd.UI.Style;
using Content.Client.Gameplay;
using Content.Client.Guidebook.Richtext;
using Content.Client.UserInterface.Systems.Gameplay;
using Content.Shared.CCVar;
using Content.Shared.Mind.Components;
using Robust.Client.Input;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers;
using Robust.Client.UserInterface.Controls;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Player;

namespace Content.Client._Oxyd.UI;

// set a stat panel's content (examine, dynamic stuff , etc). Dont use/raise in INIT!!
public record SetStatPanel(string name, Control content);

//adds to a panel or creates it if it doesn't exist . Dont use/raise in INIT!!
public record AddToPanel(string name, Control content);

// called onEnter in gameplayState ALl systems are initialized and all event subscribed by then.
// register to this on init to add to the panel!!(or init a empty one)
public record CollectStaticPanels(Dictionary<string, Control> content);

// Raised on mindGotAdded. May also be raised at any point during gameplay. Will be targeted at the mindGotAddded entity and in some cases
// also to another entity(with the target being the other entity for both raises) SPCR 2026
public record CollectEntityPanels(EntityUid target, Dictionary<string, Control> panels, Dictionary<string, List<Control>> adding);

public record RemoveStatPanel(string name);

public sealed partial class StatusPanelSystem : EntitySystem
{
    [Dependency] private IUserInterfaceManager _uiManager = default!;
    [Dependency] private IStateManager _stateManager = default!;
    [Dependency] private IConfigurationManager _configurationManager = default!;

    private StatPanel? panel => _uiManager.GetActiveUIWidgetOrNull<StatPanel>();

    public readonly Dictionary<string, Control> panelContent = new();

    private readonly Dictionary<string, Button> _categoryButtons = new();
    private readonly List<(string Category, Control Control)> _entityControls = new();
    private bool _ghostMode;

    public string? CurrentCategory { get; private set; }

    /// <inheritdoc/>
    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<SetStatPanel>(ev =>
        {
            setContent(ev.name, ev.content);
        });

        SubscribeLocalEvent<RemoveStatPanel>(ev =>
        {
            removeStatCategory(ev.name);
        });

        SubscribeLocalEvent<AddToPanel>(ev =>
        {
            tryAdd(ev.name, ev.content);
        });

        SubscribeLocalEvent<LocalPlayerAttachedEvent>(OnPlayerAttached);
        SubscribeLocalEvent<LocalPlayerDetachedEvent>(OnPlayerDetached);

        Subs.CVar(_configurationManager, CCVars.UILayout, _ => resetStatusContent());

        var loadController = _uiManager.GetUIController<GameplayStateLoadController>();
        loadController.OnScreenLoad += OnScreenLoad;
        loadController.OnScreenUnload += OnScreenUnload;

        _stateManager.OnStateChanged += ev =>
        {
            if (ev.NewState is GameplayState state)
            {
                OnStateEntered(state);
            }
            else if (ev.OldState is GameplayState oldState)
            {
                OnStateExited(oldState);
            }
        };
    }

    public void SetGhostMode(bool isGhost)
    {
        if (_ghostMode == isGhost)
            return;

        _ghostMode = isGhost;

        if (_categoryButtons.TryGetValue("IC", out var icBtn))
            icBtn.Visible = !isGhost;

        if (isGhost && CurrentCategory == "IC")
        {
            var next = panelContent.Keys.FirstOrDefault(k => k != "IC");
            if (next != null)
            {
                SelectCategory(next);
            }
            else
            {
                CurrentCategory = null;
                if (panel is StatPanel exist)
                    exist.StatContent.RemoveAllChildren();
            }
        }
        else if (!isGhost && CurrentCategory == null && panelContent.ContainsKey("IC"))
        {
            SelectCategory("IC");
        }
    }

    public void SelectCategory(string category)
    {
        if (!panelContent.ContainsKey(category))
            return;

        if (_ghostMode && category == "IC")
            return;

        CurrentCategory = category;

        // Ensure strictly one category button is active at a time
        foreach (var (cat, btn) in _categoryButtons)
        {
            btn.Pressed = (cat == category);
        }

        refreshContent(category);
    }

    public void resetStatusContent()
    {
        if (panel is not StatPanel exist)
            return;

        exist.StatMenus.RemoveAllChildren();
        exist.StatContent.RemoveAllChildren();

        UpdateCategoryButtonStyles();
        foreach (var (cat, btn) in _categoryButtons)
        {
            btn.Orphan();
            btn.Visible = !(_ghostMode && cat == "IC");
            exist.StatMenus.AddChild(btn);
        }

        if (CurrentCategory != null && panelContent.ContainsKey(CurrentCategory) && !(_ghostMode && CurrentCategory == "IC"))
        {
            SelectCategory(CurrentCategory);
        }
        else if (panelContent.Count > 0)
        {
            var target = !_ghostMode && panelContent.ContainsKey("IC")
                ? "IC"
                : panelContent.Keys.FirstOrDefault(k => !(_ghostMode && k == "IC"));
            if (target != null)
                SelectCategory(target);
        }
    }

    public void refreshContent(string? key = null)
    {
        key ??= CurrentCategory;
        if (key == null || panel is not StatPanel exist)
            return;

        if (!panelContent.TryGetValue(key, out var content))
            return;

        exist.StatContent.RemoveAllChildren();
        content.Orphan();
        exist.StatContent.AddChild(content);
    }

    public void setContent(string key, Control content)
    {
        ApplyHoloButtonStyles(content);
        if (!panelContent.ContainsKey(key))
        {
            addStatCategory(key, content);
        }
        else
        {
            panelContent[key] = content;
            if (CurrentCategory == null || CurrentCategory == key)
            {
                SelectCategory(key);
            }
        }
    }

    public void addStatCategory(string name, BoxContainer content)
    {
        addStatCategory(name, (Control)content);
    }

    public void addStatCategory(string name, Control content)
    {
        if (panelContent.ContainsKey(name))
            return;

        panelContent.Add(name, content);

        var btn = new Button
        {
            Name = name,
            Text = name,
            ToggleMode = true,
        };
        btn.OnPressed += _ => SelectCategory(name);

        _categoryButtons[name] = btn;
        UpdateCategoryButtonStyles();

        if (panel is StatPanel exist)
        {
            btn.Orphan();
            btn.Visible = !(_ghostMode && name == "IC");
            exist.StatMenus.AddChild(btn);
        }

        // Automatically default to "IC" when it is added (unless in ghost mode), or the first category if none yet
        if (!_ghostMode && (CurrentCategory == null || (CurrentCategory != "IC" && name == "IC")))
        {
            SelectCategory(name);
        }
        else if (_ghostMode && CurrentCategory == null && name != "IC")
        {
            SelectCategory(name);
        }
        else
        {
            btn.Pressed = (name == CurrentCategory);
        }
    }

    public void removeStatCategory(string name)
    {
        if (_categoryButtons.Remove(name, out var btn))
        {
            btn.Orphan();
            UpdateCategoryButtonStyles();
        }

        if (!panelContent.Remove(name, out var container))
            return;

        container.Orphan();

        if (CurrentCategory == name)
        {
            if (panelContent.Count > 0)
            {
                var next = panelContent.ContainsKey("IC") ? "IC" : panelContent.Keys.First();
                SelectCategory(next);
            }
            else
            {
                CurrentCategory = null;
                if (panel is StatPanel exist)
                    exist.StatContent.RemoveAllChildren();
            }
        }
    }

    private void UpdateCategoryButtonStyles()
    {
        var count = _categoryButtons.Count;
        var idx = 0;
        foreach (var btn in _categoryButtons.Values)
        {
            btn.StyleClasses.Remove("OpenBoth");
            btn.StyleClasses.Remove(ErisSheetlet.StyleClassErisHoloButton);
            btn.StyleClasses.Remove(ErisSheetlet.StyleClassErisHoloButtonOpenBoth);
            btn.StyleClasses.Remove(ErisSheetlet.StyleClassErisHoloButtonOpenLeft);
            btn.StyleClasses.Remove(ErisSheetlet.StyleClassErisHoloButtonOpenRight);

            if (count == 1)
            {
                btn.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButton);
            }
            else if (idx == 0)
            {
                btn.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButtonOpenRight);
            }
            else if (idx == count - 1)
            {
                btn.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButtonOpenLeft);
            }
            else
            {
                btn.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButtonOpenBoth);
            }

            idx++;
        }
    }

    public void removeStatButton(string category, string buttonName)
    {
        if (!panelContent.TryGetValue(category, out var container))
            return;

        Control? targ = null;
        foreach (var ctrl in container.Children)
        {
            if (ctrl is Button button && button.Name == buttonName)
            {
                targ = button;
                break;
            }
        }

        targ?.Orphan();

        if (CurrentCategory == category)
            refreshContent(category);
    }

    public void addStatCatButton(string CategoryName, string buttonText, Action<BaseButton.ButtonEventArgs> action)
    {
        var but = new Button
        {
            Text = buttonText,
        };
        but.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButton);
        but.OnPressed += action;
        tryAdd(CategoryName, but);
    }

    public void addStatCatButton(string CategoryName, string buttonText, Action<BaseButton.ButtonToggledEventArgs> action)
    {
        var but = new Button
        {
            Text = buttonText,
            ToggleMode = true,
        };
        but.OnToggled += action;
        but.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButton);
        tryAdd(CategoryName, but);
    }

    public void tryAdd(string name, Control content)
    {
        if (!panelContent.TryGetValue(name, out var container))
        {
            container = new WrapContainer
            {
                HorizontalExpand = true,
                SeparationOverride = 4,
                CrossSeparationOverride = 4,
            };
            addStatCategory(name, container);
        }

        if (!string.IsNullOrEmpty(content.Name))
        {
            foreach (var child in container.Children)
            {
                if (child.Name == content.Name)
                    return;
            }
        }

        ApplyHoloButtonStyles(content);

        content.Orphan();
        container.AddChild(content);

        if (CurrentCategory == name)
            refreshContent(name);
    }

    private void ApplyHoloButtonStyles(Control control)
    {
        if (control is Button btn)
        {
            if (!btn.StyleClasses.Contains(ErisSheetlet.StyleClassErisHoloButton) &&
                !btn.StyleClasses.Contains(ErisSheetlet.StyleClassErisHoloButtonOpenBoth) &&
                !btn.StyleClasses.Contains(ErisSheetlet.StyleClassErisHoloButtonOpenLeft) &&
                !btn.StyleClasses.Contains(ErisSheetlet.StyleClassErisHoloButtonOpenRight))
            {
                btn.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButton);
            }
        }

        foreach (var child in control.Children)
        {
            ApplyHoloButtonStyles(child);
        }
    }

    public void ClearEntityPanels()
    {
        foreach (var (_, ctrl) in _entityControls)
        {
            ctrl.Orphan();
        }
        _entityControls.Clear();
    }

    private void OnPlayerAttached(LocalPlayerAttachedEvent ev)
    {
        TriggerPanelCollection(ev.Entity, null);
    }

    public void onPlayerAttach(LocalPlayerAttachedEvent ev) => OnPlayerAttached(ev);

    private void OnPlayerDetached(LocalPlayerDetachedEvent ev)
    {
        ClearEntityPanels();
        if (CurrentCategory != null)
            refreshContent(CurrentCategory);
    }

    public void TriggerPanelCollection(EntityUid owner, EntityUid? target)
    {
        ClearEntityPanels();

        Log.Debug("Collecting entity panels");
        var myEv = new CollectEntityPanels(owner, new(), new());
        RaiseLocalEvent(owner, myEv);
        if (target is EntityUid exist)
        {
            RaiseLocalEvent(exist, myEv);
        }

        foreach (var (category, control) in myEv.panels)
        {
            setContent(category, control);
            _entityControls.Add((category, control));
        }

        foreach (var (category, controls) in myEv.adding)
        {
            foreach (var elem in controls)
            {
                tryAdd(category, elem);
                _entityControls.Add((category, elem));
            }
        }

        if (CurrentCategory != null)
            refreshContent(CurrentCategory);
    }

    private void OnScreenLoad()
    {
        resetStatusContent();
    }

    private void OnScreenUnload()
    {
        foreach (var btn in _categoryButtons.Values)
        {
            btn.Orphan();
        }
        foreach (var content in panelContent.Values)
        {
            content.Orphan();
        }
    }

    public void OnStateEntered(GameplayState state)
    {
        var collected = new Dictionary<string, Control>();
        var ev = new CollectStaticPanels(collected);
        RaiseLocalEvent(ev);

        foreach (var (key, value) in collected)
        {
            if (!panelContent.ContainsKey(key))
            {
                addStatCategory(key, value);
            }
        }

        resetStatusContent();
    }

    public void OnStateExited(GameplayState state)
    {
        ClearEntityPanels();
        foreach (var btn in _categoryButtons.Values)
        {
            btn.Orphan();
        }
        _categoryButtons.Clear();
        foreach (var content in panelContent.Values)
        {
            content.Orphan();
        }
        panelContent.Clear();
        CurrentCategory = null;
        _ghostMode = false;
    }
}
