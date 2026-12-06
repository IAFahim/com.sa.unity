using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

[assembly: TypeForwardedTo(typeof(SA.IRigClipSource))]

namespace SA
{
    public interface IMotionClips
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
