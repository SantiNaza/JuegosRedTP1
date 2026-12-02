using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace TP.EditorTools
{
    /// <summary>
    /// Build Standalone en modo Development para juntar la evidencia de profiling.
    /// En un build Development el juego crea el ProfilingRecorder, que guarda CSV, capturas del Profiler (.raw)
    /// y snapshots de memoria (.snap) en Builds/Profiling/Profiling/ (al lado del .exe).
    /// </summary>
    public static class TPBuild
    {
        public const string ScenePath = "Assets/TP/Generated/TP_Game.unity";
        public const string OutputPath = "Builds/Profiling/TP_Profiling.exe";

        [MenuItem("TP/5 - Build de profiling (Development)", priority = 30)]
        public static void BuildProfilingMenu()
        {
            BuildReport report = Build();
            EditorUtility.DisplayDialog("TP - Build de profiling",
                report.summary.result == BuildResult.Succeeded
                    ? $"Build listo en {OutputPath}.\nJugalo y la evidencia queda en Builds/Profiling/Profiling/."
                    : $"El build falló: {report.summary.result}. Mirá la consola.",
                "OK");
        }

        /// <summary>
        /// Para la línea de comandos: abre la escena, aplica las optimizaciones de escena (TP/3) y compila.
        /// Unity.exe -batchmode -quit -projectPath . -executeMethod TP.EditorTools.TPBuild.BuildProfilingBatch
        /// </summary>
        public static void BuildProfilingBatch()
        {
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            TPOptimizer.ApplySceneOptimizations();

            BuildReport report = Build();
            if (report.summary.result != BuildResult.Succeeded)
                throw new Exception($"[TP] El build falló: {report.summary.result} ({report.summary.totalErrors} errores)");
        }

        private static BuildReport Build()
        {
            string[] scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            if (scenes.Length == 0 || scenes[0] != ScenePath)
                Debug.LogWarning($"[TP] La primera escena del build no es {ScenePath}. Revisá File → Build Settings.");

            Directory.CreateDirectory(Path.GetDirectoryName(OutputPath) ?? "Builds");
            var options = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = OutputPath,
                target = BuildTarget.StandaloneWindows64,
                targetGroup = BuildTargetGroup.Standalone,
                options = BuildOptions.Development
            };

            BuildReport report = BuildPipeline.BuildPlayer(options);
            BuildSummary s = report.summary;
            Debug.Log($"[TP] Build {s.result}: {s.totalSize / (1024 * 1024)} MB, {s.totalErrors} errores, " +
                      $"{s.totalWarnings} warnings, {s.totalTime.TotalSeconds:0} s → {OutputPath}");
            return report;
        }
    }
}
