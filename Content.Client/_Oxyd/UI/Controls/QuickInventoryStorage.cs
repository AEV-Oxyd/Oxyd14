using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared.Storage;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.UI;

public sealed partial class QuickInventoryStorage : Container, IInputRelayTarget
{
    [Dependency] private IEntityManager _entityManager = default!;
    private OxydStyler _styler = default!;
    private bool _dirty;
    private readonly List<EntityUid> _removedBuffer = new();
    private readonly HashSet<EntityUid> _containedSet = new();

    public Entity<StorageComponent> storage = new Entity<StorageComponent>();
    public Dictionary<EntityUid, SpriteView> existing = new();
    public List<EntityUid> contained = new();
    public SpriteView containerRender;

    public QuickInventoryStorage()
    {
        IoCManager.InjectDependencies(this);
        _styler = IoCManager.Resolve<IUserInterfaceManager>().GetUIController<OxydStyler>();
        containerRender = new SpriteView(storage.Owner, _entityManager) { Scale = new Vector2(2f) };
        AddChild(containerRender);
    }

    public void UpdateContainer(Entity<StorageComponent>? entity)
    {
        if (entity is null)
        {
            Clear();
            return;
        }

        if (_entityManager.Deleted(entity))
        {
            Clear();
            return;
        }

        storage = entity.Value;
        containerRender.SetEntity(storage.Owner);
        containerRender.ModulateSelfOverride = new Color(1f, 1f, 1f, 0.3f);
        UpdateContained();
    }

    public void Clear()
    {
        storage = default;
        contained.Clear();
        _containedSet.Clear();
        foreach (var ctrl in existing.Values)
            RemoveChild(ctrl);
        existing.Clear();
        _dirty = false;
        containerRender.SetEntity(EntityUid.Invalid);
    }

    public void UpdateContained()
    {
        _dirty = true;
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (!_dirty)
            return;

        _dirty = false;
        RebuildContained();
    }

    private void RebuildContained()
    {
        contained.Clear();
        _containedSet.Clear();

        if (!_entityManager.Deleted(storage) &&
            storage.Comp != null &&
            storage.Comp.LifeStage != ComponentLifeStage.Deleted &&
            storage.Comp.Container?.ContainedEntities is { } list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var ent = list[i];
                contained.Add(ent);
                _containedSet.Add(ent);
            }
        }

        for (var i = 0; i < contained.Count; i++)
        {
            var ent = contained[i];
            if (existing.ContainsKey(ent))
                continue;

            var c = new SpriteView(ent, _entityManager)
            {
                Scale = new Vector2(2f),
                MouseFilter = MouseFilterMode.Pass,
                MinSize = new Vector2(32, 32),
            };
            c.OnKeyBindDown += args =>
            {
                if (args.Function != EngineKeyFunctions.UIClick)
                    return;

                _entityManager.RaisePredictiveEvent(new StorageInteractWithItemEvent(
                    _entityManager.GetNetEntity(ent),
                    _entityManager.GetNetEntity(storage)));
                args.Handle();
            };
            AddChild(c);
            existing[ent] = c;
        }

        _removedBuffer.Clear();
        foreach (var key in existing.Keys)
        {
            if (!_containedSet.Contains(key))
                _removedBuffer.Add(key);
        }

        for (var i = 0; i < _removedBuffer.Count; i++)
        {
            var ent = _removedBuffer[i];
            if (!existing.Remove(ent, out var ctrl))
                continue;
            RemoveChild(ctrl);
        }

        containerRender.MinWidth = existing.Count * 32;
        containerRender.MinHeight = 64;
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        var columns = (contained.Count + 1) / 2;
        return new Vector2(Math.Max(columns * 32f, 64f) + _styler.SidePaneWidth * 2, 64f);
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
            var x = _styler.SidePaneWidth + col * 32f;
            var y = row * 32f;
            view.Arrange(new UIBox2(x, y, x + 32f, y + 32f));
            index++;
        }

        var columns = (index + 1) / 2;
        var width = Math.Max(columns * 32f, 64f) + _styler.SidePaneWidth * 2;
        var finalBox = new UIBox2(0f, 0f, width, 64f);
        containerRender.Arrange(finalBox);
        return finalBox.BottomRight;
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        if (PixelWidth <= 0 || PixelHeight <= 0)
            return;

        var offset = Vector2.Zero;
        handle.DrawTexture(_styler.LeftPaneTexture, offset);
        offset.X += _styler.SidePaneWidth;
        while (offset.X < PixelWidth - _styler.SidePaneWidth)
        {
            handle.DrawTexture(_styler.MiddlePaneTexture, offset);
            offset.X += 32;
        }
        handle.DrawTexture(_styler.RightPaneTexture, offset);
        base.Draw(handle);

        var rectSize = Rect.BottomRight - Rect.TopLeft;
        if (rectSize.X > 4f && rectSize.Y > 4f)
            handle.DrawRect(new UIBox2(Vector2.One * 2, rectSize - Vector2.One * 2), Color.FromHex("#16161e"), false);
    }

    public void RelayKeyBindDown(GUIBoundKeyEventArgs args) => KeyBindDown(args);
    public void RelayKeyBindUp(GUIBoundKeyEventArgs args) => KeyBindUp(args);
    public void RelayMouseMove(GUIMouseMoveEventArgs args) => MouseMove(args);
    public void RelayMouseWheel(GUIMouseWheelEventArgs args) => MouseWheel(args);
    public void RelayMouseEntered() => MouseEntered();
    public void RelayMouseExited() => MouseExited();
    public void RelayKeyHeld(GUIKeyEventArgs args) => KeyHeld(args);
    public void RelayTextEntered(GUITextEnteredEventArgs args) => TextEntered(args);
    public void RelayTextEditing(GUITextEditingEventArgs args) => TextEditing(args);
    public void RelayKeyboardFocusEntered() => KeyboardFocusEntered();
    public void RelayKeyboardFocusExited() => KeyboardFocusExited();
    public void RelayControlFocusExited() => ControlFocusExited();
}
