using System;
using System.Numerics;
using System.Reflection;
using Content.Client.UserInterface.Controls;
using Content.Client.Viewport;
using Content.Shared._Oxyd.ZLevels.Stairs;
using NUnit.Framework;
using Robust.Client.UserInterface;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.UnitTesting;

namespace Content.Tests.Client.Viewport;

[TestFixture]
[TestOf(typeof(MainViewport))]
[TestOf(typeof(ScalingViewport))]
public sealed class ViewportScalingTest : RobustUnitTest
{
    public override UnitTestProject Project => UnitTestProject.Client;

    protected override void OverrideIoC()
    {
        base.OverrideIoC();
        IoCManager.Register<ViewportManager, ViewportManager>();
    }

    protected override Assembly[] GetContentAssemblies()
    {
        return
        [
            typeof(Content.Shared.Entry.EntryPoint).Assembly,
            typeof(Content.Client.Entry.EntryPoint).Assembly,
            typeof(ViewportScalingTest).Assembly,
        ];
    }

    [OneTimeSetUp]
    public void Setup()
    {
        IoCManager.Resolve<IUserInterfaceManager>().InitializeTesting();
    }

    [Test]
    public void MainViewport_DefaultUsesBilinearCeilIntWithoutNearestFlicker()
    {
        var mainViewport = new MainViewport();
        mainViewport.Viewport.ViewportSize = new Vector2i(544, 544);

        foreach (var size in new[] { 1016, 1070, 1376, 656 })
        {
            mainViewport.Arrange(new UIBox2(0, 0, size, size));
            mainViewport.UpdateCfg();

            Assert.Multiple(() =>
            {
                Assert.That(mainViewport.ViewportScalingFilterMode, Is.EqualTo("bilinear"));
                Assert.That(mainViewport.Viewport.StretchMode, Is.EqualTo(ScalingViewportStretchMode.Bilinear));
                Assert.That(mainViewport.Viewport.FixedStretchSize, Is.Null);
                Assert.That(mainViewport.Viewport.StretchToFill, Is.False);
                Assert.That(mainViewport.Viewport.RenderScaleMode, Is.EqualTo(ScalingViewportRenderScaleMode.CeilInt));
            });
        }

        mainViewport.MatchPixelSize = true;
        Assert.Multiple(() =>
        {
            Assert.That(mainViewport.Viewport.StretchMode, Is.EqualTo(ScalingViewportStretchMode.Nearest));
            Assert.That(mainViewport.Viewport.StretchToFill, Is.True);
            Assert.That(mainViewport.Viewport.RenderScaleMode, Is.EqualTo(ScalingViewportRenderScaleMode.Fixed));
            Assert.That(mainViewport.Viewport.FixedRenderScale, Is.EqualTo(1));
        });

        mainViewport.MatchPixelSize = false;
        Assert.Multiple(() =>
        {
            Assert.That(mainViewport.Viewport.StretchMode, Is.EqualTo(ScalingViewportStretchMode.Bilinear));
            Assert.That(mainViewport.Viewport.StretchToFill, Is.False);
            Assert.That(mainViewport.Viewport.RenderScaleMode, Is.EqualTo(ScalingViewportRenderScaleMode.CeilInt));
        });
    }

