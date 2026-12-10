using System.Linq;
using System.Numerics;
using System.Text;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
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
/// Standalone multi-line text editor control derived from <see cref="ContentControl"/> that implements
/// <see cref="IInputRelayTarget"/> directly for full local and <see cref="ScreenSharing.RemoteScreenView"/> compatibility.
/// </summary>
public sealed class ContentTextEdit : ContentControl
{
    public sealed class TextEditEventArgs(ContentTextEdit control, Rope.Node textRope) : EventArgs
    {
        public ContentTextEdit Control { get; } = control;
        public Rope.Node TextRope { get; } = textRope;
    }

    private readonly VScrollBar _scrollBar;
    private readonly List<int> _lineBreaks = new();

    private Rope.Node _textRope = Rope.Leaf.Empty;
    private TextEdit.CursorPos _cursorPosition;
    private TextEdit.CursorPos _selectionStart;
    private bool _editable = true;
    private bool _mouseSelecting;
    private float _caretTimer;
    private bool _caretBlink = true;
    private float? _horizontalCursorPos;
    private bool _lineBreaksDirty = true;
    private int _lastLayoutWidth = -1;

    private int TextLength => (int)Rope.CalcTotalLength(_textRope);

    public Rope.Node TextRope
    {
        get => _textRope;
        set
        {
            _textRope = value ?? Rope.Leaf.Empty;
            var len = TextLength;
            if (_cursorPosition.Index > len)
                _cursorPosition = new TextEdit.CursorPos(len, TextEdit.LineBreakBias.Top);
            if (_selectionStart.Index > len)
                _selectionStart = new TextEdit.CursorPos(len, TextEdit.LineBreakBias.Top);
            _lineBreaksDirty = true;
            InvalidateMeasure();
        }
    }

    public bool Editable
    {
        get => _editable;
        set
        {
            if (_editable == value)
                return;

            _editable = value;
            DefaultCursorShape = _editable ? CursorShape.IBeam : CursorShape.NotAllowed;
            if (HasKeyboardFocus())
            {
                if (_editable)
                    Root?.Window?.TextInputStart();
                else
                    Root?.Window?.TextInputStop();
            }
        }
    }

    public TextEdit.CursorPos CursorPosition
    {
        get => _cursorPosition;
        set
        {
            var len = TextLength;
            var clamped = Math.Clamp(value.Index, 0, len);
            _cursorPosition = value with { Index = clamped };
            _selectionStart = _cursorPosition;
            _horizontalCursorPos = null;
        }
    }

    public TextEdit.CursorPos SelectionStart
    {
        get => _selectionStart;
        set
        {
            var len = TextLength;
            var clamped = Math.Clamp(value.Index, 0, len);
            _selectionStart = value with { Index = clamped };
        }
    }

    public TextEdit.CursorPos SelectionLower => TextEdit.CursorPos.Min(_selectionStart, _cursorPosition);
    public TextEdit.CursorPos SelectionUpper => TextEdit.CursorPos.Max(_selectionStart, _cursorPosition);
    public int SelectionLength => Math.Abs(_selectionStart.Index - _cursorPosition.Index);
    public bool HasSelection => _selectionStart != _cursorPosition;
    public string? PlaceHolder { get; set; }
    public Font? FontOverride { get; set; }

    public Font ActiveFont
    {
        get
        {
            if (FontOverride != null)
                return FontOverride;

            if (TryGetStyleProperty<Font>("font", out var styleFont) && styleFont != null)
                return styleFont;

            return UserInterfaceManager.ThemeDefaults.DefaultFont;
        }
    }

    public event Action<TextEditEventArgs>? OnTextChanged;

    public ContentTextEdit()
    {
        HorizontalExpand = true;
        VerticalExpand = true;
        MouseFilter = MouseFilterMode.Stop;
        CanKeyboardFocus = true;
        KeyboardFocusOnClick = true;
        DefaultCursorShape = CursorShape.IBeam;
        RectClipContent = true;

        _scrollBar = new VScrollBar
        {
            HorizontalAlignment = HAlignment.Right,
            MouseFilter = MouseFilterMode.Stop
        };
        AddChild(_scrollBar);
    }

