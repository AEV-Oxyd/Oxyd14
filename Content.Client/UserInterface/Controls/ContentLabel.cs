using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Content.Client._Oxyd.Computers.ScreenSharing;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.IoC;
using Robust.Shared.Timing;

namespace Content.Client.UserInterface.Controls;

/// <summary>
/// A label GUI control that derives from <see cref="ContentControl"/> to support input relaying,
/// automatic word wrapping within container bounds, mouse/keyboard text selection + clipboard copy,
/// and clean rendering across remote screen streams.
/// </summary>
public class ContentLabel : ContentControl
{
    private readonly record struct WrappedLine(string Text, float Width, int SourceStart, int SourceEnd);

    private string? _text;
    public string? Text
    {
        get => _text;
        set
        {
            if (_text != value)
            {
                _text = value;
                var len = _text?.Length ?? 0;
                _selAnchor = Math.Clamp(_selAnchor, 0, len);
                _selCursor = Math.Clamp(_selCursor, 0, len);
                InvalidateMeasure();
            }
        }
    }

    private bool _wordWrap = true;
    public bool WordWrap
    {
        get => _wordWrap;
        set
        {
            if (_wordWrap != value)
            {
                _wordWrap = value;
                RectClipContent = _clipText || _wordWrap;
                InvalidateMeasure();
            }
        }
    }

    private bool _selectable = true;
    public bool Selectable
    {
        get => _selectable;
        set
        {
            if (_selectable == value)
                return;

            _selectable = value;
            if (!_selectable)
                ClearSelection();
            UpdateInteractiveCursor();
        }
    }

    public Color? FontColorOverride { get; set; }
    public Font? FontOverride { get; set; }

    /// <summary>
    /// Controls text alignment within this label's arranged bounds independently of
    /// <see cref="Control.HorizontalAlignment"/> so clipped labels can stay stretched to fill
    /// their parent without collapsing to zero width.
    /// </summary>
    public HAlignment? TextAlignment { get; set; }

    private bool _clipText;
    public bool ClipText
    {
        get => _clipText;
        set
        {
            if (_clipText != value)
            {
                _clipText = value;
                RectClipContent = _clipText || _wordWrap;
                InvalidateMeasure();
            }
        }
    }

    private int _selAnchor;
    private int _selCursor;
    private bool _draggingSelection;
    private TimeSpan _lastClickTime;
    private Vector2 _lastClickPos;

    public int SelectionStart => Math.Min(_selAnchor, _selCursor);
    public int SelectionEnd => Math.Max(_selAnchor, _selCursor);
    public bool HasSelection => _selAnchor != _selCursor && !string.IsNullOrEmpty(_text);

    public ContentLabel()
    {
        MouseFilter = MouseFilterMode.Pass;
        CanKeyboardFocus = true;
        KeyboardFocusOnClick = false;
        DefaultCursorShape = CursorShape.IBeam;
        VerticalAlignment = VAlignment.Center;
        RectClipContent = _clipText || _wordWrap;
    }

    public ContentLabel(string text) : this()
    {
        Text = text;
    }

    public string GetSelectedText()
    {
        if (!HasSelection || string.IsNullOrEmpty(_text))
            return string.Empty;

        var start = Math.Clamp(SelectionStart, 0, _text.Length);
        var end = Math.Clamp(SelectionEnd, start, _text.Length);
        return _text[start..end];
    }

    public void SelectAll()
    {
        if (string.IsNullOrEmpty(_text))
            return;

        _selAnchor = 0;
        _selCursor = _text.Length;
        InvalidateAncestorPipSurface();
    }

    public void ClearSelection()
    {
        _selAnchor = 0;
        _selCursor = 0;
        _draggingSelection = false;
    }

    private bool HasInteractiveButtonAncestor()
    {
        for (var p = Parent; p != null; p = p.Parent)
        {
            if (p is BaseButton or ContentButton or ContentCheckBox)
                return true;
        }

        return false;
    }

    private bool IsSelectionAllowed()
    {
        return _selectable &&
               !string.IsNullOrEmpty(_text) &&
               MouseFilter != MouseFilterMode.Ignore &&
               !HasInteractiveButtonAncestor();
    }

    private void UpdateInteractiveCursor()
    {
        if (HasInteractiveButtonAncestor())
        {
            MouseFilter = MouseFilterMode.Ignore;
            DefaultCursorShape = CursorShape.Arrow;
            return;
        }

        DefaultCursorShape = _selectable && MouseFilter != MouseFilterMode.Ignore
            ? CursorShape.IBeam
            : CursorShape.Arrow;
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        UpdateInteractiveCursor();
    }

