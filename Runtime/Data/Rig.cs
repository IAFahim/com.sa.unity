using Unity.Entities;
using Unity.Mathematics;

namespace SA
{
    public struct Bone
    {
        public int Parent;
        public BonePose Rest;
        public uint NameHash;
    }

    public struct Clip
    {
        public Hash128 Id;
        public Hash128 RigId;
        public uint NameHash;
        public float Duration;
        public int FrameCount;
        public BlobArray<BonePose> Samples;
        public BlobArray<BoneTangent> Tangents;
        public BlobArray<BonePose> Reference;
    }

    public struct BoneMask
    {
        public Hash128 Id;
        public Hash128 RigId;
        public uint NameHash;
        public BlobArray<float> Weights;
    }

    public struct BoneMirror
    {
        public int Source;
        public quaternion Before;
        public quaternion After;
    }

    public struct RigBlob
    {
        public Hash128 Id;
        public BlobArray<Bone> Bones;
        public BlobArray<BoneMirror> Mirror;
    }

    [InternalBufferCapacity(0)]
    public struct ClipAsset : IBufferElementData
    {
        public BlobAssetReference<Clip> Value;
        public uint NameHash;
        public float FootIK;
        public bool Mirror;
    }

    [InternalBufferCapacity(0)]
    public struct MaskAsset : IBufferElementData
    {
        public BlobAssetReference<BoneMask> Value;
    }

    public struct Rig : IComponentData
    {
        public BlobAssetReference<RigBlob> Value;
    }

    public struct TimeScale : IComponentData
    {
        public float Value;
    }

    public struct RigCulled : IComponentData, IEnableableComponent
    {
    }

    public static class RigControl
    {
        public static void SetCulled(EntityManager manager, Entity rig, bool culled)
        {
            if (!manager.HasComponent<RigCulled>(rig))
            {
                if (!culled)
                    return;
                manager.AddComponent<RigCulled>(rig);
            }
            manager.SetComponentEnabled<RigCulled>(rig, culled);
        }

        public static bool IsCulled(EntityManager manager, Entity rig) =>
            manager.HasComponent<RigCulled>(rig) && manager.IsComponentEnabled<RigCulled>(rig);

        public static void EnableGpuSkinning(EntityManager manager, Entity rig)
        {
            if (!manager.HasComponent<PoseSlot>(rig))
                manager.AddComponentData(rig, new PoseSlot { Base = -1 });
        }

        public static void EnableGpuSkinning(EntityCommandBuffer ecb, Entity rig) =>
            ecb.AddComponent(rig, new PoseSlot { Base = -1 });
    }
}
