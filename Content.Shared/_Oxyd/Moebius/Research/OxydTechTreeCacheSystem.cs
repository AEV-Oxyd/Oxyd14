using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Moebius.Research;

/// <summary>
/// Caches <see cref="OxydTechTreePrototype"/> and <see cref="OxydTechNodePrototype"/>
/// graphs in shared code and rebuilds them only on prototype reload, avoiding
/// per-push reconstruction and prototype serialization over the network.
/// </summary>
public sealed partial class OxydTechTreeCacheSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _proto = default!;

    private List<OxydTechTreePrototype> _trees = new();
    private Dictionary<string, IReadOnlyList<OxydTechNodePrototype>> _nodesByTree = new();
    private Dictionary<string, OxydTechNodePrototype> _nodesById = new();

    public IReadOnlyList<OxydTechTreePrototype> Trees => _trees;
    public IReadOnlyDictionary<string, IReadOnlyList<OxydTechNodePrototype>> NodesByTree => _nodesByTree;
    public IReadOnlyDictionary<string, OxydTechNodePrototype> NodesById => _nodesById;

    public override void Initialize()
    {
        base.Initialize();
        Rebuild();
    }

    [SubscribeLocalEvent]
    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<OxydTechTreePrototype>() || args.WasModified<OxydTechNodePrototype>())
            Rebuild();
    }

    public IReadOnlyList<OxydTechNodePrototype> GetNodes(string treeId)
    {
        return _nodesByTree.TryGetValue(treeId, out var list)
            ? list
            : Array.Empty<OxydTechNodePrototype>();
    }

    private void Rebuild()
    {
        var trees = new List<OxydTechTreePrototype>();
        foreach (var tree in _proto.EnumeratePrototypes<OxydTechTreePrototype>())
            trees.Add(tree);
        trees.Sort((a, b) => string.Compare(Loc.GetString(a.Name), Loc.GetString(b.Name), StringComparison.Ordinal));
        _trees = trees;

        var byId = new Dictionary<string, OxydTechNodePrototype>();
        var grouped = new Dictionary<string, List<OxydTechNodePrototype>>();
        foreach (var node in _proto.EnumeratePrototypes<OxydTechNodePrototype>())
        {
            byId[node.ID] = node;
            if (!grouped.TryGetValue(node.Tree.Id, out var list))
            {
                list = new List<OxydTechNodePrototype>();
                grouped[node.Tree.Id] = list;
            }
            list.Add(node);
        }

        var byTree = new Dictionary<string, IReadOnlyList<OxydTechNodePrototype>>(grouped.Count);
        foreach (var (treeId, list) in grouped)
        {
            list.Sort((a, b) => a.Cost != b.Cost
                ? a.Cost - b.Cost
                : string.Compare(Loc.GetString(a.Name), Loc.GetString(b.Name), StringComparison.Ordinal));
            byTree[treeId] = list;
        }

        _nodesById = byId;
        _nodesByTree = byTree;
    }
}
