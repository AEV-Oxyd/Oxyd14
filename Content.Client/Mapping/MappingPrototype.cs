using Content.Shared.Decals;
using Content.Shared.Maps;
using Robust.Shared.Prototypes;

namespace Content.Client.Mapping;

/// <summary>
///     Used to represent a button's data in the mapping editor.
/// </summary>
public sealed class MappingPrototype
{
    /// <summary>
    ///     The prototype instance, if any.
    ///     Can be one of <see cref="EntityPrototype"/>, <see cref="ContentTileDefinition"/> or <see cref="DecalPrototype"/>.
    ///     If null, this is a folder/category node (such as Power, Cabling, or Oxyd Floors).
    /// </summary>
    public readonly IPrototype? Prototype;

    /// <summary>
    ///     The text to display on the UI for this button.
    /// </summary>
    public readonly string Name;

    /// <summary>
    ///     Which other prototypes (buttons) this one is nested inside of.
    /// </summary>
    public List<MappingPrototype>? Parents;

    /// <summary>
    ///     Which other prototypes (buttons) are nested inside this one.
    /// </summary>
    public List<MappingPrototype>? Children;

    /// <summary>
    ///     If non-null, this node is a user-editable category or subcategory with this display leaf name.
    /// </summary>
    public string? CategoryName;

    /// <summary>
    ///     If non-null, the full slash-separated category path (e.g. "Power/Cabling") for this category node.
    /// </summary>
    public string? CategoryPath;

    /// <summary>
    ///     If non-null, this node is an item entry inside the named user-editable category path.
    /// </summary>
    public string? OwnerCategoryPath;

    /// <summary>
    ///     When true on a category node, its direct prototype children render as an inline sprite-tile grid.
    /// </summary>
    public bool ShowInTileMode;

    public MappingPrototype(IPrototype? prototype, string name)
    {
        Prototype = prototype;
        Name = name;
    }
}
