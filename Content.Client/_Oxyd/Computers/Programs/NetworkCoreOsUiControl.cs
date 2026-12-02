using System.Collections.Generic;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Clock;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Specialized Station Network Core OS UI (<c>/bin/netcore_os.ntos</c>) running on <c>StationNetworkRouter</c>.
/// Unified shell hosting Core telemetry &amp; record provisioning, tiled App Launcher, System hardware/ports,
/// OS-level authentication, and mounted child system programs (Router Admin, Terminal, File Browser, Packet Sniffer).
/// </summary>
public sealed partial class NetworkCoreOsUiControl : ProgramUiControl, IOsProgramUiHost
{
    private const string IconSystem = "/Textures/Interface/VerbIcons/settings.svg.192dpi.png";
    private const string IconClock = "/Textures/Interface/VerbIcons/clock.svg.192dpi.png";
    private const string IconEject = "/Textures/Interface/VerbIcons/eject.svg.192dpi.png";

    [Dependency] private IEntityManager _entMan = default!;

    private readonly ProgramIconResolver _icons;
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _hwLabel;
    private readonly ContentLabel _clockBadgeLabel;
    private int _lastStationSeconds = -1;

    private readonly ContentWrapContainer _unifiedNavBar;
    private readonly ContentButton _coreTabBtn;
    private readonly ContentButton _installedTabBtn;
    private readonly ContentButton _systemTabBtn;
    private readonly ContentButton _refreshBtn;
    private readonly ContentButton _topEjectDiskBtn;
    private readonly ContentButton _osAccBtn;
    private readonly ContentButton _osAuthBtn;
    private bool _hasOsAuth;
    private string _nextAccPath = string.Empty;
    private readonly List<Control> _inlineRunningTabs = new();

    private readonly ContentBoxContainer _coreView;
    private readonly ContentLabel _dataServerLabel;
    private readonly ContentLabel _statsSummaryLabel;
    private readonly ContentLabel _lastSyncLabel;
    private readonly ContentButton _autoSyncToggleBtn;
    private readonly ContentButton _forceSyncBtn;
    private readonly ContentBoxContainer _syncLogsContainer;

    private readonly ContentBoxContainer _installedView;
    private readonly ContentWrapContainer _appsGrid;

    private readonly ContentBoxContainer _systemView;
    private readonly ContentLabel _sysDetailsLabel;
    private readonly ContentWrapContainer _slotActionsWrap;
    private readonly ContentLabel _componentsHeaderLabel;
    private readonly ContentBoxContainer _componentsContainer;
    private readonly ContentBoxContainer _portsContainer;

    private readonly ContentBoxContainer _childViewport;
    private readonly Dictionary<EntityUid, ProgramUiControl> _mountedChildren = new();
    private NetEntity? _activeChildNet;

