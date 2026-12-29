using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.ZLevels.Ships;
using Robust.Client.UserInterface.CustomControls;

namespace Content.Client._Oxyd.ZLevels.Ships.UI;

/// <summary>
/// Multi-Z ship weapons console window combining <see cref="MultiZRadarControl"/>,
/// a vertical Z-Deck selector rail, a live 3D <see cref="ShipElevationProfileControl"/>,
/// and per-deck ship weapon battery selectors using Oxyd <see cref="ContentControl"/> widgets.
/// </summary>
public sealed class ShipWeaponsWindow : DefaultWindow
{
    private readonly MultiZRadarControl _radar;
    private readonly ShipElevationProfileControl _elevationProfile;
    private readonly ContentLabel _headerLabel;
    private readonly ContentBoxContainer _deckButtonsBox;
    private readonly ContentBoxContainer _weaponsListBox;

    private readonly HashSet<NetEntity> _selectedWeapons = new();
    private readonly Dictionary<NetEntity, ContentCheckBox> _weaponCheckboxes = new();
    private ShipWeaponsRadarState? _lastState;

    public event Action<int>? OnTargetDepthSelected;
    public event Action<Vector2, int, List<NetEntity>>? OnFireWeapons;

    public ShipWeaponsWindow()
    {
        Title = "Multi-Z Ship Weapons & Tactical Radar";
        SetSize = new Vector2(780f, 540f);
        MinSize = new Vector2(680f, 460f);

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8,
        };

