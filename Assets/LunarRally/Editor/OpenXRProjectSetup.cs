using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;

namespace LunarRally.EditorTools
{
    /// <summary>
    /// Автоматическая настройка XR Plug-in Management и OpenXR для Meta Quest Link (Windows PCVR).
    /// Запускается перед сборкой билда и при пересборке сцены.
    /// </summary>
    public class OpenXRProjectSetup : IPreprocessBuildWithReport
    {
        private const string GeneralSettingsPath = "Assets/XR/XRGeneralSettingsPerBuildTarget.asset";
        private static readonly string OpenXRLoaderTypeName = typeof(OpenXRLoader).FullName;

        private static readonly string[] TargetProfiles =
        {
            "OculusTouchControllerProfile",
            "MetaQuestTouchProControllerProfile",
            "MetaQuestTouchPlusControllerProfile",
            "KHRSimpleControllerProfile"
        };

        public int callbackOrder => -100;

        public void OnPreprocessBuild(BuildReport report)
        {
            if (report.summary.platformGroup == BuildTargetGroup.Standalone)
            {
                EnsureStandaloneOpenXR();
            }
        }

        [MenuItem("2DOF/Настроить OpenXR (Meta Quest Link)", priority = 15)]
        public static void EnsureStandaloneOpenXR()
        {
            EnsureFolder("Assets/XR");
            EnsureFolder("Assets/XR/Settings");

            if (!EditorBuildSettings.TryGetConfigObject(XRGeneralSettings.k_SettingsKey, out XRGeneralSettingsPerBuildTarget buildTargetSettings) || buildTargetSettings == null)
            {
                buildTargetSettings = AssetDatabase.LoadAssetAtPath<XRGeneralSettingsPerBuildTarget>(GeneralSettingsPath);
                if (buildTargetSettings == null)
                {
                    buildTargetSettings = ScriptableObject.CreateInstance<XRGeneralSettingsPerBuildTarget>();
                    AssetDatabase.CreateAsset(buildTargetSettings, GeneralSettingsPath);
                }

                EditorBuildSettings.AddConfigObject(XRGeneralSettings.k_SettingsKey, buildTargetSettings, true);
            }

            if (!buildTargetSettings.HasSettingsForBuildTarget(BuildTargetGroup.Standalone))
            {
                buildTargetSettings.CreateDefaultSettingsForBuildTarget(BuildTargetGroup.Standalone);
            }

            if (!buildTargetSettings.HasManagerSettingsForBuildTarget(BuildTargetGroup.Standalone))
            {
                buildTargetSettings.CreateDefaultManagerSettingsForBuildTarget(BuildTargetGroup.Standalone);
            }

            var generalSettings = buildTargetSettings.SettingsForBuildTarget(BuildTargetGroup.Standalone);
            if (generalSettings == null || generalSettings.Manager == null)
            {
                throw new InvalidOperationException("Не удалось инициализировать XRGeneralSettings/XRManagerSettings для Standalone.");
            }

            // Ручной запуск в VrSessionManager: позволяет корректно работать без шлема и в автотестах.
            generalSettings.InitManagerOnStart = false;
            XRGeneralSettings.Instance = generalSettings;

            if (!generalSettings.Manager.activeLoaders.OfType<OpenXRLoader>().Any())
            {
                if (!XRPackageMetadataStore.AssignLoader(generalSettings.Manager, OpenXRLoaderTypeName, BuildTargetGroup.Standalone) ||
                    !generalSettings.Manager.activeLoaders.OfType<OpenXRLoader>().Any())
                {
                    throw new InvalidOperationException($"Не удалось назначить OpenXRLoader ({OpenXRLoaderTypeName}) для Standalone.");
                }
            }

            FeatureHelpers.RefreshFeatures(BuildTargetGroup.Standalone);

            var openXRSettings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Standalone);
            if (openXRSettings == null)
            {
                throw new InvalidOperationException("Не найдены OpenXRSettings для Standalone после RefreshFeatures.");
            }

            // Built-in RP + кастомные шейдеры/частицы: MultiPass гарантирует идентичную картинку в обоих глазах.
            openXRSettings.renderMode = OpenXRSettings.RenderMode.MultiPass;
            openXRSettings.depthSubmissionMode = OpenXRSettings.DepthSubmissionMode.Depth16Bit;

            var enabledProfiles = 0;
            var allFeatures = openXRSettings.GetFeatures<OpenXRFeature>();
            foreach (var feature in allFeatures)
            {
                if (feature == null) continue;
                var typeName = feature.GetType().Name;
                if (!TargetProfiles.Contains(typeName)) continue;

                feature.enabled = true;
                EditorUtility.SetDirty(feature);
                enabledProfiles++;
            }

            if (enabledProfiles == 0 || !openXRSettings.GetFeatures<OpenXRInteractionFeature>().Any(f => f != null && f.enabled))
            {
                throw new InvalidOperationException("Не удалось включить ни одного профиля контроллеров OpenXR (OculusTouchControllerProfile).");
            }

            EditorUtility.SetDirty(openXRSettings);
            EditorUtility.SetDirty(generalSettings.Manager);
            EditorUtility.SetDirty(generalSettings);
            EditorUtility.SetDirty(buildTargetSettings);
            AssetDatabase.SaveAssets();

            Debug.Log($"[OpenXRProjectSetup] Standalone OpenXR настроен (MultiPass, Depth16Bit, активных профилей: {enabledProfiles}).");
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            var parent = Path.GetDirectoryName(path)!.Replace('\\', '/');
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
