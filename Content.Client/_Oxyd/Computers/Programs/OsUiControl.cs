using System.Collections.Generic;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.GameTicking;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Clock;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Refined Desktop / Workstation Operating System shell UI (<c>/bin/os.nte</c>).
/// Features a single unified top tab bar (Home, System, plus inline iconified running apps),
/// a merged Desktop &amp; icon-tile App Launcher, and keeps hardware diagnostics &amp; DeviceLink ports
/// neatly tucked inside the System tab.
/// </summary>
public sealed class OsUiControl : ProgramUiControl, IOsProgramUiHost
{
    private const string IconHome = "/Textures/Interface/home.png";
    private const string IconSystem = "/Textures/Interface/VerbIcons/settings.svg.192dpi.png";
    private const string IconClock = "/Textures/Interface/VerbIcons/clock.svg.192dpi.png";
    private const string IconEject = "/Textures/Interface/VerbIcons/eject.svg.192dpi.png";

    private readonly IEntityManager _entMan;
    private readonly IGameTiming _timing;
    private readonly ProgramIconResolver _icons;

    private readonly ContentBoxContainer _unifiedTabBar;
    private readonly ContentButton _homeTabBtn;
    private readonly ContentButton _systemTabBtn;
    private readonly OsActiveAppsBar _activeAppsBar;
    private readonly ContentLabel _clockBadgeLabel;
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
    private readonly ContentLabel _networkStatusLabel;
    private readonly ContentWrapContainer _availableNetworksWrap;
    private readonly ContentLineEdit _networkSsidInput;
    private readonly ContentLineEdit _networkPasswordInput;
    private readonly ContentLabel _componentsHeaderLabel;
    private readonly ContentBoxContainer _componentsContainer;
    private readonly ContentBoxContainer _portsContainer;
    private string _lastSyncedSsid = string.Empty;

    private readonly ContentBoxContainer _childViewport;

    private readonly Dictionary<EntityUid, ProgramUiControl> _mountedChildren = new();
    private OsUiState? _lastState;
    private NetEntity? _activeChildNet;
    private int _lastRoundSeconds = -1;

    public OsUiControl()
    {
        _entMan = IoCManager.Resolve<IEntityManager>();
        _timing = IoCManager.Resolve<IGameTiming>();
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
            Icon = _icons.TryLoadTexture(IconHome),
            IconSize = new Vector2(15, 15),
            Pressed = true
        };
        _homeTabBtn.OnPressed += _ => SendProgramMessage(new OsSetViewMessage(OsShellView.Home));

        _systemTabBtn = new ContentButton
        {
            Name = "TabSystemButton",
            Text = string.Empty,
            ToolTip = "System",
            Icon = _icons.TryLoadTexture(IconSystem),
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
            Icon = _icons.TryLoadTexture(IconEject),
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
        _osAuthCardBg = AttachInsertedIdCardBackground(_osAuthLogoutBtn, _entMan);
        rightBar.AddChild(_osAuthLogoutBtn);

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
            Name = "WorkstationClockLabel",
            Text = "00:00:00",
            WordWrap = false,
            FontColorOverride = Color.FromHex("#88DCE8"),
            VerticalAlignment = VAlignment.Center
        };
        clockBox.AddChild(_clockBadgeLabel);
        rightBar.AddChild(clockBox);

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
        // VIEW 0 (and legacy View 1): MERGED DESKTOP & ICON APP LAUNCHER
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

