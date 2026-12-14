using System.Globalization;
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Shared.Input;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Compact numeric value chip supporting:
/// - Mouse-wheel stepping with debounced server commits and anti-rubber-band hold windows
///   so continuous multi-step scrolling is never overwritten by in-flight server states.
/// - Left-click inline manual numeric editing (Enter or focus-exit commits, Escape cancels).
/// - Right-click quick ON/OFF toggle (and scroll-below-min OFF) for optional bounds.
/// </summary>
public sealed class ScrollNumberChip : ContentControl
{
    private const double ScrollDebounceSeconds = 0.14;
    private const double ServerHoldSeconds = 1.25;

    private readonly IGameTiming _timing;
    private readonly ContentLineEdit _editor;

    public string Label { get; set; }
    public string Unit { get; set; }
    public string Format { get; set; }
    public float Value { get; private set; }
    public float MinValue { get; set; }
    public float MaxValue { get; set; }
    public float Step { get; set; }
    public float EnableDefaultValue { get; set; }
    public bool OptionalEnabled { get; set; }
    public bool BoundEnabled { get; private set; }
    public Color AccentColor { get; set; } = Color.FromHex("#2CA8CC");

    private bool _disabled;
    public bool Disabled
    {
        get => _disabled;
        set
        {
            if (_disabled == value)
                return;

            _disabled = value;
            _editor.Editable = !value;
            if (_disabled && _isEditing)
                CancelEdit();
        }
    }

    public bool IsEditing => _isEditing;
    public ContentLineEdit Editor => _editor;
    public bool HasLocalOverride => _isEditing || _hasPendingSend || _timing.CurTime < _holdUntil;

    public event Action<bool, float>? OnValueChanged;
    public event Action<bool, float>? OnValueCommitted;

    private bool _hovered;
    private bool _isEditing;
    private bool _cancelling;
    private bool _hasPendingSend;
    private TimeSpan _nextSendTime;
    private TimeSpan _holdUntil;

    public ScrollNumberChip(
        string label,
        float value,
        float minValue,
        float maxValue,
        float step,
        string unit = "",
        string format = "0.#",
        bool optionalEnabled = false,
        bool boundEnabled = true,
        float? enableDefaultValue = null)
    {
        _timing = IoCManager.Resolve<IGameTiming>();

        Label = label;
        Value = Math.Clamp(value, minValue, maxValue);
        MinValue = minValue;
        MaxValue = maxValue;
        Step = MathF.Max(0.01f, step);
        Unit = unit;
        Format = format;
        OptionalEnabled = optionalEnabled;
        BoundEnabled = !optionalEnabled || boundEnabled;
        EnableDefaultValue = enableDefaultValue ?? Math.Clamp(value > minValue ? value : minValue + Step, minValue, maxValue);

        MouseFilter = MouseFilterMode.Stop;
        MinHeight = 22f;

        _editor = new ContentLineEdit
        {
            Name = "ScrollNumberInput",
            Visible = false,
            MinHeight = 20f,
            MinWidth = 52f,
            PlaceHolder = OptionalEnabled ? "num / off" : "num"
        };
        _editor.OnTextEntered += _ =>
        {
            CommitEdit(sendNow: true);
            _editor.ReleaseKeyboardFocus();
        };
        _editor.OnCancelRequested += _ => CancelEdit();
        _editor.OnFocusExit += _ =>
        {
            if (_isEditing && !_cancelling)
                CommitEdit(sendNow: true);
        };
        AddChild(_editor);

        UpdateTooltip();
    }

    public bool ShowLabelPrefix { get; set; } = true;

    public string ValueText =>
        OptionalEnabled && !BoundEnabled
            ? "OFF"
            : $"{Value.ToString(Format, CultureInfo.InvariantCulture)}{Unit}";

    public string DisplayText =>
        ShowLabelPrefix
            ? $"{Label}: {ValueText}"
            : ValueText;

    public void ApplyServerValue(bool enabled, float value)
    {
        var normEnabled = !OptionalEnabled || enabled;
        var normVal = Math.Clamp(value, MinValue, MaxValue);

        if (_isEditing || _hasPendingSend)
            return;

        if (_timing.CurTime < _holdUntil)
        {
            var tol = MathF.Max(0.15f, Step * 0.05f);
            var matches = BoundEnabled == normEnabled && (!normEnabled || MathF.Abs(Value - normVal) <= tol);
            if (!matches)
                return;

            _holdUntil = TimeSpan.Zero;
        }

        if (BoundEnabled != normEnabled || MathF.Abs(Value - normVal) > 0.0001f)
        {
            BoundEnabled = normEnabled;
            Value = normVal;
            UpdateTooltip();
            InvalidateMeasure();
        }
    }

