using Content.Shared._Oxyd;
using Robust.Client.Player;
using Robust.Shared.Configuration;
using Robust.Shared.Network;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.ZLevels.Systems;

/// <summary>
/// Opt-in client FPS &amp; Multi-Z frame breakdown telemetry logger gated by
/// <see cref="OxydCvars.PerfFpsLogInterval"/>. Completely inert (zero allocations / early return)
/// when the CVar is &lt;= 0.
/// </summary>
public sealed partial class PerfFpsTelemetrySystem : EntitySystem
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IClientNetManager _net = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPlayerManager _player = default!;

    internal static bool Enabled;
    internal static readonly Stopwatch SharedWatch = new();
    internal static int VpFrames;
    internal static double VpTotalMs;
    internal static double VpCollectMs;
    internal static double VpDeck0Ms;
    internal static double VpLowerAuxMs;
    internal static double VpStairMs;
    internal static double VpLadderMs;
    internal static double VpLookUpMs;
    internal static int VpLowerDeckSum;
    internal static int VpStairUpSum;
    internal static int VpStairDnSum;
    internal static int VpLowerHit;
    internal static int VpLowerMiss;
    internal static int VpStairHit;
    internal static int VpStairMiss;
    internal static int VpLookUpHit;
    internal static int VpLookUpMiss;

    private float _logInterval;
    private float _elapsedSinceLog;
    private double _connectedAtRealSeconds = -1;
    private GameTick _lastObservedTick;
    private int _tickFrames;
    private float _tickTimeSum;
    private float _tickTimeMax;
    private int _nonTickFrames;
    private float _nonTickTimeSum;
    private float _nonTickTimeMax;
    private readonly List<float> _frameTimes = new(2048);

    public override void Initialize()
    {
        base.Initialize();

        Subs.CVar(_cfg, OxydCvars.PerfFpsLogInterval, OnIntervalChanged, invokeImmediately: true);
    }

    public override void Shutdown()
    {
        base.Shutdown();
        Enabled = false;
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);

        if (_logInterval <= 0f || frameTime <= 0f)
            return;

        if (_net.IsConnected)
        {
            if (_connectedAtRealSeconds < 0)
                _connectedAtRealSeconds = _timing.RealTime.TotalSeconds;
        }
        else
        {
            _connectedAtRealSeconds = -1;
        }

        var curTick = _timing.CurTick;
        if (curTick != _lastObservedTick)
        {
            _lastObservedTick = curTick;
            _tickFrames++;
            _tickTimeSum += frameTime;
            if (frameTime > _tickTimeMax)
                _tickTimeMax = frameTime;
        }
        else
        {
            _nonTickFrames++;
            _nonTickTimeSum += frameTime;
            if (frameTime > _nonTickTimeMax)
                _nonTickTimeMax = frameTime;
        }

        _frameTimes.Add(frameTime);
        _elapsedSinceLog += frameTime;

        if (_elapsedSinceLog < _logInterval)
            return;

        FlushWindow();
    }

    private void OnIntervalChanged(float value)
    {
        _logInterval = value;
        Enabled = value > 0f;
        if (Enabled)
            SharedWatch.Start();
        _elapsedSinceLog = 0f;
        _frameTimes.Clear();
        ResetWindowCounters();
    }

    private void ResetWindowCounters()
    {
        _tickFrames = 0;
        _tickTimeSum = 0f;
        _tickTimeMax = 0f;
        _nonTickFrames = 0;
        _nonTickTimeSum = 0f;
        _nonTickTimeMax = 0f;
        VpFrames = 0;
        VpTotalMs = 0;
        VpCollectMs = 0;
        VpDeck0Ms = 0;
        VpLowerAuxMs = 0;
        VpStairMs = 0;
        VpLadderMs = 0;
        VpLookUpMs = 0;
        VpLowerDeckSum = 0;
        VpStairUpSum = 0;
        VpStairDnSum = 0;
        VpLowerHit = 0;
        VpLowerMiss = 0;
        VpStairHit = 0;
        VpStairMiss = 0;
        VpLookUpHit = 0;
        VpLookUpMiss = 0;
    }

    private void FlushWindow()
    {
        var count = _frameTimes.Count;
        if (count == 0)
        {
            _elapsedSinceLog = 0f;
            return;
        }

        var sum = 0f;
        var dipsUnder80 = 0;
        for (var i = 0; i < count; i++)
        {
            var dt = _frameTimes[i];
            sum += dt;
            if (dt > 1f / 80f)
                dipsUnder80++;
        }

        _frameTimes.Sort();
        var avgFps = count / MathF.Max(sum, 1e-6f);
        var maxFps = 1f / MathF.Max(_frameTimes[0], 1e-6f);
        var minFps = 1f / MathF.Max(_frameTimes[count - 1], 1e-6f);
        var p5Idx = Math.Clamp((int) MathF.Floor(count * 0.95f), 0, count - 1);
        var p1Idx = Math.Clamp((int) MathF.Floor(count * 0.99f), 0, count - 1);
        var p5LowFps = 1f / MathF.Max(_frameTimes[p5Idx], 1e-6f);
        var p1LowFps = 1f / MathF.Max(_frameTimes[p1Idx], 1e-6f);
        var connSec = _connectedAtRealSeconds >= 0
            ? _timing.RealTime.TotalSeconds - _connectedAtRealSeconds
            : -1.0;
        var hasEnt = _player.LocalEntity != null;

        var tickAvgMs = _tickFrames > 0 ? (_tickTimeSum / _tickFrames) * 1000f : 0f;
        var nonTickAvgMs = _nonTickFrames > 0 ? (_nonTickTimeSum / _nonTickFrames) * 1000f : 0f;

        var vpF = Math.Max(1, VpFrames);
        var vpAvgMs = VpTotalMs / vpF;
        var collectMs = VpCollectMs / vpF;
        var deck0Ms = VpDeck0Ms / vpF;
        var lowerMs = VpLowerAuxMs / vpF;
        var stairMs = VpStairMs / vpF;
        var ladderMs = VpLadderMs / vpF;
        var lookUpMs = VpLookUpMs / vpF;
        var avgLower = VpFrames > 0 ? (float) VpLowerDeckSum / VpFrames : 0f;
        var avgStairUp = VpFrames > 0 ? (float) VpStairUpSum / VpFrames : 0f;
        var avgStairDn = VpFrames > 0 ? (float) VpStairDnSum / VpFrames : 0f;

        Log.Info(
            $"[PERF_FPS] conn_s={connSec:F1} attached={hasEnt} frames={count} avg={avgFps:F1} p5={p5LowFps:F1} p1={p1LowFps:F1} min={minFps:F1} max={maxFps:F1} under80={dipsUnder80} | tick={_tickFrames}({tickAvgMs:F2}ms,max={_tickTimeMax * 1000f:F1}) nonTick={_nonTickFrames}({nonTickAvgMs:F2}ms,max={_nonTickTimeMax * 1000f:F1}) | vp={vpAvgMs:F2}ms(col={collectMs:F2},d0={deck0Ms:F2},low={lowerMs:F2},st={stairMs:F2},lad={ladderMs:F2},lu={lookUpMs:F2}) decks={avgLower:F1} stU={avgStairUp:F1} stD={avgStairDn:F1} auxHit=L:{VpLowerHit}/{VpLowerMiss},S:{VpStairHit}/{VpStairMiss},U:{VpLookUpHit}/{VpLookUpMiss}");

        _frameTimes.Clear();
        _elapsedSinceLog = 0f;
        ResetWindowCounters();
    }
}
