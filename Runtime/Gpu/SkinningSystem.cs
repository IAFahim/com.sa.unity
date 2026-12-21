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
        EntityQuery changedCpu;
        EntityQuery changedCulled;
        EntityQuery changedSharedStates;
        EntityQuery changedTimelines;
        EntityQuery changedBoneEntities;
        EntityQuery changedShaped;
        EntityQuery changedBindings;
        EntityQuery changedRecentFrames;
        GpuPipeline pipeline;
        ulong generation;
        NativeArray<RigTally> rigCounts;
        NativeArray<int> rigChunkMotionCaps;
        NativeArray<int2> skinCounts;
        NativeArray<int> totals;
        NativeArray<byte> overflowFlags;
        NativeArray<GpuInstance> instances;
        NativeArray<GpuMotion> motions;
        NativeArray<float4x4> cpuPoses;
        NativeArray<GpuSkinJob> skinJobs;
        NativeArray<byte> moved;
        NativeArray<BonePose> offsets;
        NativeParallelHashMap<Entity, PopulatedPalette> populated;
        NativeParallelHashMap<Entity, PopulatedPalette> nextPopulated;
        NativeList<GpuPaletteCopy> paletteCopies;
        bool hasCachedSkinLayout;
        int cachedRigsOrder;
        int cachedSkinsOrder;
        int cachedRigChunkCount;
        int cachedInstances;
        int cachedGpuPoses;
        int cachedTotalMotionCap;
        int cachedCpuPoses;
        int cachedSkinJobs;
        int cachedSkinMatrices;
        int cachedOffsets;
        int cachedMaxRigBones;
        int cachedMatrixOffset;
        int cachedInfluenceOffset;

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
            changedCpu = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CpuEngine>() },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            changedCpu.SetChangedVersionFilter(ComponentType.ReadOnly<CpuEngine>());
            changedCulled = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<RigCulled>() },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            changedCulled.SetChangedVersionFilter(ComponentType.ReadOnly<RigCulled>());
            changedSharedStates = GetEntityQuery(ComponentType.ReadOnly<SharedPoseState>());
            changedSharedStates.SetChangedVersionFilter(ComponentType.ReadOnly<SharedPoseState>());
            changedTimelines = GetEntityQuery(ComponentType.ReadOnly<SharedTimeline>());
            changedTimelines.SetChangedVersionFilter(ComponentType.ReadOnly<SharedTimeline>());
            changedBoneEntities = GetEntityQuery(ComponentType.ReadOnly<BoneEntity>());
            changedBoneEntities.SetChangedVersionFilter(ComponentType.ReadOnly<BoneEntity>());
            changedShaped = GetEntityQuery(ComponentType.ReadOnly<ShapeDriven>());
            changedShaped.SetChangedVersionFilter(ComponentType.ReadOnly<ShapeDriven>());
            changedBindings = GetEntityQuery(ComponentType.ReadOnly<SkinBinding>());
            changedBindings.SetChangedVersionFilter(ComponentType.ReadOnly<SkinBinding>());
            changedRecentFrames = GetEntityQuery(ComponentType.ReadOnly<RecentFrames>());
            changedRecentFrames.SetChangedVersionFilter(ComponentType.ReadOnly<RecentFrames>());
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
            populated = new NativeParallelHashMap<Entity, PopulatedPalette>(64, Allocator.Persistent);
            nextPopulated = new NativeParallelHashMap<Entity, PopulatedPalette>(64, Allocator.Persistent);
            paletteCopies = new NativeList<GpuPaletteCopy>(64, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            Dependency.Complete();
            DisposeScratch();
            pipeline?.Dispose();
        }

        void DisposeScratch()
        {
            if (rigCounts.IsCreated) rigCounts.Dispose();
            if (rigChunkMotionCaps.IsCreated) rigChunkMotionCaps.Dispose();
            if (skinCounts.IsCreated) skinCounts.Dispose();
            if (totals.IsCreated) totals.Dispose();
            if (overflowFlags.IsCreated) overflowFlags.Dispose();
            if (instances.IsCreated) instances.Dispose();
            if (motions.IsCreated) motions.Dispose();
            if (cpuPoses.IsCreated) cpuPoses.Dispose();
            if (skinJobs.IsCreated) skinJobs.Dispose();
            if (moved.IsCreated) moved.Dispose();
            if (offsets.IsCreated) offsets.Dispose();
            if (populated.IsCreated) populated.Dispose();
            if (nextPopulated.IsCreated) nextPopulated.Dispose();
            if (paletteCopies.IsCreated) paletteCopies.Dispose();
        }

        static NativeArray<T> EnsureCapacity<T>(ref NativeArray<T> array, int needed) where T : unmanaged
        {
            var count = math.max(1, needed);
            if (!array.IsCreated || array.Length < count)
            {
                var next = array.IsCreated ? math.max(count, array.Length * 3 / 2) : count;
                if (array.IsCreated)
                    array.Dispose();
                array = new NativeArray<T>(next, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }
            return array.GetSubArray(0, needed);
        }

        static unsafe void ClearBytes(NativeArray<byte> slice)
        {
            if (slice.Length > 0)
                UnsafeUtility.MemClear(slice.GetUnsafePtr(), slice.Length);
        }

        protected override void OnUpdate()
        {
            generation++;
            var rigsChanged = !changedRigs.IsEmpty;
            var skinsChanged = !changedSkins.IsEmpty;
            bool registeredAny;
            using (RegisterMarker.Auto())
                registeredAny = Register(rigsChanged, skinsChanged);

            var sharedStates = GetComponentLookup<SharedPoseState>(true);
            var rigsOrder = rigs.GetCombinedComponentOrderVersion(true);
            var skinsOrder = skins.GetCombinedComponentOrderVersion(true);
            var cpuChanged = !changedCpu.IsEmpty;
            var culledChanged = !changedCulled.IsEmpty;
            var sharedChanged = !changedSharedStates.IsEmpty;
            var timelineChanged = !changedTimelines.IsEmpty;
            var bonesChanged = !changedBoneEntities.IsEmpty;
            var shapedChanged = !changedShaped.IsEmpty;
            var bindingsChanged = !changedBindings.IsEmpty;
            var recentFramesChanged = !changedRecentFrames.IsEmpty;

            var rigChunkCount = rigs.CalculateChunkCountWithoutFiltering();
            var skinChunkCount = skins.CalculateChunkCountWithoutFiltering();

            var rigLayoutClean = hasCachedSkinLayout && !registeredAny
                && rigsOrder == cachedRigsOrder && rigChunkCount == cachedRigChunkCount
                && !rigsChanged && !cpuChanged && !culledChanged
                && !timelineChanged && !bonesChanged
                && !recentFramesChanged && cachedOffsets == 0;

            var skinLayoutClean = hasCachedSkinLayout && !registeredAny
                && rigsOrder == cachedRigsOrder && skinsOrder == cachedSkinsOrder
                && !rigsChanged && !skinsChanged && !cpuChanged && !culledChanged
                && !sharedChanged && !timelineChanged && !bonesChanged
                && !shapedChanged && !bindingsChanged;

            NativeArray<GpuInstance> instancesSlice = default;
            NativeArray<GpuMotion> motionsSlice = default;
            NativeArray<float4x4> cpuPosesSlice = default;
            NativeArray<GpuSkinJob> skinJobsSlice = default;
            NativeArray<BonePose> offsetsSlice = default;
            NativeArray<GpuPaletteCopy> paletteCopiesSlice = default;
            var gpuPoseCount = 0;
            var skinMatrixCount = 0;
            var maxRigBones = 0;
            var singlePass = rigLayoutClean && skinLayoutClean;

            if (singlePass)
            {
                pipeline.ReserveSkin(cachedSkinMatrices);
                if (pipeline.MatrixOffset != cachedMatrixOffset || pipeline.InfluenceOffset != cachedInfluenceOffset)
                {
                    skinLayoutClean = false;
                    singlePass = false;
                }
            }

            if (singlePass)
            {
                gpuPoseCount = cachedGpuPoses;
                CpuPoseCount = cachedCpuPoses;
                skinMatrixCount = cachedSkinMatrices;
                maxRigBones = cachedMaxRigBones;
                var rigCountsSlice = rigCounts.GetSubArray(0, rigChunkCount);
                var capsSlice = rigChunkMotionCaps.GetSubArray(0, rigChunkCount);
                var overflowSlice = EnsureCapacity(ref overflowFlags, rigChunkCount);
                ClearBytes(overflowSlice);
                instancesSlice = EnsureCapacity(ref instances, cachedInstances);
                motionsSlice = EnsureCapacity(ref motions, cachedTotalMotionCap);
                cpuPosesSlice = EnsureCapacity(ref cpuPoses, cachedCpuPoses);
                skinJobsSlice = EnsureCapacity(ref skinJobs, cachedSkinJobs);
                offsetsSlice = EnsureCapacity(ref offsets, 0);

                using (FillMarker.Auto())
                {
                    new RigFillJob
                    {
                        Rigs = GetComponentTypeHandle<Rig>(true),
                        States = GetBufferTypeHandle<ClipState>(true),
                        Clips = GetBufferTypeHandle<ClipAsset>(true),
                        Masks = GetBufferTypeHandle<MaskAsset>(true),
                        Cpu = GetComponentTypeHandle<CpuEngine>(true),
                        Sampling = GetComponentTypeHandle<CpuPaletteSampling>(true),
                        Culled = GetComponentTypeHandle<RigCulled>(true),
                        Timelines = GetComponentTypeHandle<SharedTimeline>(true),
                        Worlds = GetComponentTypeHandle<LocalToWorld>(true),
                        BoneEntities = GetBufferTypeHandle<BoneEntity>(true),
                        Frames = GetComponentTypeHandle<RecentFrames>(true),
                        Transitions = GetBufferTypeHandle<GpuBoneTransition>(true),
                        Slots = GetComponentTypeHandle<PoseSlot>(),
                        BoneWorlds = GetComponentLookup<LocalToWorld>(true),
                        Records = pipeline.Registry.Rigs,
                        Hierarchy = pipeline.Registry.Hierarchy.AsArray(),
                        ClipSamples = pipeline.Registry.ClipSamples,
                        MaskBases = pipeline.Registry.MaskBases,
                        Bases = rigCountsSlice,
                        ChunkMotionCaps = capsSlice,
                        EnforceMotionCap = true,
                        Overflow = overflowSlice,
                        GpuPoseCount = gpuPoseCount,
                        Generation = generation,
                        Instances = instancesSlice,
                        Motions = motionsSlice,
                        CpuPoses = cpuPosesSlice,
                        Offsets = offsetsSlice
                    }.ScheduleParallel(rigs, Dependency).Complete();
                }

                for (var i = 0; i < overflowSlice.Length; i++)
                {
                    if (overflowSlice[i] != 0)
                    {
                        singlePass = false;
                        break;
                    }
                }
                if (singlePass)
                    LayoutChanged = false;
            }

            if (!singlePass)
            {
                var rigCountsSlice = EnsureCapacity(ref rigCounts, rigChunkCount);
                var capsSlice = EnsureCapacity(ref rigChunkMotionCaps, rigChunkCount);
                var skinCountsSlice = skinLayoutClean ? skinCounts.GetSubArray(0, 0) : EnsureCapacity(ref skinCounts, skinChunkCount);
                var totalsSlice = EnsureCapacity(ref totals, 8);

                using (LayoutMarker.Auto())
                {
                    var counted = new RigCountJob
                    {
                        Rigs = GetComponentTypeHandle<Rig>(true),
                        States = GetBufferTypeHandle<ClipState>(true),
                        Clips = GetBufferTypeHandle<ClipAsset>(true),
                        Masks = GetBufferTypeHandle<MaskAsset>(true),
                        Cpu = GetComponentTypeHandle<CpuEngine>(true),
                        Sampling = GetComponentTypeHandle<CpuPaletteSampling>(true),
                        Culled = GetComponentTypeHandle<RigCulled>(true),
                        Timelines = GetComponentTypeHandle<SharedTimeline>(true),
                        Frames = GetComponentTypeHandle<RecentFrames>(true),
                        Transitions = GetBufferTypeHandle<GpuBoneTransition>(true),
                        BoneEntities = GetBufferTypeHandle<BoneEntity>(true),
                        Counts = rigCountsSlice
                    }.ScheduleParallel(rigs, Dependency);
                    if (!skinLayoutClean)
                        counted = new SkinCountJob { Skins = GetComponentTypeHandle<Skin>(true), Counts = skinCountsSlice }.ScheduleParallel(skins, counted);
                    new LayoutJob
                    {
                        RigCounts = rigCountsSlice,
                        ChunkMotionCaps = capsSlice,
                        SkinCounts = skinCountsSlice,
                        Totals = totalsSlice,
                        SkipSkins = skinLayoutClean,
                        CachedSkinJobs = cachedSkinJobs,
                        CachedSkinMatrices = cachedSkinMatrices
                    }.Schedule(counted).Complete();
                }

                pipeline.ReserveSkin(totalsSlice[5]);
                if (skinLayoutClean && (totalsSlice[0] != cachedInstances || totalsSlice[1] != cachedGpuPoses
                    || totalsSlice[3] != cachedCpuPoses || pipeline.MatrixOffset != cachedMatrixOffset
                    || pipeline.InfluenceOffset != cachedInfluenceOffset))
                {
                    skinLayoutClean = false;
                    skinCountsSlice = EnsureCapacity(ref skinCounts, skinChunkCount);
                    using (LayoutMarker.Auto())
                    {
                        var skinCounted = new SkinCountJob { Skins = GetComponentTypeHandle<Skin>(true), Counts = skinCountsSlice }.ScheduleParallel(skins, default);
                        new SkinLayoutJob { SkinCounts = skinCountsSlice, Totals = totalsSlice }.Schedule(skinCounted).Complete();
                    }
                    pipeline.ReserveSkin(totalsSlice[5]);
                }

                gpuPoseCount = totalsSlice[1];
                CpuPoseCount = totalsSlice[3];
                skinMatrixCount = totalsSlice[5];
                maxRigBones = totalsSlice[7];
                instancesSlice = EnsureCapacity(ref instances, totalsSlice[0]);
                motionsSlice = EnsureCapacity(ref motions, totalsSlice[2]);
                cpuPosesSlice = EnsureCapacity(ref cpuPoses, totalsSlice[3]);
                skinJobsSlice = EnsureCapacity(ref skinJobs, totalsSlice[4]);
                var movedSlice = skinLayoutClean ? default : EnsureCapacity(ref moved, skinCountsSlice.Length);
                if (!skinLayoutClean)
                {
                    ClearBytes(movedSlice);
                    var neededPopulated = math.max(16, totalsSlice[4] * 2);
                    if (nextPopulated.Capacity < neededPopulated)
                        nextPopulated.Capacity = neededPopulated;
                    nextPopulated.Clear();
                    if (paletteCopies.Capacity < totalsSlice[4])
                        paletteCopies.Capacity = math.max(16, totalsSlice[4]);
                    paletteCopies.Clear();
                }
                offsetsSlice = EnsureCapacity(ref offsets, totalsSlice[6]);

                using (FillMarker.Auto())
                {
                    var filled = new RigFillJob
                    {
                        Rigs = GetComponentTypeHandle<Rig>(true),
                        States = GetBufferTypeHandle<ClipState>(true),
                        Clips = GetBufferTypeHandle<ClipAsset>(true),
                        Masks = GetBufferTypeHandle<MaskAsset>(true),
                        Cpu = GetComponentTypeHandle<CpuEngine>(true),
                        Sampling = GetComponentTypeHandle<CpuPaletteSampling>(true),
                        Culled = GetComponentTypeHandle<RigCulled>(true),
                        Timelines = GetComponentTypeHandle<SharedTimeline>(true),
                        Worlds = GetComponentTypeHandle<LocalToWorld>(true),
                        BoneEntities = GetBufferTypeHandle<BoneEntity>(true),
                        Frames = GetComponentTypeHandle<RecentFrames>(true),
                        Transitions = GetBufferTypeHandle<GpuBoneTransition>(true),
                        Slots = GetComponentTypeHandle<PoseSlot>(),
                        BoneWorlds = GetComponentLookup<LocalToWorld>(true),
                        Records = pipeline.Registry.Rigs,
                        Hierarchy = pipeline.Registry.Hierarchy.AsArray(),
                        ClipSamples = pipeline.Registry.ClipSamples,
                        MaskBases = pipeline.Registry.MaskBases,
                        Bases = rigCountsSlice,
                        ChunkMotionCaps = capsSlice,
                        EnforceMotionCap = false,
                        Overflow = EnsureCapacity(ref overflowFlags, 0),
                        GpuPoseCount = gpuPoseCount,
                        Generation = generation,
                        Instances = instancesSlice,
                        Motions = motionsSlice,
                        CpuPoses = cpuPosesSlice,
                        Offsets = offsetsSlice
                    }.ScheduleParallel(rigs, default);
                    if (!skinLayoutClean)
                    {
                        filled = new SkinFillJob
                        {
                            Entities = GetEntityTypeHandle(),
                            Skins = GetComponentTypeHandle<Skin>(true),
                            Bindings = GetComponentTypeHandle<SkinBinding>(),
                            Slots = GetComponentLookup<PoseSlot>(true),
                            Shaped = GetComponentLookup<ShapeDriven>(true),
                            Timelines = GetComponentLookup<SharedTimeline>(true),
                            SharedStates = sharedStates,
                            Culled = GetComponentLookup<RigCulled>(true),
                            BoneEntities = GetBufferLookup<BoneEntity>(true),
                            Moved = movedSlice,
                            Records = pipeline.Registry.Skins,
                            Bases = skinCountsSlice,
                            Generation = generation,
                            MatrixOffset = pipeline.MatrixOffset,
                            InfluenceOffset = pipeline.InfluenceOffset,
                            Populated = populated.AsReadOnly(),
                            NextPopulated = nextPopulated.AsParallelWriter(),
                            PaletteCopies = paletteCopies.AsParallelWriter(),
                            Jobs = skinJobsSlice
                        }.ScheduleParallel(skins, filled);
                    }
                    filled.Complete();
                }

                if (skinLayoutClean)
                {
                    LayoutChanged = false;
                }
                else
                {
                    (populated, nextPopulated) = (nextPopulated, populated);
                    paletteCopiesSlice = paletteCopies.AsArray();
                    LayoutChanged = skinsChanged || !hasCachedSkinLayout || totalsSlice[4] != cachedSkinJobs || totalsSlice[5] != cachedSkinMatrices;
                    for (var i = 0; i < movedSlice.Length && !LayoutChanged; i++)
                        LayoutChanged = movedSlice[i] != 0;
                }

                cachedRigsOrder = rigsOrder;
                cachedSkinsOrder = skinsOrder;
                cachedRigChunkCount = rigChunkCount;
                cachedInstances = totalsSlice[0];
                cachedGpuPoses = totalsSlice[1];
                cachedTotalMotionCap = totalsSlice[2];
                cachedCpuPoses = totalsSlice[3];
                cachedSkinJobs = totalsSlice[4];
                cachedSkinMatrices = totalsSlice[5];
                cachedOffsets = totalsSlice[6];
                cachedMaxRigBones = totalsSlice[7];
                cachedMatrixOffset = pipeline.MatrixOffset;
                cachedInfluenceOffset = pipeline.InfluenceOffset;
                hasCachedSkinLayout = true;
            }

            using (UploadMarker.Auto())
                pipeline.Execute(instancesSlice, motionsSlice, cpuPosesSlice, gpuPoseCount, skinJobsSlice, skinMatrixCount, offsetsSlice, !skinLayoutClean, maxRigBones, paletteCopiesSlice);
        }

        bool Register(bool rigsChanged, bool skinsChanged)
        {
            var beforeRigs = pipeline.Registry.Rigs.Count;
            var beforeSkins = pipeline.Registry.Skins.Count;
            if (rigsChanged)
            {
                using var changedRigAssets = changedRigs.ToComponentDataArray<Rig>(Allocator.Temp);
                for (var i = 0; i < changedRigAssets.Length; i++)
                {
                    var rig = changedRigAssets[i];
                    if (rig.Value.IsCreated)
                        pipeline.Registry.Add(rig.Value);
                }
            }
            if (!changedAssets.IsEmpty)
            {
                using var changedAssetEntities = changedAssets.ToEntityArray(Allocator.Temp);
                for (var i = 0; i < changedAssetEntities.Length; i++)
                {
                    var entity = changedAssetEntities[i];
                    var clips = EntityManager.GetBuffer<ClipAsset>(entity, true);
                    for (var c = 0; c < clips.Length; c++)
                        if (clips[c].Value.IsCreated)
                            pipeline.Registry.Add(clips[c].Value);
                    var masks = EntityManager.GetBuffer<MaskAsset>(entity, true);
                    for (var m = 0; m < masks.Length; m++)
                        if (masks[m].Value.IsCreated)
                            pipeline.Registry.Add(masks[m].Value);
                }
            }
            if (rigsChanged || skinsChanged)
            {
                using var changedSkinAssets = (rigsChanged ? skins : changedSkins).ToComponentDataArray<Skin>(Allocator.Temp);
                for (var i = 0; i < changedSkinAssets.Length; i++)
                {
                    var skin = changedSkinAssets[i];
                    if (!skin.Value.IsCreated || !EntityManager.HasComponent<Rig>(skin.Rig))
                        continue;
                    var rig = EntityManager.GetComponentData<Rig>(skin.Rig).Value;
                    if (rig.IsCreated)
                        pipeline.Registry.Add(skin.Value, rig.Value.Bones.Length);
                }
            }
            return pipeline.Registry.Rigs.Count != beforeRigs || pipeline.Registry.Skins.Count != beforeSkins;
        }

        static bool OnCpu(in ArchetypeChunk chunk, ref ComponentTypeHandle<CpuEngine> handle, int index) =>
            chunk.Has(ref handle) && chunk.IsComponentEnabled(ref handle, index);

        static bool IsCulled(in ArchetypeChunk chunk, ref ComponentTypeHandle<RigCulled> handle, int index) =>
            chunk.Has(ref handle) && chunk.IsComponentEnabled(ref handle, index);

        static bool OffsetsLive(in ArchetypeChunk chunk, ref ComponentTypeHandle<RecentFrames> frames, ref BufferTypeHandle<GpuBoneTransition> transitions, int index, int boneCount) =>
            chunk.Has(ref frames) && chunk.Has(ref transitions)
            && (chunk.GetNativeArray(ref frames)[index].Offsets & RecentFrames.Added) != 0
            && chunk.GetBufferAccessor(ref transitions)[index].Length >= boneCount;

        internal struct RigTally
        {
            public int Instances, GpuBones, Motions, CpuBones, Offsets, MaxBones;

            public static RigTally operator +(RigTally a, RigTally b) => new RigTally
            {
                Instances = a.Instances + b.Instances,
                GpuBones = a.GpuBones + b.GpuBones,
                Motions = a.Motions + b.Motions,
                CpuBones = a.CpuBones + b.CpuBones,
                Offsets = a.Offsets + b.Offsets,
                MaxBones = math.max(a.MaxBones, b.MaxBones)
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
            [ReadOnly] public ComponentTypeHandle<CpuPaletteSampling> Sampling;
            [ReadOnly] public ComponentTypeHandle<RigCulled> Culled;
            [ReadOnly] public ComponentTypeHandle<SharedTimeline> Timelines;
            [ReadOnly] public ComponentTypeHandle<RecentFrames> Frames;
            [ReadOnly] public BufferTypeHandle<GpuBoneTransition> Transitions;
            [ReadOnly] public BufferTypeHandle<BoneEntity> BoneEntities;
            [NativeDisableParallelForRestriction] public NativeArray<RigTally> Counts;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var rigs = chunk.GetNativeArray(ref Rigs);
                var states = chunk.GetBufferAccessor(ref States);
                var counts = default(RigTally);
                var hasBones = chunk.Has(ref BoneEntities);
                var poseOnly = chunk.Has(ref Timelines) && !hasBones;
                var direct = !hasBones && chunk.Has(ref Sampling);
                for (var i = 0; i < chunk.Count; i++)
                {
                    var reference = rigs[i].Value;
                    if (!reference.IsCreated || poseOnly || IsCulled(chunk, ref Culled, i))
                        continue;
                    ref var rig = ref reference.Value;
                    if (direct || OnCpu(chunk, ref Cpu, i))
                    {
                        counts.CpuBones += rig.Bones.Length;
                        continue;
                    }
                    counts.Instances += 1;
                    counts.GpuBones += rig.Bones.Length;
                    counts.MaxBones = math.max(counts.MaxBones, rig.Bones.Length);
                    if (OffsetsLive(chunk, ref Frames, ref Transitions, i, rig.Bones.Length))
                        counts.Offsets += rig.Bones.Length;
                    counts.Motions += states[i].Length;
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
            public NativeArray<int> ChunkMotionCaps;
            public NativeArray<int2> SkinCounts;
            public NativeArray<int> Totals;
            public bool SkipSkins;
            public int CachedSkinJobs;
            public int CachedSkinMatrices;

            public void Execute()
            {
                var rigSum = default(RigTally);
                for (var i = 0; i < RigCounts.Length; i++)
                {
                    var count = RigCounts[i];
                    ChunkMotionCaps[i] = count.Motions;
                    RigCounts[i] = rigSum;
                    rigSum = rigSum + count;
                }
                Totals[0] = rigSum.Instances;
                Totals[1] = rigSum.GpuBones;
                Totals[2] = rigSum.Motions;
                Totals[3] = rigSum.CpuBones;
                Totals[6] = rigSum.Offsets;
                Totals[7] = rigSum.MaxBones;
                if (SkipSkins)
                {
                    Totals[4] = CachedSkinJobs;
                    Totals[5] = CachedSkinMatrices;
                    return;
                }
                var skinSum = new int2(0, 1);
                for (var i = 0; i < SkinCounts.Length; i++)
                {
                    var count = SkinCounts[i];
                    SkinCounts[i] = skinSum;
                    skinSum += count;
                }
                Totals[4] = skinSum.x;
                Totals[5] = skinSum.y;
            }
        }

        [BurstCompile]
        struct SkinLayoutJob : IJob
        {
            public NativeArray<int2> SkinCounts;
            public NativeArray<int> Totals;

            public void Execute()
            {
                var skinSum = new int2(0, 1);
                for (var i = 0; i < SkinCounts.Length; i++)
                {
                    var count = SkinCounts[i];
                    SkinCounts[i] = skinSum;
                    skinSum += count;
                }
                Totals[4] = skinSum.x;
                Totals[5] = skinSum.y;
            }
        }

        [BurstCompile]
        unsafe struct RigFillJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<Rig> Rigs;
            [ReadOnly] public BufferTypeHandle<ClipState> States;
            [ReadOnly] public BufferTypeHandle<ClipAsset> Clips;
            [ReadOnly] public BufferTypeHandle<MaskAsset> Masks;
            [ReadOnly] public ComponentTypeHandle<CpuEngine> Cpu;
            [ReadOnly] public ComponentTypeHandle<CpuPaletteSampling> Sampling;
            [ReadOnly] public ComponentTypeHandle<RigCulled> Culled;
            [ReadOnly] public ComponentTypeHandle<SharedTimeline> Timelines;
            [ReadOnly] public ComponentTypeHandle<LocalToWorld> Worlds;
            [ReadOnly] public BufferTypeHandle<BoneEntity> BoneEntities;
            [ReadOnly] public ComponentTypeHandle<RecentFrames> Frames;
            [ReadOnly] public BufferTypeHandle<GpuBoneTransition> Transitions;
            public ComponentTypeHandle<PoseSlot> Slots;
            [ReadOnly] public ComponentLookup<LocalToWorld> BoneWorlds;
            [ReadOnly] public NativeHashMap<Hash128, RigRecord> Records;
            [ReadOnly] public NativeArray<int2> Hierarchy;
            [ReadOnly] public NativeHashMap<Hash128, int> ClipSamples;
            [ReadOnly] public NativeHashMap<Hash128, int> MaskBases;
            [ReadOnly] public NativeArray<RigTally> Bases;
            [ReadOnly] public NativeArray<int> ChunkMotionCaps;
            public bool EnforceMotionCap;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Overflow;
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
                var direct = !hasBones && chunk.Has(ref Sampling);
                var boneEntities = hasBones ? chunk.GetBufferAccessor(ref BoneEntities) : default;
                var at = Bases[unfilteredChunkIndex];
                var chunkMotionEnd = EnforceMotionCap ? at.Motions + ChunkMotionCaps[unfilteredChunkIndex] : int.MaxValue;
                var hasLastRig = false;
                var lastRigId = default(Hash128);
                var lastRigRecord = default(RigRecord);
                var lastRigFound = false;
                var clipPtrs = stackalloc void*[32];
                var clipVals = stackalloc int[32];
                UnsafeUtility.MemClear(clipPtrs, 32 * sizeof(void*));
                var maskPtrs = stackalloc void*[16];
                var maskVals = stackalloc int[16];
                UnsafeUtility.MemClear(maskPtrs, 16 * sizeof(void*));
                for (var i = 0; i < chunk.Count; i++)
                {
                    var reference = rigs[i].Value;
                    var slot = -1;
                    var boneCount = 0;
                    if (reference.IsCreated)
                    {
                        ref var rig = ref reference.Value;
                        boneCount = rig.Bones.Length;
                        var culled = IsCulled(chunk, ref Culled, i);
                        if (!culled && !poseOnly && direct)
                        {
                            if (TryGetRigRecord(rig.Id, ref lastRigId, ref lastRigRecord, ref lastRigFound, ref hasLastRig, out var layout))
                            {
                                slot = GpuPoseCount + at.CpuBones;
                                var offsets = OffsetsLive(chunk, ref Frames, ref Transitions, i, boneCount)
                                    ? chunk.GetBufferAccessor(ref Transitions)[i].AsNativeArray().AsReadOnlySpan()
                                    : default;
                                SamplePalette(ref rig, layout.BoneBase, at.CpuBones, clips[i].AsNativeArray().AsReadOnlySpan(),
                                    masks[i].AsNativeArray().AsReadOnlySpan(), states[i].AsNativeArray().AsReadOnlySpan(), offsets);
                            }
                            at.CpuBones += boneCount;
                        }
                        else if (!culled && !poseOnly && OnCpu(chunk, ref Cpu, i))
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
                        else if (!culled && !poseOnly && TryGetRigRecord(rig.Id, ref lastRigId, ref lastRigRecord, ref lastRigFound, ref hasLastRig, out var record))
                        {
                            slot = at.GpuBones;
                            var motionBase = at.Motions;
                            if (!FillMotions(ref rig, states[i], clips[i], masks[i], ref at, chunkMotionEnd, unfilteredChunkIndex, clipPtrs, clipVals, maskPtrs, maskVals))
                                return;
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

            void SamplePalette(ref RigBlob rig, int first, int destination,
                System.ReadOnlySpan<ClipAsset> clips, System.ReadOnlySpan<MaskAsset> masks,
                System.ReadOnlySpan<ClipState> states, System.ReadOnlySpan<GpuBoneTransition> offsets)
            {
                System.Span<int> order = stackalloc int[states.Length];
                LayerOrder.Of(states, order);
                for (int i = 0; i < rig.Bones.Length; i++)
                {
                    var step = Hierarchy[first + i];
                    var pose = Evaluation.Bone(ref rig, clips, masks, states, order, step.x);
                    float3 shift = 0;
                    if (!offsets.IsEmpty)
                    {
                        var delta = offsets[step.x].Added;
                        shift = delta.Position;
                        delta.Position = 0;
                        pose = PoseAlgebra.Offset(pose, delta);
                    }
                    var matrix = PoseAlgebra.Affine(pose);
                    if (step.y >= 0)
                        matrix = PoseAlgebra.Mul(PoseAlgebra.Affine(CpuPoses[destination + step.y]), matrix);
                    matrix.c3 += shift;
                    CpuPoses[destination + step.x] = GpuFrame.Pack(matrix);
                }
            }

            bool TryGetRigRecord(Hash128 id, ref Hash128 lastId, ref RigRecord lastRecord, ref bool lastFound, ref bool hasLast, out RigRecord record)
            {
                if (!hasLast || id != lastId)
                {
                    lastId = id;
                    lastFound = Records.TryGetValue(id, out lastRecord);
                    hasLast = true;
                }
                record = lastRecord;
                return lastFound;
            }

            int LookupClip(Hash128 id, int clipIdx, System.ReadOnlySpan<ClipAsset> assets, void** clipPtrs, int* clipVals)
            {
                if ((uint)clipIdx < 32u)
                {
                    var ptr = assets[clipIdx].Value.GetUnsafePtr();
                    if (ptr != null && clipPtrs[clipIdx] == ptr)
                        return clipVals[clipIdx];
                    var val = ClipSamples[id];
                    if (ptr != null)
                    {
                        clipPtrs[clipIdx] = ptr;
                        clipVals[clipIdx] = val;
                    }
                    return val;
                }
                return ClipSamples[id];
            }

            int LookupMask(Hash128 id, int maskIdx, System.ReadOnlySpan<MaskAsset> masks, void** maskPtrs, int* maskVals)
            {
                if ((uint)maskIdx < 16u)
                {
                    var ptr = masks[maskIdx].Value.GetUnsafePtr();
                    if (ptr != null && maskPtrs[maskIdx] == ptr)
                        return maskVals[maskIdx];
                    var val = MaskBases[id];
                    if (ptr != null)
                    {
                        maskPtrs[maskIdx] = ptr;
                        maskVals[maskIdx] = val;
                    }
                    return val;
                }
                return MaskBases[id];
            }

            bool FillMotions(ref RigBlob rig, DynamicBuffer<ClipState> list, DynamicBuffer<ClipAsset> clips, DynamicBuffer<MaskAsset> masks, ref RigTally at,
                int chunkMotionEnd, int chunkIndex, void** clipPtrs, int* clipVals, void** maskPtrs, int* maskVals)
            {
                var states = list.AsNativeArray().AsReadOnlySpan();
                var assets = clips.AsNativeArray().AsReadOnlySpan();
                var maskAssets = masks.AsNativeArray().AsReadOnlySpan();
                if (LayerOrder.IsOrdered(states))
                {
                    for (var i = 0; i < states.Length; i++)
                        if (!FillMotion(ref rig, states[i], assets, maskAssets, ref at, chunkMotionEnd, chunkIndex, clipPtrs, clipVals, maskPtrs, maskVals))
                            return false;
                    return true;
                }
                System.Span<int> order = stackalloc int[states.Length];
                LayerOrder.Of(states, order);
                foreach (var i in order)
                    if (!FillMotion(ref rig, states[i], assets, maskAssets, ref at, chunkMotionEnd, chunkIndex, clipPtrs, clipVals, maskPtrs, maskVals))
                        return false;
                return true;
            }

            bool FillMotion(ref RigBlob rig, in ClipState state, System.ReadOnlySpan<ClipAsset> assets, System.ReadOnlySpan<MaskAsset> masks, ref RigTally at,
                int chunkMotionEnd, int chunkIndex, void** clipPtrs, int* clipVals, void** maskPtrs, int* maskVals)
            {
                if (!Evaluation.Contributes(ref rig, assets, masks, state))
                    return true;
                if (EnforceMotionCap && at.Motions >= chunkMotionEnd)
                {
                    Overflow[chunkIndex] = 1;
                    return false;
                }
                ref var clip = ref assets[state.Clip.Index].Value.Value;
                var mask = masks[state.Mask.Index].Value;
                Motions[at.Motions++] = GpuFrame.Motion(ref clip, state,
                    LookupClip(clip.Id, state.Clip.Index, assets, clipPtrs, clipVals),
                    LookupMask(mask.Value.Id, state.Mask.Index, masks, maskPtrs, maskVals),
                    Evaluation.Mirrored(assets, state));
                return true;
            }
        }

        internal struct PopulatedPalette
        {
            public Entity Rig;
            public Hash128 SkinId;
            public uint MatrixBase;
            public uint BoneCount;
        }

        [BurstCompile]
        unsafe struct SkinFillJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<Skin> Skins;
            public ComponentTypeHandle<SkinBinding> Bindings;
            [ReadOnly] public ComponentLookup<PoseSlot> Slots;
            [ReadOnly] public ComponentLookup<ShapeDriven> Shaped;
            [ReadOnly] public ComponentLookup<SharedTimeline> Timelines;
            [ReadOnly] public ComponentLookup<SharedPoseState> SharedStates;
            [ReadOnly] public ComponentLookup<RigCulled> Culled;
            [ReadOnly] public BufferLookup<BoneEntity> BoneEntities;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Moved;
            [ReadOnly] public NativeHashMap<Hash128, int3> Records;
            public ulong Generation;
            public int MatrixOffset;
            public int InfluenceOffset;
            [ReadOnly] public NativeArray<int2> Bases;
            [ReadOnly] public NativeParallelHashMap<Entity, PopulatedPalette>.ReadOnly Populated;
            public NativeParallelHashMap<Entity, PopulatedPalette>.ParallelWriter NextPopulated;
            public NativeList<GpuPaletteCopy>.ParallelWriter PaletteCopies;
            [NativeDisableParallelForRestriction] public NativeArray<GpuSkinJob> Jobs;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var skins = chunk.GetNativeArray(ref Skins);
                var current = (SkinBinding*)chunk.GetComponentDataPtrRO(ref Bindings);
                var next = new NativeArray<SkinBinding>(chunk.Count, Allocator.Temp);
                var at = Bases[unfilteredChunkIndex];
                var changed = false;
                var hasLastSkin = false;
                var lastSkinId = default(Hash128);
                var lastRecord = default(int3);
                var lastFound = false;
                for (var i = 0; i < chunk.Count; i++)
                {
                    var entity = entities[i];
                    var skin = skins[i];
                    var job = new GpuSkinJob { Skin = GpuFrame.NoSkin };
                    var binding = new SkinBinding();
                    if (skin.Value.IsCreated)
                    {
                        ref var blob = ref skin.Value.Value;
                        if (!hasLastSkin || blob.Id != lastSkinId)
                        {
                            lastSkinId = blob.Id;
                            lastFound = Records.TryGetValue(blob.Id, out lastRecord);
                            hasLastSkin = true;
                        }
                        var boneCount = blob.Bones.Length;
                        var shared = Timelines.HasComponent(skin.Rig);
                        var poseOnly = shared && !BoneEntities.HasBuffer(skin.Rig);
                        var rigCulled = Culled.HasComponent(skin.Rig) && Culled.IsComponentEnabled(skin.Rig);
                        if (boneCount == blob.Bindposes.Length && lastFound
                            && Slots.TryGetComponent(skin.Rig, out var slot) && slot.Generation == Generation
                            && (poseOnly || rigCulled || slot.Base >= 0) && lastRecord.z < slot.BoneCount)
                        {
                            var outputBase = (uint)(MatrixOffset + at.y);
                            var influenceBase = (uint)(InfluenceOffset + lastRecord.y);
                            var shaped = Shaped.HasComponent(skin.Rig);
                            var culled = rigCulled || (shared && SharedStates.TryGetComponent(skin.Rig, out var state) && state.Culled != 0);
                            if (shared || shaped)
                            {
                                binding = new SkinBinding { MatrixBase = outputBase, InfluenceBase = influenceBase };
                                if (!poseOnly && !culled && !shaped)
                                    job = new GpuSkinJob { Skin = (uint)lastRecord.x, PoseBase = (uint)slot.Base, OutputBase = outputBase };
                            }
                            else if (!culled)
                            {
                                binding = new SkinBinding { MatrixBase = outputBase, InfluenceBase = influenceBase };
                                job = new GpuSkinJob { Skin = (uint)lastRecord.x, PoseBase = (uint)slot.Base, OutputBase = outputBase };
                                NextPopulated.TryAdd(entity, new PopulatedPalette
                                {
                                    Rig = skin.Rig,
                                    SkinId = blob.Id,
                                    MatrixBase = outputBase,
                                    BoneCount = (uint)boneCount
                                });
                            }
                            else if (Populated.TryGetValue(entity, out var prev)
                                && prev.Rig == skin.Rig && prev.SkinId == blob.Id
                                && prev.BoneCount == (uint)boneCount && prev.MatrixBase > 0u)
                            {
                                binding = new SkinBinding { MatrixBase = outputBase, InfluenceBase = influenceBase };
                                if (prev.MatrixBase != outputBase)
                                    PaletteCopies.AddNoResize(new GpuPaletteCopy { SrcBase = prev.MatrixBase, DstBase = outputBase, Count = (uint)boneCount });
                                NextPopulated.TryAdd(entity, new PopulatedPalette
                                {
                                    Rig = skin.Rig,
                                    SkinId = blob.Id,
                                    MatrixBase = outputBase,
                                    BoneCount = (uint)boneCount
                                });
                            }
                        }
                        at.y += boneCount;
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
