using System.Globalization;
using Content.Client.UserInterface.Controls;
using Content.Shared.Atmos;
using Content.Shared.Mapping;
using Robust.Client.UserInterface;
using static Content.Client.UserInterface.Controls.ContentButton;

namespace Content.Client.Mapping;

public sealed partial class MappingState
{
    private bool _gasEditReplaceMode = true;
    private readonly Dictionary<Gas, ContentLineEdit> _gasMoleInputs = new();

    private void InitializeAtmosGasAndAlarmControls()
    {
        Screen.GasPresetAirButton.OnPressed += OnGasPresetAirPressed;
        Screen.GasPresetVacuumButton.OnPressed += OnGasPresetVacuumPressed;
        Screen.GasPresetO2Button.OnPressed += OnGasPresetO2Pressed;
        Screen.GasPresetN2Button.OnPressed += OnGasPresetN2Pressed;
        Screen.GasPresetPlasmaButton.OnPressed += OnGasPresetPlasmaPressed;
        Screen.GasEditModeReplaceButton.OnPressed += OnGasEditModeTogglePressed;
        Screen.GasClearSelectionButton.OnPressed += OnGasClearSelectionPressed;
        Screen.GasApplyButton.OnPressed += OnGasApplyPressed;

        _gasMoleInputs.Clear();
        Screen.AtmosGasInputsList.RemoveAllChildren();
        foreach (var gas in Enum.GetValues<Gas>())
        {
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                SeparationOverride = 6,
                HorizontalExpand = true,
            };
            row.AddChild(new ContentLabel
            {
                Text = $"{FormatAtmosGasShort(gas)} (mol):",
                WordWrap = false,
                Selectable = false,
                VerticalAlignment = Control.VAlignment.Center,
                MinWidth = 90,
                FontColorOverride = Color.FromHex("#C8D6E5"),
            });
            var input = new ContentLineEdit
            {
                MinHeight = 22,
                HorizontalExpand = true,
                Text = "0",
            };
            row.AddChild(input);
            Screen.AtmosGasInputsList.AddChild(row);
            _gasMoleInputs[gas] = input;
        }

