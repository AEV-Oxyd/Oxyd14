using Content.Shared.Chemistry;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

[RegisterComponent, NetworkedComponent]
public sealed partial class ChemMasterProgramComponent : Component
{
    [DataField]
    public bool HasTelemetry;

    [DataField]
    public ChemMasterMode Mode = ChemMasterMode.Transfer;

    [DataField]
    public ChemMasterSortingType SortingType = ChemMasterSortingType.None;

    [DataField]
    public ChemMasterDrawSource DrawSource = ChemMasterDrawSource.Internal;

    [DataField]
    public uint PillType;

    [DataField]
    public uint PillDosageLimit = 20;

    [DataField]
    public float BufferVolume;

    [DataField]
    public List<ChemReagentEntryDto> BufferReagents = new();

    [DataField]
    public string? InputContainerName;

    [DataField]
    public float InputVolume;

    [DataField]
    public float InputMaxVolume;

    [DataField]
    public List<ChemReagentEntryDto> InputReagents = new();

    [DataField]
    public string? OutputContainerName;

    [DataField]
    public float OutputVolume;

    [DataField]
    public float OutputMaxVolume;

    [DataField]
    public bool OutputHoldsReagents;

    [DataField]
    public bool OutputHoldsEntities;

    [DataField]
    public bool OutputIsSyringe;

    [DataField]
    public List<ChemReagentEntryDto> OutputReagents = new();

    [DataField]
    public List<string> OutputEntities = new();

    [DataField]
    public string StatusMessage = "Awaiting telemetry from ChemMaster...";
}

[RegisterComponent, NetworkedComponent]
public sealed partial class ChemMixerProgramComponent : Component
{
    [DataField]
    public bool HasTelemetry;

    [DataField]
    public uint PillType;

    [DataField]
    public uint PillDosageLimit = 20;

    [DataField]
    public List<ChemReagentEntryDto> BufferReagents = new();

    [DataField]
    public List<ChemReagentEntryDto> InputReagents = new();

    [DataField]
    public string? OutputContainerName;

    [DataField]
    public float OutputVolume;

    [DataField]
    public float OutputMaxVolume;

    [DataField]
    public bool OutputHoldsReagents;

    [DataField]
    public bool OutputHoldsEntities;

    [DataField]
    public bool OutputIsSyringe;

    [DataField]
    public string StatusMessage = "Configure chem combination and output form.";
}

[Serializable, NetSerializable]
public sealed class ChemMasterUiState : BoundUserInterfaceState
{
    public bool HasTelemetry { get; }
    public ChemMasterMode Mode { get; }
    public ChemMasterSortingType SortingType { get; }
    public ChemMasterDrawSource DrawSource { get; }
    public uint PillType { get; }
    public uint PillDosageLimit { get; }
    public float BufferVolume { get; }
    public List<ChemReagentEntryDto> BufferReagents { get; }
    public string? InputContainerName { get; }
    public float InputVolume { get; }
    public float InputMaxVolume { get; }
    public List<ChemReagentEntryDto> InputReagents { get; }
    public string? OutputContainerName { get; }
    public float OutputVolume { get; }
    public float OutputMaxVolume { get; }
    public bool OutputHoldsReagents { get; }
    public bool OutputHoldsEntities { get; }
    public bool OutputIsSyringe { get; }
    public List<ChemReagentEntryDto> OutputReagents { get; }
    public List<string> OutputEntities { get; }
    public string StatusMessage { get; }

