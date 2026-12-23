using System.Linq;
using Content.Client.UserInterface.Systems.Viewport;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Shared.Player;

namespace Content.Client._Oxyd.Computers.UI;

/// <summary>
/// Implemented by ComputerDisplayWindow so the Boot program UI control can take total ownership
/// of the display viewport.
/// </summary>
public interface IComputerDisplayHost
{
    void MountBootProgram(ProgramUiControl control);
    void UnmountBootProgram(ProgramUiControl control);
}

/// <summary>
/// Implemented by OS boot programs (such as OsUiControl and EmbeddedOsUiControl) so they can
/// parent target program UI controls inside their own UI viewport while retaining full UI control.
/// </summary>
public interface IOsProgramUiHost
{
    void AttachChildProgram(EntityUid programUid, ProgramUiControl control);
    void DetachChildProgram(EntityUid programUid, ProgramUiControl control);
    void DetachAllChildPrograms();
}

/// <summary>
/// Coordinates client-side parenting between Computer Display BUIs, Boot Program BUIs, and Child Program BUIs,
/// ensuring entity-based BUIs attach cleanly in any network packet arrival order.
/// Also enforces safety interrupts (damage, player detach) that immediately close
/// docked viewport consoles and resume normal world rendering.
/// </summary>
public sealed partial class ClientComputerUiSystem : EntitySystem
{
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IUserInterfaceManager _uiManager = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;

    private readonly Dictionary<EntityUid, IComputerDisplayHost> _displays = new();
    private readonly Dictionary<EntityUid, (EntityUid ProgUid, ProgramUiControl Control)> _bootUis = new();
    private readonly Dictionary<EntityUid, Dictionary<EntityUid, ProgramUiControl>> _childUis = new();
    private readonly Dictionary<EntityUid, EntityUid?> _activePrograms = new();
    private readonly Dictionary<EntityUid, ProgramUiControl> _mountedControls = new();

    [SubscribeLocalEvent]
    private void OnComputerStateChanged(Entity<OxydComputerComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        SetActiveProgram(ent.Owner, ent.Comp.ActiveProgram);
    }

    [SubscribeLocalEvent]
    private void OnProgramStateChanged(Entity<ProgramComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        if (ent.Comp.Computer is not { } compUid || !compUid.IsValid())
            return;

        if (_ui.TryGetOpenUi<ProgramBoundUserInterface>(ent.Owner, ProgramUiKey.Key, out var progBui))
            progBui.BindResolvedComputer(compUid, ent.Comp.IsBootProgram);
    }

    [SubscribeLocalEvent]
    private void OnLocalPlayerDamageChanged(Entity<DamageableComponent> ent, ref DamageChangedEvent args)
    {
        if (_displays.Count == 0 || ent.Owner != _player.LocalEntity)
            return;

        if (args.DamageIncreased && args.InterruptsDoAfters)
            CloseDockedDisplays();
    }

    [SubscribeLocalEvent]
    private void OnLocalPlayerOxydDamageChanged(Entity<OxydDamageableComponent> ent, ref OxydDamageChangedEvent args)
    {
        if (_displays.Count == 0 || ent.Owner != _player.LocalEntity)
            return;

        if (args.DamageIncreased && args.InterruptsDoAfters)
            CloseDockedDisplays();
    }

    [SubscribeLocalEvent]
    private void OnLocalPlayerDetached(LocalPlayerDetachedEvent args)
    {
        CloseDockedDisplays();
        _uiManager.GetUIController<ViewportUIController>().ClearWorldRenderPauses();
    }

    public void CloseDockedDisplays()
    {
        if (_displays.Count == 0)
            return;

        var hosts = _displays.Values.ToList();
        for (var i = 0; i < hosts.Count; i++)
        {
            if (hosts[i] is ComputerDisplayWindow { IsDockedInViewport: true, Disposed: false } win)
                win.Close();
        }
    }

    public void SetActiveProgram(EntityUid compUid, EntityUid? activeProgUid)
    {
        _activePrograms[compUid] = activeProgUid is { } u && u.IsValid() ? u : null;
        SyncDisplayMount(compUid);
    }

    private void SyncDisplayMount(EntityUid compUid)
    {
        if (!_displays.TryGetValue(compUid, out var display))
            return;

        if (_bootUis.TryGetValue(compUid, out var boot) && boot.Control.Disposed)
        {
            _bootUis.Remove(compUid);
            boot = default;
        }

        ProgramUiControl? desiredMount = null;
        if (boot.Control != null && boot.Control is IOsProgramUiHost)
        {
            desiredMount = boot.Control;
        }
        else
        {
            var activeUid = _activePrograms.TryGetValue(compUid, out var tracked)
                ? tracked
                : TryComp<OxydComputerComponent>(compUid, out var comp)
                    ? comp.ActiveProgram
                    : null;

            if (activeUid is { } aUid &&
                _childUis.TryGetValue(compUid, out var children) &&
                children.TryGetValue(aUid, out var activeCtrl) &&
                !activeCtrl.Disposed)
            {
                desiredMount = activeCtrl;
            }
            else if (boot.Control != null && !boot.Control.Disposed)
            {
                desiredMount = boot.Control;
            }
        }

        if (_mountedControls.TryGetValue(compUid, out var currentMount) && currentMount != desiredMount)
        {
            if (!currentMount.Disposed)
                display.UnmountBootProgram(currentMount);
            _mountedControls.Remove(compUid);
        }

        if (desiredMount != null && (!_mountedControls.TryGetValue(compUid, out var existing) || existing != desiredMount))
        {
            display.MountBootProgram(desiredMount);
            _mountedControls[compUid] = desiredMount;
        }
    }

