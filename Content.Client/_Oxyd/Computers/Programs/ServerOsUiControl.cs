using System.Linq;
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
/// Universal Server OS UI (<c>/bin/server_os.ntos</c>) displaying declared server services,
/// service-bound always-running applications, installed executables, and system/network controls.
/// </summary>
public sealed class ServerOsUiControl : BaseOsUiControl
{
    private readonly ContentButton _homeTabBtn;
    private readonly ContentButton _sysTabBtn;
    private readonly ContentButton _osAccBtn;
    private readonly ContentButton _osAuthBtn;
    private readonly TextureRect _osAuthCardBg;
    private bool _hasOsAuth;
    private string _nextAccPath = string.Empty;
    private readonly OsActiveAppsBar _activeAppsBar;

    private readonly ContentBoxContainer _homeView;
    private readonly ContentBoxContainer _servicesContainer;
    private readonly ContentWrapContainer _appsGrid;

    private readonly ContentBoxContainer _systemView;
    private readonly ContentLabel _hwDetailsLabel;
    private readonly ContentLineEdit _serverNameInput;
    private string? _lastSyncedServerName;
    private readonly ContentButton _remoteControlBtn;
    private readonly ContentWrapContainer _configServicesWrap;
    private readonly ContentWrapContainer _configBootAppsWrap;
    private readonly OsNetworkConfigPanel _networkPanel;
    private readonly ContentWrapContainer _slotActionsWrap;
    private readonly ContentLabel _componentsHeaderLabel;
    private readonly ContentBoxContainer _componentsContainer;
    private readonly ContentBoxContainer _portsContainer;

