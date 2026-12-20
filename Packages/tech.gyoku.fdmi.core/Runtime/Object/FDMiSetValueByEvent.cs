using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

namespace FDMi.core
{
    public class FDMiSetValueByEvent : FDMiBehaviour
    {
        [Tooltip("入力データの解決パス。名前空間の区切りは /")]
        public string ValuePath = "~/Input/Value";

        [FDMiDataPath(nameof(ValuePath))]
        [Tooltip("書き込む入力")]
        public FDMiData Value;

        [Tooltip("イベントを受け取ったときに書き込む値")]
        public float setValue = 1f;

        public void OnClick()
        {
            Value.Set(setValue);
        }
    }
}