    private void InvalidatePipSurfaces()
    {
        for (var cur = Parent; cur != null; cur = cur.Parent)
        {
            if (cur is Content.Client._Oxyd.Computers.ScreenSharing.PipScreenSurface surface && !surface.Disposed)
            {
                surface.InvalidateCapture(2);
                Content.Client._Oxyd.Computers.ScreenSharing.PipSurfaceRegistry.InvalidateDevice(surface.DeviceGuid, 2);
                return;
            }
        }

        if (HasKeyboardFocus())
        {
            Content.Client._Oxyd.Computers.ScreenSharing.PipSurfaceRegistry.InvalidateAll(2);
        }
    }

    private void ResetCaretBlink()
    {
        _caretTimer = 0f;
        _caretBlink = true;
    }

    private int GetTextAreaPixelWidth()
    {
        var scrollWidth = _scrollBar.Visible ? _scrollBar.PixelWidth : 0;
        return Math.Max(1, PixelWidth - scrollWidth);
    }

    private void EnsureLineBreaksUpdated()
    {
        var width = GetTextAreaPixelWidth();
        if (_lineBreaksDirty || _lastLayoutWidth != width)
            UpdateLineBreaks(width);
    }

    private void UpdateLineBreaks(int maxPixelWidth)
    {
        _lineBreaks.Clear();
        _lastLayoutWidth = maxPixelWidth;
        _lineBreaksDirty = false;

        var font = ActiveFont;
        var scale = MathF.Max(0.1f, UIScale);
        var lineHeight = MathF.Max(1f, font.GetLineHeight(scale));

        if (maxPixelWidth <= 0 || Rope.IsNullOrEmpty(_textRope))
        {
            _scrollBar.MaxValue = Math.Max(_scrollBar.Page, lineHeight);
            _scrollBar.Visible = _scrollBar.MaxValue > _scrollBar.Page + 0.5f;
            return;
        }

        var posX = 0;
        var wordSizePixels = 0;
        (int index, float lineSize)? wordStartBreak = null;
        var lastRune = new Rune('A');
        var nextBreakIdx = 0;

        foreach (var rune in Rope.EnumerateRunes(_textRope))
        {
            var breakIdxCounter = nextBreakIdx;
            nextBreakIdx += rune.Utf16SequenceLength;
            var skip = false;

            var isWordBoundary = lastRune == new Rune(' ') || rune == new Rune(' ') ||
                                 lastRune == new Rune('-') || rune == new Rune('-');

            if (isWordBoundary || rune == new Rune('\n'))
            {
                if (posX > maxPixelWidth && lastRune != new Rune(' '))
                {
                    if (wordStartBreak.HasValue)
                    {
                        _lineBreaks.Add(wordStartBreak.Value.index);
                        posX = wordSizePixels;
                    }
                }

                wordSizePixels = 0;
                wordStartBreak = (breakIdxCounter, posX);

                if (rune == new Rune('\n'))
                {
                    posX = 0;
                    wordStartBreak = null;
                    skip = true;
                    _lineBreaks.Add(nextBreakIdx);
                }
            }

            lastRune = rune;
            if (skip)
                continue;

            if (!font.TryGetCharMetrics(rune, scale, out var metrics))
                continue;

            var oldWordSize = wordSizePixels;
            wordSizePixels += metrics.Advance;
            posX += metrics.Advance;

            if (posX <= maxPixelWidth)
                continue;

            if (wordStartBreak.HasValue && oldWordSize != 0)
            {
                _lineBreaks.Add(wordStartBreak.Value.index);
                posX = wordSizePixels;
            }

            if (wordSizePixels > maxPixelWidth)
            {
                if (oldWordSize == 0)
                    break;

                _lineBreaks.Add(breakIdxCounter);
                wordSizePixels -= oldWordSize;
                wordStartBreak = null;
                posX = wordSizePixels;
            }
        }

        if (posX > maxPixelWidth && wordStartBreak.HasValue)
        {
            _lineBreaks.Add(wordStartBreak.Value.index);
        }

        var lineCount = _lineBreaks.Count + 1;
        _scrollBar.MaxValue = Math.Max(_scrollBar.Page, lineCount * lineHeight);
        _scrollBar.Visible = _scrollBar.MaxValue > _scrollBar.Page + 0.5f;
    }

