using System.IO;
using System.Linq;
using Content.Shared.Decals;
using Content.Shared.Maps;
using Robust.Shared.ContentPack;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Utility;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Client.Mapping;

public enum MappingCategoryItemKind
{
    Entity,
    Tile,
    Decal,
}

public readonly record struct MappingCategoryItem(MappingCategoryItemKind Kind, string Id);

public sealed class MappingCategory
{
    public string Name { get; set; }
    public List<MappingCategoryItem> Items { get; }

    public MappingCategory(string name, List<MappingCategoryItem>? items = null)
    {
        Name = name;
        Items = items ?? new List<MappingCategoryItem>();
    }
}

/// <summary>
/// Persists user-modifiable mapping item categories locally in <see cref="IResourceManager.UserData"/>.
/// Seeds curated default categories on first load and saves every edit immediately to disk.
/// </summary>
public sealed class MappingCategoryStore
{
    private static readonly ResPath CategoriesPath = new("/mapping_categories.yml");

    private readonly IResourceManager _resources;
    private readonly ISawmill _sawmill;
    private readonly List<MappingCategory> _categories = new();

    public IReadOnlyList<MappingCategory> Categories => _categories;
    public event Action? CategoriesChanged;

    public MappingCategoryStore(IResourceManager resources, ISawmill sawmill)
    {
        _resources = resources;
        _sawmill = sawmill;
    }

    public void LoadOrInitialize(IPrototypeManager prototypes)
    {
        _categories.Clear();

        if (_resources.UserData.Exists(CategoriesPath) && TryLoadFromDisk())
        {
            CategoriesChanged?.Invoke();
            return;
        }

        SeedDefaults(prototypes);
        Save();
        CategoriesChanged?.Invoke();
    }

    public void ResetToDefaults(IPrototypeManager prototypes)
    {
        _categories.Clear();
        SeedDefaults(prototypes);
        Save();
        CategoriesChanged?.Invoke();
    }

