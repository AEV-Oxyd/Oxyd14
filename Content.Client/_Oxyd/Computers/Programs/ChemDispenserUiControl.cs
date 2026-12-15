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
    private static readonly int[] QuickAmounts = { 1, 5, 10, 15, 20, 30, 50, 100 };

    private readonly IPrototypeManager _proto;
    private readonly IClipboardManager _clipboard;

    private readonly ContentLineEdit _recipeNameEdit;
    private readonly ContentLineEdit _reagentSearchEdit;
    private readonly ContentWrapContainer _reagentPickerWrap;
    private readonly ContentLabel _planHeaderLabel;
    private readonly ContentBoxContainer _stepsBox;
    private readonly ContentLabel _statusLabel;

    // Overlay: Set Amount for clicked reagent
    private readonly ContentPanelContainer _amountOverlay;
    private readonly ContentLabel _amountOverlayTitle;
    private readonly ContentLineEdit _amountOverlayEdit;
    private string _pendingReagentId = string.Empty;
    private string _pendingReagentLabel = string.Empty;

    // Overlay: Import / Export recipe string
    private readonly ContentPanelContainer _importExportOverlay;
    private readonly ContentLabel _importExportTitle;
    private readonly ContentLabel _importExportHint;
    private readonly ContentLineEdit _importExportEdit;
    private readonly ContentButton _importExportCopyBtn;
    private readonly ContentButton _importExportPasteBtn;
    private readonly ContentButton _importExportConfirmBtn;
    private bool _importExportIsExport;

    // Overlay: Saved .chemrecipe files (Load / Check / View)
    private readonly ContentPanelContainer _savedRecipesOverlay;
    private readonly ContentBoxContainer _savedBox;

    private readonly List<ChemRecipeStep> _draftSteps = new();
    private List<ChemDispenserInventoryItemDto> _availableCartridges = new();

    public ChemRecipeCreatorUiControl()
    {
        _proto = IoCManager.Resolve<IPrototypeManager>();
        _clipboard = IoCManager.Resolve<IClipboardManager>();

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

        // -----------------------------------------------------------------
        // TOP BAR: Recipe Name + Recipes + Import + Export + Save + Back
        // -----------------------------------------------------------------
        var topBar = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _recipeNameEdit = new ContentLineEdit
        {
            Name = "ChemRecipeNameEdit",
            PlaceHolder = "Recipe Name (e.g. Bicardine Mix)",
            HorizontalExpand = true
        };

        var recipesBtn = new ContentButton { Name = "ChemRecipeLoadViewBtn", Text = "Recipes", MinWidth = 72 };
        recipesBtn.OnPressed += _ => ShowSavedRecipesOverlay();

        var importBtn = new ContentButton { Name = "ChemRecipeImportBtn", Text = "Import", MinWidth = 62 };
        importBtn.OnPressed += _ => OpenImportOverlay();

        var exportBtn = new ContentButton { Name = "ChemRecipeExportBtn", Text = "Export", MinWidth = 62 };
        exportBtn.OnPressed += _ => OpenExportOverlay();

        var saveBtn = new ContentButton { Name = "ChemRecipeSaveBtn", Text = "Save", MinWidth = 58 };
        saveBtn.OnPressed += _ =>
        {
            SendProgramMessage(new ChemRecipeCreatorActionMessage(
                ChemRecipeCreatorAction.SaveRecipe,
                recipeName: _recipeNameEdit.Text,
                steps: _draftSteps));
        };

        var backBtn = new ContentButton { Name = "ChemRecipeBackBtn", Text = "Dispenser", MinWidth = 80 };
        backBtn.OnPressed += _ => SendProgramMessage(new ChemRecipeCreatorActionMessage(ChemRecipeCreatorAction.ReturnToDispenser));

        topBar.AddChild(_recipeNameEdit);
        topBar.AddChild(recipesBtn);
        topBar.AddChild(importBtn);
        topBar.AddChild(exportBtn);
        topBar.AddChild(saveBtn);
        topBar.AddChild(backBtn);

        // -----------------------------------------------------------------
        // AVAILABLE REAGENTS (DISPENSER CARTRIDGES ONLY)
        // -----------------------------------------------------------------
        var reagentsCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0B1420"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        var reagentsCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        var reagentsHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8,
            VerticalAlignment = VAlignment.Center
        };
        reagentsHeader.AddChild(new ContentLabel
        {
            Text = "AVAILABLE CARTRIDGES (CLICK TO ADD)",
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#00D4FF")
        });

        _reagentSearchEdit = new ContentLineEdit
        {
            Name = "ChemRecipeReagentSearchEdit",
            PlaceHolder = "Filter cartridges...",
            MinWidth = 150,
            MaxWidth = 210
        };
        _reagentSearchEdit.OnTextChanged += _ => RebuildReagentPicker();
        reagentsHeader.AddChild(_reagentSearchEdit);

        var pickerScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            MinHeight = 82,
            MaxHeight = 148,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _reagentPickerWrap = new ContentWrapContainer
        {
            Name = "ChemRecipeReagentPickerWrap",
            HorizontalExpand = true,
            HorizontalSeparation = 6,
            VerticalSeparation = 6
        };
        pickerScroll.AddChild(_reagentPickerWrap);

        reagentsCol.AddChild(reagentsHeader);
        reagentsCol.AddChild(pickerScroll);
        reagentsCard.AddChild(reagentsCol);

        // -----------------------------------------------------------------
        // BOTTOM SECTION: DEDICATED RECIPE PLAN
        // -----------------------------------------------------------------
        var planCard = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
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

        var planCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var planHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };
        _planHeaderLabel = new ContentLabel
        {
            Name = "ChemRecipePlanHeaderLabel",
            Text = "RECIPE PLAN (0 steps · 0u)",
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#00D4FF")
        };
        var clearPlanBtn = new ContentButton { Name = "ChemRecipeClearPlanBtn", Text = "Clear Plan", MinWidth = 82 };
        clearPlanBtn.OnPressed += _ =>
        {
            _draftSteps.Clear();
            RebuildSteps();
        };
        planHeaderRow.AddChild(_planHeaderLabel);
        planHeaderRow.AddChild(clearPlanBtn);

        var stepsScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _stepsBox = new ContentBoxContainer
        {
            Name = "ChemRecipePlanStepsBox",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        stepsScroll.AddChild(_stepsBox);

        planCol.AddChild(planHeaderRow);
        planCol.AddChild(stepsScroll);
        planCard.AddChild(planCol);

        _statusLabel = new ContentLabel
        {
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#88CCCC")
        };

        root.AddChild(topBar);
        root.AddChild(reagentsCard);
        root.AddChild(planCard);
        root.AddChild(_statusLabel);

        // -----------------------------------------------------------------
        // OVERLAY 1: SET AMOUNT FORM (CLICKED REAGENT)
        // -----------------------------------------------------------------
        _amountOverlay = CreateModalBackdrop("ChemRecipeAmountOverlay");
        var amountCard = CreateModalCard(320f, 380f, 240f);
        var amountCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        _amountOverlayTitle = new ContentLabel
        {
            Name = "ChemRecipeAmountOverlayTitle",
            Text = "ADD REAGENT",
            FontColorOverride = Color.FromHex("#88EEFF"),
            HorizontalExpand = true
        };

        _amountOverlayEdit = new ContentLineEdit
        {
            Name = "ChemRecipeAmountInput",
            Text = "10",
            PlaceHolder = "1 - 1000",
            HorizontalExpand = true
        };
        _amountOverlayEdit.OnTextEntered += _ => ConfirmAddPendingReagent();

        var quickWrap = new ContentWrapContainer
        {
            HorizontalExpand = true,
            HorizontalSeparation = 5,
            VerticalSeparation = 5
        };
        foreach (var preset in QuickAmounts)
        {
            var capturedAmt = preset;
            var presetBtn = new ContentButton
            {
                Text = $"{preset}u",
                MinWidth = 56,
                SetWidth = 56,
                SetHeight = 26
            };
            presetBtn.OnPressed += _ =>
            {
                _amountOverlayEdit.Text = capturedAmt.ToString(CultureInfo.InvariantCulture);
                ConfirmAddPendingReagent();
            };
            quickWrap.AddChild(presetBtn);
        }

        var customAmtRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };
        customAmtRow.AddChild(new ContentLabel
        {
            Text = "Custom (u):",
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#B8E0EE")
        });
        customAmtRow.AddChild(_amountOverlayEdit);

        var amountBtnRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        var addStepBtn = new ContentButton { Name = "ChemRecipeAmountConfirmBtn", Text = "Add Step", HorizontalExpand = true, MinHeight = 26 };
        addStepBtn.OnPressed += _ => ConfirmAddPendingReagent();
        var cancelAmtBtn = new ContentButton { Name = "ChemRecipeAmountCancelBtn", Text = "Cancel", MinWidth = 80, MinHeight = 26 };
        cancelAmtBtn.OnPressed += _ => CloseAllOverlays();
        amountBtnRow.AddChild(addStepBtn);
        amountBtnRow.AddChild(cancelAmtBtn);

        amountCol.AddChild(_amountOverlayTitle);
        amountCol.AddChild(quickWrap);
        amountCol.AddChild(customAmtRow);
        amountCol.AddChild(amountBtnRow);
        amountCard.AddChild(amountCol);
        _amountOverlay.AddChild(amountCard);

        // -----------------------------------------------------------------
        // OVERLAY 2: IMPORT / EXPORT RECIPE STRING
        // -----------------------------------------------------------------
        _importExportOverlay = CreateModalBackdrop("ChemRecipeImportExportOverlay");
        var ieCard = CreateModalCard(420f, 520f, 240f);
        var ieCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        _importExportTitle = new ContentLabel
        {
            Name = "ChemRecipeImportExportTitle",
            Text = "IMPORT / EXPORT RECIPE",
            FontColorOverride = Color.FromHex("#88EEFF"),
            HorizontalExpand = true
        };
        _importExportHint = new ContentLabel
        {
            Text = "Format: Name|Reagent:Amt;Reagent2:Amt",
            FontColorOverride = Color.FromHex("#B8E0EE"),
            WordWrap = true
        };
        _importExportEdit = new ContentLineEdit
        {
            Name = "ChemRecipeImportExportInput",
            PlaceHolder = "Name|Reagent:Amt;... (max 1024 chars)",
            HorizontalExpand = true
        };
        _importExportEdit.OnTextChanged += args =>
        {
            if (args.Text.Length > MaxRecipeTextLength)
            {
                _importExportEdit.Text = args.Text[..MaxRecipeTextLength];
                _statusLabel.Text = $"Recipe text is limited to {MaxRecipeTextLength} characters.";
            }
        };
        _importExportEdit.OnTextEntered += _ =>
        {
            if (!_importExportIsExport)
                ImportRecipeText();
        };

        var ieBtnRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _importExportCopyBtn = new ContentButton { Name = "ChemRecipeOverlayCopyBtn", Text = "Copy", MinWidth = 78, MinHeight = 26 };
        _importExportCopyBtn.OnPressed += _ =>
        {
            if (!string.IsNullOrEmpty(_importExportEdit.Text))
            {
                _clipboard.SetText(_importExportEdit.Text);
                _statusLabel.Text = "Copied recipe string to clipboard.";
            }
        };

        _importExportPasteBtn = new ContentButton { Name = "ChemRecipeOverlayPasteBtn", Text = "Paste", MinWidth = 78, MinHeight = 26 };
        _importExportPasteBtn.OnPressed += _ => PasteIntoImportField();

        _importExportConfirmBtn = new ContentButton { Name = "ChemRecipeOverlayImportConfirmBtn", Text = "Import", HorizontalExpand = true, MinHeight = 26 };
        _importExportConfirmBtn.OnPressed += _ => ImportRecipeText();

        var ieCloseBtn = new ContentButton { Name = "ChemRecipeOverlayCloseBtn", Text = "Close", MinWidth = 78, MinHeight = 26 };
        ieCloseBtn.OnPressed += _ => CloseAllOverlays();

        ieBtnRow.AddChild(_importExportCopyBtn);
        ieBtnRow.AddChild(_importExportPasteBtn);
        ieBtnRow.AddChild(_importExportConfirmBtn);
        ieBtnRow.AddChild(ieCloseBtn);

        ieCol.AddChild(_importExportTitle);
        ieCol.AddChild(_importExportHint);
        ieCol.AddChild(_importExportEdit);
        ieCol.AddChild(ieBtnRow);
        ieCard.AddChild(ieCol);
        _importExportOverlay.AddChild(ieCard);

        // -----------------------------------------------------------------
        // OVERLAY 3: SAVED RECIPES (LOAD / CHECK / VIEW)
        // -----------------------------------------------------------------
        _savedRecipesOverlay = CreateModalBackdrop("ChemRecipeSavedOverlay");
        var savedCard = CreateModalCard(440f, 560f, 380f);
        var savedCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };

        var savedHeader = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            VerticalAlignment = VAlignment.Center
        };
        savedHeader.AddChild(new ContentLabel
        {
            Text = "SAVED .CHEMRECIPE FILES",
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#88EEFF")
        });
        var savedCloseBtn = new ContentButton { Name = "ChemRecipeSavedCloseBtn", Text = "Close", MinWidth = 74 };
        savedCloseBtn.OnPressed += _ => CloseAllOverlays();
        savedHeader.AddChild(savedCloseBtn);

        var savedScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _savedBox = new ContentBoxContainer
        {
            Name = "ChemRecipeSavedListBox",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 5
        };
        savedScroll.AddChild(_savedBox);

        savedCol.AddChild(savedHeader);
        savedCol.AddChild(savedScroll);
        savedCard.AddChild(savedCol);
        _savedRecipesOverlay.AddChild(savedCard);

        rootLayout.AddChild(root);
        rootLayout.AddChild(_amountOverlay);
        rootLayout.AddChild(_importExportOverlay);
        rootLayout.AddChild(_savedRecipesOverlay);
        AddChild(rootLayout);
    }

    private static ContentPanelContainer CreateModalBackdrop(string name)
    {
        var panel = new ContentPanelContainer
        {
            Name = name,
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A101AE8")
            }
        };
        LayoutContainer.SetAnchorAndMarginPreset(panel, LayoutContainer.LayoutPreset.Wide);
        return panel;
    }

    private static ContentPanelContainer CreateModalCard(float minWidth, float maxWidth, float maxHeight)
    {
        return new ContentPanelContainer
        {
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MinWidth = minWidth,
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1A26"),
                BorderColor = OxydComputerTheme.AccentCyan,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 14,
                ContentMarginRightOverride = 14,
                ContentMarginTopOverride = 12,
                ContentMarginBottomOverride = 12
            }
        };
    }

    private void CloseAllOverlays()
    {
        _amountOverlay.Visible = false;
        _importExportOverlay.Visible = false;
        _savedRecipesOverlay.Visible = false;
    }

    private void OpenAmountOverlay(string reagentId, string label, Color color)
    {
        CloseAllOverlays();
        _pendingReagentId = reagentId;
        _pendingReagentLabel = label;
        _amountOverlayTitle.Text = $"ADD REAGENT: {label}";
        _amountOverlayTitle.FontColorOverride = color;
        _amountOverlayEdit.Text = "10";
        _amountOverlay.Visible = true;
    }

    private void ConfirmAddPendingReagent()
    {
        if (string.IsNullOrWhiteSpace(_pendingReagentId))
        {
            CloseAllOverlays();
            return;
        }

        if (_draftSteps.Count >= MaxRecipeSteps)
        {
            _statusLabel.Text = $"Recipe is limited to {MaxRecipeSteps} steps.";
            CloseAllOverlays();
            return;
        }

        if (!int.TryParse(_amountOverlayEdit.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
        {
            _statusLabel.Text = "Enter a valid positive integer amount (1-1000).";
            return;
        }

        var amt = Math.Clamp(parsed, 1, 1000);
        _draftSteps.Add(new ChemRecipeStep(_pendingReagentId, _pendingReagentLabel, amt));
        RebuildSteps();
        CloseAllOverlays();
    }

    private void OpenExportOverlay()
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

        CloseAllOverlays();
        _importExportIsExport = true;
        _importExportTitle.Text = "EXPORT RECIPE STRING";
        _importExportHint.Text = $"Copy this recipe string ({exported.Length}/{MaxRecipeTextLength} chars):";
        _importExportEdit.Text = exported;
        _importExportCopyBtn.Visible = true;
        _importExportPasteBtn.Visible = false;
        _importExportConfirmBtn.Visible = false;
        _importExportOverlay.Visible = true;
    }

    private void OpenImportOverlay()
    {
        CloseAllOverlays();
        _importExportIsExport = false;
        _importExportTitle.Text = "IMPORT RECIPE STRING";
        _importExportHint.Text = "Paste a recipe string (Name|Reagent:Amt;Reagent2:Amt):";
        _importExportEdit.Text = string.Empty;
        _importExportCopyBtn.Visible = false;
        _importExportPasteBtn.Visible = true;
        _importExportConfirmBtn.Visible = true;
        _importExportOverlay.Visible = true;
    }

    private async void PasteIntoImportField()
    {
        var clipText = await _clipboard.GetText();
        if (Disposed || string.IsNullOrEmpty(clipText))
            return;

        var filtered = new string(clipText.Where(c => !char.IsControl(c)).ToArray());
        if (filtered.Length > MaxRecipeTextLength)
            filtered = filtered[..MaxRecipeTextLength];
        _importExportEdit.Text = filtered;
    }

    private void ShowSavedRecipesOverlay()
    {
        CloseAllOverlays();
        _savedRecipesOverlay.Visible = true;
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not ChemRecipeCreatorUiState state)
            return;

        _availableCartridges = state.AvailableCartridges;
        _statusLabel.Text = state.StatusMessage;

        RebuildReagentPicker();
        RebuildSteps();
        RebuildSaved(state.SavedRecipes);
    }

    private void RebuildReagentPicker()
    {
        _reagentPickerWrap.RemoveAllChildren();
        var filter = _reagentSearchEdit.Text.Trim();

        // Deduplicate by ReagentId (summing available units across cartridges) and sort alphabetically.
        var grouped = new Dictionary<string, (string Label, float Qty, Color Color)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _availableCartridges)
        {
            if (string.IsNullOrWhiteSpace(item.ReagentId))
                continue;

            var label = string.IsNullOrWhiteSpace(item.ReagentLabel) ? item.ReagentId : item.ReagentLabel;
            if (grouped.TryGetValue(item.ReagentId, out var existing))
            {
                grouped[item.ReagentId] = (existing.Label, existing.Qty + item.Quantity, existing.Color);
            }
            else
            {
                grouped[item.ReagentId] = (label, item.Quantity, item.Color);
            }
        }

        if (grouped.Count == 0)
        {
            _reagentPickerWrap.AddChild(new ContentLabel
            {
                Text = "No cartridges detected in dispenser.",
                FontColorOverride = Color.FromHex("#8BA0B0")
            });
            return;
        }

        var sorted = grouped
            .OrderBy(kv => kv.Value.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var shown = 0;
        foreach (var (reagentId, info) in sorted)
        {
            if (!string.IsNullOrEmpty(filter) &&
                !info.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !reagentId.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var card = new ContentPanelContainer
            {
                MinWidth = 124,
                MaxWidth = 124,
                MinHeight = 32,
                MaxHeight = 32,
                RectClipContent = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = new Color(info.Color.R, info.Color.G, info.Color.B, 0.22f),
                    BorderColor = info.Color,
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 1,
                    ContentMarginRightOverride = 1,
                    ContentMarginTopOverride = 1,
                    ContentMarginBottomOverride = 1
                }
            };

            var capturedId = reagentId;
            var capturedLabel = info.Label;
            var capturedColor = info.Color;
            var btn = new ContentButton
            {
                Name = $"ChemRecipeReagentBtn_{reagentId}",
                HorizontalExpand = true,
                VerticalExpand = true,
                Borderless = true,
                Text = info.Label,
                ToolTip = $"{info.Label} ({info.Qty:0.#}u in dispenser)"
            };
            btn.Label.ClipText = true;
            btn.Label.Margin = new Thickness(4, 2);
            btn.OnPressed += _ => OpenAmountOverlay(capturedId, capturedLabel, capturedColor);

            card.AddChild(btn);
            _reagentPickerWrap.AddChild(card);
            shown++;
        }

        if (shown == 0)
        {
            _reagentPickerWrap.AddChild(new ContentLabel
            {
                Text = "No matching cartridges found.",
                FontColorOverride = Color.FromHex("#8BA0B0")
            });
        }
    }

    private void RebuildSteps()
    {
        _stepsBox.RemoveAllChildren();
        var totalUnits = _draftSteps.Sum(s => s.Amount);
        _planHeaderLabel.Text = $"RECIPE PLAN ({_draftSteps.Count} step{(_draftSteps.Count == 1 ? string.Empty : "s")} · {totalUnits}u total)";

        if (_draftSteps.Count == 0)
        {
            _stepsBox.AddChild(new ContentLabel
            {
                Text = "No steps added yet. Click an available cartridge above to add a reagent step.",
                FontColorOverride = Color.FromHex("#8BA0B0")
            });
            return;
        }

        for (var i = 0; i < _draftSteps.Count; i++)
        {
            var step = _draftSteps[i];
            var reagentColor = ResolveReagentColor(step.ReagentId);
            var displayName = ResolveReagentName(step.ReagentId, step.Label);

            var rowPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#101D2B"),
                    BorderColor = new Color(reagentColor.R, reagentColor.G, reagentColor.B, 0.7f),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 8,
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

            var swatch = new ContentPanelContainer
            {
                MinWidth = 10,
                MaxWidth = 10,
                MinHeight = 16,
                MaxHeight = 16,
                VerticalAlignment = VAlignment.Center,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = reagentColor
                }
            };

            row.AddChild(swatch);
            row.AddChild(new ContentLabel
            {
                Text = $"{i + 1}. {displayName}",
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#E0F7FA")
            });
            row.AddChild(new ContentLabel
            {
                Text = $"{step.Amount}u",
                MinWidth = 48,
                TextAlignment = HAlignment.Right,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#88EEFF")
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

            rowPanel.AddChild(row);
            _stepsBox.AddChild(rowPanel);
        }
    }

    private Color ResolveReagentColor(string reagentId)
    {
        foreach (var item in _availableCartridges)
        {
            if (string.Equals(item.ReagentId, reagentId, StringComparison.OrdinalIgnoreCase))
                return item.Color;
        }

        if (_proto.TryIndex<ReagentPrototype>(reagentId, out var rProto))
            return rProto.SubstanceColor;

        return Color.FromHex("#4FC3F7");
    }

    private string ResolveReagentName(string reagentId, string fallbackLabel)
    {
        if (!string.IsNullOrWhiteSpace(fallbackLabel) &&
            !string.Equals(fallbackLabel, reagentId, StringComparison.OrdinalIgnoreCase))
            return fallbackLabel;

        if (_proto.TryIndex<ReagentPrototype>(reagentId, out var rProto))
            return rProto.LocalizedName;

        return string.IsNullOrWhiteSpace(fallbackLabel) ? reagentId : fallbackLabel;
    }

    private void RebuildSaved(List<ChemRecipeSummaryDto> saved)
    {
        _savedBox.RemoveAllChildren();
        if (saved.Count == 0)
        {
            _savedBox.AddChild(new ContentLabel
            {
                Text = "No saved .chemrecipe files found.",
                FontColorOverride = Color.FromHex("#8BA0B0")
            });
            return;
        }

        foreach (var rec in saved)
        {
            var card = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#132436"),
                    BorderColor = Color.FromHex("#2A5E82"),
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
                SeparationOverride = 6,
                VerticalAlignment = VAlignment.Center
            };

            var totalUnits = rec.Steps.Sum(s => s.Amount);
            var diskTag = rec.FromDisk ? " [DISK]" : string.Empty;
            var stepsSummary = string.Join(", ", rec.Steps.Select(s =>
                $"{ResolveReagentName(s.ReagentId, s.Label)} {s.Amount}u"));

            var infoCol = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 2
            };
            infoCol.AddChild(new ContentLabel
            {
                Text = $"{rec.RecipeName}{diskTag} ({rec.Steps.Count} steps · {totalUnits}u)",
                FontColorOverride = Color.FromHex("#E0F7FA")
            });
            infoCol.AddChild(new ContentLabel
            {
                Text = stepsSummary,
                FontColorOverride = Color.FromHex("#9CC4D8"),
                WordWrap = true
            });

            var capturedRec = rec;
            var loadBtn = new ContentButton { Text = "Load", MinWidth = 58 };
            loadBtn.OnPressed += _ =>
            {
                _recipeNameEdit.Text = capturedRec.RecipeName;
                _draftSteps.Clear();
                _draftSteps.AddRange(capturedRec.Steps.Select(s => new ChemRecipeStep(s.ReagentId, s.Label, s.Amount)));
                RebuildSteps();
                CloseAllOverlays();
            };

            row.AddChild(infoCol);
            row.AddChild(loadBtn);

            if (!rec.FromDisk)
            {
                var delBtn = new ContentButton { Text = "Del", MinWidth = 48 };
                var path = rec.FilePath;
                delBtn.OnPressed += _ => SendProgramMessage(new ChemRecipeCreatorActionMessage(ChemRecipeCreatorAction.DeleteRecipe, filePath: path));
                row.AddChild(delBtn);
            }

            card.AddChild(row);
            _savedBox.AddChild(card);
        }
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

        var reagentLookup = _proto.EnumeratePrototypes<ReagentPrototype>()
            .ToDictionary(p => p.ID, p => p, StringComparer.OrdinalIgnoreCase);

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

            var label = rawReagent;
            if (reagentLookup.Count > 0)
            {
                if (!reagentLookup.TryGetValue(rawReagent, out var rProto))
                {
                    _statusLabel.Text = $"Import failed: unknown reagent '{rawReagent}'.";
                    return;
                }

                rawReagent = rProto.ID;
                label = rProto.LocalizedName;
            }

            parsedSteps.Add(new ChemRecipeStep(rawReagent, label, Math.Clamp(amt, 1, 1000)));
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
        CloseAllOverlays();
        _statusLabel.Text = $"Imported {parsedSteps.Count} step(s).";
    }
}
