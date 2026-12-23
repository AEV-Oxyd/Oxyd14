using System.Diagnostics.CodeAnalysis;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Framework.RadialMenu;
using Content.Shared.DoAfter;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Popups;
using Content.Shared.Tools;
using Content.Shared.Tools.Components;
using Content.Shared.Tools.Systems;
using Content.Shared.Whitelist;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.GameStates;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.OxydGunSystem;

[Serializable, NetSerializable]
public sealed class CompoundedModifiers
{
    [ViewVariables(VVAccess.ReadWrite)]
    public float recoilAdd = 0;
    [ViewVariables(VVAccess.ReadWrite)]
    public float recoilMult = 1;
    [ViewVariables(VVAccess.ReadWrite)]
    public int firerateAdd = 0;
    [ViewVariables(VVAccess.ReadWrite)]
    public TimeSpan waitAdd = TimeSpan.Zero;
    [ViewVariables(VVAccess.ReadWrite)]
    public double waitMult = 1d;
    [ViewVariables(VVAccess.ReadWrite)]
    public Angle accuracyAdd = Angle.Zero;
    [ViewVariables(VVAccess.ReadWrite)]
    public float accuracyMult = 1;
    [ViewVariables(VVAccess.ReadWrite)]
    public float firerateMult = 1;
    [ViewVariables(VVAccess.ReadWrite)]
    public OxydDamage[]? damageAdd;
    [ViewVariables(VVAccess.ReadWrite)]
    public Dictionary<OxydDamageType, float>? damageMult;
    [ViewVariables(VVAccess.ReadWrite)]
    public float GlobalDamageMultiplier = 1f;
    [ViewVariables(VVAccess.ReadWrite)]
    public float ArmorPenAdd = 0f;
    [ViewVariables(VVAccess.ReadWrite)]
    public float zoomMod = 1;
    [ViewVariables(VVAccess.ReadWrite)]
    public float soundRange = 0;
    [ViewVariables(VVAccess.ReadWrite)]
    public float soundVolume = 0;
    [ViewVariables(VVAccess.ReadWrite)]
    public float soundPitch = 0;
    [ViewVariables(VVAccess.ReadWrite)]
    public float workspeedMult = 1;
    [ViewVariables(VVAccess.ReadWrite)]
    public int gunCapacityAdd = 0;
    [ViewVariables(VVAccess.ReadWrite)]
    public float toolCapacityAdd = 0;
    [ViewVariables(VVAccess.ReadWrite)]
    public SoundSpecifier? soundOverride;
    [ViewVariables(VVAccess.ReadWrite)]
    public float speedMult = 1;

    public CompoundedModifiers Clone()
        => new()
        {
            recoilAdd = recoilAdd,
            recoilMult = recoilMult,
            firerateAdd = firerateAdd,
            waitAdd = waitAdd,
            waitMult = waitMult,
            accuracyAdd = accuracyAdd,
            accuracyMult = accuracyMult,
            firerateMult = firerateMult,
            damageAdd = damageAdd is not null ? OxydDamageHelpers.DeepClone(damageAdd) : null,
            damageMult = damageMult is not null ? new Dictionary<OxydDamageType, float>(damageMult) : null,
            GlobalDamageMultiplier = GlobalDamageMultiplier,
            ArmorPenAdd = ArmorPenAdd,
            zoomMod = zoomMod,
            soundRange = soundRange,
            soundVolume = soundVolume,
            soundPitch = soundPitch,
            workspeedMult = workspeedMult,
            gunCapacityAdd = gunCapacityAdd,
            toolCapacityAdd = toolCapacityAdd,
            soundOverride = soundOverride,
            speedMult = speedMult,
        };
}

[Serializable, NetSerializable]
public sealed partial class RemoveAttachmentEvent : DoAfterEvent
{
    public AttSlot attachment;

    public RemoveAttachmentEvent(AttSlot attachment)
    {
        this.attachment = attachment;
    }

    public override DoAfterEvent Clone() => new RemoveAttachmentEvent(attachment);
}

[Serializable, NetSerializable]
public record struct ModifiersUpdatedEvent
{
    public required CompoundedModifiers mods;
}

public sealed partial class OxydModifiersSystem : EntitySystem
{
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private EntityWhitelistSystem _whitelist = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedRadialMenuSystem _radials = default!;
    [Dependency] private SharedToolSystem _tools = default!;
    [Dependency] private ISharedPlayerManager _player = default!;
    [Dependency] private SharedDoAfterSystem _after = default!;
    [Dependency] private INetManager _net = default!;

    private EntityQuery<OxydAttachmentHolderComponent> oAttHoldQuery;

    private static readonly ProtoId<ToolQualityPrototype> ScrewingQuality = "Screwing";

    public const string cid = "oAtts";

