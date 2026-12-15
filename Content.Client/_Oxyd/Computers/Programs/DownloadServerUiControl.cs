using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

public sealed class DownloadServerUiControl : ProgramUiControl
{
    private enum FileFilterMode : byte
    {
        All,
        Available,
        Hidden,
        Public
    }

    private readonly ContentButton _serviceToggleBtn;
    private readonly ContentPanelContainer _accessOverlay;
    private readonly ContentLabel _selectedFileLabel;
    private readonly ContentLabel _selectedFileRulesLabel;
    private readonly ContentButton _clearAccessBtn;
    private readonly ContentWrapContainer _authedTagsWrap;
    private readonly ContentBoxContainer _filesContainer;
    private readonly Dictionary<FileFilterMode, ContentButton> _filterButtons = new();

    private DownloadServerUiState? _lastState;
    private string _selectedPath = string.Empty;
    private FileFilterMode _filterMode = FileFilterMode.All;
    private bool _showAccessOverlay;

    public DownloadServerUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;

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
            Margin = new Thickness(10),
            SeparationOverride = 8
        };
        LayoutContainer.SetAnchorAndMarginPreset(root, LayoutContainer.LayoutPreset.Wide);

        var headerCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = CreateCardStyle("#1F4B66")
        };
        var topBtnRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };
        _serviceToggleBtn = new ContentButton
        {
            Name = "DownloadServerServiceToggleButton",
            Text = "Download Service: ON",
            Pressed = true,
            MinWidth = 170
        };
        _serviceToggleBtn.OnPressed += _ => SendProgramMessage(new DownloadServerActionMessage(DownloadServerAction.ToggleService));
        topBtnRow.AddChild(_serviceToggleBtn);

        topBtnRow.AddChild(new Robust.Client.UserInterface.Control { HorizontalExpand = true });

        foreach (var (mode, label) in new[]
                 {
                     (FileFilterMode.All, "All"),
                     (FileFilterMode.Available, "Available"),
                     (FileFilterMode.Hidden, "Hidden"),
                     (FileFilterMode.Public, "Public")
                 })
        {
            var capturedMode = mode;
            var filterBtn = new ContentButton
            {
                Name = $"DownloadServerFilter_{mode}",
                Text = label,
                ToggleMode = true,
                Pressed = mode == _filterMode,
                MinWidth = 72
            };
            filterBtn.OnPressed += _ =>
            {
                _filterMode = capturedMode;
                UpdateFilterButtons();
                RebuildFilesList();
            };
            _filterButtons[mode] = filterBtn;
            topBtnRow.AddChild(filterBtn);
        }

        headerCard.AddChild(topBtnRow);
        root.AddChild(headerCard);

        var bodyScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        var bodyCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        // Repository files list
        bodyCol.AddChild(new ContentLabel
        {
            Name = "DownloadServerFilesHeaderLabel",
            Text = "REPOSITORY FILES:",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        });

        _filesContainer = new ContentBoxContainer
        {
            Name = "DownloadServerFilesContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        bodyCol.AddChild(_filesContainer);
        bodyScroll.AddChild(bodyCol);
        root.AddChild(bodyScroll);

        // Selected file access configuration overlay
        _accessOverlay = new ContentPanelContainer
        {
            Name = "DownloadServerAccessOverlay",
            Visible = false,
            HorizontalExpand = true,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A141F"),
                BorderColor = Color.FromHex("#00D4FF"),
                BorderThickness = new Thickness(2),
                ContentMarginLeftOverride = 12,
                ContentMarginRightOverride = 12,
                ContentMarginTopOverride = 10,
                ContentMarginBottomOverride = 10
            }
        };
        LayoutContainer.SetAnchorAndMarginPreset(_accessOverlay, LayoutContainer.LayoutPreset.Wide, margin: 18);

        var accessCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };
        var overlayTopRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _selectedFileLabel = new ContentLabel
        {
            Name = "DownloadServerSelectedFileLabel",
            Text = "Selected File: (none)",
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#88FFAA")
        };
        var closeOverlayBtn = new ContentButton { Text = "Close", MinWidth = 70f };
        closeOverlayBtn.OnPressed += _ =>
        {
            _showAccessOverlay = false;
            _accessOverlay.Visible = false;
        };
        overlayTopRow.AddChild(_selectedFileLabel);
        overlayTopRow.AddChild(closeOverlayBtn);

        _selectedFileRulesLabel = new ContentLabel
        {
            Name = "DownloadServerSelectedRulesLabel",
            Text = "Required Access: Public",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#B8E0EE")
        };
        var accessHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        accessHeaderRow.AddChild(new ContentLabel
        {
            Text = "Toggle Required Access (from your currently authenticated access):",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#C6D8E8")
        });
        _clearAccessBtn = new ContentButton
        {
            Name = "DownloadServerClearAccessButton",
            Text = "Make Public",
            MinWidth = 96
        };
        _clearAccessBtn.OnPressed += _ =>
        {
            if (!string.IsNullOrEmpty(_selectedPath))
                SendProgramMessage(new DownloadServerActionMessage(DownloadServerAction.ClearFileAccess, _selectedPath));
        };
        accessHeaderRow.AddChild(_clearAccessBtn);

        var authedTagsScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _authedTagsWrap = new ContentWrapContainer
        {
            Name = "DownloadServerAuthedTagsWrap",
            HorizontalExpand = true,
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        authedTagsScroll.AddChild(_authedTagsWrap);

        accessCol.AddChild(overlayTopRow);
        accessCol.AddChild(_selectedFileRulesLabel);
        accessCol.AddChild(accessHeaderRow);
        accessCol.AddChild(authedTagsScroll);
        _accessOverlay.AddChild(accessCol);

        rootLayout.AddChild(root);
        rootLayout.AddChild(_accessOverlay);
        AddChild(rootLayout);
    }

    private static StyleBoxFlat CreateCardStyle(string borderHex)
    {
        return new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#0D1824"),
            BorderColor = Color.FromHex(borderHex),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 10,
            ContentMarginRightOverride = 10,
            ContentMarginTopOverride = 8,
            ContentMarginBottomOverride = 8
        };
    }

    private void UpdateFilterButtons()
    {
        foreach (var (mode, btn) in _filterButtons)
            btn.Pressed = mode == _filterMode;
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not DownloadServerUiState state)
            return;

        _lastState = state;
        _serviceToggleBtn.Disabled = !state.IsSupportedServer;
        _serviceToggleBtn.Pressed = state.ServiceEnabled;
        _serviceToggleBtn.Text = state.ServiceEnabled ? "Download Service: ON" : "Download Service: OFF";
        _serviceToggleBtn.ModulateSelfOverride = state.ServiceEnabled
            ? Color.FromHex("#55EE88")
            : Color.FromHex("#FF5555");

        _selectedPath = state.SelectedFilePath;
        var selectedEntry = state.Files.FirstOrDefault(f =>
            string.Equals(f.FilePath, state.SelectedFilePath, StringComparison.OrdinalIgnoreCase));
        if (selectedEntry == null)
            _showAccessOverlay = false;
        _accessOverlay.Visible = _showAccessOverlay && selectedEntry != null;

        if (selectedEntry == null)
        {
            _selectedFileLabel.Text = "Selected File: (none)";
            _selectedFileRulesLabel.Text = "Required Access: -";
            _clearAccessBtn.Disabled = true;
        }
        else
        {
            _selectedFileLabel.Text = $"Selected File: {selectedEntry.FilePath} ({selectedEntry.Title})";
            _selectedFileRulesLabel.Text = selectedEntry.RequiredAccessLabels.Count > 0
                ? $"Required Access: {string.Join(", ", selectedEntry.RequiredAccessLabels)}"
                : "Required Access: Public (anyone)";
            _clearAccessBtn.Disabled = selectedEntry.RequiredAccessTags.Count == 0;
        }

        _authedTagsWrap.RemoveAllChildren();
        if (state.AuthedAccessTags.Count == 0)
        {
            _authedTagsWrap.AddChild(new ContentLabel
            {
                Text = "(No authenticated access tags detected — swipe ID card or login to configure access)",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
        else
        {
            foreach (var tag in state.AuthedAccessTags)
            {
                var capturedTagId = tag.TagId;
                var active = selectedEntry != null &&
                             selectedEntry.RequiredAccessTags.Any(t =>
                                 string.Equals(t, capturedTagId, StringComparison.OrdinalIgnoreCase));
                var btn = new ContentButton
                {
                    Name = $"DownloadServerTagBtn_{capturedTagId}",
                    Text = tag.DisplayName,
                    ToolTip = tag.DisplayName,
                    Pressed = active,
                    Disabled = selectedEntry == null,
                    SetWidth = 156f,
                    SetHeight = 26f,
                    ModulateSelfOverride = active ? Color.FromHex("#55EE88") : Color.FromHex("#778899")
                };
                btn.Label.ClipText = true;
                btn.OnPressed += _ =>
                {
                    if (!string.IsNullOrEmpty(_selectedPath))
                        SendProgramMessage(new DownloadServerActionMessage(
                            DownloadServerAction.ToggleFileAccessTag,
                            _selectedPath,
                            capturedTagId));
                };
                _authedTagsWrap.AddChild(btn);
            }
        }

        RebuildFilesList();
    }

    private void RebuildFilesList()
    {
        _filesContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        var filtered = _filterMode switch
        {
            FileFilterMode.Available => _lastState.Files.Where(f => f.IsAvailable).ToList(),
            FileFilterMode.Hidden => _lastState.Files.Where(f => !f.IsAvailable).ToList(),
            FileFilterMode.Public => _lastState.Files.Where(f => f.RequiredAccessTags.Count == 0).ToList(),
            _ => _lastState.Files
        };

        if (filtered.Count == 0)
        {
            _filesContainer.AddChild(new ContentLabel
            {
                Text = _lastState.Files.Count == 0
                    ? "(No transferable files on server drive)"
                    : "(No files match current filter)",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var file in filtered)
        {
            var capturedPath = file.FilePath;
            var isSelected = string.Equals(capturedPath, _selectedPath, StringComparison.OrdinalIgnoreCase);
            var rowPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = CreateCardStyle(isSelected ? "#00D4FF" : "#1A2E42")
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };

            var infoCol = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 2
            };
            var accessText = file.RequiredAccessLabels.Count > 0
                ? string.Join(", ", file.RequiredAccessLabels)
                : "Public";
            infoCol.AddChild(new ContentLabel
            {
                Text = $"{file.FilePath}  [{file.Category}]",
                HorizontalExpand = true,
                FontColorOverride = file.IsAvailable ? Color.FromHex("#E6F2FF") : Color.FromHex("#778899")
            });
            infoCol.AddChild(new ContentLabel
            {
                Text = $"{file.Title}  |  Access: {accessText}  |  {(file.IsAvailable ? "Published" : "Hidden")}",
                HorizontalExpand = true,
                FontColorOverride = file.IsAvailable ? Color.FromHex("#99B8CC") : Color.FromHex("#FF8888")
            });

            var availBtn = new ContentButton
            {
                Name = "DownloadServerFileAvailButton",
                Text = file.IsAvailable ? "Available: ON" : "Available: OFF",
                Pressed = file.IsAvailable,
                MinWidth = 110
            };
            availBtn.OnPressed += _ => SendProgramMessage(new DownloadServerActionMessage(
                DownloadServerAction.ToggleFileAvailable,
                capturedPath));

            var selectBtn = new ContentButton
            {
                Name = "DownloadServerFileSelectButton",
                Text = "Access...",
                MinWidth = 84
            };
            selectBtn.OnPressed += _ =>
            {
                _showAccessOverlay = true;
                SendProgramMessage(new DownloadServerActionMessage(
                    DownloadServerAction.SelectFile,
                    capturedPath));
            };

            row.AddChild(infoCol);
            row.AddChild(availBtn);
            row.AddChild(selectBtn);
            rowPanel.AddChild(row);
            _filesContainer.AddChild(rowPanel);
        }
    }
}
