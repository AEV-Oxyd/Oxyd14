using System.Collections.Generic;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.GameTicking;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Clock;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Dedicated handheld Operating System shell for PDAs (/bin/pda_os.ntos -> PdaOsProgramBui).
/// Features a single unified tab strip for both system menus (Home, Device) and running apps,
/// top-bar clickable pocket utility icons, a merged Home view (round time, owner/ID & VFS apps),
/// and keeps hardware diagnostics tucked inside the Device tab.
/// </summary>
public sealed class PdaOsUiControl : ProgramUiControl, IOsProgramUiHost
{
    private const string IconHome = "/Textures/Interface/home.png";
    private const string IconDevice = "/Textures/Interface/VerbIcons/settings.svg.192dpi.png";
    private const string IconClock = "/Textures/Interface/VerbIcons/clock.svg.192dpi.png";
    private const string IconFlashlight = "/Textures/Interface/VerbIcons/light.svg.192dpi.png";
    private const string IconRingtone = "/Textures/Interface/VerbIcons/signal.svg.192dpi.png";
    private const string IconMusic = "/Textures/Interface/Actions/pai-midi.png";
    private const string IconUplink = "/Textures/Interface/Actions/shop.png";
    private const string IconLock = "/Textures/Interface/VerbIcons/lock.svg.192dpi.png";
    private const string IconEject = "/Textures/Interface/VerbIcons/eject.svg.192dpi.png";

    private readonly IEntityManager _entMan;
    private readonly IGameTiming _timing;
    private readonly IResourceCache _resourceCache;
    private readonly ProgramIconResolver _icons;
    private readonly Dictionary<string, Texture?> _iconCache = new();

    private readonly ContentBoxContainer _unifiedTabBar;
    private readonly ContentButton _homeTabBtn;
    private readonly ContentButton _deviceTabBtn;
    private readonly OsActiveAppsBar _activeAppsBar;
    private readonly ContentBoxContainer _utilitiesBar;
    private readonly ContentButton _osAccBtn;
    private readonly ContentButton _osAuthBtn;
    private bool _hasOsAuth;
    private string _nextAccPath = string.Empty;

    private readonly ContentScrollContainer _homeScroll;
    private readonly ContentLabel _roundTimeLabel;
    private readonly ContentLabel _batteryLabel;
    private readonly ContentLabel _stationAlertLabel;
    private readonly ContentLabel _ownerLabel;
    private readonly ContentLabel _insertedIdLabel;
    private readonly ContentBoxContainer _appsListContainer;

    private readonly ContentBoxContainer _deviceView;
    private readonly ContentLabel _slotsSummaryLabel;
    private readonly ContentWrapContainer _slotActionsWrap;
    private readonly ContentLabel _hwDetailsLabel;
    private readonly ContentLabel _componentsHeaderLabel;
    private readonly ContentBoxContainer _componentsContainer;
    private readonly ContentBoxContainer _portsContainer;

    private readonly ContentBoxContainer _childViewport;

    private readonly Dictionary<EntityUid, ProgramUiControl> _mountedChildren = new();
    private NetEntity? _activeChildNet;
    private int _lastRoundSeconds = -1;

