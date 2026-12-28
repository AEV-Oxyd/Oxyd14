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
/// </summary>
public sealed record MappingTreeEntry(
    MappingPrototype Prototype,
    int Depth,
    string PathKey,
    bool IsSearchResult)
{
    public bool HasChildren => !IsSearchResult && Prototype.Children is { Count: > 0 };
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

    private readonly ContentPanelContainer _bgPanel;
    private readonly ContentControl _indentSpacer;
    private readonly ContentControl _collapsePlaceholder;
    private readonly TextureRect _collapseIcon;
    private readonly Texture? _collapsedTex;
    private readonly Texture? _expandedTex;

    private bool _hovered;
    private bool _selected;
    private bool _isCategory;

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

        Label.Text = entry.Prototype.Name;
        RemoveButton.Visible = !string.IsNullOrEmpty(entry.Prototype.OwnerCategoryName) &&
                               entry.Prototype.Prototype != null;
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
        OnRowClicked?.Invoke(this);
        args.Handle();
    }

    private void UpdateVisualState()
    {
        if (_selected)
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
            _bgPanel.PanelOverride = StyleCategory;
            Label.FontColorOverride = Color.FromHex("#88D8F2");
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
