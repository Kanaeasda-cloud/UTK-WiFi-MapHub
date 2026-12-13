// UtkPoseRelay.exe: sits between the WiFi bridge and its SteamVR driver and adds the space calibration to every pose,
// so that no SpaceCalibrator driver is needed. Started by hub_server.py together with the bridge service; hub_server.py
// and the VR overlay start it again should it ever stop. Ends by itself when the bridge is gone and no poses come.
//
//   UtkPoseRelay.exe [--listen PORT --forward PORT] [--state FILE] [--no-exit] [--keep-turn]

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace UtkVrOverlay
{
    static class PoseRelay
    {
        const int BridgeApiPort = 19006;
        static readonly object sync = new object();
        static string stateFile;
        static bool on;
        static SE3 world = SE3.Identity;
        static bool unsaved, savedOn;
        static int savedTick;
        static volatile int poseTick = Environment.TickCount;

        static int Main(string[] args)
        {
            var cfg = PoseRelayConfig.Load();
            stateFile = Path.Combine(HubData.Dir, "pose_relay_offset.json");
            bool exitWithBridge = true;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--listen" && i + 1 < args.Length) cfg.Listen = int.Parse(args[++i]);
                else if (args[i] == "--forward" && i + 1 < args.Length) cfg.Forward = int.Parse(args[++i]);
                else if (args[i] == "--state" && i + 1 < args.Length) stateFile = args[++i];
                else if (args[i] == "--no-exit") exitWithBridge = false;
                else if (args[i] == "--keep-turn") cfg.FixTurn = false;
            }
            if (cfg.Listen == cfg.Forward) return 2;

            var rx = PoseRelayClient.NewSocket();
            rx.ExclusiveAddressUse = true;
            rx.ReceiveBufferSize = 1 << 20;
            try { rx.Bind(new IPEndPoint(IPAddress.Loopback, cfg.Listen)); }
            catch (SocketException) { return 3; }       // already running, or the port is taken
            var tx = PoseRelayClient.NewSocket();
            tx.Connect(new IPEndPoint(IPAddress.Loopback, cfg.Forward));

            LoadState();
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            new Thread(() => Background(exitWithBridge)) { IsBackground = true }.Start();
            Loop(rx, tx, cfg.FixTurn);
            return 0;
        }

        static void Loop(Socket rx, Socket tx, bool fixTurn)
        {
            var buf = new byte[2048];
            var answer = new byte[PoseRelayPacket.AnswerSize];
            EndPoint from = new IPEndPoint(IPAddress.Loopback, 0);
            long poses = 0, unknown = 0, last = 0;
            while (true)
            {
                int n;
                try { n = rx.ReceiveFrom(buf, ref from); }
                catch (SocketException) { Thread.Sleep(1); continue; }

                if (PoseRelayPacket.Is(buf, n, 'C'))
                {
                    if (n < PoseRelayPacket.RequestSize) continue;
                    SE3 w;
                    if (buf[5] == 2 && PoseRelayPacket.ReadTransform(buf, out w))
                        lock (sync)
                        {
                            on = buf[8] != 0;
                            world = on ? w : SE3.Identity;
                            unsaved = true;
                        }
                    PoseRelayPacket.Head(answer, 'R', buf[5], BitConverter.ToUInt16(buf, 6), on, world);
                    int age = last == 0 ? -1 : (int)Math.Min(int.MaxValue, (Stopwatch.GetTimestamp() - last) * 1000.0 / Stopwatch.Frequency);
                    BitConverter.GetBytes(poses).CopyTo(answer, PoseRelayPacket.RequestSize);
                    BitConverter.GetBytes(age).CopyTo(answer, PoseRelayPacket.RequestSize + 8);
                    BitConverter.GetBytes(unknown).CopyTo(answer, PoseRelayPacket.RequestSize + 12);
                    try { rx.SendTo(answer, from); } catch (SocketException) { }
                    if (buf[5] == 3) { SaveState(); return; }
                    continue;
                }

                int kind = PoseRelayPacket.Correct(buf, n, on, world, fixTurn);     // both are only changed on this thread
                if (kind != 0) { poses++; last = Stopwatch.GetTimestamp(); poseTick = Environment.TickCount; }
                if (kind < 0) unknown++;
                try { tx.Send(buf, n, SocketFlags.None); } catch (SocketException) { }
            }
        }

        // ---- the offset survives a restart

        static void LoadState()
        {
            try
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(stateFile, Encoding.UTF8));
                if (!(d["on"] is bool) || !(bool)d["on"]) return;
                var a = (System.Collections.ArrayList)d["world"];
                var raw = new byte[PoseRelayPacket.RequestSize];
                for (int i = 0; i < 7; i++) BitConverter.GetBytes(Convert.ToDouble(a[i])).CopyTo(raw, 9 + 8 * i);
                SE3 w;
                if (!PoseRelayPacket.ReadTransform(raw, out w)) return;
                world = w;
                on = savedOn = true;
            }
            catch { }
        }

        static void SaveState()
        {
            bool o; SE3 w;
            lock (sync) { if (!unsaved) return; unsaved = false; o = on; w = world; }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(stateFile)));
                string tmp = stateFile + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(new Dictionary<string, object>
                {
                    { "on", o }, { "world", new[] { w.R.W, w.R.X, w.R.Y, w.R.Z, w.T.X, w.T.Y, w.T.Z } }
                }), new UTF8Encoding(false));
                if (File.Exists(stateFile)) File.Replace(tmp, stateFile, null); else File.Move(tmp, stateFile);
                savedOn = o;
                savedTick = Environment.TickCount;
            }
            catch { lock (sync) unsaved = true; }
        }

        static void Background(bool exitWithBridge)
        {
            int gone = 0;
            while (true)
            {
                Thread.Sleep(1000);
                if (on != savedOn || unchecked(Environment.TickCount - savedTick) > 5000) SaveState();
                if (!exitWithBridge) continue;
                bool there = true;
                try
                {
                    there = false;
                    foreach (var ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                        if (ep.Port == BridgeApiPort) { there = true; break; }
                }
                catch { there = true; }
                gone = there || unchecked(Environment.TickCount - poseTick) < 90000 ? 0 : gone + 1;
                if (gone > 30) { SaveState(); Environment.Exit(0); }
            }
        }
    }
}
