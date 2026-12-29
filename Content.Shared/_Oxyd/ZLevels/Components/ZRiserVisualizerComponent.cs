using Robust.Shared.Serialization;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Configures overlay sprite layers displayed on vertical Z-level risers (power cables,
/// atmospheric pipes, fiber optic trunks) when actively connected to adjacent decks above/below.
/// </summary>
[RegisterComponent]
public sealed partial class ZRiserVisualizerComponent : Component
{
    /// <summary>
    /// RSI path containing the up/down connection indicator states.
    /// </summary>
    [DataField]
    public ResPath RsiPath = new("_Oxyd/Structures/ZLevels/vertical_riser_indicators.rsi");

    /// <summary>
    /// RSI state displayed when connected to the deck above.
    /// </summary>
    [DataField(required: true)]
    public string UpState = string.Empty;

    /// <summary>
    /// RSI state displayed when connected to the deck below.
    /// </summary>
    [DataField(required: true)]
    public string DownState = string.Empty;

    /// <summary>
    /// Optional color tint applied to the upward connection indicator layer.
    /// </summary>
    [DataField]
    public Color? UpColor;

    /// <summary>
    /// Optional color tint applied to the downward connection indicator layer.
    /// </summary>
    [DataField]
    public Color? DownColor;

    /// <summary>
    /// When true, tints the connection indicator layers with <c>PipeColorVisuals.Color</c> when present.
    /// </summary>
    [DataField]
    public bool UsePipeColor;
}

[Serializable, NetSerializable]
public enum ZRiserVisuals : byte
{
    ConnectedDirections,
}

[Flags, Serializable, NetSerializable]
public enum ZRiserConnectionFlags : byte
{
    None = 0,
    Up = 1 << 0,
    Down = 1 << 1,
    Both = Up | Down,
}

public enum ZRiserVisualLayers : byte
{
    Up,
    Down,
}
