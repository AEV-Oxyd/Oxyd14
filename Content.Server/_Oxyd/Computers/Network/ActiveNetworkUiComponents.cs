using Robust.Shared.GameObjects;

namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Active marker component present on a <c>RouterProgramComponent</c> only while at least one
/// player has its BUI open. Allows router UI refreshes to skip closed instances in O(open).
/// </summary>
[RegisterComponent]
public sealed partial class ActiveOpenRouterUiComponent : Component;

/// <summary>
/// Active marker component present on a <c>PacketSnifferProgramComponent</c> only while at least one
/// player has its BUI open. Allows packet-logged refreshes to skip closed sniffers in O(open).
/// </summary>
[RegisterComponent]
public sealed partial class ActiveOpenPacketSnifferUiComponent : Component;

/// <summary>
/// Active marker component present on a <c>NetworkCoreOsProgramComponent</c> only while at least one
/// player has its BUI open.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveOpenNetworkCoreUiComponent : Component;

/// <summary>
/// Active marker component present on a <c>TerminalProgramComponent</c> only while it holds an
/// active remote SSH or JTAG session (<c>ConnectedRemoteGuid != null</c>).
/// Allows router firewall blacklisting to terminate active remote terminal sessions without
/// scanning every idle terminal entity on the server.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveRemoteTerminalSessionComponent : Component;
