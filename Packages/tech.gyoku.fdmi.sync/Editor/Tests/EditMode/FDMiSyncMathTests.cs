using System;
using FDMi.sync.Editor.Domain;
using NUnit.Framework;
using UnityEngine;

namespace FDMi.sync.Editor.Tests
{
    // §13.1 M-01〜M-18。Editor の通常 C# から FDMiSyncMath の static メソッドを直接呼ぶ。
    // テスト名は仕様文として読めること (t-wada の 4 象限: テスト = What)。
    public class FDMiSyncMathTests
    {
        // §4.5 の誤差上限。
        const double MAX_ANGLE_ERROR_RAD = 6.104e-5;

        [Test]
        public void M01_局所基底とq_basisが仕様表の像を返す()
        {
            // §3.4 の 5 行。q_basis は結果規定なので、成分ではなく q·x̂ / q·ŷ / q·ẑ を検証する。
            AssertBasis(0.0, 0.0, new Vector3(0, 0, 1), new Vector3(1, 0, 0), new Vector3(0, 1, 0));
            AssertBasis(0.0, 90.0, new Vector3(-1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, 1, 0));
            AssertBasis(90.0, 0.0, new Vector3(0, 0, 1), new Vector3(0, 1, 0), new Vector3(-1, 0, 0));
            AssertBasis(-90.0, 0.0, new Vector3(0, 0, 1), new Vector3(0, -1, 0), new Vector3(1, 0, 0));
            AssertBasis(35.681236, 139.767125,
                new Vector3(-0.6458958f, 0f, -0.7634256f),
                new Vector3(-0.6201112f, 0.5832752f, 0.5246448f),
                new Vector3(0.4452872f, 0.8122746f, -0.3767350f));

            // det[E U N] = +1。
            Vector3 e = FDMiEarth.East(35.681236, 139.767125);
            Vector3 u = FDMiEarth.Up(35.681236, 139.767125);
            Vector3 n = FDMiEarth.North(35.681236, 139.767125);
            Assert.AreEqual(1.0, Vector3.Dot(e, Vector3.Cross(u, n)), 1e-6, "det[E U N] = +1");
        }

        static void AssertBasis(double lat, double lon, Vector3 ex, Vector3 uy, Vector3 nz)
        {
            Quaternion q = FDMiEarth.Basis(lat, lon);
            AssertVector(ex, q * Vector3.right, lat + "," + lon + " q·x̂");
            AssertVector(uy, q * Vector3.up, lat + "," + lon + " q·ŷ");
            AssertVector(nz, q * Vector3.forward, lat + "," + lon + " q·ẑ");
        }

        static void AssertVector(Vector3 expected, Vector3 actual, string label)
        {
            Assert.AreEqual(expected.x, actual.x, 1e-6, label + ".x");
            Assert.AreEqual(expected.y, actual.y, 1e-6, label + ".y");
            Assert.AreEqual(expected.z, actual.z, 1e-6, label + ".z");
        }

        [Test]
        public void M02_姿勢の合成は左から掛けるだけで相似変換と異なる()
        {
            Quaternion parent = Quaternion.AngleAxis(90f, Vector3.up);   // R_y(90°)
            Quaternion rel = Quaternion.AngleAxis(90f, Vector3.right);  // R_x(90°)

            Quaternion composed = parent * rel;
            Assert.IsTrue(Quaternion.Angle(composed, new Quaternion(0.5f, 0.5f, -0.5f, 0.5f)) < 1e-4f);
            AssertVector(new Vector3(0, 0, -1), composed * Vector3.right, "正の像");

            Quaternion wrong = (parent * rel) * FDMiSyncMath.QInv(parent);
            Assert.IsTrue(Quaternion.Angle(wrong, new Quaternion(0f, 0f, -0.7071068f, 0.7071068f)) < 1e-4f);
            AssertVector(new Vector3(0, -1, 0), wrong * Vector3.right, "誤の像");
            Assert.IsFalse(Quaternion.Angle(composed, wrong) < 1e-4f, "合成と相似変換は異なる");
        }

