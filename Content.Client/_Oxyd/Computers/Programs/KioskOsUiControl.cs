using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Kiosk Operating System UI (<c>/bin/kiosk_os.ntos</c>):
/// locks the OS shell while keeping the configured public app (e.g. vending machine)
/// visible and interactive for unauthorized users.
/// </summary>
public sealed class KioskOsUiControl : BaseOsUiControl
{
    private readonly ContentPanelContainer _topPanel;
    private readonly ContentButton _swipeUnlockBtn;
    private readonly ContentLabel _statusLabel;

    public KioskOsUiControl()
        : base(showAllIfNoActiveChild: true)
    {
        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6,
            RectClipContent = true
        };

        _topPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            Visible = false,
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

        topRow.AddChild(new Robust.Client.UserInterface.Control { HorizontalExpand = true });

        _swipeUnlockBtn = new ContentButton
        {
            Text = "Swipe ID",
            Visible = false
        };
        _swipeUnlockBtn.OnPressed += _ => SendProgramMessage(new KioskOsSwipeAuthMessage());

        topRow.AddChild(_swipeUnlockBtn);
        _topPanel.AddChild(topRow);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#FFB347"),
            Visible = false
        };

        ChildViewport.SizeFlagsStretchRatio = 1.0f;
        ChildViewport.Visible = true;

        root.AddChild(_topPanel);
        root.AddChild(_statusLabel);
        root.AddChild(ChildViewport);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not KioskOsUiState state)
            return;

        ActiveChildNet = state.ActiveChildProgram;
        var showTopBar = state.HasIdReader && state.ActiveChildProgram == null;
        _topPanel.Visible = showTopBar;
        _swipeUnlockBtn.Visible = showTopBar;

        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = !string.IsNullOrWhiteSpace(state.StatusMessage);

        SyncVisibleChildProgram();
    }
}
