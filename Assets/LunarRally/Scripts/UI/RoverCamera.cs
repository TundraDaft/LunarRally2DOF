using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Камера. Управляет носителем камеры (CameraRig): на мониторе — это сама камера,
    /// в VR — корневая точка кабины/витрины, внутри которой свободно вращается голова пилота.
    /// </summary>
    public class RoverCamera : MonoBehaviour
    {
        public enum Mode
        {
            Chase,
            Cockpit
        }

        [SerializeField] private RoverController target;
        [SerializeField] private VrSessionManager vr;
        [SerializeField] private Camera viewCamera;

        [Tooltip("Вид во время заезда. На подвижной платформе естественнее вид пилота")]
        [SerializeField] private Mode mode = Mode.Cockpit;

        [Header("Вид сзади")]
        [SerializeField] private float distance = 9f;
        [SerializeField] private float height = 3.6f;
        [SerializeField] private float lookAhead = 5f;
        [SerializeField] private float followSmooth = 0.18f;
        [SerializeField] private float rotationSharpness = 4f;

        [Header("Вид пилота (над капотом)")]
        [SerializeField] private Vector3 cockpitOffset = new(0f, 1.2f, 0.9f);
        [SerializeField] private float cockpitPitch = 5f;
        [Tooltip("Доля стабилизации горизонта по крену: 0 — камера жёстко на корпусе, 1 — горизонт всегда ровный")]
        [SerializeField, Range(0f, 1f)] private float horizonLock = 0.35f;
        [Tooltip("Сглаживание поворота камеры, с — гасит мелкое дрожание корпуса")]
        [SerializeField] private float cockpitSmoothing = 0.08f;
        [Tooltip("Что спрятать в виде пилота")]
        [SerializeField] private Renderer[] hideInCockpit = new Renderer[0];

        [Header("Витрина (меню, финиш)")]
        [SerializeField] private float orbitSpeed = 0f;
        [SerializeField] private float orbitDistance = 6.9f;
        [SerializeField] private float orbitHeight = 2.05f;

        [Header("FOV")]
        [SerializeField] private float baseFov = 62f;
        [Tooltip("Изменение угла обзора от скорости укачивает — по умолчанию выключено")]
        [SerializeField] private float speedFov = 0f;
        [SerializeField] private float boostFov = 0f;

        [Header("Тряска")]
        [SerializeField] private float maxShakeOffset = 0f;
        [SerializeField] private float maxShakeAngle = 0f;
        [Tooltip("В виде из кабины камеру не трясём: трясёт (мягко) платформа")]
        [SerializeField, Range(0f, 1f)] private float cockpitShakeFactor = 0f;

        /// <summary>Вид, который сейчас на экране.</summary>
        public Mode CurrentMode => Showcase ? Mode.Chase : mode;

        /// <summary>Вид, выбранный для заезда.</summary>
        public Mode PreferredMode => mode;

        /// <summary>Режим «витрины»: облёт машины вместо игрового вида.</summary>
        public bool Showcase
        {
            get => _showcase;
            set
            {
                if (_showcase == value) return;
                _showcase = value;
                ApplyVisibility();
                if (CurrentMode == Mode.Chase) SnapToTarget();
            }
        }

        private const string PrefKey = "LunarRally2DOF.Camera";

        private Camera _camera;
        private Vector3 _velocity;
        private Vector3 _flatForward = Vector3.forward;
        private float _trauma;
        private bool _showcase;
        private Quaternion _cockpitRotation;
        private bool _cockpitReady;
        private float _eyeHeight;

        public Camera ViewCamera => _camera;

        private bool IsVrActive => vr != null && vr.IsVrActive;

        private void Awake()
        {
            _camera = viewCamera != null ? viewCamera : GetComponentInChildren<Camera>();
            mode = (Mode)Mathf.Clamp(PlayerPrefs.GetInt(PrefKey, (int)mode), 0, 1);
            if (target != null) _flatForward = FlatForward(target.transform.forward);
            ApplyVisibility();
        }

        public void Toggle() => SetMode(mode == Mode.Chase ? Mode.Cockpit : Mode.Chase);

        public void SetMode(Mode value)
        {
            mode = value;
            PlayerPrefs.SetInt(PrefKey, (int)mode);
            ApplyVisibility();
            if (CurrentMode == Mode.Chase) SnapToTarget();
        }

        private void ApplyVisibility()
        {
            foreach (var r in hideInCockpit)
            {
                if (r != null) r.enabled = CurrentMode != Mode.Cockpit;
            }
        }

        /// <summary>Тряска камеры, 0…1.</summary>
        public void AddShake(float amount) => _trauma = Mathf.Clamp01(_trauma + amount);

        public void SnapToTarget()
        {
            if (target == null) return;
            _flatForward = Quaternion.AngleAxis(_showcase ? -136f : 0f, Vector3.up) * FlatForward(target.transform.forward);
            _velocity = Vector3.zero;
            _cockpitReady = false;
            if (CurrentMode != Mode.Chase) return;

            transform.position = ChaseAnchor();
            var lookTarget = LookPoint() - transform.position;
            var lookDir = IsVrActive ? FlatForward(lookTarget) : lookTarget;
            transform.rotation = Quaternion.LookRotation(lookDir, Vector3.up);
        }

        private void LateUpdate()
        {
            if (target == null) return;

            var dt = Time.deltaTime;
            var current = CurrentMode;
            if (current == Mode.Chase)
            {
                if (_showcase)
                {
                    // Облёт идёт и на паузе, и после финиша — по реальному времени.
                    _flatForward = Quaternion.Euler(0f, orbitSpeed * Time.unscaledDeltaTime, 0f) * _flatForward;
                }
                else
                {
                    var desiredForward = FlatForward(target.transform.forward);
                    var flatVelocity = Vector3.ProjectOnPlane(target.Body.linearVelocity, Vector3.up);
                    if (target.ForwardSpeed > 2f)
                    {
                        var driftWeight = Mathf.SmoothStep(0f, 0.4f, Mathf.InverseLerp(2f, 6f, target.ForwardSpeed));
                        desiredForward = Vector3.Slerp(desiredForward, flatVelocity.normalized, driftWeight);
                    }

                    _flatForward = Vector3.Slerp(_flatForward, desiredForward, 1f - Mathf.Exp(-rotationSharpness * dt)).normalized;
                }

                transform.position = Vector3.SmoothDamp(transform.position, ChaseAnchor(), ref _velocity, followSmooth,
                    Mathf.Infinity, Mathf.Max(dt, 0.0001f));
                var lookTarget = LookPoint() - transform.position;
                var lookDir = IsVrActive ? FlatForward(lookTarget) : lookTarget;
                transform.rotation = Quaternion.LookRotation(lookDir, Vector3.up);
            }
            else
            {
                var t = target.transform;
                var pitch = IsVrActive ? 0f : cockpitPitch;
                var body = t.rotation * Quaternion.Euler(pitch, 0f, 0f);
                var forward = body * Vector3.forward;
                var leveled = Mathf.Abs(forward.y) < 0.95f ? Quaternion.LookRotation(forward, Vector3.up) : body;
                var desired = Quaternion.Slerp(body, leveled, horizonLock);
                _cockpitRotation = _cockpitReady
                    ? Quaternion.Slerp(_cockpitRotation, desired, 1f - Mathf.Exp(-dt / Mathf.Max(0.001f, cockpitSmoothing)))
                    : desired;
                var eye = t.TransformPoint(cockpitOffset);
                _eyeHeight = _cockpitReady && Mathf.Abs(_eyeHeight - eye.y) < 1f
                    ? Mathf.Lerp(_eyeHeight, eye.y, 1f - Mathf.Exp(-dt / 0.22f))
                    : eye.y;
                eye.y = Mathf.Clamp(_eyeHeight, eye.y - 0.18f, eye.y + 0.18f);
                _cockpitReady = true;
                transform.SetPositionAndRotation(eye, _cockpitRotation);
            }

            // Тряска: в VR камеру не трясём (трясёт платформа 2DOF).
            if (_trauma > 0.001f)
            {
                if (IsVrActive)
                {
                    _trauma = 0f;
                }
                else
                {
                    var s = _trauma * _trauma * (current == Mode.Cockpit ? cockpitShakeFactor : 1f);
                    var time = Time.time * 25f;
                    var offset = new Vector3(Mathf.PerlinNoise(time, 0f) - 0.5f, Mathf.PerlinNoise(0f, time) - 0.5f, 0f) * (2f * maxShakeOffset * s);
                    transform.position += transform.rotation * offset;
                    transform.rotation *= Quaternion.Euler(0f, 0f, (Mathf.PerlinNoise(time, time) - 0.5f) * 2f * maxShakeAngle * s);
                    _trauma = Mathf.Max(0f, _trauma - dt * 1.4f);
                }
            }

            if (!IsVrActive && _camera != null)
            {
                var fov = baseFov + speedFov * target.Speed01 + (target.IsBoosting ? boostFov : 0f);
                _camera.fieldOfView = Mathf.Lerp(_camera.fieldOfView, fov, 1f - Mathf.Exp(-4f * dt));
            }
        }

        private Vector3 ChaseAnchor()
        {
            var back = _showcase ? orbitDistance : distance;
            var up = _showcase ? (IsVrActive ? Mathf.Min(orbitHeight, 1.65f) : orbitHeight) : height;
            var anchor = target.transform.position - _flatForward * back + Vector3.up * up;

            // Не даём камере уйти под грунт.
            if (Physics.Raycast(anchor + Vector3.up * 30f, Vector3.down, out var hit, 60f, ~(1 << 2), QueryTriggerInteraction.Ignore))
            {
                anchor.y = Mathf.Max(anchor.y, hit.point.y + 1.2f);
            }

            return anchor;
        }

        private Vector3 LookPoint() =>
            _showcase
                ? target.transform.position + Vector3.up * 0.65f - Vector3.Cross(Vector3.up, _flatForward) * 1.2f
                : target.transform.position + Vector3.up * 1.2f + _flatForward * lookAhead;

        private static Vector3 FlatForward(Vector3 forward)
        {
            var f = Vector3.ProjectOnPlane(forward, Vector3.up);
            return f.sqrMagnitude > 0.001f ? f.normalized : Vector3.forward;
        }
    }
}