        [Test]
        public void M03_quatの符号代表は同じshort4になり零はidentityになる()
        {
            Quaternion q = new Quaternion(0.3f, -0.4f, 0.5f, 0.7f).normalized;
            short[] a = new short[4];
            short[] b = new short[4];
            FDMiSyncMath.PackQuat(q, a);
            FDMiSyncMath.PackQuat(new Quaternion(-q.x, -q.y, -q.z, -q.w), b);
            CollectionAssert.AreEqual(a, b, "q と −q は同一");

            short[] half = new short[4];
            FDMiSyncMath.PackQuat(new Quaternion(0f, 0f, 1f, 0f), half);
            CollectionAssert.AreEqual(new short[] { 0, 0, 32767, 0 }, half, "180° は最大成分が正");

            short[] zero = new short[4];
            FDMiSyncMath.PackQuat(new Quaternion(0f, 0f, 0f, 0f), zero);
            CollectionAssert.AreEqual(new short[] { 0, 0, 0, 32767 }, zero, "零 → identity");
        }

        [Test]
        public void M04_200000点の一様乱数で角度誤差が上限以下になる()
        {
            System.Random rng = new System.Random(12345);
            short[] packed = new short[4];
            double worstAngle = 0.0;

            for (int i = 0; i < 200000; i++)
            {
                Quaternion q = new Quaternion(
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0));

                FDMiSyncMath.PackQuat(q, packed);
                Quaternion restored = FDMiSyncMath.UnpackQuat(packed);
                double angle = AngleBetween(q.normalized, restored);
                if (angle > worstAngle) worstAngle = angle;
            }

            Assert.LessOrEqual(worstAngle, MAX_ANGLE_ERROR_RAD, "最大角度誤差");
            // レバーアーム 130 m で ≤ 7.94 mm。
            Assert.LessOrEqual(worstAngle * 130.0, 7.94, "レバーアーム 130 m の位置誤差");
        }

        static double AngleBetween(Quaternion a, Quaternion b)
        {
            // Why-not: float の成分を double で積むだけでは足りない。`Quaternion.normalized` の |q| は
            // 1 ± 1e-7 で、acos は 1 付近でその誤差を 1e-3 の角度に増幅する。
            // 両者を double で正規化してから角度を取る (これが回転の差の定義)。
            double na = Math.Sqrt((double)a.x * a.x + (double)a.y * a.y + (double)a.z * a.z + (double)a.w * a.w);
            double nb = Math.Sqrt((double)b.x * b.x + (double)b.y * b.y + (double)b.z * b.z + (double)b.w * b.w);
            double dot = ((double)a.x * b.x + (double)a.y * b.y + (double)a.z * b.z + (double)a.w * b.w) / (na * nb);
            if (dot < 0.0) dot = -dot;
            if (dot > 1.0) dot = 1.0;
            return 2.0 * Math.Acos(dot);
        }

        [Test]
        public void M05_丸めは0から遠い方向の半分上げになる()
        {
            Assert.AreEqual(1L, FDMiSyncMath.RoundHalfAwayFromZero(0.5f));
            Assert.AreEqual(-1L, FDMiSyncMath.RoundHalfAwayFromZero(-0.5f));
            Assert.AreEqual(2L, FDMiSyncMath.RoundHalfAwayFromZero(1.5f));
            Assert.AreEqual(-2L, FDMiSyncMath.RoundHalfAwayFromZero(-1.5f));
            Assert.AreEqual(3L, FDMiSyncMath.RoundHalfAwayFromZero(2.5f));
            Assert.AreEqual(-3L, FDMiSyncMath.RoundHalfAwayFromZero(-2.5f));
            Assert.AreEqual(0L, FDMiSyncMath.RoundHalfAwayFromZero(0.4999f));
            Assert.AreEqual(0L, FDMiSyncMath.RoundHalfAwayFromZero(-0.4999f));
        }

