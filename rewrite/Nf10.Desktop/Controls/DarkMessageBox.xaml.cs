using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Controls;

public partial class DarkMessageBox : Window
{
    private readonly string[] _buttons;
    private readonly string _message;
    private bool _isClosed;
    private DispatcherTimer? _copyFeedbackTimer;

    public string Result { get; private set; } = "Cancel";

    public bool DismissChecked => DismissCheckBox.IsChecked == true;

    public DarkMessageBox(string title, string message, string[] buttons, string? dismissOption = null)
    {
        _buttons = buttons is { Length: > 0 } ? buttons : ["OK"];
        _message = message ?? string.Empty;
        InitializeComponent();
        Title = title ?? string.Empty;
        TitleText.Text = Title;
        MessageText.Text = _message;
        if (!string.IsNullOrWhiteSpace(dismissOption))
        {
            DismissCheckBox.Visibility = Visibility.Visible;
            DismissCheckBox.Content = dismissOption;
        }

        if (ShouldOfferCopy(title, _message))
        {
            CopyButton.Visibility = Visibility.Visible;
        }

        if (!ShouldShowMessageIcon(title, _message))
        {
            MessageIcon.Visibility = Visibility.Collapsed;
        }

        var buttonStyle = TryFindResource("DialogMessageBoxButtonStyle") as Style;
        var defaultButtonCaption = ResolveDefaultButton(_buttons);

        foreach (var btnText in _buttons)
        {
            var caption = btnText;
            var btn = new Button
            {
                Content = caption,
            };

            if (buttonStyle != null)
            {
                btn.Style = buttonStyle;
            }

            if (string.Equals(caption, defaultButtonCaption, StringComparison.Ordinal))
            {
                btn.IsDefault = true;
            }

            btn.Click += (_, _) => CloseWithResult(caption);
            ButtonPanel.Children.Add(btn);
        }

        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    public static string Show(Window? owner, string title, string message, params string[] buttons)
    {
        if (buttons == null || buttons.Length == 0)
        {
            buttons = ["OK"];
        }

        var msgBox = new DarkMessageBox(title, message, buttons);
        var resolvedOwner = owner is { IsLoaded: true }
            ? owner
            : Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsLoaded);
        if (resolvedOwner != null)
        {
            msgBox.Owner = resolvedOwner;
        }
        else
        {
            msgBox.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        msgBox.ShowDialog();
        return msgBox.Result;
    }

    public static (string Result, bool DismissChecked) ShowWithDismissOption(
        Window? owner,
        string title,
        string message,
        string dismissOption,
        params string[] buttons)
    {
        if (buttons == null || buttons.Length == 0)
        {
            buttons = ["OK"];
        }

        var msgBox = new DarkMessageBox(title, message, buttons, dismissOption);
        var resolvedOwner = owner is { IsLoaded: true }
            ? owner
            : Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsLoaded);
        if (resolvedOwner != null)
        {
            msgBox.Owner = resolvedOwner;
        }
        else
        {
            msgBox.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        msgBox.ShowDialog();
        return (msgBox.Result, msgBox.DismissChecked);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        var defaultButton = ButtonPanel.Children
            .OfType<Button>()
            .FirstOrDefault(button => button.IsDefault)
            ?? ButtonPanel.Children.OfType<Button>().FirstOrDefault();

        defaultButton?.Focus();

        DialogEntranceMotion.Play(RootBorder, RootScaleTransform);
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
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

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        Closed -= OnClosed;
        PreviewKeyDown -= OnPreviewKeyDown;
        StopCopyFeedbackTimer();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C
            && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
            && CopyButton.Visibility == Visibility.Visible)
        {
            CopyMessageToClipboard();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape)
        {
            return;
        }

        CloseWithResult(ResolveEscapeResult());
        e.Handled = true;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        CopyMessageToClipboard();
    }

    private void CopyMessageToClipboard()
    {
        if (string.IsNullOrWhiteSpace(_message))
        {
            return;
        }

        try
        {
            Clipboard.SetText(_message);
            ShowCopyFeedback();
        }
        catch
        {

        }
    }

    private void ShowCopyFeedback()
    {
        CopyButton.Content = "Copied!";
        StopCopyFeedbackTimer();
        _copyFeedbackTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1.5),
        };
        _copyFeedbackTimer.Tick += OnCopyFeedbackTick;
        _copyFeedbackTimer.Start();
    }

    private void OnCopyFeedbackTick(object? sender, EventArgs e)
    {
        StopCopyFeedbackTimer();
        CopyButton.Content = "Copy error";
    }

    private void StopCopyFeedbackTimer()
    {
        if (_copyFeedbackTimer == null)
        {
            return;
        }

        _copyFeedbackTimer.Stop();
        _copyFeedbackTimer.Tick -= OnCopyFeedbackTick;
        _copyFeedbackTimer = null;
    }

    private string ResolveEscapeResult()
    {
        var dismissive = _buttons.FirstOrDefault(IsDismissiveButton);
        if (!string.IsNullOrEmpty(dismissive))
        {
            return dismissive;
        }

        return _buttons[^1];
    }

    private void CloseWithResult(string result)
    {
        if (_isClosed)
        {
            return;
        }

        _isClosed = true;
        Result = result;
        try
        {
            DialogResult = true;
        }
        catch (InvalidOperationException)
        {


        }
        Close();
    }

    private static string ResolveDefaultButton(string[] buttons)
    {
        var affirmative = buttons.FirstOrDefault(IsAffirmativeButton);
        if (!string.IsNullOrEmpty(affirmative))
        {
            return affirmative;
        }

        var dismissive = buttons.FirstOrDefault(IsDismissiveButton);
        if (!string.IsNullOrEmpty(dismissive))
        {
            return dismissive;
        }

        return buttons[^1];
    }

    private static bool IsAffirmativeButton(string caption) =>
        string.Equals(caption, "OK", StringComparison.OrdinalIgnoreCase)
        || string.Equals(caption, "Yes", StringComparison.OrdinalIgnoreCase);

    private static bool IsDismissiveButton(string caption) =>
        string.Equals(caption, "Cancel", StringComparison.OrdinalIgnoreCase)
        || string.Equals(caption, "No", StringComparison.OrdinalIgnoreCase)
        || string.Equals(caption, "Ignore", StringComparison.OrdinalIgnoreCase)
        || string.Equals(caption, "Continue", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldShowMessageIcon(string? title, string message) =>
        ShouldOfferCopy(title, message);

    private static bool ShouldOfferCopy(string? title, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (message.Contains('\n', StringComparison.Ordinal)
            || message.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            || message.Contains(" at ", StringComparison.Ordinal))
        {
            return true;
        }

        return IsErrorTitle(title);
    }

    private static bool IsErrorTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        return title.Contains("error", StringComparison.OrdinalIgnoreCase)
            || title.Contains("exception", StringComparison.OrdinalIgnoreCase)
            || title.Contains("fatal", StringComparison.OrdinalIgnoreCase)
            || title.Contains("crash", StringComparison.OrdinalIgnoreCase)
            || title.Contains("startup", StringComparison.OrdinalIgnoreCase);
    }
}
