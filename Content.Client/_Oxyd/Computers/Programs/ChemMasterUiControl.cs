using System.Globalization;
using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Chemistry;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Client UI for <see cref="ChemMasterProgramComponent"/>.
/// </summary>
public sealed class ChemMasterUiControl : ProgramUiControl
{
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

    private readonly ContentButton _modeBtn;
    private readonly ContentButton _sortBtn;
    private readonly ContentButton _drawSourceBtn;
    private readonly ContentLabel _inputLabel;
    private readonly ContentButton _ejectInputBtn;
    private readonly ContentBoxContainer _inputReagentsBox;
    private readonly ContentLabel _bufferLabel;
    private readonly ContentBoxContainer _bufferReagentsBox;
    private readonly ContentLabel _outputLabel;
    private readonly ContentButton _ejectOutputBtn;
    private readonly ContentLineEdit _labelEdit;
    private readonly ContentLineEdit _pillDosageEdit;
    private readonly ContentLineEdit _pillCountEdit;
    private readonly ContentButton _createPillsBtn;
    private readonly ContentLineEdit _bottleDosageEdit;
    private readonly ContentButton _fillBottleBtn;
    private readonly ContentButton _fillSyringeBtn;
    private readonly ContentLabel _statusLabel;

    public ChemMasterUiControl()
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

        _modeBtn = new ContentButton { Text = "Mode: Transfer" };
        _sortBtn = new ContentButton { Text = "Sort: None" };
        _drawSourceBtn = new ContentButton { Text = "Draw: Buffer" };

