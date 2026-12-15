using System.Globalization;
using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Cargo.Prototypes;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Localization;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Cargo Orders UI (<c>/bin/cargo_orders.nte</c>) — Bank Account ID + PIN auth, withdrawal, and order management.
/// </summary>
public sealed class CargoOrdersUiControl : ProgramUiControl
{
    private readonly ContentLabel _bankAuthStatusLabel;
    private readonly ContentLineEdit _accountIdEdit;
    private readonly ContentLineEdit _pinEdit;
    private readonly ContentButton _authBtn;
    private readonly ContentButton _logoutBtn;

    private readonly ContentButton _catalogTabBtn;
    private readonly ContentButton _ordersTabBtn;
    private readonly ContentBoxContainer _catalogView;
    private readonly ContentPanelContainer _ordersPanel;

    private readonly ContentBoxContainer _categoriesColumn;
    private readonly ContentBoxContainer _productsContainer;
    private readonly ContentBoxContainer _ordersContainer;
    private readonly Dictionary<string, ContentButton> _orderFilterButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly IPrototypeManager _proto;
    private readonly IEntityManager _entMan;
    private readonly ProgramIconResolver _icons;

    private readonly ContentPanelContainer _popoverOverlay;
    private readonly ContentLabel _popoverTitleLabel;
    private readonly ContentLabel _popoverTotalLabel;
    private readonly ContentLineEdit _popoverQtyEdit;
    private readonly ContentBoxContainer _popoverReasonRow;
    private readonly ContentLineEdit _popoverReasonEdit;
    private readonly ContentButton _popoverConfirmBtn;

    private CargoOrdersUiState? _lastState;
    private bool _showingOrdersTab;
    private string _orderFilter = "All";
    private string _pendingProductId = string.Empty;
    private int _pendingUnitCost;
    private bool _pendingIsRequest;

    public CargoOrdersUiControl()
    {
        _proto = IoCManager.Resolve<IPrototypeManager>();
        _entMan = IoCManager.Resolve<IEntityManager>();
        _icons = new ProgramIconResolver(
            _entMan,
            _proto,
            IoCManager.Resolve<IResourceCache>(),
            IoCManager.Resolve<IComponentFactory>());
        HorizontalExpand = true;
        VerticalExpand = true;

        var layout = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 5
        };
        LayoutContainer.SetAnchorAndMarginPreset(root, LayoutContainer.LayoutPreset.Wide);

        // Bank auth panel

