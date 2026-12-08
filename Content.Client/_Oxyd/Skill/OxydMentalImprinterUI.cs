using System.Numerics;
using System.Text;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Skills;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using static Robust.Client.UserInterface.Controls.BoxContainer;

namespace Content.Client._Oxyd.Skill;

/// <summary>Eris mental_imprinter input() picker: one button per skill showing
/// the user's base value and the imprint gain (doubled on the low-skill path).</summary>
public sealed class OxydMentalImprinterBoundUserInterface : BoundUserInterface
{
    private OxydMentalImprinterWindow? _window;

    public OxydMentalImprinterBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();
        if (_window != null)
            return;
        _window = this.CreateWindow<OxydMentalImprinterWindow>();
        _window.SkillSelected += id => SendMessage(new OxydMentalImprinterSelectMessage { SkillId = id });
        _window.OnClose += Close;
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);
        if (state is OxydMentalImprinterState s)
            _window?.UpdateState(s);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _window?.Dispose();
            _window = null;
        }
        base.Dispose(disposing);
    }
}

public sealed class OxydMentalImprinterWindow : FancyWindow
{
    public event Action<string>? SkillSelected;

    private readonly VBox _list = new() { SeparationOverride = 4 };

    public OxydMentalImprinterWindow()
    {
        Title = "Mental Imprinter";
        SetSize = new Vector2(300, 320);
        var scroll = new ScrollContainer
        {
            VerticalExpand = true,
            HorizontalExpand = true,
            Children = { _list },
        };
        ContentsContainer.AddChild(scroll);
    }

    public void UpdateState(OxydMentalImprinterState state)
    {
        _list.RemoveAllChildren();
        foreach (var skill in state.Skills)
        {
            var sb = new StringBuilder(skill.Name);
            sb.Append($"  (base {skill.Base}, +{skill.Gain}");
            if (skill.Boosted)
                sb.Append(", boosted");
            sb.Append(')');
            var id = skill.Id;
            var button = new Button { Text = sb.ToString(), HorizontalExpand = true };
            button.OnPressed += _ => SkillSelected?.Invoke(id);
            _list.AddChild(button);
        }
    }
}
