using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.UI;

/// <summary>
/// Shared palette constants used across NTOS desktop, PDA, Network Core OS, and app UIs.
/// </summary>
public static class OxydComputerTheme
{
    public static readonly Color BezelBackground = Color.FromHex("#11151C");
    public static readonly Color ScreenBackground = Color.FromHex("#080D14");
    public static readonly Color CardBackground = Color.FromHex("#0D1724");
    public static readonly Color PanelBackground = Color.FromHex("#0F1A28");
    public static readonly Color HeaderBackground = Color.FromHex("#0A131E");

    public static readonly Color AccentCyan = Color.FromHex("#00D4FF");
    public static readonly Color AccentTeal = Color.FromHex("#24526E");
    public static readonly Color AccentBlueDim = Color.FromHex("#1F4B66");
    public static readonly Color TextPrimary = Color.FromHex("#D6EEF8");
    public static readonly Color TextSecondary = Color.FromHex("#88B8CE");
    public static readonly Color TextMuted = Color.FromHex("#7B95A6");

    public static readonly Color Success = Color.FromHex("#66EEAA");
    public static readonly Color Warning = Color.FromHex("#FFD166");
    public static readonly Color Error = Color.FromHex("#FF6B6B");

    public static Color GetToastBorderColor(ComputerToastSeverity severity) => severity switch
    {
        ComputerToastSeverity.Success => Success,
        ComputerToastSeverity.Warning => Warning,
        ComputerToastSeverity.Error => Error,
        _ => AccentCyan
    };

    public static Color GetToastBackgroundColor(ComputerToastSeverity severity) => severity switch
    {
        ComputerToastSeverity.Success => Color.FromHex("#0C231D"),
        ComputerToastSeverity.Warning => Color.FromHex("#241C0C"),
        ComputerToastSeverity.Error => Color.FromHex("#281014"),
        _ => Color.FromHex("#0C1C2B")
    };
}

/// <summary>
/// Overlapping top-right OS toast popup stack mounted inside <see cref="ComputerDisplayWindow"/>.
/// Renders above app UIs without causing layout rebuilds or shifting underlying controls.
/// </summary>
public sealed class ComputerToastOverlayControl : ContentControl
{
    private const int MaxActiveToasts = 4;
    private const float ToastDurationSeconds = 4.2f;
    private const float FadeDurationSeconds = 0.65f;

    private sealed class ToastItem
    {
        public string Key = string.Empty;
        public string Message = string.Empty;
        public string SourceTitle = string.Empty;
        public ComputerToastSeverity Severity;
        public float RemainingSeconds;
        public ContentPanelContainer Panel = default!;
    }

    private readonly ContentBoxContainer _stack;
    private readonly List<ToastItem> _items = new();

    public int ActiveToastCount => _items.Count;
    public IReadOnlyList<string> ActiveToastMessages => _items.ConvertAll(i => i.Message);

    public ComputerToastOverlayControl()
    {
        Name = "ComputerToastOverlay";
        HorizontalExpand = true;
        VerticalExpand = true;
        MouseFilter = MouseFilterMode.Ignore;

        _stack = new ContentBoxContainer
        {
            Name = "ComputerToastStack",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalAlignment = HAlignment.Right,
            VerticalAlignment = VAlignment.Bottom,
            Margin = new Thickness(8, 8, 12, 12),
            SeparationOverride = 6,
            MouseFilter = MouseFilterMode.Ignore
        };

        AddChild(_stack);
    }

    public void PushToast(ComputerToastMessage toast)
    {
        if (string.IsNullOrWhiteSpace(toast.Message))
            return;

        var cleanMessage = toast.Message.Trim();
        var key = $"{toast.SourceTitle}|{cleanMessage}";
        for (var i = 0; i < _items.Count; i++)
        {
            if (!string.Equals(_items[i].Key, key, StringComparison.Ordinal))
                continue;

            _items[i].RemainingSeconds = ToastDurationSeconds;
            _items[i].Panel.ModulateSelfOverride = Color.White;
            return;
        }

        while (_items.Count >= MaxActiveToasts)
        {
            RemoveToastAt(0);
        }

        var borderCol = OxydComputerTheme.GetToastBorderColor(toast.Severity);
        var bgCol = OxydComputerTheme.GetToastBackgroundColor(toast.Severity);

        var panel = new ContentPanelContainer
        {
            Name = "ComputerToastCard",
            MaxWidth = 340f,
            MinWidth = 200f,
            MouseFilter = MouseFilterMode.Ignore,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = bgCol.WithAlpha(0.95f),
                BorderColor = borderCol,
                BorderThickness = new Thickness(1.5f),
                ContentMarginLeftOverride = 10,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        var col = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2,
            MouseFilter = MouseFilterMode.Ignore
        };

        if (!string.IsNullOrWhiteSpace(toast.SourceTitle))
        {
            col.AddChild(new ContentLabel
            {
                Text = toast.SourceTitle.ToUpperInvariant(),
                FontColorOverride = borderCol,
                HorizontalExpand = true,
                ClipText = true,
                MouseFilter = MouseFilterMode.Ignore
            });
        }

        col.AddChild(new ContentLabel
        {
            Name = "ComputerToastMessageLabel",
            Text = cleanMessage,
            FontColorOverride = OxydComputerTheme.TextPrimary,
            HorizontalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        });

        var item = new ToastItem
        {
            Key = key,
            Message = cleanMessage,
            SourceTitle = toast.SourceTitle,
            Severity = toast.Severity,
            RemainingSeconds = ToastDurationSeconds,
            Panel = panel
        };

        panel.AddChild(col);
        _stack.AddChild(panel);
        _items.Add(item);
    }