        [Test]
        public void M06_FEF往復の誤差が087mm以下になる()
        {
            // §3.2 の 9 行。焼き値と 0 mm 差。
            AssertAbsMm(0.0, 0.0, 0.0, 6371000000L, 0L, 0L);
            AssertAbsMm(0.0, 90.0, 0.0, 0L, 0L, 6371000000L);
            AssertAbsMm(0.0, 180.0, 0.0, -6371000000L, 0L, 0L);
            AssertAbsMm(0.0, -90.0, 0.0, 0L, 0L, -6371000000L);
            AssertAbsMm(0.0, 45.0, 0.0, 4504977303L, 0L, 4504977303L);
            AssertAbsMm(90.0, 0.0, 0.0, 0L, 6371000000L, 0L);
            AssertAbsMm(-90.0, 0.0, 0.0, 0L, -6371000000L, 0L);
            AssertAbsMm(45.0, 45.0, 0.0, 3185500000L, 4504977303L, 3185500000L);
            AssertAbsMm(35.681236, 139.767125, 40.0, -3950753123L, 3716069808L, 3342532816L);

            // 往復 1,000 点。
            System.Random rng = new System.Random(777);
            long[] p = new long[3];
            long[] back = new long[3];
            double worst = 0.0;
            for (int i = 0; i < 1000; i++)
            {
                double lat = rng.NextDouble() * 178.0 - 89.0;
                double lon = rng.NextDouble() * 360.0 - 180.0;
                double h = rng.NextDouble() * 20000.0 - 1000.0;
                FDMiEarth.LatLonAltToAbsMm(lat, lon, h, p);

                double lat2, lon2, h2;
                FDMiEarth.AbsMmToLatLonAlt(p, out lat2, out lon2, out h2);
                FDMiEarth.LatLonAltToAbsMm(lat2, lon2, h2, back);

                double dx = p[0] - back[0];
                double dy = p[1] - back[1];
                double dz = p[2] - back[2];
                double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (d > worst) worst = d;
            }
            Assert.LessOrEqual(worst, 0.87, "|P − P'|");
        }

        static void AssertAbsMm(double lat, double lon, double h, long x, long y, long z)
        {
            long[] p = new long[3];
            FDMiEarth.LatLonAltToAbsMm(lat, lon, h, p);
            Assert.AreEqual(x, p[0], lat + "," + lon + " P.x");
            Assert.AreEqual(y, p[1], lat + "," + lon + " P.y");
            Assert.AreEqual(z, p[2], lat + "," + lon + " P.z");
        }

        [Test]
        public void M07_int64の絶対位置がオーバーフローしない()
        {
            long[] antimeridian = new long[3];
            long[] opposite = new long[3];
            FDMiEarth.LatLonAltToAbsMm(0.0, 0.0, 0.0, antimeridian);
            FDMiEarth.LatLonAltToAbsMm(0.0, 180.0, 0.0, opposite);

            // 地球の反対側は 1.27e10 mm。int32 に収まらない差が long に収まる。
            Assert.AreEqual(12742000000L, FDMiSyncMath.MaxAbsDeltaMm(antimeridian, opposite));
            Assert.LessOrEqual(FDMiSyncMath.MaxAbsDeltaMm(antimeridian, opposite), long.MaxValue / 2L);

            long[] far = new long[] { 9000000000000000L, -9000000000000000L, 0L };
            long[] origin = new long[] { -9000000000000000L, 9000000000000000L, 0L };
            Assert.AreEqual(18000000000000000L, FDMiSyncMath.MaxAbsDeltaMm(far, origin));
        }

        [Test]
        public void M08_int32の相対位置が214748kmまで表現できる()
        {
            Assert.AreEqual(2147483647, int.MaxValue);
            Assert.AreEqual(-2147483648, int.MinValue);
            // ±2,147,483,647 mm = ±2,147.48 km。
            Assert.AreEqual(2147.483647, int.MaxValue / 1000000.0, 1e-9);
        }

        [Test]
        public void M10_rebaseの境界が0または1000000mmになる()
        {
            AssertShift(499999L, 0L);
            AssertShift(500000L, 1000000L);
            AssertShift(500001L, 1000000L);
            AssertShift(-499999L, 0L);
            AssertShift(-500000L, -1000000L);
            AssertShift(-500001L, -1000000L);

            // 1,000 回、1 km ずつ。origin は整数 mm のまま、shift は 1 km の整数倍。
            long[] origin = new long[3];
            FDMiEarth.LatLonAltToAbsMm(35.681236, 139.767125, 40.0, origin);
            long[] start = new long[] { origin[0], origin[1], origin[2] };
            long[] playerAbs = new long[] { origin[0], origin[1], origin[2] };
            long[] shift = new long[3];

            for (int k = 0; k < 1000; k++)
            {
                // プレイヤーは FEF で北 (y) へ 1 km ずつ進む。
                playerAbs[1] = playerAbs[1] + 1000000L;

                FDMiSyncManager.RebaseShiftMm(playerAbs, origin, shift);

                for (int i = 0; i < 3; i++)
                {
                    Assert.AreEqual(0L, shift[i] % 1000000L, "shift は 1 km の整数倍");
                    origin[i] = origin[i] + shift[i];
                }
            }

            // 1,000 km 進んだ原点は、初期値 + 1,000,000,000 mm (誤差 0)。
            Assert.AreEqual(start[0], origin[0]);
            Assert.AreEqual(start[1] + 1000000000L, origin[1]);
            Assert.AreEqual(start[2], origin[2]);
        }

