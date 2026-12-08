using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using OpenTabletDriver.Desktop.Profiles;
using OpenTabletDriver.Plugin.Tablet;
using OpenTabletDriver.Plugin.Tablet.Wheel;

namespace OpenTabletDriver.Desktop.Binding
{
    /// <summary>
    /// Bindings associated with a single wheel
    /// </summary>
    // TODO: probably needs support for absolute wheels that don't start at 0
    public class WheelBindings : IDisposable
    {
        private const int CoastTickIntervalMs = 16;
        private const int RelativeIdleCoastDelayMs = 55;
        private const double VelocityWindowSeconds = 0.110;
        private const double MinWindowSpanSeconds = 0.035;
        private const double IdleResetGapSeconds = 0.180;
        private const double ReleaseDecayTauSeconds = 0.075;
        private const double SpeedBaselineDegPerSec = 160.0;
        private const double SpeedReferenceDegPerSec = 640.0;
        private const double FlickThresholdDegPerSec = 240.0;
        private const double MaxVelocityDegPerSec = 4500.0;
        private const double MinCoastVelocityDegPerSec = 85.0;
        private const double RapidFlickCarryWindowSeconds = 0.280;
        private const double RapidFlickCarryRatio = 0.65;

        private enum CoastTimerMode
        {
            None,
            PendingRelativeCoast,
            Coasting,
        }

        private readonly uint _wheelSteps;
        private readonly double _halfWheelSteps;
        private readonly double _threeHalfWheelSteps;
        private readonly double _stepsPerTick;
        private readonly Lock _fallbackSync = new();
        private readonly Action<Action>? _dispatchSynchronized;
        private readonly Queue<(double TimeSec, double DeltaDeg)> _motionSamples = new();

        private Timer? _coastTimer;
        private CoastTimerMode _timerMode;
        private bool _enableMotionTouch;
        private bool _isDisposed;

        private uint? _lastAbsolutePosition;
        private double _touchDownTime = double.NegativeInfinity;
        private double _sampleAnchorTime = double.NegativeInfinity;
        private double _lastMoveTime = double.NegativeInfinity;
        private int _lastMoveSign;
        private double _currentVelocityDegPerSec;

        private double _coastVelocityDegPerSec;
        private double _lastCoastTickTime;
        private double _caughtCoastVelocity;
        private double _caughtCoastTime = double.NegativeInfinity;
        private int _caughtCoastSign;
        private TabletReference? _coastTablet;
        private IDeviceReport? _coastReport;

        public WheelBindings(WheelSpecifications wheelSpec)
            : this(wheelSpec, null)
        {
        }

        internal WheelBindings(WheelSpecifications wheelSpec, Action<Action>? dispatchSynchronized)
        {
            uint stepCount = wheelSpec.StepCount ??
                             throw new InvalidOperationException("Could not determine step count from wheel");

            _wheelSteps = stepCount;
            _halfWheelSteps = stepCount / 2d;
            _threeHalfWheelSteps = _halfWheelSteps * 3d;
            _stepsPerTick = 360d / stepCount;
            _dispatchSynchronized = dispatchSynchronized;
        }

        public Dictionary<int, BindingState?> WheelButtons { get; } = new();

        public DeltaThresholdBindingState? ClockwiseRotation { set; get; }
        public DeltaThresholdBindingState? CounterClockwiseRotation { set; get; }

        public bool EnableMotionTouch
        {
            get => _enableMotionTouch;
            set
            {
                if (_enableMotionTouch == value)
                    return;

                _enableMotionTouch = value;
                if (!value)
                    ResetMotionState(resetAccumulators: true);
            }
        }

        public float MotionTouchSpeed { set; get; } = WheelBindingSettings.DefaultMotionTouchSpeed;
        public float MotionTouchGlide { set; get; } = WheelBindingSettings.DefaultMotionTouchGlide;

        internal Func<double> TimeSource { set; get; } = DefaultTimeSource;
        internal bool UseManualCoastStep { set; get; }
        internal bool IsCoasting => _timerMode == CoastTimerMode.Coasting;

