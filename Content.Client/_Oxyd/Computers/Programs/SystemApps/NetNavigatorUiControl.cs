using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// NetNavigator program UI (<c>/bin/net_navigator.nte</c>).
/// </summary>
public sealed class NetNavigatorUiControl : ProgramUiControl
{
    private const float GuidColWidth = 86f;
    private const float TypeColWidth = 96f;
    private const float AuthColWidth = 132f;
    private const float NameColWidth = 180f;

    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _probeBtn;
    private readonly ContentButton _discoverableBtn;
    private readonly ContentLineEdit _searchInput;
    private readonly ContentDropdown _filterDropdown;
    private readonly ContentRecyclerView _deviceRecycler;

    private NetNavigatorUiState? _lastState;
    private string _categoryFilter = "All";

    public NetNavigatorUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var layout = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        var overlayLayer = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        };
        LayoutContainer.SetAnchorPreset(overlayLayer, LayoutContainer.LayoutPreset.Wide);

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 5
        };
        LayoutContainer.SetAnchorPreset(root, LayoutContainer.LayoutPreset.Wide);

        var topRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _searchInput = new ContentLineEdit
        {
            Name = "NetNavigatorSearchInput",
            PlaceHolder = "Filter GUID, name, type, auth, or ports...",
            HorizontalExpand = true,
            MinHeight = 24f
        };
        _searchInput.OnTextChanged += _ => RebuildDeviceTable();

        _filterDropdown = new ContentDropdown(overlayLayer, minWidth: 120f, minHeight: 24f)
        {
            Name = "NetNavigatorFilterDropdown"
        };
        _filterDropdown.SetOptions(new[] { "All", "Servers", "Power", "Atmos", "Cameras", "Computers", "Auth Req" }, "All");
        _filterDropdown.OnSelected += selected =>
        {
            _categoryFilter = selected;
            RebuildDeviceTable();
        };

        _discoverableBtn = new ContentButton
        {
            Name = "NetNavigatorDiscoverableButton",
            Text = "Visible: ON",
            MinWidth = 88,
            MinHeight = 24f
        };
        _discoverableBtn.OnPressed += _ => SendProgramMessage(new NetNavigatorActionMessage(NetNavigatorAction.ToggleLocalDiscoverable));

        _probeBtn = new ContentButton
        {
            Name = "NetNavigatorProbeButton",
            Text = "Probe Network",
            MinWidth = 104,
            MinHeight = 24f
        };
        _probeBtn.OnPressed += _ => SendProgramMessage(new NetNavigatorActionMessage(NetNavigatorAction.Probe));

        topRow.AddChild(_searchInput);
        topRow.AddChild(_filterDropdown);
        topRow.AddChild(_discoverableBtn);
        topRow.AddChild(_probeBtn);
        root.AddChild(topRow);

        _statusLabel = new ContentLabel
        {
            Name = "NetNavigatorStatusLabel",
            Text = "Ready.",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            Visible = false,
            FontColorOverride = Color.FromHex("#88AAB8")
        };
        root.AddChild(_statusLabel);

        var colHeaderPanel = new ContentPanelContainer
        {
            Name = "NetNavigatorColumnHeader",
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1B28"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };
        var colHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        colHeaderRow.AddChild(MakeHeaderCell("GUID", GuidColWidth));
        colHeaderRow.AddChild(MakeHeaderCell("TYPE", TypeColWidth));
        colHeaderRow.AddChild(MakeHeaderCell("AUTH", AuthColWidth));
        colHeaderRow.AddChild(MakeHeaderCell("NAME", NameColWidth));
        colHeaderRow.AddChild(new ContentLabel
        {
            Text = "PORTS",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            FontColorOverride = Color.FromHex("#88CCCC")
        });
        colHeaderPanel.AddChild(colHeaderRow);
        root.AddChild(colHeaderPanel);

        _deviceRecycler = new ContentRecyclerView
        {
            Name = "NetNavigatorScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            ItemHeight = 30f,
            Separation = 4f,
            AlwaysShowBackground = true
        };
        root.AddChild(_deviceRecycler);

        layout.AddChild(root);
        layout.AddChild(overlayLayer);
        AddChild(layout);
    }

    private static ContentLabel MakeHeaderCell(string text, float width) => new()
    {
        Text = text,
        MinWidth = width,
        MaxWidth = width,
        WordWrap = false,
        ClipText = true,
        FontColorOverride = Color.FromHex("#88CCCC")
    };

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not NetNavigatorUiState state)
            return;

        _lastState = state;
        _discoverableBtn.Text = state.LocalDiscoverable ? "Visible: ON" : "Visible: OFF";
        _discoverableBtn.Pressed = state.LocalDiscoverable;

        var tsStr = state.LastProbeTime is { } ts ? $" [{ts:hh\\:mm\\:ss}]" : string.Empty;
        _statusLabel.Text = $"{state.StatusMessage}{tsStr}";
        _statusLabel.Visible = false;
        _statusLabel.FontColorOverride = state.IsOnline ? Color.FromHex("#77D4B0") : Color.FromHex("#FFD166");

        RebuildDeviceTable();
    }

    private bool MatchesCategory(DiscoverableNetworkDeviceDto dev)
    {
        return _categoryFilter switch
        {
            "Servers" => dev.DeviceType.Equals("Data Server", StringComparison.OrdinalIgnoreCase) ||
                         dev.DeviceType.Equals("Router", StringComparison.OrdinalIgnoreCase),
            "Power" => dev.DeviceType.Equals("APC", StringComparison.OrdinalIgnoreCase),
            "Atmos" => dev.DeviceType.Equals("Air Alarm", StringComparison.OrdinalIgnoreCase),
            "Cameras" => dev.DeviceType.Equals("Camera", StringComparison.OrdinalIgnoreCase),
            "Computers" => dev.DeviceType.Equals("Workstation", StringComparison.OrdinalIgnoreCase) ||
                           dev.DeviceType.Equals("PDA", StringComparison.OrdinalIgnoreCase) ||
                           dev.DeviceType.Equals("Autolathe", StringComparison.OrdinalIgnoreCase) ||
                           dev.DeviceType.Equals("Embedded", StringComparison.OrdinalIgnoreCase),
            "Auth Req" => dev.AuthRequired,
            _ => true
        };
    }

    private void RebuildDeviceTable()
    {
        if (_lastState == null)
        {
            _deviceRecycler.EmptyText = string.Empty;
            _deviceRecycler.SetItems(0, static (_, _) => new ContentLabel());
            return;
        }

        if (!_lastState.IsOnline)
        {
            _deviceRecycler.EmptyColor = Color.FromHex("#FFD166");
            _deviceRecycler.EmptyText = "Network offline — no router connection.";
            _deviceRecycler.SetItems(0, static (_, _) => new ContentLabel());
            return;
        }

        var query = (_searchInput.Text ?? string.Empty).Trim();
        var filtered = new List<DiscoverableNetworkDeviceDto>();

        foreach (var dev in _lastState.Devices)
        {
            if (!MatchesCategory(dev))
                continue;

            if (!string.IsNullOrEmpty(query) &&
                !dev.Guid.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !dev.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !dev.DeviceType.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !dev.AuthSummary.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !dev.ExtraInfo.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            filtered.Add(dev);
        }

        _deviceRecycler.EmptyColor = Color.FromHex("#8899AA");
        _deviceRecycler.EmptyText = _lastState.Devices.Count == 0
            ? "No discoverable devices responded to probe."
            : "No discovered devices match your filter.";

        _deviceRecycler.SetItems(filtered.Count, (idx, _) =>
        {
            var dev = filtered[idx];
            var card = new ContentPanelContainer
            {
                Name = "NetNavigatorDeviceRow",
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = dev.IsLocal ? Color.FromHex("#112636") : Color.FromHex("#0D1924"),
                    BorderColor = dev.IsLocal ? Color.FromHex("#00D4FF") : Color.FromHex("#1D435C"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 8,
                    ContentMarginRightOverride = 8,
                    ContentMarginTopOverride = 5,
                    ContentMarginBottomOverride = 5
                }
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 8
            };

            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorGuidLabel",
                Text = dev.Guid,
                MinWidth = GuidColWidth,
                MaxWidth = GuidColWidth,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#00E5FF")
            });

            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorTypeLabel",
                Text = dev.DeviceType,
                MinWidth = TypeColWidth,
                MaxWidth = TypeColWidth,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#BFEFFF")
            });

            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorAuthLabel",
                Text = dev.AuthSummary,
                MinWidth = AuthColWidth,
                MaxWidth = AuthColWidth,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = dev.AuthRequired ? Color.FromHex("#FFD166") : Color.FromHex("#66EEAA")
            });

            var tip = $"{dev.Name} [{dev.Guid}] | Type: {dev.DeviceType} | Auth: {dev.AuthSummary}{(string.IsNullOrEmpty(dev.ExtraInfo) ? string.Empty : $" | {dev.ExtraInfo}")}";
            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorNameLabel",
                Text = dev.Name,
                ToolTip = tip,
                MinWidth = NameColWidth,
                MaxWidth = NameColWidth,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#EAF8FF")
            });

            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorPortsLabel",
                Text = string.IsNullOrEmpty(dev.ExtraInfo) ? "-" : dev.ExtraInfo,
                ToolTip = tip,
                HorizontalExpand = true,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = string.IsNullOrEmpty(dev.ExtraInfo) ? OxydComputerTheme.TextMuted : Color.FromHex("#B8E2F4")
            });

            card.AddChild(row);
            return card;
        });
    }
}
