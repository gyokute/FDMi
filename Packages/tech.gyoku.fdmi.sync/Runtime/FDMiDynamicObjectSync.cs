using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon.Common;

namespace FDMi.sync
{
    // §9.2。動的アンカー。絶対姿勢の積分・送信ゲート・受信サンプル・view。
    // 同期フィールドは 5 フィールド (_absMm / _rot / _vel / _stampMs / _pilotActive)。
    // _absMm は送信スナップショットであり、積分は _accMm が持つ (§4.3)。この分離が
    // 「送った位置」と「送った stamp」を同一時点に揃える。
    // 同期する姿勢は基準フレームで表す。この型の基準フレームは FEF（基準アンカーを持たない / ADR-0014）。
    // 受信器は基準フレームで動き、最後に _ResolveAbs が絶対姿勢へ写す。_localAbs は常に FEF 絶対。
    // Why-not: 基底の [UdonBehaviourSyncMode] は継承されないため、派生クラスにも明示する (§5.1)。
    // ExecOrder 1000: Manager (999) が root を積分・原点更新した後に、自分の view を書く (§7.1)。
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    [DefaultExecutionOrder(1000)]
    public class FDMiDynamicObjectSync : FDMiSyncAnchor
    {
        // §3.3 / §6.5 / §6.6。定数は仕様値。
        public const int MAX_EXTRAP_MS = 250;
        public const int MAX_SMOOTH_STEP_MS = 250;
        public const long TELEPORT_DIST_MM = 500000L;
        public const int TELEPORT_GAP_MS = 2000;
        public const int RENDER_DELAY_OFFSET_MS = 50;
        public const float KEEP_ALIVE_SEC = 2.0f;

        // §4.4 の 4 フィールド。Editor 焼きが E-01 / E-02 の初期値を持つ。
        [UdonSynced, HideInInspector] public long[] _absMm = new long[3];
        [UdonSynced, HideInInspector] public short[] _rot = new short[4];
        [UdonSynced, HideInInspector] public Vector3 _vel;
        [UdonSynced, HideInInspector] public int _stampMs;

        // パイロットが有効か。所有者 (パイロット) だけが書く (§9.2)。
        // 初期 master の所有と「立ちパイロット」を区別し、後参加者にもパイロットの継続を伝える。
        // Why-not: PilotID を同期しない。所有者が書く 1 bit なら LWW がなく、所有権と常に一致する。
        [UdonSynced, HideInInspector] public bool _pilotActive;

        // 機体のパイロット選出・所有権移譲。プレイヤーアンカーでは null。
        [HideInInspector] public FDMiPilotAuthority authority;

        // _pilotActive の前回値。OnDeserialization は毎パケット呼ばれるため、
        // 変化したときだけ選出・所有権の再調整を走らせる。
        [HideInInspector] public bool _lastPilotActive;

        // owner のキャッシュ。更新するのは _InitLocal と OnOwnershipTransferred の 2 箇所だけ (§9.2)。
        // Why-not: Networking.IsOwner を _Tick / _ApplyView から呼ばない。毎フレームの native 呼び出しと、
        // ノードごとに owner が変わる瞬間のばらつきを避ける (§14.2)。
        [HideInInspector] public bool _isLocalOwner;

        // 機体アンカーの姿勢の権威になれるのはパイロットだけ (§6.2)。
        // _pilotGated は機体アンカーだけが立てる。FDMiSyncPlayer は自分の姿勢の権威であり、
        // PilotID データを持たないためゲートしない (§9.3)。
        // Why-not: 基底で PilotID データを解決しない。シーン全体を走査する Editor 解決が
        // VRCPlayerObject テンプレートにも配線し、プレイヤーアンカーの送信を止めてしまう。
        [HideInInspector] public bool _pilotGated;
        [HideInInspector] public bool _isLocalPilot;

        // sendIntervalSec の ms 換算と、そこから導く表示遅延 (§6.5)。どちらも _InitLocal が確定する。
        // Why-not: 送信間隔と ms 系を別々に設定しない。2 つの真実ができると片方だけ直されて
        // ゲート (§6.3 条件 4) と表示 (§6.5) が食い違う。プレイヤーは sendIntervalSec だけを 0.5f にする。
        [Tooltip("送信間隔 [s]。型によって起動時に上書きされる")]
        public float sendIntervalSec = 0.25f;
        [HideInInspector] public int _sendIntervalMs = 250;
        [HideInInspector] public int _renderDelayMs = 200;

        // _accMm: 整数部が永続状態、_fracMm が mm 未満の端数 (§4.3)。
        [HideInInspector] public long[] _accMm = new long[3];
        [HideInInspector] public float[] _fracMm = new float[3];
        [HideInInspector] public Vector3 _lastBodyPos;
        // 基準フレームの速度 [m/s]。外挿は _vel × Δt[ms] を mm として使う (§6.5)。
        [HideInInspector] public Vector3 _poseVel;

