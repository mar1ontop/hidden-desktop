using System;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Nf10.Desktop.Services.Ambient;


internal sealed class FluidAmbientEffect : ShaderEffect
{
    private static readonly PixelShader Shader = CreatePixelShader();

    private static PixelShader CreatePixelShader()
    {
        var ps = new PixelShader();
        try
        {
            if (!UriParser.IsKnownScheme("pack"))
            {
                _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
            }
            ps.UriSource = new Uri(
                "pack://application:,,,/Hidden;component/Services/Ambient/FluidAmbientShader.ps",
                UriKind.Absolute);
        }
        catch
        {

        }
        ps.Freeze();
        return ps;
    }

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty("Input", typeof(FluidAmbientEffect), 0);

    public static readonly DependencyProperty SecondaryInputProperty =
        RegisterPixelShaderSamplerProperty("SecondaryInput", typeof(FluidAmbientEffect), 1);

    public static readonly DependencyProperty TimeProperty =
        DependencyProperty.Register("Time", typeof(double), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty IntensityProperty =
        DependencyProperty.Register("Intensity", typeof(double), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(1.0, PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty DominantColorProperty =
        DependencyProperty.Register("DominantColor", typeof(Color), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(Colors.Black, PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty AccentColorProperty =
        DependencyProperty.Register("AccentColor", typeof(Color), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(Colors.Black, PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty DeepColorProperty =
        DependencyProperty.Register("DeepColor", typeof(Color), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(Colors.Black, PixelShaderConstantCallback(4)));

    public static readonly DependencyProperty ScrollOffsetProperty =
        DependencyProperty.Register("ScrollOffset", typeof(double), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(5)));

    public static readonly DependencyProperty ScrollVelocityProperty =
        DependencyProperty.Register("ScrollVelocity", typeof(double), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(6)));

    public static readonly DependencyProperty TextureBlendProperty =
        DependencyProperty.Register("TextureBlend", typeof(double), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(7)));

    public static readonly DependencyProperty ShapeStyleProperty =
        DependencyProperty.Register("ShapeStyle", typeof(double), typeof(FluidAmbientEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(8)));

    public FluidAmbientEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(SecondaryInputProperty);
        UpdateShaderValue(TimeProperty);
        UpdateShaderValue(IntensityProperty);
        UpdateShaderValue(DominantColorProperty);
        UpdateShaderValue(AccentColorProperty);
        UpdateShaderValue(DeepColorProperty);
        UpdateShaderValue(ScrollOffsetProperty);
        UpdateShaderValue(ScrollVelocityProperty);
        UpdateShaderValue(TextureBlendProperty);
        UpdateShaderValue(ShapeStyleProperty);
    }

    public Brush? Input
    {
        get => (Brush?)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public double Time
    {
        get => (double)GetValue(TimeProperty);
        set => SetValue(TimeProperty, value);
    }

    public double Intensity
    {
        get => (double)GetValue(IntensityProperty);
        set => SetValue(IntensityProperty, value);
    }

    public Color DominantColor
    {
        get => (Color)GetValue(DominantColorProperty);
        set => SetValue(DominantColorProperty, value);
    }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public Color DeepColor
    {
        get => (Color)GetValue(DeepColorProperty);
        set => SetValue(DeepColorProperty, value);
    }

    public double ScrollOffset
    {
        get => (double)GetValue(ScrollOffsetProperty);
        set => SetValue(ScrollOffsetProperty, value);
    }

    public double ScrollVelocity
    {
        get => (double)GetValue(ScrollVelocityProperty);
        set => SetValue(ScrollVelocityProperty, value);
    }

    public Brush? SecondaryInput
    {
        get => (Brush?)GetValue(SecondaryInputProperty);
        set => SetValue(SecondaryInputProperty, value);
    }

    public double TextureBlend
    {
        get => (double)GetValue(TextureBlendProperty);
        set => SetValue(TextureBlendProperty, value);
    }

    public double ShapeStyle
    {
        get => (double)GetValue(ShapeStyleProperty);
        set => SetValue(ShapeStyleProperty, value);
    }
}
