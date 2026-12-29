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
    private readonly Dictionary<int, int> _activeViewTypes = new();
    private readonly Dictionary<int, Stack<Control>> _pools = new();

    private Func<int, Control?, Control>? _bindItem;
    private int _itemCount;
    private int _currentColumns = 1;
    private string? _emptyText;
    private float[] _rowTops = Array.Empty<float>();
    private float[] _rowHeights = Array.Empty<float>();
    private float _totalVariableHeight;

    /// <summary>
    /// Fixed height of each row/item in logical pixels (used when <see cref="ItemHeightProvider"/> is null).
    /// </summary>
    public float ItemHeight { get; set; } = 32f;

    /// <summary>
    /// Optional per-index row height callback for single-column variable-height lists
    /// (ignored when <see cref="MinColumnWidth"/> is set).
    /// </summary>
    public Func<int, float>? ItemHeightProvider { get; set; }

    /// <summary>
    /// Optional per-index view type ID used to segregate recycled controls into separate pools.
    /// </summary>
    public Func<int, int>? ItemViewTypeProvider { get; set; }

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
        RebuildVariableRowMetrics();

        if (resetScroll)
            ScrollOffsetY = 0f;

        _emptyLabel.Visible = _itemCount == 0 && !string.IsNullOrEmpty(_emptyText);
        SyncVisibleItems(forceRebind: true);
        _host.InvalidateMeasure();
        InvalidateMeasure();
        InvalidateArrange();
    }

    /// <summary>
    /// Drops all cached off-screen recycled controls (useful when switching between incompatible item control types).
    /// </summary>
    public void ClearPool()
    {
        RecycleAllActive();
        _pools.Clear();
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

        var viewH = GetEffectiveViewportHeight();
        float targetY;
        float itemH;

        if (UseVariableHeights)
        {
            targetY = _rowTops[index];
            itemH = _rowHeights[index];
        }
        else
        {
            var cols = ComputeColumns(GetEffectiveViewportWidth());
            var row = index / cols;
            var stride = MathF.Max(1f, ItemHeight + Separation);
            targetY = row * stride;
            itemH = ItemHeight;
        }

        if (targetY < ScrollOffsetY)
            ScrollOffsetY = targetY;
        else if (targetY + itemH > ScrollOffsetY + viewH)
            ScrollOffsetY = MathF.Max(0f, targetY + itemH - viewH);
    }

    private bool UseVariableHeights => ItemHeightProvider != null && MinColumnWidth == null;

    private void RebuildVariableRowMetrics()
    {
        if (!UseVariableHeights || _itemCount <= 0)
        {
            _totalVariableHeight = 0f;
            return;
        }

        if (_rowTops.Length < _itemCount)
        {
            _rowTops = new float[_itemCount];
            _rowHeights = new float[_itemCount];
        }

        var y = 0f;
        var provider = ItemHeightProvider!;
        for (var i = 0; i < _itemCount; i++)
        {
            var h = MathF.Max(1f, provider(i));
            _rowTops[i] = y;
            _rowHeights[i] = h;
            y += h;
            if (i + 1 < _itemCount)
                y += Separation;
        }

        _totalVariableHeight = y;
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

        var viewH = GetEffectiveViewportHeight();
        int firstIdx;
        int lastIdx;

        if (UseVariableHeights)
        {
            var maxScroll = MathF.Max(0f, _totalVariableHeight - viewH);
            var scrollY = Math.Clamp(ScrollOffsetY, 0f, maxScroll);
            var bottomY = scrollY + viewH;

            firstIdx = FindFirstVisibleVariableIndex(scrollY);
            lastIdx = FindLastVisibleVariableIndex(bottomY, firstIdx);
            firstIdx = Math.Max(0, firstIdx - OverscanRows);
            lastIdx = Math.Min(_itemCount - 1, lastIdx + OverscanRows);
        }
        else
        {
            var stride = MathF.Max(1f, ItemHeight + Separation);
            var totalRows = (_itemCount + cols - 1) / cols;
            var totalH = totalRows <= 0 ? 0f : totalRows * ItemHeight + Math.Max(0, totalRows - 1) * Separation;
            var maxScroll = MathF.Max(0f, totalH - viewH);
            var scrollY = Math.Clamp(ScrollOffsetY, 0f, maxScroll);

            var firstRow = Math.Max(0, (int) MathF.Floor(scrollY / stride) - OverscanRows);
            var lastRow = Math.Min(totalRows - 1, (int) MathF.Ceiling((scrollY + viewH) / stride) + OverscanRows);

            firstIdx = firstRow * cols;
            lastIdx = Math.Min(_itemCount - 1, (lastRow + 1) * cols - 1);
        }

        var toRecycle = new List<int>();
        foreach (var kv in _active)
        {
            if (kv.Key < firstIdx || kv.Key > lastIdx)
                toRecycle.Add(kv.Key);
        }

        foreach (var idx in toRecycle)
        {
            var ctrl = _active[idx];
            var oldViewType = _activeViewTypes.GetValueOrDefault(idx);
            _active.Remove(idx);
            _activeViewTypes.Remove(idx);
            _host.RemoveChild(ctrl);
            PushToPool(oldViewType, ctrl);
        }

        for (var idx = firstIdx; idx <= lastIdx; idx++)
        {
            var viewType = ItemViewTypeProvider?.Invoke(idx) ?? 0;
            if (_active.TryGetValue(idx, out var existing))
            {
                var existingViewType = _activeViewTypes.GetValueOrDefault(idx);
                if (!forceRebind && existingViewType == viewType)
                    continue;

                Control? candidate = existingViewType == viewType ? existing : PopFromPool(viewType);
                if (existingViewType != viewType)
                {
                    _host.RemoveChild(existing);
                    PushToPool(existingViewType, existing);
                }

                var rebound = _bindItem(idx, candidate);
                if (existingViewType != viewType || !ReferenceEquals(rebound, existing))
                {
                    if (existingViewType == viewType)
                    {
                        _host.RemoveChild(existing);
                        PushToPool(existingViewType, existing);
                    }

                    _active[idx] = rebound;
                    _activeViewTypes[idx] = viewType;
                    _host.AddChild(rebound);
                }
            }
            else
            {
                var recycled = PopFromPool(viewType);
                var ctrl = _bindItem(idx, recycled);
                _active[idx] = ctrl;
                _activeViewTypes[idx] = viewType;
                _host.AddChild(ctrl);
            }
        }

        _host.InvalidateArrange();
    }

    private int FindFirstVisibleVariableIndex(float scrollY)
    {
        var lo = 0;
        var hi = _itemCount - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_rowTops[mid] + _rowHeights[mid] < scrollY)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    private int FindLastVisibleVariableIndex(float bottomY, int startIdx)
    {
        var lo = startIdx;
        var hi = _itemCount - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo + 1) >> 1);
            if (_rowTops[mid] <= bottomY)
                lo = mid;
            else
                hi = mid - 1;
        }

        return lo;
    }

    private void PushToPool(int viewType, Control control)
    {
        if (!_pools.TryGetValue(viewType, out var stack))
        {
            stack = new Stack<Control>();
            _pools[viewType] = stack;
        }

        stack.Push(control);
    }

    private Control? PopFromPool(int viewType)
    {
        return _pools.TryGetValue(viewType, out var stack) && stack.Count > 0
            ? stack.Pop()
            : null;
    }

    private void RecycleAllActive()
    {
        if (_active.Count == 0)
            return;

        foreach (var (idx, ctrl) in _active)
        {
            var viewType = _activeViewTypes.GetValueOrDefault(idx);
            _host.RemoveChild(ctrl);
            PushToPool(viewType, ctrl);
        }

        _active.Clear();
        _activeViewTypes.Clear();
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
            float totalH;

            if (_owner.UseVariableHeights)
            {
                totalH = _owner._itemCount <= 0
                    ? (_owner._emptyLabel.Visible ? _owner.ItemHeight : 0f)
                    : _owner._totalVariableHeight;
            }
            else
            {
                var cols = _owner.ComputeColumns(availW);
                var rows = _owner._itemCount <= 0
                    ? (_owner._emptyLabel.Visible ? 1 : 0)
                    : (_owner._itemCount + cols - 1) / cols;

                totalH = rows <= 0
                    ? 0f
                    : rows * _owner.ItemHeight + Math.Max(0, rows - 1) * _owner.Separation;
            }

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

            if (_owner.UseVariableHeights)
            {
                foreach (var (idx, ctrl) in _owner._active)
                {
                    if (idx < 0 || idx >= _owner._itemCount)
                        continue;

                    var y = _owner._rowTops[idx];
                    var rowH = _owner._rowHeights[idx];
                    ctrl.Measure(new Vector2(finalSize.X, rowH));
                    ctrl.Arrange(new UIBox2(0f, y, finalSize.X, y + rowH));
                }

                return finalSize;
            }

            var cols = _owner.ComputeColumns(finalSize.X);
            var colW = cols <= 1
                ? finalSize.X
                : MathF.Max(1f, (finalSize.X - (cols - 1) * _owner.ColumnSeparation) / cols);
            var fixedRowH = _owner.ItemHeight;
            var stride = fixedRowH + _owner.Separation;

            foreach (var (idx, ctrl) in _owner._active)
            {
                var row = idx / cols;
                var col = idx % cols;
                var x = col * (colW + _owner.ColumnSeparation);
                var y = row * stride;
                ctrl.Measure(new Vector2(colW, fixedRowH));
                ctrl.Arrange(new UIBox2(x, y, x + colW, y + fixedRowH));
            }

            return finalSize;
        }
    }
}