        [HideInInspector] public long[] _lastSentAbs = new long[3];
        [HideInInspector] public short[] _lastSentRot = new short[4];
        [HideInInspector] public bool _hasSent;
        // 送信時に立て、OnPostSerialization で必ず下ろす。真の間に再要求しない (§6.3)。
        [HideInInspector] public bool _sendPending;
        [HideInInspector] public float _nextSendTime;
        [HideInInspector] public float _lastSendTime;
        [HideInInspector] public short[] _tmpRot = new short[4];
        // 受信スロットの絶対位置の受け皿。Why-not: 平坦化した _recvAbs のスロット 1 は添字 3 から始まり、
        // MaxAbsDeltaMm (添字 0..2) に直接渡せない。スロット 0 のときは _recvAbs をそのまま使う。
        [HideInInspector] public long[] _tmpAbs = new long[3];

        [HideInInspector] public bool _hasPrev;
        [HideInInspector] public bool _hasLatest;
        [HideInInspector] public bool _snap;
        [HideInInspector] public bool _received;
        [HideInInspector] public long[] _prevAbs = new long[3];
        [HideInInspector] public long[] _latestAbs = new long[3];
        [HideInInspector] public Quaternion _prevRot = Quaternion.identity;
        [HideInInspector] public Quaternion _latestRot = Quaternion.identity;
        [HideInInspector] public int _prevStamp;
        [HideInInspector] public int _latestStamp;
        [HideInInspector] public Vector3 _latestVel;
        // 受信 2 スロットの平坦化バッファ。_recvAbs[k][i] は _recvAbs[k * 3 + i] (§6.5)。
        [HideInInspector] public long[] _recvAbs = new long[6];
        [HideInInspector] public short[] _recvRot = new short[8];
        [HideInInspector] public Vector3[] _recvVel = new Vector3[2];
        [HideInInspector] public int[] _recvStamp = new int[2];
        [HideInInspector] public int _recvCount;
        [HideInInspector] public long[] _blendFromAbs = new long[3];
        [HideInInspector] public Quaternion _blendFromRot = Quaternion.identity;
        [HideInInspector] public int _blendT;
        [HideInInspector] public bool _blending;
        // 基準フレームの現在姿勢。受信器の出力であり、blend の起点でもある。
        // Why-not: 解決済みの絶対姿勢 (_localAbs) をここに使わない。基準アンカーが動くと
        // 起点だけが動き、blend が収束しない (§6.5 / ADR-0014)。
        [HideInInspector] public long[] _poseMm = new long[3];
        [HideInInspector] public Quaternion _poseRot = Quaternion.identity;

        // §6.5 / ADR-0036。受信サンプルから作る raw の加速度・角速度・角加速度。
        [HideInInspector] public Vector3 _latestAcc;
        [HideInInspector] public Vector3 _latestAngVel;
        [HideInInspector] public Vector3 _latestAngAcc;

        // §6.5 / ADR-0036。SAV 型の smooth。表示位置・姿勢を積分する速度と角速度。
        // Why-not: 受信姿勢を直接表示しない。raw との差分を補正しながら積分することで、
        // サンプル到着時の角速度段差と旧/新軌道の逆回転を消す (ADR-0036)。
        [HideInInspector] public Vector3 _smoothVel;
        [HideInInspector] public Vector3 _smoothAngVel;
        [HideInInspector] public int _lastPoseMs;
        [HideInInspector] public float _lastPosError;

        // §6.5。パイロット非アクティブ時のホールド。送信が止まった姿勢へ 1 送信間隔で寄せる。
        [HideInInspector] public bool _holding;
        [HideInInspector] public long[] _holdFromAbs = new long[3];
        [HideInInspector] public Quaternion _holdFromRot = Quaternion.identity;
        [HideInInspector] public int _holdT;

        // §6.5 / ADR-0030。FDMiSyncPlayer は parent-local 書きが入るまで旧経路を使う。
        // Why-not: プレイヤーに同じ予測を適用しない。着席中は親アンカーの予測で既に動くため、
        // 子の相対姿勢まで予測すると二重予測になる (ADR-0036 / ADR-0030)。
        [HideInInspector] public bool _legacyPose;

        // §9.2。Editor 焼きの絶対姿勢を積分の起点にする。_Init が Start より先でも成立する (§5.4)。
        public override void _InitLocal()
        {
            _poseMm[0] = _absMm[0]; _poseMm[1] = _absMm[1]; _poseMm[2] = _absMm[2];
            _poseRot = FDMiSyncMath.UnpackQuat(_rot);
            _accMm[0] = _absMm[0]; _accMm[1] = _absMm[1]; _accMm[2] = _absMm[2];
            _fracMm[0] = 0f; _fracMm[1] = 0f; _fracMm[2] = 0f;
            _isLocalOwner = Networking.IsOwner(gameObject);
            _lastPilotActive = _pilotActive;
            _sendIntervalMs = (int)FDMiSyncMath.RoundHalfAwayFromZero(sendIntervalSec * 1000f);
            _renderDelayMs = _sendIntervalMs - RENDER_DELAY_OFFSET_MS;
            _lastBodyPos = (body != null) ? body.position : view.position;
            _writesView = true;
            _legacyPose = false;
            _latestAcc = Vector3.zero; _latestAngVel = Vector3.zero; _latestAngAcc = Vector3.zero;
            _smoothVel = Vector3.zero; _smoothAngVel = Vector3.zero;
            _lastPoseMs = 0; _lastPosError = 0f;
            _holding = false;
            _ResolveAbs(_poseMm, _poseRot);
        }

