using System.Numerics;
using Content.Shared.Stacks;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.GameStates;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Client._Oxyd.Economy;

/// <summary>
/// Eris cash.dm bundle/update_icon port: composes the credit stack sprite from
/// bill/coin layers, greedily decomposing the stack count into denominations and
/// jittering each layer like Eris' random overlay offsets.
/// </summary>
public sealed class OxydMoneyVisualsSystem : EntitySystem
{
    private static readonly ProtoId<StackPrototype> OxydCreditsStack = "OxydCredits";

    private static readonly int[] Banknotes = { 1000, 500, 200, 100, 50, 20 };
    private static readonly int[] Coins = { 10, 5, 1 };

    // Must match the number of sprite layers on OxydCredits1.
    private const int MaxPieces = 12;

    [Dependency] private SpriteSystem _sprite = default!;
    [Dependency] private IRobustRandom _random = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<StackComponent, ComponentInit>(OnInit);
        // StackComponent+ComponentHandleState is owned by SharedStackSystem —
        // hook the sprite's state application instead so late-joiners repaint.
        SubscribeLocalEvent<SpriteComponent, ComponentHandleState>(OnSpriteState);
        SubscribeLocalEvent<StackComponent, StackCountChangedEvent>(OnCountChanged);
    }

    private void OnInit(Entity<StackComponent> ent, ref ComponentInit args)
    {
        UpdateIcon(ent);
    }

    private void OnSpriteState(Entity<SpriteComponent> ent, ref ComponentHandleState args)
    {
        if (TryComp<StackComponent>(ent, out var stack))
            UpdateIcon((ent.Owner, stack));
    }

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

        var pieces = new List<int>(MaxPieces);
        var remaining = ent.Comp.Count;

        foreach (var group in new[] { Banknotes, Coins })
        {
            foreach (var denom in group)
            {
                while (remaining >= denom && pieces.Count < MaxPieces)
                {
                    pieces.Add(denom);
                    remaining -= denom;
                }
            }
        }

        if (pieces.Count == 0 && ent.Comp.Count > 0)
            pieces.Add(1);

        for (var i = 0; i < MaxPieces; i++)
        {
            var hasPiece = i < pieces.Count;
            _sprite.LayerSetVisible((ent.Owner, sprite), i, hasPiece);
            if (!hasPiece)
                continue;

            _sprite.LayerSetRsiState((ent.Owner, sprite), i, StateFor(pieces[i]));
            // Eris translates each overlay by rand(-6,6), rand(-4,8) px.
            _sprite.LayerSetOffset((ent.Owner, sprite), i,
                new Vector2(_random.Next(-3, 4), _random.Next(-2, 4)));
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
