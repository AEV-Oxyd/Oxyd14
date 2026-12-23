using Content.Client.Alerts;
using Content.Client.Body.Systems;
using Content.Client.Nutrition.EntitySystems;
using Content.Client.UserInterface.Systems.Gameplay;
using Content.Shared._Oxyd.Damage;
using Content.Shared.Alert;
using Content.Shared.Body.Components;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Nutrition.Components;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Rounding;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Binds the Eris-style <see cref="StatusBar"/> indicators on <see cref="ErisUIGameScreen"/>
/// to the local player's health, nutrition, temperature, stamina/energy, pressure, breathing, and internals systems.
/// Sanity is handled by <see cref="Content.Client._Oxyd.Sanity.ClientSanityUIHandler"/>; NSA is intentionally unmapped.
/// </summary>
public sealed partial class StatusBarSystem : EntitySystem
{
    [Dependency] private ClientAlertsSystem _alerts = default!;
    [Dependency] private ClientSatiationSystem _satiation = default!;
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private InternalsSystem _internals = default!;
    [Dependency] private MobThresholdSystem _mobThreshold = default!;
    [Dependency] private OxydMobThresholdSystem _oxydMobThreshold = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IUserInterfaceManager _uiManager = default!;

    private EntityQuery<DamageableComponent> _damageableQuery;
    private EntityQuery<InternalsComponent> _internalsQuery;
    private EntityQuery<MobStateComponent> _mobStateQuery;
    private EntityQuery<MobThresholdsComponent> _mobThresholdsQuery;
    private EntityQuery<OxydDamageableComponent> _oxydDamageableQuery;
    private EntityQuery<OxydMobThresholdsComponent> _oxydMobThresholdsQuery;
    private EntityQuery<SatiationComponent> _satiationQuery;
    private EntityQuery<StaminaComponent> _staminaQuery;

    private static readonly ProtoId<AlertPrototype> FireAlert = "Fire";
    private static readonly ProtoId<AlertPrototype> ColdAlert = "Cold";
    private static readonly ProtoId<AlertPrototype> HotAlert = "Hot";
    private static readonly ProtoId<AlertPrototype> LowPressureAlert = "LowPressure";
    private static readonly ProtoId<AlertPrototype> HighPressureAlert = "HighPressure";
    private static readonly ProtoId<AlertPrototype> InternalsAlert = "Internals";
    private static readonly ProtoId<AlertCategoryPrototype> BreathingCategory = "Breathing";
    private static readonly ProtoId<AlertCategoryPrototype> HealthCategory = "Health";
    private static readonly ProtoId<AlertCategoryPrototype> InternalsCategory = "Internals";
    private static readonly ProtoId<AlertCategoryPrototype> PressureCategory = "Pressure";
    private static readonly ProtoId<AlertCategoryPrototype> StaminaCategory = "Stamina";
    private static readonly ProtoId<AlertCategoryPrototype> TemperatureCategory = "Temperature";

    private const float LocalPlayerPollInterval = 0.1f;
    private const int AliveHealthLevels = 6; // health0..health5
    private const int CritHealthState = 6; // health6
    private const int DeadHealthState = 7; // health7

    private StatusBar? _subscribedBar;
    private GameplayStateLoadController? _gameplayLoad;
    private float _pollAccumulator;

    public override void Initialize()
    {
        base.Initialize();

        _damageableQuery = GetEntityQuery<DamageableComponent>();
        _internalsQuery = GetEntityQuery<InternalsComponent>();
        _mobStateQuery = GetEntityQuery<MobStateComponent>();
        _mobThresholdsQuery = GetEntityQuery<MobThresholdsComponent>();
        _oxydDamageableQuery = GetEntityQuery<OxydDamageableComponent>();
        _oxydMobThresholdsQuery = GetEntityQuery<OxydMobThresholdsComponent>();
        _satiationQuery = GetEntityQuery<SatiationComponent>();
        _staminaQuery = GetEntityQuery<StaminaComponent>();

        _alerts.SyncAlerts += OnSyncAlerts;
        _alerts.ClearAlerts += OnClearAlerts;

        _gameplayLoad = _uiManager.GetUIController<GameplayStateLoadController>();
        _gameplayLoad.OnScreenLoad += OnScreenLoad;
        _gameplayLoad.OnScreenUnload += OnScreenUnload;
    }

    public override void Shutdown()
    {
        base.Shutdown();

        _alerts.SyncAlerts -= OnSyncAlerts;
        _alerts.ClearAlerts -= OnClearAlerts;

        if (_gameplayLoad != null)
        {
            _gameplayLoad.OnScreenLoad -= OnScreenLoad;
            _gameplayLoad.OnScreenUnload -= OnScreenUnload;
            _gameplayLoad = null;
        }

        UnsubscribeBar();
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);

        _pollAccumulator += frameTime;
        if (_pollAccumulator < LocalPlayerPollInterval)
            return;

        _pollAccumulator = 0f;

        if (_playerManager.LocalEntity is not { } player)
            return;

        if (GetStatusBar() is not { } bar)
            return;

