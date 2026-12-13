using Content.Server.Construction.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.ScreenSharing;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Content.Shared.Computer;
using Content.Shared.Item;
using Content.Shared.PDA;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers;

public sealed partial class OxydComputerSystem
{
    public Enum GetPrimaryUiKey(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (_computerQuery.Resolve(compUid, ref comp, false) && comp.Template == ComputerTemplate.Pda && _ui.HasUi(compUid, PdaUiKey.Key))
            return PdaUiKey.Key;

        if (_ui.HasUi(compUid, ComputerUiKey.Key))
            return ComputerUiKey.Key;

        return _ui.HasUi(compUid, PdaUiKey.Key) ? PdaUiKey.Key : ComputerUiKey.Key;
    }

    public void OpenComputerForActor(EntityUid compUid, EntityUid actor, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        if (!_statsQuery.TryComp(compUid, out var stats))
        {
            RecalculateHardwareStats(compUid, comp);
            stats = Comp<ComputerStatsComponent>(compUid);
        }

        if (IsComputerUnpowered(compUid, comp, stats))
        {
            _ui.CloseUis(compUid);
            return;
        }

        if (!comp.IsBooted && comp.AutoBootWhenPowered)
            RefreshComputerBootState(compUid, comp);

        GrantViewerPvsOverrides(compUid, actor, comp, stats);

        var key = GetPrimaryUiKey(compUid, comp);
        _ui.OpenUi(compUid, key, actor);
        UpdateComputerDisplayUi(compUid, comp);

        if (!comp.SoftwareLocked && !IsHostLocked(compUid, comp))
        {
            foreach (var progUid in comp.RunningPrograms)
            {
                if (Exists(progUid))
                    _ui.OpenUi(progUid, ProgramUiKey.Key, actor);
            }
        }
    }

    public void CloseComputerForActor(EntityUid compUid, EntityUid actor, Enum? keyOverride = null)
    {
        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        var key = keyOverride ?? GetPrimaryUiKey(compUid, comp);
        _ui.CloseUi(compUid, key, actor);
        CloseChildProgramUisForActor(compUid, actor, comp);
    }

    private void CloseChildProgramUisForActor(EntityUid compUid, EntityUid actor, OxydComputerComponent comp)
    {
        foreach (var progUid in comp.RunningPrograms)
        {
            if (Exists(progUid))
                _ui.CloseUi(progUid, ProgramUiKey.Key, actor);
        }
    }

    private void OpenRunningProgramUisForCurrentViewers(EntityUid compUid, OxydComputerComponent comp)
    {
        if (comp.SoftwareLocked || IsHostLocked(compUid, comp))
            return;

        foreach (var actor in GetAllComputerViewers(compUid, comp))
        {
            if (TryComp<ActorComponent>(actor, out _))
                GrantViewerPvsOverrides(compUid, actor, comp, CompOrNull<ComputerStatsComponent>(compUid));

            foreach (var progUid in comp.RunningPrograms)
            {
                if (Exists(progUid))
                    _ui.OpenUi(progUid, ProgramUiKey.Key, actor);
            }
        }
    }

    private void OpenProgramUiForAllComputerViewers(EntityUid compUid, EntityUid progUid, EntityUid? extraActor = null)
    {
        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        _remoteScreen.AuthorizeNewProgramForRemoteViewers(compUid, progUid);

        if (comp.SoftwareLocked || IsHostLocked(compUid, comp))
            return;

        var viewers = GetAllComputerViewers(compUid, comp);
        var primaryKey = GetPrimaryUiKey(compUid, comp);
        if (extraActor is { } extra &&
            !viewers.Contains(extra) &&
            (_ui.IsUiOpen(compUid, primaryKey, extra) || _remoteScreen.IsRemoteScreenAuthorized(extra, compUid)))
        {
            viewers.Add(extra);
        }

        foreach (var viewer in viewers)
        {
            if (TryComp<ActorComponent>(viewer, out var actorComp))
                TrackAndGrantPvsOverride(compUid, progUid, actorComp.PlayerSession);

            _ui.OpenUi(progUid, ProgramUiKey.Key, viewer);
        }
    }

