using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace SA.Editor
{
    sealed class FootGoals : IDisposable
    {
        static readonly HumanBodyBones[] Legs =
        {
            HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot, HumanBodyBones.LeftToes,
            HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot, HumanBodyBones.RightToes,
        };

        PlayableGraph graph;
        readonly AnimationClipPlayable playable;
        readonly Transform[] bones;
        readonly Vector3[] positions;
        readonly Quaternion[] rotations;

        FootGoals(Animator animator, AnimationClip clip, Transform[] bones)
        {
            this.bones = bones;
            positions = new Vector3[bones.Length];
            rotations = new Quaternion[bones.Length];
            animator.runtimeAnimatorController = null;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.enabled = true;
            graph = PlayableGraph.Create("SA.FootGoals");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var output = AnimationPlayableOutput.Create(graph, "SA.FootGoals", animator);
            playable = AnimationClipPlayable.Create(graph, clip);
            playable.SetApplyFootIK(true);
            output.SetSourcePlayable(playable);
        }

        public static FootGoals Create(Animator animator, AnimationClip clip)
        {
            if (animator == null || animator.avatar == null || !animator.avatar.isHuman || clip == null || !clip.isHumanMotion || clip.legacy)
                return null;
            var bones = new Transform[Legs.Length];
            var count = 0;
            foreach (var leg in Legs)
            {
                var bone = animator.GetBoneTransform(leg);
                if (bone != null)
                    bones[count++] = bone;
            }
            Array.Resize(ref bones, count);
            return count > 0 ? new FootGoals(animator, clip, bones) : null;
        }

        public void Evaluate(float time)
        {
            playable.SetTime(time);
            graph.Evaluate(0f);
            for (var i = 0; i < bones.Length; i++)
            {
                positions[i] = bones[i].localPosition;
                rotations[i] = bones[i].localRotation;
            }
        }

        public void Apply()
        {
            for (var i = 0; i < bones.Length; i++)
                bones[i].SetLocalPositionAndRotation(positions[i], rotations[i]);
        }

        public void Dispose()
        {
            if (graph.IsValid())
                graph.Destroy();
        }
    }
}
