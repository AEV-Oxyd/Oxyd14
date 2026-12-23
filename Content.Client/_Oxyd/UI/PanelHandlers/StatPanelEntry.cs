using Robust.Client.UserInterface;

namespace Content.Client._Oxyd.UI.PanelHandlers;

/// <summary>
/// Represents an individual action, verb, or control registered inside a <see cref="StatPanel"/> category.
/// </summary>
public sealed class StatPanelEntry
{
    public string Id { get; }
    public string Category { get; }
    public Control Control { get; }

    /// <summary>
    /// Optional per-entry predicate used by the category's <see cref="IStatPanelCategoryHandler"/>
    /// to determine whether this specific control is currently available.
    /// </summary>
    public Func<bool>? IsAvailable { get; }

    /// <summary>
    /// True if this entry was contributed via <see cref="CollectEntityPanels"/> and should be cleared
    /// when the local player detaches or entity panels are re-collected.
    /// </summary>
    public bool IsEntityScoped { get; }

    public StatPanelEntry(
        string id,
        string category,
        Control control,
        Func<bool>? isAvailable = null,
        bool isEntityScoped = false)
    {
        Id = id;
        Category = category;
        Control = control;
        IsAvailable = isAvailable;
        IsEntityScoped = isEntityScoped;
    }
}