    public void BeginEdit()
    {
        if (Disabled || _isEditing)
            return;

        _isEditing = true;
        _cancelling = false;
        _editor.Editable = true;
        _editor.Text = OptionalEnabled && !BoundEnabled
            ? string.Empty
            : Value.ToString(Format, CultureInfo.InvariantCulture);
        _editor.Visible = true;
        _editor.GrabKeyboardFocus();
        InvalidateMeasure();
        InvalidateArrange();
    }

    public void CommitEdit(bool sendNow = true)
    {
        if (!_isEditing)
            return;

        _isEditing = false;
        _editor.Visible = false;

        var raw = (_editor.Text ?? string.Empty).Trim().Replace(',', '.');
        var changed = false;

        if (OptionalEnabled && (string.IsNullOrEmpty(raw) || raw.Equals("off", StringComparison.OrdinalIgnoreCase)))
        {
            if (BoundEnabled)
            {
                BoundEnabled = false;
                changed = true;
            }
        }
        else if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && float.IsFinite(parsed))
        {
            var clamped = Math.Clamp(parsed, MinValue, MaxValue);
            if (!BoundEnabled || MathF.Abs(clamped - Value) > 0.0001f)
            {
                BoundEnabled = true;
                Value = clamped;
                changed = true;
            }
        }

        UpdateTooltip();
        InvalidateMeasure();
        InvalidateArrange();

        if (!changed)
            return;

