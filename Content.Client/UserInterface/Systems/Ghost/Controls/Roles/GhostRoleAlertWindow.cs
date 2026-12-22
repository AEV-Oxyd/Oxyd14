using System.Numerics;
using Content.Shared.Ghost.Roles;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;

namespace Content.Client.UserInterface.Systems.Ghost.Controls.Roles;

/// <summary>
/// Popup alert shown to ghosts who opted into a ghost role's lottery alert preference.
/// </summary>
public sealed class GhostRoleAlertWindow : DefaultWindow
{
    public event Action? OnOpenRolesPressed;

    public GhostRoleAlertWindow(GhostRoleLotteryAlertEvent ev)
    {
        Title = ev.IsRaffle ? $"Ghost Role Lottery: {ev.Name}" : $"Ghost Role Available: {ev.Name}";
        MinSize = new Vector2(360, 180);

        var categoryText = ev.Category switch
        {
            GhostRoleCategory.Antagonistic => "Antagonistic",
            GhostRoleCategory.Neutral => "Neutral",
            GhostRoleCategory.FriendlyNpc => "Friendly NPC",
            _ => ev.Category.ToString()
        };

        var root = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 8,
            Margin = new Thickness(8),
        };

        root.AddChild(new Label
        {
            Text = $"{ev.Name} ({categoryText})",
            StyleClasses = { "LabelHeading" },
        });

        root.AddChild(new Label
        {
            Text = ev.Description,
        });

        var buttons = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Horizontal,
            SeparationOverride = 8,
            HorizontalAlignment = HAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
        };

        var joinButton = new Button
        {
            Text = ev.IsRaffle ? "Open Roles / Join Lottery" : "Open Ghost Roles",
        };
        joinButton.OnPressed += _ =>
        {
            OnOpenRolesPressed?.Invoke();
            Close();
        };

        var dismissButton = new Button
        {
            Text = "Dismiss",
        };
        dismissButton.OnPressed += _ => Close();

        buttons.AddChild(joinButton);
        buttons.AddChild(dismissButton);
        root.AddChild(buttons);

        Contents.AddChild(root);
    }
}
