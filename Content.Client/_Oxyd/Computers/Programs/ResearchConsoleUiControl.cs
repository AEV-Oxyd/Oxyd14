using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.Research;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Research.Prototypes;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Dedicated NTOS UI for /bin/research_console.nte.
/// Renders the R&D technology tree as an interactive visual node graph (icon-only nodes
/// connected by prerequisite lines) with a dedicated selection description & unlock panel.
/// </summary>
public sealed partial class ResearchConsoleUiControl : ProgramUiControl
{
    private const float NodeSize = 74f;
    private const float IconDisplaySize = 64f;
    private const float TierColGap = 36f;
    private const float NodeRowGap = 12f;
    private const float CanvasPad = 10f;

    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IEntityManager _entMan = default!;

    private readonly ResearchSystem _research;
    private readonly SpriteSystem _sprite;

    private readonly ContentBoxContainer _mainRoot;
    private readonly ContentPanelContainer _lockBanner;
    private readonly ContentLabel _lockBannerLabel;
    private readonly ContentPanelContainer _headerPanel;
    private readonly ContentLabel _connectionLabel;
    private readonly ContentLabel _pointsLabel;
    private readonly ContentLabel _disciplineLabel;
    private readonly ContentWrapContainer _serverListWrap;
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _tabTreeBtn;
    private readonly ContentButton _tabUnlockedBtn;
    private readonly ContentWrapContainer _disciplineFilterWrap;

    private readonly ContentBoxContainer _treeSplitRow;
    private readonly ContentScrollContainer _treeScroll;
    private readonly TechTreeCanvas _treeCanvas;

    private readonly ContentPanelContainer _detailPanel;
    private readonly ContentTextureRect _detailIcon;
    private readonly ContentLabel _detailTitle;
    private readonly ContentLabel _detailMeta;
    private readonly ContentLabel _detailDesc;
    private readonly ContentLabel _detailPrereqs;
    private readonly ContentButton _detailUnlockBtn;

    private readonly ContentScrollContainer _unlockedScroll;
    private readonly ContentBoxContainer _unlockedList;

    private ResearchConsoleUiState? _lastState;
    private int _activeTab;
    private string? _selectedTechId;
    private string? _selectedDisciplineFilter;

    public ResearchConsoleUiControl()
    {
        IoCManager.InjectDependencies(this);
        _research = _entMan.System<ResearchSystem>();
        _sprite = _entMan.System<SpriteSystem>();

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
            Text = "R&D Server: Disconnected",
            FontColorOverride = Color.FromHex("#D6A8FF"),
            HorizontalExpand = true
        };
        var refreshBtn = new ContentButton
        {
            Name = "RndRefreshBtn",
            Text = "Refresh",
            MinWidth = 84,
            MinHeight = 24
        };
        refreshBtn.OnPressed += _ => SendProgramMessage(new ResearchConsoleActionMessage(ResearchConsoleAction.Refresh));

        topRow.AddChild(_connectionLabel);
        topRow.AddChild(refreshBtn);
        headerCol.AddChild(topRow);

        var statsRow = new ContentWrapContainer { HorizontalSeparation = 14, VerticalSeparation = 4 };
        _pointsLabel = new ContentLabel
        {
            Text = "Points: 0",
            FontColorOverride = Color.FromHex("#72E89B")
        };
        _disciplineLabel = new ContentLabel
        {
            Text = "Main Discipline: None",
            FontColorOverride = Color.FromHex("#A8D8FF")
        };
        statsRow.AddChild(_pointsLabel);
        statsRow.AddChild(_disciplineLabel);
        headerCol.AddChild(statsRow);

        _serverListWrap = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        headerCol.AddChild(_serverListWrap);

