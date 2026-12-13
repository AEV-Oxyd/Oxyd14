using System.Numerics;
using Content.Client.Power.APC.UI;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.StateRouting;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.ScreenSharing;
using Content.Shared.APC;
using Robust.Client.GameObjects;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.IoC;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Computers.ScreenSharing;

public sealed partial class RemoteScreenView
{
    /// <summary>
    /// Invisible overlay placed on top of a remote window's close button to intercept close clicks.
    /// Redirects the close action into docking the window back offscreen without triggering bui.Close().
    /// </summary>
    private sealed class RemoteCloseButtonInterceptor : Control
    {
        private readonly Action _onIntercept;

        public RemoteCloseButtonInterceptor(Action onIntercept)
        {
            _onIntercept = onIntercept;
            MouseFilter = MouseFilterMode.Stop;
            HorizontalExpand = true;
            VerticalExpand = true;
            ToolTip = "Dock back into terminal";
        }

        protected override void KeyBindDown(GUIBoundKeyEventArgs args)
        {
            base.KeyBindDown(args);
            if (args.Function == EngineKeyFunctions.UIClick)
            {
                args.Handle();
                UserInterfaceManager.ClickSound();
                _onIntercept();
            }
        }
    }

    /// <summary>
    /// Embeds any BoundUserInterface device (e.g. APC, Air Alarm, Static Computer, Consoles, PDAs, etc.)
    /// directly using the target entity's real client BoundUserInterface instance.
    /// Manages offscreen stashing to prevent duplicate desktop popups while keeping BUI communication active.
    /// </summary>
    public sealed class RemoteBuiTarget : IRemoteTargetUi
    {
        public static bool TryBringTargetToScreen(EntityUid uid)
        {
            return IoCManager.Resolve<IEntityManager>().System<ClientRemoteScreenSystem>().TryBringTargetToScreen(uid);
        }

        public static bool TryGetForEntity(EntityUid uid, out RemoteBuiTarget target)
        {
            return IoCManager.Resolve<IEntityManager>().System<ClientRemoteScreenSystem>().TryGetForEntity(uid, out target);
        }

        /// <summary>
        /// Intercepts direct window closes (e.g. Escape, close shortcut, or Win.Close()) while
        /// the window is actively streamed via RemoteScreenView, moving it offscreen instead of
        /// disposing the control or closing the underlying BoundUserInterface.
        /// </summary>
        public static bool TryHandleWindowClose(BaseWindow window)
        {
            return IoCManager.Resolve<IEntityManager>().System<ClientRemoteScreenSystem>().TryHandleWindowClose(window);
        }

        public bool TryInterceptWindowClose(BaseWindow window)
        {
            if (_isDisposing || _trackedWindow != window || window.Disposed)
                return false;

            StashWindowOffscreen();
            return true;
        }

        private int _applyStateDepth;

        private readonly IEntityManager _entManager;
        private readonly IPlayerManager _playerManager;
        private readonly IUserInterfaceManager _uiManager;
        private readonly ClientRemoteScreenSystem _remoteSys;

        public NetEntity TargetNetEntity { get; }
        public Enum UiKey { get; }
        private readonly string _deviceName;

        private EntityUid? _targetUid;
        private BoundUserInterface? _currentBui;
        private RoutedBoundUserInterface? _routedBui;
        private BoundUserInterfaceState? _latestState;

        private BaseWindow? _trackedWindow;
        private Control? _trackedCloseButton;
        private RemoteCloseButtonInterceptor? _closeInterceptor;
        private bool _isPoppedOut;
        private bool _userExplicitlyPoppedOut;
        private bool _wasAlreadyOpenOnScreen;
        private bool _initializedPopOutState;
        private bool _isDisposing;
        private bool _pendingDeferSync;
        private bool? _lastReportedLocalOpenState;
        public Control? RootControl => _routedBui?.RootControl;
        private Vector2 _targetSize = new Vector2(640, 520);
        public Vector2 TargetSize
        {
            get
            {
                if (_trackedWindow != null && !_trackedWindow.Disposed && _trackedWindow.PixelWidth > 0 && _trackedWindow.PixelHeight > 0)
                    return _trackedWindow.Size;
                if (RootControl != null && !RootControl.Disposed && RootControl.PixelWidth > 0 && RootControl.PixelHeight > 0)
                    return RootControl.Size;
                return _targetSize;
            }
        }

