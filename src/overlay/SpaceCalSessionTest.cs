// Simulated-pose tests for SpaceCalSession (no SteamVR needed): test_calibration.bat
using System;
using System.Collections.Generic;
using System.Threading;

namespace UtkVrOverlay
{
    static class SpaceCalSessionTest
    {
        // A player: head on a body that turns and walks, UTKs on head, waist and foot. UTK poses lag and arrive at 50 Hz.
        class Sim
        {
            public double T;
            public double Activity = 1.0;       // 0 = standing still
            public bool NodOk = true;
            public SE3 World = new SE3(Quat.Exp(new Vec3(0.01, 2.1, -0.015)), new Vec3(1.4, 0.25, -0.8));   // UTK -> SteamVR
            public SE3 HeadMount = new SE3(Quat.Exp(new Vec3(0.4, 0.3, -1.2)), new Vec3(0.02, 0.12, 0.05));
            public string HeadSerial = "HEAD", OnFoot = "FOOT";
            public bool HeadsetOff;
            public SE3 DriverOffset = SE3.Identity;
            public bool DriverOn;
            public bool DriverReachable = true;
            public readonly SpaceCalSession S = new SpaceCalSession();
            public readonly Dictionary<string, SE3> Mounts = new Dictionary<string, SE3>();
            public string Last = "";
            public Vec3? Tilt;
            public double Latency = double.NaN;
            public readonly List<string> Notes = new List<string>();
            readonly Random rng = new Random(7);
            readonly SE3 originalWorld;
            public bool Smoothed;                // offset is added before the filter of the bridge's SteamVR driver (pose relay)
            readonly Dictionary<string, SE3> filter = new Dictionary<string, SE3>();
            double nextPacket;
            SE3 frozen;
            bool wasOff;
            double phase;                        // advances with activity, so that motion stops smoothly

            public Sim()
            {
                originalWorld = World;
                S.Apply = delegate(bool on, SE3 w) { if (!DriverReachable) return false; DriverOn = on; DriverOffset = w; return true; };
                S.LoadMount = delegate(string sn) { SE3 m; return Mounts.TryGetValue(sn, out m) ? (SE3?)m : null; };
                S.SaveMount = delegate(string sn, SE3 m) { Mounts[sn] = m; Last = sn; };
                S.LastHeadTracker = delegate { return Last; };
                S.LoadTilt = delegate { return Tilt; };
                S.SaveTilt = delegate(Vec3 v) { Tilt = v; };
                S.LoadLatency = delegate { return Latency; };
                S.SaveLatency = delegate(double ms) { Latency = ms; };
                S.Notify = delegate(string t, bool ok) { Notes.Add(T.ToString("F1") + "s " + t); };
            }

            Vec3 Noise(double s) { return new Vec3(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, rng.NextDouble() - 0.5) * (2 * s); }

            SE3 Body(double p)
            {
                return new SE3(Quat.Exp(new Vec3(0, 0.9 * Math.Sin(p * 0.35), 0)), new Vec3(0.3 * Math.Sin(p * 0.3), 1.0, 0.25 * Math.Cos(p * 0.23)));
            }
            // physical frame = SteamVR frame as it was at the start
            SE3 Head(double p)
            {
                double nod = NodOk ? 0.38 : 0.01;
                var rel = new SE3(Quat.Exp(new Vec3(0, 0.7 * Math.Sin(p * 0.8), 0)) * Quat.Exp(new Vec3(nod * Math.Sin(p * 1.15), 0, 0)), new Vec3(0, 0.6, 0.05));
                return Body(p) * rel;
            }
            SE3 Foot(double p)
            {
                return Body(p) * new SE3(Quat.Exp(new Vec3(0.5 * Math.Sin(p * 1.7), 0.1, 0)), new Vec3(0.15, -0.9, 0.2 * Math.Sin(p * 1.7)));
            }

