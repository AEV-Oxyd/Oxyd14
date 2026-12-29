using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using Content.Client.Administration.Managers;
using Content.Client.ContextMenu.UI;
using Content.Client.Decals;
using Content.Client.Gameplay;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.Systems.Gameplay;
using Content.Client.Verbs;
using Content.Client.Viewport;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Administration;
using Content.Shared.Decals;
using Content.Shared.Input;
using Content.Shared.Mapping;
using Content.Shared.Maps;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.Placement;
using Robust.Client.Player;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.ContentPack;
using Robust.Shared.Enums;
using Robust.Shared.Input;
using Robust.Shared.Input.Binding;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using static System.StringComparison;
using static Content.Client.UserInterface.Controls.ContentButton;
using static Content.Client.UserInterface.Controls.ContentLineEdit;
using static Robust.Shared.Input.Binding.PointerInputCmdHandler;

namespace Content.Client.Mapping;

public sealed partial class MappingState : GameplayStateBase, IMainViewportState
{
    private const string SpaceTileId = "Space";
    private const string OpenSpaceTileId = "OpenSpace";
    private const string DefaultTilePlacementMode = "AlignTileAny";

    #if !FULL_RELEASE
    [Dependency] private IClientAdminManager _admin = default!;
    #endif

    [Dependency] private IEntityManager _entityManager = default!;
    [Dependency] private IEntityNetworkManager _entityNetwork = default!;
    [Dependency] private IInputManager _input = default!;
    [Dependency] private ILightManager _lightManager = default!;
    [Dependency] private ILogManager _log = default!;
    [Dependency] private MappingManager _mapping = default!;
    [Dependency] private IOverlayManager _overlays = default!;
    [Dependency] private IPlacementManager _placement = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IResourceCache _resources = default!;
    [Dependency] private IResourceManager _resourceManager = default!;
    [Dependency] private IGameTiming _timing = default!;

    private EntityMenuUIController _entityMenuController = default!;

    private DecalPlacementSystem _decal = default!;
    private MapSystem _maps = default!;
    private ClientMappingNetworkOverlaySystem _networkOverlays = default!;
    private SpriteSystem _sprite = default!;
    private TransformSystem _transform = default!;
    private VerbSystem _verbs = default!;
    private SharedZLevelsSystem _zLevels = default!;
    private EntityUid _lastZLabelMapUid = EntityUid.Invalid;

    private readonly ISawmill _sawmill;
    private readonly GameplayStateLoadController _loadController;
    private readonly MappingCategoryStore _categoryStore;
    private bool _setup;

    private readonly List<MappingPrototype> _allPrototypes = new();
    private readonly List<MappingPrototype> _entityPrototypesFlat = new();
    private readonly List<MappingPrototype> _tilePrototypesFlat = new();
    private readonly List<MappingPrototype> _decalPrototypesFlat = new();
    private readonly Dictionary<IPrototype, MappingPrototype> _allPrototypesDict = new();
    private readonly Dictionary<Type, Dictionary<string, MappingPrototype>> _idDict = new();

    private readonly List<MappingPrototype> _categoryRoots = new();
    private readonly List<MappingPrototype> _entityRoots = new();
    private readonly List<MappingPrototype> _tileRoots = new();
    private readonly List<MappingPrototype> _tileModeRoots = new();
    private readonly List<MappingPrototype> _decalRoots = new();
    private readonly Dictionary<string, string> _categoryTargetDisplayToPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _categoryTargetPathToDisplay = new(StringComparer.OrdinalIgnoreCase);

    private MappingBrowseMode _browseMode = MappingBrowseMode.Categories;
    private string? _selectedCategoryPath;
    private bool _isRemovingTile;
    private bool _isPlacingOpenSpace;

    private (TimeSpan At, string PathKey)? _lastClicked;
    private (NetEntity Anchor, string NodeName)? _lastSelectedAtmosKey;
    private NetEntity _lastSelectedRouterEntity;
    private NetEntity _lastSelectedMachineEntity;
    private MappingMachineInspectDataEvent? _lastRenderedMachineInspect;
    private readonly List<(MappingMachineFieldEntry Field, Func<MappingMachineFieldUpdate?> ReadValue)> _machineFieldBindings = new();
    private bool _updatePlacement;
    private bool _updateEraseDecal;

    private MappingScreen Screen => (MappingScreen) UserInterfaceManager.ActiveScreen!;
    public MainViewport Viewport => UserInterfaceManager.ActiveScreen!.GetWidget<MainViewport>()!;

    public CursorState State { get; set; }

    public MappingState()
    {
        IoCManager.InjectDependencies(this);

        _sawmill = _log.GetSawmill("mapping");
        _loadController = UserInterfaceManager.GetUIController<GameplayStateLoadController>();
        _categoryStore = new MappingCategoryStore(_resourceManager, _sawmill);
    }

