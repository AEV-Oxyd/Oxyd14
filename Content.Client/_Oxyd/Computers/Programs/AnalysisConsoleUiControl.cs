using System.Numerics;
using System.Text;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.Message;
using Content.Client.UserInterface.Controls;
using Content.Client.Xenoarchaeology.Artifact;
using Content.Client.Xenoarchaeology.Ui;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Xenoarchaeology.Artifact.Components;
using Robust.Client.Audio;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Audio;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Dedicated NTOS UI for /bin/analysis_console.nte (Xenoarchaeology Analysis Console).
/// Displays the linked Artifact Analyzer's artifact sprite and interactive node graph,
/// and lets the user select which networked R&amp;D Server receives extracted points.
/// </summary>
public sealed partial class AnalysisConsoleUiControl : ProgramUiControl
{
    private static readonly TimeSpan ExtractInfoDisplayDuration = TimeSpan.FromSeconds(3);
    private static readonly SoundPathSpecifier ScanFinishedSound = new("/Audio/Machines/scan_finish.ogg");

    [Dependency] private IEntityManager _entMan = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private Robust.Client.Player.IPlayerManager _player = default!;

    private readonly XenoArtifactSystem _xenoArtifact;
    private readonly AudioSystem _audio;

    private readonly ContentBoxContainer _mainRoot;
    private readonly ContentPanelContainer _lockBanner;
    private readonly ContentLabel _lockBannerLabel;
    private readonly ContentPanelContainer _headerPanel;
    private readonly ContentLabel _connectionLabel;
    private readonly ContentButton _disconnectBtn;
    private readonly ContentLabel _pointsLabel;
    private readonly ContentPanelContainer _serverOverlay;
    private readonly ContentBoxContainer _serverOverlayList;
    private readonly ContentLabel _serverOverlayEmptyLabel;
    private readonly ContentLabel _statusLabel;

    private readonly ContentBoxContainer _bodyRow;
    private readonly SpriteView _artifactView;
    private readonly ContentBoxContainer _extractContainer;
    private readonly RichTextLabel _extractResearchLabel;
    private readonly RichTextLabel _extractSumLabel;
    private readonly ContentBoxContainer _nodeViewContainer;
    private readonly ContentLabel _noneSelectedLabel;
    private readonly ContentBoxContainer _infoContainer;
    private readonly RichTextLabel _idValueLabel;
    private readonly RichTextLabel _classValueLabel;
    private readonly RichTextLabel _lockedValueLabel;
    private readonly RichTextLabel _durabilityValueLabel;
    private readonly RichTextLabel _effectValueLabel;
    private readonly RichTextLabel _triggerValueLabel;
    private readonly ContentButton _extractBtn;

    private readonly XenoArtifactGraphControl _graphControl;
    private readonly ContentLabel _noArtiLabel;

    private Entity<XenoArtifactComponent>? _currentArtifact;
    private Entity<XenoArtifactNodeComponent>? _currentNode;
    private int _lastExtractionSequence;
    private bool _hasInitialState;
    private TimeSpan? _hideExtractInfoAt;

    public AnalysisConsoleUiControl()
    {
        IoCManager.InjectDependencies(this);
        _xenoArtifact = _entMan.System<XenoArtifactSystem>();
        _audio = _entMan.System<AudioSystem>();

        HorizontalExpand = true;
        VerticalExpand = true;

        _mainRoot = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6
        };

        _lockBanner = new ContentPanelContainer
        {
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
            Text = "TERMINAL LOCKED — Swipe authorized ID card to unlock.",
            FontColorOverride = Color.FromHex("#FF8888"),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center
        };
        _lockBanner.AddChild(_lockBannerLabel);

