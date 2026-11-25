using System.Windows;
using System.Windows.Media.Animation;

namespace Nf10.Desktop.Services.Ambient;

internal sealed class SpringEase : EasingFunctionBase
{
    internal static readonly SpringEase Shared = new(10.0);

    public double Omega { get; set; } = 8.0;
    public double InitialVelocity { get; set; } = 0.0;

    public SpringEase() { }

    public SpringEase(double omega, double initialVelocity = 0.0)
    {
        Omega = omega;
        InitialVelocity = initialVelocity;
    }

    public static double Evaluate(double normalizedTime, double omega = 8.0, double initialVelocity = 0.0)
    {
        if (!double.IsFinite(normalizedTime)) return 0.0;
        var t = Math.Clamp(normalizedTime, 0.0, 1.0);
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;

        omega = double.IsFinite(omega) ? Math.Clamp(omega, 0.0001, 100.0) : 8.0;
        initialVelocity = double.IsFinite(initialVelocity) ? Math.Clamp(initialVelocity, -100.0, 100.0) : 0.0;


        var decay = Math.Exp(-omega * t);
        var res = 1.0 - (decay * (1.0 + ((omega - initialVelocity) * t)));
        return double.IsFinite(res) ? Math.Clamp(res, 0.0, 1.0) : (t >= 0.5 ? 1.0 : 0.0);
    }

    protected override double EaseInCore(double normalizedTime)
    {
        return Evaluate(normalizedTime, Omega, InitialVelocity);
    }

    protected override Freezable CreateInstanceCore()
    {
        return new SpringEase(Omega, InitialVelocity);
    }
}
