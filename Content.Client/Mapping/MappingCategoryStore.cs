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
    public int ShowOrder { get; set; }
    public bool ShowInTileMode { get; set; }
    public List<MappingCategoryItem> Items { get; }
    public List<MappingCategory> Subcategories { get; }

    public int TotalItemCount
    {
        get
        {
            var count = Items.Count;
            for (var i = 0; i < Subcategories.Count; i++)
                count += Subcategories[i].TotalItemCount;
            return count;
        }
    }

    public MappingCategory(
        string name,
        List<MappingCategoryItem>? items = null,
        List<MappingCategory>? subcategories = null,
        int showOrder = 0,
        bool showInTileMode = false)
    {
        Name = name;
        ShowOrder = showOrder;
        ShowInTileMode = showInTileMode;
        Items = items ?? new List<MappingCategoryItem>();
        Subcategories = subcategories ?? new List<MappingCategory>();
    }
}

/// <summary>
/// Persists user-modifiable hierarchical mapping item categories locally in <see cref="IResourceManager.UserData"/>.
/// Supports nested subcategories, explicit custom show-order, per-category tile-mode display,
/// and curated default seeds with automatic schema upgrade that preserves custom user categories.
/// </summary>
public sealed class MappingCategoryStore
{
    public const char PathSeparator = '/';
    public const int CurrentSeedVersion = 2;

    private static readonly ResPath CategoriesPath = new("/mapping_categories.yml");

