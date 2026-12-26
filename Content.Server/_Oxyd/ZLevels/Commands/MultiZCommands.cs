using System.Numerics;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Administration;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Prototypes;
using Content.Shared.Administration;
using Robust.Shared.Console;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._Oxyd.ZLevels.Commands;

/// <summary>
/// Creates a new ZMapNetwork + MultiZGrid assembly with an initial Deck 0 map and grid.
/// Usage: mz_create &lt;name&gt; [isShip]
/// </summary>
[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZCreateCommand : LocalizedEntityCommands
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private SharedMapSystem _map = default!;

    public override string Command => "mz_create";
    public override string Description => "Creates a new Z-level network and MultiZGrid assembly with Deck 0.";
    public override string Help => "Usage: mz_create <name> [isShip=false]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1 || args.Length > 2)
        {
            shell.WriteError(Help);
            return;
        }

        var name = args[0];
        var isShip = args.Length == 2 && bool.TryParse(args[1], out var parsedShip) && parsedShip;

        var network = _zLevels.CreateZNetwork();
        var zMap = _zLevels.EnsureMapAtDepth(network.Owner, 0, "Deck 0");
        var mapId = EntityManager.GetComponent<MapComponent>(zMap.Owner).MapId;
        var grid = _map.CreateGridEntity(mapId);

        var assembly = _zLevels.CreateMultiZGridAssembly(network.Owner, isShip, name);
        _zLevels.AttachDeckGrid(assembly.Owner, grid.Owner, 0, makeMaster: true);

        shell.WriteLine(
            $"Created MultiZGrid '{name}' (IsShip={isShip}): Assembly={EntityManager.GetNetEntity(assembly.Owner)}, " +
            $"Network={EntityManager.GetNetEntity(network.Owner)}, Deck0Map={mapId}, Deck0Grid={EntityManager.GetNetEntity(grid.Owner)}");
    }
}

/// <summary>
/// Adds a new aligned deck at the specified Z-depth to an existing MultiZGrid assembly.
/// Usage: mz_adddeck &lt;assemblyNetEntity&gt; &lt;depth&gt; [gridYamlPath]
/// </summary>
[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZAddDeckCommand : LocalizedEntityCommands
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private MapLoaderSystem _mapLoader = default!;

    public override string Command => "mz_adddeck";
    public override string Description => "Adds an aligned deck grid at the given depth to a MultiZGrid assembly.";
    public override string Help => "Usage: mz_adddeck <assemblyNetEntity> <depth> [gridYamlPath]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 2 || args.Length > 3)
        {
            shell.WriteError(Help);
            return;
        }

        if (!NetEntity.TryParse(args[0], out var netEnt) ||
            !EntityManager.TryGetEntity(netEnt, out var assemblyUid) ||
            !EntityManager.TryGetComponent<MultiZGridComponent>(assemblyUid.Value, out var assembly))
        {
            shell.WriteError($"Invalid MultiZGrid assembly NetEntity '{args[0]}'.");
            return;
        }

        if (!int.TryParse(args[1], out var depth))
        {
            shell.WriteError($"Invalid integer depth '{args[1]}'.");
            return;
        }

        var zMap = _zLevels.EnsureMapAtDepth(assembly.NetworkUid, depth);
        var mapId = EntityManager.GetComponent<MapComponent>(zMap.Owner).MapId;

        EntityUid deckGridUid;
        if (args.Length == 3)
        {
            var path = new ResPath(args[2]);
            if (!_mapLoader.TryLoadGrid(mapId, path, out var loaded, new DeserializationOptions { InitializeMaps = true }) ||
                loaded == null)
            {
                shell.WriteError($"Failed to load grid YAML '{path}'.");
                return;
            }

            deckGridUid = loaded.Value.Owner;
        }
        else
        {
            deckGridUid = _map.CreateGridEntity(mapId).Owner;
        }

        _zLevels.AttachDeckGrid(assemblyUid.Value, deckGridUid, depth);
        shell.WriteLine($"Attached deck {depth} (Map={mapId}, Grid={EntityManager.GetNetEntity(deckGridUid)}) to '{assembly.Name}'.");
    }
}

/// <summary>
/// Saves every deck grid in a MultiZGrid assembly to individual deck_{depth}.yml files.
/// Usage: mz_save &lt;assemblyNetEntity&gt; &lt;directoryPath&gt;
/// </summary>
[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZSaveCommand : LocalizedEntityCommands
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;

    public override string Command => "mz_save";
    public override string Description => "Saves all deck grids of a MultiZGrid assembly to a directory.";
    public override string Help => "Usage: mz_save <assemblyNetEntity> <directoryPath>";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length != 2)
        {
            shell.WriteError(Help);
            return;
        }

        if (!NetEntity.TryParse(args[0], out var netEnt) ||
            !EntityManager.TryGetEntity(netEnt, out var assemblyUid) ||
            !EntityManager.HasComponent<MultiZGridComponent>(assemblyUid.Value))
        {
            shell.WriteError($"Invalid MultiZGrid assembly NetEntity '{args[0]}'.");
            return;
        }

        var saved = _zLevels.SaveMultiZAssembly(assemblyUid.Value, new ResPath(args[1]));
        shell.WriteLine($"Saved {saved} deck grid(s) to '{args[1]}'.");
    }
}

/// <summary>
/// Spawns a multi-Z ship or station from a MultiZMapPrototype into the player's current Z-network (or a new one).
/// Usage: mz_spawnship &lt;multiZMapProtoId&gt; [x] [y]
/// </summary>
[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZSpawnShipCommand : LocalizedEntityCommands
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    public override string Command => "mz_spawnship";
    public override string Description => "Spawns a MultiZMapPrototype into the current Z-network (or creates one).";
    public override string Help => "Usage: mz_spawnship <multiZMapProtoId> [x=0] [y=0]";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1 || args.Length > 3)
        {
            shell.WriteError(Help);
            return;
        }

        var protoId = new ProtoId<MultiZMapPrototype>(args[0]);
        if (!_proto.HasIndex(protoId))
        {
            shell.WriteError($"Unknown MultiZMapPrototype '{args[0]}'.");
            return;
        }

        var x = args.Length >= 2 && float.TryParse(args[1], out var px) ? px : 0f;
        var y = args.Length >= 3 && float.TryParse(args[2], out var py) ? py : 0f;

        EntityUid? targetNetwork = null;
        if (shell.Player?.AttachedEntity is { } attached &&
            EntityManager.TryGetComponent<TransformComponent>(attached, out var xform) &&
            xform.MapUid is { } mapUid &&
            _zLevels.TryGetZNetwork(mapUid, out var existingNet))
        {
            targetNetwork = existingNet.Owner;
        }

        var assembly = _zLevels.LoadMultiZPrototype(protoId, targetNetwork, new Vector2(x, y));
        if (assembly == null)
        {
            shell.WriteError($"Failed to spawn MultiZMapPrototype '{args[0]}'.");
            return;
        }

        shell.WriteLine(
            $"Spawned MultiZ '{assembly.Value.Comp.Name}' with {assembly.Value.Comp.Decks.Count} deck(s): " +
            $"Assembly={EntityManager.GetNetEntity(assembly.Value.Owner)}, Network={EntityManager.GetNetEntity(assembly.Value.Comp.NetworkUid)}");
    }
}
