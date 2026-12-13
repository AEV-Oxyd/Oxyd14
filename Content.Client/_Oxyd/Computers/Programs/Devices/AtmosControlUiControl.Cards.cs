using System.Globalization;
using System.Linq;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Monitor;
using Content.Shared.Atmos.Piping.Unary.Components;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

public sealed partial class AtmosControlUiControl
{
    private sealed class VentCardView
    {
        public ContentPanelContainer Root { get; }

        private readonly int _addressId;
        private readonly Action<BoundUserInterfaceMessage> _send;
        private readonly ContentLabel _titleLabel;
        private readonly ContentButton _powerBtn;
        private readonly ContentButton _dirBtn;
        private readonly ContentButton _saveTplBtn;
        private readonly ContentButton _applyTplBtn;
        private readonly ContentButton _copyAllBtn;
        private readonly ContentButton _extChkBtn;
        private readonly ScrollNumberChip _extChip;
        private readonly ContentButton _intChkBtn;
        private readonly ScrollNumberChip _intChip;

        private string _displayAddress;
        private bool _curEnabled;
        private VentPumpDirection _curDir;
        private VentPressureBound _curChecks;
        private float _curExt;
        private float _curInt;
        private AtmosTemplateEntryDto? _activeTemplate;

        public VentCardView(AtmosVentEntryDto initial, Action<BoundUserInterfaceMessage> send)
        {
            _addressId = initial.AddressId;
            _displayAddress = initial.DisplayAddress;
            _send = send;
            _curEnabled = initial.Enabled;
            _curDir = initial.PumpDirection;
            _curChecks = initial.PressureChecks;
            _curExt = initial.ExternalPressureBound;
            _curInt = initial.InternalPressureBound;

            Root = CreateDeviceCard("AtmosVentCard", Color.FromHex("#0D1C28"), Color.FromHex("#24607A"));
            var box = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            var header = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
            _titleLabel = new ContentLabel
            {
                Text = $"VENT {initial.DisplayAddress}",
                MinWidth = 104,
                MaxWidth = 104,
                ClipText = true,
                WordWrap = false,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#66E6FF")
            };
            header.AddChild(_titleLabel);

            _powerBtn = new ContentButton { Name = "AtmosVentPowerButton", MinWidth = 44, MaxWidth = 44 };
            _powerBtn.OnPressed += _ => SendVent(enabled: !_curEnabled);
            header.AddChild(_powerBtn);

            _dirBtn = new ContentButton { Name = "AtmosVentDirectionButton", MinWidth = 84, MaxWidth = 84 };
            _dirBtn.OnPressed += _ => SendVent(dir: _curDir == VentPumpDirection.Releasing
                ? VentPumpDirection.Siphoning
                : VentPumpDirection.Releasing);
            header.AddChild(_dirBtn);

            _saveTplBtn = new ContentButton { Name = "AtmosSaveVentTemplateButton", Text = "Save Tpl", MinWidth = 68, MaxWidth = 68 };
            _saveTplBtn.OnPressed += _ =>
            {
                FlushPending();
                var snap = new AtmosVentEntryDto(_addressId, _displayAddress, _curEnabled, _curDir, _curChecks, _curExt, _curInt);
                _send(new AtmosSaveTemplateMessage("Vent", AtmosTemplateKind.Vent, vent: snap));
            };
            header.AddChild(_saveTplBtn);

            _applyTplBtn = new ContentButton { Name = "AtmosApplyVentTemplateButton", Text = "Apply Tpl", MinWidth = 68, MaxWidth = 68, Visible = false };
            _applyTplBtn.OnPressed += _ =>
            {
                if (_activeTemplate is { Kind: AtmosTemplateKind.Vent } tpl)
                {
                    ClearLocalHolds();
                    _send(new AtmosApplyTemplateMessage(tpl.Name, AtmosTemplateKind.Vent, _addressId, applyToAll: false));
                }
            };
            header.AddChild(_applyTplBtn);

            _copyAllBtn = new ContentButton { Name = "AtmosCopyVentAllButton", Text = "Copy All", MinWidth = 68, MaxWidth = 68 };
            _copyAllBtn.OnPressed += _ =>
            {
                FlushPending();
                SendVent(applyAll: true);
            };
            header.AddChild(_copyAllBtn);
            box.AddChild(header);

            var settingsRow = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };
            _extChkBtn = new ContentButton { Name = "AtmosVentExtCheckButton", MinWidth = 104, MaxWidth = 104 };
            _extChkBtn.OnPressed += _ => SendVent(checks: _curChecks ^ VentPressureBound.ExternalBound);
            settingsRow.AddChild(_extChkBtn);

