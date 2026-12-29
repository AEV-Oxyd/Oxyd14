using System.Linq;
using System.Numerics;
using Content.Client.Mapping;
using Content.Client.UserInterface.Controls;
using Content.Shared.Maps;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Placement;
using Robust.Client.Placement.Modes;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers;
using Robust.Shared.Enums;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using static Content.Client.UserInterface.Controls.ContentButton;
using static Content.Client.UserInterface.Controls.ContentLineEdit;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Content-side replacement for the engine's <c>TileSpawningUIController</c>.
/// Uses <see cref="TilePreviewHelper"/> so decal-bordered Eris floors, <c>Lattice</c>, and
/// custom <see cref="ContentTileDefinition.EditorSprite"/> tiles display accurate preview icons
/// instead of transparent or flat base sprites.
/// </summary>
public sealed partial class OxydTileSpawningUIController : UIController
{
    private const float RowHeight = 34f;
    private const float GridTileSize = 54f;
    private const float GridGap = 4f;

    [Dependency] private IEntityManager _entities = default!;
    [Dependency] private IPlacementManager _placement = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceCache _resources = default!;
    [Dependency] private ITileDefinitionManager _tiles = default!;

    private OxydTileSpawnWindow? _window;
    private bool _init;
    private bool _placementLock;
    private bool _gridMode;
    private int? _currentTileType;
    private bool _mirrorableTile;
    private bool _mirroredTile;

    private readonly List<ITileDefinition> _shownTiles = new();
    private readonly Dictionary<string, IReadOnlyList<Texture>> _previewCache = new(StringComparer.Ordinal);
    private readonly List<Texture> _scratchTextures = new();

