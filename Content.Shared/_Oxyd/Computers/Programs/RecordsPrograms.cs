using System.Globalization;
using System.Text;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared.Preferences;
using Content.Shared.Security;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

// =============================================================================
// STATION RECORDS MANAGER (/bin/station_records.nte -> /records/station_records.db)
// =============================================================================

[RegisterComponent]
public sealed partial class StationRecordsProgramComponent : Component
{
    public const string CacheFilePath = "/records/station_records.db";

    [DataField]
    public string SelectedKey = string.Empty;

    [DataField]
    public string StatusMessage = string.Empty;
}

[Serializable, NetSerializable]
public sealed class StationRecordEntryDto
{
    public string Key { get; }
    public string Name { get; }
    public string JobTitle { get; }
    public string JobPrototype { get; }
    public string JobIcon { get; }
    public int Age { get; }
    public string Species { get; }
    public string Gender { get; }
    public string Fingerprint { get; }
    public string Dna { get; }
    public string CriminalStatus { get; }
    public HumanoidCharacterProfile? CharacterProfile { get; }
    public string PhotoName { get; }

    public StationRecordEntryDto(
        string key,
        string name,
        string jobTitle,
        string jobPrototype,
        string jobIcon,
        int age,
        string species,
        string gender,
        string fingerprint,
        string dna,
        string criminalStatus,
        HumanoidCharacterProfile? characterProfile = null,
        string? photoName = null)
    {
        Key = key;
        Name = name;
        JobTitle = jobTitle;
        JobPrototype = jobPrototype;
        JobIcon = jobIcon;
        Age = age;
        Species = species;
        Gender = gender;
        Fingerprint = fingerprint;
        Dna = dna;
        CriminalStatus = criminalStatus;
        CharacterProfile = characterProfile;
        PhotoName = string.IsNullOrWhiteSpace(photoName) ? name : photoName;
    }
}

[Serializable, NetSerializable]
public enum StationRecordsAction : byte
{
    Refresh,
    Select,
    SaveEntry,
    CreateEntry,
    DeleteEntry
}

[Serializable, NetSerializable]
public sealed class StationRecordsActionMessage : BoundUserInterfaceMessage
{
    public StationRecordsAction Action { get; }
    public string Key { get; }
    public string Name { get; }
    public string JobTitle { get; }
    public int Age { get; }
    public string Species { get; }
    public string Gender { get; }
    public string Fingerprint { get; }
    public string Dna { get; }
    public string PhotoName { get; }

    public StationRecordsActionMessage(
        StationRecordsAction action,
        string key = "",
        string name = "",
        string jobTitle = "",
        int age = 25,
        string species = "Human",
        string gender = "Epicene",
        string fingerprint = "",
        string dna = "",
        string photoName = "")
    {
        Action = action;
        Key = key;
        Name = name;
        JobTitle = jobTitle;
        Age = age;
        Species = species;
        Gender = gender;
        Fingerprint = fingerprint;
        Dna = dna;
        PhotoName = photoName;
    }
}

[Serializable, NetSerializable]
public sealed class StationRecordsUiState : BoundUserInterfaceState
{
    public string StationName { get; }
    public bool Online { get; }
    public bool CanEdit { get; }
    public string StatusMessage { get; }
    public TimeSpan? CacheTimestamp { get; }
    public string SelectedKey { get; }
    public List<StationRecordEntryDto> Entries { get; }
    public bool IsLocked { get; }

    public StationRecordsUiState(
        string stationName,
        bool online,
        bool canEdit,
        string statusMessage,
        TimeSpan? cacheTimestamp,
        string selectedKey,
        List<StationRecordEntryDto> entries,
        bool isLocked = false)
    {
        StationName = stationName;
        Online = online;
        CanEdit = canEdit;
        StatusMessage = statusMessage;
        CacheTimestamp = cacheTimestamp;
        SelectedKey = selectedKey;
        Entries = entries;
        IsLocked = isLocked;
    }
}

