using Content.Client._Oxyd.UI;
using Content.Client._Oxyd.UI.Style;
using Content.Client.CharacterInfo;
using Content.Server._Oxyd.SanityInsightAndResting;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._Oxyd.Sanity;

public partial class ClientSanityUIHandler : EntitySystem
{
    public const string FocusInsightButtonId = "fins";

    public override void Initialize()
    {
        SubscribeLocalEvent<CharacterInfoSystem.GetCharacterInfoControlsEvent>(OnGetCharacterInfoControls);
    }

    private void OnGetCharacterInfoControls(ref CharacterInfoSystem.GetCharacterInfoControlsEvent ev)
    {
        if (!TryComp<SanityComponent>(ev.Entity, out var sanityComponent))
            return;

        ev.PanelControls["Sanity"] = new SanityMenu(sanityComponent);
    }

    [SubscribeLocalEvent]
    private void OnPanelRequest(Entity<SanityComponent> ent, ref CollectEntityPanels ev)
    {
        var button = new Button
        {
            Name = FocusInsightButtonId,
            Text = "Focus Insight",
            ToolTip = "0.75x gain modifier",
            TooltipDelay = 0f,
        };
        button.StyleClasses.Add(ErisSheetlet.StyleClassErisHoloButton);
        button.OnButtonDown += _ => RaiseNetworkEvent(new RequestInternalFocus());

        if (!ev.adding.TryGetValue("IC", out var panel))
        {
            panel = new List<Control>();
            ev.adding["IC"] = panel;
        }

        panel.Add(button);
    }
}
