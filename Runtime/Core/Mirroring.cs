using System;
using Unity.Mathematics;

namespace SA
{
    public static class Mirroring
    {
        public static quaternion Reflect(quaternion q) => new quaternion(q.value.x, -q.value.y, -q.value.z, q.value.w);

        public static BonePose Apply(in BoneMirror mirror, in BonePose source) => new BonePose
        {
            Position = math.mul(mirror.Before, new float3(-source.Position.x, source.Position.y, source.Position.z)),
            Rotation = math.normalizesafe(math.mul(mirror.Before, math.mul(Reflect(source.Rotation), mirror.After))),
            Scale = source.Scale
        };

        public static int Source(ref RigBlob rig, int bone) => bone < rig.Mirror.Length ? rig.Mirror[bone].Source : -1;

        public static quaternion Flip(int axis) => axis switch
        {
            1 => new quaternion(0f, 0f, 1f, 0f),
            2 => new quaternion(0f, 1f, 0f, 0f),
            _ => quaternion.identity
        };

        public static void Build(ReadOnlySpan<int> parents, ReadOnlySpan<BonePose> rests, ReadOnlySpan<quaternion> frames, ReadOnlySpan<int> partners, Span<BoneMirror> output, ReadOnlySpan<int> flatAxes = default)
        {
            var count = parents.Length;
            var model = new quaternion[count];
            var correction = new quaternion[count];
            var mirrored = new bool[count];
            for (var b = 0; b < count; b++)
            {
                var parent = parents[b];
                model[b] = math.mul(parent >= 0 && parent < b ? model[parent] : frames[b], rests[b].Rotation);
            }
            for (var b = 0; b < count; b++)
            {
                var parent = parents[b];
                var partner = partners[b];
                var symmetric = partner >= 0 && partner < count && partners[partner] == b;
                if (symmetric)
                    symmetric = parent < 0
                        ? parents[partner] < 0
                        : parent < b && mirrored[parent] && partners[parent] == parents[partner];
                mirrored[b] = symmetric;
                if (!symmetric)
                {
                    output[b] = new BoneMirror { Source = -1, Before = quaternion.identity, After = quaternion.identity };
                    continue;
                }
                correction[b] = partner == b && b < flatAxes.Length && flatAxes[b] >= 0
                    ? Flip(flatAxes[b])
                    : math.normalizesafe(math.mul(math.inverse(Reflect(model[partner])), model[b]));
                output[b] = new BoneMirror
                {
                    Source = partner,
                    Before = math.normalizesafe(parent < 0 ? math.mul(math.inverse(frames[b]), Reflect(frames[partner])) : math.inverse(correction[parent])),
                    After = correction[b]
                };
            }
        }
    }
}
