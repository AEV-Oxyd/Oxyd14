using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using Content.Server.Chemistry.Components;
using Content.Server.Popups;
using Content.Server.Storage.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Administration.Logs;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Database;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.DragDrop;
using Content.Shared.FixedPoint;
using Content.Shared.Labels.EntitySystems;
using Content.Shared.Storage;
using JetBrains.Annotations;
using Robust.Server.Audio;
using Robust.Server.GameObjects;
using Robust.Shared.Audio;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;

namespace Content.Server.Chemistry.EntitySystems
{

    /// <summary>
    /// Contains all the server-side logic for ChemMasters.
    /// <seealso cref="ChemMasterComponent"/>
    /// </summary>
    [UsedImplicitly]
    public sealed partial class ChemMasterSystem : EntitySystem
    {
        [Dependency] private PopupSystem _popupSystem = default!;
        [Dependency] private AudioSystem _audioSystem = default!;
        [Dependency] private SharedSolutionContainerSystem _solutionContainerSystem = default!;
        [Dependency] private ItemSlotsSystem _itemSlotsSystem = default!;
        [Dependency] private UserInterfaceSystem _userInterfaceSystem = default!;
        [Dependency] private StorageSystem _storageSystem = default!;
        [Dependency] private LabelSystem _labelSystem = default!;
        [Dependency] private ISharedAdminLogManager _adminLogger = default!;
        [Dependency] private DeviceLinkSystem _deviceLink = default!;

        private const string SyringeSolutionName = "injector";
        private static readonly EntProtoId PillPrototypeId = "Pill";
        private static readonly ProtoId<SourcePortPrototype> PortChemMasterStatusSource = "ChemMasterStatusSource";
        private static readonly ProtoId<SourcePortPrototype> PortMachineStatusSender = "MachineStatusSender";
        private static readonly ProtoId<SinkPortPrototype> PortChemMasterCommandSink = "ChemMasterCommandSink";
        private static readonly ProtoId<SinkPortPrototype> PortMachineCommandReceiver = "MachineCommandReceiver";

        public override void Initialize()
        {
            base.Initialize();

            SubscribeLocalEvent<ChemMasterComponent, ComponentStartup>(SubscribeUpdateUiState);
            SubscribeLocalEvent<ChemMasterComponent, SolutionChangedEvent>(SubscribeUpdateUiState);
            SubscribeLocalEvent<ChemMasterComponent, EntInsertedIntoContainerMessage>(SubscribeUpdateUiState);
            SubscribeLocalEvent<ChemMasterComponent, EntRemovedFromContainerMessage>(SubscribeUpdateUiState);
            // Subscribing to DragDropTargetEvent is a quick fix to ensure the UI updates when fluids are dragged and dropped into the ChemMaster, since Shared.Fluids.EntitySystems.SolutionDumpingSystem.cs bypasses UpdateChemicals().
            // TODO: Remove when proper support for infinite volume solutions is added.
            SubscribeLocalEvent<ChemMasterComponent, DragDropTargetEvent>(SubscribeUpdateUiState);
            SubscribeLocalEvent<ChemMasterComponent, BoundUIOpenedEvent>(SubscribeUpdateUiState);

            SubscribeLocalEvent<ChemMasterComponent, ChemMasterSetModeMessage>(OnSetModeMessage);
            SubscribeLocalEvent<ChemMasterComponent, ChemMasterSortingTypeCycleMessage>(OnCycleSortingTypeMessage);
            SubscribeLocalEvent<ChemMasterComponent, ChemMasterSetPillTypeMessage>(OnSetPillTypeMessage);
            SubscribeLocalEvent<ChemMasterComponent, ChemMasterReagentAmountButtonMessage>(OnReagentButtonMessage);
            SubscribeLocalEvent<ChemMasterComponent, ChemMasterCreatePillsMessage>(OnCreatePillsMessage);
            SubscribeLocalEvent<ChemMasterComponent, ChemMasterOutputToBottleMessage>(OnOutputToBottleMessage);
            SubscribeLocalEvent<ChemMasterComponent, ChemMasterOutputDrawSourceMessage>(OnSetDrawSourceMessage);
            SubscribeLocalEvent<ChemMasterComponent, SignalReceivedEvent<ComputerPacket>>(OnChemMasterComputerPacket);
            SubscribeLocalEvent<ChemMasterComponent, SignalReceivedEvent<ComputerDeviceLinkPayload>>(OnChemMasterDeviceLinkSignal);
        }

        private void SubscribeUpdateUiState<T>(Entity<ChemMasterComponent> ent, ref T ev)
        {
            UpdateUiState(ent);
        }

        private void UpdateUiState(Entity<ChemMasterComponent> ent, bool updateLabel = false, string? statusFeedback = null)
        {
            var (owner, chemMaster) = ent;
            if (!_solutionContainerSystem.TryGetSolution(owner, SharedChemMaster.BufferSolutionName, out _, out var bufferSolution))
                return;
            var inputContainer = _itemSlotsSystem.GetItemOrNull(owner, SharedChemMaster.InputSlotName);
            var outputContainer = _itemSlotsSystem.GetItemOrNull(owner, SharedChemMaster.OutputSlotName);

            var bufferReagents = bufferSolution.Contents;
            var bufferCurrentVolume = bufferSolution.Volume;

            var inputInfo = BuildInputContainerInfo(inputContainer);
            var outputInfo = BuildOutputContainerInfo(outputContainer);

            var state = new ChemMasterBoundUserInterfaceState(
                chemMaster.Mode, chemMaster.SortingType, inputInfo, outputInfo,
                bufferReagents, bufferCurrentVolume, chemMaster.PillType, chemMaster.PillDosageLimit, updateLabel, chemMaster.DrawSource);

            _userInterfaceSystem.SetUiState(owner, ChemMasterUiKey.Key, state);
            EmitChemMasterStatus(ent, bufferSolution, inputInfo, outputContainer, outputInfo, statusFeedback);
        }

