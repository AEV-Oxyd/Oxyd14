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
    private readonly ContentLabel _statusLabel;
    private readonly ContentBoxContainer _itemsBox;
    private VendingProgramUiState? _lastState;
    private bool _configureMode;

    public VendingUiControl()
    {
        _proto = IoCManager.Resolve<IPrototypeManager>();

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
            Text = "Configure",
            ToggleMode = true,
            Visible = false
        };
        _configureBtn.OnToggled += args =>
        {
            _configureMode = args.Pressed;
            RebuildList();
        };

        topBar.AddChild(_searchEdit);
        topBar.AddChild(_configureBtn);
        topBar.AddChild(_authBtn);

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
        root.AddChild(_statusLabel);
        root.AddChild(scroll);
        AddChild(root);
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
            _statusLabel.Text = "Out of stock.";
            _statusLabel.Visible = true;
        }
        else
        {
            _statusLabel.Visible = false;
        }

        RebuildList();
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

            var priceText = entry.Price > 0 ? $"${entry.Price}" : "FREE";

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
                    FontColorOverride = entry.Price > 0 ? Color.FromHex("#FFD54F") : Color.FromHex("#7FD8BE")
                };

                var vendBtn = new ContentButton
                {
                    Text = "Vend",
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
