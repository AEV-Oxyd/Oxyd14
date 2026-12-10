using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.Computers.Programs;

// =============================================================================
// File Browser Program UI
// =============================================================================

public sealed class FileBrowserUiControl : ProgramUiControl
{
    private readonly ContentLabel _pathLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentBoxContainer _fileListContainer;
    private readonly ContentBoxContainer _browserPanel;
    private readonly ContentBoxContainer _previewPanel;
    private readonly ContentLabel _previewTitle;
    private readonly ContentLabel _previewBody;
    private readonly ContentButton _ejectDiskBtn;

    public FileBrowserUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4)
        };

        var dirBar = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4, Margin = new Thickness(0, 0, 0, 4) };
        void AddDirBtn(string label, string dir)
        {
            var b = new ContentButton { Text = label, MinWidth = 48 };
            b.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.ChangeDirectory, dir));
            dirBar.AddChild(b);
        }

        AddDirBtn("/", "/");
        AddDirBtn("/bin", "/bin/");
        AddDirBtn("/notes", "/notes/");
        AddDirBtn("/tasks", "/tasks/");
        AddDirBtn("/keys", "/keys/");
        AddDirBtn("/blueprints", "/blueprints/");
        AddDirBtn("/records", "/records/");
        AddDirBtn("/logs", "/logs/");
        AddDirBtn("/disk", "/disk/");
        root.AddChild(dirBar);

        var ctrlBar = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 0, 0, 4) };
        _pathLabel = new ContentLabel { Text = "/", HorizontalExpand = true, FontColorOverride = Color.FromHex("#00D4FF") };
        var newBtn = new ContentButton { Text = "+ Note", Margin = new Thickness(2, 0), MinWidth = 65 };
        newBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.CreateFile));
        _ejectDiskBtn = new ContentButton { Text = "Eject Disk", Margin = new Thickness(2, 0), MinWidth = 80, Visible = false };
        _ejectDiskBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.EjectDisk));
        ctrlBar.AddChild(_pathLabel);
        ctrlBar.AddChild(newBtn);
        ctrlBar.AddChild(_ejectDiskBtn);
        root.AddChild(ctrlBar);

        _statusLabel = new ContentLabel { Text = "Ready", HorizontalExpand = true, FontColorOverride = Color.FromHex("#88CCCC"), Margin = new Thickness(0, 0, 0, 4) };
        root.AddChild(_statusLabel);

        _browserPanel = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, VerticalExpand = true };
        var scroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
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
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not FileBrowserUiState state)
            return;

        _pathLabel.Text = $"{state.CurrentDirectory} | HDD: {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(state.StorageUsedBytes)} / {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(state.StorageTotalBytes)}";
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

        var cur = state.CurrentDirectory.TrimEnd('/');
        var visible = state.Files.Where(f =>
            state.CurrentDirectory == "/disk/" ? f.IsOnDisk :
            state.CurrentDirectory == "/" ? !f.IsOnDisk :
            !f.IsOnDisk && f.Directory.TrimEnd('/').Equals(cur, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (visible.Count == 0)
        {
            _fileListContainer.AddChild(new ContentLabel
            {
                Text = state.CurrentDirectory == "/disk/" && !state.HasDisk ? "(No disk inserted)" : "(Directory empty)",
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

            var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 2) };
            row.AddChild(new ContentLabel
            {
                Text = $"{file.Name}.{file.Extension} ({Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(file.Size)}) [{file.LastModified:hh\\:mm\\:ss}]{flags}",
                HorizontalExpand = true
            });

            var upBtn = new ContentButton { Text = "^", MinWidth = 26, Margin = new Thickness(1, 0), Disabled = i == 0 };
            upBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.MoveFileUp, fullPath));
            row.AddChild(upBtn);

            var downBtn = new ContentButton { Text = "v", MinWidth = 26, Margin = new Thickness(1, 0), Disabled = i == visible.Count - 1 };
            downBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.MoveFileDown, fullPath));
            row.AddChild(downBtn);

            var viewBtn = new ContentButton { Text = "View", MinWidth = 48, Margin = new Thickness(1, 0) };
            viewBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.ViewFile, fullPath));
            row.AddChild(viewBtn);

            if (file.Extension.Equals("nte", StringComparison.OrdinalIgnoreCase) && !file.IsOnDisk)
            {
                var runBtn = new ContentButton { Text = "Run", MinWidth = 44, Margin = new Thickness(1, 0) };
                runBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.RunProgram, fullPath));
                row.AddChild(runBtn);
            }

            if (state.HasDisk && !isCopyProtected)
            {
                var cpBtn = new ContentButton { Text = file.IsOnDisk ? "->HDD" : "->Disk", MinWidth = 54, Margin = new Thickness(1, 0) };
                cpBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(
                    file.IsOnDisk ? FileBrowserAction.CopyToInternal : FileBrowserAction.CopyToDisk, fullPath));
                row.AddChild(cpBtn);
            }

            if (!file.IsReadOnly)
            {
                var delBtn = new ContentButton { Text = "Del", MinWidth = 42, Margin = new Thickness(1, 0) };
                delBtn.OnPressed += _ => SendProgramMessage(new FileBrowserActionMessage(FileBrowserAction.DeleteFile, fullPath));
                row.AddChild(delBtn);
            }

            _fileListContainer.AddChild(row);
        }
    }
}

// =============================================================================
// Network Downloader & Uploader Program UI
// =============================================================================

public sealed class DownloaderUiControl : ProgramUiControl
{
    private sealed class QueueRowWidgets
    {
        public required ContentBoxContainer Row;
        public required ContentLabel Label;
        public required ContentButton CancelBtn;
    }

    private sealed class RepoRowWidgets
    {
        public required ContentBoxContainer Row;
        public required ContentTextureRect IconRect;
        public required ContentLabel Label;
        public required ContentButton DownloadBtn;
    }

    private sealed class UploadRowWidgets
    {
        public required ContentBoxContainer Row;
        public required ContentLabel Label;
        public required ContentButton UploadBtn;
    }

    private readonly ProgramIconResolver _icons;
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _cancelBtn;

    private readonly ContentBoxContainer _serverSelectorSection;
    private readonly ContentWrapContainer _serverButtonsWrap;
    private string _serverSelectorSignature = string.Empty;

    private readonly ContentWrapContainer _catRow;

    private readonly ContentBoxContainer _repoSection;
    private readonly ContentLabel _repoOfflineLabel;
    private readonly ContentBoxContainer _repoRowsBox;
    private readonly Dictionary<string, RepoRowWidgets> _repoRows = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _repoOrder = new();

    private readonly ContentBoxContainer _queueSection;
    private readonly ContentLabel _queueHeaderLabel;
    private readonly ContentBoxContainer _queueRowsBox;
    private readonly Dictionary<string, QueueRowWidgets> _queueRows = new(StringComparer.OrdinalIgnoreCase);

    private readonly ContentBoxContainer _uploadSection;
    private readonly ContentBoxContainer _uploadRowsBox;
    private readonly Dictionary<string, UploadRowWidgets> _uploadRows = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _uploadOrder = new();

