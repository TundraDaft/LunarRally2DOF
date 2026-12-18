using System;
using System.IO;
using System.Linq;
using LogitechG29.Sample.Input;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem.XR;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace LunarRally.EditorTools
{
    /// <summary>
    /// Собирает всю демо-сцену из кода: текстуры, материалы, префабы, рельеф, луноход, свет, системы.
    /// Меню: 2DOF → Пересобрать демо-сцену. Из командной строки:
    /// Unity -batchmode -projectPath . -executeMethod LunarRally.EditorTools.SceneBuilder.BuildFromCommandLine -quit
    /// </summary>
    public static class SceneBuilder
    {
        public const string Root = "Assets/LunarRally";
        public const string ScenePath = Root + "/Scenes/LunarRally.unity";
        private const string TexDir = Root + "/Textures";
        private const string MatDir = Root + "/Materials";
        private const string PrefabDir = Root + "/Prefabs";
        private const string GeneratedDir = Root + "/Generated";
        private const string ReaderAsset = "Assets/Plugins/LogitechG29/Sample/Input/InputControllerReader.asset";
        private const int IgnoreRaycastLayer = 2;

        private class Textures
        {
            public Texture2D Regolith, RegolithNormal, Earth, SoftDot, Panel, BeamGradient, VehiclePaint;
        }

        private class Materials
        {
            public Material Regolith, Frame, Dark, Gold, Panel, VehiclePaint, ThrusterGlow;
            public Material Canister, CanisterBand, BeamCyan, BeamRelay, RelayLamp, BaseShell, BasePad, BaseLight;
            public Material MeteorRock, MeteorTrail, WarningRing, Dust, Flame, Fire, Sparkle, Smoke, Earth, Stars;
        }

        private class Prefabs
        {
            public OxygenCanister Canister;
            public Meteor Meteor;
            public GameObject Explosion, PickupFx;
        }

        [MenuItem("2DOF/Пересобрать демо-сцену", priority = 1)]
        private static void BuildMenu()
        {
            if (!EditorUtility.DisplayDialog("Лунное ралли 2DOF",
                    "Пересобрать сцену, материалы и префабы? Ручные изменения в сцене LunarRally будут потеряны.",
                    "Пересобрать", "Отмена")) return;

            Build();
        }

        [MenuItem("2DOF/Собрать Windows-билд", priority = 20)]
        private static void BuildPlayerMenu() => BuildPlayer("Builds/Windows/LunarRally2DOF.exe");

        public static void BuildFromCommandLine()
        {
            try
            {
                Build();
                var preview = GetArg("-previewOut");
                if (!string.IsNullOrEmpty(preview)) RenderPreview(preview);

                var player = GetArg("-buildPlayer");
                if (!string.IsNullOrEmpty(player) && !BuildPlayer(player))
                {
                    EditorApplication.Exit(2);
                    return;
                }

                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorApplication.Exit(1);
            }
        }

        public static bool BuildPlayer(string path)
        {
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = path,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.None
            });

            Debug.Log($"[SceneBuilder] Build {report.summary.result}: {path}, {report.summary.totalSize / (1024 * 1024)} MB");
            if (report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded && !Application.isBatchMode)
            {
                EditorUtility.RevealInFinder(path);
            }

            return report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded;
        }

        public static void Build()
        {
            EnsureFolders();
            ConfigureProject();

            // Сцену создаём до ассетов: NewScene выгружает «неиспользуемые» только что созданные префабы.
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var tex = CreateTextures();
            var mat = CreateMaterials(tex);
            var prefabs = CreatePrefabs(mat);

            // --- Свет и окружение ---
            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.transform.rotation = Quaternion.Euler(22f, -94f, 0f);
            sun.color = new Color(1f, 0.96f, 0.90f);
            sun.intensity = 1.24f;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.82f;

            var earthshine = new GameObject("Earthshine").AddComponent<Light>();
            earthshine.type = LightType.Directional;
            earthshine.transform.rotation = Quaternion.Euler(35f, 48f, 0f);
            earthshine.color = new Color(0.4f, 0.5f, 0.8f);
            earthshine.intensity = 0.32f;
            earthshine.shadows = LightShadows.None;

            RenderSettings.skybox = null;
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.16f, 0.18f, 0.21f);
            RenderSettings.fog = false;
            RenderSettings.sun = sun;

            // --- Луна ---
            var moon = new GameObject("Moon");
            moon.isStatic = true;
            moon.AddComponent<MeshFilter>();
            var moonRenderer = moon.AddComponent<MeshRenderer>();
            moonRenderer.sharedMaterial = mat.Regolith;
            var moonCollider = moon.AddComponent<MeshCollider>();
            moonCollider.sharedMaterial = PhysicsMat("Regolith", 0.5f, 0.05f);
            var terrain = moon.AddComponent<MoonTerrain>();
            var sites = RelaySites();
            terrain.SetFlatPads(sites);
            var mesh = terrain.BuildMesh();
            SaveAsset(mesh, GeneratedDir + "/MoonTerrain.asset");
            terrain.Apply(mesh);

            // --- База «Заря» и ретрансляторы ---
            BuildOutcrops(terrain);
            var basePad = BuildBase(mat, terrain);
            var relays = new RelayStation[sites.Length];
            for (var i = 0; i < sites.Length; i++)
            {
                relays[i] = BuildRelay(i, terrain.SurfacePoint(sites[i].x, sites[i].y), mat);
            }

            var spawnHeight = terrain.HeightAt(0f, 0f);
            var spawn = new GameObject("SpawnPoint").transform;
            var firstDirection = new Vector3(sites[0].x, 0f, sites[0].y).normalized;
            spawn.SetPositionAndRotation(new Vector3(0f, spawnHeight + SuspensionRest + WheelRadius + 0.3f, 0f),
                Quaternion.LookRotation(firstDirection, Vector3.up));

            // --- Системы ---
            var systems = new GameObject("Game");
            var gameInput = systems.AddComponent<GameInput>();
            Set(gameInput, "wheelReader", AssetDatabase.LoadAssetAtPath<InputControllerReader>(ReaderAsset));

            // --- Луноход ---
            var rover = BuildRover(mat, gameInput, spawn, out var cockpitHidden, out var cockpitOffset);

            // --- Камера и VR Rig ---
            var rigGo = new GameObject("CameraRig");
            var recenterGo = new GameObject("VrRecenterOffset");
            recenterGo.transform.SetParent(rigGo.transform, false);
            var cameraGo = new GameObject("Main Camera") { tag = "MainCamera" };
            cameraGo.transform.SetParent(recenterGo.transform, false);
            var camera = cameraGo.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.nearClipPlane = 0.08f;
            camera.farClipPlane = 3000f;
            camera.fieldOfView = 62f;
            cameraGo.AddComponent<AudioListener>();
            var poseDriver = cameraGo.AddComponent<TrackedPoseDriver>();
            poseDriver.enabled = false;

            var roverCamera = rigGo.AddComponent<RoverCamera>();
            Set(roverCamera, "target", rover);
            Set(roverCamera, "viewCamera", camera);
            SetArray(roverCamera, "hideInCockpit", cockpitHidden);
            var cameraSo = new SerializedObject(roverCamera);
            Prop(cameraSo, "cockpitOffset").vector3Value = cockpitOffset;
            Prop(cameraSo, "cockpitPitch").floatValue = 8f;
            Prop(cameraSo, "distance").floatValue = 10f;
            Prop(cameraSo, "height").floatValue = 3.8f;
            cameraSo.ApplyModifiedPropertiesWithoutUndo();
            var rt = rover.transform;
            rigGo.transform.position = rt.position - rt.forward * 10f + Vector3.up * 3.8f;
            rigGo.transform.LookAt(rt.position + Vector3.up * 1.2f + rt.forward * 5f);

            // --- Небо ---
            var sky = new GameObject("SpaceSky").AddComponent<SpaceSky>();
            var earth = Prim(PrimitiveType.Sphere, "Earth", null, Vector3.zero, Vector3.one * 150f, mat.Earth);
            earth.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;
            earth.transform.rotation = Quaternion.Euler(-23f, 0f, 0f);
            earth.transform.position = cameraGo.transform.position + new Vector3(0.35f, 0.32f, 0.88f).normalized * 1200f;
            Set(sky, "followCamera", cameraGo.transform);
            Set(sky, "starMaterial", mat.Stars);
            Set(sky, "earth", earth.transform);

            // --- Миссия ---
            var mission = systems.AddComponent<MissionDirector>();
            Set(mission, "rover", rover);
            Set(mission, "basePad", basePad);
            SetArray(mission, "relays", relays);

            // --- Баллоны и метеориты ---
            var canisters = new GameObject("Canisters").AddComponent<CanisterSpawner>();
            Set(canisters, "terrain", terrain);
            Set(canisters, "player", rover.transform);
            Set(canisters, "mission", mission);
            Set(canisters, "normalPrefab", prefabs.Canister);
            Set(canisters, "pickupEffectPrefab", prefabs.PickupFx);

            var meteors = new GameObject("Meteors").AddComponent<MeteorShower>();
            Set(meteors, "terrain", terrain);
            Set(meteors, "rover", rover);
            Set(meteors, "meteorPrefab", prefabs.Meteor);
            Set(meteors, "explosionPrefab", prefabs.Explosion);

            // --- Платформа, руль, игра, HUD ---
            var cueing = systems.AddComponent<MotionCueing>();
            Set(cueing, "rover", rover);

            var bridge = systems.AddComponent<MotionPlatformBridge>();
            Set(bridge, "cueing", cueing);
            Set(bridge, "rover", rover);

            var ffb = systems.AddComponent<WheelForceFeedback>();
            Set(ffb, "rover", rover);

            var vest = systems.AddComponent<HapticVestController>();
            var vrSession = systems.AddComponent<VrSessionManager>();

            var game = systems.AddComponent<GameManager>();
            Set(game, "input", gameInput);
            Set(game, "rover", rover);
            Set(game, "terrain", terrain);
            Set(game, "mission", mission);
            Set(game, "canisters", canisters);
            Set(game, "meteors", meteors);
            Set(game, "cueing", cueing);
            Set(game, "roverCamera", roverCamera);
            Set(game, "roverAudio", rover.GetComponent<RoverAudio>());
            Set(game, "forceFeedback", ffb);
            Set(game, "hapticVest", vest);
            Set(game, "vrSession", vrSession);
            Set(game, "spawnPoint", spawn);

            Set(vrSession, "recenterOffset", recenterGo.transform);
            Set(vrSession, "mainCamera", camera);
            Set(vrSession, "poseDriver", poseDriver);
            Set(vrSession, "input", gameInput);
            Set(vrSession, "game", game);
            Set(roverCamera, "vr", vrSession);

            Set(vest, "rover", rover);
            Set(vest, "game", game);
            Set(vest, "mission", mission);
            Set(vest, "canisters", canisters);
            Set(vest, "meteors", meteors);
            Set(vest, "cueing", cueing);

            var autopilot = systems.AddComponent<AutoPilot>();
            Set(autopilot, "game", game);
            Set(autopilot, "input", gameInput);
            Set(autopilot, "rover", rover);

            var tuner = systems.AddComponent<PlatformTuner>();
            Set(tuner, "cueing", cueing);
            Set(tuner, "bridge", bridge);
            Set(tuner, "vest", vest);
            Set(tuner, "game", game);

            var hud = systems.AddComponent<GameHud>();
            Set(hud, "tuner", tuner);
            Set(hud, "game", game);
            Set(hud, "mission", mission);
            Set(hud, "cueing", cueing);
            Set(hud, "platform", bridge);
            Set(hud, "forceFeedback", ffb);
            Set(hud, "vest", vest);
            Set(hud, "vr", vrSession);
            Set(hud, "viewCamera", camera);

            var vrHud = rigGo.AddComponent<VrHud>();
            Set(vrHud, "game", game);
            Set(vrHud, "mission", mission);
            Set(vrHud, "cueing", cueing);
            Set(vrHud, "vr", vrSession);
            Set(vrHud, "viewCamera", camera);

            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
            AssetDatabase.SaveAssets();
            Debug.Log($"[SceneBuilder] Сцена собрана: {ScenePath}; маршрут {mission.RouteLength:0} м, ретрансляторов {relays.Length}");
        }

        // =====================================================================  Маршрут миссии

        /// <summary>
        /// Ретрансляторы: (расстояние от базы, м; азимут, °). Плечи по 1.2–1.3 км, весь маршрут ≈ 10.2 км —
        /// при бодрой езде (≈ 55–70 км/ч) это 10–15 минут. Каждое плечо идёт через новую местность.
        /// </summary>
        private static readonly Vector2[] RelayPolar =
        {
            new(620f, 0f),   new(655f, 155f), new(645f, 315f), new(665f, 110f),
            new(635f, 270f), new(660f, 65f),  new(645f, 225f), new(660f, 25f)
        };

        private static Vector2[] RelaySites()
        {
            var sites = new Vector2[RelayPolar.Length];
            for (var i = 0; i < sites.Length; i++)
            {
                var a = RelayPolar[i].y * Mathf.Deg2Rad;
                sites[i] = new Vector2(Mathf.Sin(a), Mathf.Cos(a)) * RelayPolar[i].x;
            }

            return sites;
        }

        // Низкие осыпи по краям маршрута. Внутри каждой группы крупный скол
        // и мелкая крошка тянутся вдоль одного геологического разлома.
        private static void BuildOutcrops(MoonTerrain terrain)
        {
            var source = AssetDatabase.LoadAssetAtPath<GameObject>(Root + "/Models/Survey/Basalt.fbx");
            var stones = source.GetComponentsInChildren<MeshFilter>()
                .OrderBy(filter => filter.name, StringComparer.Ordinal).Select(filter => filter.sharedMesh).ToArray();
            var basalt = Standard("Basalt", new Color(0.32f, 0.33f, 0.34f), 0f, 0.06f);
            var field = new GameObject("Basalt outcrops").transform;
            var rng = new Random(713);
            float Sample(float low, float high) => Mathf.Lerp(low, high, (float)rng.NextDouble());

            void Scatter(Vector2 center, float bearing, float span)
            {
                var along = Quaternion.Euler(0f, bearing, 0f) * Vector3.forward;
                var across = Vector3.Cross(Vector3.up, along);
                for (var i = 0; i < 10; i++)
                {
                    var offset = along * Sample(-span, span) + across * Sample(-3f, 3f);
                    var point = terrain.SurfacePoint(center.x + offset.x, center.y + offset.z);
                    var width = i < 2 ? Sample(2.5f, 5.4f) : Sample(0.45f, 1.9f);
                    var mesh = stones[rng.Next(stones.Length)];
                    var stone = new GameObject(mesh.name);
                    stone.transform.SetParent(field, false);
                    var size = mesh.bounds.size;
                    var scale = new Vector3(width / size.x, width * Sample(0.32f, 0.54f) / size.y,
                        width * Sample(0.70f, 1.35f) / size.z);
                    stone.transform.localScale = scale;
                    stone.transform.SetPositionAndRotation(point - Vector3.up * (mesh.bounds.center.y * scale.y),
                        Quaternion.Euler(0f, bearing + Sample(-27f, 27f), 0f));
                    stone.AddComponent<MeshFilter>().sharedMesh = mesh;
                    stone.AddComponent<MeshRenderer>().sharedMaterial = basalt;
                    stone.AddComponent<MeshCollider>().sharedMesh = mesh;
                    GameObjectUtility.SetStaticEditorFlags(stone, StaticEditorFlags.BatchingStatic);
                }
            }

            Scatter(new Vector2(-22f, 82f), 57f, 11f);
            Scatter(new Vector2(35f, 155f), -16f, 21f);
            Scatter(new Vector2(-31f, 381f), 64f, 17f);
            Scatter(new Vector2(259f, 228f), 78f, 25f);
            Scatter(new Vector2(346f, -222f), 45f, 28f);
            Scatter(new Vector2(-100f, -388f), 21f, 15f);
            Scatter(new Vector2(-322f, 40f), -33f, 21f);
            Scatter(new Vector2(240f, -325f), 64f, 20f);
            Scatter(new Vector2(-374f, 238f), 7f, 24f);
        }

        private static Transform BuildBase(Materials m, MoonTerrain terrain)
        {
            var center = terrain.SurfacePoint(0f, 0f);
            var root = new GameObject("Base_Zarya").transform;
            root.position = center;

            // Посадочная площадка с огнями — сюда нужно вернуться.
            var pad = Prim(PrimitiveType.Cylinder, "Pad", root, new Vector3(0f, 0.02f, 0f), new Vector3(26f, 0.03f, 26f), m.BasePad);
            pad.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;
            for (var i = 0; i < 12; i++)
            {
                var a = i / 12f * Mathf.PI * 2f;
                Prim(PrimitiveType.Cube, "PadLight", root, new Vector3(Mathf.Cos(a) * 13f, 0.12f, Mathf.Sin(a) * 13f), new Vector3(0.35f, 0.2f, 0.35f), m.BaseLight);
            }

            // Жилые модули, переход и антенна — в стороне от направления на первый ретранслятор.
            Solid(Prim(PrimitiveType.Sphere, "Dome", root, new Vector3(-26f, -0.5f, 6f), new Vector3(18f, 11f, 18f), m.BaseShell));
            Solid(Prim(PrimitiveType.Sphere, "DomeSmall", root, new Vector3(-27f, -0.5f, -14f), new Vector3(11f, 7f, 11f), m.BaseShell));
            Solid(Prim(PrimitiveType.Cylinder, "Corridor", root, new Vector3(-26.5f, 1.2f, -4f), new Vector3(2.6f, 6f, 2.6f), m.Frame, new Vector3(90f, 0f, 0f)));
            for (var i = 0; i < 5; i++)
            {
                Prim(PrimitiveType.Cylinder, "Corridor joint", root, new Vector3(-26.5f, 1.2f, -9f + i * 2.25f),
                    new Vector3(2.72f, 0.12f, 2.72f), m.Dark, new Vector3(90f, 0f, 0f));
            }
            Prim(PrimitiveType.Cylinder, "DomeBand", root, new Vector3(-26f, 0.3f, 6f), new Vector3(18.4f, 0.3f, 18.4f), m.Gold);
            Solid(Prim(PrimitiveType.Cylinder, "Tower", root, new Vector3(18f, 7f, -14f), new Vector3(0.5f, 7f, 0.5f), m.Frame));
            Prim(PrimitiveType.Sphere, "TowerDish", root, new Vector3(18f, 14.5f, -14f), new Vector3(3.2f, 0.4f, 3.2f), m.Frame, new Vector3(-40f, 30f, 0f));
            Prim(PrimitiveType.Sphere, "TowerLamp", root, new Vector3(18f, 13.6f, -13.6f), Vector3.one * 0.5f, m.BaseLight);
            Prim(PrimitiveType.Cube, "SolarField", root, new Vector3(20f, 1.2f, 12f), new Vector3(8f, 0.08f, 5f), m.Panel, new Vector3(-20f, 0f, 0f));
            Prim(PrimitiveType.Cube, "SolarField2", root, new Vector3(20f, 1.2f, 19f), new Vector3(8f, 0.08f, 5f), m.Panel, new Vector3(-20f, 0f, 0f));

            var light = new GameObject("BaseLight").AddComponent<Light>();
            light.transform.SetParent(root, false);
            light.transform.localPosition = new Vector3(0f, 10f, 0f);
            light.type = LightType.Point;
            light.color = new Color(0.75f, 0.9f, 1f);
            light.range = 45f;
            light.intensity = 1.5f;
            light.shadows = LightShadows.None;

            return root;
        }

        private static RelayStation BuildRelay(int index, Vector3 position, Materials m)
        {
            var root = new GameObject($"Relay_{index + 1}");
            root.transform.position = position;

            Prim(PrimitiveType.Cube, "Foundation", root.transform, new Vector3(0f, 0.25f, 0f), new Vector3(2.4f, 0.5f, 2.4f), m.Dark);
            Prim(PrimitiveType.Cylinder, "Mast", root.transform, new Vector3(0f, 3.5f, 0f), new Vector3(0.3f, 3.2f, 0.3f), m.Frame);
            Prim(PrimitiveType.Cube, "PanelL", root.transform, new Vector3(-1.9f, 1.3f, 0f), new Vector3(2.2f, 0.05f, 1.4f), m.Panel, new Vector3(0f, 0f, 25f));
            Prim(PrimitiveType.Cube, "PanelR", root.transform, new Vector3(1.9f, 1.3f, 0f), new Vector3(2.2f, 0.05f, 1.4f), m.Panel, new Vector3(0f, 0f, -25f));

            var dish = new GameObject("DishPivot").transform;
            dish.SetParent(root.transform, false);
            dish.localPosition = new Vector3(0f, 6.8f, 0f);
            Prim(PrimitiveType.Sphere, "Dish", dish, new Vector3(0f, 0.3f, 0.4f), new Vector3(2.4f, 0.25f, 2.4f), m.Frame, new Vector3(-50f, 0f, 0f));
            Prim(PrimitiveType.Cylinder, "Feed", dish, new Vector3(0f, 0.75f, 0.95f), new Vector3(0.06f, 0.5f, 0.06f), m.Dark, new Vector3(-50f, 0f, 0f));

            var lamp = Prim(PrimitiveType.Sphere, "Lamp", root.transform, new Vector3(0f, 5.6f, 0.3f), Vector3.one * 0.5f, m.RelayLamp);

            var statusLight = new GameObject("StatusLight").AddComponent<Light>();
            statusLight.transform.SetParent(root.transform, false);
            statusLight.transform.localPosition = new Vector3(0f, 5.6f, 0.9f);
            statusLight.type = LightType.Point;
            statusLight.range = 16f;
            statusLight.intensity = 1f;
            statusLight.shadows = LightShadows.None;

            var beam = Prim(PrimitiveType.Cylinder, "Beam", root.transform, new Vector3(0f, 60f, 0f), new Vector3(1.4f, 60f, 1.4f), m.BeamRelay);
            var beamRenderer = beam.GetComponent<MeshRenderer>();
            beamRenderer.shadowCastingMode = ShadowCastingMode.Off;
            beamRenderer.receiveShadows = false;

            var ringGo = new GameObject("Ring");
            ringGo.transform.SetParent(root.transform, false);
            var ring = ringGo.AddComponent<LineRenderer>();
            ring.sharedMaterial = m.WarningRing;
            ring.useWorldSpace = true;
            ring.loop = true;
            ring.widthMultiplier = 0.4f;
            ring.shadowCastingMode = ShadowCastingMode.Off;
            ring.receiveShadows = false;

            // Мачта твёрдая: на ремонт подъезжают медленно, а насквозь проезжать некрасиво.
            var solid = root.AddComponent<BoxCollider>();
            solid.center = new Vector3(0f, 3.4f, 0f);
            solid.size = new Vector3(1.6f, 6.8f, 1.6f);

            var relay = root.AddComponent<RelayStation>();
            Set(relay, "ring", ring);
            Set(relay, "beam", beamRenderer);
            Set(relay, "lamp", lamp.GetComponent<MeshRenderer>());
            Set(relay, "statusLight", statusLight);
            Set(relay, "dish", dish);
            return relay;
        }

        /// <summary>Вернуть примитиву коллайдер по его мешу (Prim их убирает).</summary>
        private static void Solid(GameObject go)
        {
            go.AddComponent<MeshCollider>().sharedMesh = go.GetComponent<MeshFilter>().sharedMesh;
        }

        // =====================================================================  Луноход

        /// <summary>Внедорожник из Kenney Car Kit (CC0): отдельные колёса садятся на лучевую подвеску.</summary>
        private const string VehicleModel = Root + "/Models/Survey/SurveyRover.fbx";

        private const float WheelRadius = 0.5f;

        /// <summary>Длина подвески в покое (под весом ровера) — колёса модели ставятся сюда.</summary>
        private const float SuspensionRest = 0.39f;

        private static readonly string[] WheelNodes = { "wheel-front-left", "wheel-front-right", "wheel-back-left", "wheel-back-right" };
        private static readonly string[] WheelLabels = { "FL", "FR", "RL", "RR" };

        private static RoverController BuildRover(Materials m, GameInput input, Transform spawn,
            out Renderer[] cockpitHidden, out Vector3 cockpitOffset)
        {
            var root = new GameObject("Rover");
            root.transform.SetPositionAndRotation(spawn.position, Quaternion.identity);

            var rb = root.AddComponent<Rigidbody>();
            rb.mass = 800f;

            // --- Модель: масштаб по радиусу колеса, база колёс по центру корпуса ---
            var source = AssetDatabase.LoadAssetAtPath<GameObject>(VehicleModel);
            if (source == null) throw new Exception("Нет модели машины: " + VehicleModel);

            var model = Object.Instantiate(source);
            model.name = "Model";
            var wheelNodes = new Transform[4];
            var wheelCenters = new Vector3[4];
            for (var i = 0; i < 4; i++)
            {
                wheelNodes[i] = model.transform.Find(WheelNodes[i]) ?? throw new Exception($"В модели нет узла {WheelNodes[i]}");
                wheelCenters[i] = wheelNodes[i].localPosition + wheelNodes[i].GetComponent<MeshFilter>().sharedMesh.bounds.center;
            }

            var wheelMesh = wheelNodes[0].GetComponent<MeshFilter>().sharedMesh;
            var scale = WheelRadius / (wheelMesh.bounds.size.y * 0.5f);
            var axleHeight = (wheelCenters[0].y + wheelCenters[1].y + wheelCenters[2].y + wheelCenters[3].y) * 0.25f * scale;
            var baseCenter = (wheelCenters[0].z + wheelCenters[2].z) * 0.5f * scale;

            model.transform.SetParent(root.transform, false);
            model.transform.localScale = Vector3.one * scale;
            model.transform.localPosition = new Vector3(0f, -(axleHeight + SuspensionRest), -baseCenter);

            foreach (var r in model.GetComponentsInChildren<MeshRenderer>(true))
            {
                var materials = r.sharedMaterials;
                for (var i = 0; i < materials.Length; i++) materials[i] = m.VehiclePaint;
                r.sharedMaterials = materials;
            }

            // Габариты корпуса в координатах ровера.
            var bodyRenderer = model.transform.Find("body").GetComponent<Renderer>();
            var bb = bodyRenderer.bounds;
            var bodyMin = bb.min - root.transform.position;
            var bodyMax = bb.max - root.transform.position;
            var bodyCenter = (bodyMin + bodyMax) * 0.5f;
            var bodySize = bodyMax - bodyMin;

            // --- Коллайдер: корпус без нижней части, чтобы не цеплять грунт на кочках ---
            var hull = PhysicsMat("RoverHull", 0.25f, 0.1f);
            var collider = root.AddComponent<BoxCollider>();
            var bottom = Mathf.Max(bodyMin.y, -SuspensionRest + 0.1f);
            collider.center = new Vector3(0f, (bottom + bodyMax.y) * 0.5f, bodyCenter.z);
            collider.size = new Vector3(bodySize.x * 0.92f, bodyMax.y - bottom, bodySize.z * 0.95f);
            collider.sharedMaterial = hull;

            // --- Колёса модели → узлы подвески ---
            var mounts = new Vector3[4];
            var pivots = new Transform[4];
            var spinners = new Transform[4];
            var dust = new ParticleSystem[4];
            for (var i = 0; i < 4; i++)
            {
                mounts[i] = new Vector3(wheelCenters[i].x * scale, 0f, wheelCenters[i].z * scale - baseCenter);

                var pivot = new GameObject("Wheel_" + WheelLabels[i]).transform;
                pivot.SetParent(root.transform, false);
                pivot.localPosition = mounts[i] + Vector3.down * SuspensionRest;
                var spinner = new GameObject("Spinner").transform;
                spinner.SetParent(pivot, false);

                var wheel = wheelNodes[i];
                var meshCenter = wheel.GetComponent<MeshFilter>().sharedMesh.bounds.center;
                wheel.SetParent(spinner, false);
                wheel.localRotation = Quaternion.identity;
                wheel.localScale = Vector3.one * scale;
                wheel.localPosition = -meshCenter * scale;

                pivots[i] = pivot;
                spinners[i] = spinner;

                var d = new GameObject("Dust_" + WheelLabels[i]).AddComponent<ParticleSystem>();
                d.transform.SetParent(root.transform, false);
                d.transform.localPosition = mounts[i] + Vector3.down * (SuspensionRest + WheelRadius);
                ConfigureDust(d, m.Dust);
                dust[i] = d;
            }

            // --- «Лунный обвес»: солнечная панель на крыше и антенна ---
            var extras = new GameObject("LunarKit").transform;
            extras.SetParent(root.transform, false);
            Prim(PrimitiveType.Cube, "RoofRack", extras, new Vector3(0f, bodyMax.y + 0.04f, bodyCenter.z - bodySize.z * 0.12f),
                new Vector3(bodySize.x * 0.78f, 0.05f, bodySize.z * 0.38f), m.Dark);
            Prim(PrimitiveType.Cube, "SolarPanel", extras, new Vector3(0f, bodyMax.y + 0.09f, bodyCenter.z - bodySize.z * 0.12f),
                new Vector3(bodySize.x * 0.74f, 0.03f, bodySize.z * 0.34f), m.Panel);
            var mastBase = new Vector3(bodySize.x * 0.3f, bodyMax.y, bodyCenter.z + bodySize.z * 0.14f);
            Prim(PrimitiveType.Cylinder, "Mast", extras, mastBase + Vector3.up * 0.35f, new Vector3(0.04f, 0.35f, 0.04f), m.Frame);
            Prim(PrimitiveType.Sphere, "Dish", extras, mastBase + Vector3.up * 0.75f, new Vector3(0.6f, 0.08f, 0.6f), m.Frame, new Vector3(-35f, 0f, 0f));

            // --- Фары ---
            var lightHeight = bottom + (bodyMax.y - bottom) * 0.3f;
            foreach (var side in new[] { -1f, 1f })
            {
                var spot = new GameObject("HeadlightBeam").AddComponent<Light>();
                spot.transform.SetParent(root.transform, false);
                spot.transform.localPosition = new Vector3(side * bodySize.x * 0.3f, lightHeight, bodyMax.z + 0.05f);
                spot.transform.localRotation = Quaternion.Euler(8f, 0f, 0f);
                spot.type = LightType.Spot;
                spot.range = 45f;
                spot.spotAngle = 68f;
                spot.intensity = 1.1f;
                spot.color = new Color(1f, 0.96f, 0.88f);
                spot.shadows = LightShadows.None;
            }

            // --- Ракетные дюзы по бокам запаски ---
            var flames = new ParticleSystem[2];
            var thrusterLights = new Light[2];
            var nozzleY = bottom + (bodyMax.y - bottom) * 0.25f;
            for (var i = 0; i < 2; i++)
            {
                var x = (i == 0 ? -1f : 1f) * bodySize.x * 0.32f;
                var z = bodyMin.z;
                Prim(PrimitiveType.Cylinder, "Thruster", extras, new Vector3(x, nozzleY, z - 0.1f), new Vector3(0.32f, 0.16f, 0.32f), m.Dark, new Vector3(90f, 0f, 0f));
                Prim(PrimitiveType.Cylinder, "ThrusterGlow", extras, new Vector3(x, nozzleY, z - 0.27f), new Vector3(0.24f, 0.01f, 0.24f), m.ThrusterGlow, new Vector3(90f, 0f, 0f));

                var flame = new GameObject("Flame").AddComponent<ParticleSystem>();
                flame.transform.SetParent(root.transform, false);
                flame.transform.localPosition = new Vector3(x, nozzleY, z - 0.32f);
                flame.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                ConfigureFlame(flame, m.Flame);
                flames[i] = flame;

                var light = new GameObject("ThrusterLight").AddComponent<Light>();
                light.transform.SetParent(root.transform, false);
                light.transform.localPosition = new Vector3(x, nozzleY + 0.1f, z - 0.7f);
                light.type = LightType.Point;
                light.color = new Color(1f, 0.55f, 0.2f);
                light.range = 9f;
                light.intensity = 0f;
                light.shadows = LightShadows.None;
                light.enabled = false;
                thrusterLights[i] = light;
            }

            // Вид пилота: у low-poly модели нет салона, поэтому камера стоит над капотом у лобового
            // стекла. Высоту капота и передний край крыши берём из вершин корпуса.
            var bodyTransform = bodyRenderer.transform;
            var hoodY = float.MinValue;
            var roofFrontZ = float.MinValue;
            var hoodCenterY = float.MinValue;
            foreach (var v in bodyTransform.GetComponent<MeshFilter>().sharedMesh.vertices)
            {
                var p = bodyTransform.TransformPoint(v) - root.transform.position;
                if (p.z > bodyMax.z - bodySize.z * 0.2f) hoodY = Mathf.Max(hoodY, p.y);
                if (p.z > bodyMax.z - bodySize.z * 0.2f && Mathf.Abs(p.x) < bodySize.x * 0.2f) hoodCenterY = Mathf.Max(hoodCenterY, p.y);
                if (p.y > bodyMax.y - bodySize.y * 0.06f) roofFrontZ = Mathf.Max(roofFrontZ, p.z);
            }

            cockpitOffset = new Vector3(0f, hoodCenterY + 0.7f, Mathf.Lerp(roofFrontZ, bodyMax.z, 0.25f));
            cockpitHidden = new Renderer[0];
            Debug.Log($"[SceneBuilder] Машина: масштаб {scale:0.00}, корпус {bodySize}, колея {mounts[1].x - mounts[0].x:0.00} м, " +
                      $"база {mounts[0].z - mounts[2].z:0.00} м, крылья y={hoodY:0.00}, капот y={hoodCenterY:0.00}, перед z={bodyMax.z:0.00}, крыша до z={roofFrontZ:0.00}, камера пилота {cockpitOffset}");

            // --- Компоненты ---
            var controller = root.AddComponent<RoverController>();
            var so = new SerializedObject(controller);
            Prop(so, "input").objectReferenceValue = input;
            Prop(so, "wheelRadius").floatValue = WheelRadius;
            var wheels = Prop(so, "wheels");
            wheels.arraySize = 4;
            for (var i = 0; i < 4; i++)
            {
                var e = wheels.GetArrayElementAtIndex(i);
                e.FindPropertyRelative("mountPoint").vector3Value = mounts[i];
                e.FindPropertyRelative("pivot").objectReferenceValue = pivots[i];
                e.FindPropertyRelative("spinner").objectReferenceValue = spinners[i];
                e.FindPropertyRelative("steerable").boolValue = i < 2;
            }

            so.ApplyModifiedPropertiesWithoutUndo();

            var effects = root.AddComponent<RoverEffects>();
            Set(effects, "rover", controller);
            SetArray(effects, "wheelDust", dust);
            SetArray(effects, "thrusterFlames", flames);
            SetArray(effects, "thrusterLights", thrusterLights);

            var engineSource = root.AddComponent<AudioSource>();
            engineSource.playOnAwake = true;
            engineSource.loop = true;
            var sfx = new GameObject("SFX").AddComponent<AudioSource>();
            sfx.transform.SetParent(root.transform, false);
            sfx.playOnAwake = false;
            sfx.spatialBlend = 0f;
            var audio = root.AddComponent<RoverAudio>();
            Set(audio, "rover", controller);
            Set(audio, "sfxSource", sfx);

            root.transform.rotation = spawn.rotation;
            SetLayerRecursively(root, IgnoreRaycastLayer);
            return controller;
        }

        // =====================================================================  Префабы

        private static Prefabs CreatePrefabs(Materials m)
        {
            var p = new Prefabs
            {
                Canister = CreateCanister("OxygenCanister", m.Canister, m.CanisterBand, m.BeamCyan, new Color(0.3f, 0.9f, 1f), false, 30f, 0, 1.15f)
            };

            // Золотые баллоны над трамплинами из прошлой версии больше не нужны.
            AssetDatabase.DeleteAsset($"{PrefabDir}/OxygenCanisterGold.prefab");

            // Метеорит.
            {
                var root = new GameObject("Meteor");
                var body = Prim(PrimitiveType.Sphere, "Body", root.transform, Vector3.zero, Vector3.one * 2.4f, m.MeteorRock);
                body.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;
                var trail = body.AddComponent<TrailRenderer>();
                trail.time = 0.7f;
                trail.minVertexDistance = 0.5f;
                trail.widthMultiplier = 2.4f;
                trail.widthCurve = AnimationCurve.Linear(0f, 1f, 1f, 0f);
                trail.colorGradient = Gradient(new Color(1f, 0.85f, 0.5f, 1f), new Color(1f, 0.35f, 0.1f, 0f));
                trail.sharedMaterial = m.MeteorTrail;
                trail.shadowCastingMode = ShadowCastingMode.Off;

                var glow = new GameObject("Glow").AddComponent<Light>();
                glow.transform.SetParent(body.transform, false);
                glow.type = LightType.Point;
                glow.color = new Color(1f, 0.5f, 0.15f);
                glow.range = 30f;
                glow.intensity = 3f;

                var fire = new GameObject("Fire").AddComponent<ParticleSystem>();
                fire.transform.SetParent(body.transform, false);
                ConfigureMeteorFire(fire, m.Fire);

                var ringGo = new GameObject("WarningRing");
                ringGo.transform.SetParent(root.transform, false);
                var ring = ringGo.AddComponent<LineRenderer>();
                ring.sharedMaterial = m.WarningRing;
                ring.useWorldSpace = true;
                ring.loop = true;
                ring.positionCount = 48;
                ring.widthMultiplier = 0.4f;
                ring.shadowCastingMode = ShadowCastingMode.Off;
                ring.receiveShadows = false;

                var meteor = root.AddComponent<Meteor>();
                Set(meteor, "warningRing", ring);
                Set(meteor, "body", body.transform);
                p.Meteor = SavePrefab(root, "Meteor").GetComponent<Meteor>();
            }

            // Взрыв.
            {
                var root = new GameObject("Explosion");
                var fire = root.AddComponent<ParticleSystem>();
                ConfigureBurst(fire, m.Fire, 90, new Vector2(8f, 26f), new Vector2(0.5f, 1.3f), new Vector2(1f, 3f),
                    Gradient(new Color(1f, 0.9f, 0.6f, 1f), new Color(1f, 0.25f, 0.05f, 0f)), 0.25f);

                var smoke = new GameObject("Dust").AddComponent<ParticleSystem>();
                smoke.transform.SetParent(root.transform, false);
                ConfigureBurst(smoke, m.Smoke, 45, new Vector2(3f, 11f), new Vector2(2f, 4f), new Vector2(3f, 7f),
                    Gradient(new Color(0.55f, 0.53f, 0.5f, 0.75f), new Color(0.5f, 0.48f, 0.45f, 0f)), 0.05f);

                var light = new GameObject("Flash").AddComponent<Light>();
                light.transform.SetParent(root.transform, false);
                light.transform.localPosition = Vector3.up * 3f;
                light.type = LightType.Point;
                light.color = new Color(1f, 0.6f, 0.25f);
                light.range = 35f;
                light.intensity = 3f;
                light.gameObject.AddComponent<LightFlash>();
                p.Explosion = SavePrefab(root, "Explosion");
            }

            // Эффект подбора баллона.
            {
                var root = new GameObject("PickupFx");
                var sparks = root.AddComponent<ParticleSystem>();
                ConfigureBurst(sparks, m.Sparkle, 70, new Vector2(4f, 12f), new Vector2(0.5f, 1.1f), new Vector2(0.3f, 0.9f),
                    Gradient(new Color(0.7f, 1f, 1f, 1f), new Color(0.2f, 0.8f, 1f, 0f)), -0.1f);
                var light = new GameObject("Flash").AddComponent<Light>();
                light.transform.SetParent(root.transform, false);
                light.type = LightType.Point;
                light.color = new Color(0.4f, 0.95f, 1f);
                light.range = 18f;
                light.intensity = 3f;
                light.gameObject.AddComponent<LightFlash>();
                p.PickupFx = SavePrefab(root, "PickupFx");
            }

            // Ссылки на компоненты, полученные сразу после SaveAsPrefabAsset, могут «протухнуть»
            // после следующих сохранений — берём их заново с диска.
            p.Canister = LoadPrefab<OxygenCanister>("OxygenCanister");
            p.Meteor = LoadPrefab<Meteor>("Meteor");
            p.Explosion = LoadPrefab<Transform>("Explosion").gameObject;
            p.PickupFx = LoadPrefab<Transform>("PickupFx").gameObject;
            return p;
        }

        private static T LoadPrefab<T>(string name) where T : Component
        {
            AssetDatabase.SaveAssets();
            var go = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/{name}.prefab");
            var component = go != null ? go.GetComponent<T>() : null;
            return component != null ? component : throw new Exception($"Префаб {name} не содержит {typeof(T).Name}");
        }

        private static OxygenCanister CreateCanister(string name, Material body, Material band, Material beam, Color lightColor,
            bool golden, float oxygen, int score, float scale)
        {
            var root = new GameObject(name);
            var trigger = root.AddComponent<SphereCollider>();
            trigger.isTrigger = true;
            trigger.radius = 3.2f;

            var visual = new GameObject("Visual").transform;
            visual.SetParent(root.transform, false);
            visual.localScale = Vector3.one * scale;
            Prim(PrimitiveType.Cylinder, "Tank", visual, Vector3.zero, new Vector3(0.7f, 0.75f, 0.7f), body);
            Prim(PrimitiveType.Sphere, "CapTop", visual, new Vector3(0f, 0.75f, 0f), new Vector3(0.7f, 0.5f, 0.7f), body);
            Prim(PrimitiveType.Sphere, "CapBottom", visual, new Vector3(0f, -0.75f, 0f), new Vector3(0.7f, 0.5f, 0.7f), body);
            Prim(PrimitiveType.Cylinder, "Valve", visual, new Vector3(0f, 1.1f, 0f), new Vector3(0.18f, 0.12f, 0.18f), band);
            Prim(PrimitiveType.Cylinder, "BandTop", visual, new Vector3(0f, 0.4f, 0f), new Vector3(0.76f, 0.05f, 0.76f), band);
            Prim(PrimitiveType.Cylinder, "BandBottom", visual, new Vector3(0f, -0.4f, 0f), new Vector3(0.76f, 0.05f, 0.76f), band);

            var beamGo = Prim(PrimitiveType.Cylinder, "Beam", root.transform, new Vector3(0f, 40f, 0f), new Vector3(0.5f, 40f, 0.5f), beam);
            var beamRenderer = beamGo.GetComponent<MeshRenderer>();
            beamRenderer.shadowCastingMode = ShadowCastingMode.Off;
            beamRenderer.receiveShadows = false;

            var light = new GameObject("Glow").AddComponent<Light>();
            light.transform.SetParent(root.transform, false);
            light.transform.localPosition = Vector3.up * 1.5f;
            light.type = LightType.Point;
            light.color = lightColor;
            light.range = 11f;
            light.intensity = 2.5f;
            light.shadows = LightShadows.None;

            var canister = root.AddComponent<OxygenCanister>();
            var so = new SerializedObject(canister);
            Prop(so, "golden").boolValue = golden;
            Prop(so, "oxygenBonus").floatValue = oxygen;
            Prop(so, "score").intValue = score;
            Prop(so, "visual").objectReferenceValue = visual;
            so.ApplyModifiedPropertiesWithoutUndo();

            return SavePrefab(root, name).GetComponent<OxygenCanister>();
        }

        // =====================================================================  Частицы

        private static void ConfigureDust(ParticleSystem ps, Material material)
        {
            var main = ps.main;
            main.loop = true;
            main.duration = 1f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(1.6f, 3f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.5f, 2.5f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.7f, 2f);
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            main.startColor = new Color(0.58f, 0.56f, 0.53f, 0.5f);
            main.gravityModifier = 0.06f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 350;

            var emission = ps.emission;
            emission.rateOverTime = 0f;

            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Hemisphere;
            shape.radius = 0.35f;

            var size = ps.sizeOverLifetime;
            size.enabled = true;
            size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.6f, 1f, 1.8f));

            var color = ps.colorOverLifetime;
            color.enabled = true;
            color.color = Gradient(new Color(1f, 1f, 1f, 1f), new Color(1f, 1f, 1f, 0f));

            SetRenderer(ps, material);
        }

        private static void ConfigureFlame(ParticleSystem ps, Material material)
        {
            var main = ps.main;
            main.loop = true;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.12f, 0.28f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(9f, 14f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.35f, 0.7f);
            main.startColor = new Color(1f, 0.75f, 0.45f, 1f);
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 200;

            var emission = ps.emission;
            emission.rateOverTime = 0f;

            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = 7f;
            shape.radius = 0.08f;

            var size = ps.sizeOverLifetime;
            size.enabled = true;
            size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 1f, 1f, 0.2f));

            var color = ps.colorOverLifetime;
            color.enabled = true;
            color.color = Gradient(new Color(0.7f, 0.85f, 1f, 1f), new Color(1f, 0.4f, 0.1f, 0f));

            SetRenderer(ps, material);
        }

        private static void ConfigureMeteorFire(ParticleSystem ps, Material material)
        {
            var main = ps.main;
            main.loop = true;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.3f, 0.6f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.5f, 2f);
            main.startSize = new ParticleSystem.MinMaxCurve(1.5f, 3f);
            main.startColor = new Color(1f, 0.6f, 0.25f, 0.8f);
            main.simulationSpace = ParticleSystemSimulationSpace.World;

            var emission = ps.emission;
            emission.rateOverTime = 40f;

            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 1f;

            var color = ps.colorOverLifetime;
            color.enabled = true;
            color.color = Gradient(new Color(1f, 0.9f, 0.6f, 1f), new Color(1f, 0.2f, 0.05f, 0f));

            SetRenderer(ps, material);
        }

        private static void ConfigureBurst(ParticleSystem ps, Material material, short count, Vector2 speed, Vector2 life,
            Vector2 size, Gradient gradient, float gravity)
        {
            var main = ps.main;
            main.loop = false;
            main.duration = 1f;
            main.playOnAwake = true;
            main.startLifetime = new ParticleSystem.MinMaxCurve(life.x, life.y);
            main.startSpeed = new ParticleSystem.MinMaxCurve(speed.x, speed.y);
            main.startSize = new ParticleSystem.MinMaxCurve(size.x, size.y);
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            main.gravityModifier = gravity;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 300;

            var emission = ps.emission;
            emission.rateOverTime = 0f;
            emission.SetBursts(new[] { new ParticleSystem.Burst(0f, count) });

            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Hemisphere;
            shape.radius = 1f;

            var color = ps.colorOverLifetime;
            color.enabled = true;
            color.color = gradient;

            var sizeOverLifetime = ps.sizeOverLifetime;
            sizeOverLifetime.enabled = true;
            sizeOverLifetime.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.7f, 1f, 1.4f));

            SetRenderer(ps, material);
        }

        private static void SetRenderer(ParticleSystem ps, Material material)
        {
            var r = ps.GetComponent<ParticleSystemRenderer>();
            r.sharedMaterial = material;
            r.renderMode = ParticleSystemRenderMode.Billboard;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
        }

        // =====================================================================  Материалы

        private static Materials CreateMaterials(Textures t)
        {
            var additive = FindShader("Legacy Shaders/Particles/Additive", "Particles/Standard Unlit", "Sprites/Default");
            var alpha = FindShader("Legacy Shaders/Particles/Alpha Blended", "Particles/Standard Unlit", "Sprites/Default");
            var sprite = FindShader("Sprites/Default", "Unlit/Color");

            return new Materials
            {
                Regolith = Mat("Regolith", FindShader("LunarRally/Regolith"), m =>
                {
                    m.SetTexture("_MainTex", t.Regolith);
                    m.SetTexture("_BumpMap", t.RegolithNormal);
                }),
                Frame = Standard("RoverFrame", new Color(0.78f, 0.8f, 0.82f), 0.35f, 0.55f),
                Dark = Standard("RoverDark", new Color(0.12f, 0.12f, 0.14f), 0.3f, 0.35f),
                Gold = Standard("GoldFoil", new Color(1f, 0.72f, 0.28f), 0.55f, 0.65f),
                Panel = Standard("SolarPanel", new Color(0.55f, 0.65f, 1f), 0.3f, 0.85f, null, t.Panel),
                VehiclePaint = Standard("VehicleLunar", Color.white, 0.08f, 0.32f, null, t.VehiclePaint),
                ThrusterGlow = Standard("ThrusterGlow", new Color(1f, 0.5f, 0.2f), 0f, 0.5f, new Color(2.5f, 0.8f, 0.2f)),

                Canister = Standard("Canister", new Color(0.8f, 0.95f, 1f), 0.3f, 0.7f, new Color(0.2f, 1.1f, 1.4f)),
                CanisterBand = Standard("CanisterBand", new Color(0.9f, 0.92f, 0.95f), 0.5f, 0.6f),
                BeamCyan = Particle("BeamCyan", additive, new Color(0.15f, 0.65f, 0.75f, 0.5f), t.BeamGradient),
                BeamRelay = Particle("BeamRelay", additive, new Color(0.5f, 0.31f, 0.08f, 0.5f), t.BeamGradient),
                RelayLamp = Standard("RelayLamp", new Color(0.3f, 0.3f, 0.3f), 0f, 0.6f, new Color(2f, 0.2f, 0.1f)),
                BaseShell = Standard("BaseShell", Color.white, 0.08f, 0.28f, null,
                    AssetDatabase.LoadAssetAtPath<Texture2D>(TexDir + "/HabitatShell.png")),
                BasePad = Standard("BasePad", new Color(0.66f, 0.68f, 0.69f), 0f, 0.14f, null,
                    AssetDatabase.LoadAssetAtPath<Texture2D>(TexDir + "/LandingDeck.png")),
                BaseLight = Standard("BaseLight", Color.white, 0f, 0.8f, new Color(0.5f, 1.6f, 2f)),

                MeteorRock = Standard("MeteorRock", new Color(0.3f, 0.24f, 0.2f), 0f, 0.2f, new Color(1.8f, 0.55f, 0.12f)),
                MeteorTrail = Particle("MeteorTrail", additive, new Color(0.5f, 0.5f, 0.5f, 0.5f), t.SoftDot),
                WarningRing = Particle("WarningRing", sprite, Color.white, null),
                Dust = Particle("Dust", alpha, new Color(0.5f, 0.5f, 0.5f, 0.5f), t.SoftDot),
                Flame = Particle("Flame", additive, new Color(0.5f, 0.5f, 0.5f, 0.5f), t.SoftDot),
                Fire = Particle("Fire", additive, new Color(0.5f, 0.5f, 0.5f, 0.5f), t.SoftDot),
                Sparkle = Particle("Sparkle", additive, new Color(0.5f, 0.5f, 0.5f, 0.5f), t.SoftDot),
                Smoke = Particle("Smoke", alpha, new Color(0.5f, 0.5f, 0.5f, 0.5f), t.SoftDot),
                Earth = Standard("Earth", Color.white, 0f, 0.35f, new Color(0.03f, 0.05f, 0.09f), t.Earth),
                Stars = Particle("Stars", sprite, Color.white, null)
            };
        }

        private static Material Standard(string name, Color color, float metallic, float smoothness,
            Color? emission = null, Texture albedo = null, Texture normal = null)
        {
            return Mat(name, FindShader("Standard"), m =>
            {
                m.SetColor("_Color", color);
                m.SetFloat("_Metallic", metallic);
                m.SetFloat("_Glossiness", smoothness);
                m.SetTexture("_MainTex", albedo);

                if (normal != null)
                {
                    m.SetTexture("_BumpMap", normal);
                    m.SetFloat("_BumpScale", 1f);
                    m.EnableKeyword("_NORMALMAP");
                }

                if (emission.HasValue)
                {
                    m.SetColor("_EmissionColor", emission.Value);
                    m.EnableKeyword("_EMISSION");
                    m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
                }
                else
                {
                    m.SetColor("_EmissionColor", Color.black);
                    m.DisableKeyword("_EMISSION");
                }
            });
        }

        private static Material Particle(string name, Shader shader, Color tint, Texture texture)
        {
            return Mat(name, shader, m =>
            {
                if (m.HasProperty("_TintColor")) m.SetColor("_TintColor", tint);
                if (m.HasProperty("_Color")) m.SetColor("_Color", shader.name.StartsWith("Legacy") ? tint : Color.white);
                if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", texture);
            });
        }

        private static Material Mat(string name, Shader shader, Action<Material> setup)
        {
            var path = $"{MatDir}/{name}.mat";
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m == null)
            {
                m = new Material(shader) { name = name };
                AssetDatabase.CreateAsset(m, path);
            }
            else
            {
                m.shader = shader;
            }

            setup(m);
            EditorUtility.SetDirty(m);
            return m;
        }

        private static Shader FindShader(params string[] names)
        {
            foreach (var n in names)
            {
                var s = Shader.Find(n);
                if (s != null) return s;
            }

            throw new Exception("Не найден ни один шейдер из: " + string.Join(", ", names));
        }

        private static PhysicsMaterial PhysicsMat(string name, float friction, float bounce)
        {
            var path = $"{MatDir}/{name}.physicMaterial";
            var pm = AssetDatabase.LoadAssetAtPath<PhysicsMaterial>(path);
            if (pm == null)
            {
                pm = new PhysicsMaterial(name);
                AssetDatabase.CreateAsset(pm, path);
            }

            pm.dynamicFriction = friction;
            pm.staticFriction = friction;
            pm.bounciness = bounce;
            pm.frictionCombine = PhysicsMaterialCombine.Average;
            pm.bounceCombine = PhysicsMaterialCombine.Minimum;
            EditorUtility.SetDirty(pm);
            return pm;
        }

        // =====================================================================  Текстуры

        private static Textures CreateTextures()
        {
            var t = new Textures();

            // Реголит: бесшовный шум + мелкие кратеры, из той же высоты — карта нормалей.
            const int n = 512;
            var height = new float[n * n];
            var rng = new Random(11);
            for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
            {
                height[y * n + x] = TileNoise(x, y, n, 0.012f, 3f) * 0.5f
                                    + TileNoise(x, y, n, 0.04f, 17f) * 0.3f
                                    + TileNoise(x, y, n, 0.15f, 41f) * 0.2f;
            }

            for (var c = 0; c < 70; c++)
            {
                var cx = rng.Next(n);
                var cy = rng.Next(n);
                var radius = 3f + (float)Math.Pow(rng.NextDouble(), 2.5) * 22f;
                var r = (int)(radius * 2f) + 1;
                for (var dy = -r; dy <= r; dy++)
                for (var dx = -r; dx <= r; dx++)
                {
                    var d = Mathf.Sqrt(dx * dx + dy * dy) / radius;
                    if (d > 2f) continue;
                    var px = ((cx + dx) % n + n) % n;
                    var py = ((cy + dy) % n + n) % n;
                    var bowl = d < 1f ? -(1f - d * d) * 0.18f : 0f;
                    var rim = Mathf.Exp(-Mathf.Pow((d - 1f) / 0.3f, 2f)) * 0.07f;
                    height[py * n + px] += bowl + rim;
                }
            }

            var speckle = new Random(5);
            var albedo = new Color[n * n];
            var normals = new Color[n * n];
            for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
            {
                var h = height[y * n + x];
                var v = Mathf.Clamp01(0.47f + (h - 0.5f) * 0.34f + (float)(speckle.NextDouble() - 0.5) * 0.04f);
                albedo[y * n + x] = new Color(v * 1.02f, v, v * 0.97f, 1f);

                var hx = height[y * n + (x + 1) % n] - height[y * n + (x - 1 + n) % n];
                var hy = height[(y + 1) % n * n + x] - height[(y - 1 + n) % n * n + x];
                var normal = new Vector3(-hx * 2.4f, -hy * 2.4f, 1f).normalized;
                normals[y * n + x] = new Color(normal.x * 0.5f + 0.5f, normal.y * 0.5f + 0.5f, normal.z * 0.5f + 0.5f, 1f);
            }

            t.Regolith = SaveTexture("Regolith", n, n, albedo, false, TextureWrapMode.Repeat);
            t.RegolithNormal = SaveTexture("RegolithNormal", n, n, normals, true, TextureWrapMode.Repeat);

            // Земля: материки, океаны, облака, полярные шапки.
            const int ew = 512, eh = 256;
            var earth = new Color[ew * eh];
            for (var y = 0; y < eh; y++)
            for (var x = 0; x < ew; x++)
            {
                var lat = Mathf.Abs(y / (float)eh * 2f - 1f);
                var land = TileNoiseX(x, y, ew, 0.012f, 7f) * 0.7f + TileNoiseX(x, y, ew, 0.05f, 9f) * 0.3f;
                var biome = TileNoiseX(x, y, ew, 0.03f, 13f);
                var cloud = TileNoiseX(x, y, ew, 0.02f, 21f) * 0.6f + TileNoiseX(x, y, ew, 0.08f, 23f) * 0.4f;

                var color = land > 0.53f
                    ? Color.Lerp(new Color(0.16f, 0.36f, 0.13f), new Color(0.55f, 0.46f, 0.28f), biome + lat * 0.3f)
                    : Color.Lerp(new Color(0.02f, 0.1f, 0.32f), new Color(0.05f, 0.25f, 0.5f), land);
                if (lat > 0.82f) color = Color.Lerp(color, Color.white, Mathf.InverseLerp(0.82f, 0.9f, lat));
                color = Color.Lerp(color, Color.white, Mathf.Clamp01((cloud - 0.55f) * 3f) * 0.85f);
                earth[y * ew + x] = color;
            }

            t.Earth = SaveTexture("Earth", ew, eh, earth, false, TextureWrapMode.Clamp);

            // Мягкая точка для частиц.
            const int ds = 64;
            var dot = new Color[ds * ds];
            for (var y = 0; y < ds; y++)
            for (var x = 0; x < ds; x++)
            {
                var d = new Vector2(x - ds * 0.5f + 0.5f, y - ds * 0.5f + 0.5f).magnitude / (ds * 0.5f);
                var a = Mathf.Clamp01(1f - d);
                dot[y * ds + x] = new Color(1f, 1f, 1f, a * a);
            }

            t.SoftDot = SaveTexture("SoftDot", ds, ds, dot, false, TextureWrapMode.Clamp, true);

            // Солнечная панель.
            const int ps = 128;
            var panel = new Color[ps * ps];
            for (var y = 0; y < ps; y++)
            for (var x = 0; x < ps; x++)
            {
                var line = x % 16 == 0 || y % 16 == 0;
                var shade = 0.18f + 0.06f * (y / (float)ps);
                panel[y * ps + x] = line ? new Color(0.65f, 0.7f, 0.75f) : new Color(shade * 0.5f, shade * 0.7f, shade * 1.6f);
            }

            t.Panel = SaveTexture("SolarPanel", ps, ps, panel, false, TextureWrapMode.Repeat);

            // Градиент для световых столбов над баллонами (снизу ярко, сверху прозрачно).
            const int bh = 128;
            var beam = new Color[8 * bh];
            for (var y = 0; y < bh; y++)
            {
                var k = 1f - y / (float)(bh - 1);
                var a = k * k;
                for (var x = 0; x < 8; x++) beam[y * 8 + x] = new Color(a, a, a, a);
            }

            t.BeamGradient = SaveTexture("BeamGradient", 8, bh, beam, false, TextureWrapMode.Clamp, true);
            t.VehiclePaint = AssetDatabase.LoadAssetAtPath<Texture2D>(Root + "/Models/Survey/SurveyPaint.png");
            if (t.VehiclePaint == null) throw new IOException("Не найдена окраска лунохода");
            return t;
        }

        /// <summary>Бесшовный (по обеим осям) шум Перлина для квадратной текстуры n×n.</summary>
        private static float TileNoise(float x, float y, float n, float scale, float offset)
        {
            float N(float a, float b) => Mathf.PerlinNoise(a * scale + offset, b * scale + offset * 1.7f);
            return (N(x, y) * (n - x) * (n - y) + N(x - n, y) * x * (n - y)
                    + N(x, y - n) * (n - x) * y + N(x - n, y - n) * x * y) / (n * n);
        }

        /// <summary>Шум, бесшовный только по X (для развёртки сферы).</summary>
        private static float TileNoiseX(float x, float y, float w, float scale, float offset)
        {
            float N(float a) => Mathf.PerlinNoise(a * scale + offset, y * scale + offset * 1.3f);
            return (N(x) * (w - x) + N(x - w) * x) / w;
        }

        private static Texture2D SaveTexture(string name, int w, int h, Color[] pixels, bool normalMap, TextureWrapMode wrap,
            bool alpha = false, bool mipmaps = true)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            tex.SetPixels(pixels);
            tex.Apply();

            var path = $"{TexDir}/{name}.png";
            File.WriteAllBytes(path, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);

            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = normalMap ? TextureImporterType.NormalMap : TextureImporterType.Default;
            importer.wrapMode = wrap;
            importer.mipmapEnabled = mipmaps;
            importer.alphaIsTransparency = alpha;
            importer.sRGBTexture = !normalMap;
            importer.anisoLevel = 4;
            importer.SaveAndReimport();

            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // =====================================================================  Проект

        private static void ConfigureProject()
        {
            PlayerSettings.SetApiCompatibilityLevel(NamedBuildTarget.Standalone, ApiCompatibilityLevel.NET_Unity_4_8);
            PlayerSettings.companyName = "MechatronicsVR";
            PlayerSettings.productName = "Lunar Rally 2DOF";
            PlayerSettings.runInBackground = true;
            PlayerSettings.visibleInBackground = true;
            PlayerSettings.colorSpace = ColorSpace.Linear;
#pragma warning disable CS0618
            PlayerSettings.stereoRenderingPath = StereoRenderingPath.MultiPass;
#pragma warning restore CS0618
            PlayerSettings.fullScreenMode = FullScreenMode.FullScreenWindow;
            PlayerSettings.defaultScreenWidth = 1920;
            PlayerSettings.defaultScreenHeight = 1080;
            OpenXRProjectSetup.EnsureStandaloneOpenXR();

            var current = QualitySettings.GetQualityLevel();
            for (var i = 0; i < QualitySettings.names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.shadowDistance = 170f;
                QualitySettings.shadows = ShadowQuality.All;
                QualitySettings.shadowResolution = ShadowResolution.High;
                QualitySettings.pixelLightCount = Mathf.Max(QualitySettings.pixelLightCount, 6);
            }

            QualitySettings.SetQualityLevel(current, false);
        }

        private static void EnsureFolders()
        {
            foreach (var dir in new[] { TexDir, MatDir, PrefabDir, GeneratedDir, Root + "/Scenes" })
            {
                if (AssetDatabase.IsValidFolder(dir)) continue;
                var parent = Path.GetDirectoryName(dir)!.Replace('\\', '/');
                AssetDatabase.CreateFolder(parent, Path.GetFileName(dir));
            }
        }

        // =====================================================================  Превью

        /// <summary>Три кадра для проверки глазами: вид сзади, машина крупно спереди-сбоку, вид пилота.</summary>
        private static void RenderPreview(string path)
        {
            var roverCamera = Object.FindAnyObjectByType<RoverCamera>();
            var camera = roverCamera != null && roverCamera.ViewCamera != null
                ? roverCamera.ViewCamera
                : (roverCamera != null ? roverCamera.GetComponentInChildren<Camera>() : Object.FindAnyObjectByType<Camera>());
            var rover = Object.FindAnyObjectByType<RoverController>();
            if (camera == null || rover == null) return;

            var rig = roverCamera != null ? roverCamera.transform : camera.transform;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var position = rig.position;
            var rotation = rig.rotation;
            var t = rover.transform;

            Shot(camera, path);

            rig.position = t.position + t.forward * 5.2f + t.right * 4.2f + Vector3.up * 1.4f;
            rig.LookAt(t.position + Vector3.up * 0.3f);
            Shot(camera, path.Replace(".png", "_model.png"));

            rig.position = t.position - t.forward * 5.5f - t.right * 3.5f + Vector3.up * 1.8f;
            rig.LookAt(t.position + Vector3.up * 0.3f);
            Shot(camera, path.Replace(".png", "_model_rear.png"));

            var so = new SerializedObject(roverCamera);
            rig.SetPositionAndRotation(
                t.TransformPoint(so.FindProperty("cockpitOffset").vector3Value),
                t.rotation * Quaternion.Euler(so.FindProperty("cockpitPitch").floatValue, 0f, 0f));
            Shot(camera, path.Replace(".png", "_pilot.png"));

            rig.SetPositionAndRotation(position, rotation);
            Debug.Log("[SceneBuilder] Превью: " + path);
        }

        private static void Shot(Camera camera, string path)
        {
            var rt = new RenderTexture(1280, 720, 24);
            camera.targetTexture = rt;
            camera.Render();
            camera.targetTexture = null;
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply();
            RenderTexture.active = null;
            File.WriteAllBytes(path, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
            Object.DestroyImmediate(rt);
        }

        // =====================================================================  Утилиты

        private static GameObject Prim(PrimitiveType type, string name, Transform parent, Vector3 position, Vector3 scale,
            Material material, Vector3? euler = null)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            if (parent != null) go.transform.SetParent(parent, false);
            go.transform.localPosition = position;
            go.transform.localRotation = Quaternion.Euler(euler ?? Vector3.zero);
            go.transform.localScale = scale;
            Object.DestroyImmediate(go.GetComponent<Collider>());
            go.GetComponent<MeshRenderer>().sharedMaterial = material;
            return go;
        }

        private static GameObject SavePrefab(GameObject root, string name)
        {
            var prefab = PrefabUtility.SaveAsPrefabAsset(root, $"{PrefabDir}/{name}.prefab");
            Object.DestroyImmediate(root);
            return prefab;
        }

        private static void SaveAsset(Object asset, string path)
        {
            if (AssetDatabase.LoadAssetAtPath<Object>(path) != null) AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(asset, path);
        }

        private static Gradient Gradient(Color from, Color to)
        {
            var g = new Gradient();
            g.SetKeys(
                new[] { new GradientColorKey(from, 0f), new GradientColorKey(to, 1f) },
                new[] { new GradientAlphaKey(from.a, 0f), new GradientAlphaKey(to.a, 1f) });
            return g;
        }

        private static void SetLayerRecursively(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform child in go.transform) SetLayerRecursively(child.gameObject, layer);
        }

        private static SerializedProperty Prop(SerializedObject so, string name) =>
            so.FindProperty(name) ?? throw new Exception($"{so.targetObject.GetType().Name}: нет поля '{name}'");

        private static void Set(Object target, string field, Object value)
        {
            if (value == null) throw new Exception($"{target.GetType().Name}.{field}: пустая ссылка");
            var so = new SerializedObject(target);
            Prop(so, field).objectReferenceValue = value;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void SetArray(Object target, string field, Object[] values)
        {
            var so = new SerializedObject(target);
            var p = Prop(so, field);
            p.arraySize = values.Length;
            for (var i = 0; i < values.Length; i++) p.GetArrayElementAtIndex(i).objectReferenceValue = values[i];
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static string GetArg(string name)
        {
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
