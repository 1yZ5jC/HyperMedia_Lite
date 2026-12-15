using HyperMedia_Lite.Helpers;
using HyperMedia_Lite.Services;
using System;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace HyperMedia_Lite.Controls
{
    /// <summary>
    /// 图片查看控件（参考 HyperViewer 的 ImageViewer）：
    /// ScrollViewer 渲染级缩放 + 双击/Ctrl+滚轮/捏合 + 拖动平移 + 适应窗口 +
    /// 旋转/翻转 + 换图过渡动画 + 缩放百分比提示 + 低版本自适应。
    /// </summary>
    public sealed partial class ImageViewer : UserControl
    {
        private const float DoubleTapZoomTarget = 2.0f;
        private const float WheelZoomStep = 1.15f;

        public static readonly DependencyProperty SourceProperty =
            DependencyProperty.Register(nameof(Source), typeof(BitmapImage),
                typeof(ImageViewer), new PropertyMetadata(null, OnSourceChanged));

        public static readonly DependencyProperty IsPlaceholderProperty =
            DependencyProperty.Register(nameof(IsPlaceholder), typeof(bool),
                typeof(ImageViewer), new PropertyMetadata(false));

        public static readonly DependencyProperty ImageRotationProperty =
            DependencyProperty.Register(nameof(ImageRotation), typeof(double),
                typeof(ImageViewer), new PropertyMetadata(0.0, OnTransformChanged));

        public static readonly DependencyProperty FlipHProperty =
            DependencyProperty.Register(nameof(FlipH), typeof(int),
                typeof(ImageViewer), new PropertyMetadata(1, OnTransformChanged));

        public static readonly DependencyProperty FlipVProperty =
            DependencyProperty.Register(nameof(FlipV), typeof(int),
                typeof(ImageViewer), new PropertyMetadata(1, OnTransformChanged));

        public BitmapImage Source
        {
            get => (BitmapImage)GetValue(SourceProperty);
            set => SetValue(SourceProperty, value);
        }

        public bool IsPlaceholder
        {
            get => (bool)GetValue(IsPlaceholderProperty);
            set => SetValue(IsPlaceholderProperty, value);
        }

        public double ImageRotation
        {
            get => (double)GetValue(ImageRotationProperty);
            set => SetValue(ImageRotationProperty, value);
        }

        public int FlipH
        {
            get => (int)GetValue(FlipHProperty);
            set => SetValue(FlipHProperty, value);
        }

        public int FlipV
        {
            get => (int)GetValue(FlipVProperty);
            set => SetValue(FlipVProperty, value);
        }

        public event EventHandler ZoomFactorChanged;
        public event EventHandler ImageChanged;
        public event EventHandler DoubleTappedOccurred;
        /// <summary>图片处于适应窗口状态时向左滑动，请求显示下一张。</summary>
        public event EventHandler SwipeNextRequested;
        /// <summary>图片处于适应窗口状态时向右滑动，请求显示上一张。</summary>
        public event EventHandler SwipePreviousRequested;
        /// <summary>滚轮模式下请求切换到下一张图片。</summary>
        public event EventHandler WheelNextRequested;
        /// <summary>滚轮模式下请求切换到上一张图片。</summary>
        public event EventHandler WheelPreviousRequested;

        /// <summary>缩放目标值。ChangeView 是异步的，滚轮连续触发时 Scroller.ZoomFactor 会是旧值，
        /// 必须用我们最后请求的值作为基准，否则连续滚动会丢事件。</summary>
        public float CurrentZoomFactor => _targetZoom > 0 ? _targetZoom : Scroller.ZoomFactor;

        public bool IsAtFitZoom => _lastFitZoom > 0 && Math.Abs(CurrentZoomFactor - _lastFitZoom) < 0.01f;

        /// <summary>适应窗口时显示透明触摸板，放大后交还给 ScrollViewer。</summary>
        private void UpdateTouchOverlay()
        {
            bool show = IsAtFitZoom;
            if (show != (TouchOverlay.Visibility == Visibility.Visible))
            {
                TouchOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                DebugLog.Write("TOUCH", $"ImageViewer overlay={(show ? "visible" : "collapsed")}");
            }
        }

        private bool _suppressViewChange;
        private float _lastFitZoom = -1f;
        private float _targetZoom = -1f;
        private int _lastZoomRequestTicks;
        // 我们最后一次设置的滚动偏移；ScrollViewer 自行滚屏后不能拿它当缩放锚点。
        private double _lastOffsetX;
        private double _lastOffsetY;
        private int _lastWheelSwitchTicks;
        private double _currentRotation;
        private readonly CompositeTransform _imageTransform = new CompositeTransform();
        private readonly ScaleTransform _transitionScale = new ScaleTransform();
        private readonly TranslateTransform _transitionTranslate = new TranslateTransform();
        private readonly TransformGroup _transitionGroup = new TransformGroup();

        private Storyboard _fadeStoryboard;
        private Storyboard _rotationStoryboard;
        private bool _pendingFit;
        private bool _pendingFadeIn;
        private readonly DispatcherTimer _fitRetryTimer;
        private readonly DispatcherTimer _fadeInTimer;
        private DispatcherTimer _zoomBadgeTimer;
        private float _lastBadgeZoom = -1f;
        private readonly Storyboard _zoomBadgeFade = new Storyboard();

        // 鼠标拖动平移放大后的图片。
        private uint _panPointerId = uint.MaxValue;
        private uint _touchSwipePointerId = uint.MaxValue;
        private Point _touchSwipeStart;
        private bool _touchSwipeHorizontal;
        private Point _panStart;
        private double _panStartX;
        private double _panStartY;
        private bool _panMoved;

        public ImageViewer()
        {
            InitializeComponent();

            _transitionGroup.Children.Add(_imageTransform);
            _transitionGroup.Children.Add(_transitionScale);
            _transitionGroup.Children.Add(_transitionTranslate);
            TheImage.RenderTransform = _transitionGroup;
            TheImage.RenderTransformOrigin = new Point(0.5, 0.5);

            _fitRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _fitRetryTimer.Tick += OnFitRetryTick;
            _fadeInTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _fadeInTimer.Tick += OnFadeInTimerTick;

            _zoomBadgeFade.Completed += (s, args) =>
            {
                if (ZoomBadge.Opacity <= 0.01)
                {
                    ZoomBadge.Visibility = Visibility.Collapsed;
                }
            };

            // ScrollViewer 在内容放大后会自己处理滚轮并把事件标记为 Handled，
            // 普通 XAML handler 从此不再触发；必须用 handledEventsToo 注册才能持续接管。
            Scroller.AddHandler(UIElement.PointerWheelChangedEvent,
                new PointerEventHandler(Scroller_PointerWheelChanged), true);

            // 触摸屏左右滑动同样会被 ScrollViewer 标记为 Handled，普通 handler 收不到。
            // 整条 manipulation 链路都用 handledEventsToo 注册，便于确认事件在哪一步丢失。
            Scroller.AddHandler(UIElement.ManipulationStartingEvent,
                new ManipulationStartingEventHandler(Scroller_ManipulationStarting), true);
            Scroller.AddHandler(UIElement.ManipulationStartedEvent,
                new ManipulationStartedEventHandler(Scroller_ManipulationStarted), true);
            Scroller.AddHandler(UIElement.ManipulationDeltaEvent,
                new ManipulationDeltaEventHandler(Scroller_ManipulationDelta), true);
            Scroller.AddHandler(UIElement.ManipulationCompletedEvent,
                new ManipulationCompletedEventHandler(Scroller_ManipulationCompleted), true);

            // 触摸滑动改走 Pointer 事件：ScrollViewer 会把 manipulation 吃掉，但 Pointer 可用。
            Scroller.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler(Scroller_PointerPressed), true);
            Scroller.AddHandler(UIElement.PointerMovedEvent,
                new PointerEventHandler(Scroller_PointerMoved), true);
            Scroller.AddHandler(UIElement.PointerReleasedEvent,
                new PointerEventHandler(Scroller_PointerReleased), true);
            Scroller.AddHandler(UIElement.PointerCanceledEvent,
                new PointerEventHandler(Scroller_PointerReleased), true);
        }

        private void TouchOverlay_ManipulationStarting(object sender, ManipulationStartingRoutedEventArgs e)
        {
            _touchDeltaLogCount = 0;
            _pinchStartZoom = CurrentZoomFactor;
            _pinchActive = false;
            e.Handled = true;
            DebugLog.Write("TOUCH", $"Overlay starting mode={TouchOverlay.ManipulationMode} zoom={_pinchStartZoom:F3}");
        }

        private void TouchOverlay_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
        {
            DebugLog.Write("TOUCH", $"Overlay started device={e.PointerDeviceType} " +
                $"pos=({e.Position.X:F0},{e.Position.Y:F0})");
        }

        private void TouchOverlay_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            double scale = e.Cumulative.Scale;
            if (!_pinchActive && Math.Abs(scale - 1.0) > 0.02)
            {
                _pinchActive = true;
            }

            if (_pinchActive)
            {
                // 双指捏合：以手势中心为锚点缩放，Scale 是相对手势开始时的累计倍率。
                float target = Math.Max(Scroller.MinZoomFactor,
                    Math.Min(Scroller.MaxZoomFactor, (float)(_pinchStartZoom * scale)));
                ZoomAt(e.Position, target / CurrentZoomFactor);
                if (_touchDeltaLogCount++ < 6)
                {
                    DebugLog.Write("TOUCH", $"Overlay pinch scale={scale:F3} target={target:F3} " +
                        $"center=({e.Position.X:F0},{e.Position.Y:F0})");
                }
                e.Handled = true;
                return;
            }

            if (_touchDeltaLogCount++ < 6)
            {
                DebugLog.Write("TOUCH", $"Overlay delta dx={e.Cumulative.Translation.X:F0} " +
                    $"dy={e.Cumulative.Translation.Y:F0}");
            }
        }

        private void TouchOverlay_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            double dx = e.Cumulative.Translation.X;
            double dy = e.Cumulative.Translation.Y;
            DebugLog.Write("TOUCH", $"Overlay completed device={e.PointerDeviceType} dx={dx:F0} dy={dy:F0} pinch={_pinchActive}");

            if (!_pinchActive && e.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Touch
                && Math.Abs(dx) > 70 && Math.Abs(dx) > Math.Abs(dy) * 1.3)
            {
                if (dx < 0) SwipeNextRequested?.Invoke(this, EventArgs.Empty);
                else SwipePreviousRequested?.Invoke(this, EventArgs.Empty);
            }
            _pinchActive = false;
            e.Handled = true;
        }

        private void TouchOverlay_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            Scroller_DoubleTapped(sender, e);
        }

        private void TouchOverlay_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            Scroller_PointerWheelChanged(sender, e);
        }

        private int _touchDeltaLogCount;
        private float _pinchStartZoom = 1f;
        private bool _pinchActive;

        private void Scroller_ManipulationStarting(object sender, ManipulationStartingRoutedEventArgs e)
        {
            _touchDeltaLogCount = 0;
            DebugLog.Write("TOUCH", $"ImageViewer starting " +
                $"mode={Scroller.ManipulationMode} fit={IsAtFitZoom} zoom={CurrentZoomFactor:F3}");
        }

        private void Scroller_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
        {
            DebugLog.Write("TOUCH", $"ImageViewer started device={e.PointerDeviceType} " +
                $"pos=({e.Position.X:F0},{e.Position.Y:F0})");
        }

        private void Scroller_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (_touchDeltaLogCount++ < 6)
            {
                DebugLog.Write("TOUCH", $"ImageViewer delta device={e.PointerDeviceType} " +
                    $"x={e.Cumulative.Translation.X:F0} y={e.Cumulative.Translation.Y:F0} " +
                    $"isInertial={e.IsInertial}");
            }
        }

        private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is ImageViewer viewer))
            {
                return;
            }

            viewer._rotationStoryboard?.Stop();
            viewer._imageTransform.Rotation = viewer.ImageRotation;
            viewer._currentRotation = viewer.ImageRotation;
            viewer.TheImage.Source = e.NewValue as BitmapImage;

            if (viewer.IsPlaceholder)
            {
                // 低清占位：不隐藏、不淡入，高清到达后再走正常流程，避免两次缩放跳变。
                viewer._pendingFit = true;
                viewer._pendingFadeIn = false;
                viewer._fadeInTimer.Stop();
                viewer._lastFitZoom = -1f;
                viewer.ImageChanged?.Invoke(viewer, EventArgs.Empty);
                viewer._fitRetryTimer.Stop();
                viewer._fitRetryTimer.Start();
                return;
            }

            if (!UwpCompat.HasContractV2)
            {
                // 10240：ChangeView 三参动画不可关闭，先隐藏并在动画结束后淡入。
                viewer.TheImage.Opacity = 0;
                viewer._pendingFadeIn = false;
                viewer._fadeInTimer.Stop();
                viewer.LoadingRing.Visibility = Visibility.Visible;
                viewer.LoadingRing.IsActive = true;
            }

            viewer._pendingFit = true;
            viewer._lastFitZoom = -1f;
            viewer.ImageChanged?.Invoke(viewer, EventArgs.Empty);
            viewer._fitRetryTimer.Stop();
            viewer._fitRetryTimer.Start();
        }

        private static void OnTransformChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ImageViewer viewer)
            {
                viewer.ApplyTransform();
            }
        }

        private void ApplyTransform()
        {
            _imageTransform.ScaleX = FlipH;
            _imageTransform.ScaleY = FlipV;
            _rotationStoryboard?.Stop();

            var animation = new DoubleAnimation
            {
                From = _currentRotation,
                To = ImageRotation,
                Duration = TimeSpan.FromMilliseconds(200)
            };
            Storyboard.SetTarget(animation, _imageTransform);
            Storyboard.SetTargetProperty(animation, "Rotation");

            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            _rotationStoryboard = storyboard;
            _currentRotation = ImageRotation;
            storyboard.Begin();
        }

        private void TheImage_ImageOpened(object sender, RoutedEventArgs e)
        {
            _pendingFit = true;
            // ImageOpened 可能晚于最后一次 SizeChanged：这里必须重新启动重试，
            // 否则会保留按旧图（缩略图）尺寸算出的缩放/滚动位置。
            _fitRetryTimer.Stop();
            _fitRetryTimer.Start();
        }

        /// <summary>
        /// 视口尺寸变化（灯箱打开、胶片条/标题栏出现、窗口缩放）后重新适应窗口。
        /// 否则会沿用旧视口算出的 ZoomFactor，图片看起来贴在角落而不是居中。
        /// </summary>
        private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (Scroller.ViewportWidth <= 0 || Scroller.ViewportHeight <= 0)
            {
                return;
            }

            if (_pendingFit)
            {
                if (TryFit())
                {
                    _pendingFit = false;
                    _fitRetryTimer.Stop();
                    if (!UwpCompat.HasContractV2)
                    {
                        RequestFadeIn();
                    }
                }
            }
            else if (IsAtFitZoom)
            {
                FitToWindow();
            }
        }

        private void TheImage_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_pendingFit && TryFit())
            {
                _pendingFit = false;
                if (!UwpCompat.HasContractV2)
                {
                    RequestFadeIn();
                }
            }
        }

        private void OnFitRetryTick(object sender, object e)
        {
            if (!_pendingFit)
            {
                _fitRetryTimer.Stop();
                return;
            }

            if (TryFit())
            {
                _pendingFit = false;
                _fitRetryTimer.Stop();
                if (!UwpCompat.HasContractV2)
                {
                    RequestFadeIn();
                }
            }
        }

        private void RequestFadeIn()
        {
            _pendingFadeIn = true;
            _fadeInTimer.Stop();
            _fadeInTimer.Start();
        }

        private void OnFadeInTimerTick(object sender, object e)
        {
            _fadeInTimer.Stop();
            if (_pendingFadeIn)
            {
                _pendingFadeIn = false;
                LoadingRing.Visibility = Visibility.Collapsed;
                LoadingRing.IsActive = false;
                FadeIn();
            }
        }

        /// <summary>换图过渡动画：Fade / Zoom / Pan / Flicker。</summary>
        public void FadeIn(string transition = null)
        {
            string kind = string.IsNullOrEmpty(transition)
                ? PhotoViewerSettings.Transition : transition;

            _fadeStoryboard?.Stop();
            var storyboard = new Storyboard();

            void Add(string property, double from, double to, double milliseconds, DependencyObject target = null)
            {
                var animation = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = TimeSpan.FromMilliseconds(milliseconds)
                };
                Storyboard.SetTarget(animation, target ?? (DependencyObject)TheImage);
                Storyboard.SetTargetProperty(animation, property);
                storyboard.Children.Add(animation);
            }

            switch (kind)
            {
                case "Zoom":
                    _transitionScale.ScaleX = _transitionScale.ScaleY = 1.08;
                    Add("Opacity", 0, 1, 220);
                    Add("ScaleX", 1.08, 1, 220, _transitionScale);
                    Add("ScaleY", 1.08, 1, 220, _transitionScale);
                    break;
                case "Pan":
                    _transitionTranslate.X = 48;
                    Add("Opacity", 0, 1, 220);
                    Add("X", 48, 0, 220, _transitionTranslate);
                    break;
                case "Flicker":
                    _transitionScale.ScaleX = _transitionScale.ScaleY = 1.02;
                    Add("Opacity", 0, 0.3, 80);
                    Add("Opacity", 0.3, 1, 135);
                    Add("ScaleX", 1.02, 1, 235, _transitionScale);
                    Add("ScaleY", 1.02, 1, 235, _transitionScale);
                    break;
                default:
                    Add("Opacity", 0, 1, 160);
                    break;
            }

            _fadeStoryboard = storyboard;
            _fadeStoryboard.Begin();
        }

        private bool TryFit()
        {
            if (!(TheImage.Source is BitmapImage bitmap)
                || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                return false;
            }
            if (TheImage.ActualWidth <= 0 || TheImage.ActualHeight <= 0)
            {
                return false;
            }
            if (Scroller.ViewportWidth <= 0 || Scroller.ViewportHeight <= 0)
            {
                return false;
            }

            FitToWindow();
            return true;
        }

        /// <summary>适应窗口：按布局尺寸（含旋转）计算缩放，整图恰好放入视口。</summary>
        public void FitToWindow()
        {
            if (!(TheImage.Source is BitmapImage bitmap)
                || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                return;
            }

            double width = TheImage.ActualWidth;
            double height = TheImage.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            double rotation = ImageRotation % 360;
            if (rotation < 0)
            {
                rotation += 360;
            }
            if (Math.Abs(rotation - 90) < 0.5 || Math.Abs(rotation - 270) < 0.5)
            {
                double swap = width;
                width = height;
                height = swap;
            }

            double viewportWidth = Scroller.ViewportWidth;
            double viewportHeight = Scroller.ViewportHeight;
            if (viewportWidth <= 0 || viewportHeight <= 0)
            {
                return;
            }

            float fit = (float)Math.Min(viewportWidth / width, viewportHeight / height);
            fit = Math.Max(Scroller.MinZoomFactor, Math.Min(Scroller.MaxZoomFactor, fit));
            _lastFitZoom = fit;

            // 适应窗口时显式把滚动位置归零：只改 ZoomFactor 会保留上一张图片的
            // 滚动偏移，新图片可能停在非中心位置。
            ChangeView(fit, 0, 0);
            UpdateTouchOverlay();
            LoadingRing.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = false;
            TheImage.Opacity = UwpCompat.HasContractV2 ? 1 : TheImage.Opacity;
        }

        private void ChangeView(float zoom, double? offsetX = null, double? offsetY = null)
        {
            _targetZoom = zoom;
            _lastZoomRequestTicks = Environment.TickCount;
            if (offsetX.HasValue) _lastOffsetX = offsetX.Value;
            if (offsetY.HasValue) _lastOffsetY = offsetY.Value;
            _suppressViewChange = true;
            if (UwpCompat.HasContractV2)
            {
                Scroller.ChangeView(offsetX, offsetY, zoom, true);
            }
            else
            {
                Scroller.ChangeView(offsetX, offsetY, zoom);
            }
            _suppressViewChange = false;
            ZoomFactorChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ResetView()
        {
            _lastFitZoom = -1f;
            _pendingFit = true;
            _fitRetryTimer.Stop();
            _fitRetryTimer.Start();
            TryFit();
        }

        public void SetZoomFactor(float zoom)
        {
            float clamped = Math.Max(Scroller.MinZoomFactor, Math.Min(Scroller.MaxZoomFactor, zoom));
            ChangeView(clamped);
            ShowZoomBadge();
        }

        private void Scroller_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            Point position = e.GetPosition(Scroller);
            float target = IsAtFitZoom || _lastFitZoom <= 0
                ? DoubleTapZoomTarget
                : _lastFitZoom;
            ZoomAt(position, target / CurrentZoomFactor);
            e.Handled = true;
            DoubleTappedOccurred?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 触摸滑动 / 鼠标拖动翻页：仅在适应窗口时触发，放大后拖动仍然用于平移画面。
        /// </summary>
        private void Scroller_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            double logDx = e.Cumulative.Translation.X;
            double logDy = e.Cumulative.Translation.Y;
            DebugLog.Write("TOUCH", $"ImageViewer completed device={e.PointerDeviceType} " +
                $"dx={logDx:F0} dy={logDy:F0} vx={e.Velocities.Linear.X:F2} " +
                $"fit={IsAtFitZoom} lastFit={_lastFitZoom:F3} zoom={CurrentZoomFactor:F3}");

            // 只让触摸屏单指左右滑切图；触摸板仍按滚轮模式设置处理。
            if (e.PointerDeviceType != Windows.Devices.Input.PointerDeviceType.Touch)
            {
                return;
            }
            if (!IsAtFitZoom || _lastFitZoom <= 0)
            {
                return;
            }

            double dx = e.Cumulative.Translation.X;
            double dy = e.Cumulative.Translation.Y;
            // UWP 的速度字段叫 Linear（Point，DIP/毫秒），Cumulative / Velocities 都是结构体。
            double vx = e.Velocities.Linear.X;
            bool horizontal = Math.Abs(dx) >= Math.Abs(dy) * 1.3;
            bool dragged = Math.Abs(dx) > 70 && horizontal;
            bool flicked = Math.Abs(vx) > 1.4 && Math.Abs(dx) > 20 && horizontal;

            DebugLog.Write("TOUCH", $"swipe dx={dx:F0} dy={dy:F0} vx={vx:F2} " +
                $"dragged={dragged} flicked={flicked} zoom={CurrentZoomFactor:F3}");

            if (!dragged && !flicked)
            {
                return;
            }

            if (dx < 0)
            {
                SwipeNextRequested?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                SwipePreviousRequested?.Invoke(this, EventArgs.Empty);
            }
            e.Handled = true;
        }

        private void Scroller_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(Scroller);
            if (point.PointerDevice.PointerDeviceType != Windows.Devices.Input.PointerDeviceType.Mouse)
            {
                return;
            }

            int delta = point.Properties.MouseWheelDelta;
            if (delta == 0)
            {
                return;
            }

            string mode = PhotoViewerSettings.MouseWheelMode;
            // handledEventsToo 下 ScrollViewer 可能已经先滚过屏，这里读到的是滚动后的值。
            double preX = Scroller.HorizontalOffset;
            double preY = Scroller.VerticalOffset;
            DebugLog.Write("WHEEL", $"ImageViewer mode={mode} delta={delta} " +
                $"target={CurrentZoomFactor:F3} actual={Scroller.ZoomFactor:F3} " +
                $"offset=({preX:F0},{preY:F0}) last=({_lastOffsetX:F0},{_lastOffsetY:F0})");

            if (mode == "SwitchPhoto")
            {
                // 触控板惯性会产生大量 wheel 事件，做简单节流，避免一次滚动翻很多张。
                if (Environment.TickCount - _lastWheelSwitchTicks < 180)
                {
                    e.Handled = true;
                    return;
                }
                _lastWheelSwitchTicks = Environment.TickCount;
                if (delta > 0)
                {
                    WheelPreviousRequested?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    WheelNextRequested?.Invoke(this, EventArgs.Empty);
                }
                DebugLog.Write("WHEEL", $"ImageViewer switch photo delta={delta}");
                e.Handled = true;
                return;
            }

            if (mode == "Scroll")
            {
                bool shift = Window.Current.CoreWindow.GetKeyState(VirtualKey.Shift) == CoreVirtualKeyStates.Down;
                double amount = delta > 0 ? -64 : 64;
                bool defaultScrolled = Math.Abs(preX - _lastOffsetX) > 0.5 || Math.Abs(preY - _lastOffsetY) > 0.5;
                if (shift)
                {
                    // 默认纵向滚动由 ScrollViewer 做了，这里改为横向并把纵向还原。
                    double maxX = Math.Max(0, Scroller.ExtentWidth - Scroller.ViewportWidth);
                    ChangeView(CurrentZoomFactor,
                        Clamp(_lastOffsetX + amount, 0, maxX), _lastOffsetY);
                }
                else if (!defaultScrolled)
                {
                    // 内容还不需要滚动时由我们自己滚，避免完全没反应。
                    double maxY = Math.Max(0, Scroller.ExtentHeight - Scroller.ViewportHeight);
                    ChangeView(CurrentZoomFactor, null,
                        Clamp(_lastOffsetY + amount, 0, maxY));
                }
                else
                {
                    _lastOffsetX = preX;
                    _lastOffsetY = preY;
                }
                e.Handled = true;
                return;
            }

            // 滚轮缩放。不要调用 CancelDirectManipulations：它会取消刚发出的 ChangeView，
            // 导致目标缩放一路变化而实际缩放卡住不动。
            var control = Window.Current.CoreWindow.GetKeyState(VirtualKey.Control);
            bool fast = control == CoreVirtualKeyStates.Down;
            // 按 delta 大小缩放步长：一个标准滚轮格（120）约 1.15 倍，触控板小增量更平滑。
            double exponent = delta / 120.0 * (fast ? 2.0 : 1.0);
            float step = (float)Math.Pow(WheelZoomStep, exponent);
            Point position = point.Position;
            ZoomAt(position, step);
            DebugLog.Write("WHEEL", $"ImageViewer requested zoom={CurrentZoomFactor:F3} step={step:F3}");
            e.Handled = true;
        }

        private static double Clamp(double value, double min, double max)
        {
            return Math.Max(min, Math.Min(max, value));
        }

        private bool IsMousePointer(PointerRoutedEventArgs e)
        {
            return e.GetCurrentPoint(Scroller).PointerDevice.PointerDeviceType
                == Windows.Devices.Input.PointerDeviceType.Mouse;
        }

        private void Scroller_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(Scroller);
            bool touch = point.PointerDevice.PointerDeviceType
                == Windows.Devices.Input.PointerDeviceType.Touch;
            DebugLog.Write("TOUCH", $"ImageViewer pressed device={point.PointerDevice.PointerDeviceType} " +
                $"id={e.Pointer.PointerId} fit={IsAtFitZoom} zoom={CurrentZoomFactor:F3}");

            if (touch && IsAtFitZoom)
            {
                // 适应窗口时用 Pointer 自己判定左右滑动，不依赖被 ScrollViewer 吃掉的 manipulation。
                _touchSwipePointerId = e.Pointer.PointerId;
                _touchSwipeStart = point.Position;
                _touchSwipeHorizontal = false;
                _touchDeltaLogCount = 0;
                // 关掉 ScrollViewer 的手势处理，否则 Direct Manipulation 会在按下后
                // 立刻吞掉后续 Pointer / Manipulation 事件。
                Scroller.ManipulationMode = ManipulationModes.None;
                DebugLog.Write("TOUCH", $"ImageViewer touch mode -> None");
                Scroller.CapturePointer(e.Pointer);
                e.Handled = true;
                return;
            }

            // 适应窗口时没有可平移的内容，保留双击缩放；放大后才接管鼠标拖动。
            if (!IsMousePointer(e) || IsAtFitZoom)
            {
                return;
            }
            if (!point.Properties.IsLeftButtonPressed)
            {
                return;
            }

            _panPointerId = e.Pointer.PointerId;
            _panStart = point.Position;
            _panStartX = Scroller.HorizontalOffset;
            _panStartY = Scroller.VerticalOffset;
            _panMoved = false;
            Scroller.CapturePointer(e.Pointer);
        }

        private void Scroller_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_touchSwipePointerId == e.Pointer.PointerId)
            {
                Point touchPoint = e.GetCurrentPoint(Scroller).Position;
                double tx = touchPoint.X - _touchSwipeStart.X;
                double ty = touchPoint.Y - _touchSwipeStart.Y;
                if (Math.Abs(tx) > 12 && Math.Abs(tx) > Math.Abs(ty) * 1.2)
                {
                    _touchSwipeHorizontal = true;
                }
                if (_touchDeltaLogCount++ < 6)
                {
                    DebugLog.Write("TOUCH", $"ImageViewer pointer move dx={tx:F0} dy={ty:F0} horizontal={_touchSwipeHorizontal}");
                }
                e.Handled = true;
                return;
            }

            if (_panPointerId != e.Pointer.PointerId)
            {
                return;
            }

            Point current = e.GetCurrentPoint(Scroller).Position;
            double dx = current.X - _panStart.X;
            double dy = current.Y - _panStart.Y;
            if (!_panMoved && Math.Abs(dx) + Math.Abs(dy) < 3)
            {
                return;
            }
            _panMoved = true;

            double maxX = Math.Max(0, Scroller.ExtentWidth - Scroller.ViewportWidth);
            double maxY = Math.Max(0, Scroller.ExtentHeight - Scroller.ViewportHeight);
            ChangeView(CurrentZoomFactor,
                Clamp(_panStartX - dx, 0, maxX),
                Clamp(_panStartY - dy, 0, maxY));
            e.Handled = true;
        }

        private void Scroller_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_touchSwipePointerId == e.Pointer.PointerId)
            {
                Point touchPoint = e.GetCurrentPoint(Scroller).Position;
                double dx = touchPoint.X - _touchSwipeStart.X;
                double dy = touchPoint.Y - _touchSwipeStart.Y;
                bool touchCaptured = false;
                foreach (var capturedPointer in Scroller.PointerCaptures)
                {
                    if (capturedPointer.PointerId == e.Pointer.PointerId)
                    {
                        touchCaptured = true;
                        break;
                    }
                }
                if (touchCaptured)
                {
                    Scroller.ReleasePointerCapture(e.Pointer);
                }
                _touchSwipePointerId = uint.MaxValue;
                _touchSwipeHorizontal = false;
                Scroller.ManipulationMode = ManipulationModes.All;
                DebugLog.Write("TOUCH", $"ImageViewer touch mode -> All");

                bool horizontal = Math.Abs(dx) > 70 && Math.Abs(dx) > Math.Abs(dy) * 1.3;
                DebugLog.Write("TOUCH", $"ImageViewer pointer release dx={dx:F0} dy={dy:F0} horizontal={horizontal}");
                if (horizontal)
                {
                    if (dx < 0)
                    {
                        SwipeNextRequested?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        SwipePreviousRequested?.Invoke(this, EventArgs.Empty);
                    }
                }
                e.Handled = true;
                return;
            }

            if (_panPointerId != e.Pointer.PointerId)
            {
                return;
            }
            _panPointerId = uint.MaxValue;
            bool captured = false;
            foreach (var capturedPointer in Scroller.PointerCaptures)
            {
                if (capturedPointer.PointerId == e.Pointer.PointerId)
                {
                    captured = true;
                    break;
                }
            }
            if (captured)
            {
                Scroller.ReleasePointerCapture(e.Pointer);
            }
        }

        public void ZoomAt(Point center, float factor)
        {
            float oldZoom = CurrentZoomFactor;
            float zoom = Math.Max(Scroller.MinZoomFactor,
                Math.Min(Scroller.MaxZoomFactor, oldZoom * factor));
            if (Math.Abs(zoom - oldZoom) < 0.0001f || oldZoom <= 0)
            {
                return;
            }

            double viewportW = Scroller.ViewportWidth;
            double viewportH = Scroller.ViewportHeight;
            double imageW = TheImage.ActualWidth;
            double imageH = TheImage.ActualHeight;

            // 指针下的图片像素在缩放后保持不动。
            double leftOld = (viewportW - imageW * oldZoom) / 2 - _lastOffsetX;
            double topOld = (viewportH - imageH * oldZoom) / 2 - _lastOffsetY;
            double relX = (center.X - leftOld) / oldZoom;
            double relY = (center.Y - topOld) / oldZoom;

            double newW = imageW * zoom;
            double newH = imageH * zoom;
            double leftNew = center.X - relX * zoom;
            double topNew = center.Y - relY * zoom;
            double offsetX = (viewportW - newW) / 2 - leftNew;
            double offsetY = (viewportH - newH) / 2 - topNew;

            offsetX = Math.Max(0, Math.Min(offsetX, Math.Max(0, newW - viewportW)));
            offsetY = Math.Max(0, Math.Min(offsetY, Math.Max(0, newH - viewportH)));
            ChangeView(zoom, offsetX, offsetY);
            ShowZoomBadge();
        }

        private void Scroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            float zoom = Scroller.ZoomFactor;
            if (!e.IsIntermediate && Environment.TickCount - _lastZoomRequestTicks > 250)
            {
                // 连续滚轮期间不拿滞后的实际值覆盖目标值；请求结束后再同步
                // 捏合 / 被限制到上下限等外部变化，以及鼠标拖动产生的偏移。
                _targetZoom = zoom;
                _lastOffsetX = Scroller.HorizontalOffset;
                _lastOffsetY = Scroller.VerticalOffset;
                UpdateTouchOverlay();
            }
            if ((e.IsIntermediate || !IsAtFitZoom) && Math.Abs(zoom - _lastBadgeZoom) > 0.005f)
            {
                _lastBadgeZoom = zoom;
                ShowZoomBadge();
            }

            if (_pendingFadeIn && !e.IsIntermediate)
            {
                _pendingFadeIn = false;
                _fadeInTimer.Stop();
                LoadingRing.Visibility = Visibility.Collapsed;
                LoadingRing.IsActive = false;
                FadeIn();
            }
            else if (_pendingFadeIn && e.IsIntermediate)
            {
                _fadeInTimer.Stop();
                _fadeInTimer.Start();
            }

            if (!_suppressViewChange && !e.IsIntermediate)
            {
                ZoomFactorChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void OnBadgeTimerTick(object sender, object e)
        {
            _zoomBadgeTimer?.Stop();
            _zoomBadgeFade.Stop();
            _zoomBadgeFade.Children.Clear();
            var animation = new DoubleAnimation
            {
                From = ZoomBadge.Opacity,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(250)
            };
            Storyboard.SetTarget(animation, ZoomBadge);
            Storyboard.SetTargetProperty(animation, "Opacity");
            _zoomBadgeFade.Children.Add(animation);
            _zoomBadgeFade.Begin();
        }

        private void ShowZoomBadge()
        {
            if (_zoomBadgeTimer == null)
            {
                _zoomBadgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                _zoomBadgeTimer.Tick += OnBadgeTimerTick;
            }

            ZoomText.Text = string.Format("{0:0}%", CurrentZoomFactor * 100);
            ZoomBadge.Visibility = Visibility.Visible;
            ZoomBadge.Opacity = 1;
            _zoomBadgeFade.Stop();
            _zoomBadgeTimer.Stop();
            _zoomBadgeTimer.Start();
        }
    }
}
