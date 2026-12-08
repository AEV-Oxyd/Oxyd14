using Content.Shared._Oxyd.Economy;

namespace Content.Server._Oxyd.Economy;

/// <summary>
/// The round's banking server (Eris station accounts database). One singleton entity per round:
/// holds every money account so the economy runs from entity state instead of system fields.
/// </summary>
[RegisterComponent, Access(typeof(OxydEconomySystem))]
public sealed partial class OxydBankingServerComponent : Component
{
    /// <summary>Department accounts opened when the server starts.</summary>
    [DataField]
    public List<OxydDepartmentAccountEntry> Departments = new();

    [DataField]
    public int FirstAccountNumber = 111111;

    /// <summary>Optional payday interval override; null uses <see cref="OxydEconomyConfigPrototype.PaydayIntervalMinutes"/>.</summary>
    [DataField]
    public TimeSpan? PaydayInterval;

    [ViewVariables]
    public Dictionary<int, OxydMoneyAccountData> Accounts = new();

    /// <summary>Deferred spawn PIN messages waiting for <c>PlayerSpawnCompleteEvent</c>.</summary>
    [ViewVariables]
    public Dictionary<EntityUid, string> PendingPinMessages = new();

    /// <summary>Cached list of active (non-suspended) accounts for ATM directory states.</summary>
    [ViewVariables]
    public List<OxydAtmAccountEntry> CachedAtmDirectory = new();

    [ViewVariables]
    public bool AtmDirectoryDirty = true;

    [ViewVariables]
    public int NextAccountNumber;

    [ViewVariables]
    public TimeSpan NextPayday;
}

/// <summary>One department account opened by the banking server.</summary>
[DataDefinition]
public sealed partial class OxydDepartmentAccountEntry
{
    /// <summary>Department id, matching job <c>employer</c> strings.</summary>
    [DataField(required: true)]
    public string Id = string.Empty;

    [DataField]
    public string? Name;

    [DataField]
    public int StartingBalance;

    /// <summary>Department that pays this one's retainer each payday.</summary>
    [DataField]
    public string? Employer;

    [DataField]
    public int Wage;
}