        var netCard = new ContentPanelContainer
        {
            Name = "SystemNetworkConfigCard",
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
        _networkStatusLabel = new ContentLabel
        {
            Name = "SystemNetworkStatusLabel",
            Text = "Network: Auto (Open)",
            FontColorOverride = Color.FromHex("#E0F7FA"),
            HorizontalExpand = true
        };
        netCol.AddChild(_networkStatusLabel);

        _availableNetworksWrap = new ContentWrapContainer
        {
            Name = "SystemAvailableNetworksWrap",
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        netCol.AddChild(_availableNetworksWrap);

        var netInputRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _networkSsidInput = new ContentLineEdit
        {
            Name = "SystemNetworkSsidInput",
            HorizontalExpand = true,
            PlaceHolder = "Network SSID (blank = Auto)..."
        };
        _networkPasswordInput = new ContentLineEdit
        {
            Name = "SystemNetworkPasswordInput",
            HorizontalExpand = true,
            PlaceHolder = "Network Password (optional)..."
        };
        var connectNetBtn = new ContentButton
        {
            Name = "SystemNetworkConnectButton",
            Text = "Connect",
            MinWidth = 76
        };
        connectNetBtn.OnPressed += _ => SendProgramMessage(new OsSetNetworkMessage(_networkSsidInput.Text, _networkPasswordInput.Text));
        var autoNetBtn = new ContentButton
        {
            Name = "SystemNetworkAutoButton",
            Text = "Auto",
            MinWidth = 56
        };
        autoNetBtn.OnPressed += _ =>
        {
            _networkSsidInput.Text = string.Empty;
            _networkPasswordInput.Text = string.Empty;
            SendProgramMessage(new OsSetNetworkMessage(string.Empty, string.Empty));
        };
        var disconnectNetBtn = new ContentButton
        {
            Name = "SystemNetworkDisconnectButton",
            Text = "Disconnect",
            MinWidth = 84
        };
        disconnectNetBtn.OnPressed += _ => SendProgramMessage(new OsDisconnectNetworkMessage());
        netInputRow.AddChild(_networkSsidInput);
        netInputRow.AddChild(_networkPasswordInput);
        netInputRow.AddChild(connectNetBtn);
        netInputRow.AddChild(autoNetBtn);
        netInputRow.AddChild(disconnectNetBtn);
        netCol.AddChild(netInputRow);

        netCard.AddChild(netCol);
        sysInner.AddChild(netCard);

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
        _childViewport = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            Visible = false
        };
        root.AddChild(_childViewport);

        AddChild(root);
        UpdateClock(force: true);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        UpdateClock(force: false);
    }

    private void UpdateClock(bool force)
    {
        var stationTime = TimeSpan.Zero;
        if (_entMan.TrySystem<SharedClockSystem>(out var clock))
        {
            stationTime = clock.GetStationTime();
        }
        else if (_entMan.TrySystem<ClientGameTicker>(out var ticker))
        {
            stationTime = _timing.CurTime - ticker.RoundStartTimeSpan;
        }

        if (stationTime < TimeSpan.Zero)
            stationTime = TimeSpan.Zero;

        var totalSeconds = (int) stationTime.TotalSeconds;
        if (!force && totalSeconds == _lastRoundSeconds)
            return;

        _lastRoundSeconds = totalSeconds;
        _clockBadgeLabel.Text = $"{stationTime.Hours:D2}:{stationTime.Minutes:D2}:{stationTime.Seconds:D2}";
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not OsUiState state)
            return;

        _lastState = state;
        _activeChildNet = state.ActiveChildProgram;

        var activeView = state.CurrentView;
        if (activeView == OsShellView.ActiveApp && state.ActiveChildProgram == null)
            activeView = OsShellView.Home;

        _desktopScroll.Visible = activeView == OsShellView.Home;
        _systemView.Visible = activeView == OsShellView.System;
        _childViewport.Visible = activeView == OsShellView.ActiveApp;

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