        /// <summary>
        /// Invoke the appropriate <see cref="ClockwiseRotation"/> or <see cref="CounterClockwiseRotation"/>
        /// <see cref="DeltaThresholdBindingState"/> depending on consecutive position deltas.
        /// <para/>
        /// The position will be normalized to 360 degrees, so make sure that
        /// your <see cref="WheelSpecifications.StepCount"/> is correct.
        /// <para/>
        /// You must send at least 2 consecutive different positions to properly invoke
        /// the appropriate binding state.
        /// <para/>
        /// It is suggested to send <c>null</c> in <paramref name="position"/> at the end of a wheel handling "session",
        /// or manually invoke <see cref="Reset"/>
        /// </summary>
        /// <param name="tabletReference">The <see cref="TabletReference"/> to pass to the binding</param>
        /// <param name="report">The <see cref="IDeviceReport"/> to pass to the binding</param>
        /// <param name="position">The current position of the wheel, or <c>null</c> to reset deltas</param>
        public void HandleAbsoluteWheel(TabletReference tabletReference, IDeviceReport report, uint? position)
        {
            if (position == null)
            {
                if (_lastAbsolutePosition == null)
                    return;

                _lastAbsolutePosition = null;
                double liftTime = TimeSource();
                _touchDownTime = double.NegativeInfinity;

                if (!EnableMotionTouch || !TryStartCoastFromLift(liftTime))
                    Reset();

                return;
            }

            if (_lastAbsolutePosition == null)
            {
                double now = TimeSource();
                if (EnableMotionTouch && _timerMode == CoastTimerMode.Coasting)
                {
                    _caughtCoastVelocity = _coastVelocityDegPerSec;
                    _caughtCoastTime = now;
                    _caughtCoastSign = Math.Sign(_coastVelocityDegPerSec);
                    StopCoast(resetAccumulators: true);
                }
                else if (EnableMotionTouch)
                {
                    StopCoast(resetAccumulators: false);
                }

                _touchDownTime = now;
                _lastAbsolutePosition = position.Value;
                // need 2 consecutive positions to compute a delta, do nothing until next wheel report
                return;
            }

            int delta = report is ILinearWheelReport
                ? (int)position.Value - (int)_lastAbsolutePosition.Value
                : ComputeAbsoluteWheelDelta(_lastAbsolutePosition.Value, position.Value);

            _lastAbsolutePosition = position.Value;

            if (delta == 0)
                return;

            HandleWheelDelta(tabletReference, report, delta, isRelativeWheel: false);
        }

        /// <summary>
        /// Invoke the appropriate <see cref="ClockwiseRotation"/> or <see cref="CounterClockwiseRotation"/>
        /// <see cref="DeltaThresholdBindingState"/> depending on consecutive position deltas.
        /// <para/>
        /// It is suggested to send <c>0</c> in <paramref name="wheelSteps"/> at the end of a wheel handling "session",
        /// or manually invoke <see cref="Reset"/>
        /// </summary>
        /// <param name="tabletReference">The <see cref="TabletReference"/> to pass to the binding</param>
        /// <param name="report">The <see cref="IDeviceReport"/> to pass to the binding</param>
        /// <param name="wheelSteps">The amount of wheel steps to send to the binding, or <c>0</c> to reset deltas</param>
        public void HandleRelativeWheel(TabletReference tabletReference, IDeviceReport report, int wheelSteps) =>
            HandleWheelDelta(tabletReference, report, wheelSteps, isRelativeWheel: true);

        /// <summary>
        /// Clear the last absolute position and any accumulated deltas in bindings
        /// </summary>
        internal void Reset()
        {
            _lastAbsolutePosition = null;
            ResetMotionState(resetAccumulators: true);
        }

