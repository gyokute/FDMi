using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

namespace FDMi.core
{
    public class FDMiEngineSound : FDMiBehaviour
    {
        [SerializeField]
        AudioSource sound;

        [Tooltip("音量の解決パス")]
        public string volumePath = "";

        [FDMiDataPath(nameof(volumePath))]
        public FDMiFloat SoundVolume;

        [Tooltip("ピッチの解決パス")]
        public string pitchPath = "";

        [FDMiDataPath(nameof(pitchPath))]
        public FDMiFloat SoundPitch;

        [SerializeField]
        AnimationCurve gainCurve;

        [SerializeField]
        AnimationCurve pitchCurve;

        [SerializeField]
        bool useDopplerEffect;

        float[] vol;
        float[] pitch;
        VRCPlayerApi local;

        void Start()
        {
            vol = SoundVolume.data;
            pitch = SoundPitch.data;
        }

        public override void OnPlayerJoined(VRCPlayerApi player)
        {
            if (player.isLocal)
                local = player;
        }

        Vector3 movingVec;
        Vector3 prevPos;
        float relativeSpeed;
        float relativeSpeedLPF;
        float dopplerPitch = 1f;

        void Update()
        {
            if (local != null)
            {
                movingVec = (transform.position - local.GetPosition() - prevPos) / Time.deltaTime;
                relativeSpeed = Mathf.Max(Vector3.Dot(movingVec, prevPos.normalized), -255f);
                prevPos = transform.position - local.GetPosition();

                if (useDopplerEffect)
                {
                    float a = Time.deltaTime / (Time.deltaTime + 0.1592f);
                    relativeSpeedLPF = Mathf.Lerp(relativeSpeedLPF, relativeSpeed, a);
                    dopplerPitch = 340f / (340f + relativeSpeedLPF);
                }
            }
            sound.volume = gainCurve.Evaluate(vol[0]);
            sound.pitch = pitchCurve.Evaluate(pitch[0]) * dopplerPitch;
        }
    }
}
