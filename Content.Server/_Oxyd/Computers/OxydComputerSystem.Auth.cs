using System.Linq;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Disks;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Lock;
using Content.Shared.PDA;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers;

public sealed partial class OxydComputerSystem
{
    [SubscribeLocalEvent]
    private void OnUnlockWithPassword(Entity<OxydComputerComponent> ent, ref ComputerUnlockWithPasswordMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!ent.Comp.SoftwareLocked)
            return;

        var candidate = ComputerRateLimitSystem.Clamp((args.Secret ?? string.Empty).Trim(), 128);
        var matchesPassword =
            !string.IsNullOrEmpty(ent.Comp.LockPassword) &&
            string.Equals(ent.Comp.LockPassword, candidate, StringComparison.Ordinal);
        var matchesKey =
            !string.IsNullOrEmpty(ent.Comp.LockKeySecret) &&
            string.Equals(ent.Comp.LockKeySecret, candidate, StringComparison.Ordinal);

        if (matchesPassword || matchesKey)
        {
            UnlockSoftwareLock(ent.Owner, ent.Comp, matchesKey ? "Unlocked via key secret." : "Unlocked via password.");
            return;
        }

        ent.Comp.LockStatusMessage = "Authentication failed: invalid password or key.";
        Dirty(ent);
        UpdateComputerDisplayUi(ent.Owner, ent.Comp);
        SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Error, "SECURITY", args.Actor, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnUnlockWithKeyFile(Entity<OxydComputerComponent> ent, ref ComputerUnlockWithKeyFileMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!ent.Comp.SoftwareLocked)
            return;

        if (!string.IsNullOrEmpty(ent.Comp.LockKeySecret) &&
            TryFindMatchingKeyFile(ent.Owner, ent.Comp.LockKeySecret, includeLocalHdd: true, out var matchedPath))
        {
            UnlockSoftwareLock(ent.Owner, ent.Comp, $"Unlocked via key file {matchedPath}.");
            SendComputerToast(ent.Owner, $"Unlocked via key file {matchedPath}.", ComputerToastSeverity.Success, "SECURITY", args.Actor, ent.Comp);
            return;
        }

        if (ent.Comp.RequiredAccessTags.Count > 0 &&
            TryFindMatchingAccFileForLock(ent.Owner, ent.Comp, out var accPath))
        {
            UnlockSoftwareLock(ent.Owner, ent.Comp, $"Unlocked via access codes {accPath}.");
            SendComputerToast(ent.Owner, $"Unlocked via access codes {accPath}.", ComputerToastSeverity.Success, "SECURITY", args.Actor, ent.Comp);
            return;
        }

        ent.Comp.LockStatusMessage = "No matching .key or authorized .acc file found on inserted disk / drive.";
        Dirty(ent);
        UpdateComputerDisplayUi(ent.Owner, ent.Comp);
        SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Warning, "SECURITY", args.Actor, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnUnlockWithId(Entity<OxydComputerComponent> ent, ref ComputerUnlockWithIdMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!ent.Comp.SoftwareLocked)
            return;

