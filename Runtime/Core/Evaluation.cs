using System;
using Unity.Mathematics;

namespace SA
{
    public static class Evaluation
    {
        public static bool Contributes(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<MaskAsset> masks, in ClipState state) =>
            state.Clip.Index < clips.Length && !state.Mask.IsNone && state.Mask.Index < masks.Length && state.Weight * state.Fade > 0f &&
            clips[state.Clip.Index].Value.IsCreated && masks[state.Mask.Index].Value.IsCreated &&
            clips[state.Clip.Index].Value.Value.RigId == rig.Id && masks[state.Mask.Index].Value.Value.RigId == rig.Id;

        public static float Weight(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<MaskAsset> masks, in ClipState state, int bone) =>
            Contributes(ref rig, clips, masks, state) ? state.Weight * state.Fade * masks[state.Mask.Index].Value.Value.Weights[bone] : 0f;

        public static bool Mirrored(ReadOnlySpan<ClipAsset> clips, in ClipState state) => state.Mirror != clips[state.Clip.Index].Mirror;

        public static BonePose Sample(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, in ClipState state, int bone)
        {
            ref var clip = ref clips[state.Clip.Index].Value.Value;
            var frame = Sampling.Frame(state.Phase, state.Wrap, clip.FrameCount);
            var source = Mirrored(clips, state) ? Mirroring.Source(ref rig, bone) : -1;
            return source < 0
                ? Sampling.At(ref clip, rig.Bones.Length, bone, frame)
                : Mirroring.Apply(rig.Mirror[bone], Sampling.At(ref clip, rig.Bones.Length, source, frame));
        }

        public static BonePose Reference(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, in ClipState state, int bone)
        {
            ref var clip = ref clips[state.Clip.Index].Value.Value;
            var source = Mirrored(clips, state) ? Mirroring.Source(ref rig, bone) : -1;
            return source < 0 ? clip.Reference[bone] : Mirroring.Apply(rig.Mirror[bone], clip.Reference[source]);
        }

        public static bool NextLayer(ReadOnlySpan<ClipState> states, int after, out int layer)
        {
            layer = int.MaxValue;
            for (var i = 0; i < states.Length; i++)
                if (states[i].Layer > after && states[i].Layer < layer)
                    layer = states[i].Layer;
            return layer != int.MaxValue;
        }

        internal static void OrderByLayer(ReadOnlySpan<ClipState> states, Span<int> order)
        {
            for (var i = 0; i < states.Length; i++)
            {
                var at = i;
                while (at > 0 && Before(states[i], states[order[at - 1]]))
                {
                    order[at] = order[at - 1];
                    at--;
                }
                order[at] = i;
            }
        }

        static bool Before(in ClipState a, in ClipState b)
        {
            if (a.Layer != b.Layer)
                return a.Layer < b.Layer;
            if (a.Mode != ClipMode.Override || b.Mode != ClipMode.Override)
                return a.Mode == ClipMode.Override;
            if (a.Clip.Index != b.Clip.Index)
                return a.Clip.Index < b.Clip.Index;
            if (a.Mask.Index != b.Mask.Index)
                return a.Mask.Index < b.Mask.Index;
            if (a.Mirror != b.Mirror)
                return !a.Mirror;
            if (a.Wrap != b.Wrap)
                return a.Wrap < b.Wrap;
            var aPhase = math.asuint(a.Phase);
            var bPhase = math.asuint(b.Phase);
            if (aPhase != bPhase)
                return aPhase < bPhase;
            return math.asuint(a.Weight * a.Fade) < math.asuint(b.Weight * b.Fade);
        }

        public static BonePose Bone(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<MaskAsset> masks, ReadOnlySpan<ClipState> states, int bone)
        {
            Span<int> order = stackalloc int[states.Length];
            OrderByLayer(states, order);
            return Bone(ref rig, clips, masks, states, order, bone);
        }

        internal static BonePose Bone(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<MaskAsset> masks, ReadOnlySpan<ClipState> states,
            ReadOnlySpan<int> order, int bone)
        {
            var pose = rig.Bones[bone].Rest;
            for (var first = 0; first < order.Length;)
            {
                var layer = states[order[first]].Layer;
                var afterOverrides = first;
                var anchor = -1;
                var largest = 0f;
                for (; afterOverrides < order.Length; afterOverrides++)
                {
                    var index = order[afterOverrides];
                    var state = states[index];
                    if (state.Layer != layer || state.Mode != ClipMode.Override)
                        break;
                    var weight = Weight(ref rig, clips, masks, state, bone);
                    if (weight > largest)
                    {
                        largest = weight;
                        anchor = index;
                    }
                }
                if (anchor >= 0)
                    pose = BlendOverrides(ref rig, clips, masks, states, order.Slice(first, afterOverrides - first), bone, anchor, pose);

                first = afterOverrides;
                for (; first < order.Length; first++)
                {
                    var state = states[order[first]];
                    if (state.Layer != layer)
                        break;
                    if (state.Mode != ClipMode.Additive)
                        continue;
                    var weight = Weight(ref rig, clips, masks, state, bone);
                    if (weight > 0f)
                        pose = PoseAlgebra.Accumulate(pose, PoseAlgebra.Delta(Sample(ref rig, clips, state, bone), Reference(ref rig, clips, state, bone)), weight);
                }
            }
            return pose;
        }

        static BonePose BlendOverrides(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<MaskAsset> masks, ReadOnlySpan<ClipState> states,
            ReadOnlySpan<int> order, int bone, int anchorIndex, in BonePose pose)
        {
            var anchor = Sample(ref rig, clips, states[anchorIndex], bone);
            var sum = default(PoseSum);
            for (var i = 0; i < order.Length; i++)
            {
                var index = order[i];
                var state = states[index];
                var weight = Weight(ref rig, clips, masks, state, bone);
                if (weight > 0f)
                {
                    var sample = index == anchorIndex ? anchor : Sample(ref rig, clips, state, bone);
                    sum = PoseAlgebra.Add(sum, sample, weight, anchor.Rotation.value);
                }
            }
            return PoseAlgebra.Lerp(pose, PoseAlgebra.Mean(sum), math.min(1f, sum.Weight));
        }
    }
}
