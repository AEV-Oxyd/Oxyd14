using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.ZLevels.Prototypes;

/// <summary>
/// YAML prototype defining a stacked multi-Z station or multi-Z ship assembly.
/// Each entry in <see cref="Decks"/> maps an integer Z-depth to a grid YAML file loaded aligned on that depth's map.
/// </summary>
[Prototype]
public sealed partial class MultiZMapPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = string.Empty;

    /// <summary>
    /// Display name for this multi-Z station or ship.
    /// </summary>
    [DataField]
    public string Name { get; private set; } = string.Empty;

    /// <summary>
    /// True if this multi-Z assembly is a mobile ship coupled by MultiZShipPhysicsController.
    /// </summary>
    [DataField]
    public bool IsShip { get; private set; }

    /// <summary>
    /// Depth of the canonical MasterDeck (defaults to 0 if present, otherwise lowest depth).
    /// </summary>
    [DataField]
    public int MasterDepth { get; private set; } = 0;

    /// <summary>
    /// Mapping from Z-depth (e.g. -1, 0, 1) to the grid YAML path to load on that Z-level.
    /// </summary>
    [DataField(required: true)]
    public Dictionary<int, ResPath> Decks { get; private set; } = new();

    /// <summary>
    /// Optional friendly deck names per Z-depth (e.g. -1: "Engineering", 0: "Main Deck", 1: "Bridge").
    /// </summary>
    [DataField]
    public Dictionary<int, string> DeckNames { get; private set; } = new();
}
