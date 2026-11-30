using Unity.Mathematics;

namespace SA
{
    public struct BoneTangent
    {
        public half3 PositionOut;
        public half4 RotationOut;
        public half3 ScaleOut;
        public half3 PositionIn;
        public half4 RotationIn;
        public half3 ScaleIn;

        public static BoneTangent Secant(in BonePose a, in BonePose b)
        {
            var position = new half3(b.Position - a.Position);
            var scale = new half3(b.Scale - a.Scale);
            return new BoneTangent
            {
                PositionOut = position,
                RotationOut = new half4(PoseAlgebra.Align(b.Rotation, a.Rotation).value - a.Rotation.value),
                ScaleOut = scale,
                PositionIn = position,
                RotationIn = new half4(b.Rotation.value - PoseAlgebra.Align(a.Rotation, b.Rotation).value),
                ScaleIn = scale
            };
        }
    }
}
