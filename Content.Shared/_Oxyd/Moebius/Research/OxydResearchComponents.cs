// Eris Moebius research port: component declarations.
// Eris source: code/modules/research/{rdconsole,rdmachines,destructive_analyzer,experiment,research}.dm
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom.Prototype;

namespace Content.Shared._Oxyd.Moebius.Research;

/// <summary>The Moebius R&D control console (Eris /obj/machinery/computer/rdconsole).
/// Holds the department's research state: points, per-tree levels, unlocked nodes,
/// and the link list of analyzer/lathes/fabs it drives. Eris keeps this on
/// /datum/research attached to the console.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydRdConsoleComponent : Component
{
    /// <summary>Eris research_points: spent to unlock tech nodes.</summary>
    [DataField, AutoNetworkedField]
    public int Points;

    /// <summary>Eris researched_tech levels: raised by deconstruction and node unlocks.
    /// Keyed by oxydTechTree prototype id.</summary>
    [DataField, AutoNetworkedField]
    public Dictionary<string, int> TreeLevels = new();

    /// <summary>Eris saved_tech_levels: every (tree, level) pair the analyzer has
    /// already scored, regardless of the current unlocked level.</summary>
    [DataField, AutoNetworkedField]
    public Dictionary<string, HashSet<int>> AnalyzedLevels = new();

    /// <summary>Eris saved_object_types: prototype ids already deconstructed —
    /// repeats only ever award the 1-point floor.</summary>
    [DataField, AutoNetworkedField]
    public HashSet<string> AnalyzedTypes = new();

    /// <summary>Unlocked oxydTechNode ids (Eris researched_nodes).</summary>
    [DataField, AutoNetworkedField]
    public HashSet<string> UnlockedNodes = new();

    /// <summary>Screen currently selected in the UI (Eris NanoUI screen var).</summary>
    [DataField, AutoNetworkedField]
    public int Screen;

    /// <summary>Server-side UI selection: tree shown on the tech screen
    /// (was a system dictionary keyed by EntityUid — leaked on console deletion).</summary>
    public string? SelectedTree;

    /// <summary>Server-side UI selection: lathe/device shown on the lathe screen.</summary>
    public EntityUid SelectedDevice;
}

/// <summary>Marker for machines the R&D console can link to
/// (Eris rdconsole auto-links analyzers/lathes/fabs within range).</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydRdLinkableComponent : Component
{
    /// <summary>Human-readable device role shown in the console device list.</summary>
    [DataField, AutoNetworkedField]
    public OxydRdDeviceKind Kind = OxydRdDeviceKind.Protolathe;
}

[Serializable, NetSerializable]
public enum OxydRdDeviceKind : byte
{
    Analyzer,
    Protolathe,
    Imprinter,
    Mechfab,
}

/// <summary>Eris /obj/machinery/r_n_d/destructive_analyzer:
/// destroys a loaded item, converting its origin_tech into research levels/points
/// and refunding part of its materials.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydDestructiveAnalyzerComponent : Component
{
    [DataField, AutoNetworkedField]
    public bool Busy;

    /// <summary>Server-side end time for the current deconstruction.</summary>
    [DataField, AutoNetworkedField]
    public TimeSpan BusyUntil;

    /// <summary>Eris deconstruction takes a few seconds.</summary>
    [DataField]
    public float DeconstructTime = 4f;

    /// <summary>Item mid-deconstruction (reviewer round-2: pending work lives on
    /// the component, not a system-level dictionary keyed by entity).</summary>
    public EntityUid? PendingItem;

    /// <summary>Console that ordered the running deconstruction.</summary>
    public EntityUid? PendingConsole;

    /// <summary>Eris flick(): time the load animation (d_analyzer_la) holds before
    /// settling on the loaded sprite.</summary>
    public TimeSpan SpriteStateUntil;
}

/// <summary>Appearance key driving the destructive analyzer sprite
/// (Eris d_analyzer / d_analyzer_l / d_analyzer_la / d_analyzer_process).</summary>
[Serializable, NetSerializable]
public enum OxydAnalyzerVisuals : byte
{
    State,
}

[Serializable, NetSerializable]
public enum OxydAnalyzerState : byte
{
    Empty,
    Loading,
    Loaded,
    Processing,
}

/// <summary>Eris origin_tech on items: tech tree -> level this object advances
/// when deconstructed. Also what the science tool reads for value.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydOriginTechComponent : Component
{
    /// <summary>oxydTechTree proto id -> level granted on deconstruct.</summary>
    [DataField, AutoNetworkedField]
    public Dictionary<string, int> Techs = new();
}

/// <summary>Marker on a destructive analyzer while a deconstruction is running —
/// keeps the per-tick update off analyzers that aren't processing.</summary>
[RegisterComponent]
public sealed partial class OxydActiveAnalyzerComponent : Component;

/// <summary>Marker on a destructive analyzer while a brief load flick animation is settling.</summary>
[RegisterComponent]
public sealed partial class OxydActiveAnalyzerVisualComponent : Component;

/// <summary>Eris /obj/item/device/science_tool: scans an object with origin_tech
/// and stores a data block the R&D console uploads for points.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydScienceToolComponent : Component
{
    /// <summary>Stored scan results awaiting upload (Eris datablocks).</summary>
    [DataField, AutoNetworkedField]
    public List<OxydScanBlock> Blocks = new();

    /// <summary>Eris tool also reports the research value of an object directly.</summary>
    [DataField, AutoNetworkedField]
    public int TotalValue;
}

[Serializable, NetSerializable]
public sealed class OxydScanBlock
{
    public string Subject = string.Empty;
    public int Value;
}


/// <summary>Eris autopsy report / experiment data block:
/// a scannable item worth points when fed to the console.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydAutopsyReportComponent : Component
{
    [DataField, AutoNetworkedField]
    public string Report = string.Empty;

    [DataField, AutoNetworkedField]
    public int Value = 500;
}

/// <summary>Eris /obj/item/device/radio/beacon/explosion_watcher (KES):
/// banks research points when it registers an explosion while anchored.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydExplosionWatcherComponent : Component
{
    [DataField, AutoNetworkedField]
    public int BankedPoints;

    [DataField, AutoNetworkedField]
    public int ExplosionsRecorded;
}

/// <summary>Eris portable research disk (device/disk/tech_disk + design disk):
/// stores tech nodes and design ids the console can read/write.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydResearchDataDiskComponent : Component
{
    [DataField, AutoNetworkedField]
    public HashSet<string> StoredNodes = new();

    [DataField, AutoNetworkedField]
    public HashSet<string> StoredDesigns = new();
}

/// <summary>Eris /obj/item/computer_hardware/hard_drive/portable/research_points:
/// a loot disk that grants a flat point sum when loaded into the console.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydResearchPointsDiskComponent : Component
{
    [DataField, AutoNetworkedField]
    public int Points = 5000;

    [DataField, AutoNetworkedField]
    public bool Spent;
}

// NOTE: drone fabricator/shell, slime extractor and mental imprinter components
// moved to Content.Shared/_Oxyd/Silicons/, _Oxyd/Xenobiology/ and _Oxyd/Skills/.
