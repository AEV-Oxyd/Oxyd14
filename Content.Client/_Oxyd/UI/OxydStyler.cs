using Content.Client.Resources;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface.Controllers;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Caches shared 64px-tall pane textures used by <see cref="QuickInventoryStorage"/>.
/// Panel layout scaling is owned by each screen (e.g. <see cref="ErisUIGameScreen"/>),
/// and visual styling is handled declaratively via <see cref="Style.ErisSheetlet"/>.
/// </summary>
public sealed partial class OxydStyler : UIController
{
    [Dependency] private IResourceCache _res = default!;

    public Texture LeftPaneTexture { get; private set; } = default!;
    public Texture MiddlePaneTexture { get; private set; } = default!;
    public Texture RightPaneTexture { get; private set; } = default!;
    public int SidePaneWidth { get; } = 11;

    public override void Initialize()
    {
        base.Initialize();
        LeftPaneTexture = _res.GetTexture("/Textures/Oxyd/erisported/UI/ErisStyle64LeftPane.png");
        MiddlePaneTexture = _res.GetTexture("/Textures/Oxyd/erisported/UI/ErisStyle64MiddlePane.png");
        RightPaneTexture = _res.GetTexture("/Textures/Oxyd/erisported/UI/ErisStyle64RightPane.png");
    }
}
