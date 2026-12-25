using Robust.Shared.Utility;

namespace Content.Shared.Maps;

public sealed partial class GameMapPrototype
{
    /// <summary>
    /// Optional companion deck grid files (Z-depth -> YAML path) attached alongside this map's primary station grid
    /// into a unified <c>MultiZGridComponent</c> assembly.
    /// </summary>
    [DataField]
    public Dictionary<int, ResPath>? MultiZDecks;

    /// <summary>
    /// Optional display names per Z-depth (e.g. -1: "Lower Deck", 0: "Main Deck", 1: "Upper Deck").
    /// </summary>
    [DataField]
    public Dictionary<int, string>? MultiZDeckNames;

    /// <summary>
    /// Z-depth assigned to the primary station grid loaded from <see cref="MapPath"/> (defaults to 0).
    /// </summary>
    [DataField]
    public int MultiZMasterDepth;

    /// <summary>
    /// When true, automatically populates aligned lower (-1) and upper (+1) proof-of-functionality Multi-Z showcase
    /// decks integrated with the primary grid (used on the Dev debug map).
    /// </summary>
    [DataField]
    public bool MultiZDebugShowcase;
}
