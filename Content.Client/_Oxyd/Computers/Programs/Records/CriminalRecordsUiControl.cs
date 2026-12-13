using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Roles;
using Content.Shared.Security;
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
/// Security Criminal Records Manager UI (<c>/bin/criminal_records.nte</c>).
/// </summary>
public sealed class CriminalRecordsUiControl : ProgramUiControl
{
    private readonly IPrototypeManager _proto;
    private readonly SpriteSystem _sprite;
    private readonly ContentBoxContainer _mainRoot;
    private readonly ContentPanelContainer _lockBanner;
    private readonly ContentLabel _lockBannerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentDropdown _statusFilterDropdown;
    private readonly ContentLineEdit _searchEdit;
    private readonly ContentBoxContainer _listContainer;

    private readonly RecordSubjectPhotoControl _subjectPhoto;
    private readonly ContentLabel _subjectPhotoCaption;
    private readonly ContentLabel _selectedNameLabel;
    private readonly ContentTextureRect _selectedJobIcon;
    private readonly ContentLabel _selectedJobLabel;
    private readonly ContentLabel _selectedStatusBadge;
    private readonly ContentDropdown _statusDropdown;
    private readonly ContentLineEdit _reasonEdit;
    private readonly ContentButton _applyStatusBtn;
    private readonly ContentButton _openAddCrimeBtn;
    private readonly ContentPanelContainer _addCrimeOverlay;
    private readonly ContentLineEdit _historyNoteEdit;
    private readonly ContentButton _addHistoryBtn;
    private readonly ContentBoxContainer _historyContainer;

    private CriminalRecordsUiState? _lastState;
    private SecurityStatus? _statusFilter;
    private SecurityStatus _pendingStatus = SecurityStatus.None;
    private string _selectedKey = string.Empty;
    private string? _lastToastMessage;

    public RecordSubjectPhotoControl SubjectPhotoControl => _subjectPhoto;

    public CriminalRecordsUiControl()
    {
        _proto = IoCManager.Resolve<IPrototypeManager>();
        _sprite = IoCManager.Resolve<IEntitySystemManager>().GetEntitySystem<SpriteSystem>();
        HorizontalExpand = true;
        VerticalExpand = true;

        _mainRoot = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 5
        };
        var root = _mainRoot;

