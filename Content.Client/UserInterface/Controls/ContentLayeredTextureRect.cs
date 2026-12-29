using System.Numerics;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Shared.Maths;

namespace Content.Client.UserInterface.Controls;

/// <summary>
/// A lightweight multi-layer texture display control derived from <see cref="ContentControl"/>
/// so it supports <see cref="IInputRelayTarget"/> and remote screen relaying while drawing
/// stacked entity/decal/tile textures centered with aspect ratio preserved.
/// </summary>
public sealed class ContentLayeredTextureRect : ContentControl
{
    private readonly List<Texture> _textures = new();
    private Vector2 _displaySize = new(24, 24);

    public IReadOnlyList<Texture> Textures => _textures;

    public Vector2 DisplaySize
    {
        get => _displaySize;
        set
        {
            if (_displaySize != value)
            {
                _displaySize = value;
                InvalidateMeasure();
            }
        }
    }

    public Color TextureModulate { get; set; } = Color.White;

    public ContentLayeredTextureRect()
    {
        MouseFilter = MouseFilterMode.Ignore;
        VerticalAlignment = VAlignment.Center;
        HorizontalAlignment = HAlignment.Center;
        RectClipContent = true;
    }

    public void SetTextures(IReadOnlyList<Texture>? textures)
    {
        _textures.Clear();
        if (textures != null)
        {
            for (var i = 0; i < textures.Count; i++)
                _textures.Add(textures[i]);
        }

        InvalidateMeasure();
    }

    public void ClearTextures()
    {
        if (_textures.Count == 0)
            return;

        _textures.Clear();
        InvalidateMeasure();
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        return _textures.Count > 0 ? _displaySize : Vector2.Zero;
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        if (_textures.Count == 0 || PixelWidth <= 0 || PixelHeight <= 0)
            return;

        var targetW = MathF.Min(PixelWidth, _displaySize.X * UIScale);
        var targetH = MathF.Min(PixelHeight, _displaySize.Y * UIScale);
        if (targetW <= 0f || targetH <= 0f)
            return;

        var boxX = (PixelWidth - targetW) * 0.5f;
        var boxY = (PixelHeight - targetH) * 0.5f;

        for (var i = 0; i < _textures.Count; i++)
        {
            var texture = _textures[i];
            if (texture.Width <= 0 || texture.Height <= 0)
                continue;

            var scale = MathF.Min(targetW / texture.Width, targetH / texture.Height);
            var drawW = texture.Width * scale;
            var drawH = texture.Height * scale;
            var x = boxX + (targetW - drawW) * 0.5f;
            var y = boxY + (targetH - drawH) * 0.5f;

            handle.DrawTextureRect(texture, UIBox2.FromDimensions(new Vector2(x, y), new Vector2(drawW, drawH)), TextureModulate);
        }
    }
}
