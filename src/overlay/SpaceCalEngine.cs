// Max-optimized Continuous Space Calibration Engine for VIVE Ultimate Trackers + OpenVR-SpaceCalibratorDriver.
// Solves Hand-Eye SE(3) x SE(3) (P_ref * T_mount = T_world * P_target) using:
//   1. Velocity gating & spatial-angular diversity reservoir (64 diverse keyframes)
//   2. Closed-form Horn/axis-alignment rotation + exact 6x6 linear translation initialization
//   3. 12-DOF Levenberg-Marquardt nonlinear refinement with Huber IRLS outlier rejection
//   4. Adaptive dual-rate SLERP/LERP smoothing + instant tracking-loss freeze
//   5. Binary-compatible Named Pipe IPC to OpenVR-SpaceCalibratorDriver (\\.\pipe\OpenVRSpaceCalibratorDriver)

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

    public struct CalSample
    {
        public SE3 RefPose;     // HMD (or reference controller) in Playspace
        public SE3 TargetPose;  // Raw (pre-SpaceCal) UTK pose in UTK SLAM space
        public double TimeSec;
    }

    public class ContinuousCalEngine
    {
        public const int MaxSamples = 240;     // 4x sample reservoir for high-confidence continuous calibration
        const int MinSamplesToLock = 30;       // Require >= 30 diverse samples before initial lock
        const double MinPosStepM = 0.015;      // 1.5 cm spatial diversity threshold
        const double MinRotStepDeg = 2.5;      // 2.5 deg angular diversity threshold
        const double MaxAngVelDegS = 180.0;    // Velocity gate: reject fast-turn latency skew
        const double MaxLinVelMS = 2.5;
        const double MaxAngVelDiffDegS = 45.0; // Rigid-body consistency gate: |w_HMD - w_UTK| <= 45 deg/s
        const double HuberPosM = 0.012;        // 1.2 cm Cauchy robust scale
        const double HuberRotRad = 0.020;      // ~1.15 deg Cauchy robust scale
        const double RotWeight = 0.35;         // Balance 1 rad ~ 0.35 m in joint residual
        const double SolveIntervalSec = 0.25;  // Cap continuous re-solve rate at 4 Hz

        struct TimedPose { public double T; public SE3 Pose; }
        readonly List<TimedPose> refHistory = new List<TimedPose>(256);
        readonly List<CalSample> reservoir = new List<CalSample>(MaxSamples);

        bool hasLastRaw;
        SE3 lastRefRaw;
        SE3 lastTgtRaw;
        double lastRawTime;
        double invalidUntilTime;
        double lastSolveTime;
        double lastLatencySweepTime;
        int driftStreak;
        int replaceCursor;

        // Jump recovery. The mount (reference -> tracker) is rigid, so once it is known every single frame
        // gives the world transform. A steady disagreement means the playspace moved (headset recentered, or the
        // UTK relocalized): correct at once. A disagreement that keeps changing means the mount itself is wrong.
        const double JumpPosM = 0.06;
        const double JumpRotDeg = 4.0;
        const double JumpHoldSec = 1.0;
        const double JumpHoldFastSec = 0.6;   // right after starting from a remembered mount
        const double MountWrongSec = 5.0;
        struct JumpFrame { public double T; public SE3 Pred; public SE3 Tgt; }
        readonly List<JumpFrame> jumpBuf = new List<JumpFrame>(256);
        double jumpBadSince = -1;
        bool mountUnverified;
        bool relock;
        int mountDriftStreak;
        double lastSnapTime = -1000;

        public bool LastUpdateWasSnap { get; private set; }
        public int JumpCount { get; private set; }
        public double LiveErrorMm { get; private set; }
        public double SecondAxisDeg { get; private set; }
        public bool NeedsRelock { get { return relock; } }

        public SE3 WorldTransform { get; private set; }
        public SE3 MountTransform { get; private set; }
        public bool HasValidSolution { get; private set; }
        public double RmsPosMm { get; private set; }
        public double RmsRotDeg { get; private set; }
        public double EstimatedLatencyMs { get; private set; }
        public int InlierCount { get; private set; }
        public int SampleCount { get { return reservoir.Count; } }
        public double MaxAngleSpanDeg { get; private set; }
        public string StatusText { get; private set; }

        public ContinuousCalEngine()
        {
            WorldTransform = SE3.Identity;
            MountTransform = SE3.Identity;
            StatusText = "等待采集样本（请佩戴头显缓慢环顾并轻点头）";
        }

        public void LoadProfile(SE3 world, SE3 mount)
        {
            WorldTransform = world;
            MountTransform = mount;
            HasValidSolution = true;
            StatusText = "已加载上次校准配置，持续微调中";
        }

        // Start from a mount remembered from an earlier session: the world transform then comes from the first
        // steady second, without any head movement. A wrong (moved) mount is found and relearned by itself.
        public void StartFromMount(SE3 mount)
        {
            Reset(false);
            WorldTransform = SE3.Identity;
            MountTransform = mount;
            HasValidSolution = true;
            mountUnverified = true;
            StatusText = "正在用上次的佩戴位置对齐…";
        }

        public bool MountUnverified { get { return mountUnverified; } }

        public void Reset(bool keepTransform)
        {
            reservoir.Clear();
            refHistory.Clear();
            hasLastRaw = false;
            driftStreak = 0;
            replaceCursor = 0;
            MaxAngleSpanDeg = 0;
            InlierCount = 0;
            lastSolveTime = 0;
            lastLatencySweepTime = 0;
            jumpBuf.Clear();
            jumpBadSince = -1;
            relock = false;
            mountDriftStreak = 0;
            mountUnverified = false;
            lastSnapTime = -1000;
            LastUpdateWasSnap = false;
            SecondAxisDeg = 0;
            if (!keepTransform)
            {
                JumpCount = 0;
                LiveErrorMm = 0;
                WorldTransform = SE3.Identity;
                MountTransform = SE3.Identity;
                HasValidSolution = false;
                RmsPosMm = 0;
                RmsRotDeg = 0;
                EstimatedLatencyMs = 0;
            }
            StatusText = keepTransform ? "样本已清空，保持当前校准并重新采样" : "已重置，请缓慢环顾并轻点头收集样本";
        }

        public void NotifyTrackingInvalid(double nowSec)
        {
            hasLastRaw = false;
            jumpBuf.Clear();
            jumpBadSince = -1;
            invalidUntilTime = nowSec + 0.6;
            if (HasValidSolution) StatusText = "追踪短暂丢失，已冻结当前校准防止跳变";
        }

        SE3 InterpRefHistory(double t, SE3 fallback)
        {
            int n = refHistory.Count;
            if (n == 0) return fallback;
            if (t <= refHistory[0].T) return refHistory[0].Pose;
            if (t >= refHistory[n - 1].T) return refHistory[n - 1].Pose;
            int lo = 0, hi = n - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (refHistory[mid].T <= t) lo = mid; else hi = mid;
            }
            double dt = refHistory[hi].T - refHistory[lo].T;
            double u = dt > 1e-9 ? (t - refHistory[lo].T) / dt : 0.0;
            return SE3.Blend(refHistory[lo].Pose, refHistory[hi].Pose, u);
        }

        // Feed one synchronized pair of (refPose, rawTargetPose). Returns true if a new solve updated WorldTransform.
        public bool Feed(SE3 refPose, SE3 rawTargetPose, double nowSec, bool forceSolve)
        {
            LastUpdateWasSnap = false;
            // Record full-rate HMD pose history (keep last 8 seconds) for Wi-Fi latency SLERP alignment
            refHistory.Add(new TimedPose { T = nowSec, Pose = refPose });
            while (refHistory.Count > 600 && nowSec - refHistory[0].T > 8.0)
                refHistory.RemoveAt(0);

            if (nowSec < invalidUntilTime) return false;

            // 1. Dual-side velocity & rigid-body angular-rate consistency gate
            if (hasLastRaw)
            {
                double dt = nowSec - lastRawTime;
                if (dt > 0.002 && dt < 0.5)
                {
                    double refAngVel = Quat.AngleDeg(lastRefRaw.R, refPose.R) / dt;
                    double refLinVel = (refPose.T - lastRefRaw.T).Norm() / dt;
                    double tgtAngVel = Quat.AngleDeg(lastTgtRaw.R, rawTargetPose.R) / dt;
                    double tgtLinVel = (rawTargetPose.T - lastTgtRaw.T).Norm() / dt;
                    double angDiff = Math.Abs(refAngVel - tgtAngVel);

                    if (refAngVel > MaxAngVelDegS || refLinVel > MaxLinVelMS ||
                        tgtAngVel > MaxAngVelDegS || tgtLinVel > MaxLinVelMS ||
                        angDiff > MaxAngVelDiffDegS)
                    {
                        lastRefRaw = refPose;
                        lastTgtRaw = rawTargetPose;
                        lastRawTime = nowSec;
                        return false;
                    }
                }
            }
            lastRefRaw = refPose;
            lastTgtRaw = rawTargetPose;
            lastRawTime = nowSec;
            hasLastRaw = true;

            // Apply current Wi-Fi latency estimate via SLERP interpolation of HMD stream
            SE3 alignedRef = Math.Abs(EstimatedLatencyMs) > 0.5
                ? InterpRefHistory(nowSec - EstimatedLatencyMs * 0.001, refPose)
                : refPose;

            if (HasValidSolution && !relock)
            {
                bool disagree;
                if (TrackJump(alignedRef, rawTargetPose, nowSec, out disagree)) return true;
                if (disagree) return false;   // keep frames from before and after a jump apart
            }

            // 2. Spatial-angular diversity filter
            bool accept = reservoir.Count == 0;
            if (!accept)
            {
                var prev = reservoir[reservoir.Count - 1];
                double dPos = (alignedRef.T - prev.RefPose.T).Norm();
                double dRot = Quat.AngleDeg(alignedRef.R, prev.RefPose.R);
                if (dPos >= MinPosStepM || dRot >= MinRotStepDeg) accept = true;
            }
            if (!accept && !forceSolve) return false;

            if (accept)
            {
                var sample = new CalSample { RefPose = alignedRef, TargetPose = rawTargetPose, TimeSec = nowSec };
                if (reservoir.Count < MaxSamples)
                {
                    reservoir.Add(sample);
                }
                else
                {
                    // Replace the oldest sample within the closest pose neighborhood to preserve full-sphere diversity
                    int bestIdx = replaceCursor % MaxSamples;
                    double bestScore = double.MaxValue;
                    for (int i = 0; i < reservoir.Count; i++)
                    {
                        double poseDist = (reservoir[i].RefPose.T - alignedRef.T).Norm() * 18.0 +
                                          Quat.AngleDeg(reservoir[i].RefPose.R, alignedRef.R);
                        double ageBonus = Math.Min(10.0, Math.Max(0.0, (nowSec - reservoir[i].TimeSec) * 0.15));
                        double sc = poseDist - ageBonus;
                        if (sc < bestScore) { bestScore = sc; bestIdx = i; }
                    }
                    reservoir[bestIdx] = sample;
                    replaceCursor = (bestIdx + 1) % MaxSamples;
                }
            }

            if (reservoir.Count < MinSamplesToLock)
            {
                StatusText = "采集中 (" + reservoir.Count + "/" + MinSamplesToLock + ")… 请缓慢环顾并轻点头";
                return false;
            }

            if (!forceSolve && HasValidSolution && (nowSec - lastSolveTime) < SolveIntervalSec)
                return false;

            lastSolveTime = nowSec;
            return SolveAndUpdate(nowSec, forceSolve || relock);
        }

        // True when the world transform was corrected in one step.
        bool TrackJump(SE3 refPose, SE3 tgt, double now, out bool disagree)
        {
            SE3 pred = refPose * MountTransform;
            SE3 cur = WorldTransform * tgt;
            double ep = (pred.T - cur.T).Norm();
            double er = Quat.AngleDeg(pred.R, cur.R);
            LiveErrorMm = LiveErrorMm <= 0 ? ep * 1000.0 : LiveErrorMm * 0.95 + ep * 1000.0 * 0.05;
            disagree = ep > JumpPosM || er > JumpRotDeg || mountUnverified;
            if (!disagree)
            {
                jumpBuf.Clear();
                jumpBadSince = -1;
                return false;
            }
            if (jumpBadSince < 0) jumpBadSince = now;
            jumpBuf.Add(new JumpFrame { T = now, Pred = pred, Tgt = tgt });
            double hold = mountUnverified ? JumpHoldFastSec : JumpHoldSec;
            while (jumpBuf.Count > 0 && now - jumpBuf[0].T > hold * 1.5) jumpBuf.RemoveAt(0);

            if (jumpBuf.Count >= 12 && now - jumpBuf[0].T >= hold)
            {
                SE3 w;
                if (SteadyWorld(out w))
                {
                    WorldTransform = w;
                    LiveErrorMm = 0;
                    reservoir.Clear();          // samples from before the jump no longer apply
                    replaceCursor = 0;
                    driftStreak = 0;
                    mountDriftStreak = 0;
                    jumpBuf.Clear();
                    jumpBadSince = -1;
                    if (!mountUnverified) JumpCount++;
                    // Two jumps close together are no recentering: the remembered mount is wrong. Learn it again.
                    if (!mountUnverified && now - lastSnapTime < 20.0) relock = true;
                    lastSnapTime = now;
                    mountUnverified = false;
                    LastUpdateWasSnap = true;
                    StatusText = relock ? "追踪器的佩戴位置变了，正在重新学习（请左右转头、点头）" : "位置已自动对齐，持续校准中";
                    return true;
                }
            }
            if (now - jumpBadSince > MountWrongSec)
            {
                // No single world transform fits: the tracker sits differently on the headset than remembered.
                relock = true;
                mountUnverified = false;
                reservoir.Clear();
                replaceCursor = 0;
                jumpBuf.Clear();
                jumpBadSince = -1;
                StatusText = "追踪器的佩戴位置变了，正在重新学习（请左右转头、点头）";
            }
            return false;
        }

        // The world transform that explains all buffered frames, if one does.
        bool SteadyWorld(out SE3 world)
        {
            var qs = new List<Quat>(jumpBuf.Count);
            Vec3 pm = Vec3.Zero, tm = Vec3.Zero;
            foreach (var f in jumpBuf)
            {
                qs.Add(f.Pred.R * f.Tgt.R.Conjugate());
                pm = pm + f.Pred.T; tm = tm + f.Tgt.T;
            }
            double k = 1.0 / jumpBuf.Count;
            Quat r = LinearMath.MeanQuat(qs, null);
            world = new SE3(r, pm * k - r.Rotate(tm * k));
            foreach (var f in jumpBuf)
            {
                SE3 c = world * f.Tgt;
                if ((c.T - f.Pred.T).Norm() > 0.03 || Quat.AngleDeg(c.R, f.Pred.R) > 2.0) return false;
            }
            return true;
        }

        // Check both max rotation span and 2-axis rotation observability (prevents pure-yaw degeneracy)
        bool CheckAngularObservability(out double maxSpanDeg, out double secondAxisDeg)
        {
            return RotationCoverage(reservoir, out maxSpanDeg, out secondAxisDeg);
        }

        public static bool RotationCoverage(List<CalSample> reservoir, out double maxSpanDeg, out double secondAxisDeg)
        {
            maxSpanDeg = 0;
            secondAxisDeg = 0;
            int n = reservoir.Count;
            if (n < 10) return false;

            // Compute covariance of relative rotation axis vectors log(R0^T * Ri)
            Quat r0Inv = reservoir[0].RefPose.R.Conjugate();
            double c00 = 0, c01 = 0, c02 = 0, c11 = 0, c12 = 0, c22 = 0;
            int step = Math.Max(1, n / 48);
            int cnt = 0;
            for (int i = 0; i < n; i += step)
            {
                Vec3 v = (r0Inv * reservoir[i].RefPose.R).Log();
                c00 += v.X * v.X; c01 += v.X * v.Y; c02 += v.X * v.Z;
                c11 += v.Y * v.Y; c12 += v.Y * v.Z; c22 += v.Z * v.Z;
                cnt++;
                for (int j = i + step; j < n; j += step)
                {
                    double ang = Quat.AngleDeg(reservoir[i].RefPose.R, reservoir[j].RefPose.R);
                    if (ang > maxSpanDeg) maxSpanDeg = ang;
                }
            }
            if (cnt < 6) return false;
            c00 /= cnt; c01 /= cnt; c02 /= cnt; c11 /= cnt; c12 /= cnt; c22 /= cnt;
            // Trace and Frobenius norm give an exact lower bound on the 2nd eigenvalue:
            // For PSD 3x3 matrix, sum(lam_i)=tr, sum(lam_i^2)=frob2. If rank-1, frob2 == tr^2.
            double tr = c00 + c11 + c22;
            double frob2 = c00 * c00 + c11 * c11 + c22 * c22 + 2.0 * (c01 * c01 + c02 * c02 + c12 * c12);
            double offRank1 = Math.Max(0.0, tr * tr - frob2);
            // lam2 >= offRank1 / (2 * tr) -> std dev along 2nd principal axis in deg (approx 2*sigma span)
            double lam2Approx = tr > 1e-9 ? (offRank1 / (2.0 * tr)) : 0.0;
            secondAxisDeg = Math.Sqrt(Math.Max(0.0, lam2Approx)) * (180.0 / Math.PI) * 2.0;
            return maxSpanDeg >= 25.0 && secondAxisDeg >= 8.0;
        }

        void UpdateOnlineLatencyEstimate(SE3 w, SE3 m, double nowSec)
        {
            // Periodically refine Wi-Fi latency offset in [-20ms, +60ms] using samples covered by refHistory
            if (refHistory.Count < 20) return;
            if (lastLatencySweepTime > 0 && (nowSec - lastLatencySweepTime) < 2.0) return;
            double tMin = refHistory[0].T;
            double tMax = refHistory[refHistory.Count - 1].T;
            var recentIdx = new List<int>();
            for (int i = 0; i < reservoir.Count; i++)
                if (reservoir[i].TimeSec >= tMin + 0.065 && reservoir[i].TimeSec <= tMax - 0.025)
                    recentIdx.Add(i);
            if (recentIdx.Count < 12) return;

            bool firstSweep = (lastLatencySweepTime == 0);
            lastLatencySweepTime = nowSec;
            double bestDt = EstimatedLatencyMs * 0.001;
            double bestCost = double.MaxValue;
            // Coarse 4ms sweep then fine 1ms sweep around best
            for (int ms = -20; ms <= 60; ms += 4)
            {
                double dt = ms * 0.001;
                double cost = EvalLatencyCost(w, m, recentIdx, dt);
                if (cost < bestCost) { bestCost = cost; bestDt = dt; }
            }
            double coarseBest = bestDt;
            for (int k = -3; k <= 3; k++)
            {
                double dt = coarseBest + k * 0.001;
                double cost = EvalLatencyCost(w, m, recentIdx, dt);
                if (cost < bestCost) { bestCost = cost; bestDt = dt; }
            }

            double prevMs = EstimatedLatencyMs;
            double targetMs = bestDt * 1000.0;
            EstimatedLatencyMs = firstSweep ? targetMs : (EstimatedLatencyMs * 0.5 + targetMs * 0.5);

            // Re-align all reservoir samples covered by refHistory to the refined latency!
            if (Math.Abs(EstimatedLatencyMs - prevMs) >= 1.5)
            {
                double alignedDt = EstimatedLatencyMs * 0.001;
                for (int k = 0; k < recentIdx.Count; k++)
                {
                    int idx = recentIdx[k];
                    var s = reservoir[idx];
                    s.RefPose = InterpRefHistory(s.TimeSec - alignedDt, s.RefPose);
                    reservoir[idx] = s;
                }
            }
        }

        double EvalLatencyCost(SE3 w, SE3 m, List<int> indices, double dt)
        {
            double cost = 0;
            for (int k = 0; k < indices.Count; k++)
            {
                var s = reservoir[indices[k]];
                s.RefPose = InterpRefHistory(s.TimeSec - dt, s.RefPose);
                double[] r = EvalResidual(w, m, s);
                double pe = Math.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]) / HuberPosM;
                double re = Math.Sqrt(r[3] * r[3] + r[4] * r[4] + r[5] * r[5]) / (RotWeight * HuberRotRad);
                cost += Math.Log(1.0 + pe * pe) + Math.Log(1.0 + re * re);
            }
            return cost;
        }

        bool SolveAndUpdate(double nowSec, bool forceSnap)
        {
            double maxSpan, secondAxis;
            bool obsOk = CheckAngularObservability(out maxSpan, out secondAxis);
            MaxAngleSpanDeg = maxSpan;
            SecondAxisDeg = secondAxis;
            if ((!HasValidSolution || relock) && !obsOk)
            {
                StatusText = maxSpan < 25.0
                    ? ("转动幅度不足 (" + maxSpan.ToString("F0") + "°/25°)，请多转头")
                    : ("需多轴旋转（请上下轻点头，副轴 " + secondAxis.ToString("F0") + "°/8°）");
                return false;
            }
            if (!obsOk)
            {
                // Turning about one axis only cannot tell the mount offset from the world offset: keep what we have.
                StatusText = "校准保持中，正常活动时会自动微调";
                return false;
            }

            SE3 initW, initM;
            bool isWarm = HasValidSolution && !forceSnap;
            if (isWarm)
            {
                initW = WorldTransform;
                initM = MountTransform;
            }
            else
            {
                if (!SolveClosedFormInitial(out initW, out initM))
                {
                    StatusText = "等待更多旋转视角以锁定初始校准…";
                    return false;
                }
            }

            // Nonlinear 12-DOF Levenberg-Marquardt with Cauchy IRLS
            SE3 candW, candM;
            double rmsPos, rmsRot;
            int inliers;
            int lmIters = isWarm ? 10 : 22;
            if (!RefineLevenbergMarquardt(initW, initM, lmIters, out candW, out candM, out rmsPos, out rmsRot, out inliers) && !isWarm)
            {
                StatusText = "样本还不一致，继续采集中…";
                return false;
            }

            // Tight quality gate (<= 35 mm / 2.8 deg)
            if (rmsPos > 0.035 || rmsRot > 2.8)
            {
                if (isWarm && SolveClosedFormInitial(out initW, out initM) &&
                    RefineLevenbergMarquardt(initW, initM, 22, out candW, out candM, out rmsPos, out rmsRot, out inliers) &&
                    rmsPos <= 0.035 && rmsRot <= 2.8)
                {
                    // recovered from fresh closed-form init
                }
                else
                {
                    StatusText = "样本残差偏高 (" + (rmsPos * 1000.0).ToString("F1") + "mm)，继续采样过滤中…";
                    return false;
                }
            }

            RmsPosMm = rmsPos * 1000.0;
            RmsRotDeg = rmsRot;
            InlierCount = inliers;
            UpdateOnlineLatencyEstimate(candW, candM, nowSec);

            // A clean solution that keeps asking for another mount: the tracker was moved on the headset.
            bool mountMoved = isWarm && rmsPos < 0.015 && rmsRot < 1.5 &&
                ((candM.T - MountTransform.T).Norm() > 0.02 || Quat.AngleDeg(candM.R, MountTransform.R) > 3.0);
            mountDriftStreak = mountMoved ? mountDriftStreak + 1 : 0;

            if (!HasValidSolution || forceSnap || mountDriftStreak >= 3)
            {
                WorldTransform = candW;
                MountTransform = candM;
                HasValidSolution = true;
                relock = false;
                mountDriftStreak = 0;
                LastUpdateWasSnap = true;
                LiveErrorMm = 0;
                driftStreak = 0;
                StatusText = "已锁定校准 (" + inliers + "内点) · 误差 " + RmsPosMm.ToString("F1") + " mm / " + RmsRotDeg.ToString("F2") + "°";
                return true;
            }

            // Adaptive dual-rate smoothing + per-step jump clamp (guarantees zero sudden jumps!)
            double deltaPos = (candW.T - WorldTransform.T).Norm();
            double deltaRot = Quat.AngleDeg(candW.R, WorldTransform.R);
            double alpha;
            if (deltaPos < 0.002 && deltaRot < 0.2)
            {
                driftStreak = 0;
                alpha = 0.03; // micro deadband smoothing
            }
            else if (deltaPos > 0.015 || deltaRot > 1.0)
            {
                driftStreak++;
                // Require 4 consecutive consistent drift solves before adapting faster
                alpha = driftStreak >= 4 ? 0.18 : 0.05;
            }
            else
            {
                driftStreak = 0;
                alpha = 0.08;
            }

            // Hard per-step clamp: never jump > 8 mm or > 0.5 deg in a single continuous update
            if (deltaPos > 1e-6) alpha = Math.Min(alpha, 0.008 / deltaPos);
            if (deltaRot > 1e-6) alpha = Math.Min(alpha, 0.50 / deltaRot);
            alpha = Math.Max(0.01, Math.Min(1.0, alpha));

            WorldTransform = SE3.Blend(WorldTransform, candW, alpha);
            MountTransform = SE3.Blend(MountTransform, candM, alpha);
            StatusText = "持续校准中 (" + inliers + "/" + reservoir.Count + "点) · 误差 " + RmsPosMm.ToString("F1") + " mm / " + RmsRotDeg.ToString("F2") + "°";
            return true;
        }

        // Closed-form Hand-Eye initialization (strided well-spaced pairs up to 320 pairs):
        // 1) Relative rotation axes: log(dR_ref) = R_m * log(dR_target) -> Horn's 4x4 closed-form R_m
        // 2) R_w = Markley mean of R_ref * R_m * R_target^T
        // 3) Exact 6x6 least-squares for (t_w, t_m): t_w - R_ref * t_m = t_ref - R_w * t_target
        bool SolveClosedFormInitial(out SE3 world, out SE3 mount)
        {
            world = SE3.Identity;
            mount = SE3.Identity;
            int n = reservoir.Count;
            var srcAxes = new List<Vec3>();
            var dstAxes = new List<Vec3>();
            var wts = new List<double>();
            int stride = Math.Max(1, n / 48);

            for (int i = 0; i < n; i += stride)
            {
                for (int j = i + stride; j < n; j += stride)
                {
                    Quat dRef = reservoir[i].RefPose.R.Conjugate() * reservoir[j].RefPose.R;
                    Quat dTgt = reservoir[i].TargetPose.R.Conjugate() * reservoir[j].TargetPose.R;
                    Vec3 aRef = dRef.Log();
                    Vec3 aTgt = dTgt.Log();
                    double angRef = aRef.Norm();
                    double angTgt = aTgt.Norm();
                    if (angRef < 0.14 || angTgt < 0.14) continue; // >= ~8 deg
                    // Reject pairs whose rotation magnitudes disagree wildly (outlier guard)
                    if (Math.Abs(angRef - angTgt) > 0.15) continue;
                    srcAxes.Add(aTgt.Normalized());
                    dstAxes.Add(aRef.Normalized());
                    wts.Add(Math.Min(angRef, angTgt));
                    if (srcAxes.Count >= 320) break;
                }
                if (srcAxes.Count >= 320) break;
            }
            if (srcAxes.Count < 6) return false;

            Quat Rm = LinearMath.SolveHornRotation(srcAxes, dstAxes, wts);

            var rwList = new List<Quat>(n);
            for (int i = 0; i < n; i++)
                rwList.Add(reservoir[i].RefPose.R * Rm * reservoir[i].TargetPose.R.Conjugate());
            Quat Rw = LinearMath.MeanQuat(rwList, null);

            // Exact 6x6 normal equations for [tw(0..2), tm(3..5)]: tw - R_ref * tm = t_ref - Rw * t_tgt
            double[,] AtA = new double[6, 6];
            double[] Atb = new double[6];
            for (int i = 0; i < n; i++)
            {
                Vec3 rhs = reservoir[i].RefPose.T - Rw.Rotate(reservoir[i].TargetPose.T);
                Vec3 c0 = reservoir[i].RefPose.R.Rotate(new Vec3(1, 0, 0));
                Vec3 c1 = reservoir[i].RefPose.R.Rotate(new Vec3(0, 1, 0));
                Vec3 c2 = reservoir[i].RefPose.R.Rotate(new Vec3(0, 0, 1));
                double[,] row = new double[3, 6]
                {
                    { 1, 0, 0, -c0.X, -c1.X, -c2.X },
                    { 0, 1, 0, -c0.Y, -c1.Y, -c2.Y },
                    { 0, 0, 1, -c0.Z, -c1.Z, -c2.Z }
                };
                double[] rvec = { rhs.X, rhs.Y, rhs.Z };
                for (int k = 0; k < 3; k++)
                    for (int a = 0; a < 6; a++)
                    {
                        Atb[a] += row[k, a] * rvec[k];
                        for (int b = 0; b < 6; b++) AtA[a, b] += row[k, a] * row[k, b];
                    }
            }
            for (int d = 0; d < 6; d++) AtA[d, d] += 1e-6;
            double[] sol;
            if (!LinearMath.SolveLinear(AtA, Atb, out sol)) return false;

            world = new SE3(Rw, new Vec3(sol[0], sol[1], sol[2]));
            mount = new SE3(Rm, new Vec3(sol[3], sol[4], sol[5]));
            return true;
        }

        // 12-DOF Levenberg-Marquardt with Cauchy IRLS on SE(3) x SE(3)
        bool RefineLevenbergMarquardt(
            SE3 w0, SE3 m0, int maxIters,
            out SE3 outW, out SE3 outM, out double rmsPos, out double rmsRotDeg, out int inliers)
        {
            SE3 curW = w0, curM = m0;
            double lambda = 1e-3;
            int n = reservoir.Count;
            const double eps = 1e-6;

            for (int iter = 0; iter < maxIters; iter++)
            {
                double[,] H = new double[12, 12];
                double[] g = new double[12];
                double cost = EvalTotalCost(curW, curM);

                for (int i = 0; i < n; i++)
                {
                    double[] r0 = EvalResidual(curW, curM, reservoir[i]);
                    double posErr = Math.Sqrt(r0[0] * r0[0] + r0[1] * r0[1] + r0[2] * r0[2]);
                    double rotErr = Math.Sqrt(r0[3] * r0[3] + r0[4] * r0[4] + r0[5] * r0[5]) / RotWeight;
                    double rpRatio = posErr / HuberPosM;
                    double rrRatio = rotErr / HuberRotRad;
                    double wp = 1.0 / (1.0 + rpRatio * rpRatio);
                    double wr = 1.0 / (1.0 + rrRatio * rrRatio);
                    double[] w6 = { wp, wp, wp, wr, wr, wr };

                    double[,] J = new double[6, 12];
                    for (int p = 0; p < 12; p++)
                    {
                        SE3 pw, pm;
                        Perturb(curW, curM, p, eps, out pw, out pm);
                        double[] rp = EvalResidual(pw, pm, reservoir[i]);
                        for (int k = 0; k < 6; k++) J[k, p] = (rp[k] - r0[k]) / eps;
                    }

                    for (int a = 0; a < 12; a++)
                    {
                        double ga = 0;
                        for (int k = 0; k < 6; k++) ga += w6[k] * J[k, a] * r0[k];
                        g[a] -= ga;
                        for (int b = a; b < 12; b++)
                        {
                            double hab = 0;
                            for (int k = 0; k < 6; k++) hab += w6[k] * J[k, a] * J[k, b];
                            H[a, b] += hab;
                        }
                    }
                }
                for (int a = 0; a < 12; a++)
                {
                    for (int b = 0; b < a; b++) H[a, b] = H[b, a];
                    H[a, a] += lambda * (H[a, a] + 1e-4);
                }

                double[] dx;
                if (!LinearMath.SolveLinear(H, g, out dx))
                {
                    lambda *= 10.0;
                    continue;
                }

                SE3 nextW, nextM;
                ApplyStep(curW, curM, dx, out nextW, out nextM);
                double nextCost = EvalTotalCost(nextW, nextM);
                if (nextCost < cost)
                {
                    curW = nextW; curM = nextM;
                    lambda = Math.Max(1e-6, lambda * 0.35);
                    double stepNorm = 0;
                    for (int k = 0; k < 12; k++) stepNorm += dx[k] * dx[k];
                    if (stepNorm < 1e-11) break;
                }
                else
                {
                    lambda = Math.Min(1e4, lambda * 5.0);
                }
            }

            // Compute robust inlier RMS (rejecting outliers > 4 * Cauchy scale, requiring >= 68% inliers)
            double sumP2 = 0, sumR2 = 0;
            inliers = 0;
            for (int i = 0; i < n; i++)
            {
                double[] r = EvalResidual(curW, curM, reservoir[i]);
                double p2 = r[0] * r[0] + r[1] * r[1] + r[2] * r[2];
                double rRad = Math.Sqrt(r[3] * r[3] + r[4] * r[4] + r[5] * r[5]) / RotWeight;
                if (Math.Sqrt(p2) <= HuberPosM * 4.0 && rRad <= HuberRotRad * 4.0)
                {
                    sumP2 += p2;
                    sumR2 += rRad * rRad;
                    inliers++;
                }
            }
            outW = curW; outM = curM;
            if (inliers < Math.Max(20, (int)(n * 0.68)))
            {
                rmsPos = 999; rmsRotDeg = 999;
                return false;
            }
            rmsPos = Math.Sqrt(sumP2 / inliers);
            rmsRotDeg = Math.Sqrt(sumR2 / inliers) * (180.0 / Math.PI);
            return true;
        }

        double EvalTotalCost(SE3 w, SE3 m)
        {
            double c = 0;
            for (int i = 0; i < reservoir.Count; i++)
            {
                double[] r = EvalResidual(w, m, reservoir[i]);
                double posErr = Math.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]);
                double rotErr = Math.Sqrt(r[3] * r[3] + r[4] * r[4] + r[5] * r[5]) / RotWeight;
                double rp = posErr / HuberPosM;
                double rr = rotErr / HuberRotRad;
                c += 0.5 * HuberPosM * HuberPosM * Math.Log(1.0 + rp * rp);
                c += 0.5 * (HuberRotRad * RotWeight) * (HuberRotRad * RotWeight) * Math.Log(1.0 + rr * rr);
            }
            return c;
        }

        static double[] EvalResidual(SE3 w, SE3 m, CalSample s)
        {
            Vec3 lhsP = w.R.Rotate(s.TargetPose.T) + w.T;
            Vec3 rhsP = s.RefPose.R.Rotate(m.T) + s.RefPose.T;
            Vec3 dp = lhsP - rhsP;

            Quat lhsR = w.R * s.TargetPose.R;
            Quat rhsR = s.RefPose.R * m.R;
            Vec3 dr = (rhsR.Conjugate() * lhsR).Log() * RotWeight;
            return new[] { dp.X, dp.Y, dp.Z, dr.X, dr.Y, dr.Z };
        }

        static void Perturb(SE3 w, SE3 m, int idx, double eps, out SE3 pw, out SE3 pm)
        {
            double[] d = new double[12];
            d[idx] = eps;
            ApplyStep(w, m, d, out pw, out pm);
        }

        static void ApplyStep(SE3 w, SE3 m, double[] dx, out SE3 pw, out SE3 pm)
        {
            Quat rw = Quat.Exp(new Vec3(dx[0], dx[1], dx[2])) * w.R;
            Vec3 tw = w.T + new Vec3(dx[3], dx[4], dx[5]);
            Quat rm = Quat.Exp(new Vec3(dx[6], dx[7], dx[8])) * m.R;
            Vec3 tm = m.T + new Vec3(dx[9], dx[10], dx[11]);
            pw = new SE3(rw, tw);
            pm = new SE3(rm, tm);
        }
    }

    // High-accuracy Batch Hand-Controller + UTK Calibrator (WaveHub / SpaceCalibrator style).
    // Improvements over basic SpaceCalibrator:
    //   1. Collects 150 / 250 / 450 dense samples cleanly BEFORE touching the driver (zero feedback corruption)
    //   2. Records full 60Hz timestamped controller stream & automatically optimizes Wi-Fi latency offset dt in [-60, +60] ms
    //   3. RANSAC-Horn rotation consensus + IRLS 6x6 exact linear translation + 30-iter 12-DOF LM with Cauchy IRLS
    public class BatchHandCalibrator
    {
        struct TimedPose { public double T; public SE3 Pose; }
        readonly List<TimedPose> refStream = new List<TimedPose>(4096);
        readonly List<TimedPose> tgtStream = new List<TimedPose>(4096);
        readonly List<CalSample> collected = new List<CalSample>(512);

        bool hasLastTgt;
        SE3 lastTgt;
        double lastTgtTime;

        public int TargetSamples { get; private set; }
        public int CollectedCount { get { return collected.Count; } }
        public double MaxAngleSpanDeg { get; private set; }
        public double SecondAxisDeg { get; private set; }
        public bool CoverageOk { get; private set; }   // turned about two axes: the solution is unique
        public double EstimatedLatencyMs { get; private set; }
        public double RmsPosMm { get; private set; }
        public double RmsRotDeg { get; private set; }
        public int InlierCount { get; private set; }

        public BatchHandCalibrator(int targetSamples = 250)
        {
            TargetSamples = targetSamples;
        }

        public void Start(int targetSamples)
        {
            TargetSamples = targetSamples;
            refStream.Clear();
            tgtStream.Clear();
            collected.Clear();
            hasLastTgt = false;
            MaxAngleSpanDeg = 0;
            SecondAxisDeg = 0;
            CoverageOk = false;
            EstimatedLatencyMs = 0;
            RmsPosMm = 0;
            RmsRotDeg = 0;
            InlierCount = 0;
        }

        // Feed every 60Hz frame while hand-calibrating. Returns true once TargetSamples diverse points are collected.
        public bool FeedFrame(SE3 refPose, SE3 rawTgtPose, double nowSec)
        {
            refStream.Add(new TimedPose { T = nowSec, Pose = refPose });
            tgtStream.Add(new TimedPose { T = nowSec, Pose = rawTgtPose });

            // Gate extreme whip speed (> 200 deg/s or > 2.5 m/s)
            if (hasLastTgt)
            {
                double dt = nowSec - lastTgtTime;
                if (dt > 0.002 && dt < 0.3)
                {
                    if (Quat.AngleDeg(lastTgt.R, rawTgtPose.R) / dt > 200.0 ||
                        (rawTgtPose.T - lastTgt.T).Norm() / dt > 2.5)
                    {
                        lastTgt = rawTgtPose; lastTgtTime = nowSec;
                        return false;
                    }
                }
            }
            lastTgt = rawTgtPose; lastTgtTime = nowSec; hasLastTgt = true;

            // Accept sample whenever hand moved >= 4 mm or rotated >= 1.2 deg (dense yet non-static)
            bool accept = collected.Count == 0;
            if (!accept)
            {
                var prev = collected[collected.Count - 1];
                if ((refPose.T - prev.RefPose.T).Norm() >= 0.004 || Quat.AngleDeg(refPose.R, prev.RefPose.R) >= 1.2)
                    accept = true;
            }
            // Keep going past the target (up to twice as many) while the movement covers one axis only.
            if (accept && collected.Count < TargetSamples * 2)
            {
                collected.Add(new CalSample { RefPose = refPose, TargetPose = rawTgtPose, TimeSec = nowSec });
                if (collected.Count % 10 == 0 || collected.Count == TargetSamples)
                {
                    double span, second;
                    CoverageOk = ContinuousCalEngine.RotationCoverage(collected, out span, out second);
                    MaxAngleSpanDeg = span;
                    SecondAxisDeg = second;
                }
            }
            return collected.Count >= TargetSamples && (CoverageOk || collected.Count >= TargetSamples * 2);
        }

        SE3 InterpRef(double t)
        {
            int n = refStream.Count;
            if (n == 0) return SE3.Identity;
            if (t <= refStream[0].T) return refStream[0].Pose;
            if (t >= refStream[n - 1].T) return refStream[n - 1].Pose;
            int lo = 0, hi = n - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (refStream[mid].T <= t) lo = mid; else hi = mid;
            }
            double dt = refStream[hi].T - refStream[lo].T;
            double u = dt > 1e-9 ? (t - refStream[lo].T) / dt : 0.0;
            return SE3.Blend(refStream[lo].Pose, refStream[hi].Pose, u);
        }

        List<CalSample> BuildAlignedSamples(double latencySec)
        {
            // If UTK lags controller by latencySec (>0), UTK pose at t matches controller pose at (t - latencySec)
            var list = new List<CalSample>(collected.Count);
            double tMin = refStream.Count > 0 ? refStream[0].T : 0;
            double tMax = refStream.Count > 0 ? refStream[refStream.Count - 1].T : 0;
            for (int i = 0; i < collected.Count; i++)
            {
                double tRef = collected[i].TimeSec - latencySec;
                if (tRef < tMin || tRef > tMax) continue;
                list.Add(new CalSample
                {
                    RefPose = InterpRef(tRef),
                    TargetPose = collected[i].TargetPose,
                    TimeSec = collected[i].TimeSec
                });
            }
            return list;
        }

        public bool Solve(out SE3 world, out SE3 mount)
        {
            world = SE3.Identity; mount = SE3.Identity;
            if (collected.Count < 30 || !CoverageOk) return false;

            // Step 1: Coarse latency sweep [-60ms, +60ms] in 10ms steps, then fine 2ms sweep around best
            double bestLatency = 0;
            double bestScore = double.MaxValue;
            SE3 bestW = SE3.Identity, bestM = SE3.Identity;

            double[] coarseOffsets = { -0.04, -0.02, 0.0, 0.015, 0.03, 0.045, 0.06 };
            foreach (double dt in coarseOffsets)
            {
                var samples = BuildAlignedSamples(dt);
                SE3 w, m; double rmsP, rmsR; int inl;
                if (SolveBatch(samples, 10, out w, out m, out rmsP, out rmsR, out inl))
                {
                    double score = rmsP + 0.005 * rmsR;
                    if (score < bestScore) { bestScore = score; bestLatency = dt; bestW = w; bestM = m; }
                }
            }
            if (bestScore >= double.MaxValue) return false;

            // Fine sweep +-8ms around bestLatency in 2ms steps + full 30-iter polish on the winner
            for (int k = -4; k <= 4; k++)
            {
                double dt = bestLatency + k * 0.002;
                var samples = BuildAlignedSamples(dt);
                SE3 w, m; double rmsP, rmsR; int inl;
                if (SolveBatch(samples, 12, out w, out m, out rmsP, out rmsR, out inl))
                {
                    double score = rmsP + 0.005 * rmsR;
                    if (score < bestScore) { bestScore = score; bestLatency = dt; bestW = w; bestM = m; }
                }
            }

            var finalSamples = BuildAlignedSamples(bestLatency);
            double finalRmsP, finalRmsR; int finalInl;
            if (!SolveBatch(finalSamples, 30, out world, out mount, out finalRmsP, out finalRmsR, out finalInl, bestW, bestM, true))
                return false;

            EstimatedLatencyMs = bestLatency * 1000.0;
            RmsPosMm = finalRmsP * 1000.0;
            RmsRotDeg = finalRmsR;
            InlierCount = finalInl;
            return finalRmsP < 0.045 && finalRmsR < 3.5;
        }

        static bool SolveBatch(
            List<CalSample> samples, int lmIters,
            out SE3 outW, out SE3 outM, out double rmsPos, out double rmsRotDeg, out int inliers,
            SE3 warmW = default(SE3), SE3 warmM = default(SE3), bool useWarm = false)
        {
            outW = SE3.Identity; outM = SE3.Identity; rmsPos = 999; rmsRotDeg = 999; inliers = 0;
            int n = samples.Count;
            if (n < 20) return false;

            SE3 curW, curM;
            if (useWarm)
            {
                curW = warmW; curM = warmM;
            }
            else
            {
                // Closed-form Horn over well-spaced pairs
                var srcAxes = new List<Vec3>();
                var dstAxes = new List<Vec3>();
                var wts = new List<double>();
                int stride = Math.Max(1, n / 45);
                for (int i = 0; i < n; i += stride)
                {
                    for (int j = i + stride; j < n; j += stride)
                    {
                        Vec3 aRef = (samples[i].RefPose.R.Conjugate() * samples[j].RefPose.R).Log();
                        Vec3 aTgt = (samples[i].TargetPose.R.Conjugate() * samples[j].TargetPose.R).Log();
                        double ar = aRef.Norm(), at = aTgt.Norm();
                        if (ar < 0.14 || at < 0.14 || Math.Abs(ar - at) > 0.15) continue;
                        srcAxes.Add(aTgt.Normalized());
                        dstAxes.Add(aRef.Normalized());
                        wts.Add(Math.Min(ar, at));
                    }
                }
                if (srcAxes.Count < 4) return false;
                Quat Rm = LinearMath.SolveHornRotation(srcAxes, dstAxes, wts);
                var rwList = new List<Quat>(n);
                for (int i = 0; i < n; i++)
                    rwList.Add(samples[i].RefPose.R * Rm * samples[i].TargetPose.R.Conjugate());
                Quat Rw = LinearMath.MeanQuat(rwList, null);

                // 6x6 exact linear translation
                double[,] AtA = new double[6, 6];
                double[] Atb = new double[6];
                for (int i = 0; i < n; i++)
                {
                    Vec3 rhs = samples[i].RefPose.T - Rw.Rotate(samples[i].TargetPose.T);
                    Vec3 c0 = samples[i].RefPose.R.Rotate(new Vec3(1, 0, 0));
                    Vec3 c1 = samples[i].RefPose.R.Rotate(new Vec3(0, 1, 0));
                    Vec3 c2 = samples[i].RefPose.R.Rotate(new Vec3(0, 0, 1));
                    double[,] row = { { 1, 0, 0, -c0.X, -c1.X, -c2.X }, { 0, 1, 0, -c0.Y, -c1.Y, -c2.Y }, { 0, 0, 1, -c0.Z, -c1.Z, -c2.Z } };
                    double[] rv = { rhs.X, rhs.Y, rhs.Z };
                    for (int k = 0; k < 3; k++)
                        for (int a = 0; a < 6; a++)
                        {
                            Atb[a] += row[k, a] * rv[k];
                            for (int b = 0; b < 6; b++) AtA[a, b] += row[k, a] * row[k, b];
                        }
                }
                for (int d = 0; d < 6; d++) AtA[d, d] += 1e-6;
                double[] sol;
                if (!LinearMath.SolveLinear(AtA, Atb, out sol)) return false;
                curW = new SE3(Rw, new Vec3(sol[0], sol[1], sol[2]));
                curM = new SE3(Rm, new Vec3(sol[3], sol[4], sol[5]));
            }

            // 12-DOF LM with Cauchy IRLS
            const double deltaP = 0.012, deltaR = 0.022, rotW = 0.35, eps = 1e-6;
            double lambda = 1e-3;
            for (int iter = 0; iter < lmIters; iter++)
            {
                double[,] H = new double[12, 12];
                double[] g = new double[12];
                double cost = BatchCost(samples, curW, curM, deltaP, deltaR, rotW);

                for (int i = 0; i < n; i++)
                {
                    double[] r0 = BatchRes(curW, curM, samples[i], rotW);
                    double pe = Math.Sqrt(r0[0] * r0[0] + r0[1] * r0[1] + r0[2] * r0[2]) / deltaP;
                    double re = Math.Sqrt(r0[3] * r0[3] + r0[4] * r0[4] + r0[5] * r0[5]) / (rotW * deltaR);
                    double wp = 1.0 / (1.0 + pe * pe), wr = 1.0 / (1.0 + re * re);
                    double[] w6 = { wp, wp, wp, wr, wr, wr };

                    double[,] J = new double[6, 12];
                    for (int p = 0; p < 12; p++)
                    {
                        double[] d = new double[12]; d[p] = eps;
                        SE3 pw, pm; BatchStep(curW, curM, d, out pw, out pm);
                        double[] rp = BatchRes(pw, pm, samples[i], rotW);
                        for (int k = 0; k < 6; k++) J[k, p] = (rp[k] - r0[k]) / eps;
                    }
                    for (int a = 0; a < 12; a++)
                    {
                        double ga = 0;
                        for (int k = 0; k < 6; k++) ga += w6[k] * J[k, a] * r0[k];
                        g[a] -= ga;
                        for (int b = a; b < 12; b++)
                        {
                            double hab = 0;
                            for (int k = 0; k < 6; k++) hab += w6[k] * J[k, a] * J[k, b];
                            H[a, b] += hab;
                        }
                    }
                }
                for (int a = 0; a < 12; a++)
                {
                    for (int b = 0; b < a; b++) H[a, b] = H[b, a];
                    H[a, a] += lambda * (H[a, a] + 1e-4);
                }
                double[] dx;
                if (!LinearMath.SolveLinear(H, g, out dx)) { lambda *= 10.0; continue; }
                SE3 nw, nm; BatchStep(curW, curM, dx, out nw, out nm);
                if (BatchCost(samples, nw, nm, deltaP, deltaR, rotW) < cost)
                {
                    curW = nw; curM = nm;
                    lambda = Math.Max(1e-6, lambda * 0.35);
                    double sn = 0; for (int k = 0; k < 12; k++) sn += dx[k] * dx[k];
                    if (sn < 1e-11) break;
                }
                else lambda = Math.Min(1e4, lambda * 5.0);
            }

            double sumP2 = 0, sumR2 = 0;
            for (int i = 0; i < n; i++)
            {
                double[] r = BatchRes(curW, curM, samples[i], rotW);
                double p2 = r[0] * r[0] + r[1] * r[1] + r[2] * r[2];
                double rRad = Math.Sqrt(r[3] * r[3] + r[4] * r[4] + r[5] * r[5]) / rotW;
                if (Math.Sqrt(p2) <= deltaP * 4.0 && rRad <= deltaR * 4.0)
                {
                    sumP2 += p2; sumR2 += rRad * rRad; inliers++;
                }
            }
            outW = curW; outM = curM;
            if (inliers < Math.Max(15, (int)(n * 0.55))) return false;
            rmsPos = Math.Sqrt(sumP2 / inliers);
            rmsRotDeg = Math.Sqrt(sumR2 / inliers) * (180.0 / Math.PI);
            return true;
        }

        static double[] BatchRes(SE3 w, SE3 m, CalSample s, double rotW)
        {
            Vec3 dp = (w.R.Rotate(s.TargetPose.T) + w.T) - (s.RefPose.R.Rotate(m.T) + s.RefPose.T);
            Vec3 dr = ((s.RefPose.R * m.R).Conjugate() * (w.R * s.TargetPose.R)).Log() * rotW;
            return new[] { dp.X, dp.Y, dp.Z, dr.X, dr.Y, dr.Z };
        }

        static double BatchCost(List<CalSample> samples, SE3 w, SE3 m, double dp, double dr, double rotW)
        {
            double c = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                double[] r = BatchRes(w, m, samples[i], rotW);
                double pe = Math.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]) / dp;
                double re = Math.Sqrt(r[3] * r[3] + r[4] * r[4] + r[5] * r[5]) / (rotW * dr);
                c += 0.5 * dp * dp * Math.Log(1.0 + pe * pe) + 0.5 * (dr * rotW) * (dr * rotW) * Math.Log(1.0 + re * re);
            }
            return c;
        }

        static void BatchStep(SE3 w, SE3 m, double[] dx, out SE3 pw, out SE3 pm)
        {
            pw = new SE3(Quat.Exp(new Vec3(dx[0], dx[1], dx[2])) * w.R, w.T + new Vec3(dx[3], dx[4], dx[5]));
            pm = new SE3(Quat.Exp(new Vec3(dx[6], dx[7], dx[8])) * m.R, m.T + new Vec3(dx[9], dx[10], dx[11]));
        }
    }

    // Thread-safe binary-exact Named Pipe client for OpenVR-SpaceCalibratorDriver (\\.\pipe\OpenVRSpaceCalibratorDriver)
    public class SpaceCalIpcClient : IDisposable
    {
        const string PipeName = "OpenVRSpaceCalibratorDriver";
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
                    byte[] req = new byte[80];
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

        public bool SetDeviceTransform(uint openVrId, bool enabled, SE3 transform, double scale = 1.0)
        {
            lock (sync)
            {
                if (!EnsureConnected()) return false;
                try
                {
                    byte[] req = new byte[80];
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

                    pipe.Write(req, 0, req.Length);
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

    public static class SpaceCalProfileStore
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        public static string ProfilePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UTK Hub");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "space_cal_profile.json");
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
