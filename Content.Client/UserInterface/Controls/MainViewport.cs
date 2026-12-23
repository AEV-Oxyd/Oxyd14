using System.Numerics;
using Content.Client.Viewport;
using Content.Shared.CCVar;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;

namespace Content.Client.UserInterface.Controls
{
    /// <summary>
    ///     Wrapper for <see cref="ScalingViewport"/> that listens to configuration variables.
    ///     Also does NN-snapping within tolerances.
    /// </summary>
    public sealed partial class MainViewport : UIWidget
    {
        [Dependency] private ViewportManager _vpManager = default!;

        [ViewVariables(VVAccess.ReadWrite)] bool ViewportControlSize
        {
            get;
            set
            {
                field = value;
                UpdateCfg();
            }
        } = true;

        [ViewVariables(VVAccess.ReadWrite)] bool ViewportStretch
        {
            get;
            set
            {
                field = value;
                UpdateCfg();
            }
        } = true;
        [ViewVariables(VVAccess.ReadWrite)] public int ViewPortSnapToleranceMargin { get; set
        {
            field = value;
            UpdateCfg();
        } } = 32;
        [ViewVariables(VVAccess.ReadWrite)] public int ViewportSnapToleranceClip { get; set
        {
            field = value;
            UpdateCfg();
        } } = 16;
        [ViewVariables(VVAccess.ReadWrite)] public int ViewportFixedScaleFactor { get; set
        {
            field = value;
            UpdateCfg();
        } }= 2;
        [ViewVariables(VVAccess.ReadWrite)] public bool ViewportRenderScaleUp { get; set
        {
            field = value;
            UpdateCfg();
        } }= true;
        [ViewVariables(VVAccess.ReadWrite)] public bool ViewportVerticalFit { get; set
        {
            field = value;
            UpdateCfg();
        } }= true;
        [ViewVariables(VVAccess.ReadWrite)] public bool MatchPixelSize { get; set
        {
            field = value;
            UpdateCfg();
        } } = false;
        [ViewVariables(VVAccess.ReadWrite)] public string ViewportScalingFilterMode { get; set
        {
            field = value;
            UpdateCfg();
        } }= "nearest";

        public ScalingViewport Viewport { get; }

        public MainViewport()
        {
            IoCManager.InjectDependencies(this);

            Viewport = new ScalingViewport
            {
                AlwaysRender = true,
                RenderScaleMode = ScalingViewportRenderScaleMode.CeilInt,
                MouseFilter = MouseFilterMode.Stop,
            };

            AddChild(Viewport);
            UpdateCfg();
        }

        protected override void EnteredTree()
        {
            base.EnteredTree();

            _vpManager.AddViewport(this);
        }

        protected override void ExitedTree()
        {
            base.ExitedTree();

            _vpManager.RemoveViewport(this);
        }

        public void UpdateCfg()
        {
            if (MatchPixelSize)
            {
                if (PixelSize.X > 1 && PixelSize.Y > 1)
                    Viewport.ViewportSize = PixelSize;

                Viewport.FixedStretchSize = null;
                Viewport.StretchToFill = true;
                Viewport.StretchMode = ScalingViewportStretchMode.Nearest;
                Viewport.IgnoreDimension = ScalingViewportIgnoreDimension.None;
                Viewport.RenderScaleMode = ScalingViewportRenderScaleMode.Fixed;
                Viewport.FixedRenderScale = 1;
                return;
            }

            var stretch = ViewportStretch;
            var renderScaleUp = ViewportRenderScaleUp;
            var fixedFactor = ViewportFixedScaleFactor;
            var verticalFit = ViewportVerticalFit;
            var filterMode = ViewportScalingFilterMode;
            
            if (ViewportControlSize)
                Viewport.FixedStretchSize = (Vector2i)Size;

            if (stretch)
            {
                var snapFactor = CalcSnappingFactor();
                if (snapFactor == null)
                {
                    // Did not find a snap, enable stretching.
                    Viewport.FixedStretchSize = null;
                    Viewport.StretchMode = filterMode switch
                    {
                        "nearest" => ScalingViewportStretchMode.Nearest,
                        "bilinear" => ScalingViewportStretchMode.Bilinear,
                        _ => ScalingViewportStretchMode.Nearest
                    };
                    Viewport.IgnoreDimension = verticalFit ? ScalingViewportIgnoreDimension.Horizontal : ScalingViewportIgnoreDimension.None;

                    if (renderScaleUp)
                    {
                        Viewport.RenderScaleMode = ScalingViewportRenderScaleMode.CeilInt;
                    }
                    else
                    {
                        Viewport.RenderScaleMode = ScalingViewportRenderScaleMode.Fixed;
                        Viewport.FixedRenderScale = 1;
                    }

                    return;
                }

                // Found snap, set fixed factor and run non-stretching code.
                fixedFactor = snapFactor.Value;
            }

            if (!ViewportControlSize)
            {
                Viewport.FixedStretchSize = Viewport.ViewportSize * fixedFactor;
                Viewport.StretchMode = ScalingViewportStretchMode.Nearest;
            }

            if (renderScaleUp)
            {
                Viewport.RenderScaleMode = ScalingViewportRenderScaleMode.Fixed;
                Viewport.FixedRenderScale = fixedFactor;
            }
            else
            {
                // Snapping but forced to render scale at scale 1 so...
                // At least we can NN.
                Viewport.RenderScaleMode = ScalingViewportRenderScaleMode.Fixed;
                Viewport.FixedRenderScale = 1;
            }
        }

        private int? CalcSnappingFactor()
        {
            // Margin tolerance is tolerance of "the window is too big"
            // where we add a margin to the viewport to make it fit.
            var cfgToleranceMargin = ViewPortSnapToleranceMargin;
            // Clip tolerance is tolerance of "the window is too small"
            // where we are clipping the viewport to make it fit.
            var cfgToleranceClip = ViewportSnapToleranceClip;

            var cfgVerticalFit = ViewportVerticalFit;

            // Calculate if the viewport, when rendered at an integer scale,
            // is close enough to the control size to enable "snapping" to NN,
            // potentially cutting a tiny bit off/leaving a margin.
            //
            // Idea here is that if you maximize the window at 1080p or 1440p
            // we are close enough to an integer scale (2x and 3x resp) that we should "snap" to it.

            // Just do it iteratively.
            // I'm sure there's a smarter approach that needs one try with math but I'm dumb.
            for (var i = 1; i <= 10; i++)
            {
                var toleranceMargin = i * cfgToleranceMargin;
                var toleranceClip = i * cfgToleranceClip;
                var scaled = (Vector2) Viewport.ViewportSize * i;
                var (dx, dy) = PixelSize - scaled;

                // The rule for which snap fits is that at LEAST one axis needs to be in the tolerance size wise.
                // One axis MAY be larger but not smaller than tolerance.
                // Obviously if it's too small it's bad, and if it's too big on both axis we should stretch up.
                // Additionally, if the viewport's supposed  to be vertically fit, then the horizontal scale should just be ignored where appropriate.
                if ((Fits(dx) || cfgVerticalFit) && Fits(dy) || !cfgVerticalFit && Fits(dx) && Larger(dy) || Larger(dx) && Fits(dy))
                {
                    // Found snap that fits.
                    return i;
                }

                bool Larger(float a)
                {
                    return a > toleranceMargin;
                }

                bool Fits(float a)
                {
                    return a <= toleranceMargin && a >= -toleranceClip;
                }
            }

            return null;
        }

        protected override void Resized()
        {
            base.Resized();

            UpdateCfg();
        }
    }
}
