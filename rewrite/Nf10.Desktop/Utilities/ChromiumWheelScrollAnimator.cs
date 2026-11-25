using System;

namespace Nf10.Desktop;


internal sealed class ChromiumWheelScrollAnimator
{

    private const double NaturalFrequency = 20.0;
    private const double PositionEpsilon = 0.01;
    private const double VelocityEpsilon = 0.5;
    private const double MaximumFrameSeconds = 0.05;
    private double _currentOffset;
    private double _targetOffset;
    private double _velocity;
    private TimeSpan _lastTime = TimeSpan.MinValue;
    private bool _isAnimating;
    private double _lastMaxOffset;

    public double CurrentOffset => _currentOffset;
    public double AccumulatedTarget => _targetOffset;
    public bool IsAnimating => _isAnimating;

    public void SetOffsetImmediate(double offset, double maxOffset = double.NaN)
    {
        if (!double.IsFinite(offset)) offset = 0.0;
        if (double.IsFinite(maxOffset) && maxOffset >= 0)
        {
            maxOffset = Math.Max(0.0, maxOffset);
            _currentOffset = Math.Clamp(offset, 0, maxOffset);
            _targetOffset = _currentOffset;
            _lastMaxOffset = maxOffset;
        }
        else
        {
            _currentOffset = offset;
            _targetOffset = offset;
            if (!double.IsFinite(_lastMaxOffset) || _lastMaxOffset < 0)
            {
                _lastMaxOffset = Math.Max(0.0, offset);
            }
        }

        _velocity = 0;
        _isAnimating = false;
        _lastTime = TimeSpan.MinValue;
    }

    public void AddWheelDelta(double deltaPx, double maxOffset, double maximumTargetLead = double.NaN)
    {
        if (!double.IsFinite(deltaPx) || Math.Abs(deltaPx) < 0.01)
        {
            return;
        }

        if (!double.IsFinite(maxOffset) || maxOffset < 0)
        {
            maxOffset = 0.0;
        }
        else
        {
            maxOffset = Math.Max(0.0, maxOffset);
        }

        if (!double.IsFinite(_currentOffset)) _currentOffset = 0.0;
        if (!double.IsFinite(_targetOffset)) _targetOffset = 0.0;

        _currentOffset = Math.Clamp(_currentOffset, 0.0, maxOffset);
        _targetOffset = Math.Clamp(_targetOffset, 0.0, maxOffset);

        var startingGesture = !_isAnimating;
        if (startingGesture)
        {
            _targetOffset = _currentOffset;
            _velocity = 0.0;
            _isAnimating = true;
            _lastTime = TimeSpan.MinValue;
        }


        if ((_targetOffset - _currentOffset) * deltaPx < 0.0)
        {


            double remaining = Math.Abs(_targetOffset - _currentOffset);
            double reverseMag = Math.Abs(deltaPx);
            double requestedTarget;
            if (reverseMag < remaining)
            {
                requestedTarget = _currentOffset + deltaPx;
            }
            else
            {
                double excess = reverseMag - remaining;
                requestedTarget = _currentOffset + (Math.Sign(deltaPx) * excess);
            }

            _targetOffset = Math.Clamp(requestedTarget, 0.0, maxOffset);
            _velocity = 0.0;
            startingGesture = true;
        }
        else
        {
            if (_velocity * deltaPx < 0.0)
            {
                _velocity = 0.0;
            }

            double requestedTarget = _targetOffset + deltaPx;


            if (double.IsFinite(maximumTargetLead) && maximumTargetLead > 0.0)
            {
                double lowerBound = Math.Max(0.0, _currentOffset - maximumTargetLead);
                double upperBound = Math.Min(maxOffset, _currentOffset + maximumTargetLead);
                requestedTarget = Math.Clamp(requestedTarget, lowerBound, upperBound);
            }

            _targetOffset = Math.Clamp(requestedTarget, 0.0, maxOffset);
        }


        if (startingGesture)
        {


            _velocity = (_targetOffset - _currentOffset) * NaturalFrequency * 0.5;
        }
        ZeroVelocityIntoBoundary(maxOffset);

        _lastMaxOffset = maxOffset;
        _isAnimating = Math.Abs(_currentOffset - _targetOffset) > 0.0001
            || Math.Abs(_velocity) > VelocityEpsilon;
    }

