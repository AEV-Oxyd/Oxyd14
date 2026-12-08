using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Economy;

/// <summary>Round-scoped money account (Eris /datum/money_account). Identified purely by number + PIN.</summary>
[Serializable, NetSerializable]
public sealed class OxydMoneyAccountData
{
    public int AccountNumber;
    public int Pin;
    public string OwnerName = string.Empty;
    public string AccountName = string.Empty;
    public int Balance;
    public string? Employer;
    public int Wage;
    public int WageOriginal;
    public bool WageManual;
    public int Debt;
    public bool IsDepartment;
    public string? DepartmentId;
    public int SecurityLevel; // 0 auto / 1 pin / 2 card+pin
    public bool Suspended;

    /// <summary>PIN brute-force state for this account.</summary>
    public OxydLoginThrottle Login = new();
    public List<OxydTransactionData> Transactions = new();
}

/// <summary>
/// PIN brute-force state: failures counted in a window measured from
/// <see cref="FirstFailAt"/>; reaching the cap locks until <see cref="LockedUntil"/>.
/// </summary>
[Serializable, NetSerializable]
public sealed class OxydLoginThrottle
{
    public int Count;
    public TimeSpan FirstFailAt;
    public TimeSpan LockedUntil;
}

[Serializable, NetSerializable]
public sealed class OxydTransactionData
{
    public string TargetName = string.Empty;
    public string Purpose = string.Empty;
    public int Amount;
    public string SourceTerminal = string.Empty;
    public TimeSpan Time;
}

/// <summary>Associates an ID card or PDA with a bank account number for card-swipe payments (Eris associated_account_number).</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydBankIdComponent : Component
{
    [DataField, AutoNetworkedField]
    public int AccountNumber = OxydEconomyConfigPrototype.InvalidAccount;
}
