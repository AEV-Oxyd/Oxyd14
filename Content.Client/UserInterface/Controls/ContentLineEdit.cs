using System.Linq;
using System.Numerics;
using System.Text;
using Content.Client._Oxyd.Computers.ScreenSharing;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.IoC;

namespace Content.Client.UserInterface.Controls;

/// <summary>
/// A line edit control derived from <see cref="ContentControl"/> that properly handles keyboard focus,
/// typing, text selection, clipboard copy/paste, and input relaying from remote screen streams.
/// </summary>
public class ContentLineEdit : ContentControl
{
    public class LineEditEventArgs : EventArgs
    {
        public ContentLineEdit LineEdit { get; }
        public string Text { get; }

        public LineEditEventArgs(ContentLineEdit lineEdit, string text)
        {
            LineEdit = lineEdit;
            Text = text;
        }
    }

    private string _text = string.Empty;
    public string Text
    {
        get => _text;
        set
        {
            var old = _text;
            _text = value ?? string.Empty;
            _cursorPos = Math.Clamp(_cursorPos, 0, _text.Length);
            _selectionAnchor = _cursorPos;
            if (old != _text)
            {
                OnTextChanged?.Invoke(new LineEditEventArgs(this, _text));
                InvalidateMeasure();
            }
        }
    }

    public string? PlaceHolder { get; set; }

    private bool _editable = true;
    public bool Editable
    {
        get => _editable;
        set
        {
            if (_editable == value)
                return;

            _editable = value;
            if (HasKeyboardFocus())
            {
                if (_editable)
                    Root?.Window?.TextInputStart();
                else
                    Root?.Window?.TextInputStop();
            }
        }
    }

    public Font? FontOverride { get; set; }

    /// <summary>
    /// Resolves the active font for measuring and drawing text, following ContentLabel's stylesheet lookup.
    /// </summary>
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

    private int _cursorPos;
    private int _selectionAnchor;
    private bool _mouseSelecting;
    private float _drawOffset;
    private bool _caretBlink;
    private float _caretTimer;

    public int CursorPosition => _cursorPos;
    public int SelectionStart => Math.Min(_cursorPos, _selectionAnchor);
    public int SelectionEnd => Math.Max(_cursorPos, _selectionAnchor);
    public int SelectionLength => Math.Abs(_cursorPos - _selectionAnchor);
    public bool HasSelection => _cursorPos != _selectionAnchor;

    public event Action<LineEditEventArgs>? OnTextEntered;
    public event Action<LineEditEventArgs>? OnTextChanged;
    public event Action<LineEditEventArgs>? OnFocusExit;
    public event Action<LineEditEventArgs>? OnCancelRequested;

    public ContentLineEdit()
    {
        MouseFilter = MouseFilterMode.Stop;
        CanKeyboardFocus = true;
        KeyboardFocusOnClick = true;
        DefaultCursorShape = CursorShape.IBeam;
        MinHeight = 24;
    }

    public string GetSelectedText()
    {
        if (!HasSelection || _text.Length == 0)
            return string.Empty;

        var start = Math.Clamp(SelectionStart, 0, _text.Length);
        var end = Math.Clamp(SelectionEnd, start, _text.Length);
        return _text[start..end];
    }

    public void SelectAll()
    {
        _selectionAnchor = 0;
        _cursorPos = _text.Length;
        ResetCaretBlink();
    }

    public void Clear()
    {
        Text = string.Empty;
        _cursorPos = 0;
        _selectionAnchor = 0;
        _drawOffset = 0f;
    }

    private void SetTextPreservingSelection(string newText, int newCursor, int newAnchor)
    {
        var old = _text;
        _text = newText;
        _cursorPos = Math.Clamp(newCursor, 0, _text.Length);
        _selectionAnchor = Math.Clamp(newAnchor, 0, _text.Length);
        if (old != _text)
        {
            OnTextChanged?.Invoke(new LineEditEventArgs(this, _text));
            InvalidateMeasure();
        }
    }

    private void ReplaceSelection(string replacement)
    {
        var start = SelectionStart;
        var end = SelectionEnd;
        var nextText = _text[..start] + replacement + _text[end..];
        var nextPos = start + replacement.Length;
        SetTextPreservingSelection(nextText, nextPos, nextPos);
    }

