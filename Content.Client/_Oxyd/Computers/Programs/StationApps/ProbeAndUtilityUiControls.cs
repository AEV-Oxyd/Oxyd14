using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// NetProbe scanner program UI.
/// </summary>
public sealed class NetProbeUiControl : ProgramUiControl
{
    private readonly ContentRecyclerView _listRecycler;

    public NetProbeUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, VerticalExpand = true, Margin = new Thickness(4) };
        var top = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true };
        top.AddChild(new ContentLabel { Text = "NetProbe Scanner", HorizontalExpand = true, FontColorOverride = Color.FromHex("#00D4FF") });
        var clrBtn = new ContentButton { Text = "Clear", MinWidth = 60 };
        clrBtn.OnPressed += _ => SendProgramMessage(new NetProbeClearMessage());
        top.AddChild(clrBtn);
        root.AddChild(top);

        _listRecycler = new ContentRecyclerView
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            ItemHeight = 22f,
            Separation = 2f,
            EmptyText = "No access logs loaded."
        };
        root.AddChild(_listRecycler);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not NetProbeUiState state)
            return;

        var devices = state.ProbedDevices;
        _listRecycler.SetItems(devices.Count, (idx, existing) =>
        {
            var d = devices[idx];
            var lbl = existing as ContentLabel ?? new ContentLabel { HorizontalExpand = true, WordWrap = false, ClipText = true };
            lbl.Text = $"{d.Name} | {d.Address} | {d.Frequency} | {d.NetId}";
            return lbl;
        });
    }
}

/// <summary>
/// LogProbe access log reader UI.
/// </summary>
public sealed class LogProbeUiControl : ProgramUiControl
{
    private readonly ContentLabel _entityLabel;
    private readonly ContentRecyclerView _listRecycler;

    public LogProbeUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, VerticalExpand = true, Margin = new Thickness(4) };
        var top = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true };
        _entityLabel = new ContentLabel { Text = "LogProbe", HorizontalExpand = true, FontColorOverride = Color.FromHex("#00D4FF") };
        var printBtn = new ContentButton { Text = "Print", MinWidth = 60 };
        printBtn.OnPressed += _ => SendProgramMessage(new LogProbePrintMessage());
        top.AddChild(_entityLabel);
        top.AddChild(printBtn);
        root.AddChild(top);

        _listRecycler = new ContentRecyclerView
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            ItemHeight = 22f,
            Separation = 2f,
            EmptyText = "No access logs loaded."
        };
        root.AddChild(_listRecycler);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not LogProbeUiState state)
            return;

        _entityLabel.Text = string.IsNullOrEmpty(state.EntityName) ? "No access log loaded." : $"Logs: {state.EntityName}";
        var logs = state.PulledLogs;
        _listRecycler.SetItems(logs.Count, (idx, existing) =>
        {
            var l = logs[idx];
            var lbl = existing as ContentLabel ?? new ContentLabel { HorizontalExpand = true, WordWrap = false, ClipText = true };
            lbl.Text = $"{idx + 1}. [{TimeSpan.FromSeconds(Math.Truncate(l.Time.TotalSeconds))}] {l.Accessor}";
            return lbl;
        });
    }
}

/// <summary>
/// Generic peripheral utility module status UI.
/// </summary>
public sealed class UtilityProgramUiControl : ProgramUiControl
{
    private readonly ContentLabel _titleLabel;
    private readonly ContentLabel _descLabel;

    public UtilityProgramUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var scroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        var root = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, Margin = new Thickness(12) };
        _titleLabel = new ContentLabel { Text = "Peripheral Module", HorizontalExpand = true, FontColorOverride = Color.FromHex("#00FF88") };
        _descLabel = new ContentLabel { Text = "Active.", HorizontalExpand = true, Margin = new Thickness(0, 6) };
        root.AddChild(_titleLabel);
        root.AddChild(_descLabel);
        scroll.AddChild(root);
        AddChild(scroll);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not UtilityProgramUiState state)
            return;

        _titleLabel.Text = $"{state.Title} [{state.Status}]";
        _descLabel.Text = state.Description;
    }
}