    public DownloaderUiControl()
    {
        _icons = new ProgramIconResolver(
            IoCManager.Resolve<IEntityManager>(),
            IoCManager.Resolve<IPrototypeManager>(),
            IoCManager.Resolve<IResourceCache>(),
            IoCManager.Resolve<IComponentFactory>());

        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4)
        };

        _headerLabel = new ContentLabel { Text = "NTOS Package & File Transfer", HorizontalExpand = true, FontColorOverride = Color.FromHex("#00D4FF") };
        var statusRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 2, 0, 4), SeparationOverride = 6 };
        _statusLabel = new ContentLabel { Text = "Ready", HorizontalExpand = true, FontColorOverride = Color.FromHex("#FFE066") };
        _cancelBtn = new ContentButton { Name = "DownloaderCancelTransferBtn", Text = "Cancel Transfer", MinWidth = 110, Visible = false };
        _cancelBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.CancelTransfer));
        statusRow.AddChild(_statusLabel);
        statusRow.AddChild(_cancelBtn);
        root.AddChild(_headerLabel);
        root.AddChild(statusRow);

        _serverSelectorSection = new ContentBoxContainer
        {
            Name = "DownloaderServerSelector",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            Margin = new Thickness(0, 0, 0, 4),
            SeparationOverride = 6,
            Visible = false
        };
        _serverSelectorSection.AddChild(new ContentLabel
        {
            Text = "Servers:",
            FontColorOverride = Color.FromHex("#88CCCC"),
            VerticalAlignment = VAlignment.Center
        });
        _serverButtonsWrap = new ContentWrapContainer
        {
            HorizontalExpand = true,
            HorizontalSeparation = 4,
            VerticalSeparation = 4
        };
        _serverSelectorSection.AddChild(_serverButtonsWrap);
        root.AddChild(_serverSelectorSection);

        _catRow = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4, Margin = new Thickness(0, 0, 0, 4) };
        void AddCat(string c)
        {
            var btn = new ContentButton { Text = c, MinWidth = 60 };
            btn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.SelectCategory, c));
            _catRow.AddChild(btn);
        }
        AddCat("All");
        AddCat("Programs");
        AddCat("Blueprints");
        AddCat("Databases");
        AddCat("Documents");
        var refreshBtn = new ContentButton { Text = "Refresh", MinWidth = 65 };
        refreshBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.Refresh));
        _catRow.AddChild(refreshBtn);
        root.AddChild(_catRow);

        var scroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        var listContainer = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };

        _queueSection = new ContentBoxContainer { Name = "DownloaderQueueSection", Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, Margin = new Thickness(0, 0, 0, 8), Visible = false };
        _queueHeaderLabel = new ContentLabel { Text = "--- CURRENTLY DOWNLOADING (0) ---", FontColorOverride = Color.FromHex("#FFE066") };
        _queueRowsBox = new ContentBoxContainer { Name = "DownloaderQueueRowsBox", Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        _queueSection.AddChild(_queueHeaderLabel);
        _queueSection.AddChild(_queueRowsBox);
        listContainer.AddChild(_queueSection);

        _repoSection = new ContentBoxContainer { Name = "DownloaderRepoSection", Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        _repoSection.AddChild(new ContentLabel { Text = "--- REMOTE SERVER REPOSITORY ---", FontColorOverride = Color.FromHex("#00D4FF") });
        _repoOfflineLabel = new ContentLabel { Text = "Data server unreachable.", FontColorOverride = Color.FromHex("#FF6666"), Visible = false };
        _repoRowsBox = new ContentBoxContainer { Name = "DownloaderRepoRowsBox", Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        _repoSection.AddChild(_repoOfflineLabel);
        _repoSection.AddChild(_repoRowsBox);
        listContainer.AddChild(_repoSection);

        _uploadSection = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, Margin = new Thickness(0, 8, 0, 2), Visible = false };
        _uploadSection.AddChild(new ContentLabel { Text = "--- UPLOAD LOCAL FILES TO SERVER ---", FontColorOverride = Color.FromHex("#00FF88") });
        _uploadRowsBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        _uploadSection.AddChild(_uploadRowsBox);
        listContainer.AddChild(_uploadSection);

        scroll.AddChild(listContainer);
        root.AddChild(scroll);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not DownloaderUiState state)
            return;

        _headerLabel.Text = $"Server: {state.ServerName} | DL:{Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRateQb(state.DownloadBps)} UL:{Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRateQb(state.UploadBps)} | {(state.IsServerOnline ? "ONLINE" : "OFFLINE")}";
        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = false;
        _cancelBtn.Visible = state.ActiveTransfers.Count > 0;
        _cancelBtn.Text = state.ActiveTransfers.Count > 1 ? $"Cancel All ({state.ActiveTransfers.Count})" : "Cancel Transfer";

        // Server selector: only shown when multiple servers are reachable.
        if (state.AvailableServers.Count > 1)
        {
            _serverSelectorSection.Visible = true;
            var sig = $"{state.ServerGuid}|{string.Join(",", state.AvailableServers.Select(s => $"{s.Guid}:{s.Name}"))}";
            if (!string.Equals(_serverSelectorSignature, sig, StringComparison.Ordinal))
            {
                _serverSelectorSignature = sig;
                _serverButtonsWrap.RemoveAllChildren();
                foreach (var srv in state.AvailableServers)
                {
                    var capturedGuid = srv.Guid;
                    var isSelected = srv.Guid.Equals(state.ServerGuid, StringComparison.OrdinalIgnoreCase);
                    var srvBtn = new ContentButton
                    {
                        Name = $"DownloaderServerBtn_{srv.Guid}",
                        Text = isSelected ? $"[{srv.Name}]" : srv.Name,
                        ToolTip = $"{srv.Name} ({srv.Guid})",
                        MinWidth = 90,
                        Disabled = isSelected
                    };
                    srvBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.SelectServer, capturedGuid));
                    _serverButtonsWrap.AddChild(srvBtn);
                }
            }
        }
        else
        {
            _serverSelectorSection.Visible = false;
            _serverSelectorSignature = string.Empty;
        }

        _catRow.Visible = state.IsServerOnline;

        var activeDownloadByPath = new Dictionary<string, DownloaderTransferDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in state.ActiveTransfers)
        {
            if (!t.IsUpload)
                activeDownloadByPath[t.Path] = t;
        }

        // 1. Update Remote Repository rows in-place (preserving button instances across progress ticks,
        // placing currently downloading apps at the top and installed items at the bottom grayed out).
        _repoOfflineLabel.Visible = !state.IsServerOnline;
        _repoRowsBox.Visible = state.IsServerOnline;

        if (!state.IsServerOnline)
        {
            if (_repoRows.Count > 0)
            {
                _repoRowsBox.RemoveAllChildren();
                _repoRows.Clear();
                _repoOrder.Clear();
            }
        }
        else
        {
            var sortedItems = state.Items
                .OrderBy(i => !activeDownloadByPath.ContainsKey(i.RemotePath))
                .ThenBy(i => i.IsDownloaded)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var newOrder = new List<string>(sortedItems.Count);
            foreach (var item in sortedItems)
            {
                var itemPath = item.RemotePath;
                newOrder.Add(itemPath);
                var isQueued = activeDownloadByPath.TryGetValue(itemPath, out var activeDownload);
                var reqTip = string.IsNullOrEmpty(item.RequiredAccessSummary)
                    ? null
                    : $"Required Access: {item.RequiredAccessSummary}";

                if (!_repoRows.TryGetValue(itemPath, out var widgets))
                {
                    var row = new ContentBoxContainer
                    {
                        Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                        HorizontalExpand = true,
                        Margin = new Thickness(0, 2),
                        SeparationOverride = 6,
                        MouseFilter = MouseFilterMode.Pass
                    };
                    var iconRect = new ContentTextureRect
                    {
                        Name = "DownloaderItemIcon",
                        DisplaySize = new Vector2(22, 22),
                        HorizontalAlignment = HAlignment.Center,
                        VerticalAlignment = VAlignment.Center,
                        Visible = false,
                        MouseFilter = MouseFilterMode.Pass
                    };
                    var lbl = new ContentLabel
                    {
                        HorizontalExpand = true,
                        VerticalAlignment = VAlignment.Center,
                        MouseFilter = MouseFilterMode.Pass
                    };
                    var dlBtn = new ContentButton { MinWidth = 90 };
                    var capturedPath = itemPath;
                    dlBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.DownloadItem, capturedPath));
                    row.AddChild(iconRect);
                    row.AddChild(lbl);
                    row.AddChild(dlBtn);

                    widgets = new RepoRowWidgets { Row = row, IconRect = iconRect, Label = lbl, DownloadBtn = dlBtn };
                    _repoRows[itemPath] = widgets;
                }

                var iconTex = !string.IsNullOrWhiteSpace(item.PrototypeId)
                    ? _icons.ResolveProgramIcon(item.PrototypeId)
                    : null;
                widgets.IconRect.Texture = iconTex;
                widgets.IconRect.Visible = iconTex != null;

                widgets.Row.ToolTip = reqTip;
                widgets.Label.ToolTip = reqTip;
                widgets.Label.Text = isQueued && activeDownload != null
                    ? $"{item.Name} [{item.Category}] ({Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(item.Size)}) [DOWNLOADING {activeDownload.Percent}%]"
                    : item.IsDownloaded
                        ? $"{item.Name} [{item.Category}] ({Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(item.Size)}) [INSTALLED]"
                        : $"{item.Name} [{item.Category}] ({Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(item.Size)})";
                widgets.Label.FontColorOverride = isQueued
                    ? Color.FromHex("#00E5FF")
                    : item.IsDownloaded
                        ? Color.FromHex("#6C7A86")
                        : !item.HasDownloadAccess
                            ? Color.FromHex("#9A8888")
                            : Color.White;

                widgets.DownloadBtn.Text = isQueued
                    ? "Queued"
                    : item.IsDownloaded
                        ? "Installed"
                        : !item.HasDownloadAccess
                            ? "Locked"
                            : "Download";
                widgets.DownloadBtn.Disabled = item.IsDownloaded || !item.HasDownloadAccess || isQueued;
                widgets.DownloadBtn.ToolTip = reqTip;
            }

            // Prune rows no longer in the filtered repository list.
            var newOrderSet = new HashSet<string>(newOrder, StringComparer.OrdinalIgnoreCase);
            foreach (var staleKey in _repoRows.Keys.Where(k => !newOrderSet.Contains(k)).ToList())
            {
                if (_repoRows.Remove(staleKey, out var stale) && stale.Row.Parent == _repoRowsBox)
                    _repoRowsBox.RemoveChild(stale.Row);
            }

            if (!newOrder.SequenceEqual(_repoOrder, StringComparer.OrdinalIgnoreCase))
            {
                _repoRowsBox.RemoveAllChildren();
                foreach (var key in newOrder)
                    _repoRowsBox.AddChild(_repoRows[key].Row);
                _repoOrder = newOrder;
            }
        }

        // 2. Update active transfer queue rows in-place (shown at the very top of the scroll list).
        _queueSection.Visible = state.ActiveTransfers.Count > 0;
        _queueHeaderLabel.Text = $"--- CURRENTLY DOWNLOADING / TRANSFERS ({state.ActiveTransfers.Count}) ---";

        var activeQueueKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var xfer in state.ActiveTransfers)
        {
            var qKey = $"{(xfer.IsUpload ? "UP" : "DL")}:{xfer.Path}";
            activeQueueKeys.Add(qKey);

            if (!_queueRows.TryGetValue(qKey, out var qWidgets))
            {
                var capturedPath = xfer.Path;
                var qRow = new ContentBoxContainer
                {
                    Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                    HorizontalExpand = true,
                    Margin = new Thickness(0, 2)
                };
                var qLbl = new ContentLabel
                {
                    HorizontalExpand = true,
                    FontColorOverride = Color.FromHex("#B8F2FF")
                };
                var cancelOneBtn = new ContentButton { Text = "Cancel", MinWidth = 68 };
                cancelOneBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.CancelItem, capturedPath));
                qRow.AddChild(qLbl);
                qRow.AddChild(cancelOneBtn);

                qWidgets = new QueueRowWidgets { Row = qRow, Label = qLbl, CancelBtn = cancelOneBtn };
                _queueRows[qKey] = qWidgets;
                _queueRowsBox.AddChild(qRow);
            }

            qWidgets.Label.Text = $"{(xfer.IsUpload ? "UP" : "DL")} {xfer.Path} — {xfer.Percent}% ({Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(xfer.TransferredBytes)} / {Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(xfer.TotalBytes)})";
        }

        foreach (var staleKey in _queueRows.Keys.Where(k => !activeQueueKeys.Contains(k)).ToList())
        {
            if (_queueRows.Remove(staleKey, out var stale) && stale.Row.Parent == _queueRowsBox)
                _queueRowsBox.RemoveChild(stale.Row);
        }

        // 3. Update local uploadable rows in-place.
        _uploadSection.Visible = state.IsServerOnline && state.LocalUploadables.Count > 0;
        if (!state.IsServerOnline)
        {
            if (_uploadRows.Count > 0)
            {
                _uploadRowsBox.RemoveAllChildren();
                _uploadRows.Clear();
                _uploadOrder.Clear();
            }

            return;
        }
        var newUploadOrder = new List<string>(state.LocalUploadables.Count);
        foreach (var local in state.LocalUploadables)
        {
            newUploadOrder.Add(local.Path);
            if (!_uploadRows.TryGetValue(local.Path, out var uWidgets))
            {
                var capturedPath = local.Path;
                var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 2) };
                var lbl = new ContentLabel { HorizontalExpand = true };
                var upBtn = new ContentButton { Text = "Upload", MinWidth = 75 };
                upBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.UploadFile, capturedPath));
                row.AddChild(lbl);
                row.AddChild(upBtn);

                uWidgets = new UploadRowWidgets { Row = row, Label = lbl, UploadBtn = upBtn };
                _uploadRows[local.Path] = uWidgets;
            }

            uWidgets.Label.Text = $"{local.Path} ({Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatStorageQb(local.Size)})";
        }

        var uploadSet = new HashSet<string>(newUploadOrder, StringComparer.OrdinalIgnoreCase);
        foreach (var staleKey in _uploadRows.Keys.Where(k => !uploadSet.Contains(k)).ToList())
        {
            if (_uploadRows.Remove(staleKey, out var stale) && stale.Row.Parent == _uploadRowsBox)
                _uploadRowsBox.RemoveChild(stale.Row);
        }

        if (!newUploadOrder.SequenceEqual(_uploadOrder, StringComparer.OrdinalIgnoreCase))
        {
            _uploadRowsBox.RemoveAllChildren();
            foreach (var key in newUploadOrder)
                _uploadRowsBox.AddChild(_uploadRows[key].Row);
            _uploadOrder = newUploadOrder;
        }
    }
}

