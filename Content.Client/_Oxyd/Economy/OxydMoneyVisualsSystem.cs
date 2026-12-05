using System.Linq;
using System.Numerics;
using Content.Shared.Stacks;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.Economy;

/// <summary>
/// Eris cash.dm bundle/update_icon port: composes the credit stack sprite from
/// bill/coin layers, greedily decomposing the stack count into denominations and
/// offsetting each layer deterministically in pixel units.
/// </summary>
public sealed partial class OxydMoneyVisualsSystem : EntitySystem
{
    [Dependency] private SpriteSystem _sprite = default!;

    private static readonly ProtoId<StackPrototype> OxydCreditsStack = "OxydCredits";

    // Must match the number of sprite layers on OxydCredits1.
    private const int MaxPieces = 12;

    private static readonly int[] Banknotes = { 1000, 500, 200, 100, 50, 20 };
    private static readonly int[] Coins = { 10, 5, 1 };

    [SubscribeLocalEvent]
    private void OnInit(Entity<StackComponent> ent, ref ComponentInit args)
    {
        UpdateIcon(ent);
    }

    [SubscribeLocalEvent]
    private void OnStackState(Entity<StackComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        UpdateIcon(ent);
    }

    [SubscribeLocalEvent]
    private void OnCountChanged(Entity<StackComponent> ent, ref StackCountChangedEvent args)
    {
        UpdateIcon(ent);
    }

    private void UpdateIcon(Entity<StackComponent> ent)
    {
        if (ent.Comp.StackTypeId != OxydCreditsStack)
            return;

        if (!TryComp(ent, out SpriteComponent? sprite))
            return;

        var layerCount = Math.Min(MaxPieces, sprite.AllLayers.Count());
        if (layerCount <= 0)
            return;

        var pieces = new List<int>(layerCount);
        var remaining = ent.Comp.Count;

        foreach (var group in new[] { Banknotes, Coins })
        {
            foreach (var denom in group)
            {
                while (remaining >= denom && pieces.Count < layerCount)
                {
                    pieces.Add(denom);
                    remaining -= denom;
                }
            }
        }

        if (pieces.Count == 0 && ent.Comp.Count > 0)
            pieces.Add(1);

        var seed = ent.Owner.Id;
        for (var i = 0; i < layerCount; i++)
        {
            var hasPiece = i < pieces.Count;
            _sprite.LayerSetVisible((ent.Owner, sprite), i, hasPiece);
            if (!hasPiece)
                continue;

            _sprite.LayerSetRsiState((ent.Owner, sprite), i, StateFor(pieces[i]));
            // Deterministic per-entity/per-layer pixel jitter in [-3..3, -2..3] px.
            var hash = unchecked((seed * 73856093) ^ (i * 19349663));
            var px = ((hash & 0x7FFF) % 7) - 3;
            var py = (((hash >> 15) & 0x7FFF) % 6) - 2;
            _sprite.LayerSetOffset((ent.Owner, sprite), i,
                new Vector2(px / (float) EyeManager.PixelsPerMeter, py / (float) EyeManager.PixelsPerMeter));
        }
    }

    private static RSI.StateId StateFor(int denomination) => denomination switch
    {
        1 => "cash1",
        5 => "cash5",
        10 => "cash10",
        20 => "cash20",
        50 => "cash50",
        100 => "cash100",
        200 => "cash200",
        500 => "cash500",
        _ => "cash1000",
    };
}
