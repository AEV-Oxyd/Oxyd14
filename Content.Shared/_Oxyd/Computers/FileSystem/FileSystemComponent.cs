using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Computers.FileSystem;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class FileSystemComponent : Component
{
    [DataField]
    public Dictionary<string, VirtualFile> Files = new();

    [DataField]
    public int MaxStorageBytes = 1048576; // 1 MB default

    [AutoNetworkedField, ViewVariables]
    public int UsedStorageBytes = 0;

    [ViewVariables]
    public string? LogHeader;

    [ViewVariables]
    public Queue<string>? LogEntries;
}
