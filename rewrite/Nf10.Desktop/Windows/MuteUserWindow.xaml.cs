using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Nf10.Desktop.Controls;

namespace Nf10.Desktop
{
    public partial class MuteUserWindow : Window
    {
        private const string CustomDateFormat = "yyyy-MM-dd HH:mm";

        public DateTime? SelectedExpirationUtc { get; private set; }
        public bool Confirmed { get; private set; }

        public MuteUserWindow(string displayName)
        {
            InitializeComponent();
            TitleText.Text = $"Mute User: {SanitizeDisplayName(displayName)}";
            CustomDateBox.Text = DateTime.Now.AddDays(1).ToString(CustomDateFormat, CultureInfo.InvariantCulture);

            PreviewKeyDown += OnPreviewKeyDown;
            Loaded += OnLoaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Loaded -= OnLoaded;
            CustomDateBox.Focus();
            CustomDateBox.SelectAll();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                OnCancelClick(sender, new RoutedEventArgs());
                e.Handled = true;
            }
        }

        private static string SanitizeDisplayName(string? displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
            {
                return "User";
            }

            var trimmed = displayName.Trim();
            if (trimmed.Length > 64)
            {
                trimmed = trimmed[..64];
            }

            return trimmed.Replace('\r', ' ').Replace('\n', ' ');
        }

        private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!WindowDragHelper.ShouldBeginDrag(e))
            {
                return;
            }

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {

            }
        }

        private void OnPreset1DayClick(object sender, RoutedEventArgs e) => ApplyDayPreset(1);

        private void OnPreset3DayClick(object sender, RoutedEventArgs e) => ApplyDayPreset(3);

        private void OnPreset7DayClick(object sender, RoutedEventArgs e) => ApplyDayPreset(7);

        private void ApplyDayPreset(int days)
        {
            SelectedExpirationUtc = DateTime.Now.AddDays(days).ToUniversalTime();
            Confirmed = true;
            DialogResult = true;
            Close();
        }

        private void OnPresetPermanentClick(object sender, RoutedEventArgs e)
        {
            SelectedExpirationUtc = null;
            Confirmed = true;
            DialogResult = true;
            Close();
        }

        private void OnCustomDateKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnApplyCustomClick(sender, new RoutedEventArgs());
                e.Handled = true;
            }
        }

        private void OnApplyCustomClick(object sender, RoutedEventArgs e)
        {
            if (!TryCommitCustomExpiration())
            {
                return;
            }

            Confirmed = true;
            DialogResult = true;
            Close();
        }

        private bool TryCommitCustomExpiration()
        {
            var input = (CustomDateBox.Text ?? string.Empty).Trim();
            if (!DateTime.TryParseExact(
                    input,
                    CustomDateFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out var localDate))
            {
                DarkMessageBox.Show(this, "Invalid Date Format", "Please enter a valid date in format YYYY-MM-DD HH:MM.", "OK");
                return false;
            }

            if (localDate <= DateTime.Now)
            {
                DarkMessageBox.Show(this, "Invalid Time", "Expiration time must be in the future.", "OK");
                return false;
            }

            SelectedExpirationUtc = localDate.ToUniversalTime();
            return true;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            Confirmed = false;
            DialogResult = false;
            Close();
        }
    }
}
