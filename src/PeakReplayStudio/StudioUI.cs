using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace PeakReplayStudio
{
    public sealed partial class Plugin
    {
        [Serializable]
        struct CameraKey
        {
            public float Time, Fov;
            public float X, Y, Z, Qx, Qy, Qz, Qw;

            [JsonIgnore]
            public Vector3 Position
            {
                get => new Vector3(X, Y, Z);
                set { X = value.x; Y = value.y; Z = value.z; }
            }

            [JsonIgnore]
            public Quaternion Rotation
            {
                get => new Quaternion(Qx, Qy, Qz, Qw);
                set { Qx = value.x; Qy = value.y; Qz = value.z; Qw = value.w; }
            }

            [JsonIgnore]
            public PoseSample Pose => new PoseSample { Position = Position, Rotation = Rotation, Scale = Vector3.one };
        }

        [Serializable]
        sealed class CameraPlan
        {
            public bool Linear;
            public List<CameraKey> Keys = new List<CameraKey>();
        }

        CameraPlan plan = new CameraPlan();
        List<CameraKey> Keys => plan.Keys;
        string PlanPath => replayPath + ".camera.json";
        int selectedKey = -1, hoveredKey = -1;
        Vector2 keyScroll;
        bool showKeys;
        bool exporting, cancelExport;
        Font interfaceFont;
        GUISkin interfaceSkin;
        GUIStyle panel, title, dim, clock, badge;
        Texture2D panelTexture;

        void LoadKeys()
        {
            plan = new CameraPlan();
            selectedKey = -1;
            showKeys = false;
            if (!File.Exists(PlanPath)) return;
            try
            {
                if (new FileInfo(PlanPath).Length > 1024 * 1024) throw new InvalidDataException("Camera plan is too large.");
                var loaded = JsonConvert.DeserializeObject<CameraPlan>(File.ReadAllText(PlanPath), new JsonSerializerSettings { MaxDepth = 8 });
                if (loaded?.Keys == null || loaded.Keys.Count > 1000) throw new InvalidDataException("Invalid camera plan.");
                loaded.Keys = loaded.Keys.Where(k => k.Time >= 0 && k.Time <= replay.Duration && k.Fov >= 15 && k.Fov <= 120)
                    .GroupBy(k => k.Time).Select(k => k.Last()).OrderBy(k => k.Time).ToList();
                plan = loaded;
            }
            catch (Exception e) { Logger.LogWarning(e); Message("镜头方案读取失败。"); }
        }

        void SaveKeys()
        {
            string temp = PlanPath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonConvert.SerializeObject(plan, Formatting.Indented));
                if (File.Exists(PlanPath)) File.Replace(temp, PlanPath, null);
                else File.Move(temp, PlanPath);
            }
            catch (Exception e) { Logger.LogWarning(e); Message("镜头方案写入失败。"); }
        }

        void AddKey()
        {
            if (Keys.Count >= 1000) return;
            float time = replayTime;
            int existing = Keys.FindIndex(k => Mathf.Abs(k.Time - time) < .035f);
            var key = new CameraKey
            {
                Time = time, Position = camera.transform.position, Rotation = camera.transform.rotation, Fov = camera.fieldOfView
            };
            if (existing >= 0) Keys[existing] = key;
            else
            {
                Keys.Add(key);
                Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
            }
            selectedKey = Keys.IndexOf(key);
            showKeys = true;
            SaveKeys();
        }

        CameraKey EvaluatePath(float time)
        {
            if (time <= Keys[0].Time) return Keys[0];
            int next = Keys.FindIndex(k => k.Time > time);
            if (next < 0) return Keys[Keys.Count - 1];
            int i = next - 1;
            var a = Keys[i];
            var b = Keys[next];
            float t = Mathf.InverseLerp(a.Time, b.Time, time);
            Vector3 position = Vector3.Lerp(a.Position, b.Position, t);
            if (!plan.Linear)
            {
                var before = Keys[Math.Max(0, i - 1)];
                var after = Keys[Math.Min(Keys.Count - 1, next + 1)];
                float duration = b.Time - a.Time;
                Vector3 m1 = (b.Position - before.Position) * (duration / (b.Time - before.Time));
                Vector3 m2 = (after.Position - a.Position) * (duration / (after.Time - a.Time));
                float t2 = t * t, t3 = t2 * t;
                position = (2 * t3 - 3 * t2 + 1) * a.Position + (t3 - 2 * t2 + t) * m1 +
                    (-2 * t3 + 3 * t2) * b.Position + (t3 - t2) * m2;
            }
            return new CameraKey
            { Time = time, Position = position, Rotation = Quaternion.Slerp(a.Rotation, b.Rotation, t), Fov = Mathf.Lerp(a.Fov, b.Fov, t) };
        }

        IEnumerator ExportVideo()
        {
            if (exporting || Keys.Count < 2 || Keys[Keys.Count - 1].Time - Keys[0].Time < .1f) yield break;
            string exportDir = Path.Combine(Path.GetDirectoryName(folder), "Exports");
            string output = Path.Combine(exportDir, Path.GetFileNameWithoutExtension(replayPath) + "-" +
                DateTime.Now.ToString("HHmmss-fff") + ".mp4");
            string partial = Path.ChangeExtension(output, ".partial.mp4");
            Process encoder = null;
            string error = null;
            try
            {
                Directory.CreateDirectory(exportDir);
                var info = new ProcessStartInfo
                {
                    FileName = ffmpegPath.Value,
                    Arguments = "-hide_banner -loglevel error -f image2pipe -framerate 30 -vcodec png -i pipe:0 " +
                        "-an -vf scale=trunc(iw/2)*2:trunc(ih/2)*2 -c:v libx264 -preset fast -crf 18 " +
                        "-pix_fmt yuv420p -movflags +faststart \"" + partial + "\"",
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true
                };
                encoder = Process.Start(info);
                if (encoder == null) throw new IOException("Unable to start FFmpeg.");
            }
            catch (Exception e) { Logger.LogWarning(e); error = "无法启动 FFmpeg，请在模组配置中填写其路径。"; }

            if (error != null) { Message(error); encoder?.Dispose(); yield break; }
            var diagnostics = encoder.StandardError.ReadToEndAsync();
            var input = encoder.StandardInput.BaseStream;
            bool previousBackground = Application.runInBackground;
            float previousTime = replayTime;
            var previousMode = mode;
            var previousCamera = PoseSample.Capture(camera.transform);
            float previousFov = camera.fieldOfView;
            Application.runInBackground = true;
            exporting = true;
            cancelExport = false;
            playing = false;
            mode = CameraMode.Path;
            float first = Keys[0].Time;
            float length = Keys[Keys.Count - 1].Time - first;
            int count = Mathf.CeilToInt(length * 30) + 1;
            int width = Screen.width, height = Screen.height;
            RenderTexture target = null;
            Texture2D picture = null;
            try
            {
                target = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
                picture = new Texture2D(width, height, TextureFormat.RGB24, false);
                var request = new UniversalRenderPipeline.SingleCameraRequest { destination = target };
                if (!RenderPipeline.SupportsRenderRequest(camera, request)) error = "当前渲染管线无法导出独立镜头。";
                for (int i = 0; i < count && !cancelExport && error == null; i++)
                {
                    replayTime = first + Mathf.Min(length, i / 30f);
                    yield return null;
                    if (cancelExport) break;
                    byte[] bytes = null;
                    var previousTarget = RenderTexture.active;
                    try
                    {
                        ApplyFrame();
                        RenderPipeline.SubmitRenderRequest(camera, request);
                        RenderTexture.active = target;
                        picture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                        bytes = picture.EncodeToPNG();
                    }
                    catch (Exception e) { Logger.LogWarning(e); error = "无法读取回放画面。"; }
                    finally { RenderTexture.active = previousTarget; }
                    if (bytes == null) break;
                    var written = Task.Run(() => input.Write(bytes, 0, bytes.Length));
                    while (!written.IsCompleted && !cancelExport) yield return null;
                    if (written.IsFaulted) { error = "FFmpeg 提前停止。"; break; }
                }
                if (!cancelExport && error == null)
                {
                    var finish = Task.Run(() => { input.Close(); encoder.WaitForExit(); });
                    while (!finish.IsCompleted && !cancelExport) yield return null;
                    if (!cancelExport)
                    {
                        if (finish.IsFaulted || encoder.ExitCode != 0)
                            error = "FFmpeg 导出失败，请查看 BepInEx 日志。";
                        else
                        {
                            try { File.Move(partial, output); }
                            catch (Exception e) { Logger.LogWarning(e); error = "无法保存导出的视频。"; }
                        }
                    }
                }
                if (diagnostics.Status == TaskStatus.RanToCompletion && !string.IsNullOrWhiteSpace(diagnostics.Result))
                    Logger.LogWarning(diagnostics.Result);
            }
            finally
            {
                if (picture) Destroy(picture);
                if (target) RenderTexture.ReleaseTemporary(target);
                try
                {
                    if (!encoder.HasExited) encoder.Kill();
                    encoder.Dispose();
                    if (File.Exists(partial)) File.Delete(partial);
                }
                catch (Exception e) { Logger.LogWarning(e); }
                exporting = false;
                Application.runInBackground = previousBackground;
                replayTime = previousTime;
                if (camera)
                {
                    SetCamera(previousCamera, previousFov);
                    SetMode(previousMode);
                }
            }
            if (error == null && !cancelExport) Logger.LogInfo("Exported MP4 " + output);
            Message(cancelExport ? "已取消视频导出。" : error ?? "MP4 已保存到 Exports 文件夹。");
        }

        void PrepareSkin()
        {
            if (interfaceSkin) { GUI.skin = interfaceSkin; return; }
            interfaceFont = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei UI", "Microsoft YaHei", "Arial" }, 16);
            interfaceSkin = Instantiate(GUI.skin);
            if (interfaceFont) interfaceSkin.font = interfaceFont;
            interfaceSkin.label.fontSize = 14;
            interfaceSkin.button.fontSize = 14;
            interfaceSkin.button.wordWrap = false;
            GUI.skin = interfaceSkin;
            panelTexture = new Texture2D(1, 1);
            panelTexture.SetPixel(0, 0, new Color(.051f, .075f, .095f, .94f));
            panelTexture.Apply();
            panel = new GUIStyle(GUI.skin.box);
            panel.normal.background = panelTexture;
            title = new GUIStyle(GUI.skin.label) { fontSize = 23, fontStyle = FontStyle.Bold };
            title.normal.textColor = new Color(.92f, .97f, 1);
            dim = new GUIStyle(GUI.skin.label) { fontSize = 13 };
            dim.normal.textColor = new Color(.68f, .79f, .83f);
            clock = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = false };
            badge = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold };
            badge.normal.textColor = new Color(1, .48f, .40f);
        }

        void OnGUI()
        {
            if (exporting) return;
            if (!loading && !inReplay && !libraryVisible && recorder == null && Time.unscaledTime >= statusUntil) return;
            var originalSkin = GUI.skin;
            PrepareSkin();
            if (recorder != null)
                GUI.Label(new Rect(18, 18, 235, 26), "●  正在录制   " + recordKey.Value, badge);
            if (Time.unscaledTime < statusUntil && !hudHidden)
                GUI.Label(new Rect(18, 44, Screen.width - 36, 30), status, title);
            if (loading)
            {
                var box = new Rect(Screen.width / 2f - 190, Screen.height / 2f - 32, 380, 64);
                GUI.Box(box, "", panel);
                GUI.Label(box, "正在准备离线回放   Esc 取消", clock);
            }
            else if (inReplay && !hudHidden) DrawViewer();
            else if (libraryVisible && !inReplay) DrawLibrary();
            GUI.skin = originalSkin;
        }

        void DrawLibrary()
        {
            float width = Mathf.Min(680, Screen.width - 48);
            float height = Mathf.Min(400, Screen.height - 80);
            var box = new Rect((Screen.width - width) / 2, (Screen.height - height) / 2, width, height);
            GUI.Box(box, "", panel);
            GUILayout.BeginArea(new Rect(box.x + 20, box.y + 15, width - 40, height - 30));
            GUILayout.BeginHorizontal();
            GUILayout.Label("PEAK 回放库", title);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("刷新", GUILayout.Width(58), GUILayout.Height(28))) RefreshLibrary();
            if (GUILayout.Button("关闭", GUILayout.Width(58), GUILayout.Height(28))) libraryVisible = false;
            GUILayout.EndHorizontal();
            string recordingStatus = autoRecord.Value ? "原版岛屿自动录制已开启" : "自动录制已关闭";
            GUILayout.Label(recordKey.Value + " 手动录制 · " + recordingStatus, dim);
            if (recordings.Length == 0) GUILayout.Label("还没有录像。进入关卡后录制一段，再回到这里。", dim);
            scroll = GUILayout.BeginScrollView(scroll);
            foreach (string path in recordings)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(Path.GetFileNameWithoutExtension(path), GUILayout.Height(29));
                if (GUILayout.Button("打开回放", GUILayout.Width(100), GUILayout.Height(28))) OpenReplay(path);
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        void DrawViewer()
        {
            float width = Mathf.Min(900, Screen.width - 32);
            float body = showKeys ? 248 : 145;
            var box = new Rect((Screen.width - width) / 2, Screen.height - body - 18, width, body);
            GUI.Box(box, "", panel);
            GUILayout.BeginArea(new Rect(box.x + 15, box.y + 9, width - 30, body - 18));
            GUILayout.BeginHorizontal();
            GUILayout.Label("PEAK 回放", title);
            GUILayout.FlexibleSpace();
            GUILayout.Label(FormatTime(replayTime) + " / " + FormatTime(replay.Duration), clock, GUILayout.Width(154));
            GUILayout.FlexibleSpace();
            bool returnToTitle = GUILayout.Button("返回主菜单", GUILayout.Width(99));
            GUILayout.EndHorizontal();
            GUILayout.Space(2);
            float target = GUILayout.HorizontalSlider(replayTime, 0, replay.Duration);
            Rect slider = GUILayoutUtility.GetLastRect();
            if (!Mathf.Approximately(target, replayTime)) Seek(target);
            if (Event.current.type == EventType.Repaint)
            {
                hoveredKey = -1;
                for (int i = 0; i < Keys.Count; i++)
                {
                    float x = Mathf.Lerp(slider.x + 3, slider.xMax - 3, Keys[i].Time / replay.Duration);
                    var mark = new Rect(x - 1, slider.yMax, 3, 5);
                    var color = GUI.color;
                    GUI.color = i == selectedKey ? Color.white : new Color(1, .70f, .32f);
                    GUI.DrawTexture(mark, Texture2D.whiteTexture);
                    GUI.color = color;
                    if (new Rect(x - 5, slider.yMax, 10, 9).Contains(Event.current.mousePosition)) hoveredKey = i;
                }
            }
            if (hoveredKey >= 0 && hoveredKey < Keys.Count && Event.current.type == EventType.MouseDown &&
                Event.current.mousePosition.y >= slider.yMax && Event.current.mousePosition.y <= slider.yMax + 9)
            {
                JumpToKey(hoveredKey);
                Event.current.Use();
            }
            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(playing ? "暂停" : "播放", GUILayout.Width(62))) TogglePlayback();
            if (GUILayout.Button(Speeds[speedIndex] + "×", GUILayout.Width(54))) speedIndex = (speedIndex + 1) % Speeds.Length;
            var buttonColor = GUI.backgroundColor;
            var activeColor = new Color(.50f, .86f, .95f);
            GUI.backgroundColor = mode == CameraMode.Free ? activeColor : buttonColor;
            if (GUILayout.Button("自由镜头", GUILayout.Width(82))) SetMode(CameraMode.Free);
            GUI.backgroundColor = mode == CameraMode.Recorded ? activeColor : buttonColor;
            if (GUILayout.Button("原始视角", GUILayout.Width(82))) SetMode(CameraMode.Recorded);
            GUI.backgroundColor = buttonColor;
            if (GUILayout.Button("加关键帧", GUILayout.Width(86))) AddKey();
            if (GUILayout.Button(showKeys ? "收起镜头" : "镜头编辑", GUILayout.Width(86))) showKeys = !showKeys;
            GUILayout.EndHorizontal();
            GUILayout.Label("WASD 飞行 · Q/E 升降 · 按住右键转向、滚轮调速 · ← → 跳转 · H 隐藏界面", dim);
            if (showKeys) DrawKeys();
            GUILayout.EndArea();
            if (returnToTitle) StartCoroutine(ReturnToTitle());
        }

        void DrawKeys()
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(plan.Linear ? "直线运镜" : "平滑运镜", GUILayout.Width(85)))
            { plan.Linear = !plan.Linear; SaveKeys(); }
            if (mode == CameraMode.Free)
            {
                GUILayout.Label("视野 " + Mathf.RoundToInt(manualFov) + "°", GUILayout.Width(65));
                float fov = GUILayout.HorizontalSlider(manualFov, 15, 120, GUILayout.Width(90));
                if (!Mathf.Approximately(fov, manualFov)) camera.fieldOfView = manualFov = fov;
            }
            GUI.enabled = Keys.Count >= 2;
            if (GUILayout.Button("预览运镜", GUILayout.Width(85)))
            {
                Seek(Keys[0].Time);
                SetMode(CameraMode.Path);
                playing = true;
            }
            if (GUILayout.Button("导出 MP4", GUILayout.Width(85))) StartCoroutine(ExportVideo());
            GUI.enabled = true;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            keyScroll = GUILayout.BeginScrollView(keyScroll);
            int remove = -1;
            for (int i = 0; i < Keys.Count; i++)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button((i == selectedKey ? "●  " : "") + FormatTime(Keys[i].Time), GUILayout.Width(110))) JumpToKey(i);
                GUILayout.Label($"视野 {Keys[i].Fov:F0}°", dim);
                if (GUILayout.Button("删除", GUILayout.Width(54))) remove = i;
                GUILayout.EndHorizontal();
            }
            if (remove >= 0) { Keys.RemoveAt(remove); selectedKey = -1; SaveKeys(); }
            GUILayout.EndScrollView();
        }

        void JumpToKey(int index)
        {
            selectedKey = index;
            var key = Keys[index];
            Seek(key.Time);
            SetCamera(key.Pose, key.Fov);
            SetMode(CameraMode.Free);
        }

        static string FormatTime(float value) => TimeSpan.FromSeconds(value).ToString(@"mm\:ss\.ff");
    }
}
