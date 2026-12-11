using System.Linq;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Robust.Server.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for <see cref="DownloadServerProgramComponent"/>, managing the
/// <c>DownloadService</c> repository: service toggle, per-file availability, and
/// per-file access rules configured from the currently authenticated user's access tags.
/// </summary>
public sealed partial class DownloadServerProgramSystem : EntitySystem
{
    private const string DownloadServiceId = "DownloadService";
    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<DownloadServerProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<DownloadServerActionMessage>(OnActionMessage);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<DownloadServerProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<DownloadServerProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnFileSystemChanged(Entity<DownloadServerProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<DownloadServerProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCardReaderChanged(Entity<DownloadServerProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    private void OnBuiOpened(Entity<DownloadServerProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        ent.Comp.LastActor = args.Actor;
        UpdateUi(ent.Owner, args.Actor);
    }

    private void OnActionMessage(Entity<DownloadServerProgramComponent> ent, ref DownloadServerActionMessage msg)
    {
        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            return;
        }

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        ent.Comp.LastActor = msg.Actor;

        if (!_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            ent.Comp.StatusMessage = "This host is not a Data Server.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Warning);
            UpdateUi(ent.Owner, msg.Actor);
            return;
        }

        switch (msg.Action)
        {
            case DownloadServerAction.Refresh:
                ent.Comp.StatusMessage = "Repository index refreshed.";
                break;

            case DownloadServerAction.ToggleService:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;

                if (!HasDownloadAdminAccess(compUid, msg.Actor, ent.Owner))
                    break;

                var enabled = !dsEnt.Comp.ServerProtocols.Contains(DownloadServiceId);
                if (enabled)
                    dsEnt.Comp.ServerProtocols.Add(DownloadServiceId);
                else
                    dsEnt.Comp.ServerProtocols.Remove(DownloadServiceId);

                Dirty(dsEnt);
                _router.UpdateDeviceGroupingTags(dsEnt.Owner);
                _router.RefreshAllRouterProgramUis();

                ent.Comp.StatusMessage = enabled ? "DownloadService ENABLED." : "DownloadService DISABLED.";
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Info);
                break;

            case DownloadServerAction.SelectFile:
                ent.Comp.SelectedFilePath = SharedFileSystemSystem.NormalizePath(
                    ComputerRateLimitSystem.Clamp(msg.FilePath, 192));
                ent.Comp.StatusMessage = $"Selected '{ent.Comp.SelectedFilePath}'.";
                break;

            case DownloadServerAction.ToggleFileAvailable:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;

                if (!HasDownloadAdminAccess(compUid, msg.Actor, ent.Owner))
                    break;

                var availPath = SharedFileSystemSystem.NormalizePath(
                    ComputerRateLimitSystem.Clamp(msg.FilePath, 192));
                var nextAvail = !_dataServer.IsFileAvailableForDownload(dsEnt.Owner, availPath);
                if (_dataServer.SetFileAvailableForDownload(dsEnt.Owner, availPath, nextAvail))
                {
                    ent.Comp.StatusMessage = nextAvail
                        ? $"Published '{availPath}' for download."
                        : $"Hidden '{availPath}' from downloads.";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Info);
                }
                break;

            case DownloadServerAction.ToggleFileAccessTag:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;

                var tagPath = SharedFileSystemSystem.NormalizePath(
                    ComputerRateLimitSystem.Clamp(msg.FilePath, 192));
                var rawTag = ComputerRateLimitSystem.Clamp(msg.TagId.Trim(), 64);
                if (string.IsNullOrWhiteSpace(tagPath) || string.IsNullOrWhiteSpace(rawTag))
                    break;

                var authedTags = _computer.GetEffectiveAccessTags(compUid, msg.Actor);
                var matchedAuthed = authedTags.FirstOrDefault(t => string.Equals(t.Id, rawTag, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(matchedAuthed.Id))
                {
                    ent.Comp.StatusMessage = $"Access denied: '{rawTag}' is not in your currently authenticated access.";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Warning);
                    break;
                }

                if (_fileSystem.TryFindFileSystem(compUid, out _, out var fs) &&
                    fs != null &&
                    fs.Files.TryGetValue(tagPath, out var targetFile))
                {
                    var currentRules = _dataServer.GetRequiredDownloadAccess(dsEnt.Owner, targetFile);
                    var hasTag = currentRules.Any(t => string.Equals(t.Id, matchedAuthed.Id, StringComparison.OrdinalIgnoreCase));
                    var ok = hasTag
                        ? _dataServer.RemoveDownloadAccessTag(dsEnt.Owner, tagPath, matchedAuthed)
                        : _dataServer.AddDownloadAccessTag(dsEnt.Owner, tagPath, matchedAuthed);
                    if (ok)
                    {
                        var tagName = _proto.TryIndex(matchedAuthed, out var accProto)
                            ? accProto.GetAccessLevelName()
                            : matchedAuthed.Id;
                        ent.Comp.StatusMessage = hasTag
                            ? $"Removed '{tagName}' requirement from '{tagPath}'."
                            : $"Added '{tagName}' requirement to '{tagPath}'.";
                    }
                }
                break;

            case DownloadServerAction.ClearFileAccess:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;

                if (!HasDownloadAdminAccess(compUid, msg.Actor, ent.Owner))
                    break;

                var clearPath = SharedFileSystemSystem.NormalizePath(
                    ComputerRateLimitSystem.Clamp(msg.FilePath, 192));
                if (_dataServer.ClearDownloadAccessRule(dsEnt.Owner, clearPath))
                {
                    ent.Comp.StatusMessage = $"Cleared access requirements for '{clearPath}' (Public).";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Info);
                }
                break;
        }

        UpdateUi(ent.Owner, msg.Actor);
    }

    private bool HasDownloadAdminAccess(EntityUid compUid, EntityUid actor, EntityUid progUid)
    {
        if (_computer.IsJailbrokenOs(compUid) ||
            _computer.HasAnyAccessTag(compUid, actor, new[] { SystemAdminAccess }, out _, includeSystemAdmin: true))
        {
            return true;
        }

        _computer.SendProgramActionToast(progUid, "Permission denied (SystemAdmin clearance required).", actor, ComputerToastSeverity.Error);
        return false;
    }

    public void UpdateUi(EntityUid progUid, EntityUid? actor = null)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<DownloadServerProgramComponent>(progUid, out var dlSrvComp))
            return;

        var effectiveActor = actor ?? dlSrvComp.LastActor;
        if (effectiveActor != null && !Exists(effectiveActor.Value))
            effectiveActor = null;

        var supported = false;
        var serviceEnabled = false;
        var authedTagDtos = new List<DownloadServerAccessTagDto>();
        var files = new List<DownloadServerFileEntryDto>();

        if (_programQuery.TryComp(progUid, out var prog) &&
            prog.Computer is { } compUid &&
            _dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            supported = true;
            serviceEnabled = dsEnt.Comp.ServerProtocols.Contains(DownloadServiceId);

            foreach (var tag in _computer.GetEffectiveAccessTags(compUid, effectiveActor))
            {
                var label = _proto.TryIndex(tag, out var accProto)
                    ? accProto.GetAccessLevelName()
                    : tag.Id;
                authedTagDtos.Add(new DownloadServerAccessTagDto(tag.Id, label));
            }
            authedTagDtos.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));

            if (_fileSystem.TryFindFileSystem(compUid, out _, out var fs) && fs != null)
            {
                foreach (var (path, file) in fs.Files)
                {
                    if (_fileSystem.IsCopyProtected(file))
                        continue;

                    var cat = file switch
                    {
                        ProgramVirtualFile => "Programs",
                        RecipeBlueprintFile => "Blueprints",
                        DatabaseVirtualFile => "Databases",
                        _ => "Documents"
                    };
                    var title = file is ProgramVirtualFile pf && !string.IsNullOrEmpty(pf.Title)
                        ? pf.Title
                        : $"{file.Name}.{file.Extension}";
                    var isAvail = _dataServer.IsFileAvailableForDownload(dsEnt.Owner, path);
                    var reqTags = _dataServer.GetRequiredDownloadAccess(dsEnt.Owner, file);
                    var tagIds = new List<string>(reqTags.Count);
                    var tagLabels = new List<string>(reqTags.Count);
                    foreach (var req in reqTags)
                    {
                        tagIds.Add(req.Id);
                        tagLabels.Add(_proto.TryIndex(req, out var reqProto)
                            ? reqProto.GetAccessLevelName()
                            : req.Id);
                    }

                    files.Add(new DownloadServerFileEntryDto(
                        path,
                        title,
                        cat,
                        file.Size,
                        isAvail,
                        tagIds,
                        tagLabels));
                }

                files.Sort((a, b) => string.Compare(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (!string.IsNullOrEmpty(dlSrvComp.SelectedFilePath) &&
            !files.Any(f => string.Equals(f.FilePath, dlSrvComp.SelectedFilePath, StringComparison.OrdinalIgnoreCase)))
        {
            dlSrvComp.SelectedFilePath = string.Empty;
        }

        if (string.IsNullOrEmpty(dlSrvComp.SelectedFilePath) && files.Count > 0)
            dlSrvComp.SelectedFilePath = files[0].FilePath;

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new DownloadServerUiState(
                supported,
                serviceEnabled,
                dlSrvComp.SelectedFilePath,
                authedTagDtos,
                files,
                dlSrvComp.StatusMessage));
        }
    }
}
