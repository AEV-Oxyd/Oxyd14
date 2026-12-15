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
/// Boot OS shell for embedded wall/machine controllers and dedicated NTOS consoles
/// (APC, AirAlarm, Autolathe, Station Records, Criminal Records, Surveillance Camera Monitor).
/// Uses a single compact top tab bar so maximum viewport space is dedicated to the active app.
/// </summary>
public sealed class EmbeddedOsUiControl : BaseOsUiControl
{
    private const string ApcAppPath = "/bin/apc_control.nte";

    private readonly ContentBoxContainer _topTabBar;
    private readonly ContentButton _osAccBtn;
    private readonly ContentButton _osAuthBtn;
    private readonly TextureRect _osAuthCardBg;
    private bool _hasOsAuth;
    private string _nextAccPath = string.Empty;
    private readonly ContentButton _listViewBtn;
    private readonly ContentButton _linkViewBtn;
    private readonly OsActiveAppsBar _activeAppsBar;
    private readonly ContentBoxContainer _appsView;
    private readonly ContentBoxContainer _portsView;
    private readonly ContentWrapContainer _appsGrid;
    private readonly ContentPanelContainer _networkStatusPill;
    private readonly StyleBoxFlat _networkStatusStyle;
    private readonly ContentLabel _networkStatusLabel;
    private readonly OsNetworkConfigPanel _networkPanel;
    private readonly ContentLabel _embeddedComponentsHeaderLabel;
    private readonly ContentBoxContainer _embeddedComponentsContainer;
    private readonly ContentBoxContainer _portsContainer;
    private string _defaultAppPath = ApcAppPath;

    public EmbeddedOsUiControl()
    {
        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(5),
            SeparationOverride = 5,
            RectClipContent = true
        };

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
            Icon = Icons.TryLoadTexture(IconHome),
            IconSize = new Vector2(14, 14),
            MinWidth = 28f,
            SetHeight = TopBarItemHeight,
            VerticalAlignment = VAlignment.Center
        };
        _listViewBtn.OnPressed += _ => SendProgramMessage(new OsSetViewMessage(OsShellView.Home));

        _linkViewBtn = new ContentButton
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
        _linkViewBtn.OnPressed += _ => SendProgramMessage(new OsSetViewMessage(OsShellView.System));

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

        _networkStatusPill = CreateNetworkStatusPill("Embedded", out _networkStatusStyle, out _networkStatusLabel);
        var embClockBox = CreateClockPill("EmbeddedClockLabel");

        _osAccBtn = new ContentButton
        {
            Name = "EmbeddedOsAccSelectorButton",
            Text = "Key",
            ToolTip = "Select .acc access keyfile for OS session",
            SetHeight = TopBarItemHeight,
            Visible = false,
            VerticalAlignment = VAlignment.Center
        };
        _osAccBtn.OnPressed += _ => SendProgramMessage(new OsHardwareActionMessage(ComputerActions.SelectAcc, _nextAccPath));

        _osAuthBtn = new ContentButton
        {
            Name = "EmbeddedOsAuthButton",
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

        var shutDownBtn = new ContentButton
        {
            Name = "EmbeddedOsShutDownButton",
            Text = "Shut Down",
            SetWidth = 100,
            SetHeight = TopBarItemHeight,
            VerticalAlignment = VAlignment.Center
        };
        shutDownBtn.OnPressed += _ => SendProgramMessage(new OsShutDownMessage());

        barRow.AddChild(_topTabBar);
        barRow.AddChild(_networkStatusPill);
        barRow.AddChild(embClockBox);
        barRow.AddChild(_osAccBtn);
        barRow.AddChild(_osAuthBtn);
        barRow.AddChild(shutDownBtn);
        barPanel.AddChild(barRow);
        root.AddChild(barPanel);

        ChildViewport.Visible = true;
        root.AddChild(ChildViewport);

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

        _networkPanel = new OsNetworkConfigPanel(
            "Embedded",
            onSetNetwork: (ssid, password) => SendProgramMessage(new OsSetNetworkMessage(ssid, password)),
            onDisconnect: () => SendProgramMessage(new OsDisconnectNetworkMessage()))
        {
            Visible = false
        };
        pInner.AddChild(_networkPanel);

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

        var rootLayout = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true
        };
        LayoutContainer.SetAnchorAndMarginPreset(root, LayoutContainer.LayoutPreset.Wide);
        LayoutContainer.SetAnchorAndMarginPreset(_networkPanel.PasswordOverlay, LayoutContainer.LayoutPreset.Wide);
        rootLayout.AddChild(root);
        rootLayout.AddChild(_networkPanel.PasswordOverlay);
        AddChild(rootLayout);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not EmbeddedOsUiState state)
            return;

        ActiveChildNet = state.ActiveChildProgram;
        var hw = state.Hardware;

        if (!string.IsNullOrWhiteSpace(state.DefaultAppPath))
            _defaultAppPath = state.DefaultAppPath;

        var activeView = state.CurrentView;
        if (activeView == OsShellView.ActiveApp && state.ActiveChildProgram == null)
            activeView = OsShellView.Home;

        _nextAccPath = UpdateAccSelectorButton(_osAccBtn, hw);
        _hasOsAuth = UpdateOsAuthControl(_osAuthBtn, _osAuthCardBg, state.OsAuthLabel, hw, state.IsHostLocked);
        UpdateNetworkStatusPill(_networkStatusPill, _networkStatusStyle, _networkStatusLabel, hw);

        _listViewBtn.Pressed = activeView == OsShellView.Home;
        _linkViewBtn.Pressed = activeView == OsShellView.System;
        _listViewBtn.Disabled = state.IsHostLocked;
        _linkViewBtn.Disabled = state.IsHostLocked;

        _appsView.Visible = activeView == OsShellView.Home;
        _portsView.Visible = activeView == OsShellView.System;
        ChildViewport.Visible = activeView == OsShellView.ActiveApp;
        if (activeView != OsShellView.System)
            _networkPanel.ClosePasswordOverlay();

        PopulateRunningAppTabs(
            _activeAppsBar,
            state.RunningPrograms,
            state.ActiveChildProgram,
            activeView == OsShellView.ActiveApp,
            new Vector2(14, 14),
            disabled: state.IsHostLocked);

        _networkPanel.Update(hw, hideWhenNoNic: true);
        PopulateInstalledComponents(_embeddedComponentsContainer, _embeddedComponentsHeaderLabel, hw.InstalledComponents);

        _appsGrid.RemoveAllChildren();
        foreach (var exec in state.InstalledExecutables)
        {
            if (exec.IsBootProgram)
                continue;

            var iconTex = Icons.ResolveProgramIcon(exec);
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
                sw.OnPressed += _ => SendProgramMessage(new OsSwitchProgramMessage(runEnt));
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
                    closeBtn.OnPressed += _ => SendProgramMessage(new OsCloseProgramMessage(runEnt));
                    actionRow.AddChild(closeBtn);
                }

                col.AddChild(actionRow);
            }
            else
            {
                var path = exec.FilePath;
                var run = new ContentButton { Text = "Launch", HorizontalExpand = true, Disabled = state.IsHostLocked };
                run.OnPressed += _ => SendProgramMessage(new OsLaunchProgramMessage(path));
                col.AddChild(run);
            }

            card.AddChild(col);
            _appsGrid.AddChild(card);
        }

        PopulateMirroredPorts(
            _portsContainer,
            state.MirroredPorts,
            buttonText: "Status",
            disabled: state.IsHostLocked,
            showEmptyPlaceholder: false,
            includePortName: false);

        SyncVisibleChildProgram();
    }
}