    public double Tick(TimeSpan now, double maxOffset)
    {
        if (!double.IsFinite(maxOffset) || maxOffset < 0)
        {
            maxOffset = 0.0;
        }
        else
        {
            maxOffset = Math.Max(0.0, maxOffset);
        }

        if (!double.IsFinite(_currentOffset)) _currentOffset = 0.0;
        if (!double.IsFinite(_targetOffset)) _targetOffset = 0.0;
        if (!double.IsFinite(_velocity)) _velocity = 0.0;

        double previousMaxOffset = _lastMaxOffset;

        _currentOffset = Math.Clamp(_currentOffset, 0.0, maxOffset);
        _targetOffset = Math.Clamp(_targetOffset, 0.0, maxOffset);

        if (maxOffset < previousMaxOffset - PositionEpsilon
            && (_currentOffset <= PositionEpsilon || _currentOffset >= maxOffset - PositionEpsilon))
        {
            _velocity = 0.0;
        }

        _lastMaxOffset = maxOffset;

        if (!_isAnimating)
        {
            return _currentOffset;
        }

        double dt;
        if (_lastTime == TimeSpan.MinValue)
        {
            dt = 1.0 / 120.0;
        }
        else
        {
            dt = (now - _lastTime).TotalSeconds;
            if (dt <= 0.0)
            {
                return _currentOffset;
            }
        }

        _lastTime = now;
        dt = Math.Min(dt, MaximumFrameSeconds);


        double displacement = _currentOffset - _targetOffset;
        double c1 = displacement;
        double c2 = _velocity + (NaturalFrequency * displacement);
        double decay = Math.Exp(-NaturalFrequency * dt);

        _currentOffset = _targetOffset + ((c1 + (c2 * dt)) * decay);
        _velocity = (c2 - (NaturalFrequency * (c1 + (c2 * dt)))) * decay;


        double newDisp = _currentOffset - _targetOffset;
        if (displacement != 0.0 && newDisp * displacement < 0.0)
        {
            _currentOffset = _targetOffset;
            _velocity = 0.0;
        }


        double maxApproachVelocity = (NaturalFrequency * Math.Abs(displacement)) + 800.0;
        if (_velocity > maxApproachVelocity)
        {
            _velocity = maxApproachVelocity;
        }
        else if (_velocity < -maxApproachVelocity)
        {
            _velocity = -maxApproachVelocity;
        }

        _currentOffset = Math.Clamp(_currentOffset, 0.0, maxOffset);
        ZeroVelocityIntoBoundary(maxOffset);

        if (Math.Abs(_currentOffset - _targetOffset) <= PositionEpsilon
            && Math.Abs(_velocity) <= VelocityEpsilon)
        {
            _currentOffset = _targetOffset;
            _velocity = 0.0;
            _isAnimating = false;
            _lastTime = TimeSpan.MinValue;
        }

        return _currentOffset;
    }


    public void AdjustForExtentGrowth(double oldMax, double newMax)
    {
        if (!double.IsFinite(newMax) || newMax < 0) newMax = 0.0;
        if (!double.IsFinite(oldMax) || oldMax < 0) oldMax = 0.0;

        if (newMax <= oldMax + PositionEpsilon)
        {
            return;
        }

        newMax = Math.Max(0.0, newMax);
        if (!double.IsFinite(_currentOffset)) _currentOffset = 0.0;
        if (!double.IsFinite(_targetOffset)) _targetOffset = 0.0;
        _currentOffset = Math.Clamp(_currentOffset, 0.0, newMax);
        _targetOffset = Math.Clamp(_targetOffset, 0.0, newMax);
        _lastMaxOffset = newMax;
    }


    public void UpdateCurrentOffsetOnly(double offset, double maxOffset = double.NaN)
    {
        if (!double.IsFinite(offset)) offset = 0.0;
        if (double.IsFinite(maxOffset) && maxOffset >= 0)
        {
            _lastMaxOffset = Math.Max(0.0, maxOffset);
        }
        else if (!double.IsFinite(_lastMaxOffset) || _lastMaxOffset < 0)
        {
            _lastMaxOffset = 0.0;
        }

        if (!double.IsFinite(_currentOffset)) _currentOffset = 0.0;
        if (!double.IsFinite(_targetOffset)) _targetOffset = 0.0;
        if (!double.IsFinite(_velocity)) _velocity = 0.0;

        _currentOffset = Math.Clamp(offset, 0.0, _lastMaxOffset);
        _targetOffset = Math.Clamp(_targetOffset, 0.0, _lastMaxOffset);
        _isAnimating = Math.Abs(_currentOffset - _targetOffset) > PositionEpsilon
            || Math.Abs(_velocity) > VelocityEpsilon;
    }


    public void ShiftOffsets(double delta, double maxOffset = double.NaN)
    {
        if (!double.IsFinite(delta) || Math.Abs(delta) < 0.01)
        {
            return;
        }

        if (double.IsFinite(maxOffset) && maxOffset >= 0)
        {
            _lastMaxOffset = Math.Max(0.0, maxOffset);
        }
        else if (!double.IsFinite(_lastMaxOffset) || _lastMaxOffset < 0)
        {
            _lastMaxOffset = 0.0;
        }

        if (!double.IsFinite(_currentOffset)) _currentOffset = 0.0;
        if (!double.IsFinite(_targetOffset)) _targetOffset = 0.0;

        _currentOffset = Math.Clamp(_currentOffset + delta, 0.0, _lastMaxOffset);
        _targetOffset = Math.Clamp(_targetOffset + delta, 0.0, _lastMaxOffset);
        ZeroVelocityIntoBoundary(_lastMaxOffset);
        _isAnimating = Math.Abs(_currentOffset - _targetOffset) > PositionEpsilon
            || Math.Abs(_velocity) > VelocityEpsilon;
    }

    private void ZeroVelocityIntoBoundary(double maxOffset)
    {
        if (_currentOffset <= PositionEpsilon && _velocity < 0.0)
        {
            _velocity = 0.0;
        }

        if (_currentOffset >= maxOffset - PositionEpsilon && _velocity > 0.0)
        {
            _velocity = 0.0;
        }
    }
}
