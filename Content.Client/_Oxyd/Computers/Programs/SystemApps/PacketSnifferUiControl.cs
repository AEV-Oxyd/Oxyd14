using System.Linq;
using Content.Client._Oxyd.Computers.UI;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

/// <summary>
/// Packet Sniffer program UI (Player-Relevant Capture &amp; Live Packet Editor).
/// </summary>
public sealed class PacketSnifferUiControl : ProgramUiControl
{
    private readonly ContentButton _filterRelevantBtn;
    private readonly ContentDropdown _typeFilterDropdown;
    private readonly LayoutContainer _dropdownOverlay;
    private readonly ContentBoxContainer _packetsContainer;
    private readonly ContentLineEdit _lookupGuidInput;
    private readonly ContentLineEdit _targetInput;
    private readonly ContentLineEdit _sinkPortInput;
    private readonly ContentLineEdit _payloadInput;
    private readonly ContentWrapContainer _sinkTargetsWrap;

    private readonly ContentPanelContainer _editorPanel;
    private readonly ContentLabel _editorHeaderLabel;
    private readonly ContentLineEdit _editTargetInput;
    private readonly ContentLineEdit _editSinkPortInput;
    private readonly ContentBoxContainer _commandEditorBox;
    private readonly ContentLabel _commandSummaryLabel;
    private readonly ContentLineEdit _editCommandInput;
    private readonly ContentScrollContainer _editEntriesScroll;
    private readonly ContentBoxContainer _editEntriesContainer;
    private readonly ContentBoxContainer _editAddRow;
    private readonly ContentLineEdit _newEntryKeyInput;
    private readonly ContentLineEdit _newEntryValInput;

    private PacketSnifferUiState? _lastState;
    private bool _relevantOnly = true;
    private string _typeFilter = "all";
    private bool _selectedSinkIsHost = true;
    private string? _editingPacketId;
    private bool _editingIsCommandPacket;
    private bool _editingIsSimpleCommand;
    private string _editingSourceGuid = string.Empty;
    private string _editingProtocol = string.Empty;
    private string _editingFilePath = string.Empty;
    private readonly List<(string Key, ContentLineEdit ValueEdit)> _entryEditors = new();
    private readonly Dictionary<string, string> _editingEntries = new(StringComparer.OrdinalIgnoreCase);

    public PacketSnifferUiControl()
    {
        HorizontalExpand = true;
        VerticalExpand = true;

        var root = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            VerticalExpand = true,
            Margin = new Thickness(4),
            SeparationOverride = 4
        };

