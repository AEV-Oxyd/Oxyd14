using System.Numerics;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.Message;
using Content.Client.Stylesheets;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Dedicated NTOS UI for /bin/robotics_console.nte (Robotics Control Console).
/// Displays station cyborg telemetry and optional Disable / Destroy controls.
/// </summary>
public sealed partial class RoboticsControlUiControl : ProgramUiControl
{
    [Dependency] private IEntityManager _entMan = default!;

    private readonly SpriteSystem _sprite;

    private readonly ContentBoxContainer _mainRoot;
    private readonly ContentLabel _statusLabel;
    private readonly ContentLabel _noCyborgsLabel;
    private readonly ContentBoxContainer _bodyRow;
    private readonly ContentBoxContainer _borgListBox;
    private readonly TextureRect _borgSprite;
    private readonly RichTextLabel _borgInfo;
    private readonly ContentLabel _selectCyborgLabel;
    private readonly ContentBoxContainer _borgDetailBox;
    private readonly ContentBoxContainer _dangerZone;
    private readonly ContentLabel _lockedLabel;
    private readonly ContentButton _disableBtn;
    private readonly ContentButton _destroyBtn;

    private string? _selectedAddress;
    private List<RoboticsCyborgEntryDto> _cyborgs = new();
    private bool _allowBorgControl;
    private bool _canControlDangerous;

    public RoboticsControlUiControl()
    {
        IoCManager.InjectDependencies(this);
        _sprite = _entMan.System<SpriteSystem>();

        HorizontalExpand = true;
        VerticalExpand = true;

        _mainRoot = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(6),
            SeparationOverride = 6
        };

        var headerPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#111722"),
                BorderColor = Color.FromHex("#2A4B6C"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 8,
                ContentMarginRightOverride = 8,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        var headerRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8
        };

        headerRow.AddChild(new ContentLabel
        {
            Text = "ROBOTICS CYBORG TELEMETRY",
            FontColorOverride = Color.FromHex("#55CCFF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        });

        var refreshBtn = new ContentButton
        {
            Text = "Refresh",
            MinWidth = 76
        };
        refreshBtn.OnPressed += _ => SendProgramMessage(new RoboticsControlActionMessage(RoboticsControlAction.Refresh));
        headerRow.AddChild(refreshBtn);

        headerPanel.AddChild(headerRow);
        _mainRoot.AddChild(headerPanel);

        _statusLabel = new ContentLabel
        {
            Text = "Robotics telemetry ready.",
            FontColorOverride = Color.FromHex("#AACCFF")
        };
        _mainRoot.AddChild(_statusLabel);

        _noCyborgsLabel = new ContentLabel
        {
            Text = Loc.GetString("robotics-console-no-cyborgs"),
            FontColorOverride = Color.FromHex("#8899AA"),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            VerticalExpand = true
        };
        _mainRoot.AddChild(_noCyborgsLabel);

        _bodyRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8,
            Visible = false
        };

        var listPanel = new ContentPanelContainer
        {
            MinWidth = 240,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D131D"),
                BorderColor = Color.FromHex("#22384F"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 4,
                ContentMarginRightOverride = 4,
                ContentMarginTopOverride = 4,
                ContentMarginBottomOverride = 4
            }
        };

        var listScroll = new ContentScrollContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true
        };

        _borgListBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        listScroll.AddChild(_borgListBox);
        listPanel.AddChild(listScroll);
        _bodyRow.AddChild(listPanel);

        var detailPanel = new ContentPanelContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D131D"),
                BorderColor = Color.FromHex("#22384F"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 10,
                ContentMarginRightOverride = 10,
                ContentMarginTopOverride = 10,
                ContentMarginBottomOverride = 10
            }
        };

