// Runs the calibration session inside the SteamVR overlay process: finds the devices, talks to the
// SpaceCalibrator driver, speaks the instructions, and takes commands from the desktop program (UTK-Hub.exe)
// over a local pipe. The VR panel and the desktop program both control this one session, so they never compete.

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
    class SpaceCalHost : IDisposable
    {
        public const string PipeName = "UTKHubSpaceCal";
        const uint None = OpenVR.k_unTrackedDeviceIndexInvalid;

        public readonly SpaceCalSession Session = new SpaceCalSession();
        public readonly SpaceCalIpcClient Ipc = new SpaceCalIpcClient();
        public readonly List<string> Serials = new List<string>();          // connected UTKs, sorted
        public int AppliedCount { get { return appliedIds.Count; } }
        public bool HasProfile { get; private set; }
        public bool LeftReady { get { return leftId != None; } }
        public bool RightReady { get { return rightId != None; } }
        public bool GlovesSeen { get; private set; }
        public Action<string> Toast = delegate { };
        public Action<string> Log = delegate { };

        readonly Dictionary<string, uint> utkIds = new Dictionary<string, uint>();
        readonly HashSet<uint> appliedIds = new HashSet<uint>();
        readonly HashSet<string> tracking = new HashSet<string>();
        readonly TrackedDevicePose_t[] poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        readonly Queue<Action> commands = new Queue<Action>();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        uint leftId = None, rightId = None;
        bool hmdTracking;
        SE3 profileWorld = SE3.Identity;
        bool autoStart, autoStartPending, voice;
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
                    utkIds[sn.Length > 0 ? sn : "UTK #" + i] = i;
                }
            }
            Serials.Clear();
            Serials.AddRange(utkIds.Keys);
            Serials.Sort(StringComparer.Ordinal);

            ReadPoses();
            if (Session.HasApplied)     // trackers that were switched on later
                foreach (uint id in utkIds.Values)
                    if (!appliedIds.Contains(id) && Ipc.SetDeviceTransform(id, true, Session.AppliedWorld, 1.0)) appliedIds.Add(id);

            if (Session.Active && Process.GetProcessesByName("SpaceCalibrator").Length > 0)
                Session.StopBecause("SpaceCalibrator 被打开了，已停止这里的校准，避免互相覆盖");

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

        bool ApplyToAll(bool on, SE3 world)
        {
            appliedIds.Clear();
            if (utkIds.Count == 0) return false;
            foreach (uint id in utkIds.Values)
            {
                if (!Ipc.SetDeviceTransform(id, on, world, 1.0)) return false;
                if (on) appliedIds.Add(id);
            }
            return true;
        }

        static void CloseSpaceCalibrator(SpaceCalIpcClient ipc)
        {
            bool any = false;
            foreach (var p in Process.GetProcessesByName("SpaceCalibrator"))
                try { p.Kill(); p.WaitForExit(1500); any = true; } catch { }
            if (any) { ipc.Disconnect(); Thread.Sleep(150); }
        }

        // ---- actions (main thread)

        public void StartContinuous(string tracker, double now)
        {
            CloseSpaceCalibrator(Ipc);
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
            CloseSpaceCalibrator(Ipc);
            spokenText = "";
            Session.StartOnce(target, tracker, samples, now);
            return true;
        }

        public void ApplyLast()
        {
            if (!HasProfile) { Note("还没有保存过校准", false); return; }
            if (Session.Active) Session.Stop();
            CloseSpaceCalibrator(Ipc);
            bool ok = Session.ApplySaved(profileWorld);
            Note(ok ? "已恢复上次的校准" : "驱动没有响应，或没有连接 UTK", ok);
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
            if (Session.Active)
            {
                ReadPoses();
                uint tid = Session.Target == SpaceCalSession.TargetLeft ? leftId
                    : Session.Target == SpaceCalSession.TargetRight ? rightId : OpenVR.k_unTrackedDeviceIndex_Hmd;
                SE3? target = null;
                if (tid != None && Valid(tid)) target = ToSE3(poses[tid].mDeviceToAbsoluteTracking);
                var seen = new Dictionary<string, SE3>();
                foreach (var kv in utkIds) if (tracking.Contains(kv.Key)) seen[kv.Key] = ToSE3(poses[kv.Value].mDeviceToAbsoluteTracking);
                Session.Step(now, target, seen);
                SpeakInstruction(now);
            }
            if (now - lastSnapshot > 0.12) { lastSnapshot = now; snapshot = BuildSnapshot(now); }
            return Session.Active;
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
                { "progress", Session.Progress }, { "instruction", Session.Instruction(now) ?? "" },
                { "inputLost", Session.InputLost }, { "relock", e.NeedsRelock }, { "jumps", e.JumpCount },
                { "errorMm", once ? Session.Batch.RmsPosMm : e.RmsPosMm > 0 ? e.RmsPosMm : e.LiveErrorMm },
                { "errorDeg", once ? Session.Batch.RmsRotDeg : e.RmsRotDeg },
                { "latencyMs", once ? Session.Batch.EstimatedLatencyMs : e.EstimatedLatencyMs },
                { "applied", Session.HasApplied ? AppliedCount : 0 }, { "driver", Ipc.Connected },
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
                case "clear": Enqueue(delegate { CloseSpaceCalibrator(Ipc); Session.Clear(); }); break;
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
            if (speech != null) try { speech.Dispose(); } catch { }
            Ipc.Dispose();
        }
    }
}
