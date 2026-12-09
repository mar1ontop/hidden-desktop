using System.IO;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace Nf10.Desktop.Services;


[SupportedOSPlatform("windows")]
internal static class NewChapterCoverToast
{
    private static Window? _activeWpf;
    private static WinForms.Form? _activeWinForms;


    public static void Show(string title, string body, string? coverPath, int durationMs = 5200)
    {
        try
        {
            var app = Application.Current;
            if (app?.Dispatcher is Dispatcher dispatcher && !dispatcher.HasShutdownStarted)
            {
                if (dispatcher.CheckAccess())
                {
                    ShowWpf(title, body, coverPath, durationMs);
                }
                else
                {
                    _ = dispatcher.BeginInvoke(
                        DispatcherPriority.Normal,
                        () => ShowWpf(title, body, coverPath, durationMs));
                }

                return;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("notify.newchapter", $"WPF toast route failed: {ex.Message}");
        }

        try
        {
            ShowWinForms(title, body, coverPath, durationMs);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("notify.newchapter", $"WinForms toast failed: {ex.Message}");
        }
    }

    private static void ShowWpf(string title, string body, string? coverPath, int durationMs)
    {
        try
        {
            _activeWpf?.Close();
        }
        catch { }

        var window = new Window
        {
            Title = "Hidden",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Width = 380,
            Height = 104,
            ShowActivated = false,
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
        };
        card.SetResourceReference(Border.BackgroundProperty, "ThemeSurface181818Brush");
        card.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder3A3A3ABrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var coverBorder = new Border
        {
            Width = 72,
            Height = 72,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
        };

        coverBorder.SetResourceReference(Border.BackgroundProperty, "ThemeSurface222222Brush");
        var coverImage = TryLoadBitmap(coverPath);
        if (coverImage is not null)
        {
            coverBorder.Child = new Image
            {
                Source = coverImage,
                Stretch = Stretch.UniformToFill,
            };
        }
        else
        {
            var coverPlaceholder = new TextBlock
            {
                Text = "H",
                FontSize = 28,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            coverPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
            coverBorder.Child = coverPlaceholder;
        }

        Grid.SetColumn(coverBorder, 0);

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? "Hidden" : title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextCFCFCFBrush");
        textStack.Children.Add(titleBlock);
        var bodyBlock = new TextBlock
        {
            Text = body ?? string.Empty,
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            MaxHeight = 56,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        bodyBlock.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        textStack.Children.Add(bodyBlock);
        Grid.SetColumn(textStack, 1);

        grid.Children.Add(coverBorder);
        grid.Children.Add(textStack);
        card.Child = grid;
        window.Content = card;

        PositionBottomRight(window);
        window.Show();
        _activeWpf = window;

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 1500, 15000)),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                if (ReferenceEquals(_activeWpf, window))
                {
                    _activeWpf = null;
                }

                window.Close();
            }
            catch { }
        };
        timer.Start();
    }

    // theme-audit-begin: WinForms toast colour is the WPF theme brush, copied channel by channel.
    private static System.Drawing.Color ThemeWinFormsColor(string resourceKey, int r, int g, int b)
    {
        if (Application.Current?.TryFindResource(resourceKey) is SolidColorBrush brush)
        {
            var c = brush.Color;
            return System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);
        }

        return System.Drawing.Color.FromArgb(r, g, b);
    }
    // theme-audit-end

    private static void PositionBottomRight(Window window)
    {
        try
        {
            var work = SystemParameters.WorkArea;
            window.Left = work.Right - window.Width - 18;
            window.Top = work.Bottom - window.Height - 18;
        }
        catch
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private static BitmapImage? TryLoadBitmap(string? coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
        {
            return null;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(coverPath, UriKind.Absolute);
            bmp.DecodePixelWidth = 160;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void ShowWinForms(string title, string body, string? coverPath, int durationMs)
    {
        void ShowCore()
        {
            try
            {
                _activeWinForms?.Close();
            }
            catch { }

            var form = new WinForms.Form
            {
                FormBorderStyle = WinForms.FormBorderStyle.None,
                ShowInTaskbar = false,
                TopMost = true,
                StartPosition = WinForms.FormStartPosition.Manual,
                Size = new System.Drawing.Size(380, 104),
                BackColor = ThemeWinFormsColor("ThemeSurface141414Brush", 20, 20, 20),
                Padding = new WinForms.Padding(12),
            };

            var work = WinForms.Screen.PrimaryScreen?.WorkingArea
                       ?? new System.Drawing.Rectangle(0, 0, 1280, 720);
            form.Location = new System.Drawing.Point(
                work.Right - form.Width - 18,
                work.Bottom - form.Height - 18);

            var pic = new WinForms.PictureBox
            {
                Size = new System.Drawing.Size(72, 72),
                Location = new System.Drawing.Point(12, 16),
                SizeMode = WinForms.PictureBoxSizeMode.Zoom,
                BackColor = ThemeWinFormsColor("ThemeBorder2A2A2ABrush", 42, 42, 42),
            };

            System.Drawing.Image? coverImage = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
                {

                    using var src = System.Drawing.Image.FromFile(coverPath);
                    coverImage = new System.Drawing.Bitmap(src, new System.Drawing.Size(144, 144));
                    pic.Image = coverImage;
                }
            }
            catch { }

            var titleLabel = new WinForms.Label
            {
                Text = string.IsNullOrWhiteSpace(title) ? "Hidden" : title,
                ForeColor = ThemeWinFormsColor("ThemeTextCFCFCFBrush", 207, 207, 207),
                Font = new System.Drawing.Font("Segoe UI", 9f, System.Drawing.FontStyle.Bold),
                Location = new System.Drawing.Point(96, 16),
                Size = new System.Drawing.Size(268, 18),
            };
            var bodyLabel = new WinForms.Label
            {
                Text = body ?? string.Empty,
                ForeColor = ThemeWinFormsColor("ThemeTextF2F2F2Brush", 242, 242, 242),
                Font = new System.Drawing.Font("Segoe UI", 10f),
                Location = new System.Drawing.Point(96, 38),
                Size = new System.Drawing.Size(268, 52),
            };

            form.Controls.Add(pic);
            form.Controls.Add(titleLabel);
            form.Controls.Add(bodyLabel);

            var timer = new WinForms.Timer { Interval = Math.Clamp(durationMs, 1500, 15000) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    form.Close();
                }
                catch { }
            };

            form.FormClosed += (_, _) =>
            {
                try { timer.Dispose(); } catch { }
                try { coverImage?.Dispose(); } catch { }
                if (ReferenceEquals(_activeWinForms, form))
                {
                    _activeWinForms = null;
                }
            };

            _activeWinForms = form;
            form.Show();
            timer.Start();


            if (Application.Current is null)
            {
                var end = Environment.TickCount64 + durationMs + 400;
                while (Environment.TickCount64 < end && !form.IsDisposed)
                {
                    WinForms.Application.DoEvents();
                    Thread.Sleep(30);
                }
            }
        }

        if (WinForms.Application.MessageLoop
            || Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            ShowCore();
            return;
        }

        var t = new Thread(() =>
        {
            try { ShowCore(); } catch { }
        })
        {
            IsBackground = true,
        };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(durationMs + 2000);
    }
}
