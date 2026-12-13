using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Events;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers;

public sealed partial class OxydComputerSystem
{
    [SubscribeLocalEvent]
    private void OnHostPacketReceived(Entity<EmbeddedComputerHostComponent> ent, ref SignalReceivedEvent<ComputerPacket> args)
    {
        if (ent.Comp.ComputerEntity is { } compUid)
            RelayDeviceLinkToPrograms(compUid, ent.Owner, args.Port, args.Trigger, null, args.Data, null);
    }

    [SubscribeLocalEvent]
    private void OnHostDeviceLinkPayloadReceived(Entity<EmbeddedComputerHostComponent> ent, ref SignalReceivedEvent<ComputerDeviceLinkPayload> args)
    {
        if (ent.Comp.ComputerEntity is { } compUid)
            RelayDeviceLinkToPrograms(compUid, ent.Owner, args.Port, args.Trigger, args.Data, null, null);
    }

    [SubscribeLocalEvent]
    private void OnHostBoolSignalReceived(Entity<EmbeddedComputerHostComponent> ent, ref SignalReceivedEvent args)
    {
        if (ent.Comp.ComputerEntity is { } compUid)
            RelayDeviceLinkToPrograms(compUid, ent.Owner, args.Port, args.Trigger, null, null, true);
    }

    [SubscribeLocalEvent]
    private void OnComputerPacketReceived(Entity<OxydComputerComponent> ent, ref SignalReceivedEvent<ComputerPacket> args)
    {
        RelayDeviceLinkToPrograms(ent.Owner, ent.Owner, args.Port, args.Trigger, null, args.Data, null);
    }

    [SubscribeLocalEvent]
    private void OnComputerDeviceLinkPayloadReceived(Entity<OxydComputerComponent> ent, ref SignalReceivedEvent<ComputerDeviceLinkPayload> args)
    {
        RelayDeviceLinkToPrograms(ent.Owner, ent.Owner, args.Port, args.Trigger, args.Data, null, null);
    }

    [SubscribeLocalEvent]
    private void OnComputerBoolSignalReceived(Entity<OxydComputerComponent> ent, ref SignalReceivedEvent args)
    {
        RelayDeviceLinkToPrograms(ent.Owner, ent.Owner, args.Port, args.Trigger, null, null, true);
    }

    /// <summary>
    /// Connects the computer entity to ALL source and sink ports on its represented host machine via DeviceLinkSystem.
    /// </summary>
    public void BindHostDeviceLinks(EntityUid hostUid, EntityUid compUid)
    {
        _deviceLink.EnsureSourcePort(compUid, PortComputerCommandSender);
        _deviceLink.EnsureSinkPort(compUid, PortComputerStatusReceiver);

        if (_sinkQuery.TryComp(compUid, out var compSink))
            _deviceLink.SetInvokeLimit((compUid, compSink), 64);

        var outLinks = new List<DeviceLink>();
        if (_sinkQuery.TryComp(hostUid, out var hostSinks))
        {
            _deviceLink.SetInvokeLimit((hostUid, hostSinks), 64);
            foreach (var sinkPort in hostSinks.Ports)
            {
                outLinks.Add(new DeviceLink(PortComputerCommandSender, sinkPort));
            }
        }
        if (outLinks.Count > 0)
            _deviceLink.SaveLinks(null, compUid, hostUid, outLinks);

        if (_sourceQuery.TryComp(hostUid, out var hostSources))
        {
            var hasDedicatedStatusSource = false;
            foreach (var srcPort in hostSources.Ports)
            {
                if (srcPort == "ApcStatusSource" ||
                    srcPort == "AirAlarmStatusSource" ||
                    srcPort == "PdaFlashlightStatusSource" ||
                    srcPort == "VendingMachineStatusSource" ||
                    srcPort == "ChemDispenserStatusSource" ||
                    srcPort == "ChemMasterStatusSource" ||
                    srcPort == "CryoPodStatusSource")
                {
                    hasDedicatedStatusSource = true;
                    break;
                }
            }

            var inLinks = new List<DeviceLink>();
            foreach (var srcPort in hostSources.Ports)
            {
                if (hasDedicatedStatusSource && srcPort == PortMachineStatusSender)
                    continue;

                inLinks.Add(new DeviceLink(srcPort, PortComputerStatusReceiver));
            }
            if (inLinks.Count > 0)
                _deviceLink.SaveLinks(null, hostUid, compUid, inLinks);
        }
    }