        // §9.2。Update 相当。積分・送受信・送信。
        // Why-not: Manager のループから呼ぶ方式にしない。アンカーごとに自分が更新する (§9.2)。
        // Why-not: suspend の判定を各型に書かない。suspend は Manager だけが知る (§8.3)。
        public void Update()
        {
            if (manager == null || manager._IsSuspended(this)) return;
            _Tick(manager._frameStampMs, manager._nowMs);
        }

        // §9.2。LateUpdate 相当。view を書く。
        public void LateUpdate()
        {
            _ApplyViewDriver();
        }

        // §9.2 の 5 手順。owner は _ComputeViewPose を呼ばない (§9.2 の注記)。
        // 機体アンカーは所有者であってもパイロットでなければ権威にならない (§6.2)。
        // Why-not: _isLocalOwner だけで分岐しない。所有者の離脱で VRChat が所有権を自動移譲するため、
        // 非パイロットが姿勢を配る瞬間が構造的に残る (§9.2)。
        public bool _IsAuthority()
        {
            if (!_isLocalOwner) return false;
            if (_pilotGated) return _isLocalPilot && _pilotActive;
            return true;
        }

        public override void _Tick(int frameStamp, int nowMs)
        {
            if (!_IsAuthority())
            {
                _IntegrateReceive(nowMs);
                _ComputeViewPose(nowMs);
                return;
            }

            // root は Manager 999 が FixedUpdate で積分済み。二重積分しない。
            if (manager.GetRoot() != this) _UpdateAbsolutePose();
            _TrySend(frameStamp);
        }

        // §7.2。root-local physics。Manager が物理ステップの前に呼ぶ。
        // Why-not: Update で body 差分を読まない。body を 0 に戻した後の差分を二重に拾う。
        public override void _IntegrateRootBody()
        {
            if (!_IsAuthority() || body == null) return;

            Quaternion br = body.rotation;
            Vector3 bp = body.position;

            _poseRot = FDMiSyncMath.QNormalize(_poseRot * br);

            // V2 と同じく、回転更新後の絶対姿勢で位置差分を写す。
            Vector3 dAbs = _poseRot * (bp * 1000f);
            _fracMm[0] = _fracMm[0] + dAbs.x;
            _fracMm[1] = _fracMm[1] + dAbs.y;
            _fracMm[2] = _fracMm[2] + dAbs.z;

            long n0 = (long)_fracMm[0];
            long n1 = (long)_fracMm[1];
            long n2 = (long)_fracMm[2];
            _accMm[0] = _accMm[0] + n0; _fracMm[0] = _fracMm[0] - (float)n0;
            _accMm[1] = _accMm[1] + n1; _fracMm[1] = _fracMm[1] - (float)n1;
            _accMm[2] = _accMm[2] + n2; _fracMm[2] = _fracMm[2] - (float)n2;
            _poseMm[0] = _accMm[0]; _poseMm[1] = _accMm[1]; _poseMm[2] = _accMm[2];

            body.position = Vector3.zero;
            body.rotation = Quaternion.identity;
            body.velocity = FDMiSyncMath.QInv(br) * body.velocity;
            body.angularVelocity = FDMiSyncMath.QInv(br) * body.angularVelocity;

            _lastBodyPos = Vector3.zero;
            _poseVel = _poseRot * body.velocity;

            _ResolveAbs(_poseMm, _poseRot);
        }

        // §8.2。root 切替時に新しい root body を origin に置く。
        public override void _SnapRootBodyToOrigin()
        {
            if (body == null) return;
            body.position = Vector3.zero;
            body.rotation = Quaternion.identity;
            _lastBodyPos = Vector3.zero;
        }

        // §7.2。owner の積分。端数は _fracMm に繰り越す。整数丸めの毎フレーム積分は禁止 (§4.3)。
        public void _UpdateAbsolutePose()
        {
            Vector3 cur = (body != null) ? body.position : view.position;
            Vector3 dView = (cur - _lastBodyPos) * 1000f;

            Quaternion originRot = manager.GetOriginRot();
            // Why-not: 回転を省かない。view 軸の差分は FEF に写してから足す。省くと root 切替で経路から外れる (M-13)。
            Vector3 dAbs = originRot * dView;

            _fracMm[0] = _fracMm[0] + dAbs.x;
            _fracMm[1] = _fracMm[1] + dAbs.y;
            _fracMm[2] = _fracMm[2] + dAbs.z;

            long n0 = (long)_fracMm[0];
            long n1 = (long)_fracMm[1];
            long n2 = (long)_fracMm[2];
            _accMm[0] = _accMm[0] + n0; _fracMm[0] = _fracMm[0] - (float)n0;
            _accMm[1] = _accMm[1] + n1; _fracMm[1] = _fracMm[1] - (float)n1;
            _accMm[2] = _accMm[2] + n2; _fracMm[2] = _fracMm[2] - (float)n2;
            _poseMm[0] = _accMm[0]; _poseMm[1] = _accMm[1]; _poseMm[2] = _accMm[2];

            _lastBodyPos = cur;
            _poseRot = originRot * ((body != null) ? body.rotation : view.rotation);
            Vector3 velView = (body != null) ? body.velocity : dView * 0.001f / Time.deltaTime;
            _poseVel = originRot * velView;

            _ResolveAbs(_poseMm, _poseRot);
        }

