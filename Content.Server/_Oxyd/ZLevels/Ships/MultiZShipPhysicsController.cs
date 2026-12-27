using System.Numerics;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Physics.Controllers;
using Content.Server.Shuttles.Events;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Controllers;
using Robust.Shared.Physics.Events;

namespace Content.Server._Oxyd.ZLevels.Ships;

/// <summary>
/// Couples all member deck grids of mobile multi-Z ships (<see cref="MultiZGridComponent"/> with
/// <c>IsShip == true</c>) into a single rigid body spanning multiple Z-maps simultaneously
/// (without ship Z-level switching):
/// <list type="bullet">
/// <item>Lazily computes composite <c>(TotalMass, LocalCenterOfMass, TotalInertia)</c> via Parallel Axis Theorem.</item>
/// <item>Pre-solve (<see cref="UpdateBeforeSolve"/>): injects exact-arc chord velocities so spinning
/// asymmetric multi-deck ships maintain &lt; 1e-6m alignment with zero free-flight transform dirty churn.</item>
/// <item>Post-solve (<see cref="UpdateAfterSolve"/>): captures Box2D contact/joint impulses across all decks,
/// integrates unified <c>(v_com, omega)</c>, and projects world pose strictly from colliding deck(s) only.</item>
/// </list>
/// </summary>
public sealed partial class MultiZShipPhysicsController : VirtualController
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private SharedMapSystem _map = default!;

    private EntityQuery<MultiZGridComponent> _assemblyQuery;
    private EntityQuery<MultiZGridDeckComponent> _deckQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<FTLComponent> _ftlQuery;

    private const float PoseDriftEpsilon = 1e-4f;
    private const float PoseDriftEpsilonSq = PoseDriftEpsilon * PoseDriftEpsilon;
    private const float AngleDriftEpsilon = 1e-4f;
    private const float VelocityImpulseEpsilonSq = 1e-6f;
    private const float AngularImpulseEpsilon = 1e-3f;
    private const float SleepSpeedEpsilonSq = 1e-8f;
    private const float SleepOmegaEpsilon = 1e-5f;

    private readonly Dictionary<EntityUid, ShipPhysicsRuntimeState> _shipStates = new();
    private readonly List<EntityUid> _steppedThisTick = new();
    private readonly List<(EntityUid Uid, PhysicsComponent Body, TransformComponent Xform)> _validDecksScratch = new(8);
    private readonly List<(EntityUid Uid, Vector2 WorldPos, Angle WorldRot, float Weight)> _collidingDecksScratch = new(8);

    public override void Initialize()
    {
        UpdatesAfter.Add(typeof(MoverController));
        base.Initialize();

        _assemblyQuery = GetEntityQuery<MultiZGridComponent>();
        _deckQuery = GetEntityQuery<MultiZGridDeckComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _ftlQuery = GetEntityQuery<FTLComponent>();
    }

    public override void UpdateBeforeSolve(bool prediction, float frameTime)
    {
        base.UpdateBeforeSolve(prediction, frameTime);

        _steppedThisTick.Clear();
        if (prediction || frameTime <= 0f)
            return;

        var query = EntityQueryEnumerator<MultiZGridComponent>();
        while (query.MoveNext(out var assemblyUid, out var assembly))
        {
            if (assembly.Decks.Count == 0)
                continue;

            if (assembly.PhysicsMassDirty)
                RecomputeCompositeMass(assemblyUid, assembly);

            if (!assembly.IsShip || assembly.Decks.Count < 2)
                continue;

            if (assembly.TotalMass <= 1e-4f || assembly.TotalInertia <= 1e-4f)
                continue;

            _validDecksScratch.Clear();
            var anyInFtl = false;
            var anyActiveOrForced = false;
            EntityUid masterUid = assembly.MasterDeck;
            PhysicsComponent? masterBody = null;
            TransformComponent? masterXform = null;

            for (var i = 0; i < assembly.SortedDecks.Count; i++)
            {
                var (_, deckUid) = assembly.SortedDecks[i];
                if (TerminatingOrDeleted(deckUid) || Paused(deckUid))
                    continue;

                if (_ftlQuery.TryComp(deckUid, out var ftl) &&
                    (ftl.State & (FTLState.Starting | FTLState.Travelling | FTLState.Arriving)) != 0)
                {
                    anyInFtl = true;
                    break;
                }

                if (!_physQuery.TryComp(deckUid, out var body) || !_xformQuery.TryComp(deckUid, out var xform))
                    continue;

                if (body.BodyType != BodyType.Dynamic || body.Mass <= 1e-4f)
                    continue;

                _validDecksScratch.Add((deckUid, body, xform));

                if (deckUid == masterUid || masterBody == null)
                {
                    masterUid = deckUid;
                    masterBody = body;
                    masterXform = xform;
                }

                var fCheck = body.Force;
                if (body.Awake ||
                    body.LinearVelocity.LengthSquared() > SleepSpeedEpsilonSq ||
                    MathF.Abs(body.AngularVelocity) > SleepOmegaEpsilon ||
                    fCheck.LengthSquared() > SleepSpeedEpsilonSq ||
                    MathF.Abs(body.Torque) > SleepOmegaEpsilon)
                {
                    anyActiveOrForced = true;
                }
            }

            if (anyInFtl || _validDecksScratch.Count < 2 || masterBody == null || masterXform == null)
            {
                _shipStates.Remove(assemblyUid);
                continue;
            }

            if (!anyActiveOrForced)
            {
                if (_shipStates.TryGetValue(assemblyUid, out var idleState))
                {
                    idleState.HasPreviousPostSolve = false;
                    idleState.ComVelocity = Vector2.Zero;
                    idleState.AngularVelocity = 0f;
                }
                continue;
            }

            var (masterPos, masterRot) = TransformSystem.GetWorldPositionRotation(masterXform);
            var linDamp = masterBody.LinearDamping;
            var angDamp = masterBody.AngularDamping;
            var linFactor = Math.Clamp(1f - frameTime * linDamp, 0f, 1f);
            var angFactor = Math.Clamp(1f - frameTime * angDamp, 0f, 1f);

            if (!_shipStates.TryGetValue(assemblyUid, out var state))
            {
                state = new ShipPhysicsRuntimeState();
                _shipStates[assemblyUid] = state;
            }

            var count = _validDecksScratch.Count;
            var sameDeckSet = state.HasPreviousPostSolve && state.Decks.Count == count;
            if (sameDeckSet)
            {
                for (var i = 0; i < count; i++)
                {
                    if (state.Decks[i].Uid != _validDecksScratch[i].Uid)
                    {
                        sameDeckSet = false;
                        break;
                    }
                }
            }

            var totalMass = assembly.TotalMass;
            var totalInertia = assembly.TotalInertia;
            var comLocal = assembly.LocalCenterOfMass;

            // Harvest pending forces & torques (e.g. from MoverController or external forces)
            var totalForce = Vector2.Zero;
            var totalTorque = 0f;
            for (var i = 0; i < count; i++)
            {
                var (deckUid, body, _) = _validDecksScratch[i];
                PhysicsSystem.WakeBody(deckUid, body: body);
                if (MathF.Abs(body.LinearDamping - linDamp) > 1e-5f)
                    PhysicsSystem.SetLinearDamping(deckUid, body, linDamp, dirty: false);
                if (MathF.Abs(body.AngularDamping - angDamp) > 1e-5f)
                    PhysicsSystem.SetAngularDamping(deckUid, body, angDamp, dirty: false);

                var r = masterRot.RotateVec(body.LocalCenter - comLocal);
                var deckForce = body.Force;
                var deckTorque = body.Torque;
                totalForce += deckForce;
                totalTorque += deckTorque + Cross(r, deckForce);
                if (deckForce != Vector2.Zero)
                    PhysicsSystem.ApplyForce(deckUid, -deckForce, body: body);
                if (deckTorque != 0f)
                    PhysicsSystem.ApplyTorque(deckUid, -deckTorque, body: body);
            }

            // Compute starting (v_com, omega), honoring any external velocity impulses applied between ticks
            Vector2 vCom;
            float omega;
            if (sameDeckSet)
            {
                var dPExt = Vector2.Zero;
                var dLExt = 0f;
                var firstDw = _validDecksScratch[0].Body.AngularVelocity - state.PostSolveOmega;
                var uniformDw = MathF.Abs(firstDw) > 1e-5f;

                for (var i = 0; i < count; i++)
                {
                    var (_, body, _) = _validDecksScratch[i];
                    var dv = body.LinearVelocity - state.PostSolveDeckVels[i];
                    var dw = body.AngularVelocity - state.PostSolveOmega;
                    if (MathF.Abs(dw - firstDw) > 1e-4f)
                        uniformDw = false;

                    var r = masterRot.RotateVec(body.LocalCenter - comLocal);
                    var m = body.Mass;
                    var inertia = body.Inertia;
                    dPExt += m * dv;
                    dLExt += inertia * dw + Cross(r, m * dv);
                }

                vCom = state.ComVelocity + dPExt / totalMass;
                if (uniformDw)
                {
                    // All decks received the same uniform angular velocity change (e.g. SetAngularVelocity across decks)
                    var linearTorqueContribution = 0f;
                    for (var i = 0; i < count; i++)
                    {
                        var (_, body, _) = _validDecksScratch[i];
                        var dv = body.LinearVelocity - state.PostSolveDeckVels[i];
                        var r = masterRot.RotateVec(body.LocalCenter - comLocal);
                        linearTorqueContribution += Cross(r, body.Mass * dv);
                    }
                    omega = state.AngularVelocity + firstDw + linearTorqueContribution / totalInertia;
                }
                else
                {
                    omega = state.AngularVelocity + dLExt / totalInertia;
                }
            }
            else
            {
                var pSum = Vector2.Zero;
                var firstW = _validDecksScratch[0].Body.AngularVelocity;
                var uniformW = true;
                for (var i = 0; i < count; i++)
                {
                    var (_, body, _) = _validDecksScratch[i];
                    pSum += body.Mass * body.LinearVelocity;
                    if (MathF.Abs(body.AngularVelocity - firstW) > 1e-4f)
                        uniformW = false;
                }

                vCom = pSum / totalMass;
                if (uniformW)
                {
                    omega = firstW;
                }
                else
                {
                    var lSum = 0f;
                    for (var i = 0; i < count; i++)
                    {
                        var (_, body, _) = _validDecksScratch[i];
                        var r = masterRot.RotateVec(body.LocalCenter - comLocal);
                        lSum += body.Inertia * body.AngularVelocity + Cross(r, body.Mass * (body.LinearVelocity - vCom));
                    }
                    omega = lSum / totalInertia;
                }
            }

            // Integrate pending composite forces/torques + damping
            var vComPre = (vCom + (totalForce / totalMass) * frameTime) * linFactor;
            var omegaPre = (omega + (totalTorque / totalInertia) * frameTime) * angFactor;

            // Exact-arc chord velocity over dt so Box2D's per-deck integration around body.LocalCenter
            // lands EVERY deck on the identical world origin (masterPos_new, masterRot_new) to ~1e-6m!
            var deltaRot = new Angle(omegaPre * frameTime);

            state.Decks.Clear();
            state.ExpectedDeckVels.Clear();
            state.PreOffsets.Clear();
            state.PostSolveDeckVels.Clear();
            state.PreComVelocity = vComPre;
            state.PreAngularVelocity = omegaPre;
            state.ExpectedOmega = omegaPre;
            state.TotalMass = totalMass;
            state.TotalInertia = totalInertia;
            state.ComLocal = comLocal;
            state.MasterDeckUid = masterUid;

            for (var i = 0; i < count; i++)
            {
                var (deckUid, body, _) = _validDecksScratch[i];
                var r = masterRot.RotateVec(body.LocalCenter - comLocal);
                var chordVel = vComPre + (deltaRot.RotateVec(r) - r) / frameTime;

                // Pre-divide by damping so Box2D's SolveIsland damping produces the exact chord velocity
                PhysicsSystem.SetLinearVelocity(deckUid, linFactor > 1e-5f ? chordVel / linFactor : chordVel, dirty: false, body: body);
                PhysicsSystem.SetAngularVelocity(deckUid, angFactor > 1e-5f ? omegaPre / angFactor : omegaPre, dirty: false, body: body);

                state.Decks.Add((deckUid, body.Mass, body.Inertia, body.LocalCenter));
                state.ExpectedDeckVels.Add(chordVel);
                state.PreOffsets.Add(r);
                state.PostSolveDeckVels.Add(chordVel);
            }

            _steppedThisTick.Add(assemblyUid);
        }
    }

    public override void UpdateAfterSolve(bool prediction, float frameTime)
    {
        base.UpdateAfterSolve(prediction, frameTime);

        if (prediction || frameTime <= 0f || _steppedThisTick.Count == 0)
            return;

        for (var s = 0; s < _steppedThisTick.Count; s++)
        {
            var assemblyUid = _steppedThisTick[s];
            if (!_shipStates.TryGetValue(assemblyUid, out var state) ||
                !_assemblyQuery.TryComp(assemblyUid, out var assembly))
            {
                continue;
            }

            var count = state.Decks.Count;
            if (count < 2)
                continue;

            var sumDeltaJ = Vector2.Zero;
            var sumDeltaL = 0f;
            _collidingDecksScratch.Clear();

            var validAll = true;
            for (var i = 0; i < count; i++)
            {
                var (deckUid, mass, inertia, _) = state.Decks[i];
                if (TerminatingOrDeleted(deckUid) ||
                    !_physQuery.TryComp(deckUid, out var body) ||
                    !_xformQuery.TryComp(deckUid, out var xform))
                {
                    validAll = false;
                    break;
                }

                var dv = body.LinearVelocity - state.ExpectedDeckVels[i];
                var dw = body.AngularVelocity - state.ExpectedOmega;

                var dJ = mass * dv;
                var dL = inertia * dw + Cross(state.PreOffsets[i], dJ);
                sumDeltaJ += dJ;
                sumDeltaL += dL;

                if (dv.LengthSquared() > VelocityImpulseEpsilonSq || MathF.Abs(dw) > AngularImpulseEpsilon)
                {
                    var (pos, rot) = TransformSystem.GetWorldPositionRotation(xform);
                    var weight = MathF.Max(dJ.Length() + MathF.Abs(dL), 1e-3f);
                    _collidingDecksScratch.Add((deckUid, pos, rot, weight));
                }
            }

            if (!validAll)
            {
                _shipStates.Remove(assemblyUid);
                continue;
            }

            var vComNew = state.PreComVelocity + sumDeltaJ / state.TotalMass;
            var omegaNew = state.PreAngularVelocity + sumDeltaL / state.TotalInertia;
            state.ComVelocity = vComNew;
            state.AngularVelocity = omegaNew;
            state.PostSolveOmega = omegaNew;
            state.HasPreviousPostSolve = true;

            if (_collidingDecksScratch.Count > 0)
            {
                // Colliding-deck-only pose projection: NEVER average with free-flying sibling decks,
                // ensuring a deck halted by an asteroid is never shoved inside the asteroid!
                var wSum = 0f;
                var posWeighted = Vector2.Zero;
                var cosSum = 0f;
                var sinSum = 0f;

                for (var c = 0; c < _collidingDecksScratch.Count; c++)
                {
                    var (_, pos, rot, w) = _collidingDecksScratch[c];
                    wSum += w;
                    posWeighted += pos * w;
                    cosSum += MathF.Cos((float) rot.Theta) * w;
                    sinSum += MathF.Sin((float) rot.Theta) * w;
                }

                var targetPos = posWeighted / wSum;
                var targetRot = new Angle(MathF.Atan2(sinSum, cosSum));

                for (var i = 0; i < count; i++)
                {
                    var (deckUid, _, _, localCenter) = state.Decks[i];
                    var body = _physQuery.GetComponent(deckUid);
                    var xform = _xformQuery.GetComponent(deckUid);
                    var (curPos, curRot) = TransformSystem.GetWorldPositionRotation(xform);

                    if ((curPos - targetPos).LengthSquared() > PoseDriftEpsilonSq ||
                        MathF.Abs((float) Angle.ShortestDistance(curRot, targetRot)) > AngleDriftEpsilon)
                    {
                        TransformSystem.SetWorldPositionRotation(deckUid, targetPos, targetRot);
                    }

                    // Write unified post-collision rigid-body velocity to every deck
                    var rNew = targetRot.RotateVec(localCenter - state.ComLocal);
                    var velNew = vComNew + new Vector2(-omegaNew * rNew.Y, omegaNew * rNew.X);
                    PhysicsSystem.SetLinearVelocity(deckUid, velNew, body: body);
                    PhysicsSystem.SetAngularVelocity(deckUid, omegaNew, body: body);
                    state.PostSolveDeckVels[i] = velNew;
                }
            }
            else
            {
                // Collision-free flight: check if any deck drifted past tolerance before touching TransformComponent!
                var masterXform = _xformQuery.GetComponent(state.MasterDeckUid);
                var (masterPos, masterRot) = TransformSystem.GetWorldPositionRotation(masterXform);

                for (var i = 0; i < count; i++)
                {
                    var (deckUid, _, _, _) = state.Decks[i];
                    var body = _physQuery.GetComponent(deckUid);
                    var xform = _xformQuery.GetComponent(deckUid);

                    if (deckUid != state.MasterDeckUid)
                    {
                        var (curPos, curRot) = TransformSystem.GetWorldPositionRotation(xform);
                        if ((curPos - masterPos).LengthSquared() > PoseDriftEpsilonSq ||
                            MathF.Abs((float) Angle.ShortestDistance(curRot, masterRot)) > AngleDriftEpsilon)
                        {
                            TransformSystem.SetWorldPositionRotation(deckUid, masterPos, masterRot);
                            state.FreeFlightCorrectionCount++;
                        }
                    }

                    state.PostSolveDeckVels[i] = body.LinearVelocity;
                }
            }
        }
    }

    /// <summary>
    /// Recomputes composite <see cref="MultiZGridComponent.TotalMass"/>,
    /// <see cref="MultiZGridComponent.LocalCenterOfMass"/>, and <see cref="MultiZGridComponent.TotalInertia"/>
    /// across all attached member deck grids via the Parallel Axis Theorem.
    /// </summary>
    public void RecomputeCompositeMass(EntityUid assemblyUid, MultiZGridComponent assembly)
    {
        var totalMass = 0f;
        var weightedCenter = Vector2.Zero;

        for (var i = 0; i < assembly.SortedDecks.Count; i++)
        {
            var (_, deckUid) = assembly.SortedDecks[i];
            if (TerminatingOrDeleted(deckUid) || !_physQuery.TryComp(deckUid, out var body))
                continue;

            var m = body.FixturesMass > 0f ? body.FixturesMass : body.Mass;
            if (m <= 0f)
                continue;

            totalMass += m;
            weightedCenter += m * body.LocalCenter;
        }

        if (totalMass <= 1e-4f)
        {
            assembly.TotalMass = 0f;
            assembly.LocalCenterOfMass = Vector2.Zero;
            assembly.TotalInertia = 0f;
            assembly.PhysicsMassDirty = false;
            return;
        }

        var com = weightedCenter / totalMass;
        var totalInertia = 0f;

        for (var i = 0; i < assembly.SortedDecks.Count; i++)
        {
            var (_, deckUid) = assembly.SortedDecks[i];
            if (TerminatingOrDeleted(deckUid) || !_physQuery.TryComp(deckUid, out var body))
                continue;

            var m = body.FixturesMass > 0f ? body.FixturesMass : body.Mass;
            if (m <= 0f)
                continue;

            var offset = body.LocalCenter - com;
            totalInertia += body.Inertia + m * offset.LengthSquared();
        }

        assembly.TotalMass = totalMass;
        assembly.LocalCenterOfMass = com;
        assembly.TotalInertia = MathF.Max(totalInertia, 1e-2f);
        assembly.PhysicsMassDirty = false;
    }

    /// <summary>
    /// Sets unified linear and angular velocity cleanly across all decks of a multi-Z ship assembly.
    /// </summary>
    public void SetShipVelocity(EntityUid assemblyUid, Vector2 comLinearVelocity, float angularVelocity)
    {
        if (!_assemblyQuery.TryComp(assemblyUid, out var assembly))
            return;

        if (assembly.PhysicsMassDirty)
            RecomputeCompositeMass(assemblyUid, assembly);

        if (!Exists(assembly.MasterDeck) || !_xformQuery.TryComp(assembly.MasterDeck, out var masterXform))
            return;

        var masterRot = TransformSystem.GetWorldRotation(masterXform);
        for (var i = 0; i < assembly.SortedDecks.Count; i++)
        {
            var (_, deckUid) = assembly.SortedDecks[i];
            if (TerminatingOrDeleted(deckUid) || !_physQuery.TryComp(deckUid, out var body))
                continue;

            var r = masterRot.RotateVec(body.LocalCenter - assembly.LocalCenterOfMass);
            var deckVel = comLinearVelocity + new Vector2(-angularVelocity * r.Y, angularVelocity * r.X);
            PhysicsSystem.WakeBody(deckUid, body: body);
            PhysicsSystem.SetLinearVelocity(deckUid, deckVel, body: body);
            PhysicsSystem.SetAngularVelocity(deckUid, angularVelocity, body: body);
        }

        _shipStates.Remove(assemblyUid);
    }

    /// <summary>
    /// Returns how many times free-flight pose drift exceeded <c>1e-4m</c> and required a transform write.
    /// </summary>
    public int GetFreeFlightCorrectionCount(EntityUid assemblyUid)
    {
        return _shipStates.TryGetValue(assemblyUid, out var state) ? state.FreeFlightCorrectionCount : 0;
    }

    [SubscribeLocalEvent]
    private void OnDeckMassChanged(Entity<MultiZGridDeckComponent> ent, ref MassDataChangedEvent args)
    {
        if (_assemblyQuery.TryComp(ent.Comp.AssemblyUid, out var assembly))
            assembly.PhysicsMassDirty = true;
    }

    [SubscribeLocalEvent]
    private void OnDeckTileChanged(Entity<MultiZGridDeckComponent> ent, ref TileChangedEvent args)
    {
        if (_assemblyQuery.TryComp(ent.Comp.AssemblyUid, out var assembly))
            assembly.PhysicsMassDirty = true;
    }

    [SubscribeLocalEvent]
    private void OnMultiZDeckChanged(ref MultiZGridDeckChangedEvent args)
    {
        if (_assemblyQuery.TryComp(args.AssemblyUid, out var assembly))
            assembly.PhysicsMassDirty = true;

        _shipStates.Remove(args.AssemblyUid);
    }

    [SubscribeLocalEvent]
    private void OnGridSplit(ref GridSplitEvent args)
    {
        if (!_deckQuery.TryComp(args.Grid, out var deck))
            return;

        if (_assemblyQuery.TryComp(deck.AssemblyUid, out var assembly))
            assembly.PhysicsMassDirty = true;

        // Ensure severed debris splinters never accidentally stay coupled to the parent ship assembly
        foreach (var splinter in args.NewGrids)
        {
            if (_deckQuery.HasComp(splinter))
                RemComp<MultiZGridDeckComponent>(splinter);
        }

        _shipStates.Remove(deck.AssemblyUid);
    }

    [SubscribeLocalEvent]
    private void OnFTLCompleted(Entity<MultiZGridDeckComponent> ent, ref FTLCompletedEvent args)
    {
        if (!_assemblyQuery.TryComp(ent.Comp.AssemblyUid, out var assembly) || !assembly.IsShip)
            return;

        // Only orchestrate sibling deck relocation from the arriving deck
        if (!_xformQuery.TryComp(ent.Owner, out var arrivedXform) || arrivedXform.MapUid is not { } destMapUid)
            return;

        // If the destination map wasn't in a Z-network yet, create one on demand so sibling decks are never stranded!
        if (!_zLevels.TryGetZNetwork(destMapUid, out var destNet))
        {
            destNet = _zLevels.CreateZNetwork();
            _zLevels.AddMapToNetwork(destNet.Owner, destMapUid, 0, "Deck 0");
        }

        var arrivedDepth = ent.Comp.Depth;
        var destMapDepth = _zLevels.GetDepth(destMapUid);
        var depthOffset = destMapDepth - arrivedDepth;
        var (worldPos, worldRot) = TransformSystem.GetWorldPositionRotation(arrivedXform);

        for (var i = 0; i < assembly.SortedDecks.Count; i++)
        {
            var (deckDepth, siblingUid) = assembly.SortedDecks[i];
            if (siblingUid == ent.Owner || TerminatingOrDeleted(siblingUid))
                continue;

            var targetZMap = _zLevels.EnsureMapAtDepth(destNet.Owner, deckDepth + depthOffset);
            var targetMapId = Comp<MapComponent>(targetZMap.Owner).MapId;
            _zLevels.CopyMapEnvironmentToSibling(destMapUid, targetZMap.Owner, targetMapId);

            TransformSystem.SetMapCoordinates(siblingUid, new MapCoordinates(worldPos, targetMapId));
            TransformSystem.SetWorldRotation(siblingUid, worldRot);

            if (_physQuery.TryComp(siblingUid, out var body))
            {
                PhysicsSystem.SetLinearVelocity(siblingUid, Vector2.Zero, body: body);
                PhysicsSystem.SetAngularVelocity(siblingUid, 0f, body: body);
            }
        }

        assembly.NetworkUid = destNet.Owner;
        assembly.PhysicsMassDirty = true;
        _shipStates.Remove(ent.Comp.AssemblyUid);
        Dirty(ent.Comp.AssemblyUid, assembly);
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private sealed class ShipPhysicsRuntimeState
    {
        public EntityUid MasterDeckUid;
        public float TotalMass;
        public float TotalInertia;
        public Vector2 ComLocal;
        public Vector2 ComVelocity;
        public float AngularVelocity;
        public Vector2 PreComVelocity;
        public float PreAngularVelocity;
        public float ExpectedOmega;
        public float PostSolveOmega;
        public bool HasPreviousPostSolve;
        public int FreeFlightCorrectionCount;

        public readonly List<(EntityUid Uid, float Mass, float Inertia, Vector2 LocalCenter)> Decks = new(8);
        public readonly List<Vector2> ExpectedDeckVels = new(8);
        public readonly List<Vector2> PreOffsets = new(8);
        public readonly List<Vector2> PostSolveDeckVels = new(8);
    }
}
