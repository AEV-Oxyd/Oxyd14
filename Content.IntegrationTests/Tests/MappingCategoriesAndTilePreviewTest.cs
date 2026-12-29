using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.UI;
using Content.Client.MainMenu;
using Content.Client.Mapping;
using Content.Client.UserInterface.Controls;
using Content.IntegrationTests.Fixtures;
using Content.Shared.Maps;
using Robust.Client.Console;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Placement;
using Robust.Client.ResourceManagement;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Shared.ContentPack;
using Robust.Shared.Input;
using Robust.Shared.Log;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests;

[TestFixture]
public sealed class MappingCategoriesAndTilePreviewTest : GameTest
{
    private static readonly ProtoId<ContentTileDefinition> LatticeTileId = "Lattice";
    private static readonly ProtoId<ContentTileDefinition> SteelTechTileId = "FloorSteelTech";
    private static readonly ProtoId<ContentTileDefinition> OpenSpaceTileId = "OpenSpace";

    [Test]
    public async Task SubcategoriesCustomOrderTileModeAndBorderedTilePreviewsTest()
    {
        var client = Pair.Client;
        var prototypes = client.ResolveDependency<IPrototypeManager>();
        var resources = client.ResolveDependency<IResourceCache>();
        var resMan = client.ResolveDependency<IResourceManager>();
        var logMan = client.ResolveDependency<ILogManager>();
        var stateMan = client.ResolveDependency<IStateManager>();
        var uiMan = client.ResolveDependency<IUserInterfaceManager>();
        var placement = client.ResolveDependency<IPlacementManager>();
        var console = client.ResolveDependency<IClientConsoleHost>();

        // 1) Verify curated default seed: split Power/Atmos/Routing subcategories, Lattice in Oxyd Floors, custom show-order & persistence
        await client.WaitAssertion(() =>
        {
            var sawmill = logMan.GetSawmill("mapping.test");
            var store = new MappingCategoryStore(resMan, sawmill);
            store.ResetToDefaults(prototypes);

            // Power split into Cabling, Transformers, Generators, Chargers & Monitoring
            var power = store.FindCategory("Power");
            Assert.That(power, Is.Not.Null);
            Assert.That(power!.Subcategories.Select(s => s.Name).ToArray(),
                Is.EqualTo(new[] { "Cabling", "Transformers", "Generators", "Chargers & Monitoring" }));

            var cabling = store.FindCategory("Power/Cabling")!;
            Assert.That(cabling.Items.Any(i => i.Id == "CableHV"), Is.True);
            Assert.That(cabling.Items.Any(i => i.Id == "CableMV"), Is.True);
            Assert.That(cabling.Items.Any(i => i.Id == "CableHVVertical"), Is.True);

            var transformers = store.FindCategory("Power/Transformers")!;
            Assert.That(transformers.Items.Any(i => i.Id == "SMESBasic"), Is.True);
            Assert.That(transformers.Items.Any(i => i.Id == "SubstationBasic"), Is.True);
            Assert.That(transformers.Items.Any(i => i.Id == "APCBasic"), Is.True);

            var generators = store.FindCategory("Power/Generators")!;
            Assert.That(generators.Items.Any(i => i.Id == "GeneratorBasic"), Is.True);
            Assert.That(generators.Items.Any(i => i.Id == "SolarPanel"), Is.True);
            Assert.That(generators.Items.Any(i => i.Id == "SupermatterCrystal"), Is.True);

            // Atmospherics split into Gas Pipes, Pipe Devices (pipe-only!), Atmos Machines, Gas Canisters, Alarms & Monitoring
            var atmos = store.FindCategory("Atmospherics");
            Assert.That(atmos, Is.Not.Null);
            Assert.That(atmos!.Subcategories.Select(s => s.Name).ToArray(),
                Is.EqualTo(new[] { "Gas Pipes", "Pipe Devices", "Atmos Machines", "Gas Canisters", "Alarms & Monitoring" }));

            var gasPipes = store.FindCategory("Atmospherics/Gas Pipes")!;
            Assert.That(gasPipes.Items.Any(i => i.Id == "GasPipeStraight"), Is.True);
            Assert.That(gasPipes.Items.Any(i => i.Id == "GasPipeVertical"), Is.True);
            Assert.That(gasPipes.Items.Any(i => i.Id == "GasPipeSensor"), Is.False);

            var pipeDevices = store.FindCategory("Atmospherics/Pipe Devices")!;
            Assert.That(pipeDevices.Items.Any(i => i.Id == "GasVentPump"), Is.True);
            Assert.That(pipeDevices.Items.Any(i => i.Id == "GasVentScrubber"), Is.True);
            Assert.That(pipeDevices.Items.Any(i => i.Id == "GasFilter"), Is.True);
            Assert.That(pipeDevices.Items.Any(i => i.Id == "GasPipeSensor"), Is.True);
            Assert.That(pipeDevices.Items.Any(i => i.Id == "GasThermoMachineFreezer"), Is.False);
            Assert.That(pipeDevices.Items.Any(i => i.Id == "GasMinerOxygen"), Is.False);
            Assert.That(pipeDevices.Items.Any(i => i.Id == "AirAlarm"), Is.False);

            var atmosMachines = store.FindCategory("Atmospherics/Atmos Machines")!;
            Assert.That(atmosMachines.Items.Any(i => i.Id == "GasThermoMachineFreezer"), Is.True);
            Assert.That(atmosMachines.Items.Any(i => i.Id == "GasThermoMachineHeater"), Is.True);
            Assert.That(atmosMachines.Items.Any(i => i.Id == "GasMinerOxygen"), Is.True);

            // Routing & Networks split into multiple subcategories
            var routing = store.FindCategory("Routing & Networks");
            Assert.That(routing, Is.Not.Null);
            Assert.That(routing!.Subcategories.Select(s => s.Name).ToArray(),
                Is.EqualTo(new[] { "Routers & Backbone", "Servers", "Computers & Workstations", "Signals & Logic" }));

            // Oxyd Floors must be in Tile Mode and include Lattice!
            var oxydFloors = store.FindCategory("Oxyd Floors");
            Assert.That(oxydFloors, Is.Not.Null);
            Assert.That(oxydFloors!.ShowInTileMode, Is.True);
            var structural = store.FindCategory("Oxyd Floors/Structural & Lattice");
            Assert.That(structural, Is.Not.Null);
            Assert.That(structural!.ShowInTileMode, Is.True);
            Assert.That(structural.Items.Any(i => i.Kind == MappingCategoryItemKind.Tile && i.Id == "Lattice"), Is.True);
            Assert.That(structural.Items.Any(i => i.Kind == MappingCategoryItemKind.Tile && i.Id == "Plating"), Is.True);
            Assert.That(structural.Items.Any(i => i.Kind == MappingCategoryItemKind.Tile && i.Id == "Underplating"), Is.True);

            // Custom show-order + subcategory creation + tile-mode toggle must persist across disk reload
            var customRoot = store.AddCategory("Custom Deck");
            Assert.That(customRoot, Is.EqualTo("Custom Deck"));
            var customSub = store.AddCategory("Fav Tiles", parentPath: "Custom Deck", showInTileMode: true);
            Assert.That(customSub, Is.EqualTo("Custom Deck/Fav Tiles"));
            Assert.That(store.AddItem("Custom Deck/Fav Tiles", new MappingCategoryItem(MappingCategoryItemKind.Tile, "Lattice")), Is.True);

            // Move Power/Generators up to index 0 (before Cabling & Transformers)
            Assert.That(store.MoveCategory("Power/Generators", -1), Is.True);
            Assert.That(store.MoveCategory("Power/Generators", -1), Is.True);
            Assert.That(store.FindCategory("Power")!.Subcategories[0].Name, Is.EqualTo("Generators"));
            Assert.That(store.SetCategoryShowOrder("Custom Deck", 0), Is.True);

            var reloaded = new MappingCategoryStore(resMan, sawmill);
            reloaded.LoadOrInitialize(prototypes);
            Assert.That(reloaded.Categories[0].Name, Is.EqualTo("Custom Deck"));
            Assert.That(reloaded.FindCategory("Custom Deck/Fav Tiles")!.ShowInTileMode, Is.True);
            Assert.That(reloaded.FindCategory("Power")!.Subcategories[0].Name, Is.EqualTo("Generators"));

            // Reset via the console command (while outside MappingState) and verify defaults are restored
            console.ExecuteCommand("mappingresetcategories");
            var afterCmd = new MappingCategoryStore(resMan, sawmill);
            afterCmd.LoadOrInitialize(prototypes);
            Assert.That(afterCmd.FindCategory("Custom Deck"), Is.Null);
            Assert.That(afterCmd.Categories[0].Name, Is.EqualTo("Power"));
            Assert.That(afterCmd.FindCategory("Power")!.Subcategories[0].Name, Is.EqualTo("Cabling"));
        });

        // 2) Verify TilePreviewHelper resolves bordered RSI preview sprites for Lattice & Eris floors
        await client.WaitAssertion(() =>
        {
            var spriteSys = client.EntMan.System<SpriteSystem>();
            var textures = new List<Texture>();

            var lattice = prototypes.Index(LatticeTileId);
            TilePreviewHelper.PopulatePreviewTextures(lattice, resources, spriteSys, textures);
            Assert.That(textures.Count, Is.EqualTo(1), "Lattice must render its border RSI state instead of transparent base.");
            var latticeRsi00 = resources.GetResource<RSIResource>("/Textures/Oxyd/erisported/lattices.rsi").RSI["00"].Frame0;
            Assert.That(textures[0], Is.SameAs(latticeRsi00));

            var latticeSpec = TilePreviewHelper.GetPreviewSpriteSpecifier(lattice, resources);
            Assert.That(latticeSpec, Is.InstanceOf<SpriteSpecifier.Rsi>());

            textures.Clear();
            var steelTech = prototypes.Index(SteelTechTileId);
            TilePreviewHelper.PopulatePreviewTextures(steelTech, resources, spriteSys, textures);
            Assert.That(textures.Count, Is.GreaterThanOrEqualTo(1));
            var steelTech00 = resources.GetResource<RSIResource>("/Textures/Oxyd/erisported/steel_techfloor.rsi").RSI["00"].Frame0;
            Assert.That(textures[^1], Is.SameAs(steelTech00));

            textures.Clear();
            var openSpace = prototypes.Index(OpenSpaceTileId);
            TilePreviewHelper.PopulatePreviewTextures(openSpace, resources, spriteSys, textures);
            Assert.That(textures, Is.Empty, "OpenSpace should omit transparent texture so tile grid displays label fallback.");
        });

        // 3) Verify MappingState UI: subcategories, custom show-order buttons, inline tile-mode rendering, and Tiles tab
        await client.WaitAssertion(() =>
        {
            stateMan.RequestStateChange<MappingState>();
            Assert.That(stateMan.CurrentState, Is.InstanceOf<MappingState>());
            Assert.That(uiMan.ActiveScreen, Is.InstanceOf<MappingScreen>());
        });

        await client.WaitRunTicks(5);

        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) uiMan.ActiveScreen!;

