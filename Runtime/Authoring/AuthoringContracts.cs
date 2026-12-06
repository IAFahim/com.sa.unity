using System.Collections.Generic;
using UnityEngine;

namespace SA
{
    public interface IMotionClips
    {
        void CollectClips(List<AnimationClip> clips);
    }

    public interface IRigClipSource
    {
        void CollectClips(List<AnimationClip> clips);
    }

    public interface ICpuPoseFeature
    {
    }

    public interface IFootIKSettings : ICpuPoseFeature
    {
    }
}
