using System.Collections.Concurrent;
using System.Numerics;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.ContentPack;
using Robust.Shared.Graphics;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// How <see cref="ContentTextureRect"/> fills its area.
/// </summary>
public enum ContentTextureRectMode
{
    /// <summary>The whole texture is tiled across the control.</summary>
    Tile,

    /// <summary>
    /// The texture is split by <see cref="ContentTextureRect.PatchMargin"/> into 9 pieces. Corners are drawn
    /// unscaled (apart from <see cref="ContentTextureRect.TextureScale"/>), edges and the center are tiled
    /// (or stretched when <see cref="ContentTextureRect.StretchPatches"/> is set).
    /// </summary>
    NineSlice,

    /// <summary>
    /// Drop-in replacement for the engine <see cref="TextureRect"/>: the texture is drawn once, aspect-correct and
    /// centered, and the control measures to the texture size times <see cref="ContentTextureRect.TextureScale"/>.
    /// </summary>
    Image,
}

/// <summary>
/// A texture control that fills its whole area by tiling a texture on the GPU.
/// <para>
/// <see cref="StyleBoxTexture.StretchMode.Tile"/> issues one draw call per tile from the CPU, which gets expensive
/// for large panels. In <see cref="ContentTextureRectMode.Tile"/> this control loads the texture with
/// <see cref="TextureWrapMode.Repeat"/> sampling and draws a single quad whose UV sub-region extends past the
/// texture bounds. In <see cref="ContentTextureRectMode.NineSlice"/> the repeating of a texture sub-rectangle
/// (edges / center) is done by the <c>NineSliceTile</c> shader, so each piece is still a single quad.
/// </para>
/// </summary>
public sealed partial class ContentTextureRect : Control
{
    private const string TileShaderId = "NineSliceTile";

    // Textures loaded with repeat sampling are shared between all instances.
    private static readonly ConcurrentDictionary<ResPath, OwnedTexture> RepeatTextures = new();

    [Dependency] private IResourceManager _resManager = default!;
    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IPrototypeManager _protoManager = default!;

    // One shader instance per tiled piece, because each piece has its own uniforms.
    // 0..3 = top, bottom, left, right edges; 4 = center.
    private readonly ShaderInstance?[] _tileShaders = new ShaderInstance?[5];

    private Texture? _texture;
    private ResPath? _texturePath;
    private Vector2 _textureScale = Vector2.One;
    private bool _filter;
    private ContentTextureRectMode _mode = ContentTextureRectMode.Tile;
    private float _marginLeft;
    private float _marginTop;
    private float _marginRight;
    private float _marginBottom;
    private bool _stretchPatches;
    private bool _drawCenter = true;

    public ContentTextureRect()
    {
        IoCManager.InjectDependencies(this);
        RectClipContent = true;
    }

    /// <summary>
    /// Path of the texture to tile. The texture is loaded with repeat wrapping regardless of its metadata.
    /// </summary>
    public string? TexturePath
    {
        get => _texturePath?.ToString();
        set
        {
            if (string.IsNullOrEmpty(value))
            {
                _texturePath = null;
                _texture = null;
            }
            else
            {
                _texturePath = new ResPath(value);
                _texture = GetRepeatTexture(_texturePath.Value);
            }

            InvalidateMeasure();
        }
    }

    /// <summary>
    /// Scale of a single tile, in UI pixels per texture pixel (before UI scale).
    /// </summary>
    /// <summary>
    /// Directly assigns a texture (e.g. from an RSI state). Clears <see cref="TexturePath"/>.
    /// </summary>
    public Texture? Texture
    {
        get => _texture;
        set
        {
            _texturePath = null;
            _texture = value;
            InvalidateMeasure();
        }
    }

    public Vector2 TextureScale
    {
        get => _textureScale;
        set
        {
            _textureScale = value;
            InvalidateMeasure();
        }
    }

    /// <summary>Convenience for a uniform <see cref="TextureScale"/>.</summary>
    public float TextureScaleUniform
    {
        get => _textureScale.X;
        set => TextureScale = new Vector2(value, value);
    }

    /// <summary>
    /// Whether bilinear filtering is used when tiles are not drawn 1:1. Off by default for crisp pixel art.
    /// Only affects textures loaded after the value is set.
    /// </summary>
    public bool Filter
    {
        get => _filter;
        set => _filter = value;
    }

