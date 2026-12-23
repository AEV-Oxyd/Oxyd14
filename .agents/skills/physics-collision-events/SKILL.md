---
name: physics-collision-events
description: >-
  USE FOR: Any C# task writing, modifying, or debugging StartCollideEvent, EndCollideEvent,
  PredictedPhysicsComponent, ResetContacts / UpdateIsTouching crashes, or physics, fixture,
  container, and deletion mutations inside collision handlers in Content.Shared or Content.Client.
---

# Physics Collision Events & `UpdateIsTouching` Safety

Because `RobustToolbox/` cannot be modified, all `Content.Shared` and `Content.Client` collision event handlers must account for an engine bug in client-side prediction reset (`PhysicsSystem.ResetContacts()` → `PhysicsSystem.UpdateIsTouching()`).

---

## 1. The Engine Pitfall (`ResetContacts` → `UpdateIsTouching`)

During client state reset (`ClientGameStateManager.ResetPredictedEntities()`, when `IGameTiming.ApplyingState == true`), `PhysicsSystem.ResetContacts()` gathers `physics.Contacts` from every `PredictedPhysicsComponent` entity and runs `UpdateIsTouching(contacts)`:

- Unlike normal physics stepping (`SharedPhysicsSystem.CollideContacts`), `UpdateIsTouching`:
  1. Interleaves `GetPhysicsTransform`, `contact.UpdateIsTouching`, and `RunContactEvents` in the same loop.
  2. **Does NOT check `if (!contact.Enabled) continue;`** before processing subsequent contacts.
  3. Does **not** deduplicate contacts when both colliding bodies have `PredictedPhysicsComponent` (the same `Contact` appears twice in `contacts[]`).
- If a `StartCollideEvent` or `EndCollideEvent` handler on iteration `i` synchronously destroys any contact still queued at `j > i` (including a duplicate of contact `i`), `_contactPool.Return(contact)` zeroes `EntityA/B = 0/n0D` and `FixtureA/B = null`.
- Iteration `j` then logs:
  `[ERRO] resolve: Can't resolve "Robust.Shared.GameObjects.TransformComponent" on entity 0/n0D!`
  followed by a `NullReferenceException` in `Contact.UpdateIsTouching` (`FixtureA!.Hard`).

---

## 2. How to Handle `StartCollideEvent` / `EndCollideEvent` Safely

`RobustToolbox` PR `#6261` intentionally added `RunContactEvents` to `UpdateIsTouching` so rolled-back components don't miss a `StartCollideEvent`/`EndCollideEvent` when `contact.IsTouching` flips during state reset (`// Need to re-run the event otherwise we skip the StartCollideEvent running again later in the physics step.`). However, `#6261` forgot to copy `CollideContacts()`'s `if (!contact.Enabled) continue;` guard into `UpdateIsTouching`.

**CRITICAL WARNING — Never blindly early-return on `_gameTiming.ApplyingState` for moving `PredictedPhysicsComponent` entities (such as client-side projectiles)!**
Because `SharedPhysicsSystem.SimulateWorld()` runs `CollideContacts()` *before* `Step()`, a predicted projectile often moves into overlap with a target at the end of tick `T` while `contact.IsTouching` is still `false`. Before tick `T+1`, `ApplyGameState()` → `ResetContacts()` → `UpdateIsTouching()` flips `contact.IsTouching` from `false → true` and raises `StartCollideEvent` with `ApplyingState == true`. If your handler early-returns on `ApplyingState`, `CollideContacts()` on tick `T+1` sees `wasTouching == true` → `ContactStatus.Touching` and **never raises `StartCollideEvent` again**, causing the projectile to phase straight through the target!

Choose the right pattern based on what your handler does:

### Pattern A: Handlers that destroy contacts (e.g. projectiles calling `QueueDel`, container inserts, `SetCanCollide(false)`, `DestroyFixture`)
Process the non-contact-destroying logic immediately (record the hit, send hit claims, trigger client VFX, and guard against further hits via e.g. `hits.Count > maxHits`), and **defer the contact-destroying operation** (`QueueDel`, `SetCanCollide(false)`, `_containers.Insert`, `DestroyFixture`) to the next `Update()` whenever `_gameTiming.ApplyingState` is `true`:

```csharp
[Dependency] private IGameTiming _gameTiming = default!;

private readonly List<EntityUid> _pendingDelete = new();

public override void Update(float frameTime)
{
    if (_pendingDelete.Count > 0)
    {
        for (var i = 0; i < _pendingDelete.Count; i++)
        {
            if (!TerminatingOrDeleted(_pendingDelete[i]))
                QueueDel(_pendingDelete[i]);
        }
        _pendingDelete.Clear();
    }
    // ...
}

// Guard against duplicate hits while deletion is deferred across remaining contacts in UpdateIsTouching():
public virtual bool shouldTriggerCollide(Entity<MyProjectileComponent> obj, EntityUid hitting)
{
    if (obj.Comp.hits.Count > obj.Comp.maxHits)
        return false;
    // ...
}

public virtual void afterBulletCollide(Entity<MyProjectileComponent> obj, EntityUid other)
{
    if (obj.Comp.hits.Count > obj.Comp.maxHits)
    {
        if (_gameTiming.ApplyingState)
            _pendingDelete.Add(obj.Owner);
        else
            QueueDel(obj.Owner);
    }
}
```

