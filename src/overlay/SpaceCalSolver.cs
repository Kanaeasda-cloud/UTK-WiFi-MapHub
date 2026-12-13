// The mathematics of the calibration: given pairs of poses (reference device in SteamVR, tracker in the UTK map) taken at the
// same moments while both were fixed to each other, find
//   world   UTK map -> SteamVR: heading, position, and a small tilt
//   mount   reference device -> tracker
//
// What it uses beyond plain least squares over sample pairs:
//   gravity     both spaces know where down is (resting trackers agree to about 0.3 degrees), so the world offset can hardly be
//               tilted. A tilt that the samples suggest is mostly their error, and it grows with the distance from the head:
//               one degree is 25 mm at the feet.
//   speed       the faster the movement, the more an unsteady delay spoils a sample, and the less it counts
//   sections    the mount is the same all the time, the world offset may drift or jump. Samples are solved in sections, each
//               with its own offset but one common mount
//   certainty   the solution comes with its expected error, so a calibration ends when it is good, not after some number of samples

using System;
using System.Collections.Generic;

namespace UtkVrOverlay
{
    public struct PosePair
    {
        public double T;
        public SE3 Ref, Tgt;
        public double SigP, SigR;       // expected error, m and rad

        // speed in m/s and rad/s
        public static PosePair Make(double t, SE3 reference, SE3 target, double speed, double turn)
        {
            const double UnsteadySec = 0.004;
            return new PosePair
            {
                T = t, Ref = reference, Tgt = target,
                SigP = Math.Sqrt(0.0015 * 0.0015 + speed * UnsteadySec * speed * UnsteadySec),
                SigR = Math.Sqrt(0.0025 * 0.0025 + turn * UnsteadySec * turn * UnsteadySec)
            };
        }
    }

    public class CalSection
    {
        public readonly List<PosePair> Pairs = new List<PosePair>();
        public double Yaw;              // solution of this section
        public Vec3 At, Center;         // Center (UTK map) comes to lie at At (SteamVR)
        internal double[,] A = new double[4, 4], B = new double[4, 8];
        internal double[] G = new double[4];
    }

    // What is known beforehand
    public class CalPrior
    {
        public SE3? Mount;
        public double SigP = 0.006, SigR = 2.0 * Math.PI / 180;
        public double TiltX, TiltZ, SigTilt = CalSolver.TiltSigma;

        public static CalPrior FromTilt(Vec3? tilt, double sigDeg)
        {
            if (!tilt.HasValue) return new CalPrior();
            return new CalPrior { TiltX = tilt.Value.X, TiltZ = tilt.Value.Z, SigTilt = sigDeg * Math.PI / 180 };
        }
    }

    public class CalSolution
    {
        public SE3 Mount = SE3.Identity;
        public double TiltX, TiltZ;                 // rad, in the UTK map
        public double RmsPosMm, RmsRotDeg;          // of the pairs that fit
        public int Inliers, Count;
        internal double[,] Shared;                  // covariance of mount (rotation, position) and tilt

        public Quat Turn(double yaw) { return Quat.Exp(new Vec3(0, yaw, 0)) * Quat.Exp(new Vec3(TiltX, 0, TiltZ)); }

        public SE3 World(CalSection s)
        {
            Quat r = Turn(s.Yaw);
            return new SE3(r, s.At - r.Rotate(s.Center));
        }

        public double MountSigMm, MountSigDeg;      // expected error of the mount
        public double FeetSigMm, HipSigMm;          // expected error of the world offset of the last section at the player's hip and feet
    }

    public static class CalSolver
    {
        const double Deg = Math.PI / 180;
        public const double TiltSigma = 0.5 * Deg;
        const double RobustP = 3.0, RobustR = 3.0;
        // Neighbouring samples share their error, so many of them are not as good as their number says
        const double Crowding = 12.0;

