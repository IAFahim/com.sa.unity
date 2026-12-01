using SA.Motion.Inertialization;
using Unity.Entities;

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
    }
}