    public List<EntityUid> GetAllComputerViewers(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        var result = new List<EntityUid>();
        if (TryComp<UserInterfaceComponent>(compUid, out var ui))
        {
            foreach (var actorSet in ui.Actors.Values)
            {
                foreach (var actor in actorSet)
                {
                    if (Exists(actor) && !result.Contains(actor))
                        result.Add(actor);
                }
            }
        }

        // Include anyone remotely viewing via ServerRemoteScreenSystem.
        var compNet = GetNetEntity(compUid);
        var remQuery = EntityQueryEnumerator<ActiveRemoteScreenViewerComponent>();
        while (remQuery.MoveNext(out var viewerUid, out var rem))
        {
            if (rem.AuthorizedTargets.Contains(compNet) && Exists(viewerUid) && !result.Contains(viewerUid))
                result.Add(viewerUid);
        }

        return result;
    }

    private void TrackAndGrantPvsOverride(EntityUid compUid, EntityUid targetUid, ICommonSession session)
    {
        if (!Exists(targetUid))
            return;

        var tracking = EnsureComp<ComputerViewerPvsTrackingComponent>(compUid);
        if (!tracking.TrackedOverrides.TryGetValue(session, out var set))
        {
            set = new HashSet<EntityUid>();
            tracking.TrackedOverrides[session] = set;
        }

        if (set.Add(targetUid))
            _pvsOverride.AddSessionOverride(targetUid, session);
    }

    private void RevokeAllTrackedPvsForComputer(EntityUid compUid)
    {
        if (!TryComp<ComputerViewerPvsTrackingComponent>(compUid, out var tracking))
            return;

        foreach (var (session, set) in tracking.TrackedOverrides)
        {
            foreach (var target in set)
            {
                if (Exists(target))
                    _pvsOverride.RemoveSessionOverride(target, session);
            }
        }

        tracking.TrackedOverrides.Clear();
        RemCompDeferred<ComputerViewerPvsTrackingComponent>(compUid);
    }

    private void RevokeAllTrackedPvsForSession(ICommonSession session)
    {
        var query = EntityQueryEnumerator<ComputerViewerPvsTrackingComponent>();
        while (query.MoveNext(out var compUid, out var tracking))
        {
            if (!tracking.TrackedOverrides.Remove(session, out var set))
                continue;

            foreach (var target in set)
            {
                if (Exists(target))
                    _pvsOverride.RemoveSessionOverride(target, session);
            }

            if (tracking.TrackedOverrides.Count == 0)
                RemCompDeferred<ComputerViewerPvsTrackingComponent>(compUid);
        }
    }

    public void GrantViewerPvsOverrides(EntityUid compUid, EntityUid actor, OxydComputerComponent? comp = null, ComputerStatsComponent? stats = null)
    {
        if (!TryComp<ActorComponent>(actor, out var actorComp))
            return;

        var session = actorComp.PlayerSession;
        TrackAndGrantPvsOverride(compUid, compUid, session);

        if (stats?.PrimaryDriveUid is { } driveUid && Exists(driveUid))
            TrackAndGrantPvsOverride(compUid, driveUid, session);

        if (_computerQuery.Resolve(compUid, ref comp, false))
        {
            foreach (var progUid in comp.RunningPrograms)
            {
                if (Exists(progUid))
                    TrackAndGrantPvsOverride(compUid, progUid, session);
            }
        }
    }

