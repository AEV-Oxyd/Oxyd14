using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

public sealed class RecordSyncUiControl : ProgramUiControl
{
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _protocolsLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _autoSyncBtn;
    private readonly ContentButton _resyncBtn;

    public RecordSyncUiControl()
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
            Name = "RecordSyncHeaderLabel",
            Text = "RECORD SYNCHRONIZATION SERVICE",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        _protocolsLabel = new ContentLabel
        {
            Name = "RecordSyncProtocolsLabel",
            Text = "Protocols: (detecting...)",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#B8E0EE")
        };
        _statusLabel = new ContentLabel
        {
            Name = "RecordSyncStatusLabel",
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

        _autoSyncBtn = new ContentButton
        {
            Name = "DataServerAutoSyncToggleBtn",
            Text = "Auto Record Sync: ON",
            Pressed = true
        };
        _autoSyncBtn.OnPressed += _ => SendProgramMessage(new RecordSyncActionMessage(RecordSyncAction.ToggleAutoSync));

        _resyncBtn = new ContentButton
        {
            Name = "DataServerForceSyncBtn",
            Text = "Resync Station Records"
        };
        _resyncBtn.OnPressed += _ => SendProgramMessage(new RecordSyncActionMessage(RecordSyncAction.ResyncRecords));

        var refreshBtn = new ContentButton
        {
            Name = "RecordSyncRefreshBtn",
            Text = "Refresh"
        };
        refreshBtn.OnPressed += _ => SendProgramMessage(new RecordSyncActionMessage(RecordSyncAction.Refresh));

        btnRow.AddChild(_autoSyncBtn);
        btnRow.AddChild(_resyncBtn);
        btnRow.AddChild(refreshBtn);

        col.AddChild(_headerLabel);
        col.AddChild(_protocolsLabel);
        col.AddChild(_statusLabel);
        col.AddChild(btnRow);
        card.AddChild(col);
        root.AddChild(card);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not RecordSyncUiState state)
            return;

        _protocolsLabel.Text = state.ServerProtocols.Count > 0
            ? $"Protocols: {string.Join(", ", state.ServerProtocols)}"
            : "Protocols: None";

        _statusLabel.Text = state.StatusMessage;

        _autoSyncBtn.Disabled = !state.IsSupportedServer;
        _resyncBtn.Disabled = !state.IsSupportedServer;
        _autoSyncBtn.Pressed = state.AutoSyncRecords;
        _autoSyncBtn.Text = state.AutoSyncRecords ? "Auto Record Sync: ON" : "Auto Record Sync: OFF";
        _autoSyncBtn.ModulateSelfOverride = state.AutoSyncRecords
            ? Color.FromHex("#55EE88")
            : Color.FromHex("#FF5555");
    }
}