        // sections: each with its own world offset. start: begin with this solution. Null when there is not enough to go by.
        public static CalSolution Solve(IList<CalSection> sections, CalPrior prior, CalSolution start, int iterations)
        {
            var use = new List<CalSection>();
            int count = 0;
            foreach (var s in sections) if (s.Pairs.Count >= 4) { use.Add(s); count += s.Pairs.Count; }
            if (use.Count == 0) return null;

            var sol = new CalSolution();
            if (start != null) { sol.Mount = start.Mount; sol.TiltX = start.TiltX; sol.TiltZ = start.TiltZ; }
            else
            {
                sol.TiltX = prior.TiltX; sol.TiltZ = prior.TiltZ;
                if (prior.Mount.HasValue) sol.Mount = prior.Mount.Value;
                else if (!FirstMount(use, sol)) return null;
            }
            foreach (var s in use) Place(s, sol);

            double lambda = 1e-4;
            double cost = Accumulate(use, prior, sol, null, null);
            var H = new double[8, 8]; var g = new double[8];
            for (int it = 0; it < iterations; it++)
            {
                Accumulate(use, prior, sol, H, g);
                // eliminate the sections, then solve for mount and tilt
                var S = new double[8, 8]; var r = new double[8];
                for (int i = 0; i < 8; i++) { r[i] = g[i]; for (int j = 0; j < 8; j++) S[i, j] = H[i, j]; S[i, i] *= 1 + lambda; }
                var inv = new double[use.Count][,];
                bool ok = true;
                for (int k = 0; k < use.Count && ok; k++)
                {
                    var s = use[k];
                    var a = (double[,])s.A.Clone();
                    for (int i = 0; i < 4; i++) a[i, i] *= 1 + lambda;
                    inv[k] = Invert(a, 4);
                    if (inv[k] == null) { ok = false; break; }
                    for (int i = 0; i < 8; i++)
                        for (int p = 0; p < 4; p++)
                        {
                            double m = 0;
                            for (int q = 0; q < 4; q++) m += s.B[q, i] * inv[k][q, p];
                            r[i] -= m * s.G[p];
                            for (int j = 0; j < 8; j++) S[i, j] -= m * s.B[p, j];
                        }
                }
                double[,] si = ok ? Invert(S, 8) : null;
                if (si == null) { lambda *= 10; if (lambda > 1e6) break; continue; }
                var d = new double[8];
                for (int i = 0; i < 8; i++) for (int j = 0; j < 8; j++) d[i] += si[i, j] * r[j];

                var keepMount = sol.Mount; double kx = sol.TiltX, kz = sol.TiltZ;
                var keep = new double[use.Count]; var keepAt = new Vec3[use.Count];
                double size = 0;
                for (int k = 0; k < use.Count; k++)
                {
                    var s = use[k];
                    keep[k] = s.Yaw; keepAt[k] = s.At;
                    var e = new double[4]; var u = new double[4];
                    for (int p = 0; p < 4; p++) { e[p] = s.G[p]; for (int j = 0; j < 8; j++) e[p] -= s.B[p, j] * d[j]; }
                    for (int p = 0; p < 4; p++) for (int q = 0; q < 4; q++) u[p] += inv[k][p, q] * e[q];
                    s.Yaw += u[0]; s.At = s.At + new Vec3(u[1], u[2], u[3]);
                    size = Math.Max(size, Math.Abs(u[0]) + Math.Abs(u[1]) + Math.Abs(u[2]) + Math.Abs(u[3]));
                }
                sol.Mount = new SE3(sol.Mount.R * Quat.Exp(new Vec3(d[0], d[1], d[2])), sol.Mount.T + new Vec3(d[3], d[4], d[5]));
                sol.TiltX += d[6]; sol.TiltZ += d[7];
                for (int i = 0; i < 8; i++) size = Math.Max(size, Math.Abs(d[i]));
                double next = Accumulate(use, prior, sol, null, null);
                if (next <= cost + 1e-12)
                {
                    bool done = size < 1e-6 || cost - next < 1e-7 * cost;
                    cost = next;
                    lambda = Math.Max(1e-7, lambda * 0.2);
                    if (done) break;
                }
                else
                {
                    sol.Mount = keepMount; sol.TiltX = kx; sol.TiltZ = kz;
                    for (int k = 0; k < use.Count; k++) { use[k].Yaw = keep[k]; use[k].At = keepAt[k]; }
                    lambda = Math.Min(1e6, Math.Max(1e-6, lambda) * 8);
                    if (lambda >= 1e6) break;
                }
            }
            sol.Count = count;
            Judge(use, prior, sol);
            return sol;
        }

        // ---- one pass over all pairs; returns the cost, and the normal equations if H is given

