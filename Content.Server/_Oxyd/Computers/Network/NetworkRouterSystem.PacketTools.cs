using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.DeviceLinking;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Network;

public sealed partial class NetworkRouterSystem
{
    private void HandleSnifferSelectTarget(EntityUid compUid, PacketSnifferProgramComponent snifferComp, string rawTarget)
    {
        var trimmed = ComputerRateLimitSystem.Clamp((rawTarget ?? string.Empty).Trim(), 64);
        var localGuid = EnsureDeviceGuid(compUid);

        if (string.IsNullOrEmpty(trimmed))
        {
            snifferComp.SelectedTargetGuid = string.Empty;
            snifferComp.SelectedTargetName = string.Empty;
            snifferComp.StatusMessage = "Target cleared — enter a target device GUID to inspect its ports.";
            return;
        }

        var isLocalAlias = trimmed.Equals("local", StringComparison.OrdinalIgnoreCase) ||
                           trimmed.Equals("self", StringComparison.OrdinalIgnoreCase) ||
                           trimmed.Equals(localGuid, StringComparison.OrdinalIgnoreCase);

        if (isLocalAlias)
        {
            var localName = _computerQuery.TryComp(compUid, out var localOxyd) &&
                            localOxyd.HostMachine is { Valid: true } hm && Exists(hm)
                ? MetaData(hm).EntityName
                : MetaData(compUid).EntityName;
            var portCount = _computer.GetMirroredPorts(compUid).Count(p => !p.IsSource);
            snifferComp.SelectedTargetGuid = localGuid;
            snifferComp.SelectedTargetName = localName;
            snifferComp.StatusMessage = $"Target [{localGuid}] ({localName}, LOCAL): {portCount} sink port(s) available.";
            return;
        }

        if (!HasActiveNetworkCard(compUid))
        {
            snifferComp.SelectedTargetGuid = string.Empty;
            snifferComp.SelectedTargetName = string.Empty;
            snifferComp.StatusMessage = "Cannot query remote target: no active network card installed.";
            return;
        }

        var resolvedLookup = ResolveDns(compUid, trimmed) ?? trimmed.ToUpperInvariant();
        if (!TryFindDeviceByGuid(resolvedLookup, out var targetCompUid))
        {
            snifferComp.SelectedTargetGuid = string.Empty;
            snifferComp.SelectedTargetName = string.Empty;
            snifferComp.StatusMessage = $"Target device [{resolvedLookup}] not found on network.";
            return;
        }

        if (targetCompUid != compUid && !AreEndpointsConnected(compUid, targetCompUid, out _, out var connErr))
        {
            snifferComp.SelectedTargetGuid = string.Empty;
            snifferComp.SelectedTargetName = string.Empty;
            snifferComp.StatusMessage = $"Target device [{resolvedLookup}] unreachable: {connErr}";
            return;
        }

        var resolvedGuid = EnsureDeviceGuid(targetCompUid);
        var targetName = _computerQuery.TryComp(targetCompUid, out var tOxyd) &&
                         tOxyd.HostMachine is { Valid: true } thm && Exists(thm)
            ? MetaData(thm).EntityName
            : MetaData(targetCompUid).EntityName;
        var portsCount = _computer.GetMirroredPorts(targetCompUid).Count(p => !p.IsSource);

        snifferComp.SelectedTargetGuid = resolvedGuid;
        snifferComp.SelectedTargetName = targetName;
        snifferComp.StatusMessage = $"Target [{resolvedGuid}] ({targetName}): {portsCount} sink port(s) available.";
    }