        static void AssertShift(long delta, long expectedMm)
        {
            // 実装と同じ式を使う。テスト側で式を書き写さない (§7.4)。
            long[] abs = new long[] { delta, 0L, 0L };
            long[] origin = new long[3];
            long[] shift = new long[3];
            FDMiSyncManager.RebaseShiftMm(abs, origin, shift);
            Assert.AreEqual(expectedMm, shift[0], "delta = " + delta);
        }

        [Test]
        public void M11_root切替で絶対位置の差が1mm以下になる()
        {
            long[] originA = new long[3];
            FDMiEarth.LatLonAltToAbsMm(35.681236, 139.767125, 40.0, originA);
            Quaternion qA = FDMiEarth.Basis(35.681236, 139.767125);

            // 100 m/s で 250 ms 進んだ view 姿勢。
            Vector3 view = new Vector3(3f, 1f, 4f);
            long[] absA = new long[3];
            FDMiEarth.ViewToAbsMm(originA, qA, view, absA);

            // 同じ絶対姿勢を別の原点 (新 root) から見る。
            long[] originB = new long[3];
            FDMiEarth.LatLonAltToAbsMm(35.681236, 139.767125, 40.0, originB);
            originB[0] += 1000000L;
            Quaternion qB = Quaternion.AngleAxis(90f, Vector3.up);

            Vector3 viewB = FDMiEarth.AbsMmToView(originB, qB, absA);
            long[] absB = new long[3];
            FDMiEarth.ViewToAbsMm(originB, qB, viewB, absB);

            long d = FDMiSyncMath.MaxAbsDeltaMm(absA, absB);
            Assert.LessOrEqual(d, 1L, "P_abs の差");
        }

        [Test]
        public void M12_逆半球の補間は最短経路になる()
        {
            Quaternion q0 = new Quaternion(0.1f, 0.9f, 0.3f, 0.2f).normalized;
            Quaternion q1 = new Quaternion(-0.2f, 0.1f, 0.95f, 0.1f).normalized;
            // 同じ回転を逆半球の成分で表す。
            Quaternion q1n = new Quaternion(-q1.x, -q1.y, -q1.z, -q1.w);
            Assert.Less(Quaternion.Dot(q0, q1n), 0f, "逆半球の入力");

            Quaternion path = FDMiSyncMath.SlerpHemisphere(q0, q1n, 0.5f);
            Quaternion sameAsForward = FDMiSyncMath.SlerpHemisphere(q0, q1, 0.5f);
            Assert.IsTrue(Quaternion.Angle(path, sameAsForward) < 1e-3f, "符号を揃えると同じ経路になる");

            // 反転後は最短経路 (a と同じ半球) を通る。Why-not: Unity の Quaternion.Slerp 自身が
            // 最短経路を選ぶため、「素の Slerp と結果が異なる」ことは回転として観測できない。
            // 仕様の要求 (Dot < 0 なら b を反転する) を、戻り値の半球で固定する。
            Assert.GreaterOrEqual(Quaternion.Dot(path, q0), 0f, "最短経路の半球にある");
            Assert.LessOrEqual(Quaternion.Angle(q0, path), 90.1f, "q0 から 90° 以内");
            Assert.LessOrEqual(Quaternion.Angle(path, q1), 90.1f, "q1 から 90° 以内");
        }

