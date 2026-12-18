using System;
using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Баллон с кислородом. Обычные лежат на грунте, золотые висят над трамплинами —
    /// до них можно только допрыгнуть.
    /// </summary>
    [RequireComponent(typeof(SphereCollider))]
    public class OxygenCanister : MonoBehaviour
    {
        [SerializeField] private bool golden;
        [SerializeField] private float oxygenBonus = 8f;
        [SerializeField] private int score = 100;

        [Header("Анимация")]
        [SerializeField] private Transform visual;
        [SerializeField] private float bobAmplitude = 0.35f;
        [SerializeField] private float spinSpeed = 80f;

        public bool Golden => golden;
        public float OxygenBonus => oxygenBonus;
        public int Score => score;

        public event Action<OxygenCanister> Collected;

        public CanisterSpawner Owner { get; set; }

        private float _phase;
        private bool _taken;

        private void Awake()
        {
            GetComponent<SphereCollider>().isTrigger = true;
            _phase = UnityEngine.Random.value * 10f;
        }

        private void Update()
        {
            if (visual == null) return;
            _phase += Time.deltaTime;
            visual.localPosition = Vector3.up * (Mathf.Sin(_phase * 2.2f) * bobAmplitude);
            visual.Rotate(0f, spinSpeed * Time.deltaTime, 0f, Space.Self);
        }

        private void OnTriggerEnter(Collider other)
        {
            if (_taken) return;
            var body = other.attachedRigidbody;
            if (body == null || body.GetComponent<RoverController>() == null) return;

            // Вне игры (меню, пауза, финиш) баллон не «съедается» впустую.
            if (Owner != null && !Owner.PickupsEnabled) return;

            _taken = true;
            Collected?.Invoke(this);
        }

        // Stay, а не только Enter: если ровер въехал в баллон на паузе, подбор сработает после неё.
        private void OnTriggerStay(Collider other) => OnTriggerEnter(other);
    }
}
