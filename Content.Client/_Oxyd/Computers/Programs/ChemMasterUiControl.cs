using System.Globalization;
using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Reagent;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Client UI for <see cref="ChemMasterProgramComponent"/>.
/// </summary>
public sealed class ChemMasterUiControl : ProgramUiControl
{
    private enum ColumnSortMode : byte
    {
        None,
        Name,
        Amount
    }

    private enum PackageTargetType : byte
    {
        None,
        Pills,
        Bottle,
        Syringe
    }

    private static readonly (string Label, ChemMasterReagentAmount Amount)[] TransferAmounts =
    {
        ("1", ChemMasterReagentAmount.U1),
        ("5", ChemMasterReagentAmount.U5),
        ("10", ChemMasterReagentAmount.U10),
        ("15", ChemMasterReagentAmount.U15),
        ("20", ChemMasterReagentAmount.U20),
        ("30", ChemMasterReagentAmount.U30),
        ("All", ChemMasterReagentAmount.All)
    };

    private readonly IPrototypeManager _proto;
    private readonly ContentButton _drawSourceBtn;
    private readonly ContentButton _packageOverlayBtn;
    private readonly Dictionary<ChemMasterReagentAmount, ContentButton> _amountButtons = new();
    private readonly ContentLabel _inputLabel;
    private readonly ContentButton _inputSortBtn;
    private readonly ContentButton _ejectInputBtn;
    private readonly ContentBoxContainer _inputReagentsBox;
    private readonly ContentButton _transferToBufferBtn;
    private readonly ContentButton _transferToInputBtn;
    private readonly ContentLabel _bufferLabel;
    private readonly ContentButton _bufferSortBtn;
    private readonly ContentBoxContainer _bufferReagentsBox;
    private readonly ContentPanelContainer _packageOverlay;
    private readonly ContentBoxContainer _packageStep1Box;
    private readonly ContentBoxContainer _packageStep2Box;
    private readonly ContentLabel _packageStep2Title;
    private readonly ContentButton _choosePillsBtn;
    private readonly ContentButton _chooseBottleBtn;
    private readonly ContentButton _chooseSyringeBtn;
    private readonly ContentLineEdit _labelEdit;
    private readonly ContentBoxContainer _pillRow;
    private readonly ContentLineEdit _pillDosageEdit;
    private readonly ContentLineEdit _pillCountEdit;
    private readonly ContentButton _createPillsBtn;
    private readonly ContentBoxContainer _liquidRow;
    private readonly ContentLineEdit _bottleDosageEdit;
    private readonly ContentButton _fillBottleBtn;
    private readonly ContentButton _fillSyringeBtn;
    private readonly ContentLabel _statusLabel;

    private ChemMasterUiState? _lastState;
    private ChemMasterReagentAmount _selectedAmount = ChemMasterReagentAmount.U10;
    private ColumnSortMode _inputSort = ColumnSortMode.None;
    private ColumnSortMode _bufferSort = ColumnSortMode.None;
    private string? _selectedInputReagentId;
    private string? _selectedBufferReagentId;
    private bool _showPackageOverlay;
    private PackageTargetType _packageStepTarget = PackageTargetType.None;