        if (sendNow)
            CommitImmediate();
        else
            OnValueChanged?.Invoke(BoundEnabled, Value);
    }

    public void CancelEdit()
    {
        if (!_isEditing)
            return;

        _cancelling = true;
        _isEditing = false;
        _editor.Visible = false;
        _cancelling = false;
        InvalidateMeasure();
        InvalidateArrange();
    }

    public void ClearLocalHold()
    {
        if (_isEditing)
            CancelEdit();
        _hasPendingSend = false;
        _holdUntil = TimeSpan.Zero;
    }

    public void FlushPending()
    {
        if (_isEditing)
        {
            CommitEdit(sendNow: true);
            return;
        }

        if (!_hasPendingSend)
            return;

        _hasPendingSend = false;
        _holdUntil = _timing.CurTime + TimeSpan.FromSeconds(ServerHoldSeconds);
        OnValueCommitted?.Invoke(BoundEnabled, Value);
    }

    private void CommitImmediate()
    {
        _hasPendingSend = false;
        _holdUntil = _timing.CurTime + TimeSpan.FromSeconds(ServerHoldSeconds);
        OnValueChanged?.Invoke(BoundEnabled, Value);
        OnValueCommitted?.Invoke(BoundEnabled, Value);
    }

    private void UpdateTooltip()
    {
        var offNote = OptionalEnabled ? "\nRight-click or scroll below min to toggle OFF" : string.Empty;
        ToolTip = $"{Label}: {ValueText}\nScroll wheel (±{Step.ToString(Format, CultureInfo.InvariantCulture)}{Unit}) | Click to type a number{offNote}";
    }

    public void AdjustBySteps(int deltaSteps)
    {
        if (Disabled || deltaSteps == 0)
            return;

        if (_isEditing)
            CommitEdit(sendNow: false);

        var changed = false;
        if (OptionalEnabled && !BoundEnabled)
        {
            if (deltaSteps > 0)
            {
                BoundEnabled = true;
                Value = Math.Clamp(EnableDefaultValue, MinValue, MaxValue);
                changed = true;
            }
        }
        else
        {
            var next = Value + deltaSteps * Step;
            if (OptionalEnabled && deltaSteps < 0 && next < MinValue - 0.0001f)
            {
                BoundEnabled = false;
                changed = true;
            }
            else
            {
                next = Math.Clamp(MathF.Round(next / Step) * Step, MinValue, MaxValue);
                if (MathF.Abs(next - Value) > 0.0001f || (OptionalEnabled && !BoundEnabled))
                {
                    BoundEnabled = true;
                    Value = next;
                    changed = true;
                }
            }
        }

        if (!changed)
            return;

        UpdateTooltip();
        InvalidateMeasure();
        OnValueChanged?.Invoke(BoundEnabled, Value);

        _hasPendingSend = true;
        _nextSendTime = _timing.CurTime + TimeSpan.FromSeconds(ScrollDebounceSeconds);
        _holdUntil = _timing.CurTime + TimeSpan.FromSeconds(ServerHoldSeconds);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);

        if (_hasPendingSend && _timing.CurTime >= _nextSendTime)
        {
            _hasPendingSend = false;
            _holdUntil = _timing.CurTime + TimeSpan.FromSeconds(ServerHoldSeconds);
            OnValueCommitted?.Invoke(BoundEnabled, Value);
        }
    }

    protected override void ExitedTree()
    {
        FlushPending();
        base.ExitedTree();
    }

    protected override void MouseEntered()
    {
        base.MouseEntered();
        _hovered = true;
    }

    protected override void MouseExited()
    {
        base.MouseExited();
        _hovered = false;
    }

    protected override void MouseWheel(GUIMouseWheelEventArgs args)
    {
        base.MouseWheel(args);
        if (Disabled || args.Delta.Y == 0f)
            return;

        AdjustBySteps(args.Delta.Y > 0f ? 1 : -1);
        args.Handle();
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);
        if (Disabled)
            return;

        if (args.Function == EngineKeyFunctions.UIClick)
        {
            BeginEdit();
            args.Handle();
        }
        else if (args.Function == EngineKeyFunctions.UIRightClick && OptionalEnabled)
        {
            if (_isEditing)
                CancelEdit();

            if (BoundEnabled)
            {
                BoundEnabled = false;
            }
            else
            {
                BoundEnabled = true;
                Value = Math.Clamp(Value > MinValue ? Value : EnableDefaultValue, MinValue, MaxValue);
            }

            UpdateTooltip();
            InvalidateMeasure();
            CommitImmediate();
            args.Handle();
        }
    }

    private Font ResolveFont()
    {
        return TryGetStyleProperty<Font>("font", out var styleFont) && styleFont != null
            ? styleFont
            : UserInterfaceManager.ThemeDefaults.DefaultFont;
    }

    private float MeasureLogicalTextWidth(Font font, string text)
    {
        var w = 0f;
        foreach (var rune in text.EnumerateRunes())
        {
            if (font.TryGetCharMetrics(rune, UIScale, out var m))
                w += m.Advance;
        }
        var scale = MathF.Max(0.1f, UIScale);
        return w > 0f ? w / scale : text.Length * 7f;
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        var font = ResolveFont();
        var scale = MathF.Max(0.1f, UIScale);
        var baseH = MathF.Max(MinHeight, (font.GetHeight(UIScale) / scale) + 6f);

        if (_isEditing)
        {
            var prefixW = ShowLabelPrefix ? MeasureLogicalTextWidth(font, $"{Label}:") : 0f;
            _editor.Measure(new Vector2(MathF.Max(56f, availableSize.X - prefixW - 14f), baseH));
            var editW = MathF.Max(58f, _editor.DesiredSize.X);
            var desiredEditW = MathF.Max(MinWidth, prefixW + editW + (ShowLabelPrefix ? 16f : 8f));
            if (float.IsFinite(MaxWidth) && MaxWidth > 0f)
                desiredEditW = MathF.Min(desiredEditW, MaxWidth);
            return new Vector2(desiredEditW, MathF.Max(baseH, _editor.DesiredSize.Y + 2f));
        }

        var measuredTextW = MeasureLogicalTextWidth(font, DisplayText);
        var logicalW = MathF.Max(MinWidth, measuredTextW + 16f);
        if (float.IsFinite(MaxWidth) && MaxWidth > 0f)
            logicalW = MathF.Min(logicalW, MaxWidth);
        return new Vector2(logicalW, baseH);
    }

    protected override Vector2 ArrangeOverride(Vector2 finalSize)
    {
        if (_isEditing)
        {
            var font = ResolveFont();
            var editLeft = ShowLabelPrefix
                ? MathF.Min(finalSize.X - 30f, MeasureLogicalTextWidth(font, $"{Label}:") + 10f)
                : 5f;
            var editRight = MathF.Max(editLeft + 24f, finalSize.X - 2f);
            _editor.Arrange(new UIBox2(editLeft, 1f, editRight, MathF.Max(18f, finalSize.Y - 1f)));
        }

        return finalSize;
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        var rect = PixelSizeBox;
        var active = !Disabled && (_isEditing || !OptionalEnabled || BoundEnabled);
        var bg = Disabled
            ? Color.FromHex("#141920")
            : !active
                ? (_hovered ? Color.FromHex("#18222C") : Color.FromHex("#10161E"))
                : (_isEditing || _hovered ? Color.FromHex("#153447") : Color.FromHex("#0D2130"));
        var border = Disabled
            ? Color.FromHex("#242C36")
            : !active
                ? Color.FromHex("#2B3B48")
                : (_isEditing || _hovered ? Color.FromHex("#33D6FF") : AccentColor.WithAlpha(0.75f));
        var fg = Disabled
            ? Color.FromHex("#5C6B78")
            : !active
                ? Color.FromHex("#7B8E9D")
                : Color.FromHex("#ECF9FF");

        handle.DrawRect(rect, bg, filled: true);
        if (active)
        {
            var barW = MathF.Max(2f, 3f * UIScale);
            handle.DrawRect(new UIBox2(rect.Left + 1f, rect.Top + 1f, rect.Left + 1f + barW, rect.Bottom - 1f), AccentColor, filled: true);
        }
        handle.DrawRect(rect, border, filled: false);

        if (_isEditing && !ShowLabelPrefix)
            return;

        var font = ResolveFont();
        var text = _isEditing ? $"{Label}:" : DisplayText;
        var dims = handle.GetDimensions(font, text, UIScale);
        var tx = ShowLabelPrefix
            ? MathF.Floor(rect.Left + 7f * UIScale)
            : MathF.Floor(MathF.Max(rect.Left + 6f * UIScale, (PixelWidth - dims.X) * 0.5f));
        var ty = MathF.Floor(MathF.Max(1f, (PixelHeight - dims.Y) * 0.5f));
        handle.DrawString(font, new Vector2(tx, ty), text, UIScale, fg);
    }
}

