using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Content.Client.Light;
using Content.Client.UserInterface.Controls;
using Content.Client.Viewport;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Stairs;
using NUnit.Framework;
using Robust.Client.UserInterface;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Threading;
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
    public void ZCropAlignment_OverscanExtendsPastViewportBordersWithExactPhaseAndMargin()
    {
        const int bucketPx = 64;
        var vpExtents = new[] { 544, 1088, 1632, 1920 };
        var spans = new (float Min, float Max)[]
        {
            (0f, 120f),
            (400.3f, 610.7f),
            (0f, 1920f),
        };

        foreach (var d in new[] { 1, 2, 3, 4 })
        {
            var overscanPx = 48f * d; // 1.5 tiles at 32px/tile
            var maxOverscanAux = (int) MathF.Ceiling(overscanPx / d);

            foreach (var vpW in vpExtents)
            {
                var maxAuxW = Math.Max(1, (vpW + d - 1) / d + 2 * maxOverscanAux + (d > 1 ? 1 : 0));

                for (var phase = 0; phase < d; phase++)
                {
                    foreach (var (rawMin, rawMax) in spans)
                    {
                        var visMin = MathF.Max(0f, MathF.Min(rawMin, vpW - 1));
                        var visMax = MathF.Min(vpW, MathF.Max(rawMax, visMin + 1f));
                        var desiredMin = visMin - overscanPx;
                        var desiredMax = visMax + overscanPx;

                        var minLeftForSpan = ScalingViewport.AlignDownToPhase((int) MathF.Floor(desiredMin), d, phase);
                        var maxRightPx = (int) MathF.Ceiling(desiredMax);
                        var reqAuxW = Math.Clamp((maxRightPx - minLeftForSpan + d - 1) / d, 1, maxAuxW);
                        var bucketW = Math.Min(maxAuxW, Math.Max(bucketPx, ((reqAuxW + bucketPx - 1) / bucketPx) * bucketPx));
                        var coverW = bucketW * d;
                        var center = (visMin + visMax) * 0.5f;

                        var leftPx = ScalingViewport.ComputeAlignedCropOrigin(
                            center,
                            coverW,
                            minLeftForSpan,
                            maxRightPx,
                            d,
                            phase);

                        Assert.Multiple(() =>
                        {
                            Assert.That(ScalingViewport.PositiveMod(leftPx, d), Is.EqualTo(phase),
                                $"d={d} vpW={vpW} phase={phase} overscan leftPx={leftPx}");
                            Assert.That(leftPx, Is.LessThanOrEqualTo(desiredMin),
                                $"Overscan must cover left margin ({desiredMin}) even when touching viewport edge.");
                            Assert.That(leftPx + coverW, Is.GreaterThanOrEqualTo(desiredMax),
                                $"Overscan must cover right margin ({desiredMax}) even when touching viewport edge.");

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

    [Test]
    public void StairPortal_WallRaycastSuppressesSharedOccluderSeamsAndHandlesCorners()
    {
        static ZOpeningCacheComponent MakeCache(params Vector2i[] occludedTiles)
        {
            var cache = new ZOpeningCacheComponent();
            foreach (var tile in occludedTiles)
            {
                var chunkCoord = ZOpeningCacheComponent.TileToChunk(tile);
                var local = ZOpeningCacheComponent.TileToLocal(tile, chunkCoord);
                var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);
                cache.Chunks.TryGetValue(chunkCoord, out var chunk);
                chunk.OccluderMask |= bit;
                cache.Chunks[chunkCoord] = chunk;
            }

            return cache;
        }

        // 1) Continuous horizontal wall row (6..15, 13): sweep 64 angled rays across ALL internal vertical seams.
        //    Every single ray must reach the exact back face y = 14.0 (minus 0.005 epsilon) with ZERO seam spikes!
        var horizCache = MakeCache(
            new Vector2i(6, 13), new Vector2i(7, 13), new Vector2i(8, 13), new Vector2i(9, 13), new Vector2i(10, 13),
            new Vector2i(11, 13), new Vector2i(12, 13), new Vector2i(13, 13), new Vector2i(14, 13), new Vector2i(15, 13));
        var origin = new Vector2(10.5f, 10.5f);
        for (var i = 0; i <= 64; i++)
        {
            var angle = MathHelper.Lerp(-0.72f, 0.72f, i / 64f);
            var dir = new Vector2(MathF.Sin(angle), MathF.Cos(angle));
            var dist = SharedZStairSystem.RayCastTargetDeckWallLocal(horizCache, 1f, origin, dir, 9f, out var hitWall);
            var end = origin + dir * dist;

            Assert.That(hitWall, Is.True, $"Ray {i} (angle={angle:F3}) must hit horizontal wall row.");
            Assert.That(end.Y, Is.InRange(13.98f, 14.00f),
                $"Ray {i} (angle={angle:F3}) collapsed early at y={end.Y:F3} (seam spike between adjacent walls).");
        }

        // 2) Continuous vertical wall column (13, 6..15): sweep angled rays across ALL internal horizontal seams.
        var vertCache = MakeCache(
            new Vector2i(13, 6), new Vector2i(13, 7), new Vector2i(13, 8), new Vector2i(13, 9), new Vector2i(13, 10),
            new Vector2i(13, 11), new Vector2i(13, 12), new Vector2i(13, 13), new Vector2i(13, 14), new Vector2i(13, 15));
        for (var i = 0; i <= 64; i++)
        {
            var angle = MathHelper.Lerp(-0.72f, 0.72f, i / 64f);
            var dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            var dist = SharedZStairSystem.RayCastTargetDeckWallLocal(vertCache, 1f, origin, dir, 9f, out var hitWall);
            var end = origin + dir * dist;

            Assert.That(hitWall, Is.True, $"Ray {i} must hit vertical wall column.");
            Assert.That(end.X, Is.InRange(13.98f, 14.00f),
                $"Ray {i} collapsed early at x={end.X:F3} (seam spike between adjacent vertical walls).");
        }

        // 3) Inside L-corner at (8, 13) with a continuing partition wall (7, 13) into another room behind west wall (8, 12):
        //    Rays sweeping across the corner must reveal corner tile (8, 13) cleanly with NO diagonal notch
        //    and MUST NOT overshoot past x = 8.0 into room-2 partition wall (7, 13).
        var cornerCache = MakeCache(
            new Vector2i(7, 13), new Vector2i(8, 13), new Vector2i(9, 13), new Vector2i(10, 13),
            new Vector2i(8, 12), new Vector2i(8, 11), new Vector2i(8, 10));
        var cornerOrigin = new Vector2(10.5f, 11.5f);
        // Aim squarely through exact inside corner (9.0, 13.0) and neighboring angles on both sides
        var exactCornerDir = Vector2.Normalize(new Vector2(9.0f, 13.0f) - cornerOrigin);
        var exactCornerDist = SharedZStairSystem.RayCastTargetDeckWallLocal(cornerCache, 1f, cornerOrigin, exactCornerDir, 9f, out var exactCornerHit);
        var exactCornerEnd = cornerOrigin + exactCornerDir * exactCornerDist;
        Assert.Multiple(() =>
        {
            Assert.That(exactCornerHit, Is.True);
            Assert.That(exactCornerEnd.X, Is.InRange(7.99f, 8.02f),
                "Exact inside-corner ray must traverse through corner tile (8, 13) to its outer west face x=8.0.");
            Assert.That(exactCornerEnd.Y, Is.InRange(13.95f, 14.00f),
                "Exact inside-corner ray must reach outer boundary of corner tile (8, 13) with no notch.");
        });

        for (var i = 0; i <= 40; i++)
        {
            var targetX = MathHelper.Lerp(8.0f, 10.5f, i / 40f);
            var targetY = targetX < 9.0f ? MathHelper.Lerp(11.5f, 13.0f, (targetX - 8.0f)) : 13.0f;
            var dir = Vector2.Normalize(new Vector2(targetX, targetY) - cornerOrigin);
            var dist = SharedZStairSystem.RayCastTargetDeckWallLocal(cornerCache, 1f, cornerOrigin, dir, 9f, out var hitWall);
            var end = cornerOrigin + dir * dist;

            Assert.That(hitWall, Is.True);
            Assert.That(end.X, Is.GreaterThanOrEqualTo(7.99f),
                $"Ray {i} overshot behind inside L-corner into adjacent room partition wall (x={end.X:F3}).");
            Assert.That(end.Y, Is.LessThanOrEqualTo(14.00f));
        }

        // 4) Exposed corner of horizontal wall (9..11, 13) viewed from a shallow angle:
        //    Ray hitting west face of (9, 13) just above (9, 13) must continue across seam into (10, 13) to y=14.0.
        var exposedCache = MakeCache(new Vector2i(9, 13), new Vector2i(10, 13), new Vector2i(11, 13));
        var exposedOrigin = new Vector2(6.5f, 11.5f);
        var exposedDir = Vector2.Normalize(new Vector2(9.0f, 13.05f) - exposedOrigin);
        var exposedDist = SharedZStairSystem.RayCastTargetDeckWallLocal(exposedCache, 1f, exposedOrigin, exposedDir, 10f, out var exposedHit);
        var exposedEnd = exposedOrigin + exposedDir * exposedDist;
        Assert.Multiple(() =>
        {
            Assert.That(exposedHit, Is.True);
            Assert.That(exposedEnd.Y, Is.InRange(13.98f, 14.00f),
                $"Shallow ray grazing exposed corner must traverse to wall back face y=14.0, got y={exposedEnd.Y:F3}.");
        });

        // 5) Open doorway next to wall: wall (9, 13), open (10, 13), wall (11, 13).
        //    Wall-grazing ray stops at x = 10.0; open doorway ray clears both jambs and passes freely to maxRange.
        var doorwayCache = MakeCache(new Vector2i(8, 13), new Vector2i(9, 13), new Vector2i(11, 13));
        var doorOrigin = new Vector2(9.6f, 11.5f);
        var wallJambDir = Vector2.Normalize(new Vector2(9.85f, 13.0f) - doorOrigin);
        var wallJambDist = SharedZStairSystem.RayCastTargetDeckWallLocal(doorwayCache, 1f, doorOrigin, wallJambDir, 8f, out var wallJambHit);
        var wallJambEnd = doorOrigin + wallJambDir * wallJambDist;

        var openDoorDir = Vector2.Normalize(new Vector2(10.15f, 13.0f) - doorOrigin);
        var openDoorDist = SharedZStairSystem.RayCastTargetDeckWallLocal(doorwayCache, 1f, doorOrigin, openDoorDir, 8f, out var openDoorHit);
        Assert.Multiple(() =>
        {
            Assert.That(wallJambHit, Is.True);
            Assert.That(wallJambEnd.X, Is.LessThanOrEqualTo(10.00f), "Ray entering wall must stop on doorway jamb x=10.0.");
            Assert.That(openDoorHit, Is.False, "Ray through open doorway tile (10, 13) must pass unblocked.");
            Assert.That(openDoorDist, Is.EqualTo(8f).Within(0.01f));
        });

        // 6) Diagonal pinch corner ((8, 12) and (9, 13) occluded, (8, 13) open): must NOT leak through pinch.
        var pinchCache = MakeCache(new Vector2i(8, 12), new Vector2i(9, 13));
        var pinchOrigin = new Vector2(10.0f, 12.0f);
        var pinchDir = Vector2.Normalize(new Vector2(-1f, 1f));
        var pinchDist = SharedZStairSystem.RayCastTargetDeckWallLocal(pinchCache, 1f, pinchOrigin, pinchDir, 8f, out var pinchHit);
        var pinchEnd = pinchOrigin + pinchDir * pinchDist;
        Assert.Multiple(() =>
        {
            Assert.That(pinchHit, Is.True, "Diagonal pinch between two corner-touching walls must block rays.");
            Assert.That(pinchEnd.X, Is.GreaterThanOrEqualTo(8.99f));
            Assert.That(pinchEnd.Y, Is.LessThanOrEqualTo(13.01f));
        });

        // 7) 2-tile-thick solid wall block (rows 13 and 14 both occluded): must stop at back of front layer (y=14.0).
        var thickCache = MakeCache(
            new Vector2i(9, 13), new Vector2i(10, 13), new Vector2i(11, 13),
            new Vector2i(9, 14), new Vector2i(10, 14), new Vector2i(11, 14));
        var thickDir = Vector2.Normalize(new Vector2(0.35f, 1f));
        var thickDist = SharedZStairSystem.RayCastTargetDeckWallLocal(thickCache, 1f, origin, thickDir, 9f, out var thickHit);
        var thickEnd = origin + thickDir * thickDist;
        Assert.Multiple(() =>
        {
            Assert.That(thickHit, Is.True);
            Assert.That(thickEnd.Y, Is.InRange(13.98f, 14.00f),
                $"Ray hitting 2-tile-thick wall must stop at back of front layer y=14.0, got y={thickEnd.Y:F3}.");
        });
    }

    [Test]
    public void MultiZSpaceRoofShading_ShadesExposedNonSpaceTilesAndKeepsSpaceLit()
    {
        const ulong roomFloorMask = 0x00FF_00FF_0000_0000UL;
        const ulong partialRoofAboveMask = 0x000F_000F_0000_0000UL;

        // On a space-starlight map (SpaceLightComponent), ALL non-space floor tiles on every deck
        // must be shaded black even when exposed to space from above (opaqueAboveMask == 0 or partial),
        // while space/lattice bits (outside nonSpaceMask) remain unshaded.
        Assert.Multiple(() =>
        {
            Assert.That(
                RoofOverlay.ComputeMultiZRoofShadedMask(roomFloorMask, opaqueAboveMask: 0UL, isSpaceLightMap: true),
                Is.EqualTo(roomFloorMask),
                "Space-exposed enclosed room floor tiles must be shaded black on space-starlight maps.");
            Assert.That(
                RoofOverlay.ComputeMultiZRoofShadedMask(roomFloorMask, partialRoofAboveMask, isSpaceLightMap: true),
                Is.EqualTo(roomFloorMask),
                "Partially exposed room floor tiles must be fully shaded black on space-starlight maps.");
            Assert.That(
                RoofOverlay.ComputeMultiZRoofShadedMask(nonSpaceMask: 0UL, opaqueAboveMask: ulong.MaxValue, isSpaceLightMap: true),
                Is.EqualTo(0UL),
                "Outer space and lattice tiles must remain unshaded so starlight stays visible outside the station.");

            // On a sunlit planet map (no SpaceLightComponent), only tiles with an opaque floor above are shaded.
            Assert.That(
                RoofOverlay.ComputeMultiZRoofShadedMask(roomFloorMask, opaqueAboveMask: 0UL, isSpaceLightMap: false),
                Is.EqualTo(0UL),
                "Open-sky tiles on a sunlit planet map must remain unshaded to receive sunlight.");
            Assert.That(
                RoofOverlay.ComputeMultiZRoofShadedMask(roomFloorMask, partialRoofAboveMask, isSpaceLightMap: false),
                Is.EqualTo(roomFloorMask & partialRoofAboveMask),
                "Roofed tiles on a sunlit planet map must be shaded only under opaque upper-deck floors.");
        });
    }

    [Test]
    public void BeforeLightTargetOverlay_WorldSkirtingAndAmbientSubUvCoverAuxViewports()
    {
        // Primary 2x viewport (lightScale=0.5 -> 32 px/m in light target): 32px half-skirting == 1.0m
        var primarySkirt = BeforeLightTargetOverlay.ComputeWorldSkirtingHalfMargin(
            new Vector2i(1920, 1080),
            new Vector2i(960, 540),
            new Vector2(2f, 2f),
            Vector2.One,
            skirtingMeters: 2f);

        // Downscaled 1x aux viewport (lightScale=0.5 -> 16 px/m in light target): 32px half-skirting == 2.0m
        var auxSkirt = BeforeLightTargetOverlay.ComputeWorldSkirtingHalfMargin(
            new Vector2i(256, 256),
            new Vector2i(128, 128),
            Vector2.One,
            Vector2.One,
            skirtingMeters: 2f);

        BeforeLightTargetOverlay.ComputeAmbientSubUv(
            new Vector2i(192, 192),
            new Vector2i(128, 128),
            out var uvOffset,
            out var uvScale);

        Assert.Multiple(() =>
        {
            Assert.That(primarySkirt, Is.EqualTo(1.0f).Within(0.001f));
            Assert.That(auxSkirt, Is.EqualTo(2.0f).Within(0.001f),
                "1x aux viewports must enlarge RoofOverlay query bounds to cover the full 2m skirting ring.");
            Assert.That(uvOffset.X, Is.EqualTo(32f / 192f).Within(1e-5f));
            Assert.That(uvOffset.Y, Is.EqualTo(32f / 192f).Within(1e-5f));
            Assert.That(uvScale.X, Is.EqualTo(128f / 192f).Within(1e-5f));
            Assert.That(uvScale.Y, Is.EqualTo(128f / 192f).Within(1e-5f));
        });
    }

    [Test]
    public void StairPortal_ParallelRayMarchJobMatchesSerialAcrossMultiplePortalsAndNegativeChunks()
    {
        static ZOpeningCacheComponent MakeCache(IEnumerable<Vector2i> occludedTiles)
        {
            var cache = new ZOpeningCacheComponent();
            foreach (var tile in occludedTiles)
            {
                var chunkCoord = ZOpeningCacheComponent.TileToChunk(tile);
                var local = ZOpeningCacheComponent.TileToLocal(tile, chunkCoord);
                var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);
                cache.Chunks.TryGetValue(chunkCoord, out var chunk);
                chunk.OccluderMask |= bit;
                cache.Chunks[chunkCoord] = chunk;
            }

            return cache;
        }

        // Deck A spans negative and positive chunk boundaries (-16..15) with walls, corners, and doorways.
        var deckATiles = new List<Vector2i>();
        for (var x = -12; x <= 12; x++)
        {
            if (x == -1 || x == 0 || x == 7)
                continue; // Open doorways straddling chunk seams (-1|0 and 7|8)

            deckATiles.Add(new Vector2i(x, -9));
            deckATiles.Add(new Vector2i(x, 8));
        }

        for (var y = -9; y <= 8; y++)
        {
            if (y == 0)
                continue;

            deckATiles.Add(new Vector2i(-8, y));
            deckATiles.Add(new Vector2i(8, y));
        }

        var deckACache = MakeCache(deckATiles);

        // Deck B has a 2-tile thick wall and diagonal pinch in negative coordinates.
        var deckBTiles = new List<Vector2i>();
        for (var x = -18; x <= -4; x++)
        {
            deckBTiles.Add(new Vector2i(x, -16));
            deckBTiles.Add(new Vector2i(x, -17));
        }

        deckBTiles.Add(new Vector2i(-10, -12));
        deckBTiles.Add(new Vector2i(-9, -11));
        var deckBCache = MakeCache(deckBTiles);

        static ScalingViewport.StairPortalRayJobDesc MakePortal(
            ref int offset,
            int slices,
            Vector2 origin,
            Vector2 forward,
            float halfWidth,
            float leftAngle,
            float rightAngle,
            float maxRange,
            ZOpeningCacheComponent cache,
            Matrix3x2 invMatrix,
            bool isUpward)
        {
            var right = new Vector2(forward.Y, -forward.X);
            var nearLeft = origin - right * halfWidth;
            var nearRight = origin + right * halfWidth;
            var leftDir = forward * MathF.Cos(leftAngle) + right * MathF.Sin(leftAngle);
            var rightDir = forward * MathF.Cos(rightAngle) + right * MathF.Sin(rightAngle);
            var leftNorm = new Vector2(leftDir.Y, -leftDir.X);
            var rightNorm = new Vector2(-rightDir.Y, rightDir.X);
            var sampleCount = slices + 1;

            var desc = new ScalingViewport.StairPortalRayJobDesc(
                offset,
                sampleCount,
                slices,
                1f / slices,
                origin,
                right,
                forward,
                halfWidth,
                leftAngle,
                rightAngle,
                maxRange,
                0.95f,
                nearLeft,
                nearRight,
                leftNorm,
                rightNorm,
                cache,
                invMatrix,
                1f,
                isUpward);

            offset += sampleCount;
            return desc;
        }

        var totalSamples = 0;
        var rotatedInv = Matrix3x2.CreateRotation(0.35f) * Matrix3x2.CreateTranslation(new Vector2(-2.25f, 1.5f));
        var portals = new List<ScalingViewport.StairPortalRayJobDesc>
        {
            MakePortal(ref totalSamples, 128, new Vector2(-0.5f, -3.5f), Vector2.UnitY, 0.495f, -0.72f, 0.72f, 14f, deckACache, Matrix3x2.Identity, true),
            MakePortal(ref totalSamples, 176, new Vector2(2.5f, 2.2f), -Vector2.UnitY, 0.995f, -0.68f, 0.65f, 14f, deckACache, Matrix3x2.Identity, true),
            MakePortal(ref totalSamples, 128, new Vector2(-9.5f, -9.5f), Vector2.Normalize(new Vector2(-0.2f, -1f)), 0.495f, -0.70f, 0.70f, 12f, deckBCache, rotatedInv, false),
            MakePortal(ref totalSamples, 64, new Vector2(0f, 0f), Vector2.UnitX, 0.495f, -0.50f, 0.50f, 8f, null, Matrix3x2.Identity, false),
        };

        var serialSamples = new ScalingViewport.StairPortalRaySample[totalSamples];
        var serialJob = new ScalingViewport.StairPortalRayMarchJob
        {
            Portals = portals,
            PortalCount = portals.Count,
            Samples = serialSamples,
        };
        serialJob.ExecuteRange(0, totalSamples);

        // Execute across multiple worker threads concurrently with overlapping chunk reads and portal boundaries.
        var parallelSamples = new ScalingViewport.StairPortalRaySample[totalSamples];
        var batchSize = ScalingViewport.ComputeStairRayBatchSize(totalSamples, parallelProcessCount: 8);
        var parallelJob = new ScalingViewport.StairPortalRayMarchJob
        {
            BatchSize = batchSize,
            Portals = portals,
            PortalCount = portals.Count,
            Samples = parallelSamples,
        };

        var batchCount = (totalSamples + batchSize - 1) / batchSize;
        Parallel.For(0, batchCount, batchIdx =>
        {
            var start = batchIdx * batchSize;
            var end = Math.Min(start + batchSize, totalSamples);
            parallelJob.ExecuteRange(start, end);
        });

        // Also exercise IParallelManager.ProcessNow end-to-end.
        var managerSamples = new ScalingViewport.StairPortalRaySample[totalSamples];
        var managerJob = new ScalingViewport.StairPortalRayMarchJob
        {
            BatchSize = batchSize,
            Portals = portals,
            PortalCount = portals.Count,
            Samples = managerSamples,
        };
        IoCManager.Resolve<IParallelManager>().ProcessNow(managerJob, totalSamples);

        for (var i = 0; i < totalSamples; i++)
        {
            Assert.That(parallelSamples[i], Is.EqualTo(serialSamples[i]),
                $"Parallel worker sample {i} diverged from serial DDA result.");
            Assert.That(managerSamples[i], Is.EqualTo(serialSamples[i]),
                $"IParallelManager sample {i} diverged from serial DDA result.");
        }

        // Verify reused chunk cache also matches fresh single-ray calls across negative chunk seams.
        var reusedCache = StairOccluderChunkCache.Create();
        for (var i = 0; i <= 64; i++)
        {
            var angle = MathHelper.Lerp(-0.75f, 0.75f, i / 64f);
            var dir = Vector2.Normalize(new Vector2(MathF.Sin(angle), -MathF.Cos(angle)));
            var origin = new Vector2(-0.4f, -2.5f);

            var freshDist = SharedZStairSystem.RayCastTargetDeckWallLocal(deckACache, 1f, origin, dir, 14f, out var freshHit);
            var cachedDist = SharedZStairSystem.RayCastTargetDeckWallLocal(deckACache, 1f, origin, dir, 14f, ref reusedCache, out var cachedHit);

            Assert.That(cachedHit, Is.EqualTo(freshHit), $"Ray {i} hitWall mismatch.");
            Assert.That(cachedDist, Is.EqualTo(freshDist), $"Ray {i} distance mismatch.");
        }
    }

    [Test]
    public void ZLightTransmission_BackgroundSubtractionUsesMaxNotSum()
    {
        const float scale = 0.62f;
        const float maxLum = 1.35f;

        var amb = new Vector3(0.25f, 0.25f, 0.70f);
        var sub = new Vector3(0.30f, 0.10f, 0.20f);
        var local = new Vector3(0.50f, 0.40f, 0.15f);

        // LightRenderTarget holds max(ambient, upward) + localLights after Clyde's additive PointLight pass.
        var combinedWithLocal = Vector3.Max(amb, sub) + local;
        var combinedZeroLocal = Vector3.Max(amb, sub);

        var transmittedWithLocal = ZLightTransmissionOverlay.ComputeTransmittedSourceLight(
            combinedWithLocal,
            sub,
            hasSubtract: true,
            amb,
            hasAmbient: true,
            scale,
            maxLum);

        var transmittedZeroLocal = ZLightTransmissionOverlay.ComputeTransmittedSourceLight(
            combinedZeroLocal,
            sub,
            hasSubtract: true,
            amb,
            hasAmbient: true,
            scale,
            maxLum);

        // Must recover exact local * scale without double-subtracting min(amb, sub), and transmit 0 when local == 0.
        Assert.Multiple(() =>
        {
            Assert.That(transmittedWithLocal.X, Is.EqualTo(local.X * scale).Within(1e-5f));
            Assert.That(transmittedWithLocal.Y, Is.EqualTo(local.Y * scale).Within(1e-5f));
            Assert.That(transmittedWithLocal.Z, Is.EqualTo(local.Z * scale).Within(1e-5f));
            Assert.That(transmittedZeroLocal, Is.EqualTo(Vector3.Zero));

            Assert.That(ZLightTransmissionOverlay.ShouldUseSingleGridFastPath(upperGridCount: 1, intermediatesAlignedSingleGrid: true), Is.True);
            Assert.That(ZLightTransmissionOverlay.ShouldUseSingleGridFastPath(upperGridCount: 2, intermediatesAlignedSingleGrid: true), Is.False,
                "Multiple upper grids intersecting the aperture must use the single full-quad + opaque-mask path instead of additive per-grid open-tile emission.");
            Assert.That(ZLightTransmissionOverlay.ShouldUseSingleGridFastPath(upperGridCount: 0, intermediatesAlignedSingleGrid: true), Is.False);
            Assert.That(ZLightTransmissionOverlay.ShouldUseSingleGridFastPath(upperGridCount: 1, intermediatesAlignedSingleGrid: false), Is.False);
        });
    }

    [Test]
    public void ZLowerDeckStarlightClamp_PreservesTransmittedAndIndoorLightAcrossSpaceCoverageToggle()
    {
        static void AssertVec3Equal(Vector3 actual, Vector3 expected, string message)
        {
            Assert.That(actual.X, Is.EqualTo(expected.X).Within(1e-5f), $"{message} (X)");
            Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(1e-5f), $"{message} (Y)");
            Assert.That(actual.Z, Is.EqualTo(expected.Z).Within(1e-5f), $"{message} (Z)");
        }

        var amb = new Vector3(0.25f, 0.25f, 0.60f);

        // 1) Indoor pixel (ambient == 0): must match combined bit-for-bit so toggling IsSpaceAreaFullyCoveredByDeck never flips brightness.
        var indoorCombined = new Vector3(0.38f, 0.38f, 0.38f);
        var indoorTransmitted = new Vector3(0.40f, 0.40f, 0.40f);
        AssertVec3Equal(
            ZLowerDeckStarlightClampOverlay.ComputeStarlightClampedLight(indoorCombined, Vector3.Zero, indoorTransmitted, hasTransmitted: true),
            indoorCombined,
            "Indoor pixel with ambient=0 must stay untouched even if blur lowers combined slightly below transmitted.");

        // 2) Zero point lights with transmitted > ambient: must NOT double-subtract ambient from transmitted.
        var brightTransmitted = new Vector3(0.40f, 0.40f, 0.80f);
        var combinedNoPoints = Vector3.Max(amb, brightTransmitted);
        AssertVec3Equal(
            ZLowerDeckStarlightClampOverlay.ComputeStarlightClampedLight(combinedNoPoints, amb, brightTransmitted, hasTransmitted: true),
            brightTransmitted,
            "Zero point lights with transmitted > ambient must preserve full transmitted light.");

        // 3) Zero point lights with transmitted < ambient: preserves starlight ambient cleanly.
        var dimTransmitted = new Vector3(0.10f, 0.10f, 0.20f);
        AssertVec3Equal(
            ZLowerDeckStarlightClampOverlay.ComputeStarlightClampedLight(Vector3.Max(amb, dimTransmitted), amb, dimTransmitted, hasTransmitted: true),
            amb,
            "Zero point lights with transmitted < ambient must keep ambient.");

        // 4) Pure point lights (no transmission): replaces ambient + pointLights with max(ambient, pointLights).
        var ptsLow = new Vector3(0.10f, 0.10f, 0.20f);
        var ptsHigh = new Vector3(0.50f, 0.40f, 0.90f);
        AssertVec3Equal(
            ZLowerDeckStarlightClampOverlay.ComputeStarlightClampedLight(amb + ptsLow, amb, Vector3.Zero, hasTransmitted: false),
            amb,
            "Weak point lights over starlight must clamp to starlight.");
        AssertVec3Equal(
            ZLowerDeckStarlightClampOverlay.ComputeStarlightClampedLight(amb + ptsHigh, amb, Vector3.Zero, hasTransmitted: false),
            ptsHigh,
            "Strong point lights over starlight must remove only starlight overlap.");

        // 5) Mixed transmitted + point lights: final must equal max(ambient, transmitted + pointLights).
        var transMid = new Vector3(0.15f, 0.40f, 0.20f);
        var ptsMid = new Vector3(0.30f, 0.20f, 0.10f);
        var combinedMixed = Vector3.Max(amb, transMid) + ptsMid;
        var expectedMixed = Vector3.Max(amb, transMid + ptsMid);
        AssertVec3Equal(
            ZLowerDeckStarlightClampOverlay.ComputeStarlightClampedLight(combinedMixed, amb, transMid, hasTransmitted: true),
            expectedMixed,
            "Mixed transmitted + pointLights must resolve to max(ambient, transmitted + pointLights) per channel.");
    }
}
