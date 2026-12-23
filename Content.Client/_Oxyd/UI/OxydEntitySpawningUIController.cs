using System.Linq;
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Armour;
using Content.Shared._Oxyd.Damage;
using Content.Shared.CCVar;
using Content.Shared.Tag;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Placement;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers;
using Robust.Client.UserInterface.Controls;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using static Content.Client.UserInterface.Controls.ContentButton;
using static Content.Client.UserInterface.Controls.ContentLineEdit;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Content-side replacement for the engine's <c>EntitySpawningUIController</c>.
/// Uses <see cref="Content.Client.UserInterface.Controls.ContentRecyclerView"/> for
/// uncapped virtualized scrolling, ranked search, multi-category &amp; tag filtering
/// (persisted via client CVars), icon-only box view with name fallback for missing RSIs,
/// and a structured inspector showing Tags, OxydHealth, and OxydArmour.
/// </summary>
public sealed partial class OxydEntitySpawningUIController : UIController
{
    public const string OxydCategoryId = "Oxyd";
    private const int DefaultNameFontSize = 12;
    private const int MinNameFontSize = 6; // Half of default size

    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IPlacementManager _placement = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IComponentFactory _compFactory = default!;
    [Dependency] private IResourceCache _resourceCache = default!;

    private OxydEntitySpawnWindow? _window;
    private readonly List<EntityPrototype> _shownEntities = new();
    private readonly HashSet<string> _selectedCategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ContentCheckBox> _categoryCheckBoxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _tagCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _hasSpriteCache = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Font> _scaledFontCache = new();
    private bool _iconView;
    private bool _compactMode;
    private bool _compactInspectorOpen;
    private bool _init;