    protected override void Startup()
    {
        var alreadySetup = _setup;
        EnsureSetup();
        if (alreadySetup)
        {
            _categoryStore.LoadOrInitialize(_prototypeManager);
            RebuildCategoryRoots();
        }
        base.Startup();

        _lastZLabelMapUid = EntityUid.Invalid;
        _lastClicked = null;
        _isRemovingTile = false;
        _isPlacingOpenSpace = false;

        UserInterfaceManager.LoadScreen<MappingScreen>();
        _loadController.LoadScreen();

        var context = _input.Contexts.GetContext("common");
        context.AddFunction(ContentKeyFunctions.MappingUnselect);
        context.AddFunction(ContentKeyFunctions.SaveMap);
        context.AddFunction(ContentKeyFunctions.MappingEnablePick);
        context.AddFunction(ContentKeyFunctions.MappingEnableDelete);
        context.AddFunction(ContentKeyFunctions.MappingPick);
        context.AddFunction(ContentKeyFunctions.MappingRemoveDecal);
        context.AddFunction(ContentKeyFunctions.MappingCancelEraseDecal);
        context.AddFunction(ContentKeyFunctions.MappingOpenContextMenu);

        Screen.DecalSystem = _decal;
        Screen.EntityReplaceButton.Pressed = _placement.Replacement;
        Screen.EraseEntityButton.Pressed = _placement.Eraser;
        Screen.EntityPlacementMode.Disabled = _placement.Eraser;
        Screen.Fullbright.Disabled = _lightManager.LockConsoleAccess;
        Screen.Fullbright.Pressed = !_lightManager.Enabled;
        Screen.TileOpenSpaceQuickButton.Visible = _prototypeManager.HasIndex<ContentTileDefinition>(OpenSpaceTileId);

        Screen.ModeCategoriesButton.OnPressed += _ => SetBrowseMode(MappingBrowseMode.Categories);
        Screen.ModeEntitiesButton.OnPressed += _ => SetBrowseMode(MappingBrowseMode.Entities);
        Screen.ModeTilesButton.OnPressed += _ => SetBrowseMode(MappingBrowseMode.Tiles);
        Screen.ModeDecalsButton.OnPressed += _ => SetBrowseMode(MappingBrowseMode.Decals);

        Screen.CategoryConfigToggleButton.OnToggled += OnCategoryConfigToggled;
        Screen.CategoryAddButton.OnPressed += OnCategoryAddPressed;
        Screen.CategoryAddSubButton.OnPressed += OnCategoryAddSubPressed;
        Screen.CategoryMoveUpButton.OnPressed += OnCategoryMoveUpPressed;
        Screen.CategoryMoveDownButton.OnPressed += OnCategoryMoveDownPressed;
        Screen.CategoryTileModeButton.OnToggled += OnCategoryTileModeToggled;
        Screen.CategoryRenameButton.OnPressed += OnCategoryRenamePressed;
        Screen.CategoryDeleteButton.OnPressed += OnCategoryDeletePressed;
        Screen.CategoryResetButton.OnPressed += OnCategoryResetPressed;
        Screen.AddSelectedToCategoryButton.OnPressed += OnAddSelectedToCategoryPressed;

        Screen.Prototypes.SearchBar.OnTextChanged += OnSearch;
        Screen.Prototypes.CollapseAllButton.OnPressed += OnCollapseAll;
        Screen.Prototypes.ClearSearchButton.OnPressed += OnClearSearch;
        Screen.Prototypes.GetPrototypeData += OnGetData;
        Screen.Prototypes.EntryClicked += OnEntryClicked;
        Screen.Prototypes.CollapseToggled += OnCollapseToggled;
        Screen.Prototypes.EntryRemoveRequested += OnCategoryEntryRemoveRequested;
        Screen.Prototypes.CategoryDropRequested += OnCategoryDropRequested;

        Screen.Pick.OnPressed += OnPickPressed;
        Screen.Delete.OnPressed += OnDeletePressed;
        Screen.Fullbright.OnToggled += OnFullbrightToggled;

        Screen.PowerOverlayButton.OnToggled += OnPowerOverlayToggled;
        Screen.AtmosOverlayButton.OnToggled += OnAtmosOverlayToggled;
        Screen.AtmosGasOverlayButton.OnToggled += OnAtmosGasOverlayToggled;
        Screen.AtmosGasEditButton.OnToggled += OnAtmosGasEditToggled;
        Screen.RouterOverlayButton.OnToggled += OnRouterOverlayToggled;
        Screen.MachineOverlayButton.OnToggled += OnMachineOverlayToggled;
        Screen.OverlaySelectionCloseButton.OnPressed += OnOverlaySelectionClosePressed;
        Screen.AtmosApplyColorButton.OnPressed += OnAtmosApplyColorPressed;
        Screen.OnAtmosPresetColorSelected += OnAtmosPresetColorSelected;
        Screen.RouterApplyConfigButton.OnPressed += OnRouterApplyConfigPressed;
        Screen.MachineApplyConfigButton.OnPressed += OnMachineApplyConfigPressed;
        InitializeAtmosDeviceControls();
        InitializeAtmosGasAndAlarmControls();

        Screen.EntityReplaceButton.OnToggled += OnEntityReplacePressed;
        Screen.EntityPlacementMode.OnSelected += OnEntityPlacementSelected;
        Screen.TilePlacementMode.OnSelected += OnTilePlacementSelected;
        Screen.EraseEntityButton.OnToggled += OnEraseEntityPressed;
        Screen.EraseTileButton.OnToggled += OnEraseTileToggled;
        Screen.TileRemoveQuickButton.OnToggled += OnEraseTileToggled;
        Screen.TileOpenSpaceQuickButton.OnToggled += OnOpenSpaceTileToggled;
        Screen.EraseDecalButton.OnToggled += OnEraseDecalPressed;

        Screen.ZMoveUpButton.OnPressed += OnZMoveUpPressed;
        Screen.ZMoveDownButton.OnPressed += OnZMoveDownPressed;
        Screen.ZExpandUpButton.OnPressed += OnZExpandUpPressed;
        Screen.ZExpandDownButton.OnPressed += OnZExpandDownPressed;

        Screen.MultiZSaveAlertDismissButton.OnPressed += OnMultiZSaveAlertDismissPressed;
        Screen.MultiZSaveAlertProceedButton.OnPressed += OnMultiZSaveAlertProceedPressed;

        _placement.PlacementChanged += OnPlacementChanged;
        _networkOverlays.SnapshotUpdated += OnOverlaySnapshotUpdated;
        _networkOverlays.SelectionChanged += OnOverlaySelectionChanged;

        CommandBinds.Builder
            .Bind(EngineKeyFunctions.Use, new PointerInputCmdHandler(HandleOverlayUse, ignoreUp: false, outsidePrediction: true))
            .Bind(ContentKeyFunctions.MappingUnselect, new PointerInputCmdHandler(HandleMappingUnselect, outsidePrediction: true))
            .Bind(ContentKeyFunctions.SaveMap, new PointerInputCmdHandler(HandleSaveMap, outsidePrediction: true))
            .Bind(ContentKeyFunctions.MappingEnablePick, new PointerStateInputCmdHandler(HandleEnablePick, HandleDisablePick, outsidePrediction: true))
            .Bind(ContentKeyFunctions.MappingEnableDelete, new PointerStateInputCmdHandler(HandleEnableDelete, HandleDisableDelete, outsidePrediction: true))
            .Bind(ContentKeyFunctions.MappingPick, new PointerInputCmdHandler(HandlePick, outsidePrediction: true))
            .Bind(ContentKeyFunctions.MappingRemoveDecal, new PointerInputCmdHandler(HandleEditorCancelPlace, outsidePrediction: true))
            .Bind(ContentKeyFunctions.MappingCancelEraseDecal, new PointerInputCmdHandler(HandleCancelEraseDecal, outsidePrediction: true))
            .Bind(ContentKeyFunctions.MappingOpenContextMenu, new PointerInputCmdHandler(HandleOpenContextMenu, outsidePrediction: true))
            .Bind(ContentKeyFunctions.ZMoveUp, InputCmdHandler.FromDelegate(_ => SendZMove(1), handle: true))
            .Bind(ContentKeyFunctions.ZMoveDown, InputCmdHandler.FromDelegate(_ => SendZMove(-1), handle: true))
            .Register<MappingState>();

        _overlays.AddOverlay(new MappingOverlay(this));

        _prototypeManager.PrototypesReloaded += OnPrototypesReloaded;

        RefreshCategoryTargetDropdown();
        SetBrowseMode(_browseMode);
        UpdateOverlayStatsHud(_networkOverlays.LatestSnapshot);
        UpdateOverlaySelectionPanel();
    }

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs obj)
    {
        if (!obj.WasModified<EntityPrototype>() &&
            !obj.WasModified<ContentTileDefinition>() &&
            !obj.WasModified<DecalPrototype>())
        {
            return;
        }

        ReloadPrototypes();

        if (UserInterfaceManager.ActiveScreen is MappingScreen screen)
        {
            screen.Prototypes.ClearTextureCache();
            RefreshCurrentModeList(preserveExpanded: true);
            if (!string.IsNullOrEmpty(screen.Prototypes.SearchBar.Text))
                OnSearch(new LineEditEventArgs(screen.Prototypes.SearchBar, screen.Prototypes.SearchBar.Text));
        }
    }

    private bool HandleOpenContextMenu(in PointerInputCmdArgs args)
    {
        Deselect();

        var coords = _transform.ToMapCoordinates(args.Coordinates);
        if (_verbs.TryGetEntityMenuEntities(coords, out var entities))
            _entityMenuController.OpenRootMenu(entities);

        return true;
    }

    protected override void Shutdown()
    {
        CommandBinds.Unregister<MappingState>();

        _networkOverlays.ClearAllOverlays();
        _networkOverlays.SnapshotUpdated -= OnOverlaySnapshotUpdated;
        _networkOverlays.SelectionChanged -= OnOverlaySelectionChanged;
        _lastSelectedAtmosKey = null;
        _lastSelectedRouterEntity = NetEntity.Invalid;
        ShutdownAtmosDeviceControls();
        ShutdownAtmosGasAndAlarmControls();

        Screen.CategoryConfigToggleButton.OnToggled -= OnCategoryConfigToggled;
        Screen.CategoryAddButton.OnPressed -= OnCategoryAddPressed;
        Screen.CategoryAddSubButton.OnPressed -= OnCategoryAddSubPressed;
        Screen.CategoryMoveUpButton.OnPressed -= OnCategoryMoveUpPressed;
        Screen.CategoryMoveDownButton.OnPressed -= OnCategoryMoveDownPressed;
        Screen.CategoryTileModeButton.OnToggled -= OnCategoryTileModeToggled;
        Screen.CategoryRenameButton.OnPressed -= OnCategoryRenamePressed;
        Screen.CategoryDeleteButton.OnPressed -= OnCategoryDeletePressed;
        Screen.CategoryResetButton.OnPressed -= OnCategoryResetPressed;
        Screen.AddSelectedToCategoryButton.OnPressed -= OnAddSelectedToCategoryPressed;

        Screen.Prototypes.SearchBar.OnTextChanged -= OnSearch;
        Screen.Prototypes.CollapseAllButton.OnPressed -= OnCollapseAll;
        Screen.Prototypes.ClearSearchButton.OnPressed -= OnClearSearch;
        Screen.Prototypes.GetPrototypeData -= OnGetData;
        Screen.Prototypes.EntryClicked -= OnEntryClicked;
        Screen.Prototypes.CollapseToggled -= OnCollapseToggled;
        Screen.Prototypes.EntryRemoveRequested -= OnCategoryEntryRemoveRequested;
        Screen.Prototypes.CategoryDropRequested -= OnCategoryDropRequested;

        Screen.Pick.OnPressed -= OnPickPressed;
        Screen.Delete.OnPressed -= OnDeletePressed;
        Screen.Fullbright.OnToggled -= OnFullbrightToggled;

        Screen.PowerOverlayButton.OnToggled -= OnPowerOverlayToggled;
        Screen.AtmosOverlayButton.OnToggled -= OnAtmosOverlayToggled;
        Screen.AtmosGasOverlayButton.OnToggled -= OnAtmosGasOverlayToggled;
        Screen.AtmosGasEditButton.OnToggled -= OnAtmosGasEditToggled;
        Screen.RouterOverlayButton.OnToggled -= OnRouterOverlayToggled;
        Screen.MachineOverlayButton.OnToggled -= OnMachineOverlayToggled;
        Screen.OverlaySelectionCloseButton.OnPressed -= OnOverlaySelectionClosePressed;
        Screen.AtmosApplyColorButton.OnPressed -= OnAtmosApplyColorPressed;
        Screen.OnAtmosPresetColorSelected -= OnAtmosPresetColorSelected;
        Screen.RouterApplyConfigButton.OnPressed -= OnRouterApplyConfigPressed;
        Screen.MachineApplyConfigButton.OnPressed -= OnMachineApplyConfigPressed;

        Screen.EntityReplaceButton.OnToggled -= OnEntityReplacePressed;
        Screen.EntityPlacementMode.OnSelected -= OnEntityPlacementSelected;
        Screen.TilePlacementMode.OnSelected -= OnTilePlacementSelected;
        Screen.EraseEntityButton.OnToggled -= OnEraseEntityPressed;
        Screen.EraseTileButton.OnToggled -= OnEraseTileToggled;
        Screen.TileRemoveQuickButton.OnToggled -= OnEraseTileToggled;
        Screen.TileOpenSpaceQuickButton.OnToggled -= OnOpenSpaceTileToggled;
        Screen.EraseDecalButton.OnToggled -= OnEraseDecalPressed;

        Screen.ZMoveUpButton.OnPressed -= OnZMoveUpPressed;
        Screen.ZMoveDownButton.OnPressed -= OnZMoveDownPressed;
        Screen.ZExpandUpButton.OnPressed -= OnZExpandUpPressed;
        Screen.ZExpandDownButton.OnPressed -= OnZExpandDownPressed;

        Screen.MultiZSaveAlertDismissButton.OnPressed -= OnMultiZSaveAlertDismissPressed;
        Screen.MultiZSaveAlertProceedButton.OnPressed -= OnMultiZSaveAlertProceedPressed;

        _placement.PlacementChanged -= OnPlacementChanged;
        _prototypeManager.PrototypesReloaded -= OnPrototypesReloaded;

        UserInterfaceManager.ClearWindows();
        _loadController.UnloadScreen();
        UserInterfaceManager.UnloadScreen();

        var context = _input.Contexts.GetContext("common");
        context.RemoveFunction(ContentKeyFunctions.MappingUnselect);
        context.RemoveFunction(ContentKeyFunctions.SaveMap);
        context.RemoveFunction(ContentKeyFunctions.MappingEnablePick);
        context.RemoveFunction(ContentKeyFunctions.MappingEnableDelete);
        context.RemoveFunction(ContentKeyFunctions.MappingPick);
        context.RemoveFunction(ContentKeyFunctions.MappingRemoveDecal);
        context.RemoveFunction(ContentKeyFunctions.MappingCancelEraseDecal);
        context.RemoveFunction(ContentKeyFunctions.MappingOpenContextMenu);

        _overlays.RemoveOverlay<MappingOverlay>();

        base.Shutdown();
    }

    private void EnsureSetup()
    {
        if (_setup)
            return;

        _setup = true;

        _entityMenuController = UserInterfaceManager.GetUIController<EntityMenuUIController>();

        _decal = _entityManager.System<DecalPlacementSystem>();
        _maps = _entityManager.System<MapSystem>();
        _networkOverlays = _entityManager.System<ClientMappingNetworkOverlaySystem>();
        _sprite = _entityManager.System<SpriteSystem>();
        _transform = _entityManager.System<TransformSystem>();
        _verbs = _entityManager.System<VerbSystem>();
        _zLevels = _entityManager.System<SharedZLevelsSystem>();

        _categoryStore.LoadOrInitialize(_prototypeManager);
        ReloadPrototypes();
    }

    private void ReloadPrototypes()
    {
        _entityRoots.Clear();
        _tileRoots.Clear();
        _decalRoots.Clear();
        _allPrototypes.Clear();
        _entityPrototypesFlat.Clear();
        _tilePrototypesFlat.Clear();
        _decalPrototypesFlat.Clear();
        _allPrototypesDict.Clear();
        _idDict.Clear();

        var entities = new MappingPrototype(null, Loc.GetString("mapping-entities")) { Children = new List<MappingPrototype>() };
        foreach (var entity in _prototypeManager.EnumeratePrototypes<EntityPrototype>())
        {
            Register(entity, entity.ID, entities, _entityPrototypesFlat);
        }

        SortTree(entities);
        if (entities.Children != null)
            _entityRoots.AddRange(entities.Children);

        var tiles = new MappingPrototype(null, Loc.GetString("mapping-tiles")) { Children = new List<MappingPrototype>() };
        foreach (var tile in _prototypeManager.EnumeratePrototypes<ContentTileDefinition>())
        {
            Register(tile, tile.ID, tiles, _tilePrototypesFlat);
        }

        SortTree(tiles);
        if (tiles.Children != null)
            _tileRoots.AddRange(tiles.Children);

        var decals = new MappingPrototype(null, Loc.GetString("mapping-decals")) { Children = new List<MappingPrototype>() };
        foreach (var decal in _prototypeManager.EnumeratePrototypes<DecalPrototype>())
        {
            if (!decal.ShowMenu || decal.Abstract)
                continue;

            Register(decal, decal.ID, decals, _decalPrototypesFlat);
        }

        SortTree(decals);
        if (decals.Children != null)
            _decalRoots.AddRange(decals.Children);

        RebuildCategoryRoots();
    }

    private void RebuildCategoryRoots()
    {
        _categoryRoots.Clear();
        _tileModeRoots.Clear();

        for (var i = 0; i < _categoryStore.Categories.Count; i++)
        {
            var cat = _categoryStore.Categories[i];
            var rootNode = BuildCategoryTreeNode(cat, parentPath: null, parentNode: null, tilesOnly: false);
            _categoryRoots.Add(rootNode);

            if (HasAnyTileInTileModeSubtree(cat, inheritedTileMode: false))
            {
                var tileCatNode = BuildCategoryTreeNode(cat, parentPath: null, parentNode: null, tilesOnly: true);
                if (tileCatNode.Children is { Count: > 0 })
                    _tileModeRoots.Add(tileCatNode);
            }
        }

        if (_tileModeRoots.Count > 0 && _tileRoots.Count > 0)
        {
            var allTilesNode = new MappingPrototype(null, $"All Tiles ({_tilePrototypesFlat.Count})")
            {
                CategoryPath = "__all_tiles__",
                ShowInTileMode = true,
                Children = new List<MappingPrototype>(_tileRoots),
            };
            _tileModeRoots.Add(allTilesNode);
        }
        else
        {
            _tileModeRoots.AddRange(_tileRoots);
        }
    }

    private bool HasAnyTileInTileModeSubtree(MappingCategory category, bool inheritedTileMode)
    {
        var effectiveTileMode = category.ShowInTileMode || inheritedTileMode;
        if (effectiveTileMode)
        {
            for (var i = 0; i < category.Items.Count; i++)
            {
                if (category.Items[i].Kind == MappingCategoryItemKind.Tile &&
                    _prototypeManager.HasIndex<ContentTileDefinition>(category.Items[i].Id))
                {
                    return true;
                }
            }
        }

        for (var i = 0; i < category.Subcategories.Count; i++)
        {
            if (HasAnyTileInTileModeSubtree(category.Subcategories[i], effectiveTileMode))
                return true;
        }

        return false;
    }

    private MappingPrototype BuildCategoryTreeNode(
        MappingCategory category,
        string? parentPath,
        MappingPrototype? parentNode,
        bool tilesOnly)
    {
        var path = MappingCategoryStore.BuildPath(parentPath, category.Name);
        var children = new List<MappingPrototype>();

        var catNode = new MappingPrototype(null, category.Name)
        {
            CategoryName = category.Name,
            CategoryPath = path,
            ShowInTileMode = tilesOnly || category.ShowInTileMode,
            Children = children,
            Parents = parentNode != null ? new List<MappingPrototype> { parentNode } : null,
        };

        // Add subcategories first in their exact ShowOrder
        for (var i = 0; i < category.Subcategories.Count; i++)
        {
            var sub = category.Subcategories[i];
            if (tilesOnly && !HasAnyTileInTileModeSubtree(sub, category.ShowInTileMode))
                continue;

            var subNode = BuildCategoryTreeNode(sub, path, catNode, tilesOnly);
            if (!tilesOnly || subNode.Children is { Count: > 0 })
                children.Add(subNode);
        }

        // Then direct items in their saved order
        foreach (var item in category.Items)
        {
            if (tilesOnly && item.Kind != MappingCategoryItemKind.Tile)
                continue;

            IPrototype? proto = item.Kind switch
            {
                MappingCategoryItemKind.Entity when _prototypeManager.TryIndex<EntityPrototype>(item.Id, out var e) => e,
                MappingCategoryItemKind.Tile when _prototypeManager.TryIndex<ContentTileDefinition>(item.Id, out var t) => t,
                MappingCategoryItemKind.Decal when _prototypeManager.TryIndex<DecalPrototype>(item.Id, out var d) => d,
                _ => null,
            };

            if (proto == null)
                continue;

            var displayName = proto switch
            {
                EntityPrototype ent => string.IsNullOrWhiteSpace(ent.EditorSuffix)
                    ? ent.Name
                    : $"{ent.Name} [{ent.EditorSuffix}]",
                ContentTileDefinition tile => $"{Loc.GetString(tile.Name)} ({tile.ID})",
                _ => proto.ID,
            };

            var child = new MappingPrototype(proto, displayName)
            {
                OwnerCategoryPath = tilesOnly ? null : path,
                Parents = new List<MappingPrototype> { catNode },
            };
            children.Add(child);
        }

        var count = CountLeafPrototypes(catNode);
        var label = $"{category.Name} ({count})";
        var namedNode = new MappingPrototype(null, label)
        {
            CategoryName = category.Name,
            CategoryPath = path,
            ShowInTileMode = tilesOnly || category.ShowInTileMode,
            Children = children,
            Parents = catNode.Parents,
        };

        for (var i = 0; i < children.Count; i++)
        {
            if (children[i].Parents != null && children[i].Parents!.Count > 0)
                children[i].Parents![0] = namedNode;
        }

        return namedNode;
    }

    private static int CountLeafPrototypes(MappingPrototype node)
    {
        if (node.Prototype != null)
            return 1;

        if (node.Children == null)
            return 0;

        var total = 0;
        for (var i = 0; i < node.Children.Count; i++)
            total += CountLeafPrototypes(node.Children[i]);

        return total;
    }

    private void SetBrowseMode(MappingBrowseMode mode)
    {
        _browseMode = mode;

        Screen.ModeCategoriesButton.Pressed = mode == MappingBrowseMode.Categories;
        Screen.ModeEntitiesButton.Pressed = mode == MappingBrowseMode.Entities;
        Screen.ModeTilesButton.Pressed = mode == MappingBrowseMode.Tiles;
        Screen.ModeDecalsButton.Pressed = mode == MappingBrowseMode.Decals;

        var inCategories = mode == MappingBrowseMode.Categories;
        Screen.CategoryConfigToggleButton.Visible = inCategories;
        Screen.CategoryManagePanel.Visible = inCategories && Screen.CategoryConfigToggleButton.Pressed;
        Screen.Prototypes.AllowCategoryDragDrop = inCategories;
        Screen.Prototypes.AllowGridView = mode is MappingBrowseMode.Tiles or MappingBrowseMode.Decals;
        Screen.Prototypes.SearchBar.PlaceHolder = mode switch
        {
            MappingBrowseMode.Categories => "Search categories & items...",
            MappingBrowseMode.Entities => "Search entities...",
            MappingBrowseMode.Tiles => "Search tiles...",
            MappingBrowseMode.Decals => "Search decals...",
            _ => "Search...",
        };

        // Keep contextual panels cleanly aligned with the selected mode
        UpdateContextualPanels();

        Screen.Prototypes.SearchBar.Clear();
        RefreshCurrentModeList(preserveExpanded: false);
    }

    private void UpdateContextualPanels()
    {
        var selectedProto = Screen.Prototypes.SelectedPrototype?.Prototype;

        Screen.EntityContainer.Visible = _browseMode == MappingBrowseMode.Entities || selectedProto is EntityPrototype;
        Screen.TileContainer.Visible = _browseMode == MappingBrowseMode.Tiles || selectedProto is ContentTileDefinition || _isRemovingTile || _isPlacingOpenSpace;
        Screen.DecalContainer.Visible = _browseMode == MappingBrowseMode.Decals || selectedProto is DecalPrototype;
        Screen.AddToCategoryContainer.Visible = selectedProto != null && _categoryStore.Categories.Count > 0;
    }

    private void RefreshCurrentModeList(bool preserveExpanded)
    {
        var roots = _browseMode switch
        {
            MappingBrowseMode.Categories => _categoryRoots,
            MappingBrowseMode.Entities => _entityRoots,
            MappingBrowseMode.Tiles => _tileModeRoots,
            MappingBrowseMode.Decals => _decalRoots,
            _ => _entityRoots,
        };

        Screen.Prototypes.UpdateVisible(roots, preserveExpanded);
    }

    private void RefreshCategoryTargetDropdown()
    {
        var allPaths = _categoryStore.EnumerateAllCategoryPaths();
        var prevDisplay = Screen.CategoryTargetDropdown.SelectedKey;
        string? prevPath = null;
        if (!string.IsNullOrEmpty(prevDisplay) && _categoryTargetDisplayToPath.TryGetValue(prevDisplay, out var mappedPrev))
            prevPath = mappedPrev;

        _categoryTargetDisplayToPath.Clear();
        _categoryTargetPathToDisplay.Clear();

        var options = new List<string>(allPaths.Count);
        foreach (var (path, display, _) in allPaths)
        {
            options.Add(display);
            _categoryTargetDisplayToPath[display] = path;
            _categoryTargetPathToDisplay[path] = display;
        }

        Screen.CategoryTargetDropdown.SetOptions(options);

        if (!string.IsNullOrEmpty(_selectedCategoryPath) &&
            _categoryTargetPathToDisplay.TryGetValue(_selectedCategoryPath, out var selDisplay))
        {
            Screen.CategoryTargetDropdown.SetSelected(selDisplay);
        }
        else if (!string.IsNullOrEmpty(prevPath) &&
                 _categoryTargetPathToDisplay.TryGetValue(prevPath, out var prevMappedDisplay))
        {
            Screen.CategoryTargetDropdown.SetSelected(prevMappedDisplay);
        }
        else if (options.Count > 0)
        {
            Screen.CategoryTargetDropdown.SetSelected(options[0]);
        }

        UpdateCategoryManageControls();
        UpdateContextualPanels();
    }

    private void UpdateCategoryManageControls()
    {
        var selected = _categoryStore.FindCategory(_selectedCategoryPath);
        if (selected == null || string.IsNullOrEmpty(_selectedCategoryPath))
        {
            _selectedCategoryPath = null;
            Screen.CategorySelectedLabel.Text = "Selected: (click a category or subcategory)";
            Screen.CategoryAddSubButton.Disabled = true;
            Screen.CategoryMoveUpButton.Disabled = true;
            Screen.CategoryMoveDownButton.Disabled = true;
            Screen.CategoryTileModeButton.Disabled = true;
            Screen.CategoryTileModeButton.Pressed = false;
            Screen.CategoryRenameButton.Disabled = true;
            Screen.CategoryDeleteButton.Disabled = true;
            return;
        }

        Screen.CategorySelectedLabel.Text = $"Selected: {MappingCategoryStore.FormatDisplayPath(_selectedCategoryPath)}";
        Screen.CategoryAddSubButton.Disabled = false;
        Screen.CategoryMoveUpButton.Disabled = !_categoryStore.CanMoveCategory(_selectedCategoryPath, -1);
        Screen.CategoryMoveDownButton.Disabled = !_categoryStore.CanMoveCategory(_selectedCategoryPath, 1);
        Screen.CategoryTileModeButton.Disabled = false;
        Screen.CategoryTileModeButton.Pressed = selected.ShowInTileMode;
        Screen.CategoryRenameButton.Disabled = false;
        Screen.CategoryDeleteButton.Disabled = false;
    }

    private void OnCategoryConfigToggled(ButtonToggledEventArgs args)
    {
        Screen.CategoryManagePanel.Visible = _browseMode == MappingBrowseMode.Categories && args.Pressed;
        Screen.CategoryConfigToggleButton.Text = args.Pressed ? "Hide Category Config" : "Configure Categories";
    }

    private void OnCategoryDropRequested(
        MappingTreeEntry source,
        MappingTreeEntry target,
        MappingCategoryDropZone zone)
    {
        if (_browseMode != MappingBrowseMode.Categories)
            return;

        // Dragging a category/subcategory
        if (source.Prototype.Prototype == null && !string.IsNullOrEmpty(source.Prototype.CategoryPath))
        {
            var sourcePath = source.Prototype.CategoryPath;
            string? targetParentPath = null;
            int? insertIndex = null;

            if (target.Prototype.Prototype == null && !string.IsNullOrEmpty(target.Prototype.CategoryPath))
            {
                var targetCatPath = target.Prototype.CategoryPath;
                if (zone == MappingCategoryDropZone.Inside)
                {
                    targetParentPath = targetCatPath;
                    insertIndex = null;
                }
                else if (_categoryStore.TryGetSiblingIndex(targetCatPath, out var tParent, out var tIdx))
                {
                    targetParentPath = tParent;
                    insertIndex = zone == MappingCategoryDropZone.Before ? tIdx : tIdx + 1;
                }
            }
            else if (!string.IsNullOrEmpty(target.Prototype.OwnerCategoryPath))
            {
                targetParentPath = target.Prototype.OwnerCategoryPath;
                insertIndex = null;
            }

            if (_categoryStore.ReparentOrReorderCategory(sourcePath, targetParentPath, insertIndex) is { } newPath)
            {
                _selectedCategoryPath = newPath;
                if (!string.IsNullOrEmpty(targetParentPath))
                    Screen.Prototypes.ExpandCategoryPath(targetParentPath);
                RebuildCategoryRoots();
                RefreshCategoryTargetDropdown();
                RefreshCurrentModeList(preserveExpanded: true);
            }

            return;
        }

        // Dragging an item inside/across categories
        if (source.Prototype.Prototype != null &&
            !string.IsNullOrEmpty(source.Prototype.OwnerCategoryPath) &&
            MappingCategoryStore.TryGetItemForPrototype(source.Prototype.Prototype, out var draggedItem))
        {
            string? targetCatPath = null;
            int? insertIndex = null;

            if (target.Prototype.Prototype == null && !string.IsNullOrEmpty(target.Prototype.CategoryPath))
            {
                targetCatPath = target.Prototype.CategoryPath;
            }
            else if (!string.IsNullOrEmpty(target.Prototype.OwnerCategoryPath))
            {
                targetCatPath = target.Prototype.OwnerCategoryPath;
                if (MappingCategoryStore.TryGetItemForPrototype(target.Prototype.Prototype, out var targetItem) &&
                    _categoryStore.FindCategory(targetCatPath) is { } cat)
                {
                    var idx = cat.Items.IndexOf(targetItem);
                    if (idx >= 0)
                        insertIndex = zone == MappingCategoryDropZone.Before ? idx : idx + 1;
                }
            }

            if (!string.IsNullOrEmpty(targetCatPath) &&
                _categoryStore.MoveItemToCategory(source.Prototype.OwnerCategoryPath, draggedItem, targetCatPath, insertIndex))
            {
                Screen.Prototypes.ExpandCategoryPath(targetCatPath);
                RebuildCategoryRoots();
                RefreshCurrentModeList(preserveExpanded: true);
            }
        }
    }

    private void OnCategoryAddPressed(ButtonEventArgs args)
    {
        var name = Screen.CategoryNameInput.Text.Trim();
        if (string.IsNullOrEmpty(name))
            return;

        if (_categoryStore.AddCategory(name) is { } createdPath)
        {
            _selectedCategoryPath = createdPath;
            RebuildCategoryRoots();
            RefreshCategoryTargetDropdown();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    private void OnCategoryAddSubPressed(ButtonEventArgs args)
    {
        if (string.IsNullOrEmpty(_selectedCategoryPath))
            return;

        var name = Screen.CategoryNameInput.Text.Trim();
        if (string.IsNullOrEmpty(name))
            return;

        if (_categoryStore.AddCategory(name, parentPath: _selectedCategoryPath) is { } createdPath)
        {
            Screen.Prototypes.ExpandCategoryPath(_selectedCategoryPath);
            _selectedCategoryPath = createdPath;
            RebuildCategoryRoots();
            RefreshCategoryTargetDropdown();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    private void OnCategoryMoveUpPressed(ButtonEventArgs args)
    {
        if (string.IsNullOrEmpty(_selectedCategoryPath))
            return;

        if (_categoryStore.MoveCategory(_selectedCategoryPath, -1))
        {
            RebuildCategoryRoots();
            RefreshCategoryTargetDropdown();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    private void OnCategoryMoveDownPressed(ButtonEventArgs args)
    {
        if (string.IsNullOrEmpty(_selectedCategoryPath))
            return;

        if (_categoryStore.MoveCategory(_selectedCategoryPath, 1))
        {
            RebuildCategoryRoots();
            RefreshCategoryTargetDropdown();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    private void OnCategoryTileModeToggled(ButtonToggledEventArgs args)
    {
        if (string.IsNullOrEmpty(_selectedCategoryPath))
            return;

        if (_categoryStore.SetCategoryTileMode(_selectedCategoryPath, args.Pressed))
        {
            RebuildCategoryRoots();
            RefreshCategoryTargetDropdown();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    private void OnCategoryRenamePressed(ButtonEventArgs args)
    {
        if (string.IsNullOrEmpty(_selectedCategoryPath))
            return;

        var newName = Screen.CategoryNameInput.Text.Trim();
        if (string.IsNullOrEmpty(newName))
            return;

        if (_categoryStore.RenameCategory(_selectedCategoryPath, newName) is { } newPath)
        {
            _selectedCategoryPath = newPath;
            RebuildCategoryRoots();
            RefreshCategoryTargetDropdown();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    private void OnCategoryDeletePressed(ButtonEventArgs args)
    {
        var target = _selectedCategoryPath;
        if (string.IsNullOrEmpty(target))
            target = Screen.CategoryNameInput.Text.Trim();

        if (string.IsNullOrEmpty(target))
            return;

        if (_categoryStore.DeleteCategory(target))
        {
            _selectedCategoryPath = null;
            Screen.CategoryNameInput.Clear();
            RebuildCategoryRoots();
            RefreshCategoryTargetDropdown();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    public int ResetCategoriesToDefaults()
    {
        _categoryStore.ResetToDefaults(_prototypeManager);
        _selectedCategoryPath = null;
        if (UserInterfaceManager.ActiveScreen is MappingScreen screen)
            screen.CategoryNameInput.Clear();

        RebuildCategoryRoots();
        if (UserInterfaceManager.ActiveScreen is MappingScreen)
        {
            RefreshCategoryTargetDropdown();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: false);
        }

        return _categoryStore.Categories.Count;
    }

    private void OnCategoryResetPressed(ButtonEventArgs args)
    {
        ResetCategoriesToDefaults();
    }

    private void OnAddSelectedToCategoryPressed(ButtonEventArgs args)
    {
        var selected = Screen.Prototypes.SelectedPrototype?.Prototype;
        var targetDisplay = Screen.CategoryTargetDropdown.SelectedKey;
        if (selected == null ||
            string.IsNullOrEmpty(targetDisplay) ||
            !_categoryTargetDisplayToPath.TryGetValue(targetDisplay, out var targetCategoryPath))
        {
            return;
        }

        if (!MappingCategoryStore.TryGetItemForPrototype(selected, out var item))
            return;

        if (_categoryStore.AddItem(targetCategoryPath, item))
        {
            RebuildCategoryRoots();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    private void OnCategoryEntryRemoveRequested(MappingTreeEntry entry)
    {
        var catPath = entry.Prototype.OwnerCategoryPath;
        if (string.IsNullOrEmpty(catPath))
            return;

        if (!MappingCategoryStore.TryGetItemForPrototype(entry.Prototype.Prototype, out var item))
            return;

        if (_categoryStore.RemoveItem(catPath, item))
        {
            RebuildCategoryRoots();
            if (_browseMode is MappingBrowseMode.Categories or MappingBrowseMode.Tiles)
                RefreshCurrentModeList(preserveExpanded: true);
        }
    }

    private static void SortTree(MappingPrototype root)
    {
        static int Compare(MappingPrototype a, MappingPrototype b)
        {
            return string.Compare(a.Name, b.Name, OrdinalIgnoreCase);
        }

        var visited = new HashSet<MappingPrototype>();
        var stack = new Stack<MappingPrototype>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current))
                continue;

            current.Parents?.Sort(Compare);
            if (current.Children == null)
                continue;

            current.Children.Sort(Compare);
            foreach (var child in current.Children)
                stack.Push(child);
        }
    }

    private MappingPrototype? Register<T>(
        T? prototype,
        string id,
        MappingPrototype topLevel,
        List<MappingPrototype> flatList) where T : class, IPrototype, IInheritingPrototype
    {
        {
            if (_prototypeManager.TryIndex(id, out prototype))
            {
                if (prototype is EntityPrototype entity && (entity.HideSpawnMenu || entity.Abstract))
                    return null;

                if (prototype is DecalPrototype decal && (!decal.ShowMenu || decal.Abstract))
                    return null;
            }
        }

        if (prototype == null)
        {
            if (!_prototypeManager.TryGetMapping(typeof(T), id, out var node))
            {
                _sawmill.Error($"No {nameof(T)} found with id {id}");
                return null;
            }

            var ids = _idDict.GetOrNew(typeof(T));
            if (ids.TryGetValue(id, out var mapping))
            {
                return mapping;
            }
            else
            {
                var name = node.TryGet("name", out ValueDataNode? nameNode)
                    ? nameNode.Value
                    : id;

                if (node.TryGet("suffix", out ValueDataNode? suffix))
                    name = $"{name} [{suffix.Value}]";

                mapping = new MappingPrototype(prototype, name);
                _allPrototypes.Add(mapping);
                flatList.Add(mapping);
                ids.Add(id, mapping);

                if (node.TryGet("parent", out ValueDataNode? parentValue))
                {
                    var parent = Register<T>(null, parentValue.Value, topLevel, flatList);

                    if (parent != null)
                    {
                        mapping.Parents ??= new List<MappingPrototype>();
                        mapping.Parents.Add(parent);
                        parent.Children ??= new List<MappingPrototype>();
                        parent.Children.Add(mapping);
                    }
                }
                else if (node.TryGet("parent", out SequenceDataNode? parentSequence))
                {
                    foreach (var parentNode in parentSequence.Cast<ValueDataNode>())
                    {
                        var parent = Register<T>(null, parentNode.Value, topLevel, flatList);

                        if (parent != null)
                        {
                            mapping.Parents ??= new List<MappingPrototype>();
                            mapping.Parents.Add(parent);
                            parent.Children ??= new List<MappingPrototype>();
                            parent.Children.Add(mapping);
                        }
                    }
                }
                else
                {
                    topLevel.Children ??= new List<MappingPrototype>();
                    topLevel.Children.Add(mapping);
                    mapping.Parents ??= new List<MappingPrototype>();
                    mapping.Parents.Add(topLevel);
                }

                return mapping;
            }
        }
        else
        {
            var ids = _idDict.GetOrNew(typeof(T));
            if (ids.TryGetValue(id, out var mapping))
            {
                return mapping;
            }
            else
            {
                var entity = prototype as EntityPrototype;
                var name = entity?.Name ?? prototype.ID;

                if (!string.IsNullOrWhiteSpace(entity?.EditorSuffix))
                    name = $"{name} [{entity.EditorSuffix}]";

                mapping = new MappingPrototype(prototype, name);
                _allPrototypes.Add(mapping);
                flatList.Add(mapping);
                _allPrototypesDict.Add(prototype, mapping);
                ids.Add(prototype.ID, mapping);
            }

            if (prototype.Parents == null)
            {
                topLevel.Children ??= new List<MappingPrototype>();
                topLevel.Children.Add(mapping);
                mapping.Parents ??= new List<MappingPrototype>();
                mapping.Parents.Add(topLevel);
                return mapping;
            }

            foreach (var parentId in prototype.Parents)
            {
                var parent = Register<T>(null, parentId, topLevel, flatList);

                if (parent != null)
                {
                    mapping.Parents ??= new List<MappingPrototype>();
                    mapping.Parents.Add(parent);
                    parent.Children ??= new List<MappingPrototype>();
                    parent.Children.Add(mapping);
                }
            }

            return mapping;
        }
    }

    private void OnPlacementChanged(object? sender, EventArgs e)
    {
        _updatePlacement = true;
    }

    protected override void OnKeyBindStateChanged(ViewportBoundKeyEventArgs args)
    {
        if (args.Viewport == null)
            base.OnKeyBindStateChanged(new ViewportBoundKeyEventArgs(args.KeyEventArgs, Viewport.Viewport));
        else
            base.OnKeyBindStateChanged(args);
    }

    private void OnSearch(LineEditEventArgs args)
    {
        var query = args.Text.Trim();
        if (string.IsNullOrEmpty(query))
        {
            Screen.Prototypes.ClearSearch();
            return;
        }

        IEnumerable<MappingPrototype> pool = _browseMode switch
        {
            MappingBrowseMode.Entities => _entityPrototypesFlat,
            MappingBrowseMode.Tiles => _tilePrototypesFlat,
            MappingBrowseMode.Decals => _decalPrototypesFlat,
            MappingBrowseMode.Categories => EnumerateCategorySearchPool(),
            _ => _allPrototypes,
        };

        var ranked = new List<(MappingPrototype Prototype, int Rank)>();
        foreach (var prototype in pool)
        {
            var rank = GetSearchMatchRank(prototype, query);
            if (rank >= 0)
                ranked.Add((prototype, rank));
        }

        ranked.Sort(static (a, b) =>
        {
            var rankCmp = a.Rank.CompareTo(b.Rank);
            if (rankCmp != 0)
                return rankCmp;

            return string.Compare(a.Prototype.Name, b.Prototype.Name, OrdinalIgnoreCase);
        });

        var matches = new List<MappingPrototype>(ranked.Count);
        for (var i = 0; i < ranked.Count; i++)
            matches.Add(ranked[i].Prototype);

        Screen.Prototypes.Search(matches);
    }

    private IEnumerable<MappingPrototype> EnumerateCategorySearchPool()
    {
        var seen = new HashSet<IPrototype>();
        var stack = new Stack<MappingPrototype>();
        for (var i = _categoryRoots.Count - 1; i >= 0; i--)
            stack.Push(_categoryRoots[i]);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Prototype != null)
            {
                if (seen.Add(node.Prototype))
                    yield return node;
                continue;
            }

            if (node.Children == null)
                continue;

            for (var i = node.Children.Count - 1; i >= 0; i--)
                stack.Push(node.Children[i]);
        }
    }

    private static int GetSearchMatchRank(MappingPrototype mapping, string query)
    {
        var id = mapping.Prototype?.ID;

        if (string.Equals(mapping.Name, query, OrdinalIgnoreCase))
            return 0;

        if (id != null && string.Equals(id, query, OrdinalIgnoreCase))
            return 1;

        if (mapping.Name.StartsWith(query, OrdinalIgnoreCase))
            return 2;

        if (id != null && id.StartsWith(query, OrdinalIgnoreCase))
            return 3;

        if (mapping.Name.Contains(query, OrdinalIgnoreCase))
            return 4;

        if (id != null && id.Contains(query, OrdinalIgnoreCase))
            return 5;

        return -1;
    }

    private void OnCollapseAll(ButtonEventArgs args)
    {
        Screen.Prototypes.CollapseAll();
    }

    private void OnClearSearch(ButtonEventArgs obj)
    {
        Screen.Prototypes.SearchBar.Clear();
        Screen.Prototypes.ClearSearch();
    }

    private void OnGetData(IPrototype prototype, List<Texture> textures)
    {
        switch (prototype)
        {
            case EntityPrototype entity:
                textures.AddRange(_sprite.GetPrototypeTextures(entity).Select(t => t.Default));
                break;
            case DecalPrototype decal:
                textures.Add(_sprite.Frame0(decal.Sprite));
                break;
            case ContentTileDefinition tile:
                TilePreviewHelper.PopulatePreviewTextures(tile, _resources, _sprite, textures);
                break;
        }
    }

    private void OnSelected(MappingPrototype mapping)
    {
        if (mapping.Prototype == null)
            return;

        // Switch browse mode automatically when eyedropper picks an item of another type
        var desiredMode = mapping.Prototype switch
        {
            ContentTileDefinition => MappingBrowseMode.Tiles,
            DecalPrototype => MappingBrowseMode.Decals,
            _ => MappingBrowseMode.Entities,
        };

        if (_browseMode != MappingBrowseMode.Categories && _browseMode != desiredMode)
            SetBrowseMode(desiredMode);

        _lastClicked = null;
        SelectMappingPrototype(mapping);
        Screen.Prototypes.ExpandAndScrollTo(mapping);
    }

    private void OnEntryClicked(MappingTreeEntry entry)
    {
        var mapping = entry.Prototype;
        var time = _timing.CurTime;

        // Category/abstract rows expand or collapse directly on click.
        if (mapping.Prototype == null)
        {
            if (!string.IsNullOrEmpty(mapping.CategoryPath) && _categoryStore.FindCategory(mapping.CategoryPath) != null)
            {
                _selectedCategoryPath = mapping.CategoryPath;
                Screen.CategoryNameInput.Text = mapping.CategoryName ?? string.Empty;
                if (_categoryTargetPathToDisplay.TryGetValue(mapping.CategoryPath, out var targetDisplay))
                    Screen.CategoryTargetDropdown.SetSelected(targetDisplay);
                UpdateCategoryManageControls();
            }

            if (entry.HasChildren)
                Screen.Prototypes.ToggleExpanded(entry);
            return;
        }

        // Double-click expands or collapses a spawnable prototype that also has child prototypes.
        if (_lastClicked is { } lastClicked &&
            lastClicked.PathKey == entry.PathKey &&
            lastClicked.At > time - TimeSpan.FromSeconds(0.333) &&
            !Screen.Prototypes.IsSearchActive &&
            entry.HasChildren)
        {
            Screen.Prototypes.ToggleExpanded(entry);
            _lastClicked = null;
            return;
        }

        // Clicking the currently selected prototype again deselects it.
        if (ReferenceEquals(Screen.Prototypes.SelectedPrototype, mapping))
        {
            _lastClicked = (time, entry.PathKey);
            Deselect();
            return;
        }

        _lastClicked = (time, entry.PathKey);
        SelectMappingPrototype(mapping);
    }

    private void SelectMappingPrototype(MappingPrototype mapping)
    {
        if (Screen.Prototypes.SelectedPrototype != null &&
            !ReferenceEquals(Screen.Prototypes.SelectedPrototype, mapping))
        {
            Deselect();
        }

        ClearQuickTileModes();
        Screen.EraseDecalButton.Pressed = false;
        _updateEraseDecal = false;

        switch (mapping.Prototype)
        {
            case EntityPrototype entity:
            {
                var selectedMode = Screen.EntityPlacementMode.SelectedKey;
                var placementOption = !string.IsNullOrEmpty(selectedMode) && selectedMode != IPlacementManager.DefaultModeName
                    ? selectedMode
                    : entity.PlacementMode;

                var placement = new PlacementInformation
                {
                    PlacementOption = placementOption,
                    EntityType = entity.ID,
                    IsTile = false
                };

                _decal.SetActive(false);
                _placement.BeginPlacing(placement);
                break;
            }
            case DecalPrototype decal:
                _placement.Clear();
                _decal.SetActive(true);
                Screen.SelectDecal(decal.ID);
                break;
            case ContentTileDefinition tile:
            {
                var placement = new PlacementInformation
                {
                    PlacementOption = GetSelectedTilePlacementMode(),
                    TileType = tile.TileId,
                    IsTile = true
                };

                _decal.SetActive(false);
                _placement.BeginPlacing(placement);
                break;
            }
            default:
                _placement.Clear();
                break;
        }

        Screen.Prototypes.SetSelected(mapping);
        UpdateContextualPanels();
    }

    private string GetSelectedTilePlacementMode()
    {
        var selected = Screen.TilePlacementMode.SelectedKey;
        return string.IsNullOrEmpty(selected) ? DefaultTilePlacementMode : selected;
    }

    private void Deselect()
    {
        ClearQuickTileModes();

        if (Screen.Prototypes.SelectedPrototype is { } selected)
        {
            Screen.Prototypes.SetSelected(null);

            if (selected.Prototype is DecalPrototype)
            {
                _decal.SetActive(false);
            }
            else if (selected.Prototype is EntityPrototype or ContentTileDefinition)
            {
                _placement.Clear();
            }
        }

        UpdateContextualPanels();
    }

    private void ClearQuickTileModes()
    {
        _isRemovingTile = false;
        _isPlacingOpenSpace = false;
        Screen.EraseTileButton.Pressed = false;
        Screen.TileRemoveQuickButton.Pressed = false;
        Screen.TileOpenSpaceQuickButton.Pressed = false;
    }

    private void OnCollapseToggled(MappingTreeEntry entry)
    {
        Screen.Prototypes.ToggleExpanded(entry);
    }

    private void OnPickPressed(ButtonEventArgs args)
    {
        if (args.Button.Pressed)
            EnablePick();
        else
            DisablePick();
    }

    private void OnDeletePressed(ButtonEventArgs obj)
    {
        if (obj.Button.Pressed)
            EnableDelete();
        else
            DisableDelete();
    }

    private void OnFullbrightToggled(ButtonToggledEventArgs args)
    {
        if (_lightManager.LockConsoleAccess)
        {
            Screen.Fullbright.Pressed = !_lightManager.Enabled;
            return;
        }

        _lightManager.Enabled = !args.Pressed;
    }

    private void OnPowerOverlayToggled(ButtonToggledEventArgs args)
    {
        _networkOverlays.SetFlag(MappingNetworkOverlayFlags.Power, args.Pressed);
        UpdateOverlayStatsHud(_networkOverlays.LatestSnapshot);
    }

    private void OnAtmosOverlayToggled(ButtonToggledEventArgs args)
    {
        if (!args.Pressed)
        {
            CancelAtmosBoxDrag();
            Screen.AtmosGasOverlayButton.Pressed = false;
            Screen.AtmosGasEditButton.Pressed = false;
            _networkOverlays.SetGasEditMode(false);
        }

        Screen.AtmosSubToolsContainer.Visible = args.Pressed;
        _networkOverlays.SetFlag(MappingNetworkOverlayFlags.Atmos, args.Pressed);
        UpdateOverlayStatsHud(_networkOverlays.LatestSnapshot);
    }

    private void OnAtmosGasOverlayToggled(ButtonToggledEventArgs args)
    {
        _networkOverlays.SetFlag(MappingNetworkOverlayFlags.AtmosGas, args.Pressed);
        UpdateOverlayStatsHud(_networkOverlays.LatestSnapshot);
    }

    private void OnAtmosGasEditToggled(ButtonToggledEventArgs args)
    {
        _networkOverlays.SetGasEditMode(args.Pressed);
        if (args.Pressed)
            Screen.AtmosGasOverlayButton.Pressed = true;
        UpdateOverlaySelectionPanel();
        UpdateOverlayStatsHud(_networkOverlays.LatestSnapshot);
    }

    private void OnRouterOverlayToggled(ButtonToggledEventArgs args)
    {
        _networkOverlays.SetFlag(MappingNetworkOverlayFlags.Router, args.Pressed);
        UpdateOverlayStatsHud(_networkOverlays.LatestSnapshot);
    }

    private void OnMachineOverlayToggled(ButtonToggledEventArgs args)
    {
        _networkOverlays.SetFlag(MappingNetworkOverlayFlags.Machines, args.Pressed);
        UpdateOverlayStatsHud(_networkOverlays.LatestSnapshot);
    }

    private void OnOverlaySnapshotUpdated(MappingNetworkOverlaySnapshotEvent? snapshot)
    {
        if (UserInterfaceManager.ActiveScreen is not MappingScreen)
            return;

        UpdateOverlayStatsHud(snapshot);
    }

    private void OnOverlaySelectionChanged()
    {
        if (UserInterfaceManager.ActiveScreen is not MappingScreen)
            return;

        UpdateOverlaySelectionPanel();
    }

    private void OnOverlaySelectionClosePressed(ButtonEventArgs args)
    {
        Screen.AtmosGasEditButton.Pressed = false;
        _networkOverlays.ClearSelection();
    }

    private void OnAtmosApplyColorPressed(ButtonEventArgs args)
    {
        _networkOverlays.ColorSelectedAtmosNet(Screen.AtmosPipeColorPicker.Color);
    }

    private void OnAtmosPresetColorSelected(Color color)
    {
        _networkOverlays.ColorSelectedAtmosNet(color);
    }

    private void OnRouterApplyConfigPressed(ButtonEventArgs args)
    {
        _networkOverlays.ConfigureSelectedRouter(
            Screen.RouterGuidInput.Text,
            Screen.RouterSsidInput.Text,
            Screen.RouterPasswordInput.Text);
    }

    private void OnMachineApplyConfigPressed(ButtonEventArgs args)
    {
        if (_machineFieldBindings.Count == 0)
            return;

        var updates = new List<MappingMachineFieldUpdate>(_machineFieldBindings.Count);
        foreach (var (_, reader) in _machineFieldBindings)
        {
            if (reader() is { } upd)
                updates.Add(upd);
        }

        _networkOverlays.UpdateSelectedMachineConfig(updates);
    }

    private bool HandleOverlayUse(in PointerInputCmdArgs args)
    {
        if ((_networkOverlays.ActiveFlags &
             (MappingNetworkOverlayFlags.Power | MappingNetworkOverlayFlags.Atmos | MappingNetworkOverlayFlags.Router | MappingNetworkOverlayFlags.Machines)) == 0)
        {
            CancelAtmosBoxDrag();
            return false;
        }

        if (IsMappingToolActive())
        {
            CancelAtmosBoxDrag();
            return false;
        }

        if (args.State == BoundKeyState.Down)
        {
            var mapCoords = _transform.ToMapCoordinates(args.Coordinates);
            if (mapCoords.MapId == MapId.Nullspace)
                return false;

            var additive = _input.IsKeyDown(Keyboard.Key.Shift) || _input.IsKeyDown(Keyboard.Key.Control);

            if ((_networkOverlays.ActiveFlags & MappingNetworkOverlayFlags.Atmos) != 0)
            {
                BeginAtmosBoxDrag(mapCoords.MapId, mapCoords.Position, args.ScreenCoordinates.Position, additive);
                return true;
            }

            return _networkOverlays.TrySelectAtWorldPos(mapCoords.MapId, mapCoords.Position, additive);
        }

        if (args.State == BoundKeyState.Up)
        {
            return CompleteAtmosBoxDrag(args);
        }

        return false;
    }

    private bool IsMappingToolActive()
    {
        return State != CursorState.None ||
               _placement.IsActive ||
               _placement.Eraser ||
               _decal.GetActiveDecal().Decal != null ||
               Screen.EraseDecalButton.Pressed;
    }

    private void UpdateOverlaySelectionPanel()
    {
        if (_networkOverlays.GasEditModeActive)
        {
            _lastSelectedAtmosKey = null;
            _lastSelectedRouterEntity = NetEntity.Invalid;
            _lastSelectedMachineEntity = NetEntity.Invalid;
            _lastRenderedMachineInspect = null;
            _machineFieldBindings.Clear();
            ResetAtmosDevicePanelTracking();
            UpdateAtmosGasEditorPanel();
            return;
        }

        if (_networkOverlays.SelectedAirAlarm is { } airAlarm)
        {
            _lastSelectedAtmosKey = null;
            _lastSelectedRouterEntity = NetEntity.Invalid;
            _lastSelectedMachineEntity = NetEntity.Invalid;
            _lastRenderedMachineInspect = null;
            _machineFieldBindings.Clear();
            ResetAtmosDevicePanelTracking();
            UpdateAirAlarmSelectionPanel(airAlarm);
            return;
        }

        if (_networkOverlays.HasSelectedAtmosDevices)
        {
            _lastSelectedAtmosKey = null;
            _lastSelectedRouterEntity = NetEntity.Invalid;
            _lastSelectedMachineEntity = NetEntity.Invalid;
            _lastRenderedMachineInspect = null;
            _machineFieldBindings.Clear();
            UpdateAtmosDeviceSelectionPanel();
            return;
        }

        ResetAtmosDevicePanelTracking();

        if (_networkOverlays.SelectedAtmosNet is { } atmosNet)
        {
            _lastSelectedRouterEntity = NetEntity.Invalid;
            var key = (atmosNet.AnchorEntity, atmosNet.AnchorNodeName);
            if (_lastSelectedAtmosKey != key)
            {
                _lastSelectedAtmosKey = key;
                Screen.AtmosPipeColorPicker.Color = atmosNet.PipeColor ?? Color.White;
            }

            var totalPipes = Math.Max(atmosNet.TotalPipeCount, atmosNet.PipeWorldPositions.Count);
            var otherZVent = Math.Max(0, atmosNet.VentCount - atmosNet.CurrentMapVentCount);
            var otherZScrub = Math.Max(0, atmosNet.ScrubberCount - atmosNet.CurrentMapScrubberCount);
            var ventText = otherZVent > 0 ? $"{atmosNet.VentCount} ({otherZVent} other Z)" : atmosNet.VentCount.ToString();
            var scrubText = otherZScrub > 0 ? $"{atmosNet.ScrubberCount} ({otherZScrub} other Z)" : atmosNet.ScrubberCount.ToString();

            Screen.OverlaySelectionTitle.Text = $"Atmos Pipe Net #{atmosNet.NetId}";
            Screen.OverlaySelectionDetails.Text =
                $"Pipes: {totalPipes} ({atmosNet.ColorablePipeCount} paintable) | Vents: {ventText} | Scrubbers: {scrubText}";
            UpdateAtmosNetDeviceSelectButtons(atmosNet);
            UpdateAtmosNetAlarmLinkButtons(atmosNet);
            Screen.AtmosColorToolsContainer.Visible = true;
            Screen.AirAlarmSelectionContainer.Visible = false;
            Screen.AtmosGasEditorContainer.Visible = false;
            Screen.AtmosDeviceConfigContainer.Visible = false;
            Screen.PowerConsumersContainer.Visible = false;
            Screen.RouterConfigContainer.Visible = false;
            Screen.MachineConfigContainer.Visible = false;
            Screen.OverlaySelectionPanel.Visible = true;
            return;
        }

        _lastSelectedAtmosKey = null;

        if (_networkOverlays.SelectedPowerNet is { } powerNet)
        {
            _lastSelectedRouterEntity = NetEntity.Invalid;
            var apcCount = 0;
            var smesCount = 0;
            var genCount = 0;

            foreach (var dev in powerNet.HighlightDevices)
            {
                switch (dev.Kind)
                {
                    case MappingPowerDeviceKind.Apc:
                        apcCount++;
                        break;
                    case MappingPowerDeviceKind.Smes:
                        smesCount++;
                        break;
                    case MappingPowerDeviceKind.Generator:
                        genCount++;
                        break;
                }
            }

            Screen.OverlaySelectionTitle.Text = $"Power {powerNet.Voltage} Net #{powerNet.NetId}";
            Screen.OverlaySelectionDetails.Text =
                $"Max Supply: {MappingNetworkOverlay.FormatPower(powerNet.MaxSupplyW)}\n" +
                $"Current Load: {MappingNetworkOverlay.FormatPower(powerNet.ConsumptionW)} | Potential (All On): {MappingNetworkOverlay.FormatPower(powerNet.PotentialConsumptionW)}\n" +
                $"APCs: {apcCount} (Cyan) | SMES: {smesCount} (Magenta) | Gen: {genCount} (Green)";

            Screen.PowerConsumersHeader.Text = $"Consumers ({powerNet.Consumers.Count}) — Amber/Coral:";
            Screen.PowerConsumersList.RemoveAllChildren();
            if (powerNet.Consumers.Count == 0)
            {
                Screen.PowerConsumersList.AddChild(new ContentLabel
                {
                    Text = "(No consumers on this net)",
                    WordWrap = false,
                    Selectable = false,
                    FontColorOverride = Color.FromHex("#8AA4B8"),
                });
            }
            else
            {
                foreach (var consumer in powerNet.Consumers)
                {
                    var offTag = consumer.IsEnabled ? string.Empty : " [OFF]";
                    var zTag = consumer.IsOnCurrentMap ? string.Empty : $" [Z{(consumer.ZDepth > 0 ? $"+{consumer.ZDepth}" : consumer.ZDepth.ToString())}]";
                    Screen.PowerConsumersList.AddChild(new ContentLabel
                    {
                        Text = $"• {consumer.Name}: {MappingNetworkOverlay.FormatPower(consumer.PotentialLoadW)}{offTag}{zTag}",
                        WordWrap = true,
                        Selectable = false,
                        FontColorOverride = consumer.IsEnabled
                            ? Color.FromHex("#FFE0B2")
                            : Color.FromHex("#FFAB91"),
                    });
                }
            }

            Screen.AtmosColorToolsContainer.Visible = false;
            Screen.AirAlarmSelectionContainer.Visible = false;
            Screen.AtmosGasEditorContainer.Visible = false;
            Screen.AtmosDeviceConfigContainer.Visible = false;
            Screen.PowerConsumersContainer.Visible = true;
            Screen.RouterConfigContainer.Visible = false;
            Screen.MachineConfigContainer.Visible = false;
            Screen.OverlaySelectionPanel.Visible = true;
            return;
        }

        if (_networkOverlays.SelectedRouter is { } router)
        {
            if (_lastSelectedRouterEntity != router.RouterEntity)
            {
                _lastSelectedRouterEntity = router.RouterEntity;
                Screen.RouterGuidInput.Text = router.DeviceGuid;
                Screen.RouterSsidInput.Text = router.RouterSsid;
                Screen.RouterPasswordInput.Text = router.RouterPassword;
            }

            var status = router.Operational ? $"Online (Net #{router.NetworkId})" : "Paused / Offline";
            var security = string.IsNullOrEmpty(router.RouterPassword) ? "Open" : "Password-Protected";
            Screen.OverlaySelectionTitle.Text = $"Router: {router.Label}";
            Screen.OverlaySelectionDetails.Text =
                $"GUID: {router.DeviceGuid} | {status}\n" +
                $"Security: {security} | Range: {router.Range:0.#} tiles\n" +
                $"Predicted Devices: {router.PredictedDeviceCount} (Cached: {router.CachedDeviceCount})";

            if (!string.IsNullOrEmpty(_networkOverlays.RouterConfigStatus))
            {
                Screen.RouterConfigStatusLabel.Text = _networkOverlays.RouterConfigStatus;
                Screen.RouterConfigStatusLabel.FontColorOverride = _networkOverlays.RouterConfigSuccess
                    ? Color.FromHex("#A5D6A7")
                    : Color.FromHex("#EF9A9A");
                Screen.RouterConfigStatusLabel.Visible = true;
            }
            else
            {
                Screen.RouterConfigStatusLabel.Visible = false;
            }

            Screen.AtmosColorToolsContainer.Visible = false;
            Screen.AirAlarmSelectionContainer.Visible = false;
            Screen.AtmosGasEditorContainer.Visible = false;
            Screen.AtmosDeviceConfigContainer.Visible = false;
            Screen.PowerConsumersContainer.Visible = false;
            Screen.RouterConfigContainer.Visible = true;
            Screen.MachineConfigContainer.Visible = false;
            Screen.OverlaySelectionPanel.Visible = true;
            return;
        }

        if (_networkOverlays.SelectedMachine is { } machine)
        {
            _lastSelectedRouterEntity = NetEntity.Invalid;
            var inspect = _networkOverlays.SelectedMachineInspect;

            Screen.OverlaySelectionTitle.Text = $"Machine: {machine.Name}";
            Screen.OverlaySelectionDetails.Text = inspect != null
                ? $"Prototype: {inspect.PrototypeId} | Editable fields: {inspect.Fields.Count}"
                : "Loading machine components...";

            if (_lastSelectedMachineEntity != machine.Entity || !ReferenceEquals(_lastRenderedMachineInspect, inspect))
            {
                _lastSelectedMachineEntity = machine.Entity;
                _lastRenderedMachineInspect = inspect;
                RebuildMachineConfigFields(inspect);
            }

            if (!string.IsNullOrEmpty(_networkOverlays.MachineConfigStatus))
            {
                Screen.MachineConfigStatusLabel.Text = _networkOverlays.MachineConfigStatus;
                Screen.MachineConfigStatusLabel.FontColorOverride = _networkOverlays.MachineConfigSuccess
                    ? Color.FromHex("#A5D6A7")
                    : Color.FromHex("#EF9A9A");
                Screen.MachineConfigStatusLabel.Visible = true;
            }
            else
            {
                Screen.MachineConfigStatusLabel.Visible = false;
            }

            Screen.AtmosColorToolsContainer.Visible = false;
            Screen.AirAlarmSelectionContainer.Visible = false;
            Screen.AtmosGasEditorContainer.Visible = false;
            Screen.AtmosDeviceConfigContainer.Visible = false;
            Screen.PowerConsumersContainer.Visible = false;
            Screen.RouterConfigContainer.Visible = false;
            Screen.MachineConfigContainer.Visible = true;
            Screen.OverlaySelectionPanel.Visible = true;
            return;
        }

        _lastSelectedRouterEntity = NetEntity.Invalid;
        _lastSelectedMachineEntity = NetEntity.Invalid;
        _lastRenderedMachineInspect = null;
        _machineFieldBindings.Clear();
        Screen.AtmosColorToolsContainer.Visible = false;
        Screen.AirAlarmSelectionContainer.Visible = false;
        Screen.AtmosGasEditorContainer.Visible = false;
        Screen.AtmosDeviceConfigContainer.Visible = false;
        Screen.PowerConsumersContainer.Visible = false;
        Screen.RouterConfigContainer.Visible = false;
        Screen.MachineConfigContainer.Visible = false;
        Screen.OverlaySelectionPanel.Visible = false;
    }

    private void RebuildMachineConfigFields(MappingMachineInspectDataEvent? inspect)
    {
        Screen.MachineConfigFieldsList.RemoveAllChildren();
        _machineFieldBindings.Clear();

        if (inspect == null || inspect.Fields.Count == 0)
        {
            Screen.MachineConfigFieldsList.AddChild(new ContentLabel
            {
                Text = inspect == null ? "Loading..." : "(No editable generic components found)",
                WordWrap = true,
                Selectable = false,
                FontColorOverride = Color.FromHex("#8AA4B8"),
            });
            return;
        }

        string? lastSection = null;
        foreach (var field in inspect.Fields)
        {
            if (!string.Equals(lastSection, field.Section, StringComparison.Ordinal))
            {
                lastSection = field.Section;
                Screen.MachineConfigFieldsList.AddChild(new ContentLabel
                {
                    Text = $"— {field.Section} —",
                    WordWrap = false,
                    Selectable = false,
                    FontColorOverride = Color.FromHex("#FFCC80"),
                    Margin = new Thickness(0, 4, 0, 1),
                });
            }

            switch (field.Kind)
            {
                case MappingMachineFieldKind.Bool:
                {
                    var cb = new ContentCheckBox
                    {
                        Text = field.Label,
                        Pressed = field.BoolValue,
                        MinHeight = 24,
                        HorizontalExpand = true,
                    };
                    Screen.MachineConfigFieldsList.AddChild(cb);
                    _machineFieldBindings.Add((field, () => new MappingMachineFieldUpdate
                    {
                        Key = field.Key,
                        Kind = field.Kind,
                        BoolValue = cb.Pressed,
                    }));
                    break;
                }
                case MappingMachineFieldKind.Float:
                {
                    var row = new ContentBoxContainer
                    {
                        Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                        SeparationOverride = 6,
                        HorizontalExpand = true,
                    };
                    row.AddChild(new ContentLabel
                    {
                        Text = field.Label,
                        WordWrap = false,
                        Selectable = false,
                        VerticalAlignment = Control.VAlignment.Center,
                        MinWidth = 135,
                        FontColorOverride = Color.FromHex("#C8D6E5"),
                    });
                    var edit = new ContentLineEdit
                    {
                        Text = field.FloatValue.ToString("0.###", CultureInfo.InvariantCulture),
                        MinHeight = 24,
                        HorizontalExpand = true,
                    };
                    row.AddChild(edit);
                    Screen.MachineConfigFieldsList.AddChild(row);
                    _machineFieldBindings.Add((field, () =>
                    {
                        if (!float.TryParse(edit.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                            return null;

                        return new MappingMachineFieldUpdate
                        {
                            Key = field.Key,
                            Kind = field.Kind,
                            FloatValue = parsed,
                        };
                    }));
                    break;
                }
                case MappingMachineFieldKind.String:
                case MappingMachineFieldKind.ColorHex:
                {
                    var row = new ContentBoxContainer
                    {
                        Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                        SeparationOverride = 6,
                        HorizontalExpand = true,
                    };
                    row.AddChild(new ContentLabel
                    {
                        Text = field.Label,
                        WordWrap = false,
                        Selectable = false,
                        VerticalAlignment = Control.VAlignment.Center,
                        MinWidth = 110,
                        FontColorOverride = Color.FromHex("#C8D6E5"),
                    });
                    var edit = new ContentLineEdit
                    {
                        Text = field.StringValue,
                        MinHeight = 24,
                        HorizontalExpand = true,
                    };
                    row.AddChild(edit);
                    Screen.MachineConfigFieldsList.AddChild(row);
                    _machineFieldBindings.Add((field, () => new MappingMachineFieldUpdate
                    {
                        Key = field.Key,
                        Kind = field.Kind,
                        StringValue = edit.Text,
                    }));
                    break;
                }
                case MappingMachineFieldKind.Enum:
                {
                    var options = field.EnumOptions is { Count: > 0 }
                        ? field.EnumOptions
                        : new List<string> { field.StringValue };
                    var currentIdx = Math.Max(0, options.FindIndex(o => string.Equals(o, field.StringValue, StringComparison.OrdinalIgnoreCase)));
                    var row = new ContentBoxContainer
                    {
                        Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                        SeparationOverride = 6,
                        HorizontalExpand = true,
                    };
                    row.AddChild(new ContentLabel
                    {
                        Text = field.Label,
                        WordWrap = false,
                        Selectable = false,
                        VerticalAlignment = Control.VAlignment.Center,
                        MinWidth = 110,
                        FontColorOverride = Color.FromHex("#C8D6E5"),
                    });
                    var cycleBtn = new ContentButton
                    {
                        Text = options[currentIdx],
                        MinHeight = 24,
                        HorizontalExpand = true,
                        ToolTip = "Click to cycle value",
                    };
                    cycleBtn.OnPressed += _ =>
                    {
                        currentIdx = (currentIdx + 1) % options.Count;
                        cycleBtn.Text = options[currentIdx];
                    };
                    row.AddChild(cycleBtn);
                    Screen.MachineConfigFieldsList.AddChild(row);
                    _machineFieldBindings.Add((field, () => new MappingMachineFieldUpdate
                    {
                        Key = field.Key,
                        Kind = field.Kind,
                        StringValue = options[currentIdx],
                    }));
                    break;
                }
            }
        }
    }

    private void UpdateOverlayStatsHud(MappingNetworkOverlaySnapshotEvent? snapshot)
    {
        var flags = _networkOverlays.ActiveFlags;
        if (flags == MappingNetworkOverlayFlags.None)
        {
            Screen.OverlayStatsPanel.Visible = false;
            return;
        }

        var sb = new StringBuilder();

        if ((flags & MappingNetworkOverlayFlags.Power) != 0)
        {
            if (snapshot != null)
            {
                sb.AppendLine(
                    $"Power: {snapshot.PowerNets.Count} grid(s) | Max Supply: {MappingNetworkOverlay.FormatPower(snapshot.TotalPowerMaxSupplyW)} | Load: {MappingNetworkOverlay.FormatPower(snapshot.TotalPowerConsumptionW)} | Potential (All On): {MappingNetworkOverlay.FormatPower(snapshot.TotalPowerPotentialConsumptionW)}");
            }
            else
            {
                sb.AppendLine("Power: Loading...");
            }
        }

        if ((flags & MappingNetworkOverlayFlags.Atmos) != 0)
        {
            if (snapshot != null)
            {
                sb.AppendLine(
                    $"Atmos: {snapshot.AtmosNets.Count} pipe net(s) | Vents: {snapshot.TotalAtmosVents} | Scrubbers: {snapshot.TotalAtmosScrubbers}");
            }
            else
            {
                sb.AppendLine("Atmos: Loading...");
            }
        }

        if ((flags & MappingNetworkOverlayFlags.Router) != 0)
        {
            if (snapshot != null)
            {
                var connectedDevices = 0;
                for (var i = 0; i < snapshot.RouterDeviceLinks.Count; i++)
                {
                    if (snapshot.RouterDeviceLinks[i].HasRouter)
                        connectedDevices++;
                }

                var uncoveredDevices = snapshot.RouterDeviceLinks.Count - connectedDevices;
                sb.AppendLine(
                    $"Router: {snapshot.TotalRouterNetworks} net(s) | Routers: {snapshot.Routers.Count} | Links: {snapshot.RouterLinks.Count} | Devices: {connectedDevices} linked, {uncoveredDevices} uncovered");
            }
            else
            {
                sb.AppendLine("Router: Loading...");
            }
        }

        if ((flags & MappingNetworkOverlayFlags.Machines) != 0)
        {
            if (snapshot != null)
            {
                sb.AppendLine($"Machines: {snapshot.Machines.Count} configurable machine(s) on map");
            }
            else
            {
                sb.AppendLine("Machines: Loading...");
            }
        }

        if ((flags & MappingNetworkOverlayFlags.Atmos) != 0)
        {
            sb.AppendLine("Atmos: Click a pipe to recolor; click, Shift+click, or drag a box over vents/scrubbers to configure.");
        }
        else if ((flags & (MappingNetworkOverlayFlags.Power | MappingNetworkOverlayFlags.Router | MappingNetworkOverlayFlags.Machines)) != 0)
        {
            sb.AppendLine("Click a cable net to inspect consumers, a router to configure, or a machine to edit components.");
        }

        Screen.OverlayStatsLabel.Text = sb.ToString().TrimEnd();
        Screen.OverlayStatsPanel.Visible = true;
    }

    private void OnEntityReplacePressed(ButtonToggledEventArgs args)
    {
        _placement.Replacement = args.Pressed;
    }

    private void OnEntityPlacementSelected(string selectedMode)
    {
        if (_placement.CurrentMode == null || _placement.CurrentPermission == null || _placement.CurrentPermission.IsTile)
            return;

        var permission = _placement.CurrentPermission;
        var placementOption = selectedMode;
        if (string.IsNullOrEmpty(placementOption) || placementOption == IPlacementManager.DefaultModeName)
        {
            if (permission.EntityType != null &&
                _prototypeManager.TryIndex<EntityPrototype>(permission.EntityType, out var entity))
            {
                placementOption = entity.PlacementMode;
            }
            else
            {
                placementOption = permission.PlacementOption;
            }
        }

        var placement = new PlacementInformation
        {
            PlacementOption = placementOption,
            EntityType = permission.EntityType,
            TileType = permission.TileType,
            Range = 2,
            IsTile = permission.IsTile,
        };

        _placement.BeginPlacing(placement);
    }

    private void OnTilePlacementSelected(string selectedMode)
    {
        if (_placement.CurrentMode == null || _placement.CurrentPermission == null || !_placement.CurrentPermission.IsTile)
            return;

        var permission = _placement.CurrentPermission;
        var placement = new PlacementInformation
        {
            PlacementOption = string.IsNullOrEmpty(selectedMode) ? DefaultTilePlacementMode : selectedMode,
            TileType = permission.TileType,
            IsTile = true,
        };

        _placement.BeginPlacing(placement);
    }

    private void OnEraseTileToggled(ButtonToggledEventArgs args)
    {
        if (args.Pressed == _isRemovingTile)
            return;

        if (args.Pressed)
        {
            BeginQuickTilePlacement(SpaceTileId, isRemoveTile: true);
        }
        else
        {
            ClearQuickTileModes();
            _placement.Clear();
            UpdateContextualPanels();
        }
    }

    private void OnOpenSpaceTileToggled(ButtonToggledEventArgs args)
    {
        if (args.Pressed == _isPlacingOpenSpace)
            return;

        if (args.Pressed)
        {
            BeginQuickTilePlacement(OpenSpaceTileId, isRemoveTile: false);
        }
        else
        {
            ClearQuickTileModes();
            _placement.Clear();
            UpdateContextualPanels();
        }
    }

    private void BeginQuickTilePlacement(string tileId, bool isRemoveTile)
    {
        if (!_prototypeManager.TryIndex<ContentTileDefinition>(tileId, out var tile))
        {
            ClearQuickTileModes();
            return;
        }

        if (_placement.Eraser)
            DisableEraser();

        Screen.EraseDecalButton.Pressed = false;
        _updateEraseDecal = false;
        _decal.SetActive(false);
        Screen.Prototypes.SetSelected(null);

        _isRemovingTile = isRemoveTile;
        _isPlacingOpenSpace = !isRemoveTile;
        Screen.EraseTileButton.Pressed = isRemoveTile;
        Screen.TileRemoveQuickButton.Pressed = isRemoveTile;
        Screen.TileOpenSpaceQuickButton.Pressed = !isRemoveTile;

        _placement.BeginPlacing(new PlacementInformation
        {
            PlacementOption = GetSelectedTilePlacementMode(),
            TileType = tile.TileId,
            IsTile = true,
        });

        UpdateContextualPanels();
    }

    private void OnEraseEntityPressed(ButtonEventArgs args)
    {
        if (args.Button.Pressed == _placement.Eraser)
            return;

        if (args.Button.Pressed)
            EnableEraser();
        else
            DisableEraser();
    }

    private void OnEraseDecalPressed(ButtonToggledEventArgs args)
    {
        _placement.Clear();
        Deselect();
        Screen.EraseEntityButton.Pressed = false;
        _updatePlacement = true;
        _updateEraseDecal = args.Pressed;
    }

    private void EnableEraser()
    {
        if (_placement.Eraser)
            return;

        ClearQuickTileModes();
        _placement.Clear();
        _placement.ToggleEraser();
        Screen.EntityPlacementMode.Disabled = true;
        Screen.EraseDecalButton.Pressed = false;
        Deselect();
    }

    private void DisableEraser()
    {
        if (!_placement.Eraser)
            return;

        _placement.ToggleEraser();
        Screen.EntityPlacementMode.Disabled = false;
    }

    private void EnablePick()
    {
        Screen.UnPressActionsExcept(Screen.Pick);
        State = CursorState.Pick;
    }

    private void DisablePick()
    {
        Screen.Pick.Pressed = false;
        State = CursorState.None;
    }

    private void EnableDelete()
    {
        Screen.UnPressActionsExcept(Screen.Delete);
        State = CursorState.Delete;
        EnableEraser();
    }

    private void DisableDelete()
    {
        Screen.Delete.Pressed = false;
        State = CursorState.None;
        DisableEraser();
    }

    private bool HandleMappingUnselect(in PointerInputCmdArgs args)
    {
        if (Screen.Prototypes.SelectedPrototype is not { Prototype: DecalPrototype })
            return false;

        Deselect();
        return true;
    }

    private bool HandleSaveMap(in PointerInputCmdArgs args)
    {
#if FULL_RELEASE
        return false;
#else
        if (!_admin.IsAdmin(true) || !_admin.HasFlag(AdminFlags.Host))
            return false;

        if (IsCurrentMapMultiZ(out var zInfo))
        {
            Screen.ShowMultiZSaveAlert(
                "WARNING: Multi-Z Map Detected — Use mz_savemap / mz_save!",
                $"You are editing a Multi-Z map ({zInfo}). Saving normally (Ctrl+S / savemap / savegrid) will NOT save the Multi-Z folder structure.\nUse console commands: mz_savemap <folderPath> (full map stack) or mz_save <assemblyOrGridNetEntity> <folderPath> (Multi-Z grid).",
                allowProceed: true);
            return true;
        }

        SaveMap();
        return true;
#endif
    }

    private bool IsCurrentMapMultiZ(out string details)
    {
        details = string.Empty;
        if (_playerManager.LocalEntity is not { Valid: true } local ||
            !_entityManager.TryGetComponent<TransformComponent>(local, out var xform) ||
            xform.MapUid is not { Valid: true } mapUid)
        {
            return false;
        }

        if (_zLevels.TryGetZNetwork(mapUid, out _))
        {
            var depth = _zLevels.GetDepth(mapUid);
            var label = _zLevels.GetDeckLabel(mapUid);
            details = $"Z: {(depth > 0 ? $"+{depth}" : depth.ToString())} ({label})";
            return true;
        }

        if (xform.GridUid is { Valid: true } gridUid &&
            _entityManager.HasComponent<MultiZGridDeckComponent>(gridUid))
        {
            details = "MultiZGrid deck";
            return true;
        }

        return false;
    }

    private void OnMultiZSaveAlertDismissPressed(ButtonEventArgs args)
    {
        Screen.HideMultiZSaveAlert();
    }

    private void OnMultiZSaveAlertProceedPressed(ButtonEventArgs args)
    {
        Screen.HideMultiZSaveAlert();
        SaveMap();
    }

    private bool HandleEnablePick(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        EnablePick();
        return true;
    }

    private bool HandleDisablePick(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        DisablePick();
        return true;
    }

    private bool HandleEnableDelete(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        EnableDelete();
        return true;
    }

    private bool HandleDisableDelete(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        DisableDelete();
        return true;
    }

    private bool HandlePick(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        if (State != CursorState.Pick)
            return false;

        MappingPrototype? button = null;

        // Try and get tile under it
        // TODO: Separate mode for decals.
        if (!uid.IsValid())
        {
            var mapPos = _transform.ToMapCoordinates(coords);

            if (_maps.TryFindGridAt(mapPos, out var gridUid, out var grid) &&
                _entityManager.System<SharedMapSystem>().TryGetTileRef(gridUid, grid, coords, out var tileRef) &&
                _allPrototypesDict.TryGetValue(_entityManager.System<TurfSystem>().GetContentTileDefinition(tileRef), out button))
            {
                OnSelected(button);
                return true;
            }
        }

        if (button == null)
        {
            if (uid == EntityUid.Invalid ||
                _entityManager.GetComponentOrNull<MetaDataComponent>(uid) is not { EntityPrototype: { } prototype } ||
                !_allPrototypesDict.TryGetValue(prototype, out button))
            {
                // we always block other input handlers if pick mode is enabled
                // this makes you not accidentally place something in space because you
                // miss-clicked while holding down the pick hotkey
                return true;
            }

            // Selected an entity
            OnSelected(button);

            // Match rotation
            _placement.Direction = _entityManager.GetComponent<TransformComponent>(uid).LocalRotation.GetDir();
        }

        return true;
    }

    private bool HandleEditorCancelPlace(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        if (!Screen.EraseDecalButton.Pressed)
            return false;

        _entityNetwork.SendSystemNetworkMessage(new RequestDecalRemovalEvent(_entityManager.GetNetCoordinates(coords)));
        return true;
    }

    private bool HandleCancelEraseDecal(in PointerInputCmdArgs args)
    {
        if (!Screen.EraseDecalButton.Pressed)
            return false;

        Screen.EraseDecalButton.Pressed = false;
        return true;
    }

    private async void SaveMap()
    {
        await _mapping.SaveMap();
    }

    public EntityUid? GetHoveredEntity()
    {
        if (UserInterfaceManager.CurrentlyHovered is not IViewportControl viewport ||
            _input.MouseScreenPosition is not { IsValid: true } position)
        {
            return null;
        }

        var mapPos = viewport.PixelToMap(position.Position);
        return GetClickedEntity(mapPos);
    }

    private void OnZMoveUpPressed(ButtonEventArgs args) => SendZMove(1);
    private void OnZMoveDownPressed(ButtonEventArgs args) => SendZMove(-1);
    private void OnZExpandUpPressed(ButtonEventArgs args) => SendZExpand(1);
    private void OnZExpandDownPressed(ButtonEventArgs args) => SendZExpand(-1);

    private void SendZMove(int deltaZ)
    {
        _entityNetwork.SendSystemNetworkMessage(new MappingMoveZLevelRequestEvent(deltaZ));
    }

    private void SendZExpand(int deltaZ)
    {
        _entityNetwork.SendSystemNetworkMessage(new MappingExpandGridZLevelRequestEvent(deltaZ));
    }

    private void UpdateZLevelStatusLabel()
    {
        if (_playerManager.LocalEntity is not { Valid: true } local ||
            !_entityManager.TryGetComponent<TransformComponent>(local, out var xform))
        {
            return;
        }

        var mapUid = xform.MapUid ?? EntityUid.Invalid;
        if (mapUid == _lastZLabelMapUid)
            return;

        _lastZLabelMapUid = mapUid;
        if (!mapUid.IsValid())
        {
            Screen.ZLevelLabel.Text = "Z: -";
            Screen.ZLevelLabel.ToolTip = null;
            return;
        }

        if (_zLevels.TryGetZNetwork(mapUid, out _))
        {
            var depth = _zLevels.GetDepth(mapUid);
            Screen.ZLevelLabel.Text = $"Z: {(depth > 0 ? $"+{depth}" : depth.ToString())} [MZ]";
            Screen.ZLevelLabel.ToolTip = "Multi-Z map active. Save with: mz_savemap <folderPath> or mz_save <entity> <folderPath>";
        }
        else
        {
            Screen.ZLevelLabel.Text = "Z: 0";
            Screen.ZLevelLabel.ToolTip = null;
        }
    }

    public override void FrameUpdate(FrameEventArgs e)
    {
        UpdateZLevelStatusLabel();
        UpdateAtmosBoxDrag();
        Screen.Fullbright.Disabled = _lightManager.LockConsoleAccess;
        Screen.Fullbright.Pressed = !_lightManager.Enabled;

        if (_updatePlacement)
        {
            _updatePlacement = false;

            if (!_placement.IsActive && _decal.GetActiveDecal().Decal == null)
                Deselect();

            Screen.EraseEntityButton.Pressed = _placement.Eraser;
            Screen.EraseDecalButton.Pressed = _updateEraseDecal;
            Screen.EntityPlacementMode.Disabled = _placement.Eraser;
        }
    }

    public enum MappingBrowseMode
    {
        Categories,
        Entities,
        Tiles,
        Decals,
    }

    // TODO this doesn't handle pressing down multiple state hotkeys at the moment
    public enum CursorState
    {
        None,
        Pick,
        Delete
    }
}