        var bankPanel = new ContentPanelContainer
        {
            Name = "CargoBankAuthPanel",
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#141A24"),
                BorderColor = Color.FromHex("#8A6E28"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var bankCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        _bankAuthStatusLabel = new ContentLabel
        {
            Name = "CargoBankStatusLabel",
            Text = "Account: Locked — enter Account ID & PIN",
            FontColorOverride = Color.FromHex("#FFD166"),
            HorizontalExpand = true
        };
        bankCol.AddChild(_bankAuthStatusLabel);

        var bankInputsRow = new ContentWrapContainer
        {
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        _accountIdEdit = new ContentLineEdit
        {
            Name = "CargoBankAccountIdEdit",
            PlaceHolder = "Account ID...",
            MinWidth = 175f,
            MinHeight = 25f
        };
        _pinEdit = new ContentLineEdit
        {
            Name = "CargoBankPinEdit",
            PlaceHolder = "PIN...",
            MinWidth = 115f,
            MinHeight = 25f
        };
        _authBtn = new ContentButton
        {
            Name = "CargoBankAuthButton",
            Text = "Auth Account",
            MinWidth = 104
        };
        void SubmitBankAuth()
        {
            SendProgramMessage(new CargoOrdersActionMessage(
                CargoOrdersAction.AuthenticateBank,
                accountId: _accountIdEdit.Text,
                pin: _pinEdit.Text));
        }
        _accountIdEdit.OnTextEntered += _ => SubmitBankAuth();
        _pinEdit.OnTextEntered += _ => SubmitBankAuth();
        _authBtn.OnPressed += _ => SubmitBankAuth();

        _logoutBtn = new ContentButton
        {
            Name = "CargoBankLogoutButton",
            Text = "Logout",
            MinWidth = 68,
            Disabled = true
        };
        _logoutBtn.OnPressed += _ => SendProgramMessage(new CargoOrdersActionMessage(CargoOrdersAction.LogoutBank));

        bankInputsRow.AddChild(_accountIdEdit);
        bankInputsRow.AddChild(_pinEdit);
        bankInputsRow.AddChild(_authBtn);
        bankInputsRow.AddChild(_logoutBtn);
        bankCol.AddChild(bankInputsRow);
        bankPanel.AddChild(bankCol);
        root.AddChild(bankPanel);

        var tabRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _catalogTabBtn = new ContentButton
        {
            Name = "CargoOrdersCatalogTabBtn",
            Text = "Catalog",
            MinWidth = 100,
            Pressed = true
        };
        _ordersTabBtn = new ContentButton
        {
            Name = "CargoOrdersQueueTabBtn",
            Text = "Orders & Requests (0)",
            MinWidth = 160
        };
        _catalogTabBtn.OnPressed += _ => SetActiveTab(showOrders: false);
        _ordersTabBtn.OnPressed += _ => SetActiveTab(showOrders: true);
        tabRow.AddChild(_catalogTabBtn);
        tabRow.AddChild(_ordersTabBtn);
        root.AddChild(tabRow);

        _catalogView = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        var catPanel = new ContentPanelContainer
        {
            MinWidth = 135f,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1824"),
                BorderColor = Color.FromHex("#1F4B66"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 4,
                ContentMarginRightOverride = 4,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };
        var catScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _categoriesColumn = new ContentBoxContainer
        {
            Name = "CargoCategoriesColumn",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        catScroll.AddChild(_categoriesColumn);
        catPanel.AddChild(catScroll);
        _catalogView.AddChild(catPanel);

        var catalogScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            SizeFlagsStretchRatio = 1.0f
        };
        _productsContainer = new ContentBoxContainer
        {
            Name = "CargoProductsContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        catalogScroll.AddChild(_productsContainer);
        _catalogView.AddChild(catalogScroll);
        root.AddChild(_catalogView);

        _ordersPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1620"),
                BorderColor = Color.FromHex("#244864"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };
        var ordersCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };
        var ordersHeaderRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        ordersHeaderRow.AddChild(new ContentLabel
        {
            Text = "Orders & Requests",
            FontColorOverride = OxydComputerTheme.AccentCyan,
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        });
        foreach (var filter in new[] { "All", "Pending", "Paid" })
        {
            var captured = filter;
            var fBtn = new ContentButton
            {
                Name = $"CargoOrdersFilter_{filter}",
                Text = filter,
                MinWidth = 62,
                Pressed = filter == "All"
            };
            fBtn.OnPressed += _ =>
            {
                _orderFilter = captured;
                foreach (var (k, b) in _orderFilterButtons)
                    b.Pressed = string.Equals(k, _orderFilter, StringComparison.OrdinalIgnoreCase);
                if (_lastState != null)
                    RebuildOrdersList(_lastState);
            };
            _orderFilterButtons[filter] = fBtn;
            ordersHeaderRow.AddChild(fBtn);
        }
        ordersCol.AddChild(ordersHeaderRow);

        var ordersScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _ordersContainer = new ContentBoxContainer
        {
            Name = "CargoOrdersQueueContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        ordersScroll.AddChild(_ordersContainer);
        ordersCol.AddChild(ordersScroll);
        _ordersPanel.AddChild(ordersCol);
        root.AddChild(_ordersPanel);

        layout.AddChild(root);

        _popoverOverlay = new ContentPanelContainer
        {
            Name = "CargoOrderPopoverOverlay",
            Visible = false,
            MouseFilter = MouseFilterMode.Stop,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#050A10").WithAlpha(0.78f)
            }
        };
        LayoutContainer.SetAnchorAndMarginPreset(_popoverOverlay, LayoutContainer.LayoutPreset.Wide);

        var popoverCard = new ContentPanelContainer
        {
            Name = "CargoOrderPopoverCard",
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            MinWidth = 310f,
            MaxWidth = 380f,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0E1A26"),
                BorderColor = OxydComputerTheme.AccentCyan,
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 12,
                ContentMarginRightOverride = 12,
                ContentMarginTopOverride = 10,
                ContentMarginBottomOverride = 10
            }
        };
        var popCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 8
        };
        _popoverTitleLabel = new ContentLabel
        {
            Text = "Order Item",
            FontColorOverride = OxydComputerTheme.AccentCyan,
            HorizontalExpand = true
        };
        popCol.AddChild(_popoverTitleLabel);

        var qtyRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        qtyRow.AddChild(new ContentLabel
        {
            Text = "Amount:",
            MinWidth = 64,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = OxydComputerTheme.TextSecondary
        });
        var decBtn = new ContentButton { Text = "-", MinWidth = 28 };
        _popoverQtyEdit = new ContentLineEdit
        {
            Name = "CargoPopoverQuantityEdit",
            Text = "1",
            MinWidth = 64f,
            MinHeight = 25f,
            HorizontalExpand = true
        };
        var incBtn = new ContentButton { Text = "+", MinWidth = 28 };
        decBtn.OnPressed += _ => AdjustPopoverQuantity(-1);
        incBtn.OnPressed += _ => AdjustPopoverQuantity(1);
        _popoverQtyEdit.OnTextChanged += _ => UpdatePopoverTotalLabel();
        qtyRow.AddChild(decBtn);
        qtyRow.AddChild(_popoverQtyEdit);
        qtyRow.AddChild(incBtn);
        popCol.AddChild(qtyRow);

        _popoverReasonRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6,
            Visible = false
        };
        _popoverReasonRow.AddChild(new ContentLabel
        {
            Text = "Reason:",
            MinWidth = 64,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = OxydComputerTheme.TextSecondary
        });
        _popoverReasonEdit = new ContentLineEdit
        {
            Name = "CargoPopoverReasonEdit",
            PlaceHolder = "Order reason...",
            HorizontalExpand = true,
            MinHeight = 25f
        };
        _popoverReasonRow.AddChild(_popoverReasonEdit);
        popCol.AddChild(_popoverReasonRow);

        _popoverTotalLabel = new ContentLabel
        {
            Text = "Total: $0",
            FontColorOverride = OxydComputerTheme.Warning,
            HorizontalExpand = true
        };
        popCol.AddChild(_popoverTotalLabel);

        var popBtnRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        popBtnRow.AddChild(new Robust.Client.UserInterface.Control { HorizontalExpand = true });
        var popCancelBtn = new ContentButton
        {
            Name = "CargoPopoverCancelBtn",
            Text = "Cancel",
            MinWidth = 76
        };
        popCancelBtn.OnPressed += _ => _popoverOverlay.Visible = false;
        _popoverConfirmBtn = new ContentButton
        {
            Name = "CargoPopoverConfirmBtn",
            Text = "Confirm",
            MinWidth = 96
        };
        _popoverConfirmBtn.OnPressed += _ => SubmitPopover();
        popBtnRow.AddChild(popCancelBtn);
        popBtnRow.AddChild(_popoverConfirmBtn);
        popCol.AddChild(popBtnRow);

        popoverCard.AddChild(popCol);
        _popoverOverlay.AddChild(popoverCard);
        layout.AddChild(_popoverOverlay);

        AddChild(layout);
    }