    public ServerOsUiControl()
    {
        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var topBar = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A131F"),
                BorderColor = Color.FromHex("#1A3C54"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };
        var topRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _homeTabBtn = new ContentButton
        {
            Name = "ServerOsHomeTabBtn",
            Text = "Services",
            Icon = Icons.TryLoadTexture(IconHome),
            IconSize = new Vector2(14, 14),
            Pressed = true
        };
        _homeTabBtn.OnPressed += _ => SendProgramMessage(new OsSetViewMessage(OsShellView.Home));

        _sysTabBtn = new ContentButton
        {
            Name = "ServerOsSystemTabBtn",
            Text = "System",
            Icon = Icons.TryLoadTexture(IconSystem),
            IconSize = new Vector2(14, 14)
        };
        _sysTabBtn.OnPressed += _ => SendProgramMessage(new OsSetViewMessage(OsShellView.System));

        _activeAppsBar = new OsActiveAppsBar();

        var clockBox = CreateClockBadge("ServerClockLabel", out _);

        _osAccBtn = new ContentButton
        {
            Name = "ServerOsAccBtn",
            Text = "Acc",
            Visible = false
        };
        _osAccBtn.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.SelectAcc, _nextAccPath));

        _osAuthBtn = new ContentButton
        {
            Name = "ServerOsAuthBtn",
            Text = "Login"
        };
        _osAuthCardBg = AttachInsertedIdCardBackground(_osAuthBtn, EntMan);
        _osAuthBtn.OnPressed += _ =>
        {
            if (_hasOsAuth)
                SendProgramMessage(new OsLogoutAuthMessage());
            else
                SendProgramMessage(new OsSwipeAuthMessage());
        };

        var shutdownBtn = new ContentButton
        {
            Name = "ServerOsShutdownBtn",
            Text = "Off",
            MinWidth = 42
        };
        shutdownBtn.OnPressed += _ => SendProgramMessage(new OsShutDownMessage());

        topRow.AddChild(_homeTabBtn);
        topRow.AddChild(_sysTabBtn);
        topRow.AddChild(_activeAppsBar);
        topRow.AddChild(clockBox);
        topRow.AddChild(_osAccBtn);
        topRow.AddChild(_osAuthBtn);
        topRow.AddChild(shutdownBtn);
        topBar.AddChild(topRow);
        root.AddChild(topBar);

        // Home View: Declared Services + Installed Applications
        _homeView = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(8, 2, 8, 8)
        };
        var homeScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        var homeInner = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        homeInner.AddChild(new ContentLabel
        {
            Name = "ServerServicesHeaderLabel",
            Text = "DECLARED SERVER SERVICES",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
        });
        _servicesContainer = new ContentBoxContainer
        {
            Name = "ServerServicesContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        homeInner.AddChild(_servicesContainer);

        homeInner.AddChild(new ContentLabel
        {
            Text = "INSTALLED APPLICATIONS",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
        });
        _appsGrid = new ContentWrapContainer
        {
            HorizontalSeparation = 8,
            VerticalSeparation = 8
        };
        homeInner.AddChild(_appsGrid);
        homeScroll.AddChild(homeInner);
        _homeView.AddChild(homeScroll);
        root.AddChild(_homeView);

        // System View
        _systemView = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            Margin = new Thickness(8, 2, 8, 8)
        };
        var sysScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        var sysInner = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        _hwDetailsLabel = new ContentLabel
        {
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#B8E0EE")
        };
        sysInner.AddChild(_hwDetailsLabel);

        var srvCfgCard = new ContentPanelContainer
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
        var srvCfgCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        srvCfgCol.AddChild(new ContentLabel
        {
            Text = "SERVER CONFIGURATION",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
        });

        var nameRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        nameRow.AddChild(new ContentLabel
        {
            Text = "Advertised Name:",
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#B8E0EE")
        });
        _serverNameInput = new ContentLineEdit
        {
            Name = "ServerOsNameInput",
            HorizontalExpand = true,
            PlaceHolder = "Default (host entity name)..."
        };
        var applyNameBtn = new ContentButton { Name = "ServerOsApplyNameBtn", Text = "Apply", MinWidth = 64 };
        applyNameBtn.OnPressed += _ => SendProgramMessage(new ServerOsSetNameMessage(_serverNameInput.Text));
        var resetNameBtn = new ContentButton { Name = "ServerOsResetNameBtn", Text = "Reset", MinWidth = 60 };
        resetNameBtn.OnPressed += _ =>
        {
            _serverNameInput.Text = string.Empty;
            SendProgramMessage(new ServerOsSetNameMessage(string.Empty));
        };
        nameRow.AddChild(_serverNameInput);
        nameRow.AddChild(applyNameBtn);
        nameRow.AddChild(resetNameBtn);
        srvCfgCol.AddChild(nameRow);

        var remoteRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _remoteControlBtn = new ContentButton
        {
            Name = "ServerOsRemoteControlBtn",
            Text = "Remote Control: ON",
            MinWidth = 180
        };
        _remoteControlBtn.OnPressed += _ => SendProgramMessage(new ServerOsToggleRemoteControlMessage());
        remoteRow.AddChild(_remoteControlBtn);
        remoteRow.AddChild(new ContentLabel
        {
            Text = "(Requires SystemAdmin clearance)",
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#8899AA")
        });
        srvCfgCol.AddChild(remoteRow);

        srvCfgCol.AddChild(new ContentLabel
        {
            Text = "Provided Services (missing apps return error/nothing on request):",
            FontColorOverride = Color.FromHex("#B8E0EE"),
            HorizontalExpand = true
        });
        _configServicesWrap = new ContentWrapContainer
        {
            Name = "ServerOsConfigServicesWrap",
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        srvCfgCol.AddChild(_configServicesWrap);

        srvCfgCol.AddChild(new ContentLabel
        {
            Text = "Always-Run Boot Apps (/sys/boot.cfg):",
            FontColorOverride = Color.FromHex("#B8E0EE"),
            HorizontalExpand = true
        });
        _configBootAppsWrap = new ContentWrapContainer
        {
            Name = "ServerOsConfigBootAppsWrap",
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        srvCfgCol.AddChild(_configBootAppsWrap);

        srvCfgCard.AddChild(srvCfgCol);
        sysInner.AddChild(srvCfgCard);

        _networkPanel = new OsNetworkConfigPanel(
            "Server",
            onSetNetwork: (ssid, password) => SendProgramMessage(new OsSetNetworkMessage(ssid, password)),
            onDisconnect: () => SendProgramMessage(new OsDisconnectNetworkMessage()));
        sysInner.AddChild(_networkPanel);

        _slotActionsWrap = new ContentWrapContainer { HorizontalSeparation = 6, VerticalSeparation = 6 };
        sysInner.AddChild(_slotActionsWrap);

        _componentsHeaderLabel = new ContentLabel
        {
            Text = "INSTALLED COMPONENTS (0)",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        sysInner.AddChild(_componentsHeaderLabel);
        _componentsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        sysInner.AddChild(_componentsContainer);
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

        root.AddChild(ChildViewport);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ServerOsUiState state)
            return;

        ActiveChildNet = state.ActiveChildProgram;
        var hw = state.Hardware;
        var activeView = state.CurrentView;
        if (activeView == OsShellView.ActiveApp && state.ActiveChildProgram == null)
            activeView = OsShellView.Home;

        _nextAccPath = UpdateAccSelectorButton(_osAccBtn, hw);
        _hasOsAuth = UpdateOsAuthControl(_osAuthBtn, _osAuthCardBg, state.OsAuthLabel, hw, false);

        _homeTabBtn.Pressed = activeView == OsShellView.Home;
        _sysTabBtn.Pressed = activeView == OsShellView.System;
        _homeView.Visible = activeView == OsShellView.Home;
        _systemView.Visible = activeView == OsShellView.System;
        ChildViewport.Visible = activeView == OsShellView.ActiveApp;

        var bootAppPaths = new HashSet<string>(state.BootAlwaysRunApps, StringComparer.OrdinalIgnoreCase);
        var enabledServices = state.Services.Where(s => s.IsEnabled).ToList();
        _servicesContainer.RemoveAllChildren();
        if (enabledServices.Count == 0)
        {
            _servicesContainer.AddChild(new ContentLabel
            {
                Text = "  (No services declared)",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
        else
        {
            foreach (var svc in enabledServices)
            {
                var svcCard = new ContentPanelContainer
                {
                    HorizontalExpand = true,
                    PanelOverride = new StyleBoxFlat
                    {
                        BackgroundColor = Color.FromHex("#0D1824"),
                        BorderColor = svc.HasRequiredApps ? Color.FromHex("#1F4B66") : Color.FromHex("#884422"),
                        BorderThickness = new Thickness(1),
                        ContentMarginLeftOverride = 8,
                        ContentMarginRightOverride = 8,
                        ContentMarginTopOverride = 5,
                        ContentMarginBottomOverride = 5
                    }
                };
                var svcCol = new ContentBoxContainer
                {
                    Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                    HorizontalExpand = true,
                    SeparationOverride = 2
                };
                var appsText = svc.RequiredApps.Count > 0 ? string.Join(", ", svc.RequiredApps) : "None";
                var statusSuffix = svc.HasRequiredApps ? string.Empty : " [MISSING APP]";
                svcCol.AddChild(new ContentLabel
                {
                    Text = $"{svc.Name} [{svc.ServiceId}]{statusSuffix}",
                    FontColorOverride = svc.HasRequiredApps ? Color.FromHex("#00FF88") : Color.FromHex("#FF8866"),
                    HorizontalExpand = true
                });
                svcCol.AddChild(new ContentLabel
                {
                    Text = $"{svc.Description} | Required: {appsText}",
                    FontColorOverride = Color.FromHex("#B8E0EE"),
                    HorizontalExpand = true
                });
                svcCard.AddChild(svcCol);
                _servicesContainer.AddChild(svcCard);
            }
        }

        PopulateRunningAppTabs(
            _activeAppsBar,
            state.RunningPrograms,
            state.ActiveChildProgram,
            activeView == OsShellView.ActiveApp,
            new Vector2(14, 14));

        _appsGrid.RemoveAllChildren();
        foreach (var exec in state.InstalledExecutables)
        {
            if (exec.IsBootProgram)
                continue;

            var isBootApp = bootAppPaths.Contains(exec.FilePath);
            var card = new ContentPanelContainer
            {
                MinWidth = 172f,
                MaxWidth = 210f,
                RectClipContent = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = exec.IsRunning ? Color.FromHex("#112638") : Color.FromHex("#0D1723"),
                    BorderColor = exec.IsRunning ? Color.FromHex("#00C8EE") : Color.FromHex("#1F3950"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 8,
                    ContentMarginRightOverride = 8,
                    ContentMarginTopOverride = 6,
                    ContentMarginBottomOverride = 6
                }
            };
            var col = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 5
            };
            var head = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };
            if (Icons.ResolveProgramIcon(exec) is { } iconTex)
            {
                head.AddChild(new ContentTextureRect
                {
                    Texture = iconTex,
                    DisplaySize = new Vector2(22, 22),
                    VerticalAlignment = VAlignment.Center
                });
            }
            head.AddChild(new ContentLabel
            {
                Text = isBootApp ? $"{exec.Name} [BOOT]" : exec.Name,
                WordWrap = false,
                ClipText = true,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = isBootApp ? Color.FromHex("#00FF88") : Color.FromHex("#E6F4FA")
            });
            col.AddChild(head);

            if (exec.IsRunning && exec.RunningEntity is { } runEnt)
            {
                var actionRow = new ContentBoxContainer
                {
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    SeparationOverride = 4
                };
                var sw = new ContentButton { Text = "Open", HorizontalExpand = true, Pressed = true };
                sw.OnPressed += _ => SendProgramMessage(new OsSwitchProgramMessage(runEnt));
                actionRow.AddChild(sw);

                if (!isBootApp)
                {
                    var closeBtn = new ContentButton { Text = "x", MinWidth = 26 };
                    closeBtn.OnPressed += _ => SendProgramMessage(new OsCloseProgramMessage(runEnt));
                    actionRow.AddChild(closeBtn);
                }

                col.AddChild(actionRow);
            }
            else
            {
                var path = exec.FilePath;
                var run = new ContentButton { Text = "Launch", HorizontalExpand = true };
                run.OnPressed += _ => SendProgramMessage(new OsLaunchProgramMessage(path));
                col.AddChild(run);
            }

            card.AddChild(col);
            _appsGrid.AddChild(card);
        }

        var netStr = hw.HasNetworkCard
            ? $"{ComputerSizeFormat.FormatRateQb(hw.BandwidthBps)}{(!string.IsNullOrEmpty(hw.NetworkLabel) ? $" ({hw.NetworkLabel})" : string.Empty)}"
            : "NONE";
        _hwDetailsLabel.Text =
            $"Host: {hw.HostName}   |   GUID: {hw.DeviceGuid}   |   RemoteCtrl: {(hw.AllowRemoteControl ? "ON" : "OFF")}\n" +
            $"CPU: {hw.CpuMhz} MHz (Max {hw.MaxPrograms} apps)   |   RAM: {hw.RamUsedMb} / {hw.RamTotalMb} QB\n" +
            $"Storage: {ComputerSizeFormat.FormatStorageQb(hw.StorageUsedBytes)} / {ComputerSizeFormat.FormatStorageQb(hw.StorageTotalBytes)}   |   NIC: {netStr}\n" +
            $"Inserted Disk: {state.InsertedDiskName ?? "None"}";

        if (_lastSyncedServerName != state.ServerName)
        {
            _lastSyncedServerName = state.ServerName;
            _serverNameInput.Text = state.ServerName;
        }

        _remoteControlBtn.Text = hw.AllowRemoteControl ? "Remote Control: ENABLED" : "Remote Control: DISABLED";
        _remoteControlBtn.Pressed = hw.AllowRemoteControl;

        _configServicesWrap.RemoveAllChildren();
        foreach (var svc in state.Services)
        {
            var svcId = svc.ServiceId;
            var missingTag = !svc.HasRequiredApps ? " [NO APP]" : string.Empty;
            var svcBtn = new ContentButton
            {
                Name = $"ServerOsToggleService_{svcId}",
                Text = $"{svc.Name}{(svc.IsEnabled ? " [ON]" : " [OFF]")}{missingTag}",
                Pressed = svc.IsEnabled,
                MinHeight = 24,
                ToolTip = $"{svc.Description} (Required: {(svc.RequiredApps.Count > 0 ? string.Join(", ", svc.RequiredApps) : "None")})"
            };
            svcBtn.OnPressed += _ => SendProgramMessage(new ServerOsToggleServiceMessage(svcId));
            _configServicesWrap.AddChild(svcBtn);
        }

        _configBootAppsWrap.RemoveAllChildren();
        foreach (var exec in state.InstalledExecutables)
        {
            if (exec.IsBootProgram)
                continue;

            var execPath = exec.FilePath;
            var isBoot = bootAppPaths.Contains(execPath);
            var bootBtn = new ContentButton
            {
                Name = $"ServerOsToggleBootApp_{exec.Name}",
                Text = $"{exec.Name}{(isBoot ? " [AUTO]" : string.Empty)}",
                Pressed = isBoot,
                MinHeight = 24,
                ToolTip = $"Toggle {execPath} in /sys/boot.cfg always-run list"
            };
            bootBtn.OnPressed += _ => SendProgramMessage(new ServerOsToggleBootAppMessage(execPath));
            _configBootAppsWrap.AddChild(bootBtn);
        }

        _networkPanel.Update(hw);

        _slotActionsWrap.RemoveAllChildren();
        if (hw.HasDiskSlot || !string.IsNullOrWhiteSpace(state.InsertedDiskName))
        {
            var ejDisk = new ContentButton
            {
                Text = "Eject Disk",
                Icon = Icons.TryLoadTexture(IconEject),
                IconSize = new Vector2(14, 14),
                Disabled = string.IsNullOrWhiteSpace(state.InsertedDiskName)
            };
            ejDisk.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.EjectDisk));
            _slotActionsWrap.AddChild(ejDisk);
        }

        PopulateInstalledComponents(_componentsContainer, _componentsHeaderLabel, hw.InstalledComponents);
        PopulateMirroredPorts(
            _portsContainer,
            state.DevicePorts,
            buttonText: "Status",
            showEmptyPlaceholder: false,
            includePortName: false);

        SyncVisibleChildProgram();
    }
}