    public ChemMasterUiControl()
    {
        _proto = IoCManager.Resolve<IPrototypeManager>();
        HorizontalExpand = true;
        VerticalExpand = true;

        var rootLayout = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true
        };

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6
        };
        LayoutContainer.SetAnchorAndMarginPreset(root, LayoutContainer.LayoutPreset.Wide);

        var topBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };

        var amountBar = new ContentPanelContainer
        {
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1A26"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 3,
                ContentMarginBottomOverride = 3
            }
        };
        var amountRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            SeparationOverride = 4,
            VerticalAlignment = VAlignment.Center
        };
        amountRow.AddChild(new ContentLabel
        {
            Text = "TRANSFER",
            FontColorOverride = Color.FromHex("#7EBAD8"),
            VerticalAlignment = VAlignment.Center
        });
        foreach (var (lbl, amt) in TransferAmounts)
        {
            var capturedAmt = amt;
            var btn = new ContentButton
            {
                Text = lbl,
                MinWidth = 34f,
                SetHeight = 22f,
                ToggleMode = true,
                Pressed = amt == _selectedAmount
            };
            btn.OnPressed += _ =>
            {
                _selectedAmount = capturedAmt;
                UpdateAmountButtons();
            };
            _amountButtons[amt] = btn;
            amountRow.AddChild(btn);
        }
        amountBar.AddChild(amountRow);

        _drawSourceBtn = new ContentButton { Text = "Draw: Buffer", MinWidth = 104f, SetHeight = 26f };
        _drawSourceBtn.OnPressed += _ =>
        {
            if (_lastState == null)
                return;
            var next = _lastState.DrawSource == ChemMasterDrawSource.Internal
                ? ChemMasterDrawSource.External
                : ChemMasterDrawSource.Internal;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.SetDrawSource, amount: (int) next));
        };

        _packageOverlayBtn = new ContentButton
        {
            Text = "Package / Fill",
            ToggleMode = true,
            MinWidth = 112f,
            SetHeight = 26f
        };
        _packageOverlayBtn.OnPressed += _ =>
        {
            _showPackageOverlay = !_showPackageOverlay;
            if (_showPackageOverlay)
                _packageStepTarget = PackageTargetType.None;
            UpdateOverlayVisibility();
        };

        topBar.AddChild(amountBar);
        topBar.AddChild(new Robust.Client.UserInterface.Control { HorizontalExpand = true });
        topBar.AddChild(_drawSourceBtn);
        topBar.AddChild(_packageOverlayBtn);

        // Two side-by-side columns: Input (left) | Transfer Arrows (center) | Buffer (right)
        var columnsRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            SeparationOverride = 6
        };

        // Input column
        var inputPanel = MakeColumnPanel();
        var inputCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };
        var inputHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4,
            VerticalAlignment = VAlignment.Center
        };
        _inputLabel = new ContentLabel
        {
            Text = "No beaker",
            HorizontalExpand = true,
            ClipText = true,
            FontColorOverride = Color.FromHex("#E0F7FA")
        };
        _inputSortBtn = new ContentButton { Text = "Sort: None", MinWidth = 82f, SetHeight = 24f };
        _inputSortBtn.OnPressed += _ =>
        {
            _inputSort = NextSort(_inputSort);
            _inputSortBtn.Text = $"Sort: {_inputSort}";
            if (_lastState != null)
                BuildReagentRows(_inputReagentsBox!, _lastState.InputReagents, fromBuffer: false, _inputSort, _selectedInputReagentId);
        };
        _ejectInputBtn = new ContentButton { Text = "Eject", Disabled = true, MinWidth = 56f, SetHeight = 24f };
        _ejectInputBtn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.EjectInput));
        inputHeader.AddChild(_inputLabel);
        inputHeader.AddChild(_inputSortBtn);
        inputHeader.AddChild(_ejectInputBtn);

        var inputScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true, SizeFlagsStretchRatio = 1.0f };
        _inputReagentsBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 3 };
        inputScroll.AddChild(_inputReagentsBox);

        inputCol.AddChild(inputHeader);
        inputCol.AddChild(inputScroll);
        inputPanel.AddChild(inputCol);

        // Center transfer arrows column
        var transferCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            VerticalExpand = true,
            VerticalAlignment = VAlignment.Center,
            SeparationOverride = 8
        };
        _transferToBufferBtn = new ContentButton
        {
            Text = ">>",
            MinWidth = 38f,
            SetHeight = 32f,
            ToolTip = "Transfer from Input to Buffer"
        };
        _transferToBufferBtn.OnPressed += _ => TransferColumn(fromBuffer: false);

        _transferToInputBtn = new ContentButton
        {
            Text = "<<",
            MinWidth = 38f,
            SetHeight = 32f,
            ToolTip = "Transfer from Buffer to Input"
        };
        _transferToInputBtn.OnPressed += _ => TransferColumn(fromBuffer: true);

        transferCol.AddChild(_transferToBufferBtn);
        transferCol.AddChild(_transferToInputBtn);

        // Buffer column
        var bufferPanel = MakeColumnPanel();
        var bufferCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };
        var bufferHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4,
            VerticalAlignment = VAlignment.Center
        };
        _bufferLabel = new ContentLabel
        {
            Text = "Buffer: 0u",
            HorizontalExpand = true,
            ClipText = true,
            FontColorOverride = Color.FromHex("#E0F7FA")
        };
        _bufferSortBtn = new ContentButton { Text = "Sort: None", MinWidth = 82f, SetHeight = 24f };
        _bufferSortBtn.OnPressed += _ =>
        {
            _bufferSort = NextSort(_bufferSort);
            _bufferSortBtn.Text = $"Sort: {_bufferSort}";
            if (_lastState != null)
                BuildReagentRows(_bufferReagentsBox!, _lastState.BufferReagents, fromBuffer: true, _bufferSort, _selectedBufferReagentId);
        };
        bufferHeader.AddChild(_bufferLabel);
        bufferHeader.AddChild(_bufferSortBtn);

        var bufferScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true, SizeFlagsStretchRatio = 1.0f };
        _bufferReagentsBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 3 };
        bufferScroll.AddChild(_bufferReagentsBox);

        bufferCol.AddChild(bufferHeader);
        bufferCol.AddChild(bufferScroll);
        bufferPanel.AddChild(bufferCol);

        columnsRow.AddChild(inputPanel);
        columnsRow.AddChild(transferCol);
        columnsRow.AddChild(bufferPanel);

        // Package / Fill Overlay (Opaque, step-based: Pills / Bottles / Syringes & Injectors)
        _packageOverlay = new ContentPanelContainer
        {
            Visible = false,
            HorizontalExpand = true,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A141F"),
                BorderColor = Color.FromHex("#00D4FF"),
                BorderThickness = new Thickness(2),
                ContentMarginLeftOverride = 12,
                ContentMarginRightOverride = 12,
                ContentMarginTopOverride = 10,
                ContentMarginBottomOverride = 10
            }
        };
        LayoutContainer.SetAnchorAndMarginPreset(_packageOverlay, LayoutContainer.LayoutPreset.Wide, margin: 18);

        var overlayBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 10
        };

        var overlayHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };
        overlayHeader.AddChild(new ContentLabel
        {
            Text = "Package & Fill",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        });
        var closeOverlayBtn = new ContentButton { Text = "Close", MinWidth = 70f };
        closeOverlayBtn.OnPressed += _ =>
        {
            _showPackageOverlay = false;
            _packageStepTarget = PackageTargetType.None;
            UpdateOverlayVisibility();
        };
        overlayHeader.AddChild(closeOverlayBtn);

        // Step 1: Select loaded package type
        _packageStep1Box = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };
        _packageStep1Box.AddChild(new ContentLabel
        {
            Text = "Step 1: Choose target container (greyed out if not loaded)",
            FontColorOverride = Color.FromHex("#88CCCC")
        });

        var choiceRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        _choosePillsBtn = new ContentButton { Text = "Pills", HorizontalExpand = true, MinHeight = 40f, Disabled = true };
        _choosePillsBtn.OnPressed += _ =>
        {
            _packageStepTarget = PackageTargetType.Pills;
            UpdateOverlayVisibility();
        };
        _chooseBottleBtn = new ContentButton { Text = "Bottles", HorizontalExpand = true, MinHeight = 40f, Disabled = true };
        _chooseBottleBtn.OnPressed += _ =>
        {
            _packageStepTarget = PackageTargetType.Bottle;
            UpdateOverlayVisibility();
        };
        _chooseSyringeBtn = new ContentButton { Text = "Syringes / Injectors", HorizontalExpand = true, MinHeight = 40f, Disabled = true };
        _chooseSyringeBtn.OnPressed += _ =>
        {
            _packageStepTarget = PackageTargetType.Syringe;
            UpdateOverlayVisibility();
        };
        choiceRow.AddChild(_choosePillsBtn);
        choiceRow.AddChild(_chooseBottleBtn);
        choiceRow.AddChild(_chooseSyringeBtn);

        var mixerBtn = new ContentButton { Text = "Mix & Combine Formula", HorizontalExpand = true, MinHeight = 30f };
        mixerBtn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.OpenMixer));

        _packageStep1Box.AddChild(choiceRow);
        _packageStep1Box.AddChild(mixerBtn);

        // Step 2: Configure dosage, label & execute
        _packageStep2Box = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8,
            Visible = false
        };
        var step2Header = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };
        var backStepBtn = new ContentButton { Text = "<- Back", MinWidth = 72f };
        backStepBtn.OnPressed += _ =>
        {
            _packageStepTarget = PackageTargetType.None;
            UpdateOverlayVisibility();
        };
        _packageStep2Title = new ContentLabel
        {
            Text = "Step 2: Configure",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88CCCC")
        };
        step2Header.AddChild(backStepBtn);
        step2Header.AddChild(_packageStep2Title);

        _labelEdit = new ContentLineEdit { PlaceHolder = "Output Label (max 20 chars)", MinHeight = 26f };

        _pillRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };
        _pillDosageEdit = new ContentLineEdit { Text = "10", MinWidth = 54f, PlaceHolder = "Dose" };
        _pillCountEdit = new ContentLineEdit { Text = "1", MinWidth = 54f, PlaceHolder = "Cnt" };
        _createPillsBtn = new ContentButton { Text = "Create Pills", HorizontalExpand = true, Disabled = true, MinHeight = 28f };
        _createPillsBtn.OnPressed += _ =>
        {
            var dose = uint.TryParse(_pillDosageEdit.Text, out var d) ? Math.Max(1u, d) : 10u;
            var cnt = uint.TryParse(_pillCountEdit.Text, out var c) ? Math.Max(1u, c) : 1u;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.CreatePills, dosage: dose, count: cnt, label: _labelEdit.Text));
        };
        _pillRow.AddChild(new ContentLabel { Text = "Pill Dose:" });
        _pillRow.AddChild(_pillDosageEdit);
        _pillRow.AddChild(new ContentLabel { Text = "Qty:" });
        _pillRow.AddChild(_pillCountEdit);
        _pillRow.AddChild(_createPillsBtn);

        _liquidRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };
        _bottleDosageEdit = new ContentLineEdit { Text = "30", MinWidth = 54f, PlaceHolder = "Dose" };
        _fillBottleBtn = new ContentButton { Text = "Fill Bottle", HorizontalExpand = true, Disabled = true, MinHeight = 28f };
        _fillBottleBtn.OnPressed += _ =>
        {
            var dose = uint.TryParse(_bottleDosageEdit.Text, out var d) ? Math.Max(1u, d) : 30u;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.OutputBottle, dosage: dose, label: _labelEdit.Text));
        };
        _fillSyringeBtn = new ContentButton { Text = "Fill Syringe", HorizontalExpand = true, Disabled = true, MinHeight = 28f };
        _fillSyringeBtn.OnPressed += _ =>
        {
            var dose = uint.TryParse(_bottleDosageEdit.Text, out var d) ? Math.Max(1u, d) : 15u;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.OutputSyringe, dosage: dose, label: _labelEdit.Text));
        };
        _liquidRow.AddChild(new ContentLabel { Text = "Liquid Dose:" });
        _liquidRow.AddChild(_bottleDosageEdit);
        _liquidRow.AddChild(_fillBottleBtn);
        _liquidRow.AddChild(_fillSyringeBtn);

        _packageStep2Box.AddChild(step2Header);
        _packageStep2Box.AddChild(_labelEdit);
        _packageStep2Box.AddChild(_pillRow);
        _packageStep2Box.AddChild(_liquidRow);

        overlayBox.AddChild(overlayHeader);
        overlayBox.AddChild(_packageStep1Box);
        overlayBox.AddChild(_packageStep2Box);
        _packageOverlay.AddChild(overlayBox);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#88CCCC"),
            Visible = false
        };

        root.AddChild(topBar);
        root.AddChild(columnsRow);
        root.AddChild(_statusLabel);
        rootLayout.AddChild(root);
        rootLayout.AddChild(_packageOverlay);
        AddChild(rootLayout);
    }

    private static ContentPanelContainer MakeColumnPanel() => new()
    {
        HorizontalExpand = true,
        VerticalExpand = true,
        SizeFlagsStretchRatio = 1.0f,
        PanelOverride = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#0F1A26"),
            BorderColor = Color.FromHex("#1F4B66"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 8,
            ContentMarginRightOverride = 8,
            ContentMarginTopOverride = 6,
            ContentMarginBottomOverride = 6
        }
    };

    private static ColumnSortMode NextSort(ColumnSortMode mode) => mode switch
    {
        ColumnSortMode.None => ColumnSortMode.Name,
        ColumnSortMode.Name => ColumnSortMode.Amount,
        _ => ColumnSortMode.None
    };

    private void UpdateAmountButtons()
    {
        foreach (var (amt, btn) in _amountButtons)
            btn.Pressed = amt == _selectedAmount;
    }

    private void UpdateOverlayVisibility()
    {
        _packageOverlay.Visible = _showPackageOverlay;
        _packageOverlayBtn.Pressed = _showPackageOverlay;

        var isStep2 = _packageStepTarget != PackageTargetType.None;
        _packageStep1Box.Visible = !isStep2;
        _packageStep2Box.Visible = isStep2;

        if (isStep2)
        {
            _packageStep2Title.Text = _packageStepTarget switch
            {
                PackageTargetType.Pills => "Step 2: Create Pills",
                PackageTargetType.Bottle => "Step 2: Fill Bottle",
                PackageTargetType.Syringe => "Step 2: Fill Syringe / Injector",
                _ => "Step 2: Configure"
            };
            _pillRow.Visible = _packageStepTarget == PackageTargetType.Pills;
            _liquidRow.Visible = _packageStepTarget is PackageTargetType.Bottle or PackageTargetType.Syringe;
            _fillBottleBtn.Visible = _packageStepTarget == PackageTargetType.Bottle;
            _fillSyringeBtn.Visible = _packageStepTarget == PackageTargetType.Syringe;
        }
    }

    private void TransferColumn(bool fromBuffer)
    {
        if (_lastState == null)
            return;

        var list = fromBuffer ? _lastState.BufferReagents : _lastState.InputReagents;
        if (list.Count == 0)
            return;

        var selectedId = fromBuffer ? _selectedBufferReagentId : _selectedInputReagentId;
        var target = !string.IsNullOrEmpty(selectedId)
            ? list.FirstOrDefault(r => r.ReagentId == selectedId)
            : null;

        if (target != null)
        {
            SendProgramMessage(new ChemMasterActionMessage(
                ChemMasterAction.ReagentAction,
                reagentId: target.ReagentId,
                amount: (int) _selectedAmount,
                fromBuffer: fromBuffer));
            return;
        }

        // No single reagent selected: transfer every reagent in the column.
        foreach (var r in list)
        {
            SendProgramMessage(new ChemMasterActionMessage(
                ChemMasterAction.ReagentAction,
                reagentId: r.ReagentId,
                amount: (int) _selectedAmount,
                fromBuffer: fromBuffer));
        }
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ChemMasterUiState state)
            return;

        _lastState = state;
        _drawSourceBtn.Text = state.DrawSource == ChemMasterDrawSource.Internal ? "Draw: Buffer" : "Draw: Beaker";

        _inputLabel.Text = string.IsNullOrEmpty(state.InputContainerName)
            ? "No beaker"
            : state.InputContainerName;
        _ejectInputBtn.Disabled = string.IsNullOrEmpty(state.InputContainerName);

        _bufferLabel.Text = $"Buffer: {state.BufferVolume:0.##}u";

        if (_selectedInputReagentId != null && state.InputReagents.All(r => r.ReagentId != _selectedInputReagentId))
            _selectedInputReagentId = null;
        if (_selectedBufferReagentId != null && state.BufferReagents.All(r => r.ReagentId != _selectedBufferReagentId))
            _selectedBufferReagentId = null;

        _transferToBufferBtn.Disabled = state.InputReagents.Count == 0;
        _transferToInputBtn.Disabled = state.BufferReagents.Count == 0 || string.IsNullOrEmpty(state.InputContainerName);

        var canPills = state.OutputHoldsEntities;
        var canBottle = state.OutputHoldsReagents && !state.OutputIsSyringe;
        var canSyringe = state.OutputIsSyringe;

        _choosePillsBtn.Disabled = !canPills;
        _chooseBottleBtn.Disabled = !canBottle;
        _chooseSyringeBtn.Disabled = !canSyringe;

        if ((_packageStepTarget == PackageTargetType.Pills && !canPills) ||
            (_packageStepTarget == PackageTargetType.Bottle && !canBottle) ||
            (_packageStepTarget == PackageTargetType.Syringe && !canSyringe))
        {
            _packageStepTarget = PackageTargetType.None;
        }

        _createPillsBtn.Disabled = !canPills;
        _fillBottleBtn.Disabled = !canBottle;
        _fillSyringeBtn.Disabled = !canSyringe;

        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = !string.IsNullOrWhiteSpace(state.StatusMessage);

        BuildReagentRows(_inputReagentsBox, state.InputReagents, fromBuffer: false, _inputSort, _selectedInputReagentId);
        BuildReagentRows(_bufferReagentsBox, state.BufferReagents, fromBuffer: true, _bufferSort, _selectedBufferReagentId);
        UpdateOverlayVisibility();
    }

    private void BuildReagentRows(
        ContentBoxContainer container,
        List<ChemReagentEntryDto> reagents,
        bool fromBuffer,
        ColumnSortMode sortMode,
        string? selectedId)
    {
        container.RemoveAllChildren();

        IEnumerable<ChemReagentEntryDto> ordered = sortMode switch
        {
            ColumnSortMode.Name => reagents.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            ColumnSortMode.Amount => reagents.OrderByDescending(r => r.Quantity).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            _ => reagents
        };

        var items = ordered.ToList();
        if (items.Count == 0)
        {
            container.AddChild(new ContentLabel
            {
                Text = fromBuffer ? "Buffer is empty." : "No reagents in input.",
                FontColorOverride = Color.FromHex("#78909C")
            });
            return;
        }

        foreach (var r in items)
        {
            var rid = r.ReagentId;
            var isSelected = rid == selectedId;
            var reagentColor = _proto.TryIndex<ReagentPrototype>(rid, out var reagentProto)
                ? reagentProto.SubstanceColor
                : Color.FromHex("#4FC3F7");

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4,
                VerticalAlignment = VAlignment.Center
            };

            var selectBtn = new ContentButton
            {
                Text = $"{r.Name}: {r.Quantity:0.##}u",
                HorizontalExpand = true,
                MinHeight = 24f,
                ToggleMode = true,
                Pressed = isSelected
            };
            selectBtn.Label.ClipText = true;
            selectBtn.Label.FontColorOverride = isSelected ? Color.White : reagentColor;
            selectBtn.OnPressed += _ =>
            {
                if (fromBuffer)
                    _selectedBufferReagentId = _selectedBufferReagentId == rid ? null : rid;
                else
                    _selectedInputReagentId = _selectedInputReagentId == rid ? null : rid;

                if (_lastState != null)
                {
                    BuildReagentRows(
                        container,
                        fromBuffer ? _lastState.BufferReagents : _lastState.InputReagents,
                        fromBuffer,
                        fromBuffer ? _bufferSort : _inputSort,
                        fromBuffer ? _selectedBufferReagentId : _selectedInputReagentId);
                }
            };

            var arrowBtn = new ContentButton
            {
                Text = fromBuffer ? "<<" : ">>",
                MinWidth = 32f,
                MinHeight = 24f,
                ToolTip = fromBuffer ? "Transfer to Input" : "Transfer to Buffer"
            };
            arrowBtn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(
                ChemMasterAction.ReagentAction,
                reagentId: rid,
                amount: (int) _selectedAmount,
                fromBuffer: fromBuffer));

            if (fromBuffer)
            {
                row.AddChild(arrowBtn);
                row.AddChild(selectBtn);
            }
            else
            {
                row.AddChild(selectBtn);
                row.AddChild(arrowBtn);
            }

            container.AddChild(row);
        }
    }
}