        // §6.3。owner のときだけ呼ばれる (_Tick 手順 5)。owner 判定は _Tick が持つ。
        public void _TrySend(int frameStamp)
        {
            if (_sendPending) return;
            if (Networking.IsClogged) return;
            if (Time.time < _nextSendTime) return;

            // パックは送信間隔が経過したときだけ。変化判定と送信で同じ値を使う。
            FDMiSyncMath.PackQuat(_poseRot, _tmpRot);

            // Why-not: 解決済みの絶対姿勢で変化を判定しない。基準アンカーが動くと、静止している
            // プレイヤーが毎回「動いた」になり、間隔ごとに送信してしまう (§6.3 / ADR-0014)。
            bool moved = !_hasSent || FDMiSyncMath.MaxAbsDeltaMm(_poseMm, _lastSentAbs) >= 1L;
            bool turned = !_hasSent
                || _tmpRot[0] != _lastSentRot[0] || _tmpRot[1] != _lastSentRot[1]
                || _tmpRot[2] != _lastSentRot[2] || _tmpRot[3] != _lastSentRot[3];
            if (!moved && !turned && (Time.time - _lastSendTime) < KEEP_ALIVE_SEC) return;

            // §6.3。要素コピーであり参照代入ではない (T-PROTO-07)。
            _sendPending = true;
            _absMm[0] = _poseMm[0]; _absMm[1] = _poseMm[1]; _absMm[2] = _poseMm[2];
            _rot[0] = _tmpRot[0]; _rot[1] = _tmpRot[1]; _rot[2] = _tmpRot[2]; _rot[3] = _tmpRot[3];
            _vel = _poseVel;
            _stampMs = frameStamp;
            RequestSerialization();
        }

        // §6.3。失敗しても待ちは解く。送信記録は成功時だけ更新する。
        public override void OnPostSerialization(SerializationResult result)
        {
            _sendPending = false;
            if (!result.success) return;

            _lastSentAbs[0] = _absMm[0]; _lastSentAbs[1] = _absMm[1]; _lastSentAbs[2] = _absMm[2];
            _lastSentRot[0] = _rot[0]; _lastSentRot[1] = _rot[1]; _lastSentRot[2] = _rot[2]; _lastSentRot[3] = _rot[3];
            _hasSent = true;
            _lastSendTime = Time.time;
            _nextSendTime = Time.time + sendIntervalSec;
        }

        // §6.4。配列を含む全フィールドの唯一の受信経路。ここでは積むだけで、適用は次の Update。
        public override void OnDeserialization()
        {
            // パイロットの有効/無効が変わったときだけ選出と所有権を再調整する。
            if (_pilotActive != _lastPilotActive)
            {
                _lastPilotActive = _pilotActive;
                if (authority != null) authority._OnAnchorSynced();
            }
            if (Networking.IsOwner(gameObject)) return;
            // 3 件目は捨てる。配列外へは書かない (T-PROTO-13)。
            if (_recvCount >= 2) return;

            int k = _recvCount;
            int b = k * 3;
            _recvAbs[b] = _absMm[0]; _recvAbs[b + 1] = _absMm[1]; _recvAbs[b + 2] = _absMm[2];
            int r = k * 4;
            _recvRot[r] = _rot[0]; _recvRot[r + 1] = _rot[1]; _recvRot[r + 2] = _rot[2]; _recvRot[r + 3] = _rot[3];
            _recvVel[k] = _vel;
            _recvStamp[k] = _stampMs;
            _recvCount = k + 1;
            _received = true;
        }

