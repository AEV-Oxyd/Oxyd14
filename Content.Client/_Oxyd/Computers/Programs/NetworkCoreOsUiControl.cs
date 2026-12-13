using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Specialized Station Network Core OS UI (<c>/bin/netcore_os.ntos</c>) running on <c>StationNetworkRouter</c>.
/// Unified shell hosting Core telemetry &amp; record provisioning, tiled App Launcher, System hardware/ports,
/// OS-level authentication, and mounted child system programs (Router Admin, Terminal, File Browser, Packet Sniffer).
/// </summary>
public sealed partial class NetworkCoreOsUiControl : BaseOsUiControl
{
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _hwLabel;

    private readonly ContentBoxContainer _unifiedNavBar;
    private readonly ContentButton _coreTabBtn;
    private readonly ContentButton _installedTabBtn;
    private readonly ContentButton _systemTabBtn;
    private readonly ContentButton _refreshBtn;
    private readonly ContentButton _topEjectDiskBtn;
    private readonly ContentButton _osAccBtn;
    private readonly ContentButton _osAuthBtn;
    private readonly TextureRect _osAuthCardBg;
    private bool _hasOsAuth;
    private string _nextAccPath = string.Empty;
    private readonly OsActiveAppsBar _activeAppsBar;

    private readonly ContentBoxContainer _coreView;
    private readonly ContentLabel _dataServerLabel;
    private readonly ContentLabel _statsSummaryLabel;
    private readonly ContentLabel _lastSyncLabel;
    private readonly ContentBoxContainer _syncLogsContainer;

    private readonly ContentLabel _routerHeaderLabel;
    private readonly ContentLabel _routerLockLabel;
    private readonly ContentBoxContainer _routerControlsBox;
    private readonly ContentLineEdit _routerGuidInput;
    private readonly ContentLineEdit _routerDnsNameInput;
    private readonly ContentLineEdit _routerDnsGuidInput;
    private readonly ContentLineEdit _routerNetIdInput;
    private readonly ContentLineEdit _routerNetPwInput;
    private readonly ContentLineEdit _routerPeerIdInput;
    private readonly ContentLineEdit _routerPeerPwInput;
    private readonly ContentBoxContainer _routerAdminList;
    private string? _lastSyncedNetId;
    private string? _lastSyncedNetPw;

    private readonly ContentBoxContainer _installedView;
    private readonly ContentWrapContainer _appsGrid;

    private readonly ContentBoxContainer _systemView;
    private readonly ContentPanelContainer _networkStatusPill;
    private readonly StyleBoxFlat _networkStatusStyle;
    private readonly ContentLabel _networkStatusLabel;
    private readonly ContentWrapContainer _slotActionsWrap;
    private readonly ContentLabel _sysNetworkSummaryLabel;
    private readonly ContentLineEdit _sysDnsNameInput;
    private readonly ContentLineEdit _sysDnsGuidInput;
    private readonly ContentBoxContainer _sysDnsAddRow;
    private readonly ContentBoxContainer _sysDnsList;
    private readonly ContentLabel _componentsHeaderLabel;
    private readonly ContentBoxContainer _componentsContainer;
    private readonly ContentBoxContainer _portsContainer;

    public NetworkCoreOsUiControl()
    {
        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 5,
            RectClipContent = true
        };

        // ---------------------------------------------------------------------
        // UNIFIED TOP NAVIGATION + AUTH + HARDWARE BAR
        // ---------------------------------------------------------------------
        var topBarPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            RectClipContent = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1722"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };

