using UdonSharp;
using UnityEngine;

namespace FDMi.sync
{
    // §9.8。ローカルプレイヤーを、任意の root の任意の位置へ飛ばす。Unity UI Button の OnClick から呼ぶ。
    // 目的地は root の配下に置く。root frame から見た目的地の相対姿勢を、切替後の view 姿勢として使う。
    // root の frame は切替後も常に view 原点に来る (ViewFromAbs(rootAbs) = 0) ので、絶対姿勢を経由しない。
    // Why-not: 切替後に destination.position を読まない。root の view 再投影は次の FixedUpdate/LateUpdate
    // であり、切替直後は旧 view の値が返る。切替前の相対姿勢なら view 世代に依存しない (§9.1)。
    // Why-not: SyncPlayer に目的地の解釈を持たせない。目的地は root の階層にあり、UI からの入口は
    // シーンに置けるこの型が持つのが自然である (§9.4)。
    [UdonBehaviourSyncMode(BehaviourSyncMode.NoVariableSync)]
    public class FDMiPlayerTeleport : UdonSharpBehaviour
    {
        [Tooltip("飛び先の root。manager.anchors[] に含まれるアンカー")]
        public FDMiSyncAnchor root;

        [Tooltip("飛び先の位置。root の配下に置く")]
        public Transform destination;

        // Unity UI Button の OnClick から呼ぶ I/F。文字列ディスパッチではないので _ を付けない。
        public void Teleport()
        {
            if (root == null) return;

            // root の「書かれる Transform」。body があれば body、無ければ view (Editor 焼きと同じ規則)。
            Transform frame = root.body != null ? root.body.transform : (root.view != null ? root.view : root.transform);
            Vector3 pos;
            Quaternion rot;
            RelativePose(frame, destination, out pos, out rot);

            // root 切替の副作用 (IsRoot、body の原点スナップ、速度の frame 変換、suspend) は
            // SwitchRoot に閉じている。テレポート用の新しい切替経路を作らない (ADR-0007)。
            root.manager.SwitchRoot(root);
            root.manager.GetLocalPlayerAnchor()._TeleportTo(pos, rot);
        }

        // frame から見た destination の相対姿勢。切替後、frame は view 原点に来るので、
        // この相対姿勢がそのまま TeleportTo に渡す view 姿勢になる。
        // Why-not: 絶対姿勢を経由しない。切替前の view から絶対へ写して切替後の view へ戻すのは
        // 恒等変換であり、long mm の精度管理だけが増える。
        public static void RelativePose(Transform frame, Transform destination, out Vector3 pos, out Quaternion rot)
        {
            Quaternion inv = FDMiSyncMath.QInv(frame.rotation);
            pos = inv * (destination.position - frame.position);
            rot = inv * destination.rotation;
        }
    }
}
