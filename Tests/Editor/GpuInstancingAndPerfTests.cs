using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Core;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

namespace SA.Tests
{
    public class GpuInstancingAndPerfTests
    {
        static void BuildSyntheticRig(int boneCount, bool humanoidBranching, bool mirror, bool tangents,
            out BlobAssetReference<RigBlob> skeleton, out ClipAsset[] clips, out MaskAsset[] masks, out BlobAssetReference<SkinBlob> skin)
        {
            using (var builder = new BlobBuilder(Allocator.Temp))
            {
                ref var rig = ref builder.ConstructRoot<RigBlob>();
                rig.Id = new Hash128((uint)boneCount, humanoidBranching ? 11u : 1u, mirror ? 22u : 2u, tangents ? 33u : 3u);
                var bones = builder.Allocate(ref rig.Bones, boneCount);
                for (var b = 0; b < boneCount; b++)
                {
                    var parent = b - 1;
                    if (humanoidBranching)
                    {
                        if (b == 0) parent = -1;
                        else if (b < 20) parent = b - 1;
                        else if (b == 20) parent = 10;
                        else if (b < 38) parent = b - 1;
                        else if (b == 38) parent = 10;
                        else if (b < 54) parent = b - 1;
                        else if (b == 54) parent = 0;
                        else if (b == 61) parent = 0;
                        else parent = b - 1;
                    }
                    bones[b] = new Bone
                    {
                        Parent = parent,
                        Rest = new BonePose
                        {
                            Position = new float3(0.03f * (b % 5), 0.12f, -0.02f * (b % 3)),
                            Rotation = math.normalize(quaternion.EulerXYZ(0.05f * (b % 4), -0.04f * (b % 3), 0.03f)),
                            Scale = new float3(1f, 1f + 0.01f * (b % 3), 1f)
                        },
                        NameHash = (uint)(100 + b)
                    };
                }
                if (mirror)
                {
                    var table = builder.Allocate(ref rig.Mirror, boneCount);
                    for (var b = 0; b < boneCount; b++)
                    {
                        var source = b ^ 1;
                        if (source >= boneCount) source = b;
                        table[b] = new BoneMirror
                        {
                            Source = source,
                            Before = quaternion.RotateY(0.15f * ((b % 3) - 1)),
                            After = quaternion.RotateZ(-0.12f * ((b % 4) - 1))
                        };
                    }
                }
                skeleton = builder.CreateBlobAssetReference<RigBlob>(Allocator.Persistent);
            }

            const int frames = 9;
            clips = new ClipAsset[3];
            for (var c = 0; c < clips.Length; c++)
            {
                using var clipBuilder = new BlobBuilder(Allocator.Temp);
                ref var clip = ref clipBuilder.ConstructRoot<Clip>();
                clip.Id = new Hash128((uint)(boneCount + 100), (uint)c, tangents ? 9u : 4u, mirror ? 7u : 5u);
                clip.RigId = skeleton.Value.Id;
                clip.NameHash = (uint)(500 + c);
                clip.Duration = 0.9f + 0.25f * c;
                clip.FrameCount = frames;
                var samples = clipBuilder.Allocate(ref clip.Samples, frames * boneCount);
                var scaleAmp = boneCount > 64 ? 0.002f : 0.02f;
                for (var f = 0; f < frames; f++)
                    for (var b = 0; b < boneCount; b++)
                        samples[f * boneCount + b] = new BonePose
                        {
                            Position = new float3(0.02f * f, 0.1f + 0.01f * (c + 1), -0.01f * (b % 4)),
                            Rotation = math.normalize(quaternion.EulerXYZ(0.04f * f * (c + 1), 0.02f * (b % 5), -0.03f * f)),
                            Scale = new float3(1f + scaleAmp * c, 1f, 1f + 0.5f * scaleAmp * (f % 3))
                        };
                if (tangents)
                {
                    var t = clipBuilder.Allocate(ref clip.Tangents, frames * boneCount);
                    for (var i = 0; i < t.Length; i++)
                        t[i] = default;
                }
                var reference = clipBuilder.Allocate(ref clip.Reference, boneCount);
                for (var b = 0; b < boneCount; b++)
                    reference[b] = samples[b];
                clips[c] = new ClipAsset { Value = clipBuilder.CreateBlobAssetReference<Clip>(Allocator.Persistent) };
            }

            masks = new MaskAsset[2];
            for (var m = 0; m < masks.Length; m++)
            {
                using var maskBuilder = new BlobBuilder(Allocator.Temp);
                ref var mask = ref maskBuilder.ConstructRoot<BoneMask>();
                mask.Id = new Hash128((uint)(boneCount + 200), (uint)m, 1u, 2u);
                mask.RigId = skeleton.Value.Id;
                mask.NameHash = (uint)(700 + m);
                var weights = maskBuilder.Allocate(ref mask.Weights, boneCount);
                for (var b = 0; b < boneCount; b++)
                    weights[b] = m == 0 || b % 2 == 1 ? 1f : 0.25f;
                masks[m] = new MaskAsset { Value = maskBuilder.CreateBlobAssetReference<BoneMask>(Allocator.Persistent) };
            }

            using (var skinBuilder = new BlobBuilder(Allocator.Temp))
            {
                ref var s = ref skinBuilder.ConstructRoot<SkinBlob>();
                s.Id = new Hash128((uint)(boneCount + 300), humanoidBranching ? 2u : 1u, mirror ? 3u : 1u, 7u);
                s.MeshFromRig = PoseAlgebra.Affine(new BonePose
                {
                    Position = new float3(0.15f, -0.05f, 0.2f),
                    Rotation = quaternion.EulerXYZ(0.1f, -0.2f, 0.15f),
                    Scale = new float3(1.05f, 0.95f, 1f)
                });
                var skinBones = skinBuilder.Allocate(ref s.Bones, boneCount);
                var bindposes = skinBuilder.Allocate(ref s.Bindposes, boneCount);
                for (var b = 0; b < boneCount; b++)
                {
                    var idx = boneCount - 1 - b;
                    skinBones[b] = idx;
                    bindposes[b] = PoseAlgebra.Affine(new BonePose
                    {
                        Position = new float3(-0.02f * (b % 3), 0.04f, 0.01f),
                        Rotation = quaternion.RotateY(0.05f * (b % 5)),
                        Scale = 1f
                    });
                }
                var inf = skinBuilder.Allocate(ref s.Influences, 4);
                for (var v = 0; v < 4; v++)
                    inf[v] = new uint4((uint)v, 0u, 65535u, 0u);
                skin = skinBuilder.CreateBlobAssetReference<SkinBlob>(Allocator.Persistent);
            }
        }

