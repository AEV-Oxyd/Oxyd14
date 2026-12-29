using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Administration;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Prototypes;
using Content.Shared.Administration;
using Robust.Shared.Console;
using Robust.Shared.ContentPack;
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
            !EntityManager.TryGetEntity(netEnt, out var targetUid) ||
            !_zLevels.TryResolveMultiZAssembly(targetUid.Value, out var assemblyEnt))
        {
            shell.WriteError($"Invalid MultiZGrid assembly or deck grid NetEntity '{args[0]}'.");
            return;
        }

        var assemblyUid = assemblyEnt.Owner;
        var assembly = assemblyEnt.Comp;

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

        _zLevels.AttachDeckGrid(assemblyUid, deckGridUid, depth);
        shell.WriteLine($"Attached deck {depth} (Map={mapId}, Grid={EntityManager.GetNetEntity(deckGridUid)}) to '{assembly.Name}'.");
    }
}

/// <summary>
/// Saves a MultiZGrid assembly (accepting either the assembly UID or any deck grid UID with
/// <see cref="MultiZGridDeckComponent"/>) into the folder-based Multi-Z format
/// (<c>&lt;folder&gt;/&lt;name&gt;.yml</c> + <c>&lt;folder&gt;/levels/&lt;depth&gt;.yml</c>).
/// Usage: mz_save &lt;assemblyOrGridNetEntity&gt; &lt;folderPath&gt;
/// </summary>
[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZSaveCommand : LocalizedEntityCommands
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private IResourceManager _resourceMgr = default!;

    public override string Command => "mz_save";
    public override string Description => "Saves a MultiZGrid assembly (or inferred from a deck grid UID) to a Multi-Z folder (<name>.yml + levels/<depth>.yml).";
    public override string Help => "Usage: mz_save <assemblyOrGridNetEntity> <folderPath>";

    public override CompletionResult GetCompletion(IConsoleShell shell, string[] args)
    {
        switch (args.Length)
        {
            case 1:
                var options = new List<CompletionOption>();
                var asmQuery = EntityManager.EntityQueryEnumerator<MultiZGridComponent>();
                while (asmQuery.MoveNext(out var asmUid, out var asm))
                {
                    var label = string.IsNullOrWhiteSpace(asm.Name) ? "MultiZGrid" : asm.Name;
                    options.Add(new CompletionOption(
                        EntityManager.GetNetEntity(asmUid).ToString(),
                        $"Assembly '{label}' ({asm.Decks.Count} deck(s))"));
                }

                var deckQuery = EntityManager.EntityQueryEnumerator<MultiZGridDeckComponent>();
                while (deckQuery.MoveNext(out var gridUid, out var deck))
                {
                    var gridName = EntityManager.GetComponent<MetaDataComponent>(gridUid).EntityName;
                    options.Add(new CompletionOption(
                        EntityManager.GetNetEntity(gridUid).ToString(),
                        $"Deck {deck.Depth} grid '{gridName}'"));
                }

                return CompletionResult.FromHintOptions(options, "Assembly or deck grid NetEntity");
            case 2:
                var pathOpts = CompletionHelper.UserFilePath(args[1], _resourceMgr.UserData);
                return CompletionResult.FromHintOptions(pathOpts, "Output folder path");
        }

        return CompletionResult.Empty;
    }

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length != 2)
        {
            shell.WriteError(Help);
            return;
        }

        if (!NetEntity.TryParse(args[0], out var netEnt) ||
            !EntityManager.TryGetEntity(netEnt, out var targetUid) ||
            !_zLevels.TryResolveMultiZAssembly(targetUid.Value, out var assemblyEnt))
        {
            shell.WriteError($"Entity '{args[0]}' is neither a MultiZGrid assembly nor a grid with MultiZGridDeckComponent.");
            return;
        }

        if (!_zLevels.TrySaveMultiZAssembly(assemblyEnt.Owner, new ResPath(args[1]), out var manifestPath, out var saved))
        {
            shell.WriteError($"Failed to save MultiZGrid '{assemblyEnt.Comp.Name}' to '{args[1]}'.");
            return;
        }

        shell.WriteLine(
            $"Saved MultiZGrid '{assemblyEnt.Comp.Name}' ({saved} deck(s)) to '{manifestPath}' (levels in '{manifestPath.Directory / "levels"}').");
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

