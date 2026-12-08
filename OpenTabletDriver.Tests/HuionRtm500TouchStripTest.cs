using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using OpenTabletDriver.Configurations.Parsers.Huion;
using OpenTabletDriver.Desktop.Binding;
using OpenTabletDriver.Desktop.Profiles;
using OpenTabletDriver.Plugin;
using OpenTabletDriver.Plugin.Platform.Pointer;
using OpenTabletDriver.Plugin.Tablet;
using OpenTabletDriver.Plugin.Tablet.Wheel;
using Xunit;

namespace OpenTabletDriver.Tests
{
    public class HuionRtm500TouchStripTest
    {
        private readonly HuionTouchStripReportParser _parser = new();

        [Theory]
        // RTM-500 captures from issue #4140: positions 1..8 map to 0..7; 0 means finger lifted.
        [InlineData("08 F0 01 01 00 01 00 00 00 00 0A 00", 0u)]
        [InlineData("08 F0 01 01 00 04 00 00 00 00 0A 00", 3u)]
        [InlineData("08 F0 01 01 00 08 00 00 00 00 0A 00", 7u)]
        [InlineData("08 F0 01 01 00 00 00 00 00 00 0A 00", null)]
        public void TouchStrip_Is_Parsed_As_Linear_Wheel(string report, uint? expectedPosition)
        {
            var parsed = _parser.Parse(ToBytes(report));

            var wheelReport = Assert.IsAssignableFrom<ILinearWheelReport>(parsed);
            Assert.Equal(new[] { expectedPosition }, wheelReport.AnalogPositions);
        }

        [Fact]
        public void TouchStrip_Report_Does_Not_Affect_Aux_Buttons()
        {
            var parsed = _parser.Parse(ToBytes("08 F0 01 01 00 08 00 00 00 00 0A 00"));

            Assert.IsNotAssignableFrom<IAuxReport>(parsed);
        }

        [Theory]
        [InlineData("08 E0 01 01 01 00 00 00 00 00 0F 00", 0)]
        [InlineData("08 E0 01 01 02 00 00 00 00 00 0F 00", 1)]
        [InlineData("08 E0 01 01 04 00 00 00 00 00 11 00", 2)]
        [InlineData("08 E0 01 01 08 00 00 00 00 00 11 00", 3)]
        [InlineData("08 E0 01 01 10 00 00 00 00 00 11 00", 4)]
        [InlineData("08 E0 01 01 20 00 00 00 00 00 11 00", 5)]
        public void Express_Keys_Are_Parsed_As_Aux_Buttons(string report, int pressedButton)
        {
            var parsed = _parser.Parse(ToBytes(report));

            var auxReport = Assert.IsAssignableFrom<IAuxReport>(parsed);
            var pressed = auxReport.AuxButtons
                .Select((isPressed, index) => (isPressed, index))
                .Where(button => button.isPressed)
                .Select(button => button.index);
            Assert.Equal(new[] { pressedButton }, pressed);
        }

        [Fact]
        public void Linear_Strip_Does_Not_Wrap_Around_On_Fast_Swipes()
        {
            var spec = new WheelSpecifications { AbsoluteWheelMax = 7, ButtonCount = 0 };
            var clockwise = new CountingBinding();
            var counterClockwise = new CountingBinding();
            var bindings = new WheelBindings(spec)
            {
                ClockwiseRotation = new DeltaThresholdBindingState
                {
                    Binding = clockwise,
                    ActivationThreshold = 45f,
                    IsNegativeThreshold = false,
                },
                CounterClockwiseRotation = new DeltaThresholdBindingState
                {
                    Binding = counterClockwise,
                    ActivationThreshold = 45f,
                    IsNegativeThreshold = true,
                },
            };

            var tablet = new TabletReference(
                new TabletConfiguration
                {
                    Name = "Huion RTM-500",
                    Specifications = new TabletSpecifications
                    {
                        Digitizer = new DigitizerSpecifications(),
                        Pen = new PenSpecifications(),
                        Wheels = [spec],
                    },
                    DigitizerIdentifiers = [],
                },
                []);

            // Jump from top (0) directly to near bottom (6): must fire clockwise 6 times, never wrap backward.
            var start = (HuionTouchStripReport)_parser.Parse(ToBytes("08 F0 01 01 00 01 00 00 00 00 0A 00"));
            var jumpDown = (HuionTouchStripReport)_parser.Parse(ToBytes("08 F0 01 01 00 07 00 00 00 00 0A 00"));
            bindings.HandleAbsoluteWheel(tablet, start, start.AnalogPositions[0]);
            bindings.HandleAbsoluteWheel(tablet, jumpDown, jumpDown.AnalogPositions[0]);

            Assert.Equal(6, clockwise.PressCount);
            Assert.Equal(0, counterClockwise.PressCount);

            // Lift finger, then touch bottom (7) and jump near top (1): must fire counter-clockwise 6 times.
            var lift = (HuionTouchStripReport)_parser.Parse(ToBytes("08 F0 01 01 00 00 00 00 00 00 0A 00"));
            var bottom = (HuionTouchStripReport)_parser.Parse(ToBytes("08 F0 01 01 00 08 00 00 00 00 0A 00"));
            var jumpUp = (HuionTouchStripReport)_parser.Parse(ToBytes("08 F0 01 01 00 02 00 00 00 00 0A 00"));
            bindings.HandleAbsoluteWheel(tablet, lift, lift.AnalogPositions[0]);
            bindings.HandleAbsoluteWheel(tablet, bottom, bottom.AnalogPositions[0]);
            bindings.HandleAbsoluteWheel(tablet, jumpUp, jumpUp.AnalogPositions[0]);

            Assert.Equal(6, clockwise.PressCount);
            Assert.Equal(6, counterClockwise.PressCount);
        }

