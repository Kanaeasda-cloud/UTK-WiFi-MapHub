// Space calibration: aligns the map of the VIVE Ultimate Trackers with SteamVR's playspace.
//   ContinuousCalEngine   a tracker stays on the headset and keeps the offset right all the time
//   BatchHandCalibrator   one calibration against a controller or the headset
//   TurnLag               how far the trackers are behind, measured independently of everything else
//   CalSolver             the mathematics, in SpaceCalSolver.cs
//   SpaceCalIpcClient     SpaceCalibrator's SteamVR driver, the fallback when the poses do not pass through UtkPoseRelay.exe

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace UtkVrOverlay
{
    public struct Vec3
    {
        public double X, Y, Z;
        public Vec3(double x, double y, double z) { X = x; Y = y; Z = z; }
        public static Vec3 Zero { get { return new Vec3(0, 0, 0); } }
        public double NormSq() { return X * X + Y * Y + Z * Z; }
        public double Norm() { return Math.Sqrt(NormSq()); }
        public Vec3 Normalized() { double n = Norm(); return n > 1e-12 ? new Vec3(X / n, Y / n, Z / n) : Zero; }
        public static Vec3 operator +(Vec3 a, Vec3 b) { return new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z); }
        public static Vec3 operator -(Vec3 a, Vec3 b) { return new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static Vec3 operator -(Vec3 a) { return new Vec3(-a.X, -a.Y, -a.Z); }
        public static Vec3 operator *(Vec3 a, double s) { return new Vec3(a.X * s, a.Y * s, a.Z * s); }
        public static Vec3 operator *(double s, Vec3 a) { return new Vec3(a.X * s, a.Y * s, a.Z * s); }
        public static double Dot(Vec3 a, Vec3 b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }
        public static Vec3 Cross(Vec3 a, Vec3 b)
        {
            return new Vec3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }
    }

    public struct Quat
    {
        public double W, X, Y, Z;
        public Quat(double w, double x, double y, double z) { W = w; X = x; Y = y; Z = z; }
        public static Quat Identity { get { return new Quat(1, 0, 0, 0); } }

        public Quat Normalized()
        {
            double n = Math.Sqrt(W * W + X * X + Y * Y + Z * Z);
            if (n < 1e-12) return Identity;
            double s = W < 0 ? -1.0 / n : 1.0 / n;
            return new Quat(W * s, X * s, Y * s, Z * s);
        }

        public Quat Conjugate() { return new Quat(W, -X, -Y, -Z); }

        public static Quat operator *(Quat a, Quat b)
        {
            return new Quat(
                a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z,
                a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
                a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
                a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W
            ).Normalized();
        }

        public Vec3 Rotate(Vec3 v)
        {
            Vec3 u = new Vec3(X, Y, Z);
            Vec3 t = 2.0 * Vec3.Cross(u, v);
            return v + W * t + Vec3.Cross(u, t);
        }

        public static Quat Exp(Vec3 rotVec)
        {
            double theta = rotVec.Norm();
            if (theta < 1e-10) return new Quat(1.0, 0.5 * rotVec.X, 0.5 * rotVec.Y, 0.5 * rotVec.Z).Normalized();
            double half = 0.5 * theta;
            double s = Math.Sin(half) / theta;
            return new Quat(Math.Cos(half), rotVec.X * s, rotVec.Y * s, rotVec.Z * s).Normalized();
        }

        public Vec3 Log()
        {
            Quat q = Normalized();
            double sinHalf = Math.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z);
            if (sinHalf < 1e-10) return new Vec3(2.0 * q.X, 2.0 * q.Y, 2.0 * q.Z);
            double theta = 2.0 * Math.Atan2(sinHalf, q.W);
            double k = theta / sinHalf;
            return new Vec3(q.X * k, q.Y * k, q.Z * k);
        }

        public static double AngleDeg(Quat a, Quat b)
        {
            double d = Math.Abs(a.W * b.W + a.X * b.X + a.Y * b.Y + a.Z * b.Z);
            if (d > 1.0) d = 1.0;
            return 2.0 * Math.Acos(d) * (180.0 / Math.PI);
        }

        public static Quat Slerp(Quat a, Quat b, double t)
        {
            double dot = a.W * b.W + a.X * b.X + a.Y * b.Y + a.Z * b.Z;
            if (dot < 0.0) { b = new Quat(-b.W, -b.X, -b.Y, -b.Z); dot = -dot; }
            if (dot > 0.9995)
            {
                return new Quat(
                    a.W + t * (b.W - a.W), a.X + t * (b.X - a.X),
                    a.Y + t * (b.Y - a.Y), a.Z + t * (b.Z - a.Z)).Normalized();
            }
            double theta0 = Math.Acos(dot);
            double theta = theta0 * t;
            double s0 = Math.Cos(theta) - dot * Math.Sin(theta) / Math.Sin(theta0);
            double s1 = Math.Sin(theta) / Math.Sin(theta0);
            return new Quat(s0 * a.W + s1 * b.W, s0 * a.X + s1 * b.X, s0 * a.Y + s1 * b.Y, s0 * a.Z + s1 * b.Z).Normalized();
        }

        public static Quat FromMatrix34(float m00, float m01, float m02, float m10, float m11, float m12, float m20, float m21, float m22)
        {
            double tr = m00 + m11 + m22;
            double w, x, y, z;
            if (tr > 0)
            {
                double s = Math.Sqrt(tr + 1.0) * 2.0;
                w = 0.25 * s; x = (m21 - m12) / s; y = (m02 - m20) / s; z = (m10 - m01) / s;
            }
            else if (m00 > m11 && m00 > m22)
            {
                double s = Math.Sqrt(1.0 + m00 - m11 - m22) * 2.0;
                w = (m21 - m12) / s; x = 0.25 * s; y = (m01 + m10) / s; z = (m02 + m20) / s;
            }
            else if (m11 > m22)
            {
                double s = Math.Sqrt(1.0 + m11 - m00 - m22) * 2.0;
                w = (m02 - m20) / s; x = (m01 + m10) / s; y = 0.25 * s; z = (m12 + m21) / s;
            }
            else
            {
                double s = Math.Sqrt(1.0 + m22 - m00 - m11) * 2.0;
                w = (m10 - m01) / s; x = (m02 + m20) / s; y = (m12 + m21) / s; z = 0.25 * s;
            }
            return new Quat(w, x, y, z).Normalized();
        }

        public Vec3 ToEulerDeg()
        {
            // Yaw (Y), Pitch (X), Roll (Z) for human display
            double sinp = 2.0 * (W * X - Y * Z);
            double pitch = Math.Abs(sinp) >= 1.0 ? Math.Sign(sinp) * 90.0 : Math.Asin(sinp) * (180.0 / Math.PI);
            double yaw = Math.Atan2(2.0 * (W * Y + X * Z), 1.0 - 2.0 * (X * X + Y * Y)) * (180.0 / Math.PI);
            double roll = Math.Atan2(2.0 * (W * Z + X * Y), 1.0 - 2.0 * (X * X + Z * Z)) * (180.0 / Math.PI);
            return new Vec3(yaw, pitch, roll);
        }
    }

    public struct SE3
    {
        public Quat R;
        public Vec3 T;
        public SE3(Quat r, Vec3 t) { R = r.Normalized(); T = t; }
        public static SE3 Identity { get { return new SE3(Quat.Identity, Vec3.Zero); } }
        public SE3 Inverse()
        {
            Quat ri = R.Conjugate();
            return new SE3(ri, ri.Rotate(-T));
        }
        public static SE3 operator *(SE3 a, SE3 b)
        {
            return new SE3(a.R * b.R, a.R.Rotate(b.T) + a.T);
        }
        public static SE3 Blend(SE3 a, SE3 b, double alpha)
        {
            return new SE3(Quat.Slerp(a.R, b.R, alpha), a.T * (1.0 - alpha) + b.T * alpha);
        }
    }

    static class LinearMath
    {
        // Exact symmetric 4x4 Jacobi eigensolver returning the eigenvector of the largest eigenvalue
        public static double[] LargestEigenvector4x4(double[,] m)
        {
            double[,] a = (double[,])m.Clone();
            double[,] v = new double[4, 4];
            for (int i = 0; i < 4; i++) v[i, i] = 1.0;

            for (int sweep = 0; sweep < 40; sweep++)
            {
                double maxOff = 0;
                int p = 0, q = 1;
                for (int i = 0; i < 4; i++)
                    for (int j = i + 1; j < 4; j++)
                        if (Math.Abs(a[i, j]) > maxOff) { maxOff = Math.Abs(a[i, j]); p = i; q = j; }
                if (maxOff < 1e-13) break;

                double diff = a[q, q] - a[p, p];
                double t;
                if (Math.Abs(a[p, q]) < Math.Abs(diff) * 1e-18) t = a[p, q] / diff;
                else
                {
                    double phi = diff / (2.0 * a[p, q]);
                    t = 1.0 / (Math.Abs(phi) + Math.Sqrt(phi * phi + 1.0));
                    if (phi < 0) t = -t;
                }
                double c = 1.0 / Math.Sqrt(1.0 + t * t);
                double s = t * c;
                double tau = s / (1.0 + c);
                double h = t * a[p, q];
                a[p, p] -= h; a[q, q] += h; a[p, q] = a[q, p] = 0.0;
                for (int r = 0; r < 4; r++)
                {
                    if (r == p || r == q) continue;
                    double arp = a[r, p], arq = a[r, q];
                    a[r, p] = a[p, r] = arp - s * (arq + tau * arp);
                    a[r, q] = a[q, r] = arq + s * (arp - tau * arq);
                }
                for (int r = 0; r < 4; r++)
                {
                    double vrp = v[r, p], vrq = v[r, q];
                    v[r, p] = vrp - s * (vrq + tau * vrp);
                    v[r, q] = vrq + s * (vrp - tau * vrq);
                }
            }
            int best = 0;
            for (int i = 1; i < 4; i++) if (a[i, i] > a[best, best]) best = i;
            return new[] { v[0, best], v[1, best], v[2, best], v[3, best] };
        }

        // Horn's closed-form optimal rotation R maximizing sum_i w_i * dot(dst_i, R * src_i)
        public static Quat SolveHornRotation(List<Vec3> src, List<Vec3> dst, List<double> weights)
        {
            double Sxx = 0, Sxy = 0, Sxz = 0, Syx = 0, Syy = 0, Syz = 0, Szx = 0, Szy = 0, Szz = 0;
            for (int i = 0; i < src.Count; i++)
            {
                double w = weights != null ? weights[i] : 1.0;
                Vec3 a = src[i], b = dst[i];
                Sxx += w * a.X * b.X; Sxy += w * a.X * b.Y; Sxz += w * a.X * b.Z;
                Syx += w * a.Y * b.X; Syy += w * a.Y * b.Y; Syz += w * a.Y * b.Z;
                Szx += w * a.Z * b.X; Szy += w * a.Z * b.Y; Szz += w * a.Z * b.Z;
            }
            double[,] N = new double[4, 4]
            {
                { Sxx + Syy + Szz, Syz - Szy,       Szx - Sxz,       Sxy - Syx       },
                { Syz - Szy,       Sxx - Syy - Szz, Sxy + Syx,       Szx + Sxz       },
                { Szx - Sxz,       Sxy + Syx,      -Sxx + Syy - Szz, Syz + Szy       },
                { Sxy - Syx,       Szx + Sxz,       Syz + Szy,      -Sxx - Syy + Szz }
            };
            double[] e = LargestEigenvector4x4(N);
            return new Quat(e[0], e[1], e[2], e[3]).Normalized();
        }

        // Markley weighted quaternion mean (exact principal eigenvector of sum w_i q_i q_i^T)
        public static Quat MeanQuat(List<Quat> qs, List<double> weights)
        {
            double[,] M = new double[4, 4];
            for (int i = 0; i < qs.Count; i++)
            {
                double w = weights != null ? weights[i] : 1.0;
                double[] q = { qs[i].W, qs[i].X, qs[i].Y, qs[i].Z };
                for (int r = 0; r < 4; r++)
                    for (int c = 0; c < 4; c++)
                        M[r, c] += w * q[r] * q[c];
            }
            double[] e = LargestEigenvector4x4(M);
            return new Quat(e[0], e[1], e[2], e[3]).Normalized();
        }

        // Dense Gaussian elimination with partial pivoting for small symmetric/regular systems (6x6 or 12x12)
        public static bool SolveLinear(double[,] A, double[] b, out double[] x)
        {
            int n = b.Length;
            double[,] M = new double[n, n + 1];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++) M[i, j] = A[i, j];
                M[i, n] = b[i];
            }
            for (int col = 0; col < n; col++)
            {
                int piv = col;
                double maxV = Math.Abs(M[col, col]);
                for (int r = col + 1; r < n; r++)
                    if (Math.Abs(M[r, col]) > maxV) { maxV = Math.Abs(M[r, col]); piv = r; }
                if (maxV < 1e-12) { x = null; return false; }
                if (piv != col)
                    for (int c = col; c <= n; c++) { double tmp = M[col, c]; M[col, c] = M[piv, c]; M[piv, c] = tmp; }
                double diag = M[col, col];
                for (int r = col + 1; r < n; r++)
                {
                    double f = M[r, col] / diag;
                    if (f == 0) continue;
                    for (int c = col; c <= n; c++) M[r, c] -= f * M[col, c];
                }
            }
            x = new double[n];
            for (int i = n - 1; i >= 0; i--)
            {
                double sum = M[i, n];
                for (int j = i + 1; j < n; j++) sum -= M[i, j] * x[j];
                x[i] = sum / M[i, i];
            }
            return true;
        }
    }

    // How far the tracker's data is behind that of the reference. Compares how much both turned within the same short
    // spans of time. Neither the mount nor the offset between the two spaces matters for that, so an error in them cannot
    // spoil it, and it works before they are known.
    public class TurnLag
    {
        struct Rot { public double T; public Quat R; }
        const double WindowSec = 4.0, StepSec = 0.004;
        const int Span = 90;                        // steps: 0.36 s
        const int MinLag = -20, MaxLag = 50;        // steps: -80 .. 200 ms, of which 40 ms at each end are only looked at
        readonly List<Rot> reference = new List<Rot>(), target = new List<Rot>();
        double lastEval;

        int loose;

        public bool Known { get; private set; }
        public double Ms { get; private set; }
        public bool Loose { get { return loose >= 5; } }    // for more than two seconds the two did not turn alike at all

        public void Clear() { reference.Clear(); target.Clear(); Known = false; Ms = 0; lastEval = 0; loose = 0; }

        // Tracking was lost: spans must not reach across
        public void Gap() { reference.Clear(); target.Clear(); }

        static void Push(List<Rot> l, double t, Quat r)
        {
            l.Add(new Rot { T = t, R = r });
            int drop = 0;
            while (drop < l.Count && t - l[drop].T > WindowSec + 0.6) drop++;
            if (drop > 0) l.RemoveRange(0, drop);
        }

        // Degrees turned within the span that ends at each step, newest first; negative: no data
        static double[] Turns(List<Rot> l, double now, int steps)
        {
            var q = new Quat[steps + Span];
            var ok = new bool[q.Length];
            int hi = l.Count - 1;
            for (int i = 0; i < q.Length; i++)
            {
                double t = now - i * StepSec;
                while (hi > 0 && l[hi - 1].T >= t) hi--;
                if (hi < 1 || t > l[hi].T) continue;
                double dt = l[hi].T - l[hi - 1].T;
                if (dt > 0.15) continue;
                q[i] = Quat.Slerp(l[hi - 1].R, l[hi].R, dt > 1e-9 ? (t - l[hi - 1].T) / dt : 0);
                ok[i] = true;
            }
            var a = new double[steps];
            for (int i = 0; i < steps; i++) a[i] = ok[i] && ok[i + Span] ? Quat.AngleDeg(q[i], q[i + Span]) : -1;
            return a;
        }

        // True when there is a new measurement
        public bool Feed(double now, Quat refRot, Quat tgtRot)
        {
            Push(reference, now, refRot);
            Push(target, now, tgtRot);
            if (now - lastEval < 0.5 || now - reference[0].T < 1.6) return false;
            lastEval = now;

            int steps = (int)(WindowSec / StepSec);
            double[] a = Turns(reference, now, steps), b = Turns(target, now, steps);
            var cost = new double[MaxLag - MinLag + 1];
            var diff2 = new List<double>(steps / 5);
            int best = -1, count = 0;
            double power = 0, typical = 0;
            for (int k = 0; k < cost.Length; k++)
            {
                double sum = 0, p = 0;
                diff2.Clear();
                for (int i = -MinLag; i < steps - MaxLag; i += 5)
                {
                    double x = a[i + MinLag + k], y = b[i];
                    if (x < 0 || y < 0) continue;
                    double d2 = (x - y) * (x - y);
                    sum += Math.Log(1.0 + d2);          // square degrees, but a glitch of 15 degrees counts little
                    p += x * x;
                    diff2.Add(d2);
                }
                int n = diff2.Count;
                cost[k] = n >= 50 ? sum / n : double.MaxValue;
                if (best >= 0 && cost[k] >= cost[best] || n == 0) continue;
                best = k;
                count = n;
                power = p / n;
                diff2.Sort();
                typical = diff2[n / 2] / 0.455;         // variance of the noise, whatever the glitches
            }
            if (best < 0 || cost[best] == double.MaxValue) return false;
            if (power > 16) loose = typical > 0.18 * power ? loose + 1 : 0;     // turned 4 degrees and more per span
            if (best < 10 || best > cost.Length - 11) return false;
            // How much worse does it fit 40 ms beside? Turning at a constant speed, or hardly at all, tells nothing.
            double c0 = cost[best], rise = Math.Min(cost[best - 10], cost[best + 10]) - c0;
            if (rise < 0.02 || typical > 0.06 * power) return false;
            double uncertainMs = 40.0 * Math.Sqrt(typical / (0.5 * count * rise));
            if (uncertainMs > 6.0) return false;
            double l1 = cost[best - 3], r1 = cost[best + 3], bend = l1 + r1 - 2 * c0;
            double ms = (MinLag + best + (bend > 1e-12 ? Math.Max(-3, Math.Min(3, 1.5 * (l1 - r1) / bend)) : 0)) * StepSec * 1000.0;
            Ms = Known ? Ms * 0.7 + ms * 0.3 : ms;
            Known = true;
            return true;
        }
    }

    // Keeps the offset right while a tracker sits on the headset.
    //
    // Two things are unknown and behave differently, so they are estimated separately:
    //   the mount (where the tracker sits on the headset) stays the same for hours. It comes from CalSolver and the samples of
    //   the last ten minutes, beginning with the remembered one;
    //   the offset between the two spaces wanders by millimetres and jumps when the headset is recentered. With the mount known,
    //   every single frame gives it, even if the player does not move at all: it is the average over the last seconds.
    public class ContinuousCalEngine
    {
        const double Deg = Math.PI / 180;
        const double FrameSec = 0.015, KeepSec = 20.0;
        const double YawTau = 12.0, PosTau = 6.0;
        const double KeyPos = 0.012, KeyRot = 2.0 * Deg, KeySec = 3.0;
        const double SectionSec = 25.0;
        const int MaxSections = 24;
        const double JumpPos = 0.05, JumpRot = 3.0 * Deg, JumpSec = 0.7;
        const double StepPos = 0.035, StepRot = 2.5;    // within 60 ms, one of the two alone
        const double LockFeetMm = 10.0, LockMountDeg = 1.0;

        struct TimedPose { public double T; public SE3 Pose; }

        readonly List<TimedPose> history = new List<TimedPose>(4096);      // reference, every frame
        readonly Queue<TimedPose> moments = new Queue<TimedPose>();        // tracker, the last 60 ms
        readonly List<PosePair> frames = new List<PosePair>(2048);         // pairs since the last jump, at most KeepSec
        readonly List<CalSection> sections = new List<CalSection>();       // samples for the mount; the last one is being filled
        readonly TurnLag lag = new TurnLag();
        CalPrior prior = new CalPrior();
        double tiltX, tiltZ;
        bool hasLastRaw;
        SE3 lastRef, lastTgt;
        double lastRawTime, invalidUntil, lastFrame, lastKey, lastTrack, lastSolve, lastLook, sectionStart;
        int freshKeys;
        double badSince = -1;
        double refStep = -100, tgtStep = -100;      // when the headset's or the tracker's own position made a leap
        double far;                     // smoothed distance between the last second and the average
        bool relock;

        public bool LastUpdateWasSnap { get; private set; }
        public int JumpCount { get; private set; }          // playspace moved
        public int BumpCount { get; private set; }          // tracker moved on the headset
        public double LiveErrorMm { get; private set; }
        public bool NeedsRelock { get { return relock; } }
        public bool NotRigid { get { return lag.Loose; } }  // this tracker does not turn together with the headset
        public bool MountUnverified { get; private set; }   // remembered mount, no offset from it yet
        public bool MountRejected { get; private set; }     // the remembered mount cannot be right, gravity says so
        public bool MountConfirmed { get; private set; }    // the samples have shown the mount, it is worth remembering

        public SE3 WorldTransform { get; private set; }
        public SE3 MountTransform { get; private set; }
        public bool HasValidSolution { get; private set; }
        public double RmsPosMm { get; private set; }
        public double RmsRotDeg { get; private set; }
        public double EstimatedLatencyMs { get; private set; }
        public bool LatencyKnown { get; private set; }      // measured, or remembered from last time
        public double StartLatencyMs = double.NaN;          // what to begin with; set before Reset / StartFromMount
        public Vec3? StartTilt;
        public double TiltX { get { return tiltX; } }       // of the UTK map, rad
        public double TiltZ { get { return tiltZ; } }
        public int InlierCount { get; private set; }
        public int SampleCount { get { int n = 0; foreach (var s in sections) n += s.Pairs.Count; return n; } }
        public double Progress { get; private set; }        // 0..1 until the first solution
        public double NodDeg { get; private set; }          // how far the reference has been moved so far
        public double TurnDeg { get; private set; }
        public string StatusText { get; private set; }

        public ContinuousCalEngine() { Reset(false); }

        public void Reset(bool keepTransform)
        {
            history.Clear();
            frames.Clear();
            sections.Clear();
            moments.Clear();
            lag.Clear();
            prior = CalPrior.FromTilt(StartTilt, 0.2);
            hasLastRaw = false;
            lastFrame = lastKey = lastTrack = lastSolve = lastLook = 0;
            freshKeys = 0;
            badSince = -1;
            refStep = tgtStep = -100;
            far = 0;
            relock = false;
            LastUpdateWasSnap = false;
            MountUnverified = MountConfirmed = MountRejected = false;
            InlierCount = 0;
            Progress = NodDeg = TurnDeg = 0;
            if (keepTransform) return;
            JumpCount = BumpCount = 0;
            LiveErrorMm = RmsPosMm = RmsRotDeg = 0;
            WorldTransform = MountTransform = SE3.Identity;
            HasValidSolution = false;
            tiltX = prior.TiltX; tiltZ = prior.TiltZ;
            LatencyKnown = !double.IsNaN(StartLatencyMs);
            EstimatedLatencyMs = LatencyKnown ? StartLatencyMs : 0;
            StatusText = "请慢慢左右转头、上下点头";
        }

        // Start from a mount remembered from an earlier session. The tracker may have been taken off and strapped on again since:
        // what gravity tells about the difference is corrected at once, the rest as soon as the head moves.
        public void StartFromMount(SE3 mount)
        {
            Reset(false);
            MountTransform = mount;
            prior.Mount = mount;
            HasValidSolution = true;
            MountUnverified = true;
            StatusText = "正在用上次的佩戴位置对齐…";
        }

        public void NotifyTrackingInvalid(double nowSec)
        {
            hasLastRaw = false;
            badSince = -1;
            moments.Clear();
            lag.Gap();
            invalidUntil = nowSec + 0.6;
            if (HasValidSolution) StatusText = "追踪短暂丢失，校准保持不变";
        }

        SE3 At(double t)
        {
            int n = history.Count;
            if (t <= history[0].T) return history[0].Pose;
            if (t >= history[n - 1].T) return history[n - 1].Pose;
            int lo = 0, hi = n - 1;
            while (hi - lo > 1) { int m = (lo + hi) >> 1; if (history[m].T <= t) lo = m; else hi = m; }
            double dt = history[hi].T - history[lo].T;
            return SE3.Blend(history[lo].Pose, history[hi].Pose, dt > 1e-9 ? (t - history[lo].T) / dt : 0);
        }

        PosePair Pair(double t, SE3 tgt)
        {
            double at = t - EstimatedLatencyMs * 0.001, end = history[history.Count - 1].T;
            double b = Math.Min(end, at + 0.025), a = Math.Max(history[0].T, b - 0.05), d = Math.Max(0.01, b - a);
            SE3 x = At(a), y = At(b);
            return PosePair.Make(t, At(at), tgt, (y.T - x.T).Norm() / d, Quat.AngleDeg(x.R, y.R) * Deg / d);
        }

        void SetLatency(double ms)
        {
            LatencyKnown = true;
            if (Math.Abs(ms - EstimatedLatencyMs) < 1.0) return;
            EstimatedLatencyMs = ms;
            // Pair the samples again with where the reference really was
            double first = history[0].T + ms * 0.001;
            for (int i = 0; i < frames.Count; i++) if (frames[i].T >= first) frames[i] = Pair(frames[i].T, frames[i].Tgt);
            foreach (var s in sections)
                for (int i = 0; i < s.Pairs.Count; i++) if (s.Pairs[i].T >= first) s.Pairs[i] = Pair(s.Pairs[i].T, s.Pairs[i].Tgt);
        }

        // Feed one pair of poses. Returns true when WorldTransform has changed.
        public bool Feed(SE3 refPose, SE3 rawTargetPose, double now, bool force)
        {
            LastUpdateWasSnap = false;
            history.Add(new TimedPose { T = now, Pose = refPose });
            if (history.Count > 512 && now - history[256].T > KeepSec + 1) history.RemoveRange(0, 256);
            if (now < invalidUntil) return false;
            if (lag.Feed(now, refPose.R, rawTargetPose.R)) SetLatency(lag.Ms);

            // Whose position leaps? The headset's does when it is recentered; the tracker's when it finds itself again in its map.
            moments.Enqueue(new TimedPose { T = now, Pose = rawTargetPose });
            while (now - moments.Peek().T > 0.06) moments.Dequeue();
            var m0 = moments.Peek();
            double then = now - EstimatedLatencyMs * 0.001;
            SE3 r1 = At(then), r0 = At(then - (now - m0.T));
            double goRef = (r1.T - r0.T).Norm(), goTgt = (rawTargetPose.T - m0.Pose.T).Norm();
            double turnRef = Quat.AngleDeg(r1.R, r0.R), turnTgt = Quat.AngleDeg(rawTargetPose.R, m0.Pose.R);
            if (goRef - goTgt > StepPos || turnRef - turnTgt > StepRot) refStep = now;
            else if (goTgt - goRef > StepPos || turnTgt - turnRef > StepRot) tgtStep = now;

            // Whipping movements are left out
            if (hasLastRaw)
            {
                double dt = now - lastRawTime;
                if (dt > 0.002 && dt < 0.5)
                {
                    double wr = Quat.AngleDeg(lastRef.R, refPose.R) / dt, wt = Quat.AngleDeg(lastTgt.R, rawTargetPose.R) / dt;
                    bool wild = wr > 300 || wt > 400 || (refPose.T - lastRef.T).Norm() / dt > 2.5 || (rawTargetPose.T - lastTgt.T).Norm() / dt > 4;
                    lastRef = refPose; lastTgt = rawTargetPose; lastRawTime = now;
                    if (wild) return false;
                }
            }
            lastRef = refPose; lastTgt = rawTargetPose; lastRawTime = now; hasLastRaw = true;

            if (now - lastFrame < FrameSec && !force) return false;
            lastFrame = now;
            PosePair p = Pair(now, rawTargetPose);
            if (p.SigP > 0.014 || p.SigR > 0.035) return false;       // a leap, or faster than 3.5 m/s or 500 degrees/s
            frames.Add(p);
            int old = 0;
            while (old < frames.Count && now - frames[old].T > KeepSec) old++;
            if (old > 64) frames.RemoveRange(0, old);
            KeepKey(p, now);

            if (relock || !HasValidSolution) return Learn(now, force);
            if (now - lastTrack < 0.1 && !force) return false;
            lastTrack = now;
            if (MountUnverified) return Begin(now);
            if (lag.Loose)
            {
                Lose("这台 UTK 没有跟着头显动");
                return false;
            }
            if (LookForJump(now)) return true;
            RefineMount(now, force);
            return Track(now);
        }

        // ---- samples for the mount: when the head has moved, and now and then when it has not

        void KeepKey(PosePair p, double now)
        {
            if (sections.Count == 0 || now - sectionStart > SectionSec) NewSection(now);
            var l = sections[sections.Count - 1].Pairs;
            if (l.Count >= 4)
            {
                var q = l[l.Count - 1];
                if (now - lastKey < KeySec && (q.Ref.T - p.Ref.T).Norm() < KeyPos && Quat.AngleDeg(q.Ref.R, p.Ref.R) * Deg < KeyRot) return;
            }
            else if (l.Count > 0 && now - lastKey < 0.1) return;
            l.Add(p);
            lastKey = now;
            freshKeys++;
        }

        void NewSection(double now)
        {
            if (sections.Count > 0 && sections[sections.Count - 1].Pairs.Count < 4) sections.RemoveAt(sections.Count - 1);
            sections.Add(new CalSection());
            sectionStart = now;
            if (sections.Count > MaxSections) sections.RemoveAt(0);
        }

        // ---- nothing known: learn the mount from movement

        bool Learn(double now, bool force)
        {
            if (now - lastSolve < 0.25 && !force) return false;
            lastSolve = now;
            double up0 = 9, up1 = -9, ax = 0, az = 0;
            var head = new List<double>();
            foreach (var s in sections)
                foreach (var p in s.Pairs)
                {
                    Vec3 f = p.Ref.R.Rotate(new Vec3(0, 0, -1));
                    double e = Math.Asin(Math.Max(-1, Math.Min(1, f.Y)));
                    up0 = Math.Min(up0, e); up1 = Math.Max(up1, e);
                    ax += f.X; az += f.Z;
                    head.Add(Math.Atan2(f.X, -f.Z));
                }
            if (head.Count < 8) return false;
            double mid = Math.Atan2(ax, -az), h0 = 9, h1 = -9;
            foreach (double h in head) { double d = Math.IEEERemainder(h - mid, 2 * Math.PI); h0 = Math.Min(h0, d); h1 = Math.Max(h1, d); }
            NodDeg = (up1 - up0) / Deg; TurnDeg = (h1 - h0) / Deg;

            CalSolution sol = head.Count >= 20 ? CalSolver.Solve(sections, prior, null, 15) : null;
            double feet = sol == null ? 200 : sol.FeetSigMm, deg = sol == null ? 20 : sol.MountSigDeg;
            double want = Math.Min(Math.Log(200 / Math.Max(1, feet)) / Math.Log(200 / LockFeetMm), Math.Log(20 / Math.Max(0.05, deg)) / Math.Log(20 / LockMountDeg));
            Progress = Math.Max(0, Math.Min(1, want));
            StatusText = NodDeg < 12 ? "请上下点头" : TurnDeg < 20 ? "请左右转头" : "请慢慢左右转头、上下点头";
            if (sol == null || feet > LockFeetMm || deg > LockMountDeg || sol.RmsPosMm > 25 || sol.RmsRotDeg > 3 || sol.Inliers < 0.7 * sol.Count || lag.Loose) return false;
            // The delay is measured from the same movement; the first solution should not be made with a wrong one
            if (!LatencyKnown && !force && head.Count < 90) return false;

            Take(sol);
            MountConfirmed = true;
            relock = false;
            HasValidSolution = true;
            SE3 w; double sp, sr;
            if (!Average(now, YawTau, PosTau, 1e9, false, out w, out sp, out sr)) return false;
            return Snap(w, "已对准");
        }

        void Take(CalSolution sol)
        {
            MountTransform = sol.Mount;
            tiltX = sol.TiltX; tiltZ = sol.TiltZ;
            RmsPosMm = sol.RmsPosMm; RmsRotDeg = sol.RmsRotDeg; InlierCount = sol.Inliers;
        }

        bool Snap(SE3 w, string text)
        {
            WorldTransform = w;
            LastUpdateWasSnap = true;
            LiveErrorMm = far = 0;
            badSince = -1;
            StatusText = text;
            return true;
        }

        void Lose(string why)
        {
            relock = true;
            MountConfirmed = false;
            prior.Mount = null;
            sections.Clear();
            badSince = -1;
            Progress = 0;
            StatusText = why;
        }

        // ---- remembered mount: the first half second gives the offset

        bool Begin(double now)
        {
            if (frames.Count < 8 || now - frames[0].T < 0.5) return false;
            // While the delay is unknown, a moving head would give a wrong offset. The same movement soon gives the delay away.
            var a = frames[Math.Max(0, frames.Count - 40)];
            var b = frames[frames.Count - 1];
            if (!LatencyKnown && now - frames[0].T < 5 && (Quat.AngleDeg(a.Ref.R, b.Ref.R) > 2 || (a.Ref.T - b.Ref.T).Norm() > 0.02)) return false;
            if (lag.Loose) { MountUnverified = false; Lose("这台 UTK 没有跟着头显动"); return false; }

            var sol = CalSolver.Solve(sections, prior, null, 12);
            if (sol == null) return false;
            double off = (MountTransform.R.Conjugate() * sol.Mount.R).Log().Norm(), tilt = new Vec3(sol.TiltX - prior.TiltX, 0, sol.TiltZ - prior.TiltZ).Norm();
            if (off > 8 * Deg || tilt > 1.2 * Deg || sol.RmsPosMm > 30)
            {
                // It sits quite differently today, or not on the headset at all
                MountUnverified = false;
                MountRejected = true;
                HasValidSolution = false;
                Lose("佩戴位置和上次不同，请左右转头、上下点头");
                return false;
            }
            Take(sol);
            SE3 w; double sp, sr;
            if (!Average(now, YawTau, PosTau, 1e9, false, out w, out sp, out sr)) return false;
            MountUnverified = false;
            return Snap(w, "已用上次的佩戴位置对齐");
        }

        // ---- offset

        // Average over the frames of the last seconds. soft: frames that disagree with the present offset count less.
        bool Average(double now, double yawTau, double posTau, double within, bool soft, out SE3 world, out double scatterP, out double scatterR)
        {
            world = WorldTransform; scatterP = scatterR = 0;
            int first = frames.Count;
            while (first > 0 && now - frames[first - 1].T <= within) first--;
            int n = frames.Count - first;
            if (n < 5) return false;
            SE3 m = MountTransform, cur = WorldTransform;
            Quat tilt = Quat.Exp(new Vec3(tiltX, 0, tiltZ)), back = tilt.Conjugate();
            double c = 0, s = 0, wSum = 0;
            Vec3 center = Vec3.Zero, want = Vec3.Zero;
            for (int i = first; i < frames.Count; i++)
            {
                var p = frames[i];
                double keep = 1;
                if (soft)
                {
                    double d = (cur.R.Rotate(p.Tgt.T) + cur.T - p.Ref.T - p.Ref.R.Rotate(m.T)).NormSq() / (0.03 * 0.03);
                    keep = 1 / (1 + d * d);
                }
                double age = now - p.T;
                double wy = keep * Math.Exp(-age / yawTau) / (p.SigR * p.SigR), wp = keep * Math.Exp(-age / posTau) / (p.SigP * p.SigP);
                double y = CalSolver.YawOf(p.Ref.R * m.R * p.Tgt.R.Conjugate() * back);
                c += wy * Math.Cos(y); s += wy * Math.Sin(y);
                wSum += wp;
                center = center + p.Tgt.T * wp;
                want = want + (p.Ref.T + p.Ref.R.Rotate(m.T)) * wp;
            }
            if (wSum <= 0 || c == 0 && s == 0) return false;
            Quat r = Quat.Exp(new Vec3(0, Math.Atan2(s, c), 0)) * tilt;
            world = new SE3(r, want * (1 / wSum) - r.Rotate(center * (1 / wSum)));
            double sp = 0, sr = 0;
            for (int i = first; i < frames.Count; i++)
            {
                var p = frames[i];
                sp += (world.R.Rotate(p.Tgt.T) + world.T - p.Ref.T - p.Ref.R.Rotate(m.T)).NormSq();
                double a = Quat.AngleDeg(world.R * p.Tgt.R, p.Ref.R * m.R);
                sr += a * a;
            }
            scatterP = Math.Sqrt(sp / n); scatterR = Math.Sqrt(sr / n);
            return true;
        }

        // How far apart two offsets are where the player is
        double Apart(SE3 a, SE3 b, out double deg)
        {
            Vec3 p = frames[frames.Count - 1].Tgt.T;
            deg = Quat.AngleDeg(a.R, b.R);
            return (a.R.Rotate(p) + a.T - b.R.Rotate(p) - b.T).Norm();
        }

        bool Track(double now)
        {
            SE3 recent, w;
            double sp, sr, deg;
            // Millimetres are averaged over many seconds; if the last second is further off, it is followed sooner
            if (Average(now, 1.0, 1.0, 3.0, true, out recent, out sp, out sr))
            {
                double d = Apart(recent, WorldTransform, out deg) * 1000;
                far += (d - far) * 0.05;
            }
            double hurry = 1 / (1 + (far / 12) * (far / 12));
            if (!Average(now, Math.Max(2, YawTau * hurry), Math.Max(1.2, PosTau * hurry), 1e9, true, out w, out sp, out sr)) return false;
            double mm = Apart(w, WorldTransform, out deg) * 1000;
            LiveErrorMm = LiveErrorMm * 0.9 + mm * 0.1;
            if (mm < 0.05 && deg < 0.005) return false;
            // Glide there, so that a better mount does not make anything hop
            WorldTransform = SE3.Blend(WorldTransform, w, 0.15);
            if (badSince < 0) StatusText = "持续校准中";
            return true;
        }

        // ---- sudden changes

        bool LookForJump(double now)
        {
            int n = 0, off = 0;
            SE3 m = MountTransform, cur = WorldTransform;
            for (int i = frames.Count - 1; i >= 0 && now - frames[i].T <= JumpSec; i--)
            {
                var p = frames[i];
                n++;
                double slack = 1 + (p.SigP / 0.0015 - 1) * 0.5;       // in fast movement more is normal
                if ((cur.R.Rotate(p.Tgt.T) + cur.T - p.Ref.T - p.Ref.R.Rotate(m.T)).Norm() > JumpPos * slack ||
                    Quat.AngleDeg(cur.R * p.Tgt.R, p.Ref.R * m.R) * Deg > JumpRot * slack) off++;
            }
            if (n < 8 || off < 0.9 * n)
            {
                // Right after the headset was recentered there is no need to wait
                if (!(now - refStep > 0.25 && now - refStep < 2.0 && OffSince(refStep + 0.03))) { badSince = -1; return false; }
                n = 0;
                for (int i = frames.Count - 1; i >= 0 && frames[i].T > refStep + 0.03; i--) n++;
                if (n < 5) return false;
            }
            if (badSince < 0) badSince = now;
            // A tracker that leapt by itself often returns within a second or two
            if (tgtStep > refStep + 0.3 && now - tgtStep < 2.5) return false;

            SE3 w; double sp, sr;
            var a = frames[Math.Max(0, frames.Count - n)]; var b = frames[frames.Count - 1];
            bool moving = Quat.AngleDeg(a.Ref.R, b.Ref.R) > 2 || (a.Ref.T - b.Ref.T).Norm() > 0.02;
            if (!LatencyKnown && moving && now - badSince < 5) return false;

            // Which way is up? Recentering the headset cannot tilt the world. If the tracker seems tilted, it is the tracker that moved.
            Vec3 lean = Vec3.Zero;
            int first = frames.Count - n;
            for (int i = first; i < frames.Count; i++)
            {
                var p = frames[i];
                lean = lean + (p.Ref.R * m.R * p.Tgt.R.Conjugate()).Rotate(new Vec3(0, 1, 0)) - cur.R.Rotate(new Vec3(0, 1, 0));
            }
            double tilted = (lean * (1.0 / n)).Norm();
            if (!Average(now, 1e9, 1e9, now - frames[first].T + 0.001, false, out w, out sp, out sr)) return false;
            double deg, apart = Apart(w, cur, out deg);
            if (tilted > 1.2 * Deg && apart < 0.15)
            {
                // The world is where it was, so it tells where the tracker is now
                var qs = new List<Quat>(); Vec3 t = Vec3.Zero;
                for (int i = first; i < frames.Count; i++) { SE3 k = frames[i].Ref.Inverse() * cur * frames[i].Tgt; qs.Add(k.R); t = t + k.T; }
                var mean = new SE3(LinearMath.MeanQuat(qs, null), t * (1.0 / n));
                double worstP = 0, worstR = 0;
                for (int i = first; i < frames.Count; i++)
                {
                    SE3 k = frames[i].Ref.Inverse() * cur * frames[i].Tgt;
                    worstP = Math.Max(worstP, (k.T - mean.T).Norm()); worstR = Math.Max(worstR, Quat.AngleDeg(k.R, mean.R));
                }
                if (worstP < 0.02 && worstR < 2.5)
                {
                    MountTransform = mean;
                    prior = new CalPrior { Mount = mean, SigP = 0.005, SigR = 1.5 * Deg, TiltX = tiltX, TiltZ = tiltZ, SigTilt = 0.15 * Deg };
                    MountConfirmed = false;
                    frames.RemoveRange(0, first);
                    sections.Clear();
                    NewSection(now);
                    BumpCount++;
                    badSince = -1;
                    StatusText = "头显上的 UTK 挪动了，已自动修正";
                    return false;
                }
            }
            else if (sp < 0.02 && sr < 2.0)
            {
                frames.RemoveRange(0, first);
                NewSection(now);
                JumpCount++;
                return Snap(w, "位置已自动对齐");
            }
            if (now - badSince > 5) Lose("UTK 的佩戴位置变了，请左右转头、上下点头");
            return false;
        }

        // Do all frames since then disagree with the present offset?
        bool OffSince(double t)
        {
            int n = 0, off = 0;
            SE3 m = MountTransform, cur = WorldTransform;
            for (int i = frames.Count - 1; i >= 0 && frames[i].T > t; i--)
            {
                var p = frames[i];
                n++;
                if ((cur.R.Rotate(p.Tgt.T) + cur.T - p.Ref.T - p.Ref.R.Rotate(m.T)).Norm() > JumpPos || Quat.AngleDeg(cur.R * p.Tgt.R, p.Ref.R * m.R) * Deg > JumpRot) off++;
            }
            return n >= 5 && off >= 0.9 * n;
        }

        // ---- mount

        void RefineMount(double now, bool force)
        {
            if (!force && (now - lastSolve < 1.0 || freshKeys < 4)) return;
            lastSolve = now;
            freshKeys = 0;
            var begin = new CalSolution { Mount = MountTransform, TiltX = tiltX, TiltZ = tiltZ };
            var sol = CalSolver.Solve(sections, prior, begin, 8);
            if (sol == null) return;
            // Does it fit badly? Then perhaps another mount altogether fits better.
            if ((sol.RmsPosMm > 12 || sol.RmsRotDeg > 1.5 || sol.Inliers < 0.8 * sol.Count) && now - lastLook > 3)
            {
                lastLook = now;
                var free = new CalPrior { TiltX = prior.TiltX, TiltZ = prior.TiltZ, SigTilt = prior.SigTilt };
                var other = CalSolver.Solve(sections, free, null, 15);
                if (other != null && other.FeetSigMm < LockFeetMm && other.MountSigDeg < LockMountDeg && other.RmsPosMm < 25 &&
                    other.Inliers >= sol.Inliers && (other.RmsPosMm < 0.6 * sol.RmsPosMm || other.Inliers > 1.2 * sol.Inliers))
                {
                    sol = other;
                    prior = free;
                }
            }
            if (sol.RmsPosMm > 40 || sol.FeetSigMm > 900) return;
            Take(sol);
            if (sol.MountSigDeg < 0.8 && sol.MountSigMm < 8) MountConfirmed = true;
        }
    }
    // One calibration: the tracker is held against a controller or the headset, both are moved together, then it is solved in one go.
    // It ends after a fixed number of points (250, about six seconds). Waiting until the expected error was small took 40 seconds
    // with real people, who cannot hold a tracker that still. Only a movement that leaves the result open gets more, up to twice as many.
    public class BatchHandCalibrator
    {
        const double Deg = Math.PI / 180;
        const double OpenFeetMm = 40.0;         // expected error at the feet from which the movement was too one-sided
        struct TimedPose { public double T; public SE3 Pose; }
        readonly List<TimedPose> refs = new List<TimedPose>(4096);
        readonly List<TimedPose> picked = new List<TimedPose>(1024);      // tracker poses worth using
        readonly TurnLag lag = new TurnLag();
        SE3 lastRef;
        bool hasLast;
        double lastLook;
        CalSolution quick;
        CalPrior prior = new CalPrior();

        public int TargetSamples { get; private set; }
        public int CollectedCount { get { return picked.Count; } }
        public double Progress { get { return Math.Min(0.99, picked.Count / (double)Math.Max(1, TargetSamples)); } }        // 0..1
        public bool NeedsMore { get; private set; }         // enough points, but all from much the same movement
        public double NodDeg { get; private set; }
        public double TurnDeg { get; private set; }
        public bool NotRigid { get { return lag.Loose; } }
        public bool Slipped { get; private set; }           // the tracker moved against the target meanwhile
        public double EstimatedLatencyMs { get; private set; }
        public double RmsPosMm { get; private set; }
        public double RmsRotDeg { get; private set; }
        public double FeetSigMm { get; private set; }       // expected error at the player's feet
        public double TiltX { get; private set; }           // of the UTK map, rad
        public double TiltZ { get; private set; }
        public int InlierCount { get; private set; }

        public BatchHandCalibrator(int targetSamples = 250) { TargetSamples = targetSamples; }

        // mapTilt: of the UTK map, as found last time
        public void Start(int targetSamples, Vec3? mapTilt = null)
        {
            TargetSamples = targetSamples;
            prior = CalPrior.FromTilt(mapTilt, 0.3);
            refs.Clear(); picked.Clear(); lag.Clear();
            hasLast = Slipped = NeedsMore = false;
            quick = null;
            lastLook = 0;
            InlierCount = 0;
            NodDeg = TurnDeg = EstimatedLatencyMs = RmsPosMm = RmsRotDeg = FeetSigMm = 0;
        }

        // Feed every frame. Returns true once the movement was enough for a good result.
        public bool FeedFrame(SE3 refPose, SE3 tgtPose, double now)
        {
            refs.Add(new TimedPose { T = now, Pose = refPose });
            lag.Feed(now, refPose.R, tgtPose.R);
            if (hasLast && (refPose.T - lastRef.T).Norm() < 0.004 && Quat.AngleDeg(refPose.R, lastRef.R) < 1.2) return false;
            lastRef = refPose; hasLast = true;
            if (picked.Count < 6000) picked.Add(new TimedPose { T = now, Pose = tgtPose });
            if (picked.Count >= TargetSamples * 2) return true;
            if (picked.Count < 40 || now - lastLook < 0.4 && picked.Count != TargetSamples) return false;
            lastLook = now;

            var s = Section(lag.Known ? lag.Ms : 30, 160);
            double nod, turn;
            Spread(s, out nod, out turn);
            NodDeg = nod; TurnDeg = turn;
            quick = CalSolver.Solve(new[] { s }, prior, quick, quick == null ? 15 : 6);
            double feet = quick == null ? 200 : quick.FeetSigMm;
            bool fits = quick != null && quick.RmsPosMm < 30 && quick.Inliers > 0.6 * quick.Count;
            if (!fits && quick != null) quick = null;       // begin afresh next time
            if (picked.Count < TargetSamples) return false;
            NeedsMore = !(fits && feet <= OpenFeetMm);
            return !NeedsMore;
        }

        // Range of looking up and down, and of turning, in degrees
        public static void Spread(CalSection s, out double nod, out double turn)
        {
            double up0 = 9, up1 = -9, ax = 0, az = 0, h0 = 9, h1 = -9;
            foreach (var p in s.Pairs)
            {
                Vec3 f = p.Ref.R.Rotate(new Vec3(0, 0, -1));
                double e = Math.Asin(Math.Max(-1, Math.Min(1, f.Y)));
                up0 = Math.Min(up0, e); up1 = Math.Max(up1, e);
                ax += f.X; az += f.Z;
            }
            double mid = Math.Atan2(ax, -az);
            foreach (var p in s.Pairs)
            {
                Vec3 f = p.Ref.R.Rotate(new Vec3(0, 0, -1));
                double d = Math.IEEERemainder(Math.Atan2(f.X, -f.Z) - mid, 2 * Math.PI);
                h0 = Math.Min(h0, d); h1 = Math.Max(h1, d);
            }
            nod = s.Pairs.Count == 0 ? 0 : (up1 - up0) / Deg;
            turn = s.Pairs.Count == 0 ? 0 : (h1 - h0) / Deg;
        }

        SE3 RefAt(double t)
        {
            int n = refs.Count;
            if (t <= refs[0].T) return refs[0].Pose;
            if (t >= refs[n - 1].T) return refs[n - 1].Pose;
            int lo = 0, hi = n - 1;
            while (hi - lo > 1) { int m = (lo + hi) >> 1; if (refs[m].T <= t) lo = m; else hi = m; }
            double dt = refs[hi].T - refs[lo].T;
            return SE3.Blend(refs[lo].Pose, refs[hi].Pose, dt > 1e-9 ? (t - refs[lo].T) / dt : 0);
        }

        // The samples as pairs, for a given delay of the tracker
        CalSection Section(double ms, int most)
        {
            var s = new CalSection();
            double first = refs[0].T, end = refs[refs.Count - 1].T;
            double step = Math.Max(1.0, picked.Count / (double)most);
            for (double k = 0; k < picked.Count; k += step)
            {
                var p = picked[(int)k];
                double at = p.T - ms * 0.001;
                if (at < first || at > end) continue;
                double b = Math.Min(end, at + 0.025), a = Math.Max(first, b - 0.05), d = Math.Max(0.01, b - a);
                SE3 x = RefAt(a), y = RefAt(b);
                double speed = (y.T - x.T).Norm() / d, turn = Quat.AngleDeg(x.R, y.R) * Deg / d;
                if (speed > 2.5 || turn > 6) continue;
                s.Pairs.Add(PosePair.Make(p.T, RefAt(at), p.Pose, speed, turn));
            }
            return s;
        }

        public bool Solve(out SE3 world, out SE3 mount)
        {
            world = mount = SE3.Identity;
            if (picked.Count < 30) return false;

            // The delay with which everything fits best: around the measured one, or over the whole range
            double lo = lag.Known ? lag.Ms - 24 : -40, hi = lag.Known ? lag.Ms + 24 : 160, step = lag.Known ? 4 : 10;
            double best = 0, bestScore = double.MaxValue;
            CalSolution sol = null;
            for (int pass = 0; pass < 2; pass++)
            {
                for (double ms = lo; ms <= hi + 0.01; ms += step)
                {
                    var c = CalSolver.Solve(new[] { Section(ms, 300) }, prior, sol, sol == null ? 20 : 8);
                    if (c == null || c.Inliers < 0.5 * c.Count) continue;
                    double score = c.RmsPosMm + 8 * c.RmsRotDeg + 20.0 * (1 - c.Inliers / (double)c.Count);
                    if (score < bestScore) { bestScore = score; best = ms; sol = c; }
                }
                if (sol == null) return false;
                lo = best - step; hi = best + step; step /= 5;
            }
            var all = Section(best, 1500);
            var f = CalSolver.Solve(new[] { all }, prior, sol, 25);
            if (f == null) return false;
            world = f.World(all);
            mount = f.Mount;
            EstimatedLatencyMs = best;
            TiltX = f.TiltX; TiltZ = f.TiltZ;
            RmsPosMm = f.RmsPosMm; RmsRotDeg = f.RmsRotDeg; InlierCount = f.Inliers; FeetSigMm = f.FeetSigMm;

            // Held loosely: in the beginning it sat elsewhere than at the end
            int n = all.Pairs.Count / 3;
            var at3 = new Vec3[3]; var r3 = new Quat[3];
            for (int k = 0; k < 3 && n > 5; k++)
            {
                var qs = new List<Quat>(); Vec3 t = Vec3.Zero;
                for (int i = k * n; i < (k + 1) * n; i++) { SE3 q = all.Pairs[i].Ref.Inverse() * world * all.Pairs[i].Tgt; qs.Add(q.R); t = t + q.T; }
                r3[k] = LinearMath.MeanQuat(qs, null); at3[k] = t * (1.0 / n);
            }
            Slipped = n > 5 && (Math.Max((at3[0] - at3[1]).Norm(), Math.Max((at3[1] - at3[2]).Norm(), (at3[0] - at3[2]).Norm())) > 0.015 ||
                Math.Max(Quat.AngleDeg(r3[0], r3[1]), Math.Max(Quat.AngleDeg(r3[1], r3[2]), Quat.AngleDeg(r3[0], r3[2]))) > 4);
            return RmsPosMm < 25 && RmsRotDeg < 3.5 && f.Inliers > 0.55 * f.Count && f.FeetSigMm < 60 && !(Slipped && RmsPosMm > 12);
        }
    }
    // Thread-safe binary-exact Named Pipe client for OpenVR-SpaceCalibratorDriver (\\.\pipe\OpenVRSpaceCalibratorDriver)
    public class SpaceCalIpcClient : IDisposable
    {
        public string PipeName = "OpenVRSpaceCalibratorDriver";
        readonly object sync = new object();
        NamedPipeClientStream pipe;
        public bool Connected { get { lock (sync) { return pipe != null && pipe.IsConnected; } } }
        public uint DriverVersion { get; private set; }
        public string LastError { get; private set; }

        public bool EnsureConnected()
        {
            lock (sync)
            {
                if (pipe != null && pipe.IsConnected) return true;
                DisconnectUnlocked();
                try
                {
                    pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
                    pipe.Connect(200);
                    byte[] req = new byte[8];                              // the type alone: no version reads more of it
                    BitConverter.GetBytes((int)1).CopyTo(req, 0);
                    pipe.Write(req, 0, req.Length);
                    pipe.Flush();
                    byte[] resp = new byte[8];
                    int n = ReadExact(resp, 8);
                    if (n == 8 && BitConverter.ToInt32(resp, 0) == 1)
                    {
                        DriverVersion = BitConverter.ToUInt32(resp, 4);
                        LastError = "";
                        return true;
                    }
                    LastError = "SpaceCalibrator 驱动握手响应异常";
                    DisconnectUnlocked();
                    return false;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    DisconnectUnlocked();
                    return false;
                }
            }
        }

        // The driver reads a message of exactly the size of its own version. Version 3 (SpaceCalibrator 1.4-bd and 1.5) added "lerp" and
        // "quash" at the end. Left out, it takes them from memory it never set, and "quash" hides the tracker 9001 m up in the sky.
        public static int MessageSize(uint driverVersion) { return driverVersion >= 3 ? 88 : driverVersion == 2 ? 80 : 72; }

        public bool SetDeviceTransform(uint openVrId, bool enabled, SE3 transform, double scale = 1.0)
        {
            lock (sync)
            {
                if (!EnsureConnected()) return false;
                try
                {
                    byte[] req = new byte[88];                             // 80 lerp, 81 quash: both off
                    BitConverter.GetBytes((int)2).CopyTo(req, 0);          // RequestSetDeviceTransform
                    BitConverter.GetBytes(openVrId).CopyTo(req, 8);        // openVRID
                    req[12] = (byte)(enabled ? 1 : 0);                     // enabled
                    req[13] = 1;                                           // updateTranslation
                    req[14] = 1;                                           // updateRotation
                    req[15] = 1;                                           // updateScale
                    BitConverter.GetBytes(transform.T.X).CopyTo(req, 16);
                    BitConverter.GetBytes(transform.T.Y).CopyTo(req, 24);
                    BitConverter.GetBytes(transform.T.Z).CopyTo(req, 32);
                    BitConverter.GetBytes(transform.R.W).CopyTo(req, 40);  // HmdQuaternion_t: w, x, y, z
                    BitConverter.GetBytes(transform.R.X).CopyTo(req, 48);
                    BitConverter.GetBytes(transform.R.Y).CopyTo(req, 56);
                    BitConverter.GetBytes(transform.R.Z).CopyTo(req, 64);
                    BitConverter.GetBytes(scale).CopyTo(req, 72);

                    pipe.Write(req, 0, MessageSize(DriverVersion));
                    pipe.Flush();
                    byte[] resp = new byte[8];
                    int n = ReadExact(resp, 8);
                    return n == 8 && BitConverter.ToInt32(resp, 0) == 2;   // ResponseSuccess
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    DisconnectUnlocked();
                    return false;
                }
            }
        }

        int ReadExact(byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int r = pipe.Read(buf, off, count - off);
                if (r <= 0) break;
                off += r;
            }
            return off;
        }

        void DisconnectUnlocked()
        {
            try { if (pipe != null) pipe.Dispose(); } catch { }
            pipe = null;
        }

        public void Disconnect() { lock (sync) { DisconnectUnlocked(); } }
        public void Dispose() { Disconnect(); }
    }

    // Where settings, the calibration and the state of the pose relay are kept. UTK_HUB_DATA: another place, for tests.
    public static class HubData
    {
        public static string Dir
        {
            get
            {
                string d = Environment.GetEnvironmentVariable("UTK_HUB_DATA");
                return !string.IsNullOrEmpty(d) ? d
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UTK Hub");
            }
        }
    }

    public static class SpaceCalProfileStore
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        public static string ProfilePath
        {
            get
            {
                Directory.CreateDirectory(HubData.Dir);
                return Path.Combine(HubData.Dir, "space_cal_profile.json");
            }
        }

        public static void Save(string refSerial, SE3 world, SE3 mount)
        {
            var obj = new Dictionary<string, object>
            {
                { "refSerial", refSerial ?? "" },
                { "worldR", new[] { world.R.W, world.R.X, world.R.Y, world.R.Z } },
                { "worldT", new[] { world.T.X, world.T.Y, world.T.Z } },
                { "mountR", new[] { mount.R.W, mount.R.X, mount.R.Y, mount.R.Z } },
                { "mountT", new[] { mount.T.X, mount.T.Y, mount.T.Z } },
                { "savedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }
            };
            File.WriteAllText(ProfilePath, Json.Serialize(obj), Encoding.UTF8);
        }

        public static bool TryLoad(out string refSerial, out SE3 world, out SE3 mount)
        {
            refSerial = ""; world = SE3.Identity; mount = SE3.Identity;
            if (!File.Exists(ProfilePath)) return false;
            try
            {
                var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(ProfilePath, Encoding.UTF8));
                if (d == null) return false;
                refSerial = d.ContainsKey("refSerial") && d["refSerial"] != null ? d["refSerial"].ToString() : "";
                double[] wr = ToDoubles(d["worldR"]), wt = ToDoubles(d["worldT"]);
                double[] mr = ToDoubles(d["mountR"]), mt = ToDoubles(d["mountT"]);
                if (wr.Length != 4 || wt.Length != 3 || mr.Length != 4 || mt.Length != 3) return false;
                world = new SE3(new Quat(wr[0], wr[1], wr[2], wr[3]), new Vec3(wt[0], wt[1], wt[2]));
                mount = new SE3(new Quat(mr[0], mr[1], mr[2], mr[3]), new Vec3(mt[0], mt[1], mt[2]));
                // Older builds could save "no offset" after taking over from SpaceCalibrator: not a calibration.
                if (world.T.Norm() < 0.003 && Quat.AngleDeg(world.R, Quat.Identity) < 0.1) return false;
                return true;
            }
            catch { return false; }
        }

        static double[] ToDoubles(object obj)
        {
            var list = obj as System.Collections.ArrayList;
            if (list == null) return new double[0];
            var res = new double[list.Count];
            for (int i = 0; i < list.Count; i++) res[i] = Convert.ToDouble(list[i]);
            return res;
        }
    }
}