        _dropdownOverlay = new LayoutContainer
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            MouseFilter = MouseFilterMode.Ignore
        };

        var btnBar = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        var refBtn = new ContentButton { Text = "Refresh" };
        refBtn.OnPressed += _ => SendProgramMessage(new PacketSnifferActionMessage(PacketSnifferAction.Refresh));

        _filterRelevantBtn = new ContentButton { Name = "SnifferFilterRelevantButton", Text = "Filter: Relevant Only" };
        _filterRelevantBtn.OnPressed += _ =>
        {
            _relevantOnly = !_relevantOnly;
            _filterRelevantBtn.Text = _relevantOnly ? "Filter: Relevant Only" : "Filter: All Packets";
            RebuildPacketList();
        };

        _typeFilterDropdown = new ContentDropdown(_dropdownOverlay, minWidth: 126f, minHeight: 24f)
        {
            Name = "SnifferTypeFilterDropdown"
        };
        _typeFilterDropdown.SetOptions(new[]
        {
            ("all", "Type: All"),
            ("command", "Type: Command"),
            ("file", "Type: File"),
            ("other", "Type: Other")
        }, "all");
        _typeFilterDropdown.OnSelected += key =>
        {
            _typeFilter = key;
            RebuildPacketList();
        };

        var saveBtn = new ContentButton { Text = "Save to HDD" };
        saveBtn.OnPressed += _ => SendProgramMessage(new PacketSnifferActionMessage(PacketSnifferAction.SaveLogsToFile));
        var clrBtn = new ContentButton { Text = "Clear" };
        clrBtn.OnPressed += _ => SendProgramMessage(new PacketSnifferActionMessage(PacketSnifferAction.ClearLogs));
        btnBar.AddChild(refBtn);
        btnBar.AddChild(_filterRelevantBtn);
        btnBar.AddChild(_typeFilterDropdown);
        btnBar.AddChild(saveBtn);
        btnBar.AddChild(clrBtn);
        root.AddChild(btnBar);

        var targetLookupRow = new ContentBoxContainer
        {
            Name = "SnifferTargetLookupRow",
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        targetLookupRow.AddChild(new ContentLabel
        {
            Text = "Target GUID:",
            WordWrap = false,
            VerticalAlignment = VAlignment.Center,
            FontColorOverride = Color.FromHex("#88CCCC")
        });
        _lookupGuidInput = new ContentLineEdit
        {
            Name = "SnifferTargetGuidInput",
            HorizontalExpand = true,
            PlaceHolder = "Target GUID or DNS..."
        };
        void SubmitTargetLookup()
        {
            SendProgramMessage(new PacketSnifferActionMessage(
                PacketSnifferAction.SelectTargetDevice,
                targetGuid: (_lookupGuidInput.Text ?? string.Empty).Trim()));
        }
        _lookupGuidInput.OnTextEntered += _ => SubmitTargetLookup();

        var queryTargetBtn = new ContentButton
        {
            Name = "SnifferQueryTargetButton",
            Text = "Query Ports",
            MinWidth = 92
        };
        queryTargetBtn.OnPressed += _ => SubmitTargetLookup();

        var useLocalBtn = new ContentButton
        {
            Name = "SnifferUseLocalButton",
            Text = "Local",
            MinWidth = 54
        };
        useLocalBtn.OnPressed += _ =>
        {
            if (_lastState != null)
                _lookupGuidInput.Text = _lastState.LocalGuid;
            SendProgramMessage(new PacketSnifferActionMessage(
                PacketSnifferAction.SelectTargetDevice,
                targetGuid: "local"));
        };

        targetLookupRow.AddChild(_lookupGuidInput);
        targetLookupRow.AddChild(queryTargetBtn);
        targetLookupRow.AddChild(useLocalBtn);
        root.AddChild(targetLookupRow);

        _sinkTargetsWrap = new ContentWrapContainer
        {
            Name = "SnifferSinkTargetsWrap",
            HorizontalSeparation = 4,
            VerticalSeparation = 4
        };
        root.AddChild(_sinkTargetsWrap);

        var emitRow = new ContentBoxContainer { Orientation = ContentBoxContainer.LayoutOrientation.Horizontal, HorizontalExpand = true, SeparationOverride = 4 };
        _targetInput = new ContentLineEdit { Name = "SnifferEmitTargetInput", MinWidth = 96, PlaceHolder = "Target GUID" };
        _sinkPortInput = new ContentLineEdit { Name = "SnifferEmitSinkPortInput", MinWidth = 148, Text = "MachineCommandReceiver", PlaceHolder = "Sink Port ID" };
        _payloadInput = new ContentLineEdit { Name = "SnifferEmitPayloadInput", HorizontalExpand = true, PlaceHolder = "Command & arguments..." };
        var emitBtn = new ContentButton { Name = "SnifferEmitToSinkButton", Text = "Send to Sink Port", MinWidth = 128 };
        emitBtn.OnPressed += _ => SendProgramMessage(new PacketSnifferActionMessage(
            PacketSnifferAction.EmitPacket,
            targetGuid: (_targetInput.Text ?? string.Empty).Trim(),
            payload: _payloadInput.Text ?? string.Empty,
            sinkPortId: (_sinkPortInput.Text ?? string.Empty).Trim(),
            isHostPort: _selectedSinkIsHost));
        emitRow.AddChild(_targetInput);
        emitRow.AddChild(_sinkPortInput);
        emitRow.AddChild(_payloadInput);
        emitRow.AddChild(emitBtn);
        root.AddChild(emitRow);

        _editorPanel = new ContentPanelContainer
        {
            Name = "SnifferPacketEditorPanel",
            HorizontalExpand = true,
            Visible = false,
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#101D2A"),
                BorderColor = Color.FromHex("#00C8A0"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 6,
                ContentMarginRightOverride = 6,
                ContentMarginTopOverride = 6,
                ContentMarginBottomOverride = 6
            }
        };

        var edRoot = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4
        };

        _editorHeaderLabel = new ContentLabel
        {
            Text = "PACKET EDITOR",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#00FFCC")
        };
        edRoot.AddChild(_editorHeaderLabel);

        var targetRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        targetRow.AddChild(new ContentLabel { Text = "Target GUID:", WordWrap = false, FontColorOverride = Color.FromHex("#88CCCC") });
        _editTargetInput = new ContentLineEdit { Name = "SnifferEditTargetInput", HorizontalExpand = true, PlaceHolder = "Target GUID..." };
        targetRow.AddChild(_editTargetInput);
        targetRow.AddChild(new ContentLabel { Text = "Sink Port:", WordWrap = false, FontColorOverride = Color.FromHex("#88CCCC") });
        _editSinkPortInput = new ContentLineEdit { Name = "SnifferEditSinkPortInput", MinWidth = 148, Text = "MachineCommandReceiver", PlaceHolder = "Sink Port ID..." };
        _editSinkPortInput.OnTextChanged += _ => UpdateCommandSummaryText();
        targetRow.AddChild(_editSinkPortInput);
        edRoot.AddChild(targetRow);

        _commandEditorBox = new ContentBoxContainer
        {
            Name = "SnifferCommandEditorBox",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Visible = false
        };
        _commandSummaryLabel = new ContentLabel
        {
            Name = "SnifferCommandSummaryLabel",
            Text = "Plainly sends command string to sink port.",
            HorizontalExpand = true,
            FontColorOverride = Color.FromHex("#66EEAA")
        };
        _commandEditorBox.AddChild(_commandSummaryLabel);

        var cmdRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        cmdRow.AddChild(new ContentLabel
        {
            Text = "Command:",
            MinWidth = 110,
            WordWrap = false,
            FontColorOverride = Color.FromHex("#FFE066"),
            VerticalAlignment = VAlignment.Center
        });
        _editCommandInput = new ContentLineEdit
        {
            Name = "SnifferEditCommandInput",
            HorizontalExpand = true,
            PlaceHolder = "Command string (e.g. toggle_breaker)..."
        };
        _editCommandInput.OnTextChanged += _ => UpdateCommandSummaryText();
        cmdRow.AddChild(_editCommandInput);
        _commandEditorBox.AddChild(cmdRow);
        edRoot.AddChild(_commandEditorBox);

        _editEntriesScroll = new ContentScrollContainer { Name = "SnifferEditEntriesScroll", HorizontalExpand = true, MaxHeight = 220 };
        _editEntriesContainer = new ContentBoxContainer
        {
            Name = "SnifferEditEntriesContainer",
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        _editEntriesScroll.AddChild(_editEntriesContainer);
        edRoot.AddChild(_editEntriesScroll);

        _editAddRow = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
            HorizontalExpand = true,
            SeparationOverride = 4
        };
        _newEntryKeyInput = new ContentLineEdit { Name = "SnifferNewEntryKeyInput", HorizontalExpand = true, PlaceHolder = "Key..." };
        _newEntryValInput = new ContentLineEdit { Name = "SnifferNewEntryValInput", HorizontalExpand = true, PlaceHolder = "Value..." };
        var addEntryBtn = new ContentButton { Name = "SnifferAddEntryButton", Text = "+ Add", MinWidth = 54 };
        addEntryBtn.OnPressed += _ =>
        {
            var k = (_newEntryKeyInput.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(k))
                return;

            if (_editingIsCommandPacket && _editingIsSimpleCommand)
            {
                _editingIsSimpleCommand = false;
                var rawCmd = (_editCommandInput.Text ?? string.Empty).Trim();
                var spaceIdx = rawCmd.IndexOf(' ');
                if (spaceIdx > 0)
                {
                    _editCommandInput.Text = rawCmd[..spaceIdx].Trim();
                    var inlineArg = rawCmd[(spaceIdx + 1)..].Trim();
                    if (!string.IsNullOrEmpty(inlineArg) && !_editingEntries.ContainsKey("Argument"))
                        _editingEntries["Argument"] = inlineArg;
                }
                _editEntriesScroll.Visible = true;
            }

            SyncEditorsToDictionary();
            _editingEntries[k] = (_newEntryValInput.Text ?? string.Empty).Trim();
            _newEntryKeyInput.Text = string.Empty;
            _newEntryValInput.Text = string.Empty;
            RebuildEditorRows();
            if (_editingIsCommandPacket)
                UpdateCommandSummaryText();
        };
        _editAddRow.AddChild(_newEntryKeyInput);
        _editAddRow.AddChild(_newEntryValInput);
        _editAddRow.AddChild(addEntryBtn);
        edRoot.AddChild(_editAddRow);

        var edActions = new ContentWrapContainer { HorizontalSeparation = 4, VerticalSeparation = 4 };
        var sendSinkBtn = new ContentButton { Name = "SnifferTransmitModifiedButton", Text = "Send Packet to Sink Port" };
        sendSinkBtn.OnPressed += _ => SubmitEditedPacket();

        var closeEdBtn = new ContentButton { Text = "Close Editor" };
        closeEdBtn.OnPressed += _ => CloseEditor();

        edActions.AddChild(sendSinkBtn);
        edActions.AddChild(closeEdBtn);
        edRoot.AddChild(edActions);

        _editorPanel.AddChild(edRoot);
        root.AddChild(_editorPanel);

        var scroll = new ContentScrollContainer { HorizontalExpand = true, VerticalExpand = true };
        _packetsContainer = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 3
        };
        scroll.AddChild(_packetsContainer);
        root.AddChild(scroll);

        AddChild(root);
        AddChild(_dropdownOverlay);
    }

    private void UpdateCommandSummaryText()
    {
        var cmd = (_editCommandInput.Text ?? string.Empty).Trim();
        var port = (_editSinkPortInput.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(port))
            port = "CommandSink";
        _commandSummaryLabel.Text = _editingIsCommandPacket && !_editingIsSimpleCommand
            ? $"Sends \"{cmd}\" with {_editingEntries.Count} key(s) -> {port}"
            : $"Sends plain command \"{cmd}\" -> {port}";
    }

    private static string? GetEntryFieldTooltip(string key)
    {
        if (key.Equals("VentRaw", StringComparison.OrdinalIgnoreCase))
            return "Format: AddressId|Name|Enabled(0/1)|Direction(0=Siphon,1=Release)|PressureChecks(0-3)|ExtBound|IntBound";
        if (key.Equals("ScrubberRaw", StringComparison.OrdinalIgnoreCase))
            return "Format: AddressId|Name|Enabled(0/1)|Direction(0=Scrub,1=Siphon)|VolumeRate|WideNet(0/1)|PanicCut(0/1)|GasIdsCsv";
        if (key.Equals("ThresholdRaw", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("PressureThreshold", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("TemperatureThreshold", StringComparison.OrdinalIgnoreCase))
            return "Format: Ignore,LowDangerEn,LowDanger,LowWarnEn,LowWarn,HighWarnEn,HighWarn,HighDangerEn,HighDanger";
        if (key.Equals("GasThresholds", StringComparison.OrdinalIgnoreCase))
            return "Format: GasId=Threshold~GasId=Threshold (each threshold uses 9 comma-separated fields)";
        if (key.Equals("ThresholdType", StringComparison.OrdinalIgnoreCase))
            return "AtmosMonitorThresholdType enum integer (0=Pressure, 1=Temperature, 2=Gas)";
        if (key.Equals("Gas", StringComparison.OrdinalIgnoreCase))
            return "Gas enum integer (-1 for non-gas threshold)";
        if (key.Equals("AddressId", StringComparison.OrdinalIgnoreCase))
            return "Target linked atmos device integer DeviceAddress";
        return null;
    }

    private void OpenEditor(NetworkDataPacket pkt)
    {
        _editingPacketId = pkt.PacketId;
        _editingSourceGuid = pkt.SourceAddress;
        _editingProtocol = pkt.Protocol;
        _editingFilePath = pkt.FilePath;
        _editingIsCommandPacket = string.IsNullOrWhiteSpace(pkt.FilePath) &&
                                  (pkt.Protocol.StartsWith("DEVLINK:", StringComparison.OrdinalIgnoreCase) ||
                                   pkt.Parameters.ContainsKey("Command"));

        var targetAddr = pkt.TargetAddress ?? string.Empty;
        var colonIdx = targetAddr.IndexOf(':');
        if (colonIdx > 0)
        {
            _editTargetInput.Text = targetAddr[..colonIdx];
            _editSinkPortInput.Text = targetAddr[(colonIdx + 1)..];
        }
        else
        {
            _editTargetInput.Text = targetAddr;
            if (pkt.Parameters.TryGetValue("SinkPort", out var sinkPort) && !string.IsNullOrWhiteSpace(sinkPort))
                _editSinkPortInput.Text = sinkPort;
        }

        _editingEntries.Clear();
        foreach (var (k, v) in pkt.EditableEntries)
        {
            if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                continue;
            _editingEntries[k] = v;
        }

        foreach (var (k, v) in pkt.Parameters)
        {
            if (k.StartsWith("__", StringComparison.Ordinal) ||
                k.Equals("tampered", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("SinkPort", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!_editingEntries.ContainsKey(k))
                _editingEntries[k] = v;
        }

        var hasStructuredKeys = _editingEntries.Keys.Any(k =>
            !k.Equals("Command", StringComparison.OrdinalIgnoreCase) &&
            !k.Equals("Argument", StringComparison.OrdinalIgnoreCase) &&
            !k.Equals("SinkPort", StringComparison.OrdinalIgnoreCase));

        _editingIsSimpleCommand = _editingIsCommandPacket && !hasStructuredKeys;

        if (_editingIsCommandPacket)
        {
            var baseCmd = _editingEntries.TryGetValue("Command", out var ec) && !string.IsNullOrWhiteSpace(ec)
                ? ec.Trim()
                : pkt.Parameters.TryGetValue("Command", out var pc) && !string.IsNullOrWhiteSpace(pc)
                    ? pc.Trim()
                    : string.Empty;

            _commandEditorBox.Visible = true;
            _editAddRow.Visible = true;

            if (_editingIsSimpleCommand)
            {
                var baseArg = _editingEntries.TryGetValue("Argument", out var ea) && !string.IsNullOrWhiteSpace(ea)
                    ? ea.Trim()
                    : pkt.Parameters.TryGetValue("Argument", out var pa) && !string.IsNullOrWhiteSpace(pa)
                        ? pa.Trim()
                        : string.Empty;
                _editCommandInput.Text = string.IsNullOrWhiteSpace(baseArg) ? baseCmd : $"{baseCmd} {baseArg}";
                _editingEntries.Clear();
                _entryEditors.Clear();
                _editEntriesContainer.RemoveAllChildren();
                _editEntriesScroll.Visible = false;
            }
            else
            {
                _editingEntries.Remove("Command");
                _editingEntries.Remove("SinkPort");
                _editCommandInput.Text = baseCmd;
                _editEntriesScroll.Visible = true;
                RebuildEditorRows();
            }

            UpdateCommandSummaryText();
        }
        else
        {
            _commandEditorBox.Visible = false;
            _editEntriesScroll.Visible = true;
            _editAddRow.Visible = true;
            RebuildEditorRows();
        }

        _editorHeaderLabel.Text = string.IsNullOrWhiteSpace(pkt.FilePath)
            ? $"EDIT [{pkt.PacketId}] {pkt.Protocol} | Src: {pkt.SourceAddress}"
            : $"EDIT [{pkt.PacketId}] {pkt.Protocol} ({pkt.FilePath}) | Src: {pkt.SourceAddress}";
        _editorPanel.Visible = true;
    }

    private void CloseEditor()
    {
        _editingPacketId = null;
        _editingIsCommandPacket = false;
        _editingIsSimpleCommand = false;
        _editorPanel.Visible = false;
        _commandEditorBox.Visible = false;
        _editEntriesScroll.Visible = true;
        _editAddRow.Visible = true;
        _editCommandInput.Text = string.Empty;
        _entryEditors.Clear();
        _editingEntries.Clear();
        _editEntriesContainer.RemoveAllChildren();
    }

    private void SyncEditorsToDictionary()
    {
        foreach (var (key, edit) in _entryEditors)
            _editingEntries[key] = edit.Text ?? string.Empty;
    }

    private void RebuildEditorRows()
    {
        _entryEditors.Clear();
        _editEntriesContainer.RemoveAllChildren();

        if (_editingEntries.Count == 0)
        {
            _editEntriesContainer.AddChild(new ContentLabel
            {
                Text = "No entries.",
                FontColorOverride = Color.FromHex("#8899AA"),
                HorizontalExpand = true
            });
            return;
        }

        foreach (var (k, v) in _editingEntries.ToList())
        {
            var capturedKey = k;
            var tip = GetEntryFieldTooltip(capturedKey);
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            row.AddChild(new ContentLabel
            {
                Name = $"SnifferEditEntryKey_{capturedKey}",
                Text = $"{capturedKey}:",
                MinWidth = 140,
                WordWrap = false,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = Color.FromHex("#FFE066"),
                ToolTip = tip
            });

            var valEdit = new ContentLineEdit
            {
                Name = $"SnifferEditEntryValue_{capturedKey}",
                Text = v,
                HorizontalExpand = true,
                ToolTip = tip
            };
            _entryEditors.Add((capturedKey, valEdit));
            row.AddChild(valEdit);

            var remBtn = new ContentButton { Text = "x", MinWidth = 24 };
            remBtn.OnPressed += _ =>
            {
                SyncEditorsToDictionary();
                _editingEntries.Remove(capturedKey);
                RebuildEditorRows();
                if (_editingIsCommandPacket)
                    UpdateCommandSummaryText();
            };
            row.AddChild(remBtn);

            _editEntriesContainer.AddChild(row);
        }
    }

    private void SubmitEditedPacket()
    {
        if (string.IsNullOrEmpty(_editingPacketId))
            return;

        Dictionary<string, string> payloadDict;
        if (_editingIsCommandPacket)
        {
            if (_editingIsSimpleCommand)
            {
                payloadDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Command"] = (_editCommandInput.Text ?? string.Empty).Trim()
                };
            }
            else
            {
                SyncEditorsToDictionary();
                payloadDict = new Dictionary<string, string>(_editingEntries, StringComparer.OrdinalIgnoreCase)
                {
                    ["Command"] = (_editCommandInput.Text ?? string.Empty).Trim()
                };
            }
        }
        else
        {
            SyncEditorsToDictionary();
            payloadDict = new Dictionary<string, string>(_editingEntries);
        }

        SendProgramMessage(new PacketSnifferActionMessage(
            PacketSnifferAction.ModifyAndTransmitPacket,
            sourceGuid: _editingSourceGuid,
            targetGuid: (_editTargetInput.Text ?? string.Empty).Trim(),
            protocol: _editingProtocol,
            payload: string.Empty,
            packetId: _editingPacketId,
            modifiedEntries: payloadDict,
            sinkPortId: (_editSinkPortInput.Text ?? string.Empty).Trim(),
            isHostPort: _selectedSinkIsHost));
    }

    public override void UpdateProgramState(BoundUserInterfaceState raw)
    {
        if (raw is not PacketSnifferUiState state)
            return;

        _lastState = state;

        if (!string.IsNullOrEmpty(state.SelectedTargetGuid))
        {
            if (string.IsNullOrWhiteSpace(_lookupGuidInput.Text))
                _lookupGuidInput.Text = state.SelectedTargetGuid;
            _targetInput.Text = state.SelectedTargetGuid;
            if (string.IsNullOrWhiteSpace(_editTargetInput.Text))
                _editTargetInput.Text = state.SelectedTargetGuid;
        }

        RebuildTargetPortSelector(state);
        RebuildPacketList();
    }

    private void RebuildTargetPortSelector(PacketSnifferUiState state)
    {
        _sinkTargetsWrap.RemoveAllChildren();

        if (string.IsNullOrWhiteSpace(state.SelectedTargetGuid))
        {
            _sinkTargetsWrap.AddChild(new ContentLabel
            {
                Name = "SnifferNoTargetHintLabel",
                Text = "No target device selected.",
                FontColorOverride = Color.FromHex("#88AAB8"),
                VerticalAlignment = VAlignment.Center
            });
            return;
        }

        _sinkTargetsWrap.AddChild(new ContentLabel
        {
            Name = "SnifferSelectedTargetPortsLabel",
            Text = $"Ports on {state.SelectedTargetName} [{state.SelectedTargetGuid}]:",
            FontColorOverride = Color.FromHex("#66EEFF"),
            VerticalAlignment = VAlignment.Center
        });

        if (state.SinkTargets.Count == 0)
        {
            _sinkTargetsWrap.AddChild(new ContentLabel
            {
                Text = "No sink ports available.",
                FontColorOverride = Color.FromHex("#8899AA"),
                VerticalAlignment = VAlignment.Center
            });
            return;
        }

        foreach (var sink in state.SinkTargets)
        {
            var targetCopy = sink;
            var isSelected = string.Equals(_sinkPortInput.Text?.Trim(), targetCopy.SinkPortId, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(_targetInput.Text?.Trim(), targetCopy.TargetGuid, StringComparison.OrdinalIgnoreCase);
            var btn = new ContentButton
            {
                Name = $"SnifferSinkTarget_{targetCopy.TargetGuid}_{targetCopy.SinkPortId}",
                Text = targetCopy.SinkPortId,
                ToolTip = $"{targetCopy.DeviceName} [{targetCopy.TargetGuid}] — {targetCopy.SinkPortName} ({(targetCopy.IsHostPort ? "Host Port" : "Computer Port")})",
                Pressed = isSelected,
                MinHeight = 22
            };
            btn.OnPressed += _ =>
            {
                _selectedSinkIsHost = targetCopy.IsHostPort;
                _targetInput.Text = targetCopy.TargetGuid;
                _sinkPortInput.Text = targetCopy.SinkPortId;
                _editTargetInput.Text = targetCopy.TargetGuid;
                _editSinkPortInput.Text = targetCopy.SinkPortId;
                if (_lastState != null)
                    RebuildTargetPortSelector(_lastState);
            };
            _sinkTargetsWrap.AddChild(btn);
        }
    }

    private void RebuildPacketList()
    {
        _packetsContainer.RemoveAllChildren();
        if (_lastState == null)
            return;

        IEnumerable<NetworkDataPacket> filtered = _relevantOnly
            ? _lastState.Packets.Where(p => p.IsPlayerRelevant)
            : _lastState.Packets;

        if (!string.Equals(_typeFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(p =>
            {
                var isCmd = p.Protocol.Contains("Command", StringComparison.OrdinalIgnoreCase) ||
                            p.Parameters.ContainsKey("Command");
                var isFile = !string.IsNullOrWhiteSpace(p.FilePath) ||
                             p.Protocol.Contains("File", StringComparison.OrdinalIgnoreCase);

                return _typeFilter switch
                {
                    "command" => isCmd,
                    "file" => isFile,
                    _ => !isCmd && !isFile
                };
            });
        }

        var displayList = filtered.TakeLast(40).Reverse().ToList();
        if (displayList.Count == 0)
        {
            _packetsContainer.AddChild(new ContentLabel
            {
                Text = _relevantOnly
                    ? "No matching packets captured."
                    : "(No network packets captured yet)",
                HorizontalExpand = true,
                FontColorOverride = Color.FromHex("#8899AA")
            });
            return;
        }

        ContentPanelContainer MakeColBox(string text, float width, HAlignment align, Color color, string? tip = null)
        {
            var box = new ContentPanelContainer
            {
                MinWidth = width,
                SetWidth = width,
                VerticalAlignment = VAlignment.Center,
                ToolTip = tip,
                PanelOverride = new StyleBoxFlat
                {
                    BackgroundColor = Color.FromHex("#0D1824"),
                    BorderColor = Color.FromHex("#1F4B66"),
                    BorderThickness = new Thickness(1),
                    ContentMarginLeftOverride = 6,
                    ContentMarginRightOverride = 6,
                    ContentMarginTopOverride = 2,
                    ContentMarginBottomOverride = 2
                }
            };
            box.AddChild(new ContentLabel
            {
                Text = text,
                HorizontalExpand = true,
                TextAlignment = align,
                VerticalAlignment = VAlignment.Center,
                WordWrap = false,
                ClipText = true,
                FontColorOverride = color
            });
            return box;
        }

        foreach (var p in displayList)
        {
            var pkt = p;
            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                SeparationOverride = 4
            };

            var color = pkt.Dropped
                ? Color.FromHex("#FF5555")
                : pkt.IsEditable
                    ? Color.FromHex("#00FFCC")
                    : Color.FromHex("#E0F7FA");

            row.AddChild(MakeColBox(
                $"{pkt.Timestamp:mm\\:ss}",
                52f,
                HAlignment.Center,
                OxydComputerTheme.TextSecondary));

            row.AddChild(MakeColBox(
                pkt.SourceAddress,
                96f,
                HAlignment.Left,
                OxydComputerTheme.TextPrimary,
                $"Sender: {pkt.SourceAddress}"));

            row.AddChild(MakeColBox(
                pkt.Protocol,
                84f,
                HAlignment.Left,
                OxydComputerTheme.AccentCyan,
                pkt.Protocol));

            row.AddChild(MakeColBox(
                $"{pkt.ByteSize}B",
                48f,
                HAlignment.Right,
                OxydComputerTheme.TextSecondary,
                $"{pkt.ByteSize} bytes"));

            var shortSummary = FormatPacketNameOrArgs(pkt);
            row.AddChild(new ContentLabel
            {
                Text = shortSummary,
                HorizontalExpand = true,
                MinWidth = 80f,
                ClipText = true,
                WordWrap = false,
                ToolTip = pkt.PayloadSummary,
                VerticalAlignment = VAlignment.Center,
                FontColorOverride = color
            });

            row.AddChild(MakeColBox(
                pkt.TargetAddress,
                96f,
                HAlignment.Right,
                OxydComputerTheme.TextPrimary,
                $"Receiver: {pkt.TargetAddress}"));

            if (pkt.IsPlayerRelevant && pkt.IsEditable)
            {
                var editBtn = new ContentButton
                {
                    Name = "SnifferEditPacketButton",
                    Text = "Edit",
                    MinWidth = 48,
                    VerticalAlignment = VAlignment.Center
                };
                editBtn.OnPressed += _ => OpenEditor(pkt);
                row.AddChild(editBtn);
            }

            _packetsContainer.AddChild(row);
        }
    }

    private static string FormatPacketNameOrArgs(NetworkDataPacket pkt)
    {
        if (pkt.Parameters.TryGetValue("Command", out var cmd) && !string.IsNullOrWhiteSpace(cmd))
        {
            if (pkt.Parameters.TryGetValue("Argument", out var arg) && !string.IsNullOrWhiteSpace(arg))
                return $"{cmd} {arg}";
            return cmd;
        }

        if (!string.IsNullOrWhiteSpace(pkt.FilePath))
            return pkt.FilePath;

        var summary = pkt.PayloadSummary ?? string.Empty;
        const string receivedPrefix = "Packet received on ";
        if (summary.StartsWith(receivedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = summary[receivedPrefix.Length..];
            var parenStart = rest.IndexOf('(');
            if (parenStart >= 0)
            {
                var parenEnd = rest.IndexOf(')', parenStart + 1);
                if (parenEnd > parenStart)
                {
                    var innerCmd = rest[(parenStart + 1)..parenEnd].Trim();
                    var tail = rest[(parenEnd + 1)..].Trim();
                    return string.IsNullOrEmpty(tail) ? innerCmd : $"{innerCmd} {tail}";
                }
            }

            var spaceIdx = rest.IndexOf(' ');
            if (spaceIdx > 0 && spaceIdx + 1 < rest.Length)
                return rest[(spaceIdx + 1)..].Trim();
        }

        return string.IsNullOrWhiteSpace(summary) ? pkt.Protocol : summary;
    }
}
