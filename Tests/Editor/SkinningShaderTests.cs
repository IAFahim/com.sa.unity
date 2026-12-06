using NUnit.Framework;
using SA.Animation;
using SA.Motion.Numerics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

namespace SA.Tests
{
    public class SkinningShaderTests
    {
        [Test]
        public void SkinningSystemInitializesTheSentinelBeforeAnySkinIsLoaded()
        {
            TestRigs.RequireGpu();
            using var world = new World("SA.ShaderStartup");
            var system = world.GetOrCreateSystemManaged<SkinningSystem>();
            var matrices = new float4x4[1];
            system.SkinMatrixBuffer.GetData(matrices);
            Assert.AreEqual(float4x4.identity, matrices[0]);
            var influences = new uint4[1];
            system.Registry.InfluenceBuffer.Buffer.GetData(influences);
            Assert.AreEqual(uint4.zero, influences[0]);
        }

        [Test, Explicit("Allocates large influence buffers to exercise the dispatch boundary.")]
        public void AnotherWorldCanGrowTheInfluenceBufferWithoutLosingLiveSkinData()
        {
            TestRigs.RequireGpu();
            const int boundary = 65535 * 64;
            using var rig = TestRigs.Build();
            using var firstSkin = LargeSkin(1, boundary + 4);
            using var nextSkin = LargeSkin(2, 8);
            using var firstWorld = new World("SA.Influences.Live");
            using var nextWorld = new World("SA.Influences.Streaming");
            var skinEntity = AddSkin(firstWorld, rig, firstSkin);
            var firstSystem = firstWorld.GetOrCreateSystemManaged<SkinningSystem>();
            firstSystem.Update();
            var start = (int)firstWorld.EntityManager.GetComponentData<SkinBinding>(skinEntity).InfluenceBase;
            Assert.Greater(start, 0);
            var previous = firstSystem.SharedInfluenceBuffer;
            Assert.Greater(previous.count, boundary);
            AssertInfluences(previous, start, boundary);

            AddSkin(nextWorld, rig, nextSkin);
            nextWorld.GetOrCreateSystemManaged<SkinningSystem>().Update();
            var grown = firstSystem.SharedInfluenceBuffer;
            Assert.AreNotSame(previous, grown);
            AssertInfluences(grown, start, boundary);
            firstSystem.Update();
            Assert.AreEqual((uint)start, firstWorld.EntityManager.GetComponentData<SkinBinding>(skinEntity).InfluenceBase);
            AssertInfluences(grown, start, boundary);
        }

        static BlobAssetReference<SkinBlob> LargeSkin(uint id, int count)
        {
            using var builder = new BlobBuilder(Allocator.Temp);
            ref var skin = ref builder.ConstructRoot<SkinBlob>();
            skin.Id = new Hash128(id, 1, 2, 3);
            skin.MeshFromRig = PoseAlgebra.Affine(GpuFrame.Identity);
            builder.Allocate(ref skin.Bones, 1)[0] = 0;
            builder.Allocate(ref skin.Bindposes, 1)[0] = PoseAlgebra.Affine(GpuFrame.Identity);
            var influences = builder.Allocate(ref skin.Influences, count);
            for (var i = 0; i < count; i++)
                influences[i] = new uint4(0, 0, (uint)(i % 65535 + 1), 0);
            return builder.CreateBlobAssetReference<SkinBlob>(Allocator.Persistent);
        }

        static Entity AddSkin(World world, TestRig rig, BlobAssetReference<SkinBlob> skin)
        {
            var manager = world.EntityManager;
            var root = manager.CreateEntity(typeof(Rig), typeof(PoseSlot), typeof(LocalToWorld), typeof(ClipState));
            manager.SetComponentData(root, new Rig { Value = rig.Skeleton });
            rig.Attach(manager, root);
            var entity = manager.CreateEntity(typeof(Skin), typeof(SkinBinding));
            manager.SetComponentData(entity, new Skin { Rig = root, Value = skin });
            return entity;
        }

        static void AssertInfluences(GraphicsBuffer buffer, int start, int boundary)
        {
            var actual = new uint4[1];
            foreach (var sample in new[] { 0, boundary - start - 1, boundary - start, boundary + 3 })
            {
                buffer.GetData(actual, 0, start + sample, 1);
                Assert.AreEqual(new uint4(0, 0, (uint)(sample % 65535 + 1), 0), actual[0]);
            }
        }

        static float4[] Dispatch(float4x4[] palette, uint4 packed, float3 position, float3 normal, float3 tangent, uint matrixBase = 1)
        {
            TestRigs.RequireGpu();
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>("Packages/com.sa.unity/Tests/Editor/SkinningProof.compute");
            Assert.IsNotNull(shader);
            var kernel = shader.FindKernel("CheckVertex");
            using var matrices = new GraphicsBuffer(GraphicsBuffer.Target.Structured, palette.Length, 64);
            using var influences = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
            using var output = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 3, 16);
            matrices.SetData(palette);
            influences.SetData(new[] { packed });
            shader.SetBuffer(kernel, "_SaSkinMatrices", matrices);
            shader.SetBuffer(kernel, "_SaInfluences", influences);
            shader.SetBuffer(kernel, "_TestOutput", output);
            shader.SetVector("_TestPosition", new Vector4(position.x, position.y, position.z, 1));
            shader.SetVector("_TestNormal", new Vector4(normal.x, normal.y, normal.z, 0));
            shader.SetVector("_TestTangent", new Vector4(tangent.x, tangent.y, tangent.z, 0));
            shader.SetVector("_TestSkin", new Vector4(math.asfloat(matrixBase), 0, 0, 0));
            shader.Dispatch(kernel, 1, 1, 1);
            var values = new float4[3];
            output.GetData(values);
            return values;
        }