        static double Accumulate(List<CalSection> use, CalPrior prior, CalSolution sol, double[,] H, double[] g)
        {
            double cost = 0;
            bool full = H != null;
            if (full) { Array.Clear(H, 0, 64); Array.Clear(g, 0, 8); }
            var J = new double[6, 12];
            var e = new double[6];
            foreach (var s in use)
            {
                if (full) { Array.Clear(s.A, 0, 16); Array.Clear(s.B, 0, 32); Array.Clear(s.G, 0, 4); }
                Quat y = Quat.Exp(new Vec3(0, s.Yaw, 0)), rw = y * Quat.Exp(new Vec3(sol.TiltX, 0, sol.TiltZ));
                Vec3 up = new Vec3(0, 1, 0), tx = y.Rotate(new Vec3(1, 0, 0)), tz = y.Rotate(new Vec3(0, 0, 1));
                foreach (var p in s.Pairs)
                {
                    Quat want = p.Ref.R * sol.Mount.R, back = want.Conjugate();
                    Vec3 er = (back * rw * p.Tgt.R).Log();
                    Vec3 v = rw.Rotate(p.Tgt.T - s.Center);
                    Vec3 ep = v + s.At - p.Ref.T - p.Ref.R.Rotate(sol.Mount.T);
                    double up2 = ep.NormSq() / (p.SigP * p.SigP * RobustP * RobustP), ur2 = er.NormSq() / (p.SigR * p.SigR * RobustR * RobustR);
                    cost += 0.5 * RobustP * RobustP * Math.Log(1 + up2) + 0.5 * RobustR * RobustR * Math.Log(1 + ur2);
                    if (!full) continue;
                    double wp = 1 / ((1 + up2) * p.SigP * p.SigP), wr = 1 / ((1 + ur2) * p.SigR * p.SigR);

                    // columns: yaw, at (3) | mount rotation (3), mount position (3), tilt x, tilt z. rows: rotation, position
                    Set(J, 0, 0, back.Rotate(up)); Set(J, 3, 0, Vec3.Cross(up, v));
                    Set(J, 0, 10, back.Rotate(tx)); Set(J, 3, 10, Vec3.Cross(tx, v));
                    Set(J, 0, 11, back.Rotate(tz)); Set(J, 3, 11, Vec3.Cross(tz, v));
                    Vec3 c0 = p.Ref.R.Rotate(new Vec3(1, 0, 0)), c1 = p.Ref.R.Rotate(up), c2 = p.Ref.R.Rotate(new Vec3(0, 0, 1));
                    Set(J, 3, 7, -c0); Set(J, 3, 8, -c1); Set(J, 3, 9, -c2);
                    e[0] = er.X; e[1] = er.Y; e[2] = er.Z; e[3] = ep.X; e[4] = ep.Y; e[5] = ep.Z;

                    // The sparse parts by hand: d rotation / d mount rotation = -1, d position / d at = 1
                    for (int r = 0; r < 3; r++)
                    {
                        double jy = J[r, 0], jx = J[r, 10], jz = J[r, 11], wE = wr * e[r];
                        s.A[0, 0] += wr * jy * jy; s.G[0] -= jy * wE;
                        s.B[0, r] -= wr * jy; s.B[0, 6] += wr * jy * jx; s.B[0, 7] += wr * jy * jz;
                        H[r, r] += wr; H[r, 6] -= wr * jx; H[r, 7] -= wr * jz;
                        H[6, 6] += wr * jx * jx; H[6, 7] += wr * jx * jz; H[7, 7] += wr * jz * jz;
                        g[r] += wE; g[6] -= jx * wE; g[7] -= jz * wE;
                    }
                    for (int r = 0; r < 3; r++)
                    {
                        int q = r + 3;
                        double jy = J[q, 0], jx = J[q, 10], jz = J[q, 11], wE = wp * e[q];
                        s.A[0, 0] += wp * jy * jy; s.A[0, r + 1] += wp * jy; s.A[r + 1, r + 1] += wp;
                        s.G[0] -= jy * wE; s.G[r + 1] -= wE;
                        for (int c = 0; c < 3; c++)
                        {
                            double jm = J[q, 7 + c];
                            s.B[0, 3 + c] += wp * jy * jm; s.B[r + 1, 3 + c] += wp * jm;
                            g[3 + c] -= jm * wE;
                            for (int k = c; k < 3; k++) H[3 + c, 3 + k] += wp * jm * J[q, 7 + k];
                            H[3 + c, 6] += wp * jm * jx; H[3 + c, 7] += wp * jm * jz;
                        }
                        s.B[0, 6] += wp * jy * jx; s.B[0, 7] += wp * jy * jz; s.B[r + 1, 6] += wp * jx; s.B[r + 1, 7] += wp * jz;
                        H[6, 6] += wp * jx * jx; H[6, 7] += wp * jx * jz; H[7, 7] += wp * jz * jz;
                        g[6] -= jx * wE; g[7] -= jz * wE;
                    }
                }
                if (full) for (int i = 1; i < 4; i++) s.A[i, 0] = s.A[0, i];
            }

            // What is known beforehand. The samples are taken for less than their number says, so these count more accordingly.
            bool known = prior.Mount.HasValue;
            double wt = Crowding / (prior.SigTilt * prior.SigTilt);
            double tiltOffX = sol.TiltX - prior.TiltX, tiltOffZ = sol.TiltZ - prior.TiltZ;
            cost += 0.5 * wt * (tiltOffX * tiltOffX + tiltOffZ * tiltOffZ);
            double mp = known ? prior.SigP : 0.15;      // a mount is never longer than a hand
            Vec3 dp = sol.Mount.T - (known ? prior.Mount.Value.T : Vec3.Zero);
            double wmp = Crowding / (mp * mp), wmr = known ? Crowding / (prior.SigR * prior.SigR) : 0;
            Vec3 dr = known ? (prior.Mount.Value.R.Conjugate() * sol.Mount.R).Log() : Vec3.Zero;
            cost += 0.5 * wmp * dp.NormSq() + 0.5 * wmr * dr.NormSq();
            if (full)
            {
                H[6, 6] += wt; H[7, 7] += wt; g[6] -= wt * tiltOffX; g[7] -= wt * tiltOffZ;
                for (int i = 0; i < 3; i++) { H[i, i] += wmr + 1e-9; H[3 + i, 3 + i] += wmp; }
                g[0] -= wmr * dr.X; g[1] -= wmr * dr.Y; g[2] -= wmr * dr.Z;
                g[3] -= wmp * dp.X; g[4] -= wmp * dp.Y; g[5] -= wmp * dp.Z;
                for (int i = 0; i < 8; i++) for (int j = 0; j < i; j++) H[i, j] = H[j, i] = H[j, i] + H[i, j];
            }
            return cost;
        }