    /// <summary>
    /// Collects all DeviceLink source and sink ports from both the represented host machine
    /// and the encapsulated computer entity so programs have unified port visibility.
    /// </summary>
    public List<MirroredDevicePortInfo> GetMirroredPorts(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        var result = new List<MirroredDevicePortInfo>();
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return result;

        if (comp.HostMachine is { } hostUid && Exists(hostUid))
            CollectEntityPorts(hostUid, isHost: true, result);

        CollectEntityPorts(compUid, isHost: false, result);
        return result;
    }

    private void CollectEntityPorts(EntityUid ownerUid, bool isHost, List<MirroredDevicePortInfo> output)
    {
        var ownerName = MetaData(ownerUid).EntityName;
        var ownerNet = GetNetEntity(ownerUid);

        if (_sourceQuery.TryComp(ownerUid, out var srcComp))
        {
            foreach (var portId in _deviceLink.GetSourcePortIds((ownerUid, srcComp)))
            {
                var linked = new List<string>();
                foreach (var sinkEnt in _deviceLink.GetLinkedSinks((ownerUid, srcComp), portId))
                {
                    if (!Exists(sinkEnt))
                        continue;

                    foreach (var link in _deviceLink.GetLinks((ownerUid, srcComp), sinkEnt))
                    {
                        if (link.Source == portId)
                            linked.Add($"{MetaData(sinkEnt).EntityName}:{link.Sink}");
                    }
                }

                var portName = _proto.TryIndex<SourcePortPrototype>(portId, out var p) ? Loc.GetString(p.Name) : portId.Id;
                output.Add(new MirroredDevicePortInfo(ownerNet, ownerName, portId.Id, portName, isSource: true, isHostPort: isHost, linked));
            }
        }

        if (_sinkQuery.TryComp(ownerUid, out var sinkComp))
        {
            foreach (var portId in _deviceLink.GetSinkPortIds((ownerUid, sinkComp)))
            {
                var linked = new List<string>();
                foreach (var srcEnt in sinkComp.LinkedSources)
                {
                    if (Exists(srcEnt))
                        linked.Add(MetaData(srcEnt).EntityName);
                }

                var portName = _proto.TryIndex<SinkPortPrototype>(portId, out var p) ? Loc.GetString(p.Name) : portId.Id;
                output.Add(new MirroredDevicePortInfo(ownerNet, ownerName, portId.Id, portName, isSource: false, isHostPort: isHost, linked));
            }
        }
    }

