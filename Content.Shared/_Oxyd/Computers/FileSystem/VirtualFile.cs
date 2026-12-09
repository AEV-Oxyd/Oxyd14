using System.Linq;
using System.Text;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Content.Shared.Research.Prototypes;

namespace Content.Shared._Oxyd.Computers.FileSystem;

/// <summary>
/// Canonical NTOS QuadByte (QB) formatting helpers (1 QB = 1024 bytes).
/// </summary>
public static class ComputerSizeFormat
{
    public const int BytesPerQb = 1024;

    public static string FormatStorageQb(int bytes)
    {
        if (bytes <= 0)
            return "0 QB";

        if (bytes % BytesPerQb == 0)
            return $"{bytes / BytesPerQb} QB";

        var qb = bytes / (float) BytesPerQb;
        return qb < 0.1f ? "0.1 QB" : $"{qb:0.#} QB";
    }

    public static string FormatRateQb(int bytesPerSec)
    {
        if (bytesPerSec <= 0)
            return "0 QB/s";

        if (bytesPerSec % BytesPerQb == 0)
            return $"{bytesPerSec / BytesPerQb} QB/s";

        var qbs = bytesPerSec / (float) BytesPerQb;
        return qbs < 0.1f ? "0.1 QB/s" : $"{qbs:0.#} QB/s";
    }

    public static string FormatRamQb(int ramUnits)
    {
        return $"{Math.Max(0, ramUnits)} QB";
    }
}

[Serializable, NetSerializable]
public record struct FileHeader(
    string Path,
    string Name,
    string Extension,
    int Size,
    string MimeType,
    bool IsEncrypted,
    bool IsReadOnly,
    TimeSpan LastModified = default
);

[ImplicitDataDefinitionForInheritors, Serializable, NetSerializable]
public abstract partial class VirtualFile
{
    [DataField] public string Name = "file";
    [DataField] public string Extension = "txt";
    [DataField] public string Directory = "/";
    [DataField] public int Size = 10;
    [DataField] public bool IsReadOnly = false;
    [DataField] public bool IsCopyProtected = false;
    [DataField] public bool IsEncrypted = false;
    [DataField] public string? EncryptionKeyHash = null;
    [DataField] public TimeSpan LastModified = TimeSpan.Zero;
    [DataField] public bool? IsPublic = null;

    public string FullPath => (Directory.EndsWith('/') ? Directory : Directory + "/") + Name + "." + Extension;

    public virtual string FileTypeTag => "VirtualFile";

    public virtual int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null)
        => ClampBytes(Math.Max(16L, Size) + GetMetadataOverheadBytes());

    protected long GetMetadataOverheadBytes()
    {
        long total = 0;
        if (!string.IsNullOrEmpty(Directory))
            total += Encoding.UTF8.GetByteCount(Directory);
        if (!string.IsNullOrEmpty(Name))
            total += Encoding.UTF8.GetByteCount(Name);
        if (!string.IsNullOrEmpty(Extension))
            total += Encoding.UTF8.GetByteCount(Extension);
        if (!string.IsNullOrEmpty(EncryptionKeyHash))
            total += Encoding.UTF8.GetByteCount(EncryptionKeyHash);
        return total;
    }

    protected static int ClampBytes(long bytes)
        => bytes >= int.MaxValue ? int.MaxValue : (int) Math.Max(0L, bytes);

    public abstract VirtualFile Clone();

    public abstract string ToCatString(EntityUid? computerUid = null, int maxEntries = 0);

    public virtual string ToNetworkPayloadString() => string.Empty;

    protected void CopyBaseFields(VirtualFile target)
    {
        target.Name = Name;
        target.Extension = Extension;
        target.Directory = Directory;
        target.Size = Size;
        target.IsReadOnly = IsReadOnly;
        target.IsCopyProtected = IsCopyProtected;
        target.IsEncrypted = IsEncrypted;
        target.EncryptionKeyHash = EncryptionKeyHash;
        target.LastModified = LastModified;
        target.IsPublic = IsPublic;
    }
}

[Serializable, NetSerializable]
public sealed partial class TextVirtualFile : VirtualFile
{
    [DataField] public string TextContent = string.Empty;

    public TextVirtualFile()
    {
        Extension = "txt";
    }

    public override string FileTypeTag => nameof(TextVirtualFile);