    private void HandleEmitPacketToSink(EntityUid progUid, EntityUid compUid, PacketSnifferProgramComponent snifferComp, PacketSnifferActionMessage msg)
    {
        if (!TryResolveSinkDeliveryTarget(
                compUid,
                msg.TargetGuid,
                msg.SinkPortId,
                msg.IsHostPort,
                out var destCompUid,
                out var sinkOwnerUid,
                out var sinkPortProto,
                out var destGuid,
                out var isLocal,
                out var resolveErr))
        {
            snifferComp.StatusMessage = $"Cannot send packet to sink port: {resolveErr}";
            return;
        }

        var localGuid = EnsureDeviceGuid(compUid);
        var srcGuid = localGuid;

        var rawProtocol = string.IsNullOrWhiteSpace(msg.Protocol) ? string.Empty : msg.Protocol.Trim();
        var payload = (msg.Payload ?? string.Empty).Trim();
        if (payload.Length > MaxSnifferPayloadChars)
            payload = payload[..MaxSnifferPayloadChars];

        var parsedEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positionalArgs = new List<string>();
        var command = rawProtocol;

        var usePayloadAsCommand = string.IsNullOrEmpty(command) ||
                                  command.Equals("TCP/RAW", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(payload))
        {
            var tokens = payload.Split(new[] { ' ', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < tokens.Length; i++)
            {
                var tok = tokens[i];
                var eqIdx = tok.IndexOf('=');
                if (eqIdx > 0)
                {
                    var k = tok[..eqIdx].Trim();
                    var v = tok[(eqIdx + 1)..].Trim();
                    if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (usePayloadAsCommand && string.IsNullOrEmpty(command) &&
                        (k.Equals("cmd", StringComparison.OrdinalIgnoreCase) || k.Equals("command", StringComparison.OrdinalIgnoreCase)))
                    {
                        command = v;
                    }
                    else if (!string.IsNullOrEmpty(k))
                    {
                        parsedEntries[k] = v;
                    }
                }
                else if (usePayloadAsCommand && (string.IsNullOrEmpty(command) || command.Equals("TCP/RAW", StringComparison.OrdinalIgnoreCase)))
                {
                    command = tok;
                }
                else
                {
                    positionalArgs.Add(tok);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(command))
            command = "status";
        if (command.Length > 48)
            command = command[..48];

        // Prevent raw EmitPacket from forging internal VFS-overwrite packets (must go through editable capture flow).
        if (command.Equals("vfs_packet_write", StringComparison.OrdinalIgnoreCase))
        {
            snifferComp.StatusMessage = "Blocked: raw 'vfs_packet_write' packets cannot be forged directly; modify a captured editable packet instead.";
            return;
        }

        var positionalArg = positionalArgs.Count > 0 ? string.Join(" ", positionalArgs) : string.Empty;
        var compPkt = new ComputerPacket(command);
        if (!string.IsNullOrEmpty(positionalArg))
            compPkt.Set("Argument", positionalArg);

        foreach (var (k, v) in parsedEntries)
            compPkt.Set(k, v);

        if (msg.ModifiedEntries is { Count: > 0 } entries)
        {
            foreach (var (k, v) in entries.Take(MaxSnifferEntryCount))
            {
                if (string.IsNullOrWhiteSpace(k) || k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                    continue;
                var safeK = k.Length > 128 ? k[..128] : k;
                var safeV = (v ?? string.Empty).Length > 2048 ? v![..2048] : (v ?? string.Empty);
                compPkt.Set(safeK, safeV);
            }
        }

        var editableEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var argDisplay = new List<string>();
        foreach (var (k, v) in compPkt.Data)
        {
            if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                continue;
            editableEntries[k] = v;
            argDisplay.Add($"{k}={v}");
        }

        var argsSuffix = argDisplay.Count > 0 ? $" [{string.Join(", ", argDisplay)}]" : string.Empty;
        var summary = $"Packet sent to {sinkPortProto.Id} ({command}){argsSuffix}";
        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = srcGuid,
            TargetAddress = $"{destGuid}:{sinkPortProto.Id}",
            Protocol = $"DEVLINK:{sinkPortProto.Id}",
            PayloadSummary = summary,
            RawPayload = payload,
            IsPlayerRelevant = true,
            IsEditable = true,
            Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SinkPort"] = sinkPortProto.Id,
                ["Command"] = command
            },
            EditableEntries = editableEntries,
            ByteSize = Math.Max(64, System.Text.Encoding.UTF8.GetByteCount(summary) + 64),
            Timestamp = _timing.CurTime
        };

        if (!isLocal)
        {
            if (!AreEndpointsConnected(compUid, destCompUid, out _, out var connErr))
            {
                snifferComp.StatusMessage = $"Blocked: {connErr}";
                return;
            }

            if (!RecordAndValidatePacket(compUid, destCompUid, pkt))
            {
                snifferComp.StatusMessage = $"Blocked: router denied {command} packet to [{destGuid}]:{sinkPortProto.Id}.";
                return;
            }
        }
        else
        {
            _bandwidth.RecordDataTransmitted(compUid, pkt.ByteSize, isUpload: true);
            _bandwidth.StorePacket(compUid, pkt);
            _bandwidth.LogPacketToRouters(pkt, compUid);
        }

        _deviceLink.EnsureSourcePort(compUid, PortComputerCommandSender);
        _deviceLink.InvokeDirect(compUid, sinkOwnerUid, sinkPortProto, compPkt);
        snifferComp.StatusMessage = $"Sent '{command}' -> [{destGuid}]:{sinkPortProto.Id} ({(isLocal ? "LOCAL" : "REMOTE")}).";
        RefreshAllPacketSniffers(FindNearestRouter(compUid)?.Owner);
    }

    private void HandleModifyAndTransmitPacket(EntityUid progUid, EntityUid compUid, PacketSnifferProgramComponent snifferComp, PacketSnifferActionMessage msg)
    {
        var router = FindNearestRouter(compUid);
        NetworkDataPacket? captured = null;

        if (router != null)
        {
            captured = router.Value.Comp.RecordedPackets.LastOrDefault(p =>
                p.PacketId.Equals(msg.PacketId, StringComparison.OrdinalIgnoreCase));
        }

        if (captured == null && TryComp<NetworkBandwidthComponent>(compUid, out var localBw))
        {
            captured = localBw.StoredPackets.LastOrDefault(p =>
                p.PacketId.Equals(msg.PacketId, StringComparison.OrdinalIgnoreCase));
        }

        if (captured == null)
        {
            var safePacketId = ComputerRateLimitSystem.Clamp(msg.PacketId, 32);
            snifferComp.StatusMessage = $"Packet '{safePacketId}' no longer in capture buffer.";
            return;
        }

        if (!captured.IsPlayerRelevant || !captured.IsEditable)
        {
            snifferComp.StatusMessage = $"Packet '{captured.PacketId}' ({captured.Protocol}) is not player-editable.";
            return;
        }

        var targetGuidInput = !string.IsNullOrWhiteSpace(msg.TargetGuid) ? msg.TargetGuid.Trim() : captured.TargetAddress;
        if (!TryResolveSinkDeliveryTarget(
                compUid,
                targetGuidInput,
                msg.SinkPortId,
                msg.IsHostPort,
                out var destCompUid,
                out var sinkOwnerUid,
                out var sinkPortProto,
                out var destGuid,
                out var isLocal,
                out var resolveErr))
        {
            snifferComp.StatusMessage = $"Cannot deliver packet to sink port: {resolveErr}";
            return;
        }

        IEnumerable<KeyValuePair<string, string>> rawModified = msg.ModifiedEntries ?? captured.EditableEntries;

        var modifiedEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in rawModified.Take(MaxSnifferEntryCount))
        {
            var safeK = (k ?? string.Empty).Length > 128 ? k![..128] : (k ?? string.Empty);
            var safeV = (v ?? string.Empty).Length > 2048 ? v![..2048] : (v ?? string.Empty);
            if (string.IsNullOrEmpty(safeK) || safeK.StartsWith("__", StringComparison.Ordinal) || safeK.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                continue;
            modifiedEntries[safeK] = safeV;
        }

        var isDeviceLinkCommandPacket =
            string.IsNullOrWhiteSpace(captured.FilePath) &&
            (captured.Protocol.StartsWith("DEVLINK:", StringComparison.OrdinalIgnoreCase) ||
             captured.Parameters.ContainsKey("Command"));

        var rawSummary = string.Join("; ", modifiedEntries.Select(kv => $"{kv.Key}={kv.Value}"));
        var modPkt = captured.Clone();
        modPkt.PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        modPkt.SourceAddress = EnsureDeviceGuid(compUid);
        modPkt.TargetAddress = $"{destGuid}:{sinkPortProto.Id}";
        modPkt.EditableEntries = modifiedEntries;
        modPkt.RawPayload = rawSummary;
        modPkt.ByteSize = Math.Max(128, System.Text.Encoding.UTF8.GetByteCount(rawSummary) + 64);
        modPkt.Timestamp = _timing.CurTime;

        ComputerPacket compPkt;
        if (isDeviceLinkCommandPacket)
        {
            var rawCommandLine = modifiedEntries.TryGetValue("Command", out var editedCmd) && !string.IsNullOrWhiteSpace(editedCmd)
                ? editedCmd.Trim()
                : captured.Parameters.TryGetValue("Command", out var origCmd) && !string.IsNullOrWhiteSpace(origCmd)
                    ? origCmd.Trim()
                    : "status";

            var spaceIdx = rawCommandLine.IndexOf(' ');
            var resolvedCmd = spaceIdx > 0 ? rawCommandLine[..spaceIdx].Trim() : rawCommandLine;
            var inlineArg = spaceIdx > 0 ? rawCommandLine[(spaceIdx + 1)..].Trim() : string.Empty;

            if (resolvedCmd.Equals("vfs_packet_write", StringComparison.OrdinalIgnoreCase))
            {
                snifferComp.StatusMessage = "Blocked: cannot forge 'vfs_packet_write' via DeviceLink command packet.";
                return;
            }

            compPkt = new ComputerPacket(resolvedCmd);
            if (!string.IsNullOrEmpty(inlineArg) && !modifiedEntries.ContainsKey("Argument"))
                compPkt.Set("Argument", inlineArg);

            foreach (var (k, v) in modifiedEntries)
            {
                if (k.Equals("Command", StringComparison.OrdinalIgnoreCase) || k.Equals("SinkPort", StringComparison.OrdinalIgnoreCase))
                    continue;
                compPkt.Set(k, v);
            }

            if (Exists(msg.Actor))
                compPkt.SetReference("Actor", msg.Actor);

            if (_computer.IsJailbrokenOs(compUid) ||
                _computer.CheckProgramTargetAccess(compUid, sinkOwnerUid, out _) ||
                (Exists(msg.Actor) && _accessReader.IsAllowed(msg.Actor, sinkOwnerUid)))
            {
                compPkt.SetReference("RemoteAuthorizedComputer", compUid);
            }

            modPkt.Protocol = $"DEVLINK:{sinkPortProto.Id}";
            modPkt.Parameters["SinkPort"] = sinkPortProto.Id;
            modPkt.Parameters["Command"] = resolvedCmd;
            var normalizedEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Command"] = resolvedCmd
            };
            foreach (var (k, v) in compPkt.Data)
            {
                if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                    continue;
                normalizedEntries[k] = v;
                modPkt.Parameters[k] = v;
            }
            modPkt.EditableEntries = normalizedEntries;
            var effectiveArg = compPkt.GetString("Argument", string.Empty);
            if (!string.IsNullOrEmpty(effectiveArg))
                modPkt.Parameters["Argument"] = effectiveArg;
            var argsText = compPkt.Data.Count > 0
                ? $" [{string.Join(", ", compPkt.Data.Select(kv => $"{kv.Key}={kv.Value}"))}]"
                : string.Empty;
            modPkt.PayloadSummary = $"Sends '{resolvedCmd}' -> {sinkPortProto.Id}{argsText}";
        }
        else
        {
            modPkt.PayloadSummary = $"[SINK:{sinkPortProto.Id}] {captured.Protocol} ({modifiedEntries.Count} entries) -> {destGuid}";
            compPkt = new ComputerPacket("vfs_packet_write")
            {
                InternalMarkTampered = true
            };
            compPkt.Set("packet_id", modPkt.PacketId);
            compPkt.Set("protocol", modPkt.Protocol);
            compPkt.Set("file_path", captured.FilePath);
            compPkt.Set("source_guid", modPkt.SourceAddress);
            compPkt.Set("target_guid", destGuid);
            compPkt.Set("sink_port", sinkPortProto.Id);
            compPkt.Set("entry_count", modifiedEntries.Count);

            var eIdx = 0;
            foreach (var (k, v) in modifiedEntries)
            {
                compPkt.Set($"ek_{eIdx}", k);
                compPkt.Set($"ev_{eIdx}", v);
                eIdx++;
            }

            compPkt.Set("param_count", captured.Parameters.Count);
            var pIdx = 0;
            foreach (var (k, v) in captured.Parameters)
            {
                compPkt.Set($"pk_{pIdx}", k);
                compPkt.Set($"pv_{pIdx}", v);
                pIdx++;
            }
        }

        if (!isLocal)
        {
            if (!AreEndpointsConnected(compUid, destCompUid, out var xferRouter, out var netErr) || xferRouter == null)
            {
                snifferComp.StatusMessage = $"Blocked: {netErr}";
                return;
            }

            _bandwidth.EnqueueRouterTransfer(xferRouter.Value, new QueuedRouterTransfer
            {
                Protocol = modPkt.Protocol,
                TargetPath = captured.FilePath,
                Description = $"Packet Inject -> [{destGuid}]",
                IsUpload = true,
                SourceCompUid = compUid,
                TargetCompUid = destCompUid,
                InitiatorProgramUid = progUid,
                TotalBytes = modPkt.ByteSize,
                PacketMetadata = modPkt,
                OnCompleted = _ =>
                {
                    if (!Exists(compUid) || !Exists(sinkOwnerUid))
                        return;

                    _bandwidth.StorePacket(compUid, modPkt);
                    _bandwidth.StorePacket(destCompUid, modPkt);
                    _deviceLink.EnsureSourcePort(compUid, PortComputerCommandSender);
                    _deviceLink.InvokeDirect(compUid, sinkOwnerUid, sinkPortProto, compPkt);
                    if (Exists(progUid) && TryComp<PacketSnifferProgramComponent>(progUid, out var sc))
                    {
                        sc.StatusMessage = isDeviceLinkCommandPacket
                            ? $"Sent command '{compPkt.PacketType}' -> [{destGuid}]:{sinkPortProto.Id} (REMOTE)."
                            : $"Delivered {modPkt.Protocol} packet -> [{destGuid}]:{sinkPortProto.Id} (REMOTE, {modifiedEntries.Count} entries).";
                        UpdatePacketSnifferUi(progUid);
                    }
                    RefreshAllPacketSniffers(FindNearestRouter(compUid)?.Owner);
                },
                OnAborted = (_, reason) =>
                {
                    if (Exists(progUid) && TryComp<PacketSnifferProgramComponent>(progUid, out var sc))
                    {
                        sc.StatusMessage = $"Packet delivery aborted: {reason}";
                        UpdatePacketSnifferUi(progUid);
                    }
                }
            });

            snifferComp.StatusMessage = $"Queued {modPkt.Protocol} packet -> [{destGuid}]:{sinkPortProto.Id} on router ({modPkt.ByteSize} B)...";
            return;
        }

        _bandwidth.RecordDataTransmitted(compUid, modPkt.ByteSize, isUpload: true);
        _bandwidth.StorePacket(compUid, modPkt);
        _bandwidth.LogPacketToRouters(modPkt, compUid);
        _deviceLink.EnsureSourcePort(compUid, PortComputerCommandSender);
        _deviceLink.InvokeDirect(compUid, sinkOwnerUid, sinkPortProto, compPkt);

        snifferComp.StatusMessage = isDeviceLinkCommandPacket
            ? $"Sent command '{compPkt.PacketType}' -> [{destGuid}]:{sinkPortProto.Id} (LOCAL)."
            : $"Sent {modPkt.Protocol} packet -> [{destGuid}]:{sinkPortProto.Id} (LOCAL, {modifiedEntries.Count} entries).";
        RefreshAllPacketSniffers(FindNearestRouter(compUid)?.Owner);
    }

    private bool TryResolveSinkDeliveryTarget(
        EntityUid originCompUid,
        string requestedGuid,
        string requestedSinkPortId,
        bool preferHostPort,
        out EntityUid destCompUid,
        out EntityUid sinkOwnerUid,
        out ProtoId<SinkPortPrototype> sinkPortProto,
        out string destGuid,
        out bool isLocal,
        out string error)
    {
        destCompUid = EntityUid.Invalid;
        sinkOwnerUid = EntityUid.Invalid;
        sinkPortProto = default;
        destGuid = string.Empty;
        isLocal = false;
        error = string.Empty;

        var originGuid = EnsureDeviceGuid(originCompUid);
        var cleanGuid = ComputerRateLimitSystem.Clamp((requestedGuid ?? string.Empty).Trim(), 64).ToUpperInvariant();
        var colonIdx = cleanGuid.IndexOf(':');
        if (colonIdx > 0)
            cleanGuid = cleanGuid[..colonIdx].Trim();
        if (string.IsNullOrEmpty(cleanGuid) || string.Equals(cleanGuid, originGuid, StringComparison.OrdinalIgnoreCase))
        {
            isLocal = true;
            destCompUid = originCompUid;
            destGuid = originGuid;
        }
        else
        {
            if (!HasActiveNetworkCard(originCompUid))
            {
                error = "no active network card installed for remote machine targeting.";
                return false;
            }

            if (!TryFindDeviceByGuid(cleanGuid, out destCompUid))
            {
                error = $"destination device [{cleanGuid}] not found on network.";
                return false;
            }

            destGuid = EnsureDeviceGuid(destCompUid);
            isLocal = destCompUid == originCompUid;
        }

        var ports = _computer.GetMirroredPorts(destCompUid).Where(p => !p.IsSource).ToList();
        if (ports.Count == 0)
        {
            error = $"machine [{destGuid}] has no DeviceLink sink ports.";
            return false;
        }

        MirroredDevicePortInfo? chosen = null;
        if (!string.IsNullOrWhiteSpace(requestedSinkPortId))
        {
            var cleanPort = ComputerRateLimitSystem.Clamp(requestedSinkPortId.Trim(), 64);
            chosen = ports.FirstOrDefault(p =>
                         p.PortId.Equals(cleanPort, StringComparison.OrdinalIgnoreCase) && p.IsHostPort == preferHostPort)
                     ?? ports.FirstOrDefault(p => p.PortId.Equals(cleanPort, StringComparison.OrdinalIgnoreCase));

            if (chosen == null)
            {
                error = $"sink port '{cleanPort}' does not exist on [{destGuid}].";
                return false;
            }
        }
        else
        {
            chosen = ports.FirstOrDefault(p => p.IsHostPort == preferHostPort) ?? ports[0];
        }

        var hostUid = _computerQuery.TryComp(destCompUid, out var destOxyd) ? destOxyd.HostMachine : null;
        sinkOwnerUid = chosen.IsHostPort && hostUid is { Valid: true } hm ? hm : destCompUid;
        var targetPort = new ProtoId<SinkPortPrototype>(chosen.PortId);
        sinkPortProto = targetPort;

        if (!_sinkQuery.TryComp(sinkOwnerUid, out var sinkComp) ||
            !Array.Exists(_deviceLink.GetSinkPortIds((sinkOwnerUid, sinkComp)), p => p == targetPort))
        {
            error = $"sink port '{chosen.PortId}' is unavailable on [{destGuid}].";
            return false;
        }

        return true;
    }

    private bool ApplyModifiedPacketToComputerVfs(
        EntityUid destCompUid,
        NetworkDataPacket pkt,
        bool markTampered,
        out string error)
    {
        error = string.Empty;
        if (!_fileSystem.TryFindFileSystem(destCompUid, out var driveUid, out var fs))
        {
            error = "no hard drive on target computer";
            return false;
        }

        var path = pkt.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "packet has no associated VFS file path";
            return false;
        }

        if (path.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var data = new Dictionary<string, string>();
            var stationName = pkt.Parameters.TryGetValue("__station", out var st) && !string.IsNullOrWhiteSpace(st)
                ? st
                : "Unknown Station";

            if (_fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, path, out var existingDb, fs) &&
                existingDb.Data.TryGetValue("__station", out var existingSt) &&
                !string.IsNullOrWhiteSpace(existingSt))
            {
                stationName = existingSt;
            }

            data["__station"] = stationName;
            if (markTampered)
                data["__tampered"] = "1";

            var idx = 0;
            foreach (var (charName, jobTitle) in pkt.EditableEntries)
            {
                if (string.IsNullOrWhiteSpace(charName))
                    continue;

                var jobProto = string.Empty;
                var jobIcon = "JobIconUnknown";
                if (pkt.Parameters.TryGetValue($"meta:{charName}", out var metaRaw))
                {
                    var mCols = metaRaw.Split('\t');
                    if (mCols.Length >= 1)
                        jobProto = mCols[0];
                    if (mCols.Length >= 2)
                        jobIcon = mCols[1];
                }

                data[(idx + 1).ToString()] = $"{charName.Trim()}\t{jobTitle.Trim()}\t{jobProto}\t{jobIcon}";
                idx++;
            }

            var updated = new DatabaseVirtualFile(data)
            {
                Name = "crew_manifest",
                Extension = "db",
                Directory = "/records/",
                TableName = "crew_manifest",
                Size = Math.Max(128, data.Count * 64)
            };
            RecordsDbCodec.EnsurePrefilledSlots(updated);

            if (!_fileSystem.TryWriteFile(driveUid.Value, updated, fs))
            {
                error = "target storage full or read-only";
                return false;
            }

            _fileSystem.LogSystemActivity(driveUid.Value, "NET-PKT", $"Updated {path} from {pkt.Protocol} ({pkt.PacketId})");
            _stationApps.RefreshRecordProgramsFromLocalCache(destCompUid, path);
            return true;
        }

