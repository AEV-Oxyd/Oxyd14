using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Robust.Shared.GameObjects;

namespace Content.Server._Oxyd.Framework;

/// <summary>
/// Server-side multicast dispatcher for component addition and removal keyed by <see cref="CompIdx"/>
/// in a <see cref="FrozenDictionary{TKey,TValue}"/>.
/// Allows multiple <see cref="EntitySystem"/>s to react to the same component types being added or
/// removed without colliding with RobustToolbox's single-subscriber-per-(Comp, Event) directed event bus.
/// </summary>
public sealed partial class ComponentLifecycleDispatchSystem : EntitySystem
{
    [Dependency] private IComponentFactory _compFactory = default!;

    private readonly Dictionary<CompIdx, MutableEntry> _addedMutable = new();
    private readonly Dictionary<CompIdx, MutableEntry> _removedMutable = new();

    private FrozenDictionary<CompIdx, DispatchEntry> _addedFrozen = FrozenDictionary<CompIdx, DispatchEntry>.Empty;
    private FrozenDictionary<CompIdx, DispatchEntry> _removedFrozen = FrozenDictionary<CompIdx, DispatchEntry>.Empty;

    public override void Initialize()
    {
        base.Initialize();

        EntityManager.ComponentAdded += OnComponentAdded;
        EntityManager.ComponentRemoved += OnComponentRemoved;
    }

    public override void Shutdown()
    {
        base.Shutdown();

        EntityManager.ComponentAdded -= OnComponentAdded;
        EntityManager.ComponentRemoved -= OnComponentRemoved;

        _addedMutable.Clear();
        _removedMutable.Clear();
        _addedFrozen = FrozenDictionary<CompIdx, DispatchEntry>.Empty;
        _removedFrozen = FrozenDictionary<CompIdx, DispatchEntry>.Empty;
    }

    /// <summary>
    /// Registers <paramref name="onAdded"/> and/or <paramref name="onRemoved"/> callbacks for
    /// <typeparamref name="TComp"/>. Multiple callers may register for the same component type.
    /// </summary>
    public void Register<TComp>(
        Action<EntityUid, Type, IComponent>? onAdded = null,
        Action<EntityUid, Type, IComponent>? onRemoved = null)
        where TComp : IComponent
    {
        Register(typeof(TComp), onAdded, onRemoved);
    }

    /// <summary>
    /// Registers <paramref name="onAdded"/> and/or <paramref name="onRemoved"/> callbacks for a
    /// single runtime component <see cref="Type"/>.
    /// </summary>
    public void Register(
        Type componentType,
        Action<EntityUid, Type, IComponent>? onAdded = null,
        Action<EntityUid, Type, IComponent>? onRemoved = null)
    {
        if (onAdded == null && onRemoved == null)
            return;

        if (!_compFactory.TryGetRegistration(componentType, out var reg))
            throw new ArgumentException($"Component type {componentType.FullName} is not registered.", nameof(componentType));

        var rebuildAdded = false;
        var rebuildRemoved = false;

        if (onAdded != null)
        {
            AddHandler(_addedMutable, reg, onAdded);
            rebuildAdded = true;
        }

        if (onRemoved != null)
        {
            AddHandler(_removedMutable, reg, onRemoved);
            rebuildRemoved = true;
        }

        if (rebuildAdded)
            _addedFrozen = BuildFrozen(_addedMutable);

        if (rebuildRemoved)
            _removedFrozen = BuildFrozen(_removedMutable);
    }

    /// <summary>
    /// Registers <paramref name="onAdded"/> and/or <paramref name="onRemoved"/> callbacks for a
    /// batch of component types, rebuilding the frozen lookup tables only once.
    /// </summary>
    public void Register(
        IEnumerable<Type> componentTypes,
        Action<EntityUid, Type, IComponent>? onAdded = null,
        Action<EntityUid, Type, IComponent>? onRemoved = null)
    {
        if (onAdded == null && onRemoved == null)
            return;

        var rebuildAdded = false;
        var rebuildRemoved = false;

        foreach (var componentType in componentTypes)
        {
            if (!_compFactory.TryGetRegistration(componentType, out var reg))
                continue;

            if (onAdded != null)
            {
                AddHandler(_addedMutable, reg, onAdded);
                rebuildAdded = true;
            }

            if (onRemoved != null)
            {
                AddHandler(_removedMutable, reg, onRemoved);
                rebuildRemoved = true;
            }
        }

        if (rebuildAdded)
            _addedFrozen = BuildFrozen(_addedMutable);

        if (rebuildRemoved)
            _removedFrozen = BuildFrozen(_removedMutable);
    }

