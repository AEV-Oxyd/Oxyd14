using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.Lathe;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Lathe;
using Content.Shared.Lathe.Prototypes;
using Content.Shared.Materials;
using Content.Shared.Research.Prototypes;
using Content.Shared.Stacks;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Autolathe Control UI (via DeviceLink + HDD <c>.lathe</c> blueprints in memory).
/// </summary>
public sealed class LatheControlUiControl : ProgramUiControl
{
    private const int MaxExpandedRecipes = 8;
    private const float EstimatedRecipeCardHeight = 58f;
    private const float BaseChromeHeight = 372f;
    private const float MinExpandedWindowHeight = 640f;

    public float DesiredExpandedWindowHeight { get; private set; } = MinExpandedWindowHeight;

    private readonly IPrototypeManager _proto;
    private readonly IComponentFactory _compFactory;
    private readonly IGameTiming _timing;
    private readonly SpriteSystem _sprite;
    private readonly LatheSystem _lathe;
    private readonly SharedStackSystem _stack;

    private readonly ContentTextureRect _printingIcon;
    private readonly ContentLabel _printingNameLabel;
    private readonly ContentProgressBar _progressBar;
    private readonly ContentLabel _printingUsageLabel;
    private readonly ContentWrapContainer _printingUsageContainer;
    private readonly ContentButton _cancelQueueBtn;
    private readonly ContentLabel _queueHeaderLabel;
    private readonly ContentScrollContainer _queueScroll;
    private readonly ContentBoxContainer _queueContainer;

    private readonly ContentWrapContainer _materialsContainer;
    private readonly ContentPanelContainer _researchBar;
    private readonly ContentLabel _researchServerLabel;
    private readonly ContentButton _researchServerBtn;
    private readonly ContentButton _researchDisconnectBtn;
    private readonly ContentPanelContainer _serverOverlay;
    private readonly ContentBoxContainer _serverOverlayList;
    private readonly ContentLabel _serverOverlayEmptyLabel;
    private readonly ContentButton _serverOverlayDisconnectBtn;
    private readonly ContentPanelContainer _diskBar;
    private readonly ContentLabel _diskLabel;
    private readonly ContentButton _importDiskBtn;
    private readonly ContentButton _ejectDiskBtn;
    private readonly ContentLineEdit _searchInput;
    private readonly ContentDropdown _categoryDropdown;
    private readonly ContentLabel _blueprintCountLabel;
    private readonly ContentRecyclerView _recipeRecycler;

    private readonly Dictionary<string, int> _ejectSelectionByMaterial = new(StringComparer.OrdinalIgnoreCase);

    private LatheControlUiState? _lastState;
    private TimeSpan? _productionStartTime;
    private TimeSpan? _productionLength;
    private bool _isPrinting;
    private bool _showServerOverlay;
    private bool _openOverlayOnDisconnect;
    private string _selectedCategoryId = string.Empty;
    private string _categoryOptionsSignature = string.Empty;

    public LatheControlUiControl()
    {
        _proto = IoCManager.Resolve<IPrototypeManager>();
        _compFactory = IoCManager.Resolve<IComponentFactory>();
        _timing = IoCManager.Resolve<IGameTiming>();
        var entSys = IoCManager.Resolve<IEntitySystemManager>();
        _sprite = entSys.GetEntitySystem<SpriteSystem>();
        _lathe = entSys.GetEntitySystem<LatheSystem>();
        _stack = entSys.GetEntitySystem<SharedStackSystem>();

        HorizontalExpand = true;
        VerticalExpand = true;

        var rootLayout = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true
        };

