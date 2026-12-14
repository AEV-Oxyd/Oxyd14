using System.Linq;
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.UI;

/// <summary>
/// Lightweight dropdown selector built from Content controls so it works both in standard windows
/// and across offscreen remote screen streams.
/// </summary>
public sealed class ContentDropdown : ContentControl
{
    private readonly ContentButton _button;
    private readonly LayoutContainer _overlayLayer;
    private readonly ContentControl _backdrop;
    private readonly ContentPanelContainer _menuPanel;
    private readonly ContentBoxContainer _menuList;

    private readonly List<(string Key, string Label)> _options = new();
    private bool _isOpen;
    private string? _fixedButtonText;

    public string SelectedKey { get; private set; } = string.Empty;

    public bool Disabled
    {
        get => _button.Disabled;
        set
        {
            _button.Disabled = value;
            if (value)
                CloseMenu();
        }
    }

    public string? FixedButtonText
    {
        get => _fixedButtonText;
        set
        {
            _fixedButtonText = value;
            if (!string.IsNullOrEmpty(_fixedButtonText))
                _button.Text = _fixedButtonText;
        }
    }

    public event Action<string>? OnSelected;

    public ContentDropdown(LayoutContainer overlayLayer, float minWidth = 120f, float minHeight = 24f)
    {
        _overlayLayer = overlayLayer;
        MinHeight = minHeight;

        _button = new ContentButton
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MinWidth = minWidth,
            MinHeight = minHeight,
            Text = "Select"
        };
        _button.Label.Margin = new Thickness(14, 2);
        var bgIndicator = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        };
        var leftArrow = new ContentLabel
        {
            Text = "v",
            FontColorOverride = Color.FromHex("#3A637A"),
            VerticalAlignment = VAlignment.Center,
            HorizontalAlignment = HAlignment.Left,
            Margin = new Thickness(5, 0, 0, 0),
            MouseFilter = MouseFilterMode.Ignore
        };
        var bgSpacer = new ContentControl
        {
            HorizontalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        };
        var rightArrow = new ContentLabel
        {
            Text = "v",
            FontColorOverride = Color.FromHex("#3A637A"),
            VerticalAlignment = VAlignment.Center,
            HorizontalAlignment = HAlignment.Right,
            Margin = new Thickness(0, 0, 5, 0),
            MouseFilter = MouseFilterMode.Ignore
        };
        bgIndicator.AddChild(leftArrow);
        bgIndicator.AddChild(bgSpacer);
        bgIndicator.AddChild(rightArrow);
        _button.AddChild(bgIndicator);
        bgIndicator.SetPositionInParent(0);
        _button.OnPressed += _ => ToggleMenu();
        AddChild(_button);

        _backdrop = new ContentControl
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Stop,
            Visible = false
        };
        LayoutContainer.SetAnchorPreset(_backdrop, LayoutContainer.LayoutPreset.Wide);
        _backdrop.OnKeyBindDown += args =>
        {
            if (args.Function == EngineKeyFunctions.UIClick)
            {
                CloseMenu();
                args.Handle();
            }
        };

        _menuPanel = new ContentPanelContainer
        {
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = OxydComputerTheme.PanelBackground,
                BorderColor = OxydComputerTheme.AccentCyan,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 4,
                ContentMarginRightOverride = 4,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };

        var scroll = new ContentScrollContainer
        {
            MaxHeight = 220f,
            HorizontalExpand = true
        };

        _menuList = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2
        };

        scroll.AddChild(_menuList);
        _menuPanel.AddChild(scroll);

        _overlayLayer.AddChild(_backdrop);
        _overlayLayer.AddChild(_menuPanel);
    }

    public void SetOptions(IEnumerable<string> options, string? selectedKey = null)
    {
        SetOptions(options.Select(o => (o, o)), selectedKey);
    }

    public void SetOptions(IEnumerable<(string Key, string Label)> options, string? selectedKey = null)
    {
        _options.Clear();
        _options.AddRange(options);

        var target = selectedKey ?? SelectedKey;
        if (_options.Count > 0 && !_options.Any(o => string.Equals(o.Key, target, StringComparison.OrdinalIgnoreCase)))
            target = _options[0].Key;

        SetSelected(target, notify: false);
        RebuildMenuItems();
    }

    public void SetSelected(string key, bool notify = false)
    {
        var match = _options.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(match.Key) && _options.Count > 0)
            match = _options[0];

        SelectedKey = match.Key ?? string.Empty;
        _button.Text = !string.IsNullOrEmpty(_fixedButtonText)
            ? _fixedButtonText
            : string.IsNullOrEmpty(match.Label) ? string.Empty : match.Label;

        RebuildMenuItems();

        if (notify)
            OnSelected?.Invoke(SelectedKey);
    }

    private void RebuildMenuItems()
    {
        _menuList.RemoveAllChildren();
        foreach (var (key, label) in _options)
        {
            var capturedKey = key;
            var isSelected = string.IsNullOrEmpty(_fixedButtonText) &&
                             string.Equals(key, SelectedKey, StringComparison.OrdinalIgnoreCase);
            var itemBtn = new ContentButton
            {
                Text = label,
                HorizontalExpand = true,
                MinHeight = 24f,
                Pressed = isSelected
            };
            itemBtn.Label.Margin = new Thickness(6, 2);
            itemBtn.OnPressed += _ =>
            {
                CloseMenu();
                if (!string.IsNullOrEmpty(_fixedButtonText))
                    OnSelected?.Invoke(capturedKey);
                else if (!string.Equals(SelectedKey, capturedKey, StringComparison.OrdinalIgnoreCase))
                    SetSelected(capturedKey, notify: true);
            };
            _menuList.AddChild(itemBtn);
        }
    }

    private void ToggleMenu()
    {
        if (_isOpen)
            CloseMenu();
        else
            OpenMenu();
    }

    private void OpenMenu()
    {
        if (_options.Count == 0)
            return;

        _isOpen = true;
        _backdrop.Visible = true;
        _menuPanel.Visible = true;
        _menuPanel.MinWidth = MathF.Max(Width, 140f);

        var pos = _button.GlobalPosition - _overlayLayer.GlobalPosition + new Vector2(0f, _button.Height + 2f);
        if (_overlayLayer.Width > 0 && pos.X + _menuPanel.MinWidth > _overlayLayer.Width)
            pos.X = MathF.Max(0f, _overlayLayer.Width - _menuPanel.MinWidth);
        var estHeight = MathF.Min(228f, _options.Count * 26f + 10f);
        if (_overlayLayer.Height > 0 && pos.Y + estHeight > _overlayLayer.Height)
            pos.Y = MathF.Max(0f, _button.GlobalPosition.Y - _overlayLayer.GlobalPosition.Y - estHeight - 2f);

        LayoutContainer.SetPosition(_menuPanel, pos);
    }

    public void CloseMenu()
    {
        _isOpen = false;
        _backdrop.Visible = false;
        _menuPanel.Visible = false;
    }

    protected override void ExitedTree()
    {
        base.ExitedTree();
        CloseMenu();
    }
}
