// UTK Wi-Fi MapHub — Native SteamVR Dashboard Overlay + Max-Optimized Continuous Space Calibration.
// Features:
//   - SteamVR Dashboard bottom-bar icon + 1280x800 laser-pointer interactive VR UI
//   - SteamVR Auto-Launch (.vrmanifest + IVRApplications.SetApplicationAutoLaunch)
//   - Tab 1: Max-Optimized Continuous Space Calibration (Hand-Eye SE(3) LM + Huber IRLS -> 01spacecalibrator IPC)
//   - Tab 2: Wi-Fi MapHub (One-click Pull -> Fusion -> Parallel Push, default-on fusion with Off toggle, PC Map Library)
//   - Tab 3: In-VR 8-Sector Room Calibration Guide

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Valve.VR;

namespace UtkVrOverlay
{
    static class HubApi
    {
        public const string Base = "http://127.0.0.1:19010";
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static Dictionary<string, object> Get(string path, int timeoutMs = 1500)
        {
            var req = (HttpWebRequest)WebRequest.Create(Base + path);
            req.Timeout = timeoutMs;
            req.Proxy = null;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
        }

        public static Dictionary<string, object> Post(string path, Dictionary<string, object> body, int timeoutMs = 4000)
        {
            var req = (HttpWebRequest)WebRequest.Create(Base + path);
            req.Method = "POST";
            req.Timeout = timeoutMs;
            req.Proxy = null;
            req.ContentType = "application/json";
            byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(body ?? new Dictionary<string, object>()));
            req.ContentLength = data.Length;
            using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
        }

