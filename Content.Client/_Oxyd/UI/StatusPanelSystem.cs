using System.Linq;
using Content.Client._Oxyd.UI.PanelHandlers;
using Content.Client._Oxyd.UI.Style;
using Content.Client.Gameplay;
using Content.Client.UserInterface.Systems.Gameplay;
using Content.Shared.CCVar;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;
using Robust.Shared.Player;

namespace Content.Client._Oxyd.UI;

// Set a stat panel's content (examine, dynamic stuff, etc). Don't use/raise in INIT!!
public record SetStatPanel(string name, Control content, Func<bool>? isAvailable = null);

// Adds to a panel or creates it if it doesn't exist. Don't use/raise in INIT!!
public record AddToPanel(string name, Control content, Func<bool>? isAvailable = null);

// Called onEnter in gameplayState. All systems are initialized and all events subscribed by then.
// Register to this on init to add to the panel (or init an empty one).
public record CollectStaticPanels(Dictionary<string, Control> content);

// Raised on mindGotAdded / LocalPlayerAttachedEvent. May also be raised at any point during gameplay.
public record CollectEntityPanels(EntityUid target, Dictionary<string, Control> panels, Dictionary<string, List<Control>> adding);

public record RemoveStatPanel(string name);

public sealed partial class StatusPanelSystem : EntitySystem
{
    [Dependency] private IUserInterfaceManager _uiManager = default!;
    [Dependency] private IStateManager _stateManager = default!;
    [Dependency] private IConfigurationManager _configurationManager = default!;

    private const string DefaultCategory = IcCategoryHandler.CategoryName;

    public readonly Dictionary<string, Control> panelContent = new();

    private readonly Dictionary<string, Button> _categoryButtons = new();
    private readonly Dictionary<string, List<StatPanelEntry>> _categoryEntries = new();
    private readonly Dictionary<string, IStatPanelCategoryHandler> _categoryHandlers = new();

    private GameplayStateLoadController? _loadController;
    private bool _inGameplay;

    private StatPanel? Panel => _uiManager.GetActiveUIWidgetOrNull<StatPanel>();

    public string? CurrentCategory { get; private set; }

    /// <inheritdoc/>
    public override void Initialize()
    {
        base.Initialize();

        RegisterCategoryHandler(new IcCategoryHandler());
        RegisterCategoryHandler(new OocCategoryHandler());
        RegisterCategoryHandler(new ActionsCategoryHandler());
        RegisterCategoryHandler(new AdminCategoryHandler());

        Subs.CVar(_configurationManager, CCVars.UILayout, _ => resetStatusContent());

        _loadController = _uiManager.GetUIController<GameplayStateLoadController>();
        _loadController.OnScreenLoad += OnScreenLoad;
        _loadController.OnScreenUnload += OnScreenUnload;

        _stateManager.OnStateChanged += OnStateChanged;
    }

    public override void Shutdown()
    {
        base.Shutdown();

        DeactivateHandlers();

        if (_loadController != null)
        {
            _loadController.OnScreenLoad -= OnScreenLoad;
            _loadController.OnScreenUnload -= OnScreenUnload;
            _loadController = null;
        }

        _stateManager.OnStateChanged -= OnStateChanged;
    }

    [SubscribeLocalEvent]
    private void OnSetStatPanel(SetStatPanel ev)
    {
        setContent(ev.name, ev.content, ev.isAvailable);
    }

    [SubscribeLocalEvent]
    private void OnRemoveStatPanel(RemoveStatPanel ev)
    {
        removeStatCategory(ev.name);
    }

    [SubscribeLocalEvent]
    private void OnAddToPanel(AddToPanel ev)
    {
        tryAdd(ev.name, ev.content, ev.isAvailable);
    }

    [SubscribeLocalEvent]
    private void OnPlayerAttached(LocalPlayerAttachedEvent ev)
    {
        TriggerPanelCollection(ev.Entity, null);
    }

    [SubscribeLocalEvent]
    private void OnPlayerDetached(LocalPlayerDetachedEvent ev)
    {
        ClearEntityPanels();
        if (CurrentCategory != null)
            refreshContent(CurrentCategory);
    }