    private void InvalidateAncestorPipSurface()
    {
        for (var cur = Parent; cur != null; cur = cur.Parent)
        {
            if (cur is PipScreenSurface surface && !surface.Disposed)
            {
                surface.InvalidateCapture(2);
                PipSurfaceRegistry.InvalidateDevice(surface.DeviceGuid, 2);
                break;
            }
        }
    }

    private Font GetFont()
    {
        if (FontOverride != null)
            return FontOverride;

        if (TryGetStyleProperty<Font>("font", out var styleFont) && styleFont != null)
            return styleFont;

        return UserInterfaceManager.ThemeDefaults.DefaultFont;
    }

    private Color GetFontColor()
    {
        if (FontColorOverride != null)
            return FontColorOverride.Value;

        if (TryGetStyleProperty<Color>("font-color", out var styleColor))
            return styleColor;

        return Color.White;
    }

    private float GetRuneAdvance(Font font, Rune rune)
    {
        try
        {
            if (font.TryGetCharMetrics(rune, UIScale, out var metrics))
                return metrics.Advance;
        }
        catch (Exception)
        {
            // Skip glyphs whose fallback font format cannot be rasterized by FreeType.
        }

        return 0f;
    }

    private List<WrappedLine> BuildWrappedLines(Font font, string text, float maxPixelWidth, out float maxLineWidth)
    {
        var result = new List<WrappedLine>();
        var maxW = 0f;

        var wrapActive = _wordWrap && float.IsFinite(maxPixelWidth) && maxPixelWidth > 1f;
        var current = new StringBuilder();
        var currentWidth = 0f;

        var lineSourceStart = -1;
        var lastBreakIdx = -1;
        var lastBreakSourceIdx = -1;
        var widthAtLastBreak = 0f;

        void FlushLine(string lineText, float lineWidth, int srcStart, int srcEnd)
        {
            if (srcStart < 0)
                srcStart = srcEnd;
            result.Add(new WrappedLine(lineText, lineWidth, srcStart, Math.Max(srcStart, srcEnd)));
            if (lineWidth > maxW)
                maxW = lineWidth;
        }

        var sourceIdx = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeLen = rune.Utf16SequenceLength;
            if (rune.Value == '\r')
            {
                sourceIdx += runeLen;
                continue;
            }

            if (rune.Value == '\n')
            {
                FlushLine(current.ToString(), currentWidth, lineSourceStart, sourceIdx);
                current.Clear();
                currentWidth = 0f;
                lineSourceStart = -1;
                lastBreakIdx = -1;
                lastBreakSourceIdx = -1;
                widthAtLastBreak = 0f;
                sourceIdx += runeLen;
                continue;
            }

            var adv = GetRuneAdvance(font, rune);
            var isSpace = rune.Value == ' ' || rune.Value == '\t';
            var isBreakAfter = rune.Value is ',' or '/' or '|' or ';' or '-';

            if (wrapActive && current.Length > 0 && currentWidth + adv > maxPixelWidth)
            {
                if (isSpace)
                {
                    var head = current.ToString().TrimEnd();
                    FlushLine(head, currentWidth, lineSourceStart, sourceIdx);
                    current.Clear();
                    currentWidth = 0f;
                    lineSourceStart = -1;
                    lastBreakIdx = -1;
                    lastBreakSourceIdx = -1;
                    widthAtLastBreak = 0f;
                    sourceIdx += runeLen;
                    continue;
                }

                if (lastBreakIdx > 0)
                {
                    var fullStr = current.ToString();
                    var head = fullStr[..lastBreakIdx].TrimEnd();
                    var rawTail = fullStr[lastBreakIdx..];
                    var trimmedLeading = 0;
                    while (trimmedLeading < rawTail.Length && char.IsWhiteSpace(rawTail[trimmedLeading]))
                        trimmedLeading++;
                    var tail = rawTail[trimmedLeading..];

                    FlushLine(head, widthAtLastBreak, lineSourceStart, lastBreakSourceIdx);

                    current.Clear();
                    current.Append(tail);
                    currentWidth = MeasureSingleLine(font, tail);
                    lineSourceStart = tail.Length > 0 ? lastBreakSourceIdx + trimmedLeading : -1;
                    lastBreakIdx = -1;
                    lastBreakSourceIdx = -1;
                    widthAtLastBreak = 0f;

                    if (current.Length > 0 && currentWidth + adv > maxPixelWidth)
                    {
                        FlushLine(current.ToString(), currentWidth, lineSourceStart, sourceIdx);
                        current.Clear();
                        currentWidth = 0f;
                        lineSourceStart = -1;
                    }
                }
                else
                {
                    FlushLine(current.ToString(), currentWidth, lineSourceStart, sourceIdx);
                    current.Clear();
                    currentWidth = 0f;
                    lineSourceStart = -1;
                }
            }

            if (lineSourceStart < 0)
                lineSourceStart = sourceIdx;

            current.Append(rune.ToString());
            currentWidth += adv;
            sourceIdx += runeLen;

            if (isSpace || isBreakAfter)
            {
                lastBreakIdx = current.Length;
                lastBreakSourceIdx = sourceIdx;
                widthAtLastBreak = currentWidth;
            }
        }