        private void OnSetModeMessage(Entity<ChemMasterComponent> chemMaster, ref ChemMasterSetModeMessage message)
        {
            // Ensure the mode is valid, either Transfer or Discard.
            if (!Enum.IsDefined(typeof(ChemMasterMode), message.ChemMasterMode))
                return;

            chemMaster.Comp.Mode = message.ChemMasterMode;
            UpdateUiState(chemMaster);
            ClickSound(chemMaster);
        }

        private void OnCycleSortingTypeMessage(Entity<ChemMasterComponent> chemMaster, ref ChemMasterSortingTypeCycleMessage message)
        {
            chemMaster.Comp.SortingType++;
            if (chemMaster.Comp.SortingType > ChemMasterSortingType.Latest)
                chemMaster.Comp.SortingType = ChemMasterSortingType.None;
            UpdateUiState(chemMaster);
            ClickSound(chemMaster);
        }

        private void OnSetPillTypeMessage(Entity<ChemMasterComponent> chemMaster, ref ChemMasterSetPillTypeMessage message)
        {
            // Ensure valid pill type. There are 20 pills selectable, 0-19.
            if (message.PillType > SharedChemMaster.PillTypes - 1)
                return;

            chemMaster.Comp.PillType = message.PillType;
            UpdateUiState(chemMaster);
            ClickSound(chemMaster);
        }

        private void OnReagentButtonMessage(Entity<ChemMasterComponent> chemMaster, ref ChemMasterReagentAmountButtonMessage message)
        {
            // Ensure the amount corresponds to one of the reagent amount buttons.
            if (!Enum.IsDefined(typeof(ChemMasterReagentAmount), message.Amount))
                return;

            switch (chemMaster.Comp.Mode)
            {
                case ChemMasterMode.Transfer:
                    TransferReagents(chemMaster, message.ReagentId, message.Amount.GetFixedPoint(), message.FromBuffer);
                    break;
                case ChemMasterMode.Discard:
                    DiscardReagents(chemMaster, message.ReagentId, message.Amount.GetFixedPoint(), message.FromBuffer);
                    break;
                default:
                    // Invalid mode.
                    return;
            }

            ClickSound(chemMaster);
        }

        private void OnSetDrawSourceMessage(Entity<ChemMasterComponent> chemMaster, ref ChemMasterOutputDrawSourceMessage message)
        {
            //Ensure draw source is valid, either from the internal buffer or the inserted beaker
            if (!Enum.IsDefined(message.DrawSource))
                return;

            chemMaster.Comp.DrawSource = message.DrawSource;
            UpdateUiState(chemMaster);
            ClickSound(chemMaster);
        }

        private void TransferReagents(Entity<ChemMasterComponent> chemMaster, ReagentId id, FixedPoint2 amount, bool fromBuffer)
        {
            var container = _itemSlotsSystem.GetItemOrNull(chemMaster.Owner, SharedChemMaster.InputSlotName);
            if (container is null ||
                !_solutionContainerSystem.TryGetFitsInDispenser(container.Value, out var containerSoln, out var containerSolution) ||
                !_solutionContainerSystem.TryGetSolution(chemMaster.Owner, SharedChemMaster.BufferSolutionName, out _, out var bufferSolution))
            {
                return;
            }

            if (fromBuffer) // Buffer to container
            {
                amount = FixedPoint2.Min(amount, containerSolution.AvailableVolume);
                amount = bufferSolution.RemoveReagent(id, amount, preserveOrder: true);
                _solutionContainerSystem.TryAddReagent(containerSoln.Value, id, amount, out var _);
            }
            else // Container to buffer
            {
                amount = FixedPoint2.Min(amount, containerSolution.GetReagentQuantity(id));
                _solutionContainerSystem.RemoveReagent(containerSoln.Value, id, amount);
                bufferSolution.AddReagent(id, amount);
            }

            UpdateUiState(chemMaster, updateLabel: true);
        }

        private void DiscardReagents(Entity<ChemMasterComponent> chemMaster, ReagentId id, FixedPoint2 amount, bool fromBuffer)
        {
            if (fromBuffer)
            {
                if (_solutionContainerSystem.TryGetSolution(chemMaster.Owner, SharedChemMaster.BufferSolutionName, out _, out var bufferSolution))
                    bufferSolution.RemoveReagent(id, amount, preserveOrder: true);
                else
                    return;
            }
            else
            {
                var container = _itemSlotsSystem.GetItemOrNull(chemMaster.Owner, SharedChemMaster.InputSlotName);
                if (container is not null &&
                    _solutionContainerSystem.TryGetFitsInDispenser(container.Value, out var containerSolution, out _))
                {
                    _solutionContainerSystem.RemoveReagent(containerSolution.Value, id, amount);
                }
                else
                    return;
            }

            UpdateUiState(chemMaster, updateLabel: fromBuffer);
        }

        private void OnCreatePillsMessage(Entity<ChemMasterComponent> chemMaster, ref ChemMasterCreatePillsMessage message)
        {
            var user = message.Actor;
            var maybeContainer = _itemSlotsSystem.GetItemOrNull(chemMaster.Owner, SharedChemMaster.OutputSlotName);
            if (maybeContainer is not { Valid: true } container
                || !TryComp(container, out StorageComponent? storage))
            {
                UpdateUiState(chemMaster, statusFeedback: "Insert a pill canister into the output slot.");
                return; // output can't fit pills
            }

            // Ensure the number is valid.
            if (message.Number == 0)
            {
                UpdateUiState(chemMaster, statusFeedback: "Invalid pill count.");
                return;
            }

            if (storage.Grid.GetArea() - _storageSystem.GetCumulativeItemAreas((container, storage)) < message.Number)
            {
                UpdateUiState(chemMaster, statusFeedback: "Output pill canister is full.");
                return;
            }

            // Ensure the amount is valid.
            if (message.Dosage == 0 || message.Dosage > chemMaster.Comp.PillDosageLimit)
            {
                UpdateUiState(chemMaster, statusFeedback: $"Pill dosage must be between 1u and {chemMaster.Comp.PillDosageLimit}u.");
                return;
            }

            // Ensure label length is within the character limit.
            if (message.Label.Length > SharedChemMaster.LabelMaxLength)
            {
                UpdateUiState(chemMaster, statusFeedback: "Label is too long.");
                return;
            }

            var needed = message.Dosage * message.Number;

            if (!WithdrawFromSource(chemMaster, needed, user, out var withdrawal, out var failReason))
            {
                UpdateUiState(chemMaster, statusFeedback: failReason);
                return;
            }
            _labelSystem.Label(container, message.Label);

            for (var i = 0; i < message.Number; i++)
            {
                var item = Spawn(PillPrototypeId, Transform(container).Coordinates);
                _storageSystem.Insert(container, item, out _, user: user, storage);
                _labelSystem.Label(item, message.Label);

                _solutionContainerSystem.EnsureSolution(item, SharedChemMaster.PillSolutionName, out var itemSolution);
                itemSolution.Comp.Solution.MaxVolume = message.Dosage;

                _solutionContainerSystem.TryAddSolution(itemSolution, withdrawal.SplitSolution(message.Dosage));

                var pill = EnsureComp<PillComponent>(item);
                pill.PillType = chemMaster.Comp.PillType;
                Dirty(item, pill);

                // Log pill creation by a user
                _adminLogger.Add(LogType.Action, LogImpact.Low, $"{ToPrettyString(user):user} printed {ToPrettyString(item):pill} {SharedSolutionContainerSystem.ToPrettyString(itemSolution.Comp.Solution)}");
            }

            UpdateUiState(chemMaster);
            ClickSound(chemMaster);
        }

        private void OnOutputToBottleMessage(Entity<ChemMasterComponent> chemMaster, ref ChemMasterOutputToBottleMessage message)
        {
            var user = message.Actor;
            var maybeContainer = _itemSlotsSystem.GetItemOrNull(chemMaster.Owner, SharedChemMaster.OutputSlotName);
            if (maybeContainer is not { Valid: true } container
                || !_solutionContainerSystem.TryGetSolution(container, SharedChemMaster.BottleSolutionName, out var soln, out var solution))
            {
                UpdateUiState(chemMaster, statusFeedback: "Insert a bottle into the output slot.");
                return; // output can't fit reagents
            }

            // Ensure the amount is valid.
            if (message.Dosage == 0)
            {
                UpdateUiState(chemMaster, statusFeedback: "Invalid bottle dosage.");
                return;
            }

            if (message.Dosage > solution.AvailableVolume)
            {
                UpdateUiState(chemMaster, statusFeedback: $"Bottle only has {solution.AvailableVolume}u space remaining.");
                return;
            }

            // Ensure label length is within the character limit.
            if (message.Label.Length > SharedChemMaster.LabelMaxLength)
            {
                UpdateUiState(chemMaster, statusFeedback: "Label is too long.");
                return;
            }

            if (!WithdrawFromSource(chemMaster, message.Dosage, user, out var withdrawal, out var failReason))
            {
                UpdateUiState(chemMaster, statusFeedback: failReason);
                return;
            }

            _labelSystem.Label(container, message.Label);
            _solutionContainerSystem.TryAddSolution(soln.Value, withdrawal);

            // Log bottle creation by a user
            _adminLogger.Add(LogType.Action, LogImpact.Low,
                $"{ToPrettyString(user):user} bottled {ToPrettyString(container):bottle} {SharedSolutionContainerSystem.ToPrettyString(solution)}");

            UpdateUiState(chemMaster);
            ClickSound(chemMaster);
        }

