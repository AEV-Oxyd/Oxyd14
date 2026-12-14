using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Reusable Network Configuration card embedded inside OS System tabs (Desktop NTOS, Embedded OS, Server OS).
/// Displays configured SSID, discovered in-range networks (click to connect, with a password overlay for
/// secured networks), and a Disconnect action.
/// </summary>
public sealed class OsNetworkConfigPanel : ContentPanelContainer
{
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _disconnectBtn;
    private readonly ContentWrapContainer _availableNetworksWrap;
    private readonly ContentPanelContainer _passwordOverlay;
    private readonly ContentLabel _overlayNetworkLabel;
    private readonly ContentLineEdit _overlayPasswordInput;
    private readonly Action<string, string> _onSetNetwork;
    private readonly Action _onDisconnect;
    private string _pendingSsid = string.Empty;

    /// <summary>
    /// Full-viewport modal overlay used to prompt for a password when connecting to a secured network.
    /// Must be mounted into the host OS <see cref="LayoutContainer"/> with <see cref="LayoutContainer.LayoutPreset.Wide"/>.
    /// </summary>
    public ContentPanelContainer PasswordOverlay => _passwordOverlay;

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

        var headerRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        headerRow.AddChild(new ContentLabel
        {
            Text = "NETWORK CONFIGURATION",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        });

        _disconnectBtn = new ContentButton
        {
            Name = $"{namePrefix}NetworkDisconnectButton",
            Text = "Disconnect",
            MinWidth = 84,
            MinHeight = 24,
            VerticalAlignment = VAlignment.Center
        };
        _disconnectBtn.OnPressed += _ => _onDisconnect();
        headerRow.AddChild(_disconnectBtn);
        netCol.AddChild(headerRow);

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

        AddChild(netCol);

        // Password prompt overlay for secured networks
        _passwordOverlay = new ContentPanelContainer
        {
            Name = $"{namePrefix}NetworkPasswordOverlay",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            MouseFilter = MouseFilterMode.Stop,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#070D14D8")
            }
        };

        var overlayCard = new ContentPanelContainer
        {
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MinWidth = 320f,
            MaxWidth = 400f,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#00C8EE"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 14,
                ContentMarginRightOverride = 14,
                ContentMarginTopOverride = 12,
                ContentMarginBottomOverride = 12
            }
        };

        var overlayCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        var overlayHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        overlayHeaderRow.AddChild(new ContentLabel
        {
            Text = "CONNECT TO SECURED NETWORK",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        });

        var overlayCloseBtn = new ContentButton
        {
            Name = $"{namePrefix}NetworkOverlayCloseButton",
            Text = "X",
            MinWidth = 28,
            MinHeight = 24
        };
        overlayCloseBtn.OnPressed += _ => ClosePasswordOverlay();
        overlayHeaderRow.AddChild(overlayCloseBtn);
        overlayCol.AddChild(overlayHeaderRow);

        _overlayNetworkLabel = new ContentLabel
        {
            Name = $"{namePrefix}NetworkOverlaySsidLabel",
            Text = "Network:",
            FontColorOverride = Color.FromHex("#E0F7FA"),
            HorizontalExpand = true
        };
        overlayCol.AddChild(_overlayNetworkLabel);

        _overlayPasswordInput = new ContentLineEdit
        {
            Name = $"{namePrefix}NetworkOverlayPasswordInput",
            HorizontalExpand = true,
            PlaceHolder = "Enter network password..."
        };
        _overlayPasswordInput.OnTextEntered += _ => SubmitPasswordOverlay();
        _overlayPasswordInput.OnCancelRequested += _ => ClosePasswordOverlay();
        overlayCol.AddChild(_overlayPasswordInput);

        var overlayActionsRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalAlignment = HAlignment.Right,
            SeparationOverride = 6
        };

        var cancelBtn = new ContentButton
        {
            Name = $"{namePrefix}NetworkOverlayCancelButton",
            Text = "Cancel",
            MinWidth = 72,
            MinHeight = 26
        };
        cancelBtn.OnPressed += _ => ClosePasswordOverlay();

        var connectBtn = new ContentButton
        {
            Name = $"{namePrefix}NetworkOverlayConnectButton",
            Text = "Connect",
            MinWidth = 84,
            MinHeight = 26
        };
        connectBtn.OnPressed += _ => SubmitPasswordOverlay();

        overlayActionsRow.AddChild(cancelBtn);
        overlayActionsRow.AddChild(connectBtn);
        overlayCol.AddChild(overlayActionsRow);

        overlayCard.AddChild(overlayCol);
        _passwordOverlay.AddChild(overlayCard);
    }

    public void ClosePasswordOverlay()
    {
        _pendingSsid = string.Empty;
        _overlayPasswordInput.Clear();
        _passwordOverlay.Visible = false;
    }

    private void OpenPasswordOverlay(string ssid, string displayName)
    {
        _pendingSsid = ssid;
        _overlayNetworkLabel.Text = $"Network: {displayName}";
        _overlayPasswordInput.Clear();
        _passwordOverlay.Visible = true;
        _overlayPasswordInput.GrabKeyboardFocus();
    }

    private void SubmitPasswordOverlay()
    {
        var ssid = _pendingSsid;
        var password = _overlayPasswordInput.Text;
        ClosePasswordOverlay();
        _onSetNetwork(ssid, password);
    }

    public void Update(OsHardwareSummaryDto hw, bool hideWhenNoNic = false)
    {
        if (hideWhenNoNic)
        {
            Visible = hw.HasNetworkCard;
            if (!hw.HasNetworkCard)
            {
                ClosePasswordOverlay();
                return;
            }
        }

        var ssidText = string.IsNullOrEmpty(hw.ConfiguredSsid) ? "Auto (Open)" : hw.ConfiguredSsid;
        var linkText = hw.IsNetworkDisconnected ? "DISCONNECTED" : (hw.NetworkLabel ?? "OFFLINE");
        _statusLabel.Text = $"Configured SSID: {ssidText}{(hw.HasNetworkPassword ? " [Password Set]" : "")}   |   Link: {linkText}";
        _disconnectBtn.Disabled = hw.IsNetworkDisconnected;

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
            var capturedDisplayName = net.NetworkId;
            var requiresPassword = net.RequiresPassword;
            var lockTag = requiresPassword ? " [SECURED]" : " [OPEN]";
            var connTag = net.IsConnected ? " *" : string.Empty;
            var netBtn = new ContentButton
            {
                Text = $"{net.NetworkId}{lockTag}{connTag}",
                ToolTip = requiresPassword
                    ? "Click to enter password and connect"
                    : "Click to connect",
                Pressed = net.IsConnected,
                MinHeight = 24
            };
            netBtn.OnPressed += _ =>
            {
                if (requiresPassword)
                    OpenPasswordOverlay(capturedNetId, capturedDisplayName);
                else
                    _onSetNetwork(capturedNetId, string.Empty);
            };
            _availableNetworksWrap.AddChild(netBtn);
        }
    }
}
