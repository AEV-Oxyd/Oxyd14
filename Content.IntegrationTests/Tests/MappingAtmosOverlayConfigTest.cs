using System.Linq;
using System.Numerics;
using Content.Client.MainMenu;
using Content.Client.Mapping;
using Content.Client.UserInterface.Controls;
using Content.IntegrationTests.Fixtures;
using Content.Server.Administration.Managers;
using Content.Server.Atmos.Piping.Unary.Components;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Piping.Unary.Components;
using Content.Shared.Mapping;
using Content.Shared.Maps;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Server.Player;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests;

[TestFixture]
public sealed class MappingAtmosOverlayConfigTest : GameTest
{
    private static readonly ProtoId<ContentTileDefinition> PlatingTileId = "Plating";

    [Test]
    public async Task ConfigureSingleAndMultipleVentsAndScrubbersInAtmosOverlayTest()
    {
        var server = Pair.Server;
        var client = Pair.Client;

        var sEntMan = server.EntMan;
        var sMapSys = server.System<SharedMapSystem>();
        var sXformSys = server.System<SharedTransformSystem>();
        var sAdmin = server.ResolveDependency<IAdminManager>();
        var sPlayers = server.ResolveDependency<IPlayerManager>();
        var sTileDef = server.ResolveDependency<ITileDefinitionManager>();

        MapId mapId = default;
        EntityUid vent1Uid = default;
        EntityUid vent2Uid = default;
        EntityUid scrub1Uid = default;
        EntityUid scrub2Uid = default;
        Vector2 vent1Pos = default;
        Vector2 vent2Pos = default;
        Vector2 scrub1Pos = default;
        Vector2 scrub2Pos = default;
        Vector2 pipeOnlyPos = default;

        await server.WaitPost(() =>
        {
            var mapUid = sMapSys.CreateMap(out mapId, runMapInit: false);
            var grid = sMapSys.CreateGridEntity(mapId);
            var plating = sTileDef[PlatingTileId].TileId;

            for (var x = 0; x <= 6; x++)
            {
                for (var y = 0; y <= 4; y++)
                    sMapSys.SetTile(grid.Owner, grid.Comp, new Vector2i(x, y), new Tile(plating));
            }

            // Connect all 4 devices (facing South at y=3.5) into a single pipe net along y=2.5
            EntityUid pipeOnlyUid = default;
            for (var x = 1; x <= 5; x++)
            {
                var pipe = sEntMan.SpawnAtPosition("GasPipeFourway", new EntityCoordinates(grid.Owner, new Vector2(x + 0.5f, 2.5f)));
                if (x == 3)
                    pipeOnlyUid = pipe;
            }

            pipeOnlyPos = sXformSys.GetWorldPosition(pipeOnlyUid);

            vent1Uid = sEntMan.SpawnAtPosition("GasVentPump", new EntityCoordinates(grid.Owner, new Vector2(1.5f, 3.5f)));
            vent2Uid = sEntMan.SpawnAtPosition("GasVentPump", new EntityCoordinates(grid.Owner, new Vector2(2.5f, 3.5f)));
            scrub1Uid = sEntMan.SpawnAtPosition("GasVentScrubber", new EntityCoordinates(grid.Owner, new Vector2(4.5f, 3.5f)));
            scrub2Uid = sEntMan.SpawnAtPosition("GasVentScrubber", new EntityCoordinates(grid.Owner, new Vector2(5.5f, 3.5f)));

            vent1Pos = sXformSys.GetWorldPosition(vent1Uid);
            vent2Pos = sXformSys.GetWorldPosition(vent2Uid);
            scrub1Pos = sXformSys.GetWorldPosition(scrub1Uid);
            scrub2Pos = sXformSys.GetWorldPosition(scrub2Uid);

            var session = Pair.Player ?? sPlayers.Sessions.First();
            sAdmin.PromoteHost(session);
            var observer = sEntMan.SpawnAtPosition("AdminObserver", new EntityCoordinates(grid.Owner, new Vector2(3.5f, 1.5f)));
            sPlayers.SetAttachedEntity(session, observer);
        });

        await Pair.RunTicksSync(10);

        var cState = client.ResolveDependency<IStateManager>();
        var cUi = client.ResolveDependency<IUserInterfaceManager>();
        var cOverlaySys = client.System<ClientMappingNetworkOverlaySystem>();

        // Enter MappingState and toggle Atmos overlay on
        await client.WaitAssertion(() =>
        {
            cState.RequestStateChange<MappingState>();
            Assert.That(cState.CurrentState, Is.InstanceOf<MappingState>());
            Assert.That(cUi.ActiveScreen, Is.InstanceOf<MappingScreen>());
        });

        await client.WaitPost(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            PressButton(screen.AtmosOverlayButton);
        });

