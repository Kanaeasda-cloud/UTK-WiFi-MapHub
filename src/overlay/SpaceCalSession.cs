// One calibration session, independent of OpenVR so that it can be tested with simulated poses.
//
//   once        hold a UTK against the target (left hand, right hand or headset) and move both; solved in one go
//   continuous  a UTK stays fixed on the headset; the offset is kept right all the time
//
// Both start the same way: clear the driver offset, find by itself which UTK moves with the target, collect, apply.
// The caller feeds poses every frame and provides Apply, which sends the offset to the driver for all UTKs.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace UtkVrOverlay
{
    public enum CalPhase { Idle, Clearing, Detecting, Collecting, Solving, Running }

    // Finds the tracker that is rigidly attached to the target: both must turn by the same angle at the same time.
    public class MotionMatcher
    {
        struct Rot { public double T; public Quat R; }
        const double WindowSec = 5.0, GridSec = 0.1, SpanSec = 0.3;
        const double MoveDeg = 4.0;       // a step counts as movement from here
        const int MinMoves = 12;
        const double GoodScore = 0.22;
        static readonly double[] Lags = { -0.02, 0.0, 0.02, 0.04, 0.06, 0.08, 0.10, 0.12 };

        readonly List<Rot> refHist = new List<Rot>();
        readonly Dictionary<string, List<Rot>> hist = new Dictionary<string, List<Rot>>();
        double lastEval;

        public double MoveProgress { get; private set; }   // 0..1, how much usable movement was seen
        public bool Ambiguous { get; private set; }        // moved enough, but no tracker stands out
        public string BestSerial { get; private set; }
        public double BestScore { get; private set; }
        public double BestLagMs { get; private set; }      // how far that tracker is behind the target

        static void Push(List<Rot> l, double t, Quat r)
        {
            l.Add(new Rot { T = t, R = r });
            int drop = 0;
            while (drop < l.Count && t - l[drop].T > WindowSec + 0.6) drop++;
            if (drop > 0) l.RemoveRange(0, drop);
        }

        static bool At(List<Rot> l, double t, out Quat r)
        {
            r = Quat.Identity;
            int n = l.Count;
            if (n < 2 || t < l[0].T || t > l[n - 1].T) return false;
            int lo = 0, hi = n - 1;
            while (hi - lo > 1) { int m = (lo + hi) >> 1; if (l[m].T <= t) lo = m; else hi = m; }
            double dt = l[hi].T - l[lo].T;
            if (dt > 0.15) return false;   // gap: tracking was lost here
            r = Quat.Slerp(l[lo].R, l[hi].R, dt > 1e-9 ? (t - l[lo].T) / dt : 0);
            return true;
        }

        // Returns the serial once one tracker clearly matches, otherwise null.
        public string Feed(double now, Quat refRot, Dictionary<string, SE3> trackers)
        {
            Push(refHist, now, refRot);
            foreach (var kv in trackers)
            {
                List<Rot> l;
                if (!hist.TryGetValue(kv.Key, out l)) hist[kv.Key] = l = new List<Rot>();
                Push(l, now, kv.Value.R);
            }
            if (now - lastEval < 0.25) return null;
            lastEval = now;

            double best = double.MaxValue, second = double.MaxValue;
            string bestSn = null;
            int moves = 0;
            for (double t = now - 0.1; t > now - WindowSec; t -= GridSec)
            {
                Quat a, b;
                if (At(refHist, t, out a) && At(refHist, t - SpanSec, out b) && Quat.AngleDeg(a, b) >= MoveDeg) moves++;
            }
            MoveProgress = Math.Min(1.0, moves / (double)MinMoves);
            if (moves < MinMoves) { Ambiguous = false; return null; }

            foreach (var kv in hist)
            {
                if (!trackers.ContainsKey(kv.Key)) continue;
                double score = double.MaxValue;
                var byLag = new double[Lags.Length];
                int at = 0;
                for (int k = 0; k < Lags.Length; k++)
                {
                    double lag = Lags[k];
                    byLag[k] = double.MaxValue;
                    double diff = 0, power = 0;
                    int n = 0;
                    for (double t = now - 0.1; t > now - WindowSec; t -= GridSec)
                    {
                        Quat a, b, c, d;
                        if (!At(refHist, t - lag, out a) || !At(refHist, t - lag - SpanSec, out b)) continue;
                        if (!At(kv.Value, t, out c) || !At(kv.Value, t - SpanSec, out d)) continue;
                        double ra = Quat.AngleDeg(a, b), rb = Quat.AngleDeg(c, d);
                        diff += (ra - rb) * (ra - rb);
                        power += ra * ra;
                        n++;
                    }
                    if (n < 20 || power < 1e-6) continue;
                    byLag[k] = diff / power;
                    if (Math.Sqrt(byLag[k]) < score) { score = Math.Sqrt(byLag[k]); at = k; }
                }
                if (score < best)
                {
                    second = best; best = score; bestSn = kv.Key;
                    double side = 0;        // between the steps of 20 ms
                    if (at > 0 && at < Lags.Length - 1 && byLag[at - 1] < double.MaxValue && byLag[at + 1] < double.MaxValue)
                    {
                        double bend = byLag[at - 1] + byLag[at + 1] - 2 * byLag[at];
                        if (bend > 1e-12) side = Math.Max(-0.5, Math.Min(0.5, 0.5 * (byLag[at - 1] - byLag[at + 1]) / bend));
                    }
                    BestLagMs = (Lags[at] + side * 0.02) * 1000.0;
                }
                else if (score < second) second = score;
            }
            BestSerial = bestSn;
            BestScore = best;
            bool clear = bestSn != null && best < GoodScore && (second > 0.35 || second > best * 2.0);
            Ambiguous = !clear;
            return clear ? bestSn : null;
        }
    }

    public class SpaceCalSession
    {
        public const string TargetLeft = "left", TargetRight = "right", TargetHmd = "hmd";

        public readonly ContinuousCalEngine Engine = new ContinuousCalEngine();
        public BatchHandCalibrator Batch { get; private set; }

        // Sends the offset (or "no offset") for all UTKs to the pose relay or the SpaceCalibrator driver; false when not reachable.
        public Func<bool, SE3, bool> Apply;
        public string OutputName = "SpaceCalibrator 驱动";
        // The relay corrects poses before the smoothing filter of the bridge's SteamVR driver, so a big change takes
        // some frames to arrive. Poses read meanwhile are a mix of both offsets and must not be used.
        public bool OutputIsSmoothed;
        public string WaitText = "";        // why the run cannot begin yet, if the caller knows
        public Action<string, bool> Notify = delegate { };          // text, good news
        public Func<string, SE3?> LoadMount = delegate { return null; };
        public Action<string, SE3> SaveMount = delegate { };        // tracker on the headset
        public Func<string> LastHeadTracker = delegate { return ""; };
        public Func<double> LoadLatency = delegate { return double.NaN; };      // how far the UTKs are behind the headset, ms
        public Action<double> SaveLatency = delegate { };
        public Func<Vec3?> LoadTilt = delegate { return null; };                // of the UTK map against SteamVR: x and z, rad
        public Action<Vec3> SaveTilt = delegate { };
        public Action<string, SE3, SE3> SaveProfile = delegate { };

        public CalPhase Phase { get; private set; }
        public bool Continuous { get; private set; }
        public string Target { get; private set; }
        public string Tracker { get; private set; }                 // serial, "" until found
        public bool AutoTracker { get; private set; }
        public bool InputLost { get; private set; }
        public string InputText { get; private set; }
        public bool HasApplied { get; private set; }
        public SE3 AppliedWorld { get; private set; }
        public string LastResult { get; private set; }
        public bool LastResultOk { get; private set; }

        MotionMatcher matcher;
        bool hasBackup;            // the offset that was in effect before this run, if it was ours
        SE3 backup;
        double settleUntil, detectSince, lastSave;
        int samples;
        SE3 lastRef;
        Vec3 lastSeen = Vec3.Zero;
        double refSameSince = -1;
        bool hasLastRef;
        double relockSince = -1;
        const double RelockGiveUpSec = 15.0;
        bool skipRemembered;
        string rejected = "";       // tracker whose remembered mount turned out wrong in this run
        volatile int solveState;   // 0 none, 1 running, 2 solved, 3 failed
        int solveId;
        SE3 solvedW, solvedM;

        public SpaceCalSession()
        {
            Target = TargetHmd; Tracker = ""; LastResult = ""; InputText = "";
            AppliedWorld = SE3.Identity;
            Batch = new BatchHandCalibrator(250);
        }

        public bool Active { get { return Phase != CalPhase.Idle; } }

        public static string TargetName(string t)
        {
            return t == TargetLeft ? "左手柄" : t == TargetRight ? "右手柄" : "头显";
        }

        public void StartOnce(string target, string tracker, int sampleCount, double now)
        {
            samples = Math.Max(100, Math.Min(600, sampleCount));
            Begin(false, target, tracker, now);
        }

        public void StartContinuous(string tracker, double now) { Begin(true, TargetHmd, tracker, now); }

        void Begin(bool continuous, string target, string tracker, double now)
        {
            if (!Active) { hasBackup = HasApplied; backup = AppliedWorld; }
            else if (Phase == CalPhase.Running && HasApplied) { hasBackup = true; backup = AppliedWorld; }
            solveId++;
            solveState = 0;
            Continuous = continuous;
            Target = target;
            Tracker = tracker ?? "";
            AutoTracker = Tracker.Length == 0;
            matcher = new MotionMatcher();
            hasLastRef = false;
            refSameSince = -1;
            LastResult = "";
            skipRemembered = false;
            rejected = "";
            // Another program may have left an offset in the driver. Without clearing it the already corrected
            // positions would be taken for raw ones, and the result would be "no correction needed".
            Phase = CalPhase.Clearing;
            settleUntil = now;
            TryClear(now);
        }

        void TryClear(double now)
        {
            // Through the relay the offset in effect is known for certain. The run can go on with it, and nothing hops about meanwhile.
            bool keep = OutputIsSmoothed && HasApplied;
            if (Apply == null || !(keep ? Apply(true, AppliedWorld) : Apply(false, SE3.Identity))) { settleUntil = now + 0.5; return; }
            HasApplied = keep;
            settleUntil = now + (OutputIsSmoothed ? 0.6 : 0.3);
            detectSince = now;
            if (AutoTracker) Phase = CalPhase.Detecting;
            else TrackerFound(now);
        }

        void TrackerFound(double now, double latencyMs = double.NaN)
        {
            Phase = CalPhase.Collecting;
            relockSince = -1;
            if (!Continuous) { Batch = new BatchHandCalibrator(samples); Batch.Start(samples, LoadTilt()); return; }
            Engine.StartLatencyMs = double.IsNaN(latencyMs) ? LoadLatency() : latencyMs;
            SE3? mount = Tracker == rejected ? null : LoadMount(Tracker);
            Engine.StartTilt = LoadTilt();
            if (mount.HasValue) Engine.StartFromMount(mount.Value);
            else Engine.Reset(false);
        }

        // Ends the run. Continuous calibration keeps its last offset; an unfinished run puts the previous one back.
        public void Stop()
        {
            if (!Active) return;
            bool keep = Phase == CalPhase.Running;
            Phase = CalPhase.Idle;
            solveId++;
            solveState = 0;
            if (keep) Finish("持续校准已关闭，保留当前位置", true);
            else if (Restore()) Finish("已取消，恢复原来的校准", true);
            else Finish("已取消", true);
        }

        public void StopBecause(string reason)
        {
            if (!Active) return;
            Phase = CalPhase.Idle;
            solveId++;
            solveState = 0;
            Finish(reason, false);
        }

        bool Restore()
        {
            if (!hasBackup) return false;
            return ApplyWorld(backup, 0);
        }

        bool ApplyWorld(SE3 w, double now)
        {
            // How far the change moves things near the tracker and half a metre beside it
            double mm = 1e6;
            if (HasApplied)
            {
                SE3 d = w * AppliedWorld.Inverse();
                mm = 1000 * ((d.R.Rotate(lastSeen) + d.T - lastSeen).Norm() + 0.5 * d.R.Log().Norm());
                if (mm < 0.3 && Phase == CalPhase.Running) return true;
            }
            if (Apply == null || !Apply(true, w)) return false;
            AppliedWorld = w;
            HasApplied = true;
            // Poses already on their way still carry the old offset, and the filter lets go of 1/e of it in about 50 ms.
            // For the millimetres of continuous calibration that does not matter; after a leap they must not be used.
            if (mm > 3) settleUntil = now + (OutputIsSmoothed ? Math.Min(0.6, 0.06 + 0.055 * Math.Log(mm / 0.5)) : 0.06);
            return true;
        }

        // The relay still holds an offset from before this program started (or none any more).
        public void Adopt(bool on, SE3 w)
        {
            if (Active) return;
            HasApplied = on;
            AppliedWorld = on ? w : SE3.Identity;
        }

        public bool ApplySaved(SE3 w) { return !Active && ApplyWorld(w, 0); }

        public void Clear()
        {
            Phase = CalPhase.Idle;
            solveId++;
            solveState = 0;
            hasBackup = false;
            if (Apply != null) Apply(false, SE3.Identity);
            HasApplied = false;
            AppliedWorld = SE3.Identity;
            Engine.Reset(false);
            Finish("校准已清除", true);
        }

        void Finish(string text, bool ok)
        {
            LastResult = text;
            LastResultOk = ok;
            Notify(text, ok);
        }

        // Feed one frame. `seen` holds the positions as SteamVR reports them, i.e. with the current offset applied.
        public void Step(double now, SE3? target, Dictionary<string, SE3> seen)
        {
            if (!Active) return;
            if (Phase == CalPhase.Clearing)
            {
                InputText = "等待" + OutputName + "…";
                if (now >= settleUntil) TryClear(now);
                return;
            }
            if (Phase == CalPhase.Solving) { PollSolve(now); return; }
            if (now < settleUntil) return;

            // A pose that does not change at all is a headset that was taken off or a controller that sleeps.
            bool refOk = target.HasValue;
            if (refOk)
            {
                SE3 p = target.Value;
                bool same = hasLastRef && (p.T - lastRef.T).NormSq() < 1e-14 && Quat.AngleDeg(p.R, lastRef.R) < 1e-5;
                lastRef = p;
                hasLastRef = true;
                if (!same) refSameSince = -1;
                else if (refSameSince < 0) refSameSince = now;
                if (refSameSince >= 0 && now - refSameSince > 0.4) refOk = false;
            }

            SE3 toRaw = HasApplied ? AppliedWorld.Inverse() : SE3.Identity;
            bool trkOk = Phase == CalPhase.Detecting ? seen.Count > 0 : seen.ContainsKey(Tracker);
            InputLost = !refOk || !trkOk;
            InputText = !refOk ? (TargetName(Target) + "没有位置信号")
                : !trkOk ? (Phase == CalPhase.Detecting ? "没有正在追踪的 UTK" : "UTK " + Tracker + " 没有追踪") : "";
            if (InputLost)
            {
                if (Continuous && Phase != CalPhase.Detecting) Engine.NotifyTrackingInvalid(now);
                return;
            }

            if (Phase == CalPhase.Detecting)
            {
                // The tracker that was on the headset last time needs no search. Is it elsewhere today, its mount
                // does not fit and the search starts after all (below).
                string last = Continuous && !skipRemembered ? LastHeadTracker() : "";
                if (!string.IsNullOrEmpty(last) && seen.ContainsKey(last) && LoadMount(last).HasValue)
                {
                    Tracker = last;
                    TrackerFound(now);
                    return;
                }
                string found = matcher.Feed(now, target.Value.R, seen);
                if (found == null) return;
                Tracker = found;
                TrackerFound(now, matcher.BestLagMs);
                Notify("已识别：" + found, true);
                return;
            }

            lastSeen = seen[Tracker].T;
            SE3 raw = toRaw * seen[Tracker];
            if (!Continuous)
            {
                if (Batch.FeedFrame(target.Value, raw, now)) BeginSolve();
                return;
            }

            bool updated = Engine.Feed(target.Value, raw, now, false);
            if (!Engine.NeedsRelock) relockSince = -1;
            else if (relockSince < 0) relockSince = now;
            else if (AutoTracker && now - relockSince > (Engine.NotRigid ? 0.5 : RelockGiveUpSec)) { Search(now, "这台 UTK 没有跟着头显动，重新识别"); return; }
            if (Engine.MountRejected && rejected != Tracker)
            {
                rejected = Tracker;
                if (AutoTracker) { Search(now, "UTK 的佩戴位置和上次不同，重新识别"); return; }
            }
            if (!updated) return;
            if (Engine.MountUnverified) return;
            bool snapped = Engine.LastUpdateWasSnap;
            if (!ApplyWorld(Engine.WorldTransform, now)) return;
            if (Phase != CalPhase.Running)
            {
                Phase = CalPhase.Running;
                Finish("持续校准已开启", true);
            }
            else if (snapped) Notify("检测到位置变化，已自动对齐", true);

            if (!Engine.NeedsRelock && (snapped || now - lastSave > 10.0))
            {
                lastSave = now;
                SaveProfile(Tracker, Engine.WorldTransform, Engine.MountTransform);
                if (Engine.MountConfirmed)
                {
                    SaveMount(Tracker, Engine.MountTransform);
                    SaveTilt(new Vec3(Engine.TiltX, 0, Engine.TiltZ));
                }
                if (Engine.LatencyKnown) SaveLatency(Engine.EstimatedLatencyMs);
            }
        }

        // Find out from the movement which tracker is on the headset, whatever was remembered
        void Search(double now, string why)
        {
            if (Phase == CalPhase.Running) { hasBackup = HasApplied; backup = AppliedWorld; }     // what worked last is what stopping goes back to
            skipRemembered = true;
            relockSince = -1;
            Tracker = "";
            matcher = new MotionMatcher();
            detectSince = now;
            Phase = CalPhase.Detecting;
            Notify(why, false);
        }

        void BeginSolve()
        {
            Phase = CalPhase.Solving;
            solveState = 1;
            int id = solveId;
            var batch = Batch;
            ThreadPool.QueueUserWorkItem(delegate
            {
                SE3 w = SE3.Identity, m = SE3.Identity;
                bool ok = false;
                try { ok = batch.Solve(out w, out m); } catch { }
                if (id != solveId) return;
                solvedW = w; solvedM = m;
                solveState = ok ? 2 : 3;
            });
        }

        void PollSolve(double now)
        {
            if (solveState == 2)
            {
                solveState = 0;
                if (!ApplyWorld(solvedW, now)) { solveState = 2; InputText = "等待" + OutputName + "…"; return; }
                Phase = CalPhase.Idle;
                SaveProfile(Tracker, solvedW, solvedM);
                SaveTilt(new Vec3(Batch.TiltX, 0, Batch.TiltZ));
                if (Target == TargetHmd) { SaveMount(Tracker, solvedM); SaveLatency(Batch.EstimatedLatencyMs); }
                Finish("校准完成，误差 " + Batch.RmsPosMm.ToString("F1") + " 毫米", true);
            }
            else if (solveState == 3)
            {
                solveState = 0;
                Phase = CalPhase.Idle;
                bool back = Restore();
                Finish((Batch.Slipped ? "UTK 和" + TargetName(Target) + "之间滑动了，请固定紧再试一次"
                    : "校准没有成功，请把 UTK 和" + TargetName(Target) + "固定紧，动作大一点再试") + (back ? "（已恢复原来的校准）" : ""), false);
            }
        }

        // 0..100 for the progress bar
        public int Progress
        {
            get
            {
                switch (Phase)
                {
                    case CalPhase.Detecting: return (int)(matcher.MoveProgress * 30);
                    case CalPhase.Collecting:
                        return 30 + (int)(65 * (Continuous ? Engine.Progress : Batch.Progress));
                    case CalPhase.Solving: return 97;
                    case CalPhase.Running: return 100;
                    default: return 0;
                }
            }
        }

        // What the user should do now, in one sentence
        public string Instruction(double now)
        {
            if (Phase == CalPhase.Idle) return LastResult;
            if (Phase == CalPhase.Clearing) return WaitText.Length > 0 ? WaitText : "正在连接" + OutputName + "…";
            if (InputLost && Phase != CalPhase.Solving) return InputText;
            bool hmd = Target == TargetHmd;
            if (Phase == CalPhase.Detecting)
            {
                if (matcher.Ambiguous && now - detectSince > 8.0)
                    return hmd ? "还分不清是哪台，请多点几下头；并确认 UTK 已固定在头显上"
                               : "还分不清是哪台，请把 UTK 贴紧" + TargetName(Target) + "，朝不同方向转动";
                return hmd ? "请左右转头，再点几下头，正在识别头上的 UTK" : "请把 UTK 贴紧" + TargetName(Target) + "，一起慢慢画 8 字";
            }
            if (Phase == CalPhase.Solving) return "正在计算…";
            if (Phase == CalPhase.Running)
                return !Engine.NeedsRelock ? "持续校准中，正常游玩即可"
                    : Engine.NotRigid ? "UTK 没有跟着头显动，请确认它固定在头显上" : "UTK 的佩戴位置变了，请左右转头、点头";
            if (Continuous && Engine.MountUnverified) return "正在对齐，请保持头部平稳一秒";
            if (Continuous ? Engine.NotRigid : Batch.NotRigid) return "UTK 没有跟着" + TargetName(Target) + "动，请贴紧或固定好";
            if (!Continuous && Batch.NeedsMore) return hmd ? "还差一点：请左右转头，再上下点头" : "还差一点：请换个方向翻转手腕";
            if (!hmd) return Batch.Progress > 0.8 ? "快好了，请再换个方向翻转手腕" : "贴紧" + TargetName(Target) + "，慢慢画 8 字并翻转手腕";
            double nod = Continuous ? Engine.NodDeg : Batch.NodDeg, turn = Continuous ? Engine.TurnDeg : Batch.TurnDeg;
            if (turn >= 25 && nod < 15) return "很好，再上下点几下头";
            if (nod >= 15 && turn < 25) return "很好，再左右转转头";
            return "请慢慢左右转头、上下点头";
        }
    }

    // Remembered between sessions: where each tracker sits on the headset, and whether to start by itself.
    public static class SpaceCalSettings
    {
        static readonly object sync = new object();
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        public static string FilePath = Path.Combine(HubData.Dir, "space_cal_settings.json");

        static Dictionary<string, object> Read()
        {
            try
            {
                var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(FilePath, Encoding.UTF8));
                if (d != null) return d;
            }
            catch { }
            return new Dictionary<string, object>();
        }

        static void Write(Dictionary<string, object> d)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, Json.Serialize(d), new UTF8Encoding(false));
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
        }

        public static bool GetFlag(string name, bool def)
        {
            lock (sync) { object v; return Read().TryGetValue(name, out v) && v is bool ? (bool)v : def; }
        }

        public static void SetFlag(string name, bool value)
        {
            lock (sync) { var d = Read(); d[name] = value; Write(d); }
        }

        public static Vec3? MapTilt
        {
            get
            {
                lock (sync)
                {
                    object v;
                    var a = Read().TryGetValue("mapTilt", out v) ? v as System.Collections.ArrayList : null;
                    if (a == null || a.Count != 2) return null;
                    try
                    {
                        var t = new Vec3(Convert.ToDouble(a[0]), 0, Convert.ToDouble(a[1]));
                        return t.Norm() < 0.05 ? (Vec3?)t : null;
                    }
                    catch { return null; }
                }
            }
            set { lock (sync) { var d = Read(); d["mapTilt"] = new[] { Math.Round(value.Value.X, 6), Math.Round(value.Value.Z, 6) }; Write(d); } }
        }

        public static double LatencyMs
        {
            get
            {
                lock (sync)
                {
                    object v;
                    double d;
                    if (!Read().TryGetValue("latencyMs", out v) || v == null) return double.NaN;
                    try { d = Convert.ToDouble(v); } catch { return double.NaN; }
                    return d >= -40 && d <= 160 ? d : double.NaN;
                }
            }
            set { lock (sync) { var d = Read(); d["latencyMs"] = Math.Round(value, 1); Write(d); } }
        }

        public static string LastHeadTracker
        {
            get { lock (sync) { object v; return Read().TryGetValue("lastHeadTracker", out v) && v != null ? v.ToString() : ""; } }
        }

        public static SE3? LoadMount(string serial)
        {
            lock (sync)
            {
                object v;
                var mounts = Read().TryGetValue("headMounts", out v) ? v as Dictionary<string, object> : null;
                if (mounts == null || !mounts.TryGetValue(serial, out v)) return null;
                var a = v as System.Collections.ArrayList;
                if (a == null || a.Count != 7) return null;
                var n = new double[7];
                for (int i = 0; i < 7; i++) n[i] = Convert.ToDouble(a[i]);
                return new SE3(new Quat(n[0], n[1], n[2], n[3]), new Vec3(n[4], n[5], n[6]));
            }
        }

        public static void SaveMount(string serial, SE3 m)
        {
            if (string.IsNullOrEmpty(serial)) return;
            lock (sync)
            {
                var d = Read();
                object v;
                var mounts = d.TryGetValue("headMounts", out v) ? v as Dictionary<string, object> : null;
                if (mounts == null) d["headMounts"] = mounts = new Dictionary<string, object>();
                d["lastHeadTracker"] = serial;
                mounts[serial] = new[] { m.R.W, m.R.X, m.R.Y, m.R.Z, m.T.X, m.T.Y, m.T.Z };
                Write(d);
            }
        }
    }
}