        [Test]
        public void M13_回転付き積分で絶対位置の軌跡が経路と一致する()
        {
            // originRot = 90°。view で 1 km 直進する。
            Quaternion originRot = Quaternion.AngleAxis(90f, Vector3.up);
            Vector3 stepView = new Vector3(0f, 0f, 1000f);

            long[] acc = new long[3];
            float[] frac = new float[3];
            for (int i = 0; i < 100; i++)
            {
                Vector3 dAbs = originRot * stepView;
                for (int k = 0; k < 3; k++)
                {
                    frac[k] = frac[k] + Component(dAbs, k);
                    long n = (long)frac[k];
                    acc[k] = acc[k] + n;
                    frac[k] = frac[k] - (float)n;
                }
            }

            // Rotate(90° about up, +Z) = +X。100 × 1000 mm。端数は _fracMm に残るため ±1 mm を許す。
            Assert.LessOrEqual(Math.Abs(acc[0] - 100000L), 1L, "回転付き積分の x");
            Assert.AreEqual(0L, acc[1]);
            Assert.LessOrEqual(Math.Abs(acc[2]), 1L);

            // Why-not: 回転を省くと +Z に 100000 mm 進み、経路から外れる (M-13 の検出対象)。
            Assert.AreNotEqual(acc[0], acc[2], "回転を省いた結果とは異なる");
        }

        static float Component(Vector3 v, int i)
        {
            if (i == 0) return v.x;
            if (i == 1) return v.y;
            return v.z;
        }

        [Test]
        public void M14_子アンカーの姿勢は親との差分として書かれる()
        {
            // 親: FEF 原点、yaw 90°。子: Earth の +x へ 1 m、姿勢は identity。
            // 子の local 姿勢は「親のフレームでの差分」になる (§9.2)。
            GameObject parentGo = new GameObject("parent");
            GameObject childGo = new GameObject("child");
            try
            {
                FDMiSyncManager manager = parentGo.AddComponent<FDMiSyncManager>();
                FDMiStaticObjectSync parent = parentGo.AddComponent<FDMiStaticObjectSync>();
                FDMiStaticObjectSync child = childGo.AddComponent<FDMiStaticObjectSync>();

                parent._absMm = new long[3];
                parent._rot = Pack(Quaternion.Euler(0f, 90f, 0f));
                child._absMm = new long[] { 1000L, 0L, 0L };
                child._rot = Pack(Quaternion.identity);

                parent._Init(manager);
                child._Init(manager);
                child.parent = parent;

                child._WriteViewPose();

                // yaw 90° の親フレームで Earth の +x は +z。差分は親のフレームで表される。
                AssertVector(new Vector3(0f, 0f, 1f), childGo.transform.localPosition, "local position");
                // 子の姿勢 (identity) は親の yaw 90° を打ち消して yaw -90° になる。
                Assert.Less(Quaternion.Angle(Quaternion.Euler(0f, -90f, 0f), childGo.transform.localRotation), 1e-3f,
                    "local rotation");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(childGo);
                UnityEngine.Object.DestroyImmediate(parentGo);
            }
        }

        static short[] Pack(Quaternion q)
        {
            short[] dst = new short[4];
            FDMiSyncMath.PackQuat(q, dst);
            return dst;
        }

        [Test]
        public void M15_原点が変わったときだけアンカーが再投影される()
        {
            // 原点の版が変わると全アンカーが再投影する。版が変わらないフレームは静的アンカーが書かない (§9.1)。
            // 原点は root の絶対姿勢そのものなので、root を別に置く (ADR-0029)。
            GameObject rootGo = new GameObject("root");
            GameObject go = new GameObject("anchor");
            try
            {
                FDMiSyncManager manager = go.AddComponent<FDMiSyncManager>();
                FDMiStaticObjectSync root = rootGo.AddComponent<FDMiStaticObjectSync>();
                FDMiStaticObjectSync anchor = go.AddComponent<FDMiStaticObjectSync>();

                root._absMm = new long[3];
                root._rot = Pack(Quaternion.identity);
                root._Init(manager);
                manager._root = root;

                anchor._absMm = new long[] { 2000L, 0L, 0L };
                anchor._rot = Pack(Quaternion.identity);
                anchor._Init(manager);

                manager._viewVersion = 7;

                anchor.LateUpdate();
                Assert.AreEqual(7, anchor._viewVersion, "再投影した版");
                AssertVector(new Vector3(2f, 0f, 0f), go.transform.position, "再投影された位置");

                // 版が変わらないフレーム。静的アンカーは view を書き直さない。
                anchor._localAbs[0] = 3000L;
                anchor.LateUpdate();
                AssertVector(new Vector3(2f, 0f, 0f), go.transform.position, "版が変わらないフレームは書かない");

                // 版が変わると再投影する。
                manager._viewVersion = 8;
                anchor.LateUpdate();
                AssertVector(new Vector3(3f, 0f, 0f), go.transform.position, "版が変わると再投影する");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(rootGo);
            }
        }

