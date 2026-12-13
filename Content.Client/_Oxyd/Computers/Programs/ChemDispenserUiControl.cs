using System.Globalization;
using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Chemistry.Reagent;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Client UI for <see cref="ChemDispenserProgramComponent"/>.
/// Includes a Chem Recipes toggle button that overlays <c>.chemrecipe</c> automation files
/// over the chemical dispenser labels.
/// </summary>
public sealed class ChemDispenserUiControl : ProgramUiControl
{
    private const double ScrollDebounceSeconds = 0.14;
    private const double ServerHoldSeconds = 1.25;

    private static readonly int[] Amounts = { 1, 5, 10, 15, 20, 30, 40, 60, 120 };

    private readonly IGameTiming _timing;
    private readonly IPrototypeManager _proto;
    private readonly ContentLabel _containerLabel;
    private readonly ContentLabel _capacityLabel;
    private readonly StyleBoxFlat _beakerPanelStyle;
    private readonly StyleBoxFlat _capacityBoxStyle;
    private readonly ContentButton _ejectBeakerBtn;
    private readonly ContentButton _clearBeakerBtn;
    private readonly ContentButton _ejectModeBtn;
    private readonly ContentButton _recipesToggleBtn;
    private readonly Dictionary<int, ContentButton> _amountButtons = new();
    private readonly ContentWrapContainer _labelsWrap;
    private readonly ContentPanelContainer _recipesOverlay;
    private readonly ContentBoxContainer _recipesListBox;
    private readonly ContentBoxContainer _beakerContentsBox;
    private readonly ContentLabel _statusLabel;

    private bool _showRecipesOverlay;
    private bool _ejectMode;
    private ChemDispenserUiState? _lastState;
    private int _localDispenseAmount = 10;
    private bool _hasPendingAmountSend;
    private TimeSpan _nextAmountSendTime;
    private TimeSpan _amountHoldUntil;

    public ChemDispenserUiControl()
    {
        _timing = IoCManager.Resolve<IGameTiming>();
        _proto = IoCManager.Resolve<IPrototypeManager>();
        HorizontalExpand = true;
        VerticalExpand = true;
        MouseFilter = MouseFilterMode.Pass;

        var mainSplit = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 8
        };

        var leftCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        // Dispense amount + mode/recipe controls
        var controlRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        var amountBarPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0B1420"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };
        var amountBarRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        amountBarRow.AddChild(new ContentLabel
        {
            Text = "AMOUNT",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#79C4DE")
        });

        var amountWrap = new ContentWrapContainer
        {
            HorizontalExpand = true,
            HorizontalSeparation = 3,
            VerticalSeparation = 3
        };

        foreach (var amt in Amounts)
        {
            var btn = new ContentButton
            {
                Text = $"{amt}u",
                MinWidth = 42f,
                SetWidth = 42f,
                SetHeight = 24f,
                VerticalAlignment = VAlignment.Center
            };
            btn.Label.Margin = new Thickness(4, 2);
            var captured = amt;
            btn.OnPressed += _ =>
            {
                _localDispenseAmount = captured;
                _hasPendingAmountSend = false;
                _amountHoldUntil = _timing.CurTime + TimeSpan.FromSeconds(ServerHoldSeconds);
                UpdateAmountButtons();
                SendProgramMessage(new ChemDispenserActionMessage(ChemDispenserAction.SetAmount, amount: captured));
            };
            _amountButtons[amt] = btn;
            amountWrap.AddChild(btn);
        }
        amountBarRow.AddChild(amountWrap);
        amountBarPanel.AddChild(amountBarRow);

        var modeRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _ejectModeBtn = new ContentButton
        {
            Text = "Eject Mode",
            ToggleMode = true,
            MinWidth = 88,
            SetHeight = 24f
        };
        _ejectModeBtn.OnToggled += args =>
        {
            _ejectMode = args.Pressed;
            if (_lastState != null)
                RebuildLabels(_lastState);
        };

        _recipesToggleBtn = new ContentButton
        {
            Text = "Chem Recipes",
            MinWidth = 105,
            SetHeight = 24f
        };
        _recipesToggleBtn.OnPressed += _ =>
        {
            _showRecipesOverlay = !_showRecipesOverlay;
            UpdateOverlayVisibility();
        };

