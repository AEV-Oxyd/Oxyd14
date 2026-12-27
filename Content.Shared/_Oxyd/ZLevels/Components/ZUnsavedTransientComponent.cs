namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Marker component attached to transient server-only runtime helper entities
/// (such as pooled PVS deck eyes and look-up eye anchors) so they are never serialized into saved map files.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ZUnsavedTransientComponent : Component;