        var mixerBtn = new ContentButton { Text = "Mix & Combine" };
        mixerBtn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.OpenMixer));

        var refreshBtn = new ContentButton { Text = "Refresh" };
        refreshBtn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.Refresh));

        topBar.AddChild(_modeBtn);
        topBar.AddChild(_sortBtn);
        topBar.AddChild(_drawSourceBtn);
        topBar.AddChild(mixerBtn);
        topBar.AddChild(refreshBtn);

        var split = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            SeparationOverride = 8
        };

        // Left: Input & Buffer
        var leftCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.1f,
            SeparationOverride = 6
        };

        var inputHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _inputLabel = new ContentLabel { Text = "Input: None", HorizontalExpand = true };
        _ejectInputBtn = new ContentButton { Text = "Eject", Disabled = true };
        _ejectInputBtn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.EjectInput));
        inputHeader.AddChild(_inputLabel);
        inputHeader.AddChild(_ejectInputBtn);

        var inputScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true, SizeFlagsStretchRatio = 1.0f };
        _inputReagentsBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 3 };
        inputScroll.AddChild(_inputReagentsBox);

        _bufferLabel = new ContentLabel { Text = "Buffer: 0u" };
        var bufferScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true, SizeFlagsStretchRatio = 1.0f };
        _bufferReagentsBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 3 };
        bufferScroll.AddChild(_bufferReagentsBox);

        leftCol.AddChild(inputHeader);
        leftCol.AddChild(inputScroll);
        leftCol.AddChild(_bufferLabel);
        leftCol.AddChild(bufferScroll);

        // Right: Output controls
        var rightCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 0.9f,
            SeparationOverride = 6
        };

        var outHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _outputLabel = new ContentLabel { Text = "Output: None", HorizontalExpand = true };
        _ejectOutputBtn = new ContentButton { Text = "Eject", Disabled = true };
        _ejectOutputBtn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.EjectOutput));
        outHeader.AddChild(_outputLabel);
        outHeader.AddChild(_ejectOutputBtn);

        _labelEdit = new ContentLineEdit { PlaceHolder = "Output Label (max 20 chars)" };

        var pillRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };
        _pillDosageEdit = new ContentLineEdit { Text = "10", MinWidth = 45, PlaceHolder = "Dose" };
        _pillCountEdit = new ContentLineEdit { Text = "1", MinWidth = 45, PlaceHolder = "Cnt" };
        _createPillsBtn = new ContentButton { Text = "Create Pills", HorizontalExpand = true, Disabled = true };
        _createPillsBtn.OnPressed += _ =>
        {
            var dose = uint.TryParse(_pillDosageEdit.Text, out var d) ? Math.Max(1u, d) : 10u;
            var cnt = uint.TryParse(_pillCountEdit.Text, out var c) ? Math.Max(1u, c) : 1u;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.CreatePills, dosage: dose, count: cnt, label: _labelEdit.Text));
        };
        pillRow.AddChild(new ContentLabel { Text = "Dose:" });
        pillRow.AddChild(_pillDosageEdit);
        pillRow.AddChild(new ContentLabel { Text = "Qty:" });
        pillRow.AddChild(_pillCountEdit);
        pillRow.AddChild(_createPillsBtn);

        var liquidRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 4 };
        _bottleDosageEdit = new ContentLineEdit { Text = "30", MinWidth = 50, PlaceHolder = "Dose" };
        _fillBottleBtn = new ContentButton { Text = "Fill Bottle", HorizontalExpand = true, Disabled = true };
        _fillBottleBtn.OnPressed += _ =>
        {
            var dose = uint.TryParse(_bottleDosageEdit.Text, out var d) ? Math.Max(1u, d) : 30u;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.OutputBottle, dosage: dose, label: _labelEdit.Text));
        };
        _fillSyringeBtn = new ContentButton { Text = "Fill Syringe", HorizontalExpand = true, Disabled = true };
        _fillSyringeBtn.OnPressed += _ =>
        {
            var dose = uint.TryParse(_bottleDosageEdit.Text, out var d) ? Math.Max(1u, d) : 15u;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.OutputSyringe, dosage: dose, label: _labelEdit.Text));
        };
        liquidRow.AddChild(new ContentLabel { Text = "Dose:" });
        liquidRow.AddChild(_bottleDosageEdit);
        liquidRow.AddChild(_fillBottleBtn);
        liquidRow.AddChild(_fillSyringeBtn);

        rightCol.AddChild(outHeader);
        rightCol.AddChild(_labelEdit);
        rightCol.AddChild(pillRow);
        rightCol.AddChild(liquidRow);

        split.AddChild(leftCol);
        split.AddChild(rightCol);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#88CCCC"),
            Visible = false
        };

        root.AddChild(topBar);
        root.AddChild(split);
        root.AddChild(_statusLabel);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ChemMasterUiState state)
            return;

        _modeBtn.Text = $"Mode: {state.Mode}";
        _modeBtn.OnPressed += _ =>
        {
            var next = state.Mode == ChemMasterMode.Transfer ? ChemMasterMode.Discard : ChemMasterMode.Transfer;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.SetMode, amount: (int) next));
        };

        _sortBtn.Text = $"Sort: {state.SortingType}";
        _sortBtn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.CycleSort));

        _drawSourceBtn.Text = state.DrawSource == ChemMasterDrawSource.Internal ? "Draw: Buffer" : "Draw: Beaker";
        _drawSourceBtn.OnPressed += _ =>
        {
            var next = state.DrawSource == ChemMasterDrawSource.Internal ? ChemMasterDrawSource.External : ChemMasterDrawSource.Internal;
            SendProgramMessage(new ChemMasterActionMessage(ChemMasterAction.SetDrawSource, amount: (int) next));
        };

        _inputLabel.Text = string.IsNullOrEmpty(state.InputContainerName)
            ? "Input: No beaker"
            : $"Input: {state.InputContainerName} ({state.InputVolume:0.##}/{state.InputMaxVolume:0.##}u)";
        _ejectInputBtn.Disabled = string.IsNullOrEmpty(state.InputContainerName);

        _bufferLabel.Text = $"Buffer: {state.BufferVolume:0.##}u";

        _outputLabel.Text = string.IsNullOrEmpty(state.OutputContainerName)
            ? "Output: No container"
            : $"Output: {state.OutputContainerName} ({state.OutputVolume:0.##}/{state.OutputMaxVolume:0.##})";
        _ejectOutputBtn.Disabled = string.IsNullOrEmpty(state.OutputContainerName);
        _createPillsBtn.Disabled = !state.OutputHoldsEntities;
        _fillBottleBtn.Disabled = !state.OutputHoldsReagents || state.OutputIsSyringe;
        _fillSyringeBtn.Disabled = !state.OutputIsSyringe;

        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = !string.IsNullOrWhiteSpace(state.StatusMessage);

        BuildReagentRows(_inputReagentsBox, state.InputReagents, fromBuffer: false);
        BuildReagentRows(_bufferReagentsBox, state.BufferReagents, fromBuffer: true);
    }

    private void BuildReagentRows(ContentBoxContainer container, List<ChemReagentEntryDto> reagents, bool fromBuffer)
    {
        container.RemoveAllChildren();
        foreach (var r in reagents)
        {
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 3
            };
            row.AddChild(new ContentLabel
            {
                Text = $"{r.Name}: {r.Quantity:0.##}u",
                HorizontalExpand = true
            });

            var rid = r.ReagentId;
            foreach (var (lbl, amt) in TransferAmounts)
            {
                var btn = new ContentButton { Text = lbl, MinWidth = 28 };
                var capturedAmt = (int) amt;
                btn.OnPressed += _ => SendProgramMessage(new ChemMasterActionMessage(
                    ChemMasterAction.ReagentAction,
                    reagentId: rid,
                    amount: capturedAmt,
                    fromBuffer: fromBuffer));
                row.AddChild(btn);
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