    public override int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null)
        => ClampBytes(Math.Max(16L, Encoding.UTF8.GetByteCount(TextContent ?? string.Empty)) + GetMetadataOverheadBytes());

    public override VirtualFile Clone()
    {
        var copy = new TextVirtualFile { TextContent = TextContent };
        CopyBaseFields(copy);
        return copy;
    }

    public override string ToCatString(EntityUid? computerUid = null, int maxEntries = 0)
        => TextContent;

    public override string ToNetworkPayloadString()
        => TextContent;
}

[Serializable, NetSerializable]
public sealed partial class RecipeBlueprintFile : VirtualFile
{
    [DataField] public ProtoId<LatheRecipePrototype>? Recipe = null;
    [DataField] public List<ProtoId<LatheRecipePrototype>> Recipes = new();
    [DataField] public int? RemainingUses = null;
    [DataField] public bool DrmLocked = false;

    public RecipeBlueprintFile()
    {
        Extension = "lathe";
    }

    public override string FileTypeTag => nameof(RecipeBlueprintFile);

    public override int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null) => CalculateSize(proto);

    public override VirtualFile Clone()
    {
        var copy = new RecipeBlueprintFile
        {
            Recipe = Recipe,
            Recipes = new List<ProtoId<LatheRecipePrototype>>(Recipes),
            RemainingUses = RemainingUses,
            DrmLocked = DrmLocked
        };
        CopyBaseFields(copy);
        return copy;
    }

    public override string ToCatString(EntityUid? computerUid = null, int maxEntries = 0)
        => $"Recipes: {string.Join(", ", GetAllRecipes())} (Uses={RemainingUses?.ToString() ?? "inf"}, Enc={IsEncrypted})";

    public override string ToNetworkPayloadString()
        => string.Join(",", GetAllRecipes().Select(r => r.Id));

    public IEnumerable<ProtoId<LatheRecipePrototype>> GetAllRecipes()
    {
        if (Recipe != null && !string.IsNullOrEmpty(Recipe.Value.Id))
            yield return Recipe.Value;

        foreach (var r in Recipes)
        {
            if (!string.IsNullOrEmpty(r.Id) && (Recipe == null || r != Recipe.Value))
                yield return r;
        }
    }

    public int CalculateSize(IPrototypeManager proto)
    {
        var recipes = GetAllRecipes().ToList();
        if (recipes.Count == 0)
            return 512;

        // 512 B header + 2 KB per recipe + 1 KB per DRM point cost so multi-blueprint files scale significantly larger.
        long totalBytes = 512L + GetMetadataOverheadBytes();
        foreach (var r in recipes)
        {
            var pointCost = 0;
            if (proto.TryIndex<LatheRecipePrototype>(r, out var recipeProto) && recipeProto.pointUsage > 0)
                pointCost = recipeProto.pointUsage;

            totalBytes += 2048L + (long) pointCost * 1024L;
        }

        return ClampBytes(totalBytes);
    }
}

[Serializable, NetSerializable]
public sealed partial class DatabaseVirtualFile : VirtualFile
{
    [DataField("tableName")]
    private string _tableName = "default";

    [DataField("data")]
    private Dictionary<string, string> _data = new();

    [NonSerialized]
    private string? _cachedKeyValueString;

    [NonSerialized]
    private string? _cachedCatString;

    public string TableName
    {
        get => _tableName;
        set
        {
            if (_tableName == value)
                return;
            _tableName = value;
            InvalidateCache();
        }
    }

    public IReadOnlyDictionary<string, string> Data => _data;

    public DatabaseVirtualFile()
    {
        Extension = "db";
    }

    public DatabaseVirtualFile(IDictionary<string, string> initialData) : this()
    {
        _data = new Dictionary<string, string>(initialData);
    }

    public override string FileTypeTag => nameof(DatabaseVirtualFile);

    public void SetEntry(string key, string value)
    {
        _data[key] = value;
        InvalidateCache();
    }

    public bool RemoveEntry(string key)
    {
        if (!_data.Remove(key))
            return false;

        InvalidateCache();
        return true;
    }

    public void ClearEntries()
    {
        if (_data.Count == 0)
            return;

        _data.Clear();
        InvalidateCache();
    }

    public void ReplaceData(IDictionary<string, string> entries)
    {
        _data = new Dictionary<string, string>(entries);
        InvalidateCache();
    }

    private void InvalidateCache()
    {
        _cachedKeyValueString = null;
        _cachedCatString = null;
    }

    public string ToKeyValuePayloadString()
    {
        return _cachedKeyValueString ??= BuildKeyValueString();
    }

