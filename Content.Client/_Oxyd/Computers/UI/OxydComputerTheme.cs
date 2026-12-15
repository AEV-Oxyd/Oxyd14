using Content.Shared._Oxyd.Computers;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.UI;

/// <summary>
/// Shared palette constants used across NTOS desktop, PDA, Network Core OS, and app UIs.
/// </summary>
public static class OxydComputerTheme
{
    public static readonly Color BezelBackground = Color.FromHex("#11151C");
    public static readonly Color ScreenBackground = Color.FromHex("#080D14");
    public static readonly Color CardBackground = Color.FromHex("#0D1724");
    public static readonly Color PanelBackground = Color.FromHex("#0F1A28");
    public static readonly Color HeaderBackground = Color.FromHex("#0A131E");

    public static readonly Color AccentCyan = Color.FromHex("#00D4FF");
    public static readonly Color AccentTeal = Color.FromHex("#24526E");
    public static readonly Color AccentBlueDim = Color.FromHex("#1F4B66");
    public static readonly Color TextPrimary = Color.FromHex("#D6EEF8");
    public static readonly Color TextSecondary = Color.FromHex("#88B8CE");
    public static readonly Color TextMuted = Color.FromHex("#7B95A6");

    public static readonly Color Success = Color.FromHex("#66EEAA");
    public static readonly Color Warning = Color.FromHex("#FFD166");
    public static readonly Color Error = Color.FromHex("#FF6B6B");

    public static Color GetToastBorderColor(ComputerToastSeverity severity) => severity switch
    {
        ComputerToastSeverity.Success => Success,
        ComputerToastSeverity.Warning => Warning,
        ComputerToastSeverity.Error => Error,
        _ => AccentCyan
    };

    public static Color GetToastBackgroundColor(ComputerToastSeverity severity) => severity switch
    {
        ComputerToastSeverity.Success => Color.FromHex("#0C231D"),
        ComputerToastSeverity.Warning => Color.FromHex("#241C0C"),
        ComputerToastSeverity.Error => Color.FromHex("#281014"),
        _ => Color.FromHex("#0C1C2B")
    };
}