        static void Set(double[,] J, int r, int c, Vec3 v) { J[r, c] = v.X; J[r + 1, c] = v.Y; J[r + 2, c] = v.Z; }

        // ---- first guess without knowing anything

        static bool FirstMount(List<CalSection> use, CalSolution sol)
        {
            var src = new List<Vec3>(); var dst = new List<Vec3>(); var w = new List<double>();
            double turned = 0;
            int pairs = 0;
            foreach (var s in use)
            {
                int n = s.Pairs.Count, step = Math.Max(1, n / 60);
                for (int i = 0; i < n; i += step)
                    for (int j = i + step; j < n; j += step)
                    {
                        Vec3 a = (s.Pairs[i].Ref.R.Conjugate() * s.Pairs[j].Ref.R).Log(), b = (s.Pairs[i].Tgt.R.Conjugate() * s.Pairs[j].Tgt.R).Log();
                        double na = a.Norm(), nb = b.Norm();
                        if (na < 3 * Deg || nb < 3 * Deg || Math.Abs(na - nb) > Math.Max(1.5 * Deg, 0.1 * na)) continue;
                        src.Add(b); dst.Add(a); w.Add(1);
                        turned = Math.Max(turned, na);
                        pairs++;
                    }
            }
            if (pairs < 6) return false;
            // Down is down in both, but for the tilt. It counts as one measurement with the uncertainty of the tilt; the pairs as 1 in 10 of the samples.
            int count = 0;
            foreach (var s in use) count += s.Pairs.Count;
            double wPair = count / 10.0 / (pairs * 0.004 * 0.004), wDown = 1 / (count * TiltSigma * TiltSigma);
            for (int i = 0; i < w.Count; i++) w[i] = wPair;
            Vec3 up = new Vec3(0, 1, 0), mapUp = Quat.Exp(new Vec3(sol.TiltX, 0, sol.TiltZ)).Conjugate().Rotate(up);
            foreach (var s in use)
                foreach (var p in s.Pairs) { src.Add(p.Tgt.R.Conjugate().Rotate(mapUp)); dst.Add(p.Ref.R.Conjugate().Rotate(up)); w.Add(wDown); }
            Quat rm = LinearMath.SolveHornRotation(src, dst, w);

            // Positions: at + Rw (u - c) = h + Rh m, linear once the rotations are there. A mount is short, which keeps m in bounds.
            var M = new double[3, 3]; var v = new double[3];
            for (int i = 0; i < 3; i++) M[i, i] = 1e-6 + count * 1e-4;
            foreach (var s in use)
            {
                double yaw = MeanYaw(s, rm, Quat.Identity);
                Quat rw = Quat.Exp(new Vec3(0, yaw, 0));
                double n = s.Pairs.Count;
                Vec3 mc0 = Vec3.Zero, mc1 = Vec3.Zero, mc2 = Vec3.Zero, mb = Vec3.Zero;
                foreach (var p in s.Pairs)
                {
                    mc0 = mc0 + p.Ref.R.Rotate(new Vec3(1, 0, 0)); mc1 = mc1 + p.Ref.R.Rotate(up); mc2 = mc2 + p.Ref.R.Rotate(new Vec3(0, 0, 1));
                    mb = mb + rw.Rotate(p.Tgt.T) - p.Ref.T;
                }
                mc0 = mc0 * (1 / n); mc1 = mc1 * (1 / n); mc2 = mc2 * (1 / n); mb = mb * (1 / n);
                foreach (var p in s.Pairs)
                {
                    var c = new[] { p.Ref.R.Rotate(new Vec3(1, 0, 0)) - mc0, p.Ref.R.Rotate(up) - mc1, p.Ref.R.Rotate(new Vec3(0, 0, 1)) - mc2 };
                    Vec3 b = rw.Rotate(p.Tgt.T) - p.Ref.T - mb;
                    for (int i = 0; i < 3; i++) { v[i] += Vec3.Dot(c[i], b); for (int j = 0; j < 3; j++) M[i, j] += Vec3.Dot(c[i], c[j]); }
                }
            }
            double[] x;
            if (!LinearMath.SolveLinear(M, v, out x)) return false;
            sol.Mount = new SE3(rm, new Vec3(x[0], x[1], x[2]));
            return true;
        }