        internal void StepCoast()
        {
            double now = TimeSource();

            if (_timerMode == CoastTimerMode.PendingRelativeCoast)
            {
                if (!EnableMotionTouch || _isDisposed || !TryStartCoastFromLift(now))
                    StopCoast(resetAccumulators: true);
                return;
            }

            if (_timerMode != CoastTimerMode.Coasting || !EnableMotionTouch || _isDisposed)
            {
                StopCoast(resetAccumulators: false);
                return;
            }

            double dt = now - _lastCoastTickTime;
            if (dt <= 0)
                return;

            if (dt > 0.08)
                dt = 0.08;

            _lastCoastTickTime = now;

            double tau = FrictionTauSeconds(MotionTouchGlide);
            double decay = Math.Exp(-dt / tau);
            double displacedDeg = _coastVelocityDegPerSec * tau * (1.0 - decay);
            _coastVelocityDegPerSec *= decay;

            if (_coastTablet != null && _coastReport != null)
            {
                if (displacedDeg > 0)
                    ClockwiseRotation?.InvokeScaled(_coastTablet, _coastReport, displacedDeg, allowFractionalScroll: true);
                else if (displacedDeg < 0)
                    CounterClockwiseRotation?.InvokeScaled(_coastTablet, _coastReport, displacedDeg, allowFractionalScroll: true);
            }

            if (Math.Abs(_coastVelocityDegPerSec) < MinCoastVelocityDegPerSec)
                StopCoast(resetAccumulators: true);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            if (disposing)
            {
                _timerMode = CoastTimerMode.None;
                _coastTimer?.Dispose();
                _coastTimer = null;
                _coastTablet = null;
                _coastReport = null;
            }
        }

        private void HandleWheelDelta(TabletReference tablet, IDeviceReport report, int counts, bool isRelativeWheel)
        {
            if (counts == 0)
                return;

            if (!EnableMotionTouch)
            {
                DispatchDiscreteDelta(tablet, report, counts * _stepsPerTick);
                return;
            }

            double now = TimeSource();
            if (_timerMode == CoastTimerMode.Coasting)
                StopCoast(resetAccumulators: false);

            double rawDelta = counts * _stepsPerTick;
            double gain = RecordMotionAndGetGain(rawDelta, now);
            double scaledDelta = rawDelta * gain;

            _coastTablet = tablet;
            _coastReport = report;

            switch (counts)
            {
                case > 0:
                    ClockwiseRotation?.InvokeScaled(tablet, report, scaledDelta, allowFractionalScroll: true);
                    CounterClockwiseRotation?.Reset();
                    break;
                case < 0:
                    CounterClockwiseRotation?.InvokeScaled(tablet, report, scaledDelta, allowFractionalScroll: true);
                    ClockwiseRotation?.Reset();
                    break;
            }

            if (isRelativeWheel && ClampGlide(MotionTouchGlide) > 0.05 && Math.Abs(_currentVelocityDegPerSec) >= FlickThresholdDegPerSec)
            {
                _timerMode = CoastTimerMode.PendingRelativeCoast;
                ScheduleTimer(RelativeIdleCoastDelayMs, Timeout.Infinite);
            }
        }

        private void DispatchDiscreteDelta(TabletReference tablet, IDeviceReport report, double deltaDegrees)
        {
            switch (deltaDegrees)
            {
                case > 0:
                    ClockwiseRotation?.Invoke(tablet, report, deltaDegrees);
                    CounterClockwiseRotation?.Reset();
                    break;
                case < 0:
                    CounterClockwiseRotation?.Invoke(tablet, report, deltaDegrees);
                    ClockwiseRotation?.Reset();
                    break;
            }
        }

