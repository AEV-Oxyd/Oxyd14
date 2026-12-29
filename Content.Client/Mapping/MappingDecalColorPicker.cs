using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Shared.Input;
using Robust.Shared.Maths;

namespace Content.Client.Mapping;

/// <summary>
/// Compact RGBA color picker built strictly from Content controls so it fits narrow
/// mapping sidebars without horizontal overflow and supports full <see cref="IInputRelayTarget"/> relaying.
/// </summary>
public sealed class MappingDecalColorPicker : ContentControl
{
    private readonly ColorSwatch _swatch;
    private readonly ContentLineEdit _hexInput;
    private readonly ChannelSlider _redSlider;
    private readonly ChannelSlider _greenSlider;
    private readonly ChannelSlider _blueSlider;
    private readonly ChannelSlider _alphaSlider;

    private Color _color = Color.White;
    private bool _updating;

    public ContentButton PaletteButton { get; }

    public Color Color
    {
        get => _color;
        set => SetColor(value, notify: false);
    }

    public event Action<Color>? OnColorChanged;

    public MappingDecalColorPicker()
    {
        HorizontalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 4,
            HorizontalExpand = true,
        };

        var header = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            SeparationOverride = 4,
            HorizontalExpand = true,
        };

        _swatch = new ColorSwatch
        {
            MinSize = new Vector2(26, 26),
            MaxSize = new Vector2(26, 26),
            VerticalAlignment = VAlignment.Center,
        };

        _hexInput = new ContentLineEdit
        {
            HorizontalExpand = true,
            MinHeight = 26,
            PlaceHolder = "#FFFFFFFF",
        };
        _hexInput.OnTextEntered += _ =>
        {
            CommitHex();
            _hexInput.ReleaseKeyboardFocus();
        };
        _hexInput.OnFocusExit += _ => CommitHex();
        _hexInput.OnCancelRequested += _ => SyncVisuals();

        PaletteButton = new ContentButton(Loc.GetString("decal-placer-window-palette"))
        {
            MinHeight = 26,
            MinWidth = 64,
        };

        header.AddChild(_swatch);
        header.AddChild(_hexInput);
        header.AddChild(PaletteButton);
        root.AddChild(header);

        _redSlider = new ChannelSlider("R", Color.FromHex("#D94A4A"), isPercentage: false);
        _greenSlider = new ChannelSlider("G", Color.FromHex("#45B864"), isPercentage: false);
        _blueSlider = new ChannelSlider("B", Color.FromHex("#458CE0"), isPercentage: false);
        _alphaSlider = new ChannelSlider("A", Color.FromHex("#90C8DC"), isPercentage: true);

        _redSlider.OnValueChanged += v => ApplyChannel(r: v);
        _greenSlider.OnValueChanged += v => ApplyChannel(g: v);
        _blueSlider.OnValueChanged += v => ApplyChannel(b: v);
        _alphaSlider.OnValueChanged += v => ApplyChannel(a: v);

        root.AddChild(_redSlider);
        root.AddChild(_greenSlider);
        root.AddChild(_blueSlider);
        root.AddChild(_alphaSlider);

        AddChild(root);
        SyncVisuals();
    }

    public void SetColor(Color color, bool notify)
    {
        var changed = _color != color;
        _color = color;
        SyncVisuals();

        if (notify && changed)
            OnColorChanged?.Invoke(_color);
    }

    private void ApplyChannel(float? r = null, float? g = null, float? b = null, float? a = null)
    {
        if (_updating)
            return;

        var next = new Color(
            r ?? _color.R,
            g ?? _color.G,
            b ?? _color.B,
            a ?? _color.A);

        SetColor(next, notify: true);
    }

    private void CommitHex()
    {
        if (_updating)
            return;

        var raw = (_hexInput.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            SyncVisuals();
            return;
        }

        if (!raw.StartsWith('#'))
            raw = "#" + raw;

        if (Color.TryFromHex(raw, out var parsed))
        {
            SetColor(parsed, notify: true);
            return;
        }

        SyncVisuals();
    }

    private void SyncVisuals()
    {
        _updating = true;
        try
        {
            _swatch.SwatchColor = _color;
            _hexInput.Text = _color.ToHex();
            _redSlider.Value = _color.R;
            _greenSlider.Value = _color.G;
            _blueSlider.Value = _color.B;
            _alphaSlider.Value = _color.A;
        }
        finally
        {
            _updating = false;
        }
    }

    private sealed class ColorSwatch : ContentControl
    {
        public Color SwatchColor { get; set; } = Color.White;

        public ColorSwatch()
        {
            MouseFilter = MouseFilterMode.Ignore;
        }

        protected override Vector2 MeasureOverride(Vector2 availableSize)
        {
            return new Vector2(26f, 26f);
        }

        protected override void Draw(DrawingHandleScreen handle)
        {
            base.Draw(handle);

            var rect = PixelSizeBox;
            var halfW = PixelWidth * 0.5f;
            var halfH = PixelHeight * 0.5f;
            var light = Color.FromHex("#4A525C");
            var dark = Color.FromHex("#242A32");

            handle.DrawRect(new UIBox2(0f, 0f, halfW, halfH), light, filled: true);
            handle.DrawRect(new UIBox2(halfW, 0f, PixelWidth, halfH), dark, filled: true);
            handle.DrawRect(new UIBox2(0f, halfH, halfW, PixelHeight), dark, filled: true);
            handle.DrawRect(new UIBox2(halfW, halfH, PixelWidth, PixelHeight), light, filled: true);

            handle.DrawRect(rect, SwatchColor, filled: true);
            handle.DrawRect(rect, Color.FromHex("#2C3A4D"), filled: false);
        }
    }

    private sealed class ChannelSlider : ContentControl
    {
        private const float SliderHeight = 19f;

        private readonly string _tag;
        private readonly Color _fillColor;
        private readonly bool _isPercentage;

        private float _value = 1f;
        private bool _dragging;
        private bool _hovered;

        public float Value
        {
            get => _value;
            set => _value = Math.Clamp(value, 0f, 1f);
        }

        public event Action<float>? OnValueChanged;

        public ChannelSlider(string tag, Color fillColor, bool isPercentage)
        {
            _tag = tag;
            _fillColor = fillColor;
            _isPercentage = isPercentage;
            HorizontalExpand = true;
            MinHeight = SliderHeight;
            MouseFilter = MouseFilterMode.Stop;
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

        protected override void KeyBindDown(GUIBoundKeyEventArgs args)
        {
            base.KeyBindDown(args);

            if (args.Function != EngineKeyFunctions.UIClick)
                return;

            _dragging = true;
            UpdateFromLocalX(args.RelativePixelPosition.X);
            args.Handle();
        }

        protected override void MouseMove(GUIMouseMoveEventArgs args)
        {
            base.MouseMove(args);

            if (!_dragging)
                return;

            UpdateFromLocalX(args.RelativePixelPosition.X);
        }

        protected override void KeyBindUp(GUIBoundKeyEventArgs args)
        {
            base.KeyBindUp(args);

            if (args.Function != EngineKeyFunctions.UIClick || !_dragging)
                return;

            _dragging = false;
            args.Handle();
        }

        protected override void ControlFocusExited()
        {
            base.ControlFocusExited();
            _dragging = false;
        }

        protected override void MouseWheel(GUIMouseWheelEventArgs args)
        {
            base.MouseWheel(args);

            if (args.Handled || args.Delta.Y == 0f)
                return;

            var step = _isPercentage ? 0.05f : 5f / 255f;
            var next = Math.Clamp(_value + (args.Delta.Y > 0f ? step : -step), 0f, 1f);
            if (MathF.Abs(next - _value) > 0.0001f)
            {
                _value = next;
                OnValueChanged?.Invoke(_value);
            }

            args.Handle();
        }

        private void UpdateFromLocalX(float localPixelX)
        {
            var pad = 2f * UIScale;
            var usable = MathF.Max(1f, PixelWidth - pad * 2f);
            var next = Math.Clamp((localPixelX - pad) / usable, 0f, 1f);
            if (MathF.Abs(next - _value) <= 0.0001f)
                return;

            _value = next;
            OnValueChanged?.Invoke(_value);
        }

        protected override Vector2 MeasureOverride(Vector2 availableSize)
        {
            var w = float.IsFinite(availableSize.X) ? MathF.Max(80f, availableSize.X) : 140f;
            return new Vector2(w, SliderHeight);
        }

        protected override void Draw(DrawingHandleScreen handle)
        {
            base.Draw(handle);

            var rect = PixelSizeBox;
            handle.DrawRect(rect, Color.FromHex("#0A0E17"), filled: true);

            var pad = MathF.Max(1f, MathF.Round(UIScale));
            var innerW = MathF.Max(0f, PixelWidth - pad * 2f);
            var innerH = MathF.Max(0f, PixelHeight - pad * 2f);
            var fillW = innerW * _value;

            if (fillW > 0.5f && innerH > 0f)
            {
                handle.DrawRect(
                    UIBox2.FromDimensions(new Vector2(pad, pad), new Vector2(fillW, innerH)),
                    _fillColor.WithAlpha(_dragging || _hovered ? 0.68f : 0.52f),
                    filled: true);
            }

            var markerX = Math.Clamp(pad + fillW, pad, MathF.Max(pad, PixelWidth - pad * 2f));
            var markerW = MathF.Max(2f, MathF.Round(2f * UIScale));
            handle.DrawRect(
                new UIBox2(markerX - markerW * 0.5f, pad, markerX + markerW * 0.5f, PixelHeight - pad),
                Color.White,
                filled: true);

            var borderColor = _dragging || _hovered ? Color.FromHex("#00D4FF") : Color.FromHex("#2C3A4D");
            handle.DrawRect(rect, borderColor, filled: false);

            var font = TryGetStyleProperty<Font>("font", out var styleFont) && styleFont != null
                ? styleFont
                : UserInterfaceManager.ThemeDefaults.DefaultFont;
            var textY = MathF.Floor(MathF.Max(1f, (PixelHeight - font.GetHeight(UIScale)) * 0.5f));
            var textPad = 6f * UIScale;

            handle.DrawString(font, new Vector2(textPad, textY), _tag, UIScale, Color.FromHex("#E0F7FA"));

            var valueText = _isPercentage
                ? $"{(int) MathF.Round(_value * 100f)}%"
                : ((int) MathF.Round(_value * 255f)).ToString();
            var valDims = handle.GetDimensions(font, valueText, UIScale);
            var valX = MathF.Max(textPad + 16f * UIScale, PixelWidth - valDims.X - textPad);
            handle.DrawString(font, new Vector2(valX, textY), valueText, UIScale, Color.FromHex("#D6EEF8"));
        }
    }
}