        static void DisposeRig(ref BlobAssetReference<RigBlob> skeleton, ClipAsset[] clips, MaskAsset[] masks, ref BlobAssetReference<SkinBlob> skin)
        {
            if (skeleton.IsCreated) skeleton.Dispose();
            if (clips != null)
                foreach (var c in clips)
                    if (c.Value.IsCreated) c.Value.Dispose();
            if (masks != null)
                foreach (var m in masks)
                    if (m.Value.IsCreated) m.Value.Dispose();
            if (skin.IsCreated) skin.Dispose();
        }

        static void AssertMatrixNear(in float3x4 expected, in float4x4 actual, float tolerance = 1e-3f)
        {
            var packed = GpuFrame.Pack(expected);
            for (var col = 0; col < 4; col++)
                Assert.LessOrEqual(math.cmax(math.abs(packed[col] - actual[col])), tolerance);
        }

        [Test]
        public void GpuStructLayoutsMatchComputeShader()
        {
            Assert.AreEqual(84, UnsafeUtility.SizeOf<GpuBone>());
            Assert.AreEqual(32, UnsafeUtility.SizeOf<GpuMotion>());
        }

        [TestCase(49, false)]
        [TestCase(68, true)]
        [TestCase(140, false)]
        public void MultiBoneRigPathsMatchCpuEvaluationAndSkinning(int boneCount, bool humanoidBranching)
        {
            TestRigs.RequireGpu();
            BuildSyntheticRig(boneCount, humanoidBranching, false, true, out var skeleton, out var clips, out var masks, out var skin);
            using var world = new World("SA.PerfTest.RigPaths");
            using var pipeline = new GpuPipeline();
            try
            {
                var states = world.EntityManager.AddBuffer<ClipState>(world.EntityManager.CreateEntity());
                Playback.Blend(ref states, new[] { Names.ClipAt(clips, 0), Names.ClipAt(clips, 1) }, new[] { 0.4f, 0.6f }, 0f, PlayOptions.Default);
                Playback.Step(ref states, clips, 0.37f);

                pipeline.Registry.Add(skeleton);
                foreach (var c in clips) pipeline.Registry.Add(c.Value);
                foreach (var m in masks) pipeline.Registry.Add(m.Value);
                pipeline.Registry.Add(skin, boneCount);

                var record = pipeline.Registry.Rigs[skeleton.Value.Id];
                var view = TestRigs.View(states);
                var motions = new NativeList<GpuMotion>(Allocator.Temp);
                System.Span<int> order = stackalloc int[view.Length];
                LayerOrder.Of(view, order);
                foreach (var i in order)
                    if (Evaluation.Contributes(ref skeleton.Value, clips, masks, view[i]))
                        motions.Add(GpuFrame.Motion(ref clips[view[i].Clip.Index].Value.Value, view[i],
                            pipeline.Registry.ClipSamples[clips[view[i].Clip.Index].Value.Value.Id],
                            pipeline.Registry.MaskBases[masks[view[i].Mask.Index].Value.Value.Id],
                            Evaluation.Mirrored(clips, view[i])));

                var instances = new NativeArray<GpuInstance>(1, Allocator.Temp);
                instances[0] = new GpuInstance
                {
                    BoneBase = (uint)record.BoneBase,
                    BoneCount = (uint)boneCount,
                    PoseBase = 0,
                    MotionBase = 0,
                    MotionCount = (uint)motions.Length,
                    OffsetBase = 0,
                    OffsetCount = 0
                };
                var jobs = new NativeArray<GpuSkinJob>(1, Allocator.Temp);
                jobs[0] = new GpuSkinJob { Skin = 0, PoseBase = 0, OutputBase = 1 };
                using var offsets = new NativeArray<BonePose>(0, Allocator.Temp);
                using var cpuPoses = new NativeArray<float4x4>(0, Allocator.Temp);
                pipeline.Execute(instances, motions.AsArray(), cpuPoses, boneCount, jobs, 1 + boneCount, offsets);

                var poses = new float4x4[boneCount];
                var matrices = new float4x4[1 + boneCount];
                pipeline.Poses.Buffer.GetData(poses, 0, 0, boneCount);
                pipeline.SkinMatrices.Buffer.GetData(matrices, 0, 0, 1 + boneCount);

                var expectedPoses = new float3x4[boneCount];
                var local = Evaluation.Bone(ref skeleton.Value, clips, masks, view, 0);
                expectedPoses[0] = PoseAlgebra.Affine(local);
                for (var b = 1; b < boneCount; b++)
                {
                    var boneLocal = Evaluation.Bone(ref skeleton.Value, clips, masks, view, b);
                    var p = skeleton.Value.Bones[b].Parent;
                    expectedPoses[b] = p >= 0 ? PoseAlgebra.Mul(expectedPoses[p], PoseAlgebra.Affine(boneLocal)) : PoseAlgebra.Affine(boneLocal);
                }
                for (var b = 0; b < boneCount; b++)
                    AssertMatrixNear(expectedPoses[b], poses[b]);

                ref var skinVal = ref skin.Value;
                for (var k = 0; k < boneCount; k++)
                {
                    var expectedSkin = PoseAlgebra.Mul(PoseAlgebra.Mul(skinVal.MeshFromRig, expectedPoses[skinVal.Bones[k]]), skinVal.Bindposes[k]);
                    AssertMatrixNear(expectedSkin, matrices[1 + k]);
                }

                motions.Dispose();
                instances.Dispose();
                jobs.Dispose();
            }
            finally
            {
                DisposeRig(ref skeleton, clips, masks, ref skin);
            }
        }