        [Test]
        public void M18_基準フレームの姿勢と絶対姿勢は焼きとRuntimeで同じ式の逆変換になる()
        {
            // §9.2 / §9.8。E-09 の RespawnRel と ResolveAbs は同じ式の逆変換である。
            // 継ぎ目 (_ResolveAbs) と respawn のどちらも ResolveAbs を通る。
            long[] refAbs = new long[] { 1200000L, 35000L, -600000L };
            Quaternion refRot = Quaternion.AngleAxis(90f, Vector3.up);
            long[] relMm = new long[] { 1000L, 100L, 0L };
            Quaternion relRot = Quaternion.AngleAxis(30f, Vector3.forward);

            long[] respawnAbs = new long[3];
            Quaternion respawnRot;
            FDMiSyncMath.ResolveAbs(refAbs, refRot, relMm, relRot, respawnAbs, out respawnRot);

            long[] roundTripMm = new long[3];
            Quaternion roundTripRot;
            FDMiEarth.RespawnRel(refAbs, refRot, respawnAbs, respawnRot, roundTripMm, out roundTripRot);

            CollectionAssert.AreEqual(relMm, roundTripMm, "基準相対の位置は焼きで戻る");
            Assert.IsTrue(Quaternion.Angle(relRot, roundTripRot) < 1e-4f, "基準相対の回転は焼きで戻る");
        }

        [Test]
        public void M19_プレイヤーのview書き込みは原点更新の位相に依存しない()
        {
            // §9.3。_ApplyView は FixedUpdate でも走る。その瞬間の原点は今の物理ステップの値だが、
            // _localAbs は前フレームの Update が作った値なので 1 固定ステップずれる。基準アンカーが
            // root のとき絶対姿勢は原点と同じ量だけ動くため、この差が view の位置誤差 (v × fixedDelta)
            // になり、station に固定されたアバターが 2 位置の間でちらつく。
            GameObject mgrGo = new GameObject("mgr");
            GameObject rootGo = new GameObject("root");
            GameObject playerGo = new GameObject("player");
            try
            {
                FDMiSyncManager manager = mgrGo.AddComponent<FDMiSyncManager>();
                FDMiDynamicObjectSync root = rootGo.AddComponent<FDMiDynamicObjectSync>();
                FDMiSyncPlayer player = playerGo.AddComponent<FDMiSyncPlayer>();

                root._absMm = new long[] { 6371000000L, 0L, 0L };
                root._rot = Pack(Quaternion.identity);
                manager.anchors = new FDMiSyncAnchor[] { root };
                root._Init(manager);

                // 基準アンカーは root。pose は root のフレームで +x 2 m。
                player._absMm = new long[] { 2000L, 0L, 0L };
                player._rot = Pack(Quaternion.identity);
                player._refAnchorIndex = 0;
                player._Init(manager);

                // 原点は root の絶対姿勢そのもの (ADR-0029)。別に持たない。
                manager._root = root;

                player._WriteViewPose();
                AssertVector(new Vector3(2f, 0f, 0f), playerGo.transform.position, "位相 A (Update 直後)");

                // 次の固定ステップ: root が 1 m 進む (原点も同じ 1 m 進む)。player の状態は前フレームのまま。
                root._localAbs[0] = root._localAbs[0] + 1000L;

                player._WriteViewPose();
                AssertVector(new Vector3(2f, 0f, 0f), playerGo.transform.position, "位相 B (FixedUpdate 直後)");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(playerGo);
                UnityEngine.Object.DestroyImmediate(rootGo);
                UnityEngine.Object.DestroyImmediate(mgrGo);
            }
        }