/// <summary>
/// Client UI for <see cref="ChemMixerProgramComponent"/>:
/// mixes &amp; combines stored chems into pills, bottles, or syringes on all available chems.
/// </summary>
public sealed class ChemMixerUiControl : ProgramUiControl
{
    private readonly ContentLabel _outputStatusLabel;
    private readonly ContentBoxContainer _availableChemsBox;
    private readonly ContentBoxContainer _formulaBox;
    private readonly ContentBoxContainer _recipesBox;
    private readonly ContentLineEdit _addAmountEdit;
    private readonly ContentLineEdit _labelEdit;
    private readonly ContentLineEdit _batchCountEdit;
    private readonly ContentButton _useAllBtn;
    private readonly ContentButton _formPillBtn;
    private readonly ContentButton _formBottleBtn;
    private readonly ContentButton _formSyringeBtn;
    private readonly ContentButton _sourceAllBtn;
    private readonly ContentButton _sourceBufferBtn;
    private readonly ContentButton _sourceBeakerBtn;
    private readonly ContentLabel _statusLabel;

    private readonly List<ChemMixerIngredientDto> _ingredients = new();
    private ChemMixerOutputForm _outputForm = ChemMixerOutputForm.Pill;
    private ChemMixerSourceMode _sourceMode = ChemMixerSourceMode.AllAvailable;
    private bool _useAllAvailable = true;

