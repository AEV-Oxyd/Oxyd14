using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared.Body;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Inventory;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Renders a client-side humanoid preview entity for Station/Crew Records and Criminal/Security Records:
/// - When <see cref="IsHeadshot"/> is true (Crew Records): renders a zoomed, cropped headshot of the subject.
/// - When <see cref="WearPrisonAttire"/> is true (Security Records): equips the subject in a gray jumpsuit
///   (<c>ClothingUniformJumpsuitColorGrey</c>) and black shoes (<c>ClothingShoesColorBlack</c>) and renders
///   the entire full-body subject.
/// </summary>
public sealed class RecordSubjectPhotoControl : ContentControl
{
    public const string PrisonJumpsuitProtoId = "ClothingUniformJumpsuitColorGrey";
    public const string PrisonShoesProtoId = "ClothingShoesColorBlack";

    private readonly IEntityManager _entMan;
    private readonly IPrototypeManager _proto;
    private readonly List<EntityUid> _spawnedEquipment = new();

    private SpriteSystem? _spriteSystem;
    private TransformSystem? _transformSystem;

    private string _lastSignature = string.Empty;
    private string _cachedKey = string.Empty;
    private string _cachedName = string.Empty;
    private string _cachedSpecies = "Human";
    private string _cachedGender = "Epicene";
    private int _cachedAge = 25;
    private string _cachedJobProto = string.Empty;
    private HumanoidCharacterProfile? _cachedProfile;

    public bool IsHeadshot { get; }
    public bool WearPrisonAttire { get; }

    public EntityUid PreviewDummy { get; private set; } = EntityUid.Invalid;
    public string LoadedSubjectKey => _cachedKey;
    public string LoadedSubjectName => _cachedName;
    public string? EquippedJumpsuitPrototype { get; private set; }
    public string? EquippedShoesPrototype { get; private set; }

    public RecordSubjectPhotoControl(bool isHeadshot, bool wearPrisonAttire)
    {
        _entMan = IoCManager.Resolve<IEntityManager>();
        _proto = IoCManager.Resolve<IPrototypeManager>();

        IsHeadshot = isHeadshot;
        WearPrisonAttire = wearPrisonAttire;
        RectClipContent = true;
        MinSize = isHeadshot ? new Vector2(92f, 92f) : new Vector2(104f, 128f);
        MaxSize = isHeadshot ? new Vector2(92f, 92f) : new Vector2(104f, 128f);
    }

    public void SetSubject(
        string key,
        string name,
        string species,
        string gender,
        int age,
        string jobProtoId,
        HumanoidCharacterProfile? profile)
    {
        _cachedKey = key ?? string.Empty;
        _cachedName = name ?? string.Empty;
        _cachedSpecies = string.IsNullOrWhiteSpace(species) ? "Human" : species;
        _cachedGender = string.IsNullOrWhiteSpace(gender) ? "Epicene" : gender;
        _cachedAge = Math.Clamp(age, 1, 200);
        _cachedJobProto = jobProtoId ?? string.Empty;
        _cachedProfile = profile;

        if (string.IsNullOrWhiteSpace(_cachedName))
        {
            ClearPreview();
            return;
        }

        var profileHash = profile != null
            ? $"{profile.Species.Id}:{profile.Sex}:{profile.Appearance.SkinColor.ToHex()}:{profile.Appearance.EyeColor.ToHex()}:{profile.Appearance.Markings.Count}"
            : "default";
        var sig = $"{_cachedKey}|{_cachedName}|{_cachedSpecies}|{_cachedGender}|{_cachedAge}|{_cachedJobProto}|{IsHeadshot}|{WearPrisonAttire}|{profileHash}";
        if (sig == _lastSignature && _entMan.EntityExists(PreviewDummy))
            return;

        RebuildPreviewEntity(sig);
    }

