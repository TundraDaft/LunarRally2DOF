using UnityEngine;
using UnityEngine.Rendering;

namespace LunarRally
{
    /// <summary>
    /// Чёрное небо: звёзды (точечный меш) и Земля над горизонтом. Держится вокруг камеры,
    /// поэтому всегда «бесконечно далеко».
    /// </summary>
    public class SpaceSky : MonoBehaviour
    {
        [SerializeField] private Transform followCamera;
        [SerializeField] private Material starMaterial;
        [SerializeField] private int starCount = 2600;
        [SerializeField] private float radius = 1400f;
        [SerializeField] private int seed = 42;

        [Header("Земля")]
        [SerializeField] private Transform earth;
        [SerializeField] private Vector3 earthDirection = new(0.35f, 0.32f, 0.88f);
        [SerializeField] private float earthDistance = 1200f;
        [SerializeField] private float earthSpin = 0.6f;

        private void Awake()
        {
            BuildStars();
        }

        private void BuildStars()
        {
            var rng = new System.Random(seed);
            var vertices = new Vector3[starCount];
            var colors = new Color[starCount];
            var indices = new int[starCount];

            for (var i = 0; i < starCount; i++)
            {
                Vector3 dir;
                do
                {
                    dir = new Vector3((float)rng.NextDouble() * 2f - 1f, (float)rng.NextDouble() * 2f - 1f, (float)rng.NextDouble() * 2f - 1f);
                } while (dir.sqrMagnitude > 1f || dir.sqrMagnitude < 0.01f);

                dir.Normalize();
                if (dir.y < -0.15f) dir.y = -dir.y; // почти все звёзды — над горизонтом

                vertices[i] = dir * radius;
                var brightness = Mathf.Pow((float)rng.NextDouble(), 3f) * 0.85f + 0.15f;
                var tint = (float)rng.NextDouble();
                colors[i] = new Color(
                    brightness * Mathf.Lerp(0.8f, 1f, tint),
                    brightness * 0.95f,
                    brightness * Mathf.Lerp(1f, 0.8f, tint), 1f);
                indices[i] = i;
            }

            var mesh = new Mesh { name = "Stars", vertices = vertices, colors = colors };
            mesh.SetIndices(indices, MeshTopology.Points, 0);
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * radius * 2.2f);

            var go = new GameObject("Stars");
            go.transform.SetParent(transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = starMaterial;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }

        private void LateUpdate()
        {
            if (followCamera == null) return;
            transform.position = followCamera.position;

            if (earth != null)
            {
                earth.position = followCamera.position + earthDirection.normalized * earthDistance;
                earth.Rotate(0f, earthSpin * Time.deltaTime, 0f, Space.World);
            }
        }
    }
}