        private bool WithdrawFromSource(
            Entity<ChemMasterComponent> chemMaster,
            FixedPoint2 neededVolume,
            EntityUid? user,
            [NotNullWhen(returnValue: true)] out Solution? outputSolution,
            out string failReason)
        {
            outputSolution = null;
            failReason = "Insufficient reagents in selected draw source.";

            Solution? solution;
            Entity<SolutionComponent>? soln = null;

            switch (chemMaster.Comp.DrawSource)
            {
                case ChemMasterDrawSource.Internal:
                    if (!_solutionContainerSystem.TryGetSolution(chemMaster.Owner, SharedChemMaster.BufferSolutionName, out _, out solution))
                    {
                        failReason = "Buffer is empty.";
                        return false;
                    }

                    if (solution.Volume == 0)
                    {
                        failReason = "Buffer is empty.";
                        if (user is { } uid)
                            _popupSystem.PopupCursor(Loc.GetString("chem-master-window-buffer-empty-text"), uid);

                        return false;
                    }
                    if (neededVolume > solution.Volume)
                    {
                        failReason = $"Not enough reagents in buffer ({solution.Volume}u / {neededVolume}u).";
                        if (user is { } uid)
                            _popupSystem.PopupCursor(Loc.GetString("chem-master-window-buffer-low-text"), uid);

                        return false;
                    }

                    break;

                case ChemMasterDrawSource.External:
                    if (_itemSlotsSystem.GetItemOrNull(chemMaster.Owner, SharedChemMaster.InputSlotName) is not {} container)
                    {
                        failReason = "Insert a beaker into the input slot.";
                        if (user.HasValue)
                            _popupSystem.PopupCursor(Loc.GetString("chem-master-window-no-beaker-text"), user.Value);
                        return false;
                    }

                    if (!_solutionContainerSystem.TryGetFitsInDispenser(container, out soln, out solution))
                    {
                        failReason = "Input container does not hold reagents.";
                        return false;
                    }

                    if (solution.Volume == 0)
                    {
                        failReason = "Input beaker is empty.";
                        if (user is { } uid)
                            _popupSystem.PopupCursor(Loc.GetString("chem-master-window-beaker-empty-text"), uid);

                        return false;
                    }
                    if (neededVolume > solution.Volume)
                    {
                        failReason = $"Not enough reagents in input beaker ({solution.Volume}u / {neededVolume}u).";
                        if (user is { } uid)
                            _popupSystem.PopupCursor(Loc.GetString("chem-master-window-beaker-low-text"), uid);

                        return false;
                    }

                    break;

                default:
                    return false;
            }

            outputSolution = solution.SplitSolution(neededVolume);

            if (soln.HasValue)
                _solutionContainerSystem.UpdateChemicals(soln.Value);

            failReason = string.Empty;
            return true;
        }

        private void ClickSound(Entity<ChemMasterComponent> chemMaster)
        {
            var audioParams = chemMaster.Comp.ClickSound?.Params ?? AudioParams.Default;
            audioParams = audioParams.AddVolume(-2f);
            _audioSystem.PlayPvs(chemMaster.Comp.ClickSound, chemMaster, audioParams);
        }

        private ContainerInfo? BuildInputContainerInfo(EntityUid? container)
        {
            if (container is not { Valid: true })
                return null;

            if (!TryComp(container, out FitsInDispenserComponent? fits)
                || !_solutionContainerSystem.TryGetSolution(container.Value, fits.Solution, out _, out var solution))
            {
                return null;
            }

            return BuildContainerInfo(Name(container.Value), solution);
        }

        private ContainerInfo? BuildOutputContainerInfo(EntityUid? container)
        {
            if (container is not { Valid: true })
                return null;

            var name = Name(container.Value);
            if (_solutionContainerSystem.TryGetSolution(
                    container.Value, SharedChemMaster.BottleSolutionName, out _, out var solution))
            {
                return BuildContainerInfo(name, solution);
            }

            if (_solutionContainerSystem.TryGetSolution(
                    container.Value, SyringeSolutionName, out _, out var syringeSolution))
            {
                return BuildContainerInfo(name, syringeSolution);
            }

            if (!TryComp(container, out StorageComponent? storage))
                return null;

            var pills = storage.Container.ContainedEntities.Select((Func<EntityUid, (string, FixedPoint2 quantity)>) (pill =>
            {
                _solutionContainerSystem.TryGetSolution(pill, SharedChemMaster.PillSolutionName, out _, out var pillSol);
                var quantity = pillSol?.Volume ?? FixedPoint2.Zero;
                return (Name(pill), quantity);
            })).ToList();

            return new ContainerInfo(name, _storageSystem.GetCumulativeItemAreas((container.Value, storage)), storage.Grid.GetArea())
            {
                Entities = pills
            };
        }

        private static ContainerInfo BuildContainerInfo(string name, Solution solution)
        {
            return new ContainerInfo(name, solution.Volume, solution.MaxVolume)
            {
                Reagents = solution.Contents
            };
        }

        private void OnChemMasterDeviceLinkSignal(Entity<ChemMasterComponent> ent, ref SignalReceivedEvent<ComputerDeviceLinkPayload> args)
        {
            if (args.Port != PortChemMasterCommandSink && args.Port != PortMachineCommandReceiver)
                return;

            var cmd = args.Data.Command?.Trim().ToLowerInvariant() ?? string.Empty;
            if (cmd is "status" or "status_request")
                EmitChemMasterStatus(ent);
        }