        public static double YawOf(Quat q) { return 2 * Math.Atan2(q.Y, q.W); }

        static double MeanYaw(CalSection s, Quat mount, Quat tilt)
        {
            double c = 0, d = 0;
            Quat back = tilt.Conjugate();
            foreach (var p in s.Pairs) { double y = YawOf(p.Ref.R * mount * p.Tgt.R.Conjugate() * back); c += Math.Cos(y); d += Math.Sin(y); }
            return Math.Atan2(d, c);
        }

        // Best heading and position of one section for a given mount
        static void Place(CalSection s, CalSolution sol)
        {
            Vec3 c = Vec3.Zero, a = Vec3.Zero;
            foreach (var p in s.Pairs) c = c + p.Tgt.T;
            s.Center = c * (1.0 / s.Pairs.Count);
            s.Yaw = MeanYaw(s, sol.Mount.R, Quat.Exp(new Vec3(sol.TiltX, 0, sol.TiltZ)));
            Quat rw = sol.Turn(s.Yaw);
            foreach (var p in s.Pairs) a = a + p.Ref.T + p.Ref.R.Rotate(sol.Mount.T) - rw.Rotate(p.Tgt.T - s.Center);
            s.At = a * (1.0 / s.Pairs.Count);
        }

        // ---- how good is it?

