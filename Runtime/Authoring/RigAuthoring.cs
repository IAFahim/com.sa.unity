using System.Collections.Generic;
using UnityEngine;

namespace SA
{
    public enum Engine { Gpu, Cpu }

    [System.Serializable]
    public struct ClipSettings
    {
        public AnimationClip Clip;
        public string Name;
        public bool InPlace;
        public bool DisableFootIK;
        [Tooltip("Unity's Foot IK tick: the feet of a humanoid clip reach the foot goals stored in the clip, as an Animator state with Foot IK ticked plays it. A clip without settings here takes the tick from the controller states that play it.")]
        public bool ApplyFootIK;
        [Tooltip("Play this clip reflected left to right, a right-hand stab as a left-hand one. PlayOptions.WithMirror flips it at runtime.")]
        public bool Mirror;
    }

    [DisallowMultipleComponent]
    public class RigAuthoring : MonoBehaviour
    {
        internal const float DefaultSampleRate = 30f;

        public List<AnimationClip> Clips = new List<AnimationClip>();
        public bool DiscoverClips = true;
        [Tooltip("Drop animation models, controllers, clips or folders here. Humanoid packs use this character's Avatar.")]
        public List<Object> AnimationLibraries = new List<Object>();
        public bool InPlace;
        public List<ClipSettings> ClipOptions = new List<ClipSettings>();
        public Transform MotionBone;
        public List<AvatarMask> Masks = new List<AvatarMask>();
        public List<Transform> ExtraBones = new List<Transform>();
        [Tooltip("Baked samples per second. 0 uses each clip's own rate, doubled up to 4x for a clip whose playback between samples would otherwise miss Unity's by more than 0.05 deg or 0.5 mm.")]
        public float SampleRate = DefaultSampleRate;
        public Engine Engine = Engine.Gpu;
        public AnimationClip Autoplay;
        public float TimeScale = 1f;
        [Tooltip("Smooth clip switches by decaying the old pose into the new clip (inertialization) instead of cross-fading. The new clip plays at full speed from the switch. A decay of about 1.9 times a Unity cross-fade's length moves about as fast as that cross-fade.")]
        public bool Inertialize;
        public bool FootIK;

        void Reset() => SampleRate = DefaultSampleRate;

        public bool IsInPlace(AnimationClip clip)
        {
            foreach (var option in ClipOptions)
                if (option.Clip == clip)
                    return option.InPlace;
            return InPlace;
        }

        public bool UsesFootIK(AnimationClip clip)
        {
            foreach (var option in ClipOptions)
                if (option.Clip == clip)
                    return !option.DisableFootIK;
            return true;
        }

        public bool AppliesFootIK(AnimationClip clip, bool controllerTick)
        {
            foreach (var option in ClipOptions)
                if (option.Clip == clip)
                    return option.ApplyFootIK;
            return controllerTick;
        }

        public bool IsMirrored(AnimationClip clip)
        {
            foreach (var option in ClipOptions)
                if (option.Clip == clip)
                    return option.Mirror;
            return false;
        }
    }
}