        var creatorBtn = new ContentButton
        {
            Text = "Recipe Creator",
            MinWidth = 105,
            SetHeight = 24f
        };
        creatorBtn.OnPressed += _ => SendProgramMessage(new ChemDispenserActionMessage(ChemDispenserAction.OpenRecipeCreator));

        modeRow.AddChild(_ejectModeBtn);
        modeRow.AddChild(_recipesToggleBtn);
        modeRow.AddChild(creatorBtn);

        controlRow.AddChild(amountBarPanel);
        controlRow.AddChild(modeRow);

        // Center area: Labels scroll + Overlay panel stacked in a LayoutContainer
        var centerHost = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MinHeight = 120f,
            RectClipContent = true,
            SizeFlagsStretchRatio = 1.0f
        };

        var labelsScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        LayoutContainer.SetAnchorAndMarginPreset(labelsScroll, LayoutContainer.LayoutPreset.Wide);

        _labelsWrap = new ContentWrapContainer
        {
            HorizontalExpand = true,
            HorizontalSeparation = 6,
            VerticalSeparation = 6
        };
        labelsScroll.AddChild(_labelsWrap);

        _recipesOverlay = new ContentPanelContainer
        {
            Visible = false,
            HorizontalExpand = true,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0C1824EE"),
                BorderColor = Color.FromHex("#00D4FF"),
                BorderThickness = new Thickness(2),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };
        LayoutContainer.SetAnchorAndMarginPreset(_recipesOverlay, LayoutContainer.LayoutPreset.Wide);

        var overlayBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var overlayHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        overlayHeader.AddChild(new ContentLabel
        {
            Text = "Automated .chemrecipe Files",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        });
        var closeOverlayBtn = new ContentButton { Text = "Close" };
        closeOverlayBtn.OnPressed += _ =>
        {
            _showRecipesOverlay = false;
            UpdateOverlayVisibility();
        };
        overlayHeader.AddChild(closeOverlayBtn);

        var overlayScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f
        };
        _recipesListBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        overlayScroll.AddChild(_recipesListBox);

        overlayBox.AddChild(overlayHeader);
        overlayBox.AddChild(overlayScroll);
        _recipesOverlay.AddChild(overlayBox);

        centerHost.AddChild(labelsScroll);
        centerHost.AddChild(_recipesOverlay);

        // Right sidebar: Beaker status, Eject/Clear, inside reagents list, and status message
        var rightSidebar = new ContentPanelContainer
        {
            MinWidth = 228f,
            SetWidth = 228f,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1A26"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 8,
                ContentMarginBottomOverride = 8
            }
        };
        var rightCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var containerHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };

        _containerLabel = new ContentLabel
        {
            Text = "No beaker loaded",
            HorizontalExpand = true,
            ClipText = true,
            FontColorOverride = Color.FromHex("#E0F7FA")
        };

        _capacityBoxStyle = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#0A131D"),
            BorderColor = Color.FromHex("#2A5E82"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 6,
            ContentMarginRightOverride = 6,
            ContentMarginTopOverride = 2,
            ContentMarginBottomOverride = 2
        };
        var capacityBox = new ContentPanelContainer
        {
            MinWidth = 74f,
            MinHeight = 22f,
            PanelOverride = _capacityBoxStyle
        };
        _capacityLabel = new ContentLabel
        {
            Text = "0/0u",
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#88CCCC")
        };
        capacityBox.AddChild(_capacityLabel);

        containerHeaderRow.AddChild(_containerLabel);
        containerHeaderRow.AddChild(capacityBox);

        var beakerActionRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _ejectBeakerBtn = new ContentButton { Text = "Eject", HorizontalExpand = true, Disabled = true };
        _ejectBeakerBtn.OnPressed += _ => SendProgramMessage(new ChemDispenserActionMessage(ChemDispenserAction.EjectBeaker));

        _clearBeakerBtn = new ContentButton { Text = "Clear", HorizontalExpand = true, Disabled = true };
        _clearBeakerBtn.OnPressed += _ => SendProgramMessage(new ChemDispenserActionMessage(ChemDispenserAction.ClearBeaker));

        beakerActionRow.AddChild(_ejectBeakerBtn);
        beakerActionRow.AddChild(_clearBeakerBtn);

        _beakerPanelStyle = new StyleBoxFlat
        {
            BackgroundColor = Color.FromHex("#0A131D"),
            BorderColor = Color.FromHex("#1A3A50"),
            BorderThickness = new Thickness(1),
            ContentMarginLeftOverride = 6,
            ContentMarginRightOverride = 6,
            ContentMarginTopOverride = 6,
            ContentMarginBottomOverride = 6
        };
        var beakerPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MinHeight = 80,
            RectClipContent = true,
            PanelOverride = _beakerPanelStyle
        };
        var beakerScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            VScrollEnabled = true,
            ShowScrollVisuals = true
        };
        _beakerContentsBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        beakerScroll.AddChild(_beakerContentsBox);
        beakerPanel.AddChild(beakerScroll);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88CCCC"),
            Visible = false
        };

        rightCol.AddChild(containerHeaderRow);
        rightCol.AddChild(beakerActionRow);
        rightCol.AddChild(beakerPanel);
        rightCol.AddChild(_statusLabel);
        rightSidebar.AddChild(rightCol);

        leftCol.AddChild(controlRow);
        leftCol.AddChild(centerHost);
        mainSplit.AddChild(leftCol);
        mainSplit.AddChild(rightSidebar);
        AddChild(mainSplit);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ChemDispenserUiState state)
            return;

        _lastState = state;

        var hasBeaker = !string.IsNullOrEmpty(state.OutputContainerName);
        _containerLabel.Text = hasBeaker
            ? state.OutputContainerName!
            : "No beaker loaded";
        _containerLabel.FontColorOverride = hasBeaker
            ? Color.FromHex("#66EEAA")
            : Color.FromHex("#8BA0B0");
        _capacityLabel.Text = hasBeaker
            ? $"{state.OutputVolume:0.##}/{state.OutputMaxVolume:0.##}u"
            : "0/0u";
        _capacityBoxStyle.BorderColor = hasBeaker ? Color.FromHex("#2E996B") : Color.FromHex("#2A5E82");
        _capacityBoxStyle.BackgroundColor = hasBeaker ? Color.FromHex("#0F2A22") : Color.FromHex("#0A131D");
        _beakerPanelStyle.BorderColor = hasBeaker ? Color.FromHex("#2E996B") : Color.FromHex("#1A3A50");
        _beakerPanelStyle.BackgroundColor = hasBeaker ? Color.FromHex("#0E2028") : Color.FromHex("#0A131D");
        _ejectBeakerBtn.Disabled = !hasBeaker;
        _clearBeakerBtn.Disabled = !hasBeaker;

        ApplyServerDispenseAmount(state.DispenseAmount);
        UpdateAmountButtons();

        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = !string.IsNullOrWhiteSpace(state.StatusMessage);

        RebuildLabels(state);
        RebuildRecipes(state);
        RebuildBeakerContents(state);
        UpdateOverlayVisibility();
    }

    private void UpdateOverlayVisibility()
    {
        _recipesOverlay.Visible = _showRecipesOverlay;
        _recipesToggleBtn.Pressed = _showRecipesOverlay;
    }

    private void RebuildLabels(ChemDispenserUiState state)
    {
        _labelsWrap.RemoveAllChildren();
        var sorted = state.Inventory.OrderBy(i => i.ReagentLabel, StringComparer.OrdinalIgnoreCase).ToList();
        var hasBeaker = !string.IsNullOrEmpty(state.OutputContainerName);
        var maxQty = 100f;
        foreach (var entry in sorted)
        {
            if (entry.Quantity > maxQty)
                maxQty = entry.Quantity;
        }

        foreach (var item in sorted)
        {
            var loc = item.StorageLocationKey;
            var disabled = !_ejectMode && (!hasBeaker || item.Quantity <= 0f);
            var borderColor = _ejectMode ? Color.FromHex("#FF8A65") : item.Color;
            var fillRatio = Math.Clamp(item.Quantity / maxQty, 0f, 1f);

            var card = new ContentPanelContainer
            {
                MinWidth = 128,
                MaxWidth = 128,
                MinHeight = 36,
                MaxHeight = 36,
                RectClipContent = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = _ejectMode ? Color.FromHex("#241515") : Color.FromHex("#101B28"),
                    BorderColor = borderColor,
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 1,
                    ContentMarginRightOverride = 1,
                    ContentMarginTopOverride = 1,
                    ContentMarginBottomOverride = 1
                }
            };

            var cardLayout = new LayoutContainer
            {
                HorizontalExpand = true,
                VerticalExpand = true,
                RectClipContent = true
            };

            if (fillRatio > 0f)
            {
                var fillBar = new ContentPanelContainer
                {
                    MouseFilter = MouseFilterMode.Ignore,
                    PanelOverride = new StyleBoxFlat
                    {
                        BackgroundColor = _ejectMode
                            ? Color.FromHex("#FF8A6548")
                            : new Color(item.Color.R, item.Color.G, item.Color.B, 0.36f)
                    }
                };
                LayoutContainer.SetAnchorAndMarginPreset(fillBar, LayoutContainer.LayoutPreset.Wide);
                LayoutContainer.SetAnchorRight(fillBar, fillRatio);
                cardLayout.AddChild(fillBar);
            }

            var squareBtn = new ContentButton
            {
                HorizontalExpand = true,
                VerticalExpand = true,
                Borderless = true,
                Disabled = disabled,
                Text = item.ReagentLabel,
                ToolTip = _ejectMode
                    ? $"Eject {item.ReagentLabel} ({item.Quantity:0.#}u remaining)"
                    : $"Dispense {item.ReagentLabel} ({item.Quantity:0.#}u remaining)"
            };
            LayoutContainer.SetAnchorAndMarginPreset(squareBtn, LayoutContainer.LayoutPreset.Wide);
            squareBtn.Label.ClipText = true;
            squareBtn.Label.Margin = new Thickness(4, 2);
            squareBtn.OnPressed += _ =>
            {
                var action = _ejectMode ? ChemDispenserAction.EjectJug : ChemDispenserAction.Dispense;
                SendProgramMessage(new ChemDispenserActionMessage(action, loc));
            };

            cardLayout.AddChild(squareBtn);
            card.AddChild(cardLayout);
            _labelsWrap.AddChild(card);
        }
    }

    private void ApplyServerDispenseAmount(int serverAmount)
    {
        if (_hasPendingAmountSend)
            return;

        if (_timing.CurTime < _amountHoldUntil)
        {
            if (serverAmount != _localDispenseAmount)
                return;

            _amountHoldUntil = TimeSpan.Zero;
        }

        _localDispenseAmount = serverAmount;
    }

    private void UpdateAmountButtons()
    {
        foreach (var (amt, btn) in _amountButtons)
            btn.Pressed = amt == _localDispenseAmount;
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);

        if (_hasPendingAmountSend && _timing.CurTime >= _nextAmountSendTime)
        {
            _hasPendingAmountSend = false;
            _amountHoldUntil = _timing.CurTime + TimeSpan.FromSeconds(ServerHoldSeconds);
            SendProgramMessage(new ChemDispenserActionMessage(ChemDispenserAction.SetAmount, amount: _localDispenseAmount));
        }
    }

    protected override void ExitedTree()
    {
        if (_hasPendingAmountSend)
        {
            _hasPendingAmountSend = false;
            SendProgramMessage(new ChemDispenserActionMessage(ChemDispenserAction.SetAmount, amount: _localDispenseAmount));
        }

        base.ExitedTree();
    }

    protected override void MouseWheel(GUIMouseWheelEventArgs args)
    {
        base.MouseWheel(args);

        if (_showRecipesOverlay || _lastState == null || Math.Abs(args.Delta.Y) < 0.001f)
            return;

        var currentIdx = Array.IndexOf(Amounts, _localDispenseAmount);
        if (currentIdx < 0)
            currentIdx = 0;

        var nextIdx = args.Delta.Y > 0
            ? Math.Min(Amounts.Length - 1, currentIdx + 1)
            : Math.Max(0, currentIdx - 1);

        if (nextIdx != currentIdx)
        {
            _localDispenseAmount = Amounts[nextIdx];
            UpdateAmountButtons();
            _hasPendingAmountSend = true;
            _nextAmountSendTime = _timing.CurTime + TimeSpan.FromSeconds(ScrollDebounceSeconds);
            _amountHoldUntil = _timing.CurTime + TimeSpan.FromSeconds(ServerHoldSeconds);
        }

        args.Handle();
    }

    private void RebuildRecipes(ChemDispenserUiState state)
    {
        _recipesListBox.RemoveAllChildren();
        if (state.Recipes.Count == 0)
        {
            _recipesListBox.AddChild(new ContentLabel
            {
                Text = "No .chemrecipe files found. Use Recipe Creator to create one.",
                FontColorOverride = Color.FromHex("#8BA0B0")
            });
            return;
        }

        var hasBeaker = !string.IsNullOrEmpty(state.OutputContainerName);
        foreach (var recipe in state.Recipes)
        {
            var panel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#132436"),
                    BorderColor = Color.FromHex("#2A5E82"),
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
                SeparationOverride = 8,
                VerticalAlignment = VAlignment.Center
            };

            var stepsSummary = string.Join(", ", recipe.Steps.Select(s =>
                $"{(string.IsNullOrWhiteSpace(s.Label) ? s.ReagentId : s.Label)} {s.Amount}u"));
            var diskTag = recipe.FromDisk ? " [DISK]" : string.Empty;

            var info = new ContentLabel
            {
                Text = $"{recipe.RecipeName}{diskTag}\n{stepsSummary}",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#E0F7FA")
            };

            var runBtn = new ContentButton
            {
                Text = "Dispense Recipe",
                MinWidth = 110,
                Disabled = !hasBeaker
            };
            var path = recipe.FilePath;
            runBtn.OnPressed += _ => SendProgramMessage(new ChemDispenserActionMessage(ChemDispenserAction.ExecuteRecipe, path));

            row.AddChild(info);
            row.AddChild(runBtn);
            panel.AddChild(row);
            _recipesListBox.AddChild(panel);
        }
    }

    private void RebuildBeakerContents(ChemDispenserUiState state)
    {
        _beakerContentsBox.RemoveAllChildren();
        if (string.IsNullOrEmpty(state.OutputContainerName))
        {
            _beakerContentsBox.AddChild(new ContentLabel { Text = "No container loaded.", FontColorOverride = Color.FromHex("#8BA0B0") });
            return;
        }

        if (state.OutputReagents.Count == 0)
        {
            _beakerContentsBox.AddChild(new ContentLabel { Text = "Beaker inserted (empty).", FontColorOverride = Color.FromHex("#66EEAA") });
            return;
        }

        foreach (var r in state.OutputReagents)
        {
            var reagentColor = _proto.TryIndex<ReagentPrototype>(r.ReagentId, out var reagentProto)
                ? reagentProto.SubstanceColor
                : Color.FromHex("#4FC3F7");
            var fillRatio = state.OutputMaxVolume > 0f
                ? Math.Clamp(r.Quantity / state.OutputMaxVolume, 0f, 1f)
                : 0f;

            var rowCard = new ContentPanelContainer
            {
                HorizontalExpand = true,
                MinHeight = 24f,
                SetHeight = 24f,
                RectClipContent = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#0D1824"),
                    BorderColor = new Color(reagentColor.R, reagentColor.G, reagentColor.B, 0.55f),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 0,
                    ContentMarginRightOverride = 0,
                    ContentMarginTopOverride = 0,
                    ContentMarginBottomOverride = 0
                }
            };

            var rowLayout = new LayoutContainer
            {
                HorizontalExpand = true,
                VerticalExpand = true,
                RectClipContent = true
            };

            if (fillRatio > 0f)
            {
                var fillBar = new ContentPanelContainer
                {
                    MouseFilter = MouseFilterMode.Ignore,
                    PanelOverride = new StyleBoxFlat
                    {
                        BackgroundColor = new Color(reagentColor.R, reagentColor.G, reagentColor.B, 0.36f)
                    }
                };
                LayoutContainer.SetAnchorAndMarginPreset(fillBar, LayoutContainer.LayoutPreset.Wide);
                LayoutContainer.SetAnchorRight(fillBar, fillRatio);
                rowLayout.AddChild(fillBar);
            }

            var contentRow = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                VerticalExpand = true,
                Margin = new Thickness(6, 2),
                SeparationOverride = 6,
                VerticalAlignment = VAlignment.Center
            };
            LayoutContainer.SetAnchorAndMarginPreset(contentRow, LayoutContainer.LayoutPreset.Wide);

            contentRow.AddChild(new ContentLabel
            {
                Text = r.Name,
                HorizontalExpand = true,
                ClipText = true,
                FontColorOverride = Color.FromHex("#E0F7FA"),
                VerticalAlignment = VAlignment.Center
            });
            contentRow.AddChild(new ContentLabel
            {
                Text = $"{r.Quantity:0.##}u",
                FontColorOverride = Color.FromHex("#B8E6EE"),
                VerticalAlignment = VAlignment.Center
            });

            rowLayout.AddChild(contentRow);
            rowCard.AddChild(rowLayout);
            _beakerContentsBox.AddChild(rowCard);
        }
    }
}

