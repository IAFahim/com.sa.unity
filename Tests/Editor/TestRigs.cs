using System;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Rendering;

namespace SA.Tests
{
    internal sealed class TestRig : IDisposable
    {
        public BlobAssetReference<RigBlob> Skeleton;
        public ClipAsset[] Clips;
        public MaskAsset[] Masks;
        public ref RigBlob Value => ref Skeleton.Value;

        public void Attach(EntityManager manager, Entity entity)
        {
            var clips = manager.AddBuffer<ClipAsset>(entity);
            clips.AddRange(new NativeArray<ClipAsset>(Clips, Allocator.Temp));
            var masks = manager.AddBuffer<MaskAsset>(entity);
            masks.AddRange(new NativeArray<MaskAsset>(Masks, Allocator.Temp));
        }

        public void Register(GpuRegistry registry)
        {
            registry.Add(Skeleton);
            foreach (var clip in Clips)
                registry.Add(clip.Value);
            foreach (var mask in Masks)
                registry.Add(mask.Value);
        }

        public void Dispose()
        {
            foreach (var clip in Clips)
                clip.Value.Dispose();
            foreach (var mask in Masks)
                mask.Value.Dispose();
            Skeleton.Dispose();
        }
    }

    internal static class TestRigs
    {
        public static readonly quaternion RestTilt = quaternion.Euler(0.4f, -0.7f, 1.1f);

        public const string OpenGlReadback = "OpenGLCore: compute results read back in this Editor came back stale in measured batchmode runs (Unity picks OpenGLCore for -batchmode on Linux). Run the Editor on Vulkan (Player Settings, Linux, Graphics APIs) to test the GPU path.";

