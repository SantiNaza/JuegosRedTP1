using System.Collections.Generic;
using System.IO;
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
        private const string CombinedFolder = "Assets/TP/Generated/Combined";
        private const string CombinedPrefix = "Combined_";
        private const float CombineCellSize = 24f;   // trozos de 24 x 24 m: pocos draw calls y algo de culling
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
            int probes = CreateLightProbes(level);

            // 10) Combinar paredes y props por material (Mesh Combine). Cada combinado es UN draw call
            //     por material y por zona de 24 m, en vez de uno por objeto. Los originales quedan con su
            //     collider (física/NavMesh intactos) pero con el renderer apagado.
            UncombineGroups(level);
            int combined = CombineGroup(level, "Walls", SceneryFlags) + CombineGroup(level, "Props", PropFlags);

            // 11) Soft particles apagadas: no hacen falta con cámara top-down y piden la depth texture.
            //     Screen Space Shadows queda PRENDIDO: en PC, sin eso la luna no dibuja sombras en tiempo
            //     real (jugador y zombies se quedan sin sombra). Con paredes y props combinados, la pasada
            //     de profundidad que necesita ya cuesta pocos draw calls.
            SetDepthPrepassFeatures(softParticles: false);

            // 12) Dynamic batching para meshes chicos y dinámicos (balas, pickups, efectos).
            SetDynamicBatching(true);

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
                      $"{bakedLights} luces horneadas, {combined} meshes combinados, " +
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
            UncombineGroups(level);
            SetDepthPrepassFeatures(softParticles: true);
            SetDynamicBatching(false);

            foreach (Transform child in level.GetComponentsInChildren<Transform>(true))
                GameObjectUtility.SetStaticEditorFlags(child.gameObject, 0);

            SetShadowCasting(level.transform.Find("Floors"), ShadowCastingMode.On);
            SetShadowCasting(level.transform.Find("Props"), ShadowCastingMode.On);
            SetReceiveGI(level, ReceiveGI.Lightmaps);

            // Todas las luces de la escena vuelven a ser 100% en tiempo real.
            foreach (Light light in Object.FindObjectsOfType<Light>())
                light.lightmapBakeType = LightmapBakeType.Realtime;

            // Todas las luces puntuales de la escena (estén donde estén, incluidas las agregadas a mano)
            // vuelven a tener sombras suaves, como en la escena original sin optimizar.
            foreach (Light light in Object.FindObjectsOfType<Light>())
                if (light.type != LightType.Directional)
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
                // Todas las luces que están en la escena al momento de aplicar (incluidas las agregadas o
                // movidas a mano). Las de prefabs que se crean en runtime (jugador, efectos) no se tocan.
                LightmapBakeType target = light.type == LightType.Directional
                    ? LightmapBakeType.Mixed
                    : LightmapBakeType.Baked;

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
        /// Cambia cómo reciben la luz horneada los renderers originales de paredes y props.
        /// TP/3b los deja en Lightmaps (valor por defecto de Unity). Con TP/3 esos renderers quedan apagados
        /// y la luz la reciben los meshes combinados, que tienen UVs de lightmap generadas.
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

        // ---------------------------- Mesh Combine ----------------------------

        /// <summary>
        /// Junta los MeshRenderer del grupo por material y por zona en un solo mesh cada uno, le genera
        /// UVs de lightmap (así reciben luz horneada de verdad, sin manchas) y apaga los renderers originales.
        /// </summary>
        private static int CombineGroup(GameObject level, string groupName, StaticEditorFlags flags)
        {
            Transform group = level.transform.Find(groupName);
            if (group == null) return 0;

            var buckets = new Dictionary<(Material, int, int), List<CombineInstance>>();
            var casting = new Dictionary<(Material, int, int), ShadowCastingMode>();
            var sources = new List<MeshRenderer>();

            foreach (MeshRenderer r in group.GetComponentsInChildren<MeshRenderer>(false))
            {
                if (!r.enabled) continue;
                MeshFilter mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                Mesh mesh = mf.sharedMesh;
                Material[] mats = r.sharedMaterials;
                if (mats.Length == 0) continue;

                Vector3 c = r.bounds.center;
                int cx = Mathf.FloorToInt(c.x / CombineCellSize), cz = Mathf.FloorToInt(c.z / CombineCellSize);
                for (int sub = 0; sub < mesh.subMeshCount; sub++)
                {
                    Material m = mats[Mathf.Min(sub, mats.Length - 1)];
                    if (m == null) continue;
                    var key = (m, cx, cz);
                    if (!buckets.TryGetValue(key, out List<CombineInstance> list))
                    {
                        list = new List<CombineInstance>();
                        buckets.Add(key, list);
                        casting.Add(key, r.shadowCastingMode);
                    }
                    list.Add(new CombineInstance { mesh = mesh, subMeshIndex = sub, transform = r.localToWorldMatrix });
                }
                sources.Add(r);
            }
            if (buckets.Count == 0) return 0;

            if (!AssetDatabase.IsValidFolder(CombinedFolder))
                AssetDatabase.CreateFolder("Assets/TP/Generated", "Combined");

            var rootGo = new GameObject(CombinedPrefix + groupName);
            rootGo.transform.SetParent(level.transform, false);
            rootGo.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            rootGo.transform.localScale = Vector3.one;
            Undo.RegisterCreatedObjectUndo(rootGo, "TP combine");

            int index = 0;
            foreach (var pair in buckets)
            {
                (Material mat, int cx, int cz) = pair.Key;
                var mesh = new Mesh
                {
                    name = $"{groupName}_{index:000}_{mat.name}",
                    indexFormat = IndexFormat.UInt32
                };
                mesh.CombineMeshes(pair.Value.ToArray(), mergeSubMeshes: true, useMatrices: true);
                Unwrapping.GenerateSecondaryUVSet(mesh);
                mesh.RecalculateBounds();
                AssetDatabase.CreateAsset(mesh, $"{CombinedFolder}/{SafeName(mesh.name)}.asset");

                var go = new GameObject($"{groupName}_{mat.name}_{cx}_{cz}");
                go.transform.SetParent(rootGo.transform, false);
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                MeshRenderer mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.shadowCastingMode = casting[pair.Key];
                mr.receiveGI = ReceiveGI.Lightmaps;
                GameObjectUtility.SetStaticEditorFlags(go, flags);
                index++;
            }

            // Los originales siguen existiendo (colliders, NavMesh), pero ya no se dibujan ni participan del horneado.
            foreach (MeshRenderer r in sources)
            {
                Undo.RecordObject(r, "TP combine");
                r.enabled = false;
            }
            AssetDatabase.SaveAssets();
            return index;
        }

        /// <summary>Borra los combinados y vuelve a prender los renderers originales.</summary>
        private static void UncombineGroups(GameObject level)
        {
            foreach (string groupName in new[] { "Walls", "Props" })
            {
                Transform combined = level.transform.Find(CombinedPrefix + groupName);
                if (combined == null) continue;   // nunca se combinó: no tocar renderers apagados a mano
                Object.DestroyImmediate(combined.gameObject);

                Transform group = level.transform.Find(groupName);
                if (group == null) continue;
                foreach (MeshRenderer r in group.GetComponentsInChildren<MeshRenderer>(true))
                    if (!r.enabled) { Undo.RecordObject(r, "TP uncombine"); r.enabled = true; }
            }
            if (AssetDatabase.IsValidFolder(CombinedFolder)) AssetDatabase.DeleteAsset(CombinedFolder);
        }

        /// <summary>Los flags de los .asset de ProjectSettings a veces se serializan como bool y a veces como int.</summary>
        private static void SetFlag(SerializedProperty prop, bool value)
        {
            if (prop == null) return;
            if (prop.propertyType == SerializedPropertyType.Boolean) prop.boolValue = value;
            else prop.intValue = value ? 1 : 0;
        }

        private static string SafeName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }

        // ---------------------- Depth prepass y dynamic batching ----------------------

        /// <summary>
        /// Soft particles on/off (valores originales: solo Very High y Ultra). Además asegura que
        /// Screen Space Shadows esté en Built-in: es lo que dibuja las sombras en vivo de la luna en PC.
        /// </summary>
        private static void SetDepthPrepassFeatures(bool softParticles)
        {
            GraphicsSettings.SetShaderMode(BuiltinShaderType.ScreenSpaceShadows, BuiltinShaderMode.UseBuiltin);
            bool enabled = softParticles;

            var settings = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/QualitySettings.asset")[0]);
            SerializedProperty levels = settings.FindProperty("m_QualitySettings");
            for (int i = 0; i < levels.arraySize; i++)
            {
                SerializedProperty level = levels.GetArrayElementAtIndex(i);
                string name = level.FindPropertyRelative("name").stringValue;
                // Valores originales del proyecto: soft particles solo en Very High y Ultra.
                bool original = name == "Very High" || name == "Ultra";
                SetFlag(level.FindPropertyRelative("softParticles"), enabled && original);
            }
            settings.ApplyModifiedPropertiesWithoutUndo();
            AssetDatabase.SaveAssets();
        }

        /// <summary>Prende/apaga Dynamic Batching para Standalone (Player Settings > Other Settings).</summary>
        private static void SetDynamicBatching(bool enabled)
        {
            var settings = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0]);
            SerializedProperty targets = settings.FindProperty("m_BuildTargetBatching");
            if (targets == null) return;
            for (int i = 0; i < targets.arraySize; i++)
            {
                SerializedProperty t = targets.GetArrayElementAtIndex(i);
                if (t.FindPropertyRelative("m_BuildTarget").stringValue != "Standalone") continue;
                SetFlag(t.FindPropertyRelative("m_DynamicBatching"), enabled);
            }
            settings.ApplyModifiedPropertiesWithoutUndo();
            AssetDatabase.SaveAssets();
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