        // §6.5。2 スロットを到着順に消化する。同一フレームの 2 パケットでも古い方を捨てない。
        public void _IntegrateReceive(int nowMs)
        {
            if (!_received) return;
            _received = false;

            int n = _recvCount;
            _recvCount = 0;
            for (int k = 0; k < n; k++)
            {
                // _stampMs == 0 は未送信。
                if (_recvStamp[k] == 0) continue;
                if (_hasLatest && _recvStamp[k] - _latestStamp <= 0) continue;

                if (!_hasLatest)
                {
                    // §6.5。初回受信はスナップ。0 に戻さず、受信した現在値をそのまま表示する (§6.9)。
                    _CopySlotAbs(k, _latestAbs);
                    _latestRot = _UnpackSlotRot(k);
                    _latestVel = _recvVel[k];
                    _latestAcc = Vector3.zero;
                    _latestAngVel = Vector3.zero;
                    _latestAngAcc = Vector3.zero;
                    _latestStamp = _recvStamp[k];
                    _hasLatest = true;
                    _snap = true;
                    _blending = false;
                    continue;
                }

                _CopySlotAbs(k, _tmpAbs);
                int dt = _recvStamp[k] - _latestStamp;
                long d = FDMiSyncMath.MaxAbsDeltaMm(_tmpAbs, _latestAbs);
                bool teleport = (d > TELEPORT_DIST_MM) || (dt > TELEPORT_GAP_MS);

                Quaternion newRot = _UnpackSlotRot(k);
                Vector3 newVel = _recvVel[k];

                // 新経路: 受信サンプルから raw の加速度・角速度・角加速度を作る。
                if (!_legacyPose && !teleport)
                {
                    Vector3 prevVel = _latestVel;
                    Vector3 prevAngVel = _latestAngVel;

                    if (dt > FDMiSyncPredict.COAST_START_MS)
                    {
                        // 長い空白の差分で加速度を作らない。新しい姿勢へは smooth の補正で寄せる。
                        _latestAcc = Vector3.zero;
                        _latestAngVel = Vector3.zero;
                        _latestAngAcc = Vector3.zero;
                    }
                    else
                    {
                        _latestAngVel = FDMiSyncPredict.AngVelPerSec(_latestRot, newRot, dt);
                        if (dt > 10)
                        {
                            Vector3 rawAngAcc = (_latestAngVel - prevAngVel) / ((float)dt * 0.001f);
                            // 停止サンプルでは角加速度は「直前の減速」であり、未来の逆回転ではない。
                            if (_latestAngVel.sqrMagnitude < 1e-4f) rawAngAcc = Vector3.zero;
                            _latestAngAcc = FDMiSyncPredict.ClampMag(rawAngAcc, FDMiSyncPredict.MAX_ANG_ACC_RAD);

                            Vector3 rawAcc = FDMiSyncPredict.AccelFromVelocities(newVel, prevVel, dt);
                            _latestAcc = FDMiSyncPredict.SmoothAccel(rawAcc, _latestAcc, dt, newVel);
                        }
                        else
                        {
                            _latestAngAcc = Vector3.zero;
                            _latestAcc = Vector3.zero;
                        }
                    }

                    _latestAbs[0] = _tmpAbs[0]; _latestAbs[1] = _tmpAbs[1]; _latestAbs[2] = _tmpAbs[2];
                    _latestRot = newRot;
                    _latestVel = newVel;
                    _latestStamp = _recvStamp[k];

                    if (_holding)
                    {
                        _holdFromAbs[0] = _poseMm[0]; _holdFromAbs[1] = _poseMm[1]; _holdFromAbs[2] = _poseMm[2];
                        _holdFromRot = _poseRot;
                        _holdT = nowMs;
                    }
                    continue;
                }

                // ここから下は legacy プレイヤー経路と teleport。
                _prevAbs[0] = _latestAbs[0]; _prevAbs[1] = _latestAbs[1]; _prevAbs[2] = _latestAbs[2];
                _prevRot = _latestRot;
                _prevStamp = _latestStamp;

                _latestAbs[0] = _tmpAbs[0]; _latestAbs[1] = _tmpAbs[1]; _latestAbs[2] = _tmpAbs[2];
                _latestRot = newRot;
                _latestVel = newVel;
                _latestStamp = _recvStamp[k];
                _hasPrev = true;

                if (teleport)
                {
                    _latestAcc = Vector3.zero;
                    _latestAngVel = Vector3.zero;
                    _latestAngAcc = Vector3.zero;
                    _prevAbs[0] = _latestAbs[0]; _prevAbs[1] = _latestAbs[1]; _prevAbs[2] = _latestAbs[2];
                    _prevRot = _latestRot;
                    _prevStamp = _latestStamp;
                    _snap = true;
                    _holding = false;
                    continue;
                }

                // legacy: 旧 FDMiDynamicObjectSync の補間経路。ADR-0030 後に削除する。
                _blendFromAbs[0] = _poseMm[0]; _blendFromAbs[1] = _poseMm[1]; _blendFromAbs[2] = _poseMm[2];
                _blendFromRot = _poseRot;
                _blendT = nowMs;
                _blending = true;
            }
        }

