using System;

namespace Nf10.Desktop;

internal sealed class WheelScrollGesture
{
    private const double DirectDistance = 96;
    private const double PrecisionStep = 8;
    private static readonly TimeSpan GestureGap = TimeSpan.FromMilliseconds(150);
    private TimeSpan _lastInput = TimeSpan.MinValue;
    private int _direction;
    private int _inputCount;
    private double _distance;

    public bool ShouldAnimate(double delta, TimeSpan now)
    {
        if (!double.IsFinite(delta) || Math.Abs(delta) < 0.01)
            return false;

        var direction = Math.Sign(delta);
        if (_lastInput == TimeSpan.MinValue || direction != _direction
            || now < _lastInput || now - _lastInput > GestureGap)
        {
            _inputCount = 0;
            _distance = 0;
        }

        _lastInput = now;
        _direction = direction;
        _inputCount = Math.Min(3, _inputCount + 1);
        var magnitude = Math.Abs(delta);
        _distance = Math.Min(DirectDistance + 1, _distance + magnitude);


        return magnitude > DirectDistance
            || (magnitude > PrecisionStep && _inputCount >= 3 && _distance > DirectDistance);
    }

    public void Reset()
    {
        _lastInput = TimeSpan.MinValue;
        _direction = 0;
        _inputCount = 0;
        _distance = 0;
    }
}