### Pattern B: Pure contact-tracking handlers (only mutate component fields / flags, never destroy contacts)
Safe without an `ApplyingState` guard — allow `ResetContacts()` to update the component's touching state as `#6261` intended (note that client prediction may still raise start/end multiple times across rollbacks, so keep handlers idempotent).

### Pattern C: Early-return on `_gameTiming.ApplyingState` (ONLY for non-critical, non-one-shot side effects)
Only safe if missing a `StartCollideEvent` during `ResetContacts()` is genuinely acceptable (e.g. cosmetic sound-only handlers that don't care if a collision starts during state reset). **Never** use this for projectiles or any handler that must not miss a collision!

- **Never** rely on "this entity only has one fixture" to avoid the crash: hitting a wall corner / two entities at once, or colliding with another `PredictedPhysicsComponent` entity (duplicate entry in `contacts[]`), still puts ≥ 2 contacts in `UpdateIsTouching`'s loop.

---

## 3. Safe vs. Unsafe Operations Inside Collide Handlers

During **normal physics ticks** (`_gameTiming.ApplyingState == false`), `SharedPhysicsSystem.CollideContacts()` checks `if (!contact.Enabled) continue;`, so contact destruction is safe.

During **state reset** (`_gameTiming.ApplyingState == true`):

| Operation | Calls `DestroyContact(s)`? | Safe during `ApplyingState`? |
| :--- | :--- | :--- |
| `QueueDel(uid)` | **Yes** (`EntityQueueDeleted` → `OnContactEntityQueueDel`) | **NO** |
| `_physics.SetCanCollide(uid, false)` | **Yes** (`CollisionChangeEvent` → `OnCollisionChange`) | **NO** |
| `_containers.Insert(...)` | **Yes** (sets `InContainer` → `SetCanCollide(false)`) | **NO** |
| `_fixtures.DestroyFixture(...)` | **Yes** (destroys all contacts on that fixture) | **NO** |
| `_broadphase.RegenerateContacts(...)` | **Yes** | **NO** |
| `Del(uid)`, `RemComp<PhysicsComponent>`, `RemComp<FixturesComponent>` | **Yes** (`OnShutdown` / `OnPhysicsShutdown`) | **NO** |
| `SetHard`, `SetDensity`, `SetFriction`, `SetRestitution` | No | Yes |
| `Set/Add/RemoveCollisionMask`, `Set/Add/RemoveCollisionLayer` | No (only flags `ContactFlags.Filter` via `_broadphase.Refilter`) | Yes |
| `CreateFixture` / `TryCreateFixture` | No | Yes |

---

## 4. Prototype & Predicted-Container Hygiene

- **Projectiles must not inherit `BaseItem`**: Inheriting `BaseItem` attaches a second hard fixture (`fix1`), `ItemComponent`, `CollisionWakeComponent`, `DamageOnHighSpeedImpact`, and `EmitSoundOnCollide`, doubling contacts and pulling in upstream item collide handlers.
- **Consuming/deleting entities from containers**: Do not call `_containers.Remove(target, container, reparent: false)` before `QueueDel(target)` — clearing `InContainer` while still parented to a world entity wakes physics (`CanCollide = true, Awake = true`) until end-of-tick deletion. Detach directly to `Nullspace` (`TransformSys.DetachEntity`) so `OnParentChanged` removes it from the container without ever waking physics, then `QueueDel(target)`.
- **Container-to-container transfers**: Keep the move atomic via `_containers.Insert` on the target container rather than an intermediate `Remove` that temporarily clears `InContainer` and wakes physics.

---

## 5. Diagnosing `0/n0D` + `Contact.UpdateIsTouching` Crashes

When you see `Can't resolve "TransformComponent" on entity 0/n0D!` inside `PhysicsSystem.UpdateIsTouching` → `ResetContacts` → `ResetPredictedEntities`:
1. Identify which `PredictedPhysicsComponent` entities are active and overlapping in that scenario.
2. Check all `StartCollideEvent` / `EndCollideEvent` handlers subscribed on those entities (including components inherited from YAML prototype parents such as `BaseItem`).
3. Look for any handler missing `if (_gameTiming.ApplyingState) return;` that performs one of the **Unsafe** operations in Section 3 (especially `QueueDel`, `SetCanCollide(false)`, container insertion, or `DestroyFixture`).
4. Verify with an integration test that runs client prediction with simulated lag / state resets while those entities collide.
