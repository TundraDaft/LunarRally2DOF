using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Ретранслятор связи. Сломан — мигает красным; текущая цель — над ним столб света
    /// и кольцо на грунте; починен — горит зелёным, антенна вращается.
    /// </summary>
    public class RelayStation : MonoBehaviour
    {
        public enum State
        {
            Dormant,
            Target,
            Repaired
        }

        [SerializeField] private LineRenderer ring;
        [SerializeField] private Renderer beam;
        [SerializeField] private Renderer lamp;
        [SerializeField] private Light statusLight;
        [SerializeField] private Transform dish;
        [SerializeField] private int ringSegments = 64;

        private static readonly Color Broken = new(1f, 0.15f, 0.08f);
        private static readonly Color TargetColor = new(1f, 0.62f, 0.15f);
        private static readonly Color Fixed = new(0.3f, 1f, 0.45f);
        private static readonly int EmissionColor = Shader.PropertyToID("_EmissionColor");
        private static readonly int TintColor = Shader.PropertyToID("_TintColor");

        public State Current { get; private set; } = State.Dormant;

        private MaterialPropertyBlock _block;
        private float _radius = 9f;
        private float _progress;

        private void Awake()
        {
            _block = new MaterialPropertyBlock();
            if (ring != null)
            {
                ring.useWorldSpace = true;
                ring.loop = true;
                ring.positionCount = ringSegments;
            }

            Apply();
        }

        public void SetZoneRadius(float radius)
        {
            _radius = radius;
            DrawRing(1f);
        }

        public void SetState(State state)
        {
            Current = state;
            _progress = 0f;
            Apply();
        }

        /// <summary>Прогресс ремонта 0…1 — кольцо «заполняется» цветом.</summary>
        public void SetProgress(float progress) => _progress = progress;

        private void Apply()
        {
            if (ring != null) ring.enabled = Current == State.Target;
            if (beam != null) beam.enabled = Current == State.Target;
            if (statusLight != null) statusLight.color = Current == State.Repaired ? Fixed : Broken;
            DrawRing(1f);
        }

        private void Update()
        {
            var t = Time.time;

            // Лампа: сломан — редкое мигание, починен — ровный зелёный.
            var lampColor = Current == State.Repaired
                ? Fixed * 2.5f
                : Broken * Mathf.Lerp(0.22f, 1.8f, Mathf.Pow(0.5f + 0.5f * Mathf.Cos(t * 3f + transform.position.x * 0.02f), 3f));
            if (lamp != null)
            {
                lamp.GetPropertyBlock(_block);
                _block.SetColor(EmissionColor, lampColor);
                lamp.SetPropertyBlock(_block);
            }

            if (statusLight != null) statusLight.intensity = Current == State.Repaired ? 1.5f : lampColor.maxColorComponent * 0.8f;
            if (dish != null && Current == State.Repaired) dish.Rotate(0f, 25f * Time.deltaTime, 0f, Space.World);

            if (Current != State.Target) return;

            // Цель: столб и кольцо мягко «дышат», при ремонте кольцо зеленеет.
            var pulse = 0.75f + 0.25f * Mathf.Sin(t * 2.5f);
            var color = Color.Lerp(TargetColor, Fixed, _progress);
            if (beam != null)
            {
                beam.GetPropertyBlock(_block);
                _block.SetColor(TintColor, new Color(color.r * 0.5f, color.g * 0.5f, color.b * 0.5f, 0.5f) * pulse);
                beam.SetPropertyBlock(_block);
            }

            if (ring != null)
            {
                var c = new Color(color.r, color.g, color.b, Mathf.Lerp(0.55f, 1f, Mathf.Max(pulse - 0.5f, _progress)));
                ring.startColor = c;
                ring.endColor = c;
                ring.widthMultiplier = Mathf.Lerp(0.35f, 0.7f, _progress);
            }
        }

        private void DrawRing(float scale)
        {
            if (ring == null) return;
            ring.positionCount = ringSegments;
            var center = transform.position;
            for (var i = 0; i < ringSegments; i++)
            {
                var a = i / (float)ringSegments * Mathf.PI * 2f;
                ring.SetPosition(i, center + new Vector3(Mathf.Cos(a) * _radius * scale, 0.25f, Mathf.Sin(a) * _radius * scale));
            }
        }
    }
}
