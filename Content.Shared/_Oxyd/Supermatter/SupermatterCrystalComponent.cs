using Robust.Shared.Audio;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Supermatter;

/// <summary>
/// Supermatter crystal core: absorbs frequency-tuned light beams, releases corresponding gases,
/// emits universal-frequency lasers when charged, progresses through 5 cracking stages when all
/// frequencies exceed 110% of max, and annihilates unprotected entities on contact.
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
