using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Atmos;
using Content.Shared.Atmos.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.EntityConditions.Conditions;
using Content.Shared.FixedPoint;
using Content.Shared.Temperature;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Client UI for <see cref="CryoPodProgramComponent"/> (/bin/cryopod.nte).
/// </summary>
public sealed class CryoPodUiControl : ProgramUiControl
{
    private readonly IEntityManager _entMan;
    private readonly IPrototypeManager _proto;
    private readonly SharedAtmosphereSystem _atmos;

    private readonly ContentLabel _titleLabel;
    private readonly ContentWrapContainer _targetsWrap;
    private readonly ContentPanelContainer _targetsPanel;
    private readonly ContentLabel _statusBanner;
    private readonly ContentLabel _pressureCheckLabel;
    private readonly ContentLabel _chemicalsCheckLabel;
    private readonly ContentLabel _temperatureCheckLabel;
    private readonly ContentLabel _pressureValLabel;
    private readonly ContentLabel _tempValLabel;
    private readonly ContentLabel _atmosWarningLabel;
    private readonly ContentBoxContainer _gasMixBox;
    private readonly ContentButton _ejectBeakerBtn;
    private readonly ContentButton _inject1Btn;
    private readonly ContentButton _inject5Btn;
    private readonly ContentButton _inject10Btn;
    private readonly ContentButton _inject20Btn;
    private readonly ContentBoxContainer _beakerBox;
    private readonly ContentButton _ejectPatientBtn;
    private readonly ContentLabel _patientLabel;
    private readonly ContentLabel _patientTempLabel;
    private readonly ContentLabel _patientDamageLabel;
    private readonly ContentLabel _feedbackLabel;

    public CryoPodUiControl()
    {
        _entMan = IoCManager.Resolve<IEntityManager>();
        _proto = IoCManager.Resolve<IPrototypeManager>();
        _atmos = _entMan.System<SharedAtmosphereSystem>();

        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6
        };

