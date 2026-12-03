using System;
using SA.Motion.Inertialization;
using SA.Motion.Unity;
using Unity.Entities;
using Unity.Mathematics;
using MotionPose = SA.Motion.Numerics.Pose;

namespace SA
{
    public static class Inertial
    {
        public static MotionPose ToMotion(in BonePose pose) => new MotionPose
        {
            Position = Conversions.ToMotion(pose.Position),
            Rotation = Conversions.ToMotion(pose.Rotation),
            Scale = Conversions.ToMotion(pose.Scale)
        };

        public static BonePose ToBone(in MotionPose pose) => new BonePose
        {
            Position = Conversions.ToUnity(pose.Position),
            Rotation = Conversions.ToUnity(pose.Rotation),
            Scale = Conversions.ToUnity(pose.Scale)
        };

        public static bool Blending(in BoneTransition bone) => bone.Elapsed < Length(bone.Offset);

        public static float Length(in PoseTransition offset) =>
            math.max(offset.Position.Decay.Duration, math.max(offset.Rotation.Decay.Duration, offset.LogScale.Decay.Duration));

        public static BonePose Step(ref BoneTransition bone, in BonePose destination, bool begin, float seconds, float deltaTime) =>
            Step(ref bone, destination, begin, seconds, deltaTime, float3x3.identity, float3x3.identity);

        public static BonePose Step(ref BoneTransition bone, in BonePose destination, bool begin, float seconds, float deltaTime, in float3x3 parentAtSwitch, in float3x3 parentNow)
        {
            var target = ToMotion(destination);
            if (begin)
            {
                bone.Offset = PoseTransition.Create(bone.History, target, seconds);
                bone.Elapsed = 0f;
                bone.Frame = parentAtSwitch;
            }
            var length = Length(bone.Offset);
            if (bone.Elapsed >= length)
            {
                Observe(ref bone, destination, deltaTime);
                return destination;
            }
            bone.Elapsed = math.min(bone.Elapsed + deltaTime, length);
            var output = ToBone(PoseTransition.Apply(ref bone.Offset, target, bone.Elapsed));
            output.Position = destination.Position + IntoParent(parentNow, math.mul(Frame(bone.Frame), output.Position - destination.Position));
            bone.History.Capture(ToMotion(output), deltaTime);
            return output;
        }

        public static bool Advance(ref GpuBoneTransition bone, float deltaTime)
        {
            var length = Length(bone.Offset);
            if (bone.Elapsed >= length)
            {
                bone.Added = BonePose.Identity;
                return false;
            }
            bone.Elapsed = math.min(bone.Elapsed + deltaTime, length);
            bone.Added = ToBone(PoseTransition.Apply(ref bone.Offset, MotionPose.Identity, bone.Elapsed));
            bone.Added.Position = math.mul(Frame(bone.Frame), bone.Added.Position);
            return bone.Elapsed < length;
        }

        public static BonePose Outgoing(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<MaskAsset> masks, ReadOnlySpan<ClipState> states, int bone, in BonePose offset, bool offsetLive) =>
            Outgoing(ref rig, clips, masks, states, bone, offset, offsetLive, float3x3.identity);

        public static BonePose Outgoing(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<MaskAsset> masks, ReadOnlySpan<ClipState> states, int bone, in BonePose offset, bool offsetLive, in float3x3 parent)
        {
            var pose = Evaluation.Bone(ref rig, clips, masks, states, bone);
            if (!offsetLive)
                return pose;
            var turned = PoseAlgebra.Offset(pose, new BonePose { Position = float3.zero, Rotation = offset.Rotation, Scale = offset.Scale });
            turned.Position = pose.Position + IntoParent(parent, offset.Position);
            return turned;
        }

        public static float3x3 Linear(in BoneTransition bone, in BonePose fallback)
        {
            var current = bone.History.Current;
            return bone.History.Count > 0 && current.Rotation.IsValidRotation ? PoseAlgebra.Linear(ToBone(current)) : PoseAlgebra.Linear(fallback);
        }

        static float3x3 Frame(in float3x3 frame) =>
            math.all(frame.c0 == 0f) && math.all(frame.c1 == 0f) && math.all(frame.c2 == 0f) ? float3x3.identity : frame;

        static float3 IntoParent(in float3x3 parent, float3 rigOffset)
        {
            if (!(math.abs(math.determinant(parent)) > 1e-12f))
                return rigOffset;
            var local = math.mul(math.inverse(parent), rigOffset);
            return math.all(math.isfinite(local)) ? local : rigOffset;
        }

        public static bool AnyPending(ReadOnlySpan<TransitionIntent> intents)
        {
            for (var i = 0; i < intents.Length; i++)
                if (intents[i].Pending)
                    return true;
            return false;
        }

        public static void Observe(ref BoneTransition bone, in BonePose output, float deltaTime) =>
            bone.History.Capture(ToMotion(output), deltaTime);

        public static bool Begins(ReadOnlySpan<TransitionIntent> intents, ReadOnlySpan<MaskAsset> masks, int bone, out float seconds)
        {
            seconds = 0f;
            var begins = false;
            for (var i = 0; i < intents.Length; i++)
            {
                var intent = intents[i];
                if (!intent.Pending || intent.Mask.Index >= masks.Length || !masks[intent.Mask.Index].Value.IsCreated)
                    continue;
                ref var weights = ref masks[intent.Mask.Index].Value.Value.Weights;
                if (bone >= weights.Length || !(weights[bone] > 0f))
                    continue;
                begins = true;
                seconds = math.max(seconds, intent.Seconds);
            }
            return begins;
        }

        public static void Consume(ref DynamicBuffer<TransitionIntent> intents)
        {
            for (var i = 0; i < intents.Length; i++)
                if (intents[i].Pending)
                {
                    var intent = intents[i];
                    intent.Pending = false;
                    intents[i] = intent;
                }
        }

        public static uint Membership(ReadOnlySpan<ClipId> clips, in PlayOptions options)
        {
            var hash = 2166136261u;
            hash = (hash ^ options.Layer) * 16777619u;
            hash = (hash ^ (uint)options.Mode) * 16777619u;
            hash = (hash ^ options.Mask.Index) * 16777619u;
            hash = (hash ^ (options.Mirror ? 1u : 0u)) * 16777619u;
            for (var i = 0; i < clips.Length; i++)
                hash = (hash ^ clips[i].Index) * 16777619u;
            return hash;
        }
    }
}
