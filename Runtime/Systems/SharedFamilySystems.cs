using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using SA.Animation;
using SA.Animation.Content;
using SA.Motion.Inertialization;
using SA.Motion.Numerics;
using SA.Motion.Unity;

namespace SA
{
    public static class SharedFamilyControl
    {
        public const int MaxContributions = 8;

        public static void PlaySingle(ref DynamicBuffer<SharedContribution> contributions, int clip)
        {
            for (var i = 0; i < contributions.Length; i++)
            {
                var contribution = contributions[i];
                contribution.Weight = contribution.Clip == clip ? 1f : 0f;
                contributions[i] = contribution;
            }
        }

        public static void Seek(ref SharedClock clock, double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds))
                return;
            clock.Seconds = seconds;
            clock.Seek = 1;
        }

        public static void SetPaused(ref SharedClock clock, bool paused)
        {
            clock.Paused = paused ? (byte)1 : (byte)0;
        }

        public static void SetCulled(EntityManager manager, Entity rig, bool culled)
        {
            if (!manager.HasComponent<SharedTimeline>(rig) || manager.HasComponent<ShapeDriven>(rig))
                return;
            if (!manager.HasComponent<SharedCulled>(rig))
            {
                if (!culled)
                    return;
                manager.AddComponent<SharedCulled>(rig);
            }
            manager.SetComponentEnabled<SharedCulled>(rig, culled);
        }

        public static bool IsCulled(EntityManager manager, Entity rig) =>
            manager.HasComponent<SharedTimeline>(rig) && !manager.HasComponent<ShapeDriven>(rig)
            && manager.HasComponent<SharedCulled>(rig) && manager.IsComponentEnabled<SharedCulled>(rig);
    }

    [UpdateInGroup(typeof(AnimationSystemGroup))]
    [UpdateAfter(typeof(CpuPoseSystem))]
    [global::Unity.Scripting.LifecycleManagement.AutoStaticsCleanup]
    public partial class SharedFamilySystem : SystemBase
    {
        public const int CanonicalBones = CanonicalHumanoid.BoneCount;
        const int MaxRigBones = 128;
        const int BoneCountFault = 1;
        const int BoneEntityFault = 2;
        const int FamilyFault = 3;
        const int SampleFault = 4;
        const int BlendFault = 5;
        const int IdentityFault = 6;
        const int RemapFault = 7;
        const int SmoothFault = 8;
        const int TableMissingFault = 9;
        const int TableLoadFault = 10;
        const int ClipLoadFault = 11;
        const int InvalidClipFault = 12;

        EntityQuery rigs;
        EntityQuery fresh;
        EntityQuery changed;
        EntityQuery tracked;
        EntityQuery stale;
        EntityQuery layoutConsumers;
        readonly Dictionary<(AssetId Artifact, AssetId Family), BlobAssetReference<SharedClipLayout>> clipLayouts = new Dictionary<(AssetId Artifact, AssetId Family), BlobAssetReference<SharedClipLayout>>();
        readonly Dictionary<(uint4 Bytes, AssetId Family, AssetId Target), BlobAssetReference<SharedTableLayout>> tableLayouts = new Dictionary<(uint4 Bytes, AssetId Family, AssetId Target), BlobAssetReference<SharedTableLayout>>();
        readonly HashSet<BlobAssetReference<SharedClipLayout>> usedClips = new HashSet<BlobAssetReference<SharedClipLayout>>();
        readonly HashSet<BlobAssetReference<SharedTableLayout>> usedTables = new HashSet<BlobAssetReference<SharedTableLayout>>();
        readonly List<(AssetId Artifact, AssetId Family)> unusedClips = new List<(AssetId Artifact, AssetId Family)>();
        readonly List<(uint4 Bytes, AssetId Family, AssetId Target)> unusedTables = new List<(uint4 Bytes, AssetId Family, AssetId Target)>();
        readonly HashSet<long> warned = new HashSet<long>();
        SharedRigBones boneOwnership;
        bool layoutsChanged;
        int layoutOrder;
        NativeArray<Pose> familyReference;
        NativeArray<int> canonicalParents;
        NativeQueue<SharedFault> faults;
        ComponentTypeSet stateTypes;
        ComponentTypeSet poseTypes;
        uint stamp;

        static SharedFamilySystem latest;
        static int lastActive;
        static string lastAction = string.Empty;
        static string lastSmooth = string.Empty;

        static string lastWarning = string.Empty;

        public static string LastWarning
        {
            get
            {
                ReadLatest();
                return lastWarning ?? string.Empty;
            }
        }

        public static int LastEntityCount { get; private set; }

        public static float LastStep { get; private set; }

        internal (int Clips, int Tables) CachedLayouts => (clipLayouts.Count, tableLayouts.Count);

        internal bool UsesSerialBoneWrites(Entity rig) => boneOwnership.Serial.Contains(rig);

        public static int LastActive
        {
            get
            {
                ReadLatest();
                return lastActive;
            }
        }

        public static string LastAction
        {
            get
            {
                ReadLatest();
                return lastAction ?? string.Empty;
            }
        }

        public static string LastSmooth
        {
            get
            {
                ReadLatest();
                return lastSmooth ?? string.Empty;
            }
        }

        internal static EntityQueryBuilder LayoutConsumers() => new EntityQueryBuilder(Allocator.Temp)
            .WithAll<SharedTimeline, Rig, SharedClipAsset, SharedRetarget>()
            .WithAll<SharedClock, SharedContribution, SharedTableRef, SharedClipLayoutRef>()
            .WithOptions(EntityQueryOptions.IncludeDisabledEntities);

        protected override void OnCreate()
        {
            rigs = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<SharedTimeline, Rig, SharedClipAsset, SharedContribution>()
                .WithAll<SharedClock, SharedRetarget>()
                .WithNone<ShapeDriven>()
                .Build(this);
            fresh = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<SharedTimeline, Rig, SharedClipAsset, SharedContribution>()
                .WithAll<SharedClock, SharedRetarget>()
                .WithNone<ShapeDriven, SharedPoseState>()
                .Build(this);
            changed = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<SharedTimeline, Rig, SharedClipAsset, SharedRetarget>()
                .WithAll<SharedClock, SharedContribution>()
                .WithAllRW<SharedTableRef>()
                .WithAllRW<SharedClipLayoutRef>()
                .WithNone<ShapeDriven>()
                .Build(this);
            changed.SetChangedVersionFilter(new[] { ComponentType.ReadOnly<SharedClipAsset>(), ComponentType.ReadOnly<SharedRetarget>() });
            changed.AddOrderVersionFilter();
            layoutConsumers = LayoutConsumers().Build(this);
            tracked = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<SharedTimeline, SharedPoseState>()
                .WithNone<ShapeDriven>()
                .Build(this);
            stale = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<SharedPoseState>().WithNone<SharedTimeline>().AddAdditionalQuery()
                .WithAll<SharedPoseState, ShapeDriven>()
                .Build(this);
            stateTypes = new ComponentTypeSet(new[]
            {
                ComponentType.ReadWrite<SharedPoseState>(),
                ComponentType.ReadWrite<SharedTableRef>(),
                ComponentType.ReadWrite<SharedClipLayoutRef>(),
                ComponentType.ReadWrite<SharedBoneState>(),
                ComponentType.ReadWrite<SharedCommittedPose>(),
                ComponentType.ReadWrite<SharedPreviousContribution>(),
                ComponentType.ReadWrite<SharedPreviousLayer>()
            });
            poseTypes = new ComponentTypeSet(new[]
            {
                ComponentType.ReadWrite<SharedPoseState>(),
                ComponentType.ReadWrite<SharedBoneState>(),
                ComponentType.ReadWrite<SharedCommittedPose>(),
                ComponentType.ReadWrite<SharedPreviousContribution>(),
                ComponentType.ReadWrite<SharedPreviousLayer>()
            });
            familyReference = new NativeArray<Pose>(CanonicalBones, Allocator.Persistent);
            canonicalParents = new NativeArray<int>(CanonicalBones, Allocator.Persistent);
            faults = new NativeQueue<SharedFault>(Allocator.Persistent);
            boneOwnership = new SharedRigBones(this, false);
            CanonicalHumanoid.WriteReference(canonicalParents.AsSpan(), familyReference.AsSpan());
        }

        protected override void OnDestroy()
        {
            CompleteDependency();
            EntityManager.CompleteAllTrackedJobs();
            if (ReferenceEquals(latest, this))
                latest = null;
            familyReference.Dispose();
            canonicalParents.Dispose();
            faults.Dispose();
            boneOwnership.Dispose();
            foreach (var layout in clipLayouts.Values)
                if (layout.IsCreated)
                    layout.Dispose();
            foreach (var layout in tableLayouts.Values)
                if (layout.IsCreated)
                    layout.Dispose();
            clipLayouts.Clear();
            tableLayouts.Clear();
            warned.Clear();
        }

        protected override void OnUpdate()
        {
            CompleteDependency();
            Report();
            if (!stale.IsEmptyIgnoreFilter)
                EntityManager.RemoveComponent(stale, poseTypes);
            if (!fresh.IsEmptyIgnoreFilter)
                EntityManager.AddComponent(fresh, stateTypes);
            Resolve();
            ReleaseUnusedLayouts();
            boneOwnership.Refresh();
            latest = this;
            LastStep = SystemAPI.Time.DeltaTime;
            LastEntityCount = rigs.CalculateEntityCount();
            stamp++;
            Dependency = new PreparePoseJob().Schedule(Dependency);
            var evaluate = new RigJob
            {
                DeltaTime = SystemAPI.Time.DeltaTime,
                Stamp = stamp,
                FamilyReference = familyReference,
                CanonicalParents = canonicalParents,
                Bones = SystemAPI.GetBufferLookup<BoneEntity>(true),
                Transforms = SystemAPI.GetComponentLookup<LocalTransform>(),
                PostTransforms = SystemAPI.GetComponentLookup<PostTransformMatrix>(),
                SerialRigs = boneOwnership.Serial,
                Faults = faults.AsParallelWriter()
            };
            Dependency = evaluate.ScheduleParallel(Dependency);
            if (boneOwnership.HasSerialRigs)
            {
                evaluate.Serial = true;
                Dependency = evaluate.Schedule(Dependency);
            }
            Dependency = new CulledJob { DeltaTime = SystemAPI.Time.DeltaTime }.ScheduleParallel(Dependency);
        }

        internal static float AdvanceClock(ref SharedClock clock, float deltaTime, out bool seek)
        {
            seek = clock.Seek != 0;
            clock.Seek = 0;
            var advance = clock.Paused == 0 && !seek && deltaTime > 0f && !float.IsInfinity(deltaTime) ? deltaTime : 0f;
            if (advance > 0f)
            {
                clock.Seconds += advance;
                clock.Tick++;
            }
            return advance;
        }

        internal static bool ActiveClipsAvailable(in DynamicBuffer<SharedContribution> contributions,
            in DynamicBuffer<SharedClipAsset> clips, in DynamicBuffer<SharedClipLayoutRef> layouts)
        {
            for (var i = 0; i < contributions.Length; i++)
            {
                var element = contributions[i];
                if (element.Weight > 0f && ((uint)element.Clip >= (uint)clips.Length ||
                    (uint)element.Clip >= (uint)layouts.Length || !layouts[element.Clip].Value.IsCreated))
                    return false;
            }
            return true;
        }

        internal static int GatherContributions(in DynamicBuffer<SharedContribution> contributions, in DynamicBuffer<SharedClipLayoutRef> layouts,
            in SharedClock clock, float advance, bool seek, Span<ClipContribution> ordered, Span<int> sources, Span<double> samples)
        {
            var active = 0;
            for (var i = 0; i < contributions.Length && active < ordered.Length; i++)
            {
                var element = contributions[i];
                if (element.Weight <= 0f || (uint)element.Clip >= (uint)layouts.Length)
                    continue;
                var clip = layouts[element.Clip];
                if (!clip.Value.IsCreated)
                    continue;
                var seconds = seek ? clock.Seconds + element.Offset : element.Sample + advance * element.Speed;
                var sample = WrapSample(seconds, clip.Value.Value.Duration, clip.Loop != 0);
                sources[active] = i;
                samples[active] = sample;
                ordered[active++] = new ClipContribution(new ClipHandle((uint)element.Clip, 1), sample, element.Weight, element.Layer, element.Mask);
            }
            return active;
        }

        static double WrapSample(double sample, double duration, bool loop)
        {
            if (!(duration > 0.0))
                return 0.0;
            if (!loop)
                return sample < 0.0 ? 0.0 : sample > duration ? duration : sample;
            sample %= duration;
            return sample < 0.0 ? sample + duration : sample;
        }

        static unsafe ReadOnlySpan<T> View<T>(ref BlobArray<T> array) where T : unmanaged =>
            new ReadOnlySpan<T>(array.GetUnsafePtr(), array.Length);

        internal static AnimationError SampleClip(SharedClipLayoutRef clip, double seconds, ReadOnlySpan<Pose> reference, Span<Pose> output)
        {
            ref var layout = ref clip.Value.Value;
            return SegmentSampling.Sample(layout.Duration, layout.SampleCount, clip.Loop != 0, seconds,
                View(ref layout.Tracks), View(ref layout.Segments), View(ref layout.Blocks), View(ref layout.Bytes), reference, output);
        }

        internal static void CommitSamples(DynamicBuffer<SharedContribution> contributions, ReadOnlySpan<int> source, ReadOnlySpan<double> samples)
        {
            for (var i = 0; i < samples.Length; i++)
            {
                var element = contributions[source[i]];
                element.Sample = samples[i];
                contributions[source[i]] = element;
            }
        }

        internal static bool SameMembers(ReadOnlySpan<ClipContribution> contributions, ReadOnlySpan<ClipContribution> previous, int previousCount)
        {
            if (previousCount != contributions.Length)
                return false;
            for (var i = 0; i < contributions.Length; i++)
            {
                var before = previous[i];
                var after = contributions[i];
                if (before.Clip.Slot != after.Clip.Slot || before.Layer != after.Layer || before.MaskIndex != after.MaskIndex
                    || Math.Abs(before.Weight - after.Weight) > 1e-6f)
                    return false;
            }
            return true;
        }

        static void ReadLatest()
        {
            var system = latest;
            if (system == null || system.World == null || !system.World.IsCreated)
                return;
            system.ReadLast();
        }

        void ReadLast()
        {
            CompleteDependency();
            Report();
            var entities = tracked.ToEntityArray(Allocator.Temp);
            for (var i = entities.Length - 1; i >= 0; i--)
            {
                var state = EntityManager.GetComponentData<SharedPoseState>(entities[i]);
                if (state.Stamp != stamp)
                    continue;
                lastActive = state.Active;
                lastAction = state.Action.ToString();
                lastSmooth = state.Smooth.ToString();
                break;
            }
            entities.Dispose();
        }

        void Warn(int kind, long subject, string message, Action<string> sink = null)
        {
            if (!warned.Add(((long)kind << 40) ^ subject))
                return;
            if (sink != null)
            {
                sink(message);
                return;
            }
            lastWarning = message;
            UnityEngine.Debug.LogWarning(message);
        }

        void Report()
        {
            while (faults.TryDequeue(out var fault))
            {
                var kind = fault.Kind;
                var error = ((AnimationError)fault.First).ToString();
                var message = kind == BoneCountFault ? "SA: timeline rig has " + fault.First + " bones, expected 1.." + MaxRigBones + "."
                    : kind == BoneEntityFault ? "SA: timeline rig has " + fault.First + " bone entities for " + fault.Second + " bones."
                    : kind == InvalidClipFault ? "SA: timeline clip is unavailable or invalid. Kept the last pose."
                    : kind == FamilyFault ? "SA: timeline rig mixes clip families in one tick."
                    : kind == SampleFault ? "SA: timeline clip sample failed (" + error + ")."
                    : kind == BlendFault ? "SA: timeline blend failed (" + error + ")."
                    : kind == IdentityFault ? "SA: timeline identity retarget failed (" + error + ")."
                    : kind == RemapFault ? "SA: timeline retarget failed (" + error + ")."
                    : "SA: timeline smoothing failed (" + error + ").";
                Warn(kind, fault.Rig.Index, message);
            }
        }

        void Resolve()
        {
            if (changed.IsEmpty)
                return;
            var entities = changed.ToEntityArray(Allocator.Temp);
            ResolveLayouts(entities, "timeline", null);
            entities.Dispose();
        }

        internal unsafe void ResolveLayouts(NativeArray<Entity> entities, string subject, Action<string> sink)
        {
            layoutsChanged = true;
            foreach (var entity in entities)
            {
                var retarget = EntityManager.GetComponentData<SharedRetarget>(entity).Value;
                EntityManager.SetComponentData(entity, new SharedTableRef
                {
                    Value = TableLayout(entity, retarget, subject, sink),
                    Source = retarget.IsCreated ? (long)retarget.GetUnsafePtr() : 0
                });
                var clips = EntityManager.GetBuffer<SharedClipAsset>(entity, true);
                var layouts = EntityManager.GetBuffer<SharedClipLayoutRef>(entity);
                layouts.ResizeUninitialized(clips.Length);
                for (var i = 0; i < clips.Length; i++)
                {
                    var clip = clips[i].Value;
                    var layout = ClipLayout(clip, subject, sink);
                    layouts[i] = new SharedClipLayoutRef { Value = layout, Loop = layout.IsCreated ? clip.Value.Loop : (byte)0 };
                }
            }
        }

        internal void ReleaseUnusedLayouts()
        {
            var order = EntityManager.GetComponentOrderVersion<SharedClipLayoutRef>();
            if (!layoutsChanged && order == layoutOrder)
                return;
            layoutsChanged = false;
            layoutOrder = order;
            if (clipLayouts.Count == 0 && tableLayouts.Count == 0)
                return;
            usedClips.Clear();
            usedTables.Clear();
            using var consumers = layoutConsumers.ToEntityArray(Allocator.Temp);
            foreach (var entity in consumers)
            {
                usedTables.Add(EntityManager.GetComponentData<SharedTableRef>(entity).Value);
                foreach (var clip in EntityManager.GetBuffer<SharedClipLayoutRef>(entity, true))
                    usedClips.Add(clip.Value);
            }
            FindUnused(clipLayouts, usedClips, unusedClips);
            FindUnused(tableLayouts, usedTables, unusedTables);
            if (unusedClips.Count == 0 && unusedTables.Count == 0)
                return;
            EntityManager.CompleteDependencyBeforeRW<SharedClipLayoutRef>();
            EntityManager.CompleteDependencyBeforeRW<SharedTableRef>();
            DisposeUnused(clipLayouts, unusedClips);
            DisposeUnused(tableLayouts, unusedTables);
        }

        static void FindUnused<TKey, T>(Dictionary<TKey, BlobAssetReference<T>> cache,
            HashSet<BlobAssetReference<T>> used, List<TKey> unused) where T : unmanaged
        {
            unused.Clear();
            foreach (var entry in cache)
                if (!used.Contains(entry.Value))
                    unused.Add(entry.Key);
        }

        static void DisposeUnused<TKey, T>(Dictionary<TKey, BlobAssetReference<T>> cache, List<TKey> unused) where T : unmanaged
        {
            foreach (var key in unused)
            {
                var layout = cache[key];
                cache.Remove(key);
                layout.Dispose();
            }
        }

        unsafe BlobAssetReference<SharedTableLayout> TableLayout(Entity entity, BlobAssetReference<SharedRetargetData> retarget, string subject, Action<string> sink)
        {
            if (!retarget.IsCreated)
            {
                Warn(TableMissingFault, entity.Index, "SA: " + subject + " rig is missing its retarget table.", sink);
                return default;
            }
            ref var data = ref retarget.Value;
            var family = data.Family;
            var target = data.Target;
            var key = (xxHash3.Hash128(data.Table.GetUnsafePtr(), data.Table.Length), family, target);
            if (tableLayouts.TryGetValue(key, out var layout))
                return layout;
            var error = RetargetFile.Load(new ReadOnlySpan<byte>(data.Table.GetUnsafePtr(), data.Table.Length), family, target,
                canonicalParents.AsSpan(), familyReference.AsSpan(), out var binding, out var rows);
            if (error != AnimationError.None)
            {
                Warn(TableLoadFault, entity.Index, "SA: " + subject + " rig table failed to load (" + error + ").", sink);
                return default;
            }
            var builder = new BlobBuilder(Allocator.Temp);
            ref var root = ref builder.ConstructRoot<SharedTableLayout>();
            root.Binding = binding;
            var stored = builder.Allocate(ref root.Rows, rows.Length);
            for (var i = 0; i < rows.Length; i++)
                stored[i] = rows[i];
            layout = builder.CreateBlobAssetReference<SharedTableLayout>(Allocator.Persistent);
            builder.Dispose();
            tableLayouts.Add(key, layout);
            return layout;
        }

        unsafe BlobAssetReference<SharedClipLayout> ClipLayout(BlobAssetReference<SharedClipData> clip, string subject, Action<string> sink)
        {
            if (!clip.IsCreated)
                return default;
            ref var data = ref clip.Value;
            if (data.Bytes.Length == 0 || data.BoneCount != CanonicalBones)
                return default;
            var artifact = data.Artifact;
            if (clipLayouts.TryGetValue((artifact, data.Family), out var layout))
                return layout;
            var load = SharedClipReader.Load(new ReadOnlySpan<byte>(data.Bytes.GetUnsafePtr(), data.Bytes.Length), data.Family, familyReference.AsSpan(), out var shared);
            var blocks = 0;
            var bytes = 0;
            if (load == AnimationError.None)
                load = shared == null ? AnimationError.InvalidFormat : SharedClipStorage.Measure(shared, out blocks, out bytes);
            if (load != AnimationError.None)
            {
                Warn(ClipLoadFault, artifact.GetHashCode(), "SA: " + subject + " clip failed to load (" + load + ").", sink);
                return default;
            }
            var builder = new BlobBuilder(Allocator.Temp);
            ref var root = ref builder.ConstructRoot<SharedClipLayout>();
            root.Duration = shared.Duration;
            root.SampleCount = shared.SampleCount;
            var tracks = builder.Allocate(ref root.Tracks, shared.Tracks.Length);
            for (var i = 0; i < shared.Tracks.Length; i++)
                tracks[i] = shared.Tracks[i];
            if (shared.RootPolicy != RootPolicy.None)
            {
                var rootMotion = builder.Allocate(ref root.RootMotion, shared.Root.Length);
                for (var i = 0; i < shared.Root.Length; i++)
                    rootMotion[i] = shared.Root[i];
            }
            if (shared.ContactWeights.Length > 0)
            {
                var contacts = builder.Allocate(ref root.ContactWeights, shared.SampleCount);
                for (var i = 0; i < shared.SampleCount; i++)
                {
                    var first = i * 4;
                    contacts[i] = new float4(shared.ContactWeights[first], shared.ContactWeights[first + 1],
                        shared.ContactWeights[first + 2], shared.ContactWeights[first + 3]);
                }
            }
            var segments = builder.Allocate(ref root.Segments, shared.Segments.Length);
            var blockArray = builder.Allocate(ref root.Blocks, blocks);
            var byteArray = builder.Allocate(ref root.Bytes, bytes);
            var write = SharedClipStorage.Write(shared,
                new Span<SegmentRange>(segments.GetUnsafePtr(), segments.Length),
                new Span<TrackBlock>(blockArray.GetUnsafePtr(), blockArray.Length),
                new Span<byte>(byteArray.GetUnsafePtr(), byteArray.Length));
            if (write != AnimationError.None)
            {
                builder.Dispose();
                Warn(ClipLoadFault, artifact.GetHashCode(), "SA: " + subject + " clip failed to load (" + write + ").", sink);
                return default;
            }
            layout = builder.CreateBlobAssetReference<SharedClipLayout>(Allocator.Persistent);
            builder.Dispose();
            clipLayouts.Add((artifact, data.Family), layout);
            return layout;
        }

        internal static unsafe void ClearPoseBuffer<T>(DynamicBuffer<T> buffer, int length) where T : unmanaged, IBufferElementData
        {
            buffer.ResizeUninitialized(length);
            UnsafeUtility.MemClear(buffer.GetUnsafePtr(), (long)length * UnsafeUtility.SizeOf<T>());
        }

        [BurstCompile(CompileSynchronously = true)]
        [WithAll(typeof(SharedTimeline), typeof(SharedRetarget), typeof(SharedClipAsset), typeof(SharedClipLayoutRef),
            typeof(SharedClock), typeof(SharedContribution))]
        [WithNone(typeof(ShapeDriven), typeof(SharedCulled))]
        partial struct PreparePoseJob : IJobEntity
        {
            void Execute(in Rig rig, in SharedTableRef table, ref SharedPoseState state, ref DynamicBuffer<SharedBoneState> boneStates,
                ref DynamicBuffer<SharedCommittedPose> committed, ref DynamicBuffer<SharedPreviousContribution> previousContributions,
                ref DynamicBuffer<SharedPreviousLayer> previousLayers)
            {
                if (!rig.Value.IsCreated || !table.Value.IsCreated)
                    return;
                var boneCount = rig.Value.Value.Bones.Length;
                if (boneCount <= 0 || boneCount > MaxRigBones || state.BoneCount == boneCount)
                    return;
                state = new SharedPoseState { BoneCount = boneCount };
                ClearPoseBuffer(boneStates, boneCount);
                ClearPoseBuffer(committed, boneCount);
                ClearPoseBuffer(previousContributions, SharedFamilyControl.MaxContributions);
                ClearPoseBuffer(previousLayers, SharedFamilyControl.MaxContributions);
            }
        }

        [BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
        [WithAll(typeof(SharedTimeline), typeof(SharedRetarget))]
        [WithNone(typeof(ShapeDriven), typeof(SharedCulled))]
        unsafe partial struct RigJob : IJobEntity
        {
            public float DeltaTime;
            public uint Stamp;
            [ReadOnly] public NativeArray<Pose> FamilyReference;
            [ReadOnly] public NativeArray<int> CanonicalParents;
            [ReadOnly] public BufferLookup<BoneEntity> Bones;
            [NativeDisableParallelForRestriction] public ComponentLookup<LocalTransform> Transforms;
            [NativeDisableParallelForRestriction] public ComponentLookup<PostTransformMatrix> PostTransforms;
            [ReadOnly] public NativeParallelHashSet<Entity>.ReadOnly SerialRigs;
            public bool Serial;
            public NativeQueue<SharedFault>.ParallelWriter Faults;

            [BurstDiscard]
            static void MarkManaged(ref byte native) => native = 0;

            void Fault(Entity rig, int kind, int first, int second) =>
                Faults.Enqueue(new SharedFault { Rig = rig, Kind = kind, First = first, Second = second });

            void Execute(Entity entity, in Rig rigReference, in SharedTableRef table, in DynamicBuffer<SharedClipAsset> clips,
                in DynamicBuffer<SharedClipLayoutRef> layouts, ref DynamicBuffer<SharedContribution> contributions,
                ref SharedClock clockData, ref SharedPoseState state, ref DynamicBuffer<SharedBoneState> boneStates,
                ref DynamicBuffer<SharedCommittedPose> committed, ref DynamicBuffer<SharedPreviousContribution> previousContributions,
                ref DynamicBuffer<SharedPreviousLayer> previousLayers)
            {
                if (SerialRigs.Contains(entity) != Serial)
                    return;
                state.Culled = 0;
                if (!rigReference.Value.IsCreated)
                    return;
                ref var rig = ref rigReference.Value.Value;
                var boneCount = rig.Bones.Length;
                if (boneCount <= 0 || boneCount > MaxRigBones)
                {
                    Fault(entity, BoneCountFault, boneCount, 0);
                    return;
                }
                var clock = clockData;
                var advance = AdvanceClock(ref clock, DeltaTime, out var seek);
                if (!table.Value.IsCreated)
                    return;
                var tableChanged = state.Table != table.Source;
                var hasBones = Bones.TryGetBuffer(entity, out var bones);
                if (hasBones && bones.Length < boneCount)
                {
                    Fault(entity, BoneEntityFault, bones.Length, boneCount);
                    return;
                }
                if (!ActiveClipsAvailable(contributions, clips, layouts))
                {
                    Fault(entity, InvalidClipFault, 0, 0);
                    return;
                }
                Span<ClipContribution> ordered = stackalloc ClipContribution[SharedFamilyControl.MaxContributions];
                Span<int> sourceFor = stackalloc int[SharedFamilyControl.MaxContributions];
                Span<double> samples = stackalloc double[SharedFamilyControl.MaxContributions];
                var active = GatherContributions(contributions, layouts, clock, advance, seek, ordered, sourceFor, samples);
                if (active == 0)
                {
                    clockData = clock;
                    return;
                }
                ordered = ordered.Slice(0, active);
                Span<LayerInput> layers = stackalloc LayerInput[SharedFamilyControl.MaxContributions];
                layers = layers.Slice(0, LayerOrder.GroupShared(ordered, layers));
                var family = clips[(int)ordered[0].Clip.Slot].Value.Value.Family;
                for (var i = 1; i < active; i++)
                {
                    if (clips[(int)ordered[i].Clip.Slot].Value.Value.Family != family)
                    {
                        Fault(entity, FamilyFault, 0, 0);
                        return;
                    }
                }
                var reference = FamilyReference.AsReadOnlySpan();
                var canonical = CanonicalParents.AsReadOnlySpan();
                Span<Pose> decoded = stackalloc Pose[active * CanonicalBones];
                for (var i = 0; i < active; i++)
                {
                    var error = SampleClip(layouts[(int)ordered[i].Clip.Slot], ordered[i].SampleSeconds,
                        reference, decoded.Slice(i * CanonicalBones, CanonicalBones));
                    if (error != AnimationError.None)
                    {
                        Fault(entity, SampleFault, (int)error, 0);
                        return;
                    }
                }
                Span<Pose> blended = stackalloc Pose[CanonicalBones];
                Span<int> blendOrder = stackalloc int[SharedFamilyControl.MaxContributions];
                var blend = CanonicalBlend.Evaluate(ordered, layers, decoded,
                    default, default, reference, blended, blendOrder);
                if (blend != AnimationError.None)
                {
                    Fault(entity, BlendFault, (int)blend, 0);
                    return;
                }
                Span<Pose> retargeted = stackalloc Pose[boneCount];
                var destination = retargeted;
                Span<RigidPose> canonicalModel = stackalloc RigidPose[CanonicalBones];
                Span<RigidPose> targetModel = stackalloc RigidPose[boneCount];
                ref var tableLayout = ref table.Value.Value;
                var binding = tableLayout.Binding;
                if (family == binding.Target && boneCount == CanonicalBones)
                {
                    Span<int> rigParents = stackalloc int[CanonicalBones];
                    for (var b = 0; b < boneCount; b++)
                        rigParents[b] = rig.Bones[b].Parent;
                    var identity = IdentityRetarget.Apply(family, binding.Target, rigParents, blended, targetModel, destination);
                    if (identity != AnimationError.None)
                    {
                        Fault(entity, IdentityFault, (int)identity, 0);
                        return;
                    }
                }
                else
                {
                    var rows = View(ref tableLayout.Rows);
                    var remap = RetargetTable.ApplyWithTranslations(family, binding, canonical, blended, reference, rows, canonicalModel, targetModel, destination);
                    if (remap != AnimationError.None)
                    {
                        Fault(entity, RemapFault, (int)remap, 0);
                        return;
                    }
                }
                var previous = previousContributions.Reinterpret<ClipContribution>().AsNativeArray().AsSpan();
                var membershipChanged = !SameMembers(ordered, previous, tableChanged ? 0 : state.Frame.ContributionCount);
                if (membershipChanged)
                    clock.Continuity++;
                var resuming = state.Resume != 0;
                var pausedChange = advance == 0f && membershipChanged;
                if (advance == 0f && !seek && !pausedChange && !resuming && !tableChanged && state.Frame.Initialized != 0)
                {
                    clockData = clock;
                    return;
                }
                if (seek || pausedChange)
                    clock.Tick++;
                var frame = new AnimationFrame(clock.Tick, 0, clock.Continuity, clock.Seconds, advance, clock.Transition,
                    seek || pausedChange ? FrameMode.Seek : FrameMode.Advance, 0.1f);
                var poseFrame = resuming || tableChanged ? default : state.Frame;
                Span<BoneFrameState> boneScratch = stackalloc BoneFrameState[boneCount];
                Span<Pose> poseScratch = stackalloc Pose[boneCount];
                Span<PoseVelocity> zeroVelocity = stackalloc PoseVelocity[boneCount];
                zeroVelocity.Clear();
                var smooth = TimelinePose.Evaluate(frame, ordered, layers, true, destination,
                    zeroVelocity, ref poseFrame, boneStates.Reinterpret<BoneFrameState>().AsNativeArray().AsSpan(), boneScratch,
                    previous, previousLayers.Reinterpret<LayerInput>().AsNativeArray().AsSpan(),
                    committed.Reinterpret<Pose>().AsNativeArray().AsSpan(), poseScratch, out var action);
                state.Active = active;
                state.Action = action;
                state.Smooth = smooth;
                state.Stamp = Stamp;
                state.Native = 1;
                MarkManaged(ref state.Native);
                if (smooth != AnimationError.None)
                {
                    Fault(entity, SmoothFault, (int)smooth, 0);
                    return;
                }
                state.Table = table.Source;
                state.Frame = poseFrame;
                state.Resume = 0;
                CommitSamples(contributions, sourceFor, samples.Slice(0, active));
                var poses = committed.Reinterpret<Pose>().AsNativeArray();
                for (var b = 0; hasBones && b < boneCount; b++)
                {
                    var boneEntity = bones[b].Value;
                    if (!Transforms.HasComponent(boneEntity))
                        continue;
                    var pose = poses[b];
                    var uniform = pose.Scale.X;
                    Transforms[boneEntity] = LocalTransform.FromPositionRotationScale(
                        Conversions.ToUnity(pose.Position), Conversions.ToUnity(pose.Rotation), uniform);
                    if (PostTransforms.HasComponent(boneEntity))
                        PostTransforms[boneEntity] = new PostTransformMatrix
                        {
                            Value = float4x4.Scale(uniform != 0f ? Conversions.ToUnity(pose.Scale) / uniform : 1f)
                        };
                }
                clockData = clock;
            }

        }

        [BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
        [WithAll(typeof(SharedTimeline), typeof(SharedRetarget), typeof(SharedCulled))]
        [WithNone(typeof(ShapeDriven))]
        partial struct CulledJob : IJobEntity
        {
            public float DeltaTime;

            void Execute(in Rig rigReference, in SharedTableRef table, in DynamicBuffer<SharedClipAsset> clips, in DynamicBuffer<SharedClipLayoutRef> layouts,
                ref DynamicBuffer<SharedContribution> contributions, ref SharedClock clockData, ref SharedPoseState state)
            {
                state.Culled = 1;
                if (!rigReference.Value.IsCreated)
                    return;
                var boneCount = rigReference.Value.Value.Bones.Length;
                if (boneCount <= 0 || boneCount > MaxRigBones)
                    return;
                var clock = clockData;
                var advance = AdvanceClock(ref clock, DeltaTime, out var seek);
                if (!table.Value.IsCreated)
                    return;
                if (!ActiveClipsAvailable(contributions, clips, layouts))
                    return;
                Span<ClipContribution> ordered = stackalloc ClipContribution[SharedFamilyControl.MaxContributions];
                Span<int> sourceFor = stackalloc int[SharedFamilyControl.MaxContributions];
                Span<double> samples = stackalloc double[SharedFamilyControl.MaxContributions];
                var active = GatherContributions(contributions, layouts, clock, advance, seek, ordered, sourceFor, samples);
                if (active > 0 && seek)
                    clock.Tick++;
                CommitSamples(contributions, sourceFor, samples.Slice(0, active));
                state.Resume = 1;
                clockData = clock;
            }
        }
    }

    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(SkinningSystem))]
    [UpdateBefore(typeof(global::Unity.Rendering.EntitiesGraphicsSystem))]
    public partial class SharedFamilyPaletteSystem : SystemBase
    {
        const int MaxBones = 512;
        const byte Restored = 2;

        struct UploadedPalette
        {
            public Entity Rig;
            public Hash128 SkinId;
            public UnsafeList<float4x4> Matrices;

            public bool Matches(Entity rig, Hash128 skinId, int count) =>
                Rig == rig && SkinId == skinId && Matrices.Length == count;
        }

        PaletteStaging staging;
        NativeHashMap<Entity, UploadedPalette> uploaded;
        readonly List<Entity> unusedPalettes = new List<Entity>();
        EntityQuery skins;
        EntityQuery changedSkins;
        UnityEngine.GraphicsBuffer written;
        int skinOrder;

        internal int StagedMatrices { get; private set; }

        internal int StagingCapacity => staging != null && staging.Matrices.IsCreated ? staging.Matrices.Length : 0;

        internal int UploadCalls { get; private set; }

        internal int UploadedPaletteCount => uploaded.Count;

        protected override void OnCreate()
        {
            skins = GetEntityQuery(ComponentType.ReadOnly<Skin>(), ComponentType.ReadOnly<SkinBinding>());
            changedSkins = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<Skin, SkinBinding>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities)
                .Build(this);
            changedSkins.SetChangedVersionFilter(ComponentType.ReadOnly<Skin>());
            staging = new PaletteStaging();
            uploaded = new NativeHashMap<Entity, UploadedPalette>(64, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            CompleteDependency();
            foreach (var entry in uploaded)
                entry.Value.Matrices.Dispose();
            uploaded.Dispose();
            staging.Dispose();
        }

        protected override void OnUpdate()
        {
            StagedMatrices = 0;
            UploadCalls = 0;
            ReleaseUnusedPalettes();
            var skinning = World.GetExistingSystemManaged<SkinningSystem>();
            if (skinning == null)
                return;
            var matrices = skinning.SkinMatrixBuffer;
            if (matrices == null)
                return;
            var count = skins.CalculateEntityCount();
            if (count == 0)
                return;
            staging.Begin(count);
            var everything = skinning.LayoutChanged || !ReferenceEquals(written, matrices);
            written = matrices;
            var rigs = SystemAPI.GetComponentLookup<Rig>(true);
            var states = SystemAPI.GetComponentLookup<SharedPoseState>(true);
            var culling = SystemAPI.GetComponentLookup<SharedCulled>(true);
            Dependency = new MeasureJob
            {
                Timelines = SystemAPI.GetComponentLookup<SharedTimeline>(true),
                Shaped = SystemAPI.GetComponentLookup<ShapeDriven>(true),
                States = states,
                Culling = culling,
                Everything = everything,
                Rigs = rigs,
                Limit = matrices.count,
                Ranges = staging.Ranges.AsParallelWriter()
            }.ScheduleParallel(skins, Dependency);
            CompleteDependency();
            StagedMatrices = staging.Arrange();
            if (StagedMatrices == 0)
                return;
            Dependency = new PaletteJob
            {
                Rigs = rigs,
                Retargets = SystemAPI.GetComponentLookup<SharedRetarget>(true),
                Bones = SystemAPI.GetBufferLookup<BoneEntity>(true),
                States = states,
                Culling = culling,
                Poses = SystemAPI.GetBufferLookup<SharedCommittedPose>(true),
                Transforms = SystemAPI.GetComponentLookup<LocalTransform>(true),
                Uploaded = uploaded.AsReadOnly(),
                Offsets = staging.Offsets,
                Built = staging.Built,
                Staging = staging.Matrices
            }.ScheduleParallel(skins, Dependency);
            CompleteDependency();
            UploadCalls = staging.Upload(matrices);
            StoreUploadedPalettes();
        }

        void ReleaseUnusedPalettes()
        {
            var order = changedSkins.GetCombinedComponentOrderVersion(includeEntityType: false);
            if (skinOrder == order && (uploaded.IsEmpty || changedSkins.IsEmpty))
                return;
            skinOrder = order;
            if (uploaded.IsEmpty)
                return;
            EntityManager.CompleteDependencyBeforeRO<Skin>();
            var skinData = GetComponentLookup<Skin>(true);
            unusedPalettes.Clear();
            foreach (var entry in uploaded)
            {
                if (EntityManager.HasComponent<SkinBinding>(entry.Key) &&
                    skinData.TryGetComponent(entry.Key, out var skin) && skin.Value.IsCreated)
                {
                    ref var blob = ref skin.Value.Value;
                    if (blob.Bindposes.Length == blob.Bones.Length && entry.Value.Matches(skin.Rig, blob.Id, blob.Bones.Length))
                        continue;
                }
                unusedPalettes.Add(entry.Key);
            }
            foreach (var entity in unusedPalettes)
            {
                uploaded[entity].Matrices.Dispose();
                uploaded.Remove(entity);
            }
        }

        unsafe void StoreUploadedPalettes()
        {
            var skinData = GetComponentLookup<Skin>(true);
            foreach (var range in staging.Ranges)
            {
                var built = staging.Built[range.Index];
                if (built == 0 || built == Restored)
                    continue;
                var skin = skinData[range.Entity];
                var skinId = skin.Value.Value.Id;
                if (!uploaded.TryGetValue(range.Entity, out var entry) || !entry.Matches(skin.Rig, skinId, range.Count))
                {
                    if (entry.Matrices.IsCreated)
                        entry.Matrices.Dispose();
                    entry.Rig = skin.Rig;
                    entry.SkinId = skinId;
                    entry.Matrices = new UnsafeList<float4x4>(range.Count, Allocator.Persistent);
                    entry.Matrices.Resize(range.Count, NativeArrayOptions.UninitializedMemory);
                    uploaded[range.Entity] = entry;
                }
                staging.Matrices.AsReadOnlySpan().Slice(staging.Offsets[range.Index], range.Count)
                    .CopyTo(new Span<float4x4>(entry.Matrices.Ptr, range.Count));
            }
        }

        static bool IsCulled(Entity rig, in ComponentLookup<SharedPoseState> states,
            in ComponentLookup<SharedCulled> culling, out SharedPoseState state) =>
            states.TryGetComponent(rig, out state) ? state.Culled != 0 : culling.HasComponent(rig) && culling.IsComponentEnabled(rig);

        [BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
        partial struct MeasureJob : IJobEntity
        {
            [ReadOnly] public ComponentLookup<SharedTimeline> Timelines;
            [ReadOnly] public ComponentLookup<ShapeDriven> Shaped;
            [ReadOnly] public ComponentLookup<SharedPoseState> States;
            [ReadOnly] public ComponentLookup<SharedCulled> Culling;
            [ReadOnly] public ComponentLookup<Rig> Rigs;
            public bool Everything;
            public int Limit;
            public NativeList<PaletteRange>.ParallelWriter Ranges;

            void Execute(Entity entity, [EntityIndexInQuery] int index, in Skin skin, in SkinBinding binding)
            {
                if (!skin.Value.IsCreated || !Rigs.HasComponent(skin.Rig) ||
                    !Timelines.HasComponent(skin.Rig) || Shaped.HasComponent(skin.Rig))
                    return;
                if (!Everything && IsCulled(skin.Rig, States, Culling, out _))
                    return;
                ref var blob = ref skin.Value.Value;
                var boneCount = blob.Bones.Length;
                if (boneCount <= 0 || boneCount > MaxBones || blob.Bindposes.Length != boneCount)
                    return;
                var rigReference = Rigs[skin.Rig];
                if (!rigReference.Value.IsCreated)
                    return;
                var rigCount = rigReference.Value.Value.Bones.Length;
                if (rigCount <= 0 || rigCount > MaxBones)
                    return;
                var start = (int)binding.MatrixBase;
                if (start <= 0 || start > Limit - boneCount)
                    return;
                Ranges.AddNoResize(new PaletteRange { Start = start, Count = boneCount, Index = index, Entity = entity });
            }
        }

        [BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
        unsafe partial struct PaletteJob : IJobEntity
        {
            [ReadOnly] public ComponentLookup<Rig> Rigs;
            [ReadOnly] public ComponentLookup<SharedRetarget> Retargets;
            [ReadOnly] public BufferLookup<BoneEntity> Bones;
            [ReadOnly] public ComponentLookup<SharedPoseState> States;
            [ReadOnly] public ComponentLookup<SharedCulled> Culling;
            [ReadOnly] public BufferLookup<SharedCommittedPose> Poses;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public NativeHashMap<Entity, UploadedPalette>.ReadOnly Uploaded;
            [ReadOnly] public NativeArray<int> Offsets;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Built;
            [NativeDisableParallelForRestriction] public NativeArray<float4x4> Staging;

            void Execute(Entity entity, [EntityIndexInQuery] int index, in Skin skin)
            {
                var offset = Offsets[index];
                if (offset < 0)
                    return;
                ref var blob = ref skin.Value.Value;
                var boneCount = blob.Bones.Length;
                var culled = IsCulled(skin.Rig, States, Culling, out var state);
                if (culled && Uploaded.TryGetValue(entity, out var previous) && previous.Matches(skin.Rig, blob.Id, boneCount))
                {
                    new ReadOnlySpan<float4x4>(previous.Matrices.Ptr, boneCount)
                        .CopyTo(Staging.AsSpan().Slice(offset, boneCount));
                    Built[index] = Restored;
                    return;
                }
                var rigReference = Rigs[skin.Rig];
                ref var rig = ref rigReference.Value.Value;
                var rigCount = rig.Bones.Length;
                Span<Pose> localPose = stackalloc Pose[rigCount];
                Span<int> parents = stackalloc int[rigCount];
                for (var b = 0; b < rigCount; b++)
                    parents[b] = rig.Bones[b].Parent;
                var committed = state.Frame.Initialized != 0;
                var entities = !culled && Retargets.HasComponent(skin.Rig) && ReadBoneTransforms(skin.Rig, localPose);
                if (!entities && (!committed || !ReadCommitted(skin.Rig, localPose)))
                    Rest(ref rig, localPose);
                Span<Affine> palette = stackalloc Affine[boneCount];
                var built = Build(ref blob, parents, localPose, palette);
                if (!built && entities)
                    return;
                for (var b = 0; b < boneCount; b++)
                {
                    var joint = palette[b];
                    Staging[offset + b] = built
                        ? new float4x4(
                            new float4(Conversions.ToUnity(joint.C0), 0f), new float4(Conversions.ToUnity(joint.C1), 0f),
                            new float4(Conversions.ToUnity(joint.C2), 0f), new float4(Conversions.ToUnity(joint.C3), 1f))
                        : GpuFrame.Identity;
                }
                Built[index] = 1;
            }

            bool ReadBoneTransforms(Entity rig, Span<Pose> local)
            {
                if (!Bones.TryGetBuffer(rig, out var bones) || bones.Length != local.Length)
                    return false;
                for (var b = 0; b < local.Length; b++)
                {
                    if (!Transforms.TryGetComponent(bones[b].Value, out var transform))
                        return false;
                    local[b] = new Pose
                    {
                        Position = Conversions.ToMotion(transform.Position),
                        Rotation = Conversions.ToMotion(transform.Rotation),
                        Scale = PaletteScale(transform.Scale)
                    };
                }
                return true;
            }

            bool ReadCommitted(Entity rig, Span<Pose> local)
            {
                if (!Poses.TryGetBuffer(rig, out var committed) || committed.Length != local.Length)
                    return false;
                for (var b = 0; b < local.Length; b++)
                {
                    var pose = committed[b].Value;
                    local[b] = new Pose
                    {
                        Position = pose.Position,
                        Rotation = pose.Rotation,
                        Scale = PaletteScale(pose.Scale.X)
                    };
                }
                return true;
            }

            static void Rest(ref RigBlob rig, Span<Pose> local)
            {
                for (var b = 0; b < local.Length; b++)
                {
                    var rest = rig.Bones[b].Rest;
                    local[b] = new Pose
                    {
                        Position = Conversions.ToMotion(rest.Position),
                        Rotation = Conversions.ToMotion(rest.Rotation),
                        Scale = PaletteScale(rest.Scale.x)
                    };
                }
            }

            static Float3 PaletteScale(float scale) =>
                SharedFamilyPose.IsUnitBoneScale(scale) ? Float3.One : new Float3(scale, scale, scale);

            static bool Build(ref SkinBlob blob, ReadOnlySpan<int> parents, ReadOnlySpan<Pose> localPose, Span<Affine> palette)
            {
                var rigCount = parents.Length;
                var boneCount = palette.Length;
                Span<RigidPose> model = stackalloc RigidPose[rigCount];
                if (RigidMath.Model(parents, localPose, model) != AnimationError.None)
                    return false;
                Span<Affine> affineModel = stackalloc Affine[rigCount];
                for (var b = 0; b < rigCount; b++)
                    affineModel[b] = ToAffine(model[b]);
                Span<Affine> bindMatrices = stackalloc Affine[boneCount];
                for (var b = 0; b < boneCount; b++)
                    bindMatrices[b] = ToAffine(blob.Bindposes[b]);
                var paletteToRig = new ReadOnlySpan<int>(blob.Bones.GetUnsafePtr(), boneCount);
                return SkinPalette.Build(affineModel, paletteToRig, bindMatrices, ToAffine(blob.MeshFromRig), palette)
                    == AnimationError.None;
            }

            static Affine ToAffine(in RigidPose pose)
            {
                var x = Quaternion.Rotate(pose.Rotation, new Float3(1f, 0f, 0f));
                var y = Quaternion.Rotate(pose.Rotation, new Float3(0f, 1f, 0f));
                var z = Quaternion.Rotate(pose.Rotation, new Float3(0f, 0f, 1f));
                return new Affine(x, y, z, pose.Position);
            }

            static Affine ToAffine(in float3x4 matrix)
            {
                return new Affine(
                    Conversions.ToMotion(matrix.c0), Conversions.ToMotion(matrix.c1),
                    Conversions.ToMotion(matrix.c2), Conversions.ToMotion(matrix.c3));
            }
        }
    }
}