    [Test]
    public void ZCropAlignment_PreservesGridSnapPhaseAndFullCoverage()
    {
        const int bucketPx = 64;
        var vpExtents = new[] { 544, 1088, 1089, 1632, 1634 };
        var spans = new (float Min, float Max)[]
        {
            (0f, 100f),
            (10.2f, 50.8f),
            (400.3f, 610.7f),
            (950.1f, 1088f),
            (0f, 1634f),
        };

        foreach (var d in new[] { 1, 2, 3, 4 })
        {
            foreach (var vpW in vpExtents)
            {
                var maxAuxW = Math.Max(1, (vpW + d - 1) / d + (d > 1 ? 1 : 0));

                for (var phase = 0; phase < d; phase++)
                {
                    foreach (var (rawMin, rawMax) in spans)
                    {
                        var clampedMin = MathF.Max(0f, MathF.Min(rawMin, vpW - 1));
                        var clampedMax = MathF.Min(vpW, MathF.Max(rawMax, clampedMin + 1f));

                        var minLeftForSpan = ScalingViewport.AlignDownToPhase((int) MathF.Floor(clampedMin), d, phase);
                        var maxRightPx = (int) MathF.Ceiling(clampedMax);
                        var reqAuxW = Math.Clamp((maxRightPx - minLeftForSpan + d - 1) / d, 1, maxAuxW);
                        var bucketW = Math.Min(maxAuxW, Math.Max(bucketPx, ((reqAuxW + bucketPx - 1) / bucketPx) * bucketPx));
                        var coverW = bucketW * d;
                        var center = (clampedMin + clampedMax) * 0.5f;

                        var leftPx = ScalingViewport.ComputeAlignedCropOrigin(
                            center,
                            coverW,
                            vpW,
                            minLeftForSpan,
                            maxRightPx,
                            d,
                            phase);

                        Assert.Multiple(() =>
                        {
                            Assert.That(ScalingViewport.PositiveMod(leftPx, d), Is.EqualTo(phase),
                                $"d={d} vpW={vpW} phase={phase} span=[{clampedMin},{clampedMax}] leftPx={leftPx}");
                            Assert.That(leftPx, Is.LessThanOrEqualTo(clampedMin));
                            Assert.That(leftPx + coverW, Is.GreaterThanOrEqualTo(clampedMax));

                            var copyLeft = Math.Max(0, leftPx);
                            var copyRight = Math.Min(vpW, leftPx + coverW);
                            Assert.That(copyLeft, Is.GreaterThanOrEqualTo(0));
                            Assert.That(copyRight, Is.LessThanOrEqualTo(vpW));
                            Assert.That(copyRight - copyLeft, Is.GreaterThan(0));
                        });
                    }
                }
            }
        }
    }

    [Test]
    public void ZDarkenLinearScale_MatchesPerceptualSrgbDarkeningAcrossDepths()
    {
        Assert.That(ScalingViewport.ComputeLinearDarkenScale(0.38f, 0), Is.EqualTo(1f));
        Assert.That(ScalingViewport.ComputeLinearDarkenScale(0.38f, -1), Is.EqualTo(1f));

        foreach (var alpha in new[] { 0.26f, 0.38f, 0.50f })
        {
            var prevLinear = 1f;
            for (var depth = 1; depth <= 5; depth++)
            {
                var linear = ScalingViewport.ComputeLinearDarkenScale(alpha, depth);
                var expectedSrgb = MathF.Pow(1f - alpha, depth);
                var actualSrgb = Color.ToSrgb(new Color(linear, linear, linear, 1f)).R;

                Assert.Multiple(() =>
                {
                    Assert.That(linear, Is.LessThan(prevLinear),
                        $"Linear darken scale must decrease strictly with depth (alpha={alpha}, depth={depth}).");
                    Assert.That(linear, Is.LessThan(expectedSrgb),
                        $"Linear scale for sRGB targets must be strictly stronger than raw (1-alpha)^n (alpha={alpha}, depth={depth}).");
                    Assert.That(actualSrgb, Is.EqualTo(expectedSrgb).Within(0.001f),
                        $"Displayed sRGB brightness must match perceptual (1-alpha)^n (alpha={alpha}, depth={depth}).");
                });

                prevLinear = linear;
            }
        }
    }

