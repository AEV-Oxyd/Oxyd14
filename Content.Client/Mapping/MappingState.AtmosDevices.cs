using System.Globalization;
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Piping.Unary.Components;
using Content.Shared.Mapping;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using static Content.Client.UserInterface.Controls.ContentButton;
using static Robust.Shared.Input.Binding.PointerInputCmdHandler;

namespace Content.Client.Mapping;

public sealed partial class MappingState
{
    private const float AtmosDragThresholdPxSq = 6f * 6f;

    private static readonly Color TriStateOffTint = Color.FromHex("#EF9A9A");
    private static readonly Color TriStateMixedTint = Color.FromHex("#FFD54F");
    private static readonly Color DirectionSiphonTint = Color.FromHex("#FFAB91");

    private enum GasFilterTriState : byte
    {
        Off = 0,
        On = 1,
        Mixed = 2,
    }

    // Box-drag state for selecting multiple vents/scrubbers in Atmos overlay
    private bool _atmosDragPending;
    private bool _atmosDragActive;
    private bool _atmosDragAdditive;
    private MapId _atmosDragMapId = MapId.Nullspace;
    private Vector2 _atmosDragStartWorld;
    private Vector2 _atmosDragLastWorld;
    private Vector2 _atmosDragStartScreen;

    // Draft form state for the currently selected vent(s) and/or scrubber(s)
    private int _lastAtmosDeviceRevision = -1;
    private (int VentCount, int ScrubberCount, int SharedNetId, int NetVentCount, int NetScrubberCount)? _lastAtmosQuickActionsKey;
    private int _selectedVentCount;
    private int _selectedScrubberCount;
    private string? _localAtmosValidationError;

    // Vent draft fields
    private bool? _ventDraftEnabled;
    private VentPumpDirection? _ventDraftDirection;
    private bool? _ventDraftExtCheck;
    private bool? _ventDraftIntCheck;
    private bool _ventDraftExtBoundMixed;
    private bool _ventDraftIntBoundMixed;
    private bool? _ventDraftLockoutOverride;

    // Scrubber draft fields
    private bool? _scrubberDraftEnabled;
    private ScrubberPumpDirection? _scrubberDraftDirection;
    private bool? _scrubberDraftWideNet;
    private bool _scrubberDraftRateMixed;
    private readonly Dictionary<Gas, GasFilterTriState> _scrubberDraftGases = new();
    private readonly Dictionary<Gas, int> _scrubberGasCounts = new();
    private readonly Dictionary<Gas, ContentButton> _atmosScrubberGasButtons = new();

    private void InitializeAtmosDeviceControls()
    {
        Screen.AtmosSelectNetVentsButton.OnPressed += OnAtmosSelectNetVentsPressed;
        Screen.AtmosSelectNetScrubbersButton.OnPressed += OnAtmosSelectNetScrubbersPressed;
        Screen.AtmosSelectNetAllDevicesButton.OnPressed += OnAtmosSelectNetAllDevicesPressed;

        Screen.AtmosVentEnabledButton.OnPressed += OnAtmosVentEnabledPressed;
        Screen.AtmosVentDirectionButton.OnPressed += OnAtmosVentDirectionPressed;
        Screen.AtmosVentExtCheckButton.OnPressed += OnAtmosVentExtCheckPressed;
        Screen.AtmosVentIntCheckButton.OnPressed += OnAtmosVentIntCheckPressed;
        Screen.AtmosVentLockoutOverrideButton.OnPressed += OnAtmosVentLockoutOverridePressed;
        Screen.AtmosVentPresetStandardButton.OnPressed += OnAtmosVentPresetStandardPressed;
        Screen.AtmosVentPresetSiphonButton.OnPressed += OnAtmosVentPresetSiphonPressed;
        Screen.AtmosVentPresetOffButton.OnPressed += OnAtmosVentPresetOffPressed;

        Screen.AtmosScrubberEnabledButton.OnPressed += OnAtmosScrubberEnabledPressed;
        Screen.AtmosScrubberDirectionButton.OnPressed += OnAtmosScrubberDirectionPressed;
        Screen.AtmosScrubberWideNetButton.OnPressed += OnAtmosScrubberWideNetPressed;
        Screen.AtmosScrubberGasesDefaultButton.OnPressed += OnAtmosScrubberGasesDefaultPressed;
        Screen.AtmosScrubberGasesAllButton.OnPressed += OnAtmosScrubberGasesAllPressed;
        Screen.AtmosScrubberGasesNoneButton.OnPressed += OnAtmosScrubberGasesNonePressed;

        Screen.AtmosApplyDeviceConfigButton.OnPressed += OnAtmosApplyDeviceConfigPressed;

        Screen.AtmosVentExtBoundInput.OnTextEntered += _ => Screen.AtmosVentExtBoundInput.ReleaseKeyboardFocus();
        Screen.AtmosVentIntBoundInput.OnTextEntered += _ => Screen.AtmosVentIntBoundInput.ReleaseKeyboardFocus();
        Screen.AtmosScrubberRateInput.OnTextEntered += _ => Screen.AtmosScrubberRateInput.ReleaseKeyboardFocus();

        _atmosScrubberGasButtons.Clear();
        Screen.AtmosScrubberGasesWrap.RemoveAllChildren();
        foreach (var gas in Enum.GetValues<Gas>())
        {
            var capturedGas = gas;
            var btn = new ContentButton
            {
                Text = FormatAtmosGasShort(gas),
                MinHeight = 22,
                MinWidth = 46,
                ToolTip = $"Toggle filtering {gas}",
            };
            btn.Label.Margin = new Thickness(5, 2);
            btn.OnPressed += _ => OnAtmosScrubberGasToggled(capturedGas);
            _atmosScrubberGasButtons[gas] = btn;
            Screen.AtmosScrubberGasesWrap.AddChild(btn);
        }
    }

