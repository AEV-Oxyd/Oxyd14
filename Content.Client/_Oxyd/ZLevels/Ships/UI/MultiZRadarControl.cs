using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.ZLevels.Ships;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Shared.Input;

namespace Content.Client._Oxyd.ZLevels.Ships.UI;

/// <summary>
/// Layered multi-Z tactical ship weapons radar control deriving from <see cref="ContentControl"/>
/// (implementing <see cref="IInputRelayTarget"/>). Renders strictly from server-pushed
/// <see cref="ShipWeaponsRadarState"/> snapshots without relying on client-side PVS grid streaming.
/// </summary>
public sealed class MultiZRadarControl : ContentControl
{
    [Dependency] private IResourceCache _resourceCache = default!;
    [Dependency] private IInputManager _inputManager = default!;

    private const float MinRadarRange = 32f;
    private const float DefaultRadarRange = 128f;
    private const float ScrollZoomStep = 0.14f;
    private const float DepthParallaxStepPx = 3f;

    private static readonly Color BackingColor = new(0.05f, 0.07f, 0.09f);
    private static readonly Color GridCircleColor = new(0.25f, 0.45f, 0.40f, 0.18f);
    private static readonly Color LowerDeckTint = new(0.45f, 0.68f, 0.92f);
    private static readonly Color UpperDeckTint = new(0.96f, 0.72f, 0.28f);
    private static readonly Color ReticleColor = new(0.30f, 1.00f, 0.55f, 0.90f);

    private readonly Font _font;
    private readonly HashSet<NetEntity> _selectedWeapons = new();
    private readonly List<ShipRadarContact> _sortedContacts = new(16);
    private readonly Vector2[] _fillQuad = new Vector2[4];
    private readonly Vector2[] _crossDiamond = new Vector2[5];
    private Vector2[] _hullVertsBuffer = new Vector2[64];

    private ShipWeaponsRadarState? _state;
    private float _worldRange = DefaultRadarRange;
    private Vector2? _cursorLocalPx;
    private bool _cursorInside;

    public bool UseDepthOffset { get; set; } = true;

    public Vector2? HoveredWorldPosition { get; private set; }
    public ShipRadarContact? HoveredContact { get; private set; }

    public event Action<Vector2, int>? OnFireRequested;
    public event Action<int>? OnDeckStepRequested;
    public event Action<Vector2?, ShipRadarContact?>? OnCursorTelemetryChanged;

    public MultiZRadarControl()
    {
        IoCManager.InjectDependencies(this);
        MouseFilter = MouseFilterMode.Stop;
        RectClipContent = true;
        MinSize = new Vector2(420f, 420f);
        HorizontalExpand = true;
        VerticalExpand = true;

        _font = new VectorFont(
            _resourceCache.GetResource<FontResource>("/Fonts/NotoSans/NotoSans-Regular.ttf"),
            11);
    }

    public void UpdateState(ShipWeaponsRadarState state)
    {
        _state = state;
        var maxRange = MathF.Max(MinRadarRange, state.MaxRange);
        _worldRange = Math.Clamp(_worldRange, MinRadarRange, maxRange);
        UpdateHoverTelemetry();
    }

    public void SetSelectedWeapons(IReadOnlyCollection<NetEntity> selected)
    {
        _selectedWeapons.Clear();
        foreach (var uid in selected)
            _selectedWeapons.Add(uid);
    }

    protected override void MouseEntered()
    {
        base.MouseEntered();
        _cursorInside = true;
    }