// =============================================================================
// Router Admin Program UI
// =============================================================================

public sealed class RouterUiControl : ProgramUiControl
{
    private readonly ContentBoxContainer _mainRoot;
    private readonly ContentPanelContainer _lockBanner;
    private readonly ContentLabel _lockBannerLabel;
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentBoxContainer _contentList;
    private readonly ContentLineEdit _guidInput;
    private readonly ContentLineEdit _dnsNameInput;
    private readonly ContentLineEdit _dnsGuidInput;
    private readonly ContentLineEdit _netIdInput;
    private readonly ContentLineEdit _netPwInput;
    private readonly ContentLineEdit _peerIdInput;
    private readonly ContentLineEdit _peerPwInput;
    private string _lastSyncedNetId = string.Empty;
    private string _lastSyncedNetPw = string.Empty;

    public RouterUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        _mainRoot = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4)
        };
        var root = _mainRoot;

        _lockBanner = new ContentPanelContainer
        {
            Name = "RouterLockBanner",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A1018"),
                BorderColor = Color.FromHex("#AA3333"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 16,
                ContentMarginRightOverride = 16,
                ContentMarginTopOverride = 16,
                ContentMarginBottomOverride = 16
            }
        };
        _lockBannerLabel = new ContentLabel
        {
            Text = "ROUTER LOCKED — Swipe authorized ID card to unlock.",
            FontColorOverride = Color.FromHex("#FF8888"),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center
        };
        _lockBanner.AddChild(_lockBannerLabel);

        _headerLabel = new ContentLabel { Text = "Network Router", HorizontalExpand = true, FontColorOverride = Color.FromHex("#00D4FF") };
        _statusLabel = new ContentLabel { Text = "Ready", HorizontalExpand = true, FontColorOverride = Color.FromHex("#FFE066"), Margin = new Thickness(0, 2, 0, 4) };
        root.AddChild(_headerLabel);
        root.AddChild(_statusLabel);

        // Quick Blacklist & DNS Controls
        _guidInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Target GUID...", Margin = new Thickness(0, 0, 0, 2) };
        root.AddChild(_guidInput);
        var ctrlRow = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4, Margin = new Thickness(0, 0, 0, 4) };
        var blkBtn = new ContentButton { Text = "Blacklist" };
        blkBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.BlacklistGuid, _guidInput.Text));
        var unblkBtn = new ContentButton { Text = "Unblock" };
        unblkBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.UnblacklistGuid, _guidInput.Text));
        var refBtn = new ContentButton { Text = "Refresh" };
        refBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.Refresh));
        ctrlRow.AddChild(blkBtn);
        ctrlRow.AddChild(unblkBtn);
        ctrlRow.AddChild(refBtn);
        root.AddChild(ctrlRow);

        var dnsRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 0, 0, 4) };
        _dnsNameInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "DNS Hostname..." };
        _dnsGuidInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Target GUID...", Margin = new Thickness(4, 0, 0, 0) };
        var setDnsBtn = new ContentButton { Text = "Add DNS", Margin = new Thickness(4, 0, 0, 0) };
        setDnsBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.SetDns, _dnsNameInput.Text, _dnsGuidInput.Text));
        dnsRow.AddChild(_dnsNameInput);
        dnsRow.AddChild(_dnsGuidInput);
        dnsRow.AddChild(setDnsBtn);
        root.AddChild(dnsRow);

        var netRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 0, 0, 4) };
        _netIdInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Router Network ID (SSID)..." };
        _netPwInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Network Password...", Margin = new Thickness(4, 0, 0, 0) };
        var setNetBtn = new ContentButton { Text = "Set Net", Margin = new Thickness(4, 0, 0, 0) };
        setNetBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.SetNetworkConfig, _netIdInput.Text, _netPwInput.Text));
        netRow.AddChild(_netIdInput);
        netRow.AddChild(_netPwInput);
        netRow.AddChild(setNetBtn);
        root.AddChild(netRow);

        var peerRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 0, 0, 4) };
        _peerIdInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Peer Network ID..." };
        _peerPwInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "Peer Password...", Margin = new Thickness(4, 0, 0, 0) };
        var setPeerBtn = new ContentButton { Text = "Add Peer Key", Margin = new Thickness(4, 0, 0, 0) };
        setPeerBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.SetPeerPassword, _peerIdInput.Text, _peerPwInput.Text));
        peerRow.AddChild(_peerIdInput);
        peerRow.AddChild(_peerPwInput);
        peerRow.AddChild(setPeerBtn);
        root.AddChild(peerRow);

        var scroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _contentList = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        scroll.AddChild(_contentList);
        root.AddChild(scroll);

        AddChild(root);
        AddChild(_lockBanner);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not RouterUiState state)
            return;

        if (state.IsLocked)
        {
            _mainRoot.Visible = false;
            _lockBanner.Visible = true;
            _lockBannerLabel.Text = string.IsNullOrWhiteSpace(state.StatusMessage)
                ? "ROUTER LOCKED — Swipe authorized ID card to unlock."
                : state.StatusMessage;
            _contentList.RemoveAllChildren();
            return;
        }

        _mainRoot.Visible = true;
        _lockBanner.Visible = false;

        var netBadge = string.IsNullOrEmpty(state.NetworkId) ? "OPEN" : $"{state.NetworkId}{(string.IsNullOrEmpty(state.NetworkPassword) ? "" : " [LOCKED]")}";
        _headerLabel.Text = $"ROUTER [{state.RouterGuid}] ({netBadge}) | {(state.IsPowered ? "ONLINE" : "OFFLINE")} | DL:{Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRateQb(state.BandwidthBps)} UL:{Content.Shared._Oxyd.Computers.FileSystem.ComputerSizeFormat.FormatRateQb(state.UploadBps)}";
        if (_lastSyncedNetId != state.NetworkId || _lastSyncedNetPw != state.NetworkPassword)
        {
            _lastSyncedNetId = state.NetworkId;
            _lastSyncedNetPw = state.NetworkPassword;
            _netIdInput.Text = state.NetworkId;
            _netPwInput.Text = state.NetworkPassword;
        }
        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = false;
        _contentList.RemoveAllChildren();

        // 0. KNOWN PEER NETWORK PASSWORDS
        _contentList.AddChild(new ContentLabel
        {
            Name = "RouterPeerPasswordsHeader",
            Text = $"PEER NETWORK KEYS ({state.KnownNetworkPasswords.Count}):",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#BB88FF"),
            Margin = new Thickness(0, 0, 0, 2)
        });
        if (state.KnownNetworkPasswords.Count == 0)
        {
            _contentList.AddChild(new ContentLabel { Text = "  (No peer passwords configured)", FontColorOverride = Color.FromHex("#778899"), HorizontalExpand = true });
        }
        else
        {
            foreach (var (peerId, _) in state.KnownNetworkPasswords)
            {
                var capturedPeer = peerId;
                var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
                row.AddChild(new ContentLabel { Text = $"  {peerId} -> ********", HorizontalExpand = true });
                var rmPeerBtn = new ContentButton { Text = "Remove", MinWidth = 64 };
                rmPeerBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.RemovePeerPassword, capturedPeer));
                row.AddChild(rmPeerBtn);
                _contentList.AddChild(row);
            }
        }

        // 1. ACTIVE SESSIONS AT THE TOP
        _contentList.AddChild(new ContentLabel
        {
            Name = "RouterActiveSessionsHeader",
            Text = $"ACTIVE SESSIONS ({state.Connections.Count}):",
            FontColorOverride = Color.FromHex("#00FF88")
        });
        if (state.Connections.Count == 0)
        {
            _contentList.AddChild(new ContentLabel { Text = "  (No active sessions)", FontColorOverride = Color.FromHex("#778899"), HorizontalExpand = true });
        }
        else
        {
            foreach (var conn in state.Connections)
            {
                var capturedId = conn.ConnectionId;
                var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
                var desc = string.IsNullOrWhiteSpace(conn.Description) ? string.Empty : $" ({conn.Description})";
                row.AddChild(new ContentLabel { Text = $"[{conn.ConnectionType}] {conn.SourceGuid} -> {conn.TargetGuid}{desc}", HorizontalExpand = true });
                var killBtn = new ContentButton { Text = "Drop", MinWidth = 50 };
                killBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.KillConnection, capturedId));
                row.AddChild(killBtn);
                _contentList.AddChild(row);
            }
        }

        // 2. DNS RECORDS (with Remove buttons)
        _contentList.AddChild(new ContentLabel
        {
            Name = "RouterDnsRecordsHeader",
            Text = $"DNS RECORDS ({state.DnsRecords.Count}):",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#FFE066"),
            Margin = new Thickness(0, 6, 0, 0)
        });
        if (state.DnsRecords.Count == 0)
        {
            _contentList.AddChild(new ContentLabel { Text = "  (No DNS records)", FontColorOverride = Color.FromHex("#778899"), HorizontalExpand = true });
        }
        else
        {
            foreach (var (k, v) in state.DnsRecords)
            {
                var capturedKey = k;
                var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
                row.AddChild(new ContentLabel { Text = $"  {k} -> {v}", HorizontalExpand = true });
                var rmBtn = new ContentButton { Name = "RouterRemoveDnsButton", Text = "Remove", MinWidth = 64 };
                rmBtn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(RouterUiAction.RemoveDns, capturedKey));
                row.AddChild(rmBtn);
                _contentList.AddChild(row);
            }
        }

        // 3. CONNECTED DEVICES
        _contentList.AddChild(new ContentLabel
        {
            Name = "RouterConnectedDevicesHeader",
            Text = $"CONNECTED DEVICES ({state.ConnectedDevices.Count}):",
            FontColorOverride = Color.FromHex("#00D4FF"),
            Margin = new Thickness(0, 6, 0, 0)
        });
        foreach (var dev in state.ConnectedDevices)
        {
            var capturedGuid = dev.Guid;
            var isBlacklisted = dev.IsBlacklisted;
            var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
            row.AddChild(new ContentLabel { Text = $"{dev.Guid} - {dev.Name} ({(isBlacklisted ? "BLOCKED" : dev.IsOnline ? "UP" : "DOWN")})", HorizontalExpand = true });
            var btn = new ContentButton { Text = isBlacklisted ? "Unblock" : "Block", MinWidth = 65 };
            btn.OnPressed += _ => SendProgramMessage(new RouterActionMessage(isBlacklisted ? RouterUiAction.UnblacklistGuid : RouterUiAction.BlacklistGuid, capturedGuid));
            row.AddChild(btn);
            _contentList.AddChild(row);
        }
    }
}

