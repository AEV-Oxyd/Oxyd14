using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Network Master UI (/bin/net_master.nte): plots all routers and connected devices on the
/// station NavMap (using the GPS service) with their GUIDs, device-to-router lines, and
/// router-to-router connection lines.
/// </summary>
public sealed class NetworkMasterUiControl : ProgramUiControl
{
    [Dependency] private IResourceCache _cache = default!;
    [Dependency] private IGameTiming _timing = default!;

    private readonly ContentLabel _selectedLabel;
    private readonly ContentButton _scanBtn;
    private readonly ContentButton _guidsBtn;
    private readonly ContentButton _linksBtn;
    private readonly ContentButton _beaconsBtn;
    private readonly ContentButton _fitMapBtn;
    private readonly ContentLineEdit _searchInput;
    private readonly OxydDeviceNavMapControl _mapControl;
    private readonly ContentPanelContainer _offlineBanner;
    private readonly ContentLabel _offlineBannerLabel;

    private NetworkMasterUiState? _lastState;
    private string? _selectedGuid;
    private bool _showGuids = true;
    private bool _showLinks = true;
    private readonly Dictionary<string, NetworkMasterDeviceNodeDto> _nodesByGuid = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _visibleGuids = new(StringComparer.OrdinalIgnoreCase);

    public NetworkMasterUiState? LastState => _lastState;

