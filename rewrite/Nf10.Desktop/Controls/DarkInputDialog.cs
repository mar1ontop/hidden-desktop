using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Automation;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Controls;

public class DarkInputDialog : Window
{
    private readonly TextBox _inputTextBox;
    public string InputText { get; private set; } = string.Empty;
    public bool Success { get; private set; } = false;

    public DarkInputDialog(string title, string message, string defaultText = "")
    {
        Title = title;
        Width = 380;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = Brushes.Transparent;
        BorderBrush = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        var mainBorder = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(12)
        };
        mainBorder.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        mainBorder.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var stack = new StackPanel();

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 10)
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        stack.Children.Add(titleText);

        var msgText = new TextBlock
        {
            Text = message,
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 15),
            TextWrapping = TextWrapping.Wrap
        };
        msgText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextCFCFCFBrush");
        stack.Children.Add(msgText);

        _inputTextBox = new TextBox
        {
            Text = defaultText,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 20)
        };
        
        _inputTextBox.SetResourceReference(TextBox.BackgroundProperty, "ThemeSurface141414Brush");
        _inputTextBox.SetResourceReference(TextBox.ForegroundProperty, "ThemeTextF2F2F2Brush");
        _inputTextBox.SetResourceReference(TextBox.BorderBrushProperty, "ThemeBorder2B2B2BBrush");
        _inputTextBox.Loaded += (s, e) => {
            _inputTextBox.Focus();
            _inputTextBox.SelectAll();
        };
        AutomationProperties.SetName(_inputTextBox, string.IsNullOrWhiteSpace(title) ? "Value" : title);
        AutomationProperties.SetHelpText(_inputTextBox, message ?? string.Empty);

        _inputTextBox.KeyDown += (s, e) => {
            if (e.Key == Key.Enter)
            {
                OnOk();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                OnCancel();
                e.Handled = true;
            }
        };
        stack.Children.Add(_inputTextBox);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var cancelStyle = Application.Current?.TryFindResource("DialogCancelButtonStyle") as Style
            ?? Application.Current?.TryFindResource("DialogMessageBoxButtonStyle") as Style;
        var okStyle = Application.Current?.TryFindResource("DialogMessageBoxButtonStyle") as Style;

        var cancelBtn = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            Width = 80,
            Height = 32,
            Margin = new Thickness(0, 0, 10, 0),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (cancelStyle != null) cancelBtn.Style = cancelStyle;
        cancelBtn.Click += (s, e) => OnCancel();
        buttonPanel.Children.Add(cancelBtn);

        var okBtn = new Button
        {
            Content = "Save",
            IsDefault = true,
            Width = 80,
            Height = 32,
            Margin = new Thickness(0),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (okStyle != null) okBtn.Style = okStyle;
        
        okBtn.SetResourceReference(Button.BackgroundProperty, "ThemeAccentBrush");
        okBtn.Click += (s, e) => OnOk();
        buttonPanel.Children.Add(okBtn);

        stack.Children.Add(buttonPanel);
        mainBorder.Child = stack;

        var translateTransform = new TranslateTransform(0, 4);
        var scaleTransform = new ScaleTransform(0.96, 0.96);
        mainBorder.RenderTransformOrigin = new Point(0.5, 0.5);
        mainBorder.RenderTransform = new TransformGroup
        {
            Children = { scaleTransform, translateTransform }
        };
        mainBorder.Opacity = 0;

        Content = mainBorder;

        Loaded += (s, e) => {
            DialogEntranceMotion.Play(mainBorder, scaleTransform, translateTransform, translateFromY: 4);
        };

        MouseLeftButtonDown += (s, e) => {
            if (e.ButtonState != MouseButtonState.Pressed
                || (e.OriginalSource is DependencyObject source && WindowDragHelper.IsInsideInputAwareControl(source)))
            {
                return;
            }

            try { DragMove(); } catch { }
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                OnCancel();
                e.Handled = true;
            }
        };
    }

    private void OnOk()
    {
        if (string.IsNullOrWhiteSpace(_inputTextBox.Text)) return;
        InputText = _inputTextBox.Text.Trim();
        Success = true;
        Close();
    }

    private void OnCancel()
    {
        Success = false;
        Close();
    }

    public static (bool Success, string Text) Show(Window owner, string title, string message, string defaultText = "")
    {
        var dlg = new DarkInputDialog(title, message, defaultText);
        if (owner is { IsLoaded: true })
        {
            dlg.Owner = owner;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        dlg.ShowDialog();
        return (dlg.Success, dlg.InputText);
    }
}
