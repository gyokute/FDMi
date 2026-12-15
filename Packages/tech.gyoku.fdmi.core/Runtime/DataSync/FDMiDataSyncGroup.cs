using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

namespace FDMi.core
{
    // 1 人の操作者が同時に扱う値の集合（操作者パネル）を 1 つの UdonBehaviour にまとめて送る。
    // 同期の単位を「値」から「操作者パネル × 更新レート」へ上げることで、パケット数とヘッダを減らし、
    // 同一パネル内の値を同一パケットで届ける（値ごとの到着順の入れ替わりをなくす）。
    // 所有権は GameObject 単位なので、グループの GameObject が 1 人の操作者に対応する。
    // Why-not: 値ごとにコンポーネントを置かない。MC-10 では 44 behaviour / 最大 176 request/s になり、
    // 11 KB/s の予算と 10 request/s/object の目安に対して過剰だった。
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    public class FDMiDataSyncGroup : FDMiDataSync
    {
        // チャネルの量子化規則。wire 上の整数への写し方だけを決める。
        public const byte ScaleRawU = 0; // 整数そのまま（符号なし幅）
        public const byte ScaleBool = 1; // 0/1 を 1 bit
        public const byte ScaleUnit = 2; // 0..1 を 0..255
        public const byte ScaleSigned = 3; // -1..1 を -127..127（0 が厳密に 0）
        public const byte ScaleRange = 4; // min..max を 0..(2^width-1)
        public const byte ScaleRawS = 5; // 整数そのまま（符号付き幅）

        // Editor が焼くチャネル定義。U# は直列化可能クラスを持てないため並列配列にする。
        [HideInInspector] public string[] channelPaths = new string[0];
        [HideInInspector] public byte[] channelWidths = new byte[0]; // 1 / 8 / 16 / 32 [bit]
        [HideInInspector] public byte[] channelScales = new byte[0];
        [HideInInspector] public float[] channelMins = new float[0];
        [HideInInspector] public float[] channelMaxs = new float[0];

        [HideInInspector]
        [FDMiRegisterCallback(nameof(OnDataChanged))]
        public FDMiData[] channels = new FDMiData[0];

        // 同期する語。長さは Editor が全クライアント共通の prefab 値として焼く。
        [UdonSynced, HideInInspector] public uint[] words = new uint[1];

        // チャネルの語内配置。Editor の焼き値から Start で導く（同期しない）。
        [System.NonSerialized] public byte[] channelWords;
        [System.NonSerialized] public byte[] channelShifts;
        // 最後に同期済みの raw 値（受信または送信成功）。
        [System.NonSerialized] public uint[] lastValues;
        // ローカルで最後に観測した raw 値。同値の毎フレーム書き込みを無視するために持つ。
        [System.NonSerialized] public uint[] knownValues;
        // 送信待ちのチャネル。抑止した派生更新はここに載せない。
        [System.NonSerialized] public bool[] dirtyFlags;
        // 今回の OnDataChanged で実際に変化したチャネルの作業領域。
        [System.NonSerialized] public bool[] changedFlags;
        [System.NonSerialized] public bool initialized;
        [System.NonSerialized] public bool whenDeserializing;
        // 受信直後の更新サイクルを吸収するフレーム。値が届いた直後に他コンポーネントが
        // 書き戻す派生値を、ユーザー操作として送信しないため。
        [System.NonSerialized] public int suppressUntilFrame = -1;

        void Start()
        {
            EnsureLayout();
            if (!initialized)
                InitializeBaseline();
            // 後参加者の初回 Update で派生コンポーネントが prefab 既定値から作る値は吸収する。
            // 初回受信そのものは禁止しないため、Owner には適用しない。
            if (!Networking.IsOwner(gameObject) && suppressUntilFrame < Time.frameCount)
                suppressUntilFrame = Time.frameCount;
        }

        public void OnDataChanged()
        {
            if (whenDeserializing)
                return;
            EnsureLayout();
            if (!initialized)
                InitializeBaseline();

            if (Time.frameCount <= suppressUntilFrame)
            {
                AbsorbLocalValues();
                return;
            }

            int n = channels.Length;
            bool changed = false;
            for (int i = 0; i < n; i++)
            {
                if (!channels[i])
                {
                    changedFlags[i] = false;
                    continue;
                }
                uint raw = CurrentRaw(i);
                if (raw != knownValues[i])
                {
                    knownValues[i] = raw;
                    changedFlags[i] = true;
                    changed = true;
                }
                else
                {
                    changedFlags[i] = false;
                }
            }
            if (!changed)
                return;

            // 現 Owner が送信中なら、非 Owner のローカル更新は採用しない。
            // PBB の派生ドライバのように全クライアントが書く値で所有権を奪い合わないため。
            if (!Networking.IsOwner(gameObject) && !CanTakeOwnership())
                return;

            for (int i = 0; i < n; i++)
            {
                if (!changedFlags[i])
                    continue;
                dirtyFlags[i] = knownValues[i] != lastValues[i];
            }
            TrySerialize();
        }

        public override void OnPreSerialization()
        {
            EnsureLayout();
            if (!initialized)
                InitializeBaseline();
            PackDirty();
        }

        public override void OnDeserialization()
        {
            EnsureLayout();
            MarkReceived();
            Unpack();
        }

        protected override bool CanSerialize()
        {
            if (dirtyFlags == null)
                return false;
            for (int i = 0; i < dirtyFlags.Length; i++)
                if (dirtyFlags[i])
                    return true;
            return false;
        }

        protected override void OnSerializationFailed()
        {
            // OnPreSerialization が words に書いた未送信値を同期済み値へ戻す。
            // 次の送信で、別チャネルの古いローカル値まで一緒に送られるのを防ぐ。
            RestoreWordsToSynced();
        }

        protected override void OnOwnershipLost()
        {
            if (dirtyFlags != null)
                for (int i = 0; i < dirtyFlags.Length; i++)
                    dirtyFlags[i] = false;
            RestoreWordsToSynced();
        }

        protected override void OnSerializationSucceeded()
        {
            EnsureLayout();
            if (!initialized)
                return;
            int n = channels.Length;
            for (int i = 0; i < n; i++)
            {
                if (!channels[i])
                {
                    dirtyFlags[i] = false;
                    continue;
                }
                uint synced = ReadWordBits(i);
                lastValues[i] = synced;
                if (dirtyFlags[i] && CurrentRaw(i) == synced)
                    dirtyFlags[i] = false;
            }
        }

        /// <summary>
        /// チャネル幅の列から必要な語数を返す。Editor の焼きと Runtime のレイアウトで同じ規則を使う。
        /// </summary>
        public static int ComputeWordCount(byte[] widths)
        {
            return ComputeLayout(widths, null, null);
        }

        /// <summary>
        /// チャネル幅の列から語内配置を導く。8bit は byte、16bit は 2byte、32bit は 4byte 境界に揃え、
        /// チャネルが語をまたがないようにする。wordIndex / shifts が null なら計算だけ行う。
        /// </summary>
        public static int ComputeLayout(byte[] widths, byte[] wordIndex, byte[] shifts)
        {
            int cursor = 0;
            for (int i = 0; i < widths.Length; i++)
            {
                int w = widths[i];
                int align = w < 8 ? 1 : w;
                cursor = (cursor + align - 1) / align * align;
                if (wordIndex != null)
                    wordIndex[i] = (byte)(cursor >> 5);
                if (shifts != null)
                    shifts[i] = (byte)(cursor & 31);
                cursor += w;
            }
            int count = (cursor + 31) / 32;
            return count < 1 ? 1 : count;
        }

        void EnsureLayout()
        {
            int n = channels.Length;
            if (
                channelWords != null
                && channelWords.Length == n
                && channelShifts != null
                && channelShifts.Length == n
                && lastValues != null
                && lastValues.Length == n
                && knownValues != null
                && knownValues.Length == n
                && dirtyFlags != null
                && dirtyFlags.Length == n
                && changedFlags != null
                && changedFlags.Length == n
            )
                return;

            channelWords = new byte[n];
            channelShifts = new byte[n];
            lastValues = new uint[n];
            knownValues = new uint[n];
            dirtyFlags = new bool[n];
            changedFlags = new bool[n];
            ComputeLayout(channelWidths, channelWords, channelShifts);
            initialized = false;
        }

        void InitializeBaseline()
        {
            EnsureLayout();
            if (initialized)
                return;

            for (int w = 0; w < words.Length; w++)
                words[w] = 0u;

            int n = channels.Length;
            for (int i = 0; i < n; i++)
            {
                if (!channels[i])
                {
                    lastValues[i] = 0u;
                    knownValues[i] = 0u;
                    dirtyFlags[i] = false;
                    changedFlags[i] = false;
                    continue;
                }
                uint raw = CurrentRaw(i);
                lastValues[i] = raw;
                knownValues[i] = raw;
                dirtyFlags[i] = false;
                changedFlags[i] = false;
                WriteWordBits(i, raw);
            }
            initialized = true;
        }

        uint CurrentRaw(int i)
        {
            return Mask(Encode(i), channelWidths[i]);
        }

        uint ReadWordBits(int i)
        {
            return Mask(words[channelWords[i]] >> channelShifts[i], channelWidths[i]);
        }

        void WriteWordBits(int i, uint raw)
        {
            int width = channelWidths[i];
            uint mask = MaxCode(width);
            int shift = channelShifts[i];
            int w = channelWords[i];
            uint shiftedMask = mask << shift;
            words[w] = (words[w] & (0xFFFFFFFFu ^ shiftedMask)) | ((raw & mask) << shift);
        }

        void AbsorbLocalValues()
        {
            if (!initialized || knownValues == null)
                return;
            int n = channels.Length;
            for (int i = 0; i < n; i++)
            {
                if (!channels[i])
                    continue;
                knownValues[i] = CurrentRaw(i);
            }
        }

        void PackDirty()
        {
            int n = channels.Length;
            for (int i = 0; i < n; i++)
            {
                if (!channels[i])
                {
                    dirtyFlags[i] = false;
                    continue;
                }
                if (!dirtyFlags[i])
                    continue;
                WriteWordBits(i, CurrentRaw(i));
            }
        }

        void RestoreWordsToSynced()
        {
            if (!initialized || lastValues == null || channelWords == null)
                return;
            int n = channels.Length;
            for (int i = 0; i < n; i++)
            {
                if (!channels[i])
                    continue;
                WriteWordBits(i, lastValues[i]);
            }
        }

        void Unpack()
        {
            whenDeserializing = true;
            // 受信直後の更新サイクルで他コンポーネントが書き戻す値を吸収する。
            suppressUntilFrame = Time.frameCount + 1;
            int n = channels.Length;
            for (int i = 0; i < n; i++)
            {
                if (!channels[i])
                    continue;

                uint raw = ReadWordBits(i);
                // 送信待ちのローカル変更は、旧 Owner から遅れて届いたパケットで潰さない。
                if (initialized && dirtyFlags[i])
                {
                    uint local = CurrentRaw(i);
                    lastValues[i] = raw;
                    knownValues[i] = local;
                    if (local == raw)
                        dirtyFlags[i] = false;
                    continue;
                }

                lastValues[i] = raw;
                if (initialized && raw == knownValues[i])
                    continue;

                knownValues[i] = raw;
                Apply(i, raw);
            }
            initialized = true;
            whenDeserializing = false;
            AbsorbLocalValues();
        }

        uint Encode(int i)
        {
            return EncodeValue(
                channels[i].GetFloat(),
                channelScales[i],
                channelWidths[i],
                channelMins[i],
                channelMaxs[i]
            );
        }

        void Apply(int i, uint raw)
        {
            byte scale = channelScales[i];
            int width = channelWidths[i];

            if (scale == ScaleBool)
            {
                channels[i].Set(raw != 0 ? 1 : 0);
                return;
            }

            if (scale == ScaleRawU)
            {
                channels[i].Set(FromBits(raw, width));
                return;
            }

            if (scale == ScaleRawS)
            {
                channels[i].Set(SignExtend(raw, width));
                return;
            }

            channels[i].Set(DecodeValue(raw, scale, width, channelMins[i], channelMaxs[i]));
        }

        /// <summary>
        /// 量子化の唯一の実装。float の値を wire の整数へ写す。
        /// </summary>
        public static uint EncodeValue(float value, byte scale, int width, float min, float max)
        {
            if (scale == ScaleBool)
                return value >= 0.5f ? 1u : 0u;

            if (scale == ScaleRawU || scale == ScaleRawS)
                return ToBits(Mathf.RoundToInt(value), width);

            if (scale == ScaleUnit)
                return (uint)Mathf.RoundToInt(Mathf.Clamp(value, 0f, 1f) * 255f);

            if (scale == ScaleSigned)
                return ToBits(Mathf.RoundToInt(Mathf.Clamp(value, -1f, 1f) * 127f), width);

            float clamped = Mathf.Clamp(value, min, max);
            return (uint)Mathf.RoundToInt((clamped - min) / (max - min) * (float)MaxCode(width));
        }

        /// <summary>
        /// wire の整数を float へ戻す。Raw 系は呼び出し側が整数として扱う。
        /// </summary>
        public static float DecodeValue(uint raw, byte scale, int width, float min, float max)
        {
            if (scale == ScaleUnit)
                return raw / 255f;

            if (scale == ScaleSigned)
                return SignExtend(raw, width) / 127f;

            return min + (max - min) * (raw / (float)MaxCode(width));
        }

        /// <summary>
        /// width ビットの符号付き整数へ符号拡張する。width 32 はビット列をそのまま int として読む。
        /// </summary>
        public static int SignExtend(uint raw, int width)
        {
            if (width >= 32)
                return FromBits(raw, 32);
            int shift = 32 - width;
            return ((int)raw << shift) >> shift;
        }

        /// <summary>
        /// int の下位 width bit を uint に写す。
        /// Why-not: (uint)負値 を書かない。Udon の int→uint 変換は Convert.ToUInt32 に落ち、
        /// 負値で例外を投げて UdonBehaviour が停止する（C# の unchecked キャストと違う）。
        /// マスクして非負にしてから変換すれば 2 の補数のビット列は同じになる。
        /// </summary>
        public static uint ToBits(int value, int width)
        {
            if (width >= 32)
                return value >= 0 ? (uint)value : ((uint)(value & 0x7FFFFFFF) | 0x80000000u);
            return (uint)(value & ((1 << width) - 1));
        }

        /// <summary>
        /// uint の下位 width bit を int として読む。32bit で最上位 bit が立つ場合は符号付きとして解釈する。
        /// </summary>
        public static int FromBits(uint raw, int width)
        {
            if (width < 32 || raw <= 0x7FFFFFFFu)
                return (int)raw;
            return (int)(raw & 0x7FFFFFFFu) | int.MinValue;
        }

        static uint MaxCode(int width)
        {
            if (width >= 32)
                return 0xFFFFFFFFu;
            return (1u << width) - 1u;
        }

        public static uint Mask(uint value, int width)
        {
            if (width >= 32)
                return value;
            return value & ((1u << width) - 1u);
        }
    }
}
