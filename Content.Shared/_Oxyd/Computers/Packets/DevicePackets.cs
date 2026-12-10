using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Content.Shared._Oxyd.Computers.Packets;

/// <summary>
/// Static packet helper for building and reading <c>AirAlarmStatus</c> <see cref="ComputerPacket"/> instances.
/// </summary>
public static class AirAlarmStatusPacket
{
    public const string PacketType = "AirAlarmStatus";

    public const string KeyAlarmLevel = "AlarmLevel";
    public const string KeyMode = "Mode";
    public const string KeyAutoMode = "AutoMode";
    public const string KeyLocked = "Locked";
    public const string KeyPressure = "Pressure";
    public const string KeyTemperatureC = "TemperatureC";
    public const string KeyVents = "Vents";
    public const string KeyScrubbers = "Scrubbers";
    public const string KeySensors = "Sensors";
    public const string KeyGasSummary = "GasSummary";
    public const string KeyVentsRaw = "VentsRaw";
    public const string KeyScrubbersRaw = "ScrubbersRaw";
    public const string KeySensorsRaw = "SensorsRaw";

    public static ComputerPacket Create() => new(PacketType);

    public static bool TryMatch(ComputerPacket? packet, [NotNullWhen(true)] out ComputerPacket? matched)
        => ComputerPacket.TryMatch(packet, PacketType, out matched);

    public static void SetAlarmLevel(ComputerPacket pkt, string value) => pkt.Set(KeyAlarmLevel, value);
    public static string GetAlarmLevel(ComputerPacket pkt, string fallback = "Normal") => pkt.GetString(KeyAlarmLevel, fallback) ?? fallback;

    public static void SetMode(ComputerPacket pkt, string value) => pkt.Set(KeyMode, value);
    public static string GetMode(ComputerPacket pkt, string fallback = "Filtering") => pkt.GetString(KeyMode, fallback) ?? fallback;

    public static void SetAutoMode(ComputerPacket pkt, bool value) => pkt.Set(KeyAutoMode, value.ToString());
    public static bool GetAutoMode(ComputerPacket pkt, bool fallback = true) => pkt.GetBool(KeyAutoMode, fallback);

    public static void SetLocked(ComputerPacket pkt, bool value) => pkt.Set(KeyLocked, value.ToString());
    public static bool GetLocked(ComputerPacket pkt, bool fallback = true) => pkt.GetBool(KeyLocked, fallback);

    public static void SetPressure(ComputerPacket pkt, float value) => pkt.Set(KeyPressure, value.ToString("0.0", CultureInfo.InvariantCulture));
    public static float GetPressure(ComputerPacket pkt, float fallback = 0f) => pkt.GetFloat(KeyPressure, fallback);

    public static void SetTemperatureC(ComputerPacket pkt, float celsius) => pkt.Set(KeyTemperatureC, celsius.ToString("0.0", CultureInfo.InvariantCulture));
    public static float GetTemperatureC(ComputerPacket pkt, float fallback = 20f) => pkt.GetFloat(KeyTemperatureC, fallback);

    public static void SetVents(ComputerPacket pkt, int count) => pkt.Set(KeyVents, count);
    public static int GetVents(ComputerPacket pkt, int fallback = 0) => pkt.GetInt(KeyVents, fallback);

    public static void SetScrubbers(ComputerPacket pkt, int count) => pkt.Set(KeyScrubbers, count);
    public static int GetScrubbers(ComputerPacket pkt, int fallback = 0) => pkt.GetInt(KeyScrubbers, fallback);

    public static void SetSensors(ComputerPacket pkt, int count) => pkt.Set(KeySensors, count);
    public static int GetSensors(ComputerPacket pkt, int fallback = 0) => pkt.GetInt(KeySensors, fallback);

    public static void SetGasSummary(ComputerPacket pkt, string summary) => pkt.Set(KeyGasSummary, summary);
    public static string GetGasSummary(ComputerPacket pkt, string fallback = "") => pkt.GetString(KeyGasSummary, fallback) ?? fallback;

    public static void SetVentsRaw(ComputerPacket pkt, string raw) => pkt.Set(KeyVentsRaw, raw);
    public static string GetVentsRaw(ComputerPacket pkt) => pkt.GetString(KeyVentsRaw, string.Empty) ?? string.Empty;

    public static void SetScrubbersRaw(ComputerPacket pkt, string raw) => pkt.Set(KeyScrubbersRaw, raw);
    public static string GetScrubbersRaw(ComputerPacket pkt) => pkt.GetString(KeyScrubbersRaw, string.Empty) ?? string.Empty;

    public static void SetSensorsRaw(ComputerPacket pkt, string raw) => pkt.Set(KeySensorsRaw, raw);
    public static string GetSensorsRaw(ComputerPacket pkt) => pkt.GetString(KeySensorsRaw, string.Empty) ?? string.Empty;
}

/// <summary>
/// Static packet helper for building and reading <c>ApcStatus</c> <see cref="ComputerPacket"/> instances.
/// </summary>
public static class ApcStatusPacket
{
    public const string PacketType = "ApcStatus";

