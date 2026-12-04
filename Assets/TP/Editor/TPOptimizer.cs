using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace TP.EditorTools
{
    /// <summary>
    /// Optimizaciones de rendering aplicables / reversibles para medir el "antes y después" con el Profiler.
    /// TP/3 aplica todo (incluye hornear lightmaps, light probes y occlusion culling) y TP/3b lo deshace.
    /// Ver el README para el detalle de cada técnica y cómo capturar la evidencia.
    /// </summary>
    public static class TPOptimizer
    {
        // Pisos y paredes: batching estático, ocluyen y son ocluidos, aportan a la iluminación horneada.
        private const StaticEditorFlags SceneryFlags =
            StaticEditorFlags.BatchingStatic | StaticEditorFlags.OccluderStatic |
            StaticEditorFlags.OccludeeStatic | StaticEditorFlags.NavigationStatic |
            StaticEditorFlags.ContributeGI;

        // Props chicos: no sirven como oclusores (no tapan nada), solo pueden ser ocluidos.
        private const StaticEditorFlags PropFlags =
            StaticEditorFlags.BatchingStatic | StaticEditorFlags.OccludeeStatic |
            StaticEditorFlags.NavigationStatic | StaticEditorFlags.ContributeGI;

        private const string LightingSettingsPath = "Assets/TP/Generated/TP_Lighting.lighting";
        private const string LightProbesName = "LightProbes";
        private const float ProbeCellSize = 4f;
        private static readonly float[] ProbeHeights = { 0.5f, 2.0f };

        [MenuItem("TP/3 - Aplicar optimizaciones de escena", priority = 20)]
        public static void ApplySceneOptimizations()
        {
            GameObject level = GameObject.Find("Level");
            if (level == null)
            {
                Debug.LogError("[TP] Abrí la escena TP_Game (o generala con TP/2) antes de optimizar.");
                return;
            }

            int statics = 0, shadowsOff = 0, lightsChanged = 0, materials = 0;

            // 1) Static batching + occlusion + GI: pisos, paredes y props no se mueven nunca.
            foreach (string group in new[] { "Floors", "Walls", "Props" })
            {
                Transform t = level.transform.Find(group);
                if (t == null) continue;
                StaticEditorFlags flags = group == "Props" ? PropFlags : SceneryFlags;
                foreach (Transform child in t.GetComponentsInChildren<Transform>(true))
                {
                    GameObjectUtility.SetStaticEditorFlags(child.gameObject, flags);
                    statics++;
                }
            }

            // 2) Los pisos y los props chicos no necesitan proyectar sombras (menos shadow casters).
            shadowsOff += SetShadowCasting(level.transform.Find("Floors"), ShadowCastingMode.Off);
            shadowsOff += SetShadowCasting(level.transform.Find("Props"), ShadowCastingMode.Off);

            // 3) Luces puntuales: sin sombras (cada luz puntual con sombra renderiza un cubemap = 6 pasadas).
            //    Solo la luz direccional mantiene sombras.
            foreach (Light light in Object.FindObjectsOfType<Light>())
            {
                if (light.type == LightType.Directional) continue;
                if (light.shadows == LightShadows.None) continue;
                Undo.RecordObject(light, "TP optimize light");
                light.shadows = LightShadows.None;
                lightsChanged++;
            }

            // 4) GPU instancing en todos los materiales de la escena y de los prefabs dinámicos.
            materials += EnableInstancing(CollectSceneMaterials());
            materials += EnableInstancing(CollectPrefabMaterials("Assets/TP/Generated/Prefabs"));

            // 5) Skinning más barato en los zombies (2 huesos por vértice, sin motion vectors).
            OptimizeSkinnedPrefabs("Assets/TP/Generated/Prefabs");

            // 6) Sombras: distancia acotada a lo que ve la cámara top-down.
            QualitySettings.shadowDistance = 35f;

            // 7) Luces puntuales por vértice. En forward rendering cada luz por píxel que toca un objeto
            //    lo vuelve a dibujar en una pasada extra (ForwardAdd): con 48 luces puntuales eso duplicaba
            //    o triplicaba los draw calls. Por vértice se suman en la pasada base, sin draw calls extra.
            //    (Las luces del nivel después se hornean; esto sigue aplicando a las luces de los prefabs.)
            int vertexLights = SetPointLightsRenderMode(Object.FindObjectsOfType<Light>(), LightRenderMode.ForceVertex);
            vertexLights += SetPrefabPointLights("Assets/TP/Generated/Prefabs", LightRenderMode.ForceVertex);

            // 8) Calidad: 1 sola luz por píxel (la direccional), 1 cascada de sombra y modo Shadowmask.
            //    Con Shadowmask los objetos estáticos ya NO se dibujan en el shadow map en tiempo real
            //    (su sombra queda horneada): solo proyectan sombra en vivo el jugador, los zombies, etc.
            int qualityLevels = SetQualityLimits(maxPixelLights: 1, maxCascades: 1, shadowmaskMode: 0);

            // 9) Iluminación horneada (lightmaps + light probes) y occlusion culling horneado.
            int bakedLights = SetupBakedLighting(level);
            int receiversByProbes = SetReceiveGI(level, ReceiveGI.LightProbes);
            int probes = CreateLightProbes(level);

            EditorSceneManager.MarkSceneDirty(level.scene);
            EditorSceneManager.SaveScene(level.scene);
            AssetDatabase.SaveAssets();

            Debug.Log("[TP] Horneando iluminación (puede tardar unos minutos)...");
            bool baked = Lightmapping.Bake();
            bool occlusion = BakeOcclusion();

            EditorSceneManager.MarkSceneDirty(level.scene);
            EditorSceneManager.SaveScene(level.scene);
            AssetDatabase.SaveAssets();
            Debug.Log($"[TP] Optimizaciones aplicadas: {statics} objetos estáticos, {shadowsOff} renderers sin sombra, " +
                      $"{lightsChanged} luces sin sombra, {materials} materiales con GPU instancing, " +
                      $"{vertexLights} luces puntuales por vértice, {qualityLevels} niveles de calidad ajustados, " +
                      $"{bakedLights} luces horneadas, {receiversByProbes} renderers iluminados por probes, " +
                      $"{probes} light probes, lightmaps {(baked ? "OK" : "FALLÓ")}, occlusion {(occlusion ? "OK" : "FALLÓ")}.");
            if (!baked) Debug.LogError("[TP] El horneado de luces falló o se canceló. Revisá Window > Rendering > Lighting.");
        }

        [MenuItem("TP/3b - Quitar optimizaciones de escena (para comparar)", priority = 21)]
        public static void RevertSceneOptimizations()
        {
            GameObject level = GameObject.Find("Level");
            if (level == null) return;

            // Primero se borra lo horneado (lightmaps, light probes, occlusion).
            Lightmapping.Clear();
            Lightmapping.ClearLightingDataAsset();
            StaticOcclusionCulling.Clear();
            Transform probesObj = level.transform.Find(LightProbesName);
            if (probesObj != null) Object.DestroyImmediate(probesObj.gameObject);
            DisableBakedGI();

            foreach (Transform child in level.GetComponentsInChildren<Transform>(true))
                GameObjectUtility.SetStaticEditorFlags(child.gameObject, 0);

            SetShadowCasting(level.transform.Find("Floors"), ShadowCastingMode.On);
            SetShadowCasting(level.transform.Find("Props"), ShadowCastingMode.On);
            SetReceiveGI(level, ReceiveGI.Lightmaps);

            // Todas las luces de la escena vuelven a ser 100% en tiempo real.
            foreach (Light light in Object.FindObjectsOfType<Light>())
                light.lightmapBakeType = LightmapBakeType.Realtime;

            Transform lights = level.transform.Find("Lights");
            if (lights != null)
                foreach (Light light in lights.GetComponentsInChildren<Light>(true))
                    light.shadows = LightShadows.Soft;

            SetPointLightsRenderMode(Object.FindObjectsOfType<Light>(), LightRenderMode.Auto);
            SetPrefabPointLights("Assets/TP/Generated/Prefabs", LightRenderMode.Auto);
            RestoreQualityDefaults();

            EditorSceneManager.MarkSceneDirty(level.scene);
            EditorSceneManager.SaveScene(level.scene);
            AssetDatabase.SaveAssets();
            Debug.Log("[TP] Escena vuelta al estado sin optimizar (sin lightmaps, sin probes, sin occlusion) para medir el 'antes'.");
        }

        [MenuItem("TP/4 - Optimizar texturas y audio importados", priority = 22)]
        public static void OptimizeImportedAssets()
        {
            int textures = 0, clips = 0;

            // Texturas de los modelos (hay normal maps de 8K y difusas de 20-30 MB): tope 2048 + compresión.
            foreach (string guid in AssetDatabase.FindAssets("t:Texture2D", new[] { "Assets/Assets", "Assets/FST" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!(AssetImporter.GetAtPath(path) is TextureImporter importer)) continue;
                if (importer.maxTextureSize <= 2048 && importer.textureCompression != TextureImporterCompression.Uncompressed) continue;

                importer.maxTextureSize = Mathf.Min(importer.maxTextureSize, 2048);
                if (importer.textureCompression == TextureImporterCompression.Uncompressed)
                    importer.textureCompression = TextureImporterCompression.Compressed;
                importer.mipmapEnabled = true;
                importer.SaveAndReimport();
                textures++;
            }

            // Audio: la música (wav de ~30 MB) se reproduce en streaming; los efectos se descomprimen al cargar.
            foreach (string guid in AssetDatabase.FindAssets("t:AudioClip", new[] { "Assets/Audio" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!(AssetImporter.GetAtPath(path) is AudioImporter importer)) continue;

                bool isMusic = path.Contains("Menu.wav") || path.Contains("Gameplay.wav");
                AudioImporterSampleSettings settings = importer.defaultSampleSettings;
                settings.loadType = isMusic ? AudioClipLoadType.Streaming : AudioClipLoadType.DecompressOnLoad;
                settings.compressionFormat = AudioCompressionFormat.Vorbis;
                settings.quality = isMusic ? 0.5f : 0.7f;
                importer.defaultSampleSettings = settings;
                importer.forceToMono = !isMusic;
                importer.SaveAndReimport();
                clips++;
            }

            Debug.Log($"[TP] Assets optimizados: {textures} texturas, {clips} clips de audio.");
        }

        // ------------------------------------------------------------------------------

        private static int SetShadowCasting(Transform root, ShadowCastingMode mode)
        {
            if (root == null) return 0;
            int count = 0;
            foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
            {
                Undo.RecordObject(r, "TP shadows");
                r.shadowCastingMode = mode;
                count++;
            }
            return count;
        }

        private static int SetPointLightsRenderMode(Light[] lights, LightRenderMode mode)
        {
            int count = 0;
            foreach (Light light in lights)
            {
                if (light.type == LightType.Directional || light.renderMode == mode) continue;
                Undo.RecordObject(light, "TP light render mode");
                light.renderMode = mode;
                count++;
            }
            return count;
        }

        private static int SetPrefabPointLights(string folder, LightRenderMode mode)
        {
            int count = 0;
            if (!AssetDatabase.IsValidFolder(folder)) return count;
            foreach (string guid in AssetDatabase.FindAssets("t:Prefab", new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                GameObject root = PrefabUtility.LoadPrefabContents(path);
                int changed = SetPointLightsRenderMode(root.GetComponentsInChildren<Light>(true), mode);
                if (changed > 0) PrefabUtility.SaveAsPrefabAsset(root, path);
                PrefabUtility.UnloadPrefabContents(root);
                count += changed;
            }
            return count;
        }

        /// <summary>Limita luces por píxel, cascadas y modo de shadowmask en todos los niveles de calidad.</summary>
        private static int SetQualityLimits(int maxPixelLights, int maxCascades, int shadowmaskMode)
        {
            var settings = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/QualitySettings.asset")[0]);
            SerializedProperty levels = settings.FindProperty("m_QualitySettings");
            int changed = 0;
            for (int i = 0; i < levels.arraySize; i++)
            {
                SerializedProperty level = levels.GetArrayElementAtIndex(i);
                SerializedProperty pixelLights = level.FindPropertyRelative("pixelLightCount");
                SerializedProperty cascades = level.FindPropertyRelative("shadowCascades");
                SerializedProperty shadowmask = level.FindPropertyRelative("shadowmaskMode");
                bool levelChanged = false;
                if (pixelLights.intValue > maxPixelLights) { pixelLights.intValue = maxPixelLights; levelChanged = true; }
                if (cascades.intValue > maxCascades) { cascades.intValue = maxCascades; levelChanged = true; }
                if (shadowmask != null && shadowmask.intValue != shadowmaskMode) { shadowmask.intValue = shadowmaskMode; levelChanged = true; }
                if (levelChanged) changed++;
            }
            settings.ApplyModifiedPropertiesWithoutUndo();
            // Aplicar también al nivel activo del editor, que es el que usa el Game view.
            QualitySettings.shadowmaskMode = (ShadowmaskMode)shadowmaskMode;
            return changed;
        }

        /// <summary>Vuelve luces por píxel, cascadas y shadowmask a los valores por defecto de Unity (para medir el "antes").</summary>
        private static void RestoreQualityDefaults()
        {
            var settings = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/QualitySettings.asset")[0]);
            SerializedProperty levels = settings.FindProperty("m_QualitySettings");
            for (int i = 0; i < levels.arraySize; i++)
            {
                SerializedProperty level = levels.GetArrayElementAtIndex(i);
                int pixelLights, cascades, shadowmask;
                switch (level.FindPropertyRelative("name").stringValue)
                {
                    case "Medium": pixelLights = 1; cascades = 1; shadowmask = 0; break;
                    case "High": pixelLights = 2; cascades = 2; shadowmask = 1; break;
                    case "Very High": pixelLights = 3; cascades = 2; shadowmask = 1; break;
                    case "Ultra": pixelLights = 4; cascades = 4; shadowmask = 1; break;
                    default: pixelLights = 0; cascades = 1; shadowmask = 0; break;
                }
                level.FindPropertyRelative("pixelLightCount").intValue = pixelLights;
                level.FindPropertyRelative("shadowCascades").intValue = cascades;
                SerializedProperty shadowmaskProp = level.FindPropertyRelative("shadowmaskMode");
                if (shadowmaskProp != null) shadowmaskProp.intValue = shadowmask;
            }
            settings.ApplyModifiedPropertiesWithoutUndo();
            QualitySettings.shadowmaskMode = QualitySettings.names[QualitySettings.GetQualityLevel()] == "High" ||
                                             QualitySettings.names[QualitySettings.GetQualityLevel()] == "Very High" ||
                                             QualitySettings.names[QualitySettings.GetQualityLevel()] == "Ultra"
                ? ShadowmaskMode.DistanceShadowmask
                : ShadowmaskMode.Shadowmask;
            AssetDatabase.SaveAssets();
        }

        // ---------------------------- Iluminación horneada ----------------------------

        /// <summary>
        /// Crea/carga el Lighting Settings del TP y marca las luces para hornear:
        /// la direccional queda Mixed (luz directa en vivo para el jugador y zombies + sombras estáticas
        /// horneadas en el shadowmask) y las 48 puntuales del nivel quedan Baked (cero costo en runtime;
        /// a los objetos que se mueven les llega su luz por los light probes).
        /// </summary>
        private static int SetupBakedLighting(GameObject level)
        {
            LightingSettings settings = AssetDatabase.LoadAssetAtPath<LightingSettings>(LightingSettingsPath);
            if (settings == null)
            {
                settings = new LightingSettings { name = "TP_Lighting" };
                AssetDatabase.CreateAsset(settings, LightingSettingsPath);
            }

            settings.bakedGI = true;
            settings.realtimeGI = false;
            settings.mixedBakeMode = MixedLightingMode.Shadowmask;
            settings.lightmapper = LightingSettings.Lightmapper.ProgressiveCPU;
            settings.directionalityMode = LightmapsMode.NonDirectional;
            settings.lightmapResolution = 8f;      // texels por unidad: suficiente para cámara top-down
            settings.lightmapMaxSize = 1024;
            settings.lightmapPadding = 2;
            settings.ao = true;
            settings.aoMaxDistance = 1f;
            settings.directSampleCount = 32;
            settings.indirectSampleCount = 128;
            settings.environmentSampleCount = 128;
            settings.maxBounces = 1;
            settings.autoGenerate = false;         // se hornea solo desde TP/3, no cada vez que se toca la escena
            EditorUtility.SetDirty(settings);
            Lightmapping.lightingSettings = settings;

            int count = 0;
            foreach (Light light in Object.FindObjectsOfType<Light>())
            {
                // Solo luces de la escena del nivel (no las de prefabs instanciados en runtime).
                bool isLevelLight = light.transform.IsChildOf(level.transform);
                LightmapBakeType target;
                if (light.type == LightType.Directional) target = LightmapBakeType.Mixed;
                else if (isLevelLight) target = LightmapBakeType.Baked;
                else continue;

                if (light.lightmapBakeType == target) continue;
                Undo.RecordObject(light, "TP bake light");
                light.lightmapBakeType = target;
                count++;
            }
            return count;
        }

        private static void DisableBakedGI()
        {
            LightingSettings settings = AssetDatabase.LoadAssetAtPath<LightingSettings>(LightingSettingsPath);
            if (settings == null) return;
            settings.bakedGI = false;
            settings.autoGenerate = false;
            EditorUtility.SetDirty(settings);
            Lightmapping.lightingSettings = settings;
        }

        /// <summary>
        /// Paredes y props usan meshes (Cube, props low poly) sin UVs de lightmap confiables: en vez de
        /// lightmap reciben la luz horneada por light probes. Igual aportan GI y proyectan su sombra horneada.
        /// Los pisos (Plane) sí reciben lightmap.
        /// </summary>
        private static int SetReceiveGI(GameObject level, ReceiveGI mode)
        {
            int count = 0;
            foreach (string group in new[] { "Walls", "Props" })
            {
                Transform t = level.transform.Find(group);
                if (t == null) continue;
                foreach (MeshRenderer r in t.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (r.receiveGI == mode) continue;
                    Undo.RecordObject(r, "TP receive GI");
                    r.receiveGI = mode;
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Grilla de light probes sobre el piso (una celda de 4 m donde haya baldosas, a 2 alturas).
        /// Así el jugador, los zombies y las paredes reciben la luz de las 48 puntuales horneadas.
        /// </summary>
        private static int CreateLightProbes(GameObject level)
        {
            Transform old = level.transform.Find(LightProbesName);
            if (old != null) Object.DestroyImmediate(old.gameObject);

            Transform floors = level.transform.Find("Floors");
            if (floors == null) return 0;

            var cells = new HashSet<Vector2Int>();
            var cellFloorY = new Dictionary<Vector2Int, float>();
            foreach (Renderer r in floors.GetComponentsInChildren<Renderer>(true))
            {
                Vector3 c = r.bounds.center;
                var cell = new Vector2Int(Mathf.FloorToInt(c.x / ProbeCellSize), Mathf.FloorToInt(c.z / ProbeCellSize));
                if (cells.Add(cell)) cellFloorY[cell] = r.bounds.max.y;
            }

            var probesGo = new GameObject(LightProbesName);
            probesGo.transform.SetParent(level.transform, false);
            var group = probesGo.AddComponent<LightProbeGroup>();

            var positions = new List<Vector3>(cells.Count * ProbeHeights.Length);
            foreach (Vector2Int cell in cells)
            {
                float x = (cell.x + 0.5f) * ProbeCellSize;
                float z = (cell.y + 0.5f) * ProbeCellSize;
                foreach (float h in ProbeHeights)
                    positions.Add(probesGo.transform.InverseTransformPoint(new Vector3(x, cellFloorY[cell] + h, z)));
            }
            group.probePositions = positions.ToArray();
            Undo.RegisterCreatedObjectUndo(probesGo, "TP light probes");
            return positions.Count;
        }

        /// <summary>Hornea occlusion culling: la cámara deja de dibujar lo que tapan las paredes.</summary>
        private static bool BakeOcclusion()
        {
            StaticOcclusionCulling.smallestOccluder = 2f;   // las paredes miden 2 x 2.5
            StaticOcclusionCulling.smallestHole = 0.25f;
            StaticOcclusionCulling.backfaceThreshold = 100f;
            return StaticOcclusionCulling.Compute();
        }

        private static HashSet<Material> CollectSceneMaterials()
        {
            var set = new HashSet<Material>();
            foreach (Renderer r in Object.FindObjectsOfType<Renderer>())
                foreach (Material m in r.sharedMaterials)
                    if (m != null) set.Add(m);
            return set;
        }

        private static HashSet<Material> CollectPrefabMaterials(string folder)
        {
            var set = new HashSet<Material>();
            if (!AssetDatabase.IsValidFolder(folder)) return set;
            foreach (string guid in AssetDatabase.FindAssets("t:Prefab", new[] { folder }))
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(guid));
                if (prefab == null) continue;
                foreach (Renderer r in prefab.GetComponentsInChildren<Renderer>(true))
                    foreach (Material m in r.sharedMaterials)
                        if (m != null) set.Add(m);
            }
            return set;
        }

        private static int EnableInstancing(HashSet<Material> materials)
        {
            int count = 0;
            foreach (Material m in materials)
            {
                // Los materiales internos de Unity (ej. Default-Particle) no se pueden modificar.
                if (m.enableInstancing || !AssetDatabase.GetAssetPath(m).StartsWith("Assets/")) continue;
                m.enableInstancing = true;
                EditorUtility.SetDirty(m);
                count++;
            }
            return count;
        }

        private static void OptimizeSkinnedPrefabs(string folder)
        {
            foreach (string guid in AssetDatabase.FindAssets("t:Prefab", new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                GameObject root = PrefabUtility.LoadPrefabContents(path);
                bool changed = false;
                foreach (SkinnedMeshRenderer smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    smr.quality = SkinQuality.Bone2;
                    smr.skinnedMotionVectors = false;
                    smr.updateWhenOffscreen = false;
                    changed = true;
                }
                if (changed) PrefabUtility.SaveAsPrefabAsset(root, path);
                PrefabUtility.UnloadPrefabContents(root);
            }
        }
    }
}
