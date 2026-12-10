using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// Always-run service provider program for <c>DownloadService</c> on Data Servers.
/// Allows administrators to toggle the download service, toggle which files are published,
/// and configure required download access tags based on their currently authenticated access.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class DownloadServerProgramComponent : Component
{
    [DataField]
    public string SelectedFilePath = string.Empty;

    [DataField]
    public string StatusMessage = "Ready";

    public EntityUid? LastActor;
}

[Serializable, NetSerializable]
public sealed class DownloadServerFileEntryDto
{
    public string FilePath { get; }
    public string Title { get; }
    public string Category { get; }
    public int SizeBytes { get; }
    public bool IsAvailable { get; }
    public List<string> RequiredAccessTags { get; }
    public List<string> RequiredAccessLabels { get; }

    public DownloadServerFileEntryDto(
        string filePath,
        string title,
        string category,
        int sizeBytes,
        bool isAvailable,
        List<string> requiredAccessTags,
        List<string> requiredAccessLabels)
    {
        FilePath = filePath;
        Title = title;
        Category = category;
        SizeBytes = sizeBytes;
        IsAvailable = isAvailable;
        RequiredAccessTags = requiredAccessTags;
        RequiredAccessLabels = requiredAccessLabels;
    }
}

[Serializable, NetSerializable]
public sealed class DownloadServerAccessTagDto
{
    public string TagId { get; }
    public string DisplayName { get; }

    public DownloadServerAccessTagDto(string tagId, string displayName)
    {
        TagId = tagId;
        DisplayName = displayName;
    }
}

[Serializable, NetSerializable]
public sealed class DownloadServerUiState : BoundUserInterfaceState
{
    public bool IsSupportedServer { get; }
    public bool ServiceEnabled { get; }
    public string SelectedFilePath { get; }
    public List<DownloadServerAccessTagDto> AuthedAccessTags { get; }
    public List<DownloadServerFileEntryDto> Files { get; }
    public string StatusMessage { get; }

    public DownloadServerUiState(
        bool isSupportedServer,
        bool serviceEnabled,
        string selectedFilePath,
        List<DownloadServerAccessTagDto> authedAccessTags,
        List<DownloadServerFileEntryDto> files,
        string statusMessage)
    {
        IsSupportedServer = isSupportedServer;
        ServiceEnabled = serviceEnabled;
        SelectedFilePath = selectedFilePath;
        AuthedAccessTags = authedAccessTags;
        Files = files;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum DownloadServerAction : byte
{
    Refresh,
    ToggleService,
    SelectFile,
    ToggleFileAvailable,
    ToggleFileAccessTag,
    ClearFileAccess
}

[Serializable, NetSerializable]
public sealed class DownloadServerActionMessage : BoundUserInterfaceMessage
{
    public DownloadServerAction Action { get; }
    public string FilePath { get; }
    public string TagId { get; }

    public DownloadServerActionMessage(
        DownloadServerAction action,
        string filePath = "",
        string tagId = "")
    {
        Action = action;
        FilePath = filePath;
        TagId = tagId;
    }
}
