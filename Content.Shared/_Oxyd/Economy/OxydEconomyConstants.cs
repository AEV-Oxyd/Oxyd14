using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Economy;

/// <summary>
/// Singleton economy configuration prototype (Eris code/__DEFINES/economy.dm).
/// Indexed via <see cref="DefaultId"/> using <see cref="IPrototypeManager"/>.
/// </summary>
[Prototype]
public sealed partial class OxydEconomyConfigPrototype : IPrototype
{
    public static readonly ProtoId<OxydEconomyConfigPrototype> DefaultId = "Default";

    /// <summary>Sentinel value representing an unset or invalid money account number.</summary>
    public const int InvalidAccount = 0;

    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField]
    public int WageNone;

    [DataField]
    public int WageLabourDumb = 225;

    [DataField]
    public int WageLabour = 300;

    [DataField]
    public int WageLabourHazard = 375;

    [DataField]
    public int WageProfessional = 450;

    [DataField]
    public int WageCommand = 600;

    [DataField]
    public int PaydayIntervalMinutes = 30;

    [DataField]
    public int BudgetBase = 500;

    [DataField]
    public string EmployerService = "Service";

    [DataField]
    public string EmployerCargo = "Cargo";

    [DataField]
    public string EmployerGuild = "Guild";

    [DataField]
    public string EmployerSecurity = "Security";

    [DataField]
    public string EmployerEngineering = "Engineering";

    [DataField]
    public string EmployerMedical = "Medical";

    [DataField]
    public string EmployerScience = "Science";
}
