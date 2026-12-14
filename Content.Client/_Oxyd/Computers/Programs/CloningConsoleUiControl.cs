using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Cloning.CloningConsole;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Client UI for <see cref="CloningConsoleProgramComponent"/> (/bin/cloning_console.nte).
/// </summary>
public sealed class CloningConsoleUiControl : ProgramUiControl
{
    private readonly ContentLabel _statusBanner;
    private readonly ContentPanelContainer _targetsPanel;
    private readonly ContentWrapContainer _targetsWrap;
    private readonly ContentLabel _scannerStatusLabel;
    private readonly ContentLabel _scannerBodyLabel;
    private readonly ContentLabel _podTitleLabel;
    private readonly ContentLabel _podStatusLabel;
    private readonly ContentLabel _podMindLabel;
    private readonly ContentLabel _podBodyLabel;
    private readonly ContentButton _cloneBtn;

    public CloningConsoleUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(8),
            SeparationOverride = 8
        };

        var topBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8,
            VerticalAlignment = VAlignment.Center
        };

        topBar.AddChild(new ContentLabel
        {
            Text = "NTOS GENETICS & CLONING CONSOLE",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#7FD8BE")
        });

        var refreshBtn = new ContentButton { Text = "Refresh" };
        refreshBtn.OnPressed += _ =>
            SendProgramMessage(new CloningConsoleProgramActionMessage(CloningConsoleProgramAction.Refresh));
        topBar.AddChild(refreshBtn);

        _statusBanner = new ContentLabel
        {
            Text = "Awaiting telemetry...",
            FontColorOverride = Color.FromHex("#FFB347")
        };

        _targetsPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0E1D2B"),
                BorderColor = Color.FromHex("#1E4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        _targetsWrap = new ContentWrapContainer
        {
            HorizontalExpand = true,
            HorizontalSeparation = 4,
            VerticalSeparation = 4
        };
        _targetsPanel.AddChild(_targetsWrap);

        var columns = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            SeparationOverride = 8
        };

        // Scanner panel
        var scannerPanel = CreateCardPanel();
        var scannerCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };
        scannerCol.AddChild(new ContentLabel
        {
            Text = "GENETIC SCANNER",
            FontColorOverride = Color.FromHex("#00D4FF")
        });
        _scannerStatusLabel = new ContentLabel { Text = "Status: Unknown" };
        _scannerBodyLabel = new ContentLabel { Text = "Occupant: None", HorizontalExpand = true };
        scannerCol.AddChild(_scannerStatusLabel);
        scannerCol.AddChild(_scannerBodyLabel);
        scannerPanel.AddChild(scannerCol);

        // Pod panel
        var podPanel = CreateCardPanel();
        var podCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };
        _podTitleLabel = new ContentLabel
        {
            Text = "CLONING POD",
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        podCol.AddChild(_podTitleLabel);
        _podStatusLabel = new ContentLabel { Text = "Status: Unknown" };
        _podMindLabel = new ContentLabel { Text = "Mind Activity: None" };
        _podBodyLabel = new ContentLabel { Text = "Occupant: None", HorizontalExpand = true };
        podCol.AddChild(_podStatusLabel);
        podCol.AddChild(_podMindLabel);
        podCol.AddChild(_podBodyLabel);
        podPanel.AddChild(podCol);

        columns.AddChild(scannerPanel);
        columns.AddChild(podPanel);

        _cloneBtn = new ContentButton
        {
            Text = "Begin Cloning",
            HorizontalExpand = true,
            MinHeight = 34,
            Disabled = true
        };
        _cloneBtn.OnPressed += _ =>
            SendProgramMessage(new CloningConsoleProgramActionMessage(CloningConsoleProgramAction.Clone));

        root.AddChild(topBar);
        root.AddChild(_targetsPanel);
        root.AddChild(_statusBanner);
        root.AddChild(columns);
        root.AddChild(_cloneBtn);
        AddChild(root);
    }

    private static ContentPanelContainer CreateCardPanel()
    {
        return new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#101B27"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not CloningConsoleProgramUiState state)
            return;

        if (!state.HasHostConsole)
        {
            _targetsPanel.Visible = false;
            _statusBanner.Text = string.IsNullOrWhiteSpace(state.StatusMessage)
                ? "No Cloning Console hardware host connected."
                : state.StatusMessage;
            _statusBanner.FontColorOverride = Color.FromHex("#FF6B6B");
            _cloneBtn.Disabled = true;
            return;
        }

        _targetsPanel.Visible = state.AvailablePods.Count > 0;
        _targetsWrap.RemoveAllChildren();
        foreach (var pod in state.AvailablePods)
        {
            var capturedGuid = pod.Guid;
            var isSelected = string.Equals(pod.Guid, state.TargetPodGuid, StringComparison.OrdinalIgnoreCase);
            var occTag = pod.Occupied
                ? (string.IsNullOrEmpty(pod.OccupantName) ? " [Occupied]" : $" [{pod.OccupantName}]")
                : string.Empty;
            var powerTag = pod.Powered ? string.Empty : " (No Power)";
            var btn = new ContentButton
            {
                Text = $"{pod.Name}{occTag}{powerTag}",
                Pressed = isSelected,
                MinHeight = 24
            };
            btn.OnPressed += _ =>
                SendProgramMessage(new CloningConsoleProgramActionMessage(CloningConsoleProgramAction.SelectPod, capturedGuid));
            _targetsWrap.AddChild(btn);
        }

        _podTitleLabel.Text = string.IsNullOrWhiteSpace(state.TargetPodName)
            ? "CLONING POD"
            : $"CLONING POD: {state.TargetPodName}";

        if (!state.Powered)
        {
            _statusBanner.Text = "Console unpowered.";
            _statusBanner.FontColorOverride = Color.FromHex("#FF6B6B");
            _cloneBtn.Disabled = true;
            return;
        }

        _statusBanner.Text = !string.IsNullOrWhiteSpace(state.StatusMessage)
            ? state.StatusMessage
            : state.CloningStatus switch
            {
                ClonerStatus.Ready => "Ready to clone.",
                ClonerStatus.ScannerEmpty => "Genetic scanner is empty.",
                ClonerStatus.ScannerOccupantAlive => "Occupant is still alive.",
                ClonerStatus.OccupantMetaphyiscal => "Occupant's mind is already active elsewhere.",
                ClonerStatus.ClonerOccupied => "Cloning pod is currently occupied.",
                ClonerStatus.NoClonerDetected => "No cloning pod detected.",
                ClonerStatus.NoMindDetected => "No mind detected in occupant.",
                _ => "Standby."
            };
        _statusBanner.FontColorOverride = state.CloningStatus == ClonerStatus.Ready
            ? Color.FromHex("#7FD8BE")
            : Color.FromHex("#FFB347");

        if (!state.ScannerConnected)
        {
            _scannerStatusLabel.Text = "Connection: Not linked";
            _scannerBodyLabel.Text = "Occupant: N/A";
        }
        else if (!state.ScannerInRange)
        {
            _scannerStatusLabel.Text = "Connection: Out of range";
            _scannerBodyLabel.Text = "Occupant: N/A";
        }
        else
        {
            _scannerStatusLabel.Text = "Connection: Online";
            _scannerBodyLabel.Text = string.IsNullOrWhiteSpace(state.ScannerBodyInfo)
                ? "Occupant: Empty"
                : $"Occupant: {state.ScannerBodyInfo}";
        }

        if (!state.ClonerConnected)
        {
            _podStatusLabel.Text = "Connection: Not linked";
            _podMindLabel.Text = "Mind Activity: N/A";
            _podBodyLabel.Text = "Occupant: N/A";
        }
        else if (!state.ClonerInRange)
        {
            _podStatusLabel.Text = "Connection: Out of range";
            _podMindLabel.Text = "Mind Activity: N/A";
            _podBodyLabel.Text = "Occupant: N/A";
        }
        else
        {
            _podStatusLabel.Text = "Connection: Online";
            _podMindLabel.Text = state.MindPresent ? "Mind Activity: Present" : "Mind Activity: None";
            _podBodyLabel.Text = string.IsNullOrWhiteSpace(state.ClonerBodyInfo)
                ? "Occupant: Empty"
                : $"Occupant: {state.ClonerBodyInfo}";
        }

        _cloneBtn.Disabled = !state.Powered ||
                             !state.ScannerConnected ||
                             !state.ScannerInRange ||
                             !state.ClonerConnected ||
                             !state.ClonerInRange ||
                             state.CloningStatus != ClonerStatus.Ready;
    }
}
