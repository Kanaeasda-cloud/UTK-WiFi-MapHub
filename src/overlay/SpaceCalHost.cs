// Runs the calibration session inside the SteamVR overlay process: finds the devices, hands the offset to the pose
// relay (or, as a fallback, to the SpaceCalibrator driver), speaks the instructions, and takes commands from the
// desktop program (UTK-Hub.exe) over a local pipe. The VR panel and the desktop program both control this one session, so they never compete.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Speech.Synthesis;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Valve.VR;

namespace UtkVrOverlay
{
    // With "record": true in space_cal_settings.json the poses of every run are written down, to find out later what went wrong.
    // They stay on this PC, in the folder cal_records: ten minutes per run at most, the last 20 runs.
    //   first line   JSON: when, what kind of run, devices in the order of the columns
    //   then frames  time (double), per device x y z qw qx qy qz (float, NaN = no position) as SteamVR shows it, the same for the offset
    //                that was in effect (NaN = none)
    class CalRecorder : IDisposable
    {
        const double MaxSec = 600, StepSec = 0.012;
        readonly BinaryWriter w;
        readonly List<string> devices;
        double start = -1, last = -1;

        public CalRecorder(string kind, string target, List<string> utks, bool relay)
        {
            string dir = Path.Combine(HubData.Dir, "cal_records");
            Directory.CreateDirectory(dir);
            var old = new List<string>(Directory.GetFiles(dir, "*.utkrec"));
            old.Sort(StringComparer.Ordinal);
            for (int i = 0; i < old.Count - 19; i++) File.Delete(old[i]);
            devices = new List<string> { "hmd", "left", "right" };
            devices.AddRange(utks);
            w = new BinaryWriter(new FileStream(Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + kind + ".utkrec"), FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16));
            w.Write(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "format", 1 }, { "kind", kind }, { "target", target }, { "relay", relay }, { "at", DateTime.Now.ToString("s") }, { "devices", devices }
            }) + "\n"));
        }

        public void Add(double now, Func<string, SE3?> pose, SE3? offset)
        {
            if (start < 0) start = now;
            if (now - last < StepSec || now - start > MaxSec) return;
            last = now;
            w.Write(now);
            foreach (string d in devices) Put(pose(d));
            Put(offset);
        }

        void Put(SE3? p)
        {
            SE3 a = p ?? SE3.Identity;
            foreach (double v in new[] { a.T.X, a.T.Y, a.T.Z, a.R.W, a.R.X, a.R.Y, a.R.Z }) w.Write(p.HasValue ? (float)v : float.NaN);
        }

        public void Dispose() { try { w.Close(); } catch { } }
    }

    class SpaceCalHost : IDisposable
    {
        public const string PipeName = "UTKHubSpaceCal";
        const uint None = OpenVR.k_unTrackedDeviceIndexInvalid;

        public readonly SpaceCalSession Session = new SpaceCalSession();
        public readonly SpaceCalIpcClient Ipc = new SpaceCalIpcClient();
        public readonly List<string> Serials = new List<string>();          // connected UTKs, sorted
        public int AppliedCount { get { return appliedIds.Count; } }
        public bool ViaRelay { get; private set; }      // poses go through UtkPoseRelay.exe, SpaceCalibrator is not needed
        public bool OutputReady { get { return ViaRelay ? relayState != null : Ipc.Connected; } }
        public bool HasProfile { get; private set; }
        public bool LeftReady { get { return leftId != None; } }
        public bool RightReady { get { return rightId != None; } }
        public bool GlovesSeen { get; private set; }
        public Action<string> Toast = delegate { };
        public Action<string> Log = delegate { };

        readonly Dictionary<string, uint> utkIds = new Dictionary<string, uint>();
        readonly HashSet<uint> appliedIds = new HashSet<uint>();
        readonly HashSet<string> wifi = new HashSet<string>();          // the UTKs among utkIds that come from the WiFi bridge
        readonly HashSet<uint> driverCleared = new HashSet<uint>();     // no left-over SpaceCalibrator offset on these
        PoseRelayConfig relayCfg = new PoseRelayConfig();
        PoseRelayClient relay;
        PoseRelayState relayState;
        double lastRelayStart = -100, lastDriverLook = -100, waitingSince = -1;
        int leaving;
        const double FarAway = 500;             // m: nobody plays there, but SpaceCalibrator's driver hides trackers at 9001 m
        double hiddenSince = -1, lastUnhide = -100;
        bool warnedDouble;
        readonly HashSet<string> tracking = new HashSet<string>();
        readonly TrackedDevicePose_t[] poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        readonly Queue<Action> commands = new Queue<Action>();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        uint leftId = None, rightId = None;
        bool hmdTracking;
        SE3 profileWorld = SE3.Identity;
        bool autoStart, autoStartPending, voice;
        CalRecorder recorder;
        string lastMark = "";
        string note = "";
        int noteId;
        bool noteOk = true;
        double lastSnapshot = -1, lastSpoken = -100;
        string spokenText = "";
        volatile string snapshot = "{}";
        volatile bool closing;
        SpeechSynthesizer speech;

        public bool AutoStart { get { return autoStart; } }

        public SpaceCalHost()
        {
            Session.Apply = ApplyToAll;
            Session.LoadMount = SpaceCalSettings.LoadMount;
            Session.LastHeadTracker = delegate { return SpaceCalSettings.LastHeadTracker; };
            Session.LoadLatency = delegate { return SpaceCalSettings.LatencyMs; };
            Session.SaveLatency = delegate(double ms) { Try(delegate { SpaceCalSettings.LatencyMs = ms; }); };
            Session.LoadTilt = delegate { return SpaceCalSettings.MapTilt; };
            Session.SaveTilt = delegate(Vec3 tilt) { Try(delegate { SpaceCalSettings.MapTilt = tilt; }); };
            Session.SaveMount = delegate(string sn, SE3 m) { Try(delegate { SpaceCalSettings.SaveMount(sn, m); }); };
            Session.SaveProfile = delegate(string sn, SE3 w, SE3 m)
            {
                profileWorld = w; HasProfile = true;
                Try(delegate { SpaceCalProfileStore.Save(sn, w, m); });
            };
            Session.Notify = Note;
            string refSerial; SE3 world, mount;
            HasProfile = SpaceCalProfileStore.TryLoad(out refSerial, out world, out mount);
            if (HasProfile) profileWorld = world;
            autoStart = autoStartPending = SpaceCalSettings.GetFlag("autoStart", false);
            voice = SpaceCalSettings.GetFlag("voice", true);
            for (int i = 0; i < 2; i++) new Thread(PipeLoop) { IsBackground = true }.Start();
        }

        void Try(Action a) { try { a(); } catch (Exception ex) { Log("settings: " + ex.Message); } }

        void Note(string text, bool ok)
        {
            note = text; noteOk = ok; noteId++;
            Log("calibration: " + text);
            Toast(text);
            Speak(text, true);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { if (ok) { Console.Beep(1320, 110); Console.Beep(1760, 150); } else Console.Beep(440, 220); } catch { }
            });
        }

        // ---- devices

        static string Prop(CVRSystem sys, uint id, ETrackedDeviceProperty p)
        {
            var sb = new StringBuilder(256);
            var err = ETrackedPropertyError.TrackedProp_Success;
            sys.GetStringTrackedDeviceProperty(id, p, sb, (uint)sb.Capacity, ref err);
            return err == ETrackedPropertyError.TrackedProp_Success ? sb.ToString() : "";
        }

        // Glove "controllers" get their position from a UTK. Calibrating a UTK against them would be circular.
        static bool IsGlove(CVRSystem sys, uint id)
        {
            string s = (Prop(sys, id, ETrackedDeviceProperty.Prop_TrackingSystemName_String) + " " +
                Prop(sys, id, ETrackedDeviceProperty.Prop_ActualTrackingSystemName_String) + " " +
                Prop(sys, id, ETrackedDeviceProperty.Prop_ManufacturerName_String) + " " +
                Prop(sys, id, ETrackedDeviceProperty.Prop_ModelNumber_String) + " " +
                Prop(sys, id, ETrackedDeviceProperty.Prop_ControllerType_String) + " " +
                Prop(sys, id, ETrackedDeviceProperty.Prop_RegisteredDeviceType_String) + " " +
                Prop(sys, id, ETrackedDeviceProperty.Prop_InputProfilePath_String)).ToLowerInvariant();
            return s.Contains("glove") || s.Contains("diver-x") || s.Contains("diverx") || s.Contains("diving");
        }

        static int Side(CVRSystem sys, uint id)
        {
            var role = sys.GetControllerRoleForTrackedDeviceIndex(id);
            if (role == ETrackedControllerRole.LeftHand) return 1;
            if (role == ETrackedControllerRole.RightHand) return 2;
            var err = ETrackedPropertyError.TrackedProp_Success;
            int hint = sys.GetInt32TrackedDeviceProperty(id, ETrackedDeviceProperty.Prop_ControllerRoleHint_Int32, ref err);
            if (err == ETrackedPropertyError.TrackedProp_Success && (hint == 1 || hint == 2)) return hint;
            string sn = Prop(sys, id, ETrackedDeviceProperty.Prop_SerialNumber_String).ToLowerInvariant();
            return sn.Contains("left") ? 1 : sn.Contains("right") ? 2 : 0;
        }

        // Called about every 1.5 s
        public void Discover(double now)
        {
            var sys = OpenVR.System;
            utkIds.Clear();
            wifi.Clear();
            leftId = rightId = None;
            GlovesSeen = false;
            for (uint i = 1; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
            {
                if (!sys.IsTrackedDeviceConnected(i)) continue;
                var cls = sys.GetTrackedDeviceClass(i);
                if (cls == ETrackedDeviceClass.Controller)
                {
                    if (IsGlove(sys, i)) { GlovesSeen = true; continue; }
                    int side = Side(sys, i);
                    if (side == 1 && leftId == None) leftId = i;
                    else if (side == 2 && rightId == None) rightId = i;
                }
                else if (cls == ETrackedDeviceClass.GenericTracker)
                {
                    // Only UTKs share the UTK map. Other trackers (e.g. body trackers of the headset) must not be moved.
                    string system = Prop(sys, i, ETrackedDeviceProperty.Prop_TrackingSystemName_String);
                    string model = Prop(sys, i, ETrackedDeviceProperty.Prop_ModelNumber_String);
                    if (system != "utk_wifi_tracker" && model.IndexOf("Ultimate Tracker", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    string sn = Prop(sys, i, ETrackedDeviceProperty.Prop_SerialNumber_String);
                    if (sn.Length == 0) sn = "UTK #" + i;
                    utkIds[sn] = i;
                    if (system == "utk_wifi_tracker") wifi.Add(sn);
                }
            }
            Serials.Clear();
            Serials.AddRange(utkIds.Keys);
            Serials.Sort(StringComparer.Ordinal);

            ReadPoses();
            bool scOpen = Process.GetProcessesByName("SpaceCalibrator").Length > 0;
            ChooseOutput(now);
            if (scOpen) driverCleared.Clear();      // it sets its offset again and again: look once more when it is closed
            else if (ViaRelay) ClearDriverLeftovers(now);
            if (Session.HasApplied)     // trackers that were switched on later
                foreach (var kv in utkIds)
                    if (!appliedIds.Contains(kv.Value) && (ByRelay(kv.Key) || Ipc.SetDeviceTransform(kv.Value, true, Session.AppliedWorld, 1.0)))
                        appliedIds.Add(kv.Value);

            if (scOpen && Session.Active)
                Session.StopBecause("SpaceCalibrator 被打开了，已停止这里的校准，避免互相覆盖");
            else if (scOpen && ViaRelay && Session.HasApplied && !warnedDouble)
            {
                warnedDouble = true;
                Note("SpaceCalibrator 开着，它的校准会和这里的叠加。请关掉它，或点“恢复上次校准”", false);
            }
            if (!scOpen) warnedDouble = false;

            bool waiting = Session.Phase == CalPhase.Clearing;
            if (!waiting) waitingSince = -1; else if (waitingSince < 0) waitingSince = now;
            Session.WaitText = utkIds.Count == 0 ? "没有检测到 UTK，请先唤醒追踪器"
                : !waiting || now - waitingSince < 5.0 ? ""
                : ViaRelay ? "内置校准没有响应，请在电脑上重启 WiFi 服务"
                : wifi.Count == 0 ? "用接收器的 UTK 需要 SpaceCalibrator 驱动，现在连不上它"
                : relayCfg.Enabled ? "内置校准没有收到 UTK 的数据，请在电脑的 UTK Hub 里停止服务，再重新启动"
                : "连不上 SpaceCalibrator 驱动。没有装它的话，请在电脑上的 UTK Hub 里改用内置校准";

            if (autoStartPending && !Session.Active && utkIds.Count > 0 && hmdTracking)
            {
                autoStartPending = false;
                StartContinuous("", now);
            }
        }

        void ReadPoses()
        {
            OpenVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseRawAndUncalibrated, 0f, poses);
            tracking.Clear();
            foreach (var kv in utkIds) if (Valid(kv.Value)) tracking.Add(kv.Key);
            hmdTracking = Valid(OpenVR.k_unTrackedDeviceIndex_Hmd);
        }

        bool Valid(uint id)
        {
            return id < poses.Length && poses[id].bDeviceIsConnected && poses[id].bPoseIsValid &&
                poses[id].eTrackingResult != ETrackingResult.Running_OutOfRange;
        }

        static SE3 ToSE3(HmdMatrix34_t m)
        {
            return new SE3(Quat.FromMatrix34(m.m0, m.m1, m.m2, m.m4, m.m5, m.m6, m.m8, m.m9, m.m10), new Vec3(m.m3, m.m7, m.m11));
        }

        // ---- where the offset goes

        bool ByRelay(string serial) { return ViaRelay && wifi.Contains(serial); }

        void ChooseOutput(double now)
        {
            relayCfg = PoseRelayConfig.Load();
            if (relay == null || relay.Port != relayCfg.Listen)
            {
                if (relay != null) relay.Dispose();
                relay = new PoseRelayClient(relayCfg.Listen);
            }
            relayState = relayCfg.Enabled ? relay.Status() : null;
            if (relayCfg.Enabled && relayState == null && now - lastRelayStart > 3.0) { lastRelayStart = now; StartRelay(); }

            bool wifiTracked = false;
            foreach (string sn in wifi) if (tracking.Contains(sn)) wifiTracked = true;
            bool via = PoseRelayClient.Choose(ViaRelay, relayCfg.Enabled, relayState, wifiTracked, wifi.Count == 0 && utkIds.Count > 0);
            // Right after a restart of the relay nothing has passed it yet although the trackers are still seen: look again.
            if (ViaRelay && !via && relayCfg.Enabled && ++leaving < 3) via = true; else leaving = 0;

            if (via != ViaRelay)
            {
                // A run that still waits to begin just goes on with the other output.
                if (Session.Active && Session.Phase != CalPhase.Clearing) Session.StopBecause("UTK 的数据通道变了，请重新开始校准");
                ViaRelay = via;
                Session.OutputName = via ? "内置校准" : "SpaceCalibrator 驱动";
                Session.OutputIsSmoothed = via;
                appliedIds.Clear();
                driverCleared.Clear();
                lastDriverLook = -100;
                // An offset that is in effect goes along. When this program has just started, only the relay knows it.
                if (via && !Session.HasApplied) Session.Adopt(relayState.On, relayState.World);
                Log("calibration output: " + (via ? "pose relay" : "SpaceCalibrator driver"));
            }
            else if (via && relayState != null && (relayState.On != Session.HasApplied || relayState.On && !Same(relayState.World, Session.AppliedWorld)))
                relay.Set(Session.HasApplied, Session.AppliedWorld);        // it was restarted and came back with an older offset
        }

        static bool Same(SE3 a, SE3 b) { return (a.T - b.T).Norm() < 1e-6 && Quat.AngleDeg(a.R, b.R) < 1e-3; }

        void StartRelay()
        {
            try
            {
                string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "UtkPoseRelay.exe");
                if (!File.Exists(exe)) return;
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) });
                Log("pose relay did not answer, started it");
            }
            catch (Exception ex) { Log("pose relay: " + ex.Message); }
        }

        // An offset that SpaceCalibrator left in its driver would be added on top of ours.
        void ClearDriverLeftovers(double now)
        {
            bool open = false;
            foreach (string sn in wifi) if (!driverCleared.Contains(utkIds[sn])) open = true;
            if (!open || !Ipc.Connected && now - lastDriverLook < 10.0) return;
            lastDriverLook = now;
            if (!Ipc.Connected && !DriverInstalled()) return;
            foreach (string sn in wifi)
                if (Ipc.SetDeviceTransform(utkIds[sn], false, SE3.Identity, 1.0)) driverCleared.Add(utkIds[sn]);
        }

        static bool DriverInstalled()
        {
            try { return Array.IndexOf(Directory.GetFiles(@"\\.\pipe\"), @"\\.\pipe\OpenVRSpaceCalibratorDriver") >= 0; }
            catch { return true; }
        }

        bool ApplyToAll(bool on, SE3 world)
        {
            if (!on) appliedIds.Clear();
            if (utkIds.Count == 0) return false;
            if (ViaRelay)
            {
                if (!on) { driverCleared.Clear(); lastDriverLook = -100; }
                ClearDriverLeftovers(0);
                if (wifi.Count > 0 && !relay.Set(on, world)) return false;
            }
            foreach (var kv in utkIds)
            {
                // With the relay a UTK on the dongle is a bonus: it needs the SpaceCalibrator driver, which may not be there.
                if (!ByRelay(kv.Key) && !(ViaRelay && !Ipc.Connected) && !Ipc.SetDeviceTransform(kv.Value, on, world, 1.0) && !ViaRelay) return false;
                if (on && (ByRelay(kv.Key) || Ipc.Connected)) appliedIds.Add(kv.Value);
            }
            return true;
        }

        void CloseSpaceCalibrator()
        {
            bool any = false;
            foreach (var p in Process.GetProcessesByName("SpaceCalibrator"))
                try { p.Kill(); p.WaitForExit(1500); any = true; } catch { }
            if (!any) return;
            Ipc.Disconnect();
            driverCleared.Clear();
            lastDriverLook = -100;
            Thread.Sleep(150);
        }

        // ---- actions (main thread)

        public void StartContinuous(string tracker, double now)
        {
            CloseSpaceCalibrator();
            spokenText = "";
            Session.StartContinuous(tracker, now);
        }

        public bool StartOnce(string target, string tracker, int samples, double now)
        {
            if (target == SpaceCalSession.TargetLeft && leftId == None || target == SpaceCalSession.TargetRight && rightId == None)
            {
                Note("没有检测到" + SpaceCalSession.TargetName(target) + (GlovesSeen ? "（手套的位置来自 UTK，不能当作目标）" : "，请先唤醒它"), false);
                return false;
            }
            CloseSpaceCalibrator();
            spokenText = "";
            Session.StartOnce(target, tracker, samples, now);
            return true;
        }

        public void ApplyLast()
        {
            if (!HasProfile) { Note("还没有保存过校准", false); return; }
            if (Session.Active) Session.Stop();
            CloseSpaceCalibrator();
            bool ok = Session.ApplySaved(profileWorld);
            Note(ok ? "已恢复上次的校准" : Session.OutputName + "没有响应，或没有连接 UTK", ok);
        }

        public void ClearAll()
        {
            CloseSpaceCalibrator();
            Session.Clear();
        }

        public void SetAutoStart(bool on)
        {
            autoStart = on;
            autoStartPending = false;
            Try(delegate { SpaceCalSettings.SetFlag("autoStart", on); });
        }

        void SetVoice(bool on)
        {
            voice = on;
            Try(delegate { SpaceCalSettings.SetFlag("voice", on); });
            if (!on && speech != null) try { speech.SpeakAsyncCancelAll(); } catch { }
        }

        // Every loop turn. Returns true while the pose loop should run at full rate.
        public bool Step(double now)
        {
            while (true)
            {
                Action a;
                lock (commands) { if (commands.Count == 0) break; a = commands.Dequeue(); }
                try { a(); } catch (Exception ex) { Log("command failed: " + ex); }
            }
            if (!Session.Active && recorder != null) { recorder.Dispose(); recorder = null; }
            if (Session.Active)
            {
                ReadPoses();
                Record(now);
                uint tid = Session.Target == SpaceCalSession.TargetLeft ? leftId
                    : Session.Target == SpaceCalSession.TargetRight ? rightId : OpenVR.k_unTrackedDeviceIndex_Hmd;
                SE3? target = null;
                if (tid != None && Valid(tid)) target = ToSE3(poses[tid].mDeviceToAbsoluteTracking);
                var seen = new Dictionary<string, SE3>();
                bool hidden = false;
                foreach (var kv in utkIds)
                {
                    if (!tracking.Contains(kv.Key)) continue;
                    SE3 p = ToSE3(poses[kv.Value].mDeviceToAbsoluteTracking);
                    if (p.T.Norm() < FarAway) { seen[kv.Key] = p; continue; }
                    hidden = true;
                    if (now - lastUnhide > 0.5) driverCleared.Remove(kv.Value);     // ask its driver once more to let go of this one
                }
                if (!hidden) hiddenSince = -1;
                else
                {
                    if (hiddenSince < 0) { hiddenSince = now; Log("a UTK is hidden far away (SpaceCalibrator driver), showing it again"); }
                    if (now - lastUnhide > 0.5) { lastUnhide = now; lastDriverLook = -100; if (ViaRelay) ClearDriverLeftovers(now); }
                    if (now - hiddenSince > 3.0)
                    {
                        hiddenSince = -1;
                        Session.StopBecause("UTK 被 SpaceCalibrator 隐藏了，没法校准。请关闭 SpaceCalibrator，再重启 SteamVR");
                    }
                }
                Session.Step(now, target, seen);
                SpeakInstruction(now);
            }
            string mark = Session.Phase + "/" + Session.Engine.JumpCount + "/" + Session.Engine.BumpCount + "/" + Session.Engine.NeedsRelock;
            if (mark != lastMark) { lastMark = mark; Log(Details()); }
            if (now - lastSnapshot > 0.12) { lastSnapshot = now; snapshot = BuildSnapshot(now); }
            return Session.Active;
        }

        void Record(double now)
        {
            if (recorder == null)
            {
                if (Session.Phase == CalPhase.Clearing || !SpaceCalSettings.GetFlag("record", false)) return;
                try { recorder = new CalRecorder(Session.Continuous ? "continuous" : "once", Session.Target, Serials, ViaRelay); }
                catch (Exception ex) { Log("record: " + ex.Message); SpaceCalSettings.SetFlag("record", false); return; }
            }
            try
            {
                recorder.Add(now, delegate(string d)
                {
                    uint id = d == "hmd" ? OpenVR.k_unTrackedDeviceIndex_Hmd : d == "left" ? leftId : d == "right" ? rightId : None;
                    if (id == None && d != "left" && d != "right" && !utkIds.TryGetValue(d, out id)) id = None;
                    return id != None && Valid(id) ? (SE3?)ToSE3(poses[id].mDeviceToAbsoluteTracking) : null;
                }, Session.HasApplied ? (SE3?)Session.AppliedWorld : null);
            }
            catch (Exception ex) { Log("record: " + ex.Message); recorder.Dispose(); recorder = null; Try(delegate { SpaceCalSettings.SetFlag("record", false); }); }
        }

        // One line for overlay.log whenever something happens
        string Details()
        {
            var s = Session; var e = s.Engine; var b = s.Batch;
            var sb = new StringBuilder("run: " + s.Phase + (s.Continuous ? ", continuous" : ", once, target " + s.Target) + ", tracker " + (s.Tracker.Length > 0 ? s.Tracker : "?") + (ViaRelay ? ", relay" : ", SpaceCalibrator driver"));
            double deg = 180 / Math.PI;
            if (s.Continuous)
            {
                sb.AppendFormat(", delay {0:F0} ms{1}, rms {2:F1} mm {3:F2} deg, tilt {4:F2} {5:F2} deg, recentered {6}x, tracker moved {7}x", e.EstimatedLatencyMs, e.LatencyKnown ? "" : "?", e.RmsPosMm, e.RmsRotDeg, e.TiltX * deg, e.TiltZ * deg, e.JumpCount, e.BumpCount);
                if (e.NeedsRelock) sb.Append(e.NotRigid ? ", does not move with the headset" : ", mount lost");
            }
            else if (b.RmsPosMm > 0)
                sb.AppendFormat(", {0} samples, delay {1:F0} ms, rms {2:F1} mm {3:F2} deg, expected error at the feet {4:F0} mm, tilt {5:F2} {6:F2} deg{7}", b.CollectedCount, b.EstimatedLatencyMs, b.RmsPosMm, b.RmsRotDeg, b.FeetSigMm, b.TiltX * deg, b.TiltZ * deg, b.Slipped ? ", slipped" : "");
            return sb.ToString();
        }

        // ---- voice

        void SpeakInstruction(double now)
        {
            if (Session.Phase == CalPhase.Running && !Session.Engine.NeedsRelock) { spokenText = ""; return; }
            string text = Session.Instruction(now);
            if (text == spokenText || now - lastSpoken < 4.0) return;
            spokenText = text;
            lastSpoken = now;
            Speak(text, false);
        }

        void Speak(string text, bool interrupt)
        {
            if (!voice) return;
            try
            {
                if (speech == null)
                {
                    speech = new SpeechSynthesizer();
                    speech.SelectVoiceByHints(VoiceGender.NotSet, VoiceAge.NotSet, 0, new System.Globalization.CultureInfo("zh-CN"));
                    speech.Rate = 1;
                }
                if (interrupt) speech.SpeakAsyncCancelAll();
                speech.SpeakAsync(text);
            }
            catch (Exception ex) { Log("speech: " + ex.Message); voice = false; }
        }

        // ---- desktop program

        string BuildSnapshot(double now)
        {
            var trackers = new List<object>();
            foreach (string sn in Serials)
                trackers.Add(new Dictionary<string, object> { { "serial", sn }, { "tracking", tracking.Contains(sn) } });
            var e = Session.Engine;
            bool once = !Session.Continuous;
            return json.Serialize(new Dictionary<string, object>
            {
                { "ok", true }, { "phase", Session.Phase.ToString() }, { "active", Session.Active }, { "continuous", Session.Continuous },
                { "target", Session.Target }, { "tracker", Session.Tracker }, { "autoTracker", Session.AutoTracker },
                { "progress", Session.Progress }, { "points", once ? Session.Batch.CollectedCount : 0 }, { "pointsWanted", once ? Session.Batch.TargetSamples : 0 }, { "instruction", Session.Instruction(now) ?? "" },
                { "inputLost", Session.InputLost }, { "relock", e.NeedsRelock }, { "jumps", e.JumpCount },
                { "errorMm", once ? Session.Batch.RmsPosMm : e.RmsPosMm > 0 ? e.RmsPosMm : e.LiveErrorMm },
                { "errorDeg", once ? Session.Batch.RmsRotDeg : e.RmsRotDeg },
                { "latencyMs", once ? Session.Batch.EstimatedLatencyMs : e.EstimatedLatencyMs }, { "bumps", e.BumpCount },
                { "applied", Session.HasApplied ? AppliedCount : 0 }, { "driver", Ipc.Connected }, { "relay", ViaRelay }, { "outputReady", OutputReady },
                { "lastResult", Session.LastResult }, { "lastOk", Session.LastResultOk },
                { "hasProfile", HasProfile }, { "autoStart", autoStart }, { "voice", voice },
                { "left", LeftReady }, { "right", RightReady }, { "hmd", hmdTracking }, { "gloves", GlovesSeen },
                { "trackers", trackers }, { "note", note }, { "noteId", noteId }, { "noteOk", noteOk }
            });
        }

        void Enqueue(Action a)
        {
            using (var done = new ManualResetEvent(false))
            {
                lock (commands) commands.Enqueue(delegate { try { a(); lastSnapshot = -1; } finally { try { done.Set(); } catch (ObjectDisposedException) { } } });
                done.WaitOne(4000);
            }
            Thread.Sleep(50);
        }

        static string Arg(Dictionary<string, object> d, string k)
        {
            object v; return d.TryGetValue(k, out v) && v != null ? v.ToString() : "";
        }

        string Handle(string line)
        {
            var d = json.Deserialize<Dictionary<string, object>>(line) ?? new Dictionary<string, object>();
            string cmd = Arg(d, "cmd"), tracker = Arg(d, "tracker"), target = Arg(d, "target");
            bool on = Arg(d, "on") == "True";
            switch (cmd)
            {
                case "status": break;
                case "continuous": Enqueue(delegate { StartContinuous(tracker, Now()); }); break;
                case "once":
                    if (target != SpaceCalSession.TargetLeft && target != SpaceCalSession.TargetRight && target != SpaceCalSession.TargetHmd)
                        return "{\"ok\":false,\"error\":\"unknown target\"}";
                    int n; if (!int.TryParse(Arg(d, "samples"), out n)) n = 250;
                    Enqueue(delegate { StartOnce(target, tracker, n, Now()); }); break;
                case "stop": Enqueue(delegate { Session.Stop(); }); break;
                case "apply": Enqueue(ApplyLast); break;
                case "clear": Enqueue(ClearAll); break;
                case "autostart": Enqueue(delegate { SetAutoStart(on); }); break;
                case "voice": Enqueue(delegate { SetVoice(on); }); break;
                default: return "{\"ok\":false,\"error\":\"unknown command\"}";
            }
            return snapshot;
        }

        public Func<double> Now = delegate { return 0; };

        void PipeLoop()
        {
            while (!closing)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                    {
                        pipe.WaitForConnection();
                        var buf = new byte[4096];
                        var sb = new StringBuilder();
                        while (sb.ToString().IndexOf('\n') < 0 && sb.Length < 8192)
                        {
                            var r = pipe.BeginRead(buf, 0, buf.Length, null, null);
                            if (!r.AsyncWaitHandle.WaitOne(2000)) throw new TimeoutException();
                            int n = pipe.EndRead(r);
                            if (n <= 0) break;
                            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                        }
                        string answer;
                        try { answer = Handle(sb.ToString()); }
                        catch (Exception ex) { answer = json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } }); }
                        byte[] data = Encoding.UTF8.GetBytes(answer + "\n");
                        pipe.Write(data, 0, data.Length);
                        pipe.WaitForPipeDrain();
                    }
                }
                catch { if (!closing) Thread.Sleep(50); }
            }
        }

        public void Dispose()
        {
            closing = true;
            if (recorder != null) recorder.Dispose();
            if (speech != null) try { speech.Dispose(); } catch { }
            Ipc.Dispose();
            if (relay != null) relay.Dispose();
        }
    }
}
