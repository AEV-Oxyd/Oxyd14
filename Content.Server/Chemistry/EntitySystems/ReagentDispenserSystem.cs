using System.Globalization;
using System.Linq;
using Content.Server.Chemistry.Components;
using Content.Server.Hands.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.Labels.Components;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using JetBrains.Annotations;
using Robust.Server.Audio;
using Robust.Server.GameObjects;
using Robust.Shared.Audio;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;

namespace Content.Server.Chemistry.EntitySystems
{
    /// <summary>
    /// Contains all the server-side logic for reagent dispensers.
    /// <seealso cref="ReagentDispenserComponent"/>
    /// </summary>
    [UsedImplicitly]
    public sealed partial class ReagentDispenserSystem : EntitySystem
    {
        [Dependency] private AudioSystem _audioSystem = default!;
        [Dependency] private SharedSolutionContainerSystem _solutionContainerSystem = default!;
        [Dependency] private SolutionTransferSystem _solutionTransferSystem = default!;
        [Dependency] private ItemSlotsSystem _itemSlotsSystem = default!;
        [Dependency] private UserInterfaceSystem _userInterfaceSystem = default!;
        [Dependency] private OpenableSystem _openable = default!;
        [Dependency] private HandsSystem _handsSystem = default!;
        [Dependency] private DeviceLinkSystem _deviceLink = default!;

        private static readonly ProtoId<SourcePortPrototype> PortChemDispenserStatusSource = "ChemDispenserStatusSource";
        private static readonly ProtoId<SourcePortPrototype> PortMachineStatusSender = "MachineStatusSender";
        private static readonly ProtoId<SinkPortPrototype> PortChemDispenserCommandSink = "ChemDispenserCommandSink";
        private static readonly ProtoId<SinkPortPrototype> PortMachineCommandReceiver = "MachineCommandReceiver";

        public override void Initialize()
        {
            base.Initialize();

            SubscribeLocalEvent<ReagentDispenserComponent, ComponentStartup>(SubscribeUpdateUiState);
            SubscribeLocalEvent<ReagentDispenserComponent, SolutionChangedEvent>(SubscribeUpdateUiState);
            SubscribeLocalEvent<ReagentDispenserComponent, EntInsertedIntoContainerMessage>(SubscribeUpdateUiState, after: [typeof(SharedStorageSystem)]);
            SubscribeLocalEvent<ReagentDispenserComponent, EntRemovedFromContainerMessage>(SubscribeUpdateUiState, after: [typeof(SharedStorageSystem)]);
            SubscribeLocalEvent<ReagentDispenserComponent, BoundUIOpenedEvent>(SubscribeUpdateUiState);

            SubscribeLocalEvent<ReagentDispenserComponent, ReagentDispenserSetDispenseAmountMessage>(OnSetDispenseAmountMessage);
            SubscribeLocalEvent<ReagentDispenserComponent, ReagentDispenserDispenseReagentMessage>(OnDispenseReagentMessage);
            SubscribeLocalEvent<ReagentDispenserComponent, ReagentDispenserEjectContainerMessage>(OnEjectReagentMessage);
            SubscribeLocalEvent<ReagentDispenserComponent, ReagentDispenserClearContainerSolutionMessage>(OnClearContainerSolutionMessage);
            SubscribeLocalEvent<ReagentDispenserComponent, SignalReceivedEvent<ComputerPacket>>(OnDispenserComputerPacket);
            SubscribeLocalEvent<ReagentDispenserComponent, SignalReceivedEvent<ComputerDeviceLinkPayload>>(OnDispenserDeviceLinkSignal);

            SubscribeLocalEvent<ReagentDispenserComponent, MapInitEvent>(OnMapInit, before: new[] { typeof(ItemSlotsSystem) });
        }

        private void SubscribeUpdateUiState<T>(Entity<ReagentDispenserComponent> ent, ref T ev)
        {
            UpdateUiState(ent);
        }

        private void UpdateUiState(Entity<ReagentDispenserComponent> reagentDispenser, string? statusFeedback = null)
        {
            var outputContainer = _itemSlotsSystem.GetItemOrNull(reagentDispenser.Owner, SharedReagentDispenser.OutputSlotName);
            var outputContainerInfo = BuildOutputContainerInfo(outputContainer);

            var inventory = GetInventory(reagentDispenser);

            var state = new ReagentDispenserBoundUserInterfaceState(outputContainerInfo, GetNetEntity(outputContainer), inventory, reagentDispenser.Comp.DispenseAmount);
            _userInterfaceSystem.SetUiState(reagentDispenser.Owner, ReagentDispenserUiKey.Key, state);

            EmitDispenserStatus(reagentDispenser, outputContainerInfo, statusFeedback);
        }