        RebuildUnifiedTabBar(state, activeView);
        RebuildDesktopAppGrid(state);
        RebuildSystemView(state);
        SyncVisibleChildProgram();
    }

    internal static TextureRect AttachInsertedIdCardBackground(ContentButton authBtn, IEntityManager entMan)
    {
        Texture? tex = null;
        if (entMan.TrySystem<SpriteSystem>(out var spriteSys))
            tex = spriteSys.Frame0(new SpriteSpecifier.Rsi(new ResPath("Objects/Misc/id_cards.rsi"), "default"));

        var bg = new TextureRect
        {
            Texture = tex,
            Stretch = TextureRect.StretchMode.KeepAspectCentered,
            HorizontalExpand = true,
            VerticalExpand = true,
            ModulateSelfOverride = Color.White.WithAlpha(0.28f),
            MouseFilter = MouseFilterMode.Ignore,
            Visible = false
        };
        authBtn.AddChild(bg);
        bg.SetPositionFirst();
        return bg;
    }

    internal static bool UpdateOsAuthControl(
        ContentButton btn,
        TextureRect insertedCardBg,
        string? osAuthLabel,
        OsHardwareSummaryDto hw,
        bool isHostLocked = false,
        bool? hasInsertedIdOverride = null)
    {
        var hasInserted = hasInsertedIdOverride ?? hw.HasInsertedIdCard;
        var hasAuth = !string.IsNullOrWhiteSpace(osAuthLabel);
        if (hasAuth)
        {
            btn.Visible = true;
            btn.Text = FormatAuthButtonName(osAuthLabel!);
            btn.Disabled = isHostLocked;
            insertedCardBg.Visible = hasInserted;
            btn.ToolTip = hasInserted
                ? $"Inserted ID: {osAuthLabel} (click to logout)"
                : $"Logout: {osAuthLabel}";
            return true;
        }

        insertedCardBg.Visible = false;
        btn.Visible = true;
        btn.Text = "Auth";
        btn.Disabled = isHostLocked || !hw.HasIdSlot;
        btn.ToolTip = hw.HasIdSlot
            ? "Swipe ID card to authenticate OS session"
            : "No ID card reader installed";
        return false;
    }

    internal static string UpdateAccSelectorButton(ContentButton btn, OsHardwareSummaryDto hw)
    {
        if (hw.AvailableAccFiles.Count == 0)
        {
            btn.Visible = false;
            return string.Empty;
        }

        btn.Visible = true;
        var selected = hw.SelectedAccFile;
        var currentIdx = -1;
        if (!string.IsNullOrWhiteSpace(selected))
        {
            for (var i = 0; i < hw.AvailableAccFiles.Count; i++)
            {
                if (string.Equals(hw.AvailableAccFiles[i], selected, StringComparison.OrdinalIgnoreCase))
                {
                    currentIdx = i;
                    break;
                }
            }
        }

        string nextPath;
        if (hw.AvailableAccFiles.Count == 1 && currentIdx == 0)
            nextPath = string.Empty;
        else
            nextPath = hw.AvailableAccFiles[(currentIdx + 1) % hw.AvailableAccFiles.Count];

        if (!string.IsNullOrWhiteSpace(selected))
        {
            var shortName = selected.StartsWith("disk:", StringComparison.OrdinalIgnoreCase)
                ? $"disk:{GetVirtualFileName(selected[5..])}"
                : GetVirtualFileName(selected);
            btn.Text = $"Key: {shortName}";
            btn.Pressed = true;
            btn.ToolTip = $"Active OS .acc key: {selected}\nAvailable: {string.Join(", ", hw.AvailableAccFiles)}\nClick to cycle/clear";
        }
        else
        {
            btn.Text = $"Keys ({hw.AvailableAccFiles.Count})";
            btn.Pressed = false;
            btn.ToolTip = $"Select OS .acc access key ({string.Join(", ", hw.AvailableAccFiles)})";
        }

        return nextPath;
    }

    private static string GetVirtualFileName(string vfsPath)
    {
        var slashIdx = vfsPath.LastIndexOf('/');
        var backslashIdx = vfsPath.LastIndexOf('\\');
        var sepIdx = Math.Max(slashIdx, backslashIdx);
        return sepIdx >= 0 ? vfsPath[(sepIdx + 1)..] : vfsPath;
    }

    private void RebuildUnifiedTabBar(OsUiState state, OsShellView activeView)
    {
        _homeTabBtn.Pressed = activeView == OsShellView.Home;
        _systemTabBtn.Pressed = activeView == OsShellView.System;

        _activeAppsBar.ClearTabs();

        foreach (var prog in state.RunningPrograms)
        {
            if (prog.IsBootProgram || prog.RunningEntity is not { } rEnt)
                continue;

            var isFocused = activeView == OsShellView.ActiveApp && prog.RunningEntity == state.ActiveChildProgram;
            var tabPill = CreateRunningAppTabPill(
                prog.Name,
                _icons.ResolveProgramIcon(prog),
                new Vector2(15, 15),
                isFocused,
                disabled: false,
                onSelect: () => SendProgramMessage(new OsSwitchProgramMessage(rEnt)));

            _activeAppsBar.AddTab(tabPill);
        }
    }

    internal static string FormatAuthButtonName(string osAuthLabel)
    {
        var idx = osAuthLabel.IndexOf(" (", StringComparison.Ordinal);
        return idx > 0 ? osAuthLabel[..idx] : osAuthLabel;
    }

    internal static ContentPanelContainer CreateRunningAppTabPill(
        string name,
        Texture? icon,
        Vector2 iconSize,
        bool isFocused,
        bool disabled,
        Action onSelect)
    {
        var pill = new ContentPanelContainer
        {
            Name = "OsRunningAppTabPill",
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = disabled
                    ? Color.FromHex("#1A1D24")
                    : isFocused
                        ? Color.FromHex("#00D4FF44")
                        : Color.FromHex("#151D28"),
                BorderColor = disabled
                    ? Color.FromHex("#2C3240")
                    : isFocused
                        ? Color.FromHex("#00D4FF")
                        : Color.FromHex("#2C3A4D"),
                BorderThickness = new Thickness(1)
            }
        };

        var tabBtn = new ContentButton
        {
            Text = icon != null ? string.Empty : name,
            ToolTip = disabled ? $"{name} (locked)" : name,
            Icon = icon,
            IconSize = iconSize,
            IconModulate = Color.White,
            Pressed = isFocused,
            Disabled = disabled,
            Borderless = true
        };
        tabBtn.Label.Margin = icon != null
            ? new Thickness(2, 4, 2, 4)
            : new Thickness(8, 4, 8, 4);
        tabBtn.OnPressed += _ => onSelect();

        pill.AddChild(tabBtn);
        return pill;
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
            var iconTex = _icons.ResolveProgramIcon(exec);

            var tilePanel = new ContentPanelContainer
            {
                Name = $"AppTile_{exec.PrototypeId}",
                MinWidth = 178f,
                MaxWidth = 210f,
                RectClipContent = true,
                ToolTip = $"{exec.Name} ({exec.FilePath}) — {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRamQb(exec.RamUsageMb)} RAM",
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
                    ? $"ACTIVE  •  {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRamQb(exec.RamUsageMb)}"
                    : Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRamQb(exec.RamUsageMb),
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
            ? $"{Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRateQb(hw.BandwidthBps)}{(!string.IsNullOrEmpty(hw.NetworkLabel) ? $" ({hw.NetworkLabel})" : string.Empty)}"
            : "NONE";
        _hwDetailsLabel.Text =
            $"Host: {hw.HostName}   |   GUID: {hw.DeviceGuid}\n" +
            $"CPU: {hw.CpuMhz} MHz (Max {hw.MaxPrograms} apps)   |   RAM: {hw.RamUsedMb} / {hw.RamTotalMb} QB\n" +
            $"Storage: {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(hw.StorageUsedBytes)} / {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(hw.StorageTotalBytes)}   |   NIC: {netStr}\n" +
            $"DataPort: {(hw.HasDataPort ? "PRESENT" : "NONE")}   |   Remote Control: {(hw.AllowRemoteControl ? "ENABLED" : "DISABLED")}   |   DeviceLink: {(hw.AllowDeviceLink ? "ENABLED" : "DISABLED")}\n" +
            $"Inserted Disk: {state.InsertedDiskName ?? "None"}";

        var ssidText = string.IsNullOrEmpty(hw.ConfiguredSsid) ? "Auto (Open)" : hw.ConfiguredSsid;
        var linkText = hw.IsNetworkDisconnected ? "DISCONNECTED" : (hw.NetworkLabel ?? "OFFLINE");
        _networkStatusLabel.Text = $"Configured SSID: {ssidText}{(hw.HasNetworkPassword ? " [Password Set]" : "")}   |   Link: {linkText}";
        if (_lastSyncedSsid != hw.ConfiguredSsid)
        {
            _lastSyncedSsid = hw.ConfiguredSsid;
            _networkSsidInput.Text = hw.ConfiguredSsid;
        }

        _availableNetworksWrap.RemoveAllChildren();
        if (hw.AvailableNetworks.Count == 0)
        {
            _availableNetworksWrap.AddChild(new ContentLabel
            {
                Text = "No networks detected in range.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
        else
        {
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
                    _networkSsidInput.Text = capturedNetId;
                    if (!net.RequiresPassword)
                    {
                        _networkPasswordInput.Text = string.Empty;
                        SendProgramMessage(new OsSetNetworkMessage(capturedNetId, string.Empty));
                    }
                };
                _availableNetworksWrap.AddChild(netBtn);
            }
        }

        _slotActionsWrap.RemoveAllChildren();
        if (hw.HasDiskSlot || !string.IsNullOrWhiteSpace(state.InsertedDiskName))
        {
            var ejDisk = new ContentButton
            {
                Text = "Eject Disk",
                Icon = _icons.TryLoadTexture(IconEject),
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
                Icon = _icons.TryLoadTexture(IconEject),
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

        _portsContainer.RemoveAllChildren();
        if (state.DevicePorts.Count == 0)
        {
            _portsContainer.AddChild(new ContentLabel
            {
                Text = "No device link ports available.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var port in state.DevicePorts)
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
            trigBtn.OnPressed += _ => SendProgramMessage(new OsInvokeDevicePortMessage(portId, isHost, "status"));
            row.AddChild(trigBtn);

            _portsContainer.AddChild(row);
        }
    }

    internal static void PopulateInstalledComponents(
        ContentBoxContainer container,
        ContentLabel headerLabel,
        List<OsHardwareComponentDto> components)
    {
        headerLabel.Text = $"INSTALLED COMPONENTS ({components.Count})";
        container.RemoveAllChildren();

        if (components.Count == 0)
        {
            container.AddChild(new ContentLabel
            {
                Text = "No hardware components detected.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var comp in components)
        {
            var badgeHex = comp.Category switch
            {
                "CPU" => "#00D4FF",
                "RAM" => "#66EEAA",
                "HDD" => "#FFB74D",
                "NIC" => "#7C9EFF",
                "ID" => "#E080FF",
                "DISK" => "#FFD54F",
                "BAT" => "#AED581",
                "PORT" => "#80CBC4",
                _ => "#90A4AE"
            };
            var badgeColor = Color.FromHex(badgeHex);
            var statusColor = comp.IsHealthy ? Color.FromHex("#66EEAA") : Color.FromHex("#FF6666");

            var rowPanel = new ContentPanelContainer
            {
                Name = $"InstalledComponentRow_{comp.Category}",
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#0A131E"),
                    BorderColor = Color.FromHex("#1A354B"),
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

            var catPill = new ContentPanelContainer
            {
                MinWidth = 48,
                VerticalAlignment = VAlignment.Center,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = new Color(badgeColor.R, badgeColor.G, badgeColor.B, 0.16f),
                    BorderColor = badgeColor,
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 5,
                    ContentMarginRightOverride = 5,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            catPill.AddChild(new ContentLabel
            {
                Name = "InstalledComponentCategoryLabel",
                Text = comp.Category,
                WordWrap = false,
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = badgeColor
            });
            row.AddChild(catPill);

            var infoCol = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 1
            };
            infoCol.AddChild(new ContentLabel
            {
                Name = "InstalledComponentNameLabel",
                Text = $"{comp.Name}  [{comp.SlotName}]",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#E6F7FF")
            });
            infoCol.AddChild(new ContentLabel
            {
                Name = "InstalledComponentDetailsLabel",
                Text = comp.Details,
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#8EB4C8")
            });
            row.AddChild(infoCol);

            var statusPill = new ContentPanelContainer
            {
                MinWidth = 68,
                VerticalAlignment = VAlignment.Center,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = new Color(statusColor.R, statusColor.G, statusColor.B, 0.14f),
                    BorderColor = statusColor,
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            statusPill.AddChild(new ContentLabel
            {
                Name = "InstalledComponentStatusLabel",
                Text = comp.Status,
                WordWrap = false,
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = statusColor
            });
            row.AddChild(statusPill);

            rowPanel.AddChild(row);
            container.AddChild(rowPanel);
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

/// <summary>
/// Boot OS shell for embedded wall/machine controllers and dedicated NTOS consoles
/// (APC, AirAlarm, Autolathe, Station Records, Criminal Records, Surveillance Camera Monitor).
/// Uses a single compact top tab bar so maximum viewport space is dedicated to the active app.
/// </summary>
public sealed class EmbeddedOsUiControl : ProgramUiControl, IOsProgramUiHost
{
    private const string ApcAppPath = "/bin/apc_control.nte";
    private const string AtmosAppPath = "/bin/atmos_control.nte";
    private const string LatheAppPath = "/bin/lathe_control.nte";
    private const string TerminalAppPath = "/bin/terminal.nte";
    private const string IconHome = "/Textures/Interface/home.png";
    private const string IconSystem = "/Textures/Interface/VerbIcons/settings.svg.192dpi.png";
    private const string IconClock = "/Textures/Interface/VerbIcons/clock.svg.192dpi.png";

    private readonly IEntityManager _entMan;
    private readonly ProgramIconResolver _icons;
    private readonly ContentBoxContainer _topTabBar;
    private readonly ContentLabel _clockBadgeLabel;
    private readonly ContentButton _osAccBtn;
    private readonly ContentButton _osAuthBtn;
    private readonly TextureRect _osAuthCardBg;
    private bool _hasOsAuth;
    private string _nextAccPath = string.Empty;
    private int _lastStationSeconds = -1;
    private readonly ContentButton _listViewBtn;
    private readonly ContentButton _linkViewBtn;
    private readonly OsActiveAppsBar _activeAppsBar;
    private readonly ContentBoxContainer _childViewport;
    private readonly ContentBoxContainer _appsView;
    private readonly ContentBoxContainer _portsView;
    private readonly ContentWrapContainer _appsGrid;
    private readonly ContentLabel _sysDetailsLabel;
    private readonly ContentPanelContainer _networkCard;
    private readonly ContentLabel _networkStatusLabel;
    private readonly ContentWrapContainer _availableNetworksWrap;
    private readonly ContentLineEdit _networkSsidInput;
    private readonly ContentLineEdit _networkPasswordInput;
    private string? _lastSyncedSsid;
    private readonly ContentLabel _embeddedComponentsHeaderLabel;
    private readonly ContentBoxContainer _embeddedComponentsContainer;
    private readonly ContentBoxContainer _portsContainer;
    private readonly Dictionary<EntityUid, ProgramUiControl> _mountedChildren = new();
    private NetEntity? _activeChildNet;
    private string _defaultAppPath = ApcAppPath;

    public EmbeddedOsUiControl()
    {
        _entMan = IoCManager.Resolve<IEntityManager>();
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
            Margin = new Thickness(5),
            SeparationOverride = 5,
            RectClipContent = true
        };

        // Single unified tab bar (eliminates stacked header + tab + running-apps + status bar clutter)
        var barPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            RectClipContent = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1722"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 5,
                ContentMarginRightOverride = 5,
                ContentMarginTopOverride = 3,
                ContentMarginBottomOverride = 3
            }
        };

        _topTabBar = new ContentBoxContainer
        {
            Name = "EmbeddedTabBar",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        _listViewBtn = new ContentButton
        {
            Name = "TabHomeButton",
            Text = string.Empty,
            ToolTip = "Apps",
            Icon = _icons.TryLoadTexture(IconHome),
            IconSize = new Vector2(14, 14)
        };
        _listViewBtn.OnPressed += _ => SendProgramMessage(new EmbeddedOsSetViewMessage(OsShellView.Home));

        _linkViewBtn = new ContentButton
        {
            Name = "TabSystemButton",
            Text = string.Empty,
            ToolTip = "System",
            Icon = _icons.TryLoadTexture(IconSystem),
            IconSize = new Vector2(14, 14)
        };
        _linkViewBtn.OnPressed += _ => SendProgramMessage(new EmbeddedOsSetViewMessage(OsShellView.System));

        _activeAppsBar = new OsActiveAppsBar();

        _topTabBar.AddChild(_listViewBtn);
        _topTabBar.AddChild(_linkViewBtn);
        _topTabBar.AddChild(_activeAppsBar);

        var barRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        var embClockBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            VerticalAlignment = VAlignment.Center,
            SeparationOverride = 4
        };
        var embClockTex = _icons.TryLoadTexture(IconClock);
        if (embClockTex != null)
        {
            embClockBox.AddChild(new ContentTextureRect
            {
                Texture = embClockTex,
                DisplaySize = new Vector2(13, 13),
                Modulate = Color.FromHex("#00D4FF"),
                VerticalAlignment = VAlignment.Center
            });
        }
        _clockBadgeLabel = new ContentLabel
        {
            Name = "EmbeddedClockLabel",
            Text = "00:00:00",
            WordWrap = false,
            FontColorOverride = Color.FromHex("#88DCE8"),
            VerticalAlignment = VAlignment.Center
        };
        embClockBox.AddChild(_clockBadgeLabel);

        _osAccBtn = new ContentButton
        {
            Name = "EmbeddedOsAccSelectorButton",
            Text = "Key",
            ToolTip = "Select .acc access keyfile for OS session",
            Visible = false,
            VerticalAlignment = VAlignment.Center
        };
        _osAccBtn.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.SelectAcc, _nextAccPath));

        _osAuthBtn = new ContentButton
        {
            Name = "EmbeddedOsAuthButton",
            Text = "Auth",
            ToolTip = "Swipe ID card to authenticate OS session",
            VerticalAlignment = VAlignment.Center
        };
        _osAuthBtn.OnPressed += _ =>
        {
            if (_hasOsAuth)
                SendProgramMessage(new EmbeddedOsLogoutAuthMessage());
            else
                SendProgramMessage(new EmbeddedOsSwipeAuthMessage());
        };
        _osAuthCardBg = OsUiControl.AttachInsertedIdCardBackground(_osAuthBtn, _entMan);

        var shutDownBtn = new ContentButton
        {
            Name = "EmbeddedOsShutDownButton",
            Text = "Shut Down",
            SetWidth = 100,
            VerticalAlignment = VAlignment.Top
        };
        shutDownBtn.OnPressed += _ => SendProgramMessage(new EmbeddedOsShutDownMessage());

        barRow.AddChild(_topTabBar);
        barRow.AddChild(_osAccBtn);
        barRow.AddChild(_osAuthBtn);
        barRow.AddChild(embClockBox);
        barRow.AddChild(shutDownBtn);
        barPanel.AddChild(barRow);
        root.AddChild(barPanel);

        _childViewport = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true
        };
        root.AddChild(_childViewport);

        _appsView = new ContentBoxContainer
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
        _appsView.AddChild(appScroll);
        root.AddChild(_appsView);

        _portsView = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false
        };
        var pScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        var pInner = new ContentBoxContainer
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
        pInner.AddChild(_sysDetailsLabel);

        _networkCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            Visible = false,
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
        _networkStatusLabel = new ContentLabel
        {
            Name = "EmbeddedNetworkStatusLabel",
            Text = "Network: Auto (Open)",
            FontColorOverride = Color.FromHex("#E0F7FA"),
            HorizontalExpand = true
        };
        netCol.AddChild(_networkStatusLabel);
        _availableNetworksWrap = new ContentWrapContainer
        {
            Name = "EmbeddedAvailableNetworksWrap",
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        netCol.AddChild(_availableNetworksWrap);
        var netInputRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _networkSsidInput = new ContentLineEdit
        {
            Name = "EmbeddedNetworkSsidInput",
            HorizontalExpand = true,
            PlaceHolder = "Network SSID (blank = Auto)..."
        };
        _networkPasswordInput = new ContentLineEdit
        {
            Name = "EmbeddedNetworkPasswordInput",
            HorizontalExpand = true,
            PlaceHolder = "Network Password (optional)..."
        };
        var connectNetBtn = new ContentButton
        {
            Name = "EmbeddedNetworkConnectButton",
            Text = "Connect",
            MinWidth = 76
        };
        connectNetBtn.OnPressed += _ => SendProgramMessage(new OsSetNetworkMessage(_networkSsidInput.Text, _networkPasswordInput.Text));
        var autoNetBtn = new ContentButton
        {
            Name = "EmbeddedNetworkAutoButton",
            Text = "Auto",
            MinWidth = 56
        };
        autoNetBtn.OnPressed += _ =>
        {
            _networkSsidInput.Text = string.Empty;
            _networkPasswordInput.Text = string.Empty;
            SendProgramMessage(new OsSetNetworkMessage(string.Empty, string.Empty));
        };
        var disconnectNetBtn = new ContentButton
        {
            Name = "EmbeddedNetworkDisconnectButton",
            Text = "Disconnect",
            MinWidth = 84
        };
        disconnectNetBtn.OnPressed += _ => SendProgramMessage(new OsDisconnectNetworkMessage());
        netInputRow.AddChild(_networkSsidInput);
        netInputRow.AddChild(_networkPasswordInput);
        netInputRow.AddChild(connectNetBtn);
        netInputRow.AddChild(autoNetBtn);
        netInputRow.AddChild(disconnectNetBtn);
        netCol.AddChild(netInputRow);
        _networkCard.AddChild(netCol);
        pInner.AddChild(_networkCard);

        _embeddedComponentsHeaderLabel = new ContentLabel
        {
            Name = "EmbeddedInstalledComponentsHeader",
            Text = "INSTALLED COMPONENTS (0)",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        pInner.AddChild(_embeddedComponentsHeaderLabel);
        _embeddedComponentsContainer = new ContentBoxContainer
        {
            Name = "SystemInstalledComponentsContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        pInner.AddChild(_embeddedComponentsContainer);
        _portsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        pInner.AddChild(_portsContainer);
        pScroll.AddChild(pInner);
        _portsView.AddChild(pScroll);
        root.AddChild(_portsView);

        AddChild(root);
        UpdateEmbeddedClock(force: true);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        UpdateEmbeddedClock(force: false);
    }

    private void UpdateEmbeddedClock(bool force)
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
        if (raw is not EmbeddedOsUiState state)
            return;

        _activeChildNet = state.ActiveChildProgram;
        var hw = state.Hardware;

        if (!string.IsNullOrWhiteSpace(state.DefaultAppPath))
            _defaultAppPath = state.DefaultAppPath;

        var activeView = state.CurrentView;
        if (activeView == OsShellView.ActiveApp && state.ActiveChildProgram == null)
            activeView = OsShellView.Home;

        _nextAccPath = OsUiControl.UpdateAccSelectorButton(_osAccBtn, hw);
        _hasOsAuth = OsUiControl.UpdateOsAuthControl(_osAuthBtn, _osAuthCardBg, state.OsAuthLabel, hw, state.IsHostLocked);

        ClearInlineRunningTabs();

        _listViewBtn.Pressed = activeView == OsShellView.Home;
        _linkViewBtn.Pressed = activeView == OsShellView.System;
        _listViewBtn.Disabled = state.IsHostLocked;
        _linkViewBtn.Disabled = state.IsHostLocked;

        _appsView.Visible = activeView == OsShellView.Home;
        _portsView.Visible = activeView == OsShellView.System;
        _childViewport.Visible = activeView == OsShellView.ActiveApp;

        // Add running app tabs inline on the SAME single bar with their icons
        foreach (var rp in state.RunningPrograms)
        {
            if (rp.IsBootProgram || rp.RunningEntity is not { } ent)
                continue;

            var isFocused = activeView == OsShellView.ActiveApp && state.ActiveChildProgram == ent;
            var tabPill = OsUiControl.CreateRunningAppTabPill(
                rp.Name,
                _icons.ResolveProgramIcon(rp),
                new Vector2(14, 14),
                isFocused,
                disabled: state.IsHostLocked,
                onSelect: () => SendProgramMessage(new EmbeddedOsSwitchProgramMessage(ent)));

            _activeAppsBar.AddTab(tabPill);
        }

        var nicText = hw.HasNetworkCard
            ? (!string.IsNullOrEmpty(hw.NetworkLabel) ? $"UP ({hw.NetworkLabel})" : "UP")
            : "NONE";
        _sysDetailsLabel.Text =
            $"Host: {state.HostName}   |   GUID: {state.DeviceGuid}\n" +
            $"CPU: {hw.CpuMhz} MHz   |   RAM: {hw.RamUsedMb}/{hw.RamTotalMb} QB   |   HDD: {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(hw.StorageUsedBytes)}   |   NIC: {nicText}   |   DataPort: {(hw.HasDataPort ? "OK" : "NO")}";

        _networkCard.Visible = hw.HasNetworkCard;
        if (hw.HasNetworkCard)
        {
            var ssidText = string.IsNullOrEmpty(hw.ConfiguredSsid) ? "Auto (Open)" : hw.ConfiguredSsid;
            var linkText = hw.IsNetworkDisconnected ? "DISCONNECTED" : (hw.NetworkLabel ?? "OFFLINE");
            _networkStatusLabel.Text = $"Configured SSID: {ssidText}{(hw.HasNetworkPassword ? " [Password Set]" : "")}   |   Link: {linkText}";
            if (_lastSyncedSsid != hw.ConfiguredSsid)
            {
                _lastSyncedSsid = hw.ConfiguredSsid;
                _networkSsidInput.Text = hw.ConfiguredSsid;
            }

            _availableNetworksWrap.RemoveAllChildren();
            if (hw.AvailableNetworks.Count == 0)
            {
                _availableNetworksWrap.AddChild(new ContentLabel
                {
                    Text = "No networks detected in range.",
                    FontColorOverride = Color.FromHex("#8899AA")
                });
            }
            else
            {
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
                        _networkSsidInput.Text = capturedNetId;
                        if (!net.RequiresPassword)
                        {
                            _networkPasswordInput.Text = string.Empty;
                            SendProgramMessage(new OsSetNetworkMessage(capturedNetId, string.Empty));
                        }
                    };
                    _availableNetworksWrap.AddChild(netBtn);
                }
            }
        }

        OsUiControl.PopulateInstalledComponents(_embeddedComponentsContainer, _embeddedComponentsHeaderLabel, hw.InstalledComponents);

        _appsGrid.RemoveAllChildren();
        foreach (var exec in state.InstalledExecutables)
        {
            if (exec.IsBootProgram)
                continue;

            var iconTex = _icons.ResolveProgramIcon(exec);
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
            if (iconTex != null)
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
                Text = exec.Name,
                WordWrap = false,
                ClipText = true,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#E6F4FA")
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

                var sw = new ContentButton { Text = "Open", HorizontalExpand = true, Pressed = true, Disabled = state.IsHostLocked };
                sw.OnPressed += _ => SendProgramMessage(new EmbeddedOsSwitchProgramMessage(runEnt));
                actionRow.AddChild(sw);

                var canClose = !string.Equals(exec.FilePath, _defaultAppPath, StringComparison.OrdinalIgnoreCase);
                if (canClose)
                {
                    var closeBtn = new ContentButton
                    {
                        Text = "x",
                        MinWidth = 26,
                        ToolTip = $"Close {exec.Name}",
                        Disabled = state.IsHostLocked
                    };
                    closeBtn.OnPressed += _ => SendProgramMessage(new EmbeddedOsCloseProgramMessage(runEnt));
                    actionRow.AddChild(closeBtn);
                }

                col.AddChild(actionRow);
            }
            else
            {
                var path = exec.FilePath;
                var run = new ContentButton { Text = "Launch", HorizontalExpand = true, Disabled = state.IsHostLocked };
                run.OnPressed += _ => SendProgramMessage(new EmbeddedOsLaunchProgramMessage(path));
                col.AddChild(run);
            }

            card.AddChild(col);
            _appsGrid.AddChild(card);
        }

        _portsContainer.RemoveAllChildren();
        foreach (var port in state.MirroredPorts)
        {
            var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 6 };
            row.AddChild(new ContentLabel
            {
                Text = $"[{(port.IsHostPort ? "HOST" : "COMP")} {(port.IsSource ? "OUT" : "IN ")}] {port.PortId} -> {(port.LinkedTargets.Count > 0 ? string.Join(", ", port.LinkedTargets) : "(none)")}",
                HorizontalExpand = true
            });
            var pulse = new ContentButton { Text = "Status", MinWidth = 60, Disabled = state.IsHostLocked };
            var portId = port.PortId;
            var isHost = port.IsHostPort;
            pulse.OnPressed += _ => SendProgramMessage(new EmbeddedOsInvokePortMessage(portId, isHost, "status"));
            row.AddChild(pulse);
            _portsContainer.AddChild(row);
        }

        SyncVisibleChildProgram();
    }

    private void ClearInlineRunningTabs()
    {
        _activeAppsBar.ClearTabs();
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
