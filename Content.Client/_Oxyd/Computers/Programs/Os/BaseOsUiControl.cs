using System.Collections.Generic;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.GameTicking;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Clock;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Shared base control for all Operating System UI shells (NTOS Desktop, Embedded OS, PDA OS,
/// Server OS, Network Core OS, Kiosk OS).
/// Centralizes <see cref="IOsProgramUiHost"/> child program mounting/visibility, live station clock
/// updates, OS authentication/keyfile controls, running-app tab pills, installed hardware rendering,
/// and mirrored DeviceLink port rows.
/// </summary>
public abstract class BaseOsUiControl : ProgramUiControl, IOsProgramUiHost
{
    protected const string IconHome = "/Textures/Interface/home.png";
    protected const string IconSystem = "/Textures/Interface/VerbIcons/settings.svg.192dpi.png";
    protected const string IconClock = "/Textures/Interface/VerbIcons/clock.svg.192dpi.png";
    protected const string IconEject = "/Textures/Interface/VerbIcons/eject.svg.192dpi.png";

    protected readonly IEntityManager EntMan;
    protected readonly IGameTiming Timing;
    protected readonly ProgramIconResolver Icons;
    protected readonly ContentBoxContainer ChildViewport;

    private readonly Dictionary<EntityUid, ProgramUiControl> _mountedChildren = new();
    protected NetEntity? ActiveChildNet;

    private ContentLabel? _clockLabel;
    private string _clockPrefix = string.Empty;
    private int _lastStationSeconds = -1;

    protected BaseOsUiControl(bool showAllIfNoActiveChild = false)
    {
        ShowAllIfNoActiveChild = showAllIfNoActiveChild;
        EntMan = IoCManager.Resolve<IEntityManager>();
        Timing = IoCManager.Resolve<IGameTiming>();
        Icons = new ProgramIconResolver(
            EntMan,
            IoCManager.Resolve<IPrototypeManager>(),
            IoCManager.Resolve<IResourceCache>(),
            IoCManager.Resolve<IComponentFactory>());

        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;

        ChildViewport = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            Visible = false
        };
    }

    protected bool ShowAllIfNoActiveChild { get; }

    protected void RegisterClockLabel(ContentLabel label, string prefix = "")
    {
        _clockLabel = label;
        _clockPrefix = prefix;
        UpdateStationClock(force: true);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (_clockLabel != null)
            UpdateStationClock(force: false);
    }

    protected void UpdateStationClock(bool force)
    {
        if (_clockLabel == null)
            return;

        var stationTime = TimeSpan.Zero;
        if (EntMan.TrySystem<SharedClockSystem>(out var clock))
        {
            stationTime = clock.GetStationTime();
        }
        else if (EntMan.TrySystem<ClientGameTicker>(out var ticker))
        {
            stationTime = Timing.CurTime - ticker.RoundStartTimeSpan;
        }

        if (stationTime < TimeSpan.Zero)
            stationTime = TimeSpan.Zero;

        var totalSeconds = (int) stationTime.TotalSeconds;
        if (!force && totalSeconds == _lastStationSeconds)
            return;

        _lastStationSeconds = totalSeconds;
        _clockLabel.Text = $"{_clockPrefix}{stationTime.Hours:D2}:{stationTime.Minutes:D2}:{stationTime.Seconds:D2}";
    }

    protected ContentBoxContainer CreateClockBadge(string labelName, out ContentLabel clockLabel)
    {
        var clockBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            VerticalAlignment = VAlignment.Center,
            SeparationOverride = 4
        };

        var clockTex = Icons.TryLoadTexture(IconClock);
        if (clockTex != null)
        {
            clockBox.AddChild(new ContentTextureRect
            {
                Texture = clockTex,
                DisplaySize = new Vector2(13, 13),
                Modulate = Color.FromHex("#00D4FF"),
                VerticalAlignment = VAlignment.Center
            });
        }

        clockLabel = new ContentLabel
        {
            Name = labelName,
            Text = "00:00:00",
            WordWrap = false,
            FontColorOverride = Color.FromHex("#88DCE8"),
            VerticalAlignment = VAlignment.Center
        };
        clockBox.AddChild(clockLabel);
        RegisterClockLabel(clockLabel);
        return clockBox;
    }

    protected void PopulateRunningAppTabs(
        OsActiveAppsBar activeAppsBar,
        List<OsProgramEntryDto> runningPrograms,
        NetEntity? activeChildProgram,
        bool isActiveAppView,
        Vector2 iconSize,
        bool disabled = false,
        Action<NetEntity>? onSelectOverride = null)
    {
        activeAppsBar.ClearTabs();

        foreach (var prog in runningPrograms)
        {
            if (prog.IsBootProgram || prog.RunningEntity is not { } rEnt)
                continue;

            var isFocused = isActiveAppView && prog.RunningEntity == activeChildProgram;
            var capturedEnt = rEnt;
            var tabPill = CreateRunningAppTabPill(
                prog.Name,
                Icons.ResolveProgramIcon(prog),
                iconSize,
                isFocused,
                disabled,
                onSelect: () =>
                {
                    if (onSelectOverride != null)
                        onSelectOverride(capturedEnt);
                    else
                        SendProgramMessage(new OsSwitchProgramMessage(capturedEnt));
                });

            activeAppsBar.AddTab(tabPill);
        }
    }

    protected void PopulateMirroredPorts(
        ContentBoxContainer portsContainer,
        List<MirroredDevicePortInfo> ports,
        string buttonText = "Pulse",
        bool disabled = false,
        bool showEmptyPlaceholder = true,
        bool includePortName = true,
        Action<string, bool>? onInvokeOverride = null)
    {
        portsContainer.RemoveAllChildren();
        if (ports.Count == 0)
        {
            if (showEmptyPlaceholder)
            {
                portsContainer.AddChild(new ContentLabel
                {
                    Text = "No device link ports available.",
                    FontColorOverride = Color.FromHex("#8899AA")
                });
            }
            return;
        }

        foreach (var port in ports)
        {
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };
            var scope = port.IsHostPort ? "HOST" : "COMP";
            var dir = port.IsSource ? "OUT" : "IN ";
            var links = port.LinkedTargets.Count > 0 ? string.Join(", ", port.LinkedTargets) : "(none)";
            var labelText = includePortName
                ? $"[{scope} {dir}] {port.PortId} ({port.PortName}) -> {links}"
                : $"[{scope} {dir}] {port.PortId} -> {links}";

            row.AddChild(new ContentLabel
            {
                Text = labelText,
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#CCCCCC")
            });

            var trigBtn = new ContentButton { Text = buttonText, MinWidth = 58, Disabled = disabled };
            var portId = port.PortId;
            var isHost = port.IsHostPort;
            trigBtn.OnPressed += _ =>
            {
                if (onInvokeOverride != null)
                    onInvokeOverride(portId, isHost);
                else
                    SendProgramMessage(new OsInvokeDevicePortMessage(portId, isHost, "status"));
            };
            row.AddChild(trigBtn);

            portsContainer.AddChild(row);
        }
    }

    public static TextureRect AttachInsertedIdCardBackground(ContentButton authBtn, IEntityManager entMan)
    {
        Texture? tex = null;
        if (entMan.TrySystem<SpriteSystem>(out var spriteSys))
            tex = spriteSys.Frame0(new SpriteSpecifier.Rsi(new ResPath("Objects/Misc/id_cards.rsi"), "default"));

        var bg = new TextureRect
        {
            Texture = tex,
            Stretch = TextureRect.StretchMode.KeepAspectCentered,
            HorizontalExpand = true,
            VerticalExpand = true,
            ModulateSelfOverride = Color.White.WithAlpha(0.28f),
            MouseFilter = MouseFilterMode.Ignore,
            Visible = false
        };
        authBtn.AddChild(bg);
        bg.SetPositionFirst();
        return bg;
    }

    public static string FormatAuthButtonName(string osAuthLabel)
    {
        var idx = osAuthLabel.IndexOf(" (", StringComparison.Ordinal);
        return idx > 0 ? osAuthLabel[..idx] : osAuthLabel;
    }

    public static bool UpdateOsAuthControl(
        ContentButton btn,
        TextureRect insertedCardBg,
        string? osAuthLabel,
        OsHardwareSummaryDto hw,
        bool isHostLocked = false,
        bool? hasInsertedIdOverride = null)
    {
        var hasInserted = hasInsertedIdOverride ?? hw.HasInsertedIdCard;
        var hasAuth = !string.IsNullOrWhiteSpace(osAuthLabel);
        if (hasAuth)
        {
            btn.Visible = true;
            btn.Text = FormatAuthButtonName(osAuthLabel!);
            btn.Disabled = isHostLocked;
            insertedCardBg.Visible = hasInserted;
            btn.ToolTip = hasInserted
                ? $"Inserted ID: {osAuthLabel} (click to logout)"
                : $"Logout: {osAuthLabel}";
            return true;
        }

        insertedCardBg.Visible = false;
        btn.Visible = true;
        btn.Text = "Auth";
        btn.Disabled = isHostLocked || !hw.HasIdSlot;
        btn.ToolTip = hw.HasIdSlot
            ? "Swipe ID card to authenticate OS session"
            : "No ID card reader installed";
        return false;
    }

    public static string UpdateAccSelectorButton(ContentButton btn, OsHardwareSummaryDto hw)
    {
        if (hw.AvailableAccFiles.Count == 0)
        {
            btn.Visible = false;
            return string.Empty;
        }

        btn.Visible = true;
        var selected = hw.SelectedAccFile;
        var currentIdx = -1;
        if (!string.IsNullOrWhiteSpace(selected))
        {
            for (var i = 0; i < hw.AvailableAccFiles.Count; i++)
            {
                if (string.Equals(hw.AvailableAccFiles[i], selected, StringComparison.OrdinalIgnoreCase))
                {
                    currentIdx = i;
                    break;
                }
            }
        }

        var nextPath = hw.AvailableAccFiles.Count == 1 && currentIdx == 0
            ? string.Empty
            : hw.AvailableAccFiles[(currentIdx + 1) % hw.AvailableAccFiles.Count];

        if (!string.IsNullOrWhiteSpace(selected))
        {
            var shortName = selected.StartsWith("disk:", StringComparison.OrdinalIgnoreCase)
                ? $"disk:{GetVirtualFileName(selected[5..])}"
                : GetVirtualFileName(selected);
            btn.Text = $"Key: {shortName}";
            btn.Pressed = true;
            btn.ToolTip = $"Active OS .acc key: {selected}\nAvailable: {string.Join(", ", hw.AvailableAccFiles)}\nClick to cycle/clear";
        }
        else
        {
            btn.Text = $"Keys ({hw.AvailableAccFiles.Count})";
            btn.Pressed = false;
            btn.ToolTip = $"Select OS .acc access key ({string.Join(", ", hw.AvailableAccFiles)})";
        }

        return nextPath;
    }

    private static string GetVirtualFileName(string vfsPath)
    {
        var slashIdx = vfsPath.LastIndexOf('/');
        var backslashIdx = vfsPath.LastIndexOf('\\');
        var sepIdx = Math.Max(slashIdx, backslashIdx);
        return sepIdx >= 0 ? vfsPath[(sepIdx + 1)..] : vfsPath;
    }

    public static ContentPanelContainer CreateRunningAppTabPill(
        string name,
        Texture? icon,
        Vector2 iconSize,
        bool isFocused,
        bool disabled,
        Action onSelect)
    {
        var pill = new ContentPanelContainer
        {
            Name = "OsRunningAppTabPill",
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = disabled
                    ? Color.FromHex("#1A1D24")
                    : isFocused
                        ? Color.FromHex("#00D4FF44")
                        : Color.FromHex("#151D28"),
                BorderColor = disabled
                    ? Color.FromHex("#2C3240")
                    : isFocused
                        ? Color.FromHex("#00D4FF")
                        : Color.FromHex("#2C3A4D"),
                BorderThickness = new Thickness(1)
            }
        };

        var tabBtn = new ContentButton
        {
            Text = icon != null ? string.Empty : name,
            ToolTip = disabled ? $"{name} (locked)" : name,
            Icon = icon,
            IconSize = iconSize,
            IconModulate = Color.White,
            Pressed = isFocused,
            Disabled = disabled,
            Borderless = true
        };
        tabBtn.Label.Margin = icon != null
            ? new Thickness(2, 4, 2, 4)
            : new Thickness(8, 4, 8, 4);
        tabBtn.OnPressed += _ => onSelect();

        pill.AddChild(tabBtn);
        return pill;
    }

    public static void PopulateInstalledComponents(
        ContentBoxContainer container,
        ContentLabel headerLabel,
        List<OsHardwareComponentDto> components)
    {
        headerLabel.Text = $"INSTALLED COMPONENTS ({components.Count})";
        container.RemoveAllChildren();

        if (components.Count == 0)
        {
            container.AddChild(new ContentLabel
            {
                Text = "No hardware components detected.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var comp in components)
        {
            var badgeHex = comp.Category switch
            {
                "CPU" => "#00D4FF",
                "RAM" => "#66EEAA",
                "HDD" => "#FFB74D",
                "NIC" => "#7C9EFF",
                "ID" => "#E080FF",
                "DISK" => "#FFD54F",
                "BAT" => "#AED581",
                "PORT" => "#80CBC4",
                _ => "#90A4AE"
            };
            var badgeColor = Color.FromHex(badgeHex);
            var statusColor = comp.IsHealthy ? Color.FromHex("#66EEAA") : Color.FromHex("#FF6666");

            var rowPanel = new ContentPanelContainer
            {
                Name = $"InstalledComponentRow_{comp.Category}",
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#0A131E"),
                    BorderColor = Color.FromHex("#1A354B"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 8,
                    ContentMarginRightOverride = 8,
                    ContentMarginTopOverride = 5,
                    ContentMarginBottomOverride = 5
                }
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 8
            };

            var catPill = new ContentPanelContainer
            {
                MinWidth = 48,
                VerticalAlignment = VAlignment.Center,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = new Color(badgeColor.R, badgeColor.G, badgeColor.B, 0.16f),
                    BorderColor = badgeColor,
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 5,
                    ContentMarginRightOverride = 5,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            catPill.AddChild(new ContentLabel
            {
                Name = "InstalledComponentCategoryLabel",
                Text = comp.Category,
                WordWrap = false,
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = badgeColor
            });
            row.AddChild(catPill);

            var infoCol = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 1
            };
            infoCol.AddChild(new ContentLabel
            {
                Name = "InstalledComponentNameLabel",
                Text = $"{comp.Name}  [{comp.SlotName}]",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#E6F7FF")
            });
            infoCol.AddChild(new ContentLabel
            {
                Name = "InstalledComponentDetailsLabel",
                Text = comp.Details,
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#8EB4C8")
            });
            row.AddChild(infoCol);

            var statusPill = new ContentPanelContainer
            {
                MinWidth = 68,
                VerticalAlignment = VAlignment.Center,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = new Color(statusColor.R, statusColor.G, statusColor.B, 0.14f),
                    BorderColor = statusColor,
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            statusPill.AddChild(new ContentLabel
            {
                Name = "InstalledComponentStatusLabel",
                Text = comp.Status,
                WordWrap = false,
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = statusColor
            });
            row.AddChild(statusPill);

            rowPanel.AddChild(row);
            container.AddChild(rowPanel);
        }
    }

    // =========================================================================
    // IOsProgramUiHost IMPLEMENTATION (SHARED BY ALL OS SHELLS)
    // =========================================================================

    public void AttachChildProgram(EntityUid programUid, ProgramUiControl control)
    {
        if (Disposed || ChildViewport.Disposed || control.Disposed)
            return;

        if (_mountedChildren.TryGetValue(programUid, out var existing) && existing != control)
        {
            if (!existing.Disposed && existing.Parent == ChildViewport)
                ChildViewport.RemoveChild(existing);
        }

        _mountedChildren[programUid] = control;
        if (control.Parent != ChildViewport)
        {
            control.Parent?.RemoveChild(control);
            control.HorizontalExpand = true;
            control.VerticalExpand = true;
            ChildViewport.AddChild(control);
        }

        SyncVisibleChildProgram();
    }

    public void DetachChildProgram(EntityUid programUid, ProgramUiControl control)
    {
        _mountedChildren.Remove(programUid);
        if (!control.Disposed && !ChildViewport.Disposed && control.Parent == ChildViewport)
            ChildViewport.RemoveChild(control);
    }

    public void DetachAllChildPrograms()
    {
        if (!ChildViewport.Disposed)
        {
            foreach (var ctrl in _mountedChildren.Values)
            {
                if (!ctrl.Disposed && ctrl.Parent == ChildViewport)
                    ChildViewport.RemoveChild(ctrl);
            }
        }

        _mountedChildren.Clear();
    }

    [Obsolete("Controls should only be removed from UI tree instead of being disposed")]
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            DetachAllChildPrograms();

        base.Dispose(disposing);
    }

    protected void SyncVisibleChildProgram()
    {
        var targetUid = ActiveChildNet != null && EntMan.TryGetEntity(ActiveChildNet.Value, out var u)
            ? u
            : (EntityUid?) null;

        foreach (var (pUid, ctrl) in _mountedChildren)
            ctrl.Visible = ShowAllIfNoActiveChild ? (targetUid == null || pUid == targetUid.Value) : targetUid == pUid;
    }
}
