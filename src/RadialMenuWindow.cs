using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using PathShape = System.Windows.Shapes.Path;

namespace ShiftConvert
{
    internal sealed class RadialMenuWindow : Window
    {
        private const double CanvasWidth = 460.0;
        private const double CanvasHeight = 476.0;
        private const double CenterX = 230.0;
        private const double CenterY = 230.0;

        private const double BezelOuterR = 188.0;
        private const double BezelInnerR = 60.0;
        private const double PetalInnerR = 66.0;
        private const double PetalOuterR = 178.0;
        private const double PetalHalfGap = 3.8;
        private const double PetalCornerR = 15.0;

        private readonly WorkerClient _worker;
        private readonly AppSettings _settings;
        private readonly Action<ConversionHistoryItem> _onHistory;

        private readonly Canvas _rootCanvas;
        private readonly Grid _wheelContainer;
        private readonly ScaleTransform _wheelScale;
        private readonly Image _backdropImage;
        private readonly PathShape _bezelGlass;
        private readonly Border _centerPill;
        private readonly TextBlock _centerLabel;
        private readonly Ellipse _spinnerArc;
        private readonly RotateTransform _spinnerRotate;
        private readonly Border _statusPill;
        private readonly TextBlock _statusText;
        private readonly PathShape[] _petalPaths = new PathShape[8];
        private readonly TextBlock[] _petalLabels = new TextBlock[8];
        private readonly ScaleTransform[] _petalScales = new ScaleTransform[8];
        private readonly Geometry[] _petalGeometries = new Geometry[8];

        private string[] _currentPaths = new string[0];
        private string[] _targets = new string[8];
        private string _displayFileName = string.Empty;
        private string _sourceExt = string.Empty;
        private int _hoveredIndex = -1;
        private bool _isOpen;
        private bool _isConverting;
        private bool _isDragMode;
        private string _lastOutputPath;
        private readonly DispatcherTimer _closeTimer;
        private readonly DispatcherTimer _holdHoverTimer;
        private readonly DispatcherTimer _outsideClickTimer;
        private bool _prevAnyClickDown;

