using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.Eye;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.Systems.Viewport;
using Content.Client.Viewport;
using Content.Shared._Oxyd.Computers.Cameras;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Reworked NTOS Wi-Fi Surveillance Camera App UI (<c>/bin/cameras.nte</c>).
/// - Lists Wi-Fi cameras grouped by zone via the closest operational StationNetworkRouter.
/// - Streams up to 6 simultaneous live camera feeds in an adaptive grid (1x1, 2x1, 2x2, 3x2) or Solo mode.
/// - Uses native <see cref="ScalingViewport"/> (<see cref="IClydeViewport"/>) at full <c>480x480</c> resolution
///   with <see cref="ScalingViewport.DeferRender"/> staggered scheduling and 100% vanilla lighting/fire/atmos shaders,
///   leveraging the GPU budget freed when stationary consoles pause main world rendering.
/// - Fits every camera viewport strictly 1:1 to the camera's square POV (<c>480x480</c> = 15x15 tiles)
///   with zero dead letterbox bars or oversized wrapper frames.
/// - Preserves full <see cref="Robust.Client.UserInterface.CustomControls.IViewportControl"/> Examine
///   support (Shift+Click / Right-Click) through every active feed.
/// - Keeps the Witness Logs &amp; Live Audio tab collapsed by default so 6x camera grids get 100% of the
///   workspace height; opens on demand when clicking the <c>Logs</c> button in the camera top bar.
/// </summary>
public sealed partial class SurveillanceCameraUiControl : ProgramUiControl
{
    public const float MinCameraFps = 45f;
    public const float MaxCameraRenderInterval = 1f / MinCameraFps; // <= 0.02222s (minimum 45 FPS on all active feeds)
    private const int CameraPovPixels = EyeManager.PixelsPerMeter * 15; // 480x480 full native resolution

    [Dependency] private IEntityManager _entMan = default!;
    [Dependency] private IUserInterfaceManager _uiManager = default!;

    private readonly FixedEye _defaultEye = new();
    private readonly ContentDropdown _zoneDropdown;
    private string _zoneSignature = string.Empty;
    private readonly ContentLineEdit _searchEdit;
    private readonly ContentButton _listModeBtn;
    private readonly ContentButton _mapModeBtn;
    private readonly Control _splitContainer;
    private readonly ContentBoxContainer _leftColumn;
    private readonly ContentBoxContainer _listPane;
    private readonly ContentRecyclerView _camRecycler;
    private readonly OxydDeviceNavMapControl _mapSelector;
    private bool _mapMode;

    private readonly ContentPanelContainer _audioBadgePanel;
    private readonly StyleBoxFlat _audioBadgeStyle;
    private readonly ContentLabel _audioBadgeLabel;
    private readonly ContentButton _soloToggleBtn;
    private readonly ContentButton _logsToggleBtn;
    private readonly ContentButton _disconnectBtn;

    private readonly CameraFeedGrid _feedGrid;
    private readonly Dictionary<NetEntity, CameraFeedTile> _tilesByNet = new();
    private readonly List<CameraFeedTile> _orderedTiles = new();
    private readonly HashSet<EntityUid> _lerpedCameraUids = new();

    private readonly ContentPanelContainer _inspectorDrawer;
    private readonly ContentPanelContainer _liveAudioPanel;
    private readonly ContentBoxContainer _liveAudioContainer;
    private readonly ContentLabel _logHeaderLabel;
    private readonly ContentButton _downloadLogsBtn;
    private readonly ContentButton _clearLogsBtn;
    private readonly ContentBoxContainer _logsContainer;

    private SurveillanceCameraUiState? _lastState;
    private NetEntity? _soloCamera;
    private bool _logsExpanded;
    private float _eyeRetryCooldown;

    public int ActiveCameraCount => _orderedTiles.Count;

    /// <summary>
    /// Forces the enclosing <see cref="ComputerDisplayWindow"/> into viewport focus mode (pausing normal
    /// world rendering) only when actively viewing the camera app with more than 2 cameras active.
    /// </summary>
    public bool ShouldForceViewportFocus => VisibleInTree && !_mapMode && _feedGrid.Visible && _orderedTiles.Count > 2;

    public SurveillanceCameraUiControl()
    {
        IoCManager.InjectDependencies(this);
        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;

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
            RectClipContent = true,
            Margin = new Thickness(7),
            SeparationOverride = 6
        };
        LayoutContainer.SetAnchorPreset(root, LayoutContainer.LayoutPreset.Wide);

