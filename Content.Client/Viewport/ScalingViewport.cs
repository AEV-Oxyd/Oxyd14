using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared.CCVar;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Configuration;
using Robust.Shared.Graphics;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Robust.Shared.ViewVariables;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.Client.Viewport
{
    /// <summary>
    ///     Viewport control that has a fixed viewport size and scales it appropriately.
    /// </summary>
    public sealed partial class ScalingViewport : Control, IViewportControl, IInputRelayTarget
    {
        [Dependency] private IClyde _clyde = default!;
        [Dependency] private IEntityManager _entityManager = default!;
        [Dependency] private IInputManager _inputManager = default!;
        [Dependency] private IPrototypeManager _prototypeManager = default!;
        [Dependency] private IConfigurationManager _cfg = default!;
        [Dependency] private ILightManager _lightManager = default!;
        [Dependency] private IOverlayManager _overlayManager = default!;
        [Dependency] private IPlayerManager _playerManager = default!;

        // Internal viewport creation is deferred.
        private IClydeViewport? _viewport;
        private IEye? _eye;
        private Vector2i _viewportSize;
        private int _curRenderScale;
        private ScalingViewportStretchMode _stretchMode = ScalingViewportStretchMode.Bilinear;
        private ScalingViewportRenderScaleMode _renderScaleMode = ScalingViewportRenderScaleMode.Fixed;
        private ScalingViewportIgnoreDimension _ignoreDimension = ScalingViewportIgnoreDimension.None;
        private int _fixedRenderScale = 1;
        private bool _renderRequested = true;
        private bool _hasRenderedOnce;

        private readonly List<CopyPixelsDelegate<Rgba32>> _queuedScreenshots = new();

        private float _sharpnessStrength;
        private ShaderInstance? _sharpnessShader;
        private const string SharpnessShader = "Sharpness";

        public int CurrentRenderScale => _curRenderScale;

        /// <summary>
        ///     When true, skips world rendering and screen overlays while keeping GPU render targets allocated
        ///     so resuming rendering is instantaneous.
        /// </summary>
        [ViewVariables(VVAccess.ReadWrite)]
        public bool RenderPaused { get; set; }

        /// <summary>
        ///     When true, <see cref="IClydeViewport.Render"/> only runs when <see cref="RequestRender"/> has
        ///     been called (or once after creation/eye change); other frames simply blit the cached render target.
        /// </summary>
        [ViewVariables(VVAccess.ReadWrite)]
        public bool DeferRender { get; set; }

        /// <summary>
        ///     When true, bypasses the post-process sharpness shader when drawing this viewport.
        /// </summary>
        [ViewVariables(VVAccess.ReadWrite)]
        public bool SkipSharpness { get; set; } = true;

        /// <summary>
        ///     When true, stretches the rendered viewport texture to fill the control's full pixel bounds.
        ///     Used by aspect-matched camera tiles to eliminate 1-2px quantization borders while keeping
        ///     mouse-to-world coordinate transforms exact.
        /// </summary>
        [ViewVariables(VVAccess.ReadWrite)]
        public bool StretchToFill { get; set; }

        /// <summary>
        ///     Requests a fresh <see cref="IClydeViewport.Render"/> pass on the next draw when
        ///     <see cref="DeferRender"/> is enabled.
        /// </summary>
        public void RequestRender()
        {
            _renderRequested = true;
        }

        /// <summary>
        ///     The eye to render.
        /// </summary>
        public IEye? Eye
        {
            get => _eye;
            set
            {
                if (_eye == value)
                    return;

                _eye = value;
                _hasRenderedOnce = false;
                _renderRequested = true;

                if (_viewport != null)
                    _viewport.Eye = value;
            }
        }

        /// <summary>
        ///     The size, in unscaled pixels, of the internal viewport.
        /// </summary>
        /// <remarks>
        ///     The actual viewport may have render scaling applied based on parameters.
        /// </remarks>
        public Vector2i ViewportSize
        {
            get => _viewportSize;
            set
            {
                if (_viewportSize == value)
                    return;

                _viewportSize = value;
                InvalidateViewport();
            }
        }

        // Do not need to InvalidateViewport() since it doesn't affect viewport creation.

        [ViewVariables(VVAccess.ReadWrite)] public Vector2i? FixedStretchSize { get; set; }

        [ViewVariables(VVAccess.ReadWrite)]
        public ScalingViewportStretchMode StretchMode
        {
            get => _stretchMode;
            set
            {
                if (_stretchMode == value)
                    return;

                _stretchMode = value;
                InvalidateViewport();
            }
        }

        [ViewVariables(VVAccess.ReadWrite)]
        public ScalingViewportRenderScaleMode RenderScaleMode
        {
            get => _renderScaleMode;
            set
            {
                if (_renderScaleMode == value)
                    return;

                _renderScaleMode = value;
                InvalidateViewport();
            }
        }

        [ViewVariables(VVAccess.ReadWrite)]
        public int FixedRenderScale
        {
            get => _fixedRenderScale;
            set
            {
                if (_fixedRenderScale == value)
                    return;

                _fixedRenderScale = value;
                InvalidateViewport();
            }
        }

        [ViewVariables(VVAccess.ReadWrite)]
        public ScalingViewportIgnoreDimension IgnoreDimension
        {
            get => _ignoreDimension;
            set
            {
                if (_ignoreDimension == value)
                    return;

                _ignoreDimension = value;
                InvalidateViewport();
            }
        }

        public ScalingViewport()
        {
            IoCManager.InjectDependencies(this);
            RectClipContent = true;

            _cfg.OnValueChanged(CCVars.ViewportSharpnessStrength, OnSharpnessStrengthChanged, true);
            InitializeZLevels();
        }

        private void OnSharpnessStrengthChanged(int value)
        {
            _sharpnessStrength = value / 10f;
        }

        protected override void KeyBindDown(GUIBoundKeyEventArgs args)
        {
            base.KeyBindDown(args);

            if (args.Handled)
                return;

            _inputManager.ViewportKeyEvent(this, args);
        }

        protected override void KeyBindUp(GUIBoundKeyEventArgs args)
        {
            base.KeyBindUp(args);

            if (args.Handled)
                return;

            _inputManager.ViewportKeyEvent(this, args);
        }

        public void RelayKeyBindDown(GUIBoundKeyEventArgs args) => KeyBindDown(args);
        public void RelayKeyBindUp(GUIBoundKeyEventArgs args) => KeyBindUp(args);
        public void RelayMouseMove(GUIMouseMoveEventArgs args) => MouseMove(args);
        public void RelayMouseWheel(GUIMouseWheelEventArgs args) => MouseWheel(args);
        public void RelayMouseEntered() => MouseEntered();
        public void RelayMouseExited() => MouseExited();
        public void RelayKeyHeld(GUIKeyEventArgs args) => KeyHeld(args);
        public void RelayTextEntered(GUITextEnteredEventArgs args) => TextEntered(args);
        public void RelayTextEditing(GUITextEditingEventArgs args) => TextEditing(args);
        public void RelayKeyboardFocusEntered() => KeyboardFocusEntered();
        public void RelayKeyboardFocusExited() => KeyboardFocusExited();
        public void RelayControlFocusExited() => ControlFocusExited();

        protected override void Draw(IRenderHandle handle)
        {
            if (RenderPaused && _queuedScreenshots.Count == 0)
            {
                handle.DrawingHandleScreen.DrawRect(
                    UIBox2i.FromDimensions(Vector2i.Zero, PixelSize),
                    Color.FromHex("#060A0F"));
                return;
            }

            EnsureViewportCreated();

            DebugTools.AssertNotNull(_viewport);

            var shouldRender = !DeferRender || _renderRequested || !_hasRenderedOnce || _queuedScreenshots.Count != 0;
            if (shouldRender)
            {
                RenderViewportWithZLevels(handle);
                _renderRequested = false;
                _hasRenderedOnce = true;
            }

            if (_queuedScreenshots.Count != 0)
            {
                var callbacks = _queuedScreenshots.ToArray();

                _viewport.RenderTarget.CopyPixelsToMemory<Rgba32>(image =>
                {
                    foreach (var callback in callbacks)
                    {
                        callback(image);
                    }
                });

                _queuedScreenshots.Clear();
            }

            var drawBox = GetDrawBox();
            var drawBoxGlobal = drawBox.Translated(GlobalPixelPosition);
            _viewport.RenderScreenOverlaysBelow(handle, this, drawBoxGlobal);

            var useSharpness = !SkipSharpness && _sharpnessStrength > 0;
            if (useSharpness)
                ApplySharpnessShader(handle);

            handle.DrawingHandleScreen.DrawTextureRect(_viewport.RenderTarget.Texture, drawBox);

            if (useSharpness)
                handle.DrawingHandleScreen.UseShader(null);

            _viewport.RenderScreenOverlaysAbove(handle, this, drawBoxGlobal);
        }

        private void ApplySharpnessShader(IRenderHandle handle)
        {
            if (_sharpnessStrength <= 0)
                return;

            _sharpnessShader ??= _prototypeManager.Index<ShaderPrototype>(SharpnessShader).InstanceUnique();

            var texture = _viewport!.RenderTarget.Texture;
            var size = texture.Size;
            _sharpnessShader.SetParameter("PixelSize", new Vector2(1f / size.X, 1f / size.Y));
            _sharpnessShader.SetParameter("Strength", _sharpnessStrength);

            handle.DrawingHandleScreen.UseShader(_sharpnessShader);
        }

        public void Screenshot(CopyPixelsDelegate<Rgba32> callback)
        {
            _queuedScreenshots.Add(callback);
        }

        // Draw box in pixel coords to draw the viewport at.
        private UIBox2i GetDrawBox()
        {
            DebugTools.AssertNotNull(_viewport);

            if (StretchToFill)
                return UIBox2i.FromDimensions(Vector2i.Zero, PixelSize);

            var vpSize = _viewport!.Size;
            var ourSize = (Vector2) PixelSize;

            if (FixedStretchSize == null)
            {
                var (ratioX, ratioY) = ourSize / vpSize;
                var ratio = 1f;
                switch (_ignoreDimension)
                {
                    case ScalingViewportIgnoreDimension.None:
                        ratio = Math.Min(ratioX, ratioY);
                        break;
                    case ScalingViewportIgnoreDimension.Vertical:
                        ratio = ratioX;
                        break;
                    case ScalingViewportIgnoreDimension.Horizontal:
                        ratio = ratioY;
                        break;
                }

                var size = vpSize * ratio;
                // Size
                var pos = (ourSize - size) / 2;

                return (UIBox2i) UIBox2.FromDimensions(pos, size);
            }
            else
            {
                // Center only, no scaling.
                var pos = (ourSize - FixedStretchSize.Value) / 2;
                return (UIBox2i) UIBox2.FromDimensions(pos, FixedStretchSize.Value);
            }
        }

        private void RegenerateViewport()
        {
            DebugTools.AssertNull(_viewport);

            var vpSizeBase = ViewportSize;
            var ourSize = PixelSize;
            var (ratioX, ratioY) = ourSize / (Vector2) vpSizeBase;
            var ratio = _ignoreDimension switch
            {
                ScalingViewportIgnoreDimension.Vertical => ratioX,
                ScalingViewportIgnoreDimension.Horizontal => ratioY,
                _ => Math.Min(ratioX, ratioY),
            };
            var renderScale = 1;
            switch (_renderScaleMode)
            {
                case ScalingViewportRenderScaleMode.CeilInt:
                    renderScale = (int) Math.Ceiling(ratio);
                    break;
                case ScalingViewportRenderScaleMode.FloorInt:
                    renderScale = (int) Math.Floor(ratio);
                    break;
                case ScalingViewportRenderScaleMode.Fixed:
                    renderScale = _fixedRenderScale;
                    break;
            }

            // Always has to be at least one to avoid passing 0,0 to the viewport constructor
            renderScale = Math.Max(1, renderScale);

            _curRenderScale = renderScale;

            _viewport = _clyde.CreateViewport(
                ViewportSize * renderScale,
                new TextureSampleParameters
                {
                    Filter = StretchMode == ScalingViewportStretchMode.Bilinear,
                });

            _viewport.RenderScale = new Vector2(renderScale, renderScale);

            _viewport.Eye = _eye;
        }

        protected override void Resized()
        {
            base.Resized();

            // Fixed-scale viewports do not depend on control PixelSize; avoid tearing down and
            // reallocating all GPU render targets on every resize frame.
            if (_renderScaleMode != ScalingViewportRenderScaleMode.Fixed || _viewport == null)
                InvalidateViewport();
        }

        protected override void ExitedTree()
        {
            InvalidateViewport();
            base.ExitedTree();
        }

        private void InvalidateViewport()
        {
            DisposeZLevelViewports();
            _viewport?.Dispose();
            _viewport = null;
            _hasRenderedOnce = false;
            _renderRequested = true;
        }

        public MapCoordinates ScreenToMap(Vector2 coords)
        {
            if (_eye == null)
                return default;

            EnsureViewportCreated();

            Matrix3x2.Invert(GetLocalToScreenMatrix(), out var matrix);
            coords = Vector2.Transform(coords, matrix);

            return _viewport!.LocalToWorld(coords);
        }

        /// <inheritdoc/>
        public MapCoordinates PixelToMap(Vector2 coords)
        {
            if (_eye == null)
                return default;

            EnsureViewportCreated();

            Matrix3x2.Invert(GetLocalToScreenMatrix(), out var matrix);
            coords = Vector2.Transform(coords, matrix);

            var ev = new PixelToMapEvent(coords, this, _viewport!);
            _entityManager.EventBus.RaiseEvent(EventSource.Local, ref ev);

            var mapCoords = _viewport!.LocalToWorld(ev.VisiblePosition);

            var localPlayer = _playerManager.LocalEntity;
            var isInCombatMode = localPlayer is { Valid: true } combatEnt &&
                                 _entityManager.TryGetComponent<Content.Shared.CombatMode.CombatModeComponent>(combatEnt, out var combatComp) &&
                                 combatComp.IsInCombatMode;

            // 0) Standing on/at a linked ladder outside combat mode: clicking anywhere on the ladder's own tile
            // must stay on the current deck (even through the ladder see-through preview or Look-Up Overlay)
            // so left-click, Alt-click, E, and context menus reliably climb up/down.
            if (!isInCombatMode &&
                localPlayer is { Valid: true } ladderPlayer &&
                _entityManager.EntitySysManager.TryGetEntitySystem<Content.Shared._Oxyd.ZLevels.Ladders.SharedZLadderSystem>(out var ladderSysDirect) &&
                ladderSysDirect.TryGetActiveLadderPreview(ladderPlayer, out var activeLadder) &&
                ladderSysDirect.IsPointOnLadderTile(activeLadder, mapCoords.Position))
            {
                return mapCoords;
            }

            // 1) Look-Up Overlay mode: clicks target Deck +1 cleanly (matching Eye-Above mode for climbing/examining/building).
            if (_entityManager.EntitySysManager.TryGetEntitySystem<Content.Client._Oxyd.ZLevels.LookUp.ClientZLookUpSystem>(out var lookUpSys) &&
                lookUpSys.TryGetLocalLookUpOverlay(out _, out var upperLookUpMapId, out _))
            {
                return new MapCoordinates(mapCoords.Position, upperLookUpMapId);
            }

            // 2) Ladder 3-tile preview: clicking within the visible preview ring targets Deck ±1 for shooting/throwing.
            if (localPlayer is { Valid: true } previewPlayer &&
                _entityManager.EntitySysManager.TryGetEntitySystem<Content.Shared._Oxyd.ZLevels.Ladders.SharedZLadderSystem>(out var ladderSys) &&
                ladderSys.TryResolveCursorThroughLadderPreview(previewPlayer, mapCoords, out var ladderTargetCoords, allowLadderTileTarget: isInCombatMode))
            {
                return ladderTargetCoords;
            }

            // 3) Upward stair portal cone: clicking inside the stair portal resolves onto Deck +1.
            if (_entityManager.EntitySysManager.TryGetEntitySystem<Content.Shared._Oxyd.ZLevels.Stairs.SharedZStairSystem>(out var stairSys) &&
                stairSys.TryResolveCursorThroughUpwardStairPortal(mapCoords, _eye.Position.Position, out var upperCoords))
            {
                return upperCoords;
            }

            return mapCoords;
        }

        public Vector2 WorldToScreen(Vector2 map)
        {
            if (_eye == null)
                return default;

            EnsureViewportCreated();

            var vpLocal = _viewport!.WorldToLocal(map);

            var matrix = GetLocalToScreenMatrix();

            return Vector2.Transform(vpLocal, matrix);
        }

        public Matrix3x2 GetWorldToScreenMatrix()
        {
            EnsureViewportCreated();
            return _viewport!.GetWorldToLocalMatrix() * GetLocalToScreenMatrix();
        }

        public Matrix3x2 GetLocalToScreenMatrix()
        {
            EnsureViewportCreated();

            var drawBox = GetDrawBox();
            var scaleFactor = drawBox.Size / (Vector2) _viewport!.Size;

            if (scaleFactor.X == 0 || scaleFactor.Y == 0)
                // Basically a nonsense scenario, at least make sure to return something that can be inverted.
                return Matrix3x2.Identity;

            return Matrix3Helpers.CreateTransform(GlobalPixelPosition + drawBox.TopLeft, 0, scaleFactor);
        }

        private void EnsureViewportCreated()
        {
            if (_viewport == null)
            {
                RegenerateViewport();
            }

            DebugTools.AssertNotNull(_viewport);
        }
    }

    /// <summary>
    ///     Defines how the viewport is stretched if it does not match the size of the control perfectly.
    /// </summary>
    public enum ScalingViewportStretchMode
    {
        /// <summary>
        ///     Bilinear sampling is used.
        /// </summary>
        Bilinear = 0,

        /// <summary>
        ///     Nearest neighbor sampling is used.
        /// </summary>
        Nearest,
    }

    /// <summary>
    ///     Defines how the base render scale of the viewport is selected.
    /// </summary>
    public enum ScalingViewportRenderScaleMode
    {
        /// <summary>
        ///     <see cref="ScalingViewport.FixedRenderScale"/> is used.
        /// </summary>
        Fixed = 0,

        /// <summary>
        ///     Floor to the closest integer scale possible.
        /// </summary>
        FloorInt,

        /// <summary>
        ///     Ceiling to the closest integer scale possible.
        /// </summary>
        CeilInt
    }

    /// <summary>
    ///     If the viewport is allowed to freely scale, this determines which dimensions should be ignored while fitting the viewport
    /// </summary>
    public enum ScalingViewportIgnoreDimension
    {
        /// <summary>
        ///     The viewport won't ignore any dimension.
        /// </summary>
        None = 0,

        /// <summary>
        ///     The viewport will ignore the horizontal dimension, and will exclusively consider the vertical dimension for scaling.
        /// </summary>
        Horizontal,

        /// <summary>
        ///     The viewport will ignore the vertical dimension, and will exclusively consider the horizontal dimension for scaling.
        /// </summary>
        Vertical
    }
}