        var topBarRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _unifiedNavBar = new ContentBoxContainer
        {
            Name = "NetworkCoreNavBar",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        _coreTabBtn = new ContentButton { Name = "NetCoreTabCoreBtn", Text = "Router & Core", MinWidth = 104, SetHeight = TopBarItemHeight, VerticalAlignment = VAlignment.Center, Pressed = true };
        _coreTabBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SetTab, tabIndex: (int) NetworkCoreOsView.Core));

        _installedTabBtn = new ContentButton { Name = "NetCoreTabAppsBtn", Text = "Apps", MinWidth = 60, SetHeight = TopBarItemHeight, VerticalAlignment = VAlignment.Center };
        _installedTabBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SetTab, tabIndex: (int) NetworkCoreOsView.Apps));

        _systemTabBtn = new ContentButton
        {
            Name = "TabSystemButton",
            Text = string.Empty,
            ToolTip = "System",
            Icon = Icons.TryLoadTexture(IconSystem),
            IconSize = new Vector2(14, 14),
            MinWidth = 28f,
            SetHeight = TopBarItemHeight,
            VerticalAlignment = VAlignment.Center
        };
        _systemTabBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SetTab, tabIndex: (int) NetworkCoreOsView.System));

        _refreshBtn = new ContentButton { Text = "Refresh", MinWidth = 66, SetHeight = TopBarItemHeight, VerticalAlignment = VAlignment.Center, ToolTip = "Refresh router directory and connected devices" };
        _refreshBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.Refresh));

        _activeAppsBar = new OsActiveAppsBar();

        _unifiedNavBar.AddChild(_coreTabBtn);
        _unifiedNavBar.AddChild(_installedTabBtn);
        _unifiedNavBar.AddChild(_systemTabBtn);
        _unifiedNavBar.AddChild(_refreshBtn);
        _unifiedNavBar.AddChild(_activeAppsBar);

        var rightBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            VerticalAlignment = VAlignment.Center,
            SeparationOverride = 6
        };

        _networkStatusPill = CreateNetworkStatusPill("NetworkCore", out _networkStatusStyle, out _networkStatusLabel);
        rightBar.AddChild(_networkStatusPill);

        rightBar.AddChild(CreateClockPill("NetworkCoreClockLabel"));

        _topEjectDiskBtn = new ContentButton
        {
            Name = "TopEjectDiskButton",
            Icon = Icons.TryLoadTexture(IconEject),
            IconSize = new Vector2(14, 14),
            Text = string.Empty,
            ToolTip = "Eject Data Disk",
            MinWidth = 28f,
            SetHeight = TopBarItemHeight,
            VerticalAlignment = VAlignment.Center,
            Visible = false
        };
        _topEjectDiskBtn.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.EjectDisk));
        rightBar.AddChild(_topEjectDiskBtn);

        _osAccBtn = new ContentButton
        {
            Name = "NetCoreOsAccSelectorButton",
            Text = "Key",
            ToolTip = "Select .acc access keyfile for OS session",
            SetHeight = TopBarItemHeight,
            Visible = false,
            VerticalAlignment = VAlignment.Center
        };
        _osAccBtn.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.SelectAcc, _nextAccPath));
        rightBar.AddChild(_osAccBtn);

        _osAuthBtn = new ContentButton
        {
            Name = "NetCoreOsAuthButton",
            Text = "Auth",
            ToolTip = "Swipe ID card to authenticate OS session",
            SetHeight = TopBarItemHeight,
            VerticalAlignment = VAlignment.Center
        };
        _osAuthBtn.OnPressed += _ =>
        {
            if (_hasOsAuth)
                SendProgramMessage(new OsLogoutAuthMessage());
            else
                SendProgramMessage(new OsSwipeAuthMessage());
        };
        _osAuthCardBg = AttachInsertedIdCardBackground(_osAuthBtn, EntMan);
        rightBar.AddChild(_osAuthBtn);

        var shutDownBtn = new ContentButton
        {
            Name = "NetworkCoreShutDownButton",
            Text = "Shut Down",
            SetWidth = 96,
            SetHeight = TopBarItemHeight,
            VerticalAlignment = VAlignment.Center
        };
        shutDownBtn.OnPressed += _ => SendProgramMessage(new OsShutDownMessage());
        rightBar.AddChild(shutDownBtn);

        topBarRow.AddChild(_unifiedNavBar);
        topBarRow.AddChild(rightBar);
        topBarPanel.AddChild(topBarRow);
        root.AddChild(topBarPanel);

        // ---------------------------------------------------------------------
        // TAB 0: CORE & AUTOMATIC RECORD PROVISIONING
        // ---------------------------------------------------------------------
        _coreView = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var headerPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1926"),
                BorderColor = Color.FromHex("#00A8CC"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 5,
                ContentMarginBottomOverride = 5
            }
        };
        var headerBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2
        };
        _headerLabel = new ContentLabel
        {
            Name = "NetworkCoreHeaderLabel",
            Text = "STATION NETWORK CORE OS",
            FontColorOverride = Color.FromHex("#00E5FF"),
            HorizontalExpand = true
        };
        _hwLabel = new ContentLabel
        {
            Text = "Initializing core telemetry...",
            FontColorOverride = Color.FromHex("#88B8CC"),
            HorizontalExpand = true
        };
        headerBox.AddChild(_headerLabel);
        headerBox.AddChild(_hwLabel);
        headerPanel.AddChild(headerBox);
        _coreView.AddChild(headerPanel);

        var statusCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1D2C"),
                BorderColor = Color.FromHex("#1E4D6B"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var statusCardBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _dataServerLabel = new ContentLabel
        {
            Name = "NetCoreDataServerLabel",
            Text = "Data Servers: Checking...",
            FontColorOverride = Color.FromHex("#88EECC"),
            HorizontalExpand = true
        };
        _statsSummaryLabel = new ContentLabel
        {
            Name = "NetCoreStatsSummaryLabel",
            Text = "Devices: 0 | Cameras: 0 | Sessions: 0 | Blacklisted: 0 | Packets: 0",
            FontColorOverride = Color.FromHex("#D0EEF8"),
            HorizontalExpand = true
        };
        _lastSyncLabel = new ContentLabel
        {
            Name = "NetCoreLastSyncLabel",
            Text = "Last Sync: --",
            FontColorOverride = Color.FromHex("#99C4D6"),
            HorizontalExpand = true
        };

        statusCardBox.AddChild(_dataServerLabel);
        statusCardBox.AddChild(_statsSummaryLabel);
        statusCardBox.AddChild(_lastSyncLabel);
        statusCard.AddChild(statusCardBox);
        _coreView.AddChild(statusCard);

        var mainSplit = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        // Integrated Router Admin Panel (left, primary)
        var routerPanel = new ContentPanelContainer
        {
            Name = "NetCoreRouterAdminPanel",
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.75f,
            RectClipContent = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var routerPanelBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 4
        };
        _routerHeaderLabel = new ContentLabel
        {
            Name = "NetCoreRouterAdminHeader",
            Text = "ROUTER ADMIN",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        routerPanelBox.AddChild(_routerHeaderLabel);

        _routerLockLabel = new ContentLabel
        {
            Name = "NetCoreRouterLockLabel",
            Text = "ROUTER LOCKED — Swipe authorized ID card to unlock.",
            HorizontalExpand = true,
            VerticalExpand = true,
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#FF8888"),
            Visible = false
        };
        routerPanelBox.AddChild(_routerLockLabel);

        _routerControlsBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 4
        };

        var guidRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _routerGuidInput = new ContentLineEdit
        {
            Name = "NetCoreBlacklistGuidInput",
            HorizontalExpand = true,
            PlaceHolder = "Target GUID..."
        };
        var blkBtn = new ContentButton { Name = "NetCoreBlacklistButton", Text = "Blacklist", MinWidth = 72 };
        blkBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
            NetworkCoreOsAction.RouterBlacklistGuid,
            command: _routerGuidInput.Text ?? string.Empty));
        var unblkBtn = new ContentButton { Name = "NetCoreUnblockButton", Text = "Unblock", MinWidth = 68 };
        unblkBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
            NetworkCoreOsAction.RouterUnblacklistGuid,
            command: _routerGuidInput.Text ?? string.Empty));
        guidRow.AddChild(_routerGuidInput);
        guidRow.AddChild(blkBtn);
        guidRow.AddChild(unblkBtn);
        _routerControlsBox.AddChild(guidRow);

        var dnsRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _routerDnsNameInput = new ContentLineEdit
        {
            Name = "NetCoreDnsNameInput",
            HorizontalExpand = true,
            PlaceHolder = "DNS Hostname..."
        };
        _routerDnsGuidInput = new ContentLineEdit
        {
            Name = "NetCoreDnsGuidInput",
            HorizontalExpand = true,
            PlaceHolder = "Target GUID..."
        };
        var setDnsBtn = new ContentButton { Name = "NetCoreAddDnsButton", Text = "Add DNS", MinWidth = 72 };
        setDnsBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
            NetworkCoreOsAction.RouterSetDns,
            command: _routerDnsNameInput.Text ?? string.Empty,
            argument: _routerDnsGuidInput.Text ?? string.Empty));
        dnsRow.AddChild(_routerDnsNameInput);
        dnsRow.AddChild(_routerDnsGuidInput);
        dnsRow.AddChild(setDnsBtn);
        _routerControlsBox.AddChild(dnsRow);

        var netRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _routerNetIdInput = new ContentLineEdit
        {
            Name = "NetCoreNetIdInput",
            HorizontalExpand = true,
            PlaceHolder = "Router Network ID (SSID)..."
        };
        _routerNetPwInput = new ContentLineEdit
        {
            Name = "NetCoreNetPwInput",
            HorizontalExpand = true,
            PlaceHolder = "Network Password..."
        };
        var setNetBtn = new ContentButton { Name = "NetCoreSetNetButton", Text = "Set Net", MinWidth = 72 };
        setNetBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
            NetworkCoreOsAction.RouterSetNetworkConfig,
            command: _routerNetIdInput.Text ?? string.Empty,
            argument: _routerNetPwInput.Text ?? string.Empty));
        netRow.AddChild(_routerNetIdInput);
        netRow.AddChild(_routerNetPwInput);
        netRow.AddChild(setNetBtn);
        _routerControlsBox.AddChild(netRow);

        var peerRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _routerPeerIdInput = new ContentLineEdit
        {
            Name = "NetCorePeerIdInput",
            HorizontalExpand = true,
            PlaceHolder = "Peer Network ID..."
        };
        _routerPeerPwInput = new ContentLineEdit
        {
            Name = "NetCorePeerPwInput",
            HorizontalExpand = true,
            PlaceHolder = "Peer Password..."
        };
        var setPeerBtn = new ContentButton { Name = "NetCoreAddPeerKeyButton", Text = "Add Peer Key", MinWidth = 96 };
        setPeerBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
            NetworkCoreOsAction.RouterSetPeerPassword,
            command: _routerPeerIdInput.Text ?? string.Empty,
            argument: _routerPeerPwInput.Text ?? string.Empty));
        peerRow.AddChild(_routerPeerIdInput);
        peerRow.AddChild(_routerPeerPwInput);
        peerRow.AddChild(setPeerBtn);
        _routerControlsBox.AddChild(peerRow);

        var routerScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _routerAdminList = new ContentBoxContainer
        {
            Name = "NetCoreRouterAdminList",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        routerScroll.AddChild(_routerAdminList);
        _routerControlsBox.AddChild(routerScroll);
        routerPanelBox.AddChild(_routerControlsBox);
        routerPanel.AddChild(routerPanelBox);

        // Provisioning & Sync Log Panel (right)
        var syncPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 0.85f,
            RectClipContent = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var syncPanelBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 4
        };
        syncPanelBox.AddChild(new ContentLabel
        {
            Text = "PROVISIONING & SYNC LOG:",
            FontColorOverride = Color.FromHex("#77B8D4")
        });

        var logScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _syncLogsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2
        };
        logScroll.AddChild(_syncLogsContainer);
        syncPanelBox.AddChild(logScroll);
        syncPanel.AddChild(syncPanelBox);

        mainSplit.AddChild(routerPanel);
        mainSplit.AddChild(syncPanel);
        _coreView.AddChild(mainSplit);
        root.AddChild(_coreView);

        // ---------------------------------------------------------------------
        // TAB 1: INSTALLED EXECUTABLES (TILED LAUNCHER)
        // ---------------------------------------------------------------------
        _installedView = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false
        };
        var appScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _appsGrid = new ContentWrapContainer
        {
            HorizontalExpand = true,
            HorizontalSeparation = 8,
            VerticalSeparation = 8
        };
        appScroll.AddChild(_appsGrid);
        _installedView.AddChild(appScroll);
        root.AddChild(_installedView);

        // ---------------------------------------------------------------------
        // TAB 2: SYSTEM HARDWARE, CREDENTIALS & DEVICELINK PORTS
        // ---------------------------------------------------------------------
        _systemView = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false
        };
        var sysScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        var sysInner = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _slotActionsWrap = new ContentWrapContainer { HorizontalSeparation = 6, VerticalSeparation = 4 };
        sysInner.AddChild(_slotActionsWrap);

        var sysNetworkCard = new ContentPanelContainer
        {
            Name = "NetCoreConfigNetworkCard",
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
        var sysNetCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        sysNetCol.AddChild(new ContentLabel
        {
            Name = "NetCoreConfigNetworkHeader",
            Text = "NETWORK",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
        });
        _sysNetworkSummaryLabel = new ContentLabel
        {
            Name = "NetCoreConfigNetworkLabel",
            Text = "Network: OPEN | Shared DNS Records: 0",
            FontColorOverride = Color.FromHex("#E0F7FA"),
            HorizontalExpand = true
        };
        sysNetCol.AddChild(_sysNetworkSummaryLabel);

        _sysDnsAddRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _sysDnsNameInput = new ContentLineEdit
        {
            Name = "NetCoreConfigDnsNameInput",
            HorizontalExpand = true,
            PlaceHolder = "DNS Tag..."
        };
        _sysDnsGuidInput = new ContentLineEdit
        {
            Name = "NetCoreConfigDnsGuidInput",
            HorizontalExpand = true,
            PlaceHolder = "Target GUID..."
        };
        var sysAddDnsBtn = new ContentButton
        {
            Name = "NetCoreConfigAddDnsButton",
            Text = "Add DNS",
            MinWidth = 72
        };
        sysAddDnsBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
            NetworkCoreOsAction.RouterSetDns,
            command: _sysDnsNameInput.Text ?? string.Empty,
            argument: _sysDnsGuidInput.Text ?? string.Empty));
        _sysDnsAddRow.AddChild(_sysDnsNameInput);
        _sysDnsAddRow.AddChild(_sysDnsGuidInput);
        _sysDnsAddRow.AddChild(sysAddDnsBtn);
        sysNetCol.AddChild(_sysDnsAddRow);

        _sysDnsList = new ContentBoxContainer
        {
            Name = "NetCoreConfigDnsList",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        sysNetCol.AddChild(_sysDnsList);
        sysNetworkCard.AddChild(sysNetCol);
        sysInner.AddChild(sysNetworkCard);

        _componentsHeaderLabel = new ContentLabel
        {
            Name = "NetCoreInstalledComponentsHeader",
            Text = "INSTALLED COMPONENTS (0)",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        sysInner.AddChild(_componentsHeaderLabel);

        _componentsContainer = new ContentBoxContainer
        {
            Name = "SystemInstalledComponentsContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        sysInner.AddChild(_componentsContainer);

        sysInner.AddChild(new ContentLabel
        {
            Text = "DEVICE LINK PORTS:",
            FontColorOverride = Color.FromHex("#00D4FF")
        });
        _portsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        sysInner.AddChild(_portsContainer);

        sysScroll.AddChild(sysInner);
        _systemView.AddChild(sysScroll);
        root.AddChild(_systemView);

        // ---------------------------------------------------------------------
        // TAB 3: MOUNTED CHILD PROGRAM VIEWPORT
        // ---------------------------------------------------------------------
        root.AddChild(ChildViewport);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not NetworkCoreOsUiState state)
            return;

        ActiveChildNet = state.ActiveChildProgram;
        var hw = state.Hardware;

        var activeView = state.CurrentTab;
        if (activeView == NetworkCoreOsView.ActiveApp && state.ActiveChildProgram == null)
            activeView = NetworkCoreOsView.Core;

        _headerLabel.Text = $"{state.HostName} — NETWORK CORE OS [{state.DeviceGuid}]";
        _hwLabel.Text = $"CPU: {hw.CpuMhz}MHz | RAM: {hw.RamUsedMb}/{hw.RamTotalMb} QB | HDD: {ComputerSizeFormat.FormatStorageQb(hw.StorageUsedBytes)} | NIC: {(hw.HasNetworkCard ? "ONLINE" : "OFFLINE")}";

        _coreTabBtn.Pressed = activeView == NetworkCoreOsView.Core;
        _installedTabBtn.Pressed = activeView == NetworkCoreOsView.Apps;
        _systemTabBtn.Pressed = activeView == NetworkCoreOsView.System;
        _refreshBtn.Visible = activeView != NetworkCoreOsView.ActiveApp;

        _coreView.Visible = activeView == NetworkCoreOsView.Core;
        _installedView.Visible = activeView == NetworkCoreOsView.Apps;
        _systemView.Visible = activeView == NetworkCoreOsView.System;
        ChildViewport.Visible = activeView == NetworkCoreOsView.ActiveApp;

        _topEjectDiskBtn.Visible = !string.IsNullOrWhiteSpace(state.InsertedDiskName);
        _nextAccPath = UpdateAccSelectorButton(_osAccBtn, hw);
        _hasOsAuth = UpdateOsAuthControl(_osAuthBtn, _osAuthCardBg, state.OsAuthLabel, hw);
        UpdateNetworkStatusPill(_networkStatusPill, _networkStatusStyle, _networkStatusLabel, hw);

        _dataServerLabel.Text = $"Data Servers: {state.DataServerSummary}";
        _dataServerLabel.FontColorOverride = state.DataServerOnline
            ? Color.FromHex("#66EEAA")
            : Color.FromHex("#FFD166");

        _statsSummaryLabel.Text =
            $"Devices: {state.ConnectedDevicesCount} | Wi-Fi Cameras: {state.ConnectedCamerasCount} | Active Sessions: {state.ActiveConnectionsCount} | Blacklisted: {state.BlacklistedCount} | Packets: {state.RecordedPacketsCount}";
        _lastSyncLabel.Text = $"Provisioned Records: {state.AutoSyncCount} | {state.LastSyncSummary}";

        _syncLogsContainer.RemoveAllChildren();
        for (var i = state.SyncLogs.Count - 1; i >= 0; i--)
        {
            _syncLogsContainer.AddChild(new ContentLabel
            {
                Text = state.SyncLogs[i],
                FontColorOverride = Color.FromHex("#CFEAF5"),
                HorizontalExpand = true
            });
        }

        RebuildRouterAdminView(state.RouterAdmin);

        PopulateRunningAppTabs(
            _activeAppsBar,
            state.RunningPrograms,
            state.ActiveChildProgram,
            activeView == NetworkCoreOsView.ActiveApp,
            new Vector2(14, 14));

        RebuildAppsGrid(state);
        RebuildSystemView(state);
        SyncVisibleChildProgram();
    }

    private void RebuildAppsGrid(NetworkCoreOsUiState state)
    {
        _appsGrid.RemoveAllChildren();
        var anyApp = false;

        foreach (var exec in state.InstalledExecutables)
        {
            if (exec.IsBootProgram)
                continue;

            anyApp = true;
            var iconTex = Icons.ResolveProgramIcon(exec);
            var card = new ContentPanelContainer
            {
                Name = $"AppTile_{exec.PrototypeId}",
                MinWidth = 178f,
                MaxWidth = 210f,
                RectClipContent = true,
                ToolTip = $"{exec.Name} ({exec.FilePath}) — {exec.RamUsageMb} QB RAM",
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = exec.IsRunning ? Color.FromHex("#112638") : Color.FromHex("#0D1723"),
                    BorderColor = exec.IsRunning ? Color.FromHex("#00C8EE") : Color.FromHex("#1F3950"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 8,
                    ContentMarginRightOverride = 8,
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

            var topRow = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 8
            };

            var iconFrame = new ContentPanelContainer
            {
                MinSize = new Vector2(36, 36),
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#09111B"),
                    BorderColor = exec.IsRunning ? Color.FromHex("#1E6F8C") : Color.FromHex("#1A2D40"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 4,
                    ContentMarginRightOverride = 4,
                    ContentMarginTopOverride = 4,
                    ContentMarginBottomOverride = 4
                }
            };
            if (iconTex != null)
            {
                iconFrame.AddChild(new ContentTextureRect
                {
                    Texture = iconTex,
                    DisplaySize = new Vector2(26, 26),
                    HorizontalAlignment = HAlignment.Center,
                    VerticalAlignment = VAlignment.Center
                });
            }
            topRow.AddChild(iconFrame);

            topRow.AddChild(new ContentLabel
            {
                Text = exec.Name,
                WordWrap = false,
                ClipText = true,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#E6F4FA")
            });
            col.AddChild(topRow);

            if (exec.IsRunning && exec.RunningEntity is { } runEnt)
            {
                var actionRow = new ContentBoxContainer
                {
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    SeparationOverride = 4
                };

                var openBtn = new ContentButton { Text = "Open", HorizontalExpand = true, Pressed = true };
                openBtn.OnPressed += _ => SendProgramMessage(new OsSwitchProgramMessage(runEnt));
                actionRow.AddChild(openBtn);

                var closeBtn = new ContentButton
                {
                    Text = "x",
                    MinWidth = 26,
                    ToolTip = $"Close {exec.Name}"
                };
                closeBtn.OnPressed += _ => SendProgramMessage(new OsCloseProgramMessage(runEnt));
                actionRow.AddChild(closeBtn);

                col.AddChild(actionRow);
            }
            else
            {
                var runBtn = new ContentButton { Text = "Run", HorizontalExpand = true };
                var path = exec.FilePath;
                runBtn.OnPressed += _ => SendProgramMessage(new OsLaunchProgramMessage(path));
                col.AddChild(runBtn);
            }

            card.AddChild(col);
            _appsGrid.AddChild(card);
        }

        if (!anyApp)
        {
            _appsGrid.AddChild(new ContentLabel
            {
                Text = "No applications installed.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
    }

    private void RebuildSystemView(NetworkCoreOsUiState state)
    {
        var hw = state.Hardware;

        _slotActionsWrap.RemoveAllChildren();
        foreach (var accPath in hw.AvailableAccFiles)
        {
            var isSelected = string.Equals(accPath, hw.SelectedAccFile, StringComparison.OrdinalIgnoreCase);
            var chip = new ContentButton
            {
                Text = $"Key: {accPath}",
                Pressed = isSelected,
                ToolTip = isSelected ? $"Clear active key {accPath}" : $"Authenticate OS session with {accPath}"
            };
            var captured = accPath;
            chip.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.SelectAcc, isSelected ? string.Empty : captured));
            _slotActionsWrap.AddChild(chip);
        }

        _sysDnsList.RemoveAllChildren();
        if (state.RouterAdmin is { } routerState)
        {
            var ssidDisplay = string.IsNullOrEmpty(routerState.NetworkId)
                ? "OPEN"
                : $"{routerState.NetworkId}{(string.IsNullOrEmpty(routerState.NetworkPassword) ? string.Empty : " [LOCKED]")}";
            _sysNetworkSummaryLabel.Text = $"Network: {ssidDisplay}   |   Shared DNS Records: {routerState.DnsRecords.Count}";
            _sysDnsAddRow.Visible = !routerState.IsLocked;

            if (routerState.IsLocked)
            {
                _sysDnsList.AddChild(new ContentLabel
                {
                    Text = "  Router locked — swipe authorized ID card to modify DNS.",
                    FontColorOverride = Color.FromHex("#FF8888"),
                    HorizontalExpand = true
                });
            }
            else if (routerState.DnsRecords.Count == 0)
            {
                _sysDnsList.AddChild(new ContentLabel
                {
                    Text = "  (No shared DNS records)",
                    FontColorOverride = Color.FromHex("#778899"),
                    HorizontalExpand = true
                });
            }
            else
            {
                foreach (var (k, v) in routerState.DnsRecords)
                {
                    var capturedKey = k;
                    var row = new ContentBoxContainer
                    {
                        Name = "NetCoreConfigDnsRow",
                        Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                        HorizontalExpand = true,
                        SeparationOverride = 4
                    };
                    row.AddChild(new ContentLabel
                    {
                        Text = $"  {k} -> {v}",
                        HorizontalExpand = true
                    });
                    var rmBtn = new ContentButton
                    {
                        Name = "NetCoreConfigRemoveDnsButton",
                        Text = "Remove",
                        MinWidth = 64
                    };
                    rmBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
                        NetworkCoreOsAction.RouterRemoveDns,
                        command: capturedKey));
                    row.AddChild(rmBtn);
                    _sysDnsList.AddChild(row);
                }
            }
        }
        else
        {
            _sysNetworkSummaryLabel.Text = "Network: No active router";
            _sysDnsAddRow.Visible = false;
        }

        PopulateInstalledComponents(_componentsContainer, _componentsHeaderLabel, hw.InstalledComponents);
        PopulateMirroredPorts(_portsContainer, state.MirroredPorts);
    }
}
