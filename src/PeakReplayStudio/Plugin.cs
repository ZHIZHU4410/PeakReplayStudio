using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Photon.Pun;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using Zorro.Core;

namespace PeakReplayStudio
{
    [BepInPlugin(Id, "PEAK Replay Studio", "1.0.4")]
    [DefaultExecutionOrder(30000)]
    public sealed partial class Plugin : BaseUnityPlugin
    {
        const string Id = "local.peak.replaystudio";
        string folder, build;
        ConfigEntry<bool> autoRecord;
        ConfigEntry<int> sampleRate;
        ConfigEntry<KeyboardShortcut> recordKey, panelKey;
        ConfigEntry<string> ffmpegPath;
        Harmony harmony;
        bool guardsInstalled;
        static bool isolated, frozen;
        Recorder recorder;
        bool autoSuppressed;
        string status = "";
        float statusUntil;
        bool libraryVisible;
        string[] recordings = Array.Empty<string>();
        Vector2 scroll;
        bool loading, exitRequested, inReplay, playing, hudHidden;
        string replayPath;
        ReplayFile replay;
        ReplayVisuals visuals;
        Camera camera;
        readonly List<Camera> disabledCameras = new List<Camera>();
        readonly List<Canvas> hiddenCanvases = new List<Canvas>();
        readonly List<AudioListener> mutedListeners = new List<AudioListener>();
        readonly HashSet<Renderer> hiddenLive = new HashSet<Renderer>();
        readonly HashSet<GameObject> hiddenFog = new HashSet<GameObject>();
        readonly List<EyeBlinkController> disabledEyeControllers = new List<EyeBlinkController>();
        readonly Dictionary<ScriptableRendererFeature, bool> savedEyeFeatures = new Dictionary<ScriptableRendererFeature, bool>();
        static readonly AccessTools.FieldRef<MapHandler, int> MapSegmentIndex =
            AccessTools.FieldRefAccess<MapHandler, int>("currentSegment");
        float replayTime, previousScale, flightSpeed = 10, manualFov = 65, pitch, yaw;
        float nextHideScan;
        int speedIndex = 2;
        static readonly float[] Speeds = { .25f, .5f, 1, 2, 4 };
        enum CameraMode { Free, Recorded, Path }
        CameraMode mode;
        CursorLockMode oldLock;
        bool oldCursor;
        bool lookHeld;
        Mouse lookMouse;

        void Awake()
        {
            folder = Path.Combine(Paths.BepInExRootPath, "PeakReplayStudio", "Recordings");
            string versionFile = Path.Combine(Paths.GameRootPath, "version.txt");
            build = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : Application.version;
            autoRecord = Config.Bind("Recording", "AutoRecord", false, "Automatically record on stock maps after the character spawns.");
            sampleRate = Config.Bind("Recording", "SamplesPerSecond", 15, new ConfigDescription("Pose samples per second.", new AcceptableValueRange<int>(5, 30)));
            recordKey = Config.Bind("Controls", "Record", new KeyboardShortcut(KeyCode.End));
            panelKey = Config.Bind("Controls", "ReplayLibrary", new KeyboardShortcut(KeyCode.Home));
            ffmpegPath = Config.Bind("Export", "FFmpeg", "ffmpeg", "Executable path for silent H.264 MP4 export.");
            Directory.CreateDirectory(folder);
            harmony = new Harmony(Id);
            try
            {
                PatchGuard(typeof(Peak.Quicksave), nameof(Peak.Quicksave.SaveNow));
                PatchGuard(typeof(Peak.Quicksave), nameof(Peak.Quicksave.DestroySaveData));
                PatchGuard(typeof(AchievementManager), nameof(AchievementManager.SetSteamStat));
                PatchGuard(typeof(AchievementManager), nameof(AchievementManager.Grant));
                PatchGuard(typeof(AchievementManager), nameof(AchievementManager.IncrementSteamStat));
                PatchWhileWatching(typeof(Character));
                PatchWhileWatching(typeof(CursorHandler));
                guardsInstalled = true;
            }
            catch (Exception e) { Logger.LogError("Replay isolation unavailable: " + e); }
            SceneManager.activeSceneChanged += SceneChanged;
            Logger.LogInfo($"Replay Studio ready. {panelKey.Value} opens the library, {recordKey.Value} toggles recording.");
        }

