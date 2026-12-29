---
name: oxyd-architecture
description: >-
  USE FOR: All C# Coding tasks
---

## 1. Boundaries & Sandboxing
- **`RobustToolbox/`** must never have anything inside modified.
- **Sandboxing Scrutiny**: `Content.Client` and `Content.Shared` assemblies are strictly sandboxed (`Robust.Shared.Sandboxing`); reflection (`System.Reflection`, `Type.GetMethod`, `BindingFlags`) is strictly disallowed.
- **Multithreading**: Use sandbox-safe primitives only (`ParallelRobustJob`, `Parallel.ForEach`).
- **Do NOT use scripts** to perform code changes or replacements.
- **Semantic Solution Refactorings**: For renaming symbols across the solution, extracting methods/interfaces, or deleting dead code, use Rider's semantic MCP tools (`rename_refactoring`, `extract_method`, `extract_interface`, `change_api_signature`, `safe_delete`).

## 2. File Category Compaction & Member Declaration Order
Always organize EntitySystems and components using compact `##` sectioning (for docs/skills) and **mandatory numbered section headers** in C# files so contributors can traverse and locate code immediately:
```csharp
    // 1. EntitySystem dependencies
    // 2. EntityQuery dependencies
    // 3. Constant prototype IDs
    // 4. Constant values
    // 5. Variables and fields
    // 6. Overrides
    // 7. Methods
```
- **Event Subscriptions**: Always prefer `[SubscribeLocalEvent]` and `[SubscribeNetworkEvent]` attributes on handler methods over manual `SubscribeLocalEvent` / `SubscribeNetworkEvent` calls in `Initialize()`.
- **Dependencies**: Declare both `EntitySystem` and `EntityQuery<T>` dependencies using `[Dependency]` (entity queries are resolved automatically when marked `[Dependency]`, eliminating boilerplate `GetEntityQuery<T>()` calls in `Initialize()`). Fields marked `[Dependency]` must NOT be `readonly` (satisfies analyzer `RA0051`).
- **Singleton State**: Store global state data in Singleton entities.

## 3. Architecture: Active Component Pattern
- Components implementing "active" behaviors (processing only when condition Y is met) MUST follow the **Active Component pattern**.
- Do NOT iterate through all instances of a component in `EntitySystem.Update()` to check whether a condition is fulfilled if it can be done event-based.
- Instead, attach an active marker component (e.g., `ActiveFooComponent`) when the condition is met, and query *only* the active component in `Update()`.

## 4. Prototypes & Component Configuration
- Prototypes are serialized/deserialized from YAML (`Resources/Prototypes/`).
- Static gameplay tuning values, prototype IDs, stage tables, and mappings belong as `[DataField]` properties on components / YAML prototypes, NOT hardcoded on systems.
- Use `ProtoId<T>` / `EntProtoId` for prototype references; avoid duplicating immutable sets across instances.
- Mark runtime-only / transient components that should never be serialized into map YAML with `[UnsavedComponent]`.

## 5. UI State Management & Controls
- The server sends UI states to clients at the end of each tick, transmitting only the most recently assigned state.
- **Avoid Networking Redundant Data**: Never network data that can be reconstructed locally from prototypes.
- **Control Separation**: UI controls must only manage their own layout/presentation; route gameplay/world coordinate logic through an `EntitySystem` or `UIController` (never resolve entity systems per-call inside UI controls).
- Implement `IInputRelay` on new controls when needed, reuse `Content*` controls wherever possible, and use sprites/icons rather than Unicode glyphs for UI buttons so layouts hold up across UI scaling.

## 6. Important Entity Systems
- **`DeviceLinkSystem`**: Use for tracking or reacting to the state of linked entities.
- **`EntityLookup`**: Use for spatial queries, raycasts, and range checks.
- **`HandsSystem`**: Use for properly predicted hand interactions (picking up, dropping, interacting).
- **`OxydGunSystem`**: Use `OxydGunComponent` + ammo/laser providers + `GunFiremodePrototype` for projectile-firing devices/emitters so gun events, modifiers, and interactions work uniformly.

## 7. Prediction
- There are 2 prediction models: tick-based rollback for player interactions and custom state-overwrite preservation.
- Discern future/current ticks with `IGameTiming.IsFirstTimePredicted`.
- Only events raised with `RaisePredictiveEvent` are predictive; handlers must tolerate repeated predicted runs across future ticks.

## 8. CodebaseMap (Fast System & API Navigation)
- Before grepping or opening multiple partial `.cs` files to inspect an `EntitySystem`'s public API, events, or dependencies, check `CodebaseMap/` first:
  - **Known system name:** Read `CodebaseMap/<SystemName>.txt` directly (strip any leading `Shared` prefix, e.g., `SharedHandsSystem` -> `CodebaseMap/HandsSystem.txt`). Each flat file merges Shared, Server, and Client partials into one summary.
  - **Discovery by domain/component:** Search `CodebaseMap/_INDEX.txt` (grouped by domain with `_Oxyd/*` first and key components listed), or grep `CodebaseMap/` for any event, component, or method name.
  - **Editing internals:** Always open the real `.cs` files listed under `Files:` in the map before modifying a system's implementation.
  - **Refreshing:** Run `python Tools/generate_codebase_map.py` (incremental — only re-parses modified `.cs` files and rewrites changed map files; pass `--force` for a full rebuild).
