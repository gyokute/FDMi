using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

namespace FDMi.core
{
    public class FDMiSESoundTrigger : FDMiBehaviour
    {
        [Tooltip("入力データの解決パス。名前空間の区切りは /")]
        public string valuePath;

        [FDMiDataPath(nameof(valuePath)), FDMiRegisterCallback(nameof(OnChange))]
        public FDMiData Value;

        [SerializeField]
        AudioSource sound;

        [SerializeField]
        AnimationCurve turnOnCurve;

        [SerializeField]
        private bool overridePlaying;

        private bool playedLatch = false;
        private float lastValue = 0f;

        public void OnChange()
        {
            float currentValue = Value.GetFloat();
            if (turnOnCurve.Evaluate(currentValue) > 0.5f)
            {
                if (playedLatch && currentValue == lastValue && !overridePlaying)
                    return;

                if (!sound.gameObject.activeSelf)
                    sound.gameObject.SetActive(true);

                if (!sound.isPlaying || overridePlaying)
                {
                    sound.Play();
                    lastValue = currentValue;
                    playedLatch = true;
                }
            }
            else
            {
                playedLatch = false;
                if (sound.isPlaying)
                    sound.Stop();
            }
        }
    }
}
