using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

public sealed class SimpleServiceUiControl : ProgramUiControl
{
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _descriptionLabel;
    private readonly ContentLabel _stateLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _toggleBtn;

    public SimpleServiceUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(10),
            SeparationOverride = 8
        };

        var card = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 10,
                ContentMarginRightOverride = 10,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };

        var col = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _headerLabel = new ContentLabel
        {
            Name = "SimpleServiceHeaderLabel",
            Text = "SERVICE PROVIDER",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        _descriptionLabel = new ContentLabel
        {
            Name = "SimpleServiceDescriptionLabel",
            Text = string.Empty,
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#B8E0EE")
        };
        _stateLabel = new ContentLabel
        {
            Name = "SimpleServiceStateLabel",
            Text = "Status: Checking...",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88FFAA")
        };
        _statusLabel = new ContentLabel
        {
            Name = "SimpleServiceStatusLabel",
            Text = "Ready",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#FFE066")
        };

        var btnRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _toggleBtn = new ContentButton
        {
            Name = "SimpleServiceToggleButton",
            Text = "Service: ON",
            Pressed = true,
            MinWidth = 140
        };
        _toggleBtn.OnPressed += _ => SendProgramMessage(new SimpleServiceActionMessage(SimpleServiceAction.ToggleEnabled));

        var refreshBtn = new ContentButton
        {
            Name = "SimpleServiceRefreshButton",
            Text = "Refresh"
        };
        refreshBtn.OnPressed += _ => SendProgramMessage(new SimpleServiceActionMessage(SimpleServiceAction.Refresh));

        btnRow.AddChild(_toggleBtn);
        btnRow.AddChild(refreshBtn);

        col.AddChild(_headerLabel);
        col.AddChild(_descriptionLabel);
        col.AddChild(_stateLabel);
        col.AddChild(_statusLabel);
        col.AddChild(btnRow);
        card.AddChild(col);
        root.AddChild(card);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not SimpleServiceUiState state)
            return;

        _headerLabel.Text = $"{state.ServiceName.ToUpperInvariant()} ({state.ServiceId})";
        _descriptionLabel.Text = state.Description;
        _statusLabel.Text = state.StatusMessage;

        if (!state.IsSupportedServer)
        {
            _stateLabel.Text = "Status: Not attached to a Data Server";
            _stateLabel.FontColorOverride = Color.FromHex("#FF8888");
        }
        else if (!state.HasRequiredHardware)
        {
            _stateLabel.Text = state.IsEnabled
                ? "Status: ENABLED (Missing required hardware module)"
                : "Status: DISABLED (Missing required hardware module)";
            _stateLabel.FontColorOverride = Color.FromHex("#FFAA55");
        }
        else
        {
            _stateLabel.Text = state.IsEnabled ? "Status: ONLINE" : "Status: DISABLED";
            _stateLabel.FontColorOverride = state.IsEnabled
                ? Color.FromHex("#88FFAA")
                : Color.FromHex("#FF8888");
        }

        _toggleBtn.Disabled = !state.IsSupportedServer;
        _toggleBtn.Pressed = state.IsEnabled;
        _toggleBtn.Text = state.IsEnabled ? "Service: ON" : "Service: OFF";
        _toggleBtn.ModulateSelfOverride = state.IsEnabled
            ? Color.FromHex("#55EE88")
            : Color.FromHex("#FF5555");
    }
}
