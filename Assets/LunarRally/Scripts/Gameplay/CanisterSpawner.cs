using System;
using System.Collections.Generic;
using UnityEngine;
using Random = UnityEngine.Random;

namespace LunarRally
{
    /// <summary>
    /// Держит на карте несколько баллонов с кислородом — вдоль пути к текущей цели миссии,
    /// с небольшим отклонением в сторону: подобрать их — осознанный выбор, а не охота по всей карте.
    /// Отставшие далеко баллоны переносятся вперёд.
    /// </summary>
    public class CanisterSpawner : MonoBehaviour
    {
        [SerializeField] private MoonTerrain terrain;
        [SerializeField] private Transform player;
        [SerializeField] private MissionDirector mission;
        [SerializeField] private OxygenCanister normalPrefab;
        [SerializeField] private GameObject pickupEffectPrefab;

        [SerializeField] private int activeCount = 5;
        [SerializeField] private float minAhead = 70f;
        [SerializeField] private float maxAhead = 420f;
        [Tooltip("Насколько баллон может лежать в стороне от прямой к цели, м")]
        [SerializeField] private float lateralSpread = 45f;
        [SerializeField] private float relocateDistance = 480f;
        [SerializeField] private float hoverHeight = 1.4f;

        public event Action<OxygenCanister> CanisterCollected;

        public IReadOnlyList<OxygenCanister> Active => _active;

        /// <summary>Можно ли подбирать баллоны (только во время игры).</summary>
        public bool PickupsEnabled { get; set; }

        private readonly List<OxygenCanister> _active = new();
        private float _nextRelocate;

        public void ResetAll()
        {
            Clear();
            for (var i = 0; i < activeCount; i++) Spawn();
        }

        public void Clear()
        {
            foreach (var c in _active)
            {
                if (c != null) Destroy(c.gameObject);
            }

            _active.Clear();
        }

        public OxygenCanister Nearest(Vector3 position)
        {
            OxygenCanister best = null;
            var bestDistance = float.MaxValue;
            foreach (var c in _active)
            {
                if (c == null) continue;
                var d = (c.transform.position - position).sqrMagnitude;
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = c;
                }
            }

            return best;
        }

        private void Update()
        {
            if (!PickupsEnabled || Time.time < _nextRelocate) return;
            _nextRelocate = Time.time + 2f;

            // Баллоны, оставшиеся далеко позади, переносим на новый отрезок пути.
            for (var i = _active.Count - 1; i >= 0; i--)
            {
                var c = _active[i];
                if (c != null && Vector3.Distance(c.transform.position, player.position) < relocateDistance) continue;
                if (c != null) Destroy(c.gameObject);
                _active.RemoveAt(i);
                Spawn();
            }
        }

        private void Spawn()
        {
            var canister = Instantiate(normalPrefab, PickPosition(), Quaternion.identity, transform);
            canister.Owner = this;
            canister.Collected += HandleCollected;
            _active.Add(canister);
        }

        private Vector3 PickPosition()
        {
            var origin = player != null ? player.position : Vector3.zero;
            var from = new Vector2(origin.x, origin.z);
            var limit = terrain.PlayableRadius * 0.95f;

            var direction = Random.insideUnitCircle.normalized;
            var ahead = maxAhead;
            if (mission != null)
            {
                var target = mission.TargetPosition;
                var toTarget = new Vector2(target.x, target.z) - from;
                if (toTarget.sqrMagnitude > 1f)
                {
                    direction = toTarget.normalized;
                    // Не дальше цели: за ретранслятором баллон бесполезен.
                    ahead = Mathf.Clamp(toTarget.magnitude + 40f, minAhead + 20f, maxAhead);
                }
            }

            var side = new Vector2(-direction.y, direction.x);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var p = from + direction * Random.Range(minAhead, ahead) + side * Random.Range(-lateralSpread, lateralSpread);
                if (p.magnitude > limit || TooCloseToOthers(p)) continue;
                return terrain.SurfacePoint(p.x, p.y) + Vector3.up * hoverHeight;
            }

            var fallback = Random.insideUnitCircle * limit;
            return terrain.SurfacePoint(fallback.x, fallback.y) + Vector3.up * hoverHeight;
        }

        private bool TooCloseToOthers(Vector2 p)
        {
            foreach (var c in _active)
            {
                if (c == null) continue;
                var q = new Vector2(c.transform.position.x, c.transform.position.z);
                if ((q - p).sqrMagnitude < 50f * 50f) return true;
            }

            return false;
        }

        private void HandleCollected(OxygenCanister canister)
        {
            _active.Remove(canister);
            CanisterCollected?.Invoke(canister);

            if (pickupEffectPrefab != null)
            {
                var fx = Instantiate(pickupEffectPrefab, canister.transform.position, Quaternion.identity);
                Destroy(fx, 3f);
            }

            Destroy(canister.gameObject);
            Spawn();
        }
    }
}