        public bool CanPopOut => _trackedWindow != null && !_trackedWindow.Disposed;
        public bool IsPoppedOut => _isPoppedOut;
        public event Action<bool>? OnPopOutChanged;

        public RemoteBuiTarget(
            NetEntity targetNetEntity,
            Enum uiKey,
            string deviceName,
            IEntityManager entManager,
            IPlayerManager playerManager,
            IUserInterfaceManager uiManager)
        {
            TargetNetEntity = targetNetEntity;
            UiKey = uiKey;
            _deviceName = deviceName;
            _entManager = entManager;
            _playerManager = playerManager;
            _uiManager = uiManager;
            _remoteSys = _entManager.System<ClientRemoteScreenSystem>();
            _remoteSys.RegisterTarget(this);
        }

        public bool Matches(NetEntity target, Enum uiKey)
        {
            return TargetNetEntity == target && Equals(UiKey, uiKey);
        }

        public void SetHostBui(BoundUserInterface? hostBui)
        {
        }

        public void UpdateState(RemoteScreenState state)
        {
            if (!_initializedPopOutState)
            {
                _initializedPopOutState = true;
                if (state.WasAlreadyOpen)
                {
                    _wasAlreadyOpenOnScreen = true;
                    _isPoppedOut = true;
                }
            }

            if (state.BuiState != null)
                _latestState = state.BuiState;

            TryEnsureBui();
            if (state.BuiState != null)
                ApplyLatestState();
        }

        public void FrameUpdate(FrameEventArgs args)
        {
            var needsSync = _currentBui == null ||
                            !_currentBui.IsOpened ||
                            ((_trackedWindow == null || _trackedWindow.Disposed) && RootControl != null && !RootControl.Disposed);

            if (needsSync && !_pendingDeferSync && !_isDisposing)
            {
                _pendingDeferSync = true;
                _uiManager.DeferAction(() =>
                {
                    _pendingDeferSync = false;
                    SyncAttachment();
                });
            }
        }

        public void SyncAttachment()
        {
            if (_isDisposing)
                return;

            if (_currentBui == null || !_currentBui.IsOpened || (_trackedWindow != null && _trackedWindow.Disposed))
                TryEnsureBui();

            if ((_trackedWindow == null || _trackedWindow.Disposed) && RootControl != null && !RootControl.Disposed)
                AttachWindow(RootControl);
        }

        private void TryEnsureBui()
        {
            if (_targetUid == null || !_entManager.EntityExists(_targetUid.Value))
            {
                if (!_entManager.TryGetEntity(TargetNetEntity, out var resolved) || !resolved.HasValue)
                    return;
                _targetUid = resolved.Value;
            }

            var uid = _targetUid.Value;
            _remoteSys.RegisterTargetUid(uid, this);

            if (!_entManager.TryGetComponent<UserInterfaceComponent>(uid, out var uiComp))
                return;

            uiComp.ClientOpenInterfaces.TryGetValue(UiKey, out var currentBui);

            if (_currentBui != currentBui)
            {
                if (_routedBui != null)
                    _routedBui.OnRootChanged -= OnRootChanged;

                if (_trackedWindow != null)
                {
                    if (_currentBui != null && currentBui != null)
                    {
                        _wasAlreadyOpenOnScreen = false;
                        _userExplicitlyPoppedOut = false;
                        _isPoppedOut = false;
                    }
                    DetachWindow();
                }

                _currentBui = currentBui;
                _routedBui = currentBui as RoutedBoundUserInterface;

                if (_routedBui != null)
                {
                    _routedBui.OnRootChanged += OnRootChanged;
                    if (_routedBui.RootControl != null)
                        OnTargetRootAttached(_routedBui.RootControl);
                }
            }
            else if ((_trackedWindow == null || _trackedWindow.Disposed) && RootControl != null)
            {
                OnTargetRootAttached(RootControl);
            }
        }

