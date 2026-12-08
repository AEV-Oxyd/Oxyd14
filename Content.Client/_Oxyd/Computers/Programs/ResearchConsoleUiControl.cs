using System.Linq;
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
/// Reconstructs all technology names, descriptions, tiers, icons, and recipe unlocks
/// locally from IPrototypeManager and ResearchSystem.
/// </summary>
public sealed partial class ResearchConsoleUiControl : ProgramUiControl
{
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
    private readonly ContentLabel _tiersLabel;
    private readonly ContentWrapContainer _serverListWrap;
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _tabCardsBtn;
    private readonly ContentButton _tabAvailableBtn;
    private readonly ContentButton _tabUnlockedBtn;
    private readonly ContentScrollContainer _contentScroll;
    private readonly ContentBoxContainer _cardsList;

    private int _activeTab;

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
        _tiersLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#E0D6FF")
        };
        statsRow.AddChild(_pointsLabel);
        statsRow.AddChild(_disciplineLabel);
        statsRow.AddChild(_tiersLabel);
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
        _tabCardsBtn = new ContentButton { Text = "Research Queue", MinHeight = 26, Pressed = true };
        _tabAvailableBtn = new ContentButton { Text = "Available Tree", MinHeight = 26 };
        _tabUnlockedBtn = new ContentButton { Text = "Unlocked (.ntrsf)", MinHeight = 26 };

        _tabCardsBtn.OnPressed += _ => SetTab(0);
        _tabAvailableBtn.OnPressed += _ => SetTab(1);
        _tabUnlockedBtn.OnPressed += _ => SetTab(2);

        tabRow.AddChild(_tabCardsBtn);
        tabRow.AddChild(_tabAvailableBtn);
        tabRow.AddChild(_tabUnlockedBtn);
        _mainRoot.AddChild(tabRow);

        _contentScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _cardsList = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _contentScroll.AddChild(_cardsList);
        _mainRoot.AddChild(_contentScroll);
        _mainRoot.AddChild(_lockBanner);
        AddChild(_mainRoot);
    }

    private ResearchConsoleUiState? _lastState;

    private void SetTab(int idx)
    {
        _activeTab = idx;
        _tabCardsBtn.Pressed = idx == 0;
        _tabAvailableBtn.Pressed = idx == 1;
        _tabUnlockedBtn.Pressed = idx == 2;

        if (_lastState != null)
            RebuildTechList(_lastState);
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
            _contentScroll.Visible = false;
            _lockBanner.Visible = true;
            _lockBannerLabel.Text = state.StatusMessage;
            return;
        }

        _headerPanel.Visible = true;
        _statusLabel.Visible = true;
        _contentScroll.Visible = true;
        _lockBanner.Visible = false;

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

        var unlockedProtos = state.UnlockedTechnologies
            .Select(id => new ProtoId<TechnologyPrototype>(id))
            .ToList();
        var supportedDiscs = state.SupportedDisciplines
            .Select(id => new ProtoId<TechDisciplinePrototype>(id))
            .ToList();

        var mainDiscProto = !string.IsNullOrEmpty(state.MainDiscipline)
            ? new ProtoId<TechDisciplinePrototype>(state.MainDiscipline)
            : (ProtoId<TechDisciplinePrototype>?) null;

        var tierParts = new List<string>();
        foreach (var discId in supportedDiscs)
        {
            if (!_proto.TryIndex(discId, out var disc))
                continue;
            var tier = _research.GetHighestDisciplineTier(unlockedProtos, disc, mainDiscProto);
            if (tier > 0)
                tierParts.Add($"{Loc.GetString(disc.Name)} T{tier}");
        }
        _tiersLabel.Text = tierParts.Count > 0 ? $"Tiers: {string.Join(" | ", tierParts)}" : string.Empty;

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

        RebuildTechList(state);
    }

    private void RebuildTechList(ResearchConsoleUiState state)
    {
        _cardsList.RemoveAllChildren();

        if (string.IsNullOrEmpty(state.ConnectedServerGuid))
        {
            _cardsList.AddChild(new ContentLabel
            {
                Text = "Connect to an available R&D Server above to view and unlock technologies.",
                FontColorOverride = Color.FromHex("#B0C4DE")
            });
            return;
        }

        var unlockedProtos = state.UnlockedTechnologies
            .Select(id => new ProtoId<TechnologyPrototype>(id))
            .ToList();
        var supportedDiscs = state.SupportedDisciplines
            .Select(id => new ProtoId<TechDisciplinePrototype>(id))
            .ToList();

        if (_activeTab == 0)
        {
            if (state.CurrentTechnologyCards.Count == 0)
            {
                _cardsList.AddChild(new ContentLabel { Text = "No research cards currently available." });
                return;
            }

            foreach (var techId in state.CurrentTechnologyCards)
            {
                if (_proto.TryIndex<TechnologyPrototype>(techId, out var tech))
                    _cardsList.AddChild(BuildTechCard(tech, state.Points, canUnlock: true, unlocked: false));
            }
        }
        else if (_activeTab == 1)
        {
            var mainDiscProto = !string.IsNullOrEmpty(state.MainDiscipline)
                ? new ProtoId<TechDisciplinePrototype>(state.MainDiscipline)
                : (ProtoId<TechDisciplinePrototype>?) null;
            var available = _research.GetAvailableTechnologies(supportedDiscs, unlockedProtos, mainDiscProto)
                .OrderBy(t => t.Tier)
                .ThenBy(t => Loc.GetString(t.Name), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (available.Count == 0)
            {
                _cardsList.AddChild(new ContentLabel { Text = "All available technologies have been researched." });
                return;
            }

            foreach (var tech in available)
            {
                _cardsList.AddChild(BuildTechCard(tech, state.Points, canUnlock: state.CurrentTechnologyCards.Contains(tech.ID), unlocked: false));
            }
        }
        else
        {
            if (state.UnlockedTechnologies.Count == 0)
            {
                _cardsList.AddChild(new ContentLabel { Text = "No technologies unlocked yet." });
                return;
            }

            foreach (var techId in state.UnlockedTechnologies)
            {
                if (_proto.TryIndex<TechnologyPrototype>(techId, out var tech))
                    _cardsList.AddChild(BuildTechCard(tech, state.Points, canUnlock: false, unlocked: true));
            }
        }
    }

    private Control BuildTechCard(TechnologyPrototype tech, int serverPoints, bool canUnlock, bool unlocked)
    {
        var panel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = unlocked ? Color.FromHex("#10221A") : Color.FromHex("#0F1622"),
                BorderColor = unlocked ? Color.FromHex("#3A8E62") : Color.FromHex("#3D4E70"),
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

        var iconRect = new TextureRect
        {
            Texture = _sprite.Frame0(tech.Icon),
            TextureScale = new System.Numerics.Vector2(1.5f, 1.5f),
            VerticalAlignment = VAlignment.Center,
            MinSize = new System.Numerics.Vector2(36, 36)
        };
        row.AddChild(iconRect);

        var infoCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2
        };

        var discName = _proto.TryIndex(tech.Discipline, out var disc)
            ? Loc.GetString(disc.Name)
            : tech.Discipline.Id;

        infoCol.AddChild(new ContentLabel
        {
            Text = $"{Loc.GetString(tech.Name)}  [{discName} • Tier {tech.Tier}]",
            FontColorOverride = unlocked ? Color.FromHex("#88F0B0") : Color.FromHex("#E6F2FA")
        });

        var desc = _research.GetTechnologyDescription(tech, includeTier: false).ToString().Trim();
        if (!string.IsNullOrWhiteSpace(desc))
        {
            infoCol.AddChild(new ContentLabel
            {
                Text = desc,
                FontColorOverride = Color.FromHex("#A8C0D8"),
                WordWrap = true
            });
        }

        if (unlocked)
        {
            infoCol.AddChild(new ContentLabel
            {
                Text = $"Server Blueprint File: /research/{tech.ID}.ntrsf",
                FontColorOverride = Color.FromHex("#72E89B")
            });
        }

        row.AddChild(infoCol);

        if (!unlocked && canUnlock)
        {
            var techIdCopy = tech.ID;
            var unlockBtn = new ContentButton
            {
                Name = $"RndUnlockBtn_{techIdCopy}",
                Text = $"Unlock ({tech.Cost} pts)",
                Disabled = serverPoints < tech.Cost,
                VerticalAlignment = VAlignment.Center,
                MinWidth = 130,
                MinHeight = 30
            };
            unlockBtn.OnPressed += _ => SendProgramMessage(new ResearchConsoleActionMessage(ResearchConsoleAction.UnlockTechnology, techIdCopy));
            row.AddChild(unlockBtn);
        }

        panel.AddChild(row);
        return panel;
    }
}