    public void ClearPreview()
    {
        _lastSignature = string.Empty;
        EquippedJumpsuitPrototype = null;
        EquippedShoesPrototype = null;

        for (var i = 0; i < _spawnedEquipment.Count; i++)
        {
            var eq = _spawnedEquipment[i];
            if (_entMan.EntityExists(eq))
                _entMan.DeleteEntity(eq);
        }
        _spawnedEquipment.Clear();

        if (_entMan.EntityExists(PreviewDummy))
            _entMan.DeleteEntity(PreviewDummy);

        PreviewDummy = EntityUid.Invalid;
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();

        if (!string.IsNullOrWhiteSpace(_cachedName) && !_entMan.EntityExists(PreviewDummy))
        {
            SetSubject(_cachedKey, _cachedName, _cachedSpecies, _cachedGender, _cachedAge, _cachedJobProto, _cachedProfile);
        }
    }

    protected override void ExitedTree()
    {
        base.ExitedTree();
        ClearPreview();
    }

    private void RebuildPreviewEntity(string signature)
    {
        ClearPreview();
        _lastSignature = signature;

        var validSpecies = _proto.HasIndex<SpeciesPrototype>(_cachedSpecies)
            ? new ProtoId<SpeciesPrototype>(_cachedSpecies)
            : HumanoidCharacterProfile.DefaultSpecies;

        var parsedSex = _cachedGender.Equals("Female", StringComparison.OrdinalIgnoreCase)
            ? Sex.Female
            : Sex.Male;

        HumanoidCharacterProfile resolvedProfile;
        if (_cachedProfile != null)
        {
            resolvedProfile = new HumanoidCharacterProfile(_cachedProfile)
            {
                Name = _cachedName,
                Age = _cachedAge
            };
            if (!_proto.HasIndex<SpeciesPrototype>(resolvedProfile.Species))
                resolvedProfile.Species = validSpecies;
        }
        else
        {
            resolvedProfile = HumanoidCharacterProfile.DefaultWithSpecies(validSpecies, parsedSex);
            resolvedProfile.Name = _cachedName;
            resolvedProfile.Age = _cachedAge;
        }

        var speciesProto = _proto.Index(resolvedProfile.Species);
        PreviewDummy = _entMan.Spawn(speciesProto.DollPrototype, MapCoordinates.Nullspace);
        _entMan.System<MetaDataSystem>().SetEntityName(PreviewDummy, _cachedName);
        _entMan.System<SharedVisualBodySystem>().ApplyProfileTo(PreviewDummy, resolvedProfile);

        var invSys = _entMan.System<InventorySystem>();

        if (WearPrisonAttire)
        {
            if (invSys.TryUnequip(PreviewDummy, "jumpsuit", out var oldSuit, silent: true, force: true, reparent: false))
                _entMan.DeleteEntity(oldSuit.Value);
            if (invSys.TryUnequip(PreviewDummy, "shoes", out var oldShoes, silent: true, force: true, reparent: false))
                _entMan.DeleteEntity(oldShoes.Value);

            if (_proto.HasIndex<EntityPrototype>(PrisonJumpsuitProtoId))
            {
                var suit = _entMan.Spawn(PrisonJumpsuitProtoId, MapCoordinates.Nullspace);
                _spawnedEquipment.Add(suit);
                if (invSys.TryEquip(PreviewDummy, suit, "jumpsuit", silent: true, force: true))
                    EquippedJumpsuitPrototype = PrisonJumpsuitProtoId;
            }

            if (_proto.HasIndex<EntityPrototype>(PrisonShoesProtoId))
            {
                var shoes = _entMan.Spawn(PrisonShoesProtoId, MapCoordinates.Nullspace);
                _spawnedEquipment.Add(shoes);
                if (invSys.TryEquip(PreviewDummy, shoes, "shoes", silent: true, force: true))
                    EquippedShoesPrototype = PrisonShoesProtoId;
            }
        }
        else if (IsHeadshot && !string.IsNullOrWhiteSpace(_cachedJobProto) &&
                 _proto.TryIndex<JobPrototype>(_cachedJobProto, out var jobProto) &&
                 _proto.Resolve(jobProto.StartingGear, out var gear))
        {
            var suitProto = ((IEquipmentLoadout) gear).GetGear("jumpsuit");
            if (!string.IsNullOrEmpty(suitProto) && _proto.HasIndex<EntityPrototype>(suitProto))
            {
                var suit = _entMan.Spawn(suitProto, MapCoordinates.Nullspace);
                _spawnedEquipment.Add(suit);
                if (invSys.TryEquip(PreviewDummy, suit, "jumpsuit", silent: true, force: true))
                    EquippedJumpsuitPrototype = suitProto;
            }
        }

        InvalidateMeasure();
    }