// =============================================================================
// Packet Sniffer Program UI (Player-Relevant Capture & Live Packet Editor)
// =============================================================================

public sealed class PacketSnifferUiControl : ProgramUiControl
{
    private readonly ContentLabel _headerLabel;
    private readonly ContentButton _filterRelevantBtn;
    private readonly ContentBoxContainer _packetsContainer;
    private readonly ContentLineEdit _lookupGuidInput;
    private readonly ContentLineEdit _targetInput;
    private readonly ContentLineEdit _sinkPortInput;
    private readonly ContentLineEdit _payloadInput;
    private readonly ContentWrapContainer _sinkTargetsWrap;

    // Inline Packet Editor Panel
    private readonly ContentPanelContainer _editorPanel;
    private readonly ContentLabel _editorHeaderLabel;
    private readonly ContentLineEdit _editTargetInput;
    private readonly ContentLineEdit _editSinkPortInput;
    private readonly ContentBoxContainer _commandEditorBox;
    private readonly ContentLabel _commandSummaryLabel;
    private readonly ContentLineEdit _editCommandInput;
    private readonly ContentScrollContainer _editEntriesScroll;
    private readonly ContentBoxContainer _editEntriesContainer;
    private readonly ContentBoxContainer _editAddRow;
    private readonly ContentLineEdit _newEntryKeyInput;
    private readonly ContentLineEdit _newEntryValInput;

    private PacketSnifferUiState? _lastState;
    private bool _relevantOnly = true;
    private bool _selectedSinkIsHost = true;
    private string? _editingPacketId;
    private bool _editingIsCommandPacket;
    private bool _editingIsSimpleCommand;
    private string _editingSourceGuid = string.Empty;
    private string _editingProtocol = string.Empty;
    private string _editingFilePath = string.Empty;
    private readonly List<(string Key, ContentLineEdit ValueEdit)> _entryEditors = new();
    private readonly Dictionary<string, string> _editingEntries = new(StringComparer.OrdinalIgnoreCase);

