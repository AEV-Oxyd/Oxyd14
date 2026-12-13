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
/// Refined Desktop / Workstation Operating System shell UI (<c>/bin/os.nte</c>).
/// Features a single unified top tab bar (Home, System, plus inline iconified running apps),
/// a merged Desktop &amp; icon-tile App Launcher, and keeps hardware diagnostics &amp; DeviceLink ports
/// neatly tucked inside the System tab.
/// </summary>
public sealed class OsUiControl : BaseOsUiControl
{
    private readonly ContentBoxContainer _unifiedTabBar;
    private readonly ContentButton _homeTabBtn;
    private readonly ContentButton _systemTabBtn;
    private readonly OsActiveAppsBar _activeAppsBar;
    private readonly ContentButton _topEjectDiskBtn;
    private readonly ContentButton _osAccBtn;
    private readonly ContentButton _osAuthLogoutBtn;
    private readonly TextureRect _osAuthCardBg;
    private bool _hasOsAuth;
    private string _nextAccPath = string.Empty;

    private readonly ContentScrollContainer _desktopScroll;
    private readonly ContentLabel _desktopTitleLabel;
    private readonly ContentLabel _desktopMetaLabel;
    private readonly ContentWrapContainer _desktopAppsGrid;

    private readonly ContentBoxContainer _systemView;
    private readonly ContentLabel _hwDetailsLabel;
    private readonly ContentWrapContainer _slotActionsWrap;
    private readonly OsNetworkConfigPanel _networkPanel;
    private readonly ContentLabel _componentsHeaderLabel;
    private readonly ContentBoxContainer _componentsContainer;
    private readonly ContentBoxContainer _portsContainer;

    public OsUiControl()
    {
        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6,
            RectClipContent = true
        };

        // ---------------------------------------------------------------------
        // SINGLE UNIFIED TOP BAR (Home + System + Inline Running App Tabs + Clock)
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

        _unifiedTabBar = new ContentBoxContainer
        {
            Name = "WorkstationUnifiedTabBar",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        _homeTabBtn = new ContentButton
        {
            Name = "TabHomeButton",
            Text = string.Empty,
            ToolTip = "Home",
            Icon = Icons.TryLoadTexture(IconHome),
            IconSize = new Vector2(15, 15),
            Pressed = true
        };
        _homeTabBtn.OnPressed += _ => SendProgramMessage(new OsSetViewMessage(OsShellView.Home));

        _systemTabBtn = new ContentButton
        {
            Name = "TabSystemButton",
            Text = string.Empty,
            ToolTip = "System",
            Icon = Icons.TryLoadTexture(IconSystem),
            IconSize = new Vector2(15, 15)
        };
        _systemTabBtn.OnPressed += _ => SendProgramMessage(new OsSetViewMessage(OsShellView.System));

        _activeAppsBar = new OsActiveAppsBar();

        _unifiedTabBar.AddChild(_homeTabBtn);
        _unifiedTabBar.AddChild(_systemTabBtn);
        _unifiedTabBar.AddChild(_activeAppsBar);

        var rightBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            VerticalAlignment = VAlignment.Center,
            SeparationOverride = 6
        };

