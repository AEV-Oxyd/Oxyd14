using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.ResourceManagement;

namespace Content.Client.Mapping;

/// <summary>
/// Icon action button for the mapping toolbar, built on <see cref="ContentButton"/>
/// so it uses Oxyd styling and supports <see cref="IInputRelayTarget"/>.
/// </summary>
public sealed partial class MappingActionsButton : ContentButton
{
    [Dependency] private IResourceCache _resources = default!;

    private string? _texturePath;

    public string? TexturePath
    {
        get => _texturePath;
        set
        {
            if (_texturePath == value)
                return;

            _texturePath = value;
            Icon = string.IsNullOrEmpty(value)
                ? null
                : _resources.GetResource<TextureResource>(value).Texture;
        }
    }

    public MappingActionsButton()
    {
        IoCManager.InjectDependencies(this);

        ToggleMode = true;
        MinSize = new Vector2(30, 30);
        MaxSize = new Vector2(30, 30);
        IconSize = new Vector2(16, 16);
        TooltipDelay = 0f;
    }
}
