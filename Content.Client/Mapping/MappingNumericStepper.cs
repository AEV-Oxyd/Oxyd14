using System.Globalization;
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.UserInterface;

namespace Content.Client.Mapping;

/// <summary>
/// Compact numeric stepper built purely from Content controls (<see cref="ContentButton"/> and
/// <see cref="ContentLineEdit"/>) with click-stepping, direct text entry, and mouse-wheel adjustment.
/// </summary>
public sealed class MappingNumericStepper : ContentControl
{
    private readonly ContentButton _decrementButton;
    private readonly ContentLineEdit _input;
    private readonly ContentButton _incrementButton;

    private float _value;
    private bool _updatingText;

    public float Step { get; set; }
    public int Precision { get; set; }
    public float? MinValue { get; set; }
    public float? MaxValue { get; set; }

    public float Value
    {
        get => _value;
        set => SetValue(value, notify: false);
    }

    public event Action<float>? OnValueChanged;

    public MappingNumericStepper(float step = 1f, int precision = 0)
    {
        Step = MathF.Max(0.001f, step);
        Precision = Math.Max(0, precision);
        HorizontalExpand = true;
        MouseFilter = MouseFilterMode.Pass;

        var row = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            SeparationOverride = 3,
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
        };

        _decrementButton = new ContentButton("-")
        {
            MinSize = new Vector2(24, 24),
            MaxSize = new Vector2(24, 24),
        };
        _decrementButton.Label.Margin = new Thickness(0);
        _decrementButton.OnPressed += _ => SetValue(_value - Step, notify: true);

        _input = new ContentLineEdit
        {
            HorizontalExpand = true,
            MinHeight = 24,
            MinWidth = 44,
        };
        _input.OnTextEntered += _ =>
        {
            CommitText();
            _input.ReleaseKeyboardFocus();
        };
        _input.OnFocusExit += _ => CommitText();
        _input.OnCancelRequested += _ => UpdateText();

        _incrementButton = new ContentButton("+")
        {
            MinSize = new Vector2(24, 24),
            MaxSize = new Vector2(24, 24),
        };
        _incrementButton.Label.Margin = new Thickness(0);
        _incrementButton.OnPressed += _ => SetValue(_value + Step, notify: true);

        row.AddChild(_decrementButton);
        row.AddChild(_input);
        row.AddChild(_incrementButton);
        AddChild(row);

        UpdateText();
    }

    public void SetValue(float value, bool notify)
    {
        var clamped = Clamp(MathF.Round(value, Precision));
        var changed = MathF.Abs(clamped - _value) > 0.0001f;
        _value = clamped;
        UpdateText();

        if (notify && changed)
            OnValueChanged?.Invoke(_value);
    }

    protected override void MouseWheel(GUIMouseWheelEventArgs args)
    {
        base.MouseWheel(args);

        if (args.Handled || args.Delta.Y == 0f)
            return;

        var delta = args.Delta.Y > 0f ? Step : -Step;
        SetValue(_value + delta, notify: true);
        args.Handle();
    }

    private void CommitText()
    {
        if (_updatingText)
            return;

        var raw = (_input.Text ?? string.Empty).Trim().Replace(',', '.');
        if (string.IsNullOrEmpty(raw))
        {
            SetValue(0f, notify: true);
            return;
        }

        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && float.IsFinite(parsed))
        {
            SetValue(parsed, notify: true);
            return;
        }

        UpdateText();
    }

    private float Clamp(float value)
    {
        if (MinValue is { } min && value < min)
            value = min;
        if (MaxValue is { } max && value > max)
            value = max;
        return value;
    }

    private void UpdateText()
    {
        _updatingText = true;
        try
        {
            var format = Precision == 0 ? "0" : "F" + Precision;
            _input.Text = _value.ToString(format, CultureInfo.InvariantCulture);
        }
        finally
        {
            _updatingText = false;
        }
    }
}