    private int GetCharIndexAtLocalX(float localPixelX)
    {
        if (string.IsNullOrEmpty(_text))
            return 0;

        var font = ActiveFont;
        var padding = 6f * UIScale;
        var targetX = localPixelX - padding + _drawOffset;
        if (targetX <= 0f)
            return 0;

        var accum = 0f;
        var utf16Index = 0;
        foreach (var rune in _text.EnumerateRunes())
        {
            var adv = 0f;
            try
            {
                if (font.TryGetCharMetrics(rune, UIScale, out var metrics))
                    adv = metrics.Advance;
            }
            catch (Exception)
            {
                // Skip unrasterizable glyph metrics.
            }

            if (targetX < accum + adv * 0.5f)
                return utf16Index;

            accum += adv;
            utf16Index += rune.Utf16SequenceLength;
        }

        return _text.Length;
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

    private void ResetCaretBlink()
    {
        _caretBlink = true;
        _caretTimer = 0f;
        InvalidateAncestorPipSurface();
    }

    protected override void KeyboardFocusEntered()
    {
        base.KeyboardFocusEntered();

        ResetCaretBlink();

        if (_editable)
            Root?.Window?.TextInputStart();
    }

    protected override void KeyboardFocusExited()
    {
        base.KeyboardFocusExited();

        _mouseSelecting = false;
        _caretBlink = false;
        Root?.Window?.TextInputStop();
        InvalidateAncestorPipSurface();
        OnFocusExit?.Invoke(new LineEditEventArgs(this, _text));
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);

        if (args.Function == EngineKeyFunctions.UIClick)
        {
            GrabKeyboardFocus();
            var idx = GetCharIndexAtLocalX(args.RelativePixelPosition.X);
            _cursorPos = idx;
            _selectionAnchor = idx;
            _mouseSelecting = true;
            ResetCaretBlink();
            args.Handle();
            return;
        }

        if (!HasKeyboardFocus())
            return;

        if (args.Function == EngineKeyFunctions.TextReleaseFocus)
        {
            OnCancelRequested?.Invoke(new LineEditEventArgs(this, _text));
            ReleaseKeyboardFocus();
            InvalidateAncestorPipSurface();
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
            {
                ReplaceSelection(string.Empty);
                ResetCaretBlink();
            }
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextCursorLeft || args.Function == EngineKeyFunctions.TextCursorSelectLeft)
        {
            var selecting = args.Function == EngineKeyFunctions.TextCursorSelectLeft;
            if (!selecting && HasSelection)
            {
                _cursorPos = SelectionStart;
                _selectionAnchor = _cursorPos;
            }
            else
            {
                if (_cursorPos > 0)
                    _cursorPos--;
                if (!selecting)
                    _selectionAnchor = _cursorPos;
            }
            ResetCaretBlink();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextCursorRight || args.Function == EngineKeyFunctions.TextCursorSelectRight)
        {
            var selecting = args.Function == EngineKeyFunctions.TextCursorSelectRight;
            if (!selecting && HasSelection)
            {
                _cursorPos = SelectionEnd;
                _selectionAnchor = _cursorPos;
            }
            else
            {
                if (_cursorPos < _text.Length)
                    _cursorPos++;
                if (!selecting)
                    _selectionAnchor = _cursorPos;
            }
            ResetCaretBlink();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextCursorBegin || args.Function == EngineKeyFunctions.TextCursorSelectBegin)
        {
            _cursorPos = 0;
            if (args.Function == EngineKeyFunctions.TextCursorBegin)
                _selectionAnchor = _cursorPos;
            ResetCaretBlink();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextCursorEnd || args.Function == EngineKeyFunctions.TextCursorSelectEnd)
        {
            _cursorPos = _text.Length;
            if (args.Function == EngineKeyFunctions.TextCursorEnd)
                _selectionAnchor = _cursorPos;
            ResetCaretBlink();
            args.Handle();
            return;
        }

        if (!_editable)
            return;

        if (args.Function == EngineKeyFunctions.TextPaste)
        {
            async void DoPaste()
            {
                var clipboard = IoCManager.Resolve<IClipboardManager>();
                var clipText = await clipboard.GetText();
                if (Disposed || !Editable || string.IsNullOrEmpty(clipText))
                    return;

                var filtered = new string(clipText.Where(c => !char.IsControl(c)).ToArray());
                if (string.IsNullOrEmpty(filtered))
                    return;

                ReplaceSelection(filtered);
                ResetCaretBlink();
            }

            DoPaste();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextSubmit || args.Function == EngineKeyFunctions.TextNewline)
        {
            OnTextEntered?.Invoke(new LineEditEventArgs(this, _text));
            InvalidateAncestorPipSurface();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextBackspace)
        {
            if (HasSelection)
            {
                ReplaceSelection(string.Empty);
            }
            else if (_cursorPos > 0 && _text.Length > 0)
            {
                var nextPos = _cursorPos - 1;
                SetTextPreservingSelection(_text.Remove(nextPos, 1), nextPos, nextPos);
            }
            ResetCaretBlink();
            args.Handle();
            return;
        }

        if (args.Function == EngineKeyFunctions.TextDelete)
        {
            if (HasSelection)
            {
                ReplaceSelection(string.Empty);
            }
            else if (_cursorPos < _text.Length)
            {
                SetTextPreservingSelection(_text.Remove(_cursorPos, 1), _cursorPos, _cursorPos);
            }
            ResetCaretBlink();
            args.Handle();
            return;
        }
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);
        if (!_mouseSelecting)
            return;

