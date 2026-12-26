using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Nullspace singleton-like tracker representing a vertical stack of Z-level maps.
/// Globally PVS-overridden on the server so clients always know the Z-stack topology.
/// Derived lookups (<see cref="DepthByMap"/>, <see cref="SortedZLevels"/>, <see cref="MinDepth"/>, <see cref="MaxDepth"/>)
/// are reconstructed locally from <see cref="ZLevels"/> without redundant networking.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(raiseAfterAutoHandleState: true)]
public sealed partial class ZMapNetworkComponent : Component
{
    /// <summary>
    /// Authoritative mapping from integer Z-depth to map entity UID.
    /// </summary>
    [DataField, AutoNetworkedField]
    public Dictionary<int, EntityUid> ZLevels = new();

    /// <summary>
    /// Derived reverse lookup from map entity UID to integer Z-depth.
    /// </summary>
    [ViewVariables]
    public readonly Dictionary<EntityUid, int> DepthByMap = new();

    /// <summary>
    /// Derived dense array indexed by (depth - MinDepth) for O(1) depth queries.
    /// </summary>
    [ViewVariables]
    public readonly List<EntityUid?> SortedZLevels = new();

    [ViewVariables]
    public int MinDepth;

    [ViewVariables]
    public int MaxDepth;

    /// <summary>
    /// Rebuilds derived local caches from <see cref="ZLevels"/>.
    /// </summary>
    public void RebuildDerivedCaches()
    {
        DepthByMap.Clear();
        SortedZLevels.Clear();

        if (ZLevels.Count == 0)
        {
            MinDepth = 0;
            MaxDepth = 0;
            return;
        }

        var min = int.MaxValue;
        var max = int.MinValue;

        foreach (var (depth, mapUid) in ZLevels)
        {
            DepthByMap[mapUid] = depth;
            if (depth < min)
                min = depth;
            if (depth > max)
                max = depth;
        }

        MinDepth = min;
        MaxDepth = max;

        var count = max - min + 1;
        SortedZLevels.Capacity = Math.Max(SortedZLevels.Capacity, count);
        for (var i = 0; i < count; i++)
        {
            SortedZLevels.Add(null);
        }

        foreach (var (depth, mapUid) in ZLevels)
        {
            SortedZLevels[depth - min] = mapUid;
        }
    }

    public bool TryGetMapAtDepth(int depth, out EntityUid mapUid)
    {
        if (SortedZLevels.Count > 0 && depth >= MinDepth && depth <= MaxDepth)
        {
            var candidate = SortedZLevels[depth - MinDepth];
            if (candidate != null)
            {
                mapUid = candidate.Value;
                return true;
            }
        }

        return ZLevels.TryGetValue(depth, out mapUid);
    }
}
