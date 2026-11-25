using NUnit.Framework;
using UnityEngine;

namespace FDMi.sync.Editor.Tests
{
    // §9.8。任意の root の任意の位置へのテレポートは、切替前の root frame 相対姿勢を
    // 切替後の view 姿勢として使う。root の frame は切替後も常に view 原点に来るため、
    // 飛び先の root が動いていても静止していても、目的地が root 配下なら相対姿勢は変わらない。
    public class FDMiPlayerTeleportTests
    {
        // 300 m/s で動く root へのテレポート。1 固定ステップ (20 ms) で 6 m 動いても、
        // 目的地の root 相対姿勢は変わらない。
        [Test]
        public void T01_300mpsで動くrootへのテレポート先は目的地のroot相対姿勢になる()
        {
            GameObject rootGo = new GameObject("root");
            GameObject destGo = new GameObject("dest");
            try
            {
                destGo.transform.SetParent(rootGo.transform, false);
                destGo.transform.localPosition = new Vector3(2f, -1f, 3f);
                destGo.transform.localRotation = Quaternion.Euler(0f, 30f, 0f);

                // 切替前: root は地上 view のどこかにある。
                rootGo.transform.SetPositionAndRotation(
                    new Vector3(100f, 0f, 50f), Quaternion.Euler(0f, 45f, 0f));
                Vector3 pos0;
                Quaternion rot0;
                FDMiPlayerTeleport.RelativePose(rootGo.transform, destGo.transform, out pos0, out rot0);

                // 1 固定ステップ後: 300 m/s × 20 ms = 6 m。Transform 階層は同期して動く。
                rootGo.transform.position = new Vector3(106f, 0f, 50f);
                Vector3 pos1;
                Quaternion rot1;
                FDMiPlayerTeleport.RelativePose(rootGo.transform, destGo.transform, out pos1, out rot1);

                AssertVector(new Vector3(2f, -1f, 3f), pos0, "切替前の位置");
                AssertVector(new Vector3(2f, -1f, 3f), pos1, "300 m/s 移動後の位置");
                Assert.IsTrue(Quaternion.Angle(rot0, Quaternion.Euler(0f, 30f, 0f)) < 1e-3f, "切替前の姿勢");
                Assert.IsTrue(Quaternion.Angle(rot1, rot0) < 1e-3f, "300 m/s 移動後の姿勢");

                // 切替後: root の frame は view 原点 (SwitchRoot の body スナップ後) に来る。
                // 算出した view 姿勢にプレイヤーを置けば、目的地の世界姿勢に一致する。
                Vector3 viewPos = pos0;
                Quaternion viewRot = rot0;
                rootGo.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                destGo.transform.SetPositionAndRotation(viewPos, viewRot);
                AssertVector(rootGo.transform.position + viewPos, destGo.transform.position, "切替後の目的地");
            }
            finally
            {
                Object.DestroyImmediate(destGo);
                Object.DestroyImmediate(rootGo);
            }
        }

        // 300 m/s で動く root から静止した地面へのテレポート。飛び先は静止 root 配下なので、
        // 移動元 root の運動は相対姿勢の計算に入らない。移動元が動いても結果は変わらない。
        [Test]
        public void T02_動くrootから静止rootへのテレポート先は静止root相対姿勢になる()
        {
            GameObject sourceRootGo = new GameObject("sourceRoot");
            GameObject targetRootGo = new GameObject("targetRoot");
            GameObject destGo = new GameObject("dest");
            try
            {
                destGo.transform.SetParent(targetRootGo.transform, false);
                destGo.transform.localPosition = new Vector3(-4f, 0f, 8f);
                destGo.transform.localRotation = Quaternion.Euler(0f, -20f, 0f);

                targetRootGo.transform.SetPositionAndRotation(
                    new Vector3(-200f, 0f, 300f), Quaternion.Euler(0f, 10f, 0f));
                sourceRootGo.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

                Vector3 pos0;
                Quaternion rot0;
                FDMiPlayerTeleport.RelativePose(targetRootGo.transform, destGo.transform, out pos0, out rot0);

                // 移動元 root だけが 300 m/s で進む。飛び先の相対姿勢は変わらない。
                sourceRootGo.transform.position = new Vector3(6f, 0f, 0f);
                Vector3 pos1;
                Quaternion rot1;
                FDMiPlayerTeleport.RelativePose(targetRootGo.transform, destGo.transform, out pos1, out rot1);

                AssertVector(new Vector3(-4f, 0f, 8f), pos0, "移動元が動く前の位置");
                AssertVector(new Vector3(-4f, 0f, 8f), pos1, "移動元が 300 m/s で動いた後の位置");
                Assert.IsTrue(Quaternion.Angle(rot0, Quaternion.Euler(0f, -20f, 0f)) < 1e-3f, "移動元が動く前の姿勢");
                Assert.IsTrue(Quaternion.Angle(rot1, rot0) < 1e-3f, "移動元が 300 m/s で動いた後の姿勢");
            }
            finally
            {
                Object.DestroyImmediate(destGo);
                Object.DestroyImmediate(targetRootGo);
                Object.DestroyImmediate(sourceRootGo);
            }
        }

        static void AssertVector(Vector3 expected, Vector3 actual, string label)
        {
            Assert.AreEqual(expected.x, actual.x, 1e-3f, label + ".x");
            Assert.AreEqual(expected.y, actual.y, 1e-3f, label + ".y");
            Assert.AreEqual(expected.z, actual.z, 1e-3f, label + ".z");
        }
    }
}
