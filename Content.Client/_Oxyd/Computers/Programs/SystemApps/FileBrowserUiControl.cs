using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// File Browser program UI.
/// </summary>
public sealed class FileBrowserUiControl : ProgramUiControl
{
    private readonly ContentLabel _pathLabel;
    private readonly ContentButton _backDirBtn;
    private readonly ContentLabel _statusLabel;
    private readonly ContentBoxContainer _fileListContainer;
    private readonly ContentBoxContainer _browserPanel;
    private readonly ContentBoxContainer _previewPanel;
    private readonly ContentLabel _previewTitle;
    private readonly ContentLabel _previewBody;
    private readonly ContentButton _ejectDiskBtn;
    private readonly LayoutContainer _dropdownOverlay;

    private readonly List<(ContentPanelContainer Panel, StyleBoxFlat Style, string FullPath)> _rowEntries = new();
    private string _currentDirectory = "/";
    private int? _dragSourceIndex;
    private int? _dragTargetIndex;

    public FileBrowserUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;
        MinHeight = 0;
        RectClipContent = true;
        MouseFilter = MouseFilterMode.Pass;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            MinHeight = 0,
            RectClipContent = true,
            Margin = new Thickness(4)
        };

        var ctrlBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            Margin = new Thickness(0, 0, 0, 4)
        };
        _backDirBtn = new ContentButton { Text = "<- Back", MinWidth = 72 };
        _backDirBtn.OnPressed += _ =>
        {
            var trimmed = _currentDirectory.TrimEnd('/');
            var lastSlash = trimmed.LastIndexOf('/');
            var parent = lastSlash > 0 ? trimmed[..(lastSlash + 1)] : "/";
            SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.ChangeDirectory, parent));
        };
        _pathLabel = new ContentLabel { Text = "/", HorizontalExpand = true, VerticalAlignment = VAlignment.Center, FontColorOverride = Color.FromHex("#00D4FF") };
        _ejectDiskBtn = new ContentButton { Text = "Eject Disk", Margin = new Thickness(2, 0), MinWidth = 80, Visible = false };
        _ejectDiskBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.EjectDisk));
        ctrlBar.AddChild(_backDirBtn);
        ctrlBar.AddChild(_pathLabel);
        ctrlBar.AddChild(_ejectDiskBtn);
        root.AddChild(ctrlBar);

        _statusLabel = new ContentLabel { Text = "Ready", HorizontalExpand = true, FontColorOverride = Color.FromHex("#88CCCC"), Margin = new Thickness(0, 0, 0, 4) };
        root.AddChild(_statusLabel);

        _browserPanel = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            MinHeight = 0,
            RectClipContent = true
        };
        var scroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1f,
            VScrollEnabled = true,
            ShowScrollVisuals = true,
            MinHeight = 0
        };
        _fileListContainer = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        scroll.AddChild(_fileListContainer);
        _browserPanel.AddChild(scroll);
        root.AddChild(_browserPanel);

        _previewPanel = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, VerticalExpand = true, Visible = false };
        var pHead = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true };
        _previewTitle = new ContentLabel { Text = "File", HorizontalExpand = true, FontColorOverride = Color.FromHex("#FFE066") };
        var backBtn = new ContentButton { Text = "Back", MinWidth = 55 };
        backBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.CloseView));
        pHead.AddChild(_previewTitle);
        pHead.AddChild(backBtn);
        _previewPanel.AddChild(pHead);
        var pScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _previewBody = new ContentLabel { HorizontalExpand = true, FontColorOverride = Color.FromHex("#E0F7FA"), VerticalAlignment = VAlignment.Top };
        pScroll.AddChild(_previewBody);
        _previewPanel.AddChild(pScroll);
        root.AddChild(_previewPanel);

        AddChild(root);

        _dropdownOverlay = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        };
        AddChild(_dropdownOverlay);
    }

    private static ContentPanelContainer CreateMetricCell(string text, float minWidth, HAlignment textAlign, Color textColor)
    {
        var box = new ContentPanelContainer
        {
            MinWidth = minWidth,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Ignore,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 2,
                ContentMarginBottomOverride = 2
            }
        };
        box.AddChild(new ContentLabel
        {
            Text = text,
            HorizontalExpand = true,
            TextAlignment = textAlign,
            VerticalAlignment = VAlignment.Center,
            WordWrap = false,
            Selectable = false,
            FontColorOverride = textColor,
            MouseFilter = MouseFilterMode.Ignore
        });
        return box;
    }

    private void UpdateDragHighlights()
    {
        for (var i = 0; i < _rowEntries.Count; i++)
        {
            var style = _rowEntries[i].Style;
            if (_dragSourceIndex == i)
            {
                style.BackgroundColor = Color.FromHex("#162E44");
                style.BorderColor = OxydComputerTheme.AccentCyan;
            }
            else if (_dragTargetIndex == i && _dragSourceIndex != null)
            {
                style.BackgroundColor = Color.FromHex("#192A38");
                style.BorderColor = OxydComputerTheme.Warning;
            }
            else
            {
                style.BackgroundColor = Color.FromHex("#0B141E");
                style.BorderColor = Color.FromHex("#173347");
            }
        }
    }

    private int? FindHoveredRowIndex(Vector2 globalPos)
    {
        for (var i = 0; i < _rowEntries.Count; i++)
        {
            var panel = _rowEntries[i].Panel;
            var top = panel.GlobalPosition.Y;
            var bottom = top + panel.Height;
            if (globalPos.Y >= top && globalPos.Y <= bottom)
                return i;
        }
        return null;
    }

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);
        if (_dragSourceIndex == null)
            return;

        var hovered = FindHoveredRowIndex(args.GlobalPosition);
        if (hovered != _dragTargetIndex)
        {
            _dragTargetIndex = hovered;
            UpdateDragHighlights();
        }
    }

    protected override void KeyBindUp(GUIBoundKeyEventArgs args)
    {
        base.KeyBindUp(args);
        if (args.Function != EngineKeyFunctions.UIClick || _dragSourceIndex == null)
            return;

        var sourceIdx = _dragSourceIndex.Value;
        var targetIdx = _dragTargetIndex ?? FindHoveredRowIndex(args.PointerLocation.Position);
        _dragSourceIndex = null;
        _dragTargetIndex = null;
        UpdateDragHighlights();

        if (targetIdx == null || targetIdx.Value == sourceIdx || sourceIdx < 0 || sourceIdx >= _rowEntries.Count)
            return;

        var path = _rowEntries[sourceIdx].FullPath;
        var delta = targetIdx.Value - sourceIdx;
        var action = delta < 0 ? FileBrowserAction.MoveFileUp : FileBrowserAction.MoveFileDown;
        var steps = Math.Abs(delta);
        for (var s = 0; s < steps; s++)
            SendProgramMessage(new FileBrowserActionMessage(action, path));
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not FileBrowserUiState state)
            return;

        _pathLabel.Text = $"{state.CurrentDirectory} | HDD: {ComputerSizeFormat.FormatStorageQb(state.StorageUsedBytes)} / {ComputerSizeFormat.FormatStorageQb(state.StorageTotalBytes)}";
        _statusLabel.Text = state.HasHardDrive ? state.StatusMessage : "NO HARD DRIVE INSTALLED";
        _statusLabel.Visible = !state.HasHardDrive;
        _ejectDiskBtn.Visible = state.HasDisk;

        if (!string.IsNullOrEmpty(state.ViewedFileName))
        {
            _browserPanel.Visible = false;
            _previewPanel.Visible = true;
            var tsLabel = state.ViewedFileLastModified is { } modTs
                ? $" [Modified {modTs:hh\\:mm\\:ss}]"
                : string.Empty;
            _previewTitle.Text = $"{state.ViewedFileName}{tsLabel}";
            _previewBody.Text = state.ViewedFileContent ?? string.Empty;
            return;
        }

        _previewPanel.Visible = false;
        _browserPanel.Visible = true;
        _fileListContainer.RemoveAllChildren();
        _dropdownOverlay.RemoveAllChildren();
        _rowEntries.Clear();
        _dragSourceIndex = null;
        _dragTargetIndex = null;

        var curDir = string.IsNullOrWhiteSpace(state.CurrentDirectory) ? "/" : state.CurrentDirectory;
        if (!curDir.StartsWith('/'))
            curDir = "/" + curDir;
        if (!curDir.EndsWith('/'))
            curDir += "/";

        _currentDirectory = curDir;
        _backDirBtn.Disabled = curDir == "/";

        var isDiskDir = curDir.StartsWith("/disk/", StringComparison.OrdinalIgnoreCase);

        // Build immediate child folders under curDir
        var subFolders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (curDir == "/" && (state.HasDisk || state.Files.Any(f => f.IsOnDisk)))
            subFolders.Add("disk");

        foreach (var f in state.Files)
        {
            if (isDiskDir != f.IsOnDisk)
                continue;

            var fDir = string.IsNullOrWhiteSpace(f.Directory) ? "/" : f.Directory;
            if (!fDir.StartsWith('/'))
                fDir = "/" + fDir;
            if (!fDir.EndsWith('/'))
                fDir += "/";

            if (fDir.Length > curDir.Length && fDir.StartsWith(curDir, StringComparison.OrdinalIgnoreCase))
            {
                var rel = fDir[curDir.Length..];
                var slash = rel.IndexOf('/');
                var childName = slash >= 0 ? rel[..slash] : rel;
                if (!string.IsNullOrWhiteSpace(childName))
                    subFolders.Add(childName);
            }
        }

        foreach (var folder in subFolders)
        {
            var targetDir = $"{curDir}{folder}/";
            var folderPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                Margin = new Thickness(0, 2),
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#101D2A"),
                    BorderColor = Color.FromHex("#245270"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 4,
                    ContentMarginTopOverride = 3,
                    ContentMarginBottomOverride = 3
                }
            };
            var folderRow = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };
            var openDirBtn = new ContentButton
            {
                Text = $"[DIR] {folder}/",
                HorizontalExpand = true,
                Borderless = true,
                ToolTip = $"Open {targetDir}"
            };
            openDirBtn.Label.TextAlignment = HAlignment.Left;
            openDirBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.ChangeDirectory, targetDir));
            folderRow.AddChild(openDirBtn);
            folderPanel.AddChild(folderRow);
            _fileListContainer.AddChild(folderPanel);
        }

        var visible = state.Files.Where(f =>
        {
            if (isDiskDir)
                return f.IsOnDisk;
            if (f.IsOnDisk)
                return false;

            var fDir = string.IsNullOrWhiteSpace(f.Directory) ? "/" : f.Directory;
            if (!fDir.StartsWith('/'))
                fDir = "/" + fDir;
            if (!fDir.EndsWith('/'))
                fDir += "/";
            return fDir.Equals(curDir, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        if (visible.Count == 0 && subFolders.Count == 0)
        {
            _fileListContainer.AddChild(new ContentLabel
            {
                Text = isDiskDir && !state.HasDisk ? "(No disk inserted)" : "(Directory empty)",
                FontColorOverride = Color.Gray
            });
            return;
        }

        for (var i = 0; i < visible.Count; i++)
        {
            var file = visible[i];
            var dir = file.Directory.EndsWith('/') ? file.Directory : file.Directory + "/";
            var fullPath = $"{dir}{file.Name}.{file.Extension}";
            var isCopyProtected = file.IsCopyProtected ||
                                  (file.Extension.Equals("lathe", StringComparison.OrdinalIgnoreCase) &&
                                   (file.IsEncrypted || file.RemainingUses != null));

            var flags = string.Empty;
            if (file.IsCopyProtected && !file.IsEncrypted)
                flags += " [PROT]";
            if (file.IsEncrypted)
                flags += " [ENC]";
            if (file.RemainingUses != null)
                flags += $" [{file.RemainingUses} uses]";
            if (file.IsReadOnly)
                flags += " [RO]";

            var rowStyle = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0B141E"),
                BorderColor = Color.FromHex("#173347"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 4,
                ContentMarginTopOverride = 3,
                ContentMarginBottomOverride = 3
            };
            var rowPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                Margin = new Thickness(0, 2),
                MouseFilter = MouseFilterMode.Stop,
                PanelOverride = rowStyle
            };

            var rowIndex = i;
            rowPanel.OnKeyBindDown += args =>
            {
                if (args.Function == EngineKeyFunctions.UIClick)
                {
                    _dragSourceIndex = rowIndex;
                    _dragTargetIndex = rowIndex;
                    UpdateDragHighlights();
                    args.Handle();
                }
            };
            rowPanel.OnMouseEntered += _ =>
            {
                if (_dragSourceIndex != null && _dragTargetIndex != rowIndex)
                {
                    _dragTargetIndex = rowIndex;
                    UpdateDragHighlights();
                }
            };
            rowPanel.OnKeyBindUp += KeyBindUp;

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6,
                MouseFilter = MouseFilterMode.Pass
            };
            row.AddChild(new ContentLabel
            {
                Text = $"{file.Name}.{file.Extension}{flags}",
                HorizontalExpand = true,
                WordWrap = false,
                ClipText = true,
                Selectable = false,
                VerticalAlignment = VAlignment.Center,
                MouseFilter = MouseFilterMode.Ignore
            });

            row.AddChild(CreateMetricCell(
                $"{file.LastModified:hh\\:mm\\:ss}",
                76f,
                HAlignment.Center,
                OxydComputerTheme.TextSecondary));

            row.AddChild(CreateMetricCell(
                ComputerSizeFormat.FormatStorageQb(file.Size),
                74f,
                HAlignment.Right,
                OxydComputerTheme.TextPrimary));

            var actions = new List<(string Key, string Label)>
            {
                ("view", "View")
            };
            if (file.Extension.Equals("nte", StringComparison.OrdinalIgnoreCase) && !file.IsOnDisk)
                actions.Add(("run", "Run"));
            if (state.HasDisk && !isCopyProtected)
                actions.Add(("copy", file.IsOnDisk ? "Copy to HDD" : "Copy to Disk"));
            if (i > 0)
                actions.Add(("up", "Move Up"));
            if (i < visible.Count - 1)
                actions.Add(("down", "Move Down"));
            if (!file.IsReadOnly)
                actions.Add(("delete", "Delete"));

            var actionDropdown = new ContentDropdown(_dropdownOverlay, minWidth: 96f, minHeight: 24f)
            {
                FixedButtonText = "Actions"
            };
            actionDropdown.SetOptions(actions);
            actionDropdown.OnSelected += key =>
            {
                switch (key)
                {
                    case "view":
                        SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.ViewFile, fullPath));
                        break;
                    case "run":
                        SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.RunProgram, fullPath));
                        break;
                    case "copy":
                        SendProgramMessage(new FileBrowserActionMessage(
                            file.IsOnDisk ? FileBrowserAction.CopyToInternal : FileBrowserAction.CopyToDisk, fullPath));
                        break;
                    case "up":
                        SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.MoveFileUp, fullPath));
                        break;
                    case "down":
                        SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.MoveFileDown, fullPath));
                        break;
                    case "delete":
                        SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.DeleteFile, fullPath));
                        break;
                }
            };
            row.AddChild(actionDropdown);

            rowPanel.AddChild(row);
            _rowEntries.Add((rowPanel, rowStyle, fullPath));
            _fileListContainer.AddChild(rowPanel);
        }
    }
}