        FlushLine(current.ToString(), currentWidth, lineSourceStart, sourceIdx);
        maxLineWidth = maxW;
        return result;
    }

    private float MeasureSingleLine(Font font, string text)
    {
        var w = 0f;
        foreach (var rune in text.EnumerateRunes())
            w += GetRuneAdvance(font, rune);
        return w;
    }

    private float ComputeTotalHeight(Font font, int lineCount)
    {
        if (lineCount <= 0)
            return 0f;

        return lineCount == 1
            ? font.GetHeight(UIScale)
            : (lineCount - 1) * font.GetLineHeight(UIScale) + font.GetHeight(UIScale);
    }

    private float ComputeSingleLineCenterY(Font font, float totalHeight)
    {
        var glyphMetrics = font.GetCharMetrics(new Rune('H'), UIScale)
                           ?? font.GetCharMetrics(new Rune('0'), UIScale);
        if (glyphMetrics is { Height: > 0 } metrics)
        {
            var glyphCenterFromTop = font.GetAscent(UIScale) - metrics.BearingY + metrics.Height * 0.5f;
            return PixelHeight * 0.5f - glyphCenterFromTop;
        }

        return Math.Max(0f, (PixelHeight - totalHeight) / 2f);
    }

    private int GetCharIndexAtPixelPosition(Vector2 localPixelPos)
    {
        if (string.IsNullOrEmpty(_text))
            return 0;

        var font = GetFont();
        var maxPixelW = _wordWrap && PixelWidth > 1
            ? (float) PixelWidth
            : float.PositiveInfinity;
        var lines = BuildWrappedLines(font, _text, maxPixelW, out _);
        if (lines.Count == 0)
            return 0;

        var totalHeight = ComputeTotalHeight(font, lines.Count);
        var lineHeight = MathF.Max(1f, font.GetLineHeight(UIScale));
        var startY = VerticalAlignment switch
        {
            VAlignment.Top => 0f,
            VAlignment.Bottom => Math.Max(0f, PixelHeight - totalHeight),
            _ => lines.Count == 1
                ? ComputeSingleLineCenterY(font, totalHeight)
                : Math.Max(0f, (PixelHeight - totalHeight) / 2f)
        };

        var lineIdx = Math.Clamp((int) MathF.Floor((localPixelPos.Y - startY) / lineHeight), 0, lines.Count - 1);
        var line = lines[lineIdx];

        var textAlign = TextAlignment ?? HorizontalAlignment;
        var posX = textAlign switch
        {
            HAlignment.Center => Math.Max(0f, (PixelWidth - line.Width) / 2f),
            HAlignment.Right => Math.Max(0f, PixelWidth - line.Width),
            _ => 0f
        };

        var relX = localPixelPos.X - posX;
        if (relX <= 0f)
            return Math.Clamp(line.SourceStart, 0, _text.Length);

        var accum = 0f;
        var offsetInLine = 0;
        foreach (var rune in line.Text.EnumerateRunes())
        {
            var adv = GetRuneAdvance(font, rune);
            if (relX < accum + adv * 0.5f)
                return Math.Clamp(line.SourceStart + offsetInLine, 0, _text.Length);

            accum += adv;
            offsetInLine += rune.Utf16SequenceLength;
        }

        return Math.Clamp(line.SourceEnd, 0, _text.Length);
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);

        if (args.Function == EngineKeyFunctions.UIClick)
        {
            if (!IsSelectionAllowed())
                return;

            GrabKeyboardFocus();
            var now = IoCManager.Resolve<IGameTiming>().RealTime;
            var isDoubleClick = (now - _lastClickTime).TotalSeconds <= 0.35 &&
                                Vector2.Distance(args.RelativePixelPosition, _lastClickPos) <= 8f;
            _lastClickTime = now;
            _lastClickPos = args.RelativePixelPosition;

            if (isDoubleClick)
            {
                SelectAll();
                _draggingSelection = false;
            }
            else
            {
                var idx = GetCharIndexAtPixelPosition(args.RelativePixelPosition);
                _selAnchor = idx;
                _selCursor = idx;
                _draggingSelection = true;
                InvalidateAncestorPipSurface();
            }

            args.Handle();
            return;
        }

        if (!HasKeyboardFocus() || string.IsNullOrEmpty(_text))
            return;

        if (args.Function == EngineKeyFunctions.TextSelectAll)
        {
            SelectAll();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextCopy)
        {
            var toCopy = HasSelection ? GetSelectedText() : _text;
            if (!string.IsNullOrEmpty(toCopy))
                IoCManager.Resolve<IClipboardManager>().SetText(toCopy);
            args.Handle();
        }
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);
        if (!_draggingSelection || string.IsNullOrEmpty(_text))
            return;

        var idx = GetCharIndexAtPixelPosition(args.RelativePixelPosition);
        if (idx != _selCursor)
        {
            _selCursor = idx;
            InvalidateAncestorPipSurface();
        }
    }

    protected override void KeyBindUp(GUIBoundKeyEventArgs args)
    {
        base.KeyBindUp(args);
        if (args.Function == EngineKeyFunctions.UIClick && _draggingSelection)
        {
            _draggingSelection = false;
            args.Handle();
        }
    }

    protected override void KeyboardFocusExited()
    {
        base.KeyboardFocusExited();
        ClearSelection();
        InvalidateAncestorPipSurface();
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        if (string.IsNullOrEmpty(Text))
            return Vector2.Zero;

        var font = GetFont();
        var maxPixelW = _wordWrap && float.IsFinite(availableSize.X) && availableSize.X > 0f
            ? availableSize.X * UIScale
            : float.PositiveInfinity;

        var lines = BuildWrappedLines(font, Text, maxPixelW, out var maxLineWidth);
        var height = ComputeTotalHeight(font, lines.Count) / UIScale;
        var naturalWidth = maxLineWidth / UIScale;
        float width;
        if (ClipText)
        {
            // When stretched, report 0 so clipped labels never blow out parent layouts.
            // When non-stretched (Left/Center/Right), clamp to available width so Control.Arrange
            // does not collapse the label box to 0px and clip away all text!
            width = HorizontalAlignment == HAlignment.Stretch
                ? 0f
                : float.IsFinite(availableSize.X)
                    ? MathF.Min(naturalWidth, MathF.Max(0f, availableSize.X))
                    : naturalWidth;
        }
        else
        {
            width = naturalWidth;
        }

        if (_wordWrap && float.IsFinite(availableSize.X) && availableSize.X > 0f)
            width = MathF.Min(width, availableSize.X);

        return new Vector2(width, height);
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        RectClipContent = ClipText || _wordWrap;
        base.Draw(handle);

        if (string.IsNullOrEmpty(Text))
            return;

        var font = GetFont();
        var color = GetFontColor();
        var maxPixelW = _wordWrap && PixelWidth > 1
            ? (float) PixelWidth
            : float.PositiveInfinity;

        var lines = BuildWrappedLines(font, Text, maxPixelW, out _);
        var totalHeight = ComputeTotalHeight(font, lines.Count);
        var lineHeight = font.GetLineHeight(UIScale);

        var startY = VerticalAlignment switch
        {
            VAlignment.Top => 0f,
            VAlignment.Bottom => Math.Max(0f, PixelHeight - totalHeight),
            _ => lines.Count == 1
                ? ComputeSingleLineCenterY(font, totalHeight)
                : Math.Max(0f, (PixelHeight - totalHeight) / 2f)
        };

        var hasSel = HasSelection && HasKeyboardFocus();
        var selStart = SelectionStart;
        var selEnd = SelectionEnd;
        var selHighlightColor = Color.FromHex("#0088BB77");

        var textAlign = TextAlignment ?? HorizontalAlignment;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Text.Length == 0)
                continue;

            var posX = textAlign switch
            {
                HAlignment.Center => Math.Max(0f, (PixelWidth - line.Width) / 2f),
                HAlignment.Right => Math.Max(0f, PixelWidth - line.Width),
                _ => 0f
            };
            var lineY = startY + i * lineHeight;

            if (hasSel)
            {
                var ovStart = Math.Max(selStart, line.SourceStart);
                var ovEnd = Math.Min(selEnd, line.SourceEnd);
                if (ovEnd > ovStart)
                {
                    var localStart = Math.Clamp(ovStart - line.SourceStart, 0, line.Text.Length);
                    var localEnd = Math.Clamp(ovEnd - line.SourceStart, localStart, line.Text.Length);
                    if (localEnd > localStart)
                    {
                        var x0 = posX + MeasureSingleLine(font, line.Text[..localStart]);
                        var x1 = posX + MeasureSingleLine(font, line.Text[..localEnd]);
                        handle.DrawRect(new UIBox2(x0, lineY, x1, lineY + lineHeight), selHighlightColor);
                    }
                }
            }

            handle.DrawString(font, new Vector2(posX, lineY), line.Text, UIScale, color);
        }
    }
}
