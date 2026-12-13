using System.Globalization;
using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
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
/// Station Personnel Records Manager UI (<c>/bin/station_records.nte</c>).
/// </summary>
public sealed class StationRecordsUiControl : ProgramUiControl
{
    private readonly IPrototypeManager _proto;
    private readonly SpriteSystem _sprite;
    private readonly ContentBoxContainer _mainRoot;
    private readonly ContentPanelContainer _lockBanner;
    private readonly ContentLabel _lockBannerLabel;
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentLineEdit _searchEdit;
    private readonly ContentBoxContainer _listContainer;

    private readonly RecordSubjectPhotoControl _headshotPhoto;
    private readonly ContentLabel _headshotCaptionLabel;
    private readonly ContentLineEdit _nameEdit;
    private readonly ContentLineEdit _jobEdit;
    private readonly ContentLineEdit _ageEdit;
    private readonly ContentLineEdit _speciesEdit;
    private readonly ContentLineEdit _genderEdit;
    private readonly ContentLineEdit _fingerprintEdit;
    private readonly ContentLineEdit _dnaEdit;
    private readonly ContentLineEdit _crimStatusEdit;
    private readonly ContentButton _saveBtn;
    private readonly ContentButton _newBtn;
    private readonly ContentButton _deleteBtn;

    private StationRecordsUiState? _lastState;
    private string _loadedKey = string.Empty;
    private bool _isCreatingNew;
    private string? _lastToastMessage;

    public RecordSubjectPhotoControl HeadshotControl => _headshotPhoto;

    public StationRecordsUiControl()
    {
        var entMan = IoCManager.Resolve<IEntityManager>();
        _proto = IoCManager.Resolve<IPrototypeManager>();
        _sprite = entMan.System<SpriteSystem>();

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

        _lockBanner = new ContentPanelContainer
        {
            Name = "StationRecordsLockBanner",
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
            Text = "RECORDS LOCKED — Swipe authorized ID card to unlock.",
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
        _headerLabel = new ContentLabel
        {
            Name = "StationRecordsHeaderLabel",
            Text = "STATION PERSONNEL RECORDS",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        };
        var refreshBtn = new ContentButton { Name = "StationRecordsRefreshBtn", Text = "Sync Network", MinWidth = 104 };
        refreshBtn.OnPressed += _ => SendProgramMessage(new StationRecordsActionMessage(StationRecordsAction.Refresh));
        topRow.AddChild(_headerLabel);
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
        _searchEdit = new ContentLineEdit
        {
            Name = "StationRecordsSearchEdit",
            PlaceHolder = "Filter name, job, DNA...",
            HorizontalExpand = true,
            MinHeight = 26f
        };
        _searchEdit.OnTextChanged += _ => RebuildRoster();
        leftPane.AddChild(_searchEdit);

        _newBtn = new ContentButton { Name = "StationRecordsNewBtn", Text = "New Record", HorizontalExpand = true, MinHeight = 26f };
        _newBtn.OnPressed += _ => BeginBlankRecord();
        leftPane.AddChild(_newBtn);

        var rosterScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _listContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        rosterScroll.AddChild(_listContainer);
        leftPane.AddChild(rosterScroll);
        split.AddChild(leftPane);

        var rightPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var rightScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        var form = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        var dossierTopRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 10
        };

        var headshotColumn = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 3,
            HorizontalAlignment = HAlignment.Center
        };
        _headshotPhoto = new RecordSubjectPhotoControl(isHeadshot: true, wearPrisonAttire: false)
        {
            Name = "StationRecordsHeadshotPhoto"
        };
        _headshotCaptionLabel = new ContentLabel
        {
            Name = "StationRecordsHeadshotCaption",
            Text = "ID HEADSHOT",
            FontColorOverride = Color.FromHex("#66B8DD"),
            HorizontalAlignment = HAlignment.Center
        };
        headshotColumn.AddChild(_headshotPhoto);
        headshotColumn.AddChild(_headshotCaptionLabel);
        dossierTopRow.AddChild(headshotColumn);

