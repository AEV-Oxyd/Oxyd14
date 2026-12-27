using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared.Atmos.Components;
using Content.Shared.Light.Components;
using Content.Shared.Parallax;
using Robust.Shared.ContentPack;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._Oxyd.ZLevels.Systems;

public sealed partial class ServerZLevelsSystem
{
    [Dependency] private SharedZStairSystem _stairs = default!;
    [Dependency] private SharedZLadderSystem _ladders = default!;
    [Dependency] private IResourceManager _resMan = default!;

    private const string MultiZFolderFormatId = "multiz-v2";
    private const string MultiZLevelsSubfolder = "levels";

    private sealed class MultiZManifestData
    {
        public string Name = string.Empty;
        public string Kind = "map";
        public int PrimaryDepth;
        public Dictionary<int, MultiZManifestLevel> Levels = new();
        public List<MultiZManifestAssembly> Assemblies = new();
    }

    private sealed class MultiZManifestLevel
    {
        public int Depth;
        public string? Name;
        public string? File;
        public string? Parallax;
        public bool SpaceLight;
        public Color? AmbientLight;
        public bool? MapAtmosSpace;
    }

    private sealed class MultiZManifestAssembly
    {
        public string Name = string.Empty;
        public bool IsShip;
        public int MasterDepth;
        public int OriginDepth;
        public Vector2 Position;
        public float Rotation;
        public Dictionary<int, MultiZManifestDeck> Decks = new();
    }

    private sealed class MultiZManifestDeck
    {
        public int Depth;
        public string File = string.Empty;
        public bool ImplicitCeiling;
        public Vector2 Position;
        public float Rotation;
        public bool HasTransform;
    }

    /// <summary>
    /// Collects the complete set of serialization roots for a Multi-Z map stack:
    /// the <see cref="ZMapNetworkComponent"/> entity, every valid Z-level map in the network,
    /// and every <see cref="MultiZGridComponent"/> assembly bound to that network.
    /// Falls back to just <c>{ mapOrNetworkUid }</c> for standard single-Z maps.
    /// </summary>
    public HashSet<EntityUid> CollectMultiZSerializationRoots(EntityUid mapOrNetworkUid)
    {
        var roots = new HashSet<EntityUid>();
        if (!Exists(mapOrNetworkUid))
            return roots;

        if (!TryGetZNetwork(mapOrNetworkUid, out var network))
        {
            roots.Add(mapOrNetworkUid);
            return roots;
        }

        roots.Add(network.Owner);

        foreach (var mapUid in network.Comp.ZLevels.Values)
        {
            if (Exists(mapUid))
                roots.Add(mapUid);
        }

        var assemblyQuery = EntityQueryEnumerator<MultiZGridComponent>();
        while (assemblyQuery.MoveNext(out var assemblyUid, out var assembly))
        {
            if (assembly.NetworkUid == network.Owner && Exists(assemblyUid))
                roots.Add(assemblyUid);
        }

        return roots;
    }

    /// <summary>
    /// Serializes an entire Multi-Z map stack (or single map) into a single self-contained YAML string
    /// preserving all cross-Z entity UID references (networks, maps, decks, stairs, ladders).
    /// Used by client-side Mapping Mode Ctrl+S single-stream download.
    /// </summary>
    public bool TrySerializeMultiZMapToYaml(EntityUid mapOrNetworkUid, [NotNullWhen(true)] out string? yaml)
    {
        yaml = null;
        var roots = CollectMultiZSerializationRoots(mapOrNetworkUid);
        if (roots.Count == 0)
            return false;

        var isMultiZ = roots.Count > 1;
        var opts = SerializationOptions.Default with
        {
            Category = isMultiZ ? FileCategory.Save : FileCategory.Map,
            ExpectPreInit = !isMultiZ && LifeStage(mapOrNetworkUid) < EntityLifeStage.MapInitialized,
        };

        var (data, _) = _mapLoader.SerializeEntitiesRecursive(roots, opts);
        var document = new YamlDocument(data.ToYaml());
        var stream = new YamlStream { document };
        var writer = new StringWriter();
        stream.Save(new YamlMappingFix(new Emitter(writer)), false);
        yaml = writer.ToString();
        return true;
    }