    public const string KeyAreaName = "AreaName";
    public const string KeyMainBreaker = "MainBreaker";
    public const string KeyBreakerTripped = "BreakerTripped";
    public const string KeyLocked = "Locked";
    public const string KeyChargePercent = "ChargePercent";
    public const string KeyLoadWatts = "LoadWatts";
    public const string KeyExternalPower = "ExternalPower";

    public static ComputerPacket Create() => new(PacketType);

    public static bool TryMatch(ComputerPacket? packet, [NotNullWhen(true)] out ComputerPacket? matched)
        => ComputerPacket.TryMatch(packet, PacketType, out matched);

    public static void SetAreaName(ComputerPacket pkt, string value) => pkt.Set(KeyAreaName, value);
    public static string GetAreaName(ComputerPacket pkt, string fallback = "") => pkt.GetString(KeyAreaName, fallback) ?? fallback;

    public static void SetMainBreaker(ComputerPacket pkt, bool value) => pkt.Set(KeyMainBreaker, value.ToString());
    public static bool GetMainBreaker(ComputerPacket pkt, bool fallback = false) => pkt.GetBool(KeyMainBreaker, fallback);

    public static void SetBreakerTripped(ComputerPacket pkt, bool value) => pkt.Set(KeyBreakerTripped, value.ToString());
    public static bool GetBreakerTripped(ComputerPacket pkt, bool fallback = false) => pkt.GetBool(KeyBreakerTripped, fallback);

    public static void SetLocked(ComputerPacket pkt, bool value) => pkt.Set(KeyLocked, value.ToString());
    public static bool GetLocked(ComputerPacket pkt, bool fallback = true) => pkt.GetBool(KeyLocked, fallback);

    public static void SetChargePercent(ComputerPacket pkt, float value) => pkt.Set(KeyChargePercent, value.ToString("0.0", CultureInfo.InvariantCulture));
    public static float GetChargePercent(ComputerPacket pkt, float fallback = 0f) => pkt.GetFloat(KeyChargePercent, fallback);

    public static void SetLoadWatts(ComputerPacket pkt, int watts) => pkt.Set(KeyLoadWatts, watts);
    public static int GetLoadWatts(ComputerPacket pkt, int fallback = 0) => pkt.GetInt(KeyLoadWatts, fallback);

    public static void SetExternalPower(ComputerPacket pkt, string value) => pkt.Set(KeyExternalPower, value);
    public static string GetExternalPower(ComputerPacket pkt, string fallback = "None") => pkt.GetString(KeyExternalPower, fallback) ?? fallback;
}

/// <summary>
/// Static packet helper for matching <c>AutolatheStatus</c> <see cref="ComputerPacket"/> instances.
/// </summary>
public static class AutolatheStatusPacket
{
    public const string PacketType = "AutolatheStatus";

    public static ComputerPacket Create() => new(PacketType);

    public static bool TryMatch(ComputerPacket? packet, [NotNullWhen(true)] out ComputerPacket? matched)
        => ComputerPacket.TryMatch(packet, PacketType, out matched);
}

/// <summary>
/// Static packet helper for matching <c>VendingMachineStatus</c> <see cref="ComputerPacket"/> instances.
/// </summary>
public static class VendingMachineStatusPacket
{
    public const string PacketType = "VendingMachineStatus";

    public static ComputerPacket Create() => new(PacketType);

    public static bool TryMatch(ComputerPacket? packet, [NotNullWhen(true)] out ComputerPacket? matched)
        => ComputerPacket.TryMatch(packet, PacketType, out matched);
}

/// <summary>
/// Static packet helper for matching <c>ChemDispenserStatus</c> <see cref="ComputerPacket"/> instances.
/// </summary>
public static class ChemDispenserStatusPacket
{
    public const string PacketType = "ChemDispenserStatus";

    public static ComputerPacket Create() => new(PacketType);

    public static bool TryMatch(ComputerPacket? packet, [NotNullWhen(true)] out ComputerPacket? matched)
        => ComputerPacket.TryMatch(packet, PacketType, out matched);
}

/// <summary>
/// Static packet helper for matching <c>ChemMasterStatus</c> <see cref="ComputerPacket"/> instances.
/// </summary>
public static class ChemMasterStatusPacket
{
    public const string PacketType = "ChemMasterStatus";

    public static ComputerPacket Create() => new(PacketType);

    public static bool TryMatch(ComputerPacket? packet, [NotNullWhen(true)] out ComputerPacket? matched)
        => ComputerPacket.TryMatch(packet, PacketType, out matched);
}

/// <summary>
/// Static packet helper for matching <c>CryoPodStatus</c> <see cref="ComputerPacket"/> instances.
/// </summary>
public static class CryoPodStatusPacket
{
    public const string PacketType = "CryoPodStatus";

    public static ComputerPacket Create() => new(PacketType);

    public static bool TryMatch(ComputerPacket? packet, [NotNullWhen(true)] out ComputerPacket? matched)
        => ComputerPacket.TryMatch(packet, PacketType, out matched);
}