        // Left pane: telemetry header + multi-Z layered radar
        var leftPane = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 4,
        };

        _headerLabel = new ContentLabel
        {
            Text = "TARGET Z: DECK 0 | RANGE: --",
        };
        leftPane.AddChild(_headerLabel);

        _radar = new MultiZRadarControl();
        leftPane.AddChild(_radar);
        root.AddChild(leftPane);

        // Right pane: Deck selector rail + Side-Elevation 3D strip + Weapon batteries
        var rightPane = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            MinWidth = 235f,
            VerticalExpand = true,
            SeparationOverride = 6,
        };

        rightPane.AddChild(new ContentLabel { Text = "DECK SELECTOR (Shift+Wheel)" });
        _deckButtonsBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 3,
        };
        rightPane.AddChild(_deckButtonsBox);

        _elevationProfile = new ShipElevationProfileControl();
        rightPane.AddChild(_elevationProfile);

        rightPane.AddChild(new ContentLabel { Text = "WEAPON BATTERIES" });
        _weaponsListBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            VerticalExpand = true,
            SeparationOverride = 3,
        };
        rightPane.AddChild(_weaponsListBox);

        root.AddChild(rightPane);
        ContentsContainer.AddChild(root);

        _radar.OnFireRequested += (worldTarget, targetDepth) =>
        {
            var list = new List<NetEntity>();
            if (_lastState != null)
            {
                for (var i = 0; i < _lastState.Weapons.Count; i++)
                {
                    var uid = _lastState.Weapons[i].MountUid;
                    if (_selectedWeapons.Count == 0 || _selectedWeapons.Contains(uid))
                        list.Add(uid);
                }
            }

            if (list.Count > 0)
                OnFireWeapons?.Invoke(worldTarget, targetDepth, list);
        };

        _radar.OnDeckStepRequested += step =>
        {
            if (_lastState == null || _lastState.Decks.Count == 0)
                return;

            var sorted = new List<int>(_lastState.Decks.Count);
            for (var i = 0; i < _lastState.Decks.Count; i++)
                sorted.Add(_lastState.Decks[i].Depth);
            sorted.Sort();

            var idx = sorted.IndexOf(_lastState.TargetDepth);
            if (idx < 0)
                idx = 0;
            var nextIdx = Math.Clamp(idx + step, 0, sorted.Count - 1);
            OnTargetDepthSelected?.Invoke(sorted[nextIdx]);
        };

        _radar.OnCursorTelemetryChanged += (worldPos, contact) =>
        {
            _elevationProfile.SetTelemetry(worldPos, contact);
            UpdateHeaderText(worldPos, contact);
        };
    }

    public void UpdateState(ShipWeaponsRadarState state)
    {
        _lastState = state;
        _radar.UpdateState(state);
        _elevationProfile.UpdateState(state);

        RebuildDeckSelector(state);
        RebuildWeaponList(state);
        UpdateHeaderText(_radar.HoveredWorldPosition, _radar.HoveredContact);
    }

    private void RebuildDeckSelector(ShipWeaponsRadarState state)
    {
        _deckButtonsBox.DisposeAllChildren();

        var sorted = new List<ShipDeckSummary>(state.Decks);
        sorted.Sort((a, b) => b.Depth.CompareTo(a.Depth));

        for (var i = 0; i < sorted.Count; i++)
        {
            var deck = sorted[i];
            var ownTag = deck.Depth == state.OwnDepth ? " [OWN]" : string.Empty;
            var tgtTag = deck.Depth == state.TargetDepth ? "> " : "  ";
            var btn = new ContentButton($"{tgtTag}Z{deck.Depth:+#;-#;0} {deck.DeckName}{ownTag} ({deck.ContactCount})")
            {
                ToggleMode = true,
                Pressed = deck.Depth == state.TargetDepth,
                HorizontalExpand = true,
            };

            var capturedDepth = deck.Depth;
            btn.OnPressed += _ => OnTargetDepthSelected?.Invoke(capturedDepth);
            _deckButtonsBox.AddChild(btn);
        }
    }

    private void RebuildWeaponList(ShipWeaponsRadarState state)
    {
        // Auto-select newly discovered ship weapons
        var validSet = new HashSet<NetEntity>();
        for (var i = 0; i < state.Weapons.Count; i++)
        {
            var w = state.Weapons[i];
            validSet.Add(w.MountUid);
            if (!_weaponCheckboxes.ContainsKey(w.MountUid))
                _selectedWeapons.Add(w.MountUid);
        }

        _selectedWeapons.RemoveWhere(uid => !validSet.Contains(uid));
        _weaponsListBox.DisposeAllChildren();
        _weaponCheckboxes.Clear();

        for (var i = 0; i < state.Weapons.Count; i++)
        {
            var w = state.Weapons[i];
            var status = w.CooldownRemaining > 0.05f ? $" ({w.CooldownRemaining:0.0}s)" : " [RDY]";
            var cb = new ContentCheckBox($"[Z{w.Depth:+#;-#;0}] {w.Name}{status}")
            {
                Pressed = _selectedWeapons.Contains(w.MountUid),
                HorizontalExpand = true,
            };

            var capturedUid = w.MountUid;
            cb.OnToggled += args =>
            {
                if (args.Pressed)
                    _selectedWeapons.Add(capturedUid);
                else
                    _selectedWeapons.Remove(capturedUid);

                _radar.SetSelectedWeapons(_selectedWeapons);
                _elevationProfile.SetSelectedWeapons(_selectedWeapons);
            };

            _weaponCheckboxes[w.MountUid] = cb;
            _weaponsListBox.AddChild(cb);
        }

        _radar.SetSelectedWeapons(_selectedWeapons);
        _elevationProfile.SetSelectedWeapons(_selectedWeapons);
    }

    private void UpdateHeaderText(Vector2? worldPos, ShipRadarContact? contact)
    {
        if (_lastState == null)
            return;

        var rangeStr = worldPos is { } pos
            ? $"{Vector2.Distance(_lastState.OriginWorldPos, pos):0.0}m"
            : "--";
        var lockStr = contact != null ? $" | TGT: {contact.Label}" : string.Empty;
        _headerLabel.Text = $"TARGET Z: {_lastState.TargetDepth:+#;-#;0} | RANGE: {rangeStr}{lockStr}";
    }
}
