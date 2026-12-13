using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared.Chemistry;
using Robust.Shared.GameStates;
using Robust.Shared.Maths;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

[RegisterComponent, NetworkedComponent]
public sealed partial class ChemDispenserProgramComponent : Component
{
    [DataField]
    public bool HasTelemetry;

    [DataField]
    public int DispenseAmount = (int) ReagentDispenserDispenseAmount.U10;

    [DataField]
    public string? OutputContainerName;

    [DataField]
    public float OutputVolume;

    [DataField]
    public float OutputMaxVolume;

    [DataField]
    public List<ChemReagentEntryDto> OutputReagents = new();

    [DataField]
    public List<ChemDispenserInventoryItemDto> Inventory = new();

    [DataField]
    public string StatusMessage = "Awaiting telemetry from Chemical Dispenser...";
}

[RegisterComponent, NetworkedComponent]
public sealed partial class ChemRecipeCreatorProgramComponent : Component
{
    [DataField]
    public string LoadedFilePath = string.Empty;

    [DataField]
    public List<ChemDispenserInventoryItemDto> DispenserInventory = new();

    [DataField]
    public string StatusMessage = "Create or edit .chemrecipe automation files.";
}

[Serializable, NetSerializable, DataDefinition]
public sealed partial class ChemReagentEntryDto
{
    [DataField]
    public string ReagentId = string.Empty;

    [DataField]
    public string Name = string.Empty;

    [DataField]
    public float Quantity;

    public ChemReagentEntryDto()
    {
    }

    public ChemReagentEntryDto(string reagentId, string name, float quantity)
    {
        ReagentId = reagentId;
        Name = name;
        Quantity = quantity;
    }
}

[Serializable, NetSerializable, DataDefinition]
public sealed partial class ChemDispenserInventoryItemDto
{
    [DataField]
    public string StorageLocationKey = string.Empty;

    [DataField]
    public string ReagentLabel = string.Empty;

    [DataField]
    public string ReagentId = string.Empty;

    [DataField]
    public float Quantity;

    [DataField]
    public Color Color = Color.White;

    public ChemDispenserInventoryItemDto()
    {
    }

    public ChemDispenserInventoryItemDto(
        string storageLocationKey,
        string reagentLabel,
        string reagentId,
        float quantity,
        Color color)
    {
        StorageLocationKey = storageLocationKey;
        ReagentLabel = reagentLabel;
        ReagentId = reagentId;
        Quantity = quantity;
        Color = color;
    }
}

[Serializable, NetSerializable]
public sealed class ChemRecipeSummaryDto
{
    public string FilePath { get; }
    public string RecipeName { get; }
    public List<ChemRecipeStep> Steps { get; }
    public bool FromDisk { get; }

    public ChemRecipeSummaryDto(string filePath, string recipeName, List<ChemRecipeStep> steps, bool fromDisk)
    {
        FilePath = filePath;
        RecipeName = recipeName;
        Steps = steps;
        FromDisk = fromDisk;
    }
}

[Serializable, NetSerializable]
public sealed class ChemDispenserUiState : BoundUserInterfaceState
{
    public bool HasTelemetry { get; }
    public int DispenseAmount { get; }
    public string? OutputContainerName { get; }
    public float OutputVolume { get; }
    public float OutputMaxVolume { get; }
    public List<ChemReagentEntryDto> OutputReagents { get; }
    public List<ChemDispenserInventoryItemDto> Inventory { get; }
    public List<ChemRecipeSummaryDto> Recipes { get; }
    public string StatusMessage { get; }

    public ChemDispenserUiState(
        bool hasTelemetry,
        int dispenseAmount,
        string? outputContainerName,
        float outputVolume,
        float outputMaxVolume,
        List<ChemReagentEntryDto> outputReagents,
        List<ChemDispenserInventoryItemDto> inventory,
        List<ChemRecipeSummaryDto> recipes,
        string statusMessage = "")
    {
        HasTelemetry = hasTelemetry;
        DispenseAmount = dispenseAmount;
        OutputContainerName = outputContainerName;
        OutputVolume = outputVolume;
        OutputMaxVolume = outputMaxVolume;
        OutputReagents = outputReagents;
        Inventory = inventory;
        Recipes = recipes;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum ChemDispenserAction : byte
{
    Refresh,
    SetAmount,
    Dispense,
    EjectJug,
    EjectBeaker,
    ClearBeaker,
    ExecuteRecipe,
    OpenRecipeCreator
}

[Serializable, NetSerializable]
public sealed class ChemDispenserActionMessage : BoundUserInterfaceMessage
{
    public ChemDispenserAction Action { get; }
    public string Argument { get; }
    public int Amount { get; }

    public ChemDispenserActionMessage(ChemDispenserAction action, string argument = "", int amount = 0)
    {
        Action = action;
        Argument = argument;
        Amount = amount;
    }
}

[Serializable, NetSerializable]
public sealed class ChemRecipeCreatorUiState : BoundUserInterfaceState
{
    public List<ChemRecipeSummaryDto> SavedRecipes { get; }
    public List<ChemDispenserInventoryItemDto> AvailableCartridges { get; }
    public string LoadedFilePath { get; }
    public string StatusMessage { get; }

    public ChemRecipeCreatorUiState(
        List<ChemRecipeSummaryDto> savedRecipes,
        List<ChemDispenserInventoryItemDto> availableCartridges,
        string loadedFilePath = "",
        string statusMessage = "")
    {
        SavedRecipes = savedRecipes;
        AvailableCartridges = availableCartridges;
        LoadedFilePath = loadedFilePath;
        StatusMessage = statusMessage;
    }
}

[Serializable, NetSerializable]
public enum ChemRecipeCreatorAction : byte
{
    Refresh,
    SaveRecipe,
    DeleteRecipe,
    ReturnToDispenser
}

[Serializable, NetSerializable]
public sealed class ChemRecipeCreatorActionMessage : BoundUserInterfaceMessage
{
    public ChemRecipeCreatorAction Action { get; }
    public string FilePath { get; }
    public string RecipeName { get; }
    public List<ChemRecipeStep> Steps { get; }

    public ChemRecipeCreatorActionMessage(
        ChemRecipeCreatorAction action,
        string filePath = "",
        string recipeName = "",
        List<ChemRecipeStep>? steps = null)
    {
        Action = action;
        FilePath = filePath;
        RecipeName = recipeName;
        Steps = steps ?? new List<ChemRecipeStep>();
    }
}