    public override void Initialize()
    {
        base.Initialize();
        oAttHoldQuery = GetEntityQuery<OxydAttachmentHolderComponent>();
    }

    [SubscribeLocalEvent]
    private void OnGetState(Entity<OxydAttachmentHolderComponent> ent, ref ComponentGetState args)
    {
        args.State = new OxydAttachmentHolderComponentState(
            new Dictionary<AttSlot, NetEntity>(ent.Comp.attachments),
            new List<AttSlot>(ent.Comp.slots),
            ent.Comp.mods.Clone());
    }

    [SubscribeLocalEvent]
    private void OnHandleState(Entity<OxydAttachmentHolderComponent> ent, ref ComponentHandleState args)
    {
        if (args.Current is not OxydAttachmentHolderComponentState state)
            return;

        ent.Comp.attachments = new Dictionary<AttSlot, NetEntity>(state.Attachments);
        ent.Comp.slots = new List<AttSlot>(state.Slots);
        ent.Comp.mods = state.Mods.Clone();
        RaiseLocalEvent(ent.Owner, new ModifiersUpdatedEvent { mods = ent.Comp.mods });
    }

    [SubscribeLocalEvent]
    public void onStart(Entity<OxydAttachmentSpawnerComponent> ent, ref ComponentStartup args)
    {
        if (_net.IsClient)
            return;
        if (!TryComp<OxydAttachmentHolderComponent>(ent, out var holder))
            return;

        foreach (var id in ent.Comp.insert)
        {
            var entId = SpawnNextToOrDrop(id, ent.Owner);
            if (TerminatingOrDeleted(entId) || !TryComp<OxydAttachmentComponent>(entId, out var att))
            {
                Log.Error($"Invalid entity {entId} in OxydAttachmentSpawnerComponent {ent}!");
                continue;
            }
            tryAddAttachment((ent, holder), (entId, att), out _);
        }
        Dirty(ent, holder);
    }

    public bool tryGetModifiers(EntityUid target, [NotNullWhen(true)] out CompoundedModifiers? mods)
    {
        if (oAttHoldQuery.TryGetComponent(target, out var c))
        {
            mods = c.mods;
            return true;
        }

        mods = null;
        return false;
    }

    public CompoundedModifiers getModifiers(EntityUid target)
    {
        if (oAttHoldQuery.TryGetComponent(target, out var c))
            return c.mods;
        return new CompoundedModifiers();
    }

    [SubscribeLocalEvent]
    public void onRemove(Entity<OxydAttachmentHolderComponent> holder, ref RemoveAttachmentEvent args)
    {
        if (args.Cancelled || args.Handled)
            return;
        if (tryRemoveAttachment(holder, args.attachment, out _, out _))
            args.Handled = true;
    }

    [SubscribeLocalEvent]
    public void onUse(Entity<OxydAttachmentHolderComponent> holder, ref AfterInteractUsingEvent args)
    {
        if (args.Handled || !args.CanReach)
            return;

        var user = args.User;
        var used = args.Used;
        if (!_player.TryGetSessionByEntity(user, out var session))
            return;

        if (TryComp<ToolComponent>(used, out var tool) && _tools.HasQuality(used, ScrewingQuality, tool))
        {
            var options = new List<RadialMenuOption>();
            var revMap = new List<AttSlot>();
            foreach (var (key, thing) in holder.Comp.attachments)
            {
                if (thing == NetEntity.Invalid)
                    continue;
                options.Add(new EntityRadialMenuOption { Entity = thing });
                revMap.Add(key);
            }

            if (options.Count == 0)
                return;

            args.Handled = true;
            _radials.ShowRadial(session, options,
                selection =>
                {
                    if (selection.Index < 0 || selection.Index >= revMap.Count)
                        return;
                    _after.TryStartDoAfter(new DoAfterArgs(EntityManager,
                        user,
                        TimeSpan.FromSeconds(2),
                        new RemoveAttachmentEvent(revMap[selection.Index]),
                        holder.Owner,
                        holder.Owner,
                        used));
                }, holder, true, false);
            return;
        }

        if (!TryComp<OxydAttachmentComponent>(used, out var att))
            return;

        args.Handled = true;
        if (!tryAddAttachment(holder, (used, att), out var errorMsg))
        {
            _popup.PopupClient(errorMsg, user, PopupType.Small);
            return;
        }

        _popup.PopupClient($"You attach the {MetaData(args.Used).EntityName}!", user);
    }

    [SubscribeLocalEvent]
    public void onInit(Entity<OxydAttachmentHolderComponent> ent, ref ComponentInit args)
    {
        _container.EnsureContainer<Container>(ent.Owner, cid);
        foreach (var key in ent.Comp.slots)
        {
            ent.Comp.attachments.TryAdd(key, NetEntity.Invalid);
        }
    }

