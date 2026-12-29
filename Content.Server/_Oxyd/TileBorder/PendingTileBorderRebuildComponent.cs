namespace Content.Server._Oxyd.TileBorder;

/// <summary>
/// Transient active marker component indicating that a grid needs its generated
/// directional tile-border decals rebuilt on the next server tick.
/// Deferring from <see cref="ComponentStartup"/> ensures deserialized decal chunks
/// and legacy decal grids finish starting up before borders are generated, while
/// ensuring uninitialized / paused mapping grids still receive directional decals.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class PendingTileBorderRebuildComponent : Component;
