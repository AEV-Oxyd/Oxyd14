using System.Numerics;
using Robust.Client.UserInterface;
using Robust.Shared.Maths;

namespace Content.Client.UserInterface.Controls;

/// <summary>
/// Virtualized / recycling scrollable list control built on <see cref="ContentScrollContainer"/>.
/// Only materializes row/tile controls that intersect the visible viewport (plus a small overscan),
/// recycling off-screen controls instead of instantiating hundreds of UI nodes.
/// Supports both single-column lists and responsive multi-column grids via <see cref="MinColumnWidth"/>.
/// </summary>
public sealed class ContentRecyclerView : ContentScrollContainer
{
    private readonly VirtualListHost _host;
    private readonly ContentLabel _emptyLabel;
    private readonly Dictionary<int, Control> _active = new();
    private readonly Stack<Control> _pool = new();

    private Func<int, Control?, Control>? _bindItem;
    private int _itemCount;
    private int _currentColumns = 1;
    private string? _emptyText;

    /// <summary>
    /// Fixed height of each row/item in logical pixels.
    /// </summary>
    public float ItemHeight { get; set; } = 32f;

    /// <summary>
    /// Vertical separation between rows in logical pixels.
    /// </summary>
    public float Separation { get; set; } = 4f;

    /// <summary>
    /// Horizontal separation between columns when <see cref="MinColumnWidth"/> is set.
    /// </summary>
    public float ColumnSeparation { get; set; } = 4f;

    /// <summary>
    /// Optional minimum width per column. When set, items automatically lay out in multiple columns.
    /// </summary>
    public float? MinColumnWidth { get; set; }

    /// <summary>
    /// Extra rows above and below the viewport to keep materialized for smooth scrolling.
    /// </summary>
    public int OverscanRows { get; set; } = 2;

    /// <summary>
    /// Optional text displayed when <see cref="ItemCount"/> is zero.
    /// </summary>
    public string? EmptyText
    {
        get => _emptyText;
        set
        {
            _emptyText = value;
            _emptyLabel.Text = value ?? string.Empty;
            _emptyLabel.Visible = _itemCount == 0 && !string.IsNullOrEmpty(_emptyText);
        }
    }

    public Color EmptyColor
    {
        get => _emptyLabel.FontColorOverride ?? Color.FromHex("#8899AA");
        set => _emptyLabel.FontColorOverride = value;
    }

    public int ItemCount => _itemCount;

    public ContentRecyclerView()
    {
        HScrollEnabled = false;
        VScrollEnabled = true;

        _host = new VirtualListHost(this)
        {
            HorizontalExpand = true
        };

        _emptyLabel = new ContentLabel
        {
            Visible = false,
            HorizontalExpand = true,
            Margin = new Thickness(6),
            FontColorOverride = Color.FromHex("#8899AA")
        };
        _host.AddChild(_emptyLabel);
        AddChild(_host);
    }

    /// <summary>
    /// Updates the virtualized item count and binder delegate, recycling or rebinding visible items.
    /// </summary>
    public void SetItems(int count, Func<int, Control?, Control> bindItem, bool resetScroll = false)
    {
        _itemCount = Math.Max(0, count);
        _bindItem = bindItem;

        if (resetScroll)
            ScrollOffsetY = 0f;

        _emptyLabel.Visible = _itemCount == 0 && !string.IsNullOrEmpty(_emptyText);
        SyncVisibleItems(forceRebind: true);
        _host.InvalidateMeasure();
        InvalidateMeasure();
        InvalidateArrange();
    }

    /// <summary>
    /// Rebinds currently visible items without resetting scroll position.
    /// </summary>
    public void RefreshVisible()
    {
        SyncVisibleItems(forceRebind: true);
        _host.InvalidateArrange();
    }

    /// <summary>
    /// Scrolls so that the row containing <paramref name="index"/> is visible.
    /// </summary>
    public void ScrollToIndex(int index)
    {
        if (_itemCount <= 0 || index < 0 || index >= _itemCount)
            return;

        var cols = ComputeColumns(GetEffectiveViewportWidth());
        var row = index / cols;
        var stride = MathF.Max(1f, ItemHeight + Separation);
        var targetY = row * stride;
        var viewH = GetEffectiveViewportHeight();

        if (targetY < ScrollOffsetY)
            ScrollOffsetY = targetY;
        else if (targetY + ItemHeight > ScrollOffsetY + viewH)
            ScrollOffsetY = MathF.Max(0f, targetY + ItemHeight - viewH);
    }

    protected override void OnScrollOffsetChanged()
    {
        SyncVisibleItems(forceRebind: false);
    }

    protected override void Resized()
    {
        base.Resized();
        SyncVisibleItems(forceRebind: false);
    }

    private float GetEffectiveViewportWidth()
    {
        if (Width > 1f)
            return MathF.Max(1f, Width - 16f);
        if (MinWidth > 1f)
            return MathF.Max(1f, MinWidth - 16f);
        return 300f;
    }

