using Content.Client._Oxyd.UI;
using Content.Client.Gameplay;
using Content.Client.MainMenu;
using Content.Client.Mapping;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.Systems.Viewport;
using Content.IntegrationTests.Fixtures;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Shared.Configuration;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests;

[TestFixture]
public sealed class MappingEditorTest : GameTest
{
    [Test]
    public async Task StopHardCodingWidgetsJesusChristTest()
    {
        var pair = Pair;
        var client = pair.Client;
        var state = client.ResolveDependency<IStateManager>();

        await client.WaitPost(() =>
        {
            Assert.DoesNotThrow(() =>
            {
                state.RequestStateChange<MappingState>();
            });
        });

        // arbitrary short time
        await client.WaitRunTicks(30);

        await client.WaitPost(() =>
        {
            Assert.DoesNotThrow(() =>
            {
                state.RequestStateChange<GameplayState>();
            });
        });
    }

    [Test]
    public async Task MappingScreenUsesContentControlsAndNativeViewportTest()
    {
        var pair = Pair;
        var client = pair.Client;
        var state = client.ResolveDependency<IStateManager>();
        var uiMan = client.ResolveDependency<IUserInterfaceManager>();
        var cfg = client.ResolveDependency<IConfigurationManager>();

        var cutoffYBefore = 0;

        await client.WaitAssertion(() =>
        {
            cutoffYBefore = cfg.GetCVar<int>("interface.resolutionAutoScaleUpperCutoffY");
            Assert.DoesNotThrow(() => state.RequestStateChange<MappingState>());
            Assert.That(state.CurrentState, Is.InstanceOf<MappingState>());
            Assert.That(uiMan.ActiveScreen, Is.InstanceOf<MappingScreen>());
        });

        await client.WaitRunTicks(5);

        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) uiMan.ActiveScreen!;
            var tags = uiMan.GetUIController<OxTagController>();
            var vpController = uiMan.GetUIController<ViewportUIController>();

            // Autoscale resolution cutoff must not be clobbered by MappingScreen.
            Assert.That(cfg.GetCVar<int>("interface.resolutionAutoScaleUpperCutoffY"), Is.EqualTo(cutoffYBefore));

            // Viewport must use native pixel resolution (MatchPixelSize) and be registered via OxTags.
            var mainViewport = vpController.TryGetMainViewport();
            Assert.That(mainViewport, Is.Not.Null);
            Assert.That(mainViewport!.MatchPixelSize, Is.True);
            Assert.That(mainViewport.Viewport.ViewportSize.X, Is.GreaterThan(0));
            Assert.That(mainViewport.Viewport.ViewportSize.Y, Is.GreaterThan(0));
            Assert.That(tags.TryGetControl<MainViewport>(OxTags.Viewport, out var taggedVp), Is.True);
            Assert.That(taggedVp, Is.SameAs(mainViewport));
            Assert.That(tags.TryGetControl(OxTags.ViewportContainer, out var taggedContainer), Is.True);
            Assert.That(taggedContainer, Is.Not.Null);

            // Key mapping controls must implement IInputRelayTarget (Content controls).
            Assert.That(screen.Prototypes, Is.InstanceOf<IInputRelayTarget>());
            Assert.That(screen.Prototypes.SearchBar, Is.InstanceOf<ContentLineEdit>());
            Assert.That(screen.Prototypes.PrototypeRecycler, Is.InstanceOf<ContentRecyclerView>());
            Assert.That(screen.EntityPlacementMode, Is.InstanceOf<IInputRelayTarget>());
            Assert.That(screen.DecalColorPicker, Is.InstanceOf<IInputRelayTarget>());
            Assert.That(screen.DecalRotationStepper, Is.InstanceOf<IInputRelayTarget>());
            Assert.That(screen.DecalZIndexStepper, Is.InstanceOf<IInputRelayTarget>());
            Assert.That(screen.ResizeHandle, Is.InstanceOf<IInputRelayTarget>());
            Assert.That(screen.Pick, Is.InstanceOf<ContentButton>());
            Assert.That(screen.Delete, Is.InstanceOf<ContentButton>());
            Assert.That(screen.Flip, Is.InstanceOf<ContentButton>());
            Assert.That(screen.EraseEntityButton, Is.InstanceOf<ContentButton>());
            Assert.That(screen.EraseDecalButton, Is.InstanceOf<ContentButton>());

            // Top-level categories (Entities, Tiles, Decals) populate the virtualized recycler.
            Assert.That(screen.Prototypes.PrototypeRecycler.ItemCount, Is.EqualTo(3));

            // Search updates the virtualized recycler and clearing restores the 3 root categories.
            screen.Prototypes.SearchBar.Text = "Wall";
            Assert.That(screen.Prototypes.IsSearchActive, Is.True);
            Assert.That(screen.Prototypes.PrototypeRecycler.ItemCount, Is.GreaterThan(0));

            screen.Prototypes.SearchBar.Clear();
            Assert.That(screen.Prototypes.IsSearchActive, Is.False);
            Assert.That(screen.Prototypes.PrototypeRecycler.ItemCount, Is.EqualTo(3));

            // FlipSides must preserve the sidebar width instead of inverting sidebar and viewport widths.
            var widthBeforeFlip = screen.SidebarWidth;
            Assert.That(screen.IsSidebarOnRight, Is.False);
            screen.FlipSides();
            Assert.That(screen.IsSidebarOnRight, Is.True);
            Assert.That(screen.SidebarWidth, Is.EqualTo(widthBeforeFlip));
            screen.FlipSides();
            Assert.That(screen.IsSidebarOnRight, Is.False);
            Assert.That(screen.SidebarWidth, Is.EqualTo(widthBeforeFlip));

            // Decal controls update without throwing and sync decal preview tint.
            screen.DecalColorPicker.SetColor(Color.FromHex("#33AAFFCC"), notify: true);
            Assert.That(screen.Prototypes.DecalTintColor, Is.EqualTo(Color.FromHex("#33AAFFCC")));
            screen.DecalRotationStepper.SetValue(90f, notify: true);
            Assert.That(screen.DecalRotationStepper.Value, Is.EqualTo(90f));
            screen.DecalZIndexStepper.SetValue(4f, notify: true);
            Assert.That(screen.DecalZIndexStepper.Value, Is.EqualTo(4f));
        });

        await client.WaitPost(() =>
        {
            Assert.DoesNotThrow(() => state.RequestStateChange<MainScreen>());
        });
    }
}