        [Fact]
        public void MotionTouch_Disabled_Does_Not_Scale_Or_Coast_And_Omits_Default_Json()
        {
            double now = 0;
            var scroll = new RecordingScrollHandler();
            using var bindings = CreateScrollWheelBindings(scroll, enableMotion: false, () => now);
            var tablet = CreateRtm500Tablet();

            bindings.HandleAbsoluteWheel(tablet, ReportAt(1), 0u);
            now += 0.015;
            bindings.HandleAbsoluteWheel(tablet, ReportAt(5), 4u);
            int duringSwipe = scroll.TotalVertical;
            now += 0.010;
            bindings.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            Assert.False(bindings.IsCoasting);

            for (int i = 0; i < 20; i++)
            {
                now += 0.016;
                bindings.StepCoast();
            }

            Assert.Equal(-480, duringSwipe);
            Assert.Equal(duringSwipe, scroll.TotalVertical);

            var json = JsonConvert.SerializeObject(new WheelBindingSettings());
            Assert.DoesNotContain(nameof(WheelBindingSettings.EnableMotionTouch), json);
            Assert.DoesNotContain(nameof(WheelBindingSettings.MotionTouchSpeed), json);
            Assert.DoesNotContain(nameof(WheelBindingSettings.MotionTouchGlide), json);
        }

        [Fact]
        public void MotionTouch_FastFlick_AmplifiesScroll_And_CoastsLikePhone_AfterLift()
        {
            double now = 0;
            var slowScroll = new RecordingScrollHandler();
            using var slowBindings = CreateScrollWheelBindings(slowScroll, enableMotion: true, () => now);
            var tablet = CreateRtm500Tablet();

            // Slow drag over 4 zones (250ms per zone -> ~180 deg/s, practically 1:1 with zero coast)
            slowBindings.HandleAbsoluteWheel(tablet, ReportAt(1), 0u);
            for (uint p = 1; p <= 4; p++)
            {
                now += 0.250;
                slowBindings.HandleAbsoluteWheel(tablet, ReportAt((byte)(p + 1)), p);
            }
            now += 0.050;
            slowBindings.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            int slowTotal = Math.Abs(slowScroll.TotalVertical);
            Assert.False(slowBindings.IsCoasting);

            // Fast flick over the same 4 zones (in 48ms)
            now = 0;
            var fastScroll = new RecordingScrollHandler();
            using var fastBindings = CreateScrollWheelBindings(fastScroll, enableMotion: true, () => now);

            fastBindings.HandleAbsoluteWheel(tablet, ReportAt(1), 0u);
            now += 0.016;
            fastBindings.HandleAbsoluteWheel(tablet, ReportAt(3), 2u);
            now += 0.016;
            fastBindings.HandleAbsoluteWheel(tablet, ReportAt(5), 4u);
            int duringFastSwipe = Math.Abs(fastScroll.TotalVertical);
            Assert.True(duringFastSwipe > slowTotal, $"Expected fast swipe ({duringFastSwipe}) > slow ({slowTotal})");

            now += 0.012;
            fastBindings.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            Assert.True(fastBindings.IsCoasting);

            for (int tick = 0; tick < 200 && fastBindings.IsCoasting; tick++)
            {
                now += 0.016;
                fastBindings.StepCoast();
            }

            Assert.False(fastBindings.IsCoasting);
            int fastTotal = Math.Abs(fastScroll.TotalVertical);
            Assert.True(fastTotal > duringFastSwipe * 2, $"Expected coast to substantially extend scroll (during={duringFastSwipe}, total={fastTotal})");
            // Coast tail uses smooth sub-notch scroll deltas smaller than a full 120-unit tick.
            Assert.Contains(fastScroll.VerticalEvents, v => Math.Abs(v) < 120);
        }