        ApplyStandardAirPresetValues();
    }

    private void ShutdownAtmosGasAndAlarmControls()
    {
        Screen.GasPresetAirButton.OnPressed -= OnGasPresetAirPressed;
        Screen.GasPresetVacuumButton.OnPressed -= OnGasPresetVacuumPressed;
        Screen.GasPresetO2Button.OnPressed -= OnGasPresetO2Pressed;
        Screen.GasPresetN2Button.OnPressed -= OnGasPresetN2Pressed;
        Screen.GasPresetPlasmaButton.OnPressed -= OnGasPresetPlasmaPressed;
        Screen.GasEditModeReplaceButton.OnPressed -= OnGasEditModeTogglePressed;
        Screen.GasClearSelectionButton.OnPressed -= OnGasClearSelectionPressed;
        Screen.GasApplyButton.OnPressed -= OnGasApplyPressed;
        _gasMoleInputs.Clear();
    }

    private void UpdateAtmosNetAlarmLinkButtons(MappingAtmosNetData atmosNet)
    {
        Screen.AtmosNetAlarmButtonsWrap.RemoveAllChildren();
        var snapshot = _networkOverlays.LatestSnapshot;
        if (snapshot == null || snapshot.AirAlarms.Count == 0)
        {
            Screen.AtmosNetAlarmLinkSection.Visible = false;
            return;
        }

        var alarms = new List<MappingAirAlarmData>(snapshot.AirAlarms);
        alarms.Sort((a, b) =>
        {
            var da = (a.WorldPosition - atmosNet.LabelWorldPosition).LengthSquared();
            var db = (b.WorldPosition - atmosNet.LabelWorldPosition).LengthSquared();
            return da.CompareTo(db);
        });

        var maxShown = Math.Min(alarms.Count, 8);
        for (var i = 0; i < maxShown; i++)
        {
            var alarm = alarms[i];
            var capturedEntity = alarm.Entity;
            var btn = new ContentButton
            {
                Text = $"{alarm.Name} ({alarm.LinkedDeviceCount})",
                MinHeight = 22,
                ToolTip = "Link all vents & scrubbers on this pipe net to this Air Alarm",
            };
            btn.OnPressed += _ => _networkOverlays.LinkSelectedAtmosNetToAlarm(capturedEntity);
            Screen.AtmosNetAlarmButtonsWrap.AddChild(btn);
        }

        if (!string.IsNullOrEmpty(_networkOverlays.AirAlarmLinkStatus))
        {
            Screen.AtmosAlarmLinkStatusLabel.Text = _networkOverlays.AirAlarmLinkStatus;
            Screen.AtmosAlarmLinkStatusLabel.FontColorOverride = _networkOverlays.AirAlarmLinkSuccess
                ? Color.FromHex("#A5D6A7")
                : Color.FromHex("#EF9A9A");
            Screen.AtmosAlarmLinkStatusLabel.Visible = true;
        }
        else
        {
            Screen.AtmosAlarmLinkStatusLabel.Visible = false;
        }

        Screen.AtmosNetAlarmLinkSection.Visible = true;
    }

    private void UpdateAirAlarmSelectionPanel(MappingAirAlarmData alarm)
    {
        var lockText = alarm.Locked ? "Locked" : "Unlocked";
        var powerText = alarm.Powered ? "Powered" : "Unpowered";
        Screen.OverlaySelectionTitle.Text = $"Air Alarm: {alarm.Name}";
        Screen.OverlaySelectionDetails.Text =
            $"Linked Devices: {alarm.LinkedDeviceCount} | {powerText} | {lockText}";

        Screen.AirAlarmLinkNetsWrap.RemoveAllChildren();
        var snapshot = _networkOverlays.LatestSnapshot;
        var addedNets = 0;
        if (snapshot != null)
        {
            var nets = new List<MappingAtmosNetData>(snapshot.AtmosNets);
            nets.Sort((a, b) =>
            {
                var da = (a.LabelWorldPosition - alarm.WorldPosition).LengthSquared();
                var db = (b.LabelWorldPosition - alarm.WorldPosition).LengthSquared();
                return da.CompareTo(db);
            });

            var maxShown = Math.Min(nets.Count, 8);
            for (var i = 0; i < maxShown; i++)
            {
                var net = nets[i];
                if (net.CurrentMapVentCount == 0 && net.CurrentMapScrubberCount == 0)
                    continue;

                var capturedAnchor = net.AnchorEntity;
                var capturedNode = net.AnchorNodeName;
                var capturedAlarm = alarm.Entity;
                var btn = new ContentButton
                {
                    Text = $"Link Net #{net.NetId} ({net.CurrentMapVentCount}V/{net.CurrentMapScrubberCount}S)",
                    MinHeight = 22,
                    ToolTip = "Link all vents and scrubbers on this pipe net to this Air Alarm",
                };
                btn.OnPressed += _ =>
                {
                    _entityNetwork.SendSystemNetworkMessage(new MappingLinkAtmosDevicesToAlarmEvent(
                        capturedAlarm,
                        deviceEntities: null,
                        pipeNetAnchor: capturedAnchor,
                        pipeNetAnchorNodeName: capturedNode,
                        replaceExisting: false));
                };
                Screen.AirAlarmLinkNetsWrap.AddChild(btn);
                addedNets++;
            }
        }

        Screen.AirAlarmLinkNetsHeader.Visible = addedNets > 0;
        Screen.AirAlarmLinkNetsWrap.Visible = addedNets > 0;

        if (!string.IsNullOrEmpty(_networkOverlays.AirAlarmLinkStatus))
        {
            Screen.AirAlarmSelectionStatusLabel.Text = _networkOverlays.AirAlarmLinkStatus;
            Screen.AirAlarmSelectionStatusLabel.FontColorOverride = _networkOverlays.AirAlarmLinkSuccess
                ? Color.FromHex("#A5D6A7")
                : Color.FromHex("#EF9A9A");
            Screen.AirAlarmSelectionStatusLabel.Visible = true;
        }
        else
        {
            Screen.AirAlarmSelectionStatusLabel.Visible = false;
        }

        Screen.AtmosColorToolsContainer.Visible = false;
        Screen.AirAlarmSelectionContainer.Visible = true;
        Screen.AtmosGasEditorContainer.Visible = false;
        Screen.AtmosDeviceConfigContainer.Visible = false;
        Screen.PowerConsumersContainer.Visible = false;
        Screen.RouterConfigContainer.Visible = false;
        Screen.MachineConfigContainer.Visible = false;
        Screen.OverlaySelectionPanel.Visible = true;
    }

    private void UpdateAtmosGasEditorPanel()
    {
        var count = _networkOverlays.SelectedGasTileCenters.Count;
        Screen.OverlaySelectionTitle.Text = "Tile Gas Mixture Editor";
        Screen.OverlaySelectionDetails.Text = count == 0
            ? "Click a tile or drag a box to select tiles (Shift+Click/Drag to add/remove)."
            : $"{count} tile(s) selected. Configure mixture below and click Apply.";

        Screen.GasEditModeReplaceButton.Text = _gasEditReplaceMode ? "Mode: Replace" : "Mode: Add";
        Screen.GasApplyButton.Disabled = count == 0;
        Screen.GasApplyButton.Text = count == 0
            ? "Apply Gas to Tiles"
            : (count == 1 ? "Apply Gas to 1 Tile" : $"Apply Gas to {count} Tiles");

        if (!string.IsNullOrEmpty(_networkOverlays.TileGasStatus))
        {
            Screen.AtmosGasEditorStatusLabel.Text = _networkOverlays.TileGasStatus;
            Screen.AtmosGasEditorStatusLabel.FontColorOverride = _networkOverlays.TileGasSuccess
                ? Color.FromHex("#A5D6A7")
                : Color.FromHex("#EF9A9A");
            Screen.AtmosGasEditorStatusLabel.Visible = true;
        }
        else
        {
            Screen.AtmosGasEditorStatusLabel.Visible = false;
        }

        Screen.AtmosColorToolsContainer.Visible = false;
        Screen.AirAlarmSelectionContainer.Visible = false;
        Screen.AtmosGasEditorContainer.Visible = true;
        Screen.AtmosDeviceConfigContainer.Visible = false;
        Screen.PowerConsumersContainer.Visible = false;
        Screen.RouterConfigContainer.Visible = false;
        Screen.MachineConfigContainer.Visible = false;
        Screen.OverlaySelectionPanel.Visible = true;
    }

    private void OnGasEditModeTogglePressed(ButtonEventArgs args)
    {
        _gasEditReplaceMode = !_gasEditReplaceMode;
        Screen.GasEditModeReplaceButton.Text = _gasEditReplaceMode ? "Mode: Replace" : "Mode: Add";
    }

    private void OnGasClearSelectionPressed(ButtonEventArgs args)
    {
        _networkOverlays.ClearSelectedGasTiles();
    }

    private void OnGasApplyPressed(ButtonEventArgs args)
    {
        var temp = float.TryParse(Screen.GasTempInput.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedTemp)
            ? parsedTemp
            : Atmospherics.T20C;

        var moles = new float[Atmospherics.TotalNumberOfGases];
        foreach (var (gas, input) in _gasMoleInputs)
        {
            var idx = (int) gas;
            if (idx < 0 || idx >= moles.Length)
                continue;

            if (float.TryParse(input.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var amt) &&
                float.IsFinite(amt) && amt >= 0f)
            {
                moles[idx] = amt;
            }
        }

        _networkOverlays.ApplySelectedTileGasMixture(temp, moles, _gasEditReplaceMode);
    }

    private void OnGasPresetAirPressed(ButtonEventArgs args) => ApplyStandardAirPresetValues();

    private void OnGasPresetVacuumPressed(ButtonEventArgs args)
    {
        SetGasPresetValues(Atmospherics.TCMB);
    }

    private void OnGasPresetO2Pressed(ButtonEventArgs args)
    {
        SetGasPresetValues(Atmospherics.T20C, (Gas.Oxygen, Atmospherics.MolesCellStandard));
    }

    private void OnGasPresetN2Pressed(ButtonEventArgs args)
    {
        SetGasPresetValues(Atmospherics.T20C, (Gas.Nitrogen, Atmospherics.MolesCellStandard));
    }

    private void OnGasPresetPlasmaPressed(ButtonEventArgs args)
    {
        SetGasPresetValues(Atmospherics.T20C, (Gas.Plasma, Atmospherics.MolesCellStandard));
    }

    private void ApplyStandardAirPresetValues()
    {
        SetGasPresetValues(
            Atmospherics.T20C,
            (Gas.Oxygen, Atmospherics.OxygenMolesStandard),
            (Gas.Nitrogen, Atmospherics.NitrogenMolesStandard));
    }

    private void SetGasPresetValues(float tempK, params (Gas Gas, float Moles)[] values)
    {
        Screen.GasTempInput.Text = tempK.ToString("0.##", CultureInfo.InvariantCulture);
        foreach (var input in _gasMoleInputs.Values)
            input.Text = "0";

        for (var i = 0; i < values.Length; i++)
        {
            if (_gasMoleInputs.TryGetValue(values[i].Gas, out var input))
                input.Text = values[i].Moles.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
