using System.Linq;
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Economy;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using static Robust.Client.UserInterface.Controls.BoxContainer;

namespace Content.Client._Oxyd.Economy;

public sealed class OxydArtistBenchBoundUserInterface : BoundUserInterface
{
    private OxydArtistBenchWindow? _window;

    public OxydArtistBenchBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();
        _window = this.CreateWindowCenteredLeft<OxydArtistBenchWindow>();
        _window.OnCreate += insight => SendMessage(new OxydArtistBenchCreateMessage { InsightUsed = insight });
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);
        if (state is OxydArtistBenchUiState s)
            _window?.UpdateState(s);
    }

    protected override void ReceiveMessage(BoundUserInterfaceMessage message)
    {
        base.ReceiveMessage(message);
        if (message is OxydArtistBenchStateMessage stateMessage)
            _window?.UpdateState(stateMessage.State);
    }
}

/// <summary>
/// Eris artist_bench.tmpl layout: materials panel, "Model Oddity" block with
/// tier-colored stats (Overwhelming/Strong/Medium/Weak), and a Create Art button.
/// Artists get an insight spend field (Eris input() prompt); everyone else
/// spends all insight automatically.
/// </summary>
public sealed class OxydArtistBenchWindow : FancyWindow
{
    public event Action<float>? OnCreate;

    private static readonly Color StatOverwhelming = new(1f, 0.84f, 0f);   // gold
    private static readonly Color StatStrong = new(0.9f, 0.2f, 0.2f);      // red
    private static readonly Color StatMedium = new(0.2f, 0.8f, 0.2f);      // green
    private static readonly Color StatWeak = new(0.3f, 0.5f, 1f);          // blue

    private readonly VBox _materialsBox = new() { SeparationOverride = 2 };
    private readonly VBox _oddityBox = new() { SeparationOverride = 2 };
    private readonly Label _error = new() { Visible = false };
    private readonly Label _status = new();
    private readonly LineEdit _insight = new() { PlaceHolder = "Insight to invest", MinWidth = 120 };
    private readonly Button _create = new() { Text = "Create Art" };

    public OxydArtistBenchWindow()
    {
        Title = "Artist's bench";
        SetSize = new Vector2(420, 340);

        var root = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            Margin = new Thickness(8),
            SeparationOverride = 6,
            VerticalExpand = true,
            HorizontalExpand = true,
        };
        root.AddChild(_status);
        root.AddChild(_error);

        root.AddChild(new Label { Text = "Materials:" });
        root.AddChild(new ScrollContainer
        {
            VerticalExpand = true,
            MaxHeight = 120,
            Children = { _materialsBox },
        });

        root.AddChild(new Label { Text = "Model Oddity:" });
        root.AddChild(new ScrollContainer
        {
            VerticalExpand = true,
            MaxHeight = 140,
            Children = { _oddityBox },
        });

        var row = new BoxContainer { Orientation = LayoutOrientation.Horizontal, SeparationOverride = 4 };
        row.AddChild(_insight);
        _create.OnPressed += _ =>
        {
            float.TryParse(_insight.Text, out var v);
            OnCreate?.Invoke(v);
        };
        row.AddChild(_create);
        root.AddChild(row);
        ContentsContainer.AddChild(root);
    }

    private static Color StatColor(int level) => level switch
    {
        >= 10 => StatOverwhelming,
        >= 6 => StatStrong,
        >= 3 => StatMedium,
        >= 1 => StatWeak,
        _ => Color.Gray,
    };

    private static string StatTier(int level) => level switch
    {
        >= 10 => "Overwhelming",
        >= 6 => "Strong",
        >= 3 => "Medium",
        >= 1 => "Weak",
        _ => "None",
    };

    public void UpdateState(OxydArtistBenchUiState state)
    {
        _error.Visible = state.Error != null;
        _error.Text = state.Error ?? string.Empty;
        _status.Text = state.Status ?? string.Empty;
        _status.Visible = !string.IsNullOrEmpty(state.Status);

        _materialsBox.RemoveAllChildren();
        foreach (var kv in state.Materials.OrderBy(kv => kv.Key))
        {
            _materialsBox.AddChild(new Label
            {
                Text = $"{kv.Key}: {kv.Value} (min {state.MinMaterial})",
            });
        }
        if (state.Materials.Count == 0)
            _materialsBox.AddChild(new Label { Text = "none inserted", FontColorOverride = Color.Gray });

        _oddityBox.RemoveAllChildren();
        if (state.OddityName == null)
        {
            _oddityBox.AddChild(new Label { Text = "none", FontColorOverride = Color.Gray });
        }
        else
        {
            _oddityBox.AddChild(new Label { Text = state.OddityName });
            _oddityBox.AddChild(new Label { Text = "Stats:" });
            foreach (var kv in state.OddityStats.OrderByDescending(kv => kv.Value))
            {
                _oddityBox.AddChild(new Label
                {
                    Text = $"{StatTier(kv.Value)} aspect of {kv.Key} ({kv.Value})",
                    FontColorOverride = StatColor(kv.Value),
                });
            }
        }

        // Eris input(): artists with insight > min pick a spend; others use it all.
        _insight.Visible = state.IsArtist && state.Insight > state.MinInsight;
        if (_insight.Visible && string.IsNullOrWhiteSpace(_insight.Text))
            _insight.Text = ((int)MathF.Max(state.MinInsight,
                MathF.Min(state.Insight, state.MaxInsight))).ToString();
        _create.Disabled = !state.CanCreate;
        _create.Text = state.IsArtist ? "Create Art" : "Create Art (all insight)";
    }
}
