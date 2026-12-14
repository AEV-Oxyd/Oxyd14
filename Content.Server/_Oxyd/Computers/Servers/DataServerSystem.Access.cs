using System.Linq;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Servers;

public sealed partial class DataServerSystem
{
    public bool HasRemoteCredentialsConfigured(EntityUid serverHostOrComp)
    {
        if (!TryGetDataServer(serverHostOrComp, out _))
            return false;

        var sCompUid = _router.UnwrapComputerEntity(serverHostOrComp);
        return _computerQuery.TryComp(sCompUid, out var sComp) &&
               (!string.IsNullOrEmpty(sComp.SshPassword) ||
                !string.IsNullOrEmpty(sComp.LockPassword) ||
                !string.IsNullOrEmpty(sComp.LockKeySecret));
    }

    public bool HasSystemAdminAccess(EntityUid clientCompUid, EntityUid? actor)
    {
        var cUid = _router.UnwrapComputerEntity(clientCompUid);
        return _computer.HasAnyAccessTag(
            cUid,
            actor,
            new[] { SystemAdminAccess },
            out _,
            includeSystemAdmin: true);
    }

    public bool CanAuthenticateRemotely(EntityUid serverHostOrComp)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return true;

        return srv.Comp.AllowRemoteAuth || HasRemoteCredentialsConfigured(serverHostOrComp);
    }

    public bool IsClientAuthenticatedToServer(EntityUid clientCompUid, EntityUid serverHostOrComp)
    {
        var cUid = _router.UnwrapComputerEntity(clientCompUid);
        var sUid = _router.UnwrapComputerEntity(serverHostOrComp);
        if (cUid == sUid)
            return true;

        if (!CanAuthenticateRemotely(serverHostOrComp))
            return false;

        var sGuid = _router.EnsureDeviceGuid(sUid);
        if (!_computerQuery.TryComp(cUid, out var cComp))
            return false;

        if (cComp.AuthenticatedRemoteServerGuids.Contains(sGuid))
            return true;

        foreach (var progUid in cComp.RunningPrograms)
        {
            if (_terminalQuery.TryComp(progUid, out var term) &&
                !term.IsPhysicalLink &&
                term.ConnectedRemoteGuid != null &&
                term.ConnectedRemoteGuid.Equals(sGuid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsFilePublicAccess(EntityUid serverHostOrComp, VirtualFile file)
    {
        if (file.IsPublic.HasValue)
            return file.IsPublic.Value;

        if (TryGetDataServer(serverHostOrComp, out var srv) && !srv.Comp.AcceptsPublicReads)
            return false;

        if (file is ProgramVirtualFile or RecipeBlueprintFile)
            return true;

        var fullPath = file.FullPath;
        return fullPath.StartsWith("/repo/", StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith("/bin/", StringComparison.OrdinalIgnoreCase) ||
               fullPath.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase) ||
               fullPath.Equals("/records/manifest.db", StringComparison.OrdinalIgnoreCase) ||
               fullPath.Equals(WantedListProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ensures the DataServer's <see cref="DataServerDownloadAccessComponent"/> has been seeded with
    /// initial download access rules from hosted <see cref="ProgramVirtualFile"/> prototypes.
    /// </summary>
    public DataServerDownloadAccessComponent EnsureDownloadAccessComponent(EntityUid serverHostOrComp)
    {
        var serverUid = TryGetDataServer(serverHostOrComp, out var srv) ? srv.Owner : serverHostOrComp;
        var accessComp = EnsureComp<DataServerDownloadAccessComponent>(serverUid);
        if (accessComp.DefaultsSeeded)
            return accessComp;

        accessComp.DefaultsSeeded = true;

        // Normalize any prototype-configured paths in AccessRules, DisabledFiles, and AllowedFiles.
        if (accessComp.AccessRules.Count > 0)
        {
            var normalizedRules = new Dictionary<string, List<ProtoId<AccessLevelPrototype>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, tags) in accessComp.AccessRules)
            {
                var normKey = key.StartsWith('/') ? SharedFileSystemSystem.NormalizePath(key) : key.Trim();
                if (!string.IsNullOrWhiteSpace(normKey))
                    normalizedRules[normKey] = tags;
            }
            accessComp.AccessRules = normalizedRules;
        }

        if (accessComp.DisabledFiles.Count > 0)
        {
            var normalizedDisabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in accessComp.DisabledFiles)
            {
                var norm = SharedFileSystemSystem.NormalizePath(path);
                if (!string.IsNullOrWhiteSpace(norm))
                    normalizedDisabled.Add(norm);
            }
            accessComp.DisabledFiles = normalizedDisabled;
        }

        if (accessComp.AllowedFiles.Count > 0)
        {
            var normalizedAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in accessComp.AllowedFiles)
            {
                var norm = SharedFileSystemSystem.NormalizePath(path);
                if (!string.IsNullOrWhiteSpace(norm))
                    normalizedAllowed.Add(norm);
            }
            accessComp.AllowedFiles = normalizedAllowed;
        }

        var compUid = _router.UnwrapComputerEntity(serverUid);
        if (_fileSystem.TryFindFileSystem(compUid, out _, out var fsComp))
        {
            foreach (var (path, file) in fsComp.Files)
            {
                if (file is not ProgramVirtualFile pvf ||
                    string.IsNullOrWhiteSpace(pvf.ProgramId) ||
                    !_proto.TryIndex<EntityPrototype>(pvf.ProgramId, out var progProto) ||
                    !progProto.TryComp<ProgramComponent>(out var defProg, EntityManager.ComponentFactory) ||
                    defProg.RequiredDownloadAccess.Count == 0)
                {
                    continue;
                }

                var normPath = SharedFileSystemSystem.NormalizePath(path);
                if (!accessComp.AccessRules.ContainsKey(normPath))
                    accessComp.AccessRules[normPath] = new List<ProtoId<AccessLevelPrototype>>(defProg.RequiredDownloadAccess);
            }
        }

        return accessComp;
    }

    public IReadOnlyList<ProtoId<AccessLevelPrototype>> GetRequiredDownloadAccess(EntityUid serverHostOrComp, VirtualFile file)
    {
        var accessComp = EnsureDownloadAccessComponent(serverHostOrComp);
        var normPath = SharedFileSystemSystem.NormalizePath(file.FullPath);

        if (accessComp.AccessRules.TryGetValue(normPath, out var byPath))
            return byPath;

        if (file is ProgramVirtualFile pvf && !string.IsNullOrWhiteSpace(pvf.ProgramId))
        {
            if (accessComp.AccessRules.TryGetValue(pvf.ProgramId, out var byProto))
                return byProto;

            if (_proto.TryIndex<EntityPrototype>(pvf.ProgramId, out var progProto) &&
                progProto.TryComp<ProgramComponent>(out var defProg, EntityManager.ComponentFactory) &&
                defProg.RequiredDownloadAccess.Count > 0)
            {
                var seeded = new List<ProtoId<AccessLevelPrototype>>(defProg.RequiredDownloadAccess);
                accessComp.AccessRules[normPath] = seeded;
                return seeded;
            }
        }

        return Array.Empty<ProtoId<AccessLevelPrototype>>();
    }

    public bool SetDownloadAccessRule(EntityUid serverHostOrComp, string filePath, List<ProtoId<AccessLevelPrototype>> tags)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return false;

        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath) || normPath.Length > MaxDownloadAccessPathLength)
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        if (!accessComp.AccessRules.ContainsKey(normPath) && accessComp.AccessRules.Count >= MaxDownloadAccessRules)
            return false;

        var validTags = new List<ProtoId<AccessLevelPrototype>>();
        foreach (var tag in tags.Distinct())
        {
            if (validTags.Count >= MaxDownloadAccessTagsPerRule)
                break;
            if (_proto.HasIndex(tag))
                validTags.Add(tag);
        }

        accessComp.AccessRules[normPath] = validTags;
        return true;
    }

    public bool AddDownloadAccessTag(EntityUid serverHostOrComp, string filePath, ProtoId<AccessLevelPrototype> tag)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv) || !_proto.HasIndex(tag))
            return false;

        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath) || normPath.Length > MaxDownloadAccessPathLength)
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        if (!accessComp.AccessRules.TryGetValue(normPath, out var list))
        {
            if (accessComp.AccessRules.Count >= MaxDownloadAccessRules)
                return false;
            list = new List<ProtoId<AccessLevelPrototype>>();
            accessComp.AccessRules[normPath] = list;
        }

        if (!list.Contains(tag))
        {
            if (list.Count >= MaxDownloadAccessTagsPerRule)
                return false;
            list.Add(tag);
        }
        return true;
    }

    public bool RemoveDownloadAccessTag(EntityUid serverHostOrComp, string filePath, ProtoId<AccessLevelPrototype> tag)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (!accessComp.AccessRules.TryGetValue(normPath, out var list))
            return false;

        return list.Remove(tag);
    }

    public bool ClearDownloadAccessRule(EntityUid serverHostOrComp, string filePath)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return false;

        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath) || normPath.Length > MaxDownloadAccessPathLength)
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        if (!accessComp.AccessRules.ContainsKey(normPath) && accessComp.AccessRules.Count >= MaxDownloadAccessRules)
            return false;

        accessComp.AccessRules[normPath] = new List<ProtoId<AccessLevelPrototype>>();
        return true;
    }

    public Dictionary<string, List<ProtoId<AccessLevelPrototype>>> GetAllDownloadAccessRules(EntityUid serverHostOrComp)
    {
        var result = new Dictionary<string, List<ProtoId<AccessLevelPrototype>>>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return result;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        foreach (var (path, tags) in accessComp.AccessRules)
            result[path] = new List<ProtoId<AccessLevelPrototype>>(tags);

        return result;
    }

    public bool IsFileAvailableForDownload(EntityUid serverHostOrComp, string filePath)
    {
        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath))
            return false;

        var accessComp = EnsureDownloadAccessComponent(serverHostOrComp);
        if (accessComp.DisabledFiles.Contains(normPath))
            return false;

        if (accessComp.WhitelistOnly)
            return accessComp.AllowedFiles.Contains(normPath);

        return true;
    }

    public bool SetFileAvailableForDownload(EntityUid serverHostOrComp, string filePath, bool available)
    {
        if (!TryGetDataServer(serverHostOrComp, out var srv))
            return false;

        var normPath = SharedFileSystemSystem.NormalizePath(filePath);
        if (string.IsNullOrWhiteSpace(normPath) || normPath.Length > MaxDownloadAccessPathLength)
            return false;

        var accessComp = EnsureDownloadAccessComponent(srv.Owner);
        if (available)
        {
            accessComp.DisabledFiles.Remove(normPath);
            if (accessComp.WhitelistOnly)
                accessComp.AllowedFiles.Add(normPath);
        }
        else
        {
            accessComp.DisabledFiles.Add(normPath);
            accessComp.AllowedFiles.Remove(normPath);
        }

        return true;
    }
}