            public SE3 Recenter = SE3.Identity;   // playspace change on the headset side
            public SE3 TrueWorld { get { return Recenter * World; } }

            public void Run(double seconds, Action each = null)
            {
                double end = T + seconds;
                while (T < end)
                {
                    const double dt = 1.0 / 60;
                    T += dt;
                    phase += dt * Activity;
                    SE3 hmd = Recenter * Head(phase);
                    hmd = new SE3(Quat.Exp(Noise(0.0008)) * hmd.R, hmd.T + Noise(0.0006));
                    if (HeadsetOff) { if (!wasOff) frozen = hmd; hmd = frozen; }
                    wasOff = HeadsetOff;

                    double tu = phase - 0.030 * Activity;
                    SE3 inv = originalWorld.Inverse();
                    var seen = new Dictionary<string, SE3>();
                    foreach (var kv in new Dictionary<string, SE3> {
                        { HeadSerial, Head(tu) * HeadMount },
                        { "WAIST", Body(tu) * new SE3(Quat.Exp(new Vec3(0.2, 0, 0)), new Vec3(0, 0, 0.1)) },
                        { OnFoot, Foot(tu) } })
                    {
                        SE3 raw = inv * kv.Value;
                        raw = new SE3(Quat.Exp(Noise(0.002)) * raw.R, raw.T + Noise(0.0015));
                        SE3 p = DriverOn ? DriverOffset * raw : raw, f;
                        if (Smoothed)
                        {
                            // 50 Hz packets, then the filter with its slowest settings
                            if (!filter.TryGetValue(kv.Key, out f)) f = p;
                            else if (T >= nextPacket) f = new SE3(Quat.Slerp(f.R, p.R, 0.45), f.T + (p.T - f.T) * 0.35);
                            filter[kv.Key] = f;
                            p = f;
                        }
                        seen[kv.Key] = p;
                    }
                    if (T >= nextPacket) nextPacket = T + 0.02;
                    S.Step(T, hmd, seen);
                    if (S.Phase == CalPhase.Solving) Thread.Sleep(5);
                    if (each != null) each();
                }
            }

            public double RunUntil(Func<bool> done, double limit)
            {
                double t0 = T;
                while (T - t0 < limit && !done()) Run(1.0 / 60);
                return done() ? T - t0 : -1;
            }

            // error of the applied offset where it matters: at the trackers, about 1 m around the player
            public double ErrMm()
            {
                if (!DriverOn) return 9999;
                double e = 0;
                foreach (var v in new[] { new Vec3(0.2, 0.1, 0.1), new Vec3(-0.2, 1.0, 0), new Vec3(0, 1.7, 0.2) })
                {
                    Vec3 raw = originalWorld.Inverse().R.Rotate(v) + originalWorld.Inverse().T;
                    Vec3 a = DriverOffset.R.Rotate(raw) + DriverOffset.T, b = Recenter.R.Rotate(v) + Recenter.T;
                    e = Math.Max(e, (a - b).Norm());
                }
                return e * 1000;
            }
        }

        static int failed;
        static void Check(string name, bool ok, string detail)
        {
            Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + "  [" + detail + "]");
            if (!ok) failed++;
        }