    /// <summary>
    /// Invokes a mirrored DeviceLink port strictly through DeviceLink connectivity.
    /// </summary>
    public bool TryInvokeDeviceLinkPort(
        EntityUid compUid,
        string portId,
        bool isHostPort,
        string command,
        string argument,
        out string error,
        EntityUid? actor = null,
        ComputerPacket? packet = null,
        OxydComputerComponent? comp = null)
    {
        error = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
        {
            error = "Invalid computer entity.";
            return false;
        }

        if (!comp.AllowDeviceLink || comp.DeviceLinkWireCut)
        {
            error = "DeviceLink bus disabled or wire severed.";
            return false;
        }

        if (comp.LockedDeviceLinkPorts.Contains(portId))
        {
            error = $"Port '{portId}' is locked by motherboard security.";
            return false;
        }

        var srcPortProto = new ProtoId<SourcePortPrototype>(portId);
        var sinkPortProto = new ProtoId<SinkPortPrototype>(portId);
        var senderGuid = _guid.GetGuid(compUid);
        var payload = new ComputerDeviceLinkPayload(command, argument, senderGuid);

        if (isHostPort)
        {
            if (comp.HostMachine is not { } hostUid || !Exists(hostUid))
            {
                error = "Computer has no represented host device.";
                return false;
            }

            // If target port is a source port on the host, invoke external DeviceLink subscribers on that source port.
            if (_sourceQuery.TryComp(hostUid, out var hostSrc) && _deviceLink.GetSourcePorts((hostUid, hostSrc)).Contains(srcPortProto))
            {
                if (packet != null)
                {
                    _deviceLink.InvokeDirect(hostUid, srcPortProto, packet);
                    LogDeviceLinkPacketTraffic(compUid, hostUid, portId, isOutgoing: true, packet.PacketType, packet, null);
                }
                else
                {
                    _deviceLink.InvokeDirect(hostUid, srcPortProto, payload);
                    if (string.IsNullOrEmpty(command))
                        _deviceLink.SendSignal(hostUid, srcPortProto, true);
                    LogDeviceLinkPacketTraffic(compUid, hostUid, portId, isOutgoing: true, command, null, payload);
                }
                return true;
            }

            // Verify there is an active DeviceLink connection from ComputerCommandSender -> host sink port!
            if (_sinkQuery.TryComp(hostUid, out var hostSink) && Array.Exists(_deviceLink.GetSinkPortIds((hostUid, hostSink)), p => p == sinkPortProto))
            {
                if (!_sourceQuery.TryComp(compUid, out var compSrc) ||
                    !_deviceLink.GetLinks((compUid, compSrc), hostUid).Any(pair => pair.Source == PortComputerCommandSender && pair.Sink == sinkPortProto))
                {
                    error = $"Computer is not DeviceLinked to host sink port '{portId}'.";
                    return false;
                }

                if (packet != null)
                {
                    if (actor != null)
                        packet.SetReference("Actor", actor.Value);
                    LogDeviceLinkPacketTraffic(compUid, hostUid, portId, isOutgoing: true, packet.PacketType, packet, null);
                    _deviceLink.InvokeDirect(compUid, hostUid, sinkPortProto, packet);
                }
                else
                {
                    LogDeviceLinkPacketTraffic(compUid, hostUid, portId, isOutgoing: true, command, null, payload);
                    _deviceLink.InvokeDirect(compUid, hostUid, sinkPortProto, payload);
                }
                return true;
            }

            error = $"Host device does not expose port '{portId}'.";
            return false;
        }

        // Port on the computer entity itself.
        if (_sourceQuery.TryComp(compUid, out var ownSrc) && _deviceLink.GetSourcePorts((compUid, ownSrc)).Contains(srcPortProto))
        {
            if (packet != null)
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, packet.PacketType, packet, null);
                _deviceLink.InvokePort((compUid, ownSrc), srcPortProto, ref packet);
            }
            else if (!string.IsNullOrEmpty(command))
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, command, null, payload);
                _deviceLink.InvokePort((compUid, ownSrc), srcPortProto, ref payload);
            }
            else
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, "signal", null, payload);
                _deviceLink.SendSignal((compUid, ownSrc), srcPortProto, true);
            }

            return true;
        }

        if (_sinkQuery.TryComp(compUid, out var ownSink) && Array.Exists(_deviceLink.GetSinkPortIds((compUid, ownSink)), p => p == sinkPortProto))
        {
            if (packet != null)
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, packet.PacketType, packet, null);
                var sigPkt = new SignalReceivedEvent<ComputerPacket>(sinkPortProto, packet, actor);
                RaiseLocalEvent(compUid, ref sigPkt);
            }
            else
            {
                LogDeviceLinkPacketTraffic(compUid, compUid, portId, isOutgoing: true, command, null, payload);
                var sigPayload = new SignalReceivedEvent<ComputerDeviceLinkPayload>(sinkPortProto, payload, actor);
                RaiseLocalEvent(compUid, ref sigPayload);
            }

            return true;
        }

        error = $"Computer does not expose port '{portId}'.";
        return false;
    }

    public bool SendPacketToHost(
        EntityUid compUid,
        string hostSinkPortId,
        ComputerPacket packet,
        EntityUid? actor = null)
    {
        return TryInvokeDeviceLinkPort(
            compUid,
            hostSinkPortId,
            isHostPort: true,
            command: packet.PacketType,
            argument: string.Empty,
            out _,
            actor: actor,
            packet: packet);
    }

    public void LogDeviceLinkPacketTraffic(
        EntityUid sourceCompUid,
        EntityUid targetUid,
        string portId,
        bool isOutgoing,
        string command,
        ComputerPacket? packet = null,
        ComputerDeviceLinkPayload? payload = null)
    {
        if (!Exists(sourceCompUid))
            return;

        var effectiveCmd = !string.IsNullOrWhiteSpace(packet?.PacketType)
            ? packet.PacketType
            : !string.IsNullOrWhiteSpace(command)
                ? command
                : "signal";

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SinkPort"] = portId,
            ["Command"] = effectiveCmd
        };
        var editableEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var argDisplayParts = new List<string>();

        if (packet != null)
        {
            foreach (var (k, v) in packet.Data)
            {
                if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                    continue;

                var strVal = ComputerRateLimitSystem.Clamp(v?.ToString() ?? string.Empty, 2048);
                if (string.IsNullOrEmpty(strVal) && k.Equals("Argument", StringComparison.OrdinalIgnoreCase))
                    continue;

                var safeKey = ComputerRateLimitSystem.Clamp(k, 64);
                parameters[safeKey] = strVal;
                editableEntries[safeKey] = strVal;

                var clipped = strVal.Length > 72 ? $"{strVal[..69]}..." : strVal;
                argDisplayParts.Add($"{safeKey}={clipped}");
            }
        }
        else if (payload != null && !string.IsNullOrWhiteSpace(payload.Argument))
        {
            var safeArg = ComputerRateLimitSystem.Clamp(payload.Argument, 256);
            parameters["Argument"] = safeArg;
            editableEntries["Argument"] = safeArg;
            var clippedArg = safeArg.Length > 72 ? $"{safeArg[..69]}..." : safeArg;
            argDisplayParts.Add($"Argument={clippedArg}");
        }

        var isStatusPolling =
            effectiveCmd.Equals("status", StringComparison.OrdinalIgnoreCase) ||
            effectiveCmd.Equals("status_request", StringComparison.OrdinalIgnoreCase) ||
            effectiveCmd.EndsWith("Status", StringComparison.OrdinalIgnoreCase);

        if (isOutgoing && !isStatusPolling)
            editableEntries["Command"] = effectiveCmd;

        var argsText = argDisplayParts.Count > 0 ? $" [{string.Join(", ", argDisplayParts)}]" : string.Empty;
        var summary = ComputerRateLimitSystem.Clamp(
            isOutgoing
                ? $"Sends '{effectiveCmd}' -> {portId}{argsText}"
                : $"Packet received on {portId} ({effectiveCmd}){argsText}",
            512);

        // Persist packet traffic in the computer's /sys/system.log so players can inspect device packet flow.
        if (_fileSystem.TryFindFileSystem(sourceCompUid, out var driveUid, out var fs) && driveUid != null)
        {
            if (!isStatusPolling)
            {
                var tag = isOutgoing ? "PKT-OUT" : "PKT-IN";
                _fileSystem.LogSystemActivity(driveUid.Value, tag, summary, comp: fs);
            }
        }

        var compGuid = _guid.GetGuid(sourceCompUid);
        var targetGuid = Exists(targetUid) ? _guid.GetGuid(targetUid) : "HOST";
        var rawKv = string.Join(";", parameters.Select(kv => $"{kv.Key}={kv.Value}"));

        var netPkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = isOutgoing ? compGuid : targetGuid,
            TargetAddress = isOutgoing ? targetGuid : compGuid,
            Protocol = isOutgoing ? $"DEVLINK:{portId}" : $"DEVLINK-RX:{portId}",
            PayloadSummary = summary,
            RawPayload = rawKv,
            ByteSize = Math.Max(64, summary.Length * 2 + 32),
            Timestamp = _timing.CurTime,
            IsPlayerRelevant = !isStatusPolling,
            IsEditable = isOutgoing && !isStatusPolling,
            Parameters = parameters,
            EditableEntries = editableEntries
        };

        _bandwidth.StorePacket(sourceCompUid, netPkt);

        if (_computerQuery.TryComp(sourceCompUid, out var comp) &&
            _statsQuery.TryComp(sourceCompUid, out var stats) &&
            stats.HasNetworkCard &&
            !comp.NetworkWireCut &&
            comp.IsPowered)
        {
            _bandwidth.LogPacketToRouters(netPkt, senderUid: sourceCompUid);
        }
    }

    private void RelayDeviceLinkToPrograms(
        EntityUid compUid,
        EntityUid sourceEntity,
        string port,
        EntityUid? trigger,
        ComputerDeviceLinkPayload? payload,
        ComputerPacket? packet,
        bool? boolSignal)
    {
        if (!_computerQuery.TryComp(compUid, out var comp) || !comp.IsBooted)
            return;

        if (!comp.AllowDeviceLink || comp.DeviceLinkWireCut)
            return;

        if (packet != null || payload != null)
        {
            var sender = trigger is { Valid: true } trig ? trig : sourceEntity;
            LogDeviceLinkPacketTraffic(compUid, sender, port, isOutgoing: false, packet?.PacketType ?? payload?.Command ?? "signal", packet, payload);
        }

        if (packet != null)
            RaiseLocalEvent(new ComputerSinkPacketReceivedEvent(compUid, sourceEntity, port, packet));

        var ev = new ProgramDeviceLinkReceivedEvent(compUid, sourceEntity, port, trigger, payload, packet, boolSignal);
        foreach (var progUid in comp.RunningPrograms.ToList())
        {
            if (Exists(progUid))
                RaiseLocalEvent(progUid, ref ev);
        }
    }

    public bool ExecuteComputerCommand(EntityUid compUid, string commandText, out string output, EntityUid? actor = null)
    {
        output = string.Empty;
        if (!_computerQuery.TryComp(compUid, out var comp))
            return false;

        var parts = commandText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        var cmd = parts[0].ToLowerInvariant();
        if (cmd is "ports" or "who-linked" or "devlink" or "port")
        {
            if (parts.Length == 1 || cmd == "ports" || (parts.Length > 1 && parts[1].ToLowerInvariant() is "list" or "scan"))
            {
                var ports = GetMirroredPorts(compUid, comp);
                if (ports.Count == 0)
                {
                    output = "No DeviceLink ports exposed on computer or host device.";
                    return true;
                }

                var lines = new List<string> { $"DeviceLink Ports ({ports.Count}):" };
                foreach (var p in ports)
                {
                    var scope = p.IsHostPort ? "HOST" : "COMP";
                    var dir = p.IsSource ? "OUT" : "IN ";
                    var links = p.LinkedTargets.Count > 0 ? string.Join(", ", p.LinkedTargets) : "(unlinked)";
                    lines.Add($"  [{scope} {dir}] {p.PortId} - {p.PortName} -> {links}");
                }
                output = string.Join("\n", lines);
                return true;
            }

            var sub = parts[1].ToLowerInvariant();
            if (sub is "trigger" or "send" && parts.Length >= 3)
            {
                var portName = parts[2];
                var portCmd = parts.Length >= 4 ? parts[3] : string.Empty;
                var portArg = parts.Length >= 5 ? string.Join(" ", parts.Skip(4)) : string.Empty;

                var mirrored = GetMirroredPorts(compUid, comp);
                var match = mirrored.FirstOrDefault(p => p.PortId.Equals(portName, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                {
                    output = $"devlink: unknown port '{portName}'.";
                    return true;
                }

                var pkt = BuildCommandPacket(portCmd, portArg);
                if (TryInvokeDeviceLinkPort(compUid, match.PortId, match.IsHostPort, portCmd, portArg, out var err, actor, pkt))
                {
                    output = $"Invoked {(match.IsHostPort ? "host" : "computer")} port '{match.PortId}'.";
                }
                else
                {
                    output = $"devlink error: {err}";
                }
                return true;
            }

            if (sub == "rebind")
            {
                if (comp.HostMachine is { } hm && Exists(hm))
                {
                    BindHostDeviceLinks(hm, compUid);
                    output = "Rebound internal DeviceLink bridge between computer and host device.";
                }
                else
                {
                    output = "Computer has no host device to bind.";
                }
                return true;
            }

            output = "Usage: devlink [list | trigger <port> | send <port> <cmd> [arg] | rebind]";
            return true;
        }

        if (cmd is "apc" or "atmos" or "lathe" or "cryo" or "clone")
        {
            var sinkPort = cmd switch
            {
                "apc" => ComputerDevicePorts.ApcCommandSink,
                "atmos" => ComputerDevicePorts.AirAlarmCommandSink,
                "cryo" => ComputerDevicePorts.CryoPodCommandSink,
                "clone" => ComputerDevicePorts.MachineCommandReceiver,
                _ => ComputerDevicePorts.AutolatheCommandSink
            };
            var action = parts.Length > 1 ? parts[1] : "status";
            var arg = parts.Length > 2 ? string.Join(" ", parts.Skip(2)) : string.Empty;

            var pkt = BuildCommandPacket(action, arg);
            if (TryInvokeDeviceLinkPort(compUid, sinkPort, isHostPort: true, action, arg, out var err, actor, pkt))
                output = $"Dispatched DeviceLink '{action}' -> {sinkPort}.";
            else
                output = $"DeviceLink error ({sinkPort}): {err}";
            return true;
        }

        var ev = new ExecuteComputerCommandEvent(compUid, commandText);
        RaiseLocalEvent(compUid, ref ev);
        if (ev.Handled)
        {
            output = ev.Output;
            return true;
        }

        return false;
    }

    private static ComputerPacket? BuildCommandPacket(string command, string rawArg)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var pkt = new ComputerPacket(command);
        if (string.IsNullOrWhiteSpace(rawArg))
            return pkt;

        var positional = new List<string>();
        var tokens = rawArg.Split(new[] { ' ', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var tok in tokens)
        {
            var eqIdx = tok.IndexOf('=');
            if (eqIdx > 0)
            {
                var k = tok[..eqIdx].Trim();
                var v = tok[(eqIdx + 1)..].Trim();
                if (!string.IsNullOrEmpty(k))
                    pkt.Set(k, v);
            }
            else
            {
                positional.Add(tok);
            }
        }

        if (positional.Count > 0)
            pkt.Set("Argument", string.Join(" ", positional));

        return pkt;
    }
}