        if (ent.Comp.RequiredAccessTags.Count == 0)
        {
            ent.Comp.LockStatusMessage = "This computer is not configured for ID access unlock.";
            Dirty(ent);
            UpdateComputerDisplayUi(ent.Owner, ent.Comp);
            SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Warning, "SECURITY", args.Actor, ent.Comp);
            return;
        }

        var cards = GetInsertedIdCards(ent.Owner);
        if (cards.Count == 0)
        {
            ent.Comp.LockStatusMessage = "No ID card inserted in computer ID slot (or swipe an ID card on a card scanner).";
            Dirty(ent);
            UpdateComputerDisplayUi(ent.Owner, ent.Comp);
            SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Warning, "SECURITY", args.Actor, ent.Comp);
            return;
        }

        foreach (var cardUid in cards)
        {
            if (TryUnlockWithCard(ent.Owner, cardUid, out _))
                return;
        }

        ent.Comp.LockStatusMessage = "Access denied: inserted ID card lacks required clearance.";
        Dirty(ent);
        UpdateComputerDisplayUi(ent.Owner, ent.Comp);
        SendComputerToast(ent.Owner, ent.Comp.LockStatusMessage, ComputerToastSeverity.Error, "SECURITY", args.Actor, ent.Comp);
    }

    public bool TryUnlockWithCard(EntityUid compUid, EntityUid cardUid, out string message)
    {
        message = string.Empty;
        if (!_computerQuery.TryComp(compUid, out var comp) || !comp.SoftwareLocked)
            return false;

        if (comp.RequiredAccessTags.Count == 0)
        {
            message = "This computer does not accept ID card unlock.";
            return false;
        }

        var cardTags = _access.FindAccessTags(cardUid);
        if (SatisfiesRequiredAccess(comp, cardTags))
        {
            var cardName = MetaData(cardUid).EntityName;
            UnlockSoftwareLock(compUid, comp, $"Unlocked via ID card ({cardName}).");
            message = $"Computer unlocked ({cardName}).";
            return true;
        }

        comp.LockStatusMessage = "Access denied: ID card lacks required access clearance.";
        Dirty(compUid, comp);
        UpdateComputerDisplayUi(compUid, comp);
        message = "Access denied: ID card lacks required access clearance.";
        return false;
    }

    public bool TryFindMatchingKeyFile(EntityUid compUid, string expectedSecret, bool includeLocalHdd, out string matchedPath)
    {
        matchedPath = string.Empty;
        if (string.IsNullOrEmpty(expectedSecret))
            return false;

        // Check inserted removable disk (PDA disk slot or modular computer disk bay) first.
        if (_computerQuery.TryComp(compUid, out var comp) &&
            comp.HostMachine is { Valid: true } hostUid &&
            TryComp<PdaComponent>(hostUid, out var pda))
        {
            var pdaDisk = pda.DiskSlot.ContainerSlot != null ? pda.DiskSlot.Item : pda.ContainedDisk;
            if (pdaDisk is { Valid: true } pd && Exists(pd) && TryComp<FileSystemComponent>(pd, out var pdaDiskFs))
            {
                foreach (var kf in _fileSystem.GetFilesByType<PasswordKeyVirtualFile>(pd, pdaDiskFs))
                {
                    if (string.Equals(kf.KeySecret, expectedSecret, StringComparison.Ordinal))
                    {
                        matchedPath = kf.FullPath;
                        return true;
                    }
                }
            }
        }

        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotDiskModule, out var diskSlot) &&
            diskSlot.Item is { Valid: true } diskUid &&
            Exists(diskUid) &&
            TryComp<FileSystemComponent>(diskUid, out var diskFs))
        {
            foreach (var kf in _fileSystem.GetFilesByType<PasswordKeyVirtualFile>(diskUid, diskFs))
            {
                if (string.Equals(kf.KeySecret, expectedSecret, StringComparison.Ordinal))
                {
                    matchedPath = kf.FullPath;
                    return true;
                }
            }
        }

        if (includeLocalHdd &&
            _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) &&
            driveUid != null && fs != null)
        {
            foreach (var kf in _fileSystem.GetFilesByType<PasswordKeyVirtualFile>(driveUid.Value, fs))
            {
                if (string.Equals(kf.KeySecret, expectedSecret, StringComparison.Ordinal))
                {
                    matchedPath = kf.FullPath;
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryFindMatchingAccFileForLock(EntityUid compUid, OxydComputerComponent comp, out string matchedPath)
    {
        matchedPath = string.Empty;
        var drivesToCheck = new List<(EntityUid Uid, FileSystemComponent Fs)>();

        if (comp.HostMachine is { Valid: true } hostUid && TryComp<PdaComponent>(hostUid, out var pda))
        {
            var pdaDisk = pda.DiskSlot.ContainerSlot != null ? pda.DiskSlot.Item : pda.ContainedDisk;
            if (pdaDisk is { Valid: true } pd && Exists(pd) && TryComp<FileSystemComponent>(pd, out var pdaDiskFs))
                drivesToCheck.Add((pd, pdaDiskFs));
        }

        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotDiskModule, out var diskSlot) &&
            diskSlot.Item is { Valid: true } diskUid &&
            Exists(diskUid) &&
            TryComp<FileSystemComponent>(diskUid, out var diskFs))
        {
            drivesToCheck.Add((diskUid, diskFs));
        }

        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) && driveUid != null && fs != null)
            drivesToCheck.Add((driveUid.Value, fs));

        foreach (var (dUid, dFs) in drivesToCheck)
        {
            foreach (var acc in _fileSystem.GetFilesByType<AccessCodesVirtualFile>(dUid, dFs))
            {
                if (acc.IsEncrypted)
                    continue;

                if (SatisfiesRequiredAccess(comp, acc.AccessTags))
                {
                    matchedPath = acc.FullPath;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Collects all available access tags from the computer's physically inserted ID cards,
    /// active OS-level authenticated session, unencrypted /keys/*.acc files (HDD and inserted disk),
    /// and optionally an explicitly swiped <see cref="IdCardComponent"/> entity.
    /// Never reads worn/unauthenticated ID cards from an actor mob.
    /// </summary>
    public HashSet<ProtoId<AccessLevelPrototype>> CollectAvailableAccessTags(
        EntityUid compUid,
        EntityUid? actor = null,
        OxydComputerComponent? comp = null)
    {
        var tags = new HashSet<ProtoId<AccessLevelPrototype>>();
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return tags;

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
            {
                foreach (var t in _access.FindAccessTags(cardUid))
                    tags.Add(t);
            }
        }

        foreach (var t in comp.OsAuthAccessTags)
            tags.Add(t);

        if (actor is { Valid: true } cardEntity && Exists(cardEntity) && HasComp<IdCardComponent>(cardEntity))
        {
            foreach (var t in _access.FindAccessTags(cardEntity))
                tags.Add(t);
        }

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out _, out var activeAcc))
        {
            foreach (var t in activeAcc.AccessTags)
                tags.Add(t);
        }
        else if (string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath))
        {
            foreach (var (_, acc) in GetAccessibleAccFiles(compUid))
            {
                foreach (var t in acc.AccessTags)
                    tags.Add(t);
            }
        }

        return tags;
    }

    /// <summary>
    /// Checks whether the computer or acting user possesses ANY tag in <paramref name="requiredTags"/>
    /// (also returning a descriptive credential source label).
    /// </summary>
    public bool HasAnyAccessTag(
        EntityUid compUid,
        EntityUid? actor,
        IEnumerable<ProtoId<AccessLevelPrototype>> requiredTags,
        out string matchedSourceLabel,
        bool includeSystemAdmin = false,
        OxydComputerComponent? comp = null)
    {
        matchedSourceLabel = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        var reqSet = new HashSet<ProtoId<AccessLevelPrototype>>(requiredTags);
        if (includeSystemAdmin)
            reqSet.Add(SystemAdminAccess);
        if (reqSet.Count == 0)
            return false;

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
            {
                var cardTags = _access.FindAccessTags(cardUid);
                if (reqSet.Any(cardTags.Contains))
                {
                    matchedSourceLabel = TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName)
                        ? idCard.FullName
                        : MetaData(cardUid).EntityName;
                    return true;
                }
            }
        }

        if (comp.OsAuthAccessTags.Count > 0 && reqSet.Any(comp.OsAuthAccessTags.Contains))
        {
            matchedSourceLabel = !string.IsNullOrWhiteSpace(comp.OsAuthLabel)
                ? $"OS Session ({comp.OsAuthLabel})"
                : "OS Session";
            return true;
        }

        if (actor is { Valid: true } cardEntity && Exists(cardEntity) && HasComp<IdCardComponent>(cardEntity))
        {
            var cardTags = _access.FindAccessTags(cardEntity);
            if (reqSet.Any(cardTags.Contains))
            {
                matchedSourceLabel = TryComp<IdCardComponent>(cardEntity, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName)
                    ? idCard.FullName
                    : MetaData(cardEntity).EntityName;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out _, out var activeAcc))
        {
            if (reqSet.Any(activeAcc.AccessTags.Contains))
            {
                matchedSourceLabel = string.IsNullOrWhiteSpace(activeAcc.OwnerName) ? activeAcc.FullPath : activeAcc.OwnerName;
                return true;
            }
            return false;
        }

        foreach (var (_, acc) in GetAccessibleAccFiles(compUid))
        {
            if (reqSet.Any(acc.AccessTags.Contains))
            {
                matchedSourceLabel = string.IsNullOrWhiteSpace(acc.OwnerName) ? acc.FullPath : acc.OwnerName;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Collects all distinct access level tags currently held by the computer's active
    /// authentication context (inserted ID card, OS auth session, actor ID card, or .acc file).
    /// </summary>
    public List<ProtoId<AccessLevelPrototype>> GetEffectiveAccessTags(
        EntityUid compUid,
        EntityUid? actor,
        OxydComputerComponent? comp = null)
    {
        var result = new List<ProtoId<AccessLevelPrototype>>();
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return result;

        var seen = new HashSet<ProtoId<AccessLevelPrototype>>();
        void AddRange(IEnumerable<ProtoId<AccessLevelPrototype>> tags)
        {
            foreach (var tag in tags)
            {
                if (seen.Add(tag))
                    result.Add(tag);
            }
        }

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
                AddRange(_access.FindAccessTags(cardUid));
        }

        if (comp.OsAuthAccessTags.Count > 0)
            AddRange(comp.OsAuthAccessTags);

        if (actor is { Valid: true } cardEntity && Exists(cardEntity) && HasComp<IdCardComponent>(cardEntity))
            AddRange(_access.FindAccessTags(cardEntity));

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out _, out var activeAcc))
        {
            AddRange(activeAcc.AccessTags);
        }
        else
        {
            foreach (var (_, acc) in GetAccessibleAccFiles(compUid))
                AddRange(acc.AccessTags);
        }

        return result;
    }

    /// <summary>
    /// Returns true if the computer has any software lock credential configured
    /// (password, key-based password, or required ID access set).
    /// </summary>
    public static bool HasSoftwareLockConfigured(OxydComputerComponent comp)
    {
        return !string.IsNullOrEmpty(comp.LockPassword) ||
               !string.IsNullOrEmpty(comp.SshPassword) ||
               !string.IsNullOrEmpty(comp.LockKeySecret) ||
               comp.RequiredAccessTags.Count > 0;
    }

    /// <summary>
    /// Authenticates an OS-level user session on this computer from a swiped ID card.
    /// Read/control apps (Cameras, APC, Atmos, Station Records, Comms, Downloader) inherit these access tags
    /// without requiring the card to remain physically inserted in a slot.
    /// </summary>
    public bool AuthenticateOsSession(
        EntityUid compUid,
        EntityUid cardUid,
        EntityUid? user = null,
        OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false) || !Exists(cardUid))
            return false;

        if (comp.Template == ComputerTemplate.Pda)
            return false;

        var tags = _access.FindAccessTags(cardUid);
        comp.OsAuthAccessTags.Clear();
        foreach (var t in tags)
            comp.OsAuthAccessTags.Add(t);

        var fullName = string.Empty;
        var jobTitle = string.Empty;
        if (TryComp<IdCardComponent>(cardUid, out var idCard))
        {
            fullName = idCard.FullName ?? string.Empty;
            jobTitle = idCard.LocalizedJobTitle ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(fullName))
            fullName = MetaData(cardUid).EntityName;

        comp.OsSuppressInsertedIdCards = false;
        comp.OsAuthUserName = fullName;
        comp.OsAuthJobTitle = jobTitle;
        comp.OsAuthLabel = !string.IsNullOrWhiteSpace(jobTitle) ? $"{fullName} ({jobTitle})" : fullName;
        Dirty(compUid, comp);

        RaiseOsAuthChanged(compUid, comp);
        return true;
    }

    /// <summary>
    /// Authenticates the OS-level session from the actor's held ID/PDA, an inserted slot ID card,
    /// or the actor's worn ID card (when physically in range and the device has an ID reader/slot or is a PDA).
    /// </summary>
    public bool TryAuthenticateOsSessionFromActor(
        EntityUid compUid,
        EntityUid actor,
        out string message,
        OxydComputerComponent? comp = null)
    {
        message = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false) || !comp.IsBooted)
        {
            message = "Computer is not running.";
            return false;
        }

        var hostUid = comp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : compUid;
        if (comp.Template == ComputerTemplate.Pda)
        {
            message = "PDAs use their inserted ID card.";
            return false;
        }

        var hasReader = _statsQuery.TryComp(compUid, out var stats) && stats.HasModuleSink(ComputerDevicePorts.SinkModuleIdReader);
        if (!hasReader)
        {
            message = "No ID card reader installed.";
            _popup.PopupEntity(message, hostUid, actor);
            return false;
        }

        var inPhysicalRange = Exists(actor) &&
                              (comp.Template == ComputerTemplate.Pda || _interaction.InRangeUnobstructed(actor, hostUid));

        EntityUid? cardUid = null;

        // 1) Active held item (loose ID card or PDA containing an ID card) when in physical range.
        if (inPhysicalRange && _hands.TryGetActiveItem(actor, out var held))
        {
            if (HasComp<IdCardComponent>(held.Value))
            {
                cardUid = held.Value;
            }
            else if (TryComp<PdaComponent>(held.Value, out var heldPda) &&
                     heldPda.ContainedId is { Valid: true } pdaCard &&
                     Exists(pdaCard))
            {
                cardUid = pdaCard;
            }
        }

        // 2) Card currently inserted in this device's physical ID slot or PDA ID slot.
        if (cardUid == null && TryGetInsertedIdCard(compUid, out var insertedCard))
            cardUid = insertedCard;

        // 3) Actor's worn/carried ID card when physically in range.
        if (cardUid == null && inPhysicalRange && _idCard.TryFindIdCard(actor, out var foundCard))
            cardUid = foundCard.Owner;

        if (cardUid == null || !Exists(cardUid.Value))
        {
            message = inPhysicalRange
                ? "Hold, wear, or insert an ID card to authenticate."
                : "No ID card inserted in remote device.";
            _popup.PopupEntity(message, hostUid, actor);
            return false;
        }

        if (!AuthenticateOsSession(compUid, cardUid.Value, actor, comp))
        {
            message = "Unable to read ID card.";
            return false;
        }

        _audio.PlayPvs(OsSwipeSound, hostUid);
        message = $"Authenticated: {comp.OsAuthLabel}";
        _popup.PopupEntity(message, hostUid, actor);
        return true;
    }

    /// <summary>
    /// Clears any active OS-level user authentication session on this computer (swiped ID and selected .acc).
    /// As long as an ID card is still physically in a slot, the computer will not log out.
    /// </summary>
    public bool ClearOsSession(EntityUid compUid, OxydComputerComponent? comp = null, bool suppressInsertedCards = false)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (GetInsertedIdCards(compUid).Count > 0)
        {
            if (comp.OsSuppressInsertedIdCards)
            {
                comp.OsSuppressInsertedIdCards = false;
                Dirty(compUid, comp);
                RaiseOsAuthChanged(compUid, comp);
            }

            return false;
        }

        var hadSession = !string.IsNullOrEmpty(comp.OsAuthLabel) ||
                         comp.OsAuthAccessTags.Count > 0 ||
                         !string.IsNullOrEmpty(comp.OsActiveAccFilePath) ||
                         comp.OsSuppressInsertedIdCards ||
                         comp.AuthenticatedRemoteServerGuids.Count > 0;
        if (!hadSession)
            return true;

        comp.OsAuthUserName = string.Empty;
        comp.OsAuthJobTitle = string.Empty;
        comp.OsAuthLabel = string.Empty;
        comp.OsAuthAccessTags.Clear();
        comp.OsActiveAccFilePath = null;
        comp.OsSuppressInsertedIdCards = false;
        comp.AuthenticatedRemoteServerGuids.Clear();
        Dirty(compUid, comp);

        RaiseOsAuthChanged(compUid, comp);
        return true;
    }

    /// <summary>
    /// Logs out the OS-level user authentication session. If any ID card is physically inserted
    /// in a slot, attempts to eject it into the user's hands first; as long as an ID card remains
    /// physically in a slot, the session will not log out.
    /// </summary>
    public bool TryLogoutOsSession(
        EntityUid compUid,
        EntityUid? actor,
        out string message,
        OxydComputerComponent? comp = null)
    {
        message = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
        {
            message = "Computer unavailable.";
            return false;
        }

        if (comp.Template == ComputerTemplate.Pda)
        {
            message = "PDAs use their inserted ID card.";
            return false;
        }

        var insertedBefore = GetInsertedIdCards(compUid);
        var ejectedCount = 0;
        if (insertedBefore.Count > 0)
            TryEjectInsertedIdCards(compUid, actor, out ejectedCount, comp);

        if (GetInsertedIdCards(compUid).Count > 0)
        {
            message = "Cannot log out while an ID card is still inserted.";
            return false;
        }

        ClearOsSession(compUid, comp);
        message = ejectedCount > 0
            ? "Ejected ID card and logged out."
            : "OS session logged out.";
        return true;
    }

    private bool IsUserPhysicallyNearHost(EntityUid compUid, EntityUid? hostUid, EntityUid user)
    {
        var anchor = hostUid is { Valid: true } h && Exists(h) ? h : compUid;
        var current = anchor;
        while (_container.TryGetContainingContainer((current, null), out var container))
        {
            if (container.Owner == user)
                return true;
            current = container.Owner;
        }

        return _interaction.InRangeUnobstructed(user, current);
    }

    public bool TryEjectInsertedIdCards(
        EntityUid compUid,
        EntityUid? actor,
        out int ejectedCount,
        OxydComputerComponent? comp = null)
    {
        ejectedCount = 0;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (actor is not { Valid: true } user || !Exists(user))
            return GetInsertedIdCards(compUid).Count == 0;

        if (!IsUserPhysicallyNearHost(compUid, comp.HostMachine, user))
            return GetInsertedIdCards(compUid).Count == 0;

        if (comp.HostMachine is { } hostUid && Exists(hostUid))
        {
            if (TryComp<PdaComponent>(hostUid, out var pda) &&
                pda.IdSlot.ContainerSlot != null &&
                pda.IdSlot.Item is { Valid: true } pdaCard &&
                Exists(pdaCard) &&
                HasComp<IdCardComponent>(pdaCard) &&
                _itemSlots.TryEjectToHands(hostUid, pda.IdSlot, user))
            {
                ejectedCount++;
            }

            if (TryComp<ItemSlotsComponent>(hostUid, out var hostSlots))
            {
                foreach (var slot in hostSlots.Slots.Values)
                {
                    if (slot.Item is { Valid: true } sId &&
                        Exists(sId) &&
                        HasComp<IdCardComponent>(sId) &&
                        _itemSlots.TryEjectToHands(hostUid, slot, user))
                    {
                        ejectedCount++;
                    }
                }
            }
        }

        var orderedParts = new List<EntityUid>();
        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotIdModule, out var idMod1) && idMod1.Item is { Valid: true } p1)
            orderedParts.Add(p1);
        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotIdModuleSecondary, out var idMod2) && idMod2.Item is { Valid: true } p2)
            orderedParts.Add(p2);
        foreach (var extra in GetInstalledHardwareEntities(compUid).OrderBy(e => e.Id))
        {
            if (!orderedParts.Contains(extra))
                orderedParts.Add(extra);
        }

        foreach (var part in orderedParts)
        {
            if (TryComp<ComputerIdCardSlotModuleComponent>(part, out var reader) &&
                reader.Mode == ComputerCardReaderMode.Slot &&
                TryGetSlotSafe(part, reader.CardSlotId, out var cardSlot) &&
                cardSlot.Item is { Valid: true } slotCard &&
                Exists(slotCard) &&
                HasComp<IdCardComponent>(slotCard) &&
                _itemSlots.TryEjectToHands(part, cardSlot, user))
            {
                ejectedCount++;
            }
        }

        return GetInsertedIdCards(compUid).Count == 0;
    }

    public bool TrySelectOsAccFile(EntityUid compUid, string? pathOrKey, out string message, OxydComputerComponent? comp = null)
    {
        message = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
        {
            message = "Computer unavailable.";
            return false;
        }

        if (comp.Template == ComputerTemplate.Pda)
        {
            message = "PDAs use their inserted ID card.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(pathOrKey))
        {
            if (comp.OsActiveAccFilePath == null)
                return true;

            comp.OsActiveAccFilePath = null;
            Dirty(compUid, comp);
            RaiseOsAuthChanged(compUid, comp);
            message = "Cleared .acc session credential.";
            return true;
        }

        if (!TryResolveAccFile(compUid, pathOrKey, out var resolvedKey, out var accFile))
        {
            message = $"Valid unencrypted .acc file not found: '{pathOrKey}'.";
            return false;
        }

        comp.OsActiveAccFilePath = resolvedKey;
        comp.OsSuppressInsertedIdCards = false;
        Dirty(compUid, comp);
        RaiseOsAuthChanged(compUid, comp);

        var holder = string.IsNullOrWhiteSpace(accFile.OwnerName) ? resolvedKey : accFile.OwnerName;
        message = $"Loaded credentials from {holder} ({resolvedKey}).";
        return true;
    }

    public bool SetOsSessionFromCredentials(
        EntityUid compUid,
        IEnumerable<ProtoId<AccessLevelPrototype>> tags,
        string userName,
        string jobTitle,
        string label,
        OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (comp.Template == ComputerTemplate.Pda)
            return false;

        comp.OsAuthAccessTags.Clear();
        foreach (var tag in tags)
            comp.OsAuthAccessTags.Add(tag);

        comp.OsAuthUserName = userName ?? string.Empty;
        comp.OsAuthJobTitle = jobTitle ?? string.Empty;
        comp.OsAuthLabel = label ?? string.Empty;
        comp.OsSuppressInsertedIdCards = false;
        Dirty(compUid, comp);

        RaiseOsAuthChanged(compUid, comp);
        return true;
    }

    public string GetEffectiveOsAuthDisplayLabel(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return string.Empty;

        if (!string.IsNullOrWhiteSpace(comp.OsAuthLabel))
            return comp.OsAuthLabel;

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out var key, out var acc))
        {
            return string.IsNullOrWhiteSpace(acc.OwnerName) ? key : $"{acc.OwnerName} (.acc)";
        }

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
            {
                if (TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName))
                {
                    return !string.IsNullOrWhiteSpace(idCard.LocalizedJobTitle)
                        ? $"{idCard.FullName} ({idCard.LocalizedJobTitle})"
                        : idCard.FullName;
                }

                var name = MetaData(cardUid).EntityName;
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }

        return string.Empty;
    }

    public void GetEffectiveSessionCredentials(
        EntityUid compUid,
        out HashSet<ProtoId<AccessLevelPrototype>> tags,
        out string label,
        bool includeBareMetalPassiveAcc = true,
        OxydComputerComponent? comp = null)
    {
        tags = new HashSet<ProtoId<AccessLevelPrototype>>();
        label = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        var labelParts = new List<string>();

        if (!comp.OsSuppressInsertedIdCards)
        {
            foreach (var cardUid in GetInsertedIdCards(compUid))
            {
                foreach (var t in _access.FindAccessTags(cardUid))
                    tags.Add(t);

                var cardName = TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName)
                    ? idCard.FullName
                    : MetaData(cardUid).EntityName;
                if (!string.IsNullOrWhiteSpace(cardName))
                    labelParts.Add(cardName);
            }
        }

        if (comp.Template == ComputerTemplate.Pda)
        {
            label = string.Join(", ", labelParts.Distinct());
            return;
        }

        if (comp.OsAuthAccessTags.Count > 0)
        {
            foreach (var t in comp.OsAuthAccessTags)
                tags.Add(t);

            if (!string.IsNullOrWhiteSpace(comp.OsAuthLabel))
                labelParts.Add(comp.OsAuthLabel);
        }

        if (!string.IsNullOrWhiteSpace(comp.OsActiveAccFilePath) &&
            TryResolveAccFile(compUid, comp.OsActiveAccFilePath, out var accKey, out var activeAcc))
        {
            foreach (var t in activeAcc.AccessTags)
                tags.Add(t);

            labelParts.Add(string.IsNullOrWhiteSpace(activeAcc.OwnerName) ? accKey : activeAcc.OwnerName);
        }
        else if (includeBareMetalPassiveAcc &&
                 !(comp.BootProgram is { Valid: true } bootUid &&
                   _programQuery.TryComp(bootUid, out var bootProg) &&
                   bootProg.IsOperatingSystem))
        {
            foreach (var (key, acc) in GetAccessibleAccFiles(compUid))
            {
                foreach (var t in acc.AccessTags)
                    tags.Add(t);
                labelParts.Add(string.IsNullOrWhiteSpace(acc.OwnerName) ? key : acc.OwnerName);
            }
        }

        label = string.Join(", ", labelParts.Distinct());
    }

    public bool CheckProgramAccess(
        EntityUid compUid,
        IEnumerable<ProtoId<AccessLevelPrototype>> requiredAnyTags,
        out string authorizedByLabel,
        bool includeSystemAdmin = true,
        OxydComputerComponent? comp = null)
    {
        authorizedByLabel = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        GetEffectiveSessionCredentials(compUid, out var heldTags, out authorizedByLabel, includeBareMetalPassiveAcc: true, comp);
        if (heldTags.Count == 0)
            return false;

        if (includeSystemAdmin && heldTags.Contains(SystemAdminAccess))
            return true;

        foreach (var req in requiredAnyTags)
        {
            if (heldTags.Contains(req))
                return true;
        }

        authorizedByLabel = string.Empty;
        return false;
    }

    public bool CheckProgramTargetAccess(
        EntityUid compUid,
        EntityUid targetDevice,
        out string authorizedByLabel,
        bool includeSystemAdmin = true,
        OxydComputerComponent? comp = null)
    {
        authorizedByLabel = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false) || !Exists(targetDevice))
            return false;

        if (!TryComp<AccessReaderComponent>(targetDevice, out var reader) || !reader.Enabled)
        {
            authorizedByLabel = "Unrestricted";
            return true;
        }

        GetEffectiveSessionCredentials(compUid, out var heldTags, out authorizedByLabel, includeBareMetalPassiveAcc: true, comp);
        if (heldTags.Count == 0)
            return false;

        if (includeSystemAdmin && heldTags.Contains(SystemAdminAccess))
            return true;

        if (_access.AreAccessTagsAllowed(heldTags, reader))
            return true;

        authorizedByLabel = string.Empty;
        return false;
    }

    private void ClearCardBackedOsSessionAuth(EntityUid compUid, OxydComputerComponent comp)
    {
        if (IsJailbrokenOs(compUid))
            return;

        if (comp.OsAuthAccessTags.Count == 0 && string.IsNullOrEmpty(comp.OsAuthLabel))
            return;

        var remainingCards = GetInsertedIdCards(compUid);
        if (remainingCards.Count == 0)
        {
            comp.OsAuthAccessTags.Clear();
            comp.OsAuthLabel = string.Empty;
            comp.OsAuthUserName = string.Empty;
            comp.OsAuthJobTitle = string.Empty;
            Dirty(compUid, comp);
            return;
        }

        // Rebuild card-sourced session tags from whatever card(s) remain inserted.
        comp.OsAuthAccessTags.Clear();
        var names = new List<string>();
        foreach (var cardUid in remainingCards)
        {
            foreach (var t in _access.FindAccessTags(cardUid))
                comp.OsAuthAccessTags.Add(t);

            var name = TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName)
                ? idCard.FullName
                : MetaData(cardUid).EntityName;
            if (!string.IsNullOrWhiteSpace(name))
                names.Add(name);
        }

        comp.OsAuthLabel = string.Join(", ", names.Distinct());
        Dirty(compUid, comp);
    }

    [SubscribeLocalEvent]
    private void OnCardReaderChanged(Entity<OxydComputerComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        if (ent.Comp.OsSuppressInsertedIdCards)
        {
            ent.Comp.OsSuppressInsertedIdCards = false;
            Dirty(ent);
        }

        if (args.CardRemoved)
            ClearCardBackedOsSessionAuth(ent.Owner, ent.Comp);

        RaiseOsAuthChanged(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnHostLockToggled(Entity<EmbeddedComputerHostComponent> ent, ref LockToggledEvent args)
    {
        if (ent.Comp.ComputerEntity is not { } compUid || !_computerQuery.TryComp(compUid, out var comp))
            return;

        if (args.Locked)
        {
            ClearOsSession(compUid, comp, suppressInsertedCards: false);
            foreach (var progUid in comp.RunningPrograms.ToList())
            {
                if (Exists(progUid))
                    _ui.CloseUis(progUid);

                if (progUid == comp.BootProgram || !Exists(progUid))
                    continue;

                var deactEv = new ProgramDeactivatedEvent(compUid, progUid);
                RaiseLocalEvent(progUid, ref deactEv);
            }
        }
        else if (!comp.SoftwareLocked)
        {
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
        }

        UpdateComputerDisplayUi(compUid, comp);
        RaiseOsAuthChanged(compUid, comp);
    }

    [SubscribeLocalEvent]
    private void OnHostContainerChanged(Entity<EmbeddedComputerHostComponent> ent, ref EntInsertedIntoContainerMessage args)
    {
        HandleHostSlotChanged(ent, args.Container.ID, args.Entity, removed: false);
    }

    [SubscribeLocalEvent]
    private void OnHostContainerRemoved(Entity<EmbeddedComputerHostComponent> ent, ref EntRemovedFromContainerMessage args)
    {
        HandleHostSlotChanged(ent, args.Container.ID, args.Entity, removed: true);
    }

    private void HandleHostSlotChanged(Entity<EmbeddedComputerHostComponent> ent, string containerId, EntityUid item, bool removed)
    {
        if (containerId == EmbeddedComputerHostComponent.ContainerBoard ||
            ent.Comp.ComputerEntity is not { Valid: true } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        if (HasComp<IdCardComponent>(item))
        {
            comp.OsSuppressInsertedIdCards = false;
            Dirty(compUid, comp);

            if (removed)
                ClearCardBackedOsSessionAuth(compUid, comp);

            RaiseOsAuthChanged(compUid, comp);

            var readerEv = new ComputerCardReaderChangedEvent(compUid, removed);
            RelayEvent(compUid, ref readerEv);
        }
        else if (HasComp<DiskComponent>(item) || HasComp<FileSystemComponent>(item))
        {
            RaiseOsAuthChanged(compUid, comp);
        }
    }

    private void RaiseOsAuthChanged(EntityUid compUid, OxydComputerComponent comp)
    {
        var ev = new ComputerOsAuthChangedEvent(compUid);
        RelayEvent(compUid, ref ev);
    }

    /// <summary>
    /// Engages the computer's software lock and advances <see cref="OxydComputerComponent.LockEpoch"/>
    /// so any previously opened remote SSH sessions must re-authenticate.
    /// </summary>
    public void EngageSoftwareLock(EntityUid compUid, OxydComputerComponent comp)
    {
        comp.SoftwareLocked = true;
        comp.LockStatusMessage = string.Empty;
        comp.LockEpoch++;
        Dirty(compUid, comp);

        ClearOsSession(compUid, comp);

        foreach (var progUid in comp.RunningPrograms.ToList())
        {
            if (Exists(progUid))
                _ui.CloseUis(progUid);

            if (progUid == comp.BootProgram || !Exists(progUid))
                continue;

            var deactEv = new ProgramDeactivatedEvent(compUid, progUid);
            RaiseLocalEvent(progUid, ref deactEv);
        }
    }

    public static bool SatisfiesRequiredAccess(OxydComputerComponent comp, ICollection<ProtoId<AccessLevelPrototype>> heldTags)
    {
        if (comp.RequiredAccessTags.Count == 0)
            return false;

        if (comp.LockRequiresAllAccess)
            return comp.RequiredAccessTags.All(req => heldTags.Contains(req));

        return comp.RequiredAccessTags.Any(req => heldTags.Contains(req));
    }

    private void UnlockSoftwareLock(EntityUid compUid, OxydComputerComponent comp, string logReason)
    {
        comp.SoftwareLocked = false;
        comp.LockStatusMessage = string.Empty;
        Dirty(compUid, comp);

        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) && driveUid != null)
            _fileSystem.LogSystemActivity(driveUid.Value, "SEC-LOCK", logReason, comp: fs);

        UpdateComputerDisplayUi(compUid, comp);
        if (!IsHostLocked(compUid, comp))
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
    }

    public bool IsHostLocked(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        return _computerQuery.Resolve(compUid, ref comp, false) &&
               comp.HostMachine is { } hm &&
               Exists(hm) &&
               _lock.IsLocked(hm);
    }

    /// <summary>
    /// Central server validation guard for program BUI actions: ensures the program is still running on a booted,
    /// powered computer with intact power bus, and optionally verifies the host machine is not hardware-locked.
    /// </summary>
    public bool CanExecuteProgramAction(
        EntityUid progUid,
        EntityUid? actor,
        out string blockReason,
        bool checkHostLock = true)
    {
        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { } compUid || !_computerQuery.TryComp(compUid, out var comp))
        {
            blockReason = "Program is not bound to an active computer.";
            return false;
        }

        if (!comp.IsBooted || comp.PowerWireCut || (comp.RequirePowerToBoot && !comp.IsPowered))
        {
            blockReason = "Computer is powered off or not booted.";
            return false;
        }

        if (!comp.RunningPrograms.Contains(progUid))
        {
            blockReason = "Program is no longer running.";
            return false;
        }

        if (comp.SoftwareLocked)
        {
            blockReason = "Access denied: Computer is locked. Authenticate on the lock screen to unlock.";
            return false;
        }

        if (checkHostLock && IsHostLocked(compUid, comp))
        {
            blockReason = "Access denied: Host console is hardware-locked. Swipe authorized ID to unlock.";
            return false;
        }

        blockReason = string.Empty;
        return true;
    }
}