        await Pair.RunTicksSync(10);

        // Verify snapshot contains all 4 devices
        await client.WaitAssertion(() =>
        {
            Assert.That(cOverlaySys.ActiveFlags.HasFlag(MappingNetworkOverlayFlags.Atmos), Is.True);
            Assert.That(cOverlaySys.LatestSnapshot, Is.Not.Null);
            Assert.That(cOverlaySys.LatestSnapshot!.TotalAtmosVents, Is.EqualTo(2));
            Assert.That(cOverlaySys.LatestSnapshot.TotalAtmosScrubbers, Is.EqualTo(2));
            Assert.That(cOverlaySys.LatestSnapshot.AtmosDevices.Count, Is.EqualTo(4));
        });

        // 1) Single vent configuration via UI
        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            Assert.That(cOverlaySys.TrySelectAtWorldPos(mapId, vent1Pos), Is.True);
            Assert.That(cOverlaySys.SelectedAtmosDevices.Count, Is.EqualTo(1));
            Assert.That(screen.AtmosDeviceConfigContainer.Visible, Is.True);
            Assert.That(screen.AtmosVentConfigSection.Visible, Is.True);
            Assert.That(screen.AtmosScrubberConfigSection.Visible, Is.False);

            PressButton(screen.AtmosVentEnabledButton); // ON -> OFF
            PressButton(screen.AtmosVentDirectionButton); // Releasing -> Siphoning
            PressButton(screen.AtmosVentIntCheckButton); // OFF -> ON
            PressButton(screen.AtmosVentLockoutOverrideButton); // OFF -> ON
            screen.AtmosVentExtBoundInput.Text = "125";
            screen.AtmosVentIntBoundInput.Text = "35";
            PressButton(screen.AtmosApplyDeviceConfigButton);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var v1 = sEntMan.GetComponent<GasVentPumpComponent>(vent1Uid);
            var v2 = sEntMan.GetComponent<GasVentPumpComponent>(vent2Uid);

            Assert.That(v1.Enabled, Is.False);
            Assert.That(v1.PumpDirection, Is.EqualTo(VentPumpDirection.Siphoning));
            Assert.That(v1.PressureChecks, Is.EqualTo(VentPressureBound.Both));
            Assert.That(v1.ExternalPressureBound, Is.EqualTo(125f).Within(0.01f));
            Assert.That(v1.InternalPressureBound, Is.EqualTo(35f).Within(0.01f));
            Assert.That(v1.PressureLockoutOverride, Is.True);

