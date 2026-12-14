using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers;
using Robust.Client.UserInterface;
using Robust.Shared.GameObjects;

namespace Content.Client._Oxyd.Computers.UI;

/// <summary>
/// Universal base control for all computer programs.
/// Implements IInputRelayTarget via ContentControl so that inputs can be forwarded
/// across off-screen trees and remote screen sessions without reflection or sandboxing issues.
/// </summary>
public abstract class ProgramUiControl : ContentControl
{
    private Action<BoundUserInterfaceMessage>? _sendMessage;

    public EntityUid? ProgramUid { get; set; }
    public EntityUid? ComputerUid { get; set; }

    protected ProgramUiControl()
    {
        RectClipContent = true;
    }

    public void BindSendMessage(Action<BoundUserInterfaceMessage> sendMessage)
    {
        _sendMessage = sendMessage;
    }

    protected void SendProgramMessage(BoundUserInterfaceMessage msg)
    {
        _sendMessage?.Invoke(msg);
    }

    protected void ShowOsToast(string message, ComputerToastSeverity severity = ComputerToastSeverity.Info, string sourceTitle = "SYSTEM")
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        Control? cur = Parent;
        while (cur != null)
        {
            if (cur is ComputerDisplayWindow win)
            {
                win.ShowToast(new ComputerToastMessage(message, severity, sourceTitle));
                return;
            }
            cur = cur.Parent;
        }
    }

    public virtual void UpdateProgramState(BoundUserInterfaceState state)
    {
    }

    public virtual void OnAppActivated()
    {
    }

    public virtual void OnAppDeactivated()
    {
    }
}