        // SpaceCalibrator's driver reads messages into memory that still holds something. What we leave out, it makes up.
        static void DriverMessage(uint version)
        {
            string name = "utk_caltest_" + System.Diagnostics.Process.GetCurrentProcess().Id + "_" + version;
            int size = version >= 3 ? 88 : 80, got = 0; bool whole = false; var memory = new byte[size];
            var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Message);
            var t = new System.Threading.Thread((System.Threading.ThreadStart)delegate
            {
                server.WaitForConnection();
                for (int i = 0; i < 2; i++)
                {
                    for (int k = 0; k < size; k++) memory[k] = 0xCD;
                    got = server.Read(memory, 0, size);
                    whole = server.IsMessageComplete;
                    var answer = new byte[8];
                    BitConverter.GetBytes(memory[0] == 1 ? 1 : 2).CopyTo(answer, 0);
                    BitConverter.GetBytes(version).CopyTo(answer, 4);
                    server.Write(answer, 0, 8);
                }
            }) { IsBackground = true };
            t.Start();
            bool ok;
            using (var ipc = new SpaceCalIpcClient { PipeName = name }) ok = ipc.SetDeviceTransform(5, false, SE3.Identity, 1.0);
            t.Join(2000);
            Check("SpaceCalibrator driver version " + version + " gets a whole message and hides nothing", ok && whole && got == size && (size == 80 || memory[80] == 0 && memory[81] == 0), got + " bytes");
        }

        static int Main()
        {
            // 1. Another program's offset is in the driver; the headset tracker is found among three and calibrated
            var s = new Sim();
            s.DriverOn = true;
            s.DriverOffset = s.World;          // what SpaceCalibrator had set
            s.S.StartContinuous("", s.T);
            double t = s.RunUntil(() => s.S.Phase == CalPhase.Running, 60);
            Check("continuous start, foreign offset in the driver", t > 0 && s.S.Tracker == "HEAD", "locked after " + t.ToString("F1") + "s on " + s.S.Tracker);
            s.Run(20);
            Check("  accuracy after 20 s", s.ErrMm() < 15, s.ErrMm().ToString("F1") + " mm");
            double worst = 0;
            s.Run(60, delegate { worst = Math.Max(worst, s.ErrMm()); });
            Check("  stays accurate for 60 s", worst < 15 && s.S.Engine.JumpCount == 0, "worst " + worst.ToString("F1") + " mm, jumps " + s.S.Engine.JumpCount);

            // 2. Headset recentered during play
            s.Recenter = new SE3(Quat.Exp(new Vec3(0, 0.7, 0)), new Vec3(0.9, 0.0, -0.6));
            t = s.RunUntil(() => s.ErrMm() < 40, 30);
            Check("recenter is corrected", t > 0 && t < 4, "after " + t.ToString("F1") + "s");
            s.Run(25);
            Check("  accuracy afterwards", s.ErrMm() < 15 && !s.S.Engine.NeedsRelock, s.ErrMm().ToString("F1") + " mm");

            // 3. Headset taken off, its pose freezes while the tracker moves
            double before = s.ErrMm();
            s.HeadsetOff = true; s.Run(20);
            Check("headset off: nothing changes", Math.Abs(s.ErrMm() - before) < 5 && s.S.InputLost, s.S.Instruction(s.T));
            s.HeadsetOff = false; s.Run(5);
            Check("  and on again", s.ErrMm() < 20, s.ErrMm().ToString("F1") + " mm");

            // 4. Tracker slips on the headset by 5 cm and 25 degrees
            s.HeadMount = new SE3(Quat.Exp(new Vec3(0.1, 0.4, 0)) * s.HeadMount.R, s.HeadMount.T + new Vec3(0.03, -0.04, 0.01));
            t = s.RunUntil(() => s.ErrMm() < 20 && !s.S.Engine.NeedsRelock && (s.S.Engine.MountTransform.T - s.HeadMount.T).Norm() < 0.02, 60);
            Check("tracker moved on the headset is relearned", t > 0, "after " + t.ToString("F1") + "s");
            s.Run(20);
            Check("  accuracy afterwards", s.ErrMm() < 15, s.ErrMm().ToString("F1") + " mm");

            // 5. Next day: other playspace, remembered mount, the player just stands there
            s.S.Stop();
            Check("stop keeps the offset", s.DriverOn && !s.S.Active, s.S.LastResult);
            s.Recenter = new SE3(Quat.Exp(new Vec3(0, -1.2, 0)), new Vec3(-0.4, 0.1, 0.5));
            s.DriverOn = false; s.Activity = 0.05;
            s.S.StartContinuous("", s.T);
            t = s.RunUntil(() => s.S.Phase == CalPhase.Running, 30);
            Check("quick start without moving", t > 0 && t < 4 && s.ErrMm() < 40, "after " + t.ToString("F1") + "s, " + s.ErrMm().ToString("F1") + " mm");
            s.Activity = 1; s.Run(30);
            Check("  accuracy once moving", s.ErrMm() < 15, s.ErrMm().ToString("F1") + " mm");

            // 6. The remembered tracker is on the foot today, another one is on the headset
            s = new Sim(); s.HeadSerial = "NEW";
            s.Last = "FOOT"; s.Mounts["FOOT"] = new SE3(Quat.Exp(new Vec3(0.2, 0.1, 0)), new Vec3(0, 0.1, 0));
            s.S.StartContinuous("", s.T);
            t = s.RunUntil(() => s.S.Tracker == "NEW" && s.S.Phase == CalPhase.Running, 120);
            Check("wrong remembered tracker is replaced", t > 0, "after " + t.ToString("F1") + "s");
            s.Run(20);
            Check("  accuracy", s.ErrMm() < 15, s.ErrMm().ToString("F1") + " mm");

            // 7. One-shot with the headset as target
            s = new Sim();
            s.S.StartOnce(SpaceCalSession.TargetHmd, "", 250, s.T);
            t = s.RunUntil(() => !s.S.Active, 90);
            Check("one-shot, headset as target", t > 0 && s.S.LastResultOk && s.ErrMm() < 15, t.ToString("F1") + "s, " + s.ErrMm().ToString("F1") + " mm, " + s.S.LastResult);
            Check("  remembers the mount for continuous", s.Mounts.ContainsKey("HEAD"), s.Last);

            // 8. Turning left and right only must not give a (wrong) result
            s = new Sim(); s.NodOk = false;
            s.S.StartContinuous("HEAD", s.T);
            s.Run(40);
            Check("no lock without nodding", s.S.Phase == CalPhase.Collecting, s.S.Instruction(s.T));
            s.NodOk = true;
            t = s.RunUntil(() => s.S.Phase == CalPhase.Running, 40);
            s.Run(20);
            Check("  locks after nodding", t > 0 && s.ErrMm() < 20, t.ToString("F1") + "s, " + s.ErrMm().ToString("F1") + " mm");

            // 9. Cancel puts the previous offset back; the driver may be missing for a while
            s.S.StartOnce(SpaceCalSession.TargetHmd, "HEAD", 250, s.T);
            s.Run(1);
            bool cleared = !s.DriverOn;
            s.S.Stop();
            Check("cancel restores the previous offset", cleared && s.DriverOn && s.ErrMm() < 20, s.S.LastResult);
            s = new Sim(); s.DriverReachable = false;
            s.S.StartContinuous("", s.T); s.Run(3);
            bool waiting = s.S.Phase == CalPhase.Clearing;
            s.DriverReachable = true;
            t = s.RunUntil(() => s.S.Phase == CalPhase.Running, 60);
            Check("waits for the driver", waiting && t > 0, t.ToString("F1") + "s");

            // 10. Through the pose relay: the offset passes the smoothing filter of the bridge's driver
            s = new Sim { Smoothed = true }; s.S.OutputIsSmoothed = true;
            s.DriverOn = true; s.DriverOffset = s.World;
            s.S.StartContinuous("", s.T);
            t = s.RunUntil(() => s.S.Phase == CalPhase.Running, 60);
            s.Run(30);
            Check("relay: continuous", t > 0 && s.ErrMm() < 20, "locked after " + t.ToString("F1") + "s, " + s.ErrMm().ToString("F1") + " mm");
            s.Recenter = new SE3(Quat.Exp(new Vec3(0, 0.7, 0)), new Vec3(0.9, 0.0, -0.6));
            t = s.RunUntil(() => s.ErrMm() < 40, 30);
            worst = 0;
            s.Run(5);
            s.Run(40, delegate { worst = Math.Max(worst, s.ErrMm()); });
            Check("relay: recenter", t > 0 && t < 4 && worst < 30 && s.S.Engine.JumpCount <= 2, "after " + t.ToString("F1") + "s, then worst " + worst.ToString("F1") + " mm, jumps " + s.S.Engine.JumpCount);
            s.S.Stop();
            s.S.StartOnce(SpaceCalSession.TargetHmd, "", 250, s.T);
            t = s.RunUntil(() => !s.S.Active, 90);
            Check("relay: one-shot", t > 0 && s.S.LastResultOk && s.ErrMm() < 20, t.ToString("F1") + "s, " + s.ErrMm().ToString("F1") + " mm");
            double worstMm = 0;
            s.S.StartContinuous("", s.T);
            t = s.RunUntil(() => { worstMm = Math.Max(worstMm, s.ErrMm()); return s.S.Phase == CalPhase.Running; }, 60);
            Check("relay: a new run goes on with the old offset until it knows better", t > 0 && worstMm < 20 && s.DriverOn, "worst " + worstMm.ToString("F1") + " mm");
            s.S.Stop();
            s.S.Adopt(true, s.World);
            Check("relay: offset from before is taken over", s.S.HasApplied, "");

            // 11. The same tracker, strapped on quite differently: its old mount is no use, it has to be learned again
            s = new Sim(); s.Last = "HEAD"; s.Mounts["HEAD"] = new SE3(s.HeadMount.R * Quat.Exp(new Vec3(0.5, 0.4, 0.3)), s.HeadMount.T + new Vec3(0.04, 0, 0));
            s.S.StartContinuous("", s.T);
            t = s.RunUntil(() => s.S.Phase == CalPhase.Running, 60);
            s.Run(10);
            Check("strapped on quite differently: learned again", t > 0 && t < 20 && s.S.Tracker == "HEAD" && s.ErrMm() < 15, "after " + t.ToString("F1") + "s, " + s.ErrMm().ToString("F1") + " mm");
            s = new Sim(); s.Mounts["HEAD"] = new SE3(s.HeadMount.R * Quat.Exp(new Vec3(0.5, 0.4, 0.3)), s.HeadMount.T);
            s.S.StartContinuous("HEAD", s.T);
            t = s.RunUntil(() => s.S.Phase == CalPhase.Running, 60);
            s.Run(10);
            Check("  also when the tracker was chosen by hand", t > 0 && t < 20 && s.ErrMm() < 15, "after " + t.ToString("F1") + "s, " + s.ErrMm().ToString("F1") + " mm");

            // 12. The tracker falls off after a while, then the player stops: the last good offset stays, not the one from before
            s = new Sim { Smoothed = true }; s.S.OutputIsSmoothed = true;
            s.S.Adopt(true, new SE3(Quat.Exp(new Vec3(0, 1, 0)), new Vec3(2, 0, 2))); s.DriverOn = true; s.DriverOffset = s.S.AppliedWorld;
            s.S.StartContinuous("", s.T);
            s.RunUntil(() => s.S.Phase == CalPhase.Running, 60);
            s.Run(10);
            s.HeadSerial = "GONE"; s.OnFoot = "HEAD";       // now moves with the foot
            t = s.RunUntil(() => s.S.Phase == CalPhase.Detecting, 40);
            double left = s.ErrMm();
            s.S.Stop();
            s.Run(1);
            Check("tracker falls off, then stop: the last good offset stays", t > 0 && s.ErrMm() < 60, "noticed after " + t.ToString("F1") + "s, " + left.ToString("F0") + " mm then, " + s.ErrMm().ToString("F0") + " mm after stopping");

            foreach (uint v in new uint[] { 2, 3, 4 }) DriverMessage(v);
            Console.WriteLine(failed == 0 ? "ALL PASS" : failed + " FAILED");
            return failed == 0 ? 0 : 1;
        }
    }
}