    private void OnStateChanged(StateChangedEventArgs ev)
    {
        if (ev.NewState is GameplayState state)
        {
            OnStateEntered(state);
        }
        else if (ev.OldState is GameplayState oldState)
        {
            OnStateExited(oldState);
        }
    }

    /// <summary>
    /// Registers (or replaces) the availability handler responsible for a specific category.
    /// </summary>
    public void RegisterCategoryHandler(IStatPanelCategoryHandler handler)
    {
        if (_categoryHandlers.TryGetValue(handler.Category, out var existing))
        {
            existing.AvailabilityChanged -= RefreshCategoryAvailability;
            existing.Deactivate();
        }

        _categoryHandlers[handler.Category] = handler;

        if (_inGameplay)
        {
            handler.AvailabilityChanged += RefreshCategoryAvailability;
            handler.Activate(this);
            RefreshCategoryAvailability(handler.Category);
        }
    }

    /// <summary>
    /// Unregisters the availability handler for a specific category.
    /// </summary>
    public void UnregisterCategoryHandler(string category)
    {
        if (!_categoryHandlers.Remove(category, out var existing))
            return;

        existing.AvailabilityChanged -= RefreshCategoryAvailability;
        existing.Deactivate();

        if (_inGameplay)
            RefreshCategoryAvailability(category);
    }

    /// <summary>
    /// Re-evaluates availability for every individual entry in the given category using its handler,
    /// updating entry visibility, tab visibility, button styles, and active tab selection.
    /// </summary>
    public void RefreshCategoryAvailability(string category)
    {
        if (!panelContent.ContainsKey(category))
            return;

        _categoryHandlers.TryGetValue(category, out var handler);

        var anyAvailable = false;
        if (_categoryEntries.TryGetValue(category, out var entries))
        {
            foreach (var entry in entries)
            {
                var available = handler != null
                    ? handler.IsEntryAvailable(entry)
                    : (entry.IsAvailable?.Invoke() ?? true);

                entry.Control.Visible = available;
                if (available)
                    anyAvailable = true;
            }
        }

        if (_categoryButtons.TryGetValue(category, out var btn))
            btn.Visible = anyAvailable;

        UpdateCategoryButtonStyles();

        if (CurrentCategory == category && !anyAvailable)
        {
            var next = FindDefaultVisibleCategory();
            if (next != null)
            {
                SelectCategory(next);
            }
            else
            {
                CurrentCategory = null;
                if (Panel is StatPanel exist)
                    exist.StatContent.RemoveAllChildren();
            }
        }
        else if (anyAvailable && CurrentCategory == null)
        {
            SelectCategory(category);
        }
        else if (CurrentCategory == category && anyAvailable)
        {
            refreshContent(category);
        }
    }

    /// <summary>
    /// Re-evaluates availability for all registered categories.
    /// </summary>
    public void RefreshAllCategoryAvailability()
    {
        var categories = panelContent.Keys.ToList();
        foreach (var category in categories)
        {
            RefreshCategoryAvailability(category);
        }
    }

    public bool IsCategoryVisible(string category)
    {
        return _categoryButtons.TryGetValue(category, out var btn) && btn.Visible;
    }

    private string? FindDefaultVisibleCategory()
    {
        if (IsCategoryVisible(DefaultCategory))
            return DefaultCategory;

        foreach (var (cat, btn) in _categoryButtons)
        {
            if (btn.Visible)
                return cat;
        }

        return null;
    }

    public void SelectCategory(string category)
    {
        if (!panelContent.ContainsKey(category))
            return;

        if (!IsCategoryVisible(category))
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
        if (Panel is not StatPanel exist)
            return;

        exist.StatMenus.RemoveAllChildren();
        exist.StatContent.RemoveAllChildren();

        RefreshAllCategoryAvailability();

        foreach (var (_, btn) in _categoryButtons)
        {
            btn.Orphan();
            exist.StatMenus.AddChild(btn);
        }

        UpdateCategoryButtonStyles();

        if (CurrentCategory != null && panelContent.ContainsKey(CurrentCategory) && IsCategoryVisible(CurrentCategory))
        {
            SelectCategory(CurrentCategory);
        }
        else
        {
            var target = FindDefaultVisibleCategory();
            if (target != null)
            {
                SelectCategory(target);
            }
            else
            {
                CurrentCategory = null;
            }
        }
    }

