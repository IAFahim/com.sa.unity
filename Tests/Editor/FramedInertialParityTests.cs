using System.Runtime.InteropServices;
using NUnit.Framework;
using SA.Motion.Inertialization;
using SA.Motion.Unity;
using Unity.Burst;
using Unity.Mathematics;
using MotionPose = SA.Motion.Numerics.Pose;

namespace SA.Tests
{
    [BurstCompile]
    public static unsafe class FramedInertialParity
    {
        public struct Input
        {
            public PoseTransition Transition;
            public MotionPose Destination;
            public float3x3 Frame;
            public float3x3 Parent;
            public float Elapsed;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void Kernel(Input* input, int* result);

        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(Kernel))]
        public static void Execute(Input* input, int* result) => *result = Compare(*input);

        [BurstDiscard]
        static void MarkManaged(ref int result) => result = 0;

        public static int Compare(in Input input)
        {
            var result = 1;
            MarkManaged(ref result);
            var frame = math.all(input.Frame.c0 == 0f) && math.all(input.Frame.c1 == 0f) && math.all(input.Frame.c2 == 0f)
                ? float3x3.identity : input.Frame;
            var old = input.Transition;
            var current = old;
            var destination = Conversions.ToUnity(input.Destination.Position);
            var local = Conversions.ToUnity(PoseTransition.Apply(ref old, input.Destination, input.Elapsed).Position);
            var rigOffset = math.mul(frame, local - destination);
            var expected = destination + LegacyIntoParent(input.Parent, rigOffset);
            var actual = FramedPoseTransition.Apply(ref current, input.Destination, input.Elapsed,
                Conversions.ToMotion(input.Frame), Conversions.ToMotion(input.Parent));
            if (!SameBits(expected, Conversions.ToUnity(actual.Position)))
                result |= 2;

            old = current = input.Transition;
            var expectedGpu = math.mul(frame, Conversions.ToUnity(PoseTransition.Apply(ref old, MotionPose.Identity, input.Elapsed).Position));
            var actualGpu = Conversions.ToUnity(FramedPoseTransition.RigOffset(ref current, input.Elapsed, Conversions.ToMotion(input.Frame)).Position);
            if (!SameBits(expectedGpu, actualGpu))
                result |= 4;
            if (!SameBits(LegacyIntoParent(input.Parent, expectedGpu),
                Conversions.ToUnity(FramedPoseTransition.ToParent(Conversions.ToMotion(input.Parent), Conversions.ToMotion(actualGpu)))))
                result |= 8;
            return result;
        }

        static bool SameBits(float3 a, float3 b) => math.all(math.asint(a) == math.asint(b));

        static float3 LegacyIntoParent(in float3x3 parent, float3 rigOffset)
        {
            if (!(math.abs(math.determinant(parent)) > 1e-12f))
                return rigOffset;
            var local = math.mul(math.inverse(parent), rigOffset);
            return math.all(math.isfinite(local)) ? local : rigOffset;
        }
    }

    public unsafe class FramedInertialParityTests
    {
        [Test]
        public void ManagedTranslationMatchesThePreviousParentTransport()
        {
            for (var i = 0; i < 512; i++)
                Assert.AreEqual(0, FramedInertialParity.Compare(Case(i)), "case " + i);
        }

        [Test]
        public void BurstTranslationMatchesThePreviousParentTransport()
        {
            var pointer = BurstCompiler.CompileFunctionPointer<FramedInertialParity.Kernel>(FramedInertialParity.Execute);
            for (var i = 0; i < 512; i++)
            {
                var input = Case(i);
                int result;
                pointer.Invoke(&input, &result);
                Assert.AreEqual(1, result, "case " + i);
            }
        }

        public static FramedInertialParity.Input Case(int index)
        {
            var random = new Random((uint)index + 1u);
            var source = MotionPose.Identity;
            source.Position = Conversions.ToMotion(random.NextFloat3(-5f, 5f));
            var destination = MotionPose.Identity;
            destination.Position = Conversions.ToMotion(random.NextFloat3(-5f, 5f));
            var history = new PoseHistory();
            history.Reset(source);
            source.Position = Conversions.ToMotion(random.NextFloat3(-5f, 5f));
            history.Capture(source, 1f / 60f);
            var parent = Linear(ref random);
            switch (index % 8)
            {
                case 0: parent = default; break;
                case 1: parent = float3x3.Scale(new float3(1f, 1f, 1e-12f)); break;
                case 2: parent = float3x3.Scale(new float3(1f, 1f, 2e-12f)); break;
                case 3: parent.c0.x = float.PositiveInfinity; break;
                case 4: parent.c0.x = float.NaN; break;
            }
            return new FramedInertialParity.Input
            {
                Transition = PoseTransition.Create(history, destination, 0.5f),
                Destination = destination,
                Frame = index % 7 == 0 ? default : Linear(ref random),
                Parent = parent,
                Elapsed = (index % 33) / 64f
            };
        }

        static float3x3 Linear(ref Random random) =>
            math.mul(new float3x3(quaternion.Euler(random.NextFloat3(-2f, 2f))), float3x3.Scale(random.NextFloat3(0.1f, 3f)));
    }
}