        static void Judge(List<CalSection> use, CalPrior prior, CalSolution sol)
        {
            double sp = 0, sr = 0, chi = 0; int n = 0, all = 0;
            foreach (var s in use)
            {
                Quat rw = sol.Turn(s.Yaw);
                foreach (var p in s.Pairs)
                {
                    Vec3 er = ((p.Ref.R * sol.Mount.R).Conjugate() * rw * p.Tgt.R).Log();
                    Vec3 ep = rw.Rotate(p.Tgt.T - s.Center) + s.At - p.Ref.T - p.Ref.R.Rotate(sol.Mount.T);
                    all++;
                    double a = ep.NormSq() / (p.SigP * p.SigP), b = er.NormSq() / (p.SigR * p.SigR);
                    if (a > 150 || b > 150 || ep.NormSq() > 0.05 * 0.05) continue;
                    sp += ep.NormSq(); sr += er.NormSq(); chi += (a + b) / 6; n++;
                }
            }
            sol.Inliers = n;
            sol.RmsPosMm = n > 0 ? Math.Sqrt(sp / n) * 1000 : 999;
            sol.RmsRotDeg = n > 0 ? Math.Sqrt(sr / n) / Deg : 99;
            double spread = Crowding * Math.Max(1, n > 0 ? chi / n : 1) * Math.Max(1.0, all / (double)Math.Max(1, n));

            var H = new double[8, 8]; var g = new double[8];
            Accumulate(use, prior, sol, H, g);
            foreach (var s in use)
            {
                var ai = Invert(s.A, 4);
                if (ai == null) { sol.FeetSigMm = sol.HipSigMm = sol.MountSigMm = 999; sol.MountSigDeg = 99; return; }
                for (int i = 0; i < 8; i++)
                    for (int p = 0; p < 4; p++)
                    {
                        double m = 0;
                        for (int q = 0; q < 4; q++) m += s.B[q, i] * ai[q, p];
                        for (int j = 0; j < 8; j++) H[i, j] -= m * s.B[p, j];
                    }
            }
            var C = Invert(H, 8);
            if (C == null) { sol.FeetSigMm = sol.HipSigMm = sol.MountSigMm = 999; sol.MountSigDeg = 99; return; }
            sol.Shared = C;
            sol.MountSigDeg = Math.Sqrt(spread * (C[0, 0] + C[1, 1] + C[2, 2])) / Deg;
            sol.MountSigMm = Math.Sqrt(spread * (C[3, 3] + C[4, 4] + C[5, 5])) * 1000;

            // world offset of the last section: yaw, at and the tilt together
            var l = use[use.Count - 1];
            var li = Invert(l.A, 4);
            var W = new double[6, 6];       // yaw, at (3), tilt x, tilt z
            var K = new double[4, 8];       // d section / d shared
            for (int i = 0; i < 4; i++) for (int j = 0; j < 8; j++) for (int q = 0; q < 4; q++) K[i, j] -= li[i, q] * l.B[q, j];
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++)
                {
                    double m = li[i, j];
                    for (int p = 0; p < 8; p++) for (int q = 0; q < 8; q++) m += K[i, p] * C[p, q] * K[j, q];
                    W[i, j] = m;
                }
                for (int j = 0; j < 2; j++) { double m = 0; for (int p = 0; p < 8; p++) m += K[i, p] * C[p, 6 + j]; W[i, 4 + j] = W[4 + j, i] = m; }
            }
            for (int i = 0; i < 2; i++) for (int j = 0; j < 2; j++) W[4 + i, 4 + j] = C[6 + i, 6 + j];
            Quat y = Quat.Exp(new Vec3(0, l.Yaw, 0));
            sol.HipSigMm = PointSig(W, y, new Vec3(0.12, -0.6, 0), spread);
            sol.FeetSigMm = PointSig(W, y, new Vec3(0.15, -1.45, 0.15), spread);
        }

        static double PointSig(double[,] W, Quat y, Vec3 v, double spread)
        {
            Vec3 a = Vec3.Cross(new Vec3(0, 1, 0), v), b = Vec3.Cross(y.Rotate(new Vec3(1, 0, 0)), v), c = Vec3.Cross(y.Rotate(new Vec3(0, 0, 1)), v);
            var J = new double[3, 6] { { a.X, 1, 0, 0, b.X, c.X }, { a.Y, 0, 1, 0, b.Y, c.Y }, { a.Z, 0, 0, 1, b.Z, c.Z } };
            double t = 0;
            for (int r = 0; r < 3; r++) for (int i = 0; i < 6; i++) for (int j = 0; j < 6; j++) t += J[r, i] * W[i, j] * J[r, j];
            return Math.Sqrt(Math.Max(0, t * spread)) * 1000;
        }

        // Symmetric positive definite; null if it is not
        static double[,] Invert(double[,] m, int n)
        {
            var L = new double[n, n];
            for (int i = 0; i < n; i++)
                for (int j = 0; j <= i; j++)
                {
                    double s = 0.5 * (m[i, j] + m[j, i]);
                    for (int k = 0; k < j; k++) s -= L[i, k] * L[j, k];
                    if (i == j) { if (!(s > 1e-14)) return null; L[i, i] = Math.Sqrt(s); }
                    else L[i, j] = s / L[j, j];
                }
            var inv = new double[n, n];
            for (int c = 0; c < n; c++)
            {
                var x = new double[n];
                for (int i = 0; i < n; i++) { double s = i == c ? 1 : 0; for (int k = 0; k < i; k++) s -= L[i, k] * x[k]; x[i] = s / L[i, i]; }
                for (int i = n - 1; i >= 0; i--) { double s = x[i]; for (int k = i + 1; k < n; k++) s -= L[k, i] * x[k]; x[i] = s / L[i, i]; }
                for (int i = 0; i < n; i++) inv[i, c] = x[i];
            }
            return inv;
        }
    }
}
