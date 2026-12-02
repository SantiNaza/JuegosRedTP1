using System;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Profiling.Memory.Experimental;
using TP.Core;

namespace TP.Diagnostics
{
    /// <summary>
    /// Junta la evidencia de profiling que pide la consigna mientras se juega una build Development.
    /// No es un MonoBehaviour: es un sistema más, registrado en el UpdateManager (no pausable).
    ///
    /// Genera, en la carpeta "Profiling" al lado del .exe:
    /// - metricas.csv: una muestra por segundo (FPS, frame time, draw calls, SetPass, GC, memoria, wave, enemigos).
    /// - resumen.md: tabla por wave con los peores y promedios.
    /// - cpu_waveNN.raw: capturas del Profiler de 300 frames (wave 2 y última wave), para abrir en Window → Analysis → Profiler.
    /// - memoria_waveNN.snap: snapshots del Memory Profiler (wave 2 y última wave), para comparar y descartar leaks.
    ///
    /// Durante la partida no genera basura: las muestras van a un array preasignado y los archivos se escriben al cerrar.
    /// </summary>
    public sealed class ProfilingRecorder : IUpdatable, IDisposable
    {
        private struct Sample
        {
            public float Time;
            public int Wave;
            public int Alive;
            public byte State;
            public float AvgFps;
            public float MaxFrameMs;
            public long MaxBatches;
            public long MaxSetPass;
            public long MaxDrawCalls;
            public long GcAllocBytes;
            public int GcCollectionsTotal;
            public long GcUsedBytes;
            public long TotalUsedBytes;
        }

        private const int MaxSamples = 3600;      // una hora de partida
        private const int CaptureFrames = 300;    // ~5 segundos a 60 FPS
        private const float CaptureDelay = 4f;    // la captura arranca con la wave ya cargada de enemigos

        private readonly EventBus events;
        private readonly IEnemyService enemies;
        private readonly bool pooling;
        private readonly string folder;
        private readonly Sample[] samples = new Sample[MaxSamples];

        private ProfilerRecorder batches;
        private ProfilerRecorder setPass;
        private ProfilerRecorder drawCalls;
        private ProfilerRecorder gcAllocInFrame;
        private ProfilerRecorder gcUsed;
        private ProfilerRecorder totalUsed;

        private int count;
        private float elapsed;
        private float sampleTimer;
        private int frames;
        private float maxDt;
        private long maxBatches, maxSetPass, maxDrawCalls, gcAlloc;

        private int wave;
        private int totalWaves;
        private GameState state = GameState.Menu;

        private float captureDelayLeft = -1f;
        private int captureFramesLeft;
        private int captureWave;
        private bool disposed;

        public string Folder => folder;

        public ProfilingRecorder(EventBus events, IEnemyService enemies, bool pooling)
        {
            this.events = events;
            this.enemies = enemies;
            this.pooling = pooling;

            string root = Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".", "Profiling");
            string run = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)
                         + (pooling ? "_con_pooling" : "_sin_pooling");
            folder = Path.Combine(root, run);
            Directory.CreateDirectory(folder);

            batches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count");
            setPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            drawCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            gcAllocInFrame = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            gcUsed = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Used Memory");
            totalUsed = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Total Used Memory");

            events.Subscribe<WaveStartedEvent>(OnWaveStarted);
            events.Subscribe<GameStateChangedEvent>(OnStateChanged);