        private void OnRootChanged(Control? root)
        {
            if (root != null)
                OnTargetRootAttached(root);
            else
                DetachWindow();
        }

        private void OnTargetRootAttached(Control control)
        {
            if (control.Disposed)
                return;

            AttachWindow(control);

            ApplyLatestState();
        }

        private void AttachWindow(Control root)
        {
            var window = FindTargetWindow(root);
            if (window == _trackedWindow && _trackedWindow != null && !_trackedWindow.Disposed)
                return;

            DetachWindow();

            _trackedWindow = window;

            if (_trackedWindow != null)
            {
                _remoteSys.RegisterTargetWindow(_trackedWindow, this);
                _trackedCloseButton = FindCloseButton(_trackedWindow);
                if (_trackedCloseButton != null && _closeInterceptor == null)
                {
                    _closeInterceptor = new RemoteCloseButtonInterceptor(StashWindowOffscreen);
                    _trackedCloseButton.AddChild(_closeInterceptor);
                    LayoutContainer.SetAnchorAndMarginPreset(_closeInterceptor, LayoutPreset.Wide);
                }

                if (_wasAlreadyOpenOnScreen || _userExplicitlyPoppedOut)
                {
                    PullWindowOnScreen();
                }
                else
                {
                    StashWindowOffscreen();
                }
            }

            OnPopOutChanged?.Invoke(_isPoppedOut);
        }

        private void DetachWindow()
        {
            if (_trackedWindow != null)
                _remoteSys.UnregisterTargetWindow(_trackedWindow, this);

            if (_closeInterceptor != null)
            {
                _closeInterceptor.Parent?.RemoveChild(_closeInterceptor);
                _closeInterceptor.Dispose();
                _closeInterceptor = null;
            }

            _trackedCloseButton = null;
            _trackedWindow = null;
        }

        private static BaseWindow? FindTargetWindow(Control? control)
        {
            if (control == null)
                return null;

            if (control is BaseWindow bw)
                return bw;

            for (var cur = control.Parent; cur != null; cur = cur.Parent)
            {
                if (cur is BaseWindow parentBw)
                    return parentBw;
            }

            return null;
        }

        private static Control? FindCloseButton(Control control)
        {
            if (control.Name == "CloseButton" && (control is BaseButton || control is ContentButton))
                return control;

            for (var i = 0; i < control.ChildCount; i++)
            {
                var found = FindCloseButton(control.GetChild(i));
                if (found != null)
                    return found;
            }

            return null;
        }

        private void NotifyServerLocalWindowState(bool isOpenOnScreen)
        {
            if (_isDisposing || TargetNetEntity == NetEntity.Invalid || _lastReportedLocalOpenState == isOpenOnScreen)
                return;

            _lastReportedLocalOpenState = isOpenOnScreen;
            _entManager.System<ClientRemoteScreenSystem>().NotifyLocalWindowState(TargetNetEntity, isOpenOnScreen);
        }

        public void StashWindowOffscreen()
        {
            _wasAlreadyOpenOnScreen = false;
            _userExplicitlyPoppedOut = false;
            _isPoppedOut = false;
            if (_trackedWindow == null || _trackedWindow.Disposed)
            {
                OnPopOutChanged?.Invoke(_isPoppedOut);
                return;
            }

            var stash = _remoteSys.GetOrCreateOffscreenStash(_uiManager);
            if (_trackedWindow.Parent != stash)
            {
                _trackedWindow.Parent?.RemoveChild(_trackedWindow);
                stash.AddChild(_trackedWindow);
                LayoutContainer.SetPosition(_trackedWindow, Vector2.Zero);
            }

            if (_trackedWindow is UI.ComputerDisplayWindow compWin)
            {
                compWin.ScreenSurface.InvalidateCapture(3);
                PipSurfaceRegistry.InvalidateDevice(compWin.ScreenSurface.DeviceGuid);
            }

            NotifyServerLocalWindowState(false);
            OnPopOutChanged?.Invoke(_isPoppedOut);
        }

