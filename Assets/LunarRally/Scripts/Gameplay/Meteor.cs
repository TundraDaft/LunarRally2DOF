using System;
using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Падающий метеорит: летит по прямой к точке удара, над которой мигает кольцо-предупреждение.
    /// </summary>
    public class Meteor : MonoBehaviour
    {
        [SerializeField] private LineRenderer warningRing;
        [SerializeField] private Transform body;
        [SerializeField] private int ringSegments = 48;

        private Vector3 _start;
        private Vector3 _target;
        private float _duration;
        private float _time;
        private float _radius;
        private Action<Meteor, Vector3> _onImpact;

        public void Launch(Vector3 start, Vector3 target, float duration, float warningRadius, Action<Meteor, Vector3> onImpact)
        {
            _start = start;
            _target = target;
            _duration = duration;
            _radius = warningRadius;
            _onImpact = onImpact;
            _time = 0f;

            if (body != null) body.position = start;

            if (warningRing != null)
            {
                warningRing.loop = true;
                warningRing.useWorldSpace = true;
                warningRing.positionCount = ringSegments;
                UpdateRing(0f);
            }
        }

        private void Update()
        {
            _time += Time.deltaTime;
            var k = Mathf.Clamp01(_time / _duration);

            if (body != null)
            {
                body.position = Vector3.Lerp(_start, _target, k * k);
                body.Rotate(120f * Time.deltaTime, 70f * Time.deltaTime, 0f, Space.Self);
            }

            UpdateRing(k);

            if (k >= 1f)
            {
                _onImpact?.Invoke(this, _target);
                Destroy(gameObject);
            }
        }

        private void UpdateRing(float k)
        {
            if (warningRing == null) return;

            // Кольцо сжимается и мигает всё чаще по мере приближения метеорита.
            var radius = _radius * Mathf.Lerp(1.4f, 1f, k);
            var blink = 0.5f + 0.5f * Mathf.Sin(_time * Mathf.Lerp(6f, 30f, k));
            var color = new Color(1f, 0.25f, 0.1f, Mathf.Lerp(0.35f, 1f, blink));
            warningRing.startColor = color;
            warningRing.endColor = color;
            warningRing.widthMultiplier = Mathf.Lerp(0.25f, 0.6f, k);

            for (var i = 0; i < ringSegments; i++)
            {
                var a = i / (float)ringSegments * Mathf.PI * 2f;
                var p = _target + new Vector3(Mathf.Cos(a) * radius, 0.3f, Mathf.Sin(a) * radius);
                warningRing.SetPosition(i, p);
            }
        }
    }
}