        private void OnDispenserDeviceLinkSignal(Entity<ReagentDispenserComponent> ent, ref SignalReceivedEvent<ComputerDeviceLinkPayload> args)
        {
            if (args.Port != PortChemDispenserCommandSink && args.Port != PortMachineCommandReceiver)
                return;

            var cmd = args.Data.Command?.Trim().ToLowerInvariant() ?? string.Empty;
            if (cmd is "status" or "status_request")
                EmitDispenserStatus(ent);
        }

        private void OnDispenserComputerPacket(Entity<ReagentDispenserComponent> ent, ref SignalReceivedEvent<ComputerPacket> args)
        {
            if (args.Port != PortChemDispenserCommandSink && args.Port != PortMachineCommandReceiver)
                return;

            var packet = args.Data;
            var cmd = packet.PacketType.ToLowerInvariant();
            if (cmd is "status" or "status_request")
            {
                EmitDispenserStatus(ent);
                return;
            }

            if (cmd == "set_amount")
            {
                var amt = packet.GetInt("Amount", (int) ent.Comp.DispenseAmount);
                if (Enum.IsDefined((ReagentDispenserDispenseAmount) amt))
                {
                    ent.Comp.DispenseAmount = (ReagentDispenserDispenseAmount) amt;
                    ClickSound(ent);
                    UpdateUiState(ent);
                }
                return;
            }

            if (cmd == "dispense")
            {
                if (!TryComp<StorageComponent>(ent.Owner, out var storage))
                    return;

                var locKey = packet.GetString("Location", string.Empty) ?? string.Empty;
                var storedContainer = FindStoredByLocationKey(storage, locKey);
                if (storedContainer == EntityUid.Invalid)
                    return;

                var outputContainer = _itemSlotsSystem.GetItemOrNull(ent.Owner, SharedReagentDispenser.OutputSlotName);
                if (outputContainer is not { Valid: true } || !_solutionContainerSystem.TryGetFitsInDispenser(outputContainer.Value, out _, out _))
                {
                    UpdateUiState(ent, "Insert a beaker or container first.");
                    return;
                }

                if (_solutionContainerSystem.TryGetDrainableSolution(storedContainer, out var src, out _) &&
                    _solutionContainerSystem.TryGetRefillableSolution(outputContainer.Value, out var dst, out _))
                {
                    _openable.SetOpen(storedContainer, true);
                    _solutionTransferSystem.Transfer(new SolutionTransferData(
                        ent,
                        storedContainer,
                        src.Value,
                        outputContainer.Value,
                        dst.Value,
                        (int) ent.Comp.DispenseAmount));
                }

                ClickSound(ent);
                UpdateUiState(ent);
                return;
            }

            if (cmd == "eject_jug")
            {
                if (!TryComp<StorageComponent>(ent.Owner, out var storage))
                    return;

                var locKey = packet.GetString("Location", string.Empty) ?? string.Empty;
                var storedContainer = FindStoredByLocationKey(storage, locKey);
                if (storedContainer == EntityUid.Invalid)
                    return;

                if (packet.GetReference("ActorUid") is { Valid: true } actorUid && Exists(actorUid))
                    _handsSystem.TryPickupAnyHand(actorUid, storedContainer);
                else if (TryComp<ContainerManagerComponent>(ent.Owner, out _))
                    _itemSlotsSystem.TryEject(ent.Owner, SharedReagentDispenser.OutputSlotName, null, out _);

                UpdateUiState(ent);
                return;
            }

            if (cmd == "eject_beaker")
            {
                if (!_itemSlotsSystem.TryGetSlot(ent.Owner, SharedReagentDispenser.OutputSlotName, out var slot) || slot.Item == null)
                    return;

                if (packet.GetReference("ActorUid") is { Valid: true } actorUid && Exists(actorUid))
                    _itemSlotsSystem.TryEjectToHands(ent.Owner, slot, actorUid);
                else
                    _itemSlotsSystem.TryEject(ent.Owner, slot, null, out _);

                UpdateUiState(ent);
                return;
            }

            if (cmd == "clear_beaker")
            {
                var outputContainer = _itemSlotsSystem.GetItemOrNull(ent.Owner, SharedReagentDispenser.OutputSlotName);
                if (outputContainer is not { Valid: true } || !_solutionContainerSystem.TryGetFitsInDispenser(outputContainer.Value, out var solution, out _))
                    return;

                _solutionContainerSystem.RemoveAllSolution(solution.Value);
                ClickSound(ent);
                UpdateUiState(ent, "Cleared output container.");
                return;
            }

            if (cmd == "dispense_recipe")
            {
                var feedback = HandleDispenseRecipePacket(ent, packet);
                ClickSound(ent);
                UpdateUiState(ent, feedback);
            }
        }