        private void OnChemMasterComputerPacket(Entity<ChemMasterComponent> ent, ref SignalReceivedEvent<ComputerPacket> args)
        {
            if (args.Port != PortChemMasterCommandSink && args.Port != PortMachineCommandReceiver)
                return;

            var packet = args.Data;
            var cmd = packet.PacketType.ToLowerInvariant();
            if (cmd is "status" or "status_request")
            {
                EmitChemMasterStatus(ent);
                return;
            }

            var actorUid = packet.GetReference("ActorUid") ?? EntityUid.Invalid;

            switch (cmd)
            {
                case "set_mode":
                {
                    var modeInt = packet.GetInt("Mode", (int) ent.Comp.Mode);
                    if (Enum.IsDefined((ChemMasterMode) modeInt))
                    {
                        ent.Comp.Mode = (ChemMasterMode) modeInt;
                        ClickSound(ent);
                        UpdateUiState(ent);
                    }
                    return;
                }
                case "cycle_sort":
                {
                    ent.Comp.SortingType++;
                    if (ent.Comp.SortingType > ChemMasterSortingType.Latest)
                        ent.Comp.SortingType = ChemMasterSortingType.None;
                    ClickSound(ent);
                    UpdateUiState(ent);
                    return;
                }
                case "set_pill_type":
                {
                    var pillType = (uint) Math.Max(0, packet.GetInt("PillType", (int) ent.Comp.PillType));
                    if (pillType <= SharedChemMaster.PillTypes - 1)
                    {
                        ent.Comp.PillType = pillType;
                        ClickSound(ent);
                        UpdateUiState(ent);
                    }
                    return;
                }
                case "set_draw_source":
                {
                    var srcInt = packet.GetInt("DrawSource", (int) ent.Comp.DrawSource);
                    if (Enum.IsDefined((ChemMasterDrawSource) srcInt))
                    {
                        ent.Comp.DrawSource = (ChemMasterDrawSource) srcInt;
                        ClickSound(ent);
                        UpdateUiState(ent);
                    }
                    return;
                }
                case "reagent_action":
                {
                    var reagentId = packet.GetString("ReagentId", string.Empty);
                    var amountInt = packet.GetInt("Amount", 0);
                    var fromBuffer = packet.GetBool("FromBuffer", false);
                    if (string.IsNullOrEmpty(reagentId) || !Enum.IsDefined((ChemMasterReagentAmount) amountInt))
                        return;

                    var amount = ((ChemMasterReagentAmount) amountInt).GetFixedPoint();
                    var rid = new ReagentId(reagentId, null);
                    if (ent.Comp.Mode == ChemMasterMode.Transfer)
                        TransferReagents(ent, rid, amount, fromBuffer);
                    else if (ent.Comp.Mode == ChemMasterMode.Discard)
                        DiscardReagents(ent, rid, amount, fromBuffer);

                    ClickSound(ent);
                    return;
                }
                case "eject_input":
                {
                    if (_itemSlotsSystem.TryGetSlot(ent.Owner, SharedChemMaster.InputSlotName, out var slot) && slot.Item != null)
                    {
                        if (Exists(actorUid))
                            _itemSlotsSystem.TryEjectToHands(ent.Owner, slot, actorUid);
                        else
                            _itemSlotsSystem.TryEject(ent.Owner, slot, null, out _);
                        UpdateUiState(ent);
                    }
                    return;
                }
                case "eject_output":
                {
                    if (_itemSlotsSystem.TryGetSlot(ent.Owner, SharedChemMaster.OutputSlotName, out var slot) && slot.Item != null)
                    {
                        if (Exists(actorUid))
                            _itemSlotsSystem.TryEjectToHands(ent.Owner, slot, actorUid);
                        else
                            _itemSlotsSystem.TryEject(ent.Owner, slot, null, out _);
                        UpdateUiState(ent);
                    }
                    return;
                }
                case "create_pills":
                {
                    var dosage = (uint) Math.Clamp(packet.GetInt("Dosage", 10), 1, (int) ent.Comp.PillDosageLimit);
                    var count = (uint) Math.Max(1, packet.GetInt("Count", 1));
                    var label = packet.GetString("Label", string.Empty) ?? string.Empty;
                    if (label.Length > SharedChemMaster.LabelMaxLength)
                        label = label[..(int) SharedChemMaster.LabelMaxLength];

                    var msg = new ChemMasterCreatePillsMessage(dosage, count, label)
                    {
                        Actor = Exists(actorUid) ? actorUid : ent.Owner
                    };
                    OnCreatePillsMessage(ent, ref msg);
                    return;
                }
                case "output_bottle":
                {
                    var dosage = (uint) Math.Max(1, packet.GetInt("Dosage", 30));
                    var label = packet.GetString("Label", string.Empty) ?? string.Empty;
                    if (label.Length > SharedChemMaster.LabelMaxLength)
                        label = label[..(int) SharedChemMaster.LabelMaxLength];

                    var msg = new ChemMasterOutputToBottleMessage(dosage, label)
                    {
                        Actor = Exists(actorUid) ? actorUid : ent.Owner
                    };
                    OnOutputToBottleMessage(ent, ref msg);
                    return;
                }
                case "output_syringe":
                {
                    var dosage = (uint) Math.Max(1, packet.GetInt("Dosage", 15));
                    var label = packet.GetString("Label", string.Empty) ?? string.Empty;
                    if (label.Length > SharedChemMaster.LabelMaxLength)
                        label = label[..(int) SharedChemMaster.LabelMaxLength];

                    var feedback = HandleOutputToSyringe(ent, dosage, label, Exists(actorUid) ? actorUid : ent.Owner);
                    ClickSound(ent);
                    UpdateUiState(ent, statusFeedback: feedback);
                    return;
                }
                case "mix_combine":
                {
                    var feedback = HandleMixCombinePacket(ent, packet, Exists(actorUid) ? actorUid : ent.Owner);
                    ClickSound(ent);
                    UpdateUiState(ent, statusFeedback: feedback);
                    return;
                }
            }
        }

