using System.Linq;
using System.Numerics;
using Content.Client.UserInterface.Systems.Inventory.Controls;
using Content.Client.UserInterface.Systems.Storage;
using Content.Shared.IdentityManagement;
using Content.Shared.Input;
using Content.Shared.Storage;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.UI;

public sealed partial class QuickInventoryStorage : Container
{
    [Dependency] private IEntityManager entityManager = default!;
    private OxydStyler styler = default!;
    public Entity<StorageComponent> storage = new Entity<StorageComponent>();
    public Dictionary<EntityUid, SpriteView> existing = new ();
    public List<EntityUid> contained = new List<EntityUid>();
    public SpriteView containerRender;
    

    public QuickInventoryStorage()
    {
        IoCManager.InjectDependencies(this);
        styler = IoCManager.Resolve<IUserInterfaceManager>().GetUIController<OxydStyler>();
        containerRender = new SpriteView(storage.Owner, entityManager) {Scale = new Vector2(2f)};
        AddChild(containerRender);
    }
    
    public void UpdateContainer(Entity<StorageComponent>? entity)
    {
        if (entity is null)
            return;
        if(entityManager.Deleted(entity))
            return;
        storage = entity.Value;
        containerRender.SetEntity(storage.Owner);
        containerRender.ModulateSelfOverride = new Color(1f,1f,1f, 0.3f);
        UpdateContained();
    }

    public void UpdateContained()
    {
        if (IoCManager.Resolve<IGameTiming>().ApplyingState)
            return;

        if (entityManager.Deleted(storage) || storage.Comp.LifeStage == ComponentLifeStage.Deleted)
        {
            contained.Clear();
        } 
        else if (storage.Comp?.Container?.ContainedEntities is { } list)
        {
            contained = list.ToList();
        }
        else
        {
            contained.Clear();
            return;
        }

        foreach (var ent in contained)
        {
            if (existing.TryGetValue(ent, out var _))
                continue;
            var c = new SpriteView(ent, entityManager) {Scale = new Vector2(2f)};
            c.MouseFilter = MouseFilterMode.Pass;
            c.MinSize = new Vector2(32, 32);
            c.OnKeyBindDown += (args) =>
            {
                if(args.Function ==  EngineKeyFunctions.UIClick )
                    entityManager.RaisePredictiveEvent(new StorageInteractWithItemEvent(entityManager.GetNetEntity(ent), entityManager.GetNetEntity(storage)));
                //UpdateContained();
            };
            AddChild(c);
            existing[ent] = c;
        }
        var gone = existing.Keys.Except(contained).ToList();
        foreach (var ent in gone)
        {
            if (!existing.TryGetValue(ent, out var ctrl))
                continue;
            RemoveChild(ctrl);
            existing.Remove(ent);
        }

        containerRender.MinWidth = existing.Keys.Count() * 32;
        containerRender.MinHeight = 64;
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        var columns = (contained.Count + 1) / 2;
        return new Vector2(Math.Max(columns * 32f, 64f) + styler.SidePaneWidth * 2, 64f);
    }

    protected override Vector2 ArrangeOverride(Vector2 finalSize)
    {
        var index = 0;
        foreach (var elem in Children)
        {
            if (elem is not SpriteView view || view == containerRender)
                continue;

            var col = index / 2;
            var row = index % 2;
            var x = styler.SidePaneWidth + col * 32f;
            var y = row * 32f;
            view.Arrange(new UIBox2(x, y, x + 32f, y + 32f));
            index++;
        }

        var columns = (index + 1) / 2;
        var width = Math.Max(columns * 32f, 64f) + styler.SidePaneWidth * 2;
        var finalBox = new UIBox2(0f, 0f, width, 64f);
        containerRender.Arrange(finalBox);
        return finalBox.BottomRight;
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        var offset = Vector2.Zero;
        handle.DrawTexture(styler.LeftPaneTexture, offset);
        offset.X += styler.SidePaneWidth;
        while (offset.X < PixelWidth - styler.SidePaneWidth)
        {
            handle.DrawTexture(styler.MiddlePaneTexture, offset);
            offset.X += 32;
        }
        handle.DrawTexture(styler.RightPaneTexture, offset);
        base.Draw(handle);
        handle.DrawRect(new UIBox2(Vector2.One * 2, Rect.BottomRight - Rect.TopLeft - Vector2.One * 2), Color.FromHex("#16161e"), false);
    }
}
