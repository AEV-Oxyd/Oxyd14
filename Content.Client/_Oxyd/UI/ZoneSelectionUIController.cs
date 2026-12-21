using System.Numerics;
using Content.Client.Gameplay;
using Content.Client.Resources;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Limbs;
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
    Self,
    Other,
}

/// <summary>
/// Owns the multi-select <see cref="OxydLimb"/> UI state and the global drag gesture.
/// </summary>
public sealed partial class ZoneSelectionUIController : UIController,
    IOnStateEntered<GameplayState>,
    IOnStateExited<GameplayState>
{
    [Dependency] private IInputManager _input = default!;
    [Dependency] private IResourceCache _res = default!;

    private const string ZoneRsiDir = "/Textures/Oxyd/erisported/UI/zone_sel.rsi/";

    private readonly List<ZoneSelector> _selectors = new();
    private readonly Dictionary<ZoneSelectorKind, OxydLimb> _zones = new()
    {
        { ZoneSelectorKind.Self, OxydLimb.Chest },
        { ZoneSelectorKind.Other, OxydLimb.Chest },
    };
    private readonly HashSet<Keyboard.Key> _swallowedButtons = new();

    private ZoneDragMode _dragMode = ZoneDragMode.Directional;
    private bool _dragging;
    private ZoneSelectorKind _previewKind;
    private Vector2 _dragStart;
    private Vector2 _dragCurrent;
    private DragOverlay? _overlay;

    public event Action<ZoneSelectorKind, OxydLimb>? ZoneChanged;
    public event Action<ZoneDragMode>? DragModeChanged;

    public Dictionary<OxydLimb, float> Angles { get; } = new(ZoneDragGesture.DefaultAngles);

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

    public OxydLimb GetSelected(ZoneSelectorKind kind) => _zones[kind];
    public OxydLimb GetZone(ZoneSelectorKind kind) => _zones[kind];

    public void SetZone(ZoneSelectorKind kind, OxydLimb limbs)
    {
        var sanitized = limbs.Sanitize();
        _zones[kind] = sanitized;
        foreach (var selector in _selectors)
        {
            if (selector.Kind == kind)
                selector.Selected = sanitized;
        }
    }

    public void Commit(ZoneSelectorKind kind, OxydLimb limbs)
    {
        var sanitized = limbs.Sanitize();
        SetZone(kind, sanitized);
        ZoneChanged?.Invoke(kind, sanitized);
    }

    public void ToggleLimb(ZoneSelectorKind kind, OxydLimb singleLimb)
    {
        var next = _zones[kind] ^ singleLimb;
        if ((next & OxydLimb.All) == OxydLimb.None)
            return; // Always keep at least one limb selected.

        Commit(kind, next);
    }

    public void Register(ZoneSelector selector)
    {
        if (_selectors.Contains(selector))
            return;

        _selectors.Add(selector);
        selector.Selected = _zones[selector.Kind];
    }

    public void Unregister(ZoneSelector selector) => _selectors.Remove(selector);

    public void OnStateEntered(GameplayState state)
    {
        _input.FirstChanceOnKeyEvent += OnFirstChanceKeyEvent;

        var zoneTex = new Dictionary<OxydLimb, Texture>();
        foreach (var zone in OxydLimbExtensions.AllSingleLimbs)
            zoneTex[zone] = _res.GetTexture(ZoneRsiDir + zone.SpriteState() + ".png");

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
                return true;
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
        var hovered = ResolveCurrent();
        PreviewZone(_previewKind, hovered);
        _overlay?.Update(_dragStart, _dragCurrent, _dragMode, Angles, _zones[_previewKind], hovered);
    }

    private void PreviewZone(ZoneSelectorKind kind, OxydLimb hovered)
    {
        OxydLimb preview;
        if (_input.IsKeyDown(Keyboard.Key.Shift))
        {
            var toggled = _zones[kind] ^ hovered;
            preview = (toggled & OxydLimb.All) != OxydLimb.None ? toggled : _zones[kind];
        }
        else
        {
            preview = hovered;
        }

        foreach (var selector in _selectors)
        {
            if (selector.Kind == kind)
                selector.Selected = preview;
        }
    }

    private OxydLimb ResolveCurrent()
    {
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

        var hovered = ResolveCurrent();
        PreviewZone(kind, hovered);

        if (_overlay != null)
        {
            _overlay.Update(_dragStart, _dragCurrent, _dragMode, Angles, _zones[kind], hovered);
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
            var resolved = ResolveCurrent();
            if (_input.IsKeyDown(Keyboard.Key.Shift))
                ToggleLimb(targetKind, resolved);
            else
                Commit(targetKind, resolved);
            return;
        }

        SetZone(_previewKind, _zones[_previewKind]);
    }

    private sealed class DragOverlay : ContentControl
    {
        private static readonly Color LineColor = Color.FromHex("#00D4FF");
        private static readonly Color CommittedRingColor = Color.FromHex("#00A8CC");
        private static readonly Color GuideRingColor = Color.FromHex("#00D4FF38");
        private static readonly Color BackingColor = Color.FromHex("#0A1018B8");
        private static readonly Color CommittedBackingColor = Color.FromHex("#0C202ED0");
        private static readonly Color HoveredBackingColor = Color.FromHex("#0F364CE8");
        private static readonly Color IdleRingColor = Color.FromHex("#00D4FF60");
        private static readonly Color LimbTintIdle = Color.White.WithAlpha(0.72f);

        private const float IdleIconSize = 26f;
        private const float CommittedIconSize = 29f;
        private const float HoveredIconSize = 33f;
        private const float MaxUpscale = 4.5f;

        private readonly Dictionary<OxydLimb, Texture> _zoneTextures;

        private Vector2 _start;
        private Vector2 _end;
        private ZoneDragMode _mode;
        private IReadOnlyDictionary<OxydLimb, float>? _angles;
        private OxydLimb _committed;
        private OxydLimb _hovered;

        public DragOverlay(Dictionary<OxydLimb, Texture> zoneTextures)
        {
            _zoneTextures = zoneTextures;
            MouseFilter = MouseFilterMode.Ignore;
        }

        public void Update(
            Vector2 start,
            Vector2 end,
            ZoneDragMode mode,
            IReadOnlyDictionary<OxydLimb, float> angles,
            OxydLimb committed,
            OxydLimb hovered)
        {
            _start = start;
            _end = end;
            _mode = mode;
            _angles = angles;
            _committed = committed;
            _hovered = hovered;
        }

        protected override void Draw(DrawingHandleScreen handle)
        {
            base.Draw(handle);

            var scale = UIScale <= 0f ? 1f : UIScale;

            handle.DrawCircle(_start, ZoneDragGesture.DeadZone * scale, GuideRingColor, filled: false);
            var outerRadius = _mode == ZoneDragMode.Angle
                ? ZoneDragGesture.AngleMarkerDistance
                : ZoneDragGesture.DrasticDistance;
            handle.DrawCircle(_start, outerRadius * scale, GuideRingColor, filled: false);
            handle.DrawLine(_start, _end, LineColor);

            foreach (var (zone, offset) in ZoneDragGesture.Markers(_mode, _angles))
            {
                var isHovered = (_hovered & zone) != OxydLimb.None;
                var isCommitted = (_committed & zone) != OxydLimb.None;
                var center = _start + offset * scale;
                var iconSize = (isHovered ? HoveredIconSize : isCommitted ? CommittedIconSize : IdleIconSize) * scale;
                var radius = iconSize * 0.56f;

                var backing = isHovered ? HoveredBackingColor : isCommitted ? CommittedBackingColor : BackingColor;
                var ring = isHovered ? LineColor : isCommitted ? CommittedRingColor : IdleRingColor;

                handle.DrawCircle(center, radius, backing, filled: true);
                handle.DrawCircle(center, radius, ring, filled: false);

                if (_zoneTextures.TryGetValue(zone, out var limbTex))
                {
                    var bounds = ZoneMasks.GetBounds(zone);
                    var subRegion = new UIBox2(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                    var maxDim = iconSize * 0.78f;
                    var zoom = MathF.Min(maxDim / MathF.Max(bounds.Width, bounds.Height), MaxUpscale * scale);
                    var drawSize = new Vector2(bounds.Width * zoom, bounds.Height * zoom);
                    var rect = new UIBox2(center - drawSize * 0.5f, center + drawSize * 0.5f);

                    handle.DrawTextureRectRegion(
                        limbTex,
                        rect,
                        subRegion,
                        isHovered || isCommitted ? Color.White : LimbTintIdle);
                }
            }
        }
    }
}
