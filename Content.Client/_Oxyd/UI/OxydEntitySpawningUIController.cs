using System.Linq;
using System.Numerics;
using Robust.Client.Placement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using static Robust.Client.UserInterface.Controls.BaseButton;
using static Robust.Client.UserInterface.Controls.LineEdit;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Content-side replacement for the engine's <c>EntitySpawningUIController</c>.
/// Provides ranked search (exact match first, then prefix, then substring) and an
/// "Oxyd" category filter covering every entity prototype whose ID starts with "Oxyd".
/// </summary>
public sealed partial class OxydEntitySpawningUIController : UIController
{
    public const string OxydCategoryId = "Oxyd";
    private const int CategoryAllId = 0;
    private const int CategoryOxydId = 1;
    private const int CategoryProtoOffset = 2;

    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IPlacementManager _placement = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;

    private EntitySpawnWindow? _window;
    private OptionButton? _categoryDropdown;
    private readonly List<EntityPrototype> _shownEntities = new();
    private readonly List<string> _categoryProtoIds = new();
    private string? _selectedCategoryFilter;
    private bool _init;

    // Inclusive indices of the last rendered prototype buttons.
    private (int start, int end) _lastEntityIndices;

    public override void Initialize()
    {
        DebugTools.Assert(_init == false);
        _init = true;

        _placement.DirectionChanged += OnDirectionChanged;
        _placement.PlacementChanged += ClearSelection;
    }

    public void ToggleWindow()
    {
        EnsureWindow();

        if (_window!.IsOpen)
        {
            _window.Close();
        }
        else
        {
            _window.Open();
            UpdateEntityDirectionLabel();
            _window.SearchBar.GrabKeyboardFocus();
        }
    }

    public void CloseWindow()
    {
        if (_window == null || _window.Disposed)
            return;

        _window.Close();
    }

    private void EnsureWindow()
    {
        if (_window is { Disposed: false })
            return;

        _window = UIManager.CreateWindow<EntitySpawnWindow>();
        LayoutContainer.SetAnchorPreset(_window, LayoutContainer.LayoutPreset.CenterLeft);

        InjectCategoryFilterControl(_window);

        _window.OnClose += WindowClosed;
        _window.ReplaceButton.Pressed = _placement.Replacement;
        _window.ReplaceButton.OnToggled += OnEntityReplaceToggled;
        _window.EraseButton.Pressed = _placement.Eraser;
        _window.EraseButton.OnToggled += OnEntityEraseToggled;
        _window.OverrideMenu.OnItemSelected += OnEntityOverrideSelected;
        ApplySavedOverrideMode();
        _window.SearchBar.OnTextChanged += OnEntitySearchChanged;
        _window.ClearButton.OnPressed += OnEntityClearPressed;
        _window.PrototypeScrollContainer.OnScrolled += UpdateVisiblePrototypes;
        _window.OnResized += UpdateVisiblePrototypes;

        BuildEntityList();
    }

    private void InjectCategoryFilterControl(EntitySpawnWindow window)
    {
        _categoryDropdown = new OptionButton
        {
            HorizontalExpand = true,
            ToolTip = "Filter entities by category (includes Oxyd items whose ID starts with 'Oxyd').",
        };

        _categoryDropdown.AddItem("Category: All", CategoryAllId);
        _categoryDropdown.AddItem("Category: Oxyd", CategoryOxydId);

        _categoryProtoIds.Clear();
        var sortedCategories = _prototypes.EnumeratePrototypes<EntityCategoryPrototype>()
            .OrderBy(c => c.ID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < sortedCategories.Count; i++)
        {
            var cat = sortedCategories[i];
            _categoryProtoIds.Add(cat.ID);
            _categoryDropdown.AddItem($"Category: {cat.ID}", CategoryProtoOffset + i);
        }

        // Initialize from engine CVar if previously set.
        var savedFilter = _cfg.GetCVar(CVars.EntitiesCategoryFilter);
        if (string.Equals(savedFilter, OxydCategoryId, StringComparison.OrdinalIgnoreCase))
        {
            _selectedCategoryFilter = OxydCategoryId;
            _categoryDropdown.SelectId(CategoryOxydId);
        }
        else if (!string.IsNullOrEmpty(savedFilter))
        {
            var idx = _categoryProtoIds.FindIndex(id => string.Equals(id, savedFilter, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _selectedCategoryFilter = _categoryProtoIds[idx];
                _categoryDropdown.SelectId(CategoryProtoOffset + idx);
            }
            else
            {
                _selectedCategoryFilter = null;
                _categoryDropdown.SelectId(CategoryAllId);
            }
        }
        else
        {
            _selectedCategoryFilter = null;
            _categoryDropdown.SelectId(CategoryAllId);
        }

        _categoryDropdown.OnItemSelected += OnCategorySelected;

        var row = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 4),
        };
        row.AddChild(_categoryDropdown);

