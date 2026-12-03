using SA.Motion.Inertialization;
using Unity.Entities;
using Unity.Mathematics;

namespace SA
{
    [InternalBufferCapacity(1)]
    public struct TransitionIntent : IBufferElementData
    {
        public byte Layer;
        public MaskId Mask;
        public RequestState Request;
        public float Seconds;
        public bool Pending;
    }

    [InternalBufferCapacity(0)]
    public struct BoneTransition : IBufferElementData
    {
        public PoseHistory History;
        public PoseTransition Offset;
        public float Elapsed;
        public float3x3 Frame;
    }

    [InternalBufferCapacity(0)]
    public struct GpuBoneTransition : IBufferElementData
    {
        public PoseTransition Offset;
        public float Elapsed;
        public float3x3 Frame;
        public BonePose Added;
        public BonePose Latest;
        public BonePose Before;
    }

    [InternalBufferCapacity(0)]
    public struct RecentClipState : IBufferElementData
    {
        public ClipState Value;
    }

    public struct RecentFrames : IComponentData
    {
        public const byte Added = 1;
        public const byte Latest = 2;
        public const byte Before = 4;

        public float Interval;
        public int LatestStates;
        public byte Count;
        public byte Offsets;
    }
}
