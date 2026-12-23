using System.Numerics;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// A <see cref="PanelContainer"/> whose background is a GPU-tiled 9-slice <see cref="ContentTextureRect"/> instead of a
/// CPU-drawn <see cref="StyleBoxTexture"/>. Children are laid out inside the patch margins, like a stylebox would do.
/// </summary>
public sealed class ContentTexturePanel : PanelContainer
{
    private readonly ContentTextureRect _background = new();
    private readonly StyleBoxEmpty _contentBox = new();

    private float _patchMargin;
    private float _scale = 1f;

    public ContentTexturePanel()
    {
        // Added first so it renders behind every child declared later.
        AddChild(_background);
        _background.Mode = ContentTextureRectMode.NineSlice;
        PanelOverride = _contentBox;
    }

    public string? TexturePath
    {
        get => _background.TexturePath;
        set => _background.TexturePath = value;
    }

    /// <summary>Patch margin in texture pixels, applied to all four sides.</summary>
    public float PatchMargin
    {
        get => _patchMargin;
        set
        {
            _patchMargin = value;
            _background.PatchMargin = value;
            UpdateContentMargin();
        }
    }

    /// <summary>Uniform scale of the texture, in UI pixels per texture pixel.</summary>
    public float TextureScaleUniform
    {
        get => _scale;
        set
        {
            _scale = value;
            _background.TextureScaleUniform = value;
            UpdateContentMargin();
        }
    }

    public bool StretchPatches
    {
        get => _background.StretchPatches;
        set => _background.StretchPatches = value;
    }

    private void UpdateContentMargin()
    {
        var margin = _patchMargin * _scale;
        _contentBox.ContentMarginLeftOverride = margin;
        _contentBox.ContentMarginTopOverride = margin;
        _contentBox.ContentMarginRightOverride = margin;
        _contentBox.ContentMarginBottomOverride = margin;
        InvalidateMeasure();
    }

    protected override Vector2 ArrangeOverride(Vector2 finalSize)
    {
        base.ArrangeOverride(finalSize);

        // The background ignores the content margins and fills the whole panel.
        _background.Arrange(UIBox2.FromDimensions(Vector2.Zero, finalSize));
        return finalSize;
    }
}