    /// <summary>
    /// Unregisters previously registered callbacks for <typeparamref name="TComp"/>.
    /// </summary>
    public void Unregister<TComp>(
        Action<EntityUid, Type, IComponent>? onAdded = null,
        Action<EntityUid, Type, IComponent>? onRemoved = null)
        where TComp : IComponent
    {
        Unregister(typeof(TComp), onAdded, onRemoved);
    }

    /// <summary>
    /// Unregisters previously registered callbacks for a single component <see cref="Type"/>.
    /// </summary>
    public void Unregister(
        Type componentType,
        Action<EntityUid, Type, IComponent>? onAdded = null,
        Action<EntityUid, Type, IComponent>? onRemoved = null)
    {
        if (onAdded == null && onRemoved == null)
            return;

        if (!_compFactory.TryGetRegistration(componentType, out var reg))
            return;

        if (onAdded != null && RemoveHandler(_addedMutable, reg.Idx, onAdded))
            _addedFrozen = BuildFrozen(_addedMutable);

        if (onRemoved != null && RemoveHandler(_removedMutable, reg.Idx, onRemoved))
            _removedFrozen = BuildFrozen(_removedMutable);
    }

    /// <summary>
    /// Unregisters previously registered callbacks for a batch of component types, rebuilding the
    /// frozen lookup tables only once.
    /// </summary>
    public void Unregister(
        IEnumerable<Type> componentTypes,
        Action<EntityUid, Type, IComponent>? onAdded = null,
        Action<EntityUid, Type, IComponent>? onRemoved = null)
    {
        if (onAdded == null && onRemoved == null)
            return;

        var rebuildAdded = false;
        var rebuildRemoved = false;

        foreach (var componentType in componentTypes)
        {
            if (!_compFactory.TryGetRegistration(componentType, out var reg))
                continue;

            if (onAdded != null && RemoveHandler(_addedMutable, reg.Idx, onAdded))
                rebuildAdded = true;

            if (onRemoved != null && RemoveHandler(_removedMutable, reg.Idx, onRemoved))
                rebuildRemoved = true;
        }

        if (rebuildAdded)
            _addedFrozen = BuildFrozen(_addedMutable);

        if (rebuildRemoved)
            _removedFrozen = BuildFrozen(_removedMutable);
    }

    private void OnComponentAdded(AddedComponentEventArgs args)
    {
        if (!_addedFrozen.TryGetValue(args.ComponentType.Idx, out var entry))
            return;

        var handlers = entry.Handlers;
        for (var i = 0; i < handlers.Length; i++)
            handlers[i](args.BaseArgs.Owner, entry.ComponentType, args.BaseArgs.Component);
    }

    private void OnComponentRemoved(RemovedComponentEventArgs args)
    {
        if (!_removedFrozen.TryGetValue(args.Idx, out var entry))
            return;

        var handlers = entry.Handlers;
        for (var i = 0; i < handlers.Length; i++)
            handlers[i](args.BaseArgs.Owner, entry.ComponentType, args.BaseArgs.Component);
    }

    private static void AddHandler(
        Dictionary<CompIdx, MutableEntry> map,
        ComponentRegistration reg,
        Action<EntityUid, Type, IComponent> handler)
    {
        if (!map.TryGetValue(reg.Idx, out var entry))
        {
            entry = new MutableEntry(reg.Type);
            map[reg.Idx] = entry;
        }

        entry.Handlers.Add(handler);
    }

    private static bool RemoveHandler(
        Dictionary<CompIdx, MutableEntry> map,
        CompIdx idx,
        Action<EntityUid, Type, IComponent> handler)
    {
        if (!map.TryGetValue(idx, out var entry))
            return false;

        if (!entry.Handlers.Remove(handler))
            return false;

        if (entry.Handlers.Count == 0)
            map.Remove(idx);

        return true;
    }

    private static FrozenDictionary<CompIdx, DispatchEntry> BuildFrozen(Dictionary<CompIdx, MutableEntry> map)
    {
        if (map.Count == 0)
            return FrozenDictionary<CompIdx, DispatchEntry>.Empty;

        var snapshot = new Dictionary<CompIdx, DispatchEntry>(map.Count);
        foreach (var (idx, entry) in map)
        {
            snapshot[idx] = new DispatchEntry(entry.ComponentType, entry.Handlers.ToArray());
        }

        return snapshot.ToFrozenDictionary();
    }

    private sealed class MutableEntry(Type componentType)
    {
        public readonly Type ComponentType = componentType;
        public readonly List<Action<EntityUid, Type, IComponent>> Handlers = new();
    }

    private readonly struct DispatchEntry(Type componentType, Action<EntityUid, Type, IComponent>[] handlers)
    {
        public readonly Type ComponentType = componentType;
        public readonly Action<EntityUid, Type, IComponent>[] Handlers = handlers;
    }
}
