#nullable enable
using System.Numerics;
using Content.Shared.Friction;
using Content.Shared.Input;
using Content.Shared.Stunnable;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests.Movement;

public sealed class TileFrictionPredictionTest : MovementTest
{
    protected override int Tiles => 5;

    [Test]
    public async Task KnockedDownMobFrictionMatchesClientAndServer()
    {
        var sFriction = Server.System<TileFrictionController>();
        var cFriction = Client.System<TileFrictionController>();
        var sPhysics = Server.System<SharedPhysicsSystem>();
        var sStun = Server.System<SharedStunSystem>();

        // Knock down the player so MoverController hands off friction to TileFrictionController.
        await Server.WaitAssertion(() =>
        {
            sStun.TryKnockdown(SPlayer, TimeSpan.FromSeconds(5), refresh: true);
            var body = SEntMan.GetComponent<PhysicsComponent>(SPlayer);
            Assert.That(body.BodyType, Is.EqualTo(BodyType.KinematicController));
            sPhysics.SetLinearVelocity(SPlayer, new Vector2(4f, 0f), body: body);
        });

        await RunTicks(1);

        var initialSpeed = 0f;
        await Server.WaitAssertion(() =>
        {
            var sBody = SEntMan.GetComponent<PhysicsComponent>(SPlayer);
            var sXform = SEntMan.GetComponent<TransformComponent>(SPlayer);
            initialSpeed = sBody.LinearVelocity.Length();
            Assert.That(initialSpeed, Is.GreaterThan(0.5f));
            Assert.That(sFriction.GetFriction(SPlayer, sBody, sXform), Is.GreaterThan(0f));
        });

        // Advance simulation and verify both server and client predict identical friction and deceleration.
        await RunTicks(10);

        float sComputedFriction = 0f;
        float cComputedFriction = 0f;
        Vector2 sVel = default;
        Vector2 cVel = default;

        await Server.WaitAssertion(() =>
        {
            var sBody = SEntMan.GetComponent<PhysicsComponent>(SPlayer);
            var sXform = SEntMan.GetComponent<TransformComponent>(SPlayer);
            sComputedFriction = sFriction.GetFriction(SPlayer, sBody, sXform);
            sVel = sBody.LinearVelocity;
            Assert.That(sVel.Length(), Is.LessThan(initialSpeed), "Knocked-down mob velocity should decay under tile friction.");
        });

        await Client.WaitAssertion(() =>
        {
            var cBody = CEntMan.GetComponent<PhysicsComponent>(CPlayer);
            var cXform = CEntMan.GetComponent<TransformComponent>(CPlayer);
            Assert.That(cBody.Predict, Is.True);
            cComputedFriction = cFriction.GetFriction(CPlayer, cBody, cXform);
            cVel = cBody.LinearVelocity;
        });

        Assert.That(cComputedFriction, Is.EqualTo(sComputedFriction).Within(0.001f));
        Assert.That((cVel - sVel).Length(), Is.LessThan(0.1f));
    }

    [Test]
    public async Task DynamicBodyFrictionPredictedOnClientAndServer()
    {
        var sFriction = Server.System<TileFrictionController>();
        var cFriction = Client.System<TileFrictionController>();
        var sPhysics = Server.System<SharedPhysicsSystem>();

        await SpawnTarget("Crowbar");

        // Start pulling so the dynamic body is physics-predicted on the client.
        await PressKey(ContentKeyFunctions.TryPullObject);
        await RunTicks(5);

        await Server.WaitAssertion(() =>
        {
            var sBody = SEntMan.GetComponent<PhysicsComponent>(STarget!.Value);
            Assert.That(sBody.BodyType, Is.EqualTo(BodyType.Dynamic));
            sPhysics.SetLinearVelocity(STarget!.Value, new Vector2(3f, 0f), body: sBody);
        });

        await RunTicks(5);

        float sDamping = 0f;
        float cDamping = 0f;
        float sComputedFriction = 0f;
        float cComputedFriction = 0f;

        await Server.WaitAssertion(() =>
        {
            var sBody = SEntMan.GetComponent<PhysicsComponent>(STarget!.Value);
            var sXform = SEntMan.GetComponent<TransformComponent>(STarget!.Value);
            sDamping = sBody.LinearDamping;
            sComputedFriction = sFriction.GetFriction(STarget!.Value, sBody, sXform);
            Assert.That(sDamping, Is.GreaterThan(0f));
            Assert.That(sDamping, Is.EqualTo(sComputedFriction).Within(0.001f));
        });

        await Client.WaitAssertion(() =>
        {
            var cBody = CEntMan.GetComponent<PhysicsComponent>(CTarget!.Value);
            var cXform = CEntMan.GetComponent<TransformComponent>(CTarget!.Value);
            Assert.That(cBody.Predict, Is.True);
            cDamping = cBody.LinearDamping;
            cComputedFriction = cFriction.GetFriction(CTarget!.Value, cBody, cXform);
        });

        Assert.That(cComputedFriction, Is.EqualTo(sComputedFriction).Within(0.001f));
        Assert.That(cDamping, Is.EqualTo(sDamping).Within(0.001f));
    }
}
