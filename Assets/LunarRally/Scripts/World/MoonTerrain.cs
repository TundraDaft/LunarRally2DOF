using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Random = System.Random;

namespace LunarRally
{
    /// <summary>
    /// Процедурная лунная поверхность: пологие холмы, неглубокие кратеры и кольцо гор по краю.
    /// Рельеф специально «мягкий» — без трамплинов и мелкой ряби, чтобы на подвижной платформе
    /// не укачивало. Вокруг базы и ретрансляторов — ровные площадки.
    /// Меш генерируется в редакторе (2DOF → Пересобрать сцену) и сохраняется ассетом,
    /// но высоту в любой точке можно получить аналитически через <see cref="HeightAt"/>.
    /// </summary>
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider))]
    public class MoonTerrain : MonoBehaviour
    {
        private struct Crater
        {
            public Vector2 Center;
            public float Radius;
            public float Depth;
            public float Rim;
        }

        [Header("Генерация")]
        [SerializeField] private int seed = 1969;
        [SerializeField] private float size = 1850f;
        [SerializeField] private int resolution = 480;
        [Tooltip("Метров на один повтор текстуры")]
        [SerializeField] private float uvTile = 9f;

        [Header("Холмы (длинные и пологие)")]
        [SerializeField] private float hillHeight = 11f;
        [SerializeField] private float hillScale = 0.0042f;
        [Tooltip("Мелкая неровность грунта — её почти нет: именно она трясёт и укачивает")]
        [SerializeField] private float detailHeight = 0.08f;
        [SerializeField] private float detailScale = 0.05f;

        [Header("Кратеры (неглубокие, с пологими валами)")]
        [SerializeField] private int craterCount = 150;
        [SerializeField] private Vector2 craterRadius = new(8f, 50f);
        [SerializeField] private Vector2 craterDepthRatio = new(0.055f, 0.09f);
        [SerializeField] private Vector2 craterRimRatio = new(0.012f, 0.025f);
        [SerializeField] private float rimWidth = 0.45f;

        [Header("Кольцо гор по краю")]
        [SerializeField] private float edgeMountainHeight = 80f;
        [SerializeField, Range(0.5f, 0.95f)] private float playableRadius01 = 0.78f;

        [Header("Ровные площадки (база и ретрансляторы)")]
        [SerializeField] private float padRadius = 24f;
        [SerializeField] private float baseRadius = 40f;
        [Tooltip("Центры площадок в локальных координатах (x, z); база всегда в (0, 0)")]
        [SerializeField] private Vector2[] flatPads = Array.Empty<Vector2>();

        public float Size => size;
        public float PlayableRadius => size * 0.5f * playableRadius01;

        private List<Crater> _craters;
        private float[] _padHeights;
        private Vector2 _noiseOffset;

        private void Awake()
        {
            EnsureFeatures();

            var filter = GetComponent<MeshFilter>();
            if (filter.sharedMesh == null)
            {
                Apply(BuildMesh());
            }
            else
            {
                var meshCollider = GetComponent<MeshCollider>();
                if (meshCollider.sharedMesh == null) meshCollider.sharedMesh = filter.sharedMesh;
            }
        }

        /// <summary>Задать центры ровных площадок (до генерации меша).</summary>
        public void SetFlatPads(Vector2[] pads)
        {
            flatPads = pads ?? Array.Empty<Vector2>();
            _craters = null;
        }

        /// <summary>Назначить меш рендеру и коллайдеру.</summary>
        public void Apply(Mesh mesh)
        {
            GetComponent<MeshFilter>().sharedMesh = mesh;
            GetComponent<MeshCollider>().sharedMesh = mesh;
        }

        /// <summary>Построить меш поверхности.</summary>
        public Mesh BuildMesh()
        {
            _craters = null;
            EnsureFeatures();

            var n = resolution + 1;
            var step = size / resolution;
            var half = size * 0.5f;
            var vertices = new Vector3[n * n];
            var uvs = new Vector2[n * n];
            var colors = new Color32[n * n];

            for (var z = 0; z < n; z++)
            for (var x = 0; x < n; x++)
            {
                var px = -half + x * step;
                var pz = -half + z * step;
                var i = z * n + x;
                vertices[i] = new Vector3(px, HeightAt(px, pz), pz);
                uvs[i] = new Vector2(px / uvTile, pz / uvTile);
                var drift = Mathf.PerlinNoise(px * 0.012f + 13f, pz * 0.012f + 24f);
                var band = Mathf.PerlinNoise(px * 0.007f + drift * 0.85f, pz * 0.023f + 58f);
                colors[i] = Color.Lerp(new Color(0.62f, 0.65f, 0.70f),
                    new Color(0.99f, 0.95f, 0.86f), Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.2f, 0.8f, band)));
            }

            var triangles = new int[resolution * resolution * 6];
            var t = 0;
            for (var z = 0; z < resolution; z++)
            for (var x = 0; x < resolution; x++)
            {
                var i = z * n + x;
                triangles[t++] = i;
                triangles[t++] = i + n;
                triangles[t++] = i + 1;
                triangles[t++] = i + 1;
                triangles[t++] = i + n;
                triangles[t++] = i + n + 1;
            }

            var mesh = new Mesh
            {
                name = "MoonTerrain",
                indexFormat = IndexFormat.UInt32,
                vertices = vertices,
                uv = uvs,
                colors32 = colors,
                triangles = triangles
            };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            mesh.RecalculateTangents();
            return mesh;
        }

        /// <summary>Высота поверхности в локальных координатах (x, z).</summary>
        public float HeightAt(float x, float z)
        {
            EnsureFeatures();

            var p = new Vector2(x, z);
            var h = Hills(x, z);

            // Площадки: холмы плавно выравниваются к высоте центра площадки, кратеры исчезают.
            var featureMask = 1f;
            for (var i = 0; i <= flatPads.Length; i++)
            {
                var center = i == 0 ? Vector2.zero : flatPads[i - 1];
                var radius = i == 0 ? baseRadius : padRadius;
                var m = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(radius * 0.7f, radius * 1.8f, Vector2.Distance(p, center)));
                h = Mathf.Lerp(_padHeights[i], h, m);
                featureMask *= m;
            }

            if (featureMask > 0.001f)
            {
                var features = 0f;
                foreach (var c in _craters)
                {
                    var d = Vector2.Distance(p, c.Center) / c.Radius;
                    if (d > 2.4f) continue;

                    if (d < 1f)
                    {
                        var k = 1f - d * d;
                        features -= c.Depth * k * k;
                    }

                    var rim = (d - 1f) / rimWidth;
                    features += c.Rim * Mathf.Exp(-rim * rim);
                }

                h += features * featureMask;
            }

            // Кольцо гор — естественная граница арены.
            var r01 = p.magnitude / (size * 0.5f);
            var edge = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(playableRadius01, 0.98f, r01));
            if (edge > 0f)
            {
                var ridge = Mathf.PerlinNoise(x * 0.008f + _noiseOffset.x * 2f, z * 0.008f + _noiseOffset.y * 2f);
                h += edge * edgeMountainHeight * (0.55f + 0.9f * ridge);
            }

            return h;
        }

        /// <summary>Мировая высота поверхности под точкой.</summary>
        public float WorldHeight(Vector3 worldPosition)
        {
            var local = worldPosition - transform.position;
            return transform.position.y + HeightAt(local.x, local.z);
        }

        /// <summary>Точка на поверхности в мировых координатах.</summary>
        public Vector3 SurfacePoint(float worldX, float worldZ)
        {
            var p = new Vector3(worldX, 0f, worldZ);
            p.y = WorldHeight(p);
            return p;
        }

        private float Hills(float x, float z)
        {
            var h = Fbm(x * hillScale + _noiseOffset.x, z * hillScale + _noiseOffset.y) * hillHeight;
            h += (Mathf.PerlinNoise(x * detailScale + _noiseOffset.y, z * detailScale + _noiseOffset.x) - 0.5f) * detailHeight;
            return h;
        }

        private void EnsureFeatures()
        {
            if (_craters != null) return;

            flatPads ??= Array.Empty<Vector2>();
            var rng = new Random(seed);
            _noiseOffset = new Vector2((float)rng.NextDouble() * 1000f, (float)rng.NextDouble() * 1000f);

            _padHeights = new float[flatPads.Length + 1];
            _padHeights[0] = Hills(0f, 0f);
            for (var i = 0; i < flatPads.Length; i++) _padHeights[i + 1] = Hills(flatPads[i].x, flatPads[i].y);

            _craters = new List<Crater>(craterCount);
            var maxR = PlayableRadius;
            for (var i = 0; i < craterCount; i++)
            {
                var radius = Mathf.Lerp(craterRadius.x, craterRadius.y, Mathf.Pow((float)rng.NextDouble(), 2.2f));
                var center = RandomInDisc(rng, maxR + radius * 0.5f);
                _craters.Add(new Crater
                {
                    Center = center,
                    Radius = radius,
                    Depth = radius * Mathf.Lerp(craterDepthRatio.x, craterDepthRatio.y, (float)rng.NextDouble()),
                    Rim = radius * Mathf.Lerp(craterRimRatio.x, craterRimRatio.y, (float)rng.NextDouble())
                });
            }
        }

        private static Vector2 RandomInDisc(Random rng, float radius)
        {
            var a = rng.NextDouble() * Math.PI * 2.0;
            var r = Math.Sqrt(rng.NextDouble()) * radius;
            return new Vector2((float)(Math.Cos(a) * r), (float)(Math.Sin(a) * r));
        }

        private static float Fbm(float x, float z)
        {
            var sum = 0f;
            var amplitude = 0.5f;
            var frequency = 1f;
            for (var i = 0; i < 3; i++)
            {
                sum += (Mathf.PerlinNoise(x * frequency, z * frequency) - 0.5f) * amplitude * 2f;
                amplitude *= 0.45f;
                frequency *= 2.03f;
            }

            return sum;
        }

        private void OnValidate()
        {
            _craters = null;
        }
    }
}
