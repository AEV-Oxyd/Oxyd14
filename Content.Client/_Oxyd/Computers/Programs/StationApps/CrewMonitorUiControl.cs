using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.StatusIcon;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Crew Monitor UI (<c>/bin/crew_monitor.nte</c>).
/// </summary>
public sealed partial class CrewMonitorUiControl : ProgramUiControl
{
    [Dependency] private IEntityManager _entMan = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    private readonly SpriteSystem _sprite;

    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _selectedInfoLabel;
    private readonly ContentButton _listModeBtn;
    private readonly ContentButton _mapModeBtn;
    private readonly ContentScrollContainer _listScroll;
    private readonly ContentBoxContainer _listContainer;
    private readonly OxydDeviceNavMapControl _mapSelector;
    private CrewMonitorUiState? _lastState;
    private bool _mapMode;
    private string _selectedCrewName = string.Empty;

    public CrewMonitorUiControl()
    {
        IoCManager.InjectDependencies(this);
        _sprite = _entMan.System<SpriteSystem>();

        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 5
        };

        var top = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _headerLabel = new ContentLabel
        {
            Text = "CREW SUIT SENSOR TELEMETRY",
            FontColorOverride = Color.FromHex("#66EEAA"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        };
        _listModeBtn = new ContentButton
        {
            Name = "CrewViewModeListButton",
            Text = "List Mode",
            Pressed = true,
            MinWidth = 84
        };
        _listModeBtn.OnPressed += _ => SetMapMode(false);

        _mapModeBtn = new ContentButton
        {
            Name = "CrewViewModeToggleButton",
            Text = "Map Mode",
            Pressed = false,
            MinWidth = 84
        };
        _mapModeBtn.OnPressed += _ => SetMapMode(true);

        top.AddChild(_headerLabel);
        top.AddChild(_listModeBtn);
        top.AddChild(_mapModeBtn);
        root.AddChild(top);

        _selectedInfoLabel = new ContentLabel
        {
            Name = "CrewMonitorSelectedLabel",
            Text = "Syncing suit sensors...",
            FontColorOverride = Color.FromHex("#88D4EE"),
            HorizontalExpand = true
        };
        root.AddChild(_selectedInfoLabel);

        _listScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _listContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };
        _listScroll.AddChild(_listContainer);
        root.AddChild(_listScroll);

