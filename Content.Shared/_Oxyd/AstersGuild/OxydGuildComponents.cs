using Content.Shared._Oxyd.Economy;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.AstersGuild;

/// <summary>
/// Components for the Eris Asters Guild port (code/modules/trade, code/modules/mining,
/// code/modules/economy). Runtime trade state lives in OxydTradeSystem on the server.
/// </summary>

/// <summary>Eris preset/trade modular console: window into OxydTradeSystem.</summary>
[RegisterComponent]
public sealed partial class OxydTradeConsoleComponent : Component
{
    /// <summary>Account the console buys with and is paid into (<see cref="OxydEconomyConfigPrototype.InvalidAccount"/> when unset).</summary>
    [ViewVariables]
    public int Account = OxydEconomyConfigPrototype.InvalidAccount;

    /// <summary>The actor who PIN-logged this console. Only they may mutate console
    /// state or spend from <see cref="Account"/>; cleared when their window closes.
    /// Server-only (this component is not networked).</summary>
    [ViewVariables]
    public EntityUid SessionActor = EntityUid.Invalid;

    /// <summary>Eris preset/trade_orders: crew-side console — Order Requests tab gains a
    /// submit-request form instead of showing only the merchant queue.</summary>
    [DataField]
    public bool RequestConsole;

    /// <summary>Currently selected station index (-1 = tree view).</summary>
    public int SelectedStation = -1;

    /// <summary>Currently selected goods category.</summary>
    public string? Category;

    /// <summary>Cart: station goods index -> count.</summary>
    public Dictionary<int, int> Cart = new();

    /// <summary>Saved carts (Eris saved_carts): named carts the merchant can reload.</summary>
    public List<OxydSavedCart> SavedCarts = new();

    /// <summary>Transaction log lines (Eris trade_log).</summary>
    public List<string> Log = new();
}

/// <summary>A named cart saved on a trade console (Eris saved_carts).</summary>
[DataDefinition]
public sealed partial class OxydSavedCart
{
    [DataField]
    public string Name = string.Empty;

    /// <summary>Trade station the cart was filled at.</summary>
    [DataField]
    public string Station = string.Empty;

    /// <summary>Station goods index -> count, captured when saved.</summary>
    [DataField]
    public Dictionary<int, int> Items = new();
}

// ATM / trade beacons / cash register / EFTPOS components live in
// Content.Shared._Oxyd.Economy (Eris economy+PDA port) — do not re-register here.

/// <summary>Eris deep_drill: slowly extracts ore stacks from the tile beneath.</summary>
[RegisterComponent]
public sealed partial class OxydDeepDrillComponent : Component
{
    /// <summary>Ores the drill can bring up, picked at random each cycle.</summary>
    [DataField]
    public List<EntProtoId> Ores = new();

    public bool Active;

    [DataField]
    public float OreEvery = 10f;

    public float Accum;
}

/// <summary>Active marker component attached while an <see cref="OxydDeepDrillComponent"/> is running.</summary>
[RegisterComponent]
public sealed partial class OxydActiveDeepDrillComponent : Component;

/// <summary>Active marker component attached while a trade console BUI is open.</summary>
[RegisterComponent]
public sealed partial class OxydActiveTradeConsoleUiComponent : Component;

/// <summary>Visual-state keys for Asters Guild machine sprites.</summary>
[Serializable, NetSerializable]
public enum OxydGuildVisuals : byte
{
    Working,
}

/// <summary>Visual layers used by Asters Guild machine sprites.</summary>
[Serializable, NetSerializable]
public enum OxydGuildVisualLayers : byte
{
    Base,
    Working,
}