        private string HandleOutputToSyringe(Entity<ChemMasterComponent> chemMaster, uint dosage, string label, EntityUid user)
        {
            var maybeContainer = _itemSlotsSystem.GetItemOrNull(chemMaster.Owner, SharedChemMaster.OutputSlotName);
            if (maybeContainer is not { Valid: true } container ||
                !_solutionContainerSystem.TryGetSolution(container, SyringeSolutionName, out var soln, out var solution))
            {
                return "Insert a syringe into the output slot.";
            }

            if (dosage == 0 || dosage > solution.AvailableVolume)
                return $"Syringe only has {solution.AvailableVolume}u space remaining.";

            if (!WithdrawFromSource(chemMaster, dosage, user, out var withdrawal, out var failReason))
                return failReason;

            _labelSystem.Label(container, label);
            _solutionContainerSystem.TryAddSolution(soln.Value, withdrawal);
            _adminLogger.Add(LogType.Action, LogImpact.Low,
                $"{ToPrettyString(user):user} filled {ToPrettyString(container):syringe} {SharedSolutionContainerSystem.ToPrettyString(solution)}");
            return $"Filled syringe with {dosage}u.";
        }

        private string HandleMixCombinePacket(Entity<ChemMasterComponent> chemMaster, ComputerPacket packet, EntityUid user)
        {
            var ingredientsRaw = packet.GetString("IngredientsRaw", string.Empty);
            if (string.IsNullOrWhiteSpace(ingredientsRaw))
                return "No ingredients specified.";

            var ingredients = new List<(ReagentId Reagent, FixedPoint2 Amount)>();
            foreach (var part in ingredientsRaw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2)
                    continue;
                var rid = kv[0].Trim();
                if (string.IsNullOrEmpty(rid))
                    continue;
                if (!float.TryParse(kv[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var amtFloat) || amtFloat <= 0f)
                    continue;
                ingredients.Add((new ReagentId(rid, null), FixedPoint2.New(amtFloat)));
            }

            if (ingredients.Count == 0)
                return "No valid ingredients specified.";

            var outputForm = packet.GetString("OutputForm", "Pill");
            var sourceMode = packet.GetString("SourceMode", "AllAvailable");
            var useAllAvailable = packet.GetBool("UseAllAvailable", true);
            var requestedBatches = Math.Max(1, packet.GetInt("BatchCount", 1));
            var pillType = (uint) Math.Clamp(packet.GetInt("PillType", (int) chemMaster.Comp.PillType), 0, (int) (SharedChemMaster.PillTypes - 1));
            var label = packet.GetString("Label", string.Empty) ?? string.Empty;
            if (label.Length > SharedChemMaster.LabelMaxLength)
                label = label[..(int) SharedChemMaster.LabelMaxLength];

            var maybeOutput = _itemSlotsSystem.GetItemOrNull(chemMaster.Owner, SharedChemMaster.OutputSlotName);
            if (maybeOutput is not { Valid: true } outputUid)
                return "Insert a pill canister, bottle, or syringe into the output slot.";

            var batchVolume = FixedPoint2.Zero;
            foreach (var (_, amt) in ingredients)
                batchVolume += amt;

            if (batchVolume <= FixedPoint2.Zero)
                return "Batch volume must be greater than zero.";

            // Validate output container matches output form
            int maxOutputBatches;
            Entity<SolutionComponent>? bottleOrSyringeSoln = null;
            StorageComponent? canisterStorage = null;

            if (string.Equals(outputForm, "Pill", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryComp(outputUid, out canisterStorage))
                    return "Insert a pill canister in the output slot for Pill form.";
                if (batchVolume > chemMaster.Comp.PillDosageLimit)
                    return $"Total batch volume ({batchVolume}u) exceeds pill dosage limit ({chemMaster.Comp.PillDosageLimit}u).";

                var freeArea = canisterStorage.Grid.GetArea() - _storageSystem.GetCumulativeItemAreas((outputUid, canisterStorage));
                maxOutputBatches = Math.Max(0, freeArea);
                if (maxOutputBatches <= 0)
                    return "Pill canister is full.";
            }
            else if (string.Equals(outputForm, "Bottle", StringComparison.OrdinalIgnoreCase))
            {
                if (!_solutionContainerSystem.TryGetSolution(outputUid, SharedChemMaster.BottleSolutionName, out bottleOrSyringeSoln, out var bSol))
                    return "Insert a bottle in the output slot for Bottle form.";
                maxOutputBatches = (int) Math.Floor((bSol.AvailableVolume / batchVolume).Float());
                if (maxOutputBatches <= 0)
                    return "Output bottle does not have enough space for one batch.";
            }
            else if (string.Equals(outputForm, "Syringe", StringComparison.OrdinalIgnoreCase))
            {
                if (!_solutionContainerSystem.TryGetSolution(outputUid, SyringeSolutionName, out bottleOrSyringeSoln, out var sSol))
                    return "Insert a syringe in the output slot for Syringe form.";
                maxOutputBatches = (int) Math.Floor((sSol.AvailableVolume / batchVolume).Float());
                if (maxOutputBatches <= 0)
                    return "Output syringe does not have enough space for one batch.";
            }
            else
            {
                return $"Unknown output form: {outputForm}";
            }

            // Resolve available sources
            Solution? bufferSol = null;
            Entity<SolutionComponent>? inputSoln = null;
            Solution? inputSol = null;

            var useBuffer = sourceMode is "Buffer" or "AllAvailable";
            var useInput = sourceMode is "InputBeaker" or "AllAvailable";

            if (useBuffer)
                _solutionContainerSystem.TryGetSolution(chemMaster.Owner, SharedChemMaster.BufferSolutionName, out _, out bufferSol);
            if (useInput && _itemSlotsSystem.GetItemOrNull(chemMaster.Owner, SharedChemMaster.InputSlotName) is { Valid: true } inputUid)
                _solutionContainerSystem.TryGetFitsInDispenser(inputUid, out inputSoln, out inputSol);

            // Calculate how many batches can be made from available chems
            var maxChemsBatches = int.MaxValue;
            foreach (var (reagent, needed) in ingredients)
            {
                var avail = FixedPoint2.Zero;
                if (bufferSol != null)
                    avail += bufferSol.GetReagentQuantity(reagent);
                if (inputSol != null)
                    avail += inputSol.GetReagentQuantity(reagent);

                if (avail < needed)
                    return $"Not enough {reagent.Prototype}: need {needed}u, have {avail}u.";

                var possible = (int) Math.Floor((avail / needed).Float());
                maxChemsBatches = Math.Min(maxChemsBatches, possible);
            }

            var targetBatches = useAllAvailable
                ? Math.Min(maxChemsBatches, maxOutputBatches)
                : Math.Min(requestedBatches, Math.Min(maxChemsBatches, maxOutputBatches));

            if (targetBatches <= 0)
                return "Unable to produce any batches with available chems and container space.";

            if (!useAllAvailable && requestedBatches > maxChemsBatches)
                return $"Not enough reagents for {requestedBatches} batches (max {maxChemsBatches}).";

            if (string.Equals(outputForm, "Pill", StringComparison.OrdinalIgnoreCase) && canisterStorage != null)
            {
                chemMaster.Comp.PillType = pillType;
                _labelSystem.Label(outputUid, label);
                for (var i = 0; i < targetBatches; i++)
                {
                    var pillItem = Spawn(PillPrototypeId, Transform(outputUid).Coordinates);
                    _storageSystem.Insert(outputUid, pillItem, out _, user: user, canisterStorage);
                    _labelSystem.Label(pillItem, label);
                    _solutionContainerSystem.EnsureSolution(pillItem, SharedChemMaster.PillSolutionName, out var pillSoln);
                    pillSoln.Comp.Solution.MaxVolume = batchVolume;

                    var batchSol = new Solution();
                    foreach (var (reagent, needed) in ingredients)
                        WithdrawSingleReagent(reagent, needed, bufferSol, inputSol, batchSol);

                    _solutionContainerSystem.TryAddSolution(pillSoln, batchSol);
                    var pill = EnsureComp<PillComponent>(pillItem);
                    pill.PillType = pillType;
                    Dirty(pillItem, pill);
                }

                if (inputSoln.HasValue)
                    _solutionContainerSystem.UpdateChemicals(inputSoln.Value);
                return $"Combined {targetBatches} pill(s) into {Name(outputUid)}.";
            }

            if (bottleOrSyringeSoln.HasValue)
            {
                var combined = new Solution();
                foreach (var (reagent, needed) in ingredients)
                    WithdrawSingleReagent(reagent, needed * targetBatches, bufferSol, inputSol, combined);

                _labelSystem.Label(outputUid, label);
                _solutionContainerSystem.TryAddSolution(bottleOrSyringeSoln.Value, combined);
                if (inputSoln.HasValue)
                    _solutionContainerSystem.UpdateChemicals(inputSoln.Value);
                return $"Combined {targetBatches} batch(es) ({combined.Volume}u) into {Name(outputUid)}.";
            }

            return "Mix failed.";
        }

