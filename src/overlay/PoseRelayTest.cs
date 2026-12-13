// Runs the real UtkPoseRelay.exe between a simulated bridge and a simulated SteamVR driver: test_relay.bat
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace UtkVrOverlay
{
    static class PoseRelayTest
    {
        const int Listen = 25567, Forward = 25557;
        static int failed;
        static readonly Random rng = new Random(3);

        static void Check(string name, bool ok, string detail)
        {
            Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + "  [" + detail + "]");
            if (!ok) failed++;
        }

        static Vec3 V(double s) { return new Vec3(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, rng.NextDouble() - 0.5) * (2 * s); }

        // As utk_keepalive_server.py builds it: struct "<4sBBHHQQq13f" inside the serial envelope
        static byte[] Pose(string serial, int seq, SE3 p, Vec3 vel, Vec3 ang)
        {
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("UTKS")); w.Write((byte)1); w.Write((byte)serial.Length); w.Write(Encoding.ASCII.GetBytes(serial));
            w.Write(Encoding.ASCII.GetBytes("UTKP")); w.Write((byte)1); w.Write((byte)seq); w.Write((ushort)2); w.Write((ushort)777);
            w.Write((ulong)123456789012345); w.Write((ulong)123456789000000); w.Write((long)987654321);
            foreach (double d in new[] { p.T.X, p.T.Y, p.T.Z, p.R.X, p.R.Y, p.R.Z, p.R.W, vel.X, vel.Y, vel.Z, ang.X, ang.Y, ang.Z }) w.Write((float)d);
            return ms.ToArray();
        }

        static SE3 Read(byte[] d, out Vec3 vel, out Vec3 ang)
        {
            int f = 6 + d[5] + 34;
            var v = new double[13];
            for (int i = 0; i < 13; i++) v[i] = BitConverter.ToSingle(d, f + 4 * i);
            vel = new Vec3(v[7], v[8], v[9]); ang = new Vec3(v[10], v[11], v[12]);
            return new SE3(new Quat(v[6], v[3], v[4], v[5]), new Vec3(v[0], v[1], v[2]));
        }

        // The driver turns every tracker by 180 degrees about its own X axis (ApplyQuaternionHandednessFix)
        static SE3 Driver(SE3 p) { return new SE3(p.R * new Quat(0, 1, 0, 0), p.T); }

        static Process Start(string state)
        {
            var p = Process.Start(new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "UtkPoseRelay.exe"),
                "--listen " + Listen + " --forward " + Forward + " --no-exit --state \"" + state + "\"") { UseShellExecute = false, CreateNoWindow = true });
            var c = new PoseRelayClient(Listen);
            for (int i = 0; i < 50 && c.Status() == null; i++) Thread.Sleep(50);
            c.Dispose();
            return p;
        }

        static int Main()
        {
            string state = Path.Combine(Path.GetTempPath(), "utk_relay_test_" + Guid.NewGuid().ToString("N") + ".json");
            Process relay = Start(state);
            try
            {
                var bridge = PoseRelayClient.NewSocket();
                var to = new IPEndPoint(IPAddress.Loopback, Listen);
                var client = new PoseRelayClient(Listen);
                var buf = new byte[2048];

                // SteamVR is not running yet: the relay has to survive packets that nobody takes
                for (int i = 0; i < 50; i++) { bridge.SendTo(Pose("T1", i, SE3.Identity, Vec3.Zero, Vec3.Zero), to); Thread.Sleep(2); }
                var st = client.Status();
                Check("survives without SteamVR", st != null && st.Poses == 50 && st.Flowing, st == null ? "no answer" : st.Poses + " poses");

                var driver = PoseRelayClient.NewSocket();
                driver.Bind(new IPEndPoint(IPAddress.Loopback, Forward));
                driver.ReceiveTimeout = 500;

                byte[] sent = Pose("FA00J3B00001", 5, new SE3(Quat.Exp(V(1)), V(2)), V(1), V(1));
                bridge.SendTo(sent, to);
                int n = driver.Receive(buf);
                bool same = n == sent.Length;
                int turn = 6 + sent[5] + 34 + 44;
                for (int i = 0; same && i < n; i++) same = buf[i] == sent[i] || i == turn + 3 || i == turn + 7;
                bool turned = BitConverter.ToSingle(buf, turn) == -BitConverter.ToSingle(sent, turn) && BitConverter.ToSingle(buf, turn + 4) == -BitConverter.ToSingle(sent, turn + 4);
                Check("no calibration: only two axes of the turning rate are put right", same && turned, n + " bytes");

                var world = new SE3(Quat.Exp(new Vec3(0.02, 2.2, -0.03)), new Vec3(1.4, 0.2, -3.1));
                Check("takes the offset", client.Set(true, world), "");
                double pos = 0, rot = 0, v = 0; bool head = true;
                for (int i = 0; i < 2000; i++)
                {
                    SE3 p = new SE3(Quat.Exp(V(1.8)), V(4)); Vec3 vel = V(3), ang = V(6);
                    sent = Pose(i % 2 == 0 ? "FA00J3B00001" : "T1", i, p, vel, ang);
                    bridge.SendTo(sent, to);
                    n = driver.Receive(buf);
                    Vec3 gotV, gotA;
                    SE3 got = Driver(Read(buf, out gotV, out gotA)), want = world * Driver(p);     // what the SpaceCalibrator driver gives
                    pos = Math.Max(pos, (got.T - want.T).Norm() * 1000);
                    rot = Math.Max(rot, Quat.AngleDeg(got.R, want.R));
                    v = Math.Max(v, (gotV - world.R.Rotate(vel)).Norm() + (gotA - new Vec3(ang.X, -ang.Y, -ang.Z)).Norm());
                    for (int k = 0; k < 6 + sent[5] + 34; k++) head &= buf[k] == sent[k];
                }
                Check("same result as the SpaceCalibrator driver", pos < 0.01 && rot < 0.1 && v < 1e-4, pos.ToString("F4") + " mm, " + rot.ToString("F3") + " deg");
                Check("  serial, sequence and times untouched", head, "");

                var bat = Encoding.ASCII.GetBytes("UTKS\u0001\u0002T1UTKB\u0001\u0050\u0000\u0000");
                bridge.SendTo(bat, to);
                n = driver.Receive(buf);
                Check("battery passes", n == bat.Length && buf[8] == 'U' && buf[11] == 'B', n + " bytes");
                bridge.SendTo(new byte[] { 1, 2, 3 }, to); driver.Receive(buf);
                bridge.SendTo(Encoding.ASCII.GetBytes("UTKC\u0001"), to);
                Check("broken packets do no harm", client.Status() != null, "");

                // Delay: five trackers at 100 Hz
                var times = new List<double>();
                for (int i = 0; i < 1500; i++)
                {
                    sent = Pose("T" + i % 5, i, SE3.Identity, Vec3.Zero, Vec3.Zero);
                    long t0 = Stopwatch.GetTimestamp();
                    bridge.SendTo(sent, to);
                    driver.Receive(buf);
                    times.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                    if (i % 5 == 4) Thread.Sleep(5);
                }
                times.Sort();
                Check("delay", times[(int)(times.Count * 0.99)] < 2.0, "median " + times[times.Count / 2].ToString("F3") + " ms, 99% " + times[(int)(times.Count * 0.99)].ToString("F3") + " ms, worst " + times[times.Count - 1].ToString("F2") + " ms");

                for (int i = 0; i < 500; i++) bridge.SendTo(Pose("T1", i, SE3.Identity, Vec3.Zero, Vec3.Zero), to);
                int burst = 0;
                try { while (burst < 500) { driver.Receive(buf); burst++; } } catch (SocketException) { }
                Check("burst of 500 packets", burst == 500, burst + " arrived");

                using (var second = Process.Start(new ProcessStartInfo(relay.MainModule.FileName, "--listen " + Listen + " --forward " + Forward + " --no-exit") { UseShellExecute = false, CreateNoWindow = true }))
                    Check("a second relay ends at once", second.WaitForExit(5000) && second.ExitCode == 3, "");

                // Killed while playing
                Thread.Sleep(1500);
                relay.Kill(); relay.WaitForExit();
                Check("no answer once it is gone", client.Status() == null, "");
                var clock = Stopwatch.StartNew();
                relay = Start(state);
                st = client.Status();
                Check("restart keeps the calibration", st != null && st.On && (st.World.T - world.T).Norm() < 1e-9 && Quat.AngleDeg(st.World.R, world.R) < 1e-4, clock.ElapsedMilliseconds + " ms");
                bridge.SendTo(Pose("T1", 1, SE3.Identity, Vec3.Zero, Vec3.Zero), to);
                driver.Receive(buf);
                Vec3 a, b;
                Check("  and goes on", (Read(buf, out a, out b).T - world.T).Norm() < 1e-5, "");
                client.Set(false, SE3.Identity);
                st = client.Status();
                Check("offset off", st != null && !st.On, "");
                Check("ends when asked to", client.Quit() && relay.WaitForExit(3000) && relay.ExitCode == 0, "");

                // Which way do the poses go?
                var flow = new PoseRelayState { AgeMs = 10 }; var quiet = new PoseRelayState { AgeMs = 9000 }; var odd = new PoseRelayState { AgeMs = 10, Unknown = 4 };
                bool c1 = PoseRelayClient.Choose(false, true, flow, true, false) && PoseRelayClient.Choose(true, true, null, false, false)
                    && PoseRelayClient.Choose(true, true, quiet, false, false);
                bool c2 = !PoseRelayClient.Choose(true, true, quiet, true, false) && !PoseRelayClient.Choose(true, false, flow, true, false)
                    && !PoseRelayClient.Choose(false, true, null, true, false) && !PoseRelayClient.Choose(true, true, odd, true, false)
                    && !PoseRelayClient.Choose(true, true, flow, false, true);
                Check("relay or SpaceCalibrator driver", c1 && c2, "");
            }
            finally
            {
                try { relay.Kill(); relay.WaitForExit(); } catch { }
                try { File.Delete(state); } catch { }
            }
            Console.WriteLine(failed == 0 ? "ALL PASS" : failed + " FAILED");
            return failed == 0 ? 0 : 1;
        }
    }
}
