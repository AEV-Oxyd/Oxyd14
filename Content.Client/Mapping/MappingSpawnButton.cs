using System.Numerics;
using Content.Client.Resources;
using Content.Client.UserInterface.Controls;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.Maths;

namespace Content.Client.Mapping;

/// <summary>
/// Lightweight entry describing a visible row in <see cref="MappingPrototypeList"/>.
/// When <see cref="TileStripItems"/> is non-empty, the row renders a horizontal strip of
/// sprite-only tiles for a category displayed in tile-mode.
/// </summary>
public sealed record MappingTreeEntry(
    MappingPrototype Prototype,
    int Depth,
    string PathKey,
    bool IsSearchResult,
    IReadOnlyList<MappingTreeEntry>? TileStripItems = null)
{
    public bool IsTileStrip => TileStripItems is { Count: > 0 };
    public bool HasChildren => !IsSearchResult && !IsTileStrip && Prototype.Children is { Count: > 0 };
}

public enum MappingCategoryDropZone : byte
{
    None = 0,
    Before = 1,
    Inside = 2,
    After = 3,
}

/// <summary>
/// Recycled row control for <see cref="MappingPrototypeList"/> built strictly from Content controls.
/// </summary>
public sealed class MappingSpawnButton : ContentControl
{
    private const float IndentPerLevel = 14f;
    private const string CollapsedIconPath = "/Textures/Interface/Nano/triangle_right.png";
    private const string ExpandedIconPath = "/Textures/Interface/Nano/inverted_triangle.svg.png";
    private const string RemoveIconPath = "/Textures/Interface/Nano/cross.svg.png";

