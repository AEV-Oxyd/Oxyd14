using System.Globalization;
using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Monitor;
using Content.Shared.Atmos.Piping.Unary.Components;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Air Alarm Control UI (Categorized Vents / Scrubbers / Sensors + Single Template).
/// Device card views live in <c>AtmosControlUiControl.Cards.cs</c>.
/// </summary>
public sealed partial class AtmosControlUiControl : ProgramUiControl
{
    private enum DeviceCategory : byte
    {
        Vents = 0,
        Scrubbers = 1,
        Sensors = 2
    }

    private readonly ContentBoxContainer _remoteHeaderContainer;
    private readonly ContentBoxContainer _atmosBodyContainer;
    private readonly ContentPanelContainer _remoteLockBanner;
    private readonly ContentLabel _remoteLockLabel;
    private readonly OxydDeviceNavMapControl _mapSelector;
    private readonly StyleBoxFlat _telemetryPanelStyle;
    private readonly StyleBoxFlat _alarmBadgeStyle;
    private readonly ContentLabel _alarmBadgeLabel;
    private readonly StyleBoxFlat _modeBoxStyle;
    private readonly ContentLabel _modeStatusLabel;
    private readonly StyleBoxFlat _pressureBoxStyle;
    private readonly ContentLabel _pressureStatusLabel;
    private readonly StyleBoxFlat _tempBoxStyle;
    private readonly ContentLabel _tempStatusLabel;
    private readonly ContentWrapContainer _gasRow;
    private readonly ContentLabel _statusLabel;
    private readonly Dictionary<string, ContentButton> _modeButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly ContentButton _autoModeBtn;
    private readonly ContentButton _resyncBtn;

    private readonly ContentLabel _templateSummaryLabel;
    private readonly ContentButton _applyTemplateAllBtn;
    private readonly ContentButton _clearTemplateBtn;

    private readonly ContentButton _categoryVentsBtn;
    private readonly ContentButton _categoryScrubbersBtn;
    private readonly ContentButton _categorySensorsBtn;

    private readonly ContentScrollContainer _devicesScroll;
    private readonly ContentRecyclerView _targetsRecycler;
    private readonly ContentBoxContainer _devicesContainer;
    private readonly ContentLabel _emptyCategoryLabel;

    private readonly List<ContentButton> _staticControlButtons = new();
    private readonly Dictionary<int, VentCardView> _ventCards = new();
    private readonly Dictionary<int, ScrubberCardView> _scrubberCards = new();
    private readonly Dictionary<int, SensorCardView> _sensorCards = new();

    private AtmosControlUiState? _lastState;
    private DeviceCategory _activeCategory = DeviceCategory.Vents;
    private DeviceCategory? _mountedCategory;
    private readonly List<int> _mountedAddresses = new();
    private bool _userPickedCategory;
    private bool _mapMode;
    private int? _selectedSensorAddress;
    private DeviceCategory? _pendingScrollCategory;
    private int? _pendingScrollAddress;
    private DeviceCategory? _blinkCategory;
    private int? _blinkAddress;
    private float _blinkRemainingSeconds;

