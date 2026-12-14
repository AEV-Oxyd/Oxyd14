using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Notekeeper text editor UI (<c>.txt</c> files on HDD).
/// </summary>
public sealed class NotekeeperUiControl : ProgramUiControl
{
    private readonly ContentWrapContainer _fileBar;
    private readonly ContentLineEdit _newNameInput;
    private readonly ContentTextEdit _editor;
    private readonly ContentButton _saveBtn;
    private readonly ContentButton _printBtn;
    private readonly ContentButton _delBtn;
    private readonly ContentLabel _statusLabel;
    private string _currentPath = "/notes/shift_notes.txt";
    private string _loadedPath = string.Empty;
    private string _lastServerContent = string.Empty;
    private bool _hasUnsavedEdits;
    private bool _suppressEditorChanged;
    private bool _hasLoadedOnce;
    private bool _awaitingServerSync;

    public NotekeeperUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4),
            SeparationOverride = 4
        };
        _fileBar = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        root.AddChild(_fileBar);

        var toolbarRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _newNameInput = new ContentLineEdit { HorizontalExpand = true, PlaceHolder = "New file name..." };
        void SubmitCreate()
        {
            if (string.IsNullOrWhiteSpace(_newNameInput.Text))
                return;
            SendProgramMessage(new NotekeeperActionMessage(NotekeeperUiAction.CreateFile, _newNameInput.Text, string.Empty));
            _newNameInput.Text = string.Empty;
        }
        _newNameInput.OnTextEntered += _ => SubmitCreate();

        var createBtn = new ContentButton { Name = "NotekeeperCreateButton", Text = "Create .txt", MinWidth = 82 };
        createBtn.OnPressed += _ => SubmitCreate();

        _saveBtn = new ContentButton { Name = "NotekeeperSaveButton", Text = "Save", MinWidth = 58 };
        _saveBtn.OnPressed += _ => SubmitSave();

        _printBtn = new ContentButton
        {
            Name = "NotekeeperPrintButton",
            Text = "Print",
            MinWidth = 58,
            MouseFilter = MouseFilterMode.Stop
        };
        _printBtn.OnPressed += _ => SubmitPrint();

        _delBtn = new ContentButton { Name = "NotekeeperDeleteButton", Text = "Delete", MinWidth = 60 };
        _delBtn.OnPressed += _ =>
        {
            _hasUnsavedEdits = false;
            _awaitingServerSync = true;
            SendProgramMessage(new NotekeeperActionMessage(NotekeeperUiAction.DeleteFile, _currentPath));
        };

        toolbarRow.AddChild(_newNameInput);
        toolbarRow.AddChild(createBtn);
        toolbarRow.AddChild(_saveBtn);
        toolbarRow.AddChild(_printBtn);
        toolbarRow.AddChild(_delBtn);
        root.AddChild(toolbarRow);

        _statusLabel = new ContentLabel
        {
            Name = "NotekeeperStatusLabel",
            Text = "shift_notes.txt",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        root.AddChild(_statusLabel);

        var editorPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A131E"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        _editor = new ContentTextEdit
        {
            Name = "NotekeeperEditor",
            HorizontalExpand = true,
            VerticalExpand = true,
            Editable = true
        };
        _editor.OnTextChanged += _ =>
        {
            if (_suppressEditorChanged)
                return;

            var currentText = Rope.Collapse(_editor.TextRope);
            var maxLen = GetMaxEditLength();
            if (currentText.Length > maxLen)
            {
                SetEditorText(currentText[..maxLen]);
            }

            _hasUnsavedEdits = true;
            if (!_statusLabel.Text.Contains("[MODIFIED]", StringComparison.Ordinal))
                _statusLabel.Text = $"{_currentPath} [MODIFIED]";
        };
        _editor.OnKeyBindDown += args =>
        {
            if (args.Function == EngineKeyFunctions.MultilineTextSubmit && !_saveBtn.Disabled)
            {
                SubmitSave();
                args.Handle();
            }
        };

        editorPanel.AddChild(_editor);
        root.AddChild(editorPanel);

        AddChild(root);
    }

    private int GetMaxEditLength()
    {
        return _currentPath.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            ? 16384
            : SharedFileSystemSystem.MaxTextFileLength;
    }

    private void SubmitSave()
    {
        var text = Rope.Collapse(_editor.TextRope);
        var maxLen = GetMaxEditLength();
        if (text.Length > maxLen)
            text = text[..maxLen];
        _hasUnsavedEdits = false;
        _awaitingServerSync = true;
        SendProgramMessage(new NotekeeperActionMessage(NotekeeperUiAction.SaveFile, _currentPath, text));
    }

    private void SubmitPrint()
    {
        var text = Rope.Collapse(_editor.TextRope);
        var maxLen = GetMaxEditLength();
        if (text.Length > maxLen)
            text = text[..maxLen];
        SendProgramMessage(new NotekeeperActionMessage(NotekeeperUiAction.PrintFile, _currentPath, text));
    }

    private void SetEditorText(string text)
    {
        var maxLen = GetMaxEditLength();
        if (text.Length > maxLen)
            text = text[..maxLen];

        _suppressEditorChanged = true;
        try
        {
            _editor.TextRope = Rope.Leaf.Empty;
            _editor.CursorPosition = new TextEdit.CursorPos();
            if (!string.IsNullOrEmpty(text))
                _editor.InsertAtCursor(text);
        }
        finally
        {
            _suppressEditorChanged = false;
        }
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not NotekeeperUiState state)
            return;

        var switchedFile = !_hasLoadedOnce || !string.Equals(_loadedPath, state.CurrentFilePath, StringComparison.Ordinal);
        var serverChanged = !string.Equals(_lastServerContent, state.FileContent, StringComparison.Ordinal);

        _currentPath = state.CurrentFilePath;
        _editor.Editable = state.HasHardDrive;
        _saveBtn.Disabled = !state.HasHardDrive;
        _delBtn.Disabled = !state.HasHardDrive;

        _printBtn.Disabled = !state.HasHardDrive || !state.HasPrinterModule;
        _printBtn.ToolTip = !state.HasHardDrive
            ? "No Hard Drive installed."
            : state.HasPrinterModule
                ? "Print current note to paper."
                : "Paper printer module required.";

        if (_awaitingServerSync || switchedFile || (!_hasUnsavedEdits && serverChanged))
        {
            SetEditorText(state.FileContent);
            _loadedPath = state.CurrentFilePath;
            _lastServerContent = state.FileContent;
            _hasUnsavedEdits = false;
            _awaitingServerSync = false;
            _hasLoadedOnce = true;
        }
        else if (serverChanged)
        {
            _lastServerContent = state.FileContent;
        }

        if (!state.HasHardDrive)
        {
            _statusLabel.Text = "No Hard Drive installed";
            _statusLabel.Visible = true;
        }
        else
        {
            var roTag = state.IsReadOnly ? " [READ ONLY]" : _hasUnsavedEdits ? " [MODIFIED]" : string.Empty;
            var msgSuffix = !string.IsNullOrWhiteSpace(state.StatusMessage) ? $" — {state.StatusMessage}" : string.Empty;
            _statusLabel.Text = $"{state.CurrentFilePath}{roTag}{msgSuffix}";
            _statusLabel.Visible = false;
        }

        _fileBar.RemoveAllChildren();
        foreach (var path in state.AvailableFiles)
        {
            var isCurrent = string.Equals(path, state.CurrentFilePath, StringComparison.Ordinal);
            var btn = new ContentButton
            {
                Text = path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path,
                Margin = new Thickness(2, 0),
                Pressed = isCurrent
            };
            var targetPath = path;
            btn.OnPressed += _ =>
            {
                _hasUnsavedEdits = false;
                SendProgramMessage(new NotekeeperActionMessage(NotekeeperUiAction.OpenFile, targetPath));
            };
            _fileBar.AddChild(btn);
        }
    }
}
