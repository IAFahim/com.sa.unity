using System;
using SA.Animation;
using SA.Motion.Numerics;

namespace SA
{
    public static class CanonicalTranslation
    {
        public static Float3 ToCanonical(in Quaternion targetParent, in Quaternion canonicalParent, in Float3 targetOffset, float heightRatio) =>
            RetargetTable.ToCanonicalTranslation(targetParent, canonicalParent, targetOffset, heightRatio);

        public static Float3 ToTarget(in Quaternion targetParent, in Quaternion canonicalParent, in Float3 canonicalOffset, float heightRatio) =>
            RetargetTable.ToTargetTranslation(targetParent, canonicalParent, canonicalOffset, heightRatio);

        public static void Apply(ReadOnlySpan<RetargetRow> rows, in RetargetBinding binding, ReadOnlySpan<int> canonicalParents,
            ReadOnlySpan<Pose> canonicalLocal, ReadOnlySpan<Pose> canonicalReference, ReadOnlySpan<RigidPose> canonicalModel,
            ReadOnlySpan<RigidPose> targetModel, Span<Pose> targetLocal) =>
            RetargetTable.ApplyTranslations(rows, binding, canonicalParents, canonicalLocal, canonicalReference, canonicalModel, targetModel, targetLocal);
    }
}
