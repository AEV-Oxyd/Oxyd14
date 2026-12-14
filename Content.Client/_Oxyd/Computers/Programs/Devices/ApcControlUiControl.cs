using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// APC Control UI (local embedded controller &amp; remote power monitoring console).
/// </summary>
public sealed class ApcControlUiControl : ProgramUiControl
{
    private readonly ContentBoxContainer _remoteHeaderContainer;
    private readonly ContentRecyclerView _targetsRecycler;
    private readonly ContentScrollContainer _bodyScroll;
    private readonly ContentPanelContainer _remoteLockBanner;
    private readonly ContentLabel _remoteLockLabel;
    private readonly OxydDeviceNavMapControl _mapSelector;

    private readonly StyleBoxFlat _powerBoxStyle;
    private readonly ContentPanelContainer _powerCard;
    private readonly ContentLabel _powerValueLabel;
    private readonly ContentButton _toggleBreakerBtn;

    private readonly StyleBoxFlat _chargeBoxStyle;
    private readonly ContentLabel _chargeValueLabel;
    private readonly ContentPanelContainer _chargeBarFill;
    private readonly StyleBoxFlat _chargeBarFillStyle;

    private readonly StyleBoxFlat _loadBoxStyle;
    private readonly ContentLabel _loadValueLabel;

    private readonly StyleBoxFlat _supplyBoxStyle;
    private readonly ContentLabel _supplyValueLabel;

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
        _targetsRecycler = new ContentRecyclerView
        {
            Name = "ApcRemoteTargetsScroll",
            HorizontalExpand = true,
            MaxHeight = 130f,
            ItemHeight = 26f,
            Separation = 4f,
            ColumnSeparation = 4f,
            MinColumnWidth = 140f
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
            SeparationOverride = 8
        };

