using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.VendingMachines;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Client UI for <see cref="VendingProgramComponent"/>.
/// </summary>
public sealed class VendingUiControl : ProgramUiControl
{
    private readonly IPrototypeManager _proto;
    private readonly ContentLineEdit _searchEdit;
    private readonly ContentButton _authBtn;
    private readonly ContentButton _configureBtn;
    private readonly ContentPanelContainer _configBar;
    private readonly ContentButton _setAccessBtn;
    private readonly ContentButton _storageModeBtn;
    private readonly ContentLabel _storageBannerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentBoxContainer _itemsBox;

    // Access requirements overlay (same philosophy as DownloadServerUiControl)
    private readonly ContentPanelContainer _accessOverlay;
    private readonly ContentLabel _accessRulesLabel;
    private readonly ContentButton _clearAccessBtn;
    private readonly ContentWrapContainer _authedTagsWrap;

    private VendingProgramUiState? _lastState;
    private bool _configureMode;
    private bool _showAccessOverlay;

    public VendingUiControl()
    {
        _proto = IoCManager.Resolve<IPrototypeManager>();

        HorizontalExpand = true;
        VerticalExpand = true;
        RectClipContent = true;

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
            SeparationOverride = 6
        };

        _searchEdit = new ContentLineEdit
        {
            PlaceHolder = "Search products...",
            HorizontalExpand = true
        };
        _searchEdit.OnTextChanged += _ => RebuildList();

        _authBtn = new ContentButton { Text = "Auth" };
        _authBtn.OnPressed += _ => SendProgramMessage(new VendingProgramActionMessage(VendingProgramAction.Auth));

        _configureBtn = new ContentButton
        {
            Name = "VendingConfigureButton",
            Text = "Configure",
            ToggleMode = true,
            Visible = false
        };

        topBar.AddChild(_searchEdit);
        topBar.AddChild(_configureBtn);
        topBar.AddChild(_authBtn);