    public override void Initialize()
    {
        DebugTools.Assert(_init == false);
        _init = true;
        _placement.PlacementChanged += OnPlacementChanged;
        _placement.DirectionChanged += OnDirectionChanged;
        _placement.MirroredChanged += OnMirroredChanged;
        _prototypes.PrototypesReloaded += OnPrototypesReloaded;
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
            BuildTileList(_window.SearchBar.Text);
            _window.Open();
        }
    }

    public void CloseWindow()
    {
        if (_window is { IsOpen: true })
            _window.Close();
    }

    private void EnsureWindow()
    {
        if (_window is { Disposed: false })
            return;

        _window = UIManager.CreateWindow<OxydTileSpawnWindow>();
        _window.SearchBar.OnTextChanged += OnSearchChanged;
        _window.ClearButton.OnPressed += OnClearPressed;
        _window.GridToggleButton.OnToggled += OnGridToggled;
        _window.EraseButton.OnToggled += OnEraseToggled;
        _window.MirroredButton.OnToggled += OnMirroredToggled;

        ConfigureRecycler();
        UpdateDirectionLabel();
        UpdateMirroredButton();
        BuildTileList();
    }

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (!args.WasModified<ContentTileDefinition>())
            return;

        _previewCache.Clear();
        if (_window is { Disposed: false, IsOpen: true })
            BuildTileList(_window.SearchBar.Text);
    }

    private void OnSearchChanged(LineEditEventArgs args)
    {
        if (_window is { Disposed: false })
            _window.ClearButton.Disabled = string.IsNullOrEmpty(args.Text);

        BuildTileList(args.Text);
    }

    private void OnClearPressed(ButtonEventArgs args)
    {
        if (_window is not { Disposed: false })
            return;

        _window.SearchBar.Clear();
        _window.ClearButton.Disabled = true;
        BuildTileList();
    }

    private void OnGridToggled(ButtonToggledEventArgs args)
    {
        _gridMode = args.Pressed;
        if (_window is not { Disposed: false })
            return;

        _window.GridToggleButton.Text = _gridMode ? "List" : "Grid";
        ConfigureRecycler();
        _window.TileRecycler.SetItems(_shownTiles.Count, BindItem, resetScroll: false);
    }

    private void OnEraseToggled(ButtonToggledEventArgs args)
    {
        if (_placementLock)
            return;

        if (args.Pressed)
            StartTilePlacement(0);
        else
            StopTilePlacement();
    }

    private void OnMirroredToggled(ButtonToggledEventArgs args)
    {
        if (_window is not { Disposed: false } || _placementLock)
            return;

        if (_mirrorableTile)
        {
            _mirroredTile = !_mirroredTile;
            _placement.Mirrored = _mirroredTile;
        }

        _window.MirroredButton.Pressed = _mirroredTile;
    }

    private void OnPlacementChanged(object? sender, EventArgs e)
    {
        if (_window is not { Disposed: false } || _placementLock)
            return;

        if (_placement.CurrentPermission is { IsTile: true } perm)
        {
            _currentTileType = perm.TileType;
            _window.EraseButton.Pressed = perm.TileType == 0;
        }
        else
        {
            _currentTileType = null;
            _window.EraseButton.Pressed = false;
        }

        UpdateMirroredButton();
        _window.TileRecycler.RefreshVisible();
    }

    private void OnDirectionChanged(object? sender, EventArgs e)
    {
        UpdateDirectionLabel();
    }

    private void OnMirroredChanged(object? sender, EventArgs e)
    {
        UpdateMirroredButton();
    }

    private void UpdateDirectionLabel()
    {
        if (_window is { Disposed: false })
            _window.RotationLabel.Text = _placement.Direction.ToString();
    }

    private void UpdateMirroredButton()
    {
        if (_window is not { Disposed: false })
            return;

        if (_placement.CurrentPermission is { IsTile: true } perm)
        {
            _mirrorableTile = _tiles[perm.TileType].AllowRotationMirror;
            _window.MirroredButton.Disabled = !_mirrorableTile;
            _window.RotationLabel.FontColorOverride = _mirrorableTile ? Color.White : Color.Gray;
        }
        else
        {
            _mirrorableTile = false;
            _window.MirroredButton.Disabled = true;
            _window.RotationLabel.FontColorOverride = Color.Gray;
        }

        _mirroredTile = _placement.Mirrored;
        _window.MirroredButton.Pressed = _mirroredTile;
    }

    private void StartTilePlacement(int tileType)
    {
        if (_window is not { Disposed: false })
            return;

        var info = new PlacementInformation
        {
            PlacementOption = nameof(AlignTileAny),
            TileType = tileType,
            Range = 400,
            IsTile = true,
        };

        _currentTileType = tileType;
        _placementLock = true;
        _placement.BeginPlacing(info);
        _window.EraseButton.Pressed = tileType == 0;
        _placementLock = false;

        UpdateMirroredButton();
        _window.TileRecycler.RefreshVisible();
    }

    private void StopTilePlacement()
    {
        if (_currentTileType == null)
            return;

        _currentTileType = null;
        _placementLock = true;
        _placement.Clear();
        if (_window is { Disposed: false })
            _window.EraseButton.Pressed = false;
        _placementLock = false;

        UpdateMirroredButton();
        if (_window is { Disposed: false })
            _window.TileRecycler.RefreshVisible();
    }

    private void ConfigureRecycler()
    {
        if (_window is not { Disposed: false })
            return;

        _window.TileRecycler.ClearPool();
        if (_gridMode)
        {
            _window.TileRecycler.MinColumnWidth = GridTileSize;
            _window.TileRecycler.ItemHeight = GridTileSize;
            _window.TileRecycler.ColumnSeparation = GridGap;
            _window.TileRecycler.Separation = GridGap;
        }
        else
        {
            _window.TileRecycler.MinColumnWidth = null;
            _window.TileRecycler.ItemHeight = RowHeight;
            _window.TileRecycler.ColumnSeparation = 0f;
            _window.TileRecycler.Separation = 2f;
        }
    }

    private void BuildTileList(string? search = null)
    {
        if (_window is not { Disposed: false })
            return;

        var query = search?.Trim() ?? string.Empty;
        IEnumerable<ITileDefinition> defs = _tiles.Where(d => !d.EditorHidden);

        if (!string.IsNullOrEmpty(query))
        {
            defs = defs.Where(d =>
                Loc.GetString(d.Name).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.ID.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        _shownTiles.Clear();
        _shownTiles.AddRange(defs.OrderBy(d => Loc.GetString(d.Name), StringComparer.OrdinalIgnoreCase));

        _window.TileRecycler.SetItems(_shownTiles.Count, BindItem, resetScroll: true);
        _window.ResultCountLabel.Text = _shownTiles.Count == 1
            ? "1 tile"
            : $"{_shownTiles.Count} tiles";
    }

    private Control BindItem(int index, Control? recycled)
    {
        var def = _shownTiles[index];
        var textures = GetTilePreviewTextures(def);
        var selected = _currentTileType == def.TileId;
        var displayName = Loc.GetString(def.Name);

        if (_gridMode)
        {
            if (recycled is not TileGridCell cell)
            {
                cell = new TileGridCell();
                cell.OnClicked += OnTileClicked;
            }

            cell.Bind(def, displayName, textures, selected);
            return cell;
        }

        if (recycled is not TileListRow row)
        {
            row = new TileListRow();
            row.OnClicked += OnTileClicked;
        }

        row.Bind(def, displayName, textures, selected);
        return row;
    }

    private void OnTileClicked(ITileDefinition def)
    {
        if (_currentTileType == def.TileId)
            StopTilePlacement();
        else
            StartTilePlacement(def.TileId);
    }

    private IReadOnlyList<Texture> GetTilePreviewTextures(ITileDefinition def)
    {
        if (_previewCache.TryGetValue(def.ID, out var cached))
            return cached;

        _scratchTextures.Clear();

        if (def is ContentTileDefinition contentTile)
        {
            var spriteSystem = _entities.System<SpriteSystem>();
            TilePreviewHelper.PopulatePreviewTextures(contentTile, _resources, spriteSystem, _scratchTextures);
        }
        else if (def.Sprite is { } spritePath &&
                 _resources.TryGetResource<TextureResource>(spritePath, out var texRes))
        {
            var raw = texRes.Texture;
            if (def.Variants > 1 && raw.Width >= def.Variants)
            {
                var w = raw.Width / def.Variants;
                if (w > 0 && w < raw.Width)
                    _scratchTextures.Add(new AtlasTexture(raw, UIBox2.FromDimensions(Vector2.Zero, new Vector2(w, raw.Height))));
                else
                    _scratchTextures.Add(raw);
            }
            else
            {
                _scratchTextures.Add(raw);
            }
        }

        var result = _scratchTextures.Count > 0 ? _scratchTextures.ToArray() : Array.Empty<Texture>();
        _previewCache[def.ID] = result;
        return result;
    }

    private sealed class TileListRow : ContentControl
    {
        private static readonly StyleBoxFlat StyleNormal = new()
        {
            BackgroundColor = Color.FromHex("#22252C"),
            BorderColor = Color.FromHex("#333844"),
            BorderThickness = new Thickness(1),
        };

        private static readonly StyleBoxFlat StyleHover = new()
        {
            BackgroundColor = Color.FromHex("#2A3544"),
            BorderColor = Color.FromHex("#00B8DE"),
            BorderThickness = new Thickness(1),
        };

        private static readonly StyleBoxFlat StyleSelected = new()
        {
            BackgroundColor = Color.FromHex("#00D4FF38"),
            BorderColor = Color.FromHex("#00D4FF"),
            BorderThickness = new Thickness(1),
        };

        private readonly ContentPanelContainer _bg;
        private readonly ContentLayeredTextureRect _icon;
        private readonly ContentLabel _label;
        private ITileDefinition? _def;
        private bool _hovered;
        private bool _selected;

        public event Action<ITileDefinition>? OnClicked;

        public TileListRow()
        {
            HorizontalExpand = true;
            VerticalExpand = true;
            MouseFilter = MouseFilterMode.Stop;
            TooltipDelay = 0.2f;

            _bg = new ContentPanelContainer
            {
                HorizontalExpand = true,
                VerticalExpand = true,
                MouseFilter = MouseFilterMode.Ignore,
                PanelOverride = StyleNormal,
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                SeparationOverride = 6,
                Margin = new Thickness(6, 2),
                HorizontalExpand = true,
                VerticalExpand = true,
                MouseFilter = MouseFilterMode.Ignore,
            };

            _icon = new ContentLayeredTextureRect
            {
                DisplaySize = new Vector2(26, 26),
                MinSize = new Vector2(26, 26),
                MaxSize = new Vector2(26, 26),
                VerticalAlignment = VAlignment.Center,
            };

            _label = new ContentLabel
            {
                WordWrap = false,
                ClipText = true,
                Selectable = false,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                MouseFilter = MouseFilterMode.Ignore,
            };

            row.AddChild(_icon);
            row.AddChild(_label);
            _bg.AddChild(row);
            AddChild(_bg);
        }

        public void Bind(ITileDefinition def, string displayName, IReadOnlyList<Texture> textures, bool selected)
        {
            _def = def;
            _selected = selected;
            _label.Text = $"{displayName} ({def.ID})";
            ToolTip = $"{displayName}\n{def.ID}";

            if (textures.Count > 0)
            {
                _icon.Visible = true;
                _icon.SetTextures(textures);
            }
            else
            {
                _icon.Visible = false;
                _icon.ClearTextures();
            }

            UpdateVisuals();
        }

        protected override void MouseEntered()
        {
            base.MouseEntered();
            _hovered = true;
            UpdateVisuals();
        }

        protected override void MouseExited()
        {
            base.MouseExited();
            _hovered = false;
            UpdateVisuals();
        }

        protected override void KeyBindDown(GUIBoundKeyEventArgs args)
        {
            base.KeyBindDown(args);
            if (args.Handled || args.Function != EngineKeyFunctions.UIClick || _def == null)
                return;

            UserInterfaceManager.ClickSound();
            OnClicked?.Invoke(_def);
            args.Handle();
        }

        private void UpdateVisuals()
        {
            _bg.PanelOverride = _selected ? StyleSelected : (_hovered ? StyleHover : StyleNormal);
            _label.FontColorOverride = _selected ? Color.White : (_hovered ? Color.FromHex("#E0F7FA") : Color.FromHex("#D0D8E2"));
        }
    }

    private sealed class TileGridCell : ContentControl
    {
        private static readonly StyleBoxFlat StyleNormal = new()
        {
            BackgroundColor = Color.FromHex("#22252C"),
            BorderColor = Color.FromHex("#333844"),
            BorderThickness = new Thickness(1),
        };

        private static readonly StyleBoxFlat StyleHover = new()
        {
            BackgroundColor = Color.FromHex("#2A3544"),
            BorderColor = Color.FromHex("#00B8DE"),
            BorderThickness = new Thickness(1),
        };

        private static readonly StyleBoxFlat StyleSelected = new()
        {
            BackgroundColor = Color.FromHex("#00D4FF38"),
            BorderColor = Color.FromHex("#00D4FF"),
            BorderThickness = new Thickness(2),
        };

        private readonly ContentPanelContainer _bg;
        private readonly ContentLayeredTextureRect _icon;
        private readonly ContentLabel _fallback;
        private ITileDefinition? _def;
        private bool _hovered;
        private bool _selected;

        public event Action<ITileDefinition>? OnClicked;

        public TileGridCell()
        {
            HorizontalExpand = true;
            VerticalExpand = true;
            MouseFilter = MouseFilterMode.Stop;
            TooltipDelay = 0.2f;

            _bg = new ContentPanelContainer
            {
                HorizontalExpand = true,
                VerticalExpand = true,
                MouseFilter = MouseFilterMode.Ignore,
                PanelOverride = StyleNormal,
            };

            var center = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                VerticalExpand = true,
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                Margin = new Thickness(3),
                MouseFilter = MouseFilterMode.Ignore,
            };

            _icon = new ContentLayeredTextureRect
            {
                DisplaySize = new Vector2(40, 40),
                MinSize = new Vector2(40, 40),
                MaxSize = new Vector2(40, 40),
            };

            _fallback = new ContentLabel
            {
                WordWrap = true,
                ClipText = true,
                Selectable = false,
                HorizontalExpand = true,
                VerticalExpand = true,
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#A8C4D8"),
                MouseFilter = MouseFilterMode.Ignore,
                Visible = false,
            };

            center.AddChild(_icon);
            center.AddChild(_fallback);
            _bg.AddChild(center);
            AddChild(_bg);
        }

        public void Bind(ITileDefinition def, string displayName, IReadOnlyList<Texture> textures, bool selected)
        {
            _def = def;
            _selected = selected;
            ToolTip = $"{displayName}\n{def.ID}";

            if (textures.Count > 0)
            {
                _icon.Visible = true;
                _icon.SetTextures(textures);
                _fallback.Visible = false;
            }
            else
            {
                _icon.Visible = false;
                _icon.ClearTextures();
                _fallback.Text = displayName;
                _fallback.Visible = true;
            }

            UpdateVisuals();
        }

        protected override void MouseEntered()
        {
            base.MouseEntered();
            _hovered = true;
            UpdateVisuals();
        }

        protected override void MouseExited()
        {
            base.MouseExited();
            _hovered = false;
            UpdateVisuals();
        }

        protected override void KeyBindDown(GUIBoundKeyEventArgs args)
        {
            base.KeyBindDown(args);
            if (args.Handled || args.Function != EngineKeyFunctions.UIClick || _def == null)
                return;

            UserInterfaceManager.ClickSound();
            OnClicked?.Invoke(_def);
            args.Handle();
        }

        private void UpdateVisuals()
        {
            _bg.PanelOverride = _selected ? StyleSelected : (_hovered ? StyleHover : StyleNormal);
        }
    }
}