    private void SetActiveTab(bool showOrders)
    {
        _showingOrdersTab = showOrders;
        _catalogTabBtn.Pressed = !showOrders;
        _ordersTabBtn.Pressed = showOrders;
        _catalogView.Visible = !showOrders;
        _ordersPanel.Visible = showOrders;
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not CargoOrdersUiState state)
            return;

        _lastState = state;
        _ordersTabBtn.Text = $"Orders & Requests ({state.Orders.Count})";

        _bankAuthStatusLabel.Text = state.IsAuthenticated
            ? $"Account: {state.AuthenticatedAccountId} ({state.AuthenticatedAccountName}) | Balance: ${state.AuthenticatedBalance}"
            : "Account: Locked — enter Account ID & PIN";
        _bankAuthStatusLabel.FontColorOverride = state.IsAuthenticated ? Color.FromHex("#66EEAA") : Color.FromHex("#FFD166");

        _logoutBtn.Disabled = !state.IsAuthenticated;

        var allowedGroups = state.AllowedGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var categorySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "All" };
        foreach (var prod in _proto.EnumeratePrototypes<CargoProductPrototype>())
        {
            if (allowedGroups.Count > 0 && !allowedGroups.Contains(prod.Group.Id))
                continue;

            var cat = string.IsNullOrWhiteSpace(prod.Category) ? "General" : Loc.GetString(prod.Category);
            categorySet.Add(cat);
        }

        _categoriesColumn.RemoveAllChildren();
        foreach (var catCopy in categorySet.OrderBy(c => c == "All" ? string.Empty : c, StringComparer.OrdinalIgnoreCase))
        {
            var btn = new ContentButton
            {
                Text = catCopy,
                HorizontalExpand = true,
                Pressed = string.Equals(catCopy, state.SelectedCategory, StringComparison.OrdinalIgnoreCase)
            };
            btn.OnPressed += _ => SendProgramMessage(new CargoOrdersActionMessage(CargoOrdersAction.SelectCategory, category: catCopy));
            _categoriesColumn.AddChild(btn);
        }

        RebuildCatalogList();
        RebuildOrdersList(state);
    }

    private int GetPopoverQuantity()
    {
        return int.TryParse(_popoverQtyEdit.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var q) && q > 0
            ? Math.Clamp(q, 1, 20)
            : 1;
    }

    private void AdjustPopoverQuantity(int delta)
    {
        var next = Math.Clamp(GetPopoverQuantity() + delta, 1, 20);
        _popoverQtyEdit.Text = next.ToString(CultureInfo.InvariantCulture);
        UpdatePopoverTotalLabel();
    }

    private void UpdatePopoverTotalLabel()
    {
        var qty = GetPopoverQuantity();
        _popoverTotalLabel.Text = $"Total: ${_pendingUnitCost * qty}";
    }

    private void OpenOrderPopover(CargoProductPrototype prod, bool isRequest)
    {
        _pendingProductId = prod.ID;
        _pendingUnitCost = prod.Cost;
        _pendingIsRequest = isRequest;

        _popoverTitleLabel.Text = isRequest
            ? $"Request: {prod.Name} (${prod.Cost})"
            : $"Order: {prod.Name} (${prod.Cost})";
        _popoverQtyEdit.Text = "1";
        _popoverReasonEdit.Text = string.Empty;
        _popoverReasonRow.Visible = isRequest;
        _popoverConfirmBtn.Text = isRequest ? "Request" : "Order";
        UpdatePopoverTotalLabel();
        _popoverOverlay.Visible = true;
    }

    private void SubmitPopover()
    {
        if (string.IsNullOrEmpty(_pendingProductId))
        {
            _popoverOverlay.Visible = false;
            return;
        }

        var qty = GetPopoverQuantity();
        if (_pendingIsRequest)
        {
            SendProgramMessage(new CargoOrdersActionMessage(
                CargoOrdersAction.QueueOrder,
                productId: _pendingProductId,
                quantity: qty,
                reason: _popoverReasonEdit.Text));
        }
        else
        {
            SendProgramMessage(new CargoOrdersActionMessage(
                CargoOrdersAction.PlaceAndPayOrder,
                accountId: _accountIdEdit.Text,
                pin: _pinEdit.Text,
                productId: _pendingProductId,
                quantity: qty));
        }

        _popoverOverlay.Visible = false;
    }

    private Texture? ResolveProductIcon(CargoProductPrototype prod)
    {
        var tex = _icons.TryLoadSprite(prod.Icon);
        if (tex != null)
            return tex;

        if (!string.IsNullOrEmpty(prod.Product.Id) &&
            _proto.TryIndex<EntityPrototype>(prod.Product.Id, out var entProto) &&
            _entMan.TrySystem<SpriteSystem>(out var spriteSys))
        {
            try
            {
                return spriteSys.Frame0(entProto);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static ContentPanelContainer CreatePriceBox(int cost)
    {
        var box = new ContentPanelContainer
        {
            MinWidth = 66,
            VerticalAlignment = VAlignment.Center,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#1A170D"),
                BorderColor = Color.FromHex("#8A6E28"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 2,
                ContentMarginBottomOverride = 2
            }
        };
        box.AddChild(new ContentLabel
        {
            Text = $"${cost}",
            HorizontalExpand = true,
            TextAlignment = HAlignment.Right,
            VerticalAlignment = VAlignment.Center,
            WordWrap = false,
            FontColorOverride = OxydComputerTheme.Warning
        });
        return box;
    }

    private void RebuildCatalogList()
    {
        _productsContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        var allowedGroups = _lastState.AllowedGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var catFilter = _lastState.SelectedCategory;
        var shown = 0;

        var products = _proto.EnumeratePrototypes<CargoProductPrototype>()
            .Where(p => allowedGroups.Count == 0 || allowedGroups.Contains(p.Group.Id))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var prod in products)
        {
            var cat = string.IsNullOrWhiteSpace(prod.Category) ? "General" : Loc.GetString(prod.Category);
            if (!string.IsNullOrEmpty(catFilter) &&
                !catFilter.Equals("All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(cat, catFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            shown++;
            var capturedProd = prod;
            var prodId = prod.ID;
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };

            var iconTex = ResolveProductIcon(prod);
            if (iconTex != null)
            {
                row.AddChild(new ContentTextureRect
                {
                    Texture = iconTex,
                    DisplaySize = new Vector2(24, 24),
                    HorizontalAlignment = HAlignment.Center,
                    VerticalAlignment = VAlignment.Center
                });
            }

            row.AddChild(new ContentLabel
            {
                Text = prod.Name,
                ToolTip = prod.Description,
                HorizontalExpand = true,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#E6F4FA")
            });

            row.AddChild(CreatePriceBox(prod.Cost));

            var buyBtn = new ContentButton
            {
                Name = $"CargoOrderBuyBtn_{prodId}",
                Text = "Order",
                MinWidth = 68
            };
            buyBtn.OnPressed += _ => OpenOrderPopover(capturedProd, isRequest: false);

            var queueBtn = new ContentButton
            {
                Name = $"CargoOrderQueueBtn_{prodId}",
                Text = "Request",
                MinWidth = 72
            };
            queueBtn.OnPressed += _ => OpenOrderPopover(capturedProd, isRequest: true);

            row.AddChild(buyBtn);
            row.AddChild(queueBtn);
            _productsContainer.AddChild(row);
        }

        if (shown == 0)
        {
            _productsContainer.AddChild(new ContentLabel
            {
                Text = "No matching cargo products.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
        }
    }

    private void RebuildOrdersList(CargoOrdersUiState state)
    {
        _ordersContainer.RemoveAllChildren();
        var filtered = state.Orders.Where(o => _orderFilter switch
        {
            "Pending" => !o.Approved,
            "Paid" => o.Approved,
            _ => true
        }).ToList();

        if (filtered.Count == 0)
        {
            _ordersContainer.AddChild(new ContentLabel
            {
                Text = state.Orders.Count == 0 ? "No active orders in queue." : "No orders match this filter.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var o in filtered)
        {
            var orderId = o.OrderId;
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 6
            };

            var prodName = _proto.TryIndex<CargoProductPrototype>(o.ProductId, out var pp) ? pp.Name : o.ProductId;
            var totalCost = (pp?.Cost ?? 0) * o.Quantity;
            var statusTag = o.Approved ? "[PAID]" : "[PENDING]";
            row.AddChild(new ContentLabel
            {
                Text = $"#{o.OrderId} {statusTag} {o.Quantity}x {prodName}",
                HorizontalExpand = true,
                WordWrap = false,
                ClipText = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = o.Approved ? Color.FromHex("#66EEAA") : Color.FromHex("#FFD166")
            });

            row.AddChild(CreatePriceBox(totalCost));

            if (!o.Approved)
            {
                var appBtn = new ContentButton
                {
                    Name = $"CargoOrderApproveBtn_{orderId}",
                    Text = "Pay",
                    MinWidth = 48
                };
                appBtn.OnPressed += _ => SendProgramMessage(new CargoOrdersActionMessage(
                    CargoOrdersAction.ApproveOrder,
                    accountId: _accountIdEdit.Text,
                    pin: _pinEdit.Text,
                    orderId: orderId));
                row.AddChild(appBtn);
            }

            var delBtn = new ContentButton
            {
                Name = $"CargoOrderRemoveBtn_{orderId}",
                Text = "X",
                MinWidth = 26
            };
            delBtn.OnPressed += _ => SendProgramMessage(new CargoOrdersActionMessage(
                CargoOrdersAction.RemoveOrder,
                orderId: orderId));
            row.AddChild(delBtn);

            _ordersContainer.AddChild(row);
        }
    }
}
