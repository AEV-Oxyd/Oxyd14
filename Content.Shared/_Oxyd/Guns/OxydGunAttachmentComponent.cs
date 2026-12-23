using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Framework;
using JetBrains.Annotations;
using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.OxydGunSystem;

[ImplicitDataDefinitionForInheritors]
[MeansImplicitUse]
public abstract partial class OxydModifier
{
    public abstract void addToCompound(CompoundedModifiers target);
}

public interface GunMod;

public interface ToolMod;

public sealed partial class RecoilMod : OxydModifier, GunMod
{
    [DataField]
    public float addMod;
    [DataField]
    public float multMod;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.recoilAdd += addMod;
        target.recoilMult *= multMod;
    }
}

public sealed partial class AccuracyMod : OxydModifier, GunMod
{
    [DataField]
    public Angle addMod;
    [DataField]
    public float multMod;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.accuracyAdd += addMod;
        target.accuracyMult *= multMod;
    }
}

public sealed partial class ProjectileSpeedMod : OxydModifier, GunMod
{
    [DataField]
    public float mult;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.speedMult *= mult;
    }
}

public sealed partial class FirerateMod : OxydModifier, GunMod
{
    [DataField]
    public int addMod;
    [DataField]
    public float multMod;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.firerateAdd += addMod;
        target.firerateMult *= multMod;
    }
}

public sealed partial class GunWaitMod : OxydModifier, GunMod
{
    [DataField]
    public TimeSpan add;
    [DataField]
    public double mult;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.waitAdd += add;
        target.waitMult *= mult;
    }
}

public sealed partial class DamageMod : OxydModifier, GunMod, ToolMod
{
    [DataField]
    public OxydDamage[] addMod = Array.Empty<OxydDamage>();
    [DataField]
    public Dictionary<OxydDamageType, float> multMod = new();
    [DataField]
    public float globalMult = 1f;
    [DataField]
    public float armorPenAdd = 0f;

    public override void addToCompound(CompoundedModifiers target)
    {
        if (addMod.Length > 0)
        {
            target.damageAdd = target.damageAdd is null
                ? OxydDamageHelpers.CombineByType(addMod)
                : OxydDamageHelpers.CombineByType(target.damageAdd, addMod);
        }

        if (MathF.Abs(globalMult - 1f) > 1e-6f)
            target.GlobalDamageMultiplier *= globalMult;

        if (MathF.Abs(armorPenAdd) > 1e-6f)
            target.ArmorPenAdd += armorPenAdd;

        if (multMod.Count == 0)
            return;

        if (target.damageMult is null)
        {
            target.damageMult = new Dictionary<OxydDamageType, float>(multMod);
        }
        else
        {
            foreach (var (dmgType, mult) in multMod)
            {
                target.damageMult[dmgType] = target.damageMult.TryGetValue(dmgType, out var cur)
                    ? cur * mult
                    : mult;
            }
        }
    }
}

public sealed partial class SoundMod : OxydModifier, GunMod, ToolMod
{
    [DataField]
    public float range;
    [DataField]
    public float volume;
    [DataField]
    public float pitch;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.soundVolume += volume;
        target.soundPitch += pitch;
        target.soundRange += range;
    }
}

public sealed partial class SoundOverrideMod : OxydModifier, GunMod, ToolMod
{
    [DataField]
    public SoundSpecifier sound = default!;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.soundOverride = sound;
    }
}

public sealed partial class ZoomMod : OxydModifier, GunMod
{
    [DataField]
    public float zoom;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.zoomMod *= zoom;
    }
}

public sealed partial class WeaponCapacityMod : OxydModifier, GunMod
{
    [DataField]
    public int capacityAdd;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.gunCapacityAdd += capacityAdd;
    }
}

public sealed partial class ToolFuelCapacityMod : OxydModifier, ToolMod
{
    [DataField]
    public int capacityAdd;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.toolCapacityAdd += capacityAdd;
    }
}

public sealed partial class WorkSpeedMod : OxydModifier, ToolMod
{
    [DataField]
    public float mult;

    public override void addToCompound(CompoundedModifiers target)
    {
        target.workspeedMult *= mult;
    }
}

/// <summary>
/// This handles...
/// </summary>
[RegisterComponent, NetworkedComponent]
public partial class OxydGunAttachmentComponent : Component
{
    [DataField]
    public SpriteSpecifier onGun = default!;
}

[RegisterComponent, NetworkedComponent]
public partial class OxydAttachmentComponent : Component
{
    [DataField]
    public List<OxydModifier> mods = default!;
    [DataField]
    public AttSlot Slot = AttSlot.Internal3;
}