        var topBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };

        _titleLabel = new ContentLabel
        {
            Text = "CRYO POD LIFE SUPPORT",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#4DD0E1")
        };

        var refreshBtn = new ContentButton { Text = "Refresh" };
        refreshBtn.OnPressed += _ =>
            SendProgramMessage(new CryoPodProgramActionMessage(CryoPodProgramAction.Refresh));

        topBar.AddChild(_titleLabel);
        topBar.AddChild(refreshBtn);

        _targetsPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            Visible = false,
            PanelOverride = MakeCardStyle("#0E1D2B", "#1E4B66")
        };
        _targetsWrap = new ContentWrapContainer
        {
            HorizontalExpand = true,
            HorizontalSeparation = 4,
            VerticalSeparation = 4
        };
        _targetsPanel.AddChild(_targetsWrap);

        var scroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f
        };

        var body = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        // Status & Checklist card
        var statusCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = MakeCardStyle("#101B27", "#1F4B66")
        };
        var statusCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        _statusBanner = new ContentLabel
        {
            Text = "Status: Waiting for telemetry...",
            FontColorOverride = Color.DeepSkyBlue
        };
        _pressureCheckLabel = new ContentLabel { Text = "Pressure: ---" };
        _chemicalsCheckLabel = new ContentLabel { Text = "Chemicals: ---" };
        _temperatureCheckLabel = new ContentLabel { Text = "Temperature: ---" };
        statusCol.AddChild(_statusBanner);
        statusCol.AddChild(_pressureCheckLabel);
        statusCol.AddChild(_chemicalsCheckLabel);
        statusCol.AddChild(_temperatureCheckLabel);
        statusCard.AddChild(statusCol);

        // Atmosphere card
        var atmosCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = MakeCardStyle("#101B27", "#1F4B66")
        };
        var atmosCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        atmosCol.AddChild(new ContentLabel
        {
            Text = "Chamber Atmosphere",
            FontColorOverride = Color.FromHex("#88CCCC")
        });
        _pressureValLabel = new ContentLabel { Text = "Pressure: ---" };
        _tempValLabel = new ContentLabel { Text = "Temperature: ---" };
        _atmosWarningLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.Orange,
            Visible = false
        };
        _gasMixBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2
        };
        atmosCol.AddChild(_pressureValLabel);
        atmosCol.AddChild(_tempValLabel);
        atmosCol.AddChild(_atmosWarningLabel);
        atmosCol.AddChild(_gasMixBox);
        atmosCard.AddChild(atmosCol);

        // Reagents card
        var chemCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = MakeCardStyle("#101B27", "#1F4B66")
        };
        var chemCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        var chemHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        chemHeader.AddChild(new ContentLabel
        {
            Text = "Reagents & Injection",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88CCCC")
        });
        _ejectBeakerBtn = new ContentButton { Text = "Eject Beaker", Disabled = true };
        _ejectBeakerBtn.OnPressed += _ =>
            SendProgramMessage(new CryoPodProgramActionMessage(CryoPodProgramAction.EjectBeaker));
        chemHeader.AddChild(_ejectBeakerBtn);

        _beakerBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2
        };

        var injectRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _inject1Btn = MakeInjectBtn("Inject 1u", 1);
        _inject5Btn = MakeInjectBtn("Inject 5u", 5);
        _inject10Btn = MakeInjectBtn("Inject 10u", 10);
        _inject20Btn = MakeInjectBtn("Inject 20u", 20);
        injectRow.AddChild(_inject1Btn);
        injectRow.AddChild(_inject5Btn);
        injectRow.AddChild(_inject10Btn);
        injectRow.AddChild(_inject20Btn);

        chemCol.AddChild(chemHeader);
        chemCol.AddChild(_beakerBox);
        chemCol.AddChild(injectRow);
        chemCard.AddChild(chemCol);

        // Patient card
        var patientCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = MakeCardStyle("#101B27", "#1F4B66")
        };
        var patientCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        var patientHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _patientLabel = new ContentLabel
        {
            Text = "Occupant: None",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88CCCC")
        };
        _ejectPatientBtn = new ContentButton { Text = "Eject Occupant", Disabled = true };
        _ejectPatientBtn.OnPressed += _ =>
            SendProgramMessage(new CryoPodProgramActionMessage(CryoPodProgramAction.EjectPatient));
        patientHeader.AddChild(_patientLabel);
        patientHeader.AddChild(_ejectPatientBtn);

        _patientTempLabel = new ContentLabel { Text = string.Empty, Visible = false };
        _patientDamageLabel = new ContentLabel { Text = string.Empty, Visible = false };

        patientCol.AddChild(patientHeader);
        patientCol.AddChild(_patientTempLabel);
        patientCol.AddChild(_patientDamageLabel);
        patientCard.AddChild(patientCol);

        body.AddChild(statusCard);
        body.AddChild(atmosCard);
        body.AddChild(chemCard);
        body.AddChild(patientCard);
        scroll.AddChild(body);

        _feedbackLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#FFB347"),
            Visible = false
        };

        root.AddChild(topBar);
        root.AddChild(_targetsPanel);
        root.AddChild(scroll);
        root.AddChild(_feedbackLabel);
        AddChild(root);
    }

    private ContentButton MakeInjectBtn(string text, int amount)
    {
        var btn = new ContentButton
        {
            Text = text,
            HorizontalExpand = true,
            Disabled = true
        };
        btn.OnPressed += _ =>
            SendProgramMessage(new CryoPodProgramActionMessage(CryoPodProgramAction.Inject, quantity: amount));
        return btn;
    }

    private static StyleBoxFlat MakeCardStyle(string bg, string border) => new()
    {
        BackgroundColor = Color.FromHex(bg),
        BorderColor = Color.FromHex(border),
        BorderThickness = new Thickness(1),
        ContentMarginLeftOverride = 8,
        ContentMarginRightOverride = 8,
        ContentMarginTopOverride = 6,
        ContentMarginBottomOverride = 6
    };

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not CryoPodProgramUiState state)
            return;

        _feedbackLabel.Text = state.StatusMessage;
        _feedbackLabel.Visible = !string.IsNullOrWhiteSpace(state.StatusMessage);

        _targetsPanel.Visible = state.IsRemoteHost || state.AvailableTargets.Count > 1;
        _targetsWrap.RemoveAllChildren();
        foreach (var target in state.AvailableTargets)
        {
            var capturedGuid = target.Guid;
            var isSelected = string.Equals(target.Guid, state.TargetGuid, StringComparison.OrdinalIgnoreCase);
            var patientTag = target.HasPatient ? $" [{target.PatientName}]" : " [Empty]";
            var powerTag = target.Powered ? string.Empty : " (No Power)";
            var btn = new ContentButton
            {
                Text = $"{target.Name}{patientTag}{powerTag}",
                Pressed = isSelected,
                MinHeight = 24
            };
            btn.OnPressed += _ =>
                SendProgramMessage(new CryoPodProgramActionMessage(CryoPodProgramAction.SelectTarget, capturedGuid));
            _targetsWrap.AddChild(btn);
        }

        if (!state.HasTarget || state.GasMix == null || state.Health == null)
        {
            _titleLabel.Text = "CRYO POD LIFE SUPPORT";
            _statusBanner.Text = "Status: No CryoPod connected";
            _statusBanner.FontColorOverride = Color.Orange;
            _ejectBeakerBtn.Disabled = true;
            _ejectPatientBtn.Disabled = true;
            _inject1Btn.Disabled = true;
            _inject5Btn.Disabled = true;
            _inject10Btn.Disabled = true;
            _inject20Btn.Disabled = true;
            return;
        }

        _titleLabel.Text = $"CRYO POD: {state.TargetName}";

        // Atmosphere
        var gasMix = state.GasMix.Value;
        var hasCorrectPressure = gasMix.Pressure > Atmospherics.WarningLowPressure;
        var hasGas = gasMix.Pressure > Atmospherics.GasMinMoles;
        _pressureValLabel.Text = $"Pressure: {gasMix.Pressure:0.00} kPa";
        _tempValLabel.Text = hasGas
            ? $"Temperature: {gasMix.Temperature:0.0} K ({TemperatureHelpers.KelvinToCelsius(gasMix.Temperature):0.0} °C)"
            : "Temperature: N/A";

        _gasMixBox.RemoveAllChildren();
        if (gasMix.Gases != null && gasMix.Gases.Length > 0)
        {
            var totalGas = gasMix.Gases.Sum(g => g.Amount);
            foreach (var gasEntry in gasMix.Gases)
            {
                var gasProto = _atmos.GetGas(gasEntry.Gas);
                var pct = totalGas > 0 ? gasEntry.Amount / totalGas * 100f : 0f;
                _gasMixBox.AddChild(new ContentLabel
                {
                    Text = $"  • {Loc.GetString(gasProto.Name)}: {gasEntry.Amount:0.##} mol ({pct:0.#}%)",
                    FontColorOverride = gasProto.Color
                });
            }
        }

        // Patient
        var health = state.Health;
        var maybePatient = _entMan.GetEntity(health.TargetEntity);
        var hasPatient = health.TargetEntity.HasValue && maybePatient != null;
        _ejectPatientBtn.Disabled = !hasPatient || !state.Powered || state.Locked;
        _patientLabel.Text = hasPatient
            ? $"Occupant: {_entMan.GetComponent<MetaDataComponent>(maybePatient!.Value).EntityName}{(state.Locked ? " [LOCKED]" : string.Empty)}"
            : "Occupant: None";
        _patientTempLabel.Visible = hasPatient;
        _patientDamageLabel.Visible = hasPatient;
        if (hasPatient)
        {
            _patientTempLabel.Text = $"Body Temp: {health.Temperature:0.0} K ({TemperatureHelpers.KelvinToCelsius(health.Temperature):0.0} °C)";
            _patientDamageLabel.Text = state.HasDamage ? "Status: Patient has active damage" : "Status: No damage detected";
            _patientDamageLabel.FontColorOverride = state.HasDamage ? Color.Orange : Color.LightGreen;
        }

        // Reagents
        float? lowestTempRequirement = null;
        string? lowestTempReagentName = null;
        var availableQuantity = FixedPoint2.Zero;
        var injectingQuantity = state.Injecting?.Aggregate(FixedPoint2.Zero, (sum, r) => sum + r.Quantity) ?? FixedPoint2.Zero;
        var hasBeaker = state.Beaker != null;

        _beakerBox.RemoveAllChildren();
        if (hasBeaker)
        {
            foreach (var (reagent, quantity) in state.Beaker!)
            {
                availableQuantity += quantity;
                var reagentProto = _proto.Index<ReagentPrototype>(reagent.Prototype);
                _beakerBox.AddChild(new ContentLabel
                {
                    Text = $"  • {reagentProto.LocalizedName}: {quantity}u",
                    FontColorOverride = reagentProto.SubstanceColor
                });

                var req = TryFindMaxTemperatureRequirement(reagentProto);
                if (lowestTempRequirement == null || req < lowestTempRequirement)
                {
                    lowestTempRequirement = req;
                    lowestTempReagentName = reagentProto.LocalizedName;
                }
            }

            if (state.Beaker!.Count == 0)
                _beakerBox.AddChild(new ContentLabel { Text = "Beaker is empty." });
        }
        else
        {
            _beakerBox.AddChild(new ContentLabel { Text = "No beaker inserted." });
        }

        if (injectingQuantity > FixedPoint2.Zero)
        {
            _beakerBox.AddChild(new ContentLabel
            {
                Text = $"Injecting buffer: {injectingQuantity}u",
                FontColorOverride = Color.MediumSpringGreen
            });
        }

        _ejectBeakerBtn.Disabled = !hasBeaker || !state.Powered;
        _inject1Btn.Disabled = !state.Powered || !hasPatient || availableQuantity < 0.1f;
        _inject5Btn.Disabled = !state.Powered || !hasPatient || availableQuantity <= 1;
        _inject10Btn.Disabled = !state.Powered || !hasPatient || availableQuantity <= 5;
        _inject20Btn.Disabled = !state.Powered || !hasPatient || availableQuantity <= 10;

        // Warnings & Checklist
        var hasCorrectTemperature = lowestTempRequirement == null || lowestTempRequirement > gasMix.Temperature;
        if (!hasCorrectPressure)
        {
            _atmosWarningLabel.Text = "WARNING: Chamber pressure too low!";
            _atmosWarningLabel.Visible = true;
        }
        else if (!hasCorrectTemperature && lowestTempReagentName != null)
        {
            _atmosWarningLabel.Text = $"WARNING: Temperature too high for {lowestTempReagentName} (max {lowestTempRequirement:0.0} K)!";
            _atmosWarningLabel.Visible = true;
        }
        else
        {
            _atmosWarningLabel.Visible = false;
        }

        const float fallbackTemperatureRequirement = Atmospherics.T0C;
        var hasTemperatureCheck = hasGas && hasCorrectTemperature &&
                                  (lowestTempRequirement != null || gasMix.Temperature < fallbackTemperatureRequirement);
        var hasChemicals = hasBeaker && (injectingQuantity + availableQuantity > FixedPoint2.Zero);

        SetCheckLabel(_pressureCheckLabel, "Pressure", hasCorrectPressure);
        SetCheckLabel(_chemicalsCheckLabel, "Chemicals", hasChemicals);
        SetCheckLabel(_temperatureCheckLabel, "Temperature", hasTemperatureCheck);

        var isReady = state.Powered && hasCorrectPressure && hasChemicals && hasTemperatureCheck;
        var isCooling = lowestTempRequirement != null && hasPatient && health.Temperature > lowestTempRequirement;
        var isInjecting = injectingQuantity > FixedPoint2.Zero;

        _statusBanner.Text = !state.Powered ? "Status: Unpowered"
            : !isReady ? "Status: Not Ready"
            : isCooling ? "Status: Cooling Patient"
            : isInjecting ? "Status: Injecting"
            : hasPatient ? "Status: Ready to Inject"
            : "Status: Ready for Patient";
        _statusBanner.FontColorOverride = isReady ? Color.DeepSkyBlue : Color.Orange;
    }

    private static void SetCheckLabel(ContentLabel label, string name, bool ok)
    {
        label.Text = ok ? $"[OK] {name}" : $"[FAIL] {name}";
        label.FontColorOverride = ok ? Color.LightGreen : Color.Orange;
    }

    private static float? TryFindMaxTemperatureRequirement(ReagentPrototype reagentProto)
    {
        if (reagentProto.Metabolisms == null)
            return null;

        float? result = null;
        foreach (var (_, metabolism) in reagentProto.Metabolisms.Metabolisms)
        {
            foreach (var effect in metabolism.Effects)
            {
                if (effect.Conditions == null)
                    continue;

                foreach (var condition in effect.Conditions)
                {
                    if (condition is TemperatureCondition tempCondition &&
                        float.IsFinite(tempCondition.Max) &&
                        (result == null || tempCondition.Max < result))
                    {
                        result = tempCondition.Max;
                    }
                }
            }
        }

        return result;
    }
}
