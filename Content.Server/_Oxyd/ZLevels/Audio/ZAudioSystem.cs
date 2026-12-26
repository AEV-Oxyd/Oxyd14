using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server._Oxyd.ZLevels.Audio;

/// <summary>
/// Relays spatial audio across adjacent Z-levels with open-stairwell (-5 dB) vs solid-floor muffled (-9 dB)
/// attenuation, and emits cross-Z audio feedback for fall impacts and deck hull bullet strikes.
/// </summary>
public sealed partial class ZAudioSystem : EntitySystem
{
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZBallisticSystem _zBallistic = default!;

    public const float OpenFloorAttenuationDb = -5f;
    public const float SolidFloorAttenuationDb = -9f;

    private readonly SoundSpecifier _fallThudSound = new SoundPathSpecifier("/Audio/Effects/thudswoosh.ogg");
    private readonly SoundSpecifier _hullImpactSound = new SoundPathSpecifier("/Audio/Effects/clang.ogg");

    [SubscribeLocalEvent]
    private void OnFallImpact(Entity<ZPhysicsComponent> ent, ref ZLevelFallImpactEvent args)
    {
        if (args.DecksFallen <= 0)
            return;

        var coords = Transform(ent.Owner).Coordinates;
        PlayCrossZ(_fallThudSound, coords, AudioParams.Default.WithVolume(-2f));
    }

    [SubscribeLocalEvent]
    private void OnDeckHullImpact(Entity<MapGridComponent> ent, ref ZDeckHullImpactEvent args)
    {
        var localPt = Vector2.Transform(args.WorldImpactPoint, _transform.GetInvWorldMatrix(ent.Owner));
        PlayCrossZ(_hullImpactSound, new EntityCoordinates(ent.Owner, localPt), AudioParams.Default.WithVolume(-4f));
    }

    /// <summary>
    /// Plays <paramref name="sound"/> at <paramref name="sourceCoords"/> and relays attenuated copies
    /// to adjacent Z-levels within <paramref name="maxDeltaZ"/>.
    /// </summary>
    public void PlayCrossZ(
        SoundSpecifier sound,
        EntityCoordinates sourceCoords,
        AudioParams? baseParams = null,
        int maxDeltaZ = 1)
    {
        var resolvedParams = baseParams ?? AudioParams.Default;
        _audio.PlayPvs(sound, sourceCoords, resolvedParams);

        var worldCoords = _transform.ToMapCoordinates(sourceCoords);
        if (worldCoords.MapId == MapId.Nullspace ||
            !_zLevels.TryGetZMap(worldCoords.MapId, out var zMap))
        {
            return;
        }

        var openDown = _zBallistic.IsWorldPosOpenDownward(worldCoords.MapId, worldCoords.Position);

        for (var step = 1; step <= maxDeltaZ; step++)
        {
            if (_zLevels.TryGetMapOffset(zMap.Owner, -step, out var lowerMapUid) &&
                TryComp<MapComponent>(lowerMapUid, out _))
            {
                var atten = (openDown ? OpenFloorAttenuationDb : SolidFloorAttenuationDb) * step;
                _audio.PlayPvs(
                    sound,
                    new EntityCoordinates(lowerMapUid, worldCoords.Position),
                    resolvedParams.AddVolume(atten));
            }

            if (_zLevels.TryGetMapOffset(zMap.Owner, step, out var upperMapUid) &&
                TryComp<MapComponent>(upperMapUid, out var upperMapComp))
            {
                var openUp = _zBallistic.IsWorldPosOpenDownward(upperMapComp.MapId, worldCoords.Position);
                var atten = (openUp ? OpenFloorAttenuationDb : SolidFloorAttenuationDb) * step;
                _audio.PlayPvs(
                    sound,
                    new EntityCoordinates(upperMapUid, worldCoords.Position),
                    resolvedParams.AddVolume(atten));
            }
        }
    }
}