    private string BuildKeyValueString()
    {
        if (_data.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        var first = true;
        foreach (var (k, v) in _data)
        {
            if (!first)
                sb.Append('\n');
            first = false;
            sb.Append(k).Append('=').Append(v);
        }

        return sb.ToString();
    }

    private string BuildCatString(int maxEntries)
    {
        if (_data.Count == 0)
            return "(empty database)";

        var sb = new StringBuilder();
        var count = 0;
        var limit = maxEntries > 0 ? maxEntries : _data.Count;
        foreach (var (k, v) in _data)
        {
            if (count >= limit)
                break;

            if (count > 0)
                sb.Append('\n');
            sb.Append("  ").Append(k).Append(": ").Append(v);
            count++;
        }

        if (maxEntries > 0 && _data.Count > maxEntries)
            sb.Append('\n').Append($"  ... ({_data.Count - maxEntries} more entries)");

        return sb.ToString();
    }

    public override int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null)
    {
        long total = 64L + Encoding.UTF8.GetByteCount(_tableName ?? string.Empty) + GetMetadataOverheadBytes();
        foreach (var (k, v) in _data)
        {
            total += Encoding.UTF8.GetByteCount(k ?? string.Empty) + Encoding.UTF8.GetByteCount(v ?? string.Empty) + 8L;
        }
        return ClampBytes(Math.Max(64L, total));
    }

    public override VirtualFile Clone()
    {
        var copy = new DatabaseVirtualFile(_data)
        {
            _tableName = _tableName,
            _cachedKeyValueString = _cachedKeyValueString,
            _cachedCatString = _cachedCatString
        };
        CopyBaseFields(copy);
        return copy;
    }

    public override string ToCatString(EntityUid? computerUid = null, int maxEntries = 0)
    {
        if (_data.Count == 0)
            return "(empty database)";

        if (maxEntries <= 0 || _data.Count <= maxEntries)
            return _cachedCatString ??= BuildCatString(0);

        return BuildCatString(maxEntries);
    }

    public override string ToNetworkPayloadString()
        => ToKeyValuePayloadString();
}

[Serializable, NetSerializable]
public sealed partial class ProgramVirtualFile : VirtualFile
{
    [DataField] public string ProgramId = string.Empty;
    [DataField] public string Title = string.Empty;
    [DataField] public float CpuUsagePercent = 4.0f;
    [DataField] public int RamUsageMb = 8;

    public ProgramVirtualFile()
    {
        Extension = "nte";
        Directory = "/bin/";
        Size = 2048;
    }

    public override string FileTypeTag => nameof(ProgramVirtualFile);

    public override int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null)
    {
        if (compFactory != null &&
            !string.IsNullOrEmpty(ProgramId) &&
            proto.TryIndex<EntityPrototype>(ProgramId, out var entProto) &&
            entProto.TryGetComponent<ProgramComponent>(out var progComp, compFactory) &&
            progComp.FileSizeBytes > 0)
        {
            return progComp.FileSizeBytes;
        }

        return Math.Max(512, Size);
    }

    public override VirtualFile Clone()
    {
        var copy = new ProgramVirtualFile
        {
            ProgramId = ProgramId,
            Title = Title,
            CpuUsagePercent = CpuUsagePercent,
            RamUsageMb = RamUsageMb
        };
        CopyBaseFields(copy);
        return copy;
    }

    public override string ToCatString(EntityUid? computerUid = null, int maxEntries = 0)
        => $"[APP] {Title} -> Entity={ProgramId} Size={ComputerSizeFormat.FormatStorageQb(Size)} RAM={RamUsageMb}QB";

    public override string ToNetworkPayloadString()
        => $"program:{ProgramId}:{Title}";
}

[DataDefinition, Serializable, NetSerializable]
public sealed partial class TaskEntryData
{
    [DataField]
    public int Id;

    [DataField]
    public string Description = string.Empty;

    [DataField]
    public string TaskIsFor = string.Empty;

    [DataField]
    public bool IsTaskDone;

    [DataField]
    public byte Priority = 1;
}

/// <summary>
/// Boot-resistant persistent task checklist stored on hard drives under /tasks/*.tsk.
/// </summary>
[Serializable, NetSerializable]
public sealed partial class TaskListVirtualFile : VirtualFile
{
    [DataField]
    public int NextId = 1;

    [DataField]
    public List<TaskEntryData> Tasks = new();

    public TaskListVirtualFile()
    {
        Extension = "tsk";
        Directory = "/tasks/";
        Size = 512;
    }

