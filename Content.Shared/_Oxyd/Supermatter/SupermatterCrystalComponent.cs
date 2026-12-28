using Content.Shared.Atmos;
using Content.Shared.Explosion;
using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Supermatter;

/// <summary>
/// Supermatter crystal core: absorbs frequency-tuned light beams, releases corresponding gases,
/// emits universal-frequency lasers when charged, progresses through 5 cracking stages when all
/// frequencies exceed the crack threshold, and annihilates unprotected entities on contact.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class SupermatterCrystalComponent : Component
{
    /// <summary>
    /// Nominal 100% charge level per frequency.
    /// </summary>
    [DataField]
    public float MaxChargePerFrequency = 100f;

    /// <summary>
    /// Hard cap per frequency so overcharging cannot grow unbounded.
    /// </summary>
    [DataField]
    public float HardCapPerFrequency = 200f;

    /// <summary>
    /// Threshold ratio (1.10 = 110% of MaxChargePerFrequency) that all 6 frequencies must exceed to begin cracking.
    /// </summary>
    [DataField]
    public float CrackThresholdRatio = 1.10f;

    /// <summary>
    /// Minimum overall charge ratio (0.30 = 30%) required for normal-state universal laser emissions.
    /// </summary>
    [DataField]
    public float MinEmissionOverallRatio = 0.30f;

    /// <summary>
    /// Passive charge decay per second for each frequency.
    /// </summary>
    [DataField]
    public float DecayPerSecond = 0.6f;

    /// <summary>
    /// Interval in seconds between periodic gas releases.
    /// </summary>
    [DataField]
    public float GasTickInterval = 1.0f;

    /// <summary>
    /// Base moles of gas released per second at 100% frequency charge.
    /// </summary>
    [DataField]
    public float BaseGasMolesPerSecond = 1.2f;

    /// <summary>
    /// Temperature (in Kelvin) of gases emitted by the supermatter crystal.
    /// </summary>
    [DataField]
    public float GasReleaseTemperature = 340f;

    /// <summary>
    /// Mapping from each charged <see cref="SupermatterFrequency"/> to the <see cref="Gas"/> released.
    /// </summary>
    [DataField]
    public Dictionary<SupermatterFrequency, Gas> FrequencyGasMap = new()
    {
        [SupermatterFrequency.Purple] = Gas.Frezon,
        [SupermatterFrequency.Blue] = Gas.Oxygen,
        [SupermatterFrequency.Yellow] = Gas.Nitrogen,
        [SupermatterFrequency.Orange] = Gas.Plasma,
        [SupermatterFrequency.Red] = Gas.Tritium,
        [SupermatterFrequency.Brown] = Gas.NitrousOxide,
    };

    /// <summary>
    /// Duration in seconds of each cracking stage (indexed by stage 1..5; index 0 is unused).
    /// </summary>
    [DataField]
    public float[] StageDurations = { 0f, 300f, 300f, 180f, 180f, 120f };

    /// <summary>
    /// Flash toggle interval in seconds for the Stage 5 blue-violet point light.
    /// </summary>
    [DataField]
    public float Stage5FlashInterval = 0.25f;

    /// <summary>
    /// Projectile speed (meters/second) for emitted universal-frequency lasers.
    /// </summary>
    [DataField]
    public float LaserSpeed = 24f;

    /// <summary>
    /// Maximum vertical Z-slope magnitude applied to emitted lasers.
    /// </summary>
    [DataField]
    public float MaxLaserZSlope = 0.45f;

    /// <summary>
    /// Minimum horizontal offset distance at which ash spawns after contact annihilation.
    /// </summary>
    [DataField]
    public float AshSpawnDistance = 1.0f;

    /// <summary>
    /// Projectile prototype emitted during normal high-charge operation (stage 0).
    /// </summary>
    [DataField]
    public EntProtoId LaserLowPowerProto = "SupermatterLaserLowPower";

    /// <summary>
    /// Projectile prototype emitted during cracking stages 1 and 2.
    /// </summary>
    [DataField]
    public EntProtoId LaserStage1Proto = "SupermatterLaserStage1";

    /// <summary>
    /// Projectile prototype emitted during cracking stages 3 and 4.
    /// </summary>
    [DataField]
    public EntProtoId LaserStage3Proto = "SupermatterLaserStage3";

    /// <summary>
    /// Projectile prototype emitted during cracking stage 5.
    /// </summary>
    [DataField]
    public EntProtoId LaserStage5Proto = "SupermatterLaserStage5";

    /// <summary>
    /// Entity prototype spawned when an entity is annihilated on contact.
    /// </summary>
    [DataField]
    public EntProtoId AshProto = "Ash";

    /// <summary>
    /// Explosion prototype triggered when Stage 5 completes.
    /// </summary>
    [DataField]
    public ProtoId<ExplosionPrototype> ExplosionProto = "SupermatterOvercharged";

    /// <summary>
    /// Total explosion intensity on Stage 5 detonation.
    /// </summary>
    [DataField]
    public float ExplosionTotalIntensity = 4000f;

    /// <summary>
    /// Explosion intensity slope on Stage 5 detonation.
    /// </summary>
    [DataField]
    public float ExplosionSlope = 3f;

    /// <summary>
    /// Maximum tile explosion intensity on Stage 5 detonation.
    /// </summary>
    [DataField]
    public float ExplosionMaxTileIntensity = 35f;

    /// <summary>
    /// Charge levels indexed by (int)SupermatterFrequency (0..5: Purple, Blue, Yellow, Orange, Red, Brown).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float[] FrequencyCharges = new float[6];

    /// <summary>
    /// Current cracking stage (0 = intact, 1..5 = active cracking stages).
    /// </summary>
    [DataField, AutoNetworkedField]
    public int CrackStage;

    /// <summary>
    /// Elapsed seconds within the current cracking stage.
    /// </summary>
    [DataField]
    public float CrackStageElapsed;

    /// <summary>
    /// Accumulator for periodic gas release.
    /// </summary>
    public float GasAccumulator;

    /// <summary>
    /// Accumulator for universal-frequency laser emissions.
    /// </summary>
    public float LaserAccumulator;

    /// <summary>
    /// Accumulator for stage 5 blue-violet flashing point light.
    /// </summary>
    public float LightFlashAccumulator;

    public bool LightFlashToggle;

    [DataField]
    public SoundSpecifier CrackStageSound = new SoundPathSpecifier("/Audio/Effects/Grenades/Supermatter/supermatter_start.ogg")
    {
        Params = AudioParams.Default.WithVolume(6f),
    };

    [DataField]
    public SoundSpecifier AnnihilateSound = new SoundPathSpecifier("/Audio/Effects/Grenades/Supermatter/supermatter_end.ogg")
    {
        Params = AudioParams.Default.WithVolume(2f),
    };

    [DataField]
    public SoundSpecifier LaserFireSound = new SoundPathSpecifier("/Audio/Weapons/emitter.ogg")
    {
        Params = AudioParams.Default.WithVolume(-4f),
    };

    public float GetStageDuration(int stage)
    {
        if (StageDurations.Length == 0)
            return 300f;

        if (stage < 1 || stage >= StageDurations.Length)
            return StageDurations[Math.Clamp(1, 0, StageDurations.Length - 1)];

        return StageDurations[stage];
    }

    public float GetOverallRatio()
    {
        if (MaxChargePerFrequency <= 0f || FrequencyCharges.Length == 0)
            return 0f;

        var sum = 0f;
        for (var i = 0; i < FrequencyCharges.Length; i++)
            sum += FrequencyCharges[i];

        return sum / (FrequencyCharges.Length * MaxChargePerFrequency);
    }

    public int CountActiveFrequencies(float minCharge = 1f)
    {
        var count = 0;
        for (var i = 0; i < FrequencyCharges.Length; i++)
        {
            if (FrequencyCharges[i] >= minCharge)
                count++;
        }

        return count;
    }

    public bool AreAllFrequenciesAboveCrackThreshold()
    {
        var threshold = MaxChargePerFrequency * CrackThresholdRatio;
        for (var i = 0; i < FrequencyCharges.Length; i++)
        {
            if (FrequencyCharges[i] < threshold)
                return false;
        }

        return true;
    }
}

/// <summary>
/// Active marker component for supermatter crystals that currently have charge or active cracking.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveSupermatterCrystalComponent : Component;
