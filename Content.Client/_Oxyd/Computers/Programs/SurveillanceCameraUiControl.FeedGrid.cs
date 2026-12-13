using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Client.Viewport;
using Content.Shared._Oxyd.Computers.Cameras;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Maths;

namespace Content.Client._Oxyd.Computers.Programs;

public sealed partial class SurveillanceCameraUiControl
{
    /// <summary>
    /// Adaptive multi-camera feed grid (1..6 feeds in span-aware rows that fill 100% of the grid box).
    /// Measures to zero minimum so it never pushes surrounding controls or overlaps siblings.
    /// </summary>
    private sealed class CameraFeedGrid : ContentControl
    {
        private const float TileGap = 6f;

        private readonly List<CameraFeedTile> _tiles = new();
        private readonly ContentLabel _emptyLabel;
        private readonly ScalingViewport _standbyViewport;

        public CameraFeedGrid(FixedEye defaultEye, int povPixels)
        {
            RectClipContent = true;
            MouseFilter = MouseFilterMode.Pass;

            _standbyViewport = new ScalingViewport
            {
                Name = "OxydCameraViewport",
                ViewportSize = new Vector2i(povPixels, povPixels),
                RenderScaleMode = ScalingViewportRenderScaleMode.Fixed,
                FixedRenderScale = 1,
                StretchMode = ScalingViewportStretchMode.Bilinear,
                DeferRender = true,
                SkipSharpness = true,
                StretchToFill = true,
                MouseFilter = MouseFilterMode.Stop,
                Eye = defaultEye,
                Visible = false
            };
            AddChild(_standbyViewport);

            _emptyLabel = new ContentLabel
            {
                Name = "CameraNoFeedLabel",
                Text = "NO CAMERA FEED SELECTED",
                FontColorOverride = Color.FromHex("#6B8FA3"),
                HorizontalAlignment = HAlignment.Stretch,
                TextAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                WordWrap = true
            };
            AddChild(_emptyLabel);
        }

        public void AddTile(CameraFeedTile tile)
        {
            _tiles.Add(tile);
            AddChild(tile);
            InvalidateArrange();
        }

        public void RemoveTile(CameraFeedTile tile)
        {
            _tiles.Remove(tile);
            RemoveChild(tile);
            InvalidateArrange();
        }

        public void UpdateEmptyState(bool isEmpty)
        {
            _emptyLabel.Visible = isEmpty;
            _standbyViewport.Name = isEmpty ? "OxydCameraViewport" : "OxydCameraViewportStandby";
            InvalidateArrange();
        }

        protected override Vector2 MeasureOverride(Vector2 availableSize)
        {
            foreach (var child in Children)
                child.Measure(availableSize);

            return Vector2.Zero;
        }

        protected override Vector2 ArrangeOverride(Vector2 finalSize)
        {
            var visible = new List<CameraFeedTile>(_tiles.Count);
            foreach (var tile in _tiles)
            {
                if (tile.Visible)
                    visible.Add(tile);
            }

            if (visible.Count == 0)
            {
                _emptyLabel.Arrange(UIBox2.FromDimensions(Vector2.Zero, finalSize));
                return finalSize;
            }

            var isSingleView = visible.Count == 1;
            for (var i = 0; i < visible.Count; i++)
                visible[i].IsSingleView = isSingleView;

            int rows;
            int maxCols;
            if (visible.Count == 1)
            {
                rows = 1;
                maxCols = 1;
            }
            else if (visible.Count == 2)
            {
                if (finalSize.X >= finalSize.Y * 0.9f)
                {
                    rows = 1;
                    maxCols = 2;
                }
                else
                {
                    rows = 2;
                    maxCols = 1;
                }
            }
            else if (visible.Count <= 4)
            {
                if (visible.Count == 3 && finalSize.X > finalSize.Y * 2.15f)
                {
                    rows = 1;
                    maxCols = 3;
                }
                else
                {
                    rows = 2;
                    maxCols = 2;
                }
            }
            else
            {
                if (finalSize.X >= finalSize.Y * 0.85f)
                {
                    rows = 2;
                    maxCols = 3;
                }
                else
                {
                    rows = 3;
                    maxCols = 2;
                }
            }

            var cellH = MathF.Max(46f, MathF.Floor((finalSize.Y - TileGap * (rows - 1)) / rows));
            var gridH = cellH * rows + TileGap * (rows - 1);
            var startY = MathF.Floor(MathF.Max(0f, (finalSize.Y - gridH) * 0.5f));

            var idx = 0;
            for (var r = 0; r < rows && idx < visible.Count; r++)
            {
                var remainingRows = rows - r;
                var remainingTiles = visible.Count - idx;
                var rowCols = remainingRows == 1
                    ? remainingTiles
                    : Math.Min(maxCols, (int) MathF.Ceiling(remainingTiles / (float) remainingRows));

                var cellW = MathF.Max(20f, MathF.Floor((finalSize.X - TileGap * (rowCols - 1)) / rowCols));
                var rowW = cellW * rowCols + TileGap * (rowCols - 1);
                var startX = MathF.Floor(MathF.Max(0f, (finalSize.X - rowW) * 0.5f));
                var y = startY + r * (cellH + TileGap);

                for (var c = 0; c < rowCols && idx < visible.Count; c++, idx++)
                {
                    var x = startX + c * (cellW + TileGap);
                    visible[idx].Arrange(UIBox2.FromDimensions(x, y, cellW, cellH));
                }
            }

            return finalSize;
        }
    }

    /// <summary>
    /// Single live camera tile that fills its rectangular grid cell and dynamically adapts its
    /// <see cref="ScalingViewport.ViewportSize"/> resolution to match the cell's aspect ratio
    /// (keeping the major axis at full <c>480</c> resolution while scaling the minor axis cleanly).
    /// </summary>
    private sealed class CameraFeedTile : ContentControl
    {
        private const float HeaderHeight = 28f;
        private const int MinAdaptivePovPixels = 192;
        private const int ViewportSizeSnapStep = 16;

        private readonly FixedEye _defaultEye;
        private readonly int _maxPovPixels;
        private readonly StyleBoxFlat _headerStyle;
        private readonly ContentPanelContainer _headerPanel;
        private readonly ContentButton _titleBtn;
        private readonly ContentLabel _micTag;
        private readonly ContentButton _soloBtn;
        private readonly ContentButton _closeBtn;

        private readonly StyleBoxFlat _frameStyle;
        private readonly ContentPanelContainer _viewportFrame;
        private readonly ContentLabel _syncLabel;

        public ScalingViewport Viewport { get; }
        public bool HasLiveEye { get; private set; }
        public bool IsSingleView { get; set; } = true;
        public float TimeSinceRender { get; set; }

        public CameraFeedTile(
            NetEntity camNet,
            FixedEye defaultEye,
            int povPixels,
            Action onFocus,
            Action onToggleSolo,
            Action onClose)
        {
            Name = $"CameraFeedTile_{camNet}";
            _defaultEye = defaultEye;
            _maxPovPixels = povPixels;
            RectClipContent = true;
            MouseFilter = MouseFilterMode.Pass;

            _headerStyle = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#0F1D29"),
                BorderColor = Color.FromHex("#254A60"),
                BorderThickness = new Thickness(1, 1, 1, 0),
                ContentMarginLeftOverride = 3,
                ContentMarginRightOverride = 3,
                ContentMarginTopOverride = 2,
                ContentMarginBottomOverride = 2
            };
            _headerPanel = new ContentPanelContainer
            {
                Name = "CameraTileHeader",
                RectClipContent = true,
                PanelOverride = _headerStyle
            };

            var headerRow = new ContentBoxContainer
            {
                Orientation = ContentBoxContainer.LayoutOrientation.Horizontal,
                HorizontalExpand = true,
                VerticalExpand = true,
                RectClipContent = true,
                SeparationOverride = 3
            };

            _titleBtn = new ContentButton
            {
                Name = "CameraTileFocusBtn",
                Text = "Camera",
                HorizontalExpand = true,
                MinWidth = 0,
                MinHeight = 22f
            };
            _titleBtn.Label.HorizontalAlignment = HAlignment.Stretch;
            _titleBtn.Label.TextAlignment = HAlignment.Left;
            _titleBtn.Label.ClipText = true;
            _titleBtn.Label.Margin = new Thickness(5, 2);
            _titleBtn.OnPressed += _ => onFocus();
            headerRow.AddChild(_titleBtn);

            _micTag = new ContentLabel
            {
                Text = "[M]",
                ToolTip = "Audio microphone module installed",
                WordWrap = false,
                FontColorOverride = Color.FromHex("#66EEAA"),
                Visible = false
            };
            headerRow.AddChild(_micTag);

            _soloBtn = new ContentButton
            {
                Name = "CameraTileSoloBtn",
                Text = "1x",
                ToolTip = "Toggle Solo / Grid view",
                MinWidth = 28,
                MaxWidth = 38,
                MinHeight = 22f,
                Visible = false
            };
            _soloBtn.Label.Margin = new Thickness(3, 2);
            _soloBtn.OnPressed += _ => onToggleSolo();
            headerRow.AddChild(_soloBtn);

            _closeBtn = new ContentButton
            {
                Name = "CameraTileCloseBtn",
                Text = "x",
                ToolTip = "Disconnect this camera",
                MinWidth = 22,
                MaxWidth = 24,
                MinHeight = 22f
            };
            _closeBtn.Label.Margin = new Thickness(3, 2);
            _closeBtn.OnPressed += _ => onClose();
            headerRow.AddChild(_closeBtn);

            _headerPanel.AddChild(headerRow);
            AddChild(_headerPanel);

            _frameStyle = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#05090E"),
                BorderColor = Color.FromHex("#254A60"),
                BorderThickness = new Thickness(1),
                ContentMarginLeftOverride = 1,
                ContentMarginRightOverride = 1,
                ContentMarginTopOverride = 1,
                ContentMarginBottomOverride = 1
            };
            _viewportFrame = new ContentPanelContainer
            {
                Name = "CameraViewportFrame",
                RectClipContent = true,
                PanelOverride = _frameStyle
            };

            Viewport = new ScalingViewport
            {
                ViewportSize = new Vector2i(povPixels, povPixels),
                RenderScaleMode = ScalingViewportRenderScaleMode.Fixed,
                FixedRenderScale = 1,
                StretchMode = ScalingViewportStretchMode.Bilinear,
                DeferRender = true,
                SkipSharpness = true,
                StretchToFill = true,
                HorizontalExpand = true,
                VerticalExpand = true,
                MouseFilter = MouseFilterMode.Stop,
                Eye = _defaultEye,
                Visible = false
            };
            _syncLabel = new ContentLabel
            {
                Text = "SYNCING FEED...",
                FontColorOverride = Color.FromHex("#6B8FA3"),
                HorizontalAlignment = HAlignment.Stretch,
                TextAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Center,
                WordWrap = false,
                ClipText = true
            };

