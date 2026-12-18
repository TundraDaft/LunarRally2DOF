using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Motion cueing для платформы с двумя степенями свободы (тангаж + крен).
    /// Смешивает наклон корпуса, продольные/боковые перегрузки (tilt coordination),
    /// толчки при приземлении, тряску от взрывов и «рябь» грунта; затем ограничивает
    /// углы и скорость их изменения, чтобы беречь железо и пилота.
    /// Знаки как у transform.eulerAngles: Pitch &gt; 0 — нос вниз, Roll &gt; 0 — правый борт вверх.
    /// </summary>
    [DefaultExecutionOrder(100)]
    public class MotionCueing : MonoBehaviour
    {
        [SerializeField] private RoverController rover;

        [Header("Общая интенсивность")]
        [Tooltip("Сила движения (F6/F7 в игре). 1.0 — уверенный отклик на уклонах и манёврах")]
        [Range(0f, 1.5f)] public float intensity = 1.0f;

        [Header("Наклон корпуса")]
        [Tooltip("Какая доля реального наклона машины передаётся на платформу")]
        [SerializeField, Range(0f, 2.5f)] private float tiltGain = 2.0f;
        [Tooltip("Доля наклона, передаваемая в полёте")]
        [SerializeField, Range(0f, 1f)] private float airTiltFactor = 0.35f;
        [Tooltip("Наклон передаётся полностью, пока up.y машины выше этого значения (0.6 ≈ 53°)")]
        [SerializeField, Range(0f, 1f)] private float uprightUpDot = 0.6f;
        [Tooltip("…и совсем не передаётся ниже этого (0.3 ≈ 72°): машина опрокинулась")]
        [SerializeField, Range(0f, 1f)] private float flippedUpDot = 0.3f;

        [Header("Перегрузки, градусов на 1 м/с²")]
        [Tooltip("Разгон → откидывает назад, торможение → клюёт вперёд")]
        [SerializeField] private float surgeGain = 1.05f;
        [Tooltip("Поворот → прижимает к внешнему борту")]
        [SerializeField] private float swayGain = 0.85f;
        [SerializeField] private float maxAccelCue = 5.5f;
        [Tooltip("Сглаживание перегрузок, с: убирает дёрганье от мелких толчков подвески")]
        [SerializeField] private float accelSmoothing = 0.18f;

        [Header("Мёртвые зоны (убирают дрейф на ровном месте)")]
        [SerializeField] private float surfaceDeadzone = 0.15f;
        [SerializeField] private float surgeDeadzone = 0.45f;
        [SerializeField] private float swayDeadzone = 0.55f;

        [Header("Удары и тряска")]
        [SerializeField] private float landingKickPerMs = 0.9f;
        [SerializeField] private float maxLandingKick = 4.5f;
        [SerializeField] private float kickDecay = 3.5f;
        [SerializeField] private float shakeDecay = 2.5f;
        [SerializeField] private float shakeFrequency = 6f;
        [Tooltip("Рябь от неровностей грунта, градусов на 1 м/с работы подвески")]
        [SerializeField] private float rumbleGain = 0.12f;

        [Header("Ограничения платформы (по паспорту — до 15°)")]
        [Tooltip("Плавно «поджимать» углы у предела, а не упираться в него")]
        [SerializeField] private bool softLimit = true;
        [SerializeField] private float pitchLimit = 15f;
        [SerializeField] private float rollLimit = 15f;
        [Tooltip("Максимальная скорость изменения угла, °/с")]
        [SerializeField] private float maxRate = 22f;
        [SerializeField] private float smoothTime = 0.20f;

        [Header("Парковка")]
        [SerializeField] private float parkRate = 22f;
        [SerializeField] private float parkSmoothTime = 0.22f;

        /// <summary>Итоговый тангаж платформы, градусы (+ = нос вниз).</summary>
        public float Pitch { get; private set; }

        /// <summary>Итоговый крен платформы, градусы (+ = правый борт вверх).</summary>
        public float Roll { get; private set; }

        /// <summary>Только наклон корпуса, без перегрузок и тряски (те же пределы и сглаживание).</summary>
        public float TiltPitch { get; private set; }

        public float TiltRoll { get; private set; }

        /// <summary>Курс машины, -180…180.</summary>
        public float Yaw { get; private set; }

        /// <summary>Углы корпуса ровно как в примере плагина 2DOF (eulerAngles со знаком); на парковке — ноль.</summary>
        public Vector3 RawAngles { get; private set; }

        /// <summary>0 — платформа запаркована, 1 — работает. Плавно меняется за секунду.</summary>
        public float ParkBlend { get; private set; }

        /// <summary>Игра просит парковку (меню, пауза, конец игры).</summary>
        public bool Parked { get; set; } = true;

        /// <summary>Оператор остановил платформу (F8) — держим ноль независимо от игры.</summary>
        public bool EmergencyHold { get; set; }

        public bool IsParked => Parked || EmergencyHold;

        /// <summary>Ручной тест осей (градусы): работает только на парковке, чтобы проверить знаки до заезда.</summary>
        public Vector2 ManualTest { get; set; }

        public float PitchLimit => pitchLimit;
        public float RollLimit => rollLimit;
        public float MaxRate => maxRate;

        private float _pitchVelocity, _rollVelocity, _tiltPitchVelocity, _tiltRollVelocity;
        private float _kickPitch, _kickRoll;
        private float _shake;
        private float _noiseTime;
        private float _groundBlend = 1f;
        private float _uprightBlend = 1f;
        private Vector3 _accel;

        private void OnEnable()
        {
            if (rover == null) return;
            rover.Landed += OnLanded;
            rover.Crashed += OnCrashed;
        }

        private void OnDisable()
        {
            if (rover == null) return;
            rover.Landed -= OnLanded;
            rover.Crashed -= OnCrashed;
        }

        /// <summary>Тряска (взрыв, удар), 0…1.</summary>
        public void AddShake(float amount) => _shake = Mathf.Clamp(_shake + amount, 0f, 1.5f);

        /// <summary>Мгновенный толчок, градусы.</summary>
        public void AddKick(float pitch, float roll)
        {
            _kickPitch = Mathf.Clamp(_kickPitch + pitch, -maxLandingKick, maxLandingKick);
            _kickRoll = Mathf.Clamp(_kickRoll + roll, -maxLandingKick, maxLandingKick);
        }

        private void OnLanded(float impactSpeed, float airTime)
        {
            var kick = Mathf.Min(impactSpeed * landingKickPerMs, maxLandingKick);
            AddKick(kick, Random.Range(-0.35f, 0.35f) * kick);
            AddShake(Mathf.Clamp01(impactSpeed / 12f) * 0.5f);
        }

        private void OnCrashed(float impact) => AddShake(Mathf.Clamp01(impact / 15f));

        private void LateUpdate()
        {
            // Unscaled: на паузе (timeScale = 0) платформа всё равно должна уйти в ноль.
            var dt = Time.unscaledDeltaTime;
            if (dt <= 0f || rover == null) return;

            var t = rover.transform;
            var forward = t.forward;
            var right = t.right;
            Yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;

            var parked = IsParked;
            ParkBlend = Mathf.MoveTowards(ParkBlend, parked ? 0f : 1f, dt);


            float targetPitch = 0f, targetRoll = 0f, targetTiltPitch = 0f, targetTiltRoll = 0f;

            if (!parked)
            {
                // 1. Реальный наклон поверхности по высотам 4 колёс (на ровном месте — точный 0°).
                var bodyPitch = Deadzone(rover.SurfacePitch, surfaceDeadzone);
                var bodyRoll = Deadzone(rover.SurfaceRoll, surfaceDeadzone);

                // 2. Перегрузки: tilt coordination (с мёртвой зоной и гашением на месте).
                _accel = Vector3.Lerp(_accel, rover.LocalAcceleration, 1f - Mathf.Exp(-dt / Mathf.Max(0.01f, accelSmoothing)));
                var a = _accel;
                var speedMask = Mathf.InverseLerp(1.0f, 3.5f, rover.Speed);
                var surge = Mathf.Clamp(-Deadzone(a.z, surgeDeadzone) * surgeGain * speedMask, -maxAccelCue, maxAccelCue);
                var sway = Mathf.Clamp(Deadzone(a.x, swayDeadzone) * swayGain * speedMask, -maxAccelCue, maxAccelCue);

                // 3. Рябь грунта (только на заметных неровностях) и тряска от ударов.
                _noiseTime += dt * shakeFrequency;
                var rumble = rover.IsGrounded && rover.Speed > 3f && rover.SuspensionActivity > 0.35f
                    ? (rover.SuspensionActivity - 0.35f) * rumbleGain * rover.Speed01
                    : 0f;
                var shake = _shake * _shake * 1.2f + rumble;
                var noisePitch = (Mathf.PerlinNoise(_noiseTime, 0.3f) - 0.5f) * 2f * shake;
                var noiseRoll = (Mathf.PerlinNoise(0.7f, _noiseTime) - 0.5f) * 2f * shake;

                // 4. В полёте — «невесомость»: кувырки корпуса почти не передаются на платформу.
                _groundBlend = Mathf.MoveTowards(_groundBlend, rover.IsAirborne ? 0f : 1f, dt * 3f);
                var air = Mathf.Lerp(airTiltFactor, 1f, _groundBlend);

                // 5. Машина опрокинулась (крен/тангаж больше ~55–70°) — платформа всё равно не может
                //    это показать, поэтому не держим пилота на упоре, а плавно выравниваемся.
                var upright = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(flippedUpDot, uprightUpDot, t.up.y));
                _uprightBlend = Mathf.MoveTowards(_uprightBlend, upright, dt * 2f);
                air *= _uprightBlend;

                targetPitch = (bodyPitch * tiltGain * air + surge + _kickPitch + noisePitch) * intensity;
                targetRoll = (bodyRoll * tiltGain * air + sway + _kickRoll + noiseRoll) * intensity;
                targetTiltPitch = bodyPitch * air * intensity;
                targetTiltRoll = bodyRoll * air * intensity;
            }
            else
            {
                _accel = Vector3.zero;
                _kickPitch = 0f;
                _kickRoll = 0f;
                _shake = 0f;
                if (!EmergencyHold)
                {
                    targetPitch = targetTiltPitch = ManualTest.x;
                    targetRoll = targetTiltRoll = ManualTest.y;
                }
            }

            var decay = Mathf.Exp(-kickDecay * dt);
            _kickPitch *= decay;
            _kickRoll *= decay;
            _shake *= Mathf.Exp(-shakeDecay * dt);

            var rate = parked ? parkRate : maxRate;
            var smooth = parked ? parkSmoothTime : smoothTime;
            if (softLimit && !parked)
            {
                targetPitch = SoftClip(targetPitch, pitchLimit);
                targetRoll = SoftClip(targetRoll, rollLimit);
                targetTiltPitch = SoftClip(targetTiltPitch, pitchLimit);
                targetTiltRoll = SoftClip(targetTiltRoll, rollLimit);
            }

            Pitch = Limit(Pitch, targetPitch, ref _pitchVelocity, pitchLimit, rate, smooth, dt);
            Roll = Limit(Roll, targetRoll, ref _rollVelocity, rollLimit, rate, smooth, dt);
            TiltPitch = Limit(TiltPitch, targetTiltPitch, ref _tiltPitchVelocity, pitchLimit, rate, smooth, dt);
            TiltRoll = Limit(TiltRoll, targetTiltRoll, ref _tiltRollVelocity, rollLimit, rate, smooth, dt);

            // Реальные углы поверхности с курсом; на парковке — ровно (0, 0, 0) или ручной тест осей.
            var sample = new Vector3(rover.SurfacePitch, Yaw, rover.SurfaceRoll);
            RawAngles = Vector3.Lerp(new Vector3(Pitch, 0f, Roll), sample, ParkBlend);
        }

        private static float Deadzone(float value, float dz) =>
            Mathf.Abs(value) <= dz ? 0f : Mathf.Sign(value) * (Mathf.Abs(value) - dz);

        /// <summary>Сглаживание + жёсткие пределы по углу и по скорости + точный выход в ноль.</summary>
        private static float Limit(float current, float target, ref float velocity, float limit, float rate, float smooth, float dt)
        {
            target = Mathf.Clamp(target, -limit, limit);
            var returningZero = Mathf.Abs(target) < 0.05f;
            if (returningZero && velocity * (target - current) < 0f) velocity = 0f;

            var next = Mathf.SmoothDamp(current, target, ref velocity, smooth, rate, dt);
            next = Mathf.MoveTowards(current, next, rate * dt);
            if (float.IsNaN(next))
            {
                velocity = 0f;
                return 0f;
            }

            if (returningZero && Mathf.Abs(next) < 0.08f && Mathf.Abs(velocity) < 0.6f)
            {
                next = Mathf.MoveTowards(current, 0f, rate * dt);
                if (Mathf.Approximately(next, 0f)) velocity = 0f;
                return next;
            }

            return Mathf.Clamp(next, -limit, limit);
        }

        /// <summary>Мягкое ограничение: малые углы почти без изменений, большие плавно подходят к пределу.</summary>
        private static float SoftClip(float value, float limit) => limit * (float)System.Math.Tanh(value / limit);
    }
}