        // Header & R&D Server Selector
        _headerPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#111726"),
                BorderColor = Color.FromHex("#7B3FA0"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        var headerCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        var topRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        _connectionLabel = new ContentLabel
        {
            Text = "Disconnected",
            FontColorOverride = Color.FromHex("#D6A8FF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        };
        _pointsLabel = new ContentLabel
        {
            Text = "Points: 0",
            FontColorOverride = Color.FromHex("#72E89B"),
            VerticalAlignment = VAlignment.Center
        };
        _disconnectBtn = new ContentButton
        {
            Name = "AnalysisDisconnectBtn",
            Text = "Disconnect",
            MinWidth = 92,
            MinHeight = 24,
            Visible = false
        };
        _disconnectBtn.OnPressed += _ => SendProgramMessage(new AnalysisConsoleActionMessage(AnalysisConsoleAction.DisconnectServer));

        topRow.AddChild(_connectionLabel);
        topRow.AddChild(_pointsLabel);
        topRow.AddChild(_disconnectBtn);
        headerCol.AddChild(topRow);

        _headerPanel.AddChild(headerCol);
        _mainRoot.AddChild(_headerPanel);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#88E0B8"),
            WordWrap = true
        };
        _mainRoot.AddChild(_statusLabel);

        // Main Body: Left Sidebar (Sprite + Node Info / Extraction) + Right Graph
        _bodyRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };

        var leftCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            MinWidth = 240,
            MaxWidth = 240,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var spritePanel = new ContentPanelContainer
        {
            HorizontalAlignment = HAlignment.Center,
            MinSize = new Vector2(120, 120),
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0C1018"),
                BorderColor = Color.FromHex("#3A2B4D"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };
        _artifactView = new SpriteView
        {
            Name = "AnalysisArtifactView",
            Scale = new Vector2(3, 3),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            HorizontalExpand = true,
            VerticalExpand = true
        };
        spritePanel.AddChild(_artifactView);
        leftCol.AddChild(spritePanel);

        // Extraction Summary Container (shown temporarily after extraction)
        _extractContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false
        };
        var extractPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#07090E"),
                BorderColor = Color.FromHex("#443366"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };
        var extractInner = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true
        };
        var extractScroll = new ContentScrollContainer
        {
            HScrollEnabled = false,
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _extractResearchLabel = new RichTextLabel
        {
            VerticalAlignment = VAlignment.Top,
            HorizontalAlignment = HAlignment.Left
        };
        extractScroll.AddChild(_extractResearchLabel);
        extractInner.AddChild(extractScroll);
        _extractSumLabel = new RichTextLabel
        {
            VerticalAlignment = VAlignment.Bottom,
            HorizontalAlignment = HAlignment.Left
        };
        extractInner.AddChild(_extractSumLabel);
        extractPanel.AddChild(extractInner);
        _extractContainer.AddChild(extractPanel);
        leftCol.AddChild(_extractContainer);

        // Node Inspector + Extract Button
        _nodeViewContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var infoScroll = new ContentScrollContainer
        {
            HScrollEnabled = false,
            HorizontalExpand = true,
            VerticalExpand = true
        };
        var infoScrollBody = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true
        };

        _noneSelectedLabel = new ContentLabel
        {
            Text = Loc.GetString("analysis-console-no-node"),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            VerticalExpand = true,
            Visible = false
        };
        infoScrollBody.AddChild(_noneSelectedLabel);