            // Verify new category management buttons exist and use ContentButton
            Assert.That(screen.CategoryAddSubButton, Is.InstanceOf<ContentButton>());
            Assert.That(screen.CategoryMoveUpButton, Is.InstanceOf<ContentButton>());
            Assert.That(screen.CategoryMoveDownButton, Is.InstanceOf<ContentButton>());
            Assert.That(screen.CategoryTileModeButton, Is.InstanceOf<ContentButton>());

            // Switch to Tiles tab and verify tile-mode categories (Oxyd Floors + All Tiles) are shown
            PressButton(screen.ModeTilesButton);
            Assert.That(screen.Prototypes.PrototypeRecycler.ItemCount, Is.GreaterThanOrEqualTo(2),
                "Tiles tab must show tile-mode categories + All Tiles.");

            // Expand Oxyd Floors -> Structural & Lattice inside Tiles tab and verify inline tile-strip rows exist!
            screen.Prototypes.ExpandCategoryPath("Oxyd Floors/Structural & Lattice", rebuild: true);
            Assert.That(screen.Prototypes.PrototypeRecycler.ItemCount, Is.GreaterThan(2));

            var hasTileStripInTilesTab = false;
            for (var i = 0; i < screen.Prototypes.PrototypeRecycler.ItemCount; i++)
            {
                if (screen.Prototypes.PrototypeRecycler.ItemHeightProvider!(i) > 40f)
                {
                    hasTileStripInTilesTab = true;
                    break;
                }
            }