        [TestCase(49)]
        [TestCase(140)]
        public void GpuParityWithMirroredAdditiveAndTransitionOffsets(int boneCount)
        {
            TestRigs.RequireGpu();
            BuildSyntheticRig(boneCount, false, true, true, out var skeleton, out var clips, out var masks, out var skin);
            clips[1].Mirror = true;
            using var world = new World("SA.PerfTest.MirrorOffsets");
            using var pipeline = new GpuPipeline();
            try
            {
                var states = world.EntityManager.AddBuffer<ClipState>(world.EntityManager.CreateEntity());
                Playback.Blend(ref states, new[] { Names.ClipAt(clips, 0), Names.ClipAt(clips, 1) }, new[] { 0.45f, 0.55f }, 0f, PlayOptions.Default);
                Playback.CrossFade(ref states, Names.ClipAt(clips, 1), 0f, PlayOptions.Default.WithLayer(1).WithMask(Names.MaskAt(masks, 1)).WithWrap(Wrap.PingPong));
                Playback.Play(ref states, Names.ClipAt(clips, 2), PlayOptions.Default.WithLayer(2).WithMode(ClipMode.Additive).WithWrap(Wrap.Clamp).WithMirror(true));
                Playback.Step(ref states, clips, 0.41f);

                pipeline.Registry.Add(skeleton);
                foreach (var c in clips) pipeline.Registry.Add(c.Value);
                foreach (var m in masks) pipeline.Registry.Add(m.Value);
                pipeline.Registry.Add(skin, boneCount);

                var record = pipeline.Registry.Rigs[skeleton.Value.Id];
                var view = TestRigs.View(states);
                var motions = new NativeList<GpuMotion>(Allocator.Temp);
                System.Span<int> order = stackalloc int[view.Length];
                LayerOrder.Of(view, order);
                foreach (var i in order)
                    if (Evaluation.Contributes(ref skeleton.Value, clips, masks, view[i]))
                        motions.Add(GpuFrame.Motion(ref clips[view[i].Clip.Index].Value.Value, view[i],
                            pipeline.Registry.ClipSamples[clips[view[i].Clip.Index].Value.Value.Id],
                            pipeline.Registry.MaskBases[masks[view[i].Mask.Index].Value.Value.Id],
                            Evaluation.Mirrored(clips, view[i])));

                var added = new NativeArray<BonePose>(boneCount, Allocator.Temp);
                var offsetScale = boneCount > 64 ? 0.004f : 0.04f;
                for (var b = 0; b < boneCount; b++)
                    added[b] = new BonePose
                    {
                        Position = new float3(0.05f * ((b % 3) - 1), -0.04f, 0.03f),
                        Rotation = math.normalize(quaternion.EulerXYZ(0.06f, -0.05f, 0.04f * (b % 2))),
                        Scale = new float3(1f + offsetScale, 1f - 0.75f * offsetScale, 1f + 0.25f * offsetScale)
                    };

                var instances = new NativeArray<GpuInstance>(1, Allocator.Temp);
                instances[0] = new GpuInstance
                {
                    BoneBase = (uint)record.BoneBase,
                    BoneCount = (uint)boneCount,
                    PoseBase = 0,
                    MotionBase = 0,
                    MotionCount = (uint)motions.Length,
                    OffsetBase = 0,
                    OffsetCount = (uint)boneCount
                };
                var jobs = new NativeArray<GpuSkinJob>(1, Allocator.Temp);
                jobs[0] = new GpuSkinJob { Skin = 0, PoseBase = 0, OutputBase = 1 };
                using var cpuPoses = new NativeArray<float4x4>(0, Allocator.Temp);
                pipeline.Execute(instances, motions.AsArray(), cpuPoses, boneCount, jobs, 1 + boneCount, added);

                var poses = new float4x4[boneCount];
                pipeline.Poses.Buffer.GetData(poses, 0, 0, boneCount);

                var expectedPoses = new float3x4[boneCount];
                for (var b = 0; b < boneCount; b++)
                {
                    var local = Evaluation.Bone(ref skeleton.Value, clips, masks, view, b);
                    local = PoseAlgebra.Offset(local, new BonePose { Position = float3.zero, Rotation = added[b].Rotation, Scale = added[b].Scale });
                    var p = skeleton.Value.Bones[b].Parent;
                    var model = p >= 0 ? PoseAlgebra.Mul(expectedPoses[p], PoseAlgebra.Affine(local)) : PoseAlgebra.Affine(local);
                    model.c3 += added[b].Position;
                    expectedPoses[b] = model;
                    AssertMatrixNear(model, poses[b], 2e-3f);
                }

                motions.Dispose();
                added.Dispose();
                instances.Dispose();
                jobs.Dispose();
            }
            finally
            {
                DisposeRig(ref skeleton, clips, masks, ref skin);
            }
        }