        private string HandleDispenseRecipePacket(Entity<ReagentDispenserComponent> ent, ComputerPacket packet)
        {
            if (!TryComp<StorageComponent>(ent.Owner, out var storage))
                return "No internal jug storage.";

            var outputContainer = _itemSlotsSystem.GetItemOrNull(ent.Owner, SharedReagentDispenser.OutputSlotName);
            if (outputContainer is not { Valid: true } ||
                !_solutionContainerSystem.TryGetRefillableSolution(outputContainer.Value, out var dst, out var dstSol))
            {
                return "Insert a beaker or container first.";
            }

            var stepsRaw = packet.GetString("StepsRaw", string.Empty);
            if (string.IsNullOrWhiteSpace(stepsRaw))
                return "Recipe has no reagent steps.";

            var recipeName = packet.GetString("RecipeName", "Recipe");
            var missing = new List<string>();
            var dispensedCount = 0;

            foreach (var entry in stepsRaw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split('|');
                if (parts.Length < 3)
                    continue;

                var reagentId = parts[0].Trim();
                var label = parts[1].Trim();
                if (!int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
                    continue;

                var remaining = amount;
                foreach (var (storedContainer, _) in storage.StoredItems)
                {
                    if (remaining <= 0)
                        break;

                    if (!_solutionContainerSystem.TryGetDrainableSolution(storedContainer, out var src, out var srcSol) ||
                        srcSol.Volume <= 0)
                    {
                        continue;
                    }

                    var itemLabel = TryComp<LabelComponent>(storedContainer, out var lbl) && !string.IsNullOrEmpty(lbl.CurrentLabel)
                        ? lbl.CurrentLabel
                        : Name(storedContainer);
                    var primaryReagent = srcSol.Contents.Count > 0 ? (string) srcSol.Contents[0].Reagent.Prototype : string.Empty;

                    var matchesReagent = !string.IsNullOrEmpty(reagentId) &&
                                         string.Equals(primaryReagent, reagentId, StringComparison.OrdinalIgnoreCase);
                    var matchesLabel = !string.IsNullOrEmpty(label) &&
                                       string.Equals(itemLabel, label, StringComparison.OrdinalIgnoreCase);

                    if (!matchesReagent && !matchesLabel)
                        continue;

                    _openable.SetOpen(storedContainer, true);
                    var transferAmt = Math.Min(remaining, (int) Math.Ceiling(srcSol.Volume.Float()));
                    var transferred = _solutionTransferSystem.Transfer(new SolutionTransferData(
                        ent,
                        storedContainer,
                        src.Value,
                        outputContainer.Value,
                        dst.Value,
                        transferAmt));
                    var transferredInt = (int) Math.Round(transferred.Float());
                    remaining -= Math.Max(0, transferredInt);
                    if (transferred > 0)
                        dispensedCount++;
                }

                if (remaining > 0)
                {
                    var display = string.IsNullOrEmpty(label) ? reagentId : label;
                    missing.Add($"{display} ({remaining}u short)");
                }
            }

            if (missing.Count > 0)
                return $"{recipeName}: missing/short {string.Join(", ", missing)}";

            return dispensedCount > 0
                ? $"Dispensed recipe: {recipeName}"
                : $"Nothing dispensed for {recipeName} (check container space).";
        }

        private static string FormatLocationKey(ItemStorageLocation loc)
            => $"{loc.Position.X},{loc.Position.Y},{loc.Rotation}";

        private static EntityUid FindStoredByLocationKey(StorageComponent storage, string locKey)
        {
            foreach (var (uid, loc) in storage.StoredItems)
            {
                if (FormatLocationKey(loc) == locKey)
                    return uid;
            }

            return EntityUid.Invalid;
        }

        private void EmitDispenserStatus(
            Entity<ReagentDispenserComponent> ent,
            ContainerInfo? outputContainerInfo = null,
            string? statusFeedback = null)
        {
            if (!TryComp<DeviceLinkSourceComponent>(ent.Owner, out var srcComp))
                return;

            var outputContainer = _itemSlotsSystem.GetItemOrNull(ent.Owner, SharedReagentDispenser.OutputSlotName);
            outputContainerInfo ??= BuildOutputContainerInfo(outputContainer);

            var pkt = ChemDispenserStatusPacket.Create();
            pkt.Set("DispenseAmount", (int) ent.Comp.DispenseAmount);
            if (!string.IsNullOrWhiteSpace(statusFeedback))
                pkt.Set("StatusFeedback", statusFeedback);

            if (outputContainerInfo != null)
            {
                pkt.Set("OutputContainerName", outputContainerInfo.DisplayName);
                pkt.Set("OutputVolume", outputContainerInfo.CurrentVolume.Float().ToString("0.##", CultureInfo.InvariantCulture));
                pkt.Set("OutputMaxVolume", outputContainerInfo.MaxVolume.Float().ToString("0.##", CultureInfo.InvariantCulture));
                var reagentsRaw = outputContainerInfo.Reagents == null
                    ? string.Empty
                    : string.Join(";", outputContainerInfo.Reagents.Select(r =>
                        $"{r.Reagent.Prototype}={r.Quantity.Float().ToString("0.##", CultureInfo.InvariantCulture)}"));
                pkt.Set("OutputReagentsRaw", reagentsRaw);
            }
            else
            {
                pkt.Set("OutputContainerName", string.Empty);
                pkt.Set("OutputVolume", "0");
                pkt.Set("OutputMaxVolume", "0");
                pkt.Set("OutputReagentsRaw", string.Empty);
            }

            if (TryComp<StorageComponent>(ent.Owner, out var storage))
            {
                var invParts = new List<string>();
                foreach (var (storedContainer, loc) in storage.StoredItems)
                {
                    var label = TryComp<LabelComponent>(storedContainer, out var lbl) && !string.IsNullOrEmpty(lbl.CurrentLabel)
                        ? lbl.CurrentLabel
                        : Name(storedContainer);
                    label = label.Replace("|", " ").Replace(";", " ");

                    var qty = 0f;
                    var reagentId = string.Empty;
                    var colorHex = "#FFFFFF";
                    if (_solutionContainerSystem.TryGetDrainableSolution(storedContainer, out _, out var sol))
                    {
                        qty = sol.Volume.Float();
                        colorHex = sol.GetColor(ProtoMan).ToHex();
                        if (sol.Contents.Count > 0)
                            reagentId = sol.Contents[0].Reagent.Prototype;
                    }

                    invParts.Add($"{FormatLocationKey(loc)}|{label}|{reagentId}|{qty.ToString("0.##", CultureInfo.InvariantCulture)}|{colorHex}");
                }

                pkt.Set("InventoryRaw", string.Join(";", invParts));
            }

            if (_deviceLink.GetLinkedSinks((ent.Owner, srcComp), PortChemDispenserStatusSource).Any())
                _deviceLink.InvokePort((ent.Owner, srcComp), PortChemDispenserStatusSource, ref pkt);
            else
                _deviceLink.InvokePort((ent.Owner, srcComp), PortMachineStatusSender, ref pkt);
        }

        private ContainerInfo? BuildOutputContainerInfo(EntityUid? container)
        {
            if (container is not { Valid: true })
                return null;

            if (_solutionContainerSystem.TryGetFitsInDispenser(container.Value, out _, out var solution))
            {
                return new ContainerInfo(Name(container.Value), solution.Volume, solution.MaxVolume)
                {
                    Reagents = solution.Contents
                };
            }

            return null;
        }

        private List<ReagentInventoryItem> GetInventory(Entity<ReagentDispenserComponent> reagentDispenser)
        {
            if (!TryComp<StorageComponent>(reagentDispenser.Owner, out var storage))
            {
                return [];
            }

            var inventory = new List<ReagentInventoryItem>();

            foreach (var (storedContainer, storageLocation) in storage.StoredItems)
            {
                string reagentLabel;
                if (TryComp<LabelComponent>(storedContainer, out var label) && !string.IsNullOrEmpty(label.CurrentLabel))
                    reagentLabel = label.CurrentLabel;
                else
                    reagentLabel = Name(storedContainer);

                // Get volume remaining and color of solution
                FixedPoint2 quantity = 0f;
                var reagentColor = Color.White;
                if (_solutionContainerSystem.TryGetDrainableSolution(storedContainer, out _, out var sol))
                {
                    quantity = sol.Volume;
                    reagentColor = sol.GetColor(ProtoMan);
                }

                inventory.Add(new ReagentInventoryItem(storageLocation, reagentLabel, quantity, reagentColor));
            }

            return inventory;
        }

        private void OnSetDispenseAmountMessage(Entity<ReagentDispenserComponent> reagentDispenser, ref ReagentDispenserSetDispenseAmountMessage message)
        {
            reagentDispenser.Comp.DispenseAmount = message.ReagentDispenserDispenseAmount;
            UpdateUiState(reagentDispenser);
            ClickSound(reagentDispenser);
        }

        private void OnDispenseReagentMessage(Entity<ReagentDispenserComponent> reagentDispenser, ref ReagentDispenserDispenseReagentMessage message)
        {
            if (!TryComp<StorageComponent>(reagentDispenser.Owner, out var storage))
            {
                return;
            }

            // Ensure that the reagent is something this reagent dispenser can dispense.
            var storageLocation = message.StorageLocation;
            var storedContainer = storage.StoredItems.FirstOrDefault(kvp => kvp.Value == storageLocation).Key;
            if (storedContainer == EntityUid.Invalid)
                return;

            var outputContainer = _itemSlotsSystem.GetItemOrNull(reagentDispenser.Owner, SharedReagentDispenser.OutputSlotName);
            if (outputContainer is not { Valid: true } || !_solutionContainerSystem.TryGetFitsInDispenser(outputContainer.Value, out var solution, out _))
                return;

            if (_solutionContainerSystem.TryGetDrainableSolution(storedContainer, out var src, out _) &&
                _solutionContainerSystem.TryGetRefillableSolution(outputContainer.Value, out var dst, out _))
            {
                // force open container, if applicable, to avoid confusing people on why it doesn't dispense
                _openable.SetOpen(storedContainer, true);
                _solutionTransferSystem.Transfer(new SolutionTransferData(reagentDispenser,
                        storedContainer, src.Value,
                        outputContainer.Value, dst.Value,
                        (int)reagentDispenser.Comp.DispenseAmount));
            }

            UpdateUiState(reagentDispenser);
            ClickSound(reagentDispenser);
        }

        private void OnEjectReagentMessage(Entity<ReagentDispenserComponent> reagentDispenser, ref ReagentDispenserEjectContainerMessage message)
        {
            if (!TryComp<StorageComponent>(reagentDispenser.Owner, out var storage))
            {
                return;
            }

            var storageLocation = message.StorageLocation;
            var storedContainer = storage.StoredItems.FirstOrDefault(kvp => kvp.Value == storageLocation).Key;
            if (storedContainer == EntityUid.Invalid)
                return;

            _handsSystem.TryPickupAnyHand(message.Actor, storedContainer);
        }

        private void OnClearContainerSolutionMessage(Entity<ReagentDispenserComponent> reagentDispenser, ref ReagentDispenserClearContainerSolutionMessage message)
        {
            var outputContainer = _itemSlotsSystem.GetItemOrNull(reagentDispenser.Owner, SharedReagentDispenser.OutputSlotName);
            if (outputContainer is not { Valid: true } || !_solutionContainerSystem.TryGetFitsInDispenser(outputContainer.Value, out var solution, out _))
                return;

            _solutionContainerSystem.RemoveAllSolution(solution.Value);
            UpdateUiState(reagentDispenser);
            ClickSound(reagentDispenser);
        }

        private void ClickSound(Entity<ReagentDispenserComponent> reagentDispenser)
        {
            var audioParams = reagentDispenser.Comp.ClickSound?.Params ?? AudioParams.Default;
            audioParams = audioParams.AddVolume(-2f);
            _audioSystem.PlayPvs(reagentDispenser.Comp.ClickSound, reagentDispenser, audioParams);
        }

        /// <summary>
        /// Initializes the beaker slot
        /// </summary>
        private void OnMapInit(Entity<ReagentDispenserComponent> ent, ref MapInitEvent args)
        {
            _itemSlotsSystem.AddItemSlot(ent.Owner, SharedReagentDispenser.OutputSlotName, ent.Comp.BeakerSlot);
        }
    }
}