            Assert.That(hasTileStripInTilesTab, Is.True,
                "Expanding a tile-mode category in Tiles tab must materialize inline sprite-tile strip rows.");

            // Switch back to Categories tab and verify Oxyd Floors -> Structural & Lattice ALSO renders inline tile-strip rows there!
            PressButton(screen.ModeCategoriesButton);
            screen.Prototypes.ExpandCategoryPath("Oxyd Floors/Structural & Lattice", rebuild: true);
            var hasTileStripInCategoriesTab = false;
            for (var i = 0; i < screen.Prototypes.PrototypeRecycler.ItemCount; i++)
            {
                if (screen.Prototypes.PrototypeRecycler.ItemHeightProvider!(i) > 40f)
                {
                    hasTileStripInCategoriesTab = true;
                    break;
                }
            }

            Assert.That(hasTileStripInCategoriesTab, Is.True,
                "Expanding a tile-mode category in Categories tab must materialize inline sprite-tile strip rows.");

            // Verify mappingresetcategories command works live while MappingState is active
            var beforeAddCount = screen.Prototypes.PrototypeRecycler.ItemCount;
            screen.CategoryNameInput.Text = "Temp Command Test";
            PressButton(screen.CategoryAddButton);
            Assert.That(screen.Prototypes.PrototypeRecycler.ItemCount, Is.EqualTo(beforeAddCount + 1));

