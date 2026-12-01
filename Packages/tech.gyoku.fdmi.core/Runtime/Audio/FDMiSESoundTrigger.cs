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

        public void OnChange()
        {
            if (turnOnCurve.Evaluate(Value.GetFloat()) > 0.5f)
            {
                if (!sound.gameObject.activeSelf)
                    sound.gameObject.SetActive(true);
                if (!sound.isPlaying || overridePlaying)
                {
                    sound.Play();
                }
            }
            else
            {
                if (sound.isPlaying)
                    sound.Stop();
            }
        }
    }
}
