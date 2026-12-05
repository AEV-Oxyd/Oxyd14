namespace Content.Client._Oxyd.UI;

/// <summary>
/// Bounding rectangles (in 32x32 sprite pixels, half-open [Left, Right) x [Top, Bottom)) for each
/// selectable body zone in <c>zone_sel.rsi</c>.
/// </summary>
public static class ZoneMasks
{
    public static UIBox2i GetBounds(ZoneTarget zone) => zone switch
    {
        ZoneTarget.Eyes => new UIBox2i(13, 4, 18, 7),
        ZoneTarget.Mouth => new UIBox2i(14, 6, 17, 9),
        ZoneTarget.Head => new UIBox2i(11, 2, 20, 9),
        ZoneTarget.Chest => new UIBox2i(11, 9, 20, 19),
        ZoneTarget.Groin => new UIBox2i(11, 18, 20, 22),
        ZoneTarget.RightArm => new UIBox2i(7, 10, 11, 21),
        ZoneTarget.LeftArm => new UIBox2i(20, 10, 24, 21),
        ZoneTarget.RightLeg => new UIBox2i(9, 20, 15, 31),
        ZoneTarget.LeftLeg => new UIBox2i(16, 20, 22, 31),
        _ => new UIBox2i(11, 9, 20, 19),
    };

    public static bool Contains(ZoneTarget zone, int x, int y)
    {
        var b = GetBounds(zone);
        return x >= b.Left && x < b.Right && y >= b.Top && y < b.Bottom;
    }
}