        var detailRoot = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8
        };

        _selectCyborgLabel = new ContentLabel
        {
            Text = Loc.GetString("robotics-console-select-cyborg"),
            FontColorOverride = Color.FromHex("#8899AA"),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            VerticalExpand = true
        };
        detailRoot.AddChild(_selectCyborgLabel);

        _borgDetailBox = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 8,
            Visible = false
        };

        var topInfoRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 10
        };

        _borgSprite = new TextureRect
        {
            SetSize = new Vector2(64, 64),
            Stretch = TextureRect.StretchMode.KeepAspectCentered,
            VerticalAlignment = VAlignment.Top
        };
        topInfoRow.AddChild(_borgSprite);

        _borgInfo = new RichTextLabel
        {
            HorizontalExpand = true
        };
        topInfoRow.AddChild(_borgInfo);
        _borgDetailBox.AddChild(topInfoRow);

        _dangerZone = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 8,
            Visible = false
        };

        _disableBtn = new ContentButton
        {
            Text = Loc.GetString("robotics-console-disable-button"),
            HorizontalExpand = true
        };
        _disableBtn.OnPressed += _ =>
        {
            if (_selectedAddress != null)
                SendProgramMessage(new RoboticsControlActionMessage(RoboticsControlAction.Disable, _selectedAddress));
        };
        _dangerZone.AddChild(_disableBtn);

        _destroyBtn = new ContentButton
        {
            Text = Loc.GetString("robotics-console-destroy-button"),
            HorizontalExpand = true
        };
        _destroyBtn.StyleClasses.Add(StyleClass.Negative);
        _destroyBtn.OnPressed += _ =>
        {
            if (_selectedAddress != null)
                SendProgramMessage(new RoboticsControlActionMessage(RoboticsControlAction.Destroy, _selectedAddress));
        };
        _dangerZone.AddChild(_destroyBtn);
        _borgDetailBox.AddChild(_dangerZone);

        _lockedLabel = new ContentLabel
        {
            Text = "Research Director clearance required for remote disable/destruct.",
            FontColorOverride = Color.FromHex("#FF8888"),
            Visible = false
        };
        _borgDetailBox.AddChild(_lockedLabel);

        detailRoot.AddChild(_borgDetailBox);
        detailPanel.AddChild(detailRoot);
        _bodyRow.AddChild(detailPanel);

        _mainRoot.AddChild(_bodyRow);
        AddChild(_mainRoot);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not RoboticsControlUiState state)
            return;

        _statusLabel.Text = state.StatusMessage;
        _cyborgs = state.Cyborgs;
        _allowBorgControl = state.AllowBorgControl;
        _canControlDangerous = state.CanControlDangerous;

        if (_selectedAddress != null && !_cyborgs.Exists(c => c.Address == _selectedAddress))
            _selectedAddress = null;

        var hasCyborgs = state.HasHostConsole && _cyborgs.Count > 0;
        _noCyborgsLabel.Visible = !hasCyborgs;
        _bodyRow.Visible = hasCyborgs;

        if (!state.HasHostConsole)
            _noCyborgsLabel.Text = "No Robotics Console hardware host detected.";
        else if (_cyborgs.Count == 0)
            _noCyborgsLabel.Text = Loc.GetString("robotics-console-no-cyborgs");

        RebuildList();
        UpdateDetail();
    }

    private void RebuildList()
    {
        _borgListBox.RemoveAllChildren();
        foreach (var entry in _cyborgs)
        {
            var isSelected = entry.Address == _selectedAddress;
            var capturedAddr = entry.Address;
            var btn = new ContentButton
            {
                Text = entry.Data.Name,
                Pressed = isSelected,
                HorizontalExpand = true,
                MinHeight = 28
            };
            btn.OnPressed += _ =>
            {
                _selectedAddress = capturedAddr;
                RebuildList();
                UpdateDetail();
            };
            _borgListBox.AddChild(btn);
        }
    }

    private void UpdateDetail()
    {
        var selected = _selectedAddress != null
            ? _cyborgs.Find(c => c.Address == _selectedAddress)
            : null;

        if (selected == null)
        {
            _selectCyborgLabel.Visible = true;
            _borgDetailBox.Visible = false;
            return;
        }

        _selectCyborgLabel.Visible = false;
        _borgDetailBox.Visible = true;

        var data = selected.Data;
        if (data.ChassisSprite != null)
            _borgSprite.Texture = _sprite.Frame0(data.ChassisSprite);

        var batteryColor = data.Charge switch
        {
            < 0.2f => "#FF6C7F",
            < 0.4f => "#EF973C",
            < 0.6f => "#E8CB2D",
            < 0.8f => "#30CC19",
            _ => "#00D3B8"
        };

        var hpColor = data.HpPercent switch
        {
            < 0.2f => "#FF6C7F",
            < 0.4f => "#EF973C",
            < 0.6f => "#E8CB2D",
            < 0.8f => "#30CC19",
            _ => "#00D3B8"
        };

        var text = new FormattedMessage();
        text.AddMarkupOrThrow($"{Loc.GetString("robotics-console-model", ("name", data.ChassisName))}\n");
        text.AddMarkupOrThrow(Loc.GetString("robotics-console-designation"));
        text.AddText($" {data.Name}\n");
        text.AddMarkupOrThrow($"{Loc.GetString("robotics-console-battery", ("charge", (int) (data.Charge * 100f)), ("color", batteryColor))}\n");
        text.AddMarkupOrThrow($"{Loc.GetString("robotics-console-hp", ("hp", (int) (data.HpPercent * 100f)), ("color", hpColor))}\n");
        text.AddMarkupOrThrow($"{Loc.GetString("robotics-console-brain", ("brain", data.HasBrain))}\n");
        text.AddMarkupOrThrow(Loc.GetString("robotics-console-modules", ("count", data.ModuleCount)));
        _borgInfo.SetMessage(text);

        _dangerZone.Visible = _allowBorgControl && _canControlDangerous;
        _lockedLabel.Visible = _allowBorgControl && !_canControlDangerous;
        _disableBtn.Disabled = !data.HasBrain || !data.CanDisable;
        _destroyBtn.Disabled = false;
    }
}
