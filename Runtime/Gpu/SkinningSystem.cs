using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

namespace SA
{
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateBefore(typeof(EntitiesGraphicsSystem))]
    public partial class SkinningSystem : SystemBase
    {
        static readonly ProfilerMarker RegisterMarker = new ProfilerMarker("SA.Register");
        static readonly ProfilerMarker LayoutMarker = new ProfilerMarker("SA.Layout");
        static readonly ProfilerMarker FillMarker = new ProfilerMarker("SA.Fill");
        static readonly ProfilerMarker UploadMarker = new ProfilerMarker("SA.Upload");

        EntityQuery rigs;
        EntityQuery skins;
        EntityQuery changedRigs;
        EntityQuery changedSkins;
        EntityQuery changedAssets;
        GpuPipeline pipeline;
        ulong generation;

        public GraphicsBuffer SkinMatrixBuffer => pipeline?.SkinMatrices.Buffer;
        internal GraphicsBuffer PoseBuffer => pipeline?.Poses.Buffer;
        internal GraphicsBuffer SharedInfluenceBuffer => pipeline?.SharedInfluenceBuffer;
        internal int PoseBase(Entity rigEntity)
        {
            if (!EntityManager.HasComponent<PoseSlot>(rigEntity))
                return -1;
            var slot = EntityManager.GetComponentData<PoseSlot>(rigEntity);
            return generation != 0 && slot.Generation == generation ? slot.Base : -1;
        }
        internal int CpuPoseCount { get; private set; }
        internal bool LayoutChanged { get; private set; }
        internal GpuRegistry Registry => pipeline?.Registry;

        protected override void OnCreate()
        {
            rigs = GetEntityQuery(ComponentType.ReadOnly<Rig>(), ComponentType.ReadOnly<ClipState>(), ComponentType.ReadOnly<ClipAsset>(), ComponentType.ReadOnly<MaskAsset>(), ComponentType.ReadWrite<PoseSlot>(), ComponentType.ReadOnly<LocalToWorld>());
            skins = GetEntityQuery(ComponentType.ReadOnly<Skin>(), ComponentType.ReadWrite<SkinBinding>());
            changedRigs = GetEntityQuery(ComponentType.ReadOnly<Rig>());
            changedRigs.SetChangedVersionFilter(ComponentType.ReadOnly<Rig>());
            changedAssets = GetEntityQuery(ComponentType.ReadOnly<ClipAsset>(), ComponentType.ReadOnly<MaskAsset>());
            changedAssets.SetChangedVersionFilter(new[] { ComponentType.ReadOnly<ClipAsset>(), ComponentType.ReadOnly<MaskAsset>() });
            changedSkins = GetEntityQuery(ComponentType.ReadOnly<Skin>());
            changedSkins.SetChangedVersionFilter(ComponentType.ReadOnly<Skin>());
            RequireForUpdate(skins);
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                Enabled = false;
                return;
            }
            if (!SystemInfo.supportsComputeShaders)
            {
                Debug.LogWarning("SA: compute shaders are unsupported on this device; skinned meshes render in bind pose.");
                Enabled = false;
                return;
            }
            pipeline = new GpuPipeline(true);
        }

        protected override void OnDestroy() => pipeline?.Dispose();

        protected override void OnUpdate()
        {
            generation++;
            using (RegisterMarker.Auto())
                Register();

            var sharedStates = GetComponentLookup<SharedPoseState>(true);
            var rigCounts = new NativeArray<RigTally>(rigs.CalculateChunkCountWithoutFiltering(), Allocator.TempJob);
            var skinCounts = new NativeArray<int2>(skins.CalculateChunkCountWithoutFiltering(), Allocator.TempJob);
            var totals = new NativeArray<int>(7, Allocator.TempJob);
            using (LayoutMarker.Auto())
            {
                var counted = new RigCountJob
                {
                    Rigs = GetComponentTypeHandle<Rig>(true),
                    States = GetBufferTypeHandle<ClipState>(true),
                    Clips = GetBufferTypeHandle<ClipAsset>(true),
                    Masks = GetBufferTypeHandle<MaskAsset>(true),
                    Cpu = GetComponentTypeHandle<CpuEngine>(true),
                    Timelines = GetComponentTypeHandle<SharedTimeline>(true),
                    Frames = GetComponentTypeHandle<RecentFrames>(true),
                    Transitions = GetBufferTypeHandle<GpuBoneTransition>(true),
                    BoneEntities = GetBufferTypeHandle<BoneEntity>(true),
                    Counts = rigCounts
                }.ScheduleParallel(rigs, Dependency);
                counted = new SkinCountJob { Skins = GetComponentTypeHandle<Skin>(true), Counts = skinCounts }.ScheduleParallel(skins, counted);
                new LayoutJob { RigCounts = rigCounts, SkinCounts = skinCounts, Totals = totals }.Schedule(counted).Complete();
            }

            pipeline.ReserveSkin(totals[5]);
            var instances = new NativeArray<GpuInstance>(totals[0], Allocator.TempJob);
            var motions = new NativeArray<GpuMotion>(totals[2], Allocator.TempJob);
            var cpuPoses = new NativeArray<float4x4>(totals[3], Allocator.TempJob);
            CpuPoseCount = totals[3];
            var skinJobs = new NativeArray<GpuSkinJob>(totals[4], Allocator.TempJob);
            using var moved = new NativeArray<byte>(skinCounts.Length, Allocator.TempJob);
            var offsets = new NativeArray<BonePose>(totals[6], Allocator.TempJob);
            using (FillMarker.Auto())
            {
                var filled = new RigFillJob
                {
                    Rigs = GetComponentTypeHandle<Rig>(true),
                    States = GetBufferTypeHandle<ClipState>(true),
                    Clips = GetBufferTypeHandle<ClipAsset>(true),
                    Masks = GetBufferTypeHandle<MaskAsset>(true),
                    Cpu = GetComponentTypeHandle<CpuEngine>(true),
                    Timelines = GetComponentTypeHandle<SharedTimeline>(true),
                    Worlds = GetComponentTypeHandle<LocalToWorld>(true),
                    BoneEntities = GetBufferTypeHandle<BoneEntity>(true),
                    Frames = GetComponentTypeHandle<RecentFrames>(true),
                    Transitions = GetBufferTypeHandle<GpuBoneTransition>(true),
                    Slots = GetComponentTypeHandle<PoseSlot>(),
                    BoneWorlds = GetComponentLookup<LocalToWorld>(true),
                    Records = pipeline.Registry.Rigs,
                    ClipSamples = pipeline.Registry.ClipSamples,
                    MaskBases = pipeline.Registry.MaskBases,
                    Bases = rigCounts,
                    GpuPoseCount = totals[1],
                    Generation = generation,
                    Instances = instances,
                    Motions = motions,
                    CpuPoses = cpuPoses,
                    Offsets = offsets
                }.ScheduleParallel(rigs, default);
                filled = new SkinFillJob
                {
                    Skins = GetComponentTypeHandle<Skin>(true),
                    Bindings = GetComponentTypeHandle<SkinBinding>(),
                    Slots = GetComponentLookup<PoseSlot>(true),
                    Shaped = GetComponentLookup<ShapeDriven>(true),
                    Timelines = GetComponentLookup<SharedTimeline>(true),
                    SharedStates = sharedStates,
                    BoneEntities = GetBufferLookup<BoneEntity>(true),
                    Moved = moved,
                    Records = pipeline.Registry.Skins,
                    Bases = skinCounts,
                    Generation = generation,
                    MatrixOffset = pipeline.MatrixOffset,
                    InfluenceOffset = pipeline.InfluenceOffset,
                    Jobs = skinJobs
                }.ScheduleParallel(skins, filled);
                filled.Complete();
            }

            LayoutChanged = !changedSkins.IsEmpty;
            for (var i = 0; i < moved.Length && !LayoutChanged; i++)
                LayoutChanged = moved[i] != 0;

            using (UploadMarker.Auto())
                pipeline.Execute(instances, motions, cpuPoses, totals[1], skinJobs, totals[5], offsets);
            instances.Dispose();
            motions.Dispose();
            cpuPoses.Dispose();
            skinJobs.Dispose();
            offsets.Dispose();
            rigCounts.Dispose();
            skinCounts.Dispose();
            totals.Dispose();
        }

        void Register()
        {
            using var changedRigAssets = changedRigs.ToComponentDataArray<Rig>(Allocator.Temp);
            foreach (var rig in changedRigAssets)
                if (rig.Value.IsCreated)
                    pipeline.Registry.Add(rig.Value);
            using (var changedAssetEntities = changedAssets.ToEntityArray(Allocator.Temp))
                foreach (var entity in changedAssetEntities)
                {
                    foreach (var clip in EntityManager.GetBuffer<ClipAsset>(entity, true))
                        if (clip.Value.IsCreated)
                            pipeline.Registry.Add(clip.Value);
                    foreach (var mask in EntityManager.GetBuffer<MaskAsset>(entity, true))
                        if (mask.Value.IsCreated)
                            pipeline.Registry.Add(mask.Value);
                }
            using var changedSkinAssets = (changedRigAssets.Length > 0 ? skins : changedSkins).ToComponentDataArray<Skin>(Allocator.Temp);
            foreach (var skin in changedSkinAssets)
            {
                if (!skin.Value.IsCreated || !EntityManager.HasComponent<Rig>(skin.Rig))
                    continue;
                var rig = EntityManager.GetComponentData<Rig>(skin.Rig).Value;
                if (rig.IsCreated)
                    pipeline.Registry.Add(skin.Value, rig.Value.Bones.Length);
            }
        }

        static bool OnCpu(in ArchetypeChunk chunk, ref ComponentTypeHandle<CpuEngine> handle, int index) =>
            chunk.Has(ref handle) && chunk.IsComponentEnabled(ref handle, index);

        static bool OffsetsLive(in ArchetypeChunk chunk, ref ComponentTypeHandle<RecentFrames> frames, ref BufferTypeHandle<GpuBoneTransition> transitions, int index, int boneCount) =>
            chunk.Has(ref frames) && chunk.Has(ref transitions)
            && (chunk.GetNativeArray(ref frames)[index].Offsets & RecentFrames.Added) != 0
            && chunk.GetBufferAccessor(ref transitions)[index].Length >= boneCount;

        internal struct RigTally
        {
            public int Instances, GpuBones, Motions, CpuBones, Offsets;

            public static RigTally operator +(RigTally a, RigTally b) => new RigTally
            {
                Instances = a.Instances + b.Instances,
                GpuBones = a.GpuBones + b.GpuBones,
                Motions = a.Motions + b.Motions,
                CpuBones = a.CpuBones + b.CpuBones,
                Offsets = a.Offsets + b.Offsets
            };
        }

        [BurstCompile]
        struct RigCountJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<Rig> Rigs;
            [ReadOnly] public BufferTypeHandle<ClipState> States;
            [ReadOnly] public BufferTypeHandle<ClipAsset> Clips;
            [ReadOnly] public BufferTypeHandle<MaskAsset> Masks;
            [ReadOnly] public ComponentTypeHandle<CpuEngine> Cpu;
            [ReadOnly] public ComponentTypeHandle<SharedTimeline> Timelines;
            [ReadOnly] public ComponentTypeHandle<RecentFrames> Frames;
            [ReadOnly] public BufferTypeHandle<GpuBoneTransition> Transitions;
            [ReadOnly] public BufferTypeHandle<BoneEntity> BoneEntities;
            [NativeDisableParallelForRestriction] public NativeArray<RigTally> Counts;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var rigs = chunk.GetNativeArray(ref Rigs);
                var states = chunk.GetBufferAccessor(ref States);
                var clips = chunk.GetBufferAccessor(ref Clips);
                var masks = chunk.GetBufferAccessor(ref Masks);
                var counts = default(RigTally);
                var poseOnly = chunk.Has(ref Timelines) && !chunk.Has(ref BoneEntities);
                for (var i = 0; i < chunk.Count; i++)
                {
                    var reference = rigs[i].Value;
                    if (!reference.IsCreated || poseOnly)
                        continue;
                    ref var rig = ref reference.Value;
                    if (OnCpu(chunk, ref Cpu, i))
                    {
                        counts.CpuBones += rig.Bones.Length;
                        continue;
                    }
                    counts.Instances += 1;
                    counts.GpuBones += rig.Bones.Length;
                    if (OffsetsLive(chunk, ref Frames, ref Transitions, i, rig.Bones.Length))
                        counts.Offsets += rig.Bones.Length;
                    var list = states[i];
                    for (var s = 0; s < list.Length; s++)
                        if (Evaluation.Contributes(ref rig, clips[i].AsNativeArray().AsReadOnlySpan(), masks[i].AsNativeArray().AsReadOnlySpan(), list[s]))
                            counts.Motions++;
                }
                Counts[unfilteredChunkIndex] = counts;
            }
        }

        [BurstCompile]
        struct SkinCountJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<Skin> Skins;
            [NativeDisableParallelForRestriction] public NativeArray<int2> Counts;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var skins = chunk.GetNativeArray(ref Skins);
                var bones = 0;
                for (var i = 0; i < chunk.Count; i++)
                {
                    var reference = skins[i].Value;
                    if (reference.IsCreated)
                        bones += reference.Value.Bones.Length;
                }
                Counts[unfilteredChunkIndex] = new int2(chunk.Count, bones);
            }
        }

        [BurstCompile]
        struct LayoutJob : IJob
        {
            public NativeArray<RigTally> RigCounts;
            public NativeArray<int2> SkinCounts;
            public NativeArray<int> Totals;

            public void Execute()
            {
                var rigSum = default(RigTally);
                for (var i = 0; i < RigCounts.Length; i++)
                {
                    var count = RigCounts[i];
                    RigCounts[i] = rigSum;
                    rigSum = rigSum + count;
                }
                var skinSum = new int2(0, 1);
                for (var i = 0; i < SkinCounts.Length; i++)
                {
                    var count = SkinCounts[i];
                    SkinCounts[i] = skinSum;
                    skinSum += count;
                }
                Totals[0] = rigSum.Instances;
                Totals[1] = rigSum.GpuBones;
                Totals[2] = rigSum.Motions;
                Totals[3] = rigSum.CpuBones;
                Totals[4] = skinSum.x;
                Totals[5] = skinSum.y;
                Totals[6] = rigSum.Offsets;
            }
        }

        [BurstCompile]
        struct RigFillJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<Rig> Rigs;
            [ReadOnly] public BufferTypeHandle<ClipState> States;
            [ReadOnly] public BufferTypeHandle<ClipAsset> Clips;
            [ReadOnly] public BufferTypeHandle<MaskAsset> Masks;
            [ReadOnly] public ComponentTypeHandle<CpuEngine> Cpu;
            [ReadOnly] public ComponentTypeHandle<SharedTimeline> Timelines;
            [ReadOnly] public ComponentTypeHandle<LocalToWorld> Worlds;
            [ReadOnly] public BufferTypeHandle<BoneEntity> BoneEntities;
            [ReadOnly] public ComponentTypeHandle<RecentFrames> Frames;
            [ReadOnly] public BufferTypeHandle<GpuBoneTransition> Transitions;
            public ComponentTypeHandle<PoseSlot> Slots;
            [ReadOnly] public ComponentLookup<LocalToWorld> BoneWorlds;
            [ReadOnly] public NativeHashMap<Hash128, RigRecord> Records;
            [ReadOnly] public NativeHashMap<Hash128, int> ClipSamples;
            [ReadOnly] public NativeHashMap<Hash128, int> MaskBases;
            [ReadOnly] public NativeArray<RigTally> Bases;
            public int GpuPoseCount;
            public ulong Generation;
            [NativeDisableParallelForRestriction] public NativeArray<GpuInstance> Instances;
            [NativeDisableParallelForRestriction] public NativeArray<GpuMotion> Motions;
            [NativeDisableParallelForRestriction] public NativeArray<float4x4> CpuPoses;
            [NativeDisableParallelForRestriction] public NativeArray<BonePose> Offsets;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var rigs = chunk.GetNativeArray(ref Rigs);
                var states = chunk.GetBufferAccessor(ref States);
                var clips = chunk.GetBufferAccessor(ref Clips);
                var masks = chunk.GetBufferAccessor(ref Masks);
                var worlds = chunk.GetNativeArray(ref Worlds);
                var slots = chunk.GetNativeArray(ref Slots);
                var hasBones = chunk.Has(ref BoneEntities);
                var poseOnly = !hasBones && chunk.Has(ref Timelines);
                var boneEntities = hasBones ? chunk.GetBufferAccessor(ref BoneEntities) : default;
                var at = Bases[unfilteredChunkIndex];
                for (var i = 0; i < chunk.Count; i++)
                {
                    var reference = rigs[i].Value;
                    var slot = -1;
                    var boneCount = 0;
                    if (reference.IsCreated)
                    {
                        ref var rig = ref reference.Value;
                        boneCount = rig.Bones.Length;
                        if (!poseOnly && OnCpu(chunk, ref Cpu, i))
                        {
                            slot = GpuPoseCount + at.CpuBones;
                            var rigFromWorld = math.inverse(worlds[i].Value);
                            for (var b = 0; b < boneCount; b++)
                            {
                                var bone = hasBones && b < boneEntities[i].Length ? boneEntities[i][b].Value : Entity.Null;
                                CpuPoses[at.CpuBones + b] = BoneWorlds.TryGetComponent(bone, out var world)
                                    ? GpuFrame.Pack(PoseAlgebra.Affine(math.mul(rigFromWorld, world.Value)))
                                    : GpuFrame.Identity;
                            }
                            at.CpuBones += boneCount;
                        }
                        else if (!poseOnly && Records.TryGetValue(rig.Id, out var record))
                        {
                            slot = at.GpuBones;
                            var motionBase = at.Motions;
                            FillMotions(ref rig, states[i], clips[i], masks[i], ref at);
                            var offsetBase = at.Offsets;
                            if (OffsetsLive(chunk, ref Frames, ref Transitions, i, boneCount))
                            {
                                var transitions = chunk.GetBufferAccessor(ref Transitions)[i];
                                for (var b = 0; b < boneCount; b++)
                                    Offsets[at.Offsets + b] = transitions[b].Added;
                                at.Offsets += boneCount;
                            }
                            Instances[at.Instances++] = new GpuInstance
                            {
                                BoneBase = (uint)record.BoneBase,
                                BoneCount = (uint)boneCount,
                                PoseBase = (uint)slot,
                                MotionBase = (uint)motionBase,
                                MotionCount = (uint)(at.Motions - motionBase),
                                OffsetBase = (uint)offsetBase,
                                OffsetCount = (uint)(at.Offsets - offsetBase)
                            };
                            at.GpuBones += boneCount;
                        }
                    }
                    slots[i] = new PoseSlot { Base = slot, BoneCount = boneCount, Generation = Generation };
                }
            }
            void FillMotions(ref RigBlob rig, DynamicBuffer<ClipState> list, DynamicBuffer<ClipAsset> clips, DynamicBuffer<MaskAsset> masks, ref RigTally at)
            {
                var states = list.AsNativeArray().AsReadOnlySpan();
                var assets = clips.AsNativeArray().AsReadOnlySpan();
                var maskAssets = masks.AsNativeArray().AsReadOnlySpan();
                System.Span<int> order = stackalloc int[states.Length];
                LayerOrder.Of(states, order);
                foreach (var i in order)
                    FillMotion(ref rig, states[i], assets, maskAssets, ref at);
            }

            void FillMotion(ref RigBlob rig, in ClipState state, System.ReadOnlySpan<ClipAsset> assets, System.ReadOnlySpan<MaskAsset> masks, ref RigTally at)
            {
                if (!Evaluation.Contributes(ref rig, assets, masks, state))
                    return;
                ref var clip = ref assets[state.Clip.Index].Value.Value;
                var mask = masks[state.Mask.Index].Value;
                Motions[at.Motions++] = GpuFrame.Motion(ref clip, state, ClipSamples[clip.Id], MaskBases[mask.Value.Id], Evaluation.Mirrored(assets, state));
            }
        }

        [BurstCompile]
        unsafe struct SkinFillJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<Skin> Skins;
            public ComponentTypeHandle<SkinBinding> Bindings;
            [ReadOnly] public ComponentLookup<PoseSlot> Slots;
            [ReadOnly] public ComponentLookup<ShapeDriven> Shaped;
            [ReadOnly] public ComponentLookup<SharedTimeline> Timelines;
            [ReadOnly] public ComponentLookup<SharedPoseState> SharedStates;
            [ReadOnly] public BufferLookup<BoneEntity> BoneEntities;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Moved;
            [ReadOnly] public NativeHashMap<Hash128, int3> Records;
            public ulong Generation;
            public int MatrixOffset;
            public int InfluenceOffset;
            [ReadOnly] public NativeArray<int2> Bases;
            [NativeDisableParallelForRestriction] public NativeArray<GpuSkinJob> Jobs;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var skins = chunk.GetNativeArray(ref Skins);
                var current = (SkinBinding*)chunk.GetComponentDataPtrRO(ref Bindings);
                var next = new NativeArray<SkinBinding>(chunk.Count, Allocator.Temp);
                var at = Bases[unfilteredChunkIndex];
                var changed = false;
                for (var i = 0; i < chunk.Count; i++)
                {
                    var skin = skins[i];
                    var job = new GpuSkinJob { Skin = GpuFrame.NoSkin };
                    var binding = new SkinBinding();
                    if (skin.Value.IsCreated)
                    {
                        ref var blob = ref skin.Value.Value;
                        var shared = Timelines.HasComponent(skin.Rig);
                        var poseOnly = shared && !BoneEntities.HasBuffer(skin.Rig);
                        if (blob.Bones.Length == blob.Bindposes.Length && Records.TryGetValue(blob.Id, out var record)
                            && Slots.TryGetComponent(skin.Rig, out var slot) && slot.Generation == Generation
                            && (poseOnly || slot.Base >= 0) && record.z < slot.BoneCount)
                        {
                            var outputBase = (uint)(MatrixOffset + at.y);
                            binding = new SkinBinding { MatrixBase = outputBase, InfluenceBase = (uint)(InfluenceOffset + record.y) };
                            var culled = shared && SharedStates.TryGetComponent(skin.Rig, out var state) && state.Culled != 0;
                            if (!poseOnly && !culled && !Shaped.HasComponent(skin.Rig))
                                job = new GpuSkinJob { Skin = (uint)record.x, PoseBase = (uint)slot.Base, OutputBase = outputBase };
                        }
                        at.y += blob.Bones.Length;
                    }
                    Jobs[at.x + i] = job;
                    next[i] = binding;
                    changed |= current[i].MatrixBase != binding.MatrixBase || current[i].InfluenceBase != binding.InfluenceBase;
                }
                if (changed)
                {
                    Moved[unfilteredChunkIndex] = 1;
                    chunk.GetNativeArray(ref Bindings).CopyFrom(next);
                }
            }
        }
    }
}