    public void ClearAll()
    {
        for (var i = _items.Count - 1; i >= 0; i--)
            RemoveToastAt(i);
    }

    private void RemoveToastAt(int index)
    {
        var item = _items[index];
        _items.RemoveAt(index);
        if (item.Panel.Parent == _stack)
            _stack.RemoveChild(item.Panel);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);

        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            item.RemainingSeconds -= args.DeltaSeconds;
            if (item.RemainingSeconds <= 0f)
            {
                RemoveToastAt(i);
                continue;
            }

            if (item.RemainingSeconds < FadeDurationSeconds)
            {
                var alpha = Math.Clamp(item.RemainingSeconds / FadeDurationSeconds, 0.05f, 1f);
                item.Panel.ModulateSelfOverride = new Color(1f, 1f, 1f, alpha);
            }
        }
    }
}

/// <summary>
/// Multi-line text editor wrapper implementing <see cref="IInputRelayTarget"/> for remote screen input relaying.
/// </summary>
public sealed class ContentTextEdit : ContentControl
{
    private readonly TextEdit _inner;

    public Rope.Node TextRope
    {
        get => _inner.TextRope;
        set => _inner.TextRope = value;
    }

    public bool Editable
    {
        get => _inner.Editable;
        set
        {
            _inner.Editable = value;
            _inner.DefaultCursorShape = CursorShape.IBeam;
        }
    }

    public TextEdit.CursorPos CursorPosition
    {
        get => _inner.CursorPosition;
        set => _inner.CursorPosition = value;
    }

    public event Action<TextEdit.TextEditEventArgs>? OnTextChanged
    {
        add => _inner.OnTextChanged += value;
        remove => _inner.OnTextChanged -= value;
    }

    public ContentTextEdit()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        _inner = new TextEdit
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            DefaultCursorShape = CursorShape.IBeam,
            MouseFilter = MouseFilterMode.Pass
        };
        _inner.OnKeyBindDown += args =>
        {
            KeyBindDown(args);
            InvalidateAncestorPipSurface();
        };
        _inner.OnTextChanged += _ => InvalidateAncestorPipSurface();
        AddChild(_inner);
    }

    private void InvalidateAncestorPipSurface()
    {
        for (var cur = Parent; cur != null; cur = cur.Parent)
        {
            if (cur is Content.Client._Oxyd.Computers.ScreenSharing.PipScreenSurface surface && !surface.Disposed)
            {
                surface.InvalidateCapture(2);
                Content.Client._Oxyd.Computers.ScreenSharing.PipSurfaceRegistry.InvalidateDevice(surface.DeviceGuid, 2);
                break;
            }
        }
    }

    public void InsertAtCursor(string text) => _inner.InsertAtCursor(text);

    public override void RelayKeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.RelayKeyBindDown(args);
        if (args.Handled)
            return;

        if (args.Function == Robust.Shared.Input.EngineKeyFunctions.UIClick)
        {
            _inner.GrabKeyboardFocus();
            InvalidateAncestorPipSurface();
            args.Handle();
            return;
        }

        if (!_inner.Editable)
            return;

        if (args.Function == Robust.Shared.Input.EngineKeyFunctions.TextBackspace)
        {
            var cur = Rope.Collapse(_inner.TextRope);
            if (cur.Length > 0)
            {
                _inner.TextRope = new Rope.Leaf(cur[..^1]);
                _inner.CursorPosition = new TextEdit.CursorPos(
                    Math.Max(0, _inner.CursorPosition.Index - 1),
                    TextEdit.LineBreakBias.Top);
            }
            args.Handle();
        }
        else if (args.Function == Robust.Shared.Input.EngineKeyFunctions.TextNewline ||
                 args.Function == Robust.Shared.Input.EngineKeyFunctions.TextSubmit)
        {
            _inner.InsertAtCursor("\n");
            args.Handle();
        }
    }

    public override void RelayTextEntered(GUITextEnteredEventArgs args)
    {
        base.RelayTextEntered(args);
        if (!_inner.Editable || string.IsNullOrEmpty(args.Text))
            return;

        _inner.InsertAtCursor(args.Text);
    }

    public override void RelayKeyboardFocusEntered()
    {
        base.RelayKeyboardFocusEntered();
        _inner.GrabKeyboardFocus();
    }
}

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
        VerticalAlignment = VAlignment.Stretch;
        SeparationOverride = 4;
        RectClipContent = true;

        _leftScrollBtn = new ContentButton
        {
            Name = "OsActiveAppsScrollLeftButton",
            Text = "<",
            MinWidth = 22,
            ToolTip = "Scroll active apps left",
            Visible = false,
            VerticalAlignment = VAlignment.Stretch,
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
            ToolTip = "Scroll active apps right",
            Visible = false,
            VerticalAlignment = VAlignment.Stretch,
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