            Debug.Log($"[Profiling] Grabando evidencia en {folder}");
        }

        public void Tick(float deltaTime)
        {
            frames++;
            if (deltaTime > maxDt) maxDt = deltaTime;
            maxBatches = Math.Max(maxBatches, Last(batches));
            maxSetPass = Math.Max(maxSetPass, Last(setPass));
            maxDrawCalls = Math.Max(maxDrawCalls, Last(drawCalls));
            gcAlloc += Math.Max(0L, Last(gcAllocInFrame));

            if (captureDelayLeft >= 0f)
            {
                captureDelayLeft -= deltaTime;
                if (captureDelayLeft < 0f) StartCapture();
            }
            else if (captureFramesLeft > 0 && --captureFramesLeft == 0)
            {
                StopCapture();
            }

            elapsed += deltaTime;
            sampleTimer += deltaTime;
            if (sampleTimer >= 1f) TakeSample();
        }

        // ------------------------------ Eventos ------------------------------

        private void OnWaveStarted(WaveStartedEvent e)
        {
            wave = e.Wave;
            totalWaves = e.TotalWaves;

            // Wave 2 (carga baja) contra la última wave (carga máxima, con élite).
            if (e.Wave != 2 && e.Wave != e.TotalWaves) return;

            TakeMemorySnapshot(e.Wave);
            if (captureFramesLeft == 0)
            {
                captureWave = e.Wave;
                captureDelayLeft = CaptureDelay;
            }
        }

        private void OnStateChanged(GameStateChangedEvent e)
        {
            state = e.Current;
            // Al ganar o perder se guarda lo juntado hasta ahora, por si se cierra el juego de golpe.
            if (e.Current == GameState.Victory || e.Current == GameState.Defeat) WriteFiles();
        }

        // ------------------------------ Captura ------------------------------

        private void TakeSample()
        {
            if (count < MaxSamples)
            {
                samples[count++] = new Sample
                {
                    Time = elapsed,
                    Wave = wave,
                    Alive = enemies.AliveCount,
                    State = (byte)state,
                    AvgFps = frames / sampleTimer,
                    MaxFrameMs = maxDt * 1000f,
                    MaxBatches = maxBatches,
                    MaxSetPass = maxSetPass,
                    MaxDrawCalls = maxDrawCalls,
                    GcAllocBytes = gcAlloc,
                    GcCollectionsTotal = GC.CollectionCount(0),
                    GcUsedBytes = Last(gcUsed),
                    TotalUsedBytes = Last(totalUsed)
                };
            }

            sampleTimer = 0f;
            frames = 0;
            maxDt = 0f;
            maxBatches = maxSetPass = maxDrawCalls = gcAlloc = 0;
        }

        private void StartCapture()
        {
            captureDelayLeft = -1f;
            captureFramesLeft = CaptureFrames;
            Profiler.logFile = Path.Combine(folder, $"cpu_wave{captureWave:00}");
            Profiler.enableBinaryLog = true;
            Profiler.enabled = true;
        }

        private void StopCapture()
        {
            captureFramesLeft = 0;
            Profiler.enabled = false;
            Profiler.enableBinaryLog = false;
            Profiler.logFile = string.Empty;
        }

        private void TakeMemorySnapshot(int waveNumber)
        {
            string path = Path.Combine(folder, $"memoria_wave{waveNumber:00}.snap");
            MemoryProfiler.TakeSnapshot(path, (file, ok) =>
                    Debug.Log(ok ? $"[Profiling] Snapshot guardado: {file}" : $"[Profiling] Falló el snapshot: {file}"),
                CaptureFlags.ManagedObjects | CaptureFlags.NativeObjects | CaptureFlags.NativeAllocations);
        }

        private static long Last(ProfilerRecorder recorder) => recorder.Valid ? recorder.LastValue : -1L;

        // ------------------------------ Archivos ------------------------------

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            events.Unsubscribe<WaveStartedEvent>(OnWaveStarted);
            events.Unsubscribe<GameStateChangedEvent>(OnStateChanged);
            if (captureFramesLeft > 0) StopCapture();
            WriteFiles();

            batches.Dispose();
            setPass.Dispose();
            drawCalls.Dispose();
            gcAllocInFrame.Dispose();
            gcUsed.Dispose();
            totalUsed.Dispose();
        }

        private void WriteFiles()
        {
            try
            {
                File.WriteAllText(Path.Combine(folder, "metricas.csv"), BuildCsv());
                File.WriteAllText(Path.Combine(folder, "resumen.md"), BuildSummary());
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Profiling] No se pudieron escribir los archivos: {ex.Message}");
            }
        }

        private string BuildCsv()
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(count * 96 + 256);
            sb.AppendLine("segundo,estado,wave,enemigos_vivos,fps_promedio,frame_ms_peor,batches_max,setpass_max,drawcalls_max,gc_alloc_kb,gc_collections,gc_used_mb,total_used_mb");
            int previousCollections = count > 0 ? samples[0].GcCollectionsTotal : 0;
            for (int i = 0; i < count; i++)
            {
                Sample s = samples[i];
                sb.Append(s.Time.ToString("0.0", inv)).Append(',')
                  .Append(((GameState)s.State).ToString()).Append(',')
                  .Append(s.Wave).Append(',')
                  .Append(s.Alive).Append(',')
                  .Append(s.AvgFps.ToString("0.0", inv)).Append(',')
                  .Append(s.MaxFrameMs.ToString("0.00", inv)).Append(',')
                  .Append(s.MaxBatches).Append(',')
                  .Append(s.MaxSetPass).Append(',')
                  .Append(s.MaxDrawCalls).Append(',')
                  .Append((s.GcAllocBytes / 1024f).ToString("0.0", inv)).Append(',')
                  .Append(s.GcCollectionsTotal - previousCollections).Append(',')
                  .Append(ToMb(s.GcUsedBytes)).Append(',')
                  .Append(ToMb(s.TotalUsedBytes)).AppendLine();
                previousCollections = s.GcCollectionsTotal;
            }
            return sb.ToString();
        }

        private string BuildSummary()
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(2048);
            sb.AppendLine($"# Resumen de profiling ({(pooling ? "con" : "sin")} pooling)");
            sb.AppendLine();
            sb.AppendLine($"Duración grabada: {elapsed.ToString("0", inv)} s · {count} muestras · waves: {totalWaves}");
            sb.AppendLine();
            sb.AppendLine("Solo cuentan los segundos en estado Playing.");
            sb.AppendLine();
            sb.AppendLine("| Wave | Segundos | Enemigos máx | FPS prom | FPS mín | Frame peor (ms) | Batches máx | SetPass máx | GC alloc (KB/s) | GC collections | Memoria total máx (MB) |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");

            for (int w = 1; w <= Math.Max(totalWaves, 1); w++)
            {
                int n = 0, aliveMax = 0, collections = 0;
                float fpsSum = 0f, fpsMin = float.MaxValue, frameWorst = 0f;
                long batchesMax = 0, setPassMax = 0, totalMax = 0;
                double gcSum = 0;
                for (int i = 0; i < count; i++)
                {
                    Sample s = samples[i];
                    if (s.Wave != w || s.State != (byte)GameState.Playing) continue;
                    n++;
                    aliveMax = Math.Max(aliveMax, s.Alive);
                    fpsSum += s.AvgFps;
                    fpsMin = Math.Min(fpsMin, s.AvgFps);
                    frameWorst = Math.Max(frameWorst, s.MaxFrameMs);
                    batchesMax = Math.Max(batchesMax, s.MaxBatches);
                    setPassMax = Math.Max(setPassMax, s.MaxSetPass);
                    totalMax = Math.Max(totalMax, s.TotalUsedBytes);
                    gcSum += s.GcAllocBytes / 1024.0;
                    if (i > 0) collections += s.GcCollectionsTotal - samples[i - 1].GcCollectionsTotal;
                }
                if (n == 0) continue;
                sb.Append("| ").Append(w)
                  .Append(" | ").Append(n)
                  .Append(" | ").Append(aliveMax)
                  .Append(" | ").Append((fpsSum / n).ToString("0", inv))
                  .Append(" | ").Append(fpsMin.ToString("0", inv))
                  .Append(" | ").Append(frameWorst.ToString("0.0", inv))
                  .Append(" | ").Append(batchesMax)
                  .Append(" | ").Append(setPassMax)
                  .Append(" | ").Append((gcSum / n).ToString("0.0", inv))
                  .Append(" | ").Append(collections)
                  .Append(" | ").Append(ToMb(totalMax))
                  .AppendLine(" |");
            }
            return sb.ToString();
        }

        private static string ToMb(long bytes)
            => bytes < 0 ? "-1" : (bytes / (1024f * 1024f)).ToString("0.0", CultureInfo.InvariantCulture);
    }
}