    public PdaOsUiControl()
    {
        _entMan = IoCManager.Resolve<IEntityManager>();
        _timing = IoCManager.Resolve<IGameTiming>();
        _resourceCache = IoCManager.Resolve<IResourceCache>();
        _icons = new ProgramIconResolver(
            _entMan,
            IoCManager.Resolve<IPrototypeManager>(),
            _resourceCache,
            IoCManager.Resolve<IComponentFactory>());

        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6)
        };

        // Top Unified Chrome: Single Tab Bar (Home, Device, Running Apps) + Pocket Utility Icons on right.
        // Hardware stats are intentionally omitted here and shown only inside the Device view / hardware apps.
        var topBarPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            MinHeight = 32f,
            Margin = new Thickness(0, 0, 0, 6),
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1722"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 4,
                ContentMarginRightOverride = 4,
                ContentMarginTopOverride = 0,
                ContentMarginBottomOverride = 0
            }
        };

        var topBarRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 4
        };

        _unifiedTabBar = new ContentBoxContainer
        {
            Name = "UnifiedTabBar",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Stretch,
            SeparationOverride = 4
        };

        _homeTabBtn = new ContentButton
        {
            Name = "TabHomeButton",
            Text = string.Empty,
            ToolTip = "Home",
            Icon = TryLoadIcon(IconHome),
            IconSize = new Vector2(14, 14),
            VerticalAlignment = VAlignment.Stretch,
            Margin = new Thickness(0),
            Pressed = true
        };
        _homeTabBtn.OnPressed += _ => SendProgramMessage(new PdaOsSetViewMessage(OsShellView.Home));

        _deviceTabBtn = new ContentButton
        {
            Name = "TabDeviceButton",
            Text = string.Empty,
            ToolTip = "Device",
            Icon = TryLoadIcon(IconDevice),
            IconSize = new Vector2(14, 14),
            VerticalAlignment = VAlignment.Stretch,
            Margin = new Thickness(0)
        };
        _deviceTabBtn.OnPressed += _ => SendProgramMessage(new PdaOsSetViewMessage(OsShellView.System));

        _activeAppsBar = new OsActiveAppsBar();

        _unifiedTabBar.AddChild(_homeTabBtn);
        _unifiedTabBar.AddChild(_deviceTabBtn);
        _unifiedTabBar.AddChild(_activeAppsBar);

        _utilitiesBar = new ContentBoxContainer
        {
            Name = "PocketUtilitiesBar",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            VerticalAlignment = VAlignment.Stretch,
            SeparationOverride = 3
        };

        _osAccBtn = new ContentButton
        {
            Name = "PdaOsAccSelectorButton",
            Text = "Key",
            ToolTip = "Select .acc access keyfile for OS session",
            Visible = false,
            VerticalAlignment = VAlignment.Stretch,
            Margin = new Thickness(0)
        };
        _osAccBtn.OnPressed += _ => SendProgramMessage(new PdaOsHardwareActionMessage(ComputerActions.SelectAcc, _nextAccPath));

        _osAuthBtn = new ContentButton
        {
            Name = "PdaOsAuthButton",
            Text = "Auth",
            ToolTip = "Swipe ID card to authenticate OS session",
            Visible = false,
            VerticalAlignment = VAlignment.Stretch,
            Margin = new Thickness(0)
        };
        _osAuthBtn.OnPressed += _ =>
        {
            if (_hasOsAuth)
                SendProgramMessage(new PdaOsLogoutAuthMessage());
            else
                SendProgramMessage(new PdaOsHardwareActionMessage(ComputerActions.SwipeAuth));
        };

        var shutDownBtn = new ContentButton
        {
            Name = "PdaShutDownButton",
            Text = "Shut Down",
            SetWidth = 92,
            VerticalAlignment = VAlignment.Stretch,
            Margin = new Thickness(0)
        };
        shutDownBtn.OnPressed += _ => SendProgramMessage(new PdaOsShutDownMessage());

        topBarRow.AddChild(_unifiedTabBar);
        topBarRow.AddChild(_utilitiesBar);
        topBarRow.AddChild(_osAccBtn);
        topBarRow.AddChild(_osAuthBtn);
        topBarRow.AddChild(shutDownBtn);
        topBarPanel.AddChild(topBarRow);
        root.AddChild(topBarPanel);

        // View 0: Merged Home (Round Time, Owner/Inserted ID & All VFS Applications)
        _homeScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        var homeContent = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true
        };

        var homeHeaderPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            Margin = new Thickness(0, 0, 0, 8),
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1A26"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        var homeHeaderCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };

        var timeRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        var clockIcon = new ContentTextureRect
        {
            Texture = TryLoadIcon(IconClock),
            DisplaySize = new Vector2(14, 14),
            Modulate = Color.FromHex("#00D4FF")
        };

        _roundTimeLabel = new ContentLabel
        {
            Name = "RoundTimeLabel",
            Text = "Station Time: 00:00:00",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };

        _batteryLabel = new ContentLabel
        {
            Name = "PdaBatteryLabel",
            Text = "Battery: --",
            WordWrap = false,
            FontColorOverride = Color.FromHex("#66EEAA")
        };

        timeRow.AddChild(clockIcon);
        timeRow.AddChild(_roundTimeLabel);
        timeRow.AddChild(_batteryLabel);
        homeHeaderCol.AddChild(timeRow);

        _stationAlertLabel = new ContentLabel
        {
            Text = "Station: Unassigned | Alert: Standard",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#FFE066")
        };
        homeHeaderCol.AddChild(_stationAlertLabel);

        _ownerLabel = new ContentLabel
        {
            Name = "OwnerLabel",
            Text = "Name: Unregistered",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#E0F7FA")
        };
        homeHeaderCol.AddChild(_ownerLabel);

        _insertedIdLabel = new ContentLabel
        {
            Name = "InsertedIdLabel",
            Text = "Inserted ID: None",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#B8E0E8")
        };
        homeHeaderCol.AddChild(_insertedIdLabel);

        homeHeaderPanel.AddChild(homeHeaderCol);
        homeContent.AddChild(homeHeaderPanel);

        homeContent.AddChild(new ContentLabel
        {
            Text = "APPLICATIONS:",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF"),
            Margin = new Thickness(0, 0, 0, 6)
        });

        _appsListContainer = new ContentBoxContainer
        {
            Name = "HomeAppsList",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        homeContent.AddChild(_appsListContainer);

        _homeScroll.AddChild(homeContent);
        root.AddChild(_homeScroll);

        // View 1: Device Diagnostics, PDA Slots & Mirrored DeviceLink Ports
        _deviceView = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false
        };
        var deviceScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        var deviceCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true
        };

        deviceCol.AddChild(new ContentLabel
        {
            Text = "PDA SLOTS & CARTRIDGES:",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF"),
            Margin = new Thickness(0, 0, 0, 2)
        });

        _slotsSummaryLabel = new ContentLabel
        {
            Text = "ID: Empty | Pen: Empty | Disk: Empty",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#D6F5F5"),
            Margin = new Thickness(0, 0, 0, 4)
        };
        deviceCol.AddChild(_slotsSummaryLabel);

        _slotActionsWrap = new ContentWrapContainer
        {
            HorizontalSeparation = 4,
            VerticalSeparation = 4,
            Margin = new Thickness(0, 0, 0, 8)
        };
        deviceCol.AddChild(_slotActionsWrap);

        deviceCol.AddChild(new ContentLabel
        {
            Text = "HARDWARE DIAGNOSTICS:",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF"),
            Margin = new Thickness(0, 2, 0, 2)
        });

        _hwDetailsLabel = new ContentLabel
        {
            Name = "DeviceHardwareDetailsLabel",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#E0F7FA"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        deviceCol.AddChild(_hwDetailsLabel);

        _componentsHeaderLabel = new ContentLabel
        {
            Name = "PdaInstalledComponentsHeader",
            Text = "INSTALLED COMPONENTS (0)",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF"),
            Margin = new Thickness(0, 2, 0, 2)
        };
        deviceCol.AddChild(_componentsHeaderLabel);

        _componentsContainer = new ContentBoxContainer
        {
            Name = "SystemInstalledComponentsContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Margin = new Thickness(0, 0, 0, 8)
        };
        deviceCol.AddChild(_componentsContainer);

        deviceCol.AddChild(new ContentLabel
        {
            Text = "DEVICE LINK PORTS:",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF"),
            Margin = new Thickness(0, 2, 0, 2)
        });

        _portsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true
        };
        deviceCol.AddChild(_portsContainer);

        deviceScroll.AddChild(deviceCol);
        _deviceView.AddChild(deviceScroll);
        root.AddChild(_deviceView);

        // View 2: Parented Child Program Viewport
        _childViewport = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false
        };
        root.AddChild(_childViewport);

        AddChild(root);
        UpdateRoundTimeLabel(force: true);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        UpdateRoundTimeLabel(force: false);
    }

    private void UpdateRoundTimeLabel(bool force)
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
        _roundTimeLabel.Text = $"Station Time: {stationTime.Hours:D2}:{stationTime.Minutes:D2}:{stationTime.Seconds:D2}";
    }

    private Texture? TryLoadIcon(string texturePath)
    {
        if (_iconCache.TryGetValue(texturePath, out var cached))
            return cached;

        Texture? tex = null;
        if (_resourceCache.TryGetResource<TextureResource>(new ResPath(texturePath), out var texRes))
            tex = texRes.Texture;

        _iconCache[texturePath] = tex;
        return tex;
    }

    private Texture? TryLoadSprite(SpriteSpecifier? spec)
    {
        if (spec == null || !_entMan.TrySystem<SpriteSystem>(out var spriteSys))
            return null;

        try
        {
            return spriteSys.Frame0(spec);
        }
        catch
        {
            return null;
        }
    }

    private ContentButton MakeIconButton(
        string name,
        string iconPath,
        string fallbackText,
        string tooltip,
        Action onPressed,
        bool pressed = false,
        Color? iconModulate = null,
        bool disabled = false)
    {
        var icon = TryLoadIcon(iconPath);
        var btn = new ContentButton
        {
            Name = name,
            Icon = icon,
            IconSize = new Vector2(16, 16),
            IconModulate = iconModulate,
            Text = icon == null ? fallbackText : string.Empty,
            ToolTip = tooltip,
            Pressed = pressed,
            Disabled = disabled,
            VerticalAlignment = VAlignment.Stretch,
            Margin = new Thickness(0)
        };
        btn.OnPressed += _ => onPressed();
        return btn;
    }

    private ContentButton MakeTopBarEjectButton(string name, string label, string tooltip, string action)
    {
        var btn = new ContentButton
        {
            Name = name,
            Icon = TryLoadIcon(IconEject),
            IconSize = new Vector2(13, 13),
            Text = label,
            ToolTip = tooltip,
            VerticalAlignment = VAlignment.Stretch,
            Margin = new Thickness(0)
        };
        btn.OnPressed += _ => SendProgramMessage(new PdaOsHardwareActionMessage(action));
        return btn;
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not PdaOsUiState state)
            return;

        _activeChildNet = state.ActiveChildProgram;

        var activeView = state.CurrentView;
        if (activeView == OsShellView.ActiveApp && state.ActiveChildProgram == null)
            activeView = OsShellView.Home;

        _homeScroll.Visible = activeView == OsShellView.Home;
        _deviceView.Visible = activeView == OsShellView.System;
        _childViewport.Visible = activeView == OsShellView.ActiveApp;

        _nextAccPath = OsUiControl.UpdateAccSelectorButton(_osAccBtn, state.Hardware);
        _hasOsAuth = !string.IsNullOrWhiteSpace(state.OsAuthLabel);
        if (_hasOsAuth)
        {
            _osAuthBtn.Visible = true;
            _osAuthBtn.Text = OsUiControl.FormatAuthButtonName(state.OsAuthLabel!);
            _osAuthBtn.Disabled = false;
            _osAuthBtn.ToolTip = $"Logout: {state.OsAuthLabel}";
        }
        else if (state.InsertedIdName != null)
        {
            _osAuthBtn.Visible = false;
        }
        else
        {
            _osAuthBtn.Visible = true;
            _osAuthBtn.Text = "Auth";
            _osAuthBtn.Disabled = !state.Hardware.HasIdSlot;
            _osAuthBtn.ToolTip = state.Hardware.HasIdSlot
                ? "Swipe ID card to authenticate OS session"
                : "No ID card reader installed";
        }

        RebuildUnifiedTabBar(state, activeView);
        RebuildUtilitiesBar(state);
        RebuildHomeView(state);
        RebuildDeviceView(state);
        SyncVisibleChildProgram();
    }

    private void RebuildUnifiedTabBar(PdaOsUiState state, OsShellView activeView)
    {
        // System menus and running app tabs share a single unified tab strip.
        _homeTabBtn.Pressed = activeView == OsShellView.Home;
        _deviceTabBtn.Pressed = activeView == OsShellView.System;

        _activeAppsBar.ClearTabs();

        foreach (var prog in state.RunningPrograms)
        {
            if (prog.IsBootProgram || prog.RunningEntity is not { } rEnt)
                continue;

            var isFocused = activeView == OsShellView.ActiveApp && prog.RunningEntity == state.ActiveChildProgram;
            var tabPill = OsUiControl.CreateRunningAppTabPill(
                prog.Name,
                _icons.ResolveProgramIcon(prog),
                new Vector2(14, 14),
                isFocused,
                disabled: false,
                onSelect: () => SendProgramMessage(new PdaOsSwitchProgramMessage(rEnt)),
                onClose: () => SendProgramMessage(new PdaOsCloseProgramMessage(rEnt)));

            _activeAppsBar.AddTab(tabPill);
        }
    }

    private void RebuildUtilitiesBar(PdaOsUiState state)
    {
        _utilitiesBar.RemoveAllChildren();

        if (state.InsertedIdName != null)
        {
            _utilitiesBar.AddChild(MakeTopBarEjectButton(
                "TopEjectIdButton",
                "ID",
                $"Eject ID Card ({state.InsertedIdName})",
                ComputerActions.EjectId));
        }

        if (state.InsertedDiskName != null)
        {
            _utilitiesBar.AddChild(MakeTopBarEjectButton(
                "TopEjectDiskButton",
                "Disk",
                $"Eject Data Disk ({state.InsertedDiskName})",
                ComputerActions.EjectDisk));
        }

        if (state.InsertedPenName != null)
        {
            _utilitiesBar.AddChild(MakeTopBarEjectButton(
                "TopEjectPenButton",
                "Pen",
                $"Eject Pen ({state.InsertedPenName})",
                ComputerActions.EjectPen));
        }

        _utilitiesBar.AddChild(MakeIconButton(
            name: "UtilityFlashlightButton",
            iconPath: IconFlashlight,
            fallbackText: "Light",
            tooltip: state.FlashlightOn ? "Flashlight: ON" : "Flashlight: OFF",
            onPressed: () => SendProgramMessage(new PdaOsHardwareActionMessage(ComputerActions.ToggleFlashlight)),
            pressed: state.FlashlightOn,
            iconModulate: state.FlashlightOn ? Color.FromHex("#FFE066") : null));

        if (state.HasRinger)
        {
            _utilitiesBar.AddChild(MakeIconButton(
                name: "UtilityRingtoneButton",
                iconPath: IconRingtone,
                fallbackText: "Ring",
                tooltip: "Ringtone",
                onPressed: () => SendProgramMessage(new PdaOsHardwareActionMessage(ComputerActions.ShowRingtone))));
        }

        if (state.HasInstrument)
        {
            _utilitiesBar.AddChild(MakeIconButton(
                name: "UtilityMusicButton",
                iconPath: IconMusic,
                fallbackText: "Music",
                tooltip: "Music",
                onPressed: () => SendProgramMessage(new PdaOsHardwareActionMessage(ComputerActions.ShowMusic))));
        }

        if (state.HasUplinkUnlocked)
        {
            _utilitiesBar.AddChild(MakeIconButton(
                name: "UtilityUplinkButton",
                iconPath: IconUplink,
                fallbackText: "Uplink",
                tooltip: "Open Uplink",
                onPressed: () => SendProgramMessage(new PdaOsHardwareActionMessage(ComputerActions.ShowUplink)),
                iconModulate: Color.FromHex("#FF6666")));

            _utilitiesBar.AddChild(MakeIconButton(
                name: "UtilityLockUplinkButton",
                iconPath: IconLock,
                fallbackText: "Lock",
                tooltip: "Lock Uplink",
                onPressed: () => SendProgramMessage(new PdaOsHardwareActionMessage(ComputerActions.LockUplink)),
                iconModulate: Color.FromHex("#FF8888")));
        }
    }

    private void RebuildHomeView(PdaOsUiState state)
    {
        UpdateRoundTimeLabel(force: true);

        var hw = state.Hardware;
        if (hw.HasBattery)
        {
            var pct = hw.BatteryMaxCharge > 0f
                ? Math.Clamp(hw.BatteryCharge / hw.BatteryMaxCharge * 100f, 0f, 100f)
                : 0f;
            _batteryLabel.Text = $"Battery: {pct:0}%";
            _batteryLabel.FontColorOverride = pct >= 50f
                ? Color.FromHex("#66EEAA")
                : pct >= 20f
                    ? Color.FromHex("#FFD166")
                    : Color.FromHex("#FF6666");
        }
        else
        {
            _batteryLabel.Text = "Battery: MISSING";
            _batteryLabel.FontColorOverride = Color.FromHex("#FF6666");
        }

        var stationPart = string.IsNullOrWhiteSpace(state.StationName) ? "Unassigned" : state.StationName;
        var alertPart = string.IsNullOrWhiteSpace(state.StationAlertLevel) ? "Standard" : state.StationAlertLevel.ToUpperInvariant();
        _stationAlertLabel.Text = $"Station: {stationPart} | Alert: {alertPart}";
        _stationAlertLabel.FontColorOverride = state.StationAlertColor == Color.White
            ? Color.FromHex("#FFE066")
            : state.StationAlertColor;

        if (!string.IsNullOrWhiteSpace(state.OwnerName))
        {
            var jobSuffix = !string.IsNullOrWhiteSpace(state.OwnerJob) ? $" — {state.OwnerJob}" : string.Empty;
            _ownerLabel.Text = $"Name: {state.OwnerName}{jobSuffix}";
        }
        else
        {
            _ownerLabel.Text = "Name: Unregistered";
        }

        _insertedIdLabel.Text = state.InsertedIdName != null
            ? $"Inserted ID: {state.InsertedIdName}"
            : "Inserted ID: None";

        _appsListContainer.RemoveAllChildren();
        var anyApp = false;
        foreach (var exec in state.InstalledExecutables)
        {
            if (exec.IsBootProgram)
                continue;

            anyApp = true;
            var rowPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                ToolTip = $"{exec.Name} ({exec.FilePath}) — {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRamQb(exec.RamUsageMb)} RAM",
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = exec.IsRunning ? Color.FromHex("#102230") : Color.FromHex("#0C141E"),
                    BorderColor = exec.IsRunning ? Color.FromHex("#246A8A") : Color.FromHex("#1C2C3D"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 4,
                    ContentMarginBottomOverride = 4
                }
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 8
            };

            var appIconTex = _icons.ResolveProgramIcon(exec);
            if (appIconTex != null)
            {
                row.AddChild(new ContentTextureRect
                {
                    Name = "PdaAppTileIcon",
                    Texture = appIconTex,
                    DisplaySize = new Vector2(36, 36),
                    MinSize = new Vector2(36, 36),
                    VerticalAlignment = VAlignment.Center
                });
            }

            row.AddChild(new ContentLabel
            {
                Text = exec.Name,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = exec.IsRunning ? Color.FromHex("#88EEFF") : Color.FromHex("#E0F7FA")
            });

            if (exec.IsRunning && exec.RunningEntity is { } runEnt)
            {
                var focusBtn = new ContentButton { Text = "Focus", ToolTip = $"Focus {exec.Name}", MinWidth = 56, VerticalAlignment = VAlignment.Center };
                focusBtn.OnPressed += _ => SendProgramMessage(new PdaOsSwitchProgramMessage(runEnt));
                row.AddChild(focusBtn);

                var stopBtn = new ContentButton { Text = "Stop", ToolTip = $"Close {exec.Name}", MinWidth = 50, VerticalAlignment = VAlignment.Center };
                stopBtn.OnPressed += _ => SendProgramMessage(new PdaOsCloseProgramMessage(runEnt));
                row.AddChild(stopBtn);
            }
            else
            {
                var path = exec.FilePath;
                var runBtn = new ContentButton { Text = "Run", ToolTip = $"Launch {exec.Name} ({path})", MinWidth = 56, VerticalAlignment = VAlignment.Center };
                runBtn.OnPressed += _ => SendProgramMessage(new PdaOsLaunchProgramMessage(path));
                row.AddChild(runBtn);
            }

            rowPanel.AddChild(row);
            _appsListContainer.AddChild(rowPanel);
        }

        if (!anyApp)
        {
            _appsListContainer.AddChild(new ContentLabel
            {
                Text = "No applications installed.",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#78909C")
            });
        }
    }

    private void RebuildDeviceView(PdaOsUiState state)
    {
        _slotsSummaryLabel.Text =
            $"ID Slot: {state.InsertedIdName ?? "Empty"} | Pen: {state.InsertedPenName ?? "Empty"} | Disk: {state.InsertedDiskName ?? "Empty"}" +
            (state.InsertedPaiName != null ? $" | pAI: {state.InsertedPaiName}" : string.Empty);

        _slotActionsWrap.RemoveAllChildren();
        AddSlotActionBtn(_slotActionsWrap, "Eject ID", ComputerActions.EjectId, disabled: state.InsertedIdName == null);
        AddSlotActionBtn(_slotActionsWrap, "Eject Pen", ComputerActions.EjectPen, disabled: state.InsertedPenName == null);
        AddSlotActionBtn(_slotActionsWrap, "Eject Disk", ComputerActions.EjectDisk, disabled: state.InsertedDiskName == null);
        if (state.InsertedPaiName != null)
            AddSlotActionBtn(_slotActionsWrap, "Eject pAI", ComputerActions.EjectPai, disabled: false);

        var hw = state.Hardware;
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
            chip.OnPressed += _ => SendProgramMessage(new PdaOsHardwareActionMessage(ComputerActions.SelectAcc, isSelected ? string.Empty : captured));
            _slotActionsWrap.AddChild(chip);
        }
        var netStr = hw.HasNetworkCard
            ? $"{Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRateQb(hw.BandwidthBps)}{(!string.IsNullOrEmpty(hw.NetworkLabel) ? $" ({hw.NetworkLabel})" : string.Empty)}"
            : "NONE";

        var batStr = hw.HasBattery
            ? $"{(hw.BatteryMaxCharge > 0f ? Math.Clamp(hw.BatteryCharge / hw.BatteryMaxCharge * 100f, 0f, 100f) : 0f):0}%"
            : "MISSING";

        _hwDetailsLabel.Text =
            $"Device: {hw.HostName} | GUID: {hw.DeviceGuid}\n" +
            $"CPU: {hw.CpuMhz} MHz ({hw.CpuLoadPercent:0}% load) | RAM: {hw.RamUsedMb}/{hw.RamTotalMb} QB | BAT: {batStr}\n" +
            $"HDD: {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(hw.StorageUsedBytes)} / {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(hw.StorageTotalBytes)} | NET: {netStr}\n" +
            $"DataPort: {(hw.HasDataPort ? "PRESENT" : "NONE")} | RemoteCtrl: {hw.AllowRemoteControl} | DeviceLink: {hw.AllowDeviceLink} | Flashlight: {(state.FlashlightOn ? "ON" : "OFF")}";

        OsUiControl.PopulateInstalledComponents(_componentsContainer, _componentsHeaderLabel, hw.InstalledComponents);

        _portsContainer.RemoveAllChildren();
        foreach (var port in state.DevicePorts)
        {
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                Margin = new Thickness(0, 2)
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

            var portId = port.PortId;
            var isHost = port.IsHostPort;
            var trigBtn = new ContentButton { Text = "Pulse", MinWidth = 55, Margin = new Thickness(4, 0, 0, 0) };
            trigBtn.OnPressed += _ => SendProgramMessage(new PdaOsInvokeDevicePortMessage(portId, isHost, "status"));
            row.AddChild(trigBtn);

            _portsContainer.AddChild(row);
        }
    }

    private void AddSlotActionBtn(ContentWrapContainer parent, string text, string action, bool disabled = false)
    {
        var btn = new ContentButton
        {
            Text = text,
            Icon = TryLoadIcon(IconEject),
            IconSize = new Vector2(14, 14),
            Disabled = disabled
        };
        btn.OnPressed += _ => SendProgramMessage(new PdaOsHardwareActionMessage(action));
        parent.AddChild(btn);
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
