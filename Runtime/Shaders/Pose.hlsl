#ifndef SA_POSE_INCLUDED
#define SA_POSE_INCLUDED

struct BonePose
{
    float3 Position;
    float4 Rotation;
    float3 Scale;
};

struct Affine
{
    float4 C0;
    float4 C1;
    float4 C2;
    float4 C3;
};

float4 AlignRotation(float4 q, float4 reference)
{
    return dot(q, reference) < 0 ? -q : q;
}

float4 NormalizeRotation(float4 q)
{
    float lengthSquared = dot(q, q);
    return lengthSquared > 1e-30 ? q * rsqrt(lengthSquared) : float4(0, 0, 0, 1);
}

float4 NlerpRotation(float4 a, float4 b, float x)
{
    return NormalizeRotation(lerp(a, AlignRotation(b, a), x));
}

float4 MulRotation(float4 a, float4 b)
{
    return float4(a.w * b.xyz + b.w * a.xyz + cross(a.xyz, b.xyz), a.w * b.w - dot(a.xyz, b.xyz));
}

BonePose OffsetPose(BonePose pose, BonePose offset)
{
    BonePose result;
    result.Position = pose.Position + offset.Position;
    result.Rotation = NormalizeRotation(MulRotation(offset.Rotation, pose.Rotation));
    result.Scale = all(pose.Scale > 0.0) ? pose.Scale * offset.Scale : pose.Scale;
    return result;
}

float4 ConjugateRotation(float4 q)
{
    return float4(-q.xyz, q.w);
}

float3 RotateVector(float4 q, float3 v)
{
    float3 t = 2.0 * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

BonePose MirrorPose(BonePose source, float4 before, float4 after)
{
    BonePose result;
    result.Position = RotateVector(before, float3(-source.Position.x, source.Position.yz));
    result.Rotation = NormalizeRotation(MulRotation(before, MulRotation(float4(source.Rotation.x, -source.Rotation.yz, source.Rotation.w), after)));
    result.Scale = source.Scale;
    return result;
}

BonePose LerpPose(BonePose a, BonePose b, float x)
{
    BonePose result;
    result.Position = lerp(a.Position, b.Position, x);
    result.Rotation = NlerpRotation(a.Rotation, b.Rotation, x);
    result.Scale = lerp(a.Scale, b.Scale, x);
    return result;
}

struct BoneTangent
{
    uint4 A;
    uint4 B;
    uint2 C;
};

BonePose HermitePose(BonePose a, BonePose b, BoneTangent tangent, float x)
{
    float4 lowA = f16tof32(tangent.A);
    float4 highA = f16tof32(tangent.A >> 16);
    float4 lowB = f16tof32(tangent.B);
    float4 highB = f16tof32(tangent.B >> 16);
    float2 lowC = f16tof32(tangent.C);
    float2 highC = f16tof32(tangent.C >> 16);
    float3 positionOut = float3(lowA.x, highA.x, lowA.y);
    float4 rotationOut = float4(highA.y, lowA.z, highA.z, lowA.w);
    float3 scaleOut = float3(highA.w, lowB.x, highB.x);
    float3 positionIn = float3(lowB.y, highB.y, lowB.z);
    float4 rotationIn = float4(highB.z, lowB.w, highB.w, lowC.x);
    float3 scaleIn = float3(highC.x, lowC.y, highC.y);
    float x2 = x * x;
    float x3 = x2 * x;
    float h00 = 2.0 * x3 - 3.0 * x2 + 1.0;
    float h10 = x3 - 2.0 * x2 + x;
    float h01 = 3.0 * x2 - 2.0 * x3;
    float h11 = x3 - x2;
    float side = dot(a.Rotation, b.Rotation) < 0 ? -1.0 : 1.0;
    BonePose result;
    result.Position = h00 * a.Position + h10 * positionOut + h01 * b.Position + h11 * positionIn;
    result.Rotation = NormalizeRotation(h00 * a.Rotation + h10 * rotationOut + side * (h01 * b.Rotation + h11 * rotationIn));
    result.Scale = h00 * a.Scale + h10 * scaleOut + h01 * b.Scale + h11 * scaleIn;
    return result;
}

BonePose DeltaPose(BonePose pose, BonePose reference)
{
    BonePose result;
    result.Position = pose.Position - reference.Position;
    result.Rotation = NormalizeRotation(MulRotation(ConjugateRotation(reference.Rotation), pose.Rotation));
    result.Scale = pose.Scale - reference.Scale;
    return result;
}

BonePose AccumulatePose(BonePose pose, BonePose delta, float weight)
{
    BonePose result;
    result.Position = pose.Position + weight * delta.Position;
    result.Rotation = NormalizeRotation(MulRotation(pose.Rotation, NlerpRotation(float4(0, 0, 0, 1), delta.Rotation, weight)));
    result.Scale = pose.Scale + weight * delta.Scale;
    return result;
}

Affine AffineFromPose(BonePose pose)
{
    float4 q = pose.Rotation;
    float x2 = q.x + q.x, y2 = q.y + q.y, z2 = q.z + q.z;
    float xx = q.x * x2, yy = q.y * y2, zz = q.z * z2;
    float xy = q.x * y2, xz = q.x * z2, yz = q.y * z2;
    float wx = q.w * x2, wy = q.w * y2, wz = q.w * z2;
    Affine result;
    result.C0 = float4(1 - yy - zz, xy + wz, xz - wy, 0) * pose.Scale.x;
    result.C1 = float4(xy - wz, 1 - xx - zz, yz + wx, 0) * pose.Scale.y;
    result.C2 = float4(xz + wy, yz - wx, 1 - xx - yy, 0) * pose.Scale.z;
    result.C3 = float4(pose.Position, 1);
    return result;
}

float3 TransformVector(Affine m, float3 v)
{
    return m.C0.xyz * v.x + m.C1.xyz * v.y + m.C2.xyz * v.z;
}

float3 TransformPoint(Affine m, float3 p)
{
    return TransformVector(m, p) + m.C3.xyz;
}

Affine MulAffine(Affine a, Affine b)
{
    Affine result;
    result.C0 = float4(TransformVector(a, b.C0.xyz), 0);
    result.C1 = float4(TransformVector(a, b.C1.xyz), 0);
    result.C2 = float4(TransformVector(a, b.C2.xyz), 0);
    result.C3 = float4(TransformPoint(a, b.C3.xyz), 1);
    return result;
}
#endif
