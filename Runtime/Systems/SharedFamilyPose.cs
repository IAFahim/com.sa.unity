using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using SA.Motion.Unity;

namespace SA
{
    public static class SharedFamilyPose
    {
        internal static bool IsUnitBoneScale(float scale) => math.abs(scale - 1f) <= 1e-4f;

        internal static bool IsUnitBoneScale(float3 scale) =>
            IsUnitBoneScale(scale.x) && IsUnitBoneScale(scale.y) && IsUnitBoneScale(scale.z);

        public static int BoneCount(EntityManager manager, Entity rig)
        {
            if (!manager.Exists(rig) || !manager.HasComponent<Rig>(rig))
                return 0;
            var reference = manager.GetComponentData<Rig>(rig).Value;
            return reference.IsCreated ? reference.Value.Bones.Length : 0;
        }

        public static bool TryCopyLocal(EntityManager manager, Entity rig, NativeArray<BonePose> local)
        {
            var count = BoneCount(manager, rig);
            if (count == 0 || local.Length < count)
                return false;
            if (!TryGetPose(manager, rig, count, out var committed))
                return false;
            for (var b = 0; b < count; b++)
            {
                var pose = committed[b].Value;
                local[b] = new BonePose
                {
                    Position = Conversions.ToUnity(pose.Position),
                    Rotation = Conversions.ToUnity(pose.Rotation),
                    Scale = Conversions.ToUnity(pose.Scale)
                };
            }
            return true;
        }

        public static bool TryCopyModel(EntityManager manager, Entity rig, NativeArray<float4x4> rigFromBone)
        {
            var count = BoneCount(manager, rig);
            if (count == 0 || rigFromBone.Length < count)
                return false;
            if (!TryGetPose(manager, rig, count, out var committed))
                return false;
            var reference = manager.GetComponentData<Rig>(rig).Value;
            ref var blob = ref reference.Value;
            for (var b = 0; b < count; b++)
                if (blob.Bones[b].Parent >= b || blob.Bones[b].Parent < -1)
                    return false;
            for (var b = 0; b < count; b++)
            {
                var parent = blob.Bones[b].Parent;
                var pose = committed[b].Value;
                var matrix = float4x4.TRS(Conversions.ToUnity(pose.Position), Conversions.ToUnity(pose.Rotation), Conversions.ToUnity(pose.Scale));
                rigFromBone[b] = parent >= 0 ? math.mul(rigFromBone[parent], matrix) : matrix;
            }
            return true;
        }

        static bool TryGetPose(EntityManager manager, Entity rig, int count, out DynamicBuffer<SharedCommittedPose> committed)
        {
            committed = default;
            if (!manager.HasComponent<SharedPoseState>(rig) || !manager.HasBuffer<SharedCommittedPose>(rig)
                || manager.GetComponentData<SharedPoseState>(rig).Frame.Initialized == 0)
                return false;
            committed = manager.GetBuffer<SharedCommittedPose>(rig, true);
            return committed.Length == count;
        }
    }
}
