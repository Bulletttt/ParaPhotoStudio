// PhotoStudioPoseBridge.cs —— v1.1.0 本地回环桥接服务（127.0.0.1），承载离线/国内免翻墙照片与摄像头 3D 动捕网页，并支持一键直传与实时同步入游
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using BepInEx;
using UnityEngine;

namespace ParaPhotoStudio
{
    public static class PhotoStudioPoseBridge
    {
        private static readonly object SyncLock = new object();
        private static HttpListener _listener;
        private static Thread _worker;
        private static volatile bool _running;
        private static int _port;

        // 线程安全待应用队列（由后台 HTTP 线程写入，Unity 主线程消费）
        private static string _pendingPayload;
        private static bool _pendingIsLive;
        private static float _lastLiveApplyTime = -999f;
        private static float _lastLiveReceiveWall = -999f;
        private static bool _liveUndoPushed;

        // 摄像头实时同步定格与 3 秒倒计时控制（无需切回浏览器，游戏内按 F10 或点「3秒定格」即可解放双手！）
        public static volatile bool LivePaused = false;
        public static float LiveCountdownRemain = 0f;
        public static bool IsLiveStreamActive
        {
            get { return _running && (Time.unscaledTime - _lastLiveReceiveWall) < 3.0f; }
        }

        // 主线程快照供 /status 端点只读返回
        private static volatile bool _snapInPhotoMode;
        private static volatile string _snapTargetName = "";
        private static volatile string _snapLang = "zh";

        public static string LastError = "";
        public static bool IsRunning { get { return _running; } }
        public static int Port { get { return _port; } }

        public static string DataDirectory
        {
            get { return Path.Combine(Paths.PluginPath, "ParaPhotoStudio.data"); }
        }

        public static string ScannerHtmlPath
        {
            get { return Path.Combine(DataDirectory, "PoseScanner.html"); }
        }

        public static string ScannerAssetsDir
        {
            get { return Path.Combine(DataDirectory, "scanner"); }
        }

        public static void UpdateStatusSnapshot(bool inPhotoMode, string targetName, string langCode)
        {
            _snapInPhotoMode = inPhotoMode;
            _snapTargetName = targetName ?? "";
            _snapLang = langCode ?? "zh";
        }

        public static bool EnsureStarted()
        {
            lock (SyncLock)
            {
                if (_running && _listener != null && _listener.IsListening) return true;
                LastError = "";

                for (int p = 28475; p <= 28485; p++)
                {
                    HttpListener listener = null;
                    try
                    {
                        listener = new HttpListener();
                        listener.Prefixes.Add("http://127.0.0.1:" + p + "/");
                        listener.Start();
                        _listener = listener;
                        _port = p;
                        _running = true;
                        _worker = new Thread(ListenLoop);
                        _worker.IsBackground = true;
                        _worker.Name = "ParaPhotoStudio.PoseBridge";
                        _worker.Start();
                        PhotoStudioPlugin.LogBoth("[PoseBridge] Listening on http://127.0.0.1:" + p + "/");
                        return true;
                    }
                    catch (Exception ex)
                    {
                        try { if (listener != null) listener.Close(); } catch { }
                        LastError = ex.Message;
                    }
                }
                return false;
            }
        }

        public static void ToggleLivePause()
        {
            LiveCountdownRemain = 0f;
            LivePaused = !LivePaused;
            PhotoStudioPoseRig.SetNotice(LivePaused
                ? PhotoStudioI18n.T("rig_msg_live_paused")
                : PhotoStudioI18n.T("rig_msg_live_resumed"));
        }

        public static void StartLiveFreezeCountdown(float seconds)
        {
            LivePaused = false;
            LiveCountdownRemain = Mathf.Max(0.5f, seconds);
            PhotoStudioPoseRig.SetNotice(PhotoStudioI18n.T("rig_msg_live_timer"));
        }

        public static void UpdateLiveCountdown()
        {
            if (LiveCountdownRemain <= 0f) return;
            LiveCountdownRemain -= Time.unscaledDeltaTime;
            if (LiveCountdownRemain <= 0f)
            {
                LiveCountdownRemain = 0f;
                LivePaused = true;
                PhotoStudioPoseRig.SetNotice(PhotoStudioI18n.T("rig_msg_live_frozen"));
            }
        }

        public static void ResetSessionState()
        {
            lock (SyncLock)
            {
                _pendingPayload = null;
                _pendingIsLive = false;
                _liveUndoPushed = false;
                LivePaused = false;
                LiveCountdownRemain = 0f;
            }
        }

        public static void Stop()
        {
            lock (SyncLock)
            {
                _running = false;
                if (_listener != null)
                {
                    try { _listener.Stop(); } catch { }
                    try { _listener.Close(); } catch { }
                    _listener = null;
                }
                _pendingPayload = null;
                _pendingIsLive = false;
                _liveUndoPushed = false;
                LivePaused = false;
                LiveCountdownRemain = 0f;
            }
        }

