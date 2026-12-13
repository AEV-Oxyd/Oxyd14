using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

public sealed partial class NetworkCoreOsUiControl
{
    private void RebuildRouterAdminView(RouterUiState? router)
    {
        _routerAdminList.RemoveAllChildren();
        if (router == null)
        {
            _routerHeaderLabel.Text = "ROUTER ADMIN — NO ROUTER DATA";
            _routerLockLabel.Visible = false;
            _routerControlsBox.Visible = false;
            return;
        }

        if (router.IsLocked)
        {
            _routerHeaderLabel.Text = "ROUTER ADMIN — LOCKED";
            _routerLockLabel.Text = string.IsNullOrWhiteSpace(router.StatusMessage)
                ? "ROUTER LOCKED — Swipe authorized ID card to unlock."
                : router.StatusMessage;
            _routerLockLabel.Visible = true;
            _routerControlsBox.Visible = false;
            return;
        }

        _routerLockLabel.Visible = false;
        _routerControlsBox.Visible = true;
        var netBadge = string.IsNullOrEmpty(router.NetworkId)
            ? "OPEN"
            : $"{router.NetworkId}{(string.IsNullOrEmpty(router.NetworkPassword) ? "" : " [LOCKED]")}";
        _routerHeaderLabel.Text = $"ROUTER [{router.RouterGuid}] ({netBadge}) | {(router.IsPowered ? "ONLINE" : "OFFLINE")} | DL:{ComputerSizeFormat.FormatRateQb(router.BandwidthBps)} UL:{ComputerSizeFormat.FormatRateQb(router.UploadBps)}";
        if (_lastSyncedNetId != router.NetworkId || _lastSyncedNetPw != router.NetworkPassword)
        {
            _lastSyncedNetId = router.NetworkId;
            _lastSyncedNetPw = router.NetworkPassword;
            _routerNetIdInput.Text = router.NetworkId;
            _routerNetPwInput.Text = router.NetworkPassword;
        }

        // 1. ACTIVE SESSIONS AT THE TOP
        _routerAdminList.AddChild(new ContentLabel
        {
            Name = "NetCoreActiveSessionsHeader",
            Text = $"ACTIVE SESSIONS ({router.Connections.Count}):",
            FontColorOverride = Color.FromHex("#00FF88")
        });
        if (router.Connections.Count == 0)
        {
            _routerAdminList.AddChild(new ContentLabel
            {
                Text = "  (No active sessions)",
                FontColorOverride = Color.FromHex("#778899"),
                HorizontalExpand = true
            });
        }
        else
        {
            foreach (var conn in router.Connections)
            {
                var capturedId = conn.ConnectionId;
                var row = new ContentBoxContainer
                {
                    Name = "NetCoreSessionRow",
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    SeparationOverride = 4
                };
                var desc = string.IsNullOrWhiteSpace(conn.Description) ? string.Empty : $" ({conn.Description})";
                row.AddChild(new ContentLabel
                {
                    Text = $"[{conn.ConnectionType}] {conn.SourceGuid} -> {conn.TargetGuid}{desc}",
                    HorizontalExpand = true
                });
                var killBtn = new ContentButton { Name = "NetCoreDropSessionButton", Text = "Drop", MinWidth = 52 };
                killBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
                    NetworkCoreOsAction.RouterKillConnection,
                    command: capturedId));
                row.AddChild(killBtn);
                _routerAdminList.AddChild(row);
            }
        }

        // 2. DNS RECORDS (with Remove buttons)
        _routerAdminList.AddChild(new ContentLabel
        {
            Name = "NetCoreDnsRecordsHeader",
            Text = $"DNS RECORDS ({router.DnsRecords.Count}):",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#FFE066"),
            Margin = new Thickness(0, 6, 0, 0)
        });
        if (router.DnsRecords.Count == 0)
        {
            _routerAdminList.AddChild(new ContentLabel
            {
                Text = "  (No DNS records)",
                FontColorOverride = Color.FromHex("#778899"),
                HorizontalExpand = true
            });
        }
        else
        {
            foreach (var (k, v) in router.DnsRecords)
            {
                var capturedKey = k;
                var row = new ContentBoxContainer
                {
                    Name = "NetCoreDnsRow",
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    SeparationOverride = 4
                };
                row.AddChild(new ContentLabel
                {
                    Text = $"  {k} -> {v}",
                    HorizontalExpand = true
                });
                var rmBtn = new ContentButton { Name = "NetCoreRemoveDnsButton", Text = "Remove", MinWidth = 64 };
                rmBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
                    NetworkCoreOsAction.RouterRemoveDns,
                    command: capturedKey));
                row.AddChild(rmBtn);
                _routerAdminList.AddChild(row);
            }
        }

        // 3. CONNECTED DEVICES
        _routerAdminList.AddChild(new ContentLabel
        {
            Name = "NetCoreConnectedDevicesHeader",
            Text = $"CONNECTED DEVICES ({router.ConnectedDevices.Count}):",
            FontColorOverride = Color.FromHex("#00D4FF"),
            Margin = new Thickness(0, 6, 0, 0)
        });
        var shownGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (router.ConnectedDevices.Count == 0)
        {
            _routerAdminList.AddChild(new ContentLabel
            {
                Text = "  (No connected devices)",
                FontColorOverride = Color.FromHex("#778899"),
                HorizontalExpand = true
            });
        }
        else
        {
            foreach (var dev in router.ConnectedDevices)
            {
                shownGuids.Add(dev.Guid);
                var capturedGuid = dev.Guid;
                var isBlacklisted = dev.IsBlacklisted;
                var row = new ContentBoxContainer
                {
                    Name = "NetCoreDeviceRow",
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    SeparationOverride = 4
                };
                row.AddChild(new ContentLabel
                {
                    Text = $"{dev.Guid} - {dev.Name} ({(isBlacklisted ? "BLOCKED" : dev.IsOnline ? "UP" : "DOWN")})",
                    HorizontalExpand = true
                });
                var btn = new ContentButton { Text = isBlacklisted ? "Unblock" : "Block", MinWidth = 65 };
                btn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
                    isBlacklisted ? NetworkCoreOsAction.RouterUnblacklistGuid : NetworkCoreOsAction.RouterBlacklistGuid,
                    command: capturedGuid));
                row.AddChild(btn);
                _routerAdminList.AddChild(row);
            }
        }

        // 4. Extra blacklisted GUIDs not currently in ConnectedDevices
        var extraBlacklisted = new List<string>();
        foreach (var blGuid in router.BlacklistedGuids)
        {
            if (!shownGuids.Contains(blGuid))
                extraBlacklisted.Add(blGuid);
        }

        if (extraBlacklisted.Count > 0)
        {
            _routerAdminList.AddChild(new ContentLabel
            {
                Text = $"BLACKLISTED GUIDS ({extraBlacklisted.Count}):",
                FontColorOverride = Color.FromHex("#FF8888"),
                Margin = new Thickness(0, 6, 0, 0)
            });
            foreach (var blGuid in extraBlacklisted)
            {
                var capturedGuid = blGuid;
                var row = new ContentBoxContainer
                {
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    SeparationOverride = 4
                };
                row.AddChild(new ContentLabel
                {
                    Text = $"  {blGuid} (BLOCKED)",
                    HorizontalExpand = true,
                    FontColorOverride = Color.FromHex("#FF9999")
                });
                var unblkBtn = new ContentButton { Text = "Unblock", MinWidth = 65 };
                unblkBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
                    NetworkCoreOsAction.RouterUnblacklistGuid,
                    command: capturedGuid));
                row.AddChild(unblkBtn);
                _routerAdminList.AddChild(row);
            }
        }

        // 5. PEER NETWORK KEYS
        _routerAdminList.AddChild(new ContentLabel
        {
            Name = "NetCorePeerPasswordsHeader",
            Text = $"PEER NETWORK KEYS ({router.KnownNetworkPasswords.Count}):",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#BB88FF"),
            Margin = new Thickness(0, 6, 0, 0)
        });
        if (router.KnownNetworkPasswords.Count == 0)
        {
            _routerAdminList.AddChild(new ContentLabel
            {
                Text = "  (No peer passwords configured)",
                FontColorOverride = Color.FromHex("#778899"),
                HorizontalExpand = true
            });
        }
        else
        {
            foreach (var (peerId, _) in router.KnownNetworkPasswords)
            {
                var capturedPeer = peerId;
                var row = new ContentBoxContainer
                {
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    SeparationOverride = 4
                };
                row.AddChild(new ContentLabel { Text = $"  {peerId} -> ********", HorizontalExpand = true });
                var rmPeerBtn = new ContentButton { Name = "NetCoreRemovePeerKeyButton", Text = "Remove", MinWidth = 64 };
                rmPeerBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
                    NetworkCoreOsAction.RouterRemovePeerPassword,
                    command: capturedPeer));
                row.AddChild(rmPeerBtn);
                _routerAdminList.AddChild(row);
            }
        }
    }
}
