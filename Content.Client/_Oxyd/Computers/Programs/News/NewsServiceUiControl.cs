using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Dedicated UI for <c>NewsServiceProgram</c> (<c>/bin/news_service.nte</c>)
/// running on <c>StationNewsServer</c>.
/// </summary>
public sealed class NewsServiceUiControl : ProgramUiControl
{
    private readonly ContentLabel _titleLabel;
    private readonly ContentLabel _metricsLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentButton _toggleBtn;
    private readonly ContentButton _clearAllBtn;
    private readonly ContentBoxContainer _articlesContainer;

    public NewsServiceUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(8),
            SeparationOverride = 6
        };

        var header = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _titleLabel = new ContentLabel
        {
            Text = "NEWS FEED SERVICE",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#FFE066")
        };

        var refreshBtn = new ContentButton { Text = "Refresh", MinWidth = 72 };
        refreshBtn.OnPressed += _ => SendProgramMessage(new NewsServiceActionMessage(NewsServiceAction.Refresh));

        header.AddChild(_titleLabel);
        header.AddChild(refreshBtn);
        root.AddChild(header);

        var controlsCard = new ContentPanelContainer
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

        var controlsBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _metricsLabel = new ContentLabel
        {
            Text = "Status: Loading...",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#A8D8EE")
        };
        controlsBox.AddChild(_metricsLabel);

        var btnRow = new ContentWrapContainer { HorizontalSeparation = 6, VerticalSeparation = 4 };
        _toggleBtn = new ContentButton { Name = "NewsServiceToggleBtn", Text = "Toggle Service", MinWidth = 140 };
        _toggleBtn.OnPressed += _ => SendProgramMessage(new NewsServiceActionMessage(NewsServiceAction.ToggleEnabled));

        _clearAllBtn = new ContentButton { Name = "NewsServiceClearAllBtn", Text = "Clear All Articles", MinWidth = 130 };
        _clearAllBtn.OnPressed += _ => SendProgramMessage(new NewsServiceActionMessage(NewsServiceAction.ClearAllArticles));

        btnRow.AddChild(_toggleBtn);
        btnRow.AddChild(_clearAllBtn);
        controlsBox.AddChild(btnRow);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88AAAA")
        };
        controlsBox.AddChild(_statusLabel);

        controlsCard.AddChild(controlsBox);
        root.AddChild(controlsCard);

        root.AddChild(new ContentLabel
        {
            Text = "HOSTED DATABASE (/news/articles.db)",
            FontColorOverride = Color.FromHex("#00D4FF")
        });

        var scroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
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
        if (raw is not NewsServiceUiState state)
            return;

        var tsText = state.FileTimestamp is { } ts ? $" | Updated {ts:hh\\:mm\\:ss}" : string.Empty;
        _titleLabel.Text = state.ServiceEnabled
            ? "NEWS FEED SERVICE [ONLINE]"
            : "NEWS FEED SERVICE [OFFLINE]";
        _titleLabel.FontColorOverride = state.ServiceEnabled
            ? Color.FromHex("#66FF99")
            : Color.FromHex("#FF8866");

        _metricsLabel.Text = state.Supported
            ? $"Hosted Articles: {state.Articles.Count} | Active Subscribers: {state.SubscriberCount}{tsText}"
            : "Unsupported host — install on a Data Server to advertise NewsService.";

        _toggleBtn.Disabled = !state.Supported;
        _toggleBtn.Text = state.ServiceEnabled ? "Service: ON" : "Service: OFF";
        _toggleBtn.ModulateSelfOverride = state.ServiceEnabled
            ? Color.FromHex("#55EE88")
            : Color.FromHex("#FF5555");
        _clearAllBtn.Disabled = !state.Supported || state.Articles.Count == 0;
        _statusLabel.Text = state.StatusMessage;

        _articlesContainer.RemoveAllChildren();
        if (state.Articles.Count == 0)
        {
            _articlesContainer.AddChild(new ContentLabel
            {
                Text = "No articles currently stored in /news/articles.db.",
                FontColorOverride = Color.FromHex("#7799AA")
            });
            return;
        }

        for (var i = state.Articles.Count - 1; i >= 0; i--)
        {
            var index = i;
            var article = state.Articles[i];

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };

            var summary = FormattedMessage.RemoveMarkupPermissive(article.Title);
            row.AddChild(new ContentLabel
            {
                Text = $"#{i + 1} [{article.Author ?? "Anonymous"}] {summary}",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#E0F7FA")
            });

            var delBtn = new ContentButton { Text = "Delete", MinWidth = 60 };
            delBtn.OnPressed += _ => SendProgramMessage(new NewsServiceActionMessage(NewsServiceAction.DeleteArticle, index));
            row.AddChild(delBtn);

            _articlesContainer.AddChild(row);
        }
    }
}
