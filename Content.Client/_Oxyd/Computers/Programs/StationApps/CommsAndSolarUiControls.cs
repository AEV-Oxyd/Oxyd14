using System.Globalization;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Communications Console UI (<c>/bin/comms_console.nte</c>).
/// </summary>
public sealed class CommsConsoleUiControl : ProgramUiControl
{
    private readonly ContentLabel _statusLabel;
    private readonly ContentBoxContainer _authorizedBody;
    private readonly ContentPanelContainer _lockedBanner;
    private readonly ContentLabel _lockedBannerLabel;
    private readonly ContentLineEdit _announcementEdit;
    private readonly ContentButton _broadcastBtn;
    private readonly ContentWrapContainer _alertLevelsWrap;

    public CommsConsoleUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(8),
            SeparationOverride = 6
        };

        var headerRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        headerRow.AddChild(new ContentLabel
        {
            Text = "STATION COMMUNICATIONS & ALERT CONSOLE",
            FontColorOverride = Color.FromHex("#00D4FF"),
            HorizontalExpand = true,
            VerticalAlignment = VAlignment.Center
        });
        root.AddChild(headerRow);

        _statusLabel = new ContentLabel
        {
            Name = "CommsStatusLabel",
            Text = "Ready",
            FontColorOverride = Color.FromHex("#88CCCC"),
            HorizontalExpand = true
        };
        root.AddChild(_statusLabel);

        _lockedBanner = new ContentPanelContainer
        {
            Name = "CommsLockedBanner",
            HorizontalExpand = true,
            VerticalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0D1520"),
                BorderColor = Color.FromHex("#AA5533"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 16,
                ContentMarginRightOverride = 16,
                ContentMarginTopOverride = 16,
                ContentMarginBottomOverride = 16
            }
        };
        _lockedBannerLabel = new ContentLabel
        {
            Text = "COMMAND AUTHORIZATION REQUIRED — Swipe Command ID card to unlock.",
            FontColorOverride = Color.FromHex("#FFD166"),
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center
        };
        _lockedBanner.AddChild(_lockedBannerLabel);
        root.AddChild(_lockedBanner);

        _authorizedBody = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            SeparationOverride = 6
        };

        _announcementEdit = new ContentLineEdit
        {
            Name = "CommsAnnouncementEdit",
            PlaceHolder = "Enter station-wide announcement...",
            HorizontalExpand = true,
            MinHeight = 32f
        };
        _broadcastBtn = new ContentButton
        {
            Name = "CommsBroadcastButton",
            Text = "Broadcast Announcement",
            MinWidth = 160
        };
        _broadcastBtn.OnPressed += _ =>
        {
            SendProgramMessage(new CommsConsoleActionMessage(CommsConsoleAction.BroadcastAnnouncement, _announcementEdit.Text));
            _announcementEdit.Text = string.Empty;
        };

        _authorizedBody.AddChild(_announcementEdit);
        _authorizedBody.AddChild(_broadcastBtn);

        _authorizedBody.AddChild(new ContentLabel
        {
            Text = "STATION ALERT LEVEL:",
            FontColorOverride = Color.FromHex("#FFD166")
        });
        _alertLevelsWrap = new ContentWrapContainer
        {
            HorizontalSeparation = 6,
            VerticalSeparation = 4
        };
        _authorizedBody.AddChild(_alertLevelsWrap);
        root.AddChild(_authorizedBody);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not CommsConsoleUiState state)
            return;

        if (!state.IsOnline || !state.CanBroadcast)
        {
            _authorizedBody.Visible = false;
            _lockedBanner.Visible = true;
            _lockedBannerLabel.Text = !state.IsOnline
                ? "NETWORK OFFLINE — Active Station Network Router connection required."
                : "COMMAND AUTHORIZATION REQUIRED — Swipe Command ID card to unlock.";
            _statusLabel.Text = state.StatusMessage;
            _statusLabel.Visible = false;
            _alertLevelsWrap.RemoveAllChildren();
            return;
        }

        _authorizedBody.Visible = true;
        _lockedBanner.Visible = false;
        _statusLabel.Text = $"Current Alert: {state.CurrentAlertLevel.ToUpperInvariant()} | {state.StatusMessage}";
        _statusLabel.Visible = false;
        _broadcastBtn.Disabled = false;

        _alertLevelsWrap.RemoveAllChildren();
        foreach (var lvl in state.AvailableAlertLevels)
        {
            var lvlCopy = lvl;
            var btn = new ContentButton
            {
                Name = $"CommsAlertBtn_{lvlCopy}",
                Text = lvlCopy.ToUpperInvariant(),
                Pressed = string.Equals(lvlCopy, state.CurrentAlertLevel, StringComparison.OrdinalIgnoreCase),
                Disabled = !state.CanBroadcast,
                MinWidth = 76
            };
            btn.OnPressed += _ => SendProgramMessage(new CommsConsoleActionMessage(CommsConsoleAction.SetAlertLevel, lvlCopy));
            _alertLevelsWrap.AddChild(btn);
        }
    }
}