    public void RevokeViewerPvsOverrides(EntityUid compUid, EntityUid actor, OxydComputerComponent? comp = null)
    {
        if (!TryComp<ActorComponent>(actor, out var actorComp))
            return;

        var session = actorComp.PlayerSession;
        if (TryComp<ComputerViewerPvsTrackingComponent>(compUid, out var tracking) &&
            tracking.TrackedOverrides.Remove(session, out var trackedSet))
        {
            foreach (var target in trackedSet)
            {
                if (Exists(target))
                    _pvsOverride.RemoveSessionOverride(target, session);
            }

            if (tracking.TrackedOverrides.Count == 0)
                RemCompDeferred<ComputerViewerPvsTrackingComponent>(compUid);
        }

        _pvsOverride.RemoveSessionOverride(compUid, session);

        if (_statsQuery.TryComp(compUid, out var stats) && stats.PrimaryDriveUid is { } driveUid && Exists(driveUid))
            _pvsOverride.RemoveSessionOverride(driveUid, session);

        if (_computerQuery.Resolve(compUid, ref comp, false))
        {
            foreach (var progUid in comp.RunningPrograms)
            {
                if (Exists(progUid))
                    _pvsOverride.RemoveSessionOverride(progUid, session);
            }
        }
    }

    public void UpdateComputerDisplayUi(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        var dockInViewport = ShouldDockInViewport(compUid, comp);
        if (comp.DockInViewport != dockInViewport)
        {
            comp.DockInViewport = dockInViewport;
            Dirty(compUid, comp);
        }

        var requiredAccessTags = new List<ProtoId<AccessLevelPrototype>>(comp.RequiredAccessTags);

        var keyLabelDisplay = !string.IsNullOrEmpty(comp.LockKeySecret)
            ? (!string.IsNullOrWhiteSpace(comp.LockKeyId) ? $"{comp.LockKeyLabel} [{comp.LockKeyId}]" : comp.LockKeyLabel)
            : string.Empty;

        var hostDisplayName = comp.HostMachine is { Valid: true } displayHost && Exists(displayHost)
            ? MetaData(displayHost).EntityName
            : MetaData(compUid).EntityName;
        var isHostLocked = IsHostLocked(compUid, comp);

        var stats = CompOrNull<ComputerStatsComponent>(compUid) ?? EnsureComp<ComputerStatsComponent>(compUid);
        var state = new ComputerDisplayUiState(
            MetaData(compUid).EntityName,
            _guid.GetGuid(compUid),
            comp.HostTitle,
            comp.HostSubtitle,
            comp.BorderColor,
            comp.AccentHColor,
            comp.AccentVColor,
            comp.DefaultScreenSize,
            comp.IsBooted,
            comp.BootError,
            comp.BootProgram is { } bp && Exists(bp) ? GetNetEntity(bp) : null,
            comp.ActiveProgram is { } ap && Exists(ap) ? GetNetEntity(ap) : null,
            comp.HostMachine is { } hm && Exists(hm) ? GetNetEntity(hm) : null,
            stats.CpuFrequencyMhz,
            stats.UsedRamMb,
            stats.RamMb,
            stats.UsedStorageBytes,
            stats.StorageBytes,
            stats.HasCpu,
            stats.HasRam,
            stats.HasHardDrive,
            stats.HasNetworkCard,
            stats.HasDataPort,
            dockInViewport,
            comp.SoftwareLocked,
            !string.IsNullOrEmpty(comp.LockPassword) || !string.IsNullOrEmpty(comp.SshPassword),
            !string.IsNullOrEmpty(comp.LockKeySecret),
            keyLabelDisplay,
            requiredAccessTags,
            comp.LockRequiresAllAccess,
            comp.LockStatusMessage,
            isHostLocked,
            hostDisplayName);

        UpdateHostScreenVisuals(compUid, comp);

        var key = GetPrimaryUiKey(compUid, comp);
        if (_ui.HasUi(compUid, key))
            _ui.SetUiState(compUid, key, state);
    }

