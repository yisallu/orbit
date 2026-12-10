using OpenGamepadCompanion.Core.Input;

namespace OpenGamepadCompanion.Core.Engine;

public sealed class MousePhysics
{
    private const double OneEuroMinCutoff = 14.0;
    private const double OneEuroBeta = 45.0;
    private const double OneEuroDCutoff = 12.0;
    private const double AccelDecayTauSeconds = 0.08;

    private double _leftoverX;
    private double _leftoverY;
    private double _accelAccumulator;
    private double _leftoverWheel;

    private bool _hasFilterState;
    private double _filtX;
    private double _filtY;
    private double _dxFilt;
    private double _dyFilt;

    public float MoveSpeed { get; set; } = 600f;
    public float Acceleration { get; set; } = 1500f;
    public float AccelerationThreshold { get; set; } = 0.95f;
    public float WheelSpeed { get; set; } = 4800f;
    public float SpeedScale { get; set; } = 1.0f;

    public void ResetMovement()
    {
        _leftoverX = 0.0;
        _leftoverY = 0.0;
        _accelAccumulator = 0.0;
        _hasFilterState = false;
        _filtX = 0.0;
        _filtY = 0.0;
        _dxFilt = 0.0;
        _dyFilt = 0.0;
    }

    private static double Alpha(double dt, double cutoff)
    {
        double tau = 1.0 / (2.0 * Math.PI * cutoff);
        return 1.0 / (1.0 + tau / dt);
    }

    private static double FilterAxis(double value, double dt, ref double prevVal, ref double prevDeriv)
    {
        double rawDeriv = (value - prevVal) / dt;
        double alphaD = Alpha(dt, OneEuroDCutoff);
        prevDeriv = alphaD * rawDeriv + (1.0 - alphaD) * prevDeriv;

        double cutoff = OneEuroMinCutoff + OneEuroBeta * Math.Abs(prevDeriv);
        double alpha = Alpha(dt, cutoff);
        prevVal = alpha * value + (1.0 - alpha) * prevVal;
        return prevVal;
    }

    /// <summary>
    /// Exact Controller Companion pointer velocity &amp; acceleration formula with One-Euro adaptive jitter
    /// smoothing, smooth acceleration decay, and symmetric sub-pixel rounding.
    /// </summary>
    public (int dx, int dy) StepMovement(StickVector axes, double dtSeconds, bool inverted)
    {
        double dt = Math.Clamp(dtSeconds, 0.0, 0.1);
        float mag = axes.Magnitude;
        if (mag <= 1e-5f)
        {
            ResetMovement();
            return (0, 0);
        }

        double fx;
        double fy;
        if (!_hasFilterState)
        {
            _filtX = axes.X;
            _filtY = axes.Y;
            _dxFilt = 0.0;
            _dyFilt = 0.0;
            _hasFilterState = true;
            fx = _filtX;
            fy = _filtY;
        }
        else if (dt > 1e-6)
        {
            fx = FilterAxis(axes.X, dt, ref _filtX, ref _dxFilt);
            fy = FilterAxis(axes.Y, dt, ref _filtY, ref _dyFilt);
        }
        else
        {
            fx = _filtX;
            fy = _filtY;
        }

        double filtMag = Math.Sqrt(fx * fx + fy * fy);
        if (filtMag >= AccelerationThreshold)
        {
            _accelAccumulator = Math.Min(MoveSpeed * 8.0, _accelAccumulator + Acceleration * dt);
        }
        else if (_accelAccumulator > 0.0)
        {
            _accelAccumulator *= Math.Exp(-dt / AccelDecayTauSeconds);
            if (_accelAccumulator < 1.0)
                _accelAccumulator = 0.0;
        }

        double effectiveSpeed = (MoveSpeed + _accelAccumulator) * SpeedScale;
        double ySign = inverted ? 1.0 : -1.0;

        double rawDx = fx * effectiveSpeed * dt + _leftoverX;
        double rawDy = fy * ySign * effectiveSpeed * dt + _leftoverY;

        int dx = (int)Math.Round(rawDx, MidpointRounding.AwayFromZero);
        int dy = (int)Math.Round(rawDy, MidpointRounding.AwayFromZero);

        _leftoverX = rawDx - dx;
        _leftoverY = rawDy - dy;

        return (dx, dy);
    }

    /// <summary>
    /// Exact Controller Companion vertical scroll wheel formula: WheelSpeed * axes.Y * dt.
    /// </summary>
    public int StepScroll(StickVector axes, double dtSeconds)
    {
        double dt = Math.Clamp(dtSeconds, 0.0, 0.1);
        if (MathF.Abs(axes.Y) <= 1e-5f)
        {
            _leftoverWheel = 0.0;
            return 0;
        }

        double rawWheel = axes.Y * WheelSpeed * dt + _leftoverWheel;
        int wheelDelta = (int)Math.Round(rawWheel, MidpointRounding.AwayFromZero);
        _leftoverWheel = rawWheel - wheelDelta;
        return wheelDelta;
    }
}