        var idx = GetCharIndexAtLocalX(args.RelativePixelPosition.X);
        if (idx != _cursorPos)
        {
            _cursorPos = idx;
            ResetCaretBlink();
        }
    }

    protected override void KeyBindUp(GUIBoundKeyEventArgs args)
    {
        base.KeyBindUp(args);

        if (args.Function == EngineKeyFunctions.UIClick)
        {
            _mouseSelecting = false;
            args.Handle();
        }
    }

    protected override void TextEntered(GUITextEnteredEventArgs args)
    {
        base.TextEntered(args);

        if (!Editable || string.IsNullOrEmpty(args.Text))
            return;

        var filtered = new string(args.Text.Where(c => !char.IsControl(c)).ToArray());
        if (string.IsNullOrEmpty(filtered))
            return;

        ReplaceSelection(filtered);
        ResetCaretBlink();
    }

    protected override void FrameUpdate(Robust.Shared.Timing.FrameEventArgs args)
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

    protected override void EnteredTree()
    {
        base.EnteredTree();
        RectClipContent = true;
    }

    protected override void StylePropertiesChanged()
    {
        base.StylePropertiesChanged();
        InvalidateMeasure();
    }

    private Vector2 MeasureString(Font font, string text)
    {
        var width = 0f;
        foreach (var rune in text.EnumerateRunes())
        {
            if (font.TryGetCharMetrics(rune, UIScale, out var metrics))
            {
                width += metrics.Advance;
            }
        }

        return new Vector2(width, font.GetHeight(UIScale));
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        var font = ActiveFont;
        var textToMeasure = string.IsNullOrEmpty(_text) ? (PlaceHolder ?? "A") : _text;
        var dim = MeasureString(font, textToMeasure);
        var minWidth = HorizontalExpand ? 60f : Math.Clamp((dim.X + 16) / UIScale, 60f, 180f);
        return new Vector2(minWidth, MathF.Max((dim.Y + 8) / UIScale, MinHeight));
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        var box = PixelSizeBox;
        var hasFocus = HasKeyboardFocus();

        var bgColor = Color.FromHex("#0A0E17");
        var borderColor = hasFocus ? Color.FromHex("#00D4FF") : Color.FromHex("#2C3A4D");

        handle.DrawRect(box, bgColor, filled: true);

        var font = ActiveFont;
        var padding = 6f * UIScale;
        var textY = Math.Max(0f, (PixelHeight - font.GetHeight(UIScale)) / 2f);
        var textBeforeCursor = _text.Substring(0, Math.Clamp(_cursorPos, 0, _text.Length));
        var cursorOffset = MeasureString(font, textBeforeCursor).X;
        var totalWidth = MeasureString(font, _text).X;
        var innerWidth = MathF.Max(1f, PixelWidth - padding * 2f);

        if (totalWidth <= innerWidth)
        {
            _drawOffset = 0f;
        }
        else
        {
            _drawOffset = Math.Clamp(_drawOffset, 0f, MathF.Max(0f, totalWidth - innerWidth));
            if (cursorOffset < _drawOffset)
                _drawOffset = cursorOffset;
            else if (cursorOffset > _drawOffset + innerWidth)
                _drawOffset = cursorOffset - innerWidth;
        }

        if (string.IsNullOrEmpty(_text))
        {
            if (!string.IsNullOrEmpty(PlaceHolder))
            {
                handle.DrawString(font, new Vector2(padding, textY), PlaceHolder, UIScale, Color.FromHex("#5A6A7A"));
            }
        }
        else
        {
            if (hasFocus && HasSelection)
            {
                var selStart = Math.Clamp(SelectionStart, 0, _text.Length);
                var selEnd = Math.Clamp(SelectionEnd, selStart, _text.Length);
                var selStartX = padding + MeasureString(font, _text[..selStart]).X - _drawOffset;
                var selEndX = padding + MeasureString(font, _text[..selEnd]).X - _drawOffset;
                if (selEndX > selStartX)
                    handle.DrawRect(new UIBox2(selStartX, 3, selEndX, PixelHeight - 3), Color.FromHex("#0088BB77"));
            }

            handle.DrawString(font, new Vector2(padding - _drawOffset, textY), _text, UIScale, Color.FromHex("#E0F7FA"));
        }

        if (hasFocus && _caretBlink)
        {
            var caretX = padding + cursorOffset - _drawOffset;
            handle.DrawRect(new UIBox2(caretX, 4, caretX + 1.5f, PixelHeight - 4), Color.FromHex("#00D4FF"));
        }

        handle.DrawRect(box, borderColor, filled: false);
    }
}