        _topEjectDiskBtn = new ContentButton
        {
            Name = "TopEjectDiskButton",
            Icon = Icons.TryLoadTexture(IconEject),
            IconSize = new Vector2(15, 15),
            Text = string.Empty,
            ToolTip = "Eject Data Disk",
            Visible = false
        };
        _topEjectDiskBtn.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.EjectDisk));
        rightBar.AddChild(_topEjectDiskBtn);

        _osAccBtn = new ContentButton
        {
            Name = "OsAccSelectorButton",
            Text = "Key",
            ToolTip = "Select .acc access keyfile for OS session",
            Visible = false,
            VerticalAlignment = VAlignment.Center
        };
        _osAccBtn.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.SelectAcc, _nextAccPath));
        rightBar.AddChild(_osAccBtn);

        _osAuthLogoutBtn = new ContentButton
        {
            Name = "OsAuthLogoutButton",
            Text = "Auth",
            ToolTip = "Swipe ID card to authenticate OS session",
            Visible = true,
            VerticalAlignment = VAlignment.Center
        };
        _osAuthLogoutBtn.OnPressed += _ =>
        {
            if (_hasOsAuth)
                SendProgramMessage(new OsLogoutAuthMessage());
            else
                SendProgramMessage(new OsSwipeAuthMessage());
        };
        _osAuthCardBg = AttachInsertedIdCardBackground(_osAuthLogoutBtn, EntMan);
        rightBar.AddChild(_osAuthLogoutBtn);

        rightBar.AddChild(CreateClockBadge("WorkstationClockLabel", out _));

        var shutDownBtn = new ContentButton
        {
            Name = "OsShutDownButton",
            Text = "Shut Down",
            SetWidth = 100,
            VerticalAlignment = VAlignment.Center
        };
        shutDownBtn.OnPressed += _ => SendProgramMessage(new OsShutDownMessage());
        rightBar.AddChild(shutDownBtn);

        topBarRow.AddChild(_unifiedTabBar);
        topBarRow.AddChild(rightBar);
        topBarPanel.AddChild(topBarRow);
        root.AddChild(topBarPanel);

        // ---------------------------------------------------------------------
        // VIEW 0: MERGED DESKTOP & ICON APP LAUNCHER
        // ---------------------------------------------------------------------
        _desktopScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        var desktopCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        var bannerPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1B28"),
                BorderColor = Color.FromHex("#1D4E6C"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 10,
                ContentMarginRightOverride = 10,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };
        var bannerCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        _desktopTitleLabel = new ContentLabel
        {
            Name = "WorkstationBannerTitle",
            Text = "NTOS WORKSTATION",
            FontColorOverride = Color.FromHex("#00E5FF"),
            HorizontalExpand = true
        };
        _desktopMetaLabel = new ContentLabel
        {
            Name = "WorkstationBannerMeta",
            Text = "Initializing terminal...",
            FontColorOverride = Color.FromHex("#9CC7D8"),
            HorizontalExpand = true
        };
        bannerCol.AddChild(_desktopTitleLabel);
        bannerCol.AddChild(_desktopMetaLabel);
        bannerPanel.AddChild(bannerCol);
        desktopCol.AddChild(bannerPanel);

        desktopCol.AddChild(new ContentLabel
        {
            Text = "APPLICATIONS",
            FontColorOverride = Color.FromHex("#79C4DE"),
            HorizontalExpand = true
        });

        _desktopAppsGrid = new ContentWrapContainer
        {
            Name = "DesktopAppsGrid",
            HorizontalExpand = true,
            HorizontalSeparation = 8,
            VerticalSeparation = 8
        };
        desktopCol.AddChild(_desktopAppsGrid);

        _desktopScroll.AddChild(desktopCol);
        root.AddChild(_desktopScroll);

        // ---------------------------------------------------------------------
        // VIEW 2: SYSTEM HARDWARE DIAGNOSTICS, SLOTS & DEVICELINK PORTS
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
            SeparationOverride = 8
        };

        var hwCard = new ContentPanelContainer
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
        var hwCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        hwCol.AddChild(new ContentLabel
        {
            Text = "HARDWARE & STORAGE DIAGNOSTICS",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
        });
        _hwDetailsLabel = new ContentLabel
        {
            Name = "WorkstationHardwareDetailsLabel",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#E0F7FA")
        };
        hwCol.AddChild(_hwDetailsLabel);

        _slotActionsWrap = new ContentWrapContainer
        {
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        hwCol.AddChild(_slotActionsWrap);
        hwCard.AddChild(hwCol);
        sysInner.AddChild(hwCard);

        _networkPanel = new OsNetworkConfigPanel(
            "System",
            onSetNetwork: (ssid, password) => SendProgramMessage(new OsSetNetworkMessage(ssid, password)),
            onDisconnect: () => SendProgramMessage(new OsDisconnectNetworkMessage()))
        {
            Name = "SystemNetworkConfigCard"
        };
        sysInner.AddChild(_networkPanel);

        var compCard = new ContentPanelContainer
        {
            Name = "SystemComponentsCard",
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
        var compCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _componentsHeaderLabel = new ContentLabel
        {
            Name = "SystemInstalledComponentsHeader",
            Text = "INSTALLED COMPONENTS (0)",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
        };
        compCol.AddChild(_componentsHeaderLabel);
        _componentsContainer = new ContentBoxContainer
        {
            Name = "SystemInstalledComponentsContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        compCol.AddChild(_componentsContainer);
        compCard.AddChild(compCol);
        sysInner.AddChild(compCard);

        sysInner.AddChild(new ContentLabel
        {
            Text = "DEVICE LINK PORTS",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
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
        // VIEW 3: MOUNTED CHILD PROGRAM VIEWPORT
        // ---------------------------------------------------------------------
        root.AddChild(ChildViewport);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not OsUiState state)
            return;

        ActiveChildNet = state.ActiveChildProgram;

        var activeView = state.CurrentView;
        if (activeView == OsShellView.ActiveApp && state.ActiveChildProgram == null)
            activeView = OsShellView.Home;

        _desktopScroll.Visible = activeView == OsShellView.Home;
        _systemView.Visible = activeView == OsShellView.System;
        ChildViewport.Visible = activeView == OsShellView.ActiveApp;

        _topEjectDiskBtn.Visible = !string.IsNullOrWhiteSpace(state.InsertedDiskName);
        _nextAccPath = UpdateAccSelectorButton(_osAccBtn, state.Hardware);
        _hasOsAuth = UpdateOsAuthControl(_osAuthLogoutBtn, _osAuthCardBg, state.OsAuthLabel, state.Hardware);

        var hw = state.Hardware;
        var ownerPart = !string.IsNullOrWhiteSpace(state.OwnerName)
            ? $"  •  User: {state.OwnerName}{(!string.IsNullOrWhiteSpace(state.OwnerJob) ? $" ({state.OwnerJob})" : string.Empty)}"
            : string.Empty;
        _desktopTitleLabel.Text = $"{state.HostTitle}{state.HostSubtitle}{ownerPart}";

        var netText = hw.HasNetworkCard
            ? (!string.IsNullOrEmpty(hw.NetworkLabel) ? $"Online ({hw.NetworkLabel})" : "Online")
            : "Offline (No NIC)";
        var diskPart = !string.IsNullOrWhiteSpace(state.InsertedDiskName)
            ? $"  •  Disk: {state.InsertedDiskName}"
            : string.Empty;
        _desktopMetaLabel.Text = $"GUID: {hw.DeviceGuid}  •  Network: {netText}{diskPart}";

        _homeTabBtn.Pressed = activeView == OsShellView.Home;
        _systemTabBtn.Pressed = activeView == OsShellView.System;
        PopulateRunningAppTabs(
            _activeAppsBar,
            state.RunningPrograms,
            state.ActiveChildProgram,
            activeView == OsShellView.ActiveApp,
            new Vector2(15, 15));

        RebuildDesktopAppGrid(state);
        RebuildSystemView(state);
        SyncVisibleChildProgram();
    }

    private void RebuildDesktopAppGrid(OsUiState state)
    {
        _desktopAppsGrid.RemoveAllChildren();
        var anyApp = false;

        foreach (var exec in state.InstalledExecutables)
        {
            if (exec.IsBootProgram)
                continue;

            anyApp = true;
            var iconTex = Icons.ResolveProgramIcon(exec);

            var tilePanel = new ContentPanelContainer
            {
                Name = $"AppTile_{exec.PrototypeId}",
                MinWidth = 178f,
                MaxWidth = 210f,
                RectClipContent = true,
                ToolTip = $"{exec.Name} ({exec.FilePath}) — {ComputerSizeFormat.FormatRamQb(exec.RamUsageMb)} RAM",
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

            var tileCol = new ContentBoxContainer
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
                    Name = "AppTileIcon",
                    Texture = iconTex,
                    DisplaySize = new Vector2(26, 26),
                    HorizontalAlignment = HAlignment.Center,
                    VerticalAlignment = VAlignment.Center
                });
            }
            topRow.AddChild(iconFrame);

            var textCol = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                SeparationOverride = 2
            };
            textCol.AddChild(new ContentLabel
            {
                Text = exec.Name,
                WordWrap = false,
                ClipText = true,
                HorizontalExpand = true,
                FontColorOverride = exec.IsRunning ? Color.FromHex("#99F3FF") : Color.FromHex("#E6F4FA")
            });
            textCol.AddChild(new ContentLabel
            {
                Text = exec.IsRunning
                    ? $"ACTIVE  •  {ComputerSizeFormat.FormatRamQb(exec.RamUsageMb)}"
                    : ComputerSizeFormat.FormatRamQb(exec.RamUsageMb),
                WordWrap = false,
                ClipText = true,
                HorizontalExpand = true,
                FontColorOverride = exec.IsRunning ? Color.FromHex("#66EEAA") : Color.FromHex("#7292A8")
            });
            topRow.AddChild(textCol);
            tileCol.AddChild(topRow);

            var actionRow = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            if (exec.IsRunning && exec.RunningEntity is { } runEnt)
            {
                var openBtn = new ContentButton
                {
                    Text = "Open",
                    HorizontalExpand = true,
                    Pressed = true
                };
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
            }
            else
            {
                var path = exec.FilePath;
                var launchBtn = new ContentButton
                {
                    Text = "Launch",
                    HorizontalExpand = true
                };
                launchBtn.OnPressed += _ => SendProgramMessage(new OsLaunchProgramMessage(path));
                actionRow.AddChild(launchBtn);
            }

            tileCol.AddChild(actionRow);
            tilePanel.AddChild(tileCol);
            _desktopAppsGrid.AddChild(tilePanel);
        }

        if (!anyApp)
        {
            _desktopAppsGrid.AddChild(new ContentLabel
            {
                Text = "No applications installed on hard drive.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
    }

    private void RebuildSystemView(OsUiState state)
    {
        var hw = state.Hardware;
        var netStr = hw.HasNetworkCard
            ? $"{ComputerSizeFormat.FormatRateQb(hw.BandwidthBps)}{(!string.IsNullOrEmpty(hw.NetworkLabel) ? $" ({hw.NetworkLabel})" : string.Empty)}"
            : "NONE";
        _hwDetailsLabel.Text =
            $"Host: {hw.HostName}   |   GUID: {hw.DeviceGuid}\n" +
            $"CPU: {hw.CpuMhz} MHz (Max {hw.MaxPrograms} apps)   |   RAM: {hw.RamUsedMb} / {hw.RamTotalMb} QB\n" +
            $"Storage: {ComputerSizeFormat.FormatStorageQb(hw.StorageUsedBytes)} / {ComputerSizeFormat.FormatStorageQb(hw.StorageTotalBytes)}   |   NIC: {netStr}\n" +
            $"DataPort: {(hw.HasDataPort ? "PRESENT" : "NONE")}   |   Remote Control: {(hw.AllowRemoteControl ? "ENABLED" : "DISABLED")}   |   DeviceLink: {(hw.AllowDeviceLink ? "ENABLED" : "DISABLED")}\n" +
            $"Inserted Disk: {state.InsertedDiskName ?? "None"}";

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
        if (hw.HasIdSlot)
        {
            var ejId = new ContentButton
            {
                Text = "Eject ID",
                Icon = Icons.TryLoadTexture(IconEject),
                IconSize = new Vector2(14, 14)
            };
            ejId.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.EjectId));
            _slotActionsWrap.AddChild(ejId);
        }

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

        PopulateInstalledComponents(_componentsContainer, _componentsHeaderLabel, hw.InstalledComponents);
        PopulateMirroredPorts(_portsContainer, state.DevicePorts);
    }
}
