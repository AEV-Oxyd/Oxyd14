using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Shared.Input;
using Robust.Shared.Maths;

namespace Content.Client.Mapping;

/// <summary>
/// Draggable vertical divider derived from <see cref="ContentControl"/> used to resize
/// the mapping sidebar smoothly without being constrained by virtual list measurement.
/// </summary>
public sealed class MappingSplitHandle : ContentControl
{
    public const float HandleWidth = 6f;

    private bool _hovered;
    private bool _dragging;
    private float _dragOffset;

    public event Action<float>? OnDragGlobalX;
    public event Action? OnDragFinished;

    public MappingSplitHandle()
    {
        MinWidth = HandleWidth;
        MaxWidth = HandleWidth;
        HorizontalExpand = false;
        VerticalExpand = true;
        MouseFilter = MouseFilterMode.Stop;
        DefaultCursorShape = CursorShape.HResize;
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
        _dragOffset = args.RelativePosition.X - HandleWidth * 0.5f;
        OnDragGlobalX?.Invoke(GlobalPosition.X + args.RelativePosition.X - _dragOffset);
        args.Handle();
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);

        if (!_dragging)
            return;

        OnDragGlobalX?.Invoke(args.GlobalPosition.X - _dragOffset);
    }

    protected override void KeyBindUp(GUIBoundKeyEventArgs args)
    {
        base.KeyBindUp(args);

        if (args.Function != EngineKeyFunctions.UIClick || !_dragging)
            return;

        _dragging = false;
        OnDragFinished?.Invoke();
        args.Handle();
    }

    protected override void ControlFocusExited()
    {
        base.ControlFocusExited();

        if (!_dragging)
            return;

        _dragging = false;
        OnDragFinished?.Invoke();
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        return new Vector2(HandleWidth, 0f);
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        var bg = _dragging
            ? Color.FromHex("#00D4FF38")
            : _hovered
                ? Color.FromHex("#00D4FF20")
                : Color.FromHex("#0C121A");

        var lineColor = _dragging
            ? Color.FromHex("#00D4FF")
            : _hovered
                ? Color.FromHex("#00B8DE")
                : Color.FromHex("#2C3A4D");

        handle.DrawRect(PixelSizeBox, bg, filled: true);

        var midX = MathF.Floor(PixelWidth * 0.5f);
        var lineW = MathF.Max(1f, MathF.Round(UIScale));
        handle.DrawRect(new UIBox2(midX, 0f, midX + lineW, PixelHeight), lineColor, filled: true);

        var dotSize = MathF.Max(2f, MathF.Round(2f * UIScale));
        var dotGap = MathF.Max(5f, MathF.Round(6f * UIScale));
        var centerY = PixelHeight * 0.5f;
        var dotX = MathF.Floor((PixelWidth - dotSize) * 0.5f);
        var dotColor = _dragging || _hovered ? Color.FromHex("#E0F7FA") : Color.FromHex("#5C7388");

        for (var i = -1; i <= 1; i++)
        {
            var y = MathF.Floor(centerY + i * dotGap - dotSize * 0.5f);
            handle.DrawRect(UIBox2.FromDimensions(new Vector2(dotX, y), new Vector2(dotSize, dotSize)), dotColor, filled: true);
        }
    }
}
