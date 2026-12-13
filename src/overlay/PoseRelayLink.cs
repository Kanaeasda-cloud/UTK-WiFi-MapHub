// What the pose relay (UtkPoseRelay.exe) and the calibration share: the ports, the control packets, and the packet maths.
//
//   tracker -> WiFi bridge -> relay (adds the calibration) -> SteamVR driver of the bridge
//
// hub_server.py decides whether the bridge sends through the relay and writes pose_relay.json.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Web.Script.Serialization;

namespace UtkVrOverlay
{
    public class PoseRelayConfig
    {
        public bool Enabled;
        public int Listen = 5567, Forward = 5557;
        public bool FixTurn = true;         // see PoseRelayPacket.Correct

        public static PoseRelayConfig Load()
        {
            var c = new PoseRelayConfig();
            try
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                    File.ReadAllText(Path.Combine(HubData.Dir, "pose_relay.json"), Encoding.UTF8));
                object v;
                if (d.TryGetValue("enabled", out v) && v is bool) c.Enabled = (bool)v;
                if (d.TryGetValue("listen", out v)) c.Listen = Convert.ToInt32(v);
                if (d.TryGetValue("forward", out v)) c.Forward = Convert.ToInt32(v);
                if (d.TryGetValue("fixTurn", out v) && v is bool) c.FixTurn = (bool)v;
            }
            catch { }
            return c;
        }
    }

    // Control packets, on the same port as the poses:
    //   request  "UTKC", version u8, op u8 (1 status, 2 set offset, 3 quit), id u16, on u8, 7 doubles (qw qx qy qz tx ty tz)
    //   answer   "UTKR", version u8, op u8, id u16, on u8, 7 doubles, poses u64, age of the last pose in ms i32 (-1 never),
    //            poses that could not be corrected u64
    public static class PoseRelayPacket
    {
        public const byte Version = 1;
        public const int RequestSize = 9 + 56, AnswerSize = RequestSize + 8 + 4 + 8;

        public static bool Is(byte[] d, int n, char kind)
        {
            return n >= 5 && d[0] == 'U' && d[1] == 'T' && d[2] == 'K' && d[3] == kind && d[4] == Version;
        }

        public static void Head(byte[] d, char kind, byte op, ushort id, bool on, SE3 w)
        {
            d[0] = (byte)'U'; d[1] = (byte)'T'; d[2] = (byte)'K'; d[3] = (byte)kind; d[4] = Version; d[5] = op;
            BitConverter.GetBytes(id).CopyTo(d, 6);
            d[8] = (byte)(on ? 1 : 0);
            var v = new[] { w.R.W, w.R.X, w.R.Y, w.R.Z, w.T.X, w.T.Y, w.T.Z };
            for (int i = 0; i < 7; i++) BitConverter.GetBytes(v[i]).CopyTo(d, 9 + 8 * i);
        }

        // false when the numbers cannot be a transform
        public static bool ReadTransform(byte[] d, out SE3 w)
        {
            var v = new double[7];
            w = SE3.Identity;
            for (int i = 0; i < 7; i++)
            {
                v[i] = BitConverter.ToDouble(d, 9 + 8 * i);
                if (double.IsNaN(v[i]) || double.IsInfinity(v[i])) return false;
            }
            double n = v[0] * v[0] + v[1] * v[1] + v[2] * v[2] + v[3] * v[3];
            if (n < 0.5 || n > 2.0 || Math.Abs(v[4]) > 1000 || Math.Abs(v[5]) > 1000 || Math.Abs(v[6]) > 1000) return false;
            w = new SE3(new Quat(v[0], v[1], v[2], v[3]), new Vec3(v[4], v[5], v[6]));
            return true;
        }

        // Moves one pose packet of the bridge ("UTKS" envelope around a "UTKP" pose) by w, in place, if on.
        // fixTurn: the driver turns every tracker by 180 degrees about its X axis, but not the rate at which it turns, which is
        // measured in the tracker's own frame. Two of its axes then point the wrong way and SteamVR, which looks ahead with it,
        // turns the tracker back instead of on. Reversing these two here makes both agree again.
        // Returns 1 corrected, 0 not a pose (battery etc., to be passed on), -1 a pose in a format that is not understood.
        public static int Correct(byte[] d, int n, bool on, SE3 w, bool fixTurn)
        {
            if (n < 6 || d[0] != 'U' || d[1] != 'T' || d[2] != 'K' || d[3] != 'S') return -1;
            int p = 6 + d[5];
            if (d[4] != 1 || n < p + 4) return -1;
            if (d[p] == 'U' && d[p + 1] == 'T' && d[p + 2] == 'K' && d[p + 3] == 'B') return 0;
            if (d[p] != 'U' || d[p + 1] != 'T' || d[p + 2] != 'K' || d[p + 3] != 'P' || d[p + 4] != 1 || n < p + 86) return -1;
            // Floats: position, rotation (x y z w), velocity, rate of turning. The last one is in the tracker's own frame, and
            // SteamVR takes it that way too, so moving the tracker's world does not change it.
            int f = p + 34;
            if (fixTurn) { Put(d, f + 44, -F(d, f + 44)); Put(d, f + 48, -F(d, f + 48)); }
            if (!on) return 1;
            Vec3 t = w.R.Rotate(V(d, f)) + w.T;
            var q = new Quat(F(d, f + 24), F(d, f + 12), F(d, f + 16), F(d, f + 20));
            Put(d, f, t);
            if (q.W * q.W + q.X * q.X + q.Y * q.Y + q.Z * q.Z > 1e-6)
            {
                q = w.R * q;
                Put(d, f + 12, new Vec3(q.X, q.Y, q.Z)); Put(d, f + 24, q.W);
            }
            Put(d, f + 28, w.R.Rotate(V(d, f + 28)));
            return 1;
        }

        static double F(byte[] d, int o) { return BitConverter.ToSingle(d, o); }
        static Vec3 V(byte[] d, int o) { return new Vec3(F(d, o), F(d, o + 4), F(d, o + 8)); }
        static void Put(byte[] d, int o, double v) { Buffer.BlockCopy(BitConverter.GetBytes((float)v), 0, d, o, 4); }
        static void Put(byte[] d, int o, Vec3 v) { Put(d, o, v.X); Put(d, o + 4, v.Y); Put(d, o + 8, v.Z); }
    }

    public class PoseRelayState
    {
        public bool On;
        public SE3 World;
        public long Poses, Unknown;
        public int AgeMs;
        public bool Flowing { get { return AgeMs >= 0 && AgeMs < 3000; } }
    }

    // Used from one thread.
    public class PoseRelayClient : IDisposable
    {
        readonly int port;
        Socket sock;
        ushort id;

        public PoseRelayClient(int port) { this.port = port; }
        public int Port { get { return port; } }

        public PoseRelayState Status() { return Ask(1, false, SE3.Identity); }

        // Do the poses of the WiFi trackers come through the relay? s is null when it does not answer.
        public static bool Choose(bool was, bool enabled, PoseRelayState s, bool wifiTracked, bool onlyDongle)
        {
            if (!enabled || onlyDongle) return false;
            if (s == null) return was;                  // being restarted
            if (s.Flowing) return s.Unknown == 0;
            return was && !wifiTracked;                 // seen without passing the relay: the bridge sends to SteamVR directly
        }

        public bool Set(bool on, SE3 world) { return Ask(2, on, world) != null; }

        public bool Quit() { return Ask(3, false, SE3.Identity) != null; }

        // null when the relay does not answer
        PoseRelayState Ask(byte op, bool on, SE3 w)
        {
            try
            {
                if (sock == null)
                {
                    sock = NewSocket();
                    sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    sock.Connect(new IPEndPoint(IPAddress.Loopback, port));
                    sock.ReceiveTimeout = 60;
                }
                var req = new byte[PoseRelayPacket.RequestSize];
                var buf = new byte[256];
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    PoseRelayPacket.Head(req, 'C', op, ++id, on, w);
                    sock.Send(req);
                    var clock = Stopwatch.StartNew();
                    while (clock.ElapsedMilliseconds < 80)
                    {
                        int n;
                        try { n = sock.Receive(buf); }
                        catch (SocketException ex) { if (ex.SocketErrorCode == SocketError.TimedOut) break; throw; }
                        if (n < PoseRelayPacket.AnswerSize || !PoseRelayPacket.Is(buf, n, 'R') || BitConverter.ToUInt16(buf, 6) != id) continue;
                        var s = new PoseRelayState { On = buf[8] != 0 };
                        if (!PoseRelayPacket.ReadTransform(buf, out s.World)) return null;
                        s.Poses = BitConverter.ToInt64(buf, PoseRelayPacket.RequestSize);
                        s.AgeMs = BitConverter.ToInt32(buf, PoseRelayPacket.RequestSize + 8);
                        s.Unknown = BitConverter.ToInt64(buf, PoseRelayPacket.RequestSize + 12);
                        return s;
                    }
                }
            }
            catch (SocketException) { Dispose(); }
            return null;
        }

        // Without this a send to a port nobody listens on makes the next receive fail.
        public static Socket NewSocket()
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            const int SIO_UDP_CONNRESET = -1744830452;
            try { s.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null); } catch { }
            return s;
        }

        public void Dispose()
        {
            if (sock != null) try { sock.Close(); } catch { }
            sock = null;
        }
    }
}
