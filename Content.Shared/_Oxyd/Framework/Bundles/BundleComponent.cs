using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Framework.Bundles;

/// <summary>
/// Container component for stackable/bundled items backed by unified <see cref="OxydPredContainerSystem"/>
/// using <see cref="ContainerOpMode.Predicted"/>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(raiseAfterAutoHandleState: true, fieldDeltas: true)]
public sealed partial class BundleComponent : Component
{
    [ViewVariables, AutoNetworkedField]
    public ProtoId<BundleGroup> group = "BundleGroup";

    [ViewVariables, AutoNetworkedField]
    public int usedVolume;
}