        // Main Split: Left Column (List Pane OR Side-by-Side Selection Map) | Right Camera Feeds (Multi in List, Single in Map)
        var split = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            SeparationOverride = 8
        };
        _splitContainer = split;

        // Left Column: Full-height List Pane OR Side-by-Side Selection Map (Auth now sits compactly on the top bar)
        _leftColumn = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            MinWidth = 228f,
            MaxWidth = 248f,
            VerticalExpand = true,
            RectClipContent = true,
            SeparationOverride = 5
        };

        _listPane = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            SeparationOverride = 5,
            Visible = true
        };

        _zoneDropdown = new ContentDropdown(overlayLayer, minWidth: 180f, minHeight: 26f)
        {
            Name = "CameraZoneDropdown",
            HorizontalExpand = true
        };
        _zoneDropdown.OnSelected += selectedZone =>
        {
            SendProgramMessage(new SurveillanceCameraActionMessage(SurveillanceCameraAction.SelectZone, zone: selectedZone));
        };
        _listPane.AddChild(_zoneDropdown);

        _searchEdit = new ContentLineEdit
        {
            Name = "CameraSearchEdit",
            PlaceHolder = "Filter cameras...",
            HorizontalExpand = true,
            MinHeight = 28f
        };
        _searchEdit.OnTextChanged += _ => RebuildCameraList();
        _listPane.AddChild(_searchEdit);

        _camRecycler = new ContentRecyclerView
        {
            Name = "CameraListScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            ItemHeight = 28f,
            Separation = 4f
        };
        _listPane.AddChild(_camRecycler);
        _leftColumn.AddChild(_listPane);

        _mapSelector = new OxydDeviceNavMapControl("Camera")
        {
            Visible = false
        };
        _mapSelector.MarkerSelected += key =>
        {
            if (NetEntity.TryParse(key, out var camNet))
                SendProgramMessage(new SurveillanceCameraActionMessage(SurveillanceCameraAction.SelectSingleCamera, cameraEntity: camNet));
        };
        _leftColumn.AddChild(_mapSelector);
        split.AddChild(_leftColumn);

        // Right: Focused Camera Top Bar + Full-Height 1..6 Camera Feed Grid (or Full-Height Logs Tab on click)
        var rightPane = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            SeparationOverride = 6
        };

        var feedBar = new ContentBoxContainer
        {
            Name = "CameraViewModeRow",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            MinHeight = 28f,
            RectClipContent = true,
            SeparationOverride = 6
        };

        _listModeBtn = new ContentButton
        {
            Name = "CameraListModeButton",
            Text = "List Mode",
            Pressed = true,
            MinWidth = 78,
            MinHeight = 24
        };
        _listModeBtn.OnPressed += _ => SetMapMode(false);
        _mapModeBtn = new ContentButton
        {
            Name = "CameraViewModeToggleButton",
            Text = "Map Mode",
            Pressed = false,
            MinWidth = 78,
            MinHeight = 24
        };
        _mapModeBtn.OnPressed += _ => SetMapMode(true);

        feedBar.AddChild(_listModeBtn);
        feedBar.AddChild(_mapModeBtn);
        feedBar.AddChild(new ContentControl
        {
            HorizontalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        });

        _audioBadgeStyle = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#1A242E"),
            BorderColor = Color.FromHex("#3A5266"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 7,
            ContentMarginRightOverride = 7,
            ContentMarginTopOverride = 3,
            ContentMarginBottomOverride = 3
        };
        _audioBadgePanel = new ContentPanelContainer
        {
            PanelOverride = _audioBadgeStyle,
            VerticalAlignment = VAlignment.Center,
            RectClipContent = true
        };
        _audioBadgeLabel = new ContentLabel
        {
            Name = "CameraAudioBadgeLabel",
            Text = "AUDIO: OFF",
            WordWrap = false,
            FontColorOverride = Color.FromHex("#8899AA")
        };
        _audioBadgePanel.AddChild(_audioBadgeLabel);
        feedBar.AddChild(_audioBadgePanel);

        _soloToggleBtn = new ContentButton
        {
            Name = "CameraSoloToggleBtn",
            Text = "Solo",
            MinWidth = 54,
            MinHeight = 26f,
            Disabled = true
        };
        _soloToggleBtn.OnPressed += _ => ToggleSoloForFocused();
        feedBar.AddChild(_soloToggleBtn);

        _logsToggleBtn = new ContentButton
        {
            Name = "CameraLogsToggleBtn",
            Text = "Logs",
            ToolTip = "Open witness logs and live audio for the focused camera",
            MinWidth = 68,
            MinHeight = 26f,
            Pressed = false
        };
        _logsToggleBtn.OnPressed += _ => ToggleLogsTab();
        feedBar.AddChild(_logsToggleBtn);

        _disconnectBtn = new ContentButton
        {
            Name = "CameraDisconnectBtn",
            Text = "Disconnect",
            MinWidth = 86,
            MinHeight = 26f,
            Disabled = true
        };
        _disconnectBtn.OnPressed += _ => SendProgramMessage(new SurveillanceCameraActionMessage(SurveillanceCameraAction.Disconnect));
        feedBar.AddChild(_disconnectBtn);
        rightPane.AddChild(feedBar);

        // Adaptive Multi-Camera Feed Grid (gets 100% of right-pane height while Logs tab is closed!)
        _feedGrid = new CameraFeedGrid(_defaultEye, CameraPovPixels)
        {
            Name = "CameraFeedGrid",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = true
        };
        rightPane.AddChild(_feedGrid);

        // On-Demand Witness Logs & Live Audio Tab (hidden by default; opened only via top-bar Logs button)
        _inspectorDrawer = new ContentPanelContainer
        {
            Name = "CameraInspectorDrawer",
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A1118"),
                BorderColor = Color.FromHex("#1D394A"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };

        var inspectorBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            SeparationOverride = 6
        };

        // Live Audio Transcript Strip (only visible when focused camera has Microphone Upgrade)
        _liveAudioPanel = new ContentPanelContainer
        {
            Name = "CameraLiveAudioPanel",
            HorizontalExpand = true,
            MaxHeight = 86f,
            RectClipContent = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0B1C19"),
                BorderColor = Color.FromHex("#247A5E"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 7,
                ContentMarginRightOverride = 7,
                ContentMarginTopOverride = 5,
                ContentMarginBottomOverride = 5
            }
        };
        var liveAudioScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _liveAudioContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            RectClipContent = true,
            SeparationOverride = 3
        };
        liveAudioScroll.AddChild(_liveAudioContainer);
        _liveAudioPanel.AddChild(liveAudioScroll);
        inspectorBox.AddChild(_liveAudioPanel);

        // Witness Logs Toolbar
        var logToolbar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            MinHeight = 28f,
            RectClipContent = true,
            SeparationOverride = 6
        };
        _logHeaderLabel = new ContentLabel
        {
            Name = "CameraLogHeaderLabel",
            Text = "WITNESS LOGS (0 / 4096 B)",
            FontColorOverride = Color.FromHex("#88CCCC"),
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            VerticalAlignment = VAlignment.Center
        };
        _downloadLogsBtn = new ContentButton
        {
            Name = "CameraDownloadLogsBtn",
            Text = "Download Logs",
            MinWidth = 108,
            MinHeight = 26f,
            Disabled = true
        };
        _downloadLogsBtn.OnPressed += _ => SendProgramMessage(new SurveillanceCameraActionMessage(SurveillanceCameraAction.DownloadLogs));

        _clearLogsBtn = new ContentButton
        {
            Name = "CameraClearLogsBtn",
            Text = "Clear Memory",
            MinWidth = 98,
            MinHeight = 26f,
            Disabled = true
        };
        _clearLogsBtn.OnPressed += _ => SendProgramMessage(new SurveillanceCameraActionMessage(SurveillanceCameraAction.ClearLogs));

        logToolbar.AddChild(_logHeaderLabel);
        logToolbar.AddChild(_downloadLogsBtn);
        logToolbar.AddChild(_clearLogsBtn);
        inspectorBox.AddChild(logToolbar);

        var logScroll = new ContentScrollContainer
        {
            Name = "CameraLogsScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _logsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            RectClipContent = true,
            SeparationOverride = 3
        };
        logScroll.AddChild(_logsContainer);
        inspectorBox.AddChild(logScroll);

        _inspectorDrawer.AddChild(inspectorBox);
        rightPane.AddChild(_inspectorDrawer);

        split.AddChild(rightPane);
        root.AddChild(split);
        layout.AddChild(root);
        layout.AddChild(overlayLayer);
        AddChild(layout);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not SurveillanceCameraUiState state)
            return;

        _lastState = state;
        _mapModeBtn.Disabled = !state.HasGpsService;
        _mapModeBtn.ToolTip = state.HasGpsService
            ? "View cameras on station map"
            : "GPS service unavailable — requires an operational GPS server";
        if (!state.HasGpsService && _mapMode)
            SetMapMode(false);

        // Rebuild zone dropdown
        var zoneSig = string.Join("|", state.Zones);
        if (!string.Equals(_zoneSignature, zoneSig, StringComparison.Ordinal))
        {
            _zoneSignature = zoneSig;
            _zoneDropdown.SetOptions(state.Zones, state.SelectedZone);
        }
        else if (!string.Equals(_zoneDropdown.SelectedKey, state.SelectedZone, StringComparison.OrdinalIgnoreCase))
        {
            _zoneDropdown.SetSelected(state.SelectedZone, notify: false);
        }

        RebuildCameraList();
        SyncActiveCameraFeeds(state);
        UpdateLogsAndAudio(state);
        UpdateLogsToggleButtonText(state);
    }

    private static List<ActiveCameraFeedDto> GetEffectiveFeeds(SurveillanceCameraUiState state)
    {
        if (state.ActiveFeeds.Count > 0)
            return state.ActiveFeeds;

        if (state.ActiveCamera is { } camNet)
        {
            return new List<ActiveCameraFeedDto>
            {
                new(
                    camNet,
                    state.ActiveCameraGuid,
                    state.ActiveCameraName,
                    state.ActiveCameraZone,
                    state.ActiveHasMicrophone,
                    state.ActiveLogs.Count,
                    state.ActiveLogUsedBytes,
                    state.ActiveLogMaxBytes,
                    state.ActiveDroppedLogs,
                    state.LiveAudioFeed)
            };
        }

        return new List<ActiveCameraFeedDto>();
    }

    private void ToggleLogsTab()
    {
        _logsExpanded = !_logsExpanded;
        _inspectorDrawer.Visible = _logsExpanded;
        _feedGrid.Visible = !_logsExpanded;
        _logsToggleBtn.Pressed = _logsExpanded;

        if (!_logsExpanded)
        {
            foreach (var tile in _orderedTiles)
            {
                if (tile.Visible && tile.HasLiveEye)
                    tile.Viewport.RequestRender();
            }
        }

        if (_lastState != null)
            UpdateLogsToggleButtonText(_lastState);

        NotifyParentWindowFocusState();
        InvalidateMeasure();
        InvalidateArrange();
    }

    private void NotifyParentWindowFocusState()
    {
        for (var cur = Parent; cur != null; cur = cur.Parent)
        {
            if (cur is ComputerDisplayWindow win)
            {
                win.SetCameraFocusForced(ShouldForceViewportFocus);
                break;
            }
        }
    }

    private void UpdateLogsToggleButtonText(SurveillanceCameraUiState state)
    {
        if (_logsExpanded)
        {
            _logsToggleBtn.Text = "Feeds";
            _logsToggleBtn.ToolTip = "Return to live camera grid";
            return;
        }

        _logsToggleBtn.Text = state.ActiveLogs.Count > 0
            ? $"Logs ({state.ActiveLogs.Count})"
            : "Logs";
        _logsToggleBtn.ToolTip = "Open witness logs and live audio for the focused camera";
    }

    private void ToggleSoloForFocused()
    {
        if (_lastState == null)
            return;

        if (_soloCamera != null)
            _soloCamera = null;
        else if (_lastState.ActiveCamera is { } focused)
            _soloCamera = focused;

        if (_logsExpanded)
            ToggleLogsTab();

        SyncActiveCameraFeeds(_lastState);
    }

    private void ToggleSoloForCamera(NetEntity camNet)
    {
        if (_lastState == null)
            return;

        _soloCamera = _soloCamera == camNet ? null : camNet;
        if (_logsExpanded)
            ToggleLogsTab();

        SyncActiveCameraFeeds(_lastState);
    }

    private void SetMapMode(bool mapMode)
    {
        _mapMode = mapMode;
        _listModeBtn.Pressed = !mapMode;
        _mapModeBtn.Pressed = mapMode;
        _listPane.Visible = !mapMode;
        _mapSelector.Visible = mapMode;
        _leftColumn.HorizontalExpand = mapMode;
        _leftColumn.SizeFlagsStretchRatio = 1.0f;
        _leftColumn.MinWidth = mapMode ? 280f : 228f;
        _leftColumn.MaxWidth = mapMode ? float.PositiveInfinity : 248f;
        if (mapMode)
            _mapSelector.RequestFit();

        if (_lastState != null)
            SyncActiveCameraFeeds(_lastState);

        NotifyParentWindowFocusState();
        InvalidateMeasure();
        InvalidateArrange();
    }

    private void RebuildCameraList()
    {
        if (_lastState == null)
        {
            _camRecycler.EmptyText = string.Empty;
            _camRecycler.SetItems(0, static (_, _) => new ContentLabel());
            return;
        }

        var activeSet = new HashSet<NetEntity>();
        foreach (var f in GetEffectiveFeeds(_lastState))
            activeSet.Add(f.CameraEntity);

        var q = (_searchEdit.Text ?? string.Empty).Trim();
        var authedCams = new List<CameraDirectoryEntryDto>();
        var unauthedCams = new List<CameraDirectoryEntryDto>();
        var mapMarkers = new List<DeviceNavMapMarker>();
        foreach (var cam in _lastState.Cameras)
        {
            if (!string.Equals(_lastState.SelectedZone, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(cam.Zone, _lastState.SelectedZone, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(q) &&
                !cam.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !cam.Zone.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (cam.IsAuthorized)
                authedCams.Add(cam);
            else
                unauthedCams.Add(cam);

            var net = cam.CameraEntity;
            var isLive = activeSet.Contains(net);
            var isFocused = _lastState.ActiveCamera == net;
            var blipColor = isFocused
                ? Color.FromHex("#00FFCC")
                : isLive
                    ? Color.FromHex("#FBFF19")
                    : !cam.IsAuthorized
                        ? Color.FromHex("#CC4444")
                        : cam.Active
                            ? Color.FromHex("#CC55FF")
                            : Color.FromHex("#888888");
            mapMarkers.Add(new DeviceNavMapMarker(
                net,
                net.ToString(),
                cam.Name,
                cam.GridEntity,
                cam.LocalPosition,
                blipColor,
                Selected: isFocused || isLive,
                Active: cam.Active && cam.IsAuthorized));
        }

        var rows = new List<(bool IsHeader, string Title, Color HeaderColor, CameraDirectoryEntryDto? Cam, bool IsAuthorized)>();
        if (authedCams.Count > 0)
        {
            rows.Add((true, $"AUTHORIZED ({authedCams.Count})", Color.FromHex("#66EEAA"), null, true));
            foreach (var cam in authedCams)
                rows.Add((false, string.Empty, default, cam, true));
        }
        if (unauthedCams.Count > 0)
        {
            rows.Add((true, $"UNAUTHORIZED ({unauthedCams.Count})", Color.FromHex("#FF8A8A"), null, false));
            foreach (var cam in unauthedCams)
                rows.Add((false, string.Empty, default, cam, false));
        }

        _camRecycler.EmptyText = _lastState.Online ? "No Wi-Fi cameras found in this zone." : "Router offline.";
        var focusedNet = _lastState.ActiveCamera;
        _camRecycler.SetItems(rows.Count, (idx, _) =>
        {
            var entry = rows[idx];
            if (entry.IsHeader)
            {
                return new ContentLabel
                {
                    Text = entry.Title,
                    FontColorOverride = entry.HeaderColor,
                    HorizontalExpand = true,
                    VerticalAlignment = VAlignment.Center,
                    Margin = new Thickness(4, 4, 4, 0)
                };
            }

            var cam = entry.Cam!;
            var isAuthorizedCategory = entry.IsAuthorized;
            var net = cam.CameraEntity;
            var isLive = activeSet.Contains(net);
            var isFocused = focusedNet == net;
            var micSuffix = cam.HasMicrophone ? " [MIC]" : string.Empty;
            var stateTag = !isAuthorizedCategory
                ? " [LOCKED]"
                : cam.Active ? string.Empty : " [OFF]";
            var display = $"{cam.Name}{micSuffix}{stateTag}";
            var btn = new ContentButton
            {
                Text = display,
                ToolTip = $"{cam.Name} ({cam.Zone}){(cam.HasMicrophone ? " • Mic" : string.Empty)}{(!isAuthorizedCategory ? " • UNAUTHORIZED" : isLive ? " • STREAMING (click to close)" : string.Empty)}",
                HorizontalExpand = true,
                MinHeight = 28f,
                Disabled = !cam.Active || !isAuthorizedCategory,
                Pressed = isFocused || isLive
            };
            btn.Label.HorizontalAlignment = HAlignment.Stretch;
            btn.Label.TextAlignment = HAlignment.Left;
            btn.Label.ClipText = true;
            btn.Label.Margin = new Thickness(7, 4);
            btn.OnPressed += _ =>
            {
                var action = (isLive || isFocused)
                    ? SurveillanceCameraAction.DisconnectCamera
                    : SurveillanceCameraAction.SelectCamera;
                SendProgramMessage(new SurveillanceCameraActionMessage(action, cameraEntity: net));
            };
            return btn;
        });

        _mapSelector.SetMarkers(
            mapMarkers,
            _lastState.ActiveCamera != null ? $"Focused Camera: {_lastState.ActiveCameraName}" : "Select a Wi-Fi Camera",
            _lastState.StationGrid);
    }

    private void SyncActiveCameraFeeds(SurveillanceCameraUiState state)
    {
        var feeds = GetEffectiveFeeds(state);
        var desiredNets = new HashSet<NetEntity>();
        foreach (var feed in feeds)
            desiredNets.Add(feed.CameraEntity);

        if (_soloCamera is { } soloNet && !desiredNets.Contains(soloNet))
            _soloCamera = null;
        if (feeds.Count <= 1)
            _soloCamera = null;

        // Remove stale tiles
        var toRemove = new List<NetEntity>();
        foreach (var existingNet in _tilesByNet.Keys)
        {
            if (!desiredNets.Contains(existingNet))
                toRemove.Add(existingNet);
        }

        foreach (var net in toRemove)
        {
            if (_tilesByNet.TryGetValue(net, out var tile))
            {
                _feedGrid.RemoveTile(tile);
                _tilesByNet.Remove(net);
                _orderedTiles.Remove(tile);
            }
        }

        // Sync EyeLerpingSystem across all currently active camera entities
        var resolvedActiveUids = new HashSet<EntityUid>();
        foreach (var feed in feeds)
        {
            if (_entMan.TryGetEntity(feed.CameraEntity, out var uid) && _entMan.EntityExists(uid.Value))
                resolvedActiveUids.Add(uid.Value);
        }

        var eyeLerping = _entMan.System<EyeLerpingSystem>();
        var staleLerped = new List<EntityUid>();
        foreach (var uid in _lerpedCameraUids)
        {
            if (!resolvedActiveUids.Contains(uid))
                staleLerped.Add(uid);
        }

        foreach (var uid in staleLerped)
        {
            if (_entMan.EntityExists(uid))
                eyeLerping.RemoveEye(uid);
            _lerpedCameraUids.Remove(uid);
        }

        foreach (var uid in resolvedActiveUids)
        {
            if (_lerpedCameraUids.Add(uid))
                eyeLerping.AddEye(uid);
        }

        // Create/update tiles in server order (all feeds run at full 480x480 native resolution via OxydCameraViewport)
        var focusedNet = state.ActiveCamera ?? (feeds.Count > 0 ? feeds[0].CameraEntity : (NetEntity?) null);
        _orderedTiles.Clear();

        for (var i = 0; i < feeds.Count; i++)
        {
            var feed = feeds[i];
            if (!_tilesByNet.TryGetValue(feed.CameraEntity, out var tile))
            {
                var capturedNet = feed.CameraEntity;
                tile = new CameraFeedTile(
                    capturedNet,
                    _defaultEye,
                    CameraPovPixels,
                    onFocus: () => SendProgramMessage(new SurveillanceCameraActionMessage(SurveillanceCameraAction.FocusCamera, cameraEntity: capturedNet)),
                    onToggleSolo: () => ToggleSoloForCamera(capturedNet),
                    onClose: () => SendProgramMessage(new SurveillanceCameraActionMessage(SurveillanceCameraAction.DisconnectCamera, cameraEntity: capturedNet)));
                _tilesByNet[feed.CameraEntity] = tile;
                _feedGrid.AddTile(tile);
            }

            _orderedTiles.Add(tile);
            var isFocused = focusedNet == feed.CameraEntity;
            var isSolo = _soloCamera == feed.CameraEntity;
            tile.Visible = _mapMode ? isFocused : (_soloCamera == null || isSolo);

            IEye? resolvedEye = null;
            if (_entMan.TryGetEntity(feed.CameraEntity, out var camUid) &&
                _entMan.EntityExists(camUid.Value) &&
                _entMan.TryGetComponent<EyeComponent>(camUid.Value, out var eyeComp))
            {
                resolvedEye = eyeComp.Eye;
            }

            // Ensure the focused (or first) viewport always carries the canonical name for tests & tooling.
            tile.Viewport.Name = isFocused ? "OxydCameraViewport" : $"OxydCameraViewport_{feed.CameraEntity}";
            tile.UpdateFeed(feed, resolvedEye, isFocused, isSolo, !_mapMode && feeds.Count > 1);
        }

        _feedGrid.UpdateEmptyState(feeds.Count == 0);

        // Update top camera action bar
        var hasFocused = focusedNet != null && feeds.Count > 0;

        _disconnectBtn.Disabled = feeds.Count == 0;
        _disconnectBtn.Text = !_mapMode && feeds.Count > 1 ? $"Close All ({feeds.Count})" : "Disconnect";
        _downloadLogsBtn.Disabled = !hasFocused;
        _clearLogsBtn.Disabled = !hasFocused;
        _soloToggleBtn.Visible = !_mapMode;
        _soloToggleBtn.Disabled = feeds.Count <= 1;
        _soloToggleBtn.Pressed = _soloCamera != null;
        _soloToggleBtn.Text = _soloCamera != null ? "Grid" : "Solo";

        if (hasFocused && state.ActiveHasMicrophone)
        {
            _audioBadgeLabel.Text = "AUDIO: ON";
            _audioBadgeLabel.FontColorOverride = Color.FromHex("#66EEAA");
            _audioBadgeStyle.BackgroundColor = Color.FromHex("#103326");
            _audioBadgeStyle.BorderColor = Color.FromHex("#2E996B");
        }
        else
        {
            _audioBadgeLabel.Text = "AUDIO: OFF";
            _audioBadgeLabel.FontColorOverride = Color.FromHex("#8899AA");
            _audioBadgeStyle.BackgroundColor = Color.FromHex("#1A242E");
            _audioBadgeStyle.BorderColor = Color.FromHex("#3A5266");
        }

        NotifyParentWindowFocusState();
    }

    private void UpdateLogsAndAudio(SurveillanceCameraUiState state)
    {
        // Live audio strip (for focused camera)
        _liveAudioContainer.RemoveAllChildren();
        if (state.ActiveCamera != null && state.ActiveHasMicrophone)
        {
            _liveAudioPanel.Visible = true;
            if (state.LiveAudioFeed.Count == 0)
            {
                _liveAudioContainer.AddChild(new ContentLabel
                {
                    Text = "[MIC LIVE] Listening for speech near focused camera...",
                    FontColorOverride = Color.FromHex("#66CCAA"),
                    HorizontalExpand = true,
                    WordWrap = false,
                    ClipText = true
                });
            }
            else
            {
                var start = Math.Max(0, state.LiveAudioFeed.Count - 4);
                for (var i = start; i < state.LiveAudioFeed.Count; i++)
                {
                    var line = state.LiveAudioFeed[i];
                    var ts = TimeSpan.FromSeconds(Math.Truncate(line.Timestamp.TotalSeconds)).ToString(@"hh\:mm\:ss");
                    var text = $"[{ts}] {line.Speaker}: \"{line.Message}\"";
                    _liveAudioContainer.AddChild(new ContentLabel
                    {
                        Text = text,
                        ToolTip = text,
                        FontColorOverride = Color.FromHex("#99FFDD"),
                        HorizontalExpand = true,
                        WordWrap = false,
                        ClipText = true
                    });
                }
            }
        }
        else
        {
            _liveAudioPanel.Visible = false;
        }

        // Witness logs
        var droppedStr = state.ActiveDroppedLogs > 0 ? $" | Evicted: {state.ActiveDroppedLogs}" : string.Empty;
        var logHdr = $"WITNESS LOGS — {state.ActiveCameraName} ({state.ActiveLogUsedBytes} / {state.ActiveLogMaxBytes} B{droppedStr})";
        _logHeaderLabel.Text = state.ActiveCamera != null ? logHdr : $"WITNESS LOGS ({state.ActiveLogUsedBytes} / {state.ActiveLogMaxBytes} B)";
        _logHeaderLabel.ToolTip = _logHeaderLabel.Text;

        _logsContainer.RemoveAllChildren();
        if (state.ActiveCamera == null)
        {
            _logsContainer.AddChild(new ContentLabel
            {
                Text = "Select a camera feed to inspect or download its witness logs.",
                FontColorOverride = Color.FromHex("#7790A0"),
                HorizontalExpand = true
            });
            return;
        }

        if (state.ActiveLogs.Count == 0)
        {
            _logsContainer.AddChild(new ContentLabel
            {
                Text = "No witnessed events stored in camera memory.",
                FontColorOverride = Color.FromHex("#8899AA"),
                HorizontalExpand = true
            });
            return;
        }

        foreach (var entry in state.ActiveLogs)
        {
            var ts = TimeSpan.FromSeconds(Math.Truncate(entry.Timestamp.TotalSeconds)).ToString(@"hh\:mm\:ss");
            var col = entry.Category switch
            {
                "COMBAT" or "WEAPON" => Color.FromHex("#FF7A7A"),
                "THROW" => Color.FromHex("#FFB366"),
                "ALERT" => Color.FromHex("#FFD166"),
                "AUDIO" => Color.FromHex("#88FFCC"),
                "SIGHT" => Color.FromHex("#77D8FF"),
                _ => Color.FromHex("#A8C4D4")
            };
            _logsContainer.AddChild(new ContentLabel
            {
                Text = $"[{ts}] [{entry.Category}] {entry.Message}",
                FontColorOverride = col,
                HorizontalExpand = true,
                WordWrap = true
            });
        }
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);

        if (_lastState == null || _orderedTiles.Count == 0)
            return;

        // Retry resolving EyeComponent for any newly subscribed camera whose PVS entity just arrived.
        var needsRetry = false;
        var visibleLiveCount = 0;
        for (var i = 0; i < _orderedTiles.Count; i++)
        {
            var tile = _orderedTiles[i];
            if (!tile.Visible)
                continue;

            if (!tile.HasLiveEye)
                needsRetry = true;
            else
                visibleLiveCount++;
        }

        if (needsRetry)
        {
            _eyeRetryCooldown -= args.DeltaSeconds;
            if (_eyeRetryCooldown <= 0f)
            {
                _eyeRetryCooldown = 0.25f;
                SyncActiveCameraFeeds(_lastState);
            }
        }
        else
        {
            _eyeRetryCooldown = 0f;
        }

        // Skip world rendering completely while the Logs tab is covering the feed grid.
        if (!_feedGrid.Visible || visibleLiveCount == 0)
            return;

        // Guarantee every visible camera renders at >= 45 FPS across all display refresh rates.
        // On ~45-60 Hz displays (DeltaSeconds >= ~0.014s), render every visible feed each frame so
        // frame-pacing never skips alternate frames down to 30 FPS; on ultra-high-refresh displays
        // (120-240 Hz), preserve the accumulator remainder so every feed still renders at >= 45 FPS.
        for (var i = 0; i < _orderedTiles.Count; i++)
        {
            var tile = _orderedTiles[i];
            if (!tile.Visible || !tile.HasLiveEye)
                continue;

            tile.TimeSinceRender += args.DeltaSeconds;
            if (args.DeltaSeconds >= 0.014f || tile.TimeSinceRender >= MaxCameraRenderInterval)
            {
                tile.TimeSinceRender = tile.TimeSinceRender >= MaxCameraRenderInterval
                    ? tile.TimeSinceRender % MaxCameraRenderInterval
                    : 0f;
                tile.Viewport.RequestRender();
            }
        }
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        NotifyParentWindowFocusState();
    }

    protected override void ExitedTree()
    {
        if (_lerpedCameraUids.Count > 0)
        {
            var eyeLerping = _entMan.System<EyeLerpingSystem>();
            foreach (var uid in _lerpedCameraUids)
            {
                if (_entMan.EntityExists(uid))
                    eyeLerping.RemoveEye(uid);
            }
            _lerpedCameraUids.Clear();
        }

        for (var cur = Parent; cur != null; cur = cur.Parent)
        {
            if (cur is ComputerDisplayWindow win)
            {
                win.SetCameraFocusForced(false);
                break;
            }
        }

        base.ExitedTree();
    }
}
