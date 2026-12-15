using FDMi.core;
using UdonSharp;
using UnityEngine;

namespace FDMi.dynamics
{
    // 装置の種類。効かせ方が違うので、ここで分ける。
    // 動翼は等価迎え角、フラップは揚力の加算、スラットは失速角の延長、スポイラは揚力の倍率で効かせる。
    public enum FDMiWingDeviceType
    {
        Control,    // 動翼。エルロン・エレベータ・ラダー。
        Flap,       // 後縁フラップ。スロッテド。
        Slat,       // 前縁スラット。
        Spoiler,    // エアブレーキ。上翼面スポイラ。
    }

    // 翼の装置1つ分の効果。V1 (tag 1.0.0 の FDMi_ControlSurface) のカーブ入力を、設計値から導く式に
    // 置き換えた。装置1つが1コンポーネントで、区間数と並びは FDMiWing の区間配列に合わせる。
    //
    // 動翼の効きは薄翼理論の舵効果 τ = 1 - (θ - sinθ)/π, θ = acos(2 c_e/c - 1)。
    // c_e/c=0.25 で τ=0.61 となり、DATCOM の plain flap の ΔCl_δ ≈ 0.06/deg と一致する。
    // フラップとスラットの揚力増分は DATCOM 流に ΔClmax をチャート値として与える。
    // スラットは失速角を ΔCl / a だけ延長し、減ったぶんの揚力を加算で戻す形にする。
    // スポイラは平板の抗力 2 sin²δ と、コード比に比例する揚力の欠損で表す。
    //
    // フラップとスラットの揚力は、正規化した舵角の liftCurve で効かせる。
    // 実機の高揚力装置は最大舵角の手前で揚力が飽和し、そこから先は抗力だけが増える。
    // 例えば DC-10 は Flaps 35→50 で揚力がほとんど増えず、抗力が2倍になる。
    // 指数1つではこの飽和を作れないため、装置ごとに1本のカーブで形を与える。
    // 抗力は舵角の2乗のままでよい。35→50 の抗力増加はこの2乗が既に表す。
    // Why not 抗力のカーブ: 曲線を増やすと Evaluate が増えるだけで、今回の形は2乗で足りる。
    // Evaluate は区間ループの外で装置ごとに1回だけ。区間数ぶん呼ばない。
    //
    // 舵の遅れ (アクチュエータ) とヒンジモーメントは持たない。入力側のモジュールで作る。
    // Why not 焼き付け用の Editor: τ はコード比だけで決まるので、押す手間を増やすほどの量ではない。
    [DefaultExecutionOrder(-100)]
    public class FDMiControlSurface : FDMiBehaviour
    {
        [Header("配線")]
        // 舵角。度。正は後縁下げ(動翼・フラップ)・前縁突出(スラット)・開度(スポイラ)。
        [Tooltip("舵角 [deg]。正で後縁下げ・スラット突出・スポイラ開")]
        public FDMiFloat input;

        [Header("装置")]
        // 装置の種類。効かせ方が変わる。
        [Tooltip("装置の種類。効かせ方が変わる")]
        public FDMiWingDeviceType type = FDMiWingDeviceType.Control;

        // 装置のコード比。動翼は舵の効き、フラップ・スラット・スポイラは抗力の基準。0 がなし、1 が全弦。
        [Tooltip("装置のコード比。0 でなし、1 で全弦")]
        [Range(0f, 1f)]
        public float chordRatio = 0.25f;

        // 最大舵角。度。効果の正規化の基準。
        [Tooltip("最大舵角 [deg]。効果の正規化の基準")]
        [Min(1f)]
        public float maxDeflectionDeg = 50f;

        // フラップとスラットの揚力係数増分。x は |舵角| / maxDeflectionDeg (0..1)、
        // y は区間 (2次元) の ΔCl そのもの。最大舵角での値が ΔClmax になる。
        // 機体の CLmax 増分は、この曲線の値 × 装置が覆う面積比 × FDMiWing の outLiftGain。
        // 動翼とスポイラでは使わない。
        [Tooltip("Flap/Slat の揚力係数増分。x=正規化舵角(0..1)、y=区間の ΔCl (絶対値)")]
        public AnimationCurve liftCurve;

        // 最大舵角での区間抗力係数の基準。動翼は 0.8、フラップは 0.5〜0.8、スラットは 0.05。
        // フラップとスラットは舵角の2乗に、動翼は舵角の2乗に掛ける。
        [Tooltip("最大舵角での区間抗力係数の基準。動翼 0.8、フラップ 0.5〜0.8、スラット 0.05")]
        public float cdScale = 0.8f;