        [Fact]
        public void MotionTouch_Tap_And_HoldBeforeLift_Do_Not_Coast()
        {
            double now = 0;
            var scroll = new RecordingScrollHandler();
            using var bindings = CreateScrollWheelBindings(scroll, enableMotion: true, () => now);
            var tablet = CreateRtm500Tablet();

            // Pure tap without moving
            bindings.HandleAbsoluteWheel(tablet, ReportAt(4), 3u);
            now += 0.040;
            bindings.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            Assert.False(bindings.IsCoasting);
            Assert.Equal(0, scroll.TotalVertical);

            // Fast swipe followed by pausing finger on the strip for 300ms before lift
            now += 0.500;
            bindings.HandleAbsoluteWheel(tablet, ReportAt(1), 0u);
            now += 0.020;
            bindings.HandleAbsoluteWheel(tablet, ReportAt(4), 3u);
            now += 0.300;
            bindings.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            Assert.False(bindings.IsCoasting);
        }

        [Fact]
        public void MotionTouch_TouchDown_StopsCoast_And_QuickReflick_StacksMomentum()
        {
            double now = 0;
            var singleScroll = new RecordingScrollHandler();
            using var single = CreateScrollWheelBindings(singleScroll, enableMotion: true, () => now);
            var tablet = CreateRtm500Tablet();

            single.HandleAbsoluteWheel(tablet, ReportAt(1), 0u);
            now += 0.030;
            single.HandleAbsoluteWheel(tablet, ReportAt(6), 5u);
            now += 0.010;
            single.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            Assert.True(single.IsCoasting);

            // Touching down while coasting stops it cleanly if the user just lifts again without swiping.
            now += 0.048;
            single.StepCoast();
            int beforeTouchDown = singleScroll.TotalVertical;
            now += 0.010;
            single.HandleAbsoluteWheel(tablet, ReportAt(3), 2u);
            Assert.False(single.IsCoasting);
            now += 0.080;
            single.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            Assert.False(single.IsCoasting);
            Assert.Equal(beforeTouchDown, singleScroll.TotalVertical);

            // Two rapid moderate downward flicks accumulate stronger coast than a single flick.
            now = 0;
            var singleModScroll = new RecordingScrollHandler();
            using var singleMod = CreateScrollWheelBindings(singleModScroll, enableMotion: true, () => now);
            singleMod.HandleAbsoluteWheel(tablet, ReportAt(1), 0u);
            now += 0.060;
            singleMod.HandleAbsoluteWheel(tablet, ReportAt(3), 2u);
            now += 0.010;
            singleMod.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            int singleAfterLift = Math.Abs(singleModScroll.TotalVertical);
            while (singleMod.IsCoasting)
            {
                now += 0.016;
                singleMod.StepCoast();
            }
            int singleCoastOnly = Math.Abs(singleModScroll.TotalVertical) - singleAfterLift;

            now = 0;
            var stackedScroll = new RecordingScrollHandler();
            using var stacked = CreateScrollWheelBindings(stackedScroll, enableMotion: true, () => now);

            stacked.HandleAbsoluteWheel(tablet, ReportAt(1), 0u);
            now += 0.060;
            stacked.HandleAbsoluteWheel(tablet, ReportAt(3), 2u);
            now += 0.010;
            stacked.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            now += 0.016;
            stacked.StepCoast();
            now += 0.020;
            stacked.HandleAbsoluteWheel(tablet, ReportAt(1), 0u);
            now += 0.060;
            stacked.HandleAbsoluteWheel(tablet, ReportAt(3), 2u);
            now += 0.010;
            stacked.HandleAbsoluteWheel(tablet, ReportAt(0), null);
            int afterSecondLift = Math.Abs(stackedScroll.TotalVertical);

            while (stacked.IsCoasting)
            {
                now += 0.016;
                stacked.StepCoast();
            }

            int secondCoastOnly = Math.Abs(stackedScroll.TotalVertical) - afterSecondLift;
            Assert.True(secondCoastOnly > singleCoastOnly,
                $"Expected stacked rapid flick coast ({secondCoastOnly}) > single flick coast ({singleCoastOnly})");
        }