/// <summary>
/// Client UI for <see cref="ChemRecipeCreatorProgramComponent"/>:
/// creates, edits, and deletes <c>.chemrecipe</c> files.
/// </summary>
public sealed class ChemRecipeCreatorUiControl : ProgramUiControl
{
    private const int MaxRecipeTextLength = 1024;
    private const int MaxRecipeSteps = 32;

    private readonly ContentLineEdit _recipeNameEdit;
    private readonly ContentLineEdit _importExportEdit;
    private readonly ContentLineEdit _reagentSearchEdit;
    private readonly ContentLineEdit _amountEdit;
    private readonly ContentWrapContainer _reagentPickerWrap;
    private readonly ContentBoxContainer _stepsBox;
    private readonly ContentBoxContainer _savedBox;
    private readonly ContentLabel _statusLabel;

    private readonly List<ChemRecipeStep> _draftSteps = new();
    private List<string> _allReagents = new();

    public ChemRecipeCreatorUiControl()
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

        _recipeNameEdit = new ContentLineEdit
        {
            PlaceHolder = "Recipe Name (e.g. Bicardine Mix)",
            HorizontalExpand = true
        };

        var saveBtn = new ContentButton { Text = "Save .chemrecipe" };
        saveBtn.OnPressed += _ =>
        {
            SendProgramMessage(new ChemRecipeCreatorActionMessage(
                ChemRecipeCreatorAction.SaveRecipe,
                recipeName: _recipeNameEdit.Text,
                steps: _draftSteps));
        };

