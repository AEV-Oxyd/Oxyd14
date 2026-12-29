using System.Numerics;
using Content.Shared.Maps;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Content.Client.Mapping;

/// <summary>
/// Resolves editor/spawn-panel preview textures for <see cref="ContentTileDefinition"/> tiles.
/// Handles tiles whose in-world <see cref="ContentTileDefinition.Sprite"/> is transparent or base-only
/// (e.g. Eris bordered floors and <c>Lattice</c>, whose visible art comes from <see cref="ContentTileDefinition.BorderSprites"/>
/// rim decals) as well as explicit <see cref="ContentTileDefinition.EditorSprite"/> overrides.
/// </summary>
public static class TilePreviewHelper
{
    private const string DefaultBorderPreviewState = "00";
    private const string FallbackLatticePreviewState = "0f";
    private const string TexturesPrefix = "/Textures/";

    /// <summary>
    /// Appends one or more preview textures for <paramref name="tile"/> into <paramref name="output"/>.
    /// </summary>
    public static void PopulatePreviewTextures(
        ContentTileDefinition tile,
        IResourceCache resources,
        SpriteSystem spriteSystem,
        List<Texture> output)
    {
        // 1. Explicit YAML override strictly for mapping / tile spawn UIs.
        if (tile.EditorSprite != null)
        {
            output.Add(spriteSystem.Frame0(tile.EditorSprite));
            return;
        }

        // 2. Border-decal tiles (Eris floors, Plating, Underplating, Lattice):
        //    use the precomposed isolated border RSI state ("00") so tiles with transparent
        //    or flat base sprites display their actual recognizable floor/lattice art.
        if (tile.BorderSprites is { } borderRsiPath &&
            TryGetBorderPreviewTexture(resources, borderRsiPath, out var borderTex))
        {
            if (tile.BorderRotate && TryGetBaseTileTexture(tile, resources, out var baseTex))
                output.Add(baseTex);

            output.Add(borderTex);
            return;
        }

        // 3. Open Z cutouts (OpenSpace / StairwellOpen) use a fully transparent base PNG;
        //    leave empty so tile-grid views display a clear name fallback instead of a blank box.
        if (tile.OpenFloorZ)
            return;

        // 4. Standard tile base sprite (cropped to the first variant when multi-variant).
        if (TryGetBaseTileTexture(tile, resources, out var normalTex))
            output.Add(normalTex);
    }

    /// <summary>
    /// Resolves a single <see cref="SpriteSpecifier"/> suitable for hotbar/action icons.
    /// </summary>
    public static SpriteSpecifier? GetPreviewSpriteSpecifier(
        ContentTileDefinition tile,
        IResourceCache resources)
    {
        if (tile.EditorSprite != null)
            return tile.EditorSprite;

        if (tile.BorderSprites is { } borderRsiPath &&
            TryGetBorderPreviewState(resources, borderRsiPath, out var stateName))
        {
            var raw = borderRsiPath.ToString();
            var relative = raw.StartsWith(TexturesPrefix, StringComparison.OrdinalIgnoreCase)
                ? raw[TexturesPrefix.Length..]
                : raw.TrimStart('/');
            return new SpriteSpecifier.Rsi(new ResPath(relative), stateName);
        }

        if (!tile.MapAtmosphere && !tile.OpenFloorZ && tile.Sprite is { } sprite)
            return new SpriteSpecifier.Texture(sprite);

        return null;
    }

    private static bool TryGetBorderPreviewTexture(
        IResourceCache resources,
        ResPath rsiPath,
        out Texture texture)
    {
        if (resources.TryGetResource<RSIResource>(rsiPath, out var rsiRes))
        {
            if (rsiRes.RSI.TryGetState(DefaultBorderPreviewState, out var state00))
            {
                texture = state00.Frame0;
                return true;
            }

            if (rsiRes.RSI.TryGetState(FallbackLatticePreviewState, out var state0f))
            {
                texture = state0f.Frame0;
                return true;
            }

            foreach (var fallback in rsiRes.RSI)
            {
                texture = fallback.Frame0;
                return true;
            }
        }

        texture = default!;
        return false;
    }

    private static bool TryGetBorderPreviewState(
        IResourceCache resources,
        ResPath rsiPath,
        out string stateName)
    {
        if (resources.TryGetResource<RSIResource>(rsiPath, out var rsiRes))
        {
            if (rsiRes.RSI.TryGetState(DefaultBorderPreviewState, out _))
            {
                stateName = DefaultBorderPreviewState;
                return true;
            }

            if (rsiRes.RSI.TryGetState(FallbackLatticePreviewState, out _))
            {
                stateName = FallbackLatticePreviewState;
                return true;
            }
        }

        stateName = string.Empty;
        return false;
    }

    private static bool TryGetBaseTileTexture(
        ContentTileDefinition tile,
        IResourceCache resources,
        out Texture texture)
    {
        if (tile.Sprite is not { } spritePath ||
            !resources.TryGetResource<TextureResource>(spritePath, out var texRes))
        {
            texture = default!;
            return false;
        }

        var raw = texRes.Texture;
        if (tile.Variants > 1 && raw.Width >= tile.Variants)
        {
            var variantWidth = raw.Width / tile.Variants;
            if (variantWidth > 0 && variantWidth < raw.Width)
            {
                texture = new AtlasTexture(raw, UIBox2.FromDimensions(Vector2.Zero, new Vector2(variantWidth, raw.Height)));
                return true;
            }
        }

        texture = raw;
        return true;
    }
}
