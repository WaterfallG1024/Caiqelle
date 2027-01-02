using Caiqelle.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace Caiqelle.Views
{
    public sealed partial class InteractiveCanvas : Canvas
    {
        public Microsoft.UI.Input.InputCursor? Cursor
        {
            get => ProtectedCursor;
            set => ProtectedCursor = value;
        }
    }

    public sealed partial class EditorWindow : Window
    {
        public EditorViewModel ViewModel { get; }

        private byte[]? _currentImageBytes;
        private Action<bool>? _onRewindResult;
        private bool _isPanning = false;
        private Windows.Foundation.Point _panStartPoint;
        private double _panStartH;
        private double _panStartV;
        private bool _pendingInitialFit = false;
        private int _loadedImgWidth;
        private int _loadedImgHeight;
        
        // Drawing State
        private bool _isDrawing = false;
        private Windows.Foundation.Point _startPoint;
        
        // Active Elements for preview
        private Polyline? _currentPolyline;
        private Microsoft.UI.Xaml.Shapes.Line? _currentLine;
        private Microsoft.UI.Xaml.Shapes.Path? _currentArrow;
        private Microsoft.UI.Xaml.Shapes.Rectangle? _currentRect;
        private Microsoft.UI.Xaml.Shapes.Ellipse? _currentEllipse;
        
        // Undo/Redo Stacks
        private readonly System.Collections.Generic.Stack<Microsoft.UI.Xaml.UIElement> _undoStack = new();
        private readonly System.Collections.Generic.Stack<Microsoft.UI.Xaml.UIElement> _redoStack = new();
        
        // Step Numbering counter
        private int _stepNumber = 1;

        // Crop preview state
        private Microsoft.UI.Xaml.Shapes.Rectangle? _cropOverlayRect;
        private Windows.Foundation.Rect _cropRect;

        public EditorWindow()
        {
            var app = (App)Application.Current;
            ViewModel = app.Services.GetRequiredService<EditorViewModel>();
            ViewModel.RequestUndo = PerformUndo;
            ViewModel.RequestRedo = PerformRedo;
            ViewModel.RequestClear = PerformClear;
            ViewModel.RequestCopyAsync = PerformCopyAsync;
            ViewModel.RequestSaveAsync = PerformSaveAsync;
            ViewModel.RequestBackToRewind = PerformBackToRewind;
            ViewModel.RequestApplyCropAsync = PerformApplyCropAsync;
            ViewModel.RequestCancelCrop = ClearCropSelection;
            ViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(EditorViewModel.CurrentTool))
                {
                    if (ViewModel.CurrentTool != EditorTool.Crop)
                    {
                        ClearCropSelection();
                    }
                    UpdateCanvasCursor();
                }
            };

            this.InitializeComponent();
            UpdateCanvasCursor();
            var editorThemeService = app.Services.GetRequiredService<Services.ThemeService>();
            editorThemeService.RegisterWindow(this, RootGrid);
            app.Services.GetService<Services.Rendering.FrostBackdropService>()?
                .AttachWindowFrostLayer(this, FrostBackdropLayer, FrostBackdropImage, editorThemeService);
            var hWndForIcon = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowIdForIcon = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWndForIcon);
            var appWindowForIcon = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowIdForIcon);
            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Caiqelle.ico");
            if (System.IO.File.Exists(iconPath))
            {
                try { appWindowForIcon.SetIcon(iconPath); } catch { }
            }

            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            this.Closed += EditorWindow_Closed;
        }

        private void UpdateCanvasCursor()
        {
            if (DrawCanvas == null) return;
            DrawCanvas.Cursor = ViewModel.CurrentTool == EditorTool.Move
                ? Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand)
                : Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Cross);
        }

        private void PerformBackToRewind()
        {
            var cb = _onRewindResult;
            _onRewindResult = null;
            ViewModel.CanBackToRewind = false;
            this.Hide();
            cb?.Invoke(true);
        }

        private void EditorWindow_Closed(object sender, WindowEventArgs args)
        {
            args.Handled = true;
            var cb = _onRewindResult;
            _onRewindResult = null;
            ViewModel.CanBackToRewind = false;
            this.Hide();
            cb?.Invoke(false);
        }

        public async Task LoadImageAsync(byte[] imageBytes, Action<bool>? onRewindResult = null)
        {
            _onRewindResult = onRewindResult;
            ViewModel.CanBackToRewind = onRewindResult != null;
            _currentImageBytes = imageBytes;
            
            using var ms = new MemoryStream(imageBytes);
            using var randomAccessStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await randomAccessStream.WriteAsync(ms.ToArray().AsBuffer());
            randomAccessStream.Seek(0);
            
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(randomAccessStream);
            CapturedImage.Source = bitmap;

            // BitmapImage.PixelWidth は描画前だと 0 になる場合があるため、元画像データから実サイズを取得
            int imgWidth = bitmap.PixelWidth;
            int imgHeight = bitmap.PixelHeight;
            if (imgWidth <= 0 || imgHeight <= 0)
            {
                using var sizeMs = new MemoryStream(imageBytes);
                using var img = System.Drawing.Image.FromStream(sizeMs, false, false);
                imgWidth = img.Width;
                imgHeight = img.Height;
            }

            CapturedImage.Width = imgWidth;
            CapturedImage.Height = imgHeight;
            DrawCanvas.Width = imgWidth;
            DrawCanvas.Height = imgHeight;

            // Reset tools
            ClearCropSelection();
            DrawCanvas.Children.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _stepNumber = 1;
            UpdateUndoRedoButtons();
            
            // Maximize before showing
            var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
            var presenter = appWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
            if (presenter != null)
            {
                presenter.Maximize();
            }

            // Show window
            _loadedImgWidth = imgWidth;
            _loadedImgHeight = imgHeight;
            _pendingInitialFit = true;
            this.Show();
            this.Activate();
            RootGrid.Focus(FocusState.Programmatic);
            DispatcherQueue.TryEnqueue(TryFitPendingInitialImage);
        }

        private void TryFitPendingInitialImage()
        {
            if (!_pendingInitialFit) return;
            if (EditorScrollViewer.ViewportWidth <= 0 || EditorScrollViewer.ViewportHeight <= 0) return;

            _pendingInitialFit = false;
            FitImageToViewport(_loadedImgWidth, _loadedImgHeight);
        }

        private void EditorScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            TryFitPendingInitialImage();
        }

        private void FitImageToViewport(int imgWidth, int imgHeight)
        {
            if (imgWidth <= 0 || imgHeight <= 0) return;
            double vw = EditorScrollViewer.ViewportWidth;
            double vh = EditorScrollViewer.ViewportHeight;
            if (vw <= 0 || vh <= 0) return;

            float fitZoom = (float)Math.Clamp(Math.Min((vw - 48) / imgWidth, (vh - 48) / imgHeight), 0.1, 1.0);
            EditorScrollViewer.ChangeView(0, 0, fitZoom, disableAnimation: true);
            UpdateEditorZoomLabel(fitZoom);
        }

        private void UpdateEditorZoomLabel(float zoomFactor)
        {
            if (EditorZoomLabel != null)
            {
                EditorZoomLabel.Text = $"{(int)Math.Round(zoomFactor * 100)}%";
            }
        }

        private void ApplyEditorZoomDelta(float delta)
        {
            float newZoom = Math.Clamp(EditorScrollViewer.ZoomFactor + delta, 0.1f, 5.0f);
            EditorScrollViewer.ChangeView(null, null, newZoom, disableAnimation: true);
            UpdateEditorZoomLabel(newZoom);
        }

        private void ZoomInBtn_Click(object sender, RoutedEventArgs e) => ApplyEditorZoomDelta(0.2f);
        private void ZoomOutBtn_Click(object sender, RoutedEventArgs e) => ApplyEditorZoomDelta(-0.2f);
        private void ZoomFitBtn_Click(object sender, RoutedEventArgs e) => FitImageToViewport((int)CapturedImage.Width, (int)CapturedImage.Height);

        private void EditorScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            bool isCtrl = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down
                       || e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Control);
            if (!isCtrl) return;

            int wheelDelta = e.GetCurrentPoint(EditorScrollViewer).Properties.MouseWheelDelta;
            ApplyEditorZoomDelta(wheelDelta > 0 ? 0.2f : -0.2f);
            e.Handled = true;
        }

        private void EditorScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            UpdateEditorZoomLabel(EditorScrollViewer.ZoomFactor);
        }

        private void UpdateUndoRedoButtons()
        {
            ViewModel.CanUndo = _undoStack.Count > 0;
            ViewModel.CanRedo = _redoStack.Count > 0;
        }

        private void PerformUndo()
        {
            if (_undoStack.Count > 0)
            {
                var el = _undoStack.Pop();
                DrawCanvas.Children.Remove(el);
                _redoStack.Push(el);
                UpdateUndoRedoButtons();
            }
        }

        private void PerformRedo()
        {
            if (_redoStack.Count > 0)
            {
                var el = _redoStack.Pop();
                DrawCanvas.Children.Add(el);
                _undoStack.Push(el);
                UpdateUndoRedoButtons();
            }
        }

        private void ToolToggleButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Microsoft.UI.Xaml.Controls.Primitives.ToggleButton tb)
            {
                // 選択済みツールの再クリックで見た目だけチェックが外れるのを防止
                tb.IsChecked = true;
            }
        }

        private void DrawCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var ptr = e.GetCurrentPoint(DrawCanvas);
            if (!ptr.Properties.IsLeftButtonPressed) return;

            var currentTool = ViewModel.CurrentTool;
            if (currentTool == EditorTool.Move)
            {
                _isPanning = true;
                _panStartPoint = e.GetCurrentPoint(EditorScrollViewer).Position;
                _panStartH = EditorScrollViewer.HorizontalOffset;
                _panStartV = EditorScrollViewer.VerticalOffset;
                DrawCanvas.Cursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeAll);
                DrawCanvas.CapturePointer(e.Pointer);
                e.Handled = true;
                return;
            }
            if (currentTool == EditorTool.Erase)
            {
                var hostPos = e.GetCurrentPoint(null).Position;
                if (AnnotationHelper.TryEraseAtPoint(DrawCanvas, hostPos))
                {
                    SyncUndoStackWithCanvas();
                    UpdateUndoRedoButtons();
                }
                e.Handled = true;
                return;
            }

            if (currentTool == EditorTool.Crop)
            {
                ClearCropSelection();
                var rawCropStart = ptr.Position;
                double cropCanvasW = DrawCanvas.ActualWidth > 0 ? DrawCanvas.ActualWidth : DrawCanvas.Width;
                double cropCanvasH = DrawCanvas.ActualHeight > 0 ? DrawCanvas.ActualHeight : DrawCanvas.Height;
                _startPoint = new Windows.Foundation.Point(
                    Math.Max(0, Math.Min(rawCropStart.X, cropCanvasW)),
                    Math.Max(0, Math.Min(rawCropStart.Y, cropCanvasH))
                );
                _isDrawing = true;
                var accentBrush = Application.Current.Resources.TryGetValue("FluentPrimaryBrush", out var fb) && fb is Brush b
                    ? b
                    : new SolidColorBrush(Microsoft.UI.Colors.Crimson);
                _cropOverlayRect = new Microsoft.UI.Xaml.Shapes.Rectangle
                {
                    Tag = "CropPreview",
                    Stroke = accentBrush,
                    StrokeThickness = 2,
                    StrokeDashArray = new DoubleCollection { 4, 3 },
                    Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, 0xE1, 0x1D, 0x48)),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(_cropOverlayRect, _startPoint.X);
                Canvas.SetTop(_cropOverlayRect, _startPoint.Y);
                _cropOverlayRect.Width = 0;
                _cropOverlayRect.Height = 0;
                _cropRect = new Windows.Foundation.Rect(_startPoint.X, _startPoint.Y, 0, 0);
                DrawCanvas.Children.Add(_cropOverlayRect);
                DrawCanvas.CapturePointer(e.Pointer);
                e.Handled = true;
                return;
            }

            var rawStart = ptr.Position;
            double canvasW = DrawCanvas.ActualWidth > 0 ? DrawCanvas.ActualWidth : DrawCanvas.Width;
            double canvasH = DrawCanvas.ActualHeight > 0 ? DrawCanvas.ActualHeight : DrawCanvas.Height;
            _startPoint = new Windows.Foundation.Point(
                Math.Max(0, Math.Min(rawStart.X, canvasW)),
                Math.Max(0, Math.Min(rawStart.Y, canvasH))
            );

            _isDrawing = true;
            _redoStack.Clear();

            var brush = ViewModel.SelectedColorBrush;

            if (currentTool == EditorTool.Pen)
            {
                _currentPolyline = new Polyline
                {
                    Stroke = brush,
                    StrokeThickness = ViewModel.PenThickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                _currentPolyline.Points.Add(_startPoint);
                DrawCanvas.Children.Add(_currentPolyline);
                _undoStack.Push(_currentPolyline);
            }
            else if (currentTool == EditorTool.Line || currentTool == EditorTool.DashedLine)
            {
                _currentLine = new Microsoft.UI.Xaml.Shapes.Line { Stroke = brush, StrokeThickness = 4, X1 = _startPoint.X, Y1 = _startPoint.Y, X2 = _startPoint.X, Y2 = _startPoint.Y, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                if (currentTool == EditorTool.DashedLine)
                {
                    _currentLine.StrokeDashArray = new DoubleCollection { 2, 2 };
                }
                DrawCanvas.Children.Add(_currentLine);
                _undoStack.Push(_currentLine);
            }
            else if (currentTool == EditorTool.Arrow)
            {
                _currentArrow = new Microsoft.UI.Xaml.Shapes.Path { Stroke = brush, StrokeThickness = 4, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                AnnotationHelper.UpdateArrowPath(_currentArrow, _startPoint, _startPoint);
                DrawCanvas.Children.Add(_currentArrow);
                _undoStack.Push(_currentArrow);
            }
            else if (currentTool == EditorTool.Rect)
            {
                _currentRect = new Microsoft.UI.Xaml.Shapes.Rectangle { StrokeThickness = 4 };
                if (ViewModel.IsFillEnabled)
                {
                    _currentRect.Fill = brush;
                    _currentRect.Stroke = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
                else
                {
                    _currentRect.Stroke = brush;
                    _currentRect.Fill = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
                
                Canvas.SetLeft(_currentRect, _startPoint.X);
                Canvas.SetTop(_currentRect, _startPoint.Y);
                _currentRect.Width = 0;
                _currentRect.Height = 0;
                DrawCanvas.Children.Add(_currentRect);
                _undoStack.Push(_currentRect);
            }
            else if (currentTool == EditorTool.Ellipse)
            {
                _currentEllipse = new Microsoft.UI.Xaml.Shapes.Ellipse { StrokeThickness = 4 };
                if (ViewModel.IsFillEnabled)
                {
                    _currentEllipse.Fill = brush;
                    _currentEllipse.Stroke = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
                else
                {
                    _currentEllipse.Stroke = brush;
                    _currentEllipse.Fill = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }

                Canvas.SetLeft(_currentEllipse, _startPoint.X);
                Canvas.SetTop(_currentEllipse, _startPoint.Y);
                _currentEllipse.Width = 0;
                _currentEllipse.Height = 0;
                DrawCanvas.Children.Add(_currentEllipse);
                _undoStack.Push(_currentEllipse);
            }
            else if (currentTool == EditorTool.Number)
            {
                DrawStepNumber(_startPoint);
                _isDrawing = false;
                UpdateUndoRedoButtons();
                return;
            }

            DrawCanvas.CapturePointer(e.Pointer);
            UpdateUndoRedoButtons();
            e.Handled = true;
        }

        private void DrawCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_isPanning && ViewModel.CurrentTool == EditorTool.Move)
            {
                var panPos = e.GetCurrentPoint(EditorScrollViewer).Position;
                double dx = panPos.X - _panStartPoint.X;
                double dy = panPos.Y - _panStartPoint.Y;
                EditorScrollViewer.ChangeView(_panStartH - dx, _panStartV - dy, null, disableAnimation: true);
                e.Handled = true;
                return;
            }
            if (!_isDrawing) return;
            e.Handled = true;
            var ptr = e.GetCurrentPoint(DrawCanvas);
            var rawPos = ptr.Position;
            double canvasW = DrawCanvas.ActualWidth > 0 ? DrawCanvas.ActualWidth : DrawCanvas.Width;
            double canvasH = DrawCanvas.ActualHeight > 0 ? DrawCanvas.ActualHeight : DrawCanvas.Height;

            var pos = new Windows.Foundation.Point(
                Math.Max(0, Math.Min(rawPos.X, canvasW)),
                Math.Max(0, Math.Min(rawPos.Y, canvasH))
            );

            var currentTool = ViewModel.CurrentTool;
            if (currentTool == EditorTool.Crop && _cropOverlayRect != null)
            {
                double left = Math.Min(_startPoint.X, pos.X);
                double top = Math.Min(_startPoint.Y, pos.Y);
                double w = Math.Abs(pos.X - _startPoint.X);
                double h = Math.Abs(pos.Y - _startPoint.Y);
                Canvas.SetLeft(_cropOverlayRect, left);
                Canvas.SetTop(_cropOverlayRect, top);
                _cropOverlayRect.Width = w;
                _cropOverlayRect.Height = h;
                _cropRect = new Windows.Foundation.Rect(left, top, w, h);
                ViewModel.CropSizeText = $"{(int)Math.Round(w)} × {(int)Math.Round(h)} px";
                return;
            }
            if (currentTool == EditorTool.Pen && _currentPolyline != null)
            {
                _currentPolyline.Points.Add(pos);
            }
            else if ((currentTool == EditorTool.Line || currentTool == EditorTool.DashedLine) && _currentLine != null)
            {
                _currentLine.X2 = pos.X;
                _currentLine.Y2 = pos.Y;
            }
            else if (currentTool == EditorTool.Arrow && _currentArrow != null)
            {
                AnnotationHelper.UpdateArrowPath(_currentArrow, _startPoint, pos);
            }
            else if (currentTool == EditorTool.Rect && _currentRect != null)
            {
                Canvas.SetLeft(_currentRect, Math.Min(_startPoint.X, pos.X));
                Canvas.SetTop(_currentRect, Math.Min(_startPoint.Y, pos.Y));
                _currentRect.Width = Math.Abs(pos.X - _startPoint.X);
                _currentRect.Height = Math.Abs(pos.Y - _startPoint.Y);
            }
            else if (currentTool == EditorTool.Ellipse && _currentEllipse != null)
            {
                Canvas.SetLeft(_currentEllipse, Math.Min(_startPoint.X, pos.X));
                Canvas.SetTop(_currentEllipse, Math.Min(_startPoint.Y, pos.Y));
                _currentEllipse.Width = Math.Abs(pos.X - _startPoint.X);
                _currentEllipse.Height = Math.Abs(pos.Y - _startPoint.Y);
            }
        }

        private void DrawCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_isPanning)
            {
                _isPanning = false;
                DrawCanvas.ReleasePointerCapture(e.Pointer);
                UpdateCanvasCursor();
                e.Handled = true;
                return;
            }
            if (!_isDrawing) return;
            _isDrawing = false;

            if (ViewModel.CurrentTool == EditorTool.Crop && _cropOverlayRect != null)
            {
                if (_cropRect.Width >= 4 && _cropRect.Height >= 4)
                {
                    ViewModel.IsCropRectSelected = true;
                    ViewModel.CropSizeText = $"{(int)Math.Round(_cropRect.Width)} × {(int)Math.Round(_cropRect.Height)} px";
                }
                else
                {
                    ClearCropSelection();
                }
            }

            // IsCropRectSelected 確定後にキャプチャ解放することで、同期発火する PointerCaptureLost による枠消去を防ぐ
            DrawCanvas.ReleasePointerCapture(e.Pointer);

            _currentPolyline = null;
            _currentLine = null;
            _currentArrow = null;
            _currentRect = null;
            _currentEllipse = null;
            e.Handled = true;
        }

        private void ClearCropSelection()
        {
            if (_cropOverlayRect != null)
            {
                DrawCanvas?.Children.Remove(_cropOverlayRect);
                _cropOverlayRect = null;
            }
            _cropRect = default;
            if (ViewModel != null)
            {
                ViewModel.IsCropRectSelected = false;
                ViewModel.CropSizeText = "ドラッグして範囲を選択";
            }
        }

        private bool _isApplyingCrop;

        private async Task PerformApplyCropAsync()
        {
            if (_isApplyingCrop || !ViewModel.IsCropRectSelected || _currentImageBytes == null) return;
            _isApplyingCrop = true;
            try
            {
                var cropRect = _cropRect;
                ClearCropSelection();

                using var composited = GetCompositedBitmap();
                int x = Math.Clamp((int)Math.Round(cropRect.X), 0, Math.Max(0, composited.Width - 1));
                int y = Math.Clamp((int)Math.Round(cropRect.Y), 0, Math.Max(0, composited.Height - 1));
                int w = Math.Clamp((int)Math.Round(cropRect.Width), 1, composited.Width - x);
                int h = Math.Clamp((int)Math.Round(cropRect.Height), 1, composited.Height - y);

                using var cropped = new System.Drawing.Bitmap(w, h);
                using (var g = System.Drawing.Graphics.FromImage(cropped))
                {
                    g.DrawImage(composited,
                        new System.Drawing.Rectangle(0, 0, w, h),
                        new System.Drawing.Rectangle(x, y, w, h),
                        System.Drawing.GraphicsUnit.Pixel);
                }

                byte[] croppedBytes = await Task.Run(() => EncodeBitmap(cropped, "PNG", 100));
                _currentImageBytes = croppedBytes;

                using var randomAccessStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await randomAccessStream.WriteAsync(croppedBytes.AsBuffer());
                randomAccessStream.Seek(0);

                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(randomAccessStream);
                CapturedImage.Source = bitmap;
                CapturedImage.Width = w;
                CapturedImage.Height = h;
                DrawCanvas.Width = w;
                DrawCanvas.Height = h;
                _loadedImgWidth = w;
                _loadedImgHeight = h;

                DrawCanvas.Children.Clear();
                _undoStack.Clear();
                _redoStack.Clear();
                _stepNumber = 1;
                UpdateUndoRedoButtons();

                ViewModel.CurrentTool = EditorTool.Move;
                FitImageToViewport(w, h);
            }
            finally
            {
                _isApplyingCrop = false;
            }
        }

        private void DrawCanvas_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            // ポインタキャプチャ喪失時にパン・描画状態や未確定の切り取り枠・カーソルが固着するのを防ぐ
            _isPanning = false;
            _isDrawing = false;
            if (ViewModel.CurrentTool == EditorTool.Crop && !ViewModel.IsCropRectSelected)
            {
                ClearCropSelection();
            }
            _currentPolyline = null;
            _currentLine = null;
            _currentArrow = null;
            _currentRect = null;
            _currentEllipse = null;
            UpdateCanvasCursor();
        }

        private void SyncUndoStackWithCanvas()
        {
            if (_undoStack.Count == 0) return;

            var activeElements = new System.Collections.Generic.HashSet<UIElement>(DrawCanvas.Children);
            var remaining = _undoStack.Reverse().Where(activeElements.Contains).ToList();
            _undoStack.Clear();
            foreach (var el in remaining)
            {
                _undoStack.Push(el);
            }
        }

        private void DrawStepNumber(Windows.Foundation.Point position)
        {
            var grid = new Grid
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(16),
                Background = ViewModel.SelectedColorBrush
            };

            var text = new TextBlock
            {
                Text = _stepNumber.ToString(),
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                FontSize = 16
            };
            grid.Children.Add(text);
            
            Canvas.SetLeft(grid, position.X - 16);
            Canvas.SetTop(grid, position.Y - 16);
            DrawCanvas.Children.Add(grid);
            
            grid.Tag = "StepNumber";
            
            _undoStack.Push(grid);
            _stepNumber++;
        }

        private void PerformClear()
        {
            DrawCanvas.Children.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _stepNumber = 1;
            UpdateUndoRedoButtons();
        }

        private async Task PerformSaveAsync()
        {
            var app = (App)Application.Current;
            var settings = app.Services.GetRequiredService<Caiqelle.Services.SettingsManager>();
            string format = settings.ImageFormat;
            int quality = settings.JpegQuality;

            using var bmp = GetCompositedBitmap();
            byte[] finalBytes = await Task.Run(() => EncodeBitmap(bmp, format, quality));

            await app.ShowImageFolderSelectionAsync(finalBytes);
        }

        private static System.Drawing.Color ToDrawingColor(Brush? brush, System.Drawing.Color fallback)
        {
            if (brush is SolidColorBrush sb)
            {
                return System.Drawing.Color.FromArgb(sb.Color.A, sb.Color.R, sb.Color.G, sb.Color.B);
            }
            return fallback;
        }

        private static System.Drawing.Pen CreateRoundedPen(Brush? brush, double thickness)
        {
            var color = ToDrawingColor(brush, System.Drawing.Color.Red);
            var pen = new System.Drawing.Pen(color, (float)(thickness > 0 ? thickness : 4));
            pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
            pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
            return pen;
        }

        private System.Drawing.Bitmap GetCompositedBitmap()
        {
            if (_currentImageBytes == null) return new System.Drawing.Bitmap(1, 1);

            using var ms = new MemoryStream(_currentImageBytes);
            using var src = new System.Drawing.Bitmap(ms);
            // Stream 依存やインデックス形式を回避するため 32bppArgb の独立した Bitmap に複製
            var bmp = new System.Drawing.Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.DrawImage(src, 0, 0, src.Width, src.Height);

            if (DrawCanvas.Children.Count == 0) return bmp;

            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            using var font = new System.Drawing.Font("Arial", 18, System.Drawing.FontStyle.Bold);
            using var brushText = new System.Drawing.SolidBrush(System.Drawing.Color.White);

            foreach (var child in DrawCanvas.Children)
            {
                if (child is Polyline polyline && polyline.Points.Count > 1)
                {
                    using var pen = CreateRoundedPen(polyline.Stroke, polyline.StrokeThickness);
                    var pts = new System.Drawing.PointF[polyline.Points.Count];
                    for (int i = 0; i < polyline.Points.Count; i++)
                    {
                        pts[i] = new System.Drawing.PointF((float)polyline.Points[i].X, (float)polyline.Points[i].Y);
                    }
                    g.DrawLines(pen, pts);
                }
                else if (child is Microsoft.UI.Xaml.Shapes.Line line)
                {
                    using var pen = CreateRoundedPen(line.Stroke, line.StrokeThickness);
                    if (line.StrokeDashArray is { Count: > 0 })
                    {
                        pen.DashPattern = new float[] { 2f, 2f };
                        pen.DashCap = System.Drawing.Drawing2D.DashCap.Round;
                    }
                    g.DrawLine(pen, (float)line.X1, (float)line.Y1, (float)line.X2, (float)line.Y2);
                }
                else if (child is Microsoft.UI.Xaml.Shapes.Rectangle rect)
                {
                    if (rect.Tag?.ToString() == "CropPreview") continue;
                    if (rect.Fill is SolidColorBrush sb && sb.Color.A > 0)
                    {
                        using var b = new System.Drawing.SolidBrush(ToDrawingColor(sb, System.Drawing.Color.Red));
                        g.FillRectangle(b, (float)Canvas.GetLeft(rect), (float)Canvas.GetTop(rect), (float)rect.Width, (float)rect.Height);
                    }
                    if (rect.Stroke is SolidColorBrush sbStroke && sbStroke.Color.A > 0 && rect.StrokeThickness > 0)
                    {
                        using var p = new System.Drawing.Pen(ToDrawingColor(sbStroke, System.Drawing.Color.Red), (float)rect.StrokeThickness);
                        g.DrawRectangle(p, (float)Canvas.GetLeft(rect), (float)Canvas.GetTop(rect), (float)rect.Width, (float)rect.Height);
                    }
                }
                else if (child is Microsoft.UI.Xaml.Shapes.Ellipse ellipse)
                {
                    if (ellipse.Fill is SolidColorBrush sb && sb.Color.A > 0)
                    {
                        using var b = new System.Drawing.SolidBrush(ToDrawingColor(sb, System.Drawing.Color.Red));
                        g.FillEllipse(b, (float)Canvas.GetLeft(ellipse), (float)Canvas.GetTop(ellipse), (float)ellipse.Width, (float)ellipse.Height);
                    }
                    if (ellipse.Stroke is SolidColorBrush sbStroke && sbStroke.Color.A > 0 && ellipse.StrokeThickness > 0)
                    {
                        using var p = new System.Drawing.Pen(ToDrawingColor(sbStroke, System.Drawing.Color.Red), (float)ellipse.StrokeThickness);
                        g.DrawEllipse(p, (float)Canvas.GetLeft(ellipse), (float)Canvas.GetTop(ellipse), (float)ellipse.Width, (float)ellipse.Height);
                    }
                }
                else if (child is Microsoft.UI.Xaml.Shapes.Path path && path.Data is Microsoft.UI.Xaml.Media.PathGeometry pg)
                {
                    using var pen = CreateRoundedPen(path.Stroke, path.StrokeThickness);
                    foreach (var fig in pg.Figures)
                    {
                        var start = fig.StartPoint;
                        foreach (var seg in fig.Segments)
                        {
                            if (seg is Microsoft.UI.Xaml.Media.LineSegment ls)
                            {
                                g.DrawLine(pen, (float)start.X, (float)start.Y, (float)ls.Point.X, (float)ls.Point.Y);
                                start = ls.Point;
                            }
                        }
                    }
                }
                else if (child is Grid grid && grid.Tag?.ToString() == "StepNumber")
                {
                    float x = (float)Canvas.GetLeft(grid);
                    float y = (float)Canvas.GetTop(grid);
                    using var brushBg = new System.Drawing.SolidBrush(ToDrawingColor(grid.Background, System.Drawing.Color.Red));
                    g.FillEllipse(brushBg, x, y, 32, 32);

                    if (grid.Children.Count > 0 && grid.Children[0] is TextBlock tb)
                    {
                        using var sf = new System.Drawing.StringFormat { Alignment = System.Drawing.StringAlignment.Center, LineAlignment = System.Drawing.StringAlignment.Center };
                        g.DrawString(tb.Text, font, brushText, new System.Drawing.RectangleF(x, y, 32, 32), sf);
                    }
                }
            }

            return bmp;
        }

        private byte[] EncodeBitmap(System.Drawing.Bitmap bmp, string format, int quality)
        {
            using var ms = new MemoryStream();
            if (format.ToUpper() == "JPEG" || format.ToUpper() == "JPG")
            {
                var encoder = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                    .FirstOrDefault(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                if (encoder != null)
                {
                    using var encParams = new System.Drawing.Imaging.EncoderParameters(1);
                    using var qualityParam = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Math.Clamp(quality, 1, 100));
                    encParams.Param[0] = qualityParam;
                    bmp.Save(ms, encoder, encParams);
                }
                else
                {
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            else if (format.ToUpper() == "WEBP")
            {
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            }
            else
            {
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            }
            return ms.ToArray();
        }

        private void EditorWindow_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (ViewModel.IsCropSelected && ViewModel.IsCropRectSelected)
            {
                if (e.Key == Windows.System.VirtualKey.Enter)
                {
                    ViewModel.ApplyCropCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    ViewModel.CancelCropCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
            }

            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            bool isCtrlDown = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

            if (isCtrlDown)
            {
                if (e.Key == Windows.System.VirtualKey.S)
                {
                    ViewModel.SaveCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Windows.System.VirtualKey.C)
                {
                    ViewModel.CopyCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Windows.System.VirtualKey.Z)
                {
                    if (ViewModel.UndoCommand.CanExecute(null)) ViewModel.UndoCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Windows.System.VirtualKey.Y)
                {
                    if (ViewModel.RedoCommand.CanExecute(null)) ViewModel.RedoCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
            }
        }

        private async Task PerformCopyAsync()
        {
            var app = (App)Application.Current;
            var settings = app.Services.GetRequiredService<Caiqelle.Services.SettingsManager>();
            var clipboardService = app.Services.GetRequiredService<Caiqelle.Services.ClipboardService>();
            string format = settings.ImageFormat;
            int quality = settings.JpegQuality;

            using var bmp = GetCompositedBitmap();
            byte[] finalBytes = await Task.Run(() => EncodeBitmap(bmp, format, quality));

            await clipboardService.CopyImageAsync(finalBytes, showNotification: false, DispatcherQueue);
        }
    }
    
    public static class WindowExtensions
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        private const int SW_HIDE = 0;
        
        public static void Hide(this Window window)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            ShowWindow(hwnd, SW_HIDE);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int SW_SHOW = 5;

        public static void Show(this Window window)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            ShowWindow(hwnd, SW_SHOW);
            SetForegroundWindow(hwnd);
        }
    }
}