        var overlayLayer = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        };
        LayoutContainer.SetAnchorPreset(overlayLayer, LayoutContainer.LayoutPreset.Wide);

        _lockBanner = new ContentPanelContainer
        {
            Name = "CriminalRecordsLockBanner",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#120A10"),
                BorderColor = Color.FromHex("#CC3344"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 16,
                ContentMarginRightOverride = 16,
                ContentMarginTopOverride = 16,
                ContentMarginBottomOverride = 16
            }
        };
        _lockBannerLabel = new ContentLabel
        {
            Text = "SECURITY RECORDS LOCKED — Swipe Security ID card to unlock.",
            FontColorOverride = Color.FromHex("#FF8888"),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center
        };
        _lockBanner.AddChild(_lockBannerLabel);

        var topRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        var refreshBtn = new ContentButton { Name = "CriminalRecordsRefreshBtn", Text = "Sync Network", MinWidth = 104 };
        refreshBtn.OnPressed += _ => SendProgramMessage(new CriminalRecordsActionMessage(CriminalRecordsAction.Refresh));
        topRow.AddChild(new Robust.Client.UserInterface.Control { HorizontalExpand = true });
        topRow.AddChild(refreshBtn);
        root.AddChild(topRow);

        _statusLabel = new ContentLabel
        {
            Text = "Connecting to Data Server...",
            FontColorOverride = Color.FromHex("#88CCCC"),
            HorizontalExpand = true
        };
        root.AddChild(_statusLabel);

        var split = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };

        var leftPane = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            MinWidth = 220f,
            VerticalExpand = true,
            SeparationOverride = 4
        };
        _statusFilterDropdown = new ContentDropdown(overlayLayer, minWidth: 120f, minHeight: 26f)
        {
            Name = "CriminalStatusFilterDropdown",
            HorizontalExpand = true
        };
        _statusFilterDropdown.SetOptions(
            new (string Key, string Label)[]
            {
                ("all", "All Statuses"),
                (SecurityStatus.Wanted.ToString(), "Wanted"),
                (SecurityStatus.Suspected.ToString(), "Suspected"),
                (SecurityStatus.Detained.ToString(), "Detained"),
                (SecurityStatus.Paroled.ToString(), "Paroled"),
                (SecurityStatus.Hostile.ToString(), "Hostile"),
                (SecurityStatus.None.ToString(), "None")
            },
            selectedKey: "all");
        _statusFilterDropdown.OnSelected += key =>
        {
            _statusFilter = Enum.TryParse<SecurityStatus>(key, out var parsed)
                ? parsed
                : null;
            RebuildList();
        };
        leftPane.AddChild(_statusFilterDropdown);

        _searchEdit = new ContentLineEdit
        {
            PlaceHolder = "Filter name, job, reason...",
            HorizontalExpand = true,
            MinHeight = 26f
        };
        _searchEdit.OnTextChanged += _ => RebuildList();
        leftPane.AddChild(_searchEdit);

        var listScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _listContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        listScroll.AddChild(_listContainer);
        leftPane.AddChild(listScroll);
        split.AddChild(leftPane);

        var rightPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#14121A"),
                BorderColor = Color.FromHex("#6E2832"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var rightBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var subjectTopRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 10
        };

        var mugshotCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 3,
            HorizontalAlignment = HAlignment.Center
        };
        _subjectPhoto = new RecordSubjectPhotoControl(isHeadshot: false, wearPrisonAttire: true)
        {
            Name = "CriminalRecordsSubjectPhoto"
        };
        _subjectPhotoCaption = new ContentLabel
        {
            Name = "CriminalRecordsSubjectPhotoCaption",
            Text = "SUBJECT PHOTO",
            FontColorOverride = Color.FromHex("#E08899"),
            HorizontalAlignment = HAlignment.Center
        };
        mugshotCol.AddChild(_subjectPhoto);
        mugshotCol.AddChild(_subjectPhotoCaption);
        subjectTopRow.AddChild(mugshotCol);

        var subjectInfoCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _selectedNameLabel = new ContentLabel
        {
            Name = "CriminalSelectedNameLabel",
            Text = "Select a crewmember",
            FontColorOverride = Color.FromHex("#F0F4F8"),
            HorizontalExpand = true
        };
        var jobFieldRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _selectedJobIcon = new ContentTextureRect
        {
            Name = "CriminalSelectedJobIcon",
            DisplaySize = new Vector2(16, 16),
            VerticalAlignment = VAlignment.Center
        };
        _selectedJobLabel = new ContentLabel
        {
            Name = "CriminalSelectedJobLabel",
            Text = "Rank: --",
            FontColorOverride = Color.FromHex("#9AB0C4"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        };
        jobFieldRow.AddChild(_selectedJobIcon);
        jobFieldRow.AddChild(_selectedJobLabel);

        _selectedStatusBadge = new ContentLabel
        {
            Name = "CriminalSelectedStatusLabel",
            Text = "Status: None",
            FontColorOverride = Color.FromHex("#66EEAA"),
            HorizontalExpand = true
        };
        subjectInfoCol.AddChild(_selectedNameLabel);
        subjectInfoCol.AddChild(jobFieldRow);
        subjectInfoCol.AddChild(_selectedStatusBadge);

        var statusRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _statusDropdown = new ContentDropdown(overlayLayer, minWidth: 135f, minHeight: 26f)
        {
            Name = "CriminalStatusDropdown"
        };
        _statusDropdown.SetOptions(
            Enum.GetValues<SecurityStatus>().Select(s => (s.ToString(), s.ToString())),
            selectedKey: SecurityStatus.None.ToString());
        _statusDropdown.OnSelected += key =>
        {
            if (Enum.TryParse<SecurityStatus>(key, out var parsed))
                _pendingStatus = parsed;
        };
        statusRow.AddChild(_statusDropdown);

        _reasonEdit = new ContentLineEdit
        {
            Name = "CriminalReasonEdit",
            PlaceHolder = "Reason...",
            HorizontalExpand = true,
            MinHeight = 26f
        };
        _applyStatusBtn = new ContentButton
        {
            Name = "CriminalApplyStatusBtn",
            Text = "Set Status",
            MinWidth = 88
        };
        _applyStatusBtn.OnPressed += _ =>
        {
            if (!string.IsNullOrEmpty(_selectedKey))
            {
                SendProgramMessage(new CriminalRecordsActionMessage(
                    CriminalRecordsAction.SetStatus,
                    key: _selectedKey,
                    status: _pendingStatus,
                    text: _reasonEdit.Text));
            }
        };
        statusRow.AddChild(_reasonEdit);
        statusRow.AddChild(_applyStatusBtn);
        subjectInfoCol.AddChild(statusRow);

        subjectTopRow.AddChild(subjectInfoCol);
        rightBox.AddChild(subjectTopRow);

        var histHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        histHeaderRow.AddChild(new ContentLabel
        {
            Text = "CRIME HISTORY LOG:",
            FontColorOverride = Color.FromHex("#CC9999"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        });
        _openAddCrimeBtn = new ContentButton
        {
            Name = "CriminalOpenAddCrimeBtn",
            Text = "+ Add Crime",
            MinWidth = 96f,
            VerticalAlignment = VAlignment.Center
        };
        _openAddCrimeBtn.OnPressed += _ =>
        {
            if (!string.IsNullOrEmpty(_selectedKey) && _addCrimeOverlay != null && _historyNoteEdit != null)
            {
                _historyNoteEdit.Text = string.Empty;
                _addCrimeOverlay.Visible = true;
            }
        };
        histHeaderRow.AddChild(_openAddCrimeBtn);
        rightBox.AddChild(histHeaderRow);

        var histScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _historyContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        histScroll.AddChild(_historyContainer);
        rightBox.AddChild(histScroll);

        rightPanel.AddChild(rightBox);
        split.AddChild(rightPanel);
        root.AddChild(split);

        _addCrimeOverlay = new ContentPanelContainer
        {
            Name = "CriminalAddCrimeOverlay",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#070A10CC")
            }
        };
        var overlayCard = new ContentPanelContainer
        {
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MinWidth = 360f,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#141822"),
                BorderColor = Color.FromHex("#CC4455"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 12,
                ContentMarginRightOverride = 12,
                ContentMarginTopOverride = 10,
                ContentMarginBottomOverride = 10
            }
        };
        var overlayCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        overlayCol.AddChild(new ContentLabel
        {
            Text = "LOG NEW CRIME / INCIDENT",
            FontColorOverride = Color.FromHex("#FF8899"),
            HorizontalExpand = true
        });
        _historyNoteEdit = new ContentLineEdit
        {
            Name = "CriminalHistoryNoteEdit",
            PlaceHolder = "Describe crime or incident...",
            HorizontalExpand = true,
            MinHeight = 28f
        };
        overlayCol.AddChild(_historyNoteEdit);
        var overlayBtnRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalAlignment = HAlignment.Right,
            SeparationOverride = 6
        };
        var cancelCrimeBtn = new ContentButton { Name = "CriminalCancelCrimeBtn", Text = "Cancel", MinWidth = 76f };
        cancelCrimeBtn.OnPressed += _ => _addCrimeOverlay.Visible = false;
        _addHistoryBtn = new ContentButton { Name = "CriminalAddHistoryBtn", Text = "Add Crime", MinWidth = 90f };
        _addHistoryBtn.OnPressed += _ =>
        {
            if (!string.IsNullOrEmpty(_selectedKey) && !string.IsNullOrWhiteSpace(_historyNoteEdit.Text))
            {
                var note = _historyNoteEdit.Text!;
                _historyNoteEdit.Text = string.Empty;
                _addCrimeOverlay.Visible = false;
                SendProgramMessage(new CriminalRecordsActionMessage(
                    CriminalRecordsAction.AddHistory,
                    key: _selectedKey,
                    text: note));
            }
        };
        overlayBtnRow.AddChild(cancelCrimeBtn);
        overlayBtnRow.AddChild(_addHistoryBtn);
        overlayCol.AddChild(overlayBtnRow);
        overlayCard.AddChild(overlayCol);
        _addCrimeOverlay.AddChild(overlayCard);

        AddChild(root);
        AddChild(_addCrimeOverlay);
        AddChild(overlayLayer);
        AddChild(_lockBanner);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not CriminalRecordsUiState state)
            return;

        _lastState = state;
        if (state.IsLocked)
        {
            _mainRoot.Visible = false;
            _lockBanner.Visible = true;
            _lockBannerLabel.Text = string.IsNullOrWhiteSpace(state.StatusMessage)
                ? "SECURITY RECORDS LOCKED — Swipe Security ID card to unlock."
                : state.StatusMessage;
            _applyStatusBtn.Disabled = true;
            _openAddCrimeBtn.Disabled = true;
            _addHistoryBtn.Disabled = true;
            _statusDropdown.Disabled = true;
            _addCrimeOverlay.Visible = false;
            _listContainer.RemoveAllChildren();
            _historyContainer.RemoveAllChildren();
            _subjectPhoto.ClearPreview();
            return;
        }

        _mainRoot.Visible = true;
        _lockBanner.Visible = false;

        var tsText = state.CacheTimestamp.HasValue
            ? $" ({TimeSpan.FromSeconds(Math.Truncate(state.CacheTimestamp.Value.TotalSeconds)):hh\\:mm\\:ss})"
            : string.Empty;
        _statusLabel.Visible = false;

        var toastText = $"{state.StatusMessage}{tsText}".Trim();
        if (!string.IsNullOrEmpty(toastText) && !string.Equals(_lastToastMessage, toastText, StringComparison.Ordinal))
        {
            _lastToastMessage = toastText;
            ShowOsToast(
                toastText,
                state.Online ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning);
        }

        _applyStatusBtn.Disabled = !state.CanEdit;
        _openAddCrimeBtn.Disabled = !state.CanEdit;
        _addHistoryBtn.Disabled = !state.CanEdit;
        _statusDropdown.Disabled = !state.CanEdit;

        RebuildList();

        var sel = state.Entries.FirstOrDefault(e => e.Key == state.SelectedKey) ?? state.Entries.FirstOrDefault();
        _historyContainer.RemoveAllChildren();

        if (sel == null)
        {
            _selectedKey = string.Empty;
            _selectedNameLabel.Text = "No criminal records found.";
            _selectedJobIcon.Texture = ResolveJobIconTexture(string.Empty);
            _selectedJobLabel.Text = "Rank: --";
            _selectedStatusBadge.Text = "Status: --";
            _openAddCrimeBtn.Disabled = true;
            _subjectPhoto.ClearPreview();
            return;
        }

        _selectedKey = sel.Key;
        _pendingStatus = sel.Status;
        _statusDropdown.SetSelected(sel.Status.ToString(), notify: false);

        _selectedNameLabel.Text = sel.Name;
        _selectedJobIcon.Texture = ResolveJobIconTexture(sel.JobTitle);
        _selectedJobLabel.Text = string.IsNullOrWhiteSpace(sel.JobTitle) ? "Rank: Unknown" : sel.JobTitle;
        var reasonSuffix = string.IsNullOrWhiteSpace(sel.Reason) ? string.Empty : $" — {sel.Reason}";
        _selectedStatusBadge.Text = $"Status: {sel.Status}{reasonSuffix}";
        _selectedStatusBadge.FontColorOverride = GetStatusColor(sel.Status);
        _reasonEdit.Text = sel.Reason;
        _subjectPhoto.SetSubject(
            sel.Key,
            sel.PhotoName,
            sel.Species,
            sel.Gender,
            sel.Age,
            string.Empty,
            sel.CharacterProfile);

        if (sel.History.Count == 0)
        {
            _historyContainer.AddChild(new ContentLabel
            {
                Text = "Clean record — no incident entries.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        for (var i = 0; i < sel.History.Count; i++)
        {
            var h = sel.History[i];
            var idx = i;
            var rowPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#18131B"),
                    BorderColor = Color.FromHex("#3A2029"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 4,
                    ContentMarginBottomOverride = 4
                }
            };
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };
            row.AddChild(new ContentLabel
            {
                Text = h.Line,
                HorizontalExpand = true,
                MinWidth = 80f,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#E8D8D8")
            });

            var tsBox = new ContentPanelContainer
            {
                MinWidth = 78f,
                SetWidth = 78f,
                VerticalAlignment = VAlignment.Center,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#1A1218"),
                    BorderColor = Color.FromHex("#5A2832"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            tsBox.AddChild(new ContentLabel
            {
                Text = h.TimestampText,
                HorizontalExpand = true,
                TextAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                WordWrap = false,
                FontColorOverride = OxydComputerTheme.TextSecondary
            });
            row.AddChild(tsBox);

            var issuerText = string.IsNullOrWhiteSpace(h.Initiator) ? "--" : h.Initiator;
            var issuerBox = new ContentPanelContainer
            {
                MinWidth = 136f,
                SetWidth = 136f,
                VerticalAlignment = VAlignment.Center,
                ToolTip = issuerText,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#1A1218"),
                    BorderColor = Color.FromHex("#5A2832"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            issuerBox.AddChild(new ContentLabel
            {
                Text = issuerText,
                HorizontalExpand = true,
                TextAlignment = HAlignment.Left,
                VerticalAlignment = VAlignment.Center,
                WordWrap = false,
                ClipText = true,
                FontColorOverride = Color.FromHex("#E0B8C0")
            });
            row.AddChild(issuerBox);

            var delBtn = new ContentButton { Text = "X", MinWidth = 26, VerticalAlignment = VAlignment.Center, Disabled = !state.CanEdit };
            delBtn.OnPressed += _ => SendProgramMessage(new CriminalRecordsActionMessage(
                CriminalRecordsAction.DeleteHistory,
                key: _selectedKey,
                historyIndex: idx));
            row.AddChild(delBtn);
            rowPanel.AddChild(row);
            _historyContainer.AddChild(rowPanel);
        }
    }

    private void RebuildList()
    {
        _listContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        var q = (_searchEdit.Text ?? string.Empty).Trim();
        var shown = 0;
        foreach (var e in _lastState.Entries)
        {
            if (_statusFilter.HasValue && e.Status != _statusFilter.Value)
                continue;

            if (!string.IsNullOrEmpty(q) &&
                !e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !e.JobTitle.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !e.Reason.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            shown++;
            var key = e.Key;
            var tag = e.Status == SecurityStatus.None ? string.Empty : $" [{e.Status.ToString().ToUpperInvariant()}]";
            var btn = new ContentButton
            {
                Text = $"{e.Name}{tag}",
                ToolTip = string.IsNullOrWhiteSpace(e.JobTitle) ? e.Name : $"{e.Name} — {e.JobTitle}",
                Icon = ResolveJobIconTexture(e.JobTitle),
                IconSize = new Vector2(16, 16),
                IconModulate = Color.White,
                HorizontalExpand = true,
                Pressed = e.Key == _lastState.SelectedKey
            };
            btn.Label.TextAlignment = HAlignment.Left;
            btn.Label.ClipText = true;
            btn.OnPressed += _ => SendProgramMessage(new CriminalRecordsActionMessage(CriminalRecordsAction.Select, key: key));
            _listContainer.AddChild(btn);
        }

        if (shown == 0)
        {
            _listContainer.AddChild(new ContentLabel
            {
                Text = "No matching records.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
    }

    private Texture ResolveJobIconTexture(string jobTitle)
    {
        if (!string.IsNullOrWhiteSpace(jobTitle))
        {
            foreach (var job in _proto.EnumeratePrototypes<JobPrototype>())
            {
                if (string.Equals(job.LocalizedName, jobTitle, StringComparison.OrdinalIgnoreCase) &&
                    _proto.TryIndex<JobIconPrototype>(job.Icon, out var byTitleIcon))
                {
                    return _sprite.Frame0(byTitleIcon.Icon);
                }
            }
        }

        if (_proto.TryIndex<JobIconPrototype>("JobIconNoId", out var fallbackProto))
            return _sprite.Frame0(fallbackProto.Icon);

        return _sprite.Frame0(new SpriteSpecifier.Rsi(new ResPath("Interface/Misc/job_icons.rsi"), "NoId"));
    }

    private static Color GetStatusColor(SecurityStatus status) => status switch
    {
        SecurityStatus.Wanted => Color.FromHex("#FF5555"),
        SecurityStatus.Hostile => Color.FromHex("#FF3355"),
        SecurityStatus.Detained => Color.FromHex("#FFAA44"),
        SecurityStatus.Suspected => Color.FromHex("#FFD166"),
        SecurityStatus.Paroled => Color.FromHex("#66CCFF"),
        SecurityStatus.Discharged => Color.FromHex("#88DDAA"),
        SecurityStatus.Eliminated => Color.FromHex("#CC4466"),
        _ => Color.FromHex("#66EEAA")
    };
}
