using System.Numerics;
using Content.Client.Gameplay;
using Content.Client.Resources;
using Content.Shared.Input;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.UI;

/// <summary>Which target a <see cref="ZoneSelector"/> represents.</summary>
public enum ZoneSelectorKind : byte
{
    /// <summary>Limb zone used when acting on yourself.</summary>
    Self,

    /// <summary>Limb zone used when acting on somebody else.</summary>
    Other,
}

/// <summary>
/// Owns the zone selection state (UI only) and the global drag gesture.
/// Hold <see cref="ContentKeyFunctions.ZoneSelectorDrag"/> (Alt by default) and click-drag anywhere on screen;
/// releasing Left click commits to <see cref="ZoneSelectorKind.Other"/> and releasing Right click commits to
/// <see cref="ZoneSelectorKind.Self"/> (even if the drag was started with the other mouse button).
/// </summary>
public sealed partial class ZoneSelectionUIController : UIController,
    IOnStateEntered<GameplayState>,
    IOnStateExited<GameplayState>
{
    private const string ZoneRsiDir = "/Textures/Oxyd/erisported/UI/zone_sel.rsi/";

    private static readonly ZoneTarget[] AllZones =
    [
        ZoneTarget.Head,
        ZoneTarget.Eyes,
        ZoneTarget.Mouth,
        ZoneTarget.Chest,
        ZoneTarget.Groin,
        ZoneTarget.LeftArm,
        ZoneTarget.RightArm,
        ZoneTarget.LeftLeg,
        ZoneTarget.RightLeg,
    ];

    [Dependency] private IInputManager _input = default!;
    [Dependency] private IResourceCache _res = default!;

    private readonly List<ZoneSelector> _selectors = new();
    private readonly Dictionary<ZoneSelectorKind, ZoneTarget> _zones = new()
    {
        { ZoneSelectorKind.Self, ZoneTarget.Chest },
        { ZoneSelectorKind.Other, ZoneTarget.Chest },
    };
    private readonly HashSet<Keyboard.Key> _swallowedButtons = new();

    private ZoneDragMode _dragMode = ZoneDragMode.Directional;
    private bool _dragging;
    private ZoneSelectorKind _previewKind;
    private Vector2 _dragStart;
    private Vector2 _dragCurrent;
    private DragOverlay? _overlay;

    /// <summary>Raised when a zone is committed (click or finished drag).</summary>
    public event Action<ZoneSelectorKind, ZoneTarget>? ZoneChanged;

    public event Action<ZoneDragMode>? DragModeChanged;

    /// <summary>Angles used by <see cref="ZoneDragMode.Angle"/>; edit to remap body parts.</summary>
    public Dictionary<ZoneTarget, float> Angles { get; } = new(ZoneDragGesture.DefaultAngles);

    public ZoneDragMode DragMode
    {
        get => _dragMode;
        set
        {
            if (_dragMode == value)
                return;

            _dragMode = value;
            DragModeChanged?.Invoke(value);
        }
    }

    public ZoneTarget GetZone(ZoneSelectorKind kind) => _zones[kind];

    public void SetZone(ZoneSelectorKind kind, ZoneTarget zone)
    {
        _zones[kind] = zone;
        foreach (var selector in _selectors)
        {
            if (selector.Kind == kind)
                selector.Selected = zone;
        }
    }

    /// <summary>Commits a zone chosen by clicking a selector or finishing a drag.</summary>
    public void Commit(ZoneSelectorKind kind, ZoneTarget zone)
    {
        SetZone(kind, zone);
        ZoneChanged?.Invoke(kind, zone);
    }

    public void Register(ZoneSelector selector)
    {
        if (_selectors.Contains(selector))
            return;

        _selectors.Add(selector);
        selector.Selected = _zones[selector.Kind];
    }

    public void Unregister(ZoneSelector selector)
    {
        _selectors.Remove(selector);
    }

    public void OnStateEntered(GameplayState state)
    {
        _input.FirstChanceOnKeyEvent += OnFirstChanceKeyEvent;

        var zoneTex = new Dictionary<ZoneTarget, Texture>();
        foreach (var zone in AllZones)
        {
            zoneTex[zone] = _res.GetTexture(ZoneRsiDir + zone.SpriteState() + ".png");
        }

        _overlay = new DragOverlay(zoneTex) { Visible = false };
        UIManager.PopupRoot.AddChild(_overlay);
        LayoutContainer.SetAnchorPreset(_overlay, LayoutContainer.LayoutPreset.Wide);
    }

    public void OnStateExited(GameplayState state)
    {
        _input.FirstChanceOnKeyEvent -= OnFirstChanceKeyEvent;
        _swallowedButtons.Clear();
        EndDrag(commit: false, _previewKind);

        _overlay?.Orphan();
        _overlay = null;
    }

    private void OnFirstChanceKeyEvent(KeyEventArgs args, KeyEventType type)
    {
        if (type == KeyEventType.Repeat)
            return;

        if (args.Key is not (Keyboard.Key.MouseLeft or Keyboard.Key.MouseRight))
            return;

        var kind = args.Key == Keyboard.Key.MouseRight ? ZoneSelectorKind.Self : ZoneSelectorKind.Other;

        if (type == KeyEventType.Down)
        {
            if (!_dragging)
            {
                if (!IsDragBindHeld())
                    return;

                _swallowedButtons.Add(args.Key);
                BeginDrag(kind);
                args.Handle();
                return;
            }

            // Already dragging: pressing the other mouse button switches the live preview to its target.
            _swallowedButtons.Add(args.Key);
            if (_previewKind != kind)
            {
                SetZone(_previewKind, _zones[_previewKind]);
                _previewKind = kind;
                PreviewZone(kind, ResolveCurrent());
            }

            args.Handle();
            return;
        }

        if (type == KeyEventType.Up)
        {
            if (_dragging)
            {
                _swallowedButtons.Remove(args.Key);
                if (_previewKind != kind)
                    SetZone(_previewKind, _zones[_previewKind]);

                EndDrag(commit: true, kind);
                args.Handle();
                return;
            }

            // Swallow the matching release of a mouse button whose press was consumed during the drag.
            if (_swallowedButtons.Remove(args.Key))
                args.Handle();
        }
    }

    private bool IsDragBindHeld()
    {
        foreach (var binding in _input.GetKeyBindings(ContentKeyFunctions.ZoneSelectorDrag))
        {
            if (IsKeyHeld(binding.BaseKey) &&
                IsModHeld(binding.Mod1) &&
                IsModHeld(binding.Mod2) &&
                IsModHeld(binding.Mod3))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsKeyHeld(Keyboard.Key key) => key != Keyboard.Key.Unknown && _input.IsKeyDown(key);

    private bool IsModHeld(Keyboard.Key key) => key == Keyboard.Key.Unknown || _input.IsKeyDown(key);

    public override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);

        if (!_dragging)
            return;

        _dragCurrent = _input.MouseScreenPosition.Position;
        var zone = ResolveCurrent();
        PreviewZone(_previewKind, zone);
        _overlay?.Update(_dragStart, _dragCurrent, _dragMode, Angles, zone);
    }

    private void PreviewZone(ZoneSelectorKind kind, ZoneTarget zone)
    {
        foreach (var selector in _selectors)
        {
            if (selector.Kind == kind)
                selector.Selected = zone;
        }
    }

    private ZoneTarget ResolveCurrent()
    {
        // Gesture thresholds are in UI units, mouse positions are in pixels.
        var scale = UIManager.RootControl.UIScale;
        var delta = (_dragCurrent - _dragStart) / (scale <= 0f ? 1f : scale);
        return ZoneDragGesture.Resolve(delta, _dragMode, Angles);
    }

    private void BeginDrag(ZoneSelectorKind kind)
    {
        _dragging = true;
        _previewKind = kind;
        _dragStart = _input.MouseScreenPosition.Position;
        _dragCurrent = _dragStart;

        var zone = ResolveCurrent();
        PreviewZone(kind, zone);

        if (_overlay != null)
        {
            _overlay.Update(_dragStart, _dragCurrent, _dragMode, Angles, zone);
            _overlay.Visible = true;
        }
    }

    private void EndDrag(bool commit, ZoneSelectorKind targetKind)
    {
        if (!_dragging)
            return;

        _dragging = false;
        if (_overlay != null)
            _overlay.Visible = false;

        if (commit)
        {
            Commit(targetKind, ResolveCurrent());
            return;
        }

        // Cancelled: restore the previously committed zone.
        SetZone(_previewKind, _zones[_previewKind]);
    }

    /// <summary>
    /// Full-screen, input-transparent overlay that draws the drag line, threshold rings,
    /// and upscaled limb highlight icons at the positions / angles where each zone is selected.
    /// </summary>
    private sealed class DragOverlay : Control
    {
        private static readonly Color LineColor = Color.FromHex("#00D4FF");
        private static readonly Color GuideRingColor = Color.FromHex("#00D4FF38");
        private static readonly Color BackingColor = Color.FromHex("#0A1018B8");
        private static readonly Color SelectedBackingColor = Color.FromHex("#0F2A3CE0");
        private static readonly Color IdleRingColor = Color.FromHex("#00D4FF60");
        private static readonly Color LimbTintIdle = Color.White.WithAlpha(0.8f);

        private const float IdleIconSize = 26f;
        private const float SelectedIconSize = 32f;
        private const float MaxUpscale = 4.5f;

        private readonly Dictionary<ZoneTarget, Texture> _zoneTextures;

        private Vector2 _start;
        private Vector2 _end;
        private ZoneDragMode _mode;
        private IReadOnlyDictionary<ZoneTarget, float>? _angles;
        private ZoneTarget _selected;

        public DragOverlay(Dictionary<ZoneTarget, Texture> zoneTextures)
        {
            _zoneTextures = zoneTextures;
            MouseFilter = MouseFilterMode.Ignore;
        }

        public void Update(
            Vector2 start,
            Vector2 end,
            ZoneDragMode mode,
            IReadOnlyDictionary<ZoneTarget, float> angles,
            ZoneTarget selected)
        {
            _start = start;
            _end = end;
            _mode = mode;
            _angles = angles;
            _selected = selected;
        }

        protected override void Draw(DrawingHandleScreen handle)
        {
            base.Draw(handle);

            var scale = UIScale <= 0f ? 1f : UIScale;

            // Draw threshold guide rings around the drag origin.
            handle.DrawCircle(_start, ZoneDragGesture.DeadZone * scale, GuideRingColor, filled: false);
            var outerRadius = _mode == ZoneDragMode.Angle
                ? ZoneDragGesture.AngleMarkerDistance
                : ZoneDragGesture.DrasticDistance;
            handle.DrawCircle(_start, outerRadius * scale, GuideRingColor, filled: false);

            // Drag line from origin to current cursor.
            handle.DrawLine(_start, _end, LineColor);

            // Draw each zone's upscaled highlight icon at its target offset / angle.
            foreach (var (zone, offset) in ZoneDragGesture.Markers(_mode, _angles))
            {
                var isSelected = zone == _selected;
                var center = _start + offset * scale;
                var iconSize = (isSelected ? SelectedIconSize : IdleIconSize) * scale;
                var radius = iconSize * 0.56f;

                handle.DrawCircle(center, radius, isSelected ? SelectedBackingColor : BackingColor, filled: true);
                handle.DrawCircle(center, radius, isSelected ? LineColor : IdleRingColor, filled: false);

                if (_zoneTextures.TryGetValue(zone, out var limbTex))
                {
                    var bounds = ZoneMasks.GetBounds(zone);
                    var subRegion = new UIBox2(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                    var maxDim = iconSize * 0.78f;
                    var zoom = MathF.Min(maxDim / MathF.Max(bounds.Width, bounds.Height), MaxUpscale * scale);
                    var drawSize = new Vector2(bounds.Width * zoom, bounds.Height * zoom);
                    var rect = new UIBox2(center - drawSize * 0.5f, center + drawSize * 0.5f);

                    handle.DrawTextureRectRegion(limbTex, rect, subRegion, isSelected ? Color.White : LimbTintIdle);
                }
            }
        }
    }
}
