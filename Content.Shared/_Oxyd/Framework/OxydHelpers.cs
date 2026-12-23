using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Whitelist;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.Framework;


/// <summary>
/// FLAG HELPERS. ONLY VALID FOR POSITIVE VALUES
/// </summary>
public static class FH
{
    public static bool hasAny(COM a, COM b)
    {
        return (a & b) != 0;
    }
    public static bool hasAll(COM a, COM b)
    {
        return (a & b) == b;
    }
    public static bool hasAny(Enum a, Enum b)
    {
        foreach (Enum value in Enum.GetValues(a.GetType()))
        {
            if (value.GetHashCode() != 0 && a.HasFlag(value) && b.HasFlag(value))
                return true;
        }
        return false;
    }
    public static bool hasAll(Enum a, Enum b)
    {
        return a.HasFlag(b);
    }
}

public partial class SharedOxydHelpers : EntitySystem
{
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private EntityWhitelistSystem _whitelistSystem = default!;
    [Dependency] private SharedContainerSystem containers = default!;

    public float getRangeToPvsMultiplier(float range)
    {
        return 2*range / _config.GetCVar(CVars.NetMaxUpdateRange);
    }

    public List<EntityUid> extractEntitities(object? variable, List<EntityUid>? lst)
    {
        lst ??= new();
        //Log.Debug($"Extracting {variable}");
        switch( variable)
        {
            case null:
                break;
            case EntityUid c:
                if(c != EntityUid.Invalid)
                    lst.Add(c);
                break;
            case IEnumerable array:
                foreach(var thing in array)
                    extractEntitities(thing, lst);
                break;
            case ItemSlot slot:
                if (slot.Item is null || slot.Item.Value == EntityUid.Invalid)
                    break;
                //Log.Debug($"got item Slot item {slot.Item.Value}");
                lst.Add(slot.Item.Value);
                break;
        }

        return lst;
    }

    public HashSet<Entity<T>> GetChildrenWithComp<T>(EntityUid uid) where T : Component
    {
        var list = new HashSet<Entity<T>>(8);
        var qery = GetEntityQuery<T>();
        var cq = GetEntityQuery<ContainerManagerComponent>();
        var targets = new Queue<EntityUid>(32);
        targets.Enqueue(uid);
        while (targets.TryDequeue(out var targetEnt))
        {
            if (!cq.HasComp(targetEnt))
                continue;
            foreach (var storer in containers.GetAllContainers(targetEnt))
            {

                foreach (var entity in storer.ContainedEntities)
                {
                    if (TerminatingOrDeleted(entity))
                        continue;
                    if (qery.TryComp(entity, out var comp))
                        list.Add((entity, comp));
                    if(cq.HasComp(entity))
                        targets.Enqueue(entity);
                }
            }
        }

        return list;
    }

    public bool GetParentWithComp<T>(EntityUid uid,[NotNullWhen(true)] out Entity<T>? ent) where T : Component
    {
        ent = null;
        var target = uid;
        while (!TerminatingOrDeleted(target))
        {
            if (TryComp<T>(target, out var comp))
            {
                ent = new Entity<T>(target, comp);
                return true;
            }
            if (!TryComp(target, out TransformComponent? transform))
                break;
            if(HasComp<MapGridComponent>(target) || HasComp<MapComponent>(target))
                break;
            if (target == transform.ParentUid)
                break;
            target = transform.ParentUid;
        }
        return false;
    }
    public static bool checkIntersect(Vector2 p, Box2Rotated b)
    {
        var r = (-b.Rotation).RotateVec(p - b.Box.Center) + b.Box.Center;
        var t = b.Box;
        return r.X > t.Left && r.Y > t.Bottom && r.X < t.Right && r.Y < t.Top;
    }

    public static Box2 buildWorldBox(float x1, float y1, float x2, float y2)
    {
        return new Box2(x1 > x2 ? x2 : x1, y1 > y2 ? y2 : y1, x1 < x2 ? x2 : x1, y1 < y2 ? y2 : y1);
    }

    /// <summary>
    /// Returns a list of ItemSlots that the given item can be inserted into,
    /// checking ONLY whitelist and blacklist.
    /// </summary>
    public List<ItemSlot> GetValidSlots(EntityUid item, Entity<ItemSlotsComponent?> target)
    {
        var validSlots = new List<ItemSlot>();

        if (!Resolve(target, ref target.Comp, true))
            return validSlots;

        foreach (var (_, slot) in target.Comp.Slots)
        {
            Log.Debug($"Validating slot {slot} for {item}");
            if (!IsSlotValid(item, slot))
                continue;

            validSlots.Add(slot);
        }
        Log.Debug($"Found {validSlots.Count} valid slots for {item}");

        return validSlots.OrderByDescending(s => s.Priority).ToList();
    }

    public bool IsSlotValid(EntityUid item, ItemSlot slot)
    {
        var isvalid = true;
        if(slot.Whitelist != null && !_whitelistSystem.IsWhitelistPass(slot.Whitelist, item))
            isvalid = false;
        if(slot.Blacklist != null && _whitelistSystem.IsWhitelistPass(slot.Blacklist, item))
            isvalid = false;
        return isvalid;
    }
}
