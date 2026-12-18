using System;
using UnityEngine;
using Random = UnityEngine.Random;

namespace LunarRally
{
    /// <summary>
    /// Периодический метеоритный дождь вокруг игрока. Взрывы слегка толкают машину (без кувырков),
    /// платформу и руль. Прямое попадание стоит кислорода.
    /// </summary>
    public class MeteorShower : MonoBehaviour
    {
        [SerializeField] private MoonTerrain terrain;
        [SerializeField] private RoverController rover;
        [SerializeField] private Meteor meteorPrefab;
        [SerializeField] private GameObject explosionPrefab;

        [Header("Расписание")]
        [SerializeField] private float firstShowerDelay = 20f;
        [SerializeField] private Vector2 showerInterval = new(55f, 85f);
        [SerializeField] private float showerDuration = 8f;
        [SerializeField] private Vector2 meteorInterval = new(0.9f, 1.6f);

        [Header("Метеориты")]
        [SerializeField] private float fallTime = 2.4f;
        [SerializeField] private float spawnHeight = 140f;
        [SerializeField] private float targetSpread = 30f;
        [SerializeField] private float leadTime = 1.6f;
        [SerializeField] private float blastRadius = 14f;
        [SerializeField] private float blastVelocity = 2.5f;
        [SerializeField] private float directHitRadius = 5f;

        /// <summary>Удар: (точка, сила для игрока 0…1, прямое попадание).</summary>
        public event Action<Vector3, float, bool> Impact;

        public event Action ShowerStarted;

        public bool IsShowerActive => _showerTimeLeft > 0f;
        public float TimeToNextShower => _nextShower;

        public bool Running { get; set; }

        private float _nextShower;
        private float _showerTimeLeft;
        private float _nextMeteor;

        public void ResetSchedule()
        {
            _nextShower = firstShowerDelay;
            _showerTimeLeft = 0f;

            for (var i = transform.childCount - 1; i >= 0; i--)
            {
                Destroy(transform.GetChild(i).gameObject);
            }
        }

        private void Update()
        {
            if (!Running) return;

            if (_showerTimeLeft > 0f)
            {
                _showerTimeLeft -= Time.deltaTime;
                _nextMeteor -= Time.deltaTime;
                if (_nextMeteor <= 0f)
                {
                    SpawnMeteor();
                    _nextMeteor = Random.Range(meteorInterval.x, meteorInterval.y);
                }

                if (_showerTimeLeft <= 0f)
                {
                    _nextShower = Random.Range(showerInterval.x, showerInterval.y);
                }

                return;
            }

            _nextShower -= Time.deltaTime;
            if (_nextShower <= 0f) StartShower();
        }

        public void StartShower()
        {
            _showerTimeLeft = showerDuration;
            _nextMeteor = 0.8f;
            ShowerStarted?.Invoke();
        }

        private void SpawnMeteor()
        {
            var body = rover.Body;
            var predicted = rover.transform.position + body.linearVelocity * leadTime;
            var offset = Random.insideUnitCircle * targetSpread;
            var target = terrain.SurfacePoint(predicted.x + offset.x, predicted.z + offset.y);

            var skew = Random.insideUnitCircle.normalized * spawnHeight * 0.6f;
            var start = target + new Vector3(skew.x, spawnHeight, skew.y);

            var meteor = Instantiate(meteorPrefab, transform);
            meteor.Launch(start, target, fallTime, blastRadius * 0.45f, OnMeteorImpact);
        }

        private void OnMeteorImpact(Meteor meteor, Vector3 point)
        {
            if (explosionPrefab != null)
            {
                var fx = Instantiate(explosionPrefab, point, Quaternion.identity);
                Destroy(fx, 4f);
            }

            var toRover = rover.transform.position - point;
            var distance = toRover.magnitude;
            var strength = Mathf.Clamp01(1f - distance / blastRadius);
            var direct = distance < directHitRadius;

            if (strength > 0f)
            {
                var push = (toRover.normalized + Vector3.up * 0.2f).normalized;
                rover.Body.AddForce(push * (blastVelocity * strength), ForceMode.VelocityChange);
            }

            // Отдалённые взрывы тоже чувствуются, но слабее.
            var felt = Mathf.Max(strength, Mathf.Clamp01(1f - distance / (blastRadius * 3f)) * 0.35f);
            Impact?.Invoke(point, felt, direct);
        }
    }
}
