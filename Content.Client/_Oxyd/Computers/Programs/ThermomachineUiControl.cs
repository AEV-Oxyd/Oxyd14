using System.Globalization;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Atmos;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Client UI for <see cref="ThermomachineProgramComponent"/> (/bin/thermomachine.nte).
/// </summary>
public sealed class ThermomachineUiControl : ProgramUiControl
{
    private readonly ContentLabel _titleLabel;
    private readonly ContentLabel _powerStatusLabel;
    private readonly ContentButton _powerBtn;
    private readonly ContentLabel _tempLabel;
    private readonly ContentLabel _rangeLabel;
    private readonly ContentLabel _deltaLabel;
    private readonly ContentLineEdit _tempEdit;
    private readonly ContentLabel _statusLabel;

    private ThermomachineProgramUiState? _lastState;

    public ThermomachineUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(8),
            SeparationOverride = 8
        };

        var topBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8,
            VerticalAlignment = VAlignment.Center
        };

        _titleLabel = new ContentLabel
        {
            Text = "THERMOMACHINE EMBEDDED CONTROL",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };

        var refreshBtn = new ContentButton { Text = "Refresh" };
        refreshBtn.OnPressed += _ =>
            SendProgramMessage(new ThermomachineProgramActionMessage(ThermomachineProgramAction.Refresh));

        topBar.AddChild(_titleLabel);
        topBar.AddChild(refreshBtn);

        var card = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#101B27"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };

        var cardCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        var powerRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8,
            VerticalAlignment = VAlignment.Center
        };

        _powerStatusLabel = new ContentLabel
        {
            Text = "Power: Unknown",
            HorizontalExpand = true
        };

        _powerBtn = new ContentButton
        {
            Text = "Toggle Power",
            MinWidth = 110
        };
        _powerBtn.OnPressed += _ =>
            SendProgramMessage(new ThermomachineProgramActionMessage(ThermomachineProgramAction.TogglePower));

        powerRow.AddChild(_powerStatusLabel);
        powerRow.AddChild(_powerBtn);

        _tempLabel = new ContentLabel
        {
            Text = "Target: 293.15 K (20.00 °C)",
            FontColorOverride = Color.FromHex("#E0F7FA")
        };

        _rangeLabel = new ContentLabel
        {
            Text = "Operating Limit: ---",
            FontColorOverride = Color.FromHex("#8BA0B0")
        };

        _deltaLabel = new ContentLabel
        {
            Text = "Energy Transfer: 0 W",
            FontColorOverride = Color.FromHex("#8BA0B0")
        };

        var adjustRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        foreach (var delta in new[] { -25f, -5f, -1f, 1f, 5f, 25f })
        {
            var btn = new ContentButton
            {
                Text = delta > 0 ? $"+{delta:0}" : $"{delta:0}",
                HorizontalExpand = true
            };
            var captured = delta;
            btn.OnPressed += _ =>
            {
                if (_lastState == null)
                    return;
                SendProgramMessage(new ThermomachineProgramActionMessage(
                    ThermomachineProgramAction.SetTemperature,
                    _lastState.TargetTemperature + captured));
            };
            adjustRow.AddChild(btn);
        }

        var setRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _tempEdit = new ContentLineEdit
        {
            PlaceHolder = "Target Kelvin (e.g. 73.15)",
            HorizontalExpand = true
        };

        var setBtn = new ContentButton
        {
            Text = "Set (K)",
            MinWidth = 70
        };
        setBtn.OnPressed += _ =>
        {
            if (float.TryParse(_tempEdit.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                SendProgramMessage(new ThermomachineProgramActionMessage(ThermomachineProgramAction.SetTemperature, val));
        };

        setRow.AddChild(_tempEdit);
        setRow.AddChild(setBtn);

        cardCol.AddChild(powerRow);
        cardCol.AddChild(_tempLabel);
        cardCol.AddChild(_rangeLabel);
        cardCol.AddChild(_deltaLabel);
        cardCol.AddChild(adjustRow);
        cardCol.AddChild(setRow);
        card.AddChild(cardCol);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#FFB347"),
            Visible = false
        };

        root.AddChild(topBar);
        root.AddChild(card);
        root.AddChild(_statusLabel);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ThermomachineProgramUiState state)
            return;

        _lastState = state;

        if (!state.HasHost)
        {
            _statusLabel.Text = string.IsNullOrWhiteSpace(state.StatusMessage)
                ? "No Thermomachine host connected."
                : state.StatusMessage;
            _statusLabel.Visible = true;
            _powerBtn.Disabled = true;
            return;
        }

        _titleLabel.Text = state.IsHeater
            ? "THERMOMACHINE EMBEDDED CONTROL [HEATER]"
            : "THERMOMACHINE EMBEDDED CONTROL [FREEZER]";

        var isOn = !state.PowerDisabled;
        _powerStatusLabel.Text = isOn
            ? (state.Powered ? "Status: ON (Powered)" : "Status: ON (No Grid Power)")
            : "Status: OFF";
        _powerStatusLabel.FontColorOverride = isOn
            ? (state.Powered ? Color.FromHex("#7FD8BE") : Color.FromHex("#FFB347"))
            : Color.FromHex("#FF6B6B");

        _powerBtn.Text = isOn ? "Turn Off" : "Turn On";
        _powerBtn.Disabled = false;

        var celsius = state.TargetTemperature - Atmospherics.T0C;
        _tempLabel.Text = $"Target: {state.TargetTemperature:0.00} K ({celsius:0.00} °C)";
        _rangeLabel.Text = state.IsHeater
            ? $"Max Temperature: {state.MaxTemperature:0.00} K"
            : $"Min Temperature: {state.MinTemperature:0.00} K";
        _deltaLabel.Text = $"Last Energy Delta: {state.LastEnergyDelta:0.##} J";

        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = !string.IsNullOrWhiteSpace(state.StatusMessage);
    }
}
