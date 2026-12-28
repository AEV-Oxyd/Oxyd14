using Content.Client.PhysicsSystem.Controllers;
using Content.Shared.Physics.Controllers;

namespace Content.Client.Physics.Controllers;

public sealed class ConveyorController : SharedConveyorController
{
    public override void Initialize()
    {
        UpdatesAfter.Add(typeof(MoverController));
        base.Initialize();
    }
}
