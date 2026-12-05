using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Economy;

[Serializable, NetSerializable]
public enum OxydAccountsDbUiKey : byte
{
    Key,
}

[Serializable, NetSerializable]
public sealed class OxydAccountsDbAccountSummary
{
    public int AccountNumber;
    public string OwnerName = string.Empty;
    public int Balance;
    public bool Suspended;
    public bool IsDepartment;
}

[Serializable, NetSerializable]
public sealed class OxydAccountsDbUiState : BoundUserInterfaceState
{
    public bool HasAccess;
    public bool Creating;
    public int? DetailAccount;
    public string DetailOwner = string.Empty;
    public int DetailBalance;
    public bool DetailSuspended;
    public int DetailWage;
    public string? DetailEmployer;
    public int? FundingAccount;
    public string FundingName = string.Empty;
    public List<OxydAccountsDbAccountSummary> Accounts = new();
    public List<OxydTransactionData> Transactions = new();
    public string? Error;
    public string? Status;
}

/// <summary>Server -> a specific actor's Accounts DB window. The account list carries
/// balances, so state is delivered per-actor instead of through the shared UI state —
/// otherwise every viewer (including unauthorized ones) would receive them.</summary>
[Serializable, NetSerializable]
public sealed class OxydAccountsDbStateMessage : BoundUserInterfaceMessage
{
    public OxydAccountsDbUiState State = default!;
}

[Serializable, NetSerializable]
public sealed class OxydAccountsDbSelectMessage : BoundUserInterfaceMessage
{
    public int AccountNumber;
}

[Serializable, NetSerializable]
public sealed class OxydAccountsDbBackMessage : BoundUserInterfaceMessage;

[Serializable, NetSerializable]
public sealed class OxydAccountsDbBeginCreateMessage : BoundUserInterfaceMessage;

[Serializable, NetSerializable]
public sealed class OxydAccountsDbCreateMessage : BoundUserInterfaceMessage
{
    public string OwnerName = string.Empty;
}

/// <summary>Choose the account that new-account funding is drawn from.</summary>
[Serializable, NetSerializable]
public sealed class OxydAccountsDbSetFundingAccountMessage : BoundUserInterfaceMessage
{
    public int AccountNumber;
}

/// <summary>Fund the open account from the funding account.</summary>
[Serializable, NetSerializable]
public sealed class OxydAccountsDbFundMessage : BoundUserInterfaceMessage
{
    public int Amount;
}

[Serializable, NetSerializable]
public sealed class OxydAccountsDbToggleSuspendMessage : BoundUserInterfaceMessage;

[Serializable, NetSerializable]
public sealed class OxydAccountsDbAdjustMessage : BoundUserInterfaceMessage
{
    public int Delta;
}

[Serializable, NetSerializable]
public sealed class OxydAccountsDbRevokePayrollMessage : BoundUserInterfaceMessage;