        window.Contents.AddChild(row);
        row.SetPositionInParent(0);
    }

    private void OnCategorySelected(OptionButton.ItemSelectedEventArgs args)
    {
        if (_categoryDropdown == null || _window == null || _window.Disposed)
            return;

        _categoryDropdown.SelectId(args.Id);

        if (args.Id == CategoryAllId)
            _selectedCategoryFilter = null;
        else if (args.Id == CategoryOxydId)
            _selectedCategoryFilter = OxydCategoryId;
        else if (args.Id - CategoryProtoOffset >= 0 && args.Id - CategoryProtoOffset < _categoryProtoIds.Count)
            _selectedCategoryFilter = _categoryProtoIds[args.Id - CategoryProtoOffset];
        else
            _selectedCategoryFilter = null;

        _placement.Clear();
        BuildEntityList(_window.SearchBar.Text);
    }

    private void OnEntityReplaceToggled(ButtonToggledEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        if (args.Pressed)
            _placement.Replacement ^= true;

        args.Button.Pressed = args.Pressed;
    }

    private void OnEntityEraseToggled(ButtonToggledEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        _placement.Clear();
        if (args.Pressed)
            _placement.ToggleEraser();

        args.Button.Pressed = args.Pressed;
        _window.OverrideMenu.Disabled = args.Pressed;
    }

    private void ApplySavedOverrideMode()
    {
        if (_window == null || _window.Disposed)
            return;

        var mode = _cfg.GetCVar(CVars.EntitySpawnOverrideMode);
        if (mode < 0 || mode >= _placement.AllModeNames.Length)
            mode = 0;

        _window.OverrideMenu.SelectId(mode);
    }

    private void WindowClosed()
    {
        if (_window == null || _window.Disposed)
            return;

        if (_window.SelectedButton != null)
        {
            _window.SelectedButton.ActualButton.Pressed = false;
            _window.SelectedButton = null;
        }

        _placement.Clear();
    }

    private void ClearSelection(object? sender, EventArgs e)
    {
        if (_window == null || _window.Disposed)
            return;

        if (_window.SelectedButton != null)
        {
            _window.SelectedButton.ActualButton.Pressed = false;
            _window.SelectedButton = null;
        }

        _window.EraseButton.Pressed = false;
        _window.OverrideMenu.Disabled = false;
    }

    private void OnEntityOverrideSelected(OptionButton.ItemSelectedEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        _window.OverrideMenu.SelectId(args.Id);
        _cfg.SetCVar(CVars.EntitySpawnOverrideMode, args.Id);
        _cfg.SaveToFile();

        if (_placement.CurrentMode != null)
        {
            var newObjInfo = new PlacementInformation
            {
                PlacementOption = _placement.AllModeNames[args.Id],
                EntityType = _placement.CurrentPermission!.EntityType,
                Range = 2,
                IsTile = _placement.CurrentPermission.IsTile
            };

            _placement.Clear();
            _placement.BeginPlacing(newObjInfo);
        }
    }

    private void OnEntitySearchChanged(LineEditEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        _placement.Clear();
        BuildEntityList(args.Text);
        _window.ClearButton.Disabled = string.IsNullOrEmpty(args.Text);
    }

    private void OnEntityClearPressed(ButtonEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        _placement.Clear();
        _window.SearchBar.Clear();
        BuildEntityList("");
    }

    private void BuildEntityList(string? searchStr = null)
    {
        if (_window == null || _window.Disposed)
            return;

        _shownEntities.Clear();
        _window.PrototypeList.RemoveAllChildren();
        _lastEntityIndices = (0, -1);
        _window.SelectedButton = null;

        var trimmedSearch = searchStr?.Trim();
        var isOxydFilter = string.Equals(_selectedCategoryFilter, OxydCategoryId, StringComparison.OrdinalIgnoreCase);

        EntityCategoryPrototype? protoFilter = null;
        if (!isOxydFilter && !string.IsNullOrEmpty(_selectedCategoryFilter))
            _prototypes.TryIndex(_selectedCategoryFilter, out protoFilter);

        var ranked = new List<(EntityPrototype Prototype, int Rank)>();

        foreach (var prototype in _prototypes.EnumeratePrototypes<EntityPrototype>())
        {
            if (prototype.Abstract || prototype.HideSpawnMenu)
                continue;

            if (isOxydFilter)
            {
                if (!prototype.ID.StartsWith(OxydCategoryId, StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            else if (protoFilter is not null && !prototype.Categories.Contains(protoFilter))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(trimmedSearch))
            {
                var rank = GetSearchMatchRank(prototype, trimmedSearch);
                if (rank < 0)
                    continue;

                ranked.Add((prototype, rank));
            }
            else
            {
                ranked.Add((prototype, 0));
            }
        }

        ranked.Sort((a, b) =>
        {
            var rankCmp = a.Rank.CompareTo(b.Rank);
            if (rankCmp != 0)
                return rankCmp;

            var nameCmp = string.Compare(a.Prototype.Name, b.Prototype.Name, StringComparison.OrdinalIgnoreCase);
            if (nameCmp != 0)
                return nameCmp;

            var suffixCmp = string.Compare(a.Prototype.EditorSuffix, b.Prototype.EditorSuffix, StringComparison.OrdinalIgnoreCase);
            if (suffixCmp != 0)
                return suffixCmp;

            return string.Compare(a.Prototype.ID, b.Prototype.ID, StringComparison.OrdinalIgnoreCase);
        });

        for (var i = 0; i < ranked.Count; i++)
        {
            _shownEntities.Add(ranked[i].Prototype);
        }

        _window.PrototypeList.TotalItemCount = _shownEntities.Count;
        _window.PrototypeScrollContainer.SetScrollValue(new Vector2(0, 0));
        UpdateVisiblePrototypes();
    }

    /// <summary>
    /// Returns a lower rank for stronger matches, or -1 if the prototype does not match.
    /// 0: exact Name match
    /// 1: exact ID match
    /// 2: Name starts with query
    /// 3: ID starts with query
    /// 4: Name contains query
    /// 5: ID contains query
    /// 6: EditorSuffix contains query
    /// </summary>
    public static int GetSearchMatchRank(EntityPrototype prototype, string search)
    {
        if (string.IsNullOrEmpty(search))
            return 0;

        if (!string.IsNullOrEmpty(prototype.Name) &&
            string.Equals(prototype.Name, search, StringComparison.OrdinalIgnoreCase))
            return 0;

        if (string.Equals(prototype.ID, search, StringComparison.OrdinalIgnoreCase))
            return 1;

        if (!string.IsNullOrEmpty(prototype.Name) &&
            prototype.Name.StartsWith(search, StringComparison.OrdinalIgnoreCase))
            return 2;

        if (prototype.ID.StartsWith(search, StringComparison.OrdinalIgnoreCase))
            return 3;

        if (!string.IsNullOrEmpty(prototype.Name) &&
            prototype.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            return 4;

        if (prototype.ID.Contains(search, StringComparison.OrdinalIgnoreCase))
            return 5;

        if (prototype.EditorSuffix != null &&
            prototype.EditorSuffix.Contains(search, StringComparison.OrdinalIgnoreCase))
            return 6;

        return -1;
    }

    private void UpdateEntityDirectionLabel()
    {
        if (_window == null || _window.Disposed)
            return;

        _window.RotationLabel.Text = _placement.Direction.ToString();
    }

    private void OnDirectionChanged(object? sender, EventArgs e)
    {
        UpdateEntityDirectionLabel();
    }

    private void UpdateVisiblePrototypes()
    {
        if (_window == null || _window.Disposed)
            return;

        var height = _window.MeasureButton.DesiredSize.Y + PrototypeListContainer.Separation;
        var offset = Math.Max(-_window.PrototypeList.Position.Y, 0);
        var startIndex = (int)Math.Floor(offset / height);
        _window.PrototypeList.ItemOffset = startIndex;

        var (prevStart, prevEnd) = _lastEntityIndices;

        var endIndex = startIndex - 1;
        var spaceUsed = -height;

        while (spaceUsed < _window.PrototypeList.Parent!.Height)
        {
            spaceUsed += height;
            endIndex += 1;
        }

        endIndex = Math.Min(endIndex, _shownEntities.Count - 1);

        if (endIndex == prevEnd && startIndex == prevStart)
            return;

        _lastEntityIndices = (startIndex, endIndex);

        for (var i = prevStart; i < startIndex && i <= prevEnd; i++)
        {
            var control = (EntitySpawnButton)_window.PrototypeList.GetChild(0);
            DebugTools.Assert(control.Index == i);
            _window.PrototypeList.RemoveChild(control);
        }

        for (var i = prevEnd; i > endIndex && i >= prevStart; i--)
        {
            var control = (EntitySpawnButton)_window.PrototypeList.GetChild(_window.PrototypeList.ChildCount - 1);
            DebugTools.Assert(control.Index == i);
            _window.PrototypeList.RemoveChild(control);
        }

        for (var i = Math.Min(prevStart - 1, endIndex); i >= startIndex; i--)
        {
            InsertEntityButton(_shownEntities[i], true, i);
        }

        for (var i = Math.Max(prevEnd + 1, startIndex); i <= endIndex; i++)
        {
            InsertEntityButton(_shownEntities[i], false, i);
        }
    }

    private void InsertEntityButton(EntityPrototype prototype, bool insertFirst, int index)
    {
        if (_window == null || _window.Disposed)
            return;

        var button = _window.InsertEntityButton(prototype, insertFirst, index);
        button.ActualButton.OnToggled += OnEntityButtonToggled;
    }

    private void OnEntityButtonToggled(ButtonToggledEventArgs args)
    {
        if (_window == null || _window.Disposed)
            return;

        var item = (EntitySpawnButton)args.Button.Parent!;
        if (_window.SelectedButton == item)
        {
            _window.SelectedButton = null;
            _window.SelectedPrototype = null;
            _placement.Clear();
            return;
        }

        if (_window.SelectedButton != null)
        {
            _window.SelectedButton.ActualButton.Pressed = false;
        }

        _window.SelectedButton = null;
        _window.SelectedPrototype = null;

        var overrideMode = _placement.AllModeNames[_window.OverrideMenu.SelectedId];
        var newObjInfo = new PlacementInformation
        {
            PlacementOption = overrideMode != IPlacementManager.DefaultModeName ? overrideMode : item.Prototype.PlacementMode,
            EntityType = item.PrototypeID,
            Range = 2,
            IsTile = false
        };

        _placement.BeginPlacing(newObjInfo);

        _window.SelectedButton = item;
        _window.SelectedPrototype = item.Prototype;
    }
}