    public override string FileTypeTag => nameof(TaskListVirtualFile);

    public override int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null)
    {
        long total = 64L + GetMetadataOverheadBytes();
        foreach (var t in Tasks)
        {
            total += 24L + Encoding.UTF8.GetByteCount(t.Description ?? string.Empty) + Encoding.UTF8.GetByteCount(t.TaskIsFor ?? string.Empty);
        }
        return ClampBytes(Math.Max(128L, total));
    }

    public override VirtualFile Clone()
    {
        var copy = new TaskListVirtualFile
        {
            NextId = NextId,
            Tasks = Tasks.Select(t => new TaskEntryData
            {
                Id = t.Id,
                Description = t.Description,
                TaskIsFor = t.TaskIsFor,
                IsTaskDone = t.IsTaskDone,
                Priority = t.Priority
            }).ToList()
        };
        CopyBaseFields(copy);
        return copy;
    }

    public override string ToCatString(EntityUid? computerUid = null, int maxEntries = 0)
    {
        if (Tasks.Count == 0)
            return "(no tasks)";

        var sb = new StringBuilder();
        var limit = maxEntries > 0 ? Math.Min(maxEntries, Tasks.Count) : Tasks.Count;
        for (var i = 0; i < limit; i++)
        {
            var t = Tasks[i];
            if (i > 0)
                sb.Append('\n');
            sb.Append($"  [{(t.IsTaskDone ? "x" : " ")}] #{t.Id} {t.Description} ({t.TaskIsFor})");
        }

        if (maxEntries > 0 && Tasks.Count > maxEntries)
            sb.Append('\n').Append($"  ... ({Tasks.Count - maxEntries} more tasks)");

        return sb.ToString();
    }
}

/// <summary>
/// Serialized ID card access codes built from an ID card via ID Access Encoder
/// and stored in the filesystem (default /keys/*.acc) for remote Terminal authorization.
/// </summary>
[Serializable, NetSerializable]
public sealed partial class AccessCodesVirtualFile : VirtualFile
{
    [DataField]
    public string OwnerName = string.Empty;

    [DataField]
    public string JobTitle = string.Empty;

    [DataField]
    public List<ProtoId<AccessLevelPrototype>> AccessTags = new();

    public override string FileTypeTag => nameof(AccessCodesVirtualFile);

    public override int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null)
    {
        long total = 64L +
                     Encoding.UTF8.GetByteCount(OwnerName ?? string.Empty) +
                     Encoding.UTF8.GetByteCount(JobTitle ?? string.Empty) +
                     GetMetadataOverheadBytes();
        foreach (var tag in AccessTags)
            total += Encoding.UTF8.GetByteCount(tag.Id) + 4L;
        return ClampBytes(Math.Max(128L, total));
    }

    public AccessCodesVirtualFile()
    {
        Extension = "acc";
        Directory = "/keys/";
        Size = 256;
    }

    public override VirtualFile Clone()
    {
        var copy = new AccessCodesVirtualFile
        {
            OwnerName = OwnerName,
            JobTitle = JobTitle,
            AccessTags = new List<ProtoId<AccessLevelPrototype>>(AccessTags)
        };
        CopyBaseFields(copy);
        return copy;
    }

    public override string ToCatString(EntityUid? computerUid = null, int maxEntries = 0)
    {
        var holder = $"[ACC] Holder: {OwnerName}{(string.IsNullOrWhiteSpace(JobTitle) ? "" : $" ({JobTitle})")}";
        if (IsEncrypted)
            return $"{holder}\n      Codes: [ENCRYPTED]";

        var codes = AccessTags.Count > 0 ? string.Join(", ", AccessTags.Select(t => t.Id)) : "(none)";
        return $"{holder}\n      Codes ({AccessTags.Count}): {codes}";
    }

    public override string ToNetworkPayloadString()
        => IsEncrypted ? string.Empty : $"access:{OwnerName}:{string.Join(",", AccessTags.Select(t => t.Id))}";
}

/// <summary>
/// Key-based password file stored under /keys/*.key.
/// Can be bound to a computer's Security Lock and copied to removable disks or remote hosts
/// to authenticate locally on the lock screen or over SSH without typing a passphrase.
/// </summary>
[Serializable, NetSerializable]
public sealed partial class PasswordKeyVirtualFile : VirtualFile
{
    [DataField] public string KeyLabel = "System Key";
    [DataField] public string KeyId = string.Empty;
    [DataField] public string KeySecret = string.Empty;
    [DataField] public string TargetGuid = string.Empty;