        public static bool OpenScannerInBrowser()
        {
            try
            {
                if (!File.Exists(ScannerHtmlPath))
                {
                    string alt = Path.Combine(Paths.PluginPath, "PoseScanner.html");
                    if (!File.Exists(alt))
                    {
                        PhotoStudioPoseRig.SetNotice(PhotoStudioI18n.T("rig_msg_scanner_missing"));
                        PhotoStudioPlugin.LogBoth("[PoseBridge] Missing PoseScanner.html at: " + ScannerHtmlPath);
                        return false;
                    }
                }

                if (!EnsureStarted())
                {
                    PhotoStudioPoseRig.SetNotice(PhotoStudioI18n.T("rig_msg_bridge_err") + LastError);
                    return false;
                }

                string lang = PhotoStudioI18n.IsEn ? "en" : "zh";
                string url = "http://127.0.0.1:" + _port + "/?lang=" + lang;
                ProcessStartInfo psi = new ProcessStartInfo(url);
                psi.UseShellExecute = true;
                Process.Start(psi);
                PhotoStudioPoseRig.SetNotice(PhotoStudioI18n.T("rig_msg_scanner_opened"));
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                PhotoStudioPoseRig.SetNotice(PhotoStudioI18n.T("rig_msg_bridge_err") + ex.Message);
                return false;
            }
        }

        public static void TickMainThread(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi)
        {
            string payload = null;
            bool isLive = false;
            lock (SyncLock)
            {
                if (!string.IsNullOrEmpty(_pendingPayload))
                {
                    payload = _pendingPayload;
                    isLive = _pendingIsLive;
                    _pendingPayload = null;
                    _pendingIsLive = false;
                }
            }

            if (string.IsNullOrEmpty(payload)) return;
            if (isLive) _lastLiveReceiveWall = Time.unscaledTime;
            if (isLive && LivePaused) return;
            if (charGuid == 0UL || vis == null) return;

            bool pushUndo = true;
            if (isLive)
            {
                float now = Time.unscaledTime;
                if (_liveUndoPushed && (now - _lastLiveApplyTime) < 1.8f)
                    pushUndo = false;
                else
                    _liveUndoPushed = true;
                _lastLiveApplyTime = now;
            }
            else
            {
                _liveUndoPushed = false;
            }

            PhotoStudioPoseRig.ImportPayloadString(charGuid, vis, photoUi, payload, false, pushUndo, !isLive);
        }

        private static void ListenLoop()
        {
            while (_running)
            {
                HttpListener listener = _listener;
                if (listener == null || !listener.IsListening) break;

                HttpListenerContext ctx = null;
                try
                {
                    ctx = listener.GetContext();
                }
                catch
                {
                    if (!_running) break;
                    continue;
                }

                if (ctx != null)
                {
                    HttpListenerContext reqCtx = ctx;
                    ThreadPool.QueueUserWorkItem(delegate (object state)
                    {
                        try
                        {
                            HandleRequest(reqCtx);
                        }
                        catch
                        {
                            try { reqCtx.Response.StatusCode = 500; reqCtx.Response.Close(); } catch { }
                        }
                    });
                }
            }
        }