    public void RegisterDisplayHost(EntityUid compUid, IComputerDisplayHost host)
    {
        _displays[compUid] = host;
        if (TryComp<OxydComputerComponent>(compUid, out var comp) && !_activePrograms.ContainsKey(compUid))
            _activePrograms[compUid] = comp.ActiveProgram;
        SyncDisplayMount(compUid);
    }

    public void UnregisterDisplayHost(EntityUid compUid, IComputerDisplayHost host)
    {
        if (_mountedControls.TryGetValue(compUid, out var mounted))
        {
            if (!mounted.Disposed)
                host.UnmountBootProgram(mounted);
            _mountedControls.Remove(compUid);
        }

        if (_bootUis.TryGetValue(compUid, out var boot) && !boot.Control.Disposed)
            host.UnmountBootProgram(boot.Control);

        if (_displays.TryGetValue(compUid, out var existing) && existing == host)
            _displays.Remove(compUid);
    }

    public void RegisterProgramUi(EntityUid compUid, EntityUid progUid, bool isBootProgram, ProgramUiControl control)
    {
        if (control.Disposed)
            return;

        if (isBootProgram)
        {
            if (_bootUis.TryGetValue(compUid, out var oldBoot) && oldBoot.Control != control)
            {
                if (_displays.TryGetValue(compUid, out var oldDisp) && !oldBoot.Control.Disposed)
                    oldDisp.UnmountBootProgram(oldBoot.Control);
                if (oldBoot.Control is IOsProgramUiHost oldOs && !oldBoot.Control.Disposed)
                    oldOs.DetachAllChildPrograms();
            }

            _bootUis[compUid] = (progUid, control);
            SyncDisplayMount(compUid);

            // Attach any child program UIs that opened slightly before the boot OS BUI finished opening.
            if (control is IOsProgramUiHost osHost && _childUis.TryGetValue(compUid, out var children))
            {
                foreach (var (cProgUid, cCtrl) in children.ToList())
                {
                    if (cCtrl.Disposed)
                    {
                        children.Remove(cProgUid);
                        continue;
                    }

                    osHost.AttachChildProgram(cProgUid, cCtrl);
                }

                if (children.Count == 0)
                    _childUis.Remove(compUid);
            }
            return;
        }

        if (!_childUis.TryGetValue(compUid, out var dict))
        {
            dict = new Dictionary<EntityUid, ProgramUiControl>();
            _childUis[compUid] = dict;
        }

        if (dict.TryGetValue(progUid, out var oldChild) && oldChild != control)
        {
            if (_bootUis.TryGetValue(compUid, out var existingBoot) && !existingBoot.Control.Disposed && existingBoot.Control is IOsProgramUiHost existingHost)
                existingHost.DetachChildProgram(progUid, oldChild);
        }

        dict[progUid] = control;

        if (_bootUis.TryGetValue(compUid, out var bootInfo))
        {
            if (bootInfo.Control.Disposed)
            {
                _bootUis.Remove(compUid);
            }
            else if (bootInfo.Control is IOsProgramUiHost host)
            {
                host.AttachChildProgram(progUid, control);
                return;
            }
        }

        SyncDisplayMount(compUid);
    }

    public void UnregisterProgramUi(EntityUid compUid, EntityUid progUid, ProgramUiControl control)
    {
        if (_mountedControls.TryGetValue(compUid, out var mounted) && (mounted == control || mounted.Disposed))
        {
            if (_displays.TryGetValue(compUid, out var disp) && !mounted.Disposed)
                disp.UnmountBootProgram(mounted);
            _mountedControls.Remove(compUid);
        }

        if (_bootUis.TryGetValue(compUid, out var bootInfo) && (bootInfo.Control == control || bootInfo.Control.Disposed))
        {
            if (bootInfo.Control is IOsProgramUiHost osHost && !bootInfo.Control.Disposed)
                osHost.DetachAllChildPrograms();

            if (_displays.TryGetValue(compUid, out var display))
                display.UnmountBootProgram(bootInfo.Control);

            _bootUis.Remove(compUid);
        }

        if (_childUis.TryGetValue(compUid, out var dict))
        {
            dict.Remove(progUid);
            if (_bootUis.TryGetValue(compUid, out var b) && !b.Control.Disposed && b.Control is IOsProgramUiHost osHost)
                osHost.DetachChildProgram(progUid, control);

            if (dict.Count == 0)
                _childUis.Remove(compUid);
        }

        SyncDisplayMount(compUid);
    }

    public ProgramUiControl? GetBootControl(EntityUid compUid)
    {
        if (!_bootUis.TryGetValue(compUid, out var info))
            return null;

        if (info.Control.Disposed)
        {
            _bootUis.Remove(compUid);
            return null;
        }

        return info.Control;
    }

    public ProgramUiControl? GetChildControl(EntityUid compUid, EntityUid progUid)
    {
        if (!_childUis.TryGetValue(compUid, out var dict) || !dict.TryGetValue(progUid, out var ctrl))
            return null;

        if (ctrl.Disposed)
        {
            dict.Remove(progUid);
            if (dict.Count == 0)
                _childUis.Remove(compUid);
            return null;
        }

        return ctrl;
    }
}
