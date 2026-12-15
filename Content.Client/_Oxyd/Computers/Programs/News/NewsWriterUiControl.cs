using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// NTOS News Writer UI (<c>/bin/news_writer.nte</c>) for composing, publishing,
/// and managing station news articles hosted on the networked News Feed Service.
/// </summary>
public sealed class NewsWriterUiControl : ProgramUiControl
{
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentLineEdit _titleInput;
    private readonly ContentTextEdit _bodyInput;
    private readonly ContentButton _publishBtn;
    private readonly ContentButton _saveDraftBtn;
    private readonly ContentButton _clearDraftBtn;
    private readonly ContentButton _syncBtn;
    private readonly ContentBoxContainer _articlesContainer;

    private string? _lastSyncedDraftTitle;
    private string? _lastSyncedDraftContent;

    public NewsWriterUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6
        };

        // Top bar
        var topBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _headerLabel = new ContentLabel
        {
            Text = "STATION NEWS WRITER",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#FFE066")
        };
        _syncBtn = new ContentButton { Name = "NewsWriterSyncBtn", Text = "Sync Net", MinWidth = 76 };
        _syncBtn.OnPressed += _ => SendProgramMessage(new NewsWriterActionMessage(NewsWriterUiAction.SyncNetwork));
        topBar.AddChild(_headerLabel);
        topBar.AddChild(_syncBtn);
        root.AddChild(topBar);

        _statusLabel = new ContentLabel
        {
            Text = "Connecting to News Feed Service...",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88AAAA")
        };
        root.AddChild(_statusLabel);

        // Compose panel
        var composePanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1722"),
                BorderColor = Color.FromHex("#244257"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        var composeBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        composeBox.AddChild(new ContentLabel
        {
            Text = "COMPOSE ARTICLE",
            FontColorOverride = Color.FromHex("#00D4FF")
        });

        _titleInput = new ContentLineEdit
        {
            Name = "NewsWriterTitleInput",
            PlaceHolder = "Headline title (max 64 chars)...",
            HorizontalExpand = true
        };
        composeBox.AddChild(_titleInput);

        _bodyInput = new ContentTextEdit
        {
            Name = "NewsWriterBodyInput",
            HorizontalExpand = true,
            MinHeight = 120,
            MaxHeight = 180
        };
        composeBox.AddChild(_bodyInput);

        var actionsRow = new ContentWrapContainer
        {
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };

        _publishBtn = new ContentButton
        {
            Name = "NewsWriterPublishBtn",
            Text = "Publish Article",
            MinWidth = 120
        };
        _publishBtn.OnPressed += _ =>
        {
            var title = _titleInput.Text;
            var body = Rope.Collapse(_bodyInput.TextRope);
            SendProgramMessage(new NewsWriterActionMessage(NewsWriterUiAction.Publish, title, body));
        };

        _saveDraftBtn = new ContentButton
        {
            Name = "NewsWriterSaveDraftBtn",
            Text = "Save Draft",
            MinWidth = 90
        };
        _saveDraftBtn.OnPressed += _ =>
        {
            var title = _titleInput.Text;
            var body = Rope.Collapse(_bodyInput.TextRope);
            SendProgramMessage(new NewsWriterActionMessage(NewsWriterUiAction.SaveDraft, title, body));
        };

        _clearDraftBtn = new ContentButton
        {
            Name = "NewsWriterClearDraftBtn",
            Text = "Clear",
            MinWidth = 65
        };
        _clearDraftBtn.OnPressed += _ =>
        {
            _titleInput.Text = string.Empty;
            _bodyInput.TextRope = Rope.Leaf.Empty;
            SendProgramMessage(new NewsWriterActionMessage(NewsWriterUiAction.ClearDraft));
        };

        actionsRow.AddChild(_publishBtn);
        actionsRow.AddChild(_saveDraftBtn);
        actionsRow.AddChild(_clearDraftBtn);
        composeBox.AddChild(actionsRow);

        composePanel.AddChild(composeBox);
        root.AddChild(composePanel);

        // Published articles list
        root.AddChild(new ContentLabel
        {
            Text = "PUBLISHED ARTICLES",
            FontColorOverride = Color.FromHex("#FFE066")
        });

        var scroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _articlesContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        scroll.AddChild(_articlesContainer);
        root.AddChild(scroll);

        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not NewsWriterUiState state)
            return;

        var serverLabel = string.IsNullOrWhiteSpace(state.ServerName)
            ? (state.IsOnline ? "News Server" : "OFFLINE")
            : state.ServerName;
        var accessText = state.CanModify ? "AUTH OK" : "READ-ONLY (Swipe Service/Command ID)";
        var tsText = state.FileTimestamp is { } ts ? $" [File: {ts:hh\\:mm\\:ss}]" : string.Empty;

        _headerLabel.Text = $"NEWS WRITER — {serverLabel} ({state.Articles.Count} article(s))";
        _statusLabel.Text = $"{accessText}{tsText} | {state.StatusMessage}";
        _statusLabel.FontColorOverride = state.IsOnline && state.CanModify
            ? Color.FromHex("#88FFAA")
            : Color.FromHex("#FFCC66");

        _publishBtn.Disabled = !state.PublishEnabled;

        if (_lastSyncedDraftTitle != state.DraftTitle && !_titleInput.HasKeyboardFocus())
        {
            _titleInput.Text = state.DraftTitle;
            _lastSyncedDraftTitle = state.DraftTitle;
        }

        if (_lastSyncedDraftContent != state.DraftContent && !_bodyInput.HasKeyboardFocus())
        {
            _bodyInput.TextRope = string.IsNullOrEmpty(state.DraftContent)
                ? Rope.Leaf.Empty
                : new Rope.Leaf(state.DraftContent);
            _lastSyncedDraftContent = state.DraftContent;
        }

        _articlesContainer.RemoveAllChildren();
        if (state.Articles.Count == 0)
        {
            _articlesContainer.AddChild(new ContentLabel
            {
                Text = "No news articles published on the server yet.",
                FontColorOverride = Color.FromHex("#7799AA")
            });
            return;
        }

        for (var i = state.Articles.Count - 1; i >= 0; i--)
        {
            var index = i;
            var article = state.Articles[i];

            var card = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#101D2A"),
                    BorderColor = Color.FromHex("#1E384D"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 8,
                    ContentMarginRightOverride = 8,
                    ContentMarginTopOverride = 5,
                    ContentMarginBottomOverride = 5
                }
            };

            var cardBox = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 2
            };

            var titleRow = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };

            titleRow.AddChild(new ContentLabel
            {
                Text = $"#{i + 1} {article.Title}",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#FFE066")
            });

            if (state.CanModify && state.IsOnline)
            {
                var delBtn = new ContentButton { Text = "Delete", MinWidth = 60 };
                delBtn.OnPressed += _ => SendProgramMessage(new NewsWriterActionMessage(
                    NewsWriterUiAction.DeleteArticle,
                    articleIndex: index));
                titleRow.AddChild(delBtn);
            }

            cardBox.AddChild(titleRow);
            cardBox.AddChild(new ContentLabel
            {
                Text = $"By {article.Author ?? "Anonymous"} | {article.ShareTime:hh\\:mm\\:ss}",
                FontColorOverride = Color.FromHex("#77AABB")
            });

            var cleanBody = FormattedMessage.RemoveMarkupPermissive(article.Content);
            var preview = cleanBody.Length > 180 ? $"{cleanBody[..180]}..." : cleanBody;
            cardBox.AddChild(new ContentLabel
            {
                Text = preview,
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#D8EEF5")
            });

            card.AddChild(cardBox);
            _articlesContainer.AddChild(card);
        }
    }
}
