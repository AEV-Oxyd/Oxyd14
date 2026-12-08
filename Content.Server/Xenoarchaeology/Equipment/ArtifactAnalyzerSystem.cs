using Content.Server._Oxyd.Computers.Network;
using Content.Server.Power.EntitySystems;
using Content.Server.Research.Systems;
using Content.Server.Xenoarchaeology.Artifact;
using Content.Shared._Oxyd.Computers;
using Content.Shared.Popups;
using Content.Shared.Research.Components;
using Content.Shared.Verbs;
using Content.Shared.Xenoarchaeology.Equipment;
using Content.Shared.Xenoarchaeology.Equipment.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Audio.Systems;

namespace Content.Server.Xenoarchaeology.Equipment;

/// <inheritdoc />
public sealed partial class ArtifactAnalyzerSystem : SharedArtifactAnalyzerSystem
{
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private ResearchSystem _research = default!;
    [Dependency] private XenoArtifactSystem _xenoArtifact = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;

    /// <inheritdoc/>
    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<AnalysisConsoleComponent, AnalysisConsoleExtractButtonPressedMessage>(OnExtractButtonPressed);
        SubscribeLocalEvent<ArtifactAnalyzerComponent, GetVerbsEvent<AlternativeVerb>>(OnGetAnalyzerVerbs);
    }

    private void OnGetAnalyzerVerbs(Entity<ArtifactAnalyzerComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || !HasComp<ResearchClientComponent>(ent))
            return;

        var user = args.User;
        args.Verbs.Add(new AlternativeVerb
        {
            Text = Loc.GetString("research-client-server-selection-menu-title"),
            Act = () => _ui.TryToggleUi(ent.Owner, ResearchClientUiKey.Key, user)
        });
    }

    private void OnExtractButtonPressed(Entity<AnalysisConsoleComponent> ent, ref AnalysisConsoleExtractButtonPressedMessage args)
    {
        if (!TryGetArtifactFromConsole(ent, out var artifact))
            return;

        EntityUid? server = null;
        ResearchServerComponent? serverComponent = null;
        if (ent.Comp.AnalyzerEntity is { } analyzer &&
            _research.TryGetClientServer(analyzer, out server, out serverComponent))
        {
            // Awarded via the analysing pad's connected research server.
        }
        else if (!_research.TryGetClientServer(ent, out server, out serverComponent))
        {
            return;
        }

        if (server == null || serverComponent == null)
            return;

        if (!this.IsPowered(server.Value, EntityManager))
            return;

        if (HasComp<EmbeddedComputerHostComponent>(server.Value) && !_router.IsNetworkConnected(server.Value))
            return;

        var sumResearch = 0;
        foreach (var node in _xenoArtifact.GetAllNodes(artifact.Value))
        {
            var research = _xenoArtifact.GetResearchValue(node);
            _xenoArtifact.SetConsumedResearchValue(node, node.Comp.ConsumedResearchValue + research);
            sumResearch += research;
        }

        // 4-16-25: It's a sad day when a scientist makes negative 5k research
        if (sumResearch <= 0)
            return;

        _research.ModifyServerPoints(server.Value, sumResearch, serverComponent);
        _audio.PlayPvs(ent.Comp.ExtractSound, artifact.Value);
        _popup.PopupEntity(Loc.GetString("analyzer-artifact-extract-popup"), artifact.Value, PopupType.Large);
    }
}