    private static readonly StyleBoxFlat StyleNormal = new()
    {
        BackgroundColor = Color.FromHex("#151D28"),
        BorderColor = Color.FromHex("#243244"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat StyleCategory = new()
    {
        BackgroundColor = Color.FromHex("#192636"),
        BorderColor = Color.FromHex("#2E445C"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat StyleCategoryTileMode = new()
    {
        BackgroundColor = Color.FromHex("#182A38"),
        BorderColor = Color.FromHex("#3A6A82"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat StyleHover = new()
    {
        BackgroundColor = Color.FromHex("#1C2F44"),
        BorderColor = Color.FromHex("#00B8DE"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat StyleSelected = new()
    {
        BackgroundColor = Color.FromHex("#00D4FF38"),
        BorderColor = Color.FromHex("#00D4FF"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat StyleDropInside = new()
    {
        BackgroundColor = Color.FromHex("#FFD54F2E"),
        BorderColor = Color.FromHex("#FFD54F"),
        BorderThickness = new Thickness(2),
    };

    private static readonly StyleBoxFlat StyleDropBefore = new()
    {
        BackgroundColor = Color.FromHex("#1C2F44"),
        BorderColor = Color.FromHex("#00E5FF"),
        BorderThickness = new Thickness(1, 3, 1, 1),
    };

    private static readonly StyleBoxFlat StyleDropAfter = new()
    {
        BackgroundColor = Color.FromHex("#1C2F44"),
        BorderColor = Color.FromHex("#00E5FF"),
        BorderThickness = new Thickness(1, 1, 1, 3),
    };

    private static readonly StyleBoxFlat StyleDragging = new()
    {
        BackgroundColor = Color.FromHex("#0D1824AA"),
        BorderColor = Color.FromHex("#4FC3F7AA"),
        BorderThickness = new Thickness(1),
    };

    private readonly ContentPanelContainer _bgPanel;
    private readonly ContentControl _indentSpacer;
    private readonly ContentControl _collapsePlaceholder;
    private readonly TextureRect _collapseIcon;
    private readonly Texture? _collapsedTex;
    private readonly Texture? _expandedTex;

    private bool _hovered;
    private bool _selected;
    private bool _isCategory;
    private bool _isTileModeCategory;
    private bool _isDraggingSource;
    private MappingCategoryDropZone _dropZone;

    public MappingTreeEntry? Entry;
    public MappingPrototype? Prototype => Entry?.Prototype;

    public ContentButton CollapseButton { get; }
    public ContentLayeredTextureRect Texture { get; }
    public ContentLabel Label { get; }
    public ContentButton RemoveButton { get; }

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value)
                return;

            _selected = value;
            UpdateVisualState();
        }
    }

    public event Action<MappingSpawnButton>? OnRowClicked;
    public event Action<MappingSpawnButton>? OnCollapseToggled;
    public event Action<MappingSpawnButton>? OnRemoveClicked;
    public event Action<MappingSpawnButton, Vector2>? OnRowPointerDown;
    public event Action<MappingSpawnButton, Vector2>? OnRowPointerMove;
    public event Action<MappingSpawnButton, Vector2>? OnRowPointerUp;
    public event Action<MappingSpawnButton>? OnRowHoverExited;

    public MappingSpawnButton()
    {
        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;
        MouseFilter = MouseFilterMode.Stop;
        TooltipDelay = 0.25f;

        _bgPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            MouseFilter = MouseFilterMode.Ignore,
            PanelOverride = StyleNormal,
        };

        var row = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            SeparationOverride = 4,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4, 2),
            RectClipContent = true,
            MouseFilter = MouseFilterMode.Pass,
        };

        _indentSpacer = new ContentControl
        {
            MinWidth = 0f,
            MaxWidth = 0f,
            MouseFilter = MouseFilterMode.Ignore,
        };

        var resCache = IoCManager.Resolve<IResourceCache>();
        _collapsedTex = resCache.GetTexture(CollapsedIconPath);
        _expandedTex = resCache.GetTexture(ExpandedIconPath);
        var removeTex = resCache.GetTexture(RemoveIconPath);

        CollapseButton = new ContentButton
        {
            ToggleMode = true,
            Borderless = true,
            MinSize = new Vector2(22, 22),
            MaxSize = new Vector2(22, 22),
            VerticalAlignment = VAlignment.Center,
            Visible = false,
        };
        CollapseButton.Label.Visible = false;
        _collapseIcon = new TextureRect
        {
            Texture = _collapsedTex,
            Stretch = TextureRect.StretchMode.KeepAspectCentered,
            MinSize = new Vector2(12, 12),
            MaxSize = new Vector2(12, 12),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Ignore,
        };
        CollapseButton.AddChild(_collapseIcon);
        CollapseButton.OnToggled += _ => OnCollapseToggled?.Invoke(this);

        _collapsePlaceholder = new ContentControl
        {
            MinSize = new Vector2(22, 22),
            MaxSize = new Vector2(22, 22),
            MouseFilter = MouseFilterMode.Ignore,
            Visible = false,
        };

        Texture = new ContentLayeredTextureRect
        {
            DisplaySize = new Vector2(24, 24),
            MinSize = new Vector2(24, 24),
            MaxSize = new Vector2(24, 24),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Ignore,
            Visible = false,
        };

        Label = new ContentLabel
        {
            WordWrap = false,
            ClipText = true,
            Selectable = false,
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Ignore,
        };

        RemoveButton = new ContentButton
        {
            Borderless = true,
            MinSize = new Vector2(22, 22),
            MaxSize = new Vector2(22, 22),
            VerticalAlignment = VAlignment.Center,
            Visible = false,
            ToolTip = "Remove from category",
            TooltipDelay = 0.1f,
        };
        RemoveButton.Label.Visible = false;
        RemoveButton.AddChild(new TextureRect
        {
            Texture = removeTex,
            Stretch = TextureRect.StretchMode.KeepAspectCentered,
            MinSize = new Vector2(12, 12),
            MaxSize = new Vector2(12, 12),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Ignore,
        });
        RemoveButton.OnPressed += _ => OnRemoveClicked?.Invoke(this);

        row.AddChild(_indentSpacer);
        row.AddChild(CollapseButton);
        row.AddChild(_collapsePlaceholder);
        row.AddChild(Texture);
        row.AddChild(Label);
        row.AddChild(RemoveButton);

        _bgPanel.AddChild(row);
        AddChild(_bgPanel);
    }

    public void Bind(
        MappingTreeEntry entry,
        IReadOnlyList<Texture>? textures,
        Color textureModulate,
        bool expanded,
        bool selected)
    {
        Entry = entry;
        _isCategory = entry.Prototype.Prototype == null;
        _isTileModeCategory = _isCategory && entry.Prototype.ShowInTileMode;
        _selected = selected;

        var indent = entry.IsSearchResult ? 0f : MathF.Max(0f, entry.Depth * IndentPerLevel);
        _indentSpacer.MinWidth = indent;
        _indentSpacer.MaxWidth = indent;
        _indentSpacer.Visible = indent > 0.5f;

        if (entry.HasChildren)
        {
            CollapseButton.Visible = true;
            CollapseButton.Pressed = expanded;
            _collapseIcon.Texture = expanded ? _expandedTex : _collapsedTex;
            _collapsePlaceholder.Visible = false;
        }
        else
        {
            CollapseButton.Visible = false;
            CollapseButton.Pressed = false;
            _collapsePlaceholder.Visible = !entry.IsSearchResult && entry.Depth > 0;
        }

        if (textures is { Count: > 0 })
        {
            Texture.Visible = true;
            Texture.TextureModulate = textureModulate;
            Texture.SetTextures(textures);
        }
        else
        {
            Texture.Visible = false;
            Texture.TextureModulate = Color.White;
            Texture.ClearTextures();
        }

        Label.Text = _isTileModeCategory ? $"{entry.Prototype.Name} [Tiles]" : entry.Prototype.Name;
        RemoveButton.Visible = !string.IsNullOrEmpty(entry.Prototype.OwnerCategoryPath) &&
                               entry.Prototype.Prototype != null;
        ToolTip = entry.Prototype.Prototype != null
            ? $"{entry.Prototype.Name}\n{entry.Prototype.Prototype.ID}"
            : (_isTileModeCategory ? $"{entry.Prototype.Name} (Tile Mode)" : entry.Prototype.Name);

        UpdateVisualState();
    }

    public void SetDragVisual(bool isDraggingSource, MappingCategoryDropZone dropZone)
    {
        if (_isDraggingSource == isDraggingSource && _dropZone == dropZone)
            return;

        _isDraggingSource = isDraggingSource;
        _dropZone = dropZone;
        UpdateVisualState();
    }

    protected override void MouseEntered()
    {
        base.MouseEntered();
        _hovered = true;
        UpdateVisualState();
    }

    protected override void MouseExited()
    {
        base.MouseExited();
        _hovered = false;
        OnRowHoverExited?.Invoke(this);
        UpdateVisualState();
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);
        OnRowPointerMove?.Invoke(this, args.RelativePosition);
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);

        if (args.Handled || args.Function != EngineKeyFunctions.UIClick)
            return;

        if (OnRowPointerDown != null)
        {
            OnRowPointerDown.Invoke(this, args.RelativePosition);
            args.Handle();
            return;
        }

        UserInterfaceManager.ClickSound();
        OnRowClicked?.Invoke(this);
        args.Handle();
    }

    protected override void KeyBindUp(GUIBoundKeyEventArgs args)
    {
        base.KeyBindUp(args);

        if (args.Function != EngineKeyFunctions.UIClick)
            return;

        if (OnRowPointerUp != null)
        {
            OnRowPointerUp.Invoke(this, args.RelativePosition);
            args.Handle();
        }
    }

    private void UpdateVisualState()
    {
        if (_dropZone == MappingCategoryDropZone.Before)
        {
            _bgPanel.PanelOverride = StyleDropBefore;
            Label.FontColorOverride = Color.White;
        }
        else if (_dropZone == MappingCategoryDropZone.After)
        {
            _bgPanel.PanelOverride = StyleDropAfter;
            Label.FontColorOverride = Color.White;
        }
        else if (_dropZone == MappingCategoryDropZone.Inside)
        {
            _bgPanel.PanelOverride = StyleDropInside;
            Label.FontColorOverride = Color.White;
        }
        else if (_isDraggingSource)
        {
            _bgPanel.PanelOverride = StyleDragging;
            Label.FontColorOverride = Color.FromHex("#8AA4B8");
        }
        else if (_selected)
        {
            _bgPanel.PanelOverride = StyleSelected;
            Label.FontColorOverride = Color.White;
        }
        else if (_hovered)
        {
            _bgPanel.PanelOverride = StyleHover;
            Label.FontColorOverride = Color.FromHex("#E0F7FA");
        }
        else if (_isCategory)
        {
            _bgPanel.PanelOverride = _isTileModeCategory ? StyleCategoryTileMode : StyleCategory;
            Label.FontColorOverride = _isTileModeCategory ? Color.FromHex("#7CE7FF") : Color.FromHex("#88D8F2");
        }
        else
        {
            _bgPanel.PanelOverride = StyleNormal;
            Label.FontColorOverride = Color.FromHex("#C8D6E5");
        }
    }
}

/// <summary>
/// Recycled sprite-only grid cell control for <see cref="MappingPrototypeList"/> when browsing
/// decals or floor tiles in grid view, built strictly from Content controls.
/// </summary>
public sealed class MappingSpriteTile : ContentControl
{
    private static readonly StyleBoxFlat StyleNormal = new()
    {
        BackgroundColor = Color.FromHex("#151D28"),
        BorderColor = Color.FromHex("#243244"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat StyleHover = new()
    {
        BackgroundColor = Color.FromHex("#1C2F44"),
        BorderColor = Color.FromHex("#00B8DE"),
        BorderThickness = new Thickness(1),
    };

    private static readonly StyleBoxFlat StyleSelected = new()
    {
        BackgroundColor = Color.FromHex("#00D4FF38"),
        BorderColor = Color.FromHex("#00D4FF"),
        BorderThickness = new Thickness(2),
    };

    private readonly ContentPanelContainer _bgPanel;
    private bool _hovered;
    private bool _selected;

    public MappingTreeEntry? Entry;
    public ContentLayeredTextureRect Texture { get; }
    public ContentLabel FallbackLabel { get; }

    public event Action<MappingSpriteTile>? OnTileClicked;

    public MappingSpriteTile()
    {
        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;
        MouseFilter = MouseFilterMode.Stop;
        TooltipDelay = 0.2f;

        _bgPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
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
            RectClipContent = true,
            MouseFilter = MouseFilterMode.Ignore,
        };

        Texture = new ContentLayeredTextureRect
        {
            DisplaySize = new Vector2(40, 40),
            MinSize = new Vector2(40, 40),
            MaxSize = new Vector2(40, 40),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Ignore,
            Visible = false,
        };

        FallbackLabel = new ContentLabel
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

        center.AddChild(Texture);
        center.AddChild(FallbackLabel);
        _bgPanel.AddChild(center);
        AddChild(_bgPanel);
    }

    public void Bind(
        MappingTreeEntry entry,
        IReadOnlyList<Texture>? textures,
        Color textureModulate,
        bool selected)
    {
        Entry = entry;
        _selected = selected;

        if (textures is { Count: > 0 })
        {
            Texture.Visible = true;
            Texture.TextureModulate = textureModulate;
            Texture.SetTextures(textures);
            FallbackLabel.Visible = false;
        }
        else
        {
            Texture.Visible = false;
            Texture.TextureModulate = Color.White;
            Texture.ClearTextures();
            FallbackLabel.Text = entry.Prototype.Name;
            FallbackLabel.Visible = true;
        }

        ToolTip = entry.Prototype.Prototype != null
            ? $"{entry.Prototype.Name}\n{entry.Prototype.Prototype.ID}"
            : entry.Prototype.Name;

        UpdateVisualState();
    }

    protected override void MouseEntered()
    {
        base.MouseEntered();
        _hovered = true;
        UpdateVisualState();
    }

    protected override void MouseExited()
    {
        base.MouseExited();
        _hovered = false;
        UpdateVisualState();
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);

        if (args.Handled || args.Function != EngineKeyFunctions.UIClick)
            return;

        UserInterfaceManager.ClickSound();
        OnTileClicked?.Invoke(this);
        args.Handle();
    }

    private void UpdateVisualState()
    {
        if (_selected)
            _bgPanel.PanelOverride = StyleSelected;
        else if (_hovered)
            _bgPanel.PanelOverride = StyleHover;
        else
            _bgPanel.PanelOverride = StyleNormal;
    }
}

/// <summary>
/// Recycled horizontal row of <see cref="MappingSpriteTile"/> cells used to render a
/// tile-mode category's items inline inside the hierarchical mapping tree.
/// </summary>
public sealed class MappingTileStripRow : ContentControl
{
    public const float RowHeight = 48f;
    public const float TileSize = 44f;
    public const float TileGap = 4f;
    private const float IndentPerLevel = 14f;

    private readonly ContentControl _indentSpacer;
    private readonly ContentBoxContainer _tilesHost;
    private readonly List<MappingSpriteTile> _tilePool = new();

    public event Action<MappingSpriteTile>? OnTileClicked;

    public MappingTileStripRow()
    {
        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;
        MouseFilter = MouseFilterMode.Pass;

        var row = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            SeparationOverride = 0,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4, 2),
            RectClipContent = true,
            MouseFilter = MouseFilterMode.Pass,
        };

        _indentSpacer = new ContentControl
        {
            MinWidth = 0f,
            MaxWidth = 0f,
            MouseFilter = MouseFilterMode.Ignore,
        };

        _tilesHost = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            SeparationOverride = (int) TileGap,
            HorizontalExpand = true,
            VerticalExpand = true,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Pass,
        };

