using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

public partial class MainWindow
{
    private string? _currentSeriesCoverUrl;
    private CancellationTokenSource? _seriesCoverModalCts;
    private bool _isSeriesCoverDragging;
    private Point _seriesCoverDragStart;

    private void OnSeriesCoverClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (string.IsNullOrWhiteSpace(_currentSeriesCoverUrl)) return;

        OpenSeriesCoverModal(_currentSeriesCoverUrl);
    }

    private void OnSeriesCoverBorderKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter && e.Key != Key.Space)
        {
            return;
        }

        e.Handled = true;
        if (!string.IsNullOrWhiteSpace(_currentSeriesCoverUrl))
        {
            OpenSeriesCoverModal(_currentSeriesCoverUrl);
        }
    }

    private void OnSeriesCoverBorderGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SeriesCoverBorder.SetResourceReference(Border.BorderBrushProperty, "ThemeInputActiveBorderBrush");
    }

    private void OnSeriesCoverBorderLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SeriesCoverBorder.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");
    }

    private async void OpenSeriesCoverModal(string coverUrl)
    {
        _seriesCoverModalCts?.Cancel();
        _seriesCoverModalCts?.Dispose();
        _seriesCoverModalCts = new CancellationTokenSource();
        var ct = _seriesCoverModalCts.Token;

        SeriesCoverModalImage.Source = GetCurrentSeriesThumbnailBitmap();
        UpdateCoverModalCardSize();
        ResetCoverModalMotionImmediate();

        SeriesCoverViewerModal.Visibility = Visibility.Visible;
        SeriesCoverModalCloseButton.Focus();

        try
        {
            var highRes = await ImageCacheService.Instance.GetBitmapAsync(coverUrl, 2048, ct: ct).ConfigureAwait(true);
            if (!ct.IsCancellationRequested && highRes is not null && SeriesCoverViewerModal.Visibility == Visibility.Visible)
            {
                SeriesCoverModalImage.Source = highRes;
                UpdateCoverModalCardSize();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("series.cover", $"High-res cover load failed: {ex.Message}");
        }
    }

    private BitmapSource? GetCurrentSeriesThumbnailBitmap()
    {
        if (SeriesCoverContentHost.Content is Grid grid)
        {
            foreach (var child in grid.Children)
            {
                if (child is Image { Source: BitmapSource bmp })
                    return bmp;
            }
        }
        else if (SeriesCoverContentHost.Content is Image { Source: BitmapSource directBmp })
        {
            return directBmp;
        }
        return null;
    }

    private void UpdateCoverModalCardSize()
    {
        var bmp = SeriesCoverModalImage.Source as BitmapSource;
        double aspect = bmp is { PixelWidth: > 0, PixelHeight: > 0 }
            ? (double)bmp.PixelWidth / bmp.PixelHeight
            : 0.70;

        double maxW = Math.Max(280, ActualWidth - 140);
        double maxH = Math.Max(360, ActualHeight - 160);

        double w = maxH * aspect;
        double h = maxH;
        if (w > maxW)
        {
            w = maxW;
            h = w / aspect;
        }

        SeriesCoverViewerCard.Width = Math.Round(w);
        SeriesCoverViewerCard.Height = Math.Round(h);
    }

    private void OnCloseSeriesCoverModalClick(object sender, RoutedEventArgs e)
    {
        CloseSeriesCoverModal();
    }

    private void OnSeriesCoverModalBackdropMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == SeriesCoverViewerModal)
        {
            CloseSeriesCoverModal();
        }
    }

    private void CloseSeriesCoverModal()
    {
        _isSeriesCoverDragging = false;
        if (SeriesCoverViewerCard.IsMouseCaptured)
        {
            SeriesCoverViewerCard.ReleaseMouseCapture();
        }

        _seriesCoverModalCts?.Cancel();
        _seriesCoverModalCts?.Dispose();
        _seriesCoverModalCts = null;

        SeriesCoverViewerModal.Visibility = Visibility.Collapsed;
        SeriesCoverModalImage.Source = null;
        ResetCoverModalMotionImmediate();
        if (SeriesCoverBorder.IsVisible)
        {
            SeriesCoverBorder.Focus();
        }
    }

    private void ResetCoverModalMotionImmediate()
    {
        SeriesCoverCardScale.ScaleX = 1.0;
        SeriesCoverCardScale.ScaleY = 1.0;
        SeriesCoverCardRotation.Angle = 0;
        SeriesCoverCardSkew.AngleX = 0;
        SeriesCoverCardSkew.AngleY = 0;
        SeriesCoverCardTranslation.X = 0;
        SeriesCoverCardTranslation.Y = 0;
        SeriesCoverShimmerOverlay.Opacity = 0;
    }

    private void OnSeriesCoverCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        _isSeriesCoverDragging = true;
        _seriesCoverDragStart = e.GetPosition(SeriesCoverViewerModal);
        SeriesCoverViewerCard.CaptureMouse();
        e.Handled = true;
    }

    private void OnSeriesCoverCardMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isSeriesCoverDragging || !SeriesCoverViewerCard.IsMouseCaptured)
            return;

        var current = e.GetPosition(SeriesCoverViewerModal);
        var dx = current.X - _seriesCoverDragStart.X;
        var dy = current.Y - _seriesCoverDragStart.Y;

        double cardW = Math.Max(100, SeriesCoverViewerCard.ActualWidth);
        double cardH = Math.Max(100, SeriesCoverViewerCard.ActualHeight);

        double nx = Math.Clamp(dx / (cardW * 0.45), -1.0, 1.0);
        double ny = Math.Clamp(dy / (cardH * 0.45), -1.0, 1.0);


        SeriesCoverCardScale.ScaleX = 1.03;
        SeriesCoverCardScale.ScaleY = 1.03;
        SeriesCoverCardRotation.Angle = nx * 7.5;
        SeriesCoverCardSkew.AngleX = -ny * 3.5;
        SeriesCoverCardSkew.AngleY = nx * 1.5;
        SeriesCoverCardTranslation.X = nx * 14.0;
        SeriesCoverCardTranslation.Y = ny * 14.0;


        double tiltMagnitude = Math.Sqrt(nx * nx + ny * ny);
        double sheenOpacity = Math.Clamp(tiltMagnitude * 0.65, 0.0, 0.60);
        SeriesCoverShimmerOverlay.Opacity = sheenOpacity;


        double center = 0.5 + (nx * 0.38);
        SeriesCoverShimmerStop1.Offset = Math.Max(0.0, center - 0.28);
        SeriesCoverShimmerStop2.Offset = Math.Clamp(center, 0.0, 1.0);
        SeriesCoverShimmerStop3.Offset = Math.Min(1.0, center + 0.28);


        SeriesCoverShimmerBrush.StartPoint = new Point(0, Math.Clamp(0.5 - ny * 0.35, 0.0, 1.0));
        SeriesCoverShimmerBrush.EndPoint = new Point(1, Math.Clamp(0.5 + ny * 0.35, 0.0, 1.0));

        e.Handled = true;
    }

    private void OnSeriesCoverCardMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isSeriesCoverDragging)
        {
            _isSeriesCoverDragging = false;
            SeriesCoverViewerCard.ReleaseMouseCapture();
            AnimateCoverModalReturnToRest();
            e.Handled = true;
        }
    }

    private void AnimateCoverModalReturnToRest()
    {
        if (UserPreferencesService.Instance.ReduceMotion)
        {
            ResetCoverModalMotionImmediate();
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(240);

        var rotAnim = new DoubleAnimation(0, dur) { EasingFunction = ease };
        var skewXAnim = new DoubleAnimation(0, dur) { EasingFunction = ease };
        var skewYAnim = new DoubleAnimation(0, dur) { EasingFunction = ease };
        var scaleXAnim = new DoubleAnimation(1.0, dur) { EasingFunction = ease };
        var scaleYAnim = new DoubleAnimation(1.0, dur) { EasingFunction = ease };
        var transXAnim = new DoubleAnimation(0, dur) { EasingFunction = ease };
        var transYAnim = new DoubleAnimation(0, dur) { EasingFunction = ease };
        var sheenAnim = new DoubleAnimation(0, dur) { EasingFunction = ease };

        SeriesCoverCardRotation.BeginAnimation(RotateTransform.AngleProperty, rotAnim);
        SeriesCoverCardSkew.BeginAnimation(SkewTransform.AngleXProperty, skewXAnim);
        SeriesCoverCardSkew.BeginAnimation(SkewTransform.AngleYProperty, skewYAnim);
        SeriesCoverCardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnim);
        SeriesCoverCardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYAnim);
        SeriesCoverCardTranslation.BeginAnimation(TranslateTransform.XProperty, transXAnim);
        SeriesCoverCardTranslation.BeginAnimation(TranslateTransform.YProperty, transYAnim);
        SeriesCoverShimmerOverlay.BeginAnimation(UIElement.OpacityProperty, sheenAnim);
    }
}