    public void refreshContent(string? key = null)
    {
        key ??= CurrentCategory;
        if (key == null || Panel is not StatPanel exist)
            return;

        if (!panelContent.TryGetValue(key, out var content))
            return;

        exist.StatContent.RemoveAllChildren();
        content.Orphan();
        exist.StatContent.AddChild(content);
    }

    public void setContent(string key, Control content, Func<bool>? isAvailable = null, bool entityScoped = false)
    {
        ApplyHoloButtonStyles(content);
        if (!panelContent.ContainsKey(key))
        {
            addStatCategory(key, content, isAvailable, trackAsEntry: true, entityScoped: entityScoped);
        }
        else
        {
            panelContent[key] = content;
            if (!_categoryEntries.TryGetValue(key, out var entries))
            {
                entries = new List<StatPanelEntry>();
                _categoryEntries[key] = entries;
            }

            entries.Clear();
            entries.Add(new StatPanelEntry(key, key, content, isAvailable, entityScoped));

            RefreshCategoryAvailability(key);

            if ((CurrentCategory == null || CurrentCategory == key) && IsCategoryVisible(key))
            {
                SelectCategory(key);
            }
        }
    }

    public void addStatCategory(string name, BoxContainer content, Func<bool>? isAvailable = null)
    {
        addStatCategory(name, (Control)content, isAvailable);
    }

    public void addStatCategory(
        string name,
        Control content,
        Func<bool>? isAvailable = null,
        bool trackAsEntry = true,
        bool entityScoped = false)
    {
        if (panelContent.ContainsKey(name))
            return;

        panelContent.Add(name, content);

        var entries = new List<StatPanelEntry>();
        if (trackAsEntry)
            entries.Add(new StatPanelEntry(name, name, content, isAvailable, entityScoped));
        _categoryEntries[name] = entries;

        var btn = new Button
        {
            Name = name,
            Text = name,
            ToggleMode = true,
        };
        btn.OnPressed += _ => SelectCategory(name);

        _categoryButtons[name] = btn;

        if (Panel is StatPanel exist)
        {
            btn.Orphan();
            exist.StatMenus.AddChild(btn);
        }

        RefreshCategoryAvailability(name);

        if (IsCategoryVisible(name) &&
            (CurrentCategory == null || (CurrentCategory != DefaultCategory && name == DefaultCategory)))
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

        _categoryEntries.Remove(name);

        if (!panelContent.Remove(name, out var container))
            return;

        container.Orphan();

        if (CurrentCategory == name)
        {
            var next = FindDefaultVisibleCategory();
            if (next != null)
            {
                SelectCategory(next);
            }
            else
            {
                CurrentCategory = null;
                if (Panel is StatPanel exist)
                    exist.StatContent.RemoveAllChildren();
            }
        }
    }

    private void UpdateCategoryButtonStyles()
    {
        var visibleButtons = new List<Button>(_categoryButtons.Count);
        foreach (var btn in _categoryButtons.Values)
        {
            btn.StyleClasses.Remove("OpenBoth");
            btn.StyleClasses.Remove(ErisSheetlet.StyleClassErisHoloButton);
            btn.StyleClasses.Remove(ErisSheetlet.StyleClassErisHoloButtonOpenBoth);
            btn.StyleClasses.Remove(ErisSheetlet.StyleClassErisHoloButtonOpenLeft);
            btn.StyleClasses.Remove(ErisSheetlet.StyleClassErisHoloButtonOpenRight);

            if (btn.Visible)
                visibleButtons.Add(btn);
        }

        var count = visibleButtons.Count;
        for (var idx = 0; idx < count; idx++)
        {
            var btn = visibleButtons[idx];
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

        if (_categoryEntries.TryGetValue(category, out var entries))
        {
            entries.RemoveAll(e => e.Control == targ || e.Id == buttonName);
        }

        RefreshCategoryAvailability(category);
    }

    public void addStatCatButton(
        string CategoryName,
        string buttonText,
        Action<BaseButton.ButtonEventArgs> action,
        Func<bool>? isAvailable = null,
        string? entryId = null)
    {
        var id = entryId ?? buttonText;
        var but = new Button
        {
            Name = id,
            Text = buttonText,
        };
        but.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButton);
        but.OnPressed += action;
        tryAdd(CategoryName, but, isAvailable, id);
    }

