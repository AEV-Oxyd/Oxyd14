using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.ZLevels.Events;

/// <summary>
/// Client-to-server request from Mapping Mode (or admin mapper hotkeys) to move vertically by <see cref="DeltaZ"/>.
/// </summary>
[Serializable, NetSerializable]
public sealed class MappingMoveZLevelRequestEvent(int deltaZ) : EntityEventArgs
{
    public int DeltaZ = deltaZ;
}

/// <summary>
/// Client-to-server request from Mapping Mode to expand the current (or specified) grid upward or downward by 1 deck.
/// </summary>
[Serializable, NetSerializable]
public sealed class MappingExpandGridZLevelRequestEvent(int deltaZ, NetEntity? targetGrid = null) : EntityEventArgs
{
    public int DeltaZ = deltaZ;
    public NetEntity? TargetGrid = targetGrid;
}
