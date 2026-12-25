using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.ZLevels.Ships;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;

namespace Content.Client._Oxyd.ZLevels.Ships.UI;

/// <summary>
/// Compact Side-Elevation 3D Cross-Section schematic strip displaying own multi-Z ship decks
/// (left), target ship decks (right), and live 3D ballistic firing trajectories across Z-levels.
/// Derives from <see cref="ContentControl"/> to support <see cref="IInputRelayTarget"/>.
/// </summary>
public sealed class ShipElevationProfileControl : ContentControl
{
    [Dependency] private IResourceCache _resourceCache = default!;

    private static readonly Color BackingColor = new(0.06f, 0.08f, 0.11f);
    private static readonly Color OwnDeckColor = new(0.28f, 0.85f, 0.65f);
    private static readonly Color TargetDeckActiveColor = new(1.00f, 0.78f, 0.25f);
    private static readonly Color TargetDeckDimColor = new(0.45f, 0.55f, 0.68f, 0.55f);

    private readonly Font _font;
    private readonly HashSet<NetEntity> _selectedWeapons = new();
    private readonly List<int> _sortedDepths = new(8);
    private readonly Dictionary<int, float> _depthToY = new(8);

    private ShipWeaponsRadarState? _state;
    private Vector2? _cursorWorld;
    private ShipRadarContact? _hoveredContact;

    public ShipElevationProfileControl()
    {
        IoCManager.InjectDependencies(this);
        MinSize = new Vector2(200f, 110f);
        RectClipContent = true;

        _font = new VectorFont(
            _resourceCache.GetResource<FontResource>("/Fonts/NotoSans/NotoSans-Regular.ttf"),
            10);
    }

    public void UpdateState(ShipWeaponsRadarState state)
    {
        _state = state;
    }

    public void SetSelectedWeapons(IReadOnlyCollection<NetEntity> selected)
    {
        _selectedWeapons.Clear();
        foreach (var uid in selected)
            _selectedWeapons.Add(uid);
    }

    public void SetTelemetry(Vector2? cursorWorld, ShipRadarContact? hoveredContact)
    {
        _cursorWorld = cursorWorld;
        _hoveredContact = hoveredContact;
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);
        handle.DrawRect(PixelSizeBox, BackingColor);

        if (_state == null || _state.Decks.Count == 0)
        {
            handle.DrawString(_font, new Vector2(8f, 8f), "SIDE PROFILE: IDLE", Color.Gray);
            return;
        }

        // Collect unique sorted depths (highest Z at top)
        _sortedDepths.Clear();
        for (var i = 0; i < _state.Decks.Count; i++)
            _sortedDepths.Add(_state.Decks[i].Depth);
        _sortedDepths.Sort((a, b) => b.CompareTo(a));

        var padTop = 18f * UIScale;
        var padBottom = 10f * UIScale;
        var availH = MathF.Max(20f, PixelHeight - padTop - padBottom);
        var rowStep = availH / Math.Max(1, _sortedDepths.Count);
        var leftX = 36f * UIScale;
        var ownBarW = 46f * UIScale;
        var rightX = PixelWidth - 58f * UIScale;
        var tgtBarW = 46f * UIScale;
        var barH = MathF.Min(12f * UIScale, rowStep * 0.55f);

        handle.DrawString(_font, new Vector2(6f, 2f), "3D ELEVATION PROFILE", Color.LightSteelBlue);

        _depthToY.Clear();
        for (var i = 0; i < _sortedDepths.Count; i++)
        {
            var d = _sortedDepths[i];
            var y = padTop + (i + 0.5f) * rowStep;
            _depthToY[d] = y;

            handle.DrawString(_font, new Vector2(4f, y - 6f), $"Z{d:+#;-#;0}", d == _state.TargetDepth ? TargetDeckActiveColor : Color.Gray);

            // Own ship deck slab
            var hasOwnDeck = false;
            for (var c = 0; c < _state.Contacts.Count; c++)
            {
                if (_state.Contacts[c].IsSelf && _state.Contacts[c].Depth == d)
                {
                    hasOwnDeck = true;
                    break;
                }
            }

            if (hasOwnDeck || d == _state.OwnDepth)
            {
                handle.DrawRect(new UIBox2(leftX, y - barH * 0.5f, leftX + ownBarW, y + barH * 0.5f),
                    OwnDeckColor.WithAlpha(d == _state.OwnDepth ? 0.85f : 0.45f));
            }

            // Target ship deck slab
            var hasTargetDeck = false;
            for (var c = 0; c < _state.Contacts.Count; c++)
            {
                var contact = _state.Contacts[c];
                if (contact.IsSelf || contact.Depth != d)
                    continue;

                if (_hoveredContact?.AssemblyUid != null && contact.AssemblyUid != _hoveredContact.AssemblyUid)
                    continue;

                hasTargetDeck = true;
                break;
            }

            var tgtColor = d == _state.TargetDepth
                ? TargetDeckActiveColor.WithAlpha(hasTargetDeck ? 0.90f : 0.35f)
                : TargetDeckDimColor.WithAlpha(hasTargetDeck ? 0.60f : 0.18f);
            handle.DrawRect(new UIBox2(rightX, y - barH * 0.5f, rightX + tgtBarW, y + barH * 0.5f), tgtColor);
        }

        // Draw live 3D trajectory arcs from active weapon decks to TargetDepth
        if (_depthToY.TryGetValue(_state.TargetDepth, out var targetY))
        {
            var tgtPoint = new Vector2(rightX, targetY);
            for (var i = 0; i < _state.Weapons.Count; i++)
            {
                var w = _state.Weapons[i];
                if (_selectedWeapons.Count > 0 && !_selectedWeapons.Contains(w.MountUid))
                    continue;

                if (!_depthToY.TryGetValue(w.Depth, out var wY))
                    continue;

                var srcPoint = new Vector2(leftX + ownBarW, wY);
                var color = Color.LimeGreen;
                if (_cursorWorld is { } worldTarget)
                {
                    var sol = MultiZRadarControl.EvaluateFiringSolution(w, worldTarget, _state.TargetDepth, _state);
                    color = sol.Status switch
                    {
                        MultiZRadarControl.FiringSolutionStatus.Clear => Color.LimeGreen,
                        MultiZRadarControl.FiringSolutionStatus.HitsIntermediateHull => Color.Orange,
                        _ => Color.Crimson,
                    };
                }

                handle.DrawLine(srcPoint, tgtPoint, color);
                handle.DrawCircle(srcPoint, 2.5f, Color.Cyan, true);
            }

            handle.DrawCircle(tgtPoint, 3f, TargetDeckActiveColor, true);
        }
    }
}
