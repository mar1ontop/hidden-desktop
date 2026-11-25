using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Nf10.Core.Models;
using Nf10.Desktop.Controls;

namespace Nf10.Desktop.Services;

public static class LightNovelNarratorPrompts
{
    private static int _offerGate;

    public static async Task OfferOnFirstLightNovelOpenAsync(Window owner)
    {
        var prefs = UserPreferencesService.Instance;
        if (prefs.AppMediaMode != AppMediaMode.LightNovel)
        {
            return;
        }

        if (LightNovelNarrator.IsInstalled)
        {
            prefs.LightNovelNarratorOfferSeen = true;
            return;
        }

        if (prefs.LightNovelNarratorOfferSeen)
        {
            return;
        }

        if (Interlocked.Exchange(ref _offerGate, 1) == 1)
        {
            return;
        }

        try
        {
            var choice = DarkMessageBox.Show(
                owner,
                "Narrator voices",
                "Light novel chapters can be read aloud. The shared narrator model download is about 350 MB. You can listen to short voice samples and choose your default first. Install the narrator?",
                "Yes",
                "No");
            if (string.Equals(choice, "No", StringComparison.Ordinal))
            {
                var skipChoice = DarkMessageBox.Show(
                    owner,
                    "Skip narrator setup?",
                    "Are you sure you want to skip the narrator? You can install the shared voice model later from Settings.",
                    "Yes, skip",
                    "No, go back");
                if (string.Equals(skipChoice, "Yes, skip", StringComparison.Ordinal))
                {
                    prefs.LightNovelNarratorOfferSeen = true;
                }

                return;
            }

            if (!string.Equals(choice, "Yes", StringComparison.Ordinal))
            {
                return;
            }

            if (await InstallAndPreviewAsync(owner).ConfigureAwait(true))
            {
                prefs.LightNovelNarratorOfferSeen = true;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _offerGate, 0);
        }
    }

    public static Task<bool> InstallAndPreviewAsync(Window owner) => InstallCoreAsync(owner, showVoiceSamples: true);

    public static Task<bool> InstallVoicesAsync(Window owner) => InstallCoreAsync(owner, showVoiceSamples: false);