    /// <summary>
    /// Resolves a <see cref="MultiZGridComponent"/> assembly from either the assembly entity itself
    /// or any member deck grid entity carrying <see cref="MultiZGridDeckComponent"/>.
    /// </summary>
    public bool TryResolveMultiZAssembly(EntityUid entityUid, out Entity<MultiZGridComponent> assembly)
    {
        assembly = default;
        if (!Exists(entityUid))
            return false;

        if (MultiZGridQuery.TryComp(entityUid, out var directComp))
        {
            assembly = (entityUid, directComp);
            return true;
        }

        if (TryGetMultiZAssembly(entityUid, out var resolved))
        {
            assembly = resolved;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Saves a <see cref="MultiZGridComponent"/> assembly (or inferred from a member deck grid UID)
    /// into the folder-based Multi-Z format:
    /// <c>&lt;folder&gt;/&lt;name&gt;.yml</c> for Z-data and <c>&lt;folder&gt;/levels/&lt;depth&gt;.yml</c>
    /// for each deck grid (e.g. <c>-5.yml</c> .. <c>5.yml</c>).
    /// </summary>
    public bool TrySaveMultiZAssembly(
        EntityUid assemblyOrGridUid,
        ResPath targetPath,
        out ResPath manifestPath,
        out int savedDecks)
    {
        manifestPath = default;
        savedDecks = 0;

        if (!TryResolveMultiZAssembly(assemblyOrGridUid, out var assemblyEnt))
            return false;

        var assembly = assemblyEnt.Comp;
        if (assembly.Decks.Count == 0)
            return false;

        if (!TryPrepareSaveLayout(targetPath, assembly.Name, out var folderPath, out var mapName, out manifestPath, out var levelsDir))
            return false;

        assembly.RebuildSortedDecks();

        var manifest = new MultiZManifestData
        {
            Name = string.IsNullOrWhiteSpace(assembly.Name) ? mapName : assembly.Name,
            Kind = "grid",
            PrimaryDepth = assembly.OriginDepth,
        };

        var masterPos = Vector2.Zero;
        var masterRot = Angle.Zero;
        var masterDepth = assembly.OriginDepth;
        if (Exists(assembly.MasterDeck))
        {
            (masterPos, masterRot) = TransformSys.GetWorldPositionRotation(assembly.MasterDeck);
            if (MultiZDeckQuery.TryComp(assembly.MasterDeck, out var masterDeckComp))
                masterDepth = masterDeckComp.Depth;
        }
        else if (assembly.SortedDecks.Count > 0)
        {
            masterDepth = assembly.SortedDecks[0].Depth;
            (masterPos, masterRot) = TransformSys.GetWorldPositionRotation(assembly.SortedDecks[0].GridUid);
        }

        manifest.PrimaryDepth = masterDepth;

        var manifestAsm = new MultiZManifestAssembly
        {
            Name = manifest.Name,
            IsShip = assembly.IsShip,
            MasterDepth = masterDepth,
            OriginDepth = assembly.OriginDepth,
            Position = masterPos,
            Rotation = (float) masterRot.Theta,
        };

        foreach (var (depth, gridUid) in assembly.SortedDecks)
        {
            if (!Exists(gridUid) || TerminatingOrDeleted(gridUid))
                continue;

            var relFile = $"{MultiZLevelsSubfolder}/{depth}.yml";
            var fullDeckPath = levelsDir / $"{depth}.yml";

            if (!_mapLoader.TrySaveGrid(gridUid, fullDeckPath))
            {
                Log.Error($"Failed to save Multi-Z deck {depth} grid {ToPrettyString(gridUid)} to '{fullDeckPath}'.");
                continue;
            }

            savedDecks++;

            var (gridPos, gridRot) = TransformSys.GetWorldPositionRotation(gridUid);
            var implicitCeiling = MultiZDeckQuery.TryComp(gridUid, out var deckComp) && deckComp.ImplicitCeiling;

            manifestAsm.Decks[depth] = new MultiZManifestDeck
            {
                Depth = depth,
                File = relFile,
                ImplicitCeiling = implicitCeiling,
                Position = gridPos,
                Rotation = (float) gridRot.Theta,
                HasTransform = true,
            };

            string? deckName = null;
            if (XformQuery.TryComp(gridUid, out var gxform) &&
                gxform.MapUid is { Valid: true } deckMapUid &&
                ZMapQuery.TryComp(deckMapUid, out var zMap))
            {
                deckName = zMap.DeckName;
            }

            manifest.Levels[depth] = new MultiZManifestLevel
            {
                Depth = depth,
                Name = deckName,
                File = relFile,
            };
        }

        if (savedDecks == 0)
            return false;

        manifest.Assemblies.Add(manifestAsm);
        return TryWriteManifestYaml(manifestPath, manifest);
    }

    /// <summary>
    /// Saves an entire Multi-Z map stack into the folder-based Multi-Z format:
    /// <c>&lt;folder&gt;/&lt;name&gt;.yml</c> + <c>&lt;folder&gt;/levels/&lt;depth&gt;.yml</c> (<c>-5</c>.. <c>5</c>).
    /// Falls back to standard single-map saving for non-Multi-Z maps.
    /// </summary>
    public bool TrySaveMultiZMap(EntityUid mapOrNetworkUid, ResPath targetPath)
    {
        return TrySaveMultiZMap(mapOrNetworkUid, targetPath, out _, out _);
    }

    /// <summary>
    /// Saves an entire Multi-Z map stack into the folder-based Multi-Z format, returning the manifest path
    /// and number of saved deck grid files.
    /// </summary>
    public bool TrySaveMultiZMap(
        EntityUid mapOrNetworkUid,
        ResPath targetPath,
        out ResPath manifestPath,
        out int savedDecks)
    {
        manifestPath = targetPath;
        savedDecks = 0;

        if (!Exists(mapOrNetworkUid))
            return false;

        if (!TryGetZNetwork(mapOrNetworkUid, out var network))
        {
            if (!HasComp<MapComponent>(mapOrNetworkUid))
                return false;

            var singlePath = targetPath.ToRootedPath();
            if (_resMan.UserData.IsDir(singlePath))
            {
                var fallbackName = string.IsNullOrWhiteSpace(singlePath.Filename) ? "map" : singlePath.Filename;
                singlePath = singlePath / $"{fallbackName}.yml";
            }
            else if (!singlePath.Extension.Equals("yml", StringComparison.OrdinalIgnoreCase))
            {
                singlePath = singlePath.WithName($"{singlePath.Filename}.yml");
            }

            manifestPath = singlePath;
            return _mapLoader.TrySaveMap(mapOrNetworkUid, singlePath);
        }

        // Collect all assemblies bound to this Z-network.
        var assemblies = new List<Entity<MultiZGridComponent>>();
        var asmQuery = EntityQueryEnumerator<MultiZGridComponent>();
        while (asmQuery.MoveNext(out var asmUid, out var asmComp))
        {
            if (asmComp.NetworkUid == network.Owner && Exists(asmUid) && !TerminatingOrDeleted(asmUid))
            {
                asmComp.RebuildSortedDecks();
                assemblies.Add((asmUid, asmComp));
            }
        }

        var defaultName = assemblies.Count > 0 && !string.IsNullOrWhiteSpace(assemblies[0].Comp.Name)
            ? assemblies[0].Comp.Name
            : "multiz";

        if (!TryPrepareSaveLayout(targetPath, defaultName, out _, out var mapName, out manifestPath, out var levelsDir))
            return false;

        var primaryDepth = ZMapQuery.TryComp(mapOrNetworkUid, out var callerZMap)
            ? callerZMap.Depth
            : (network.Comp.ZLevels.ContainsKey(0) ? 0 : network.Comp.MinDepth);

        var manifest = new MultiZManifestData
        {
            Name = mapName,
            Kind = "map",
            PrimaryDepth = primaryDepth,
        };

        // Record all Z-level maps & environment metadata.
        var sortedMapDepths = new List<int>(network.Comp.ZLevels.Keys);
        sortedMapDepths.Sort();
        var mapUidByDepth = new Dictionary<int, EntityUid>();

        foreach (var depth in sortedMapDepths)
        {
            var mapUid = network.Comp.ZLevels[depth];
            if (!Exists(mapUid) || TerminatingOrDeleted(mapUid))
                continue;

            mapUidByDepth[depth] = mapUid;

            var levelEntry = new MultiZManifestLevel
            {
                Depth = depth,
                Name = ZMapQuery.TryComp(mapUid, out var zMap) ? zMap.DeckName : null,
                SpaceLight = HasComp<SpaceLightComponent>(mapUid),
            };

            if (TryComp<ParallaxComponent>(mapUid, out var parallax))
                levelEntry.Parallax = parallax.Parallax;

            if (!levelEntry.SpaceLight && TryComp<MapLightComponent>(mapUid, out var mapLight))
                levelEntry.AmbientLight = mapLight.AmbientLightColor;

            if (TryComp<MapAtmosphereComponent>(mapUid, out var mapAtmos))
                levelEntry.MapAtmosSpace = mapAtmos.Space;

            manifest.Levels[depth] = levelEntry;
        }

        var savedGridUids = new HashSet<EntityUid>();
        var usedDepthFilenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Save all MultiZGrid assemblies. Primary assembly decks save cleanly as levels/{depth}.yml.
        for (var asmIdx = 0; asmIdx < assemblies.Count; asmIdx++)
        {
            var (_, asmComp) = assemblies[asmIdx];
            var masterPos = Vector2.Zero;
            var masterRot = Angle.Zero;
            var masterDepth = asmComp.OriginDepth;

            if (Exists(asmComp.MasterDeck))
            {
                (masterPos, masterRot) = TransformSys.GetWorldPositionRotation(asmComp.MasterDeck);
                if (MultiZDeckQuery.TryComp(asmComp.MasterDeck, out var masterDeck))
                    masterDepth = masterDeck.Depth;
            }
            else if (asmComp.SortedDecks.Count > 0)
            {
                masterDepth = asmComp.SortedDecks[0].Depth;
                (masterPos, masterRot) = TransformSys.GetWorldPositionRotation(asmComp.SortedDecks[0].GridUid);
            }

            var manifestAsm = new MultiZManifestAssembly
            {
                Name = string.IsNullOrWhiteSpace(asmComp.Name) ? mapName : asmComp.Name,
                IsShip = asmComp.IsShip,
                MasterDepth = masterDepth,
                OriginDepth = asmComp.OriginDepth,
                Position = masterPos,
                Rotation = (float) masterRot.Theta,
            };

            foreach (var (depth, gridUid) in asmComp.SortedDecks)
            {
                if (!Exists(gridUid) || TerminatingOrDeleted(gridUid))
                    continue;

                var fileName = AllocateLevelFileName(depth, asmIdx, usedDepthFilenames);
                var relFile = $"{MultiZLevelsSubfolder}/{fileName}";
                var fullDeckPath = levelsDir / fileName;

                if (!_mapLoader.TrySaveGrid(gridUid, fullDeckPath))
                {
                    Log.Error($"Failed to save Multi-Z deck {depth} grid {ToPrettyString(gridUid)} to '{fullDeckPath}'.");
                    continue;
                }

                savedGridUids.Add(gridUid);
                savedDecks++;

                var (gridPos, gridRot) = TransformSys.GetWorldPositionRotation(gridUid);
                var implicitCeiling = MultiZDeckQuery.TryComp(gridUid, out var deckComp) && deckComp.ImplicitCeiling;

                manifestAsm.Decks[depth] = new MultiZManifestDeck
                {
                    Depth = depth,
                    File = relFile,
                    ImplicitCeiling = implicitCeiling,
                    Position = gridPos,
                    Rotation = (float) gridRot.Theta,
                    HasTransform = true,
                };

                if (manifest.Levels.TryGetValue(depth, out var lvl) && string.IsNullOrEmpty(lvl.File))
                    lvl.File = relFile;
            }

            if (manifestAsm.Decks.Count > 0)
                manifest.Assemblies.Add(manifestAsm);
        }

        // Also save any loose (non-assembly) grids sitting on Z-level maps so nothing is lost.
        var looseIdx = assemblies.Count;
        foreach (var (depth, mapUid) in mapUidByDepth)
        {
            if (!TryComp<MapComponent>(mapUid, out var mapComp))
                continue;

            var gridQuery = EntityQueryEnumerator<MapGridComponent, TransformComponent>();
            while (gridQuery.MoveNext(out var gridUid, out _, out var gxform))
            {
                if (gxform.MapID != mapComp.MapId || HasComp<MapComponent>(gridUid) || savedGridUids.Contains(gridUid))
                    continue;

                var fileName = AllocateLevelFileName(depth, looseIdx++, usedDepthFilenames);
                var relFile = $"{MultiZLevelsSubfolder}/{fileName}";
                var fullDeckPath = levelsDir / fileName;

                if (!_mapLoader.TrySaveGrid(gridUid, fullDeckPath))
                {
                    Log.Error($"Failed to save loose grid {ToPrettyString(gridUid)} on depth {depth} to '{fullDeckPath}'.");
                    continue;
                }

                savedGridUids.Add(gridUid);
                savedDecks++;

                var (gridPos, gridRot) = TransformSys.GetWorldPositionRotation(gridUid);
                var looseAsm = new MultiZManifestAssembly
                {
                    Name = MetaData(gridUid).EntityName,
                    IsShip = false,
                    MasterDepth = depth,
                    OriginDepth = depth,
                    Position = gridPos,
                    Rotation = (float) gridRot.Theta,
                };
                looseAsm.Decks[depth] = new MultiZManifestDeck
                {
                    Depth = depth,
                    File = relFile,
                    ImplicitCeiling = false,
                    Position = gridPos,
                    Rotation = (float) gridRot.Theta,
                    HasTransform = true,
                };
                manifest.Assemblies.Add(looseAsm);

                if (manifest.Levels.TryGetValue(depth, out var lvl) && string.IsNullOrEmpty(lvl.File))
                    lvl.File = relFile;
            }
        }

        return TryWriteManifestYaml(manifestPath, manifest);
    }

    /// <summary>
    /// Loads a saved Multi-Z folder (<c>&lt;folder&gt;/&lt;name&gt;.yml</c> + <c>levels/-5..5.yml</c>)
    /// or legacy single-file Multi-Z map YAML, restoring all Z-level maps, <see cref="ZMapNetworkComponent"/>,
    /// <see cref="MultiZGridComponent"/> assemblies, global PVS overrides, and cross-deck links.
    /// </summary>
    public bool TryLoadMultiZMap(
        ResPath path,
        [NotNullWhen(true)] out Entity<MapComponent>? primaryMap,
        [NotNullWhen(true)] out HashSet<Entity<MapGridComponent>>? allGrids,
        out EntityUid? networkUid,
        DeserializationOptions? deserializationOptions = null,
        Vector2 offset = default,
        Angle rotation = default,
        int preferredPrimaryDepth = 0)
    {
        primaryMap = null;
        allGrids = null;
        networkUid = null;

        if (TryLoadManifestFromPath(path, out var manifestDir, out var manifest))
        {
            return TryLoadMultiZFolderAsMap(
                manifestDir,
                manifest,
                deserializationOptions ?? DeserializationOptions.Default,
                offset,
                rotation,
                preferredPrimaryDepth,
                out primaryMap,
                out allGrids,
                out networkUid);
        }

        var loadOpts = new MapLoadOptions
        {
            Offset = offset,
            Rotation = rotation,
            DeserializationOptions = deserializationOptions ?? DeserializationOptions.Default,
        };

        if (!_mapLoader.TryLoadGeneric(path, out var result, loadOpts))
            return false;

        if (result.Maps.Count == 0)
        {
            Log.Warning($"Failed to load Multi-Z map '{path}': file contains no maps (category: {result.Category}).");
            CleanupFailedLoadResult(result);
            return false;
        }

        if (!FinalizeLoadedMultiZResult(result, preferredPrimaryDepth, out primaryMap, out allGrids, out networkUid))
        {
            CleanupFailedLoadResult(result);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Loads ONLY the Multi-Z grid assemblies (and their deck grids from <c>levels/*.yml</c>) into an existing
    /// Z-network or map (promoting a single-Z map into a Z-network at Depth 0 if needed, or creating a new network
    /// if <paramref name="targetMapOrNetworkUid"/> is null).
    /// </summary>
    public bool TryLoadMultiZGrids(
        ResPath path,
        EntityUid? targetMapOrNetworkUid,
        out List<Entity<MultiZGridComponent>> assemblies,
        out HashSet<Entity<MapGridComponent>> allGrids,
        out EntityUid networkUid,
        DeserializationOptions? deserializationOptions = null,
        Vector2 offset = default,
        Angle rotation = default)
    {
        assemblies = new List<Entity<MultiZGridComponent>>();
        allGrids = new HashSet<Entity<MapGridComponent>>();
        networkUid = EntityUid.Invalid;

        if (!TryLoadManifestFromPath(path, out var manifestDir, out var manifest))
            return false;

        var opts = deserializationOptions ?? DeserializationOptions.Default;
        var runMapInit = opts.InitializeMaps;
        var pauseMaps = opts.PauseMaps;

        EntityUid? templateMapUid = null;
        if (targetMapOrNetworkUid is { Valid: true } target && Exists(target))
        {
            if (TryGetZNetwork(target, out var existingNet))
            {
                networkUid = existingNet.Owner;
                if (HasComp<MapComponent>(target))
                    templateMapUid = target;
                else if (existingNet.Comp.TryGetMapAtDepth(0, out var d0))
                    templateMapUid = d0;
            }
            else if (TryComp<MapComponent>(target, out var singleMapComp))
            {
                var net = CreateZNetwork();
                networkUid = net.Owner;
                AddMapToNetwork(networkUid, target, 0, "Deck 0");
                templateMapUid = target;
                runMapInit = MapSys.IsInitialized(singleMapComp.MapId);
                pauseMaps = MapSys.IsPaused(singleMapComp.MapId);
            }
        }

        if (!networkUid.IsValid())
        {
            var net = CreateZNetwork();
            networkUid = net.Owner;
        }

        var loadedEntities = new List<EntityUid>();
        if (!LoadManifestAssembliesIntoNetwork(
                manifestDir,
                manifest,
                networkUid,
                templateMapUid,
                opts,
                runMapInit,
                pauseMaps,
                offset,
                rotation,
                assemblies,
                allGrids,
                loadedEntities))
        {
            return false;
        }

        RelinkStairsAndLaddersOnGrids(allGrids);
        return allGrids.Count > 0;
    }

    /// <summary>
    /// Convenience overload of <see cref="TryLoadMultiZGrids"/> targeting an existing <see cref="MapId"/>.
    /// </summary>
    public bool TryLoadMultiZGridsIntoMap(
        MapId targetMapId,
        ResPath path,
        out List<Entity<MultiZGridComponent>> assemblies,
        out HashSet<Entity<MapGridComponent>> allGrids,
        out EntityUid networkUid,
        DeserializationOptions? deserializationOptions = null,
        Vector2 offset = default,
        Angle rotation = default)
    {
        EntityUid? mapUid = MapSys.TryGetMap(targetMapId, out var resolved) ? resolved.Value : null;
        return TryLoadMultiZGrids(
            path,
            mapUid,
            out assemblies,
            out allGrids,
            out networkUid,
            deserializationOptions,
            offset,
            rotation);
    }

    /// <summary>
    /// TextReader overload of <see cref="TryLoadMultiZMap"/>.
    /// </summary>
    public bool TryLoadMultiZMap(
        TextReader reader,
        string source,
        [NotNullWhen(true)] out Entity<MapComponent>? primaryMap,
        [NotNullWhen(true)] out HashSet<Entity<MapGridComponent>>? allGrids,
        out EntityUid? networkUid,
        DeserializationOptions? deserializationOptions = null,
        Vector2 offset = default,
        Angle rotation = default,
        int preferredPrimaryDepth = 0)
    {
        primaryMap = null;
        allGrids = null;
        networkUid = null;

        var loadOpts = new MapLoadOptions
        {
            Offset = offset,
            Rotation = rotation,
            DeserializationOptions = deserializationOptions ?? DeserializationOptions.Default,
        };

        if (!_mapLoader.TryLoadGeneric(reader, source, out var result, loadOpts))
            return false;

        if (result.Maps.Count == 0)
        {
            Log.Warning($"Failed to load Multi-Z map '{source}': file contains no maps (category: {result.Category}).");
            CleanupFailedLoadResult(result);
            return false;
        }

        if (!FinalizeLoadedMultiZResult(result, preferredPrimaryDepth, out primaryMap, out allGrids, out networkUid))
        {
            CleanupFailedLoadResult(result);
            return false;
        }

        return true;
    }

    private bool TryLoadMultiZFolderAsMap(
        ResPath manifestDir,
        MultiZManifestData manifest,
        DeserializationOptions opts,
        Vector2 offset,
        Angle rotation,
        int preferredPrimaryDepth,
        [NotNullWhen(true)] out Entity<MapComponent>? primaryMap,
        [NotNullWhen(true)] out HashSet<Entity<MapGridComponent>>? allGrids,
        out EntityUid? networkUid)
    {
        primaryMap = null;
        allGrids = new HashSet<Entity<MapGridComponent>>();
        networkUid = null;

        var net = CreateZNetwork();
        networkUid = net.Owner;

        var createdMaps = new Dictionary<int, Entity<MapComponent>>();
        var runMapInit = opts.InitializeMaps;
        var pauseMaps = opts.PauseMaps;

        var sortedLevelDepths = new List<int>(manifest.Levels.Keys);
        sortedLevelDepths.Sort();

        foreach (var depth in sortedLevelDepths)
        {
            var lvl = manifest.Levels[depth];
            var zMap = EnsureMapAtDepth(net.Owner, depth, lvl.Name, runMapInit: runMapInit);
            var mapComp = Comp<MapComponent>(zMap.Owner);

            if (pauseMaps)
                MapSys.SetPaused(mapComp.MapId, true);

            ApplyLevelEnvironment(zMap.Owner, mapComp.MapId, lvl);
            createdMaps[depth] = (zMap.Owner, mapComp);
        }

        var assemblies = new List<Entity<MultiZGridComponent>>();
        var loadedEntities = new List<EntityUid>();
        LoadManifestAssembliesIntoNetwork(
            manifestDir,
            manifest,
            net.Owner,
            templateMapUid: null,
            opts,
            runMapInit,
            pauseMaps,
            offset,
            rotation,
            assemblies,
            allGrids,
            loadedEntities);

        // Include any maps created on demand by assembly decks that weren't explicitly listed in levels:
        foreach (var (depth, mapUid) in net.Comp.ZLevels)
        {
            if (!createdMaps.ContainsKey(depth) && TryComp<MapComponent>(mapUid, out var mapComp))
                createdMaps[depth] = (mapUid, mapComp);
        }

        if (createdMaps.Count == 0)
        {
            Del(net.Owner);
            networkUid = null;
            allGrids = null;
            return false;
        }

        RelinkStairsAndLaddersOnGrids(allGrids);

        if (createdMaps.TryGetValue(preferredPrimaryDepth, out var preferred))
            primaryMap = preferred;
        else if (createdMaps.TryGetValue(manifest.PrimaryDepth, out var manifestPrimary))
            primaryMap = manifestPrimary;
        else if (createdMaps.TryGetValue(0, out var depthZero))
            primaryMap = depthZero;
        else
        {
            foreach (var mapEnt in createdMaps.Values)
            {
                primaryMap = mapEnt;
                break;
            }
        }

        return primaryMap != null;
    }

    private bool LoadManifestAssembliesIntoNetwork(
        ResPath manifestDir,
        MultiZManifestData manifest,
        EntityUid networkUid,
        EntityUid? templateMapUid,
        DeserializationOptions opts,
        bool runMapInit,
        bool pauseMaps,
        Vector2 offset,
        Angle rotation,
        List<Entity<MultiZGridComponent>> outAssemblies,
        HashSet<Entity<MapGridComponent>> outGrids,
        List<EntityUid> loadedEntities)
    {
        var assemblySpecs = manifest.Assemblies;

        // If a hand-authored manifest only defines `levels:` with files and no `assemblies:` block,
        // synthesize a single assembly from the levels.
        if (assemblySpecs.Count == 0 && manifest.Levels.Count > 0)
        {
            var synth = new MultiZManifestAssembly
            {
                Name = manifest.Name,
                IsShip = false,
                MasterDepth = manifest.PrimaryDepth,
                OriginDepth = manifest.PrimaryDepth,
            };

            foreach (var (depth, lvl) in manifest.Levels)
            {
                if (string.IsNullOrWhiteSpace(lvl.File))
                    continue;

                synth.Decks[depth] = new MultiZManifestDeck
                {
                    Depth = depth,
                    File = lvl.File,
                };
            }

            if (synth.Decks.Count > 0)
                assemblySpecs = new List<MultiZManifestAssembly> { synth };
        }

        var loadedAny = false;
        foreach (var asmSpec in assemblySpecs)
        {
            if (asmSpec.Decks.Count == 0)
                continue;

            var asmEnt = CreateMultiZGridAssembly(networkUid, asmSpec.IsShip, asmSpec.Name);
            asmEnt.Comp.OriginDepth = asmSpec.OriginDepth;
            loadedEntities.Add(asmEnt.Owner);

            var sortedDepths = new List<int>(asmSpec.Decks.Keys);
            sortedDepths.Sort();

            var asmLoadedCount = 0;
            foreach (var depth in sortedDepths)
            {
                var deckSpec = asmSpec.Decks[depth];
                if (string.IsNullOrWhiteSpace(deckSpec.File))
                    continue;

                string? deckName = null;
                if (manifest.Levels.TryGetValue(depth, out var lvlSpec))
                    deckName = lvlSpec.Name;

                var existedBefore = TryGetMapAtDepth(networkUid, depth, out _);
                var zMap = EnsureMapAtDepth(networkUid, depth, deckName, runMapInit: runMapInit);
                var mapComp = Comp<MapComponent>(zMap.Owner);

                if (!existedBefore)
                {
                    if (pauseMaps)
                        MapSys.SetPaused(mapComp.MapId, true);

                    if (templateMapUid is { Valid: true } tmpl && Exists(tmpl))
                        CopyMapEnvironmentToSibling(tmpl, zMap.Owner, mapComp.MapId);
                    else if (lvlSpec != null)
                        ApplyLevelEnvironment(zMap.Owner, mapComp.MapId, lvlSpec);
                }

                var deckPath = ResolveDeckPath(manifestDir, deckSpec.File);
                var deckPos = offset + (deckSpec.HasTransform ? deckSpec.Position : asmSpec.Position);
                var deckRot = rotation + new Angle(deckSpec.HasTransform ? deckSpec.Rotation : asmSpec.Rotation);

                if (!_mapLoader.TryLoadGrid(mapComp.MapId, deckPath, out var loadedGrid, opts, deckPos, deckRot) ||
                    loadedGrid == null)
                {
                    Log.Error($"Failed to load Multi-Z deck {depth} grid '{deckPath}' from '{manifestDir}'.");
                    continue;
                }

                var isMaster = depth == asmSpec.MasterDepth;
                var deckEnt = AttachDeckGrid(asmEnt.Owner, loadedGrid.Value.Owner, depth, makeMaster: isMaster);
                if (deckSpec.ImplicitCeiling)
                {
                    deckEnt.Comp.ImplicitCeiling = true;
                    Dirty(deckEnt);
                }

                outGrids.Add(loadedGrid.Value);
                loadedEntities.Add(loadedGrid.Value.Owner);
                asmLoadedCount++;
                loadedAny = true;
            }

            if (asmLoadedCount > 0)
            {
                outAssemblies.Add(asmEnt);
            }
            else
            {
                Del(asmEnt.Owner);
            }
        }

        return loadedAny;
    }

    private void ApplyLevelEnvironment(EntityUid mapUid, MapId mapId, MultiZManifestLevel level)
    {
        if (level.SpaceLight)
        {
            _spaceLight.ApplySpaceLightToMap(mapUid, mapId);
        }
        else if (level.AmbientLight is { } amb)
        {
            var mapLight = EnsureComp<MapLightComponent>(mapUid);
            mapLight.AmbientLightColor = amb;
            Dirty(mapUid, mapLight);
        }

        if (!string.IsNullOrWhiteSpace(level.Parallax))
        {
            var parallax = EnsureComp<ParallaxComponent>(mapUid);
            parallax.Parallax = level.Parallax;
            Dirty(mapUid, parallax);
        }

        if (level.MapAtmosSpace is { } isSpace)
        {
            _atmos.SetMapAtmosphere(mapUid, isSpace, new Content.Shared.Atmos.GasMixture());
        }
    }

    private void RelinkStairsAndLaddersOnGrids(HashSet<Entity<MapGridComponent>> grids)
    {
        foreach (var gridEnt in grids)
        {
            if (!XformQuery.TryComp(gridEnt.Owner, out var gridXform))
                continue;

            var childEnum = gridXform.ChildEnumerator;
            while (childEnum.MoveNext(out var child))
            {
                if (TryComp<ZStairComponent>(child, out var stair))
                    _stairs.TryAutoLink((child, stair));
                else if (TryComp<ZLadderComponent>(child, out var ladder))
                    _ladders.TryAutoLink((child, ladder));
            }
        }
    }

    private bool TryPrepareSaveLayout(
        ResPath rawPath,
        string fallbackName,
        out ResPath folderPath,
        out string mapName,
        out ResPath manifestPath,
        out ResPath levelsDir)
    {
        folderPath = default;
        mapName = string.Empty;
        manifestPath = default;
        levelsDir = default;

        var normalized = rawPath.ToString().Replace('\\', '/').Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        var resPath = new ResPath(normalized).ToRootedPath();
        if (resPath.Extension.Equals("yml", StringComparison.OrdinalIgnoreCase))
        {
            mapName = resPath.FilenameWithoutExtension;
            if (string.IsNullOrWhiteSpace(mapName))
                mapName = string.IsNullOrWhiteSpace(fallbackName) ? "multiz" : fallbackName;

            var parentDir = resPath.Directory;
            if (parentDir != ResPath.Root &&
                parentDir.Filename.Equals(mapName, StringComparison.OrdinalIgnoreCase))
            {
                folderPath = parentDir;
            }
            else
            {
                folderPath = parentDir / mapName;
            }
        }
        else
        {
            folderPath = resPath;
            mapName = folderPath.Filename;
            if (string.IsNullOrWhiteSpace(mapName))
                mapName = string.IsNullOrWhiteSpace(fallbackName) ? "multiz" : fallbackName;
        }

        manifestPath = folderPath / $"{mapName}.yml";
        levelsDir = folderPath / MultiZLevelsSubfolder;

        try
        {
            _resMan.UserData.CreateDir(folderPath);
            _resMan.UserData.CreateDir(levelsDir);
            return true;
        }
        catch (Exception e)
        {
            Log.Error($"Failed to create Multi-Z save directories '{folderPath}' / '{levelsDir}': {e}");
            return false;
        }
    }

    private static string AllocateLevelFileName(int depth, int assemblyIndex, HashSet<string> usedNames)
    {
        var primary = $"{depth}.yml";
        if (usedNames.Add(primary))
            return primary;

        var suffixed = $"{assemblyIndex}_{depth}.yml";
        var counter = assemblyIndex;
        while (!usedNames.Add(suffixed))
        {
            counter++;
            suffixed = $"{counter}_{depth}.yml";
        }

        return suffixed;
    }

    private bool TryWriteManifestYaml(ResPath manifestPath, MultiZManifestData manifest)
    {
        var root = new YamlMappingNode
        {
            { "format", MultiZFolderFormatId },
            { "name", manifest.Name },
            { "kind", manifest.Kind },
            { "primaryDepth", manifest.PrimaryDepth.ToString(CultureInfo.InvariantCulture) },
        };

        var levelsNode = new YamlMappingNode();
        var sortedLevels = new List<int>(manifest.Levels.Keys);
        sortedLevels.Sort();
        foreach (var depth in sortedLevels)
        {
            var lvl = manifest.Levels[depth];
            var lvlNode = new YamlMappingNode();
            if (!string.IsNullOrWhiteSpace(lvl.Name))
                lvlNode.Add("name", lvl.Name);
            if (!string.IsNullOrWhiteSpace(lvl.File))
                lvlNode.Add("file", lvl.File);
            if (!string.IsNullOrWhiteSpace(lvl.Parallax))
                lvlNode.Add("parallax", lvl.Parallax);
            if (lvl.SpaceLight)
                lvlNode.Add("spaceLight", "true");
            if (lvl.AmbientLight is { } amb)
                lvlNode.Add("ambientLight", amb.ToHex());
            if (lvl.MapAtmosSpace is { } isSpace)
                lvlNode.Add("mapAtmosSpace", isSpace ? "true" : "false");

            levelsNode.Add(depth.ToString(CultureInfo.InvariantCulture), lvlNode);
        }

        root.Add("levels", levelsNode);

        var assembliesNode = new YamlSequenceNode();
        foreach (var asm in manifest.Assemblies)
        {
            var asmNode = new YamlMappingNode
            {
                { "name", asm.Name },
                { "isShip", asm.IsShip ? "true" : "false" },
                { "masterDepth", asm.MasterDepth.ToString(CultureInfo.InvariantCulture) },
                { "originDepth", asm.OriginDepth.ToString(CultureInfo.InvariantCulture) },
                { "position", string.Create(CultureInfo.InvariantCulture, $"{asm.Position.X},{asm.Position.Y}") },
                { "rotation", asm.Rotation.ToString(CultureInfo.InvariantCulture) },
            };

            var decksNode = new YamlMappingNode();
            var sortedDeckDepths = new List<int>(asm.Decks.Keys);
            sortedDeckDepths.Sort();
            foreach (var depth in sortedDeckDepths)
            {
                var deck = asm.Decks[depth];
                var deckNode = new YamlMappingNode
                {
                    { "file", deck.File },
                };
                if (deck.ImplicitCeiling)
                    deckNode.Add("implicitCeiling", "true");
                if (deck.HasTransform)
                {
                    deckNode.Add("position", string.Create(CultureInfo.InvariantCulture, $"{deck.Position.X},{deck.Position.Y}"));
                    deckNode.Add("rotation", deck.Rotation.ToString(CultureInfo.InvariantCulture));
                }

                decksNode.Add(depth.ToString(CultureInfo.InvariantCulture), deckNode);
            }

            asmNode.Add("decks", decksNode);
            assembliesNode.Add(asmNode);
        }

        root.Add("assemblies", assembliesNode);

        try
        {
            if (_resMan.UserData.IsDir(manifestPath))
            {
                Log.Error($"Cannot write Multi-Z manifest to '{manifestPath}': path is an existing directory.");
                return false;
            }

            _resMan.UserData.CreateDir(manifestPath.Directory);
            using var writer = _resMan.UserData.OpenWriteText(manifestPath);
            var stream = new YamlStream(new YamlDocument(root));
            stream.Save(new YamlMappingFix(new Emitter(writer)), false);
            return true;
        }
        catch (Exception e)
        {
            Log.Error($"Failed to write Multi-Z manifest '{manifestPath}': {e}");
            return false;
        }
    }

    private bool TryLoadManifestFromPath(
        ResPath inputPath,
        out ResPath manifestDir,
        [NotNullWhen(true)] out MultiZManifestData? manifest)
    {
        manifestDir = default;
        manifest = null;

        var normalized = inputPath.ToString().Replace('\\', '/').Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        var rooted = new ResPath(normalized).ToRootedPath();
        var candidates = new List<ResPath>();

        if (rooted.Extension.Equals("yml", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(rooted);
            var stem = rooted.FilenameWithoutExtension;
            if (!string.IsNullOrWhiteSpace(stem))
                candidates.Add(rooted.Directory / stem / $"{stem}.yml");
        }
        else
        {
            var folderName = rooted.Filename;
            if (!string.IsNullOrWhiteSpace(folderName))
                candidates.Add(rooted / $"{folderName}.yml");

            // Also scan direct .yml files inside the folder in UserData and Content.
            if (_resMan.UserData.IsDir(rooted))
            {
                foreach (var entry in _resMan.UserData.DirectoryEntries(rooted))
                {
                    var file = rooted / entry;
                    if (!_resMan.UserData.IsDir(file) &&
                        file.Extension.Equals("yml", StringComparison.OrdinalIgnoreCase) &&
                        !candidates.Contains(file))
                    {
                        candidates.Add(file);
                    }
                }
            }

            foreach (var file in _resMan.ContentFindFiles(rooted))
            {
                if (file.Directory == rooted &&
                    file.Extension.Equals("yml", StringComparison.OrdinalIgnoreCase) &&
                    !candidates.Contains(file))
                {
                    candidates.Add(file);
                }
            }
        }

        foreach (var candidate in candidates)
        {
            if (TryReadManifestFile(candidate, out manifest))
            {
                manifestDir = candidate.Directory;
                return true;
            }
        }

        return false;
    }

    private bool TryReadManifestFile(ResPath candidate, [NotNullWhen(true)] out MultiZManifestData? manifest)
    {
        manifest = null;

        try
        {
            if (_resMan.UserData.Exists(candidate) && !_resMan.UserData.IsDir(candidate))
            {
                using var reader = _resMan.UserData.OpenText(candidate);
                return TryParseManifestYaml(reader, out manifest);
            }

            if (_resMan.TryContentFileRead(candidate, out var contentStream))
            {
                using var reader = new StreamReader(contentStream);
                return TryParseManifestYaml(reader, out manifest);
            }
        }
        catch (Exception e)
        {
            Log.Warning($"Failed reading potential Multi-Z manifest '{candidate}': {e.Message}");
        }

        return false;
    }

    private static bool TryParseManifestYaml(TextReader reader, [NotNullWhen(true)] out MultiZManifestData? manifest)
    {
        manifest = null;

        var yamlStream = new YamlStream();
        yamlStream.Load(reader);
        if (yamlStream.Documents.Count == 0 || yamlStream.Documents[0].RootNode is not YamlMappingNode root)
            return false;

        if (!TryGetScalar(root, "format", out var format) ||
            !format.Equals(MultiZFolderFormatId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var data = new MultiZManifestData
        {
            Name = TryGetScalar(root, "name", out var name) ? name : string.Empty,
            Kind = TryGetScalar(root, "kind", out var kind) ? kind : "map",
            PrimaryDepth = TryGetInt(root, "primaryDepth", out var primaryDepth) ? primaryDepth : 0,
        };

        if (root.Children.TryGetValue(new YamlScalarNode("levels"), out var levelsNode) &&
            levelsNode is YamlMappingNode levelsMap)
        {
            foreach (var (keyNode, valNode) in levelsMap.Children)
            {
                if (keyNode is not YamlScalarNode keyScalar ||
                    !int.TryParse(keyScalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var depth) ||
                    valNode is not YamlMappingNode lvlMap)
                {
                    continue;
                }

                var lvl = new MultiZManifestLevel
                {
                    Depth = depth,
                    Name = TryGetScalar(lvlMap, "name", out var lvlName) ? lvlName : null,
                    File = TryGetScalar(lvlMap, "file", out var lvlFile) ? lvlFile : null,
                    Parallax = TryGetScalar(lvlMap, "parallax", out var parallax) ? parallax : null,
                    SpaceLight = TryGetBool(lvlMap, "spaceLight", out var spaceLight) && spaceLight,
                };

                if (TryGetScalar(lvlMap, "ambientLight", out var ambHex) && Color.TryFromHex(ambHex, out var ambColor))
                    lvl.AmbientLight = ambColor;

                if (TryGetBool(lvlMap, "mapAtmosSpace", out var atmosSpace))
                    lvl.MapAtmosSpace = atmosSpace;

                data.Levels[depth] = lvl;
            }
        }

        if (root.Children.TryGetValue(new YamlScalarNode("assemblies"), out var assembliesNode) &&
            assembliesNode is YamlSequenceNode assembliesSeq)
        {
            foreach (var item in assembliesSeq.Children)
            {
                if (item is not YamlMappingNode asmMap)
                    continue;

                var asm = new MultiZManifestAssembly
                {
                    Name = TryGetScalar(asmMap, "name", out var asmName) ? asmName : data.Name,
                    IsShip = TryGetBool(asmMap, "isShip", out var isShip) && isShip,
                    MasterDepth = TryGetInt(asmMap, "masterDepth", out var masterDepth) ? masterDepth : 0,
                    OriginDepth = TryGetInt(asmMap, "originDepth", out var originDepth) ? originDepth : 0,
                    Position = TryGetVector2(asmMap, "position", out var pos) ? pos : Vector2.Zero,
                    Rotation = TryGetFloat(asmMap, "rotation", out var rot) ? rot : 0f,
                };

                if (asmMap.Children.TryGetValue(new YamlScalarNode("decks"), out var decksNode) &&
                    decksNode is YamlMappingNode decksMap)
                {
                    foreach (var (dKey, dVal) in decksMap.Children)
                    {
                        if (dKey is not YamlScalarNode dScalar ||
                            !int.TryParse(dScalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var depth))
                        {
                            continue;
                        }

                        if (dVal is YamlScalarNode fileScalar && !string.IsNullOrWhiteSpace(fileScalar.Value))
                        {
                            asm.Decks[depth] = new MultiZManifestDeck
                            {
                                Depth = depth,
                                File = fileScalar.Value,
                            };
                        }
                        else if (dVal is YamlMappingNode dMap &&
                                 TryGetScalar(dMap, "file", out var deckFile) &&
                                 !string.IsNullOrWhiteSpace(deckFile))
                        {
                            var hasPos = TryGetVector2(dMap, "position", out var dPos);
                            var hasRot = TryGetFloat(dMap, "rotation", out var dRot);
                            asm.Decks[depth] = new MultiZManifestDeck
                            {
                                Depth = depth,
                                File = deckFile,
                                ImplicitCeiling = TryGetBool(dMap, "implicitCeiling", out var ic) && ic,
                                Position = hasPos ? dPos : Vector2.Zero,
                                Rotation = hasRot ? dRot : 0f,
                                HasTransform = hasPos || hasRot,
                            };
                        }
                    }
                }

                data.Assemblies.Add(asm);
            }
        }

        manifest = data;
        return true;
    }

    private static ResPath ResolveDeckPath(ResPath manifestDir, string relativeOrRootedFile)
    {
        var deckRes = new ResPath(relativeOrRootedFile.Replace('\\', '/'));
        return deckRes.IsRooted ? deckRes : manifestDir / deckRes;
    }

    private static bool TryGetScalar(YamlMappingNode map, string key, out string value)
    {
        value = string.Empty;
        if (!map.Children.TryGetValue(new YamlScalarNode(key), out var node) ||
            node is not YamlScalarNode scalar ||
            scalar.Value == null)
        {
            return false;
        }

        value = scalar.Value;
        return true;
    }

    private static bool TryGetInt(YamlMappingNode map, string key, out int value)
    {
        value = 0;
        return TryGetScalar(map, key, out var raw) &&
               int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryGetFloat(YamlMappingNode map, string key, out float value)
    {
        value = 0f;
        return TryGetScalar(map, key, out var raw) &&
               float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryGetBool(YamlMappingNode map, string key, out bool value)
    {
        value = false;
        return TryGetScalar(map, key, out var raw) && bool.TryParse(raw, out value);
    }

    private static bool TryGetVector2(YamlMappingNode map, string key, out Vector2 value)
    {
        value = Vector2.Zero;
        if (!TryGetScalar(map, key, out var raw))
            return false;

        var parts = raw.Split(',');
        if (parts.Length != 2)
            return false;

        if (!float.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
        {
            return false;
        }

        value = new Vector2(x, y);
        return true;
    }

    private void CleanupFailedLoadResult(LoadResult result)
    {
        foreach (var uid in result.Entities)
        {
            if (Exists(uid) && !TerminatingOrDeleted(uid))
                Del(uid);
        }
    }

    private bool FinalizeLoadedMultiZResult(
        LoadResult result,
        int preferredPrimaryDepth,
        [NotNullWhen(true)] out Entity<MapComponent>? primaryMap,
        [NotNullWhen(true)] out HashSet<Entity<MapGridComponent>>? allGrids,
        out EntityUid? networkUid)
    {
        primaryMap = null;
        allGrids = result.Grids;
        networkUid = null;

        // Re-ensure global PVS overrides, caches, and neighbor links on every loaded network & assembly.
        foreach (var uid in result.Entities)
        {
            if (ZNetworkQuery.TryComp(uid, out var net))
            {
                networkUid ??= uid;
                _pvsOverride.AddGlobalOverride(uid);
                net.RebuildDerivedCaches();
                RewireMapLinks(net);
                Dirty(uid, net);
            }
            else if (MultiZGridQuery.TryComp(uid, out var asm))
            {
                _pvsOverride.AddGlobalOverride(uid);
                asm.RebuildSortedDecks();
                RewireDeckLinks(asm);
                asm.PhysicsMassDirty = true;
                Dirty(uid, asm);
            }
        }

        // Re-link any stairs & ladders loaded inside this file.
        foreach (var uid in result.Entities)
        {
            if (TryComp<ZStairComponent>(uid, out var stair))
                _stairs.TryAutoLink((uid, stair));
            else if (TryComp<ZLadderComponent>(uid, out var ladder))
                _ladders.TryAutoLink((uid, ladder));
        }

        // Choose canonical primary map: preferredPrimaryDepth if present, else depth 0, else first loaded map.
        Entity<MapComponent>? depthZeroCandidate = null;
        Entity<MapComponent>? firstMap = null;

        foreach (var mapEnt in result.Maps)
        {
            firstMap ??= mapEnt;
            if (ZMapQuery.TryComp(mapEnt.Owner, out var zMap))
            {
                if (zMap.Depth == preferredPrimaryDepth)
                {
                    primaryMap = mapEnt;
                    break;
                }

                if (zMap.Depth == 0)
                    depthZeroCandidate = mapEnt;
            }
        }

        primaryMap ??= depthZeroCandidate ?? firstMap;
        return primaryMap != null;
    }
}