        private double RecordMotionAndGetGain(double deltaDeg, double now)
        {
            int sign = Math.Sign(deltaDeg);
            bool directionReversed = _lastMoveSign != 0 && sign != _lastMoveSign;
            double gap = !double.IsNegativeInfinity(_lastMoveTime)
                ? now - _lastMoveTime
                : (!double.IsNegativeInfinity(_touchDownTime) ? now - _touchDownTime : double.PositiveInfinity);

            if (directionReversed)
            {
                _motionSamples.Clear();
                _sampleAnchorTime = double.NegativeInfinity;
                _caughtCoastVelocity = 0;
            }

            // Long dwell before starting/continuing a swipe (> 300ms): treat this transition as the
            // anchor where movement begins so pre-swipe rest time neither inflates nor deflates speed.
            if (gap > 0.300 || (_lastMoveSign == 0 && double.IsInfinity(gap)))
            {
                _motionSamples.Clear();
                _sampleAnchorTime = now;
                _currentVelocityDegPerSec = 0;
                _lastMoveTime = now;
                _lastMoveSign = sign;
                return 1.0;
            }

            if (!double.IsNegativeInfinity(_lastMoveTime) && now - _lastMoveTime > IdleResetGapSeconds)
            {
                _motionSamples.Clear();
                _sampleAnchorTime = _lastMoveTime;
            }

            if (_motionSamples.Count == 0 && double.IsNegativeInfinity(_sampleAnchorTime))
            {
                _sampleAnchorTime = !double.IsNegativeInfinity(_touchDownTime) && now > _touchDownTime
                    ? _touchDownTime
                    : now;
            }

            _motionSamples.Enqueue((now, deltaDeg));

            double windowStart = now - VelocityWindowSeconds;
            while (_motionSamples.Count > 1 && _motionSamples.Peek().TimeSec < windowStart)
                _sampleAnchorTime = _motionSamples.Dequeue().TimeSec;

            double totalDeg = 0;
            foreach (var sample in _motionSamples)
                totalDeg += sample.DeltaDeg;

            double span = Math.Max(MinWindowSpanSeconds, now - _sampleAnchorTime);
            double velocity = Math.Clamp(totalDeg / span, -MaxVelocityDegPerSec, MaxVelocityDegPerSec);

            _currentVelocityDegPerSec = velocity;
            _lastMoveTime = now;
            _lastMoveSign = sign;

            return ComputeVelocityGain(Math.Abs(velocity), ClampSpeed(MotionTouchSpeed));
        }

        private bool TryStartCoastFromLift(double now)
        {
            double glide = ClampGlide(MotionTouchGlide);
            if (glide <= 0.05 || double.IsNegativeInfinity(_lastMoveTime))
                return false;

            double releaseAge = Math.Max(0, now - _lastMoveTime);
            double releaseVelocity = _currentVelocityDegPerSec * Math.Exp(-releaseAge / ReleaseDecayTauSeconds);
            if (Math.Abs(releaseVelocity) < FlickThresholdDegPerSec)
                return false;

            double speedFactor = ClampSpeed(MotionTouchSpeed);
            double launchGain = ComputeVelocityGain(Math.Abs(releaseVelocity), speedFactor);
            double glideLaunchBoost = 0.55 + 0.30 * Math.Min(glide, 2.5);
            double initialCoastVelocity = releaseVelocity * launchGain * glideLaunchBoost;

            if (_caughtCoastSign == Math.Sign(releaseVelocity)
                && !double.IsNegativeInfinity(_caughtCoastTime)
                && now - _caughtCoastTime <= RapidFlickCarryWindowSeconds)
            {
                double carried = _caughtCoastVelocity * Math.Exp(-(now - _caughtCoastTime) / FrictionTauSeconds(glide));
                initialCoastVelocity += carried * RapidFlickCarryRatio;
            }

            double maxCoastVelocity = 12000.0 * Math.Max(1.0, speedFactor / WheelBindingSettings.DefaultMotionTouchSpeed);
            initialCoastVelocity = Math.Clamp(initialCoastVelocity, -maxCoastVelocity, maxCoastVelocity);

            if (Math.Abs(initialCoastVelocity) < MinCoastVelocityDegPerSec)
                return false;

            ClearSwipeWindow();
            _caughtCoastVelocity = 0;

            if (initialCoastVelocity > 0)
                CounterClockwiseRotation?.Reset();
            else
                ClockwiseRotation?.Reset();

            _coastVelocityDegPerSec = initialCoastVelocity;
            _lastCoastTickTime = now;
            _timerMode = CoastTimerMode.Coasting;
            ScheduleTimer(CoastTickIntervalMs, CoastTickIntervalMs);
            return true;
        }

