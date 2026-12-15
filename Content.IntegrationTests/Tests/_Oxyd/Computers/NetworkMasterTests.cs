#nullable enable
using System.Linq;
using Content.Client._Oxyd.Computers.Programs;
using Content.Client._Oxyd.Computers.UI;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server._Oxyd.Computers;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._Oxyd.Computers;

public sealed class NetworkMasterTests : InteractionTest
{
    [Test]
    public async Task TestNetworkMasterGpsTopologyAndRouterLinks()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();

        EntityUid routerA = default;
        EntityUid routerB = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid apcHost = default;
        EntityUid apcComp = default;
        EntityUid camUid = default;
        EntityUid masterProg = default;

        string routerAGuid = string.Empty;
        string routerBGuid = string.Empty;
        string wsGuid = string.Empty;
        string apcGuid = string.Empty;
        string camGuid = string.Empty;

        await Server.WaitAssertion(() =>
        {
            // Ensure floor tiles exist under all spawned machines so static routers anchor on-grid.
            var mapSys = Server.System<SharedMapSystem>();
            var tileDefMan = Server.ResolveDependency<ITileDefinitionManager>();
            var platingTile = new Tile(tileDefMan[Plating].TileId);
            for (var x = 0; x <= 6; x++)
            {
                for (var y = 0; y <= 4; y++)
                {
                    mapSys.SetTile(MapData.Grid.Owner, MapData.Grid.Comp, new Vector2i(x, y), platingTile);
                }
            }

            var coords = SEntMan.GetCoordinates(TargetCoords);

            routerA = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerA, false);
            Assert.That(compSys.EnsureComputerBoundToHost((routerA, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerA)), out _), Is.True);