        _infoContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 3,
            Visible = false
        };

        (RichTextLabel val, ContentBoxContainer row) MakeInfoRow(string titleLoc)
        {
            var row = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true };
            var keyLbl = new RichTextLabel { HorizontalExpand = true };
            keyLbl.SetMarkup(Loc.GetString(titleLoc));
            var valLbl = new RichTextLabel { HorizontalAlignment = HAlignment.Right };
            row.AddChild(keyLbl);
            row.AddChild(valLbl);
            return (valLbl, row);
        }

        var (idVal, idRow) = MakeInfoRow("analysis-console-info-id");
        _idValueLabel = idVal;
        _infoContainer.AddChild(idRow);

        var (clsVal, clsRow) = MakeInfoRow("analysis-console-info-class");
        _classValueLabel = clsVal;
        _infoContainer.AddChild(clsRow);

        var (lckVal, lckRow) = MakeInfoRow("analysis-console-info-locked");
        _lockedValueLabel = lckVal;
        _infoContainer.AddChild(lckRow);

        var (durVal, durRow) = MakeInfoRow("analysis-console-info-durability");
        _durabilityValueLabel = durVal;
        _infoContainer.AddChild(durRow);

        var effKey = new RichTextLabel { Margin = new Thickness(0, 8, 0, 0) };
        effKey.SetMarkup(Loc.GetString("analysis-console-info-effect"));
        _effectValueLabel = new RichTextLabel { HorizontalExpand = true };
        _infoContainer.AddChild(effKey);
        _infoContainer.AddChild(_effectValueLabel);

        var trgKey = new RichTextLabel { Margin = new Thickness(0, 4, 0, 0) };
        trgKey.SetMarkup(Loc.GetString("analysis-console-info-trigger"));
        _triggerValueLabel = new RichTextLabel { HorizontalExpand = true };
        _infoContainer.AddChild(trgKey);
        _infoContainer.AddChild(_triggerValueLabel);

        infoScrollBody.AddChild(_infoContainer);
        infoScroll.AddChild(infoScrollBody);
        _nodeViewContainer.AddChild(infoScroll);

        _extractBtn = new ContentButton
        {
            Name = "AnalysisExtractBtn",
            Text = Loc.GetString("analysis-console-extract-button"),
            HorizontalExpand = true,
            MinHeight = 32,
            Disabled = true
        };
        _extractBtn.OnPressed += _ => SendProgramMessage(new AnalysisConsoleActionMessage(AnalysisConsoleAction.ExtractPoints));
        _nodeViewContainer.AddChild(_extractBtn);

        leftCol.AddChild(_nodeViewContainer);
        _bodyRow.AddChild(leftCol);

        // Right Column: Graph Panel
        var graphPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#000000"),
                BorderColor = Color.FromHex("#2E2440"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };

        _graphControl = new XenoArtifactGraphControl
        {
            Name = "AnalysisGraphControl",
            HorizontalAlignment = HAlignment.Stretch,
            VerticalAlignment = VAlignment.Stretch
        };
        _graphControl.OnNodeSelected += node =>
        {
            _currentNode = node;
            SetSelectedNode(node);
        };

        _noArtiLabel = new ContentLabel
        {
            Name = "AnalysisNoArtiLabel",
            Text = Loc.GetString("analysis-console-info-no-artifact"),
            HorizontalExpand = true,
            VerticalExpand = true,
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center
        };
        _graphControl.AddChild(_noArtiLabel);
        graphPanel.AddChild(_graphControl);
        _bodyRow.AddChild(graphPanel);

        _serverOverlay = new ContentPanelContainer
        {
            Name = "AnalysisServerSelectionOverlay",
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
                BackgroundColor = Color.FromHex("#111726"),
                BorderColor = Color.FromHex("#7B3FA0"),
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
            Text = "SELECT R&D SERVER",
            FontColorOverride = Color.FromHex("#D6A8FF"),
            HorizontalAlignment = HAlignment.Left,
            VerticalAlignment = VAlignment.Center
        });
        _serverOverlayEmptyLabel = new ContentLabel
        {
            Text = "No R&D servers found on network.",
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

        var rootLayout = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true
        };
        LayoutContainer.SetAnchorAndMarginPreset(_mainRoot, LayoutContainer.LayoutPreset.Wide);
        LayoutContainer.SetAnchorAndMarginPreset(_serverOverlay, LayoutContainer.LayoutPreset.Wide);
        LayoutContainer.SetAnchorAndMarginPreset(_lockBanner, LayoutContainer.LayoutPreset.Wide);

        _mainRoot.AddChild(_bodyRow);
        rootLayout.AddChild(_mainRoot);
        rootLayout.AddChild(_serverOverlay);
        rootLayout.AddChild(_lockBanner);
        AddChild(rootLayout);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);

        if (_hideExtractInfoAt == null || _timing.CurTime < _hideExtractInfoAt)
            return;

        _extractContainer.Visible = false;
        _nodeViewContainer.Visible = true;
        _hideExtractInfoAt = null;
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not AnalysisConsoleUiState state)
            return;

        _mainRoot.Visible = true;

        if (state.IsLocked)
        {
            _headerPanel.Visible = false;
            _statusLabel.Visible = false;
            _bodyRow.Visible = false;
            _serverOverlay.Visible = false;
            _lockBanner.Visible = true;
            _lockBannerLabel.Text = state.StatusMessage;
            return;
        }

        _headerPanel.Visible = true;
        _statusLabel.Visible = true;
        _bodyRow.Visible = true;
        _lockBanner.Visible = false;

        _statusLabel.Text = state.StatusMessage;

        var hasServer = !string.IsNullOrEmpty(state.ConnectedServerGuid);
        _connectionLabel.Text = !state.IsNetworkConnected
            ? "Network: OFFLINE"
            : hasServer
                ? $"{state.ConnectedServerName} [{state.ConnectedServerGuid}]"
                : "Disconnected";
        _disconnectBtn.Visible = hasServer;
        _pointsLabel.Text = $"Points: {state.ServerPoints}";

        _serverOverlay.Visible = !hasServer;
        _serverOverlayList.RemoveAllChildren();
        if (!hasServer)
        {
            _serverOverlayEmptyLabel.Visible = !state.IsNetworkConnected || state.AvailableServers.Count == 0;
            _serverOverlayEmptyLabel.Text = !state.IsNetworkConnected
                ? "Network offline — connect to a router to discover R&D servers."
                : "No R&D servers advertised on the network.";

            foreach (var srv in state.AvailableServers)
            {
                var capturedGuid = srv.Guid;
                var statusTag = srv.Online ? $"{srv.Points} pts" : "OFFLINE";
                var btn = new ContentButton
                {
                    Name = $"AnalysisServerBtn_{capturedGuid}",
                    Text = $"{srv.Name} [{capturedGuid}] — {statusTag}",
                    HorizontalExpand = true,
                    Disabled = !srv.Online,
                    MinHeight = 28
                };
                btn.OnPressed += _ => SendProgramMessage(new AnalysisConsoleActionMessage(AnalysisConsoleAction.SelectServer, capturedGuid));
                _serverOverlayList.AddChild(btn);
            }
        }

        Entity<XenoArtifactComponent>? arti = null;
        if (state.ArtifactNetEntity is { } artNet)
        {
            var artUid = _entMan.GetEntity(artNet);
            if (_entMan.TryGetComponent<XenoArtifactComponent>(artUid, out var artComp))
                arti = (artUid, artComp);
        }

        _currentArtifact = arti;
        _artifactView.SetEntity(arti);
        _graphControl.SetArtifact(arti);

        _extractBtn.Disabled = arti == null || !hasServer;

        if (arti == null)
            _noneSelectedLabel.Visible = false;

        _noArtiLabel.Visible = true;
        if (!state.HasAnalyzer)
            _noArtiLabel.Text = Loc.GetString("analysis-console-info-no-scanner");
        else if (!state.IsAnalyzerPowered)
            _noArtiLabel.Text = "Analyzer pad is unpowered.";
        else if (arti == null)
            _noArtiLabel.Text = Loc.GetString("analysis-console-info-no-artifact");
        else
            _noArtiLabel.Visible = false;

        if (_currentNode == null
            || arti == null
            || !_xenoArtifact.TryGetIndex((arti.Value, arti.Value), _currentNode.Value, out _))
        {
            SetSelectedNode(null);
        }

        if (!_hasInitialState)
        {
            _hasInitialState = true;
            _lastExtractionSequence = state.ExtractionSequence;
        }
        else if (state.ExtractionSequence > _lastExtractionSequence)
        {
            _lastExtractionSequence = state.ExtractionSequence;
            ShowExtractionSummary(state);
        }
    }

    private void ShowExtractionSummary(AnalysisConsoleUiState state)
    {
        _extractContainer.Visible = true;
        _nodeViewContainer.Visible = false;

        var msg = new FormattedMessage();
        if (state.LastExtractionEntries.Count == 0)
        {
            msg.AddMarkupOrThrow(Loc.GetString("analysis-console-extract-none"));
        }
        else
        {
            foreach (var entry in state.LastExtractionEntries)
            {
                var line = Loc.GetString("analysis-console-extract-value", ("id", entry.NodeId), ("value", entry.Points));
                msg.AddMarkupOrThrow(line);
                msg.PushNewline();
            }
        }

        _extractResearchLabel.SetMessage(msg);
        _extractSumLabel.SetMarkup(Loc.GetString("analysis-console-extract-sum", ("value", state.LastExtractionSum)));
        _hideExtractInfoAt = _timing.CurTime + ExtractInfoDisplayDuration;
        _audio.PlayGlobal(ScanFinishedSound, _player.LocalEntity ?? EntityUid.Invalid, AudioParams.Default.WithVolume(1f));
    }

    private void SetSelectedNode(Entity<XenoArtifactNodeComponent>? node)
    {
        _infoContainer.Visible = node != null;
        if (_currentArtifact is not { } artifact)
            return;

        _noneSelectedLabel.Visible = node == null;
        if (node == null)
            return;

        var nodeId = _xenoArtifact.GetNodeId(node.Value);
        _idValueLabel.SetMarkup(Loc.GetString("analysis-console-info-id-value", ("id", nodeId)));

        int lockedState;
        if (_xenoArtifact.IsNodeActive(artifact, node.Value))
            lockedState = 2;
        else
            lockedState = node.Value.Comp.Locked ? 0 : 1;

        _lockedValueLabel.SetMarkup(Loc.GetString("analysis-console-info-locked-value", ("state", lockedState)));

        var percent = (float) node.Value.Comp.Durability / node.Value.Comp.MaxDurability;
        var color = percent switch
        {
            >= 0.75f => Color.Lime,
            >= 0.50f => Color.Yellow,
            _ => Color.Red
        };
        _durabilityValueLabel.SetMarkup(Loc.GetString("analysis-console-info-durability-value",
            ("color", color),
            ("current", node.Value.Comp.Durability),
            ("max", node.Value.Comp.MaxDurability)));

        var hasInfo = _xenoArtifact.HasUnlockedPredecessor(artifact, node.Value);
        _effectValueLabel.SetMarkup(Loc.GetString("analysis-console-info-effect-value",
            ("state", hasInfo),
            ("info", _entMan.GetComponentOrNull<MetaDataComponent>(node.Value)?.EntityDescription ?? string.Empty)));

        var predecessorNodes = _xenoArtifact.GetPredecessorNodes(artifact.Owner, node.Value);
        if (!hasInfo)
        {
            _triggerValueLabel.SetMarkup(Loc.GetString("analysis-console-info-effect-value", ("state", false)));
        }
        else
        {
            var triggerStr = new StringBuilder();
            triggerStr.Append("- ");
            triggerStr.Append(Loc.GetString(node.Value.Comp.TriggerTip!));

            foreach (var predecessor in predecessorNodes)
            {
                triggerStr.AppendLine();
                triggerStr.Append("- ");
                triggerStr.Append(Loc.GetString(predecessor.Comp.TriggerTip!));
            }

            _triggerValueLabel.SetMarkup(Loc.GetString("analysis-console-info-triggered-value", ("triggers", triggerStr.ToString())));
        }

        _classValueLabel.SetMarkup(Loc.GetString("analysis-console-info-class-value",
            ("class", Loc.GetString($"artifact-node-class-{Math.Min(6, predecessorNodes.Count + 1)}"))));
    }
}
