using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace LunarRally.EditorTools
{
    /// <summary>При первом открытии проекта сразу открывает сцену игры вместо пустой Untitled.</summary>
    [InitializeOnLoad]
    internal static class ProjectOpener
    {
        private const string SessionKey = "LunarRally2DOF.SceneOpened";

        static ProjectOpener()
        {
            if (Application.isBatchMode) return;
            EditorApplication.delayCall += OpenSceneOnce;
        }

        private static void OpenSceneOnce()
        {
            if (SessionState.GetBool(SessionKey, false)) return;
            SessionState.SetBool(SessionKey, true);

            var active = EditorSceneManager.GetActiveScene();
            if (!string.IsNullOrEmpty(active.path) || active.isDirty) return;
            if (!File.Exists(SceneBuilder.ScenePath)) return;

            EditorSceneManager.OpenScene(SceneBuilder.ScenePath);
        }

        [MenuItem("2DOF/Открыть сцену игры", priority = 2)]
        private static void OpenScene()
        {
            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                EditorSceneManager.OpenScene(SceneBuilder.ScenePath);
            }
        }
    }
}
