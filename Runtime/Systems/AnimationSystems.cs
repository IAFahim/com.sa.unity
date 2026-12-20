using System;
using SA.Motion.Inertialization;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace SA
{
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    public partial class AnimationSystemGroup : ComponentSystemGroup { }

    [UpdateInGroup(typeof(AnimationSystemGroup), OrderFirst = true)]
    [RequireMatchingQueriesForUpdate]
    public partial struct PlaybackSystem : ISystem
    {
        [BurstCompile]
        public void OnUpdate(ref SystemState state) =>
            state.Dependency = new StepJob { DeltaTime = SystemAPI.Time.DeltaTime }.ScheduleParallel(state.Dependency);

        [BurstCompile]
        [WithNone(typeof(SharedTimeline))]
        partial struct StepJob : IJobEntity
        {
            public float DeltaTime;

            void Execute(in Rig rig, in TimeScale scale, in DynamicBuffer<ClipAsset> clips, ref DynamicBuffer<ClipState> states)
            {
                if (rig.Value.IsCreated)
                    Playback.Step(ref states, clips.AsNativeArray().AsReadOnlySpan(), DeltaTime * scale.Value);
            }
        }
    }

    static class BoneWrite
    {
        public static void Apply(Entity entity, in BonePose pose, ref ComponentLookup<LocalTransform> transforms, ref ComponentLookup<PostTransformMatrix> postTransforms)
        {
            var uniform = pose.Scale.x;
            if (postTransforms.HasComponent(entity))
            {
                var nonuniform = uniform != pose.Scale.y || uniform != pose.Scale.z;
                postTransforms[entity] = new PostTransformMatrix { Value = nonuniform ? float4x4.Scale(pose.Scale) : float4x4.identity };
                if (nonuniform)
                    uniform = 1f;
            }
            transforms[entity] = LocalTransform.FromPositionRotationScale(pose.Position, pose.Rotation, uniform);
        }
    }

    static class TransitionScratch
    {
        const int MaxStackFrames = 256;

        public static NativeArray<float3x3> AllocateFallback(int frameCount) => frameCount > MaxStackFrames
            ? new NativeArray<float3x3>(frameCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory)
            : default;
    }

    [UpdateInGroup(typeof(AnimationSystemGroup))]
    [UpdateAfter(typeof(PlaybackSystem))]
    [RequireMatchingQueriesForUpdate]
    public partial struct CpuPoseSystem : ISystem
    {
        NativeHashMap<Entity, Entity> owners;

        public void OnCreate(ref SystemState state) =>
            owners = new NativeHashMap<Entity, Entity>(128, Allocator.Persistent);

        public void OnDestroy(ref SystemState state)
        {
            state.Dependency.Complete();
            owners.Dispose();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            var transforms = SystemAPI.GetComponentLookup<LocalTransform>();
            var postTransforms = SystemAPI.GetComponentLookup<PostTransformMatrix>();
            var driven = SystemAPI.GetComponentLookup<PoseDriven>(true);
            var cleared = new ClearOwners { Owners = owners }.Schedule(state.Dependency);
            var collected = new CollectOwners { Owners = owners }.Schedule(cleared);
            state.Dependency = new PoseJob { Transforms = transforms, PostTransforms = postTransforms, Driven = driven, Owners = owners }.ScheduleParallel(collected);
            state.Dependency = new InertialPoseJob { DeltaTime = SystemAPI.Time.DeltaTime, Transforms = transforms, PostTransforms = postTransforms, Driven = driven, Owners = owners }.ScheduleParallel(state.Dependency);
        }

        [BurstCompile]
        struct ClearOwners : IJob
        {
            public NativeHashMap<Entity, Entity> Owners;

            public void Execute() => Owners.Clear();
        }

        [BurstCompile]
        [WithAll(typeof(CpuEngine))]
        partial struct CollectOwners : IJobEntity
        {
            public NativeHashMap<Entity, Entity> Owners;

            void Execute(Entity rig, in DynamicBuffer<BoneEntity> bones)
            {
                for (var b = 0; b < bones.Length; b++)
                {
                    var entity = bones[b].Value;
                    if (entity == Entity.Null)
                        continue;
                    if (!Owners.TryAdd(entity, rig) && Owners[entity] != rig)
                        Owners[entity] = Entity.Null;
                }
            }
        }

        [BurstCompile]
        [WithAll(typeof(CpuEngine))]
        [WithNone(typeof(SharedTimeline), typeof(TransitionIntent), typeof(RigCulled))]
        partial struct PoseJob : IJobEntity
        {
            [NativeDisableParallelForRestriction] public ComponentLookup<LocalTransform> Transforms;
            [NativeDisableParallelForRestriction] public ComponentLookup<PostTransformMatrix> PostTransforms;
            [ReadOnly] public ComponentLookup<PoseDriven> Driven;
            [ReadOnly] public NativeHashMap<Entity, Entity> Owners;

            void Execute(Entity rigEntity, in Rig rig, in DynamicBuffer<ClipAsset> clips, in DynamicBuffer<MaskAsset> masks, in DynamicBuffer<ClipState> states, in DynamicBuffer<BoneEntity> bones)
            {
                if (!rig.Value.IsCreated)
                    return;
                ref var blob = ref rig.Value.Value;
                var view = states.AsNativeArray().AsReadOnlySpan();
                Span<int> order = stackalloc int[view.Length];
                LayerOrder.Of(view, order);
                var count = math.min(bones.Length, blob.Bones.Length);
                for (var b = 0; b < count; b++)
                {
                    var entity = bones[b].Value;
                    if (!Owners.TryGetValue(entity, out var owner) || owner != rigEntity
                        || !Driven.HasComponent(entity) || !Driven.IsComponentEnabled(entity) || !Transforms.HasComponent(entity))
                        continue;
                    var pose = Evaluation.Bone(ref blob, clips.AsNativeArray().AsReadOnlySpan(), masks.AsNativeArray().AsReadOnlySpan(), view, order, b);
                    BoneWrite.Apply(entity, pose, ref Transforms, ref PostTransforms);
                }
            }
        }

        [BurstCompile]
        [WithAll(typeof(CpuEngine))]
        [WithNone(typeof(SharedTimeline), typeof(RigCulled))]
        partial struct InertialPoseJob : IJobEntity
        {
            public float DeltaTime;
            [NativeDisableParallelForRestriction] public ComponentLookup<LocalTransform> Transforms;
            [NativeDisableParallelForRestriction] public ComponentLookup<PostTransformMatrix> PostTransforms;
            [ReadOnly] public ComponentLookup<PoseDriven> Driven;
            [ReadOnly] public NativeHashMap<Entity, Entity> Owners;

            void Execute(Entity rigEntity, in Rig rig, in TimeScale scale, in DynamicBuffer<ClipAsset> clips, in DynamicBuffer<MaskAsset> masks, in DynamicBuffer<ClipState> states, in DynamicBuffer<BoneEntity> bones, ref DynamicBuffer<TransitionIntent> intents, ref DynamicBuffer<BoneTransition> transitions)
            {
                if (!rig.Value.IsCreated)
                    return;
                ref var blob = ref rig.Value.Value;
                var view = states.AsNativeArray().AsReadOnlySpan();
                Span<int> order = stackalloc int[view.Length];
                LayerOrder.Of(view, order);
                var maskView = masks.AsNativeArray().AsReadOnlySpan();
                var pending = intents.AsNativeArray().AsReadOnlySpan();
                var delta = math.abs(DeltaTime * scale.Value);
                var count = math.min(math.min(bones.Length, blob.Bones.Length), transitions.Length);
                var beginning = Inertial.AnyPending(pending);
                var tracking = beginning;
                for (var b = 0; !tracking && b < count; b++)
                    tracking = Inertial.Blending(transitions[b]);
                var drawnCount = tracking ? count : 0;
                var frameCount = drawnCount + (beginning ? count : 0);
                using var fallback = TransitionScratch.AllocateFallback(frameCount);
                Span<float3x3> scratch = fallback.IsCreated ? fallback.AsSpan() : stackalloc float3x3[frameCount];
                var drawn = scratch.Slice(0, drawnCount);
                var outgoing = scratch.Slice(drawnCount);
                for (var b = 0; b < count; b++)
                {
                    var parent = blob.Bones[b].Parent;
                    var linked = parent >= 0 && parent < b;
                    var parentNow = tracking && linked ? drawn[parent] : float3x3.identity;
                    var parentBefore = beginning && linked ? outgoing[parent] : float3x3.identity;
                    var entity = bones[b].Value;
                    if (!Owners.TryGetValue(entity, out var owner) || owner != rigEntity
                        || !Driven.HasComponent(entity) || !Driven.IsComponentEnabled(entity) || !Transforms.HasComponent(entity))
                    {
                        if (!tracking)
                            continue;
                        var held = Transforms.HasComponent(entity) ? Transforms[entity] : LocalTransform.Identity;
                        var linear = PoseAlgebra.Linear(new BonePose { Position = held.Position, Rotation = held.Rotation, Scale = held.Scale });
                        drawn[b] = math.mul(parentNow, linear);
                        if (beginning)
                            outgoing[b] = math.mul(parentBefore, linear);
                        continue;
                    }
                    ref var transition = ref transitions.ElementAt(b);
                    var destination = Evaluation.Bone(ref blob, clips.AsNativeArray().AsReadOnlySpan(), maskView, view, order, b);
                    if (beginning)
                        outgoing[b] = math.mul(parentBefore, Inertial.Linear(transition, destination));
                    var begin = Inertial.Begins(pending, maskView, b, out var seconds);
                    var pose = Inertial.Step(ref transition, destination, begin, seconds, delta, parentBefore, parentNow);
                    BoneWrite.Apply(entity, pose, ref Transforms, ref PostTransforms);
                    if (tracking)
                        drawn[b] = math.mul(parentNow, PoseAlgebra.Linear(pose));
                }
                Inertial.Consume(ref intents);
            }
        }
    }

    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateBefore(typeof(SkinningSystem))]
    [RequireMatchingQueriesForUpdate]
    public partial struct GpuTransitionSystem : ISystem
    {
        [BurstCompile]
        public void OnUpdate(ref SystemState state) =>
            state.Dependency = new TransitionJob { DeltaTime = SystemAPI.Time.DeltaTime }.ScheduleParallel(state.Dependency);

        [BurstCompile]
        [WithNone(typeof(CpuEngine), typeof(SharedTimeline), typeof(RigCulled))]
        partial struct TransitionJob : IJobEntity
        {
            public float DeltaTime;

            void Execute(in Rig rig, in TimeScale scale, in DynamicBuffer<ClipAsset> clips, in DynamicBuffer<MaskAsset> masks, in DynamicBuffer<ClipState> states, ref DynamicBuffer<TransitionIntent> intents, ref DynamicBuffer<GpuBoneTransition> transitions, ref DynamicBuffer<RecentClipState> recent, ref RecentFrames frames)
            {
                if (!rig.Value.IsCreated)
                    return;
                ref var blob = ref rig.Value.Value;
                var delta = math.abs(DeltaTime * scale.Value);
                var shift = frames.Count == 0 || (math.isfinite(delta) && delta > 0f);
                var pending = intents.AsNativeArray().AsReadOnlySpan();
                byte added = 0;
                if (Inertial.AnyPending(pending) || (frames.Offsets & (RecentFrames.Added | RecentFrames.Latest)) != 0)
                {
                    var clipView = clips.AsNativeArray().AsReadOnlySpan();
                    var maskView = masks.AsNativeArray().AsReadOnlySpan();
                    var view = states.AsNativeArray().AsReadOnlySpan();
                    var history = recent.Reinterpret<ClipState>().AsNativeArray().AsReadOnlySpan();
                    var latest = history.Slice(0, frames.LatestStates);
                    var before = history.Slice(frames.LatestStates);
                    var latestLive = (frames.Offsets & RecentFrames.Latest) != 0;
                    var beforeLive = (frames.Offsets & RecentFrames.Before) != 0;
                    var count = math.min(blob.Bones.Length, transitions.Length);
                    var beginning = Inertial.AnyPending(pending);
                    Span<int> currentOrder = stackalloc int[beginning ? view.Length : 0];
                    Span<int> latestOrder = stackalloc int[beginning && frames.Count > 0 ? latest.Length : 0];
                    Span<int> beforeOrder = stackalloc int[beginning && frames.Count > 1 ? before.Length : 0];
                    if (beginning)
                    {
                        LayerOrder.Of(view, currentOrder);
                        if (frames.Count > 0)
                            LayerOrder.Of(latest, latestOrder);
                        if (frames.Count > 1)
                            LayerOrder.Of(before, beforeOrder);
                    }
                    var frameBones = beginning ? count : 0;
                    var frameCount = frameBones * 2;
                    using var fallback = TransitionScratch.AllocateFallback(frameCount);
                    Span<float3x3> scratch = fallback.IsCreated ? fallback.AsSpan() : stackalloc float3x3[frameCount];
                    var latestLinear = scratch.Slice(0, frameBones);
                    var beforeLinear = scratch.Slice(frameBones);
                    for (var b = 0; b < count; b++)
                    {
                        ref var bone = ref transitions.ElementAt(b);
                        var begins = Inertial.Begins(pending, maskView, b, out var seconds);
                        if (beginning)
                        {
                            var parent = blob.Bones[b].Parent;
                            var linked = parent >= 0 && parent < b;
                            var latestParent = linked ? latestLinear[parent] : float3x3.identity;
                            var beforeParent = linked ? beforeLinear[parent] : float3x3.identity;
                            var current = Evaluation.Bone(ref blob, clipView, maskView, view, currentOrder, b);
                            var latestPose = frames.Count > 0
                                ? Inertial.Outgoing(Evaluation.Bone(ref blob, clipView, maskView, latest, latestOrder, b), bone.Latest, latestLive, latestParent)
                                : current;
                            var beforePose = frames.Count > 1
                                ? Inertial.Outgoing(Evaluation.Bone(ref blob, clipView, maskView, before, beforeOrder, b), bone.Before, beforeLive, beforeParent)
                                : latestPose;
                            latestLinear[b] = math.mul(latestParent, PoseAlgebra.Linear(latestPose));
                            beforeLinear[b] = math.mul(beforeParent, PoseAlgebra.Linear(beforePose));
                            if (begins)
                            {
                                var outgoing = default(PoseHistory);
                                if (frames.Count > 1)
                                    outgoing.Capture(Inertial.ToMotion(beforePose), 0f);
                                if (frames.Count > 0)
                                    outgoing.Capture(Inertial.ToMotion(latestPose), frames.Interval);
                                bone.Offset = PoseTransition.Create(outgoing, Inertial.ToMotion(current), seconds);
                                bone.Elapsed = 0f;
                                bone.Frame = latestParent;
                            }
                        }
                        if (Inertial.Advance(ref bone, delta))
                            added = RecentFrames.Added;
                        if (shift)
                        {
                            bone.Before = bone.Latest;
                            bone.Latest = bone.Added;
                        }
                    }
                }
                Inertial.Consume(ref intents);
                if (!shift)
                {
                    frames.Offsets = (byte)((frames.Offsets & ~RecentFrames.Added) | added);
                    return;
                }
                frames.Offsets = (byte)(added | (added != 0 ? RecentFrames.Latest : 0) | ((frames.Offsets & RecentFrames.Latest) != 0 ? RecentFrames.Before : 0));
                Remember(ref recent, ref frames, states);
                frames.Interval = frames.Count == 0 ? 0f : delta;
                frames.Count = (byte)math.min(frames.Count + 1, 2);
            }

            static void Remember(ref DynamicBuffer<RecentClipState> recent, ref RecentFrames frames, in DynamicBuffer<ClipState> states)
            {
                var current = states.Length;
                var latest = frames.LatestStates;
                recent.ResizeUninitialized(current + latest);
                for (var i = latest - 1; i >= 0; i--)
                    recent[current + i] = recent[i];
                for (var i = 0; i < current; i++)
                    recent[i] = new RecentClipState { Value = states[i] };
                frames.LatestStates = current;
            }
        }
    }

    [UpdateInGroup(typeof(AnimationSystemGroup))]
    [UpdateAfter(typeof(CpuPoseSystem))]
    public partial class PoseConstraintSystemGroup : ComponentSystemGroup { }
}