    public ChemMasterUiState(
        bool hasTelemetry,
        ChemMasterMode mode,
        ChemMasterSortingType sortingType,
        ChemMasterDrawSource drawSource,
        uint pillType,
        uint pillDosageLimit,
        float bufferVolume,
        List<ChemReagentEntryDto> bufferReagents,
        string? inputContainerName,
        float inputVolume,
        float inputMaxVolume,
        List<ChemReagentEntryDto> inputReagents,
        string? outputContainerName,
        float outputVolume,
        float outputMaxVolume,
        bool outputHoldsReagents,
        bool outputHoldsEntities,
        bool outputIsSyringe,
        List<ChemReagentEntryDto> outputReagents,
        List<string> outputEntities,
        string statusMessage = "")
    {
        HasTelemetry = hasTelemetry;
        Mode = mode;
        SortingType = sortingType;
        DrawSource = drawSource;
        PillType = pillType;
        PillDosageLimit = pillDosageLimit;
        BufferVolume = bufferVolume;
        BufferReagents = bufferReagents;
        InputContainerName = inputContainerName;
        InputVolume = inputVolume;
        InputMaxVolume = inputMaxVolume;
        InputReagents = inputReagents;
        OutputContainerName = outputContainerName;
        OutputVolume = outputVolume;
        OutputMaxVolume = outputMaxVolume;
        OutputHoldsReagents = outputHoldsReagents;
        OutputHoldsEntities = outputHoldsEntities;
        OutputIsSyringe = outputIsSyringe;
        OutputReagents = outputReagents;
        OutputEntities = outputEntities;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum ChemMasterAction : byte
{
    Refresh,
    SetMode,
    CycleSort,
    SetPillType,
    SetDrawSource,
    ReagentAction,
    EjectInput,
    EjectOutput,
    CreatePills,
    OutputBottle,
    OutputSyringe,
    OpenMixer
}

[Serializable, NetSerializable]
public sealed class ChemMasterActionMessage : BoundUserInterfaceMessage
{
    public ChemMasterAction Action { get; }
    public string ReagentId { get; }
    public int Amount { get; }
    public bool FromBuffer { get; }
    public uint Dosage { get; }
    public uint Count { get; }
    public string Label { get; }

    public ChemMasterActionMessage(
        ChemMasterAction action,
        string reagentId = "",
        int amount = 0,
        bool fromBuffer = false,
        uint dosage = 0,
        uint count = 0,
        string label = "")
    {
        Action = action;
        ReagentId = reagentId;
        Amount = amount;
        FromBuffer = fromBuffer;
        Dosage = dosage;
        Count = count;
        Label = label;
    }
}

[Serializable, NetSerializable]
public enum ChemMixerOutputForm : byte
{
    Pill,
    Bottle,
    Syringe
}

[Serializable, NetSerializable]
public enum ChemMixerSourceMode : byte
{
    Buffer,
    InputBeaker,
    AllAvailable
}

[Serializable, NetSerializable, DataDefinition]
public sealed partial class ChemMixerIngredientDto
{
    [DataField]
    public string ReagentId = string.Empty;

    [DataField]
    public float Amount = 5f;

    public ChemMixerIngredientDto()
    {
    }

    public ChemMixerIngredientDto(string reagentId, float amount)
    {
        ReagentId = reagentId;
        Amount = Math.Max(0.1f, amount);
    }
}

[Serializable, NetSerializable]
public sealed class ChemMixerUiState : BoundUserInterfaceState
{
    public bool HasTelemetry { get; }
    public List<ChemReagentEntryDto> BufferReagents { get; }
    public List<ChemReagentEntryDto> InputReagents { get; }
    public List<ChemRecipeSummaryDto> SavedRecipes { get; }
    public uint PillType { get; }
    public uint PillDosageLimit { get; }
    public string? OutputContainerName { get; }
    public float OutputVolume { get; }
    public float OutputMaxVolume { get; }
    public bool OutputHoldsReagents { get; }
    public bool OutputHoldsEntities { get; }
    public bool OutputIsSyringe { get; }
    public string StatusMessage { get; }

    public ChemMixerUiState(
        bool hasTelemetry,
        List<ChemReagentEntryDto> bufferReagents,
        List<ChemReagentEntryDto> inputReagents,
        List<ChemRecipeSummaryDto> savedRecipes,
        uint pillType,
        uint pillDosageLimit,
        string? outputContainerName,
        float outputVolume,
        float outputMaxVolume,
        bool outputHoldsReagents,
        bool outputHoldsEntities,
        bool outputIsSyringe,
        string statusMessage = "")
    {
        HasTelemetry = hasTelemetry;
        BufferReagents = bufferReagents;
        InputReagents = inputReagents;
        SavedRecipes = savedRecipes;
        PillType = pillType;
        PillDosageLimit = pillDosageLimit;
        OutputContainerName = outputContainerName;
        OutputVolume = outputVolume;
        OutputMaxVolume = outputMaxVolume;
        OutputHoldsReagents = outputHoldsReagents;
        OutputHoldsEntities = outputHoldsEntities;
        OutputIsSyringe = outputIsSyringe;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum ChemMixerAction : byte
{
    Refresh,
    MixCombine,
    ReturnToChemMaster
}

[Serializable, NetSerializable]
public sealed class ChemMixerActionMessage : BoundUserInterfaceMessage
{
    public ChemMixerAction Action { get; }
    public List<ChemMixerIngredientDto> Ingredients { get; }
    public ChemMixerOutputForm OutputForm { get; }
    public ChemMixerSourceMode SourceMode { get; }
    public bool UseAllAvailable { get; }
    public int BatchCount { get; }
    public uint PillType { get; }
    public string Label { get; }

    public ChemMixerActionMessage(
        ChemMixerAction action,
        List<ChemMixerIngredientDto>? ingredients = null,
        ChemMixerOutputForm outputForm = ChemMixerOutputForm.Pill,
        ChemMixerSourceMode sourceMode = ChemMixerSourceMode.AllAvailable,
        bool useAllAvailable = true,
        int batchCount = 1,
        uint pillType = 0,
        string label = "")
    {
        Action = action;
        Ingredients = ingredients ?? new List<ChemMixerIngredientDto>();
        OutputForm = outputForm;
        SourceMode = sourceMode;
        UseAllAvailable = useAllAvailable;
        BatchCount = Math.Max(1, batchCount);
        PillType = pillType;
        Label = label;
    }
}
