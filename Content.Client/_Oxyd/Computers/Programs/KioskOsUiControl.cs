using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Kiosk Operating System UI (<c>/bin/kiosk_os.ntos</c>):
/// locks the OS shell while keeping the configured public app (e.g. vending machine)
/// visible and interactive for unauthorized users.
/// </summary>
public sealed class KioskOsUiControl : ProgramUiControl, IOsProgramUiHost
{
    private readonly IEntityManager _entMan;
    private readonly ContentLabel _headerLabel;
    private readonly ContentButton _swipeUnlockBtn;
    private readonly ContentLabel _statusLabel;
    private readonly ContentBoxContainer _childViewport;
    private readonly Dictionary<EntityUid, ProgramUiControl> _mountedChildren = new();
    private NetEntity? _activeChildNet;

    public KioskOsUiControl()
    {
        _entMan = IoCManager.Resolve<IEntityManager>();

        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6,
            RectClipContent = true
        };

        var topPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#111923"),
                BorderColor = Color.FromHex("#2A5270"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };

        var topRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8,
            VerticalAlignment = VAlignment.Center
        };

        _headerLabel = new ContentLabel
        {
            Text = "[KIOSK LOCKED]",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#9EC8E6")
        };

        _swipeUnlockBtn = new ContentButton
        {
            Text = "Swipe ID (Unlock OS)",
            Visible = false
        };
        _swipeUnlockBtn.OnPressed += _ => SendProgramMessage(new KioskOsSwipeAuthMessage());

        topRow.AddChild(_headerLabel);
        topRow.AddChild(_swipeUnlockBtn);
        topPanel.AddChild(topRow);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#FFB347"),
            Visible = false
        };

        _childViewport = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            RectClipContent = true
        };

        root.AddChild(topPanel);
        root.AddChild(_statusLabel);
        root.AddChild(_childViewport);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not KioskOsUiState state)
            return;

        _activeChildNet = state.ActiveChildProgram;
        _headerLabel.Text = $"[KIOSK LOCKED] {state.HostName}";
        _swipeUnlockBtn.Visible = state.HasIdReader;

        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = !string.IsNullOrWhiteSpace(state.StatusMessage);

        RefreshChildVisibility();
    }

    public void AttachChildProgram(EntityUid programUid, ProgramUiControl control)
    {
        if (_mountedChildren.TryGetValue(programUid, out var existing) && existing == control)
        {
            RefreshChildVisibility();
            return;
        }

        if (control.Parent != null)
            control.Parent.RemoveChild(control);

        _mountedChildren[programUid] = control;
        _childViewport.AddChild(control);
        RefreshChildVisibility();
    }

    public void DetachChildProgram(EntityUid programUid, ProgramUiControl control)
    {
        if (_mountedChildren.TryGetValue(programUid, out var existing) && existing == control)
            _mountedChildren.Remove(programUid);

        if (control.Parent == _childViewport)
            _childViewport.RemoveChild(control);
    }

    public void DetachAllChildPrograms()
    {
        foreach (var ctrl in _mountedChildren.Values)
        {
            if (ctrl.Parent == _childViewport)
                _childViewport.RemoveChild(ctrl);
        }

        _mountedChildren.Clear();
    }

    private void RefreshChildVisibility()
    {
        EntityUid? activeUid = null;
        if (_activeChildNet is { } net && _entMan.TryGetEntity(net, out var resolved))
            activeUid = resolved;

        foreach (var (uid, ctrl) in _mountedChildren)
        {
            ctrl.Visible = activeUid == null || uid == activeUid.Value;
        }
    }
}
