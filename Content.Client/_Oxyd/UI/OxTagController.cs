using System.Diagnostics.CodeAnalysis;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Tracks controls tagged via <see cref="OxTag"/> so client systems can locate screen regions
/// without coupling to a specific game screen implementation.
/// </summary>
public sealed partial class OxTagController : UIController
{
    [ViewVariables(VVAccess.ReadOnly)]
    private readonly Dictionary<string, List<Control>> _controls = new();

    public event Action<string, Control>? Added;
    public event Action<string, Control>? Removed;

    public IEnumerable<Control> GetControls(string tag)
    {
        if (!_controls.TryGetValue(tag, out var list))
            yield break;

        foreach (var control in list)
        {
            if (!control.Disposed)
                yield return control;
        }
    }

    public IEnumerable<T> GetControls<T>(string tag) where T : Control
    {
        if (!_controls.TryGetValue(tag, out var list))
            yield break;

        foreach (var control in list)
        {
            if (control is T typed && !typed.Disposed)
                yield return typed;
        }
    }

    public bool TryGetControl(string tag, [NotNullWhen(true)] out Control? control)
    {
        Control? fallback = null;
        if (_controls.TryGetValue(tag, out var list))
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Disposed)
                    continue;

                if (list[i].IsInsideTree)
                {
                    control = list[i];
                    return true;
                }

                fallback ??= list[i];
            }
        }

        control = fallback;
        return control is not null;
    }

    public bool TryGetControl<T>(string tag, [NotNullWhen(true)] out T? control) where T : Control
    {
        T? fallback = null;
        if (_controls.TryGetValue(tag, out var list))
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is not T typed || typed.Disposed)
                    continue;

                if (typed.IsInsideTree)
                {
                    control = typed;
                    return true;
                }

                fallback ??= typed;
            }
        }

        control = fallback;
        return control is not null;
    }

    public void RegisterControl(string tag, Control parent)
    {
        if (!_controls.TryGetValue(tag, out var list))
        {
            list = new List<Control>();
            _controls[tag] = list;
        }

        if (list.Contains(parent))
            return;

        list.Add(parent);
        Log.Debug("Registering control {tag} to {parent}", tag, parent);
        Added?.Invoke(tag, parent);
    }

    public void UnregisterControl(string tag, Control parent)
    {
        if (!_controls.TryGetValue(tag, out var list))
            return;

        if (!list.Remove(parent))
            return;

        if (list.Count == 0)
            _controls.Remove(tag);

        Log.Debug("Unregistering control {tag} from {parent}", tag, parent);
        Removed?.Invoke(tag, parent);
    }
}