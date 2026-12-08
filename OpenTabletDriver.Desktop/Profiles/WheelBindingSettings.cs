using System;
using Newtonsoft.Json;
using OpenTabletDriver.Desktop.Reflection;

namespace OpenTabletDriver.Desktop.Profiles
{
    /// <summary>
    /// The settings for the wheel bindings of a single wheel
    /// </summary>
    public class WheelBindingSettings : ViewModel
    {
        public const float DefaultMotionTouchSpeed = 1.5f;
        public const float DefaultMotionTouchGlide = 1.5f;
        public const float MinMotionTouchSpeed = 0.25f;
        public const float MaxMotionTouchSpeed = 5.0f;
        public const float MinMotionTouchGlide = 0.0f;
        public const float MaxMotionTouchGlide = 4.0f;

        private PluginSettingStoreCollection _wheelButtons = [];

        // TODO: default values for these are current relied upon by UI StepSize behavior
        //       It should be instead be initialized by TabletReference or similar
        private float _ct, _cct;

        private PluginSettingStore?
            _clockwiseRotation,
            _counterClockwiseRotation;

        private double? _stepSize;
        private bool _enableMotionTouch;
        private float _motionTouchSpeed = DefaultMotionTouchSpeed;
        private float _motionTouchGlide = DefaultMotionTouchGlide;

        [JsonProperty(nameof(WheelButtons))]
        public PluginSettingStoreCollection WheelButtons
        {
            set => RaiseAndSetIfChanged(ref _wheelButtons, value);
            get => _wheelButtons;
        }

        [JsonProperty(nameof(ClockwiseRotation))]
        public PluginSettingStore? ClockwiseRotation
        {
            set => RaiseAndSetIfChanged(ref _clockwiseRotation, value);
            get => _clockwiseRotation;
        }

        [JsonProperty(nameof(ClockwiseActivationThreshold))]
        public float ClockwiseActivationThreshold
        {
            set => RaiseAndSetIfChanged(ref _ct, value);
            get => _ct;
        }

        [JsonProperty(nameof(CounterClockwiseRotation))]
        public PluginSettingStore? CounterClockwiseRotation
        {
            set => RaiseAndSetIfChanged(ref _counterClockwiseRotation, value);
            get => _counterClockwiseRotation;
        }

        [JsonProperty(nameof(CounterClockwiseActivationThreshold))]
        public float CounterClockwiseActivationThreshold
        {
            set => RaiseAndSetIfChanged(ref _cct, value);
            get => _cct;
        }

        // should be instantiated by daemon on load
        [JsonProperty(nameof(StepSize))]
        public double? StepSize
        {
            set => RaiseAndSetIfChanged(ref _stepSize, value);
            get => _stepSize;
        }

        [JsonProperty(nameof(EnableMotionTouch))]
        public bool EnableMotionTouch
        {
            set => RaiseAndSetIfChanged(ref _enableMotionTouch, value);
            get => _enableMotionTouch;
        }

        [JsonProperty(nameof(MotionTouchSpeed))]
        public float MotionTouchSpeed
        {
            set => RaiseAndSetIfChanged(ref _motionTouchSpeed, value);
            get => _motionTouchSpeed;
        }

        [JsonProperty(nameof(MotionTouchGlide))]
        public float MotionTouchGlide
        {
            set => RaiseAndSetIfChanged(ref _motionTouchGlide, value);
            get => _motionTouchGlide;
        }

        public bool ShouldSerializeEnableMotionTouch() => EnableMotionTouch;

        public bool ShouldSerializeMotionTouchSpeed() =>
            EnableMotionTouch || Math.Abs(MotionTouchSpeed - DefaultMotionTouchSpeed) > 0.0001f;

        public bool ShouldSerializeMotionTouchGlide() =>
            EnableMotionTouch || Math.Abs(MotionTouchGlide - DefaultMotionTouchGlide) > 0.0001f;
    }
}
