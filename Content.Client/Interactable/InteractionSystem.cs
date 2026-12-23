using Content.Client._Oxyd.Limbs;
using Content.Shared._Oxyd.Limbs;
using Content.Shared.Interaction;

namespace Content.Client.Interactable
{
    // TODO Remove Shared prefix
    public sealed partial class InteractionSystem : SharedInteractionSystem
    {
        [Dependency] private ClientLimbTargetSystem _limbTarget = default!;

        protected override OxydLimb ResolveClientTargetLimbs(EntityUid user, EntityUid? target)
            => _limbTarget.GetTargetLimbs(target);

        protected override OxydLimb ResolveClientUsingLimbs(EntityUid user)
            => _limbTarget.ResolveUsingLimbs(user);
    }
}
