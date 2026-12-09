using FDMi.core;
using UdonSharp;
using UnityEngine;

namespace FDMi.sync
{
    // FDMi/Skybox/AtmosphericScattering の駆動。FDMi.sync の絶対姿勢を material へ渡す。
    //
    // 使い方:
    //   1. 任意の GameObject にこのコンポーネントを付ける。
    //   2. syncManager にシーンの FDMiSyncManager、skyMaterial に FDMiAtmosphereSky.mat を入れる。
    //   3. Lighting の Skybox Material にも同じマテリアルを入れる。
    //   4. Directional Light を 1 本置く (Unity 標準 Skybox と同じ太陽方向の入力)。
    //
    // シェーダは FEF (地球中心・地球固定) で散乱を計算する。渡すのは 2 つだけ:
    //   _FDMiOriginRot  : view 方向 → FEF 方向の回転 (root の絶対姿勢)
    //   _FDMiCameraAbs  : 地球中心からの絶対位置 [m] (root の絶対位置 + カメラの view 位置)
    //
    // Why-not: カメラの Transform を毎フレーム読まない。カメラの view 位置は root の rebase で
    // 1 km 単位に跳ぶため、絶対位置を Transform 単体から作ると再投影のたびに空が跳ねる。
    // プレイヤーアンカーの _localAbs は同期済みの絶対姿勢そのもので、1 mm 量子化だけを持つ。
    // 高度 1 mm の変化は大気のスケールハイト (約 1e4 m) に対して無視できるため、がたつきにならない。
    // Why-not: 頭の向きをシェーダへ渡さない。空は無限遠の FEF 方向であり、視線は skybox の
    // レイ方向そのもの。root の絶対回転だけを掛ければ、頭を振っても空は地球に固定される。
    // Why-not: 太陽方向をここで計算しない。Unity 標準の Skybox と同じく _WorldSpaceLightPos0 を使い、
    // シェーダ内で root 回転を掛けて FEF へ移す。Directional Light を 1 本置けば一致する。
    [UdonBehaviourSyncMode(BehaviourSyncMode.NoVariableSync)]
    [DefaultExecutionOrder(2000)]
    public class FDMiSkyboxDriver : FDMiBehaviour
    {
        [Tooltip("絶対姿勢を読む FDMi.sync Manager")]
        public FDMiSyncManager syncManager;

        [Tooltip("FDMi/Skybox/AtmosphericScattering を使う Material。RenderSettings の Skybox と共有する")]
        public Material skyMaterial;

        [Tooltip("任意。プレイヤーアンカーが未生成の間だけ view 位置を読むカメラ Transform")]
        public Transform viewCamera;

        [Tooltip("FDMi の姿勢がまだ無いときの高度 [m]。プレビュー用")]
        public float fallbackAltitudeM = 100f;

        // FDMiEarth.R_EARTH_M と一致させる。Runtime は Editor の double 定数を参照できない。
        const float EARTH_RADIUS_M = 6371000f;

        const string PROP_ORIGIN_ROT = "_FDMiOriginRot";
        const string PROP_CAMERA_ABS = "_FDMiCameraAbs";
        const string PROP_PLANET_RADIUS = "_PlanetRadius";

        long[] _rootAbsMm = new long[3];

        void Start()
        {
            // シェーダの正規化半径と FDMi の地球半径を一致させる。
            if (skyMaterial != null)
                skyMaterial.SetFloat(PROP_PLANET_RADIUS, EARTH_RADIUS_M);
        }

        void LateUpdate()
        {
            if (skyMaterial == null)
                return;

            if (syncManager == null)
            {
                _ApplyFallback();
                return;
            }

            FDMiSyncAnchor root = syncManager.GetRoot();
            if (root == null)
            {
                _ApplyFallback();
                return;
            }

            Quaternion qOrigin = root.GetAbsoluteRotation();

            // プレイヤーアンカーがまだ Start していない間は _localAbs が 0 のまま。
            // 地球中心は有効な姿勢ではないので root へフォールバックする。
            FDMiSyncPlayer local = syncManager._localPlayerAnchor;
            if (local && !_IsZero(local._localAbs))
            {
                _SetFromAbs(local._localAbs, qOrigin);
                return;
            }

            root.GetAbsoluteMm(_rootAbsMm);
            if (viewCamera != null)
            {
                Vector3 origin = _ToMeters(_rootAbsMm);
                _SetAbsolute(origin + qOrigin * viewCamera.position, qOrigin);
                return;
            }

            // プレイヤーアンカーもカメラも無いときは root 原点 (= view 原点) の高度を使う。
            _SetFromAbs(_rootAbsMm, qOrigin);
        }

        void _ApplyFallback()
        {
            _SetAbsolute(new Vector3(0f, EARTH_RADIUS_M + fallbackAltitudeM, 0f),
                Quaternion.identity);
        }

        void _SetFromAbs(long[] absMm, Quaternion qOrigin)
        {
            _SetAbsolute(_ToMeters(absMm), qOrigin);
        }

        void _SetAbsolute(Vector3 absM, Quaternion qOrigin)
        {
            skyMaterial.SetVector(PROP_ORIGIN_ROT,
                new Vector4(qOrigin.x, qOrigin.y, qOrigin.z, qOrigin.w));
            skyMaterial.SetVector(PROP_CAMERA_ABS,
                new Vector4(absM.x, absM.y, absM.z, 0f));
        }

        Vector3 _ToMeters(long[] absMm)
        {
            return new Vector3(
                (float)absMm[0] * 0.001f,
                (float)absMm[1] * 0.001f,
                (float)absMm[2] * 0.001f);
        }

        bool _IsZero(long[] v)
        {
            return v[0] == 0L && v[1] == 0L && v[2] == 0L;
        }
    }
}