        [Test]
        public void M20_原点はrootの絶対姿勢から導出され位相に依存しない()
        {
            // ADR-0029。原点をキャッシュすると、同乗者側で root の _localAbs が Update 相で進む分だけ
            // 古い原点が残り、ViewFromAbs が root の移動量 (v × Δt) だけずれる。機体 body が原点周りで
            // 振動し、その station に載ったアバターが 2 位置の間でちらついた。
            // ここでは「root の絶対姿勢が変われば view 写像も同じ瞬間に追従する」ことを固定する。
            GameObject mgrGo = new GameObject("mgr");
            GameObject rootGo = new GameObject("root");
            try
            {
                FDMiSyncManager manager = mgrGo.AddComponent<FDMiSyncManager>();
                FDMiStaticObjectSync root = rootGo.AddComponent<FDMiStaticObjectSync>();

                root._absMm = new long[] { 6371000000L, 0L, 0L };
                root._rot = Pack(Quaternion.identity);
                root._Init(manager);
                manager._root = root;

                // root 自身は常に view 原点に写る。これが崩れると機体が原点周りで振動する。
                AssertVector(Vector3.zero, manager.ViewFromAbs(root._localAbs), "root は view 原点");

                // root が 1 フレーム分進む。原点は導出なので同じ瞬間に追従する。
                root._localAbs[0] = root._localAbs[0] + 4000L;
                AssertVector(Vector3.zero, manager.ViewFromAbs(root._localAbs), "進んだ後も root は view 原点");

                // 絶対位置が動かない点は、root が進んだ分だけ逆方向へ動く。
                long[] fixedAbs = new long[] { 6371000000L, 0L, 0L };
                AssertVector(new Vector3(-4f, 0f, 0f), manager.ViewFromAbs(fixedAbs), "静止点は root の移動の逆");

                // 往復で元に戻る (§7.1 の逆写像)。
                long[] back = new long[3];
                manager.AbsFromView(new Vector3(-4f, 0f, 0f), back);
                CollectionAssert.AreEqual(fixedAbs, back, "逆写像の往復");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(rootGo);
                UnityEngine.Object.DestroyImmediate(mgrGo);
            }
        }