        public void PullWindowOnScreen()
        {
            PullWindowOnScreen(bringToFront: false);
        }

        public void PullWindowOnScreen(bool bringToFront)
        {
            _userExplicitlyPoppedOut = true;
            _isPoppedOut = true;
            if (_trackedWindow == null || _trackedWindow.Disposed)
            {
                OnPopOutChanged?.Invoke(_isPoppedOut);
                return;
            }

            var wasAlreadyOnWindowRoot = _trackedWindow.Parent == _uiManager.WindowRoot;
            if (!wasAlreadyOnWindowRoot)
            {
                _trackedWindow.Parent?.RemoveChild(_trackedWindow);
                _uiManager.WindowRoot.AddChild(_trackedWindow);
            }

            _trackedWindow.Visible = true;
            if (!wasAlreadyOnWindowRoot)
            {
                _trackedWindow.OpenCentered();
                _trackedWindow.MoveToFront();
            }
            else if (bringToFront)
            {
                _trackedWindow.MoveToFront();
            }

            if (_trackedWindow is UI.ComputerDisplayWindow compWin)
            {
                compWin.ScreenSurface.InvalidateCapture(3);
                PipSurfaceRegistry.InvalidateDevice(compWin.ScreenSurface.DeviceGuid);
            }

            NotifyServerLocalWindowState(true);
            OnPopOutChanged?.Invoke(_isPoppedOut);
        }

        public void TogglePopOut()
        {
            if (_isPoppedOut)
                StashWindowOffscreen();
            else
                PullWindowOnScreen();
        }

        public void SetPoppedOut(bool poppedOut)
        {
            if (poppedOut)
                PullWindowOnScreen();
            else
                StashWindowOffscreen();
        }

        private void ApplyLatestState()
        {
            if (_applyStateDepth > 0 || _latestState == null)
                return;

            _applyStateDepth++;
            try
            {
                if (_targetUid is { } uid)
                {
                    var uiSys = _entManager.System<UserInterfaceSystem>();
                    uiSys.SetUiState(uid, UiKey, _latestState);
                }

                if (_routedBui?.RootControl is ApcMenu apcMenu && _latestState is ApcBoundInterfaceState apcState)
                {
                    apcMenu.UpdateState(apcState);
                }
                if (_routedBui?.RootControl is UI.ComputerDisplayWindow compWindow && _latestState is ComputerDisplayUiState compState)
                {
                    compWindow.UpdateDisplayState(compState);
                }
            }
            finally
            {
                _applyStateDepth--;
            }
        }

        public void Dispose()
        {
            if (_isDisposing)
                return;

            _isDisposing = true;
            _remoteSys.UnregisterTarget(this);

            if (_targetUid.HasValue)
                _remoteSys.UnregisterTargetUid(_targetUid.Value, this);

            var window = _trackedWindow;
            var offscreenStash = _remoteSys.GetExistingOffscreenStash();
            var wasStashedOffscreen = window != null && offscreenStash != null && window.Parent == offscreenStash;
            DetachWindow();

            if (wasStashedOffscreen && window != null && !window.Disposed)
            {
                var stash = offscreenStash;
                _uiManager.DeferAction(() =>
                {
                    if (!window.Disposed)
                        window.Close();
                    if (stash != null && !stash.Disposed && window.Parent == stash)
                        stash.RemoveChild(window);
                });
            }

            if (_routedBui != null)
            {
                _routedBui.OnRootChanged -= OnRootChanged;
            }

            if (_currentBui != null)
            {
                _currentBui = null;
                _routedBui = null;
            }
        }
    }
}