            _extChip = new ScrollNumberChip("Ext", initial.ExternalPressureBound, 0f, Atmospherics.OneAtmosphere * 50f, 5f, " kPa", "0.#")
            {
                Name = "AtmosVentExtBoundChip",
                MinWidth = 114,
                MaxWidth = 114
            };
            _extChip.OnValueChanged += (_, v) => _curExt = v;
            _extChip.OnValueCommitted += (_, v) => SendVent(extBound: v);
            settingsRow.AddChild(_extChip);

            _intChkBtn = new ContentButton { Name = "AtmosVentIntCheckButton", MinWidth = 104, MaxWidth = 104 };
            _intChkBtn.OnPressed += _ => SendVent(checks: _curChecks ^ VentPressureBound.InternalBound);
            settingsRow.AddChild(_intChkBtn);

            _intChip = new ScrollNumberChip("Int", initial.InternalPressureBound, 0f, Atmospherics.OneAtmosphere * 50f, 5f, " kPa", "0.#")
            {
                Name = "AtmosVentIntBoundChip",
                MinWidth = 114,
                MaxWidth = 114
            };
            _intChip.OnValueChanged += (_, v) => _curInt = v;
            _intChip.OnValueCommitted += (_, v) => SendVent(intBound: v);
            settingsRow.AddChild(_intChip);

            box.AddChild(settingsRow);
            Root.AddChild(box);
        }

        public void ClearLocalHolds()
        {
            _extChip.ClearLocalHold();
            _intChip.ClearLocalHold();
        }

        public void FlushPending()
        {
            _extChip.FlushPending();
            _intChip.FlushPending();
        }

        private void SendVent(
            bool? enabled = null,
            VentPumpDirection? dir = null,
            VentPressureBound? checks = null,
            float? extBound = null,
            float? intBound = null,
            bool applyAll = false)
        {
            if (enabled is { } e) _curEnabled = e;
            if (dir is { } d) _curDir = d;
            if (checks is { } c) _curChecks = c;
            if (extBound is { } ext) _curExt = ext;
            if (intBound is { } i) _curInt = i;

            _send(new AtmosUpdateVentMessage(
                _addressId,
                _curEnabled,
                _curDir,
                _curChecks,
                _curExt,
                _curInt,
                applyAll));
        }

