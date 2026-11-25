using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

public partial class TextInputWindow : Window
{
    public string InputValue { get; private set; } = string.Empty;

    public TextInputWindow(string prompt, string title = "Input", string defaultValue = "")
    {
        InitializeComponent();
        Title = title ?? "Input";
        TitleText.Text = Title;
        PromptText.Text = prompt ?? string.Empty;
        InputText.Text = defaultValue ?? string.Empty;
        AutomationProperties.SetName(InputText, Title);
        AutomationProperties.SetHelpText(InputText, PromptText.Text);

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        DialogEntranceMotion.Play(DialogRoot);

        InputText.Focus();
        InputText.SelectAll();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        CommitAndClose();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitAndClose();
            e.Handled = true;
        }
    }

    private void CommitAndClose()
    {
        InputValue = (InputText.Text ?? string.Empty).Trim();
        DialogResult = true;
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
        catch
        {

        }
    }
}