    protected override void Draw(IRenderHandle renderHandle)
    {
        base.Draw(renderHandle);

        var screen = renderHandle.DrawingHandleScreen;
        var bg = WearPrisonAttire ? Color.FromHex("#1A131A") : Color.FromHex("#0A1724");
        var border = WearPrisonAttire ? Color.FromHex("#7E3240") : Color.FromHex("#245C7E");
        var rect = new UIBox2(Vector2.Zero, PixelSize);
        screen.DrawRect(rect, bg);

        var lineColor = WearPrisonAttire ? Color.FromHex("#331D26") : Color.FromHex("#122B3F");
        for (var y = 16; y < (int) PixelSize.Y; y += 16)
        {
            screen.DrawLine(new Vector2(2f, y), new Vector2(PixelSize.X - 2f, y), lineColor);
        }

        if (_entMan.EntityExists(PreviewDummy) &&
            _entMan.TryGetComponent(PreviewDummy, out SpriteComponent? sprite) &&
            _entMan.TryGetComponent(PreviewDummy, out TransformComponent? xform))
        {
            _spriteSystem ??= _entMan.System<SpriteSystem>();
            _transformSystem ??= _entMan.System<TransformSystem>();
            _spriteSystem.ForceUpdate(PreviewDummy);

            Vector2 drawPos;
            Vector2 drawScale;

            if (IsHeadshot)
            {
                var s = MathF.Min(PixelSize.X, PixelSize.Y) / 18f;
                drawScale = new Vector2(s, s);
                drawPos = new Vector2(PixelSize.X * 0.5f, PixelSize.Y * 0.84f);
            }
            else
            {
                var box = sprite.CalculateRotatedBoundingBox(default, Angle.Zero, Angle.Zero).CalcBoundingBox();
                var boxWidthPx = MathF.Max(1f, box.Width * EyeManager.PixelsPerMeter);
                var boxHeightPx = MathF.Max(1f, box.Height * EyeManager.PixelsPerMeter);
                var availX = MathF.Max(8f, PixelSize.X - 8f * UIScale);
                var availY = MathF.Max(8f, PixelSize.Y - 8f * UIScale);
                var s = MathF.Min(availX / boxWidthPx, availY / boxHeightPx);
                var offset = -box.Center * new Vector2(1f, -1f) * EyeManager.PixelsPerMeter * s;
                drawScale = new Vector2(s, s);
                drawPos = PixelSize * 0.5f + offset;
            }

            renderHandle.DrawEntity(
                PreviewDummy,
                drawPos,
                drawScale,
                Angle.Zero,
                Angle.Zero,
                Direction.South,
                sprite,
                xform,
                _transformSystem);
        }

        screen.DrawRect(new UIBox2(0, 0, PixelSize.X, 1), border);
        screen.DrawRect(new UIBox2(0, PixelSize.Y - 1, PixelSize.X, PixelSize.Y), border);
        screen.DrawRect(new UIBox2(0, 0, 1, PixelSize.Y), border);
        screen.DrawRect(new UIBox2(PixelSize.X - 1, 0, PixelSize.X, PixelSize.Y), border);
    }
}
