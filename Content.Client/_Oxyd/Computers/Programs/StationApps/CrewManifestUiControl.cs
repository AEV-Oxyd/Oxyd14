using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.CrewManifest;
using Content.Shared.Roles;
using Content.Shared.StatusIcon;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Crew Manifest viewer UI (<c>/records/crew_manifest.db</c>).
/// </summary>
public sealed partial class CrewManifestUiControl : ProgramUiControl
{
    [Dependency] private IEntityManager _entMan = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    private readonly SpriteSystem _sprite;

    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentLineEdit _searchInput;
    private readonly ContentBoxContainer _listing;
    private CrewManifestUiState? _lastState;

    public CrewManifestUiControl()
    {
        IoCManager.InjectDependencies(this);
        _sprite = _entMan.System<SpriteSystem>();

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
            SeparationOverride = 6
        };
        _headerLabel = new ContentLabel
        {
            Name = "CrewManifestHeaderLabel",
            Text = "CREW MANIFEST",
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#66EEFF")
        };
        _searchInput = new ContentLineEdit
        {
            Name = "CrewManifestSearchInput",
            PlaceHolder = "Filter name or job...",
            MinWidth = 148f,
            MinHeight = 24f,
            VerticalAlignment = VAlignment.Center
        };
        _searchInput.OnTextChanged += _ => RebuildManifestList();
        var refBtn = new ContentButton
        {
            Name = "CrewManifestSyncButton",
            Text = "Sync Net",
            MinWidth = 72,
            MinHeight = 24f
        };
        refBtn.OnPressed += _ => SendProgramMessage(new CrewManifestRefreshMessage());
        topRow.AddChild(_headerLabel);
        topRow.AddChild(_searchInput);
        topRow.AddChild(refBtn);
        root.AddChild(topRow);

        _statusLabel = new ContentLabel
        {
            Name = "CrewManifestStatusLabel",
            Text = string.Empty,
            HorizontalExpand = true,
            WordWrap = false,
            ClipText = true,
            FontColorOverride = Color.FromHex("#88AAB8")
        };
        root.AddChild(_statusLabel);

        var scroll = new ContentScrollContainer
        {
            Name = "CrewManifestScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            AlwaysShowBackground = true
        };
        _listing = new ContentBoxContainer
        {
            Name = "CrewManifestListing",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Margin = new Thickness(4)
        };
        scroll.AddChild(_listing);
        root.AddChild(scroll);

        AddChild(root);
    }

    private Texture ResolveJobIconTexture(CrewManifestEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.JobIcon) &&
            !string.Equals(entry.JobIcon, "JobIconUnknown", StringComparison.OrdinalIgnoreCase) &&
            _proto.TryIndex<JobIconPrototype>(entry.JobIcon, out var iconProto))
        {
            return _sprite.Frame0(iconProto.Icon);
        }

        if (!string.IsNullOrWhiteSpace(entry.JobPrototype) &&
            _proto.TryIndex<JobPrototype>(entry.JobPrototype, out var jobProto) &&
            _proto.TryIndex<JobIconPrototype>(jobProto.Icon, out var fromJobProto))
        {
            return _sprite.Frame0(fromJobProto.Icon);
        }

        if (!string.IsNullOrWhiteSpace(entry.JobTitle))
        {
            foreach (var job in _proto.EnumeratePrototypes<JobPrototype>())
            {
                if ((string.Equals(job.LocalizedName, entry.JobTitle, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(job.ID, entry.JobTitle, StringComparison.OrdinalIgnoreCase)) &&
                    _proto.TryIndex<JobIconPrototype>(job.Icon, out var byTitleIcon))
                {
                    return _sprite.Frame0(byTitleIcon.Icon);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.JobIcon) &&
            _proto.TryIndex<JobIconPrototype>(entry.JobIcon, out var unknownProto))
        {
            return _sprite.Frame0(unknownProto.Icon);
        }

        if (_proto.TryIndex<JobIconPrototype>("JobIconNoId", out var fallbackProto))
            return _sprite.Frame0(fallbackProto.Icon);

        return _sprite.Frame0(new SpriteSpecifier.Rsi(new ResPath("Interface/Misc/job_icons.rsi"), "NoId"));
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not CrewManifestUiState state)
            return;

        _lastState = state;
        var total = state.Entries?.Entries?.Length ?? 0;
        _headerLabel.Text = $"{state.StationName} — CREW MANIFEST ({total})";
        var tsText = state.FileTimestamp is { } ts ? $" [{ts:hh\\:mm\\:ss}]" : string.Empty;
        _statusLabel.Text = $"{state.StatusMessage}{tsText}";
        _statusLabel.FontColorOverride = state.IsOnlineSync ? Color.FromHex("#77D4B0") : Color.FromHex("#FFD166");

        RebuildManifestList();
    }

    private void RebuildManifestList()
    {
        _listing.RemoveAllChildren();
        var entries = _lastState?.Entries?.Entries;
        if (entries == null || entries.Length == 0)
        {
            _listing.AddChild(new ContentLabel
            {
                Text = "No crew members registered on the station manifest.",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#8899AA"),
                Margin = new Thickness(4)
            });
            return;
        }

        var query = (_searchInput.Text ?? string.Empty).Trim();
        var shown = 0;

        foreach (var entry in entries)
        {
            var jobTitle = string.IsNullOrWhiteSpace(entry.JobTitle) ? "Crew" : entry.JobTitle;
            if (!string.IsNullOrEmpty(query) &&
                !entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !jobTitle.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            shown++;
            var card = new ContentPanelContainer
            {
                Name = "CrewManifestEntryCard",
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#0F1B28"),
                    BorderColor = Color.FromHex("#1E4660"),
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

            var iconFrame = new ContentPanelContainer
            {
                MinSize = new Vector2(26, 26),
                MaxSize = new Vector2(26, 26),
                VerticalAlignment = VAlignment.Center,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#09111A"),
                    BorderColor = Color.FromHex("#244E68"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 2,
                    ContentMarginRightOverride = 2,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            iconFrame.AddChild(new ContentTextureRect
            {
                Name = "CrewManifestJobIcon",
                Texture = ResolveJobIconTexture(entry),
                DisplaySize = new Vector2(20, 20),
                MinSize = new Vector2(20, 20),
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center
            });
            row.AddChild(iconFrame);

            row.AddChild(new ContentLabel
            {
                Name = "CrewManifestNameLabel",
                Text = entry.Name,
                HorizontalExpand = true,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#EAF8FF")
            });

            var jobBadge = new ContentPanelContainer
            {
                VerticalAlignment = VAlignment.Center,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#132A3C"),
                    BorderColor = Color.FromHex("#2B6280"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 8,
                    ContentMarginRightOverride = 8,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            jobBadge.AddChild(new ContentLabel
            {
                Name = "CrewManifestJobLabel",
                Text = jobTitle,
                WordWrap = false,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#88E6FF")
            });
            row.AddChild(jobBadge);

            card.AddChild(row);
            _listing.AddChild(card);
        }

        if (shown == 0)
        {
            _listing.AddChild(new ContentLabel
            {
                Text = "No crew entries match your filter.",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#8899AA"),
                Margin = new Thickness(4)
            });
        }
    }
}