        private static void WithdrawSingleReagent(
            ReagentId reagent,
            FixedPoint2 amount,
            Solution? bufferSol,
            Solution? inputSol,
            Solution target)
        {
            var remaining = amount;
            if (bufferSol != null && remaining > FixedPoint2.Zero)
            {
                var inBuf = bufferSol.GetReagentQuantity(reagent);
                if (inBuf > FixedPoint2.Zero)
                {
                    var take = FixedPoint2.Min(remaining, inBuf);
                    var removed = bufferSol.RemoveReagent(reagent, take, preserveOrder: true);
                    target.AddReagent(reagent, removed);
                    remaining -= removed;
                }
            }

            if (inputSol != null && remaining > FixedPoint2.Zero)
            {
                var inBeaker = inputSol.GetReagentQuantity(reagent);
                if (inBeaker > FixedPoint2.Zero)
                {
                    var take = FixedPoint2.Min(remaining, inBeaker);
                    var removed = inputSol.RemoveReagent(reagent, take, preserveOrder: true);
                    target.AddReagent(reagent, removed);
                }
            }
        }

        private void EmitChemMasterStatus(
            Entity<ChemMasterComponent> ent,
            Solution? bufferSolution = null,
            ContainerInfo? inputInfo = null,
            EntityUid? outputContainer = null,
            ContainerInfo? outputInfo = null,
            string? statusFeedback = null)
        {
            if (!TryComp<DeviceLinkSourceComponent>(ent.Owner, out var srcComp))
                return;

            if (bufferSolution == null &&
                !_solutionContainerSystem.TryGetSolution(ent.Owner, SharedChemMaster.BufferSolutionName, out _, out bufferSolution))
                return;

            inputInfo ??= BuildInputContainerInfo(_itemSlotsSystem.GetItemOrNull(ent.Owner, SharedChemMaster.InputSlotName));
            outputContainer ??= _itemSlotsSystem.GetItemOrNull(ent.Owner, SharedChemMaster.OutputSlotName);
            outputInfo ??= BuildOutputContainerInfo(outputContainer);

            var pkt = ChemMasterStatusPacket.Create();
            pkt.Set("Mode", (int) ent.Comp.Mode);
            pkt.Set("SortingType", (int) ent.Comp.SortingType);
            pkt.Set("DrawSource", (int) ent.Comp.DrawSource);
            pkt.Set("PillType", (int) ent.Comp.PillType);
            pkt.Set("PillDosageLimit", (int) ent.Comp.PillDosageLimit);
            if (!string.IsNullOrWhiteSpace(statusFeedback))
                pkt.Set("StatusFeedback", statusFeedback);

            pkt.Set("BufferVolume", bufferSolution.Volume.Float().ToString("0.##", CultureInfo.InvariantCulture));
            pkt.Set("BufferReagentsRaw", string.Join(";", bufferSolution.Contents.Select(r =>
                $"{r.Reagent.Prototype}={r.Quantity.Float().ToString("0.##", CultureInfo.InvariantCulture)}")));

            if (inputInfo != null)
            {
                pkt.Set("InputContainerName", inputInfo.DisplayName);
                pkt.Set("InputVolume", inputInfo.CurrentVolume.Float().ToString("0.##", CultureInfo.InvariantCulture));
                pkt.Set("InputMaxVolume", inputInfo.MaxVolume.Float().ToString("0.##", CultureInfo.InvariantCulture));
                pkt.Set("InputReagentsRaw", inputInfo.Reagents == null
                    ? string.Empty
                    : string.Join(";", inputInfo.Reagents.Select(r =>
                        $"{r.Reagent.Prototype}={r.Quantity.Float().ToString("0.##", CultureInfo.InvariantCulture)}")));
            }
            else
            {
                pkt.Set("InputContainerName", string.Empty);
                pkt.Set("InputVolume", "0");
                pkt.Set("InputMaxVolume", "0");
                pkt.Set("InputReagentsRaw", string.Empty);
            }

            if (outputInfo != null && outputContainer is { Valid: true } outUid)
            {
                var isSyringe = _solutionContainerSystem.TryGetSolution(outUid, SyringeSolutionName, out _, out _);
                pkt.Set("OutputContainerName", outputInfo.DisplayName);
                pkt.Set("OutputVolume", outputInfo.CurrentVolume.Float().ToString("0.##", CultureInfo.InvariantCulture));
                pkt.Set("OutputMaxVolume", outputInfo.MaxVolume.Float().ToString("0.##", CultureInfo.InvariantCulture));
                pkt.Set("OutputHoldsReagents", outputInfo.Reagents != null);
                pkt.Set("OutputHoldsEntities", outputInfo.Entities != null);
                pkt.Set("OutputIsSyringe", isSyringe);
                pkt.Set("OutputReagentsRaw", outputInfo.Reagents == null
                    ? string.Empty
                    : string.Join(";", outputInfo.Reagents.Select(r =>
                        $"{r.Reagent.Prototype}={r.Quantity.Float().ToString("0.##", CultureInfo.InvariantCulture)}")));
                pkt.Set("OutputEntitiesRaw", outputInfo.Entities == null
                    ? string.Empty
                    : string.Join(";", outputInfo.Entities.Select(e =>
                        $"{e.Id.Replace("|", " ").Replace(";", " ")}|{e.Quantity.Float().ToString("0.##", CultureInfo.InvariantCulture)}")));
            }
            else
            {
                pkt.Set("OutputContainerName", string.Empty);
                pkt.Set("OutputVolume", "0");
                pkt.Set("OutputMaxVolume", "0");
                pkt.Set("OutputHoldsReagents", false);
                pkt.Set("OutputHoldsEntities", false);
                pkt.Set("OutputIsSyringe", false);
                pkt.Set("OutputReagentsRaw", string.Empty);
                pkt.Set("OutputEntitiesRaw", string.Empty);
            }

            if (_deviceLink.GetLinkedSinks((ent.Owner, srcComp), PortChemMasterStatusSource).Any())
                _deviceLink.InvokePort((ent.Owner, srcComp), PortChemMasterStatusSource, ref pkt);
            else
                _deviceLink.InvokePort((ent.Owner, srcComp), PortMachineStatusSender, ref pkt);
        }
    }
}
