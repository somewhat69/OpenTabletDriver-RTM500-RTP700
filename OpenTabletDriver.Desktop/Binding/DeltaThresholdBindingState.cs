using System;
using OpenTabletDriver.Plugin.Tablet;

namespace OpenTabletDriver.Desktop.Binding
{
    /// <summary>
    /// A <see cref="BindingState"/> type for handling directional gadgets (wheels/strips).
    /// <para/>
    /// Call <see cref="Invoke"/> with your deltas, and call <see cref="Reset"/> to reset saved deltas as necessary.
    /// </summary>
    public class DeltaThresholdBindingState : BindingState
    {
        public float ActivationThreshold { set; get; }
        public bool IsNegativeThreshold { set; get; }

        private double _accumulatedDelta;

        public void Invoke(TabletReference tablet, IDeviceReport report, double delta)
        {
            if (ActivationThreshold <= 0)
                return;

            _accumulatedDelta += delta;

            while (IsNegativeThreshold ? _accumulatedDelta <= -ActivationThreshold : _accumulatedDelta >= ActivationThreshold)
            {
                _accumulatedDelta -= IsNegativeThreshold ? -ActivationThreshold : ActivationThreshold;

                base.Invoke(tablet, report, true);
                base.Invoke(tablet, report, false);
            }
        }

        internal void InvokeScaled(TabletReference tablet, IDeviceReport report, double delta, bool allowFractionalScroll)
        {
            if (ActivationThreshold <= 0)
                return;

            if (allowFractionalScroll && Binding is MouseScrollBinding scrollBinding)
            {
                bool matchingSign = IsNegativeThreshold ? delta < 0 : delta > 0;
                if (!matchingSign)
                    return;

                _accumulatedDelta = 0;
                scrollBinding.ScrollStep(Math.Abs(delta) / ActivationThreshold);
                return;
            }

            Invoke(tablet, report, delta);
        }

        public void Reset()
        {
            _accumulatedDelta = 0;
            if (Binding is MouseScrollBinding scrollBinding)
                scrollBinding.ResetFractionalScroll();
        }
    }
}