/// <summary>
/// Solar Control Console UI (<c>/bin/solar_control.nte</c>).
/// </summary>
public sealed class SolarControlUiControl : ProgramUiControl
{
    private readonly ContentLabel _telemetryLabel;
    private readonly ContentLabel _statusLabel;
    private readonly ContentLineEdit _angleEdit;
    private readonly ContentLineEdit _velocityEdit;

    public SolarControlUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(8),
            SeparationOverride = 6
        };

        root.AddChild(new ContentLabel
        {
            Text = "SOLAR ARRAY TRACKING CONTROLLER",
            FontColorOverride = Color.FromHex("#FFE066"),
            HorizontalExpand = true
        });

        _telemetryLabel = new ContentLabel
        {
            Name = "SolarTelemetryLabel",
            Text = "Syncing solar array...",
            FontColorOverride = Color.FromHex("#E0F7FA"),
            HorizontalExpand = true
        };
        root.AddChild(_telemetryLabel);

        var angleRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _angleEdit = new ContentLineEdit
        {
            Name = "SolarAngleEdit",
            PlaceHolder = "Panel Angle (deg)...",
            HorizontalExpand = true
        };
        var setAngleBtn = new ContentButton { Name = "SolarSetAngleBtn", Text = "Set Angle", MinWidth = 96 };
        setAngleBtn.OnPressed += _ =>
        {
            if (float.TryParse(_angleEdit.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var deg))
                SendProgramMessage(new SolarControlActionMessage(SolarControlAction.SetAngle, deg));
        };
        angleRow.AddChild(_angleEdit);
        angleRow.AddChild(setAngleBtn);
        root.AddChild(angleRow);

        var velRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 6
        };
        _velocityEdit = new ContentLineEdit
        {
            Name = "SolarVelocityEdit",
            PlaceHolder = "Tracking Velocity (deg/min)...",
            HorizontalExpand = true
        };
        var setVelBtn = new ContentButton { Name = "SolarSetVelocityBtn", Text = "Set Velocity", MinWidth = 96 };
        setVelBtn.OnPressed += _ =>
        {
            if (float.TryParse(_velocityEdit.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var vel))
                SendProgramMessage(new SolarControlActionMessage(SolarControlAction.SetVelocity, vel));
        };
        velRow.AddChild(_velocityEdit);
        velRow.AddChild(setVelBtn);
        root.AddChild(velRow);

        _statusLabel = new ContentLabel
        {
            Text = "",
            FontColorOverride = Color.FromHex("#88CCCC"),
            HorizontalExpand = true
        };
        root.AddChild(_statusLabel);
        AddChild(root);
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not SolarControlUiState state)
            return;

        _telemetryLabel.Text =
            $"Panel Angle: {state.PanelAngleDegrees:0.0}°\n" +
            $"Tracking Velocity: {state.AngularVelocityDegreesPerMin:0.00}°/min\n" +
            $"Sun Direction: {state.SunAngleDegrees:0.0}°\n" +
            $"Total Solar Output: {state.TotalPowerWatts:0} W";
        _statusLabel.Text = state.StatusMessage;
    }
}
