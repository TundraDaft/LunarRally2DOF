using System;
using LogitechG29.Runtime.LogitechSDK;
using UnityEngine;
using G29Device = LogitechG29.Runtime.LogitechG29;

namespace LunarRally
{
    /// <summary>
    /// Обратная связь руля Logitech G29: центрирующая пружина зависит от скорости,
    /// реголит даёт «грунтовую» вибрацию, в полёте руль становится лёгким,
    /// удары и взрывы дёргают руль, светодиоды показывают скорость.
    /// </summary>
    public class WheelForceFeedback : MonoBehaviour
    {
        [SerializeField] private RoverController rover;

        [Tooltip("Рабочий угол руля в градусах (0 — не менять)")]
        [SerializeField] private int operatingRange = 450;

        [Header("Сила эффектов, 0…100")]
        [SerializeField, Range(0, 100)] private int springBase = 20;
        [SerializeField, Range(0, 100)] private int springPerSpeed = 45;
        [SerializeField, Range(0, 100)] private int damperStanding = 35;
        [SerializeField, Range(0, 100)] private int damperMoving = 8;
        [SerializeField, Range(0, 100)] private int regolithRumble = 22;
        [SerializeField, Range(0, 100)] private int impactStrength = 70;

        /// <summary>Отдача реально работает (руль виден и Input System, и Logitech SDK).</summary>
        public bool Active { get; private set; }

        /// <summary>Короткое пояснение для HUD, почему отдачи нет.</summary>
        public string Status { get; private set; } = "";

        private bool _rangeApplied;
        private bool _airborne;
        private bool _rumbling;
        private bool _failed;
        private const int MaxInitAttempts = 10;
        private float _nextInitAttempt;
        private int _initAttempts;

        private void OnEnable()
        {
            if (MotionPlatformBridge.TestRun) { enabled = false; return; }
            if (rover == null) return;
            rover.Landed += OnLanded;
            rover.Crashed += OnCrashed;
        }

        private void OnDisable()
        {
            if (rover != null)
            {
                rover.Landed -= OnLanded;
                rover.Crashed -= OnCrashed;
            }

            if (!MotionPlatformBridge.TestRun) Safe(w => w.StopAllForceFeedback());
            _rangeApplied = false;
        }

        private static G29Device Device => G29Device.Current ?? (G29Device.All.Count > 0 ? G29Device.All[0] : null);

        private void Update()
        {
            Active = false;
            if (_failed || rover == null) return;

            Safe(wheel =>
            {
                // SDK нужно «прокачивать» каждый кадр. Плагин делает это только когда руль уже
                // считается подключённым, поэтому в билде, где SDK стартует раньше окна игры,
                // отдача могла не включиться вовсе. Прокачиваем сами и при необходимости
                // повторяем инициализацию, пока окно в фокусе.
                LogitechGsdk.LogiUpdate();

                if (!wheel.IsConnected)
                {
                    Status = "SDK Logitech не видит руль";
                    if (Application.isFocused && _initAttempts < MaxInitAttempts && Time.unscaledTime >= _nextInitAttempt)
                    {
                        _initAttempts++;
                        _nextInitAttempt = Time.unscaledTime + 3f;
                        LogitechGsdk.LogiSteeringInitialize(false);
                    }

                    return;
                }

                Active = true;
                Status = "";

                if (!_rangeApplied && operatingRange > 0)
                {
                    wheel.SetOperatingRange(operatingRange);
                    _rangeApplied = true;
                }

                var speed01 = rover.Speed01;
                var airborne = rover.IsAirborne;

                if (airborne)
                {
                    if (!_airborne) wheel.PlayCarAirborne();
                }
                else
                {
                    if (_airborne) wheel.StopCarAirborne();

                    var saturation = Mathf.RoundToInt(Mathf.Lerp(springBase, springBase + springPerSpeed, speed01));
                    wheel.PlaySpringForce(0, saturation, Mathf.Clamp(saturation + 10, 0, 100));
                    wheel.PlayDamperForce(Mathf.RoundToInt(Mathf.Lerp(damperStanding, damperMoving, speed01)));
                }

                _airborne = airborne;

                var rumble = !airborne && rover.IsGrounded && rover.Speed > 3f;
                if (rumble)
                {
                    var magnitude = Mathf.RoundToInt(regolithRumble * Mathf.Clamp01(0.3f + speed01 + rover.SuspensionActivity * 0.3f));
                    wheel.PlayDirtRoadEffect(magnitude);
                }
                else if (_rumbling)
                {
                    wheel.StopDirtRoadEffect();
                }

                _rumbling = rumble;
                wheel.PlayLeds(rover.SpeedKmh, 0f, rover.MaxSpeed * 3.6f);
            });
        }

        /// <summary>Боковой рывок руля: side — -1 слева, 1 справа; strength — 0…1.</summary>
        public void SideImpact(float side, float strength)
        {
            if (!Active) return;
            Safe(w => w.PlaySideCollisionForce(Mathf.RoundToInt(Mathf.Sign(side) * impactStrength * Mathf.Clamp01(strength))));
        }

        private void OnLanded(float impactSpeed, float airTime)
        {
            if (!Active) return;
            var strength = Mathf.Clamp01(impactSpeed / 10f);
            Safe(w => w.PlayFontalCollisionForce(Mathf.RoundToInt(impactStrength * strength)));
        }

        private void OnCrashed(float impact)
        {
            if (!Active) return;
            var strength = Mathf.Clamp01(impact / 15f);
            Safe(w => w.PlayFontalCollisionForce(Mathf.RoundToInt(impactStrength * strength)));
        }

        private void Safe(Action<G29Device> action)
        {
            if (_failed) return;
            var wheel = Device;
            if (wheel == null) return;

            try
            {
                action(wheel);
            }
            catch (Exception e)
            {
                // Нет Logitech G HUB или Visual C++ 2013 (msvcr120.dll) — продолжаем без отдачи.
                _failed = true;
                Active = false;
                Status = e is DllNotFoundException ? "нет DLL Logitech / VC++ 2013" : "ошибка SDK";
                Debug.LogWarning($"[G29] Force Feedback отключён: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