        var backBtn = new ContentButton { Text = "Back to Dispenser" };
        backBtn.OnPressed += _ => SendProgramMessage(new ChemRecipeCreatorActionMessage(ChemRecipeCreatorAction.ReturnToDispenser));

        topBar.AddChild(_recipeNameEdit);
        topBar.AddChild(saveBtn);
        topBar.AddChild(backBtn);

        var importExportRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _importExportEdit = new ContentLineEdit
        {
            PlaceHolder = "Import/Export text (Name|Reagent:Amt;... max 1024 chars)",
            HorizontalExpand = true
        };
        _importExportEdit.OnTextChanged += args =>
        {
            if (args.Text.Length > MaxRecipeTextLength)
            {
                _importExportEdit.Text = args.Text[..MaxRecipeTextLength];
                if (_statusLabel != null)
                    _statusLabel.Text = $"Recipe text is limited to {MaxRecipeTextLength} characters.";
            }
        };

        var exportBtn = new ContentButton { Text = "Export", MinWidth = 65 };
        exportBtn.OnPressed += _ => ExportRecipeText();

        var importBtn = new ContentButton { Text = "Import", MinWidth = 65 };
        importBtn.OnPressed += _ => ImportRecipeText();

        importExportRow.AddChild(_importExportEdit);
        importExportRow.AddChild(exportBtn);
        importExportRow.AddChild(importBtn);

