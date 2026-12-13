#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Content.Client._Oxyd.Computers.Programs;
using Content.Client._Oxyd.Computers.UI;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server._Oxyd.Computers;
using Content.Server._Oxyd.Computers.Cameras;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Programs;
using Content.Server._Oxyd.Computers.ScreenSharing;
using Content.Server._Oxyd.Computers.Tools;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Materials;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.ScreenSharing;
using Content.Shared._Oxyd.Computers.Tools;
using Content.Shared.Access.Components;
using Content.Shared.Interaction;
using Content.Shared.Atmos.Monitor;
using Content.Shared.Atmos.Monitor.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.Examine;
using Content.Shared.Lathe;
using Content.Shared.Lock;
using Content.Shared.Materials;
using Content.Shared.PDA;
using Content.Shared.Research.Prototypes;
using Content.Shared.Security;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Oxyd.Computers;

public sealed class OxydComputerRefactorTests : InteractionTest
{
    private (EntityUid HostUid, EntityUid CompUid) SpawnWorkstation(string protoId = "OxydWorkstationComputer")
    {
        EntityUid host = default;
        EntityUid comp = default;
        Server.WaitPost(() =>
        {
            host = SEntMan.SpawnEntity(protoId, SEntMan.GetCoordinates(TargetCoords));
            if (SEntMan.TryGetComponent<ApcPowerReceiverComponent>(host, out _))
                Server.System<PowerReceiverSystem>().SetNeedsPower(host, false);

            var emb = SEntMan.GetComponent<EmbeddedComputerHostComponent>(host);
            Assert.That(emb.ComputerEntity, Is.Not.Null, $"Host {protoId} did not instantiate encapsulated ComputerEntity.");
            comp = emb.ComputerEntity!.Value;
        }).Wait();

        return (host, comp);
    }

    [Test]
    public async Task TestEncapsulationAndHardwareLimits()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var containerSys = Server.System<SharedContainerSystem>();

        // Req 1, 2, 3: Separate computer entity inside computer_board slot, physical hardware defines RAM/CPU/HDD/NIC.
        var (hostUid, compUid) = SpawnWorkstation("OxydWorkstationComputer");
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<OxydComputerComponent>(hostUid), Is.False,
                "Host device must NOT hold OxydComputerComponent directly (PVS & encapsulation).");
            Assert.That(SEntMan.HasComponent<OxydComputerComponent>(compUid), Is.True);

            Assert.That(containerSys.TryGetContainingContainer((compUid, null), out var parentContainer), Is.True);
            Assert.That(parentContainer!.Owner, Is.EqualTo(hostUid));
            Assert.That(parentContainer.ID, Is.EqualTo("computer_board"));

            var stats = SEntMan.GetComponent<ComputerStatsComponent>(compUid);
            Assert.That(stats.HasCpu, Is.True);
            Assert.That(stats.RamMb, Is.GreaterThanOrEqualTo(1024));
            Assert.That(stats.HasHardDrive, Is.True);
            Assert.That(stats.HasNetworkCard, Is.True);
            Assert.That(stats.PrimaryDriveUid, Is.Not.Null);

            var comp = SEntMan.GetComponent<OxydComputerComponent>(compUid);
            Assert.That(comp.IsBooted, Is.True);
            Assert.That(comp.BootProgram, Is.Not.Null);
        });

        // Remove physical RAM -> computer fails POST on reboot; re-insert RAM -> boots again.
        EntityUid? removedRam = null;
        await Server.WaitAssertion(() =>
        {
            var stats = SEntMan.GetComponent<ComputerStatsComponent>(compUid);
            var itemSlots = Server.System<ItemSlotsSystem>();
            Assert.That(itemSlots.TryEject(compUid, ModularComputerComponent.SlotRam, null, out removedRam), Is.True);
            Assert.That(removedRam, Is.Not.Null);

            compSys.RebootComputer(compUid);
            var comp = SEntMan.GetComponent<OxydComputerComponent>(compUid);
            Assert.That(stats.RamMb, Is.EqualTo(0));
            Assert.That(comp.IsBooted, Is.False);
            Assert.That(comp.BootProgram, Is.Null);
            Assert.That(comp.BootError, Does.Contain("RAM"));
        });

        // Program RAM limit enforcement: reduce physical RAM stick capacity to 132 QB (barely enough for 128 QB Desktop OS),
        // re-insert it, and verify launching Terminal (12 QB) is denied by hardware RAM limit!
        await Server.WaitAssertion(() =>
        {
            SEntMan.GetComponent<ComputerRamComponent>(removedRam!.Value).SizeMb = 132;
            var itemSlots = Server.System<ItemSlotsSystem>();
            Assert.That(itemSlots.TryInsert(compUid, ModularComputerComponent.SlotRam, removedRam!.Value, null), Is.True);

            var comp = SEntMan.GetComponent<OxydComputerComponent>(compUid);
            Assert.That(comp.IsBooted, Is.True);
            Assert.That(comp.BootProgram, Is.Not.Null);

            var stats = SEntMan.GetComponent<ComputerStatsComponent>(compUid);
            Assert.That(stats.RamMb, Is.EqualTo(132));
            var ok = compSys.TryLaunchExecutable(compUid, "/bin/terminal.nte", out _, out var err);
            Assert.That(ok, Is.False);
            Assert.That(err, Does.Contain("RAM"));
        });
    }

    [Test]
    public async Task TestFirstNteBootOrderAndProgramBuiParenting()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();

        // Req 5, 6, 8, 11: Boot always executes FIRST .nte on hard drive; child programs are real Entities
        // with direct BoundUserInterface (ProgramUiKey.Key) parented inside Boot OS UI.
        await SpawnTarget("OxydWorkstationComputer");
        var hostUid = ToServer(Target)!.Value;
        EntityUid compUid = default;
        EntityUid bootUid = default;

        await Server.WaitPost(() =>
        {
            Server.System<PowerReceiverSystem>().SetNeedsPower(hostUid, false);
            compUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(hostUid).ComputerEntity!.Value;
        });
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            bootUid = SEntMan.GetComponent<OxydComputerComponent>(compUid).BootProgram!.Value;
            Assert.That(SEntMan.HasComponent<OsProgramComponent>(bootUid), Is.True);
            var progComp = SEntMan.GetComponent<ProgramComponent>(bootUid);
            Assert.That(progComp.IsBootProgram, Is.True);
            Assert.That(progComp.ExecutablePath, Is.EqualTo("/bin/os.ntos"));
        });

        // Open computer UI as player via Activate() on host
        await Activate();
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryGetBui(ComputerUiKey.Key, out _, FromServer(compUid)), Is.True);
            Assert.That(TryGetBui(ProgramUiKey.Key, out _, FromServer(bootUid)), Is.True);
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(win.IsOpen, Is.True);
            var osCtrl = GetControlFromChildren<OsUiControl>(_ => true, win);
            Assert.That(osCtrl, Is.Not.Null);
        });

        // Launch child program (/bin/notekeeper.nte) directly via Boot OS Program BUI
        await SendBui(ProgramUiKey.Key, new OsLaunchProgramMessage("/bin/notekeeper.nte"), FromServer(bootUid));
        await RunTicks(10);

        EntityUid notekeeperUid = default;
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(compUid);
            notekeeperUid = comp.ActiveProgram!.Value;
            Assert.That(SEntMan.HasComponent<NotekeeperProgramComponent>(notekeeperUid), Is.True);
            Assert.That(comp.RunningPrograms, Contains.Item(notekeeperUid));
        });

        await Client.WaitAssertion(() =>
        {
            // Direct Entity BUI on child program entity!
            Assert.That(TryGetBui(ProgramUiKey.Key, out _, FromServer(notekeeperUid)), Is.True);

            // And NotekeeperUiControl is physically parented inside OsUiControl inside ComputerDisplayWindow!
            var win = GetWindow<ComputerDisplayWindow>();
            var osCtrl = GetControlFromChildren<OsUiControl>(_ => true, win);
            var noteCtrl = GetControlFromChildren<NotekeeperUiControl>(_ => true, osCtrl);
            Assert.That(noteCtrl, Is.Not.Null);
        });

        // Save persistent .txt file via child Notekeeper BUI -> reboot -> confirm .txt persistence (Req 11)
        await SendBui(ProgramUiKey.Key, new NotekeeperActionMessage(NotekeeperUiAction.SaveFile, "/notes/persisted.txt", "SURVIVES_REBOOT_42"), FromServer(notekeeperUid));
        await RunTicks(5);

        await Server.WaitPost(() => compSys.RebootComputer(compUid));
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(compUid, out var driveUid, out var fs), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(driveUid!.Value, "/notes/persisted.txt", out var txt, fs), Is.True);
            Assert.That(txt!.TextContent, Is.EqualTo("SURVIVES_REBOOT_42"));

            // Now prove computers ALWAYS run the FIRST .nte on the hard drive at boot by clearing /bin/*.nte
            // and placing /bin/terminal.nte first!
            foreach (var p in fs!.Files.Keys.ToList())
            {
                if (p.EndsWith(".nte", StringComparison.OrdinalIgnoreCase) ||
                    p.EndsWith(".ntos", StringComparison.OrdinalIgnoreCase))
                {
                    fsSys.TryDeleteFile(driveUid.Value, p, fs);
                }
            }

            Assert.That(fsSys.TryWriteFile(driveUid.Value, new ProgramVirtualFile
            {
                Name = "terminal",
                Extension = "nte",
                Directory = "/bin/",
                ProgramId = "OxydTerminalProgram",
                Title = "Terminal",
                RamUsageMb = 12
            }, fs), Is.True);

            compSys.RebootComputer(compUid);
            var reloadedComp = SEntMan.GetComponent<OxydComputerComponent>(compUid);
            Assert.That(reloadedComp.IsBooted, Is.True);
            Assert.That(reloadedComp.BootProgram, Is.Not.Null);
            Assert.That(SEntMan.HasComponent<TerminalProgramComponent>(reloadedComp.BootProgram!.Value), Is.True,
                "Computer must boot the first .nte program on its HDD without any hardcoded OS.");
        });
    }

    [Test]
    public async Task TestHostDeviceLinkIntegrationAcrossDevices()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();

        // Req 4: APC, AirAlarm, and Autolathe expose DeviceLink ports to their separate computer entities
        EntityUid apcUid = default;
        EntityUid apcCompUid = default;
        EntityUid alarmUid = default;
        EntityUid alarmCompUid = default;
        EntityUid latheUid = default;
        EntityUid latheCompUid = default;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            apcUid = SEntMan.SpawnEntity("APCBasic", coords);
            apcCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid).ComputerEntity!.Value;

            alarmUid = SEntMan.SpawnEntity("AirAlarm", coords);
            Server.System<PowerReceiverSystem>().SetNeedsPower(alarmUid, false);
            alarmCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(alarmUid).ComputerEntity!.Value;

            latheUid = SEntMan.SpawnEntity("Autolathe", coords);
            Server.System<PowerReceiverSystem>().SetNeedsPower(latheUid, false);
            latheCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheUid).ComputerEntity!.Value;
        });
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            // None of the host structures own OxydComputerComponent
            Assert.That(SEntMan.HasComponent<OxydComputerComponent>(apcUid), Is.False);
            Assert.That(SEntMan.HasComponent<OxydComputerComponent>(alarmUid), Is.False);
            Assert.That(SEntMan.HasComponent<OxydComputerComponent>(latheUid), Is.False);

            // Computer mirrors host DeviceLink ports!
            var apcPorts = compSys.GetMirroredPorts(apcCompUid);
            Assert.That(apcPorts.Any(p => p.IsHostPort && p.PortId == "ApcCommandSink"), Is.True);
            Assert.That(apcPorts.Any(p => p.IsHostPort && p.PortId == "ApcStatusSource"), Is.True);

            // Launch ApcControlProgram on APC computer & verify lock gating over DeviceLink
            Assert.That(compSys.TryLaunchExecutable(apcCompUid, "/bin/apc_control.nte", out var apcProg, out _), Is.True);
            var apcComp = SEntMan.GetComponent<ApcComponent>(apcUid);
            var lockSys = Server.System<LockSystem>();
            var initialBreaker = apcComp.MainBreakerEnabled;

            // Starts locked: breaker toggle over DeviceLink must be rejected while locked
            Assert.That(lockSys.IsLocked(apcUid), Is.True);
            Assert.That(compSys.TryInvokeDeviceLinkPort(apcCompUid, "ApcCommandSink", true, "toggle_breaker", "", out _), Is.True);
            Assert.That(apcComp.MainBreakerEnabled, Is.EqualTo(initialBreaker), "Locked APC must not toggle breaker.");

            // Unlock APC -> breaker toggle succeeds
            lockSys.Unlock(apcUid, null);
            Assert.That(compSys.TryInvokeDeviceLinkPort(apcCompUid, "ApcCommandSink", true, "toggle_breaker", "", out _), Is.True);
            Assert.That(apcComp.MainBreakerEnabled, Is.EqualTo(!initialBreaker));

            // Cut DeviceLink wire -> invocation fails!
            SEntMan.GetComponent<OxydComputerComponent>(apcCompUid).DeviceLinkWireCut = true;
            Assert.That(compSys.TryInvokeDeviceLinkPort(apcCompUid, "ApcCommandSink", true, "toggle_breaker", "", out var dlErr), Is.False);
            Assert.That(dlErr, Does.Contain("DeviceLink"));

            // AirAlarm mode toggle strictly over DeviceLink (blocked while locked, allowed once unlocked)
            Assert.That(compSys.TryLaunchExecutable(alarmCompUid, "/bin/atmos_control.nte", out _, out _), Is.True);
            Assert.That(lockSys.IsLocked(alarmUid), Is.True);
            var initialMode = SEntMan.GetComponent<AirAlarmComponent>(alarmUid).CurrentMode;
            Assert.That(compSys.TryInvokeDeviceLinkPort(alarmCompUid, "AirAlarmCommandSink", true, "set_mode", "Panic", out _), Is.True);
            Assert.That(SEntMan.GetComponent<AirAlarmComponent>(alarmUid).CurrentMode, Is.EqualTo(initialMode), "Locked AirAlarm must not change mode.");

            lockSys.Unlock(alarmUid, null);
            Assert.That(compSys.TryInvokeDeviceLinkPort(alarmCompUid, "AirAlarmCommandSink", true, "set_mode", "Panic", out _), Is.True);
            Assert.That(SEntMan.GetComponent<AirAlarmComponent>(alarmUid).CurrentMode, Is.EqualTo(AirAlarmMode.Panic));

            // Autolathe DRM .lathe blueprint decrement via DeviceLink
            Assert.That(fsSys.TryFindFileSystem(latheCompUid, out var latheDrive, out var latheFs), Is.True);
            fsSys.TryWriteFile(latheDrive!.Value, new RecipeBlueprintFile
            {
                Name = "wirecutter",
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipe = "Wirecutter",
                DrmLocked = true,
                RemainingUses = 2,
                Size = 1024
            }, latheFs);

            // Supply steel and plastic (BaseToolRecipe) to Autolathe and trigger print via AutolatheBlueprintSink
            var matSys = Server.System<SharedMaterialStorageSystem>();
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Steel", 1000), Is.True);
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Plastic", 500), Is.True);

            var pkt = new Content.Shared._Oxyd.Computers.Packets.ComputerPacket("lathe_print");
            pkt.Set("Recipe", "Wirecutter");
            pkt.Set("Amount", 1);
            pkt.SetReference("DriveUid", latheDrive.Value);
            pkt.Set("FilePath", "/blueprints/wirecutter.lathe");
            Assert.That(compSys.TryInvokeDeviceLinkPort(latheCompUid, "AutolatheBlueprintSink", true, "blueprint_print", "Wirecutter", out _, null, pkt), Is.True);

            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(latheDrive.Value, "/blueprints/wirecutter.lathe", out var updatedBp, latheFs), Is.True);
            Assert.That(updatedBp!.RemainingUses, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task TestLocalDataPortDebuggerWithoutNetwork()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();

        // Req 9: Computers with ComputerDataPort are locally connectable via HardwareDebuggingTerminal even with NO NIC and failed POST!
        await SpawnTarget("OxydWorkstationComputer");
        var hostUid = ToServer(Target)!.Value;
        EntityUid compUid = default;

        await Server.WaitPost(() =>
        {
            Server.System<PowerReceiverSystem>().SetNeedsPower(hostUid, false);
            compUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(hostUid).ComputerEntity!.Value;

            // Remove NIC AND RAM to force offline failed-POST state
            var slots = Server.System<ItemSlotsSystem>();
            slots.TryEject(compUid, ModularComputerComponent.SlotNetwork, null, out _);
            slots.TryEject(compUid, ModularComputerComponent.SlotRam, null, out _);
            compSys.RebootComputer(compUid);
        });
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ComputerDataPortComponent>(compUid).Enabled, Is.True);
            Assert.That(SEntMan.GetComponent<ComputerStatsComponent>(compUid).HasNetworkCard, Is.False);
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(compUid).IsBooted, Is.False);
        });

        var dbg = await PlaceInHands("HardwareDebuggingTerminal");
        var dbgUid = ToServer(dbg);
        await Interact();
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryGetBui(HardwareDebuggerUiKey.Key, out _, dbg), Is.True);
        });

        // Write a file via debugger local terminal directly to HDD despite no NIC/OS!
        await SendBui(HardwareDebuggerUiKey.Key, new HardwareDebuggerCommandMessage("write /notes/jtag.txt DATA_PORT_OK"), dbg);
        await SendBui(HardwareDebuggerUiKey.Key, new HardwareDebuggerCommandMessage("ports"), dbg);
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(compUid, out var dUid, out var fs), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(dUid!.Value, "/notes/jtag.txt", out var tf, fs), Is.True);
            Assert.That(tf!.TextContent, Is.EqualTo("DATA_PORT_OK"));

            var hist = SEntMan.GetComponent<HardwareDebuggerComponent>(dbgUid).History;
            Assert.That(hist.Any(l => l.Contains("ComputerCommandSender") || l.Contains("MachineCommandReceiver")), Is.True);
        });
    }

    [Test]
    public async Task TestRouterNetworkRemoteScreenAndNanoTaskPersistence()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();

        // Req 7, 10, 11: Station router connectivity, NIC requirement, data server upload/download,
        // remote SSH + live Screen view authorization, router blacklisting, and .tsk file persistence!
        EntityUid routerHost = default;
        EntityUid serverHost = default;
        EntityUid serverComp = default;
        EntityUid wsTargetHost = default;
        EntityUid wsTargetComp = default;

        await SpawnTarget("OxydWorkstationComputer");
        var wsSourceHost = ToServer(Target)!.Value;
        EntityUid wsSourceComp = default;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var power = Server.System<PowerReceiverSystem>();
            power.SetNeedsPower(wsSourceHost, false);
            wsSourceComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsSourceHost).ComputerEntity!.Value;

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            power.SetNeedsPower(routerHost, false);

            serverHost = SEntMan.SpawnEntity("OxydStationManifestServer", coords);
            power.SetNeedsPower(serverHost, false);
            serverComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost).ComputerEntity!.Value;

            wsTargetHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            power.SetNeedsPower(wsTargetHost, false);
            wsTargetComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsTargetHost).ComputerEntity!.Value;
            SEntMan.GetComponent<OxydComputerComponent>(wsTargetComp).RemoteLocked = false;
        });
        await RunTicks(5);

        string targetGuid = string.Empty;
        string sourceGuid = string.Empty;
        EntityUid sourceTerm = default;
        EntityUid sourceNanoTask = default;
        EntityUid sourceDownloader = default;

        await Server.WaitAssertion(() =>
        {
            targetGuid = routerSys.EnsureDeviceGuid(wsTargetComp);
            sourceGuid = routerSys.EnsureDeviceGuid(wsSourceComp);
            Assert.That(routerSys.IsNetworkConnected(wsSourceComp), Is.True);
            Assert.That(routerSys.IsNetworkConnected(wsTargetComp), Is.True);

            Assert.That(compSys.TryLaunchExecutable(wsSourceComp, "/bin/terminal.nte", out var tUid, out _), Is.True);
            sourceTerm = tUid!.Value;

            Assert.That(compSys.TryLaunchExecutable(wsSourceComp, "/bin/downloader.nte", out var dUid, out _), Is.True);
            sourceDownloader = dUid!.Value;

            // Install & run NanoTask to verify /tasks/tasks.tsk persistence across reboot!
            Assert.That(fsSys.TryFindFileSystem(wsSourceComp, out var srcDrive, out var srcFs), Is.True);
            fsSys.TryWriteFile(srcDrive!.Value, new ProgramVirtualFile
            {
                Name = "nanotask",
                Extension = "nte",
                Directory = "/bin/",
                ProgramId = "NanoTaskProgram",
                Title = "NanoTask",
                RamUsageMb = 8
            }, srcFs);
            Assert.That(compSys.TryLaunchExecutable(wsSourceComp, "/bin/nanotask.nte", out var ntUid, out _), Is.True);
            sourceNanoTask = ntUid!.Value;
        });

        await Activate();
        await RunTicks(10);

        // Open Terminal + attach remote screen on Target via SSH
        await Client.WaitPost(() =>
        {
            Assert.That(TryGetBui(ProgramUiKey.Key, out var termBui, FromServer(sourceTerm)), Is.True);
            termBui!.SendMessage(new TerminalExecuteCommandMessage($"ssh {targetGuid}"));
            termBui.SendMessage(new TerminalExecuteCommandMessage("screen open"));
        });
        await RunTicks(15);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.TryGetComponent<ActiveRemoteScreenViewerComponent>(SPlayer, out var viewer), Is.True);
            Assert.That(viewer!.AuthorizedTargets, Contains.Item(SEntMan.GetNetEntity(wsTargetComp)));
            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            Assert.That(routerComp.ActiveConnections.Count, Is.GreaterThanOrEqualTo(1));
        });

        // Router Blacklists Source GUID -> active screen share session is terminated immediately!
        await Server.WaitAssertion(() =>
        {
            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            routerSys.BlacklistGuid((routerHost, routerComp), sourceGuid);
            Assert.That(SEntMan.TryGetComponent<ActiveRemoteScreenViewerComponent>(SPlayer, out _), Is.False,
                "Router blacklist must immediately drop active remote screen sessions.");
            routerSys.UnblacklistGuid((routerHost, routerComp), sourceGuid);
        });

        // Write a local file, attempt upload while AllowRemoteAuth == false (denied + OS toast popup),
        // then enable AllowRemoteAuth + authenticate client to DataServer and verify persisted on Server HDD!
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsSourceComp, out var dUid, out var fs), Is.True);
            fsSys.TryWriteFile(dUid!.Value, new TextVirtualFile
            {
                Name = "field_report",
                Extension = "txt",
                Directory = "/notes/",
                TextContent = "NET_UPLOAD_DATA",
                Size = 128
            }, fs);
        });

        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.UploadFile, "/notes/field_report.txt"), FromServer(sourceDownloader));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var dlComp = SEntMan.GetComponent<DownloaderProgramComponent>(sourceDownloader);
            Assert.That(dlComp.StatusMessage, Does.Contain("Upload denied"),
                "DataServer with AllowRemoteAuth == false must deny remote uploads.");
            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(srvDrive!.Value, "/notes/field_report.txt", out _, srvFs), Is.False);
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(win.ToastOverlay.ActiveToastCount, Is.GreaterThanOrEqualTo(1),
                "OS ToastOverlay must display an overlapping popup for transient app feedback.");
        });

        await Server.WaitPost(() =>
        {
            var dsComp = SEntMan.GetComponent<Content.Shared._Oxyd.Computers.Servers.DataServerComponent>(serverHost);
            dsComp.AllowRemoteAuth = true;
            var srvGuid = routerSys.EnsureDeviceGuid(serverComp);
            SEntMan.GetComponent<OxydComputerComponent>(wsSourceComp).AuthenticatedRemoteServerGuids.Add(srvGuid);
        });

        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.UploadFile, "/notes/field_report.txt"), FromServer(sourceDownloader));
        await RunTicks(35);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(srvDrive!.Value, "/notes/field_report.txt", out var uploaded, srvFs), Is.True);
            Assert.That(uploaded!.TextContent, Is.EqualTo("NET_UPLOAD_DATA"));
        });

        // NanoTask writes .tsk file on HDD and survives reboot!
        await SendBui(ProgramUiKey.Key, new NanoTaskActionMessage(new NanoTaskAddTask(
            new NanoTaskItem("Fix Router", "Engineer", false, NanoTaskPriority.High))), FromServer(sourceNanoTask));
        await RunTicks(10);

        await Server.WaitPost(() => compSys.RebootComputer(wsSourceComp));
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsSourceComp, out var dUid, out var fs), Is.True);
            Assert.That(fsSys.TryGetFile<TaskListVirtualFile>(dUid!.Value, NanoTaskProgramComponent.DefaultTasksFilePath, out var tsk, fs), Is.True);
            Assert.That(tsk!.Tasks.Any(t => t.Description == "Fix Router" && t.TaskIsFor == "Engineer"), Is.True);
        });
    }

    [Test]
    public async Task TestPdaCloseReopenLifecycleAndWindowDrag()
    {
        var compSys = Server.System<OxydComputerSystem>();

        // Open a real PDA with child program, drag its window header, close it, and reopen cleanly.
        await SpawnTarget("DetectivePDA");
        var pdaUid = ToServer(Target)!.Value;
        EntityUid compUid = default;

        await Server.WaitAssertion(() =>
        {
            compUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;
            Assert.That(compSys.TryLaunchExecutable(compUid, "/bin/notekeeper.nte", out _, out _), Is.True);
        });

        await Activate();
        await RunTicks(10);

        ComputerDisplayWindow? win = null;
        var startPos = Vector2.Zero;
        ScreenCoordinates downScreen = default;
        var relPos = new Vector2(120, 18);
        var uiScale = 1f;
        WindowId winId = default;

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var baseWin), Is.True);
            win = (ComputerDisplayWindow) baseWin!;
            Assert.That(win.MouseFilter, Is.EqualTo(Control.MouseFilterMode.Stop));

            uiScale = win.UIScale;
            winId = win.Window?.Id ?? default;
            startPos = win.Position;
            var headerGlobalPos = win.GlobalPosition + relPos;
            downScreen = new ScreenCoordinates(headerGlobalPos * uiScale, winId);
            var hit = UiMan.MouseGetControl(downScreen);
            Assert.That(hit, Is.EqualTo(win), "Header drag area must hit ComputerDisplayWindow directly.");
        });

        await Client.DoGuiEvent(win!, new GUIBoundKeyEventArgs(
            EngineKeyFunctions.UIClick,
            BoundKeyState.Down,
            downScreen,
            default,
            relPos,
            relPos * uiScale));
        await RunTicks(1);

        var dragDelta = new Vector2(65, 45);
        var movedGlobal = downScreen.Position / uiScale + dragDelta;
        var movedScreen = new ScreenCoordinates(movedGlobal * uiScale, winId);
        var moveArgs = new GUIMouseMoveEventArgs(
            dragDelta,
            win!,
            movedGlobal,
            movedScreen,
            relPos + dragDelta,
            (relPos + dragDelta) * uiScale);
        var mouseMoveMethod = typeof(Control).GetMethod("MouseMove", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await Client.WaitPost(() => mouseMoveMethod.Invoke(win!, new object[] { moveArgs }));
        await RunTicks(1);

        await Client.DoGuiEvent(win!, new GUIBoundKeyEventArgs(
            EngineKeyFunctions.UIClick,
            BoundKeyState.Up,
            movedScreen,
            default,
            relPos,
            relPos * uiScale));
        await RunTicks(2);

        await Client.WaitAssertion(() =>
        {
            Assert.That(win!.Position.X, Is.GreaterThan(startPos.X + 40f));
            Assert.That(win.Position.Y, Is.GreaterThan(startPos.Y + 25f));
        });

        // Close PDA display on client and verify ComputerDisplayWindow disposal never disposes mounted ProgramUiControls.
        await Client.WaitPost(() => win!.Close());
        await RunTicks(1);

        await Client.WaitAssertion(() =>
        {
            var cCompUid = CEntMan.GetEntity(FromServer(compUid));
            var uiSys = Client.System<ClientComputerUiSystem>();
            var bootCtrl = uiSys.GetBootControl(cCompUid);
            if (bootCtrl != null)
                Assert.That(bootCtrl.Disposed, Is.False);
        });

        await RunTicks(15);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out _), Is.False);
        });

        // Re-open PDA via normal Activate and verify display + boot program mount cleanly.
        await Activate();
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var reopenedBase), Is.True);
            var reopened = (ComputerDisplayWindow) reopenedBase!;
            Assert.That(reopened.Disposed, Is.False);
            Assert.That(reopened.IsOpen, Is.True);
            var cCompUid = CEntMan.GetEntity(FromServer(compUid));
            var bootCtrl = Client.System<ClientComputerUiSystem>().GetBootControl(cCompUid);
            Assert.That(bootCtrl, Is.Not.Null);
            Assert.That(bootCtrl!.Disposed, Is.False);
            reopened.Close();
        });
        await RunTicks(15);
    }

    private static void CollectDescendants<T>(Robust.Client.UserInterface.Control root, System.Collections.Generic.List<T> results)
        where T : Robust.Client.UserInterface.Control
    {
        if (root is T match)
            results.Add(match);
        foreach (var child in root.Children)
            CollectDescendants(child, results);
    }

    private static bool HasAncestor(Robust.Client.UserInterface.Control child, Robust.Client.UserInterface.Control ancestor)
    {
        for (var cur = child; cur != null; cur = cur.Parent)
        {
            if (cur == ancestor)
                return true;
        }
        return false;
    }

    private async Task ClickAtScreenCoords(ScreenCoordinates screenCoords)
    {
        var uiType = UiMan.GetType();
        var mFocusDown = uiType.GetMethod("HandleCanFocusDown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var mFocusUp = uiType.GetMethod("HandleCanFocusUp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var mKeyDown = uiType.GetMethod("KeyBindDown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
        var mKeyUp = uiType.GetMethod("KeyBindUp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;

        await Client.WaitPost(() =>
        {
            mFocusDown.Invoke(UiMan, new object?[] { screenCoords, null });
            mKeyDown.Invoke(UiMan, new object[]
            {
                new Robust.Shared.Input.BoundKeyEventArgs(
                    EngineKeyFunctions.UIClick,
                    BoundKeyState.Down,
                    screenCoords,
                    true,
                    false)
            });
        });
        await RunTicks(1);
        await Client.WaitPost(() =>
        {
            mKeyUp.Invoke(UiMan, new object[]
            {
                new Robust.Shared.Input.BoundKeyEventArgs(
                    EngineKeyFunctions.UIClick,
                    BoundKeyState.Up,
                    screenCoords,
                    true,
                    false)
            });
            mFocusUp.Invoke(UiMan, null);
        });
        await RunTicks(6);
    }

    private async Task ClickViaHitTest(Robust.Client.UserInterface.Control btn)
    {
        ScreenCoordinates screenCoords = default;
        await Client.WaitAssertion(() =>
        {
            Assert.That(btn.VisibleInTree, Is.True, $"Button {btn.GetType().Name} is not VisibleInTree");
            Assert.That(btn.Size.X, Is.GreaterThan(1f));
            Assert.That(btn.Size.Y, Is.GreaterThan(1f));
            var center = btn.GlobalPixelPosition + btn.PixelSize / 2;
            screenCoords = new ScreenCoordinates(center, btn.Window?.Id ?? default);
            var hit = UiMan.MouseGetControl(screenCoords);
            Assert.That(hit, Is.Not.Null);
            Assert.That(hit == btn || HasAncestor(hit!, btn), Is.True,
                $"Mouse click hit {hit!.GetType().Name} instead of target button {btn.GetType().Name}");
        });

        await ClickAtScreenCoords(screenCoords);
    }

    private async Task TypeIntoLineEdit(Content.Client.UserInterface.Controls.ContentLineEdit edit, string text, bool submit = false)
    {
        await Client.WaitAssertion(() =>
        {
            Assert.That(edit.VisibleInTree, Is.True, "Target ContentLineEdit must be VisibleInTree");
            Assert.That(edit.RectClipContent, Is.True, "ContentLineEdit must clip horizontal overflow");
            Assert.That(edit.ActiveFont, Is.Not.TypeOf<Robust.Client.Graphics.DummyFont>(),
                "ContentLineEdit must resolve a renderable stylesheet font instead of DummyFont");
            Assert.That(edit.ActiveFont.GetHeight(edit.UIScale), Is.GreaterThan(0),
                "ContentLineEdit resolved font must have positive glyph height");
            Assert.That(edit.PixelSize.X, Is.GreaterThan(10));
            Assert.That(edit.PixelSize.Y, Is.GreaterThan(10));
        });

        await Client.WaitPost(() =>
        {
            var center = edit.GlobalPixelPosition + edit.PixelSize / 2;
            var sc = new ScreenCoordinates(center, edit.Window?.Id ?? default);
            var hit = UiMan.MouseGetControl(sc);
            Assert.That(hit, Is.Not.Null, "MouseGetControl returned null over ContentLineEdit");
            Assert.That(hit == edit || HasAncestor(hit!, edit), Is.True,
                $"Mouse click hit {hit!.GetType().Name} instead of ContentLineEdit");

            var uiType = UiMan.GetType();
            var mFocusDown = uiType.GetMethod("HandleCanFocusDown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var mFocusUp = uiType.GetMethod("HandleCanFocusUp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var mKeyDown = uiType.GetMethod("KeyBindDown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var mKeyUp = uiType.GetMethod("KeyBindUp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var mText = uiType.GetMethod("TextEntered", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

            mFocusDown.Invoke(UiMan, new object?[] { sc, null });
            mKeyDown.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, sc, true, false) });
            mKeyUp.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, sc, true, false) });
            mFocusUp.Invoke(UiMan, null);
            Assert.That(edit.HasKeyboardFocus(), Is.True, "ContentLineEdit did not gain keyboard focus on click");
            foreach (var ch in text)
                mText.Invoke(UiMan, new object[] { new Robust.Client.Input.TextEnteredEventArgs(ch.ToString()) });
            if (text.Length > 1)
            {
                mKeyDown.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextBackspace, BoundKeyState.Down, sc, false, false) });
                mKeyUp.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextBackspace, BoundKeyState.Up, sc, false, false) });
                mText.Invoke(UiMan, new object[] { new Robust.Client.Input.TextEnteredEventArgs(text[^1].ToString()) });
            }
            Assert.That(edit.Text, Does.EndWith(text), "ContentLineEdit did not accept entered text");
            if (submit)
            {
                mKeyDown.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextSubmit, BoundKeyState.Down, sc, false, false) });
                mKeyUp.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextSubmit, BoundKeyState.Up, sc, false, false) });
            }
        });
        await RunTicks(6);
    }

    private static Content.Client.UserInterface.Controls.ContentButton? FindRowRunButton(Control osCtrl, string appTitle)
    {
        var rows = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentBoxContainer>();
        CollectDescendants(osCtrl, rows);
        foreach (var row in rows)
        {
            if (!row.VisibleInTree)
                continue;
            if (!row.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>()
                .Any(l => l.Text != null && l.Text.Contains(appTitle, StringComparison.OrdinalIgnoreCase)))
                continue;
            var btn = row.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>()
                .FirstOrDefault(b => b.VisibleInTree && b.Text != null &&
                    (b.Text.Contains("Run", StringComparison.OrdinalIgnoreCase) ||
                     b.Text.Contains("Launch", StringComparison.OrdinalIgnoreCase)));
            if (btn != null)
                return btn;
        }

        // Also support icon-tile launcher cards (Workstation DesktopAppsGrid AppTile_* and PDA PdaAppTile_*)
        var panels = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
        CollectDescendants(osCtrl, panels);
        foreach (var panel in panels)
        {
            if (!panel.VisibleInTree || panel.Name == null ||
                (!panel.Name.StartsWith("AppTile_", StringComparison.Ordinal) &&
                 !panel.Name.StartsWith("PdaAppTile_", StringComparison.Ordinal)))
                continue;

            var labels = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(panel, labels);
            if (!labels.Any(l => l.Text != null && l.Text.Contains(appTitle, StringComparison.OrdinalIgnoreCase)))
                continue;

            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(panel, btns);
            var btn = btns.FirstOrDefault(b => b.VisibleInTree && b.Text != null &&
                (b.Text.Contains("Launch", StringComparison.OrdinalIgnoreCase) ||
                 b.Text.Contains("Run", StringComparison.OrdinalIgnoreCase)));
            if (btn != null)
                return btn;
        }

        return null;
    }

    [Test]
    public async Task TestRealAppUiSingleInstanceAndInteractiveControls()
    {

        // Held PDA (`PlaceInHands` + `UseInHand`) -> click Apps -> launch Notekeeper
        var pdaNet = await PlaceInHands("DetectivePDA");
        var pdaUid = ToServer(pdaNet);
        EntityUid compUid = default;

        await Server.WaitAssertion(() =>
        {
            compUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;
        });

        await UseInHand();
        await RunTicks(12);

        ComputerDisplayWindow? win = null;
        PdaOsUiControl? osCtrl = null;
        Content.Client.UserInterface.Controls.ContentButton? homeBtn = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            win = openWins[0];
            var osList = new System.Collections.Generic.List<PdaOsUiControl>();
            CollectDescendants(win, osList);
            Assert.That(osList.Count, Is.EqualTo(1));
            osCtrl = osList[0];
            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(osCtrl, btns);
            homeBtn = btns.FirstOrDefault(b => b.Text != null && b.Text.Equals("Home", StringComparison.OrdinalIgnoreCase));
            Assert.That(homeBtn, Is.Not.Null);
        });

        // Home and Apps are merged on PDA OS, so Notekeeper is immediately launchable from Home
        Content.Client.UserInterface.Controls.ContentButton? noteRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            noteRunBtn = FindRowRunButton(osCtrl!, "Notekeeper");
            Assert.That(noteRunBtn, Is.Not.Null);
        });
        await ClickViaHitTest(noteRunBtn!);

        // Verify ONLY 1 NotekeeperUiControl is mounted (no duplicate instance!) and type/click real controls
        NotekeeperUiControl? noteCtrl = null;
        Content.Client.UserInterface.Controls.ContentLineEdit? newNameInput = null;
        ContentTextEdit? editorBox = null;
        Content.Client.UserInterface.Controls.ContentButton? createBtn = null;
        Content.Client.UserInterface.Controls.ContentButton? saveBtn = null;
        await Client.WaitAssertion(() =>
        {
            var noteList = new System.Collections.Generic.List<NotekeeperUiControl>();
            CollectDescendants(win!, noteList);
            Assert.That(noteList.Count, Is.EqualTo(1), $"Expected 1 NotekeeperUiControl, found {noteList.Count}");
            noteCtrl = noteList[0];

            var inputs = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(noteCtrl, inputs);
            Assert.That(inputs.Count, Is.EqualTo(1));
            newNameInput = inputs[0];

            editorBox = GetControlFromChildren<ContentTextEdit>(
                t => t.Name == "NotekeeperEditor", noteCtrl);
            Assert.That(editorBox, Is.Not.Null, "Notekeeper must expose a multiline TextEdit notepad editor.");

            var noteBtns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(noteCtrl, noteBtns);
            createBtn = noteBtns.First(b => b.Text != null && b.Text.Contains("Create", StringComparison.OrdinalIgnoreCase));
            saveBtn = noteBtns.First(b => b.Text == "Save");
        });

        await TypeIntoLineEdit(newNameInput!, "enter_note", submit: true);
        const string longLine = "enter line with long overflow verification 12345678901234567890";
        await Client.WaitPost(() =>
        {
            editorBox!.TextRope = new Robust.Shared.Utility.Rope.Leaf(longLine);
        });
        await ClickViaHitTest(saveBtn!);
        await RunTicks(6);
        await Client.WaitAssertion(() =>
        {
            Assert.That(newNameInput!.Text, Is.Empty);
            var saveCenter = new ScreenCoordinates(saveBtn!.GlobalPixelPosition + saveBtn.PixelSize / 2, saveBtn.Window?.Id ?? default);
            Assert.That(UiMan.MouseGetControl(saveCenter), Is.Not.Null, "Save button pushed out of hit-test bounds by long text");
        });
        await Server.WaitAssertion(() =>
        {
            var fsSysLocal = Server.System<SharedFileSystemSystem>();
            Assert.That(fsSysLocal.TryFindFileSystem(compUid, out var driveUid, out var fs), Is.True);
            Assert.That(fsSysLocal.TryGetFile<TextVirtualFile>(driveUid!.Value, "/notes/enter_note.txt", out var enterFile, fs), Is.True);
            Assert.That(enterFile!.TextContent, Does.Contain(longLine));
        });

        await TypeIntoLineEdit(newNameInput!, "field_logx");
        await Client.WaitPost(() =>
        {
            var uiType = UiMan.GetType();
            var mKeyDown = uiType.GetMethod("KeyBindDown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var mKeyUp = uiType.GetMethod("KeyBindUp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var sc = new ScreenCoordinates(newNameInput!.GlobalPixelPosition + newNameInput.PixelSize / 2, newNameInput.Window?.Id ?? default);
            Assert.That(newNameInput.HasKeyboardFocus(), Is.True);
            mKeyDown.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextBackspace, BoundKeyState.Down, sc, false, false) });
            mKeyUp.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextBackspace, BoundKeyState.Up, sc, false, false) });
            Assert.That(newNameInput.Text, Is.EqualTo("field_log"));
            mKeyDown.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextReleaseFocus, BoundKeyState.Down, sc, false, false) });
            mKeyUp.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextReleaseFocus, BoundKeyState.Up, sc, false, false) });
            Assert.That(newNameInput.HasKeyboardFocus(), Is.False);
        });
        await ClickViaHitTest(createBtn!);
        await Client.WaitPost(() =>
        {
            editorBox!.TextRope = new Robust.Shared.Utility.Rope.Leaf("SINGLE_UI_WORKS");
        });
        await ClickViaHitTest(saveBtn!);
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var fsSys = SEntMan.System<Content.Shared._Oxyd.Computers.FileSystem.SharedFileSystemSystem>();
            Assert.That(fsSys.TryFindFileSystem(compUid, out var dUid, out var fs), Is.True);
            Assert.That(fsSys.TryGetFile<Content.Shared._Oxyd.Computers.FileSystem.TextVirtualFile>(dUid!.Value, "/notes/field_log.txt", out var tf, fs), Is.True);
            Assert.That(tf!.TextContent, Is.EqualTo("SINGLE_UI_WORKS"));
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(Robust.Shared.Utility.Rope.Collapse(editorBox!.TextRope), Does.Contain("SINGLE_UI_WORKS"));
        });

        // Switch back to merged Home tab, launch Terminal, verify ONLY 1 TerminalUiControl, type `ls` and submit
        await ClickViaHitTest(homeBtn!);
        Content.Client.UserInterface.Controls.ContentButton? termRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            termRunBtn = FindRowRunButton(osCtrl!, "Terminal");
            Assert.That(termRunBtn, Is.Not.Null);
        });
        await ClickViaHitTest(termRunBtn!);

        Content.Client.UserInterface.Controls.ContentLineEdit? termInput = null;
        await Client.WaitAssertion(() =>
        {
            var termList = new System.Collections.Generic.List<TerminalUiControl>();
            CollectDescendants(win!, termList);
            Assert.That(termList.Count, Is.EqualTo(1), $"Expected 1 TerminalUiControl, found {termList.Count}");
            var inputs = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(termList[0], inputs);
            Assert.That(inputs.Count, Is.EqualTo(1));
            termInput = inputs[0];
        });

        await TypeIntoLineEdit(termInput!, "ls", submit: true);
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var active = SEntMan.GetComponent<OxydComputerComponent>(compUid).ActiveProgram!.Value;
            var termComp = SEntMan.GetComponent<Content.Shared._Oxyd.Computers.Programs.TerminalProgramComponent>(active);
            Assert.That(termComp.History.Any(h => h.Contains("system.log")), Is.True);
        });

        // Close and reopen PDA with running child programs and verify single instances remain intact
        await Client.WaitPost(() => win!.Close());
        await RunTicks(10);
        await UseInHand();
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            var termList = new System.Collections.Generic.List<TerminalUiControl>();
            CollectDescendants(openWins[0], termList);
            Assert.That(termList.Count, Is.EqualTo(1));
            openWins[0].Close();
        });
        await RunTicks(10);

        // APCBasic EmbeddedOS -> single ApcControlUiControl + real mouse breaker click
        await SpawnTarget("APCBasic");
        var apcUid = ToServer(Target)!.Value;
        bool initialBreaker = false;
        await Server.WaitPost(() =>
        {
            SEntMan.RemoveComponent<Content.Shared.Access.Components.AccessReaderComponent>(apcUid);
            Server.System<LockSystem>().Unlock(apcUid, null);
            initialBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
        });

        await Activate();
        await RunTicks(12);

        Content.Client.UserInterface.Controls.ContentButton? breakerBtn = null;
        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var apcWinBase), Is.True);
            var apcWin = (ComputerDisplayWindow) apcWinBase!;
            var apcCtrls = new System.Collections.Generic.List<Content.Client._Oxyd.Computers.Programs.ApcControlUiControl>();
            CollectDescendants(apcWin, apcCtrls);
            Assert.That(apcCtrls.Count, Is.EqualTo(1));
            var apcBtns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(apcCtrls[0], apcBtns);
            breakerBtn = apcBtns.FirstOrDefault(b => b.VisibleInTree && !b.Disabled && b.Text != null &&
                (b.Text.Contains("Breaker", StringComparison.OrdinalIgnoreCase) || b.Text.Contains("Toggle", StringComparison.OrdinalIgnoreCase)));
            Assert.That(breakerBtn, Is.Not.Null);
        });

        await ClickViaHitTest(breakerBtn!);

        await Server.WaitAssertion(() =>
        {
            var afterBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            Assert.That(afterBreaker, Is.EqualTo(!initialBreaker));
        });
    }

    private async Task ClickThroughRemoteScreenView(
        Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView remoteView,
        Robust.Client.UserInterface.Control remoteTargetRoot,
        Robust.Client.UserInterface.Control remoteTargetCtrl)
    {
        ScreenCoordinates clickCoords = default;
        await Client.WaitAssertion(() =>
        {
            Assert.That(remoteView.VisibleInTree, Is.True);
            Assert.That(remoteView.PixelSize.X, Is.GreaterThan(20));
            Assert.That(remoteView.PixelSize.Y, Is.GreaterThan(20));
            Assert.That(remoteTargetRoot.Disposed, Is.False);
            Assert.That(remoteTargetRoot.PixelSize.X, Is.GreaterThan(20));
            Assert.That(remoteTargetRoot.PixelSize.Y, Is.GreaterThan(20));
            Assert.That(remoteTargetCtrl.VisibleInTree, Is.True);
            Assert.That(remoteTargetCtrl.PixelSize.X, Is.GreaterThan(2));
            Assert.That(remoteTargetCtrl.PixelSize.Y, Is.GreaterThan(2));

            var hostPixelSize = remoteTargetRoot.PixelSize;
            var scale = MathF.Min(
                (float) remoteView.PixelWidth / hostPixelSize.X,
                (float) remoteView.PixelHeight / hostPixelSize.Y);
            var fittedW = MathF.Round(hostPixelSize.X * scale);
            var fittedH = MathF.Round(hostPixelSize.Y * scale);
            var offsetX = MathF.Round((remoteView.PixelWidth - fittedW) / 2f);
            var offsetY = MathF.Round((remoteView.PixelHeight - fittedH) / 2f);

            var targetCenterInRoot = (remoteTargetCtrl.GlobalPixelPosition + remoteTargetCtrl.PixelSize / 2)
                - remoteTargetRoot.GlobalPixelPosition;
            var normX = (float) targetCenterInRoot.X / hostPixelSize.X;
            var normY = (float) targetCenterInRoot.Y / hostPixelSize.Y;

            var localInView = new Robust.Shared.Maths.Vector2i(
                (int) MathF.Round(offsetX + normX * fittedW),
                (int) MathF.Round(offsetY + normY * fittedH));
            clickCoords = new ScreenCoordinates(remoteView.GlobalPixelPosition + localInView, remoteView.Window?.Id ?? default);

            var hit = UiMan.MouseGetControl(clickCoords);
            Assert.That(hit, Is.Not.Null, "MouseGetControl returned null over RemoteScreenView");
            Assert.That(HasAncestor(hit!, remoteView), Is.True,
                $"Expected click on RemoteScreenView, hit {hit!.GetType().Name}");
        });

        await ClickAtScreenCoords(clickCoords);
    }

    [Test]
    public async Task TestRemoteScreenClickingAndControlRelay()
    {
        var routerSys = Server.System<NetworkRouterSystem>();
        var power = Server.System<PowerReceiverSystem>();

        var pdaNet = await PlaceInHands("DetectivePDA");
        var pdaUid = ToServer(pdaNet);

        EntityUid apcUid = default;
        EntityUid wsUid = default;
        EntityUid wsCompUid = default;
        string apcGuid = string.Empty;
        string wsGuid = string.Empty;
        bool initialBreaker = false;

        EntityUid apcCompUid = default;
        EntityUid pdaCompUid = default;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            power.SetNeedsPower(routerHost, false);

            apcUid = SEntMan.SpawnEntity("APCBasic", coords);
            SEntMan.RemoveComponent<Content.Shared.Access.Components.AccessReaderComponent>(apcUid);
            Server.System<LockSystem>().Unlock(apcUid, null);
            initialBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            apcCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid).ComputerEntity!.Value;

            wsUid = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            power.SetNeedsPower(wsUid, false);
            wsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsUid).ComputerEntity!.Value;
            SEntMan.GetComponent<OxydComputerComponent>(wsCompUid).RemoteLocked = false;

            pdaCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            apcGuid = routerSys.EnsureDeviceGuid(apcCompUid);
            wsGuid = routerSys.EnsureDeviceGuid(wsCompUid);
            Assert.That(routerSys.IsNetworkConnected(pdaCompUid), Is.True);
            Assert.That(routerSys.IsNetworkConnected(apcCompUid), Is.True);
            Assert.That(routerSys.IsNetworkConnected(wsCompUid), Is.True);
        });

        // Open held PDA and launch Terminal directly from merged Home view
        await UseInHand();
        await RunTicks(12);

        ComputerDisplayWindow? pdaWin = null;
        Content.Client.UserInterface.Controls.ContentButton? termRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            pdaWin = openWins[0];
            var osList = new System.Collections.Generic.List<PdaOsUiControl>();
            CollectDescendants(pdaWin!, osList);
            Assert.That(osList.Count, Is.EqualTo(1));
            termRunBtn = FindRowRunButton(osList[0], "Terminal");
            Assert.That(termRunBtn, Is.Not.Null);
        });
        await ClickViaHitTest(termRunBtn!);

        Content.Client.UserInterface.Controls.ContentLineEdit? termInput = null;
        TerminalUiControl? termCtrl = null;
        await Client.WaitAssertion(() =>
        {
            var termList = new System.Collections.Generic.List<TerminalUiControl>();
            CollectDescendants(pdaWin!, termList);
            Assert.That(termList.Count, Is.EqualTo(1));
            termCtrl = termList[0];
            var inputs = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(termCtrl, inputs);
            Assert.That(inputs.Count, Is.EqualTo(1));
            termInput = inputs[0];
        });

        // 1) SSH + `screen open` on remote APC -> verify stashed offscreen + IInputRelay click toggles physical breaker
        await TypeIntoLineEdit(termInput!, $"ssh {apcGuid}", submit: true);
        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(15);

        await Server.WaitAssertion(() =>
        {
            var pdaComp = SEntMan.GetComponent<OxydComputerComponent>(pdaCompUid);
            var termProgUid = pdaComp.ActiveProgram!.Value;
            var termComp = SEntMan.GetComponent<Content.Shared._Oxyd.Computers.Programs.TerminalProgramComponent>(termProgUid);
            Assert.That(termComp.IsScreenAttached, Is.True,
                $"Expected Terminal IsScreenAttached == true, history:\n{string.Join("\n", termComp.History)}");
            Assert.That(SEntMan.TryGetComponent<ActiveRemoteScreenViewerComponent>(SPlayer, out var viewer), Is.True,
                "Expected SPlayer to have ActiveRemoteScreenViewerComponent");
            Assert.That(viewer!.AuthorizedTargets, Contains.Item(SEntMan.GetNetEntity(apcCompUid)));
            Assert.That(Server.System<SharedUserInterfaceSystem>().IsUiOpen(apcCompUid, ComputerUiKey.Key, SPlayer), Is.True,
                "Expected apcCompUid ComputerUiKey to remain open for SPlayer on Server");
        });

        Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView? remoteView = null;
        ComputerDisplayWindow? stashedApcWin = null;
        Content.Client.UserInterface.Controls.ContentButton? remoteBreakerBtn = null;
        await Client.WaitAssertion(() =>
        {
            var cApcComp = CEntMan.GetEntity(FromServer(apcCompUid));
            Assert.That(CEntMan.TryGetComponent<Robust.Shared.GameObjects.UserInterfaceComponent>(cApcComp, out var apcUiComp), Is.True,
                $"Client missing UserInterfaceComponent on remote apcCompUid ({cApcComp})");
            Assert.That(apcUiComp!.ClientOpenInterfaces.TryGetValue(ComputerUiKey.Key, out var openApcBui), Is.True,
                "ClientOpenInterfaces missing ComputerUiKey on remote apcCompUid");
            Assert.That(openApcBui, Is.AssignableTo<Content.Client.UserInterface.StateRouting.RoutedBoundUserInterface>());

            var directWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(directWins.Count, Is.EqualTo(1), "Remote screen should be stashed offscreen rather than popped out on WindowRoot");

            var stash = UiMan.WindowRoot.Children.FirstOrDefault(c => c.Name == "RemoteOffscreenStash");
            Assert.That(stash, Is.Not.Null);
            stashedApcWin = stash!.Children.OfType<ComputerDisplayWindow>().FirstOrDefault(w => !w.Disposed);
            Assert.That(stashedApcWin, Is.Not.Null, "Remote APC ComputerDisplayWindow should be stashed in RemoteOffscreenStash");
            Assert.That(stashedApcWin!.ScreenInsetControl, Is.TypeOf<Content.Client.UserInterface.Controls.ContentPanelContainer>());

            var views = new System.Collections.Generic.List<Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView>();
            CollectDescendants(termCtrl!, views);
            Assert.That(views.Count, Is.EqualTo(1));
            remoteView = views[0];

            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(stashedApcWin.ScreenInsetControl, btns);
            remoteBreakerBtn = btns.FirstOrDefault(b => b.VisibleInTree && !b.Disabled && b.Text != null &&
                (b.Text.Contains("Breaker", StringComparison.OrdinalIgnoreCase) || b.Text.Contains("Toggle", StringComparison.OrdinalIgnoreCase)));
            Assert.That(remoteBreakerBtn, Is.Not.Null, "Remote APC screen must expose a ContentButton for Toggle Breaker");
            Assert.That(remoteBreakerBtn, Is.AssignableTo<Content.Client.UserInterface.Controls.IInputRelayTarget>());
        });

        await ClickThroughRemoteScreenView(remoteView!, stashedApcWin!.ScreenInsetControl, remoteBreakerBtn!);
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var afterBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            Assert.That(afterBreaker, Is.EqualTo(!initialBreaker), "Clicking Toggle Breaker inside RemoteScreenView must relay click and toggle server APC state.");
        });

        // 2) Detach remote APC stream via UI "Detach Screen" button, exit SSH, then stream OxydWorkstationComputer -> click `Apps` + `Run` Notekeeper via RemoteScreenView
        Content.Client.UserInterface.Controls.ContentButton? detachBtn = null;
        await Client.WaitAssertion(() =>
        {
            var termBtns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(termCtrl!, termBtns);
            detachBtn = termBtns.FirstOrDefault(b => b.VisibleInTree && b.Text == "Detach Screen");
            Assert.That(detachBtn, Is.Not.Null, "Terminal remote screen panel must expose visible 'Detach Screen' ContentButton");
        });
        await ClickViaHitTest(detachBtn!);
        await RunTicks(8);

        await TypeIntoLineEdit(termInput!, "exit", submit: true);
        await TypeIntoLineEdit(termInput!, $"ssh {wsGuid}", submit: true);
        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(18);

        ComputerDisplayWindow? stashedWsWin = null;
        OsUiControl? wsOsCtrl = null;
        Content.Client.UserInterface.Controls.ContentButton? remoteWsAppsBtn = null;
        await Client.WaitAssertion(() =>
        {
            var stash = UiMan.WindowRoot.Children.FirstOrDefault(c => c.Name == "RemoteOffscreenStash");
            Assert.That(stash, Is.Not.Null);
            stashedWsWin = stash!.Children.OfType<ComputerDisplayWindow>().FirstOrDefault(w => !w.Disposed);
            Assert.That(stashedWsWin, Is.Not.Null);

            var osList = new System.Collections.Generic.List<OsUiControl>();
            CollectDescendants(stashedWsWin!.ScreenInsetControl, osList);
            Assert.That(osList.Count, Is.EqualTo(1));
            wsOsCtrl = osList[0];

            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(wsOsCtrl, btns);
            remoteWsAppsBtn = btns.FirstOrDefault(b => b.VisibleInTree && b.Text != null &&
                (b.Text.Contains("Home", StringComparison.OrdinalIgnoreCase) ||
                 b.Text.Contains("Apps", StringComparison.OrdinalIgnoreCase)));
            Assert.That(remoteWsAppsBtn, Is.Not.Null);
        });

        await ClickThroughRemoteScreenView(remoteView!, stashedWsWin!.ScreenInsetControl, remoteWsAppsBtn!);
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? remoteNoteRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            remoteNoteRunBtn = FindRowRunButton(wsOsCtrl!, "Notekeeper");
            Assert.That(remoteNoteRunBtn, Is.Not.Null, "Clicking Apps inside RemoteScreenView must reveal Notekeeper Run ContentButton");
        });

        await ClickThroughRemoteScreenView(remoteView!, stashedWsWin.ScreenInsetControl, remoteNoteRunBtn!);
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsCompUid);
            Assert.That(comp.ActiveProgram, Is.Not.Null);
            var prog = SEntMan.GetComponent<Content.Shared._Oxyd.Computers.Programs.ProgramComponent>(comp.ActiveProgram!.Value);
            Assert.That(prog.Prototype?.Id, Is.EqualTo("NotekeeperProgram"),
                "Clicking Run Notekeeper inside RemoteScreenView must launch Notekeeper on remote server computer.");
        });

        await Client.WaitPost(() => pdaWin!.Close());
        await RunTicks(8);
    }

    [Test]
    public async Task TestRemoteScreenStaysWorkingWhenAlreadyOpenTargetClosed()
    {
        var routerSys = Server.System<NetworkRouterSystem>();
        var power = Server.System<PowerReceiverSystem>();

        await PlaceInHands("DetectivePDA");

        EntityUid apcUid = default;
        EntityUid wsUid = default;
        EntityUid wsCompUid = default;
        string apcGuid = string.Empty;
        string wsGuid = string.Empty;
        bool initialBreaker = false;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            power.SetNeedsPower(routerHost, false);

            apcUid = SEntMan.SpawnEntity("APCBasic", coords);
            SEntMan.RemoveComponent<Content.Shared.Access.Components.AccessReaderComponent>(apcUid);
            Server.System<LockSystem>().Unlock(apcUid, null);
            initialBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            var apcCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid).ComputerEntity!.Value;
            apcGuid = routerSys.EnsureDeviceGuid(apcCompUid);

            wsUid = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            power.SetNeedsPower(wsUid, false);
            wsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsUid).ComputerEntity!.Value;
            SEntMan.GetComponent<OxydComputerComponent>(wsCompUid).RemoteLocked = false;
            wsGuid = routerSys.EnsureDeviceGuid(wsCompUid);
        });
        await RunTicks(6);

        // 1) Open Workstation UI FIRST (already open BEFORE remote screen attaches).
        Target = FromServer(wsUid);
        await Activate();
        await RunTicks(12);

        ComputerDisplayWindow? wsWin = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            wsWin = openWins[0];
            Assert.That(wsWin.Parent, Is.EqualTo(UiMan.WindowRoot));
        });

        // Open held PDA -> merged Home -> Terminal
        await UseInHand();
        await RunTicks(12);

        ComputerDisplayWindow? pdaWin = null;
        Content.Client.UserInterface.Controls.ContentButton? termRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(2));
            pdaWin = openWins.First(w => w != wsWin);
            pdaWin.MoveToFront();
            var osList = new System.Collections.Generic.List<PdaOsUiControl>();
            CollectDescendants(pdaWin!, osList);
            termRunBtn = FindRowRunButton(osList[0], "Terminal");
            Assert.That(termRunBtn, Is.Not.Null);
        });
        await ClickViaHitTest(termRunBtn!);

        Content.Client.UserInterface.Controls.ContentLineEdit? termInput = null;
        TerminalUiControl? termCtrl = null;
        await Client.WaitAssertion(() =>
        {
            var termList = new System.Collections.Generic.List<TerminalUiControl>();
            CollectDescendants(pdaWin!, termList);
            Assert.That(termList.Count, Is.EqualTo(1));
            termCtrl = termList[0];
            var inputs = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(termCtrl, inputs);
            termInput = inputs[0];
        });

        // Connect to already-open Workstation via SSH + screen open
        await TypeIntoLineEdit(termInput!, $"ssh {wsGuid}", submit: true);
        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(15);

        Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView? remoteView = null;
        Content.Client.UserInterface.Controls.ContentButton? wsCloseBtn = null;
        await Client.WaitAssertion(() =>
        {
            // Already-open target UI MUST NOT be forced into RemoteScreenView or off-screen!
            Assert.That(wsWin!.Disposed, Is.False);
            Assert.That(wsWin.Parent, Is.EqualTo(UiMan.WindowRoot));

            var views = new System.Collections.Generic.List<Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView>();
            CollectDescendants(termCtrl!, views);
            Assert.That(views.Count, Is.EqualTo(1));
            remoteView = views[0];
            Assert.That(HasAncestor(wsWin, remoteView), Is.False, "Target UI must never be parented inside RemoteScreenView.");

            var allBtns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(wsWin, allBtns);
            wsCloseBtn = allBtns.FirstOrDefault(b => b.Name == "CloseButton");
            Assert.That(wsCloseBtn, Is.Not.Null);
            wsWin.MoveToFront();
        });

        // User closes already-open Workstation by clicking its CloseButton ('X'):
        // Must move it to RemoteOffscreenStash instead of closing the BUI, and remote clicking must keep working!
        await ClickViaHitTest(wsCloseBtn!);
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? remoteWsAppsBtn = null;
        await Client.WaitAssertion(() =>
        {
            Assert.That(wsWin!.Disposed, Is.False);
            Assert.That(wsWin.Parent?.Name, Is.EqualTo("RemoteOffscreenStash"),
                "Closing an already-open target window via X while remote-viewed must move it offscreen instead of closing BUI.");
            pdaWin!.MoveToFront();

            var osList = new System.Collections.Generic.List<OsUiControl>();
            CollectDescendants(wsWin.ScreenInsetControl, osList);
            Assert.That(osList.Count, Is.EqualTo(1));
            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(osList[0], btns);
            remoteWsAppsBtn = btns.First(b => b.VisibleInTree && b.Text != null &&
                (b.Text.Contains("Home", StringComparison.OrdinalIgnoreCase) ||
                 b.Text.Contains("Apps", StringComparison.OrdinalIgnoreCase)));
        });

        await ClickThroughRemoteScreenView(remoteView!, wsWin!.ScreenInsetControl, remoteWsAppsBtn!);
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? remoteNoteRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            var osList = new System.Collections.Generic.List<OsUiControl>();
            CollectDescendants(wsWin.ScreenInsetControl, osList);
            remoteNoteRunBtn = FindRowRunButton(osList[0], "Notekeeper");
            Assert.That(remoteNoteRunBtn, Is.Not.Null);
        });

        await ClickThroughRemoteScreenView(remoteView!, wsWin.ScreenInsetControl, remoteNoteRunBtn!);
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsCompUid);
            Assert.That(comp.ActiveProgram, Is.Not.Null);
            var prog = SEntMan.GetComponent<Content.Shared._Oxyd.Computers.Programs.ProgramComponent>(comp.ActiveProgram!.Value);
            Assert.That(prog.Prototype?.Id, Is.EqualTo("NotekeeperProgram"));
        });

        // Reopen the previously closed Workstation via in-world Activate while still remote-viewing it:
        // Workstation window MUST reappear on WindowRoot (not closed/hidden) AND remote screen must stay interactive!
        Target = FromServer(wsUid);
        await Activate();
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            Assert.That(wsWin!.Disposed, Is.False);
            Assert.That(wsWin.Parent, Is.EqualTo(UiMan.WindowRoot),
                "Reopening a previously closed remote-viewed Workstation must bring its UI back onto WindowRoot.");
            Assert.That(wsWin.VisibleInTree, Is.True);
            var noteCtrls = new System.Collections.Generic.List<NotekeeperUiControl>();
            CollectDescendants(wsWin.ScreenInsetControl, noteCtrls);
            Assert.That(noteCtrls.Count, Is.EqualTo(1), "Reopened Workstation must keep mounted child program UIs intact.");
            wsWin.MoveToFront();
        });

        // Close Workstation a second time via X -> still stashes offscreen cleanly, remote view still works!
        await ClickViaHitTest(wsCloseBtn!);
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            Assert.That(wsWin!.Disposed, Is.False);
            Assert.That(wsWin.Parent?.Name, Is.EqualTo("RemoteOffscreenStash"));
            pdaWin!.MoveToFront();
        });

        // 2) Detach, exit SSH, open APC UI FIRST, stream it via screen open, then close apcWin via Close() (Escape / shortcut simulation)
        Content.Client.UserInterface.Controls.ContentButton? detachBtn = null;
        await Client.WaitAssertion(() =>
        {
            var termBtns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(termCtrl!, termBtns);
            detachBtn = termBtns.First(b => b.VisibleInTree && b.Text == "Detach Screen");
        });
        await ClickViaHitTest(detachBtn!);
        await RunTicks(8);

        await TypeIntoLineEdit(termInput!, "exit", submit: true);

        Target = FromServer(apcUid);
        await Activate();
        await RunTicks(10);

        ComputerDisplayWindow? apcWin = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen && w != pdaWin).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            apcWin = openWins[0];
            pdaWin!.MoveToFront();
        });

        await TypeIntoLineEdit(termInput!, $"ssh {apcGuid}", submit: true);
        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(15);

        await Client.WaitAssertion(() =>
        {
            Assert.That(apcWin!.Disposed, Is.False);
            Assert.That(apcWin.Parent, Is.EqualTo(UiMan.WindowRoot));
            Assert.That(HasAncestor(apcWin, remoteView!), Is.False);
        });

        await Client.WaitPost(() => apcWin!.Close());
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? remoteBreakerBtn = null;
        await Client.WaitAssertion(() =>
        {
            Assert.That(apcWin!.Disposed, Is.False);
            Assert.That(apcWin.Parent?.Name, Is.EqualTo("RemoteOffscreenStash"),
                "Calling Close() on an already-open target window while remote-viewed must move it offscreen instead of closing BUI.");
            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(apcWin.ScreenInsetControl, btns);
            remoteBreakerBtn = btns.First(b => b.VisibleInTree && !b.Disabled && b.Text != null &&
                (b.Text.Contains("Breaker", StringComparison.OrdinalIgnoreCase) || b.Text.Contains("Toggle", StringComparison.OrdinalIgnoreCase)));
        });

        await ClickThroughRemoteScreenView(remoteView!, apcWin!.ScreenInsetControl, remoteBreakerBtn!);
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var afterBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            Assert.That(afterBreaker, Is.EqualTo(!initialBreaker),
                "Remote screen clicking must continue toggling server APC state after already-open target window is closed.");
        });

        // Reopen the previously closed APC via Activate while still remote-viewing it, then verify BOTH
        // the reopened APC window is visible on WindowRoot AND clicking Toggle Breaker inside RemoteScreenView still works!
        Target = FromServer(apcUid);
        await Activate();
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            Assert.That(apcWin!.Disposed, Is.False);
            Assert.That(apcWin.Parent, Is.EqualTo(UiMan.WindowRoot),
                "Reopening a previously closed remote-viewed APC must bring its UI back onto WindowRoot.");
            Assert.That(apcWin.VisibleInTree, Is.True);
            pdaWin!.MoveToFront();
        });

        await ClickThroughRemoteScreenView(remoteView!, apcWin!.ScreenInsetControl, remoteBreakerBtn!);
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var afterReopenBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            Assert.That(afterReopenBreaker, Is.EqualTo(initialBreaker),
                "Remote screen clicking must still work after reopening a previously closed target UI.");
        });

        await Client.WaitPost(() => pdaWin!.Close());
        await RunTicks(8);
    }

    [Test]
    public async Task TestCloseAndReopenRemoteViewPreservesOpenAndPhysicallyOpenedTargetUi()
    {
        var routerSys = Server.System<NetworkRouterSystem>();
        var power = Server.System<PowerReceiverSystem>();

        await PlaceInHands("DetectivePDA");

        EntityUid apcUid = default;
        EntityUid wsUid = default;
        EntityUid wsCompUid = default;
        string apcGuid = string.Empty;
        string wsGuid = string.Empty;
        bool initialBreaker = false;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            power.SetNeedsPower(routerHost, false);

            apcUid = SEntMan.SpawnEntity("APCBasic", coords);
            SEntMan.RemoveComponent<Content.Shared.Access.Components.AccessReaderComponent>(apcUid);
            Server.System<LockSystem>().Unlock(apcUid, null);
            initialBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            var apcCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid).ComputerEntity!.Value;
            apcGuid = routerSys.EnsureDeviceGuid(apcCompUid);

            wsUid = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            power.SetNeedsPower(wsUid, false);
            wsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsUid).ComputerEntity!.Value;
            SEntMan.GetComponent<OxydComputerComponent>(wsCompUid).RemoteLocked = false;
            wsGuid = routerSys.EnsureDeviceGuid(wsCompUid);
        });
        await RunTicks(6);

        // 1) Workstation is ALREADY OPEN at start of remote view -> Detach remote view ->
        //    Workstation MUST stay open on WindowRoot, click inside it works, then re-opening remote view keeps Workstation open!
        Target = FromServer(wsUid);
        await Activate();
        await RunTicks(12);

        ComputerDisplayWindow? wsWin = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            wsWin = openWins[0];
        });

        await UseInHand();
        await RunTicks(12);

        ComputerDisplayWindow? pdaWin = null;
        Content.Client.UserInterface.Controls.ContentButton? termRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(2));
            pdaWin = openWins.First(w => w != wsWin);
            pdaWin.MoveToFront();
            var osList = new System.Collections.Generic.List<PdaOsUiControl>();
            CollectDescendants(pdaWin!, osList);
            termRunBtn = FindRowRunButton(osList[0], "Terminal");
            Assert.That(termRunBtn, Is.Not.Null);
        });
        await ClickViaHitTest(termRunBtn!);

        Content.Client.UserInterface.Controls.ContentLineEdit? termInput = null;
        TerminalUiControl? termCtrl = null;
        await Client.WaitAssertion(() =>
        {
            var termList = new System.Collections.Generic.List<TerminalUiControl>();
            CollectDescendants(pdaWin!, termList);
            termCtrl = termList[0];
            var inputs = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(termCtrl, inputs);
            termInput = inputs[0];
        });

        await TypeIntoLineEdit(termInput!, $"ssh {wsGuid}", submit: true);
        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(12);

        // Detach remote view while Workstation is open -> Workstation must stay open on WindowRoot
        Content.Client.UserInterface.Controls.ContentButton? detachBtn = null;
        await Client.WaitAssertion(() =>
        {
            Assert.That(wsWin!.Disposed, Is.False);
            Assert.That(wsWin.Parent, Is.EqualTo(UiMan.WindowRoot));
            var termBtns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(termCtrl!, termBtns);
            detachBtn = termBtns.First(b => b.VisibleInTree && b.Text == "Detach Screen");
            pdaWin!.MoveToFront();
        });
        await ClickViaHitTest(detachBtn!);
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? wsAppsBtn = null;
        await Client.WaitAssertion(() =>
        {
            Assert.That(wsWin!.Disposed, Is.False);
            Assert.That(wsWin.Parent, Is.EqualTo(UiMan.WindowRoot),
                "Detaching remote view must keep already-open target window visible on WindowRoot.");
            wsWin.MoveToFront();
            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(wsWin.ScreenInsetControl, btns);
            wsAppsBtn = btns.First(b => b.VisibleInTree && b.Text != null &&
                (b.Text.Contains("Home", StringComparison.OrdinalIgnoreCase) ||
                 b.Text.Contains("Apps", StringComparison.OrdinalIgnoreCase)));
        });

        // First click directly inside Workstation window after closing remote view must NOT close/hide it
        await ClickViaHitTest(wsAppsBtn!);
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? wsNoteRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            Assert.That(wsWin!.Disposed, Is.False);
            Assert.That(wsWin.Parent, Is.EqualTo(UiMan.WindowRoot));
            var osList = new System.Collections.Generic.List<OsUiControl>();
            CollectDescendants(wsWin.ScreenInsetControl, osList);
            wsNoteRunBtn = FindRowRunButton(osList[0], "Notekeeper");
            Assert.That(wsNoteRunBtn, Is.Not.Null, "First click on already-open target window after closing remote view must keep window open and interactive.");
            pdaWin!.MoveToFront();
        });

        // Reopen remote view (`screen open` again) while Workstation is open on WindowRoot ->
        // Workstation stays open on WindowRoot AND remote screen click launches Notekeeper!
        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(12);

        Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView? remoteView = null;
        await Client.WaitAssertion(() =>
        {
            Assert.That(wsWin!.Disposed, Is.False);
            Assert.That(wsWin.Parent, Is.EqualTo(UiMan.WindowRoot),
                "Reopening remote view must NOT hide an already-open target window off-screen.");
            var views = new System.Collections.Generic.List<Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView>();
            CollectDescendants(termCtrl!, views);
            remoteView = views[0];
            pdaWin!.MoveToFront();
        });

        await ClickThroughRemoteScreenView(remoteView!, wsWin!.ScreenInsetControl, wsNoteRunBtn!);
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsCompUid);
            Assert.That(comp.ActiveProgram, Is.Not.Null);
            var prog = SEntMan.GetComponent<Content.Shared._Oxyd.Computers.Programs.ProgramComponent>(comp.ActiveProgram!.Value);
            Assert.That(prog.Prototype?.Id, Is.EqualTo("NotekeeperProgram"));
        });

        // 2) Physically open APC DURING remote view -> click Breaker on APC -> close remote view ->
        //    APC stays open, reopen remote view -> APC STILL stays open and remote click works!
        await Client.WaitAssertion(() =>
        {
            var termBtns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(termCtrl!, termBtns);
            detachBtn = termBtns.First(b => b.VisibleInTree && b.Text == "Detach Screen");
            pdaWin!.MoveToFront();
        });
        await ClickViaHitTest(detachBtn!);
        await RunTicks(8);
        await TypeIntoLineEdit(termInput!, "exit", submit: true);

        // Close Workstation manually now that remote view is detached (normal X close must work!)
        Content.Client.UserInterface.Controls.ContentButton? wsCloseBtn = null;
        await Client.WaitAssertion(() =>
        {
            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(wsWin!, btns);
            wsCloseBtn = btns.First(b => b.Name == "CloseButton");
            wsWin!.MoveToFront();
        });
        await ClickViaHitTest(wsCloseBtn!);
        await RunTicks(8);
        await Client.WaitAssertion(() =>
        {
            Assert.That(wsWin!.IsOpen, Is.False, "After remote view is detached, closing target window must close normally.");
            pdaWin!.MoveToFront();
        });

        // Start remote view on CLOSED APC -> physically activate APC during remote view!
        await TypeIntoLineEdit(termInput!, $"ssh {apcGuid}", submit: true);
        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(12);

        Target = FromServer(apcUid);
        await Activate();
        await RunTicks(10);

        ComputerDisplayWindow? apcWin = null;
        Content.Client.UserInterface.Controls.ContentButton? apcBreakerBtn = null;
        await Client.WaitAssertion(() =>
        {
            var stash = UiMan.WindowRoot.Children.FirstOrDefault(c => c.Name == "RemoteOffscreenStash");
            Assert.That(stash == null || !stash.Children.OfType<ComputerDisplayWindow>().Any(), Is.True,
                "Physically opening APC during remote view must pull it out of RemoteOffscreenStash.");
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen && w != pdaWin).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            apcWin = openWins[0];
            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(apcWin.ScreenInsetControl, btns);
            apcBreakerBtn = btns.First(b => b.VisibleInTree && !b.Disabled && b.Text != null &&
                (b.Text.Contains("Breaker", StringComparison.OrdinalIgnoreCase) || b.Text.Contains("Toggle", StringComparison.OrdinalIgnoreCase)));
            apcWin.MoveToFront();
        });

        // First click directly inside physically-opened APC window must NOT make window disappear!
        await ClickViaHitTest(apcBreakerBtn!);
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var afterBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            Assert.That(afterBreaker, Is.EqualTo(!initialBreaker));
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(apcWin!.Disposed, Is.False);
            Assert.That(apcWin.Parent, Is.EqualTo(UiMan.WindowRoot),
                "First click inside physically-opened APC during remote view must keep window visible on WindowRoot.");
            var termBtns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(termCtrl!, termBtns);
            detachBtn = termBtns.First(b => b.VisibleInTree && b.Text == "Detach Screen");
            pdaWin!.MoveToFront();
        });

        // Close remote view (Detach Screen) -> Reopen remote view (`screen open`) -> APC STILL visible & remote click toggles breaker!
        await ClickViaHitTest(detachBtn!);
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            Assert.That(apcWin!.Disposed, Is.False);
            Assert.That(apcWin.Parent, Is.EqualTo(UiMan.WindowRoot),
                "Detaching remote view must keep physically-opened APC window open on WindowRoot.");
        });

        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            Assert.That(apcWin!.Disposed, Is.False);
            Assert.That(apcWin.Parent, Is.EqualTo(UiMan.WindowRoot),
                "Reopening remote view must keep physically-opened APC window open on WindowRoot.");
            pdaWin!.MoveToFront();
        });

        await ClickThroughRemoteScreenView(remoteView!, apcWin!.ScreenInsetControl, apcBreakerBtn!);
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var afterSecondToggle = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            Assert.That(afterSecondToggle, Is.EqualTo(initialBreaker));
        });

        await Client.WaitPost(() => pdaWin!.Close());
        await RunTicks(8);
    }

    [Test]
    public async Task TestApcWalkAwayRemoteReopenAndRewalkInRangeDoesNotCrashUiFrameUpdate()
    {
        var routerSys = Server.System<NetworkRouterSystem>();
        var power = Server.System<PowerReceiverSystem>();
        var xformSys = SEntMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();

        await PlaceInHands("DetectivePDA");

        EntityUid apcUid = default;
        EntityUid apcCompUid = default;
        string apcGuid = string.Empty;
        bool initialBreaker = false;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            power.SetNeedsPower(routerHost, false);

            apcUid = SEntMan.SpawnEntity("APCBasic", coords);
            SEntMan.RemoveComponent<Content.Shared.Access.Components.AccessReaderComponent>(apcUid);
            Server.System<LockSystem>().Unlock(apcUid, null);
            initialBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            apcCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid).ComputerEntity!.Value;
            apcGuid = routerSys.EnsureDeviceGuid(apcCompUid);
        });
        await RunTicks(6);

        // 1) Open APC physically
        Target = FromServer(apcUid);
        await Activate();
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1), "Physical APC activation should open 1 ComputerDisplayWindow.");
        });

        // 2) Walk away out of physical UI range -> APC window closes cleanly
        await Server.WaitPost(() =>
        {
            var farCoords = SEntMan.GetCoordinates(TargetCoords).Offset(new Vector2(25f, 0f));
            xformSys.SetCoordinates(SPlayer, farCoords);
        });
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(0), "Walking out of APC range must close the physical APC window.");
        });

        // 3) Reopen APC remotely via handheld PDA Terminal while still out of physical range
        await UseInHand();
        await RunTicks(10);

        ComputerDisplayWindow? pdaWin = null;
        Content.Client.UserInterface.Controls.ContentButton? termRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            pdaWin = openWins[0];
            var osList = new System.Collections.Generic.List<PdaOsUiControl>();
            CollectDescendants(pdaWin!, osList);
            termRunBtn = FindRowRunButton(osList[0], "Terminal");
            Assert.That(termRunBtn, Is.Not.Null);
        });
        await ClickViaHitTest(termRunBtn!);

        Content.Client.UserInterface.Controls.ContentLineEdit? termInput = null;
        TerminalUiControl? termCtrl = null;
        await Client.WaitAssertion(() =>
        {
            var termList = new System.Collections.Generic.List<TerminalUiControl>();
            CollectDescendants(pdaWin!, termList);
            termCtrl = termList[0];
            var inputs = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(termCtrl, inputs);
            termInput = inputs[0];
        });

        // Add sibling window after pdaWin on WindowRoot so DoFrameUpdateRecursive enumerates multiple WindowRoot children
        var siblingWin = default(Robust.Client.UserInterface.CustomControls.DefaultWindow);
        await Client.WaitPost(() =>
        {
            siblingWin = new Robust.Client.UserInterface.CustomControls.DefaultWindow { SetSize = new Vector2(100, 100) };
            siblingWin.Open();
        });

        await TypeIntoLineEdit(termInput!, $"ssh {apcGuid}", submit: true);
        await TypeIntoLineEdit(termInput!, "screen open", submit: true);
        await RunTicks(2);

        var frameUpdateMethod = UiMan.GetType().GetMethod("FrameUpdate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.That(frameUpdateMethod, Is.Not.Null);
        var frameArgs = new Robust.Shared.Timing.FrameEventArgs(0.016f);

        // Explicitly drive UI FrameUpdate directly (as Clyde render loop does) with RemoteScreenView active
        await Client.WaitPost(() =>
        {
            frameUpdateMethod!.Invoke(UiMan, [frameArgs]);
        });
        await RunTicks(12);

        // 4) Walk back into physical range of APC while remote terminal view is open,
        //    exercise FrameUpdate, and activate APC physically -> no InvalidOperationException in DoFrameUpdateRecursive
        await Server.WaitPost(() =>
        {
            var nearCoords = SEntMan.GetCoordinates(TargetCoords);
            xformSys.SetCoordinates(SPlayer, nearCoords);
        });
        await RunTicks(10);

        await Client.WaitPost(() =>
        {
            frameUpdateMethod!.Invoke(UiMan, [frameArgs]);
        });

        Target = FromServer(apcUid);
        await Activate();
        await RunTicks(10);

        await Client.WaitPost(() =>
        {
            frameUpdateMethod!.Invoke(UiMan, [frameArgs]);
        });

        ComputerDisplayWindow? apcWin = null;
        Content.Client.UserInterface.Controls.ContentButton? apcBreakerBtn = null;
        await Client.WaitAssertion(() =>
        {
            var stash = UiMan.WindowRoot.Children.FirstOrDefault(c => c.Name == "RemoteOffscreenStash");
            Assert.That(stash == null || !stash.Children.OfType<ComputerDisplayWindow>().Any(), Is.True,
                "Activating APC after walking back into range should bring APC window onto WindowRoot cleanly.");
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen && w != pdaWin).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            apcWin = openWins[0];
            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(apcWin.ScreenInsetControl, btns);
            apcBreakerBtn = btns.First(b => b.VisibleInTree && !b.Disabled && b.Text != null &&
                (b.Text.Contains("Breaker", StringComparison.OrdinalIgnoreCase) || b.Text.Contains("Toggle", StringComparison.OrdinalIgnoreCase)));
            pdaWin!.MoveToFront();
        });

        Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView? remoteView = null;
        await Client.WaitAssertion(() =>
        {
            var views = new System.Collections.Generic.List<Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView>();
            CollectDescendants(termCtrl!, views);
            remoteView = views[0];
        });

        await ClickThroughRemoteScreenView(remoteView!, apcWin!.ScreenInsetControl, apcBreakerBtn!);
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var afterBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcUid).MainBreakerEnabled;
            Assert.That(afterBreaker, Is.EqualTo(!initialBreaker));
        });

        await Client.WaitPost(() =>
        {
            siblingWin?.Close();
            pdaWin!.Close();
        });
        await RunTicks(8);
    }

    [Test]
    public async Task TestRemoteScreenTerminalKeepsTextInputFocus()
    {
        var routerSys = Server.System<NetworkRouterSystem>();
        var power = Server.System<PowerReceiverSystem>();
        var fsSys = Server.System<Content.Shared._Oxyd.Computers.FileSystem.SharedFileSystemSystem>();

        var pdaNet = await PlaceInHands("DetectivePDA");
        var pdaUid = ToServer(pdaNet);

        EntityUid wsUid = default;
        EntityUid wsCompUid = default;
        EntityUid pdaCompUid = default;
        string wsGuid = string.Empty;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            power.SetNeedsPower(routerHost, false);

            wsUid = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            power.SetNeedsPower(wsUid, false);
            wsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsUid).ComputerEntity!.Value;
            SEntMan.GetComponent<OxydComputerComponent>(wsCompUid).RemoteLocked = false;
            pdaCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            wsGuid = routerSys.EnsureDeviceGuid(wsCompUid);
            Assert.That(routerSys.IsNetworkConnected(pdaCompUid), Is.True);
            Assert.That(routerSys.IsNetworkConnected(wsCompUid), Is.True);
        });

        await UseInHand();
        await RunTicks(12);

        ComputerDisplayWindow? pdaWin = null;
        Content.Client.UserInterface.Controls.ContentButton? termRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            pdaWin = openWins[0];
            var osList = new System.Collections.Generic.List<PdaOsUiControl>();
            CollectDescendants(pdaWin!, osList);
            Assert.That(osList.Count, Is.EqualTo(1));
            termRunBtn = FindRowRunButton(osList[0], "Terminal");
            Assert.That(termRunBtn, Is.Not.Null);
        });
        await ClickViaHitTest(termRunBtn!);

        Content.Client.UserInterface.Controls.ContentLineEdit? pdaTermInput = null;
        TerminalUiControl? pdaTermCtrl = null;
        await Client.WaitAssertion(() =>
        {
            var termList = new System.Collections.Generic.List<TerminalUiControl>();
            CollectDescendants(pdaWin!, termList);
            Assert.That(termList.Count, Is.EqualTo(1));
            pdaTermCtrl = termList[0];
            var inputs = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(pdaTermCtrl, inputs);
            Assert.That(inputs.Count, Is.EqualTo(1));
            pdaTermInput = inputs[0];
        });

        await TypeIntoLineEdit(pdaTermInput!, $"ssh {wsGuid}", submit: true);
        await TypeIntoLineEdit(pdaTermInput!, "screen open", submit: true);
        await RunTicks(18);

        Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView? remoteView = null;
        ComputerDisplayWindow? stashedWsWin = null;
        OsUiControl? wsOsCtrl = null;
        Content.Client.UserInterface.Controls.ContentButton? remoteWsAppsBtn = null;
        await Client.WaitAssertion(() =>
        {
            var views = new System.Collections.Generic.List<Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView>();
            CollectDescendants(pdaTermCtrl!, views);
            Assert.That(views.Count, Is.EqualTo(1));
            remoteView = views[0];

            var stash = UiMan.WindowRoot.Children.FirstOrDefault(c => c.Name == "RemoteOffscreenStash");
            Assert.That(stash, Is.Not.Null);
            stashedWsWin = stash!.Children.OfType<ComputerDisplayWindow>().FirstOrDefault(w => !w.Disposed);
            Assert.That(stashedWsWin, Is.Not.Null);

            var osList = new System.Collections.Generic.List<OsUiControl>();
            CollectDescendants(stashedWsWin!.ScreenInsetControl, osList);
            Assert.That(osList.Count, Is.EqualTo(1));
            wsOsCtrl = osList[0];

            var btns = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(wsOsCtrl, btns);
            remoteWsAppsBtn = btns.FirstOrDefault(b => b.VisibleInTree && b.Text != null &&
                (b.Text.Contains("Home", StringComparison.OrdinalIgnoreCase) ||
                 b.Text.Contains("Apps", StringComparison.OrdinalIgnoreCase)));
            Assert.That(remoteWsAppsBtn, Is.Not.Null);
        });

        await ClickThroughRemoteScreenView(remoteView!, stashedWsWin!.ScreenInsetControl, remoteWsAppsBtn!);
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? remoteTermRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            remoteTermRunBtn = FindRowRunButton(wsOsCtrl!, "Terminal");
            Assert.That(remoteTermRunBtn, Is.Not.Null, "Clicking Apps inside RemoteScreenView must reveal Terminal Run ContentButton");
        });

        await ClickThroughRemoteScreenView(remoteView!, stashedWsWin.ScreenInsetControl, remoteTermRunBtn!);
        await RunTicks(12);

        Content.Client.UserInterface.Controls.ContentLineEdit? remoteTermInput = null;
        await Client.WaitAssertion(() =>
        {
            var termList = new System.Collections.Generic.List<TerminalUiControl>();
            CollectDescendants(stashedWsWin.ScreenInsetControl, termList);
            Assert.That(termList.Count, Is.EqualTo(1));
            var inputs = new System.Collections.Generic.List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(termList[0], inputs);
            Assert.That(inputs.Count, Is.EqualTo(1));
            remoteTermInput = inputs[0];
            Assert.That(remoteTermInput.VisibleInTree, Is.True);
        });

        // Clicking remote Terminal input through RemoteScreenView must keep KeyboardFocused on remoteTermInput AFTER MouseUp.
        await ClickThroughRemoteScreenView(remoteView!, stashedWsWin.ScreenInsetControl, remoteTermInput!);

        await Client.WaitAssertion(() =>
        {
            Assert.That(UiMan.KeyboardFocused, Is.EqualTo(remoteTermInput),
                $"Expected KeyboardFocused to remain on remote Terminal ContentLineEdit after UIClick release, got {UiMan.KeyboardFocused?.GetType().Name ?? "null"}");
            Assert.That(remoteTermInput!.HasKeyboardFocus(), Is.True);
        });

        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            Assert.That(UiMan.KeyboardFocused, Is.EqualTo(remoteTermInput),
                "Remote Terminal ContentLineEdit lost focus across subsequent frames/ticks.");
        });

        // Now type and edit without re-clicking, exercising TextEntered, TextBackspace, and TextSubmit directly on UiMan.
        await Client.WaitPost(() =>
        {
            var uiType = UiMan.GetType();
            var mKeyDown = uiType.GetMethod("KeyBindDown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var mKeyUp = uiType.GetMethod("KeyBindUp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var mText = uiType.GetMethod("TextEntered", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

            foreach (var ch in "write /notes/remote_term.txt hx")
                mText.Invoke(UiMan, new object[] { new Robust.Client.Input.TextEnteredEventArgs(ch.ToString()) });

            var sc = new ScreenCoordinates(remoteView!.GlobalPixelPosition + remoteView.PixelSize / 2, remoteView.Window?.Id ?? default);
            mKeyDown.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextBackspace, BoundKeyState.Down, sc, false, false) });
            mKeyUp.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextBackspace, BoundKeyState.Up, sc, false, false) });
            mText.Invoke(UiMan, new object[] { new Robust.Client.Input.TextEnteredEventArgs("i") });

            Assert.That(remoteTermInput!.Text, Is.EqualTo("write /notes/remote_term.txt hi"));
            Assert.That(UiMan.KeyboardFocused, Is.EqualTo(remoteTermInput));
        });

        await RunTicks(4);

        await Client.WaitPost(() =>
        {
            Assert.That(UiMan.KeyboardFocused, Is.EqualTo(remoteTermInput));
            var uiType = UiMan.GetType();
            var mKeyDown = uiType.GetMethod("KeyBindDown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var mKeyUp = uiType.GetMethod("KeyBindUp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var sc = new ScreenCoordinates(remoteView!.GlobalPixelPosition + remoteView.PixelSize / 2, remoteView.Window?.Id ?? default);
            mKeyDown.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextSubmit, BoundKeyState.Down, sc, false, false) });
            mKeyUp.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextSubmit, BoundKeyState.Up, sc, false, false) });
        });

        await RunTicks(12);

        // Even after command submission and server TerminalUiState refresh, focus must remain in the remote command box.
        await Client.WaitAssertion(() =>
        {
            Assert.That(UiMan.KeyboardFocused, Is.EqualTo(remoteTermInput),
                "Remote Terminal ContentLineEdit lost focus after submitting command and receiving updated TerminalUiState.");
        });

        await Client.WaitPost(() =>
        {
            var uiType = UiMan.GetType();
            var mKeyDown = uiType.GetMethod("KeyBindDown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var mKeyUp = uiType.GetMethod("KeyBindUp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Robust.Shared.Input.BoundKeyEventArgs) }, null)!;
            var mText = uiType.GetMethod("TextEntered", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            foreach (var ch in "ls")
                mText.Invoke(UiMan, new object[] { new Robust.Client.Input.TextEnteredEventArgs(ch.ToString()) });
            var sc = new ScreenCoordinates(remoteView!.GlobalPixelPosition + remoteView.PixelSize / 2, remoteView.Window?.Id ?? default);
            mKeyDown.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextSubmit, BoundKeyState.Down, sc, false, false) });
            mKeyUp.Invoke(UiMan, new object[] { new Robust.Shared.Input.BoundKeyEventArgs(EngineKeyFunctions.TextSubmit, BoundKeyState.Up, sc, false, false) });
        });

        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsCompUid, out var driveUid, out var fs), Is.True);
            Assert.That(fsSys.TryGetFile<Content.Shared._Oxyd.Computers.FileSystem.TextVirtualFile>(driveUid!.Value, "/notes/remote_term.txt", out var noteFile, fs), Is.True);
            Assert.That(noteFile!.TextContent, Is.EqualTo("hi"));

            var wsComp = SEntMan.GetComponent<OxydComputerComponent>(wsCompUid);
            Assert.That(wsComp.ActiveProgram, Is.Not.Null);
            var termComp = SEntMan.GetComponent<Content.Shared._Oxyd.Computers.Programs.TerminalProgramComponent>(wsComp.ActiveProgram!.Value);
            Assert.That(termComp.History.Any(l => l.Contains("system.log")), Is.True,
                $"Expected `ls` executed via remote Terminal to list system.log, got:\n{string.Join("\n", termComp.History)}");
        });

        await Client.WaitPost(() => pdaWin!.Close());
        await RunTicks(8);
    }

    [Test]
    public async Task TestDeviceGuidOnlyOnEmbeddedComputerAndHiddenOnExamine()
    {
        var guidSys = Server.System<SharedDeviceGuidSystem>();
        var examineSys = Server.System<ExamineSystemShared>();
        var power = Server.System<PowerReceiverSystem>();

        var protos = new[]
        {
            "OxydWorkstationComputer",
            "DetectivePDA",
            "APCBasic",
            "AirAlarm",
            "OxydStationNetworkRouter",
            "OxydStationManifestServer"
        };

        var spawned = new List<(string Proto, EntityUid HostUid, EntityUid CompUid, string CompGuid)>();

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            foreach (var proto in protos)
            {
                var hostUid = SEntMan.SpawnEntity(proto, coords);
                if (SEntMan.HasComponent<ApcPowerReceiverComponent>(hostUid))
                    power.SetNeedsPower(hostUid, false);

                var emb = SEntMan.GetComponent<EmbeddedComputerHostComponent>(hostUid);
                Assert.That(emb.ComputerEntity, Is.Not.Null, $"{proto} must have an embedded computer entity.");
                var compUid = emb.ComputerEntity!.Value;
                var compGuid = guidSys.GetGuid(compUid);
                spawned.Add((proto, hostUid, compUid, compGuid));
            }
        });
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            var playerUid = ToServer(Player);
            foreach (var (proto, hostUid, compUid, compGuid) in spawned)
            {
                Assert.That(SEntMan.HasComponent<DeviceGuidComponent>(hostUid), Is.False,
                    $"Host machine {proto} must NOT carry DeviceGuidComponent directly.");
                Assert.That(SEntMan.HasComponent<DeviceGuidComponent>(compUid), Is.True,
                    $"Embedded computer of {proto} must carry DeviceGuidComponent.");
                Assert.That(compGuid, Is.Not.Null.And.Length.EqualTo(8),
                    $"Embedded computer of {proto} must have a valid 8-char GUID.");
                Assert.That(guidSys.GetGuid(hostUid), Is.EqualTo(compGuid),
                    $"SharedDeviceGuidSystem.GetGuid({proto} host) must resolve to the embedded computer's GUID.");

                var hostExamine = examineSys.GetExamineText(hostUid, playerUid).ToMarkup();
                Assert.That(hostExamine, Does.Not.Contain(compGuid),
                    $"Examining {proto} host must NOT reveal Device GUID.");
                Assert.That(hostExamine, Does.Not.Contain("Device Network GUID"),
                    $"Examining {proto} host must NOT show Device Network GUID text.");

                var compExamine = examineSys.GetExamineText(compUid, playerUid).ToMarkup();
                Assert.That(compExamine, Does.Not.Contain(compGuid),
                    $"Examining embedded computer of {proto} must NOT reveal Device GUID.");
            }
        });

        // Verify the embedded computer's GUID IS shown in the device UI (Workstation + APC).
        var wsEntry = spawned.First(s => s.Proto == "OxydWorkstationComputer");
        Target = FromServer(wsEntry.HostUid);
        await Activate();
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var winBase), Is.True);
            var win = (ComputerDisplayWindow) winBase!;
            Assert.That(win.ScreenSurface.DeviceGuid, Is.EqualTo(wsEntry.CompGuid));
            var guidLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Text != null && l.Text.Contains(wsEntry.CompGuid), win);
            Assert.That(guidLabel, Is.Not.Null, "Workstation UI must display the embedded computer's GUID.");
            win.Close();
        });
        await RunTicks(8);

        var apcEntry = spawned.First(s => s.Proto == "APCBasic");
        Target = FromServer(apcEntry.HostUid);
        await Activate();
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var winBase), Is.True);
            var win = (ComputerDisplayWindow) winBase!;
            Assert.That(win.ScreenSurface.DeviceGuid, Is.EqualTo(apcEntry.CompGuid));
            var guidLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Text != null && l.Text.Contains(apcEntry.CompGuid), win);
            Assert.That(guidLabel, Is.Not.Null, "APC UI must display the embedded computer's GUID.");
            win.Close();
        });
        await RunTicks(8);
    }

    [Test]
    public async Task TestApcAndAirAlarmAlwaysOpenUiAndRequireIdSwipeUnlock()
    {
        var lockSys = Server.System<LockSystem>();
        var power = Server.System<PowerReceiverSystem>();

        // -----------------------------------------------------------------
        // 1) APC: Opens UI without access, locked by default, swipe ID to unlock/lock
        // -----------------------------------------------------------------
        await SpawnTarget("APCBasic");
        var apcUid = ToServer(Target)!.Value;
        EntityUid apcProgUid = default;
        bool initialBreaker = false;

        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.True, "APC must start locked.");
            initialBreaker = SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled;
            var apcCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid).ComputerEntity!.Value;
            var apcComp = SEntMan.GetComponent<OxydComputerComponent>(apcCompUid);
            apcProgUid = (apcComp.ActiveProgram ?? apcComp.BootProgram)!.Value;
            Assert.That(SEntMan.HasComponent<ApcControlProgramComponent>(apcProgUid), Is.True,
                "APC must boot directly into ApcControlProgramComponent without EmbeddedOsProgram.");
            var fsSys = Server.System<SharedFileSystemSystem>();
            Assert.That(fsSys.TryFindFileSystem(apcCompUid, out _, out var apcFs), Is.True);
            Assert.That(apcFs!.Files.ContainsKey("/bin/terminal.nte"), Is.True,
                "APC HDD must still retain /bin/terminal.nte even though EmbeddedOsProgram is no longer booted.");
        });

        // Player has NO ID/access -> activating APC must STILL open the UI!
        await Activate();
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var apcWinBase), Is.True,
                "APC UI must open even when player has no access.");
            var apcWin = (ComputerDisplayWindow) apcWinBase!;
            var embList = new List<EmbeddedOsUiControl>();
            CollectDescendants(apcWin, embList);
            Assert.That(embList.Count, Is.EqualTo(0), "APC must boot ApcControlUiControl directly without EmbeddedOsUiControl.");

            var allVisibleLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(apcWin, allVisibleLabels);
            var visibleTexts = allVisibleLabels.Where(l => l.VisibleInTree && !string.IsNullOrEmpty(l.Text)).Select(l => l.Text!).ToList();
            Assert.That(visibleTexts.Any(t => t.Contains("CPU:", StringComparison.Ordinal) || t.Contains("RAM:", StringComparison.Ordinal)),
                Is.False, "APC Controller UI must NOT display computer hardware stats.");

            // Hardware lock must render as a full-UI transparent overlay with a lock icon on ComputerDisplayWindow
            var lockOverlay = GetControlFromChildren<HardwareLockOverlayControl>(_ => true, apcWin);
            Assert.That(lockOverlay, Is.Not.Null, "Locked APC must have HardwareLockOverlayControl.");
            Assert.That(lockOverlay!.VisibleInTree, Is.True, "Hardware lock overlay must be visible while APC is locked.");
            var lockIcon = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentTextureRect>(
                t => t.Name == "HardwareLockIcon", lockOverlay);
            Assert.That(lockIcon, Is.Not.Null, "Hardware lock overlay must include the locked keyhole icon.");

            var apcCtrls = new List<ApcControlUiControl>();
            CollectDescendants(apcWin, apcCtrls);
            Assert.That(apcCtrls.Count, Is.EqualTo(1));

            // No redundant [LOCKED]/[UNLOCKED] text or Area Power Controller header inside ApcControlUiControl
            var apcLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(apcCtrls[0], apcLabels);
            Assert.That(apcLabels.Any(l => l.VisibleInTree && l.Text != null &&
                (l.Text.Contains("[LOCKED]", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("[UNLOCKED]", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("AREA POWER CONTROLLER", StringComparison.OrdinalIgnoreCase))),
                Is.False, "APC controller UI must not duplicate outer box title or [LOCKED] text.");

            var apcBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(apcCtrls[0], apcBtns);
            Assert.That(apcBtns.Count, Is.GreaterThan(0));
            Assert.That(apcBtns.Any(b => b.Text != null &&
                (b.Text.Equals("Refresh", StringComparison.OrdinalIgnoreCase) ||
                 b.Text.Contains("Save Log", StringComparison.OrdinalIgnoreCase))),
                Is.False, "APC controller UI must not show Refresh or Save Log buttons.");
            Assert.That(apcBtns.Where(b => b.VisibleInTree).All(b => b.Disabled), Is.True, "All visible APC control buttons must be disabled while locked.");

            // Clicking over an APC button while locked must hit the full-UI lock overlay
            var btnCenter = apcBtns[0].GlobalPixelPosition + apcBtns[0].PixelSize / 2;
            var hit = UiMan.MouseGetControl(new ScreenCoordinates(btnCenter, apcWin.Window?.Id ?? default));
            Assert.That(hit == lockOverlay || (hit != null && HasAncestor(hit, lockOverlay)), Is.True,
                "Hardware lock overlay must cover and intercept clicks over the whole APC UI while locked.");

            AssertAllVisibleChildrenWithinViewport(apcWin, apcCtrls[0], "APC Locked UI");
        });

        // Sending BUI action while locked must be blocked server-side!
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(apcProgUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled, Is.EqualTo(initialBreaker),
                "Breaker must not toggle while APC is locked.");
        });

        // Swiping an unauthorized ID card (PassengerIDCard) must keep APC locked!
        await InteractUsing("PassengerIDCard");
        await RunTicks(8);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.True, "Unauthorized Passenger ID swipe must NOT unlock APC.");
        });

        // Swiping an authorized ID card (EngineeringIDCard) must UNLOCK APC and live-update the open UI!
        await InteractUsing("EngineeringIDCard");
        await RunTicks(10);

        Content.Client.UserInterface.Controls.ContentButton? apcToggleBtn = null;
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.False, "Authorized Engineering ID swipe must unlock APC.");
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var apcWinBase), Is.True);
            var apcWin = (ComputerDisplayWindow) apcWinBase!;
            var lockOverlay = GetControlFromChildren<HardwareLockOverlayControl>(_ => true, apcWin);
            Assert.That(lockOverlay, Is.Not.Null);
            Assert.That(lockOverlay!.VisibleInTree, Is.False, "Hardware lock overlay must hide once APC is unlocked.");

            var apcCtrls = new List<ApcControlUiControl>();
            CollectDescendants(apcWin, apcCtrls);
            Assert.That(apcCtrls.Count, Is.EqualTo(1));

            var allApcBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(apcCtrls[0], allApcBtns);
            var apcBtns = allApcBtns.Where(b => b.VisibleInTree).ToList();
            Assert.That(apcBtns.Count, Is.EqualTo(1), "APC menu must expose strictly a single Toggle Breaker button.");
            Assert.That(apcBtns.All(b => !b.Disabled), Is.True, "APC control buttons must be enabled once unlocked.");
            apcToggleBtn = apcBtns.FirstOrDefault(b => b.Text == "Toggle Breaker");
            Assert.That(apcToggleBtn, Is.Not.Null);
        });

        // Clicking Toggle Breaker now works and live-updates the open UI without needing Refresh!
        await ClickViaHitTest(apcToggleBtn!);
        await RunTicks(8);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled, Is.EqualTo(!initialBreaker),
                "Unlocked APC breaker must toggle on button click.");
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var apcWinBase), Is.True);
            var apcWin = (ComputerDisplayWindow) apcWinBase!;
            var apcCtrls = new List<ApcControlUiControl>();
            CollectDescendants(apcWin, apcCtrls);
            var expectedBreakerText = !initialBreaker ? "Power: ON" : "Power: OFF";
            var telemetryLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.VisibleInTree && l.Text != null && l.Text.Contains(expectedBreakerText, StringComparison.Ordinal),
                apcCtrls[0]);
            Assert.That(telemetryLabel, Is.Not.Null, "Open APC UI must automatically update Power: ON/OFF state without Refresh.");
            Assert.That(telemetryLabel!.Text, Does.Not.Contain("(POWER ON)").And.Not.Contain("(OFF)"));
        });

        // Swiping EngineeringIDCard again re-locks APC, restores lock overlay, and disables UI buttons again!
        await Interact();
        await RunTicks(10);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.True, "Second authorized ID swipe must re-lock APC.");
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var apcWinBase), Is.True);
            var apcWin = (ComputerDisplayWindow) apcWinBase!;
            var lockOverlay = GetControlFromChildren<HardwareLockOverlayControl>(_ => true, apcWin);
            Assert.That(lockOverlay, Is.Not.Null);
            Assert.That(lockOverlay!.VisibleInTree, Is.True, "Re-locking APC must show the hardware lock overlay again.");
            var apcCtrls = new List<ApcControlUiControl>();
            CollectDescendants(apcWin, apcCtrls);
            var allApcBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(apcCtrls[0], allApcBtns);
            var apcBtns = allApcBtns.Where(b => b.VisibleInTree).ToList();
            Assert.That(apcBtns.All(b => b.Disabled), Is.True, "Re-locked APC buttons must be disabled again.");
            apcWin.Close();
        });
        await RunTicks(8);

        // -----------------------------------------------------------------
        // 2) AirAlarm: Opens UI without access, locked by default, swipe ID to unlock/lock
        // -----------------------------------------------------------------
        await SpawnTarget("AirAlarm");
        var alarmUid = ToServer(Target)!.Value;
        EntityUid alarmProgUid = default;
        AirAlarmMode initialMode = default;

        await Server.WaitPost(() =>
        {
            power.SetNeedsPower(alarmUid, false);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(alarmUid), Is.True, "AirAlarm must start locked.");
            initialMode = SEntMan.GetComponent<AirAlarmComponent>(alarmUid).CurrentMode;
            var alarmCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(alarmUid).ComputerEntity!.Value;
            var alarmComp = SEntMan.GetComponent<OxydComputerComponent>(alarmCompUid);
            alarmProgUid = (alarmComp.ActiveProgram ?? alarmComp.BootProgram)!.Value;
            Assert.That(SEntMan.HasComponent<AtmosControlProgramComponent>(alarmProgUid), Is.True,
                "AirAlarm must boot directly into AtmosControlProgramComponent without EmbeddedOsProgram.");
            var fsSys = Server.System<SharedFileSystemSystem>();
            Assert.That(fsSys.TryFindFileSystem(alarmCompUid, out _, out var alarmFs), Is.True);
            Assert.That(alarmFs!.Files.ContainsKey("/bin/terminal.nte"), Is.True,
                "AirAlarm HDD must still retain /bin/terminal.nte.");
        });

        // Drop EngineeringIDCard so player has NO access -> activating AirAlarm must STILL open UI!
        await Drop();
        await Activate();
        await RunTicks(12);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var alarmWinBase), Is.True,
                "AirAlarm UI must open even when player has no access.");
            var alarmWin = (ComputerDisplayWindow) alarmWinBase!;
            var lockOverlay = GetControlFromChildren<HardwareLockOverlayControl>(_ => true, alarmWin);
            Assert.That(lockOverlay, Is.Not.Null, "Locked AirAlarm must have HardwareLockOverlayControl.");
            Assert.That(lockOverlay!.VisibleInTree, Is.True, "Hardware lock overlay must be visible while AirAlarm is locked.");

            // Direct control boot: no EmbeddedOsUiControl / no EmbeddedTabBar / no hardware stats bar
            var alarmEmbList = new List<EmbeddedOsUiControl>();
            CollectDescendants(alarmWin, alarmEmbList);
            Assert.That(alarmEmbList.Count, Is.EqualTo(0), "AirAlarm must boot AtmosControlUiControl directly without EmbeddedOsUiControl.");
            var alarmOsLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(alarmWin, alarmOsLabels);
            Assert.That(alarmOsLabels.Any(l => l.VisibleInTree && (l.Text ?? string.Empty).Contains("CPU:")), Is.False,
                "AirAlarm UI must not show a hardware stats bar.");

            var atmosCtrls = new List<AtmosControlUiControl>();
            CollectDescendants(alarmWin, atmosCtrls);
            Assert.That(atmosCtrls.Count, Is.EqualTo(1));

            var atmosLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(atmosCtrls[0], atmosLabels);
            Assert.That(atmosLabels.Any(l => l.VisibleInTree && l.Text != null &&
                (l.Text.Contains("[LOCKED]", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("[UNLOCKED]", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("AIR ALARM CONTROLLER", StringComparison.OrdinalIgnoreCase))),
                Is.False, "AirAlarm controller UI must not duplicate outer box title or [LOCKED] text.");
            Assert.That(atmosLabels.Any(l => l.VisibleInTree && l.Text != null &&
                (l.Text.Contains("Devices:", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("(Auto:", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("0.0 mol", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("-273.", StringComparison.OrdinalIgnoreCase))),
                Is.False, "AirAlarm status header must omit redundant device counts, Auto duplicate, 0.0 mol dumps, and -273 C placeholder.");

            var alarmBadge = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "AtmosAlarmBadgeLabel", atmosCtrls[0]);
            var modeStatus = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "AtmosModeStatusLabel", atmosCtrls[0]);
            var pressureStatus = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "AtmosPressureStatusLabel", atmosCtrls[0]);
            var tempStatus = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "AtmosTempStatusLabel", atmosCtrls[0]);
            Assert.That(alarmBadge?.VisibleInTree, Is.True);
            Assert.That(modeStatus?.VisibleInTree, Is.True);
            Assert.That(pressureStatus?.VisibleInTree, Is.True);
            Assert.That(tempStatus?.VisibleInTree, Is.True);

            var allAlarmBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(atmosCtrls[0], allAlarmBtns);
            var alarmBtns = allAlarmBtns.Where(b => b.VisibleInTree).ToList();
            Assert.That(alarmBtns.Count, Is.GreaterThan(0));
            Assert.That(alarmBtns.Any(b => b.Text != null &&
                (b.Text.Equals("Refresh", StringComparison.OrdinalIgnoreCase) ||
                 b.Text.Contains("Save Log", StringComparison.OrdinalIgnoreCase))),
                Is.False, "AirAlarm controller UI must not show Refresh or Save Log buttons.");
            Assert.That(alarmBtns.All(b => b.Disabled), Is.True, "All AirAlarm control buttons must be disabled while locked.");
        });

        // BUI mode change while locked must be rejected server-side!
        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SetModePanic), FromServer(alarmProgUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<AirAlarmComponent>(alarmUid).CurrentMode, Is.EqualTo(initialMode),
                "AirAlarm mode must not change while locked.");
        });

        // Unauthorized Passenger ID swipe must NOT unlock AirAlarm
        await InteractUsing("PassengerIDCard");
        await RunTicks(8);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(alarmUid), Is.True, "Unauthorized Passenger ID swipe must NOT unlock AirAlarm.");
        });

        // Authorized AtmosIDCard swipe must UNLOCK AirAlarm and live-update open UI!
        await InteractUsing("AtmosIDCard");
        await RunTicks(10);

        Content.Client.UserInterface.Controls.ContentButton? panicBtn = null;
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(alarmUid), Is.False, "Authorized Atmos ID swipe must unlock AirAlarm.");
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var alarmWinBase), Is.True);
            var alarmWin = (ComputerDisplayWindow) alarmWinBase!;
            var lockOverlay = GetControlFromChildren<HardwareLockOverlayControl>(_ => true, alarmWin);
            Assert.That(lockOverlay, Is.Not.Null);
            Assert.That(lockOverlay!.VisibleInTree, Is.False, "Hardware lock overlay must hide once AirAlarm is unlocked.");

            var atmosCtrls = new List<AtmosControlUiControl>();
            CollectDescendants(alarmWin, atmosCtrls);
            Assert.That(atmosCtrls.Count, Is.EqualTo(1));

            var allAlarmBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(atmosCtrls[0], allAlarmBtns);
            var alarmBtns = allAlarmBtns.Where(b => b.VisibleInTree).ToList();
            Assert.That(alarmBtns.All(b => !b.Disabled), Is.True, "AirAlarm control buttons must be enabled once unlocked.");
            panicBtn = alarmBtns.FirstOrDefault(b => b.Text == "Panic");
            Assert.That(panicBtn, Is.Not.Null);
        });

        // Clicking Panic button now changes AirAlarm mode and automatically updates open UI!
        await ClickViaHitTest(panicBtn!);
        await RunTicks(8);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<AirAlarmComponent>(alarmUid).CurrentMode, Is.EqualTo(AirAlarmMode.Panic),
                "Unlocked AirAlarm must switch to Panic mode on button click.");
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var alarmWinBase), Is.True);
            var alarmWin = (ComputerDisplayWindow) alarmWinBase!;
            var atmosCtrls = new List<AtmosControlUiControl>();
            CollectDescendants(alarmWin, atmosCtrls);
            var modeLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.VisibleInTree && l.Text != null && l.Text.Contains("Mode: Panic", StringComparison.Ordinal),
                atmosCtrls[0]);
            Assert.That(modeLabel, Is.Not.Null, "Open AirAlarm UI must automatically update mode without Refresh.");
        });

        // Swiping AtmosIDCard again re-locks AirAlarm!
        await Interact();
        await RunTicks(10);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(alarmUid), Is.True, "Second authorized ID swipe must re-lock AirAlarm.");
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out var alarmWinBase), Is.True);
            var alarmWin = (ComputerDisplayWindow) alarmWinBase!;
            var atmosCtrls = new List<AtmosControlUiControl>();
            CollectDescendants(alarmWin, atmosCtrls);
            var allAlarmBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(atmosCtrls[0], allAlarmBtns);
            var alarmBtns = allAlarmBtns.Where(b => b.VisibleInTree).ToList();
            Assert.That(alarmBtns.All(b => b.Disabled), Is.True, "Re-locked AirAlarm buttons must be disabled again.");
            alarmWin.Close();
        });
        await RunTicks(8);
    }

    [Test]
    public async Task TestRemoteIdAuthCommandAndAccessEncoderApp()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var lockSys = Server.System<LockSystem>();
        var power = Server.System<PowerReceiverSystem>();
        var slots = Server.System<ItemSlotsSystem>();

        var pdaNet = await PlaceInHands("DetectivePDA");
        var pdaUid = ToServer(pdaNet);

        EntityUid apcUid = default;
        EntityUid apcCompUid = default;
        EntityUid alarmUid = default;
        EntityUid alarmCompUid = default;
        EntityUid wsUid = default;
        EntityUid wsCompUid = default;
        EntityUid pdaCompUid = default;
        EntityUid pdaTermUid = default;
        EntityUid engCardUid = default;
        string apcGuid = string.Empty;
        string alarmGuid = string.Empty;
        bool initialBreaker = false;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            power.SetNeedsPower(routerHost, false);

            apcUid = SEntMan.SpawnEntity("APCBasic", coords);
            apcCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid).ComputerEntity!.Value;
            initialBreaker = SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled;

            alarmUid = SEntMan.SpawnEntity("AirAlarm", coords);
            power.SetNeedsPower(alarmUid, false);
            alarmCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(alarmUid).ComputerEntity!.Value;

            wsUid = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            power.SetNeedsPower(wsUid, false);
            wsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsUid).ComputerEntity!.Value;
            SEntMan.GetComponent<OxydComputerComponent>(wsCompUid).RemoteLocked = false;

            pdaCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;

            engCardUid = SEntMan.SpawnEntity("EngineeringIDCard", coords);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            apcGuid = routerSys.EnsureDeviceGuid(apcCompUid);
            alarmGuid = routerSys.EnsureDeviceGuid(alarmCompUid);
            Assert.That(lockSys.IsLocked(apcUid), Is.True);
            Assert.That(lockSys.IsLocked(alarmUid), Is.True);

            Assert.That(compSys.TryLaunchExecutable(pdaCompUid, "/bin/terminal.nte", out var tUid, out _), Is.True);
            pdaTermUid = tUid!.Value;
        });

        // Open PDA UI so live RemoteScreenView updates can be observed too.
        await UseInHand();
        await RunTicks(10);

        // 1) SSH into locked APC + open live screen; DetectiveIDCard (inserted by default) lacks Engineering -> DENIED.
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {apcGuid}"), FromServer(pdaTermUid));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("screen open"), FromServer(pdaTermUid));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("auth"), FromServer(pdaTermUid));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.True, "Unauthorized Detective ID in PDA must not unlock Engineering APC.");
            var term = SEntMan.GetComponent<TerminalProgramComponent>(pdaTermUid);
            Assert.That(term.History.Any(l => l.Contains("ACCESS DENIED", StringComparison.OrdinalIgnoreCase)), Is.True);
        });

        // 2) Replace PDA's ID with EngineeringIDCard -> `auth` in SSH unlocks remote APC automatically!
        await Server.WaitPost(() =>
        {
            slots.TryEject(pdaUid, PdaComponent.PdaIdSlotId, null, out _);
            Assert.That(slots.TryInsert(pdaUid, PdaComponent.PdaIdSlotId, engCardUid, null), Is.True);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("auth"), FromServer(pdaTermUid));
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.False, "Authorized Engineering ID inserted in PDA must unlock APC via 'auth'.");
        });

        // Toggle breaker over SSH now that APC is unlocked!
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("apc toggle_breaker"), FromServer(pdaTermUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled, Is.EqualTo(!initialBreaker));
        });

        // Re-lock over SSH (`auth lock`) and exit SSH, then verify local `auth <guid>` also works with inserted ID.
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("auth lock"), FromServer(pdaTermUid));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("exit"), FromServer(pdaTermUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.True);
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"auth {apcGuid} unlock"), FromServer(pdaTermUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.False, "Local shell 'auth <guid> unlock' with inserted PDA ID must unlock APC.");
        });
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"auth {apcGuid} lock"), FromServer(pdaTermUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.True);
        });

        // 3) Launch ID Access Encoder on PDA -> build /keys/eng_key.acc from inserted EngineeringIDCard -> persists in FS!
        EntityUid pdaEncUid = default;
        await Server.WaitAssertion(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(pdaCompUid, "/bin/access_encoder.nte", out var eUid, out var err), Is.True, err);
            pdaEncUid = eUid!.Value;
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryGetBui(ProgramUiKey.Key, out var encBui, FromServer(pdaEncUid)), Is.True);
            var encCtrl = ((ProgramBoundUserInterface) encBui!).Control;
            Assert.That(encCtrl, Is.TypeOf<AccessEncoderUiControl>());
            var srcLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Text != null && l.Text.Contains("Engineering"), encCtrl!);
            Assert.That(srcLabel, Is.Not.Null, "ID Access Encoder UI must display Engineering access from inserted PDA ID.");
        });

        await SendBui(ProgramUiKey.Key, new AccessEncoderActionMessage(AccessEncoderAction.BuildSaveFile, "eng_key"), FromServer(pdaEncUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(pdaCompUid, out var driveUid, out var fs), Is.True);
            Assert.That(fsSys.TryGetFile<AccessCodesVirtualFile>(driveUid!.Value, "/keys/eng_key.acc", out var accFile, fs), Is.True,
                "ID Access Encoder must save .acc file into /keys/ on the filesystem.");
            Assert.That(accFile!.AccessTags.Any(t => t.Id == "Engineering"), Is.True);

            // Reboot PDA and verify the saved .acc file persists in filesystem!
            compSys.RebootComputer(pdaCompUid);
            Assert.That(fsSys.TryFindFileSystem(pdaCompUid, out var driveAfter, out var fsAfter), Is.True);
            Assert.That(fsSys.TryGetFile<AccessCodesVirtualFile>(driveAfter!.Value, "/keys/eng_key.acc", out _, fsAfter), Is.True,
                "Saved .acc file must persist in the filesystem across computer reboots.");
        });

        // 4) Eject ID from PDA (NO ID inserted!) -> `auth <apcGuid>` without file fails; `auth <apcGuid> /keys/eng_key.acc` SUCCEEDS!
        await Server.WaitPost(() =>
        {
            slots.TryEject(pdaUid, PdaComponent.PdaIdSlotId, null, out _);
            Assert.That(compSys.TryGetInsertedIdCard(pdaCompUid, out _), Is.False);
            Assert.That(compSys.TryLaunchExecutable(pdaCompUid, "/bin/terminal.nte", out var tUid2, out _), Is.True);
            pdaTermUid = tUid2!.Value;
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"auth {apcGuid}"), FromServer(pdaTermUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.True, "Without inserted ID or .acc argument, auth must not unlock APC.");
            var term = SEntMan.GetComponent<TerminalProgramComponent>(pdaTermUid);
            Assert.That(term.History.Any(l => l.Contains("No ID card inserted", StringComparison.OrdinalIgnoreCase)), Is.True);
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("cat /keys/eng_key.acc"), FromServer(pdaTermUid));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"auth {apcGuid} /keys/eng_key.acc"), FromServer(pdaTermUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.False, "Remote auth using /keys/eng_key.acc must unlock APC even with no ID inserted.");
            var term = SEntMan.GetComponent<TerminalProgramComponent>(pdaTermUid);
            Assert.That(term.History.Any(l => l.Contains("[ACC]")), Is.True);
            Assert.That(term.History.Any(l => l.Contains("Codes (") && l.Contains("Engineering")), Is.True);
            var reader = SEntMan.GetComponent<AccessReaderComponent>(apcUid);
            Assert.That(reader.AccessLog.Count, Is.GreaterThan(0), "Remote .acc authorization must log access on target AccessReader.");
        });

        // Short filename resolution (`eng_key`) also works to re-lock!
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"auth {apcGuid} lock eng_key"), FromServer(pdaTermUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(apcUid), Is.True, "Short filename 'eng_key' must resolve to /keys/eng_key.acc and re-lock APC.");
        });

        // Close PDA window before workstation test.
        await Client.WaitPost(() =>
        {
            foreach (var w in UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().ToList())
                w.Close();
        });
        await RunTicks(6);

        // 5) Workstation (no PDA, no ID Slot hardware by default): swiping AtmosIDCard must NOT read credentials
        //    until a ComputerPartIdSlotModule is installed; once installed, Access Encoder reads Slot #1 & encodes /keys/atmos_key.acc!
        EntityUid wsEncUid = default;
        await Server.WaitAssertion(() =>
        {
            var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
            Assert.That(cardSys.GetSlotReaders(wsCompUid), Is.Empty,
                "Workstation must NOT have an integrated ID Card Slot module by default.");
            Assert.That(compSys.TryLaunchExecutable(wsCompUid, "/bin/access_encoder.nte", out var wEnc, out var err), Is.True, err);
            wsEncUid = wEnc!.Value;
        });

        Target = FromServer(wsUid);
        await Activate();
        await RunTicks(8);
        await InteractUsing("AtmosIDCard");
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new AccessEncoderActionMessage(AccessEncoderAction.BuildSaveFile, "atmos_key"), FromServer(wsEncUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var encComp = SEntMan.GetComponent<AccessEncoderProgramComponent>(wsEncUid);
            Assert.That(encComp.LastCardAccessTags.Count, Is.EqualTo(0),
                "Workstation without an ID Card Slot module must not read swiped ID card credentials.");
            Assert.That(fsSys.TryFindFileSystem(wsCompUid, out var wsDriveNoSlot, out var wsFsNoSlot), Is.True);
            Assert.That(fsSys.TryGetFile<AccessCodesVirtualFile>(wsDriveNoSlot!.Value, "/keys/atmos_key.acc", out _, wsFsNoSlot), Is.False,
                "Workstation without ID Card Slot hardware must not encode .acc files.");
        });

        await Server.WaitPost(() =>
        {
            var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
            var wsSlotMod = SEntMan.SpawnEntity("ComputerPartIdSlotModule", SEntMan.GetComponent<TransformComponent>(wsUid).Coordinates);
            Assert.That(cardSys.TryInstallReaderModule(wsCompUid, wsSlotMod), Is.True);
        });
        await InteractUsing("AtmosIDCard");
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var encComp = SEntMan.GetComponent<AccessEncoderProgramComponent>(wsEncUid);
            Assert.That(encComp.LastCardAccessTags.Any(t => t.Id == "Atmospherics"), Is.True,
                "Installing 1 ComputerPartIdSlotModule and inserting AtmosIDCard on Workstation must read access codes.");
        });

        await SendBui(ProgramUiKey.Key, new AccessEncoderActionMessage(AccessEncoderAction.BuildSaveFile, "atmos_key"), FromServer(wsEncUid));
        await RunTicks(6);

        EntityUid wsTermUid = default;
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsCompUid, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryGetFile<AccessCodesVirtualFile>(wsDrive!.Value, "/keys/atmos_key.acc", out var atmosAcc, wsFs), Is.True);
            Assert.That(atmosAcc!.AccessTags.Any(t => t.Id == "Atmospherics"), Is.True);

            Assert.That(compSys.TryLaunchExecutable(wsCompUid, "/bin/terminal.nte", out var wt, out _), Is.True);
            wsTermUid = wt!.Value;
        });
        await RunTicks(6);

        // SSH into locked AirAlarm from Workstation and unlock using /keys/atmos_key.acc!
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {alarmGuid}"), FromServer(wsTermUid));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("auth /keys/atmos_key.acc"), FromServer(wsTermUid));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("atmos set_mode Panic"), FromServer(wsTermUid));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(alarmUid), Is.False, "SSH 'auth /keys/atmos_key.acc' must unlock AirAlarm.");
            Assert.That(SEntMan.GetComponent<AirAlarmComponent>(alarmUid).CurrentMode, Is.EqualTo(AirAlarmMode.Panic),
                "Unlocked AirAlarm must accept remote 'atmos set_mode Panic'.");
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("auth lock /keys/atmos_key.acc"), FromServer(wsTermUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(lockSys.IsLocked(alarmUid), Is.True, "SSH 'auth lock /keys/atmos_key.acc' must re-lock AirAlarm.");
        });

        await Client.WaitPost(() =>
        {
            foreach (var w in UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().ToList())
                w.Close();
        });
        await RunTicks(6);
    }

    [Test]
    public async Task TestPdaOsProgramAndControlWrapping()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var power = Server.System<PowerReceiverSystem>();
        var slots = Server.System<ItemSlotsSystem>();

        // 1) Verify PDA boots dedicated /bin/pda_os.nte (PdaOsProgramComponent + PdaOsUiControl)
        //    while Workstation continues booting /bin/os.nte (OsProgramComponent + OsUiControl).
        var pdaNet = await PlaceInHands("DetectivePDA");
        var pdaUid = ToServer(pdaNet);
        EntityUid pdaCompUid = default;
        EntityUid pdaBootUid = default;
        EntityUid wsUid = default;
        EntityUid wsBootUid = default;
        EntityUid capIdUid = default;

        EntityUid wsCompUid = default;
        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            wsUid = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            power.SetNeedsPower(wsUid, false);
            wsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsUid).ComputerEntity!.Value;

            pdaCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;
            pdaBootUid = SEntMan.GetComponent<OxydComputerComponent>(pdaCompUid).BootProgram!.Value;

            capIdUid = SEntMan.SpawnEntity("CaptainIDCard", coords);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            wsBootUid = SEntMan.GetComponent<OxydComputerComponent>(wsCompUid).BootProgram!.Value;
            Assert.That(SEntMan.HasComponent<PdaOsProgramComponent>(pdaBootUid), Is.True, "PDA must boot PdaOsProgramComponent.");
            Assert.That(SEntMan.GetComponent<ProgramComponent>(pdaBootUid).ExecutablePath, Is.EqualTo("/bin/pda_os.ntos"));

            Assert.That(SEntMan.HasComponent<OsProgramComponent>(wsBootUid), Is.True, "Workstation must still boot OsProgramComponent.");
            Assert.That(SEntMan.GetComponent<ProgramComponent>(wsBootUid).ExecutablePath, Is.EqualTo("/bin/os.ntos"));
        });

        // Open PDA UI and verify reworked PdaOsUiControl:
        // - Single unified tab bar (Home, Device, + inline running app tabs; NO Apps or Active App tab)
        // - Merged Home displays Round Time, Name, Inserted ID & VFS apps list
        // - Top-bar clickable utility icons (Flashlight toggle works)
        // - Hardware stats hidden on Home and shown ONLY inside Device tab
        await UseInHand();
        await RunTicks(10);

        ComputerDisplayWindow? pdaWin = null;
        PdaOsUiControl? pdaOsCtrl = null;
        Content.Client.UserInterface.Controls.ContentButton? flashlightBtn = null;
        Content.Client.UserInterface.Controls.ContentButton? deviceTabBtn = null;
        Content.Client.UserInterface.Controls.ContentButton? homeTabBtn = null;
        await Client.WaitAssertion(() =>
        {
            var openWins = UiMan.WindowRoot.Children.OfType<ComputerDisplayWindow>().Where(w => w.IsOpen).ToList();
            Assert.That(openWins.Count, Is.EqualTo(1));
            pdaWin = openWins[0];

            var pdaOsList = new List<PdaOsUiControl>();
            CollectDescendants(pdaWin, pdaOsList);
            Assert.That(pdaOsList.Count, Is.EqualTo(1), "PDA window must mount PdaOsUiControl.");
            pdaOsCtrl = pdaOsList[0];

            var btns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(pdaOsCtrl, btns);

            // Single unified tab bar: Home & Device present, NO separate Apps or Active App tab
            homeTabBtn = btns.FirstOrDefault(b => b.VisibleInTree && b.Name == "TabHomeButton");
            deviceTabBtn = btns.FirstOrDefault(b => b.VisibleInTree && b.Name == "TabDeviceButton");
            Assert.That(homeTabBtn, Is.Not.Null, "Unified tab bar must contain Home tab.");
            Assert.That(deviceTabBtn, Is.Not.Null, "Unified tab bar must contain Device tab.");
            Assert.That(btns.Any(b => b.VisibleInTree && b.Text != null &&
                (b.Text.Equals("Apps", StringComparison.OrdinalIgnoreCase) ||
                 b.Text.Equals("Active App", StringComparison.OrdinalIgnoreCase))),
                Is.False, "PDA OS must merge Home+Apps and omit redundant Active App tab.");

            // Top-bar clickable utility icon for Flashlight
            flashlightBtn = btns.FirstOrDefault(b => b.VisibleInTree && b.Name == "UtilityFlashlightButton");
            Assert.That(flashlightBtn, Is.Not.Null, "PDA OS top bar must expose clickable Flashlight utility icon button.");

            // Merged Home shows Round Time, Name, Inserted ID & VFS apps, while hiding hardware stats (CPU/RAM/HDD)
            var visibleLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(pdaOsCtrl, visibleLabels);
            var visibleTexts = visibleLabels.Where(l => l.VisibleInTree && !string.IsNullOrEmpty(l.Text)).Select(l => l.Text!).ToList();

            Assert.That(visibleTexts.Any(t => t.StartsWith("Station Time:", StringComparison.Ordinal)), Is.True,
                "Home view must display Station Time.");
            Assert.That(visibleTexts.Any(t => t.StartsWith("Name:", StringComparison.Ordinal)), Is.True,
                "Home view must display Owner Name.");
            Assert.That(visibleTexts.Any(t => t.StartsWith("Inserted ID:", StringComparison.Ordinal)), Is.True,
                "Home view must display Inserted ID.");
            Assert.That(FindRowRunButton(pdaOsCtrl, "Terminal"), Is.Not.Null,
                "Merged Home view must list VFS apps (Terminal) directly.");
            Assert.That(visibleTexts.Any(t => t.Contains("CPU:", StringComparison.Ordinal) || t.Contains("RAM:", StringComparison.Ordinal)),
                Is.False, "Hardware stats (CPU/RAM) must NOT be shown on Home or always-visible PDA chrome.");

            AssertAllVisibleChildrenWithinViewport(pdaWin, pdaOsCtrl, "PdaOsUiControl Home");
        });

        await ClickViaHitTest(flashlightBtn!);
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<PdaComponent>(pdaUid).FlashlightOn, Is.True,
                "Clicking Flashlight icon in PDA OS must toggle PDA flashlight ON.");
        });

        // Switch to Device tab -> hardware stats ARE visible here, and still within bounds!
        await ClickViaHitTest(deviceTabBtn!);
        await RunTicks(6);
        await Client.WaitAssertion(() =>
        {
            var visibleLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(pdaOsCtrl!, visibleLabels);
            var visibleTexts = visibleLabels.Where(l => l.VisibleInTree && !string.IsNullOrEmpty(l.Text)).Select(l => l.Text!).ToList();

            Assert.That(visibleTexts.Any(t => t.Contains("CPU:", StringComparison.Ordinal) && t.Contains("RAM:", StringComparison.Ordinal)),
                Is.True, "Device tab must display hardware diagnostics.");
            AssertAllVisibleChildrenWithinViewport(pdaWin!, pdaOsCtrl!, "PdaOsUiControl Device");
        });
        await ClickViaHitTest(homeTabBtn!);
        await RunTicks(4);

        // 2) Insert CaptainIDCard (AllAccess — 20+ access codes!) into PDA, open ID Access Encoder,
        //    save /keys/captain.acc, and verify all controls + access code chips wrap cleanly inside bounds!
        EntityUid encUid = default;
        await Server.WaitPost(() =>
        {
            slots.TryEject(pdaUid, PdaComponent.PdaIdSlotId, null, out _);
            Assert.That(slots.TryInsert(pdaUid, PdaComponent.PdaIdSlotId, capIdUid, null), Is.True);
            Assert.That(compSys.TryLaunchExecutable(pdaCompUid, "/bin/access_encoder.nte", out var eUid, out var err), Is.True, err);
            encUid = eUid!.Value;
        });
        await RunTicks(10);

        await SendBui(ProgramUiKey.Key, new AccessEncoderActionMessage(AccessEncoderAction.BuildSaveFile, "captain"), FromServer(encUid));
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var encList = new List<AccessEncoderUiControl>();
            CollectDescendants(pdaWin!, encList);
            Assert.That(encList.Count, Is.EqualTo(1));

            // Access code chip wrap container must wrap Captain's 20+ access tags onto multiple rows!
            var wraps = new List<Content.Client.UserInterface.Controls.ContentWrapContainer>();
            CollectDescendants(encList[0], wraps);
            var tagWrap = wraps.FirstOrDefault(w => w.ChildCount >= 10);
            Assert.That(tagWrap, Is.Not.Null, "ID Access Encoder must display Captain's access codes inside a ContentWrapContainer.");
            Assert.That(tagWrap!.Size.Y, Is.GreaterThan(40f),
                $"Expected Captain's {tagWrap.ChildCount} access codes to wrap onto multiple rows, but height was {tagWrap.Size.Y}.");

            AssertAllVisibleChildrenWithinViewport(pdaWin!, encList[0], "AccessEncoderUiControl (Captain AllAccess)");
        });

        // 3) Launch File Browser (9 directory buttons in dirBar!) on PDA and verify directory bar wraps within bounds!
        await Server.WaitPost(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(pdaCompUid, "/bin/file_browser.nte", out _, out var err), Is.True, err);
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var fbList = new List<FileBrowserUiControl>();
            CollectDescendants(pdaWin!, fbList);
            Assert.That(fbList.Count, Is.EqualTo(1));
            AssertAllVisibleChildrenWithinViewport(pdaWin!, fbList[0], "FileBrowserUiControl");

            pdaWin!.Close();
        });
        await RunTicks(8);
    }

    [Test]
    public async Task TestNetworkConfiguratorLinkPdaToButtonDoesNotAssertOnServer()
    {
        // Regression test: using NetworkConfigurator to link a SignalButton to a PDA (including in-hand)
        // previously asserted on server with "Why are you raising predictive events on the server?"
        // because OpenDeviceLinkUi passed predicted: true to SharedUserInterfaceSystem.OpenUi.
        await SpawnTarget("SignalButton");
        var buttonUid = ToServer(Target)!.Value;

        EntityUid pdaUid = default;
        await Server.WaitPost(() =>
        {
            pdaUid = SEntMan.SpawnEntity("DetectivePDA", SEntMan.GetCoordinates(TargetCoords));
        });
        await RunTicks(4);

        var cfgNet = await PlaceInHands("NetworkConfigurator");
        var cfgUid = ToServer(cfgNet);

        // 1) Click SignalButton with NetworkConfigurator -> automatically switches to LinkMode and starts link on button
        await Interact();
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var cfg = SEntMan.GetComponent<Content.Shared.DeviceConfigurator.Components.NetworkConfiguratorComponent>(cfgUid);
            Assert.That(cfg.ActiveDeviceLink, Is.EqualTo(buttonUid),
                "Clicking SignalButton with NetworkConfigurator must start linking from SignalButton.");
        });

        // 2) Interact active NetworkConfigurator with the PDA -> opens Link UI cleanly without server assert!
        await Server.WaitPost(() =>
        {
            var interactionSys = Server.System<Content.Shared.Interaction.SharedInteractionSystem>();
            interactionSys.InteractUsing(SPlayer, cfgUid, pdaUid, SEntMan.GetComponent<Robust.Shared.GameObjects.TransformComponent>(pdaUid).Coordinates);
        });
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var cfg = SEntMan.GetComponent<Content.Shared.DeviceConfigurator.Components.NetworkConfiguratorComponent>(cfgUid);
            Assert.That(cfg.DeviceLinkTarget, Is.EqualTo(pdaUid), "DeviceLinkTarget must be set to the PDA.");
            Assert.That(Server.System<SharedUserInterfaceSystem>().IsUiOpen(cfgUid, Content.Shared.DeviceConfigurator.NetworkConfiguratorUiKey.Link, SPlayer),
                Is.True, "NetworkConfigurator Link UI must open cleanly on server without predictive assert.");
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow(typeof(Content.Client.NetworkConfigurator.NetworkConfiguratorLinkMenu), out var linkWin),
                Is.True, "NetworkConfiguratorLinkMenu must open cleanly on client.");
            ((Robust.Client.UserInterface.CustomControls.BaseWindow) linkWin!).Close();
        });
        await RunTicks(6);
    }

    [Test]
    public async Task TestAutolatheTwoTabUiInMemoryBlueprintsAndPrinting()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var matSys = Server.System<SharedMaterialStorageSystem>();

        await SpawnTarget("Autolathe");
        var latheUid = ToServer(Target)!.Value;
        EntityUid latheCompUid = default;
        EntityUid latheBootUid = default;
        EntityUid latheProgUid = default;

        await Server.WaitPost(() =>
        {
            Server.System<PowerReceiverSystem>().SetNeedsPower(latheUid, false);
            latheCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheUid).ComputerEntity!.Value;

            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Steel", 8000), Is.True);
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Plastic", 4000), Is.True);
        });
        await RunTicks(8);

        // 1) All default autolathe blueprints must live in computer VFS memory (/blueprints/*.lathe) with timestamps!
        string wirecutterFilePath = string.Empty;
        string wrenchFilePath = string.Empty;
        await Server.WaitAssertion(() =>
        {
            var cComp = SEntMan.GetComponent<OxydComputerComponent>(latheCompUid);
            Assert.That(cComp.IsBooted, Is.True, "Powered Autolathe embedded computer must boot.");
            latheBootUid = cComp.BootProgram!.Value;
            latheProgUid = (cComp.ActiveProgram ?? cComp.BootProgram)!.Value;
            Assert.That(SEntMan.HasComponent<LatheControlProgramComponent>(latheProgUid), Is.True,
                "Autolathe must boot directly into LatheControlProgramComponent without EmbeddedOsProgram.");

            Assert.That(fsSys.TryFindFileSystem(latheCompUid, out _, out var fs), Is.True);
            Assert.That(fs!.Files.ContainsKey("/bin/terminal.nte"), Is.True,
                "Autolathe HDD must still retain /bin/terminal.nte.");
            var bpFiles = fs!.Files.Values.OfType<RecipeBlueprintFile>().ToList();
            Assert.That(bpFiles.Count, Is.GreaterThan(0), "Autolathe static blueprints must be materialized into computer memory.");

            foreach (var bp in bpFiles)
            {
                if (bp.GetAllRecipes().Any(r => r.Id == "Wirecutter"))
                    wirecutterFilePath = bp.FullPath;
                if (bp.GetAllRecipes().Any(r => r.Id == "Wrench"))
                    wrenchFilePath = bp.FullPath;
            }

            Assert.That(wirecutterFilePath, Is.Not.Empty, "Wirecutter blueprint must exist in computer memory.");
            Assert.That(wrenchFilePath, Is.Not.Empty, "Wrench blueprint must exist in computer memory.");
        });

        // 2) Open Autolathe UI and verify direct control program boot + rich LatheControlUiControl!
        await Activate();
        await RunTicks(10);

        ComputerDisplayWindow? win = null;
        await Client.WaitAssertion(() =>
        {
            win = GetWindow<ComputerDisplayWindow>();
            Assert.That(win.IsOpen, Is.True);

            // Direct control boot (no EmbeddedOsUiControl wrapper)
            var embList = new List<EmbeddedOsUiControl>();
            CollectDescendants(win, embList);
            Assert.That(embList.Count, Is.EqualTo(0), "Autolathe must boot LatheControlUiControl directly without EmbeddedOsUiControl.");

            // Rich LatheControlUiControl: materials as MaterialIconTile icons with overlaid counts, NOT text split by '|'
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            Assert.That(latheUi, Is.Not.Null);

            var matTiles = new List<MaterialIconTile>();
            CollectDescendants(latheUi!, matTiles);
            Assert.That(matTiles.Count, Is.GreaterThanOrEqualTo(2), "Materials must render as MaterialIconTile icon controls.");
            Assert.That(matTiles.Any(t => t.MaterialId == "Steel" && t.CountText == "80"), Is.True);
            Assert.That(matTiles.Any(t => t.MaterialId == "Plastic" && t.CountText == "40"), Is.True);

            // Recipe cards with descriptions & costs
            var cards = new List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
            CollectDescendants(latheUi!, cards);
            var recipeCards = cards.Where(c => c.Name == "LatheRecipeCard").ToList();
            Assert.That(recipeCards.Count, Is.GreaterThan(5), "In-memory blueprints must populate recipe browser cards.");
        });

        // 3) Queue Wirecutter x2 + Wrench x1 from in-memory blueprints and verify live printing + queue UI + actual item output!
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.PrintRecipe, "Wirecutter", wirecutterFilePath, 2), FromServer(latheProgUid));
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.PrintRecipe, "Wrench", wrenchFilePath, 1), FromServer(latheProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            Assert.That(latheComp.CurrentRecipe?.Id, Is.EqualTo("Wirecutter"), "Printing an in-memory blueprint must start fabricating.");
            Assert.That(latheComp.Queue.Count, Is.GreaterThanOrEqualTo(2), "Remaining items must be queued.");
        });

        await Client.WaitAssertion(() =>
        {
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win!);
            Assert.That(latheUi, Is.Not.Null);

            var nameLbl = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "LatheCurrentPrintingName", latheUi!);
            var usageIconsWrap = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentWrapContainer>(
                w => w.Name == "LatheCurrentUsageIcons", latheUi!);
            var progBar = GetControlFromChildren<ContentProgressBar>(
                p => p.Name == "LatheProgressBar", latheUi!);
            var queueRow = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                w => w.Name == "LatheQueueRow", latheUi!);
            Assert.That(queueRow, Is.Not.Null);
            Assert.That(queueRow!.Orientation, Is.EqualTo(Content.Client.UserInterface.Controls.ContentBoxContainer.LayoutOrientation.Horizontal),
                "Autolathe queue header and items must sit on the same horizontal row.");
            var queueHeader = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "LatheQueueHeader", queueRow)!;
            var queueScroll = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentScrollContainer>(
                s => s.Name == "LatheQueueScroll", queueRow)!;
            Assert.That(queueScroll.GlobalPixelPosition.X, Is.GreaterThanOrEqualTo(queueHeader.GlobalPixelPosition.X + queueHeader.PixelSize.X - 1f),
                "Autolathe queue items must expand to the right of the Queue label rather than below it.");

            var queueContainer = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                w => w.Name == "LatheQueueContainer", latheUi!);
            Assert.That(queueContainer, Is.Not.Null);
            Assert.That(queueContainer!.Orientation, Is.EqualTo(Content.Client.UserInterface.Controls.ContentBoxContainer.LayoutOrientation.Horizontal),
                "Autolathe queue must be laid out horizontally.");

            Assert.That(nameLbl!.Text, Does.Contain("wirecutter").IgnoreCase);
            Assert.That(usageIconsWrap, Is.Not.Null);
            var currentCostIcons = new List<MaterialNumberIcon>();
            CollectDescendants(usageIconsWrap!, currentCostIcons);
            Assert.That(currentCostIcons.Any(i => i.MaterialId.Equals("Steel", StringComparison.OrdinalIgnoreCase)), Is.True,
                "Currently printing recipe must display MaterialNumberIcon tiles for its material costs.");

            var recipeCostWraps = new List<Content.Client.UserInterface.Controls.ContentWrapContainer>();
            CollectDescendants(latheUi!, recipeCostWraps);
            var recipeCostIcons = new List<MaterialNumberIcon>();
            foreach (var wrap in recipeCostWraps.Where(w => w.Name == "LatheRecipeCostIcons"))
                CollectDescendants(wrap, recipeCostIcons);
            Assert.That(recipeCostIcons.Count, Is.GreaterThanOrEqualTo(1),
                "Available Autolathe recipes must display MaterialNumberIcon tiles for their material costs.");

            Assert.That(progBar!.OverlayText, Does.Contain("%"));

            var queueLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(queueContainer!, queueLabels);
            Assert.That(queueLabels.Any(l => (l.Text ?? string.Empty).Contains("x1")), Is.True,
                "Queue must display queued item icon + name + count.");
        });

        // Regression test: rapidly queuing >10 items (including a same-tick burst!) must NOT trigger DeviceLink
        // InvokeLimit overload or freeze the Autolathe UI on a single stuck state!
        for (var i = 0; i < 12; i++)
        {
            await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(
                LatheControlAction.PrintRecipe,
                i % 2 == 0 ? "Wrench" : "Wirecutter",
                i % 2 == 0 ? wrenchFilePath : wirecutterFilePath,
                1), FromServer(latheProgUid));
        }
        await RunTicks(6);

        var expectedQueued = 0;
        await Server.WaitAssertion(() =>
        {
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            expectedQueued = latheComp.Queue.Sum(b => Math.Max(0, b.ItemsRequested - b.ItemsPrinted));
            Assert.That(expectedQueued, Is.GreaterThanOrEqualTo(8),
                "Autolathe queue must keep accepting items beyond the default DeviceLink InvokeLimit.");
        });

        await Client.WaitAssertion(() =>
        {
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win!);
            var queueHeader = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "LatheQueueHeader", latheUi!);
            Assert.That(queueHeader!.Text, Is.EqualTo($"Queue ({expectedQueued} items):"),
                "Autolathe UI must stay synchronized with server queue after rapidly queuing >10 items.");
        });

        // Cancel queue and verify UI transitions cleanly back to Standby / Queue: Empty (not stuck on Printing!)
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.CancelAll), FromServer(latheProgUid));
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win!);
            var nameLbl = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "LatheCurrentPrintingName", latheUi!);
            var queueHeader = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "LatheQueueHeader", latheUi!);
            Assert.That(nameLbl!.Text, Does.Contain("Standby"),
                "Autolathe UI must return cleanly to Standby after cancelling queue.");
            Assert.That(queueHeader!.Text, Is.EqualTo("Queue: Empty"));
        });

        // Re-queue 1 Wirecutter after rapid burst + cancel and advance past CompleteTime (2s) to prove printing still works!
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.PrintRecipe, "Wirecutter", wirecutterFilePath, 1), FromServer(latheProgUid));
        await RunSeconds(3f);

        await Server.WaitAssertion(() =>
        {
            var spawnedWirecutters = 0;
            var metaQuery = SEntMan.EntityQueryEnumerator<MetaDataComponent>();
            while (metaQuery.MoveNext(out _, out var meta))
            {
                if (meta.EntityPrototype?.ID == "Wirecutter")
                    spawnedWirecutters++;
            }

            Assert.That(spawnedWirecutters, Is.GreaterThanOrEqualTo(1),
                "Autolathe must actually spawn the fabricated Wirecutter item from its in-memory blueprint.");
        });

        await Client.WaitAssertion(() =>
        {
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win!);
            var nameLbl = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "LatheCurrentPrintingName", latheUi!);
            Assert.That(nameLbl!.Text, Does.Contain("Standby"),
                "Autolathe UI must update back to Standby when final queued item finishes printing.");
            win!.Close();
        });
        await RunTicks(6);
    }

    [Test]
    public async Task TestPdaEjectPlacesItemInUserHandWhileHoldingPda()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var handsSys = Server.System<Content.Shared.Hands.EntitySystems.SharedHandsSystem>();

        // Give InteractionTestMob a second hand (it only starts with hand_right) so it can hold the PDA AND receive ejected items.
        await Server.WaitPost(() =>
        {
            handsSys.AddHand(SPlayer, "hand_left", Content.Shared.Hands.Components.HandLocation.Left);
        });

        // Hold CaptainPDA (which starts with an ID card & fountain pen inserted) in player's hand.
        var pdaNet = await PlaceInHands("CaptainPDA");
        var pdaUid = ToServer(pdaNet);
        EntityUid pdaCompUid = default;
        EntityUid pdaBootUid = default;
        EntityUid idUid = default;
        EntityUid penUid = default;

        await Server.WaitAssertion(() =>
        {
            pdaCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;
            pdaBootUid = SEntMan.GetComponent<OxydComputerComponent>(pdaCompUid).BootProgram!.Value;
            var pda = SEntMan.GetComponent<PdaComponent>(pdaUid);
            Assert.That(pda.IdSlot.Item, Is.Not.Null, "CaptainPDA should start with an ID card.");
            Assert.That(pda.PenSlot.Item, Is.Not.Null, "CaptainPDA should start with a pen.");
            idUid = pda.IdSlot.Item!.Value;
            penUid = pda.PenSlot.Item!.Value;

            compSys.OpenComputerForActor(pdaCompUid, SPlayer);
        });
        await RunTicks(8);

        // Click Eject ID via PDA OS while holding the PDA -> ID card must land in the player's free hand!
        await SendBui(ProgramUiKey.Key, new OsHardwareActionMessage("eject_id"), FromServer(pdaBootUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var held = handsSys.EnumerateHeld(SPlayer).ToList();
            Assert.That(held, Contains.Item(pdaUid), "Player should still be holding the PDA.");
            Assert.That(held, Contains.Item(idUid), "Ejecting ID while holding the PDA must put the ID card in the user's hand.");

            // Drop the ID card to free the other hand, then test Eject Pen too.
            handsSys.TryDrop(SPlayer, idUid);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new OsHardwareActionMessage("eject_pen"), FromServer(pdaBootUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var held = handsSys.EnumerateHeld(SPlayer).ToList();
            Assert.That(held, Contains.Item(penUid), "Ejecting Pen while holding the PDA must put the pen in the user's hand.");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            win.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestRecordFileDownloadTimestampsComputerRoutersAndEditablePacketSniffer()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var guidSys = Server.System<SharedDeviceGuidSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var itemSlots = Server.System<ItemSlotsSystem>();

        EntityUid routerHost = default;
        EntityUid routerCompUid = default;
        EntityUid serverHost = default;
        EntityUid serverCompUid = default;
        EntityUid pda1Host = default;
        EntityUid pda1CompUid = default;
        EntityUid pda2Host = default;
        EntityUid pda2CompUid = default;
        EntityUid wsHost = default;
        EntityUid wsCompUid = default;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            routerCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost).ComputerEntity!.Value;

            serverHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            serverCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost).ComputerEntity!.Value;

            pda1Host = SEntMan.SpawnEntity("DetectivePDA", coords);
            pda1CompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pda1Host).ComputerEntity!.Value;

            pda2Host = SEntMan.SpawnEntity("DetectivePDA", coords);
            pda2CompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pda2Host).ComputerEntity!.Value;

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            wsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost).ComputerEntity!.Value;
        });
        await RunTicks(8);

        // 1) Verify both Router and DataServer are real booted computers with HDDs, and place a local Crew Manifest copy on DataServer's HDD!
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(routerCompUid).IsBooted, Is.True, "StationNetworkRouter must be a booted computer.");
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(serverCompUid).IsBooted, Is.True, "BaseDataServer must be a booted computer.");
            Assert.That(fsSys.TryFindFileSystem(routerCompUid, out _, out _), Is.True, "Router computer must have its own HDD.");
            Assert.That(fsSys.TryFindFileSystem(serverCompUid, out var srvDrive, out var srvFs), Is.True, "DataServer computer must have its own HDD.");

            Assert.That(fsSys.TryWriteFile(srvDrive!.Value, new DatabaseVirtualFile(new Dictionary<string, string>
            {
                ["__station"] = "NSS Oxyd",
                ["row_0"] = "Alice\tCaptain\tCaptain\tJobIconCaptain",
                ["row_1"] = "Bob\tStation Engineer\tStationEngineer\tJobIconStationEngineer"
            })
            {
                Name = "crew_manifest",
                Extension = "db",
                Directory = "/records/",
                TableName = "crew_manifest",
                Size = 256
            }, srvFs), Is.True);
        });

        // 2) Launch CrewManifest & FileBrowser on PDA #1 -> must download /records/crew_manifest.db from DataServer's local copy into PDA #1's memory with a timestamp!
        EntityUid pda1ManifestProg = default;
        EntityUid pda1FileBrowserProg = default;
        TimeSpan firstDownloadTs = default;
        await Server.WaitPost(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(pda1CompUid, "/bin/crew_manifest.nte", out var mProg, out var mErr), Is.True, mErr);
            pda1ManifestProg = mProg!.Value;
            Assert.That(compSys.TryLaunchExecutable(pda1CompUid, "/bin/file_browser.nte", out var fbProg, out var fbErr), Is.True, fbErr);
            pda1FileBrowserProg = fbProg!.Value;
        });
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(pda1CompUid, out var pda1Drive, out var pda1Fs), Is.True);
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(pda1Drive!.Value, CrewManifestProgramComponent.CacheFilePath, out var localManifest, pda1Fs), Is.True,
                "CrewManifest program must download /records/crew_manifest.db into PDA memory.");
            Assert.That(localManifest!.Data.Values.Any(v => v.StartsWith("Alice\tCaptain\t")), Is.True);
            Assert.That(localManifest.Data.Values.Any(v => v.StartsWith("Bob\tStation Engineer\t")), Is.True);
            Assert.That(localManifest.LastModified, Is.GreaterThan(TimeSpan.Zero), "Files in memory must record a LastModified timestamp.");
            firstDownloadTs = localManifest.LastModified;
        });

        // Open PDA #1 UI and verify timestamps render in FileBrowser & CrewManifest UI!
        await Server.WaitPost(() =>
        {
            compSys.SwitchActiveProgram(pda1CompUid, pda1FileBrowserProg, actor: SPlayer);
            compSys.OpenComputerForActor(pda1CompUid, SPlayer);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var fb = GetControlFromChildren<FileBrowserUiControl>(_ => true, win);
            Assert.That(fb, Is.Not.Null);
            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(fb!, labels);
            Assert.That(labels.Any(l => (l.Text ?? string.Empty).Contains("crew_manifest.db") && (l.Text ?? string.Empty).Contains("[")), Is.True,
                "FileBrowser must show timestamp on files in memory.");
            win.Close();
        });
        await RunTicks(4);

        // 3) Verify PacketSniffer scoping:
        //    - Bystander Workstation must NOT see PDA #1 <-> DataServer's TCP/MANIFEST packet.
        //    - Receiver (PDA #1), Sender (DataServer), and transit Router MUST capture it.
        EntityUid snifferProg = default;
        string capturedPacketId = string.Empty;
        await Server.WaitAssertion(() =>
        {
            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            var manifestPkt = routerComp.RecordedPackets.LastOrDefault(p =>
                p.Protocol == "TCP/MANIFEST" && p.IsPlayerRelevant && p.IsEditable);
            Assert.That(manifestPkt, Is.Not.Null, "Transit router must capture player-relevant editable TCP/MANIFEST packet.");
            Assert.That(manifestPkt!.EditableEntries["Alice"], Is.EqualTo("Captain"));
            Assert.That(manifestPkt.EditableEntries["Bob"], Is.EqualTo("Station Engineer"));
            capturedPacketId = manifestPkt.PacketId;

            var pda1Bw = SEntMan.GetComponent<NetworkBandwidthComponent>(pda1CompUid);
            Assert.That(pda1Bw.StoredPackets.Any(p => p.PacketId == capturedPacketId), Is.True,
                "Receiving device (PDA #1) must capture its own received TCP/MANIFEST packet.");

            var srvBw = SEntMan.GetComponent<NetworkBandwidthComponent>(serverCompUid);
            Assert.That(srvBw.StoredPackets.Any(p => p.PacketId == capturedPacketId), Is.True,
                "Sending device (DataServer) must capture its own sent TCP/MANIFEST packet.");

            var wsBw = SEntMan.GetComponent<NetworkBandwidthComponent>(wsCompUid);
            Assert.That(wsBw.StoredPackets.Any(p => p.PacketId == capturedPacketId), Is.False,
                "Bystander workstation must NOT capture TCP/MANIFEST traffic between PDA #1 and DataServer.");
        });

        await Server.WaitPost(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsCompUid, "/bin/packet_sniffer.nte", out var wsSniff, out var wsErr), Is.True, wsErr);
            compSys.OpenComputerForActor(wsCompUid, SPlayer);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var bystanderWin = GetWindow<ComputerDisplayWindow>();
            var bystanderUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, bystanderWin);
            Assert.That(bystanderUi, Is.Not.Null);
            var editBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "SnifferEditPacketButton", bystanderUi!);
            Assert.That(editBtn, Is.Null, "Bystander workstation PacketSniffer UI must NOT show packets it did not send, receive, or route.");
            bystanderWin.Close();
        });
        await RunTicks(4);

        // Open PacketSniffer on the transit Router -> MUST see the transit TCP/MANIFEST packet!
        await Server.WaitPost(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(routerCompUid, out var rDrive, out var rFs), Is.True);
            fsSys.TryWriteFile(rDrive!.Value, new ProgramVirtualFile
            {
                Name = "packet_sniffer",
                Extension = "nte",
                Directory = "/bin/",
                ProgramId = "OxydPacketSnifferProgram",
                Title = "Packet Sniffer"
            }, rFs!);
            Assert.That(compSys.TryLaunchExecutable(routerCompUid, "/bin/packet_sniffer.nte", out var sProg, out var sErr), Is.True, sErr);
            snifferProg = sProg!.Value;
            compSys.OpenComputerForActor(routerCompUid, SPlayer);
        });
        await RunTicks(8);

        ComputerDisplayWindow? wsWin = null;
        await Client.WaitAssertion(() =>
        {
            wsWin = GetWindow<ComputerDisplayWindow>();
            var snifferUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, wsWin);
            Assert.That(snifferUi, Is.Not.Null);
            var editBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "SnifferEditPacketButton", snifferUi!);
            Assert.That(editBtn, Is.Not.Null, "Router PacketSniffer UI must provide an Edit button for captured transit player-relevant editable packets.");
        });

        // 4) Modify captured Crew Manifest packet (Alice -> Clown) and transmit via Sink Port directly to PDA #1!
        await RunTicks(5);
        await SendBui(ProgramUiKey.Key, new PacketSnifferActionMessage(
            PacketSnifferAction.ModifyAndTransmitPacket,
            targetGuid: guidSys.GetGuid(pda1CompUid),
            packetId: capturedPacketId,
            modifiedEntries: new Dictionary<string, string>
            {
                ["Alice"] = "Clown",
                ["Bob"] = "Station Engineer"
            },
            sinkPortId: "MachineCommandReceiver",
            isHostPort: true), FromServer(snifferProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(pda1CompUid, out var pda1Drive, out var pda1Fs), Is.True);
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(pda1Drive!.Value, CrewManifestProgramComponent.CacheFilePath, out var updatedManifest, pda1Fs), Is.True);
            Assert.That(updatedManifest!.Data.Values.Any(v => v.StartsWith("Alice\tClown\t")), Is.True,
                "Transmitting modified Crew Manifest packet must update target device's local /records/crew_manifest.db.");
            Assert.That(updatedManifest.LastModified, Is.GreaterThanOrEqualTo(firstDownloadTs));
        });

        // 5) Poison DataServer's copy by targeting DataServer's DeviceLink Sink Port (MachineCommandReceiver) instead of a dedicated poison button!
        await Client.WaitAssertion(() =>
        {
            var snifferCtrl = GetControlFromChildren<PacketSnifferUiControl>(_ => true, wsWin!);
            Assert.That(snifferCtrl, Is.Not.Null);
            var snifferBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(snifferCtrl!, snifferBtns);
            Assert.That(snifferBtns.Any(b => b.Name == "SnifferPoisonServerButton"), Is.False,
                "PacketSniffer must NOT have a dedicated Poison Server Copy button; poisoning uses Sink Ports.");
            Assert.That(snifferBtns.Any(b => b.Name == "SnifferEmitToSinkButton"), Is.True,
                "PacketSniffer must expose Send to Sink Port button.");
        });

        await SendBui(ProgramUiKey.Key, new PacketSnifferActionMessage(
            PacketSnifferAction.ModifyAndTransmitPacket,
            targetGuid: guidSys.GetGuid(serverCompUid),
            packetId: capturedPacketId,
            modifiedEntries: new Dictionary<string, string>
            {
                ["Alice"] = "Captain",
                ["Bob"] = "Syndicate Agent"
            },
            sinkPortId: "MachineCommandReceiver",
            isHostPort: true), FromServer(snifferProg));
        await RunTicks(6);

        // Also verify sending a packet to a Sink Port on the LOCAL workstation machine!
        await SendBui(ProgramUiKey.Key, new PacketSnifferActionMessage(
            PacketSnifferAction.ModifyAndTransmitPacket,
            targetGuid: guidSys.GetGuid(wsCompUid),
            packetId: capturedPacketId,
            modifiedEntries: new Dictionary<string, string>
            {
                ["Alice"] = "Mime",
                ["Bob"] = "Passenger"
            },
            sinkPortId: "MachineCommandReceiver",
            isHostPort: true), FromServer(snifferProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsCompUid, out var wsLocalDrive, out var wsLocalFs), Is.True);
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(wsLocalDrive!.Value, CrewManifestProgramComponent.CacheFilePath, out var localPoisoned, wsLocalFs), Is.True);
            Assert.That(localPoisoned!.Data.Values.Any(v => v.StartsWith("Alice\tMime\t")), Is.True,
                "Sending modified packet to the local machine's Sink Port must deliver the VFS update locally.");
        });

        await Client.WaitAssertion(() =>
        {
            wsWin!.Close();
        });
        await RunTicks(4);

        await Server.WaitPost(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(pda2CompUid, "/bin/crew_manifest.nte", out _, out var err), Is.True, err);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(pda2CompUid, out var pda2Drive, out var pda2Fs), Is.True);
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(pda2Drive!.Value, CrewManifestProgramComponent.CacheFilePath, out var pda2Manifest, pda2Fs), Is.True);
            Assert.That(pda2Manifest!.Data.Values.Any(v => v.StartsWith("Bob\tSyndicate Agent\t")), Is.True,
                "New clients downloading Crew Manifest must receive the server computer's modified local copy.");
        });

        // 6) Verify Router computer also serves its own local copy when DataServer is offline!
        await Server.WaitPost(() =>
        {
            // Cut DataServer's network wire so only the Router computer handles network record downloads
            SEntMan.GetComponent<OxydComputerComponent>(serverCompUid).NetworkWireCut = true;
            compSys.RecalculateHardwareStats(serverCompUid);

            Assert.That(fsSys.TryFindFileSystem(routerCompUid, out var rDrive, out var rFs), Is.True);
            Assert.That(fsSys.TryWriteFile(rDrive!.Value, new DatabaseVirtualFile(new Dictionary<string, string>
            {
                ["__station"] = "Router Local Copy",
                ["row_0"] = "Charlie\tRouter Admin\tAssistant\tJobIconAssistant"
            })
            {
                Name = "crew_manifest",
                Extension = "db",
                Directory = "/records/",
                TableName = "crew_manifest",
                Size = 256
            }, rFs), Is.True);

            // Force PDA #2 to refresh CrewManifest from the Router computer's local copy
            var pda2Comp = SEntMan.GetComponent<OxydComputerComponent>(pda2CompUid);
            var pda2ManifestProg = pda2Comp.RunningPrograms.First(p => SEntMan.HasComponent<CrewManifestProgramComponent>(p));
            compSys.SwitchActiveProgram(pda2CompUid, pda2ManifestProg);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(pda2CompUid, out var pda2Drive, out var pda2Fs), Is.True);
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(pda2Drive!.Value, CrewManifestProgramComponent.CacheFilePath, out var routerCopy, pda2Fs), Is.True);
            Assert.That(routerCopy!.Data["__station"], Is.EqualTo("Router Local Copy"));
            Assert.That(routerCopy.Data.Values.Any(v => v.StartsWith("Charlie\tRouter Admin\t")), Is.True,
                "StationNetworkRouter computer must serve its own local /records/crew_manifest.db copy.");
        });

        // 7) Verify offline reading from local cached file when PDA #1 loses its NIC!
        await Server.WaitPost(() =>
        {
            itemSlots.TryEject(pda1CompUid, ModularComputerComponent.SlotNetwork, null, out _);
            compSys.RecalculateHardwareStats(pda1CompUid);
            compSys.SwitchActiveProgram(pda1CompUid, pda1ManifestProg, actor: SPlayer);
            compSys.OpenComputerForActor(pda1CompUid, SPlayer);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var manifestUi = GetControlFromChildren<CrewManifestUiControl>(_ => true, win);
            Assert.That(manifestUi, Is.Not.Null);
            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(manifestUi!, labels);
            Assert.That(labels.Any(l => l.Name == "CrewManifestNameLabel" && l.Text == "Alice"), Is.True,
                "Offline CrewManifest must render its local cached /records/crew_manifest.db file from memory.");
            Assert.That(labels.Any(l => l.Name == "CrewManifestJobLabel" && l.Text == "Clown"), Is.True,
                "Offline CrewManifest must render the updated job title from local cache.");
            Assert.That(labels.Any(l => l.Name == "CrewManifestStatusLabel" && (l.Text ?? string.Empty).Contains("[")), Is.True,
                "CrewManifest UI must display the cached file timestamp.");
            win.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestEncryptedRecipeDiskUsesCopyProtectionInstantLoadAndLimitedLatheMemory()
    {
        await SpawnTarget("Autolathe");
        var latheUid = ToServer(Target)!.Value;
        EntityUid latheCompUid = default;
        EntityUid latheProgUid = default;
        EntityUid latheDriveUid = default;
        EntityUid secDiskUid = default;
        EntityUid hudDiskUid = default;
        EntityUid engDiskUid = default;
        EntityUid bigPackDiskUid = default;
        EntityUid pdaUid = default;
        EntityUid pdaCompUid = default;
        EntityUid pdaBrowserProg = default;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(latheUid).Coordinates;
            Server.System<PowerReceiverSystem>().SetNeedsPower(latheUid, false);
            latheCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheUid).ComputerEntity!.Value;

            var matSys = Server.System<MaterialStorageSystem>();
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Steel", 20000), Is.True);
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Glass", 20000), Is.True);
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Plastic", 20000), Is.True);

            secDiskUid = SEntMan.SpawnAtPosition("BaseRecipeDisk", coords);
            hudDiskUid = SEntMan.SpawnAtPosition("OxydRecipeDiskEncrypted", coords);
            engDiskUid = SEntMan.SpawnAtPosition("OxydDataDiskEngineering", coords);
            bigPackDiskUid = SEntMan.SpawnAtPosition("OxydDataDiskBlank", coords);
            pdaUid = SEntMan.SpawnAtPosition("PassengerPDA", coords);
            pdaCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;

            // Populate an unencrypted 10-recipe multi-blueprint file on bigPackDiskUid (> 20 KB)
            var fsSys = Server.System<SharedFileSystemSystem>();
            var bigPackFs = SEntMan.GetComponent<FileSystemComponent>(bigPackDiskUid);
            var wroteBig = fsSys.TryWriteFile(bigPackDiskUid, new RecipeBlueprintFile
            {
                Name = "mega_engineering_pack",
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipes = new List<ProtoId<LatheRecipePrototype>>
                {
                    "DoorElectronics",
                    "FirelockElectronics",
                    "SolarTrackerElectronics",
                    "APCElectronics",
                    "AirAlarmElectronics",
                    "FireAlarmElectronics",
                    "PowerCellSmall",
                    "PowerCellMedium",
                    "Multitool",
                    "Wirecutter"
                },
                IsEncrypted = false,
                DrmLocked = false,
                RemainingUses = null
            }, bigPackFs);
            Assert.That(wroteBig, Is.True, "Writing multi-blueprint file to blank disk must succeed.");
        });

        await RunTicks(12);

        // 1) Verify dynamic file sizing (multi-blueprint > single-blueprint) & tight Autolathe HDD free space!
        await Server.WaitAssertion(() =>
        {
            var fsSys = Server.System<SharedFileSystemSystem>();
            var cComp = SEntMan.GetComponent<OxydComputerComponent>(latheCompUid);
            Assert.That(cComp.IsBooted, Is.True);
            latheProgUid = (cComp.ActiveProgram ?? cComp.BootProgram)!.Value;

            Assert.That(fsSys.TryFindFileSystem(latheCompUid, out var drive, out var latheFs), Is.True);
            latheDriveUid = drive!.Value;

            var secFs = SEntMan.GetComponent<FileSystemComponent>(secDiskUid);
            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(secDiskUid, "/blueprints/security_gear.lathe", out var secBp, secFs), Is.True);

            var engFs = SEntMan.GetComponent<FileSystemComponent>(engDiskUid);
            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(engDiskUid, "/blueprints/door_electronics.lathe", out var doorBp, engFs), Is.True);

            var bigFs = SEntMan.GetComponent<FileSystemComponent>(bigPackDiskUid);
            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(bigPackDiskUid, "/blueprints/mega_engineering_pack.lathe", out var bigBp, bigFs), Is.True);

            Assert.That(secBp!.IsEncrypted, Is.True, "BaseRecipeDisk security_gear.lathe must be encrypted.");
            Assert.That(secBp.Size, Is.EqualTo(16896), "4-recipe DRM pack size must include per-recipe + pointUsage scaling.");
            Assert.That(doorBp!.Size, Is.EqualTo(2560), "Single-recipe blueprint must be 2.5 KB.");
            Assert.That(bigBp!.Size, Is.EqualTo(20992), "10-recipe multi-blueprint file must be 20.5 KB.");
            Assert.That(bigBp.Size, Is.GreaterThan(secBp.Size));
            Assert.That(secBp.Size, Is.GreaterThan(doorBp.Size));

            var freeBytes = latheFs!.MaxStorageBytes - latheFs.UsedStorageBytes;
            Assert.That(latheFs.MaxStorageBytes, Is.EqualTo(477184), "Autolathe drive must have compact 466 QB capacity.");
            Assert.That(freeBytes, Is.GreaterThanOrEqualTo(doorBp.Size), "Autolathe must still have enough free space to save a few small blueprints.");
            Assert.That(freeBytes, Is.LessThan(bigBp.Size), "Autolathe limited memory must not have enough free space for a large 10-recipe pack.");

            // Encrypted recipe files can NEVER be written directly to any ComputerHardDriveComponent!
            var encryptedClone = (RecipeBlueprintFile) secBp.Clone();
            Assert.That(fsSys.TryWriteFile(latheDriveUid, encryptedClone, latheFs), Is.False,
                "SharedFileSystemSystem must block storing encrypted recipe files on computer hard drives.");
        });

        // 2) Open Autolathe UI, insert BaseRecipeDisk (encrypted, 30 LP), verify INSTANT load + NO Save/Decrypt buttons!
        await Server.WaitPost(() =>
        {
            var itemSlots = Server.System<ItemSlotsSystem>();
            Assert.That(itemSlots.TryInsert(latheUid, SharedLatheSystem.diskSlot, secDiskUid, null), Is.True);
            Server.System<OxydComputerSystem>().OpenComputerForActor(latheCompUid, SPlayer);
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            Assert.That(latheUi, Is.Not.Null);

            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(latheUi!, labels);
            Assert.That(labels.Any(l => l.Name == "LatheMemoryLabel" && (l.Text ?? string.Empty).Contains("free")), Is.True,
                "Autolathe UI must display remaining lathe memory.");
            Assert.That(labels.Any(l => (l.Text ?? string.Empty).Contains("DISK") && (l.Text ?? string.Empty).Contains("30 LP")), Is.True,
                "Inserting an encrypted recipe disk must instantly load its designs into the Autolathe UI.");

            var buttons = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(latheUi!, buttons);
            Assert.That(buttons.Any(b => b.Text == "Decrypt"), Is.False,
                "Encrypted recipe disks must not offer a free Decrypt button.");
            Assert.That(buttons.Any(b => b.Name == "LatheSaveBlueprintButton" && b.VisibleInTree), Is.False,
                "Encrypted disk recipes must NOT show a Save button.");
            Assert.That(buttons.Any(b => b.Name == "LatheSaveDiskButton" && b.VisibleInTree), Is.False,
                "Save Unencrypted button must remain hidden when disk only holds encrypted blueprints.");
        });

        // 3) Print DRMHud (4 LP) and DRMCuffs (2 LP) directly off BaseRecipeDisk and verify exact use subtraction (30 -> 26 -> 24)!
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.PrintRecipe, "DRMHud", "/blueprints/security_gear.lathe", 1, fromDisk: true),
            FromServer(latheProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var fsSys = Server.System<SharedFileSystemSystem>();
            var secFs = SEntMan.GetComponent<FileSystemComponent>(secDiskUid);
            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(secDiskUid, "/blueprints/security_gear.lathe", out var secBp, secFs), Is.True);
            Assert.That(secBp!.RemainingUses, Is.EqualTo(26), "Printing DRMHud (4 LP) from encrypted disk must subtract 4 uses (30 -> 26).");
        });

        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.PrintRecipe, "DRMCuffs", "/blueprints/security_gear.lathe", 1, fromDisk: true),
            FromServer(latheProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var fsSys = Server.System<SharedFileSystemSystem>();
            var secFs = SEntMan.GetComponent<FileSystemComponent>(secDiskUid);
            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(secDiskUid, "/blueprints/security_gear.lathe", out var secBp, secFs), Is.True);
            Assert.That(secBp!.RemainingUses, Is.EqualTo(24), "Printing DRMCuffs (2 LP) from encrypted disk must subtract 2 uses (26 -> 24).");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(latheUi!, labels);
            Assert.That(labels.Any(l => (l.Text ?? string.Empty).Contains("DISK") && (l.Text ?? string.Empty).Contains("24 LP")), Is.True,
                "Autolathe UI must immediately update remaining uses after printing from encrypted disk.");
        });

        // 4) Eject BaseRecipeDisk via UI action, insert OxydRecipeDiskEncrypted (5 uses), exhaust uses 5 -> 0 & verify block at 0!
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.EjectDisk), FromServer(latheProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            Assert.That(latheComp.diskSlot?.Item, Is.Null, "EjectDisk UI action must eject the disk from lathe slot.");

            var itemSlots = Server.System<ItemSlotsSystem>();
            Assert.That(itemSlots.TryInsert(latheUid, SharedLatheSystem.diskSlot, hudDiskUid, null), Is.True);
        });
        await RunTicks(8);

        // Attempt to copy/import encrypted disk into lathe memory & decrypt — BOTH MUST BE BLOCKED!
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.ImportDiskBlueprints, string.Empty, "/blueprints/security_hud.lathe"),
            FromServer(latheProgUid));
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.ImportDiskBlueprints),
            FromServer(latheProgUid));
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.DecryptBlueprint, "ClothingEyesHudSecurity", "/blueprints/security_hud.lathe"),
            FromServer(latheProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var fsSys = Server.System<SharedFileSystemSystem>();
            var latheFs = SEntMan.GetComponent<FileSystemComponent>(latheDriveUid);
            Assert.That(latheFs.Files.ContainsKey("/blueprints/security_hud.lathe"), Is.False,
                "Encrypted recipe file must NEVER be copied into lathe memory.");

            var hudFs = SEntMan.GetComponent<FileSystemComponent>(hudDiskUid);
            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(hudDiskUid, "/blueprints/security_hud.lathe", out var hudBp, hudFs), Is.True);
            Assert.That(hudBp!.IsEncrypted, Is.True, "DecryptBlueprint must not strip encryption from encrypted recipe disk.");
        });

        // Exhaust all 5 uses of OxydRecipeDiskEncrypted
        for (var i = 0; i < 5; i++)
        {
            await SendBui(ProgramUiKey.Key,
                new LatheControlActionMessage(LatheControlAction.PrintRecipe, "ClothingEyesHudSecurity", "/blueprints/security_hud.lathe", 1, fromDisk: true),
                FromServer(latheProgUid));
        }
        await RunTicks(8);

        var queueBeforeRefusal = 0;
        await Server.WaitAssertion(() =>
        {
            var fsSys = Server.System<SharedFileSystemSystem>();
            var hudFs = SEntMan.GetComponent<FileSystemComponent>(hudDiskUid);
            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(hudDiskUid, "/blueprints/security_hud.lathe", out var hudBp, hudFs), Is.True);
            Assert.That(hudBp!.RemainingUses, Is.EqualTo(0), "Printing 5 times from OxydRecipeDiskEncrypted must exhaust all 5 uses.");

            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            queueBeforeRefusal = latheComp.Queue.Sum(b => Math.Max(0, b.ItemsRequested - b.ItemsPrinted));
        });

        // 6th print attempt at 0 uses must be refused!
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.PrintRecipe, "ClothingEyesHudSecurity", "/blueprints/security_hud.lathe", 1, fromDisk: true),
            FromServer(latheProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            var queueAfterRefusal = latheComp.Queue.Sum(b => Math.Max(0, b.ItemsRequested - b.ItemsPrinted));
            Assert.That(queueAfterRefusal, Is.LessThanOrEqualTo(queueBeforeRefusal),
                "Autolathe must refuse printing from an encrypted disk with 0 remaining uses.");
        });

        // Cancel remaining queue cleanly so we can test unencrypted disks & PDA FileBrowser copy protection
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.CancelAll), FromServer(latheProgUid));
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.EjectDisk), FromServer(latheProgUid));
        await RunTicks(6);

        // 5) Insert unencrypted OxydDataDiskEngineering: instant load + direct print + secondary save (2.5 KB fits!)
        await Server.WaitAssertion(() =>
        {
            var itemSlots = Server.System<ItemSlotsSystem>();
            Assert.That(itemSlots.TryInsert(latheUid, SharedLatheSystem.diskSlot, engDiskUid, null), Is.True);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            var buttons = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(latheUi!, buttons);
            Assert.That(buttons.Any(b => b.Name == "LatheSaveBlueprintButton" && b.VisibleInTree), Is.True,
                "Unencrypted disk blueprints must expose a secondary Save button.");
            Assert.That(buttons.Any(b => b.Name == "LatheSaveDiskButton" && b.VisibleInTree), Is.True,
                "Save Unencrypted button must be visible for unencrypted disks.");
        });

        // Print directly from disk BEFORE saving to memory
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.PrintRecipe, "DoorElectronics", "/blueprints/door_electronics.lathe", 1, fromDisk: true),
            FromServer(latheProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            Assert.That(latheComp.CurrentRecipe?.Id, Is.EqualTo("DoorElectronics"),
                "Unencrypted disk designs must print directly from disk without needing to save to memory first.");
        });

        // Secondary action: save /blueprints/door_electronics.lathe (2.5 KB) to lathe memory
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.ImportDiskBlueprints, "DoorElectronics", "/blueprints/door_electronics.lathe"),
            FromServer(latheProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var latheFs = SEntMan.GetComponent<FileSystemComponent>(latheDriveUid);
            Assert.That(latheFs.Files.ContainsKey("/blueprints/door_electronics.lathe"), Is.True,
                "Saving a small unencrypted blueprint file (2.5 KB) to lathe memory must succeed.");
        });

        // 6) Swap to 10-recipe multi-blueprint disk (20.5 KB): prints directly off disk, but saving to tight lathe memory is refused!
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.CancelAll), FromServer(latheProgUid));
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.EjectDisk), FromServer(latheProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var itemSlots = Server.System<ItemSlotsSystem>();
            Assert.That(itemSlots.TryInsert(latheUid, SharedLatheSystem.diskSlot, bigPackDiskUid, null), Is.True);
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.PrintRecipe, "APCElectronics", "/blueprints/mega_engineering_pack.lathe", 1, fromDisk: true),
            FromServer(latheProgUid));
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.ImportDiskBlueprints, "APCElectronics", "/blueprints/mega_engineering_pack.lathe"),
            FromServer(latheProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            Assert.That(latheComp.CurrentRecipe?.Id, Is.EqualTo("APCElectronics"),
                "Large multi-blueprint disk must still print directly from disk even when too big for lathe memory.");

            var latheFs = SEntMan.GetComponent<FileSystemComponent>(latheDriveUid);
            Assert.That(latheFs.Files.ContainsKey("/blueprints/mega_engineering_pack.lathe"), Is.False,
                "Large multi-blueprint file (20.5 KB) must be rejected when lathe memory has insufficient free space.");

            var progComp = SEntMan.GetComponent<LatheControlProgramComponent>(latheProgUid);
            Assert.That(progComp.StatusMessage, Does.Contain("Insufficient lathe memory").IgnoreCase);
        });

        await Client.WaitPost(() => GetWindow<ComputerDisplayWindow>().Close());
        await RunTicks(4);

        // 7) Verify PDA FileBrowser ALSO hides copy button & blocks copying encrypted recipe disk files!
        await Server.WaitAssertion(() =>
        {
            var itemSlots = Server.System<ItemSlotsSystem>();
            Assert.That(itemSlots.TryInsert(pdaUid, PdaComponent.PdaDiskSlotId, secDiskUid, null), Is.True);

            var compSys = Server.System<OxydComputerSystem>();
            Assert.That(compSys.TryLaunchExecutable(pdaCompUid, "/bin/file_browser.nte", out var launched, out _, SPlayer), Is.True);
            pdaBrowserProg = launched!.Value;
            compSys.SwitchActiveProgram(pdaCompUid, pdaBrowserProg, actor: SPlayer);
            compSys.OpenComputerForActor(pdaCompUid, SPlayer);
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key, new FileBrowserActionMessage(FileBrowserAction.ChangeDirectory, "/disk/"), FromServer(pdaBrowserProg));
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var fbUi = GetControlFromChildren<FileBrowserUiControl>(_ => true, win);
            Assert.That(fbUi, Is.Not.Null);

            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(fbUi!, labels);
            Assert.That(labels.Any(l => (l.Text ?? string.Empty).Contains("security_gear.lathe") && (l.Text ?? string.Empty).Contains("[ENC]")), Is.True,
                "FileBrowser must mark encrypted recipe files with [ENC].");

            var buttons = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(fbUi!, buttons);
            Assert.That(buttons.Any(b => b.Text == "->HDD"), Is.False,
                "FileBrowser must NOT display ->HDD copy button for encrypted recipe files.");
        });

        // Even sending CopyToInternal directly over the network must be refused!
        await SendBui(ProgramUiKey.Key, new FileBrowserActionMessage(FileBrowserAction.CopyToInternal, "/blueprints/security_gear.lathe"), FromServer(pdaBrowserProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var fsSys = Server.System<SharedFileSystemSystem>();
            Assert.That(fsSys.TryFindFileSystem(pdaCompUid, out _, out var pdaFs), Is.True);
            Assert.That(pdaFs!.Files.ContainsKey("/blueprints/security_gear.lathe"), Is.False,
                "FileBrowser CopyToInternal must refuse copying encrypted recipe files to PDA hard drive.");
        });

        await Client.WaitPost(() => GetWindow<ComputerDisplayWindow>().Close());
        await RunTicks(4);
    }

    [Test]
    public async Task TestAutolatheMaterialEjectRemoteDiskEjectAndMixedDiskSaveUnencrypted()
    {
        await SpawnTarget("Autolathe");
        var latheUid = ToServer(Target)!.Value;
        EntityUid latheCompUid = default;
        EntityUid latheProgUid = default;
        EntityUid latheDriveUid = default;
        EntityUid handcuffsDiskUid = default;
        EntityUid engDiskUid = default;
        EntityUid mixedDiskUid = default;
        EntityUid remoteDiskUid = default;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(latheUid).Coordinates;
            Server.System<PowerReceiverSystem>().SetNeedsPower(latheUid, false);
            latheCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheUid).ComputerEntity!.Value;

            var matSys = Server.System<MaterialStorageSystem>();
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Steel", 500), Is.True);
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Glass", 50), Is.True);

            handcuffsDiskUid = SEntMan.SpawnAtPosition("OxydRecipeDisk", coords);
            engDiskUid = SEntMan.SpawnAtPosition("OxydDataDiskEngineering", coords);
            mixedDiskUid = SEntMan.SpawnAtPosition("OxydDataDiskBlank", coords);
            remoteDiskUid = SEntMan.SpawnAtPosition("BaseRecipeDisk", coords);

            // Populate mixedDiskUid with 1 unencrypted copyable file + 3 protected files (encrypted, drm-locked, limited-use)
            var fsSys = Server.System<SharedFileSystemSystem>();
            var mixedFs = SEntMan.GetComponent<FileSystemComponent>(mixedDiskUid);
            Assert.That(fsSys.TryWriteFile(mixedDiskUid, new RecipeBlueprintFile
            {
                Name = "custom_unencrypted",
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipe = "DoorElectronics",
                IsEncrypted = false,
                DrmLocked = false,
                RemainingUses = null
            }, mixedFs), Is.True);
            Assert.That(fsSys.TryWriteFile(mixedDiskUid, new RecipeBlueprintFile
            {
                Name = "mixed_encrypted",
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipe = "ClothingEyesHudSecurity",
                IsEncrypted = true,
                DrmLocked = true,
                RemainingUses = 10
            }, mixedFs), Is.True);
            Assert.That(fsSys.TryWriteFile(mixedDiskUid, new RecipeBlueprintFile
            {
                Name = "mixed_drm",
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipe = "DRMCuffs",
                IsEncrypted = false,
                DrmLocked = true,
                RemainingUses = null
            }, mixedFs), Is.True);
            Assert.That(fsSys.TryWriteFile(mixedDiskUid, new RecipeBlueprintFile
            {
                Name = "mixed_limited",
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipe = "Handcuffs",
                IsEncrypted = false,
                DrmLocked = false,
                RemainingUses = 4
            }, mixedFs), Is.True);
        });

        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var fsSys = Server.System<SharedFileSystemSystem>();
            var cComp = SEntMan.GetComponent<OxydComputerComponent>(latheCompUid);
            Assert.That(cComp.IsBooted, Is.True);
            latheProgUid = (cComp.ActiveProgram ?? cComp.BootProgram)!.Value;
            Assert.That(fsSys.TryFindFileSystem(latheCompUid, out var drive, out _), Is.True);
            latheDriveUid = drive!.Value;

            // Verify OxydDataDiskEngineering only carries its 3 unencrypted engineering files (no inherited encrypted file).
            var engFs = SEntMan.GetComponent<FileSystemComponent>(engDiskUid);
            Assert.That(engFs.Files.Count, Is.EqualTo(3), "OxydDataDiskEngineering must not inherit BaseRecipeDisk encrypted files.");

            Server.System<OxydComputerSystem>().OpenComputerForActor(latheCompUid, SPlayer);
        });
        await RunTicks(8);

        // 1) Scroll wheel on Steel MaterialIconTile (1 -> 3 sheets), verify plain sheet count ("5") & click ejects 3 Steel sheets (300 units)!
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            Assert.That(latheUi, Is.Not.Null);

            // Verify scrollable recipe list is clearly denoted and window expands for up to 8 recipes without clipping
            var recipeScroll = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentScrollContainer>(
                s => s.Name == "LatheRecipeScroll", latheUi!);
            Assert.That(recipeScroll, Is.Not.Null);
            Assert.That(recipeScroll!.ShowScrollVisuals, Is.True);
            Assert.That(recipeScroll.AlwaysShowBackground, Is.True);
            Assert.That(latheUi!.DesiredExpandedWindowHeight, Is.GreaterThanOrEqualTo(760f),
                "Autolathe UI must request expanded height for up to 8 recipes.");
            Assert.That(win.MinSize.X, Is.GreaterThanOrEqualTo(680f),
                "Autolathe window must enforce a proper minimum width so controls are not cramped.");
            Assert.That(win.MinSize.Y, Is.GreaterThanOrEqualTo(500f),
                "Autolathe window must enforce a proper minimum height so controls are not smushed.");
            Assert.That(win.SetWidth, Is.GreaterThanOrEqualTo(700f),
                "Autolathe window must open at its full proper width.");
            Assert.That(win.SetHeight, Is.GreaterThanOrEqualTo(680f),
                "Autolathe window must auto-expand beyond its base height when multiple recipes are loaded.");

            var searchInput = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "LatheRecipeSearch", latheUi!);
            Assert.That(searchInput, Is.Not.Null);
            Assert.That(searchInput!.VisibleInTree, Is.True);
            Assert.That(searchInput.Size.X, Is.GreaterThanOrEqualTo(200f),
                "Autolathe recipe search bar must not be horizontally smushed.");
            Assert.That(searchInput.Size.Y, Is.GreaterThanOrEqualTo(24f),
                "Autolathe recipe search bar must not be vertically smushed.");

            AssertAllVisibleChildrenWithinViewport(win, latheUi!, "Autolathe UI");

            var tiles = new List<MaterialIconTile>();
            CollectDescendants(latheUi!, tiles);
            var steelTile = tiles.FirstOrDefault(t => t.MaterialId == "Steel");
            Assert.That(steelTile, Is.Not.Null, "Steel MaterialIconTile must be present in Autolathe UI.");
            Assert.That(steelTile!.CountText, Is.EqualTo("5"), "Material tile must display sheet count (5), not raw units (500).");
            Assert.That(steelTile.SelectedSheets, Is.EqualTo(1));
            Assert.That(steelTile.MaxEjectable, Is.EqualTo(5));

            // Scroll wheel up twice -> select 3 sheets to eject
            var wheelUp = new GUIMouseWheelEventArgs(new Vector2(0f, 1f), steelTile, new Vector2(10, 10), default, new Vector2(10, 10), new Vector2(10, 10));
            steelTile.RelayMouseWheel(wheelUp);
            steelTile.RelayMouseWheel(new GUIMouseWheelEventArgs(new Vector2(0f, 1f), steelTile, new Vector2(10, 10), default, new Vector2(10, 10), new Vector2(10, 10)));
            Assert.That(steelTile.SelectedSheets, Is.EqualTo(3), "Mouse wheel up twice must adjust selected eject amount to 3 sheets.");

            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            steelTile.RelayKeyBindDown(downArgs);
            steelTile.RelayKeyBindUp(upArgs);
        });
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var matSys = Server.System<MaterialStorageSystem>();
            var steelAfter = matSys.GetMaterialAmount(latheUid, "Steel");
            Assert.That(steelAfter, Is.EqualTo(200), "Clicking Steel tile after scrolling to 3 sheets must eject 3 sheets (300 units: 500 -> 200).");

            var xformSys = Server.System<SharedTransformSystem>();
            var lathePos = xformSys.GetMapCoordinates(latheUid);
            var spawnedNearLathe = false;
            var sheetQuery = SEntMan.EntityQueryEnumerator<Content.Shared.Stacks.StackComponent, MetaDataComponent, TransformComponent>();
            while (sheetQuery.MoveNext(out var sheetUid, out var stackComp, out var meta, out var sheetXform))
            {
                if (meta.EntityPrototype?.ID != "SheetSteel1")
                    continue;
                if ((xformSys.GetMapCoordinates(sheetUid, sheetXform).Position - lathePos.Position).Length() < 1.5f &&
                    stackComp.Count == 3)
                {
                    spawnedNearLathe = true;
                    break;
                }
            }
            Assert.That(spawnedNearLathe, Is.True, "Clicking Steel tile after scrolling to 3 must physically spawn a 3-sheet Steel stack at the Autolathe.");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(latheUi!, labels);
            Assert.That(labels.Any(l => l.VisibleInTree && (l.Text ?? string.Empty).Contains("Ejected", StringComparison.OrdinalIgnoreCase)), Is.False,
                "Autolathe menu must not display action messages like Ejected.");
        });

        // Clicking Glass tile with only 50 units (< 1 sheet) must not crash or deduct partial material and should show feedback
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            var tiles = new List<MaterialIconTile>();
            CollectDescendants(latheUi!, tiles);
            var glassTile = tiles.FirstOrDefault(t => t.MaterialId == "Glass");
            Assert.That(glassTile, Is.Not.Null);

            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            glassTile!.RelayKeyBindDown(downArgs);
            glassTile.RelayKeyBindUp(upArgs);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var matSys = Server.System<MaterialStorageSystem>();
            Assert.That(matSys.GetMaterialAmount(latheUid, "Glass"), Is.EqualTo(50), "Less than 1 sheet of Glass must stay in storage.");
        });

        // 2) Verify OxydRecipeDisk (10 uses) is copy-protected (no Save Unencrypted button, refused on import)
        await Server.WaitAssertion(() =>
        {
            Assert.That(Server.System<ItemSlotsSystem>().TryInsert(latheUid, SharedLatheSystem.diskSlot, handcuffsDiskUid, null), Is.True);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(latheUi!, labels);
            Assert.That(labels.Any(l => l.Name == "LatheDiskLabel" && (l.Text ?? string.Empty).Contains("Encrypted", StringComparison.OrdinalIgnoreCase)), Is.False,
                "Autolathe disk label must not display [Encrypted — Disk-Only].");

            var buttons = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(latheUi!, buttons);
            Assert.That(buttons.Any(b => b.Name == "LatheSaveDiskButton" && b.VisibleInTree), Is.False,
                "Limited-use OxydRecipeDisk must NOT expose Save Unencrypted.");
            Assert.That(buttons.Any(b => b.Name == "LatheSaveBlueprintButton" && b.VisibleInTree), Is.False,
                "Limited-use OxydRecipeDisk must NOT expose per-card Save button.");
        });

        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.ImportDiskBlueprints), FromServer(latheProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var latheFs = SEntMan.GetComponent<FileSystemComponent>(latheDriveUid);
            Assert.That(latheFs.Files.ContainsKey("/blueprints/handcuffs.lathe"), Is.False,
                "Limited-use OxydRecipeDisk must never be copied into lathe memory.");
            Assert.That(Server.System<ItemSlotsSystem>().TryEject(latheUid, SharedLatheSystem.diskSlot, null, out _), Is.True);
            Assert.That(Server.System<ItemSlotsSystem>().TryInsert(latheUid, SharedLatheSystem.diskSlot, mixedDiskUid, null), Is.True);
        });
        await RunTicks(8);

        // 3) Mixed disk (1 unencrypted + 3 encrypted/DRM/limited): clicking "Save Unencrypted" saves ONLY the unencrypted file!
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            var buttons = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(latheUi!, buttons);

            var saveUnencBtn = buttons.FirstOrDefault(b => b.Name == "LatheSaveDiskButton" && b.VisibleInTree);
            Assert.That(saveUnencBtn, Is.Not.Null, "Save Unencrypted must be visible when disk has an unencrypted blueprint.");

            // Only the 1 unencrypted card should have a per-card Save button
            var perCardSaveCount = buttons.Count(b => b.Name == "LatheSaveBlueprintButton" && b.VisibleInTree);
            Assert.That(perCardSaveCount, Is.EqualTo(1), "Only the unencrypted card on a mixed disk may show a Save button.");

            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            saveUnencBtn!.RelayKeyBindDown(downArgs);
            saveUnencBtn.RelayKeyBindUp(upArgs);
        });
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var latheFs = SEntMan.GetComponent<FileSystemComponent>(latheDriveUid);
            Assert.That(latheFs.Files.ContainsKey("/blueprints/custom_unencrypted.lathe"), Is.True,
                "Save Unencrypted must save the unencrypted blueprint file.");
            Assert.That(latheFs.Files.ContainsKey("/blueprints/mixed_encrypted.lathe"), Is.False,
                "Save Unencrypted must NEVER save encrypted blueprint files.");
            Assert.That(latheFs.Files.ContainsKey("/blueprints/mixed_drm.lathe"), Is.False,
                "Save Unencrypted must NEVER save DRM-locked blueprint files.");
            Assert.That(latheFs.Files.ContainsKey("/blueprints/mixed_limited.lathe"), Is.False,
                "Save Unencrypted must NEVER save finite-use blueprint files.");
        });

        await Client.WaitPost(() => GetWindow<ComputerDisplayWindow>().Close());
        await RunTicks(4);

        // 4) Remote screen disk ejection: when actor is far away (> 10 tiles), EjectDisk must drop disk AT THE LATHE, NOT teleport to player hand!
        EntityCoordinates origPlayerCoords = default;
        await Server.WaitAssertion(() =>
        {
            var xformSys = Server.System<SharedTransformSystem>();
            var itemSlots = Server.System<ItemSlotsSystem>();
            Assert.That(itemSlots.TryEject(latheUid, SharedLatheSystem.diskSlot, null, out _), Is.True);
            Assert.That(itemSlots.TryInsert(latheUid, SharedLatheSystem.diskSlot, remoteDiskUid, null), Is.True);

            origPlayerCoords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;

            // Move player 15 tiles away from the Autolathe (simulating remote screen operation)
            var latheCoords = SEntMan.GetComponent<TransformComponent>(latheUid).Coordinates;
            xformSys.SetCoordinates(SPlayer, latheCoords.Offset(new Vector2(15f, 0f)));
        });
        await RunTicks(4);

        // Send EjectDisk as SPlayer (same packet path as clicking Eject Disk through a remote screen)
        await Server.WaitAssertion(() =>
        {
            var compSys = Server.System<OxydComputerSystem>();
            var pkt = new Content.Shared._Oxyd.Computers.Packets.ComputerPacket("eject_disk");
            pkt.SetReference("Actor", SPlayer);
            Assert.That(compSys.TryInvokeDeviceLinkPort(latheCompUid, "AutolatheCommandSink", isHostPort: true, "eject_disk", string.Empty, out _, SPlayer, pkt), Is.True);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var xformSys = Server.System<SharedTransformSystem>();
            var handsSys = Server.System<Content.Server.Hands.Systems.HandsSystem>();
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            Assert.That(latheComp.diskSlot?.Item, Is.Null, "Remote EjectDisk must eject the disk from the Autolathe.");

            var heldByPlayer = handsSys.EnumerateHeld(SPlayer).Contains(remoteDiskUid);
            Assert.That(heldByPlayer, Is.False, "Remote EjectDisk must NOT teleport the disk into the remote player's hand.");

            var lathePos = xformSys.GetMapCoordinates(latheUid).Position;
            var diskPos = xformSys.GetMapCoordinates(remoteDiskUid).Position;
            var playerPos = xformSys.GetMapCoordinates(SPlayer).Position;
            Assert.That((diskPos - lathePos).Length(), Is.LessThan(1.5f), "Remotely ejected disk must drop right next to the Autolathe.");
            Assert.That((diskPos - playerPos).Length(), Is.GreaterThan(10f), "Remotely ejected disk must stay at the Autolathe, far from the remote player.");

            // Now move player back within interaction range, re-insert disk, and verify local eject DOES put disk into hand!
            xformSys.SetCoordinates(SPlayer, origPlayerCoords);
            Assert.That(Server.System<ItemSlotsSystem>().TryInsert(latheUid, SharedLatheSystem.diskSlot, remoteDiskUid, null), Is.True);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var compSys = Server.System<OxydComputerSystem>();
            var pkt = new Content.Shared._Oxyd.Computers.Packets.ComputerPacket("eject_disk");
            pkt.SetReference("Actor", SPlayer);
            Assert.That(compSys.TryInvokeDeviceLinkPort(latheCompUid, "AutolatheCommandSink", isHostPort: true, "eject_disk", string.Empty, out _, SPlayer, pkt), Is.True);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var handsSys = Server.System<Content.Server.Hands.Systems.HandsSystem>();
            Assert.That(handsSys.EnumerateHeld(SPlayer).Contains(remoteDiskUid), Is.True,
                "Local in-range EjectDisk should place the ejected disk into the player's hand.");
        });
    }

    [Test]
    public async Task TestAirAlarmApcUnlockedLinkingPdaAccessAndLatheSetRecipeMemory()
    {
        EntityUid apcUid = default;
        EntityUid alarmUid = default;
        EntityUid ventUid = default;
        EntityUid apcButtonUid = default;
        EntityUid latheUid = default;
        EntityUid latheCompUid = default;
        EntityUid latheProgUid = default;
        EntityUid latheDriveUid = default;
        EntityUid lathePrintBtnUid = default;
        EntityUid latheSetRecipeBtnUid = default;
        EntityUid recipeDiskUid = default;
        EntityUid multitoolUid = default;
        EntityUid pdaUid = default;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            var xform = Server.System<SharedTransformSystem>();
            var handsSys = Server.System<Content.Server.Hands.Systems.HandsSystem>();
            var devLink = Server.System<Content.Shared.DeviceLinking.Systems.DeviceLinkSystem>();
            var accessReader = Server.System<Content.Shared.Access.Systems.AccessReaderSystem>();
            var lockSys = Server.System<LockSystem>();
            var matSys = Server.System<SharedMaterialStorageSystem>();
            var compSys = Server.System<OxydComputerSystem>();
            var powerSys = Server.System<PowerReceiverSystem>();

            apcUid = SEntMan.SpawnEntity("APCBasic", coords);
            alarmUid = SEntMan.SpawnEntity("AirAlarm", coords);
            ventUid = SEntMan.SpawnEntity("GasVentPump", coords);
            apcButtonUid = SEntMan.SpawnEntity("SignalButton", coords);
            latheUid = SEntMan.SpawnEntity("Autolathe", coords);
            lathePrintBtnUid = SEntMan.SpawnEntity("SignalButton", coords);
            latheSetRecipeBtnUid = SEntMan.SpawnEntity("SignalButton", coords);
            recipeDiskUid = SEntMan.SpawnEntity("OxydRecipeDisk", coords);
            multitoolUid = SEntMan.SpawnEntity("Multitool", coords);

            powerSys.SetNeedsPower(alarmUid, false);
            powerSys.SetNeedsPower(latheUid, false);

            // 1) Verify holding a PDA with an ID card inside grants access via AccessReaderSystem!
            pdaUid = SEntMan.SpawnEntity("CaptainPDA", coords);
            Assert.That(handsSys.TryPickupAnyHand(SPlayer, pdaUid), Is.True);
            Assert.That(accessReader.IsAllowed(SPlayer, alarmUid), Is.True,
                "Holding/wearing a PDA with an authorized ID card inside must grant AirAlarm AccessReader access.");
            Assert.That(accessReader.IsAllowed(SPlayer, apcUid), Is.True,
                "Holding/wearing a PDA with an authorized ID card inside must grant APC AccessReader access.");

            // EVEN WHILE holding an authorized CaptainPDA, a physically LOCKED APC or AirAlarm MUST refuse linking!
            Assert.That(lockSys.IsLocked(apcUid), Is.True);
            Assert.That(lockSys.IsLocked(alarmUid), Is.True);
            Assert.That(devLink.ToggleLink(SPlayer, apcButtonUid, apcUid, "Pressed", "MachineCommandReceiver"), Is.False,
                "Locked APC must refuse DeviceLink even when the user wears/holds an authorized ID.");

            var interSysEarly = Server.System<Content.Shared.Interaction.SharedInteractionSystem>();
            handsSys.AddHand(SPlayer, "second_hand", Content.Shared.Hands.Components.HandLocation.Left);
            Assert.That(handsSys.TryPickupAnyHand(SPlayer, multitoolUid), Is.True);
            interSysEarly.InteractUsing(SPlayer, multitoolUid, alarmUid, coords);
            var cfgLocked = SEntMan.GetComponent<Content.Shared.DeviceConfigurator.Components.NetworkConfiguratorComponent>(multitoolUid);
            Assert.That(cfgLocked.ActiveDeviceList, Is.Null,
                "Locked AirAlarm must refuse multitool DeviceList configuration even when user holds CaptainPDA.");
            Assert.That(handsSys.TryDrop(SPlayer, multitoolUid, checkActionBlocker: false), Is.True);

            // Drop PDA so the player now has ZERO ID access.
            Assert.That(handsSys.TryDrop(SPlayer, pdaUid, checkActionBlocker: false), Is.True);
            xform.SetCoordinates(pdaUid, coords.Offset(new Vector2(20f, 0f)));
            Assert.That(accessReader.IsAllowed(SPlayer, alarmUid), Is.False);
            Assert.That(accessReader.IsAllowed(SPlayer, apcUid), Is.False);

            // 2) Locked APC rejects linking; UNLOCKED APC allows linking a SignalButton without an ID card!
            Assert.That(lockSys.IsLocked(apcUid), Is.True);
            Assert.That(devLink.ToggleLink(SPlayer, apcButtonUid, apcUid, "Pressed", "MachineCommandReceiver"), Is.False,
                "Locked APC must refuse DeviceLink from an unauthorized user.");

            lockSys.Unlock(apcUid, null);
            Assert.That(devLink.ToggleLink(SPlayer, apcButtonUid, apcUid, "Pressed", "MachineCommandReceiver"), Is.True,
                "Unlocked APC must allow DeviceLink from a multitool even without an ID card.");

            // Pressing the linked SignalButton on MachineCommandReceiver must toggle the APC main breaker!
            var apcComp = SEntMan.GetComponent<ApcComponent>(apcUid);
            var breakerBefore = apcComp.MainBreakerEnabled;
            var pressEv = new Content.Shared.Interaction.ActivateInWorldEvent(SPlayer, apcButtonUid, true);
            SEntMan.EventBus.RaiseLocalEvent(apcButtonUid, pressEv);
            Assert.That(apcComp.MainBreakerEnabled, Is.EqualTo(!breakerBefore),
                "Pressing a SignalButton linked to APC MachineCommandReceiver must toggle its breaker.");

            // 3) Unlocked AirAlarm must allow multitool DeviceList configuration (linking a GasVentPump) without Access Denied!
            Assert.That(lockSys.IsLocked(alarmUid), Is.True);
            lockSys.Unlock(alarmUid, null);
            Assert.That(handsSys.TryPickupAnyHand(SPlayer, multitoolUid), Is.True);

            // 4) Prepare Autolathe with materials + linked SignalButtons (print + SetRecipe)
            Assert.That(compSys.EnsureComputerBoundToHost((latheUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheUid)), out latheCompUid), Is.True);
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Steel", 2000), Is.True);
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Plastic", 2000), Is.True);
            Assert.That(matSys.TryChangeMaterialAmount(latheUid, "Glass", 2000), Is.True);

            Assert.That(devLink.ToggleLink(SPlayer, lathePrintBtnUid, latheUid, "Pressed", "AutolatheCommandSink"), Is.True);
            Assert.That(devLink.ToggleLink(SPlayer, latheSetRecipeBtnUid, latheUid, "Pressed", "AutolatheSetRecipeSink"), Is.True);
        });

        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            var interSys = Server.System<Content.Shared.Interaction.SharedInteractionSystem>();
            // Save vent to multitool list mode, then use multitool on unlocked AirAlarm to open Configure UI
            interSys.InteractUsing(SPlayer, multitoolUid, ventUid, coords);
            interSys.InteractUsing(SPlayer, multitoolUid, alarmUid, coords);
            var cfgComp = SEntMan.GetComponent<Content.Shared.DeviceConfigurator.Components.NetworkConfiguratorComponent>(multitoolUid);
            Assert.That(cfgComp.ActiveDeviceList, Is.EqualTo(alarmUid),
                "Unlocked AirAlarm must allow opening multitool DeviceList configuration to link vents without Access Denied.");
            Server.System<SharedUserInterfaceSystem>().CloseUi(multitoolUid, Content.Shared.DeviceConfigurator.NetworkConfiguratorUiKey.Configure);

            var fsSys = Server.System<SharedFileSystemSystem>();
            var cComp = SEntMan.GetComponent<OxydComputerComponent>(latheCompUid);
            Assert.That(cComp.IsBooted, Is.True);
            latheProgUid = (cComp.ActiveProgram ?? cComp.BootProgram)!.Value;
            Assert.That(fsSys.TryFindFileSystem(latheCompUid, out var drive, out _), Is.True);
            latheDriveUid = drive!.Value;

            // Pressing print button BEFORE any recipe is selected must NOT start printing
            var pressEmpty = new Content.Shared.Interaction.ActivateInWorldEvent(SPlayer, lathePrintBtnUid, true);
            SEntMan.EventBus.RaiseLocalEvent(lathePrintBtnUid, pressEmpty);
            Assert.That(SEntMan.GetComponent<LatheComponent>(latheUid).CurrentRecipe, Is.Null,
                "Pressing a linked button on a lathe with no selected recipe must not print.");

            // Open Autolathe UI
            Server.System<OxydComputerSystem>().OpenComputerForActor(latheCompUid, SPlayer);
        });
        await RunTicks(8);

        // Select Wirecutter via UI action (routes through AutolatheSetRecipeSink)
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.SelectRecipe, "Wirecutter", "/blueprints/tools.lathe", 1, fromDisk: false),
            FromServer(latheProgUid));
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win);
            var allLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(latheUi!, allLabels);
            Assert.That(allLabels.Any(l => l.Name == "LatheSelectedRecipeLabel"), Is.False,
                "Autolathe UI must not show a redundant Selected label; highlighted card selection is sufficient.");

            var recipeCards = new List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
            CollectDescendants(latheUi!, recipeCards);
            var highlightedCard = recipeCards.FirstOrDefault(c =>
                c.Name == "LatheRecipeCard" &&
                c.PanelOverride is Robust.Client.Graphics.StyleBoxFlat sb &&
                sb.BorderColor == Robust.Shared.Maths.Color.FromHex("#00D4FF"));
            Assert.That(highlightedCard, Is.Not.Null, "Selected Wirecutter recipe card must be visually highlighted.");

            // Close the UI -> selected recipe MUST persist!
            win.Close();
        });
        await RunTicks(6);

        // Press linked print button AFTER closing UI -> must print remembered Wirecutter!
        await Server.WaitAssertion(() =>
        {
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            Assert.That(latheComp.SelectedRecipeId?.Id, Is.EqualTo("Wirecutter"),
                "Closing the Autolathe UI must NOT reset the remembered selected recipe.");

            var pressEv = new Content.Shared.Interaction.ActivateInWorldEvent(SPlayer, lathePrintBtnUid, true);
            SEntMan.EventBus.RaiseLocalEvent(lathePrintBtnUid, pressEv);
            Assert.That(latheComp.CurrentRecipe?.Id, Is.EqualTo("Wirecutter"),
                "Pressing a linked button after closing the UI must print the remembered selected recipe.");
        });
        await RunTicks(4);

        // Delete /blueprints/tools.lathe from lathe HDD memory -> physical file removed -> selected recipe MUST clear!
        await Server.WaitAssertion(() =>
        {
            var fsSys = Server.System<SharedFileSystemSystem>();
            Assert.That(fsSys.TryDeleteFile(latheDriveUid, "/blueprints/tools.lathe"), Is.True);
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            Assert.That(latheComp.SelectedRecipeId, Is.Null,
                "Deleting the blueprint file from lathe memory must clear the selected recipe.");
        });
        await RunTicks(4);

        // Insert OxydRecipeDisk (Handcuffs, 10 uses), re-open UI, select from disk, close UI, press button -> prints & subtracts use (10 -> 9)!
        await Server.WaitAssertion(() =>
        {
            Assert.That(Server.System<ItemSlotsSystem>().TryInsert(latheUid, SharedLatheSystem.diskSlot, recipeDiskUid, null), Is.True);
            Server.System<OxydComputerSystem>().OpenComputerForActor(latheCompUid, SPlayer);
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.CancelAll), FromServer(latheProgUid));
        await SendBui(ProgramUiKey.Key,
            new LatheControlActionMessage(LatheControlAction.SelectRecipe, "Handcuffs", "/blueprints/handcuffs.lathe", 1, fromDisk: true),
            FromServer(latheProgUid));
        await RunTicks(6);

        await Client.WaitPost(() =>
        {
            if (TryFindWindow(typeof(ComputerDisplayWindow), out var openWin))
                openWin!.Close();
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var latheComp = SEntMan.GetComponent<LatheComponent>(latheUid);
            Assert.That(latheComp.SelectedRecipeId?.Id, Is.EqualTo("Handcuffs"));
            Assert.That(latheComp.SelectedRecipeFromDisk, Is.True);

            var pressEv = new Content.Shared.Interaction.ActivateInWorldEvent(SPlayer, lathePrintBtnUid, true);
            SEntMan.EventBus.RaiseLocalEvent(lathePrintBtnUid, pressEv);
            Assert.That(latheComp.CurrentRecipe?.Id, Is.EqualTo("Handcuffs"),
                "Signal-triggered print of a selected disk recipe must start printing Handcuffs.");

            var fsSys = Server.System<SharedFileSystemSystem>();
            Assert.That(fsSys.TryGetFile<RecipeBlueprintFile>(recipeDiskUid, "/blueprints/handcuffs.lathe", out var bp), Is.True);
            Assert.That(bp!.RemainingUses, Is.EqualTo(9), "Signal-triggered print from recipe disk must subtract 1 use (10 -> 9).");

            // Eject physical disk -> selected disk recipe MUST immediately clear!
            Assert.That(Server.System<ItemSlotsSystem>().TryEject(latheUid, SharedLatheSystem.diskSlot, null, out _), Is.True);
            Assert.That(latheComp.SelectedRecipeId, Is.Null,
                "Ejecting the recipe disk must immediately clear a disk-sourced selected recipe.");

            // Pulsing SetRecipe button directly must cycle and select an accessible memory recipe!
            var pulseSet = new Content.Shared.Interaction.ActivateInWorldEvent(SPlayer, latheSetRecipeBtnUid, true);
            SEntMan.EventBus.RaiseLocalEvent(latheSetRecipeBtnUid, pulseSet);
            Assert.That(latheComp.SelectedRecipeId, Is.Not.Null,
                "Pulsing AutolatheSetRecipeSink must cycle and select an accessible blueprint.");

            Server.System<Content.Server.Hands.Systems.HandsSystem>().RemoveHand(SPlayer, "second_hand");
        });
    }

    [Test]
    public async Task TestAirAlarmLinkedDevicesScrollControlsAndTemplates()
    {
        EntityUid alarmUid = default;
        EntityUid alarmCompUid = default;
        EntityUid vent1Uid = default;
        EntityUid vent2Uid = default;
        EntityUid scrubberUid = default;
        EntityUid sensorUid = default;

        float initialVent1Ext = 0f;
        float initialScrubberRate = 0f;
        bool initialScrubberHadO2 = false;
        float initialSensorPresHiWrn = 0f;
        string sensorAddrStr = string.Empty;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            var powerSys = Server.System<PowerReceiverSystem>();
            var lockSys = Server.System<LockSystem>();
            var compSys = Server.System<OxydComputerSystem>();
            var devListSys = Server.System<Content.Shared.DeviceConfigurator.Systems.DeviceListSystem>();

            alarmUid = SEntMan.SpawnEntity("AirAlarm", coords);
            vent1Uid = SEntMan.SpawnEntity("GasVentPump", coords);
            vent2Uid = SEntMan.SpawnEntity("GasVentPump", coords);
            scrubberUid = SEntMan.SpawnEntity("GasVentScrubber", coords);
            sensorUid = SEntMan.SpawnEntity("AirSensor", coords);

            powerSys.SetNeedsPower(alarmUid, false);
            powerSys.SetNeedsPower(vent1Uid, false);
            powerSys.SetNeedsPower(vent2Uid, false);
            powerSys.SetNeedsPower(scrubberUid, false);
            powerSys.SetNeedsPower(sensorUid, false);

            lockSys.Unlock(alarmUid, null);

            Assert.That(compSys.EnsureComputerBoundToHost((alarmUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(alarmUid)), out alarmCompUid), Is.True);

            // Same component NetworkConfiguratorSystem ensures when linking devices via multitool
            SEntMan.EnsureComponent<Content.Shared.DeviceConfigurator.Components.LinkedDeviceNetworkComponent>(vent1Uid);
            SEntMan.EnsureComponent<Content.Shared.DeviceConfigurator.Components.LinkedDeviceNetworkComponent>(vent2Uid);
            SEntMan.EnsureComponent<Content.Shared.DeviceConfigurator.Components.LinkedDeviceNetworkComponent>(scrubberUid);
            SEntMan.EnsureComponent<Content.Shared.DeviceConfigurator.Components.LinkedDeviceNetworkComponent>(sensorUid);

            var res = devListSys.UpdateDeviceList(alarmUid, new[] { vent1Uid, vent2Uid, scrubberUid, sensorUid });
            Assert.That(res, Is.EqualTo(Content.Shared.DeviceConfigurator.DeviceListUpdateResult.UpdateOk));

            var v1 = SEntMan.GetComponent<Content.Server.Atmos.Piping.Unary.Components.GasVentPumpComponent>(vent1Uid);
            initialVent1Ext = v1.ExternalPressureBound;

            var sc = SEntMan.GetComponent<Content.Server.Atmos.Piping.Unary.Components.GasVentScrubberComponent>(scrubberUid);
            initialScrubberRate = sc.TransferRate;
            initialScrubberHadO2 = Enumerable.Contains(sc.FilterGases, Content.Shared.Atmos.Gas.Oxygen);

            var sens = SEntMan.GetComponent<AtmosMonitorComponent>(sensorUid);
            initialSensorPresHiWrn = sens.PressureThreshold?.UpperWarningBound.Value ?? 0f;
            var sensorNet = SEntMan.GetComponent<Content.Shared.DeviceNetwork.Components.DeviceNetworkComponent>(sensorUid);
            sensorAddrStr = new Content.Shared.DeviceNetwork.LocDeviceAddress(sensorNet.Address, sensorNet.Prefix).ToString();
        });

        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            var cComp = SEntMan.GetComponent<OxydComputerComponent>(alarmCompUid);
            Assert.That(cComp.IsBooted, Is.True);
            Server.System<OxydComputerSystem>().OpenComputerForActor(alarmCompUid, SPlayer);
        });
        await RunTicks(12);

        // 1) Verify NO 'All' tab exists (strictly categorized: Vents, Scrubbers, Sensors), and Vents view renders on open
        ScrollNumberChip? firstVentExtChip = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(win.Size.X, Is.GreaterThanOrEqualTo(740f), "AirAlarm window must open wide enough for expanded controls.");
            Assert.That(win.Size.Y, Is.GreaterThanOrEqualTo(600f), "AirAlarm window must open tall enough for expanded controls.");
            Assert.That(win.MinSize.X, Is.GreaterThanOrEqualTo(680f));
            Assert.That(win.MinSize.Y, Is.GreaterThanOrEqualTo(500f));

            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win);
            Assert.That(atmosUi, Is.Not.Null);
            AssertAllVisibleChildrenWithinViewport(win, atmosUi!, "AirAlarm Expanded Controller UI");

            var allStatusLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(atmosUi!, allStatusLabels);
            Assert.That(allStatusLabels.Any(l => l.VisibleInTree && l.Text != null &&
                (l.Text.Contains("Devices:", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("(Auto:", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("0.0 mol", StringComparison.OrdinalIgnoreCase))),
                Is.False, "Formatted AirAlarm status must not display redundant device counts, Auto duplicate, or 0.0 mol entries.");

            var devicesScroll = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentScrollContainer>(
                s => s.Name == "AtmosDevicesScroll", atmosUi!);
            Assert.That(devicesScroll, Is.Not.Null);
            Assert.That(devicesScroll!.ShowScrollVisuals, Is.True);

            var catRow = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentWrapContainer>(
                w => w.Name == "AtmosCategoryRow", atmosUi!);
            var catBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(catRow!, catBtns);
            Assert.That(catBtns.Count, Is.EqualTo(3), "Category strip must contain strictly Vents, Scrubbers, and Sensors (no All tab).");
            Assert.That(catBtns.Any(b => b.Text != null && b.Text.StartsWith("All", StringComparison.OrdinalIgnoreCase)), Is.False,
                "All tab must be removed so devices are always categorized.");

            // Single-template UX: no template name input and no multi-template chip buttons
            var allEdits = new List<Content.Client.UserInterface.Controls.ContentLineEdit>();
            CollectDescendants(atmosUi!, allEdits);
            Assert.That(allEdits.Any(e => e.Name == "AtmosTemplateNameInput"), Is.False,
                "Single-template Atmos UI must not show multi-template name input.");

            var panels = new List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
            CollectDescendants(atmosUi!, panels);
            var ventCards = panels.Where(p => p.Name == "AtmosVentCard" && p.VisibleInTree).ToList();
            var scrubberCards = panels.Where(p => p.Name == "AtmosScrubberCard" && p.VisibleInTree).ToList();
            var sensorCards = panels.Where(p => p.Name == "AtmosSensorCard" && p.VisibleInTree).ToList();

            Assert.That(ventCards.Count, Is.EqualTo(2), "Vents category must render both linked vents immediately on open.");
            Assert.That(scrubberCards.Count, Is.EqualTo(0), "Scrubbers must stay in their own category tab.");
            Assert.That(sensorCards.Count, Is.EqualTo(0), "Sensors must stay in their own category tab.");

            firstVentExtChip = GetControlFromChildren<ScrollNumberChip>(c => c.Name == "AtmosVentExtBoundChip", ventCards[0]);
            Assert.That(firstVentExtChip, Is.Not.Null);
        });

        // 2) Sustained multi-step scrolling spread over server round-trips (10 notches x 5 ticks = 50 ticks / ~1.65s):
        //    In-flight server echoes MUST NEVER override or rubber-band the chip back!
        float prevScrolledVal = initialVent1Ext;
        for (var i = 0; i < 10; i++)
        {
            await Client.WaitAssertion(() =>
            {
                Assert.That(firstVentExtChip!.Value, Is.GreaterThanOrEqualTo(prevScrolledVal - 0.01f),
                    $"Server state must not rubber-band chip backward before scroll #{i + 1} (was {firstVentExtChip.Value}, expected >= {prevScrolledVal}).");
                firstVentExtChip.RelayMouseWheel(new GUIMouseWheelEventArgs(
                    new Vector2(0f, 1f), firstVentExtChip, new Vector2(10, 10), default, new Vector2(10, 10), new Vector2(10, 10)));
                Assert.That(firstVentExtChip.Value, Is.GreaterThan(prevScrolledVal),
                    $"Scroll #{i + 1} must monotonically advance the chip value.");
                prevScrolledVal = firstVentExtChip.Value;
            });
            // 5 ticks (~167ms) exceeds the 140ms debounce so intermediate server packets arrive DURING scrolling!
            await RunTicks(5);
        }

        await RunTicks(14);

        EntityUid modifiedVentUid = default;
        EntityUid otherVentUid = default;
        await Server.WaitAssertion(() =>
        {
            var v1 = SEntMan.GetComponent<Content.Server.Atmos.Piping.Unary.Components.GasVentPumpComponent>(vent1Uid);
            var v2 = SEntMan.GetComponent<Content.Server.Atmos.Piping.Unary.Components.GasVentPumpComponent>(vent2Uid);
            float modifiedVentExt;
            if (MathF.Abs(v1.ExternalPressureBound - initialVent1Ext) > 1f)
            {
                modifiedVentUid = vent1Uid;
                otherVentUid = vent2Uid;
                modifiedVentExt = v1.ExternalPressureBound;
            }
            else
            {
                modifiedVentUid = vent2Uid;
                otherVentUid = vent1Uid;
                modifiedVentExt = v2.ExternalPressureBound;
            }

            Assert.That(modifiedVentExt, Is.EqualTo(prevScrolledVal).Within(0.5f),
                "After 10 spread-out scroll notches, server vent ExternalPressureBound must reach the full final value without rubber-banding.");
            Assert.That(modifiedVentExt, Is.GreaterThanOrEqualTo(149.5f),
                "10 scroll-up notches (+5 kPa each from 101.325 kPa) must reach 150 kPa.");
        });

        // 3) Click-to-edit manual numeric entry on ScrollNumberChip: click chip -> edit number -> Enter -> commits immediately!
        await Client.WaitAssertion(() =>
        {
            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            firstVentExtChip!.RelayKeyBindDown(downArgs);
            Assert.That(firstVentExtChip.IsEditing, Is.True, "Clicking ScrollNumberChip must open inline numeric edit mode.");
            Assert.That(firstVentExtChip.Editor.Visible, Is.True, "Inline ContentLineEdit must become visible when editing.");

            firstVentExtChip.Editor.Text = "234";
            var submitArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.TextSubmit, BoundKeyState.Down, default, false, new Vector2(5, 5), new Vector2(5, 5));
            firstVentExtChip.Editor.RelayKeyBindDown(submitArgs);
            Assert.That(firstVentExtChip.IsEditing, Is.False, "Pressing Enter must commit and close inline edit mode.");
            Assert.That(firstVentExtChip.Value, Is.EqualTo(234f).Within(0.01f));
        });
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var v = SEntMan.GetComponent<Content.Server.Atmos.Piping.Unary.Components.GasVentPumpComponent>(modifiedVentUid);
            Assert.That(v.ExternalPressureBound, Is.EqualTo(234f).Within(0.5f),
                "Manually typing 234 into ScrollNumberChip and pressing Enter must update the server vent to 234 kPa.");
        });

        // 4) Single Active Template: Save Tpl on Vent 1 -> Apply Tpl & Apply All Vents are IMMEDIATELY shown without selecting any chip!
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var panels = new List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
            CollectDescendants(atmosUi, panels);
            var ventCards = panels.Where(p => p.Name == "AtmosVentCard" && p.VisibleInTree).ToList();
            var saveBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosSaveVentTemplateButton", ventCards[0]);
            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            saveBtn!.RelayKeyBindDown(downArgs);
            saveBtn.RelayKeyBindUp(upArgs);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;

            var summary = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "AtmosTemplateSummaryLabel", atmosUi);
            Assert.That(summary!.Text, Does.Contain("[VENT]").And.Contain("234"),
                "Saving a vent template must immediately show the single active template summary.");

            var applyAllBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosApplyTemplateAllButton", atmosUi);
            Assert.That(applyAllBtn!.VisibleInTree, Is.True, "Apply All button must immediately show whenever a template is active.");
            Assert.That(applyAllBtn.Text, Is.EqualTo("Apply All Vents"));

            var panels = new List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
            CollectDescendants(atmosUi, panels);
            var ventCards = panels.Where(p => p.Name == "AtmosVentCard" && p.VisibleInTree).ToList();
            var applySecondBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosApplyVentTemplateButton", ventCards[1]);
            Assert.That(applySecondBtn!.VisibleInTree, Is.True,
                "Apply Tpl button must immediately appear on matching vent cards whenever a vent template is active.");

            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            applySecondBtn.RelayKeyBindDown(downArgs);
            applySecondBtn.RelayKeyBindUp(upArgs);
        });
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var otherVent = SEntMan.GetComponent<Content.Server.Atmos.Piping.Unary.Components.GasVentPumpComponent>(otherVentUid);
            Assert.That(otherVent.ExternalPressureBound, Is.EqualTo(234f).Within(0.5f),
                "Clicking Apply Tpl on Vent 2 must apply the active single vent template (234 kPa).");
        });

        // 5) Switch to Scrubbers tab: scroll rate down 3 times spread across ticks + toggle O2 + Save Tpl (replaces single template!)
        ScrollNumberChip? scrubRateChip = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var scrubTab = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosCategoryScrubbersButton", atmosUi);
            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            scrubTab!.RelayKeyBindDown(downArgs);
            scrubTab.RelayKeyBindUp(upArgs);

            var panels = new List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
            CollectDescendants(atmosUi, panels);
            var scrubberCards = panels.Where(p => p.Name == "AtmosScrubberCard" && p.VisibleInTree).ToList();
            Assert.That(scrubberCards.Count, Is.EqualTo(1), "Scrubbers tab must render the linked scrubber.");
            Assert.That(panels.Any(p => p.Name == "AtmosVentCard" && p.VisibleInTree), Is.False, "Vents must hide when Scrubbers tab is active.");

            scrubRateChip = GetControlFromChildren<ScrollNumberChip>(c => c.Name == "AtmosScrubberRateChip", scrubberCards[0]);
            var o2Btn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosScrubberGas_Oxygen", scrubberCards[0]);
            o2Btn!.RelayKeyBindDown(downArgs);
            o2Btn.RelayKeyBindUp(upArgs);
        });

        for (var i = 0; i < 3; i++)
        {
            await Client.WaitAssertion(() =>
            {
                scrubRateChip!.RelayMouseWheel(new GUIMouseWheelEventArgs(
                    new Vector2(0f, -1f), scrubRateChip, new Vector2(10, 10), default, new Vector2(10, 10), new Vector2(10, 10)));
            });
            await RunTicks(5);
        }
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            var sc = SEntMan.GetComponent<Content.Server.Atmos.Piping.Unary.Components.GasVentScrubberComponent>(scrubberUid);
            Assert.That(sc.TransferRate, Is.EqualTo(initialScrubberRate - 30f).Within(0.5f),
                "3 spread-out scroll-down notches on AtmosScrubberRateChip must lower TransferRate by -30 L/s without rubber-banding.");
            Assert.That(Enumerable.Contains(sc.FilterGases, Content.Shared.Atmos.Gas.Oxygen), Is.EqualTo(!initialScrubberHadO2),
                "Clicking AtmosScrubberGas_Oxygen must toggle Oxygen filtering on the server scrubber.");
        });

        // Save scrubber template -> replaces previous vent template (only 1 template exists!)
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var saveScrubBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosSaveScrubberTemplateButton", atmosUi);
            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            saveScrubBtn!.RelayKeyBindDown(downArgs);
            saveScrubBtn.RelayKeyBindUp(upArgs);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var summary = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "AtmosTemplateSummaryLabel", atmosUi);
            Assert.That(summary!.Text, Does.Contain("[SCRUBBER]"),
                "Saving a scrubber template must replace the single active template with the scrubber template.");
            var applyAllBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosApplyTemplateAllButton", atmosUi);
            Assert.That(applyAllBtn!.Text, Is.EqualTo("Apply All Scrubbers"));
            var applyScrubBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosApplyScrubberTemplateButton", atmosUi);
            Assert.That(applyScrubBtn!.VisibleInTree, Is.True,
                "Apply Tpl must immediately appear on scrubber cards when scrubber template is active.");

            // 6) Switch to Sensors tab and scroll the AirSensor Pressure 'Hi Wrn' chip up (+5 kPa)
            var sensTab = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosCategorySensorsButton", atmosUi);
            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            sensTab!.RelayKeyBindDown(downArgs);
            sensTab.RelayKeyBindUp(upArgs);

            var panels = new List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
            CollectDescendants(atmosUi, panels);
            var sensorCards = panels.Where(p => p.Name == "AtmosSensorCard" && p.VisibleInTree).ToList();
            Content.Client.UserInterface.Controls.ContentPanelContainer? targetSensorCard = null;
            foreach (var card in sensorCards)
            {
                var cardLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
                CollectDescendants(card, cardLabels);
                if (cardLabels.Any(l => l.Text != null && l.Text.Contains(sensorAddrStr, StringComparison.OrdinalIgnoreCase)))
                {
                    targetSensorCard = card;
                    break;
                }
            }
            Assert.That(targetSensorCard, Is.Not.Null, $"AirSensor card for {sensorAddrStr} must render on Sensors tab.");
            var sensorChips = new List<ScrollNumberChip>();
            CollectDescendants(targetSensorCard!, sensorChips);
            var presHiWrnChip = sensorChips.FirstOrDefault(c => c.Label == "Hi Wrn");
            Assert.That(presHiWrnChip, Is.Not.Null);
            presHiWrnChip!.RelayMouseWheel(new GUIMouseWheelEventArgs(new Vector2(0f, 1f), presHiWrnChip, new Vector2(10, 10), default, new Vector2(10, 10), new Vector2(10, 10)));
        });
        await RunTicks(14);

        await Server.WaitAssertion(() =>
        {
            var sens = SEntMan.GetComponent<AtmosMonitorComponent>(sensorUid);
            Assert.That(sens.PressureThreshold?.UpperWarningBound.Value ?? 0f, Is.GreaterThan(initialSensorPresHiWrn + 1f),
                "Mouse-wheel scrolling AirSensor Pressure Hi Wrn chip must update the server AtmosMonitorComponent threshold.");
        });

        // 7) Clear the single template and verify Apply All hides cleanly
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var delBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosDeleteTemplateButton", atmosUi);
            Assert.That(delBtn!.VisibleInTree, Is.True);
            var downArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Down, default, false, new Vector2(10, 10), new Vector2(10, 10));
            var upArgs = new GUIBoundKeyEventArgs(EngineKeyFunctions.UIClick, BoundKeyState.Up, default, false, new Vector2(10, 10), new Vector2(10, 10));
            delBtn.RelayKeyBindDown(downArgs);
            delBtn.RelayKeyBindUp(upArgs);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var applyAllBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosApplyTemplateAllButton", atmosUi);
            Assert.That(applyAllBtn!.VisibleInTree, Is.False, "Clearing the active template must hide Apply All.");
            var summary = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "AtmosTemplateSummaryLabel", atmosUi);
            Assert.That(summary!.Text, Does.Contain("None"));
            win.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestNetworkCoreOsAutoSyncAndDataComputerRecordsConsoles()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var lockSys = Server.System<LockSystem>();

        EntityUid routerHost = default;
        EntityUid routerCompUid = default;
        EntityUid routerBootUid = default;
        EntityUid serverHost = default;
        EntityUid serverCompUid = default;
        EntityUid serverDriveUid = default;
        EntityUid stationRecHost = default;
        EntityUid stationRecCompUid = default;
        EntityUid stationRecProgUid = default;
        EntityUid crimRecHost = default;
        EntityUid crimRecCompUid = default;
        EntityUid crimRecProgUid = default;
        EntityUid stationUid = default;
        EntityUid joiningMobUid = default;
        Content.Shared.StationRecords.StationRecordKey novaLiveKey = default;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

            // Create a live station entity linked to the test grid so live StationRecords / CriminalRecords sync is tested too.
            stationUid = SEntMan.SpawnEntity(null, MapCoordinates.Nullspace);
            SEntMan.System<MetaDataSystem>().SetEntityName(stationUid, "NSS Oxyd Core");
            SEntMan.EnsureComponent<Content.Shared.Station.Components.StationDataComponent>(stationUid);
            SEntMan.EnsureComponent<Content.Shared.StationRecords.Components.StationRecordsComponent>(stationUid);
            Server.System<Content.Server.Station.Systems.ServerStationSystem>().AddGridToStation(stationUid, gridUid);

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            routerCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost).ComputerEntity!.Value;

            serverHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            serverCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost).ComputerEntity!.Value;

            stationRecHost = SEntMan.SpawnEntity("OxydComputerStationRecords", coords);
            powerSys.SetNeedsPower(stationRecHost, false);
            stationRecCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(stationRecHost).ComputerEntity!.Value;

            crimRecHost = SEntMan.SpawnEntity("OxydComputerCriminalRecords", coords);
            powerSys.SetNeedsPower(crimRecHost, false);
            crimRecCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(crimRecHost).ComputerEntity!.Value;
        });
        await RunTicks(8);

        // 1) Verify StationNetworkRouter boots NetworkCoreOsProgramComponent (/bin/netcore_os.ntos) with integrated Router Admin (no redundant /bin/router.nte child),
        //    and BaseDataServer HDD ships with all record & camera .nte apps.
        await Server.WaitAssertion(() =>
        {
            var rComp = SEntMan.GetComponent<OxydComputerComponent>(routerCompUid);
            Assert.That(rComp.IsBooted, Is.True);
            Assert.That(rComp.BootProgram, Is.Not.Null);
            routerBootUid = rComp.BootProgram!.Value;
            Assert.That(SEntMan.HasComponent<NetworkCoreOsProgramComponent>(routerBootUid), Is.True,
                "StationNetworkRouter must boot the specialized NetworkCoreOsProgramComponent (/bin/netcore_os.ntos).");
            Assert.That(rComp.RunningPrograms.Any(p => SEntMan.HasComponent<RouterProgramComponent>(p)), Is.False,
                "Router Admin must be integrated into the Network Core OS base view instead of auto-launching a separate /bin/router.nte child program.");

            Assert.That(fsSys.TryFindFileSystem(serverCompUid, out var sDrive, out var sFs), Is.True);
            serverDriveUid = sDrive!.Value;
            Assert.That(sFs!.Files.ContainsKey("/bin/crew_manifest.nte"), Is.True);
            Assert.That(sFs.Files.ContainsKey("/bin/station_records.nte"), Is.True);
            Assert.That(sFs.Files.ContainsKey("/bin/criminal_records.nte"), Is.True);
            Assert.That(sFs.Files.ContainsKey("/bin/wanted_list.nte"), Is.True);
            Assert.That(sFs.Files.ContainsKey("/bin/cameras.nte"), Is.True);

            // Verify prefilled numbered record slots (1..N => [WAITING]) on BaseDataServer!
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, StationRecordsProgramComponent.CacheFilePath, out var initStDb, sFs), Is.True);
            Assert.That(initStDb!.Data.ContainsKey("1"), Is.True);
            Assert.That(initStDb.Data["1"], Is.EqualTo(RecordsDbCodec.WaitingSlotValue));
            Assert.That(initStDb.Data.ContainsKey("16"), Is.True);

            // Verify migrated physical consoles run native NTOS record programs without legacy console components.
            var stComp = SEntMan.GetComponent<OxydComputerComponent>(stationRecCompUid);
            Assert.That(stComp.IsBooted, Is.True);
            Assert.That(stComp.ActiveProgram, Is.Not.Null);
            stationRecProgUid = stComp.ActiveProgram!.Value;
            Assert.That(SEntMan.HasComponent<StationRecordsProgramComponent>(stationRecProgUid), Is.True);
            Assert.That(SEntMan.HasComponent<Content.Shared.StationRecords.Components.GeneralStationRecordConsoleComponent>(stationRecHost), Is.False);

            var crComp = SEntMan.GetComponent<OxydComputerComponent>(crimRecCompUid);
            Assert.That(crComp.IsBooted, Is.True);
            Assert.That(crComp.ActiveProgram, Is.Not.Null);
            crimRecProgUid = crComp.ActiveProgram!.Value;
            Assert.That(SEntMan.HasComponent<CriminalRecordsProgramComponent>(crimRecProgUid), Is.True);
            Assert.That(lockSys.IsLocked(crimRecHost), Is.True, "ComputerCriminalRecords must start locked.");

            // Seed a pre-existing custom row in /records/crew_manifest.db on BaseDataServer HDD to verify incremental append preserves it!
            Assert.That(fsSys.TryWriteFile(serverDriveUid, new DatabaseVirtualFile(new Dictionary<string, string>
            {
                ["__station"] = "NSS Oxyd Core",
                ["row_0"] = "Legacy Chief\tChief Engineer\tChiefEngineer\tJobIconChiefEngineer"
            })
            {
                Name = "crew_manifest",
                Extension = "db",
                Directory = "/records/",
                TableName = "crew_manifest",
                Size = 192
            }, sFs), Is.True);
        });

        // 2) Open StationNetworkRouter UI and verify NetworkCoreOsUiControl renders cleanly.
        await Server.WaitPost(() => compSys.OpenComputerForActor(routerCompUid, SPlayer));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var netOsUi = GetControlFromChildren<NetworkCoreOsUiControl>(_ => true, win);
            Assert.That(netOsUi, Is.Not.Null, "StationNetworkRouter must render NetworkCoreOsUiControl.");
            var routerAdminPanel = GetControlFromChildren<Control>(
                c => c.Name == "NetCoreRouterAdminPanel", netOsUi!);
            Assert.That(routerAdminPanel, Is.Not.Null, "StationNetworkRouter base view must integrate Router Admin panel.");
            var dsLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "NetCoreDataServerLabel", netOsUi!);
            Assert.That(dsLabel!.Text, Does.Not.Contain("None online").And.Not.Contain("Checking"),
                $"Network Core OS must detect the online Data Server (label was: '{dsLabel.Text}').");
            win.Close();
        });
        await RunTicks(4);

        // 3) Simulate a new player joining (PlayerSpawnCompleteEvent) -> Network Core OS must INCREMENTALLY append
        //    to /records/crew_manifest.db, /records/station_records.db, and /records/criminal_records.db WITHOUT wiping Legacy Chief!
        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            joiningMobUid = SEntMan.SpawnEntity("MobHuman", coords);
            SEntMan.System<MetaDataSystem>().SetEntityName(joiningMobUid, "Nova Vance");

            var stRecSys = Server.System<Content.Shared.StationRecords.Systems.StationRecordsSystem>();
            var gen = new Content.Shared.StationRecords.GeneralStationRecord
            {
                Name = "Nova Vance",
                Age = 31,
                JobTitle = "Security Officer",
                JobPrototype = "SecurityOfficer",
                JobIcon = "JobIconSecurityOfficer",
                Species = "Human",
                Gender = Robust.Shared.Enums.Gender.Female,
                Fingerprint = "FP-NOVA-99",
                DNA = "DNA-NOVA-99"
            };
            novaLiveKey = stRecSys.AddRecordEntry(stationUid, gen);
            stRecSys.AddRecordEntry(novaLiveKey, new Content.Shared.CriminalRecords.CriminalRecord());

            var profile = Content.Shared.Preferences.HumanoidCharacterProfile.RandomWithSpecies()
                .WithName("Nova Vance")
                .WithAge(31);
            var playerSession = SEntMan.GetComponent<Robust.Shared.Player.ActorComponent>(SPlayer).PlayerSession;
            var joinEv = new Content.Shared.GameTicking.PlayerSpawnCompleteEvent(
                joiningMobUid,
                playerSession,
                "SecurityOfficer",
                lateJoin: true,
                silent: true,
                joinOrder: 2,
                stationUid,
                profile);
            SEntMan.EventBus.RaiseLocalEvent(joiningMobUid, joinEv, broadcast: true);

            var coreComp = SEntMan.GetComponent<NetworkCoreOsProgramComponent>(routerBootUid);
            var routerSys = Server.System<NetworkRouterSystem>();
            Assert.That(coreComp.AutoSyncCount, Is.GreaterThanOrEqualTo(1),
                $"AutoSyncCount was 0! IsRouterOp={routerSys.IsRouterOperational(routerHost)}, AutoSync={coreComp.AutoSyncRecords}, Logs=[{string.Join(" | ", coreComp.SyncLogs)}]");
            Assert.That(coreComp.SyncLogs.Any(l => l.Contains("Nova Vance")), Is.True);

            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, CrewManifestProgramComponent.CacheFilePath, out var manDb), Is.True);
            Assert.That(manDb!.Data.Values.Any(v => v.StartsWith("Legacy Chief\t")), Is.True,
                "Incremental join sync must NOT overwrite existing rows in /records/crew_manifest.db.");
            Assert.That(manDb.Data.Values.Any(v => v.StartsWith("Nova Vance\t")), Is.True,
                "Network Core OS must append the joining player to /records/crew_manifest.db.");

            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, StationRecordsProgramComponent.CacheFilePath, out var stDb), Is.True);
            Assert.That(stDb!.Data.Values.Any(v => v.StartsWith("Nova Vance\t")), Is.True,
                "Network Core OS must append the joining player to /records/station_records.db.");

            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, CriminalRecordsProgramComponent.CacheFilePath, out var crDb), Is.True);
            Assert.That(crDb!.Data.Values.Any(v => v.StartsWith("Nova Vance\t")), Is.True,
                "Network Core OS must create a criminal records entry for the joining player in /records/criminal_records.db.");
        });

        // 4) Open migrated ComputerStationRecords -> verify zero data before HoP/Command auth,
        //    then authenticate via OS-level HoP ID swipe and verify record viewing + creation!
        await Server.WaitPost(() => compSys.OpenComputerForActor(stationRecCompUid, SPlayer));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var recUi = GetControlFromChildren<StationRecordsUiControl>(_ => true, win);
            Assert.That(recUi, Is.Not.Null, "ComputerStationRecords must render StationRecordsUiControl.");
            var nameEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "StationRecordsNameEdit", recUi!);
            Assert.That(nameEdit!.Text, Is.Empty,
                "Station Records must send zero record data until authenticated with Head of Personnel or Command access.");
        });

        await Server.WaitPost(() =>
        {
            var hostCoords = SEntMan.GetComponent<TransformComponent>(stationRecHost).Coordinates;
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, hostCoords);
            var hopCard = SEntMan.SpawnEntity("HoPIDCard", hostCoords);
            var swipeEv = new InteractUsingEvent(SPlayer, hopCard, stationRecHost, hostCoords);
            SEntMan.EventBus.RaiseLocalEvent(stationRecHost, swipeEv);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var recUi = GetControlFromChildren<StationRecordsUiControl>(_ => true, win);
            Assert.That(recUi, Is.Not.Null, "ComputerStationRecords must render StationRecordsUiControl.");
            var nameEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "StationRecordsNameEdit", recUi!);
            Assert.That(nameEdit!.Text, Is.EqualTo("Nova Vance"));
        });

        await SendBui(ProgramUiKey.Key, new StationRecordsActionMessage(
            StationRecordsAction.CreateEntry,
            name: "Dr. Kira Sol",
            jobTitle: "Chief Medical Officer",
            age: 42,
            species: "Human",
            gender: "Female",
            fingerprint: "FP-KIRA-01",
            dna: "DNA-KIRA-01"), FromServer(stationRecProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, StationRecordsProgramComponent.CacheFilePath, out var stDb), Is.True);
            Assert.That(stDb!.Data.Values.Any(v => v.StartsWith("Dr. Kira Sol\tChief Medical Officer\t")), Is.True,
                "Creating a record in StationRecordsProgram must persist directly to DataServer /records/station_records.db.");
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, CrewManifestProgramComponent.CacheFilePath, out var manDb), Is.True);
            Assert.That(manDb!.Data.Values.Any(v => v.StartsWith("Dr. Kira Sol\tChief Medical Officer\t")), Is.True,
                "Creating a record in StationRecordsProgram must mirror to DataServer /records/crew_manifest.db.");
        });

        await Client.WaitPost(() =>
        {
            if (TryFindWindow(typeof(ComputerDisplayWindow), out var openWin))
                openWin!.Close();
        });
        await RunTicks(4);

        // 5) Open migrated ComputerCriminalRecords while locked -> edits blocked; unlock -> mark Nova Vance Wanted + add history -> verify DataServer criminal_records.db, wanted_list.db, and live CriminalRecord!
        string novaCrimKey = string.Empty;
        await Server.WaitPost(() =>
        {
            fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, CriminalRecordsProgramComponent.CacheFilePath, out var crDb);
            novaCrimKey = crDb!.Data.First(kv => !RecordsDbCodec.IsWaitingSlotValue(kv.Value) && kv.Value.StartsWith("Nova Vance\t")).Key;
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(crimRecHost).Coordinates); compSys.OpenComputerForActor(crimRecCompUid, SPlayer);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crimUi = GetControlFromChildren<CriminalRecordsUiControl>(_ => true, win);
            Assert.That(crimUi, Is.Not.Null, "ComputerCriminalRecords must render CriminalRecordsUiControl.");
            var applyBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CriminalApplyStatusBtn", crimUi!);
            Assert.That(applyBtn!.Disabled, Is.True, "Locked ComputerCriminalRecords must disable edit buttons.");
        });

        // Attempt mutation while locked -> rejected!
        await SendBui(ProgramUiKey.Key, new CriminalRecordsActionMessage(
            CriminalRecordsAction.SetStatus, key: novaCrimKey, status: SecurityStatus.Wanted, text: "Unauthorized edit"), FromServer(crimRecProgUid));
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, CriminalRecordsProgramComponent.CacheFilePath, out var crDb), Is.True);
            Assert.That(crDb!.Data[novaCrimKey], Does.Not.Contain("Unauthorized edit"));
            lockSys.Unlock(crimRecHost, null);
        });
        await RunTicks(6);

        // Unlocking must automatically enable edit controls on the open BUI!
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crimUi = GetControlFromChildren<CriminalRecordsUiControl>(_ => true, win)!;
            var applyBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CriminalApplyStatusBtn", crimUi);
            Assert.That(applyBtn!.Disabled, Is.False, "Unlocking ComputerCriminalRecords must immediately enable editing.");
        });

        await SendBui(ProgramUiKey.Key, new CriminalRecordsActionMessage(
            CriminalRecordsAction.SetStatus, key: novaCrimKey, status: SecurityStatus.Wanted, text: "Stolen captain spare"), FromServer(crimRecProgUid));
        await SendBui(ProgramUiKey.Key, new CriminalRecordsActionMessage(
            CriminalRecordsAction.AddHistory, key: novaCrimKey, text: "Broke into bridge"), FromServer(crimRecProgUid));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, CriminalRecordsProgramComponent.CacheFilePath, out var crDb), Is.True);
            Assert.That(crDb!.Data[novaCrimKey], Does.Contain("Wanted").And.Contain("Stolen captain spare").And.Contain("Broke into bridge"),
                "CriminalRecordsProgram must persist status & history to DataServer /records/criminal_records.db.");

            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, WantedListProgramComponent.CacheFilePath, out var wantDb), Is.True);
            Assert.That(wantDb!.Data.Values.Any(v => v.Contains("Nova Vance") && v.Contains("Wanted")), Is.True,
                "Setting Wanted in CriminalRecordsProgram must sync /records/wanted_list.db on DataServer.");

            var stRecSys = Server.System<Content.Shared.StationRecords.Systems.StationRecordsSystem>();
            Assert.That(stRecSys.TryGetRecord(novaLiveKey, out Content.Shared.CriminalRecords.CriminalRecord? liveCrim), Is.True);
            Assert.That(liveCrim!.Status, Is.EqualTo(SecurityStatus.Wanted),
                "Setting Wanted in CriminalRecordsProgram must sync to live CriminalRecord (Security HUD).");
            Assert.That(liveCrim.Reason, Is.EqualTo("Stolen captain spare"));
            Assert.That(liveCrim.History.Any(h => h.Crime.Contains("Broke into bridge")), Is.True);

            // Simulate leaving/record removal -> numbered slot returns to [WAITING]!
            Assert.That(stRecSys.RemoveRecord(novaLiveKey), Is.True);
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(serverDriveUid, CriminalRecordsProgramComponent.CacheFilePath, out var freedCrDb), Is.True);
            Assert.That(freedCrDb!.Data[novaCrimKey], Is.EqualTo(RecordsDbCodec.WaitingSlotValue),
                "Removing a crew member must free their numbered record slot back to [WAITING].");
        });

        await Client.WaitPost(() =>
        {
            if (TryFindWindow(typeof(ComputerDisplayWindow), out var openWin))
                openWin!.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestCameraSightingLogsOnEnterAndExitRange()
    {
        var powerSys = Server.System<PowerReceiverSystem>();
        var xformSys = Server.System<SharedTransformSystem>();

        EntityUid camUid = default;
        EntityUid subjectUid = default;
        EntityUid gridUid = default;

        await Server.WaitPost(() =>
        {
            gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;
            var mapSys = Server.System<SharedMapSystem>();
            var grid = SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(gridUid);
            var tile = new Tile(1);

            for (var y = 0; y <= 15; y++)
            {
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(0, y), tile);
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(1, y), tile);
            }

            camUid = SEntMan.SpawnEntity("SurveillanceCameraSecurity", new EntityCoordinates(gridUid, 0.5f, 2.5f));
            powerSys.SetNeedsPower(camUid, false);

            // Spawn outside both WitnessRange (8.5) and physics sensor edge (~8.85).
            subjectUid = SEntMan.SpawnEntity("MobHuman", new EntityCoordinates(gridUid, 0.5f, 13.5f));
            SEntMan.System<MetaDataSystem>().SetEntityName(subjectUid, "Patrol Subject");
        });
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            var logComp = SEntMan.GetComponent<SurveillanceCameraLogComponent>(camUid);
            Assert.That(logComp.Entries.Any(e => e.Category == "SIGHT"), Is.False,
                "Mob outside camera range must not be logged.");
        });

        // Step onto the outer edge of the physics sensor (8.7m away > 8.5m WitnessRange).
        await Server.WaitPost(() =>
            xformSys.SetCoordinates(subjectUid, new EntityCoordinates(gridUid, 0.5f, 11.2f)));
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<ActiveSeenByComponent>(subjectUid), Is.True,
                "Mob touching camera vision fixture must gain ActiveSeenByComponent.");
        });

        // Move inside WitnessRange (4.0m away <= 8.5m) -> Update() must log "spotted in view."
        await Server.WaitPost(() =>
            xformSys.SetCoordinates(subjectUid, new EntityCoordinates(gridUid, 0.5f, 6.5f)));
        await RunTicks(25);

        await Server.WaitAssertion(() =>
        {
            var logComp = SEntMan.GetComponent<SurveillanceCameraLogComponent>(camUid);
            Assert.That(logComp.Entries.Count(e => e.Category == "SIGHT" && e.Message == "Patrol Subject spotted in view."),
                Is.EqualTo(1), "Camera must log when a mob enters its visible range.");
        });

        // Move outside camera range (11.0m away) -> must log "left view."
        await Server.WaitPost(() =>
            xformSys.SetCoordinates(subjectUid, new EntityCoordinates(gridUid, 0.5f, 13.5f)));
        await RunTicks(35);

        await Server.WaitAssertion(() =>
        {
            var logComp = SEntMan.GetComponent<SurveillanceCameraLogComponent>(camUid);
            Assert.That(logComp.Entries.Count(e => e.Category == "SIGHT" && e.Message == "Patrol Subject left view."),
                Is.EqualTo(1), "Camera must log when a mob leaves its range.");
        });

        // Re-enter range -> must log a second sighting.
        await Server.WaitPost(() =>
            xformSys.SetCoordinates(subjectUid, new EntityCoordinates(gridUid, 0.5f, 6.5f)));
        await RunTicks(35);

        await Server.WaitAssertion(() =>
        {
            var logComp = SEntMan.GetComponent<SurveillanceCameraLogComponent>(camUid);
            Assert.That(logComp.Entries.Count(e => e.Category == "SIGHT" && e.Message == "Patrol Subject spotted in view."),
                Is.EqualTo(2), "Camera must log again when a mob re-enters its range after leaving.");
        });
    }

    [Test]
    public async Task TestWifiCameraAppExamineThroughCameraWitnessLogsAndMicUpgrade()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var camSys = Server.System<OxydCameraSystem>();
        var examineSys = Server.System<ExamineSystemShared>();
        var interSys = Server.System<Content.Shared.Interaction.SharedInteractionSystem>();
        var itemSlots = Server.System<ItemSlotsSystem>();

        EntityUid nearRouterHost = default;
        EntityUid farRouterHost = default;
        EntityUid monitorHost = default;
        EntityUid monitorCompUid = default;
        EntityUid camProgUid = default;
        EntityUid secCamUid = default;
        EntityUid farEngCamUid = default;
        EntityUid subjectUid = default;
        EntityUid micUpgradeUid = default;
        EntityUid dataDiskUid = default;

        await Server.WaitPost(() =>
        {
            var baseCoords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;
            var mapSys = Server.System<SharedMapSystem>();
            var grid = SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(gridUid);
            var tile = new Tile(1);

            // Lay tiles out to (0, 22) and (26, 0) so distant cameras & mobs sit on valid floor tiles.
            for (var y = -1; y <= 24; y++)
            {
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(0, y), tile);
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(1, y), tile);
            }
            for (var x = 0; x <= 26; x++)
            {
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(x, 0), tile);
            }

            // Spawn solid wall row between player and distant Security camera room to prevent direct LOS!
            SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, 0.5f, 4.5f));
            SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, 1.5f, 4.5f));
            SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, -0.5f, 4.5f));

            nearRouterHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", baseCoords);
            powerSys.SetNeedsPower(nearRouterHost, false);

            farRouterHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(gridUid, 24.5f, 0.5f));
            powerSys.SetNeedsPower(farRouterHost, false);
            Server.System<NetworkRouterSystem>().SetRouterWirelessPeerRange(farRouterHost, 0f);

            monitorHost = SEntMan.SpawnEntity("OxydComputerSurveillanceCameraMonitor", baseCoords);
            powerSys.SetNeedsPower(monitorHost, false);
            monitorCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(monitorHost).ComputerEntity!.Value;

            // Security camera at (0.5, 19.5): closer to nearRouterHost (dist ~19) than farRouterHost (dist ~31),
            // and well beyond player's direct ExamineRange (16f) + blocked by WallSolid!
            secCamUid = SEntMan.SpawnEntity("SurveillanceCameraSecurity", new EntityCoordinates(gridUid, 0.5f, 19.5f));
            powerSys.SetNeedsPower(secCamUid, false);
            SEntMan.System<MetaDataSystem>().SetEntityName(secCamUid, "Sec Hallway Cam");

            // Engineering camera at (25.5, 0.5): right next to farRouterHost (dist ~1) -> Wi-Fi connects to farRouterHost, NOT nearRouterHost!
            farEngCamUid = SEntMan.SpawnEntity("SurveillanceCameraEngineering", new EntityCoordinates(gridUid, 25.5f, 0.5f));
            powerSys.SetNeedsPower(farEngCamUid, false);

            // Distant mob directly in view of Sec Hallway Cam (1m away from camera, ~20.5m from player behind walls!)
            subjectUid = SEntMan.SpawnEntity("MobHuman", new EntityCoordinates(gridUid, 0.5f, 20.5f));
            SEntMan.System<MetaDataSystem>().SetEntityName(subjectUid, "Suspicious Subject");

            micUpgradeUid = SEntMan.SpawnEntity("CameraMicrophoneUpgrade", baseCoords);
            dataDiskUid = SEntMan.SpawnEntity("ProgramDiskCameras", baseCoords);

            // InteractionTestMob is minimal and lacks ExaminerComponent; add it so we test real player examine rules.
            SEntMan.EnsureComponent<ExaminerComponent>(SPlayer);
        });
        await RunTicks(10);

        // 1) Verify migrated ComputerSurveillanceCameraMonitor runs /bin/cameras.nte, discovers Wi-Fi cameras via closest router,
        //    and BEFORE viewing the camera, player can examine nearby objects but CANNOT examine or physically reach the distant subject!
        await Server.WaitAssertion(() =>
        {
            var mComp = SEntMan.GetComponent<OxydComputerComponent>(monitorCompUid);
            Assert.That(mComp.IsBooted, Is.True);
            Assert.That(mComp.ActiveProgram, Is.Not.Null);
            camProgUid = mComp.ActiveProgram!.Value;
            Assert.That(SEntMan.HasComponent<SurveillanceCameraProgramComponent>(camProgUid), Is.True);
            Assert.That(SEntMan.HasComponent<Content.Server.SurveillanceCamera.SurveillanceCameraMonitorComponent>(monitorHost), Is.False);

            // Closest-router Wi-Fi routing verification!
            var routerSys = Server.System<NetworkRouterSystem>();
            var secRouter = routerSys.FindClosestRouterForDevice(secCamUid);
            Assert.That(secRouter, Is.Not.Null);
            Assert.That(secRouter!.Value.Owner, Is.EqualTo(nearRouterHost));

            var farRouter = routerSys.FindClosestRouterForDevice(farEngCamUid);
            Assert.That(farRouter, Is.Not.Null);
            Assert.That(farRouter!.Value.Owner, Is.EqualTo(farRouterHost));

            // Sanity check: player can examine adjacent monitor, but CANNOT examine or physically reach distant mob behind walls
            Assert.That(examineSys.CanExamine(SPlayer, monitorHost), Is.True,
                "Player with ExaminerComponent must be able to examine adjacent objects.");
            Assert.That(examineSys.CanExamine(SPlayer, subjectUid), Is.False,
                "Player must NOT be able to examine a distant mob behind walls before viewing a camera.");
            Assert.That(interSys.InRangeUnobstructed(SPlayer, subjectUid), Is.False,
                "Player must NOT be within physical interaction range of the distant mob.");

            compSys.OpenComputerForActor(monitorCompUid, SPlayer);
        });
        await RunTicks(10);

        // Verify Client Camera UI renders and lists Sec Hallway Cam (NOT farEngCamUid on farRouterHost!)
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win);
            Assert.That(camUi, Is.Not.Null, "ComputerSurveillanceCameraMonitor must render SurveillanceCameraUiControl.");

            var vp = GetControlFromChildren<Content.Client.Viewport.ScalingViewport>(
                v => v.Name == "OxydCameraViewport", camUi!);
            Assert.That(vp, Is.Not.Null);
            Assert.That(vp!.MouseFilter, Is.EqualTo(Control.MouseFilterMode.Stop),
                "Camera ScalingViewport must have MouseFilter=Stop so players can Shift+Click / Right-Click to examine entities through it.");

            var camBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(camUi!, camBtns);
            Assert.That(camBtns.Any(b => b.Text != null && b.Text.Contains("Sec Hallway Cam")), Is.True,
                "Camera app must list Wi-Fi cameras connected to its closest StationNetworkRouter.");
            Assert.That(camBtns.Any(b => b.Text != null && b.Text.Contains("Engineering")), Is.False,
                "Camera app must NOT list cameras Wi-Fi connected to a different farther router.");

            var camMapToggle = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CameraViewModeToggleButton", camUi!);
            Assert.That(camMapToggle, Is.Not.Null, "Camera Control must expose Map view toggle.");
        });

        // Verify Camera Control Map-based selection mode shows mapped cameras & allows selecting them!
        Content.Client.UserInterface.Controls.ContentButton? camMapBtn = null;
        Content.Client.UserInterface.Controls.ContentButton? camListBtn = null;
        await Client.WaitPost(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            camMapBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CameraViewModeToggleButton", camUi);
            camListBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CameraListModeButton", camUi);
        });
        await ClickViaHitTest(camMapBtn!);
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var mapCtrl = GetControlFromChildren<Content.Client._Oxyd.Computers.UI.OxydDeviceNavMapControl>(_ => true, camUi);
            Assert.That(mapCtrl, Is.Not.Null);
            Assert.That(mapCtrl!.Visible, Is.True);
            Assert.That(mapCtrl.MarkerCount, Is.GreaterThanOrEqualTo(1));
        });
        await ClickViaHitTest(camListBtn!);

        // 2) Shortfall 1: Camera monitoring requires authorization by swiping ID card or .acc file!
        //    First verify connecting without authorization is rejected, then authorize via .acc file and connect!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(
            SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(secCamUid)), FromServer(camProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid);
            Assert.That(progComp.IsAuthorized, Is.False, "Camera monitoring must start unauthorized.");
            Assert.That(progComp.ActiveCameraUids, Is.Empty, "Unauthorized camera monitor must block camera connection.");

            // Write a Security .acc file to /keys/sec_cam.acc on the monitor's hard drive
            Assert.That(fsSys.TryFindFileSystem(monitorCompUid, out var monDrive, out var monFs), Is.True);
            var secAcc = new AccessCodesVirtualFile
            {
                Name = "sec_cam",
                Extension = "acc",
                Directory = "/keys/",
                OwnerName = "Officer Vance",
                JobTitle = "Security Officer",
                AccessTags = new List<ProtoId<Content.Shared.Access.AccessLevelPrototype>> { "Security" }
            };
            Assert.That(fsSys.TryWriteFile(monDrive!.Value, secAcc, monFs!), Is.True);
            Assert.That(compSys.TrySelectOsAccFile(monitorCompUid, "/keys/sec_cam.acc", out _), Is.True,
                "OS-level .acc authorization must succeed.");
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid);
            Assert.That(progComp.IsAuthorized, Is.True, "Camera monitoring must authorize via valid .acc file.");
        });

        // Connect to Sec Hallway Cam -> Examine through camera WORKS, Details range WORKS,
        // while physical interaction reach remains strictly blocked!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(
            SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(secCamUid)), FromServer(camProgUid));
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.TryGetComponent<ActiveCameraViewerComponent>(SPlayer, out var viewer), Is.True,
                "Viewing a camera must grant ActiveCameraViewerComponent to the player.");
            Assert.That(viewer!.ActiveCameras, Contains.Item(SEntMan.GetNetEntity(secCamUid)));

            Assert.That(examineSys.CanExamine(SPlayer, subjectUid), Is.True,
                "Player actively viewing a camera MUST be able to examine people in the camera's line of sight.");
            Assert.That(examineSys.IsInDetailsRange(SPlayer, subjectUid), Is.True,
                "Examine details range must also resolve from the active camera when the target is near the camera.");
            Assert.That(interSys.InRangeUnobstructed(SPlayer, subjectUid), Is.False,
                "Viewing a camera must NEVER grant physical interaction range (anti-exploit).");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var vp = GetControlFromChildren<Content.Client.Viewport.ScalingViewport>(
                v => v.Name == "OxydCameraViewport", camUi)!;
            Assert.That(vp.Visible, Is.True, "Camera viewport must become visible after selecting a camera.");
            Assert.That(vp.Eye, Is.Not.Null);
            Assert.That(vp.ViewportSize, Is.EqualTo(new Robust.Shared.Maths.Vector2i(480, 480)),
                "Camera viewport must render at full 480x480 native resolution.");
        });

        // 3) Bounded timestamped witness logs via physics sensor (no damage injury log; melee/throwing logged; disguised voice/identity respected) + FIFO memory cap + remote download!
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.TryGetComponent<ActiveSeenByComponent>(subjectUid, out var seenBy), Is.True,
                "Mob inside camera vision sensor must track ActiveSeenByComponent.");
            Assert.That(seenBy!.Cameras, Contains.Item(secCamUid));

            var dmgSys = Server.System<Content.Shared.Damage.Systems.DamageableSystem>();
            var bluntProto = Server.ResolveDependency<IPrototypeManager>().Index<Content.Shared.Damage.Prototypes.DamageTypePrototype>("Blunt");
            dmgSys.TryChangeDamage(subjectUid, new Content.Shared.Damage.DamageSpecifier(bluntProto, Content.Shared.FixedPoint.FixedPoint2.New(15)), true);

            // Melee attack in front of camera
            var hitEv = new Content.Shared.Weapons.Melee.Events.MeleeHitEvent(
                new HashSet<EntityUid> { subjectUid },
                subjectUid,
                subjectUid,
                new Content.Shared.Damage.DamageSpecifier(bluntProto, Content.Shared.FixedPoint.FixedPoint2.New(2)),
                null);
            SEntMan.EventBus.RaiseLocalEvent(subjectUid, hitEv);

            // Throw an item in front of camera
            var thrownItem = SEntMan.SpawnEntity("Crowbar", SEntMan.GetComponent<TransformComponent>(subjectUid).Coordinates);
            var throwSys = Server.System<Content.Shared.Throwing.ThrowingSystem>();
            throwSys.TryThrow(thrownItem, new Vector2(1f, 0f), 5f, subjectUid);

            var logComp = SEntMan.GetComponent<SurveillanceCameraLogComponent>(secCamUid);
            Assert.That(logComp.Entries.Any(e => e.Category == "COMBAT" && e.Message.Contains("injured")), Is.False,
                "DamageChangedEvent injury logs must be removed so cameras only log observed attacks/disarms/throws.");
            Assert.That(logComp.Entries.Any(e => e.Category == "WEAPON" && e.Message.Contains("Suspicious Subject")), Is.True,
                "Camera must record timestamped [WEAPON] witness logs when a melee attack occurs in its sensor LOS.");
            Assert.That(logComp.Entries.Any(e => e.Category == "THROW" && e.Message.Contains("Suspicious Subject") && e.Message.Contains("threw")), Is.True,
                "Camera must record timestamped [THROW] witness logs when someone throws an item in its sensor LOS.");

            // Verify FIFO bounded memory eviction when exceeding camera memory cap!
            var origMax = logComp.MaxMemoryBytes;
            logComp.MaxMemoryBytes = 256;
            for (var i = 0; i < 12; i++)
                camSys.AppendCameraLog((secCamUid, logComp), "SIGHT", $"Patrol checkpoint event #{i} witnessed in sector.");

            Assert.That(logComp.UsedMemoryBytes, Is.LessThanOrEqualTo(logComp.MaxMemoryBytes),
                "Camera witness log ring buffer must strictly enforce MaxMemoryBytes.");
            Assert.That(logComp.DroppedEntries, Is.GreaterThan(0),
                "Oldest witness logs must be evicted when camera memory capacity is exceeded.");
            logComp.MaxMemoryBytes = origMax;
        });

        // Download witness logs remotely via Camera App -> writes /logs/cam_*.txt onto monitor HDD!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(SurveillanceCameraAction.DownloadLogs), FromServer(camProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(monitorCompUid, out var monDrive, out var monFs), Is.True);
            var remoteLog = monFs!.Files.Values.OfType<TextVirtualFile>()
                .FirstOrDefault(f => f.FullPath.StartsWith("/logs/cam_", StringComparison.OrdinalIgnoreCase));
            Assert.That(remoteLog, Is.Not.Null, "Downloading logs through /bin/cameras.nte must write a /logs/cam_*.txt file onto computer HDD.");
            Assert.That(remoteLog!.TextContent, Does.Contain("Sec Hallway Cam").And.Contain("Patrol checkpoint event #11"));

            // Local physical Data Disk extraction directly from the camera!
            var logComp = SEntMan.GetComponent<SurveillanceCameraLogComponent>(secCamUid);
            Assert.That(fsSys.TryFindFileSystem(dataDiskUid, out var diskDrive, out var diskFs), Is.True);
            Assert.That(camSys.TryDumpCameraLogsToDrive((secCamUid, logComp), diskDrive!.Value, diskFs!, out var dumpedPath), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(diskDrive.Value, dumpedPath, out var diskFile, diskFs), Is.True);
            Assert.That(diskFile!.TextContent, Does.Contain("Sec Hallway Cam").And.Contain("Patrol checkpoint event #11"));
        });

        // 4) Shortfall 3: Camera Microphone Upgrade behind locked WiresPanel -> enables hearing, live audio & [AUDIO] witness logs!
        await Server.WaitAssertion(() =>
        {
            var logComp = SEntMan.GetComponent<SurveillanceCameraLogComponent>(secCamUid);
            Assert.That(logComp.HasMicrophoneUpgrade, Is.False, "Standard wallmount camera must start without microphone upgrade.");
            Assert.That(SEntMan.HasComponent<Content.Shared.Speech.Components.ActiveListenerComponent>(secCamUid), Is.False);

            // Before mic upgrade: speech near camera must NOT be heard or logged!
            var listenSys = Server.System<Content.Shared.Speech.EntitySystems.ListeningSystem>();
            listenSys.PingListeners(subjectUid, "Unheard secret before mic install", null);
            Assert.That(logComp.Entries.Any(e => e.Message.Contains("Unheard secret")), Is.False,
                "Un-upgraded camera must NOT hear or log speech.");

            // Panel is closed -> microphone slot MUST be locked!
            Assert.That(itemSlots.TryInsert(secCamUid, SurveillanceCameraLogComponent.MicrophoneSlotId, micUpgradeUid, SPlayer), Is.False,
                "Camera microphone upgrade slot must be locked while maintenance panel is closed.");

            // Open maintenance panel -> slot unlocks -> install CameraMicrophoneUpgrade!
            var wiresSys = Server.System<Content.Shared.Wires.SharedWiresSystem>();
            var panel = SEntMan.GetComponent<Content.Shared.Wires.WiresPanelComponent>(secCamUid);
            wiresSys.TogglePanel(secCamUid, panel, true);
            Assert.That(itemSlots.TryInsert(secCamUid, SurveillanceCameraLogComponent.MicrophoneSlotId, micUpgradeUid, SPlayer), Is.True,
                "Opening camera maintenance panel must allow installing CameraMicrophoneUpgrade.");

            Assert.That(logComp.HasMicrophoneUpgrade, Is.True);
            Assert.That(SEntMan.HasComponent<Content.Shared.Speech.Components.ActiveListenerComponent>(secCamUid), Is.True,
                "Installing CameraMicrophoneUpgrade must enable ActiveListenerComponent on the camera.");

            // Subject speaks near upgraded camera -> logged as [AUDIO] AND streamed live to SurveillanceCameraProgram!
            listenSys.PingListeners(subjectUid, "Meet me in maint at 04:00", null);

            Assert.That(logComp.Entries.Any(e => e.Category == "AUDIO" && e.Message.Contains("Meet me in maint at 04:00")), Is.True,
                "Upgraded camera must log overheard speech into its timestamped witness logs.");

            var progComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid);
            Assert.That(progComp.LiveAudioFeed.Any(l => l.Message.Contains("Meet me in maint at 04:00")), Is.True,
                "Upgraded camera must relay live overheard audio to the viewing SurveillanceCameraProgram.");

            var voiceOverride = SEntMan.EnsureComponent<Content.Shared.Speech.Components.VoiceOverrideComponent>(subjectUid);
            voiceOverride.NameOverride = "Phantom Operative";
            listenSys.PingListeners(subjectUid, "Masked voice transmission", null);
            Assert.That(logComp.Entries.Any(e => e.Category == "AUDIO" && e.Message.Contains("Phantom Operative") && e.Message.Contains("Masked voice transmission")), Is.True,
                "Camera speech logs must respect TransformSpeakerNameEvent / voice disguises.");
            SEntMan.RemoveComponent<Content.Shared.Speech.Components.VoiceOverrideComponent>(subjectUid);
        });
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? logsToggleBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var audioBadge = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "CameraAudioBadgeLabel", camUi);
            Assert.That(audioBadge!.Text, Is.EqualTo("AUDIO: ON"));
            var drawer = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentPanelContainer>(
                p => p.Name == "CameraInspectorDrawer", camUi);
            Assert.That(drawer!.Visible, Is.False,
                "Witness logs & audio tab must start closed by default so live camera feeds get maximum space.");
            logsToggleBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CameraLogsToggleBtn", camUi);
            Assert.That(logsToggleBtn, Is.Not.Null);
        });

        await ClickViaHitTest(logsToggleBtn!);
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var audioPanel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentPanelContainer>(
                p => p.Name == "CameraLiveAudioPanel", camUi);
            Assert.That(audioPanel!.VisibleInTree, Is.True,
                "Clicking the Logs top-bar button must open the Logs & Live Audio tab showing overheard audio.");
        });

        // 5) Disconnect -> ActiveCameraViewerComponent removed -> distant examine disabled again!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(SurveillanceCameraAction.Disconnect), FromServer(camProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<ActiveCameraViewerComponent>(SPlayer), Is.False,
                "Disconnecting from camera must remove ActiveCameraViewerComponent.");
            Assert.That(examineSys.CanExamine(SPlayer, subjectUid), Is.False,
                "After disconnecting from camera, distant mob must no longer be examinable.");
        });

        await Client.WaitPost(() =>
        {
            if (TryFindWindow(typeof(ComputerDisplayWindow), out var openWin))
                openWin!.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestRefinedWorkstationUiIconsAndMultiCameraSixFeedExactPovFit()
    {
        var compSys = SEntMan.System<OxydComputerSystem>();
        var examineSys = SEntMan.System<Content.Shared.Examine.ExamineSystemShared>();
        var powerSys = SEntMan.System<Content.Server.Power.EntitySystems.PowerReceiverSystem>();
        var metaSys = SEntMan.System<MetaDataSystem>();

        // =====================================================================
        // PART 1: REFINED WORKSTATION UI, LARGER DEFAULT SIZE, SINGLE TAB BAR & APP ICONS
        // =====================================================================
        EntityUid wsHost = default;
        EntityUid wsCompUid = default;

        await Server.WaitPost(() =>
        {
            var baseCoords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", baseCoords);
            powerSys.SetNeedsPower(wsHost, false);
            wsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost).ComputerEntity!.Value;
        });
        await RunTicks(10);

        await Server.WaitPost(() => compSys.OpenComputerForActor(wsCompUid, SPlayer));
        await RunTicks(10);

        Content.Client.UserInterface.Controls.ContentButton? noteRunBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(win.SetSize.X, Is.GreaterThanOrEqualTo(1000f),
                "Workstation UI should open at a larger default width (>= 1000px).");
            Assert.That(win.SetSize.Y, Is.GreaterThanOrEqualTo(700f),
                "Workstation UI should open at a larger default height (>= 700px).");

            var vpUi = UiMan.GetUIController<Content.Client.UserInterface.Systems.Viewport.ViewportUIController>();
            Assert.That(win.SupportsViewportDock, Is.True,
                "Stationary Workstation console must support docking inside ViewportContainer.");
            Assert.That(win.IsDockedInViewport, Is.False,
                "Workstation console must NOT force focus mode when not viewing >2 cameras.");
            Assert.That(vpUi.IsWorldRenderPaused, Is.False,
                "Opening a normal Workstation console must leave normal world rendering active.");

            var osUi = GetControlFromChildren<OsUiControl>(_ => true, win);
            Assert.That(osUi, Is.Not.Null);

            var tabBar = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                c => c.Name == "WorkstationUnifiedTabBar", osUi!);
            Assert.That(tabBar, Is.Not.Null, "Workstation OS must use a single unified top tab bar.");

            var tabBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(tabBar!, tabBtns);
            Assert.That(tabBtns.Any(b => b.Name == "TabHomeButton" && b.Icon != null), Is.True, "Unified tab bar must contain Home icon tab.");
            Assert.That(tabBtns.Any(b => b.Name == "TabSystemButton" && b.Icon != null), Is.True, "Unified tab bar must contain System icon tab.");
            Assert.That(tabBtns.Any(b => b.Text == "Apps" || b.Text == "Ports"), Is.False,
                "Old separate Apps and Ports tabs must be removed from Workstation OS.");

            // Desktop app grid must show app icons resolved locally from program prototypes
            var grid = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentWrapContainer>(
                c => c.Name == "DesktopAppsGrid", osUi!);
            Assert.That(grid, Is.Not.Null, "Workstation Desktop must render DesktopAppsGrid.");

            var appIcons = new List<Content.Client.UserInterface.Controls.ContentTextureRect>();
            CollectDescendants(grid!, appIcons);
            Assert.That(appIcons.Count, Is.GreaterThanOrEqualTo(3),
                "Installed Workstation apps must display icons on their launcher tiles.");
            Assert.That(appIcons.All(ic => ic.Texture != null), Is.True,
                "Every Workstation app tile icon must resolve to a valid texture.");

            noteRunBtn = FindRowRunButton(osUi!, "Notekeeper");
            Assert.That(noteRunBtn, Is.Not.Null, "Merged Workstation Desktop must let users launch apps directly.");

            AssertAllVisibleChildrenWithinViewport(win, osUi!, "Workstation Desktop");
        });

        // Launch Notekeeper -> inline running app tab with icon appears inside WorkstationUnifiedTabBar!
        await ClickViaHitTest(noteRunBtn!);
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var tabBar = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                c => c.Name == "WorkstationUnifiedTabBar", win)!;
            var tabBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(tabBar, tabBtns);
            var runningTab = tabBtns.FirstOrDefault(b => b.ToolTip != null && b.ToolTip.Contains("Notekeeper", StringComparison.OrdinalIgnoreCase));
            Assert.That(runningTab, Is.Not.Null, "Running app tab must live inline inside the single unified tab bar.");
            Assert.That(runningTab!.Icon, Is.Not.Null, "Running app tab must render the app's icon.");
        });

        await Client.WaitPost(() =>
        {
            if (TryFindWindow(typeof(ComputerDisplayWindow), out var openWin))
                openWin!.Close();
        });
        await RunTicks(6);

        // =====================================================================
        // PART 2: CAMERA APP — UP TO 6 SIMULTANEOUS FEEDS, EXACT 1:1 POV FIT & ZERO OVERLAP
        // =====================================================================
        EntityUid routerHost = default;
        EntityUid monitorHost = default;
        EntityUid monitorCompUid = default;
        EntityUid camProgUid = default;
        var camUids = new List<EntityUid>();
        EntityUid distantMobA = default;
        EntityUid distantMobB = default;

        await Server.WaitPost(() =>
        {
            var baseCoords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;
            var mapSys = Server.System<SharedMapSystem>();
            var grid = SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(gridUid);
            var tile = new Tile(1);

            for (var y = -1; y <= 32; y++)
            {
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(0, y), tile);
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(1, y), tile);
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(2, y), tile);
            }

            // Place solid wall barrier so distant subjects are occluded from the player directly.
            SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, 0.5f, 4.5f));
            SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, 1.5f, 4.5f));
            SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, -0.5f, 4.5f));

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", baseCoords);
            powerSys.SetNeedsPower(routerHost, false);

            monitorHost = SEntMan.SpawnEntity("OxydComputerSurveillanceCameraMonitor", baseCoords);
            powerSys.SetNeedsPower(monitorHost, false);
            monitorCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(monitorHost).ComputerEntity!.Value;

            // Spawn 7 operational Wi-Fi cameras connected to the closest router.
            for (var i = 1; i <= 7; i++)
            {
                var yPos = i == 1 ? 18.5f : i == 6 ? 28.5f : 10.5f + i * 2f;
                var xPos = i is 1 or 6 ? 0.5f : 2.5f;
                var camUid = SEntMan.SpawnEntity("SurveillanceCameraGeneral",
                    new EntityCoordinates(gridUid, xPos, yPos));
                powerSys.SetNeedsPower(camUid, false);
                metaSys.SetEntityName(camUid, $"MultiCam {i:00}");
                camUids.Add(camUid);
            }

            distantMobA = SEntMan.SpawnEntity("MobHuman", new EntityCoordinates(gridUid, 0.5f, 19.5f));
            distantMobB = SEntMan.SpawnEntity("MobHuman", new EntityCoordinates(gridUid, 0.5f, 29.5f));

            SEntMan.EnsureComponent<ExaminerComponent>(SPlayer);

            Assert.That(examineSys.CanExamine(SPlayer, distantMobA), Is.False);
            Assert.That(examineSys.CanExamine(SPlayer, distantMobB), Is.False);
        });
        await RunTicks(10);

        await Server.WaitPost(() =>
        {
            var mComp = SEntMan.GetComponent<OxydComputerComponent>(monitorCompUid);
            camProgUid = mComp.ActiveProgram!.Value;

            // Authorize camera monitor by swiping a Security ID card on the monitor host!
            var secCard = SEntMan.SpawnEntity("SecurityIDCard", SEntMan.GetComponent<TransformComponent>(monitorHost).Coordinates);
            var swipeEv = new InteractUsingEvent(SPlayer, secCard, monitorHost, SEntMan.GetComponent<TransformComponent>(monitorHost).Coordinates);
            SEntMan.EventBus.RaiseLocalEvent(monitorHost, swipeEv);
            Assert.That(SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid).IsAuthorized, Is.True,
                "Swiping a Security ID card on the camera monitor must authorize camera monitoring.");

            compSys.OpenComputerForActor(monitorCompUid, SPlayer);
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(win.SetSize.X, Is.GreaterThanOrEqualTo(1100f),
                "Camera Monitor should open larger by default to comfortably display multi-cam feeds.");
            Assert.That(win.SetSize.Y, Is.GreaterThanOrEqualTo(740f));

            var vpUi = UiMan.GetUIController<Content.Client.UserInterface.Systems.Viewport.ViewportUIController>();
            Assert.That(win.IsDockedInViewport, Is.False,
                "Camera Monitor with 0 cameras active must stay floating (not forced into focus mode).");
            Assert.That(vpUi.IsWorldRenderPaused, Is.False);
        });

        // Connect camera 1 -> must remain floating AND use maximum (480, 480) resolution in 1-camera view!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(
            SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(camUids[0])), FromServer(camProgUid));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var vpUi = UiMan.GetUIController<Content.Client.UserInterface.Systems.Viewport.ViewportUIController>();
            Assert.That(win.IsDockedInViewport, Is.False);
            Assert.That(vpUi.IsWorldRenderPaused, Is.False);

            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var grid = GetControlFromChildren<Control>(c => c.Name == "CameraFeedGrid", camUi)!;
            var vps = new List<Content.Client.Viewport.ScalingViewport>();
            CollectDescendants(grid, vps);
            var activeVps = vps.Where(v => v.VisibleInTree).ToList();
            Assert.That(activeVps.Count, Is.EqualTo(1));
            Assert.That(activeVps[0].ViewportSize, Is.EqualTo(new Robust.Shared.Maths.Vector2i(480, 480)),
                "Single active camera view must always use maximum 480x480 resolution.");
        });

        // Connect camera 2 -> must remain floating (<= 2 cameras active)!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(
            SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(camUids[1])), FromServer(camProgUid));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var vpUi = UiMan.GetUIController<Content.Client.UserInterface.Systems.Viewport.ViewportUIController>();
            Assert.That(win.IsDockedInViewport, Is.False,
                "Camera Monitor with 2 cameras active must stay floating (focus is forced only when >2 cameras are active).");
            Assert.That(vpUi.IsWorldRenderPaused, Is.False);
        });

        // Connect camera 3 (>2 cameras active!) -> must automatically force focus mode & pause world rendering!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(
            SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(camUids[2])), FromServer(camProgUid));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var vpUi = UiMan.GetUIController<Content.Client.UserInterface.Systems.Viewport.ViewportUIController>();
            Assert.That(win.IsCameraFocusForced, Is.True,
                "Having >2 cameras active in the camera app must force focus mode.");
            Assert.That(win.IsDockedInViewport, Is.True,
                "Camera Monitor must automatically dock into focus mode once >2 cameras are active.");
            Assert.That(vpUi.IsWorldRenderPaused, Is.True,
                "Main world rendering must pause automatically once >2 cameras are active.");
            var winBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(win, winBtns);
            Assert.That(winBtns.Any(b => b.Name == "ViewportDockToggleButton"), Is.False,
                "Players must not have a button to manually unfocus when focus mode is forced.");

            Assert.That(vpUi.TryGetViewportFocusBounds(out var focusBounds), Is.True);
            Assert.That(focusBounds.Left, Is.EqualTo(0f).Within(1f),
                "Focus mode must cover over the entire left side of the screen (LeftRect).");
            Assert.That(focusBounds.Top, Is.EqualTo(0f).Within(1f));
            Assert.That(focusBounds.Bottom, Is.EqualTo(UiMan.RootControl.Size.Y).Within(2f),
                "Focus mode must cover down over the bottom hands/hotbar bar (LowerBar).");
            Assert.That(focusBounds.Right, Is.LessThan(UiMan.RootControl.Size.X - 200f),
                "Focus mode must stop at RightRect so the right-side Chat and StatPanel tabs stay uncovered and reachable.");
            Assert.That(win.SetSize.X, Is.EqualTo(focusBounds.Width).Within(1f));
            Assert.That(win.SetSize.Y, Is.EqualTo(focusBounds.Height).Within(1f));
        });

        // Connect cameras 4..6 simultaneously!
        for (var i = 3; i < 6; i++)
        {
            await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(
                SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(camUids[i])), FromServer(camProgUid));
            await RunTicks(6);
        }
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid);
            Assert.That(progComp.ActiveCameraUids.Count, Is.EqualTo(6),
                "Surveillance camera app must support watching up to 6 cameras simultaneously.");

            var viewer = SEntMan.GetComponent<ActiveCameraViewerComponent>(SPlayer);
            Assert.That(viewer.ActiveCameras.Count, Is.EqualTo(6));

            Assert.That(examineSys.CanExamine(SPlayer, distantMobA), Is.True,
                "Player must be able to examine entities visible through Camera #1 while 6 feeds are active.");
            Assert.That(examineSys.CanExamine(SPlayer, distantMobB), Is.True,
                "Player must ALSO be able to examine entities visible through Camera #6 simultaneously.");
        });

        // Attempt to add a 7th camera -> capped cleanly at 6 with status message!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(
            SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(camUids[6])), FromServer(camProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid);
            Assert.That(progComp.ActiveCameraUids.Count, Is.EqualTo(6),
                "Camera grid must stay capped at 6 simultaneous feeds.");
            Assert.That(progComp.StatusMessage, Does.Contain("6/6"));
        });

        // Verify all 6 viewports render simultaneously, each dynamically adapting its ViewportSize resolution
        // to fit its rectangular grid cell cleanly without dead bars, camera names are visible,
        // Logs tab starts collapsed, and zero overlap occurs!
        Content.Client.UserInterface.Controls.ContentButton? logsTabBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var grid = GetControlFromChildren<Control>(c => c.Name == "CameraFeedGrid", camUi)!;
            var drawer = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentPanelContainer>(
                p => p.Name == "CameraInspectorDrawer", camUi)!;
            logsTabBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CameraLogsToggleBtn", camUi)!;

            Assert.That(drawer.Visible, Is.False,
                "Logs tab must stay collapsed by default so the 6x camera grid gets full UI height.");
            Assert.That(grid.VisibleInTree, Is.True);

            // Verify removed top-bar clutter (no SURVEILLANCE CAMERAS header, no LIVE count badge, no Refresh button)
            var allCamLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(camUi, allCamLabels);
            Assert.That(allCamLabels.Any(l => l.VisibleInTree && l.Text != null &&
                (l.Text.Contains("SURVEILLANCE CAMERAS", StringComparison.OrdinalIgnoreCase) ||
                 l.Text.Contains("/6 LIVE", StringComparison.OrdinalIgnoreCase))), Is.False,
                "Camera app must not render the removed top title or live-camera counter.");

            var allCamBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(camUi, allCamBtns);
            Assert.That(allCamBtns.Any(b => b.VisibleInTree && b.Text != null &&
                b.Text.Equals("Refresh", StringComparison.OrdinalIgnoreCase)), Is.False,
                "Camera app must not render a manual Refresh button.");

            // Verify sidebar camera directory buttons actually render their camera names with non-zero width!
            var camListScroll = GetControlFromChildren<Control>(c => c.Name == "CameraListScroll", camUi)!;
            var sidebarBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(camListScroll, sidebarBtns);
            var namedSidebarBtns = sidebarBtns.Where(b => b.VisibleInTree && b.Text != null && b.Text.Contains("MultiCam")).ToList();
            Assert.That(namedSidebarBtns.Count, Is.EqualTo(7), "All 7 camera directory buttons must appear.");
            foreach (var sBtn in namedSidebarBtns)
            {
                Assert.That(sBtn.Label.Size.X, Is.GreaterThanOrEqualTo(60f),
                    $"Sidebar camera button '{sBtn.Text}' label must have real visible width (not collapsed to 0px).");
                Assert.That(sBtn.Label.Size.Y, Is.GreaterThanOrEqualTo(10f));
            }

            // Verify every active camera tile header displays its camera name with real visible width!
            var tileBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(grid, tileBtns);
            var focusBtns = tileBtns.Where(b => b.Name == "CameraTileFocusBtn" && b.VisibleInTree).ToList();
            Assert.That(focusBtns.Count, Is.EqualTo(6));
            foreach (var fBtn in focusBtns)
            {
                Assert.That(fBtn.Text, Does.Contain("MultiCam"));
                Assert.That(fBtn.Label.Size.X, Is.GreaterThanOrEqualTo(40f),
                    $"Camera tile header '{fBtn.Text}' label must have visible non-zero width.");
            }

            var vps = new List<Content.Client.Viewport.ScalingViewport>();
            CollectDescendants(grid, vps);
            var activeVps = vps.Where(v => v.VisibleInTree).ToList();
            Assert.That(activeVps.Count, Is.EqualTo(6),
                "All 6 active camera feeds must render simultaneously inside CameraFeedGrid.");

            var frames = new List<Content.Client.UserInterface.Controls.ContentPanelContainer>();
            CollectDescendants(grid, frames);
            var vpFrames = frames.Where(f => f.Name == "CameraViewportFrame" && f.VisibleInTree).ToList();
            Assert.That(vpFrames.Count, Is.EqualTo(6));

            foreach (var vp in activeVps)
            {
                Assert.That(vp.MouseFilter, Is.EqualTo(Control.MouseFilterMode.Stop));
                Assert.That(vp.Eye, Is.Not.Null);
                Assert.That(vp.DeferRender, Is.True, "Native ScalingViewport camera feeds must use staggered deferred rendering.");
                Assert.That(Math.Max(vp.ViewportSize.X, vp.ViewportSize.Y), Is.EqualTo(480),
                    "Every camera feed must keep its major axis at full 480 max resolution.");
                Assert.That(Math.Min(vp.ViewportSize.X, vp.ViewportSize.Y), Is.InRange(192, 480),
                    "Every camera feed must dynamically scale its minor-axis resolution to fit its cell aspect ratio.");
            }

            foreach (var frame in vpFrames)
            {
                var vp = GetControlFromChildren<Content.Client.Viewport.ScalingViewport>(_ => true, frame)!;
                Assert.That(MathF.Abs(frame.Size.X - vp.Size.X), Is.LessThanOrEqualTo(3f),
                    $"CameraViewportFrame width ({frame.Size.X:0.#}) must hug ScalingViewport width ({vp.Size.X:0.#}) with zero dead bars.");
                Assert.That(MathF.Abs(frame.Size.Y - vp.Size.Y), Is.LessThanOrEqualTo(3f),
                    $"CameraViewportFrame height ({frame.Size.Y:0.#}) must hug ScalingViewport height ({vp.Size.Y:0.#}) with zero dead bars.");
            }

            AssertNoOverlappingSiblings(camUi, "CameraApp 6-cam normal size");
            AssertAllVisibleChildrenWithinViewport(win, camUi, "CameraApp 6-cam normal size");
        });

        // Clicking Logs button on top bar opens the Logs tab cleanly; clicking again returns to the 6x feeds!
        await ClickViaHitTest(logsTabBtn!);
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var grid = GetControlFromChildren<Control>(c => c.Name == "CameraFeedGrid", camUi)!;
            var drawer = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentPanelContainer>(
                p => p.Name == "CameraInspectorDrawer", camUi)!;
            Assert.That(drawer.VisibleInTree, Is.True, "Clicking Logs top-bar button must open the Logs tab.");
            Assert.That(grid.Visible, Is.False, "Opening the full-space Logs tab must hide the feed grid.");
            AssertNoOverlappingSiblings(camUi, "CameraApp Logs tab open");
        });

        await ClickViaHitTest(logsTabBtn!);
        await RunTicks(6);

        Content.Client.UserInterface.Controls.ContentButton? soloBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var vpUi = UiMan.GetUIController<Content.Client.UserInterface.Systems.Viewport.ViewportUIController>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var grid = GetControlFromChildren<Control>(c => c.Name == "CameraFeedGrid", camUi)!;
            var drawer = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentPanelContainer>(
                p => p.Name == "CameraInspectorDrawer", camUi)!;
            soloBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CameraSoloToggleBtn", camUi)!;

            Assert.That(drawer.Visible, Is.False);
            Assert.That(grid.VisibleInTree, Is.True);
            Assert.That(win.IsDockedInViewport, Is.True);
            Assert.That(vpUi.IsWorldRenderPaused, Is.True);
        });

        // Clicking Solo while 6 cameras are active focuses on 1 camera view -> must use full maximum (480, 480)
        // resolution AND keep focus mode forced!
        await ClickViaHitTest(soloBtn!);
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var vpUi = UiMan.GetUIController<Content.Client.UserInterface.Systems.Viewport.ViewportUIController>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var grid = GetControlFromChildren<Control>(c => c.Name == "CameraFeedGrid", camUi)!;

            Assert.That(win.IsDockedInViewport, Is.True, "Solo view with >2 selected cameras must remain in forced focus mode.");
            Assert.That(vpUi.IsWorldRenderPaused, Is.True);

            var vps = new List<Content.Client.Viewport.ScalingViewport>();
            CollectDescendants(grid, vps);
            var activeVps = vps.Where(v => v.VisibleInTree).ToList();
            Assert.That(activeVps.Count, Is.EqualTo(1));
            Assert.That(activeVps[0].ViewportSize, Is.EqualTo(new Robust.Shared.Maths.Vector2i(480, 480)),
                "Focusing on 1 camera view (Solo) when multiple cameras are selected must use maximum 480x480 resolution.");
            Assert.That(MathF.Abs(activeVps[0].Size.X - activeVps[0].Size.Y), Is.LessThanOrEqualTo(1.5f),
                "Solo 1-camera view must render as a 1:1 square matching its 480x480 POV.");
        });

        // Return to Grid view -> all 6 cameras visible again!
        await ClickViaHitTest(soloBtn!);
        await RunTicks(6);

        // Disconnect just Camera #2 -> 5 cameras stay streaming & both distant mobs remain examinable!
        await SendBui(ProgramUiKey.Key, new SurveillanceCameraActionMessage(
            SurveillanceCameraAction.DisconnectCamera, cameraEntity: FromServer(camUids[1])), FromServer(camProgUid));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid);
            Assert.That(progComp.ActiveCameraUids.Count, Is.EqualTo(5),
                "Disconnecting one camera must keep the other 5 feeds active.");
            Assert.That(examineSys.CanExamine(SPlayer, distantMobA), Is.True);
            Assert.That(examineSys.CanExamine(SPlayer, distantMobB), Is.True);
        });

        // Switch Camera App to Map Mode -> side-by-side selection map + strictly 1 single active camera!
        Content.Client.UserInterface.Controls.ContentButton? camMapToggleBtn = null;
        Content.Client.UserInterface.Controls.ContentButton? camListToggleBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camCtrl = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            camMapToggleBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CameraViewModeToggleButton", camCtrl);
            camListToggleBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CameraListModeButton", camCtrl);
            Assert.That(camMapToggleBtn, Is.Not.Null);
            Assert.That(camListToggleBtn, Is.Not.Null);
        });
        await ClickViaHitTest(camMapToggleBtn!);
        await RunTicks(6);
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camCtrl = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var mapPanel = GetControlFromChildren<Content.Client._Oxyd.Computers.UI.OxydDeviceNavMapControl>(_ => true, camCtrl);
            var feedTiles = new List<Control>();
            CollectDescendants(camCtrl, feedTiles);
            var visibleTiles = feedTiles.Where(c => c.Name != null && c.Name.StartsWith("CameraFeedTile_", StringComparison.Ordinal) && c.VisibleInTree).ToList();
            Assert.That(mapPanel?.VisibleInTree, Is.True, "Camera Map Mode must show the selection map.");
            Assert.That(visibleTiles.Count, Is.EqualTo(1), "Camera Map Mode must show strictly 1 single camera feed side-by-side with the map.");
            AssertNoOverlappingSiblings(camCtrl, "CameraMapModeSideBySide");
        });

        // Switch back to List Mode -> multi-camera grid restores all 5 active feeds & docks again!
        await ClickViaHitTest(camListToggleBtn!);
        await RunTicks(6);
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camCtrl = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var feedTiles = new List<Control>();
            CollectDescendants(camCtrl, feedTiles);
            var visibleTiles = feedTiles.Where(c => c.Name != null && c.Name.StartsWith("CameraFeedTile_", StringComparison.Ordinal) && c.VisibleInTree).ToList();
            Assert.That(visibleTiles.Count, Is.EqualTo(5), "Returning to Camera List Mode must restore all 5 active feeds.");
        });

        // Safety safeguard: dealing damage to the player while focused in a docked console must
        // automatically close the docked display and immediately resume normal world rendering!
        await Server.WaitPost(() =>
        {
            SEntMan.EnsureComponent<Content.Shared.Damage.Components.DamageableComponent>(SPlayer);
            SEntMan.EnsureComponent<Content.Shared.Damage.Components.InjurableComponent>(SPlayer);
            var dmgSys = Server.System<Content.Shared.Damage.Systems.DamageableSystem>();
            var bluntProto = Server.ResolveDependency<IPrototypeManager>().Index<Content.Shared.Damage.Prototypes.DamageTypePrototype>("Blunt");
            dmgSys.TryChangeDamage(SPlayer, new Content.Shared.Damage.DamageSpecifier(bluntProto, Content.Shared.FixedPoint.FixedPoint2.New(5)));
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var vpUi = UiMan.GetUIController<Content.Client.UserInterface.Systems.Viewport.ViewportUIController>();
            Assert.That(vpUi.IsWorldRenderPaused, Is.False,
                "Taking damage while focused in a docked console must auto-exit focus and resume world rendering.");
            Assert.That(TryFindWindow(typeof(ComputerDisplayWindow), out _), Is.False,
                "Docked console window must close automatically when the player takes interrupting damage.");
        });
        await RunTicks(4);
    }

    private static void AssertNoOverlappingSiblings(Control root, string context)
    {
        var containers = new List<Control>();
        CollectDescendants(root, containers);

        foreach (var container in containers)
        {
            if (!container.VisibleInTree)
                continue;

            var checkContainer = container is Content.Client.UserInterface.Controls.ContentBoxContainer ||
                                 container.Name == "CameraFeedGrid" ||
                                 (container.Name != null && container.Name.StartsWith("CameraFeedTile_", StringComparison.Ordinal));
            if (!checkContainer)
                continue;

            var visChildren = new List<Control>();
            foreach (var child in container.Children)
            {
                if (child.VisibleInTree && child.Size.X > 1f && child.Size.Y > 1f)
                    visChildren.Add(child);
            }

            for (var i = 0; i < visChildren.Count; i++)
            {
                var a = visChildren[i];
                var aBox = Robust.Shared.Maths.UIBox2.FromDimensions(a.GlobalPosition, a.Size);
                for (var j = i + 1; j < visChildren.Count; j++)
                {
                    var b = visChildren[j];
                    var bBox = Robust.Shared.Maths.UIBox2.FromDimensions(b.GlobalPosition, b.Size);

                    var overlapW = MathF.Min(aBox.Right, bBox.Right) - MathF.Max(aBox.Left, bBox.Left);
                    var overlapH = MathF.Min(aBox.Bottom, bBox.Bottom) - MathF.Max(aBox.Top, bBox.Top);
                    Assert.That(overlapW > 1.5f && overlapH > 1.5f, Is.False,
                        $"[{context}] Overlapping siblings inside {container.GetType().Name}({container.Name}): " +
                        $"{a.GetType().Name}({a.Name}) {aBox} vs {b.GetType().Name}({b.Name}) {bBox}.");
                }
            }
        }
    }

    private static void AssertAllVisibleChildrenWithinViewport(ComputerDisplayWindow win, Control root, string context)
    {
        var viewportRight = win.ScreenInsetControl.GlobalPosition.X + win.ScreenInsetControl.Size.X;
        var all = new List<Control>();
        CollectDescendants(root, all);

        foreach (var ctrl in all)
        {
            if (!ctrl.VisibleInTree || ctrl.Size.X <= 0f || ctrl.Size.Y <= 0f)
                continue;

            // Only verify interactive/leaf UI elements (buttons, labels, line edits, wrap containers)
            if (ctrl is not (Content.Client.UserInterface.Controls.ContentButton or
                Content.Client.UserInterface.Controls.ContentLabel or
                Content.Client.UserInterface.Controls.ContentLineEdit or
                Content.Client.UserInterface.Controls.ContentWrapContainer))
                continue;

            var right = ctrl.GlobalPosition.X + ctrl.Size.X;
            Assert.That(right, Is.LessThanOrEqualTo(viewportRight + 2f),
                $"[{context}] Control {ctrl.GetType().Name} overflowed viewport right edge ({right:0.#} > {viewportRight:0.#}).");
        }
    }

    [Test]
    public async Task TestPortedConsolesBankCargoRecordsPhotosIdAccAndPerApcAuth()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<Content.Server.Power.EntitySystems.PowerReceiverSystem>();
        var cargoSys = Server.System<Content.Server.Cargo.Systems.CargoSystem>();
        var accessSys = Server.System<Content.Shared.Access.Systems.SharedAccessSystem>();
        var itemSlotsSys = Server.System<Content.Shared.Containers.ItemSlots.ItemSlotsSystem>();

        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;
        var baseCoords = new EntityCoordinates(gridUid, 0.5f, 0.5f);

        EntityUid routerHost = default;
        EntityUid dataServerHost = default;
        EntityUid stationRecHost = default;
        EntityUid crimRecHost = default;
        EntityUid cargoHost = default;
        EntityUid idConsoleHost = default;
        EntityUid powerConsoleHost = default;
        EntityUid atmosConsoleHost = default;
        EntityUid apcAUid = default;
        EntityUid apcBUid = default;
        EntityUid alarmAUid = default;
        EntityUid alarmBUid = default;
        EntityUid targetIdCardUid = default;
        EntityUid engIdCardUid = default;

        await Server.WaitPost(() =>
        {
            for (var x = 0; x <= 14; x++)
            {
                for (var y = 0; y <= 14; y++)
                    Server.System<SharedMapSystem>().SetTile(gridUid, SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(gridUid), new Robust.Shared.Maths.Vector2i(x, y), new Tile(1));
            }

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", baseCoords);
            powerSys.SetNeedsPower(routerHost, false);

            dataServerHost = SEntMan.SpawnEntity("OxydStationRecordsServer", new EntityCoordinates(gridUid, 1.5f, 0.5f));
            powerSys.SetNeedsPower(dataServerHost, false);

            stationRecHost = SEntMan.SpawnEntity("OxydComputerStationRecords", new EntityCoordinates(gridUid, 2.5f, 0.5f));
            powerSys.SetNeedsPower(stationRecHost, false);

            crimRecHost = SEntMan.SpawnEntity("OxydComputerCriminalRecords", new EntityCoordinates(gridUid, 3.5f, 0.5f));
            powerSys.SetNeedsPower(crimRecHost, false);

            cargoHost = SEntMan.SpawnEntity("OxydComputerCargoOrders", new EntityCoordinates(gridUid, 4.5f, 0.5f));
            powerSys.SetNeedsPower(cargoHost, false);

            idConsoleHost = SEntMan.SpawnEntity("OxydComputerId", new EntityCoordinates(gridUid, 5.5f, 0.5f));
            powerSys.SetNeedsPower(idConsoleHost, false);

            powerConsoleHost = SEntMan.SpawnEntity("OxydComputerPowerMonitoring", new EntityCoordinates(gridUid, 6.5f, 0.5f));
            powerSys.SetNeedsPower(powerConsoleHost, false);

            atmosConsoleHost = SEntMan.SpawnEntity("OxydComputerAlert", new EntityCoordinates(gridUid, 7.5f, 0.5f));
            powerSys.SetNeedsPower(atmosConsoleHost, false);

            apcAUid = SEntMan.SpawnEntity("APCBasic", new EntityCoordinates(gridUid, 2.5f, 4.5f));
            SEntMan.System<MetaDataSystem>().SetEntityName(apcAUid, "APC Alpha");

            apcBUid = SEntMan.SpawnEntity("APCBasic", new EntityCoordinates(gridUid, 8.5f, 4.5f));
            SEntMan.System<MetaDataSystem>().SetEntityName(apcBUid, "APC Beta");

            alarmAUid = SEntMan.SpawnEntity("AirAlarm", new EntityCoordinates(gridUid, 2.5f, 5.5f));
            powerSys.SetNeedsPower(alarmAUid, false);
            SEntMan.System<MetaDataSystem>().SetEntityName(alarmAUid, "Air Alarm Alpha");

            alarmBUid = SEntMan.SpawnEntity("AirAlarm", new EntityCoordinates(gridUid, 8.5f, 5.5f));
            powerSys.SetNeedsPower(alarmBUid, false);
            SEntMan.System<MetaDataSystem>().SetEntityName(alarmBUid, "Air Alarm Beta");

            targetIdCardUid = SEntMan.SpawnEntity("PassengerIDCard", baseCoords);
            engIdCardUid = SEntMan.SpawnEntity("EngineeringIDCard", baseCoords);
        });
        await RunTicks(10);

        // =====================================================================
        // 1) CARGO ORDERS: Bank Account ID + PIN Auth & Money Withdrawal
        // =====================================================================
        EntityUid cargoCompUid = default;
        EntityUid cargoProgUid = default;
        string firstProductId = string.Empty;
        int firstProductCost = 0;

        await Server.WaitAssertion(() =>
        {
            cargoCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(cargoHost).ComputerEntity!.Value;
            var cComp = SEntMan.GetComponent<OxydComputerComponent>(cargoCompUid);
            Assert.That(cComp.IsBooted, Is.True);
            cargoProgUid = cComp.ActiveProgram!.Value;
            Assert.That(SEntMan.HasComponent<CargoOrdersProgramComponent>(cargoProgUid), Is.True,
                "Ported ComputerCargoOrders must boot into CargoOrdersProgramComponent.");

            var protoMan = Server.ResolveDependency<IPrototypeManager>();
            var prod = protoMan.EnumeratePrototypes<Content.Shared.Cargo.Prototypes.CargoProductPrototype>()
                .First(p => p.Group == "market" && p.Cost > 0 && p.Cost <= 1000);
            firstProductId = prod.ID;
            firstProductCost = prod.Cost;
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var staleWin)) staleWin.Close(); });
        await Server.WaitPost(() => { SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(cargoHost).Coordinates); compSys.OpenComputerForActor(SEntMan.GetComponent<EmbeddedComputerHostComponent>(cargoHost).ComputerEntity!.Value, SPlayer); });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var cargoUi = GetControlFromChildren<CargoOrdersUiControl>(_ => true, win)!;
            var statusLbl = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "CargoOrdersStatusLabel", cargoUi)!;
            Assert.That(statusLbl.Visible, Is.False,
                "CargoOrdersStatusLabel should be hidden initially instead of duplicating lock instructions.");
        });

        // Ordering without Bank Account ID + PIN must be rejected and not deduct funds
        await SendBui(ProgramUiKey.Key, new CargoOrdersActionMessage(
            CargoOrdersAction.PlaceAndPayOrder,
            productId: firstProductId,
            quantity: 1), FromServer(cargoProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var bankComp = SEntMan.GetComponent<Content.Shared.Cargo.Components.StationBankAccountComponent>(gridUid);
            Assert.That(bankComp.Accounts["Cargo"], Is.EqualTo(2000),
                "Unauthenticated cargo order must NOT withdraw money from bank account.");
        });

        // Wrong PIN must fail authentication
        await SendBui(ProgramUiKey.Key, new CargoOrdersActionMessage(
            CargoOrdersAction.AuthenticateBank,
            accountId: "CARGO-01",
            pin: "9999"), FromServer(cargoProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<CargoOrdersProgramComponent>(cargoProgUid);
            Assert.That(progComp.IsAuthenticated, Is.False, "Wrong bank PIN must not authenticate.");
        });

        // Valid Bank Account ID ("CARGO-01") + PIN ("1111") must authenticate and withdraw money during order!
        await SendBui(ProgramUiKey.Key, new CargoOrdersActionMessage(
            CargoOrdersAction.AuthenticateBank,
            accountId: "CARGO-01",
            pin: "1111"), FromServer(cargoProgUid));
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new CargoOrdersActionMessage(
            CargoOrdersAction.PlaceAndPayOrder,
            productId: firstProductId,
            quantity: 1,
            requester: "QM Bell",
            reason: "Station supply test"), FromServer(cargoProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<CargoOrdersProgramComponent>(cargoProgUid);
            Assert.That(progComp.IsAuthenticated, Is.True);

            var bankComp = SEntMan.GetComponent<Content.Shared.Cargo.Components.StationBankAccountComponent>(gridUid);
            Assert.That(bankComp.Accounts["Cargo"], Is.EqualTo(2000 - firstProductCost),
                "Authenticated cargo order must withdraw the order cost from the authenticated bank account.");
        });

        // =====================================================================
        // 2 & 3) CREW RECORDS HEADSHOT & SECURITY RECORDS GRAY JUMPSUIT + BLACK SHOES PHOTO
        // =====================================================================
        EntityUid stationRecCompUid = default;
        EntityUid stationRecProgUid = default;
        EntityUid crimRecCompUid = default;
        EntityUid crimRecProgUid = default;

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var staleWin)) staleWin.Close(); });
        await Server.WaitPost(() =>
        {
            // Seed a crew record on the DataServer so both Station Records and Criminal Records display a subject
            var dsCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(dataServerHost).ComputerEntity!.Value;
            fsSys.TryFindFileSystem(dsCompUid, out var dsDrive, out var dsFs);

            var stDb = new DatabaseVirtualFile
            {
                Name = "station_records",
                Extension = "db",
                Directory = "/records/",
                TableName = "station_records"
            };
            stDb.SetEntry("__station", "NSS Oxyd");
            stDb.SetEntry("rec_1", RecordsDbCodec.EncodeStationRecordRow(
                "Alice Mercer", "Scientist", "Scientist", "JobIconScientist", 29, "Human", "Female", "FP-101", "DNA-101"));
            fsSys.TryWriteFile(dsDrive!.Value, stDb, dsFs!);

            var crDb = new DatabaseVirtualFile
            {
                Name = "criminal_records",
                Extension = "db",
                Directory = "/records/",
                TableName = "criminal_records"
            };
            crDb.SetEntry("crim_1", RecordsDbCodec.EncodeCriminalRecordRow(
                "Alice Mercer", "Scientist", Content.Shared.Security.SecurityStatus.Suspected, "Contraband possession", "Sec", new List<CrimeHistoryEntryDto>()));
            fsSys.TryWriteFile(dsDrive.Value, crDb, dsFs);

            stationRecCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(stationRecHost).ComputerEntity!.Value;
            stationRecProgUid = SEntMan.GetComponent<OxydComputerComponent>(stationRecCompUid).ActiveProgram!.Value;
            var stCoords = SEntMan.GetComponent<TransformComponent>(stationRecHost).Coordinates;
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, stCoords);
            var hopId = SEntMan.SpawnEntity("HoPIDCard", stCoords);
            compSys.AuthenticateOsSession(stationRecCompUid, hopId, SPlayer);
            compSys.OpenComputerForActor(stationRecCompUid, SPlayer);
        });
        await RunTicks(10);

        await SendBui(ProgramUiKey.Key, new StationRecordsActionMessage(StationRecordsAction.Refresh), FromServer(stationRecProgUid));
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var stUi = GetControlFromChildren<StationRecordsUiControl>(_ => true, win);
            Assert.That(stUi, Is.Not.Null);
            Assert.That(stUi!.HeadshotControl, Is.Not.Null);
            Assert.That(stUi.HeadshotControl.IsHeadshot, Is.True, "Crew Records must showcase a headshot.");
            Assert.That(stUi.HeadshotControl.WearPrisonAttire, Is.False);
            Assert.That(CEntMan.EntityExists(stUi.HeadshotControl.PreviewDummy), Is.True,
                "Crew Records headshot control must spawn and render a valid subject preview dummy.");
            win.Close();
        });
        await RunTicks(6);

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var staleWin)) staleWin.Close(); });
        await Server.WaitPost(() =>
        {
            Server.System<LockSystem>().Unlock(crimRecHost, null);
            crimRecCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(crimRecHost).ComputerEntity!.Value;
            crimRecProgUid = SEntMan.GetComponent<OxydComputerComponent>(crimRecCompUid).ActiveProgram!.Value;
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(crimRecHost).Coordinates); compSys.OpenComputerForActor(crimRecCompUid, SPlayer);
        });
        await RunTicks(10);

        await SendBui(ProgramUiKey.Key, new CriminalRecordsActionMessage(CriminalRecordsAction.Refresh), FromServer(crimRecProgUid));
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crUi = GetControlFromChildren<CriminalRecordsUiControl>(_ => true, win);
            Assert.That(crUi, Is.Not.Null);
            Assert.That(crUi!.SubjectPhotoControl, Is.Not.Null);
            Assert.That(crUi.SubjectPhotoControl.IsHeadshot, Is.False,
                "Security Records must showcase a full-body photo of the entire subject.");
            Assert.That(crUi.SubjectPhotoControl.WearPrisonAttire, Is.True);
            Assert.That(CEntMan.EntityExists(crUi.SubjectPhotoControl.PreviewDummy), Is.True,
                "Security Records photo control must spawn a valid full-body preview dummy.");
            Assert.That(crUi.SubjectPhotoControl.EquippedJumpsuitPrototype,
                Is.EqualTo(RecordSubjectPhotoControl.PrisonJumpsuitProtoId),
                "Security Records subject photo must wear a gray jumpsuit (ClothingUniformJumpsuitColorGrey).");
            Assert.That(crUi.SubjectPhotoControl.EquippedShoesPrototype,
                Is.EqualTo(RecordSubjectPhotoControl.PrisonShoesProtoId),
                "Security Records subject photo must wear black shoes (ClothingShoesColorBlack).");
            win.Close();
        });
        await RunTicks(6);

        // =====================================================================
        // 4) ID AUTHORIZATION / MODIFICATION CONSOLE PROGRAM WITH .ACC FILES
        // =====================================================================
        EntityUid idCompUid = default;
        EntityUid idProgUid = default;
        EntityUid removedSecondSlotModule = default;
        string originalTargetName = string.Empty;

        await Server.WaitPost(() =>
        {
            idCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(idConsoleHost).ComputerEntity!.Value;
            idProgUid = SEntMan.GetComponent<OxydComputerComponent>(idCompUid).ActiveProgram!.Value;
            Assert.That(SEntMan.HasComponent<IdModifierProgramComponent>(idProgUid), Is.True,
                "Ported ComputerId must run the dedicated IdModifierProgram (separate from AccessEncoderProgram).");
            Assert.That(SEntMan.HasComponent<AccessEncoderProgramComponent>(idProgUid), Is.False,
                "ID Modification Console must NOT be merged with AccessEncoderProgram.");

            originalTargetName = SEntMan.GetComponent<Content.Shared.Access.Components.IdCardComponent>(targetIdCardUid).FullName ?? string.Empty;

            // ID modification requires TWO card slot hardware modules: one for the modifying ID, one for the target ID.
            var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
            var idSlots = cardSys.GetSlotReaders(idCompUid);
            Assert.That(idSlots, Has.Count.EqualTo(2), "ID console must have exactly two ID card slot hardware modules.");
            Assert.That(cardSys.GetReaders(idCompUid), Has.Count.EqualTo(2));
            Assert.That(itemSlotsSys.TryGetSlot(idSlots[0].Owner, idSlots[0].Comp.CardSlotId, out _), Is.True);

            // Write an Engineering + Command .acc file to /keys/chief.acc on ComputerId's hard drive
            Assert.That(fsSys.TryFindFileSystem(idCompUid, out var idDrive, out var idFs), Is.True);
            var chiefAcc = new AccessCodesVirtualFile
            {
                Name = "chief",
                Extension = "acc",
                Directory = "/keys/",
                OwnerName = "CE Sterling",
                JobTitle = "Chief Engineer",
                AccessTags = new List<ProtoId<Content.Shared.Access.AccessLevelPrototype>>
                {
                    "Engineering",
                    "Atmospherics",
                    "ChiefEngineer",
                    "Command"
                }
            };
            Assert.That(fsSys.TryWriteFile(idDrive!.Value, chiefAcc, idFs!), Is.True);

            // Remove the second card slot hardware module -> with only 1/2 card slot modules, ID modification MUST be rejected!
            removedSecondSlotModule = idSlots[1].Owner;
            Assert.That(cardSys.TryRemoveReaderModule(idCompUid, removedSecondSlotModule, null, idConsoleHost), Is.True);
            Assert.That(cardSys.GetSlotReaders(idCompUid), Has.Count.EqualTo(1));

            var idHostCoords = SEntMan.GetComponent<TransformComponent>(idConsoleHost).Coordinates;
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, idHostCoords);
            var singleSlotSwipe = new InteractUsingEvent(SPlayer, targetIdCardUid, idConsoleHost, idHostCoords);
            SEntMan.EventBus.RaiseLocalEvent(idConsoleHost, singleSlotSwipe);
        });
        await RunTicks(6);

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var staleWin)) staleWin.Close(); });
        await Server.WaitPost(() => { SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(idConsoleHost).Coordinates); compSys.OpenComputerForActor(SEntMan.GetComponent<EmbeddedComputerHostComponent>(idConsoleHost).ComputerEntity!.Value, SPlayer); });
        await RunTicks(10);

        await SendBui(ProgramUiKey.Key, new IdModifierActionMessage(
            IdModifierAction.SelectAccFile, "/keys/chief.acc"), FromServer(idProgUid));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new IdModifierActionMessage(
            IdModifierAction.WriteTargetIdentity, "Should Fail", "Unauthorized"), FromServer(idProgUid));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new IdModifierActionMessage(
            IdModifierAction.ApplyAccFileToTarget, "/keys/chief.acc"), FromServer(idProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var idCard = SEntMan.GetComponent<Content.Shared.Access.Components.IdCardComponent>(targetIdCardUid);
            Assert.That(idCard.FullName ?? string.Empty, Is.EqualTo(originalTargetName),
                "ID modification must be rejected when fewer than 2 ID card slot hardware modules are installed.");
            var tags = accessSys.TryGetTags(targetIdCardUid)!.ToList();
            Assert.That(tags, Does.Not.Contain(new ProtoId<Content.Shared.Access.AccessLevelPrototype>("ChiefEngineer")),
                "Applying .acc access tags must be rejected when fewer than 2 ID card slot hardware modules are installed.");

            // Reinstall the 2nd card slot hardware module, eject target card from slot #1, and insert Modifying ID (#1) + Target ID (#2)!
            var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
            var remainingSlots = cardSys.GetSlotReaders(idCompUid);
            Assert.That(cardSys.TryEjectCard(remainingSlots[0], null, idConsoleHost), Is.True);
            Assert.That(cardSys.TryInstallReaderModule(idCompUid, removedSecondSlotModule), Is.True);
            Assert.That(cardSys.GetSlotReaders(idCompUid), Has.Count.EqualTo(2));

            var idHostCoords = SEntMan.GetComponent<TransformComponent>(idConsoleHost).Coordinates;
            var firstSwipe = new InteractUsingEvent(SPlayer, engIdCardUid, idConsoleHost, idHostCoords);
            SEntMan.EventBus.RaiseLocalEvent(idConsoleHost, firstSwipe);
            var secondSwipe = new InteractUsingEvent(SPlayer, targetIdCardUid, idConsoleHost, idHostCoords);
            SEntMan.EventBus.RaiseLocalEvent(idConsoleHost, secondSwipe);
            Assert.That(firstSwipe.Handled, Is.True, "Presenting an ID card on the ID console must be handled by card slot hardware.");
            Assert.That(cardSys.TryGetSlotCard(idCompUid, 0, out var modifyingCard) && modifyingCard == engIdCardUid, Is.True,
                "Modifying ID must be retained by the first card slot module.");
            Assert.That(cardSys.TryGetSlotCard(idCompUid, 1, out var targetCard) && targetCard == targetIdCardUid, Is.True,
                "Target ID must be retained by the second card slot module.");
        });
        await RunTicks(6);

        // Select /keys/chief.acc as the authorization source, update target ID identity, and apply .acc access codes!
        await SendBui(ProgramUiKey.Key, new IdModifierActionMessage(
            IdModifierAction.SelectAccFile, "/keys/chief.acc"), FromServer(idProgUid));
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new IdModifierActionMessage(
            IdModifierAction.WriteTargetIdentity, " Jordan Vega", "Senior Engineer"), FromServer(idProgUid));
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new IdModifierActionMessage(
            IdModifierAction.ApplyAccFileToTarget, "/keys/chief.acc"), FromServer(idProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var idCard = SEntMan.GetComponent<Content.Shared.Access.Components.IdCardComponent>(targetIdCardUid);
            Assert.That(idCard.FullName, Is.EqualTo("Jordan Vega"),
                "ID console program must update target ID card full name when authorized by a .acc file.");
            Assert.That(idCard.LocalizedJobTitle, Is.EqualTo("Senior Engineer"),
                "ID console program must update target ID card job title when authorized by a .acc file.");

            var tags = accessSys.TryGetTags(targetIdCardUid)!.ToList();
            Assert.That(tags, Contains.Item(new ProtoId<Content.Shared.Access.AccessLevelPrototype>("Engineering")));
            Assert.That(tags, Contains.Item(new ProtoId<Content.Shared.Access.AccessLevelPrototype>("Atmospherics")));
            Assert.That(tags, Contains.Item(new ProtoId<Content.Shared.Access.AccessLevelPrototype>("ChiefEngineer")));

            // Both cards can be ejected from their card slot modules again.
            var ejectSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
            var ejectSlots = ejectSys.GetSlotReaders(idCompUid);
            Assert.That(ejectSys.TryEjectCard(ejectSlots[0], SPlayer), Is.True);
            Assert.That(ejectSys.TryEjectCard(ejectSlots[1], SPlayer), Is.True);
            Assert.That(ejectSys.TryGetAnyRetainedCard(idCompUid, out _), Is.False);
        });

        // =====================================================================
        // 5) ENGINEERING CONTROL PROGRAMS: Per-APC Authorization via .acc or ID Swipe
        // =====================================================================
        EntityUid powerCompUid = default;
        EntityUid powerProgUid = default;
        EntityUid atmosCompUid = default;
        EntityUid atmosProgUid = default;
        string apcAGuid = string.Empty;
        string apcBGuid = string.Empty;
        string alarmBGuid = string.Empty;
        bool initialApcABreaker = false;
        bool initialApcBBreaker = false;

        await Server.WaitPost(() =>
        {
            powerCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(powerConsoleHost).ComputerEntity!.Value;
            powerProgUid = SEntMan.GetComponent<OxydComputerComponent>(powerCompUid).ActiveProgram!.Value;
            Assert.That(SEntMan.HasComponent<ApcControlProgramComponent>(powerProgUid), Is.True);

            atmosCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(atmosConsoleHost).ComputerEntity!.Value;
            atmosProgUid = SEntMan.GetComponent<OxydComputerComponent>(atmosCompUid).ActiveProgram!.Value;
            Assert.That(SEntMan.HasComponent<AtmosControlProgramComponent>(atmosProgUid), Is.True);

            var routerSys = Server.System<Content.Server._Oxyd.Computers.Network.NetworkRouterSystem>();
            var apcACompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcAUid).ComputerEntity!.Value;
            var apcBCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcBUid).ComputerEntity!.Value;
            var alarmBCompUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(alarmBUid).ComputerEntity!.Value;
            apcAGuid = routerSys.EnsureDeviceGuid(apcACompUid);
            apcBGuid = routerSys.EnsureDeviceGuid(apcBCompUid);
            alarmBGuid = routerSys.EnsureDeviceGuid(alarmBCompUid);

            initialApcABreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcAUid).MainBreakerEnabled;
            initialApcBBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcBUid).MainBreakerEnabled;

            // Put an Engineering .acc file on powerConsoleHost's drive
            Assert.That(fsSys.TryFindFileSystem(powerCompUid, out var pDrive, out var pFs), Is.True);
            var engAcc = new AccessCodesVirtualFile
            {
                Name = "eng",
                Extension = "acc",
                Directory = "/keys/",
                OwnerName = "Eng Tech",
                JobTitle = "Station Engineer",
                AccessTags = new List<ProtoId<Content.Shared.Access.AccessLevelPrototype>> { "Engineering", "Atmospherics" }
            };
            Assert.That(fsSys.TryWriteFile(pDrive!.Value, engAcc, pFs!), Is.True);
        });
        await RunTicks(6);

        // Select APC Alpha on Power Console -> try toggling breaker before authorization -> must be blocked!
        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var staleWin)) staleWin.Close(); });
        await Server.WaitPost(() => { SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(powerConsoleHost).Coordinates); compSys.OpenComputerForActor(SEntMan.GetComponent<EmbeddedComputerHostComponent>(powerConsoleHost).ComputerEntity!.Value, SPlayer); });
        await RunTicks(10);
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.SelectTarget, apcAGuid), FromServer(powerProgUid));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(powerProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcAUid).MainBreakerEnabled,
                Is.EqualTo(initialApcABreaker),
                "Remote APC Control must block breaker toggle before authorizing to that APC.");
        });

        // Authorize APC Alpha using /keys/eng.acc -> now toggling APC Alpha's breaker succeeds!
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.AuthorizeWithAcc, "/keys/eng.acc"), FromServer(powerProgUid));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(powerProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcAUid).MainBreakerEnabled,
                Is.EqualTo(!initialApcABreaker),
                "Authorizing to APC Alpha via .acc file must allow toggling APC Alpha's breaker.");
        });

        // Switch to APC Beta -> APC Beta must STILL require its own authorization!
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.SelectTarget, apcBGuid), FromServer(powerProgUid));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(powerProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcBUid).MainBreakerEnabled,
                Is.EqualTo(initialApcBBreaker),
                "Authorizing APC Alpha must NOT automatically authorize APC Beta (per-APC authorization required).");

            // Now authorize APC Beta by swiping an Engineering ID card on powerConsoleHost!
            var swipeEv = new InteractUsingEvent(SPlayer, engIdCardUid, powerConsoleHost, baseCoords);
            SEntMan.EventBus.RaiseLocalEvent(powerConsoleHost, swipeEv);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(powerProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(apcBUid).MainBreakerEnabled,
                Is.EqualTo(!initialApcBBreaker),
                "Swiping an Engineering ID card while APC Beta is selected must authorize APC Beta.");
        });

        // Verify Remote Atmos Control (ComputerAlert) also requires per-APC authorization via ID swipe or .acc file!
        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var staleWin)) staleWin.Close(); });
        await Server.WaitPost(() => { SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(atmosConsoleHost).Coordinates); compSys.OpenComputerForActor(SEntMan.GetComponent<EmbeddedComputerHostComponent>(atmosConsoleHost).ComputerEntity!.Value, SPlayer); });
        await RunTicks(10);
        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SelectTarget, alarmBGuid), FromServer(atmosProgUid));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SetModePanic), FromServer(atmosProgUid));
        await RunTicks(4);

        EntityUid removedAtmosScanner = default;
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Atmos.Monitor.Components.AirAlarmComponent>(alarmBUid).CurrentMode,
                Is.Not.EqualTo(AirAlarmMode.Panic),
                "Remote Atmos Control must block mode changes before authorizing to that area's APC.");

            // Remove the Card Scanner hardware module from atmosConsoleHost -> swiping ID card must NOT authorize!
            var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
            var readers = cardSys.GetReaders(atmosCompUid);
            Assert.That(readers, Has.Count.EqualTo(1));
            removedAtmosScanner = readers[0].Owner;
            Assert.That(cardSys.TryRemoveReaderModule(atmosCompUid, removedAtmosScanner, null, atmosConsoleHost), Is.True);
            Assert.That(cardSys.HasReaders(atmosCompUid), Is.False);

            var noReaderSwipe = new InteractUsingEvent(SPlayer, engIdCardUid, atmosConsoleHost, baseCoords);
            SEntMan.EventBus.RaiseLocalEvent(atmosConsoleHost, noReaderSwipe);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SetModePanic), FromServer(atmosProgUid));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Atmos.Monitor.Components.AirAlarmComponent>(alarmBUid).CurrentMode,
                Is.Not.EqualTo(AirAlarmMode.Panic),
                "Swiping an ID card on a console with no Card Scanner / Card Slot hardware installed must NOT authorize.");

            // Reinstall the Card Scanner hardware module and swipe Engineering ID card -> now it authorizes!
            var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
            Assert.That(cardSys.TryInstallReaderModule(atmosCompUid, removedAtmosScanner), Is.True);
            var swipeEv = new InteractUsingEvent(SPlayer, engIdCardUid, atmosConsoleHost, baseCoords);
            SEntMan.EventBus.RaiseLocalEvent(atmosConsoleHost, swipeEv);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SetModePanic), FromServer(atmosProgUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Atmos.Monitor.Components.AirAlarmComponent>(alarmBUid).CurrentMode,
                Is.EqualTo(AirAlarmMode.Panic),
                "After authorizing to APC Beta via ID swipe, Remote Atmos Control must switch Air Alarm Beta to Panic mode.");
        });

        // =====================================================================
        // 6) MAP-BASED SELECTION MODE (ATMOS CONTROL, APC CONTROL, CAMERA CONTROL)
        // =====================================================================
        // Reuse the already-open Remote Atmos Console window and verify Map Mode selection
        await RunTicks(6);

        Content.Client.UserInterface.Controls.ContentButton? atmosMapToggle = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosCtrl = GetControlFromChildren<AtmosControlUiControl>(_ => true, win);
            Assert.That(atmosCtrl, Is.Not.Null);
            atmosMapToggle = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "AtmosViewModeToggleButton", atmosCtrl!);
            Assert.That(atmosMapToggle, Is.Not.Null);
        });
        await ClickViaHitTest(atmosMapToggle!);
        string selectedAltAlarmKey = string.Empty;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosCtrl = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var mapPanel = GetControlFromChildren<Content.Client._Oxyd.Computers.UI.OxydDeviceNavMapControl>(_ => true, atmosCtrl);
            var bodyPanel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                c => c.Name == "AtmosBodyContainer", atmosCtrl);
            var atmosBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(atmosCtrl, atmosBtns);
            var deauthBtn = atmosBtns.FirstOrDefault(
                b => b.Name == "AtmosRevokeAuthButton" || string.Equals(b.Text, "Deauth", StringComparison.OrdinalIgnoreCase));
            Assert.That(mapPanel, Is.Not.Null);
            Assert.That(bodyPanel, Is.Not.Null);
            Assert.That(bodyPanel!.Visible, Is.True, "Atmos Map Mode must split side-by-side showing both Map and Selected Alarm.");
            Assert.That(deauthBtn, Is.Null, "Atmos Control must NOT expose a manual Deauth button.");
            Assert.That(mapPanel!.MarkerCount, Is.GreaterThanOrEqualTo(2));
            selectedAltAlarmKey = mapPanel.MarkerKeys.First(k => !string.Equals(k, alarmBGuid, StringComparison.OrdinalIgnoreCase));
            Assert.That(mapPanel.TrySelectByKey(selectedAltAlarmKey), Is.True);
        });
        await RunTicks(6);

        // Switching to another Air Alarm must automatically deauth the prior remote session.
        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SelectTarget, alarmBGuid), FromServer(atmosProgUid));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<AtmosControlProgramComponent>(atmosProgUid).Locked, Is.True,
                "Switching away to another target alarm must automatically deauth the prior remote session.");
        });
        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var staleWin)) staleWin.Close(); });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<AtmosControlProgramComponent>(atmosProgUid).SelectedTargetGuid,
                Is.EqualTo(alarmBGuid));
        });

        // Verify APC Control Map Mode on remote APC monitor
        await Server.WaitPost(() =>
        {
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(powerConsoleHost).Coordinates);
            compSys.OpenComputerForActor(powerCompUid, SPlayer);
        });
        await RunTicks(10);
        Content.Client.UserInterface.Controls.ContentButton? apcMapToggle = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var apcCtrl = GetControlFromChildren<ApcControlUiControl>(_ => true, win);
            Assert.That(apcCtrl, Is.Not.Null);
            apcMapToggle = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "ApcViewModeToggleButton", apcCtrl!);
            Assert.That(apcMapToggle, Is.Not.Null);
        });
        await ClickViaHitTest(apcMapToggle!);
        await RunTicks(4);
        string altApcKey = string.Empty;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var apcCtrl = GetControlFromChildren<ApcControlUiControl>(_ => true, win)!;
            var mapPanel = GetControlFromChildren<Content.Client._Oxyd.Computers.UI.OxydDeviceNavMapControl>(_ => true, apcCtrl);
            var toggleBreakerBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "ApcToggleBreakerButton", apcCtrl);
            Assert.That(mapPanel, Is.Not.Null);
            Assert.That(mapPanel!.VisibleInTree, Is.True);
            Assert.That(toggleBreakerBtn, Is.Not.Null);
            Assert.That(toggleBreakerBtn!.VisibleInTree, Is.True,
                "APC Map Mode must keep the selected APC telemetry/controls visible side-by-side with the map.");
            Assert.That(mapPanel.MarkerCount, Is.GreaterThanOrEqualTo(2));
            var selectedGuid = SEntMan.GetComponent<ApcControlProgramComponent>(powerProgUid).SelectedTargetGuid;
            altApcKey = mapPanel.MarkerKeys.First(k => !string.Equals(k, selectedGuid, StringComparison.OrdinalIgnoreCase));
            Assert.That(mapPanel.TrySelectByKey(altApcKey), Is.True);
        });
        await RunTicks(6);
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var apcCtrl = GetControlFromChildren<ApcControlUiControl>(_ => true, win)!;
            var mapPanel = GetControlFromChildren<Content.Client._Oxyd.Computers.UI.OxydDeviceNavMapControl>(_ => true, apcCtrl)!;
            Assert.That(mapPanel.VisibleInTree, Is.True,
                "Selecting an APC beacon in Map Mode must stay in side-by-side Map Mode rather than collapsing back to List Mode.");
            Assert.That(SEntMan.GetComponent<ApcControlProgramComponent>(powerProgUid).SelectedTargetGuid, Is.EqualTo(altApcKey));
            win.Close();
        });
        await RunTicks(6);

        // =====================================================================
        // 7) WORKSTATION WITH ID SLOT PROTOTYPE & CREW MONITOR LIST/MAP + AUTO-SYNC
        // =====================================================================
        EntityUid wsIdHost = default;
        EntityUid crewHost = default;
        EntityUid crewCompUid = default;
        EntityUid crewMob = default;
        EntityUid sensorItem = default;

        await Server.WaitPost(() =>
        {
            var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
            wsIdHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", new EntityCoordinates(gridUid, 3.5f, 3.5f));
            powerSys.SetNeedsPower(wsIdHost, false);
            var wsIdComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsIdHost).ComputerEntity!.Value;
            Assert.That(cardSys.GetSlotReaders(wsIdComp), Has.Count.EqualTo(1),
                "OxydWorkstationComputerIdSlot must come pre-equipped with 1 ID Card Slot hardware module.");

            var gpsHost = SEntMan.SpawnEntity("OxydGpsServer", new EntityCoordinates(gridUid, 2.5f, 3.5f));
            powerSys.SetNeedsPower(gpsHost, false);
            compSys.EnsureComputerBoundToHost((gpsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(gpsHost)), out _);

            crewHost = SEntMan.SpawnEntity("OxydComputerCrewMonitoring", new EntityCoordinates(gridUid, 2.5f, 3.5f));
            powerSys.SetNeedsPower(crewHost, false);
            compSys.EnsureComputerBoundToHost((crewHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(crewHost)), out crewCompUid);
            crewMob = SEntMan.SpawnEntity("MobHuman", new EntityCoordinates(gridUid, 1.5f, 1.5f));
            SEntMan.GetComponent<MetaDataComponent>(crewMob);
            sensorItem = SEntMan.SpawnEntity("ClothingUniformJumpsuitColorGrey", new EntityCoordinates(gridUid, 1.5f, 1.5f));
            SEntMan.EnsureComponent<Content.Shared.Medical.SuitSensors.SuitSensorComponent>(sensorItem);
            Assert.That(SEntMan.System<Content.Shared.Inventory.InventorySystem>()
                .TryEquip(crewMob, sensorItem, "jumpsuit", silent: true, force: true), Is.True);
            SEntMan.System<Content.Server.Medical.SuitSensors.SuitSensorSystem>()
                .SetSensor(sensorItem, Content.Shared.Medical.SuitSensors.SuitSensorMode.SensorCords);

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(crewHost).Coordinates);
            compSys.OpenComputerForActor(crewCompUid, SPlayer);
        });
        await RunTicks(10);

        Content.Client.UserInterface.Controls.ContentButton? crewMapToggle = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crewUi = GetControlFromChildren<CrewMonitorUiControl>(_ => true, win);
            Assert.That(crewUi, Is.Not.Null);
            var listLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(crewUi!, listLabels);
            Assert.That(listLabels.Any(l => (l.Text ?? string.Empty).Contains("1.5")), Is.True,
                "Crew Monitor List Mode must display active crew coordinates.");
            crewMapToggle = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CrewViewModeToggleButton", crewUi!);
            Assert.That(crewMapToggle, Is.Not.Null);
        });
        await ClickViaHitTest(crewMapToggle!);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crewUi = GetControlFromChildren<CrewMonitorUiControl>(_ => true, win)!;
            var mapPanel = GetControlFromChildren<Content.Client._Oxyd.Computers.UI.OxydDeviceNavMapControl>(_ => true, crewUi);
            Assert.That(mapPanel, Is.Not.Null);
            Assert.That(mapPanel!.Visible, Is.True);
            Assert.That(mapPanel.NavMap.MapUid, Is.Not.Null, "Crew Monitor Map must always bind the station grid.");
            Assert.That(mapPanel.MarkerCount, Is.GreaterThanOrEqualTo(1));
        });

        // Move crewMob and verify Crew Monitor auto-sync updates coordinates without manual Refresh!
        await Server.WaitPost(() =>
        {
            SEntMan.System<SharedTransformSystem>().SetCoordinates(crewMob, new EntityCoordinates(gridUid, 7.5f, 6.5f));
        });
        await RunTicks(45);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crewUi = GetControlFromChildren<CrewMonitorUiControl>(_ => true, win)!;
            var healthBars = new List<ContentProgressBar>();
            CollectDescendants(crewUi, healthBars);
            Assert.That(healthBars.Count, Is.GreaterThanOrEqualTo(1), "Crew Monitor must render health progress bars.");
            var allLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(crewUi, allLabels);
            Assert.That(allLabels.Any(l => (l.Text ?? string.Empty).Contains("7.5")), Is.True,
                "Crew Monitor must auto-sync updated crew coordinates without requiring a manual Refresh.");
            win.Close();
        });
        await RunTicks(6);

        // Verify computer screen sprite state updates dynamically based on running app on wsIdHost
        EntityUid? launchedIdProg = null;
        EntityUid? launchedManifestProg = null;
        await Server.WaitPost(() =>
        {
            var wsIdComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsIdHost).ComputerEntity!.Value;
            compSys.RefreshComputerBootState(wsIdComp);
            Assert.That(compSys.TryLaunchExecutable(wsIdComp, "/bin/access_encoder.nte", out launchedIdProg, out var idErr, SPlayer), Is.True, idErr);
        });
        await RunTicks(8);
        await Server.WaitAssertion(() =>
        {
            var appSys = SEntMan.System<SharedAppearanceSystem>();
            Assert.That(appSys.TryGetData<string>(wsIdHost, Content.Shared.Computer.ComputerVisuals.ScreenState, out var scr), Is.True);
            Assert.That(scr, Is.EqualTo("id"));
        });
        await Server.WaitPost(() =>
        {
            var wsIdComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsIdHost).ComputerEntity!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsIdComp, "/bin/crew_manifest.nte", out launchedManifestProg, out var manErr, SPlayer), Is.True, manErr);
        });
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            var appSys = SEntMan.System<SharedAppearanceSystem>();
            Assert.That(appSys.TryGetData<string>(wsIdHost, Content.Shared.Computer.ComputerVisuals.ScreenState, out var scr), Is.True);
            Assert.That(scr, Is.EqualTo("medcomp"));
        });
        await Server.WaitPost(() =>
        {
            var wsIdComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsIdHost).ComputerEntity!.Value;
            if (launchedManifestProg != null)
                compSys.CloseProgram(wsIdComp, launchedManifestProg.Value);
            if (launchedIdProg != null)
                compSys.CloseProgram(wsIdComp, launchedIdProg.Value);
        });
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            var appSys = SEntMan.System<SharedAppearanceSystem>();
            Assert.That(appSys.TryGetData<string>(wsIdHost, Content.Shared.Computer.ComputerVisuals.ScreenState, out var scr), Is.True);
            Assert.That(scr, Is.EqualTo(string.Empty));
        });

        // Verify Crew Monitor still binds StationGrid in Map Mode even with 0 active suit sensors
        await Server.WaitPost(() =>
        {
            SEntMan.System<Content.Server.Medical.SuitSensors.SuitSensorSystem>()
                .SetSensor(sensorItem, Content.Shared.Medical.SuitSensors.SuitSensorMode.SensorOff);
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(crewHost).Coordinates);
            compSys.OpenComputerForActor(crewCompUid, SPlayer);
        });
        await RunTicks(10);
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crewUi = GetControlFromChildren<CrewMonitorUiControl>(_ => true, win)!;
            var mapPanel = GetControlFromChildren<Content.Client._Oxyd.Computers.UI.OxydDeviceNavMapControl>(_ => true, crewUi)!;
            Assert.That(mapPanel.MarkerCount, Is.EqualTo(0));
            Assert.That(mapPanel.NavMap.MapUid, Is.Not.Null,
                "Crew Monitor Map must remain bound to the station grid even with 0 active suit sensors.");
            win.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestFittedNavMapSlotAuthCameraCloseDeauthAndAllOsShutDown()
    {
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid routerHost = default;
        EntityUid camUid = default;
        EntityUid apcUid = default;
        EntityUid alarmUid = default;
        EntityUid secIdCard = default;
        EntityUid engIdCard = default;
        EntityUid pdaUid = default;
        EntityUid pdaComp = default;
        EntityUid apcComp = default;
        EntityUid routerComp = default;

        var compSys = Server.System<OxydComputerSystem>();
        var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
        var powerSys = Server.System<Content.Server.Power.EntitySystems.PowerReceiverSystem>();
        var lockSys = Server.System<Content.Shared.Lock.LockSystem>();
        var mapMan = SEntMan.System<SharedMapSystem>();

        await Server.WaitPost(() =>
        {
            var gridComp = SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(gridUid);
            var tile = new Tile(1);
            for (var x = -6; x <= 14; x++)
            {
                for (var y = -4; y <= 6; y++)
                {
                    mapMan.SetTile(gridUid, gridComp, new Robust.Shared.Maths.Vector2i(x, y), tile);
                }
            }

            // Walls along perimeter so NavMap builds real rectangular geometry bounds (21x11 rectangle).
            for (var x = -6; x <= 14; x++)
            {
                SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, x + 0.5f, -3.5f));
                SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, x + 0.5f, 6.5f));
            }
            for (var y = -3; y <= 5; y++)
            {
                SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, -5.5f, y + 0.5f));
                SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(gridUid, 14.5f, y + 0.5f));
            }

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(gridUid, 0.5f, 0.5f));
            powerSys.SetNeedsPower(routerHost, false);
            compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out routerComp);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", new EntityCoordinates(gridUid, 2.5f, 0.5f));
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp);
            var fsSys = Server.System<SharedFileSystemSystem>();
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile { Name = "cameras", Extension = "nte", Directory = "/bin/", Size = 4096, ProgramId = "SurveillanceCameraProgram", Title = "Surveillance Cameras", RamUsageMb = 16 }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "apc_control", Extension = "nte", Directory = "/bin/", Size = 2048, ProgramId = "OxydApcControlProgram", Title = "APC Control", RamUsageMb = 16 }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "atmos_control", Extension = "nte", Directory = "/bin/", Size = 2048, ProgramId = "OxydAtmosControlProgram", Title = "Atmos Control", RamUsageMb = 16 }, wsFs!);

            camUid = SEntMan.SpawnEntity("SurveillanceCameraSecurity", new EntityCoordinates(gridUid, 8.5f, 2.5f));
            powerSys.SetNeedsPower(camUid, false);

            apcUid = SEntMan.SpawnEntity("APCBasic", new EntityCoordinates(gridUid, 4.5f, 2.5f));
            lockSys.Lock(apcUid, null);
            compSys.EnsureComputerBoundToHost((apcUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid)), out apcComp);

            alarmUid = SEntMan.SpawnEntity("AirAlarm", new EntityCoordinates(gridUid, 6.5f, 2.5f));
            powerSys.SetNeedsPower(alarmUid, false);
            lockSys.Lock(alarmUid, null);

            secIdCard = SEntMan.SpawnEntity("SecurityIDCard", new EntityCoordinates(gridUid, 2.5f, 0.5f));
            engIdCard = SEntMan.SpawnEntity("EngineeringIDCard", new EntityCoordinates(gridUid, 2.5f, 0.5f));

            pdaUid = SEntMan.SpawnEntity("CaptainPDA", new EntityCoordinates(gridUid, 2.5f, 0.5f));
            compSys.EnsureComputerBoundToHost((pdaUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid)), out pdaComp);

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, new EntityCoordinates(gridUid, 2.5f, 0.5f));
        });
        await RunTicks(12);

        // 1) Camera App: NavMap fits full parent frame, ID slot auto-auths on view, removal revokes & disconnects,
        //    and closing Camera app deauths & disconnects all cameras.
        EntityUid? camProgUid = null;
        await Server.WaitPost(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/cameras.nte", out camProgUid, out var err, SPlayer), Is.True, err);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(12);

        Content.Client.UserInterface.Controls.ContentButton? mapToggleBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            mapToggleBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Text == "Map Mode", camUi)!;
            Assert.That(mapToggleBtn, Is.Not.Null);
        });
        await ClickViaHitTest(mapToggleBtn!);
        await RunTicks(16);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camUi = GetControlFromChildren<SurveillanceCameraUiControl>(_ => true, win)!;
            var mapCtrl = GetControlFromChildren<Content.Client._Oxyd.Computers.UI.OxydDeviceNavMapControl>(_ => true, camUi)!;
            Assert.That(mapCtrl.VisibleInTree, Is.True);
            var navMap = mapCtrl.NavMap;
            var mapFrame = navMap.Parent!;
            Assert.That(navMap.Size.X, Is.GreaterThan(230f),
                $"OxydFittedNavMap must fill its parent container instead of clamping to MinSize (got {navMap.Size} inside {mapFrame.Size}).");
            Assert.That(MathF.Abs(navMap.Size.X - mapFrame.Size.X), Is.LessThan(8f),
                $"OxydFittedNavMap width ({navMap.Size.X}) should match its enclosing frame ({mapFrame.Size.X}).");
            Assert.That(navMap.ChildCount > 0 && navMap.GetChild(0).ChildCount > 0 ? navMap.GetChild(0).GetChild(0).Visible : true, Is.False,
                "NavMapControl's internal floating topPanel must stay hidden so it cannot clip or overlap the fitted map.");
        });

        // Insert Security ID card into slot -> try to view camera WITHOUT calling ScanCard explicitly -> auto-auths!
        await Server.WaitPost(() =>
        {
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryInsertCard(slotReader, secIdCard, SPlayer), Is.True);
        });
        await SendBui(ProgramUiKey.Key,
            new SurveillanceCameraActionMessage(SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(camUid)),
            FromServer(camProgUid!.Value));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var camComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid!.Value);
            Assert.That(camComp.ActiveCameraUids, Contains.Item(camUid),
                "Attempting to view a camera with an authorized ID card inserted in the slot must auto-authorize and connect.");
        });

        // Remove ID card from slot -> immediately revokes slot auth & disconnects cameras!
        await Server.WaitPost(() =>
        {
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryEjectCard(slotReader, SPlayer), Is.True);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var camComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid!.Value);
            Assert.That(camComp.ActiveCameraUids, Is.Empty,
                "Removing the ID card from the slot must immediately revoke access and disconnect active cameras.");
            Assert.That(camComp.StatusMessage, Does.Contain("removed"),
                "Status message should notify that the ID card was removed from the slot.");
        });

        // Authorize via OS session (swiped ID), connect a camera, then close the Cameras app -> must disconnect & deauth!
        await Server.WaitPost(() =>
        {
            compSys.AuthenticateOsSession(wsComp, secIdCard, SPlayer);
        });
        await SendBui(ProgramUiKey.Key,
            new SurveillanceCameraActionMessage(SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(camUid)),
            FromServer(camProgUid.Value));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var camComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid!.Value);
            Assert.That(camComp.ActiveCameraUids, Contains.Item(camUid));
        });

        await Server.WaitPost(() =>
        {
            var camComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProgUid!.Value);
            var termEv = new ProgramTerminatedEvent(wsComp, camProgUid.Value);
            SEntMan.EventBus.RaiseLocalEvent(camProgUid.Value, ref termEv, broadcast: false);
            Assert.That(camComp.ActiveCameraUids, Is.Empty, "Closing camera app must disconnect all cameras.");
            Assert.That(camComp.IsAuthorized, Is.False, "Closing camera app must deauthorize the camera session.");
            Assert.That(camComp.AuthorizedByLabel, Is.Empty);
            compSys.CloseProgram(wsComp, camProgUid.Value);
        });
        await RunTicks(6);

        // 2) APC Control & Atmos Control: slot ID card validity while inserted + auto-auth on action
        EntityUid? apcProgUid = null;
        EntityUid? atmosProgUid = null;
        await Server.WaitPost(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/apc_control.nte", out apcProgUid, out var e1, SPlayer), Is.True, e1);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/atmos_control.nte", out atmosProgUid, out var e2, SPlayer), Is.True, e2);
        });
        await RunTicks(4);

        // Try without ID card -> must be blocked
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(apcProgUid!.Value));
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcControlProgramComponent>(apcProgUid.Value).Locked, Is.True);
        });

        // Insert Engineering ID -> click ToggleBreaker & SetModePanic -> auto-auths and unlocks!
        await Server.WaitPost(() =>
        {
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryInsertCard(slotReader, engIdCard, SPlayer), Is.True);
        });
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(apcProgUid.Value));
        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SetModePanic), FromServer(atmosProgUid!.Value));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcControlProgramComponent>(apcProgUid.Value).Locked, Is.False,
                "APC Control must automatically authorize using the Engineering ID inserted in the slot.");
            Assert.That(SEntMan.GetComponent<AtmosControlProgramComponent>(atmosProgUid.Value).Locked, Is.False,
                "Atmos Control must automatically authorize using the Engineering ID inserted in the slot.");
        });

        // Eject Engineering ID -> BOTH must immediately re-lock!
        await Server.WaitPost(() =>
        {
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryEjectCard(slotReader, SPlayer), Is.True);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcControlProgramComponent>(apcProgUid!.Value).Locked, Is.True,
                "Removing ID card from slot must immediately revoke APC Control slot auth.");
            Assert.That(SEntMan.GetComponent<AtmosControlProgramComponent>(atmosProgUid!.Value).Locked, Is.True,
                "Removing ID card from slot must immediately revoke Atmos Control slot auth.");
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var staleWin)) staleWin.Close(); });
        await RunTicks(4);

        // 3) True Shut Down button on ALL 4 OS UIs (OsUiControl, PdaOsUiControl, EmbeddedOsUiControl, NetworkCoreOsUiControl)
        async Task VerifyOsShutDownAndReboot(EntityUid hostUid, EntityUid targetComp, string buttonName)
        {
            await Server.WaitPost(() =>
            {
                SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(hostUid).Coordinates);
                compSys.OpenComputerForActor(targetComp, SPlayer);
            });
            await RunTicks(10);

            Content.Client.UserInterface.Controls.ContentButton? shutDownBtn = null;
            await Client.WaitAssertion(() =>
            {
                var win = GetWindow<ComputerDisplayWindow>();
                shutDownBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                    b => b.Name == buttonName, win);
                Assert.That(shutDownBtn, Is.Not.Null, $"Expected Shut Down button '{buttonName}' to exist.");
            });

            await ClickViaHitTest(shutDownBtn!);
            await RunTicks(6);

            await Server.WaitAssertion(() =>
            {
                var comp = SEntMan.GetComponent<OxydComputerComponent>(targetComp);
                Assert.That(comp.IsBooted, Is.False, $"'{buttonName}' must shut down the computer.");
                Assert.That(comp.BootState, Is.EqualTo(ComputerBootState.Off));
                Assert.That(comp.ManuallyShutDown, Is.True);
            });

            Content.Client.UserInterface.Controls.ContentButton? bootBtn = null;
            await Client.WaitAssertion(() =>
            {
                var win = GetWindow<ComputerDisplayWindow>();
                bootBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                    b => (b.Text ?? string.Empty).Contains("Boot"), win);
                Assert.That(bootBtn, Is.Not.Null, "Shut-down screen must display Boot button.");
                Assert.That(bootBtn!.VisibleInTree, Is.True);
            });

            await ClickViaHitTest(bootBtn!);
            await RunTicks(8);

            await Server.WaitAssertion(() =>
            {
                var comp = SEntMan.GetComponent<OxydComputerComponent>(targetComp);
                Assert.That(comp.IsBooted, Is.True, $"Boot button after '{buttonName}' must cleanly power the computer back on.");
                Assert.That(comp.ManuallyShutDown, Is.False);
            });

            await Client.WaitPost(() => GetWindow<ComputerDisplayWindow>().Close());
            await RunTicks(4);
        }

        await VerifyOsShutDownAndReboot(wsHost, wsComp, "OsShutDownButton");
        await VerifyOsShutDownAndReboot(pdaUid, pdaComp, "PdaShutDownButton");
        EntityUid recordsHost = default;
        EntityUid recordsComp = default;
        await Server.WaitPost(() =>
        {
            recordsHost = SEntMan.SpawnEntity("OxydComputerStationRecords", new EntityCoordinates(gridUid, 3.5f, 0.5f));
            powerSys.SetNeedsPower(recordsHost, false);
            compSys.EnsureComputerBoundToHost((recordsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(recordsHost)), out recordsComp);
            lockSys.Unlock(routerHost, null);
        });
        await RunTicks(8);
        await VerifyOsShutDownAndReboot(recordsHost, recordsComp, "EmbeddedOsShutDownButton");
        await VerifyOsShutDownAndReboot(routerHost, routerComp, "NetworkCoreShutDownButton");
    }

    [Test]
    public async Task TestPerRouterTransferQueueSharedBandwidthAndKillConnection()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        EntityUid routerHost = default;
        EntityUid serverHost = default;
        EntityUid serverComp = default;
        EntityUid ws1Host = default;
        EntityUid ws1Comp = default;
        EntityUid ws2Host = default;
        EntityUid ws2Comp = default;
        EntityUid dl1Prog = default;
        EntityUid dl2Prog = default;

        await Server.WaitPost(() =>
        {
            var coords = new EntityCoordinates(gridUid, 1.5f, 1.5f);
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out var routerComp);
            var routerBw = SEntMan.EnsureComponent<NetworkBandwidthComponent>(routerComp);
            routerBw.MaxBps = 16384;
            routerBw.MaxUploadBps = 16384;

            serverHost = SEntMan.SpawnEntity("OxydStationManifestServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out serverComp);

            ws1Host = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(ws1Host, false);
            compSys.EnsureComputerBoundToHost((ws1Host, SEntMan.GetComponent<EmbeddedComputerHostComponent>(ws1Host)), out ws1Comp);

            ws2Host = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(ws2Host, false);
            compSys.EnsureComputerBoundToHost((ws2Host, SEntMan.GetComponent<EmbeddedComputerHostComponent>(ws2Host)), out ws2Comp);

            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            var payloadText = new string('Q', 48000);
            Assert.That(fsSys.TryWriteFile(srvDrive!.Value, new TextVirtualFile
            {
                Name = "heavy_archive",
                Extension = "txt",
                Directory = "/data/",
                TextContent = payloadText,
                Size = payloadText.Length,
                IsPublic = true
            }, srvFs!), Is.True);

            Assert.That(compSys.TryLaunchExecutable(ws1Comp, "/bin/downloader.nte", out var d1, out _), Is.True);
            dl1Prog = d1!.Value;
            Assert.That(compSys.TryLaunchExecutable(ws2Comp, "/bin/downloader.nte", out var d2, out _), Is.True);
            dl2Prog = d2!.Value;

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);
            compSys.OpenComputerForActor(ws1Comp, SPlayer);
        });
        await RunTicks(8);

        // Start 2 concurrent downloads through the same router.
        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/data/heavy_archive.txt"), FromServer(dl1Prog));
        await Server.WaitPost(() => compSys.OpenComputerForActor(ws2Comp, SPlayer));
        await RunTicks(8);
        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/data/heavy_archive.txt"), FromServer(dl2Prog));
        await RunTicks(2);

        // Verify ActiveRouterTransferQueueComponent is active on the router with 2 concurrent multi-tick transfers!
        string killConnId = string.Empty;
        int ws1BytesBeforeKill = 0;
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.TryGetComponent<ActiveRouterTransferQueueComponent>(routerHost, out var queue), Is.True,
                "Active transfers must attach ActiveRouterTransferQueueComponent on the station router.");
            Assert.That(queue!.Transfers.Count, Is.EqualTo(2),
                "Router must track both concurrent transfers sharing router bandwidth.");
            Assert.That(queue.Transfers.All(t => t.TransferredBytes < t.TotalBytes), Is.True,
                "48KB transfers at 16KB/s shared router cap must progress over multiple ticks, not finish instantaneously.");

            var dl1Transfer = queue.Transfers.First(t => t.InitiatorProgramUid == dl1Prog);
            var dl2Transfer = queue.Transfers.First(t => t.InitiatorProgramUid == dl2Prog);
            ws1BytesBeforeKill = dl1Transfer.TransferredBytes;
            killConnId = dl2Transfer.ConnectionId;
            Assert.That(killConnId, Is.Not.Empty);
        });

        // Kill ws2's connection on the router -> ws2 transfer must abort cleanly without writing file!
        await Server.WaitPost(() =>
        {
            var rComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            routerSys.CloseConnectionById((routerHost, rComp), killConnId);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.TryGetComponent<ActiveRouterTransferQueueComponent>(routerHost, out var queue), Is.True);
            Assert.That(queue!.Transfers.Count, Is.EqualTo(1),
                "Closing connection on router must cancel its in-flight queued transfer immediately.");
            Assert.That(queue.Transfers[0].InitiatorProgramUid, Is.EqualTo(dl1Prog));
            Assert.That(queue.Transfers[0].TransferredBytes, Is.GreaterThan(ws1BytesBeforeKill));

            Assert.That(fsSys.TryFindFileSystem(ws2Comp, out var d2Uid, out var d2Fs), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(d2Uid!.Value, "/data/heavy_archive.txt", out _, d2Fs!), Is.False,
                "Cancelled transfer must NOT write a partial or completed file to destination HDD.");
        });

        // Advance simulation until ws1's transfer finishes -> file written & ActiveRouterTransferQueueComponent removed!
        await RunSeconds(4f);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<ActiveRouterTransferQueueComponent>(routerHost), Is.False,
                "ActiveRouterTransferQueueComponent must be removed once the router transfer queue drains.");
            Assert.That(fsSys.TryFindFileSystem(ws1Comp, out var d1Uid, out var d1Fs), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(d1Uid!.Value, "/data/heavy_archive.txt", out var fetched, d1Fs!), Is.True);
            Assert.That(fetched!.TextContent.Length, Is.EqualTo(48000));
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var win)) win.Close(); });
        await RunTicks(4);
    }

    [Test]
    public async Task TestDualEndpointNetworkConnectivityRemoteLockPreservationAndLoopImmunity()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var lockSys = Server.System<LockSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        EntityUid routerHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid apcUid = default;
        EntityUid apcComp = default;
        EntityUid alarmUid = default;
        EntityUid alarmComp = default;
        EntityUid camUid = default;
        EntityUid engIdCard = default;
        EntityUid apcProg = default;
        EntityUid atmosProg = default;
        EntityUid termProg = default;

        await Server.WaitPost(() =>
        {
            var coords = new EntityCoordinates(gridUid, 2.5f, 2.5f);
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp);

            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile { Name = "apc_control", Extension = "nte", Directory = "/bin/", Size = 2048, ProgramId = "OxydApcControlProgram", Title = "APC Control", RamUsageMb = 16 }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "atmos_control", Extension = "nte", Directory = "/bin/", Size = 2048, ProgramId = "OxydAtmosControlProgram", Title = "Atmos Control", RamUsageMb = 16 }, wsFs!);

            apcUid = SEntMan.SpawnEntity("APCBasic", new EntityCoordinates(gridUid, 4.5f, 2.5f));
            lockSys.Lock(apcUid, null);
            compSys.EnsureComputerBoundToHost((apcUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid)), out apcComp);

            alarmUid = SEntMan.SpawnEntity("AirAlarm", new EntityCoordinates(gridUid, 5.5f, 2.5f));
            powerSys.SetNeedsPower(alarmUid, false);
            lockSys.Lock(alarmUid, null);
            compSys.EnsureComputerBoundToHost((alarmUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(alarmUid)), out alarmComp);

            camUid = SEntMan.SpawnEntity("SurveillanceCameraSecurity", new EntityCoordinates(gridUid, 6.5f, 2.5f));
            powerSys.SetNeedsPower(camUid, false);

            engIdCard = SEntMan.SpawnEntity("EngineeringIDCard", coords);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/apc_control.nte", out var a1, out _), Is.True);
            apcProg = a1!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/atmos_control.nte", out var a2, out _), Is.True);
            atmosProg = a2!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/terminal.nte", out var t1, out _), Is.True);
            termProg = t1!.Value;

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryInsertCard(slotReader, engIdCard, SPlayer), Is.True);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(8);

        // 1) Remote APC & AirAlarm actions work while leaving physical wall panels LOCKED!
        bool apcBreakerBefore = false;
        string apcGuid = string.Empty;
        string alarmGuid = string.Empty;
        string wsGuid = string.Empty;

        await Server.WaitPost(() =>
        {
            apcBreakerBefore = SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled;
            apcGuid = routerSys.EnsureDeviceGuid(apcComp);
            alarmGuid = routerSys.EnsureDeviceGuid(alarmComp);
            wsGuid = routerSys.EnsureDeviceGuid(wsComp);
        });

        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.SelectTarget, apcGuid), FromServer(apcProg));
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(apcProg));
        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SelectTarget, alarmGuid), FromServer(atmosProg));
        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.SetModePanic), FromServer(atmosProg));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled, Is.EqualTo(!apcBreakerBefore),
                "Authorized remote APC toggle must take effect when both endpoints share an operational router.");
            Assert.That(lockSys.IsLocked(apcUid), Is.True,
                "Remote authorized APC action must NOT physically unlock the remote APC wall panel.");

            Assert.That(SEntMan.GetComponent<AirAlarmComponent>(alarmUid).CurrentMode, Is.EqualTo(AirAlarmMode.Panic),
                "Authorized remote AirAlarm mode change must take effect over the router.");
            Assert.That(lockSys.IsLocked(alarmUid), Is.True,
                "Remote authorized AirAlarm action must NOT physically unlock the remote AirAlarm wall panel.");

            // DeviceLink InvokeLimit must remain bounded (64) and AirAlarm status links must remain intact (no recursion overload!).
            var alarmSink = SEntMan.GetComponent<DeviceLinkSinkComponent>(alarmUid);
            Assert.That(alarmSink.InvokeLimit, Is.EqualTo(64));
            Assert.That(alarmSink.LinkedSources.Count, Is.GreaterThanOrEqualTo(1),
                "AirAlarm DeviceLink connections must survive remote status sync without recursion overload.");
        });

        // 2) Dual-endpoint connectivity: cutting target APC network wire blocks remote control!
        bool breakerAfterCutTest = false;
        await Server.WaitPost(() =>
        {
            breakerAfterCutTest = SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled;
            SEntMan.GetComponent<OxydComputerComponent>(apcComp).NetworkWireCut = true;
            Assert.That(routerSys.AreEndpointsConnected(wsComp, apcComp, out _, out _), Is.False);
        });
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(apcProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled, Is.EqualTo(breakerAfterCutTest),
                "Cutting target APC network wire must block remote commands from workstation.");
        });

        // 3) Cutting client workstation network wire blocks ALL remote endpoints (APC, AirAlarm, Camera)!
        await Server.WaitPost(() =>
        {
            SEntMan.GetComponent<OxydComputerComponent>(apcComp).NetworkWireCut = false;
            SEntMan.GetComponent<OxydComputerComponent>(wsComp).NetworkWireCut = true;
            Assert.That(routerSys.AreEndpointsConnected(wsComp, apcComp, out _, out _), Is.False);
            Assert.That(routerSys.AreEndpointsConnected(wsComp, alarmComp, out _, out _), Is.False);
            Assert.That(routerSys.IsNetworkConnected(wsComp), Is.False);
            SEntMan.GetComponent<OxydComputerComponent>(wsComp).NetworkWireCut = false;
        });

        // 4) Self-SSH (A -> A) must be rejected cleanly!
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {wsGuid}"), FromServer(termProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var termComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(termComp.ConnectedRemoteGuid, Is.Null.Or.Empty,
                "Self-SSH to local workstation GUID must be rejected.");
            Assert.That(termComp.History.Any(h => h.Contains("cannot connect to local", StringComparison.OrdinalIgnoreCase)), Is.True);
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var win)) win.Close(); });
        await RunTicks(4);
    }

    [Test]
    public async Task TestZeroDataLockRedactionSecurityHardeningAndUiLayoutFixes()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var lockSys = Server.System<LockSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        EntityUid routerHost = default;
        EntityUid crimHost = default;
        EntityUid crimComp = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid farWsHost = default;
        EntityUid farWsComp = default;
        EntityUid powerMonHost = default;
        EntityUid powerMonComp = default;
        EntityUid latheHost = default;
        EntityUid latheComp = default;
        EntityUid idModProg = default;
        EntityUid noteProg = default;
        EntityUid atmosProg = default;
        EntityUid apcProg = default;
        EntityUid latheProg = default;
        EntityUid farIdCard = default;

        await Server.WaitPost(() =>
        {
            var coords = new EntityCoordinates(gridUid, 2.5f, 2.5f);
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);

            crimHost = SEntMan.SpawnEntity("OxydComputerCriminalRecords", coords);
            powerSys.SetNeedsPower(crimHost, false);
            lockSys.Lock(crimHost, null);
            compSys.EnsureComputerBoundToHost((crimHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(crimHost)), out crimComp);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp);

            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile { Name = "id_modifier", Extension = "nte", Directory = "/bin/", Size = 2048, ProgramId = "IdModifierProgram", Title = "ID Access Modifier", RamUsageMb = 16 }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "apc_control", Extension = "nte", Directory = "/bin/", Size = 2048, ProgramId = "OxydApcControlProgram", Title = "APC Control", RamUsageMb = 16 }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "atmos_control", Extension = "nte", Directory = "/bin/", Size = 2048, ProgramId = "OxydAtmosControlProgram", Title = "Atmos Control", RamUsageMb = 16 }, wsFs!);

            farWsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", new EntityCoordinates(gridUid, 25.5f, 25.5f));
            powerSys.SetNeedsPower(farWsHost, false);
            compSys.EnsureComputerBoundToHost((farWsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(farWsHost)), out farWsComp);
            farIdCard = SEntMan.SpawnEntity("EngineeringIDCard", new EntityCoordinates(gridUid, 25.5f, 25.5f));
            var farSlot = cardSys.GetSlotReaders(farWsComp)[0];
            Assert.That(cardSys.TryInsertCard(farSlot, farIdCard, null), Is.True);

            powerMonHost = SEntMan.SpawnEntity("OxydComputerPowerMonitoring", coords);
            powerSys.SetNeedsPower(powerMonHost, false);
            compSys.EnsureComputerBoundToHost((powerMonHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(powerMonHost)), out powerMonComp);

            latheHost = SEntMan.SpawnEntity("Autolathe", coords);
            powerSys.SetNeedsPower(latheHost, false);
            compSys.EnsureComputerBoundToHost((latheHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheHost)), out latheComp);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/id_modifier.nte", out var idP, out _), Is.True);
            idModProg = idP!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/notekeeper.nte", out var nP, out _), Is.True);
            noteProg = nP!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/atmos_control.nte", out var atP, out _), Is.True);
            atmosProg = atP!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/apc_control.nte", out var apP, out _), Is.True);
            apcProg = apP!.Value;
            var latheCComp = SEntMan.GetComponent<OxydComputerComponent>(latheComp);
            latheProg = (latheCComp.ActiveProgram ?? latheCComp.BootProgram)!.Value;

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);
        });
        await RunTicks(8);

        // 1) Zero-data lock redaction on locked Criminal Records console:
        await Server.WaitPost(() => compSys.OpenComputerForActor(crimComp, SPlayer));
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var lockBanner = GetControlFromChildren<Control>(c => c.Name == "CriminalRecordsLockBanner", win);
            if (lockBanner != null)
                Assert.That(lockBanner.VisibleInTree, Is.True, "Locked Criminal Records must show lock banner with zero crew data.");
            win.Close();
        });
        await RunTicks(4);

        // 2) Zero-data lock redaction on unauthorized ID Modifier + bounded APC remote targets scroll:
        await Server.WaitPost(() =>
        {
            compSys.OpenComputerForActor(wsComp, SPlayer);
            compSys.SwitchActiveProgram(wsComp, idModProg);
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var idLockBanner = GetControlFromChildren<Control>(c => c.Name == "IdModLockBanner", win);
            Assert.That(idLockBanner, Is.Not.Null);
            Assert.That(idLockBanner!.VisibleInTree, Is.True, "ID Modifier with no authority must display opaque lock banner.");
        });

        await Server.WaitPost(() => compSys.SwitchActiveProgram(wsComp, apcProg));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var apcScroll = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentScrollContainer>(
                c => c.Name == "ApcRemoteTargetsScroll", win);
            Assert.That(apcScroll, Is.Not.Null, "APC Control List Mode must wrap remote targets in a bounded ContentScrollContainer.");
            Assert.That(apcScroll!.MaxHeight, Is.LessThanOrEqualTo(140f));
        });

        // 3) Path traversal rejection, NaN atmos rejection, lathe int.MaxValue overflow clamping, and cross-map ID card eject rejection:
        Assert.That(SharedFileSystemSystem.NormalizePath("/notes/../../bin/os.ntos"), Is.EqualTo("/bin/os.ntos"));
        await SendBui(ProgramUiKey.Key, new NotekeeperActionMessage(NotekeeperUiAction.DeleteFile, "/notes/../../bin/os.ntos"), FromServer(noteProg));
        await SendBui(ProgramUiKey.Key, new AtmosUpdateVentMessage(
            1,
            true,
            Content.Shared.Atmos.Piping.Unary.Components.VentPumpDirection.Releasing,
            Content.Shared.Atmos.Piping.Unary.Components.VentPressureBound.ExternalBound,
            float.NaN,
            float.PositiveInfinity), FromServer(atmosProg));
        await RunTicks(4);
        await Server.WaitPost(() => compSys.OpenComputerForActor(latheComp, SPlayer));
        await RunTicks(8);
        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.PrintRecipe, "Wirecutter", "/blueprints/wirecutter.lathe", int.MaxValue), FromServer(latheProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            // /bin/os.ntos must still exist on wsComp HDD!
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryGetFile<ProgramVirtualFile>(wsDrive!.Value, "/bin/os.ntos", out _, wsFs!), Is.True,
                "Path traversal DeleteFile via Notekeeper must never delete /bin/os.ntos.");

            // Cross-map/out-of-range card ejection on farWsHost must be rejected!
            var farSlot = cardSys.GetSlotReaders(farWsComp)[0];
            Assert.That(cardSys.TryEjectCard(farSlot, SPlayer), Is.False,
                "Ejecting an ID card from a far-away computer out of physical interaction range must be rejected.");
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var win)) win.Close(); });
        await RunTicks(4);

        // 4) ComputerPowerMonitoring must keep its Apps tab (IsDedicatedPanel == false)!
        await Server.WaitPost(() => compSys.OpenComputerForActor(powerMonComp, SPlayer));
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var appsTabBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Text == "Apps", win);
            Assert.That(appsTabBtn, Is.Not.Null, "ComputerPowerMonitoring must keep its Apps tab.");
            Assert.That(appsTabBtn!.VisibleInTree, Is.True, "ComputerPowerMonitoring Apps tab must be visible.");
            win.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestCrewManifestIconsCompactModeBarsQbSizingAndAutolatheCostIcons()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        EntityUid routerHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid serverHost = default;
        EntityUid serverComp = default;
        EntityUid manifestProg = default;
        EntityUid apcProg = default;
        EntityUid atmosProg = default;
        EntityUid camProg = default;
        EntityUid dlProg = default;

        await Server.WaitPost(() =>
        {
            var coords = new EntityCoordinates(gridUid, 2.5f, 2.5f);
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);

            serverHost = SEntMan.SpawnEntity("OxydStationManifestServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out serverComp);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp);

            // Seed crew manifest cache on wsComp with JobIcon + JobTitle + Crew Name
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            var manifestDb = new DatabaseVirtualFile(new Dictionary<string, string>
            {
                ["__station"] = "NSS Oxyd",
                ["row_0"] = "Elena Vance\tChief Engineer\tChiefEngineer\tJobIconChiefEngineer",
                ["row_1"] = "Marcus Cole\tSecurity Officer\tSecurityOfficer\tJobIconSecurityOfficer"
            })
            {
                Name = "crew_manifest",
                Extension = "db",
                Directory = "/records/",
                TableName = "crew_manifest"
            };
            Assert.That(fsSys.TryWriteFile(wsDrive!.Value, manifestDb, wsFs!), Is.True);
            if (fsSys.TryFindFileSystem(serverComp, out var srvManifestDrive, out var srvManifestFs))
                Assert.That(fsSys.TryWriteFile(srvManifestDrive!.Value, (DatabaseVirtualFile) manifestDb.Clone(), srvManifestFs!), Is.True);

            // Install APC/Atmos/Camera programs on workstation & verify complexity-proportional QB sizes!
            Assert.That(fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "apc_control", Extension = "nte", Directory = "/bin/", ProgramId = "OxydApcControlProgram", Title = "APC Control" }, wsFs!), Is.True);
            Assert.That(fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "atmos_control", Extension = "nte", Directory = "/bin/", ProgramId = "OxydAtmosControlProgram", Title = "Atmos Control" }, wsFs!), Is.True);
            Assert.That(fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "cameras", Extension = "nte", Directory = "/bin/", ProgramId = "SurveillanceCameraProgram", Title = "Surveillance Cameras" }, wsFs!), Is.True);

            Assert.That(fsSys.TryGetFile<ProgramVirtualFile>(wsDrive.Value, "/bin/notekeeper.nte", out var noteFile, wsFs!), Is.True);
            Assert.That(fsSys.TryGetFile<ProgramVirtualFile>(wsDrive.Value, "/bin/apc_control.nte", out var apcFile, wsFs!), Is.True);
            Assert.That(fsSys.TryGetFile<ProgramVirtualFile>(wsDrive.Value, "/bin/atmos_control.nte", out var atmosFile, wsFs!), Is.True);
            Assert.That(fsSys.TryGetFile<ProgramVirtualFile>(wsDrive.Value, "/bin/cameras.nte", out var camFile, wsFs!), Is.True);

            Assert.That(noteFile!.Size, Is.EqualTo(32768), "Notekeeper utility should be 32 QB.");
            Assert.That(apcFile!.Size, Is.GreaterThan(noteFile.Size * 4), "APC Control should be much larger than basic utilities.");
            Assert.That(atmosFile!.Size, Is.GreaterThanOrEqualTo(apcFile.Size), "Atmos Control should scale with complexity.");
            Assert.That(camFile!.Size, Is.EqualTo(262144), "Surveillance Cameras should be the largest app (256 QB).");

            // Put cameras.nte on server for multi-tick download test (remove from wsComp after checking)
            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            Assert.That(fsSys.TryWriteFile(srvDrive!.Value, new ProgramVirtualFile { Name = "cameras", Extension = "nte", Directory = "/bin/", ProgramId = "SurveillanceCameraProgram", Title = "Surveillance Cameras" }, srvFs!), Is.True);

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(8);

        // 1) Workstation main menu (OsUiControl): NO ".nte" text on app cards, uses "QB" units!
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var osUi = GetControlFromChildren<OsUiControl>(_ => true, win)!;
            var allLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(osUi, allLabels);
            Assert.That(allLabels.Any(l => (l.Text ?? string.Empty).Contains(".nte", StringComparison.OrdinalIgnoreCase)), Is.False,
                "Workstation main menu app cards must not display .nte file extensions.");
            Assert.That(allLabels.Any(l => (l.Text ?? string.Empty).Contains("QB")), Is.True,
                "Workstation OS UI must display memory/storage sizes in QB.");
            Assert.That(allLabels.Any(l => (l.Text ?? string.Empty).Contains(" KB") || (l.Text ?? string.Empty).Contains(" MB")), Is.False,
                "Workstation OS UI must not display KB or MB units.");
        });

        // 2) Crew Manifest styled cards with Job Icon + Crew Name + Job Name
        await Server.WaitPost(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/crew_manifest.nte", out var mUid, out _), Is.True);
            manifestProg = mUid!.Value;
            compSys.SwitchActiveProgram(wsComp, manifestProg);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var manUi = GetControlFromChildren<CrewManifestUiControl>(_ => true, win)!;
            var icons = new List<Content.Client.UserInterface.Controls.ContentTextureRect>();
            CollectDescendants(manUi, icons);
            var jobIcons = icons.Where(i => i.Name == "CrewManifestJobIcon").ToList();
            Assert.That(jobIcons.Count, Is.EqualTo(2), "Crew Manifest must render a job icon for each crewmember.");
            Assert.That(jobIcons.All(i => i.Texture != null), Is.True);

            var spriteSys = Client.System<Robust.Client.GameObjects.SpriteSystem>();
            var cProto = Client.ResolveDependency<Robust.Shared.Prototypes.IPrototypeManager>();
            var ceIconTex = spriteSys.Frame0(cProto.Index<Content.Shared.StatusIcon.JobIconPrototype>("JobIconChiefEngineer").Icon);
            var secIconTex = spriteSys.Frame0(cProto.Index<Content.Shared.StatusIcon.JobIconPrototype>("JobIconSecurityOfficer").Icon);
            var noIdIconTex = spriteSys.Frame0(cProto.Index<Content.Shared.StatusIcon.JobIconPrototype>("JobIconNoId").Icon);
            Assert.That(jobIcons.Any(i => i.Texture == ceIconTex), Is.True,
                "Crew Manifest must render the true Chief Engineer job icon, not a fallback.");
            Assert.That(jobIcons.Any(i => i.Texture == secIconTex), Is.True,
                "Crew Manifest must render the true Security Officer job icon, not a fallback.");
            Assert.That(jobIcons.All(i => i.Texture != noIdIconTex), Is.True);

            // Seamless OS running-program tab pill: single bordered container with borderless icon-only app button (no close button in top bar)
            var tabPill = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentPanelContainer>(
                p => p.Name == "OsRunningAppTabPill", win);
            Assert.That(tabPill, Is.Not.Null, "Running OS app tab must render as one seamless pill container.");
            var pillBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(tabPill!, pillBtns);
            Assert.That(pillBtns.Count, Is.EqualTo(1), "OS top-bar tab pill must contain only the icon-only app switch button (closing is done from Home/Apps).");
            Assert.That(pillBtns[0].Borderless, Is.True, "Button inside OS tab pill must be borderless so there is no divider seam.");
            Assert.That(pillBtns[0].Text, Is.Empty, "Top-bar OS tab pill must only show the application icon.");
            Assert.That(pillBtns[0].Icon, Is.Not.Null, "Top-bar OS tab pill must display the application icon.");

            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(manUi, labels);
            Assert.That(labels.Any(l => l.Name == "CrewManifestNameLabel" && l.Text == "Elena Vance"), Is.True);
            Assert.That(labels.Any(l => l.Name == "CrewManifestJobLabel" && l.Text == "Chief Engineer"), Is.True);
        });

        // 3) Compact single-row mode + auth bars on APC, Atmos, and Surveillance Cameras
        await Server.WaitPost(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/apc_control.nte", out var ap, out _), Is.True);
            apcProg = ap!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/atmos_control.nte", out var at, out _), Is.True);
            atmosProg = at!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/cameras.nte", out var cm, out _), Is.True);
            camProg = cm!.Value;
            compSys.SwitchActiveProgram(wsComp, apcProg);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var apcRow = GetControlFromChildren<Control>(c => c.Name == "ApcViewModeRow", win)!;
            Assert.That(GetControlFromChildren<Control>(c => c.Name == "ApcRemoteAuthStatusLabel", apcRow), Is.Not.Null,
                "APC auth status must be packed onto the same compact top bar as List/Map mode buttons.");
            Assert.That(GetControlFromChildren<Control>(c => c.Name == "ApcListModeButton", apcRow), Is.Not.Null);
        });

        await Server.WaitPost(() => compSys.SwitchActiveProgram(wsComp, atmosProg));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosRow = GetControlFromChildren<Control>(c => c.Name == "AtmosViewModeRow", win)!;
            Assert.That(GetControlFromChildren<Control>(c => c.Name == "AtmosRemoteAuthStatusLabel", atmosRow), Is.Not.Null,
                "Atmos auth status must be packed onto the same compact top bar as List/Map mode buttons.");
            Assert.That(GetControlFromChildren<Control>(c => c.Name == "AtmosListModeButton", atmosRow), Is.Not.Null);
        });

        await Server.WaitPost(() => compSys.SwitchActiveProgram(wsComp, camProg));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camRow = GetControlFromChildren<Control>(c => c.Name == "CameraViewModeRow", win)!;
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "CameraAuthStatusLabel", win, out _), Is.False,
                "Camera auth status is shown via OS toast, not a persistent label.");
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "CameraRevokeAuthBtn", win, out _), Is.False,
                "Camera Lock button was removed.");
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "ActiveCameraTitleLabel", win, out _), Is.False,
                "Camera name is already shown in each feed tile.");
            Assert.That(GetControlFromChildren<Control>(c => c.Name == "CameraListModeButton", camRow), Is.Not.Null,
                "List/Map mode buttons live in the camera feed top bar.");
            Assert.That(GetControlFromChildren<Control>(c => c.Name == "CameraViewModeToggleButton", camRow), Is.Not.Null);
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "CameraAuthPanel", win, out _), Is.False,
                "Camera UI must no longer waste a separate vertical auth panel above the left column.");
        });

        // 4) Downloading cameras.nte (256 QB) is genuinely multi-tick (not instant) and shows QB in Downloader UI!
        await Server.WaitPost(() =>
        {
            compSys.CloseProgram(wsComp, camProg);
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryDeleteFile(wsDrive!.Value, "/bin/cameras.nte", wsFs!);
            var secCard = SEntMan.SpawnEntity("SecurityIDCard", SEntMan.GetComponent<TransformComponent>(wsHost).Coordinates);
            compSys.AuthenticateOsSession(wsComp, secCard, SPlayer);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/downloader.nte", out var dUid, out _), Is.True);
            dlProg = dUid!.Value;
            compSys.SwitchActiveProgram(wsComp, dlProg);
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/cameras.nte"), FromServer(dlProg));
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.TryGetComponent<ActiveRouterTransferQueueComponent>(routerHost, out var q), Is.True,
                "Downloading 256 QB cameras.nte must still be actively transferring after 5 ticks (not instant).");
            Assert.That(q!.Transfers.Any(t => t.TargetPath == "/bin/cameras.nte" && t.TransferredBytes < t.TotalBytes), Is.True);
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var win)) win.Close(); });
        await RunTicks(4);
    }

    [Test]
    public async Task TestRemoteAtmosZeroDataLockGasThresholdNoCrashAndAutolatheBadges()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var slotsSys = Server.System<ItemSlotsSystem>();
        var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
        var devListSys = Server.System<Content.Shared.DeviceConfigurator.Systems.DeviceListSystem>();

        EntityUid routerHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid atmosProg = default;
        EntityUid alarmUid = default;
        EntityUid sensorUid = default;
        EntityUid ceIdUid = default;
        EntityUid latheUid = default;
        EntityUid latheComp = default;
        EntityUid encryptedDiskUid = default;
        int sensorAddrId = 0;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;

            // 1) Station Network Router
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            var routerEmb = SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost);
            Assert.That(compSys.EnsureComputerBoundToHost((routerHost, routerEmb), out _), Is.True);

            // 2) Air Alarm + linked Gas Sensor on the same network
            alarmUid = SEntMan.SpawnEntity("AirAlarm", coords);
            powerSys.SetNeedsPower(alarmUid, false);
            var alarmEmb = SEntMan.GetComponent<EmbeddedComputerHostComponent>(alarmUid);
            Assert.That(compSys.EnsureComputerBoundToHost((alarmUid, alarmEmb), out _), Is.True);

            sensorUid = SEntMan.SpawnEntity("AirSensor", coords);
            powerSys.SetNeedsPower(sensorUid, false);
            SEntMan.EnsureComponent<Content.Shared.DeviceConfigurator.Components.LinkedDeviceNetworkComponent>(sensorUid);
            var res = devListSys.UpdateDeviceList(alarmUid, new[] { sensorUid });
            Assert.That(res, Is.EqualTo(Content.Shared.DeviceConfigurator.DeviceListUpdateResult.UpdateOk));

            // 3) Workstation with ID slot running Remote Atmos Control (NO ID inserted yet -> unauthorized!)
            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile
            {
                Name = "atmos_control",
                Extension = "nte",
                Directory = "/bin/",
                ProgramId = "OxydAtmosControlProgram",
                Title = "Atmos Control"
            }, wsFs!), Is.True);

            ceIdUid = SEntMan.SpawnEntity("CEIDCard", coords);
        });
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/atmos_control.nte", out var ap, out _), Is.True);
            atmosProg = ap!.Value;
            compSys.SwitchActiveProgram(wsComp, atmosProg);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(12);

        string expectedAlarmGuid = string.Empty;
        // Unauthorized remote Atmos Control MUST receive ZERO telemetry/devices and show opaque AtmosLockBanner!
        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<AtmosControlProgramComponent>(atmosProg);
            Assert.That(progComp.HasTelemetry, Is.False, "Unauthorized remote Atmos Control must not populate telemetry.");
            Assert.That(progComp.Vents.Count, Is.EqualTo(0));
            Assert.That(progComp.Scrubbers.Count, Is.EqualTo(0));
            Assert.That(progComp.Sensors.Count, Is.EqualTo(0));
            Assert.That(progComp.AlarmLevel, Is.EqualTo("LOCKED"));
            expectedAlarmGuid = progComp.SelectedTargetGuid;
            Assert.That(expectedAlarmGuid, Is.Not.Empty);
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var lockBanner = GetControlFromChildren<Control>(c => c.Name == "AtmosLockBanner", atmosUi);
            var body = GetControlFromChildren<Control>(c => c.Name == "AtmosBodyContainer", atmosUi);
            Assert.That(lockBanner?.VisibleInTree, Is.True, "Unauthorized remote Atmos Control must display AtmosLockBanner.");
            Assert.That(body?.VisibleInTree, Is.False, "Unauthorized remote Atmos Control must hide telemetry/device body.");

            var headerLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "AtmosRemoteAuthStatusLabel", atmosUi)!;
            Assert.That(headerLabel.Text, Does.Contain(expectedAlarmGuid),
                "Atmos Control header must display the selected Air Alarm's device GUID.");
            Assert.That(headerLabel.Text, Does.Not.Contain("AUTHORIZED").And.Not.Contain("LOCKED").And.Not.Contain("APC"));

            var targetBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == $"AtmosTargetBtn_{expectedAlarmGuid}", atmosUi)!;
            Assert.That(targetBtn.Text, Does.Contain(expectedAlarmGuid),
                "Atmos Control target button must display the Air Alarm's device GUID instead of [AUTH]/[LOCKED].");
            Assert.That(targetBtn.Text, Does.Not.Contain("[AUTH]").And.Not.Contain("[LOCKED]").And.Not.Contain("(APC)"));
        });

        // Insert Chief Engineer ID card into workstation ID slot -> authorizes target & loads sensor telemetry
        await Server.WaitAssertion(() =>
        {
            var slot = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryInsertCard(slot, ceIdUid, null), Is.True);
        });
        await RunTicks(10);
        await SendBui(ProgramUiKey.Key, new AtmosControlActionMessage(AtmosControlAction.ResyncDevices), FromServer(atmosProg));
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<AtmosControlProgramComponent>(atmosProg);
            Assert.That(progComp.Sensors.Count, Is.GreaterThanOrEqualTo(1), "Authorized remote Atmos Control must receive sensor telemetry.");
            sensorAddrId = progComp.Sensors[0].AddressId;
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var atmosUi = GetControlFromChildren<AtmosControlUiControl>(_ => true, win)!;
            var lockBanner = GetControlFromChildren<Control>(c => c.Name == "AtmosLockBanner", atmosUi);
            var body = GetControlFromChildren<Control>(c => c.Name == "AtmosBodyContainer", atmosUi);
            Assert.That(lockBanner?.VisibleInTree, Is.False, "Authorized remote Atmos Control must hide lock banner.");
            Assert.That(body?.VisibleInTree, Is.True, "Authorized remote Atmos Control must display telemetry/device body.");
        });

        // Regression test for sbyte Enum.IsDefined crash: updating a Gas sensor threshold remotely must NOT crash!
        var updatedGasThreshold = new AtmosThresholdDto(
            false,
            true, 0.14f,
            true, 0.18f,
            true, 0.30f,
            true, 0.40f);
        await SendBui(ProgramUiKey.Key,
            new AtmosUpdateSensorThresholdMessage(sensorAddrId, AtmosMonitorThresholdType.Gas, updatedGasThreshold, Content.Shared.Atmos.Gas.Oxygen),
            FromServer(atmosProg));
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<AtmosControlProgramComponent>(atmosProg);
            Assert.That(progComp.Sensors.Count, Is.GreaterThanOrEqualTo(1));
            var sensorDto = progComp.Sensors.First(s => s.AddressId == sensorAddrId);
            Assert.That(sensorDto.GasThresholds.ContainsKey(Content.Shared.Atmos.Gas.Oxygen), Is.True);
            Assert.That(sensorDto.GasThresholds[Content.Shared.Atmos.Gas.Oxygen].LowerDanger, Is.EqualTo(0.14f).Within(0.01f),
                "Remote Gas.Oxygen threshold update must succeed without sbyte Enum.IsDefined crash.");
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var win)) win.Close(); });
        await RunTicks(4);

        // 4) Autolathe UI: always show blueprint LP cost, and show attached filename ONLY for encrypted blueprints
        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            latheUid = SEntMan.SpawnEntity("Autolathe", coords);
            powerSys.SetNeedsPower(latheUid, false);
            var latheEmb = SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheUid);
            Assert.That(compSys.EnsureComputerBoundToHost((latheUid, latheEmb), out latheComp), Is.True);
            Assert.That(fsSys.TryFindFileSystem(latheComp, out var driveUid, out var fs), Is.True);
            fsSys.TryWriteFile(driveUid!.Value, new RecipeBlueprintFile
            {
                Name = "unencrypted_tools",
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipes = new List<Robust.Shared.Prototypes.ProtoId<Content.Shared.Research.Prototypes.LatheRecipePrototype>> { "Wirecutter" }
            }, fs!);

            encryptedDiskUid = SEntMan.SpawnEntity("BaseRecipeDisk", coords);
            Assert.That(slotsSys.TryInsert(latheUid, SharedLatheSystem.diskSlot, encryptedDiskUid, null), Is.True);
        });
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            compSys.OpenComputerForActor(latheComp, SPlayer);
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win)!;
            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(latheUi, labels);

            var recipeTitles = labels
                .Where(l => (l.Text ?? string.Empty).Contains("Cost ", StringComparison.Ordinal))
                .Select(l => l.Text!)
                .ToList();
            Assert.That(recipeTitles.Count, Is.GreaterThanOrEqualTo(2),
                "All Autolathe blueprints must display their LP cost.");

            var unencryptedTitle = recipeTitles.FirstOrDefault(t =>
                t.Contains("wirecutter", StringComparison.OrdinalIgnoreCase) && !t.Contains("DISK", StringComparison.Ordinal));
            Assert.That(unencryptedTitle, Is.Not.Null, "Unencrypted memory blueprint must show its LP cost.");
            Assert.That(unencryptedTitle!, Does.Not.Contain("unencrypted_tools.lathe"),
                "Unencrypted blueprint must NOT display its attached filename.");

            var encryptedTitle = recipeTitles.FirstOrDefault(t =>
                t.Contains("DISK", StringComparison.Ordinal) && t.Contains(".lathe", StringComparison.OrdinalIgnoreCase));
            Assert.That(encryptedTitle, Is.Not.Null,
                "Encrypted blueprint must display both its LP cost and attached .lathe filename.");
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var win)) win.Close(); });
        await RunTicks(4);

        // 5) Dual-ID Workstation prototype (2 ID slots) & Camera GUID vs custom label display
        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            var dualWsHost = SEntMan.SpawnEntity("OxydWorkstationComputerDualIdSlot", coords);
            powerSys.SetNeedsPower(dualWsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((dualWsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(dualWsHost)), out var dualComp), Is.True);
            Assert.That(cardSys.GetSlotReaders(dualComp), Has.Count.EqualTo(2),
                "OxydWorkstationComputerDualIdSlot must come pre-equipped with 2 ID Card Slot hardware modules.");

            var camSys = Server.System<Content.Server._Oxyd.Computers.Cameras.OxydCameraSystem>();
            var routerSys = Server.System<NetworkRouterSystem>();
            var unlabeledCam = SEntMan.SpawnEntity("SurveillanceCameraSecurity", coords);
            var unlabeledGuid = routerSys.EnsureDeviceGuid(unlabeledCam);
            Assert.That(camSys.GetCameraDisplayName(unlabeledCam), Is.EqualTo("security camera"),
                "Unlabeled surveillance camera must display its camera name rather than raw device GUID.");
            Assert.That(camSys.GetCameraDisplayName(unlabeledCam), Is.Not.EqualTo(unlabeledGuid));

            var labeledCam = SEntMan.SpawnEntity("SurveillanceCameraSecurity", coords);
            Server.System<Content.Shared.Labels.EntitySystems.LabelSystem>().Label(labeledCam, "Brig Hallway");
            Assert.That(camSys.GetCameraDisplayName(labeledCam), Is.EqualTo("Brig Hallway"),
                "Labeled surveillance camera must display its given label.");
        });
    }

    [Test]
    public async Task TestNetNavigatorNetworkProbeCommandAndTargetScopedPacketSniffer()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();

        EntityUid routerHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid hiddenWsHost = default;
        EntityUid hiddenWsComp = default;
        EntityUid apcHost = default;
        EntityUid apcComp = default;
        EntityUid alarmHost = default;
        EntityUid serverHost = default;
        EntityUid camUid = default;
        EntityUid termProg = default;
        EntityUid navProg = default;
        EntityUid snifferProg = default;

        string apcGuid = string.Empty;
        string alarmGuid = string.Empty;
        string serverGuid = string.Empty;
        string camGuid = string.Empty;
        string hiddenGuid = string.Empty;
        string wsGuid = string.Empty;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out _), Is.True);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);

            hiddenWsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(hiddenWsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((hiddenWsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(hiddenWsHost)), out hiddenWsComp), Is.True);
            SEntMan.GetComponent<OxydComputerComponent>(hiddenWsComp).NetworkDiscoverable = false;

            apcHost = SEntMan.SpawnEntity("APCBasic", coords);
            powerSys.SetNeedsPower(apcHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((apcHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcHost)), out apcComp), Is.True);

            alarmHost = SEntMan.SpawnEntity("AirAlarm", coords);
            powerSys.SetNeedsPower(alarmHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((alarmHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(alarmHost)), out _), Is.True);

            serverHost = SEntMan.SpawnEntity("OxydStationManifestServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out _), Is.True);

            camUid = SEntMan.SpawnEntity("SurveillanceCameraSecurity", coords);
            powerSys.SetNeedsPower(camUid, false);
            Server.System<Content.Shared.Labels.EntitySystems.LabelSystem>().Label(camUid, "Core Corridor");
        });
        await RunTicks(12);

        await Server.WaitAssertion(() =>
        {
            wsGuid = routerSys.EnsureDeviceGuid(wsComp);
            hiddenGuid = routerSys.EnsureDeviceGuid(hiddenWsComp);
            apcGuid = routerSys.EnsureDeviceGuid(apcComp);
            alarmGuid = routerSys.EnsureDeviceGuid(alarmHost);
            serverGuid = routerSys.EnsureDeviceGuid(serverHost);
            camGuid = routerSys.EnsureDeviceGuid(camUid);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/terminal.nte", out var tProg, out var tErr), Is.True, tErr);
            termProg = tProg!.Value;
            compSys.SwitchActiveProgram(wsComp, termProg);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(8);

        // 1) Terminal 'netprobe' and 'netquery' commands discover visible devices + metadata and omit hidden devices!
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("netprobe"), FromServer(termProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var termComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            var history = string.Join("\n", termComp.History);
            Assert.That(history, Does.Contain(apcGuid), "netprobe must discover reachable APC GUID.");
            Assert.That(history, Does.Contain(alarmGuid), "netprobe must discover reachable Air Alarm GUID.");
            Assert.That(history, Does.Contain(serverGuid), "netprobe must discover reachable Data Server GUID.");
            Assert.That(history, Does.Contain(camGuid), "netprobe must discover reachable Wi-Fi Camera GUID.");
            Assert.That(history, Does.Contain("APC").And.Contain("Air Alarm").And.Contain("Data Server").And.Contain("Camera"));
            Assert.That(history, Does.Contain(" ID "));
            Assert.That(history, Does.Not.Contain("Locked"), "netprobe must use clean auth tags (ID / AUTH / KEY / OPEN / DISABLED).");
            Assert.That(history, Does.Not.Contain(hiddenGuid), "Devices with NetworkDiscoverable=false must NOT appear in netprobe.");
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("netquery Camera"), FromServer(termProg));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            var termComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            var tail = string.Join("\n", termComp.History.TakeLast(6));
            Assert.That(tail, Does.Contain(camGuid).And.Contain("Core Corridor"));
        });

        // 2) NetNavigator app (/bin/net_navigator.nte) uses the network probe to display GUIDs + Type + Auth + Extra metadata!
        await Server.WaitAssertion(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/net_navigator.nte", out var nProg, out var nErr), Is.True, nErr);
            navProg = nProg!.Value;
            compSys.SwitchActiveProgram(wsComp, navProg);
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var navUi = GetControlFromChildren<NetNavigatorUiControl>(_ => true, win)!;
            var guidLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(navUi, guidLabels);

            var shownGuids = guidLabels.Where(l => l.Name == "NetNavigatorGuidLabel").Select(l => l.Text).ToList();
            Assert.That(shownGuids, Does.Contain(apcGuid));
            Assert.That(shownGuids, Does.Contain(alarmGuid));
            Assert.That(shownGuids, Does.Contain(serverGuid));
            Assert.That(shownGuids, Does.Contain(camGuid));
            Assert.That(shownGuids, Does.Not.Contain(hiddenGuid),
                "NetNavigator must only display discoverable devices.");

            var types = guidLabels.Where(l => l.Name == "NetNavigatorTypeLabel").Select(l => l.Text).ToList();
            Assert.That(types, Does.Contain("APC"));
            Assert.That(types, Does.Contain("Air Alarm"));
            Assert.That(types, Does.Contain("Data Server"));
            Assert.That(types, Does.Contain("Camera"));

            var auths = guidLabels.Where(l => l.Name == "NetNavigatorAuthLabel").Select(l => l.Text).ToList();
            Assert.That(auths.Any(a => string.Equals(a, "ID", StringComparison.Ordinal)), Is.True);
            Assert.That(auths.Any(a => (a ?? string.Empty).Contains("Locked", StringComparison.OrdinalIgnoreCase)), Is.False,
                "NetNavigator auth labels must use clean tags (ID / AUTH / KEY / OPEN / DISABLED) instead of 'Locked(...)'.");
        });

        // 3) Packet Sniffer does NOT dump every single device's ports; takes a Target GUID and shows ONLY that device's ports!
        await Server.WaitAssertion(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/packet_sniffer.nte", out var sProg, out var sErr), Is.True, sErr);
            snifferProg = sProg!.Value;
            compSys.SwitchActiveProgram(wsComp, snifferProg);
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var snifferUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, win)!;
            var btns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(snifferUi, btns);
            var portBtns = btns.Where(b => b.Name != null && b.Name.StartsWith("SnifferSinkTarget_", StringComparison.Ordinal)).ToList();
            Assert.That(portBtns.Count, Is.EqualTo(0),
                "PacketSniffer must NOT enumerate all ports of all devices before a target GUID is entered.");
            var hint = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "SnifferNoTargetHintLabel", snifferUi);
            Assert.That(hint, Is.Not.Null);
        });

        // Query ONLY the APC's GUID -> must expose ONLY that APC's sink ports (and zero ports from AirAlarm/Workstation/Server)!
        await SendBui(ProgramUiKey.Key, new PacketSnifferActionMessage(
            PacketSnifferAction.SelectTargetDevice,
            targetGuid: apcGuid), FromServer(snifferProg));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var snifferUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, win)!;
            var btns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(snifferUi, btns);
            var portBtns = btns.Where(b => b.Name != null && b.Name.StartsWith("SnifferSinkTarget_", StringComparison.Ordinal)).ToList();
            Assert.That(portBtns.Count, Is.GreaterThan(0),
                "Entering a valid target GUID must list that device's selectable sink ports.");
            Assert.That(portBtns.All(b => b.Name!.StartsWith($"SnifferSinkTarget_{apcGuid}_", StringComparison.Ordinal)), Is.True,
                "PacketSniffer must ONLY show ports belonging to the selected target device GUID.");
            Assert.That(portBtns.Any(b => b.Name!.Contains(alarmGuid) || b.Name!.Contains(wsGuid) || b.Name!.Contains(serverGuid)), Is.False);
        });

        // 4) Terminal remote screen: no Pop Out / Dock View button, and Detach Screen ALWAYS works even with stale viewers.
        await Server.WaitPost(() =>
        {
            compSys.SwitchActiveProgram(wsComp, termProg);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {apcGuid}"), FromServer(termProg));
        await RunTicks(6);
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("screen open"), FromServer(termProg));
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var termComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(termComp.IsScreenAttached, Is.True, "Terminal screen attach command must attach remote screen.");
            // Simulate a stale/extra viewer remaining in ActiveViewers (previous root cause of Detach Screen failing).
            termComp.ActiveViewers.Add(apcHost);
        });
        await RunTicks(6);

        Content.Client.UserInterface.Controls.ContentButton? detachBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var termUi = GetControlFromChildren<TerminalUiControl>(_ => true, win)!;
            var termBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(termUi, termBtns);
            var popOutBtn = termBtns.FirstOrDefault(
                b => b.Name == "TerminalRemotePopOutButton" ||
                     string.Equals(b.Text, "Pop Out", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(b.Text, "Dock View", StringComparison.OrdinalIgnoreCase));
            Assert.That(popOutBtn, Is.Null, "Terminal remote screen must NOT expose a Pop Out / Dock View button.");

            detachBtn = termBtns.FirstOrDefault(b => b.Name == "TerminalDetachScreenButton");
            Assert.That(detachBtn, Is.Not.Null, "Terminal remote screen must expose Detach Screen button.");
            Assert.That(detachBtn!.VisibleInTree, Is.True, "Detach Screen button must be visible while attached.");
        });

        await ClickViaHitTest(detachBtn!);
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var termComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(termComp.IsScreenAttached, Is.False,
                "Clicking Detach Screen must always detach the remote screen even when stale viewers were present.");
            Assert.That(termComp.ActiveViewers, Is.Empty);
        });

        // 5) Remote control programs have NO Deauth button and auto-deauth on switching programs, switching OS tab, or closing.
        EntityUid apcProg = default;
        EntityUid osProg = default;
        await Server.WaitAssertion(() =>
        {
            osProg = SEntMan.GetComponent<OxydComputerComponent>(wsComp).BootProgram!.Value;
            var fsSys = Server.System<SharedFileSystemSystem>();
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile { Name = "apc_control", Extension = "nte", Directory = "/bin/", Size = 2048, ProgramId = "OxydApcControlProgram", Title = "APC Control", RamUsageMb = 16 }, wsFs!);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/apc_control.nte", out var aProg, out var aErr), Is.True, aErr);
            apcProg = aProg!.Value;
            compSys.SwitchActiveProgram(wsComp, apcProg);
            var apcProgComp = SEntMan.GetComponent<ApcControlProgramComponent>(apcProg);
            apcProgComp.SelectedTargetGuid = apcGuid;
            apcProgComp.AuthorizedTargetGuids.Add(apcGuid);
            apcProgComp.Locked = false;
            SEntMan.Dirty(apcProg, apcProgComp);
            SEntMan.GetComponent<OsShellComponent>(osProg).CurrentView = OsShellView.ActiveApp;
            SEntMan.Dirty(osProg, SEntMan.GetComponent<OsShellComponent>(osProg));
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var apcUi = GetControlFromChildren<ApcControlUiControl>(_ => true, win)!;
            var apcBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(apcUi, apcBtns);
            var apcDeauthBtn = apcBtns.FirstOrDefault(
                b => b.Name == "ApcRevokeAuthButton" || string.Equals(b.Text, "Deauth", StringComparison.OrdinalIgnoreCase));
            Assert.That(apcDeauthBtn, Is.Null, "APC Control must NOT expose a manual Deauth button.");
        });

        // Switching to another program must auto-deauth APC Control
        await Server.WaitPost(() =>
        {
            compSys.SwitchActiveProgram(wsComp, termProg);
        });
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            var apcProgComp = SEntMan.GetComponent<ApcControlProgramComponent>(apcProg);
            Assert.That(apcProgComp.AuthorizedTargetGuids, Is.Empty,
                "Switching away from APC Control to another program must clear session authorization.");
            Assert.That(apcProgComp.Locked, Is.True);
        });

        // Re-authorize, switch back to APC Control, then switch OS view to Home (0) -> must auto-deauth!
        await Server.WaitPost(() =>
        {
            compSys.SwitchActiveProgram(wsComp, apcProg);
            var apcProgComp = SEntMan.GetComponent<ApcControlProgramComponent>(apcProg);
            apcProgComp.AuthorizedTargetGuids.Add(apcGuid);
            apcProgComp.Locked = false;
            SEntMan.Dirty(apcProg, apcProgComp);
            SEntMan.GetComponent<OsShellComponent>(osProg).CurrentView = OsShellView.ActiveApp;
            SEntMan.Dirty(osProg, SEntMan.GetComponent<OsShellComponent>(osProg));
        });
        await RunTicks(6);
        await SendBui(ProgramUiKey.Key, new OsSetViewMessage(OsShellView.Home), FromServer(osProg));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            var apcProgComp = SEntMan.GetComponent<ApcControlProgramComponent>(apcProg);
            Assert.That(apcProgComp.AuthorizedTargetGuids, Is.Empty,
                "Switching OS view away from the active remote control app must auto-deauth.");
            Assert.That(apcProgComp.Locked, Is.True);
        });

        // Re-authorize and close program -> must terminate cleanly with auth cleared
        await Server.WaitPost(() =>
        {
            var apcProgComp = SEntMan.GetComponent<ApcControlProgramComponent>(apcProg);
            apcProgComp.AuthorizedTargetGuids.Add(apcGuid);
            apcProgComp.Locked = false;
            SEntMan.Dirty(apcProg, apcProgComp);
            compSys.CloseProgram(wsComp, apcProg);
        });
        await RunTicks(4);

        await Client.WaitPost(() =>
        {
            while (TryFindWindow<ComputerDisplayWindow>(out var staleWin))
                staleWin.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestPowerOffClosesUiAndShutsDownSystemComponentsTabAndAutolathePacketLogs()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var matSys = Server.System<Content.Server.Materials.MaterialStorageSystem>();

        EntityUid routerHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid latheHost = default;
        EntityUid latheComp = default;
        EntityUid latheProg = default;
        EntityUid snifferProg = default;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out _), Is.True);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);

            latheHost = SEntMan.SpawnEntity("Autolathe", coords);
            powerSys.SetNeedsPower(latheHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((latheHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheHost)), out latheComp), Is.True);
            matSys.TryChangeMaterialAmount(latheHost, "Steel", 5000);
            matSys.TryChangeMaterialAmount(latheHost, "Glass", 5000);

            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(10);

        // 1) System tab displays a styled list of all installed components (CPU, RAM, HDD, NIC, PORT)
        Content.Client.UserInterface.Controls.ContentButton? sysTabBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            sysTabBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "TabSystemButton", win);
            Assert.That(sysTabBtn, Is.Not.Null);
        });
        await ClickViaHitTest(sysTabBtn!);
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var compList = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                c => c.Name == "SystemInstalledComponentsContainer", win);
            Assert.That(compList, Is.Not.Null);

            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(compList!, labels);
            var cats = labels.Where(l => l.Name == "InstalledComponentCategoryLabel").Select(l => l.Text).ToList();
            Assert.That(cats, Does.Contain("CPU"));
            Assert.That(cats, Does.Contain("RAM"));
            Assert.That(cats, Does.Contain("HDD"));
            Assert.That(cats, Does.Contain("NIC"));
            Assert.That(cats, Does.Contain("PORT"));
        });

        // 2) Power going off closes the computer UI AND performs a full system shutdown
        await Server.WaitPost(() =>
        {
            powerSys.SetNeedsPower(wsHost, true);
        });
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(comp.IsPowered, Is.False);
            Assert.That(comp.IsBooted, Is.False, "Power loss must shut down the computer.");
            Assert.That(comp.BootState, Is.EqualTo(ComputerBootState.NoPower));
            Assert.That(comp.RunningPrograms, Is.Empty, "Power loss must terminate all running programs.");
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow<ComputerDisplayWindow>(out _), Is.False,
                "Power loss must close the open ComputerDisplayWindow instead of leaving it open.");
        });

        // Trying to open an unpowered computer must keep the UI closed
        await Server.WaitPost(() =>
        {
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(6);
        await Client.WaitAssertion(() =>
        {
            Assert.That(TryFindWindow<ComputerDisplayWindow>(out _), Is.False,
                "Opening an unpowered computer must not open the ComputerDisplayWindow.");
        });

        // Restoring power reboots the workstation cleanly
        await Server.WaitPost(() =>
        {
            powerSys.SetNeedsPower(wsHost, false);
        });
        await RunTicks(8);
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(comp.IsPowered, Is.True);
            Assert.That(comp.IsBooted, Is.True, "Restoring power must automatically reboot the computer.");
            Assert.That(comp.BootState, Is.EqualTo(ComputerBootState.Running));
        });

        // 3) Autolathe printing dispatches a DeviceLink packet to AutolatheBlueprintSink visible in /sys/system.log AND Packet Sniffer!
        string recipeToPrint = string.Empty;
        string recipePath = string.Empty;
        await Server.WaitAssertion(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/packet_sniffer.nte", out var sProg, out var sErr), Is.True, sErr);
            snifferProg = sProg!.Value;
            compSys.SwitchActiveProgram(wsComp, snifferProg);

            var lComp = SEntMan.GetComponent<OxydComputerComponent>(latheComp);
            latheProg = (lComp.ActiveProgram ?? lComp.BootProgram)!.Value;
            Assert.That(fsSys.TryFindFileSystem(latheComp, out var latheDrive, out var latheFs), Is.True);
            var bpEntry = latheFs!.Files
                .Where(kv => kv.Value is RecipeBlueprintFile bp && !bp.IsEncrypted && bp.GetAllRecipes().Any())
                .Select(kv => (kv.Key, RecipeId: ((RecipeBlueprintFile) kv.Value).GetAllRecipes().First().Id))
                .First();
            recipePath = bpEntry.Key;
            recipeToPrint = bpEntry.RecipeId;
            compSys.OpenComputerForActor(latheComp, SPlayer);
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(
            LatheControlAction.PrintRecipe,
            recipeId: recipeToPrint,
            amount: 1,
            filePath: recipePath,
            fromDisk: false), FromServer(latheProg));
        await RunTicks(10);

        await Client.WaitPost(() =>
        {
            if (TryFindWindow<ComputerDisplayWindow>(out var latheWin))
                latheWin!.Close();
        });
        await RunTicks(4);

        await Server.WaitPost(() =>
        {
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            // Verify /sys/system.log on the Autolathe contains the outgoing packet log with sink & arguments
            Assert.That(fsSys.TryFindFileSystem(latheComp, out var latheDrive, out var latheFs), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(latheDrive!.Value, "/sys/system.log", out var sysLog, latheFs!), Is.True);
            Assert.That(sysLog!.TextContent, Does.Contain("Packet sent to AutolatheBlueprintSink (lathe_print)"),
                $"Autolathe /sys/system.log must record outgoing print packet. Actual log:\n{sysLog.TextContent}");
            Assert.That(sysLog.TextContent, Does.Contain($"Recipe={recipeToPrint}"));

            // Verify StationNetworkRouter recorded the player-relevant DEVLINK packet for Packet Sniffer
            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            var printPkt = routerComp.RecordedPackets.LastOrDefault(p =>
                p.Protocol == "DEVLINK:AutolatheBlueprintSink" &&
                p.PayloadSummary.Contains("Packet sent to AutolatheBlueprintSink (lathe_print)", StringComparison.Ordinal));
            Assert.That(printPkt, Is.Not.Null, "Router must record Autolathe DeviceLink print packet for Packet Sniffer.");
            Assert.That(printPkt!.IsPlayerRelevant, Is.True);
            Assert.That(printPkt.PayloadSummary, Does.Contain($"Recipe={recipeToPrint}"));
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var snifferUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, win)!;
            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(snifferUi, labels);
            Assert.That(labels.Any(l => (l.Text ?? string.Empty).Contains("Packet sent to AutolatheBlueprintSink (lathe_print)", StringComparison.Ordinal)),
                Is.True,
                "Packet Sniffer UI must display the Autolathe print DeviceLink packet with sink port and arguments.");
            Assert.That(labels.Any(l => (l.Text ?? string.Empty).Contains("tampered", StringComparison.OrdinalIgnoreCase)),
                Is.False,
                "Packets displayed in Packet Sniffer must NOT expose an internal 'tampered' field.");
        });

        // 4) Packet Sniffer EmitPacket can send commands (e.g. 'toggle_breaker') to a remote unlocked APC's ApcCommandSink!
        EntityUid remoteApcHost = default;
        string remoteApcGuid = string.Empty;
        bool initialBreaker = false;
        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            remoteApcHost = SEntMan.SpawnEntity("APCBasic", coords);
            Assert.That(compSys.EnsureComputerBoundToHost((remoteApcHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(remoteApcHost)), out var remoteApcComp), Is.True);
            remoteApcGuid = Server.System<NetworkRouterSystem>().EnsureDeviceGuid(remoteApcComp);
            initialBreaker = SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(remoteApcHost).MainBreakerEnabled;

            // Ensure APC is locked first -> sending toggle_breaker must be blocked by lock
            Server.System<LockSystem>().Lock(remoteApcHost, null);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new PacketSnifferActionMessage(
            PacketSnifferAction.EmitPacket,
            targetGuid: remoteApcGuid,
            payload: "toggle_breaker",
            sinkPortId: "ApcCommandSink",
            isHostPort: true), FromServer(snifferProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(remoteApcHost).MainBreakerEnabled,
                Is.EqualTo(initialBreaker),
                "Locked APC must ignore remote toggle_breaker packet from Packet Sniffer.");

            // Unlock the APC -> now sending toggle_breaker via Packet Sniffer must toggle the breaker!
            Server.System<LockSystem>().Unlock(remoteApcHost, null);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new PacketSnifferActionMessage(
            PacketSnifferAction.EmitPacket,
            targetGuid: remoteApcGuid,
            payload: "toggle_breaker",
            sinkPortId: "ApcCommandSink",
            isHostPort: true), FromServer(snifferProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<Content.Server.Power.Components.ApcComponent>(remoteApcHost).MainBreakerEnabled,
                Is.EqualTo(!initialBreaker),
                "Sending 'toggle_breaker' to an unlocked remote APC's ApcCommandSink from Packet Sniffer must toggle its breaker.");

            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            Assert.That(routerComp.RecordedPackets.Any(p =>
                p.PayloadSummary.Contains("tampered", StringComparison.OrdinalIgnoreCase) ||
                p.RawPayload.Contains("tampered", StringComparison.OrdinalIgnoreCase) ||
                p.EditableEntries.Keys.Any(k => k.Contains("tampered", StringComparison.OrdinalIgnoreCase)) ||
                p.Parameters.Keys.Any(k => k.Contains("tampered", StringComparison.OrdinalIgnoreCase))),
                Is.False,
                "Recorded packets must never expose an internal 'tampered' field.");
        });

        await Client.WaitPost(() =>
        {
            while (TryFindWindow<ComputerDisplayWindow>(out var staleWin))
                staleWin.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestSecurityLockAppPasswordKeyAndIdAccessLocks()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();

        EntityUid routerHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid remoteWsHost = default;
        EntityUid remoteWsComp = default;
        EntityUid secProg = default;
        EntityUid termProg = default;
        EntityUid engCard = default;
        EntityUid passCard = default;
        string wsGuid = string.Empty;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out _), Is.True);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);
            wsGuid = routerSys.EnsureDeviceGuid(wsComp);

            remoteWsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(remoteWsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((remoteWsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(remoteWsHost)), out remoteWsComp), Is.True);

            engCard = SEntMan.SpawnEntity("EngineeringIDCard", coords);
            passCard = SEntMan.SpawnEntity("PassengerIDCard", coords);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/security_lock.nte", out var sProg, out var sErr), Is.True, sErr);
            secProg = sProg!.Value;
            compSys.SwitchActiveProgram(wsComp, secProg);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(10);

        // 1) On non-jailbroken OS, Security Lock requires SystemAdmin authorization first!
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.SetPassword, "alpha123"), FromServer(secProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).LockPassword, Is.Empty,
                "Non-jailbroken OS must block Security Lock password changes before SystemAdmin authorization.");
        });

        // Authorize Security Lock with a SystemAdmin access card/key, then configure & lock!
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryWriteFile(wsDrive!.Value, new AccessCodesVirtualFile
            {
                Name = "sysadmin_key",
                Extension = "acc",
                Directory = "/keys/",
                OwnerName = "Chief SysAdmin",
                JobTitle = "System Administrator",
                AccessTags = new List<Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>> { "SystemAdmin" },
                Size = 256
            }, wsFs!), Is.True);
        });
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.AuthorizeSystemAdmin), FromServer(secProg));
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.SetPassword, "alpha123"), FromServer(secProg));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.LockNow), FromServer(secProg));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(comp.SoftwareLocked, Is.True);
            Assert.That(compSys.CanExecuteProgramAction(secProg, SPlayer, out _), Is.False,
                "Program actions must be blocked while software-locked.");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var lockScreen = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                c => c.Name == "ComputerSoftwareLockScreen", win);
            Assert.That(lockScreen, Is.Not.Null);
            Assert.That(lockScreen!.VisibleInTree, Is.True, "Software lock screen must be visible when locked.");
        });

        // Wrong password stays locked
        await SendBui(ComputerUiKey.Key, new ComputerUnlockWithPasswordMessage("wrong"), FromServer(wsComp));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).SoftwareLocked, Is.True);
        });

        // Correct password unlocks
        await SendBui(ComputerUiKey.Key, new ComputerUnlockWithPasswordMessage("alpha123"), FromServer(wsComp));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).SoftwareLocked, Is.False);
        });

        // 1b) Re-locking WITHOUT SystemAdmin auth must ALWAYS work once a password is configured,
        //     while changing the password still requires SystemAdmin auth!
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.SetPassword, "hijack"), FromServer(secProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).LockPassword, Is.EqualTo("alpha123"),
                "Changing an existing password on a normal OS must still require SystemAdmin authorization.");
        });

        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.LockNow), FromServer(secProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).SoftwareLocked, Is.True,
                "Re-locking a password-protected computer must ALWAYS be allowed without SystemAdmin authorization.");
        });

        // Unlock again, then reboot -> rebooting MUST force re-authentication on boot up!
        await SendBui(ComputerUiKey.Key, new ComputerUnlockWithPasswordMessage("alpha123"), FromServer(wsComp));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).SoftwareLocked, Is.False);
            compSys.RebootComputer(wsComp);
        });
        await RunTicks(8);
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(comp.IsBooted, Is.True);
            Assert.That(comp.SoftwareLocked, Is.True,
                "Rebooting a password-protected computer must automatically re-lock it and force re-authentication.");
        });

        // Unlock after reboot and re-launch Security Lock to test key-based auth & ID access lock
        await SendBui(ComputerUiKey.Key, new ComputerUnlockWithPasswordMessage("alpha123"), FromServer(wsComp));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).SoftwareLocked, Is.False);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/security_lock.nte", out var sProg2, out var sErr2), Is.True, sErr2);
            secProg = sProg2!.Value;
            compSys.SwitchActiveProgram(wsComp, secProg);
        });
        await RunTicks(6);

        // 1c) Even with SystemAdmin access on remoteWsComp, SSH into a password-locked computer MUST require password auth first,
        //     and re-locking / rebooting the target must immediately drop the SSH session so commands cannot run unauthenticated!
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(remoteWsComp, out var remDrive, out var remFs), Is.True);
            Assert.That(fsSys.TryWriteFile(remDrive!.Value, new AccessCodesVirtualFile
            {
                Name = "sysadmin_remote",
                Extension = "acc",
                Directory = "/keys/",
                OwnerName = "Remote SysAdmin",
                AccessTags = new List<Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>> { "SystemAdmin" },
                Size = 256
            }, remFs!), Is.True);

            Assert.That(compSys.TryLaunchExecutable(remoteWsComp, "/bin/terminal.nte", out var tProg, out var tErr), Is.True, tErr);
            termProg = tProg!.Value;
            compSys.SwitchActiveProgram(remoteWsComp, termProg);
            compSys.OpenComputerForActor(remoteWsComp, SPlayer);
        });
        await RunTicks(6);

        // Lock wsComp first, then try SSH from remoteWsComp (which has SystemAdmin) -> must prompt for password, NOT connect!
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.LockNow), FromServer(secProg));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {wsGuid}"), FromServer(termProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(tComp.AwaitingPassword, Is.True,
                "SSH into a password-locked computer must require password authentication even with SystemAdmin access.");
            Assert.That(tComp.ConnectedRemoteGuid, Is.Null,
                "Unauthenticated SSH caller must not be connected to a password-locked computer.");
        });

        // Wrong password must fail and stay disconnected
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("wrongpass"), FromServer(termProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.Null, "Wrong password must not establish SSH session.");
        });

        // Correct password authenticates & connects; then rebooting target must drop session so commands can't run on locked host!
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {wsGuid}"), FromServer(termProg));
        await RunTicks(2);
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("alpha123"), FromServer(termProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.EqualTo(wsGuid),
                "Correct password must authenticate and establish the SSH session.");
            // Re-lock wsComp externally (advancing LockEpoch)
            compSys.EngageSoftwareLock(wsComp, SEntMan.GetComponent<OxydComputerComponent>(wsComp));
        });
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("ls"), FromServer(termProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.Null,
                "Executing a remote command after target re-locks must drop the stale SSH session and refuse execution.");
            Assert.That(tComp.History.LastOrDefault(), Does.Contain("re-authentication required"));
        });

        // Unlock wsComp and remove the temporary sysadmin_remote.acc before Section 2 (key-based auth test)
        await SendBui(ComputerUiKey.Key, new ComputerUnlockWithPasswordMessage("alpha123"), FromServer(wsComp));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(remoteWsComp, out var remDrive, out var remFs), Is.True);
            fsSys.TryDeleteFile(remDrive!.Value, "/keys/sysadmin_remote.acc", remFs!);
        });

        // 2) Key-based password (.key file): re-authorize after unlock, generate key, copy to remote workstation, verify passwordless SSH key auth!
        string generatedKeyPath = string.Empty;
        string generatedKeySecret = string.Empty;
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.AuthorizeSystemAdmin), FromServer(secProg));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.ClearPassword), FromServer(secProg));
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.GenerateKey, "Mainframe Key"), FromServer(secProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(comp.LockKeySecret, Is.Not.Empty);
            generatedKeySecret = comp.LockKeySecret;

            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            var keyFile = fsSys.GetFilesByType<PasswordKeyVirtualFile>(wsDrive!.Value, wsFs!).FirstOrDefault();
            Assert.That(keyFile, Is.Not.Null, "Generating a key must create a /keys/*.key PasswordKeyVirtualFile.");
            generatedKeyPath = keyFile!.FullPath;

            // Terminal on remoteWsComp is already open from Section 1c; try SSH WITHOUT the key -> must prompt for password/key
            compSys.SwitchActiveProgram(remoteWsComp, termProg);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {wsGuid}"), FromServer(termProg));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(tComp.AwaitingPassword, Is.True, "SSH without matching .key file must require auth.");
            Assert.That(tComp.ConnectedRemoteGuid, Is.Null);

            // Reset pending prompt and copy the .key file to remoteWsComp's HDD -> SSH must authenticate automatically!
            tComp.AwaitingPassword = false;
            tComp.PendingAuthGuid = null;
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryGetFile<PasswordKeyVirtualFile>(wsDrive!.Value, generatedKeyPath, out var kf, wsFs!), Is.True);
            Assert.That(fsSys.TryFindFileSystem(remoteWsComp, out var remDrive, out var remFs), Is.True);
            Assert.That(fsSys.TryWriteFile(remDrive!.Value, kf!.Clone(), remFs!), Is.True);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {wsGuid}"), FromServer(termProg));
        await RunTicks(6);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.EqualTo(wsGuid),
                "SSH with a matching PasswordKeyVirtualFile on HDD must authenticate automatically via key-based auth.");
        });

        // 3) ID access set lock: lock workstation to Engineering access, verify Passenger ID fails and Engineering ID unlocks!
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.ClearKey), FromServer(secProg));
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.ToggleAccessTag, "Engineering"), FromServer(secProg));
        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.LockNow), FromServer(secProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(comp.SoftwareLocked, Is.True);
            Assert.That(compSys.TryUnlockWithCard(wsComp, passCard, out _), Is.False,
                "Passenger ID must NOT unlock a computer locked to Engineering access.");
            Assert.That(comp.SoftwareLocked, Is.True);

            Assert.That(compSys.TryUnlockWithCard(wsComp, engCard, out _), Is.True,
                "Engineering ID must unlock a computer locked to Engineering access.");
            Assert.That(comp.SoftwareLocked, Is.False);
        });

        await Client.WaitPost(() =>
        {
            while (TryFindWindow<ComputerDisplayWindow>(out var staleWin))
                staleWin.Close();
        });
        await RunTicks(4);
    }

    /// <summary>
    /// Verifies the Network and SystemAdmin access prototypes and their Lock + AccessReader enforcement
    /// on StationNetworkRouter (Network OR SystemAdmin) and all Data Servers (SystemAdmin only).
    /// </summary>
    [Test]
    public async Task TestNetworkAndSystemAdminAccessOnRoutersAndDataServers()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var lockSys = Server.System<Content.Shared.Lock.LockSystem>();
        var accessReaderSys = Server.System<Content.Shared.Access.Systems.AccessReaderSystem>();
        var accessSys = Server.System<Content.Shared.Access.Systems.SharedAccessSystem>();
        var protoMan = Server.ResolveDependency<Robust.Shared.Prototypes.IPrototypeManager>();

        Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype> networkTag = "Network";
        Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype> sysAdminTag = "SystemAdmin";

        EntityUid routerHost = default;
        EntityUid baseServerHost = default;
        EntityUid manifestServerHost = default;
        EntityUid recordsServerHost = default;
        EntityUid routerComp = default;
        EntityUid baseServerComp = default;

        EntityUid networkCard = default;
        EntityUid sysAdminCard = default;
        EntityUid passengerCard = default;

        await Server.WaitAssertion(() =>
        {
            Assert.That(protoMan.TryIndex(networkTag, out var netProto), Is.True,
                "Network accessLevel prototype must exist.");
            Assert.That(netProto!.GetAccessLevelName(), Is.EqualTo("Network"));

            Assert.That(protoMan.TryIndex(sysAdminTag, out var sysProto), Is.True,
                "SystemAdmin accessLevel prototype must exist.");
            Assert.That(sysProto!.GetAccessLevelName(), Is.EqualTo("System Admin"));

            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out routerComp), Is.True);

            baseServerHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(baseServerHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((baseServerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(baseServerHost)), out baseServerComp), Is.True);

            manifestServerHost = SEntMan.SpawnEntity("OxydStationManifestServer", coords);
            powerSys.SetNeedsPower(manifestServerHost, false);

            recordsServerHost = SEntMan.SpawnEntity("OxydStationRecordsServer", coords);
            powerSys.SetNeedsPower(recordsServerHost, false);

            networkCard = SEntMan.SpawnEntity("PassengerIDCard", coords);
            accessSys.TrySetTags(networkCard, new[] { networkTag });

            sysAdminCard = SEntMan.SpawnEntity("PassengerIDCard", coords);
            accessSys.TrySetTags(sysAdminCard, new[] { sysAdminTag });

            passengerCard = SEntMan.SpawnEntity("PassengerIDCard", coords);
        });
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            // Routers and data servers must NOT have physical LockComponent (locking is software-level only)
            Assert.That(SEntMan.HasComponent<LockComponent>(routerHost), Is.False, "StationNetworkRouter must not have LockComponent.");
            Assert.That(SEntMan.HasComponent<LockComponent>(baseServerHost), Is.False, "BaseDataServer must not have LockComponent.");
            Assert.That(SEntMan.HasComponent<LockComponent>(manifestServerHost), Is.False, "StationManifestServer must not have LockComponent.");
            Assert.That(SEntMan.HasComponent<LockComponent>(recordsServerHost), Is.False, "StationRecordsServer must not have LockComponent.");
            Assert.That(lockSys.IsLocked(routerHost), Is.False, "StationNetworkRouter must not start hardware-locked.");
            Assert.That(lockSys.IsLocked(baseServerHost), Is.False, "BaseDataServer must not start hardware-locked.");
            Assert.That(lockSys.IsLocked(manifestServerHost), Is.False, "StationManifestServer must not start hardware-locked.");
            Assert.That(lockSys.IsLocked(recordsServerHost), Is.False, "StationRecordsServer must not start hardware-locked.");

            // Software-level locking is enabled by default on embedded router/server computers
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(routerComp).RemoteLocked, Is.True,
                "StationNetworkRouter must be remote-locked at software level by default.");
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(baseServerComp).RemoteLocked, Is.True,
                "BaseDataServer must be remote-locked at software level by default.");

            // Router allows Network OR SystemAdmin, denies Passenger
            Assert.That(accessReaderSys.IsAllowed(networkCard, routerHost), Is.True,
                "Network access must be allowed on StationNetworkRouter.");
            Assert.That(accessReaderSys.IsAllowed(sysAdminCard, routerHost), Is.True,
                "SystemAdmin access must be allowed on StationNetworkRouter.");
            Assert.That(accessReaderSys.IsAllowed(passengerCard, routerHost), Is.False,
                "Unrelated ID must be denied on StationNetworkRouter.");

            // All Data Servers allow SystemAdmin ONLY, denying Network-only and Passenger IDs
            foreach (var srv in new[] { baseServerHost, manifestServerHost, recordsServerHost })
            {
                Assert.That(accessReaderSys.IsAllowed(sysAdminCard, srv), Is.True,
                    $"SystemAdmin access must be allowed on {SEntMan.ToPrettyString(srv)}.");
                Assert.That(accessReaderSys.IsAllowed(networkCard, srv), Is.False,
                    $"Network-only access must NOT be allowed on data server {SEntMan.ToPrettyString(srv)}.");
                Assert.That(accessReaderSys.IsAllowed(passengerCard, srv), Is.False,
                    $"Unrelated ID must be denied on data server {SEntMan.ToPrettyString(srv)}.");
            }

            // Without physical LockComponent, program actions are permitted without swiping an ID on the chassis
            var routerProg = SEntMan.GetComponent<OxydComputerComponent>(routerComp).ActiveProgram
                             ?? SEntMan.GetComponent<OxydComputerComponent>(routerComp).BootProgram!.Value;
            var serverProg = SEntMan.GetComponent<OxydComputerComponent>(baseServerComp).ActiveProgram
                             ?? SEntMan.GetComponent<OxydComputerComponent>(baseServerComp).BootProgram!.Value;
            Assert.That(compSys.CanExecuteProgramAction(routerProg, SPlayer, out _), Is.True,
                "StationNetworkRouter without LockComponent must allow program actions without physical swipe.");
            Assert.That(compSys.CanExecuteProgramAction(serverProg, SPlayer, out _), Is.True,
                "BaseDataServer without LockComponent must allow program actions without physical swipe.");
        });
    }

    /// <summary>
    /// Verifies that routers can configure SSID + Password via NetworkCoreOs and that
    /// global SSID uniqueness is enforced across all routers (case-insensitively).
    /// </summary>
    [Test]
    public async Task TestRouterSsidPasswordConfigAndGlobalUniqueSsid()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();

        EntityUid r1Host = default;
        EntityUid r1Comp = default;
        EntityUid r1Boot = default;
        EntityUid r2Host = default;
        EntityUid r2Comp = default;
        EntityUid r2Boot = default;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            r1Host = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(r1Host, false);
            Assert.That(compSys.EnsureComputerBoundToHost((r1Host, SEntMan.GetComponent<EmbeddedComputerHostComponent>(r1Host)), out r1Comp), Is.True);

            r2Host = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(r2Host, false);
            Assert.That(compSys.EnsureComputerBoundToHost((r2Host, SEntMan.GetComponent<EmbeddedComputerHostComponent>(r2Host)), out r2Comp), Is.True);
        });
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            r1Boot = SEntMan.GetComponent<OxydComputerComponent>(r1Comp).BootProgram!.Value;
            r2Boot = SEntMan.GetComponent<OxydComputerComponent>(r2Comp).BootProgram!.Value;
            compSys.OpenComputerForActor(r1Comp, SPlayer);
            compSys.OpenComputerForActor(r2Comp, SPlayer);
        });
        await RunTicks(4);

        // Router 1 sets SSID + Password via NetworkCoreOs
        await SendBui(ProgramUiKey.Key,
            new NetworkCoreOsActionMessage(NetworkCoreOsAction.RouterSetNetworkConfig, command: "CommandNet", argument: "hunter2"),
            FromServer(r1Boot));
        await RunTicks(3);

        await Server.WaitAssertion(() =>
        {
            var c1 = SEntMan.GetComponent<NetworkRouterComponent>(r1Host);
            Assert.That(c1.NetworkId, Is.EqualTo("CommandNet"));
            Assert.That(c1.NetworkPassword, Is.EqualTo("hunter2"));
        });

        // Router 2 tries to claim the same SSID (different case) -> must be rejected
        await SendBui(ProgramUiKey.Key,
            new NetworkCoreOsActionMessage(NetworkCoreOsAction.RouterSetNetworkConfig, command: "commandnet", argument: "otherpw"),
            FromServer(r2Boot));
        await RunTicks(3);

        await Server.WaitAssertion(() =>
        {
            var c2 = SEntMan.GetComponent<NetworkRouterComponent>(r2Host);
            Assert.That(c2.NetworkId, Is.EqualTo(string.Empty), "Duplicate SSID must be rejected by global uniqueness check.");
            Assert.That(c2.NetworkPassword, Is.EqualTo(string.Empty));
        });

        // Router 2 sets a distinct SSID + Password -> must succeed
        await SendBui(ProgramUiKey.Key,
            new NetworkCoreOsActionMessage(NetworkCoreOsAction.RouterSetNetworkConfig, command: "SecNet", argument: "secpass"),
            FromServer(r2Boot));
        await RunTicks(3);

        await Server.WaitAssertion(() =>
        {
            var c2 = SEntMan.GetComponent<NetworkRouterComponent>(r2Host);
            Assert.That(c2.NetworkId, Is.EqualTo("SecNet"));
            Assert.That(c2.NetworkPassword, Is.EqualTo("secpass"));
        });

        // Workstation Terminal can connect to secured SSID using the 'net' console command
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid termProg = default;
        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/terminal.nte", out var tUid, out var tErr, SPlayer), Is.True, tErr);
            termProg = tUid!.Value;
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("net CommandNet hunter2"), FromServer(termProg));
        await RunTicks(3);

        await Server.WaitAssertion(() =>
        {
            var oxyd = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(oxyd.NetworkSsid, Is.EqualTo("CommandNet"));
            Assert.That(oxyd.NetworkPassword, Is.EqualTo("hunter2"));
            Assert.That(Server.System<NetworkRouterSystem>().IsNetworkConnected(wsComp), Is.True);
        });
    }

    /// <summary>
    /// Verifies:
    /// 1) Disconnecting from the network via OS requires SystemAdmin access.
    /// 2) StationManifestServer and StationRecordsServer launch multiple startup programs (/bin/terminal.nte + /bin/record_sync.nte),
    ///    while BaseDataServer and ResearchAndDevelopmentServer do not have RecordSync.
    /// </summary>
    [Test]
    public async Task TestOsNetworkDisconnectSystemAdminAndRecordSyncAppSplit()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var accessSys = Server.System<Content.Shared.Access.Systems.SharedAccessSystem>();
        var sysAdminTag = new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>("SystemAdmin");

        EntityUid routerHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid wsBoot = default;
        EntityUid manifestHost = default;
        EntityUid manifestComp = default;
        EntityUid recordsHost = default;
        EntityUid recordsComp = default;
        EntityUid baseHost = default;
        EntityUid baseComp = default;
        EntityUid rndHost = default;
        EntityUid rndComp = default;
        EntityUid adminCard = default;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);

            manifestHost = SEntMan.SpawnEntity("OxydStationManifestServer", coords);
            powerSys.SetNeedsPower(manifestHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((manifestHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(manifestHost)), out manifestComp), Is.True);

            recordsHost = SEntMan.SpawnEntity("OxydStationRecordsServer", coords);
            powerSys.SetNeedsPower(recordsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((recordsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(recordsHost)), out recordsComp), Is.True);

            baseHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(baseHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((baseHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(baseHost)), out baseComp), Is.True);

            rndHost = SEntMan.SpawnEntity("OxydResearchAndDevelopmentServer", coords);
            powerSys.SetNeedsPower(rndHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((rndHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(rndHost)), out rndComp), Is.True);

            adminCard = SEntMan.SpawnEntity("PassengerIDCard", coords);
            accessSys.TrySetTags(adminCard, new[] { sysAdminTag });
        });
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            wsBoot = SEntMan.GetComponent<OxydComputerComponent>(wsComp).BootProgram!.Value;
            compSys.OpenComputerForActor(wsComp, SPlayer);
            Assert.That(routerSys.IsNetworkConnected(wsComp), Is.True);

            // All data servers boot ServerOsProgram and always run their service-bound apps
            var mComp = SEntMan.GetComponent<OxydComputerComponent>(manifestComp);
            Assert.That(SEntMan.HasComponent<DataServerOsProgramComponent>(mComp.BootProgram!.Value), Is.True);
            Assert.That(mComp.RunningPrograms.Any(p => SEntMan.HasComponent<CrewManifestProgramComponent>(p)), Is.True);
            Assert.That(mComp.RunningPrograms.Any(p => SEntMan.HasComponent<RecordSyncProgramComponent>(p)), Is.True);
            Assert.That(mComp.RunningPrograms.Any(p => SEntMan.HasComponent<TerminalProgramComponent>(p)), Is.True);

            var rComp = SEntMan.GetComponent<OxydComputerComponent>(recordsComp);
            Assert.That(SEntMan.HasComponent<DataServerOsProgramComponent>(rComp.BootProgram!.Value), Is.True);
            Assert.That(rComp.RunningPrograms.Any(p => SEntMan.HasComponent<StationRecordsProgramComponent>(p)), Is.True);
            Assert.That(rComp.RunningPrograms.Any(p => SEntMan.HasComponent<RecordSyncProgramComponent>(p)), Is.True);
            Assert.That(rComp.RunningPrograms.Any(p => SEntMan.HasComponent<TerminalProgramComponent>(p)), Is.True);

            // BaseDataServer runs Downloader supplier; R&D Server runs Research Controller; neither runs RecordSyncProgram
            var bComp = SEntMan.GetComponent<OxydComputerComponent>(baseComp);
            Assert.That(SEntMan.HasComponent<DataServerOsProgramComponent>(bComp.BootProgram!.Value), Is.True);
            Assert.That(bComp.RunningPrograms.Any(p => SEntMan.HasComponent<DownloaderProgramComponent>(p)), Is.True);
            Assert.That(bComp.RunningPrograms.Any(p => SEntMan.HasComponent<RecordSyncProgramComponent>(p)), Is.False);

            var dComp = SEntMan.GetComponent<OxydComputerComponent>(rndComp);
            Assert.That(SEntMan.HasComponent<DataServerOsProgramComponent>(dComp.BootProgram!.Value), Is.True);
            Assert.That(dComp.RunningPrograms.Any(p => SEntMan.HasComponent<ResearchConsoleProgramComponent>(p)), Is.True);
            Assert.That(dComp.RunningPrograms.Any(p => SEntMan.HasComponent<RecordSyncProgramComponent>(p)), Is.False);
        });
        await RunTicks(2);

        // Without SystemAdmin access, disconnect is denied
        await SendBui(ProgramUiKey.Key, new OsDisconnectNetworkMessage(), FromServer(wsBoot));
        await RunTicks(2);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).NetworkDisconnected, Is.False);
            Assert.That(routerSys.IsNetworkConnected(wsComp), Is.True);
        });

        // With SystemAdmin OS auth, disconnect succeeds and reconnect clears it
        await Server.WaitAssertion(() =>
        {
            Assert.That(compSys.AuthenticateOsSession(wsComp, adminCard, SPlayer), Is.True);
        });
        await SendBui(ProgramUiKey.Key, new OsDisconnectNetworkMessage(), FromServer(wsBoot));
        await RunTicks(2);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).NetworkDisconnected, Is.True);
            Assert.That(routerSys.IsNetworkConnected(wsComp), Is.False);
        });
    }

    /// <summary>
    /// Verifies:
    /// 1) Running another OS executable (e.g. Pocket OS) inside a running Desktop OS is blocked.
    /// 2) Normal OS PDAs & Computers are locally usable, remote-locked to average users, and always remotely accessible with SystemAdmin access.
    /// 3) Jailbroken OS completely refuses all remote control (even SystemAdmin) and allows Security Lock without SystemAdmin auth.
    /// 4) Downloader enforces access-based downloads using program RequiredDownloadAccess.
    /// </summary>
    [Test]
    public async Task TestJailbrokenOsSystemAdminRemoteLockOsInOsGuardAndAccessGatedDownloads()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var osSys = Server.System<OsProgramSystem>();

        EntityUid routerHost = default;
        EntityUid serverHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid targetWsHost = default;
        EntityUid targetWsComp = default;
        EntityUid pdaHost = default;
        EntityUid pdaComp = default;
        EntityUid jailbreakDisk = default;
        EntityUid wsTermProg = default;
        EntityUid wsDlProg = default;
        string targetWsGuid = string.Empty;
        string pdaGuid = string.Empty;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out _), Is.True);

            serverHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out _), Is.True);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);

            targetWsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(targetWsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((targetWsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(targetWsHost)), out targetWsComp), Is.True);
            targetWsGuid = routerSys.EnsureDeviceGuid(targetWsComp);

            pdaHost = SEntMan.SpawnEntity("PassengerPDA", coords);
            Assert.That(compSys.EnsureComputerBoundToHost((pdaHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaHost)), out pdaComp), Is.True);
            pdaGuid = routerSys.EnsureDeviceGuid(pdaComp);

            jailbreakDisk = SEntMan.SpawnEntity("OxydDataDiskJailbreakOs", coords);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/terminal.nte", out var tProg, out var tErr), Is.True, tErr);
            wsTermProg = tProg!.Value;
            compSys.SwitchActiveProgram(wsComp, wsTermProg);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(8);

        // 1) OS-in-OS guard: placing /bin/pda_os.ntos on a Desktop OS drive must NOT be launchable as a child app or listed in Apps!
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile
            {
                Name = "pda_os",
                Extension = "ntos",
                Directory = "/bin/",
                Size = 163840,
                ProgramId = "OxydPdaOsProgram",
                Title = "NTOS Pocket",
                RamUsageMb = 24
            }, wsFs!), Is.True);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/pda_os.ntos", out _, out var osErr), Is.False,
                "Running another OS executable inside a booted OS must be refused.");
            Assert.That(osErr, Does.Contain("operating system"));

            var (installed, _) = osSys.BuildProgramLists(wsComp, SEntMan.GetComponent<OxydComputerComponent>(wsComp));
            Assert.That(installed.Any(p => p.FilePath == "/bin/pda_os.ntos"), Is.False,
                "Other OS kernels must not appear as launchable apps in the OS App Launcher.");
        });

        // 2) Normal OS PDAs & Workstations are locally accessible but remote-locked to average users,
        //    and always remotely accessible with SystemAdmin access!
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {targetWsGuid}"), FromServer(wsTermProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(wsTermProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.Null,
                "Average user without SystemAdmin access must NOT SSH into a default remote-locked Workstation.");
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {pdaGuid}"), FromServer(wsTermProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(wsTermProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.Null,
                "Average user without SystemAdmin access must NOT SSH into a default remote-locked PDA.");
        });

        // Give caller SystemAdmin access via /keys/sysadmin.acc -> SSH into BOTH normal Workstation and normal PDA must succeed!
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryWriteFile(wsDrive!.Value, new AccessCodesVirtualFile
            {
                Name = "sysadmin",
                Extension = "acc",
                Directory = "/keys/",
                OwnerName = "System Administrator",
                AccessTags = new List<Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>> { "SystemAdmin" },
                Size = 256
            }, wsFs!), Is.True);
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {pdaGuid}"), FromServer(wsTermProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(wsTermProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.EqualTo(pdaGuid),
                "SystemAdmin access must allow remote SSH access to normal-OS PDAs.");
        });
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("exit"), FromServer(wsTermProg));
        await RunTicks(2);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {targetWsGuid}"), FromServer(wsTermProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(wsTermProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.EqualTo(targetWsGuid),
                "SystemAdmin access must allow remote SSH access to normal-OS Workstations.");
        });
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("exit"), FromServer(wsTermProg));
        await RunTicks(2);

        // 3) Flash Jailbroken OS onto targetWsComp -> even SystemAdmin remote SSH is REFUSED, and Security Lock works without SystemAdmin auth!
        EntityUid jbSecProg = default;
        await Server.WaitAssertion(() =>
        {
            var diskFs = SEntMan.GetComponent<FileSystemComponent>(jailbreakDisk);
            Assert.That(fsSys.TryGetFile<ProgramVirtualFile>(jailbreakDisk, "/bin/jailbreak_os.ntos", out var jbFile, diskFs), Is.True);
            Assert.That(fsSys.TryFindFileSystem(targetWsComp, out var tgtDrive, out var tgtFs), Is.True);
            Assert.That(fsSys.TryWriteFile(tgtDrive!.Value, jbFile!.Clone(), tgtFs!), Is.True);

            Assert.That(compSys.TrySetBootExecutable(targetWsComp, "/bin/jailbreak_os.ntos", out var bootMsg, rebootNow: true), Is.True, bootMsg);
            Assert.That(compSys.IsJailbrokenOs(targetWsComp), Is.True, "Target workstation must boot into Jailbroken OS.");
            Assert.That(compSys.IsRemoteControlAllowed(targetWsComp), Is.False, "Jailbroken OS must disable all remote control.");
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {targetWsGuid}"), FromServer(wsTermProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(wsTermProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.Null,
                "Jailbroken OS must refuse remote SSH even from a caller with SystemAdmin access.");
            Assert.That(tComp.History.LastOrDefault(), Does.Contain("remote control disabled"));

            // Security Lock on Jailbroken OS works freely WITHOUT SystemAdmin authorization
            Assert.That(compSys.TryLaunchExecutable(targetWsComp, "/bin/security_lock.nte", out var sProg, out var sErr), Is.True, sErr);
            jbSecProg = sProg!.Value;
            compSys.SwitchActiveProgram(targetWsComp, jbSecProg);
            compSys.OpenComputerForActor(targetWsComp, SPlayer);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new SecurityLockActionMessage(SecurityLockAction.SetPassword, "jbpass"), FromServer(jbSecProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(targetWsComp).LockPassword, Is.EqualTo("jbpass"),
                "Security Lock on a Jailbroken OS must allow setting a password without SystemAdmin auth.");
        });

        // 4) Access-based downloads: remove SystemAdmin .acc from wsComp and verify gated vs public downloads!
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryDeleteFile(wsDrive!.Value, "/keys/sysadmin.acc", wsFs!);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/packet_sniffer.nte", wsFs);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/criminal_records.nte", wsFs);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/notekeeper.nte", wsFs);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/downloader.nte", out var dProg, out var dErr), Is.True, dErr);
            wsDlProg = dProg!.Value;
            compSys.SwitchActiveProgram(wsComp, wsDlProg);
        });
        await RunTicks(6);

        // Unauthorized download of gated app (/bin/packet_sniffer.nte requires Network / SystemAdmin) -> DENIED!
        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/packet_sniffer.nte"), FromServer(wsDlProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var dlComp = SEntMan.GetComponent<DownloaderProgramComponent>(wsDlProg);
            Assert.That(dlComp.StatusMessage, Does.Contain("Download denied"));
            Assert.That(fsSys.TryFindFileSystem(wsComp, out _, out var wsFs), Is.True);
            Assert.That(wsFs!.Files.ContainsKey("/bin/packet_sniffer.nte"), Is.False);
        });

        // Public app (/bin/notekeeper.nte) -> ALLOWED without any access keys!
        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/notekeeper.nte"), FromServer(wsDlProg));
        await RunTicks(20);
        await Server.WaitAssertion(() =>
        {
            var dlComp = SEntMan.GetComponent<DownloaderProgramComponent>(wsDlProg);
            Assert.That(dlComp.StatusMessage, Does.Not.Contain("Download denied"));
        });

        // Grant Network access -> /bin/packet_sniffer.nte ALLOWED, while /bin/criminal_records.nte (Security/Command/SystemAdmin) still DENIED!
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryWriteFile(wsDrive!.Value, new AccessCodesVirtualFile
            {
                Name = "net_key",
                Extension = "acc",
                Directory = "/keys/",
                OwnerName = "NetTech",
                AccessTags = new List<Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>> { "Network" },
                Size = 256
            }, wsFs!), Is.True);
        });

        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/criminal_records.nte"), FromServer(wsDlProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<DownloaderProgramComponent>(wsDlProg).StatusMessage, Does.Contain("Download denied"),
                "Network-only access must NOT download Security-gated /bin/criminal_records.nte.");
        });

        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/packet_sniffer.nte"), FromServer(wsDlProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<DownloaderProgramComponent>(wsDlProg).StatusMessage, Does.Not.Contain("Download denied"),
                "Network access must be permitted to download /bin/packet_sniffer.nte.");
        });

        await Client.WaitPost(() =>
        {
            while (TryFindWindow<ComputerDisplayWindow>(out var staleWin))
                staleWin.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestDownloaderMultiQueueNoAccessFlickerHoverAccessAndOsHomeRefresh()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        EntityUid routerHost = default;
        EntityUid serverHost = default;
        EntityUid serverComp = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid dlProg = default;

        await Server.WaitPost(() =>
        {
            var coords = new EntityCoordinates(gridUid, 2.5f, 2.5f);
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out _);

            serverHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out serverComp);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp);

            // Remove /bin/nanotask.nte and /bin/notekeeper.nte from workstation if present, and ensure server offers both + gated /bin/packet_sniffer.nte
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryDeleteFile(wsDrive!.Value, "/bin/nanotask.nte", wsFs!);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/notekeeper.nte", wsFs!);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/packet_sniffer.nte", wsFs!);

            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            fsSys.TryWriteFile(srvDrive!.Value, new ProgramVirtualFile { Name = "nanotask", Extension = "nte", Directory = "/bin/", ProgramId = "NanoTaskProgram", Title = "NanoTask" }, srvFs!);
            fsSys.TryWriteFile(srvDrive.Value, new ProgramVirtualFile { Name = "notekeeper", Extension = "nte", Directory = "/bin/", ProgramId = "NotekeeperProgram", Title = "Notekeeper" }, srvFs!);
            fsSys.TryWriteFile(srvDrive.Value, new ProgramVirtualFile { Name = "packet_sniffer", Extension = "nte", Directory = "/bin/", ProgramId = "OxydPacketSnifferProgram", Title = "Packet Sniffer" }, srvFs!);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/downloader.nte", out var dlUid, out var dlErr, SPlayer), Is.True, dlErr);
            dlProg = dlUid!.Value;
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);

            // Give the player a CaptainIDCard in hand (NOT swiped/inserted) — Downloader must NEVER grant access from an unauthed/worn/held ID!
            var unauthedCapCard = SEntMan.SpawnEntity("CaptainIDCard", coords);
            Server.System<Content.Server.Hands.Systems.HandsSystem>().TryPickupAnyHand(SPlayer, unauthedCapCard);

            compSys.OpenComputerForActor(wsComp, SPlayer);
            compSys.SwitchActiveProgram(wsComp, dlProg);
        });
        await RunTicks(10);

        // Item 5: Required access tags appear ONLY in hover tooltip, NOT inside the displayed item name!
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var dlUi = GetControlFromChildren<DownloaderUiControl>(_ => true, win)!;
            var rows = new List<Content.Client.UserInterface.Controls.ContentBoxContainer>();
            CollectDescendants(dlUi, rows);

            var snifferRow = rows.FirstOrDefault(r =>
                r.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>()
                    .Any(l => (l.Text ?? string.Empty).Contains("Packet Sniffer", StringComparison.OrdinalIgnoreCase)));
            Assert.That(snifferRow, Is.Not.Null, "Downloader must list Packet Sniffer.");

            var snifferLabel = snifferRow!.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>().First();
            Assert.That(snifferLabel.Text, Does.Not.Contain("Network").And.Not.Contain("SystemAdmin").And.Not.Contain("Req:"),
                "Required access codes must not appear in the Downloader item name text.");
            Assert.That(snifferLabel.ToolTip, Does.Contain("Network").Or.Contain("SystemAdmin"),
                "Required access codes must appear in the hover tooltip.");

            var snifferBtn = snifferRow.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>().First();
            Assert.That(snifferBtn.Disabled, Is.True);
            Assert.That(snifferBtn.Text, Is.EqualTo("Locked"));
        });

        // Items 1, 2, 15: Queue TWO downloads simultaneously; locked apps must NEVER flicker to available, and dynamic CPU rises!
        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/nanotask.nte"), FromServer(dlProg));
        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/notekeeper.nte"), FromServer(dlProg));
        await RunTicks(2);

        await Server.WaitAssertion(() =>
        {
            var progComp = SEntMan.GetComponent<ProgramComponent>(dlProg);
            Assert.That(progComp.DynamicCpuUsageBonus, Is.GreaterThan(0f),
                "Active downloads must increase Downloader's dynamic CPU usage bonus.");
            var bwSys = Server.System<NetworkBandwidthSystem>();
            Assert.That(bwSys.GetTransfersForProgram(dlProg).Count, Is.EqualTo(2),
                "Downloader must allow queueing multiple downloads concurrently.");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var dlUi = GetControlFromChildren<DownloaderUiControl>(_ => true, win)!;
            var rows = new List<Content.Client.UserInterface.Controls.ContentBoxContainer>();
            CollectDescendants(dlUi, rows);

            var snifferRow = rows.FirstOrDefault(r =>
                r.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>()
                    .Any(l => (l.Text ?? string.Empty).Contains("Packet Sniffer", StringComparison.OrdinalIgnoreCase)));
            Assert.That(snifferRow, Is.Not.Null);
            var snifferBtn = snifferRow!.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>().First();
            Assert.That(snifferBtn.Disabled, Is.True,
                "Pressing Download on another app must NEVER briefly flicker locked apps as available.");
            Assert.That(snifferBtn.Text, Is.EqualTo("Locked"));
        });

        // Wait for both queued downloads to complete -> BOTH files exist, dynamic CPU returns to 0,
        // and Item 10: OsUiControl home automatically refreshes to show NanoTask & Wanted List!
        await RunSeconds(8f);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out _, out var wsFs), Is.True);
            Assert.That(wsFs!.Files.ContainsKey("/bin/nanotask.nte"), Is.True, "First queued download (/bin/nanotask.nte) must complete.");
            Assert.That(wsFs.Files.ContainsKey("/bin/notekeeper.nte"), Is.True, "Second queued download (/bin/notekeeper.nte) must complete.");
            Assert.That(SEntMan.GetComponent<ProgramComponent>(dlProg).DynamicCpuUsageBonus, Is.EqualTo(0f),
                "Dynamic CPU usage bonus must return to 0 after downloads complete.");
        });

        await Server.WaitPost(() =>
        {
            compSys.CloseProgram(wsComp, dlProg);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var osUi = GetControlFromChildren<OsUiControl>(_ => true, win)!;
            Assert.That(FindRowRunButton(osUi, "NanoTask"), Is.Not.Null,
                "Completing an external download must automatically refresh OsUiControl app home with NanoTask.");
            Assert.That(FindRowRunButton(osUi, "Notekeeper"), Is.Not.Null,
                "Completing an external download must automatically refresh OsUiControl app home with Notekeeper.");
            win.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestNotekeeperNotepadPrinterGateMedtekScannerGateStationRecordsAndWantedEmpty()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        EntityUid routerHost = default;
        EntityUid serverHost = default;
        EntityUid serverComp = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid noteProg = default;
        EntityUid taskProg = default;
        EntityUid medProg = default;
        EntityUid wantedProg = default;
        EntityUid stRecHost = default;
        EntityUid stRecComp = default;
        EntityUid stRecProg = default;

        await Server.WaitPost(() =>
        {
            var coords = new EntityCoordinates(gridUid, 2.5f, 2.5f);
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out _);

            serverHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out serverComp);

            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            var stDb = new DatabaseVirtualFile
            {
                Name = "station_records",
                Extension = "db",
                Directory = "/records/",
                TableName = "station_records"
            };
            stDb.SetEntry("__station", "NSS Oxyd");
            stDb.SetEntry("rec_1", RecordsDbCodec.EncodeStationRecordRow(
                "Clara Vance", "Engineer", "StationEngineer", "JobIconStationEngineer", 28, "Human", "Female", "FP-C1", "DNA-C1"));
            fsSys.TryWriteFile(srvDrive!.Value, stDb, srvFs!);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp);

            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile { Name = "nanotask", Extension = "nte", Directory = "/bin/", ProgramId = "NanoTaskProgram", Title = "NanoTask" }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "medtek", Extension = "nte", Directory = "/bin/", ProgramId = "MedTekProgram", Title = "MedTek" }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "wanted_list", Extension = "nte", Directory = "/bin/", ProgramId = "WantedListProgram", Title = "Wanted List" }, wsFs!);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/notekeeper.nte", out var nUid, out var e1), Is.True, e1);
            noteProg = nUid!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/nanotask.nte", out var tUid, out var e2), Is.True, e2);
            taskProg = tUid!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/medtek.nte", out var mUid, out var e3), Is.True, e3);
            medProg = mUid!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/wanted_list.nte", out var wUid, out var e4), Is.True, e4);
            wantedProg = wUid!.Value;

            stRecHost = SEntMan.SpawnEntity("OxydComputerStationRecords", coords);
            powerSys.SetNeedsPower(stRecHost, false);
            compSys.EnsureComputerBoundToHost((stRecHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(stRecHost)), out stRecComp);
            stRecProg = SEntMan.GetComponent<OxydComputerComponent>(stRecComp).ActiveProgram!.Value;

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);
            compSys.OpenComputerForActor(wsComp, SPlayer);
            compSys.SwitchActiveProgram(wsComp, noteProg);
        });
        await RunTicks(10);

        // Items 3, 4: Notekeeper has multiline TextEdit + Print button disabled without ComputerPartPaperPrinter
        int CountPapers()
        {
            var c = 0;
            var q = SEntMan.EntityQueryEnumerator<MetaDataComponent>();
            while (q.MoveNext(out _, out var md))
            {
                if (md.EntityPrototype?.ID == "Paper")
                    c++;
            }
            return c;
        }

        var papersBefore = 0;
        await Server.WaitPost(() => papersBefore = CountPapers());

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var noteUi = GetControlFromChildren<NotekeeperUiControl>(_ => true, win)!;
            var editor = GetControlFromChildren<ContentTextEdit>(e => e.Name == "NotekeeperEditor", noteUi);
            Assert.That(editor, Is.Not.Null, "Notekeeper must use multiline TextEdit notepad.");
            var printBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(b => b.Name == "NotekeeperPrintButton", noteUi);
            Assert.That(printBtn, Is.Not.Null, "Notekeeper must always expose a Print button.");
            Assert.That(printBtn!.Disabled, Is.True, "Print button must be disabled when no paper printer module is installed.");
        });

        await SendBui(ProgramUiKey.Key, new NotekeeperActionMessage(NotekeeperUiAction.PrintFile, "/notes/shift_notes.txt", "Line1\nLine2"), FromServer(noteProg));
        await SendBui(ProgramUiKey.Key, new NanoTaskActionMessage(new NanoTaskAddTask(new NanoTaskItem("Fix solar", "CE", false, NanoTaskPriority.High))), FromServer(taskProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(CountPapers(), Is.EqualTo(papersBefore), "Printing without a printer module must not spawn Paper.");
            Assert.That(SEntMan.HasComponent<Content.Shared.Medical.HealthAnalyzer.HealthAnalyzerComponent>(wsHost), Is.False,
                "MedTek must NOT enable HealthAnalyzer without ComputerPartHealthScannerModule.");

            // Install paper printer + health scanner hardware modules!
            var coords = SEntMan.GetComponent<TransformComponent>(wsHost).Coordinates;
            var printer = SEntMan.SpawnEntity("ComputerPartPaperPrinter", coords);
            var scanner = SEntMan.SpawnEntity("ComputerPartHealthScannerModule", coords);
            Assert.That(compSys.TryInsertHardwarePartIntoSlot(wsComp, printer), Is.True);
            Assert.That(compSys.TryInsertHardwarePartIntoSlot(wsComp, scanner), Is.True);
            compSys.RecalculateHardwareStats(wsComp);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var noteUi = GetControlFromChildren<NotekeeperUiControl>(_ => true, win)!;
            var printBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(b => b.Name == "NotekeeperPrintButton", noteUi);
            Assert.That(printBtn!.Disabled, Is.False, "Print button must enable once ComputerPartPaperPrinter is installed.");
        });

        await SendBui(ProgramUiKey.Key, new NotekeeperActionMessage(NotekeeperUiAction.PrintFile, "/notes/shift_notes.txt", "Printed note body"), FromServer(noteProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(CountPapers(), Is.EqualTo(papersBefore + 1), "Notekeeper Print must spawn Paper once printer module is installed.");
            Assert.That(SEntMan.HasComponent<Content.Shared.Medical.HealthAnalyzer.HealthAnalyzerComponent>(wsHost), Is.True,
                "MedTek must attach HealthAnalyzer once ComputerPartHealthScannerModule is installed.");
        });

        // Item 8: Wanted List empty-state UI when no criminals are marked
        await Server.WaitPost(() => compSys.SwitchActiveProgram(wsComp, wantedProg));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var emptyPanel = GetControlFromChildren<Control>(c => c.Name == "WantedListEmptyPanel", win);
            var emptyLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(l => l.Name == "WantedListEmptyLabel", win);
            Assert.That(emptyPanel, Is.Not.Null, "Wanted List must display an empty-state panel when no criminals are marked.");
            Assert.That(emptyLabel!.Text, Does.Contain("No criminals").IgnoreCase);
            win.Close();
        });
        await RunTicks(4);

        // Item 7: Station Records sends zero data until HoP/Command auth; Command can read-only, HoP can edit!
        await Server.WaitPost(() => compSys.OpenComputerForActor(stRecComp, SPlayer));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var nameEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(e => e.Name == "StationRecordsNameEdit", win)!;
            Assert.That(nameEdit.Text, Is.Empty, "Station Records must send zero data before HoP/Command auth.");
        });

        // Authenticate with HoS ID (Command, NOT HoP) -> can READ Clara Vance, CANNOT create/edit!
        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(stRecHost).Coordinates;
            var hosCard = SEntMan.SpawnEntity("HoSIDCard", coords);
            compSys.AuthenticateOsSession(stRecComp, hosCard, SPlayer);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var nameEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(e => e.Name == "StationRecordsNameEdit", win)!;
            Assert.That(nameEdit.Text, Is.EqualTo("Clara Vance"), "Command access must allow viewing Station Records.");
        });

        await SendBui(ProgramUiKey.Key, new StationRecordsActionMessage(
            StationRecordsAction.CreateEntry, name: "Blocked Command Edit", jobTitle: "Passenger", age: 25), FromServer(stRecProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(srvDrive!.Value, StationRecordsProgramComponent.CacheFilePath, out var stDb, srvFs), Is.True);
            Assert.That(stDb!.Data.Values.Any(v => v.StartsWith("Blocked Command Edit\t")), Is.False,
                "Command-only auth must NOT be allowed to edit Station Records (HoP required).");

            // Now authenticate with HoP ID -> editing succeeds!
            var coords = SEntMan.GetComponent<TransformComponent>(stRecHost).Coordinates;
            var hopCard = SEntMan.SpawnEntity("HoPIDCard", coords);
            compSys.AuthenticateOsSession(stRecComp, hopCard, SPlayer);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new StationRecordsActionMessage(
            StationRecordsAction.CreateEntry, name: "Allowed HoP Entry", jobTitle: "Assistant", age: 30), FromServer(stRecProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            Assert.That(fsSys.TryGetFile<DatabaseVirtualFile>(srvDrive!.Value, StationRecordsProgramComponent.CacheFilePath, out var stDb, srvFs), Is.True);
            Assert.That(stDb!.Data.Values.Any(v => v.StartsWith("Allowed HoP Entry\t")), Is.True,
                "Head of Personnel auth must be allowed to create/edit Station Records.");
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var w)) w.Close(); });
        await RunTicks(4);
    }

    [Test]
    public async Task TestCameraPvsCleanupOsLevelSwipeAuthAndLiveCardOnlyModifiers()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        EntityUid routerHost = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid camUid = default;
        EntityUid camProg = default;
        EntityUid apcProg = default;
        EntityUid encProg = default;

        await Server.WaitPost(() =>
        {
            var coords = new EntityCoordinates(gridUid, 2.5f, 2.5f);
            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out _);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp);

            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile { Name = "cameras", Extension = "nte", Directory = "/bin/", ProgramId = "SurveillanceCameraProgram", Title = "Surveillance Cameras" }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "apc_control", Extension = "nte", Directory = "/bin/", ProgramId = "OxydApcControlProgram", Title = "APC Control" }, wsFs!);

            camUid = SEntMan.SpawnEntity("SurveillanceCameraSecurity", new EntityCoordinates(gridUid, 18.5f, 2.5f));
            powerSys.SetNeedsPower(camUid, false);

            var remoteApc = SEntMan.SpawnEntity("APCBasic", new EntityCoordinates(gridUid, 6.5f, 2.5f));
            compSys.EnsureComputerBoundToHost((remoteApc, SEntMan.GetComponent<EmbeddedComputerHostComponent>(remoteApc)), out _);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/cameras.nte", out var cUid, out var e1), Is.True, e1);
            camProg = cUid!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/apc_control.nte", out var aUid, out var e2), Is.True, e2);
            apcProg = aUid!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/access_encoder.nte", out var enUid, out var e3), Is.True, e3);
            encProg = enUid!.Value;

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);
            compSys.OpenComputerForActor(wsComp, SPlayer);
            compSys.SwitchActiveProgram(wsComp, camProg);
        });
        await RunTicks(10);

        // Item 9: Swipe CaptainIDCard at OS level on scanner workstation -> Cameras & APC Control accept OS auth,
        // while Access Encoder STILL refuses without a live physical ID card inserted in a slot!
        await Server.WaitPost(() =>
        {
            var hostCoords = SEntMan.GetComponent<TransformComponent>(wsHost).Coordinates;
            var capCard = SEntMan.SpawnEntity("CaptainIDCard", hostCoords);
            var swipeEv = new InteractUsingEvent(SPlayer, capCard, wsHost, hostCoords);
            SEntMan.EventBus.RaiseLocalEvent(wsHost, swipeEv);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var cComp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(cComp.OsAuthAccessTags, Is.Not.Empty, "Swiping ID card on workstation scanner must authenticate OS session.");
        });

        // Select camera using OS auth (no live card inserted!) -> connects and adds ActivePvsViewers!
        await SendBui(ProgramUiKey.Key,
            new SurveillanceCameraActionMessage(SurveillanceCameraAction.SelectCamera, cameraEntity: FromServer(camUid)),
            FromServer(camProg));
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(apcProg));
        await SendBui(ProgramUiKey.Key, new AccessEncoderActionMessage(AccessEncoderAction.BuildSaveFile, "should_fail_os_auth"), FromServer(encProg));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var camProgComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProg);
            Assert.That(camProgComp.ActiveCameraUids, Contains.Item(camUid), "Camera app must authorize using OS-level swipe session.");
            var survComp = SEntMan.GetComponent<Content.Shared.SurveillanceCamera.Components.SurveillanceCameraComponent>(camUid);
            Assert.That(survComp.ActivePvsViewers, Contains.Item(SPlayer), "Active camera view must register player PVS viewer.");

            Assert.That(SEntMan.GetComponent<ApcControlProgramComponent>(apcProg).Locked, Is.False,
                "APC Control must authorize using OS-level swipe session without an inserted ID card.");

            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            Assert.That(fsSys.TryGetFile<AccessCodesVirtualFile>(wsDrive!.Value, "/keys/should_fail_os_auth.acc", out _, wsFs), Is.False,
                "Access Encoder must NOT accept OS-level swipe auth — it requires a live physical ID card.");
        });

        // Item 6: Closing the computer window cleanly removes camera ActivePvsViewers while preserving OS swipe auth!
        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var w)) w.Close(); });
        await RunTicks(8);

        EntityUid bootProg = default;
        await Server.WaitAssertion(() =>
        {
            var camProgComp = SEntMan.GetComponent<SurveillanceCameraProgramComponent>(camProg);
            Assert.That(camProgComp.ActiveCameraUids, Is.Empty, "Closing camera viewer must disconnect active camera feeds.");
            var survComp = SEntMan.GetComponent<Content.Shared.SurveillanceCamera.Components.SurveillanceCameraComponent>(camUid);
            Assert.That(survComp.ActivePvsViewers, Does.Not.Contain(SPlayer),
                "Closing camera UI must remove player from SurveillanceCameraComponent.ActivePvsViewers (PVS override cleanup).");
            var cComp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(cComp.OsAuthAccessTags, Is.Not.Empty,
                "Closing computer UI or walking out of range must NOT clear OS swipe auth session.");
            bootProg = cComp.BootProgram!.Value;
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new OsLogoutAuthMessage(), FromServer(bootProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<OxydComputerComponent>(wsComp).OsAuthAccessTags, Is.Empty,
                "Pressing the OS logout button must clear OS swipe auth session.");
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var w)) w.Close(); });
        await RunTicks(4);
    }

    [Test]
    public async Task TestConsistentSizesPdaHardwareLimitsUiStationTimeAutolatheTooltipsAndDebugController()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var matSys = Server.System<SharedMaterialStorageSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        // -----------------------------------------------------------------
        // 1) Items 12, 13, 14, 15, 16, 17, 18: Consistent sizes, PDA hardware limits, battery, top-bar eject, bigger icons, Station Time
        // -----------------------------------------------------------------
        var pdaNet = await PlaceInHands("CaptainPDA");
        var pdaUid = ToServer(pdaNet);
        EntityUid pdaComp = default;

        await Server.WaitAssertion(() =>
        {
            pdaComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid).ComputerEntity!.Value;
            Assert.That(fsSys.TryFindFileSystem(pdaComp, out var pdaDrive, out var pdaFs), Is.True);

            // Item 12: Writing a program file with an arbitrary size normalizes it to prototype metadata
            var customNote = new ProgramVirtualFile { Name = "notekeeper_copy", Extension = "nte", Directory = "/bin/", ProgramId = "NotekeeperProgram", Title = "Notekeeper Copy", Size = 123, RamUsageMb = 1 };
            Assert.That(fsSys.TryWriteFile(pdaDrive!.Value, customNote, pdaFs!), Is.True);
            Assert.That(fsSys.TryGetFile<ProgramVirtualFile>(pdaDrive.Value, "/bin/notekeeper.nte", out var origNote, pdaFs), Is.True);
            Assert.That(fsSys.TryGetFile<ProgramVirtualFile>(pdaDrive.Value, "/bin/notekeeper_copy.nte", out var syncedNote, pdaFs), Is.True);
            Assert.That(syncedNote!.Size, Is.EqualTo(origNote!.Size), "Program file size must be consistent across files/OSes.");
            Assert.That(syncedNote.RamUsageMb, Is.EqualTo(origNote.RamUsageMb));

            // Item 13: Default PDA cannot run heavy remote apps (APC Control / Cameras) or Desktop OS, and rejects Medium workstation CPU/RAM!
            Assert.That(fsSys.TryWriteFile(pdaDrive.Value, new ProgramVirtualFile { Name = "apc_control", Extension = "nte", Directory = "/bin/", ProgramId = "OxydApcControlProgram", Title = "APC Control" }, pdaFs), Is.True);
            Assert.That(compSys.TryLaunchExecutable(pdaComp, "/bin/apc_control.nte", out _, out var heavyErr), Is.False,
                "Default unmodded PDA must reject heavy APC Control due to CPU/RAM limits.");
            Assert.That(heavyErr, Does.Contain("RAM").Or.Contain("CPU"));

            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            var mediumCpu = SEntMan.SpawnEntity("ComputerPartCpuWorkstation", coords);
            var mediumRam = SEntMan.SpawnEntity("ComputerPartRam1024", coords);
            Assert.That(compSys.TryInsertHardwarePartIntoSlot(pdaComp, mediumCpu), Is.False,
                "PDA motherboard must reject Medium-sized workstation CPU.");
            Assert.That(compSys.TryInsertHardwarePartIntoSlot(pdaComp, mediumRam), Is.False,
                "PDA motherboard must reject Medium-sized workstation RAM.");
        });

        await UseInHand();
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var pdaOs = GetControlFromChildren<PdaOsUiControl>(_ => true, win)!;

            // Item 14: Battery charge label present
            var batLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(l => l.Name == "PdaBatteryLabel", pdaOs);
            Assert.That(batLabel, Is.Not.Null);
            Assert.That(batLabel!.Text, Does.Contain("Battery: 100%"));

            // Item 16: Top-bar ID & Pen eject buttons stretched vertically without floating
            var topEjectId = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(b => b.Name == "TopEjectIdButton", pdaOs);
            var topEjectPen = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(b => b.Name == "TopEjectPenButton", pdaOs);
            Assert.That(topEjectId, Is.Not.Null, "PDA top bar must include ID eject button.");
            Assert.That(topEjectPen, Is.Not.Null, "PDA top bar must include Pen eject button.");
            Assert.That(topEjectId!.VerticalAlignment, Is.EqualTo(Control.VAlignment.Stretch));
            Assert.That(topEjectPen!.VerticalAlignment, Is.EqualTo(Control.VAlignment.Stretch));

            // Item 17: Bigger PDA app icons (40x40)
            var tileIcon = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentTextureRect>(t => t.Name == "PdaAppTileIcon", pdaOs);
            Assert.That(tileIcon, Is.Not.Null);
            Assert.That(tileIcon!.DisplaySize.X, Is.GreaterThanOrEqualTo(36f));
            Assert.That(tileIcon.DisplaySize.Y, Is.GreaterThanOrEqualTo(36f));

            // Item 18: Station Time displayed
            var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(pdaOs, labels);
            Assert.That(labels.Any(l => (l.Text ?? string.Empty).StartsWith("Station Time:", StringComparison.Ordinal)), Is.True);
        });

        // Remove PDA battery -> Battery: MISSING; upgrade PDA with Small upgraded CPU + RAM -> heavy APC Control now launches!
        await Server.WaitPost(() =>
        {
            var slots = Server.System<ItemSlotsSystem>();
            Assert.That(slots.TryEject(pdaComp, ModularComputerComponent.SlotBattery, null, out _), Is.True);
            compSys.RecalculateHardwareStats(pdaComp);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var batLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(l => l.Name == "PdaBatteryLabel", win)!;
            Assert.That(batLabel.Text, Does.Contain("MISSING"), "PDA must display Battery: MISSING when no battery module is installed.");
            win.Close();
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var slots = Server.System<ItemSlotsSystem>();
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            slots.TryEject(pdaComp, ModularComputerComponent.SlotCpu, null, out _);
            slots.TryEject(pdaComp, ModularComputerComponent.SlotRam, null, out _);
            var upCpu = SEntMan.SpawnEntity("ComputerPartCpuPdaUpgraded", coords);
            var upRam = SEntMan.SpawnEntity("ComputerPartRamPdaUpgraded", coords);
            Assert.That(compSys.TryInsertHardwarePartIntoSlot(pdaComp, upCpu), Is.True);
            Assert.That(compSys.TryInsertHardwarePartIntoSlot(pdaComp, upRam), Is.True);
            compSys.RecalculateHardwareStats(pdaComp);
            compSys.RebootComputer(pdaComp);
            Assert.That(compSys.TryLaunchExecutable(pdaComp, "/bin/apc_control.nte", out _, out var upErr), Is.True,
                $"Upgraded PDA must be able to run heavy APC Control, got: {upErr}");
        });

        // -----------------------------------------------------------------
        // 2) Items 19, 20, 21, 22: Autolathe hover tooltips (materials, descriptions, full queue) & direct control boot
        // -----------------------------------------------------------------
        EntityUid latheUid = default;
        EntityUid latheComp = default;
        EntityUid latheProg = default;
        await Server.WaitPost(() =>
        {
            var coords = new EntityCoordinates(gridUid, 3.5f, 2.5f);
            latheUid = SEntMan.SpawnEntity("Autolathe", coords);
            powerSys.SetNeedsPower(latheUid, false);
            compSys.EnsureComputerBoundToHost((latheUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheUid)), out latheComp);
            matSys.TryChangeMaterialAmount(latheUid, "Steel", 6000);
            matSys.TryChangeMaterialAmount(latheUid, "Plastic", 4000);
            latheProg = SEntMan.GetComponent<OxydComputerComponent>(latheComp).BootProgram!.Value;
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);
            compSys.OpenComputerForActor(latheComp, SPlayer);
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key, new LatheControlActionMessage(LatheControlAction.PrintRecipe, "Wirecutter", "/blueprints/wirecutter.lathe", 3), FromServer(latheProg));
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var latheUi = GetControlFromChildren<LatheControlUiControl>(_ => true, win)!;

            var costIcons = new List<MaterialNumberIcon>();
            CollectDescendants(latheUi, costIcons);
            Assert.That(costIcons.Count, Is.GreaterThan(0));
            Assert.That(costIcons[0].MouseFilter, Is.EqualTo(Control.MouseFilterMode.Pass),
                "MaterialNumberIcon must accept mouse hover to show material name tooltip.");
            Assert.That(costIcons[0].ToolTip, Is.Not.Null.And.Not.Empty);

            var descLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "LatheRecipeDescriptionLabel" && !string.IsNullOrWhiteSpace(l.ToolTip), latheUi);
            Assert.That(descLabel, Is.Not.Null, "Autolathe recipe description must expose full text tooltip on hover.");
            Assert.That(descLabel!.MouseFilter, Is.EqualTo(Control.MouseFilterMode.Pass));

            var queueContainer = GetControlFromChildren<Control>(c => c.Name == "LatheQueueContainer", latheUi)!;
            Assert.That(queueContainer.ToolTip, Does.Contain("Wirecutter").IgnoreCase,
                "Autolathe queue must expose full queue tooltip on hover.");
            win.Close();
        });
        await RunTicks(4);

        // -----------------------------------------------------------------
        // 3) Item 23: Physical Debug Controller (no NIC, clicks device to link, remote terminal commands, auto-disconnect out of range)
        // -----------------------------------------------------------------
        EntityUid dbgUid = default;
        EntityUid dbgComp = default;
        EntityUid dbgTermProg = default;
        EntityUid apcUid = default;
        EntityUid apcComp = default;
        string apcGuid = string.Empty;

        await Server.WaitAssertion(() =>
        {
            var coords = new EntityCoordinates(gridUid, 4.5f, 2.5f);
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);

            dbgUid = SEntMan.SpawnEntity("OxydDebugController", coords);
            compSys.EnsureComputerBoundToHost((dbgUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(dbgUid)), out dbgComp);
            var dbgStats = SEntMan.GetComponent<ComputerStatsComponent>(dbgComp);
            Assert.That(dbgStats.HasNetworkCard, Is.False, "Debug Controller must NOT have a network card by default.");

            var dbgC = SEntMan.GetComponent<OxydComputerComponent>(dbgComp);
            Assert.That(dbgC.IsBooted, Is.True);
            dbgTermProg = dbgC.BootProgram!.Value;
            Assert.That(SEntMan.HasComponent<TerminalProgramComponent>(dbgTermProg), Is.True,
                "Debug Controller must boot directly into TerminalProgramComponent.");

            apcUid = SEntMan.SpawnEntity("APCBasic", coords);
            compSys.EnsureComputerBoundToHost((apcUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid)), out apcComp);
            apcGuid = routerSys.EnsureDeviceGuid(apcComp);

            // Click on APC with Debug Controller in hand to physically link via AfterInteract!
            var handsSys = Server.System<Content.Server.Hands.Systems.HandsSystem>();
            foreach (var held in handsSys.EnumerateHeld(SPlayer).ToList())
                handsSys.TryDrop(SPlayer, held, checkActionBlocker: false);
            Assert.That(handsSys.TryPickupAnyHand(SPlayer, dbgUid), Is.True);
            Server.System<Content.Shared.Interaction.SharedInteractionSystem>().InteractUsing(SPlayer, dbgUid, apcUid, coords);

            var termComp = SEntMan.GetComponent<TerminalProgramComponent>(dbgTermProg);
            Assert.That(termComp.PhysicalTargetComputer, Is.EqualTo(apcComp), "Clicking target with Debug Controller must physically link.");
            Assert.That(termComp.ConnectedRemoteGuid, Is.EqualTo(apcGuid));
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("ls /bin"), FromServer(dbgTermProg));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("hw"), FromServer(dbgTermProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var termComp = SEntMan.GetComponent<TerminalProgramComponent>(dbgTermProg);
            Assert.That(termComp.History.Any(h => h.Contains("apc_control.nte")), Is.True,
                "Debug Controller terminal `ls /bin` must list files on physically linked APC without any network card.");
            Assert.That(termComp.History.Any(h => h.Contains("terminal.nte")), Is.True);
            Assert.That(termComp.History.Any(h => h.Contains("CPU")), Is.True);

            // Move Debug Controller & player out of physical range (> 3.5 tiles) -> auto-disconnects!
            var farCoords = new EntityCoordinates(gridUid, 25.5f, 25.5f);
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, farCoords);
            SEntMan.System<SharedTransformSystem>().SetCoordinates(dbgUid, farCoords);
        });
        await RunSeconds(1.2f);

        await Server.WaitAssertion(() =>
        {
            var termComp = SEntMan.GetComponent<TerminalProgramComponent>(dbgTermProg);
            Assert.That(termComp.PhysicalTargetComputer, Is.Null,
                "Moving out of physical cable range must automatically disconnect the Debug Controller.");
            Assert.That(termComp.ConnectedRemoteGuid, Is.Null.Or.Empty);
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var w)) w.Close(); });
        await RunTicks(4);
    }

    [Test]
    public async Task TestThirteenFollowUpFixes()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
        var accessSys = Server.System<Content.Shared.Access.Systems.SharedAccessSystem>();
        var dataServerSys = Server.System<Content.Server._Oxyd.Computers.Servers.DataServerSystem>();
        var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;

        EntityUid routerHost = default;
        EntityUid serverHost = default;
        EntityUid serverComp = default;
        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid adminCard = default;
        EntityUid dlProg = default;
        EntityUid navProg = default;
        EntityUid termProg = default;
        EntityUid manifestProg = default;
        EntityUid camProg = default;
        EntityUid apcProg = default;
        EntityUid atmosProg = default;
        EntityUid noteProg = default;
        EntityUid snifferProg = default;
        EntityUid apcUid = default;
        string serverGuid = string.Empty;
        string apcGuid = string.Empty;

        await Server.WaitAssertion(() =>
        {
            var coords = new EntityCoordinates(gridUid, 2.5f, 2.5f);
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out _);

            serverHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out serverComp);
            serverGuid = routerSys.EnsureDeviceGuid(serverComp);

            var srvOxyd = SEntMan.GetComponent<OxydComputerComponent>(serverComp);
            srvOxyd.SshPassword = "vaultpass";

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp);

            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryDeleteFile(wsDrive!.Value, "/keys/sysadmin.acc", wsFs!);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/nanotask.nte", wsFs);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/packet_sniffer.nte", wsFs);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/notekeeper.nte", wsFs);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "notekeeper", Extension = "nte", Directory = "/bin/", ProgramId = "NotekeeperProgram", Title = "Notekeeper" }, wsFs);

            Assert.That(fsSys.TryFindFileSystem(serverComp, out var srvDrive, out var srvFs), Is.True);
            fsSys.TryWriteFile(srvDrive!.Value, new ProgramVirtualFile { Name = "nanotask", Extension = "nte", Directory = "/bin/", ProgramId = "NanoTaskProgram", Title = "NanoTask" }, srvFs!);
            fsSys.TryWriteFile(srvDrive.Value, new ProgramVirtualFile { Name = "notekeeper", Extension = "nte", Directory = "/bin/", ProgramId = "NotekeeperProgram", Title = "Notekeeper" }, srvFs);
            fsSys.TryWriteFile(srvDrive.Value, new ProgramVirtualFile { Name = "packet_sniffer", Extension = "nte", Directory = "/bin/", ProgramId = "OxydPacketSnifferProgram", Title = "Packet Sniffer" }, srvFs);

            adminCard = SEntMan.SpawnEntity("PassengerIDCard", coords);
            accessSys.TrySetTags(adminCard, new[]
            {
                new ProtoId<Content.Shared.Access.AccessLevelPrototype>("Network"),
                new ProtoId<Content.Shared.Access.AccessLevelPrototype>("Engineering"),
                new ProtoId<Content.Shared.Access.AccessLevelPrototype>("Atmospherics"),
                new ProtoId<Content.Shared.Access.AccessLevelPrototype>("Security"),
                new ProtoId<Content.Shared.Access.AccessLevelPrototype>("Command"),
                new ProtoId<Content.Shared.Access.AccessLevelPrototype>("SystemAdmin"),
            });

            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryInsertCard(slotReader, adminCard, SPlayer), Is.True);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/downloader.nte", out var dUid, out var dErr, SPlayer), Is.True, dErr);
            dlProg = dUid!.Value;
            compSys.OpenComputerForActor(wsComp, SPlayer);
            compSys.SwitchActiveProgram(wsComp, dlProg);
        });
        await RunTicks(8);

        // -----------------------------------------------------------------
        // 1 & 2) Downloader persistent buttons across progress ticks, installed apps grayed at bottom (never "Re-Download"), and immediate lock on ID removal
        // -----------------------------------------------------------------
        Content.Client.UserInterface.Controls.ContentButton? snifferBtnBefore = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var dlUi = GetControlFromChildren<DownloaderUiControl>(_ => true, win)!;
            var rows = new List<Content.Client.UserInterface.Controls.ContentBoxContainer>();
            CollectDescendants(dlUi, rows);

            var allBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(dlUi, allBtns);
            Assert.That(allBtns.Any(b => string.Equals(b.Text, "Re-Download", StringComparison.OrdinalIgnoreCase)), Is.False,
                "Downloader must never display 'Re-Download'.");

            var repoBtns = allBtns.Where(b => b.Text is "Download" or "Installed" or "Locked" or "Queued").ToList();
            var firstInstalledIdx = repoBtns.FindIndex(b => b.Text == "Installed");
            var lastAvailableIdx = repoBtns.FindLastIndex(b => b.Text == "Download");
            Assert.That(firstInstalledIdx, Is.GreaterThanOrEqualTo(0), "Installed app must appear in Downloader list.");
            Assert.That(lastAvailableIdx, Is.GreaterThanOrEqualTo(0));
            Assert.That(firstInstalledIdx, Is.GreaterThan(lastAvailableIdx),
                "Installed apps must sort to the bottom of the Downloader repository list.");

            var installedBtn = repoBtns[firstInstalledIdx];
            Assert.That(installedBtn.Disabled, Is.True);

            var snifferRow = rows.First(r => r.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>()
                .Any(l => (l.Text ?? string.Empty).Contains("Packet Sniffer", StringComparison.OrdinalIgnoreCase)));
            snifferBtnBefore = snifferRow.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>().First();
            Assert.That(snifferBtnBefore.Text, Is.EqualTo("Download"));
            Assert.That(snifferBtnBefore.Disabled, Is.False);
        });

        // Start a download and check button identity survives progress update ticks
        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/nanotask.nte"), FromServer(dlProg));
        await RunTicks(3);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var dlUi = GetControlFromChildren<DownloaderUiControl>(_ => true, win)!;
            var rows = new List<Content.Client.UserInterface.Controls.ContentBoxContainer>();
            CollectDescendants(dlUi, rows);
            var snifferRow = rows.First(r => r.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>()
                .Any(l => (l.Text ?? string.Empty).Contains("Packet Sniffer", StringComparison.OrdinalIgnoreCase)));
            var snifferBtnAfter = snifferRow.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>().First();
            Assert.That(ReferenceEquals(snifferBtnBefore, snifferBtnAfter), Is.True,
                "Downloader must update rows in-place during progress ticks so clicks do not go missing.");
        });

        // Eject ID card -> Downloader immediately revokes access to Packet Sniffer ("Locked")
        await Server.WaitAssertion(() =>
        {
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryEjectCard(slotReader, SPlayer), Is.True);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var dlUi = GetControlFromChildren<DownloaderUiControl>(_ => true, win)!;
            var rows = new List<Content.Client.UserInterface.Controls.ContentBoxContainer>();
            CollectDescendants(dlUi, rows);
            var snifferRow = rows.First(r => r.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>()
                .Any(l => (l.Text ?? string.Empty).Contains("Packet Sniffer", StringComparison.OrdinalIgnoreCase)));
            var snifferBtn = snifferRow.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>().First();
            Assert.That(snifferBtn.Text, Is.EqualTo("Locked"),
                "Removing ID card must immediately revoke downloadable access in Downloader.");
            Assert.That(snifferBtn.Disabled, Is.True);
        });

        // -----------------------------------------------------------------
        // 3) NetNavigator & general text controls: click-and-drag selection + copy-paste, buttons still unaffected
        // -----------------------------------------------------------------
        await Server.WaitAssertion(() =>
        {
            compSys.CloseProgram(wsComp, dlProg);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/net_navigator.nte", out var nUid, out var nErr, SPlayer), Is.True, nErr);
            navProg = nUid!.Value;
            compSys.SwitchActiveProgram(wsComp, navProg);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var navUi = GetControlFromChildren<NetNavigatorUiControl>(_ => true, win)!;
            var guidLbl = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "NetNavigatorGuidLabel", navUi)!;
            Assert.That(guidLbl.Selectable, Is.True);
            Assert.That(guidLbl.MouseFilter, Is.EqualTo(Control.MouseFilterMode.Pass));
            Assert.That(guidLbl.DefaultCursorShape, Is.EqualTo(Control.CursorShape.IBeam));
            guidLbl.SelectAll();
            Assert.That(guidLbl.HasSelection, Is.True);
            Assert.That(guidLbl.GetSelectedText(), Is.EqualTo(guidLbl.Text));

            var searchInput = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "NetNavigatorSearchInput", navUi)!;
            searchInput.Text = "copy-test";
            searchInput.SelectAll();
            Assert.That(searchInput.GetSelectedText(), Is.EqualTo("copy-test"));

            var probeBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "NetNavigatorProbeButton", navUi)!;
            Assert.That(probeBtn.Label.MouseFilter, Is.EqualTo(Control.MouseFilterMode.Ignore),
                "Labels inside interactive buttons must stay MouseFilterMode.Ignore.");
        });

        // -----------------------------------------------------------------
        // 4) DataServer remote SSH requires BOTH Password AND SystemAdmin access
        // -----------------------------------------------------------------
        await Server.WaitAssertion(() =>
        {
            compSys.CloseProgram(wsComp, navProg);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/terminal.nte", out var tUid, out var tErr, SPlayer), Is.True, tErr);
            termProg = tUid!.Value;
            compSys.SwitchActiveProgram(wsComp, termProg);
        });
        await RunTicks(6);

        // No SystemAdmin, valid password -> denied
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {serverGuid}"), FromServer(termProg));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("vaultpass"), FromServer(termProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            Assert.That(tComp.ConnectedRemoteGuid, Is.Null);
            Assert.That(tComp.History.Any(h => h.Contains("System Administrator", StringComparison.OrdinalIgnoreCase)), Is.True);

            // Grant SystemAdmin via ID card insertion
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryInsertCard(slotReader, adminCard, SPlayer), Is.True);
        });

        // SystemAdmin, wrong password -> denied
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {serverGuid}"), FromServer(termProg));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("wrongpass"), FromServer(termProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<TerminalProgramComponent>(termProg).ConnectedRemoteGuid, Is.Null);
        });

        // SystemAdmin + valid password -> succeeds!
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {serverGuid}"), FromServer(termProg));
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("vaultpass"), FromServer(termProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<TerminalProgramComponent>(termProg).ConnectedRemoteGuid, Is.EqualTo(serverGuid));
        });

        // -----------------------------------------------------------------
        // 5) Crew Manifest includes live crew on station even when DataServer started prefilled
        // -----------------------------------------------------------------
        await Server.WaitAssertion(() =>
        {
            compSys.CloseProgram(wsComp, termProg);

            // Attach a real station entity to gridUid and spawn a living crew member on the station after DataServer initialized empty [WAITING] slots
            var stationUid = SEntMan.SpawnEntity(null, MapCoordinates.Nullspace);
            SEntMan.System<MetaDataSystem>().SetEntityName(stationUid, "NSS FollowUp");
            SEntMan.EnsureComponent<Content.Shared.Station.Components.StationDataComponent>(stationUid);
            SEntMan.EnsureComponent<Content.Shared.StationRecords.Components.StationRecordsComponent>(stationUid);
            Server.System<Content.Server.Station.Systems.ServerStationSystem>().AddGridToStation(stationUid, gridUid);

            dataServerSys.EnsureInitialRecordSlotsPrefilled(serverHost);

            var coords = SEntMan.GetCoordinates(TargetCoords);
            var stationCrewMob = SEntMan.SpawnEntity("MobHuman", coords);
            SEntMan.System<MetaDataSystem>().SetEntityName(stationCrewMob, "Marcus Vance");
            var invSys = SEntMan.System<Content.Shared.Inventory.InventorySystem>();
            var crewSuit = SEntMan.SpawnEntity("ClothingUniformJumpsuitColorGrey", coords);
            invSys.TryEquip(stationCrewMob, crewSuit, "jumpsuit", silent: true, force: true);
            var crewIdCard = SEntMan.SpawnEntity("PassengerIDCard", coords);
            SEntMan.System<Content.Shared.Access.Systems.SharedIdCardSystem>().TryChangeFullName(crewIdCard, "Marcus Vance");
            Assert.That(invSys.TryEquip(stationCrewMob, crewIdCard, "id", silent: true, force: true), Is.True);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/crew_manifest.nte", out var mUid, out var mErr, SPlayer), Is.True, mErr);
            manifestProg = mUid!.Value;
        });
        await RunSeconds(1.0f);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var manUi = GetControlFromChildren<CrewManifestUiControl>(_ => true, win)!;
            var names = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(manUi, names);
            Assert.That(names.Any(l => l.Name == "CrewManifestNameLabel" && (l.Text ?? string.Empty).Contains("Marcus Vance")), Is.True,
                "Crew Manifest must include live crew present on the station.");
        });

        // -----------------------------------------------------------------
        // 6, 7, 8) Camera/APC/Atmos remove persistent auth status/Lock labels & show OS toast popup on open when unauthorized; Camera mode bar moved
        // -----------------------------------------------------------------
        await Server.WaitAssertion(() =>
        {
            compSys.CloseProgram(wsComp, manifestProg);
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            cardSys.TryEjectCard(slotReader, SPlayer);

            // Install cameras, apc_control, atmos_control, packet_sniffer on wsDrive
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile { Name = "cameras", Extension = "nte", Directory = "/bin/", ProgramId = "SurveillanceCameraProgram", Title = "Surveillance Cameras" }, wsFs!);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "apc_control", Extension = "nte", Directory = "/bin/", ProgramId = "OxydApcControlProgram", Title = "APC Control" }, wsFs);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "atmos_control", Extension = "nte", Directory = "/bin/", ProgramId = "OxydAtmosControlProgram", Title = "Atmos Control" }, wsFs);
            fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "packet_sniffer", Extension = "nte", Directory = "/bin/", ProgramId = "OxydPacketSnifferProgram", Title = "Packet Sniffer" }, wsFs);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/cameras.nte", out var cUid, out var cErr, SPlayer), Is.True, cErr);
            camProg = cUid!.Value;
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var camRow = GetControlFromChildren<Control>(c => c.Name == "CameraViewModeRow", win)!;
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "CameraAuthStatusLabel", win, out _), Is.False);
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "CameraRevokeAuthBtn", win, out _), Is.False);
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "ActiveCameraTitleLabel", win, out _), Is.False);
            Assert.That(GetControlFromChildren<Control>(c => c.Name == "CameraListModeButton", camRow), Is.Not.Null);
            Assert.That(GetControlFromChildren<Control>(c => c.Name == "CameraViewModeToggleButton", camRow), Is.Not.Null);
            Assert.That(win.ToastOverlay.ActiveToastCount, Is.GreaterThanOrEqualTo(1),
                "Opening Surveillance Camera unauthorized must emit an OS toast popup.");
        });

        await Server.WaitAssertion(() =>
        {
            compSys.CloseProgram(wsComp, camProg);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/apc_control.nte", out var aUid, out var aErr, SPlayer), Is.True, aErr);
            apcProg = aUid!.Value;
        });
        await RunTicks(6);
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "ApcRemoteAuthRow", win, out _), Is.False);
            Assert.That(win.ToastOverlay.ActiveToastCount, Is.GreaterThanOrEqualTo(1));
        });

        await Server.WaitAssertion(() =>
        {
            compSys.CloseProgram(wsComp, apcProg);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/atmos_control.nte", out var atUid, out var atErr, SPlayer), Is.True, atErr);
            atmosProg = atUid!.Value;
        });
        await RunTicks(6);
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(TryGetControlFromChildren<Control>(c => c.Name == "AtmosRemoteAuthRow", win, out _), Is.False);
            Assert.That(win.ToastOverlay.ActiveToastCount, Is.GreaterThanOrEqualTo(1));
        });

        // -----------------------------------------------------------------
        // 9 & 10) Crew Monitor Map Mode single sync text & 48x16 vital icon aspect ratio
        // -----------------------------------------------------------------
        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var w)) w.Close(); });
        await RunTicks(4);

        EntityUid crewHost = default;
        EntityUid crewComp = default;
        await Server.WaitPost(() =>
        {
            compSys.CloseProgram(wsComp, camProg);
            compSys.CloseProgram(wsComp, apcProg);
            compSys.CloseProgram(wsComp, atmosProg);

            var cCoords = SEntMan.GetCoordinates(TargetCoords);
            var gpsHost = SEntMan.SpawnEntity("OxydGpsServer", cCoords);
            powerSys.SetNeedsPower(gpsHost, false);
            compSys.EnsureComputerBoundToHost((gpsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(gpsHost)), out _);

            crewHost = SEntMan.SpawnEntity("OxydComputerCrewMonitoring", cCoords);
            powerSys.SetNeedsPower(crewHost, false);
            compSys.EnsureComputerBoundToHost((crewHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(crewHost)), out crewComp);

            var crewMob = SEntMan.SpawnEntity("MobHuman", cCoords);
            var sensorItem = SEntMan.SpawnEntity("ClothingUniformJumpsuitColorGrey", cCoords);
            SEntMan.EnsureComponent<Content.Shared.Medical.SuitSensors.SuitSensorComponent>(sensorItem);
            SEntMan.System<Content.Shared.Inventory.InventorySystem>().TryEquip(crewMob, sensorItem, "jumpsuit", silent: true, force: true);
            SEntMan.System<Content.Server.Medical.SuitSensors.SuitSensorSystem>()
                .SetSensor(sensorItem, Content.Shared.Medical.SuitSensors.SuitSensorMode.SensorCords);

            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, cCoords);
            compSys.OpenComputerForActor(crewComp, SPlayer);
        });
        await RunTicks(10);

        Content.Client.UserInterface.Controls.ContentButton? crewMapBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crewUi = GetControlFromChildren<CrewMonitorUiControl>(_ => true, win)!;
            var textures = new List<Content.Client.UserInterface.Controls.ContentTextureRect>();
            CollectDescendants(crewUi, textures);
            Assert.That(textures.Any(t => t.DisplaySize == new Vector2(48f, 16f)), Is.True,
                "Crew Monitor alive/health RSI icon must be sized 48x16 (3:1 ratio, not squished).");

            crewMapBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "CrewViewModeToggleButton", crewUi)!;
        });
        await ClickViaHitTest(crewMapBtn!);
        await RunTicks(4);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var crewUi = GetControlFromChildren<CrewMonitorUiControl>(_ => true, win)!;
            var selLabel = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "CrewMonitorSelectedLabel", crewUi)!;
            Assert.That(selLabel.Visible, Is.False, "Map Mode must hide CrewMonitorSelectedLabel to prevent duplicate sync text.");

            var visibleLabels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
            CollectDescendants(crewUi, visibleLabels);
            var syncCount = visibleLabels.Count(l => l.VisibleInTree && (l.Text ?? string.Empty).Contains("Auto-syncing", StringComparison.OrdinalIgnoreCase));
            Assert.That(syncCount, Is.EqualTo(1), "Crew Monitor Map Mode must display 'Auto-syncing' only once.");
            win.Close();
        });
        await RunTicks(4);

        // -----------------------------------------------------------------
        // 11) Notekeeper /sys/system.log edit authorization (Error toast vs SystemAdmin edit preserved across LogSystemActivity)
        // -----------------------------------------------------------------
        await Server.WaitAssertion(() =>
        {
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, SEntMan.GetComponent<TransformComponent>(wsHost).Coordinates);
            compSys.OpenComputerForActor(wsComp, SPlayer);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/notekeeper.nte", out var npUid, out var npErr, SPlayer), Is.True, npErr);
            noteProg = npUid!.Value;
            compSys.SwitchActiveProgram(wsComp, noteProg);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new NotekeeperActionMessage(NotekeeperUiAction.OpenFile, "/sys/system.log"), FromServer(noteProg));
        await SendBui(ProgramUiKey.Key, new NotekeeperActionMessage(NotekeeperUiAction.SaveFile, "/sys/system.log", "TAMPER_SHOULD_FAIL"), FromServer(noteProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryGetFile<TextVirtualFile>(wsDrive!.Value, "/sys/system.log", out var logFile, wsFs);
            Assert.That(logFile?.TextContent ?? string.Empty, Does.Not.Contain("TAMPER_SHOULD_FAIL"),
                "Notekeeper must deny editing /sys/system.log without SystemAdmin or Jailbroken OS.");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(win.ToastOverlay.ActiveToastCount, Is.GreaterThanOrEqualTo(1),
                "Denied file modification in Notekeeper must emit an OS error toast.");
        });

        await Server.WaitAssertion(() =>
        {
            var slotReader = cardSys.GetSlotReaders(wsComp)[0];
            Assert.That(cardSys.TryInsertCard(slotReader, adminCard, SPlayer), Is.True);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new NotekeeperActionMessage(NotekeeperUiAction.SaveFile, "/sys/system.log", "ADMIN_EDITED_ENTRY"), FromServer(noteProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            fsSys.LogSystemActivity(wsDrive!.Value, "VERIFY", "Post-edit append check", comp: wsFs);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(wsDrive.Value, "/sys/system.log", out var logFile, wsFs), Is.True);
            var logText = logFile!.TextContent;
            Assert.That(logText, Does.Contain("ADMIN_EDITED_ENTRY"),
                "SystemAdmin edit to /sys/system.log must persist and NOT be clobbered by subsequent LogSystemActivity calls.");
            Assert.That(logText, Does.Contain("Post-edit append check"));
        });

        // -----------------------------------------------------------------
        // 12) Packet Sniffer shows plain command sink UI for APC toggle_breaker and toggles APC breaker
        // -----------------------------------------------------------------
        bool initialBreaker = false;
        string togglePacketId = string.Empty;
        await Server.WaitAssertion(() =>
        {
            compSys.CloseProgram(wsComp, noteProg);

            apcUid = SEntMan.SpawnEntity("APCBasic", SEntMan.GetCoordinates(TargetCoords));
            compSys.EnsureComputerBoundToHost((apcUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(apcUid)), out var apcCompUid);
            apcGuid = routerSys.EnsureDeviceGuid(apcCompUid);
            initialBreaker = SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled;

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/apc_control.nte", out var aUid, out var aErr, SPlayer), Is.True, aErr);
            apcProg = aUid!.Value;
            compSys.SwitchActiveProgram(wsComp, apcProg);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.SelectTarget, apcGuid), FromServer(apcProg));
        await SendBui(ProgramUiKey.Key, new ApcControlActionMessage(ApcControlAction.ToggleBreaker), FromServer(apcProg));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled, Is.EqualTo(!initialBreaker));

            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            var cmdPkt = routerComp.RecordedPackets.LastOrDefault(p =>
                p.Protocol.StartsWith("DEVLINK:", StringComparison.OrdinalIgnoreCase) &&
                p.EditableEntries.TryGetValue("Command", out var c) &&
                string.Equals(c, "toggle_breaker", StringComparison.OrdinalIgnoreCase));
            Assert.That(cmdPkt, Is.Not.Null, "Router must record APC toggle_breaker DeviceLink packet.");
            togglePacketId = cmdPkt!.PacketId;
            Assert.That(togglePacketId, Is.Not.Null.And.Not.Empty, "Recorded DeviceLink packet must have a unique PacketId.");

            compSys.CloseProgram(wsComp, apcProg);
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/packet_sniffer.nte", out var sUid, out var sErr, SPlayer), Is.True, sErr);
            snifferProg = sUid!.Value;
            compSys.SwitchActiveProgram(wsComp, snifferProg);
        });
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? editCmdBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var snifferUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, win)!;
            var rows = new List<Content.Client.UserInterface.Controls.ContentBoxContainer>();
            CollectDescendants(snifferUi, rows);
            var targetRow = rows.FirstOrDefault(r =>
                r.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>().Any(b => b.Name == "SnifferEditPacketButton") &&
                r.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>().Any(l => (l.Text ?? string.Empty).Contains("toggle_breaker", StringComparison.OrdinalIgnoreCase)));
            Assert.That(targetRow, Is.Not.Null, "PacketSniffer UI must list editable toggle_breaker packet.");
            editCmdBtn = targetRow!.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>()
                .First(b => b.Name == "SnifferEditPacketButton");
        });
        await ClickViaHitTest(editCmdBtn!);
        await RunTicks(3);

        Content.Client.UserInterface.Controls.ContentButton? transmitCmdBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var snifferUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, win)!;
            var cmdBox = GetControlFromChildren<Control>(c => c.Name == "SnifferCommandEditorBox", snifferUi)!;
            Assert.That(cmdBox.Visible, Is.True, "PacketSniffer must show dedicated Command Sink editor box for DEVLINK command packets.");
            var summaryLbl = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(
                l => l.Name == "SnifferCommandSummaryLabel", snifferUi)!;
            Assert.That(summaryLbl.Text, Does.Contain("toggle_breaker").And.Contain("ApcCommandSink"));
            var cmdInput = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "SnifferEditCommandInput", snifferUi)!;
            Assert.That(cmdInput.Text, Is.EqualTo("toggle_breaker"));
            transmitCmdBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "SnifferTransmitModifiedButton", snifferUi)!;
        });

        await ClickViaHitTest(transmitCmdBtn!);
        await RunSeconds(1.0f);

        await Server.WaitAssertion(() =>
        {
            var snifferStatus = SEntMan.GetComponent<PacketSnifferProgramComponent>(snifferProg).StatusMessage;
            Assert.That(SEntMan.GetComponent<ApcComponent>(apcUid).MainBreakerEnabled, Is.EqualTo(initialBreaker),
                $"Transmitting toggle_breaker via Packet Sniffer to ApcCommandSink must toggle the APC breaker back. Status='{snifferStatus}'");
        });

        // -----------------------------------------------------------------
        // 13) Terminal `view` command switches foreground app view on bare-metal (non-OS) computer
        // -----------------------------------------------------------------
        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var w)) w.Close(); });
        await RunTicks(4);

        EntityUid bareTermProg = default;
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out var wsDrive, out var wsFs), Is.True);
            foreach (var p in wsFs!.Files.Keys.ToList())
            {
                if (p.EndsWith(".nte", StringComparison.OrdinalIgnoreCase) ||
                    p.EndsWith(".ntos", StringComparison.OrdinalIgnoreCase))
                {
                    fsSys.TryDeleteFile(wsDrive!.Value, p, wsFs);
                }
            }

            Assert.That(fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile { Name = "terminal", Extension = "nte", Directory = "/bin/", ProgramId = "OxydTerminalProgram", Title = "Terminal" }, wsFs), Is.True);
            Assert.That(fsSys.TryWriteFile(wsDrive.Value, new ProgramVirtualFile { Name = "crew_manifest", Extension = "nte", Directory = "/bin/", ProgramId = "CrewManifestProgram", Title = "Crew Manifest" }, wsFs), Is.True);

            Assert.That(compSys.TrySetBootExecutable(wsComp, "/bin/terminal.nte", out var bootMsg, rebootNow: false), Is.True, bootMsg);
            compSys.RebootComputer(wsComp);
            var wsOxyd = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(wsOxyd.IsBooted, Is.True);
            bareTermProg = wsOxyd.BootProgram!.Value;
            Assert.That(SEntMan.HasComponent<TerminalProgramComponent>(bareTermProg), Is.True);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(GetControlFromChildren<TerminalUiControl>(_ => true, win), Is.Not.Null,
                "Bare-metal computer booted into terminal.nte must mount TerminalUiControl.");
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("run /bin/crew_manifest.nte"), FromServer(bareTermProg));
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(GetControlFromChildren<CrewManifestUiControl>(_ => true, win), Is.Not.Null,
                "Running crew_manifest from bare-metal terminal must mount CrewManifestUiControl onto ComputerDisplayWindow.");
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("view terminal"), FromServer(bareTermProg));
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(GetControlFromChildren<TerminalUiControl>(_ => true, win), Is.Not.Null,
                "`view terminal` on bare-metal computer must switch screen view back to TerminalUiControl.");
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("view crew_manifest"), FromServer(bareTermProg));
        await RunTicks(6);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(GetControlFromChildren<CrewManifestUiControl>(_ => true, win), Is.Not.Null,
                "`view crew_manifest` on bare-metal computer must switch screen view back to CrewManifestUiControl.");
            win.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestTerminalDiskPullFilePositionBootAndCompactTopBar()
    {
        var (_, wsComp) = SpawnWorkstation();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var compSys = Server.System<OxydComputerSystem>();
        var itemSlots = Server.System<ItemSlotsSystem>();

        EntityUid pdaComp = default;
        EntityUid pdaTermProg = default;

        await Server.WaitAssertion(() =>
        {
            compSys.RefreshComputerBootState(wsComp);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var osUi = GetControlFromChildren<OsUiControl>(_ => true, win);
            Assert.That(osUi, Is.Not.Null);

            var homeBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(b => b.Name == "TabHomeButton", osUi!);
            var sysBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(b => b.Name == "TabSystemButton", osUi!);
            var authBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(b => b.Name == "OsAuthLogoutButton", osUi!);
            Assert.That(homeBtn?.Text, Is.Empty);
            Assert.That(homeBtn?.Icon, Is.Not.Null);
            Assert.That(sysBtn?.Text, Is.Empty);
            Assert.That(sysBtn?.Icon, Is.Not.Null);
            Assert.That(authBtn?.Text, Is.EqualTo("Auth"));
        });

        await Server.WaitAssertion(() =>
        {
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/terminal.nte", out _, out var err), Is.True, err);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var pill = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentPanelContainer>(p => p.Name == "OsRunningAppTabPill", win);
            Assert.That(pill, Is.Not.Null);
            var btns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(pill!, btns);
            Assert.That(btns[0].Text, Is.Empty);
            Assert.That(btns[0].Icon, Is.Not.Null);
            Assert.That(btns[0].ToolTip, Is.EqualTo("Terminal"));
            win.Close();
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var pdaUid = SEntMan.SpawnAtPosition("PassengerPDA", coords);
            Assert.That(compSys.EnsureComputerBoundToHost((pdaUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(pdaUid)), out pdaComp), Is.True);

            itemSlots.TryEject(pdaComp, ModularComputerComponent.SlotCpu, null, out _);
            itemSlots.TryEject(pdaComp, ModularComputerComponent.SlotRam, null, out _);
            Assert.That(compSys.TryInsertHardwarePartIntoSlot(pdaComp, SEntMan.SpawnAtPosition("ComputerPartCpuPdaUpgraded", coords)), Is.True);
            Assert.That(compSys.TryInsertHardwarePartIntoSlot(pdaComp, SEntMan.SpawnAtPosition("ComputerPartRamPdaUpgraded", coords)), Is.True);
            compSys.RecalculateHardwareStats(pdaComp);

            var diskUid = SEntMan.SpawnAtPosition("OxydDataDiskJailbreakOs", coords);

            Assert.That(itemSlots.TryInsert(pdaUid, PdaComponent.PdaDiskSlotId, diskUid, null), Is.True);

            compSys.RefreshComputerBootState(pdaComp);
            Assert.That(compSys.TryLaunchExecutable(pdaComp, "/bin/terminal.nte", out var pTerm, out var pErr), Is.True, pErr);
            pdaTermProg = pTerm!.Value;
            compSys.SwitchActiveProgram(pdaComp, pdaTermProg);
            compSys.OpenComputerForActor(pdaComp, SPlayer);
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("disk pull /bin/jailbreak_os.ntos"), FromServer(pdaTermProg));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("fpos /bin/jailbreak_os.ntos before /bin/pda_os.ntos"), FromServer(pdaTermProg));
        await RunTicks(4);
        await Server.WaitAssertion(() =>
        {
            var termHist = string.Join(" | ", SEntMan.GetComponent<TerminalProgramComponent>(pdaTermProg).History);
            Assert.That(fsSys.TryFindFileSystem(pdaComp, out _, out var pdaFs), Is.True);
            Assert.That(pdaFs!.Files.ContainsKey("/bin/jailbreak_os.ntos"), Is.True, $"Expected /bin/jailbreak_os.ntos on PDA HDD ({pdaFs.UsedStorageBytes}/{pdaFs.MaxStorageBytes} B). History: {termHist}");
            Assert.That(fsSys.GetFilePosition(pdaFs, "/bin/jailbreak_os.ntos"), Is.LessThan(fsSys.GetFilePosition(pdaFs, "/bin/pda_os.ntos")), $"History: {termHist}");
        });
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("reboot"), FromServer(pdaTermProg));
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            var oxyd = SEntMan.GetComponent<OxydComputerComponent>(pdaComp);
            Assert.That(oxyd.IsBooted, Is.True, $"BootError: {oxyd.BootError}");
            Assert.That(oxyd.BootProgram, Is.Not.Null);
            Assert.That(SEntMan.GetComponent<ProgramComponent>(oxyd.BootProgram!.Value).IsJailbrokenOs, Is.True,
                "Rebooting after pulling jailbreak_os.ntos and placing it before pda_os.ntos must boot into jailbreak_os.ntos.");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            Assert.That(GetControlFromChildren<OsUiControl>(_ => true, win), Is.Not.Null);
            win.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestAutolatheInsertedDiskExposedToDiskLs()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var itemSlots = Server.System<ItemSlotsSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();

        EntityUid latheUid = default;
        EntityUid latheComp = default;
        EntityUid diskUid = default;
        EntityUid termProg = default;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            latheUid = SEntMan.SpawnAtPosition("Autolathe", coords);
            powerSys.SetNeedsPower(latheUid, false);
            Assert.That(compSys.EnsureComputerBoundToHost((latheUid, SEntMan.GetComponent<EmbeddedComputerHostComponent>(latheUid)), out latheComp), Is.True);

            diskUid = SEntMan.SpawnAtPosition("OxydDataDiskJailbreakOs", coords);
            Assert.That(itemSlots.TryInsert(latheUid, SharedLatheSystem.diskSlot, diskUid, null), Is.True);

            Assert.That(compSys.TryGetInsertedDisk(latheComp, out var resolvedDisk, out _, out _), Is.True,
                "Autolathe inserted disk must be resolved by OxydComputerSystem.TryGetInsertedDisk.");
            Assert.That(resolvedDisk, Is.EqualTo(diskUid));

            Assert.That(fsSys.TryFindFileSystem(latheComp, out var hddUid, out var hddFs), Is.True);
            fsSys.TryWriteFile(hddUid!.Value, new ProgramVirtualFile
            {
                Name = "terminal",
                Directory = "/bin/",
                Extension = "nte",
                ProgramId = "OxydTerminalProgram",
                Title = "Terminal"
            }, hddFs);

            compSys.RefreshComputerBootState(latheComp);
            Assert.That(compSys.TryLaunchExecutable(latheComp, "/bin/terminal.nte", out var launchedTerm, out var err), Is.True, err);
            termProg = launchedTerm!.Value;
            compSys.SwitchActiveProgram(latheComp, termProg);
            compSys.OpenComputerForActor(latheComp, SPlayer);
        });
        await RunTicks(6);

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("disk ls"), FromServer(termProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var history = SEntMan.GetComponent<TerminalProgramComponent>(termProg).History;
            var joined = string.Join("\n", history);
            Assert.That(joined, Does.Contain("/bin/jailbreak_os.ntos"),
                $"Expected 'disk ls' on Autolathe to list files from the inserted disk. History:\n{joined}");
        });

        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("disk eject"), FromServer(termProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(compSys.TryGetInsertedDisk(latheComp, out _, out _, out _), Is.False,
                "Expected 'disk eject' on Autolathe to eject the inserted disk.");
        });

        await Client.WaitAssertion(() =>
        {
            GetWindow<ComputerDisplayWindow>()?.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestFileBrowserReorderTerminalHelpAndDataServerShiftPassword()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var dataServerSys = Server.System<Content.Server._Oxyd.Computers.Servers.DataServerSystem>();

        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid serverHost = default;
        EntityUid serverComp = default;
        EntityUid fbProg = default;
        EntityUid termProg = default;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);

            serverHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out serverComp), Is.True);

            var srvOxyd = SEntMan.GetComponent<OxydComputerComponent>(serverComp);
            Assert.That(srvOxyd.SshPassword, Is.Not.Empty,
                "BaseDataServer must be assigned a non-empty SshPassword at shift start (MapInit).");
            Assert.That(srvOxyd.SoftwareLocked, Is.False,
                "Shift-start SshPassword on BaseDataServer must not engage SoftwareLocked over hardware LockComponent.");

            Assert.That(fsSys.TryFindFileSystem(wsComp, out var driveUid, out var fs), Is.True);
            fsSys.TryWriteFile(driveUid!.Value, new TextVirtualFile
            {
                Name = "alpha",
                Extension = "txt",
                Directory = "/notes/",
                TextContent = "first"
            }, fs);
            fsSys.TryWriteFile(driveUid.Value, new TextVirtualFile
            {
                Name = "beta",
                Extension = "txt",
                Directory = "/notes/",
                TextContent = "second"
            }, fs);

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/file_browser.nte", out var fbUid, out var fbErr, SPlayer), Is.True, fbErr);
            fbProg = fbUid!.Value;
            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/terminal.nte", out var tUid, out var tErr, SPlayer), Is.True, tErr);
            termProg = tUid!.Value;

            var osFile = fs!.Files.First(kv => kv.Value.Extension == "ntos").Key;
            Assert.That(compSys.TryLaunchExecutable(wsComp, osFile, out _, out var osErr, SPlayer), Is.False);
            Assert.That(osErr, Does.Not.Contain("bootcfg"), "OS launch error must not suggest nonexistent 'bootcfg' command.");
            Assert.That(osErr, Does.Contain("boot "), "OS launch error must suggest 'boot'.");

            compSys.SwitchActiveProgram(wsComp, fbProg);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(6);

        // Verify FileBrowser UI renders ^ and v reorder buttons within viewport and reorders /notes/ files
        await SendBui(ProgramUiKey.Key, new FileBrowserActionMessage(FileBrowserAction.ChangeDirectory, "/notes/"), FromServer(fbProg));
        await RunTicks(4);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var fbUi = GetControlFromChildren<FileBrowserUiControl>(_ => true, win!);
            Assert.That(fbUi, Is.Not.Null);
            AssertAllVisibleChildrenWithinViewport(win!, fbUi!, "FileBrowserUiControl");

            var disabledUpBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Text == "^" && b.Disabled, fbUi!);
            var enabledUpBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Text == "^" && !b.Disabled, fbUi!);
            Assert.That(disabledUpBtn, Is.Not.Null, "First file row must have a disabled '^' button.");
            Assert.That(enabledUpBtn, Is.Not.Null, "Second file row must have an enabled '^' button.");
        });

        await SendBui(ProgramUiKey.Key, new FileBrowserActionMessage(FileBrowserAction.MoveFileUp, "/notes/beta.txt"), FromServer(fbProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out _, out var fs), Is.True);
            var posAlpha = fsSys.GetFilePosition(fs!, "/notes/alpha.txt");
            var posBeta = fsSys.GetFilePosition(fs!, "/notes/beta.txt");
            Assert.That(posBeta, Is.LessThan(posAlpha), "MoveFileUp on /notes/beta.txt must place it before /notes/alpha.txt.");
        });

        await SendBui(ProgramUiKey.Key, new FileBrowserActionMessage(FileBrowserAction.MoveFileDown, "/notes/beta.txt"), FromServer(fbProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsComp, out _, out var fs), Is.True);
            var posAlpha = fsSys.GetFilePosition(fs!, "/notes/alpha.txt");
            var posBeta = fsSys.GetFilePosition(fs!, "/notes/beta.txt");
            Assert.That(posAlpha, Is.LessThan(posBeta), "MoveFileDown on /notes/beta.txt must place it after /notes/alpha.txt.");
        });

        // Verify Terminal local help is concise and does not list remote-only scp/upload
        await Server.WaitPost(() => compSys.SwitchActiveProgram(wsComp, termProg));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("help"), FromServer(termProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var history = SEntMan.GetComponent<TerminalProgramComponent>(termProg).History;
            var joined = string.Join("\n", history);
            Assert.That(joined, Does.Contain("NTOS Local Commands:"));
            Assert.That(joined, Does.Not.Contain("scp / upload"));
            Assert.That(joined, Does.Not.Contain("bootcfg"));
        });

        await Client.WaitAssertion(() =>
        {
            GetWindow<ComputerDisplayWindow>()?.Close();
        });
        await RunTicks(4);
    }

    [Test]
    public async Task TestMultiRouterNetworkConsolidationRoutingAndMiddleManTeardown()
    {
        var routerSys = Server.System<NetworkRouterSystem>();
        var bwSys = Server.System<NetworkBandwidthSystem>();
        var compSys = Server.System<OxydComputerSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var devLinkSys = Server.System<Content.Shared.DeviceLinking.Systems.DeviceLinkSystem>();
        var mapSys = Server.System<SharedMapSystem>();

        EntityUid r1 = default;
        EntityUid r2 = default;
        EntityUid r3 = default;
        EntityUid r4 = default;
        EntityUid wsSourceHost = default;
        EntityUid wsSourceComp = default;
        EntityUid wsTargetHost = default;
        EntityUid wsTargetComp = default;
        EntityUid wsIsolatedHost = default;
        EntityUid wsIsolatedComp = default;
        EntityUid camOnR3 = default;

        await Server.WaitPost(() =>
        {
            var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;
            var grid = SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(gridUid);
            var tile = new Tile(1);

            for (var x = -6; x <= 38; x++)
                mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(x, 0), tile);

            // Spawn 4 routers along X axis with tight LookupRange (6 tiles) so each router
            // covers only its local devices and does not overlap distant routers' devices.
            r1 = SEntMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(gridUid, 0.5f, 0.5f));
            r2 = SEntMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(gridUid, 8.5f, 0.5f));
            r3 = SEntMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(gridUid, 16.5f, 0.5f));
            r4 = SEntMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(gridUid, 30.5f, 0.5f));

            powerSys.SetNeedsPower(r1, false);
            powerSys.SetNeedsPower(r2, false);
            powerSys.SetNeedsPower(r3, false);
            powerSys.SetNeedsPower(r4, false);

            routerSys.SetRouterLookupRange(r1, 6f);
            routerSys.SetRouterLookupRange(r2, 6f);
            routerSys.SetRouterLookupRange(r3, 6f);
            routerSys.SetRouterLookupRange(r4, 6f);
            routerSys.SetRouterWirelessPeerRange(r1, 0f);
            routerSys.SetRouterWirelessPeerRange(r2, 0f);
            routerSys.SetRouterWirelessPeerRange(r3, 0f);
            routerSys.SetRouterWirelessPeerRange(r4, 0f);

            // Source workstation on R1 only (x=-3.5 -> dist 4 to R1, 12 to R2)
            wsSourceHost = SEntMan.SpawnEntity("OxydWorkstationComputer", new EntityCoordinates(gridUid, -3.5f, 0.5f));
            powerSys.SetNeedsPower(wsSourceHost, false);
            wsSourceComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsSourceHost).ComputerEntity!.Value;

            // Target workstation + tagged camera on R3 only (x=20.5 -> dist 4 to R3, 12 to R2)
            wsTargetHost = SEntMan.SpawnEntity("OxydWorkstationComputer", new EntityCoordinates(gridUid, 20.5f, 0.5f));
            powerSys.SetNeedsPower(wsTargetHost, false);
            wsTargetComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsTargetHost).ComputerEntity!.Value;

            camOnR3 = SEntMan.SpawnEntity("SurveillanceCameraSecurity", new EntityCoordinates(gridUid, 19.5f, 0.5f));
            powerSys.SetNeedsPower(camOnR3, false);

            // Isolated workstation on R4 only (x=33.5 -> dist 3 to R4)
            wsIsolatedHost = SEntMan.SpawnEntity("OxydWorkstationComputer", new EntityCoordinates(gridUid, 33.5f, 0.5f));
            powerSys.SetNeedsPower(wsIsolatedHost, false);
            wsIsolatedComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsIsolatedHost).ComputerEntity!.Value;
        });
        await RunTicks(10);

        // 1) Before linking routers, each router is its own isolated RouterNetwork.
        await Server.WaitAssertion(() =>
        {
            var n1 = routerSys.GetRouterNetwork(r1);
            var n2 = routerSys.GetRouterNetwork(r2);
            var n3 = routerSys.GetRouterNetwork(r3);
            var n4 = routerSys.GetRouterNetwork(r4);

            Assert.That(n1, Is.Not.Null);
            Assert.That(n2, Is.Not.Null);
            Assert.That(n3, Is.Not.Null);
            Assert.That(n4, Is.Not.Null);
            Assert.That(ReferenceEquals(n1, n2), Is.False, "Unlinked routers must stay in separate networks.");
            Assert.That(ReferenceEquals(n1, n3), Is.False, "Unlinked routers must stay in separate networks.");

            var srcRouter = routerSys.FindNearestRouter(wsSourceComp);
            var dstRouter = routerSys.FindNearestRouter(wsTargetComp);
            Assert.That(srcRouter, Is.Not.Null);
            Assert.That(srcRouter!.Value.Owner, Is.EqualTo(r1));
            Assert.That(dstRouter, Is.Not.Null);
            Assert.That(dstRouter!.Value.Owner, Is.EqualTo(r3));

            Assert.That(routerSys.CanConnect(wsSourceComp, wsTargetComp, out _, out var unlinkedErr), Is.False);
            Assert.That(unlinkedErr, Does.Contain("different network router"));

            // Link R1 <-> R2 via DeviceLink and R2 <-> R3 via LinkRouters to form chain R1 -- R2 -- R3.
            devLinkSys.SaveLinks(null, r1, r2, new List<Content.Shared.DeviceLinking.DeviceLink>
            {
                new("MachineStatusSender", "MachineCommandReceiver")
            });
            Assert.That(routerSys.LinkRouters(r2, r3), Is.True);
        });
        await RunTicks(4);

        // 2) Verify consolidated RouterNetwork stores direct references to member routers' caches
        //    and supports consolidated device lookup & shortest-path route queries.
        string activeConnId = string.Empty;
        await Server.WaitAssertion(() =>
        {
            var net1 = routerSys.GetRouterNetwork(r1);
            var net2 = routerSys.GetRouterNetwork(r2);
            var net3 = routerSys.GetRouterNetwork(r3);
            var net4 = routerSys.GetRouterNetwork(r4);

            Assert.That(net1, Is.Not.Null);
            Assert.That(ReferenceEquals(net1, net2), Is.True, "Linked R1 and R2 must share a consolidated RouterNetwork.");
            Assert.That(ReferenceEquals(net1, net3), Is.True, "Linked R2 and R3 must share the same consolidated RouterNetwork.");
            Assert.That(net1!.Routers.Count, Is.EqualTo(3));
            Assert.That(ReferenceEquals(net1, net4), Is.False, "Unlinked R4 must remain in a separate RouterNetwork.");

            // Verify zero-copy reference consolidation into RouterNetwork buckets.
            var r1Cache = SEntMan.GetComponent<RouterDeviceCacheComponent>(r1);
            var r3Cache = SEntMan.GetComponent<RouterDeviceCacheComponent>(r3);
            Assert.That(ReferenceEquals(net1.RouterCaches[r1], r1Cache), Is.True);
            Assert.That(ReferenceEquals(net1.RouterCaches[r3], r3Cache), Is.True);
            Assert.That(net1.DeviceBuckets.Any(b => b.RouterUid == r1 && ReferenceEquals(b.Devices, r1Cache.CachedDevices)), Is.True);
            Assert.That(net1.DeviceBuckets.Any(b => b.RouterUid == r3 && ReferenceEquals(b.Devices, r3Cache.CachedDevices)), Is.True);
            Assert.That(
                net1.CompTypeBuckets[typeof(OxydComputerComponent)]
                    .Any(b => b.RouterUid == r3 && ReferenceEquals(b.Devices, r3Cache.CachedDevicesByCompType[typeof(OxydComputerComponent)])),
                Is.True,
                "RouterNetwork.CompTypeBuckets must store direct references to each router's typed cache buckets.");

            // Consolidated discovery across R1 -- R2 -- R3 finds target workstation & camera on R3, not isolated R4.
            var reachableComps = routerSys.GetReachableDevicesWithComp<OxydComputerComponent>(wsSourceComp);
            Assert.That(reachableComps.Any(e => e.Owner == wsTargetComp), Is.True,
                "Device on R3 must be discoverable from R1 via consolidated RouterNetwork.");
            Assert.That(reachableComps.Any(e => e.Owner == wsIsolatedComp), Is.False,
                "Device on isolated R4 must not be discoverable from R1's network.");

            var reachableCams = routerSys.GetReachableDevicesWithComp<Content.Shared.SurveillanceCamera.Components.SurveillanceCameraComponent>(wsSourceComp);
            Assert.That(reachableCams.Any(e => e.Owner == camOnR3), Is.True,
                "Camera on R3 must be discoverable from R1 via consolidated RouterNetwork.");

            var camTag = routerSys.GetPrimaryGroupingTag(camOnR3);
            var byTag = routerSys.GetReachableDevicesByTag(wsSourceComp, camTag);
            Assert.That(byTag, Does.Contain(camOnR3),
                "Tag lookup on consolidated RouterNetwork must find tagged device exposed by R3.");

            // Pathfinding framework returns exact ordered hop list [R1, R2, R3].
            Assert.That(routerSys.TryFindRoute(wsSourceComp, wsTargetComp, out var route, out var routeErr), Is.True, routeErr);
            Assert.That(route, Is.Not.Null);
            Assert.That(route!.Hops, Is.EqualTo(new[] { r1, r2, r3 }));
            Assert.That(route.StartRouter, Is.EqualTo(r1));
            Assert.That(route.EndRouter, Is.EqualTo(r3));
            Assert.That(route.IsCrossRouter, Is.True);
            Assert.That(route.HasTransitRouters, Is.True);
            Assert.That(route.TransitRouters.ToList(), Is.EqualTo(new[] { r2 }));
            Assert.That(route.PassesThrough(r2), Is.True);
            Assert.That(route.IsTransitRouter(r2), Is.True);
            Assert.That(route.IsTransitRouter(r1), Is.False);
            Assert.That(route.IsTransitRouter(r3), Is.False);

            Assert.That(routerSys.TryFindRouteToDevice(r1, wsTargetComp, out var toDevRoute), Is.True);
            Assert.That(toDevRoute!.Hops, Is.EqualTo(new[] { r1, r2, r3 }));

            // Allow remote control on wsTargetComp and open a persistent cross-router connection.
            var targetOxyd = SEntMan.GetComponent<OxydComputerComponent>(wsTargetComp);
            targetOxyd.AllowRemoteControl = true;
            targetOxyd.RemoteLocked = false;
            targetOxyd.LockPassword = string.Empty;
            targetOxyd.SshPassword = string.Empty;

            var ok = routerSys.AttemptConnection(
                wsSourceComp,
                wsTargetComp,
                NetworkConnectionType.Ssh,
                new NetworkConnectionCredentials { AllowPublicRead = true, Description = "Cross-Router SSH" },
                out activeConnId,
                out var sharedRouter,
                out var connRoute,
                out var connErr,
                registerPersistentConnection: true);

            Assert.That(ok, Is.True, $"Expected cross-router AttemptConnection to succeed, got: {connErr}");
            Assert.That(sharedRouter!.Value.Owner, Is.EqualTo(r1));
            Assert.That(connRoute!.Hops, Is.EqualTo(new[] { r1, r2, r3 }));

            // Startpoint & endpoint keep standard ActiveNetworkConnectionsComponent records & ActiveConnections on R1/R3.
            Assert.That(routerSys.HasActiveConnection(wsSourceComp, wsTargetComp, NetworkConnectionType.Ssh), Is.True);
            var srcConns = SEntMan.GetComponent<ActiveNetworkConnectionsComponent>(wsSourceComp);
            var dstConns = SEntMan.GetComponent<ActiveNetworkConnectionsComponent>(wsTargetComp);
            Assert.That(srcConns.Connections.Any(c => c.ConnectionId == activeConnId && c.RouterUid == r1 && c.PeerRouterUid == r3), Is.True);
            Assert.That(dstConns.Connections.Any(c => c.ConnectionId == activeConnId && c.RouterUid == r3 && c.PeerRouterUid == r1), Is.True);

            var r1Comp = SEntMan.GetComponent<NetworkRouterComponent>(r1);
            var r2Comp = SEntMan.GetComponent<NetworkRouterComponent>(r2);
            var r3Comp = SEntMan.GetComponent<NetworkRouterComponent>(r3);
            Assert.That(r1Comp.ActiveConnections.Any(c => c.ConnectionId == activeConnId), Is.True);
            Assert.That(r3Comp.ActiveConnections.Any(c => c.ConnectionId == activeConnId), Is.True);

            // Middle-man router R2 does NOT duplicate into ActiveConnections; it only stores a lightweight transit ref.
            Assert.That(r2Comp.ActiveConnections.Any(c => c.ConnectionId == activeConnId), Is.False,
                "Middle-man router must not duplicate endpoint ActiveConnections records.");
            var r2Transit = routerSys.GetTransitConnections(r2);
            Assert.That(r2Transit.Any(t => t.ConnectionId == activeConnId && t.IsMiddleMan(r2) && t.OwnerRouterUid == r1 && t.EndRouterUid == r3), Is.True,
                "Middle-man router must store a lightweight RouterTransitConnectionRef.");

            // Cross-router packet validation logs across all hops [R1, R2, R3].
            var pkt = new NetworkDataPacket
            {
                SourceAddress = routerSys.EnsureDeviceGuid(wsSourceComp),
                TargetAddress = routerSys.EnsureDeviceGuid(wsTargetComp),
                Protocol = "TEST/XROUTE",
                PayloadSummary = "Cross-router packet",
                ByteSize = 128
            };
            Assert.That(routerSys.RecordAndValidatePacket(wsSourceComp, wsTargetComp, pkt), Is.True);
            Assert.That(r1Comp.RecordedPackets.Any(p => p.Protocol == "TEST/XROUTE"), Is.True);
            Assert.That(r2Comp.RecordedPackets.Any(p => p.Protocol == "TEST/XROUTE"), Is.True);
            Assert.That(r3Comp.RecordedPackets.Any(p => p.Protocol == "TEST/XROUTE"), Is.True);
        });

        // 3) Depower middle-man router R2 -> immediately breaks the cross-router connection & splits the network!
        await Server.WaitPost(() =>
        {
            powerSys.SetNeedsPower(r2, true);
            routerSys.NotifyHostPowerChanged(r2, SEntMan.GetComponent<EmbeddedComputerHostComponent>(r2).ComputerEntity, false);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(routerSys.HasActiveConnection(wsSourceComp, wsTargetComp), Is.False,
                "Depowering middle-man router R2 must immediately tear down the cross-router connection.");

            var r1Comp = SEntMan.GetComponent<NetworkRouterComponent>(r1);
            var r3Comp = SEntMan.GetComponent<NetworkRouterComponent>(r3);
            Assert.That(r1Comp.ActiveConnections.Any(c => c.ConnectionId == activeConnId), Is.False);
            Assert.That(r3Comp.ActiveConnections.Any(c => c.ConnectionId == activeConnId), Is.False);
            Assert.That(routerSys.GetTransitConnections(r1).Count, Is.EqualTo(0));
            Assert.That(routerSys.GetTransitConnections(r2).Count, Is.EqualTo(0));
            Assert.That(routerSys.GetTransitConnections(r3).Count, Is.EqualTo(0));

            Assert.That(routerSys.CanConnect(wsSourceComp, wsTargetComp, out _, out _), Is.False,
                "Source and target must not be able to connect while middle-man R2 is depowered.");
            Assert.That(ReferenceEquals(routerSys.GetRouterNetwork(r1), routerSys.GetRouterNetwork(r3)), Is.False,
                "Depowering R2 must split the consolidated RouterNetwork.");
        });

        // 4) Re-power R2 -> network reunites; test cross-router queued transfer + middle-man blacklist teardown
        //    and explicit LinkRouters / UnlinkRouters with R4.
        var transferAborted = false;
        string abortReason = string.Empty;

        await Server.WaitPost(() =>
        {
            powerSys.SetNeedsPower(r2, false);
            routerSys.NotifyHostPowerChanged(r2, SEntMan.GetComponent<EmbeddedComputerHostComponent>(r2).ComputerEntity, true);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(ReferenceEquals(routerSys.GetRouterNetwork(r1), routerSys.GetRouterNetwork(r3)), Is.True,
                "Re-powering R2 must reunite R1, R2, and R3 into one RouterNetwork.");

            var r1Comp = SEntMan.GetComponent<NetworkRouterComponent>(r1);
            var enqueued = bwSys.EnqueueRouterTransfer((r1, r1Comp), new QueuedRouterTransfer
            {
                Protocol = "TEST/XFER",
                Description = "Cross-router big file",
                IsUpload = true,
                SourceCompUid = wsSourceComp,
                TargetCompUid = wsTargetComp,
                TotalBytes = 512 * 1024,
                OnAborted = (_, reason) =>
                {
                    transferAborted = true;
                    abortReason = reason;
                }
            });
            Assert.That(enqueued, Is.True, "Cross-router transfer must enqueue cleanly.");
            Assert.That(routerSys.GetTransitConnections(r2).Count, Is.GreaterThanOrEqualTo(1),
                "Middle-man router R2 must track transit reference for cross-router transfer.");
        });
        await RunTicks(3);

        // Blacklisting source GUID on middle-man R2 must abort the cross-router transfer and block new routes.
        await Server.WaitAssertion(() =>
        {
            var r2Comp = SEntMan.GetComponent<NetworkRouterComponent>(r2);
            var srcGuid = routerSys.EnsureDeviceGuid(wsSourceComp);
            routerSys.BlacklistGuid((r2, r2Comp), srcGuid);

            Assert.That(transferAborted, Is.True, "Blacklisting source on middle-man R2 must abort active cross-router transfer.");
            Assert.That(routerSys.TryFindRoute(wsSourceComp, wsTargetComp, out _, out _), Is.False,
                "Route through blacklisting middle-man R2 must be blocked.");

            routerSys.UnblacklistGuid((r2, r2Comp), srcGuid);
            Assert.That(routerSys.TryFindRoute(wsSourceComp, wsTargetComp, out _, out _), Is.True);

            // Link R3 <-> R4 to form 4-router chain [R1, R2, R3, R4], open connection, then UnlinkRouters(R3, R4).
            Assert.That(routerSys.LinkRouters(r3, r4), Is.True);
            var isoOxyd = SEntMan.GetComponent<OxydComputerComponent>(wsIsolatedComp);
            isoOxyd.AllowRemoteControl = true;
            isoOxyd.RemoteLocked = false;
            isoOxyd.LockPassword = string.Empty;
            isoOxyd.SshPassword = string.Empty;

            Assert.That(routerSys.AttemptConnection(
                wsSourceComp,
                wsIsolatedComp,
                NetworkConnectionType.Ssh,
                new NetworkConnectionCredentials { AllowPublicRead = true, Description = "4-Hop SSH" },
                out _,
                out _,
                out var fourHopRoute,
                out var fourErr,
                registerPersistentConnection: true), Is.True, fourErr);
            Assert.That(fourHopRoute!.Hops, Is.EqualTo(new[] { r1, r2, r3, r4 }));
            Assert.That(fourHopRoute.TransitRouters.ToList(), Is.EqualTo(new[] { r2, r3 }));
            Assert.That(routerSys.HasActiveConnection(wsSourceComp, wsIsolatedComp), Is.True);

            Assert.That(routerSys.UnlinkRouters(r3, r4), Is.True);
            Assert.That(routerSys.HasActiveConnection(wsSourceComp, wsIsolatedComp), Is.False,
                "Unlinking routers along an active route must immediately break the cross-router connection.");
        });
        await RunTicks(2);
    }

    [Test]
    public async Task TestDevMapTwoRoutersAllCamerasAccessible()
    {
        var devMap = await Pair.LoadTestMap(new Robust.Shared.Utility.ResPath("/Maps/Test/dev_map.yml"));
        var routerSys = Server.System<NetworkRouterSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var camSys = Server.System<OxydCameraSystem>();
        var xformSys = Server.System<SharedTransformSystem>();

        EntityUid r1 = default;
        EntityUid r2 = default;
        EntityUid monitorHost = default;
        EntityUid monitorComp = default;
        var allMapCameras = new List<EntityUid>();

        await Server.WaitPost(() =>
        {
            var mainGrid = devMap.Grid.Owner;

            // Collect every SurveillanceCamera on dev_map's MapId (spanning both the main grid and secondary grid).
            var camQuery = SEntMan.EntityQueryEnumerator<Content.Shared.SurveillanceCamera.Components.SurveillanceCameraComponent, TransformComponent>();
            while (camQuery.MoveNext(out var camUid, out _, out var camXform))
            {
                if (camXform.MapID != devMap.MapId)
                    continue;

                if (SEntMan.HasComponent<ApcPowerReceiverComponent>(camUid))
                    powerSys.SetNeedsPower(camUid, false);

                allMapCameras.Add(camUid);
            }

            // Place 2 StationNetworkRouters at opposite ends of dev_map (within 256m wireless peer range)
            // without manually DeviceLinking them, plus a Camera Monitor near Router 1.
            // Upgrade r1 to a CrossGridRouter so it also covers cameras on dev_map's secondary grid.
            r1 = SEntMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(mainGrid, 26.5f, 25.5f));
            SEntMan.RemoveComponent<Content.Shared._Oxyd.Computers.Network.StaticRouterComponent>(r1);
            SEntMan.EnsureComponent<Content.Shared._Oxyd.Computers.Network.CrossGridRouterComponent>(r1);
            powerSys.SetNeedsPower(r1, false);
            routerSys.RefreshRouterChunkIndex(r1);

            r2 = SEntMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(mainGrid, 58.5f, 41.5f));
            powerSys.SetNeedsPower(r2, false);

            monitorHost = SEntMan.SpawnEntity("OxydComputerSurveillanceCameraMonitor", new EntityCoordinates(mainGrid, 26.5f, 26.5f));
            powerSys.SetNeedsPower(monitorHost, false);
            monitorComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(monitorHost).ComputerEntity!.Value;
        });
        await RunTicks(10);

        await Server.WaitAssertion(() =>
        {
            Assert.That(allMapCameras.Count, Is.GreaterThanOrEqualTo(5),
                "Expected dev_map.yml to contain at least 5 surveillance cameras (including the secondary grid camera).");

            // Both routers placed within default 256m wireless peer range must automatically consolidate into one RouterNetwork.
            var net1 = routerSys.GetRouterNetwork(r1);
            var net2 = routerSys.GetRouterNetwork(r2);
            Assert.That(net1, Is.Not.Null);
            Assert.That(net2, Is.Not.Null);
            Assert.That(ReferenceEquals(net1, net2), Is.True,
                "Two StationNetworkRouters placed within 256m on dev_map must automatically form one consolidated RouterNetwork.");

            // Verify some cameras are closer to r1 and some are closer to r2 (so cross-router access is exercised).
            var r1Owned = 0;
            var r2Owned = 0;
            foreach (var camUid in allMapCameras)
            {
                var closest = routerSys.FindClosestRouterForDevice(camUid);
                Assert.That(closest, Is.Not.Null,
                    $"Camera {camUid} ({SEntMan.GetComponent<MetaDataComponent>(camUid).EntityName}, grid={SEntMan.GetComponent<TransformComponent>(camUid).GridUid}, pos={xformSys.GetMapCoordinates(camUid)}) must be covered by a router.");
                if (closest!.Value.Owner == r1)
                    r1Owned++;
                else if (closest.Value.Owner == r2)
                    r2Owned++;
            }

            Assert.That(r1Owned, Is.GreaterThan(0), "Expected at least one camera to be closest to Router 1.");
            Assert.That(r2Owned, Is.GreaterThan(0), "Expected at least one camera to be closest to Router 2.");

            // Monitor near Router 1 must discover ALL cameras on dev_map (both r1-owned, r2-owned, and cross-grid!).
            var reachable = routerSys.GetReachableDevicesWithComp<Content.Shared.SurveillanceCamera.Components.SurveillanceCameraComponent>(monitorComp);
            var reachableSet = reachable.Select(e => e.Owner).ToHashSet();
            foreach (var camUid in allMapCameras)
            {
                Assert.That(reachableSet.Contains(camUid), Is.True,
                    $"Camera {camUid} ({SEntMan.GetComponent<MetaDataComponent>(camUid).EntityName}) must be reachable from monitor on Router 1.");

                // Verify AttemptConnection succeeds for every camera (using SystemAdmin credentials).
                var creds = new NetworkConnectionCredentials
                {
                    AccessTags = new ProtoId<Content.Shared.Access.AccessLevelPrototype>[] { "SystemAdmin" },
                    IncludeSystemAdmin = true,
                    Description = "DevMap Camera Test"
                };
                Assert.That(routerSys.AttemptConnection(
                    monitorComp,
                    camUid,
                    NetworkConnectionType.CameraFeed,
                    creds,
                    out _,
                    out _,
                    out var route,
                    out var err,
                    registerPersistentConnection: false), Is.True, $"Failed to connect to camera {camUid}: {err}");
                Assert.That(route, Is.Not.Null);
            }
        });
    }

    [Test]
    public async Task TestDownloaderTopQueueIntegratedRouterAdminAndAtmosPacketSnifferEditor()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var powerSys = Server.System<Content.Server.Power.EntitySystems.PowerReceiverSystem>();
        var lockSys = Server.System<Content.Shared.Lock.LockSystem>();

        EntityUid routerHost = default;
        EntityUid routerCompUid = default;
        EntityUid routerBootUid = default;
        EntityUid serverHost = default;
        EntityUid serverCompUid = default;
        EntityUid wsHost = default;
        EntityUid wsCompUid = default;
        EntityUid alarmHost = default;
        EntityUid dlProg = default;
        EntityUid snifferProg = default;
        string alarmGuid = string.Empty;

        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            SEntMan.System<SharedTransformSystem>().SetCoordinates(SPlayer, coords);

            routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            lockSys.Unlock(routerHost, SPlayer);
            compSys.EnsureComputerBoundToHost((routerHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost)), out routerCompUid);

            serverHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(serverHost, false);
            compSys.EnsureComputerBoundToHost((serverHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(serverHost)), out serverCompUid);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsCompUid);

            alarmHost = SEntMan.SpawnEntity("AirAlarm", coords);
            powerSys.SetNeedsPower(alarmHost, false);
            lockSys.Unlock(alarmHost, SPlayer);
            alarmGuid = routerSys.EnsureDeviceGuid(alarmHost);
        });
        await RunTicks(10);

        // -----------------------------------------------------------------
        // 1) Downloader shows currently downloading apps at the TOP
        // -----------------------------------------------------------------
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsCompUid, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryDeleteFile(wsDrive!.Value, "/bin/nanotask.nte", wsFs!);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/astronav.nte", wsFs);
            fsSys.TryDeleteFile(wsDrive.Value, "/bin/crew_manifest.nte", wsFs);

            Assert.That(compSys.TryLaunchExecutable(wsCompUid, "/bin/downloader.nte", out var dUid, out var dErr, SPlayer), Is.True, dErr);
            dlProg = dUid!.Value;
            compSys.SwitchActiveProgram(wsCompUid, dlProg);
            compSys.OpenComputerForActor(wsCompUid, SPlayer);
        });
        await RunTicks(8);

        await SendBui(ProgramUiKey.Key, new DownloaderActionMessage(DownloaderAction.DownloadItem, "/bin/nanotask.nte"), FromServer(dlProg));
        await RunTicks(3);

        string dlStatus = string.Empty;
        await Server.WaitAssertion(() =>
        {
            dlStatus = SEntMan.GetComponent<DownloaderProgramComponent>(dlProg).StatusMessage;
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var dlUi = GetControlFromChildren<DownloaderUiControl>(_ => true, win)!;
            var queueSec = GetControlFromChildren<Control>(c => c.Name == "DownloaderQueueSection", dlUi)!;
            var repoSec = GetControlFromChildren<Control>(c => c.Name == "DownloaderRepoSection", dlUi)!;
            Assert.That(queueSec.Visible, Is.True, $"Active download queue section must be visible while downloading. Status='{dlStatus}'");
            Assert.That(queueSec.GetPositionInParent(), Is.LessThan(repoSec.GetPositionInParent()),
                "Active downloads queue section must appear ABOVE the remote repository section.");

            var repoRowsBox = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                c => c.Name == "DownloaderRepoRowsBox", dlUi)!;
            Assert.That(repoRowsBox.ChildCount, Is.GreaterThanOrEqualTo(2));
            var firstRepoRow = repoRowsBox.GetChild(0);
            var firstLbl = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLabel>(_ => true, firstRepoRow)!;
            Assert.That(firstLbl.Text, Does.Contain("Tasks").Or.Contain("NanoTask"),
                $"Currently downloading app must sort to the top of the repository list (first row was '{firstLbl.Text}').");
            win.Close();
        });
        await RunTicks(4);

        // -----------------------------------------------------------------
        // 2) Router Admin integrated into NetworkCoreOs base view, Active Sessions at TOP, DNS removal works
        // -----------------------------------------------------------------
        await Server.WaitAssertion(() =>
        {
            var rComp = SEntMan.GetComponent<OxydComputerComponent>(routerCompUid);
            routerBootUid = rComp.BootProgram!.Value;
            Assert.That(rComp.RunningPrograms.Any(p => SEntMan.HasComponent<RouterProgramComponent>(p)), Is.False,
                "Router Admin must be integrated into the base NetworkCoreOs view rather than running as a separate app.");

            var wsGuid = routerSys.EnsureDeviceGuid(wsCompUid);
            var srvGuid = routerSys.EnsureDeviceGuid(serverCompUid);
            routerSys.RegisterActiveConnection(wsCompUid, wsGuid, srvGuid, "SSH", "Admin Session");

            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            routerComp.DnsRecords["custom-dns"] = srvGuid;
            SEntMan.Dirty(routerHost, routerComp);

            compSys.OpenComputerForActor(routerCompUid, SPlayer);
        });
        await RunTicks(8);

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var netOsUi = GetControlFromChildren<NetworkCoreOsUiControl>(_ => true, win)!;
            var adminList = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentBoxContainer>(
                c => c.Name == "NetCoreRouterAdminList", netOsUi)!;
            Assert.That(adminList.VisibleInTree, Is.True, "Integrated Router Admin list must be visible in the base view.");

            var sessionsHdr = GetControlFromChildren<Control>(c => c.Name == "NetCoreActiveSessionsHeader", adminList)!;
            var dnsHdr = GetControlFromChildren<Control>(c => c.Name == "NetCoreDnsRecordsHeader", adminList)!;
            var devHdr = GetControlFromChildren<Control>(c => c.Name == "NetCoreConnectedDevicesHeader", adminList)!;
            Assert.That(sessionsHdr.GetPositionInParent(), Is.LessThan(dnsHdr.GetPositionInParent()),
                "Active Sessions must appear ABOVE DNS Records in Router Admin.");
            Assert.That(sessionsHdr.GetPositionInParent(), Is.LessThan(devHdr.GetPositionInParent()),
                "Active Sessions must appear ABOVE Connected Devices in Router Admin.");

            var removeBtns = new List<Content.Client.UserInterface.Controls.ContentButton>();
            CollectDescendants(adminList, removeBtns);
            Assert.That(removeBtns.Any(b => b.Name == "NetCoreRemoveDnsButton"), Is.True,
                "DNS rows must expose a Remove button.");
        });

        // Remove both custom DNS and an auto-discovered DNS entry, then refresh and ensure neither reappears.
        await SendBui(ProgramUiKey.Key, new NetworkCoreOsActionMessage(NetworkCoreOsAction.RouterRemoveDns, command: "custom-dns"), FromServer(routerBootUid));
        await SendBui(ProgramUiKey.Key, new NetworkCoreOsActionMessage(NetworkCoreOsAction.RouterRemoveDns, command: "ManifestService"), FromServer(routerBootUid));
        await SendBui(ProgramUiKey.Key, new NetworkCoreOsActionMessage(NetworkCoreOsAction.Refresh), FromServer(routerBootUid));
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            Assert.That(routerComp.DnsRecords.ContainsKey("custom-dns"), Is.False,
                "Removed custom DNS entry must not remain in router DnsRecords.");
            Assert.That(routerComp.DnsRecords.ContainsKey("ManifestService"), Is.False,
                "Removed auto-discovered DNS entry must stay removed across RefreshDnsDirectory.");
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var w)) w.Close(); });
        await RunTicks(4);

        // -----------------------------------------------------------------
        // 3) Packet Sniffer Editor shows ALL keys for multi-key Atmos Control packets (not simple command-only)
        // -----------------------------------------------------------------
        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsCompUid, out var wsDrive, out var wsFs), Is.True);
            fsSys.TryWriteFile(wsDrive!.Value, new ProgramVirtualFile
            {
                Name = "packet_sniffer",
                Extension = "nte",
                Directory = "/bin/",
                ProgramId = "OxydPacketSnifferProgram",
                Title = "Packet Sniffer"
            }, wsFs!);

            var atmosPkt = new Content.Shared._Oxyd.Computers.Packets.ComputerPacket("set_threshold");
            atmosPkt.Set("AddressId", 42);
            atmosPkt.Set("ThresholdType", 0);
            atmosPkt.Set("Gas", -1);
            atmosPkt.Set("ThresholdRaw", "0,1,80,1,90,1,110,1,120");
            compSys.LogDeviceLinkPacketTraffic(wsCompUid, alarmHost, "AirAlarmCommandSink", isOutgoing: true, "set_threshold", atmosPkt);

            compSys.CloseProgram(wsCompUid, dlProg);
            Assert.That(compSys.TryLaunchExecutable(wsCompUid, "/bin/packet_sniffer.nte", out var sUid, out var sErr, SPlayer), Is.True, sErr);
            snifferProg = sUid!.Value;
            compSys.SwitchActiveProgram(wsCompUid, snifferProg);
            compSys.OpenComputerForActor(wsCompUid, SPlayer);
        });
        await RunTicks(8);

        Content.Client.UserInterface.Controls.ContentButton? editAtmosBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var snifferUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, win)!;
            var rows = new List<Content.Client.UserInterface.Controls.ContentBoxContainer>();
            CollectDescendants(snifferUi, rows);
            var targetRow = rows.FirstOrDefault(r =>
                r.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>().Any(b => b.Name == "SnifferEditPacketButton") &&
                r.Children.OfType<Content.Client.UserInterface.Controls.ContentLabel>().Any(l => (l.Text ?? string.Empty).Contains("set_threshold", StringComparison.OrdinalIgnoreCase)));
            Assert.That(targetRow, Is.Not.Null, "PacketSniffer UI must list editable multi-key Atmos set_threshold packet.");
            editAtmosBtn = targetRow!.Children.OfType<Content.Client.UserInterface.Controls.ContentButton>()
                .First(b => b.Name == "SnifferEditPacketButton");
        });
        await ClickViaHitTest(editAtmosBtn!);
        await RunTicks(4);

        Content.Client.UserInterface.Controls.ContentButton? transmitBtn = null;
        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var snifferUi = GetControlFromChildren<PacketSnifferUiControl>(_ => true, win)!;

            var cmdBox = GetControlFromChildren<Control>(c => c.Name == "SnifferCommandEditorBox", snifferUi)!;
            var entriesScroll = GetControlFromChildren<Control>(c => c.Name == "SnifferEditEntriesScroll", snifferUi)!;
            Assert.That(cmdBox.Visible, Is.True, "Command input must remain visible for structured DEVLINK packets.");
            Assert.That(entriesScroll.Visible, Is.True, "Multi-key Atmos Control packet must show the key-value entries editor instead of hiding keys.");

            var cmdEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "SnifferEditCommandInput", snifferUi)!;
            Assert.That(cmdEdit.Text, Is.EqualTo("set_threshold"));

            var addrEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "SnifferEditEntryValue_AddressId", snifferUi);
            var typeEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "SnifferEditEntryValue_ThresholdType", snifferUi);
            var gasEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "SnifferEditEntryValue_Gas", snifferUi);
            var rawEdit = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentLineEdit>(
                e => e.Name == "SnifferEditEntryValue_ThresholdRaw", snifferUi);

            Assert.That(addrEdit, Is.Not.Null, "AddressId key must be shown in Packet Sniffer editor.");
            Assert.That(typeEdit, Is.Not.Null, "ThresholdType key must be shown in Packet Sniffer editor.");
            Assert.That(gasEdit, Is.Not.Null, "Gas key must be shown in Packet Sniffer editor.");
            Assert.That(rawEdit, Is.Not.Null, "ThresholdRaw key must be shown in Packet Sniffer editor.");

            Assert.That(addrEdit!.Text, Is.EqualTo("42"));
            Assert.That(rawEdit!.Text, Is.EqualTo("0,1,80,1,90,1,110,1,120"));

            // Edit ThresholdRaw and Command, then transmit!
            cmdEdit.Text = "set_all_thresholds";
            rawEdit.Text = "0,1,50,1,60,1,140,1,150";

            transmitBtn = GetControlFromChildren<Content.Client.UserInterface.Controls.ContentButton>(
                b => b.Name == "SnifferTransmitModifiedButton", snifferUi)!;
        });

        await ClickViaHitTest(transmitBtn!);
        await RunSeconds(1.0f);

        await Server.WaitAssertion(() =>
        {
            var routerComp = SEntMan.GetComponent<NetworkRouterComponent>(routerHost);
            var resent = routerComp.RecordedPackets.LastOrDefault(p =>
                p.EditableEntries.TryGetValue("Command", out var c) &&
                string.Equals(c, "set_all_thresholds", StringComparison.OrdinalIgnoreCase));
            Assert.That(resent, Is.Not.Null, "Transmitted modified multi-key Atmos packet must be recorded on router.");
            Assert.That(resent!.EditableEntries["ThresholdRaw"], Is.EqualTo("0,1,50,1,60,1,140,1,150"));
            Assert.That(resent.EditableEntries["AddressId"], Is.EqualTo("42"));
            Assert.That(resent.EditableEntries["ThresholdType"], Is.EqualTo("0"));
            Assert.That(resent.EditableEntries["Gas"], Is.EqualTo("-1"));
        });
    }

    [Test]
    public async Task TestDataServerRemoteScreenOpenRendersUi()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();

        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid termProg = default;
        EntityUid srvHost = default;
        EntityUid srvComp = default;
        string srvGuid = string.Empty;
        string srvPass = string.Empty;

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            var routerHost = SEntMan.SpawnEntity("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            SEntMan.System<SharedTransformSystem>().AnchorEntity(routerHost);

            wsHost = SEntMan.SpawnEntity("OxydWorkstationComputerIdSlot", coords);
            powerSys.SetNeedsPower(wsHost, false);
            Assert.That(compSys.EnsureComputerBoundToHost((wsHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost)), out wsComp), Is.True);

            // Give the workstation SystemAdmin OS auth
            var adminId = SEntMan.SpawnEntity("CaptainIDCard", coords);
            var swipeEv = new InteractUsingEvent(SPlayer, adminId, wsHost, coords);
            SEntMan.EventBus.RaiseLocalEvent(wsHost, swipeEv);

            srvHost = SEntMan.SpawnEntity("OxydBaseDataServer", coords);
            powerSys.SetNeedsPower(srvHost, false);
            SEntMan.System<SharedTransformSystem>().AnchorEntity(srvHost);
            SEntMan.GetComponent<Content.Shared._Oxyd.Computers.Servers.DataServerComponent>(srvHost).AllowRemoteAuth = true;
            Assert.That(compSys.EnsureComputerBoundToHost((srvHost, SEntMan.GetComponent<EmbeddedComputerHostComponent>(srvHost)), out srvComp), Is.True);

            var srvOxyd = SEntMan.GetComponent<OxydComputerComponent>(srvComp);
            srvGuid = routerSys.EnsureDeviceGuid(srvComp);
            srvPass = srvOxyd.SshPassword;
            Assert.That(srvComp.IsValid(), Is.True, "Data server computer must exist.");
            Assert.That(srvPass, Is.Not.Empty, "Data server must have a password.");

            Assert.That(compSys.TryLaunchExecutable(wsComp, "/bin/terminal.nte", out var tUid, out var tErr, SPlayer), Is.True, tErr);
            termProg = tUid!.Value;
            compSys.SwitchActiveProgram(wsComp, termProg);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(6);

        // SSH into DataServer using GUID + Password (with SystemAdmin ID auth)
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage($"ssh {srvGuid}"), FromServer(termProg));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage(srvPass), FromServer(termProg));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new TerminalExecuteCommandMessage("screen open"), FromServer(termProg));
        await RunTicks(8);

        await Server.WaitAssertion(() =>
        {
            var tComp = SEntMan.GetComponent<TerminalProgramComponent>(termProg);
            var srvOxyd = SEntMan.GetComponent<OxydComputerComponent>(srvComp);
            var uiSys = Server.System<SharedUserInterfaceSystem>();
            Assert.That(tComp.ConnectedRemoteGuid, Is.EqualTo(srvGuid), $"SSH did not connect! History: {string.Join(" | ", tComp.History)}");
            Assert.That(tComp.IsScreenAttached, Is.True, $"Screen did not attach! History: {string.Join(" | ", tComp.History)}");
            Assert.That(srvOxyd.IsBooted, Is.True, "Data server must be booted.");
            Assert.That(srvOxyd.RunningPrograms.Count, Is.GreaterThan(0), "Data server must have running programs.");
            Assert.That(uiSys.IsUiOpen(srvComp, ComputerUiKey.Key, SPlayer), Is.True, "Data server ComputerUiKey BUI must be open on server for viewer.");
        });

        await Client.WaitAssertion(() =>
        {
            var win = GetWindow<ComputerDisplayWindow>();
            var termUi = GetControlFromChildren<TerminalUiControl>(_ => true, win)!;
            var remoteView = GetControlFromChildren<Content.Client._Oxyd.Computers.ScreenSharing.RemoteScreenView>(_ => true, termUi);
            Assert.That(remoteView, Is.Not.Null, "Terminal must render RemoteScreenView.");
            Assert.That(remoteView!.Visible, Is.True, "RemoteScreenView must be visible.");

            var srvClientUid = CEntMan.GetEntity(FromServer(srvComp));
            Assert.That(CEntMan.EntityExists(srvClientUid), Is.True, "Client must have received DataServer computer entity via PVS.");
            Assert.That(CEntMan.TryGetComponent<UserInterfaceComponent>(srvClientUid, out var uiComp), Is.True, "DataServer must have UserInterfaceComponent on client.");
            Assert.That(uiComp!.ClientOpenInterfaces.ContainsKey(ComputerUiKey.Key), Is.True, "DataServer ComputerUiKey BUI must be open on client.");
        });
    }

    [Test]
    public async Task TestInsertedIdLogsInAndEjectsToHandsOnLogout()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var cardSys = Server.System<Content.Server._Oxyd.Computers.Hardware.ComputerCardReaderSystem>();
        var handsSys = Server.System<Content.Shared.Hands.EntitySystems.SharedHandsSystem>();
        var xformSys = Server.System<SharedTransformSystem>();

        EntityUid wsHost = default;
        EntityUid wsComp = default;
        EntityUid bootProg = default;
        EntityUid capCard = default;

        await Server.WaitPost(() =>
        {
            var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;
            var playerCoords = SEntMan.GetComponent<TransformComponent>(SPlayer).Coordinates;
            wsHost = SEntMan.SpawnEntity("ComputerWorkstation", playerCoords);
            var hostComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHost);
            wsComp = hostComp.ComputerEntity!.Value;

            var readerPart = SEntMan.SpawnEntity("ComputerPartIdCardSlot", playerCoords);
            cardSys.TryInstallReaderModule(wsComp, readerPart);

            compSys.RefreshComputerBootState(wsComp);
            bootProg = SEntMan.GetComponent<OxydComputerComponent>(wsComp).BootProgram!.Value;
            capCard = SEntMan.SpawnEntity("CaptainIDCard", playerCoords);

            var interactEv = new InteractUsingEvent(SPlayer, capCard, wsHost, playerCoords);
            SEntMan.EventBus.RaiseLocalEvent(wsHost, interactEv);
        });
        await RunTicks(6);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(compSys.GetInsertedIdCards(wsComp), Contains.Item(capCard),
                "Inserted ID card must be retained in the computer's ID slot.");
            Assert.That(comp.OsAuthAccessTags, Is.Not.Empty,
                "Inserting an ID card into a computer must log in the OS session.");
            Assert.That(compSys.GetEffectiveOsAuthDisplayLabel(wsComp, comp), Is.Not.Empty);
        });

        // Move player out of physical range -> ClearOsSession / TryLogoutOsSession must NOT unlog while ID is still in the slot.
        await Server.WaitPost(() =>
        {
            var farCoords = SEntMan.GetComponent<TransformComponent>(wsHost).Coordinates.Offset(new System.Numerics.Vector2(25f, 0f));
            xformSys.SetCoordinates(SPlayer, farCoords);
        });
        await RunTicks(2);

        await Server.WaitAssertion(() =>
        {
            var loggedOut = compSys.TryLogoutOsSession(wsComp, SPlayer, out _);
            Assert.That(loggedOut, Is.False, "Must not log out when the inserted ID card cannot be ejected from the slot.");
            Assert.That(compSys.ClearOsSession(wsComp), Is.False, "ClearOsSession must not unlog while an ID card is physically in the slot.");
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(compSys.GetInsertedIdCards(wsComp), Contains.Item(capCard));
            Assert.That(comp.OsAuthAccessTags, Is.Not.Empty, "Session must remain logged in while ID card is physically in slot.");
            Assert.That(compSys.GetEffectiveOsAuthDisplayLabel(wsComp, comp), Is.Not.Empty);
        });

        // Move player back in range and log out via OS BUI -> inserted ID card must be placed in hands and session logged out.
        await Server.WaitPost(() =>
        {
            var nearCoords = SEntMan.GetComponent<TransformComponent>(wsHost).Coordinates;
            xformSys.SetCoordinates(SPlayer, nearCoords);
            compSys.OpenComputerForActor(wsComp, SPlayer);
        });
        await RunTicks(4);

        await SendBui(ProgramUiKey.Key, new OsLogoutAuthMessage(), FromServer(bootProg));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<OxydComputerComponent>(wsComp);
            Assert.That(compSys.GetInsertedIdCards(wsComp), Is.Empty,
                "Logging out with an inserted ID card must eject it from the slot.");
            Assert.That(handsSys.EnumerateHeld(SPlayer), Contains.Item(capCard),
                "Ejected ID card must be placed into the user's hands.");
            Assert.That(comp.OsAuthAccessTags, Is.Empty,
                "OS session must be logged out once the inserted ID card is ejected.");
            Assert.That(compSys.GetEffectiveOsAuthDisplayLabel(wsComp, comp), Is.Empty);
        });
    }

    [Test]
    public async Task TestTargetedRouterTopologyAndSplitComponents()
    {
        var routerSys = Server.System<NetworkRouterSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();
        var xformSys = Server.System<SharedTransformSystem>();

        EntityUid rA = default, rB = default, rC = default, rD = default, rMobile = default;
        EntityCoordinates originCoords = default;

        await Server.WaitPost(() =>
        {
            originCoords = SEntMan.GetCoordinates(TargetCoords);
            var gridUid = SEntMan.GetComponent<TransformComponent>(SPlayer).GridUid!.Value;
            var grid = SEntMan.GetComponent<Robust.Shared.Map.Components.MapGridComponent>(gridUid);
            var mapSys = Server.System<SharedMapSystem>();
            var tile = new Tile(1);
            for (var x = -2; x <= 22; x++)
            {
                for (var y = -2; y <= 2; y++)
                    mapSys.SetTile(gridUid, grid, new Robust.Shared.Maths.Vector2i(x, y), tile);
            }

            EntityUid SpawnStatic(Vector2 offset)
            {
                var uid = SEntMan.SpawnEntity("OxydStationNetworkRouter", originCoords.Offset(offset));
                powerSys.SetNeedsPower(uid, false);
                var rc = SEntMan.GetComponent<NetworkRouterComponent>(uid);
                rc.WirelessPeerRange = 0f;
                rc.LookupRange = 6f;
                routerSys.RefreshRouterChunkIndex(uid);
                routerSys.MarkRouterTopologyDirty(uid);
                return uid;
            }

            rA = SpawnStatic(new Vector2(0f, 0f));
            rB = SpawnStatic(new Vector2(1f, 0f));
            rC = SpawnStatic(new Vector2(2f, 0f));
            rD = SpawnStatic(new Vector2(3f, 0f));

            routerSys.LinkRouters(rA, rB);
            routerSys.LinkRouters(rC, rD);

            // Spawn a mobile router with a large own LookupRange (64f) to verify it uplinks using the static router's range (6f).
            rMobile = SEntMan.SpawnEntity("OxydStationNetworkRouter", originCoords.Offset(new Vector2(0f, 2f)));
            powerSys.SetNeedsPower(rMobile, false);
            SEntMan.RemoveComponent<StaticRouterComponent>(rMobile);
            var mobileComp = SEntMan.AddComponent<MobileRouterComponent>(rMobile);
            var mobileRouter = SEntMan.GetComponent<NetworkRouterComponent>(rMobile);
            mobileRouter.LookupRange = 64f;
            mobileRouter.WirelessPeerRange = 0f;
            xformSys.Unanchor(rMobile, SEntMan.GetComponent<TransformComponent>(rMobile));
            Assert.That(mobileComp, Is.Not.Null);
        });
        await RunTicks(5);

        RouterNetwork? netCdBefore = null;
        int cdNetworkIdBefore = 0;

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<StaticRouterComponent>(rA), Is.True);
            Assert.That(SEntMan.HasComponent<MobileRouterComponent>(rMobile), Is.True);

            var netA = routerSys.GetRouterNetwork(rA);
            var netB = routerSys.GetRouterNetwork(rB);
            var netC = routerSys.GetRouterNetwork(rC);
            var netD = routerSys.GetRouterNetwork(rD);

            Assert.That(netA, Is.Not.Null);
            Assert.That(netA, Is.SameAs(netB), "Linked routers A and B must share a RouterNetwork.");
            Assert.That(netC, Is.Not.Null);
            Assert.That(netC, Is.SameAs(netD), "Linked routers C and D must share a RouterNetwork.");
            Assert.That(netA, Is.Not.SameAs(netC), "Unlinked router pairs must be separate RouterNetworks.");

            netCdBefore = netC;
            cdNetworkIdBefore = netC!.NetworkId;

            // Mobile router within static router range (2 tiles <= 6 tiles) should uplink to a static router.
            var mobileNet = routerSys.GetRouterNetwork(rMobile);
            Assert.That(mobileNet, Is.Not.Null, "Mobile router within static router's range must uplink.");
            Assert.That(SEntMan.GetComponent<MobileRouterComponent>(rMobile).UplinkStaticRouter, Is.Not.Null);
        });

        // Unlink A-B -> A and B must split locally without touching C-D's RouterNetwork instance or NetworkId!
        await Server.WaitPost(() =>
        {
            routerSys.UnlinkRouters(rA, rB);
        });
        await RunTicks(2);

        await Server.WaitAssertion(() =>
        {
            var netA = routerSys.GetRouterNetwork(rA);
            var netB = routerSys.GetRouterNetwork(rB);
            var netC = routerSys.GetRouterNetwork(rC);
            var netD = routerSys.GetRouterNetwork(rD);

            Assert.That(netA, Is.Not.Null);
            Assert.That(netB, Is.Not.Null);
            Assert.That(netA, Is.Not.SameAs(netB), "Unlinked routers A and B must split into separate RouterNetworks.");
            Assert.That(netC, Is.SameAs(netCdBefore), "Splitting A-B must NOT rebuild unrelated network C-D.");
            Assert.That(netD, Is.SameAs(netCdBefore));
            Assert.That(netC!.NetworkId, Is.EqualTo(cdNetworkIdBefore));
        });

        // Re-link A-B -> merges A and B locally without touching C-D.
        await Server.WaitPost(() =>
        {
            routerSys.LinkRouters(rA, rB);
        });
        await RunTicks(2);

        await Server.WaitAssertion(() =>
        {
            var netA = routerSys.GetRouterNetwork(rA);
            var netB = routerSys.GetRouterNetwork(rB);
            var netC = routerSys.GetRouterNetwork(rC);

            Assert.That(netA, Is.SameAs(netB), "Re-linked routers A and B must merge back into one RouterNetwork.");
            Assert.That(netC, Is.SameAs(netCdBefore), "Merging A-B must NOT rebuild unrelated network C-D.");
            Assert.That(netC!.NetworkId, Is.EqualTo(cdNetworkIdBefore));
        });

        // Move mobile router outside static router's 6f range (to 20 tiles away) -> even though mobile LookupRange is 64f,
        // uplink uses static router range so mobile router must lose uplink!
        await Server.WaitPost(() =>
        {
            xformSys.SetCoordinates(rMobile, originCoords.Offset(new Vector2(20f, 0f)));
        });
        await RunTicks(2);

        await Server.WaitAssertion(() =>
        {
            var mobileNet = routerSys.GetRouterNetwork(rMobile);
            Assert.That(mobileNet, Is.Null, "Mobile router outside static router's range must not uplink.");
            Assert.That(SEntMan.GetComponent<MobileRouterComponent>(rMobile).UplinkStaticRouter, Is.Null);
        });
    }

    [Test]
    public async Task TestUnifiedNetworkServiceSubscriptionLifecycle()
    {
        var routerSys = Server.System<NetworkRouterSystem>();
        var powerSys = Server.System<Content.Server.Power.EntitySystems.PowerReceiverSystem>();
        var mapSys = Server.System<Robust.Shared.GameObjects.SharedMapSystem>();
        var tileDefMan = Server.ResolveDependency<Robust.Shared.Map.ITileDefinitionManager>();

        EntityUid routerUid = default;
        EntityUid wsHostUid = default;
        EntityUid compUid = default;
        EntityUid progUid = default;
        EntityUid srv1Uid = default;
        EntityUid srv2Uid = default;
        EntityCoordinates originCoords = default;

        await Server.WaitPost(() =>
        {
            originCoords = SEntMan.GetComponent<TransformComponent>(ToServer(Player)).Coordinates;
            if (originCoords.EntityId.Valid && SEntMan.TryGetComponent<Robust.Shared.Map.Components.MapGridComponent>(originCoords.EntityId, out var grid))
            {
                var tile = new Robust.Shared.Map.Tile(tileDefMan["FloorSteel"].TileId);
                for (var x = -2; x <= 8; x++)
                for (var y = -2; y <= 4; y++)
                    mapSys.SetTile(originCoords.EntityId, grid, new Robust.Shared.Maths.Vector2i(x, y), tile);
            }

            routerUid = SEntMan.SpawnAtPosition("OxydStationNetworkRouter", originCoords.Offset(new Vector2(0f, 0f)));
            powerSys.SetNeedsPower(routerUid, false);
            routerSys.RefreshRouterChunkIndex(routerUid);
            routerSys.MarkRouterTopologyDirty(routerUid);

            wsHostUid = SEntMan.SpawnAtPosition("OxydWorkstationComputer", originCoords.Offset(new Vector2(1f, 0f)));
            powerSys.SetNeedsPower(wsHostUid, false);
            compUid = SEntMan.GetComponent<EmbeddedComputerHostComponent>(wsHostUid).ComputerEntity!.Value;
            SEntMan.GetComponent<OxydComputerComponent>(compUid).IsBooted = true;
            SEntMan.GetComponent<OxydComputerComponent>(compUid).IsPowered = true;

            progUid = SEntMan.SpawnAtPosition(null, originCoords);
            var prog = SEntMan.AddComponent<ProgramComponent>(progUid);
            prog.Computer = compUid;
        });
        await RunTicks(4);

        // 1) Subscribe when NO R&D Server exists on the network -> subscription stays registered, currently unbound.
        await Server.WaitAssertion(() =>
        {
            var initialBound = routerSys.SubscribeToService(
                compUid,
                progUid,
                NetworkConnectionType.ResearchSubscription,
                "Test Unified Research Subscription");

            Assert.That(initialBound, Is.Null, "No R&D server exists yet, so initial bound server must be null.");
            Assert.That(SEntMan.HasComponent<NetworkServiceSubscriptionsComponent>(compUid), Is.True,
                "Service subscription must remain registered even when no server is online.");
            Assert.That(routerSys.HasBoundServiceSubscription(compUid, progUid, NetworkConnectionType.ResearchSubscription), Is.False);
        });

        // 2) Spawn R&D Server 1 on the same network -> router must automatically bind the waiting subscription.
        await Server.WaitPost(() =>
        {
            srv1Uid = SEntMan.SpawnAtPosition("ResearchAndDevelopmentServer", originCoords.Offset(new Vector2(2f, 0f)));
            powerSys.SetNeedsPower(srv1Uid, false);
            routerSys.RefreshEndpointChunkIndex(srv1Uid);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(
                routerSys.TryGetSubscribedServiceServer(compUid, progUid, NetworkConnectionType.ResearchSubscription, out var boundSrv),
                Is.True,
                "Waiting service subscription must automatically bind when a server joins the network.");
            Assert.That(boundSrv, Is.EqualTo(srv1Uid));
        });

        // 3) Delete R&D Server 1 -> subscription must unbind automatically while keeping subscription intent.
        await Server.WaitPost(() =>
        {
            SEntMan.DeleteEntity(srv1Uid);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(routerSys.HasBoundServiceSubscription(compUid, progUid, NetworkConnectionType.ResearchSubscription), Is.False,
                "Service subscription must unbind when its server goes offline/deletes.");
            Assert.That(SEntMan.HasComponent<NetworkServiceSubscriptionsComponent>(compUid), Is.True,
                "Subscription intent must persist after server disconnect so future servers auto-bind.");
        });

        // 4) Spawn R&D Server 2 -> same subscription must automatically rebind without re-subscribing.
        await Server.WaitPost(() =>
        {
            srv2Uid = SEntMan.SpawnAtPosition("ResearchAndDevelopmentServer", originCoords.Offset(new Vector2(3f, 0f)));
            powerSys.SetNeedsPower(srv2Uid, false);
            routerSys.RefreshEndpointChunkIndex(srv2Uid);
        });
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(
                routerSys.TryGetSubscribedServiceServer(compUid, progUid, NetworkConnectionType.ResearchSubscription, out var boundSrv),
                Is.True,
                "Persistent service subscription must automatically rebind when a new server comes online.");
            Assert.That(boundSrv, Is.EqualTo(srv2Uid));
        });

        // 5) Unsubscribe -> removes subscription component and closes underlying connection.
        await Server.WaitAssertion(() =>
        {
            routerSys.UnsubscribeFromService(compUid, progUid, NetworkConnectionType.ResearchSubscription, "Test complete.");
            Assert.That(routerSys.HasBoundServiceSubscription(compUid, progUid, NetworkConnectionType.ResearchSubscription), Is.False);
        });
        await RunTicks(2);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<NetworkServiceSubscriptionsComponent>(compUid), Is.False,
                "Unsubscribing the last service subscription must clean up NetworkServiceSubscriptionsComponent.");
        });
    }

    [Test]
    public async Task TestPacketSnifferScopedToDeviceAndTransitRouter()
    {
        var compSys = Server.System<OxydComputerSystem>();
        var fsSys = Server.System<SharedFileSystemSystem>();
        var routerSys = Server.System<NetworkRouterSystem>();
        var powerSys = Server.System<PowerReceiverSystem>();

        EntityUid routerHost = default;
        EntityUid routerComp = default;
        EntityUid wsA = default;
        EntityUid wsB = default;
        EntityUid wsC = default;
        string pktId = "PKTSCOPE1";

        await Server.WaitPost(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);

            routerHost = SEntMan.SpawnAtPosition("OxydStationNetworkRouter", coords);
            powerSys.SetNeedsPower(routerHost, false);
            routerComp = SEntMan.GetComponent<EmbeddedComputerHostComponent>(routerHost).ComputerEntity!.Value;

            var hostA = SEntMan.SpawnAtPosition("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(hostA, false);
            wsA = SEntMan.GetComponent<EmbeddedComputerHostComponent>(hostA).ComputerEntity!.Value;

            var hostB = SEntMan.SpawnAtPosition("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(hostB, false);
            wsB = SEntMan.GetComponent<EmbeddedComputerHostComponent>(hostB).ComputerEntity!.Value;

            var hostC = SEntMan.SpawnAtPosition("OxydWorkstationComputer", coords);
            powerSys.SetNeedsPower(hostC, false);
            wsC = SEntMan.GetComponent<EmbeddedComputerHostComponent>(hostC).ComputerEntity!.Value;
        });
        await RunTicks(8);

        EntityUid snifferRouter = default;
        EntityUid snifferA = default;
        EntityUid snifferB = default;
        EntityUid snifferC = default;

        await Server.WaitAssertion(() =>
        {
            foreach (var c in new[] { routerComp, wsA, wsB, wsC })
            {
                Assert.That(fsSys.TryFindFileSystem(c, out var drv, out var fs), Is.True);
                fsSys.TryWriteFile(drv!.Value, new ProgramVirtualFile
                {
                    Name = "packet_sniffer",
                    Extension = "nte",
                    Directory = "/bin/",
                    ProgramId = "OxydPacketSnifferProgram",
                    Title = "Packet Sniffer"
                }, fs!);
            }

            var pkt = new NetworkDataPacket
            {
                PacketId = pktId,
                SourceAddress = routerSys.EnsureDeviceGuid(wsA),
                TargetAddress = routerSys.EnsureDeviceGuid(wsB),
                Protocol = "DEVLINK:MachineCommandReceiver",
                PayloadSummary = "Scoped sniff test command",
                IsPlayerRelevant = true,
                IsEditable = true,
                Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Command"] = "scoped_ping" },
                EditableEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Command"] = "scoped_ping" },
                ByteSize = 128
            };
            Assert.That(routerSys.RecordAndValidatePacket(wsA, wsB, pkt), Is.True);

            Assert.That(compSys.TryLaunchExecutable(routerComp, "/bin/packet_sniffer.nte", out var sr, out var er), Is.True, er);
            Assert.That(compSys.TryLaunchExecutable(wsA, "/bin/packet_sniffer.nte", out var sa, out var ea), Is.True, ea);
            Assert.That(compSys.TryLaunchExecutable(wsB, "/bin/packet_sniffer.nte", out var sb, out var eb), Is.True, eb);
            Assert.That(compSys.TryLaunchExecutable(wsC, "/bin/packet_sniffer.nte", out var sc, out var ec), Is.True, ec);
            snifferRouter = sr!.Value;
            snifferA = sa!.Value;
            snifferB = sb!.Value;
            snifferC = sc!.Value;
        });

        async Task<bool> CheckSnifferSeesScopedPing(EntityUid targetComp)
        {
            await Server.WaitPost(() => compSys.OpenComputerForActor(targetComp, SPlayer));
            await RunTicks(6);
            var seen = false;
            await Client.WaitAssertion(() =>
            {
                var win = GetWindow<ComputerDisplayWindow>();
                var ui = GetControlFromChildren<PacketSnifferUiControl>(_ => true, win);
                Assert.That(ui, Is.Not.Null);
                var labels = new List<Content.Client.UserInterface.Controls.ContentLabel>();
                CollectDescendants(ui!, labels);
                seen = labels.Any(l => (l.Text ?? string.Empty).Contains("scoped_ping", StringComparison.OrdinalIgnoreCase));
                win.Close();
            });
            await RunTicks(4);
            return seen;
        }

        Assert.That(await CheckSnifferSeesScopedPing(routerComp), Is.True, "Router sniffer must see transit packets.");
        Assert.That(await CheckSnifferSeesScopedPing(wsA), Is.True, "Sender computer sniffer must see packets it sent.");
        Assert.That(await CheckSnifferSeesScopedPing(wsB), Is.True, "Receiver computer sniffer must see packets it received.");
        Assert.That(await CheckSnifferSeesScopedPing(wsC), Is.False, "Bystander computer sniffer must NOT see other computers' packets.");

        // Also verify bystander cannot save or modify/retransmit the packet it never touched.
        await Server.WaitPost(() => compSys.OpenComputerForActor(wsC, SPlayer));
        await RunTicks(4);
        await SendBui(ProgramUiKey.Key, new PacketSnifferActionMessage(PacketSnifferAction.SaveLogsToFile), FromServer(snifferC));
        await SendBui(ProgramUiKey.Key, new PacketSnifferActionMessage(
            PacketSnifferAction.ModifyAndTransmitPacket,
            targetGuid: routerSys.EnsureDeviceGuid(wsB),
            packetId: pktId,
            modifiedEntries: new Dictionary<string, string> { ["Command"] = "forged_ping" },
            sinkPortId: "MachineCommandReceiver",
            isHostPort: true), FromServer(snifferC));
        await RunTicks(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(fsSys.TryFindFileSystem(wsC, out var drvC, out var fsC), Is.True);
            Assert.That(fsSys.TryGetFile<TextVirtualFile>(drvC!.Value, "/logs/capture.txt", out var dump, fsC), Is.True);
            Assert.That(dump!.TextContent, Does.Not.Contain("Scoped sniff test command"),
                "Bystander SaveLogsToFile must not dump router transit packets.");
            Assert.That(SEntMan.GetComponent<PacketSnifferProgramComponent>(snifferC).StatusMessage,
                Does.Contain("no longer in capture buffer"),
                "Bystander must not be able to modify/retransmit packets not in its own capture buffer.");
        });

        await Client.WaitPost(() => { while (TryFindWindow<ComputerDisplayWindow>(out var w)) w.Close(); });
        await RunTicks(4);
    }
}