        var primaryFieldsCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        ContentLineEdit MakeFieldIn(ContentBoxContainer targetBox, string label, string ctrlName, string placeholder)
        {
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };
            row.AddChild(new ContentLabel
            {
                Text = label,
                MinWidth = 88f,
                WordWrap = false,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#88B8CC")
            });
            var edit = new ContentLineEdit
            {
                Name = ctrlName,
                PlaceHolder = placeholder,
                HorizontalExpand = true,
                MinHeight = 25f
            };
            row.AddChild(edit);
            targetBox.AddChild(row);
            return edit;
        }

        _nameEdit = MakeFieldIn(primaryFieldsCol, "Name:", "StationRecordsNameEdit", "Crewmember full name");
        _jobEdit = MakeFieldIn(primaryFieldsCol, "Job Title:", "StationRecordsJobEdit", "Job title");
        _ageEdit = MakeFieldIn(primaryFieldsCol, "Age:", "StationRecordsAgeEdit", "25");

        dossierTopRow.AddChild(primaryFieldsCol);
        form.AddChild(dossierTopRow);

        _speciesEdit = MakeFieldIn(form, "Species:", "StationRecordsSpeciesEdit", "Human");
        _genderEdit = MakeFieldIn(form, "Gender:", "StationRecordsGenderEdit", "Epicene");
        _fingerprintEdit = MakeFieldIn(form, "Fingerprint:", "StationRecordsFingerprintEdit", "Fingerprint hash");
        _dnaEdit = MakeFieldIn(form, "DNA:", "StationRecordsDnaEdit", "DNA hash");

        _crimStatusEdit = MakeFieldIn(form, "Security Status:", "StationRecordsSecurityStatusEdit", "None");
        _crimStatusEdit.Editable = false;

        var btnRow = new ContentWrapContainer { HorizontalSeparation = 6, VerticalSeparation = 4 };
        _saveBtn = new ContentButton { Name = "StationRecordsSaveBtn", Text = "Save Changes", MinWidth = 104 };
        _saveBtn.OnPressed += _ =>
        {
            var action = _isCreatingNew ? StationRecordsAction.CreateEntry : StationRecordsAction.SaveEntry;
            _isCreatingNew = false;
            SendEdit(action);
        };

        _deleteBtn = new ContentButton { Name = "StationRecordsDeleteBtn", Text = "Delete", MinWidth = 70 };
        _deleteBtn.OnPressed += _ =>
        {
            if (!string.IsNullOrEmpty(_loadedKey))
                SendProgramMessage(new StationRecordsActionMessage(StationRecordsAction.DeleteEntry, key: _loadedKey));
        };

        btnRow.AddChild(_saveBtn);
        btnRow.AddChild(_deleteBtn);
        form.AddChild(btnRow);

        rightScroll.AddChild(form);
        rightPanel.AddChild(rightScroll);
        split.AddChild(rightPanel);
        root.AddChild(split);

        AddChild(root);
        AddChild(_lockBanner);
    }

    private void BeginBlankRecord()
    {
        _isCreatingNew = true;
        _loadedKey = string.Empty;
        _nameEdit.Text = string.Empty;
        _jobEdit.Text = string.Empty;
        _ageEdit.Text = string.Empty;
        _speciesEdit.Text = string.Empty;
        _genderEdit.Text = string.Empty;
        _fingerprintEdit.Text = string.Empty;
        _dnaEdit.Text = string.Empty;
        _crimStatusEdit.Text = "New Blank Record";
        _saveBtn.Text = "Create Record";
        _deleteBtn.Disabled = true;
        _headshotPhoto.ClearPreview();
    }

    private void SendEdit(StationRecordsAction action)
    {
        var age = int.TryParse(_ageEdit.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 25;

        SendProgramMessage(new StationRecordsActionMessage(
            action,
            key: action == StationRecordsAction.CreateEntry ? string.Empty : _loadedKey,
            name: _nameEdit.Text,
            jobTitle: _jobEdit.Text,
            age: age,
            species: _speciesEdit.Text,
            gender: _genderEdit.Text,
            fingerprint: _fingerprintEdit.Text,
            dna: _dnaEdit.Text));
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not StationRecordsUiState state)
            return;

        _lastState = state;
        if (state.IsLocked)
        {
            _mainRoot.Visible = false;
            _lockBanner.Visible = true;
            _lockBannerLabel.Text = string.IsNullOrWhiteSpace(state.StatusMessage)
                ? "RECORDS LOCKED — Swipe authorized ID card to unlock."
                : state.StatusMessage;
            _saveBtn.Disabled = true;
            _newBtn.Disabled = true;
            _deleteBtn.Disabled = true;
            _listContainer.RemoveAllChildren();
            _headshotPhoto.ClearPreview();
            return;
        }

        _mainRoot.Visible = true;
        _lockBanner.Visible = false;

        var tsText = state.CacheTimestamp.HasValue
            ? $" ({TimeSpan.FromSeconds(Math.Truncate(state.CacheTimestamp.Value.TotalSeconds)):hh\\:mm\\:ss})"
            : string.Empty;
        _headerLabel.Text = $"{state.StationName} — PERSONNEL RECORDS ({state.Entries.Count})";
        _statusLabel.Visible = false;

        var toastText = $"{state.StatusMessage}{tsText}".Trim();
        if (!string.IsNullOrEmpty(toastText) && !string.Equals(_lastToastMessage, toastText, StringComparison.Ordinal))
        {
            _lastToastMessage = toastText;
            ShowOsToast(
                toastText,
                state.Online ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning);
        }

        _saveBtn.Disabled = !state.CanEdit;
        _newBtn.Disabled = !state.CanEdit;
        _deleteBtn.Disabled = !state.CanEdit || _isCreatingNew;

        RebuildRoster();

        if (_isCreatingNew)
            return;

        _saveBtn.Text = "Save Changes";
        var selected = state.Entries.FirstOrDefault(e => e.Key == state.SelectedKey) ?? state.Entries.FirstOrDefault();
        if (selected != null)
        {
            _loadedKey = selected.Key;
            _nameEdit.Text = selected.Name;
            _jobEdit.Text = selected.JobTitle;
            _ageEdit.Text = selected.Age.ToString(CultureInfo.InvariantCulture);
            _speciesEdit.Text = selected.Species;
            _genderEdit.Text = selected.Gender;
            _fingerprintEdit.Text = selected.Fingerprint;
            _dnaEdit.Text = selected.Dna;
            _crimStatusEdit.Text = selected.CriminalStatus;
            _headshotPhoto.SetSubject(
                selected.Key,
                selected.PhotoName,
                selected.Species,
                selected.Gender,
                selected.Age,
                selected.JobPrototype,
                selected.CharacterProfile);
        }
        else
        {
            _loadedKey = string.Empty;
            _crimStatusEdit.Text = "--";
            _headshotPhoto.ClearPreview();
        }
    }

    private void RebuildRoster()
    {
        _listContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        var q = (_searchEdit.Text ?? string.Empty).Trim();
        var shown = 0;
        foreach (var e in _lastState.Entries)
        {
            if (!string.IsNullOrEmpty(q) &&
                !e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !e.JobTitle.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !e.Fingerprint.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !e.Dna.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            shown++;
            var key = e.Key;
            var btn = new ContentButton
            {
                Text = e.Name,
                ToolTip = string.IsNullOrWhiteSpace(e.JobTitle) ? e.Name : e.JobTitle,
                Icon = ResolveJobIconTexture(e),
                IconSize = new Vector2(16, 16),
                IconModulate = Color.White,
                HorizontalExpand = true,
                Pressed = e.Key == _lastState.SelectedKey
            };
            btn.Label.TextAlignment = HAlignment.Left;
            btn.Label.ClipText = true;
            btn.OnPressed += _ =>
            {
                _isCreatingNew = false;
                SendProgramMessage(new StationRecordsActionMessage(StationRecordsAction.Select, key: key));
            };
            _listContainer.AddChild(btn);
        }

        if (shown == 0)
        {
            _listContainer.AddChild(new ContentLabel
            {
                Text = "No matching personnel records.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
    }

    private Texture ResolveJobIconTexture(StationRecordEntryDto entry)
    {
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
                if (string.Equals(job.LocalizedName, entry.JobTitle, StringComparison.OrdinalIgnoreCase) &&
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
}
