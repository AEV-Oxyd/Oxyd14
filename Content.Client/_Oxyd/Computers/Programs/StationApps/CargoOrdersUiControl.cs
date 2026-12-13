using System.Globalization;
using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Cargo.Prototypes;
using Robust.Client.Graphics;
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
    private readonly ContentLabel _headerLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentLabel _bankAuthStatusLabel;
    private readonly ContentLineEdit _accountIdEdit;
    private readonly ContentLineEdit _pinEdit;
    private readonly ContentButton _authBtn;
    private readonly ContentButton _logoutBtn;
    private readonly ContentLineEdit _withdrawAmountEdit;
    private readonly ContentButton _withdrawBtn;

    private readonly ContentLineEdit _searchEdit;
    private readonly ContentLineEdit _requesterEdit;
    private readonly ContentLineEdit _reasonEdit;
    private readonly ContentLineEdit _quantityEdit;
    private readonly ContentWrapContainer _categoriesWrap;
    private readonly ContentBoxContainer _productsContainer;
    private readonly ContentBoxContainer _ordersContainer;
    private readonly IPrototypeManager _proto;

    private CargoOrdersUiState? _lastState;

    public CargoOrdersUiControl()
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
            SeparationOverride = 5
        };

        var topRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _headerLabel = new ContentLabel
        {
            Name = "CargoOrdersHeaderLabel",
            Text = "BANK & SUPPLY CONSOLE",
            FontColorOverride = Color.FromHex("#FFD166"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        };
        var refreshBtn = new ContentButton { Name = "CargoOrdersRefreshBtn", Text = "Sync", MinWidth = 72 };
        refreshBtn.OnPressed += _ => SendProgramMessage(new CargoOrdersActionMessage(CargoOrdersAction.Refresh));
        topRow.AddChild(_headerLabel);
        topRow.AddChild(refreshBtn);
        root.AddChild(topRow);

        _statusLabel = new ContentLabel
        {
            Name = "CargoOrdersStatusLabel",
            Text = string.Empty,
            FontColorOverride = Color.FromHex("#88CCCC"),
            HorizontalExpand = true,
            Visible = false
        };
        root.AddChild(_statusLabel);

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

        _withdrawAmountEdit = new ContentLineEdit
        {
            Name = "CargoWithdrawAmountEdit",
            PlaceHolder = "Withdraw $...",
            MinWidth = 96f,
            MinHeight = 25f
        };
        _withdrawBtn = new ContentButton
        {
            Name = "CargoWithdrawCashButton",
            Text = "Withdraw Cash",
            MinWidth = 108,
            Disabled = true
        };
        _withdrawBtn.OnPressed += _ =>
        {
            var amt = int.TryParse(_withdrawAmountEdit.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : 100;
            SendProgramMessage(new CargoOrdersActionMessage(
                CargoOrdersAction.WithdrawCash,
                accountId: _accountIdEdit.Text,
                pin: _pinEdit.Text,
                quantity: amt));
        };

        bankInputsRow.AddChild(_accountIdEdit);
        bankInputsRow.AddChild(_pinEdit);
        bankInputsRow.AddChild(_authBtn);
        bankInputsRow.AddChild(_logoutBtn);
        bankInputsRow.AddChild(_withdrawAmountEdit);
        bankInputsRow.AddChild(_withdrawBtn);
        bankCol.AddChild(bankInputsRow);
        bankPanel.AddChild(bankCol);
        root.AddChild(bankPanel);

        var orderMetaRow = new ContentWrapContainer
        {
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        _searchEdit = new ContentLineEdit
        {
            Name = "CargoProductSearchEdit",
            PlaceHolder = "Filter catalog...",
            MinWidth = 150f,
            MinHeight = 25f
        };
        _searchEdit.OnTextChanged += _ => RebuildCatalogList();

        _quantityEdit = new ContentLineEdit
        {
            Name = "CargoOrderQuantityEdit",
            Text = "1",
            PlaceHolder = "Qty",
            MinWidth = 54f,
            MinHeight = 25f
        };
        _requesterEdit = new ContentLineEdit
        {
            Name = "CargoOrderRequesterEdit",
            PlaceHolder = "Requester name...",
            MinWidth = 130f,
            MinHeight = 25f
        };
        _reasonEdit = new ContentLineEdit
        {
            Name = "CargoOrderReasonEdit",
            PlaceHolder = "Order reason...",
            MinWidth = 150f,
            MinHeight = 25f
        };
        orderMetaRow.AddChild(_searchEdit);
        orderMetaRow.AddChild(_quantityEdit);
        orderMetaRow.AddChild(_requesterEdit);
        orderMetaRow.AddChild(_reasonEdit);
        root.AddChild(orderMetaRow);

        _categoriesWrap = new ContentWrapContainer
        {
            Name = "CargoCategoriesWrap",
            HorizontalSeparation = 4,
            VerticalSeparation = 3
        };
        root.AddChild(_categoriesWrap);

        var split = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };

        var catalogScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };
        _productsContainer = new ContentBoxContainer
        {
            Name = "CargoProductsContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        catalogScroll.AddChild(_productsContainer);
        split.AddChild(catalogScroll);

        var ordersPanel = new ContentPanelContainer
        {
            MinWidth = 280f,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1620"),
                BorderColor = Color.FromHex("#244864"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 5,
                ContentMarginBottomOverride = 5
            }
        };
        var ordersCol = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 4
        };
        ordersCol.AddChild(new ContentLabel
        {
            Text = "ORDERS & APPROVAL QUEUE",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true
        });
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
            SeparationOverride = 3
        };
        ordersScroll.AddChild(_ordersContainer);
        ordersCol.AddChild(ordersScroll);
        ordersPanel.AddChild(ordersCol);
        split.AddChild(ordersPanel);

        root.AddChild(split);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not CargoOrdersUiState state)
            return;

        _lastState = state;
        _statusLabel.Text = state.StatusMessage;
        _statusLabel.Visible = false;
        _statusLabel.FontColorOverride = state.IsAuthenticated ? Color.FromHex("#66EEAA") : Color.FromHex("#FFD166");

        _bankAuthStatusLabel.Text = state.IsAuthenticated
            ? $"Account: {state.AuthenticatedAccountId} ({state.AuthenticatedAccountName}) | Balance: ${state.AuthenticatedBalance}"
            : "Account: Locked — enter Account ID & PIN";
        _bankAuthStatusLabel.FontColorOverride = state.IsAuthenticated ? Color.FromHex("#66EEAA") : Color.FromHex("#FFD166");

        _logoutBtn.Disabled = !state.IsAuthenticated;
        _withdrawBtn.Disabled = !state.IsAuthenticated;

        var allowedGroups = state.AllowedGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var categorySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "All" };
        foreach (var prod in _proto.EnumeratePrototypes<CargoProductPrototype>())
        {
            if (allowedGroups.Count > 0 && !allowedGroups.Contains(prod.Group.Id))
                continue;

            var cat = string.IsNullOrWhiteSpace(prod.Category) ? "General" : Loc.GetString(prod.Category);
            categorySet.Add(cat);
        }

        _categoriesWrap.RemoveAllChildren();
        foreach (var catCopy in categorySet.OrderBy(c => c == "All" ? string.Empty : c, StringComparer.OrdinalIgnoreCase))
        {
            var btn = new ContentButton
            {
                Text = catCopy,
                MinWidth = 56,
                Pressed = string.Equals(catCopy, state.SelectedCategory, StringComparison.OrdinalIgnoreCase)
            };
            btn.OnPressed += _ => SendProgramMessage(new CargoOrdersActionMessage(CargoOrdersAction.SelectCategory, category: catCopy));
            _categoriesWrap.AddChild(btn);
        }

        RebuildCatalogList();
        RebuildOrdersList(state);
    }

    private int GetRequestedQuantity()
    {
        return int.TryParse(_quantityEdit.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var q) && q > 0
            ? Math.Clamp(q, 1, 20)
            : 1;
    }

    private void RebuildCatalogList()
    {
        _productsContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        var allowedGroups = _lastState.AllowedGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var q = (_searchEdit.Text ?? string.Empty).Trim();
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

            if (!string.IsNullOrEmpty(q) &&
                !prod.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !prod.ID.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !prod.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            shown++;
            var prodId = prod.ID;
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            row.AddChild(new ContentLabel
            {
                Text = $"{prod.Name} (${prod.Cost})",
                ToolTip = prod.Description,
                HorizontalExpand = true,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#E6F4FA")
            });

            var buyBtn = new ContentButton
            {
                Name = $"CargoOrderBuyBtn_{prodId}",
                Text = "Order & Pay",
                MinWidth = 96
            };
            buyBtn.OnPressed += _ => SendProgramMessage(new CargoOrdersActionMessage(
                CargoOrdersAction.PlaceAndPayOrder,
                accountId: _accountIdEdit.Text,
                pin: _pinEdit.Text,
                productId: prodId,
                quantity: GetRequestedQuantity(),
                requester: _requesterEdit.Text,
                reason: _reasonEdit.Text));

            var queueBtn = new ContentButton
            {
                Name = $"CargoOrderQueueBtn_{prodId}",
                Text = "Request",
                MinWidth = 68
            };
            queueBtn.OnPressed += _ => SendProgramMessage(new CargoOrdersActionMessage(
                CargoOrdersAction.QueueOrder,
                productId: prodId,
                quantity: GetRequestedQuantity(),
                requester: _requesterEdit.Text,
                reason: _reasonEdit.Text));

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
        if (state.Orders.Count == 0)
        {
            _ordersContainer.AddChild(new ContentLabel
            {
                Text = "No active orders in queue.",
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        foreach (var o in state.Orders)
        {
            var orderId = o.OrderId;
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            var prodName = _proto.TryIndex<CargoProductPrototype>(o.ProductId, out var pp) ? pp.Name : o.ProductId;
            var totalCost = (pp?.Cost ?? 0) * o.Quantity;
            var statusTag = o.Approved ? "[PAID]" : "[PENDING]";
            row.AddChild(new ContentLabel
            {
                Text = $"#{o.OrderId} {statusTag} {o.Quantity}x {prodName} (${totalCost})",
                HorizontalExpand = true,
                FontColorOverride = o.Approved ? Color.FromHex("#66EEAA") : Color.FromHex("#FFD166")
            });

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