    private (int lineIdx, int lineStart, int lineEnd) GetLineForCursorPos(TextEdit.CursorPos pos)
    {
        EnsureLineBreaksUpdated();
        var len = TextLength;
        var lineIdx = 0;
        for (; lineIdx < _lineBreaks.Count; lineIdx++)
        {
            var brk = _lineBreaks[lineIdx];
            if (pos.Index < brk || (pos.Index == brk && pos.Bias == TextEdit.LineBreakBias.Top))
                break;
        }

        var lineStart = lineIdx == 0 ? 0 : _lineBreaks[lineIdx - 1];
        var lineEnd = lineIdx == _lineBreaks.Count ? len : _lineBreaks[lineIdx];
        return (lineIdx, lineStart, lineEnd);
    }

    private float GetHorizontalPositionAtIndex(TextEdit.CursorPos pos)
    {
        EnsureLineBreaksUpdated();
        var font = ActiveFont;
        var scale = MathF.Max(0.1f, UIScale);
        var (_, lineStart, _) = GetLineForCursorPos(pos);
        var hPos = 0f;
        var i = lineStart;

        foreach (var rune in Rope.EnumerateRunes(_textRope, lineStart))
        {
            if (i >= pos.Index)
                break;

            if (font.TryGetCharMetrics(rune, scale, out var metrics))
                hPos += metrics.Advance;

            i += rune.Utf16SequenceLength;
        }

        return hPos / scale;
    }

    private TextEdit.CursorPos GetIndexAtHorizontalPos(int lineIndex, float horizontalDipPos)
    {
        EnsureLineBreaksUpdated();
        var len = TextLength;
        if (len == 0 || lineIndex < 0)
            return new TextEdit.CursorPos(0, TextEdit.LineBreakBias.Top);

        if (lineIndex > _lineBreaks.Count)
            return new TextEdit.CursorPos(len, TextEdit.LineBreakBias.Top);

        var textIdx = lineIndex == 0 ? 0 : _lineBreaks[lineIndex - 1];
        var breakIdx = lineIndex == _lineBreaks.Count ? len : _lineBreaks[lineIndex];
        var font = ActiveFont;
        var scale = MathF.Max(0.1f, UIScale);
        var horizontalPos = horizontalDipPos * scale;
        var maxRight = GetTextAreaPixelWidth();

        var chrPosX = 0f;
        var lastChrPosX = 0f;
        var index = textIdx;

        foreach (var rune in Rope.EnumerateRunes(_textRope, textIdx))
        {
            if (index >= breakIdx)
                break;

            if (rune == new Rune('\n'))
                break;

            if (!font.TryGetCharMetrics(rune, scale, out var metrics))
            {
                index += rune.Utf16SequenceLength;
                continue;
            }

            if (chrPosX > horizontalPos)
                break;

            lastChrPosX = chrPosX;
            chrPosX += metrics.Advance;
            index += rune.Utf16SequenceLength;

            if (chrPosX > maxRight)
                break;
        }

        var distanceRight = chrPosX - horizontalPos;
        var distanceLeft = horizontalPos - lastChrPosX;
        if (index > textIdx && distanceRight > distanceLeft)
        {
            index = (int)Rope.RuneShiftLeft(index, _textRope);
        }

        return new TextEdit.CursorPos(index, index == textIdx ? TextEdit.LineBreakBias.Bottom : TextEdit.LineBreakBias.Top);
    }