    protected override void MouseExited()
    {
        base.MouseExited();
        _cursorInside = false;
        _cursorLocalPx = null;
        HoveredWorldPosition = null;
        HoveredContact = null;
        OnCursorTelemetryChanged?.Invoke(null, null);
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);
        _cursorInside = true;
        _cursorLocalPx = args.RelativePixelPosition;
        UpdateHoverTelemetry();
    }

    protected override void MouseWheel(GUIMouseWheelEventArgs args)
    {
        base.MouseWheel(args);
        if (_state == null)
            return;

        if (_inputManager.IsKeyDown(Keyboard.Key.Shift))
        {
            var step = args.Delta.Y > 0 ? 1 : -1;
            OnDeckStepRequested?.Invoke(step);
            args.Handle();
            return;
        }

        var maxRange = MathF.Max(MinRadarRange, _state.MaxRange);
        _worldRange = Math.Clamp(_worldRange * (1f - args.Delta.Y * ScrollZoomStep), MinRadarRange, maxRange);
        UpdateHoverTelemetry();
        args.Handle();
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);
        if (_state == null)
            return;

        if (args.Function == EngineKeyFunctions.UIClick)
        {
            _cursorLocalPx = args.RelativePixelPosition;
            UpdateHoverTelemetry();
            if (HoveredWorldPosition is { } worldTarget)
                OnFireRequested?.Invoke(worldTarget, _state.TargetDepth);
            args.Handle();
        }
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        handle.DrawRect(PixelSizeBox, BackingColor);

        var center = PixelSize * 0.5f;
        var radius = MathF.Min(center.X, center.Y) - 8f;
        if (radius <= 16f)
            return;

        var scale = radius / MathF.Max(1f, _worldRange);
        DrawGridLines(handle, center, radius, scale);

        if (_state == null)
        {
            handle.DrawString(_font, center - new Vector2(45f, 6f), "NO SENSOR DATA", Color.Gray);
            return;
        }

        var originPos = _state.OriginWorldPos;
        var invOriginRot = -_state.OriginWorldRot;
        var targetDepth = _state.TargetDepth;

        // Draw contacts strictly bottom-to-top so upper/target decks overlay lower ghosts cleanly
        _sortedContacts.Clear();
        for (var i = 0; i < _state.Contacts.Count; i++)
            _sortedContacts.Add(_state.Contacts[i]);

        _sortedContacts.Sort((a, b) =>
        {
            var aIsTarget = a.Depth == targetDepth ? 1 : 0;
            var bIsTarget = b.Depth == targetDepth ? 1 : 0;
            if (aIsTarget != bIsTarget)
                return aIsTarget.CompareTo(bIsTarget);
            return a.Depth.CompareTo(b.Depth);
        });

        for (var i = 0; i < _sortedContacts.Count; i++)
        {
            var contact = _sortedContacts[i];
            var dz = contact.Depth - targetDepth;
            var screenOffset = UseDepthOffset ? new Vector2(0f, -dz * DepthParallaxStepPx * UIScale) : Vector2.Zero;

            Color edgeColor;
            if (dz == 0)
            {
                edgeColor = contact.IsSelf ? Color.MediumSpringGreen : contact.IffColor;
            }
            else if (dz < 0)
            {
                var alpha = MathF.Max(0.14f, 0.34f - 0.08f * (Math.Abs(dz) - 1));
                edgeColor = LowerDeckTint.WithAlpha(alpha);
            }
            else
            {
                var alpha = MathF.Max(0.16f, 0.38f - 0.08f * (Math.Abs(dz) - 1));
                edgeColor = UpperDeckTint.WithAlpha(alpha);
            }

            // Draw simplified perimeter hull segments
            var segs = contact.HullSegments;
            if (segs.Length >= 2)
            {
                if (_hullVertsBuffer.Length < segs.Length)
                    _hullVertsBuffer = new Vector2[segs.Length];

                for (var v = 0; v < segs.Length; v++)
                {
                    var worldPt = contact.WorldPosition + contact.WorldRotation.RotateVec(segs[v]);
                    _hullVertsBuffer[v] = WorldToScreen(worldPt, originPos, invOriginRot, center, scale) + screenOffset;
                }

                // Soft hull fill tint on active target depth
                if (dz == 0 && contact.LocalBounds.Width > 0f && contact.LocalBounds.Height > 0f)
                {
                    _fillQuad[0] = WorldToScreen(contact.WorldPosition + contact.WorldRotation.RotateVec(contact.LocalBounds.BottomLeft), originPos, invOriginRot, center, scale);
                    _fillQuad[1] = WorldToScreen(contact.WorldPosition + contact.WorldRotation.RotateVec(contact.LocalBounds.BottomRight), originPos, invOriginRot, center, scale);
                    _fillQuad[2] = WorldToScreen(contact.WorldPosition + contact.WorldRotation.RotateVec(contact.LocalBounds.TopRight), originPos, invOriginRot, center, scale);
                    _fillQuad[3] = WorldToScreen(contact.WorldPosition + contact.WorldRotation.RotateVec(contact.LocalBounds.TopLeft), originPos, invOriginRot, center, scale);
                    handle.DrawPrimitives(DrawPrimitiveTopology.TriangleFan, _fillQuad, edgeColor.WithAlpha(0.12f));
                }

                handle.DrawPrimitives(DrawPrimitiveTopology.LineList, _hullVertsBuffer.AsSpan(0, segs.Length), edgeColor);
            }

            // Draw IFF telemetry & lock brackets on active target depth
            if (dz == 0 && !contact.IsSelf)
            {
                var worldCenter = contact.WorldPosition + contact.WorldRotation.RotateVec(contact.LocalBounds.Center);
                var screenCenter = WorldToScreen(worldCenter, originPos, invOriginRot, center, scale);
                var dist = Vector2.Distance(originPos, worldCenter);
                var text = $"{contact.Label} [Z{contact.Depth:+#;-#;0}] {dist:0}m";
                handle.DrawString(_font, screenCenter + new Vector2(8f, -6f), text, edgeColor);

                // Crisp corner brackets
                const float b = 8f;
                handle.DrawLine(screenCenter + new Vector2(-b, -b), screenCenter + new Vector2(-b + 4f, -b), edgeColor);
                handle.DrawLine(screenCenter + new Vector2(-b, -b), screenCenter + new Vector2(-b, -b + 4f), edgeColor);
                handle.DrawLine(screenCenter + new Vector2(b, b), screenCenter + new Vector2(b - 4f, b), edgeColor);
                handle.DrawLine(screenCenter + new Vector2(b, b), screenCenter + new Vector2(b, b - 4f), edgeColor);
            }
        }

        // Draw own weapon mount pips & 3D firing solution lines toward cursor on TargetDepth
        var cursorWorld = HoveredWorldPosition;
        for (var i = 0; i < _state.Weapons.Count; i++)
        {
            var weapon = _state.Weapons[i];
            var selected = _selectedWeapons.Count == 0 || _selectedWeapons.Contains(weapon.MountUid);
            var wScreen = WorldToScreen(weapon.WorldPosition, originPos, invOriginRot, center, scale);
            var pipColor = selected
                ? (weapon.CooldownRemaining > 0.05f ? Color.Yellow : Color.Cyan)
                : Color.DarkGray;
            handle.DrawCircle(wScreen, selected ? 3.5f : 2.5f, pipColor, true);

            if (!selected || cursorWorld == null)
                continue;

            var solution = EvaluateFiringSolution(weapon, cursorWorld.Value, targetDepth, _state);
            var targetScreen = WorldToScreen(cursorWorld.Value, originPos, invOriginRot, center, scale);

            var lineColor = solution.Status switch
            {
                FiringSolutionStatus.Clear => Color.LimeGreen.WithAlpha(0.75f),
                FiringSolutionStatus.HitsIntermediateHull => Color.Orange.WithAlpha(0.85f),
                _ => Color.Crimson.WithAlpha(0.65f),
            };

            handle.DrawLine(wScreen, targetScreen, lineColor);

            if (solution.Status == FiringSolutionStatus.HitsIntermediateHull && solution.CrossingWorldPos is { } crossPos)
            {
                var crossScreen = WorldToScreen(crossPos, originPos, invOriginRot, center, scale);
                const float d = 5f;
                _crossDiamond[0] = crossScreen + new Vector2(0f, -d);
                _crossDiamond[1] = crossScreen + new Vector2(d, 0f);
                _crossDiamond[2] = crossScreen + new Vector2(0f, d);
                _crossDiamond[3] = crossScreen + new Vector2(-d, 0f);
                _crossDiamond[4] = crossScreen + new Vector2(0f, -d);
                handle.DrawPrimitives(DrawPrimitiveTopology.LineStrip, _crossDiamond, Color.Orange);
            }
        }

        // Draw live 3D projectile blips
        for (var i = 0; i < _state.Projectiles.Count; i++)
        {
            var proj = _state.Projectiles[i];
            var projDeck = (int) MathF.Floor(proj.WorldZ);
            var onTargetDeck = projDeck == targetDepth;
            var pScreen = WorldToScreen(proj.WorldPosition, originPos, invOriginRot, center, scale);
            var pColor = onTargetDeck ? Color.Yellow : Color.LightGray.WithAlpha(0.45f);
            handle.DrawCircle(pScreen, onTargetDeck ? 2.5f : 1.75f, pColor, true);

            if (proj.VelocityXY.LengthSquared() > 1f)
            {
                var tailWorld = proj.WorldPosition - Vector2.Normalize(proj.VelocityXY) * 2.5f;
                var tailScreen = WorldToScreen(tailWorld, originPos, invOriginRot, center, scale);
                handle.DrawLine(tailScreen, pScreen, pColor.WithAlpha(0.6f));
            }
        }

        // Draw center console marker
        handle.DrawCircle(center, 3f, Color.Lime, true);

        // Draw targeting reticle at cursor
        if (_cursorInside && _cursorLocalPx is { } cursorPx)
        {
            handle.DrawCircle(cursorPx, 9f, ReticleColor, false);
            handle.DrawLine(cursorPx + new Vector2(-13f, 0f), cursorPx + new Vector2(-5f, 0f), ReticleColor);
            handle.DrawLine(cursorPx + new Vector2(5f, 0f), cursorPx + new Vector2(13f, 0f), ReticleColor);
            handle.DrawLine(cursorPx + new Vector2(0f, -13f), cursorPx + new Vector2(0f, -5f), ReticleColor);
            handle.DrawLine(cursorPx + new Vector2(0f, 5f), cursorPx + new Vector2(0f, 13f), ReticleColor);
        }
    }

    private void DrawGridLines(DrawingHandleScreen handle, Vector2 center, float radius, float scale)
    {
        for (var r = 32f; r <= _worldRange; r *= 2f)
        {
            var pxR = r * scale;
            if (pxR > radius + 2f)
                break;

            handle.DrawCircle(center, pxR, GridCircleColor, false);
            handle.DrawString(_font, center + new Vector2(4f, -pxR + 2f), $"{r:0}m", GridCircleColor.WithAlpha(0.45f));
        }

        handle.DrawLine(center - new Vector2(radius, 0f), center + new Vector2(radius, 0f), GridCircleColor);
        handle.DrawLine(center - new Vector2(0f, radius), center + new Vector2(0f, radius), GridCircleColor);
    }

    private void UpdateHoverTelemetry()
    {
        if (!_cursorInside || _cursorLocalPx is not { } cursorPx || _state == null)
        {
            HoveredWorldPosition = null;
            HoveredContact = null;
            OnCursorTelemetryChanged?.Invoke(null, null);
            return;
        }

        var center = PixelSize * 0.5f;
        var radius = MathF.Min(center.X, center.Y) - 8f;
        if (radius <= 16f)
            return;

        var scale = radius / MathF.Max(1f, _worldRange);
        var worldPos = ScreenToWorld(cursorPx, _state.OriginWorldPos, _state.OriginWorldRot, center, scale);
        HoveredWorldPosition = worldPos;

        // Find nearest non-self contact near cursor (preferring active TargetDepth)
        ShipRadarContact? best = null;
        var bestDistSq = float.MaxValue;
        for (var i = 0; i < _state.Contacts.Count; i++)
        {
            var c = _state.Contacts[i];
            if (c.IsSelf)
                continue;

            var cWorld = c.WorldPosition + c.WorldRotation.RotateVec(c.LocalBounds.Center);
            var dSq = Vector2.DistanceSquared(worldPos, cWorld);
            var threshold = MathF.Max(12f, MathF.Max(c.LocalBounds.Width, c.LocalBounds.Height));
            if (dSq > threshold * threshold)
                continue;

            if (c.Depth == _state.TargetDepth)
                dSq *= 0.25f;

            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                best = c;
            }
        }

        HoveredContact = best;
        OnCursorTelemetryChanged?.Invoke(HoveredWorldPosition, HoveredContact);
    }

    public static FiringSolution EvaluateFiringSolution(
        ShipWeaponMountSummary weapon,
        Vector2 worldTargetXY,
        int targetDepth,
        ShipWeaponsRadarState state)
    {
        var delta = worldTargetXY - weapon.WorldPosition;
        var dist = delta.Length();
        if (dist < 0.25f || dist > weapon.MaxRange)
            return new FiringSolution(FiringSolutionStatus.OutOfLimits, null);

        var originZ = weapon.Depth + weapon.MuzzleLocalZ;
        var targetZ = targetDepth + 0.50f;
        var zSlope = (targetZ - originZ) / dist;

        if (!ShipWeaponMountComponent.IsZDeltaWithinLimits(zSlope, weapon.MinElevationDeg, weapon.MaxElevationDeg))
            return new FiringSolution(FiringSolutionStatus.OutOfLimits, null);

        // Check if trajectory crosses an integer Z-plane inside an intermediate deck's hull bounds
        if (MathF.Abs(zSlope) > 1e-4f)
        {
            var goingUp = zSlope > 0f;
            var dir = delta / dist;
            var curZ = originZ;
            var s = 0f;

            for (var step = 0; step < 8; step++)
            {
                var nextPlane = goingUp ? MathF.Floor(curZ) + 1f : MathF.Floor(curZ);
                if (!goingUp && MathF.Abs(curZ - nextPlane) < 1e-4f)
                    nextPlane -= 1f;

                var sCross = (nextPlane - originZ) / zSlope;
                if (sCross <= s + 1e-3f || sCross >= dist - 0.5f)
                    break;

                var crossWorld = weapon.WorldPosition + dir * sCross;
                var boundaryDeck = goingUp ? (int) nextPlane : (int) nextPlane;
                for (var c = 0; c < state.Contacts.Count; c++)
                {
                    var contact = state.Contacts[c];
                    if (contact.IsSelf || contact.Depth != boundaryDeck)
                        continue;

                    var localCross = (-contact.WorldRotation).RotateVec(crossWorld - contact.WorldPosition);
                    if (contact.LocalBounds.Contains(localCross))
                        return new FiringSolution(FiringSolutionStatus.HitsIntermediateHull, crossWorld);
                }

                s = sCross;
                curZ = nextPlane + (goingUp ? 0.001f : -0.001f);
            }
        }

        return new FiringSolution(FiringSolutionStatus.Clear, null);
    }

    private static Vector2 WorldToScreen(Vector2 worldPos, Vector2 originPos, Angle invOriginRot, Vector2 center, float scale)
    {
        var rel = invOriginRot.RotateVec(worldPos - originPos);
        return center + new Vector2(rel.X * scale, -rel.Y * scale);
    }

    private static Vector2 ScreenToWorld(Vector2 screenPx, Vector2 originPos, Angle originRot, Vector2 center, float scale)
    {
        var rel = new Vector2((screenPx.X - center.X) / scale, -(screenPx.Y - center.Y) / scale);
        return originPos + originRot.RotateVec(rel);
    }

    public enum FiringSolutionStatus : byte
    {
        Clear,
        HitsIntermediateHull,
        OutOfLimits,
    }

    public readonly record struct FiringSolution(FiringSolutionStatus Status, Vector2? CrossingWorldPos);
}