        public static string Str(Dictionary<string, object> d, string k)
        {
            object v; return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : "";
        }
        public static bool Bool(Dictionary<string, object> d, string k)
        {
            object v; return d != null && d.TryGetValue(k, out v) && v is bool && (bool)v;
        }
        public static int Int(Dictionary<string, object> d, string k, int def = 0)
        {
            object v; if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToInt32(v); } catch { return def; }
        }
    }

    // Persistent Direct3D 11 BGRA8 GPU texture for 100% flicker-free SteamVR IVROverlay.SetOverlayTexture.
    // Eliminates the black-frame flicker caused by SetOverlayRaw reallocating staging textures on every update.
    sealed class D3D11OverlayTexture : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct D3D11_TEXTURE2D_DESC
        {
            public uint Width, Height, MipLevels, ArraySize, Format;
            public uint SampleCount, SampleQuality;
            public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
        }

        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(
            IntPtr pAdapter, int DriverType, IntPtr Software, uint Flags,
            IntPtr pFeatureLevels, uint FeatureLevels, uint SDKVersion,
            out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int CreateTexture2DFn(IntPtr device, ref D3D11_TEXTURE2D_DESC desc, IntPtr initData, out IntPtr ppTex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void UpdateSubresourceFn(IntPtr ctx, IntPtr dstRes, uint dstSub, IntPtr dstBox, IntPtr srcData, uint srcRowPitch, uint srcDepthPitch);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void FlushFn(IntPtr ctx);

        IntPtr device, context, texture;
        UpdateSubresourceFn updateSubresource;
        FlushFn flush;

        public IntPtr TexturePtr { get { return texture; } }
        public bool Ready { get { return device != IntPtr.Zero && context != IntPtr.Zero && texture != IntPtr.Zero; } }

        static T GetVTable<T>(IntPtr comObj, int slot) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(comObj);
            IntPtr fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fn, typeof(T)) as T;
        }

        public bool Init(int width, int height)
        {
            Dispose();
            uint fl;
            // D3D_DRIVER_TYPE_HARDWARE = 1, D3D11_SDK_VERSION = 7
            int hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out device, out fl, out context);
            if (hr != 0 || device == IntPtr.Zero || context == IntPtr.Zero) { Dispose(); return false; }

            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = 87,         // DXGI_FORMAT_B8G8R8A8_UNORM (matches GDI+ Format32bppArgb directly, zero byte-swap!)
                SampleCount = 1,
                SampleQuality = 0,
                Usage = 0,           // D3D11_USAGE_DEFAULT
                BindFlags = 8,       // D3D11_BIND_SHADER_RESOURCE
                CPUAccessFlags = 0,
                MiscFlags = 2        // D3D11_RESOURCE_MISC_SHARED (optimal for SteamVR vrcompositor)
            };
            var createTex = GetVTable<CreateTexture2DFn>(device, 5);
            hr = createTex(device, ref desc, IntPtr.Zero, out texture);
            if (hr != 0 || texture == IntPtr.Zero) { Dispose(); return false; }

            updateSubresource = GetVTable<UpdateSubresourceFn>(context, 48);
            flush = GetVTable<FlushFn>(context, 111);
            return true;
        }

        public void UploadBitmap(Bitmap bmp)
        {
            if (!Ready) return;
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                updateSubresource(context, texture, 0, IntPtr.Zero, data.Scan0, (uint)data.Stride, 0);
                flush(context);
            }
            finally { bmp.UnlockBits(data); }
        }

        static void SafeRelease(ref IntPtr p)
        {
            if (p != IntPtr.Zero)
            {
                try { GetVTable<ReleaseFn>(p, 2)(p); } catch { }
                p = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            SafeRelease(ref texture);
            SafeRelease(ref context);
            SafeRelease(ref device);
            updateSubresource = null;
            flush = null;
        }
    }

    class UiBtn
    {
        public Rectangle Rect;
        public string Id, Label;
        public Color Fill, Border, TextColor;
        public bool Enabled = true;
    }

    class OverlayApp
    {
        const string AppKey = "utk.wifi.maphub.overlay";
        const string OverlayKey = "utk.wifi.maphub.dashboard";
        const int W = 1280, H = 800;

        static readonly Color Bg = Color.FromArgb(32, 32, 32);           // #202020 WinUI 3 Dark Base
        static readonly Color Panel = Color.FromArgb(39, 39, 39);        // #272727 Layer Fill
        static readonly Color Surface = Color.FromArgb(53, 53, 53);      // #353535 Control Fill
        static readonly Color Inset = Color.FromArgb(43, 43, 43);        // #2B2B2B SettingsCard Fill
        static readonly Color Line = Color.FromArgb(62, 62, 62);         // #3E3E3E Hairline Stroke
        static readonly Color Text = Color.FromArgb(243, 243, 243);      // #F3F3F3 Primary Text
        static readonly Color Dim = Color.FromArgb(166, 166, 166);       // #A6A6A6 Secondary Text
        static readonly Color Ok = Color.FromArgb(108, 203, 95);         // #6CCB5F WinUI Success
        static readonly Color Warn = Color.FromArgb(245, 194, 66);       // #F5C242 WinUI Caution
        static readonly Color Bad = Color.FromArgb(255, 153, 164);       // #FF99A4 WinUI Critical
        static readonly Color Accent = Color.FromArgb(96, 205, 255);     // #60CDFF Win11 Accent Blue
        static readonly Color AccentInk = Color.FromArgb(0, 0, 0);       // Black on Win11 dark accent

        static readonly Font FTitle = new Font("Microsoft YaHei UI", 24f, FontStyle.Bold);
        static readonly Font FSec = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold);
        static readonly Font FNorm = new Font("Microsoft YaHei UI", 14f);
        static readonly Font FBold = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
        static readonly Font FSmall = new Font("Microsoft YaHei UI", 11.5f);
        static readonly Font FBigNum = new Font("Consolas", 22f, FontStyle.Bold);

        readonly ContinuousCalEngine cal = new ContinuousCalEngine();
        readonly BatchHandCalibrator batchCal = new BatchHandCalibrator(250);
        readonly SpaceCalIpcClient ipc = new SpaceCalIpcClient();
        readonly List<UiBtn> buttons = new List<UiBtn>();
        readonly Stopwatch clock = Stopwatch.StartNew();

        ulong overlayHandle, thumbHandle;
        bool running = true;
        int activeTab = 0; // 0=空间校准, 1=无线图枢, 2=房间扫描
        bool continuousEnabled = false; // 持续校准默认关闭
        bool handCalActive = false;     // 手柄 + UTK 一次校准流程进行中
        bool handCalSolving = false;    // 批量全局求解中
        double handCalStartAt = 0;      // 清零旧偏移后等待 0.2s 再采样
        bool handCalUseLeft = false;    // false=右手柄, true=左手柄
        int handCalTargetSamples = 250; // 150(快) / 250(标准) / 450(超高精度)
        double lastBatchLatencyMs = 0;
        bool fusionEnabled = true;      // 地图融合默认勾选
        bool autoLaunchEnabled = true;
        bool forceSolveNext;
        PointF hoverPt = new PointF(-1, -1);

        // OpenVR device discovery
        readonly List<uint> utkIds = new List<uint>();
        readonly Dictionary<uint, string> utkSerials = new Dictionary<uint, string>();
        uint leftCtrlId = OpenVR.k_unTrackedDeviceIndexInvalid;
        uint rightCtrlId = OpenVR.k_unTrackedDeviceIndexInvalid;
        uint refUtkId = OpenVR.k_unTrackedDeviceIndexInvalid;
        string preferredRefSerial = "";
        SE3 appliedWorldTransform = SE3.Identity;
        bool hasSavedProfile;
        bool hasAppliedTransform;
        readonly HashSet<uint> appliedTrackerIds = new HashSet<uint>();
        double lastApplyTime;
        double lastSaveTime;
        int appliedTrackerCount;

        // Hub API polled state
        Dictionary<string, object> hubDev;
        Dictionary<string, object> hubMb;
        readonly List<Dictionary<string, object>> pcMaps = new List<Dictionary<string, object>>();
        int selectedMapIdx;
        string toastMsg = "";
        double toastUntil;

        // Persistent D3D11 GPU texture (primary, 100% flicker-free) + RGBA fallback
        readonly Bitmap canvas = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        readonly D3D11OverlayTexture d3dTex = new D3D11OverlayTexture();
        readonly byte[] rgbaBufA = new byte[W * H * 4];
        readonly byte[] rgbaBufB = new byte[W * H * 4];
        GCHandle pinA, pinB;
        bool useBufA = true;
        string lastHoverBtnId = "";
        bool dirty = true;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetDllDirectory(string lpPathName);

        static void PrepareOpenVrDllPath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                baseDir,
                Path.Combine(baseDir, "..", "..", "05-Bridge-Driver", "external", "openvr", "bin", "win64"),
                @"C:\Program Files (x86)\Steam\steamapps\common\01spacecalibrator",
                @"C:\Program Files (x86)\Steam\steamapps\common\SteamVR\bin\win64",
            };
            foreach (string dir in candidates)
            {
                try
                {
                    string full = Path.GetFullPath(dir);
                    if (File.Exists(Path.Combine(full, "openvr_api.dll")))
                    {
                        SetDllDirectory(full);
                        return;
                    }
                }
                catch { }
            }
        }

        static string EnsureIconFile()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "utk_maphub_icon.png");
            using (var bmp = new Bitmap(256, 256, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                // High-brightness luminous blue-cyan backdrop so the icon pops clearly on SteamVR's dark dashboard bar
                var cardRc = new Rectangle(8, 8, 240, 240);
                using (var bg = new LinearGradientBrush(cardRc, Color.FromArgb(62, 168, 255), Color.FromArgb(24, 86, 178), 45f))
                using (var p = RoundedPath(cardRc, 48))
                {
                    g.FillPath(bg, p);
                    // Subtle top specular sheen for extra perceived luminance in VR
                    using (var sheen = new LinearGradientBrush(new Rectangle(8, 8, 240, 120), Color.FromArgb(72, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                        g.FillPath(sheen, p);
                    // Crisp bright cyan-white outer rim
                    using (var pen = new Pen(Color.FromArgb(220, 246, 255), 7f)) g.DrawPath(pen, p);
                }

                // Stylized UTK pentagon with soft luminous halo + pure-white foreground stroke
                PointF[] poly =
                {
                    new PointF(128, 44), new PointF(206, 112), new PointF(184, 200),
                    new PointF(72, 200), new PointF(50, 112)
                };
                using (var fill = new SolidBrush(Color.FromArgb(52, 10, 32, 72))) g.FillPolygon(fill, poly);
                using (var halo = new Pen(Color.FromArgb(110, 160, 245, 255), 18f)) { halo.LineJoin = LineJoin.Round; g.DrawPolygon(halo, poly); }
                using (var pen = new Pen(Color.White, 10f)) { pen.LineJoin = LineJoin.Round; g.DrawPolygon(pen, poly); }

                // Bright luminous dual-camera lenses with white specular catchlights
                using (var glow = new SolidBrush(Color.FromArgb(110, 130, 255, 205)))
                {
                    g.FillEllipse(glow, 78, 106, 42, 42);
                    g.FillEllipse(glow, 136, 106, 42, 42);
                }
                using (var b = new SolidBrush(Color.FromArgb(128, 255, 198)))
                {
                    g.FillEllipse(b, 84, 112, 30, 30);
                    g.FillEllipse(b, 142, 112, 30, 30);
                }
                using (var spec = new SolidBrush(Color.White))
                {
                    g.FillEllipse(spec, 91, 118, 9, 9);
                    g.FillEllipse(spec, 149, 118, 9, 9);
                }

                // High-contrast pure-white Wi-Fi arcs
                using (var pen = new Pen(Color.White, 8f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawArc(pen, 94, 152, 68, 34, 202, 136);
                    g.DrawArc(pen, 108, 166, 40, 20, 202, 136);
                }
                bmp.Save(path, ImageFormat.Png);
            }
            return path;
        }

        static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UTK Hub", "overlay.log");

        static void Log(string msg)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + msg + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        static string WriteManifestFile()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string manifestPath = Path.Combine(dir, "utk_maphub.vrmanifest");
            string exeName = Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName);
            string json =
                "{\n" +
                "  \"source\": \"builtin\",\n" +
                "  \"applications\": [{\n" +
                "    \"app_key\": \"" + AppKey + "\",\n" +
                "    \"launch_type\": \"binary\",\n" +
                "    \"binary_path_windows\": \"" + exeName + "\",\n" +
                "    \"is_dashboard_overlay\": true,\n" +
                "    \"strings\": {\n" +
                "      \"en_us\": {\n" +
                "        \"name\": \"UTK Wi-Fi MapHub\",\n" +
                "        \"description\": \"UTK Wi-Fi MapHub & Continuous Space Calibration\"\n" +
                "      },\n" +
                "      \"zh_cn\": {\n" +
                "        \"name\": \"UTK 无线图枢\",\n" +
                "        \"description\": \"UTK 无线地图融合、并发灌图与高精度持续校准\"\n" +
                "      }\n" +
                "    }\n" +
                "  }]\n" +
                "}\n";
            File.WriteAllText(manifestPath, json, new UTF8Encoding(false));
            return manifestPath;
        }

        public static int RegisterManifest(bool enableAutoLaunch)
        {
            PrepareOpenVrDllPath();
            EVRInitError err = EVRInitError.None;
            OpenVR.Init(ref err, EVRApplicationType.VRApplication_Utility);
            if (err != EVRInitError.None)
            {
                Console.WriteLine("OpenVR Init failed (is SteamVR installed?): " + err);
                return 2;
            }
            try
            {
                EnsureIconFile();
                string manifest = WriteManifestFile();
                var apps = OpenVR.Applications;
                if (apps == null) { Console.WriteLine("IVRApplications unavailable."); return 3; }
                var aerr = apps.AddApplicationManifest(manifest, false);
                Console.WriteLine("AddApplicationManifest: " + aerr + " (" + manifest + ")");
                var lerr = apps.SetApplicationAutoLaunch(AppKey, enableAutoLaunch);
                Console.WriteLine("SetApplicationAutoLaunch(" + enableAutoLaunch + "): " + lerr);
                return aerr == EVRApplicationError.None ? 0 : 1;
            }
            finally { OpenVR.Shutdown(); }
        }

        public static int RunSelfTest()
        {
            Console.WriteLine("=== UTK Continuous Space Calibration Algorithm Self-Test ===");
            var rng = new Random(20261209);
            SE3 trueWorld = new SE3(Quat.Exp(new Vec3(0.08, 1.25, -0.05)), new Vec3(0.42, -0.18, 0.77));
            SE3 trueMount = new SE3(Quat.Exp(new Vec3(0.35, -0.62, 0.21)), new Vec3(0.02, 0.09, -0.06));
            SE3 trueWorldInv = trueWorld.Inverse();

            var engine = new ContinuousCalEngine();
            var sw = Stopwatch.StartNew();
            int outliers = 0;
            const double contLag = 0.025; // 25 ms Wi-Fi latency
            for (int i = 0; i < 320; i++)
            {
                double t = i * 0.05; // 20 Hz head movement
                Func<double, SE3> hmdAt = (tt) => new SE3(
                    Quat.Exp(new Vec3(0.45 * Math.Sin(tt * 0.9), 1.3 * Math.Sin(tt * 0.65), 0.30 * Math.Cos(tt * 1.1))),
                    new Vec3(0.55 * Math.Cos(tt * 0.7), 1.45 + 0.18 * Math.Sin(tt * 0.95), 0.45 * Math.Sin(tt * 0.55))
                );
                SE3 refPose = hmdAt(t);
                SE3 tgtPose = trueWorldInv * hmdAt(t - contLag) * trueMount;

                // Add realistic 1.5 mm / 0.15 deg Gaussian-like noise, plus 15% severe 25 cm / 15 deg outliers
                bool isOutlier = (i % 7 == 3);
                double posSigma = isOutlier ? 0.25 : 0.0015;
                double rotSigma = isOutlier ? 0.25 : 0.0025;
                if (isOutlier) outliers++;
                Vec3 dp = new Vec3((rng.NextDouble() - 0.5) * 2 * posSigma, (rng.NextDouble() - 0.5) * 2 * posSigma, (rng.NextDouble() - 0.5) * 2 * posSigma);
                Vec3 dr = new Vec3((rng.NextDouble() - 0.5) * 2 * rotSigma, (rng.NextDouble() - 0.5) * 2 * rotSigma, (rng.NextDouble() - 0.5) * 2 * rotSigma);
                SE3 noisyTgt = new SE3(Quat.Exp(dr) * tgtPose.R, tgtPose.T + dp);
                engine.Feed(refPose, noisyTgt, t, i == 319);
            }
            sw.Stop();
            double errPosMm = (engine.WorldTransform.T - trueWorld.T).Norm() * 1000.0;
            double errRotDeg = Quat.AngleDeg(engine.WorldTransform.R, trueWorld.R);
            double errMountMm = (engine.MountTransform.T - trueMount.T).Norm() * 1000.0;
            Console.WriteLine("Samples: " + engine.SampleCount + " / " + ContinuousCalEngine.MaxSamples + " (inliers=" + engine.InlierCount + ", with " + outliers + " severe 25cm outliers, est lag=" + engine.EstimatedLatencyMs.ToString("F1") + "ms)");
            Console.WriteLine("World Pos Error : " + errPosMm.ToString("F2") + " mm");
            Console.WriteLine("World Rot Error : " + errRotDeg.ToString("F3") + " deg");
            Console.WriteLine("Mount Pos Error : " + errMountMm.ToString("F2") + " mm");
            Console.WriteLine("Solver RMS      : " + engine.RmsPosMm.ToString("F2") + " mm / " + engine.RmsRotDeg.ToString("F3") + " deg");
            Console.WriteLine("Total Wall Time : " + sw.ElapsedMilliseconds + " ms");
            bool ok = engine.HasValidSolution && errPosMm < 5.0 && errRotDeg < 0.35;
            Console.WriteLine("SELF_TEST (Continuous): " + (ok ? "PASS" : "FAIL"));

            // Test 2: BatchHandCalibrator with 250 samples + 35 ms Wi-Fi latency + 15% 25 cm outliers
            var batch = new BatchHandCalibrator(250);
            var sw2 = Stopwatch.StartNew();
            const double trueLatency = 0.035; // 35 ms UTK Wi-Fi lag
            for (int f = 0; f < 600; f++)
            {
                double t = f * (1.0 / 60.0);
                Func<double, SE3> refAt = (tt) => new SE3(
                    Quat.Exp(new Vec3(0.55 * Math.Sin(tt * 1.4), 1.25 * Math.Sin(tt * 0.9), 0.35 * Math.Cos(tt * 1.7))),
                    new Vec3(0.35 * Math.Cos(tt * 1.1), 1.2 + 0.22 * Math.Sin(tt * 1.5), 0.30 * Math.Sin(tt * 0.8))
                );
                SE3 rNow = refAt(t);
                // UTK lags controller by 35 ms
                SE3 tNow = trueWorldInv * refAt(t - trueLatency) * trueMount;
                bool isOut = (f % 15 == 7);
                double ps = isOut ? 0.25 : 0.0015, rs = isOut ? 0.20 : 0.002;
                Vec3 dp = new Vec3((rng.NextDouble() - 0.5) * 2 * ps, (rng.NextDouble() - 0.5) * 2 * ps, (rng.NextDouble() - 0.5) * 2 * ps);
                Vec3 dr = new Vec3((rng.NextDouble() - 0.5) * 2 * rs, (rng.NextDouble() - 0.5) * 2 * rs, (rng.NextDouble() - 0.5) * 2 * rs);
                SE3 noisyT = new SE3(Quat.Exp(dr) * tNow.R, tNow.T + dp);
                if (batch.FeedFrame(rNow, noisyT, t)) break;
            }
            SE3 bw, bm;
            bool bSolved = batch.Solve(out bw, out bm);
            sw2.Stop();
            double bPosMm = (bw.T - trueWorld.T).Norm() * 1000.0;
            double bRotDeg = Quat.AngleDeg(bw.R, trueWorld.R);
            Console.WriteLine("\n=== BatchHandCalibrator Self-Test (250 samples + 35ms Wi-Fi lag + outliers) ===");
            Console.WriteLine("Collected: " + batch.CollectedCount + " | Inliers: " + batch.InlierCount + " | Est Latency: " + batch.EstimatedLatencyMs.ToString("F1") + " ms");
            Console.WriteLine("World Pos Error : " + bPosMm.ToString("F2") + " mm");
            Console.WriteLine("World Rot Error : " + bRotDeg.ToString("F3") + " deg");
            Console.WriteLine("Solver RMS      : " + batch.RmsPosMm.ToString("F2") + " mm / " + batch.RmsRotDeg.ToString("F3") + " deg");
            Console.WriteLine("Batch Solve Time: " + sw2.ElapsedMilliseconds + " ms");
            bool ok2 = bSolved && bPosMm < 3.0 && bRotDeg < 0.25 && Math.Abs(batch.EstimatedLatencyMs - 35.0) < 6.0;
            Console.WriteLine("SELF_TEST (Batch): " + (ok2 ? "PASS" : "FAIL"));

            // Test 3: Verify D3D11 persistent GPU texture creation + upload + flush
            bool ok3 = false;
            using (var d3d = new D3D11OverlayTexture())
            using (var bmp = new Bitmap(256, 256, PixelFormat.Format32bppArgb))
            {
                if (d3d.Init(256, 256))
                {
                    d3d.UploadBitmap(bmp);
                    ok3 = d3d.Ready;
                }
            }
            Console.WriteLine("SELF_TEST (D3D11 GPU Texture): " + (ok3 ? "PASS" : "FAIL"));
            return (ok && ok2 && ok3) ? 0 : 1;
        }

        public int RunOverlay()
        {
            bool createdNew;
            using (var singleInstance = new Mutex(true, "Local\\UTK_WiFi_MapHub_VrOverlay", out createdNew))
            {
                if (!createdNew)
                {
                    Console.WriteLine("UtkVrOverlay is already running.");
                    return 0;
                }
                return RunOverlayCore();
            }
        }

        int RunOverlayCore()
        {
            Log("UtkVrOverlay starting (PID=" + Process.GetCurrentProcess().Id + ")");
            PrepareOpenVrDllPath();
            EVRInitError err = EVRInitError.None;
            // Retry OpenVR.Init during SteamVR cold boot (up to 15 seconds)
            for (int attempt = 0; attempt < 15; attempt++)
            {
                err = EVRInitError.None;
                OpenVR.Init(ref err, EVRApplicationType.VRApplication_Overlay);
                if (err == EVRInitError.None) break;
                Log("OpenVR.Init attempt " + (attempt + 1) + " failed: " + err);
                Thread.Sleep(1000);
            }
            if (err != EVRInitError.None)
            {
                Log("OpenVR Init permanently failed: " + err);
                Console.WriteLine("SteamVR 未运行或 OpenVR 初始化失败: " + err);
                return 2;
            }
            try
            {
                string iconPath = EnsureIconFile();
                string manifest = WriteManifestFile();
                if (OpenVR.Applications != null)
                {
                    OpenVR.Applications.AddApplicationManifest(manifest, false);
                    autoLaunchEnabled = OpenVR.Applications.GetApplicationAutoLaunch(AppKey);
                }

                CVROverlay ov = null;
                EVROverlayError oerr = EVROverlayError.UnknownOverlay;
                // Retry CreateDashboardOverlay while vrdashboard/vrcompositor finishes booting
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    ov = OpenVR.Overlay;
                    if (ov != null)
                    {
                        oerr = ov.CreateDashboardOverlay(OverlayKey, "UTK 无线图枢", ref overlayHandle, ref thumbHandle);
                        if (oerr == EVROverlayError.None) break;
                    }
                    Log("CreateDashboardOverlay attempt " + (attempt + 1) + " failed: " + oerr);
                    Thread.Sleep(500);
                }
                if (ov == null || oerr != EVROverlayError.None)
                {
                    Log("CreateDashboardOverlay permanently failed: " + oerr);
                    Console.WriteLine("CreateDashboardOverlay failed: " + oerr);
                    return 4;
                }

                ov.SetOverlayWidthInMeters(overlayHandle, 2.6f);
                ov.SetOverlayInputMethod(overlayHandle, VROverlayInputMethod.Mouse);
                var scale = new HmdVector2_t { v0 = W, v1 = H };
                ov.SetOverlayMouseScale(overlayHandle, ref scale);
                var bounds = new VRTextureBounds_t { uMin = 0f, vMin = 0f, uMax = 1f, vMax = 1f };
                ov.SetOverlayTextureBounds(overlayHandle, ref bounds);
                ov.SetOverlayFromFile(thumbHandle, iconPath);
                bool d3dOk = d3dTex.Init(W, H);
                Log("Dashboard overlay created (handle=" + overlayHandle + ", d3d11=" + d3dOk + ")");

                // Load saved space calibration profile as standby only (NEVER auto-overwrite active driver on open -> zero jump!)
                SE3 savedW, savedM;
                if (SpaceCalProfileStore.TryLoad(out preferredRefSerial, out savedW, out savedM))
                {
                    cal.LoadProfile(savedW, savedM);
                    appliedWorldTransform = savedW;
                    hasSavedProfile = true;
                }

                // Pre-discover devices & push initial frame immediately so SteamVR Dashboard never opens an empty overlay!
                try
                {
                    DiscoverDevices();
                    RenderUi(clock.Elapsed.TotalSeconds);
                    PushCanvasToOverlay(ov);
                    dirty = false;
                }
                catch (Exception ex)
                {
                    Log("Initial frame render failed: " + ex);
                }

                // Start background hub poller thread
                new Thread(HubPollLoop) { IsBackground = true }.Start();

                var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
                double lastRedraw = 0, lastScan = 0;

                while (running)
                {
                    double now = clock.Elapsed.TotalSeconds;

                    // 1. Poll OpenVR system events (Quit)
                    var sysEv = new VREvent_t();
                    uint evSize = (uint)Marshal.SizeOf(typeof(VREvent_t));
                    while (OpenVR.System.PollNextEvent(ref sysEv, evSize))
                    {
                        if ((EVREventType)sysEv.eventType == EVREventType.VREvent_Quit)
                        {
                            OpenVR.System.AcknowledgeQuit_Exiting();
                            running = false;
                            break;
                        }
                    }
                    if (!running) break;

                    // 2. Discover UTK devices periodically (only apply to newly connected trackers when active)
                    if (now - lastScan > 1.5)
                    {
                        lastScan = now;
                        DiscoverDevices();
                        if (hasAppliedTransform) ApplyTransformToAllUtks(now, false);
                    }

                    // 3. Space Calibration step (skip pose polling completely when idle to save CPU!)
                    if (handCalActive || continuousEnabled)
                    {
                        OpenVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseRawAndUncalibrated, 0f, poses);
                        StepContinuousCalibration(poses, now);
                    }

                    // 4. Poll Overlay mouse/laser events (only mark dirty when hovered button actually changes!)
                    var ovEv = new VREvent_t();
                    while (ov.PollNextOverlayEvent(overlayHandle, ref ovEv, evSize))
                    {
                        var et = (EVREventType)ovEv.eventType;
                        if (et == EVREventType.VREvent_MouseMove)
                        {
                            hoverPt = new PointF(ovEv.data.mouse.x, H - ovEv.data.mouse.y);
                            string hid = FindHoverButtonId(hoverPt);
                            if (hid != lastHoverBtnId)
                            {
                                lastHoverBtnId = hid;
                                dirty = true;
                            }
                        }
                        else if (et == EVREventType.VREvent_MouseButtonDown)
                        {
                            hoverPt = new PointF(ovEv.data.mouse.x, H - ovEv.data.mouse.y);
                            HandleClick(hoverPt.X, hoverPt.Y);
                            dirty = true;
                        }
                    }

                    // 5. Render dashboard UI only when visible, throttled to prevent flicker
                    double minInterval = handCalActive ? 0.12 : 0.10;
                    bool periodicRefresh = (now - lastRedraw > (handCalActive ? 0.25 : 1.0));
                    if (ov.IsOverlayVisible(overlayHandle) && ((dirty && now - lastRedraw >= minInterval) || periodicRefresh))
                    {
                        try
                        {
                            RenderUi(now);
                            PushCanvasToOverlay(ov);
                        }
                        catch (Exception ex)
                        {
                            Log("Render/Push frame exception: " + ex);
                        }
                        lastRedraw = now;
                        dirty = false;
                    }

                    Thread.Sleep((handCalActive || continuousEnabled) ? 16 : 33);
                }
                return 0;
            }
            finally
            {
                d3dTex.Dispose();
                if (pinA.IsAllocated) pinA.Free();
                if (pinB.IsAllocated) pinB.Free();
                ipc.Dispose();
                OpenVR.Shutdown();
            }
        }

        void DiscoverDevices()
        {
            utkIds.Clear();
            utkSerials.Clear();
            var sys = OpenVR.System;
            leftCtrlId = sys.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.LeftHand);
            rightCtrlId = sys.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.RightHand);
            // Fallback: scan GenericController if roles not assigned yet
            for (uint i = 1; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
            {
                if (!sys.IsTrackedDeviceConnected(i)) continue;
                var cls = sys.GetTrackedDeviceClass(i);
                if (cls == ETrackedDeviceClass.Controller)
                {
                    if (rightCtrlId == OpenVR.k_unTrackedDeviceIndexInvalid && i != leftCtrlId) rightCtrlId = i;
                    else if (leftCtrlId == OpenVR.k_unTrackedDeviceIndexInvalid && i != rightCtrlId) leftCtrlId = i;
                    continue;
                }
                if (cls != ETrackedDeviceClass.GenericTracker) continue;
                string sn = GetProp(sys, i, ETrackedDeviceProperty.Prop_SerialNumber_String);
                utkIds.Add(i);
                utkSerials[i] = sn.Length > 0 ? sn : ("Tracker #" + i);
            }
            if (refUtkId == OpenVR.k_unTrackedDeviceIndexInvalid || !utkIds.Contains(refUtkId))
            {
                uint match = OpenVR.k_unTrackedDeviceIndexInvalid;
                if (preferredRefSerial.Length > 0)
                    foreach (uint id in utkIds) if (utkSerials[id] == preferredRefSerial) { match = id; break; }
                refUtkId = match != OpenVR.k_unTrackedDeviceIndexInvalid ? match : (utkIds.Count > 0 ? utkIds[0] : OpenVR.k_unTrackedDeviceIndexInvalid);
            }
        }

        static string GetProp(CVRSystem sys, uint id, ETrackedDeviceProperty prop)
        {
            var sb = new StringBuilder(256);
            var err = ETrackedPropertyError.TrackedProp_Success;
            sys.GetStringTrackedDeviceProperty(id, prop, sb, (uint)sb.Capacity, ref err);
            return err == ETrackedPropertyError.TrackedProp_Success ? sb.ToString() : "";
        }

        static SE3 FromOpenVrPose(HmdMatrix34_t m)
        {
            Quat q = Quat.FromMatrix34(m.m0, m.m1, m.m2, m.m4, m.m5, m.m6, m.m8, m.m9, m.m10);
            return new SE3(q, new Vec3(m.m3, m.m7, m.m11));
        }

        void StepContinuousCalibration(TrackedDevicePose_t[] poses, double now)
        {
            if (handCalSolving) return;
            if ((!handCalActive && !continuousEnabled) || refUtkId == OpenVR.k_unTrackedDeviceIndexInvalid) return;

            if (handCalActive)
            {
                if (now < handCalStartAt) return; // wait for driver identity reset to settle
                uint cid = handCalUseLeft ? leftCtrlId : rightCtrlId;
                if (cid == OpenVR.k_unTrackedDeviceIndexInvalid || cid >= poses.Length) return;
                var ctrl = poses[cid];
                var trk = poses[refUtkId];
                if (!ctrl.bDeviceIsConnected || !ctrl.bPoseIsValid || !trk.bDeviceIsConnected || !trk.bPoseIsValid)
                    return;
                // Because we cleared SpaceCal transform on refUtkId before starting, trk is 100% raw UTK pose!
                SE3 refPose = FromOpenVrPose(ctrl.mDeviceToAbsoluteTracking);
                SE3 rawTgtPose = FromOpenVrPose(trk.mDeviceToAbsoluteTracking);
                bool doneCollecting = batchCal.FeedFrame(refPose, rawTgtPose, now);
                if (batchCal.CollectedCount % 5 == 0 || doneCollecting) dirty = true;

                if (doneCollecting)
                {
                    handCalActive = false;
                    handCalSolving = true;
                    Toast("已收满 " + batchCal.CollectedCount + " 个样本，正在全局优化与延迟对齐…");
                    uint capturedRefId = refUtkId;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        SE3 solvedW, solvedM;
                        bool ok = batchCal.Solve(out solvedW, out solvedM);
                        handCalSolving = false;
                        if (ok)
                        {
                            cal.LoadProfile(solvedW, solvedM);
                            appliedWorldTransform = solvedW;
                            hasSavedProfile = true;
                            hasAppliedTransform = true;
                            lastBatchLatencyMs = batchCal.EstimatedLatencyMs;
                            ApplyTransformToAllUtks(clock.Elapsed.TotalSeconds + 1.0, true);
                            string sn = utkSerials.ContainsKey(capturedRefId) ? utkSerials[capturedRefId] : "";
                            SpaceCalProfileStore.Save(sn, solvedW, solvedM);
                            try { Console.Beep(1320, 120); Console.Beep(1760, 180); } catch { }
                            Toast("手柄校准完成！误差 " + batchCal.RmsPosMm.ToString("F1") + " mm / " + batchCal.RmsRotDeg.ToString("F2") + "° · 延迟补偿 " + batchCal.EstimatedLatencyMs.ToString("F0") + "ms");
                        }
                        else
                        {
                            // Restore previous transform if we had one
                            if (cal.HasValidSolution)
                            {
                                appliedWorldTransform = cal.WorldTransform;
                                hasAppliedTransform = true;
                                ApplyTransformToAllUtks(clock.Elapsed.TotalSeconds + 1.0, true);
                            }
                            try { Console.Beep(440, 220); } catch { }
                            Toast("校准未收敛（请贴紧手柄并加大 8 字转动幅度后重试）");
                        }
                        dirty = true;
                    });
                }
                return;
            }

            // Optional Continuous Calibration (HMD + head-mounted UTK, OFF by default)
            var hmd = poses[OpenVR.k_unTrackedDeviceIndex_Hmd];
            var ctrk = poses[refUtkId];
            if (!hmd.bDeviceIsConnected || !hmd.bPoseIsValid || !ctrk.bDeviceIsConnected || !ctrk.bPoseIsValid)
            {
                cal.NotifyTrackingInvalid(now);
                return;
            }
            SE3 hmdPose = FromOpenVrPose(hmd.mDeviceToAbsoluteTracking);
            SE3 trackedPose = FromOpenVrPose(ctrk.mDeviceToAbsoluteTracking);
            SE3 rawTargetPose = hasAppliedTransform ? (appliedWorldTransform.Inverse() * trackedPose) : trackedPose;

            bool force = forceSolveNext;
            forceSolveNext = false;
            if (cal.Feed(hmdPose, rawTargetPose, now, force))
            {
                appliedWorldTransform = cal.WorldTransform;
                hasSavedProfile = true;
                hasAppliedTransform = true;
                ApplyTransformToAllUtks(now, true);
                if (now - lastSaveTime > 10.0 || force)
                {
                    lastSaveTime = now;
                    string sn = utkSerials.ContainsKey(refUtkId) ? utkSerials[refUtkId] : "";
                    SpaceCalProfileStore.Save(sn, cal.WorldTransform, cal.MountTransform);
                }
                dirty = true;
            }
        }

        void ApplyTransformToAllUtks(double now, bool forceAll = false)
        {
            if (!forceAll && now - lastApplyTime < 0.05) return;
            if (forceAll) appliedTrackerIds.Clear();
            bool anyToSend = false;
            foreach (uint id in utkIds)
                if (forceAll || !appliedTrackerIds.Contains(id)) { anyToSend = true; break; }
            if (!anyToSend)
            {
                appliedTrackerCount = appliedTrackerIds.Count;
                return;
            }
            lastApplyTime = now;
            foreach (uint id in utkIds)
            {
                if (!forceAll && appliedTrackerIds.Contains(id)) continue;
                if (ipc.SetDeviceTransform(id, hasAppliedTransform, appliedWorldTransform, 1.0))
                    appliedTrackerIds.Add(id);
            }
            appliedTrackerCount = appliedTrackerIds.Count;
        }

        void HubPollLoop()
        {
            while (running)
            {
                try
                {
                    hubDev = HubApi.Get("/api/devices", 1200);
                    hubMb = HubApi.Get("/api/mapbuild", 1200);
                    var m = HubApi.Get("/api/pc-maps", 1500);
                    if (m != null && HubApi.Bool(m, "ok"))
                    {
                        var arr = m["maps"] as ArrayList;
                        lock (pcMaps)
                        {
                            pcMaps.Clear();
                            if (arr != null)
                                foreach (var o in arr)
                                    if (o is Dictionary<string, object>) pcMaps.Add((Dictionary<string, object>)o);
                            if (selectedMapIdx >= pcMaps.Count) selectedMapIdx = Math.Max(0, pcMaps.Count - 1);
                        }
                    }
                    if (activeTab != 0) dirty = true;
                }
                catch { }
                Thread.Sleep(800);
            }
        }

        void Toast(string msg)
        {
            toastMsg = msg;
            toastUntil = clock.Elapsed.TotalSeconds + 4.0;
            dirty = true;
        }

        static bool StopConflictingSpaceCalibrator()
        {
            var procs = Process.GetProcessesByName("SpaceCalibrator");
            if (procs.Length == 0) return false;
            foreach (var p in procs)
            {
                try { p.Kill(); p.WaitForExit(1500); } catch { }
            }
            return true;
        }

        void HandleClick(float x, float y)
        {
            foreach (var b in buttons)
            {
                if (!b.Enabled || !b.Rect.Contains((int)x, (int)y)) continue;
                switch (b.Id)
                {
                    case "tab0": activeTab = 0; break;
                    case "tab1": activeTab = 1; break;
                    case "tab2": activeTab = 2; break;
                    case "hand_left":
                        handCalUseLeft = true;
                        Toast("已选择：左手柄 + UTK 校准");
                        break;
                    case "hand_right":
                        handCalUseLeft = false;
                        Toast("已选择：右手柄 + UTK 校准");
                        break;
                    case "hand_samples_cycle":
                        handCalTargetSamples = handCalTargetSamples == 150 ? 250 : handCalTargetSamples == 250 ? 450 : 150;
                        Toast("采样档位：" + handCalTargetSamples + " 点");
                        break;
                    case "hand_start":
                        if (handCalActive)
                        {
                            handCalActive = false;
                            if (cal.HasValidSolution)
                            {
                                appliedWorldTransform = cal.WorldTransform;
                                hasAppliedTransform = true;
                                ApplyTransformToAllUtks(clock.Elapsed.TotalSeconds + 1.0, true);
                            }
                            Toast("已取消手柄校准");
                        }
                        else if (!handCalSolving)
                        {
                            uint cid = handCalUseLeft ? leftCtrlId : rightCtrlId;
                            if (cid == OpenVR.k_unTrackedDeviceIndexInvalid)
                            {
                                Toast("未检测到" + (handCalUseLeft ? "左" : "右") + "手柄，请先唤醒手柄");
                            }
                            else if (refUtkId == OpenVR.k_unTrackedDeviceIndexInvalid)
                            {
                                Toast("未检测到 UTK 追踪器，请先开机连接");
                            }
                            else
                            {
                                continuousEnabled = false;
                                if (StopConflictingSpaceCalibrator())
                                {
                                    ipc.Disconnect();
                                    Thread.Sleep(150);
                                }
                                // Critical: clear any prior SpaceCal transform on refUtkId so we capture 100% raw poses
                                ipc.SetDeviceTransform(refUtkId, false, SE3.Identity, 1.0);
                                hasAppliedTransform = false;
                                appliedTrackerIds.Clear();
                                batchCal.Start(handCalTargetSamples);
                                handCalStartAt = clock.Elapsed.TotalSeconds + 0.30;
                                handCalActive = true;
                                try { Console.Beep(880, 100); } catch { }
                                Toast("已接管驱动，请把 UTK 紧贴" + (handCalUseLeft ? "左" : "右") + "手柄缓慢画 8 字（目标 " + handCalTargetSamples + " 点）…");
                            }
                        }
                        break;
                    case "cal_toggle":
                        if (handCalActive) handCalActive = false;
                        continuousEnabled = !continuousEnabled;
                        if (continuousEnabled)
                        {
                            if (StopConflictingSpaceCalibrator()) { ipc.Disconnect(); Thread.Sleep(150); }
                            cal.Reset(true);
                        }
                        Toast(continuousEnabled ? "已接管驱动并开启持续校准（头显绑定 UTK）" : "已关闭持续校准（保持当前校准偏移）");
                        break;
                    case "cal_snap":
                        forceSolveNext = true;
                        Toast("已请求立即重新锁定校准");
                        break;
                    case "cal_apply_saved":
                        if (hasSavedProfile && cal.HasValidSolution)
                        {
                            if (StopConflictingSpaceCalibrator()) { ipc.Disconnect(); Thread.Sleep(150); }
                            appliedWorldTransform = cal.WorldTransform;
                            hasAppliedTransform = true;
                            ApplyTransformToAllUtks(clock.Elapsed.TotalSeconds + 1.0, true);
                            Toast("已应用上次保存的空间校准偏移（共 " + appliedTrackerCount + " 台）");
                        }
                        else Toast("暂无已保存的校准配置");
                        break;
                    case "cal_reset":
                        handCalActive = false;
                        continuousEnabled = false;
                        cal.Reset(false);
                        hasAppliedTransform = false;
                        appliedTrackerIds.Clear();
                        appliedTrackerCount = 0;
                        appliedWorldTransform = SE3.Identity;
                        foreach (uint id in utkIds) ipc.SetDeviceTransform(id, false, SE3.Identity, 1.0);
                        Toast("已重置校准并清除偏移");
                        break;
                    case "cal_ref_next":
                        if (utkIds.Count > 0)
                        {
                            int idx = utkIds.IndexOf(refUtkId);
                            refUtkId = utkIds[(idx + 1) % utkIds.Count];
                            preferredRefSerial = utkSerials[refUtkId];
                            cal.Reset(true);
                            Toast("参考追踪器已切换为 " + preferredRefSerial);
                        }
                        break;
                    case "autolaunch":
                        if (OpenVR.Applications != null)
                        {
                            autoLaunchEnabled = !autoLaunchEnabled;
                            OpenVR.Applications.SetApplicationAutoLaunch(AppKey, autoLaunchEnabled);
                            Toast(autoLaunchEnabled ? "已开启随 SteamVR 自动启动" : "已关闭随 SteamVR 自动启动");
                        }
                        break;
                    case "hub_fusion_toggle":
                        fusionEnabled = !fusionEnabled;
                        Toast(fusionEnabled ? "已开启多台地图融合" : "已关闭多台地图融合（直接分发单图）");
                        break;
                    case "hub_evolve":
                        PostHubAsync("/api/pc-maps/evolve", new Dictionary<string, object> { { "fusion", fusionEnabled } }, "已启动一键更新地图");
                        break;
                    case "hub_pull":
                        PostHubAsync("/api/pc-maps/pull", null, "已启动 Wi-Fi 并发拉图备份");
                        break;
                    case "hub_push":
                        lock (pcMaps)
                        {
                            if (selectedMapIdx >= 0 && selectedMapIdx < pcMaps.Count)
                            {
                                string p = HubApi.Str(pcMaps[selectedMapIdx], "path");
                                PostHubAsync("/api/pc-maps/push", new Dictionary<string, object> { { "mapDir", p }, { "target", "all" } }, "已开始 Wi-Fi 并发灌图");
                            }
                        }
                        break;
                    case "hub_cancel":
                        PostHubAsync("/api/pc-maps/cancel", null, "已请求取消任务");
                        break;
                    case "map_prev":
                        lock (pcMaps) { if (pcMaps.Count > 0) selectedMapIdx = (selectedMapIdx - 1 + pcMaps.Count) % pcMaps.Count; }
                        break;
                    case "map_next":
                        lock (pcMaps) { if (pcMaps.Count > 0) selectedMapIdx = (selectedMapIdx + 1) % pcMaps.Count; }
                        break;
                    case "scan_cancel":
                        PostHubAsync("/api/mapbuild/cancel", null, "已取消房间扫描");
                        break;
                }
                break;
            }
        }

        void PostHubAsync(string path, Dictionary<string, object> body, string okMsg)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var r = HubApi.Post(path, body);
                    if (r != null && r.ContainsKey("ok") && !HubApi.Bool(r, "ok")) Toast("失败：" + HubApi.Str(r, "error"));
                    else Toast(okMsg);
                }
                catch (Exception ex) { Toast("连接 UTK Hub 后台失败：" + ex.Message); }
            });
        }

        void AddBtn(Graphics g, string id, string label, Rectangle rc, Color fill, Color textColor, bool enabled = true)
        {
            bool hov = enabled && rc.Contains((int)hoverPt.X, (int)hoverPt.Y);
            Color f = !enabled ? Inset : hov ? ControlPaintLight(fill) : fill;
            Color b = fill == Accent ? Accent : Line;
            FillCard(g, rc, f, b, 10);
            DrawCentered(g, label, FBold, enabled ? textColor : Dim, rc);
            buttons.Add(new UiBtn { Id = id, Label = label, Rect = rc, Fill = fill, Border = b, TextColor = textColor, Enabled = enabled });
        }

        static Color ControlPaintLight(Color c)
        {
            return Color.FromArgb(Math.Min(255, c.R + 22), Math.Min(255, c.G + 22), Math.Min(255, c.B + 22));
        }

        void RenderUi(double now)
        {
            buttons.Clear();
            using (var g = Graphics.FromImage(canvas))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Bg);

                // Top Header Bar
                FillCard(g, new Rectangle(20, 16, W - 40, 76), Panel, Line, 14);
                g.DrawString("UTK 无线图枢", FTitle, new SolidBrush(Text), 42, 32);
                g.DrawString("SteamVR 控制台 · 手柄校准与无线图枢", FSmall, new SolidBrush(Dim), 268, 44);

                AddBtn(g, "tab0", "空间校准", new Rectangle(640, 30, 150, 48), activeTab == 0 ? Accent : Surface, activeTab == 0 ? AccentInk : Text);
                AddBtn(g, "tab1", "无线图枢", new Rectangle(802, 30, 150, 48), activeTab == 1 ? Accent : Surface, activeTab == 1 ? AccentInk : Text);
                AddBtn(g, "tab2", "房间扫描", new Rectangle(964, 30, 140, 48), activeTab == 2 ? Accent : Surface, activeTab == 2 ? AccentInk : Text);
                AddBtn(g, "autolaunch", autoLaunchEnabled ? "自启:开" : "自启:关", new Rectangle(1116, 30, 124, 48), autoLaunchEnabled ? Color.FromArgb(26, 68, 52) : Surface, autoLaunchEnabled ? Ok : Dim);

                if (activeTab == 0) RenderCalibrationTab(g);
                else if (activeTab == 1) RenderMapHubTab(g);
                else RenderScanTab(g);

                // Toast bar at bottom
                if (toastMsg.Length > 0 && now < toastUntil)
                {
                    FillCard(g, new Rectangle(20, H - 56, W - 40, 40), Color.FromArgb(28, 54, 82), Accent, 10);
                    g.DrawString(toastMsg, FNorm, new SolidBrush(Text), 38, H - 48);
                }
            }
        }

        void RenderCalibrationTab(Graphics g)
        {
            // Left card: WaveHub-style Left/Right Controller + UTK Guided Calibration + Optional Continuous Cal (OFF by default)
            FillCard(g, new Rectangle(20, 110, 600, 610), Panel, Line, 14);
            g.DrawString("手柄 + 追踪器 快速校准（WaveHub 风格）", FSec, new SolidBrush(Text), 42, 130);

            // Row 1: Choose Left or Right Controller
            bool hasL = leftCtrlId != OpenVR.k_unTrackedDeviceIndexInvalid;
            bool hasR = rightCtrlId != OpenVR.k_unTrackedDeviceIndexInvalid;
            AddBtn(g, "hand_left", hasL ? (handCalUseLeft ? "● 左手柄 (已选)" : "左手柄") : "左手柄 (未连)",
                new Rectangle(42, 174, 270, 50), handCalUseLeft ? Accent : Surface, handCalUseLeft ? AccentInk : Text, !handCalActive);
            AddBtn(g, "hand_right", hasR ? (!handCalUseLeft ? "● 右手柄 (已选)" : "右手柄") : "右手柄 (未连)",
                new Rectangle(328, 174, 270, 50), !handCalUseLeft ? Accent : Surface, !handCalUseLeft ? AccentInk : Text, !handCalActive);

            // Row 2: Choose UTK Tracker
            string refSn = (refUtkId != OpenVR.k_unTrackedDeviceIndexInvalid && utkSerials.ContainsKey(refUtkId)) ? utkSerials[refUtkId] : "未检测到 UTK";
            FillCard(g, new Rectangle(42, 238, 556, 68), Inset, Line, 10);
            g.DrawString("用于校准的 UTK 追踪器（共检测到 " + utkIds.Count + " 台）", FSmall, new SolidBrush(Dim), 58, 246);
            g.DrawString(refSn, FBold, new SolidBrush(Text), 58, 272);
            AddBtn(g, "cal_ref_next", "切换 UTK", new Rectangle(470, 250, 112, 44), Surface, Text, utkIds.Count > 1 && !handCalActive);

            // Row 3: Big Primary Button + Precision Mode Selector (150 / 250 / 450 samples)
            string modeName = handCalTargetSamples == 150 ? "快速 150点" : handCalTargetSamples == 250 ? "标准 250点" : "高精 450点";
            string handBtnTxt = handCalSolving
                ? "正在全局优化与延迟对齐…"
                : handCalActive
                ? ("采集中 (" + batchCal.CollectedCount + "/" + handCalTargetSamples + ") · 点此取消")
                : ("开始 " + (handCalUseLeft ? "左手柄" : "右手柄") + " + UTK 8字校准");
            AddBtn(g, "hand_start", handBtnTxt, new Rectangle(42, 322, 412, 62),
                handCalActive ? Color.FromArgb(88, 56, 24) : Accent, handCalActive ? Warn : AccentInk, !handCalSolving);
            AddBtn(g, "hand_samples_cycle", modeName, new Rectangle(466, 322, 132, 62), Surface, Text, !handCalActive && !handCalSolving);

            // Progress bar during hand calibration
            FillCard(g, new Rectangle(42, 396, 556, 16), Inset, Line, 6);
            int pct = handCalActive ? Math.Min(100, batchCal.CollectedCount * 100 / Math.Max(1, handCalTargetSamples))
                : handCalSolving ? 100 : (cal.HasValidSolution ? 100 : 0);
            if (pct > 0)
            {
                int pw = Math.Max(14, 556 * pct / 100);
                FillCard(g, new Rectangle(42, 396, pw, 16), handCalActive ? Warn : Ok, handCalActive ? Warn : Ok, 6);
            }

            // Row 4: Optional SpaceCalibrator Continuous Calibration (OFF by default!)
            FillCard(g, new Rectangle(42, 430, 556, 134), Inset, Line, 10);
            g.DrawString("可选：SpaceCalibrator 持续校准（默认关闭 · 需头显绑 UTK）", FSmall, new SolidBrush(Dim), 58, 442);
            AddBtn(g, "cal_toggle", continuousEnabled ? "☑ 持续校准：已开启" : "☐ 持续校准：已关闭",
                new Rectangle(58, 472, 240, 48), continuousEnabled ? Color.FromArgb(26, 68, 52) : Surface, continuousEnabled ? Ok : Text, !handCalActive);
            AddBtn(g, "cal_apply_saved", "应用上次校准", new Rectangle(308, 472, 146, 48), Surface, hasSavedProfile ? Accent : Dim, hasSavedProfile && !handCalActive);
            AddBtn(g, "cal_reset", "重置偏移", new Rectangle(464, 472, 118, 48), Inset, Bad);
            string ipcStr = ipc.Connected
                ? "01spacecalibrator 驱动已连接 (v" + ipc.DriverVersion + ") · 已同步 " + appliedTrackerCount + "/" + utkIds.Count + " 台"
                : "等待连接 01spacecalibrator 驱动…";
            g.DrawString(ipcStr, FSmall, new SolidBrush(ipc.Connected ? Ok : Warn), 58, 530);

            // Status hint
            string statusLine = handCalSolving
                ? "正在全局求解 12 自由度变换并自动补偿 Wi-Fi 延迟…"
                : handCalActive
                ? ("请将 UTK 紧贴" + (handCalUseLeft ? "左" : "右") + "手柄缓慢画 8 字… 覆盖角 " + batchCal.MaxAngleSpanDeg.ToString("F0") + "°")
                : cal.StatusText;
            g.DrawString(statusLine, FNorm, new SolidBrush(handCalActive || handCalSolving ? Warn : cal.HasValidSolution ? Ok : Dim), 44, 584);
            g.DrawString("采满后一次性全局优化（自动补偿 Wi-Fi 延迟），采样期间零偏移干扰。", FSmall, new SolidBrush(Dim), 44, 622);

            // Right card: Live Precision Telemetry
            FillCard(g, new Rectangle(640, 110, 620, 610), Panel, Line, 14);
            g.DrawString("实时精度与空间变换", FSec, new SolidBrush(Text), 662, 132);

            double dispRmsP = batchCal.RmsPosMm > 0 ? batchCal.RmsPosMm : cal.RmsPosMm;
            double dispRmsR = batchCal.RmsRotDeg > 0 ? batchCal.RmsRotDeg : cal.RmsRotDeg;
            DrawMetricBox(g, new Rectangle(662, 184, 280, 120), "位置残差 RMS", cal.HasValidSolution ? dispRmsP.ToString("F1") + " mm" : "--", dispRmsP < 10 ? Ok : Warn);
            DrawMetricBox(g, new Rectangle(958, 184, 280, 120), "姿态残差 RMS", cal.HasValidSolution ? dispRmsR.ToString("F2") + "°" : "--", dispRmsR < 1.0 ? Ok : Warn);
            DrawMetricBox(g, new Rectangle(662, 320, 280, 120), "采集样本进度", handCalActive ? (batchCal.CollectedCount + " / " + handCalTargetSamples) : (batchCal.InlierCount > 0 ? (batchCal.InlierCount + " 内点") : (cal.SampleCount + " / " + ContinuousCalEngine.MaxSamples)), Accent);
            double dispLagMs = continuousEnabled && cal.EstimatedLatencyMs != 0 ? cal.EstimatedLatencyMs : lastBatchLatencyMs;
            DrawMetricBox(g, new Rectangle(958, 320, 280, 120), "Wi-Fi 延迟补偿", dispLagMs != 0 ? (dispLagMs.ToString("+0;-0") + " ms") : (batchCal.MaxAngleSpanDeg.ToString("F0") + "°"), Ok);

            var wt = cal.WorldTransform;
            var eul = wt.R.ToEulerDeg();
            FillCard(g, new Rectangle(662, 460, 576, 236), Inset, Line, 10);
            g.DrawString("世界空间变换 (UTK SLAM → SteamVR Playspace)", FSmall, new SolidBrush(Dim), 680, 476);
            g.DrawString(string.Format("平移 (cm):  X = {0:+0.0;-0.0}   Y = {1:+0.0;-0.0}   Z = {2:+0.0;-0.0}", wt.T.X * 100, wt.T.Y * 100, wt.T.Z * 100), FBold, new SolidBrush(Text), 680, 518);
            g.DrawString(string.Format("旋转 (°) :  Yaw = {0:+0.00;-0.00}   Pitch = {1:+0.00;-0.00}   Roll = {2:+0.00;-0.00}", eul.X, eul.Y, eul.Z), FBold, new SolidBrush(Text), 680, 562);
            var mt = cal.MountTransform;
            g.DrawString(string.Format("贴合/安装偏移 (cm):  ({0:+0.0}, {1:+0.0}, {2:+0.0})", mt.T.X * 100, mt.T.Y * 100, mt.T.Z * 100), FSmall, new SolidBrush(Dim), 680, 616);
            g.DrawString("配置自动保存至 %LOCALAPPDATA%\\UTK Hub\\space_cal_profile.json", FSmall, new SolidBrush(Dim), 680, 650);
        }

        void RenderMapHubTab(Graphics g)
        {
            bool busy = false;
            string jobText = "就绪：点击下方按钮即可在 VR 内完成 Wi-Fi 并发拉图、融合与灌回。";
            int pct = 0;
            int online = 0, ready = 0;
            if (hubDev != null)
            {
                object jv;
                var job = hubDev.TryGetValue("pcMapJob", out jv) ? jv as Dictionary<string, object> : null;
                if (job != null)
                {
                    busy = HubApi.Bool(job, "active");
                    if (HubApi.Str(job, "text").Length > 0) jobText = HubApi.Str(job, "text");
                    pct = HubApi.Int(job, "percent", 0);
                }
                var arr = hubDev.ContainsKey("devices") ? hubDev["devices"] as ArrayList : null;
                if (arr != null)
                {
                    foreach (var o in arr)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        if (HubApi.Str(d, "track") != "nodata") online++;
                        if (HubApi.Bool(d, "positionValid")) ready++;
                    }
                }
            }

            // Card 1: One-click map update + default-on fusion with off button
            FillCard(g, new Rectangle(20, 110, W - 40, 260), Panel, Line, 14);
            g.DrawString("一键 Wi-Fi 地图更新（当前 " + ready + " / " + online + " 台定位就绪）", FSec, new SolidBrush(Text), 42, 130);

            string mainLbl = fusionEnabled ? "一键拉取、融合并并发灌回全部设备" : "一键同步全部设备（不融合）";
            AddBtn(g, "hub_evolve", mainLbl, new Rectangle(42, 180, 540, 62), Accent, AccentInk, !busy && ready >= 1);
            AddBtn(g, "hub_fusion_toggle", fusionEnabled ? "☑ 多台地图融合：已开启（点此关闭）" : "☐ 多台地图融合：已关闭（点此开启）",
                new Rectangle(602, 180, 460, 62), fusionEnabled ? Color.FromArgb(26, 68, 52) : Surface, fusionEnabled ? Ok : Warn, !busy);
            AddBtn(g, "hub_cancel", "取消任务", new Rectangle(1080, 180, 156, 62), Inset, Bad, busy);

            g.DrawString(jobText, FNorm, new SolidBrush(busy ? Accent : Text), 42, 266);
            FillCard(g, new Rectangle(42, 312, W - 84, 22), Inset, Line, 8);
            if (pct > 0)
            {
                int pw = Math.Max(16, (W - 84) * Math.Min(100, pct) / 100);
                FillCard(g, new Rectangle(42, 312, pw, 22), Accent, Accent, 8);
            }

            // Card 2: PC Map Library
            FillCard(g, new Rectangle(20, 390, W - 40, 330), Panel, Line, 14);
            g.DrawString("电脑地图库（免重扫 · 最多 10 台同时 Wi-Fi 灌图）", FSec, new SolidBrush(Text), 42, 412);
            string curMapLabel = "暂无本地地图（请先拉取备份）";
            lock (pcMaps) { if (selectedMapIdx >= 0 && selectedMapIdx < pcMaps.Count) curMapLabel = HubApi.Str(pcMaps[selectedMapIdx], "label"); }
            FillCard(g, new Rectangle(42, 466, 920, 60), Inset, Line, 10);
            g.DrawString(curMapLabel, FBold, new SolidBrush(Text), 60, 484);
            AddBtn(g, "map_prev", "◀ 上一张", new Rectangle(980, 466, 120, 60), Surface, Text, pcMaps.Count > 1);
            AddBtn(g, "map_next", "下一张 ▶", new Rectangle(1116, 466, 120, 60), Surface, Text, pcMaps.Count > 1);

            AddBtn(g, "hub_push", "Wi-Fi 并发灌入全部在线设备", new Rectangle(42, 554, 420, 64), Accent, AccentInk, !busy && online >= 1 && pcMaps.Count > 0);
            AddBtn(g, "hub_pull", "仅 Wi-Fi 并发拉取备份", new Rectangle(484, 554, 340, 64), Surface, Text, !busy && ready >= 1);

            g.DrawString("提示：UTK Hub 后台需运行在 127.0.0.1:19010（启动 UTK-Hub.exe 即可自动拉起）。", FSmall, new SolidBrush(Dim), 42, 650);
        }

        void RenderScanTab(Graphics g)
        {
            FillCard(g, new Rectangle(20, 110, W - 40, 610), Panel, Line, 14);
            g.DrawString("头显内 8 区房间扫描进度", FSec, new SolidBrush(Text), 42, 132);
            string stage = hubMb != null ? HubApi.Str(hubMb, "stage") : "";
            int area = hubMb != null ? HubApi.Int(hubMb, "area", -1) : -1;
            int marks = hubMb != null ? HubApi.Int(hubMb, "marks", 0) : 0;
            string sayText = hubMb != null && HubApi.Str(hubMb, "text").Length > 0 ? HubApi.Str(hubMb, "text") : "换新房间时在 UTK Hub 启动扫描后，此处会同步显示大号 8 区引导格子。";
            bool active = hubMb != null && HubApi.Bool(hubMb, "active");

            FillCard(g, new Rectangle(42, 184, 960, 64), Inset, Line, 10);
            g.DrawString(sayText, FBold, new SolidBrush(Text), 60, 204);
            AddBtn(g, "scan_cancel", "取消扫描", new Rectangle(1022, 184, 214, 64), Inset, Bad, active);

            string[] names = { "低 · 前", "低 · 右", "低 · 后", "低 · 左", "高 · 前", "高 · 右", "高 · 后", "高 · 左" };
            for (int i = 0; i < 8; i++)
            {
                int col = i % 4, row = i / 4;
                var rc = new Rectangle(42 + col * 304, 276 + row * 212, 286, 194);
                bool done = area > i || stage == "saving" || stage == "done";
                bool now = area == i && (stage == "scan" || stage == "turn");
                FillCard(g, rc, now ? Color.FromArgb(32, 60, 92) : Inset, now ? Accent : done ? Ok : Line, 12);
                g.DrawString(names[i], FBold, new SolidBrush(now ? Text : done ? Ok : Dim), rc.X + 18, rc.Y + 14);
                string prog = done ? "完成 (8/8)" : now ? (marks + " / 8") : "等待";
                DrawCentered(g, prog, FBigNum, done ? Ok : now ? Accent : Dim, new Rectangle(rc.X, rc.Y + 56, rc.Width, 110));
            }
        }

        void DrawMetricBox(Graphics g, Rectangle rc, string title, string val, Color valColor)
        {
            FillCard(g, rc, Inset, Line, 10);
            g.DrawString(title, FSmall, new SolidBrush(Dim), rc.X + 18, rc.Y + 16);
            g.DrawString(val, FBigNum, new SolidBrush(valColor), rc.X + 18, rc.Y + 54);
        }

        string FindHoverButtonId(PointF pt)
        {
            foreach (var b in buttons)
                if (b.Enabled && b.Rect.Contains((int)pt.X, (int)pt.Y)) return b.Id;
            return "";
        }

        void PushCanvasToOverlay(CVROverlay ov)
        {
            if (d3dTex.Ready)
            {
                // Zero-flicker persistent Direct3D 11 GPU texture path (no staging texture reallocation!)
                d3dTex.UploadBitmap(canvas);
                var vrTex = new Texture_t
                {
                    handle = d3dTex.TexturePtr,
                    eType = ETextureType.DirectX,
                    eColorSpace = EColorSpace.Gamma
                };
                var terr = ov.SetOverlayTexture(overlayHandle, ref vrTex);
                if (terr == EVROverlayError.None) return;
                Log("SetOverlayTexture(D3D11) returned " + terr + " -> falling back to SetOverlayRaw");
                d3dTex.Dispose();
            }

            // Fallback: double-buffered SetOverlayRaw (lazy-allocate pinned buffers)
            if (!pinA.IsAllocated) pinA = GCHandle.Alloc(rgbaBufA, GCHandleType.Pinned);
            if (!pinB.IsAllocated) pinB = GCHandle.Alloc(rgbaBufB, GCHandleType.Pinned);
            byte[] dst = useBufA ? rgbaBufA : rgbaBufB;
            IntPtr ptr = useBufA ? pinA.AddrOfPinnedObject() : pinB.AddrOfPinnedObject();
            useBufA = !useBufA;

            var data = canvas.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int total = W * H * 4;
                Marshal.Copy(data.Scan0, dst, 0, total);
                for (int i = 0; i < total; i += 4)
                {
                    byte b = dst[i];
                    dst[i] = dst[i + 2];
                    dst[i + 2] = b;
                }
            }
            finally { canvas.UnlockBits(data); }

            var rerr = ov.SetOverlayRaw(overlayHandle, ptr, W, H, 4);
            if (rerr != EVROverlayError.None) Log("SetOverlayRaw returned " + rerr);
        }

        static GraphicsPath RoundedPath(Rectangle r, int rad)
        {
            var p = new GraphicsPath();
            int d = rad * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static void FillCard(Graphics g, Rectangle r, Color fill, Color border, int rad)
        {
            using (var p = RoundedPath(r, rad))
            using (var b = new SolidBrush(fill))
            using (var pen = new Pen(border, 1.5f))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
        }

        static void DrawCentered(Graphics g, string text, Font f, Color c, Rectangle rc)
        {
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var b = new SolidBrush(c))
                g.DrawString(text, f, b, rc, sf);
        }

        [STAThread]
        static int Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log("UNHANDLED EXCEPTION: " + e.ExceptionObject);
            };
            if (args.Length > 0)
            {
                string cmd = args[0].ToLowerInvariant();
                if (cmd == "--selftest") return RunSelfTest();
                if (cmd == "--register") return RegisterManifest(true);
                if (cmd == "--unregister") return RegisterManifest(false);
            }
            try
            {
                return new OverlayApp().RunOverlay();
            }
            catch (Exception ex)
            {
                Log("FATAL in RunOverlay: " + ex);
                return 99;
            }
        }
    }
}