    private TextEdit.CursorPos GetCursorPosAtLocalPos(Vector2 localPos)
    {
        EnsureLineBreaksUpdated();
        var font = ActiveFont;
        var scale = MathF.Max(0.1f, UIScale);
        var lineHeight = MathF.Max(1f, font.GetLineHeight(scale));
        var clickY = localPos.Y * scale + _scrollBar.Value;
        var lineIndex = (int)(clickY / lineHeight);
        return GetIndexAtHorizontalPos(lineIndex, localPos.X);
    }

    private void EnsureCursorVisible()
    {
        EnsureLineBreaksUpdated();
        var font = ActiveFont;
        var scale = MathF.Max(0.1f, UIScale);
        var lineHeight = MathF.Max(1f, font.GetLineHeight(scale));
        var (cursorLine, _, _) = GetLineForCursorPos(_cursorPosition);

        var lineT = cursorLine * lineHeight;
        var lineB = lineT + lineHeight;
        var visibleT = _scrollBar.Value;
        var visibleB = visibleT + PixelHeight;

        if (lineT < visibleT)
            _scrollBar.ValueTarget = lineT;
        else if (lineB > visibleB)
            _scrollBar.ValueTarget = lineB - PixelHeight;
    }

    public void InsertAtCursor(string text)
    {
        var lower = SelectionLower.Index;
        var upper = SelectionUpper.Index;

        _textRope = Rope.ReplaceSubstring(_textRope, lower, upper - lower, text);
        _lineBreaksDirty = true;
        var nextPos = new TextEdit.CursorPos(lower + text.Length, TextEdit.LineBreakBias.Top);
        _cursorPosition = nextPos;
        _selectionStart = nextPos;
        _horizontalCursorPos = null;

        OnTextChanged?.Invoke(new TextEditEventArgs(this, _textRope));
        EnsureCursorVisible();
        ResetCaretBlink();
        InvalidateMeasure();
        InvalidatePipSurfaces();
    }

    public string GetSelectedText()
    {
        if (!HasSelection)
            return string.Empty;

        return Rope.CollapseSubstring(_textRope, SelectionLower.Index..SelectionUpper.Index);
    }

    public void SelectAll()
    {
        _selectionStart = new TextEdit.CursorPos(0, TextEdit.LineBreakBias.Top);
        _cursorPosition = new TextEdit.CursorPos(TextLength, TextEdit.LineBreakBias.Top);
        _horizontalCursorPos = null;
        ResetCaretBlink();
        InvalidatePipSurfaces();
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        RectClipContent = true;
        _lineBreaksDirty = true;
    }

    protected override void StylePropertiesChanged()
    {
        base.StylePropertiesChanged();
        _lineBreaksDirty = true;
        InvalidateMeasure();
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        var font = ActiveFont;
        var scale = MathF.Max(0.1f, UIScale);
        var lineHeight = font.GetLineHeight(scale) / scale;
        return new Vector2(120f, MathF.Max(lineHeight * 3f, 60f));
    }

    protected override Vector2 ArrangeOverride(Vector2 finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        var scale = MathF.Max(0.1f, UIScale);
        _scrollBar.Page = finalSize.Y * scale;
        UpdateLineBreaks(GetTextAreaPixelWidth());
        return size;
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);

