using Content.Client._Oxyd.Computers.Programs;
using Content.Client.CharacterInfo;
using Content.Client.UserInterface.Controls;
using Content.Shared._Oxyd.Skills;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;

namespace Content.Client._Oxyd.Skills;

/// <summary>
/// Populates the Oxyd-styled Skills tab in the Character Info window.
/// </summary>
public sealed partial class ClientSkillSystem : SharedSkillSystem
{
    public const string SkillsPanelKey = "Skills";

    private static readonly StyleBoxFlat SkillCardStyle = new()
    {
        BackgroundColor = Color.FromHex("#222429"),
        BorderColor = Color.FromHex("#3E414A"),
        BorderThickness = new Thickness(1),
        ContentMarginTopOverride = 6,
        ContentMarginBottomOverride = 6,
        ContentMarginLeftOverride = 10,
        ContentMarginRightOverride = 10,
    };

    private static readonly StyleBoxFlat SkillValueBadgeStyle = new()
    {
        BackgroundColor = Color.FromHex("#1B1C20"),
        BorderColor = Color.FromHex("#3A3D46"),
        BorderThickness = new Thickness(1),
        ContentMarginTopOverride = 3,
        ContentMarginBottomOverride = 3,
        ContentMarginLeftOverride = 6,
        ContentMarginRightOverride = 6,
    };

    [SubscribeLocalEvent]
    private void OnGetCharacterInfoControls(ref CharacterInfoSystem.GetCharacterInfoControlsEvent ev)
    {
        if (!TryComp<MobSkillComponent>(ev.Entity, out var skill))
            return;

        var scroll = new ContentScrollContainer
        {
            HScrollEnabled = false,
            VScrollEnabled = true,
            HorizontalExpand = true,
            VerticalExpand = true,
            RectClipContent = true,
        };

        var list = new ContentBoxContainer
        {
            Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 6,
            HorizontalExpand = true,
            Margin = new Thickness(0, 0, 8, 0),
        };

        foreach (var (proto, values) in skill.skills)
        {
            if (!ProtoMan.TryIndex<SkillPrototype>(proto, out var instance))
            {
                Log.Error($"Can't find skill {proto}!!!");
                continue;
            }

            var baseVal = values.Length > 0 ? values[0] : 0;
            var boostVal = values.Length > 1 ? values[1] : 0;
            var totalVal = baseVal + boostVal;

            var statString = boostVal switch
            {
                > 0 => $"{baseVal}+{boostVal}",
                < 0 => $"{baseVal}{boostVal}",
                _ => $"{baseVal}",
            };

            var valueColor = boostVal switch
            {
                > 0 => Color.FromHex("#6EE7B7"),
                < 0 => Color.FromHex("#F87171"),
                _ => Color.FromHex("#E0F7FA"),
            };

            var card = new ContentPanelContainer
            {
                HorizontalExpand = true,
                PanelOverride = SkillCardStyle,
                MouseFilter = Control.MouseFilterMode.Pass,
                ToolTip = instance.description,
                TooltipDelay = 0f,
            };

            var row = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                SeparationOverride = 10,
                HorizontalExpand = true,
            };

            var infoCol = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Vertical,
                SeparationOverride = 2,
                HorizontalExpand = true,
                VerticalAlignment = Control.VAlignment.Center,
            };

            infoCol.AddChild(new ContentLabel
            {
                Text = instance.name,
                FontColorOverride = Color.FromHex("#F0F2F5"),
                WordWrap = false,
                Selectable = false,
            });

            if (!string.IsNullOrWhiteSpace(instance.description))
            {
                infoCol.AddChild(new ContentLabel
                {
                    Text = instance.description,
                    FontColorOverride = Color.FromHex("#9AA4B2"),
                    WordWrap = true,
                    Selectable = false,
                });
            }

            var range = MathF.Max(1f, instance.max - Math.Min(0, instance.min));
            var normalized = Math.Clamp((totalVal - Math.Min(0, instance.min)) / range, 0f, 1f);

            var bar = new ContentProgressBar
            {
                MinWidth = 110,
                MaxWidth = 110,
                MinHeight = 18,
                HorizontalExpand = false,
                VerticalAlignment = Control.VAlignment.Center,
                Value = normalized,
                BackgroundColor = Color.FromHex("#16181D"),
                BorderColor = Color.FromHex("#3E414A"),
                FillColor = boostVal < 0 ? Color.FromHex("#8C3B3B") : Color.FromHex("#2A6F97"),
            };

            var valueBadge = new ContentPanelContainer
            {
                MinWidth = 64,
                HorizontalExpand = false,
                VerticalAlignment = Control.VAlignment.Center,
                PanelOverride = SkillValueBadgeStyle,
            };
            valueBadge.AddChild(new ContentLabel
            {
                Text = statString,
                FontColorOverride = valueColor,
                WordWrap = false,
                Selectable = false,
                HorizontalAlignment = Control.HAlignment.Stretch,
                TextAlignment = Control.HAlignment.Center,
            });

            row.AddChild(infoCol);
            row.AddChild(bar);
            row.AddChild(valueBadge);
            card.AddChild(row);
            list.AddChild(card);
        }

        scroll.AddChild(list);
        ev.PanelControls[SkillsPanelKey] = scroll;
    }
}
