using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Nf10.Desktop;

public partial class UsernamePromptWindow : Window
{
    [GeneratedRegex("[^a-zA-Z0-9_]")]
    private static partial Regex InvalidUsernameCharsRegex();

    private static string StripInvalidUsernameChars(string value) => InvalidUsernameCharsRegex().Replace(value, string.Empty);

    public string? ChosenUsername { get; private set; }

    public UsernamePromptWindow(string suggestedUsername)
    {
        InitializeComponent();
        UsernameInput.Text = SanitizeSuggestedUsername(suggestedUsername);
        UsernameInput.KeyDown += OnUsernameInputKeyDown;
        UsernameInput.TextChanged += (_, _) => ClearValidationError();
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        UsernameInput.Focus();
        UsernameInput.SelectAll();
    }

    private static string SanitizeSuggestedUsername(string? suggestedUsername)
    {
        if (string.IsNullOrWhiteSpace(suggestedUsername))
        {
            return string.Empty;
        }

        var sanitized = StripInvalidUsernameChars(suggestedUsername.Trim());
        if (sanitized.Length > 32)
        {
            sanitized = sanitized[..32];
        }

        return sanitized.ToLowerInvariant();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
    }

    private void OnUsernameInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnContinueClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnContinueClick(object sender, RoutedEventArgs e)
    {
        var validation = UsernamePolicy.ValidateUsername(UsernameInput.Text);
        if (!validation.Ok || string.IsNullOrWhiteSpace(validation.Normalized))
        {
            ShowValidationError(validation.Message ?? "Choose a valid username.");
            return;
        }

        ChosenUsername = validation.Normalized;
        DialogResult = true;
    }

    private void ShowValidationError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        UsernameInput.Focus();
    }

    private void ClearValidationError()
    {
        if (ErrorText.Visibility != Visibility.Visible)
        {
            return;
        }

        ErrorText.Text = string.Empty;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnDragWindow(object sender, MouseButtonEventArgs e)
    {
        if (!WindowDragHelper.ShouldBeginDrag(e))
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {

        }
    }
}