        var alerts = _alerts.ActiveAlerts;
        UpdateHealth(bar, player, alerts);
        UpdateNutrition(bar, player);
        UpdateEnergy(bar, player, alerts);
        UpdateInternals(bar, player, alerts);
    }

    private void OnScreenLoad()
    {
        SyncAll();
    }

    private void OnScreenUnload()
    {
        UnsubscribeBar();
    }

    private void OnSyncAlerts(object? sender, IReadOnlyDictionary<AlertKey, AlertState> alerts)
    {
        if (GetStatusBar() is not { } bar)
            return;

        UpdateFromAlerts(bar, alerts);

        if (_playerManager.LocalEntity is { } player)
        {
            UpdateHealth(bar, player, alerts);
            UpdateNutrition(bar, player);
            UpdateEnergy(bar, player, alerts);
            UpdateInternals(bar, player, alerts);
        }
    }

    private void OnClearAlerts(object? sender, EventArgs e)
    {
        if (GetStatusBar() is { } bar)
            ResetNonSanityBars(bar);
    }

    [SubscribeLocalEvent]
    private void OnLocalPlayerAttached(LocalPlayerAttachedEvent ev)
    {
        SyncAll();
    }

    [SubscribeLocalEvent]
    private void OnLocalPlayerDetached(LocalPlayerDetachedEvent ev)
    {
        if (GetStatusBar() is { } bar)
            ResetNonSanityBars(bar);
    }

    private void SyncAll()
    {
        if (GetStatusBar() is not { } bar)
            return;

        if (_playerManager.LocalEntity is not { } player)
        {
            ResetNonSanityBars(bar);
            return;
        }

        var alerts = _alerts.ActiveAlerts;
        if (alerts != null)
            UpdateFromAlerts(bar, alerts);
        else
            ResetAlertOnlyBars(bar);

        UpdateHealth(bar, player, alerts);
        UpdateNutrition(bar, player);
        UpdateEnergy(bar, player, alerts);
        UpdateInternals(bar, player, alerts);
    }

    private StatusBar? GetStatusBar()
    {
        if (_uiManager.ActiveScreen is not ErisUIGameScreen screen)
        {
            UnsubscribeBar();
            return null;
        }

        var bar = screen.StatusBar;
        if (!ReferenceEquals(_subscribedBar, bar))
        {
            UnsubscribeBar();
            _subscribedBar = bar;
            _subscribedBar.OnInternalPressed += OnInternalPressed;
        }

        return bar;
    }

    private void UnsubscribeBar()
    {
        if (_subscribedBar != null)
        {
            _subscribedBar.OnInternalPressed -= OnInternalPressed;
            _subscribedBar = null;
        }
    }

    private void OnInternalPressed()
    {
        var alertId = InternalsAlert;
        if (_playerManager.LocalEntity is { } player && _internalsQuery.TryComp(player, out var internals))
            alertId = internals.InternalsAlert;

        _alerts.AlertClicked(alertId);
    }

    private static void ResetNonSanityBars(StatusBar bar)
    {
        bar.SetHealthState(0);
        bar.SetNutritionState(0);
        bar.SetEnergyState(StatusBar.MaxEnergyState);
        bar.SetInternalsState(false);
        ResetAlertOnlyBars(bar);
    }

    private static void ResetAlertOnlyBars(StatusBar bar)
    {
        bar.SetTemperatureState(0);
        bar.SetPressureState(0);
        bar.SetBreathState(false);
    }

    private static void UpdateFromAlerts(StatusBar bar, IReadOnlyDictionary<AlertKey, AlertState> alerts)
    {
        var onFire = false;
        var tempState = 0;
        var pressureState = 0;
        var lowOxygen = false;

        foreach (var (key, state) in alerts)
        {
            if (key.AlertType == FireAlert)
            {
                onFire = true;
                continue;
            }

            if (key.AlertCategory == TemperatureCategory)
            {
                var severity = state.Severity ?? 1;
                if (key.AlertType == ColdAlert)
                {
                    tempState = severity >= 3 ? -4 : -severity;
                }
                else if (key.AlertType == HotAlert)
                {
                    tempState = Math.Clamp((int) severity, 1, 3);
                }
            }
            else if (key.AlertCategory == PressureCategory)
            {
                var severity = Math.Clamp((int) (state.Severity ?? 1), 1, 2);
                if (key.AlertType == LowPressureAlert)
                    pressureState = -severity;
                else if (key.AlertType == HighPressureAlert)
                    pressureState = severity;
            }
            else if (key.AlertCategory == BreathingCategory)
            {
                lowOxygen = true;
            }
        }

        bar.SetTemperatureState(onFire ? StatusBar.MaxTemperatureState : tempState);
        bar.SetPressureState(pressureState);
        bar.SetBreathState(lowOxygen);
    }

    private void UpdateHealth(StatusBar bar, EntityUid player, IReadOnlyDictionary<AlertKey, AlertState>? alerts)
    {
        if (_mobStateQuery.TryComp(player, out var mobState))
        {
            if (mobState.CurrentState == MobState.Dead)
            {
                bar.SetHealthState(DeadHealthState);
                return;
            }

            if (mobState.CurrentState == MobState.Critical)
            {
                bar.SetHealthState(CritHealthState);
                return;
            }
        }

        if (_oxydDamageableQuery.TryComp(player, out var oxydDamageable) &&
            _oxydMobThresholdsQuery.TryComp(player, out var oxydThresholds))
        {
            if (!_oxydMobThreshold.TryGetThresholdForState((player, oxydThresholds), MobState.Critical, out var threshold))
                _oxydMobThreshold.TryGetThresholdForState((player, oxydThresholds), MobState.Dead, out threshold);

            if (threshold > 0f)
            {
                var damage = MathF.Max(0f, oxydDamageable.TotalDamage);
                var level = ContentHelpers.RoundToLevels(damage, threshold, AliveHealthLevels);
                bar.SetHealthState(level);
                return;
            }
        }

        if (_damageableQuery.TryComp(player, out var damageable) &&
            _mobThresholdsQuery.TryComp(player, out var thresholds))
        {
            if (!_mobThreshold.TryGetThresholdForState(player, MobState.Critical, out var threshold, thresholds))
                _mobThreshold.TryGetThresholdForState(player, MobState.Dead, out threshold, thresholds);

            if (threshold is { } maxThreshold && maxThreshold > 0)
            {
                var damage = MathF.Max(0f, _damageable.GetTotalDamage((player, damageable)).Float());
                var level = ContentHelpers.RoundToLevels(damage, maxThreshold.Float(), AliveHealthLevels);
                bar.SetHealthState(level);
                return;
            }
        }

        if (alerts != null)
        {
            foreach (var (key, state) in alerts)
            {
                if (key.AlertCategory != HealthCategory || key.AlertType is not { } alertType)
                    continue;

                var id = alertType.Id;
                if (id.EndsWith("Dead", StringComparison.Ordinal))
                {
                    bar.SetHealthState(DeadHealthState);
                    return;
                }

                if (id.EndsWith("Crit", StringComparison.Ordinal))
                {
                    bar.SetHealthState(CritHealthState);
                    return;
                }

                var severity = state.Severity ?? 0;
                bar.SetHealthState(Math.Clamp((int) MathF.Round(severity * 5f / 4f), 0, AliveHealthLevels - 1));
                return;
            }
        }

        bar.SetHealthState(0);
    }

    private void UpdateNutrition(StatusBar bar, EntityUid player)
    {
        if (!_satiationQuery.TryComp(player, out var satiation))
        {
            bar.SetNutritionState(0);
            return;
        }

        var value = _satiation.GetValueOrNull((player, satiation), SatiationSystem.Hunger);
        var max = _satiation.GetMaximumValue((player, satiation), SatiationSystem.Hunger);
        if (value is not { } current || max is not { } maxValue || maxValue <= 0)
        {
            bar.SetNutritionState(0);
            return;
        }

        // nutrition0 = full (5 bars), nutrition4 = starving (1 red bar).
        var filled = ContentHelpers.RoundToLevels(MathF.Max(0f, current), maxValue, StatusBar.MaxNutritionState + 1);
        bar.SetNutritionState(StatusBar.MaxNutritionState - filled);
    }

    private void UpdateEnergy(StatusBar bar, EntityUid player, IReadOnlyDictionary<AlertKey, AlertState>? alerts)
    {
        if (_staminaQuery.TryComp(player, out var stamina) && stamina.CritThreshold > 0f)
        {
            if (stamina.Critical)
            {
                bar.SetEnergyState(0);
                return;
            }

            var remaining = MathF.Max(0f, stamina.CritThreshold - stamina.StaminaDamage);
            var level = ContentHelpers.RoundToLevels(remaining, stamina.CritThreshold, StatusBar.MaxEnergyState + 1);
            bar.SetEnergyState(level);
            return;
        }

        if (alerts != null)
        {
            foreach (var (key, state) in alerts)
            {
                if (key.AlertCategory != StaminaCategory)
                    continue;

                var severity = Math.Clamp((int) (state.Severity ?? 6), 0, 6);
                bar.SetEnergyState((int) MathF.Round(severity * StatusBar.MaxEnergyState / 6f));
                return;
            }
        }

        bar.SetEnergyState(StatusBar.MaxEnergyState);
    }

    private void UpdateInternals(StatusBar bar, EntityUid player, IReadOnlyDictionary<AlertKey, AlertState>? alerts)
    {
        if (_internalsQuery.TryComp(player, out var internals))
        {
            bar.SetInternalsState(_internals.AreInternalsWorking(internals));
            return;
        }

        if (alerts != null)
        {
            foreach (var (key, state) in alerts)
            {
                if (key.AlertCategory != InternalsCategory)
                    continue;

                // Severity 0 = low pressure warning (still active), 1 = active, 2 = inactive/missing.
                bar.SetInternalsState((state.Severity ?? 2) < 2);
                return;
            }
        }

        bar.SetInternalsState(false);
    }
}
