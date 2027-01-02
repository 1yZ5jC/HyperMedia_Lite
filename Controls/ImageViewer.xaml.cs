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
        /// <summary>适应窗口翻页、放大后越过边缘继续拖动切图的距离阈值（DIP）。</summary>
        private const double SwipeThreshold = 72;
        /// <summary>放大后键盘方向键单次平移距离（DIP）。</summary>
        public const double KeyboardPanStep = 64;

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

        /// <summary>当前是否已放大到超出适应窗口（用于切换“平移 + 边缘越界切图”模式）。</summary>
        public bool IsZoomedIn => _lastFitZoom > 0
            ? CurrentZoomFactor > _lastFitZoom + 0.01f
            : Scroller.ZoomFactor > 1.01f;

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

        // 换图过渡：上一张定格画面的翻转/旋转、相对缩放（当前 ZoomFactor / 适应缩放）、滚动偏移。
        private readonly CompositeTransform _previousBaseTransform = new CompositeTransform();
        private readonly ScaleTransform _previousScale = new ScaleTransform();
        private readonly TranslateTransform _previousTranslate = new TranslateTransform();
        private readonly TransformGroup _previousTransformGroup = new TransformGroup();
        private Storyboard _switchStoryboard;
        private bool _hasPreviousSnapshot;
        private bool _imageSwitchActive;
        private bool _switchAnimationPending;
        private bool _switchAnimationRunning;
        private int _switchDirection = 1;

        private Storyboard _fadeStoryboard;
        private Storyboard _rotationStoryboard;
        private bool _pendingFit;
        private bool _pendingFadeIn;
        private readonly DispatcherTimer _fitRetryTimer;
        private readonly DispatcherTimer _fadeInTimer;
        private DispatcherTimer _zoomBadgeTimer;
        private float _lastBadgeZoom = -1f;
        private readonly Storyboard _zoomBadgeFade = new Storyboard();

        // 鼠标 / 触摸拖动平移放大后的图片。
        private uint _panPointerId = uint.MaxValue;
        private UIElement _panCaptureOwner;
        private Point _panStart;
        private double _panStartX;
        private double _panStartY;
        private bool _panMoved;

        // 触摸单指手势：记录起止滚动偏移；放大后到边缘再多拖动一段距离才切图。
        private double _touchPanStartOffsetX;
        private double _touchPanStartOffsetY;
        private bool _touchPanSwitched;

        public ImageViewer()
        {
            InitializeComponent();

            _transitionGroup.Children.Add(_imageTransform);
            _transitionGroup.Children.Add(_transitionScale);
            _transitionGroup.Children.Add(_transitionTranslate);
            TheImage.RenderTransform = _transitionGroup;
            TheImage.RenderTransformOrigin = new Point(0.5, 0.5);

            _previousTransformGroup.Children.Add(_previousBaseTransform);
            _previousTransformGroup.Children.Add(_previousScale);
            _previousTransformGroup.Children.Add(_previousTranslate);
            PreviousImage.RenderTransform = _previousTransformGroup;
            PreviousImage.RenderTransformOrigin = new Point(0.5, 0.5);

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

            // 鼠标拖动平移走 Pointer 事件（触摸由始终可见的 TouchOverlay 统一处理）。
            Scroller.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler(Scroller_PointerPressed), true);
            Scroller.AddHandler(UIElement.PointerMovedEvent,
                new PointerEventHandler(Scroller_PointerMoved), true);
            Scroller.AddHandler(UIElement.PointerReleasedEvent,
                new PointerEventHandler(Scroller_PointerReleased), true);
            Scroller.AddHandler(UIElement.PointerCanceledEvent,
                new PointerEventHandler(Scroller_PointerReleased), true);
        }

        private void ClipRoot_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ClipRect.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        }

        private void TouchOverlay_ManipulationStarting(object sender, ManipulationStartingRoutedEventArgs e)
        {
            _touchDeltaLogCount = 0;
            _pinchStartZoom = CurrentZoomFactor;
            _pinchActive = false;
            _touchPanSwitched = false;
            _touchPanStartOffsetX = Scroller.HorizontalOffset;
            _touchPanStartOffsetY = Scroller.VerticalOffset;
            // 这里不标记 Handled：否则会抑制同一元素上的 DoubleTapped 识别。
            DebugLog.Write("TOUCH", $"Overlay starting mode={TouchOverlay.ManipulationMode} zoom={_pinchStartZoom:F3} " +
                $"offset=({_touchPanStartOffsetX:F0},{_touchPanStartOffsetY:F0})");
        }

        private void TouchOverlay_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
        {
            DebugLog.Write("TOUCH", $"Overlay started device={e.PointerDeviceType} " +
                $"pos=({e.Position.X:F0},{e.Position.Y:F0})");
        }

        private void TouchOverlay_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (e.PointerDeviceType != Windows.Devices.Input.PointerDeviceType.Touch)
            {
                return;
            }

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

            if (_touchPanSwitched)
            {
                // 已触发切图，忽略同一次手势的剩余位移，避免连续翻页。
                e.Handled = true;
                return;
            }

            if (IsZoomedIn)
            {
                // 放大后：单指拖动平移画面；到左右边缘后继续拖动超过阈值才切图。
                ApplyZoomedTouchPan(e.Cumulative.Translation.X, e.Cumulative.Translation.Y);
                TryEdgeSwipe(e.Cumulative.Translation.X, e.Cumulative.Translation.Y);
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
            DebugLog.Write("TOUCH", $"Overlay completed device={e.PointerDeviceType} dx={dx:F0} dy={dy:F0} " +
                $"pinch={_pinchActive} switched={_touchPanSwitched} zoomed={IsZoomedIn}");

            if (e.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Touch
                && !_pinchActive && !_touchPanSwitched)
            {
                bool horizontal = Math.Abs(dx) > SwipeThreshold && Math.Abs(dx) > Math.Abs(dy) * 1.3;
                if (IsZoomedIn)
                {
                    // 放大状态下 Delta 中未触发时补判一次（例如快速拖动后直接抬手）。
                    if (horizontal)
                    {
                        TryEdgeSwipe(dx, dy);
                    }
                }
                else if (horizontal)
                {
                    // 适应窗口：整图可见，直接按滑动方向切换。
                    if (dx < 0) SwipeNextRequested?.Invoke(this, EventArgs.Empty);
                    else SwipePreviousRequested?.Invoke(this, EventArgs.Empty);
                }
            }
            _pinchActive = false;
            _touchPanSwitched = false;
            e.Handled = true;
        }

        /// <summary>放大后按手指位移平移放大图（内容跟手，超出范围的部分夹在边缘）。</summary>
        private void ApplyZoomedTouchPan(double tx, double ty)
        {
            double maxX = Math.Max(0, Scroller.ExtentWidth - Scroller.ViewportWidth);
            double maxY = Math.Max(0, Scroller.ExtentHeight - Scroller.ViewportHeight);
            ChangeView(CurrentZoomFactor,
                Clamp(_touchPanStartOffsetX - tx, 0, maxX),
                Clamp(_touchPanStartOffsetY - ty, 0, maxY));
        }

        /// <summary>
        /// 图片已放大时用方向键平移画面。dx / dy 为本次请求的滚动偏移增量
        /// （正数向右 / 向下，负数向左 / 向上），超出范围时夹在边缘。
        /// 返回 false 表示未放大，或该方向已到达边缘、画面没有移动；
        /// 宿主可据此在左右方向到达边缘时切换上一张 / 下一张。
        /// </summary>
        public bool TryPanByKeyboard(double dx, double dy)
        {
            if (!IsZoomedIn)
            {
                return false;
            }

            double maxX = Math.Max(0, Scroller.ExtentWidth - Scroller.ViewportWidth);
            double maxY = Math.Max(0, Scroller.ExtentHeight - Scroller.ViewportHeight);
            // 以最后一次请求的偏移为基准：ChangeView 尚未完成时 Scroller 的偏移可能还是旧值，
            // 连续按键（按住自动重复）才不会丢步或卡在同一个位置。
            double baseX = Clamp(_lastOffsetX, 0, maxX);
            double baseY = Clamp(_lastOffsetY, 0, maxY);
            double targetX = Clamp(baseX + dx, 0, maxX);
            double targetY = Clamp(baseY + dy, 0, maxY);
            if (Math.Abs(targetX - baseX) < 0.5 && Math.Abs(targetY - baseY) < 0.5)
            {
                return false;
            }

            ChangeView(CurrentZoomFactor, targetX, targetY);
            return true;
        }

        /// <summary>
        /// 放大后已到达左 / 右边缘，继续朝该方向拖动超过 SwipeThreshold 才切换上一张 / 下一张。
        /// 返回 true 表示本次手势已经触发切图。
        /// </summary>
        private bool TryEdgeSwipe(double tx, double ty)
        {
            if (Math.Abs(tx) < SwipeThreshold || Math.Abs(tx) < Math.Abs(ty) * 1.2)
            {
                return false;
            }

            double maxX = Math.Max(0, Scroller.ExtentWidth - Scroller.ViewportWidth);
            double candidateX = _touchPanStartOffsetX - tx;
            if (candidateX > maxX + SwipeThreshold)
            {
                // 手指向左拖，画面已到右边缘并继续越界 → 下一张。
                _touchPanSwitched = true;
                DebugLog.Write("TOUCH", $"Edge swipe next overscroll={candidateX - maxX:F0} zoom={CurrentZoomFactor:F3}");
                SwipeNextRequested?.Invoke(this, EventArgs.Empty);
                return true;
            }
            if (candidateX < -SwipeThreshold)
            {
                // 手指向右拖，画面已到左边缘并继续越界 → 上一张。
                _touchPanSwitched = true;
                DebugLog.Write("TOUCH", $"Edge swipe previous overscroll={-candidateX:F0} zoom={CurrentZoomFactor:F3}");
                SwipePreviousRequested?.Invoke(this, EventArgs.Empty);
                return true;
            }
            return false;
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

        /// <summary>当前是否正在换图过渡（定格旧图 / 等待新图适应 / 播放动画）。</summary>
        public bool IsSwitchTransitionRunning =>
            _imageSwitchActive || _switchAnimationPending || _switchAnimationRunning;

        /// <summary>
        /// 开始切换图片：把当前画面定格到 PreviousImage 并暂时隐藏新图，
        /// 避免换源瞬间闪断；高清图加载完成后调用 PlayImageSwitch 播放过渡。
        /// </summary>
        public void BeginImageSwitch()
        {
            _switchAnimationPending = false;
            _imageSwitchActive = true;
            _pendingFadeIn = false;
            _fadeInTimer.Stop();
            _fadeStoryboard?.Stop();
            bool wasAnimating = _switchAnimationRunning;
            _switchStoryboard?.Stop();
            _switchStoryboard = null;
            _switchAnimationRunning = false;

            // 重置新图过渡基底；旧图定格层保持其快照变换。
            _transitionScale.ScaleX = _transitionScale.ScaleY = 1;
            _transitionTranslate.X = _transitionTranslate.Y = 0;

            if (wasAnimating)
            {
                // 上一段过渡还没播完又切图：先把它立即落定到新图，
                // 再把这张新图作为旧画面定格，避免回跳到更早的图片。
                TheImage.Opacity = 1;
                HidePreviousSnapshot();
            }
            else if (_hasPreviousSnapshot && PreviousImage.Visibility == Visibility.Visible)
            {
                // 上一次切图仍在加载：保留当前定格画面，不让占位缩略图闪回。
                TheImage.Opacity = 0;
                return;
            }

            if (TheImage.Source != null && TheImage.Opacity > 0.01 && _lastFitZoom > 0
                && TheImage.ActualWidth > 0 && TheImage.ActualHeight > 0)
            {
                // 把旧图连同当前缩放 / 平移 / 旋转 / 翻转一起复刻到覆盖层：
                // 覆盖层按 Stretch=Uniform 居中铺满视口，先绕中心放缩到当前 ZoomFactor，
                // 再平移；不能直接拿滚动偏移当平移量，需补偿居中缩放与 ScrollViewer
                // 放大后以左上角为原点滚动之间的差异，否则快照会显示成偏右下的区域。
                PreviousImage.Source = TheImage.Source;
                double zoom = Scroller.ZoomFactor > 0.001 ? Scroller.ZoomFactor : CurrentZoomFactor;
                double viewportW = Scroller.ViewportWidth;
                double viewportH = Scroller.ViewportHeight;
                double imageW = TheImage.ActualWidth;
                double imageH = TheImage.ActualHeight;
                double baseFit = viewportW > 0 && viewportH > 0
                    ? Math.Min(viewportW / imageW, viewportH / imageH)
                    : _lastFitZoom;
                double ratio = zoom > 0.001 && baseFit > 0.001 ? zoom / baseFit : 1;
                double contentW = imageW * zoom;
                double contentH = imageH * zoom;
                _previousBaseTransform.ScaleX = _imageTransform.ScaleX;
                _previousBaseTransform.ScaleY = _imageTransform.ScaleY;
                _previousBaseTransform.Rotation = _imageTransform.Rotation;
                _previousScale.ScaleX = _previousScale.ScaleY = ratio;
                _previousTranslate.X = Math.Max(0, (contentW - viewportW) / 2) - Scroller.HorizontalOffset;
                _previousTranslate.Y = Math.Max(0, (contentH - viewportH) / 2) - Scroller.VerticalOffset;
                PreviousImage.Opacity = 1;
                PreviousImage.Visibility = Visibility.Visible;
                _hasPreviousSnapshot = true;
            }
            TheImage.Opacity = 0;
        }

        /// <summary>
        /// 新图加载完成并换源后调用：等待适应窗口完成时播放切换过渡。
        /// direction：+1 下一张，-1 上一张（滑动过渡据此决定滑入 / 滑出方向）。
        /// </summary>
        public void PlayImageSwitch(int direction = 0)
        {
            _imageSwitchActive = true;
            _switchAnimationPending = true;
            _switchDirection = direction == 0 ? 1 : direction;
            ResetView();
        }

        /// <summary>取消本次切图过渡（加载失败或关闭灯箱），恢复当前画面并清除定格层。</summary>
        public void CancelImageSwitch()
        {
            _fadeStoryboard?.Stop();
            _switchStoryboard?.Stop();
            _switchStoryboard = null;
            _switchAnimationRunning = false;
            _switchAnimationPending = false;
            _imageSwitchActive = false;
            _pendingFadeIn = false;
            _fadeInTimer.Stop();
            _transitionScale.ScaleX = _transitionScale.ScaleY = 1;
            _transitionTranslate.X = _transitionTranslate.Y = 0;
            TheImage.Opacity = 1;
            HidePreviousSnapshot();
        }

        /// <summary>关闭灯箱时清空图片与过渡状态，避免下次打开时闪现上一张。</summary>
        public void ClearImage()
        {
            CancelImageSwitch();
            Source = null;
            _fitRetryTimer.Stop();
            _pendingFit = false;
            _lastFitZoom = -1f;
            _targetZoom = -1f;
            TheImage.Opacity = 1;
        }

        private void HidePreviousSnapshot()
        {
            _hasPreviousSnapshot = false;
            PreviousImage.Visibility = Visibility.Collapsed;
            PreviousImage.Source = null;
            PreviousImage.Opacity = 1;
            _previousTranslate.X = _previousTranslate.Y = 0;
            _previousScale.ScaleX = _previousScale.ScaleY = 1;
            _previousBaseTransform.ScaleX = 1;
            _previousBaseTransform.ScaleY = 1;
            _previousBaseTransform.Rotation = 0;
        }

        private void StartSwitchAnimation(int direction)
        {
            _switchAnimationPending = false;
            _imageSwitchActive = false;
            string kind = PhotoViewerSettings.Transition;
            if (string.IsNullOrEmpty(kind))
            {
                kind = "Fade";
            }

            _fadeStoryboard?.Stop();
            _switchStoryboard?.Stop();
            _switchStoryboard = null;
            _transitionScale.ScaleX = _transitionScale.ScaleY = 1;
            _transitionTranslate.X = _transitionTranslate.Y = 0;
            TheImage.Opacity = 0;
            bool hasPrevious = _hasPreviousSnapshot && PreviousImage.Visibility == Visibility.Visible;

            if (kind == "None")
            {
                TheImage.Opacity = 1;
                HidePreviousSnapshot();
                DebugLog.Write("PHOTO", "switch transition None");
                return;
            }

            var storyboard = new Storyboard();
            void Add(DependencyObject target, string property, double from, double to,
                double milliseconds, double delayMilliseconds = 0)
            {
                var animation = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = TimeSpan.FromMilliseconds(milliseconds),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                if (delayMilliseconds > 0)
                {
                    animation.BeginTime = TimeSpan.FromMilliseconds(delayMilliseconds);
                }
                Storyboard.SetTarget(animation, target);
                Storyboard.SetTargetProperty(animation, property);
                storyboard.Children.Add(animation);
            }

            double panOffset = Math.Max(48, Math.Min(120, Scroller.ViewportWidth * 0.16));

            // 上一张定格层的退出动画。
            if (hasPrevious)
            {
                switch (kind)
                {
                    case "Pan":
                        Add(PreviousImage, "Opacity", 1, 0, 200);
                        Add(_previousTranslate, "X", _previousTranslate.X,
                            _previousTranslate.X - direction * panOffset, 240);
                        break;
                    case "Zoom":
                        Add(PreviousImage, "Opacity", 1, 0, 240);
                        Add(_previousScale, "ScaleX", _previousScale.ScaleX, _previousScale.ScaleX * 1.04, 240);
                        Add(_previousScale, "ScaleY", _previousScale.ScaleY, _previousScale.ScaleY * 1.04, 240);
                        break;
                    case "Flicker":
                        Add(PreviousImage, "Opacity", 1, 0, 180);
                        break;
                    default:
                        Add(PreviousImage, "Opacity", 1, 0, 200);
                        break;
                }
            }

            // 新图的进入动画。
            switch (kind)
            {
                case "Zoom":
                    Add(TheImage, "Opacity", 0, 1, 220);
                    Add(_transitionScale, "ScaleX", 1.06, 1, 260);
                    Add(_transitionScale, "ScaleY", 1.06, 1, 260);
                    break;
                case "Pan":
                    double from = direction >= 0 ? panOffset : -panOffset;
                    Add(TheImage, "Opacity", 0, 1, 200);
                    Add(_transitionTranslate, "X", from, 0, 240);
                    break;
                case "Flicker":
                    Add(TheImage, "Opacity", 0, 0.35, 80);
                    Add(TheImage, "Opacity", 0.35, 1, 140, 80);
                    Add(_transitionScale, "ScaleX", 1.02, 1, 240);
                    Add(_transitionScale, "ScaleY", 1.02, 1, 240);
                    break;
                default:
                    Add(TheImage, "Opacity", 0, 1, 200);
                    break;
            }

            storyboard.Completed += (s, args) =>
            {
                if (!ReferenceEquals(_switchStoryboard, storyboard))
                {
                    return;
                }
                _switchAnimationRunning = false;
                _transitionScale.ScaleX = _transitionScale.ScaleY = 1;
                _transitionTranslate.X = _transitionTranslate.Y = 0;
                TheImage.Opacity = 1;
                HidePreviousSnapshot();
                DebugLog.Write("PHOTO", $"switch transition {kind} completed direction={direction} " +
                    $"hasPrevious={hasPrevious}");
            };

            _switchStoryboard = storyboard;
            _switchAnimationRunning = true;
            storyboard.Begin();
            DebugLog.Write("PHOTO", $"switch transition {kind} start direction={direction} " +
                $"hasPrevious={hasPrevious} zoom={CurrentZoomFactor:F3}");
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
            LoadingRing.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = false;
            if (_switchAnimationPending)
            {
                // 新图已适应窗口，此时才开始过渡，避免在缩放 / 定位完成前播放动画。
                StartSwitchAnimation(_switchDirection);
            }
            else if (!_imageSwitchActive)
            {
                TheImage.Opacity = UwpCompat.HasContractV2 ? 1 : TheImage.Opacity;
            }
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
            // 触摸由 TouchOverlay 的 Manipulation 事件统一处理；这里只接管鼠标拖动。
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
            _panCaptureOwner = (sender as UIElement) ?? Scroller;
            _panCaptureOwner.CapturePointer(e.Pointer);
            DebugLog.Write("TOUCH", $"ImageViewer mouse pan pressed id={e.Pointer.PointerId} " +
                $"fit={IsAtFitZoom} zoom={CurrentZoomFactor:F3}");
        }

        private void Scroller_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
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
            if (_panPointerId != e.Pointer.PointerId)
            {
                return;
            }
            _panPointerId = uint.MaxValue;
            ReleasePanCapture(e.Pointer.PointerId);
        }

        private void ReleasePanCapture(uint pointerId)
        {
            UIElement owner = _panCaptureOwner;
            _panCaptureOwner = null;
            if (owner == null)
            {
                return;
            }
            foreach (var capturedPointer in owner.PointerCaptures)
            {
                if (capturedPointer.PointerId == pointerId)
                {
                    owner.ReleasePointerCapture(capturedPointer);
                    break;
                }
            }
        }

        // TouchOverlay 始终显示，鼠标拖动 / 滚轮从覆盖层转发给 Scroller 同一套处理逻辑。
        private void TouchOverlay_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            Scroller_PointerPressed(sender, e);
        }

        private void TouchOverlay_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            Scroller_PointerMoved(sender, e);
        }

        private void TouchOverlay_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            Scroller_PointerReleased(sender, e);
        }

        private void TouchOverlay_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (_panPointerId == e.Pointer.PointerId)
            {
                _panPointerId = uint.MaxValue;
                _panCaptureOwner = null;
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
            }
            if ((e.IsIntermediate || !IsAtFitZoom) && Math.Abs(zoom - _lastBadgeZoom) > 0.005f)
            {
                _lastBadgeZoom = zoom;
                ShowZoomBadge();
            }

            // 触摸层始终显示；无需按缩放状态切换可见性。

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