        (_powerBoxStyle, _powerCard, _powerValueLabel) = CreateMetricCard("ApcPowerStatusCard", "POWER STATUS");
        _toggleBreakerBtn = new ContentButton
        {
            Name = "ApcToggleBreakerButton",
            Text = "Toggle Breaker",
            MinWidth = 116f,
            VerticalAlignment = VAlignment.Center
        };
        _toggleBreakerBtn.OnPressed += _ =>
        {
            if (_lastState is { Locked: false })
                SendProgramMessage(new ApcControlActionMessage(ApcControlAction.ToggleBreaker));
        };
        if (_powerCard.GetChild(0) is ContentBoxContainer powerCol)
        {
            _powerCard.RemoveChild(powerCol);
            var powerRow = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 8
            };
            powerCol.HorizontalExpand = true;
            powerRow.AddChild(powerCol);
            powerRow.AddChild(_toggleBreakerBtn);
            _powerCard.AddChild(powerRow);
        }

        (_chargeBoxStyle, var chargeCard, _chargeValueLabel) = CreateMetricCard("ApcBatteryChargeCard", "BATTERY CHARGE");
        var chargeTrack = new ContentPanelContainer
        {
            HorizontalExpand = true,
            MinHeight = 16f,
            Margin = new Thickness(0, 2, 0, 0),
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#091018"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1)
            }
        };
        var chargeBarLayout = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _chargeBarFillStyle = new StyleBoxFlat
        {
            BackgroundColor = OxydComputerTheme.Success
        };
        _chargeBarFill = new ContentPanelContainer
        {
            PanelOverride = _chargeBarFillStyle
        };
        LayoutContainer.SetAnchorAndMarginPreset(_chargeBarFill, LayoutContainer.LayoutPreset.Wide);
        LayoutContainer.SetAnchorRight(_chargeBarFill, 0f);
        chargeBarLayout.AddChild(_chargeBarFill);
        chargeTrack.AddChild(chargeBarLayout);
        if (chargeCard.GetChild(0) is ContentBoxContainer chargeCol)
            chargeCol.AddChild(chargeTrack);

        (_loadBoxStyle, var loadCard, _loadValueLabel) = CreateMetricCard("ApcCurrentLoadCard", "CURRENT LOAD");
        (_supplyBoxStyle, var supplyCard, _supplyValueLabel) = CreateMetricCard("ApcExternalSupplyCard", "EXTERNAL SUPPLY");

        bodyBox.AddChild(_powerCard);
        bodyBox.AddChild(chargeCard);
        bodyBox.AddChild(loadCard);
        bodyBox.AddChild(supplyCard);
        _bodyScroll.AddChild(bodyBox);

        _remoteLockBanner = new ContentPanelContainer
        {
            Name = "ApcLockBanner",
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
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
            Name = "ApcLockBannerLabel",
            Text = "ACCESS LOCKED — Authorization required.",
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            TextAlignment = HAlignment.Center,
            HorizontalExpand = true,
            VerticalExpand = true,
            FontColorOverride = Color.FromHex("#FFD166")
        };
        _remoteLockBanner.AddChild(_remoteLockLabel);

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
        apcWorkspace.AddChild(_remoteLockBanner);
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

        var showRemoteLock = state.IsRemoteConsole && !state.IsTargetAuthorized;
        _bodyScroll.Visible = !showRemoteLock;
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

        var trippedTag = state.BreakerTripped ? " [TRIPPED]" : string.Empty;
        var lockedTag = state.Locked ? " [LOCKED]" : string.Empty;
        _powerValueLabel.Text = $"{(state.MainBreakerEnabled ? "ON" : "OFF")}{trippedTag}{lockedTag}";
        _toggleBreakerBtn.Disabled = state.Locked;
        _toggleBreakerBtn.Text = state.MainBreakerEnabled ? "Turn Off" : "Turn On";
        _powerCard.ToolTip = state.Locked
            ? "APC locked — authenticate via OS or swipe an Engineering ID card"
            : "Toggle main breaker";
        if (state.BreakerTripped)
            ApplyCardColors(_powerBoxStyle, _powerValueLabel, Color.FromHex("#331216"), Color.FromHex("#CC4444"), OxydComputerTheme.Error);
        else if (state.MainBreakerEnabled)
            ApplyCardColors(_powerBoxStyle, _powerValueLabel, Color.FromHex("#0E2920"), Color.FromHex("#2E996B"), OxydComputerTheme.Success);
        else
            ApplyCardColors(_powerBoxStyle, _powerValueLabel, Color.FromHex("#2A200D"), Color.FromHex("#B88828"), OxydComputerTheme.Warning);

        _chargeValueLabel.Text = $"{state.ChargePercent:0.0}%";
        var chargeRatio = Math.Clamp(state.ChargePercent / 100f, 0f, 1f);
        LayoutContainer.SetAnchorRight(_chargeBarFill, chargeRatio);
        if (state.ChargePercent >= 60f)
        {
            ApplyCardColors(_chargeBoxStyle, _chargeValueLabel, Color.FromHex("#0E2920"), Color.FromHex("#2E996B"), OxydComputerTheme.Success);
            _chargeBarFillStyle.BackgroundColor = OxydComputerTheme.Success;
        }
        else if (state.ChargePercent >= 25f)
        {
            ApplyCardColors(_chargeBoxStyle, _chargeValueLabel, Color.FromHex("#2A200D"), Color.FromHex("#B88828"), OxydComputerTheme.Warning);
            _chargeBarFillStyle.BackgroundColor = OxydComputerTheme.Warning;
        }
        else
        {
            ApplyCardColors(_chargeBoxStyle, _chargeValueLabel, Color.FromHex("#331216"), Color.FromHex("#CC4444"), OxydComputerTheme.Error);
            _chargeBarFillStyle.BackgroundColor = OxydComputerTheme.Error;
        }

        _loadValueLabel.Text = $"{state.LoadWatts} W";
        if (state.BreakerTripped)
            ApplyCardColors(_loadBoxStyle, _loadValueLabel, Color.FromHex("#331216"), Color.FromHex("#CC4444"), OxydComputerTheme.Error);
        else if (state.LoadWatts >= 5000)
            ApplyCardColors(_loadBoxStyle, _loadValueLabel, Color.FromHex("#2A200D"), Color.FromHex("#B88828"), OxydComputerTheme.Warning);
        else if (state.LoadWatts > 0)
            ApplyCardColors(_loadBoxStyle, _loadValueLabel, Color.FromHex("#0D1E2E"), Color.FromHex("#28789C"), Color.FromHex("#66E6FF"));
        else
            ApplyCardColors(_loadBoxStyle, _loadValueLabel, Color.FromHex("#0F1A26"), Color.FromHex("#1F4B66"), OxydComputerTheme.TextSecondary);

        _supplyValueLabel.Text = state.ExternalPowerState;
        if (state.ExternalPowerState.Contains("Good", StringComparison.OrdinalIgnoreCase) ||
            state.ExternalPowerState.Contains("Online", StringComparison.OrdinalIgnoreCase))
        {
            ApplyCardColors(_supplyBoxStyle, _supplyValueLabel, Color.FromHex("#0E2920"), Color.FromHex("#2E996B"), OxydComputerTheme.Success);
        }
        else if (state.ExternalPowerState.Contains("Low", StringComparison.OrdinalIgnoreCase))
        {
            ApplyCardColors(_supplyBoxStyle, _supplyValueLabel, Color.FromHex("#2A200D"), Color.FromHex("#B88828"), OxydComputerTheme.Warning);
        }
        else
        {
            ApplyCardColors(_supplyBoxStyle, _supplyValueLabel, Color.FromHex("#331216"), Color.FromHex("#CC4444"), OxydComputerTheme.Error);
        }
    }

    private static (StyleBoxFlat Style, ContentPanelContainer Card, ContentLabel ValueLabel) CreateMetricCard(string name, string title)
    {
        var style = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#0F1A26"),
            BorderColor = Color.FromHex("#1F4B66"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 10,
            ContentMarginRightOverride = 10,
            ContentMarginTopOverride = 8,
            ContentMarginBottomOverride = 8
        };
        var card = new ContentPanelContainer
        {
            Name = name,
            HorizontalExpand = true,
            PanelOverride = style
        };
        var col = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            MouseFilter = MouseFilterMode.Pass
        };
        col.AddChild(new ContentLabel
        {
            Text = title,
            FontColorOverride = OxydComputerTheme.TextSecondary,
            WordWrap = false,
            MouseFilter = MouseFilterMode.Pass
        });
        var valLbl = new ContentLabel
        {
            Text = "--",
            FontColorOverride = OxydComputerTheme.TextPrimary,
            WordWrap = false,
            MouseFilter = MouseFilterMode.Pass
        };
        col.AddChild(valLbl);
        card.AddChild(col);
        return (style, card, valLbl);
    }

    private static void ApplyCardColors(StyleBoxFlat style, ContentLabel label, Color bg, Color border, Color text)
    {
        style.BackgroundColor = bg;
        style.BorderColor = border;
        label.FontColorOverride = text;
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
        topBar.AddChild(new Robust.Client.UserInterface.Control { HorizontalExpand = true });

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
            _targetsRecycler.SetItems(state.AvailableTargets.Count, (idx, _) =>
            {
                var t = state.AvailableTargets[idx];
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
                btn.Label.ClipText = true;
                btn.OnPressed += _ => SendProgramMessage(new ApcControlActionMessage(ApcControlAction.SelectTarget, guidCopy));
                return btn;
            });
            _remoteHeaderContainer.AddChild(_targetsRecycler);
        }
    }
}
