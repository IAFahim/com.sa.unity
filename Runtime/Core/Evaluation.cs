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

        internal static int OrderOverrides(ReadOnlySpan<ClipState> states, Span<int> order)
        {
            var count = 0;
            for (var i = 0; i < states.Length; i++)
            {
                var state = states[i];
                if (state.Mode != ClipMode.Override)
                    continue;
                var at = count;
                while (at > 0 && Before(state, states[order[at - 1]]))
                {
                    order[at] = order[at - 1];
                    at--;
                }
                order[at] = i;
                count++;
            }
            return count;
        }

        static bool Before(in ClipState a, in ClipState b)
        {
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
            var count = OrderOverrides(states, order);
            return Bone(ref rig, clips, masks, states, order.Slice(0, count), bone);
        }

        internal static BonePose Bone(ref RigBlob rig, ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<MaskAsset> masks, ReadOnlySpan<ClipState> states,
            ReadOnlySpan<int> order, int bone)
        {
            var pose = rig.Bones[bone].Rest;
            var layer = -1;
            while (NextLayer(states, layer, out layer))
            {
                var sum = default(PoseSum);
                var anchor = float4.zero;
                for (var i = 0; i < order.Length; i++)
                {
                    var state = states[order[i]];
                    if (state.Layer != layer)
                        continue;
                    var weight = Weight(ref rig, clips, masks, state, bone);
                    if (weight <= 0f)
                        continue;
                    var sample = Sample(ref rig, clips, state, bone);
                    if (sum.Weight == 0f)
                        anchor = sample.Rotation.value;
                    sum = PoseAlgebra.Add(sum, sample, weight, anchor);
                }
                if (sum.Weight > 0f)
                    pose = PoseAlgebra.Lerp(pose, PoseAlgebra.Mean(sum), math.min(1f, sum.Weight));
                for (var i = 0; i < states.Length; i++)
                {
                    var state = states[i];
                    if (state.Layer != layer || state.Mode != ClipMode.Additive)
                        continue;
                    var weight = Weight(ref rig, clips, masks, state, bone);
                    if (weight > 0f)
                        pose = PoseAlgebra.Accumulate(pose, PoseAlgebra.Delta(Sample(ref rig, clips, state, bone), Reference(ref rig, clips, state, bone)), weight);
                }
            }
            return pose;
        }
    }
}
