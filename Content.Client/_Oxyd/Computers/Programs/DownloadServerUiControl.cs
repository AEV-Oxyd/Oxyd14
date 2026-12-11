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
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _serviceToggleBtn;
    private readonly ContentLabel _selectedFileLabel;
    private readonly ContentLabel _selectedFileRulesLabel;
    private readonly ContentButton _clearAccessBtn;
    private readonly ContentWrapContainer _authedTagsWrap;
    private readonly ContentBoxContainer _filesContainer;

    private string _selectedPath = string.Empty;

    public DownloadServerUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(10),
            SeparationOverride = 8
        };

        var headerCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = CreateCardStyle("#1F4B66")
        };
        var headerCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        headerCol.AddChild(new ContentLabel
        {
            Name = "DownloadServerHeaderLabel",
            Text = "FILE DOWNLOAD SERVICE PROVIDER",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        });
        _statusLabel = new ContentLabel
        {
            Name = "DownloadServerStatusLabel",
            Text = "Ready",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#FFE066")
        };
        headerCol.AddChild(_statusLabel);

        var topBtnRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _serviceToggleBtn = new ContentButton
        {
            Name = "DownloadServerServiceToggleButton",
            Text = "DownloadService: ON",
            Pressed = true,
            MinWidth = 170
        };
        _serviceToggleBtn.OnPressed += _ => SendProgramMessage(new DownloadServerActionMessage(DownloadServerAction.ToggleService));

        var refreshBtn = new ContentButton
        {
            Name = "DownloadServerRefreshButton",
            Text = "Refresh"
        };
        refreshBtn.OnPressed += _ => SendProgramMessage(new DownloadServerActionMessage(DownloadServerAction.Refresh));

        topBtnRow.AddChild(_serviceToggleBtn);
        topBtnRow.AddChild(refreshBtn);
        headerCol.AddChild(topBtnRow);
        headerCard.AddChild(headerCol);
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

        // Selected file access configuration panel
        var accessCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = CreateCardStyle("#2C5D3F")
        };
        var accessCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _selectedFileLabel = new ContentLabel
        {
            Name = "DownloadServerSelectedFileLabel",
            Text = "Selected File: (none)",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88FFAA")
        };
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
            MaxHeight = 140,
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

        accessCol.AddChild(_selectedFileLabel);
        accessCol.AddChild(_selectedFileRulesLabel);
        accessCol.AddChild(accessHeaderRow);
        accessCol.AddChild(authedTagsScroll);
        accessCard.AddChild(accessCol);
        bodyCol.AddChild(accessCard);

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

        AddChild(root);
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

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not DownloadServerUiState state)
            return;

        _statusLabel.Text = state.StatusMessage;
        _serviceToggleBtn.Disabled = !state.IsSupportedServer;
        _serviceToggleBtn.Pressed = state.ServiceEnabled;
        _serviceToggleBtn.Text = state.ServiceEnabled ? "DownloadService: ON" : "DownloadService: OFF";

        _selectedPath = state.SelectedFilePath;
        var selectedEntry = state.Files.FirstOrDefault(f =>
            string.Equals(f.FilePath, state.SelectedFilePath, StringComparison.OrdinalIgnoreCase));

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
                    Text = active ? $"[REQ] {tag.DisplayName}" : $"+ {tag.DisplayName}",
                    Pressed = active,
                    Disabled = selectedEntry == null
                };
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

        _filesContainer.RemoveAllChildren();
        if (state.Files.Count == 0)
        {
            _filesContainer.AddChild(new ContentLabel
            {
                Text = "(No transferable files on server drive)",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var file in state.Files)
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
                Text = isSelected ? "Selected" : "Access...",
                Pressed = isSelected,
                MinWidth = 84
            };
            selectBtn.OnPressed += _ => SendProgramMessage(new DownloadServerActionMessage(
                DownloadServerAction.SelectFile,
                capturedPath));

            row.AddChild(infoCol);
            row.AddChild(availBtn);
            row.AddChild(selectBtn);
            rowPanel.AddChild(row);
            _filesContainer.AddChild(rowPanel);
        }
    }
}
