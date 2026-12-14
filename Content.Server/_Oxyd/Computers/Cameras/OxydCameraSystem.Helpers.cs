using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.SurveillanceCamera;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Labels.Components;
using Content.Shared.Speech.Components;
using Content.Shared.SurveillanceCamera.Components;

namespace Content.Server._Oxyd.Computers.Cameras;

public sealed partial class OxydCameraSystem
{
    private List<string> GetAvailableAccFilePaths(EntityUid compUid, ref string? selectedPath)
    {
        var paths = _computer.GetAccessibleAccFiles(compUid)
            .Select(x => x.Key)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrEmpty(selectedPath) && paths.Count > 0)
            selectedPath = paths[0];

        return paths;
    }

    private void SyncMicrophoneSlotLock(EntityUid cameraUid)
    {
        if (!_panelQuery.TryComp(cameraUid, out var panel))
            return;

        if (_itemSlots.TryGetSlot(cameraUid, SurveillanceCameraLogComponent.MicrophoneSlotId, out var slot))
            _itemSlots.SetLock(cameraUid, slot, !panel.Open);
    }

    private void SyncMicrophoneUpgradeState(Entity<SurveillanceCameraLogComponent> ent)
    {
        var hasMicSlot = _itemSlots.TryGetSlot(ent.Owner, SurveillanceCameraLogComponent.MicrophoneSlotId, out var slot);
        var hasInsertedUpgrade = hasMicSlot &&
                                 slot!.Item is { Valid: true } item &&
                                 HasComp<CameraMicrophoneUpgradeComponent>(item);

        // Preserve built-in microphones (e.g. wireless cameras that pre-declare hasMicrophoneUpgrade: true).
        if (hasMicSlot)
        {
            ent.Comp.HasMicrophoneUpgrade = hasInsertedUpgrade;
            if (hasInsertedUpgrade)
            {
                var range = TryComp<CameraMicrophoneUpgradeComponent>(slot!.Item!.Value, out var upg) ? upg.HearingRange : 10f;
                var mic = EnsureComp<SurveillanceCameraMicrophoneComponent>(ent.Owner);
                _cameraMic.SetEnabled(ent.Owner, true, mic);
                EnsureComp<ActiveListenerComponent>(ent.Owner).Range = range;
            }
            else if (TryComp<SurveillanceCameraMicrophoneComponent>(ent.Owner, out var existingMic))
            {
                _cameraMic.SetEnabled(ent.Owner, false, existingMic);
                RemCompDeferred<ActiveListenerComponent>(ent.Owner);
            }
        }
        else if (ent.Comp.HasMicrophoneUpgrade)
        {
            var mic = EnsureComp<SurveillanceCameraMicrophoneComponent>(ent.Owner);
            _cameraMic.SetEnabled(ent.Owner, true, mic);
            EnsureComp<ActiveListenerComponent>(ent.Owner).Range = mic.Range;
        }
    }

    private void RefreshCameraWitnessActive(EntityUid camUid)
    {
        if (!_logQuery.TryComp(camUid, out var logComp))
            return;

        if (IsCameraOperational(camUid))
        {
            EnsureCameraVisionFixture((camUid, logComp));
            LogTrackedSightings((camUid, logComp));
        }
        else
        {
            logComp.VisibleMobs.Clear();
        }
    }

    private void RefreshProgramsViewingCamera(EntityUid camUid)
    {
        if (!TryComp<ActiveNetworkConnectionsComponent>(camUid, out var activeConns) || activeConns.Connections.Count == 0)
            return;

        HashSet<EntityUid>? refreshed = null;
        foreach (var rec in activeConns.Connections)
        {
            if (rec.ConnectionType != NetworkConnectionType.CameraFeed ||
                rec.ProgramUid is not { Valid: true } progUid)
            {
                continue;
            }

            refreshed ??= new HashSet<EntityUid>();
            if (!refreshed.Add(progUid))
                continue;

            if (!TryComp<SurveillanceCameraProgramComponent>(progUid, out var comp) ||
                !_programQuery.TryComp(progUid, out var prog) ||
                prog.Computer is not { } compUid)
            {
                continue;
            }

            if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
                continue;

            if (comp.ActiveCameraUid == camUid || comp.ActiveCameraUids.Contains(camUid))
                UpdateProgramUi(progUid, compUid, comp);
        }
    }

    private void RefreshOpenCameraPrograms(EntityUid camUid)
    {
        var refreshed = new HashSet<EntityUid>();

        if (TryComp<ActiveNetworkConnectionsComponent>(camUid, out var activeConns))
        {
            foreach (var rec in activeConns.Connections)
            {
                if (rec.ConnectionType != NetworkConnectionType.CameraFeed ||
                    rec.ProgramUid is not { Valid: true } progUid ||
                    !refreshed.Add(progUid))
                {
                    continue;
                }

                if (!TryComp<SurveillanceCameraProgramComponent>(progUid, out var comp) ||
                    !_programQuery.TryComp(progUid, out var prog) ||
                    prog.Computer is not { } compUid)
                {
                    continue;
                }

                if (_ui.HasUi(progUid, ProgramUiKey.Key) && _ui.IsUiOpen(progUid, ProgramUiKey.Key))
                    UpdateProgramUi(progUid, compUid, comp);
            }
        }

        var reachableComputers = _router.GetReachableDevicesWithComp<OxydComputerComponent>(camUid);
        if (reachableComputers.Count == 0)
            return;

        _computer.ForEachRunningProgramOnComputers<SurveillanceCameraProgramComponent>(
            reachableComputers,
            (progUid, compUid, comp) =>
            {
                if (!refreshed.Add(progUid))
                    return;

                if (comp.ActiveViewers.Count > 0 || comp.ActiveCameraUid == camUid || comp.ActiveCameraUids.Contains(camUid))
                    UpdateProgramUi(progUid, compUid, comp);
            });
    }

    public bool IsCameraOperational(EntityUid camUid, SurveillanceCameraComponent? camComp = null)
    {
        if (TerminatingOrDeleted(camUid) || !_cameraQuery.Resolve(camUid, ref camComp, false))
            return false;

        if (!camComp.Active || _empQuery.HasComp(camUid))
            return false;

        if (_powerQuery.TryComp(camUid, out var power) && !power.Powered)
            return false;

        return true;
    }

    public string GetCameraDisplayName(EntityUid camUid)
    {
        if (TryComp<LabelComponent>(camUid, out var labelComp) &&
            !string.IsNullOrWhiteSpace(labelComp.CurrentLabel))
        {
            return labelComp.CurrentLabel;
        }

        var meta = MetaData(camUid);
        var protoName = meta.EntityPrototype?.Name;

        if (_cameraQuery.TryComp(camUid, out var cam))
        {
            var camId = cam.CameraId;
            if (!cam.UseEntityNameAsCameraId &&
                !string.IsNullOrWhiteSpace(camId) &&
                (cam.NameSet ||
                 (!string.Equals(camId, "camera", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(camId, "Unnamed", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(camId, "surveillance camera", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(camId, "security camera", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(camId, protoName, StringComparison.OrdinalIgnoreCase))))
            {
                return camId;
            }
        }

        var entityName = meta.EntityName;
        if (!string.IsNullOrWhiteSpace(entityName))
            return entityName;

        return _guid.GetGuid(camUid);
    }

    public string GetCameraZone(EntityUid camUid)
    {
        return _router.GetPrimaryGroupingTag(camUid, "General");
    }
}