        [Header("区間")]
        // 区間ごとの配分比。FDMiWing の区間数と同じ長さにする。装置が覆う区間だけ 1 にする。
        [Tooltip("区間ごとの配分比。翼の区間数と同じ長さ")]
        public float[] sectionMul;

        [Header("区間ごとの出力")]
        // FDMiWing が読む。sectionMul と同じ長さにする。
        // 区間の等価迎え角シフト。度。
        [Tooltip("区間の等価迎角シフト [deg]。翼が読む")]
        public float[] alpha;

        // 区間の加算揚力係数。
        [Tooltip("区間の加算揚力係数。翼が読む")]
        public float[] cl;

        // 区間の加算抗力係数。
        [Tooltip("区間の加算抗力係数。翼が読む")]
        public float[] cd;

        // 区間の揚力倍率。スポイラだけ 1 未満になる。
        [Tooltip("区間の揚力倍率。スポイラだけ 1 未満")]
        public float[] scale;

        // 2次元翼型の揚力傾斜。スラットの失速角延長を揚力係数の増分に換算する。
        const float _a2D = 6.2831853f;
        // スポイラの抗力係数。平板が流れに直交するときの値。
        const float _cdSpoiler = 2f;
        // スポイラの揚力損失係数。コード比と sinδ に掛かる。
        const float _liftLossSpoiler = 2.5f;

        // Start() で求める。舵効果と、その他の換算値。
        float _tau;
        float _invMaxDeflection;
        // 1 Cl あたりの失速角延長 [deg/Cl]。1/a。
        float _stallExtPerCl;

        // 舵角の配列。Start で1回だけ input.data の参照を受け、以降は先頭要素を読む。供給側の書き込みは
        // 同じ配列に載る。Why not FixedUpdate で input.Data: 他の UdonBehaviour のプロパティ読みは
        // 外部呼び出しと getter 呼び出しの2つになり、毎ステップ払う理由がない。
        float[] _deflection;

        void Start()
        {
            _deflection = input.data;

            // 薄翼理論の舵効果。コード比 0 で 0、全弦で 1 になる。
            float theta = Mathf.Acos(2f * chordRatio - 1f);
            _tau = 1f - (theta - Mathf.Sin(theta)) / Mathf.PI;
            _invMaxDeflection = 1f / maxDeflectionDeg;
            // 失速角の延長。ΔCl を 2次元揚力傾斜で割った角度だけ延ばせば、低迎角の揚力を
            // 変えずに CLmax を ΔCl だけ上げられる。
            _stallExtPerCl = Mathf.Rad2Deg / _a2D;
        }

        void FixedUpdate()
        {
            float deg = _deflection[0];

            // 型ごとの係数を先に求める。区間ループには分岐を持ち込まない。
            float dRad = Mathf.Deg2Rad * deg;
            float alphaPer = 0f;
            float clPer = 0f;
            float cdPer = 0f;
            float lossPer = 0f;

            if (type == FDMiWingDeviceType.Control)
            {
                // 舵角を等価な迎え角に置き換える。揚力の増分は区間の曲線の傾斜が決める。
                alphaPer = _tau * deg;
                cdPer = cdScale * chordRatio * dRad * dRad;
            }
            else if (type == FDMiWingDeviceType.Flap)
            {
                float u = Mathf.Clamp01(Mathf.Abs(deg) * _invMaxDeflection);
                float deltaCl = liftCurve.Evaluate(u) * Mathf.Sign(deg);
                clPer = deltaCl;
                cdPer = cdScale * chordRatio * dRad * dRad;
            }
            else if (type == FDMiWingDeviceType.Slat)
            {
                float u = Mathf.Clamp01(Mathf.Abs(deg) * _invMaxDeflection);
                float deltaCl = liftCurve.Evaluate(u) * Mathf.Sign(deg);
                // 失速角を延ばす向きに迎え角をずらし、減ったぶんの揚力を加算で戻す。
                alphaPer = -_stallExtPerCl * deltaCl;
                clPer = deltaCl;
                // 抗力は揚力倍率ではなく舵角の2乗。出ている量で決まる。
                cdPer = cdScale * chordRatio * u * u;
            }
            else
            {
                float sin = Mathf.Sin(dRad);
                cdPer = _cdSpoiler * chordRatio * sin * sin;
                lossPer = _liftLossSpoiler * chordRatio * sin;
            }

            for (int i = 0; i < sectionMul.Length; i++)
            {
                float m = sectionMul[i];
                alpha[i] = alphaPer * m;
                cl[i] = clPer * m;
                cd[i] = cdPer * m;
                scale[i] = 1f - lossPer * m;
            }
        }
    }
}
