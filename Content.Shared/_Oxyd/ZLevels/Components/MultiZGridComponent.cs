using System.Numerics;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Nullspace assembly entity binding aligned member deck grids of a multi-Z station or ship.
/// Globally PVS-overridden so radar, UIs, and shared lookups always know assembly structure.
/// All member decks maintain the exact same world origin and world rotation on their respective Z-maps.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(raiseAfterAutoHandleState: true)]
public sealed partial class MultiZGridComponent : Component
{
    /// <summary>
    /// Z-network this assembly belongs to.
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntityUid NetworkUid;

    /// <summary>
    /// Mapping from Z-depth to member <c>MapGridComponent</c> entity UID.
    /// </summary>
    [DataField, AutoNetworkedField]
    public Dictionary<int, EntityUid> Decks = new();

    /// <summary>
    /// Primary deck grid (owns unified Master Multi-Z Atmos scheduling and canonical pose).
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntityUid MasterDeck;

    /// <summary>
    /// Whether this assembly is a mobile multi-Z ship coupled by MultiZShipPhysicsController.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool IsShip;

    /// <summary>
    /// Display name for ship weapon screens, consoles, and mapping tools.
    /// </summary>
    [DataField, AutoNetworkedField]
    public string Name = string.Empty;

    /// <summary>
    /// Canonical base Z-depth of this grid assembly when first created/promoted.
    /// Used to enforce player construction depth bounds (+1 above, -5 below, max 6 levels total).
    /// </summary>
    [DataField, AutoNetworkedField]
    public int OriginDepth;

    /// <summary>
    /// Derived sorted list of decks for deterministic iteration.
    /// </summary>
    [ViewVariables]
    public readonly List<(int Depth, EntityUid GridUid)> SortedDecks = new();

    /// <summary>
    /// Composite total mass across all decks (recomputed lazily on MassDataChangedEvent).
    /// </summary>
    [ViewVariables]
    public float TotalMass;

    /// <summary>
    /// Composite center of mass in shared ship-local coordinates.
    /// </summary>
    [ViewVariables]
    public Vector2 LocalCenterOfMass;

    /// <summary>
    /// Composite moment of inertia around <see cref="LocalCenterOfMass"/> via the Parallel Axis Theorem.
    /// </summary>
    [ViewVariables]
    public float TotalInertia;

    /// <summary>
    /// Dirty flag triggering lazy composite mass/CoM/inertia recomputation.
    /// </summary>
    [ViewVariables]
    public bool PhysicsMassDirty = true;

    public void RebuildSortedDecks()
    {
        SortedDecks.Clear();
        foreach (var (depth, uid) in Decks)
        {
            SortedDecks.Add((depth, uid));
        }

        SortedDecks.Sort((a, b) => a.Depth.CompareTo(b.Depth));
    }
}