    public PacketSnifferUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4),
            SeparationOverride = 4
        };

        _headerLabel = new ContentLabel { Text = "Packet Sniffer", HorizontalExpand = true, FontColorOverride = Color.FromHex("#00D4FF") };
        root.AddChild(_headerLabel);

        var btnBar = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        var refBtn = new ContentButton { Text = "Refresh" };
        refBtn.OnPressed += _ => SendProgramMessage(new PacketSnifferActionMessage(PacketSnifferAction.Refresh));

        _filterRelevantBtn = new ContentButton { Name = "SnifferFilterRelevantButton", Text = "Filter: Relevant Only" };
        _filterRelevantBtn.OnPressed += _ =>
        {
            _relevantOnly = !_relevantOnly;
            _filterRelevantBtn.Text = _relevantOnly ? "Filter: Relevant Only" : "Filter: All Packets";
            RebuildPacketList();
        };

        var saveBtn = new ContentButton { Text = "Save to HDD" };
        saveBtn.OnPressed += _ => SendProgramMessage(new PacketSnifferActionMessage(PacketSnifferAction.SaveLogsToFile));
        var clrBtn = new ContentButton { Text = "Clear" };
        clrBtn.OnPressed += _ => SendProgramMessage(new PacketSnifferActionMessage(PacketSnifferAction.ClearLogs));
        btnBar.AddChild(refBtn);
        btnBar.AddChild(_filterRelevantBtn);
        btnBar.AddChild(saveBtn);
        btnBar.AddChild(clrBtn);
        root.AddChild(btnBar);

        var targetLookupRow = new ContentBoxContainer
        {
            Name = "SnifferTargetLookupRow",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        targetLookupRow.AddChild(new ContentLabel
        {
            Text = "Target GUID:",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#88CCCC")
        });
        _lookupGuidInput = new ContentLineEdit
        {
            Name = "SnifferTargetGuidInput",
            HorizontalExpand = true,
            PlaceHolder = "Target GUID or DNS..."
        };
        void SubmitTargetLookup()
        {
            SendProgramMessage(new PacketSnifferActionMessage(
                PacketSnifferAction.SelectTargetDevice,
                targetGuid: (_lookupGuidInput.Text ?? string.Empty).Trim()));
        }
        _lookupGuidInput.OnTextEntered += _ => SubmitTargetLookup();

        var queryTargetBtn = new ContentButton
        {
            Name = "SnifferQueryTargetButton",
            Text = "Query Ports",
            MinWidth = 92
        };
        queryTargetBtn.OnPressed += _ => SubmitTargetLookup();

        var useLocalBtn = new ContentButton
        {
            Name = "SnifferUseLocalButton",
            Text = "Local",
            MinWidth = 54
        };
        useLocalBtn.OnPressed += _ =>
        {
            if (_lastState != null)
                _lookupGuidInput.Text = _lastState.LocalGuid;
            SendProgramMessage(new PacketSnifferActionMessage(
                PacketSnifferAction.SelectTargetDevice,
                targetGuid: "local"));
        };

        targetLookupRow.AddChild(_lookupGuidInput);
        targetLookupRow.AddChild(queryTargetBtn);
        targetLookupRow.AddChild(useLocalBtn);
        root.AddChild(targetLookupRow);

        _sinkTargetsWrap = new ContentWrapContainer
        {
            Name = "SnifferSinkTargetsWrap",
            HorizontalSeparation = 4,
            VerticalSeparation = 4
        };
        root.AddChild(_sinkTargetsWrap);

        var emitRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
        _targetInput = new ContentLineEdit { Name = "SnifferEmitTargetInput", MinWidth = 96, PlaceHolder = "Target GUID" };
        _sinkPortInput = new ContentLineEdit { Name = "SnifferEmitSinkPortInput", MinWidth = 148, Text = "MachineCommandReceiver", PlaceHolder = "Sink Port ID" };
        _payloadInput = new ContentLineEdit { Name = "SnifferEmitPayloadInput", HorizontalExpand = true, PlaceHolder = "Command & arguments..." };
        var emitBtn = new ContentButton { Name = "SnifferEmitToSinkButton", Text = "Send to Sink Port", MinWidth = 128 };
        emitBtn.OnPressed += _ => SendProgramMessage(new PacketSnifferActionMessage(
            PacketSnifferAction.EmitPacket,
            targetGuid: (_targetInput.Text ?? string.Empty).Trim(),
            payload: _payloadInput.Text ?? string.Empty,
            sinkPortId: (_sinkPortInput.Text ?? string.Empty).Trim(),
            isHostPort: _selectedSinkIsHost));
        emitRow.AddChild(_targetInput);
        emitRow.AddChild(_sinkPortInput);
        emitRow.AddChild(_payloadInput);
        emitRow.AddChild(emitBtn);
        root.AddChild(emitRow);

        // Inline Player-Editable Packet Modification Panel
        _editorPanel = new ContentPanelContainer
        {
            Name = "SnifferPacketEditorPanel",
            HorizontalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#101D2A"),
                BorderColor = Color.FromHex("#00C8A0"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        var edRoot = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        _editorHeaderLabel = new ContentLabel
        {
            Text = "PACKET EDITOR",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00FFCC")
        };
        edRoot.AddChild(_editorHeaderLabel);

        var targetRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        targetRow.AddChild(new ContentLabel { Text = "Target GUID:", WordWrap = false, FontColorOverride = Color.FromHex("#88CCCC") });
        _editTargetInput = new ContentLineEdit { Name = "SnifferEditTargetInput", HorizontalExpand = true, PlaceHolder = "Target GUID..." };
        targetRow.AddChild(_editTargetInput);
        targetRow.AddChild(new ContentLabel { Text = "Sink Port:", WordWrap = false, FontColorOverride = Color.FromHex("#88CCCC") });
        _editSinkPortInput = new ContentLineEdit { Name = "SnifferEditSinkPortInput", MinWidth = 148, Text = "MachineCommandReceiver", PlaceHolder = "Sink Port ID..." };
        _editSinkPortInput.OnTextChanged += _ => UpdateCommandSummaryText();
        targetRow.AddChild(_editSinkPortInput);
        edRoot.AddChild(targetRow);

        _commandEditorBox = new ContentBoxContainer
        {
            Name = "SnifferCommandEditorBox",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Visible = false
        };
        _commandSummaryLabel = new ContentLabel
        {
            Name = "SnifferCommandSummaryLabel",
            Text = "Plainly sends command string to sink port.",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#66EEAA")
        };
        _commandEditorBox.AddChild(_commandSummaryLabel);

        var cmdRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        cmdRow.AddChild(new ContentLabel
        {
            Text = "Command:",
            MinWidth = 110,
            WordWrap = false,
            FontColorOverride = Color.FromHex("#FFE066"),
            VerticalAlignment = VAlignment.Center
        });
        _editCommandInput = new ContentLineEdit
        {
            Name = "SnifferEditCommandInput",
            HorizontalExpand = true,
            PlaceHolder = "Command string (e.g. toggle_breaker)..."
        };
        _editCommandInput.OnTextChanged += _ => UpdateCommandSummaryText();
        cmdRow.AddChild(_editCommandInput);
        _commandEditorBox.AddChild(cmdRow);
        edRoot.AddChild(_commandEditorBox);

        _editEntriesScroll = new ContentScrollContainer { Name = "SnifferEditEntriesScroll", HorizontalExpand = true, MaxHeight = 220 };
        _editEntriesContainer = new ContentBoxContainer
        {
            Name = "SnifferEditEntriesContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        _editEntriesScroll.AddChild(_editEntriesContainer);
        edRoot.AddChild(_editEntriesScroll);

        _editAddRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _newEntryKeyInput = new ContentLineEdit { Name = "SnifferNewEntryKeyInput", HorizontalExpand = true, PlaceHolder = "Key..." };
        _newEntryValInput = new ContentLineEdit { Name = "SnifferNewEntryValInput", HorizontalExpand = true, PlaceHolder = "Value..." };
        var addEntryBtn = new ContentButton { Name = "SnifferAddEntryButton", Text = "+ Add", MinWidth = 54 };
        addEntryBtn.OnPressed += _ =>
        {
            var k = (_newEntryKeyInput.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k))
                return;

            if (_editingIsCommandPacket && _editingIsSimpleCommand)
            {
                _editingIsSimpleCommand = false;
                var rawCmd = (_editCommandInput.Text ?? string.Empty).Trim();
                var spaceIdx = rawCmd.IndexOf(' ');
                if (spaceIdx > 0)
                {
                    _editCommandInput.Text = rawCmd[..spaceIdx].Trim();
                    var inlineArg = rawCmd[(spaceIdx + 1)..].Trim();
                    if (!string.IsNullOrEmpty(inlineArg) && !_editingEntries.ContainsKey("Argument"))
                        _editingEntries["Argument"] = inlineArg;
                }
                _editEntriesScroll.Visible = true;
            }

            SyncEditorsToDictionary();
            _editingEntries[k] = (_newEntryValInput.Text ?? string.Empty).Trim();
            _newEntryKeyInput.Text = string.Empty;
            _newEntryValInput.Text = string.Empty;
            RebuildEditorRows();
            if (_editingIsCommandPacket)
                UpdateCommandSummaryText();
        };
        _editAddRow.AddChild(_newEntryKeyInput);
        _editAddRow.AddChild(_newEntryValInput);
        _editAddRow.AddChild(addEntryBtn);
        edRoot.AddChild(_editAddRow);

        var edActions = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        var sendSinkBtn = new ContentButton { Name = "SnifferTransmitModifiedButton", Text = "Send Packet to Sink Port" };
        sendSinkBtn.OnPressed += _ => SubmitEditedPacket();

        var closeEdBtn = new ContentButton { Text = "Close Editor" };
        closeEdBtn.OnPressed += _ => CloseEditor();

        edActions.AddChild(sendSinkBtn);
        edActions.AddChild(closeEdBtn);
        edRoot.AddChild(edActions);

        _editorPanel.AddChild(edRoot);
        root.AddChild(_editorPanel);

        var scroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _packetsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        scroll.AddChild(_packetsContainer);
        root.AddChild(scroll);

        AddChild(root);
    }

    private void UpdateCommandSummaryText()
    {
        var cmd = (_editCommandInput.Text ?? string.Empty).Trim();
        var port = (_editSinkPortInput.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(port))
            port = "CommandSink";
        _commandSummaryLabel.Text = _editingIsCommandPacket && !_editingIsSimpleCommand
            ? $"Sends \"{cmd}\" with {_editingEntries.Count} key(s) -> {port}"
            : $"Sends plain command \"{cmd}\" -> {port}";
    }

    private static string? GetEntryFieldTooltip(string key)
    {
        if (key.Equals("VentRaw", StringComparison.OrdinalIgnoreCase))
            return "Format: AddressId|Name|Enabled(0/1)|Direction(0=Siphon,1=Release)|PressureChecks(0-3)|ExtBound|IntBound";
        if (key.Equals("ScrubberRaw", StringComparison.OrdinalIgnoreCase))
            return "Format: AddressId|Name|Enabled(0/1)|Direction(0=Scrub,1=Siphon)|VolumeRate|WideNet(0/1)|PanicCut(0/1)|GasIdsCsv";
        if (key.Equals("ThresholdRaw", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("PressureThreshold", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("TemperatureThreshold", StringComparison.OrdinalIgnoreCase))
            return "Format: Ignore,LowDangerEn,LowDanger,LowWarnEn,LowWarn,HighWarnEn,HighWarn,HighDangerEn,HighDanger";
        if (key.Equals("GasThresholds", StringComparison.OrdinalIgnoreCase))
            return "Format: GasId=Threshold~GasId=Threshold (each threshold uses 9 comma-separated fields)";
        if (key.Equals("ThresholdType", StringComparison.OrdinalIgnoreCase))
            return "AtmosMonitorThresholdType enum integer (0=Pressure, 1=Temperature, 2=Gas)";
        if (key.Equals("Gas", StringComparison.OrdinalIgnoreCase))
            return "Gas enum integer (-1 for non-gas threshold)";
        if (key.Equals("AddressId", StringComparison.OrdinalIgnoreCase))
            return "Target linked atmos device integer DeviceAddress";
        return null;
    }

    private void OpenEditor(NetworkDataPacket pkt)
    {
        _editingPacketId = pkt.PacketId;
        _editingSourceGuid = pkt.SourceAddress;
        _editingProtocol = pkt.Protocol;
        _editingFilePath = pkt.FilePath;
        _editingIsCommandPacket = string.IsNullOrWhiteSpace(pkt.FilePath) &&
                                  (pkt.Protocol.StartsWith("DEVLINK:", StringComparison.OrdinalIgnoreCase) ||
                                   pkt.Parameters.ContainsKey("Command"));

        var targetAddr = pkt.TargetAddress ?? string.Empty;
        var colonIdx = targetAddr.IndexOf(':');
        if (colonIdx > 0)
        {
            _editTargetInput.Text = targetAddr[..colonIdx];
            _editSinkPortInput.Text = targetAddr[(colonIdx + 1)..];
        }
        else
        {
            _editTargetInput.Text = targetAddr;
            if (pkt.Parameters.TryGetValue("SinkPort", out var sinkPort) && !string.IsNullOrWhiteSpace(sinkPort))
                _editSinkPortInput.Text = sinkPort;
        }

        _editingEntries.Clear();
        foreach (var (k, v) in pkt.EditableEntries)
        {
            if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                continue;
            _editingEntries[k] = v;
        }

        // Also include any non-metadata parameters not already present in EditableEntries
        // so multi-key packets (e.g. Atmos Control vent/scrubber/threshold packets) never hide keys.
        foreach (var (k, v) in pkt.Parameters)
        {
            if (k.StartsWith("__", StringComparison.Ordinal) ||
                k.Equals("tampered", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("SinkPort", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!_editingEntries.ContainsKey(k))
                _editingEntries[k] = v;
        }

        var hasStructuredKeys = _editingEntries.Keys.Any(k =>
            !k.Equals("Command", StringComparison.OrdinalIgnoreCase) &&
            !k.Equals("Argument", StringComparison.OrdinalIgnoreCase) &&
            !k.Equals("SinkPort", StringComparison.OrdinalIgnoreCase));

        _editingIsSimpleCommand = _editingIsCommandPacket && !hasStructuredKeys;

        if (_editingIsCommandPacket)
        {
            var baseCmd = _editingEntries.TryGetValue("Command", out var ec) && !string.IsNullOrWhiteSpace(ec)
                ? ec.Trim()
                : pkt.Parameters.TryGetValue("Command", out var pc) && !string.IsNullOrWhiteSpace(pc)
                    ? pc.Trim()
                    : string.Empty;

            _commandEditorBox.Visible = true;
            _editAddRow.Visible = true;

            if (_editingIsSimpleCommand)
            {
                var baseArg = _editingEntries.TryGetValue("Argument", out var ea) && !string.IsNullOrWhiteSpace(ea)
                    ? ea.Trim()
                    : pkt.Parameters.TryGetValue("Argument", out var pa) && !string.IsNullOrWhiteSpace(pa)
                        ? pa.Trim()
                        : string.Empty;
                _editCommandInput.Text = string.IsNullOrWhiteSpace(baseArg) ? baseCmd : $"{baseCmd} {baseArg}";
                _editingEntries.Clear();
                _entryEditors.Clear();
                _editEntriesContainer.RemoveAllChildren();
                _editEntriesScroll.Visible = false;
            }
            else
            {
                _editingEntries.Remove("Command");
                _editingEntries.Remove("SinkPort");
                _editCommandInput.Text = baseCmd;
                _editEntriesScroll.Visible = true;
                RebuildEditorRows();
            }

            UpdateCommandSummaryText();
        }
        else
        {
            _commandEditorBox.Visible = false;
            _editEntriesScroll.Visible = true;
            _editAddRow.Visible = true;
            RebuildEditorRows();
        }

        _editorHeaderLabel.Text = string.IsNullOrWhiteSpace(pkt.FilePath)
            ? $"EDIT [{pkt.PacketId}] {pkt.Protocol} | Src: {pkt.SourceAddress}"
            : $"EDIT [{pkt.PacketId}] {pkt.Protocol} ({pkt.FilePath}) | Src: {pkt.SourceAddress}";
        _editorPanel.Visible = true;
    }

    private void CloseEditor()
    {
        _editingPacketId = null;
        _editingIsCommandPacket = false;
        _editingIsSimpleCommand = false;
        _editorPanel.Visible = false;
        _commandEditorBox.Visible = false;
        _editEntriesScroll.Visible = true;
        _editAddRow.Visible = true;
        _editCommandInput.Text = string.Empty;
        _entryEditors.Clear();
        _editingEntries.Clear();
        _editEntriesContainer.RemoveAllChildren();
    }

    private void SyncEditorsToDictionary()
    {
        foreach (var (key, edit) in _entryEditors)
            _editingEntries[key] = edit.Text ?? string.Empty;
    }

    private void RebuildEditorRows()
    {
        _entryEditors.Clear();
        _editEntriesContainer.RemoveAllChildren();

        if (_editingEntries.Count == 0)
        {
            _editEntriesContainer.AddChild(new ContentLabel
            {
                Text = "No entries.",
                FontColorOverride = Color.FromHex("#8899AA"),
                HorizontalExpand = true
            });
            return;
        }

        foreach (var (k, v) in _editingEntries.ToList())
        {
            var capturedKey = k;
            var tip = GetEntryFieldTooltip(capturedKey);
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            row.AddChild(new ContentLabel
            {
                Name = $"SnifferEditEntryKey_{capturedKey}",
                Text = $"{capturedKey}:",
                MinWidth = 140,
                WordWrap = false,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#FFE066"),
                ToolTip = tip
            });

            var valEdit = new ContentLineEdit
            {
                Name = $"SnifferEditEntryValue_{capturedKey}",
                Text = v,
                HorizontalExpand = true,
                ToolTip = tip
            };
            _entryEditors.Add((capturedKey, valEdit));
            row.AddChild(valEdit);

            var remBtn = new ContentButton { Text = "x", MinWidth = 24 };
            remBtn.OnPressed += _ =>
            {
                SyncEditorsToDictionary();
                _editingEntries.Remove(capturedKey);
                RebuildEditorRows();
                if (_editingIsCommandPacket)
                    UpdateCommandSummaryText();
            };
            row.AddChild(remBtn);

            _editEntriesContainer.AddChild(row);
        }
    }

    private void SubmitEditedPacket()
    {
        if (string.IsNullOrEmpty(_editingPacketId))
            return;

        Dictionary<string, string> payloadDict;
        if (_editingIsCommandPacket)
        {
            if (_editingIsSimpleCommand)
            {
                payloadDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Command"] = (_editCommandInput.Text ?? string.Empty).Trim()
                };
            }
            else
            {
                SyncEditorsToDictionary();
                payloadDict = new Dictionary<string, string>(_editingEntries, StringComparer.OrdinalIgnoreCase)
                {
                    ["Command"] = (_editCommandInput.Text ?? string.Empty).Trim()
                };
            }
        }
        else
        {
            SyncEditorsToDictionary();
            payloadDict = new Dictionary<string, string>(_editingEntries);
        }

        SendProgramMessage(new PacketSnifferActionMessage(
            PacketSnifferAction.ModifyAndTransmitPacket,
            sourceGuid: _editingSourceGuid,
            targetGuid: (_editTargetInput.Text ?? string.Empty).Trim(),
            protocol: _editingProtocol,
            payload: string.Empty,
            packetId: _editingPacketId,
            modifiedEntries: payloadDict,
            sinkPortId: (_editSinkPortInput.Text ?? string.Empty).Trim(),
            isHostPort: _selectedSinkIsHost));
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not PacketSnifferUiState state)
            return;

        _lastState = state;
        var relCount = state.Packets.Count(p => p.IsPlayerRelevant);
        _headerLabel.Text = $"Sniffer [{state.RouterGuid}] | {(state.HasNetworkCard ? "NIC UP" : "NO NIC")} | Relevant: {relCount}/{state.Packets.Count} | {state.StatusMessage}";

        if (!string.IsNullOrEmpty(state.SelectedTargetGuid))
        {
            if (string.IsNullOrWhiteSpace(_lookupGuidInput.Text))
                _lookupGuidInput.Text = state.SelectedTargetGuid;
            _targetInput.Text = state.SelectedTargetGuid;
            if (string.IsNullOrWhiteSpace(_editTargetInput.Text))
                _editTargetInput.Text = state.SelectedTargetGuid;
        }

        RebuildTargetPortSelector(state);
        RebuildPacketList();
    }

    private void RebuildTargetPortSelector(PacketSnifferUiState state)
    {
        _sinkTargetsWrap.RemoveAllChildren();

        if (string.IsNullOrWhiteSpace(state.SelectedTargetGuid))
        {
            _sinkTargetsWrap.AddChild(new ContentLabel
            {
                Name = "SnifferNoTargetHintLabel",
                Text = "No target device selected.",
                FontColorOverride = Color.FromHex("#88AAB8"),
                VerticalAlignment = VAlignment.Center
            });
            return;
        }

        _sinkTargetsWrap.AddChild(new ContentLabel
        {
            Name = "SnifferSelectedTargetPortsLabel",
            Text = $"Ports on {state.SelectedTargetName} [{state.SelectedTargetGuid}]:",
            FontColorOverride = Color.FromHex("#66EEFF"),
            VerticalAlignment = VAlignment.Center
        });

        if (state.SinkTargets.Count == 0)
        {
            _sinkTargetsWrap.AddChild(new ContentLabel
            {
                Text = "No sink ports available.",
                FontColorOverride = Color.FromHex("#8899AA"),
                VerticalAlignment = VAlignment.Center
            });
            return;
        }

        foreach (var sink in state.SinkTargets)
        {
            var targetCopy = sink;
            var isSelected = string.Equals(_sinkPortInput.Text?.Trim(), targetCopy.SinkPortId, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(_targetInput.Text?.Trim(), targetCopy.TargetGuid, StringComparison.OrdinalIgnoreCase);
            var btn = new ContentButton
            {
                Name = $"SnifferSinkTarget_{targetCopy.TargetGuid}_{targetCopy.SinkPortId}",
                Text = targetCopy.SinkPortId,
                ToolTip = $"{targetCopy.DeviceName} [{targetCopy.TargetGuid}] — {targetCopy.SinkPortName} ({(targetCopy.IsHostPort ? "Host Port" : "Computer Port")})",
                Pressed = isSelected,
                MinHeight = 22
            };
            btn.OnPressed += _ =>
            {
                _selectedSinkIsHost = targetCopy.IsHostPort;
                _targetInput.Text = targetCopy.TargetGuid;
                _sinkPortInput.Text = targetCopy.SinkPortId;
                _editTargetInput.Text = targetCopy.TargetGuid;
                _editSinkPortInput.Text = targetCopy.SinkPortId;
                if (_lastState != null)
                    RebuildTargetPortSelector(_lastState);
            };
            _sinkTargetsWrap.AddChild(btn);
        }
    }

    private void RebuildPacketList()
    {
        _packetsContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        IEnumerable<NetworkDataPacket> filtered = _relevantOnly
            ? _lastState.Packets.Where(p => p.IsPlayerRelevant)
            : _lastState.Packets;

        var displayList = filtered.TakeLast(40).Reverse().ToList();
        if (displayList.Count == 0)
        {
            _packetsContainer.AddChild(new ContentLabel
            {
                Text = _relevantOnly
                    ? "No relevant packets captured."
                    : "(No network packets captured yet)",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var p in displayList)
        {
            var pkt = p;
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            var tag = pkt.IsEditable ? " [EDITABLE]" : pkt.IsPlayerRelevant ? " [RELEVANT]" : string.Empty;
            var color = pkt.Dropped
                ? Color.FromHex("#FF5555")
                : pkt.IsEditable
                    ? Color.FromHex("#00FFCC")
                    : Color.FromHex("#E0F7FA");

            row.AddChild(new ContentLabel
            {
                Text = $"[{pkt.Timestamp:mm\\:ss}] {pkt.SourceAddress}->{pkt.TargetAddress} [{pkt.Protocol}] {pkt.ByteSize}B{tag}: {pkt.PayloadSummary}",
                HorizontalExpand = true,
                FontColorOverride = color
            });

            if (pkt.IsPlayerRelevant && pkt.IsEditable)
            {
                var editBtn = new ContentButton
                {
                    Name = "SnifferEditPacketButton",
                    Text = "Edit",
                    MinWidth = 48,
                    VerticalAlignment = VAlignment.Center
                };
                editBtn.OnPressed += _ => OpenEditor(pkt);
                row.AddChild(editBtn);
            }

            _packetsContainer.AddChild(row);
        }
    }
}

// =============================================================================
// NetNavigator Program UI (/bin/net_navigator.nte)
// =============================================================================

public sealed class NetNavigatorUiControl : ProgramUiControl
{
    private const float GuidColWidth = 86f;
    private const float TypeColWidth = 96f;
    private const float AuthColWidth = 132f;

    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _probeBtn;
    private readonly ContentButton _discoverableBtn;
    private readonly ContentLineEdit _searchInput;
    private readonly ContentBoxContainer _deviceListContainer;
    private readonly Dictionary<string, ContentButton> _filterButtons = new(StringComparer.OrdinalIgnoreCase);

    private NetNavigatorUiState? _lastState;
    private string _categoryFilter = "All";

    public NetNavigatorUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 5
        };

        var topRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _headerLabel = new ContentLabel
        {
            Name = "NetNavigatorHeaderLabel",
            Text = "NETNAVIGATOR — Network Discovery",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#66EEFF")
        };

        _discoverableBtn = new ContentButton
        {
            Name = "NetNavigatorDiscoverableButton",
            Text = "Visible: ON",
            MinWidth = 88,
            MinHeight = 24f
        };
        _discoverableBtn.OnPressed += _ => SendProgramMessage(new NetNavigatorActionMessage(NetNavigatorAction.ToggleLocalDiscoverable));

        _probeBtn = new ContentButton
        {
            Name = "NetNavigatorProbeButton",
            Text = "Probe Network",
            MinWidth = 104,
            MinHeight = 24f
        };
        _probeBtn.OnPressed += _ => SendProgramMessage(new NetNavigatorActionMessage(NetNavigatorAction.Probe));

        topRow.AddChild(_headerLabel);
        topRow.AddChild(_discoverableBtn);
        topRow.AddChild(_probeBtn);
        root.AddChild(topRow);

        _statusLabel = new ContentLabel
        {
            Name = "NetNavigatorStatusLabel",
            Text = "Ready.",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            FontColorOverride = Color.FromHex("#88AAB8")
        };
        root.AddChild(_statusLabel);

        var filterRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _searchInput = new ContentLineEdit
        {
            Name = "NetNavigatorSearchInput",
            PlaceHolder = "Filter GUID, name, type, auth, or services...",
            HorizontalExpand = true,
            MinHeight = 24f
        };
        _searchInput.OnTextChanged += _ => RebuildDeviceTable();
        filterRow.AddChild(_searchInput);

        var catWrap = new ContentWrapContainer
        {
            HorizontalSeparation = 3,
            VerticalSeparation = 2,
            VerticalAlignment = VAlignment.Center
        };
        foreach (var cat in new[] { "All", "Servers", "Power/Atmos", "Cameras", "Computers", "Auth Req" })
        {
            var captured = cat;
            var btn = new ContentButton
            {
                Name = $"NetNavigatorFilter_{cat.Replace("/", "_")}",
                Text = cat,
                MinHeight = 24f,
                Pressed = cat == "All"
            };
            btn.Label.Margin = new Thickness(5, 2);
            btn.OnPressed += _ =>
            {
                _categoryFilter = captured;
                foreach (var (k, b) in _filterButtons)
                    b.Pressed = string.Equals(k, _categoryFilter, StringComparison.OrdinalIgnoreCase);
                RebuildDeviceTable();
            };
            _filterButtons[cat] = btn;
            catWrap.AddChild(btn);
        }
        filterRow.AddChild(catWrap);
        root.AddChild(filterRow);

        var colHeaderPanel = new ContentPanelContainer
        {
            Name = "NetNavigatorColumnHeader",
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1B28"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };
        var colHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        colHeaderRow.AddChild(MakeHeaderCell("GUID", GuidColWidth));
        colHeaderRow.AddChild(MakeHeaderCell("TYPE", TypeColWidth));
        colHeaderRow.AddChild(MakeHeaderCell("AUTH", AuthColWidth));
        colHeaderRow.AddChild(new ContentLabel
        {
            Text = "DEVICE / DETAILS",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            FontColorOverride = Color.FromHex("#88CCCC")
        });
        colHeaderPanel.AddChild(colHeaderRow);
        root.AddChild(colHeaderPanel);

        var scroll = new ContentScrollContainer
        {
            Name = "NetNavigatorScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            AlwaysShowBackground = true
        };
        _deviceListContainer = new ContentBoxContainer
        {
            Name = "NetNavigatorDeviceList",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Margin = new Thickness(2)
        };
        scroll.AddChild(_deviceListContainer);
        root.AddChild(scroll);

        AddChild(root);
    }

    private static ContentLabel MakeHeaderCell(string text, float width) => new()
    {
        Text = text,
        MinWidth = width,
        MaxWidth = width,
        WordWrap = false,
        ClipText = true,
        FontColorOverride = Color.FromHex("#88CCCC")
    };

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not NetNavigatorUiState state)
            return;

        _lastState = state;
        var netStatus = state.IsOnline ? $"Router [{state.RouterGuid}]" : "OFFLINE";
        _headerLabel.Text = $"NETNAVIGATOR — {netStatus} ({state.Devices.Count} devices)";
        _discoverableBtn.Text = state.LocalDiscoverable ? "Visible: ON" : "Visible: OFF";
        _discoverableBtn.Pressed = state.LocalDiscoverable;

        var tsStr = state.LastProbeTime is { } ts ? $" [{ts:hh\\:mm\\:ss}]" : string.Empty;
        _statusLabel.Text = $"{state.StatusMessage}{tsStr}";
        _statusLabel.Visible = false;
        _statusLabel.FontColorOverride = state.IsOnline ? Color.FromHex("#77D4B0") : Color.FromHex("#FFD166");

        RebuildDeviceTable();
    }

    private bool MatchesCategory(DiscoverableNetworkDeviceDto dev)
    {
        return _categoryFilter switch
        {
            "Servers" => dev.DeviceType.Equals("Data Server", StringComparison.OrdinalIgnoreCase) ||
                         dev.DeviceType.Equals("Router", StringComparison.OrdinalIgnoreCase),
            "Power/Atmos" => dev.DeviceType.Equals("APC", StringComparison.OrdinalIgnoreCase) ||
                             dev.DeviceType.Equals("Air Alarm", StringComparison.OrdinalIgnoreCase),
            "Cameras" => dev.DeviceType.Equals("Camera", StringComparison.OrdinalIgnoreCase),
            "Computers" => dev.DeviceType.Equals("Workstation", StringComparison.OrdinalIgnoreCase) ||
                           dev.DeviceType.Equals("PDA", StringComparison.OrdinalIgnoreCase) ||
                           dev.DeviceType.Equals("Autolathe", StringComparison.OrdinalIgnoreCase) ||
                           dev.DeviceType.Equals("Embedded", StringComparison.OrdinalIgnoreCase),
            "Auth Req" => dev.AuthRequired,
            _ => true
        };
    }

    private void RebuildDeviceTable()
    {
        _deviceListContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        if (!_lastState.IsOnline)
        {
            _deviceListContainer.AddChild(new ContentLabel
            {
                Text = "Network offline — no router connection.",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#FFD166"),
                Margin = new Thickness(6)
            });
            return;
        }

        var query = (_searchInput.Text ?? string.Empty).Trim();
        var shown = 0;

        foreach (var dev in _lastState.Devices)
        {
            if (!MatchesCategory(dev))
                continue;

            if (!string.IsNullOrEmpty(query) &&
                !dev.Guid.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !dev.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !dev.DeviceType.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !dev.AuthSummary.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !dev.ExtraInfo.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            shown++;
            var card = new ContentPanelContainer
            {
                Name = "NetNavigatorDeviceRow",
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = dev.IsLocal ? Color.FromHex("#112636") : Color.FromHex("#0D1924"),
                    BorderColor = dev.IsLocal ? Color.FromHex("#00D4FF") : Color.FromHex("#1D435C"),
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

            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorGuidLabel",
                Text = dev.Guid,
                MinWidth = GuidColWidth,
                MaxWidth = GuidColWidth,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#00E5FF")
            });

            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorTypeLabel",
                Text = dev.DeviceType,
                MinWidth = TypeColWidth,
                MaxWidth = TypeColWidth,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#BFEFFF")
            });

            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorAuthLabel",
                Text = dev.AuthSummary,
                MinWidth = AuthColWidth,
                MaxWidth = AuthColWidth,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = dev.AuthRequired ? Color.FromHex("#FFD166") : Color.FromHex("#66EEAA")
            });

            var detailText = string.IsNullOrEmpty(dev.ExtraInfo)
                ? dev.Name
                : $"{dev.Name}  —  {dev.ExtraInfo}";
            row.AddChild(new ContentLabel
            {
                Name = "NetNavigatorDetailLabel",
                Text = detailText,
                ToolTip = $"{dev.Name} [{dev.Guid}] | Type: {dev.DeviceType} | Auth: {dev.AuthSummary}{(string.IsNullOrEmpty(dev.ExtraInfo) ? string.Empty : $" | {dev.ExtraInfo}")}",
                HorizontalExpand = true,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#EAF8FF")
            });

            card.AddChild(row);
            _deviceListContainer.AddChild(card);
        }

        if (shown == 0)
        {
            _deviceListContainer.AddChild(new ContentLabel
            {
                Text = _lastState.Devices.Count == 0
                    ? "No discoverable devices responded to probe."
                    : "No discovered devices match your filter.",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#8899AA"),
                Margin = new Thickness(6)
            });
        }
    }
}