        private void ResetMotionState(bool resetAccumulators)
        {
            ClearSwipeWindow();
            _caughtCoastVelocity = 0;
            _caughtCoastTime = double.NegativeInfinity;
            _caughtCoastSign = 0;
            StopCoast(resetAccumulators);
        }

        private void ClearSwipeWindow()
        {
            _motionSamples.Clear();
            _sampleAnchorTime = double.NegativeInfinity;
            _lastMoveTime = double.NegativeInfinity;
            _lastMoveSign = 0;
            _currentVelocityDegPerSec = 0;
        }

        private void StopCoast(bool resetAccumulators)
        {
            _timerMode = CoastTimerMode.None;
            _coastVelocityDegPerSec = 0;
            _lastCoastTickTime = 0;
            _coastTimer?.Change(Timeout.Infinite, Timeout.Infinite);

            if (resetAccumulators)
            {
                ClockwiseRotation?.Reset();
                CounterClockwiseRotation?.Reset();
            }
        }

        private void ScheduleTimer(int dueMs, int periodMs)
        {
            if (UseManualCoastStep || _isDisposed)
                return;

            _coastTimer ??= new Timer(OnCoastTimerTick, null, Timeout.Infinite, Timeout.Infinite);
            if (!_isDisposed)
                _coastTimer.Change(dueMs, periodMs);
        }

        private void OnCoastTimerTick(object? _)
        {
            if (_isDisposed || _timerMode == CoastTimerMode.None)
                return;

            if (_dispatchSynchronized != null)
            {
                _dispatchSynchronized(StepCoast);
                return;
            }

            lock (_fallbackSync)
            {
                StepCoast();
            }
        }

        private static double ComputeVelocityGain(double speedDegPerSec, double speedFactor)
        {
            if (speedDegPerSec <= SpeedBaselineDegPerSec)
                return 1.0;

            double normalized = (speedDegPerSec - SpeedBaselineDegPerSec) / SpeedReferenceDegPerSec;
            double gain = 1.0 + speedFactor * 0.95 * Math.Pow(normalized, 0.85);
            double maxGain = 1.0 + speedFactor * 3.0;
            return Math.Min(gain, maxGain);
        }

        private static double FrictionTauSeconds(double glideSetting) =>
            0.10 + 0.26 * ClampGlide(glideSetting);

        private static double ClampSpeed(float speed)
        {
            if (!float.IsFinite(speed) || speed <= 0)
                return WheelBindingSettings.DefaultMotionTouchSpeed;

            return Math.Clamp(speed, WheelBindingSettings.MinMotionTouchSpeed, WheelBindingSettings.MaxMotionTouchSpeed);
        }

        private static double ClampGlide(double glide)
        {
            if (!double.IsFinite(glide) || glide < 0)
                return WheelBindingSettings.DefaultMotionTouchGlide;

            return Math.Clamp(glide, WheelBindingSettings.MinMotionTouchGlide, WheelBindingSettings.MaxMotionTouchGlide);
        }

        private static double DefaultTimeSource() =>
            (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

        /// <summary>
        /// Compute the delta, accounting for values wrapping around
        ///
        /// Suppose a wheel with <see cref="WheelSpecifications.AbsoluteWheelMax"/> of <c>71</c>,
        /// going from <c>71</c> to <c>1</c> would equal <c>2</c> steps.
        /// </summary>
        /// <param name="from">The previous position</param>
        /// <param name="to">The current position</param>
        /// <returns>The delta between the 2 positions, accounting for wheel step counts</returns>
        private int ComputeAbsoluteWheelDelta(uint from, uint to) =>
            (int)((((int)to - from + _threeHalfWheelSteps) % _wheelSteps) - _halfWheelSteps);
    }
}