        void PatchGuard(Type type, string method)
        {
            var target = AccessTools.Method(type, method);
            if (target == null) throw new MissingMethodException(type.Name, method);
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(Plugin), nameof(AllowProgressWrite)));
        }

        static bool AllowProgressWrite() => !isolated;
        static bool AllowGameplayUpdate() => !frozen;

        void PatchWhileWatching(Type type)
        {
            var update = AccessTools.Method(type, "Update");
            if (update == null) throw new MissingMethodException(type.Name, "Update");
            harmony.Patch(update, prefix: new HarmonyMethod(typeof(Plugin), nameof(AllowGameplayUpdate)));
        }

        void SceneChanged(Scene from, Scene to)
        {
            if (recorder != null) FinishRecording();
            autoSuppressed = false;
            if (!isolated) libraryVisible = false;
        }

        static bool SupportedScene(string name) => name == "Airport" ||
            Regex.IsMatch(name, @"^Level_[0-9]{1,3}$") || name == "Island";

        bool CanRecord => Character.localCharacter && Camera.main &&
            SupportedScene(SceneManager.GetActiveScene().name);

        void Update()
        {
            var keyboard = Keyboard.current;
            if (keyboard == null) return;
            if (loading || inReplay)
            {
                if (keyboard.escapeKey.wasPressedThisFrame)
                {
                    if (exporting) cancelExport = true;
                    else if (loading) exitRequested = true;
                    else StartCoroutine(ReturnToTitle());
                }
                if (!inReplay || loading || exporting) return;
                if (keyboard.spaceKey.wasPressedThisFrame && !lookHeld) TogglePlayback();
                if (keyboard.leftArrowKey.wasPressedThisFrame) Seek(replayTime - 1);
                if (keyboard.rightArrowKey.wasPressedThisFrame) Seek(replayTime + 1);
                if (keyboard.hKey.wasPressedThisFrame) hudHidden = !hudHidden;
                if (keyboard.cKey.wasPressedThisFrame) SetMode(mode == CameraMode.Free ? CameraMode.Recorded : CameraMode.Free);
                if (keyboard.kKey.wasPressedThisFrame) AddKey();
                if (keyboard.pKey.wasPressedThisFrame && Keys.Count >= 2)
                {
                    SetMode(CameraMode.Path);
                    Seek(Keys[0].Time);
                    playing = true;
                }
                return;
            }
            if (recordKey.Value.IsDown())
            {
                if (recorder == null)
                {
                    if (CanRecord)
                    {
                        autoSuppressed = false;
                        BeginRecording();
                    }
                    else Message("进入机场或原版岛屿后即可录制。");
                }
                else
                {
                    autoSuppressed = true;
                    FinishRecording();
                }
            }
            if (panelKey.Value.IsDown())
            {
                if (SceneManager.GetActiveScene().name == "Title")
                {
                    libraryVisible = !libraryVisible;
                    if (libraryVisible) RefreshLibrary();
                }
                else Message("回到主菜单后按 " + panelKey.Value + " 打开回放库。");
            }
        }

        void LateUpdate()
        {
            if (inReplay && !loading)
            {
                try
                {
                    Time.timeScale = 0;
                    if (!exporting)
                    {
                        if (playing)
                        {
                            float end = mode == CameraMode.Path && Keys.Count >= 2 ? Keys[Keys.Count - 1].Time : replay.Duration;
                            replayTime = Mathf.Min(end, replayTime + Time.unscaledDeltaTime * Speeds[speedIndex]);
                            if (replayTime >= end) playing = false;
                        }
                        FreeFlight();
                    }
                    ApplyFrame();
                    if (Time.unscaledTime >= nextHideScan)
                    {
                        nextHideScan = Time.unscaledTime + .5f;
                        HideLiveScene();
                    }
                }
                catch (Exception e)
                {
                    Logger.LogError(e);
                    Message("回放读取失败，正在返回主菜单。");
                    StartCoroutine(ReturnToTitle());
                }
                return;
            }
            if (isolated) return;
            if (recorder == null && !autoSuppressed && autoRecord.Value && GameHandler.IsInGameplayScene && CanRecord)
                BeginRecording();
            if (recorder == null) return;
            try
            {
                recorder.Tick(1f / sampleRate.Value);
                if (recorder.File.AtLimit)
                {
                    autoSuppressed = true;
                    FinishRecording();
                }
            }
            catch (Exception e)
            {
                Logger.LogError(e);
                autoSuppressed = true;
                FinishRecording();
            }
        }

        void BeginRecording()
        {
            try
            {
                Directory.CreateDirectory(folder);
                string name = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + " " + SceneManager.GetActiveScene().name;
                recorder = new Recorder(Path.Combine(folder, name + ".peakstudio"), build);
                Logger.LogInfo("Recording " + name);
                Message("开始录制。再按 " + recordKey.Value + " 保存。");
            }
            catch (Exception e)
            {
                autoSuppressed = true;
                Logger.LogError(e);
                Message("无法开始录制，请查看 BepInEx 日志。");
            }
        }

        void FinishRecording()
        {
            var current = recorder;
            recorder = null;
            if (current == null) return;
            try
            {
                if (current.File.Count < 2)
                {
                    current.File.Dispose();
                    File.Delete(current.File.Path + ".partial");
                    Message("录制过短。");
                    return;
                }
                current.File.Finish(current.Manifest);
                Logger.LogInfo($"Saved {current.File.Count} frames, {current.Manifest.Surfaces.Count} surfaces at {current.File.Path}");
                Message("已保存录像。回到主菜单后按 " + panelKey.Value + " 查看。");
            }
            catch (Exception e)
            {
                Logger.LogError(e);
                Message("录像保存失败，请查看 BepInEx 日志。");
            }
            finally { current.File.Dispose(); }
        }

        void RefreshLibrary()
        {
            try { recordings = Directory.GetFiles(folder, "*.peakstudio").OrderByDescending(p => p, StringComparer.Ordinal).ToArray(); }
            catch (IOException e) { Logger.LogWarning(e); }
        }

        void OpenReplay(string path)
        {
            if (loading || inReplay || !guardsInstalled || !GameHandler.Initialized) return;
            ReplayFile candidate = null;
            try
            {
                candidate = new ReplayFile(path);
                string sceneName = Path.GetFileNameWithoutExtension(candidate.Manifest.ScenePath);
                if (candidate.Manifest.Build != build) throw new InvalidDataException("录像对应另一个 PEAK 版本。");
                if (!SupportedScene(sceneName)) throw new InvalidDataException("录像使用了不支持的地图。");
                replay = candidate;
                replayPath = path;
                StartCoroutine(LoadReplay(sceneName));
            }
            catch (Exception e)
            {
                candidate?.Dispose();
                Logger.LogWarning(e);
                Message("无法打开录像 · " + e.Message);
            }
        }

        IEnumerator LoadReplay(string sceneName)
        {
            loading = isolated = true;
            exitRequested = false;
            previousScale = Time.timeScale;
            oldLock = Cursor.lockState;
            oldCursor = Cursor.visible;

            AsyncOperation operation = null;
            string error = null;
            var mapMatch = Regex.Match(sceneName, @"^Level_([0-9]{1,3})$");
            if (mapMatch.Success)
            {
                var bundle = GameHandler.GetService<MapBundleService>().LoadBundlesNearestIndex(int.Parse(mapMatch.Groups[1].Value));
                if (bundle == null) error = "本机找不到录像地图资源。";
                else
                {
                    float deadline = Time.realtimeSinceStartup + 60;
                    while (bundle.Loading && Time.realtimeSinceStartup < deadline && !exitRequested) yield return null;
                    if (bundle.Loading) error = "地图资源加载超时。";
                }
            }
            if (error == null && !exitRequested)
            {
                yield return MainMenu.DisconnectForOfflineMode();
                if (!exitRequested)
                {
                    try { operation = SceneManager.LoadSceneAsync(sceneName); }
                    catch (Exception e) { Logger.LogError(e); error = "无法载入原版地图。"; }
                }
            }
            if (operation != null)
            {
                while (!operation.isDone) yield return null;
                float deadline = Time.realtimeSinceStartup + 15f;
                while ((!Character.localCharacter || !Camera.main) && Time.realtimeSinceStartup < deadline && !exitRequested)
                    yield return null;
                if (!exitRequested)
                {
                    try { EnterReplay(); }
                    catch (Exception e) { Logger.LogError(e); error = "回放相机初始化失败。"; }
                }
            }
            if (inReplay && error == null && !exitRequested)
            {
                loading = false;
                yield break;
            }
            yield return ReturnToTitle();
            if (error != null) Message(error);
        }

        void EnterReplay()
        {
            var source = Camera.main;
            if (!source || !Character.localCharacter) throw new InvalidOperationException("The island camera or character did not initialize.");
            var obj = new GameObject("Replay Studio Camera");
            camera = obj.AddComponent<Camera>();
            camera.CopyFrom(source);
            camera.targetTexture = null;
            camera.targetDisplay = 0;
            camera.rect = new Rect(0, 0, 1, 1);
            if (camera.clearFlags == CameraClearFlags.Depth || camera.clearFlags == CameraClearFlags.Nothing)
                camera.clearFlags = CameraClearFlags.Skybox;
            camera.cullingMask |= 1;
            camera.depth = source.depth + 50;
            camera.GetUniversalAdditionalCameraData().renderPostProcessing = false;
            frozen = true;
            Time.timeScale = 0;
            visuals = new ReplayVisuals(replay.Manifest);
            HideLiveScene();
            replayTime = 0;
            mode = CameraMode.Recorded;
            playing = false;
            hudHidden = false;
            inReplay = true;
            LoadKeys();
            ApplyFrame();
            Logger.LogInfo($"Opened replay {Path.GetFileName(replayPath)} ({replay.Duration:F2}s)");
        }

        void HideLiveScene()
        {
            SuppressReplayEyeBlink();
            foreach (var other in Camera.allCameras)
            {
                if (other == camera || !other.enabled) continue;
                disabledCameras.Add(other);
                other.enabled = false;
            }
            foreach (var canvas in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
            {
                if (!canvas.enabled) continue;
                hiddenCanvases.Add(canvas);
                canvas.enabled = false;
            }
            foreach (var listener in FindObjectsByType<AudioListener>(FindObjectsSortMode.None))
            {
                if (!listener.enabled) continue;
                mutedListeners.Add(listener);
                listener.enabled = false;
            }
            foreach (var character in Character.AllCharacters)
            {
                if (!character) continue;
                foreach (var drawable in character.GetComponentsInChildren<Renderer>(true)) Hide(drawable);
            }
            foreach (var item in Item.ALL_ACTIVE_ITEMS)
            {
                if (!item) continue;
                foreach (var drawable in item.GetComponentsInChildren<Renderer>(true)) Hide(drawable);
            }
            SuppressReplayFog();
            if (!lookHeld) UnlockPointer();
        }

        void SuppressReplayEyeBlink()
        {
            // The offline beach spawn closes its eyes, and paused gameplay never opens them again.
            if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset pipeline)
            {
                foreach (var renderer in pipeline.rendererDataList)
                {
                    if (!renderer) continue;
                    foreach (var feature in renderer.rendererFeatures)
                    {
                        if (!feature || feature.name != "Eye Blink") continue;
                        if (!savedEyeFeatures.ContainsKey(feature)) savedEyeFeatures.Add(feature, feature.isActive);
                        if (feature.isActive) feature.SetActive(false);
                    }
                }
            }

            if (!Character.localCharacter) return;
            foreach (var controller in Character.localCharacter.GetComponentsInChildren<EyeBlinkController>(true))
            {
                if (!controller.enabled) continue;
                disabledEyeControllers.Add(controller);
                controller.enabled = false;
            }
        }

        void SuppressReplayFog()
        {
            // The fresh offline scene starts the fog sphere at the beach, regardless of the recorded segment.
            foreach (var sphere in FindObjectsByType<FogSphere>(FindObjectsSortMode.None))
            {
                hiddenFog.Add(sphere.gameObject);
                sphere.gameObject.SetActive(false);
            }
        }

        void Hide(Renderer render)
        {
            if (!render.forceRenderingOff && hiddenLive.Add(render)) render.forceRenderingOff = true;
        }

        IEnumerator ReturnToTitle()
        {
            loading = true;
            inReplay = false;
            cancelExport = true;
            RestoreScene();
            if (SceneManager.GetActiveScene().name != "Title")
            {
                var op = SceneManager.LoadSceneAsync("Title");
                if (op != null) yield return op;
            }
            if (PhotonNetwork.OfflineMode && SceneManager.GetActiveScene().name == "Title")
                PhotonNetwork.OfflineMode = false;
            isolated = loading = false;
            libraryVisible = true;
            RefreshLibrary();
            Logger.LogInfo("Replay closed. Returned to title.");
        }

        void RestoreScene()
        {
            frozen = false;
            lookHeld = false;
            lookMouse = null;
            Cursor.lockState = oldLock;
            Cursor.visible = oldCursor;
            Time.timeScale = previousScale;
            if (camera) Destroy(camera.gameObject);
            camera = null;
            visuals?.Dispose();
            visuals = null;
            replay?.Dispose();
            replay = null;
            foreach (var other in disabledCameras) if (other) other.enabled = true;
            foreach (var canvas in hiddenCanvases) if (canvas) canvas.enabled = true;
            foreach (var listener in mutedListeners) if (listener) listener.enabled = true;
            foreach (var drawable in hiddenLive) if (drawable) drawable.forceRenderingOff = false;
            foreach (var fog in hiddenFog) if (fog) fog.SetActive(true);
            foreach (var controller in disabledEyeControllers) if (controller) controller.enabled = true;
            foreach (var state in savedEyeFeatures) if (state.Key) state.Key.SetActive(state.Value);
            disabledCameras.Clear();
            hiddenCanvases.Clear();
            mutedListeners.Clear();
            hiddenLive.Clear();
            hiddenFog.Clear();
            disabledEyeControllers.Clear();
            savedEyeFeatures.Clear();
        }

        void ApplyFrame()
        {
            var (a, b, fraction) = replay.At(replayTime);
            var map = Singleton<MapHandler>.Instance;
            if (map && map.segments != null)
            {
                bool hasSegment = a.Segment >= 0 && a.Segment < map.segments.Length && a.Segment < 32;
                if (hasSegment) MapSegmentIndex(map) = a.Segment;
                for (int i = 0; i < map.segments.Length && i < 32; i++)
                {
                    var segment = map.segments[i];
                    SetActive(segment.segmentParent, (a.SegmentMask & (1 << i)) != 0);
                    SetActive(segment.segmentCampfire, (a.CampMask & (1 << i)) != 0);
                    SetActive(segment.wallNext, hasSegment && i == a.Segment);
                    SetActive(segment.wallPrevious, hasSegment && i == a.Segment);
                }
                if (DayNightManager.instance && hasSegment &&
                    map.segments[a.Segment].dayNightProfile)
                {
                    var day = DayNightManager.instance;
                    day.currentProfile = day.newProfile = map.segments[a.Segment].dayNightProfile;
                }
            }
            if (DayNightManager.instance)
            {
                var day = DayNightManager.instance;
                day.timeOfDay = Mathf.Repeat(a.Day + Mathf.DeltaAngle(a.Day * 15, b.Day * 15) / 15 * fraction, 24);
                day.UpdateCycle();
            }
            if (mode == CameraMode.Recorded)
                SetCamera(PoseSample.Blend(a.Camera, b.Camera, fraction), Mathf.Lerp(a.Fov, b.Fov, fraction));
            else if (mode == CameraMode.Path && Keys.Count > 0)
            {
                CameraKey key = EvaluatePath(replayTime);
                SetCamera(key.Pose, key.Fov);
            }
            visuals.Show(a, b, fraction, camera.transform.position);
        }

        static void SetActive(GameObject obj, bool value)
        {
            if (obj && obj.activeSelf != value) obj.SetActive(value);
        }

        void SetCamera(PoseSample pose, float fov)
        {
            camera.transform.SetPositionAndRotation(pose.Position, pose.Rotation);
            camera.fieldOfView = fov;
        }

        void Seek(float value)
        {
            replayTime = Mathf.Clamp(value, 0, replay.Duration);
            playing = false;
        }

        void TogglePlayback()
        {
            if (!playing)
            {
                if (mode == CameraMode.Path && Keys.Count >= 2)
                {
                    if (replayTime < Keys[0].Time || replayTime >= Keys[Keys.Count - 1].Time) replayTime = Keys[0].Time;
                }
                else if (replayTime >= replay.Duration) replayTime = 0;
            }
            playing = !playing;
        }

        void SetMode(CameraMode newMode)
        {
            if (newMode != mode) ReleaseLook();
            mode = newMode;
            Vector3 eulers = camera.transform.eulerAngles;
            pitch = Mathf.DeltaAngle(0, eulers.x);
            yaw = eulers.y;
            manualFov = camera.fieldOfView;
        }

        void UnlockPointer()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        void ReleaseLook()
        {
            if (!lookHeld) return;
            lookHeld = false;
            lookMouse = null;
            UnlockPointer();
        }

        void OnApplicationFocus(bool focused)
        {
            if (!focused) ReleaseLook();
        }

        void FreeFlight()
        {
            var keys = Keyboard.current;
            if (!Application.isFocused || mode != CameraMode.Free || keys == null)
            {
                ReleaseLook();
                return;
            }

            var mouse = lookMouse ?? Mouse.current;
            if (mouse == null || !mouse.added || !mouse.rightButton.isPressed)
            {
                ReleaseLook();
            }
            else if (!lookHeld)
            {
                lookMouse = mouse;
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                lookHeld = true;
            }
            else
            {
                Vector2 delta = mouse.delta.ReadValue();
                if (delta != Vector2.zero)
                {
                    yaw += delta.x * .14f;
                    pitch = Mathf.Clamp(pitch - delta.y * .14f, -89, 89);
                    camera.transform.rotation = Quaternion.Euler(pitch, yaw, 0);
                }
                flightSpeed = Mathf.Clamp(flightSpeed * Mathf.Pow(1.18f, mouse.scroll.ReadValue().y / 120f), .5f, 160);
            }

            Vector3 direction = camera.transform.forward * Axis(keys.wKey.isPressed, keys.sKey.isPressed) +
                camera.transform.right * Axis(keys.dKey.isPressed, keys.aKey.isPressed) +
                Vector3.up * Axis(keys.eKey.isPressed, keys.qKey.isPressed);
            float boost = keys.leftShiftKey.isPressed ? 3 : keys.leftCtrlKey.isPressed ? .25f : 1;
            camera.transform.position += direction.normalized * (flightSpeed * boost * Mathf.Min(Time.unscaledDeltaTime, .1f));
        }

        static int Axis(bool positive, bool negative) => (positive ? 1 : 0) - (negative ? 1 : 0);

        void Message(string message)
        {
            status = message;
            statusUntil = Time.unscaledTime + 6;
        }

        void OnApplicationQuit() => FinishRecording();

        void OnDestroy()
        {
            SceneManager.activeSceneChanged -= SceneChanged;
            FinishRecording();
            if (!isolated) harmony?.UnpatchSelf();
        }
    }
}