/// <summary>
/// Compact progress bar derived from <see cref="ContentControl"/> for fabrication &amp; vitals progress.
/// </summary>
public sealed class ContentProgressBar : ContentControl
{
    public float Value { get; set; }
    public string OverlayText { get; set; } = string.Empty;
    public Color BackgroundColor { get; set; } = Color.FromHex("#0A121C");
    public Color BorderColor { get; set; } = Color.FromHex("#24526E");
    public Color FillColor { get; set; } = Color.FromHex("#1992B8");

    public ContentProgressBar()
    {
        MouseFilter = MouseFilterMode.Ignore;
        MinHeight = 18;
        HorizontalExpand = true;
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        var w = float.IsFinite(availableSize.X) ? MathF.Max(MinWidth, availableSize.X) : MathF.Max(MinWidth, 120f);
        return new Vector2(w, MathF.Max(MinHeight, 18f));
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        var rect = PixelSizeBox;
        handle.DrawRect(rect, BackgroundColor, filled: true);

        var clamped = Math.Clamp(Value, 0f, 1f);
        if (clamped > 0f)
        {
            var fillW = MathF.Max(1f, (PixelWidth - 2f) * clamped);
            var fillRect = UIBox2.FromDimensions(new Vector2(1f, 1f), new Vector2(fillW, MathF.Max(1f, PixelHeight - 2f)));
            handle.DrawRect(fillRect, FillColor, filled: true);
        }

        handle.DrawRect(rect, BorderColor, filled: false);

        if (!string.IsNullOrEmpty(OverlayText))
        {
            var font = TryGetStyleProperty<Font>("font", out var styleFont) && styleFont != null
                ? styleFont
                : UserInterfaceManager.ThemeDefaults.DefaultFont;
            var dims = handle.GetDimensions(font, OverlayText, UIScale);
            var pos = new Vector2(
                MathF.Floor((PixelWidth - dims.X) * 0.5f),
                MathF.Floor((PixelHeight - dims.Y) * 0.5f));
            handle.DrawString(font, pos, OverlayText, UIScale, Color.FromHex("#F0FCFF"));
        }
    }
}

/// <summary>
/// Compact icon + sheet count tile matching <see cref="MaterialIconTile"/> styling,
/// used to display material costs for the currently printing recipe and available recipes.
/// </summary>
public sealed class MaterialNumberIcon : ContentBoxContainer
{
    private readonly Texture? _matIcon;
    private readonly string _materialName;
    private readonly string _sheetCountText;
    private readonly bool _isAffordable;

    public string MaterialId { get; }
    public int Amount { get; }
    public string CountText => _sheetCountText;
    public bool IsAffordable => _isAffordable;