        var dropdownOverlay = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        };

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6
        };

        _researchBar = new ContentPanelContainer
        {
            Name = "LatheResearchServerBar",
            HorizontalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#111726"),
                BorderColor = Color.FromHex("#7B3FA0"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };

        var researchRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _researchServerLabel = new ContentLabel
        {
            Name = "LatheResearchServerLabel",
            Text = "R&D: Disconnected",
            FontColorOverride = Color.FromHex("#D6A8FF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            WordWrap = false,
            ClipText = true
        };

        _researchServerBtn = new ContentButton
        {
            Name = "LatheSelectServerBtn",
            Text = "R&D Server",
            MinWidth = 96,
            MinHeight = 24
        };
        _researchServerBtn.OnPressed += _ =>
        {
            _showServerOverlay = true;
            if (_lastState != null)
                UpdateResearchServerOverlay(_lastState);
        };

        _researchDisconnectBtn = new ContentButton
        {
            Name = "LatheDisconnectServerBtn",
            Text = "Disconnect",
            MinWidth = 88,
            MinHeight = 24,
            Visible = false
        };
        _researchDisconnectBtn.OnPressed += _ =>
        {
            _openOverlayOnDisconnect = true;
            SendProgramMessage(new LatheControlActionMessage(LatheControlAction.DisconnectServer));
        };

        researchRow.AddChild(_researchServerLabel);
        researchRow.AddChild(_researchServerBtn);
        researchRow.AddChild(_researchDisconnectBtn);
        _researchBar.AddChild(researchRow);
        root.AddChild(_researchBar);

        var printQueueBox = new ContentPanelContainer
        {
            Name = "LathePrintQueueBox",
            HorizontalExpand = true,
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

        var pqInner = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        var printingRow = new ContentBoxContainer
        {
            Name = "LatheCurrentPrintingRow",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        _printingIcon = new ContentTextureRect
        {
            Name = "LatheCurrentPrintingIcon",
            DisplaySize = new Vector2(96, 96),
            MinSize = new Vector2(96, 96)
        };

        var printingInfo = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 2
        };

        _printingNameLabel = new ContentLabel
        {
            Name = "LatheCurrentPrintingName",
            Text = "Standby — Not Printing",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00D4FF")
        };

        _progressBar = new ContentProgressBar
        {
            Name = "LatheProgressBar",
            Value = 0f,
            OverlayText = "Idle"
        };

        var printingUsageRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 5
        };

        _printingUsageLabel = new ContentLabel
        {
            Name = "LatheCurrentUsageLabel",
            Text = "Resource usage: ---",
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#9AB8C8")
        };

        _printingUsageContainer = new ContentWrapContainer
        {
            Name = "LatheCurrentUsageIcons",
            HorizontalExpand = true,
            HorizontalSeparation = 4,
            VerticalSeparation = 2,
            Visible = false
        };

        printingUsageRow.AddChild(_printingUsageLabel);
        printingUsageRow.AddChild(_printingUsageContainer);

        printingInfo.AddChild(_printingNameLabel);
        printingInfo.AddChild(_progressBar);
        printingInfo.AddChild(printingUsageRow);

        _cancelQueueBtn = new ContentButton
        {
            Name = "LatheCancelQueueButton",
            Text = "Cancel",
            MinWidth = 64,
            VerticalAlignment = VAlignment.Center,
            Disabled = true
        };
        _cancelQueueBtn.OnPressed += _ => SendProgramMessage(new LatheControlActionMessage(LatheControlAction.CancelAll));

        printingRow.AddChild(_printingIcon);
        printingRow.AddChild(printingInfo);
        printingRow.AddChild(_cancelQueueBtn);

        var queueRow = new ContentBoxContainer
        {
            Name = "LatheQueueRow",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            Margin = new Thickness(0, 2, 0, 0)
        };

        _queueHeaderLabel = new ContentLabel
        {
            Name = "LatheQueueHeader",
            Text = "Queue: Empty",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Pass,
            FontColorOverride = Color.FromHex("#88CCCC")
        };

        _queueScroll = new ContentScrollContainer
        {
            Name = "LatheQueueScroll",
            HorizontalExpand = true,
            HScrollEnabled = true,
            VScrollEnabled = false,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Pass,
            MinHeight = 28f,
            MaxHeight = 32f,
            Visible = false
        };
        _queueContainer = new ContentBoxContainer
        {
            Name = "LatheQueueContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            VerticalAlignment = VAlignment.Center,
            MouseFilter = MouseFilterMode.Pass,
            SeparationOverride = 6
        };
        _queueScroll.AddChild(_queueContainer);

        queueRow.AddChild(_queueHeaderLabel);
        queueRow.AddChild(_queueScroll);

        pqInner.AddChild(printingRow);
        pqInner.AddChild(queueRow);
        printQueueBox.AddChild(pqInner);
        root.AddChild(printQueueBox);

        var matPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            MinHeight = 56f,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0B141E"),
                BorderColor = Color.FromHex("#1A3B50"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };

        _materialsContainer = new ContentWrapContainer
        {
            Name = "LatheMaterialsContainer",
            HorizontalSeparation = 6,
            VerticalSeparation = 6
        };
        matPanel.AddChild(_materialsContainer);
        root.AddChild(matPanel);

        _diskBar = new ContentPanelContainer
        {
            Name = "LatheDiskBar",
            HorizontalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#112330"),
                BorderColor = Color.FromHex("#2E7A8F"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };

        var diskRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };

        _diskLabel = new ContentLabel
        {
            Name = "LatheDiskLabel",
            Text = "Disk: None",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#88EEFF"),
            VerticalAlignment = VAlignment.Center
        };

        _importDiskBtn = new ContentButton
        {
            Name = "LatheSaveDiskButton",
            Text = "Save Unencrypted",
            MinWidth = 116,
            Visible = false
        };
        _importDiskBtn.OnPressed += _ => SendProgramMessage(new LatheControlActionMessage(LatheControlAction.ImportDiskBlueprints));

        _ejectDiskBtn = new ContentButton
        {
            Name = "LatheEjectDiskButton",
            Text = "Eject Disk",
            MinWidth = 76
        };
        _ejectDiskBtn.OnPressed += _ => SendProgramMessage(new LatheControlActionMessage(LatheControlAction.EjectDisk));

        diskRow.AddChild(_diskLabel);
        diskRow.AddChild(_importDiskBtn);
        diskRow.AddChild(_ejectDiskBtn);
        _diskBar.AddChild(diskRow);
        root.AddChild(_diskBar);

        var filterRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            MinHeight = 28f,
            SeparationOverride = 6
        };

        _searchInput = new ContentLineEdit
        {
            Name = "LatheRecipeSearch",
            HorizontalExpand = true,
            MinWidth = 160f,
            MinHeight = 26f,
            VerticalAlignment = VAlignment.Center,
            PlaceHolder = "Filter blueprints..."
        };
        _searchInput.OnTextChanged += _ => RebuildRecipeList();

        _categoryDropdown = new ContentDropdown(dropdownOverlay, minWidth: 140f, minHeight: 26f)
        {
            Name = "LatheCategoryFilterDropdown",
            VerticalAlignment = VAlignment.Center
        };
        _categoryDropdown.SetOptions(new[] { (string.Empty, "All Categories") }, string.Empty);
        _categoryDropdown.OnSelected += key =>
        {
            _selectedCategoryId = key;
            RebuildRecipeList();
        };

        _blueprintCountLabel = new ContentLabel
        {
            Name = "LatheBlueprintCountLabel",
            Text = "Designs: 0",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#88CCCC")
        };

        filterRow.AddChild(_searchInput);
        filterRow.AddChild(_categoryDropdown);
        filterRow.AddChild(_blueprintCountLabel);
        root.AddChild(filterRow);

        _recipeRecycler = new ContentRecyclerView
        {
            Name = "LatheRecipeScroll",
            HorizontalExpand = true,
            VerticalExpand = true,
            MinHeight = 140f,
            ItemHeight = 98f,
            Separation = 4f,
            OverscanRows = 3,
            AlwaysShowBackground = true
        };
        root.AddChild(_recipeRecycler);

        _serverOverlay = new ContentPanelContainer
        {
            Name = "LatheServerSelectionOverlay",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0A101AE8")
            }
        };
        var overlayCenter = new ContentPanelContainer
        {
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MinWidth = 360f,
            MaxWidth = 440f,
            MaxHeight = 360f,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#111726"),
                BorderColor = Color.FromHex("#7B3FA0"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 14,
                ContentMarginRightOverride = 14,
                ContentMarginTopOverride = 12,
                ContentMarginBottomOverride = 12
            }
        };
        var overlayCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };
        var overlayHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        overlayHeaderRow.AddChild(new ContentLabel
        {
            Text = "SELECT R&D SERVER",
            FontColorOverride = Color.FromHex("#D6A8FF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        });
        _serverOverlayDisconnectBtn = new ContentButton
        {
            Name = "LatheOverlayDisconnectBtn",
            Text = "Disconnect",
            MinWidth = 88,
            MinHeight = 24,
            Visible = false
        };
        _serverOverlayDisconnectBtn.OnPressed += _ =>
            SendProgramMessage(new LatheControlActionMessage(LatheControlAction.DisconnectServer));
        var overlayCloseBtn = new ContentButton
        {
            Name = "LatheServerOverlayCloseBtn",
            Text = "Close",
            MinWidth = 64,
            MinHeight = 24
        };
        overlayCloseBtn.OnPressed += _ =>
        {
            _showServerOverlay = false;
            _serverOverlay.Visible = false;
        };
        overlayHeaderRow.AddChild(_serverOverlayDisconnectBtn);
        overlayHeaderRow.AddChild(overlayCloseBtn);
        overlayCol.AddChild(overlayHeaderRow);

        _serverOverlayEmptyLabel = new ContentLabel
        {
            Text = "No R&D servers found on network.",
            FontColorOverride = OxydComputerTheme.TextSecondary,
            WordWrap = true,
            Visible = false
        };
        overlayCol.AddChild(_serverOverlayEmptyLabel);

        var overlayScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _serverOverlayList = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        overlayScroll.AddChild(_serverOverlayList);
        overlayCol.AddChild(overlayScroll);
        overlayCenter.AddChild(overlayCol);
        _serverOverlay.AddChild(overlayCenter);

        LayoutContainer.SetAnchorAndMarginPreset(root, LayoutContainer.LayoutPreset.Wide);
        LayoutContainer.SetAnchorAndMarginPreset(_serverOverlay, LayoutContainer.LayoutPreset.Wide);
        LayoutContainer.SetAnchorAndMarginPreset(dropdownOverlay, LayoutContainer.LayoutPreset.Wide);

        rootLayout.AddChild(root);
        rootLayout.AddChild(_serverOverlay);
        rootLayout.AddChild(dropdownOverlay);
        AddChild(rootLayout);
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        ApplyAutoExpandedHeight();
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);

        if (!_isPrinting || _productionStartTime == null || _productionLength == null || _productionLength.Value <= TimeSpan.Zero)
            return;

        var elapsed = _timing.CurTime - _productionStartTime.Value;
        var total = _productionLength.Value;
        var fraction = Math.Clamp((float) (elapsed.TotalSeconds / total.TotalSeconds), 0f, 1f);
        var remaining = Math.Max(0.0, (total - elapsed).TotalSeconds);

        _progressBar.Value = fraction;
        _progressBar.OverlayText = $"{fraction * 100f:0}% ({remaining:0.0}s)";
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not LatheControlUiState state)
            return;

        _lastState = state;
        _productionStartTime = state.ProductionStartTime;
        _productionLength = state.ProductionLength;

        UpdatePrintingAndQueue(state);
        UpdateMaterialsStrip(state);
        UpdateResearchServerBar(state);
        UpdateCategoryFilterOptions(state);

        var hasDisk = !string.IsNullOrEmpty(state.InsertedDiskName);
        _diskBar.Visible = hasDisk;
        if (hasDisk)
        {
            var diskDesignCount = state.AvailableRecipes.Count(r => r.FromDisk);
            var hasCopyableDiskDesign = state.AvailableRecipes.Any(r => r.FromDisk && !IsCopyProtectedBlueprint(r));
            _diskLabel.Text = $"Disk: {state.InsertedDiskName} ({diskDesignCount} loaded)";
            _importDiskBtn.Visible = hasCopyableDiskDesign;
        }
        else
        {
            _importDiskBtn.Visible = false;
        }

        RebuildRecipeList();
        UpdateAutoExpandedHeight(state.AvailableRecipes.Count);
    }

    private void UpdateAutoExpandedHeight(int totalRecipeCount)
    {
        var expandedRows = Math.Clamp(totalRecipeCount, 1, MaxExpandedRecipes);
        DesiredExpandedWindowHeight = Math.Clamp(
            BaseChromeHeight + expandedRows * EstimatedRecipeCardHeight,
            MinExpandedWindowHeight,
            BaseChromeHeight + MaxExpandedRecipes * EstimatedRecipeCardHeight);
        ApplyAutoExpandedHeight();
    }

    private void ApplyAutoExpandedHeight()
    {
        var current = Parent;
        while (current != null)
        {
            if (current is ComputerDisplayWindow win)
            {
                win.RequestAutoExpandedHeight(DesiredExpandedWindowHeight);
                break;
            }

            current = current.Parent;
        }
    }

    private void UpdatePrintingAndQueue(LatheControlUiState state)
    {
        _isPrinting = !string.IsNullOrEmpty(state.CurrentPrinting);

        if (_isPrinting && _proto.TryIndex<LatheRecipePrototype>(state.CurrentPrinting, out var currentProto))
        {
            _printingIcon.Texture = ResolveRecipeTexture(currentProto);
            _printingNameLabel.Text = $"Printing: {_lathe.GetRecipeName(currentProto)}";
            _printingNameLabel.FontColorOverride = Color.FromHex("#00FFCC");
            PopulateMaterialCostIcons(_printingUsageContainer, currentProto, state.MaterialUseMultiplier, null);
            _printingUsageContainer.Visible = currentProto.Materials.Count > 0;
            _printingUsageLabel.Text = currentProto.Materials.Count > 0 ? "Uses:" : "Uses: None";

            if (_productionStartTime != null && _productionLength != null && _productionLength.Value > TimeSpan.Zero)
            {
                var elapsed = _timing.CurTime - _productionStartTime.Value;
                var fraction = Math.Clamp((float) (elapsed.TotalSeconds / _productionLength.Value.TotalSeconds), 0f, 1f);
                var remaining = Math.Max(0.0, (_productionLength.Value - elapsed).TotalSeconds);
                _progressBar.Value = fraction;
                _progressBar.OverlayText = $"{fraction * 100f:0}% ({remaining:0.0}s)";
            }
            else
            {
                _progressBar.Value = 0f;
                _progressBar.OverlayText = "Fabricating...";
            }
        }
        else if (_isPrinting)
        {
            _printingIcon.Texture = null;
            _printingNameLabel.Text = $"Printing: {state.CurrentPrinting}";
            _printingNameLabel.FontColorOverride = Color.FromHex("#00FFCC");
            _printingUsageContainer.RemoveAllChildren();
            _printingUsageContainer.Visible = false;
            _printingUsageLabel.Text = "Resource usage: ---";
            _progressBar.Value = 0f;
            _progressBar.OverlayText = "Fabricating...";
        }
        else
        {
            _printingIcon.Texture = null;
            _printingNameLabel.Text = state.HasTelemetry ? "Standby — Not Printing" : "Awaiting Autolathe Telemetry...";
            _printingNameLabel.FontColorOverride = Color.FromHex("#88A8B8");
            _printingUsageContainer.RemoveAllChildren();
            _printingUsageContainer.Visible = false;
            _printingUsageLabel.Text = "Resource usage: ---";
            _progressBar.Value = 0f;
            _progressBar.OverlayText = "Idle";
        }

        var queueItems = state.QueueEntries.Count > 0
            ? state.QueueEntries
            : state.QueueRecipes.Select(id => new LatheQueueEntryDto(id, 1)).ToList();

        var totalQueued = queueItems.Sum(q => q.Count);
        _cancelQueueBtn.Disabled = !_isPrinting && totalQueued == 0;
        _queueHeaderLabel.Text = totalQueued > 0 ? $"Queue ({totalQueued} items):" : "Queue: Empty";
        _queueScroll.Visible = queueItems.Count > 0;

        var fullQueueLines = new List<string>(queueItems.Count);
        foreach (var entry in queueItems)
        {
            var qName = _proto.TryIndex<LatheRecipePrototype>(entry.RecipeId, out var qNameProto)
                ? _lathe.GetRecipeName(qNameProto)
                : entry.RecipeId;
            fullQueueLines.Add($"• {qName} x{entry.Count}");
        }

        var fullQueueTooltip = queueItems.Count > 0
            ? $"Print Queue ({totalQueued} items):\n{string.Join("\n", fullQueueLines)}"
            : null;
        _queueHeaderLabel.ToolTip = fullQueueTooltip;
        _queueScroll.ToolTip = fullQueueTooltip;
        _queueContainer.ToolTip = fullQueueTooltip;

        _queueContainer.RemoveAllChildren();
        foreach (var entry in queueItems)
        {
            var pill = new ContentPanelContainer
            {
                Name = "LatheQueueItem",
                VerticalAlignment = VAlignment.Center,
                MouseFilter = MouseFilterMode.Pass,
                ToolTip = fullQueueTooltip,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#142434"),
                    BorderColor = Color.FromHex("#2A5570"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 5,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                SeparationOverride = 4
            };

            string displayName = entry.RecipeId;
            Texture? iconTex = null;
            if (_proto.TryIndex<LatheRecipePrototype>(entry.RecipeId, out var qProto))
            {
                displayName = _lathe.GetRecipeName(qProto);
                iconTex = ResolveRecipeTexture(qProto);
            }

            if (iconTex != null)
            {
                row.AddChild(new ContentTextureRect
                {
                    Texture = iconTex,
                    DisplaySize = new Vector2(20, 20),
                    MinSize = new Vector2(20, 20)
                });
            }

            row.AddChild(new ContentLabel
            {
                Text = $"{displayName} x{entry.Count}",
                WordWrap = false,
                MouseFilter = MouseFilterMode.Pass,
                ToolTip = fullQueueTooltip,
                FontColorOverride = Color.FromHex("#E0F7FA")
            });

            pill.AddChild(row);
            _queueContainer.AddChild(pill);
        }
    }

    private void UpdateMaterialsStrip(LatheControlUiState state)
    {
        _materialsContainer.RemoveAllChildren();

        var nonEmpty = state.Materials
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (nonEmpty.Count == 0)
        {
            _materialsContainer.AddChild(new ContentLabel
            {
                Text = "No materials loaded.",
                FontColorOverride = Color.FromHex("#7790A0")
            });
            return;
        }

        foreach (var (matId, amount) in nonEmpty)
        {
            Texture? icon = null;
            var matName = matId;
            var volumePerSheet = 100;
            var maxStack = 30;
            if (_proto.TryIndex<MaterialPrototype>(matId, out var matProto))
            {
                matName = Loc.GetString(matProto.Name);
                icon = _sprite.Frame0(matProto.Icon);
                if (matProto.StackEntity is { } stackEntId &&
                    _proto.TryIndex(stackEntId, out var stackEntProto))
                {
                    if (stackEntProto.TryComp<PhysicalCompositionComponent>(out var composition, _compFactory) &&
                        composition.MaterialComposition.TryGetValue(matId, out var vol) &&
                        vol > 0)
                    {
                        volumePerSheet = vol;
                    }

                    var rawMax = _stack.GetMaxCount(stackEntProto);
                    maxStack = rawMax == int.MaxValue ? 30 : Math.Max(1, rawMax);
                }
            }

            var initialSelected = _ejectSelectionByMaterial.TryGetValue(matId, out var saved) ? saved : 1;
            var tile = new MaterialIconTile(matId, matName, amount, volumePerSheet, maxStack, initialSelected, icon);
            _ejectSelectionByMaterial[matId] = tile.SelectedSheets;
            tile.OnSelectedSheetsChanged += selected => _ejectSelectionByMaterial[matId] = selected;
            tile.OnPressed += _ =>
            {
                if (tile.SelectedSheets > 0)
                    SendProgramMessage(new LatheControlActionMessage(LatheControlAction.EjectMaterial, matId, amount: tile.SelectedSheets));
            };
            _materialsContainer.AddChild(tile);
        }
    }

    private void UpdateResearchServerBar(LatheControlUiState state)
    {
        _researchBar.Visible = state.HasResearchSync;
        if (!state.HasResearchSync)
        {
            _showServerOverlay = false;
            _openOverlayOnDisconnect = false;
            _serverOverlay.Visible = false;
            return;
        }

        var hasServer = !string.IsNullOrEmpty(state.ConnectedResearchServerGuid);
        _researchServerLabel.Text = !state.IsNetworkConnected
            ? "R&D: Network OFFLINE"
            : hasServer
                ? $"R&D: {state.ResearchServerName} [{state.ConnectedResearchServerGuid}]"
                : "R&D: Disconnected";
        _researchDisconnectBtn.Visible = hasServer;

        if (_openOverlayOnDisconnect)
        {
            _openOverlayOnDisconnect = false;
            if (!hasServer)
                _showServerOverlay = true;
        }

        UpdateResearchServerOverlay(state);
    }

    private void UpdateResearchServerOverlay(LatheControlUiState state)
    {
        _serverOverlay.Visible = state.HasResearchSync && _showServerOverlay;
        if (!_serverOverlay.Visible)
            return;

        var hasServer = !string.IsNullOrEmpty(state.ConnectedResearchServerGuid);
        _serverOverlayDisconnectBtn.Visible = hasServer;

        _serverOverlayList.RemoveAllChildren();
        _serverOverlayEmptyLabel.Visible = !state.IsNetworkConnected || state.AvailableResearchServers.Count == 0;
        _serverOverlayEmptyLabel.Text = !state.IsNetworkConnected
            ? "Network offline — connect to a router to discover R&D servers."
            : "No R&D servers advertised on the network.";

        foreach (var srv in state.AvailableResearchServers)
        {
            var guidCopy = srv.Guid;
            var isCurrent = hasServer && string.Equals(guidCopy, state.ConnectedResearchServerGuid, StringComparison.OrdinalIgnoreCase);
            var statusTag = srv.Online
                ? isCurrent ? $"{srv.Points} pts (CONNECTED)" : $"{srv.Points} pts"
                : "OFFLINE";
            var btn = new ContentButton
            {
                Name = $"LatheServerBtn_{guidCopy}",
                Text = $"{srv.Name} [{guidCopy}] — {statusTag}",
                HorizontalExpand = true,
                Disabled = !srv.Online || isCurrent,
                MinHeight = 28
            };
            btn.OnPressed += _ =>
            {
                _showServerOverlay = false;
                _serverOverlay.Visible = false;
                SendProgramMessage(new LatheControlActionMessage(LatheControlAction.SelectServer, guidCopy));
            };
            _serverOverlayList.AddChild(btn);
        }
    }

    private void UpdateCategoryFilterOptions(LatheControlUiState state)
    {
        var categoryMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var bp in state.AvailableRecipes)
        {
            if (!_proto.TryIndex<LatheRecipePrototype>(bp.RecipeId, out var rProto))
                continue;

            foreach (var catId in rProto.Categories)
            {
                if (categoryMap.ContainsKey(catId.Id))
                    continue;

                var label = _proto.TryIndex(catId, out var catProto) && !string.IsNullOrEmpty(catProto.Name)
                    ? Loc.GetString(catProto.Name)
                    : catId.Id;
                categoryMap[catId.Id] = label;
            }
        }

        var sorted = categoryMap
            .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sig = string.Join("|", sorted.Select(kv => $"{kv.Key}={kv.Value}"));
        if (string.Equals(sig, _categoryOptionsSignature, StringComparison.Ordinal))
            return;

        _categoryOptionsSignature = sig;
        if (!string.IsNullOrEmpty(_selectedCategoryId) && !categoryMap.ContainsKey(_selectedCategoryId))
            _selectedCategoryId = string.Empty;

        var options = new List<(string Key, string Label)>(sorted.Count + 1)
        {
            (string.Empty, "All Categories")
        };
        foreach (var kv in sorted)
            options.Add((kv.Key, kv.Value));

        _categoryDropdown.SetOptions(options, _selectedCategoryId);
    }

    private void RebuildRecipeList()
    {
        if (_lastState == null)
        {
            _recipeRecycler.EmptyText = string.Empty;
            _recipeRecycler.SetItems(0, static (_, _) => new ContentLabel());
            return;
        }

        var query = (_searchInput.Text ?? string.Empty).Trim();
        var filtered = new List<(LatheBlueprintEntryDto Bp, LatheRecipePrototype? Proto, string Name, string Desc, string Usage, bool Affordable)>();

        foreach (var bp in _lastState.AvailableRecipes)
        {
            _proto.TryIndex<LatheRecipePrototype>(bp.RecipeId, out var rProto);

            if (!string.IsNullOrEmpty(_selectedCategoryId))
            {
                var matchesCategory = rProto != null &&
                                      rProto.Categories.Any(c => string.Equals(c.Id, _selectedCategoryId, StringComparison.Ordinal));
                if (!matchesCategory)
                    continue;
            }

            var displayName = rProto != null ? _lathe.GetRecipeName(rProto) : bp.RecipeName;
            var desc = rProto != null ? _lathe.GetRecipeDescription(rProto) : string.Empty;
            var usage = rProto != null ? FormatRecipeMaterialCosts(rProto, _lastState.MaterialUseMultiplier) : "No materials";
            var affordable = rProto == null || CanAffordRecipe(rProto, _lastState.Materials, _lastState.MaterialUseMultiplier);

            if (!string.IsNullOrEmpty(query) &&
                !displayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !desc.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !usage.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !bp.FilePath.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            filtered.Add((bp, rProto, displayName, desc, usage, affordable));
        }

        var diskTotal = _lastState.AvailableRecipes.Count(r => r.FromDisk);
        var memTotal = _lastState.AvailableRecipes.Count - diskTotal;
        _blueprintCountLabel.Text = diskTotal > 0
            ? $"Designs: {filtered.Count}/{_lastState.AvailableRecipes.Count} (Disk {diskTotal}, Mem {memTotal})"
            : $"Designs: {filtered.Count}/{_lastState.AvailableRecipes.Count}";

        _recipeRecycler.EmptyText = _lastState.AvailableRecipes.Count == 0
            ? "No .lathe blueprints loaded from disk or computer memory."
            : "No blueprints match your filter.";

        var state = _lastState;
        _recipeRecycler.SetItems(filtered.Count, (idx, _) =>
        {
            var (bp, rProto, displayName, desc, _, affordable) = filtered[idx];
            var isSelected = !string.IsNullOrEmpty(state.SelectedRecipeId) &&
                string.Equals(bp.RecipeId, state.SelectedRecipeId, StringComparison.Ordinal) &&
                bp.FromDisk == state.SelectedRecipeFromDisk &&
                (string.IsNullOrEmpty(state.SelectedRecipeFilePath) ||
                 string.Equals(bp.FilePath, state.SelectedRecipeFilePath, StringComparison.Ordinal));

            var card = new ContentPanelContainer
            {
                Name = "LatheRecipeCard",
                HorizontalExpand = true,
                RectClipContent = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = isSelected
                        ? Color.FromHex("#102B38")
                        : bp.FromDisk
                            ? (bp.IsEncrypted ? Color.FromHex("#1A1710") : Color.FromHex("#0F1E28"))
                            : Color.FromHex("#0D1824"),
                    BorderColor = isSelected
                        ? Color.FromHex("#00D4FF")
                        : bp.IsEncrypted
                            ? Color.FromHex("#8A6A28")
                            : bp.FromDisk
                                ? Color.FromHex("#2A7A88")
                                : affordable
                                    ? Color.FromHex("#1D4B63")
                                    : Color.FromHex("#24313D"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 3,
                    ContentMarginBottomOverride = 3
                }
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 8
            };

            var iconTex = rProto != null ? ResolveRecipeTexture(rProto) : null;
            row.AddChild(new ContentTextureRect
            {
                Texture = iconTex,
                DisplaySize = new Vector2(64, 64),
                MinSize = new Vector2(64, 64)
            });

            var details = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                HorizontalExpand = true,
                SeparationOverride = 1
            };

            var fileShort = bp.FilePath.Contains('/') ? bp.FilePath[(bp.FilePath.LastIndexOf('/') + 1)..] : bp.FilePath;
            var badgeParts = new List<string>();
            if (bp.FromDisk)
                badgeParts.Add("DISK");
            badgeParts.Add($"Cost {bp.PointCost} LP");
            if (bp.IsEncrypted && !string.IsNullOrWhiteSpace(fileShort))
                badgeParts.Add(fileShort);
            if (bp.RemainingUses != null)
                badgeParts.Add($"{bp.RemainingUses.Value} LP left");
            var titleText = $"{displayName} [{string.Join(" · ", badgeParts)}]";

            details.AddChild(new ContentLabel
            {
                Text = titleText,
                HorizontalExpand = true,
                WordWrap = false,
                ClipText = true,
                FontColorOverride = bp.IsEncrypted
                    ? Color.FromHex("#FFD166")
                    : bp.FromDisk
                        ? Color.FromHex("#88F0FF")
                        : affordable
                            ? Color.FromHex("#E6FAFF")
                            : Color.FromHex("#99AAB5")
            });

            if (rProto != null && rProto.Materials.Count > 0)
            {
                var costIcons = new ContentWrapContainer
                {
                    Name = "LatheRecipeCostIcons",
                    HorizontalExpand = true,
                    HorizontalSeparation = 4,
                    VerticalSeparation = 2,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                PopulateMaterialCostIcons(costIcons, rProto, state.MaterialUseMultiplier, state.Materials);
                details.AddChild(costIcons);
            }
            else
            {
                details.AddChild(new ContentLabel
                {
                    Text = "No materials",
                    HorizontalExpand = true,
                    FontColorOverride = Color.FromHex("#88FFAA")
                });
            }

            if (!string.IsNullOrWhiteSpace(desc))
            {
                details.AddChild(new ContentLabel
                {
                    Name = "LatheRecipeDescriptionLabel",
                    Text = desc,
                    ToolTip = desc,
                    WordWrap = true,
                    HorizontalExpand = true,
                    MouseFilter = MouseFilterMode.Pass,
                    FontColorOverride = Color.FromHex("#8FAAB8")
                });
            }

            row.AddChild(details);

            var actionCol = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                VerticalAlignment = VAlignment.Center,
                SeparationOverride = 4
            };

            if (bp.FromDisk && !IsCopyProtectedBlueprint(bp))
            {
                var saveBtn = new ContentButton
                {
                    Name = "LatheSaveBlueprintButton",
                    Text = "Save",
                    MinWidth = 48,
                    VerticalAlignment = VAlignment.Center,
                    ToolTip = bp.FileSizeBytes > 0
                        ? $"Save '{fileShort}' ({FormatByteSize(bp.FileSizeBytes)}) to lathe memory"
                        : $"Save '{fileShort}' to lathe memory"
                };
                var saveRecipeId = bp.RecipeId;
                var saveFilePath = bp.FilePath;
                saveBtn.OnPressed += _ => SendProgramMessage(
                    new LatheControlActionMessage(LatheControlAction.ImportDiskBlueprints, saveRecipeId, saveFilePath));
                actionCol.AddChild(saveBtn);
            }

            var selectBtn = new ContentButton
            {
                Name = "LatheSelectRecipeButton",
                Text = isSelected ? "Selected" : "Select",
                MinWidth = 60,
                Pressed = isSelected,
                VerticalAlignment = VAlignment.Center,
                ToolTip = isSelected
                    ? "Selected for signal printing"
                    : "Select for signal printing"
            };
            var selRecipeId = bp.RecipeId;
            var selFilePath = bp.FilePath;
            var selFromDisk = bp.FromDisk;
            var selCurrentlySelected = isSelected;
            selectBtn.OnPressed += _ => SendProgramMessage(
                selCurrentlySelected
                    ? new LatheControlActionMessage(LatheControlAction.SelectRecipe)
                    : new LatheControlActionMessage(LatheControlAction.SelectRecipe, selRecipeId, selFilePath, 1, fromDisk: selFromDisk));
            actionCol.AddChild(selectBtn);

            var requiresUses = bp.IsEncrypted || bp.IsDrmLocked || bp.RemainingUses != null || bp.PointCost > 1;
            var hasEnoughUses = !requiresUses || (bp.RemainingUses != null && bp.RemainingUses.Value >= bp.PointCost);

            var printBtn = new ContentButton
            {
                Name = "LathePrintButton",
                Text = "Print",
                MinWidth = 58,
                VerticalAlignment = VAlignment.Center,
                Disabled = !affordable || !hasEnoughUses
            };
            var printRecipeId = bp.RecipeId;
            var printFilePath = bp.FilePath;
            var printFromDisk = bp.FromDisk;
            printBtn.OnPressed += _ => SendProgramMessage(
                new LatheControlActionMessage(LatheControlAction.PrintRecipe, printRecipeId, printFilePath, 1, fromDisk: printFromDisk));
            actionCol.AddChild(printBtn);

            row.AddChild(actionCol);
            card.AddChild(row);
            return card;
        });
    }

    private static bool IsCopyProtectedBlueprint(LatheBlueprintEntryDto bp)
    {
        return bp.IsEncrypted || bp.IsDrmLocked || bp.RemainingUses != null;
    }

    private static string FormatByteSize(int bytes)
    {
        return ComputerSizeFormat.FormatStorageQb(bytes);
    }

    private void PopulateMaterialCostIcons(
        ContentWrapContainer container,
        LatheRecipePrototype recipe,
        float multiplier,
        Dictionary<string, int>? storedMaterials)
    {
        container.RemoveAllChildren();
        if (recipe.Materials.Count == 0)
            return;

        var costs = new List<(string MatId, int Adjusted)>(recipe.Materials.Count);
        foreach (var (matProtoId, rawCost) in recipe.Materials)
        {
            var adjusted = SharedLatheSystem.AdjustMaterial(rawCost, recipe.ApplyMaterialDiscount, multiplier);
            if (adjusted > 0)
                costs.Add((matProtoId.Id, adjusted));
        }

        costs.Sort((a, b) =>
        {
            var cmp = b.Adjusted.CompareTo(a.Adjusted);
            return cmp != 0 ? cmp : string.Compare(a.MatId, b.MatId, StringComparison.OrdinalIgnoreCase);
        });

        foreach (var (matId, adjusted) in costs)
        {
            Texture? icon = null;
            var matName = matId;
            var volumePerSheet = 100;
            if (_proto.TryIndex<MaterialPrototype>(matId, out var matProto))
            {
                matName = Loc.GetString(matProto.Name);
                icon = _sprite.Frame0(matProto.Icon);
                if (matProto.StackEntity is { } stackEntId &&
                    _proto.TryIndex(stackEntId, out var stackEntProto) &&
                    stackEntProto.TryComp<PhysicalCompositionComponent>(out var composition, _compFactory) &&
                    composition.MaterialComposition.TryGetValue(matId, out var vol) &&
                    vol > 0)
                {
                    volumePerSheet = vol;
                }
            }

            int? avail = null;
            var affordable = true;
            if (storedMaterials != null)
            {
                var have = storedMaterials.TryGetValue(matId, out var v) ? v : 0;
                avail = have;
                affordable = have >= adjusted;
            }

            container.AddChild(new MaterialNumberIcon(matId, matName, adjusted, volumePerSheet, icon, affordable, avail));
        }
    }

    private Texture? ResolveRecipeTexture(LatheRecipePrototype recipe)
    {
        if (recipe.Icon != null)
            return _sprite.Frame0(recipe.Icon);

        if (recipe.Result is { } resultId && _proto.TryIndex(resultId, out var entProto))
            return _sprite.GetPrototypeIcon(entProto).Default;

        return null;
    }

    private string FormatRecipeMaterialCosts(LatheRecipePrototype recipe, float multiplier)
    {
        if (recipe.Materials.Count == 0)
            return "None";

        var parts = new List<string>(recipe.Materials.Count);
        foreach (var (matProtoId, rawCost) in recipe.Materials)
        {
            var adjusted = SharedLatheSystem.AdjustMaterial(rawCost, recipe.ApplyMaterialDiscount, multiplier);
            var matName = _proto.TryIndex(matProtoId, out var matProto)
                ? Loc.GetString(matProto.Name)
                : matProtoId.Id;
            parts.Add($"{matName} {adjusted}");
        }

        return string.Join(", ", parts);
    }

    private static bool CanAffordRecipe(LatheRecipePrototype recipe, Dictionary<string, int> storedMaterials, float multiplier)
    {
        foreach (var (matProtoId, rawCost) in recipe.Materials)
        {
            var adjusted = SharedLatheSystem.AdjustMaterial(rawCost, recipe.ApplyMaterialDiscount, multiplier);
            if (!storedMaterials.TryGetValue(matProtoId.Id, out var avail) || avail < adjusted)
                return false;
        }

        return true;
    }
}