        row.AddChild(_indentSpacer);
        row.AddChild(_tilesHost);
        AddChild(row);
    }

    public void Bind(
        MappingTreeEntry stripEntry,
        Func<Robust.Shared.Prototypes.IPrototype?, IReadOnlyList<Texture>?> getTextures,
        Color decalTint,
        MappingPrototype? selectedPrototype)
    {
        var indent = MathF.Max(0f, stripEntry.Depth * IndentPerLevel);
        _indentSpacer.MinWidth = indent;
        _indentSpacer.MaxWidth = indent;
        _indentSpacer.Visible = indent > 0.5f;

        var items = stripEntry.TileStripItems;
        var count = items?.Count ?? 0;

        while (_tilePool.Count < count)
        {
            var tile = new MappingSpriteTile
            {
                HorizontalExpand = false,
                VerticalExpand = false,
                MinSize = new Vector2(TileSize, TileSize),
                MaxSize = new Vector2(TileSize, TileSize),
            };
            tile.Texture.DisplaySize = new Vector2(36, 36);
            tile.Texture.MinSize = new Vector2(36, 36);
            tile.Texture.MaxSize = new Vector2(36, 36);
            tile.OnTileClicked += HandleTileClicked;
            _tilePool.Add(tile);
            _tilesHost.AddChild(tile);
        }

        for (var i = 0; i < _tilePool.Count; i++)
        {
            var tile = _tilePool[i];
            if (i < count)
            {
                var item = items![i];
                var textures = getTextures(item.Prototype.Prototype);
                var modulate = item.Prototype.Prototype is Content.Shared.Decals.DecalPrototype
                    ? decalTint
                    : Color.White;
                var isSelected = selectedPrototype != null && ReferenceEquals(item.Prototype, selectedPrototype);
                tile.Visible = true;
                tile.Bind(item, textures, modulate, isSelected);
            }
            else
            {
                tile.Visible = false;
            }
        }
    }

    private void HandleTileClicked(MappingSpriteTile tile)
    {
        OnTileClicked?.Invoke(tile);
    }
}