    public ContentTextureRectMode Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            InvalidateMeasure();
        }
    }

    /// <summary>Width in texture pixels of the left 9-slice column.</summary>
    public float PatchMarginLeft
    {
        get => _marginLeft;
        set => _marginLeft = MathF.Max(0f, value);
    }

    /// <summary>Height in texture pixels of the top 9-slice row.</summary>
    public float PatchMarginTop
    {
        get => _marginTop;
        set => _marginTop = MathF.Max(0f, value);
    }

    /// <summary>Width in texture pixels of the right 9-slice column.</summary>
    public float PatchMarginRight
    {
        get => _marginRight;
        set => _marginRight = MathF.Max(0f, value);
    }

    /// <summary>Height in texture pixels of the bottom 9-slice row.</summary>
    public float PatchMarginBottom
    {
        get => _marginBottom;
        set => _marginBottom = MathF.Max(0f, value);
    }

    /// <summary>
    /// Sets all four 9-slice margins (texture pixels) and switches to <see cref="ContentTextureRectMode.NineSlice"/>.
    /// </summary>
    public float PatchMargin
    {
        get => _marginLeft;
        set
        {
            PatchMarginLeft = value;
            PatchMarginTop = value;
            PatchMarginRight = value;
            PatchMarginBottom = value;
            Mode = ContentTextureRectMode.NineSlice;
        }
    }

    /// <summary>
    /// If true, 9-slice edges and center are stretched (a plain single quad) instead of tiled.
    /// </summary>
    public bool StretchPatches
    {
        get => _stretchPatches;
        set => _stretchPatches = value;
    }

    /// <summary>
    /// If false the center piece of the 9-slice is not drawn (frame only).
    /// </summary>
    public bool DrawCenter
    {
        get => _drawCenter;
        set => _drawCenter = value;
    }

    private OwnedTexture GetRepeatTexture(ResPath path)
    {
        if (RepeatTextures.TryGetValue(path, out var cached))
            return cached;

        using var stream = _resManager.ContentFileRead(path);
        using var image = Image.Load<Rgba32>(stream);

        var loadParams = TextureLoadParameters.Default;
        loadParams.SampleParameters = new TextureSampleParameters
        {
            Filter = _filter,
            WrapMode = TextureWrapMode.Repeat,
        };

        var texture = _clyde.LoadTextureFromImage(image, path.ToString(), loadParams);
        RepeatTextures[path] = texture;
        return texture;
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);

        if (_texture == null)
            return;

        var pixelSize = PixelSize;
        if (pixelSize.X <= 0 || pixelSize.Y <= 0)
            return;

        if (_mode == ContentTextureRectMode.Image)
            DrawImage(handle, _texture, pixelSize);
        else if (_mode == ContentTextureRectMode.NineSlice)
            DrawNineSlice(handle, pixelSize);
        else
            DrawTiled(handle, _texture, UIBox2.FromDimensions(Vector2.Zero, pixelSize));
    }

    private void DrawTiled(DrawingHandleScreen handle, Texture texture, UIBox2 dest)
    {
        // Size of one tile on screen, in pixels.
        var tileX = texture.Width * _textureScale.X * UIScale;
        var tileY = texture.Height * _textureScale.Y * UIScale;
        if (tileX <= 0f || tileY <= 0f)
            return;

        // The sub-region is expressed in texture pixels and intentionally exceeds the texture size;
        // the repeat sampler wraps the coordinates for us.
        var region = new UIBox2(
            0f,
            0f,
            dest.Width / tileX * texture.Width,
            dest.Height / tileY * texture.Height);

        handle.DrawTextureRectRegion(texture, dest, region);
    }

    private void DrawNineSlice(DrawingHandleScreen handle, Vector2i pixelSize)
    {
        var texture = _texture!;
        float texW = texture.Width;
        float texH = texture.Height;
        var scaleX = _textureScale.X * UIScale;
        var scaleY = _textureScale.Y * UIScale;
        if (scaleX <= 0f || scaleY <= 0f)
            return;

        // Margins in texture pixels, clamped so opposite margins never exceed the texture.
        var ml = MathF.Min(_marginLeft, texW);
        var mr = MathF.Min(_marginRight, texW - ml);
        var mt = MathF.Min(_marginTop, texH);
        var mb = MathF.Min(_marginBottom, texH - mt);

        // Margins on screen, shrunk proportionally when the control is smaller than the frame.
        var dl = ml * scaleX;
        var dr = mr * scaleX;
        var dt = mt * scaleY;
        var db = mb * scaleY;
        if (dl + dr > pixelSize.X && dl + dr > 0f)
        {
            var f = pixelSize.X / (dl + dr);
            dl *= f;
            dr *= f;
        }

        if (dt + db > pixelSize.Y && dt + db > 0f)
        {
            var f = pixelSize.Y / (dt + db);
            dt *= f;
            db *= f;
        }

        var w = (float) pixelSize.X;
        var h = (float) pixelSize.Y;

        // Source column / row boundaries in texture pixels.
        var sx = new[] { 0f, ml, texW - mr, texW };
        var sy = new[] { 0f, mt, texH - mb, texH };
        // Destination column / row boundaries in screen pixels.
        var dx = new[] { 0f, dl, w - dr, w };
        var dy = new[] { 0f, dt, h - db, h };

        for (var row = 0; row < 3; row++)
        {
            for (var col = 0; col < 3; col++)
            {
                var dest = new UIBox2(dx[col], dy[row], dx[col + 1], dy[row + 1]);
                var src = new UIBox2(sx[col], sy[row], sx[col + 1], sy[row + 1]);
                if (dest.Width <= 0f || dest.Height <= 0f || src.Width <= 0f || src.Height <= 0f)
                    continue;

                var isCenter = row == 1 && col == 1;
                if (isCenter && !_drawCenter)
                    continue;

                var tileX = col == 1;
                var tileY = row == 1;

                // Corners, or everything when stretching, are a plain single quad.
                if ((!tileX && !tileY) || _stretchPatches)
                {
                    handle.DrawTextureRectRegion(texture, dest, src);
                    continue;
                }

                DrawTiledPiece(handle, texture, dest, src, tileX, tileY, PieceIndex(row, col), scaleX, scaleY);
            }
        }
    }

    private static int PieceIndex(int row, int col)
    {
        if (row == 0)
            return 0; // top edge
        if (row == 2)
            return 1; // bottom edge
        if (col == 0)
            return 2; // left edge
        if (col == 2)
            return 3; // right edge
        return 4; // center
    }

    private void DrawTiledPiece(
        DrawingHandleScreen handle,
        Texture texture,
        UIBox2 dest,
        UIBox2 src,
        bool tileX,
        bool tileY,
        int shaderIndex,
        float scaleX,
        float scaleY)
    {
        float texW = texture.Width;
        float texH = texture.Height;

        // Extend the source box past the piece so the quad covers `dest` at the requested scale. The tile origin
        // stays at the piece's top-left; the shader wraps UVs back into the piece.
        var srcW = tileX ? dest.Width / scaleX : src.Width;
        var srcH = tileY ? dest.Height / scaleY : src.Height;
        var region = new UIBox2(src.Left, src.Top, src.Left + srcW, src.Top + srcH);

        var shader = _tileShaders[shaderIndex] ??= _protoManager.Index<ShaderPrototype>(TileShaderId).InstanceUnique();

        // Texture V runs bottom-up, so the lowest V of the piece belongs to its bottom row.
        shader.SetParameter("innerStart", new Vector2(src.Left / texW, (texH - src.Bottom) / texH));
        shader.SetParameter("innerSize", new Vector2(src.Width / texW, src.Height / texH));

        handle.UseShader(shader);
        handle.DrawTextureRectRegion(texture, dest, region);
        handle.UseShader(null);
    }

    private static void DrawImage(DrawingHandleScreen handle, Texture texture, Vector2i pixelSize)
    {
        // Keep aspect ratio, centered.
        var scale = MathF.Min(pixelSize.X / (float) texture.Width, pixelSize.Y / (float) texture.Height);
        var size = new Vector2(texture.Width * scale, texture.Height * scale);
        var offset = (new Vector2(pixelSize.X, pixelSize.Y) - size) / 2f;
        handle.DrawTextureRect(texture, UIBox2.FromDimensions(offset, size));
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        // Image mode behaves like TextureRect; the other modes are background fills with no intrinsic size.
        if (_mode == ContentTextureRectMode.Image && _texture != null)
            return new Vector2(_texture.Width * _textureScale.X, _texture.Height * _textureScale.Y);

        return Vector2.Zero;
    }
}