        _headerPanel.AddChild(headerCol);
        _mainRoot.AddChild(_headerPanel);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#88E0B8"),
            WordWrap = true
        };
        _mainRoot.AddChild(_statusLabel);

        var tabRow = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        _tabTreeBtn = new ContentButton { Text = "Tech Tree", MinHeight = 26, Pressed = true };
        _tabUnlockedBtn = new ContentButton { Text = "Unlocked (.ntrsf)", MinHeight = 26 };

        _tabTreeBtn.OnPressed += _ => SetTab(0);
        _tabUnlockedBtn.OnPressed += _ => SetTab(1);

        tabRow.AddChild(_tabTreeBtn);
        tabRow.AddChild(_tabUnlockedBtn);
        _mainRoot.AddChild(tabRow);

        _disciplineFilterWrap = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        _mainRoot.AddChild(_disciplineFilterWrap);

        // Visual Tech Tree Canvas (left) + Top-Down Description Panel (right)
        _treeSplitRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        _treeScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = true,
            VScrollEnabled = true
        };
        _treeCanvas = new TechTreeCanvas();
        _treeScroll.AddChild(_treeCanvas);
        _treeSplitRow.AddChild(_treeScroll);

        // Selected Node Description & Unlock Panel (top-down on the right)
        _detailPanel = new ContentPanelContainer
        {
            MinWidth = 215f,
            MaxWidth = 245f,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1522"),
                BorderColor = Color.FromHex("#2E4A6D"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };

        var detailCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var detailIconFrame = new ContentPanelContainer
        {
            MinSize = new Vector2(46, 46),
            MaxSize = new Vector2(46, 46),
            HorizontalAlignment = HAlignment.Center,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#080D14"),
                BorderColor = Color.FromHex("#28405C"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 5,
                ContentMarginRightOverride = 5,
                ContentMarginTopOverride = 5,
                ContentMarginBottomOverride = 5
            }
        };
        _detailIcon = new ContentTextureRect
        {
            DisplaySize = new Vector2(34, 34),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center
        };
        detailIconFrame.AddChild(_detailIcon);
        detailCol.AddChild(detailIconFrame);

        _detailTitle = new ContentLabel
        {
            Text = "Select a node",
            HorizontalAlignment = HAlignment.Center,
            WordWrap = true,
            FontColorOverride = Color.FromHex("#E6F4FA")
        };
        _detailMeta = new ContentLabel
        {
            Text = string.Empty,
            HorizontalAlignment = HAlignment.Center,
            WordWrap = true,
            FontColorOverride = Color.FromHex("#9CC8E8")
        };
        detailCol.AddChild(_detailTitle);
        detailCol.AddChild(_detailMeta);

        var detailBodyScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        var detailBodyCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _detailDesc = new ContentLabel
        {
            Text = string.Empty,
            WordWrap = true,
            FontColorOverride = Color.FromHex("#B8CCE0")
        };
        _detailPrereqs = new ContentLabel
        {
            Text = string.Empty,
            WordWrap = true,
            FontColorOverride = Color.FromHex("#7EA0BF")
        };
        detailBodyCol.AddChild(_detailDesc);
        detailBodyCol.AddChild(_detailPrereqs);
        detailBodyScroll.AddChild(detailBodyCol);
        detailCol.AddChild(detailBodyScroll);

        _detailUnlockBtn = new ContentButton
        {
            Text = "Unlock",
            HorizontalExpand = true,
            MinHeight = 30,
            Visible = false
        };
        _detailUnlockBtn.OnPressed += _ =>
        {
            if (!string.IsNullOrEmpty(_selectedTechId))
                SendProgramMessage(new ResearchConsoleActionMessage(ResearchConsoleAction.UnlockTechnology, _selectedTechId));
        };
        detailCol.AddChild(_detailUnlockBtn);

        _detailPanel.AddChild(detailCol);
        _treeSplitRow.AddChild(_detailPanel);
        _mainRoot.AddChild(_treeSplitRow);

        // Unlocked (.ntrsf) tab
        _unlockedScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true,
            Visible = false
        };
        _unlockedList = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _unlockedScroll.AddChild(_unlockedList);
        _mainRoot.AddChild(_unlockedScroll);

        _mainRoot.AddChild(_lockBanner);
        AddChild(_mainRoot);
    }

    private void SetTab(int idx)
    {
        _activeTab = idx;
        _tabTreeBtn.Pressed = idx == 0;
        _tabUnlockedBtn.Pressed = idx == 1;

        _treeSplitRow.Visible = idx == 0;
        _disciplineFilterWrap.Visible = idx == 0;
        _unlockedScroll.Visible = idx == 1;

        if (_lastState != null)
            RebuildView(_lastState);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ResearchConsoleUiState state)
            return;

        _lastState = state;
        _mainRoot.Visible = true;

        if (state.IsLocked)
        {
            _headerPanel.Visible = false;
            _statusLabel.Visible = false;
            _treeSplitRow.Visible = false;
            _disciplineFilterWrap.Visible = false;
            _unlockedScroll.Visible = false;
            _lockBanner.Visible = true;
            _lockBannerLabel.Text = state.StatusMessage;
            return;
        }

        _headerPanel.Visible = true;
        _statusLabel.Visible = true;
        _lockBanner.Visible = false;
        _treeSplitRow.Visible = _activeTab == 0;
        _disciplineFilterWrap.Visible = _activeTab == 0;
        _unlockedScroll.Visible = _activeTab == 1;

        _statusLabel.Text = state.StatusMessage;

        var hasServer = !string.IsNullOrEmpty(state.ConnectedServerGuid);
        _connectionLabel.Text = !state.IsNetworkConnected
            ? "Network: OFFLINE"
            : hasServer
                ? $"R&D Server: {state.ConnectedServerName} [{state.ConnectedServerGuid}]"
                : "R&D Server: Disconnected";

        _pointsLabel.Text = $"Points: {state.Points}";

        if (!string.IsNullOrEmpty(state.MainDiscipline) &&
            _proto.TryIndex<TechDisciplinePrototype>(state.MainDiscipline, out var mainDisc))
        {
            _disciplineLabel.Text = $"Main Discipline: {Loc.GetString(mainDisc.Name)}";
            _disciplineLabel.FontColorOverride = mainDisc.Color;
        }
        else
        {
            _disciplineLabel.Text = "Main Discipline: None";
            _disciplineLabel.FontColorOverride = Color.FromHex("#A8D8FF");
        }

        _serverListWrap.RemoveAllChildren();
        foreach (var srv in state.AvailableServers)
        {
            var guidCopy = srv.Guid;
            var isSelected = string.Equals(guidCopy, state.ConnectedServerGuid, StringComparison.OrdinalIgnoreCase);
            var statusTag = srv.Online ? $"{srv.Points} pts" : "OFFLINE";
            var btn = new ContentButton
            {
                Name = $"RndServerBtn_{guidCopy}",
                Text = $"{srv.Name} [{guidCopy}] ({statusTag})",
                Pressed = isSelected,
                Disabled = !srv.Online,
                MinHeight = 24
            };
            btn.OnPressed += _ => SendProgramMessage(new ResearchConsoleActionMessage(ResearchConsoleAction.SelectServer, guidCopy));
            _serverListWrap.AddChild(btn);
        }

        if (hasServer)
        {
            var discBtn = new ContentButton
            {
                Name = "RndDisconnectBtn",
                Text = "Disconnect",
                MinHeight = 24
            };
            discBtn.OnPressed += _ => SendProgramMessage(new ResearchConsoleActionMessage(ResearchConsoleAction.DisconnectServer));
            _serverListWrap.AddChild(discBtn);
        }

        if (_selectedDisciplineFilter == null && state.SupportedDisciplines.Count > 0)
            _selectedDisciplineFilter = state.SupportedDisciplines[0];

        if (_selectedTechId == null && state.CurrentTechnologyCards.Count > 0)
            _selectedTechId = state.CurrentTechnologyCards[0];

        RebuildView(state);
    }

    private void RebuildView(ResearchConsoleUiState state)
    {
        if (_activeTab == 0)
        {
            RebuildDisciplineFilters(state);
            RebuildTechTree(state);
            UpdateDetailPanel(state);
        }
        else
        {
            RebuildUnlockedTab(state);
        }
    }

    private void RebuildDisciplineFilters(ResearchConsoleUiState state)
    {
        _disciplineFilterWrap.RemoveAllChildren();

        if (string.IsNullOrEmpty(state.ConnectedServerGuid))
            return;

        if ((_selectedDisciplineFilter == null || !state.SupportedDisciplines.Contains(_selectedDisciplineFilter)) &&
            state.SupportedDisciplines.Count > 0)
        {
            _selectedDisciplineFilter = state.SupportedDisciplines[0];
        }

        foreach (var discId in state.SupportedDisciplines)
        {
            if (!_proto.TryIndex<TechDisciplinePrototype>(discId, out var disc))
                continue;

            var discIdCopy = discId;
            var btn = new ContentButton
            {
                Name = $"RndDisciplineBtn_{discIdCopy}",
                Text = Loc.GetString(disc.Name),
                Icon = _sprite.Frame0(disc.Icon),
                IconSize = new Vector2(16, 16),
                Pressed = string.Equals(_selectedDisciplineFilter, discIdCopy, StringComparison.Ordinal),
                MinHeight = 24
            };
            btn.OnPressed += _ =>
            {
                _selectedDisciplineFilter = discIdCopy;
                if (_lastState != null)
                    RebuildView(_lastState);
            };
            _disciplineFilterWrap.AddChild(btn);
        }
    }

    private void RebuildTechTree(ResearchConsoleUiState state)
    {
        _treeCanvas.ClearTree();

        if (string.IsNullOrEmpty(state.ConnectedServerGuid))
            return;

        var supportedSet = state.SupportedDisciplines.ToHashSet(StringComparer.Ordinal);
        if ((_selectedDisciplineFilter == null || !supportedSet.Contains(_selectedDisciplineFilter)) &&
            state.SupportedDisciplines.Count > 0)
        {
            _selectedDisciplineFilter = state.SupportedDisciplines[0];
        }

        if (_selectedDisciplineFilter == null)
            return;

        var unlockedProtos = state.UnlockedTechnologies
            .Select(id => new ProtoId<TechnologyPrototype>(id))
            .ToList();
        var supportedDiscs = state.SupportedDisciplines
            .Select(id => new ProtoId<TechDisciplinePrototype>(id))
            .ToList();
        var unlockedSet = state.UnlockedTechnologies.ToHashSet(StringComparer.Ordinal);

        var treeTechs = _proto.EnumeratePrototypes<TechnologyPrototype>()
            .Where(t => !t.Hidden && string.Equals(t.Discipline.Id, _selectedDisciplineFilter, StringComparison.Ordinal))
            .OrderBy(t => t.TechnologyPrerequisites.Count)
            .ThenBy(t => Loc.GetString(t.Name), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (treeTechs.Count == 0)
            return;

        var techById = treeTechs.ToDictionary(t => t.ID, StringComparer.Ordinal);
        var depthCache = new Dictionary<string, int>(StringComparer.Ordinal);
        int GetDepth(TechnologyPrototype t, HashSet<string> visiting)
        {
            if (depthCache.TryGetValue(t.ID, out var cached))
                return cached;

            if (!visiting.Add(t.ID))
                return 0;

            var maxPrereq = -1;
            foreach (var pId in t.TechnologyPrerequisites)
            {
                if (techById.TryGetValue(pId.Id, out var pTech))
                    maxPrereq = Math.Max(maxPrereq, GetDepth(pTech, visiting));
            }

            visiting.Remove(t.ID);
            var d = maxPrereq + 1;
            depthCache[t.ID] = d;
            return d;
        }

        foreach (var tech in treeTechs)
            GetDepth(tech, new HashSet<string>(StringComparer.Ordinal));

        var nodeRects = new Dictionary<string, (Vector2 Pos, Vector2 Size)>(StringComparer.Ordinal);
        var occupied = new HashSet<(int Col, int Row)>();
        var maxX = 200f;
        var maxY = 160f;

        // Place nodes that specify explicit YAML treePosition first
        foreach (var tech in treeTechs)
        {
            if (tech.TreePosition is not { } explicitPos)
                continue;

            var x = CanvasPad + explicitPos.X * (NodeSize + TierColGap);
            var y = CanvasPad + explicitPos.Y * (NodeSize + NodeRowGap);
            var pos = new Vector2(x, y);
            var size = new Vector2(NodeSize, NodeSize);

            var isAvailable = _research.IsTechnologyAvailable(supportedDiscs, unlockedProtos, tech);
            var nodeCtrl = BuildTreeNodeControl(tech, state.Points, unlockedSet.Contains(tech.ID), isAvailable);
            _treeCanvas.AddNode(nodeCtrl, pos, size);
            nodeRects[tech.ID] = (pos, size);

            occupied.Add(((int) MathF.Round(explicitPos.X), (int) MathF.Round(explicitPos.Y)));
            maxX = Math.Max(maxX, x + NodeSize + CanvasPad);
            maxY = Math.Max(maxY, y + NodeSize + CanvasPad);
        }

        // Auto-place remaining nodes by prerequisite depth column without colliding with explicit positions
        foreach (var tech in treeTechs.OrderBy(t => depthCache[t.ID]).ThenBy(t => Loc.GetString(t.Name), StringComparer.OrdinalIgnoreCase))
        {
            if (tech.TreePosition != null)
                continue;

            var colIdx = depthCache[tech.ID];
            var rowIdx = 0;
            while (occupied.Contains((colIdx, rowIdx)))
                rowIdx++;

            occupied.Add((colIdx, rowIdx));

            var x = CanvasPad + colIdx * (NodeSize + TierColGap);
            var y = CanvasPad + rowIdx * (NodeSize + NodeRowGap);
            var pos = new Vector2(x, y);
            var size = new Vector2(NodeSize, NodeSize);

            var isAvailable = _research.IsTechnologyAvailable(supportedDiscs, unlockedProtos, tech);
            var nodeCtrl = BuildTreeNodeControl(tech, state.Points, unlockedSet.Contains(tech.ID), isAvailable);
            _treeCanvas.AddNode(nodeCtrl, pos, size);
            nodeRects[tech.ID] = (pos, size);

            maxX = Math.Max(maxX, x + NodeSize + CanvasPad);
            maxY = Math.Max(maxY, y + NodeSize + CanvasPad);
        }

        // Connect every node to its prerequisites
        foreach (var tech in treeTechs)
        {
            if (!nodeRects.TryGetValue(tech.ID, out var targetRect))
                continue;

            var targetLeft = new Vector2(targetRect.Pos.X, targetRect.Pos.Y + targetRect.Size.Y * 0.5f);

            foreach (var prereqId in tech.TechnologyPrerequisites)
            {
                if (!nodeRects.TryGetValue(prereqId.Id, out var prereqRect))
                    continue;

                AddConnectorLine(prereqRect, targetRect, targetLeft, unlockedSet.Contains(prereqId.Id),
                    string.Equals(_selectedTechId, tech.ID, StringComparison.Ordinal) ||
                    string.Equals(_selectedTechId, prereqId.Id, StringComparison.Ordinal));
            }
        }

        _treeCanvas.SetCanvasSize(new Vector2(maxX, maxY));
    }

    private void AddConnectorLine(
        (Vector2 Pos, Vector2 Size) prereqRect,
        (Vector2 Pos, Vector2 Size) targetRect,
        Vector2 targetLeft,
        bool isUnlockedPath,
        bool isSelectedLink)
    {
        var prereqRight = new Vector2(prereqRect.Pos.X + prereqRect.Size.X, prereqRect.Pos.Y + prereqRect.Size.Y * 0.5f);
        var midX = (prereqRight.X + targetLeft.X) * 0.5f;

        var lineColor = isSelectedLink
            ? Color.FromHex("#FFD166")
            : isUnlockedPath
                ? Color.FromHex("#3AA675")
                : Color.FromHex("#2E405B");

        var zOrder = isSelectedLink ? 2 : isUnlockedPath ? 1 : 0;

        var pMid = new Vector2(midX, prereqRight.Y);
        var tMid = new Vector2(midX, targetLeft.Y);

        _treeCanvas.AddLine(prereqRight, pMid, lineColor, zOrder);
        _treeCanvas.AddLine(pMid, tMid, lineColor, zOrder);
        _treeCanvas.AddLine(tMid, targetLeft, lineColor, zOrder);
    }

    private Control BuildTreeNodeControl(TechnologyPrototype tech, int serverPoints, bool isUnlocked, bool isChoice)
    {
        var isSelected = string.Equals(_selectedTechId, tech.ID, StringComparison.Ordinal);
        var affordable = isChoice && serverPoints >= tech.Cost;

        var discColor = _proto.TryIndex(tech.Discipline, out var disc)
            ? disc.Color
            : Color.FromHex("#5C85B8");

        var borderColor = isSelected
            ? Color.FromHex("#FFFFFF")
            : isUnlocked
                ? Color.FromHex("#3A8E62")
                : affordable
                    ? discColor
                    : isChoice
                        ? Color.FromHex("#B8862D")
                        : Color.FromHex("#2C3A4E");

        var bgColor = isUnlocked
            ? Color.FromHex("#0F291E")
            : affordable
                ? Color.FromHex("#12263A")
                : isChoice
                    ? Color.FromHex("#211A0F")
                    : Color.FromHex("#0D131E");

        var panel = new ContentPanelContainer
        {
            Name = $"RndTreeNode_{tech.ID}",
            MinSize = new Vector2(NodeSize, NodeSize),
            MaxSize = new Vector2(NodeSize, NodeSize),
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = bgColor,
                BorderColor = borderColor,
                BorderThickness = new Thickness(isSelected ? 2 : 1)
            }
        };

        var techIdCopy = tech.ID;
        var btn = new ContentButton
        {
            Name = $"RndNodeBtn_{techIdCopy}",
            Text = string.Empty,
            Icon = _sprite.Frame0(tech.Icon),
            IconSize = new Vector2(IconDisplaySize, IconDisplaySize),
            IconModulate = isUnlocked || isChoice ? Color.White : new Color(0.65f, 0.7f, 0.78f, 1f),
            ToolTip = $"{Loc.GetString(tech.Name)} ({tech.Cost} pts)",
            Borderless = true,
            Pressed = isSelected,
            HorizontalExpand = true,
            VerticalExpand = true
        };
        btn.Label.Margin = new Thickness(0);
        btn.OnPressed += _ =>
        {
            _selectedTechId = techIdCopy;
            if (_lastState != null)
                RebuildView(_lastState);
        };

        panel.AddChild(btn);
        return panel;
    }

    private void UpdateDetailPanel(ResearchConsoleUiState state)
    {
        if (string.IsNullOrEmpty(state.ConnectedServerGuid))
        {
            _detailIcon.Texture = null;
            _detailTitle.Text = "Not Connected";
            _detailMeta.Text = string.Empty;
            _detailDesc.Text = "Connect to an available R&D Server above to view and unlock technologies.";
            _detailPrereqs.Text = string.Empty;
            _detailUnlockBtn.Visible = false;
            return;
        }

        if (string.IsNullOrEmpty(_selectedTechId) || !_proto.TryIndex<TechnologyPrototype>(_selectedTechId, out var tech))
        {
            _detailIcon.Texture = null;
            _detailTitle.Text = "Select a node in the research tree";
            _detailMeta.Text = string.Empty;
            _detailDesc.Text = "Click any technology icon above to inspect its unlocks and prerequisites.";
            _detailPrereqs.Text = string.Empty;
            _detailUnlockBtn.Visible = false;
            return;
        }

        var unlocked = state.UnlockedTechnologies.Contains(tech.ID);
        var unlockedProtos = state.UnlockedTechnologies.Select(id => new ProtoId<TechnologyPrototype>(id)).ToList();
        var supportedDiscs = state.SupportedDisciplines.Select(id => new ProtoId<TechDisciplinePrototype>(id)).ToList();
        var mainDiscProto = !string.IsNullOrEmpty(state.MainDiscipline)
            ? new ProtoId<TechDisciplinePrototype>(state.MainDiscipline)
            : (ProtoId<TechDisciplinePrototype>?) null;
        var isChoice = _research.IsTechnologyAvailable(supportedDiscs, unlockedProtos, tech, mainDiscipline: mainDiscProto);
        var affordable = isChoice && state.Points >= tech.Cost;

        var hasDisc = _proto.TryIndex(tech.Discipline, out var disc);
        var discName = hasDisc ? Loc.GetString(disc!.Name) : tech.Discipline.Id;

        var statusText = unlocked
            ? "UNLOCKED"
            : isChoice
                ? affordable ? "READY TO UNLOCK" : "INSUFFICIENT POINTS"
                : "LOCKED";

        _detailIcon.Texture = _sprite.Frame0(tech.Icon);
        _detailTitle.Text = Loc.GetString(tech.Name);
        _detailTitle.FontColorOverride = unlocked ? Color.FromHex("#88F0B0") : Color.FromHex("#E6F4FA");
        _detailMeta.Text = $"{discName}  •  {tech.Cost} pts  •  {statusText}";
        _detailMeta.FontColorOverride = unlocked
            ? Color.FromHex("#72E89B")
            : isChoice && affordable
                ? Color.FromHex("#00D4FF")
                : Color.FromHex("#A8C0D8");

        var desc = _research.GetTechnologyDescription(tech, includeTier: false).ToString().Trim();
        _detailDesc.Text = string.IsNullOrWhiteSpace(desc) ? "No recipe unlocks." : desc;

        if (unlocked)
        {
            _detailPrereqs.Text = $"Blueprint File: /research/{tech.ID}.ntrsf";
            _detailPrereqs.FontColorOverride = Color.FromHex("#6AD69A");
        }
        else if (tech.TechnologyPrerequisites.Count > 0)
        {
            var prereqNames = tech.TechnologyPrerequisites
                .Select(id => _proto.TryIndex<TechnologyPrototype>(id, out var p) ? Loc.GetString(p.Name) : id.Id);
            _detailPrereqs.Text = $"Requires: {string.Join(", ", prereqNames)}";
            _detailPrereqs.FontColorOverride = Color.FromHex("#92AFCB");
        }
        else
        {
            _detailPrereqs.Text = string.Empty;
        }

        _detailUnlockBtn.Visible = !unlocked && isChoice;
        _detailUnlockBtn.Name = $"RndUnlockBtn_{tech.ID}";
        _detailUnlockBtn.Text = $"Unlock ({tech.Cost} pts)";
        _detailUnlockBtn.Disabled = !affordable;
    }

    private void RebuildUnlockedTab(ResearchConsoleUiState state)
    {
        _unlockedList.RemoveAllChildren();

        if (string.IsNullOrEmpty(state.ConnectedServerGuid))
        {
            _unlockedList.AddChild(new ContentLabel
            {
                Text = "Connect to an available R&D Server above to view unlocked blueprints.",
                FontColorOverride = Color.FromHex("#B0C4DE")
            });
            return;
        }

        if (state.UnlockedTechnologies.Count == 0)
        {
            _unlockedList.AddChild(new ContentLabel { Text = "No technologies unlocked yet." });
            return;
        }

        foreach (var techId in state.UnlockedTechnologies)
        {
            if (!_proto.TryIndex<TechnologyPrototype>(techId, out var tech))
                continue;

            var rowPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#10221A"),
                    BorderColor = Color.FromHex("#3A8E62"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 8,
                    ContentMarginRightOverride = 8,
                    ContentMarginTopOverride = 6,
                    ContentMarginBottomOverride = 6
                }
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 8
            };
            row.AddChild(new ContentTextureRect
            {
                Texture = _sprite.Frame0(tech.Icon),
                DisplaySize = new Vector2(32, 32),
                VerticalAlignment = VAlignment.Center
            });

            var col = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 2
            };
            col.AddChild(new ContentLabel
            {
                Text = Loc.GetString(tech.Name),
                FontColorOverride = Color.FromHex("#88F0B0")
            });
            col.AddChild(new ContentLabel
            {
                Text = $"/research/{tech.ID}.ntrsf",
                FontColorOverride = Color.FromHex("#72E89B")
            });

            row.AddChild(col);
            rowPanel.AddChild(row);
            _unlockedList.AddChild(rowPanel);
        }
    }

    private sealed class TechTreeCanvas : ContentControl
    {
        private readonly List<(Control Control, Vector2 Pos, Vector2 Size)> _nodes = new();
        private readonly List<(Vector2 Start, Vector2 End, Color Color, int ZOrder)> _lines = new();
        private Vector2 _canvasSize = new(320, 220);

        public void ClearTree()
        {
            RemoveAllChildren();
            _nodes.Clear();
            _lines.Clear();
        }

        public void AddNode(Control control, Vector2 pos, Vector2 size)
        {
            _nodes.Add((control, pos, size));
            AddChild(control);
        }

        public void AddLine(Vector2 start, Vector2 end, Color color, int zOrder = 0)
        {
            _lines.Add((start, end, color, zOrder));
        }

        public void SetCanvasSize(Vector2 size)
        {
            _lines.Sort(static (a, b) => a.ZOrder.CompareTo(b.ZOrder));
            _canvasSize = size;
            InvalidateMeasure();
        }

        protected override Vector2 MeasureOverride(Vector2 availableSize)
        {
            foreach (var (ctrl, _, size) in _nodes)
                ctrl.Measure(size);

            return _canvasSize;
        }

        protected override Vector2 ArrangeOverride(Vector2 finalSize)
        {
            foreach (var (ctrl, pos, size) in _nodes)
                ctrl.Arrange(UIBox2.FromDimensions(pos, size));

            return finalSize;
        }

        protected override void Draw(DrawingHandleScreen handle)
        {
            base.Draw(handle);

            foreach (var (start, end, color, _) in _lines)
            {
                handle.DrawLine(start * UIScale, end * UIScale, color);
            }
        }
    }
}