    public MaterialNumberIcon(
        string materialId,
        string materialName,
        int amount,
        int volumePerSheet,
        Texture? icon,
        bool isAffordable = true,
        int? availableAmount = null)
    {
        MaterialId = materialId;
        _materialName = materialName;
        Amount = amount;
        _matIcon = icon;
        _isAffordable = isAffordable;
        var safeVolume = Math.Max(1, volumePerSheet);
        _sheetCountText = FormatSheetCount(amount, safeVolume);

        Name = $"LatheMatCostIcon_{materialId}";
        MinSize = new Vector2(36, 34);
        MaxSize = new Vector2(40, 34);
        MouseFilter = MouseFilterMode.Pass;

        var tooltip = $"{_materialName}: {_sheetCountText} sheets ({Amount} u)";
        if (availableAmount != null)
        {
            var availText = FormatSheetCount(availableAmount.Value, safeVolume);
            tooltip += isAffordable
                ? $"\nStored: {availText} sheets ({availableAmount.Value} u)"
                : $"\nINSUFFICIENT — Stored: {availText} sheets ({availableAmount.Value} u)";
        }

        ToolTip = tooltip;
    }

    private static string FormatSheetCount(int amount, int volumePerSheet)
    {
        if (amount % volumePerSheet == 0)
            return (amount / volumePerSheet).ToString();

        var sheets = amount / (float) volumePerSheet;
        return $"{sheets:0.#}";
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        return new Vector2(36f, 34f);
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        var rect = PixelSizeBox;
        var pad = 2f * UIScale;

        handle.DrawRect(
            rect,
            _isAffordable ? new Color(0.05f, 0.10f, 0.15f, 0.85f) : new Color(0.18f, 0.06f, 0.08f, 0.90f),
            filled: true);

        var iconAreaW = MathF.Max(8f, PixelWidth - pad * 2f);
        var iconAreaH = MathF.Max(8f, PixelHeight - pad * 2f);
        if (_matIcon != null)
        {
            var iconSize = MathF.Max(8f, MathF.Min(iconAreaW, iconAreaH));
            var ix = pad + (iconAreaW - iconSize) * 0.5f;
            var iy = pad + (iconAreaH - iconSize) * 0.5f;
            handle.DrawTextureRect(
                _matIcon,
                UIBox2.FromDimensions(new Vector2(ix, iy), new Vector2(iconSize, iconSize)),
                _isAffordable ? Color.White : new Color(1f, 0.72f, 0.72f, 0.9f));
        }

        var font = TryGetStyleProperty<Font>("font", out var styleFont) && styleFont != null
            ? styleFont
            : UserInterfaceManager.ThemeDefaults.DefaultFont;
        var textScale = UIScale * 0.82f;
        var textHeight = font.GetHeight(textScale);
        var tx = MathF.Floor(pad + 1f * UIScale);
        var ty = MathF.Floor(MathF.Max(pad, PixelHeight - textHeight - pad * 0.4f));
        handle.DrawString(
            font,
            new Vector2(tx, ty),
            _sheetCountText,
            textScale,
            _isAffordable ? Color.White : Color.FromHex("#FF8A8A"),
            TextOutline.Default);

        handle.DrawRect(
            rect,
            _isAffordable ? new Color(0.16f, 0.36f, 0.48f, 0.8f) : new Color(0.75f, 0.26f, 0.26f, 0.9f),
            filled: false);
    }
}

/// <summary>
/// Material icon tile showing the stored sheet count as a plain number in the corner of the icon,
/// a right-side vertical white-on-blue bar representing the selected eject amount, and mouse-wheel
/// support for adjusting how many sheets to eject on click.
/// </summary>
public sealed class MaterialIconTile : ContentButton
{
    private readonly Texture? _matIcon;
    private readonly string _materialName;
    private readonly string _sheetCountText;
    private readonly int _volumePerSheet;
    private readonly int _maxEjectable;

    public string MaterialId { get; }
    public int Amount { get; }
    public int FullSheets { get; }
    public int MaxEjectable => _maxEjectable;
    public int SelectedSheets { get; private set; }
    public string CountText => _sheetCountText;

    public event Action<int>? OnSelectedSheetsChanged;

