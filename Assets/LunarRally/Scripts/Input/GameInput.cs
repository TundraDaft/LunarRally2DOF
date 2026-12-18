using LogitechG29.Sample.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using G29Device = LogitechG29.Runtime.LogitechG29;

namespace LunarRally
{
    /// <summary>
    /// Единая точка ввода: руль Logitech G29 (через InputControllerReader из плагина),
    /// клавиатура и геймпад. Значения со всех устройств смешиваются — побеждает самое сильное,
    /// поэтому играть можно и без руля.
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public class GameInput : MonoBehaviour
    {
        [Header("Руль Logitech G29")]
        [Tooltip("ScriptableObject из плагина LogitechG29 (Sample/Input/InputControllerReader.asset)")]
        [SerializeField] private InputControllerReader wheelReader;

        [Tooltip("Мёртвая зона руля")]
        [SerializeField, Range(0f, 0.2f)] private float steerDeadzone = 0.015f;

        [Tooltip("Кривая руля: 1 — линейно, больше — мягче в центре")]
        [SerializeField, Range(1f, 3f)] private float steerExponent = 1.35f;

        [Header("Клавиатура")]
        [Tooltip("Скорость доворота руля с клавиатуры, ед/с")]
        [SerializeField] private float keyboardSteerSpeed = 3.5f;

        [Tooltip("Скорость возврата руля в центр с клавиатуры, ед/с")]
        [SerializeField] private float keyboardSteerReturn = 6f;

        /// <summary>Руль, -1 (влево) … 1 (вправо).</summary>
        public float Steer { get; private set; }

        /// <summary>Газ, 0…1.</summary>
        public float Throttle { get; private set; }

        /// <summary>Тормоз / задний ход, 0…1.</summary>
        public float Brake { get; private set; }

        public bool Boost { get; private set; }
        public bool ResetPressed { get; private set; }
        public bool CameraPressed { get; private set; }
        public bool StartPressed { get; private set; }
        public bool PausePressed { get; private set; }
        public bool RecenterPressed { get; private set; }
        public bool AutopilotTogglePressed { get; private set; }

        /// <summary>Выход из игры (Q) и возврат в меню (M) — только с клавиатуры оператора.</summary>
        public bool QuitPressed { get; private set; }

        public bool MenuPressed { get; private set; }

        /// <summary>Что делает человек (без автопилота): x — руль, y — газ, z — тормоз.</summary>
        public Vector3 HumanInput { get; private set; }

        /// <summary>Подключён ли руль G29.</summary>
        public bool WheelConnected => G29Device.All.Count > 0;

        /// <summary>Какое устройство сейчас реально рулит (для HUD).</summary>
        public string ActiveDevice { get; private set; } = "клавиатура";

        // Внешнее управление (автопилот / автотест) — перекрывает все устройства.
        private bool _overrideActive;
        private float _overrideSteer, _overrideThrottle, _overrideBrake;
        private bool _overrideBoost, _overrideStart;

        private bool _prevReset, _prevCamera, _prevStart, _prevPause, _prevRecenter, _prevAutopilot;
        private float _keyboardSteer;

        public void SetOverride(float steer, float throttle, float brake, bool boost)
        {
            _overrideActive = true;
            _overrideSteer = steer;
            _overrideThrottle = throttle;
            _overrideBrake = brake;
            _overrideBoost = boost;
        }

        public void ClearOverride() => _overrideActive = false;

        /// <summary>Нажать «старт» программно (один кадр).</summary>
        public void PressStart() => _overrideStart = true;

        private void Awake()
        {
            // Оператор может кликнуть в окно программы платформы — руль при этом должен продолжать
            // работать, а не «умирать» вместе с фокусом окна игры.
            InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
        }

        private void Update()
        {
            float steer = 0f, throttle = 0f, brake = 0f;
            bool boost = false, reset = false, cam = false, start = false, pause = false, recenter = false, autopilot = false;
            var device = "клавиатура";

            // --- Руль G29 ---
            if (wheelReader != null && WheelConnected)
            {
                var s = wheelReader.Steering;
                s = Mathf.Abs(s) < steerDeadzone ? 0f : Mathf.Sign(s) * Mathf.Pow(Mathf.Abs(s), steerExponent);
                steer = Mathf.Clamp(s, -1f, 1f);
                throttle = Mathf.Clamp01(wheelReader.Throttle);
                brake = Mathf.Clamp01(wheelReader.Brake);

                boost = wheelReader.SouthButton || wheelReader.RightShift;
                reset = wheelReader.NorthButton;
                cam = wheelReader.EastButton || wheelReader.LeftShift;
                start = wheelReader.SouthButton || wheelReader.Return;
                pause = wheelReader.Options || wheelReader.Share;
                recenter = wheelReader.WestButton;

                if (Mathf.Abs(steer) > 0.05f || throttle > 0.05f || brake > 0.05f)
                {
                    device = "руль G29";
                }
            }

            // --- Клавиатура ---
            var kb = Keyboard.current;
            if (kb != null)
            {
                var left = kb.aKey.isPressed || kb.leftArrowKey.isPressed;
                var right = kb.dKey.isPressed || kb.rightArrowKey.isPressed;
                var target = (right ? 1f : 0f) - (left ? 1f : 0f);
                var rate = Mathf.Approximately(target, 0f) ? keyboardSteerReturn : keyboardSteerSpeed;
                _keyboardSteer = Mathf.MoveTowards(_keyboardSteer, target, rate * Time.unscaledDeltaTime);

                var kThrottle = kb.wKey.isPressed || kb.upArrowKey.isPressed ? 1f : 0f;
                var kBrake = kb.sKey.isPressed || kb.downArrowKey.isPressed ? 1f : 0f;

                if (Mathf.Abs(_keyboardSteer) > Mathf.Abs(steer)) steer = _keyboardSteer;
                if (kThrottle > throttle) { throttle = kThrottle; device = "клавиатура"; }
                if (kBrake > brake) brake = kBrake;

                boost |= kb.spaceKey.isPressed || kb.leftShiftKey.isPressed;
                reset |= kb.rKey.isPressed;
                cam |= kb.cKey.isPressed;
                start |= kb.enterKey.isPressed || kb.numpadEnterKey.isPressed;
                pause |= kb.escapeKey.isPressed || kb.pKey.isPressed;
                recenter |= kb.backspaceKey.isPressed;
                autopilot |= kb.f9Key.isPressed;
                QuitPressed = kb.qKey.wasPressedThisFrame;
                MenuPressed = kb.mKey.wasPressedThisFrame;
            }

            // --- Геймпад ---
            var pad = Gamepad.current;
            if (pad != null)
            {
                var ps = pad.leftStick.x.ReadValue();
                if (Mathf.Abs(ps) > 0.12f && Mathf.Abs(ps) > Mathf.Abs(steer)) { steer = ps; device = "геймпад"; }
                throttle = Mathf.Max(throttle, pad.rightTrigger.ReadValue());
                brake = Mathf.Max(brake, pad.leftTrigger.ReadValue());
                boost |= pad.buttonSouth.isPressed || pad.rightShoulder.isPressed;
                reset |= pad.buttonNorth.isPressed;
                cam |= pad.buttonEast.isPressed;
                start |= pad.buttonSouth.isPressed;
                pause |= pad.startButton.isPressed;
                recenter |= pad.buttonWest.isPressed;
            }

            HumanInput = new Vector3(steer, throttle, brake);

            // --- Автопилот / автотест ---
            if (_overrideActive)
            {
                steer = _overrideSteer;
                throttle = _overrideThrottle;
                brake = _overrideBrake;
                boost = _overrideBoost;
                device = "автопилот";
            }

            if (_overrideStart)
            {
                start = true;
                _overrideStart = false;
            }

            Steer = steer;
            Throttle = throttle;
            Brake = brake;
            Boost = boost;
            ActiveDevice = device;

            ResetPressed = reset && !_prevReset;
            CameraPressed = cam && !_prevCamera;
            StartPressed = start && !_prevStart;
            PausePressed = pause && !_prevPause;
            RecenterPressed = recenter && !_prevRecenter;
            AutopilotTogglePressed = autopilot && !_prevAutopilot;

            _prevReset = reset;
            _prevCamera = cam;
            _prevStart = start;
            _prevPause = pause;
            _prevRecenter = recenter;
            _prevAutopilot = autopilot;
        }
    }
}