    private static readonly StyleBoxFlat SquareTileNormal = new()
    {
        BackgroundColor = Color.FromHex("#26282E"),
        BorderColor = Color.FromHex("#3E414A"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat SquareTileHover = new()
    {
        BackgroundColor = Color.FromHex("#32353D"),
        BorderColor = Color.FromHex("#5A5E6A"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat SquareTilePressed = new()
    {
        BackgroundColor = Color.FromHex("#3E424D"),
        BorderColor = Color.FromHex("#7A8090"),
        BorderThickness = new Thickness(1),
    };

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
            _window.OpenCentered();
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

        _window = UIManager.CreateWindow<OxydEntitySpawnWindow>();

        LoadSavedFilters();
        BuildCategoryCheckBoxes();

        _window.ViewToggleButton.Pressed = _iconView;
        _window.CompactToggleButton.Pressed = _compactMode;
        _window.InspectorToggleButton.Pressed = _compactInspectorOpen;
        ConfigureRecyclerForViewMode();

        _window.OnClose += WindowClosed;
        _window.ReplaceButton.Pressed = _placement.Replacement;
        _window.ReplaceButton.OnToggled += OnEntityReplaceToggled;
        _window.EraseButton.Pressed = _placement.Eraser;
        _window.EraseButton.OnToggled += OnEntityEraseToggled;
        _window.OverrideMenu.OnSelected += OnEntityOverrideSelected;
        ApplySavedOverrideMode();

        _window.SearchBar.OnTextChanged += OnEntitySearchChanged;
        _window.ClearButton.OnPressed += OnEntityClearPressed;
        _window.FilterToggleButton.OnToggled += OnFilterPanelToggled;
        _window.ViewToggleButton.OnToggled += OnViewModeToggled;
        _window.CompactToggleButton.OnToggled += OnCompactModeToggled;
        _window.InspectorToggleButton.OnToggled += OnInspectorToggled;
        _window.TagFilterEdit.OnTextChanged += _ =>
        {
            UpdateFilterButtonLabel();
            BuildEntityList(_window.SearchBar.Text);
        };
        _window.SaveFilterButton.OnPressed += _ => SaveFilters(showFeedback: true);
        _window.ClearFiltersButton.OnPressed += _ => ResetFilters();

        UpdateFilterButtonLabel();
        BuildEntityList();
    }

    private void LoadSavedFilters()
    {
        _selectedCategories.Clear();
        var savedCats = _cfg.GetCVar(CCVars.OxydEntityMenuCategories);
        if (!string.IsNullOrWhiteSpace(savedCats))
        {
            foreach (var part in savedCats.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                _selectedCategories.Add(part);
            }
        }

        if (_window != null)
            _window.TagFilterEdit.Text = _cfg.GetCVar(CCVars.OxydEntityMenuTags);

        _iconView = _cfg.GetCVar(CCVars.OxydEntityMenuIconView);
        _compactMode = _cfg.GetCVar(CCVars.OxydEntityMenuCompactMode);
    }

    private void SaveFilters(bool showFeedback)
    {
        var catsCsv = string.Join(",", _selectedCategories.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
        var tagsCsv = _window?.TagFilterEdit.Text.Trim() ?? "";

        _cfg.SetCVar(CCVars.OxydEntityMenuCategories, catsCsv);
        _cfg.SetCVar(CCVars.OxydEntityMenuTags, tagsCsv);
        _cfg.SetCVar(CCVars.OxydEntityMenuIconView, _iconView);
        _cfg.SetCVar(CCVars.OxydEntityMenuCompactMode, _compactMode);
        _cfg.SaveToFile();

        if (showFeedback && _window != null)
            _window.SaveStatusLabel.Text = "Filter saved";
    }

    private void ResetFilters()
    {
        _selectedCategories.Clear();
        foreach (var cb in _categoryCheckBoxes.Values)
            cb.Pressed = false;

        if (_window != null)
        {
            _window.TagFilterEdit.Clear();
            _window.SaveStatusLabel.Text = "Filters reset";
        }

        SaveFilters(showFeedback: false);
        UpdateFilterButtonLabel();
        BuildEntityList(_window?.SearchBar.Text);
    }

    private void BuildCategoryCheckBoxes()
    {
        if (_window == null)
            return;

        _window.CategoryChecksContainer.RemoveAllChildren();
        _categoryCheckBoxes.Clear();

        var allCats = new List<string> { OxydCategoryId };
        allCats.AddRange(_prototypes.EnumeratePrototypes<EntityCategoryPrototype>()
            .Select(c => c.ID)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase));

        foreach (var catId in allCats)
        {
            var cb = new ContentCheckBox
            {
                Text = catId,
                Pressed = _selectedCategories.Contains(catId),
                HorizontalExpand = true,
            };
            var captured = catId;
            cb.OnPressed += _ =>
            {
                if (cb.Pressed)
                    _selectedCategories.Add(captured);
                else
                    _selectedCategories.Remove(captured);

                UpdateFilterButtonLabel();
                if (_window != null)
                {
                    _window.SaveStatusLabel.Text = "";
                    BuildEntityList(_window.SearchBar.Text);
                }
            };

            _categoryCheckBoxes[catId] = cb;
            _window.CategoryChecksContainer.AddChild(cb);
        }
    }

    private void UpdateFilterButtonLabel()
    {
        if (_window == null)
            return;

        var activeCount = _selectedCategories.Count + ParseTagFilter(_window.TagFilterEdit.Text).Count;
        var baseLabel = _compactMode ? "Filt" : "Filters";
        _window.FilterToggleButton.Text = activeCount > 0 ? $"{baseLabel} ({activeCount})" : baseLabel;
    }

    private void OnFilterPanelToggled(ButtonToggledEventArgs args)
    {
        if (_window == null)
            return;

        _window.FilterPanel.Visible = args.Pressed;
    }

    private void OnViewModeToggled(ButtonToggledEventArgs args)
    {
        _iconView = args.Pressed;
        ConfigureRecyclerForViewMode();
        SaveFilters(showFeedback: false);
        // Reset recycler pool by rebinding fresh items for the new view layout.
        _window?.EntityRecycler.SetItems(0, (_, _) => new Control());
        BuildEntityList(_window?.SearchBar.Text);
    }

    private void OnCompactModeToggled(ButtonToggledEventArgs args)
    {
        _compactMode = args.Pressed;
        ConfigureRecyclerForViewMode();
        SaveFilters(showFeedback: false);
        _window?.EntityRecycler.SetItems(0, (_, _) => new Control());
        BuildEntityList(_window?.SearchBar.Text);
    }

    private void OnInspectorToggled(ButtonToggledEventArgs args)
    {
        _compactInspectorOpen = args.Pressed;
        ConfigureRecyclerForViewMode();
    }

    private void ConfigureRecyclerForViewMode()
    {
        if (_window == null)
            return;

        var recycler = _window.EntityRecycler;
        if (_iconView)
        {
            var tileSize = _compactMode ? 44f : 64f;
            var sep = _compactMode ? 2f : 4f;
            recycler.MinColumnWidth = tileSize;
            recycler.ItemHeight = tileSize;
            recycler.ColumnSeparation = sep;
            recycler.Separation = sep;
        }
        else
        {
            recycler.MinColumnWidth = null;
            recycler.ItemHeight = _compactMode ? 26f : 50f;
            recycler.Separation = _compactMode ? 1f : 2f;
        }

        _window.ClearButton.Visible = !_compactMode;
        _window.PlacementRow.Visible = !_compactMode;
        _window.InspectorToggleButton.Visible = _compactMode;
        if (_compactMode)
        {
            _window.InspectorPanel.Visible = _compactInspectorOpen;
            _window.MinSize = _compactInspectorOpen ? new Vector2(720, 420) : new Vector2(440, 420);
            _window.SetSize = _compactInspectorOpen ? new Vector2(780, 580) : new Vector2(480, 580);
            _window.ViewToggleButton.Text = _iconView ? "List" : "Grid";
            _window.CompactToggleButton.Text = "Full";
            _window.InspectorToggleButton.Text = "Info";
        }
        else
        {
            _window.InspectorPanel.Visible = true;
            _window.MinSize = new Vector2(880, 580);
            _window.SetSize = new Vector2(1060, 700);
            _window.ViewToggleButton.Text = _iconView ? "List View" : "Icon View";
            _window.CompactToggleButton.Text = "Compact";
            _window.InspectorToggleButton.Text = "Inspector";
        }

        UpdateFilterButtonLabel();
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

        _window.OverrideMenu.SetSelected(_placement.AllModeNames[mode], notify: false);
    }

    private void WindowClosed()
    {
        if (_window == null || _window.Disposed)
            return;

        _window.SelectedPrototype = null;
        _placement.Clear();
    }

    private void ClearSelection(object? sender, EventArgs e)
    {
        if (_window == null || _window.Disposed)
            return;

        _window.EraseButton.Pressed = false;
        _window.OverrideMenu.Disabled = false;
    }

    private void OnEntityOverrideSelected(string modeName)
    {
        if (_window == null || _window.Disposed)
            return;

        var modeIdx = Array.IndexOf(_placement.AllModeNames, modeName);
        if (modeIdx < 0)
            modeIdx = 0;

        _cfg.SetCVar(CVars.EntitySpawnOverrideMode, modeIdx);
        _cfg.SaveToFile();

        if (_placement.CurrentMode != null)
        {
            var newObjInfo = new PlacementInformation
            {
                PlacementOption = _placement.AllModeNames[modeIdx],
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

    private static List<string> ParseTagFilter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new List<string>();

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private HashSet<string> GetPrototypeTags(EntityPrototype prototype)
    {
        if (_tagCache.TryGetValue(prototype.ID, out var cached))
            return cached;

        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (prototype.TryGetComponent<TagComponent>(out var tagComp, _compFactory))
        {
            foreach (var tag in tagComp.Tags)
                tags.Add(tag.Id);
        }

        _tagCache[prototype.ID] = tags;
        return tags;
    }

    private bool HasValidSprite(EntityPrototype prototype)
    {
        if (_hasSpriteCache.TryGetValue(prototype.ID, out var cached))
            return cached;

        var hasSprite = false;
        if (prototype.TryGetComponent<SpriteComponent>(out var sprite, _compFactory))
        {
            if (sprite.BaseRSI != null)
            {
                foreach (var layer in sprite.AllLayers)
                {
                    if (layer.RsiState.IsValid)
                    {
                        hasSprite = true;
                        break;
                    }
                }
            }

            if (!hasSprite)
            {
                foreach (var layer in sprite.AllLayers)
                {
                    if (layer.Texture != null || (layer.ActualRsi != null && layer.RsiState.IsValid))
                    {
                        hasSprite = true;
                        break;
                    }
                }
            }
        }

        _hasSpriteCache[prototype.ID] = hasSprite;
        return hasSprite;
    }

    private bool MatchesSelectedCategories(EntityPrototype prototype)
    {
        if (_selectedCategories.Count == 0)
            return true;

        foreach (var cat in _selectedCategories)
        {
            if (string.Equals(cat, OxydCategoryId, StringComparison.OrdinalIgnoreCase))
            {
                if (prototype.ID.StartsWith(OxydCategoryId, StringComparison.OrdinalIgnoreCase))
                    return true;
                continue;
            }

            if (prototype.Categories.Any(c => string.Equals(c.ID, cat, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    private void BuildEntityList(string? searchStr = null)
    {
        if (_window == null || _window.Disposed)
            return;

        _shownEntities.Clear();

        var rawSearch = searchStr?.Trim() ?? "";
        var requiredTags = ParseTagFilter(_window.TagFilterEdit.Text);

        var textSearch = rawSearch;
        if (rawSearch.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
        {
            var inlineTag = rawSearch[4..].Trim();
            if (!string.IsNullOrEmpty(inlineTag))
                requiredTags.Add(inlineTag);
            textSearch = "";
        }

        var ranked = new List<(EntityPrototype Prototype, int Rank)>();

        foreach (var prototype in _prototypes.EnumeratePrototypes<EntityPrototype>())
        {
            if (prototype.Abstract || prototype.HideSpawnMenu)
                continue;

            if (!MatchesSelectedCategories(prototype))
                continue;

            if (requiredTags.Count > 0)
            {
                var protoTags = GetPrototypeTags(prototype);
                var allMatched = true;
                foreach (var req in requiredTags)
                {
                    if (!protoTags.Any(t => t.Contains(req, StringComparison.OrdinalIgnoreCase)))
                    {
                        allMatched = false;
                        break;
                    }
                }

                if (!allMatched)
                    continue;
            }

            if (!string.IsNullOrEmpty(textSearch))
            {
                var rank = GetSearchMatchRank(prototype, textSearch);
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
            _shownEntities.Add(ranked[i].Prototype);

        _window.EntityRecycler.SetItems(_shownEntities.Count, BindEntityItem, resetScroll: true);
        _window.ResultCountLabel.Text = $"{_shownEntities.Count} entities";
    }

    private Control BindEntityItem(int index, Control? recycled)
    {
        var proto = _shownEntities[index];
        return _iconView
            ? BindIconTile(proto, recycled as IconTile)
            : BindListRow(proto, recycled as ListRow);
    }

    private Control BindListRow(EntityPrototype proto, ListRow? row)
    {
        if (row == null)
        {
            row = new ListRow();
            row.OnPressed += _ =>
            {
                if (row.Prototype != null)
                    SelectPrototype(row.Prototype);
            };
        }

        row.ApplyCompactMode(_compactMode);

        var displayName = string.IsNullOrEmpty(proto.Name) ? proto.ID : proto.Name;
        if (!string.IsNullOrWhiteSpace(proto.EditorSuffix))
            displayName += $" [{proto.EditorSuffix}]";

        row.Prototype = proto;
        row.Pressed = _window?.SelectedPrototype?.ID == proto.ID;
        row.UpdateSquareStyle();
        row.TooltipDelay = 0.25f;
        row.ToolTip = string.IsNullOrWhiteSpace(proto.Description)
            ? $"{displayName}\n{proto.ID}"
            : $"{displayName}\n{proto.ID}\n{proto.Description}";
        row.NameLabel.Text = displayName;
        row.IdLabel.Text = proto.ID;

        var hasSprite = HasValidSprite(proto);
        row.Icon.Visible = hasSprite;
        if (hasSprite)
            row.Icon.SetPrototype(proto.ID);

        return row;
    }

    private Control BindIconTile(EntityPrototype proto, IconTile? tile)
    {
        if (tile == null)
        {
            tile = new IconTile();
            tile.OnPressed += _ =>
            {
                if (tile.Prototype != null)
                    SelectPrototype(tile.Prototype);
            };
        }

        tile.ApplyCompactMode(_compactMode);

        var displayName = string.IsNullOrEmpty(proto.Name) ? proto.ID : proto.Name;

        tile.Prototype = proto;
        tile.Pressed = _window?.SelectedPrototype?.ID == proto.ID;
        tile.UpdateSquareStyle();
        tile.TooltipDelay = 0.25f;
        tile.ToolTip = string.IsNullOrWhiteSpace(proto.Description)
            ? $"{displayName}\n{proto.ID}"
            : $"{displayName}\n{proto.ID}\n{proto.Description}";

        var hasSprite = HasValidSprite(proto);
        tile.Icon.Visible = hasSprite;
        tile.FallbackLabel.Visible = !hasSprite;
        if (hasSprite)
        {
            tile.Icon.SetPrototype(proto.ID);
        }
        else
        {
            var maxW = _compactMode ? 40f : 60f;
            var maxH = _compactMode ? 40f : 60f;
            var defaultSize = _compactMode ? 10 : DefaultNameFontSize;
            var minSize = _compactMode ? 6 : MinNameFontSize;
            tile.FallbackLabel.Text = FitWrappedText(displayName, maxW, maxH, 3, defaultSize, minSize, out var fittedFont);
            tile.FallbackLabel.FontOverride = fittedFont;
        }

        return tile;
    }

    private void SelectPrototype(EntityPrototype proto)
    {
        if (_window == null || _window.Disposed)
            return;

        _window.SelectedPrototype = proto;
        _window.EntityRecycler.RefreshVisible();
        UpdateInspector(proto);

        var overrideMode = _window.OverrideMenu.SelectedKey;
        var newObjInfo = new PlacementInformation
        {
            PlacementOption = !string.IsNullOrEmpty(overrideMode) && overrideMode != IPlacementManager.DefaultModeName
                ? overrideMode
                : proto.PlacementMode,
            EntityType = proto.ID,
            Range = 2,
            IsTile = false
        };
        _placement.BeginPlacing(newObjInfo);
    }

    private void UpdateInspector(EntityPrototype proto)
    {
        if (_window == null)
            return;

        var displayName = string.IsNullOrEmpty(proto.Name) ? proto.ID : proto.Name;
        _window.InspectorEmptyLabel.Visible = false;
        _window.InspectorDetails.Visible = true;

        var nameMsg = new FormattedMessage();
        nameMsg.AddMarkupOrThrow($"[bold]{FormattedMessage.EscapeText(displayName)}[/bold]");
        _window.InspectorName.SetMessage(nameMsg);

        var idMsg = new FormattedMessage();
        idMsg.AddMarkupOrThrow($"[color=#A0A5B0]{FormattedMessage.EscapeText(proto.ID)}[/color]");
        _window.InspectorId.SetMessage(idMsg);

        var hasSprite = HasValidSprite(proto);
        _window.InspectorIcon.Visible = hasSprite;
        _window.InspectorIconFallback.Visible = !hasSprite;
        if (hasSprite)
        {
            _window.InspectorIcon.SetPrototype(proto.ID);
        }
        else
        {
            _window.InspectorIconFallback.WordWrap = true;
            _window.InspectorIconFallback.Text = FitWrappedText(displayName, 54f, 54f, 3, DefaultNameFontSize, MinNameFontSize, out var fittedFont);
            _window.InspectorIconFallback.FontOverride = fittedFont;
        }

        var sections = _window.InspectorSections;
        sections.RemoveAllChildren();

        if (!string.IsNullOrWhiteSpace(proto.EditorSuffix))
            AddInspectorSection(sections, "Suffix", [proto.EditorSuffix]);

        if (!string.IsNullOrWhiteSpace(proto.Description))
            AddInspectorSection(sections, "Description", [proto.Description]);

        if (proto.Categories.Count > 0)
            AddInspectorSection(sections, "Categories", proto.Categories.Select(c => c.ID).OrderBy(c => c));

        // Display each tag individually as its own item in a vertical list
        var tags = GetPrototypeTags(proto).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        AddTagsListSection(sections, tags);

        // OxydHealth (OxydMobThresholdsComponent & OxydDamageableComponent)
        if (proto.TryGetComponent<OxydMobThresholdsComponent>(out var thresholds, _compFactory))
        {
            var lines = new List<string>();
            foreach (var (val, state) in thresholds.Thresholds.OrderBy(k => k.Key))
                lines.Add($"{state}: {val}");
            lines.Add($"Allow Revives: {thresholds.AllowRevives}");
            if (thresholds.LimbDeadThresholds is { Count: > 0 })
            {
                foreach (var (limb, val) in thresholds.LimbDeadThresholds)
                    lines.Add($"Lethal ({limb}): {val}");
            }
            AddInspectorSection(sections, "OxydHealth (Thresholds)", lines);
        }

        if (proto.TryGetComponent<OxydDamageableComponent>(out var dmg, _compFactory))
        {
            AddInspectorSection(sections, "OxydHealth (Damageable)", [
                $"Uses Limbs: {dmg.UsesLimbs}",
                $"Fallback Limb: {dmg.FallbackLimb}",
                $"Valid Limbs: {dmg.ValidLimbs}",
                $"Allowed Damage: {dmg.AllowedDamageTypes}",
            ]);
        }

        // OxydArmour
        if (proto.TryGetComponent<OxydArmourComponent>(out var armour, _compFactory))
        {
            var lines = new List<string> { $"MaxHealth: {armour.MaxHealth}" };
            if (armour.LayerPriority != 0)
                lines.Add($"LayerPriority: {armour.LayerPriority}");
            for (var i = 0; i < armour.Layers.Count; i++)
            {
                var layer = armour.Layers[i];
                lines.Add($"Layer {i + 1}: {layer.DegradationModel} ({layer.CoveredLimbs})");
                foreach (var (dtype, block) in layer.FlatBlocks)
                    lines.Add($"  {dtype}: {block}");
            }
            AddInspectorSection(sections, "OxydArmour", lines);
        }
    }

    private float MeasureTextWidth(Font font, string text, int fallbackFontSize)
    {
        var width = 0f;
        foreach (var ch in text)
        {
            if (font.TryGetCharMetrics(new System.Text.Rune(ch), 1f, out var metrics))
                width += metrics.Advance;
            else
                width += fallbackFontSize * 0.55f;
        }

        return width;
    }

    private List<string> WrapTextToWidth(Font font, string text, float maxWidth, int fallbackFontSize)
    {
        var lines = new List<string>();
        var current = new System.Text.StringBuilder();
        var currentWidth = 0f;
        var lastSpaceIdx = -1;
        var widthAtLastSpace = 0f;

        foreach (var ch in text)
        {
            if (ch == '\r')
                continue;

            if (ch == '\n')
            {
                lines.Add(current.ToString().TrimEnd());
                current.Clear();
                currentWidth = 0f;
                lastSpaceIdx = -1;
                widthAtLastSpace = 0f;
                continue;
            }

            var adv = font.TryGetCharMetrics(new System.Text.Rune(ch), 1f, out var metrics)
                ? metrics.Advance
                : fallbackFontSize * 0.55f;

            if (current.Length > 0 && currentWidth + adv > maxWidth)
            {
                if (lastSpaceIdx > 0)
                {
                    var full = current.ToString();
                    lines.Add(full[..lastSpaceIdx].TrimEnd());
                    var tail = full[lastSpaceIdx..].TrimStart();
                    current.Clear();
                    current.Append(tail);
                    currentWidth = MeasureTextWidth(font, tail, fallbackFontSize);
                    lastSpaceIdx = -1;
                    widthAtLastSpace = 0f;
                    if (ch == ' ')
                        continue;
                }
                else
                {
                    lines.Add(current.ToString());
                    current.Clear();
                    currentWidth = 0f;
                    lastSpaceIdx = -1;
                    widthAtLastSpace = 0f;
                    if (ch == ' ')
                        continue;
                }
            }

            current.Append(ch);
            currentWidth += adv;
            if (ch is ' ' or '_' or '-' or '/')
            {
                lastSpaceIdx = current.Length;
                widthAtLastSpace = currentWidth;
            }
        }

        if (current.Length > 0)
            lines.Add(current.ToString().TrimEnd());

        return lines;
    }

    private string FitWrappedText(
        string text,
        float maxWidth,
        float maxHeight,
        int maxLines,
        int defaultFontSize,
        int minFontSize,
        out Font font)
    {
        if (string.IsNullOrEmpty(text))
        {
            font = GetCachedFont(defaultFontSize);
            return text;
        }

        for (var size = defaultFontSize; size >= minFontSize; size--)
        {
            var candidate = GetCachedFont(size);
            var lines = WrapTextToWidth(candidate, text, maxWidth, size);
            var totalHeight = lines.Count <= 1
                ? candidate.GetHeight(1f)
                : (lines.Count - 1) * candidate.GetLineHeight(1f) + candidate.GetHeight(1f);

            if (lines.Count <= maxLines && totalHeight <= maxHeight)
            {
                font = candidate;
                return string.Join('\n', lines);
            }
        }

        font = GetCachedFont(minFontSize);
        var minLines = WrapTextToWidth(font, text, maxWidth, minFontSize);
        var allowedLines = Math.Max(1, Math.Min(maxLines, (int) MathF.Floor((maxHeight - font.GetHeight(1f)) / MathF.Max(1f, font.GetLineHeight(1f))) + 1));
        if (minLines.Count <= allowedLines)
            return string.Join('\n', minLines);

        var kept = minLines.Take(allowedLines).ToList();
        var lastLine = kept[^1];
        const string ellipsis = "..";
        var ellipsisWidth = MeasureTextWidth(font, ellipsis, minFontSize);
        while (lastLine.Length > 1 && MeasureTextWidth(font, lastLine, minFontSize) + ellipsisWidth > maxWidth)
            lastLine = lastLine[..^1];
        kept[^1] = lastLine.TrimEnd() + ellipsis;
        return string.Join('\n', kept);
    }

    private Font GetCachedFont(int size)
    {
        if (_scaledFontCache.TryGetValue(size, out var font))
            return font;

        var res = _resourceCache.GetResource<FontResource>("/Fonts/NotoSans/NotoSans-Regular.ttf");
        font = new VectorFont(res, size);
        _scaledFontCache[size] = font;
        return font;
    }

    private static void AddTagsListSection(ContentBoxContainer parent, List<string> tags)
    {
        var panel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#26282E"),
                BorderColor = Color.FromHex("#3E414A"),
                BorderThickness = new Thickness(1),
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6,
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
            }
        };

        var box = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 3,
            HorizontalExpand = true,
        };

        box.AddChild(new ContentLabel
        {
            Text = tags.Count > 0 ? $"Tags ({tags.Count})" : "Tags",
            StyleClasses = { "LabelHeading" },
            FontColorOverride = Color.FromHex("#D0D4DC"),
        });

        if (tags.Count == 0)
        {
            box.AddChild(new ContentLabel
            {
                Text = "None",
                FontColorOverride = Color.FromHex("#9297A3"),
            });
        }
        else
        {
            foreach (var tag in tags)
            {
                var item = new ContentPanelContainer
                {
                    HorizontalExpand = true,
                    PanelOverride = new StyleBoxFlat
                    {
                        BackgroundColor = Color.FromHex("#2E3038"),
                        BorderColor = Color.FromHex("#454852"),
                        BorderThickness = new Thickness(1),
                        ContentMarginTopOverride = 2,
                        ContentMarginBottomOverride = 2,
                        ContentMarginLeftOverride = 6,
                        ContentMarginRightOverride = 6,
                    }
                };
                item.AddChild(new ContentLabel
                {
                    Text = tag,
                    HorizontalExpand = true,
                });
                box.AddChild(item);
            }
        }

        panel.AddChild(box);
        parent.AddChild(panel);
    }

    private static void AddInspectorSection(ContentBoxContainer parent, string title, IEnumerable<string> lines)
    {
        var panel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#26282E"),
                BorderColor = Color.FromHex("#3E414A"),
                BorderThickness = new Thickness(1),
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6,
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
            }
        };

        var box = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 3,
            HorizontalExpand = true,
        };

        box.AddChild(new ContentLabel
        {
            Text = title,
            StyleClasses = { "LabelHeading" },
            FontColorOverride = Color.FromHex("#D0D4DC"),
        });

        foreach (var line in lines)
        {
            var rtl = new RichTextLabel
            {
                HorizontalExpand = true,
            };
            var msg = new FormattedMessage();
            msg.AddText(line);
            rtl.SetMessage(msg);
            box.AddChild(rtl);
        }

        panel.AddChild(box);
        parent.AddChild(panel);
    }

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

    private sealed class ListRow : ContentContainerButton
    {
        public EntityPrototype? Prototype;
        public readonly EntityPrototypeView Icon;
        public readonly ContentLabel NameLabel;
        public readonly ContentLabel IdLabel;
        private readonly ContentBoxContainer _row;
        private readonly ContentPanelContainer _bgPanel;
        private bool _compact;

        public ListRow()
        {
            ToggleMode = true;
            HorizontalExpand = true;
            RectClipContent = true;

            _bgPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                VerticalExpand = true,
                RectClipContent = true,
                MouseFilter = MouseFilterMode.Ignore,
                PanelOverride = SquareTileNormal,
            };

            _row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                SeparationOverride = 6,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                RectClipContent = true,
                MouseFilter = MouseFilterMode.Ignore,
                Margin = new Thickness(4, 2, 4, 2),
            };

            Icon = new EntityPrototypeView
            {
                MinSize = new Vector2(32, 32),
                MaxSize = new Vector2(32, 32),
                Scale = new Vector2(1, 1),
                MouseFilter = MouseFilterMode.Ignore,
            };

            var textCol = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                SeparationOverride = 1,
                RectClipContent = true,
                MouseFilter = MouseFilterMode.Ignore,
            };

            NameLabel = new ContentLabel
            {
                WordWrap = false,
                ClipText = true,
                HorizontalExpand = true,
                MouseFilter = MouseFilterMode.Ignore,
            };
            IdLabel = new ContentLabel
            {
                StyleClasses = { "LabelKeyText" },
                WordWrap = false,
                ClipText = true,
                HorizontalExpand = true,
                MouseFilter = MouseFilterMode.Ignore,
            };
            textCol.AddChild(NameLabel);
            textCol.AddChild(IdLabel);

            _row.AddChild(Icon);
            _row.AddChild(textCol);
            _bgPanel.AddChild(_row);
            AddChild(_bgPanel);
        }

        public void ApplyCompactMode(bool compact)
        {
            if (_compact == compact)
                return;

            _compact = compact;
            var iconSize = compact ? 20 : 32;
            Icon.MinSize = new Vector2(iconSize, iconSize);
            Icon.MaxSize = new Vector2(iconSize, iconSize);
            _row.Margin = compact ? new Thickness(3, 1, 3, 1) : new Thickness(4, 2, 4, 2);
            _row.SeparationOverride = compact ? 4 : 6;
            IdLabel.Visible = !compact;
        }

        public void UpdateSquareStyle()
        {
            // ContainerButton's base constructor triggers DrawModeChanged before _bgPanel is initialized.
            if (_bgPanel == null)
                return;

            _bgPanel.PanelOverride = DrawMode switch
            {
                DrawModeEnum.Pressed => SquareTilePressed,
                DrawModeEnum.Hover => SquareTileHover,
                _ => SquareTileNormal,
            };
        }

        protected override void DrawModeChanged()
        {
            base.DrawModeChanged();
            UpdateSquareStyle();
        }
    }

    private sealed class IconTile : ContentContainerButton
    {
        public EntityPrototype? Prototype;
        public readonly EntityPrototypeView Icon;
        public readonly ContentLabel FallbackLabel;
        private readonly ContentPanelContainer _bgPanel;
        private bool _compact;

        public IconTile()
        {
            ToggleMode = true;
            RectClipContent = true;

            _bgPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                VerticalExpand = true,
                RectClipContent = true,
                MouseFilter = MouseFilterMode.Ignore,
                PanelOverride = SquareTileNormal,
            };

            Icon = new EntityPrototypeView
            {
                MinSize = new Vector2(44, 44),
                MaxSize = new Vector2(44, 44),
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                MouseFilter = MouseFilterMode.Ignore,
            };

            FallbackLabel = new ContentLabel
            {
                Visible = false,
                WordWrap = true,
                ClipText = true,
                TextAlignment = HAlignment.Center,
                Margin = new Thickness(1),
                HorizontalAlignment = HAlignment.Stretch,
                VerticalAlignment = VAlignment.Center,
                MouseFilter = MouseFilterMode.Ignore,
            };

            _bgPanel.AddChild(Icon);
            _bgPanel.AddChild(FallbackLabel);
            AddChild(_bgPanel);
        }

        public void ApplyCompactMode(bool compact)
        {
            if (_compact == compact)
                return;

            _compact = compact;
            var iconSize = compact ? 32 : 44;
            Icon.MinSize = new Vector2(iconSize, iconSize);
            Icon.MaxSize = new Vector2(iconSize, iconSize);
            FallbackLabel.Margin = new Thickness(1);
        }

        public void UpdateSquareStyle()
        {
            // ContainerButton's base constructor triggers DrawModeChanged before _bgPanel is initialized.
            if (_bgPanel == null)
                return;

            _bgPanel.PanelOverride = DrawMode switch
            {
                DrawModeEnum.Pressed => SquareTilePressed,
                DrawModeEnum.Hover => SquareTileHover,
                _ => SquareTileNormal,
            };
        }

        protected override void DrawModeChanged()
        {
            base.DrawModeChanged();
            UpdateSquareStyle();
        }
    }
}