    private static readonly HashSet<string> LegacyV1DefaultCategoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Power",
        "Atmospherics",
        "Networks",
        "Oxyd Floors",
        "Oxyd Walls & Windows",
        "Doors & Airlocks",
        "Multi-Z & Infrastructure",
        "Ships",
        "Engineering",
        "Medical",
        "Security",
        "Research",
        "Cargo",
        "Service",
        "Lighting & Signage",
        "Furniture & Storage",
    };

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

        if (_resources.UserData.Exists(CategoriesPath) && TryLoadFromDisk(out var loadedSeedVersion))
        {
            if (loadedSeedVersion < CurrentSeedVersion)
            {
                // Preserve any user-created top-level categories while upgrading the legacy flat seed to v2.
                var customCategories = _categories
                    .Where(c => !LegacyV1DefaultCategoryNames.Contains(c.Name) || c.Subcategories.Count > 0)
                    .ToList();

                _categories.Clear();
                SeedDefaults(prototypes);

                var nextOrder = _categories.Count;
                foreach (var custom in customCategories)
                {
                    if (_categories.Any(c => string.Equals(c.Name, custom.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    custom.ShowOrder = nextOrder++;
                    _categories.Add(custom);
                }

                NormalizeOrders(_categories);
                Save();
            }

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

    public string? AddCategory(
        string name,
        string? parentPath = null,
        bool showInTileMode = false,
        int? showOrder = null)
    {
        var clean = SanitizeCategoryName(name);
        if (string.IsNullOrEmpty(clean))
            return null;

        List<MappingCategory> targetList;
        string? resolvedParentPath = null;
        if (!string.IsNullOrWhiteSpace(parentPath))
        {
            var parent = FindCategory(parentPath);
            if (parent == null)
                return null;

            targetList = parent.Subcategories;
            resolvedParentPath = GetCanonicalPath(parentPath);
            if (!showInTileMode && parent.ShowInTileMode)
                showInTileMode = true;
        }
        else
        {
            targetList = _categories;
        }

        if (targetList.Any(c => string.Equals(c.Name, clean, StringComparison.OrdinalIgnoreCase)))
            return null;

        var insertIndex = showOrder.HasValue
            ? Math.Clamp(showOrder.Value, 0, targetList.Count)
            : targetList.Count;
        var category = new MappingCategory(clean, showOrder: insertIndex, showInTileMode: showInTileMode);
        targetList.Insert(insertIndex, category);
        NormalizeOrders(targetList);

        Save();
        CategoriesChanged?.Invoke();
        return BuildPath(resolvedParentPath, clean);
    }

    public string? RenameCategory(string path, string newName)
    {
        var clean = SanitizeCategoryName(newName);
        if (string.IsNullOrEmpty(clean))
            return null;

        if (!TryGetParentAndIndex(path, out var parentPath, out var siblings, out var index))
            return null;

        var existing = siblings[index];
        if (!string.Equals(existing.Name, clean, StringComparison.OrdinalIgnoreCase) &&
            siblings.Any(c => string.Equals(c.Name, clean, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        existing.Name = clean;
        Save();
        CategoriesChanged?.Invoke();
        return BuildPath(parentPath, clean);
    }

    public bool DeleteCategory(string path)
    {
        if (!TryGetParentAndIndex(path, out _, out var siblings, out var index))
            return false;

        siblings.RemoveAt(index);
        NormalizeOrders(siblings);
        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool MoveCategory(string path, int delta)
    {
        if (delta == 0)
            return false;

        if (!TryGetParentAndIndex(path, out _, out var siblings, out var index))
            return false;

        var targetIndex = Math.Clamp(index + delta, 0, siblings.Count - 1);
        if (targetIndex == index)
            return false;

        var cat = siblings[index];
        siblings.RemoveAt(index);
        siblings.Insert(targetIndex, cat);
        NormalizeOrders(siblings);

        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool CanMoveCategory(string path, int delta)
    {
        if (delta == 0 || !TryGetParentAndIndex(path, out _, out var siblings, out var index))
            return false;

        var targetIndex = index + delta;
        return targetIndex >= 0 && targetIndex < siblings.Count;
    }

    public string? ReparentOrReorderCategory(string sourcePath, string? targetParentPath, int? insertIndex = null)
    {
        if (!TryGetParentAndIndex(sourcePath, out var sourceParentPath, out var sourceSiblings, out var sourceIndex))
            return null;

        var sourceCanonical = BuildPath(sourceParentPath, sourceSiblings[sourceIndex].Name);
        var sourceCat = sourceSiblings[sourceIndex];

        List<MappingCategory> targetList;
        string? resolvedTargetParent = null;

        if (!string.IsNullOrWhiteSpace(targetParentPath))
        {
            var canonicalTarget = GetCanonicalPath(targetParentPath);
            if (canonicalTarget == null)
                return null;

            // Prevent moving a category into itself or any of its descendants
            if (string.Equals(canonicalTarget, sourceCanonical, StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.StartsWith(sourceCanonical + PathSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var targetParent = FindCategory(canonicalTarget);
            if (targetParent == null)
                return null;

            targetList = targetParent.Subcategories;
            resolvedTargetParent = canonicalTarget;
        }
        else
        {
            targetList = _categories;
        }

        var sameList = ReferenceEquals(sourceSiblings, targetList);
        if (!sameList && targetList.Any(c => string.Equals(c.Name, sourceCat.Name, StringComparison.OrdinalIgnoreCase)))
            return null;

        sourceSiblings.RemoveAt(sourceIndex);

        var idx = insertIndex ?? targetList.Count;
        if (sameList && sourceIndex < idx)
            idx--;
        idx = Math.Clamp(idx, 0, targetList.Count);

        targetList.Insert(idx, sourceCat);
        NormalizeOrders(sourceSiblings);
        if (!sameList)
            NormalizeOrders(targetList);

        Save();
        CategoriesChanged?.Invoke();
        return BuildPath(resolvedTargetParent, sourceCat.Name);
    }

    public bool MoveItemToCategory(
        string sourceCategoryPath,
        MappingCategoryItem item,
        string targetCategoryPath,
        int? insertIndex = null)
    {
        var sourceCat = FindCategory(sourceCategoryPath);
        var targetCat = FindCategory(targetCategoryPath);
        if (sourceCat == null || targetCat == null)
            return false;

        var sourceIndex = sourceCat.Items.IndexOf(item);
        if (sourceIndex < 0)
            return false;

        var sameCat = ReferenceEquals(sourceCat, targetCat);
        if (!sameCat && targetCat.Items.Contains(item))
            return false;

        sourceCat.Items.RemoveAt(sourceIndex);
        var idx = insertIndex ?? targetCat.Items.Count;
        if (sameCat && sourceIndex < idx)
            idx--;
        idx = Math.Clamp(idx, 0, targetCat.Items.Count);
        targetCat.Items.Insert(idx, item);

        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool TryGetSiblingIndex(string path, out string? parentPath, out int index)
    {
        if (TryGetParentAndIndex(path, out parentPath, out _, out index))
            return true;

        parentPath = null;
        index = -1;
        return false;
    }

    public bool SetCategoryShowOrder(string path, int showOrder)
    {
        if (!TryGetParentAndIndex(path, out _, out var siblings, out var index))
            return false;

        var cat = siblings[index];
        var targetIndex = Math.Clamp(showOrder, 0, siblings.Count - 1);
        siblings.RemoveAt(index);
        siblings.Insert(targetIndex, cat);
        NormalizeOrders(siblings);

        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool SetCategoryTileMode(string path, bool showInTileMode, bool applyToSubcategories = false)
    {
        var category = FindCategory(path);
        if (category == null)
            return false;

        var changed = category.ShowInTileMode != showInTileMode;
        category.ShowInTileMode = showInTileMode;

        if (applyToSubcategories)
            changed |= SetSubcategoriesTileModeRecursive(category, showInTileMode);

        if (!changed)
            return false;

        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool AddItem(string categoryPath, MappingCategoryItem item)
    {
        var category = FindCategory(categoryPath);
        if (category == null)
            return false;

        if (category.Items.Contains(item))
            return false;

        category.Items.Add(item);
        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool RemoveItem(string categoryPath, MappingCategoryItem item)
    {
        var category = FindCategory(categoryPath);
        if (category == null)
            return false;

        if (!category.Items.Remove(item))
            return false;

        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public bool MoveItem(string categoryPath, MappingCategoryItem item, int delta)
    {
        if (delta == 0)
            return false;

        var category = FindCategory(categoryPath);
        if (category == null)
            return false;

        var index = category.Items.IndexOf(item);
        if (index < 0)
            return false;

        var targetIndex = Math.Clamp(index + delta, 0, category.Items.Count - 1);
        if (targetIndex == index)
            return false;

        category.Items.RemoveAt(index);
        category.Items.Insert(targetIndex, item);
        Save();
        CategoriesChanged?.Invoke();
        return true;
    }

    public MappingCategory? FindCategory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var parts = SplitPath(path);
        if (parts.Length == 0)
            return null;

        var list = _categories;
        MappingCategory? current = null;

        for (var p = 0; p < parts.Length; p++)
        {
            current = null;
            for (var i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Name, parts[p], StringComparison.OrdinalIgnoreCase))
                {
                    current = list[i];
                    break;
                }
            }

            if (current == null)
                return null;

            list = current.Subcategories;
        }

        return current;
    }

    public List<(string Path, string DisplayName, MappingCategory Category)> EnumerateAllCategoryPaths()
    {
        var results = new List<(string Path, string DisplayName, MappingCategory Category)>();
        CollectPaths(_categories, parentPath: null, displayPrefix: null, results);
        return results;
    }

    public static string BuildPath(string? parentPath, string name)
    {
        return string.IsNullOrEmpty(parentPath) ? name : $"{parentPath}{PathSeparator}{name}";
    }

    public static string FormatDisplayPath(string path)
    {
        return path.Replace("/", " / ");
    }

    public static string SanitizeCategoryName(string raw)
    {
        return raw.Replace(PathSeparator, '-').Trim();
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
            var root = new YamlMappingNode
            {
                { "seedVersion", CurrentSeedVersion.ToString() },
            };

            var categoriesSeq = new YamlSequenceNode();
            for (var i = 0; i < _categories.Count; i++)
                categoriesSeq.Add(SerializeCategory(_categories[i]));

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

    private static YamlMappingNode SerializeCategory(MappingCategory category)
    {
        var catNode = new YamlMappingNode
        {
            { "name", category.Name },
            { "order", category.ShowOrder.ToString() },
        };

        if (category.ShowInTileMode)
            catNode.Add("tileMode", "true");

        if (category.Subcategories.Count > 0)
        {
            var subSeq = new YamlSequenceNode();
            for (var i = 0; i < category.Subcategories.Count; i++)
                subSeq.Add(SerializeCategory(category.Subcategories[i]));

            catNode.Add("subcategories", subSeq);
        }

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
        return catNode;
    }

    private bool TryLoadFromDisk(out int seedVersion)
    {
        seedVersion = 1;

        try
        {
            using var reader = _resources.UserData.OpenText(CategoriesPath);
            var yaml = new YamlStream();
            yaml.Load(reader);

            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode.ToDataNode() is not MappingDataNode root)
                return false;

            if (root.TryGet<ValueDataNode>("seedVersion", out var versionNode) &&
                int.TryParse(versionNode.Value, out var parsedVersion))
            {
                seedVersion = parsedVersion;
            }

            if (!root.TryGet<SequenceDataNode>("categories", out var catSeq))
                return false;

            LoadCategorySequence(catSeq, _categories);
            return true;
        }
        catch (Exception e)
        {
            _sawmill.Error($"Failed to load mapping categories from {CategoriesPath}: {e}");
            return false;
        }
    }

    private static void LoadCategorySequence(SequenceDataNode seq, List<MappingCategory> target)
    {
        var fallbackIndex = 0;
        foreach (var rawEntry in seq.Sequence)
        {
            if (rawEntry is not MappingDataNode entry)
                continue;

            if (!entry.TryGet<ValueDataNode>("name", out var nameNode))
                continue;

            var name = SanitizeCategoryName(nameNode.Value);
            if (string.IsNullOrEmpty(name))
                continue;

            var order = fallbackIndex++;
            if (entry.TryGet<ValueDataNode>("order", out var orderNode) &&
                int.TryParse(orderNode.Value, out var parsedOrder))
            {
                order = parsedOrder;
            }

            var tileMode = false;
            if (entry.TryGet<ValueDataNode>("tileMode", out var tileModeNode) &&
                bool.TryParse(tileModeNode.Value, out var parsedTileMode))
            {
                tileMode = parsedTileMode;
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

            var subcategories = new List<MappingCategory>();
            if (entry.TryGet<SequenceDataNode>("subcategories", out var subSeq))
                LoadCategorySequence(subSeq, subcategories);

            target.Add(new MappingCategory(name, items, subcategories, order, tileMode));
        }

        SortByShowOrder(target);
        NormalizeOrders(target);
    }

    private bool TryGetParentAndIndex(
        string? path,
        out string? parentPath,
        out List<MappingCategory> siblings,
        out int index)
    {
        parentPath = null;
        siblings = _categories;
        index = -1;

        if (string.IsNullOrWhiteSpace(path))
            return false;

        var parts = SplitPath(path);
        if (parts.Length == 0)
            return false;

        var list = _categories;
        string? currentParentPath = null;

        for (var p = 0; p < parts.Length; p++)
        {
            var foundIdx = -1;
            for (var i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Name, parts[p], StringComparison.OrdinalIgnoreCase))
                {
                    foundIdx = i;
                    break;
                }
            }

            if (foundIdx < 0)
                return false;

            if (p == parts.Length - 1)
            {
                parentPath = currentParentPath;
                siblings = list;
                index = foundIdx;
                return true;
            }

            currentParentPath = BuildPath(currentParentPath, list[foundIdx].Name);
            list = list[foundIdx].Subcategories;
        }

        return false;
    }

    private string? GetCanonicalPath(string path)
    {
        var parts = SplitPath(path);
        if (parts.Length == 0)
            return null;

        var list = _categories;
        string? canonical = null;

        for (var p = 0; p < parts.Length; p++)
        {
            MappingCategory? found = null;
            for (var i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Name, parts[p], StringComparison.OrdinalIgnoreCase))
                {
                    found = list[i];
                    break;
                }
            }

            if (found == null)
                return null;

            canonical = BuildPath(canonical, found.Name);
            list = found.Subcategories;
        }

        return canonical;
    }

    private static string[] SplitPath(string path)
    {
        return path.Split(PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static void CollectPaths(
        List<MappingCategory> categories,
        string? parentPath,
        string? displayPrefix,
        List<(string Path, string DisplayName, MappingCategory Category)> results)
    {
        for (var i = 0; i < categories.Count; i++)
        {
            var cat = categories[i];
            var path = BuildPath(parentPath, cat.Name);
            var display = string.IsNullOrEmpty(displayPrefix) ? cat.Name : $"{displayPrefix} / {cat.Name}";
            results.Add((path, display, cat));
            if (cat.Subcategories.Count > 0)
                CollectPaths(cat.Subcategories, path, display, results);
        }
    }

    private static bool SetSubcategoriesTileModeRecursive(MappingCategory parent, bool showInTileMode)
    {
        var changed = false;
        for (var i = 0; i < parent.Subcategories.Count; i++)
        {
            var sub = parent.Subcategories[i];
            if (sub.ShowInTileMode != showInTileMode)
            {
                sub.ShowInTileMode = showInTileMode;
                changed = true;
            }

            changed |= SetSubcategoriesTileModeRecursive(sub, showInTileMode);
        }

        return changed;
    }

    private static void SortByShowOrder(List<MappingCategory> categories)
    {
        // Stable sort by ShowOrder so ties preserve insertion order
        var ordered = categories
            .Select((cat, idx) => (cat, idx))
            .OrderBy(x => x.cat.ShowOrder)
            .ThenBy(x => x.idx)
            .Select(x => x.cat)
            .ToList();

        categories.Clear();
        categories.AddRange(ordered);
    }

    private static void NormalizeOrders(List<MappingCategory> categories)
    {
        for (var i = 0; i < categories.Count; i++)
        {
            categories[i].ShowOrder = i;
            if (categories[i].Subcategories.Count > 0)
                NormalizeOrders(categories[i].Subcategories);
        }
    }

    private void SeedDefaults(IPrototypeManager prototypes)
    {
        var allEntities = prototypes.EnumeratePrototypes<EntityPrototype>()
            .Where(e => !e.Abstract && !e.HideSpawnMenu)
            .ToList();
        var allTiles = prototypes.EnumeratePrototypes<ContentTileDefinition>()
            .Where(t => !t.Abstract && !t.EditorHidden)
            .ToList();

        static bool IsFloorStructure(EntityPrototype e)
        {
            // Exclude handheld items (e.g. CableHVStack, handheld pipe items, circuitboards, flatpacks)
            if (e.Components.ContainsKey("Item") &&
                !e.Components.ContainsKey("Cable") &&
                !e.Components.ContainsKey("PipeAppearance"))
            {
                return false;
            }

            if (e.ID.EndsWith("Circuitboard", StringComparison.OrdinalIgnoreCase) ||
                e.ID.EndsWith("Flatpack", StringComparison.OrdinalIgnoreCase) ||
                e.ID.EndsWith("Stack", StringComparison.OrdinalIgnoreCase) ||
                e.ID.EndsWith("Broken", StringComparison.OrdinalIgnoreCase) ||
                e.ID.EndsWith("Unfinished", StringComparison.OrdinalIgnoreCase) ||
                e.ID.StartsWith("Debug", StringComparison.OrdinalIgnoreCase))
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

        static List<MappingCategoryItem> Deduplicate(IEnumerable<MappingCategoryItem> items)
        {
            var dedup = new List<MappingCategoryItem>();
            var seen = new HashSet<MappingCategoryItem>();
            foreach (var item in items)
            {
                if (seen.Add(item))
                    dedup.Add(item);
            }

            return dedup;
        }

        IEnumerable<MappingCategoryItem> MatchEntities(Func<EntityPrototype, bool> predicate, params string[] pinnedFirst)
        {
            foreach (var id in pinnedFirst)
            {
                if (prototypes.TryIndex<EntityPrototype>(id, out var proto) && !proto.Abstract && !proto.HideSpawnMenu)
                    yield return new MappingCategoryItem(MappingCategoryItemKind.Entity, proto.ID);
            }

            foreach (var entity in allEntities.Where(predicate).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
                yield return new MappingCategoryItem(MappingCategoryItemKind.Entity, entity.ID);
        }

        IEnumerable<MappingCategoryItem> MatchTiles(Func<ContentTileDefinition, bool> predicate, params string[] pinnedFirst)
        {
            foreach (var id in pinnedFirst)
            {
                if (prototypes.TryIndex<ContentTileDefinition>(id, out var proto) && !proto.Abstract && !proto.EditorHidden)
                    yield return new MappingCategoryItem(MappingCategoryItemKind.Tile, proto.ID);
            }

            foreach (var tile in allTiles.Where(predicate).OrderBy(t => t.ID, StringComparer.OrdinalIgnoreCase))
                yield return new MappingCategoryItem(MappingCategoryItemKind.Tile, tile.ID);
        }

        MappingCategory MakeSub(string name, IEnumerable<MappingCategoryItem> items, bool tileMode = false)
        {
            return new MappingCategory(name, Deduplicate(items), showInTileMode: tileMode);
        }

        MappingCategory AddRoot(
            string name,
            List<MappingCategory>? subcategories = null,
            IEnumerable<MappingCategoryItem>? directItems = null,
            bool tileMode = false)
        {
            var cat = new MappingCategory(
                name,
                directItems != null ? Deduplicate(directItems) : new List<MappingCategoryItem>(),
                subcategories ?? new List<MappingCategory>(),
                showOrder: _categories.Count,
                showInTileMode: tileMode);
            _categories.Add(cat);
            return cat;
        }

        // =====================================================================
        // 1. Power (split into Cabling, Transformers, Generators, Chargers & Monitoring)
        // =====================================================================
        AddRoot("Power", new List<MappingCategory>
        {
            MakeSub("Cabling", MatchEntities(
                e => IsFloorStructure(e) && (
                    e.Components.ContainsKey("Cable") ||
                    HasAnyPrefix(e.ID,
                        "CableHV", "CableMV", "CableApc", "CableLV", "CableTerminal")),
                "CableHV", "CableMV", "CableApcExtension",
                "CableHVVertical", "CableMVVertical", "CableLVVertical",
                "CableTerminal")),

            MakeSub("Transformers", MatchEntities(
                e => IsFloorStructure(e) && (
                    e.Components.ContainsKey("Apc") ||
                    e.Components.ContainsKey("Smes") ||
                    HasAnyPrefix(e.ID, "SMES", "Substation", "APC")),
                "SMESBasic", "SMESAdvanced", "SubstationBasic", "SubstationWallBasic",
                "APCBasic", "APCHighCapacity", "APCSuperCapacity", "APCHyperCapacity")),

            MakeSub("Generators", MatchEntities(
                e => IsFloorStructure(e) &&
                     !e.Components.ContainsKey("Apc") &&
                     !e.Components.ContainsKey("Smes") &&
                     !HasAnyPrefix(e.ID, "SMES", "Substation", "APC", "Cable") && (
                         e.Components.ContainsKey("PowerSupplier") ||
                         HasAnyPrefix(e.ID,
                             "Generator", "PortableGenerator", "SolarPanel", "SolarTracker", "SolarAssembly",
                             "Teg", "Ame", "Singularity", "RadiationCollector",
                             "Tesla", "SupermatterCrystal", "SupermatterEmitter",
                             "ParticleAccelerator", "ContainmentFieldGenerator", "Emitter")),
                "GeneratorBasic", "GeneratorBasic15kW", "GeneratorWallmountBasic", "GeneratorWallmountAPU",
                "GeneratorRTG", "PortableGeneratorPacman", "PortableGeneratorSuperPacman",
                "SolarPanel", "SolarTracker", "TegCenter", "TegCirculator",
                "SupermatterCrystal", "SupermatterEmitter")),

            MakeSub("Chargers & Monitoring", MatchEntities(
                e => IsFloorStructure(e) && (
                    e.Components.ContainsKey("PowerMonitoringConsole") ||
                    HasAnyPrefix(e.ID,
                        "PowerCellRecharger", "PowerCageRecharger", "WeaponCapacitorRecharger",
                        "TurboItemRecharger", "WallWeaponCapacitorRecharger", "BorgCharger",
                        "OxydComputerPowerMonitoring", "OxydComputerSolarControl",
                        "ComputerPowerMonitoring", "ComputerSolarControl", "PowerSensor")),
                "PowerCellRecharger", "WeaponCapacitorRecharger", "WallWeaponCapacitorRecharger",
                "BorgCharger", "OxydComputerPowerMonitoring", "OxydComputerSolarControl")),
        });

        // =====================================================================
        // 2. Atmospherics (Gas Pipes, Pipe Devices [pipe-only], Atmos Machines, Canisters, Alarms & Monitoring)
        // =====================================================================
        static bool IsGasPipeOnly(EntityPrototype e)
        {
            return IsFloorStructure(e) &&
                   HasAnyPrefix(e.ID, "GasPipe") &&
                   !HasAnyPrefix(e.ID, "GasPipeSensor");
        }

        static bool IsAtmosPipeDevice(EntityPrototype e)
        {
            if (!IsFloorStructure(e) || IsGasPipeOnly(e))
                return false;

            // Strictly pipe-mounted inline/unary/binary/trinary devices — exclude machines, miners, canisters, alarms
            if (e.Components.ContainsKey("GasThermoMachine") ||
                e.Components.ContainsKey("GasMiner") ||
                HasAnyPrefix(e.ID,
                    "GasThermoMachine", "BaseGasCondenser", "GasCondenser", "GasMiner",
                    "GasCanister", "AirAlarm", "FireAlarm", "AirSensor",
                    "PortableScrubber", "SpaceHeater", "AtmosDeviceFan"))
            {
                return false;
            }

            return e.Components.ContainsKey("GasVentPump") ||
                   e.Components.ContainsKey("GasVentScrubber") ||
                   e.Components.ContainsKey("GasFilter") ||
                   e.Components.ContainsKey("GasMixer") ||
                   e.Components.ContainsKey("GasPressurePump") ||
                   e.Components.ContainsKey("GasVolumePump") ||
                   e.Components.ContainsKey("GasValve") ||
                   e.Components.ContainsKey("GasPipeSensor") ||
                   HasAnyPrefix(e.ID,
                       "GasVent", "GasPassiveVent", "GasOutletInjector", "GasDualPortVent",
                       "GasPressurePump", "GasVolumePump", "GasPressureRegulator", "GasPassiveGate",
                       "GasValve", "PressureControlledValve", "GasFilter", "GasMixer",
                       "GasPort", "GasPipeSensor", "HeatExchanger", "GasRecycler");
        }

        AddRoot("Atmospherics", new List<MappingCategory>
        {
            MakeSub("Gas Pipes", MatchEntities(
                IsGasPipeOnly,
                "GasPipeVertical", "GasPipeStraight", "GasPipeBend",
                "GasPipeTJunction", "GasPipeFourway", "GasPipeHalf", "GasPipeManifold")),

            MakeSub("Pipe Devices", MatchEntities(
                IsAtmosPipeDevice,
                "GasVentPump", "GasVentScrubber", "GasPassiveVent", "GasOutletInjector", "GasDualPortVentPump",
                "GasPressurePump", "GasVolumePump", "GasPressureRegulator", "GasPassiveGate",
                "GasValve", "PressureControlledValve", "GasFilter", "GasFilterFlipped",
                "GasMixer", "GasMixerFlipped", "GasPort", "GasPipeSensor",
                "HeatExchanger", "HeatExchangerBend", "GasRecycler")),

            MakeSub("Atmos Machines", MatchEntities(
                e => IsFloorStructure(e) && (
                    e.Components.ContainsKey("GasThermoMachine") ||
                    e.Components.ContainsKey("GasMiner") ||
                    HasAnyPrefix(e.ID,
                        "GasThermoMachine", "BaseGasCondenser", "GasCondenser",
                        "GasMiner", "PortableScrubber", "SpaceHeater", "AtmosDeviceFan")),
                "GasThermoMachineFreezer", "GasThermoMachineHeater",
                "GasThermoMachineHellfireFreezer", "GasThermoMachineHellfireHeater",
                "BaseGasCondenser", "GasMinerOxygen", "GasMinerNitrogen",
                "GasMinerCarbonDioxide", "GasMinerPlasma", "PortableScrubber",
                "SpaceHeater", "AtmosDeviceFanTiny", "AtmosDeviceFanDirectional")),

            MakeSub("Gas Canisters", MatchEntities(
                e => IsFloorStructure(e) && (
                    HasAnyPrefix(e.ID,
                        "GasCanister", "StorageCanister", "AirCanister",
                        "OxygenCanister", "LiquidOxygenCanister",
                        "NitrogenCanister", "LiquidNitrogenCanister",
                        "CarbonDioxideCanister", "LiquidCarbonDioxideCanister",
                        "PlasmaCanister", "TritiumCanister", "WaterVaporCanister",
                        "AmmoniaCanister", "NitrousOxideCanister", "FrezonCanister")),
                "AirCanister", "OxygenCanister", "NitrogenCanister",
                "CarbonDioxideCanister", "PlasmaCanister", "StorageCanister")),

            MakeSub("Alarms & Monitoring", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "AirAlarm", "FireAlarm", "AirSensor",
                    "OxydComputerAtmosMonitoring", "ComputerAtmosMonitoring", "ComputerSensorMonitoring"),
                "AirAlarm", "AirAlarmVox", "AirAlarmFreezer", "FireAlarm",
                "AirSensor", "AirSensorVox", "AirSensorFreezer",
                "OxydComputerAtmosMonitoring", "ComputerAtmosMonitoring")),
        });

        // =====================================================================
        // 3. Routing & Networks (Routers & Backbone, Servers, Computers & Workstations, Signals & Logic)
        // =====================================================================
        AddRoot("Routing & Networks", new List<MappingCategory>
        {
            MakeSub("Routers & Backbone", MatchEntities(
                e => IsFloorStructure(e) && (
                    e.Components.ContainsKey("NetworkRouter") ||
                    e.Components.ContainsKey("ZNetworkRiser") ||
                    HasAnyPrefix(e.ID,
                        "OxydStationNetworkRouter", "NetworkFiberRiser",
                        "HardwareDebuggingTerminal", "TelecomServer",
                        "SurveillanceCameraRouter", "SurveillanceCameraWirelessRouter")),
                "OxydStationNetworkRouter", "NetworkFiberRiser", "HardwareDebuggingTerminal",
                "TelecomServerFilled", "SurveillanceCameraRouterGeneral")),

            MakeSub("Servers", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "OxydBaseDataServer", "OxydStationManifestServer", "OxydStationRecordsServer",
                    "OxydStationNewsServer", "OxydGpsServer", "OxydResearchAndDevelopmentServer",
                    "CrewMonitoringServer", "ResearchAndDevelopmentServer"),
                "OxydBaseDataServer", "OxydStationManifestServer", "OxydStationRecordsServer",
                "OxydStationNewsServer", "OxydGpsServer", "OxydResearchAndDevelopmentServer")),

            MakeSub("Computers & Workstations", MatchEntities(
                e => IsFloorStructure(e) &&
                     !e.Components.ContainsKey("NetworkRouter") &&
                     !HasAnyPrefix(e.ID, "OxydBaseDataServer", "OxydStation", "OxydGpsServer", "OxydResearchAndDevelopmentServer") && (
                         e.Components.ContainsKey("OxydComputer") ||
                         HasAnyPrefix(e.ID, "OxydWorkstation", "OxydComputer")),
                "OxydWorkstationComputer", "OxydWorkstationComputerIdSlot", "OxydWorkstationComputerDualIdSlot",
                "OxydComputerComms", "OxydComputerId", "OxydComputerAlert")),

            MakeSub("Signals & Logic", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "SignalSwitch", "SignalButton", "ApcNetSwitch", "LockableButton",
                    "LogicGate", "EdgeDetector", "MemoryCell", "RandomGate", "PowerSensor"),
                "SignalSwitch", "SignalButton", "ApcNetSwitch",
                "LogicGateAnd", "LogicGateOr", "LogicGateXor", "EdgeDetector", "MemoryCell")),
        });

        // =====================================================================
        // 4. Oxyd Floors (Tile Mode ON! Includes Lattice + all Oxyd/Eris bordered floor families)
        // =====================================================================
        AddRoot("Oxyd Floors", new List<MappingCategory>
        {
            MakeSub("Structural & Lattice", MatchTiles(
                t => HasAnyPrefix(t.ID,
                    "Lattice", "Plating", "Underplating", "FloorHull", "FloorReinforced",
                    "OpenSpace", "StairwellOpen"),
                "Lattice", "Plating", "Underplating", "FloorHullReinforced",
                "FloorReinforced", "OpenSpace", "StairwellOpen"), tileMode: true),

            MakeSub("Steel & Tech", MatchTiles(
                t => HasAnyPrefix(t.ID,
                    "FloorSteel", "FloorTechMaint", "FloorErisSteel",
                    "FloorBlueCircuit", "FloorGreenCircuit", "FloorRedCircuit") &&
                     !string.Equals(t.ID, "FloorTechMaintDark", StringComparison.OrdinalIgnoreCase),
                "FloorSteel", "FloorSteelTech", "FloorSteelMono", "FloorSteelOrangeCorner",
                "FloorSteelBlueCorner", "FloorTechMaint2", "FloorTechMaintPanels",
                "FloorTechMaintCargo", "FloorTechMaintPerforated", "FloorErisSteelDanger"), tileMode: true),

            MakeSub("White Floors", MatchTiles(
                t => HasAnyPrefix(t.ID, "FloorWhite", "FloorErisWhite"),
                "FloorWhite", "FloorErisWhiteMono", "FloorErisWhiteTechfloor",
                "FloorErisWhitePanels", "FloorErisWhiteDanger"), tileMode: true),

            MakeSub("Dark Floors", MatchTiles(
                t => HasAnyPrefix(t.ID, "FloorDark", "FloorErisDark", "FloorTechMaintDark"),
                "FloorDark", "FloorErisDarkMono", "FloorTechMaintDark",
                "FloorErisDarkPanels", "FloorErisDarkDanger"), tileMode: true),

            MakeSub("Carpets & Decorative", MatchTiles(
                t => HasAnyPrefix(t.ID,
                    "FloorCarpet", "FloorBar", "FloorCafe", "FloorGold", "FloorSilver",
                    "FloorWood", "FloorLino", "FloorKitchen", "FloorFreezer",
                    "FloorErisCult", "FloorErisDerelict"),
                "FloorCarpet", "FloorCarpetBlack", "FloorCarpetBlue", "FloorCarpetTurquoise",
                "FloorCarpetPurple", "FloorCarpetOrange", "FloorWood", "FloorBar", "FloorCafe"), tileMode: true),

            MakeSub("Glass Floors", MatchTiles(
                t => HasAnyPrefix(t.ID, "FloorGlass", "FloorRGlass"),
                "FloorGlass", "FloorRGlass", "FloorGlassPlasma", "FloorGlassPlastitanium"), tileMode: true),
        }, tileMode: true);

        // =====================================================================
        // 5. Walls & Windows
        // =====================================================================
        AddRoot("Walls & Windows", new List<MappingCategory>
        {
            MakeSub("Walls & Cover", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "Wall", "Girder", "LowWallCover", "TallBarricadeCover", "Barricade"),
                "WallSolid", "WallSolidDiagonal", "WallReinforced", "WallReinforcedDiagonal",
                "WallPlastitanium", "WallShuttle", "Girder", "LowWallCover", "TallBarricadeCover")),

            MakeSub("Windows & Grilles", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "Window", "ReinforcedWindow", "PlasmaWindow", "PlastitaniumWindow",
                    "ShuttleWindow", "UraniumWindow", "RegalWindow", "Grille", "Railing", "Fence"),
                "ReinforcedWindow", "Window", "PlasmaWindow", "PlastitaniumWindow",
                "ShuttleWindow", "Grille", "Railing")),
        });

        // =====================================================================
        // 6. Doors & Airlocks
        // =====================================================================
        AddRoot("Doors & Airlocks", new List<MappingCategory>
        {
            MakeSub("Airlocks", MatchEntities(
                e => IsFloorStructure(e) && (
                    e.Components.ContainsKey("Airlock") ||
                    HasAnyPrefix(e.ID, "Airlock")) &&
                     !HasAnyPrefix(e.ID, "Windoor", "Firelock", "BlastDoor", "Shutter"),
                "Airlock", "AirlockGlass", "AirlockExternal", "AirlockExternalGlass",
                "AirlockCommand", "AirlockSecurity", "AirlockEngineering", "AirlockMedical", "AirlockScience")),

            MakeSub("Windoors & Firelocks", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID, "Windoor", "Firelock"),
                "Windoor", "WindoorSecure", "Firelock")),

            MakeSub("Blast Doors & Shutters", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID, "BlastDoor", "Shutter", "Door"),
                "BlastDoor", "Shutter")),
        });

        // =====================================================================
        // 7. Multi-Z & Vertical
        // =====================================================================
        var multiZOpenings = new List<MappingCategoryItem>();
        foreach (var tileId in new[] { "OpenSpace", "StairwellOpen", "Lattice" })
        {
            if (prototypes.HasIndex<ContentTileDefinition>(tileId))
                multiZOpenings.Add(new MappingCategoryItem(MappingCategoryItemKind.Tile, tileId));
        }

        multiZOpenings.AddRange(MatchEntities(
            e => IsFloorStructure(e) && HasAnyPrefix(e.ID, "ZLadder", "ZStair"),
            "ZLadder", "ZLadderUp", "ZLadderDown",
            "ZStairLower", "ZStairUpper", "ZStairStepUp", "ZStairStepDown"));

        AddRoot("Multi-Z & Vertical", new List<MappingCategory>
        {
            MakeSub("Openings, Ladders & Stairs", multiZOpenings),

            MakeSub("Vertical Risers", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "CableHVVertical", "CableMVVertical", "CableLVVertical",
                    "GasPipeVertical", "NetworkFiberRiser"),
                "CableHVVertical", "CableMVVertical", "CableLVVertical",
                "GasPipeVertical", "NetworkFiberRiser")),

            MakeSub("Vertical Cargo & Disposals", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "DisposalChute", "ConveyorRamp", "VerticalConveyor"),
                "DisposalChuteUp", "DisposalChuteDown", "DisposalChuteShaft",
                "ConveyorRamp", "VerticalConveyorUp", "VerticalConveyorDown")),
        });

        // =====================================================================
        // 8. Disposals & Logistics
        // =====================================================================
        AddRoot("Disposals & Logistics", new List<MappingCategory>
        {
            MakeSub("Disposal Pipes & Units", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "DisposalUnit", "MailingUnit", "DisposalPipe", "DisposalBend",
                    "DisposalJunction", "DisposalYJunction", "DisposalXJunction",
                    "DisposalRouter", "DisposalSignalRouter", "DisposalTagger",
                    "DisposalSignaller", "DisposalTrunk", "DisposalChute"),
                "DisposalUnit", "MailingUnit", "DisposalPipe", "DisposalBend",
                "DisposalJunction", "DisposalYJunction", "DisposalRouter", "DisposalTagger", "DisposalTrunk")),

            MakeSub("Conveyors & Cargo", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "ConveyorBelt", "ConveyorSwitch", "ConveyorRamp", "VerticalConveyor",
                    "CargoPallet", "OreSilo", "OreProcessor", "MaterialSilo", "SalvageMagnet",
                    "Crate", "ComputerCargo", "OxydComputerCargoOrders",
                    "LockerQuarterMaster", "LockerSalvage", "VendingMachineSalvage"),
                "ConveyorBelt", "ConveyorSwitch", "CargoPallet", "OreSilo",
                "OxydComputerCargoOrders")),
        });

        // =====================================================================
        // 9. Ships & Shuttles
        // =====================================================================
        AddRoot("Ships & Shuttles", new List<MappingCategory>
        {
            MakeSub("Propulsion & Flight", MatchEntities(
                e => IsFloorStructure(e) && (
                    e.Components.ContainsKey("Thruster") ||
                    HasAnyPrefix(e.ID,
                        "Thruster", "Gyroscope", "StationAnchor", "ChairPilot",
                        "ComputerShuttle", "ComputerRadar")),
                "Thruster", "ThrusterLarge", "Gyroscope", "StationAnchor", "ChairPilot")),

            MakeSub("Ship Weapons & Hull", MatchEntities(
                e => IsFloorStructure(e) && (
                    e.Components.ContainsKey("ShipWeaponMount") ||
                    HasAnyPrefix(e.ID,
                        "ShipWeapon", "ComputerShipWeapons", "WallShuttle", "ShuttleWindow")),
                "ComputerShipWeaponsMultiZ", "ShipWeaponDorsalRailgun",
                "ShipWeaponBroadsideAutocannon", "ShipWeaponVentralTurret",
                "WallShuttle", "ShuttleWindow")),
        });

        // =====================================================================
        // 10. Departments
        // =====================================================================
        AddRoot("Departments", new List<MappingCategory>
        {
            MakeSub("Engineering", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "Autolathe", "Protolathe", "MachineFrame", "GravityGenerator",
                    "ClosetTool", "LockerElectrical", "LockerEngineer", "LockerAtmospheric"))),

            MakeSub("Medical", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "CryoPod", "CloningPod", "ChemMaster", "ChemDispenser", "BiomassReclaimer",
                    "DiseaseDiagnoser", "Vaccinator", "MachineCentrifuge", "MachineElectrolysisUnit",
                    "MedicalBed", "StasisBed", "OperatingTable", "Medibot",
                    "VendingMachineChem", "VendingMachineMedi",
                    "LockerMedicine", "LockerMedical", "LockerParamedic", "LockerChiefMedical",
                    "BodyScanner", "MedicalScanner", "Morgue",
                    "OxydComputerMedicalRecords", "OxydComputerCrewMonitoring", "OxydComputerCloningConsole"))),

            MakeSub("Security", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "SurveillanceCamera", "WeaponTurret", "Flasher", "BrigTimer",
                    "ComputerCriminalRecords", "ComputerSurveillance",
                    "OxydComputerCriminalRecords", "OxydComputerSurveillanceCameraMonitor",
                    "LockerSecurity", "LockerWarden", "LockerHeadOfSecurity",
                    "LockerDetective", "LockerArmory", "VendingMachineSec", "WeaponRack"))),

            MakeSub("Research", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "OxydComputerResearchAndDevelopment", "OxydComputerAnalysisConsole",
                    "OxydComputerRoboticsControl", "ComputerResearchAndDevelopment",
                    "MachineAnomaly", "MachineArtifact", "Protolathe", "CircuitImprinter",
                    "MaterialReclaimer", "ExosuitFabricator", "ComputerRobotics",
                    "LockerScientist", "LockerResearchDirector", "VendingMachineRobotics"))),

            MakeSub("Service", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "HydroponicsTray", "HydroponicsSoil", "Kitchen", "Microwave", "ReagentGrinder",
                    "BoozeDispenser", "SodaDispenser", "VendingMachine", "Sink", "Toilet", "Shower",
                    "Urinal", "Jukebox", "Arcade", "Altar", "Podium",
                    "LockerChef", "LockerBartender", "LockerBotanist", "LockerJanitor",
                    "LockerChaplain", "LockerService"))),
        });

        // =====================================================================
        // 11. Lighting & Signage
        // =====================================================================
        AddRoot("Lighting & Signage", new List<MappingCategory>
        {
            MakeSub("Lights & Switches", MatchEntities(
                e => IsFloorStructure(e) && (
                    HasAnyPrefix(e.ID,
                        "Poweredlight", "PoweredSmallLight", "PoweredLight", "WallLight",
                        "EmergencyLight", "LightSwitch") ||
                    HasAnyToken(e.ID, "LightFixture")),
                "Poweredlight", "PoweredSmallLight", "EmergencyLight", "LightSwitch")),

            MakeSub("Signs, Posters & Beacons", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "Sign", "DirectionalSign", "Plaque", "Poster", "Beacon"))),
        });

        // =====================================================================
        // 12. Furniture & Storage
        // =====================================================================
        AddRoot("Furniture & Storage", new List<MappingCategory>
        {
            MakeSub("Tables & Seating", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "Table", "Counter", "Chair", "Stool", "Bench", "Couch", "Bed"))),

            MakeSub("Lockers, Racks & Cabinets", MatchEntities(
                e => IsFloorStructure(e) && HasAnyPrefix(e.ID,
                    "Locker", "Closet", "Rack", "Shelf", "FilingCabinet", "Bookcase", "Safe"))),
        });

        NormalizeOrders(_categories);
    }
}
