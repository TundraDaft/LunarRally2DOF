using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Визуальные эффекты лунохода: реголитовая пыль из-под колёс, пламя ускорителя,
    /// облако пыли при приземлении.
    /// </summary>
    public class RoverEffects : MonoBehaviour
    {
        [SerializeField] private RoverController rover;

        [Tooltip("Пыль под каждым колесом, в том же порядке, что и колёса")]
        [SerializeField] private ParticleSystem[] wheelDust;

        [SerializeField] private ParticleSystem[] thrusterFlames;
        [SerializeField] private Light[] thrusterLights;

        [Tooltip("Частиц пыли в секунду на 1 м/с скорости")]
        [SerializeField] private float dustPerSpeed = 2.2f;

        [SerializeField] private float thrusterRate = 140f;
        [SerializeField] private float thrusterLightIntensity = 4f;

        private void OnEnable()
        {
            if (rover != null) rover.Landed += OnLanded;
        }

        private void OnDisable()
        {
            if (rover != null) rover.Landed -= OnLanded;
        }

        private void Update()
        {
            if (rover == null) return;

            var wheels = rover.Wheels;
            for (var i = 0; i < wheelDust.Length && i < wheels.Count; i++)
            {
                var ps = wheelDust[i];
                if (ps == null) continue;

                var w = wheels[i];
                var emission = ps.emission;
                if (w.grounded)
                {
                    ps.transform.position = w.contactPoint + Vector3.up * 0.1f;
                    var speed = Mathf.Abs(rover.ForwardSpeed);
                    emission.rateOverTime = speed > 1.5f ? speed * dustPerSpeed : 0f;
                }
                else
                {
                    emission.rateOverTime = 0f;
                }
            }

            var boosting = rover.IsBoosting;
            foreach (var flame in thrusterFlames)
            {
                if (flame == null) continue;
                var emission = flame.emission;
                emission.rateOverTime = boosting ? thrusterRate : 0f;
            }

            var target = boosting ? thrusterLightIntensity * Random.Range(0.8f, 1.2f) : 0f;
            foreach (var l in thrusterLights)
            {
                if (l == null) continue;
                l.intensity = Mathf.Lerp(l.intensity, target, 1f - Mathf.Exp(-20f * Time.deltaTime));
                l.enabled = l.intensity > 0.02f;
            }
        }

        private void OnLanded(float impactSpeed, float airTime)
        {
            var count = Mathf.RoundToInt(Mathf.Clamp(6f + impactSpeed * 5f, 6f, 60f));
            var wheels = rover.Wheels;
            for (var i = 0; i < wheelDust.Length && i < wheels.Count; i++)
            {
                if (wheelDust[i] == null) continue;
                wheelDust[i].transform.position = wheels[i].contactPoint + Vector3.up * 0.1f;
                wheelDust[i].Emit(count);
            }
        }
    }
}
