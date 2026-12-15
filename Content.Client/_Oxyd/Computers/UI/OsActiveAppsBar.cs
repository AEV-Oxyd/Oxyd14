using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.UserInterface;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.UI;

/// <summary>
/// Single-row horizontally scrollable container for running OS application tabs.
/// Keeps the OS top bar single-row when many apps are open, supporting mouse-wheel
/// scrolling and showing left/right scroll buttons when the tabs overflow.
/// </summary>
public sealed class OsActiveAppsBar : ContentBoxContainer
{
    private const float ScrollStep = 120f;

    private readonly ContentButton _leftScrollBtn;
    private readonly ContentScrollContainer _scroll;
    private readonly ContentBoxContainer _tabsContainer;
    private readonly ContentButton _rightScrollBtn;

    public float HScroll
    {
        get => _scroll.HScroll;
        set => _scroll.HScroll = value;
    }

    public float MaxScrollX => _scroll.MaxScrollX;
    public bool IsScrollable => _scroll.IsHorizontallyScrollable;

    public OsActiveAppsBar()
    {
        Name = "OsActiveAppsBar";
        Orientation = LayoutOrientation.Horizontal;
        HorizontalExpand = true;
        VerticalAlignment = VAlignment.Center;
        SetHeight = 26f;
        SeparationOverride = 4;
        RectClipContent = true;

        _leftScrollBtn = new ContentButton
        {
            Name = "OsActiveAppsScrollLeftButton",
            Text = "<",
            MinWidth = 22,
            SetHeight = 26f,
            ToolTip = "Scroll active apps left",
            Visible = false,
            VerticalAlignment = VAlignment.Center,
            Margin = new Thickness(0)
        };

        _scroll = new ContentScrollContainer
        {
            Name = "OsActiveAppsScroll",
            HScrollEnabled = true,
            VScrollEnabled = false,
            ShowScrollVisuals = false,
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Stretch,
            RectClipContent = true,
            MouseFilter = MouseFilterMode.Pass
        };

        _leftScrollBtn.OnPressed += _ =>
        {
            _scroll.HScroll = MathF.Max(0f, _scroll.HScroll - ScrollStep);
        };

        _tabsContainer = new ContentBoxContainer
        {
            Name = "OsActiveAppsContainer",
            Orientation = LayoutOrientation.Horizontal,
            SeparationOverride = 4,
            VerticalAlignment = VAlignment.Stretch
        };
        _scroll.AddChild(_tabsContainer);

        _rightScrollBtn = new ContentButton
        {
            Name = "OsActiveAppsScrollRightButton",
            Text = ">",
            MinWidth = 22,
            SetHeight = 26f,
            ToolTip = "Scroll active apps right",
            Visible = false,
            VerticalAlignment = VAlignment.Center,
            Margin = new Thickness(0)
        };
        _rightScrollBtn.OnPressed += _ =>
        {
            _scroll.HScroll = MathF.Min(_scroll.MaxScrollX, _scroll.HScroll + ScrollStep);
        };

        AddChild(_leftScrollBtn);
        AddChild(_scroll);
        AddChild(_rightScrollBtn);
    }

    public void ClearTabs()
    {
        _tabsContainer.RemoveAllChildren();
    }

    public void AddTab(Control tab)
    {
        _tabsContainer.AddChild(tab);
    }

    protected override Vector2 ArrangeOverride(Vector2 finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);

        var overflows = _tabsContainer.DesiredSize.X > finalSize.X + 0.5f;
        if (_leftScrollBtn.Visible != overflows)
            _leftScrollBtn.Visible = overflows;
        if (_rightScrollBtn.Visible != overflows)
            _rightScrollBtn.Visible = overflows;

        _leftScrollBtn.Disabled = _scroll.HScroll <= 0.5f;
        _rightScrollBtn.Disabled = _scroll.HScroll >= _scroll.MaxScrollX - 0.5f;

        return arranged;
    }
}