        // §6.5 / ADR-0036。raw 予測を積分した smooth を表示する。
        // Why-not: 旧/新軌道を角度で混ぜない。混ぜると開始時に角速度が段差で立ち上がり、
        // 停止時に旧軌道の先読み分を逆回転させる (ADR-0036)。
        public void _ComputeViewPose(int nowMs)
        {
            if (!_hasLatest) return;
            if (_legacyPose)
            {
                _ComputeViewPoseLegacy(nowMs);
                return;
            }

            if (_snap)
            {
                _poseMm[0] = _latestAbs[0]; _poseMm[1] = _latestAbs[1]; _poseMm[2] = _latestAbs[2];
                _poseRot = _latestRot;
                _smoothVel = _latestVel;
                _smoothAngVel = Vector3.zero;
                _lastPoseMs = nowMs;
                _lastPosError = 0f;
                _snap = false;
                _holding = false;
                _ResolveAbs(_poseMm, _poseRot);
                return;
            }

            // 権威が意図的に止まっているときは外挿しない。最終サンプルへ寄せてホールドする。
            if (_pilotGated && !_pilotActive)
            {
                _HoldPose(nowMs);
                _lastPoseMs = nowMs;
                _ResolveAbs(_poseMm, _poseRot);
                return;
            }
            _holding = false;

            int dtMs = nowMs - _lastPoseMs;
            if (dtMs <= 0)
            {
                _ResolveAbs(_poseMm, _poseRot);
                return;
            }
            if (dtMs > MAX_SMOOTH_STEP_MS) dtMs = MAX_SMOOTH_STEP_MS;
            _lastPoseMs = nowMs;

            int ahead = nowMs - _latestStamp;
            if (ahead < 0) ahead = 0;

            // 位置: raw 位置・raw 速度を作り、smooth 速度を low-pass して積分する。
            FDMiSyncPredict.PredictAbs(_latestAbs, _latestVel, _latestAcc, ahead, _tmpAbs);
            Vector3 targetVel = FDMiSyncPredict.PredictVel(_latestVel, _latestAcc, ahead);
            Vector3 errorM = FDMiSyncPredict.PositionErrorM(_tmpAbs, _poseMm);
            float error = errorM.magnitude;
            Vector3 correction = errorM * FDMiSyncPredict.POS_CORRECTION_PER_SEC;
            Vector3 deriv = FDMiSyncPredict.PositionDeriv(errorM, _lastPosError, dtMs);
            _lastPosError = error;

            Vector3 target = targetVel + correction + deriv;
            _smoothVel = FDMiSyncPredict.SmoothVec(_smoothVel, target, FDMiSyncPredict.POS_SPEED_LERP_PER_SEC, dtMs);
            _poseMm[0] += FDMiSyncMath.RoundHalfAwayFromZero(_smoothVel.x * (float)dtMs);
            _poseMm[1] += FDMiSyncMath.RoundHalfAwayFromZero(_smoothVel.y * (float)dtMs);
            _poseMm[2] += FDMiSyncMath.RoundHalfAwayFromZero(_smoothVel.z * (float)dtMs);

            // 姿勢: raw 姿勢・raw 角速度を作り、smooth 角速度で積分して raw へ寄せる。
            Quaternion rawRot = FDMiSyncPredict.PredictRotAccel(_latestRot, _latestAngVel, _latestAngAcc, ahead);
            Vector3 targetAngVel = FDMiSyncPredict.PredictAngVel(_latestAngVel, _latestAngAcc, ahead);
            _smoothAngVel = FDMiSyncPredict.SmoothVec(_smoothAngVel, targetAngVel, FDMiSyncPredict.ROT_SPEED_LERP_PER_SEC, dtMs);
            _poseRot = FDMiSyncPredict.ApplyAngVel(_poseRot, _smoothAngVel, (float)dtMs / 1000f);

            float rotCorr = FDMiSyncPredict.ROT_CORRECTION_PER_SEC * (float)dtMs / 1000f;
            if (rotCorr > 1f) rotCorr = 1f;
            _poseRot = FDMiSyncMath.SlerpHemisphere(_poseRot, rawRot, rotCorr);

            _ResolveAbs(_poseMm, _poseRot);
        }