        private static readonly Brush DefaultPetalFill = CreateDefaultPetalBrush();
        private static readonly Brush HoverPetalFill = CreateHoverPetalBrush();
        private static readonly Brush DefaultPetalStroke = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255));
        private static readonly Brush HoverPetalStroke = new SolidColorBrush(Color.FromArgb(230, 255, 165, 130));
        private static readonly Brush DefaultTextBrush = new SolidColorBrush(Color.FromRgb(26, 26, 30));
        private static readonly Brush HoverTextBrush = Brushes.White;

        public bool IsMenuOpen { get { return _isOpen; } }

        static RadialMenuWindow()
        {
            DefaultPetalStroke.Freeze();
            HoverPetalStroke.Freeze();
            DefaultTextBrush.Freeze();
        }

        private static Brush CreateDefaultPetalBrush()
        {
            LinearGradientBrush b = new LinearGradientBrush();
            b.StartPoint = new Point(0.5, 0.0);
            b.EndPoint = new Point(0.5, 1.0);
            b.GradientStops.Add(new GradientStop(Color.FromArgb(165, 255, 252, 248), 0.0));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(128, 252, 244, 236), 1.0));
            b.Freeze();
            return b;
        }

        private static Brush CreateHoverPetalBrush()
        {
            LinearGradientBrush b = new LinearGradientBrush();
            b.StartPoint = new Point(0.5, 0.0);
            b.EndPoint = new Point(0.5, 1.0);
            b.GradientStops.Add(new GradientStop(Color.FromRgb(255, 84, 32), 0.0));
            b.GradientStops.Add(new GradientStop(Color.FromRgb(230, 53, 10), 1.0));
            b.Freeze();
            return b;
        }

        public RadialMenuWindow(WorkerClient worker, AppSettings settings, Action<ConversionHistoryItem> onHistory)
        {
            _worker = worker;
            _settings = settings;
            _onHistory = onHistory;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            Width = CanvasWidth;
            Height = CanvasHeight;
            AllowDrop = true;

            _rootCanvas = new Canvas
            {
                Width = CanvasWidth,
                Height = CanvasHeight,
                Background = Brushes.Transparent,
                AllowDrop = true
            };

            _wheelContainer = new Grid
            {
                Width = CanvasWidth,
                Height = CanvasHeight,
                RenderTransformOrigin = new Point(CenterX / CanvasWidth, CenterY / CanvasHeight)
            };
            _wheelScale = new ScaleTransform(1.0, 1.0);
            _wheelContainer.RenderTransform = _wheelScale;

            Canvas innerCanvas = new Canvas
            {
                Width = CanvasWidth,
                Height = CanvasHeight,
                Background = Brushes.Transparent
            };

            // Live blurred backdrop clipped strictly to the donut bezel
            _backdropImage = new Image
            {
                Width = CanvasWidth,
                Height = CanvasHeight,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                Clip = RadialGeometry.CreateDonutGeometry(CenterX, CenterY, BezelOuterR, BezelInnerR),
                Effect = new BlurEffect { Radius = 28, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality }
            };
            innerCanvas.Children.Add(_backdropImage);

            // Outer translucent glass ring + crisp rim + shadow
            LinearGradientBrush bezelFill = new LinearGradientBrush();
            bezelFill.StartPoint = new Point(0.2, 0.0);
            bezelFill.EndPoint = new Point(0.8, 1.0);
            bezelFill.GradientStops.Add(new GradientStop(Color.FromArgb(88, 255, 250, 244), 0.0));
            bezelFill.GradientStops.Add(new GradientStop(Color.FromArgb(52, 255, 255, 255), 1.0));
            bezelFill.Freeze();

            SolidColorBrush bezelStroke = new SolidColorBrush(Color.FromArgb(145, 255, 255, 255));
            bezelStroke.Freeze();

            _bezelGlass = new PathShape
            {
                Data = RadialGeometry.CreateDonutGeometry(CenterX, CenterY, BezelOuterR, BezelInnerR),
                Fill = bezelFill,
                Stroke = bezelStroke,
                StrokeThickness = 1.4,
                Effect = new DropShadowEffect
                {
                    Color = Color.FromRgb(20, 15, 10),
                    BlurRadius = 26,
                    ShadowDepth = 4,
                    Direction = 270,
                    Opacity = 0.28
                }
            };
            innerCanvas.Children.Add(_bezelGlass);

            // 8 rounded annular petals
            double sectorSpan = (2.0 * Math.PI) / 8.0;
            double midR = 128.0;

            for (int i = 0; i < 8; i++)
            {
                double centerAngle = -Math.PI / 2.0 + i * sectorSpan;
                Geometry geom = RadialGeometry.CreateRoundedPetal(
                    CenterX, CenterY, PetalInnerR, PetalOuterR,
                    centerAngle, sectorSpan / 2.0, PetalHalfGap, PetalCornerR);
                _petalGeometries[i] = geom;

                Point labelPos = RadialGeometry.PolarPoint(CenterX, CenterY, midR, centerAngle);
                ScaleTransform st = new ScaleTransform(1.0, 1.0, labelPos.X, labelPos.Y);
                _petalScales[i] = st;

                PathShape path = new PathShape
                {
                    Data = geom,
                    Fill = DefaultPetalFill,
                    Stroke = DefaultPetalStroke,
                    StrokeThickness = 1.15,
                    RenderTransform = st,
                    Cursor = Cursors.Hand
                };
                _petalPaths[i] = path;
                innerCanvas.Children.Add(path);

                TextBlock tb = new TextBlock
                {
                    Text = "",
                    Foreground = DefaultTextBrush,
                    FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                    FontSize = 14.5,
                    FontWeight = FontWeights.Bold,
                    TextAlignment = TextAlignment.Center,
                    IsHitTestVisible = false,
                    RenderTransform = st
                };
                Point lp = labelPos;
                tb.SizeChanged += delegate
                {
                    Canvas.SetLeft(tb, lp.X - tb.ActualWidth / 2.0);
                    Canvas.SetTop(tb, lp.Y - tb.ActualHeight / 2.0);
                };
                _petalLabels[i] = tb;
                innerCanvas.Children.Add(tb);
            }

            // Center spinner ring (around center pill during conversion)
            _spinnerRotate = new RotateTransform(0, CenterX, CenterY);
            _spinnerArc = new Ellipse
            {
                Width = 104,
                Height = 104,
                Stroke = new SolidColorBrush(Color.FromRgb(255, 76, 24)),
                StrokeThickness = 3.0,
                StrokeDashArray = new DoubleCollection(new double[] { 12, 8 }),
                StrokeDashCap = PenLineCap.Round,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                RenderTransform = _spinnerRotate
            };
            Canvas.SetLeft(_spinnerArc, CenterX - 52);
            Canvas.SetTop(_spinnerArc, CenterY - 52);
            innerCanvas.Children.Add(_spinnerArc);

            // Center format pill
            LinearGradientBrush pillBg = new LinearGradientBrush();
            pillBg.StartPoint = new Point(0.5, 0.0);
            pillBg.EndPoint = new Point(0.5, 1.0);
            pillBg.GradientStops.Add(new GradientStop(Color.FromArgb(205, 255, 252, 248), 0.0));
            pillBg.GradientStops.Add(new GradientStop(Color.FromArgb(168, 248, 240, 232), 1.0));
            pillBg.Freeze();

            SolidColorBrush pillBorder = new SolidColorBrush(Color.FromArgb(210, 255, 255, 255));
            pillBorder.Freeze();

            _centerLabel = new TextBlock
            {
                Text = "FILE",
                Foreground = DefaultTextBrush,
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            _centerPill = new Border
            {
                MinWidth = 76,
                Height = 34,
                Padding = new Thickness(14, 0, 14, 0),
                CornerRadius = new CornerRadius(17),
                Background = pillBg,
                BorderBrush = pillBorder,
                BorderThickness = new Thickness(1.2),
                Child = _centerLabel,
                Cursor = Cursors.Arrow,
                Effect = new DropShadowEffect
                {
                    Color = Color.FromRgb(20, 15, 10),
                    BlurRadius = 12,
                    ShadowDepth = 2,
                    Opacity = 0.20
                }
            };
            _centerPill.SizeChanged += delegate
            {
                Canvas.SetLeft(_centerPill, CenterX - _centerPill.ActualWidth / 2.0);
                Canvas.SetTop(_centerPill, CenterY - _centerPill.ActualHeight / 2.0);
            };
            _centerPill.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                if (!_isConverting) HideMenu();
            };
            innerCanvas.Children.Add(_centerPill);

            // Bottom subtle filename / conversion status capsule
            _statusText = new TextBlock
            {
                Text = "",
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 12.0,
                FontWeight = FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 340
            };
            _statusPill = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(210, 24, 24, 28)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                BorderThickness = new Thickness(1.0),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(14, 6, 14, 6),
                Child = _statusText,
                Cursor = Cursors.Hand,
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 14,
                    ShadowDepth = 2,
                    Opacity = 0.30
                }
            };
            _statusPill.SizeChanged += delegate
            {
                Canvas.SetLeft(_statusPill, CenterX - _statusPill.ActualWidth / 2.0);
            };
            _statusPill.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                if (!string.IsNullOrEmpty(_lastOutputPath))
                {
                    RevealOutputPath(_lastOutputPath);
                    HideMenu();
                }
            };
            Canvas.SetTop(_statusPill, 428);
            innerCanvas.Children.Add(_statusPill);

            _wheelContainer.Children.Add(innerCanvas);
            _rootCanvas.Children.Add(_wheelContainer);
            Content = _rootCanvas;

            _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1350) };
            _closeTimer.Tick += delegate
            {
                _closeTimer.Stop();
                HideMenu();
            };

            _holdHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _holdHoverTimer.Tick += delegate
            {
                if (!_isOpen || _isConverting) return;
                NativeMethods.POINT pt;
                if (NativeMethods.GetCursorPos(out pt))
                {
                    UpdateHoverFromScreenPoint(pt);
                }
            };

            _outsideClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _outsideClickTimer.Tick += delegate
            {
                if (!_isOpen || _isDragMode || _isConverting) return;
                bool down = NativeMethods.IsMouseLeftDown() || NativeMethods.IsMouseRightDown();
                if (down && !_prevAnyClickDown)
                {
                    NativeMethods.POINT pt;
                    if (NativeMethods.GetCursorPos(out pt))
                    {
                        try
                        {
                            Point local = PointFromScreen(new Point(pt.X, pt.Y));
                            double dx = local.X - CenterX;
                            double dy = local.Y - CenterY;
                            double dist = Math.Sqrt(dx * dx + dy * dy);
                            bool overStatus = local.Y >= 422 && local.Y <= 462 && Math.Abs(dx) <= 170;
                            bool overCenterPill = Math.Abs(dx) <= 46 && Math.Abs(dy) <= 19;
                            if (!overStatus && !overCenterPill && (dist > BezelOuterR + 4.0 || dist < BezelInnerR - 2.0))
                            {
                                HideMenu();
                            }
                        }
                        catch { }
                    }
                }
                _prevAnyClickDown = down;
            };

            MouseMove += OnWindowMouseMove;
            MouseLeave += delegate { if (!_isConverting) SetHoveredIndex(-1); };
            MouseLeftButtonUp += OnWindowMouseLeftButtonUp;
            PreviewKeyDown += OnWindowKeyDown;
            Deactivated += delegate
            {
                if (_isOpen && !_isDragMode && !_isConverting)
                {
                    HideMenu();
                }
            };

            _rootCanvas.PreviewDragEnter += OnRootDragEnter;
            _rootCanvas.PreviewDragOver += OnRootDragOver;
            _rootCanvas.PreviewDragLeave += delegate { if (!_isConverting) SetHoveredIndex(-1); };
            _rootCanvas.PreviewDrop += OnRootDrop;
        }

        public void ShowMenu(NativeMethods.POINT cursorPx, InspectInfo info, bool isDragMode, bool trackHoldHover)
        {
            _closeTimer.Stop();
            _isConverting = false;
            _isDragMode = isDragMode;
            _lastOutputPath = null;
            _spinnerArc.Visibility = Visibility.Collapsed;

            ApplyInspectInfo(info);
            SetHoveredIndex(-1);

            double dpiScale = NativeMethods.GetDpiScaleAtPoint(cursorPx);
            NativeMethods.RECT work = NativeMethods.GetMonitorWorkAreaAt(cursorPx);

            int pxW = (int)Math.Round(CanvasWidth * dpiScale);
            int pxH = (int)Math.Round(CanvasHeight * dpiScale);
            int pxCenterX = (int)Math.Round(CenterX * dpiScale);
            int pxCenterY = (int)Math.Round(CenterY * dpiScale);

            int pxLeft = cursorPx.X - pxCenterX;
            int pxTop = cursorPx.Y - pxCenterY;

            if (pxLeft < work.Left + 8) pxLeft = work.Left + 8;
            if (pxTop < work.Top + 8) pxTop = work.Top + 8;
            if (pxLeft + pxW > work.Right - 8) pxLeft = work.Right - pxW - 8;
            if (pxTop + pxH > work.Bottom - 8) pxTop = work.Bottom - pxH - 8;

            // Capture live desktop patch right before showing
            _backdropImage.Source = NativeMethods.CaptureScreenPatch(pxLeft, pxTop, pxW, pxH);

            Left = pxLeft / dpiScale;
            Top = pxTop / dpiScale;
            ShowActivated = !isDragMode;

            _isOpen = true;
            _wheelContainer.Opacity = 0.0;
            _wheelScale.ScaleX = 0.80;
            _wheelScale.ScaleY = 0.80;

            Show();

            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                pxLeft,
                pxTop,
                pxW,
                pxH,
                NativeMethods.SWP_NOACTIVATE);

            if (!isDragMode)
            {
                Activate();
                NativeMethods.SetForegroundWindow(hwnd);
                _prevAnyClickDown = NativeMethods.IsMouseLeftDown() || NativeMethods.IsMouseRightDown();
                _outsideClickTimer.Start();
            }
            else
            {
                _outsideClickTimer.Stop();
            }

            AnimateOpen();

            if (trackHoldHover)
            {
                _holdHoverTimer.Start();
            }
            else
            {
                _holdHoverTimer.Stop();
            }
        }

        public void StopHoldTracking(bool convertIfHovered)
        {
            _holdHoverTimer.Stop();
            if (!_isOpen || _isConverting) return;
            if (convertIfHovered && _hoveredIndex >= 0 && _currentPaths.Length > 0)
            {
                TriggerConversion(_hoveredIndex);
            }
        }

        public void HideMenu()
        {
            _holdHoverTimer.Stop();
            _outsideClickTimer.Stop();
            _closeTimer.Stop();
            if (!_isOpen) return;
            _isOpen = false;
            _isDragMode = false;

            Duration dur = new Duration(TimeSpan.FromMilliseconds(105));
            DoubleAnimation fade = new DoubleAnimation(0.0, dur);
            fade.Completed += delegate
            {
                if (!_isOpen)
                {
                    Hide();
                    _backdropImage.Source = null;
                }
            };
            DoubleAnimation scale = new DoubleAnimation(0.88, dur);
            _wheelContainer.BeginAnimation(OpacityProperty, fade);
            _wheelScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            _wheelScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        }

        private void AnimateOpen()
        {
            Duration dur = new Duration(TimeSpan.FromMilliseconds(165));
            BackEase ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };

            DoubleAnimation fade = new DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(130)));
            DoubleAnimation sx = new DoubleAnimation(0.80, 1.0, dur) { EasingFunction = ease };
            DoubleAnimation sy = new DoubleAnimation(0.80, 1.0, dur) { EasingFunction = ease };

            _wheelContainer.BeginAnimation(OpacityProperty, fade);
            _wheelScale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
            _wheelScale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
        }

        private void ApplyInspectInfo(InspectInfo info)
        {
            if (info == null || !info.Supported)
            {
                _currentPaths = new string[0];
                _sourceExt = "DROP";
                _displayFileName = "Drop a file onto any format";
                _targets = new[] { "PNG", "WEBP", "HEIC", "GIF", "AVIF", "BMP", "PDF", "DOCX" };
            }
            else
            {
                _currentPaths = new[] { info.Path };
                _sourceExt = info.BatchCount > 1
                    ? string.Format("{0}×{1}", info.SourceExt, info.BatchCount)
                    : (info.SourceExt ?? "FILE");
                _displayFileName = info.Name ?? System.IO.Path.GetFileName(info.Path);
                string[] t = info.Targets ?? new string[0];
                for (int i = 0; i < 8; i++)
                {
                    _targets[i] = i < t.Length ? t[i] : "";
                }
            }

            _centerLabel.Text = _sourceExt;
            UpdateStatusText(_displayFileName, Colors.White);

            for (int i = 0; i < 8; i++)
            {
                string label = _targets[i] ?? "";
                _petalLabels[i].Text = label;
                bool active = !string.IsNullOrEmpty(label);
                _petalPaths[i].Visibility = active ? Visibility.Visible : Visibility.Hidden;
                _petalLabels[i].Visibility = active ? Visibility.Visible : Visibility.Hidden;
            }
        }

        public void SetSourcePaths(string[] paths, InspectInfo info)
        {
            ApplyInspectInfo(info);
            if (paths != null && paths.Length > 0)
            {
                _currentPaths = paths;
            }
        }

        private void UpdateStatusText(string text, Color color)
        {
            _statusText.Text = text ?? "";
            _statusText.Foreground = new SolidColorBrush(color);
            _statusPill.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void UpdateHoverFromScreenPoint(NativeMethods.POINT pt)
        {
            try
            {
                Point local = PointFromScreen(new Point(pt.X, pt.Y));
                int idx = HitTestWheel(local);
                SetHoveredIndex(idx);
            }
            catch { }
        }

        private int HitTestWheel(Point p)
        {
            int idx = RadialGeometry.HitTestSector(p.X - CenterX, p.Y - CenterY, PetalInnerR - 4.0, PetalOuterR + 8.0, 8);
            if (idx >= 0 && idx < 8 && string.IsNullOrEmpty(_targets[idx])) return -1;
            return idx;
        }

        private void SetHoveredIndex(int idx)
        {
            if (idx == _hoveredIndex) return;
            int prev = _hoveredIndex;
            _hoveredIndex = idx;

            if (prev >= 0 && prev < 8)
            {
                ApplyPetalStyle(prev, false);
            }
            if (idx >= 0 && idx < 8)
            {
                ApplyPetalStyle(idx, true);
                if (!_isConverting && !string.IsNullOrEmpty(_targets[idx]))
                {
                    UpdateStatusText(string.Format("{0}  →  {1}", _displayFileName, _targets[idx]), Colors.White);
                }
            }
            else if (!_isConverting)
            {
                UpdateStatusText(_displayFileName, Colors.White);
            }
        }

        private void ApplyPetalStyle(int idx, bool hovered)
        {
            _petalPaths[idx].Fill = hovered ? HoverPetalFill : DefaultPetalFill;
            _petalPaths[idx].Stroke = hovered ? HoverPetalStroke : DefaultPetalStroke;
            _petalPaths[idx].StrokeThickness = hovered ? 1.5 : 1.15;
            _petalLabels[idx].Foreground = hovered ? HoverTextBrush : DefaultTextBrush;

            Duration d = new Duration(TimeSpan.FromMilliseconds(95));
            double targetScale = hovered ? 1.038 : 1.0;
            _petalScales[idx].BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, d));
            _petalScales[idx].BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, d));
        }

        private void OnWindowMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isOpen || _isConverting) return;
            Point pos = e.GetPosition(_rootCanvas);
            SetHoveredIndex(HitTestWheel(pos));
        }

        private void OnWindowMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isOpen || _isConverting) return;
            Point pos = e.GetPosition(_rootCanvas);
            int idx = HitTestWheel(pos);
            if (idx >= 0 && _currentPaths.Length > 0)
            {
                e.Handled = true;
                TriggerConversion(idx);
            }
            else
            {
                HideMenu();
            }
        }

        private void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HideMenu();
            }
        }

        private void OnRootDragEnter(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;

            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0)
            {
                // Populate targets dynamically if dragged from external app or new selection
                if (_currentPaths.Length == 0 || !string.Equals(_currentPaths[0], files[0], StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        InspectInfo info = _worker.Inspect(files);
                        if (info.Supported)
                        {
                            SetSourcePaths(files, info);
                        }
                    }
                    catch { }
                }
            }
            Point p = e.GetPosition(_rootCanvas);
            SetHoveredIndex(HitTestWheel(p));
        }

        private void OnRootDragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            Point p = e.GetPosition(_rootCanvas);
            SetHoveredIndex(HitTestWheel(p));
        }

        private void OnRootDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;

            e.Handled = true;
            _isDragMode = false;

            Point p = e.GetPosition(_rootCanvas);
            int idx = HitTestWheel(p);
            if (_currentPaths.Length == 0 || !string.Equals(_currentPaths[0], files[0], StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    InspectInfo info = _worker.Inspect(files);
                    if (info.Supported) SetSourcePaths(files, info);
                }
                catch { }
            }

            if (idx >= 0 && !string.IsNullOrEmpty(_targets[idx]))
            {
                _currentPaths = files;
                TriggerConversion(idx);
            }
            else
            {
                // Dropped onto center or ring -> stay open so user can pick a format
                Activate();
            }
        }

        private async void TriggerConversion(int sectorIndex)
        {
            if (_isConverting || sectorIndex < 0 || sectorIndex >= 8) return;
            string target = _targets[sectorIndex];
            if (string.IsNullOrEmpty(target) || _currentPaths.Length == 0) return;

            _isConverting = true;
            _holdHoverTimer.Stop();
            SetHoveredIndex(sectorIndex);

            _spinnerArc.Visibility = Visibility.Visible;
            DoubleAnimation spin = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(750)));
            spin.RepeatBehavior = RepeatBehavior.Forever;
            _spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin);

            UpdateStatusText(string.Format("Converting to {0}...", target), Colors.White);

            string outDir = null;
            if (_settings.SaveInConvertedSubfolder)
            {
                outDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_currentPaths[0]), "Converted");
            }

            ConvertResult res = await _worker.ConvertAsync(_currentPaths, target, outDir);

            _spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            _spinnerArc.Visibility = Visibility.Collapsed;
            _isConverting = false;

            if (_onHistory != null)
            {
                _onHistory(new ConversionHistoryItem
                {
                    SourceName = _displayFileName,
                    TargetFormat = target,
                    OutputPath = res.OutputPath,
                    Timestamp = DateTime.Now.ToString("HH:mm:ss"),
                    Ok = res.Ok,
                    Message = res.Ok ? res.Message : res.Error
                });
            }

            if (res.Ok)
            {
                _lastOutputPath = res.OutputPath;
                _centerLabel.Text = "✓ " + target;
                UpdateStatusText("✓ " + (res.Message ?? ("Saved " + target)), Color.FromRgb(134, 239, 172));

                if (_settings.RevealInExplorerAfterConvert && !string.IsNullOrEmpty(res.OutputPath))
                {
                    RevealOutputPath(res.OutputPath);
                }

                _closeTimer.Interval = TimeSpan.FromMilliseconds(1250);
                _closeTimer.Start();
            }
            else
            {
                _centerLabel.Text = "ERR";
                UpdateStatusText("✕ " + (res.Error ?? "Conversion failed"), Color.FromRgb(252, 165, 165));
                _closeTimer.Interval = TimeSpan.FromMilliseconds(2400);
                _closeTimer.Start();
            }
        }

        private static void RevealOutputPath(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    Process.Start("explorer.exe", string.Format("/select,\"{0}\"", path));
                }
                else if (Directory.Exists(path))
                {
                    Process.Start("explorer.exe", string.Format("\"{0}\"", path));
                }
            }
            catch { }
        }

        public void RenderPreviewToFile(string outPngPath)
        {
            InspectInfo sample = new InspectInfo
            {
                Supported = true,
                Path = @"C:\Demo\Page 001.tiff",
                Name = "Page 001.tiff",
                SourceExt = "TIFF",
                Category = "image",
                Targets = new[] { "PNG", "WEBP", "HEIC", "GIF", "AVIF", "BMP", "PDF", "DOCX" }
            };
            ApplyInspectInfo(sample);
            SetHoveredIndex(3); // highlight GIF in orange-red
            _wheelContainer.Opacity = 1.0;
            _wheelScale.ScaleX = 1.0;
            _wheelScale.ScaleY = 1.0;

            // Create warm wallpaper backdrop + sample file icon so we can verify glass transparency & blur
            int bgW = 540, bgH = 540;
            DrawingVisual bgVis = new DrawingVisual();
            using (DrawingContext dc = bgVis.RenderOpen())
            {
                LinearGradientBrush bgGrad = new LinearGradientBrush(
                    Color.FromRgb(250, 152, 24),
                    Color.FromRgb(220, 62, 34),
                    new Point(0.1, 0.0),
                    new Point(0.9, 1.0));
                dc.DrawRectangle(bgGrad, null, new Rect(0, 0, bgW, bgH));
                // Mock file thumbnail right behind the wheel center hole
                dc.DrawRoundedRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)), 1),
                    new Rect(bgW / 2.0 - 22, bgH / 2.0 - 30, 44, 54), 4, 4);
                for (int row = 0; row < 5; row++)
                {
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(185, 185, 192)), null,
                        new Rect(bgW / 2.0 - 15, bgH / 2.0 - 20 + row * 8, row == 4 ? 18 : 30, 3));
                }
            }
            RenderTargetBitmap bgBmp = new RenderTargetBitmap(bgW, bgH, 96, 96, PixelFormats.Pbgra32);
            bgBmp.Render(bgVis);

            CroppedBitmap patch = new CroppedBitmap(bgBmp, new Int32Rect(40, 32, (int)CanvasWidth, (int)CanvasHeight));
            _backdropImage.Source = patch;

            _wheelContainer.Measure(new Size(CanvasWidth, CanvasHeight));
            _wheelContainer.Arrange(new Rect(0, 0, CanvasWidth, CanvasHeight));
            _wheelContainer.UpdateLayout();

            // Composite wheel onto wallpaper
            Grid stage = new Grid { Width = bgW, Height = bgH };
            stage.Children.Add(new Image { Source = bgBmp, Width = bgW, Height = bgH });
            _rootCanvas.Children.Remove(_wheelContainer);
            Canvas wrapper = new Canvas { Width = bgW, Height = bgH };
            Canvas.SetLeft(_wheelContainer, 40);
            Canvas.SetTop(_wheelContainer, 32);
            wrapper.Children.Add(_wheelContainer);
            stage.Children.Add(wrapper);

            stage.Measure(new Size(bgW, bgH));
            stage.Arrange(new Rect(0, 0, bgW, bgH));
            stage.UpdateLayout();

            RenderTargetBitmap finalBmp = new RenderTargetBitmap(bgW * 2, bgH * 2, 192, 192, PixelFormats.Pbgra32);
            finalBmp.Render(stage);

            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(finalBmp));
            using (FileStream fs = File.Create(outPngPath))
            {
                enc.Save(fs);
            }
        }
    }
}