            // Vent 2 must remain untouched
            Assert.That(v2.Enabled, Is.True);
            Assert.That(v2.PumpDirection, Is.EqualTo(VentPumpDirection.Releasing));
            Assert.That(v2.PressureChecks, Is.EqualTo(VentPressureBound.ExternalBound));
            Assert.That(v2.ExternalPressureBound, Is.EqualTo(Atmospherics.OneAtmosphere).Within(0.01f));
            Assert.That(v2.InternalPressureBound, Is.EqualTo(0f).Within(0.01f));
            Assert.That(v2.PressureLockoutOverride, Is.False);
        });

        // 2) Multi-select both vents (Shift+Click additive) and verify Mixed fields are preserved unless edited
        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            Assert.That(cOverlaySys.TrySelectAtWorldPos(mapId, vent2Pos, additive: true), Is.True);
            Assert.That(cOverlaySys.SelectedAtmosDevices.Count, Is.EqualTo(2));

            Assert.That(screen.AtmosVentEnabledButton.Text, Is.EqualTo("Enabled: Mixed"));
            Assert.That(screen.AtmosVentDirectionButton.Text, Is.EqualTo("Dir: Mixed"));
            Assert.That(screen.AtmosVentIntCheckButton.Text, Is.EqualTo("Int Check: Mixed"));
            Assert.That(screen.AtmosVentLockoutOverrideButton.Text, Is.EqualTo("Ignore Lockout: Mixed"));
            Assert.That(screen.AtmosVentExtBoundInput.Text, Is.Empty);
            Assert.That(screen.AtmosVentExtBoundInput.PlaceHolder, Does.StartWith("Mixed"));

            // Only enable both vents; leave direction, bounds, and lockout override mixed
            PressButton(screen.AtmosVentEnabledButton); // Mixed -> ON
            PressButton(screen.AtmosApplyDeviceConfigButton);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var v1 = sEntMan.GetComponent<GasVentPumpComponent>(vent1Uid);
            var v2 = sEntMan.GetComponent<GasVentPumpComponent>(vent2Uid);

            Assert.That(v1.Enabled, Is.True);
            Assert.That(v2.Enabled, Is.True);

            // Previously differing fields must stay preserved on each vent
            Assert.That(v1.PumpDirection, Is.EqualTo(VentPumpDirection.Siphoning));
            Assert.That(v2.PumpDirection, Is.EqualTo(VentPumpDirection.Releasing));
            Assert.That(v1.ExternalPressureBound, Is.EqualTo(125f).Within(0.01f));
            Assert.That(v2.ExternalPressureBound, Is.EqualTo(Atmospherics.OneAtmosphere).Within(0.01f));
            Assert.That(v1.PressureLockoutOverride, Is.True);
            Assert.That(v2.PressureLockoutOverride, Is.False);
        });

        // Now explicitly edit External Bound across both selected vents
        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            Assert.That(screen.AtmosVentEnabledButton.Text, Is.EqualTo("Enabled: ON"));
            screen.AtmosVentExtBoundInput.Text = "150";
            PressButton(screen.AtmosApplyDeviceConfigButton);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var v1 = sEntMan.GetComponent<GasVentPumpComponent>(vent1Uid);
            var v2 = sEntMan.GetComponent<GasVentPumpComponent>(vent2Uid);
            Assert.That(v1.ExternalPressureBound, Is.EqualTo(150f).Within(0.01f));
            Assert.That(v2.ExternalPressureBound, Is.EqualTo(150f).Within(0.01f));
        });

        // 3) Configure Scrubber 1 individually, then box-select both scrubbers and verify mixed FilterGases preservation
        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            Assert.That(cOverlaySys.TrySelectAtWorldPos(mapId, scrub1Pos), Is.True);
            Assert.That(screen.AtmosScrubberConfigSection.Visible, Is.True);
            Assert.That(screen.AtmosVentConfigSection.Visible, Is.False);

            PressButton(screen.AtmosScrubberWideNetButton); // OFF -> ON
            screen.AtmosScrubberRateInput.Text = "120";
            var o2Btn = FindGasButton(screen, "O2");
            var plasmaBtn = FindGasButton(screen, "Plasma");
            PressButton(o2Btn); // OFF -> ON
            PressButton(plasmaBtn); // ON -> OFF
            PressButton(screen.AtmosApplyDeviceConfigButton);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var s1 = sEntMan.GetComponent<GasVentScrubberComponent>(scrub1Uid);
            Assert.That(s1.WideNet, Is.True);
            Assert.That(s1.TransferRate, Is.EqualTo(120f).Within(0.01f));
            Assert.That(Enumerable.Contains(s1.FilterGases, Gas.Oxygen), Is.True);
            Assert.That(Enumerable.Contains(s1.FilterGases, Gas.Plasma), Is.False);
        });

        // Box-select both scrubbers
        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            var box = new Box2(
                MathF.Min(scrub1Pos.X, scrub2Pos.X) - 0.5f,
                MathF.Min(scrub1Pos.Y, scrub2Pos.Y) - 0.5f,
                MathF.Max(scrub1Pos.X, scrub2Pos.X) + 0.5f,
                MathF.Max(scrub1Pos.Y, scrub2Pos.Y) + 0.5f);
            Assert.That(cOverlaySys.SelectAtmosDevicesInBox(mapId, box), Is.EqualTo(2));

            Assert.That(screen.AtmosScrubberWideNetButton.Text, Is.EqualTo("Wide Net: Mixed"));
            Assert.That(screen.AtmosScrubberRateInput.Text, Is.Empty);
            Assert.That(FindGasButton(screen, "O2*"), Is.Not.Null);
            Assert.That(FindGasButton(screen, "Plasma*"), Is.Not.Null);

            // Toggle ONLY Nitrogen ON; mixed O2/Plasma, WideNet, and TransferRate must stay untouched!
            var n2Btn = FindGasButton(screen, "N2");
            PressButton(n2Btn);
            PressButton(screen.AtmosApplyDeviceConfigButton);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var s1 = sEntMan.GetComponent<GasVentScrubberComponent>(scrub1Uid);
            var s2 = sEntMan.GetComponent<GasVentScrubberComponent>(scrub2Uid);

            Assert.That(Enumerable.Contains(s1.FilterGases, Gas.Nitrogen), Is.True);
            Assert.That(Enumerable.Contains(s2.FilterGases, Gas.Nitrogen), Is.True);

            // Preserved mixed properties
            Assert.That(Enumerable.Contains(s1.FilterGases, Gas.Oxygen), Is.True);
            Assert.That(Enumerable.Contains(s2.FilterGases, Gas.Oxygen), Is.False);
            Assert.That(Enumerable.Contains(s1.FilterGases, Gas.Plasma), Is.False);
            Assert.That(Enumerable.Contains(s2.FilterGases, Gas.Plasma), Is.True);
            Assert.That(s1.WideNet, Is.True);
            Assert.That(s2.WideNet, Is.False);
            Assert.That(s1.TransferRate, Is.EqualTo(120f).Within(0.01f));
            Assert.That(s2.TransferRate, Is.EqualTo(Atmospherics.MaxTransferRate).Within(0.01f));
        });

        // 4) Mixed Vent + Scrubber box selection updates both device kinds in one Apply, and Pipe Net selection works
        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            var allBox = new Box2(
                MathF.Min(vent1Pos.X, scrub2Pos.X) - 0.5f,
                MathF.Min(vent1Pos.Y, scrub2Pos.Y) - 0.5f,
                MathF.Max(vent1Pos.X, scrub2Pos.X) + 0.5f,
                MathF.Max(vent1Pos.Y, scrub2Pos.Y) + 0.5f);
            Assert.That(cOverlaySys.SelectAtmosDevicesInBox(mapId, allBox), Is.EqualTo(4));
            Assert.That(screen.AtmosVentConfigSection.Visible, Is.True);
            Assert.That(screen.AtmosScrubberConfigSection.Visible, Is.True);

            PressButton(screen.AtmosVentPresetOffButton); // Vents -> Enabled OFF
            PressButton(screen.AtmosScrubberDirectionButton); // Scrubbers -> Siphoning
            PressButton(screen.AtmosScrubberGasesAllButton); // Scrubbers -> All gases
            PressButton(screen.AtmosApplyDeviceConfigButton);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var v1 = sEntMan.GetComponent<GasVentPumpComponent>(vent1Uid);
            var v2 = sEntMan.GetComponent<GasVentPumpComponent>(vent2Uid);
            var s1 = sEntMan.GetComponent<GasVentScrubberComponent>(scrub1Uid);
            var s2 = sEntMan.GetComponent<GasVentScrubberComponent>(scrub2Uid);

            Assert.That(v1.Enabled, Is.False);
            Assert.That(v2.Enabled, Is.False);
            Assert.That(s1.PumpDirection, Is.EqualTo(ScrubberPumpDirection.Siphoning));
            Assert.That(s2.PumpDirection, Is.EqualTo(ScrubberPumpDirection.Siphoning));
            Assert.That(s1.FilterGases.Count, Is.EqualTo(Enum.GetValues<Gas>().Length));
            Assert.That(s2.FilterGases.Count, Is.EqualTo(Enum.GetValues<Gas>().Length));
        });

        // 5) Clicking a non-device pipe tile still selects the pipe net and exposes Select Vents / Select Scrubbers / Select All
        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            Assert.That(cOverlaySys.TrySelectAtWorldPos(mapId, pipeOnlyPos), Is.True);
            Assert.That(cOverlaySys.SelectedAtmosNet, Is.Not.Null);
            Assert.That(cOverlaySys.HasSelectedAtmosDevices, Is.False);
            Assert.That(screen.AtmosColorToolsContainer.Visible, Is.True);
            Assert.That(screen.AtmosSelectNetVentsButton.Visible, Is.True);
            Assert.That(screen.AtmosSelectNetScrubbersButton.Visible, Is.True);
            Assert.That(screen.AtmosSelectNetAllDevicesButton.Visible, Is.True);

            PressButton(screen.AtmosSelectNetVentsButton);
            Assert.That(cOverlaySys.SelectedAtmosDevices.Count, Is.EqualTo(2));
            Assert.That(cOverlaySys.SelectedAtmosDevices.All(d => d.Kind == MappingAtmosDeviceKind.Vent), Is.True);

            // Invalid numeric input must be caught client-side with an error message
            screen.AtmosVentExtBoundInput.Text = "-10";
            PressButton(screen.AtmosApplyDeviceConfigButton);
            Assert.That(screen.AtmosDeviceConfigStatusLabel.Visible, Is.True);
            Assert.That(screen.AtmosDeviceConfigStatusLabel.Text, Does.Contain("non-negative"));

            // Standard preset restores defaults cleanly
            PressButton(screen.AtmosVentPresetStandardButton);
            PressButton(screen.AtmosApplyDeviceConfigButton);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var v1 = sEntMan.GetComponent<GasVentPumpComponent>(vent1Uid);
            var v2 = sEntMan.GetComponent<GasVentPumpComponent>(vent2Uid);
            Assert.That(v1.Enabled, Is.True);
            Assert.That(v2.Enabled, Is.True);
            Assert.That(v1.PumpDirection, Is.EqualTo(VentPumpDirection.Releasing));
            Assert.That(v2.PumpDirection, Is.EqualTo(VentPumpDirection.Releasing));
            Assert.That(v1.ExternalPressureBound, Is.EqualTo(Atmospherics.OneAtmosphere).Within(0.01f));
            Assert.That(v2.ExternalPressureBound, Is.EqualTo(Atmospherics.OneAtmosphere).Within(0.01f));
        });

        // Verify narrowing a mixed selection to scrubbers only and jumping back to Pipe Net
        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) cUi.ActiveScreen!;
            var sharedNetId = cOverlaySys.SelectedAtmosDevices[0].PipeNetId;
            Assert.That(sharedNetId, Is.GreaterThan(0));
            Assert.That(cOverlaySys.SelectAtmosDevicesOnNet(sharedNetId, kindFilter: null), Is.True);
            Assert.That(cOverlaySys.SelectedAtmosDevices.Count, Is.EqualTo(4));

            Assert.That(cOverlaySys.FilterSelectedAtmosDevices(MappingAtmosDeviceKind.Scrubber), Is.True);
            Assert.That(cOverlaySys.SelectedAtmosDevices.Count, Is.EqualTo(2));
            Assert.That(cOverlaySys.SelectedAtmosDevices.All(d => d.Kind == MappingAtmosDeviceKind.Scrubber), Is.True);

            Assert.That(cOverlaySys.SelectAtmosNetById(sharedNetId), Is.True);
            Assert.That(cOverlaySys.SelectedAtmosNet, Is.Not.Null);
            Assert.That(cOverlaySys.HasSelectedAtmosDevices, Is.False);

            cState.RequestStateChange<MainScreen>();
        });
    }

    private static ContentButton FindGasButton(MappingScreen screen, string exactText)
    {
        foreach (var child in screen.AtmosScrubberGasesWrap.Children)
        {
            if (child is ContentButton btn && btn.Text == exactText)
                return btn;
        }

        throw new AssertionException($"Could not find scrubber gas button with text '{exactText}'.");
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
