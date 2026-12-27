using Robust.Shared.GameStates;

namespace Content.Shared.Light.Components;

/// <summary>
/// Marker component placed on space maps whose <see cref="Robust.Shared.Map.Components.MapLightComponent"/>
/// represents outer-space starlight rather than overhead planetary sunlight.
/// Multi-Z station decks on these maps shade all non-space floor tiles regardless of whether
/// an opaque deck exists above them, matching single-Z <see cref="ImplicitRoofComponent"/> behavior.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class SpaceLightComponent : Component;
