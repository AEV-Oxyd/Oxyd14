using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Reusable Network Configuration card embedded inside OS System tabs (Desktop NTOS, Embedded OS, Server OS).
/// Displays configured SSID, discovered in-range networks, and Connect/Auto/Disconnect actions.
/// </summary>
public sealed class OsNetworkConfigPanel : ContentPanelContainer
{
    private readonly ContentLabel _statusLabel;
    private readonly ContentWrapContainer _availableNetworksWrap;
    private readonly ContentLineEdit _ssidInput;
    private readonly ContentLineEdit _passwordInput;
    private readonly Action<string, string> _onSetNetwork;
    private readonly Action _onDisconnect;
    private string? _lastSyncedSsid;

    public OsNetworkConfigPanel(
        string namePrefix,
        Action<string, string> onSetNetwork,
        Action onDisconnect)
    {
        _onSetNetwork = onSetNetwork;
        _onDisconnect = onDisconnect;

        HorizontalExpand = true;
        PanelOverride = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#0D1824"),
            BorderColor = Color.FromHex("#1F4B66"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 10,
            ContentMarginRightOverride = 10,
            ContentMarginTopOverride = 8,
            ContentMarginBottomOverride = 8
        };

        var netCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        netCol.AddChild(new ContentLabel
        {
            Text = "NETWORK CONFIGURATION",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
        });

        _statusLabel = new ContentLabel
        {
            Name = $"{namePrefix}NetworkStatusLabel",
            Text = "Network: Auto (Open)",
            FontColorOverride = Color.FromHex("#E0F7FA"),
            HorizontalExpand = true
        };
        netCol.AddChild(_statusLabel);

        _availableNetworksWrap = new ContentWrapContainer
        {
            Name = $"{namePrefix}AvailableNetworksWrap",
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        netCol.AddChild(_availableNetworksWrap);

        var inputRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _ssidInput = new ContentLineEdit
        {
            Name = $"{namePrefix}NetworkSsidInput",
            HorizontalExpand = true,
            PlaceHolder = "Network SSID (blank = Auto)..."
        };

        _passwordInput = new ContentLineEdit
        {
            Name = $"{namePrefix}NetworkPasswordInput",
            HorizontalExpand = true,
            PlaceHolder = "Network Password (optional)..."
        };

        var connectBtn = new ContentButton
        {
            Name = $"{namePrefix}NetworkConnectButton",
            Text = "Connect",
            MinWidth = 76
        };
        connectBtn.OnPressed += _ => _onSetNetwork(_ssidInput.Text, _passwordInput.Text);

        var autoBtn = new ContentButton
        {
            Name = $"{namePrefix}NetworkAutoButton",
            Text = "Auto",
            MinWidth = 56
        };
        autoBtn.OnPressed += _ =>
        {
            _ssidInput.Text = string.Empty;
            _passwordInput.Text = string.Empty;
            _onSetNetwork(string.Empty, string.Empty);
        };

        var disconnectBtn = new ContentButton
        {
            Name = $"{namePrefix}NetworkDisconnectButton",
            Text = "Disconnect",
            MinWidth = 84
        };
        disconnectBtn.OnPressed += _ => _onDisconnect();

        inputRow.AddChild(_ssidInput);
        inputRow.AddChild(_passwordInput);
        inputRow.AddChild(connectBtn);
        inputRow.AddChild(autoBtn);
        inputRow.AddChild(disconnectBtn);
        netCol.AddChild(inputRow);

        AddChild(netCol);
    }

    public void Update(OsHardwareSummaryDto hw, bool hideWhenNoNic = false)
    {
        if (hideWhenNoNic)
        {
            Visible = hw.HasNetworkCard;
            if (!hw.HasNetworkCard)
                return;
        }

        var ssidText = string.IsNullOrEmpty(hw.ConfiguredSsid) ? "Auto (Open)" : hw.ConfiguredSsid;
        var linkText = hw.IsNetworkDisconnected ? "DISCONNECTED" : (hw.NetworkLabel ?? "OFFLINE");
        _statusLabel.Text = $"Configured SSID: {ssidText}{(hw.HasNetworkPassword ? " [Password Set]" : "")}   |   Link: {linkText}";

        if (_lastSyncedSsid != hw.ConfiguredSsid)
        {
            _lastSyncedSsid = hw.ConfiguredSsid;
            _ssidInput.Text = hw.ConfiguredSsid;
        }

        _availableNetworksWrap.RemoveAllChildren();
        if (hw.AvailableNetworks.Count == 0)
        {
            _availableNetworksWrap.AddChild(new ContentLabel
            {
                Text = "No networks detected in range.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var net in hw.AvailableNetworks)
        {
            var capturedNetId = net.NetworkId == "(Default Open)" ? string.Empty : net.NetworkId;
            var lockTag = net.RequiresPassword ? " [SECURED]" : " [OPEN]";
            var connTag = net.IsConnected ? " *" : string.Empty;
            var netBtn = new ContentButton
            {
                Text = $"{net.NetworkId}{lockTag}{connTag}",
                Pressed = net.IsConnected,
                MinHeight = 24
            };
            netBtn.OnPressed += _ =>
            {
                _ssidInput.Text = capturedNetId;
                if (!net.RequiresPassword)
                {
                    _passwordInput.Text = string.Empty;
                    _onSetNetwork(capturedNetId, string.Empty);
                }
            };
            _availableNetworksWrap.AddChild(netBtn);
        }
    }
}
