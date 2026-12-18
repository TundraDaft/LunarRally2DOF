using System;
using System.Collections.Generic;
using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Аркадный луноход на лучевой подвеске (raycast suspension).
    /// Предсказуемо ведёт себя при низкой гравитации и на MeshCollider-рельефе,
    /// в полёте позволяет немного управлять корпусом, умеет сам вставать на колёса.
    /// Порядок колёс: 0 — переднее левое, 1 — переднее правое, 2 — заднее левое, 3 — заднее правое.
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    public class RoverController : MonoBehaviour
    {
        [Serializable]
        public class Wheel
        {
            [Tooltip("Точка крепления подвески в локальных координатах корпуса")]
            public Vector3 mountPoint;

            [Tooltip("Узел колеса: двигается по подвеске и поворачивается рулём")]
            public Transform pivot;

            [Tooltip("Вращающаяся часть колеса")]
            public Transform spinner;

            public bool steerable;

            [NonSerialized] public bool grounded;
            [NonSerialized] public float compression;
            [NonSerialized] public float length;
            [NonSerialized] public float visualLength;
            [NonSerialized] public Vector3 contactPoint;
            [NonSerialized] public Vector3 contactNormal;
            [NonSerialized] public float spinAngle;
            [NonSerialized] public float spinSpeed;
            [NonSerialized] public float load;
        }

        [Header("Ссылки")]
        [SerializeField] private GameInput input;
        [SerializeField] private Wheel[] wheels = Array.Empty<Wheel>();

        [Header("Масса")]
        [SerializeField] private float mass = 800f;
        [SerializeField] private Vector3 centerOfMass = new(0f, -0.35f, 0f);

        [Header("Подвеска")]
        [SerializeField] private float suspensionLength = 0.65f;
        [SerializeField] private float wheelRadius = 0.48f;
        [SerializeField] private float springStrength = 3600f;
        [Tooltip("Прогрессивная добавка ~x³ — мягкий отбойник при сильном сжатии")]
        [SerializeField] private float springProgressive = 9000f;
        [SerializeField] private float damperStrength = 1150f;
        [SerializeField] private float maxWheelLoad = 4800f;
        [SerializeField] private LayerMask groundMask = ~(1 << 2);

        [Header("Двигатель и тормоза")]
        [SerializeField] private float driveForce = 4500f;
        [SerializeField] private float maxSpeed = 15.8f;
        [SerializeField] private float reverseSpeed = 9.5f;
        [SerializeField] private float brakeForce = 6400f;
        [SerializeField] private float rollingResistance = 90f;
        [Tooltip("Предел тяги как множитель нагрузки на колесо (≈ тангенс предельного уклона)")]
        [SerializeField] private float tractionLimit = 1.25f;

        [Header("Руль и сцепление")]
        [SerializeField] private float maxSteerAngle = 32f;
        [SerializeField] private float highSpeedSteerAngle = 10f;
        [SerializeField, Range(0f, 1f)] private float frontGrip = 0.55f;
        [SerializeField, Range(0f, 1f)] private float rearGrip = 0.42f;
        [Tooltip("Предел боковой силы как множитель нагрузки на колесо")]
        [SerializeField] private float lateralFrictionLimit = 1.7f;
        [Tooltip("Скорость поворота колёс, доля полного выворота в секунду")]
        [SerializeField] private float steerRate = 4f;

        [Header("Ракетный ускоритель")]
        [SerializeField] private float boostThrust = 2800f;
        [SerializeField] private float boostSpeedBonus = 3.8f;
        [SerializeField] private float boostDrain = 0.25f;
        [SerializeField] private float boostRegen = 0.12f;

        [Header("Управление в полёте")]
        [SerializeField] private float airYawTorque = 0.8f;

        [Header("Авто-переворот")]
        [SerializeField] private float flipRecoverDelay = 2.5f;

        /// <summary>Приземление: (вертикальная скорость удара, м/с; время в полёте, с).</summary>
        public event Action<float, float> Landed;

        /// <summary>Удар корпусом: относительная скорость, м/с.</summary>
        public event Action<float> Crashed;

        /// <summary>Удар корпусом с локальным направлением контакта: (локальный вектор к точке удара, скорость м/с).</summary>
        public event Action<Vector3, float> CrashedAt;

        public event Action ResetPerformed;

        public Rigidbody Body => _rb;
        public IReadOnlyList<Wheel> Wheels => wheels;
        public float WheelRadius => wheelRadius;
        public float MaxSpeed => maxSpeed;
        public float ForwardSpeed { get; private set; }
        public float Speed => _rb != null ? _rb.linearVelocity.magnitude : 0f;
        public float SpeedKmh => Speed * 3.6f;
        public float Speed01 => Mathf.Clamp01(Speed / maxSpeed);
        public Vector3 GroundNormal { get; private set; } = Vector3.up;
        /// <summary>Геометрический тангаж по высотам 4 колёс, градусы (+ = нос вниз, как eulerAngles.x).</summary>
        public float SurfacePitch { get; private set; }
        /// <summary>Геометрический крен по высотам 4 колёс, градусы (+ = правый борт вверх, как eulerAngles.z).</summary>
        public float SurfaceRoll { get; private set; }
        public int GroundedWheels { get; private set; }
        public bool IsGrounded => GroundedWheels > 0;

        /// <summary>Настоящий полёт: ни колёса, ни корпус не касаются грунта.</summary>
        public bool IsAirborne { get; private set; }
        public float AirTime { get; private set; }
        public float BoostEnergy { get; private set; } = 1f;
        public bool IsBoosting { get; private set; }
        public float SteerAngle { get; private set; }
        public float ThrottleApplied { get; private set; }

        /// <summary>Ускорение корпуса в его локальных осях (x — вбок, y — вверх, z — вперёд), м/с².</summary>
        public Vector3 LocalAcceleration { get; private set; }

        /// <summary>Насколько «трясёт» подвеску — средняя скорость её работы, м/с.</summary>
        public float SuspensionActivity { get; private set; }

        /// <summary>0…1 — прогресс авто-переворота (для HUD).</summary>
        public float FlipProgress => Mathf.Clamp01(_flipTimer / flipRecoverDelay);

        /// <summary>Можно ли управлять (выключается в меню и после проигрыша).</summary>
        public bool ControlsEnabled { get; set; } = true;

        private Rigidbody _rb;
        private Vector3 _prevVelocity;
        private float _airVerticalSpeed;
        private float _flipTimer;
        private bool _bodyTouching;
        private float _steerSmoothed;
        private float _steerVelocity;

        private void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            _rb.rotation = Heading(transform.rotation);
            _rb.mass = mass;
            _rb.centerOfMass = centerOfMass;
            // При ручном выборе главных осей явно задаём момент инерции шасси.
            // Иначе PhysX может взять единичный тензор из сериализованного Rigidbody.
            var bounds = GetComponent<BoxCollider>().size;
            var squared = Vector3.Scale(bounds, bounds);
            _rb.inertiaTensor = mass / 12f * new Vector3(squared.y + squared.z, squared.x + squared.z, squared.x + squared.y);
            _rb.inertiaTensorRotation = Quaternion.identity;
            _rb.constraints |= RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;
            _rb.interpolation = RigidbodyInterpolation.Interpolate;
            _rb.collisionDetectionMode = CollisionDetectionMode.Continuous;
            _rb.linearDamping = 0.02f;
            _rb.angularDamping = 1.2f;

            foreach (var w in wheels)
            {
                w.length = suspensionLength;
                w.visualLength = suspensionLength;
            }
        }

        private void FixedUpdate()
        {
            var dt = Time.fixedDeltaTime;
            var hasInput = ControlsEnabled && input != null;
            var steerIn = hasInput ? input.Steer : 0f;
            var throttle = hasInput ? input.Throttle : 0f;
            var brake = hasInput ? input.Brake : 0f;

            var velocity = _rb.linearVelocity;
            var up = transform.up;
            var forward = transform.forward;
            ForwardSpeed = Vector3.Dot(velocity, forward);

            var speedFactor = Mathf.Clamp01(Mathf.Abs(ForwardSpeed) / maxSpeed);
            // Руль поворачивает колёса не мгновенно: резкий рывок рулём = резкая боковая
            // перегрузка = рывок платформы. 0.25 с на полный выворот почти не ощущается.
            _steerSmoothed = Mathf.SmoothDamp(_steerSmoothed, steerIn, ref _steerVelocity, 0.13f, steerRate, dt);
            SteerAngle = _steerSmoothed * Mathf.Lerp(maxSteerAngle, highSpeedSteerAngle, speedFactor);

            UpdateBoost(hasInput && input.Boost, dt);

            // Газ/тормоз/задний ход.
            float drive = 0f, braking = 0f;
            if (throttle > 0.01f)
            {
                if (ForwardSpeed < -1f) braking = throttle;
                else drive = throttle;
            }

            if (brake > 0.01f)
            {
                if (ForwardSpeed > 1f) braking = Mathf.Max(braking, brake);
                else drive -= brake;
            }

            if (!hasInput)
            {
                // Без управления луноход плавно останавливается и встаёт на ручник.
                drive = 0f;
                braking = Speed < 2f ? 1f : 0.6f;
            }

            ThrottleApplied = Mathf.Abs(drive);

            // --- Подвеска ---
            var grounded = 0;
            var activity = 0f;
            var normals = Vector3.zero;
            var maxDistance = suspensionLength + wheelRadius;

            foreach (var w in wheels)
            {
                var origin = transform.TransformPoint(w.mountPoint);
                var prevLength = w.length;

                if (Physics.Raycast(origin, -up, out var hit, maxDistance, groundMask, QueryTriggerInteraction.Ignore))
                {
                    w.grounded = true;
                    grounded++;
                    w.length = hit.distance - wheelRadius;
                    w.contactPoint = hit.point;
                    w.contactNormal = hit.normal;
                    normals += hit.normal;

                    var x = suspensionLength - w.length;
                    w.compression = Mathf.Clamp01(x / suspensionLength);
                    var compressionVelocity = (prevLength - w.length) / dt;
                    activity += Mathf.Abs(compressionVelocity);

                    var spring = springStrength * x + springProgressive * x * x * x;
                    var damper = damperStrength * compressionVelocity;
                    w.load = Mathf.Clamp(spring + damper, 0f, maxWheelLoad);
                    _rb.AddForceAtPosition(up * w.load, origin);
                }
                else
                {
                    w.grounded = false;
                    w.length = suspensionLength;
                    w.compression = 0f;
                    w.load = 0f;
                }
            }

            GroundNormal = grounded > 0 ? normals.normalized : Vector3.up;
            UpdateSurfaceAngles(grounded);

            // --- Шины: боковое сцепление, тяга, тормоз ---
            var topSpeed = maxSpeed + (IsBoosting ? boostSpeedBonus : 0f);
            var wheelMass = mass / Mathf.Max(1, wheels.Length);

            foreach (var w in wheels)
            {
                var steer = w.steerable ? SteerAngle : 0f;
                var wheelRotation = transform.rotation * Quaternion.Euler(0f, steer, 0f);

                if (!w.grounded)
                {
                    // Колесо в воздухе раскручивается газом и медленно останавливается.
                    w.spinSpeed = Mathf.Lerp(w.spinSpeed, drive * 25f, dt * 1.5f);
                    w.spinAngle += w.spinSpeed * Mathf.Rad2Deg * dt;
                    continue;
                }

                var wheelForward = Vector3.ProjectOnPlane(wheelRotation * Vector3.forward, w.contactNormal).normalized;
                var wheelRight = Vector3.ProjectOnPlane(wheelRotation * Vector3.right, w.contactNormal).normalized;

                var mount = transform.TransformPoint(w.mountPoint);
                // Силы прикладываем на высоте центра масс — так луноход не кувыркается в поворотах.
                var forcePoint = transform.TransformPoint(new Vector3(w.mountPoint.x, centerOfMass.y, w.mountPoint.z));
                var pointVelocity = _rb.GetPointVelocity(mount);
                var lateralVelocity = Vector3.Dot(pointVelocity, wheelRight);
                var forwardVelocity = Vector3.Dot(pointVelocity, wheelForward);

                var grip = w.steerable ? frontGrip : rearGrip;
                var lateralLimit = w.load * lateralFrictionLimit;
                var lateralForce = Mathf.Clamp(-lateralVelocity * grip * wheelMass / dt, -lateralLimit, lateralLimit);
                _rb.AddForceAtPosition(wheelRight * lateralForce, forcePoint);

                var longitudinal = 0f;
                if (drive > 0f)
                {
                    var k = Mathf.Clamp01(forwardVelocity / topSpeed);
                    longitudinal += drive * driveForce / wheels.Length * (1f - k * k) * (IsBoosting ? 1.4f : 1f);
                }
                else if (drive < 0f)
                {
                    var k = Mathf.Clamp01(-forwardVelocity / reverseSpeed);
                    longitudinal += drive * driveForce / wheels.Length * (1f - k * k);
                }
                else
                {
                    longitudinal -= forwardVelocity * rollingResistance;
                }

                // Тяга ограничена сцеплением: на пологом грунте не мешает, а на стену гор не заедешь.
                var traction = w.load * tractionLimit;
                longitudinal = Mathf.Clamp(longitudinal, -traction, traction);

                if (braking > 0f)
                {
                    var stopForce = Mathf.Abs(forwardVelocity) * wheelMass / dt;
                    longitudinal -= Mathf.Sign(forwardVelocity) * Mathf.Min(braking * brakeForce / wheels.Length, stopForce);
                }

                _rb.AddForceAtPosition(wheelForward * longitudinal, forcePoint);

                w.spinSpeed = forwardVelocity / wheelRadius;
                w.spinAngle += w.spinSpeed * Mathf.Rad2Deg * dt;
            }

            // --- Ракетный ускоритель работает и на земле, и в воздухе ---
            if (IsBoosting)
            {
                var headroom = Mathf.Clamp01((topSpeed - ForwardSpeed) / boostSpeedBonus);
                _rb.AddForce(forward * (boostThrust * headroom));
            }

            var planar = Vector3.ProjectOnPlane(velocity, Vector3.up);
            if (planar.magnitude > topSpeed)
                _rb.AddForce(-planar.normalized * Mathf.Min(2f, (planar.magnitude - topSpeed) / dt), ForceMode.Acceleration);

            // --- Управление корпусом в полёте ---
            // Без колёс на грунте, но с корпусом на грунте (лежит на крыше/боку) — это не полёт.
            // Спящее тело не присылает OnCollisionStay — лежащую неподвижно машину полётом не считаем.
            IsAirborne = grounded == 0 && !_bodyTouching && !_rb.IsSleeping();
            _bodyTouching = false;

            if (grounded == 0)
            {
                if (IsAirborne)
                {
                    AirTime += dt;
                    _airVerticalSpeed = velocity.y;
                }
                else
                {
                    AirTime = 0f;
                }

                if (ControlsEnabled)
                {
                    _rb.AddTorque(Vector3.up * (steerIn * airYawTorque), ForceMode.Acceleration);
                }
            }
            else
            {
                if (AirTime > 0.25f && GroundedWheels == 0)
                {
                    Landed?.Invoke(Mathf.Max(0f, -_airVerticalSpeed), AirTime);
                }

                AirTime = 0f;
            }

            GroundedWheels = grounded;
            SuspensionActivity = Mathf.Lerp(SuspensionActivity, activity / Mathf.Max(1, wheels.Length), 0.2f);

            // Ускорение корпуса — для системы motion cueing.
            var acceleration = (velocity - _prevVelocity) / dt;
            _prevVelocity = velocity;
            if (velocity.sqrMagnitude < 0.09f)
            {
                LocalAcceleration = Vector3.Lerp(LocalAcceleration, Vector3.zero, 0.45f);
            }
            else
            {
                LocalAcceleration = Vector3.Lerp(LocalAcceleration, transform.InverseTransformDirection(acceleration), 0.25f);
            }
        }

        /// <summary>
        /// Вычисляет реальный тангаж и крен плоскости по высотам контакта 4 колёс (0=FL, 1=FR, 2=RL, 3=RR).
        /// На ровной поверхности даёт точный 0°, на кочках и уклонах — реальный угол машины без шума от нормалей треугольников.
        /// </summary>
        private void UpdateSurfaceAngles(int grounded)
        {
            if (grounded == 0 || wheels.Length < 4)
            {
                SurfacePitch = 0f;
                SurfaceRoll = 0f;
                return;
            }

            if (grounded >= 3)
            {
                var h0 = wheels[0].contactPoint.y;
                var h1 = wheels[1].contactPoint.y;
                var h2 = wheels[2].contactPoint.y;
                var h3 = wheels[3].contactPoint.y;

                // Если 1 колесо оторвалось на гребне — достраиваем его высоту по плоскости остальных трёх.
                if (!wheels[0].grounded) h0 = h1 + h2 - h3;
                else if (!wheels[1].grounded) h1 = h0 + h3 - h2;
                else if (!wheels[2].grounded) h2 = h0 + h3 - h1;
                else if (!wheels[3].grounded) h3 = h1 + h2 - h0;

                var wheelbase = Mathf.Max(0.5f, Mathf.Abs((wheels[0].mountPoint.z + wheels[1].mountPoint.z - wheels[2].mountPoint.z - wheels[3].mountPoint.z) * 0.5f));
                var trackWidth = Mathf.Max(0.5f, Mathf.Abs((wheels[1].mountPoint.x + wheels[3].mountPoint.x - wheels[0].mountPoint.x - wheels[2].mountPoint.x) * 0.5f));

                var frontY = (h0 + h1) * 0.5f;
                var rearY = (h2 + h3) * 0.5f;
                var leftY = (h0 + h2) * 0.5f;
                var rightY = (h1 + h3) * 0.5f;

                SurfacePitch = -Mathf.Atan2(frontY - rearY, wheelbase) * Mathf.Rad2Deg;
                SurfaceRoll = Mathf.Atan2(rightY - leftY, trackWidth) * Mathf.Rad2Deg;
                return;
            }

            // 1–2 колеса на грунте: запасной расчёт по нормали.
            var n = GroundNormal;
            SurfacePitch = Mathf.Asin(Mathf.Clamp(Vector3.Dot(n, transform.forward), -1f, 1f)) * Mathf.Rad2Deg;
            SurfaceRoll = Mathf.Asin(Mathf.Clamp(-Vector3.Dot(n, transform.right), -1f, 1f)) * Mathf.Rad2Deg;
        }

        private void UpdateBoost(bool wanted, float dt)
        {
            // Гистерезис: запустить ускоритель можно только с запасом топлива.
            var canBoost = IsBoosting ? BoostEnergy > 0.01f : BoostEnergy > 0.15f;
            IsBoosting = wanted && canBoost;
            BoostEnergy = IsBoosting
                ? Mathf.Max(0f, BoostEnergy - boostDrain * dt)
                : Mathf.Min(1f, BoostEnergy + boostRegen * dt);
        }

        private void Update()
        {
            // Авто-возврат на колёса: лёг на бок/крышу или сел корпусом на гребень (колёса не достают).
            var beached = !IsGrounded && !IsAirborne;
            if (beached && Speed < 4f)
            {
                _flipTimer += Time.deltaTime;
                if (_flipTimer >= flipRecoverDelay) ResetUpright();
            }
            else
            {
                _flipTimer = 0f;
            }

            UpdateWheelVisuals();
        }

        private void UpdateWheelVisuals()
        {
            var t = 1f - Mathf.Exp(-25f * Time.deltaTime);
            foreach (var w in wheels)
            {
                var target = w.grounded ? Mathf.Clamp(w.length, 0f, suspensionLength) : suspensionLength;
                w.visualLength = Mathf.Lerp(w.visualLength, target, t);

                if (w.pivot != null)
                {
                    w.pivot.localPosition = w.mountPoint + Vector3.down * w.visualLength;
                    w.pivot.localRotation = Quaternion.Euler(0f, w.steerable ? SteerAngle : 0f, 0f);
                }

                if (w.spinner != null)
                {
                    w.spinner.localRotation = Quaternion.Euler(w.spinAngle, 0f, 0f);
                }
            }
        }

        private void OnCollisionStay(Collision collision) => _bodyTouching = true;

        private void OnCollisionEnter(Collision collision)
        {
            _bodyTouching = true;
            var impact = collision.relativeVelocity.magnitude;
            if (impact > 5f && collision.impulse.magnitude / mass > 2.5f)
            {
                var localDir = collision.contactCount > 0
                    ? transform.InverseTransformPoint(collision.GetContact(0).point)
                    : Vector3.forward;
                if (localDir.sqrMagnitude < 0.0001f) localDir = Vector3.forward;
                else localDir.Normalize();
                Crashed?.Invoke(impact);
                CrashedAt?.Invoke(localDir, impact);
            }
        }

        /// <summary>Поставить луноход на колёса на том же месте.</summary>
        public void ResetUpright()
        {
            var forward = Vector3.ProjectOnPlane(transform.forward, Vector3.up);
            if (forward.sqrMagnitude < 0.01f) forward = Vector3.ProjectOnPlane(-transform.up, Vector3.up);
            if (forward.sqrMagnitude < 0.01f) forward = Vector3.forward;

            var position = transform.position + Vector3.up * 2f;
            if (Physics.Raycast(transform.position + Vector3.up * 60f, Vector3.down, out var hit, 200f, groundMask,
                    QueryTriggerInteraction.Ignore))
            {
                position = hit.point + Vector3.up * 1.6f;
            }

            Teleport(position, Quaternion.LookRotation(forward.normalized, Vector3.up));
        }

        private static Quaternion Heading(Quaternion pose)
        {
            var forward = Vector3.ProjectOnPlane(pose * Vector3.forward, Vector3.up);
            if (forward.sqrMagnitude < 0.0001f) forward = Vector3.Cross(pose * Vector3.right, Vector3.up);
            return Quaternion.LookRotation(forward, Vector3.up);
        }

        public void Teleport(Vector3 position, Quaternion rotation)
        {
            rotation = Heading(rotation);
            _steerSmoothed = 0f;
            _steerVelocity = 0f;
            GroundNormal = Vector3.up;
            SurfacePitch = 0f;
            SurfaceRoll = 0f;
            transform.SetPositionAndRotation(position, rotation);
            _rb.position = position;
            _rb.rotation = rotation;
            _rb.linearVelocity = Vector3.zero;
            _rb.angularVelocity = Vector3.zero;
            _prevVelocity = Vector3.zero;
            LocalAcceleration = Vector3.zero;
            AirTime = 0f;
            _flipTimer = 0f;

            foreach (var w in wheels)
            {
                w.length = suspensionLength;
                w.grounded = false;
            }

            ResetPerformed?.Invoke();
        }

        public void RefillBoost() => BoostEnergy = 1f;

        private void OnDrawGizmosSelected()
        {
            foreach (var w in wheels)
            {
                var origin = transform.TransformPoint(w.mountPoint);
                Gizmos.color = Color.yellow;
                Gizmos.DrawLine(origin, origin - transform.up * (suspensionLength + wheelRadius));
                Gizmos.DrawWireSphere(origin - transform.up * suspensionLength, wheelRadius);
            }

            Gizmos.color = Color.red;
            Gizmos.DrawSphere(transform.TransformPoint(centerOfMass), 0.1f);
        }
    }
}
