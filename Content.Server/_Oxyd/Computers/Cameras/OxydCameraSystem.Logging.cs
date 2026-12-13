using System.Text;
using Content.Server.SurveillanceCamera;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared.SurveillanceCamera.Components;
using Robust.Shared.Map;

namespace Content.Server._Oxyd.Computers.Cameras;

public sealed partial class OxydCameraSystem
{
    public void AppendCameraLog(
        Entity<SurveillanceCameraLogComponent> cam,
        string category,
        string message,
        bool allowWhenUnpowered = false)
    {
        if (TerminatingOrDeleted(cam.Owner))
            return;

        if (!allowWhenUnpowered && !IsCameraOperational(cam.Owner))
            return;

        var cleanMsg = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrEmpty(cleanMsg))
            return;

        var byteSize = Math.Max(32, 24 + cleanMsg.Length);
        var entry = new CameraLogEntry
        {
            Timestamp = _clock.GetStationTime(),
            Category = category,
            Message = cleanMsg,
            ByteSize = byteSize
        };

        while (cam.Comp.Entries.Count > 0 && cam.Comp.UsedMemoryBytes + byteSize > cam.Comp.MaxMemoryBytes)
        {
            var oldest = cam.Comp.Entries[0];
            cam.Comp.Entries.RemoveAt(0);
            cam.Comp.UsedMemoryBytes = Math.Max(0, cam.Comp.UsedMemoryBytes - oldest.ByteSize);
            cam.Comp.DroppedEntries++;
        }

        cam.Comp.Entries.Add(entry);
        cam.Comp.UsedMemoryBytes += byteSize;
        Dirty(cam);
        RefreshProgramsViewingCamera(cam.Owner);
    }

    public bool TryDumpCameraLogsToDrive(
        Entity<SurveillanceCameraLogComponent> cam,
        EntityUid driveUid,
        FileSystemComponent fs,
        out string savedPath)
    {
        var camName = GetCameraDisplayName(cam.Owner);
        var safeSlug = OxydComputerSystem.SanitizeFileName(camName, "camera", allowDash: false);
        var fileName = $"cam_{safeSlug}";
        savedPath = $"/logs/{fileName}.txt";

        var sb = new StringBuilder();
        sb.AppendLine($"=== CAMERA WITNESS LOG: {camName} [{_router.EnsureDeviceGuid(cam.Owner)}] ===");
        sb.AppendLine($"Zone: {GetCameraZone(cam.Owner)} | Mic: {(cam.Comp.HasMicrophoneUpgrade ? "INSTALLED" : "NONE")} | Memory: {cam.Comp.UsedMemoryBytes}/{cam.Comp.MaxMemoryBytes} B (Dropped: {cam.Comp.DroppedEntries})");
        sb.AppendLine();

        if (cam.Comp.Entries.Count == 0)
        {
            sb.AppendLine("(No witnessed events recorded)");
        }
        else
        {
            foreach (var e in cam.Comp.Entries)
            {
                var ts = TimeSpan.FromSeconds(Math.Truncate(e.Timestamp.TotalSeconds)).ToString(@"hh\:mm\:ss");
                sb.Append('[').Append(ts).Append("] [").Append(e.Category).Append("] ").AppendLine(e.Message);
            }
        }

        var content = sb.ToString();
        var file = new TextVirtualFile
        {
            Name = fileName,
            Extension = "txt",
            Directory = "/logs/",
            TextContent = content,
            Size = Math.Max(64, content.Length)
        };

        return _fileSystem.TryWriteFile(driveUid, file, fs);
    }

    public int CountCamerasForRouter(Entity<NetworkRouterComponent> router)
    {
        var coords = _transform.GetMapCoordinates(router.Owner);
        if (coords.MapId == MapId.Nullspace)
            return 0;

        var count = 0;
        foreach (var cam in _router.GetCachedDevicesForRouterWithComp<SurveillanceCameraComponent>(router, CameraWifiRange))
        {
            if (!IsCameraOperational(cam.Owner, cam.Comp))
                continue;

            var closest = _router.FindClosestRouterForDevice(cam.Owner, CameraWifiRange);
            if (closest != null && closest.Value.Owner == router.Owner)
                count++;
        }
        return count;
    }

    private List<Entity<SurveillanceCameraComponent>> GetReachableCamerasForComputer(EntityUid compUid, out Entity<NetworkRouterComponent>? router)
    {
        var result = _router.GetReachableDevicesWithComp<SurveillanceCameraComponent>(compUid, out router);
        result.Sort((a, b) => string.Compare(GetCameraDisplayName(a.Owner), GetCameraDisplayName(b.Owner), StringComparison.OrdinalIgnoreCase));
        return result;
    }
}