    private static async Task<bool> InstallCoreAsync(Window owner, bool showVoiceSamples)
    {
        if (showVoiceSamples && !ShowVoiceSamples(owner, continueToInstall: true))
        {
            return false;
        }

        var progressWindow = new NarratorProgressWindow();
        if (owner.IsLoaded)
        {
            progressWindow.Owner = owner;
        }

        progressWindow.Show();
        try
        {
            await LightNovelNarrator.InstallAsync(progressWindow.Progress, progressWindow.Cancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (progressWindow.IsVisible)
            {
                progressWindow.Close();
            }
        }

        if (!LightNovelNarrator.IsInstalled)
        {
            return false;
        }

        await ShowNarratorSetupAsync(owner).ConfigureAwait(true);
        return true;
    }

    public static bool ShowVoiceSamples(Window owner, bool continueToInstall = false)
    {
        var window = new NarratorVoiceSamplesWindow(continueToInstall) { Owner = owner };
        return window.ShowDialog() == true;
    }

    public static async Task PreviewSelectedAsync(CancellationToken cancellationToken, Action<string>? phase = null)
    {
        var voice = LightNovelNarrator.VoiceOrDefault(UserPreferencesService.Instance.LightNovelNarratorVoice);
        phase?.Invoke(LightNovelNarrator.IsEngineReady
            ? $"Preparing {voice.Name}…"
            : $"Loading {voice.Name}…");
        if (!LightNovelNarrator.IsEngineReady)
        {
            await LightNovelNarrator.WarmupAsync(cancellationToken).ConfigureAwait(true);
        }

        await LightNovelNarrator.PreviewAsync(voice, cancellationToken, phase).ConfigureAwait(true);
    }

    private static async Task ShowNarratorSetupAsync(Window owner)
    {
        var window = new NarratorSetupWindow();
        window.Owner = owner;
        window.Show();
        try
        {
            window.SetStatus("Voices installed. Choose your settings and preview the selected voice.");
        }
        finally
        {
            await window.Completion.ConfigureAwait(true);
        }
    }

    private sealed class NarratorProgressWindow : Window
    {
        private readonly TextBlock _status;

        public NarratorProgressWindow()
        {
            SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
            Title = "Installing narrator voices";
            Width = 440;
            Height = 180;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = Brush("ThemePrimaryBlackBrush", Color.FromRgb(0, 0, 0));
            Foreground = Brush("ThemeTextF2F2F2Brush", Color.FromRgb(242, 242, 242));
            FontFamily = new FontFamily("Segoe UI Variable Display");
            Cancellation = new CancellationTokenSource();
            _status = new TextBlock
            {
                Text = $"Downloading the shared voice model… 0 / ~{FormatMegabytes(LightNovelNarrator.ModelArchiveSizeBytes)} MB",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(24, 24, 24, 12),
                FontSize = 14,
            };
            var cancel = new Button
            {
                Content = "Cancel",
                Width = 96,
                Height = 34,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(24),
            };
            if (Application.Current?.TryFindResource("SharedDarkButtonStyle") is Style style)
            {
                cancel.Style = style;
            }

            cancel.Click += (_, _) => Close();
            var panel = new DockPanel();
            DockPanel.SetDock(cancel, Dock.Bottom);
            panel.Children.Add(cancel);
            panel.Children.Add(_status);
            Content = panel;
            Closed += (_, _) => Cancellation.Cancel();
            Progress = new Progress<string>(text => _status.Text = text);
        }

        public CancellationTokenSource Cancellation { get; }
        public IProgress<string> Progress { get; }

        private static Brush Brush(string key, Color fallback) =>
            Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / 1_000_000d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class NarratorVoiceSamplesWindow : Window
    {
        private readonly ComboBox _voice;
        private readonly TextBlock _status;
        private readonly MediaPlayer _player = new();
        private readonly string _samplePath = Path.Combine(Path.GetTempPath(), "hidden-voice-sample-" + Guid.NewGuid().ToString("N") + ".wav");
        private bool _continueToInstall;

        public NarratorVoiceSamplesWindow(bool continueToInstall)
        {
            _continueToInstall = continueToInstall;
            SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
            Title = "Narrator voice samples";
            Width = 500;
            Height = 320;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = Brush("ThemeSurface0D0D0DBrush", Color.FromRgb(13, 13, 13));
            Foreground = Brush("ThemeTextF2F2F2Brush", Color.FromRgb(242, 242, 242));
            FontFamily = new FontFamily("Segoe UI Variable Display");

            var preferences = UserPreferencesService.Instance;
            _voice = new ComboBox
            {
                Height = 34,
                Style = SharedStyle("SharedComboBoxStyle"),
                ItemContainerStyle = SharedStyle("SharedComboBoxItemStyle"),
                Margin = new Thickness(0, 8, 0, 12),
            };
            foreach (var voice in LightNovelNarrator.Voices)
            {
                _voice.Items.Add(new ComboBoxItem
                {
                    Content = $"{voice.Name} — {voice.Kind.ToLowerInvariant()}",
                    Tag = voice.Id,
                });
            }
            _voice.SelectedItem = _voice.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                string.Equals(item.Tag as string, preferences.LightNovelNarratorVoice, StringComparison.Ordinal));

            _status = new TextBlock
            {
                Text = "Nicole is selected first. Preview any voice.",
                Foreground = Brush("ThemeTextA9A9A9Brush", Color.FromRgb(169, 169, 169)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 18),
                FontSize = 12,
            };
            var preview = MakeButton("Preview sample");
            preview.Click += async (_, _) => await PlaySampleAsync(preview);
            var choose = MakeButton(continueToInstall ? "Use voice and continue" : "Set as default");
            choose.Click += (_, _) =>
            {
                SaveSelection();
                DialogResult = true;
                Close();
            };
            var close = MakeButton(continueToInstall ? "Cancel" : "Close");
            close.Click += (_, _) => Close();
            var actions = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            preview.Margin = new Thickness(0);
            choose.Margin = new Thickness(8, 0, 0, 0);
            close.Margin = new Thickness(8, 0, 0, 0);
            AddAction(preview, 1);
            AddAction(choose, 2);
            AddAction(close, 3);

            void AddAction(Button button, int column)
            {
                Grid.SetColumn(button, column);
                actions.Children.Add(button);
            }

            var content = new StackPanel { Margin = new Thickness(22) };
            content.Children.Add(new TextBlock
            {
                Text = "Preview narrator voices",
                FontSize = 19,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8),
            });
            content.Children.Add(new TextBlock
            {
                Text = "Choose a voice and preview it.",
                Foreground = Brush("ThemeTextA9A9A9Brush", Color.FromRgb(169, 169, 169)),
                FontSize = 12,
            });
            content.Children.Add(_voice);
            content.Children.Add(_status);
            content.Children.Add(actions);
            Content = new Border
            {
                Background = Brush("ThemeSurface111111Brush", Color.FromRgb(17, 17, 17)),
                BorderBrush = Brush("ThemeBorder232323Brush", Color.FromRgb(35, 35, 35)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = content,
            };
            _player.MediaEnded += (_, _) =>
            {
                StopSample();
                TryDeleteSample();
                if (IsVisible)
                {
                    _status.Text = "Sample finished. Choose another voice to preview it.";
                }
            };
            _player.MediaFailed += (_, args) =>
            {
                StopSample();
                TryDeleteSample();
                if (IsVisible)
                {
                    _status.Text = $"Could not play this sample: {args.ErrorException?.Message ?? "audio playback failed"}";
                }
            };
            Closed += (_, _) =>
            {
                StopSample();
                _player.Close();
                TryDeleteSample();
            };
        }

        private async Task PlaySampleAsync(Button button)
        {
            if (_voice.SelectedItem is not ComboBoxItem item || item.Tag is not string id)
            {
                return;
            }

            button.IsEnabled = false;
            try
            {
                StopSample();
                var resource = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/Narrator/Previews/{id}.wav"));
                if (resource == null)
                {
                    throw new InvalidOperationException("This narrator sample is missing from the app resources.");
                }

                await using (resource.Stream)
                await using (var output = new FileStream(_samplePath, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    await resource.Stream.CopyToAsync(output);
                }

                _player.Open(new Uri(_samplePath));
                _player.Play();
                _status.Text = $"Playing {item.Content}…";
            }
            catch (Exception ex)
            {
                _status.Text = $"Could not play this sample: {ex.Message}";
            }
            finally
            {
                button.IsEnabled = true;
            }
        }

        private void SaveSelection()
        {
            if (_voice.SelectedItem is ComboBoxItem item)
            {
                UserPreferencesService.Instance.LightNovelNarratorVoice = item.Tag as string ?? UserPreferencesService.DefaultLightNovelNarratorVoice;
            }
        }

        private void StopSample()
        {
            try
            {
                _player.Stop();
                _player.Close();
            }
            catch (Exception)
            {
            }
        }

        private void TryDeleteSample()
        {
            try { File.Delete(_samplePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static Button MakeButton(string text) => new()
        {
            Content = text,
            MinWidth = 92,
            Height = 34,
            Padding = new Thickness(10, 0, 10, 0),
            Style = SharedStyle("SharedDarkButtonStyle"),
        };

        private static Style? SharedStyle(string key) => Application.Current?.TryFindResource(key) as Style;

        private static Brush Brush(string key, Color fallback) =>
            Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
    }

    private sealed class NarratorSetupWindow : Window
    {
        private readonly TextBlock _status;
        private readonly TextBlock _speedLabel;
        private readonly TextBlock _pauseLabel;
        private readonly TextBlock _volumeLabel;
        private readonly Slider _speed;
        private readonly Slider _pause;
        private readonly Slider _volume;
        private readonly ComboBox _voice;
        private readonly Button _preview;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public NarratorSetupWindow()
        {
            SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
            Title = "Set up narrator";
            Width = 520;
            Height = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = Brush("ThemeSurface0D0D0DBrush", Color.FromRgb(13, 13, 13));
            Foreground = Brush("ThemeTextF2F2F2Brush", Color.FromRgb(242, 242, 242));
            FontFamily = new FontFamily("Segoe UI Variable Display");
            _voice = new ComboBox
            {
                Height = 34,
                MinWidth = 250,
                Style = SharedStyle("SharedComboBoxStyle"),
                ItemContainerStyle = SharedStyle("SharedComboBoxItemStyle"),
                Margin = new Thickness(0, 0, 0, 16),
            };
            foreach (var voice in LightNovelNarrator.Voices)
            {
                _voice.Items.Add(new ComboBoxItem { Content = $"{voice.Name} — {voice.Kind.ToLowerInvariant()}", Tag = voice.Id });
            }

            var preferences = UserPreferencesService.Instance;
            _voice.SelectedItem = _voice.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                string.Equals(item.Tag as string, preferences.LightNovelNarratorVoice, StringComparison.Ordinal));
            _voice.SelectionChanged += (_, _) =>
            {
                if (_voice.SelectedItem is ComboBoxItem item)
                    preferences.LightNovelNarratorVoice = item.Tag as string ?? UserPreferencesService.DefaultLightNovelNarratorVoice;
            };

            _speed = CreateSlider(0.7, 1.5, 0.05, preferences.LightNovelNarratorSpeed);
            _pause = CreateSlider(0, 2, 0.1, preferences.LightNovelNarratorParagraphPauseSeconds);
            _volume = CreateSlider(0, 1, 0.05, preferences.LightNovelNarratorVolume);
            _speedLabel = CreateLabel();
            _pauseLabel = CreateLabel();
            _volumeLabel = CreateLabel();
            _speed.ValueChanged += (_, _) => { preferences.LightNovelNarratorSpeed = _speed.Value; UpdateLabels(); };
            _pause.ValueChanged += (_, _) => { preferences.LightNovelNarratorParagraphPauseSeconds = _pause.Value; UpdateLabels(); };
            _volume.ValueChanged += (_, _) => { preferences.LightNovelNarratorVolume = _volume.Value; UpdateLabels(); };
            UpdateLabels();

            _status = new TextBlock
            {
                Text = "Choose settings and preview the selected voice.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 18),
                FontSize = 12,
                Foreground = Brush("ThemeTextA9A9A9Brush", Color.FromRgb(169, 169, 169)),
            };
            _preview = MakeButton("Preview", "Preview selected narrator voice");
            _preview.Click += async (_, _) =>
            {
                _preview.IsEnabled = false;
                try
                {
                    await PreviewSelectedAsync(_cancellation.Token, SetStatus).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    SetStatus($"Preview failed: {ex.Message}");
                }
                finally
                {
                    if (IsVisible) _preview.IsEnabled = true;
                }
            };

            var close = MakeButton("Done", "Finish narrator setup");
            close.Click += (_, _) => Close();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(_preview);
            close.Margin = new Thickness(8, 0, 0, 0);
            actions.Children.Add(close);

            var content = new StackPanel { Margin = new Thickness(24) };
            content.Children.Add(new TextBlock
            {
                Text = "Your narrator is ready",
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 6),
            });
            content.Children.Add(new TextBlock
            {
                Text = "Pick a voice, set its pace and volume, then preview it.",
                FontSize = 12,
                Foreground = Brush("ThemeTextA9A9A9Brush", Color.FromRgb(169, 169, 169)),
                Margin = new Thickness(0, 0, 0, 22),
            });
            content.Children.Add(CreateLabel("Voice"));
            content.Children.Add(_voice);
            content.Children.Add(_speedLabel);
            content.Children.Add(_speed);
            content.Children.Add(_pauseLabel);
            content.Children.Add(_pause);
            content.Children.Add(_volumeLabel);
            content.Children.Add(_volume);
            content.Children.Add(_status);
            content.Children.Add(actions);
            Content = new Border
            {
                Background = Brush("ThemeSurface111111Brush", Color.FromRgb(17, 17, 17)),
                BorderBrush = Brush("ThemeBorder232323Brush", Color.FromRgb(35, 35, 35)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = content,
            };
            Closed += (_, _) =>
            {
                _cancellation.Cancel();
                LightNovelNarrator.Stop();
                _completion.TrySetResult();
            };
        }

        public Task Completion => _completion.Task;

        public void SetStatus(string text) => _status.Text = text;

        private void UpdateLabels()
        {
            _speedLabel.Text = $"Speaking speed {_speed.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}×";
            _pauseLabel.Text = $"Paragraph pause {_pause.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} seconds";
            _volumeLabel.Text = $"Narrator volume {(_volume.Value * 100).ToString("0", System.Globalization.CultureInfo.InvariantCulture)}%";
        }

        private static Slider CreateSlider(double minimum, double maximum, double tick, double value) => new()
        {
            Style = SharedStyle("DarkSliderStyle"),
            Minimum = minimum,
            Maximum = maximum,
            TickFrequency = tick,
            IsSnapToTickEnabled = true,
            Value = value,
            MinHeight = 24,
            Margin = new Thickness(0, 0, 0, 12),
        };

        private static Style? SharedStyle(string key) =>
            Application.Current?.TryFindResource(key) as Style;

        private static TextBlock CreateLabel(string text = "") => new()
        {
            Text = text,
            Foreground = Brush("ThemeTextA9A9A9Brush", Color.FromRgb(169, 169, 169)),
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 6),
        };

        private static Button MakeButton(string text, string accessibleName)
        {
            var button = new Button
            {
                Content = text,
                MinWidth = 100,
                Height = 34,
                Padding = new Thickness(12, 0, 12, 0),
                Style = Application.Current?.TryFindResource("SharedDarkButtonStyle") as Style,
            };
            AutomationProperties.SetName(button, accessibleName);
            return button;
        }

        private static Brush Brush(string key, Color fallback) =>
            Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
    }
}
