using Unity.Mathematics;

namespace SA
{
    public static class PoseAlgebra
    {
        public static quaternion Align(quaternion q, quaternion reference) =>
            math.dot(q.value, reference.value) < 0f ? new quaternion(-q.value) : q;

        public static quaternion Nlerp(quaternion a, quaternion b, float x) =>
            math.normalizesafe(new quaternion(math.lerp(a.value, Align(b, a).value, x)), quaternion.identity);

        public static BonePose Lerp(in BonePose a, in BonePose b, float x) => new BonePose
        {
            Position = math.lerp(a.Position, b.Position, x),
            Rotation = Nlerp(a.Rotation, b.Rotation, x),
            Scale = math.lerp(a.Scale, b.Scale, x)
        };

        public static BonePose Hermite(in BonePose a, in BonePose b, in BoneTangent tangent, float x)
        {
            var x2 = x * x;
            var x3 = x2 * x;
            var h00 = 2f * x3 - 3f * x2 + 1f;
            var h10 = x3 - 2f * x2 + x;
            var h01 = 3f * x2 - 2f * x3;
            var h11 = x3 - x2;
            var side = math.dot(a.Rotation.value, b.Rotation.value) < 0f ? -1f : 1f;
            var rotation = h00 * a.Rotation.value + h10 * new float4(tangent.RotationOut) + side * (h01 * b.Rotation.value + h11 * new float4(tangent.RotationIn));
            return new BonePose
            {
                Position = h00 * a.Position + h10 * new float3(tangent.PositionOut) + h01 * b.Position + h11 * new float3(tangent.PositionIn),
                Rotation = math.normalizesafe(new quaternion(rotation), quaternion.identity),
                Scale = h00 * a.Scale + h10 * new float3(tangent.ScaleOut) + h01 * b.Scale + h11 * new float3(tangent.ScaleIn)
            };
        }

        public static BonePose Delta(in BonePose pose, in BonePose reference) => new BonePose
        {
            Position = pose.Position - reference.Position,
            Rotation = math.normalizesafe(math.mul(math.conjugate(reference.Rotation), pose.Rotation), quaternion.identity),
            Scale = pose.Scale - reference.Scale
        };

        public static BonePose Accumulate(in BonePose pose, in BonePose delta, float weight) => new BonePose
        {
            Position = pose.Position + weight * delta.Position,
            Rotation = math.normalizesafe(math.mul(pose.Rotation, Nlerp(quaternion.identity, delta.Rotation, weight)), quaternion.identity),
            Scale = pose.Scale + weight * delta.Scale
        };

        public static BonePose Offset(in BonePose pose, in BonePose offset) => new BonePose
        {
            Position = pose.Position + offset.Position,
            Rotation = math.normalizesafe(math.mul(offset.Rotation, pose.Rotation), quaternion.identity),
            Scale = math.all(pose.Scale > 0f) ? pose.Scale * offset.Scale : pose.Scale
        };

        public static PoseSum Add(in PoseSum sum, in BonePose pose, float weight) =>
            Add(sum, pose, weight, sum.Weight > 0f ? sum.Rotation : pose.Rotation.value);

        internal static PoseSum Add(in PoseSum sum, in BonePose pose, float weight, float4 anchor)
        {
            var rotation = math.dot(pose.Rotation.value, anchor) < 0f ? -pose.Rotation.value : pose.Rotation.value;
            return new PoseSum
            {
                Position = sum.Position + weight * pose.Position,
                Rotation = sum.Rotation + weight * rotation,
                Scale = sum.Scale + weight * pose.Scale,
                Weight = sum.Weight + weight
            };
        }

        public static BonePose Mean(in PoseSum sum)
        {
            var inverse = sum.Weight > 0f ? 1f / sum.Weight : 0f;
            return new BonePose
            {
                Position = sum.Position * inverse,
                Rotation = math.normalizesafe(new quaternion(sum.Rotation), quaternion.identity),
                Scale = sum.Scale * inverse
            };
        }

        public static float3x3 Linear(in BonePose pose) => math.mul(new float3x3(pose.Rotation), float3x3.Scale(pose.Scale));

        public static float3x4 Affine(in BonePose pose)
        {
            var rotation = new float3x3(pose.Rotation);
            return new float3x4(rotation.c0 * pose.Scale.x, rotation.c1 * pose.Scale.y, rotation.c2 * pose.Scale.z, pose.Position);
        }

        public static float3x4 Mul(in float3x4 a, in float3x4 b)
        {
            var linear = new float3x3(a.c0, a.c1, a.c2);
            return new float3x4(math.mul(linear, b.c0), math.mul(linear, b.c1), math.mul(linear, b.c2), math.mul(linear, b.c3) + a.c3);
        }

        public static float3x4 Affine(in float4x4 m) => new float3x4(m.c0.xyz, m.c1.xyz, m.c2.xyz, m.c3.xyz);
    }
}
