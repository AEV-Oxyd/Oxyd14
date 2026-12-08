using System.Numerics;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Economy;

/// <summary>
/// Per-job economy wiring. <see cref="ID"/> matches the <c>JobPrototype</c> id.
/// Nullable <see cref="Wage"/> and <see cref="Employer"/> fall back to <see cref="OxydEconomyConfigPrototype"/>.
/// </summary>
[Prototype]
public sealed partial class OxydJobEconomyPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    /// <summary>Credits paid each payday. Null falls back to <see cref="OxydEconomyConfigPrototype.WageLabour"/>.</summary>
    [DataField]
    public int? Wage;

    /// <summary>
    /// Eris initial_balance. -1 means derive from wage (wage * 3.0–7.0).
    /// Otherwise spawn balance is initial * 1.4–1.7.
    /// </summary>
    [DataField]
    public int InitialBalance = -1;

    /// <summary>Spawn balance range as a multiple of <see cref="InitialBalance"/>.</summary>
    [DataField]
    public Vector2 InitialBalanceMultiplier = new(1.4f, 1.7f);

    /// <summary>Spawn balance range as a multiple of <see cref="Wage"/> when there is no initial balance.</summary>
    [DataField]
    public Vector2 WageBalanceMultiplier = new(3.0f, 7.0f);

    [DataField]
    public bool AccountAllowed = true;

    [DataField]
    public bool DepartmentAccountAccess;

    /// <summary>Employer department id. Null falls back to <see cref="OxydEconomyConfigPrototype.EmployerService"/>.</summary>
    [DataField]
    public string? Employer;
}