    public NetworkMasterUiControl()
    {
        IoCManager.InjectDependencies(this);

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

        _searchInput = new ContentLineEdit
        {
            Name = "NetworkMasterSearchInput",
            PlaceHolder = "Filter GUID, name, or type...",
            HorizontalExpand = true,
            MinWidth = 140,
            MinHeight = 24f
        };
        _searchInput.OnTextChanged += _ => RebuildMap();

        _mapControl = new OxydDeviceNavMapControl("NetworkMaster", showHeaderRow: false);
        _mapControl.NavMap.PostWallDrawingAction += DrawConnectionLines;
        _mapControl.NavMap.PostDrawAction += DrawGuidLabels;
        _mapControl.MarkerSelected += key =>
        {
            _selectedGuid = key;
            RebuildMap();
        };

        _beaconsBtn = new ContentButton
        {
            Name = "NetworkMasterBeaconsButton",
            Text = "Beacons",
            ToolTip = "Toggle station navmap area beacon labels",
            MinWidth = 68,
            MinHeight = 24f,
            Pressed = _mapControl.NavMap.BeaconsVisible
        };
        _beaconsBtn.OnPressed += _ =>
        {
            var next = !_mapControl.NavMap.BeaconsVisible;
            _mapControl.NavMap.BeaconsVisible = next;
            _beaconsBtn.Pressed = next;
        };

        _fitMapBtn = new ContentButton
        {
            Name = "NetworkMasterFitMapButton",
            Text = "Fit Map",
            ToolTip = "Reset zoom and pan to fit the entire station map",
            MinWidth = 64,
            MinHeight = 24f
        };
        _fitMapBtn.OnPressed += _ => _mapControl.NavMap.RequestAutoFit();

        _guidsBtn = new ContentButton
        {
            Name = "NetworkMasterGuidsButton",
            Text = "GUIDs",
            ToolTip = "Toggle GUID labels on the map",
            MinWidth = 56,
            MinHeight = 24f,
            Pressed = true
        };
        _guidsBtn.OnPressed += _ =>
        {
            _showGuids = !_showGuids;
            _guidsBtn.Pressed = _showGuids;
        };

        _linksBtn = new ContentButton
        {
            Name = "NetworkMasterLinksButton",
            Text = "Links",
            ToolTip = "Toggle router and device connection lines",
            MinWidth = 52,
            MinHeight = 24f,
            Pressed = true
        };
        _linksBtn.OnPressed += _ =>
        {
            _showLinks = !_showLinks;
            _linksBtn.Pressed = _showLinks;
        };

        _scanBtn = new ContentButton
        {
            Name = "NetworkMasterScanButton",
            Text = "Scan Topology",
            MinWidth = 104,
            MinHeight = 24f
        };
        _scanBtn.OnPressed += _ => SendProgramMessage(new NetworkMasterActionMessage(NetworkMasterAction.Refresh));

        topRow.AddChild(_searchInput);
        topRow.AddChild(_beaconsBtn);
        topRow.AddChild(_fitMapBtn);
        topRow.AddChild(_guidsBtn);
        topRow.AddChild(_linksBtn);
        topRow.AddChild(_scanBtn);
        root.AddChild(topRow);

        _offlineBanner = new ContentPanelContainer
        {
            Name = "NetworkMasterOfflineBanner",
            HorizontalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#2A1215"),
                BorderColor = Color.FromHex("#AA3344"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        _offlineBannerLabel = new ContentLabel
        {
            Name = "NetworkMasterOfflineBannerLabel",
            Text = "GPS service unavailable.",
            FontColorOverride = Color.FromHex("#FF8888"),
            HorizontalExpand = true
        };
        _offlineBanner.AddChild(_offlineBannerLabel);
        root.AddChild(_offlineBanner);
        root.AddChild(_mapControl);

        var inspectorPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#24526E"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };
        _selectedLabel = new ContentLabel
        {
            Name = "NetworkMasterSelectedLabel",
            Text = "Click any router or device marker on the map to inspect its GUID and uplink.",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            FontColorOverride = Color.FromHex("#B8DCE8")
        };
        inspectorPanel.AddChild(_selectedLabel);
        root.AddChild(inspectorPanel);

        AddChild(root);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        UpdateScanCooldownUi();
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not NetworkMasterUiState state)
            return;

        _lastState = state;
        RebuildMap();
        UpdateScanCooldownUi();
    }

    private void UpdateScanCooldownUi()
    {
        if (_lastState?.LastScanTime is { } lastScan)
        {
            var remaining = NetworkMasterProgramComponent.ScanCooldown - (_timing.CurTime - lastScan);
            if (remaining > TimeSpan.Zero)
            {
                var secs = Math.Max(1, (int) Math.Ceiling(remaining.TotalSeconds));
                _scanBtn.Disabled = true;
                _scanBtn.Text = $"Scan ({secs}s)";
                _scanBtn.ToolTip = $"Scan topology on cooldown ({secs}s remaining)";
                return;
            }
        }

        _scanBtn.Disabled = false;
        _scanBtn.Text = "Scan Topology";
        _scanBtn.ToolTip = "Scan network topology";
    }

    private void RebuildMap()
    {
        if (_lastState == null)
            return;

        var state = _lastState;
        _nodesByGuid.Clear();
        _visibleGuids.Clear();
        foreach (var dev in state.Devices)
            _nodesByGuid[dev.Guid] = dev;

        if (!state.IsOnline || !state.HasGpsService)
        {
            _offlineBanner.Visible = true;
            _offlineBannerLabel.Text = state.StatusMessage;
            _mapControl.SetMarkers(Array.Empty<DeviceNavMapMarker>(), "Topology Map Unavailable", null);
            _selectedLabel.Text = "Topology unavailable without an active network connection and GPS service.";
            return;
        }

        _offlineBanner.Visible = false;

        var filter = (_searchInput.Text ?? string.Empty).Trim();
        var markers = new List<DeviceNavMapMarker>();
        NetworkMasterDeviceNodeDto? selectedNode = null;

        var sortedDevices = new List<NetworkMasterDeviceNodeDto>(state.Devices);
        sortedDevices.Sort((a, b) =>
        {
            var rCmp = b.IsRouter.CompareTo(a.IsRouter);
            if (rCmp != 0)
                return rCmp;
            return string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
        });

        foreach (var dev in sortedDevices)
        {
            if (!dev.HasCoords)
                continue;

            if (!string.IsNullOrEmpty(filter) &&
                !dev.Guid.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !dev.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !dev.DeviceType.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                (dev.ConnectedRouterGuid == null || !dev.ConnectedRouterGuid.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _visibleGuids.Add(dev.Guid);

            var isSelected = !string.IsNullOrEmpty(_selectedGuid) &&
                             string.Equals(dev.Guid, _selectedGuid, StringComparison.OrdinalIgnoreCase);
            if (isSelected)
                selectedNode = dev;

            var color = GetNodeColor(dev, isSelected);
            var label = dev.IsRouter
                ? $"[ROUTER] {dev.Name}\nGUID: {dev.Guid}\nPos: ({dev.LocalPosition.X:0.0}, {dev.LocalPosition.Y:0.0})"
                : $"{dev.Name} ({dev.DeviceType})\nGUID: {dev.Guid}\nRouter: {dev.ConnectedRouterGuid ?? "None"}\nPos: ({dev.LocalPosition.X:0.0}, {dev.LocalPosition.Y:0.0})";

            markers.Add(new DeviceNavMapMarker(
                dev.Entity ?? NetEntity.Invalid,
                dev.Guid,
                label,
                dev.GridEntity,
                dev.LocalPosition,
                color,
                Selected: isSelected,
                Active: dev.IsOnline,
                Blinks: dev.IsLocal));
        }

        var routerCount = 0;
        var devCount = 0;
        foreach (var d in state.Devices)
        {
            if (d.IsRouter)
                routerCount++;
            else
                devCount++;
        }

        var summary = $"Routers: {routerCount} | Devices: {devCount} | Router Links: {state.RouterLinks.Count}";
        _mapControl.SetMarkers(markers, summary, state.StationGrid);

        if (selectedNode != null)
        {
            var uplinkText = selectedNode.IsRouter
                ? "Core Router"
                : $"Uplink Router: {selectedNode.ConnectedRouterGuid ?? "None"}";
            _selectedLabel.Text = $"[{selectedNode.Guid}] {selectedNode.Name} ({selectedNode.DeviceType}) — {uplinkText} — ({selectedNode.LocalPosition.X:0.0}, {selectedNode.LocalPosition.Y:0.0})";
        }
        else
        {
            _selectedLabel.Text = $"Local: {state.LocalGuid} | Router: {state.ConnectedRouterGuid} — Click a marker to inspect.";
        }
    }

    private static Color GetNodeColor(NetworkMasterDeviceNodeDto dev, bool isSelected)
    {
        if (isSelected)
            return Color.FromHex("#FFFFFF");
        if (dev.IsRouter)
            return Color.FromHex("#FFD166");
        if (dev.IsLocal)
            return Color.FromHex("#55FF99");
        if (string.Equals(dev.DeviceType, "Camera", StringComparison.OrdinalIgnoreCase))
            return Color.FromHex("#C084FC");
        if (string.Equals(dev.DeviceType, "Data Server", StringComparison.OrdinalIgnoreCase))
            return Color.FromHex("#FF8A4C");
        return Color.FromHex("#4CE0FF");
    }

    private void DrawConnectionLines(DrawingHandleScreen handle)
    {
        if (!_showLinks || _lastState == null || !_lastState.IsOnline || !_lastState.HasGpsService)
            return;

        var navMap = _mapControl.NavMap;

        // 1) Device-to-router connection lines
        var deviceLineColor = Color.FromHex("#3BA4D8").WithAlpha(0.75f);
        var selectedLineColor = Color.FromHex("#FFFFFF").WithAlpha(0.95f);

        foreach (var dev in _lastState.Devices)
        {
            if (dev.IsRouter || !dev.HasCoords || string.IsNullOrEmpty(dev.ConnectedRouterGuid) || !_visibleGuids.Contains(dev.Guid))
                continue;

            if (!_nodesByGuid.TryGetValue(dev.ConnectedRouterGuid, out var routerNode) || !routerNode.HasCoords || !_visibleGuids.Contains(routerNode.Guid))
                continue;

            if (!navMap.TryCoordsToScreen(dev.GridEntity, dev.LocalPosition, out var pDev) ||
                !navMap.TryCoordsToScreen(routerNode.GridEntity, routerNode.LocalPosition, out var pRouter))
            {
                continue;
            }

            var isHighlighted = !string.IsNullOrEmpty(_selectedGuid) &&
                                (string.Equals(dev.Guid, _selectedGuid, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(routerNode.Guid, _selectedGuid, StringComparison.OrdinalIgnoreCase));

            handle.DrawLine(pDev, pRouter, isHighlighted ? selectedLineColor : deviceLineColor);
        }

        // 2) Router-to-router connection lines (drawn thicker via 1px offset pass)
        var routerLinkColor = Color.FromHex("#FFB84D").WithAlpha(0.95f);
        foreach (var link in _lastState.RouterLinks)
        {
            if (!_visibleGuids.Contains(link.RouterAGuid) || !_visibleGuids.Contains(link.RouterBGuid) ||
                !_nodesByGuid.TryGetValue(link.RouterAGuid, out var routerA) || !routerA.HasCoords ||
                !_nodesByGuid.TryGetValue(link.RouterBGuid, out var routerB) || !routerB.HasCoords)
            {
                continue;
            }

            if (!navMap.TryCoordsToScreen(routerA.GridEntity, routerA.LocalPosition, out var pA) ||
                !navMap.TryCoordsToScreen(routerB.GridEntity, routerB.LocalPosition, out var pB))
            {
                continue;
            }

            handle.DrawLine(pA, pB, routerLinkColor);
            handle.DrawLine(pA + new Vector2(1f, 0f), pB + new Vector2(1f, 0f), routerLinkColor);
            handle.DrawLine(pA + new Vector2(0f, 1f), pB + new Vector2(0f, 1f), routerLinkColor);
        }
    }

    private void DrawGuidLabels(DrawingHandleScreen handle)
    {
        if (!_showGuids || _lastState == null || !_lastState.IsOnline || !_lastState.HasGpsService)
            return;

        var navMap = _mapControl.NavMap;
        var fontSize = Math.Clamp((int) MathF.Round(10f * navMap.UIScale), 8, 14);
        var font = new VectorFont(_cache.GetResource<FontResource>("/Fonts/NotoSans/NotoSans-Bold.ttf"), fontSize);
        var pad = new Vector2(3f, 1.5f);
        var bg = Color.FromHex("#071019").WithAlpha(0.82f);

        foreach (var dev in _lastState.Devices)
        {
            if (!dev.HasCoords || !_visibleGuids.Contains(dev.Guid))
                continue;

            if (!navMap.TryCoordsToScreen(dev.GridEntity, dev.LocalPosition, out var screenPos))
                continue;

            var text = dev.IsRouter ? $"R:{dev.Guid}" : dev.Guid;
            var dims = handle.GetDimensions(font, text, 1f);
            var topLeft = new Vector2(screenPos.X - dims.X * 0.5f, screenPos.Y + 7f);
            var box = new UIBox2(topLeft - pad, topLeft + dims + pad);
            _visibleGuids.Add(dev.Guid);

            var isSelected = !string.IsNullOrEmpty(_selectedGuid) &&
                             string.Equals(dev.Guid, _selectedGuid, StringComparison.OrdinalIgnoreCase);

            handle.DrawRect(box, bg);
            handle.DrawString(font, topLeft, text, GetNodeColor(dev, isSelected));
        }
    }
}