        [Fact]
        public void MotionTouch_Settings_Normalize_And_Roundtrip_When_Enabled()
        {
            var spec = new WheelSpecifications { AbsoluteWheelMax = 7, ButtonCount = 0 };
            var bindingSettings = new BindingSettings();
            bindingSettings.WheelBindings.Add(new WheelBindingSettings
            {
                ClockwiseActivationThreshold = 45,
                CounterClockwiseActivationThreshold = 45,
                EnableMotionTouch = true,
                MotionTouchSpeed = 99f,
                MotionTouchGlide = -3f,
            });

            bindingSettings.MatchSpecifications(new TabletSpecifications
            {
                Digitizer = new DigitizerSpecifications(),
                Pen = new PenSpecifications(),
                Wheels = [spec],
            });

            var wheel = Assert.Single(bindingSettings.WheelBindings);
            Assert.True(wheel.EnableMotionTouch);
            Assert.Equal(WheelBindingSettings.MaxMotionTouchSpeed, wheel.MotionTouchSpeed);
            Assert.Equal(WheelBindingSettings.DefaultMotionTouchGlide, wheel.MotionTouchGlide);

            var json = JsonConvert.SerializeObject(wheel);
            var restored = JsonConvert.DeserializeObject<WheelBindingSettings>(json);
            Assert.NotNull(restored);
            Assert.True(restored!.EnableMotionTouch);
            Assert.Equal(WheelBindingSettings.MaxMotionTouchSpeed, restored.MotionTouchSpeed);
        }

        private HuionTouchStripReport ReportAt(byte rawPosition)
        {
            byte[] bytes = [0x08, 0xF0, 0x01, 0x01, 0x00, rawPosition, 0x00, 0x00, 0x00, 0x00, 0x0A, 0x00];
            return (HuionTouchStripReport)_parser.Parse(bytes);
        }

        private static TabletReference CreateRtm500Tablet()
        {
            var spec = new WheelSpecifications { AbsoluteWheelMax = 7, ButtonCount = 0 };
            return new TabletReference(
                new TabletConfiguration
                {
                    Name = "Huion RTM-500",
                    Specifications = new TabletSpecifications
                    {
                        Digitizer = new DigitizerSpecifications(),
                        Pen = new PenSpecifications(),
                        Wheels = [spec],
                    },
                    DigitizerIdentifiers = [],
                },
                []);
        }

        private static WheelBindings CreateScrollWheelBindings(RecordingScrollHandler handler, bool enableMotion, Func<double> clock)
        {
            var spec = new WheelSpecifications { AbsoluteWheelMax = 7, ButtonCount = 0 };
            var cw = new MouseScrollBinding { Direction = "Vertical", Amount = 120, Pointer = handler };
            var ccw = new MouseScrollBinding { Direction = "Vertical", Amount = -120, Pointer = handler };

            return new WheelBindings(spec)
            {
                EnableMotionTouch = enableMotion,
                MotionTouchSpeed = 1.5f,
                MotionTouchGlide = 1.5f,
                TimeSource = clock,
                UseManualCoastStep = true,
                ClockwiseRotation = new DeltaThresholdBindingState
                {
                    Binding = cw,
                    ActivationThreshold = 45f,
                    IsNegativeThreshold = false,
                },
                CounterClockwiseRotation = new DeltaThresholdBindingState
                {
                    Binding = ccw,
                    ActivationThreshold = 45f,
                    IsNegativeThreshold = true,
                },
            };
        }

        private sealed class RecordingScrollHandler : IMouseScrollHandler
        {
            public List<int> VerticalEvents { get; } = new();
            public int TotalVertical => VerticalEvents.Sum();

            public void ScrollVertically(int amount) => VerticalEvents.Add(amount);

            public void ScrollHorizontally(int amount)
            {
            }
        }

        private static byte[] ToBytes(string hex) =>
            hex.Split(' ').Select(b => Convert.ToByte(b, 16)).ToArray();

        private sealed class CountingBinding : IStateBinding
        {
            public int PressCount { get; private set; }

            public void Press(TabletReference tablet, IDeviceReport report) => PressCount++;

            public void Release(TabletReference tablet, IDeviceReport report)
            {
            }
        }
    }
}
