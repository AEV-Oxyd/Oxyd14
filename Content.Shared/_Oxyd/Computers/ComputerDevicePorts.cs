using Content.Shared.DeviceLinking;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Computers;

/// <summary>
/// Shared DeviceLink port identifier constants used across embedded computer hosts and programs.
/// </summary>
public static class ComputerDevicePorts
{
    public const string MachineCommandReceiver = "MachineCommandReceiver";
    public const string ComputerCommandSender = "ComputerCommandSender";
    public const string CryoPodCommandSink = "CryoPodCommandSink";
    public const string ApcCommandSink = "ApcCommandSink";
    public const string AirAlarmCommandSink = "AirAlarmCommandSink";
    public const string AutolatheCommandSink = "AutolatheCommandSink";
    public const string LatheCommandSink = "LatheCommandSink";

    public static readonly ProtoId<SourcePortPrototype> SourceComputerCommandSender = ComputerCommandSender;
    public static readonly ProtoId<SinkPortPrototype> SinkMachineCommandReceiver = MachineCommandReceiver;
    public static readonly ProtoId<SinkPortPrototype> SinkCryoPodCommand = CryoPodCommandSink;

    public static readonly ProtoId<SinkPortPrototype> SinkModuleSensor = "ModuleSensorSink";
    public static readonly ProtoId<SinkPortPrototype> SinkModuleHealthScanner = "ModuleHealthScannerSink";
    public static readonly ProtoId<SinkPortPrototype> SinkModuleGps = "ModuleGpsSink";
    public static readonly ProtoId<SinkPortPrototype> SinkModulePrinter = "ModulePrinterSink";
    public static readonly ProtoId<SinkPortPrototype> SinkModuleIdReader = "ModuleIdReaderSink";
    public static readonly ProtoId<SinkPortPrototype> SinkModuleDiskSlot = "ModuleDiskSlotSink";
}