    public MappingCategory? AddCategory(string name)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (_categories.Any(c => string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            return null;

        var category = new MappingCategory(trimmed);
        _categories.Add(category);
        Save();
        CategoriesChanged?.Invoke();
        return category;
    }

    public bool RenameCategory(string oldName, string newName)
    {
        var trimmed = newName.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        var existing = FindCategory(oldName);
        if (existing == null)
            return false;

        if (!string.Equals(oldName, trimmed, StringComparison.OrdinalIgnoreCase) &&
            _categories.Any(c => string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        existing.Name = trimmed;
        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool DeleteCategory(string name)
    {
        var existing = FindCategory(name);
        if (existing == null)
            return false;

        _categories.Remove(existing);
        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool AddItem(string categoryName, MappingCategoryItem item)
    {
        var category = FindCategory(categoryName);
        if (category == null)
            return false;

        if (category.Items.Contains(item))
            return false;

        category.Items.Add(item);
        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool RemoveItem(string categoryName, MappingCategoryItem item)
    {
        var category = FindCategory(categoryName);
        if (category == null)
            return false;

        if (!category.Items.Remove(item))
            return false;

        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public MappingCategory? FindCategory(string name)
    {
        for (var i = 0; i < _categories.Count; i++)
        {
            if (string.Equals(_categories[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return _categories[i];
        }

        return null;
    }

    public static bool TryGetItemForPrototype(IPrototype? prototype, out MappingCategoryItem item)
    {
        switch (prototype)
        {
            case EntityPrototype entity:
                item = new MappingCategoryItem(MappingCategoryItemKind.Entity, entity.ID);
                return true;
            case ContentTileDefinition tile:
                item = new MappingCategoryItem(MappingCategoryItemKind.Tile, tile.ID);
                return true;
            case DecalPrototype decal:
                item = new MappingCategoryItem(MappingCategoryItemKind.Decal, decal.ID);
                return true;
            default:
                item = default;
                return false;
        }
    }

    public void Save()
    {
        try
        {
            var root = new YamlMappingNode();
            var categoriesSeq = new YamlSequenceNode();

            foreach (var category in _categories)
            {
                var catNode = new YamlMappingNode
                {
                    { "name", category.Name },
                };

                var itemsSeq = new YamlSequenceNode();
                foreach (var item in category.Items)
                {
                    itemsSeq.Add(new YamlMappingNode
                    {
                        { "kind", item.Kind.ToString() },
                        { "id", item.Id },
                    });
                }

                catNode.Add("items", itemsSeq);
                categoriesSeq.Add(catNode);
            }

            root.Add("categories", categoriesSeq);

            var stream = new YamlStream(new YamlDocument(root));
            using var writer = _resources.UserData.OpenWriteText(CategoriesPath);
            stream.Save(new Emitter(writer), false);
        }
        catch (Exception e)
        {
            _sawmill.Error($"Failed to save mapping categories to {CategoriesPath}: {e}");
        }
    }

    private bool TryLoadFromDisk()
    {
        try
        {
            using var reader = _resources.UserData.OpenText(CategoriesPath);
            var yaml = new YamlStream();
            yaml.Load(reader);

            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode.ToDataNode() is not MappingDataNode root)
                return false;

            if (!root.TryGet<SequenceDataNode>("categories", out var catSeq))
                return false;

            foreach (var rawEntry in catSeq.Sequence)
            {
                if (rawEntry is not MappingDataNode entry)
                    continue;

                if (!entry.TryGet<ValueDataNode>("name", out var nameNode) ||
                    string.IsNullOrWhiteSpace(nameNode.Value))
                {
                    continue;
                }

                var items = new List<MappingCategoryItem>();
                var seen = new HashSet<MappingCategoryItem>();

                if (entry.TryGet<SequenceDataNode>("items", out var itemsSeq))
                {
                    foreach (var rawItem in itemsSeq.Sequence)
                    {
                        if (rawItem is not MappingDataNode itemNode)
                            continue;

                        if (!itemNode.TryGet<ValueDataNode>("kind", out var kindNode) ||
                            !Enum.TryParse<MappingCategoryItemKind>(kindNode.Value, true, out var kind))
                        {
                            continue;
                        }

                        if (!itemNode.TryGet<ValueDataNode>("id", out var idNode) ||
                            string.IsNullOrWhiteSpace(idNode.Value))
                        {
                            continue;
                        }

                        var item = new MappingCategoryItem(kind, idNode.Value);
                        if (seen.Add(item))
                            items.Add(item);
                    }
                }

                _categories.Add(new MappingCategory(nameNode.Value.Trim(), items));
            }

            return true;
        }
        catch (Exception e)
        {
            _sawmill.Error($"Failed to load mapping categories from {CategoriesPath}: {e}");
            return false;
        }
    }

    private void SeedDefaults(IPrototypeManager prototypes)
    {
        var allEntities = prototypes.EnumeratePrototypes<EntityPrototype>()
            .Where(e => !e.Abstract && !e.HideSpawnMenu)
            .ToList();
        var allTiles = prototypes.EnumeratePrototypes<ContentTileDefinition>().ToList();

        static bool IsFloorStructure(EntityPrototype e)
        {
            // Exclude handheld items (e.g. CableHVStack, handheld pipe items, circuitboards, flatpacks)
            if (e.Components.ContainsKey("Item") && !e.Components.ContainsKey("Cable") && !e.Components.ContainsKey("PipeAppearance"))
                return false;

            if (e.ID.EndsWith("Circuitboard", StringComparison.OrdinalIgnoreCase) ||
                e.ID.EndsWith("Flatpack", StringComparison.OrdinalIgnoreCase) ||
                e.ID.EndsWith("Stack", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        static bool HasAnyPrefix(string id, params string[] prefixes)
        {
            for (var i = 0; i < prefixes.Length; i++)
            {
                if (id.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        static bool HasAnyToken(string id, params string[] tokens)
        {
            for (var i = 0; i < tokens.Length; i++)
            {
                if (id.Contains(tokens[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        void AddCategoryWithItems(string name, IEnumerable<MappingCategoryItem> items)
        {
            var dedup = new List<MappingCategoryItem>();
            var seen = new HashSet<MappingCategoryItem>();
            foreach (var item in items)
            {
                if (seen.Add(item))
                    dedup.Add(item);
            }

            _categories.Add(new MappingCategory(name, dedup));
        }

        IEnumerable<MappingCategoryItem> MatchEntities(Func<EntityPrototype, bool> predicate, params string[] pinnedFirst)
        {
            foreach (var id in pinnedFirst)
            {
                if (prototypes.TryIndex<EntityPrototype>(id, out var proto) && !proto.Abstract && !proto.HideSpawnMenu)
                    yield return new MappingCategoryItem(MappingCategoryItemKind.Entity, proto.ID);
            }

            foreach (var entity in allEntities.Where(predicate).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                yield return new MappingCategoryItem(MappingCategoryItemKind.Entity, entity.ID);
            }
        }

        IEnumerable<MappingCategoryItem> MatchTiles(Func<ContentTileDefinition, bool> predicate, params string[] pinnedFirst)
        {
            foreach (var id in pinnedFirst)
            {
                if (prototypes.HasIndex<ContentTileDefinition>(id))
                    yield return new MappingCategoryItem(MappingCategoryItemKind.Tile, id);
            }

            foreach (var tile in allTiles.Where(predicate).OrderBy(t => t.ID, StringComparer.OrdinalIgnoreCase))
            {
                yield return new MappingCategoryItem(MappingCategoryItemKind.Tile, tile.ID);
            }
        }

        // 1. Power (floor cables, Z-level power risers, SMES, substations, APCs, generators, chargers)
        AddCategoryWithItems("Power", MatchEntities(
            e => IsFloorStructure(e) && (
                e.Components.ContainsKey("Cable") ||
                e.Components.ContainsKey("PowerSupplier") ||
                e.Components.ContainsKey("PowerNetworkBattery") ||
                e.Components.ContainsKey("Apc") ||
                e.Components.ContainsKey("BatteryCharger") ||
                e.Components.ContainsKey("PowerMonitoringConsole") ||
                HasAnyPrefix(e.ID,
                    "CableHV", "CableMV", "CableApc", "CableLV", "CableTerminal",
                    "SMES", "Substation", "APC", "Generator", "Solar", "TEG",
                    "Ame", "Singularity", "Tesla", "PowerCellRecharger", "WallWeaponRecharger")),
            "CableHV", "CableMV", "CableApcExtension",
            "CableHVVertical", "CableMVVertical", "CableLVVertical",
            "CableTerminal", "SMESBasic", "SubstationBasic", "APCBasic"));

        // 2. Atmospherics (floor gas pipes, Z-level gas risers, vents, scrubbers, pumps, filters, mixers, valves, sensors, miners)
        AddCategoryWithItems("Atmospherics", MatchEntities(
            e => IsFloorStructure(e) && (
                e.Components.ContainsKey("GasVentPump") ||
                e.Components.ContainsKey("GasVentScrubber") ||
                e.Components.ContainsKey("GasFilter") ||
                e.Components.ContainsKey("GasMixer") ||
                e.Components.ContainsKey("GasPressurePump") ||
                e.Components.ContainsKey("GasVolumePump") ||
                e.Components.ContainsKey("GasValve") ||
                e.Components.ContainsKey("GasPipeSensor") ||
                e.Components.ContainsKey("GasMiner") ||
                e.Components.ContainsKey("GasThermoMachine") ||
                e.Components.ContainsKey("AtmosPipeLayers") ||
                HasAnyPrefix(e.ID,
                    "GasPipe", "GasVent", "GasPassive", "GasOutlet", "GasFilter", "GasMixer",
                    "GasPressurePump", "GasVolumePump", "GasValve", "GasDualPort", "GasPort",
                    "GasAirAlarm", "AirAlarm", "FireAlarm", "HeatExchanger", "GasThermoMachine",
                    "GasMiner", "GasCanister", "AirSensor", "AtmosMonitoring")),
            "GasPipeVertical", "GasPipeStraight", "GasPipeBend", "GasPipeTJunction", "GasPipeFourway",
            "GasVentPump", "GasVentScrubber", "GasFilter", "GasMixer", "GasPressurePump", "GasValve"));

        // 3. Networks (Oxyd routers, fiber risers, servers, Oxyd computers, network devices)
        AddCategoryWithItems("Networks", MatchEntities(
            e => IsFloorStructure(e) && (
                e.Components.ContainsKey("NetworkRouter") ||
                e.Components.ContainsKey("ZNetworkRiser") ||
                e.Components.ContainsKey("OxydComputer") ||
                HasAnyPrefix(e.ID,
                    "OxydStationNetworkRouter", "NetworkFiberRiser",
                    "OxydBaseDataServer", "OxydStation", "OxydGpsServer",
                    "OxydResearchAndDevelopmentServer", "HardwareDebuggingTerminal",
                    "OxydComputer", "OxydWorkstation", "TelecomServer", "SignalSwitch", "SignalButton")),
            "OxydStationNetworkRouter", "NetworkFiberRiser",
            "OxydBaseDataServer", "OxydStationManifestServer", "OxydStationRecordsServer",
            "OxydStationNewsServer", "OxydGpsServer", "OxydResearchAndDevelopmentServer"));

        // 4. Oxyd Floors (Oxyd/Eris floor tiles + essential structural tiles)
        AddCategoryWithItems("Oxyd Floors", MatchTiles(
            t => HasAnyPrefix(t.ID,
                "FloorEris", "FloorSteelTech", "FloorSteelOrangeCorner", "FloorSteelBlueCorner",
                "FloorTechMaint", "FloorCarpet", "Underplating", "OpenSpace", "StairwellOpen", "Plating"),
            "Underplating", "FloorSteelTech", "FloorTechMaintPanels", "FloorTechMaintCargo",
            "FloorTechMaintPerforated", "OpenSpace", "StairwellOpen"));

        // 5. Oxyd Walls & Windows
        AddCategoryWithItems("Oxyd Walls & Windows", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "Wall", "Window", "ReinforcedWindow", "PlasmaWindow", "PlastitaniumWindow",
                    "ShuttleWindow", "UraniumWindow", "RegalWindow", "Grille", "Girder",
                    "Railing", "Fence", "LowWallCover", "TallBarricadeCover")),
            "WallSolid", "WallSolidDiagonal", "WallReinforced", "WallReinforcedDiagonal",
            "WallPlastitanium", "WallShuttle", "ReinforcedWindow", "Window", "PlasmaWindow", "ShuttleWindow"));

        // 6. Doors & Airlocks
        AddCategoryWithItems("Doors & Airlocks", MatchEntities(
            e => IsFloorStructure(e) && (
                e.Components.ContainsKey("Airlock") ||
                e.Components.ContainsKey("Door") ||
                HasAnyPrefix(e.ID, "Airlock", "Door", "Windoor", "BlastDoor", "Firelock", "Shutter")),
            "Airlock", "AirlockGlass", "AirlockExternal", "Firelock", "Windoor", "WindoorSecure"));

        // 7. Multi-Z & Infrastructure
        var multiZItems = new List<MappingCategoryItem>();
        foreach (var tileId in new[] { "OpenSpace", "StairwellOpen" })
        {
            if (prototypes.HasIndex<ContentTileDefinition>(tileId))
                multiZItems.Add(new MappingCategoryItem(MappingCategoryItemKind.Tile, tileId));
        }

        multiZItems.AddRange(MatchEntities(
            e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                "ZLadder", "ZStair", "CableHVVertical", "CableMVVertical", "CableLVVertical",
                "GasPipeVertical", "NetworkFiberRiser", "DisposalChute", "ConveyorRamp", "VerticalConveyor"),
            "ZLadder", "ZLadderUp", "ZLadderDown",
            "ZStairLower", "ZStairUpper", "ZStairStepUp", "ZStairStepDown",
            "CableHVVertical", "CableMVVertical", "CableLVVertical",
            "GasPipeVertical", "NetworkFiberRiser",
            "DisposalChuteUp", "DisposalChuteDown", "DisposalChuteShaft",
            "ConveyorRamp", "VerticalConveyorUp", "VerticalConveyorDown"));
        AddCategoryWithItems("Multi-Z & Infrastructure", multiZItems);

        // 8. Ships
        AddCategoryWithItems("Ships", MatchEntities(
            e => IsFloorStructure(e) && (
                e.Components.ContainsKey("ShipWeaponMount") ||
                e.Components.ContainsKey("Thruster") ||
                HasAnyPrefix(e.ID,
                    "ShipWeapon", "ComputerShipWeapons", "Shuttle", "Thruster", "Gyroscope",
                    "StationAnchor", "WallShuttle", "ChairPilot", "ComputerShuttle", "ComputerRadar")),
            "ComputerShipWeaponsMultiZ", "ShipWeaponDorsalRailgun", "ShipWeaponBroadsideAutocannon",
            "ShipWeaponVentralTurret", "Thruster", "ThrusterLarge", "Gyroscope", "StationAnchor",
            "WallShuttle", "ShuttleWindow"));

        // 9. Engineering
        AddCategoryWithItems("Engineering", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "Autolathe", "Protolathe", "MachineFrame", "GravityGenerator",
                    "Emitter", "ContainmentFieldGenerator", "ParticleAccelerator",
                    "ClosetTool", "LockerElectrical", "LockerEngineer", "LockerAtmospheric",
                    "ComputerPowerMonitoring", "ComputerAtmos", "ComputerSolar",
                    "DisposalUnit", "DisposalPipe", "DisposalRouter", "DisposalTag", "DisposalJunction",
                    "ConveyorBelt", "ConveyorSwitch"))));

        // 10. Medical
        AddCategoryWithItems("Medical", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "CryoPod", "CloningPod", "ChemMaster", "ChemDispenser", "BiomassReclaimer",
                    "DiseaseDiagnoser", "Vaccinator", "MachineCentrifuge", "MachineElectrolysisUnit",
                    "CrewMonitoringServer", "ComputerCrewMonitoring", "MedicalBed", "StasisBed",
                    "OperatingTable", "Medibot", "VendingMachineChem", "VendingMachineMedi",
                    "LockerMedicine", "LockerMedical", "LockerParamedic", "LockerChiefMedical",
                    "BodyScanner", "MedicalScanner", "Morgue"))));

        // 11. Security
        AddCategoryWithItems("Security", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "SurveillanceCamera", "WeaponTurret", "Flasher", "BrigTimer",
                    "ComputerCriminalRecords", "ComputerSurveillance", "LockerSecurity",
                    "LockerWarden", "LockerHeadOfSecurity", "LockerDetective", "LockerArmory",
                    "VendingMachineSec", "AirlockSecurity", "AirlockBrig", "Barricade",
                    "LowWallCover", "TallBarricadeCover", "WeaponRack"))));

        // 12. Research
        AddCategoryWithItems("Research", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "OxydResearchAndDevelopmentServer", "ResearchAndDevelopmentServer",
                    "ComputerResearchAndDevelopment", "MachineAnomaly", "MachineArtifact",
                    "Protolathe", "CircuitImprinter", "MaterialReclaimer", "ExosuitFabricator",
                    "ComputerRobotics", "LockerScientist", "LockerResearchDirector",
                    "VendingMachineRobotics", "AirlockScience"))));

        // 13. Cargo
        AddCategoryWithItems("Cargo", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "ComputerCargo", "CargoPallet", "Crate", "OreSilo", "OreProcessor",
                    "ConveyorBelt", "ConveyorRamp", "VerticalConveyor", "DisposalChute",
                    "LockerQuarterMaster", "LockerSalvage", "AirlockCargo", "VendingMachineSalvage",
                    "SalvageMagnet", "MaterialSilo"))));

        // 14. Service
        AddCategoryWithItems("Service", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "HydroponicsTray", "HydroponicsSoil", "Kitchen", "Microwave", "ReagentGrinder",
                    "BoozeDispenser", "SodaDispenser", "VendingMachine", "Sink", "Toilet", "Shower",
                    "Urinal", "Jukebox", "Arcade", "Altar", "Podium", "LockerChef", "LockerBartender",
                    "LockerBotanist", "LockerJanitor", "LockerChaplain", "LockerService"))));

        // 15. Lighting & Signage
        AddCategoryWithItems("Lighting & Signage", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "Poweredlight", "PoweredSmallLight", "PoweredLight", "WallLight",
                    "EmergencyLight", "LightSwitch", "Sign", "DirectionalSign", "Poster", "Beacon") ||
                HasAnyToken(e.ID, "LightFixture"))));

        // 16. Furniture & Storage
        AddCategoryWithItems("Furniture & Storage", MatchEntities(
            e => IsFloorStructure(e) && (
                HasAnyPrefix(e.ID,
                    "Table", "Chair", "Stool", "Bench", "Couch", "Bed", "Locker", "Closet",
                    "Rack", "Shelf", "FilingCabinet", "Bookcase", "Safe", "Counter"))));
    }
}
