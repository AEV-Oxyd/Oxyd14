using System.Diagnostics.CodeAnalysis;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared.GameTicking;
using Robust.Shared.Map;

namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Server-only singleton registry mapping 8-character Device GUIDs to live entities.
/// Keeps lookup state in an ECS singleton entity rather than an EntitySystem field.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class DeviceGuidRegistryComponent : Component
{
    [ViewVariables]
    public Dictionary<string, EntityUid> GuidToEntity = new(StringComparer.OrdinalIgnoreCase);
}

public sealed partial class DeviceGuidSystem : EntitySystem
{
    [Dependency] private SharedMapSystem _map = default!;

    [Dependency] private EntityQuery<EmbeddedComputerHostComponent> _hostQuery = default!;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;

    private bool TryGetRegistry(out DeviceGuidRegistryComponent? registry)
    {
        if (TrySingle<DeviceGuidRegistryComponent>(out var ent) && !TerminatingOrDeleted(ent.Value.Owner))
        {
            registry = ent.Value.Comp;
            return true;
        }

        registry = null;
        return false;
    }

    private Dictionary<string, EntityUid> GetRegistryMap()
    {
        if (TryGetRegistry(out var reg) && reg != null)
            return reg.GuidToEntity;

        var singleton = Spawn(null, MapCoordinates.Nullspace);
        var created = EnsureComp<DeviceGuidRegistryComponent>(singleton);
        return created.GuidToEntity;
    }

    [SubscribeLocalEvent]
    private void OnRoundRestartCleanup(RoundRestartCleanupEvent ev)
    {
        if (TryGetRegistry(out var reg) && reg != null)
            reg.GuidToEntity.Clear();
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<DeviceGuidComponent> ent, ref ComponentStartup args)
    {
        // Avoid baking random GUIDs into uninitialized mapping maps on ComponentStartup.
        // Pre-assigned GUIDs (from YAML or mapper config) are still validated & registered immediately,
        // while blank GUIDs are generated once the map initializes (or on demand via GetGuid).
        if (string.IsNullOrEmpty(ent.Comp.Guid))
        {
            if (LifeStage(ent.Owner) < EntityLifeStage.MapInitialized &&
                (!_xformQuery.TryComp(ent.Owner, out var xform) ||
                 xform.MapID == MapId.Nullspace ||
                 !_map.IsInitialized(xform.MapID)))
            {
                return;
            }
        }

        EnsureGuid(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnMapInit(Entity<DeviceGuidComponent> ent, ref MapInitEvent args)
    {
        EnsureGuid(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnShutdown(Entity<DeviceGuidComponent> ent, ref ComponentShutdown args)
    {
        if (string.IsNullOrEmpty(ent.Comp.Guid))
            return;

        if (TryGetRegistry(out var reg) &&
            reg != null &&
            reg.GuidToEntity.TryGetValue(ent.Comp.Guid, out var existing) &&
            existing == ent.Owner)
        {
            reg.GuidToEntity.Remove(ent.Comp.Guid);
        }
    }

    public void EnsureGuid(EntityUid uid, DeviceGuidComponent comp)
    {
        var map = GetRegistryMap();
        var needsGeneration = string.IsNullOrEmpty(comp.Guid);

        if (!needsGeneration &&
            map.TryGetValue(comp.Guid, out var existing) &&
            existing != uid &&
            Exists(existing) &&
            !TerminatingOrDeleted(existing))
        {
            // A pre-assigned/saved GUID collided with another live entity (e.g. duplicated shuttle/ruin
            // or copy-pasted entity). Regenerate a unique GUID so neither device is orphaned in the registry.
            Log.Warning($"Duplicate DeviceGuid '{comp.Guid}' on {ToPrettyString(uid)} (already owned by {ToPrettyString(existing)}); regenerating.");
            needsGeneration = true;
        }

        if (needsGeneration)
        {
            string candidate;
            do
            {
                candidate = System.Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            } while (map.ContainsKey(candidate));

            comp.Guid = candidate;
        }

        map[comp.Guid] = uid;
    }

    public string GetGuid(EntityUid uid, DeviceGuidComponent? comp = null)
    {
        // Always resolve through the embedded computer entity when called with a host machine.
        if (comp == null && _hostQuery.TryComp(uid, out var host) && host.ComputerEntity is { } compUid)
            uid = compUid;

        if (!Resolve(uid, ref comp, false))
            return string.Empty;

        if (string.IsNullOrEmpty(comp.Guid))
            EnsureGuid(uid, comp);

        return comp.Guid;
    }

    public bool TrySetGuid(EntityUid uid, string newGuid, out string error)
    {
        error = string.Empty;

        // Resolve through the embedded computer entity when called with a host machine, matching GetGuid.
        if (_hostQuery.TryComp(uid, out var host) && host.ComputerEntity is { Valid: true } compUid && Exists(compUid))
            uid = compUid;

        if (!Exists(uid) || TerminatingOrDeleted(uid))
        {
            error = "ERROR: Target entity no longer exists.";
            return false;
        }

        var clean = newGuid.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(clean))
        {
            error = "ERROR: GUID cannot be empty.";
            return false;
        }

        if (clean.Length > 16)
            clean = clean[..16];

        for (var i = 0; i < clean.Length; i++)
        {
            var c = clean[i];
            if (!char.IsLetterOrDigit(c) && c != '-' && c != '_')
            {
                error = "ERROR: GUID may only contain letters, digits, '-' or '_'.";
                return false;
            }
        }

        var map = GetRegistryMap();
        if (map.TryGetValue(clean, out var existing) &&
            existing != uid &&
            Exists(existing) &&
            !TerminatingOrDeleted(existing))
        {
            error = $"ERROR: GUID '{clean}' is already in use by another device.";
            return false;
        }

        var comp = EnsureComp<DeviceGuidComponent>(uid);
        if (!string.IsNullOrEmpty(comp.Guid) &&
            map.TryGetValue(comp.Guid, out var oldOwner) &&
            oldOwner == uid)
        {
            map.Remove(comp.Guid);
        }

        comp.Guid = clean;
        map[clean] = uid;
        return true;
    }

    public bool TryGetEntityByGuid(string guid, [NotNullWhen(true)] out EntityUid? entity)
    {
        if (string.IsNullOrWhiteSpace(guid))
        {
            entity = null;
            return false;
        }

        if (TryGetRegistry(out var reg) &&
            reg != null &&
            reg.GuidToEntity.TryGetValue(guid.Trim(), out var uid) &&
            Exists(uid) &&
            !TerminatingOrDeleted(uid))
        {
            entity = uid;
            return true;
        }

        entity = null;
        return false;
    }
}
