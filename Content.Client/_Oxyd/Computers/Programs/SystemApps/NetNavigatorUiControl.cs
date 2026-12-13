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

    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _probeBtn;
    private readonly ContentButton _discoverableBtn;
    private readonly ContentLineEdit _searchInput;
    private readonly ContentBoxContainer _deviceListContainer;
    private readonly Dictionary<string, ContentButton> _filterButtons = new(StringComparer.OrdinalIgnoreCase);

    private NetNavigatorUiState? _lastState;
    private string _categoryFilter = "All";

    public NetNavigatorUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 5
        };

        var topRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _headerLabel = new ContentLabel
        {
            Name = "NetNavigatorHeaderLabel",
            Text = "NETNAVIGATOR — Network Discovery",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#66EEFF")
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

        topRow.AddChild(_headerLabel);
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
            FontColorOverride = Color.FromHex("#88AAB8")
        };
        root.AddChild(_statusLabel);

        var filterRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _searchInput = new ContentLineEdit
        {
            Name = "NetNavigatorSearchInput",
            PlaceHolder = "Filter GUID, name, type, auth, or services...",
            HorizontalExpand = true,
            MinHeight = 24f
        };
        _searchInput.OnTextChanged += _ => RebuildDeviceTable();
        filterRow.AddChild(_searchInput);

        var catWrap = new ContentWrapContainer
        {
            HorizontalSeparation = 3,
            VerticalSeparation = 2,
            VerticalAlignment = VAlignment.Center
        };
        foreach (var cat in new[] { "All", "Servers", "Power/Atmos", "Cameras", "Computers", "Auth Req" })
        {
            var captured = cat;
            var btn = new ContentButton
            {
                Name = $"NetNavigatorFilter_{cat.Replace("/", "_")}",
                Text = cat,
                MinHeight = 24f,
                Pressed = cat == "All"
            };
            btn.Label.Margin = new Thickness(5, 2);
            btn.OnPressed += _ =>
            {
                _categoryFilter = captured;
                foreach (var (k, b) in _filterButtons)
                    b.Pressed = string.Equals(k, _categoryFilter, StringComparison.OrdinalIgnoreCase);
                RebuildDeviceTable();
            };
            _filterButtons[cat] = btn;
            catWrap.AddChild(btn);
        }
        filterRow.AddChild(catWrap);
        root.AddChild(filterRow);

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
        colHeaderRow.AddChild(new ContentLabel
        {
            Text = "DEVICE / DETAILS",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            FontColorOverride = Color.FromHex("#88CCCC")
        });
        colHeaderPanel.AddChild(colHeaderRow);
        root.AddChild(colHeaderPanel);

        var scroll = new ContentScrollContainer
        {
            Name = "NetNavigatorScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            AlwaysShowBackground = true
        };
        _deviceListContainer = new ContentBoxContainer
        {
            Name = "NetNavigatorDeviceList",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Margin = new Thickness(2)
        };
        scroll.AddChild(_deviceListContainer);
        root.AddChild(scroll);

        AddChild(root);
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
        var netStatus = state.IsOnline ? $"Router [{state.RouterGuid}]" : "OFFLINE";
        _headerLabel.Text = $"NETNAVIGATOR — {netStatus} ({state.Devices.Count} devices)";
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
            "Power/Atmos" => dev.DeviceType.Equals("APC", StringComparison.OrdinalIgnoreCase) ||
                             dev.DeviceType.Equals("Air Alarm", StringComparison.OrdinalIgnoreCase),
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
        _deviceListContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        if (!_lastState.IsOnline)
        {
            _deviceListContainer.AddChild(new ContentLabel
            {
                Text = "Network offline — no router connection.",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#FFD166"),
                Margin = new Thickness(6)
            });
            return;
        }

        var query = (_searchInput.Text ?? string.Empty).Trim();
        var shown = 0;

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

            shown++;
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

            var detailText = string.IsNullOrEmpty(dev.ExtraInfo)
                ? dev.Name
                : $"{dev.Name}  —  {dev.ExtraInfo}";
            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorDetailLabel",
                Text = detailText,
                ToolTip = $"{dev.Name} [{dev.Guid}] | Type: {dev.DeviceType} | Auth: {dev.AuthSummary}{(string.IsNullOrEmpty(dev.ExtraInfo) ? string.Empty : $" | {dev.ExtraInfo}")}",
                HorizontalExpand = true,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#EAF8FF")
            });

            card.AddChild(row);
            _deviceListContainer.AddChild(card);
        }

        if (shown == 0)
        {
            _deviceListContainer.AddChild(new ContentLabel
            {
                Text = _lastState.Devices.Count == 0
                    ? "No discoverable devices responded to probe."
                    : "No discovered devices match your filter.",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#8899AA"),
                Margin = new Thickness(6)
            });
        }
    }
}