        public static void RequireGpu()
        {
            if (UnityEngine.SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("no graphics device (-nographics): compute shaders do not run");
            if (!UnityEngine.SystemInfo.supportsComputeShaders)
                Assert.Ignore("compute shaders unavailable");
            RequireReliableReadback();
        }

        public static void RequireReliableReadback()
        {
            if (UnityEngine.SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLCore)
                Assert.Ignore(OpenGlReadback);
        }

        public static BonePose Pose(float x, quaternion rotation) => new BonePose { Position = new float3(x, 1f, 0f), Rotation = rotation, Scale = 1f };

        public static TestRig Build(int frames = 3, float duration = 1f, bool tangents = false, bool mirror = false, int boneCount = 2)
        {
            var builder = new BlobBuilder(Allocator.Temp);
            ref var rig = ref builder.ConstructRoot<RigBlob>();
            rig.Id = new Hash128(1, 2, (uint)boneCount + 1, mirror ? 5u : 4u);
            var bones = builder.Allocate(ref rig.Bones, boneCount);
            bones[0] = new Bone { Parent = -1, Rest = BonePose.Identity, NameHash = 1 };
            for (var b = 1; b < boneCount; b++)
                bones[b] = new Bone { Parent = (b - 1) / 2, Rest = Pose(0f, RestTilt), NameHash = (uint)(b + 1) };
            if (mirror)
            {
                var table = builder.Allocate(ref rig.Mirror, boneCount);
                table[0] = new BoneMirror { Source = 1, Before = quaternion.RotateY(0.3f), After = quaternion.RotateZ(-0.2f) };
                table[1] = new BoneMirror { Source = 0, Before = quaternion.RotateX(0.4f), After = quaternion.EulerXYZ(0.1f, -0.5f, 0.25f) };
                for (var b = 2; b < boneCount; b++)
                    table[b] = new BoneMirror { Source = b, Before = quaternion.identity, After = quaternion.identity };
            }
            var result = new TestRig { Skeleton = builder.CreateBlobAssetReference<RigBlob>(Allocator.Persistent), Clips = new ClipAsset[2], Masks = new MaskAsset[2] };
            builder.Dispose();
            for (var c = 0; c < 2; c++)
            {
                using var clipBuilder = new BlobBuilder(Allocator.Temp);
                ref var clip = ref clipBuilder.ConstructRoot<Clip>();
                clip.Id = new Hash128((uint)(10 + c), (uint)frames, math.asuint(duration), tangents ? 2u : 1u);
                clip.RigId = result.Value.Id;
                clip.NameHash = (uint)(10 + c);
                clip.Duration = duration * (c + 1);
                clip.FrameCount = frames;
                var samples = clipBuilder.Allocate(ref clip.Samples, frames * boneCount);
                for (var f = 0; f < frames; f++)
                {
                    var turn = math.mul(RestTilt, quaternion.RotateY(0.3f * f * (c + 1)));
                    samples[f * boneCount] = new BonePose { Position = new float3(0f, 0f, f), Rotation = quaternion.RotateX(0.1f * f), Scale = 1f };
                    for (var b = 1; b < boneCount; b++)
                        samples[f * boneCount + b] = Pose(2f * f * (c + 1), turn);
                }
                if (tangents)
                {
                    var slopes = clipBuilder.Allocate(ref clip.Tangents, frames * boneCount);
                    for (var i = 0; i + boneCount < frames * boneCount; i++)
                    {
                        var slope = BoneTangent.Secant(samples[i], samples[i + boneCount]);
                        slope.PositionOut = new half3(new float3(slope.PositionOut) * 1.6f + new float3(0.3f, -0.2f, 0.1f));
                        slope.PositionIn = new half3(new float3(slope.PositionIn) * 0.4f);
                        slope.RotationOut = new half4(new float4(slope.RotationOut) * 1.5f);
                        slope.RotationIn = new half4(new float4(slope.RotationIn) * 0.5f);
                        slope.ScaleOut = new half3(new float3(0.05f, 0f, -0.05f));
                        slopes[i] = slope;
                    }
                }
                var reference = clipBuilder.Allocate(ref clip.Reference, boneCount);
                for (var b = 0; b < boneCount; b++)
                    reference[b] = samples[b];
                result.Clips[c] = new ClipAsset { Value = clipBuilder.CreateBlobAssetReference<Clip>(Allocator.Persistent) };
            }
            AddMasks(result, 1u);
            return result;
        }

        public static TestRig Lever(int frames = 9, float duration = 0.5f)
        {
            var builder = new BlobBuilder(Allocator.Temp);
            ref var rig = ref builder.ConstructRoot<RigBlob>();
            rig.Id = new Hash128(1, 2, 3, 6u);
            var bones = builder.Allocate(ref rig.Bones, 2);
            bones[0] = new Bone { Parent = -1, Rest = BonePose.Identity, NameHash = 1 };
            bones[1] = new Bone { Parent = 0, Rest = new BonePose { Position = new float3(1f, 0f, 0f), Rotation = quaternion.identity, Scale = 1f }, NameHash = 2 };
            var result = new TestRig { Skeleton = builder.CreateBlobAssetReference<RigBlob>(Allocator.Persistent), Clips = new ClipAsset[2], Masks = new MaskAsset[2] };
            builder.Dispose();
            for (var c = 0; c < 2; c++)
            {
                using var clipBuilder = new BlobBuilder(Allocator.Temp);
                ref var clip = ref clipBuilder.ConstructRoot<Clip>();
                clip.Id = new Hash128((uint)(20 + c), (uint)frames, math.asuint(duration), 1u);
                clip.RigId = result.Value.Id;
                clip.NameHash = (uint)(20 + c);
                clip.Duration = duration;
                clip.FrameCount = frames;
                var samples = clipBuilder.Allocate(ref clip.Samples, frames * 2);
                for (var f = 0; f < frames; f++)
                {
                    var turn = c == 1 ? quaternion.RotateY(1.5f * f / (frames - 1)) : quaternion.identity;
                    samples[f * 2] = new BonePose { Position = float3.zero, Rotation = turn, Scale = 1f };
                    samples[f * 2 + 1] = new BonePose { Position = new float3(c == 0 ? 3f : 0.1f, 0f, 0f), Rotation = quaternion.identity, Scale = 1f };
                }
                var reference = clipBuilder.Allocate(ref clip.Reference, 2);
                reference[0] = samples[0];
                reference[1] = samples[1];
                result.Clips[c] = new ClipAsset { Value = clipBuilder.CreateBlobAssetReference<Clip>(Allocator.Persistent) };
            }
            AddMasks(result, 6u);
            return result;
        }

        static void AddMasks(TestRig result, uint salt)
        {
            for (var m = 0; m < 2; m++)
            {
                using var maskBuilder = new BlobBuilder(Allocator.Temp);
                ref var mask = ref maskBuilder.ConstructRoot<BoneMask>();
                mask.Id = new Hash128((uint)(90 + m), 1, 1, salt);
                mask.RigId = result.Value.Id;
                mask.NameHash = m == 1 ? 99u : 0u;
                var weights = maskBuilder.Allocate(ref mask.Weights, result.Value.Bones.Length);
                weights[0] = m == 0 ? 1f : 0f;
                for (var b = 1; b < weights.Length; b++)
                    weights[b] = 1f;
                result.Masks[m] = new MaskAsset { Value = maskBuilder.CreateBlobAssetReference<BoneMask>(Allocator.Persistent) };
            }
        }

        public static ClipId Clip(TestRig rig, int index) => Names.ClipAt(rig.Clips, index);

        public static MaskId Mask(TestRig rig, int index) => Names.MaskAt(rig.Masks, index);

        public static float Distance(in BonePose a, in BonePose b) =>
            math.max(math.distance(a.Position, b.Position), math.max(math.distance(a.Scale, b.Scale), 1f - math.abs(math.dot(a.Rotation.value, b.Rotation.value))));

        public static ReadOnlySpan<ClipState> View(DynamicBuffer<ClipState> states) => states.AsNativeArray().AsReadOnlySpan();
    }
}
