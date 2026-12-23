using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Framework;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(true)]
public sealed partial class ClientsidePleaseIgnoreComponent : Component
{
    [DataField, AutoNetworkedField]
    public NetEntity IgnoreActor = NetEntity.Invalid;
}
