using System;
using System.Collections.Generic;
using System.Numerics;
using OpenTabletDriver.Desktop.Binding;
using OpenTabletDriver.Desktop.Interop.Input.Absolute;
using OpenTabletDriver.Native.Linux.Evdev;
using OpenTabletDriver.Plugin.Platform.Pointer;
using OpenTabletDriver.Plugin.Tablet;
using Xunit;

namespace OpenTabletDriver.Tests
{
    public class ReportAwareMouseButtonHandlerTest
    {
        private sealed class SpyPointer : IMouseButtonHandler, IAbsolutePointer, ISynchronousPointer
        {
            public List<string> Events { get; } = [];
            public Vector2? LastPosition { get; private set; }

            public void SetPosition(Vector2 pos)
            {
                LastPosition = pos;
                Events.Add($"pos:{pos.X},{pos.Y}");
            }

            public void MouseDown(MouseButton button) => Events.Add($"down:{button}");
            public void MouseUp(MouseButton button) => Events.Add($"up:{button}");
            public void Flush() => Events.Add("flush");
            public void Reset() => Events.Add("reset");
        }

        private sealed class FakeAuxReport : IAuxReport
        {
            public byte[] Raw { get; set; } = [];
            public bool[] AuxButtons { get; set; } = [true];
        }

        private sealed class FakeTabletReport : ITabletReport, IAbsolutePositionReport
        {
            public byte[] Raw { get; set; } = [];
            public Vector2 Position { get; set; } = new(640, 360);
            public uint Pressure { get; set; }
            public bool[] PenButtons { get; set; } = [true, false];
        }

        [Theory]
        [InlineData(MouseButton.Right)]
        [InlineData(MouseButton.Middle)]
        public void ExpressKey_BeforeAnyPenReport_UsesFallbackWithoutTouchingPrimary(MouseButton button)
        {
            var primary = new SpyPointer();
            var fallback = new SpyPointer();
            var handler = new ReportAwareMouseButtonHandler(primary, fallback, primary);
            var aux = new FakeAuxReport();

            handler.MouseDown(button, aux);
            handler.MouseUp(button, aux);

            Assert.Empty(primary.Events);
            Assert.Equal([$"down:{button}", "flush", $"up:{button}", "flush"], fallback.Events);
        }

        [Fact]
        public void ExpressKey_AfterHoverTimesOut_UsesFallbackEvenWithoutOutOfRangeReport()
        {
            var primary = new SpyPointer();
            var fallback = new SpyPointer();
            var elapsed = TimeSpan.Zero;
            var handler = new ReportAwareMouseButtonHandler(primary, fallback, primary, () => elapsed);

            handler.NoteTabletReport();
            elapsed = TimeSpan.FromMilliseconds(250); // Huion parsers often omit OutOfRangeReport when lifting pen

            var aux = new FakeAuxReport();
            handler.MouseDown(MouseButton.Right, aux);
            handler.MouseUp(MouseButton.Right, aux);

            Assert.Empty(primary.Events);
            Assert.Equal(["down:Right", "flush", "up:Right", "flush"], fallback.Events);
        }

        [Fact]
        public void ExpressKey_AfterOutOfRange_UsesFallbackImmediately()
        {
            var primary = new SpyPointer();
            var fallback = new SpyPointer();
            var handler = new ReportAwareMouseButtonHandler(primary, fallback, primary, () => TimeSpan.Zero);

            handler.NoteTabletReport();
            handler.NoteOutOfRange();

            var aux = new FakeAuxReport();
            handler.MouseDown(MouseButton.Middle, aux);
            handler.MouseUp(MouseButton.Middle, aux);

            Assert.Empty(primary.Events);
            Assert.Equal(["down:Middle", "flush", "up:Middle", "flush"], fallback.Events);
        }

