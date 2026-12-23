namespace Content.Client._Oxyd.Framework.PredictedContainers;

/// <summary>
/// Active Component marker attached only while an entity has unconfirmed optimistic ops
/// in any <see cref="Content.Shared.OxydContainer"/>.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveOxydPredContComponent : Component;
