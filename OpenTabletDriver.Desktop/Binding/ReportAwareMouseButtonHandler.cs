using System;
using System.Collections.Generic;
using System.Diagnostics;
using OpenTabletDriver.Plugin.Attributes;
using OpenTabletDriver.Plugin.Platform.Pointer;
using OpenTabletDriver.Plugin.Tablet;

namespace OpenTabletDriver.Desktop.Binding
{
    public interface IReportMouseButtonHandler : IMouseButtonHandler
    {
        void MouseDown(MouseButton button, IDeviceReport report);
        void MouseUp(MouseButton button, IDeviceReport report);
    }

    /// <summary>
    /// Routes mouse button bindings safely when the primary output pointer (such as Windows Ink's
    /// VMulti pointer) moves the OS cursor to its internal pen coordinates on <see cref="MouseDown"/>.
    /// Non-tablet reports while the pen is not actively hovering (startup, after applying settings, or
    /// after lifting the pen) and <see cref="MouseButton.Backward"/>/<see cref="MouseButton.Forward"/>
    /// are routed through the detached mouse pointer so clicks happen at the current OS cursor without
    /// warping to (0, 0) or stale pen coordinates.
    /// </summary>
    [PluginIgnore]
    public sealed class ReportAwareMouseButtonHandler : IReportMouseButtonHandler, ISynchronousPointer
    {
        internal static readonly TimeSpan DefaultHoverTimeout = TimeSpan.FromMilliseconds(200);

        private readonly IMouseButtonHandler _primary;
        private readonly IMouseButtonHandler _fallback;
        private readonly IAbsolutePointer? _absolutePointer;
        private readonly Func<TimeSpan> _elapsedSinceLastTablet;
        private readonly TimeSpan _hoverTimeout;
        private readonly Func<MouseButton, bool>? _primarySupportsButton;
        private readonly object _gate = new();
        private readonly Dictionary<MouseButton, IMouseButtonHandler> _pressedHandlers = new();

        private bool _penInRange;
        private bool _hasTabletReport;
        private long _lastTabletTimestamp;

        public ReportAwareMouseButtonHandler(
            IMouseButtonHandler primary,
            IMouseButtonHandler fallback,
            IAbsolutePointer? absolutePointer = null,
            Func<TimeSpan>? elapsedSinceLastTablet = null,
            TimeSpan? hoverTimeout = null,
            Func<MouseButton, bool>? primarySupportsButton = null)
        {
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
            _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
            _absolutePointer = absolutePointer;
            _hoverTimeout = hoverTimeout ?? DefaultHoverTimeout;
            _elapsedSinceLastTablet = elapsedSinceLastTablet ?? DefaultElapsed;
            _primarySupportsButton = primarySupportsButton;
        }

        private TimeSpan DefaultElapsed() =>
            _lastTabletTimestamp == 0 ? TimeSpan.MaxValue : Stopwatch.GetElapsedTime(_lastTabletTimestamp);

        public void NoteTabletReport()
        {
            lock (_gate)
            {
                _penInRange = true;
                _hasTabletReport = true;
                _lastTabletTimestamp = Stopwatch.GetTimestamp();
            }
        }

        public void NoteOutOfRange()
        {
            lock (_gate)
            {
                _penInRange = false;
            }
        }

        public void MouseDown(MouseButton button) => MouseDown(button, null);

        public void MouseDown(MouseButton button, IDeviceReport? report)
        {
            IMouseButtonHandler target;
            lock (_gate)
            {
                // Keep repeated down calls on the same handler until released so down/up never diverge.
                target = _pressedHandlers.TryGetValue(button, out var existing)
                    ? existing
                    : SelectHandlerLocked(button, report);

                _pressedHandlers[button] = target;
            }

            // BindingHandler runs at PostTransform (before AbsoluteOutputMode.OnOutput calls SetPosition),
            // so on an immediate pen-button click update the primary pointer with the transformed position first.
            if (ReferenceEquals(target, _primary)
                && report is ITabletReport and IAbsolutePositionReport absReport
                && _absolutePointer != null)
            {
                _absolutePointer.SetPosition(absReport.Position);
            }

            target.MouseDown(button);
            FlushHandler(target);
        }

        public void MouseUp(MouseButton button) => MouseUp(button, null);

        public void MouseUp(MouseButton button, IDeviceReport? report)
        {
            IMouseButtonHandler target;
            lock (_gate)
            {
                if (!_pressedHandlers.Remove(button, out target!))
                    target = SelectHandlerLocked(button, report);
            }

            target.MouseUp(button);
            FlushHandler(target);
        }

        public void Flush()
        {
            FlushHandler(_primary);
            FlushHandler(_fallback);
        }

        public void Reset()
        {
            if (_primary is ISynchronousPointer sync)
                sync.Reset();
        }

        private IMouseButtonHandler SelectHandlerLocked(MouseButton button, IDeviceReport? report)
        {
            if (button is MouseButton.Backward or MouseButton.Forward)
                return _fallback;

            if (_primarySupportsButton != null && !_primarySupportsButton(button))
                return _fallback;

            if (report is ITabletReport)
                return _primary;

            bool activelyHovering = _penInRange && _hasTabletReport && _elapsedSinceLastTablet() <= _hoverTimeout;
            return activelyHovering ? _primary : _fallback;
        }

        private static void FlushHandler(IMouseButtonHandler handler)
        {
            if (handler is ISynchronousPointer sync)
                sync.Flush();
        }
    }
}