        if (path.Equals(WantedListProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var data = new Dictionary<string, string>();
            if (markTampered)
                data["__tampered"] = "1";

            var idx = 0;
            foreach (var (charName, rawVal) in pkt.EditableEntries)
            {
                if (string.IsNullOrWhiteSpace(charName))
                    continue;

                var parts = rawVal.Split('|', 2);
                var statusStr = parts[0].Trim();
                var reason = parts.Length > 1 ? parts[1].Trim() : string.Empty;
                var jobTitle = "Crew";
                var initiator = "Security";
                if (pkt.Parameters.TryGetValue($"meta:{charName}", out var metaRaw))
                {
                    var mCols = metaRaw.Split('\t');
                    if (mCols.Length >= 1 && !string.IsNullOrWhiteSpace(mCols[0]))
                        jobTitle = mCols[0];
                    if (mCols.Length >= 2)
                        initiator = mCols[1];
                }

                data[$"rec_{idx++}"] = $"{charName.Trim()}\t{jobTitle}\t{statusStr}\t{reason}\t{initiator}";
            }

            var updated = new DatabaseVirtualFile(data)
            {
                Name = "wanted_list",
                Extension = "db",
                Directory = "/records/",
                TableName = "wanted_list",
                Size = Math.Max(128, data.Count * 64)
            };

            if (!_fileSystem.TryWriteFile(driveUid.Value, updated, fs))
            {
                error = "target storage full or read-only";
                return false;
            }

            _fileSystem.LogSystemActivity(driveUid.Value, "NET-PKT", $"Updated {path} from {pkt.Protocol} ({pkt.PacketId})");
            _stationApps.RefreshRecordProgramsFromLocalCache(destCompUid, path);
            return true;
        }

        if (path.Equals(NewsReaderProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var data = new Dictionary<string, string>();
            if (markTampered)
                data["__tampered"] = "1";

            var idx = 0;
            foreach (var (title, content) in pkt.EditableEntries)
            {
                if (string.IsNullOrWhiteSpace(title))
                    continue;

                var author = "Anonymous";
                var ticks = _timing.CurTime.Ticks.ToString();
                if (pkt.Parameters.TryGetValue($"meta:{title}", out var metaRaw))
                {
                    var mCols = metaRaw.Split('\t');
                    if (mCols.Length >= 1 && !string.IsNullOrWhiteSpace(mCols[0]))
                        author = mCols[0];
                    if (mCols.Length >= 2 && !string.IsNullOrWhiteSpace(mCols[1]))
                        ticks = mCols[1];
                }

                data[$"art_{idx++}"] = $"{title.Trim()}\t{author}\t{ticks}\t{content.Replace('\t', ' ')}";
            }

            var updated = new DatabaseVirtualFile(data)
            {
                Name = "articles",
                Extension = "db",
                Directory = "/news/",
                TableName = "station_news",
                Size = Math.Max(128, data.Count * 128)
            };

            if (!_fileSystem.TryWriteFile(driveUid.Value, updated, fs))
            {
                error = "target storage full or read-only";
                return false;
            }

            _fileSystem.LogSystemActivity(driveUid.Value, "NET-PKT", $"Updated {path} from {pkt.Protocol} ({pkt.PacketId})");
            _stationApps.RefreshRecordProgramsFromLocalCache(destCompUid, path);
            return true;
        }

        // Generic .db or .txt file override
        var slashIdx = path.LastIndexOf('/');
        var dir = slashIdx >= 0 ? path[..(slashIdx + 1)] : "/";
        var fileWithExt = slashIdx >= 0 ? path[(slashIdx + 1)..] : path;
        var dotIdx = fileWithExt.LastIndexOf('.');
        var fName = dotIdx > 0 ? fileWithExt[..dotIdx] : fileWithExt;
        var fExt = dotIdx > 0 ? fileWithExt[(dotIdx + 1)..] : "db";

        VirtualFile genericFile;
        if (fExt.Equals("txt", StringComparison.OrdinalIgnoreCase))
        {
            var body = pkt.EditableEntries.TryGetValue("content", out var textBody)
                ? textBody
                : string.Join("\n", pkt.EditableEntries.Select(kv => $"{kv.Key}: {kv.Value}"));
            genericFile = new TextVirtualFile
            {
                Name = fName,
                Extension = fExt,
                Directory = dir,
                TextContent = body,
                Size = Math.Max(64, body.Length)
            };
        }
        else
        {
            var dbData = new Dictionary<string, string>(pkt.EditableEntries);
            if (markTampered)
                dbData["__tampered"] = "1";
            genericFile = new DatabaseVirtualFile(dbData)
            {
                Name = fName,
                Extension = fExt,
                Directory = dir,
                TableName = fName,
                Size = Math.Max(128, dbData.Count * 64)
            };
        }

        if (!_fileSystem.TryWriteFile(driveUid.Value, genericFile, fs))
        {
            error = "target storage full or read-only";
            return false;
        }

        _fileSystem.LogSystemActivity(driveUid.Value, "NET-PKT", $"Updated {path} from {pkt.Protocol} ({pkt.PacketId})");
        if (path.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _recordsPrograms.RefreshRecordProgramsFromLocalCache(destCompUid, path);
        }
        return true;
    }
}
