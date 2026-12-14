using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Computers.UI;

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
