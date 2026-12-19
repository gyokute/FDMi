using System;
using System.Linq;
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

namespace FDMi.core
{
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class FDMiData : UdonSharpBehaviour
    {
        [HideInInspector]
        public UdonSharpBehaviour[] callbackBehaviour;

        [HideInInspector]
        public string[] callbackFunction;

        // Editor が解決時に焼く同期グループへの直接リンク。
        // Why-not: 一般コールバック経由にしない。Setter の同期入口を TriggerCallbacks の登録順から独立させるため。
        [HideInInspector]
        public FDMiDataSyncGroup syncGroup;

        /// <summary>
        /// 登録されたコールバックを呼び出す。
        /// </summary>
        public void TriggerCallbacks()
        {
            for (int i = 0; i < callbackBehaviour.Length; i++)
                if (callbackBehaviour[i])
                    callbackBehaviour[i].SendCustomEvent(callbackFunction[i]);
        }

        protected void NotifySyncGroup()
        {
            if (syncGroup)
                syncGroup.NotifyExternalSet();
        }

        protected void NotifyAndTriggerCallbacks()
        {
            NotifySyncGroup();
            TriggerCallbacks();
        }

        // set primitive types
        public virtual void Set(float i) => NotifyAndTriggerCallbacks();

        public virtual void Set(int i) => NotifyAndTriggerCallbacks();

        public virtual void Set(uint i) => NotifyAndTriggerCallbacks();

        public virtual void Set(short i) => NotifyAndTriggerCallbacks();

        public virtual void Set(ushort i) => NotifyAndTriggerCallbacks();

        public virtual void Set(sbyte i) => NotifyAndTriggerCallbacks();

        public virtual void Set(byte i) => NotifyAndTriggerCallbacks();

        public virtual void Set(String i) => NotifyAndTriggerCallbacks();

        public virtual void Set(Vector3 i) => NotifyAndTriggerCallbacks();

        public virtual void Set(Quaternion i) => NotifyAndTriggerCallbacks();

        // set primitive types from sync group without notifying the group
        public virtual void SetFromSyncGroup(float i) => TriggerCallbacks();

        public virtual void SetFromSyncGroup(int i) => TriggerCallbacks();

        // get primitive types
        public virtual float GetFloat() => 0f;

        public virtual int GetInt() => 0;

        public virtual uint GetUInt() => 0;

        public virtual short GetShort() => 0;

        public virtual ushort GetUShort() => 0;

        public virtual sbyte GetSByte() => 0;

        public virtual byte GetByte() => 0;

        public virtual String GetString() => "";

        public virtual Vector3 GetVector3() => Vector3.zero;

        public virtual Quaternion GetQuaternion() => Quaternion.identity;
    }
}