    private void ShutdownAtmosDeviceControls()
    {
        CancelAtmosBoxDrag();
        ResetAtmosDevicePanelTracking();

        Screen.AtmosSelectNetVentsButton.OnPressed -= OnAtmosSelectNetVentsPressed;
        Screen.AtmosSelectNetScrubbersButton.OnPressed -= OnAtmosSelectNetScrubbersPressed;
        Screen.AtmosSelectNetAllDevicesButton.OnPressed -= OnAtmosSelectNetAllDevicesPressed;

        Screen.AtmosVentEnabledButton.OnPressed -= OnAtmosVentEnabledPressed;
        Screen.AtmosVentDirectionButton.OnPressed -= OnAtmosVentDirectionPressed;
        Screen.AtmosVentExtCheckButton.OnPressed -= OnAtmosVentExtCheckPressed;
        Screen.AtmosVentIntCheckButton.OnPressed -= OnAtmosVentIntCheckPressed;
        Screen.AtmosVentLockoutOverrideButton.OnPressed -= OnAtmosVentLockoutOverridePressed;
        Screen.AtmosVentPresetStandardButton.OnPressed -= OnAtmosVentPresetStandardPressed;
        Screen.AtmosVentPresetSiphonButton.OnPressed -= OnAtmosVentPresetSiphonPressed;
        Screen.AtmosVentPresetOffButton.OnPressed -= OnAtmosVentPresetOffPressed;

        Screen.AtmosScrubberEnabledButton.OnPressed -= OnAtmosScrubberEnabledPressed;
        Screen.AtmosScrubberDirectionButton.OnPressed -= OnAtmosScrubberDirectionPressed;
        Screen.AtmosScrubberWideNetButton.OnPressed -= OnAtmosScrubberWideNetPressed;
        Screen.AtmosScrubberGasesDefaultButton.OnPressed -= OnAtmosScrubberGasesDefaultPressed;
        Screen.AtmosScrubberGasesAllButton.OnPressed -= OnAtmosScrubberGasesAllPressed;
        Screen.AtmosScrubberGasesNoneButton.OnPressed -= OnAtmosScrubberGasesNonePressed;

        Screen.AtmosApplyDeviceConfigButton.OnPressed -= OnAtmosApplyDeviceConfigPressed;

        _atmosScrubberGasButtons.Clear();
    }

    private void ResetAtmosDevicePanelTracking()
    {
        _lastAtmosDeviceRevision = -1;
        _lastAtmosQuickActionsKey = null;
        _selectedVentCount = 0;
        _selectedScrubberCount = 0;
        _localAtmosValidationError = null;
    }

    private void BeginAtmosBoxDrag(MapId mapId, Vector2 startWorld, Vector2 startScreen, bool additive)
    {
        _atmosDragPending = true;
        _atmosDragActive = false;
        _atmosDragAdditive = additive;
        _atmosDragMapId = mapId;
        _atmosDragStartWorld = startWorld;
        _atmosDragLastWorld = startWorld;
        _atmosDragStartScreen = startScreen;
        _networkOverlays.ClearAtmosDragSelectionBox();
    }