        static (Entity rig, Entity skin) CreateRigAndSkin(EntityManager manager, BlobAssetReference<RigBlob> skeleton, ClipAsset[] clips, MaskAsset[] masks, BlobAssetReference<SkinBlob> skin)
        {
            var rig = manager.CreateEntity(typeof(Rig), typeof(TimeScale), typeof(PoseSlot), typeof(LocalToWorld));
            manager.SetComponentData(rig, new Rig { Value = skeleton });
            manager.SetComponentData(rig, new TimeScale { Value = 1f });
            manager.SetComponentData(rig, new LocalToWorld { Value = float4x4.identity });
            var clipBuf = manager.AddBuffer<ClipAsset>(rig);
            foreach (var c in clips) clipBuf.Add(c);
            var maskBuf = manager.AddBuffer<MaskAsset>(rig);
            foreach (var m in masks) maskBuf.Add(m);
            manager.AddBuffer<ClipState>(rig);
            var skinEntity = manager.CreateEntity(typeof(Skin), typeof(SkinBinding));
            manager.SetComponentData(skinEntity, new Skin { Value = skin, Rig = rig });
            return (rig, skinEntity);
        }

        [Test]
        public void ThousandInstancedSkinsHaveUniqueBindingsAndShaderBindings()
        {
            TestRigs.RequireGpu();
            const int count = 1000;
            const int bones = 49;
            BuildSyntheticRig(bones, false, false, true, out var skeleton, out var clips, out var masks, out var skin);
            using var world = new World("SA.PerfTest.Instancing1000");
            try
            {
                var manager = world.EntityManager;
                var rigProto = manager.CreateEntity(typeof(Rig), typeof(TimeScale), typeof(PoseSlot), typeof(LocalToWorld));
                manager.SetComponentData(rigProto, new Rig { Value = skeleton });
                manager.SetComponentData(rigProto, new TimeScale { Value = 1f });
                manager.SetComponentData(rigProto, new LocalToWorld { Value = float4x4.identity });
                var clipBuf = manager.AddBuffer<ClipAsset>(rigProto);
                foreach (var c in clips) clipBuf.Add(c);
                var maskBuf = manager.AddBuffer<MaskAsset>(rigProto);
                foreach (var m in masks) maskBuf.Add(m);
                var protoStates = manager.AddBuffer<ClipState>(rigProto);
                Playback.Play(ref protoStates, Names.ClipAt(clips, 0), PlayOptions.Default);

                var rigs = manager.Instantiate(rigProto, count, Allocator.Temp);
                var skinProto = manager.CreateEntity(typeof(Skin), typeof(SkinBinding));
                var skinEntities = manager.Instantiate(skinProto, count, Allocator.Temp);
                for (var i = 0; i < count; i++)
                {
                    manager.SetComponentData(skinEntities[i], new Skin { Value = skin, Rig = rigs[i] });
                    var s = manager.GetBuffer<ClipState>(rigs[i]);
                    var entry = s[0];
                    entry.Phase = (i % 100) * 0.01f;
                    s[0] = entry;
                }
                manager.DestroyEntity(rigProto);
                manager.DestroyEntity(skinProto);

                var playback = world.GetOrCreateSystem<PlaybackSystem>();
                var skinning = world.GetOrCreateSystemManaged<SkinningSystem>();
                world.SetTime(new TimeData(0.1, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.IsTrue(skinning.LayoutChanged);

                world.SetTime(new TimeData(0.1 + 1.0 / 60.0, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.IsFalse(skinning.LayoutChanged);

                var seen = new HashSet<uint>();
                for (var i = 0; i < count; i++)
                {
                    var binding = manager.GetComponentData<SkinBinding>(skinEntities[i]);
                    Assert.GreaterOrEqual(binding.MatrixBase, 1u);
                    Assert.GreaterOrEqual(binding.InfluenceBase, 1u);
                    Assert.IsTrue(seen.Add(binding.MatrixBase));
                    Assert.AreEqual(0u, (binding.MatrixBase - 1u) % bones);
                }
                Assert.AreEqual(count, seen.Count);

                var b0 = manager.GetComponentData<SkinBinding>(skinEntities[0]).MatrixBase;
                var b50 = manager.GetComponentData<SkinBinding>(skinEntities[50]).MatrixBase;
                var sentinel = new float4x4[1];
                var m0 = new float4x4[bones];
                var m50 = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(sentinel, 0, 0, 1);
                skinning.SkinMatrixBuffer.GetData(m0, 0, (int)b0, bones);
                skinning.SkinMatrixBuffer.GetData(m50, 0, (int)b50, bones);
                Assert.AreEqual(float4x4.identity, sentinel[0]);
                Assert.IsNotNull(skinning.SharedInfluenceBuffer);

                var maxDiff = 0f;
                for (var b = 0; b < bones; b++)
                    for (var col = 0; col < 4; col++)
                        maxDiff = math.max(maxDiff, math.cmax(math.abs(m0[b][col] - m50[b][col])));
                Assert.Greater(maxDiff, 1e-3f);

                var shader = AssetDatabase.LoadAssetAtPath<Shader>("Packages/com.sa.unity/Runtime/Shaders/Skinned Lit.shader");
                Assert.IsNotNull(shader);
                Assert.IsFalse(ShaderUtil.ShaderHasError(shader));
                Assert.GreaterOrEqual(shader.FindPropertyIndex("_SaSkin"), 0);
            }
            finally
            {
                DisposeRig(ref skeleton, clips, masks, ref skin);
            }
        }

        [Test]
        public void SteadyStateLayoutReusesSkinJobsAndInvalidatesOnMutations()
        {
            TestRigs.RequireGpu();
            const int bones = 16;
            BuildSyntheticRig(bones, false, false, true, out var skeleton, out var clips, out var masks, out var skin);
            using var world = new World("SA.PerfTest.LayoutCache");
            try
            {
                var manager = world.EntityManager;
                var rigList = new List<Entity>();
                var skinList = new List<Entity>();
                for (var i = 0; i < 8; i++)
                {
                    var (r, s) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                    var buf = manager.GetBuffer<ClipState>(r);
                    Playback.Play(ref buf, Names.ClipAt(clips, 0), PlayOptions.Default);
                    rigList.Add(r);
                    skinList.Add(s);
                }

                var playback = world.GetOrCreateSystem<PlaybackSystem>();
                var skinning = world.GetOrCreateSystemManaged<SkinningSystem>();

                world.SetTime(new TimeData(0.1, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.IsTrue(skinning.LayoutChanged);

                var b0 = (int)manager.GetComponentData<SkinBinding>(skinList[0]).MatrixBase;
                var beforePose = new float4x4[1];
                skinning.SkinMatrixBuffer.GetData(beforePose, 0, b0 + 5, 1);

                world.SetTime(new TimeData(0.1 + 1.0 / 60.0, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.IsFalse(skinning.LayoutChanged);

                var afterPose = new float4x4[1];
                skinning.SkinMatrixBuffer.GetData(afterPose, 0, b0 + 5, 1);
                var moved = 0f;
                for (var col = 0; col < 4; col++)
                    moved = math.max(moved, math.cmax(math.abs(beforePose[0][col] - afterPose[0][col])));
                Assert.Greater(moved, 1e-4f);

                var growStates = manager.GetBuffer<ClipState>(rigList[0]);
                Playback.Blend(ref growStates, new[] { Names.ClipAt(clips, 0), Names.ClipAt(clips, 1) }, new[] { 0.35f, 0.65f }, 0f, PlayOptions.Default);
                Playback.CrossFade(ref growStates, Names.ClipAt(clips, 2), 0f, PlayOptions.Default.WithLayer(1).WithMode(ClipMode.Additive).WithMask(Names.MaskAt(masks, 1)));
                world.SetTime(new TimeData(0.15, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.IsFalse(skinning.LayoutChanged);
                var grownMatrices = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(grownMatrices, 0, b0, bones);
                var grownView = manager.GetBuffer<ClipState>(rigList[0], true).AsNativeArray().AsReadOnlySpan();
                var grownExpected = new float3x4[bones];
                for (var b = 0; b < bones; b++)
                {
                    var lp = Evaluation.Bone(ref skeleton.Value, clips, masks, grownView, b);
                    var p = skeleton.Value.Bones[b].Parent;
                    grownExpected[b] = p >= 0 ? PoseAlgebra.Mul(grownExpected[p], PoseAlgebra.Affine(lp)) : PoseAlgebra.Affine(lp);
                }
                ref var svGrown = ref skin.Value;
                for (var k = 0; k < bones; k++)
                    AssertMatrixNear(PoseAlgebra.Mul(PoseAlgebra.Mul(svGrown.MeshFromRig, grownExpected[svGrown.Bones[k]]), svGrown.Bindposes[k]), grownMatrices[k]);

                RigControl.SetCulled(manager, rigList[2], true);
                world.SetTime(new TimeData(0.2, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.AreEqual(-1, skinning.PoseBase(rigList[2]));
                Assert.GreaterOrEqual(skinning.PoseBase(rigList[1]), 0);

                RigControl.SetCulled(manager, rigList[2], false);
                world.SetTime(new TimeData(0.25, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.GreaterOrEqual(skinning.PoseBase(rigList[2]), 0);

                manager.AddComponent<CpuEngine>(rigList[3]);
                world.SetTime(new TimeData(0.3, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.Greater(skinning.CpuPoseCount, 0);

                manager.SetComponentEnabled<CpuEngine>(rigList[3], false);
                world.SetTime(new TimeData(0.35, 1f / 60f));
                playback.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();
                Assert.AreEqual(0, skinning.CpuPoseCount);

                var (extraRig, extraSkin) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                var extraBuf = manager.GetBuffer<ClipState>(extraRig);
                Playback.Play(ref extraBuf, Names.ClipAt(clips, 0), PlayOptions.Default);
                skinning.Update();
                Assert.IsTrue(skinning.LayoutChanged);
                skinning.Update();
                Assert.IsFalse(skinning.LayoutChanged);

                manager.DestroyEntity(extraSkin);
                manager.DestroyEntity(extraRig);
                skinning.Update();
                Assert.IsTrue(skinning.LayoutChanged);
                var remainingBases = new HashSet<uint>();
                for (var i = 0; i < 8; i++)
                {
                    Assert.GreaterOrEqual(skinning.PoseBase(rigList[i]), 0);
                    var b = manager.GetComponentData<SkinBinding>(skinList[i]).MatrixBase;
                    Assert.GreaterOrEqual(b, 1u);
                    Assert.LessOrEqual(b, (uint)(8 * bones));
                    Assert.IsTrue(remainingBases.Add(b));
                }

                var currentSkin = manager.GetComponentData<Skin>(skinList[0]);
                manager.SetComponentData(skinList[0], currentSkin);
                skinning.Update();
                Assert.IsTrue(skinning.LayoutChanged);
            }
            finally
            {
                DisposeRig(ref skeleton, clips, masks, ref skin);
            }
        }

        [Test]
        public void RigCulledFreezesGpuAndCpuPosesWhileAdvancingPhase()
        {
            TestRigs.RequireGpu();
            const int bones = 16;
            BuildSyntheticRig(bones, false, false, true, out var skeleton, out var clips, out var masks, out var skin);
            using var world = new World("SA.PerfTest.Culled");
            try
            {
                var manager = world.EntityManager;
                var (gpuRig, gpuSkin) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                var gpuStates = manager.GetBuffer<ClipState>(gpuRig);
                Playback.Play(ref gpuStates, Names.ClipAt(clips, 0), PlayOptions.Default);

                var cpuRig = manager.CreateEntity(typeof(Rig), typeof(TimeScale), typeof(PoseSlot), typeof(LocalToWorld), typeof(CpuEngine));
                manager.SetComponentData(cpuRig, new Rig { Value = skeleton });
                manager.SetComponentData(cpuRig, new TimeScale { Value = 1f });
                manager.SetComponentData(cpuRig, new LocalToWorld { Value = float4x4.identity });
                var cb = manager.AddBuffer<ClipAsset>(cpuRig);
                foreach (var c in clips) cb.Add(c);
                var mb = manager.AddBuffer<MaskAsset>(cpuRig);
                foreach (var m in masks) mb.Add(m);
                var cs = manager.AddBuffer<ClipState>(cpuRig);
                Playback.Play(ref cs, Names.ClipAt(clips, 0), PlayOptions.Default);
                var boneBuf = manager.AddBuffer<BoneEntity>(cpuRig);
                var boneEntities = new Entity[bones];
                for (var b = 0; b < bones; b++)
                {
                    boneEntities[b] = manager.CreateEntity(typeof(LocalTransform), typeof(PoseDriven));
                    manager.SetComponentData(boneEntities[b], LocalTransform.Identity);
                    boneBuf.Add(new BoneEntity { Value = boneEntities[b] });
                }

                var playback = world.GetOrCreateSystem<PlaybackSystem>();
                var cpuPose = world.GetOrCreateSystem<CpuPoseSystem>();
                var skinning = world.GetOrCreateSystemManaged<SkinningSystem>();

                var elapsed = 0.0;
                for (var i = 0; i < 4; i++)
                {
                    elapsed += 1.0 / 60.0;
                    world.SetTime(new TimeData(elapsed, 1f / 60f));
                    playback.Update(world.Unmanaged);
                    cpuPose.Update(world.Unmanaged);
                    manager.CompleteAllTrackedJobs();
                    skinning.Update();
                }

                var gpuBindingBefore = manager.GetComponentData<SkinBinding>(gpuSkin);
                var frozenGpu = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(frozenGpu, 0, (int)gpuBindingBefore.MatrixBase, bones);
                var frozenCpu = manager.GetComponentData<LocalTransform>(boneEntities[5]);
                var phaseBefore = manager.GetBuffer<ClipState>(gpuRig)[0].Phase;

                RigControl.SetCulled(manager, gpuRig, true);
                RigControl.SetCulled(manager, cpuRig, true);
                Assert.IsTrue(RigControl.IsCulled(manager, gpuRig));
                Assert.IsTrue(RigControl.IsCulled(manager, cpuRig));

                for (var i = 0; i < 12; i++)
                {
                    elapsed += 1.0 / 60.0;
                    world.SetTime(new TimeData(elapsed, 1f / 60f));
                    playback.Update(world.Unmanaged);
                    cpuPose.Update(world.Unmanaged);
                    manager.CompleteAllTrackedJobs();
                    skinning.Update();
                }

                Assert.Greater(manager.GetBuffer<ClipState>(gpuRig)[0].Phase, phaseBefore);
                Assert.Greater(manager.GetBuffer<ClipState>(cpuRig)[0].Phase, phaseBefore);
                var gpuBindingDuring = manager.GetComponentData<SkinBinding>(gpuSkin);
                Assert.AreEqual(gpuBindingBefore.MatrixBase, gpuBindingDuring.MatrixBase);
                Assert.AreEqual(gpuBindingBefore.InfluenceBase, gpuBindingDuring.InfluenceBase);
                var duringGpu = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(duringGpu, 0, (int)gpuBindingDuring.MatrixBase, bones);
                for (var b = 0; b < bones; b++)
                    Assert.AreEqual(frozenGpu[b], duringGpu[b]);
                Assert.AreEqual(frozenCpu.Rotation, manager.GetComponentData<LocalTransform>(boneEntities[5]).Rotation);

                RigControl.SetCulled(manager, gpuRig, false);
                RigControl.SetCulled(manager, cpuRig, false);
                elapsed += 1.0 / 60.0;
                world.SetTime(new TimeData(elapsed, 1f / 60f));
                playback.Update(world.Unmanaged);
                cpuPose.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                skinning.Update();

                var unculledGpu = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(unculledGpu, 0, (int)manager.GetComponentData<SkinBinding>(gpuSkin).MatrixBase, bones);
                var gpuStateView = manager.GetBuffer<ClipState>(gpuRig, true).AsNativeArray().AsReadOnlySpan();
                var expectedPoses = new float3x4[bones];
                for (var b = 0; b < bones; b++)
                {
                    var lp = Evaluation.Bone(ref skeleton.Value, clips, masks, gpuStateView, b);
                    var p = skeleton.Value.Bones[b].Parent;
                    expectedPoses[b] = p >= 0 ? PoseAlgebra.Mul(expectedPoses[p], PoseAlgebra.Affine(lp)) : PoseAlgebra.Affine(lp);
                }
                ref var sv = ref skin.Value;
                for (var k = 0; k < bones; k++)
                    AssertMatrixNear(PoseAlgebra.Mul(PoseAlgebra.Mul(sv.MeshFromRig, expectedPoses[sv.Bones[k]]), sv.Bindposes[k]), unculledGpu[k]);

                var cpuExpected = Evaluation.Bone(ref skeleton.Value, clips, masks, manager.GetBuffer<ClipState>(cpuRig, true).AsNativeArray().AsReadOnlySpan(), 5);
                var cpuActual = manager.GetComponentData<LocalTransform>(boneEntities[5]);
                Assert.LessOrEqual(math.distance(cpuExpected.Position, cpuActual.Position), 1e-4f);
            }
            finally
            {
                DisposeRig(ref skeleton, clips, masks, ref skin);
            }
        }

        [Test]
        public void TwoWorldsSharingGpuSkinResourcesInvalidateLayoutOnBufferGrowth()
        {
            TestRigs.RequireGpu();
            BuildSyntheticRig(16, false, false, true, out var smallSkel, out var smallClips, out var smallMasks, out var smallSkin);
            BuildSyntheticRig(96, false, false, true, out var bigSkel, out var bigClips, out var bigMasks, out var bigSkin);
            using var worldA = new World("SA.PerfTest.WorldA");
            using var worldB = new World("SA.PerfTest.WorldB");
            try
            {
                var mA = worldA.EntityManager;
                var (rigA, skinA) = CreateRigAndSkin(mA, smallSkel, smallClips, smallMasks, smallSkin);
                var stA = mA.GetBuffer<ClipState>(rigA);
                Playback.Play(ref stA, Names.ClipAt(smallClips, 0), PlayOptions.Default);

                var playbackA = worldA.GetOrCreateSystem<PlaybackSystem>();
                var skinningA = worldA.GetOrCreateSystemManaged<SkinningSystem>();

                worldA.SetTime(new TimeData(0.1, 1f / 60f));
                playbackA.Update(worldA.Unmanaged);
                mA.CompleteAllTrackedJobs();
                skinningA.Update();
                Assert.IsTrue(skinningA.LayoutChanged);
                var baseA1 = managerBindingBase(mA, skinA);

                worldA.SetTime(new TimeData(0.12, 1f / 60f));
                playbackA.Update(worldA.Unmanaged);
                mA.CompleteAllTrackedJobs();
                skinningA.Update();
                Assert.IsFalse(skinningA.LayoutChanged);

                var mB = worldB.EntityManager;
                for (var i = 0; i < 40; i++)
                {
                    var (rB, _) = CreateRigAndSkin(mB, bigSkel, bigClips, bigMasks, bigSkin);
                    var stB = mB.GetBuffer<ClipState>(rB);
                    Playback.Play(ref stB, Names.ClipAt(bigClips, 0), PlayOptions.Default);
                }
                var playbackB = worldB.GetOrCreateSystem<PlaybackSystem>();
                var skinningB = worldB.GetOrCreateSystemManaged<SkinningSystem>();
                worldB.SetTime(new TimeData(0.2, 1f / 60f));
                playbackB.Update(worldB.Unmanaged);
                mB.CompleteAllTrackedJobs();
                skinningB.Update();

                worldA.SetTime(new TimeData(0.22, 1f / 60f));
                playbackA.Update(worldA.Unmanaged);
                mA.CompleteAllTrackedJobs();
                skinningA.Update();
                var baseAAfterB = managerBindingBase(mA, skinA);
                var matSteady = new float4x4[16];
                skinningA.SkinMatrixBuffer.GetData(matSteady, 0, (int)baseAAfterB, 16);
                var viewSteady = mA.GetBuffer<ClipState>(rigA, true).AsNativeArray().AsReadOnlySpan();
                var expectedSteady = new float3x4[16];
                for (var b = 0; b < 16; b++)
                {
                    var lp = Evaluation.Bone(ref smallSkel.Value, smallClips, smallMasks, viewSteady, b);
                    var p = smallSkel.Value.Bones[b].Parent;
                    expectedSteady[b] = p >= 0 ? PoseAlgebra.Mul(expectedSteady[p], PoseAlgebra.Affine(lp)) : PoseAlgebra.Affine(lp);
                }
                ref var svSteady = ref smallSkin.Value;
                for (var k = 0; k < 16; k++)
                    AssertMatrixNear(PoseAlgebra.Mul(PoseAlgebra.Mul(svSteady.MeshFromRig, expectedSteady[svSteady.Bones[k]]), svSteady.Bindposes[k]), matSteady[k]);

                var extraRig = CreateRigAndSkin(mA, bigSkel, bigClips, bigMasks, bigSkin);
                var stExtra = mA.GetBuffer<ClipState>(extraRig.rig);
                Playback.Play(ref stExtra, Names.ClipAt(bigClips, 0), PlayOptions.Default);

                worldA.SetTime(new TimeData(0.25, 1f / 60f));
                playbackA.Update(worldA.Unmanaged);
                mA.CompleteAllTrackedJobs();
                skinningA.Update();
                Assert.IsTrue(skinningA.LayoutChanged);
                var baseA2 = managerBindingBase(mA, skinA);
                Assert.Greater(baseA2, baseA1);

                var mat = new float4x4[16];
                skinningA.SkinMatrixBuffer.GetData(mat, 0, (int)baseA2, 16);
                var view = mA.GetBuffer<ClipState>(rigA, true).AsNativeArray().AsReadOnlySpan();
                var expectedPoses = new float3x4[16];
                for (var b = 0; b < 16; b++)
                {
                    var lp = Evaluation.Bone(ref smallSkel.Value, smallClips, smallMasks, view, b);
                    var p = smallSkel.Value.Bones[b].Parent;
                    expectedPoses[b] = p >= 0 ? PoseAlgebra.Mul(expectedPoses[p], PoseAlgebra.Affine(lp)) : PoseAlgebra.Affine(lp);
                }
                ref var sv = ref smallSkin.Value;
                for (var k = 0; k < 16; k++)
                    AssertMatrixNear(PoseAlgebra.Mul(PoseAlgebra.Mul(sv.MeshFromRig, expectedPoses[sv.Bones[k]]), sv.Bindposes[k]), mat[k]);
            }
            finally
            {
                DisposeRig(ref smallSkel, smallClips, smallMasks, ref smallSkin);
                DisposeRig(ref bigSkel, bigClips, bigMasks, ref bigSkin);
            }
        }

        static uint managerBindingBase(EntityManager manager, Entity skinEntity) =>
            manager.GetComponentData<SkinBinding>(skinEntity).MatrixBase;
    }
}
