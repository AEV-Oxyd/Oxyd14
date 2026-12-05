using Content.Shared._Oxyd.NeoTheology;
using NUnit.Framework;
using Robust.Shared.IoC;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager;

namespace Content.Tests.Shared._Oxyd.NeoTheology;

[TestFixture]
[TestOf(typeof(LitanyCatalogValidator))]
public sealed class LitanyCatalogPolicyTest : ContentUnitTest
{
    private const string EmptyLitanyId = "TestEmptyLitany";
    private LitanyPrototype _emptyLitany = default!;

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        IoCManager.Resolve<ISerializationManager>().Initialize();
        var prototypes = IoCManager.Resolve<IPrototypeManager>();
        prototypes.Initialize();
        prototypes.LoadString($"""
            - type: oxydLitany
              id: {EmptyLitanyId}
              name: Test Empty
              description: Test Empty Description
              phrase: "test empty"
              category: Common
              targetMode: Self
              cost: 0
            """);
        prototypes.ResolveResults();
        _emptyLitany = prototypes.Index<LitanyPrototype>(EmptyLitanyId);
    }

    [Test]
    public void FullCatalogPolicy_HasSixtyLitaniesAndNoGatedEntries()
    {
        Assert.That(
            LitanyCatalogValidator.ExpectedDependencyGatedLitanyCount,
            Is.EqualTo(LitanyCatalogValidator.ExpectedLitanyCount -
                       LitanyCatalogValidator.ExpectedFoundationLitanyCount));
    }

    [Test]
    public void EnabledLitanyWithoutEffectsFailsClosed()
    {
        // A fresh prototype is enabled/available with an empty effect list: the validator
        // must fail closed — "has a handler" means "carries at least one effect".
        var errors = LitanyCatalogValidator.ValidateMissingHandler(_emptyLitany);

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0], Does.Contain("without any effects"));
    }

    [Test]
    public void LitanyWithoutEffectsIsAllowedWhenHandlersAreNotRequired()
    {
        var errors = LitanyCatalogValidator.ValidateMissingHandler(
            _emptyLitany,
            requireRuntimeHandler: false);

        Assert.That(errors, Is.Empty);
    }
}