// =============================================================================
// CRIMINAL RECORDS MANAGER (/bin/criminal_records.nte -> /records/criminal_records.db)
// =============================================================================

[RegisterComponent]
public sealed partial class CriminalRecordsProgramComponent : Component
{
    public const string CacheFilePath = "/records/criminal_records.db";

    [DataField]
    public string SelectedKey = string.Empty;

    [DataField]
    public string StatusMessage = string.Empty;
}

[Serializable, NetSerializable]
public sealed class CrimeHistoryEntryDto
{
    public int Index { get; }
    public string TimestampText { get; }
    public string Line { get; }
    public string Initiator { get; }

    public CrimeHistoryEntryDto(int index, string timestampText, string line, string initiator)
    {
        Index = index;
        TimestampText = timestampText;
        Line = line;
        Initiator = initiator;
    }
}

[Serializable, NetSerializable]
public sealed class CriminalRecordEntryDto
{
    public string Key { get; }
    public string Name { get; }
    public string JobTitle { get; }
    public SecurityStatus Status { get; }
    public string Reason { get; }
    public string Initiator { get; }
    public List<CrimeHistoryEntryDto> History { get; }
    public string Species { get; }
    public string Gender { get; }
    public int Age { get; }
    public HumanoidCharacterProfile? CharacterProfile { get; }
    public string PhotoName { get; }

    public CriminalRecordEntryDto(
        string key,
        string name,
        string jobTitle,
        SecurityStatus status,
        string reason,
        string initiator,
        List<CrimeHistoryEntryDto> history,
        string species = "Human",
        string gender = "Epicene",
        int age = 25,
        HumanoidCharacterProfile? characterProfile = null,
        string? photoName = null)
    {
        Key = key;
        Name = name;
        JobTitle = jobTitle;
        Status = status;
        Reason = reason;
        Initiator = initiator;
        History = history;
        Species = species;
        Gender = gender;
        Age = age;
        CharacterProfile = characterProfile;
        PhotoName = string.IsNullOrWhiteSpace(photoName) ? name : photoName;
    }
}

[Serializable, NetSerializable]
public enum CriminalRecordsAction : byte
{
    Refresh,
    Select,
    SetStatus,
    AddHistory,
    DeleteHistory,
    SetPhoto
}

[Serializable, NetSerializable]
public sealed class CriminalRecordsActionMessage : BoundUserInterfaceMessage
{
    public CriminalRecordsAction Action { get; }
    public string Key { get; }
    public SecurityStatus Status { get; }
    public string Text { get; }
    public int HistoryIndex { get; }

    public CriminalRecordsActionMessage(
        CriminalRecordsAction action,
        string key = "",
        SecurityStatus status = SecurityStatus.None,
        string text = "",
        int historyIndex = -1)
    {
        Action = action;
        Key = key;
        Status = status;
        Text = text;
        HistoryIndex = historyIndex;
    }
}

[Serializable, NetSerializable]
public sealed class CriminalRecordsUiState : BoundUserInterfaceState
{
    public bool Online { get; }
    public bool CanEdit { get; }
    public string StatusMessage { get; }
    public TimeSpan? CacheTimestamp { get; }
    public string SelectedKey { get; }
    public List<CriminalRecordEntryDto> Entries { get; }
    public bool IsLocked { get; }

    public CriminalRecordsUiState(
        bool online,
        bool canEdit,
        string statusMessage,
        TimeSpan? cacheTimestamp,
        string selectedKey,
        List<CriminalRecordEntryDto> entries,
        bool isLocked = false)
    {
        Online = online;
        CanEdit = canEdit;
        StatusMessage = statusMessage;
        CacheTimestamp = cacheTimestamp;
        SelectedKey = selectedKey;
        Entries = entries;
        IsLocked = isLocked;
    }
}

// =============================================================================
// SANDBOX-SAFE RECORD DB CODEC (NO PARAMS COLLECTION EXPRESSIONS)
// =============================================================================