    private void UpdateHostScreenVisuals(EntityUid compUid, OxydComputerComponent comp)
    {
        if (comp.HostMachine is not { } hostUid || !Exists(hostUid))
            return;

        var desiredScreen = string.Empty;
        var fgUid = comp.ActiveProgram ?? comp.BootProgram;
        if (comp.IsBooted &&
            fgUid is { } activeUid &&
            Exists(activeUid) &&
            _programQuery.TryComp(activeUid, out var activeProg) &&
            !string.IsNullOrWhiteSpace(activeProg.ScreenState))
        {
            desiredScreen = activeProg.ScreenState;
        }

        _appearance.SetData(hostUid, ComputerVisuals.ScreenState, desiredScreen);
    }

    /// <summary>
    /// Sends an overlapping OS toast popup to any player viewing the computer's primary display UI.
    /// </summary>
    public void SendComputerToast(
        EntityUid compUid,
        string message,
        ComputerToastSeverity severity = ComputerToastSeverity.Info,
        string sourceTitle = "",
        EntityUid? actor = null,
        OxydComputerComponent? comp = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        if (TryComp<EmbeddedComputerHostComponent>(compUid, out var hostComp) && hostComp.ComputerEntity is { } unwrapped)
            compUid = unwrapped;

        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        var key = GetPrimaryUiKey(compUid, comp);
        if (!_ui.HasUi(compUid, key))
            return;

        var msg = new ComputerToastMessage(message.Trim(), severity, sourceTitle);
        if (actor != null)
            _ui.ServerSendUiMessage(compUid, key, msg, actor.Value);
        else
            _ui.ServerSendUiMessage(compUid, key, msg);
    }

    /// <summary>
    /// Sends an overlapping OS toast popup sourced from <paramref name="progUid"/>'s enclosing computer UI.
    /// </summary>
    public void SendProgramActionToast(
        EntityUid progUid,
        string message,
        EntityUid? actor = null,
        ComputerToastSeverity? severity = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { } compUid)
            return;

        var title = !string.IsNullOrWhiteSpace(prog.Title)
            ? prog.Title
            : MetaData(progUid).EntityName;
        SendComputerToast(compUid, message, severity ?? InferToastSeverity(message), title, actor);
    }

    public static ComputerToastSeverity InferToastSeverity(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return ComputerToastSeverity.Info;

        if (message.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("refused", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unable", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerToastSeverity.Error;
        }

        if (message.Contains("missing", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("insufficient", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("offline", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("empty", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("signal lost", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerToastSeverity.Warning;
        }

        if (message.Contains("saved", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("created", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("updated", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unlocked", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("authorized", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("authenticated", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("successfully", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("uploaded", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("downloaded", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("exported", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("printed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cleared", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("bound", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("granted", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("approved", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("broadcast", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("withdrew", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerToastSeverity.Success;
        }

        return ComputerToastSeverity.Info;
    }

    /// <summary>
    /// Determines whether this computer's display UI should dock inside the client's <c>ViewportContainer</c>
    /// and pause normal world rendering while open locally.
    /// Enabled for stationary consoles, workstations, data servers, and station routers;
    /// always disabled for handheld PDAs, tablets, loose boards, and small embedded subsystem panels.
    /// </summary>
    private bool ShouldDockInViewport(EntityUid compUid, OxydComputerComponent comp)
    {
        if (comp.Template == ComputerTemplate.Pda)
            return false;

        if (comp.HostMachine is not { } host || !Exists(host))
            return false;

        if (HasComp<ItemComponent>(host) || HasComp<PdaComponent>(host))
            return false;

        if (TryComp<EmbeddedComputerHostComponent>(host, out var hostComp) && hostComp.DockInViewport.HasValue)
            return hostComp.DockInViewport.Value;

        return comp.Template == ComputerTemplate.Desktop
            || HasComp<ComputerComponent>(host)
            || HasComp<DataServerComponent>(host)
            || HasComp<NetworkRouterComponent>(host);
    }
}