        // Configuration mode toolbar: Set Access Requirements + Storage Mode
        _configBar = new ContentPanelContainer
        {
            Name = "VendingConfigBar",
            HorizontalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 5,
                ContentMarginBottomOverride = 5
            }
        };
        var configRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8,
            VerticalAlignment = VAlignment.Center
        };
        _setAccessBtn = new ContentButton
        {
            Name = "VendingSetAccessButton",
            Text = "Set Access Requirements",
            MinWidth = 165
        };

        _storageModeBtn = new ContentButton
        {
            Name = "VendingStorageModeButton",
            Text = "Storage Mode: OFF",
            MinWidth = 148
        };
        _storageModeBtn.OnPressed += _ =>
            SendProgramMessage(new VendingProgramActionMessage(VendingProgramAction.ToggleStorageMode));

        configRow.AddChild(_setAccessBtn);
        configRow.AddChild(_storageModeBtn);
        _configBar.AddChild(configRow);

        _storageBannerLabel = new ContentLabel
        {
            Name = "VendingStorageBannerLabel",
            Text = "STORAGE MODE ACTIVE — Anyone may deposit items or withdraw for FREE.",
            FontColorOverride = Color.FromHex("#7FD8BE"),
            Visible = false
        };

        _statusLabel = new ContentLabel
        {
            Text = "Awaiting vending machine telemetry...",
            FontColorOverride = Color.FromHex("#88CCCC")
        };

        var scroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f
        };

        _itemsBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        scroll.AddChild(_itemsBox);

        root.AddChild(topBar);
        root.AddChild(_configBar);
        root.AddChild(_storageBannerLabel);
        root.AddChild(_statusLabel);
        root.AddChild(scroll);

        // Machine access requirements configuration overlay
        _accessOverlay = new ContentPanelContainer
        {
            Name = "VendingAccessOverlay",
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
        LayoutContainer.SetAnchorAndMarginPreset(_accessOverlay, LayoutContainer.LayoutPreset.Wide, margin: 18);

        var accessCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };
        var overlayTopRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        overlayTopRow.AddChild(new ContentLabel
        {
            Text = "VENDING MACHINE ACCESS REQUIREMENTS",
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#88FFAA")
        });
        var closeOverlayBtn = new ContentButton { Name = "VendingAccessOverlayCloseBtn", Text = "Close", MinWidth = 70f };
        closeOverlayBtn.OnPressed += _ =>
        {
            _showAccessOverlay = false;
            _accessOverlay.Visible = false;
        };
        overlayTopRow.AddChild(closeOverlayBtn);

        _accessRulesLabel = new ContentLabel
        {
            Name = "VendingAccessRulesLabel",
            Text = "Required Access: Public (anyone)",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#B8E0EE")
        };

        var accessHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        accessHeaderRow.AddChild(new ContentLabel
        {
            Text = "Toggle Required Access (from your currently authenticated ID card access):",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#C6D8E8")
        });
        _clearAccessBtn = new ContentButton
        {
            Name = "VendingClearAccessButton",
            Text = "Make Public",
            MinWidth = 96
        };
        _clearAccessBtn.OnPressed += _ =>
            SendProgramMessage(new VendingProgramActionMessage(VendingProgramAction.ClearAccess));
        accessHeaderRow.AddChild(_clearAccessBtn);

        var authedTagsScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            HScrollEnabled = false,
            VScrollEnabled = true
        };
        _authedTagsWrap = new ContentWrapContainer
        {
            Name = "VendingAuthedTagsWrap",
            HorizontalExpand = true,
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        authedTagsScroll.AddChild(_authedTagsWrap);

        accessCol.AddChild(overlayTopRow);
        accessCol.AddChild(_accessRulesLabel);
        accessCol.AddChild(accessHeaderRow);
        accessCol.AddChild(authedTagsScroll);
        _accessOverlay.AddChild(accessCol);

        _configureBtn.OnToggled += args =>
        {
            _configureMode = args.Pressed;
            if (!_configureMode)
            {
                _showAccessOverlay = false;
                _accessOverlay.Visible = false;
            }
            UpdateConfigBarVisibility();
            RebuildList();
        };

        _setAccessBtn.OnPressed += _ =>
        {
            _showAccessOverlay = true;
            _accessOverlay.Visible = true;
        };

        rootLayout.AddChild(root);
        rootLayout.AddChild(_accessOverlay);
        AddChild(rootLayout);
    }

    private void UpdateConfigBarVisibility()
    {
        var canConfig = _lastState != null && _configureMode && !_lastState.IsKioskLocked;
        _configBar.Visible = canConfig;
        if (!canConfig)
        {
            _showAccessOverlay = false;
            _accessOverlay.Visible = false;
        }
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not VendingProgramUiState state)
            return;

        _lastState = state;
        _authBtn.Visible = !state.IsOsAuthed;
        _configureBtn.Visible = !state.IsKioskLocked;
        if (state.IsKioskLocked && _configureMode)
        {
            _configureMode = false;
            _configureBtn.Pressed = false;
        }
        UpdateConfigBarVisibility();

        _storageModeBtn.Text = state.StorageMode ? "Storage Mode: ON" : "Storage Mode: OFF";
        _storageModeBtn.Pressed = state.StorageMode;
        _storageModeBtn.ModulateSelfOverride = state.StorageMode
            ? Color.FromHex("#55EE88")
            : Color.FromHex("#778899");
        _storageBannerLabel.Visible = state.HasTelemetry && state.StorageMode;

        _accessRulesLabel.Text = state.RequiredAccessLabels.Count > 0
            ? $"Required Access: {string.Join(", ", state.RequiredAccessLabels)}"
            : "Required Access: Public (anyone)";
        _clearAccessBtn.Disabled = state.RequiredAccessTags.Count == 0;
        _accessOverlay.Visible = _showAccessOverlay && _configureMode && !state.IsKioskLocked;

        RebuildAccessOverlayTags(state);

        if (!state.HasTelemetry)
        {
            _statusLabel.Text = string.IsNullOrWhiteSpace(state.StatusMessage)
                ? "Awaiting vending machine telemetry..."
                : state.StatusMessage;
            _statusLabel.Visible = true;
        }
        else if (state.Broken)
        {
            _statusLabel.Text = "Unit damaged / out of service.";
            _statusLabel.Visible = true;
        }
        else if (!state.Powered)
        {
            _statusLabel.Text = "Unit unpowered.";
            _statusLabel.Visible = true;
        }
        else if (state.Items.Count == 0)
        {
            _statusLabel.Text = state.StorageMode
                ? "Storage empty — use an item on the machine to deposit it."
                : "Out of stock.";
            _statusLabel.Visible = true;
        }
        else
        {
            _statusLabel.Visible = false;
        }

        RebuildList();
    }

    private void RebuildAccessOverlayTags(VendingProgramUiState state)
    {
        _authedTagsWrap.RemoveAllChildren();
        if (state.AuthedAccessTags.Count == 0)
        {
            _authedTagsWrap.AddChild(new ContentLabel
            {
                Text = "(No authenticated access tags detected — click Auth or swipe your ID card to configure access)",
                FontColorOverride = Color.FromHex("#8899AA"),
                WordWrap = true
            });
            return;
        }

        foreach (var tag in state.AuthedAccessTags)
        {
            var capturedTagId = tag.TagId;
            var active = state.RequiredAccessTags.Any(t =>
                string.Equals(t, capturedTagId, StringComparison.OrdinalIgnoreCase));
            var btn = new ContentButton
            {
                Name = $"VendingAccessTagBtn_{capturedTagId}",
                Text = tag.DisplayName,
                ToolTip = tag.DisplayName,
                Pressed = active,
                SetWidth = 156f,
                SetHeight = 26f,
                ModulateSelfOverride = active ? Color.FromHex("#55EE88") : Color.FromHex("#778899")
            };
            btn.Label.ClipText = true;
            btn.OnPressed += _ =>
                SendProgramMessage(new VendingProgramActionMessage(VendingProgramAction.ToggleAccessTag, itemId: capturedTagId));
            _authedTagsWrap.AddChild(btn);
        }
    }

    private void RebuildList()
    {
        _itemsBox.RemoveAllChildren();
        if (_lastState == null)
            return;

        var filter = _searchEdit.Text.Trim();
        var canVend = _lastState.HasTelemetry && _lastState.Powered && !_lastState.Broken && !_lastState.Ejecting;

        foreach (var entry in _lastState.Items)
        {
            var protoName = _proto.TryIndex<EntityPrototype>(entry.ProtoId, out var entProto)
                ? entProto.Name
                : entry.ProtoId;
            var displayName = !string.IsNullOrWhiteSpace(entry.Label)
                ? entry.Label
                : protoName;

            if (!string.IsNullOrEmpty(filter) &&
                !displayName.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !protoName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rowPanel = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#101B27"),
                    BorderColor = Color.FromHex("#1F4B66"),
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

            var icon = new EntityPrototypeView
            {
                SetSize = new System.Numerics.Vector2(28, 28)
            };
            icon.SetPrototype(entry.ProtoId);

            var tag = entry.Type == InventoryType.Contraband ? " [CONTRABAND]"
                : entry.Type == InventoryType.Emagged ? " [SPECIAL]"
                : string.Empty;

            var effectivePrice = _lastState.StorageMode ? 0 : entry.Price;
            var priceText = effectivePrice > 0 ? $"${effectivePrice}" : "FREE";

            row.AddChild(icon);

            if (_configureMode && !_lastState.IsKioskLocked)
            {
                var labelEdit = new ContentLineEdit
                {
                    Text = entry.Label,
                    PlaceHolder = protoName,
                    HorizontalExpand = true,
                    MinWidth = 110
                };
                var priceEdit = new ContentLineEdit
                {
                    Text = entry.Price.ToString(),
                    PlaceHolder = "Price",
                    MinWidth = 56
                };
                var saveBtn = new ContentButton
                {
                    Text = "Save",
                    MinWidth = 54
                };
                var capturedId = entry.ProtoId;
                var capturedType = entry.Type;
                saveBtn.OnPressed += _ =>
                {
                    var parsedPrice = int.TryParse(priceEdit.Text.Trim(), out var p) ? Math.Max(0, p) : 0;
                    SendProgramMessage(new VendingProgramActionMessage(
                        VendingProgramAction.ConfigureItem,
                        capturedType,
                        capturedId,
                        labelEdit.Text.Trim(),
                        parsedPrice));
                };

                row.AddChild(labelEdit);
                row.AddChild(priceEdit);
                row.AddChild(saveBtn);
            }
            else
            {
                var nameLbl = new ContentLabel
                {
                    Text = $"{displayName}{tag}  [{entry.Amount}]",
                    HorizontalExpand = true,
                    FontColorOverride = entry.Amount > 0 ? Color.FromHex("#E0F7FA") : Color.FromHex("#6B7E8C")
                };

                var priceLbl = new ContentLabel
                {
                    Text = priceText,
                    MinWidth = 48,
                    FontColorOverride = effectivePrice > 0 ? Color.FromHex("#FFD54F") : Color.FromHex("#7FD8BE")
                };

                var vendBtn = new ContentButton
                {
                    Text = _lastState.StorageMode ? "Take" : "Vend",
                    MinWidth = 64,
                    Disabled = !canVend || entry.Amount == 0
                };
                var capturedType = entry.Type;
                var capturedId = entry.ProtoId;
                vendBtn.OnPressed += _ =>
                    SendProgramMessage(new VendingProgramActionMessage(VendingProgramAction.Vend, capturedType, capturedId));

                row.AddChild(nameLbl);
                row.AddChild(priceLbl);
                row.AddChild(vendBtn);
            }

            rowPanel.AddChild(row);
            _itemsBox.AddChild(rowPanel);
        }
    }
}