    public MaterialIconTile(
        string materialId,
        string materialName,
        int amount,
        int volumePerSheet,
        int maxStack,
        int initialSelectedSheets,
        Texture? icon)
    {
        MaterialId = materialId;
        _materialName = materialName;
        Amount = amount;
        _volumePerSheet = Math.Max(1, volumePerSheet);
        FullSheets = amount / _volumePerSheet;
        _maxEjectable = Math.Min(Math.Max(1, maxStack), FullSheets);
        SelectedSheets = _maxEjectable > 0
            ? Math.Clamp(initialSelectedSheets, 1, _maxEjectable)
            : 0;
        _matIcon = icon;
        _sheetCountText = FormatSheetCount(amount, _volumePerSheet);

        Text = string.Empty;
        MinSize = new Vector2(54, 48);
        MaxSize = new Vector2(58, 48);
        UpdateTooltip();
    }

    private static string FormatSheetCount(int amount, int volumePerSheet)
    {
        if (amount % volumePerSheet == 0)
            return (amount / volumePerSheet).ToString();

        var sheets = amount / (float) volumePerSheet;
        return $"{sheets:0.#}";
    }

    private void UpdateTooltip()
    {
        ToolTip = _maxEjectable > 0
            ? $"{_materialName}: {_sheetCountText} sheets ({Amount} u)\nEject: {SelectedSheets} / {_maxEjectable} sheet(s) (scroll wheel)\nClick to eject"
            : $"{_materialName}: {_sheetCountText} sheets ({Amount} u)\nLess than 1 full sheet stored";
    }

    protected override void MouseWheel(GUIMouseWheelEventArgs args)
    {
        base.MouseWheel(args);

        if (_maxEjectable <= 0 || args.Delta.Y == 0f)
            return;

        var step = args.Delta.Y > 0f ? 1 : -1;
        var next = Math.Clamp(SelectedSheets + step, 1, _maxEjectable);
        if (next != SelectedSheets)
        {
            SelectedSheets = next;
            UpdateTooltip();
            OnSelectedSheetsChanged?.Invoke(SelectedSheets);
        }

        args.Handle();
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        return new Vector2(54f, 48f);
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        var rect = PixelSizeBox;
        var pad = 3f * UIScale;

        var barW = MathF.Max(5f, 6f * UIScale);
        var barGap = 3f * UIScale;
        var barRight = PixelWidth - pad;
        var barLeft = MathF.Max(pad + 8f, barRight - barW);
        var barTop = pad;
        var barBottom = MathF.Max(barTop + 4f, PixelHeight - pad);
        var barRect = new UIBox2(barLeft, barTop, barRight, barBottom);

        var iconAreaW = MathF.Max(8f, barLeft - barGap - pad);
        var iconAreaH = MathF.Max(8f, PixelHeight - pad * 2f);
        if (_matIcon != null)
        {
            var iconSize = MathF.Max(8f, MathF.Min(iconAreaW, iconAreaH));
            var ix = pad + (iconAreaW - iconSize) * 0.5f;
            var iy = pad + (iconAreaH - iconSize) * 0.5f;
            handle.DrawTextureRect(_matIcon, UIBox2.FromDimensions(new Vector2(ix, iy), new Vector2(iconSize, iconSize)), Color.White);
        }

        var font = TryGetStyleProperty<Font>("font", out var styleFont) && styleFont != null
            ? styleFont
            : UserInterfaceManager.ThemeDefaults.DefaultFont;
        var textScale = UIScale * 0.9f;
        var textHeight = font.GetHeight(textScale);
        var tx = MathF.Floor(pad + 1f * UIScale);
        var ty = MathF.Floor(MathF.Max(pad, PixelHeight - textHeight - pad * 0.5f));
        handle.DrawString(font, new Vector2(tx, ty), _sheetCountText, textScale, Color.White, TextOutline.Default);

        handle.DrawRect(barRect, Color.FromHex("#1A55B8"), filled: true);
        if (_maxEjectable > 0 && SelectedSheets > 0)
        {
            var fraction = Math.Clamp(SelectedSheets / (float) _maxEjectable, 0f, 1f);
            var fillH = MathF.Max(2f, barRect.Height * fraction);
            var fillRect = new UIBox2(barRect.Left, barRect.Bottom - fillH, barRect.Right, barRect.Bottom);
            handle.DrawRect(fillRect, Color.White, filled: true);
        }
        handle.DrawRect(barRect, Color.FromHex("#3A7CE0"), filled: false);

        handle.DrawRect(rect, new Color(0.16f, 0.36f, 0.48f, 0.7f), filled: false);
    }
}