        if (HasKeyboardFocus())
        {
            _caretTimer += args.DeltaSeconds;
            if (_caretTimer >= 0.5f)
            {
                _caretTimer -= 0.5f;
                _caretBlink = !_caretBlink;
            }
        }
        else
        {
            _caretBlink = false;
        }
    }

    protected override void KeyboardFocusEntered()
    {
        base.KeyboardFocusEntered();
        ResetCaretBlink();
        if (_editable)
            Root?.Window?.TextInputStart();
        InvalidatePipSurfaces();
    }

    protected override void KeyboardFocusExited()
    {
        base.KeyboardFocusExited();
        _mouseSelecting = false;
        _caretBlink = false;
        Root?.Window?.TextInputStop();
        InvalidatePipSurfaces();
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);
        if (args.Handled)
            return;

        if (args.Function == EngineKeyFunctions.UIClick ||
            args.Function == EngineKeyFunctions.TextCursorSelect)
        {
            GrabKeyboardFocus();
            var pos = GetCursorPosAtLocalPos(args.RelativePosition);
            if (args.Function == EngineKeyFunctions.TextCursorSelect)
            {
                _cursorPosition = pos;
            }
            else
            {
                _cursorPosition = pos;
                _selectionStart = pos;
            }

            _horizontalCursorPos = null;
            _mouseSelecting = true;
            ResetCaretBlink();
            InvalidatePipSurfaces();
            args.Handle();
            return;
        }

        if (!HasKeyboardFocus())
            return;

        if (args.Function == EngineKeyFunctions.TextReleaseFocus)
        {
            ReleaseKeyboardFocus();
            InvalidatePipSurfaces();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextSelectAll)
        {
            SelectAll();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextCopy)
        {
            var sel = GetSelectedText();
            if (!string.IsNullOrEmpty(sel))
                IoCManager.Resolve<IClipboardManager>().SetText(sel);
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextCut)
        {
            var sel = GetSelectedText();
            if (!string.IsNullOrEmpty(sel))
                IoCManager.Resolve<IClipboardManager>().SetText(sel);
            if (_editable && HasSelection)
                InsertAtCursor(string.Empty);
            args.Handle();
            return;
        }

        if (HandleNavigationKey(args.Function))
        {
            EnsureCursorVisible();
            ResetCaretBlink();
            InvalidatePipSurfaces();
            args.Handle();
            return;
        }

        if (!_editable)
            return;

        if (args.Function == EngineKeyFunctions.TextPaste)
        {
            async void DoPaste()
            {
                var clipText = await IoCManager.Resolve<IClipboardManager>().GetText();
                if (Disposed || !_editable || string.IsNullOrEmpty(clipText))
                    return;

                var filtered = new string(clipText.Where(c => c == '\n' || !char.IsControl(c)).ToArray());
                if (!string.IsNullOrEmpty(filtered))
                    InsertAtCursor(filtered);
            }

            DoPaste();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextBackspace)
        {
            if (HasSelection)
            {
                InsertAtCursor(string.Empty);
            }
            else if (_cursorPosition.Index > 0)
            {
                var remPos = (int)Rope.RuneShiftLeft(_cursorPosition.Index, _textRope);
                _selectionStart = new TextEdit.CursorPos(remPos, TextEdit.LineBreakBias.Top);
                InsertAtCursor(string.Empty);
            }

            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextDelete)
        {
            if (HasSelection)
            {
                InsertAtCursor(string.Empty);
            }
            else if (_cursorPosition.Index < TextLength)
            {
                var remEnd = (int)Rope.RuneShiftRight(_cursorPosition.Index, _textRope);
                _selectionStart = new TextEdit.CursorPos(remEnd, TextEdit.LineBreakBias.Top);
                InsertAtCursor(string.Empty);
            }

            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextNewline ||
            args.Function == EngineKeyFunctions.TextSubmit)
        {
            InsertAtCursor("\n");
            args.Handle();
        }
    }

    private bool HandleNavigationKey(BoundKeyFunction func)
    {
        var selecting = func == EngineKeyFunctions.TextCursorSelectLeft ||
                        func == EngineKeyFunctions.TextCursorSelectRight ||
                        func == EngineKeyFunctions.TextCursorSelectUp ||
                        func == EngineKeyFunctions.TextCursorSelectDown ||
                        func == EngineKeyFunctions.TextCursorSelectBegin ||
                        func == EngineKeyFunctions.TextCursorSelectEnd;

        var len = TextLength;

        if (func == EngineKeyFunctions.TextCursorLeft || func == EngineKeyFunctions.TextCursorSelectLeft)
        {
            if (!selecting && HasSelection)
                _cursorPosition = SelectionLower;
            else if (_cursorPosition.Index > 0)
                _cursorPosition = new TextEdit.CursorPos((int)Rope.RuneShiftLeft(_cursorPosition.Index, _textRope), TextEdit.LineBreakBias.Top);

            _horizontalCursorPos = null;
        }
        else if (func == EngineKeyFunctions.TextCursorRight || func == EngineKeyFunctions.TextCursorSelectRight)
        {
            if (!selecting && HasSelection)
                _cursorPosition = SelectionUpper;
            else if (_cursorPosition.Index < len)
                _cursorPosition = new TextEdit.CursorPos((int)Rope.RuneShiftRight(_cursorPosition.Index, _textRope), TextEdit.LineBreakBias.Bottom);

            _horizontalCursorPos = null;
        }
        else if (func == EngineKeyFunctions.TextCursorBegin || func == EngineKeyFunctions.TextCursorSelectBegin)
        {
            var (_, lineStart, _) = GetLineForCursorPos(_cursorPosition);
            _cursorPosition = new TextEdit.CursorPos(lineStart, TextEdit.LineBreakBias.Bottom);
            _horizontalCursorPos = null;
        }
        else if (func == EngineKeyFunctions.TextCursorEnd || func == EngineKeyFunctions.TextCursorSelectEnd)
        {
            var (lineIdx, _, lineEnd) = GetLineForCursorPos(_cursorPosition);
            if (lineEnd > 0 && lineIdx < _lineBreaks.Count)
                lineEnd = (int)Rope.RuneShiftLeft(lineEnd, _textRope);
            _cursorPosition = new TextEdit.CursorPos(lineEnd, TextEdit.LineBreakBias.Top);
            _horizontalCursorPos = null;
        }
        else if (func == EngineKeyFunctions.TextCursorUp || func == EngineKeyFunctions.TextCursorSelectUp ||
                 func == EngineKeyFunctions.TextCursorDown || func == EngineKeyFunctions.TextCursorSelectDown)
        {
            _horizontalCursorPos ??= GetHorizontalPositionAtIndex(_cursorPosition);
            var (lineIdx, _, _) = GetLineForCursorPos(_cursorPosition);

            var targetLine = (func == EngineKeyFunctions.TextCursorUp || func == EngineKeyFunctions.TextCursorSelectUp)
                ? lineIdx - 1
                : lineIdx + 1;

            if (targetLine < 0)
                _cursorPosition = new TextEdit.CursorPos(0, TextEdit.LineBreakBias.Top);
            else if (targetLine > _lineBreaks.Count)
                _cursorPosition = new TextEdit.CursorPos(len, TextEdit.LineBreakBias.Top);
            else
                _cursorPosition = GetIndexAtHorizontalPos(targetLine, _horizontalCursorPos.Value);
        }
        else
        {
            return false;
        }

        if (!selecting)
            _selectionStart = _cursorPosition;

        return true;
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);
        if (!_mouseSelecting)
            return;

        _cursorPosition = GetCursorPosAtLocalPos(args.RelativePosition);
        _horizontalCursorPos = null;
        if (args.RelativePosition.Y < 0 || args.RelativePosition.Y > Height)
            EnsureCursorVisible();
        ResetCaretBlink();
        InvalidatePipSurfaces();
    }

    protected override void KeyBindUp(GUIBoundKeyEventArgs args)
    {
        base.KeyBindUp(args);
        if (args.Function == EngineKeyFunctions.UIClick ||
            args.Function == EngineKeyFunctions.TextCursorSelect)
        {
            _mouseSelecting = false;
            args.Handle();
        }
    }

    protected override void MouseWheel(GUIMouseWheelEventArgs args)
    {
        base.MouseWheel(args);
        if (MathHelper.CloseToPercent(0, args.Delta.Y))
            return;

        var scrollSpeed = ActiveFont.GetLineHeight(MathF.Max(0.1f, UIScale)) * 3f;
        _scrollBar.ValueTarget -= scrollSpeed * args.Delta.Y;
        InvalidatePipSurfaces();
        args.Handle();
    }

    protected override void TextEntered(GUITextEnteredEventArgs args)
    {
        base.TextEntered(args);
        if (!_editable || string.IsNullOrEmpty(args.Text))
            return;

        var filtered = new string(args.Text.Where(c => !char.IsControl(c)).ToArray());
        if (string.IsNullOrEmpty(filtered))
            return;

        InsertAtCursor(filtered);
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);
        EnsureLineBreaksUpdated();

        var font = ActiveFont;
        var scale = MathF.Max(0.1f, UIScale);
        var lineHeight = MathF.Max(1f, font.GetLineHeight(scale));
        var scrollOffset = _scrollBar.Value;

        if (Rope.IsNullOrEmpty(_textRope))
        {
            if (!string.IsNullOrEmpty(PlaceHolder))
            {
                handle.DrawString(font, new Vector2(0, -scrollOffset), PlaceHolder, scale, Color.FromHex("#5A6A7A"));
            }

            if (HasKeyboardFocus() && _caretBlink)
            {
                handle.DrawRect(new UIBox2(0, 0, 1.5f * scale, lineHeight), OxydComputerTheme.AccentCyan);
            }

            return;
        }

        var len = TextLength;
        var lineCount = _lineBreaks.Count + 1;
        var firstVisible = Math.Max(0, (int)MathF.Floor(scrollOffset / lineHeight));
        var lastVisible = Math.Min(lineCount - 1, (int)MathF.Ceiling((scrollOffset + PixelHeight) / lineHeight));

        var selLow = SelectionLower.Index;
        var selHigh = SelectionUpper.Index;
        var hasSel = HasSelection;
        var selColor = Color.FromHex("#0088BB77");
        var textColor = OxydComputerTheme.TextPrimary;

        for (var lineIdx = firstVisible; lineIdx <= lastVisible; lineIdx++)
        {
            var lineStart = lineIdx == 0 ? 0 : _lineBreaks[lineIdx - 1];
            var lineEnd = lineIdx == _lineBreaks.Count ? len : _lineBreaks[lineIdx];
            var drawEnd = lineEnd;
            if (drawEnd > lineStart && Rope.Index(_textRope, drawEnd - 1) == '\n')
                drawEnd--;

            var lineY = lineIdx * lineHeight - scrollOffset;

            if (hasSel && selHigh > lineStart && selLow < lineEnd)
            {
                var hlStart = Math.Max(selLow, lineStart);
                var hlEnd = Math.Min(selHigh, drawEnd);
                var x1 = MeasureRangeWidth(font, scale, lineStart, hlStart);
                var x2 = MeasureRangeWidth(font, scale, lineStart, hlEnd);
                if (selHigh >= lineEnd && lineEnd > drawEnd)
                    x2 += 6f * scale;
                if (x2 > x1)
                    handle.DrawRect(new UIBox2(x1, lineY, x2, lineY + lineHeight), selColor);
            }

            if (drawEnd > lineStart)
            {
                var lineStr = Rope.CollapseSubstring(_textRope, lineStart..drawEnd);
                handle.DrawString(font, new Vector2(0, lineY), lineStr, scale, textColor);
            }
        }

        if (HasKeyboardFocus() && _caretBlink)
        {
            var (cursorLine, cursorLineStart, _) = GetLineForCursorPos(_cursorPosition);
            var caretX = MeasureRangeWidth(font, scale, cursorLineStart, _cursorPosition.Index);
            var caretY = cursorLine * lineHeight - scrollOffset;
            handle.DrawRect(new UIBox2(caretX, caretY, caretX + 1.5f * scale, caretY + lineHeight), OxydComputerTheme.AccentCyan);
        }
    }

    private float MeasureRangeWidth(Font font, float scale, int start, int end)
    {
        if (end <= start)
            return 0f;

        var width = 0f;
        var i = start;
        foreach (var rune in Rope.EnumerateRunes(_textRope, start))
        {
            if (i >= end)
                break;

            if (font.TryGetCharMetrics(rune, scale, out var metrics))
                width += metrics.Advance;

            i += rune.Utf16SequenceLength;
        }

        return width;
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
