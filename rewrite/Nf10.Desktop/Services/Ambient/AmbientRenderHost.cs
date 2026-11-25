using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Nf10.Desktop.Services.Ambient;

internal sealed class AmbientRenderHost
{
    public required FrameworkElement Root { get; init; }
    public required AmbientSideLayer LayerA { get; init; }
    public required AmbientSideLayer LayerB { get; init; }
    public required UIElement VignetteLayer { get; init; }
    public required UIElement DarkenLayer { get; init; }
    public Canvas? LeftBlobCanvas { get; init; }
    public Canvas? RightBlobCanvas { get; init; }
    public Func<bool>? IsPresentationActive { get; init; }
}

internal sealed class AmbientSideLayer
{
    public required Border LeftSide { get; init; }
    public required Border RightSide { get; init; }
    public required GradientStop LeftDominant { get; init; }
    public required GradientStop LeftSecondary { get; init; }
    public required GradientStop LeftAccent { get; init; }
    public required GradientStop LeftEdge { get; init; }
    public required GradientStop RightDominant { get; init; }
    public required GradientStop RightSecondary { get; init; }
    public required GradientStop RightAccent { get; init; }
    public required GradientStop RightEdge { get; init; }
    public Border? LeftGutter { get; init; }
    public Border? RightGutter { get; init; }
    public SolidColorBrush? LeftGutterBrush { get; set; }
    public SolidColorBrush? RightGutterBrush { get; set; }


    public LinearGradientBrush? LeftGutterBrushRef { get; set; }
    public LinearGradientBrush? RightGutterBrushRef { get; set; }
}
