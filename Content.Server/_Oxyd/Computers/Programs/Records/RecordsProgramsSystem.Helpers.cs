using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Lock;
using Content.Shared.Preferences;
using Content.Shared.StationRecords;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class RecordsProgramsSystem
{
    private Dictionary<string, HumanoidCharacterProfile> BuildCharacterProfileLookup(EntityUid station)
    {
        var map = new Dictionary<string, HumanoidCharacterProfile>(StringComparer.OrdinalIgnoreCase);
        if (station == EntityUid.Invalid || !Exists(station))
            return map;

        foreach (var (_, gen) in _stationRecords.GetRecordsOfType<GeneralStationRecord>(station))
        {
            if (string.IsNullOrWhiteSpace(gen.Name) || gen.CharacterProfile == null)
                continue;

            map[gen.Name] = new HumanoidCharacterProfile(gen.CharacterProfile);
        }

        return map;
    }

    private Dictionary<string, (string Species, string Gender, int Age)> BuildStationRecordBioLookup(
        EntityUid compUid,
        EntityUid station,
        EntityUid? driveUid,
        FileSystemComponent? fs)
    {
        var map = new Dictionary<string, (string Species, string Gender, int Age)>(StringComparer.OrdinalIgnoreCase);
        if (station != EntityUid.Invalid && Exists(station))
        {
            foreach (var (_, gen) in _stationRecords.GetRecordsOfType<GeneralStationRecord>(station))
            {
                if (!string.IsNullOrWhiteSpace(gen.Name))
                    map[gen.Name] = (string.IsNullOrWhiteSpace(gen.Species) ? "Human" : gen.Species, gen.Gender.ToString(), gen.Age);
            }
        }

        if (driveUid != null && fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, StationRecordsProgramComponent.CacheFilePath, out var localDb, fs))
        {
            foreach (var (k, v) in localDb.Data)
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "rec_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;
                if (RecordsDbCodec.TryDecodeStationRecordRow(k, v, "None", out var stDto) && !string.IsNullOrWhiteSpace(stDto.Name))
                    map[stDto.Name] = (stDto.Species, stDto.Gender, stDto.Age);
            }
        }
        else if (station != EntityUid.Invalid &&
                 _dataServer.TryGetLocalRecordCopyFromHost(compUid, ServerProtocol.StationRecordsService, StationRecordsProgramComponent.CacheFilePath, station, out _, out var hostStDb, out _))
        {
            foreach (var (k, v) in hostStDb.Data)
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "rec_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;
                if (RecordsDbCodec.TryDecodeStationRecordRow(k, v, "None", out var stDto) && !string.IsNullOrWhiteSpace(stDto.Name))
                    map[stDto.Name] = (stDto.Species, stDto.Gender, stDto.Age);
            }
        }

        return map;
    }

    private bool CanViewStationRecords(EntityUid compUid, EntityUid? actor)
    {
        var tags = _computer.CollectAvailableAccessTags(compUid, actor: null);
        return tags.Contains(HeadOfPersonnelAccess) || tags.Contains(CommandAccess);
    }

    private bool CanModifyStationRecords(EntityUid compUid, EntityUid? actor)
    {
        var tags = _computer.CollectAvailableAccessTags(compUid, actor: null);
        return tags.Contains(HeadOfPersonnelAccess);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsCardScanned(Entity<StationRecordsProgramComponent> ent, ref ProgramCardScannedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        SyncStationRecords(ent.Owner, compUid, ent.Comp, args.User);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsCardScanned(Entity<CriminalRecordsProgramComponent> ent, ref ProgramCardScannedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        SyncCriminalRecords(ent.Owner, compUid, ent.Comp, args.User);
    }

    private bool CanModifyCriminalRecords(EntityUid compUid, EntityUid? actor)
    {
        if (_computerQuery.TryComp(compUid, out var comp) && comp.HostMachine is { } hostUid)
        {
            if (HasComp<LockComponent>(hostUid))
                return !_lock.IsLocked(hostUid);
        }

        return _computer.CheckProgramAccess(
            compUid,
            new[] { SecurityAccess, CommandAccess },
            out _,
            comp: comp);
    }

    private void WriteLocalCache(EntityUid compUid, DatabaseVirtualFile serverCopy)
    {
        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
            return;

        var localFile = (DatabaseVirtualFile) serverCopy.Clone();
        localFile.RemoveEntry("__tampered");
        localFile.RemoveEntry("__source_hash");
        _fileSystem.TryWriteFile(driveUid.Value, localFile, fs);
    }

    private NetworkDataPacket BuildStationRecordsPacket(EntityUid srcComp, EntityUid dstComp, DatabaseVirtualFile db, string summary)
    {
        var editable = new Dictionary<string, string>();
        foreach (var (k, v) in db.Data)
        {
            if (RecordsDbCodec.IsRecordRowKey(k, "rec_") && !RecordsDbCodec.IsWaitingSlotValue(v))
                editable[k] = v;
        }

        return new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _router.EnsureDeviceGuid(srcComp),
            TargetAddress = _router.EnsureDeviceGuid(dstComp),
            Protocol = "TCP/STATIONREC",
            PayloadSummary = $"{summary} ({editable.Count} records)",
            RawPayload = string.Join("; ", editable.Select(kv => $"{kv.Key}={kv.Value}")),
            IsPlayerRelevant = true,
            IsEditable = true,
            FilePath = StationRecordsProgramComponent.CacheFilePath,
            EditableEntries = editable,
            ByteSize = Math.Max(128, db.Size),
            Timestamp = _timing.CurTime
        };
    }

    private NetworkDataPacket BuildCriminalRecordsPacket(EntityUid srcComp, EntityUid dstComp, DatabaseVirtualFile db, string summary)
    {
        var editable = new Dictionary<string, string>();
        foreach (var (k, v) in db.Data)
        {
            if (RecordsDbCodec.IsRecordRowKey(k, "crim_") && !RecordsDbCodec.IsWaitingSlotValue(v))
                editable[k] = v;
        }

        return new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _router.EnsureDeviceGuid(srcComp),
            TargetAddress = _router.EnsureDeviceGuid(dstComp),
            Protocol = "TCP/CRIMINAL",
            PayloadSummary = $"{summary} ({editable.Count} records)",
            RawPayload = string.Join("; ", editable.Select(kv => $"{kv.Key}={kv.Value}")),
            IsPlayerRelevant = true,
            IsEditable = true,
            FilePath = CriminalRecordsProgramComponent.CacheFilePath,
            EditableEntries = editable,
            ByteSize = Math.Max(128, db.Size),
            Timestamp = _timing.CurTime
        };
    }
}