public static class RecordsDbCodec
{
    public const int MaxFieldLength = 128;

    public static string SanitizeField(string? value, int maxLength = MaxFieldLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var cleaned = value
            .Replace('\t', ' ')
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\u001E', ' ')
            .Replace('\u001F', ' ')
            .Trim();

        return cleaned.Length > maxLength ? cleaned[..maxLength] : cleaned;
    }

    public const string WaitingSlotValue = "[WAITING]";
    public const int DefaultPrefilledRecordSlots = 16;

    public static bool IsSlotKey(string? key)
    {
        return !string.IsNullOrWhiteSpace(key) &&
               int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slotNum) &&
               slotNum >= 1;
    }

    public static bool IsRecordRowKey(string? key, string legacyPrefix)
    {
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith("__", StringComparison.Ordinal))
            return false;

        return IsSlotKey(key) || key.StartsWith(legacyPrefix, StringComparison.Ordinal);
    }

    public static bool IsWaitingSlotValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ||
               string.Equals(value.Trim(), WaitingSlotValue, StringComparison.Ordinal);
    }

    public static void EnsurePrefilledSlots(DatabaseVirtualFile db, int slotCount = DefaultPrefilledRecordSlots)
    {
        var count = Math.Max(1, slotCount);
        for (var i = 1; i <= count; i++)
        {
            var key = i.ToString(CultureInfo.InvariantCulture);
            if (!db.Data.ContainsKey(key))
                db.SetEntry(key, WaitingSlotValue);
        }
    }

    public static string AllocateRecordSlotKey(
        IReadOnlyDictionary<string, string> data,
        int minPrefilledSlots = DefaultPrefilledRecordSlots)
    {
        var maxSlot = minPrefilledSlots;
        foreach (var k in data.Keys)
        {
            if (int.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > maxSlot)
                maxSlot = n;
        }

        for (var i = 1; i <= maxSlot; i++)
        {
            var key = i.ToString(CultureInfo.InvariantCulture);
            if (!data.TryGetValue(key, out var val) || IsWaitingSlotValue(val))
                return key;
        }

        return (maxSlot + 1).ToString(CultureInfo.InvariantCulture);
    }

    public static string? FindMatchingSlotKey(
        IReadOnlyDictionary<string, string> data,
        string name,
        string legacyPrefix)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var prefixMatch = name + "\t";
        foreach (var (k, v) in data)
        {
            if (!IsRecordRowKey(k, legacyPrefix) || IsWaitingSlotValue(v))
                continue;

            if (v.StartsWith(prefixMatch, StringComparison.OrdinalIgnoreCase))
                return k;
        }

        return null;
    }

    public static string EncodeStationRecordRow(
        string name,
        string jobTitle,
        string jobPrototype,
        string jobIcon,
        int age,
        string species,
        string gender,
        string fingerprint,
        string dna,
        string? photoName = null)
    {
        var cleanName = SanitizeField(name);
        var cleanPhoto = SanitizeField(photoName);
        if (string.IsNullOrWhiteSpace(cleanPhoto))
            cleanPhoto = cleanName;

        var sb = new StringBuilder(128);
        sb.Append(cleanName).Append('\t');
        sb.Append(SanitizeField(jobTitle)).Append('\t');
        sb.Append(SanitizeField(jobPrototype)).Append('\t');
        sb.Append(SanitizeField(jobIcon)).Append('\t');
        sb.Append(age.ToString(CultureInfo.InvariantCulture)).Append('\t');
        sb.Append(SanitizeField(species)).Append('\t');
        sb.Append(SanitizeField(gender)).Append('\t');
        sb.Append(SanitizeField(fingerprint)).Append('\t');
        sb.Append(SanitizeField(dna)).Append('\t');
        sb.Append(cleanPhoto);
        return sb.ToString();
    }

    public static bool TryDecodeStationRecordRow(
        string key,
        string raw,
        string criminalStatus,
        out StationRecordEntryDto entry)
    {
        if (IsWaitingSlotValue(raw))
        {
            entry = default!;
            return false;
        }

        var cols = raw.Split('\t');
        if (cols.Length < 2)
        {
            entry = default!;
            return false;
        }

        var age = cols.Length > 4 && int.TryParse(cols[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAge)
            ? parsedAge
            : 25;

        var photoName = cols.Length > 9 && !string.IsNullOrWhiteSpace(cols[9])
            ? cols[9]
            : cols[0];

        entry = new StationRecordEntryDto(
            key,
            cols[0],
            cols[1],
            cols.Length > 2 ? cols[2] : string.Empty,
            cols.Length > 3 && !string.IsNullOrWhiteSpace(cols[3]) ? cols[3] : "JobIconUnknown",
            age,
            cols.Length > 5 && !string.IsNullOrWhiteSpace(cols[5]) ? cols[5] : "Human",
            cols.Length > 6 && !string.IsNullOrWhiteSpace(cols[6]) ? cols[6] : "Epicene",
            cols.Length > 7 ? cols[7] : string.Empty,
            cols.Length > 8 ? cols[8] : string.Empty,
            criminalStatus,
            photoName: photoName);
        return true;
    }

    public static string EncodeCriminalRecordRow(
        string name,
        string jobTitle,
        SecurityStatus status,
        string reason,
        string initiator,
        IReadOnlyList<CrimeHistoryEntryDto> history,
        string? photoName = null)
    {
        var cleanName = SanitizeField(name);
        var cleanPhoto = SanitizeField(photoName);
        if (string.IsNullOrWhiteSpace(cleanPhoto))
            cleanPhoto = cleanName;

        var sb = new StringBuilder(128);
        sb.Append(cleanName).Append('\t');
        sb.Append(SanitizeField(jobTitle)).Append('\t');
        sb.Append(status.ToString()).Append('\t');
        sb.Append(SanitizeField(reason)).Append('\t');
        sb.Append(SanitizeField(initiator)).Append('\t');

        for (var i = 0; i < history.Count; i++)
        {
            if (i > 0)
                sb.Append('\u001E');
            var h = history[i];
            sb.Append(SanitizeField(h.TimestampText)).Append('\u001F');
            sb.Append(SanitizeField(h.Line)).Append('\u001F');
            sb.Append(SanitizeField(h.Initiator));
        }

        sb.Append('\t').Append(cleanPhoto);
        return sb.ToString();
    }

    public static bool TryDecodeCriminalRecordRow(string key, string raw, out CriminalRecordEntryDto entry)
    {
        if (IsWaitingSlotValue(raw))
        {
            entry = default!;
            return false;
        }

        var cols = raw.Split('\t');
        if (cols.Length < 3)
        {
            entry = default!;
            return false;
        }

        Enum.TryParse<SecurityStatus>(cols[2], true, out var status);
        var reason = cols.Length > 3 ? cols[3] : string.Empty;
        var initiator = cols.Length > 4 ? cols[4] : string.Empty;
        var history = new List<CrimeHistoryEntryDto>();

        if (cols.Length > 5 && !string.IsNullOrEmpty(cols[5]))
        {
            var items = cols[5].Split('\u001E');
            for (var i = 0; i < items.Length; i++)
            {
                if (string.IsNullOrEmpty(items[i]))
                    continue;

                var parts = items[i].Split('\u001F');
                var ts = parts.Length > 0 ? parts[0] : "00:00:00";
                var line = parts.Length > 1 ? parts[1] : items[i];
                var init = parts.Length > 2 ? parts[2] : string.Empty;
                history.Add(new CrimeHistoryEntryDto(i, ts, line, init));
            }
        }

        var photoName = cols.Length > 6 && !string.IsNullOrWhiteSpace(cols[6])
            ? cols[6]
            : cols[0];

        entry = new CriminalRecordEntryDto(key, cols[0], cols[1], status, reason, initiator, history, photoName: photoName);
        return true;
    }
}