    public AtmosControlUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        _mapSelector = new OxydDeviceNavMapControl("Atmos")
        {
            Visible = false,
            MinWidth = 280f,
            SizeFlagsStretchRatio = 1.0f
        };
        _mapSelector.MarkerSelected += guid =>
        {
            SendProgramMessage(new AtmosControlActionMessage(AtmosControlAction.SelectTarget, guid));
        };

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 5
        };

        _remoteHeaderContainer = new ContentBoxContainer
        {
            Name = "AtmosRemoteHeaderContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Visible = false
        };
        _targetsRecycler = new ContentRecyclerView
        {
            Name = "AtmosRemoteTargetsScroll",
            HorizontalExpand = true,
            MaxHeight = 130f,
            ItemHeight = 26f,
            Separation = 4f,
            ColumnSeparation = 4f,
            MinColumnWidth = 152f
        };
        root.AddChild(_remoteHeaderContainer);

        _atmosBodyContainer = new ContentBoxContainer
        {
            Name = "AtmosBodyContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.15f,
            SeparationOverride = 5
        };

        _telemetryPanelStyle = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#0D1824"),
            BorderColor = Color.FromHex("#1F4B66"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 8,
            ContentMarginRightOverride = 8,
            ContentMarginTopOverride = 6,
            ContentMarginBottomOverride = 6
        };
        var telemetryPanel = new ContentPanelContainer
        {
            Name = "AtmosStatusPanel",
            HorizontalExpand = true,
            PanelOverride = _telemetryPanelStyle
        };

        var statusBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        var primaryRow = new ContentWrapContainer
        {
            Name = "AtmosStatusHeaderRow",
            HorizontalSeparation = 10,
            VerticalSeparation = 4
        };

        _alarmBadgeStyle = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#103326"),
            BorderColor = Color.FromHex("#2E996B"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 7,
            ContentMarginRightOverride = 7,
            ContentMarginTopOverride = 2,
            ContentMarginBottomOverride = 2
        };
        var alarmBadge = new ContentPanelContainer
        {
            Name = "AtmosAlarmBadgePanel",
            PanelOverride = _alarmBadgeStyle
        };
        _alarmBadgeLabel = new ContentLabel
        {
            Name = "AtmosAlarmBadgeLabel",
            Text = "NORMAL",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#66EEAA")
        };
        alarmBadge.AddChild(_alarmBadgeLabel);
        primaryRow.AddChild(alarmBadge);

        _modeBoxStyle = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#102232"),
            BorderColor = Color.FromHex("#24607A"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 8,
            ContentMarginRightOverride = 8,
            ContentMarginTopOverride = 3,
            ContentMarginBottomOverride = 3
        };
        var modeBox = new ContentPanelContainer
        {
            Name = "AtmosModeStatusBox",
            PanelOverride = _modeBoxStyle
        };
        _modeStatusLabel = new ContentLabel
        {
            Name = "AtmosModeStatusLabel",
            Text = "Mode: ---",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#BFEFFF")
        };
        modeBox.AddChild(_modeStatusLabel);
        primaryRow.AddChild(modeBox);

        _pressureBoxStyle = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#102232"),
            BorderColor = Color.FromHex("#24607A"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 8,
            ContentMarginRightOverride = 8,
            ContentMarginTopOverride = 3,
            ContentMarginBottomOverride = 3
        };
        var pressureBox = new ContentPanelContainer
        {
            Name = "AtmosPressureStatusBox",
            PanelOverride = _pressureBoxStyle
        };
        _pressureStatusLabel = new ContentLabel
        {
            Name = "AtmosPressureStatusLabel",
            Text = "Pressure: -- kPa",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#E0F7FA")
        };
        pressureBox.AddChild(_pressureStatusLabel);
        primaryRow.AddChild(pressureBox);

        _tempBoxStyle = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#102232"),
            BorderColor = Color.FromHex("#24607A"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 8,
            ContentMarginRightOverride = 8,
            ContentMarginTopOverride = 3,
            ContentMarginBottomOverride = 3
        };
        var tempBox = new ContentPanelContainer
        {
            Name = "AtmosTempStatusBox",
            PanelOverride = _tempBoxStyle
        };
        _tempStatusLabel = new ContentLabel
        {
            Name = "AtmosTempStatusLabel",
            Text = "Temp: -- C",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#E0F7FA")
        };
        tempBox.AddChild(_tempStatusLabel);
        primaryRow.AddChild(tempBox);

        _gasRow = new ContentWrapContainer
        {
            Name = "AtmosGasCompositionRow",
            HorizontalSeparation = 8,
            VerticalSeparation = 2,
            Visible = false
        };

        statusBox.AddChild(primaryRow);
        statusBox.AddChild(_gasRow);
        telemetryPanel.AddChild(statusBox);
        _atmosBodyContainer.AddChild(telemetryPanel);

        var modeRow = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        void AddModeBtn(string text, string modeKey, AtmosControlAction action)
        {
            var b = new ContentButton { Text = text, Disabled = true, MinWidth = 66 };
            b.OnPressed += _ => SendProgramMessage(new AtmosControlActionMessage(action));
            _modeButtons[modeKey] = b;
            _staticControlButtons.Add(b);
            modeRow.AddChild(b);
        }

        AddModeBtn("Filtering", "Filtering", AtmosControlAction.SetModeFiltering);
        AddModeBtn("WideFilter", "WideFiltering", AtmosControlAction.SetModeWideFiltering);
        AddModeBtn("Fill", "Fill", AtmosControlAction.SetModeFill);
        AddModeBtn("Panic", "Panic", AtmosControlAction.SetModePanic);
        AddModeBtn("Off", "None", AtmosControlAction.SetModeNone);

        _autoModeBtn = new ContentButton { Text = "Auto: ON", Disabled = true, MinWidth = 76 };
        _autoModeBtn.OnPressed += _ => SendProgramMessage(new AtmosControlActionMessage(AtmosControlAction.ToggleAutoMode));
        _staticControlButtons.Add(_autoModeBtn);
        modeRow.AddChild(_autoModeBtn);
        _resyncBtn = new ContentButton { Text = "Resync Devices", Disabled = true, MinWidth = 104 };
        _resyncBtn.OnPressed += _ => SendProgramMessage(new AtmosControlActionMessage(AtmosControlAction.ResyncDevices));
        _staticControlButtons.Add(_resyncBtn);
        modeRow.AddChild(_resyncBtn);
        _atmosBodyContainer.AddChild(modeRow);

        var templatePanel = new ContentPanelContainer
        {
            Name = "AtmosTemplatePanel",
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0B1622"),
                BorderColor = Color.FromHex("#1A3F57"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };

        var tplRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            MinHeight = 26f,
            SeparationOverride = 6
        };

        _templateSummaryLabel = new ContentLabel
        {
            Name = "AtmosTemplateSummaryLabel",
            Text = "Template: None",
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#7FA2B5")
        };
        tplRow.AddChild(_templateSummaryLabel);

        _applyTemplateAllBtn = new ContentButton
        {
            Name = "AtmosApplyTemplateAllButton",
            Text = "Apply All",
            MinWidth = 96,
            Visible = false,
            Disabled = true
        };
        _applyTemplateAllBtn.OnPressed += _ =>
        {
            var activeTpl = GetActiveTemplate();
            if (activeTpl != null)
            {
                ClearAllLocalHolds();
                SendProgramMessage(new AtmosApplyTemplateMessage(activeTpl.Name, activeTpl.Kind, null, applyToAll: true));
            }
        };
        tplRow.AddChild(_applyTemplateAllBtn);

        _clearTemplateBtn = new ContentButton
        {
            Name = "AtmosDeleteTemplateButton",
            Text = "Clear",
            MinWidth = 52,
            Visible = false,
            Disabled = true
        };
        _clearTemplateBtn.OnPressed += _ =>
        {
            var activeTpl = GetActiveTemplate();
            if (activeTpl != null)
                SendProgramMessage(new AtmosDeleteTemplateMessage(activeTpl.Name, activeTpl.Kind));
        };
        tplRow.AddChild(_clearTemplateBtn);

        templatePanel.AddChild(tplRow);
        _atmosBodyContainer.AddChild(templatePanel);

        var categoryRow = new ContentWrapContainer
        {
            Name = "AtmosCategoryRow",
            HorizontalSeparation = 4,
            VerticalSeparation = 4
        };
        ContentButton MakeCategoryBtn(string name, string text, DeviceCategory category)
        {
            var btn = new ContentButton { Name = name, Text = text, Disabled = true, MinWidth = 92 };
            btn.OnPressed += _ =>
            {
                _userPickedCategory = true;
                if (_activeCategory != category)
                {
                    FlushAllPendingEdits();
                    _activeCategory = category;
                    SyncDevicesView();
                }
            };
            _staticControlButtons.Add(btn);
            categoryRow.AddChild(btn);
            return btn;
        }

        _categoryVentsBtn = MakeCategoryBtn("AtmosCategoryVentsButton", "Vents (0)", DeviceCategory.Vents);
        _categoryScrubbersBtn = MakeCategoryBtn("AtmosCategoryScrubbersButton", "Scrubbers (0)", DeviceCategory.Scrubbers);
        _categorySensorsBtn = MakeCategoryBtn("AtmosCategorySensorsButton", "Sensors (0)", DeviceCategory.Sensors);
        _atmosBodyContainer.AddChild(categoryRow);

        _statusLabel = new ContentLabel
        {
            Text = "",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88CCCC"),
            Visible = false
        };
        _atmosBodyContainer.AddChild(_statusLabel);

        _devicesScroll = new ContentScrollContainer
        {
            Name = "AtmosDevicesScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            MinHeight = 200f,
            AlwaysShowBackground = true
        };
        _devicesContainer = new ContentBoxContainer
        {
            Name = "AtmosDevicesContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _emptyCategoryLabel = new ContentLabel
        {
            Text = "No linked devices.",
            FontColorOverride = Color.FromHex("#8899AA"),
            HorizontalExpand = true
        };
        _devicesScroll.AddChild(_devicesContainer);
        _atmosBodyContainer.AddChild(_devicesScroll);

        _remoteLockBanner = new ContentPanelContainer
        {
            Name = "AtmosLockBanner",
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.15f,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1520"),
                BorderColor = Color.FromHex("#7A5A1E"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 16,
                ContentMarginRightOverride = 16,
                ContentMarginTopOverride = 16,
                ContentMarginBottomOverride = 16
            }
        };
        _remoteLockLabel = new ContentLabel
        {
            Name = "AtmosLockBannerLabel",
            Text = "ACCESS LOCKED — Authorization required.",
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            TextAlignment = HAlignment.Center,
            HorizontalExpand = true,
            VerticalExpand = true,
            FontColorOverride = Color.FromHex("#FFD166")
        };
        _remoteLockBanner.AddChild(_remoteLockLabel);

        var atmosWorkspace = new ContentBoxContainer
        {
            Name = "AtmosSplitWorkspace",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };
        atmosWorkspace.AddChild(_mapSelector);
        atmosWorkspace.AddChild(_atmosBodyContainer);
        atmosWorkspace.AddChild(_remoteLockBanner);
        root.AddChild(atmosWorkspace);
        AddChild(root);
    }

    protected override void FrameUpdate(Robust.Shared.Timing.FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (_pendingScrollCategory == _activeCategory &&
            _pendingScrollAddress is { } targetAddr &&
            TryGetCardRoot(_activeCategory, targetAddr, out var targetRoot) &&
            targetRoot.Parent == _devicesContainer &&
            targetRoot.Height > 0f &&
            _devicesContainer.Height > 0f)
        {
            var idx = _mountedAddresses.IndexOf(targetAddr);
            if (idx == 0 || targetRoot.Position.Y > 0f)
            {
                _devicesScroll.ScrollOffsetY = targetRoot.Position.Y;
                _pendingScrollCategory = null;
                _pendingScrollAddress = null;
            }
        }

        if (_blinkRemainingSeconds > 0f)
        {
            _blinkRemainingSeconds = MathF.Max(0f, _blinkRemainingSeconds - args.DeltaSeconds);
            var elapsed = 0.90f - _blinkRemainingSeconds;
            var yellow = _blinkRemainingSeconds > 0f && (elapsed < 0.22f || (elapsed >= 0.42f && elapsed < 0.68f));
            ApplyCardBlink(yellow);
            if (_blinkRemainingSeconds <= 0f)
            {
                _blinkCategory = null;
                _blinkAddress = null;
            }
        }
    }

    private bool TryGetCardRoot(DeviceCategory category, int addressId, out ContentPanelContainer root)
    {
        switch (category)
        {
            case DeviceCategory.Sensors when _sensorCards.TryGetValue(addressId, out var sensor):
                root = sensor.Root;
                return true;
            case DeviceCategory.Vents when _ventCards.TryGetValue(addressId, out var vent):
                root = vent.Root;
                return true;
            case DeviceCategory.Scrubbers when _scrubberCards.TryGetValue(addressId, out var scrubber):
                root = scrubber.Root;
                return true;
            default:
                root = null!;
                return false;
        }
    }

    private void ApplyCardBlink(bool yellow)
    {
        if (_blinkAddress is not { } addr)
            return;

        if (_blinkCategory == DeviceCategory.Vents && _ventCards.TryGetValue(addr, out var vent))
            vent.SetBlinkHighlight(yellow);
        else if (_blinkCategory == DeviceCategory.Scrubbers && _scrubberCards.TryGetValue(addr, out var scrubber))
            scrubber.SetBlinkHighlight(yellow);
        else if (_blinkCategory == DeviceCategory.Sensors && _sensorCards.TryGetValue(addr, out var sensor))
            sensor.SetBlinkHighlight(yellow);
    }

    protected override void ExitedTree()
    {
        FlushAllPendingEdits();
        base.ExitedTree();
    }

    private AtmosTemplateEntryDto? GetActiveTemplate()
    {
        return _lastState != null && _lastState.Templates.Count > 0
            ? _lastState.Templates[0]
            : null;
    }

    private void ClearAllLocalHolds()
    {
        foreach (var v in _ventCards.Values)
            v.ClearLocalHolds();
        foreach (var s in _scrubberCards.Values)
            s.ClearLocalHolds();
        foreach (var sens in _sensorCards.Values)
            sens.ClearLocalHolds();
    }

    private void FlushAllPendingEdits()
    {
        foreach (var v in _ventCards.Values)
            v.FlushPending();
        foreach (var s in _scrubberCards.Values)
            s.FlushPending();
        foreach (var sens in _sensorCards.Values)
            sens.FlushPending();
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not AtmosControlUiState state)
            return;

        _lastState = state;

        _remoteHeaderContainer.RemoveAllChildren();
        if (state.IsRemoteConsole)
        {
            _remoteHeaderContainer.Visible = true;
            BuildRemoteAtmosHeader(state);
        }
        else
        {
            _mapMode = false;
            _remoteHeaderContainer.Visible = false;
        }

        var showRemoteLock = state.IsRemoteConsole && !state.IsTargetAuthorized;
        _atmosBodyContainer.Visible = !showRemoteLock;
        _remoteLockBanner.Visible = showRemoteLock;
        _mapSelector.Visible = state.IsRemoteConsole && _mapMode;

        if (showRemoteLock)
        {
            var selTarget = state.AvailableTargets.FirstOrDefault(t =>
                string.Equals(t.TargetGuid, state.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase));
            var targetName = selTarget != null && !string.IsNullOrWhiteSpace(selTarget.AreaName)
                ? selTarget.AreaName
                : null;
            var targetGuidSuffix = !string.IsNullOrWhiteSpace(state.SelectedTargetGuid)
                ? $" [{state.SelectedTargetGuid}]"
                : string.Empty;
            _remoteLockLabel.Text = targetName != null
                ? $"ACCESS LOCKED — {targetName}{targetGuidSuffix}\n\nAuthorization required."
                : string.IsNullOrWhiteSpace(state.StatusMessage)
                    ? "ACCESS LOCKED — Authorization required."
                    : state.StatusMessage;
            return;
        }

        UpdateStatusHeader(state);

        foreach (var (modeKey, btn) in _modeButtons)
            btn.Pressed = string.Equals(state.CurrentMode, modeKey, StringComparison.OrdinalIgnoreCase);

        _autoModeBtn.Text = state.AutoMode ? "Auto: ON" : "Auto: OFF";
        _autoModeBtn.Pressed = state.AutoMode;

        _categoryVentsBtn.Text = $"Vents ({state.Vents.Count})";
        _categoryScrubbersBtn.Text = $"Scrubbers ({state.Scrubbers.Count})";
        _categorySensorsBtn.Text = $"Sensors ({state.Sensors.Count})";

        if (!_userPickedCategory && GetCategoryCount(state, _activeCategory) == 0)
        {
            if (state.Vents.Count > 0)
                _activeCategory = DeviceCategory.Vents;
            else if (state.Scrubbers.Count > 0)
                _activeCategory = DeviceCategory.Scrubbers;
            else if (state.Sensors.Count > 0)
                _activeCategory = DeviceCategory.Sensors;
        }

        var showStatus = (state.IsRemoteConsole || !state.Locked) && !string.IsNullOrWhiteSpace(state.StatusMessage);
        _statusLabel.Text = showStatus ? state.StatusMessage : string.Empty;
        _statusLabel.Visible = false;

        foreach (var btn in _staticControlButtons)
            btn.Disabled = state.Locked;

        UpdateTemplateBar(state);
        SyncDevicesView();
    }

    private void BuildRemoteAtmosHeader(AtmosControlUiState state)
    {
        var topBar = new ContentBoxContainer
        {
            Name = "AtmosViewModeRow",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        var curTarget = state.AvailableTargets.FirstOrDefault(t =>
            string.Equals(t.TargetGuid, state.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase));
        var curLabel = curTarget != null && !string.IsNullOrWhiteSpace(curTarget.AreaName)
            ? curTarget.AreaName
            : "Air Alarm";
        var guidText = !string.IsNullOrWhiteSpace(state.SelectedTargetGuid)
            ? $"{curLabel} [{state.SelectedTargetGuid}]"
            : curLabel;
        topBar.AddChild(new Robust.Client.UserInterface.Control { HorizontalExpand = true });

        if (!state.HasGpsService && _mapMode)
            _mapMode = false;

        var listModeBtn = new ContentButton
        {
            Name = "AtmosListModeButton",
            Text = "List Mode",
            Pressed = !_mapMode,
            MinWidth = 78,
            MinHeight = 24
        };
        listModeBtn.OnPressed += _ =>
        {
            if (_mapMode && _lastState != null)
            {
                _mapMode = false;
                UpdateProgramState(_lastState);
            }
        };
        var mapModeBtn = new ContentButton
        {
            Name = "AtmosViewModeToggleButton",
            Text = "Map Mode",
            Pressed = _mapMode,
            Disabled = !state.HasGpsService,
            ToolTip = state.HasGpsService
                ? "View air alarms on station map"
                : "GPS service unavailable — requires an operational GPS server",
            MinWidth = 78,
            MinHeight = 24
        };
        mapModeBtn.OnPressed += _ =>
        {
            if (!_mapMode && _lastState != null)
            {
                _mapMode = true;
                UpdateProgramState(_lastState);
            }
        };
        topBar.AddChild(listModeBtn);
        topBar.AddChild(mapModeBtn);
        _remoteHeaderContainer.AddChild(topBar);

        if (_mapMode)
        {
            var markers = new List<DeviceNavMapMarker>(state.AvailableTargets.Count);
            foreach (var t in state.AvailableTargets)
            {
                if (t.DeviceEntity is not { } devNet)
                    continue;

                var isSel = string.Equals(t.TargetGuid, state.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase);
                var isDanger = t.IsAuthorized && !string.Equals(t.AlarmLevel, "Normal", StringComparison.OrdinalIgnoreCase);
                var color = isSel
                    ? Color.FromHex("#00FFCC")
                    : isDanger
                        ? Color.FromHex("#FF5555")
                        : !t.IsAuthorized
                            ? Color.FromHex("#FFD166")
                            : Color.FromHex("#44E088");
                var markerLabel = !string.IsNullOrWhiteSpace(t.TargetGuid)
                    ? $"{t.AreaName} [{t.TargetGuid}]"
                    : t.AreaName;
                markers.Add(new DeviceNavMapMarker(
                    devNet,
                    t.TargetGuid,
                    markerLabel,
                    t.GridEntity,
                    t.LocalPosition,
                    color,
                    Selected: isSel,
                    Active: true,
                    Blinks: isDanger));
            }

            _mapSelector.SetMarkers(markers, $"Selected Alarm: {guidText}");
        }
        else
        {
            _targetsRecycler.SetItems(state.AvailableTargets.Count, (idx, _) =>
            {
                var t = state.AvailableTargets[idx];
                var guidCopy = t.TargetGuid;
                var isSel = string.Equals(t.TargetGuid, state.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase);
                var btn = new ContentButton
                {
                    Name = $"AtmosTargetBtn_{guidCopy}",
                    Text = !string.IsNullOrWhiteSpace(guidCopy) ? $"{t.AreaName} [{guidCopy}]" : t.AreaName,
                    ToolTip = $"{t.AreaName} — GUID: {guidCopy} ({(t.IsAuthorized ? "Authorized" : "Locked")})",
                    Pressed = isSel,
                    MinWidth = 148
                };
                btn.Label.ClipText = true;
                btn.OnPressed += _ => SendProgramMessage(new AtmosControlActionMessage(AtmosControlAction.SelectTarget, guidCopy));
                return btn;
            });
            _remoteHeaderContainer.AddChild(_targetsRecycler);
        }
    }

    private void UpdateStatusHeader(AtmosControlUiState state)
    {
        var levelUpper = string.IsNullOrWhiteSpace(state.AlarmLevel)
            ? "NORMAL"
            : state.AlarmLevel.ToUpperInvariant();
        _alarmBadgeLabel.Text = levelUpper;

        if (levelUpper.Contains("DANGER", StringComparison.Ordinal))
        {
            _telemetryPanelStyle.BorderColor = Color.FromHex("#9C2F2F");
            _alarmBadgeStyle.BackgroundColor = Color.FromHex("#3D1216");
            _alarmBadgeStyle.BorderColor = Color.FromHex("#CC4444");
            _alarmBadgeLabel.FontColorOverride = Color.FromHex("#FF7A7A");
        }
        else if (levelUpper.Contains("WARN", StringComparison.Ordinal))
        {
            _telemetryPanelStyle.BorderColor = Color.FromHex("#9A7422");
            _alarmBadgeStyle.BackgroundColor = Color.FromHex("#382B0E");
            _alarmBadgeStyle.BorderColor = Color.FromHex("#CCA033");
            _alarmBadgeLabel.FontColorOverride = Color.FromHex("#FFD166");
        }
        else
        {
            _telemetryPanelStyle.BorderColor = Color.FromHex("#1F4B66");
            _alarmBadgeStyle.BackgroundColor = Color.FromHex("#103326");
            _alarmBadgeStyle.BorderColor = Color.FromHex("#2E996B");
            _alarmBadgeLabel.FontColorOverride = Color.FromHex("#66EEAA");
        }

        _modeStatusLabel.Text = $"Mode: {state.CurrentMode}";
        if (string.Equals(state.CurrentMode, "Panic", StringComparison.OrdinalIgnoreCase))
        {
            _modeBoxStyle.BackgroundColor = Color.FromHex("#3D1216");
            _modeBoxStyle.BorderColor = Color.FromHex("#CC4444");
            _modeStatusLabel.FontColorOverride = Color.FromHex("#FF7A7A");
        }
        else if (string.Equals(state.CurrentMode, "None", StringComparison.OrdinalIgnoreCase))
        {
            _modeBoxStyle.BackgroundColor = Color.FromHex("#382B0E");
            _modeBoxStyle.BorderColor = Color.FromHex("#CCA033");
            _modeStatusLabel.FontColorOverride = Color.FromHex("#FFD166");
        }
        else
        {
            _modeBoxStyle.BackgroundColor = Color.FromHex("#102836");
            _modeBoxStyle.BorderColor = Color.FromHex("#2E88A6");
            _modeStatusLabel.FontColorOverride = Color.FromHex("#66E6FF");
        }

        var hasSensorReadings = state.SensorCount > 0 || state.Sensors.Count > 0;
        _pressureStatusLabel.Text = hasSensorReadings
            ? $"Pressure: {state.PressureKpa.ToString("0.0", CultureInfo.InvariantCulture)} kPa"
            : "Pressure: -- kPa";
        var pressureSeverity = hasSensorReadings
            ? EvaluateThresholdSeverity(state.PressureKpa, state.Sensors.Select(s => s.PressureThreshold))
            : AtmosAlarmType.Normal;
        ApplyTelemetryBoxStyle(_pressureBoxStyle, _pressureStatusLabel, pressureSeverity, hasSensorReadings);

        var tempValid = hasSensorReadings && state.TemperatureCelsius > -272.5f;
        _tempStatusLabel.Text = tempValid
            ? $"Temp: {state.TemperatureCelsius.ToString("0.0", CultureInfo.InvariantCulture)} C"
            : "Temp: -- C";
        var tempSeverity = tempValid
            ? EvaluateThresholdSeverity(state.TemperatureCelsius + 273.15f, state.Sensors.Select(s => s.TemperatureThreshold))
            : AtmosAlarmType.Normal;
        ApplyTelemetryBoxStyle(_tempBoxStyle, _tempStatusLabel, tempSeverity, tempValid);

        _gasRow.RemoveAllChildren();
        var totalMoles = 0f;
        var gasTotals = new Dictionary<Gas, float>();
        foreach (var sens in state.Sensors)
        {
            totalMoles += MathF.Max(0f, sens.TotalMoles);
            foreach (var (gas, moles) in sens.Gases)
            {
                if (moles <= 0f)
                    continue;
                gasTotals[gas] = gasTotals.TryGetValue(gas, out var prev) ? prev + moles : moles;
            }
        }

        var shownAnyGas = false;
        if (totalMoles > 0.001f)
        {
            foreach (var gas in Enum.GetValues<Gas>())
            {
                if (!gasTotals.TryGetValue(gas, out var moles))
                    continue;

                var pct = (moles / totalMoles) * 100f;
                if (pct < 0.1f)
                    continue;

                shownAnyGas = true;
                var gasColor = gas switch
                {
                    Gas.Oxygen => Color.FromHex("#77E6FF"),
                    Gas.Nitrogen => Color.FromHex("#A8C4D4"),
                    Gas.WaterVapor => Color.FromHex("#99D6EA"),
                    Gas.CarbonDioxide => Color.FromHex("#FFD166"),
                    Gas.Plasma or Gas.Tritium or Gas.Ammonia or Gas.Frezon => Color.FromHex("#FF7A7A"),
                    Gas.NitrousOxide => Color.FromHex("#FFAA66"),
                    _ => Color.FromHex("#CFEAF5")
                };

                var gasPill = new ContentPanelContainer
                {
                    PanelOverride = new StyleBoxFlat
                    {
                        BackgroundColor = Color.FromHex("#112130"),
                        BorderColor = gasColor.WithAlpha(0.45f),
                        BorderThickness = new Thickness(1),
                        ContentMarginLeftOverride = 6,
                        ContentMarginRightOverride = 6,
                        ContentMarginTopOverride = 1,
                        ContentMarginBottomOverride = 1
                    }
                };
                gasPill.AddChild(new ContentLabel
                {
                    Text = $"{FormatGasShort(gas)} {pct.ToString("0.0", CultureInfo.InvariantCulture)}%",
                    WordWrap = false,
                    FontColorOverride = gasColor
                });
                _gasRow.AddChild(gasPill);
            }
        }

        _gasRow.Visible = shownAnyGas;
    }

    private static int GetCategoryCount(AtmosControlUiState state, DeviceCategory category) => category switch
    {
        DeviceCategory.Vents => state.Vents.Count,
        DeviceCategory.Scrubbers => state.Scrubbers.Count,
        _ => state.Sensors.Count
    };

    private void UpdateTemplateBar(AtmosControlUiState state)
    {
        var locked = state.Locked;
        _applyTemplateAllBtn.Disabled = locked;
        _clearTemplateBtn.Disabled = locked;

        var tpl = GetActiveTemplate();
        if (tpl == null)
        {
            _templateSummaryLabel.Text = "Template: None";
            _templateSummaryLabel.FontColorOverride = Color.FromHex("#7FA2B5");
            _applyTemplateAllBtn.Visible = false;
            _clearTemplateBtn.Visible = false;
            return;
        }

        var summary = FormatTemplateSummary(tpl);
        _templateSummaryLabel.Text = $"Template: {summary}";
        _templateSummaryLabel.FontColorOverride = Color.FromHex("#88EEFF");
        _applyTemplateAllBtn.Text = tpl.Kind switch
        {
            AtmosTemplateKind.Vent => "Apply All Vents",
            AtmosTemplateKind.Scrubber => "Apply All Scrubbers",
            _ => "Apply All Sensors"
        };
        _applyTemplateAllBtn.Visible = true;
        _clearTemplateBtn.Visible = true;
    }

    private static string FormatTemplateSummary(AtmosTemplateEntryDto tpl)
    {
        switch (tpl.Kind)
        {
            case AtmosTemplateKind.Vent when tpl.Vent is { } v:
                var vState = v.Enabled ? "ON" : "OFF";
                var vDir = v.PumpDirection == VentPumpDirection.Releasing ? "Rel" : "Siph";
                return $"[VENT] {vState} | {vDir} | Ext {v.ExternalPressureBound.ToString("0.#", CultureInfo.InvariantCulture)} kPa | Int {v.InternalPressureBound.ToString("0.#", CultureInfo.InvariantCulture)} kPa";

            case AtmosTemplateKind.Scrubber when tpl.Scrubber is { } s:
                var sState = s.Enabled ? "ON" : "OFF";
                var sDir = s.PumpDirection == ScrubberPumpDirection.Scrubbing ? "Scrub" : "Siph";
                return $"[SCRUBBER] {sState} | {sDir} | {s.VolumeRate.ToString("0", CultureInfo.InvariantCulture)} L/s | {s.FilterGases.Count} gases";

            default:
                return "[SENSOR] Pressure, Temp & Gas Thresholds";
        }
    }

    private void SyncDevicesView()
    {
        if (_lastState == null)
            return;

        _categoryVentsBtn.Pressed = _activeCategory == DeviceCategory.Vents;
        _categoryScrubbersBtn.Pressed = _activeCategory == DeviceCategory.Scrubbers;
        _categorySensorsBtn.Pressed = _activeCategory == DeviceCategory.Sensors;

        var locked = _lastState.Locked;
        var activeTpl = GetActiveTemplate();

        switch (_activeCategory)
        {
            case DeviceCategory.Vents:
                SyncVentCards(_lastState.Vents, locked, activeTpl);
                break;

            case DeviceCategory.Scrubbers:
                SyncScrubberCards(_lastState.Scrubbers, locked, activeTpl);
                break;

            default:
                SyncSensorCards(_lastState.Sensors, locked, activeTpl);
                break;
        }
    }

    private bool NeedsContainerRemount(DeviceCategory category, List<int> desiredAddresses)
    {
        if (_mountedCategory != category || _mountedAddresses.Count != desiredAddresses.Count)
            return true;

        for (var i = 0; i < desiredAddresses.Count; i++)
        {
            if (_mountedAddresses[i] != desiredAddresses[i])
                return true;
        }

        return _devicesContainer.ChildCount == 0;
    }

    private void SyncVentCards(List<AtmosVentEntryDto> vents, bool locked, AtmosTemplateEntryDto? activeTpl)
    {
        var desired = new List<int>(vents.Count);
        for (var i = 0; i < vents.Count; i++)
            desired.Add(vents[i].AddressId);

        var needsRemount = NeedsContainerRemount(DeviceCategory.Vents, desired);

        var liveSet = new HashSet<int>(desired);
        foreach (var staleKey in _ventCards.Keys.Where(k => !liveSet.Contains(k)).ToList())
            _ventCards.Remove(staleKey);

        foreach (var vent in vents)
        {
            if (!_ventCards.TryGetValue(vent.AddressId, out var card))
            {
                card = new VentCardView(vent, SendProgramMessage, NavigateToSensorSettings);
                _ventCards[vent.AddressId] = card;
                needsRemount = true;
            }
            card.UpdateFromServer(vent, locked, activeTpl);
        }

        if (!needsRemount)
            return;

        _devicesContainer.RemoveAllChildren();
        _mountedCategory = DeviceCategory.Vents;
        _mountedAddresses.Clear();
        _mountedAddresses.AddRange(desired);

        if (vents.Count == 0)
        {
            _emptyCategoryLabel.Text = "No linked vents.";
            _devicesContainer.AddChild(_emptyCategoryLabel);
            return;
        }

        foreach (var addr in desired)
            _devicesContainer.AddChild(_ventCards[addr].Root);
    }

    private void SyncScrubberCards(List<AtmosScrubberEntryDto> scrubbers, bool locked, AtmosTemplateEntryDto? activeTpl)
    {
        var desired = new List<int>(scrubbers.Count);
        for (var i = 0; i < scrubbers.Count; i++)
            desired.Add(scrubbers[i].AddressId);

        var needsRemount = NeedsContainerRemount(DeviceCategory.Scrubbers, desired);

        var liveSet = new HashSet<int>(desired);
        foreach (var staleKey in _scrubberCards.Keys.Where(k => !liveSet.Contains(k)).ToList())
            _scrubberCards.Remove(staleKey);

        foreach (var scrubber in scrubbers)
        {
            if (!_scrubberCards.TryGetValue(scrubber.AddressId, out var card))
            {
                card = new ScrubberCardView(scrubber, SendProgramMessage, NavigateToSensorSettings);
                _scrubberCards[scrubber.AddressId] = card;
                needsRemount = true;
            }
            card.UpdateFromServer(scrubber, locked, activeTpl);
        }

        if (!needsRemount)
            return;

        _devicesContainer.RemoveAllChildren();
        _mountedCategory = DeviceCategory.Scrubbers;
        _mountedAddresses.Clear();
        _mountedAddresses.AddRange(desired);

        if (scrubbers.Count == 0)
        {
            _emptyCategoryLabel.Text = "No linked scrubbers.";
            _devicesContainer.AddChild(_emptyCategoryLabel);
            return;
        }

        foreach (var addr in desired)
            _devicesContainer.AddChild(_scrubberCards[addr].Root);
    }

    private void SyncSensorCards(List<AtmosSensorEntryDto> sensors, bool locked, AtmosTemplateEntryDto? activeTpl)
    {
        var desired = new List<int>(sensors.Count);
        for (var i = 0; i < sensors.Count; i++)
            desired.Add(sensors[i].AddressId);

        var needsRemount = NeedsContainerRemount(DeviceCategory.Sensors, desired);

        var liveSet = new HashSet<int>(desired);
        foreach (var staleKey in _sensorCards.Keys.Where(k => !liveSet.Contains(k)).ToList())
            _sensorCards.Remove(staleKey);

        var hasVent = _lastState != null && _lastState.Vents.Count > 0;
        var hasScrubber = _lastState != null && _lastState.Scrubbers.Count > 0;
        foreach (var sensor in sensors)
        {
            if (!_sensorCards.TryGetValue(sensor.AddressId, out var card))
            {
                card = new SensorCardView(sensor, SendProgramMessage, NavigateToVent, NavigateToScrubber);
                _sensorCards[sensor.AddressId] = card;
                needsRemount = true;
            }
            card.UpdateFromServer(sensor, locked, activeTpl, hasVent, hasScrubber);
        }

        if (!needsRemount)
            return;

        _devicesContainer.RemoveAllChildren();
        _mountedCategory = DeviceCategory.Sensors;
        _mountedAddresses.Clear();
        _mountedAddresses.AddRange(desired);

        if (sensors.Count == 0)
        {
            _emptyCategoryLabel.Text = "No linked air sensors.";
            _devicesContainer.AddChild(_emptyCategoryLabel);
            return;
        }

        foreach (var addr in desired)
            _devicesContainer.AddChild(_sensorCards[addr].Root);
    }

    private void NavigateToSensorSettings(int addressId, string displayAddress)
    {
        if (_lastState == null || _lastState.Sensors.Count == 0)
            return;

        var target = _lastState.Sensors.FirstOrDefault(s => s.AddressId == addressId)
                     ?? _lastState.Sensors.FirstOrDefault(s => string.Equals(s.DisplayAddress, displayAddress, StringComparison.OrdinalIgnoreCase))
                     ?? _lastState.Sensors[0];

        FlushAllPendingEdits();
        ApplyCardBlink(false);
        _userPickedCategory = true;
        _activeCategory = DeviceCategory.Sensors;
        _selectedSensorAddress = target.AddressId;
        _pendingScrollCategory = DeviceCategory.Sensors;
        _pendingScrollAddress = target.AddressId;
        _blinkCategory = DeviceCategory.Sensors;
        _blinkAddress = target.AddressId;
        _blinkRemainingSeconds = 0.90f;
        SyncDevicesView();
        ApplyCardBlink(true);
    }

    private void NavigateToVent(int addressId, string displayAddress)
    {
        if (_lastState == null || _lastState.Vents.Count == 0)
            return;

        var target = _lastState.Vents.FirstOrDefault(v => v.AddressId == addressId)
                     ?? _lastState.Vents.FirstOrDefault(v => string.Equals(v.DisplayAddress, displayAddress, StringComparison.OrdinalIgnoreCase))
                     ?? _lastState.Vents[0];

        FlushAllPendingEdits();
        ApplyCardBlink(false);
        _userPickedCategory = true;
        _activeCategory = DeviceCategory.Vents;
        _pendingScrollCategory = DeviceCategory.Vents;
        _pendingScrollAddress = target.AddressId;
        _blinkCategory = DeviceCategory.Vents;
        _blinkAddress = target.AddressId;
        _blinkRemainingSeconds = 0.90f;
        SyncDevicesView();
        ApplyCardBlink(true);
    }

    private void NavigateToScrubber(int addressId, string displayAddress)
    {
        if (_lastState == null || _lastState.Scrubbers.Count == 0)
            return;

        var target = _lastState.Scrubbers.FirstOrDefault(s => s.AddressId == addressId)
                     ?? _lastState.Scrubbers.FirstOrDefault(s => string.Equals(s.DisplayAddress, displayAddress, StringComparison.OrdinalIgnoreCase))
                     ?? _lastState.Scrubbers[0];

        FlushAllPendingEdits();
        ApplyCardBlink(false);
        _userPickedCategory = true;
        _activeCategory = DeviceCategory.Scrubbers;
        _pendingScrollCategory = DeviceCategory.Scrubbers;
        _pendingScrollAddress = target.AddressId;
        _blinkCategory = DeviceCategory.Scrubbers;
        _blinkAddress = target.AddressId;
        _blinkRemainingSeconds = 0.90f;
        SyncDevicesView();
        ApplyCardBlink(true);
    }

    private static Content.Shared.Atmos.Monitor.AtmosAlarmType EvaluateThresholdSeverity(
        float value,
        IEnumerable<AtmosThresholdDto> thresholds)
    {
        var worst = Content.Shared.Atmos.Monitor.AtmosAlarmType.Normal;
        foreach (var t in thresholds)
        {
            if (t.Ignore)
                continue;

            if ((t.LowerDangerEnabled && value <= t.LowerDanger) ||
                (t.UpperDangerEnabled && value >= t.UpperDanger))
            {
                return Content.Shared.Atmos.Monitor.AtmosAlarmType.Danger;
            }

            if ((t.LowerWarningEnabled && value <= t.LowerWarning) ||
                (t.UpperWarningEnabled && value >= t.UpperWarning))
            {
                worst = Content.Shared.Atmos.Monitor.AtmosAlarmType.Warning;
            }
        }

        return worst;
    }

    private static void ApplyTelemetryBoxStyle(
        StyleBoxFlat style,
        ContentLabel label,
        Content.Shared.Atmos.Monitor.AtmosAlarmType severity,
        bool hasReading)
    {
        if (!hasReading)
        {
            style.BackgroundColor = Color.FromHex("#101D2A");
            style.BorderColor = Color.FromHex("#244864");
            label.FontColorOverride = OxydComputerTheme.TextSecondary;
            return;
        }

        switch (severity)
        {
            case Content.Shared.Atmos.Monitor.AtmosAlarmType.Danger:
                style.BackgroundColor = Color.FromHex("#3D1216");
                style.BorderColor = Color.FromHex("#CC4444");
                label.FontColorOverride = Color.FromHex("#FF7A7A");
                break;
            case Content.Shared.Atmos.Monitor.AtmosAlarmType.Warning:
                style.BackgroundColor = Color.FromHex("#382B0E");
                style.BorderColor = Color.FromHex("#CCA033");
                label.FontColorOverride = Color.FromHex("#FFD166");
                break;
            default:
                style.BackgroundColor = Color.FromHex("#103326");
                style.BorderColor = Color.FromHex("#2E996B");
                label.FontColorOverride = Color.FromHex("#66EEAA");
                break;
        }
    }

    private static ContentPanelContainer CreateDeviceCard(string name, Color bg, Color border)
    {
        return new ContentPanelContainer
        {
            Name = name,
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = bg,
                BorderColor = border,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };
    }

    private static string FormatGasShort(Gas gas) => gas switch
    {
        Gas.Oxygen => "O2",
        Gas.Nitrogen => "N2",
        Gas.CarbonDioxide => "CO2",
        Gas.Plasma => "Plasma",
        Gas.Tritium => "Trit",
        Gas.WaterVapor => "H2O",
        Gas.Ammonia => "NH3",
        Gas.NitrousOxide => "N2O",
        Gas.Frezon => "Frezon",
        _ => gas.ToString()
    };
}