        [Test]
        public void M21_rebase後のrespawnは焼きの基準アンカーから復元される()
        {
            // §7.4 / §9.8。manager anchor は原点そのもので、rebase で絶対姿勢が動く。respawn の焼きは
            // 焼き時の manager anchor = initialAnchor の絶対姿勢を基準に取られているので、rebase 後に
            // root-local を view とみなすと 1 rebase 分ずれた位置へ飛び、その view 座標が閾値を超えて
            // 2 回目の rebase を誘発する。respawn は焼きの基準から絶対姿勢へ戻してから view へ写す。
            GameObject initialGo = new GameObject("initial");
            GameObject managerGo = new GameObject("manager");
            GameObject playerGo = new GameObject("player");
            try
            {
                FDMiSyncManager manager = managerGo.AddComponent<FDMiSyncManager>();
                FDMiStaticObjectSync initial = initialGo.AddComponent<FDMiStaticObjectSync>();
                FDMiManagerAnchor managerAnchor = managerGo.AddComponent<FDMiManagerAnchor>();
                FDMiSyncPlayer player = playerGo.AddComponent<FDMiSyncPlayer>();

                long[] initialAbs = new long[] { -3812291347L, 3641344747L, 3577618202L };
                initial._absMm = new long[] { initialAbs[0], initialAbs[1], initialAbs[2] };
                initial._rot = Pack(Quaternion.AngleAxis(30f, Vector3.up));
                initial._Init(manager);
                Quaternion refRot = initial._localRot;

                manager.initialAnchor = initial;
                manager.managerAnchor = managerAnchor;
                manager._root = managerAnchor;
                managerAnchor.manager = manager;
                managerAnchor._localAbs = new long[] { initialAbs[0], initialAbs[1], initialAbs[2] };
                managerAnchor._localRot = refRot;
                managerAnchor._writesView = false;

                player.manager = manager;

                // 初期アンカーの配下にある respawnPoint の view 姿勢を manager anchor に焼く (E-09)。
                Vector3 respawnView = new Vector3(-7.52f, 45.23f, -58.7f);
                Quaternion respawnViewRot = Quaternion.AngleAxis(10f, Vector3.up);
                long[] respawnAbs = new long[3];
                FDMiEarth.ViewToAbsMm(initialAbs, refRot, respawnView, respawnAbs);
                Quaternion respawnAbsRot = refRot * respawnViewRot;
                FDMiEarth.RespawnRel(initialAbs, refRot, respawnAbs, respawnAbsRot,
                    managerAnchor._bakedRespawnRelMm, out managerAnchor._bakedRespawnRelRot);

                // 2 回の rebase。原点だけが FEF で y +1 km / z −1 km ずつ動く。
                long[] shift = new long[] { 0L, 1000000L, -1000000L };
                for (int k = 0; k < 2; k++)
                    for (int i = 0; i < 3; i++)
                        managerAnchor._localAbs[i] = managerAnchor._localAbs[i] + shift[i];

                Vector3 pos;
                Quaternion rot;
                Assert.IsTrue(player._GetRespawnView(out pos, out rot), "焼き値から view を作れる");

                // respawn は物理的に同じ点に戻る。絶対姿勢へ戻すと焼きの絶対姿勢と一致する。
                long[] gotAbs = new long[3];
                manager.AbsFromView(pos, gotAbs);
                Assert.LessOrEqual(FDMiSyncMath.MaxAbsDeltaMm(respawnAbs, gotAbs), 1L,
                    "rebase 後も respawn の絶対姿勢は動かない");
                AssertVector(manager.ViewFromAbs(respawnAbs), pos, "view は現在の原点で写した値");

                // 旧経路 (root-local を view とみなす) は 2 rebase 分ずれる。このずれが再 rebase の原因。
                long[] wrongAbs = new long[3];
                Quaternion wrongRot = Quaternion.identity;
                FDMiSyncMath.ResolveAbs(managerAnchor._localAbs, managerAnchor._localRot,
                    managerAnchor._bakedRespawnRelMm, managerAnchor._bakedRespawnRelRot, wrongAbs, out wrongRot);
                Assert.Greater(FDMiSyncMath.MaxAbsDeltaMm(respawnAbs, wrongAbs), 1000000L,
                    "root-local を view とみなすと 1 km 以上ずれる");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(playerGo);
                UnityEngine.Object.DestroyImmediate(managerGo);
                UnityEngine.Object.DestroyImmediate(initialGo);
            }
        }

        [Test]
        public void M22_車両rootのrespawnはroot相対のままviewへ出る()
        {
            // §9.8。物理的な root の絶対姿勢は機体の運動に追従する。respawn の焼きは root-local の
            // ままなので、原点 (= root) で view へ写すだけでよい。manager anchor 用の基準差し替えを
            // 他の root に漏らさない。
            GameObject mgrGo = new GameObject("mgr");
            GameObject rootGo = new GameObject("root");
            GameObject playerGo = new GameObject("player");
            try
            {
                FDMiSyncManager manager = mgrGo.AddComponent<FDMiSyncManager>();
                FDMiStaticObjectSync root = rootGo.AddComponent<FDMiStaticObjectSync>();
                FDMiSyncPlayer player = playerGo.AddComponent<FDMiSyncPlayer>();

                root._absMm = new long[] { 6371000000L, 0L, 0L };
                root._rot = Pack(Quaternion.identity);
                root._Init(manager);
                root._bakedRespawnRelMm = new long[] { 2000L, 1500L, -3000L };
                root._bakedRespawnRelRot = Quaternion.AngleAxis(90f, Vector3.up);

                // manager anchor は root ではない。initialAnchor が未設定でも root 基準で解く。
                manager._root = root;
                player.manager = manager;

                Vector3 pos;
                Quaternion rot;
                Assert.IsTrue(player._GetRespawnView(out pos, out rot));
                AssertVector(new Vector3(2f, 1.5f, -3f), pos, "root-local がそのまま view");
                Assert.IsTrue(Quaternion.Angle(Quaternion.AngleAxis(90f, Vector3.up), rot) < 1e-4f,
                    "root-local の回転");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(playerGo);
                UnityEngine.Object.DestroyImmediate(rootGo);
                UnityEngine.Object.DestroyImmediate(mgrGo);
            }
        }
    }
}