    private float GetEffectiveViewportHeight()
    {
        if (Height > 1f)
            return Height;
        if (float.IsFinite(MaxHeight) && MaxHeight > 1f)
            return MaxHeight;
        return 480f;
    }

    private int ComputeColumns(float availWidth)
    {
        if (MinColumnWidth is not { } minW || minW <= 0f)
            return 1;

        return Math.Max(1, (int) ((availWidth + ColumnSeparation) / (minW + ColumnSeparation)));
    }

    private void SyncVisibleItems(bool forceRebind)
    {
        var cols = ComputeColumns(GetEffectiveViewportWidth());
        if (cols != _currentColumns)
        {
            _currentColumns = cols;
            _host.InvalidateMeasure();
        }

        if (_itemCount <= 0 || _bindItem == null)
        {
            RecycleAllActive();
            return;
        }

        var stride = MathF.Max(1f, ItemHeight + Separation);
        var totalRows = (_itemCount + cols - 1) / cols;
        var totalH = totalRows <= 0 ? 0f : totalRows * ItemHeight + Math.Max(0, totalRows - 1) * Separation;
        var viewH = GetEffectiveViewportHeight();
        var maxScroll = MathF.Max(0f, totalH - viewH);
        var scrollY = Math.Clamp(ScrollOffsetY, 0f, maxScroll);

        var firstRow = Math.Max(0, (int) MathF.Floor(scrollY / stride) - OverscanRows);
        var lastRow = Math.Min(totalRows - 1, (int) MathF.Ceiling((scrollY + viewH) / stride) + OverscanRows);

        var firstIdx = firstRow * cols;
        var lastIdx = Math.Min(_itemCount - 1, (lastRow + 1) * cols - 1);

        var toRecycle = new List<int>();
        foreach (var kv in _active)
        {
            if (kv.Key < firstIdx || kv.Key > lastIdx)
                toRecycle.Add(kv.Key);
        }

        foreach (var idx in toRecycle)
        {
            var ctrl = _active[idx];
            _active.Remove(idx);
            _host.RemoveChild(ctrl);
            _pool.Push(ctrl);
        }

        for (var idx = firstIdx; idx <= lastIdx; idx++)
        {
            if (_active.TryGetValue(idx, out var existing))
            {
                if (!forceRebind)
                    continue;

                var rebound = _bindItem(idx, existing);
                if (!ReferenceEquals(rebound, existing))
                {
                    _host.RemoveChild(existing);
                    _active[idx] = rebound;
                    _host.AddChild(rebound);
                }
            }
            else
            {
                var recycled = _pool.Count > 0 ? _pool.Pop() : null;
                var ctrl = _bindItem(idx, recycled);
                _active[idx] = ctrl;
                _host.AddChild(ctrl);
            }
        }

        _host.InvalidateArrange();
    }

    private void RecycleAllActive()
    {
        if (_active.Count == 0)
            return;

        foreach (var ctrl in _active.Values)
        {
            _host.RemoveChild(ctrl);
            _pool.Push(ctrl);
        }
        _active.Clear();
    }

    private sealed class VirtualListHost : Control
    {
        private readonly ContentRecyclerView _owner;

        public VirtualListHost(ContentRecyclerView owner)
        {
            _owner = owner;
            MouseFilter = MouseFilterMode.Pass;
        }

        protected override Vector2 MeasureOverride(Vector2 availableSize)
        {
            var availW = float.IsFinite(availableSize.X) ? availableSize.X : 300f;
            var cols = _owner.ComputeColumns(availW);
            var rows = _owner._itemCount <= 0
                ? (_owner._emptyLabel.Visible ? 1 : 0)
                : (_owner._itemCount + cols - 1) / cols;

            var totalH = rows <= 0
                ? 0f
                : rows * _owner.ItemHeight + Math.Max(0, rows - 1) * _owner.Separation;

            if (_owner._emptyLabel.Visible)
            {
                _owner._emptyLabel.Measure(new Vector2(availW, float.PositiveInfinity));
                totalH = MathF.Max(totalH, _owner._emptyLabel.DesiredSize.Y + 8f);
            }

            return new Vector2(availW, totalH);
        }

        protected override Vector2 ArrangeOverride(Vector2 finalSize)
        {
            if (_owner._emptyLabel.Visible)
                _owner._emptyLabel.Arrange(new UIBox2(0f, 0f, finalSize.X, MathF.Max(28f, finalSize.Y)));

            var cols = _owner.ComputeColumns(finalSize.X);
            var colW = cols <= 1
                ? finalSize.X
                : MathF.Max(1f, (finalSize.X - (cols - 1) * _owner.ColumnSeparation) / cols);
            var rowH = _owner.ItemHeight;
            var stride = rowH + _owner.Separation;

            foreach (var (idx, ctrl) in _owner._active)
            {
                var row = idx / cols;
                var col = idx % cols;
                var x = col * (colW + _owner.ColumnSeparation);
                var y = row * stride;
                ctrl.Measure(new Vector2(colW, rowH));
                ctrl.Arrange(new UIBox2(x, y, x + colW, y + rowH));
            }

            return finalSize;
        }
    }
}