    private void UpdateAtmosBoxDrag()
    {
        if (!_atmosDragPending)
            return;

        if ((_networkOverlays.ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0 || IsMappingToolActive())
        {
            CancelAtmosBoxDrag();
            return;
        }

        if (_input.MouseScreenPosition is not { IsValid: true } mousePos)
            return;

        if (!_atmosDragActive && (mousePos.Position - _atmosDragStartScreen).LengthSquared() < AtmosDragThresholdPxSq)
            return;

        var curMapCoords = Viewport.Viewport.PixelToMap(mousePos.Position);
        if (curMapCoords.MapId != _atmosDragMapId)
            return;

        _atmosDragActive = true;
        _atmosDragLastWorld = curMapCoords.Position;
        _networkOverlays.SetAtmosDragSelectionBox(_atmosDragMapId, BuildNormalizedBox(_atmosDragStartWorld, _atmosDragLastWorld));
    }

    private bool CompleteAtmosBoxDrag(in PointerInputCmdArgs args)
    {
        if (!_atmosDragPending)
            return false;

        var wasActive = _atmosDragActive;
        var additive = _atmosDragAdditive;
        var mapId = _atmosDragMapId;
        var startWorld = _atmosDragStartWorld;
        var lastWorld = _atmosDragLastWorld;
        var startScreen = _atmosDragStartScreen;

        CancelAtmosBoxDrag();

        if ((_networkOverlays.ActiveFlags & MappingNetworkOverlayFlags.Atmos) == 0 || IsMappingToolActive())
            return false;

        var upMapCoords = _transform.ToMapCoordinates(args.Coordinates);
        var dragged = wasActive || (args.ScreenCoordinates.Position - startScreen).LengthSquared() >= AtmosDragThresholdPxSq;

        if (dragged)
        {
            var endWorld = upMapCoords.MapId == mapId ? upMapCoords.Position : lastWorld;
            var box = BuildNormalizedBox(startWorld, endWorld);
            if (_networkOverlays.GasEditModeActive)
                _networkOverlays.SelectGasTilesInBox(mapId, box, additive);
            else
                _networkOverlays.SelectAtmosDevicesInBox(mapId, box, additive);
            return true;
        }

        if (_networkOverlays.GasEditModeActive)
        {
            _networkOverlays.SelectGasTileAt(mapId, startWorld, additive);
            return true;
        }

        return _networkOverlays.TrySelectAtWorldPos(mapId, startWorld, additive);
    }

    private void CancelAtmosBoxDrag()
    {
        _atmosDragPending = false;
        _atmosDragActive = false;
        _atmosDragAdditive = false;
        _atmosDragMapId = MapId.Nullspace;
        _networkOverlays.ClearAtmosDragSelectionBox();
    }

    private static Box2 BuildNormalizedBox(Vector2 a, Vector2 b)
    {
        return new Box2(
            MathF.Min(a.X, b.X),
            MathF.Min(a.Y, b.Y),
            MathF.Max(a.X, b.X),
            MathF.Max(a.Y, b.Y));
    }

    private void UpdateAtmosNetDeviceSelectButtons(MappingAtmosNetData atmosNet)
    {
        var hasVents = atmosNet.VentCount > 0;
        var hasScrubbers = atmosNet.ScrubberCount > 0;

        Screen.AtmosSelectNetVentsButton.Visible = hasVents;
        if (hasVents)
            Screen.AtmosSelectNetVentsButton.Text = $"Select Vents ({atmosNet.VentCount})";

        Screen.AtmosSelectNetScrubbersButton.Visible = hasScrubbers;
        if (hasScrubbers)
            Screen.AtmosSelectNetScrubbersButton.Text = $"Select Scrubbers ({atmosNet.ScrubberCount})";

        Screen.AtmosSelectNetAllDevicesButton.Visible = hasVents && hasScrubbers;
        if (hasVents && hasScrubbers)
            Screen.AtmosSelectNetAllDevicesButton.Text = $"Select All ({atmosNet.VentCount + atmosNet.ScrubberCount})";

        Screen.AtmosNetSelectDevicesWrap.Visible = hasVents || hasScrubbers;
    }

    private void OnAtmosSelectNetVentsPressed(ButtonEventArgs args)
    {
        if (_networkOverlays.SelectedAtmosNet is { } net)
            _networkOverlays.SelectAtmosDevicesOnNet(net.NetId, MappingAtmosDeviceKind.Vent);
    }

    private void OnAtmosSelectNetScrubbersPressed(ButtonEventArgs args)
    {
        if (_networkOverlays.SelectedAtmosNet is { } net)
            _networkOverlays.SelectAtmosDevicesOnNet(net.NetId, MappingAtmosDeviceKind.Scrubber);
    }

    private void OnAtmosSelectNetAllDevicesPressed(ButtonEventArgs args)
    {
        if (_networkOverlays.SelectedAtmosNet is { } net)
            _networkOverlays.SelectAtmosDevicesOnNet(net.NetId, kindFilter: null);
    }

    private void UpdateAtmosDeviceSelectionPanel()
    {
        var devices = _networkOverlays.SelectedAtmosDevices;
        var vents = new List<MappingAtmosDeviceData>();
        var scrubbers = new List<MappingAtmosDeviceData>();

        for (var i = 0; i < devices.Count; i++)
        {
            var dev = devices[i];
            if (dev.Kind == MappingAtmosDeviceKind.Vent && dev.Vent != null)
                vents.Add(dev);
            else if (dev.Kind == MappingAtmosDeviceKind.Scrubber && dev.Scrubber != null)
                scrubbers.Add(dev);
        }

        _selectedVentCount = vents.Count;
        _selectedScrubberCount = scrubbers.Count;

        Screen.OverlaySelectionTitle.Text = (vents.Count, scrubbers.Count) switch
        {
            (1, 0) => $"Air Vent: {vents[0].Name}",
            (0, 1) => $"Air Scrubber: {scrubbers[0].Name}",
            (> 1, 0) => $"Air Vents ({vents.Count} selected)",
            (0, > 1) => $"Air Scrubbers ({scrubbers.Count} selected)",
            (> 0, > 0) => $"Atmos Devices ({vents.Count} vents, {scrubbers.Count} scrubbers)",
            _ => "Atmos Devices",
        };

        var sharedNetId = FindSharedPipeNetId(devices);
        if (devices.Count == 1)
        {
            var netInfo = sharedNetId > 0 ? $"Pipe Net #{sharedNetId}" : "Standalone (no pipe net)";
            Screen.OverlaySelectionDetails.Text = $"{netInfo} | Shift+Click or drag box to multi-select.";
        }
        else
        {
            var netInfo = sharedNetId > 0 ? $"Pipe Net #{sharedNetId} | " : string.Empty;
            Screen.OverlaySelectionDetails.Text =
                $"{netInfo}Shift+Click/Drag to add or remove. Unedited Mixed fields stay untouched.";
        }

        RebuildAtmosDeviceQuickActions(vents.Count, scrubbers.Count, sharedNetId);

        if (_lastAtmosDeviceRevision != _networkOverlays.AtmosDeviceConfigRevision)
        {
            _lastAtmosDeviceRevision = _networkOverlays.AtmosDeviceConfigRevision;
            _localAtmosValidationError = null;
            SeedAtmosDeviceDrafts(vents, scrubbers);
        }

        Screen.AtmosVentConfigSection.Visible = vents.Count > 0;
        if (vents.Count > 0)
        {
            Screen.AtmosVentSectionHeader.Text = vents.Count == 1
                ? "— Air Vent Settings —"
                : $"— Air Vent Settings ({vents.Count}) —";
        }

        Screen.AtmosScrubberConfigSection.Visible = scrubbers.Count > 0;
        if (scrubbers.Count > 0)
        {
            Screen.AtmosScrubberSectionHeader.Text = scrubbers.Count == 1
                ? "— Air Scrubber Settings —"
                : $"— Air Scrubber Settings ({scrubbers.Count}) —";
        }

        Screen.AtmosApplyDeviceConfigButton.Text = (vents.Count, scrubbers.Count) switch
        {
            (1, 0) => "Apply to Vent",
            (> 1, 0) => $"Apply to {vents.Count} Vents",
            (0, 1) => "Apply to Scrubber",
            (0, > 1) => $"Apply to {scrubbers.Count} Scrubbers",
            (> 0, > 0) => $"Apply to {vents.Count} Vent(s) & {scrubbers.Count} Scrubber(s)",
            _ => "Apply Atmos Settings",
        };

        UpdateAtmosDeviceStatusLabel();

        Screen.AtmosColorToolsContainer.Visible = false;
        Screen.AirAlarmSelectionContainer.Visible = false;
        Screen.AtmosGasEditorContainer.Visible = false;
        Screen.AtmosDeviceConfigContainer.Visible = true;
        Screen.PowerConsumersContainer.Visible = false;
        Screen.RouterConfigContainer.Visible = false;
        Screen.MachineConfigContainer.Visible = false;
        Screen.OverlaySelectionPanel.Visible = true;
    }

    private void RebuildAtmosDeviceQuickActions(int ventCount, int scrubberCount, int sharedNetId)
    {
        MappingAtmosNetData? net = null;
        if (sharedNetId > 0 && _networkOverlays.LatestSnapshot is { } snapshot)
        {
            for (var i = 0; i < snapshot.AtmosNets.Count; i++)
            {
                if (snapshot.AtmosNets[i].NetId == sharedNetId)
                {
                    net = snapshot.AtmosNets[i];
                    break;
                }
            }
        }

        var key = (ventCount, scrubberCount, sharedNetId, net?.VentCount ?? 0, net?.ScrubberCount ?? 0);
        if (_lastAtmosQuickActionsKey == key)
            return;

        _lastAtmosQuickActionsKey = key;
        Screen.AtmosDeviceQuickActionsWrap.RemoveAllChildren();
        var added = 0;

        if (ventCount > 0 && scrubberCount > 0)
        {
            var onlyVentsBtn = new ContentButton
            {
                Text = $"Only Vents ({ventCount})",
                MinHeight = 22,
                ToolTip = "Narrow selection to vents only",
            };
            onlyVentsBtn.OnPressed += _ => _networkOverlays.FilterSelectedAtmosDevices(MappingAtmosDeviceKind.Vent);
            Screen.AtmosDeviceQuickActionsWrap.AddChild(onlyVentsBtn);
            added++;

            var onlyScrubbersBtn = new ContentButton
            {
                Text = $"Only Scrubbers ({scrubberCount})",
                MinHeight = 22,
                ToolTip = "Narrow selection to scrubbers only",
            };
            onlyScrubbersBtn.OnPressed += _ => _networkOverlays.FilterSelectedAtmosDevices(MappingAtmosDeviceKind.Scrubber);
            Screen.AtmosDeviceQuickActionsWrap.AddChild(onlyScrubbersBtn);
            added++;
        }

        if (net != null)
        {
            if (ventCount > 0 && net.VentCount > ventCount)
            {
                var capturedNetId = sharedNetId;
                var allNetVentsBtn = new ContentButton
                {
                    Text = $"All Net Vents ({net.VentCount})",
                    MinHeight = 22,
                    ToolTip = $"Select all vents on Pipe Net #{capturedNetId}",
                };
                allNetVentsBtn.OnPressed += _ =>
                    _networkOverlays.SelectAtmosDevicesOnNet(capturedNetId, MappingAtmosDeviceKind.Vent);
                Screen.AtmosDeviceQuickActionsWrap.AddChild(allNetVentsBtn);
                added++;
            }

            if (scrubberCount > 0 && net.ScrubberCount > scrubberCount)
            {
                var capturedNetId = sharedNetId;
                var allNetScrubbersBtn = new ContentButton
                {
                    Text = $"All Net Scrubbers ({net.ScrubberCount})",
                    MinHeight = 22,
                    ToolTip = $"Select all scrubbers on Pipe Net #{capturedNetId}",
                };
                allNetScrubbersBtn.OnPressed += _ =>
                    _networkOverlays.SelectAtmosDevicesOnNet(capturedNetId, MappingAtmosDeviceKind.Scrubber);
                Screen.AtmosDeviceQuickActionsWrap.AddChild(allNetScrubbersBtn);
                added++;
            }

            var capturedNet = sharedNetId;
            var selectNetBtn = new ContentButton
            {
                Text = $"Pipe Net #{capturedNet}",
                MinHeight = 22,
                ToolTip = $"Switch selection to Pipe Net #{capturedNet} to recolor pipes",
            };
            selectNetBtn.OnPressed += _ => _networkOverlays.SelectAtmosNetById(capturedNet);
            Screen.AtmosDeviceQuickActionsWrap.AddChild(selectNetBtn);
            added++;
        }

        Screen.AtmosDeviceQuickActionsWrap.Visible = added > 0;
    }

    private static int FindSharedPipeNetId(IReadOnlyList<MappingAtmosDeviceData> devices)
    {
        if (devices.Count == 0)
            return 0;

        var first = devices[0].PipeNetId;
        if (first <= 0)
            return 0;

        for (var i = 1; i < devices.Count; i++)
        {
            if (!devices[i].PipeNetIds.Contains(first))
                return 0;
        }

        return first;
    }

    private void SeedAtmosDeviceDrafts(
        List<MappingAtmosDeviceData> vents,
        List<MappingAtmosDeviceData> scrubbers)
    {
        if (vents.Count > 0)
        {
            var first = vents[0].Vent!;
            bool? enabled = first.Enabled;
            VentPumpDirection? dir = first.PumpDirection;
            bool? extCheck = (first.PressureChecks & VentPressureBound.ExternalBound) != 0;
            bool? intCheck = (first.PressureChecks & VentPressureBound.InternalBound) != 0;
            bool? lockoutOvr = first.PressureLockoutOverride;

            var extMin = first.ExternalPressureBound;
            var extMax = first.ExternalPressureBound;
            var intMin = first.InternalPressureBound;
            var intMax = first.InternalPressureBound;

            for (var i = 1; i < vents.Count; i++)
            {
                var v = vents[i].Vent!;
                if (enabled.HasValue && enabled.Value != v.Enabled)
                    enabled = null;
                if (dir.HasValue && dir.Value != v.PumpDirection)
                    dir = null;

                var vExtChk = (v.PressureChecks & VentPressureBound.ExternalBound) != 0;
                if (extCheck.HasValue && extCheck.Value != vExtChk)
                    extCheck = null;

                var vIntChk = (v.PressureChecks & VentPressureBound.InternalBound) != 0;
                if (intCheck.HasValue && intCheck.Value != vIntChk)
                    intCheck = null;

                if (lockoutOvr.HasValue && lockoutOvr.Value != v.PressureLockoutOverride)
                    lockoutOvr = null;

                extMin = MathF.Min(extMin, v.ExternalPressureBound);
                extMax = MathF.Max(extMax, v.ExternalPressureBound);
                intMin = MathF.Min(intMin, v.InternalPressureBound);
                intMax = MathF.Max(intMax, v.InternalPressureBound);
            }

            _ventDraftEnabled = enabled;
            _ventDraftDirection = dir;
            _ventDraftExtCheck = extCheck;
            _ventDraftIntCheck = intCheck;
            _ventDraftLockoutOverride = lockoutOvr;
            _ventDraftExtBoundMixed = MathF.Abs(extMax - extMin) > 0.001f;
            _ventDraftIntBoundMixed = MathF.Abs(intMax - intMin) > 0.001f;

            if (_ventDraftExtBoundMixed)
            {
                Screen.AtmosVentExtBoundInput.Text = string.Empty;
                Screen.AtmosVentExtBoundInput.PlaceHolder =
                    $"Mixed ({FormatCompactFloat(extMin)}..{FormatCompactFloat(extMax)})";
            }
            else
            {
                Screen.AtmosVentExtBoundInput.Text = FormatInputFloat(extMin);
                Screen.AtmosVentExtBoundInput.PlaceHolder = "kPa";
            }

            if (_ventDraftIntBoundMixed)
            {
                Screen.AtmosVentIntBoundInput.Text = string.Empty;
                Screen.AtmosVentIntBoundInput.PlaceHolder =
                    $"Mixed ({FormatCompactFloat(intMin)}..{FormatCompactFloat(intMax)})";
            }
            else
            {
                Screen.AtmosVentIntBoundInput.Text = FormatInputFloat(intMin);
                Screen.AtmosVentIntBoundInput.PlaceHolder = "kPa";
            }

            RefreshVentDraftButtons();
        }

        if (scrubbers.Count > 0)
        {
            var first = scrubbers[0].Scrubber!;
            bool? enabled = first.Enabled;
            ScrubberPumpDirection? dir = first.PumpDirection;
            bool? wideNet = first.WideNet;
            var rateMin = first.TransferRate;
            var rateMax = first.TransferRate;

            _scrubberGasCounts.Clear();
            foreach (var gas in Enum.GetValues<Gas>())
                _scrubberGasCounts[gas] = 0;

            for (var i = 0; i < scrubbers.Count; i++)
            {
                var s = scrubbers[i].Scrubber!;
                if (i > 0)
                {
                    if (enabled.HasValue && enabled.Value != s.Enabled)
                        enabled = null;
                    if (dir.HasValue && dir.Value != s.PumpDirection)
                        dir = null;
                    if (wideNet.HasValue && wideNet.Value != s.WideNet)
                        wideNet = null;

                    rateMin = MathF.Min(rateMin, s.TransferRate);
                    rateMax = MathF.Max(rateMax, s.TransferRate);
                }

                for (var g = 0; g < s.FilterGases.Count; g++)
                {
                    var gas = s.FilterGases[g];
                    if (_scrubberGasCounts.TryGetValue(gas, out var cur))
                        _scrubberGasCounts[gas] = cur + 1;
                }
            }

            _scrubberDraftEnabled = enabled;
            _scrubberDraftDirection = dir;
            _scrubberDraftWideNet = wideNet;
            _scrubberDraftRateMixed = MathF.Abs(rateMax - rateMin) > 0.001f;

            if (_scrubberDraftRateMixed)
            {
                Screen.AtmosScrubberRateInput.Text = string.Empty;
                Screen.AtmosScrubberRateInput.PlaceHolder =
                    $"Mixed ({FormatCompactFloat(rateMin)}..{FormatCompactFloat(rateMax)})";
            }
            else
            {
                Screen.AtmosScrubberRateInput.Text = FormatInputFloat(rateMin);
                Screen.AtmosScrubberRateInput.PlaceHolder = "L/s";
            }

            _scrubberDraftGases.Clear();
            foreach (var gas in Enum.GetValues<Gas>())
            {
                var count = _scrubberGasCounts.GetValueOrDefault(gas);
                _scrubberDraftGases[gas] = count == 0
                    ? GasFilterTriState.Off
                    : (count == scrubbers.Count ? GasFilterTriState.On : GasFilterTriState.Mixed);
            }

            RefreshScrubberDraftButtons();
        }
    }

    private void RefreshVentDraftButtons()
    {
        ApplyTriStateBoolButton(Screen.AtmosVentEnabledButton, "Enabled", _ventDraftEnabled);
        ApplyTriStateBoolButton(Screen.AtmosVentExtCheckButton, "Ext Check", _ventDraftExtCheck);
        ApplyTriStateBoolButton(Screen.AtmosVentIntCheckButton, "Int Check", _ventDraftIntCheck);
        ApplyTriStateBoolButton(Screen.AtmosVentLockoutOverrideButton, "Ignore Lockout", _ventDraftLockoutOverride);

        switch (_ventDraftDirection)
        {
            case VentPumpDirection.Releasing:
                Screen.AtmosVentDirectionButton.Text = "Dir: Releasing";
                Screen.AtmosVentDirectionButton.Pressed = true;
                Screen.AtmosVentDirectionButton.ModulateSelfOverride = null;
                break;
            case VentPumpDirection.Siphoning:
                Screen.AtmosVentDirectionButton.Text = "Dir: Siphoning";
                Screen.AtmosVentDirectionButton.Pressed = true;
                Screen.AtmosVentDirectionButton.ModulateSelfOverride = DirectionSiphonTint;
                break;
            default:
                Screen.AtmosVentDirectionButton.Text = "Dir: Mixed";
                Screen.AtmosVentDirectionButton.Pressed = false;
                Screen.AtmosVentDirectionButton.ModulateSelfOverride = TriStateMixedTint;
                break;
        }
    }

    private void RefreshScrubberDraftButtons()
    {
        ApplyTriStateBoolButton(Screen.AtmosScrubberEnabledButton, "Enabled", _scrubberDraftEnabled);
        ApplyTriStateBoolButton(Screen.AtmosScrubberWideNetButton, "Wide Net", _scrubberDraftWideNet);

        switch (_scrubberDraftDirection)
        {
            case ScrubberPumpDirection.Scrubbing:
                Screen.AtmosScrubberDirectionButton.Text = "Dir: Scrubbing";
                Screen.AtmosScrubberDirectionButton.Pressed = true;
                Screen.AtmosScrubberDirectionButton.ModulateSelfOverride = null;
                break;
            case ScrubberPumpDirection.Siphoning:
                Screen.AtmosScrubberDirectionButton.Text = "Dir: Siphoning";
                Screen.AtmosScrubberDirectionButton.Pressed = true;
                Screen.AtmosScrubberDirectionButton.ModulateSelfOverride = DirectionSiphonTint;
                break;
            default:
                Screen.AtmosScrubberDirectionButton.Text = "Dir: Mixed";
                Screen.AtmosScrubberDirectionButton.Pressed = false;
                Screen.AtmosScrubberDirectionButton.ModulateSelfOverride = TriStateMixedTint;
                break;
        }

        foreach (var (gas, btn) in _atmosScrubberGasButtons)
        {
            var shortName = FormatAtmosGasShort(gas);
            var state = _scrubberDraftGases.GetValueOrDefault(gas, GasFilterTriState.Off);
            switch (state)
            {
                case GasFilterTriState.On:
                    btn.Text = shortName;
                    btn.Pressed = true;
                    btn.ModulateSelfOverride = null;
                    btn.ToolTip = $"Filtering {gas} (click to disable)";
                    break;
                case GasFilterTriState.Mixed:
                    var count = _scrubberGasCounts.GetValueOrDefault(gas);
                    btn.Text = $"{shortName}*";
                    btn.Pressed = false;
                    btn.ModulateSelfOverride = TriStateMixedTint;
                    btn.ToolTip = $"Mixed {gas} ({count}/{_selectedScrubberCount} scrubbers) — click to enable on all";
                    break;
                default:
                    btn.Text = shortName;
                    btn.Pressed = false;
                    btn.ModulateSelfOverride = null;
                    btn.ToolTip = $"Not filtering {gas} (click to enable)";
                    break;
            }
        }
    }

    private static void ApplyTriStateBoolButton(ContentButton button, string label, bool? value)
    {
        if (value == true)
        {
            button.Text = $"{label}: ON";
            button.Pressed = true;
            button.ModulateSelfOverride = null;
        }
        else if (value == false)
        {
            button.Text = $"{label}: OFF";
            button.Pressed = false;
            button.ModulateSelfOverride = TriStateOffTint;
        }
        else
        {
            button.Text = $"{label}: Mixed";
            button.Pressed = false;
            button.ModulateSelfOverride = TriStateMixedTint;
        }
    }

    private static bool ToggleTriStateBool(bool? current)
    {
        return current != true;
    }

    private void OnAtmosVentEnabledPressed(ButtonEventArgs args)
    {
        _ventDraftEnabled = ToggleTriStateBool(_ventDraftEnabled);
        _localAtmosValidationError = null;
        RefreshVentDraftButtons();
    }

    private void OnAtmosVentDirectionPressed(ButtonEventArgs args)
    {
        _ventDraftDirection = _ventDraftDirection == VentPumpDirection.Releasing
            ? VentPumpDirection.Siphoning
            : VentPumpDirection.Releasing;
        _localAtmosValidationError = null;
        RefreshVentDraftButtons();
    }

    private void OnAtmosVentExtCheckPressed(ButtonEventArgs args)
    {
        _ventDraftExtCheck = ToggleTriStateBool(_ventDraftExtCheck);
        _localAtmosValidationError = null;
        RefreshVentDraftButtons();
    }

    private void OnAtmosVentIntCheckPressed(ButtonEventArgs args)
    {
        _ventDraftIntCheck = ToggleTriStateBool(_ventDraftIntCheck);
        _localAtmosValidationError = null;
        RefreshVentDraftButtons();
    }

    private void OnAtmosVentLockoutOverridePressed(ButtonEventArgs args)
    {
        _ventDraftLockoutOverride = ToggleTriStateBool(_ventDraftLockoutOverride);
        _localAtmosValidationError = null;
        RefreshVentDraftButtons();
    }

    private void OnAtmosVentPresetStandardPressed(ButtonEventArgs args)
    {
        _ventDraftEnabled = true;
        _ventDraftDirection = VentPumpDirection.Releasing;
        _ventDraftExtCheck = true;
        _ventDraftIntCheck = false;
        _ventDraftLockoutOverride = false;
        _ventDraftExtBoundMixed = false;
        _ventDraftIntBoundMixed = false;
        Screen.AtmosVentExtBoundInput.Text = FormatInputFloat(Atmospherics.OneAtmosphere);
        Screen.AtmosVentExtBoundInput.PlaceHolder = "kPa";
        Screen.AtmosVentIntBoundInput.Text = "0";
        Screen.AtmosVentIntBoundInput.PlaceHolder = "kPa";
        _localAtmosValidationError = null;
        RefreshVentDraftButtons();
    }

    private void OnAtmosVentPresetSiphonPressed(ButtonEventArgs args)
    {
        _ventDraftEnabled = true;
        _ventDraftDirection = VentPumpDirection.Siphoning;
        _ventDraftExtCheck = true;
        _ventDraftIntCheck = false;
        _ventDraftLockoutOverride = false;
        _ventDraftExtBoundMixed = false;
        _ventDraftIntBoundMixed = false;
        Screen.AtmosVentExtBoundInput.Text = "0";
        Screen.AtmosVentExtBoundInput.PlaceHolder = "kPa";
        Screen.AtmosVentIntBoundInput.Text = "0";
        Screen.AtmosVentIntBoundInput.PlaceHolder = "kPa";
        _localAtmosValidationError = null;
        RefreshVentDraftButtons();
    }

    private void OnAtmosVentPresetOffPressed(ButtonEventArgs args)
    {
        _ventDraftEnabled = false;
        _localAtmosValidationError = null;
        RefreshVentDraftButtons();
    }

    private void OnAtmosScrubberEnabledPressed(ButtonEventArgs args)
    {
        _scrubberDraftEnabled = ToggleTriStateBool(_scrubberDraftEnabled);
        _localAtmosValidationError = null;
        RefreshScrubberDraftButtons();
    }

    private void OnAtmosScrubberDirectionPressed(ButtonEventArgs args)
    {
        _scrubberDraftDirection = _scrubberDraftDirection == ScrubberPumpDirection.Scrubbing
            ? ScrubberPumpDirection.Siphoning
            : ScrubberPumpDirection.Scrubbing;
        _localAtmosValidationError = null;
        RefreshScrubberDraftButtons();
    }

    private void OnAtmosScrubberWideNetPressed(ButtonEventArgs args)
    {
        _scrubberDraftWideNet = ToggleTriStateBool(_scrubberDraftWideNet);
        _localAtmosValidationError = null;
        RefreshScrubberDraftButtons();
    }

    private void OnAtmosScrubberGasToggled(Gas gas)
    {
        var current = _scrubberDraftGases.GetValueOrDefault(gas, GasFilterTriState.Off);
        _scrubberDraftGases[gas] = current == GasFilterTriState.On
            ? GasFilterTriState.Off
            : GasFilterTriState.On;
        _localAtmosValidationError = null;
        RefreshScrubberDraftButtons();
    }

    private void OnAtmosScrubberGasesDefaultPressed(ButtonEventArgs args)
    {
        foreach (var gas in Enum.GetValues<Gas>())
        {
            _scrubberDraftGases[gas] = GasVentScrubberData.DefaultFilterGases.Contains(gas)
                ? GasFilterTriState.On
                : GasFilterTriState.Off;
        }

        _localAtmosValidationError = null;
        RefreshScrubberDraftButtons();
    }

    private void OnAtmosScrubberGasesAllPressed(ButtonEventArgs args)
    {
        foreach (var gas in Enum.GetValues<Gas>())
            _scrubberDraftGases[gas] = GasFilterTriState.On;

        _localAtmosValidationError = null;
        RefreshScrubberDraftButtons();
    }

    private void OnAtmosScrubberGasesNonePressed(ButtonEventArgs args)
    {
        foreach (var gas in Enum.GetValues<Gas>())
            _scrubberDraftGases[gas] = GasFilterTriState.Off;

        _localAtmosValidationError = null;
        RefreshScrubberDraftButtons();
    }

    private void OnAtmosApplyDeviceConfigPressed(ButtonEventArgs args)
    {
        if (!_networkOverlays.HasSelectedAtmosDevices)
            return;

        _localAtmosValidationError = null;

        MappingAtmosVentPatch? ventPatch = null;
        if (_selectedVentCount > 0)
        {
            if (!TryParseOptionalNonNegativeFloat(
                    Screen.AtmosVentExtBoundInput.Text,
                    allowBlank: _ventDraftExtBoundMixed,
                    "External Bound (kPa)",
                    out var extBound,
                    out var extError))
            {
                _localAtmosValidationError = extError;
                UpdateAtmosDeviceStatusLabel();
                return;
            }

            if (!TryParseOptionalNonNegativeFloat(
                    Screen.AtmosVentIntBoundInput.Text,
                    allowBlank: _ventDraftIntBoundMixed,
                    "Internal Bound (kPa)",
                    out var intBound,
                    out var intError))
            {
                _localAtmosValidationError = intError;
                UpdateAtmosDeviceStatusLabel();
                return;
            }

            var candidate = new MappingAtmosVentPatch
            {
                Enabled = _ventDraftEnabled,
                PumpDirection = _ventDraftDirection,
                ExternalBoundEnabled = _ventDraftExtCheck,
                InternalBoundEnabled = _ventDraftIntCheck,
                ExternalPressureBound = extBound,
                InternalPressureBound = intBound,
                PressureLockoutOverride = _ventDraftLockoutOverride,
            };

            if (candidate.HasAnyField)
                ventPatch = candidate;
        }

        MappingAtmosScrubberPatch? scrubberPatch = null;
        if (_selectedScrubberCount > 0)
        {
            if (!TryParseOptionalNonNegativeFloat(
                    Screen.AtmosScrubberRateInput.Text,
                    allowBlank: _scrubberDraftRateMixed,
                    "Transfer Rate (L/s)",
                    out var transferRate,
                    out var rateError))
            {
                _localAtmosValidationError = rateError;
                UpdateAtmosDeviceStatusLabel();
                return;
            }

            var hasMixedGas = false;
            var onGases = new List<Gas>();
            var offGases = new List<Gas>();
            foreach (var gas in Enum.GetValues<Gas>())
            {
                var state = _scrubberDraftGases.GetValueOrDefault(gas, GasFilterTriState.Off);
                if (state == GasFilterTriState.Mixed)
                    hasMixedGas = true;
                else if (state == GasFilterTriState.On)
                    onGases.Add(gas);
                else
                    offGases.Add(gas);
            }

            var candidate = new MappingAtmosScrubberPatch
            {
                Enabled = _scrubberDraftEnabled,
                PumpDirection = _scrubberDraftDirection,
                WideNet = _scrubberDraftWideNet,
                TransferRate = transferRate,
                FilterGases = hasMixedGas ? null : onGases,
                AddFilterGases = hasMixedGas && onGases.Count > 0 ? onGases : null,
                RemoveFilterGases = hasMixedGas && offGases.Count > 0 ? offGases : null,
            };

            if (candidate.HasAnyField)
                scrubberPatch = candidate;
        }

        if (ventPatch == null && scrubberPatch == null)
        {
            _localAtmosValidationError = "No definite values to apply (all fields are Mixed).";
            UpdateAtmosDeviceStatusLabel();
            return;
        }

        _networkOverlays.ConfigureSelectedAtmosDevices(ventPatch, scrubberPatch);
    }

    private void UpdateAtmosDeviceStatusLabel()
    {
        if (!string.IsNullOrEmpty(_localAtmosValidationError))
        {
            Screen.AtmosDeviceConfigStatusLabel.Text = _localAtmosValidationError;
            Screen.AtmosDeviceConfigStatusLabel.FontColorOverride = Color.FromHex("#EF9A9A");
            Screen.AtmosDeviceConfigStatusLabel.Visible = true;
            return;
        }

        if (!string.IsNullOrEmpty(_networkOverlays.AtmosDeviceConfigStatus))
        {
            Screen.AtmosDeviceConfigStatusLabel.Text = _networkOverlays.AtmosDeviceConfigStatus;
            Screen.AtmosDeviceConfigStatusLabel.FontColorOverride = _networkOverlays.AtmosDeviceConfigSuccess
                ? Color.FromHex("#A5D6A7")
                : Color.FromHex("#EF9A9A");
            Screen.AtmosDeviceConfigStatusLabel.Visible = true;
            return;
        }

        Screen.AtmosDeviceConfigStatusLabel.Visible = false;
    }

    private static bool TryParseOptionalNonNegativeFloat(
        string? rawText,
        bool allowBlank,
        string fieldLabel,
        out float? value,
        out string? error)
    {
        var trimmed = (rawText ?? string.Empty).Trim().Replace(',', '.');
        if (string.IsNullOrEmpty(trimmed))
        {
            if (allowBlank)
            {
                value = null;
                error = null;
                return true;
            }

            value = null;
            error = $"{fieldLabel} cannot be empty.";
            return false;
        }

        if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
            !float.IsFinite(parsed) ||
            parsed < 0f)
        {
            value = null;
            error = $"{fieldLabel} must be a non-negative number.";
            return false;
        }

        value = parsed;
        error = null;
        return true;
    }

    private static string FormatInputFloat(float value)
    {
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string FormatCompactFloat(float value)
    {
        return value.ToString("0.#", CultureInfo.InvariantCulture);
    }

    private static string FormatAtmosGasShort(Gas gas) => gas switch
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
        _ => gas.ToString(),
    };
}
