using Content.Client._Oxyd.Computers.ScreenSharing;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Interactive NTOS shell + SSH + RemoteScreenView host control.
/// Reuses existing Content* input-relaying controls and RemoteScreenView without reimplementing relaying.
/// </summary>
public sealed class TerminalUiControl : ProgramUiControl
{
    private readonly ContentBoxContainer _shellPanel;
    private readonly ContentScrollContainer _historyScroll;
    private readonly ContentBoxContainer _historyLines;
    private readonly ContentLabel _promptLabel;
    private readonly ContentLineEdit _commandInput;

    private readonly LayoutContainer _remoteScreenPanel;
    private readonly RemoteScreenView _remoteScreenView;

    public TerminalUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4)
        };

        // Live SSH Screen View Panel (Detach button overlaid on top of screen)
        _remoteScreenPanel = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false
        };

        _remoteScreenView = new RemoteScreenView
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        LayoutContainer.SetAnchorAndMarginPreset(_remoteScreenView, LayoutContainer.LayoutPreset.Wide);
        _remoteScreenPanel.AddChild(_remoteScreenView);

        var detachBtn = new ContentButton
        {
            Name = "TerminalDetachScreenButton",
            Text = "Detach Screen",
            MinWidth = 112,
            MinHeight = 26f
        };
        detachBtn.OnPressed += _ =>
        {
            _remoteScreenView?.ClearScreen();
            SendProgramMessage(new TerminalRemoteScreenActionMessage("detach"));
        };
        LayoutContainer.SetAnchorAndMarginPreset(detachBtn, LayoutContainer.LayoutPreset.CenterTop, margin: 6);
        _remoteScreenPanel.AddChild(detachBtn);
        root.AddChild(_remoteScreenPanel);

        // Interactive CLI Panel
        _shellPanel = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true
        };

        _historyScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _historyLines = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true
        };
        _historyScroll.AddChild(_historyLines);
        _shellPanel.AddChild(_historyScroll);

        var inputRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            Margin = new Thickness(0, 4, 0, 0)
        };

        _promptLabel = new ContentLabel
        {
            Text = "$ ",
            WordWrap = false,
            FontColorOverride = Color.FromHex("#00FF88"),
            Margin = new Thickness(0, 0, 4, 0)
        };
        _commandInput = new ContentLineEdit
        {
            HorizontalExpand = true,
            PlaceHolder = "Enter command..."
        };
        _commandInput.OnTextEntered += args =>
        {
            var text = args.Text;
            if (string.IsNullOrWhiteSpace(text))
                return;
            _commandInput.Text = string.Empty;
            SendProgramMessage(new TerminalExecuteCommandMessage(text));
        };

        inputRow.AddChild(_promptLabel);
        inputRow.AddChild(_commandInput);
        _shellPanel.AddChild(inputRow);
        root.AddChild(_shellPanel);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not TerminalUiState state)
            return;

        if (state.IsScreenAttached && state.RemoteScreen != null)
        {
            _shellPanel.Visible = false;
            _remoteScreenPanel.Visible = true;
            _remoteScreenView.UpdateState(state.RemoteScreen);
        }
        else
        {
            _remoteScreenView.ClearScreen();
            _remoteScreenPanel.Visible = false;
            _shellPanel.Visible = true;
            _promptLabel.Text = state.Prompt;

            _historyLines.RemoveAllChildren();
            foreach (var line in state.Lines)
            {
                _historyLines.AddChild(new ContentLabel
                {
                    Text = line,
                    HorizontalExpand = true,
                    FontColorOverride = Color.FromHex("#D6F5F5")
                });
            }
            _historyScroll.ScrollOffsetY = float.MaxValue;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _remoteScreenView.Dispose();
        base.Dispose(disposing);
    }
}
