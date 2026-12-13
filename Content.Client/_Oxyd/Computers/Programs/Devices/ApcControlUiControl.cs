using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// APC Control UI (local embedded controller &amp; remote power monitoring console).
/// </summary>
public sealed class ApcControlUiControl : ProgramUiControl
{
    private readonly ContentBoxContainer _remoteHeaderContainer;
    private readonly ContentScrollContainer _bodyScroll;
    private readonly OxydDeviceNavMapControl _mapSelector;
    private readonly ContentLabel _telemetryLabel;
    private readonly ContentLabel _statusLabel;
    private readonly List<ContentButton> _controlButtons = new();
    private ApcControlUiState? _lastState;
    private bool _mapMode;

    public ApcControlUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        _mapSelector = new OxydDeviceNavMapControl("Apc")
        {
            Visible = false,
            MinWidth = 280f,
            SizeFlagsStretchRatio = 1.0f
        };
        _mapSelector.MarkerSelected += guid =>
        {
            SendProgramMessage(new ApcControlActionMessage(ApcControlAction.SelectTarget, guid));
        };

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6
        };

        _remoteHeaderContainer = new ContentBoxContainer
        {
            Name = "ApcRemoteHeaderContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Visible = false
        };
        root.AddChild(_remoteHeaderContainer);

        _bodyScroll = new ContentScrollContainer
        {
            Name = "ApcBodyScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f
        };
        var bodyBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        var telemetryPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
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

        _telemetryLabel = new ContentLabel
        {
            Text = "Waiting for telemetry...",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#E0F7FA")
        };
        telemetryPanel.AddChild(_telemetryLabel);

        _statusLabel = new ContentLabel
        {
            Text = "",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88CCCC"),
            Visible = false
        };

        var btnRow = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        void AddBtn(string text, ApcControlAction action)
        {
            var b = new ContentButton { Name = "ApcToggleBreakerButton", Text = text, Disabled = true };
            b.OnPressed += _ => SendProgramMessage(new ApcControlActionMessage(action));
            _controlButtons.Add(b);
            btnRow.AddChild(b);
        }

        AddBtn("Toggle Breaker", ApcControlAction.ToggleBreaker);

        bodyBox.AddChild(telemetryPanel);
        bodyBox.AddChild(btnRow);
        bodyBox.AddChild(_statusLabel);
        _bodyScroll.AddChild(bodyBox);

        var apcWorkspace = new ContentBoxContainer
        {
            Name = "ApcSplitWorkspace",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };
        apcWorkspace.AddChild(_mapSelector);
        apcWorkspace.AddChild(_bodyScroll);
        root.AddChild(apcWorkspace);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ApcControlUiState state)
            return;

        _lastState = state;
        _remoteHeaderContainer.RemoveAllChildren();
        if (state.IsRemoteConsole)
        {
            _remoteHeaderContainer.Visible = true;
            BuildRemoteApcHeader(state);
        }
        else
        {
            _mapMode = false;
            _remoteHeaderContainer.Visible = false;
        }

        _bodyScroll.Visible = true;
        _mapSelector.Visible = state.IsRemoteConsole && _mapMode;

        var areaPrefix = state.IsRemoteConsole && !string.IsNullOrWhiteSpace(state.AreaName)
            ? (!string.IsNullOrWhiteSpace(state.SelectedTargetGuid)
                ? $"APC: {state.AreaName} [{state.SelectedTargetGuid}]\n"
                : $"APC: {state.AreaName}\n")
            : string.Empty;
        var trippedTag = state.BreakerTripped ? " [TRIPPED]" : string.Empty;
        _telemetryLabel.Text =
            $"{areaPrefix}" +
            $"Power: {(state.MainBreakerEnabled ? "ON" : "OFF")}{trippedTag}\n" +
            $"Battery Charge: {state.ChargePercent:0.0}%\n" +
            $"Current Load: {state.LoadWatts} W\n" +
            $"External Supply: {state.ExternalPowerState}";

        var showStatus = (state.IsRemoteConsole || !state.Locked) && !string.IsNullOrWhiteSpace(state.StatusMessage);
        _statusLabel.Text = showStatus ? state.StatusMessage : string.Empty;
        _statusLabel.Visible = false;

        foreach (var btn in _controlButtons)
            btn.Disabled = state.Locked;
    }

    private void BuildRemoteApcHeader(ApcControlUiState state)
    {
        var topBar = new ContentBoxContainer
        {
            Name = "ApcViewModeRow",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        var apcLabel = string.IsNullOrWhiteSpace(state.AreaName) ? "APC" : state.AreaName;
        var guidText = !string.IsNullOrWhiteSpace(state.SelectedTargetGuid)
            ? $"{apcLabel} [{state.SelectedTargetGuid}]"
            : apcLabel;
        topBar.AddChild(new ContentLabel
        {
            Name = "ApcRemoteAuthStatusLabel",
            Text = guidText,
            ToolTip = state.IsTargetAuthorized
                ? $"{guidText} — Authorized"
                : $"{guidText} — Locked",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            FontColorOverride = state.IsTargetAuthorized ? Color.FromHex("#66EEAA") : Color.FromHex("#FFD166"),
            VerticalAlignment = VAlignment.Center
        });

        if (!state.HasGpsService && _mapMode)
            _mapMode = false;

        var listModeBtn = new ContentButton
        {
            Name = "ApcListModeButton",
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
            Name = "ApcViewModeToggleButton",
            Text = "Map Mode",
            Pressed = _mapMode,
            Disabled = !state.HasGpsService,
            ToolTip = state.HasGpsService
                ? "View APCs on station map"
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
                var color = isSel
                    ? Color.FromHex("#00FFCC")
                    : !t.IsAuthorized
                        ? Color.FromHex("#FFD166")
                        : t.MainBreakerEnabled
                            ? Color.FromHex("#44E088")
                            : Color.FromHex("#FF6666");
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
                    Active: t.MainBreakerEnabled));
            }

            _mapSelector.SetMarkers(markers, $"Selected APC: {guidText}");
        }
        else
        {
            var targetsScroll = new ContentScrollContainer
            {
                Name = "ApcRemoteTargetsScroll",
                HorizontalExpand = true,
                MaxHeight = 130f,
                HScrollEnabled = false,
                VScrollEnabled = true
            };
            var targetsWrap = new ContentWrapContainer
            {
                Name = "ApcRemoteTargetsWrap",
                HorizontalSeparation = 4,
                VerticalSeparation = 4
            };

            foreach (var t in state.AvailableTargets)
            {
                var guidCopy = t.TargetGuid;
                var isSel = string.Equals(t.TargetGuid, state.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase);
                var btn = new ContentButton
                {
                    Name = $"ApcTargetBtn_{guidCopy}",
                    Text = !string.IsNullOrWhiteSpace(guidCopy) ? $"{t.AreaName} [{guidCopy}]" : t.AreaName,
                    ToolTip = $"{t.AreaName} — GUID: {guidCopy} ({(t.IsAuthorized ? "Authorized" : "Locked")})",
                    Pressed = isSel,
                    MinWidth = 136
                };
                btn.OnPressed += _ => SendProgramMessage(new ApcControlActionMessage(ApcControlAction.SelectTarget, guidCopy));
                targetsWrap.AddChild(btn);
            }
            targetsScroll.AddChild(targetsWrap);
            _remoteHeaderContainer.AddChild(targetsScroll);
        }
    }
}