        private static void HandleRequest(HttpListenerContext ctx)
        {
            HttpListenerRequest req = ctx.Request;
            HttpListenerResponse res = ctx.Response;

            // 允许本地网页安全通信；禁用 Keep-Alive 彻底杜绝 Mono HttpListener 高频 30fps 长连接半关闭死锁！
            res.KeepAlive = false;
            res.Headers["Connection"] = "close";
            res.Headers["Access-Control-Allow-Origin"] = "*";
            res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
            res.Headers["Cache-Control"] = "no-store";

            if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            string path = (req.Url != null ? req.Url.AbsolutePath : "/") ?? "/";

            if (string.Equals(path, "/", StringComparison.Ordinal) ||
                string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/PoseScanner.html", StringComparison.OrdinalIgnoreCase))
            {
                string htmlFile = File.Exists(ScannerHtmlPath)
                    ? ScannerHtmlPath
                    : Path.Combine(Paths.PluginPath, "PoseScanner.html");
                if (!File.Exists(htmlFile))
                {
                    WriteText(res, 404, "text/plain; charset=utf-8", "PoseScanner.html not found in ParaPhotoStudio.data");
                    return;
                }
                byte[] bytes = File.ReadAllBytes(htmlFile);
                WriteBytes(res, 200, "text/html; charset=utf-8", bytes);
                return;
            }

            if (string.Equals(path, "/status", StringComparison.OrdinalIgnoreCase))
            {
                string json = "{\"ok\":true,\"inPhotoMode\":" + (_snapInPhotoMode ? "true" : "false")
                    + ",\"target\":\"" + EscapeJson(_snapTargetName)
                    + "\",\"lang\":\"" + EscapeJson(_snapLang)
                    + "\",\"livePaused\":" + BoolJson(LivePaused) + "}";
                WriteText(res, 200, "application/json; charset=utf-8", json);
                return;
            }

            if (string.Equals(path, "/assets-manifest", StringComparison.OrdinalIgnoreCase))
            {
                string dir = ScannerAssetsDir;
                string wasmDir = Path.Combine(dir, "wasm");
                bool hasBundle = File.Exists(Path.Combine(dir, "vision_bundle.mjs"));
                bool hasWasm = File.Exists(Path.Combine(wasmDir, "vision_wasm_internal.js"))
                            && File.Exists(Path.Combine(wasmDir, "vision_wasm_internal.wasm"));
                bool hasPoseHeavy = File.Exists(Path.Combine(dir, "pose_landmarker_heavy.task"));
                bool hasPoseFull = File.Exists(Path.Combine(dir, "pose_landmarker_full.task"));
                bool hasPoseLite = File.Exists(Path.Combine(dir, "pose_landmarker_lite.task"));
                bool hasHand = File.Exists(Path.Combine(dir, "hand_landmarker.task"));
                bool hasFace = File.Exists(Path.Combine(dir, "face_landmarker.task"));
                string json = "{\"hasBundle\":" + BoolJson(hasBundle)
                    + ",\"hasWasm\":" + BoolJson(hasWasm)
                    + ",\"hasPoseHeavy\":" + BoolJson(hasPoseHeavy)
                    + ",\"hasPoseFull\":" + BoolJson(hasPoseFull)
                    + ",\"hasPoseLite\":" + BoolJson(hasPoseLite)
                    + ",\"hasHand\":" + BoolJson(hasHand)
                    + ",\"hasFace\":" + BoolJson(hasFace) + "}";
                WriteText(res, 200, "application/json; charset=utf-8", json);
                return;
            }

            if (path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
            {
                ServeLocalAsset(res, path.Substring(8));
                return;
            }

            if (string.Equals(path, "/apply-pose", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                if (req.ContentLength64 > 512 * 1024)
                {
                    WriteText(res, 413, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"payload_too_large\"}");
                    return;
                }

                string body;
                using (StreamReader sr = new StreamReader(req.InputStream, Encoding.UTF8))
                {
                    body = sr.ReadToEnd();
                }

                if (string.IsNullOrEmpty(body))
                {
                    WriteText(res, 400, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"empty_body\"}");
                    return;
                }

                bool isLive = (req.Url != null && req.Url.Query != null && req.Url.Query.IndexOf("live=1", StringComparison.OrdinalIgnoreCase) >= 0);
                lock (SyncLock)
                {
                    _pendingPayload = body.Trim();
                    _pendingIsLive = isLive;
                }

                string resp = "{\"ok\":true,\"inPhotoMode\":" + (_snapInPhotoMode ? "true" : "false")
                    + ",\"target\":\"" + EscapeJson(_snapTargetName) + "\"}";
                WriteText(res, 200, "application/json; charset=utf-8", resp);
                return;
            }

            WriteText(res, 404, "text/plain; charset=utf-8", "Not Found");
        }

        private static void ServeLocalAsset(HttpListenerResponse res, string rel)
        {
            if (string.IsNullOrEmpty(rel) || rel.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                rel.IndexOf('\\') >= 0 || rel.IndexOf(':') >= 0)
            {
                WriteText(res, 400, "text/plain; charset=utf-8", "Invalid asset path");
                return;
            }

            string[] segs = rel.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0 || segs.Length > 2)
            {
                WriteText(res, 400, "text/plain; charset=utf-8", "Invalid asset path");
                return;
            }
            if (segs.Length == 2 && !string.Equals(segs[0], "wasm", StringComparison.OrdinalIgnoreCase))
            {
                WriteText(res, 403, "text/plain; charset=utf-8", "Forbidden");
                return;
            }

            string fullPath = segs.Length == 1
                ? Path.Combine(ScannerAssetsDir, segs[0])
                : Path.Combine(Path.Combine(ScannerAssetsDir, "wasm"), segs[1]);

            if (!File.Exists(fullPath))
            {
                WriteText(res, 404, "text/plain; charset=utf-8", "Asset not found");
                return;
            }

            string ext = Path.GetExtension(fullPath).ToLowerInvariant();
            string mime = "application/octet-stream";
            if (ext == ".mjs" || ext == ".js") mime = "application/javascript; charset=utf-8";
            else if (ext == ".wasm") mime = "application/wasm";
            else if (ext == ".json") mime = "application/json; charset=utf-8";

            res.Headers["Cache-Control"] = "public, max-age=86400";
            byte[] data = File.ReadAllBytes(fullPath);
            WriteBytes(res, 200, mime, data);
        }

        private static void WriteText(HttpListenerResponse res, int code, string contentType, string text)
        {
            WriteBytes(res, code, contentType, Encoding.UTF8.GetBytes(text ?? ""));
        }

        private static void WriteBytes(HttpListenerResponse res, int code, string contentType, byte[] bytes)
        {
            res.StatusCode = code;
            res.ContentType = contentType;
            res.ContentLength64 = bytes.Length;
            using (Stream os = res.OutputStream)
            {
                os.Write(bytes, 0, bytes.Length);
            }
            res.Close();
        }

        private static string BoolJson(bool v) { return v ? "true" : "false"; }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c >= 32) sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
