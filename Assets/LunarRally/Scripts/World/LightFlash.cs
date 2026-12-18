using UnityEngine;

namespace LunarRally
{
    /// <summary>Вспышка света, плавно гаснущая (взрывы, подбор баллона).</summary>
    [RequireComponent(typeof(Light))]
    public class LightFlash : MonoBehaviour
    {
        [SerializeField] private float duration = 0.6f;

        private Light _light;
        private float _startIntensity;
        private float _time;

        private void Awake()
        {
            _light = GetComponent<Light>();
            _startIntensity = _light.intensity;
        }

        private void Update()
        {
            _time += Time.deltaTime;
            var k = 1f - Mathf.Clamp01(_time / duration);
            _light.intensity = _startIntensity * k * k;
            if (k <= 0f) _light.enabled = false;
        }
    }
}