            _viewportFrame.AddChild(Viewport);
            _viewportFrame.AddChild(_syncLabel);
            AddChild(_viewportFrame);
        }

        public void UpdateFeed(ActiveCameraFeedDto feed, IEye? eye, bool focused, bool solo, bool multiActive)
        {
            _titleBtn.Text = feed.Name;
            _titleBtn.ToolTip = $"{feed.Name} ({feed.Zone})";
            _titleBtn.Pressed = focused;

            _micTag.Visible = feed.HasMicrophone;
            _soloBtn.Visible = multiActive;
            _soloBtn.Text = solo ? "Grid" : "1x";
            _soloBtn.Pressed = solo;

            var borderCol = focused ? Color.FromHex("#00D4FF") : Color.FromHex("#254A60");
            _headerStyle.BorderColor = borderCol;
            _headerStyle.BackgroundColor = focused ? Color.FromHex("#112838") : Color.FromHex("#0F1D29");
            _frameStyle.BorderColor = borderCol;

            if (eye != null)
            {
                var becameLive = !HasLiveEye;
                HasLiveEye = true;
                Viewport.Eye = eye;
                Viewport.Visible = true;
                _syncLabel.Visible = false;
                if (becameLive)
                    Viewport.RequestRender();
            }
            else
            {
                HasLiveEye = false;
                Viewport.Eye = _defaultEye;
                Viewport.Visible = false;
                _syncLabel.Visible = true;
            }
        }

        protected override Vector2 MeasureOverride(Vector2 availableSize)
        {
            _headerPanel.Measure(availableSize);
            _viewportFrame.Measure(availableSize);
            return Vector2.Zero;
        }

        protected override Vector2 ArrangeOverride(Vector2 finalSize)
        {
            var headerH = MathF.Min(HeaderHeight, MathF.Max(0f, finalSize.Y));
            var availH = MathF.Max(0f, finalSize.Y - headerH);

            if (IsSingleView)
            {
                var maxVpSize = new Vector2i(_maxPovPixels, _maxPovPixels);
                if (Viewport.ViewportSize != maxVpSize)
                    Viewport.ViewportSize = maxVpSize;
                Viewport.StretchToFill = false;

                var frameSide = MathF.Floor(MathF.Max(0f, MathF.Min(finalSize.X, availH)));
                var totalH = headerH + frameSide;
                var x = MathF.Floor(MathF.Max(0f, (finalSize.X - frameSide) * 0.5f));
                var y = MathF.Floor(MathF.Max(0f, (finalSize.Y - totalH) * 0.5f));

                _headerPanel.Arrange(UIBox2.FromDimensions(x, y, frameSide, headerH));
                _viewportFrame.Arrange(UIBox2.FromDimensions(x, y + headerH, frameSide, frameSide));
                return finalSize;
            }

            Viewport.StretchToFill = true;
            var frameW = MathF.Floor(MathF.Max(0f, finalSize.X));
            var frameH = MathF.Floor(availH);

            var innerW = MathF.Max(1f, frameW - 2f);
            var innerH = MathF.Max(1f, frameH - 2f);
            if (innerW >= 32f && innerH >= 32f)
            {
                var targetVpSize = ComputeAdaptiveViewportSize(innerW, innerH, _maxPovPixels);
                var curVpSize = Viewport.ViewportSize;
                if (Math.Abs(targetVpSize.X - curVpSize.X) >= ViewportSizeSnapStep ||
                    Math.Abs(targetVpSize.Y - curVpSize.Y) >= ViewportSizeSnapStep)
                {
                    Viewport.ViewportSize = targetVpSize;
                }
            }

            _headerPanel.Arrange(UIBox2.FromDimensions(0f, 0f, frameW, headerH));
            _viewportFrame.Arrange(UIBox2.FromDimensions(0f, headerH, frameW, frameH));
            return finalSize;
        }

        private static Vector2i ComputeAdaptiveViewportSize(float width, float height, int maxPovPixels)
        {
            if (width >= height)
            {
                var scaledH = maxPovPixels * (height / MathF.Max(1f, width));
                var snappedH = ((int) MathF.Round(scaledH / ViewportSizeSnapStep)) * ViewportSizeSnapStep;
                return new Vector2i(maxPovPixels, Math.Clamp(snappedH, MinAdaptivePovPixels, maxPovPixels));
            }
            else
            {
                var scaledW = maxPovPixels * (width / MathF.Max(1f, height));
                var snappedW = ((int) MathF.Round(scaledW / ViewportSizeSnapStep)) * ViewportSizeSnapStep;
                return new Vector2i(Math.Clamp(snappedW, MinAdaptivePovPixels, maxPovPixels), maxPovPixels);
            }
        }
    }
}
