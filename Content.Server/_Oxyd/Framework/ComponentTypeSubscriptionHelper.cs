using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Robust.Shared.GameObjects;

namespace Content.Server._Oxyd.Framework;

/// <summary>
/// Server-side static helpers for discovering component types (by interface, attribute, or predicate)
/// and maintaining fixed-key <see cref="FrozenDictionary{TKey,TValue}"/> entity buckets per component type.
/// Pair with <see cref="ComponentLifecycleDispatchSystem"/> to receive multicast component add/remove
/// notifications for those types.
/// </summary>
public static class ComponentTypeSubscriptionHelper
{
    /// <summary>
    /// Discovers registered component types matching <paramref name="predicate"/>, merged with any
    /// explicit <paramref name="extraTypes"/> (useful for upstream components that cannot be tagged
    /// with a custom interface or attribute).
    /// </summary>
    public static FrozenSet<Type> DiscoverTypes(
        IComponentFactory factory,
        Func<Type, bool> predicate,
        params Type[] extraTypes)
    {
        var result = new HashSet<Type>();

        foreach (var type in factory.AllRegisteredTypes)
        {
            if (predicate(type))
                result.Add(type);
        }

        foreach (var extra in extraTypes)
        {
            if (typeof(IComponent).IsAssignableFrom(extra) && !extra.IsAbstract && !extra.IsInterface)
                result.Add(extra);
        }

        return result.ToFrozenSet();
    }

    /// <summary>
    /// Discovers all registered component types implementing <typeparamref name="TInterface"/>,
    /// plus any explicit <paramref name="extraTypes"/>.
    /// </summary>
    public static FrozenSet<Type> DiscoverByInterface<TInterface>(
        IComponentFactory factory,
        params Type[] extraTypes)
    {
        var iface = typeof(TInterface);
        return DiscoverTypes(factory, t => iface.IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface, extraTypes);
    }

    /// <summary>
    /// Discovers all registered component types decorated with <typeparamref name="TAttribute"/>,
    /// plus any explicit <paramref name="extraTypes"/>.
    /// </summary>
    public static FrozenSet<Type> DiscoverByAttribute<TAttribute>(
        IComponentFactory factory,
        bool inherit = true,
        params Type[] extraTypes)
        where TAttribute : Attribute
    {
        return DiscoverTypes(factory, t => t.IsDefined(typeof(TAttribute), inherit), extraTypes);
    }

    /// <summary>
    /// Creates a fixed-key <see cref="FrozenDictionary{TKey,TValue}"/> mapping each tracked
    /// component <see cref="Type"/> to a mutable <see cref="HashSet{EntityUid}"/> bucket.
    /// </summary>
    public static FrozenDictionary<Type, HashSet<EntityUid>> CreateBuckets(IEnumerable<Type> trackedTypes)
    {
        var dict = new Dictionary<Type, HashSet<EntityUid>>();
        foreach (var type in trackedTypes)
        {
            dict.TryAdd(type, new HashSet<EntityUid>());
        }

        return dict.ToFrozenDictionary();
    }

    /// <summary>
    /// Clears all entity buckets in-place without rebuilding the <see cref="FrozenDictionary{TKey,TValue}"/>.
    /// </summary>
    public static void ClearBuckets(FrozenDictionary<Type, HashSet<EntityUid>> buckets)
    {
        foreach (var set in buckets.Values)
            set.Clear();
    }

    /// <summary>
    /// Checks every tracked component type in <paramref name="buckets"/> against <paramref name="uid"/>
    /// and adds <paramref name="uid"/> to all matching buckets.
    /// </summary>
    public static void IndexEntity(
        IEntityManager entMan,
        FrozenDictionary<Type, HashSet<EntityUid>> buckets,
        EntityUid uid)
    {
        foreach (var (compType, set) in buckets)
        {
            if (entMan.HasComponent(uid, compType))
                set.Add(uid);
        }
    }

    /// <summary>
    /// Removes <paramref name="uid"/> from every bucket in <paramref name="buckets"/>.
    /// </summary>
    public static void RemoveEntity(FrozenDictionary<Type, HashSet<EntityUid>> buckets, EntityUid uid)
    {
        foreach (var set in buckets.Values)
            set.Remove(uid);
    }

    /// <summary>
    /// Adds <paramref name="uid"/> to the bucket for <paramref name="compType"/> if tracked.
    /// </summary>
    public static bool AddToBucket(
        FrozenDictionary<Type, HashSet<EntityUid>> buckets,
        Type compType,
        EntityUid uid)
    {
        return buckets.TryGetValue(compType, out var set) && set.Add(uid);
    }

    /// <summary>
    /// Removes <paramref name="uid"/> from the bucket for <paramref name="compType"/> if tracked.
    /// </summary>
    public static bool RemoveFromBucket(
        FrozenDictionary<Type, HashSet<EntityUid>> buckets,
        Type compType,
        EntityUid uid)
    {
        return buckets.TryGetValue(compType, out var set) && set.Remove(uid);
    }
}