    public void addStatCatButton(
        string CategoryName,
        string buttonText,
        Action<BaseButton.ButtonToggledEventArgs> action,
        Func<bool>? isAvailable = null,
        string? entryId = null)
    {
        var id = entryId ?? buttonText;
        var but = new Button
        {
            Name = id,
            Text = buttonText,
            ToggleMode = true,
        };
        but.OnToggled += action;
        but.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButton);
        tryAdd(CategoryName, but, isAvailable, id);
    }

    public void tryAdd(
        string name,
        Control content,
        Func<bool>? isAvailable = null,
        string? entryId = null,
        bool entityScoped = false)
    {
        if (!panelContent.TryGetValue(name, out var container))
        {
            container = new WrapContainer
            {
                HorizontalExpand = true,
                SeparationOverride = 4,
                CrossSeparationOverride = 4,
            };
            addStatCategory(name, container, trackAsEntry: false);
        }

        var id = entryId
                 ?? (!string.IsNullOrEmpty(content.Name)
                     ? content.Name
                     : (content is Button b ? b.Text ?? string.Empty : string.Empty));

        if (!string.IsNullOrEmpty(id))
        {
            if (_categoryEntries.TryGetValue(name, out var existingEntries))
            {
                foreach (var existing in existingEntries)
                {
                    if (existing.Id == id)
                        return;
                }
            }

            foreach (var child in container.Children)
            {
                if (child.Name == id)
                    return;
            }
        }

        ApplyHoloButtonStyles(content);

        content.Orphan();
        container.AddChild(content);

        if (!_categoryEntries.TryGetValue(name, out var entries))
        {
            entries = new List<StatPanelEntry>();
            _categoryEntries[name] = entries;
        }

        entries.Add(new StatPanelEntry(id, name, content, isAvailable, entityScoped));

        RefreshCategoryAvailability(name);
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
        var affectedCategories = new List<string>();

        foreach (var (category, entries) in _categoryEntries)
        {
            var removedAny = false;
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (!entries[i].IsEntityScoped)
                    continue;

                entries[i].Control.Orphan();
                entries.RemoveAt(i);
                removedAny = true;
            }

            if (removedAny)
                affectedCategories.Add(category);
        }

        foreach (var category in affectedCategories)
        {
            RefreshCategoryAvailability(category);
        }
    }

    public void onPlayerAttach(LocalPlayerAttachedEvent ev) => OnPlayerAttached(ev);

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
            setContent(category, control, entityScoped: true);
        }

        foreach (var (category, controls) in myEv.adding)
        {
            foreach (var elem in controls)
            {
                tryAdd(category, elem, entityScoped: true);
            }
        }

        RefreshAllCategoryAvailability();

        if (CurrentCategory != null && IsCategoryVisible(CurrentCategory))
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

    private void ActivateHandlers()
    {
        foreach (var handler in _categoryHandlers.Values)
        {
            handler.AvailabilityChanged -= RefreshCategoryAvailability;
            handler.AvailabilityChanged += RefreshCategoryAvailability;
            handler.Activate(this);
        }
    }

    private void DeactivateHandlers()
    {
        foreach (var handler in _categoryHandlers.Values)
        {
            handler.AvailabilityChanged -= RefreshCategoryAvailability;
            handler.Deactivate();
        }
    }

    public void OnStateEntered(GameplayState state)
    {
        _inGameplay = true;
        ActivateHandlers();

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
        _inGameplay = false;
        DeactivateHandlers();

        ClearEntityPanels();
        foreach (var btn in _categoryButtons.Values)
        {
            btn.Orphan();
        }
        _categoryButtons.Clear();
        _categoryEntries.Clear();
        foreach (var content in panelContent.Values)
        {
            content.Orphan();
        }
        panelContent.Clear();
        CurrentCategory = null;
    }
}