        // §6.5。パイロット非アクティブ時。最終サンプルへ 1 送信間隔で寄せる。
        void _HoldPose(int nowMs)
        {
            if (!_holding)
            {
                _holding = true;
                _holdFromAbs[0] = _poseMm[0]; _holdFromAbs[1] = _poseMm[1]; _holdFromAbs[2] = _poseMm[2];
                _holdFromRot = _poseRot;
                _holdT = nowMs;
                _smoothVel = Vector3.zero;
                _smoothAngVel = Vector3.zero;
                _lastPosError = 0f;
            }

            float u = (float)(nowMs - _holdT) / (float)_sendIntervalMs;
            if (u < 0f) u = 0f; else if (u > 1f) u = 1f;
            _poseMm[0] = _holdFromAbs[0] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_latestAbs[0] - _holdFromAbs[0]) * u);
            _poseMm[1] = _holdFromAbs[1] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_latestAbs[1] - _holdFromAbs[1]) * u);
            _poseMm[2] = _holdFromAbs[2] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_latestAbs[2] - _holdFromAbs[2]) * u);
            _poseRot = FDMiSyncMath.SlerpHemisphere(_holdFromRot, _latestRot, u);
        }

        // §6.5 / ADR-0030。FDMiSyncPlayer 用の旧経路。parent-local 書きが入ったら削除する。
        void _ComputeViewPoseLegacy(int nowMs)
        {
            if (!_hasLatest) return;

            if (_snap)
            {
                _poseMm[0] = _latestAbs[0]; _poseMm[1] = _latestAbs[1]; _poseMm[2] = _latestAbs[2];
                _poseRot = _latestRot;
                _snap = false;
                _blending = false;
                _ResolveAbs(_poseMm, _poseRot);
                return;
            }

            int ahead = nowMs - _latestStamp;
            int dt = _hasPrev ? _latestStamp - _prevStamp : 0;
            bool canExtrap = _hasPrev && dt > 0
                && (_latestVel.x != 0f || _latestVel.y != 0f || _latestVel.z != 0f);

            if (canExtrap && ahead <= MAX_EXTRAP_MS)
            {
                if (ahead < 0) ahead = 0;
                // v[m/s] × Δt[ms] = Δ[mm] なので _latestVel をそのまま mm の増分に使える (§6.5)。
                _poseMm[0] = _latestAbs[0] + FDMiSyncMath.RoundHalfAwayFromZero(_latestVel.x * (float)ahead);
                _poseMm[1] = _latestAbs[1] + FDMiSyncMath.RoundHalfAwayFromZero(_latestVel.y * (float)ahead);
                _poseMm[2] = _latestAbs[2] + FDMiSyncMath.RoundHalfAwayFromZero(_latestVel.z * (float)ahead);
                _poseRot = _ExtrapolateRot(_prevRot, _latestRot, dt, ahead);
            }
            else
            {
                // §6.5。renderStamp は now から引く。latestStamp − renderDelay にすると表示がパケット周期で止まる。
                int renderStamp = nowMs - _renderDelayMs;
                if (_hasPrev
                    && renderStamp - _prevStamp >= 0
                    && _latestStamp - renderStamp >= 0)
                {
                    float u = (dt > 0) ? (float)(renderStamp - _prevStamp) / (float)dt : 1f;
                    _poseMm[0] = _prevAbs[0] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_latestAbs[0] - _prevAbs[0]) * u);
                    _poseMm[1] = _prevAbs[1] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_latestAbs[1] - _prevAbs[1]) * u);
                    _poseMm[2] = _prevAbs[2] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_latestAbs[2] - _prevAbs[2]) * u);
                    _poseRot = FDMiSyncMath.SlerpHemisphere(_prevRot, _latestRot, u);
                }
                else
                {
                    _poseMm[0] = _latestAbs[0]; _poseMm[1] = _latestAbs[1]; _poseMm[2] = _latestAbs[2];
                    _poseRot = _latestRot;
                }
            }

            // 到着時は 1 送信間隔で新しい予測へ寄せる。新旧の予測は同じ速度で進むので正味の遅れは出ない。
            if (_blending)
            {
                float u = (float)(nowMs - _blendT) / (float)_sendIntervalMs;
                if (u < 0f) u = 0f; else if (u > 1f) u = 1f;
                _poseMm[0] = _blendFromAbs[0] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_poseMm[0] - _blendFromAbs[0]) * u);
                _poseMm[1] = _blendFromAbs[1] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_poseMm[1] - _blendFromAbs[1]) * u);
                _poseMm[2] = _blendFromAbs[2] + FDMiSyncMath.RoundHalfAwayFromZero((float)(_poseMm[2] - _blendFromAbs[2]) * u);
                _poseRot = FDMiSyncMath.SlerpHemisphere(_blendFromRot, _poseRot, u);
                if (u >= 1f) _blending = false;
            }

            _ResolveAbs(_poseMm, _poseRot);
        }

        // §6.5。q0 → q1 の軸角を ahead / dt 倍して q1 に掛ける。
        public Quaternion _ExtrapolateRot(Quaternion q0, Quaternion q1, int dtMs, int aheadMs)
        {
            if (dtMs <= 0 || aheadMs <= 0) return q1;

            Quaternion dq = q1 * FDMiSyncMath.QInv(q0);
            if (dq.w < 0f) dq = new Quaternion(-dq.x, -dq.y, -dq.z, -dq.w);
            float angle = 2f * Mathf.Acos(Mathf.Clamp(dq.w, -1f, 1f));
            if (angle < 1e-5f) return q1;

            Vector3 axis = new Vector3(dq.x, dq.y, dq.z);
            float len = Mathf.Sqrt(axis.x * axis.x + axis.y * axis.y + axis.z * axis.z);
            if (len < 1e-6f) return q1;
            float inv = 1f / len;
            axis = new Vector3(axis.x * inv, axis.y * inv, axis.z * inv);

            float spinDeg = angle * ((float)aheadMs / (float)dtMs) * Mathf.Rad2Deg;
            Quaternion spin = Quaternion.AngleAxis(spinDeg, axis);
            return FDMiSyncMath.QNormalize(spin * q1);
        }

        // §9.2。選出されたパイロット以外への所有権移譲を拒否する。
        // Why-not: 既定 (常に true) に任せない。ランダムな奪取を許すと、パイロットでない
        // クライアントが権威を持ち、ゲートで凍結する。プレイヤーアンカーは authority が null。
        public override bool OnOwnershipRequest(VRCPlayerApi requestingPlayer, VRCPlayerApi newOwner)
        {
            if (authority == null) return true;
            bool allow = authority._AllowOwnership(newOwner);
            // TEMP(2-client verification): 除去予定
            Debug.Log(
                "[FDMPILOT] request req=" + requestingPlayer.playerId
                    + " newOwner=" + newOwner.playerId
                    + " allow=" + allow
                    + " self=" + Networking.LocalPlayer.playerId
            );
            return allow;
        }

        // §6.7。書き込み順は固定: position/rotation → velocity → 待ち解除 → snap。
        public override void OnOwnershipTransferred(VRCPlayerApi newOwner)
        {
            // §6.7 手順の先頭。送受信の分岐はこの 1 個だけを見る。
            _isLocalOwner = newOwner.isLocal;
            _CacheRefs();
            if (authority != null) authority._OnAnchorSynced();

            if (!newOwner.isLocal)
            {
                // 旧 owner の待ちを解く。body の物理状態は外部の物理制御が所有する。
                _sendPending = false;
                return;
            }

            int nowMs = Networking.GetServerTimeInMilliseconds();
            if (_hasLatest)
            {
                int age = nowMs - _latestStamp;
                if (age < 0) age = 0;
                if (_legacyPose)
                {
                    if (age > MAX_EXTRAP_MS) age = MAX_EXTRAP_MS;
                    _poseMm[0] = _latestAbs[0] + FDMiSyncMath.RoundHalfAwayFromZero(_latestVel.x * (float)age);
                    _poseMm[1] = _latestAbs[1] + FDMiSyncMath.RoundHalfAwayFromZero(_latestVel.y * (float)age);
                    _poseMm[2] = _latestAbs[2] + FDMiSyncMath.RoundHalfAwayFromZero(_latestVel.z * (float)age);
                    _poseRot = _latestRot;
                }
                else
                {
                    FDMiSyncPredict.PredictAbs(_latestAbs, _latestVel, _latestAcc, age, _poseMm);
                    _poseRot = FDMiSyncPredict.PredictRotAccel(_latestRot, _latestAngVel, _latestAngAcc, age);
                }
            }
            else
            {
                // Why-not: 受信前の移転で _latestAbs (初期値 0) を使わない。地球中心へ飛ぶ (T-PROTO-14)。
                _poseMm[0] = _absMm[0]; _poseMm[1] = _absMm[1]; _poseMm[2] = _absMm[2];
                _poseRot = FDMiSyncMath.UnpackQuat(_rot);
            }

            _accMm[0] = _poseMm[0]; _accMm[1] = _poseMm[1]; _accMm[2] = _poseMm[2];
            _fracMm[0] = 0f; _fracMm[1] = 0f; _fracMm[2] = 0f;
            _smoothVel = _latestVel;
            _smoothAngVel = Vector3.zero;
            _lastPoseMs = nowMs;
            _lastPosError = 0f;
            _ResolveAbs(_poseMm, _poseRot);

            if (body != null)
            {
                body.position = manager.ViewFromAbs(_localAbs);
                body.rotation = manager.ViewRotFromAbs(_localRot);
                body.velocity = FDMiSyncMath.QInv(manager.GetOriginRot()) * _latestVel;
                _lastBodyPos = body.position;
            }
            else
            {
                view.position = manager.ViewFromAbs(_localAbs);
                view.rotation = manager.ViewRotFromAbs(_localRot);
                _lastBodyPos = view.position;
            }

            _sendPending = false;
            _nextSendTime = 0f;
            _snap = true;
        }

        // §9.2。root のローカル所有 body だけは Manager が積分するので view を書かない。
        // それ以外は view を書く。物理状態は外部が所有する。
        public override void _ApplyView(bool shift)
        {
            if (!shift && _IsAuthority() && manager.GetRoot() == this) return;
            _WriteViewPose();
            if (shift) _lastBodyPos = (body != null) ? body.position : view.position;
        }

        // §9.2。動的アンカーは常に world 姿勢を書く。
        // Why-not: 親との差分 (local) で書かない。積分は body の world 差分を読むので、
        // 親の Transform を経由した world 姿勢は 1 フレーム古くなりうる (§7.2)。
        public override void _WriteViewPose()
        {
            if (body != null)
            {
                body.position = manager.ViewFromAbs(_localAbs);
                body.rotation = manager.ViewRotFromAbs(_localRot);
                return;
            }
            view.position = manager.ViewFromAbs(_localAbs);
            view.rotation = manager.ViewRotFromAbs(_localRot);
        }

        void _CopySlotAbs(int k, long[] dst)
        {
            int b = k * 3;
            dst[0] = _recvAbs[b]; dst[1] = _recvAbs[b + 1]; dst[2] = _recvAbs[b + 2];
        }

        // Why-not: 平坦化バッファの 4 要素を UnpackQuat に渡すため _tmpRot を使い回す。
        // owner は受信経路を呼ばないので _tmpRot (パック先) と重ならない。スロット専用配列を増やさない。
        Quaternion _UnpackSlotRot(int k)
        {
            int b = k * 4;
            _tmpRot[0] = _recvRot[b]; _tmpRot[1] = _recvRot[b + 1]; _tmpRot[2] = _recvRot[b + 2]; _tmpRot[3] = _recvRot[b + 3];
            return FDMiSyncMath.UnpackQuat(_tmpRot);
        }
    }
}
