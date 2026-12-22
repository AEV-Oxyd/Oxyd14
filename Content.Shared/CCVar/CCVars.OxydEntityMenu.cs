using Robust.Shared.Configuration;

namespace Content.Shared.CCVar;

public sealed partial class CCVars
{
    /// <summary>
    /// Comma-separated list of selected entity menu categories (persisted across sessions).
    /// Includes the virtual "Oxyd" category for entities whose ID starts with "Oxyd".
    /// </summary>
    public static readonly CVarDef<string> OxydEntityMenuCategories =
        CVarDef.Create("oxyd.entity_menu_categories", "", CVar.ARCHIVE | CVar.CLIENTONLY);

    /// <summary>
    /// Comma-separated tag filter for the content-side entity spawn menu.
    /// </summary>
    public static readonly CVarDef<string> OxydEntityMenuTags =
        CVarDef.Create("oxyd.entity_menu_tags", "", CVar.ARCHIVE | CVar.CLIENTONLY);

    /// <summary>
    /// Whether the content-side entity spawn menu displays icon-only boxes instead of list rows.
    /// </summary>
    public static readonly CVarDef<bool> OxydEntityMenuIconView =
        CVarDef.Create("oxyd.entity_menu_icon_view", false, CVar.ARCHIVE | CVar.CLIENTONLY);

    /// <summary>
    /// Whether the content-side entity spawn menu uses compact sizing for rows and icon tiles.
    /// </summary>
    public static readonly CVarDef<bool> OxydEntityMenuCompactMode =
        CVarDef.Create("oxyd.entity_menu_compact", false, CVar.ARCHIVE | CVar.CLIENTONLY);
}