        public void UpdateFromServer(AtmosVentEntryDto vent, bool locked, AtmosTemplateEntryDto? activeTpl)
        {
            _displayAddress = vent.DisplayAddress;
            _activeTemplate = activeTpl;
            _curEnabled = vent.Enabled;
            _curDir = vent.PumpDirection;
            _curChecks = vent.PressureChecks;

            _titleLabel.Text = $"VENT {vent.DisplayAddress}";

            _powerBtn.Text = vent.Enabled ? "ON" : "OFF";
            _powerBtn.Pressed = vent.Enabled;
            _powerBtn.Disabled = locked;

            _dirBtn.Text = vent.PumpDirection == VentPumpDirection.Releasing ? "Releasing" : "Siphoning";
            _dirBtn.Pressed = vent.PumpDirection == VentPumpDirection.Siphoning;
            _dirBtn.Disabled = locked;

            _saveTplBtn.Disabled = locked;
            _applyTplBtn.Visible = activeTpl is { Kind: AtmosTemplateKind.Vent };
            _applyTplBtn.Disabled = locked;
            _copyAllBtn.Disabled = locked;

            var hasExt = (vent.PressureChecks & VentPressureBound.ExternalBound) != 0;
            var hasInt = (vent.PressureChecks & VentPressureBound.InternalBound) != 0;

            _extChkBtn.Text = hasExt ? "Ext Check: ON" : "Ext Check: OFF";
            _extChkBtn.Pressed = hasExt;
            _extChkBtn.Disabled = locked;

            _intChkBtn.Text = hasInt ? "Int Check: ON" : "Int Check: OFF";
            _intChkBtn.Pressed = hasInt;
            _intChkBtn.Disabled = locked;

            _extChip.Disabled = locked;
            _extChip.ApplyServerValue(true, vent.ExternalPressureBound);
            _curExt = _extChip.Value;

            _intChip.Disabled = locked;
            _intChip.ApplyServerValue(true, vent.InternalPressureBound);
            _curInt = _intChip.Value;
        }
    }

    private sealed class ScrubberCardView
    {
        public ContentPanelContainer Root { get; }

        private readonly int _addressId;
        private readonly Action<BoundUserInterfaceMessage> _send;
        private readonly ContentLabel _titleLabel;
        private readonly ContentButton _powerBtn;
        private readonly ContentButton _dirBtn;
        private readonly ContentButton _wideBtn;
        private readonly ScrollNumberChip _rateChip;
        private readonly ContentButton _saveTplBtn;
        private readonly ContentButton _applyTplBtn;
        private readonly ContentButton _copyAllBtn;
        private readonly Dictionary<Gas, ContentButton> _gasButtons = new();
        private readonly ContentButton _allGasesBtn;
        private readonly ContentButton _noneGasesBtn;
        private readonly ContentButton _defaultGasesBtn;

        private string _displayAddress;
        private bool _curEnabled;
        private ScrubberPumpDirection _curDir;
        private float _curRate;
        private bool _curWideNet;
        private bool _panicWireCut;
        private List<Gas> _curGases;
        private AtmosTemplateEntryDto? _activeTemplate;

        public ScrubberCardView(AtmosScrubberEntryDto initial, Action<BoundUserInterfaceMessage> send)
        {
            _addressId = initial.AddressId;
            _displayAddress = initial.DisplayAddress;
            _send = send;
            _curEnabled = initial.Enabled;
            _curDir = initial.PumpDirection;
            _curRate = initial.VolumeRate;
            _curWideNet = initial.WideNet;
            _panicWireCut = initial.PanicWireCut;
            _curGases = new List<Gas>(initial.FilterGases);

            Root = CreateDeviceCard("AtmosScrubberCard", Color.FromHex("#121A26"), Color.FromHex("#48628A"));
            var box = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            var header = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
            _titleLabel = new ContentLabel
            {
                Text = $"SCRUBBER {initial.DisplayAddress}",
                MinWidth = 116,
                MaxWidth = 116,
                ClipText = true,
                WordWrap = false,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#99CCFF")
            };
            header.AddChild(_titleLabel);

            _powerBtn = new ContentButton { Name = "AtmosScrubberPowerButton", MinWidth = 44, MaxWidth = 44 };
            _powerBtn.OnPressed += _ => SendScrubber(enabled: !_curEnabled);
            header.AddChild(_powerBtn);

            _dirBtn = new ContentButton { Name = "AtmosScrubberDirectionButton", MinWidth = 84, MaxWidth = 84 };
            _dirBtn.OnPressed += _ => SendScrubber(dir: _curDir == ScrubberPumpDirection.Scrubbing
                ? ScrubberPumpDirection.Siphoning
                : ScrubberPumpDirection.Scrubbing);
            header.AddChild(_dirBtn);

            _wideBtn = new ContentButton { Name = "AtmosScrubberWideNetButton", MinWidth = 96, MaxWidth = 96 };
            _wideBtn.OnPressed += _ => SendScrubber(wideNet: !_curWideNet);
            header.AddChild(_wideBtn);

            _rateChip = new ScrollNumberChip("Rate", initial.VolumeRate, 0f, Atmospherics.MaxTransferRate, 10f, " L/s", "0")
            {
                Name = "AtmosScrubberRateChip",
                MinWidth = 104,
                MaxWidth = 104
            };
            _rateChip.OnValueChanged += (_, v) => _curRate = v;
            _rateChip.OnValueCommitted += (_, v) => SendScrubber(rate: v);
            header.AddChild(_rateChip);

            _saveTplBtn = new ContentButton { Name = "AtmosSaveScrubberTemplateButton", Text = "Save Tpl", MinWidth = 68, MaxWidth = 68 };
            _saveTplBtn.OnPressed += _ =>
            {
                FlushPending();
                var snap = new AtmosScrubberEntryDto(
                    _addressId,
                    _displayAddress,
                    _curEnabled,
                    _curDir,
                    _curRate,
                    _curWideNet,
                    _panicWireCut,
                    new List<Gas>(_curGases));
                _send(new AtmosSaveTemplateMessage("Scrubber", AtmosTemplateKind.Scrubber, scrubber: snap));
            };
            header.AddChild(_saveTplBtn);

            _applyTplBtn = new ContentButton { Name = "AtmosApplyScrubberTemplateButton", Text = "Apply Tpl", MinWidth = 68, MaxWidth = 68, Visible = false };
            _applyTplBtn.OnPressed += _ =>
            {
                if (_activeTemplate is { Kind: AtmosTemplateKind.Scrubber } tpl)
                {
                    ClearLocalHolds();
                    _send(new AtmosApplyTemplateMessage(tpl.Name, AtmosTemplateKind.Scrubber, _addressId, applyToAll: false));
                }
            };
            header.AddChild(_applyTplBtn);

            _copyAllBtn = new ContentButton { Name = "AtmosCopyScrubberAllButton", Text = "Copy All", MinWidth = 68, MaxWidth = 68 };
            _copyAllBtn.OnPressed += _ =>
            {
                FlushPending();
                SendScrubber(applyAll: true);
            };
            header.AddChild(_copyAllBtn);
            box.AddChild(header);

            var filterRow = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
            var allGases = Enum.GetValues<Gas>();
            foreach (var gas in allGases)
            {
                var capturedGas = gas;
                var gBtn = new ContentButton
                {
                    Name = $"AtmosScrubberGas_{gas}",
                    Text = FormatGasShort(gas),
                    MinWidth = 44,
                    MaxWidth = 44,
                    ToolTip = $"Toggle filtering {gas}"
                };
                gBtn.OnPressed += _ =>
                {
                    var updated = new List<Gas>(_curGases);
                    if (updated.Contains(capturedGas))
                        updated.Remove(capturedGas);
                    else
                        updated.Add(capturedGas);
                    SendScrubber(gases: updated);
                };
                _gasButtons[gas] = gBtn;
                filterRow.AddChild(gBtn);
            }

            _allGasesBtn = new ContentButton { Text = "All", MinWidth = 34 };
            _allGasesBtn.OnPressed += _ => SendScrubber(gases: allGases.ToList());
            filterRow.AddChild(_allGasesBtn);

            _noneGasesBtn = new ContentButton { Text = "None", MinWidth = 44 };
            _noneGasesBtn.OnPressed += _ => SendScrubber(gases: new List<Gas>());
            filterRow.AddChild(_noneGasesBtn);

            _defaultGasesBtn = new ContentButton { Text = "Default", MinWidth = 56 };
            _defaultGasesBtn.OnPressed += _ => SendScrubber(gases: GasVentScrubberData.DefaultFilterGases.ToList());
            filterRow.AddChild(_defaultGasesBtn);

            box.AddChild(filterRow);
            Root.AddChild(box);
        }

        public void ClearLocalHolds()
        {
            _rateChip.ClearLocalHold();
        }

        public void FlushPending()
        {
            _rateChip.FlushPending();
        }

        private void SendScrubber(
            bool? enabled = null,
            ScrubberPumpDirection? dir = null,
            float? rate = null,
            bool? wideNet = null,
            List<Gas>? gases = null,
            bool applyAll = false)
        {
            if (enabled is { } e) _curEnabled = e;
            if (dir is { } d) _curDir = d;
            if (rate is { } r) _curRate = r;
            if (wideNet is { } w) _curWideNet = w;
            if (gases != null) _curGases = new List<Gas>(gases);

            _send(new AtmosUpdateScrubberMessage(
                _addressId,
                _curEnabled,
                _curDir,
                _curRate,
                _curWideNet,
                new List<Gas>(_curGases),
                applyAll));
        }

        public void UpdateFromServer(AtmosScrubberEntryDto scrubber, bool locked, AtmosTemplateEntryDto? activeTpl)
        {
            _displayAddress = scrubber.DisplayAddress;
            _activeTemplate = activeTpl;
            _curEnabled = scrubber.Enabled;
            _curDir = scrubber.PumpDirection;
            _curWideNet = scrubber.WideNet;
            _panicWireCut = scrubber.PanicWireCut;
            _curGases = new List<Gas>(scrubber.FilterGases);

            _titleLabel.Text = $"SCRUBBER {scrubber.DisplayAddress}";

            _powerBtn.Text = scrubber.Enabled ? "ON" : "OFF";
            _powerBtn.Pressed = scrubber.Enabled;
            _powerBtn.Disabled = locked;

            _dirBtn.Text = scrubber.PumpDirection == ScrubberPumpDirection.Scrubbing ? "Scrubbing" : "Siphoning";
            _dirBtn.Pressed = scrubber.PumpDirection == ScrubberPumpDirection.Siphoning;
            _dirBtn.Disabled = locked || scrubber.PanicWireCut;

            _wideBtn.Text = scrubber.WideNet ? "WideNet: ON" : "WideNet: OFF";
            _wideBtn.Pressed = scrubber.WideNet;
            _wideBtn.Disabled = locked;

            _rateChip.Disabled = locked;
            _rateChip.ApplyServerValue(true, scrubber.VolumeRate);
            _curRate = _rateChip.Value;

            _saveTplBtn.Disabled = locked;
            _applyTplBtn.Visible = activeTpl is { Kind: AtmosTemplateKind.Scrubber };
            _applyTplBtn.Disabled = locked;
            _copyAllBtn.Disabled = locked;

            foreach (var (gas, btn) in _gasButtons)
            {
                btn.Pressed = scrubber.FilterGases.Contains(gas);
                btn.Disabled = locked;
            }

            _allGasesBtn.Disabled = locked;
            _noneGasesBtn.Disabled = locked;
            _defaultGasesBtn.Disabled = locked;
        }
    }

    private sealed class ThresholdRowView
    {
        public const float MetricColumnWidth = 86f;
        public const float ToggleColumnWidth = 42f;
        public const float BoundColumnWidth = 84f;

        public ContentBoxContainer Root { get; }

        private readonly ContentLabel _nameLabel;
        private readonly ContentButton _enableBtn;
        private readonly ScrollNumberChip _loDngChip;
        private readonly ScrollNumberChip _loWrnChip;
        private readonly ScrollNumberChip _hiWrnChip;
        private readonly ScrollNumberChip _hiDngChip;
        private readonly Func<float, float> _toDisplay;
        private readonly Func<float, float> _fromDisplay;
        private readonly Action<AtmosThresholdDto> _onChanged;

        private AtmosThresholdDto _cur;

        public AtmosThresholdDto CurrentThreshold => _cur;

        public static ContentBoxContainer CreateHeaderRow()
        {
            var row = new ContentBoxContainer
            {
                Name = "AtmosThresholdHeaderRow",
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            ContentLabel MakeColHeader(string text, float width, Color color, HAlignment align = HAlignment.Center) => new()
            {
                Text = text,
                MinWidth = width,
                MaxWidth = width,
                ClipText = true,
                WordWrap = false,
                TextAlignment = align,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = color
            };

            row.AddChild(MakeColHeader("Metric", MetricColumnWidth, Color.FromHex("#88AAB8"), HAlignment.Left));
            row.AddChild(MakeColHeader("State", ToggleColumnWidth, Color.FromHex("#88AAB8")));
            row.AddChild(MakeColHeader("Lo Danger", BoundColumnWidth, Color.FromHex("#FF8888")));
            row.AddChild(MakeColHeader("Lo Warn", BoundColumnWidth, Color.FromHex("#FFD166")));
            row.AddChild(MakeColHeader("Hi Warn", BoundColumnWidth, Color.FromHex("#FFD166")));
            row.AddChild(MakeColHeader("Hi Danger", BoundColumnWidth, Color.FromHex("#FF8888")));
            return row;
        }

        public ThresholdRowView(
            string label,
            AtmosThresholdDto initial,
            string unit,
            string format,
            float displayMin,
            float displayMax,
            float step,
            Func<float, float> toDisplay,
            Func<float, float> fromDisplay,
            Action<AtmosThresholdDto> onChanged)
        {
            _cur = initial;
            _toDisplay = toDisplay;
            _fromDisplay = fromDisplay;
            _onChanged = onChanged;

            Root = new ContentBoxContainer
            {
                Name = "AtmosThresholdRow",
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            _nameLabel = new ContentLabel
            {
                Text = label,
                MinWidth = MetricColumnWidth,
                MaxWidth = MetricColumnWidth,
                ClipText = true,
                WordWrap = false,
                VerticalAlignment = VAlignment.Center
            };
            Root.AddChild(_nameLabel);

            _enableBtn = new ContentButton
            {
                MinWidth = ToggleColumnWidth,
                MaxWidth = ToggleColumnWidth
            };
            _enableBtn.OnPressed += _ =>
            {
                _cur = new AtmosThresholdDto(
                    !_cur.Ignore,
                    _cur.LowerDangerEnabled, _cur.LowerDanger,
                    _cur.LowerWarningEnabled, _cur.LowerWarning,
                    _cur.UpperWarningEnabled, _cur.UpperWarning,
                    _cur.UpperDangerEnabled, _cur.UpperDanger);
                _onChanged(_cur);
            };
            Root.AddChild(_enableBtn);

            ScrollNumberChip MakeBound(
                string bLabel,
                bool bEnabled,
                float rawVal,
                Color accent,
                Func<AtmosThresholdDto, bool, float, AtmosThresholdDto> apply)
            {
                var dispVal = Math.Clamp(toDisplay(rawVal), displayMin, displayMax);
                var chip = new ScrollNumberChip(
                    bLabel,
                    dispVal,
                    displayMin,
                    displayMax,
                    step,
                    unit,
                    format,
                    optionalEnabled: true,
                    boundEnabled: bEnabled,
                    enableDefaultValue: dispVal > displayMin ? dispVal : Math.Clamp(displayMin + step, displayMin, displayMax))
                {
                    AccentColor = accent,
                    ShowLabelPrefix = false,
                    MinWidth = BoundColumnWidth,
                    MaxWidth = BoundColumnWidth
                };
                chip.OnValueChanged += (en, dv) => _cur = apply(_cur, en, _fromDisplay(dv));
                chip.OnValueCommitted += (en, dv) =>
                {
                    _cur = apply(_cur, en, _fromDisplay(dv));
                    _onChanged(_cur);
                };
                Root.AddChild(chip);
                return chip;
            }

            _loDngChip = MakeBound("Lo Dng", initial.LowerDangerEnabled, initial.LowerDanger, Color.FromHex("#FF6666"),
                (t, en, v) => new AtmosThresholdDto(t.Ignore, en, v, t.LowerWarningEnabled, t.LowerWarning, t.UpperWarningEnabled, t.UpperWarning, t.UpperDangerEnabled, t.UpperDanger));

            _loWrnChip = MakeBound("Lo Wrn", initial.LowerWarningEnabled, initial.LowerWarning, Color.FromHex("#FFD166"),
                (t, en, v) => new AtmosThresholdDto(t.Ignore, t.LowerDangerEnabled, t.LowerDanger, en, v, t.UpperWarningEnabled, t.UpperWarning, t.UpperDangerEnabled, t.UpperDanger));

            _hiWrnChip = MakeBound("Hi Wrn", initial.UpperWarningEnabled, initial.UpperWarning, Color.FromHex("#FFD166"),
                (t, en, v) => new AtmosThresholdDto(t.Ignore, t.LowerDangerEnabled, t.LowerDanger, t.LowerWarningEnabled, t.LowerWarning, en, v, t.UpperDangerEnabled, t.UpperDanger));

            _hiDngChip = MakeBound("Hi Dng", initial.UpperDangerEnabled, initial.UpperDanger, Color.FromHex("#FF6666"),
                (t, en, v) => new AtmosThresholdDto(t.Ignore, t.LowerDangerEnabled, t.LowerDanger, t.LowerWarningEnabled, t.LowerWarning, t.UpperWarningEnabled, t.UpperWarning, en, v));
        }

        public void ClearLocalHolds()
        {
            _loDngChip.ClearLocalHold();
            _loWrnChip.ClearLocalHold();
            _hiWrnChip.ClearLocalHold();
            _hiDngChip.ClearLocalHold();
        }

        public void FlushPending()
        {
            _loDngChip.FlushPending();
            _loWrnChip.FlushPending();
            _hiWrnChip.FlushPending();
            _hiDngChip.FlushPending();
        }

        public void UpdateFromServer(string label, AtmosThresholdDto thr, bool locked)
        {
            _nameLabel.Text = label;
            _nameLabel.FontColorOverride = thr.Ignore ? Color.FromHex("#6B7C8C") : Color.FromHex("#CFEAF5");

            _enableBtn.Text = thr.Ignore ? "OFF" : "ON";
            _enableBtn.Pressed = !thr.Ignore;
            _enableBtn.Disabled = locked;

            _loDngChip.Disabled = locked;
            _loDngChip.ApplyServerValue(thr.LowerDangerEnabled, _toDisplay(thr.LowerDanger));

            _loWrnChip.Disabled = locked;
            _loWrnChip.ApplyServerValue(thr.LowerWarningEnabled, _toDisplay(thr.LowerWarning));

            _hiWrnChip.Disabled = locked;
            _hiWrnChip.ApplyServerValue(thr.UpperWarningEnabled, _toDisplay(thr.UpperWarning));

            _hiDngChip.Disabled = locked;
            _hiDngChip.ApplyServerValue(thr.UpperDangerEnabled, _toDisplay(thr.UpperDanger));

            _cur = new AtmosThresholdDto(
                thr.Ignore,
                _loDngChip.BoundEnabled, _loDngChip.HasLocalOverride ? _fromDisplay(_loDngChip.Value) : thr.LowerDanger,
                _loWrnChip.BoundEnabled, _loWrnChip.HasLocalOverride ? _fromDisplay(_loWrnChip.Value) : thr.LowerWarning,
                _hiWrnChip.BoundEnabled, _hiWrnChip.HasLocalOverride ? _fromDisplay(_hiWrnChip.Value) : thr.UpperWarning,
                _hiDngChip.BoundEnabled, _hiDngChip.HasLocalOverride ? _fromDisplay(_hiDngChip.Value) : thr.UpperDanger);
        }
    }

    private sealed class SensorCardView
    {
        public ContentPanelContainer Root { get; }

        private readonly int _addressId;
        private readonly Action<BoundUserInterfaceMessage> _send;
        private readonly StyleBoxFlat _cardStyle;
        private readonly ContentLabel _titleLabel;
        private readonly ContentButton _saveTplBtn;
        private readonly ContentButton _applyTplBtn;
        private readonly ContentBoxContainer _rowsBox;
        private readonly ThresholdRowView _pressureRow;
        private readonly ThresholdRowView _tempRow;
        private readonly Dictionary<Gas, ThresholdRowView> _gasRows = new();

        private AtmosTemplateEntryDto? _activeTemplate;

        public SensorCardView(AtmosSensorEntryDto initial, Action<BoundUserInterfaceMessage> send)
        {
            _addressId = initial.AddressId;
            _send = send;

            _cardStyle = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1C1F"),
                BorderColor = Color.FromHex("#246E5A"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            };
            Root = new ContentPanelContainer
            {
                Name = "AtmosSensorCard",
                HorizontalExpand = true,
                PanelOverride = _cardStyle
            };

            _rowsBox = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            var header = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
            _titleLabel = new ContentLabel
            {
                WordWrap = false,
                VerticalAlignment = VAlignment.Center
            };
            header.AddChild(_titleLabel);

            _saveTplBtn = new ContentButton { Name = "AtmosSaveSensorTemplateButton", Text = "Save Tpl", MinWidth = 64 };
            header.AddChild(_saveTplBtn);

            _applyTplBtn = new ContentButton { Name = "AtmosApplySensorTemplateButton", Text = "Apply Tpl", Visible = false };
            _applyTplBtn.OnPressed += _ =>
            {
                if (_activeTemplate is { Kind: AtmosTemplateKind.Sensor } tpl)
                {
                    ClearLocalHolds();
                    _send(new AtmosApplyTemplateMessage(tpl.Name, AtmosTemplateKind.Sensor, _addressId, applyToAll: false));
                }
            };
            header.AddChild(_applyTplBtn);
            _rowsBox.AddChild(header);
            _rowsBox.AddChild(ThresholdRowView.CreateHeaderRow());

            _pressureRow = new ThresholdRowView(
                "Pressure",
                initial.PressureThreshold,
                unit: " kPa",
                format: "0",
                displayMin: 0f,
                displayMax: 5000f,
                step: 5f,
                toDisplay: v => v,
                fromDisplay: v => v,
                onChanged: updated => _send(new AtmosUpdateSensorThresholdMessage(
                    _addressId, AtmosMonitorThresholdType.Pressure, updated)));
            _rowsBox.AddChild(_pressureRow.Root);

            _tempRow = new ThresholdRowView(
                "Temp",
                initial.TemperatureThreshold,
                unit: " C",
                format: "0",
                displayMin: -270f,
                displayMax: 1000f,
                step: 5f,
                toDisplay: k => k - 273.15f,
                fromDisplay: c => MathF.Max(0.1f, c + 273.15f),
                onChanged: updated => _send(new AtmosUpdateSensorThresholdMessage(
                    _addressId, AtmosMonitorThresholdType.Temperature, updated)));
            _rowsBox.AddChild(_tempRow.Root);

            _saveTplBtn.OnPressed += _ =>
            {
                FlushPending();
                var gasMap = new Dictionary<Gas, AtmosThresholdDto>();
                foreach (var (g, r) in _gasRows)
                    gasMap[g] = r.CurrentThreshold;

                var tpl = new AtmosSensorTemplateDto(
                    _pressureRow.CurrentThreshold,
                    _tempRow.CurrentThreshold,
                    gasMap);
                _send(new AtmosSaveTemplateMessage("Sensor", AtmosTemplateKind.Sensor, sensor: tpl));
            };

            Root.AddChild(_rowsBox);
        }

        public void ClearLocalHolds()
        {
            _pressureRow.ClearLocalHolds();
            _tempRow.ClearLocalHolds();
            foreach (var r in _gasRows.Values)
                r.ClearLocalHolds();
        }

        public void FlushPending()
        {
            _pressureRow.FlushPending();
            _tempRow.FlushPending();
            foreach (var r in _gasRows.Values)
                r.FlushPending();
        }

        public void UpdateFromServer(AtmosSensorEntryDto sensor, bool locked, AtmosTemplateEntryDto? activeTpl)
        {
            _activeTemplate = activeTpl;

            _cardStyle.BorderColor = sensor.AlarmState switch
            {
                AtmosAlarmType.Danger => Color.FromHex("#B83B3B"),
                AtmosAlarmType.Warning => Color.FromHex("#B88B28"),
                _ => Color.FromHex("#246E5A")
            };

            var tempText = sensor.Temperature > 0.5f
                ? $"{(sensor.Temperature - 273.15f).ToString("0.0", CultureInfo.InvariantCulture)} C"
                : "-- C";
            _titleLabel.Text = $"SENSOR {sensor.DisplayAddress} [{sensor.AlarmState}] — {sensor.Pressure.ToString("0.0", CultureInfo.InvariantCulture)} kPa | {tempText}";
            _titleLabel.FontColorOverride = sensor.AlarmState switch
            {
                AtmosAlarmType.Danger => Color.FromHex("#FF7777"),
                AtmosAlarmType.Warning => Color.FromHex("#FFD166"),
                _ => Color.FromHex("#77FFBB")
            };

            _saveTplBtn.Disabled = locked;
            _applyTplBtn.Visible = activeTpl is { Kind: AtmosTemplateKind.Sensor };
            _applyTplBtn.Disabled = locked;

            _pressureRow.UpdateFromServer("Pressure", sensor.PressureThreshold, locked);
            _tempRow.UpdateFromServer("Temp", sensor.TemperatureThreshold, locked);

            var totalMoles = sensor.TotalMoles > 0f ? sensor.TotalMoles : 1f;
            foreach (var gas in Enum.GetValues<Gas>())
            {
                if (!sensor.GasThresholds.TryGetValue(gas, out var gThr))
                    continue;

                var moles = sensor.Gases.TryGetValue(gas, out var m) ? m : 0f;
                var pct = sensor.TotalMoles > 0f ? (moles / totalMoles) * 100f : 0f;
                var rowLabel = $"{FormatGasShort(gas)} ({pct:0.#}%)";

                if (!_gasRows.TryGetValue(gas, out var gRow))
                {
                    var capturedGas = gas;
                    gRow = new ThresholdRowView(
                        rowLabel,
                        gThr,
                        unit: "%",
                        format: "0",
                        displayMin: 0f,
                        displayMax: 100f,
                        step: 1f,
                        toDisplay: f => f * 100f,
                        fromDisplay: p => Math.Clamp(p / 100f, 0f, 1f),
                        onChanged: updated => _send(new AtmosUpdateSensorThresholdMessage(
                            _addressId, AtmosMonitorThresholdType.Gas, updated, capturedGas)));
                    _gasRows[gas] = gRow;
                    _rowsBox.AddChild(gRow.Root);
                }

                gRow.UpdateFromServer(rowLabel, gThr, locked);
            }
        }
    }
}
