using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Economy;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using static Robust.Client.UserInterface.Controls.BoxContainer;

namespace Content.Client._Oxyd.Economy;

public sealed class OxydAtmBoundUserInterface : BoundUserInterface
{
    private OxydAtmWindow? _window;

    public OxydAtmBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();
        _window = this.CreateWindowCenteredLeft<OxydAtmWindow>();
        _window.OnLogin += (acct, pin) => SendMessage(new OxydAtmLoginMessage { AccountNumber = acct, Pin = pin });
        _window.OnLogout += () => SendMessage(new OxydAtmLogoutMessage());
        _window.OnWithdraw += amount => SendMessage(new OxydAtmWithdrawMessage { Amount = amount });
        _window.OnTransfer += (target, amount) =>
            SendMessage(new OxydAtmTransferMessage { TargetAccount = target, Amount = amount });
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);
        if (state is OxydAtmUiState s)
            _window?.UpdateState(s);
    }
}

public sealed class OxydAtmWindow : FancyWindow
{
    public event Action<int, int>? OnLogin;
    public event Action? OnLogout;
    public event Action<int>? OnWithdraw;
    public event Action<int, int>? OnTransfer;

    private readonly Label _status = new();
    private readonly Label _error = new() { Visible = false };
    private readonly BoxContainer _loginRow;
    private readonly BoxContainer _withdrawRow;
    private readonly BoxContainer _transferRow;
    private readonly LineEdit _account = new() { PlaceHolder = "Account #", MinWidth = 120 };
    private readonly LineEdit _pin = new() { PlaceHolder = "PIN", MinWidth = 90 };
    private readonly LineEdit _withdrawAmount = new() { PlaceHolder = "Withdraw amount", MinWidth = 120 };
    private readonly LineEdit _amount = new() { PlaceHolder = "Transfer amount", MinWidth = 120 };
    private readonly Label _targetLabel = new() { MinWidth = 160 };
    private readonly Button _accountsToggle = new() { Text = "Accounts" };
    private readonly BoxContainer _accountsBox = new()
    {
        Orientation = LayoutOrientation.Vertical,
        Visible = false,
    };
    private readonly GridContainer _accountsGrid = new()
    {
        Columns = 3,
    };
    private int _selectedTarget;
    private bool _accountsOpen;
    private readonly BoxContainer _root;

    public OxydAtmWindow()
    {
        Title = "ATM";
        SetSize = new Vector2(480, 420);

        _root = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            Margin = new Thickness(8),
            SeparationOverride = 6,
            VerticalExpand = true,
            HorizontalExpand = true,
        };

        _root.AddChild(_status);
        _root.AddChild(_error);

        _loginRow = new BoxContainer { Orientation = LayoutOrientation.Horizontal, SeparationOverride = 6 };
        _account.HorizontalExpand = true;
        _loginRow.AddChild(_account);
        _loginRow.AddChild(_pin);
        var loginBtn = new Button { Text = "Login" };
        loginBtn.OnPressed += _ =>
        {
            int.TryParse(_account.Text, out var a);
            int.TryParse(_pin.Text, out var p);
            OnLogin?.Invoke(a, p);
        };
        var logoutBtn = new Button { Text = "Logout" };
        logoutBtn.OnPressed += _ => OnLogout?.Invoke();
        _loginRow.AddChild(loginBtn);
        _loginRow.AddChild(logoutBtn);
        _root.AddChild(_loginRow);

        _withdrawRow = new BoxContainer { Orientation = LayoutOrientation.Horizontal, SeparationOverride = 6 };
        _withdrawAmount.HorizontalExpand = true;
        _withdrawRow.AddChild(_withdrawAmount);
        var withdrawBtn = new Button { Text = "Withdraw" };
        withdrawBtn.OnPressed += _ =>
        {
            int.TryParse(_withdrawAmount.Text, out var amount);
            OnWithdraw?.Invoke(amount);
        };
        _withdrawRow.AddChild(withdrawBtn);
        _root.AddChild(_withdrawRow);

        _transferRow = new BoxContainer { Orientation = LayoutOrientation.Horizontal, SeparationOverride = 6 };
        _targetLabel.Text = "Target: none";
        _accountsToggle.OnPressed += _ =>
        {
            _accountsOpen = !_accountsOpen;
            _accountsBox.Visible = _accountsOpen;
            _accountsToggle.Text = _accountsOpen ? "Hide accounts" : "Accounts";
        };
        _transferRow.AddChild(_targetLabel);
        _transferRow.AddChild(_accountsToggle);
        _transferRow.AddChild(_amount);
        var transferBtn = new Button { Text = "Transfer" };
        transferBtn.OnPressed += _ =>
        {
            int.TryParse(_amount.Text, out var a);
            OnTransfer?.Invoke(_selectedTarget, a);
        };
        _transferRow.AddChild(transferBtn);
        _root.AddChild(_transferRow);

        _accountsBox.AddChild(new ErisItemLabel("Accounts"));
        _accountsGrid.AddChild(new Label { Text = "ID" });
        _accountsGrid.AddChild(new Label { Text = "Owner" });
        _accountsGrid.AddChild(new Label { Text = "" });
        _accountsBox.AddChild(_accountsGrid);
        _root.AddChild(_accountsBox);

        var depositRow = new BoxContainer { Orientation = LayoutOrientation.Horizontal };
        depositRow.AddChild(new Label { Text = "Insert a Credit stack on the machine to deposit." });
        _root.AddChild(depositRow);

        ContentsContainer.AddChild(_root);
    }

    public void UpdateState(OxydAtmUiState state)
    {
        _error.Visible = state.Error != null;
        _error.Text = state.Error ?? string.Empty;
        _status.Text = state.LoggedIn
            ? $"#{state.AccountNumber} {state.OwnerName} — {state.Balance}cr"
            : "Not logged in";

        // Login row only makes sense logged out; withdraw/transfer only logged in.
        _loginRow.Visible = !state.LoggedIn;
        _withdrawRow.Visible = state.LoggedIn;
        _transferRow.Visible = state.LoggedIn;

        RebuildAccounts(state);
    }

    private void RebuildAccounts(OxydAtmUiState state)
    {
        foreach (var child in _accountsGrid.Children.ToList())
        {
            _accountsGrid.RemoveChild(child);
            child.Dispose();
        }

        _accountsGrid.AddChild(new Label { Text = "ID" });
        _accountsGrid.AddChild(new Label { Text = "Owner" });
        _accountsGrid.AddChild(new Label { Text = "" });

        foreach (var account in state.Accounts)
        {
            var number = account.Number;
            _accountsGrid.AddChild(new Label { Text = $"#{number}" });
            _accountsGrid.AddChild(new Label { Text = account.Name });
            var select = new Button { Text = "Select" };
            select.OnPressed += _ =>
            {
                _selectedTarget = number;
                _targetLabel.Text = $"Target: #{number} {account.Name}";
            };
            _accountsGrid.AddChild(select);
        }

        if (_selectedTarget != 0 && state.Accounts.All(a => a.Number != _selectedTarget))
        {
            _selectedTarget = 0;
            _targetLabel.Text = "Target: none";
        }
    }
}
