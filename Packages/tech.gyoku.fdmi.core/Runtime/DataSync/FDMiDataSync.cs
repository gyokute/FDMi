using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common;

namespace FDMi.core
{
    // 同期の最小単位は「1 GameObject = 1 所有権 = 1 送信間隔」。同期する値をどこに持つかは派生クラスが決める。
    // Why-not: 基底に data / dataPath を置かない。グループ同期は 1 値ではないため、値を持たない基底に
    // 値のフィールドを置くと、グループ側が使わないフィールドを Inspector に出すことになる。
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    public abstract class FDMiDataSync : FDMiBehaviour
    {
        [SerializeField]
        [Tooltip("送信間隔 [s]。混雑時はこの間隔で再試行する")]
        protected float updateInterval = 0.25f;
        protected double nextUpdateTime;
        protected bool trySerializeLatch = false;

        // 送信要求と、実際に送信を開始した変更の世代。CanSerialize を上書きしない派生（単一値同期）の
        // 「未送信の変更があるか」の判定に使う。
        protected int changeSeq;
        protected int sentSeq;
        protected int requestedSeq;

        // 最後に同期値を受信した時刻。非 Owner の所有権取得を、現 Owner が送信を続けている間は抑える。
        protected float lastReceiveTime = -10000f;

        // ローカル変更の入口。派生クラスが FDMiData の変化を検知したときに呼ぶ。
        public void TrySerialize()
        {
            changeSeq++;
            TrySerializeInternal();
        }

        // 遅延再試行の入口。ラッチはここで解く。
        // Why-not: TrySerialize を遅延先にしない。clog 中に遅延イベントが発火すると latch=true のまま
        // 再試行が張られず、その後の変更まで送信されなくなる。
        public void RetrySerialize()
        {
            trySerializeLatch = false;
            TrySerializeInternal();
        }

        protected void TrySerializeInternal()
        {
            if (!CanSerialize())
                return;

            if (!Networking.IsOwner(gameObject))
            {
                if (!CanTakeOwnership())
                {
                    ScheduleRetry();
                    return;
                }
                Networking.SetOwner(Networking.LocalPlayer, gameObject);
            }

            if (Time.time >= nextUpdateTime && !Networking.IsClogged)
            {
                requestedSeq = changeSeq;
                RequestSerialization();
                nextUpdateTime = Time.time + updateInterval;
            }
            else
            {
                ScheduleRetry();
            }
        }

        // 実際に送る差分があるか。グループは dirty チャネルの有無で上書きする。
        protected virtual bool CanSerialize()
        {
            return changeSeq != sentSeq;
        }

        // 現 Owner が沈黙しているときだけ所有権を取りに行く。
        // Why-not: 非 Owner の全ローカル変更で即 SetOwner する。PBB の派生ドライバのように
        // 全クライアントが毎フレーム書く値が所有権を奪い合い、最後の操作者が Owner にならない。
        protected bool CanTakeOwnership()
        {
            float idle = updateInterval * 3f + 0.1f;
            if (idle < 0.5f)
                idle = 0.5f;
            return Time.time - lastReceiveTime >= idle;
        }

        protected void MarkReceived()
        {
            lastReceiveTime = Time.time;
        }

        protected void ScheduleRetry()
        {
            if (trySerializeLatch)
                return;
            trySerializeLatch = true;
            SendCustomEventDelayedSeconds(nameof(RetrySerialize), updateInterval);
        }

        protected virtual void OnSerializationSucceeded() { }
        protected virtual void OnSerializationFailed() { }
        protected virtual void OnOwnershipLost() { }

        public override void OnPostSerialization(SerializationResult result)
        {
            if (result.success)
            {
                nextUpdateTime = Time.time + updateInterval;
                sentSeq = requestedSeq;
                OnSerializationSucceeded();
                if (CanSerialize())
                    ScheduleRetry();
            }
            else
            {
                // 失敗時は次の機会を即座に許し、再試行を積む。nextUpdateTime だけ進める経路を作らない。
                nextUpdateTime = 0.0;
                OnSerializationFailed();
                if (CanSerialize())
                    ScheduleRetry();
            }
        }

        public override void OnOwnershipTransferred(VRCPlayerApi newOwner)
        {
            if (newOwner != null && newOwner.isLocal)
            {
                TrySerializeInternal();
            }
            else
            {
                OnOwnershipLost();
            }
        }
    }
}