        var addRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _reagentSearchEdit = new ContentLineEdit
        {
            PlaceHolder = "Filter reagents...",
            HorizontalExpand = true
        };
        _reagentSearchEdit.OnTextChanged += _ => RebuildReagentPicker();

        _amountEdit = new ContentLineEdit
        {
            Text = "10",
            MinWidth = 60,
            PlaceHolder = "Amount"
        };

        addRow.AddChild(_reagentSearchEdit);
        addRow.AddChild(new ContentLabel { Text = "Amount (u):" });
        addRow.AddChild(_amountEdit);

        var pickerScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            MinHeight = 80,
            MaxHeight = 110
        };
        _reagentPickerWrap = new ContentWrapContainer
        {
            HorizontalExpand = true,
            HorizontalSeparation = 4,
            VerticalSeparation = 4
        };
        pickerScroll.AddChild(_reagentPickerWrap);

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
        leftCol.AddChild(new ContentLabel { Text = "Recipe Steps:", FontColorOverride = Color.FromHex("#00D4FF") });
        var stepsScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true, SizeFlagsStretchRatio = 1.0f };
        _stepsBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 3 };
        stepsScroll.AddChild(_stepsBox);
        leftCol.AddChild(stepsScroll);

        var rightCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            SeparationOverride = 4
        };
        rightCol.AddChild(new ContentLabel { Text = "Saved .chemrecipe Files:", FontColorOverride = Color.FromHex("#00D4FF") });
        var savedScroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true, SizeFlagsStretchRatio = 1.0f };
        _savedBox = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true, SeparationOverride = 3 };
        savedScroll.AddChild(_savedBox);
        rightCol.AddChild(savedScroll);

        split.AddChild(leftCol);
        split.AddChild(rightCol);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#88CCCC")
        };

        root.AddChild(topBar);
        root.AddChild(importExportRow);
        root.AddChild(addRow);
        root.AddChild(pickerScroll);
        root.AddChild(split);
        root.AddChild(_statusLabel);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ChemRecipeCreatorUiState state)
            return;

        _allReagents = state.AvailableReagentIds;
        _statusLabel.Text = state.StatusMessage;

        RebuildReagentPicker();
        RebuildSteps();
        RebuildSaved(state.SavedRecipes);
    }

    private void RebuildReagentPicker()
    {
        _reagentPickerWrap.RemoveAllChildren();
        var filter = _reagentSearchEdit.Text.Trim();
        var shown = 0;

        foreach (var rid in _allReagents)
        {
            if (!string.IsNullOrEmpty(filter) && !rid.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            var btn = new ContentButton { Text = $"+ {rid}" };
            var captured = rid;
            btn.OnPressed += _ =>
            {
                var amt = int.TryParse(_amountEdit.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? Math.Max(1, parsed)
                    : 10;
                _draftSteps.Add(new ChemRecipeStep(captured, captured, amt));
                RebuildSteps();
            };
            _reagentPickerWrap.AddChild(btn);
            shown++;
            if (shown >= 40)
                break;
        }
    }

    private void RebuildSteps()
    {
        _stepsBox.RemoveAllChildren();
        for (var i = 0; i < _draftSteps.Count; i++)
        {
            var step = _draftSteps[i];
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };
            row.AddChild(new ContentLabel
            {
                Text = $"{i + 1}. {step.ReagentId} x{step.Amount}u",
                HorizontalExpand = true
            });
            var idx = i;
            var remBtn = new ContentButton { Text = "X", MinWidth = 28 };
            remBtn.OnPressed += _ =>
            {
                if (idx >= 0 && idx < _draftSteps.Count)
                    _draftSteps.RemoveAt(idx);
                RebuildSteps();
            };
            row.AddChild(remBtn);
            _stepsBox.AddChild(row);
        }
    }

    private void RebuildSaved(List<ChemRecipeSummaryDto> saved)
    {
        _savedBox.RemoveAllChildren();
        foreach (var rec in saved)
        {
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };
            row.AddChild(new ContentLabel
            {
                Text = $"{rec.RecipeName} ({rec.Steps.Count} steps)",
                HorizontalExpand = true
            });

            var loadBtn = new ContentButton { Text = "Load" };
            loadBtn.OnPressed += _ =>
            {
                _recipeNameEdit.Text = rec.RecipeName;
                _draftSteps.Clear();
                _draftSteps.AddRange(rec.Steps.Select(s => new ChemRecipeStep(s.ReagentId, s.Label, s.Amount)));
                RebuildSteps();
            };

            var delBtn = new ContentButton { Text = "Del" };
            var path = rec.FilePath;
            delBtn.OnPressed += _ => SendProgramMessage(new ChemRecipeCreatorActionMessage(ChemRecipeCreatorAction.DeleteRecipe, filePath: path));

            row.AddChild(loadBtn);
            if (!rec.FromDisk)
                row.AddChild(delBtn);
            _savedBox.AddChild(row);
        }
    }

    private void ExportRecipeText()
    {
        if (_draftSteps.Count == 0)
        {
            _statusLabel.Text = "Add at least one step to export.";
            return;
        }

        var safeName = (_recipeNameEdit.Text ?? string.Empty).Trim()
            .Replace("|", " ")
            .Replace(";", " ");
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = "Recipe";
        if (safeName.Length > 64)
            safeName = safeName[..64];

        var stepsText = string.Join(";", _draftSteps.Take(MaxRecipeSteps).Select(s => $"{s.ReagentId}:{Math.Clamp(s.Amount, 1, 1000)}"));
        var exported = $"{safeName}|{stepsText}";

        if (exported.Length > MaxRecipeTextLength)
        {
            _statusLabel.Text = $"Export failed: recipe text ({exported.Length} chars) exceeds {MaxRecipeTextLength} character limit.";
            return;
        }

        _importExportEdit.Text = exported;
        _statusLabel.Text = $"Exported recipe text ({exported.Length}/{MaxRecipeTextLength} chars).";
    }

    private void ImportRecipeText()
    {
        var raw = (_importExportEdit.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            _statusLabel.Text = "Paste recipe text to import.";
            return;
        }

        if (raw.Length > MaxRecipeTextLength)
        {
            _statusLabel.Text = $"Import failed: text exceeds {MaxRecipeTextLength} character limit.";
            return;
        }

        var importedName = string.Empty;
        var stepsPart = raw;
        var pipeIdx = raw.IndexOf('|');
        if (pipeIdx >= 0)
        {
            importedName = raw[..pipeIdx].Trim();
            stepsPart = raw[(pipeIdx + 1)..];
        }

        var reagentLookup = _allReagents.ToDictionary(r => r, r => r, StringComparer.OrdinalIgnoreCase);
        var parsedSteps = new List<ChemRecipeStep>();
        var segments = stepsPart.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var seg in segments)
        {
            if (parsedSteps.Count >= MaxRecipeSteps)
                break;

            var trimmed = seg.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            var sepIdx = trimmed.LastIndexOf(':');
            if (sepIdx < 0)
                sepIdx = trimmed.LastIndexOf('=');
            if (sepIdx <= 0 || sepIdx >= trimmed.Length - 1)
            {
                _statusLabel.Text = $"Import failed: invalid step '{trimmed}'. Expected Reagent:Amount.";
                return;
            }

            var rawReagent = trimmed[..sepIdx].Trim();
            var rawAmount = trimmed[(sepIdx + 1)..].Trim();

            if (!int.TryParse(rawAmount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amt) || amt <= 0)
            {
                _statusLabel.Text = $"Import failed: invalid amount '{rawAmount}' for '{rawReagent}'.";
                return;
            }

            if (reagentLookup.Count > 0)
            {
                if (!reagentLookup.TryGetValue(rawReagent, out var canonicalId))
                {
                    _statusLabel.Text = $"Import failed: unknown reagent '{rawReagent}'.";
                    return;
                }

                rawReagent = canonicalId;
            }

            parsedSteps.Add(new ChemRecipeStep(rawReagent, rawReagent, Math.Clamp(amt, 1, 1000)));
        }

        if (parsedSteps.Count == 0)
        {
            _statusLabel.Text = "Import failed: no valid reagent steps found.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(importedName))
            _recipeNameEdit.Text = importedName.Length > 64 ? importedName[..64] : importedName;

        _draftSteps.Clear();
        _draftSteps.AddRange(parsedSteps);
        RebuildSteps();
        _statusLabel.Text = $"Imported {parsedSteps.Count} step(s).";
    }
}