    public List<OxydModifier> getModifiers(Entity<OxydAttachmentHolderComponent> ent, Type filter)
    {
        var list = new List<OxydModifier>();
        foreach (var attachment in ent.Comp.attachments.Values)
        {
            var targ = GetEntity(attachment);
            if (TerminatingOrDeleted(targ))
                continue;
            if (!TryComp<OxydAttachmentComponent>(targ, out var attComp))
                continue;
            foreach (var modifier in attComp.mods)
            {
                if (filter.IsAssignableFrom(modifier.GetType()))
                    list.Add(modifier);
            }
        }
        return list;
    }

    public List<OxydModifier> getGunModifiers(Entity<OxydAttachmentHolderComponent?> ent)
    {
        if (!Resolve(ent, ref ent.Comp))
        {
            Log.Error($"Entity {ent}, with prototype {MetaData(ent)?.EntityPrototype?.ID} has no OxydAttachmentHolderComponent!");
            return new List<OxydModifier>();
        }
        return getModifiers((ent.Owner, ent.Comp), typeof(GunMod));
    }

    public List<OxydModifier> getToolModifiers(Entity<OxydAttachmentHolderComponent?> ent)
    {
        if (!Resolve(ent, ref ent.Comp))
        {
            Log.Error($"Entity {ent}, with prototype {MetaData(ent)?.EntityPrototype?.ID} has no OxydAttachmentHolderComponent!");
            return new List<OxydModifier>();
        }
        return getModifiers((ent.Owner, ent.Comp), typeof(ToolMod));
    }

    public void updateModifiers(Entity<OxydAttachmentHolderComponent> ent)
    {
        var mods = getModifiers(ent, typeof(OxydModifier));
        var compound = new CompoundedModifiers();
        foreach (var mod in mods)
            mod.addToCompound(compound);
        ent.Comp.mods = compound;
        Dirty(ent, ent.Comp);
        RaiseLocalEvent(ent.Owner, new ModifiersUpdatedEvent { mods = compound });
    }

    public bool tryAddAttachment(Entity<OxydAttachmentHolderComponent> ent, Entity<OxydAttachmentComponent> attachment, out string errorMsg)
    {
        errorMsg = "";
        if (!_container.TryGetContainer(ent.Owner, cid, out var baseCont) || baseCont is not Container cont)
        {
            errorMsg = "Attachment container unavailable.";
            return false;
        }
        if (!_whitelist.IsValid(ent.Comp.whitelist, attachment.Owner))
        {
            errorMsg = "The attachment cannot be installed on this!";
            return false;
        }
        if (ent.Comp.slots.Count > 0 && !ent.Comp.slots.Contains(attachment.Comp.Slot))
        {
            errorMsg = "This item does not have a compatible attachment slot!";
            return false;
        }
        if (ent.Comp.attachments.TryGetValue(attachment.Comp.Slot, out var oldAtt) && oldAtt != NetEntity.Invalid)
        {
            errorMsg = "An attachment is already installed in that slot!";
            return false;
        }

        bool inserted;
        if (_hands.IsHeld(attachment.Owner, out var holderUser))
            inserted = _hands.TryDropIntoContainer((holderUser.Value, null), attachment.Owner, cont, false);
        else
            inserted = _container.Insert(attachment.Owner, cont);

        if (!inserted)
        {
            errorMsg = "Could not insert the attachment!";
            return false;
        }

        ent.Comp.attachments[attachment.Comp.Slot] = GetNetEntity(attachment.Owner);
        updateModifiers(ent);
        return true;
    }

    public bool tryRemoveAttachment(Entity<OxydAttachmentHolderComponent> ent, AttSlot slot, out EntityUid removed, out string errorMsg)
    {
        errorMsg = "";
        removed = EntityUid.Invalid;

        if (!ent.Comp.attachments.TryGetValue(slot, out var netEnt) || netEnt == NetEntity.Invalid)
        {
            errorMsg = "No attachment is installed in that slot!";
            return false;
        }

        var attachment = GetEntity(netEnt);
        if (TerminatingOrDeleted(attachment))
        {
            ent.Comp.attachments[slot] = NetEntity.Invalid;
            updateModifiers(ent);
            errorMsg = "The attachment no longer exists!";
            return false;
        }

        if (!_container.TryGetContainer(ent.Owner, cid, out var baseCont) || baseCont is not Container cont)
        {
            errorMsg = "Attachment container unavailable.";
            return false;
        }

        if (!_container.Remove(attachment, cont, destination: Transform(ent.Owner).Coordinates))
        {
            errorMsg = "Could not remove the attachment!";
            return false;
        }

        ent.Comp.attachments[slot] = NetEntity.Invalid;
        updateModifiers(ent);
        removed = attachment;
        return true;
    }
}