    public NetworkCoreOsUiControl()
    {
        IoCManager.InjectDependencies(this);
        _icons = new ProgramIconResolver(
            _entMan,
            IoCManager.Resolve<IPrototypeManager>(),
            IoCManager.Resolve<IResourceCache>(),
            IoCManager.Resolve<IComponentFactory>());

        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;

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

        _unifiedNavBar = new ContentWrapContainer
        {
            Name = "NetworkCoreNavBar",
            HorizontalExpand = true,
            HorizontalSeparation = 4,
            VerticalSeparation = 4
        };

        _coreTabBtn = new ContentButton { Name = "NetCoreTabCoreBtn", Text = "Core & Sync", MinWidth = 92, Pressed = true };
        _coreTabBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SetTab, tabIndex: (int) NetworkCoreOsView.Core));

        _installedTabBtn = new ContentButton { Name = "NetCoreTabAppsBtn", Text = "Apps", MinWidth = 60 };
        _installedTabBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SetTab, tabIndex: (int) NetworkCoreOsView.Apps));

        _systemTabBtn = new ContentButton
        {
            Name = "TabSystemButton",
            Text = "System",
            Icon = _icons.TryLoadTexture(IconSystem),
            IconSize = new Vector2(14, 14),
            MinWidth = 74
        };
        _systemTabBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SetTab, tabIndex: (int) NetworkCoreOsView.System));

        _refreshBtn = new ContentButton { Text = "Refresh", MinWidth = 66, ToolTip = "Refresh router directory and connected devices" };
        _refreshBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.Refresh));

        _unifiedNavBar.AddChild(_coreTabBtn);
        _unifiedNavBar.AddChild(_installedTabBtn);
        _unifiedNavBar.AddChild(_systemTabBtn);
        _unifiedNavBar.AddChild(_refreshBtn);

        var rightBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            VerticalAlignment = VAlignment.Center,
            SeparationOverride = 6
        };

        _topEjectDiskBtn = new ContentButton
        {
            Name = "TopEjectDiskButton",
            Icon = _icons.TryLoadTexture(IconEject),
            IconSize = new Vector2(14, 14),
            Text = string.Empty,
            ToolTip = "Eject Data Disk",
            Visible = false
        };
        _topEjectDiskBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.EjectDisk));
        rightBar.AddChild(_topEjectDiskBtn);

        _osAccBtn = new ContentButton
        {
            Name = "NetCoreOsAccSelectorButton",
            Text = "Key",
            ToolTip = "Select .acc access keyfile for OS session",
            Visible = false,
            VerticalAlignment = VAlignment.Center
        };
        _osAccBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SelectAcc, argument: _nextAccPath));
        rightBar.AddChild(_osAccBtn);

        _osAuthBtn = new ContentButton
        {
            Name = "NetCoreOsAuthButton",
            Text = "Swipe ID",
            ToolTip = "Swipe ID card to authenticate OS session",
            VerticalAlignment = VAlignment.Center
        };
        _osAuthBtn.OnPressed += _ =>
        {
            SendProgramMessage(new NetworkCoreOsActionMessage(
                _hasOsAuth ? NetworkCoreOsAction.LogoutAuth : NetworkCoreOsAction.SwipeAuth));
        };
        rightBar.AddChild(_osAuthBtn);

        var clockBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            VerticalAlignment = VAlignment.Center,
            SeparationOverride = 4
        };
        var clockTex = _icons.TryLoadTexture(IconClock);
        if (clockTex != null)
        {
            clockBox.AddChild(new ContentTextureRect
            {
                Texture = clockTex,
                DisplaySize = new Vector2(13, 13),
                Modulate = Color.FromHex("#00D4FF"),
                VerticalAlignment = VAlignment.Center
            });
        }
        _clockBadgeLabel = new ContentLabel
        {
            Name = "NetworkCoreClockLabel",
            Text = "00:00:00",
            WordWrap = false,
            FontColorOverride = Color.FromHex("#88DCE8"),
            VerticalAlignment = VAlignment.Center
        };
        clockBox.AddChild(_clockBadgeLabel);
        rightBar.AddChild(clockBox);

        var shutDownBtn = new ContentButton
        {
            Name = "NetworkCoreShutDownButton",
            Text = "Shut Down",
            SetWidth = 96,
            VerticalAlignment = VAlignment.Center
        };
        shutDownBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.ShutDown));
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

        var actionRow = new ContentWrapContainer { HorizontalSeparation = 6, VerticalSeparation = 4 };
        _autoSyncToggleBtn = new ContentButton { Name = "NetCoreAutoSyncToggleBtn", Text = "Auto-Provision Personnel: ON", MinWidth = 200 };
        _autoSyncToggleBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.ToggleAutoSync));

        _forceSyncBtn = new ContentButton { Name = "NetCoreForceSyncBtn", Text = "Resync Station Records", MinWidth = 180 };
        _forceSyncBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.ForceSyncAllRecords));

        actionRow.AddChild(_autoSyncToggleBtn);
        actionRow.AddChild(_forceSyncBtn);

        statusCardBox.AddChild(_dataServerLabel);
        statusCardBox.AddChild(_statsSummaryLabel);
        statusCardBox.AddChild(_lastSyncLabel);
        statusCardBox.AddChild(actionRow);
        statusCard.AddChild(statusCardBox);
        _coreView.AddChild(statusCard);

        _coreView.AddChild(new ContentLabel
        {
            Text = "NETWORK CORE PROVISIONING & SYNC LOG:",
            FontColorOverride = Color.FromHex("#77B8D4")
        });

        var logScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MinHeight = 160f
        };
        _syncLogsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2
        };
        logScroll.AddChild(_syncLogsContainer);
        _coreView.AddChild(logScroll);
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
        _sysDetailsLabel = new ContentLabel
        {
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#B8E0EE")
        };
        sysInner.AddChild(_sysDetailsLabel);

        _slotActionsWrap = new ContentWrapContainer { HorizontalSeparation = 6, VerticalSeparation = 4 };
        sysInner.AddChild(_slotActionsWrap);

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
        _childViewport = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            RectClipContent = true
        };
        root.AddChild(_childViewport);

        AddChild(root);
        UpdateClockBadge(force: true);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        UpdateClockBadge(force: false);
    }

    private void UpdateClockBadge(bool force)
    {
        var stationTime = _entMan.TrySystem<SharedClockSystem>(out var clock)
            ? clock.GetStationTime()
            : TimeSpan.Zero;
        if (stationTime < TimeSpan.Zero)
            stationTime = TimeSpan.Zero;

        var totalSeconds = (int) stationTime.TotalSeconds;
        if (!force && totalSeconds == _lastStationSeconds)
            return;

        _lastStationSeconds = totalSeconds;
        _clockBadgeLabel.Text = $"{stationTime.Hours:D2}:{stationTime.Minutes:D2}:{stationTime.Seconds:D2}";
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not NetworkCoreOsUiState state)
            return;

        _activeChildNet = state.ActiveChildProgram;
        var hw = state.Hardware;

        var activeView = state.CurrentTab;
        if (activeView == NetworkCoreOsView.ActiveApp && state.ActiveChildProgram == null)
            activeView = NetworkCoreOsView.Core;

        _headerLabel.Text = $"{state.HostName} — NETWORK CORE OS [{state.DeviceGuid}]";
        _hwLabel.Text = $"CPU: {hw.CpuMhz}MHz | RAM: {hw.RamUsedMb}/{hw.RamTotalMb} QB | HDD: {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(hw.StorageUsedBytes)} | NIC: {(hw.HasNetworkCard ? "ONLINE" : "OFFLINE")}";

        _coreTabBtn.Pressed = activeView == NetworkCoreOsView.Core;
        _installedTabBtn.Pressed = activeView == NetworkCoreOsView.Apps;
        _systemTabBtn.Pressed = activeView == NetworkCoreOsView.System;
        _refreshBtn.Visible = activeView != NetworkCoreOsView.ActiveApp;

        _coreView.Visible = activeView == NetworkCoreOsView.Core;
        _installedView.Visible = activeView == NetworkCoreOsView.Apps;
        _systemView.Visible = activeView == NetworkCoreOsView.System;
        _childViewport.Visible = activeView == NetworkCoreOsView.ActiveApp;

        _topEjectDiskBtn.Visible = !string.IsNullOrWhiteSpace(state.InsertedDiskName);
        _nextAccPath = OsUiControl.UpdateAccSelectorButton(_osAccBtn, hw);
        _hasOsAuth = !string.IsNullOrWhiteSpace(state.OsAuthLabel);
        if (_hasOsAuth)
        {
            _osAuthBtn.Visible = true;
            _osAuthBtn.Text = $"Logout: {state.OsAuthLabel}";
            _osAuthBtn.Disabled = false;
            _osAuthBtn.ToolTip = "Clear active OS user authentication session";
        }
        else if (hw.HasInsertedIdCard)
        {
            _osAuthBtn.Visible = false;
        }
        else
        {
            _osAuthBtn.Visible = true;
            _osAuthBtn.Text = "Swipe ID";
            _osAuthBtn.Disabled = !hw.HasIdSlot;
            _osAuthBtn.ToolTip = hw.HasIdSlot
                ? "Swipe ID card to authenticate OS session"
                : "No ID card reader installed";
        }

        _dataServerLabel.Text = $"Data Servers: {state.DataServerSummary}";
        _dataServerLabel.FontColorOverride = state.DataServerOnline
            ? Color.FromHex("#66EEAA")
            : Color.FromHex("#FFD166");

        _statsSummaryLabel.Text =
            $"Devices: {state.ConnectedDevicesCount} | Wi-Fi Cameras: {state.ConnectedCamerasCount} | Active Sessions: {state.ActiveConnectionsCount} | Blacklisted: {state.BlacklistedCount} | Packets: {state.RecordedPacketsCount}";
        _lastSyncLabel.Text = $"Provisioned Records: {state.AutoSyncCount} | {state.LastSyncSummary}";

        _autoSyncToggleBtn.Text = state.AutoSyncRecords
            ? "Auto-Provision Personnel: ON"
            : "Auto-Provision Personnel: OFF";
        _autoSyncToggleBtn.Pressed = state.AutoSyncRecords;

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

        foreach (var old in _inlineRunningTabs)
        {
            if (!old.Disposed && old.Parent == _unifiedNavBar)
                _unifiedNavBar.RemoveChild(old);
        }
        _inlineRunningTabs.Clear();

        foreach (var rp in state.RunningPrograms)
        {
            if (rp.IsBootProgram || rp.RunningEntity is not { } rEnt)
                continue;

            var isFocused = activeView == NetworkCoreOsView.ActiveApp && state.ActiveChildProgram == rEnt;
            var tabPill = OsUiControl.CreateRunningAppTabPill(
                rp.Name,
                _icons.ResolveProgramIcon(rp),
                new Vector2(14, 14),
                isFocused,
                disabled: false,
                onSelect: () => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SwitchProgram, programEntity: rEnt)),
                onClose: () => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.CloseProgram, programEntity: rEnt)));

            _inlineRunningTabs.Add(tabPill);
            _unifiedNavBar.AddChild(tabPill);
        }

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
            var iconTex = _icons.ResolveProgramIcon(exec);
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
                var openBtn = new ContentButton { Text = "Open", HorizontalExpand = true, Pressed = true };
                openBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SwitchProgram, programEntity: runEnt));
                col.AddChild(openBtn);
            }
            else
            {
                var runBtn = new ContentButton { Text = "Run", HorizontalExpand = true };
                var path = exec.FilePath;
                runBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.LaunchProgram, executablePath: path));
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
        var netStr = hw.HasNetworkCard
            ? $"{Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRateQb(hw.BandwidthBps)}{(!string.IsNullOrEmpty(hw.NetworkLabel) ? $" ({hw.NetworkLabel})" : string.Empty)}"
            : "NONE";
        _sysDetailsLabel.Text =
            $"Host: {hw.HostName}   |   GUID: {hw.DeviceGuid}\n" +
            $"CPU: {hw.CpuMhz} MHz (Max {hw.MaxPrograms} apps)   |   RAM: {hw.RamUsedMb} / {hw.RamTotalMb} QB\n" +
            $"Storage: {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(hw.StorageUsedBytes)} / {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(hw.StorageTotalBytes)}   |   NIC: {netStr}\n" +
            $"DataPort: {(hw.HasDataPort ? "PRESENT" : "NONE")}   |   Inserted Disk: {state.InsertedDiskName ?? "None"}";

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
            chip.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(NetworkCoreOsAction.SelectAcc, argument: isSelected ? string.Empty : captured));
            _slotActionsWrap.AddChild(chip);
        }

        OsUiControl.PopulateInstalledComponents(_componentsContainer, _componentsHeaderLabel, hw.InstalledComponents);

        _portsContainer.RemoveAllChildren();
        if (state.MirroredPorts.Count == 0)
        {
            _portsContainer.AddChild(new ContentLabel
            {
                Text = "No device link ports available.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var port in state.MirroredPorts)
        {
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };
            var scope = port.IsHostPort ? "HOST" : "COMP";
            var dir = port.IsSource ? "OUT" : "IN ";
            var links = port.LinkedTargets.Count > 0 ? string.Join(", ", port.LinkedTargets) : "(none)";

            row.AddChild(new ContentLabel
            {
                Text = $"[{scope} {dir}] {port.PortId} ({port.PortName}) -> {links}",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#CCCCCC")
            });

            var trigBtn = new ContentButton { Text = "Pulse", MinWidth = 58 };
            var portId = port.PortId;
            var isHost = port.IsHostPort;
            trigBtn.OnPressed += _ => SendProgramMessage(new NetworkCoreOsActionMessage(
                NetworkCoreOsAction.InvokeDevicePort,
                executablePath: portId,
                isHostPort: isHost,
                command: "status"));
            row.AddChild(trigBtn);
            _portsContainer.AddChild(row);
        }
    }

    public void AttachChildProgram(EntityUid programUid, ProgramUiControl control)
    {
        if (Disposed || _childViewport.Disposed || control.Disposed)
            return;

        if (_mountedChildren.TryGetValue(programUid, out var existing) && existing != control)
        {
            if (!existing.Disposed && existing.Parent == _childViewport)
                _childViewport.RemoveChild(existing);
        }

        _mountedChildren[programUid] = control;
        if (control.Parent != _childViewport)
        {
            control.Parent?.RemoveChild(control);
            control.HorizontalExpand = true;
            control.VerticalExpand = true;
            _childViewport.AddChild(control);
        }

        SyncVisibleChildProgram();
    }

    public void DetachChildProgram(EntityUid programUid, ProgramUiControl control)
    {
        _mountedChildren.Remove(programUid);
        if (!control.Disposed && !_childViewport.Disposed && control.Parent == _childViewport)
            _childViewport.RemoveChild(control);
    }

    public void DetachAllChildPrograms()
    {
        if (!_childViewport.Disposed)
        {
            foreach (var ctrl in _mountedChildren.Values)
            {
                if (!ctrl.Disposed && ctrl.Parent == _childViewport)
                    _childViewport.RemoveChild(ctrl);
            }
        }
        _mountedChildren.Clear();
    }

    [Obsolete("Controls should only be removed from UI tree instead of being disposed")]
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            DetachAllChildPrograms();

        base.Dispose(disposing);
    }

    private void SyncVisibleChildProgram()
    {
        var targetUid = _activeChildNet != null && _entMan.TryGetEntity(_activeChildNet.Value, out var u)
            ? u
            : (EntityUid?) null;

        foreach (var (pUid, ctrl) in _mountedChildren)
            ctrl.Visible = targetUid == pUid;
    }
}
