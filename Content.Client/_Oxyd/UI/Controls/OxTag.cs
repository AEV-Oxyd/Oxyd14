using Robust.Client.UserInterface;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Marker control that registers its parent control under <see cref="Tag"/> in <see cref="OxTagController"/>.
/// Invisible and input-transparent so it does not affect layout or pointer handling.
/// </summary>
public sealed partial class OxTag : Control
{
    private Control? _registeredParent;

    public OxTag()
    {
        Visible = false;
        MouseFilter = MouseFilterMode.Ignore;
    }

    public string Tag
    {
        get;
        set
        {
            if (field == value)
                return;

            var controller = UserInterfaceManager.GetUIController<OxTagController>();
            if (_registeredParent is not null)
            {
                if (field != string.Empty)
                    controller.UnregisterControl(field, _registeredParent);
                if (value != string.Empty)
                    controller.RegisterControl(value, _registeredParent);
            }

            field = value;
        }
    } = string.Empty;

    protected override void Parented(Control parent)
    {
        base.Parented(parent);
        _registeredParent = parent;
        if (Tag == string.Empty)
            return;

        UserInterfaceManager.GetUIController<OxTagController>().RegisterControl(Tag, _registeredParent);
    }

    protected override void Deparented()
    {
        base.Deparented();
        if (Tag == string.Empty || _registeredParent is null)
            return;

        UserInterfaceManager.GetUIController<OxTagController>().UnregisterControl(Tag, _registeredParent);
        _registeredParent = null;
    }
}