        [Test]
        public void NonuniformBlendedShaderMatchesPositionNormalAndTangentReference()
        {
            TestRigs.RequireGpu();
            var a = float4x4.TRS(new float3(.1f, -.3f, .2f), quaternion.EulerXYZ(.2f, -.3f, .4f), new float3(2f, .5f, 1.2f));
            var b = float4x4.TRS(new float3(-.4f, .1f, .3f), quaternion.EulerXYZ(-.1f, .4f, -.2f), new float3(.7f, 1.8f, .4f));
            var palette = new[] { float4x4.identity, a, b };
            var weightA = 16384f / 65535f;
            var weightB = 49151f / 65535f;
            var packed = new uint4(1u << 16, 0, 16384u | 49151u << 16, 0);
            var position = new float3(.3f, -.2f, .5f);
            var normal = math.normalize(new float3(1, 2, 3));
            var tangent = math.normalize(math.cross(normal, new float3(0, 1, 0)));
            var actual = Dispatch(palette, packed, position, normal, tangent);
            Assert.AreEqual(AnimationError.None, SA.Shape.ShapeSkinPalette.Blend(new[] { AffineOf(a), AffineOf(b) }, new[] { 0, 1 }, new[] { weightA, weightB }, out var matrix, out var normals));
            var expectedPosition = Point(matrix, position);
            var expectedNormal = math.normalize(Unity(normals.Multiply(Motion(normal))));
            var expectedTangent = Vector(matrix, tangent);
            expectedTangent = math.normalize(expectedTangent - expectedNormal * math.dot(expectedNormal, expectedTangent));
            Near(actual[0].xyz, expectedPosition);
            Near(actual[1].xyz, expectedNormal);
            Near(actual[2].xyz, expectedTangent);
            Assert.Less(math.abs(math.dot(actual[1].xyz, actual[2].xyz)), 1e-5f);
            Assert.IsTrue(SA.Shape.Unity.ShapeSkinUpload.FinishTangent(matrix, Motion(tangent), -1, Motion(expectedNormal), out var cpuTangent, out var handedness));
            Near(Unity(cpuTangent), expectedTangent);
            Assert.AreEqual(-1, handedness);
        }

        [Test]
        public void SingularPaletteKeepsFiniteUnitNormalAndTangent()
        {
            TestRigs.RequireGpu();
            var singular = float4x4.Scale(new float3(0, 0, 1));
            var actual = Dispatch(new[] { float4x4.identity, singular }, new uint4(0, 0, 65535, 0),
                new float3(1, 2, 3), new float3(0, 1, 0), new float3(1, 0, 0));
            foreach (var value in actual) Assert.IsTrue(math.all(math.isfinite(value)));
            Assert.AreEqual(1f, math.length(actual[1].xyz), 1e-5f);
            Assert.AreEqual(1f, math.length(actual[2].xyz), 1e-5f);
        }

        [Test]
        public void ZeroBindingLeavesAnUnskinnedVertexUnchanged()
        {
            TestRigs.RequireGpu();
            var position = new float3(.3f, -.2f, .5f);
            var actual = Dispatch(new[] { float4x4.identity }, default, position, new float3(0, 1, 0), new float3(1, 0, 0), 0);
            Near(actual[0].xyz, position);
            Near(actual[1].xyz, new float3(0, 1, 0));
            Near(actual[2].xyz, new float3(1, 0, 0));
        }

        [Test]
        public void SkinnedLitShaderExistsAndCompilesCleanly()
        {
            var shader = UnityEditor.AssetDatabase.LoadAssetAtPath<Shader>("Packages/com.sa.unity/Runtime/Shaders/Skinned Lit.shader");
            Assert.IsNotNull(shader);
            Assert.IsTrue(shader.isSupported);
            Assert.IsFalse(UnityEditor.ShaderUtil.ShaderHasError(shader));
        }

        static Affine AffineOf(float4x4 matrix) => new Affine(Motion(matrix.c0.xyz), Motion(matrix.c1.xyz), Motion(matrix.c2.xyz), Motion(matrix.c3.xyz));
        static Float3 Motion(float3 value) => new Float3(value.x, value.y, value.z);
        static float3 Unity(Float3 value) => new float3(value.X, value.Y, value.Z);
        static float3 Vector(Affine matrix, float3 value) => Unity(matrix.C0) * value.x + Unity(matrix.C1) * value.y + Unity(matrix.C2) * value.z;
        static float3 Point(Affine matrix, float3 value) => Vector(matrix, value) + Unity(matrix.C3);
        static void Near(float3 actual, float3 expected) => Assert.Less(math.distance(actual, expected), 3e-5f);
    }
}
