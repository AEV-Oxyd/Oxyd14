using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Router Admin program UI.
/// </summary>
public sealed class RouterUiControl : ProgramUiControl
{
    private readonly ContentBoxContainer _mainRoot;
    private readonly ContentPanelContainer _lockBanner;
    private readonly ContentLabel _lockBannerLabel;
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentBoxContainer _contentList;
    private readonly ContentLineEdit _guidInput;
    private readonly ContentLineEdit _dnsNameInput;
    private readonly ContentLineEdit _dnsGuidInput;
    private readonly ContentLineEdit _netIdInput;
    private readonly ContentLineEdit _netPwInput;
    private readonly ContentLineEdit _peerIdInput;
    private readonly ContentLineEdit _peerPwInput;
    private string _lastSyncedNetId = string.Empty;
    private string _lastSyncedNetPw = string.Empty;

    public RouterUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        _mainRoot = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4)
        };
        var root = _mainRoot;

        _lockBanner = new ContentPanelContainer
        {
            Name = "RouterLockBanner",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A1018"),
                BorderColor = Color.FromHex("#AA3333"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 16,
                ContentMarginRightOverride = 16,
                ContentMarginTopOverride = 16,
                ContentMarginBottomOverride = 16
            }
        };
        _lockBannerLabel = new ContentLabel
        {
            Text = "ROUTER LOCKED — Swipe authorized ID card to unlock.",
            FontColorOverride = Color.FromHex("#FF8888"),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center
        };
        _lockBanner.AddChild(_lockBannerLabel);

        _headerLabel = new ContentLabel { Text = "Network Router", HorizontalExpand = true, FontColorOverride = Color.FromHex("#00D4FF") };
        _statusLabel = new ContentLabel { Text = "Ready", HorizontalExpand = true, FontColorOverride = Color.FromHex("#FFE066"), Margin = new Thickness(0, 2, 0, 4) };
        root.AddChild(_headerLabel);
        root.AddChild(_statusLabel);

        _guidInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Target GUID...", Margin = new Thickness(0, 0, 0, 2) };
        root.AddChild(_guidInput);
        var ctrlRow = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4, Margin = new Thickness(0, 0, 0, 4) };
        var blkBtn = new ContentButton { Text = "Blacklist" };
        blkBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.BlacklistGuid, _guidInput.Text));
        var unblkBtn = new ContentButton { Text = "Unblock" };
        unblkBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.UnblacklistGuid, _guidInput.Text));
        var refBtn = new ContentButton { Text = "Refresh" };
        refBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.Refresh));
        ctrlRow.AddChild(blkBtn);
        ctrlRow.AddChild(unblkBtn);
        ctrlRow.AddChild(refBtn);
        root.AddChild(ctrlRow);

        var dnsRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 0, 0, 4) };
        _dnsNameInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "DNS Hostname..." };
        _dnsGuidInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Target GUID...", Margin = new Thickness(4, 0, 0, 0) };
        var setDnsBtn = new ContentButton { Text = "Add DNS", Margin = new Thickness(4, 0, 0, 0) };
        setDnsBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.SetDns, _dnsNameInput.Text, _dnsGuidInput.Text));
        dnsRow.AddChild(_dnsNameInput);
        dnsRow.AddChild(_dnsGuidInput);
        dnsRow.AddChild(setDnsBtn);
        root.AddChild(dnsRow);

        var netRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 0, 0, 4) };
        _netIdInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Router Network ID (SSID)..." };
        _netPwInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Network Password...", Margin = new Thickness(4, 0, 0, 0) };
        var setNetBtn = new ContentButton { Text = "Set Net", Margin = new Thickness(4, 0, 0, 0) };
        setNetBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.SetNetworkConfig, _netIdInput.Text, _netPwInput.Text));
        netRow.AddChild(_netIdInput);
        netRow.AddChild(_netPwInput);
        netRow.AddChild(setNetBtn);
        root.AddChild(netRow);

        var peerRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 0, 0, 4) };
        _peerIdInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Peer Network ID..." };
        _peerPwInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Peer Password...", Margin = new Thickness(4, 0, 0, 0) };
        var setPeerBtn = new ContentButton { Text = "Add Peer Key", Margin = new Thickness(4, 0, 0, 0) };
        setPeerBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.SetPeerPassword, _peerIdInput.Text, _peerPwInput.Text));
        peerRow.AddChild(_peerIdInput);
        peerRow.AddChild(_peerPwInput);
        peerRow.AddChild(setPeerBtn);
        root.AddChild(peerRow);

        var scroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _contentList = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        scroll.AddChild(_contentList);
        root.AddChild(scroll);

        AddChild(root);
        AddChild(_lockBanner);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not RouterUiState state)
            return;

        if (state.IsLocked)
        {
            _mainRoot.Visible = false;
            _lockBanner.Visible = true;
            _lockBannerLabel.Text = string.IsNullOrWhiteSpace(state.StatusMessage)
                ? "ROUTER LOCKED — Swipe authorized ID card to unlock."
                : state.StatusMessage;
            _contentList.RemoveAllChildren();
            return;
        }

        _mainRoot.Visible = true;
        _lockBanner.Visible = false;

        var netBadge = string.IsNullOrEmpty(state.NetworkId) ? "OPEN" : $"{state.NetworkId}{(string.IsNullOrEmpty(state.NetworkPassword) ? "" : " [LOCKED]")}";
        _headerLabel.Text = $"ROUTER [{state.RouterGuid}] ({netBadge}) | {(state.IsPowered ? "ONLINE" : "OFFLINE")} | DL:{ComputerSizeFormat.FormatRateQb(state.BandwidthBps)} UL:{ComputerSizeFormat.FormatRateQb(state.UploadBps)}";
        if (_lastSyncedNetId != state.NetworkId || _lastSyncedNetPw != state.NetworkPassword)
        {
            _lastSyncedNetId = state.NetworkId;
            _lastSyncedNetPw = state.NetworkPassword;
            _netIdInput.Text = state.NetworkId;
            _netPwInput.Text = state.NetworkPassword;
        }
        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = false;
        _contentList.RemoveAllChildren();

        _contentList.AddChild(new ContentLabel
        {
            Name = "RouterPeerPasswordsHeader",
            Text = $"PEER NETWORK KEYS ({state.KnownNetworkPasswords.Count}):",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#BB88FF"),
            Margin = new Thickness(0, 0, 0, 2)
        });
        if (state.KnownNetworkPasswords.Count == 0)
        {
            _contentList.AddChild(new ContentLabel { Text = "  (No peer passwords configured)", FontColorOverride = Color.FromHex("#778899"), HorizontalExpand = true });
        }
        else
        {
            foreach (var (peerId, _) in state.KnownNetworkPasswords)
            {
                var capturedPeer = peerId;
                var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
                row.AddChild(new ContentLabel { Text = $"  {peerId} -> ********", HorizontalExpand = true });
                var rmPeerBtn = new ContentButton { Text = "Remove", MinWidth = 64 };
                rmPeerBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.RemovePeerPassword, capturedPeer));
                row.AddChild(rmPeerBtn);
                _contentList.AddChild(row);
            }
        }

        _contentList.AddChild(new ContentLabel
        {
            Name = "RouterActiveSessionsHeader",
            Text = $"ACTIVE SESSIONS ({state.Connections.Count}):",
            FontColorOverride = Color.FromHex("#00FF88")
        });
        if (state.Connections.Count == 0)
        {
            _contentList.AddChild(new ContentLabel { Text = "  (No active sessions)", FontColorOverride = Color.FromHex("#778899"), HorizontalExpand = true });
        }
        else
        {
            foreach (var conn in state.Connections)
            {
                var capturedId = conn.ConnectionId;
                var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
                var desc = string.IsNullOrWhiteSpace(conn.Description) ? string.Empty : $" ({conn.Description})";
                row.AddChild(new ContentLabel { Text = $"[{conn.ConnectionType}] {conn.SourceGuid} -> {conn.TargetGuid}{desc}", HorizontalExpand = true });
                var killBtn = new ContentButton { Text = "Drop", MinWidth = 50 };
                killBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.KillConnection, capturedId));
                row.AddChild(killBtn);
                _contentList.AddChild(row);
            }
        }

        _contentList.AddChild(new ContentLabel
        {
            Name = "RouterDnsRecordsHeader",
            Text = $"DNS RECORDS ({state.DnsRecords.Count}):",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#FFE066"),
            Margin = new Thickness(0, 6, 0, 0)
        });
        if (state.DnsRecords.Count == 0)
        {
            _contentList.AddChild(new ContentLabel { Text = "  (No DNS records)", FontColorOverride = Color.FromHex("#778899"), HorizontalExpand = true });
        }
        else
        {
            foreach (var (k, v) in state.DnsRecords)
            {
                var capturedKey = k;
                var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
                row.AddChild(new ContentLabel { Text = $"  {k} -> {v}", HorizontalExpand = true });
                var rmBtn = new ContentButton { Name = "RouterRemoveDnsButton", Text = "Remove", MinWidth = 64 };
                rmBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.RemoveDns, capturedKey));
                row.AddChild(rmBtn);
                _contentList.AddChild(row);
            }
        }

        _contentList.AddChild(new ContentLabel
        {
            Name = "RouterConnectedDevicesHeader",
            Text = $"CONNECTED DEVICES ({state.ConnectedDevices.Count}):",
            FontColorOverride = Color.FromHex("#00D4FF"),
            Margin = new Thickness(0, 6, 0, 0)
        });
        foreach (var dev in state.ConnectedDevices)
        {
            var capturedGuid = dev.Guid;
            var isBlacklisted = dev.IsBlacklisted;
            var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
            row.AddChild(new ContentLabel { Text = $"{dev.Guid} - {dev.Name} ({(isBlacklisted ? "BLOCKED" : dev.IsOnline ? "UP" : "DOWN")})", HorizontalExpand = true });
            var btn = new ContentButton { Text = isBlacklisted ? "Unblock" : "Block", MinWidth = 65 };
            btn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(isBlacklisted ? RouterUiAction.UnblacklistGuid : RouterUiAction.BlacklistGuid, capturedGuid));
            row.AddChild(btn);
            _contentList.AddChild(row);
        }
    }
}