/// <summary>
/// Saves the current Multi-Z map stack into the folder-based Multi-Z format
/// (<c>&lt;folder&gt;/&lt;name&gt;.yml</c> + <c>&lt;folder&gt;/levels/&lt;depth&gt;.yml</c>).
/// Usage: mz_savemap &lt;folderPath&gt;
/// </summary>
[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZSaveMapCommand : LocalizedEntityCommands
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private IResourceManager _resourceMgr = default!;

    public override string Command => "mz_savemap";
    public override string Description => "Saves the entire Multi-Z map stack into a Multi-Z folder (<name>.yml + levels/<depth>.yml).";
    public override string Help => "Usage: mz_savemap <folderPath>";

    public override CompletionResult GetCompletion(IConsoleShell shell, string[] args)
    {
        if (args.Length == 1)
        {
            var opts = CompletionHelper.UserFilePath(args[0], _resourceMgr.UserData);
            return CompletionResult.FromHintOptions(opts, "Output folder path");
        }

        return CompletionResult.Empty;
    }

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length != 1)
        {
            shell.WriteError(Help);
            return;
        }

        if (shell.Player?.AttachedEntity is not { Valid: true } entity ||
            !EntityManager.TryGetComponent<TransformComponent>(entity, out var xform) ||
            xform.MapUid is not { } mapUid)
        {
            shell.WriteError("You must be attached to an entity on a map to save.");
            return;
        }

        var path = new ResPath(args[0]);
        if (!_zLevels.TrySaveMultiZMap(mapUid, path, out var manifestPath, out var savedDecks))
        {
            shell.WriteError($"Failed to save Multi-Z map to '{path}'.");
            return;
        }

        shell.WriteLine(
            $"Saved Multi-Z map ({savedDecks} deck(s)) to '{manifestPath}' (levels in '{manifestPath.Directory / "levels"}').");
    }
}

/// <summary>
/// Loads a saved Multi-Z folder (<c>&lt;folder&gt;/&lt;name&gt;.yml</c> + <c>levels/-5..5.yml</c>)
/// or legacy single-file Multi-Z map YAML.
/// Usage: mz_loadmap &lt;path&gt; [init=false]
/// </summary>
[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZLoadMapCommand : LocalizedEntityCommands
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private IResourceManager _resourceMgr = default!;

    public override string Command => "mz_loadmap";
    public override string Description => "Loads a saved Multi-Z folder or manifest YAML as a full map stack (use mz_loadgrid to load just grids).";
    public override string Help => "Usage: mz_loadmap <folderOrManifestPath> [initialize=false]";

    public override CompletionResult GetCompletion(IConsoleShell shell, string[] args)
    {
        switch (args.Length)
        {
            case 1:
                var opts = CompletionHelper.UserFilePath(args[0], _resourceMgr.UserData)
                    .Concat(CompletionHelper.ContentFilePath(args[0], _resourceMgr));
                return CompletionResult.FromHintOptions(opts, "Multi-Z folder or manifest YAML path");
            case 2:
                return CompletionResult.FromHintOptions(["false", "true"], "Initialize maps");
        }

        return CompletionResult.Empty;
    }

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1 || args.Length > 2)
        {
            shell.WriteError(Help);
            return;
        }

        var init = args.Length == 2 && bool.TryParse(args[1], out var parsed) && parsed;
        var opts = new DeserializationOptions { InitializeMaps = init, StoreYamlUids = !init };

        if (!_zLevels.TryLoadMultiZMap(new ResPath(args[0]), out var primaryMap, out var grids, out var netUid, opts))
        {
            shell.WriteError($"Failed to load Multi-Z map from '{args[0]}'.");
            return;
        }

        shell.WriteLine(
            $"Loaded Multi-Z map '{args[0]}': PrimaryMap={primaryMap.Value.Comp.MapId}, Grids={grids.Count}, " +
            $"Network={(netUid != null ? EntityManager.GetNetEntity(netUid.Value).ToString() : "none")}");
    }
}