    [Test]
    public void ZStairPortalAngles_WideStraightOn_NarrowsAndSkewsOppositeOnSide_ClosesBehind()
    {
        var origin = new Vector2(10.5f, 10.5f);
        var forward = Vector2.UnitY;
        var right = Vector2.UnitX;
        const float maxDepth = 7.0f;

        // 1) Straight in front: wide symmetric cone with full reach
        Assert.That(SharedZStairSystem.TryComputeViewerPortalAngles(
            origin + new Vector2(0f, -1.5f),
            origin,
            forward,
            right,
            maxDepth,
            out var straightLeft,
            out var straightRight,
            out var straightReach,
            out var straightAlpha), Is.True);

        var straightSpan = straightRight - straightLeft;
        Assert.Multiple(() =>
        {
            Assert.That(straightLeft, Is.EqualTo(-straightRight).Within(0.01f), "Straight-on view must be symmetric.");
            Assert.That(straightSpan, Is.GreaterThan(1.3f), "Straight-on view should open a wide cone (>74 deg).");
            Assert.That(straightReach, Is.EqualTo(maxDepth).Within(0.01f));
            Assert.That(straightAlpha, Is.EqualTo(1f).Within(0.001f));
        });

        // 2) Moving to the right (+X): narrows cone & shifts toward the opposite (-X / left) side
        Assert.That(SharedZStairSystem.TryComputeViewerPortalAngles(
            origin + new Vector2(2.0f, -1.5f),
            origin,
            forward,
            right,
            maxDepth,
            out var rightEyeLeft,
            out var rightEyeRight,
            out var rightEyeReach,
            out _), Is.True);

        var rightEyeSpan = rightEyeRight - rightEyeLeft;
        var rightEyeCenter = (rightEyeLeft + rightEyeRight) * 0.5f;
        Assert.Multiple(() =>
        {
            Assert.That(rightEyeSpan, Is.LessThan(straightSpan), "Moving to the side must narrow total cone FOV.");
            Assert.That(rightEyeReach, Is.LessThan(straightReach), "Moving to the side must shorten peek reach.");
            Assert.That(rightEyeCenter, Is.LessThan(-0.5f), "Moving right must skew view toward the opposite (left) side.");
            Assert.That(rightEyeLeft, Is.LessThan(straightLeft), "Moving right must reveal more of the opposite (left) side.");
        });

        // 3) Moving to the left (-X): narrows cone & shifts toward the opposite (+X / right) side
        Assert.That(SharedZStairSystem.TryComputeViewerPortalAngles(
            origin + new Vector2(-2.0f, -1.5f),
            origin,
            forward,
            right,
            maxDepth,
            out var leftEyeLeft,
            out var leftEyeRight,
            out _,
            out _), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(leftEyeRight - leftEyeLeft, Is.EqualTo(rightEyeSpan).Within(0.01f));
            Assert.That((leftEyeLeft + leftEyeRight) * 0.5f, Is.GreaterThan(0.5f), "Moving left must skew view toward the opposite (right) side.");
            Assert.That(leftEyeRight, Is.GreaterThan(straightRight), "Moving left must reveal more of the opposite (right) side.");
        });

        // 4) Standing on the stairs (climbing through origin up toward the top step): stays wide and continuous
        Assert.That(SharedZStairSystem.TryComputeViewerPortalAngles(
            origin + new Vector2(0f, 0.35f),
            origin,
            forward,
            right,
            maxDepth,
            out var onStairLeft,
            out var onStairRight,
            out var onStairReach,
            out var onStairAlpha), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(onStairRight - onStairLeft, Is.GreaterThan(1.3f));
            Assert.That(onStairReach, Is.EqualTo(maxDepth).Within(0.01f));
            Assert.That(onStairAlpha, Is.EqualTo(1f).Within(0.001f));
        });

        // 5) Standing behind the stairs' back wall: portal closes completely
        Assert.That(SharedZStairSystem.TryComputeViewerPortalAngles(
            origin + new Vector2(0f, 1.0f),
            origin,
            forward,
            right,
            maxDepth,
            out _,
            out _,
            out _,
            out _), Is.False, "Standing behind stairs must close the portal.");
    }
}