            routerB = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords.Offset(new System.Numerics.Vector2(3f, 0f)));
            powerSys.SetNeedsPower(routerB, false);
            Assert.That(compSys.EnsureComputerBoundToHost((routerB, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerB)), out _), Is.True);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);

            apcHost = SEntMan.SpawnEntity("APCBasic", coords.Offset(new System.Numerics.Vector2(3f, 1f)));
            powerSys.SetNeedsPower(apcHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((apcHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcHost)), out apcComp), Is.True);

            camUid = SEntMan.SpawnEntity("SurveillanceCameraSecurity", coords.Offset(new System.Numerics.Vector2(1f, 2f)));
            powerSys.SetNeedsPower(camUid, false);
        });
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            Assert.That(routerSys.LinkRouters(routerA, routerB), Is.True);

            routerAGuid = routerSys.EnsureDeviceGuid(routerA);
            routerBGuid = routerSys.EnsureDeviceGuid(routerB);
            wsGuid = routerSys.EnsureDeviceGuid(wsComp);
            apcGuid = routerSys.EnsureDeviceGuid(apcComp);
            camGuid = routerSys.EnsureDeviceGuid(camUid);

            // Install /bin/net_master.nte onto the workstation drive if not already present
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var driveUid, out var driveFs), Is.True);
            if (!driveFs!.Files.ContainsKey("/bin/net_master.nte"))
            {
                Assert.That(fsSys.TryWriteFile(driveUid!.Value, new ProgramVirtualFile
                {
                    Name = "net_master",
                    Extension = "nte",
                    Directory = "/bin/",
                    Size = 131072,
                    ProgramId = "OxydNetworkMasterProgram",
                    Title = "Network Master"
                }, driveFs), Is.True);
            }

            compSys.OpenComputerForActor(wsComp, SPlayer);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/net_master.nte", out var prog, out var err), Is.True, err);
            masterProg = prog!.Value;
            compSys.SwitchActiveProgram(wsComp, masterProg);
        });
        await RunTicks(10);

        // 1) Without GPS service, Network Master must report HasGpsService == false and plot no devices.
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var ui = GetControlFromChildren<NetworkMasterUiControl>(_ => true, win)!;
            Assert.That(ui.LastState, Is.Not.Null);
            Assert.That(ui.LastState!.IsOnline, Is.True);
            Assert.That(ui.LastState.HasGpsService, Is.False);
            Assert.That(ui.LastState.Devices, Is.Empty);
        });

        // 2) Spawn operational GpsServer and rescan topology.
        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var gpsHost = SEntMan.SpawnEntity("OxydGpsServer", coords);
            powerSys.SetNeedsPower(gpsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((gpsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(gpsHost)), out _), Is.True);
        });
        await RunTicks(12);

        await SendBui(ProgramUiKey.Key, new NetworkMasterActionMessage(NetworkMasterAction.Refresh), FromServer(masterProg));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var ui = GetControlFromChildren<NetworkMasterUiControl>(_ => true, win)!;
            var state = ui.LastState;
            Assert.That(state, Is.Not.Null);
            Assert.That(state!.IsOnline, Is.True);
            Assert.That(state.HasGpsService, Is.True, $"Expected GPS service available, got: {state.StatusMessage}");

            var byGuid = state.Devices.ToDictionary(d => d.Guid, StringComparer.OrdinalIgnoreCase);
            Assert.That(byGuid.ContainsKey(routerAGuid), Is.True, "Router A missing from Network Master topology.");
            Assert.That(byGuid.ContainsKey(routerBGuid), Is.True, "Router B missing from Network Master topology.");
            Assert.That(byGuid[routerAGuid].IsRouter, Is.True);
            Assert.That(byGuid[routerBGuid].IsRouter, Is.True);
            Assert.That(byGuid[routerAGuid].HasCoords, Is.True);

            Assert.That(byGuid.ContainsKey(wsGuid), Is.True, "Workstation GUID missing from Network Master topology.");
            Assert.That(byGuid.ContainsKey(apcGuid), Is.True, "APC GUID missing from Network Master topology.");
            Assert.That(byGuid.ContainsKey(camGuid), Is.True, "Camera GUID missing from Network Master topology.");

            Assert.That(byGuid[wsGuid].ConnectedRouterGuid, Is.Not.Null.And.Not.Empty);
            Assert.That(byGuid[apcGuid].ConnectedRouterGuid, Is.Not.Null.And.Not.Empty);
            Assert.That(byGuid[camGuid].ConnectedRouterGuid, Is.Not.Null.And.Not.Empty);

            var hasRouterLink = state.RouterLinks.Any(l =>
                (string.Equals(l.RouterAGuid, routerAGuid, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(l.RouterBGuid, routerBGuid, StringComparison.OrdinalIgnoreCase)) ||
                (string.Equals(l.RouterAGuid, routerBGuid, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(l.RouterBGuid, routerAGuid, StringComparison.OrdinalIgnoreCase)));
            Assert.That(hasRouterLink, Is.True, "Router-to-router link between Router A and Router B must be present.");

            var mapCtrl = GetControlFromChildren<OxydDeviceNavMapControl>(_ => true, ui)!;
            Assert.That(mapCtrl.MarkerCount, Is.GreaterThanOrEqualTo(5));
        });

        // 3) Immediate rescan must be blocked by the 20-second cooldown while preserving mapped devices.
        TimeSpan firstScanTime = default;
        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<NetworkMasterProgramComponent>(masterProg);
            Assert.That(progComp.LastScanTime, Is.Not.Null);
            firstScanTime = progComp.LastScanTime!.Value;
        });

        await SendBui(ProgramUiKey.Key, new NetworkMasterActionMessage(NetworkMasterAction.Refresh), FromServer(masterProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<NetworkMasterProgramComponent>(masterProg);
            Assert.That(progComp.LastScanTime, Is.EqualTo(firstScanTime), "Rescan within 20s cooldown must not update LastScanTime.");
            Assert.That(progComp.StatusMessage, Does.Contain("cooldown"));
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var ui = GetControlFromChildren<NetworkMasterUiControl>(_ => true, win)!;
            Assert.That(ui.LastState, Is.Not.Null);
            Assert.That(ui.LastState!.Devices, Is.Not.Empty, "Cooldown UI update must preserve plotted devices.");
            Assert.That(ui.LastState.StatusMessage, Does.Contain("cooldown"));
        });

        // 4) After 20 seconds elapse, scanning must succeed again.
        await RunSeconds(21f);
        await SendBui(ProgramUiKey.Key, new NetworkMasterActionMessage(NetworkMasterAction.Refresh), FromServer(masterProg));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<NetworkMasterProgramComponent>(masterProg);
            Assert.That(progComp.LastScanTime, Is.Not.Null);
            Assert.That(progComp.LastScanTime!.Value, Is.GreaterThan(firstScanTime));
            Assert.That(progComp.StatusMessage, Does.Contain("GPS Topology Active"));
        });
    }
}