    public ChemMixerUiControl()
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

        var topBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        topBar.AddChild(new ContentLabel
        {
            Text = "Chem Mixer & Combiner",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        });

        var backBtn = new ContentButton { Text = "Back to ChemMaster" };
        backBtn.OnPressed += _ => SendProgramMessage(new ChemMixerActionMessage(ChemMixerAction.ReturnToChemMaster));

        var refreshBtn = new ContentButton { Text = "Refresh" };
        refreshBtn.OnPressed += _ => SendProgramMessage(new ChemMixerActionMessage(ChemMixerAction.Refresh));

        topBar.AddChild(backBtn);
        topBar.AddChild(refreshBtn);

        _outputStatusLabel = new ContentLabel
        {
            Text = "Output: No container",
            FontColorOverride = Color.FromHex("#E0F7FA")
        };

        // Options row
        var formRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };
        _formPillBtn = new ContentButton { Text = "Pill" };
        _formBottleBtn = new ContentButton { Text = "Bottle" };
        _formSyringeBtn = new ContentButton { Text = "Injector/Syringe" };
        _formPillBtn.OnPressed += _ => SetForm(ChemMixerOutputForm.Pill);
        _formBottleBtn.OnPressed += _ => SetForm(ChemMixerOutputForm.Bottle);
        _formSyringeBtn.OnPressed += _ => SetForm(ChemMixerOutputForm.Syringe);
        formRow.AddChild(new ContentLabel { Text = "Output Form:" });
        formRow.AddChild(_formPillBtn);
        formRow.AddChild(_formBottleBtn);
        formRow.AddChild(_formSyringeBtn);

        var sourceRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };
        _sourceAllBtn = new ContentButton { Text = "All Available" };
        _sourceBufferBtn = new ContentButton { Text = "Buffer" };
        _sourceBeakerBtn = new ContentButton { Text = "Beaker" };
        _sourceAllBtn.OnPressed += _ => SetSource(ChemMixerSourceMode.AllAvailable);
        _sourceBufferBtn.OnPressed += _ => SetSource(ChemMixerSourceMode.Buffer);
        _sourceBeakerBtn.OnPressed += _ => SetSource(ChemMixerSourceMode.InputBeaker);
        sourceRow.AddChild(new ContentLabel { Text = "Source:" });
        sourceRow.AddChild(_sourceAllBtn);
        sourceRow.AddChild(_sourceBufferBtn);
        sourceRow.AddChild(_sourceBeakerBtn);

        var batchRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };
        _addAmountEdit = new ContentLineEdit { Text = "5", MinWidth = 45, PlaceHolder = "Add u" };
        _useAllBtn = new ContentButton { Text = "Use All Available: ON", Pressed = true };
        _useAllBtn.OnPressed += _ =>
        {
            _useAllAvailable = !_useAllAvailable;
            _useAllBtn.Pressed = _useAllAvailable;
            _useAllBtn.Text = _useAllAvailable ? "Use All Available: ON" : "Use All Available: OFF";
            _batchCountEdit!.Editable = !_useAllAvailable;
        };
        _batchCountEdit = new ContentLineEdit { Text = "1", MinWidth = 45, Editable = false };
        _labelEdit = new ContentLineEdit { PlaceHolder = "Label", HorizontalExpand = true };

        batchRow.AddChild(new ContentLabel { Text = "Step u:" });
        batchRow.AddChild(_addAmountEdit);
        batchRow.AddChild(_useAllBtn);
        batchRow.AddChild(new ContentLabel { Text = "Batches:" });
        batchRow.AddChild(_batchCountEdit);
        batchRow.AddChild(_labelEdit);

        var split = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            SeparationOverride = 8
        };

        var leftCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            SeparationOverride = 4
        };
        leftCol.AddChild(new ContentLabel { Text = "Available Chems (click to add):", FontColorOverride = Color.FromHex("#88CCCC") });
        var availScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true, SizeFlagsStretchRatio = 1.0f };
        _availableChemsBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 3 };
        availScroll.AddChild(_availableChemsBox);
        leftCol.AddChild(availScroll);

        var rightCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            SeparationOverride = 4
        };
        rightCol.AddChild(new ContentLabel { Text = "Mix Formula (per batch):", FontColorOverride = Color.FromHex("#88CCCC") });
        var formulaScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true, SizeFlagsStretchRatio = 1.0f };
        _formulaBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 3 };
        formulaScroll.AddChild(_formulaBox);
        rightCol.AddChild(formulaScroll);

        rightCol.AddChild(new ContentLabel { Text = "Load .chemrecipe:", FontColorOverride = Color.FromHex("#88CCCC") });
        var recScroll = new ContentScrollContainer { HorizontalExpand = true, MinHeight = 60, MaxHeight = 90 };
        _recipesBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 2 };
        recScroll.AddChild(_recipesBox);
        rightCol.AddChild(recScroll);

        split.AddChild(leftCol);
        split.AddChild(rightCol);

        var executeBtn = new ContentButton
        {
            Text = "Mix & Combine",
            HorizontalExpand = true,
            MinHeight = 32
        };
        executeBtn.OnPressed += _ =>
        {
            var batches = int.TryParse(_batchCountEdit.Text, out var b) ? Math.Max(1, b) : 1;
            SendProgramMessage(new ChemMixerActionMessage(
                ChemMixerAction.MixCombine,
                _ingredients,
                _outputForm,
                _sourceMode,
                _useAllAvailable,
                batches,
                0,
                _labelEdit.Text));
        };

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#FFB347")
        };

        root.AddChild(topBar);
        root.AddChild(_outputStatusLabel);
        root.AddChild(formRow);
        root.AddChild(sourceRow);
        root.AddChild(batchRow);
        root.AddChild(split);
        root.AddChild(executeBtn);
        root.AddChild(_statusLabel);
        AddChild(root);

        SetForm(ChemMixerOutputForm.Pill);
        SetSource(ChemMixerSourceMode.AllAvailable);
    }

    private void SetForm(ChemMixerOutputForm form)
    {
        _outputForm = form;
        _formPillBtn.Pressed = form == ChemMixerOutputForm.Pill;
        _formBottleBtn.Pressed = form == ChemMixerOutputForm.Bottle;
        _formSyringeBtn.Pressed = form == ChemMixerOutputForm.Syringe;
    }

    private void SetSource(ChemMixerSourceMode src)
    {
        _sourceMode = src;
        _sourceAllBtn.Pressed = src == ChemMixerSourceMode.AllAvailable;
        _sourceBufferBtn.Pressed = src == ChemMixerSourceMode.Buffer;
        _sourceBeakerBtn.Pressed = src == ChemMixerSourceMode.InputBeaker;
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ChemMixerUiState state)
            return;

        _outputStatusLabel.Text = string.IsNullOrEmpty(state.OutputContainerName)
            ? "Output: No container inserted"
            : $"Output: {state.OutputContainerName} ({state.OutputVolume:0.##}/{state.OutputMaxVolume:0.##})";

        _statusLabel.Text = state.StatusMessage;

        _availableChemsBox.RemoveAllChildren();
        var merged = new Dictionary<string, (string Name, float Qty)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in state.BufferReagents.Concat(state.InputReagents))
        {
            if (merged.TryGetValue(r.ReagentId, out var existing))
                merged[r.ReagentId] = (existing.Name, existing.Qty + r.Quantity);
            else
                merged[r.ReagentId] = (r.Name, r.Quantity);
        }

        foreach (var (rid, (name, qty)) in merged.OrderBy(kv => kv.Value.Name))
        {
            var btn = new ContentButton { Text = $"+ {name} ({qty:0.##}u)" };
            var captured = rid;
            btn.OnPressed += _ =>
            {
                var amt = float.TryParse(_addAmountEdit.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)
                    ? Math.Max(0.1f, f)
                    : 5f;
                var existingIng = _ingredients.FirstOrDefault(i => string.Equals(i.ReagentId, captured, StringComparison.OrdinalIgnoreCase));
                if (existingIng != null)
                    existingIng.Amount += amt;
                else
                    _ingredients.Add(new ChemMixerIngredientDto(captured, amt));
                RebuildFormula();
            };
            _availableChemsBox.AddChild(btn);
        }

        _recipesBox.RemoveAllChildren();
        foreach (var rec in state.SavedRecipes)
        {
            var btn = new ContentButton { Text = $"Load: {rec.RecipeName}" };
            btn.OnPressed += _ =>
            {
                _ingredients.Clear();
                foreach (var s in rec.Steps)
                    _ingredients.Add(new ChemMixerIngredientDto(s.ReagentId, s.Amount));
                if (string.IsNullOrWhiteSpace(_labelEdit.Text))
                    _labelEdit.Text = rec.RecipeName;
                RebuildFormula();
            };
            _recipesBox.AddChild(btn);
        }

        RebuildFormula();
    }

    private void RebuildFormula()
    {
        _formulaBox.RemoveAllChildren();
        for (var i = 0; i < _ingredients.Count; i++)
        {
            var ing = _ingredients[i];
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };
            row.AddChild(new ContentLabel
            {
                Text = $"{ing.ReagentId}: {ing.Amount:0.##}u",
                HorizontalExpand = true
            });
            var idx = i;
            var rem = new ContentButton { Text = "X", MinWidth = 28 };
            rem.OnPressed += _ =>
            {
                if (idx >= 0 && idx < _ingredients.Count)
                    _ingredients.RemoveAt(idx);
                RebuildFormula();
            };
            row.AddChild(rem);
            _formulaBox.AddChild(row);
        }
    }
}