        [Fact]
        public void ExpressKey_WhileActivelyHovering_UsesPrimary()
        {
            var primary = new SpyPointer();
            var fallback = new SpyPointer();
            var handler = new ReportAwareMouseButtonHandler(primary, fallback, primary, () => TimeSpan.FromMilliseconds(20));

            handler.NoteTabletReport();
            var aux = new FakeAuxReport();
            handler.MouseDown(MouseButton.Right, aux);
            handler.MouseUp(MouseButton.Right, aux);

            Assert.Equal(["down:Right", "flush", "up:Right", "flush"], primary.Events);
            Assert.Empty(fallback.Events);
        }

        [Fact]
        public void PenButtonOnFirstTabletReport_SyncsPositionBeforePrimaryMouseDown()
        {
            var primary = new SpyPointer();
            var fallback = new SpyPointer();
            var handler = new ReportAwareMouseButtonHandler(primary, fallback, primary);
            var report = new FakeTabletReport { Position = new Vector2(960, 540) };

            handler.MouseDown(MouseButton.Right, report);
            handler.MouseUp(MouseButton.Right, report);

            Assert.Equal(["pos:960,540", "down:Right", "flush", "up:Right", "flush"], primary.Events);
            Assert.Empty(fallback.Events);
        }

        [Theory]
        [InlineData(MouseButton.Backward)]
        [InlineData(MouseButton.Forward)]
        public void SideMouseButtons_AlwaysUseFallbackEvenOnTabletReport(MouseButton button)
        {
            var primary = new SpyPointer();
            var fallback = new SpyPointer();
            var handler = new ReportAwareMouseButtonHandler(primary, fallback, primary, () => TimeSpan.Zero);
            var report = new FakeTabletReport();

            handler.NoteTabletReport();
            handler.MouseDown(button, report);
            handler.MouseUp(button, report);

            Assert.Empty(primary.Events);
            Assert.Equal([$"down:{button}", "flush", $"up:{button}", "flush"], fallback.Events);
        }

        [Fact]
        public void MouseUp_ReleasesSameHandlerAsMouseDown_WhenHoverStateChangesMidHold()
        {
            var primary = new SpyPointer();
            var fallback = new SpyPointer();
            var handler = new ReportAwareMouseButtonHandler(primary, fallback, primary, () => TimeSpan.Zero);
            var aux = new FakeAuxReport();

            handler.MouseDown(MouseButton.Middle, aux); // pressed on fallback
            handler.NoteTabletReport();                  // pen enters hover before release
            handler.MouseUp(MouseButton.Middle, aux);    // must still release on fallback

            Assert.Empty(primary.Events);
            Assert.Equal(["down:Middle", "flush", "up:Middle", "flush"], fallback.Events);
        }

        [Fact]
        public void UnsupportedPrimaryMouseButton_UsesFallbackEvenOnTabletReport()
        {
            var primary = new SpyPointer();
            var fallback = new SpyPointer();
            var handler = new ReportAwareMouseButtonHandler(
                primary,
                fallback,
                primary,
                () => TimeSpan.Zero,
                primarySupportsButton: static b => b is MouseButton.Right or MouseButton.Middle);
            var report = new FakeTabletReport();

            handler.NoteTabletReport();
            handler.MouseDown(MouseButton.Left, report);
            handler.MouseUp(MouseButton.Left, report);

            Assert.Empty(primary.Events);
            Assert.Equal(["down:Left", "flush", "up:Left", "flush"], fallback.Events);
        }

        [Theory]
        [InlineData(MouseButton.Right, EventCode.BTN_STYLUS2)]
        [InlineData(MouseButton.Middle, EventCode.BTN_STYLUS)]
        [InlineData(MouseButton.Left, null)]
        [InlineData(MouseButton.Backward, null)]
        [InlineData(MouseButton.Forward, null)]
        public void LinuxVirtualTablet_MapsMouseRightAndMiddleToStylusButtons(MouseButton button, EventCode? expected)
        {
            Assert.Equal(expected, EvdevVirtualTablet.GetMouseButtonCode(button));
        }
    }
}