        _mapSelector = new OxydDeviceNavMapControl("Crew")
        {
            Visible = false
        };
        _mapSelector.MarkerSelected += key =>
        {
            _selectedCrewName = key;
            if (_lastState != null)
                UpdateProgramState(_lastState);
        };
        root.AddChild(_mapSelector);
        AddChild(root);
    }

    private void SetMapMode(bool mapMode)
    {
        _mapMode = mapMode;
        _listModeBtn.Pressed = !mapMode;
        _mapModeBtn.Pressed = mapMode;
        _listScroll.Visible = !mapMode;
        _selectedInfoLabel.Visible = !mapMode;
        _mapSelector.Visible = mapMode;
        if (mapMode)
            _mapSelector.RequestFit();
        if (_lastState != null)
            UpdateProgramState(_lastState);
    }

    private Texture ResolveJobIconTexture(string jobIconId)
    {
        if (_proto.TryIndex<JobIconPrototype>(jobIconId, out var iconProto))
            return _sprite.Frame0(iconProto.Icon);
        if (_proto.TryIndex<JobIconPrototype>("JobIconNoId", out var fallbackProto))
            return _sprite.Frame0(fallbackProto.Icon);
        return _sprite.Frame0(new SpriteSpecifier.Rsi(new ResPath("Interface/Misc/job_icons.rsi"), "NoId"));
    }

    private Texture ResolveHealthRsiTexture(CrewSensorEntryDto entry)
    {
        string stateName;
        if (!entry.IsAlive)
            stateName = "dead";
        else if (entry.IsCritical)
            stateName = "critical";
        else if (!entry.HasVitals)
            stateName = "alive";
        else
        {
            var dmgFrac = 1f - Math.Clamp(entry.HealthRatio, 0f, 1f);
            var step = (int) Math.Clamp(MathF.Round(dmgFrac * 4f), 0f, 4f);
            stateName = $"health{step}";
        }

        return _sprite.Frame0(new SpriteSpecifier.Rsi(new ResPath("Interface/Alerts/human_crew_monitoring.rsi"), stateName));
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not CrewMonitorUiState state)
            return;

        _lastState = state;
        _mapModeBtn.Disabled = !state.HasGpsService;
        _mapModeBtn.ToolTip = state.HasGpsService
            ? "View crew positions on station map"
            : "GPS service unavailable — requires an operational GPS server";
        if (!state.HasGpsService && _mapMode)
        {
            SetMapMode(false);
            return;
        }

        _headerLabel.Text = $"{state.StationName} — SUIT SENSORS ({state.Sensors.Count})";

        _listContainer.RemoveAllChildren();
        var markers = new List<DeviceNavMapMarker>();
        CrewSensorEntryDto? selectedEntry = null;

        if (!state.IsOnline)
        {
            _listContainer.AddChild(new ContentLabel
            {
                Text = "Network offline — active Station Network Router connection required.",
                FontColorOverride = Color.FromHex("#FF8877")
            });
            _selectedInfoLabel.Text = "Network offline.";
            _mapSelector.SetMarkers(markers, "Network offline.", null);
            return;
        }

        if (state.Sensors.Count == 0)
        {
            _listContainer.AddChild(new ContentLabel
            {
                Text = "No active suit sensors detected.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
        else
        {
            foreach (var s in state.Sensors)
            {
                var isSelected = !string.IsNullOrEmpty(_selectedCrewName) &&
                                 string.Equals(s.Name, _selectedCrewName, StringComparison.OrdinalIgnoreCase);
                if (isSelected)
                    selectedEntry = s;

                var accent = !s.IsAlive
                    ? Color.FromHex("#FF5555")
                    : s.IsCritical
                        ? Color.FromHex("#FF8844")
                        : s.HealthRatio < 0.65f
                            ? Color.FromHex("#FFD166")
                            : Color.FromHex("#44E088");

                var card = new ContentPanelContainer
                {
                    HorizontalExpand = true,
                    PanelOverride = new StyleBoxFlat
                    {
                        BackgroundColor = isSelected ? Color.FromHex("#122638") : Color.FromHex("#0D1824"),
                        BorderColor = isSelected ? Color.FromHex("#00D4FF") : accent.WithAlpha(0.55f),
                        BorderThickness = new Thickness(1),
                        ContentMarginLeftOverride = 8,
                        ContentMarginRightOverride = 8,
                        ContentMarginTopOverride = 5,
                        ContentMarginBottomOverride = 5
                    }
                };

                var row = new ContentBoxContainer
                {
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    SeparationOverride = 8
                };

                var vitalIcon = new ContentTextureRect
                {
                    Texture = ResolveHealthRsiTexture(s),
                    DisplaySize = new Vector2(48f, 16f),
                    MinSize = new Vector2(48f, 16f),
                    VerticalAlignment = VAlignment.Center
                };
                row.AddChild(vitalIcon);

                var jobIconRect = new ContentTextureRect
                {
                    Texture = ResolveJobIconTexture(s.JobIcon),
                    DisplaySize = new Vector2(18f, 18f),
                    VerticalAlignment = VAlignment.Center,
                    ToolTip = s.JobTitle
                };
                row.AddChild(jobIconRect);

                var identityCol = new ContentBoxContainer
                {
                    Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                    HorizontalExpand = true,
                    SizeFlagsStretchRatio = 1.2f,
                    SeparationOverride = 1
                };
                identityCol.AddChild(new ContentLabel
                {
                    Text = s.Name,
                    FontColorOverride = Color.FromHex("#EAF8FF"),
                    HorizontalExpand = true,
                    ClipText = true
                });
                identityCol.AddChild(new ContentLabel
                {
                    Text = s.JobTitle,
                    FontColorOverride = Color.FromHex("#7CC4DE"),
                    HorizontalExpand = true,
                    ClipText = true
                });
                row.AddChild(identityCol);

                var hpPct = (int) MathF.Round(Math.Clamp(s.HealthRatio, 0f, 1f) * 100f);
                var hpText = !s.IsAlive
                    ? "DEAD"
                    : s.IsCritical
                        ? $"CRIT ({s.TotalDamage} DMG)"
                        : !s.HasVitals
                            ? "VITALS: ON"
                            : s.TotalDamage > 0
                                ? $"{hpPct}% (-{s.TotalDamage})"
                                : "100% HEALTHY";
                var hpBar = new ContentProgressBar
                {
                    Value = !s.IsAlive ? 0f : (s.HasVitals ? s.HealthRatio : 1f),
                    OverlayText = hpText,
                    MinWidth = 132f,
                    MinHeight = 20f,
                    FillColor = accent.WithAlpha(0.75f),
                    BorderColor = accent.WithAlpha(0.85f),
                    BackgroundColor = Color.FromHex("#081018"),
                    VerticalAlignment = VAlignment.Center
                };
                row.AddChild(hpBar);

                var capturedName = s.Name;
                var coordsBtn = new ContentButton
                {
                    Text = s.HasCoordinates ? s.CoordinatesText : "No GPS",
                    Disabled = !s.HasCoordinates,
                    MinWidth = 104f,
                    ToolTip = s.HasCoordinates ? "Locate on station map" : "Suit sensor coordinates disabled"
                };
                coordsBtn.OnPressed += _ =>
                {
                    _selectedCrewName = capturedName;
                    SetMapMode(true);
                };
                row.AddChild(coordsBtn);

                card.AddChild(row);
                _listContainer.AddChild(card);

                if (s.HasCoordinates && s.Entity is { } entNet)
                {
                    var isSel = selectedEntry == s;
                    var markerColor = isSel ? Color.FromHex("#00FFCC") : accent;
                    markers.Add(new DeviceNavMapMarker(
                        entNet,
                        s.Name,
                        $"{s.Name} ({s.JobTitle})",
                        s.GridEntity,
                        s.LocalPosition,
                        markerColor,
                        Selected: isSel,
                        Active: s.IsAlive,
                        Blinks: !s.IsAlive || s.IsCritical));
                }
            }
        }

        var summary = selectedEntry != null
            ? $"Selected: {selectedEntry.Name} ({selectedEntry.JobTitle}) | {(!selectedEntry.IsAlive ? "DEAD" : selectedEntry.IsCritical ? "CRIT" : "ALIVE")} | Dmg: {selectedEntry.TotalDamage} | Pos: {selectedEntry.CoordinatesText}"
            : $"Auto-syncing suit sensors ({markers.Count} with coordinates).";
        _selectedInfoLabel.Text = summary;
        _selectedInfoLabel.Visible = !_mapMode;
        _mapSelector.SetMarkers(markers, summary, state.StationGrid);
    }
}
