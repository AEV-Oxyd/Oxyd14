using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Network Downloader &amp; Uploader program UI.
/// </summary>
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
        public required ContentLabel SizeLabel;
        public required ContentButton DownloadBtn;
    }

    private sealed class UploadRowWidgets
    {
        public required ContentBoxContainer Row;
        public required ContentLabel Label;
        public required ContentLabel SizeLabel;
        public required ContentButton UploadBtn;
    }

    private readonly ProgramIconResolver _icons;
    private readonly ContentButton _cancelBtn;

    private readonly ContentLabel _connectionLabel;
    private readonly ContentButton _disconnectBtn;
    private readonly ContentPanelContainer _serverOverlay;
    private readonly ContentBoxContainer _serverOverlayList;
    private readonly ContentLabel _serverOverlayEmptyLabel;

    private readonly ContentWrapContainer _catRow;

    private readonly ContentPanelContainer _repoSection;
    private readonly ContentLabel _repoOfflineLabel;
    private readonly ContentBoxContainer _repoRowsBox;
    private readonly Dictionary<string, RepoRowWidgets> _repoRows = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _repoOrder = new();

    private readonly ContentPanelContainer _queueSection;
    private readonly ContentLabel _queueHeaderLabel;
    private readonly ContentBoxContainer _queueRowsBox;
    private readonly Dictionary<string, QueueRowWidgets> _queueRows = new(StringComparer.OrdinalIgnoreCase);

    private readonly ContentPanelContainer _uploadSection;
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

        var rootLayout = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true
        };

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4)
        };

        var headerPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            Margin = new Thickness(0, 0, 0, 4),
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1A26"),
                BorderColor = OxydComputerTheme.AccentCyan,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };
        var headerRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        _connectionLabel = new ContentLabel
        {
            Name = "DownloaderConnectionLabel",
            Text = "Disconnected",
            FontColorOverride = Color.FromHex("#88EEFF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            WordWrap = false,
            ClipText = true
        };
        _disconnectBtn = new ContentButton
        {
            Name = "DownloaderDisconnectBtn",
            Text = "Disconnect",
            MinWidth = 92,
            MinHeight = 24,
            Visible = false
        };
        _disconnectBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.DisconnectServer));
        headerRow.AddChild(_connectionLabel);
        headerRow.AddChild(_disconnectBtn);
        headerPanel.AddChild(headerRow);
        root.AddChild(headerPanel);

        _cancelBtn = new ContentButton { Name = "DownloaderCancelTransferBtn", Text = "Cancel Transfer", MinWidth = 110, Visible = false };
        _cancelBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.CancelTransfer));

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

        _queueSection = new ContentPanelContainer
        {
            Name = "DownloaderQueueSection",
            HorizontalExpand = true,
            Margin = new Thickness(0, 0, 0, 8),
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#1E190A"),
                BorderColor = OxydComputerTheme.Warning,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var queueBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        var queueHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _queueHeaderLabel = new ContentLabel
        {
            Text = "Downloading (0)",
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = OxydComputerTheme.Warning
        };
        queueHeaderRow.AddChild(_queueHeaderLabel);
        queueHeaderRow.AddChild(_cancelBtn);
        _queueRowsBox = new ContentBoxContainer { Name = "DownloaderQueueRowsBox", Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        queueBox.AddChild(queueHeaderRow);
        queueBox.AddChild(_queueRowsBox);
        _queueSection.AddChild(queueBox);
        listContainer.AddChild(_queueSection);

        _repoSection = new ContentPanelContainer
        {
            Name = "DownloaderRepoSection",
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = OxydComputerTheme.CardBackground,
                BorderColor = OxydComputerTheme.AccentCyan,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var repoBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        repoBox.AddChild(new ContentLabel { Text = "Downloadables", FontColorOverride = OxydComputerTheme.AccentCyan });
        _repoOfflineLabel = new ContentLabel { Text = "Data server unreachable.", FontColorOverride = Color.FromHex("#FF6666"), Visible = false };
        _repoRowsBox = new ContentBoxContainer { Name = "DownloaderRepoRowsBox", Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        repoBox.AddChild(_repoOfflineLabel);
        repoBox.AddChild(_repoRowsBox);
        _repoSection.AddChild(repoBox);
        listContainer.AddChild(_repoSection);

        _uploadSection = new ContentPanelContainer
        {
            HorizontalExpand = true,
            Margin = new Thickness(0, 8, 0, 2),
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = OxydComputerTheme.CardBackground,
                BorderColor = OxydComputerTheme.Success,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var uploadBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        uploadBox.AddChild(new ContentLabel { Text = "Upload Local Files", FontColorOverride = OxydComputerTheme.Success });
        _uploadRowsBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        uploadBox.AddChild(_uploadRowsBox);
        _uploadSection.AddChild(uploadBox);
        listContainer.AddChild(_uploadSection);

        scroll.AddChild(listContainer);
        root.AddChild(scroll);

        _serverOverlay = new ContentPanelContainer
        {
            Name = "DownloaderServerSelectionOverlay",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A101AE8")
            }
        };
        var overlayCenter = new ContentPanelContainer
        {
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MinWidth = 360f,
            MaxWidth = 440f,
            MaxHeight = 360f,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1A26"),
                BorderColor = OxydComputerTheme.AccentCyan,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 14,
                ContentMarginRightOverride = 14,
                ContentMarginTopOverride = 12,
                ContentMarginBottomOverride = 12
            }
        };
        var overlayCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };
        overlayCol.AddChild(new ContentLabel
        {
            Text = "SELECT REPOSITORY SERVER",
            FontColorOverride = Color.FromHex("#88EEFF"),
            HorizontalAlignment = HAlignment.Left,
            VerticalAlignment = VAlignment.Center
        });
        _serverOverlayEmptyLabel = new ContentLabel
        {
            Text = "No repository servers found on network.",
            FontColorOverride = OxydComputerTheme.TextSecondary,
            WordWrap = true,
            Visible = false
        };
        overlayCol.AddChild(_serverOverlayEmptyLabel);

        var overlayScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _serverOverlayList = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        overlayScroll.AddChild(_serverOverlayList);
        overlayCol.AddChild(overlayScroll);
        overlayCenter.AddChild(overlayCol);
        _serverOverlay.AddChild(overlayCenter);

        LayoutContainer.SetAnchorAndMarginPreset(root, LayoutContainer.LayoutPreset.Wide);
        LayoutContainer.SetAnchorAndMarginPreset(_serverOverlay, LayoutContainer.LayoutPreset.Wide);

        rootLayout.AddChild(root);
        rootLayout.AddChild(_serverOverlay);
        AddChild(rootLayout);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not DownloaderUiState state)
            return;

        _cancelBtn.Visible = state.ActiveTransfers.Count > 0;
        _cancelBtn.Text = state.ActiveTransfers.Count > 1 ? $"Cancel All ({state.ActiveTransfers.Count})" : "Cancel Transfer";

        var hasServer = state.IsServerOnline;
        _connectionLabel.Text = !state.IsNetworkConnected
            ? "Network: OFFLINE"
            : hasServer
                ? $"{state.ServerName} [{state.ServerGuid}]"
                : "Disconnected";
        _disconnectBtn.Visible = hasServer;

        var showOverlay = !hasServer && state.AvailableServers.Count > 0;
        _serverOverlay.Visible = showOverlay;
        _serverOverlayList.RemoveAllChildren();
        if (showOverlay)
        {
            _serverOverlayEmptyLabel.Visible = !state.IsNetworkConnected || state.AvailableServers.Count == 0;
            _serverOverlayEmptyLabel.Text = !state.IsNetworkConnected
                ? "Network offline — connect to a router to discover repository servers."
                : "No repository servers advertised on the network.";

            foreach (var srv in state.AvailableServers)
            {
                var capturedGuid = srv.Guid;
                var btn = new ContentButton
                {
                    Name = $"DownloaderOverlayServerBtn_{capturedGuid}",
                    Text = $"{srv.Name} [{capturedGuid}]",
                    HorizontalExpand = true,
                    MinHeight = 28
                };
                btn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.SelectServer, capturedGuid));
                _serverOverlayList.AddChild(btn);
            }
        }

        _catRow.Visible = state.IsServerOnline;

        var activeDownloadByPath = new Dictionary<string, DownloaderTransferDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in state.ActiveTransfers)
        {
            if (!t.IsUpload)
                activeDownloadByPath[t.Path] = t;
        }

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
                .ThenBy(i => !i.HasDownloadAccess)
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
                        WordWrap = false,
                        ClipText = true,
                        MouseFilter = MouseFilterMode.Pass
                    };
                    var sizeBox = new ContentPanelContainer
                    {
                        SetWidth = 82f,
                        MinHeight = 24f,
                        VerticalAlignment = VAlignment.Center,
                        MouseFilter = MouseFilterMode.Pass,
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
                    var sizeLbl = new ContentLabel
                    {
                        HorizontalExpand = true,
                        TextAlignment = HAlignment.Right,
                        VerticalAlignment = VAlignment.Center,
                        WordWrap = false,
                        ClipText = true,
                        FontColorOverride = OxydComputerTheme.TextSecondary,
                        MouseFilter = MouseFilterMode.Pass
                    };
                    sizeBox.AddChild(sizeLbl);
                    var dlBtn = new ContentButton { SetWidth = 94f, MinHeight = 24f };
                    dlBtn.Label.Margin = new Thickness(4, 2);
                    var capturedPath = itemPath;
                    dlBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.DownloadItem, capturedPath));
                    row.AddChild(iconRect);
                    row.AddChild(lbl);
                    row.AddChild(sizeBox);
                    row.AddChild(dlBtn);

                    widgets = new RepoRowWidgets { Row = row, IconRect = iconRect, Label = lbl, SizeLabel = sizeLbl, DownloadBtn = dlBtn };
                    _repoRows[itemPath] = widgets;
                }

                var iconTex = !string.IsNullOrWhiteSpace(item.PrototypeId)
                    ? _icons.ResolveProgramIcon(item.PrototypeId)
                    : null;
                widgets.IconRect.Texture = iconTex;
                widgets.IconRect.Visible = iconTex != null;

                widgets.Row.ToolTip = reqTip;
                widgets.Label.ToolTip = reqTip;
                widgets.Label.Text = item.IsDownloaded
                    ? $"{item.Name} [INSTALLED]"
                    : item.Name;
                widgets.SizeLabel.Text = ComputerSizeFormat.FormatStorageQb(item.Size);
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

        _queueSection.Visible = state.ActiveTransfers.Count > 0;
        _queueHeaderLabel.Text = $"Downloading ({state.ActiveTransfers.Count})";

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

            qWidgets.Label.Text = $"{(xfer.IsUpload ? "UP" : "DL")} {xfer.Path} — {xfer.Percent}% ({ComputerSizeFormat.FormatStorageQb(xfer.TransferredBytes)} / {ComputerSizeFormat.FormatStorageQb(xfer.TotalBytes)})";
        }

        foreach (var staleKey in _queueRows.Keys.Where(k => !activeQueueKeys.Contains(k)).ToList())
        {
            if (_queueRows.Remove(staleKey, out var stale) && stale.Row.Parent == _queueRowsBox)
                _queueRowsBox.RemoveChild(stale.Row);
        }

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
                var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, Margin = new Thickness(0, 2), SeparationOverride = 6 };
                var lbl = new ContentLabel { HorizontalExpand = true, VerticalAlignment = VAlignment.Center, WordWrap = false, ClipText = true };
                var sizeLbl = new ContentLabel { MinWidth = 70, TextAlignment = HAlignment.Right, VerticalAlignment = VAlignment.Center, WordWrap = false, FontColorOverride = OxydComputerTheme.TextSecondary };
                var upBtn = new ContentButton { Text = "Upload", MinWidth = 75 };
                upBtn.OnPressed += _ => SendProgramMessage(new DownloaderActionMessage(DownloaderAction.UploadFile, capturedPath));
                row.AddChild(lbl);
                row.AddChild(sizeLbl);
                row.AddChild(upBtn);

                uWidgets = new UploadRowWidgets { Row = row, Label = lbl, SizeLabel = sizeLbl, UploadBtn = upBtn };
                _uploadRows[local.Path] = uWidgets;
            }

            uWidgets.Label.Text = local.Path;
            uWidgets.SizeLabel.Text = ComputerSizeFormat.FormatStorageQb(local.Size);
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
