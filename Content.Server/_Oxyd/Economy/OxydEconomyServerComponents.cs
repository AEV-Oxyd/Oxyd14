using Content.Shared._Oxyd.Economy;

namespace Content.Server._Oxyd.Economy;

/// <summary>Eris ATM — server-side session for personal/department account teller using OxydCredits stacks.</summary>
[RegisterComponent]
public sealed partial class OxydAtmComponent : Component
{
    /// <summary>Currently logged-in account number on this ATM (<see cref="OxydEconomyConfigPrototype.InvalidAccount"/> when logged out).</summary>
    [ViewVariables]
    public int SessionAccount = OxydEconomyConfigPrototype.InvalidAccount;
}

/// <summary>Eris Accounts uplink terminal (HoP) — list/create/fund/suspend/revoke.</summary>
[RegisterComponent]
public sealed partial class OxydAccountsDbComponent : Component
{
    [DataField]
    public int DetailAccount = OxydEconomyConfigPrototype.InvalidAccount;

    [DataField]
    public bool Creating;

    /// <summary>Authenticated account that funding is drawn from (<see cref="OxydEconomyConfigPrototype.InvalidAccount"/> when unset).</summary>
    [DataField]
    public int FundingAccount = OxydEconomyConfigPrototype.InvalidAccount;

    public const int FundCap = 1_000_000;
}

/// <summary>Eris cash register till. Linked account receives banked till funds.</summary>
[RegisterComponent]
public sealed partial class OxydCashRegisterComponent : Component
{
    [DataField]
    public bool DrawerOpen;

    [DataField]
    public int Stored;

    /// <summary>Personal/dept account number. <see cref="OxydEconomyConfigPrototype.InvalidAccount"/> resolves <see cref="DepartmentId"/>.</summary>
    [DataField]
    public int LinkedAccountNumber = OxydEconomyConfigPrototype.InvalidAccount;

    [DataField]
    public string DepartmentId = "Service";
}

/// <summary>Eris EFTPOS — arm a charge, pay with cash or ID-linked account + PIN.</summary>
[RegisterComponent]
public sealed partial class OxydEftposComponent : Component
{
    [DataField]
    public int Charge;

    [DataField]
    public bool Charging;

    [DataField]
    public int LinkedAccountNumber = OxydEconomyConfigPrototype.InvalidAccount;

    [DataField]
    public string DepartmentId = "Service";
}

/// <summary>Physical tip jar — accepts OxydCredits stacks.</summary>
[RegisterComponent]
public sealed partial class OxydTipJarComponent : Component
{
    [DataField]
    public int Stored;
}

/// <summary>Charge card / ewallet (Eris spacecash/ewallet).</summary>
[RegisterComponent]
public sealed partial class OxydEwalletComponent : Component
{
    [DataField]
    public int Worth;

    [DataField]
    public string OwnerName = string.Empty;
}

/// <summary>Eris sending trade beacon — export / fulfill offers from nearby items.</summary>
[RegisterComponent]
public sealed partial class OxydTradeBeaconSendingComponent : Component
{
    [DataField]
    public float Range = 2.5f;

    [DataField]
    public int LinkedAccountNumber = OxydEconomyConfigPrototype.InvalidAccount;

    [DataField]
    public TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    [ViewVariables]
    public TimeSpan NextExportReady;
}

/// <summary>Eris receiving trade beacon — drop purchased order contents.</summary>
[RegisterComponent]
public sealed partial class OxydTradeBeaconReceivingComponent : Component
{
    [DataField]
    public float DropRadius = 2f;

    [DataField]
    public int LinkedAccountNumber = OxydEconomyConfigPrototype.InvalidAccount;
}