    public PasswordKeyVirtualFile()
    {
        Extension = "key";
        Directory = "/keys/";
        Size = 512;
    }

    public override string FileTypeTag => nameof(PasswordKeyVirtualFile);

    public override int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null)
    {
        long total = 128L +
                     Encoding.UTF8.GetByteCount(KeyLabel ?? string.Empty) +
                     Encoding.UTF8.GetByteCount(KeyId ?? string.Empty) +
                     Encoding.UTF8.GetByteCount(KeySecret ?? string.Empty) +
                     Encoding.UTF8.GetByteCount(TargetGuid ?? string.Empty) +
                     GetMetadataOverheadBytes();
        return ClampBytes(Math.Max(256L, total));
    }

    public override VirtualFile Clone()
    {
        var copy = new PasswordKeyVirtualFile
        {
            KeyLabel = KeyLabel,
            KeyId = KeyId,
            KeySecret = KeySecret,
            TargetGuid = TargetGuid
        };
        CopyBaseFields(copy);
        return copy;
    }

    public override string ToCatString(EntityUid? computerUid = null, int maxEntries = 0)
        => $"[KEY] {KeyLabel} [{KeyId}] -> Target={(string.IsNullOrEmpty(TargetGuid) ? "ANY" : TargetGuid)}";
}

/// <summary>
/// Single reagent step inside a <see cref="ChemRecipeVirtualFile"/>.
/// </summary>
[Serializable, NetSerializable, DataDefinition]
public sealed partial class ChemRecipeStep
{
    [DataField] public string ReagentId = string.Empty;
    [DataField] public string Label = string.Empty;
    [DataField] public int Amount = 10;

    public ChemRecipeStep()
    {
    }

    public ChemRecipeStep(string reagentId, string label, int amount)
    {
        ReagentId = reagentId;
        Label = label;
        Amount = Math.Max(1, amount);
    }
}

/// <summary>
/// Chemical dispenser automation recipe stored as a <c>.chemrecipe</c> file.
/// </summary>
[Serializable, NetSerializable]
public sealed partial class ChemRecipeVirtualFile : VirtualFile
{
    [DataField] public string RecipeName = string.Empty;
    [DataField] public List<ChemRecipeStep> Steps = new();

    public ChemRecipeVirtualFile()
    {
        Extension = "chemrecipe";
        Directory = "/recipes/";
        Size = 256;
    }

    public override string FileTypeTag => nameof(ChemRecipeVirtualFile);

    public override int CalculateRealSize(IPrototypeManager proto, IComponentFactory? compFactory = null)
    {
        long total = 128L + Encoding.UTF8.GetByteCount(RecipeName ?? string.Empty) + GetMetadataOverheadBytes();
        foreach (var step in Steps)
        {
            total += 16L +
                     Encoding.UTF8.GetByteCount(step.ReagentId ?? string.Empty) +
                     Encoding.UTF8.GetByteCount(step.Label ?? string.Empty);
        }

        return ClampBytes(Math.Max(128L, total));
    }

    public override VirtualFile Clone()
    {
        var copy = new ChemRecipeVirtualFile
        {
            RecipeName = RecipeName,
            Steps = Steps.Select(s => new ChemRecipeStep(s.ReagentId, s.Label, s.Amount)).ToList()
        };
        CopyBaseFields(copy);
        return copy;
    }

    public override string ToCatString(EntityUid? computerUid = null, int maxEntries = 0)
    {
        var title = string.IsNullOrWhiteSpace(RecipeName) ? Name : RecipeName;
        if (Steps.Count == 0)
            return $"[CHEMRECIPE] {title}: (empty)";

        var limit = maxEntries > 0 ? Math.Min(maxEntries, Steps.Count) : Steps.Count;
        var parts = Steps.Take(limit).Select(s =>
        {
            var label = string.IsNullOrWhiteSpace(s.Label) ? s.ReagentId : s.Label;
            return $"{label} x{s.Amount}u";
        });
        var suffix = Steps.Count > limit ? $", ... (+{Steps.Count - limit} more)" : string.Empty;
        return $"[CHEMRECIPE] {title}: {string.Join(", ", parts)}{suffix}";
    }

    public override string ToNetworkPayloadString()
    {
        return string.Join(";", Steps.Select(s => $"{s.ReagentId}|{s.Label}|{s.Amount}"));
    }
}
