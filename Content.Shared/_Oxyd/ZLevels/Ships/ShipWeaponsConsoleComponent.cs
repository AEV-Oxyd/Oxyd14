using System.Numerics;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.ZLevels.Ships;

/// <summary>
/// Multi-Z ship weapons &amp; tactical sensor console displaying all Z-levels of nearby vessels
/// via zero-PVS-leak simplified hull snapshots and directing 3D cross-Z weapon fire.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ShipWeaponsConsoleComponent : Component
{
    /// <summary>
    /// Maximum sensor sweep radius in meters.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float SensorRange = 256f;

    /// <summary>
    /// Currently selected target Z-depth on this console.
    /// </summary>
    [DataField, AutoNetworkedField]
    public int SelectedTargetDepth;

    /// <summary>
    /// Sensor state refresh cadence in seconds while a BUI session is open.
    /// </summary>
    [DataField]
    public float UpdateIntervalSeconds = 0.15f;

    /// <summary>
    /// Server timestamp of the next scheduled sensor state push.
    /// </summary>
    [ViewVariables]
    public TimeSpan NextUpdateTime = TimeSpan.Zero;
}

/// <summary>
/// Active Component marker added to a <see cref="ShipWeaponsConsoleComponent"/> only while one or more
/// clients have its weapons screen UI open, avoiding per-tick sensor sweeps for idle consoles.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveShipWeaponsUiComponent : Component;

[Serializable, NetSerializable]
public enum ShipWeaponsUiKey : byte
{
    Key,
}

[Serializable, NetSerializable]
public sealed class ShipDeckSummary
{
    public int Depth;
    public string DeckName = string.Empty;
    public int ContactCount;
}

[Serializable, NetSerializable]
public sealed class ShipRadarContact
{
    public NetEntity GridUid;
    public NetEntity? AssemblyUid;
    public int Depth;
    public Vector2 WorldPosition;
    public Angle WorldRotation;
    public string Label = string.Empty;
    public Color IffColor;
    public bool IsSelf;
    public Box2 LocalBounds;

    /// <summary>
    /// Simplified hull perimeter edge segments stored as sequential <c>(Start, End)</c> pairs
    /// in grid-local coordinates (never exposes interior rooms or PVS entities).
    /// </summary>
    public Vector2[] HullSegments = Array.Empty<Vector2>();
}

[Serializable, NetSerializable]
public sealed class ShipWeaponMountSummary
{
    public NetEntity MountUid;
    public string Name = string.Empty;
    public int Depth;
    public Vector2 WorldPosition;
    public float MuzzleLocalZ;
    public float MinElevationDeg;
    public float MaxElevationDeg;
    public float MaxRange;
    public bool IsHitscan;
    public float CooldownRemaining;
}

[Serializable, NetSerializable]
public sealed class ShipProjectileBlip
{
    public Vector2 WorldPosition;
    public float WorldZ;
    public Vector2 VelocityXY;
    public float ZDeltaPerMeter;
}

[Serializable, NetSerializable]
public sealed class ShipWeaponsRadarState : BoundUserInterfaceState
{
    public Vector2 OriginWorldPos;
    public Angle OriginWorldRot;
    public int OwnDepth;
    public int TargetDepth;
    public float MaxRange;
    public NetEntity? OwnAssemblyUid;
    public List<ShipDeckSummary> Decks = new();
    public List<ShipRadarContact> Contacts = new();
    public List<ShipWeaponMountSummary> Weapons = new();
    public List<ShipProjectileBlip> Projectiles = new();
}

[Serializable, NetSerializable]
public sealed class ShipWeaponsSelectTargetZMessage : BoundUserInterfaceMessage
{
    public int TargetDepth;

    public ShipWeaponsSelectTargetZMessage(int targetDepth)
    {
        TargetDepth = targetDepth;
    }
}

[Serializable, NetSerializable]
public sealed class ShipWeaponFireRequestMessage : BoundUserInterfaceMessage
{
    public Vector2 WorldTargetXY;
    public int TargetDepth;
    public List<NetEntity> WeaponUids;

    public ShipWeaponFireRequestMessage(Vector2 worldTargetXY, int targetDepth, List<NetEntity> weaponUids)
    {
        WorldTargetXY = worldTargetXY;
        TargetDepth = targetDepth;
        WeaponUids = weaponUids;
    }
}