/// <summary>
/// Loads ONLY the Multi-Z grids/assemblies from a Multi-Z folder into the current map/Z-network
/// (or a new Z-network if run from server console) without replacing the map stack.
/// Usage: mz_loadgrid &lt;folderOrManifestPath&gt; [x=0] [y=0] [initialize=false]
/// </summary>
[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZLoadGridCommand : LocalizedEntityCommands
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private IResourceManager _resourceMgr = default!;

    public override string Command => "mz_loadgrid";
    public override string Description => "Loads just the Multi-Z grids from a Multi-Z folder into the current Z-network/map.";
    public override string Help => "Usage: mz_loadgrid <folderOrManifestPath> [x=0] [y=0] [initialize=false]";

    public override CompletionResult GetCompletion(IConsoleShell shell, string[] args)
    {
        switch (args.Length)
        {
            case 1:
                var opts = CompletionHelper.UserFilePath(args[0], _resourceMgr.UserData)
                    .Concat(CompletionHelper.ContentFilePath(args[0], _resourceMgr));
                return CompletionResult.FromHintOptions(opts, "Multi-Z folder or manifest YAML path");
            case 2:
                return CompletionResult.FromHint("X world offset (default 0)");
            case 3:
                return CompletionResult.FromHint("Y world offset (default 0)");
            case 4:
                return CompletionResult.FromHintOptions(["false", "true"], "Initialize maps");
        }

        return CompletionResult.Empty;
    }

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1 || args.Length > 4)
        {
            shell.WriteError(Help);
            return;
        }

        var x = args.Length >= 2 && float.TryParse(args[1], out var px) ? px : 0f;
        var y = args.Length >= 3 && float.TryParse(args[2], out var py) ? py : 0f;
        var init = args.Length >= 4 && bool.TryParse(args[3], out var parsedInit) && parsedInit;

        EntityUid? targetMapUid = null;
        if (shell.Player?.AttachedEntity is { Valid: true } entity &&
            EntityManager.TryGetComponent<TransformComponent>(entity, out var xform) &&
            xform.MapUid is { Valid: true } currentMapUid)
        {
            targetMapUid = currentMapUid;
        }

        var opts = new DeserializationOptions
        {
            InitializeMaps = init,
            StoreYamlUids = !init,
        };

        if (!_zLevels.TryLoadMultiZGrids(
                new ResPath(args[0]),
                targetMapUid,
                out var assemblies,
                out var grids,
                out var netUid,
                opts,
                new Vector2(x, y)))
        {
            shell.WriteError($"Failed to load Multi-Z grids from '{args[0]}'.");
            return;
        }

        var firstAsm = assemblies.Count > 0 ? EntityManager.GetNetEntity(assemblies[0].Owner).ToString() : "none";
        shell.WriteLine(
            $"Loaded {grids.Count} Multi-Z grid(s) ({assemblies.Count} assembly/assemblies, FirstAssembly={firstAsm}) " +
            $"into Network={EntityManager.GetNetEntity(netUid)} at ({x}, {y}).");
    }
}

[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZMapperUpCommand : LocalizedEntityCommands
{
    [Dependency] private ServerMappingZLevelsSystem _mappingZ = default!;

    public override string Command => "mz_up";
    public override string Description => "Moves the mapper observer up one Z-level.";
    public override string Help => "Usage: mz_up";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player?.AttachedEntity is not { Valid: true } entity)
        {
            shell.WriteError("No attached entity.");
            return;
        }

        _mappingZ.TryMoveMapperZLevel(entity, 1, out var msg);
        shell.WriteLine(msg);
    }
}

[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZMapperDownCommand : LocalizedEntityCommands
{
    [Dependency] private ServerMappingZLevelsSystem _mappingZ = default!;

    public override string Command => "mz_down";
    public override string Description => "Moves the mapper observer down one Z-level.";
    public override string Help => "Usage: mz_down";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player?.AttachedEntity is not { Valid: true } entity)
        {
            shell.WriteError("No attached entity.");
            return;
        }

        _mappingZ.TryMoveMapperZLevel(entity, -1, out var msg);
        shell.WriteLine(msg);
    }
}

[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZExpandUpCommand : LocalizedEntityCommands
{
    [Dependency] private ServerMappingZLevelsSystem _mappingZ = default!;

    public override string Command => "mz_expandup";
    public override string Description => "Expands the current grid upward by creating an aligned Z+1 deck.";
    public override string Help => "Usage: mz_expandup";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player?.AttachedEntity is not { Valid: true } entity)
        {
            shell.WriteError("No attached entity.");
            return;
        }

        _mappingZ.TryExpandGridForMapper(entity, 1, null, out _, out var msg);
        shell.WriteLine(msg);
    }
}

[AdminCommand(AdminFlags.Mapping | AdminFlags.Server)]
public sealed partial class MultiZExpandDownCommand : LocalizedEntityCommands
{
    [Dependency] private ServerMappingZLevelsSystem _mappingZ = default!;

    public override string Command => "mz_expanddown";
    public override string Description => "Expands the current grid downward by creating an aligned Z-1 deck.";
    public override string Help => "Usage: mz_expanddown";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player?.AttachedEntity is not { Valid: true } entity)
        {
            shell.WriteError("No attached entity.");
            return;
        }

        _mappingZ.TryExpandGridForMapper(entity, -1, null, out _, out var msg);
        shell.WriteLine(msg);
    }
}
