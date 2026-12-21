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
            out BlobAssetReference<RigBlob> skeleton, out ClipAsset[] clips, out MaskAsset[] masks, out BlobAssetReference<SkinBlob> skin, bool reverse = false)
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
                        Parent = reverse ? (b + 1 == boneCount ? -1 : b + 1) : parent,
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
            Assert.AreEqual(16, UnsafeUtility.SizeOf<GpuPaletteCopy>());
        }

        [TestCase(49, false, 1)]
        [TestCase(64, false, 1)]
        [TestCase(49, false, 4096)]
        [TestCase(64, true, 4097)]
        [TestCase(65, true, 1)]
        [TestCase(68, true, 1)]
        [TestCase(96, true, 1)]
        [TestCase(128, false, 1)]
        [TestCase(129, true, 1)]
        [TestCase(140, false, 1)]
        public void MultiBoneRigPathsMatchCpuEvaluationAndSkinning(int boneCount, bool humanoidBranching, int count)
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

                var instances = new NativeArray<GpuInstance>(count, Allocator.Temp);
                for (var index = 0; index < count; index++)
                    instances[index] = new GpuInstance
                    {
                        BoneBase = (uint)record.BoneBase,
                        BoneCount = (uint)boneCount,
                        PoseBase = (uint)(index * boneCount),
                        MotionCount = (uint)motions.Length
                    };
                int last = (count - 1) * boneCount;
                var jobs = new NativeArray<GpuSkinJob>(1, Allocator.Temp);
                jobs[0] = new GpuSkinJob { Skin = 0, PoseBase = (uint)last, OutputBase = 1 };
                using var offsets = new NativeArray<BonePose>(0, Allocator.Temp);
                using var cpuPoses = new NativeArray<float4x4>(0, Allocator.Temp);
                pipeline.Execute(instances, motions.AsArray(), cpuPoses, count * boneCount, jobs, 1 + boneCount, offsets, maxRigBones: boneCount);

                var poses = new float4x4[boneCount];
                var matrices = new float4x4[1 + boneCount];
                pipeline.Poses.Buffer.GetData(poses, 0, last, boneCount);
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
        [TestCase(65)]
        [TestCase(128)]
        [TestCase(129)]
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
                pipeline.Execute(instances, motions.AsArray(), cpuPoses, boneCount, jobs, 1 + boneCount, added, maxRigBones: boneCount);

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

        [TestCase(49, false)]
        [TestCase(66, true)]
        [TestCase(129, false)]
        public void DirectBurstPaletteAndGpuAgreeAcrossCullingAndEngineChanges(int bones, bool reverse)
        {
            TestRigs.RequireGpu();
            BuildSyntheticRig(bones, !reverse, true, true, out var skeleton, out var clips, out var masks, out var skin, reverse);
            using var world = new World("SA.PaletteSampling");
            try
            {
                var manager = world.EntityManager;
                var (gpu, gpuSkin) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                var (cpu, cpuSkin) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                foreach (var actor in new[] { gpu, cpu })
                {
                    var states = manager.GetBuffer<ClipState>(actor);
                    Playback.Blend(ref states, new[] { Names.ClipAt(clips, 0), Names.ClipAt(clips, 1) },
                        new[] { .28f, .72f }, 0f, PlayOptions.Default);
                    Playback.Play(ref states, Names.ClipAt(clips, 2),
                        PlayOptions.Default.WithLayer(1).WithMode(ClipMode.Additive).WithMask(Names.MaskAt(masks, 1)).WithMirror(true));
                    Playback.Step(ref states, clips, .17f);
                    manager.AddComponentData(actor, new RecentFrames { Offsets = RecentFrames.Added });
                    var offsets = manager.AddBuffer<GpuBoneTransition>(actor);
                    for (int b = 0; b < bones; b++)
                        offsets.Add(new GpuBoneTransition
                        {
                            Added = new BonePose { Rotation = quaternion.RotateX(.01f), Scale = new float3(1), Position = new float3(.002f, 0, .003f) }
                        });
                }
                manager.AddComponent<CpuPaletteSampling>(cpu);
                var system = world.GetOrCreateSystemManaged<SkinningSystem>();
                var gpuValues = new float4x4[bones];
                var cpuValues = new float4x4[bones];
                void Check(int cpuCount)
                {
                    system.Update();
                    Assert.AreEqual(cpuCount, system.CpuPoseCount);
                    int gpuBase = (int)manager.GetComponentData<SkinBinding>(gpuSkin).MatrixBase;
                    int cpuBase = (int)manager.GetComponentData<SkinBinding>(cpuSkin).MatrixBase;
                    Assert.AreNotEqual(gpuBase, cpuBase);
                    system.SkinMatrixBuffer.GetData(gpuValues, 0, gpuBase, bones);
                    system.SkinMatrixBuffer.GetData(cpuValues, 0, cpuBase, bones);
                    for (int i = 0; i < bones; i++)
                        AssertMatrixNear(PoseAlgebra.Affine(gpuValues[i]), cpuValues[i]);
                }
                Check(bones);
                RigControl.SetCulled(manager, cpu, true);
                system.Update();
                Assert.AreEqual(0, system.CpuPoseCount);
                RigControl.SetCulled(manager, cpu, false);
                Check(bones);
                manager.RemoveComponent<CpuPaletteSampling>(cpu);
                Check(0);
                manager.AddComponent<CpuPaletteSampling>(gpu);
                Check(bones);
                manager.RemoveComponent<RecentFrames>(gpu);
                manager.RemoveComponent<RecentFrames>(cpu);
                Check(bones);
                Check(bones);
            }
            finally
            {
                DisposeRig(ref skeleton, clips, masks, ref skin);
            }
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
                    boneEntities[b] = manager.CreateEntity(typeof(LocalTransform), typeof(PostTransformMatrix), typeof(PoseDriven));
                    manager.SetComponentData(boneEntities[b], LocalTransform.Identity);
                    manager.SetComponentData(boneEntities[b], new PostTransformMatrix { Value = float4x4.identity });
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

        static void AssertPalettesBitEqual(float4x4[] expected, float4x4[] actual)
        {
            Assert.AreEqual(expected.Length, actual.Length);
            for (var i = 0; i < expected.Length; i++)
                Assert.IsTrue(expected[i].Equals(actual[i]), $"Matrix mismatch at bone {i}");
        }

        [Test]
        public void CulledSkinUsesZeroFallbackBeforeFirstUpdateAndPreservesPaletteAcrossMoves()
        {
            TestRigs.RequireGpu();
            const int bones = 16;
            BuildSyntheticRig(bones, false, false, true, out var skeleton, out var clips, out var masks, out var skin);
            BuildSyntheticRig(96, false, false, true, out var bigSkel, out var bigClips, out var bigMasks, out var bigSkin);
            using var world = new World("SA.PerfTest.CulledPalette");
            using var worldB = new World("SA.PerfTest.CulledPaletteGrower");
            try
            {
                var manager = world.EntityManager;
                var (rigA, skinA) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                var (rigCulledBirth, skinCulledBirth) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                var (rigFrozen1, skinFrozen1) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                var (rigFrozen2, skinFrozen2) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);

                foreach (var (r, phase) in new[] { (rigA, 0.05f), (rigCulledBirth, 0.2f), (rigFrozen1, 0.35f), (rigFrozen2, 0.7f) })
                {
                    var buf = manager.GetBuffer<ClipState>(r);
                    Playback.Play(ref buf, Names.ClipAt(clips, 0), PlayOptions.Default);
                    var s = buf[0];
                    s.Phase = phase;
                    buf[0] = s;
                }
                RigControl.SetCulled(manager, rigCulledBirth, true);

                var playback = world.GetOrCreateSystem<PlaybackSystem>();
                var skinning = world.GetOrCreateSystemManaged<SkinningSystem>();
                var elapsed = 0.0;
                void TickA()
                {
                    elapsed += 1.0 / 60.0;
                    world.SetTime(new TimeData(elapsed, 1f / 60f));
                    playback.Update(world.Unmanaged);
                    manager.CompleteAllTrackedJobs();
                    skinning.Update();
                }

                TickA();
                TickA();
                var birthBinding = manager.GetComponentData<SkinBinding>(skinCulledBirth);
                Assert.AreEqual(0u, birthBinding.MatrixBase);
                Assert.AreEqual(0u, birthBinding.InfluenceBase);

                var b1Initial = (int)manager.GetComponentData<SkinBinding>(skinFrozen1).MatrixBase;
                var b2Initial = (int)manager.GetComponentData<SkinBinding>(skinFrozen2).MatrixBase;
                Assert.Greater(b1Initial, 0);
                Assert.Greater(b2Initial, b1Initial);
                var expectedFrozen1 = new float4x4[bones];
                var expectedFrozen2 = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(expectedFrozen1, 0, b1Initial, bones);
                skinning.SkinMatrixBuffer.GetData(expectedFrozen2, 0, b2Initial, bones);

                RigControl.SetCulled(manager, rigFrozen1, true);
                RigControl.SetCulled(manager, rigFrozen2, true);
                TickA();
                TickA();

                manager.DestroyEntity(skinA);
                manager.DestroyEntity(rigA);
                TickA();

                birthBinding = manager.GetComponentData<SkinBinding>(skinCulledBirth);
                Assert.AreEqual(0u, birthBinding.MatrixBase);
                Assert.AreEqual(0u, birthBinding.InfluenceBase);

                var b1Shifted = (int)manager.GetComponentData<SkinBinding>(skinFrozen1).MatrixBase;
                var b2Shifted = (int)manager.GetComponentData<SkinBinding>(skinFrozen2).MatrixBase;
                Assert.Greater(b1Shifted, 0);
                Assert.Greater(b2Shifted, 0);
                Assert.Less(b2Shifted, b2Initial);
                Assert.LessOrEqual(b1Shifted, b1Initial);
                var actualFrozen1 = new float4x4[bones];
                var actualFrozen2 = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(actualFrozen1, 0, b1Shifted, bones);
                skinning.SkinMatrixBuffer.GetData(actualFrozen2, 0, b2Shifted, bones);
                AssertPalettesBitEqual(expectedFrozen1, actualFrozen1);
                AssertPalettesBitEqual(expectedFrozen2, actualFrozen2);

                var mB = worldB.EntityManager;
                for (var i = 0; i < 40; i++)
                {
                    var (rB, _) = CreateRigAndSkin(mB, bigSkel, bigClips, bigMasks, bigSkin);
                    var stB = mB.GetBuffer<ClipState>(rB);
                    Playback.Play(ref stB, Names.ClipAt(bigClips, 0), PlayOptions.Default);
                }
                worldB.SetTime(new TimeData(0.2, 1f / 60f));
                worldB.GetOrCreateSystem<PlaybackSystem>().Update(worldB.Unmanaged);
                mB.CompleteAllTrackedJobs();
                worldB.GetOrCreateSystemManaged<SkinningSystem>().Update();

                var (extraRig, _) = CreateRigAndSkin(manager, bigSkel, bigClips, bigMasks, bigSkin);
                var stExtra = manager.GetBuffer<ClipState>(extraRig);
                Playback.Play(ref stExtra, Names.ClipAt(bigClips, 0), PlayOptions.Default);
                TickA();

                var b1Grown = (int)manager.GetComponentData<SkinBinding>(skinFrozen1).MatrixBase;
                var b2Grown = (int)manager.GetComponentData<SkinBinding>(skinFrozen2).MatrixBase;
                Assert.Greater(b1Grown, b1Shifted);
                Assert.Greater(b2Grown, b2Shifted);
                skinning.SkinMatrixBuffer.GetData(actualFrozen1, 0, b1Grown, bones);
                skinning.SkinMatrixBuffer.GetData(actualFrozen2, 0, b2Grown, bones);
                AssertPalettesBitEqual(expectedFrozen1, actualFrozen1);
                AssertPalettesBitEqual(expectedFrozen2, actualFrozen2);

                RigControl.SetCulled(manager, rigCulledBirth, false);
                TickA();
                var unculledBinding = manager.GetComponentData<SkinBinding>(skinCulledBirth);
                Assert.Greater(unculledBinding.MatrixBase, 0u);
                Assert.Greater(unculledBinding.InfluenceBase, 0u);
                var birthMatrices = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(birthMatrices, 0, (int)unculledBinding.MatrixBase, bones);
                var birthView = manager.GetBuffer<ClipState>(rigCulledBirth, true).AsNativeArray().AsReadOnlySpan();
                var expectedBirthPoses = new float3x4[bones];
                for (var b = 0; b < bones; b++)
                {
                    var lp = Evaluation.Bone(ref skeleton.Value, clips, masks, birthView, b);
                    var p = skeleton.Value.Bones[b].Parent;
                    expectedBirthPoses[b] = p >= 0 ? PoseAlgebra.Mul(expectedBirthPoses[p], PoseAlgebra.Affine(lp)) : PoseAlgebra.Affine(lp);
                }
                ref var sv = ref skin.Value;
                for (var k = 0; k < bones; k++)
                    AssertMatrixNear(PoseAlgebra.Mul(PoseAlgebra.Mul(sv.MeshFromRig, expectedBirthPoses[sv.Bones[k]]), sv.Bindposes[k]), birthMatrices[k]);

                var (newCulledRig, _) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                RigControl.SetCulled(manager, newCulledRig, true);
                manager.SetComponentData(skinFrozen1, new Skin { Value = skin, Rig = newCulledRig });
                TickA();
                var reassignedBinding = manager.GetComponentData<SkinBinding>(skinFrozen1);
                Assert.AreEqual(0u, reassignedBinding.MatrixBase);
                Assert.AreEqual(0u, reassignedBinding.InfluenceBase);
            }
            finally
            {
                DisposeRig(ref skeleton, clips, masks, ref skin);
                DisposeRig(ref bigSkel, bigClips, bigMasks, ref bigSkin);
            }
        }

        [Test]
        public void CulledCpuAndGpuInertialTransitionsStayInLockstepAfterUnculling()
        {
            TestRigs.RequireGpu();
            const int bones = 16;
            const float frame = 1f / 60f;
            const float duration = 0.5f;
            BuildSyntheticRig(bones, false, false, true, out var skeleton, out var clips, out var masks, out var skin);
            using var world = new World("SA.PerfTest.CulledTransitions");
            try
            {
                var manager = world.EntityManager;
                var cpuRig = manager.CreateEntity(typeof(Rig), typeof(TimeScale), typeof(PoseSlot), typeof(LocalToWorld), typeof(CpuEngine), typeof(TransitionIntent));
                manager.SetComponentData(cpuRig, new Rig { Value = skeleton });
                manager.SetComponentData(cpuRig, new TimeScale { Value = 1f });
                manager.SetComponentData(cpuRig, new LocalToWorld { Value = float4x4.identity });
                var cpuClips = manager.AddBuffer<ClipAsset>(cpuRig);
                foreach (var c in clips) cpuClips.Add(c);
                var cpuMasks = manager.AddBuffer<MaskAsset>(cpuRig);
                foreach (var m in masks) cpuMasks.Add(m);
                manager.AddBuffer<ClipState>(cpuRig);
                manager.AddBuffer<BoneTransition>(cpuRig).Resize(bones, NativeArrayOptions.ClearMemory);
                var boneBuf = manager.AddBuffer<BoneEntity>(cpuRig);
                var boneEntities = new Entity[bones];
                for (var b = 0; b < bones; b++)
                {
                    boneEntities[b] = manager.CreateEntity(typeof(LocalTransform), typeof(PostTransformMatrix), typeof(PoseDriven));
                    manager.SetComponentData(boneEntities[b], LocalTransform.Identity);
                    manager.SetComponentData(boneEntities[b], new PostTransformMatrix { Value = float4x4.identity });
                    boneBuf.Add(new BoneEntity { Value = boneEntities[b] });
                }

                var (gpuRig, gpuSkin) = CreateRigAndSkin(manager, skeleton, clips, masks, skin);
                manager.AddBuffer<TransitionIntent>(gpuRig);
                manager.AddBuffer<RecentClipState>(gpuRig);
                manager.AddComponentData(gpuRig, new RecentFrames());
                manager.AddBuffer<GpuBoneTransition>(gpuRig).Resize(bones, NativeArrayOptions.ClearMemory);

                var playback = world.GetOrCreateSystem<PlaybackSystem>();
                var cpuPose = world.GetOrCreateSystem<CpuPoseSystem>();
                var gpuTransitions = world.GetOrCreateSystem<GpuTransitionSystem>();
                var skinning = world.GetOrCreateSystemManaged<SkinningSystem>();

                var elapsed = 0.0;
                void Tick()
                {
                    elapsed += frame;
                    world.SetTime(new TimeData(elapsed, frame));
                    playback.Update(world.Unmanaged);
                    cpuPose.Update(world.Unmanaged);
                    gpuTransitions.Update(world.Unmanaged);
                    manager.CompleteAllTrackedJobs();
                    skinning.Update();
                }

                void Request(uint key, int clip, float seconds)
                {
                    foreach (var owner in new[] { cpuRig, gpuRig })
                    {
                        var states = manager.GetBuffer<ClipState>(owner);
                        var intents = manager.GetBuffer<TransitionIntent>(owner);
                        TransitionPlayback.Play(ref states, ref intents, key, Names.ClipAt(clips, clip), seconds, PlayOptions.Default);
                    }
                }

                float4x4[] ReadCpuSkinMatrices()
                {
                    var model = new float3x4[bones];
                    for (var b = 0; b < bones; b++)
                    {
                        var lt = manager.GetComponentData<LocalTransform>(boneEntities[b]);
                        var pt = manager.GetComponentData<PostTransformMatrix>(boneEntities[b]);
                        var localAffine = PoseAlgebra.Affine(math.mul(float4x4.TRS(lt.Position, lt.Rotation, lt.Scale), pt.Value));
                        var p = skeleton.Value.Bones[b].Parent;
                        model[b] = p >= 0 ? PoseAlgebra.Mul(model[p], localAffine) : localAffine;
                    }
                    ref var sv = ref skin.Value;
                    var result = new float4x4[bones];
                    for (var k = 0; k < bones; k++)
                        result[k] = GpuFrame.Pack(PoseAlgebra.Mul(PoseAlgebra.Mul(sv.MeshFromRig, model[sv.Bones[k]]), sv.Bindposes[k]));
                    return result;
                }

                void AssertGpuMatchesCpu(float tolerance = 2e-3f)
                {
                    var expected = ReadCpuSkinMatrices();
                    var gpuBase = (int)manager.GetComponentData<SkinBinding>(gpuSkin).MatrixBase;
                    Assert.Greater(gpuBase, 0);
                    var actual = new float4x4[bones];
                    skinning.SkinMatrixBuffer.GetData(actual, 0, gpuBase, bones);
                    for (var k = 0; k < bones; k++)
                        for (var col = 0; col < 4; col++)
                            Assert.LessOrEqual(math.cmax(math.abs(expected[k][col] - actual[k][col])), tolerance);
                }

                Request(1u, 0, duration);
                for (var i = 0; i < 10; i++)
                    Tick();
                Request(2u, 1, duration);
                for (var i = 0; i < 6; i++)
                    Tick();
                AssertGpuMatchesCpu();

                var cpuElapsedBefore = manager.GetBuffer<BoneTransition>(cpuRig)[5].Elapsed;
                var gpuElapsedBefore = manager.GetBuffer<GpuBoneTransition>(gpuRig)[5].Elapsed;
                Assert.Greater(gpuElapsedBefore, 0f);
                Assert.Less(gpuElapsedBefore, 0.2f);
                Assert.AreEqual(cpuElapsedBefore, gpuElapsedBefore, 1e-5f);

                var frozenBase = (int)manager.GetComponentData<SkinBinding>(gpuSkin).MatrixBase;
                var frozenGpu = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(frozenGpu, 0, frozenBase, bones);
                var frozenCpu = manager.GetComponentData<LocalTransform>(boneEntities[5]);

                RigControl.SetCulled(manager, cpuRig, true);
                RigControl.SetCulled(manager, gpuRig, true);
                for (var i = 0; i < 45; i++)
                    Tick();

                Assert.AreEqual(cpuElapsedBefore, manager.GetBuffer<BoneTransition>(cpuRig)[5].Elapsed, 1e-6f);
                Assert.AreEqual(gpuElapsedBefore, manager.GetBuffer<GpuBoneTransition>(gpuRig)[5].Elapsed, 1e-6f);
                var duringGpu = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(duringGpu, 0, (int)manager.GetComponentData<SkinBinding>(gpuSkin).MatrixBase, bones);
                AssertPalettesBitEqual(frozenGpu, duringGpu);
                Assert.AreEqual(frozenCpu.Rotation, manager.GetComponentData<LocalTransform>(boneEntities[5]).Rotation);

                RigControl.SetCulled(manager, cpuRig, false);
                RigControl.SetCulled(manager, gpuRig, false);
                Tick();

                var cpuResumed = manager.GetBuffer<BoneTransition>(cpuRig)[5].Elapsed;
                var gpuResumed = manager.GetBuffer<GpuBoneTransition>(gpuRig)[5].Elapsed;
                Assert.Less(cpuResumed, duration);
                Assert.Less(gpuResumed, duration);
                Assert.AreEqual(cpuResumed, gpuResumed, 1e-5f);
                AssertGpuMatchesCpu();

                var rawView = manager.GetBuffer<ClipState>(gpuRig, true).AsNativeArray().AsReadOnlySpan();
                var rawPoses = new float3x4[bones];
                for (var b = 0; b < bones; b++)
                {
                    var lp = Evaluation.Bone(ref skeleton.Value, clips, masks, rawView, b);
                    var p = skeleton.Value.Bones[b].Parent;
                    rawPoses[b] = p >= 0 ? PoseAlgebra.Mul(rawPoses[p], PoseAlgebra.Affine(lp)) : PoseAlgebra.Affine(lp);
                }
                ref var svRaw = ref skin.Value;
                var gpuResumeMats = new float4x4[bones];
                skinning.SkinMatrixBuffer.GetData(gpuResumeMats, 0, (int)manager.GetComponentData<SkinBinding>(gpuSkin).MatrixBase, bones);
                var diffFromRaw = 0f;
                for (var k = 0; k < bones; k++)
                {
                    var rawMat = GpuFrame.Pack(PoseAlgebra.Mul(PoseAlgebra.Mul(svRaw.MeshFromRig, rawPoses[svRaw.Bones[k]]), svRaw.Bindposes[k]));
                    for (var col = 0; col < 4; col++)
                        diffFromRaw = math.max(diffFromRaw, math.cmax(math.abs(rawMat[col] - gpuResumeMats[k][col])));
                }
                Assert.Greater(diffFromRaw, 5e-3f);

                for (var i = 0; i < 40; i++)
                    Tick();
                AssertGpuMatchesCpu();
                Assert.AreEqual(0, manager.GetComponentData<RecentFrames>(gpuRig).Offsets & RecentFrames.Added);

                RigControl.SetCulled(manager, cpuRig, true);
                RigControl.SetCulled(manager, gpuRig, true);
                Request(3u, 2, 0.4f);
                for (var i = 0; i < 10; i++)
                    Tick();
                Assert.IsTrue(manager.GetBuffer<TransitionIntent>(cpuRig)[0].Pending);
                Assert.IsTrue(manager.GetBuffer<TransitionIntent>(gpuRig)[0].Pending);

                RigControl.SetCulled(manager, cpuRig, false);
                RigControl.SetCulled(manager, gpuRig, false);
                Tick();
                Assert.IsFalse(manager.GetBuffer<TransitionIntent>(cpuRig)[0].Pending);
                Assert.IsFalse(manager.GetBuffer<TransitionIntent>(gpuRig)[0].Pending);
                AssertGpuMatchesCpu();
            }
            finally
            {
                DisposeRig(ref skeleton, clips, masks, ref skin);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SmallRigWithDeepBranchAndInvalidParentDoesNotReadOutOfBounds(bool allSmallRigs)
        {
            TestRigs.RequireGpu();
            const int boneCount = 16;
            BuildSyntheticRig(boneCount, false, false, true, out var baseSkeleton, out var clips, out var masks, out var skin);
            BlobAssetReference<RigBlob> skeleton = default;
            using var world = new World("SA.PerfTest.InvalidParents");
            using var pipeline = new GpuPipeline();
            try
            {
                using (var builder = new BlobBuilder(Allocator.Temp))
                {
                    ref var src = ref baseSkeleton.Value;
                    ref var dst = ref builder.ConstructRoot<RigBlob>();
                    dst.Id = src.Id;
                    var dstBones = builder.Allocate(ref dst.Bones, boneCount);
                    for (var b = 0; b < boneCount; b++)
                    {
                        var bone = src.Bones[b];
                        if (b <= 11) bone.Parent = b - 1;
                        else if (b == 12) bone.Parent = 999;
                        else if (b == 13) bone.Parent = -5;
                        else if (b == 14) bone.Parent = 14;
                        else bone.Parent = 12;
                        dstBones[b] = bone;
                    }
                    skeleton = builder.CreateBlobAssetReference<RigBlob>(Allocator.Persistent);
                }

                var states = world.EntityManager.AddBuffer<ClipState>(world.EntityManager.CreateEntity());
                Playback.Play(ref states, Names.ClipAt(clips, 0), PlayOptions.Default);
                Playback.Step(ref states, clips, 0.35f);

                pipeline.Registry.Add(skeleton);
                foreach (var c in clips) pipeline.Registry.Add(c.Value);
                foreach (var m in masks) pipeline.Registry.Add(m.Value);
                pipeline.Registry.Add(skin, boneCount);

                Assert.AreEqual(-1, pipeline.Registry.Bones[12].Parent);
                Assert.AreEqual(0u, pipeline.Registry.Bones[12].Depth);
                Assert.AreEqual(-1, pipeline.Registry.Bones[13].Parent);
                Assert.AreEqual(0u, pipeline.Registry.Bones[13].Depth);
                Assert.AreEqual(-1, pipeline.Registry.Bones[14].Parent);
                Assert.AreEqual(0u, pipeline.Registry.Bones[14].Depth);
                Assert.AreEqual(12, pipeline.Registry.Bones[15].Parent);
                Assert.AreEqual(1u, pipeline.Registry.Bones[15].Depth);
                Assert.AreEqual(11u, pipeline.Registry.Bones[11].Depth);

                var record = pipeline.Registry.Rigs[skeleton.Value.Id];
                var view = TestRigs.View(states);
                var motions = new NativeArray<GpuMotion>(1, Allocator.Temp);
                motions[0] = GpuFrame.Motion(ref clips[0].Value.Value, view[0],
                    pipeline.Registry.ClipSamples[clips[0].Value.Value.Id],
                    pipeline.Registry.MaskBases[masks[0].Value.Value.Id]);
                var instances = new NativeArray<GpuInstance>(1, Allocator.Temp);
                instances[0] = new GpuInstance
                {
                    BoneBase = (uint)record.BoneBase,
                    BoneCount = (uint)boneCount,
                    PoseBase = 0,
                    MotionBase = 0,
                    MotionCount = 1,
                    OffsetBase = 0,
                    OffsetCount = 0
                };
                using var offsets = new NativeArray<BonePose>(0, Allocator.Temp);
                using var cpuPoses = new NativeArray<float4x4>(0, Allocator.Temp);
                using var jobs = new NativeArray<GpuSkinJob>(0, Allocator.Temp);
                pipeline.Execute(instances, motions, cpuPoses, boneCount, jobs, 1, offsets, true, allSmallRigs ? boneCount : int.MaxValue);

                var poses = new float4x4[boneCount];
                pipeline.Poses.Buffer.GetData(poses, 0, 0, boneCount);
                var expected = new float3x4[boneCount];
                for (var b = 0; b < boneCount; b++)
                {
                    var lp = PoseAlgebra.Affine(Evaluation.Bone(ref skeleton.Value, clips, masks, view, b));
                    var p = pipeline.Registry.Bones[b].Parent;
                    expected[b] = p >= 0 ? PoseAlgebra.Mul(expected[p], lp) : lp;
                    for (var col = 0; col < 4; col++)
                        Assert.IsTrue(math.all(math.isfinite(poses[b][col])));
                    AssertMatrixNear(expected[b], poses[b]);
                }

                motions.Dispose();
                instances.Dispose();
            }
            finally
            {
                if (skeleton.IsCreated) skeleton.Dispose();
                DisposeRig(ref baseSkeleton, clips, masks, ref skin);
            }
        }
    }
}