            console.ExecuteCommand("mappingresetcategories");
            var liveStore = new MappingCategoryStore(resMan, logMan.GetSawmill("mapping.test.live"));
            liveStore.LoadOrInitialize(prototypes);
            Assert.That(liveStore.FindCategory("Temp Command Test"), Is.Null);
            Assert.That(screen.Prototypes.PrototypeRecycler.ItemCount, Is.EqualTo(liveStore.Categories.Count));

            // Verify OxydTileSpawningUIController opens and closes cleanly
            var tileSpawnCtrl = uiMan.GetUIController<OxydTileSpawningUIController>();
            Assert.DoesNotThrow(() => tileSpawnCtrl.ToggleWindow());
            Assert.DoesNotThrow(() => tileSpawnCtrl.CloseWindow());

            placement.Clear();
            stateMan.RequestStateChange<MainScreen>();
        });
    }

    private static void PressButton(ContentButton btn)
    {
        var down = new GUIBoundKeyEventArgs(
            EngineKeyFunctions.UIClick,
            BoundKeyState.Down,
            default,
            false,
            Vector2.Zero,
            Vector2.Zero);
        var up = new GUIBoundKeyEventArgs(
            EngineKeyFunctions.UIClick,
            BoundKeyState.Up,
            default,
            false,
            Vector2.Zero,
            Vector2.Zero);
        btn.RelayKeyBindDown(down);
        btn.RelayKeyBindUp(up);
    }
}
