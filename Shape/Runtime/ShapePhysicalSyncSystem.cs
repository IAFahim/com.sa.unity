using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using SA;
using SA.Animation;
using SA.Motion.Numerics;

namespace SA.Shape.Unity
{
    public struct ShapePhysicalSyncDiagnostics
    {
        public FixedString512Bytes Diagnostic { get; internal set; }
        public int Rebuilt { get; internal set; }
        public int Refused { get; internal set; }
        public int Stale { get; internal set; }
    }

    [UpdateInGroup(typeof(FixedStepSimulationSystemGroup))]
    public partial struct ShapePhysicalSyncSystem : ISystem, ISystemStartStop
    {
        internal const int MaxBones = 128;

        EntityQuery physicalQuery;
        ShapePhysicalSyncJob sync;
        NativeArray<int> parents;
        NativeArray<ShapePhysicalRest> restSnapshot;
        NativeArray<Affine> affines;
        NativeArray<float> previous;
        NativeArray<ShapePhysicalBody> nextBodies;
        NativeArray<ShapePhysicalJoint> nextJoints;
        NativeReference<ShapePhysicalSyncDiagnostics> diagnostics;
        JobHandle pending;

        public static string LastDiagnostic => GetDiagnostics(World.DefaultGameObjectInjectionWorld).Diagnostic.ToString();
        public static int LastRebuilt => GetDiagnostics(World.DefaultGameObjectInjectionWorld).Rebuilt;
        public static int LastRefused => GetDiagnostics(World.DefaultGameObjectInjectionWorld).Refused;
        public static int LastStale => GetDiagnostics(World.DefaultGameObjectInjectionWorld).Stale;

        public static ShapePhysicalSyncDiagnostics GetDiagnostics(World world)
        {
            if (world == null || !world.IsCreated)
                return default;
            var handle = world.Unmanaged.GetExistingUnmanagedSystem<ShapePhysicalSyncSystem>();
            if (handle == SystemHandle.Null)
                return default;
            ref var system = ref world.Unmanaged.GetUnsafeSystemRef<ShapePhysicalSyncSystem>(handle);
            system.pending.Complete();
            return system.diagnostics.Value;
        }

        public void OnCreate(ref SystemState state)
        {
            physicalQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<ShapeDriven, ShapeState, ShapeSkinDeformation, ShapePhysicalRest, ShapeContactState, Rig>()
                .WithAllRW<ShapePhysical>().WithAllRW<ShapeChannelState>()
                .WithAllRW<ShapePhysicalBody>().WithAllRW<ShapePhysicalJoint>()
                .Build(ref state);
            state.RequireForUpdate(physicalQuery);

            parents = new NativeArray<int>(MaxBones, Allocator.Persistent);
            restSnapshot = new NativeArray<ShapePhysicalRest>(MaxBones, Allocator.Persistent);
            affines = new NativeArray<Affine>(MaxBones, Allocator.Persistent);
            previous = new NativeArray<float>(MaxBones, Allocator.Persistent);
            nextBodies = new NativeArray<ShapePhysicalBody>(MaxBones, Allocator.Persistent);
            nextJoints = new NativeArray<ShapePhysicalJoint>(MaxBones, Allocator.Persistent);
            diagnostics = new NativeReference<ShapePhysicalSyncDiagnostics>(Allocator.Persistent);
            sync = new ShapePhysicalSyncJob
            {
                Entities = state.GetEntityTypeHandle(),
                Physicals = state.GetComponentLookup<ShapePhysical>(),
                Shapes = state.GetComponentTypeHandle<ShapeState>(true),
                Channels = state.GetBufferTypeHandle<ShapeChannelState>(),
                Rest = state.GetBufferTypeHandle<ShapePhysicalRest>(true),
                Bodies = state.GetBufferTypeHandle<ShapePhysicalBody>(),
                Joints = state.GetBufferTypeHandle<ShapePhysicalJoint>(),
                Deformations = state.GetBufferTypeHandle<ShapeSkinDeformation>(true),
                Contacts = state.GetComponentTypeHandle<ShapeContactState>(true),
                Rigs = state.GetComponentTypeHandle<Rig>(true),
                Parents = parents,
                RestSnapshot = restSnapshot,
                Affines = affines,
                Previous = previous,
                NextBodies = nextBodies,
                NextJoints = nextJoints,
                Diagnostics = diagnostics
            };
        }

        public void OnDestroy(ref SystemState state)
        {
            pending.Complete();
            parents.Dispose();
            restSnapshot.Dispose();
            affines.Dispose();
            previous.Dispose();
            nextBodies.Dispose();
            nextJoints.Dispose();
            diagnostics.Dispose();
        }

        public void OnStartRunning(ref SystemState state)
        {
        }

        public void OnStopRunning(ref SystemState state)
        {
            pending.Complete();
            diagnostics.Value = new ShapePhysicalSyncDiagnostics { Diagnostic = diagnostics.Value.Diagnostic };
        }

        public void OnUpdate(ref SystemState state)
        {
            sync.Entities.Update(ref state);
            sync.Physicals.Update(ref state);
            sync.Shapes.Update(ref state);
            sync.Channels.Update(ref state);
            sync.Rest.Update(ref state);
            sync.Bodies.Update(ref state);
            sync.Joints.Update(ref state);
            sync.Deformations.Update(ref state);
            sync.Contacts.Update(ref state);
            sync.Rigs.Update(ref state);
            pending = sync.Schedule(physicalQuery, state.Dependency);
            state.Dependency = pending;
        }
    }

    [BurstCompile(FloatPrecision.High, FloatMode.Strict)]
    internal struct ShapePhysicalSyncJob : IJobChunk
    {
        public EntityTypeHandle Entities;
        public ComponentLookup<ShapePhysical> Physicals;
        [ReadOnly] public ComponentTypeHandle<ShapeState> Shapes;
        public BufferTypeHandle<ShapeChannelState> Channels;
        [ReadOnly] public BufferTypeHandle<ShapePhysicalRest> Rest;
        public BufferTypeHandle<ShapePhysicalBody> Bodies;
        public BufferTypeHandle<ShapePhysicalJoint> Joints;
        [ReadOnly] public BufferTypeHandle<ShapeSkinDeformation> Deformations;
        [ReadOnly] public ComponentTypeHandle<ShapeContactState> Contacts;
        [ReadOnly] public ComponentTypeHandle<Rig> Rigs;

        public NativeArray<int> Parents;
        public NativeArray<ShapePhysicalRest> RestSnapshot;
        public NativeArray<Affine> Affines;
        public NativeArray<float> Previous;
        public NativeArray<ShapePhysicalBody> NextBodies;
        public NativeArray<ShapePhysicalJoint> NextJoints;
        public NativeReference<ShapePhysicalSyncDiagnostics> Diagnostics;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var diagnostics = Diagnostics.Value;
            if (unfilteredChunkIndex == 0)
                diagnostics = new ShapePhysicalSyncDiagnostics { Diagnostic = diagnostics.Diagnostic };
            var entities = chunk.GetNativeArray(Entities);
            var shapes = chunk.GetNativeArray(ref Shapes);
            var channels = chunk.GetBufferAccessor(ref Channels);
            var rest = chunk.GetBufferAccessor(ref Rest);
            var bodies = chunk.GetBufferAccessor(ref Bodies);
            var joints = chunk.GetBufferAccessor(ref Joints);
            var deformations = chunk.GetBufferAccessor(ref Deformations);
            var contacts = chunk.GetNativeArray(ref Contacts);
            var rigs = chunk.GetNativeArray(ref Rigs);
            var matching = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
            while (matching.NextEntityIndex(out var index))
            {
                var entity = entities[index];
                var physical = Physicals[entity];
                if (SyncEntity(ref physical, shapes[index], channels[index], rest[index], bodies[index], joints[index],
                    deformations[index], contacts[index], rigs[index], ref diagnostics))
                    Physicals[entity] = physical;
            }
            Diagnostics.Value = diagnostics;
        }

        bool SyncEntity(ref ShapePhysical physical, in ShapeState shapeState, DynamicBuffer<ShapeChannelState> channels,
            DynamicBuffer<ShapePhysicalRest> rest, DynamicBuffer<ShapePhysicalBody> bodies, DynamicBuffer<ShapePhysicalJoint> joints,
            DynamicBuffer<ShapeSkinDeformation> deformations, in ShapeContactState contact, in Rig rigReference,
            ref ShapePhysicalSyncDiagnostics diagnostics)
        {
            var boneCount = rest.Length;
            if (boneCount == 0)
                return false;
            if (physical.LivePhysical != 0)
            {
                var dirty = bodies.Length != boneCount || shapeState.Revision != physical.AppliedRevision || ShapePhysicalSync.HasPendingChange(channels);
                if (!dirty)
                    return false;
                ShapePhysicalSync.RevertRequests(channels);
                physical.PendingRebuild = 0;
                if (bodies.Length != boneCount)
                    physical.Diagnostic = ShapePhysicalSync.LivePhysicalUnbuilt;
                else
                    physical.Diagnostic = ShapePhysicalSync.LivePhysicalRefusal;
                diagnostics.Diagnostic = physical.Diagnostic;
                diagnostics.Refused++;
                return true;
            }
            if (bodies.Length == boneCount && joints.Length == boneCount && physical.PendingRebuild == 0)
            {
                if (shapeState.Revision != physical.AppliedRevision)
                {
                    physical.Diagnostic = ShapePhysicalSync.StaleSnapshotText(physical.AppliedRevision, shapeState.Revision);
                    diagnostics.Diagnostic = physical.Diagnostic;
                    diagnostics.Stale++;
                    return true;
                }
                if (physical.Diagnostic.Length > 0)
                {
                    physical.Diagnostic = default;
                    return true;
                }
                return false;
            }
            if (deformations.Length != boneCount || contact.Revision != shapeState.Revision)
            {
                physical.Diagnostic = ShapePhysicalSync.WaitingForGeometryText(shapeState.Revision);
                diagnostics.Diagnostic = physical.Diagnostic;
                return true;
            }
            if (!rigReference.Value.IsCreated || rigReference.Value.Value.Bones.Length != boneCount ||
                boneCount > ShapePhysicalSyncSystem.MaxBones)
            {
                physical.PendingRebuild = 0;
                physical.Diagnostic = ShapePhysicalSync.RebuildFailedText(AnimationError.InvalidTable);
                diagnostics.Diagnostic = physical.Diagnostic;
                return true;
            }
            ref var rig = ref rigReference.Value.Value;
            var range = Parents.GetSubArray(0, boneCount);
            for (var b = 0; b < boneCount; b++)
                range[b] = rig.Bones[b].Parent;
            var restRange = RestSnapshot.GetSubArray(0, boneCount);
            for (var b = 0; b < boneCount; b++)
                restRange[b] = rest[b];
            var affineRange = Affines.GetSubArray(0, boneCount);
            for (var b = 0; b < boneCount; b++)
                affineRange[b] = deformations[b].Value;
            var massRange = Previous.GetSubArray(0, boneCount);
            var hasPrevious = bodies.Length == boneCount;
            for (var b = 0; b < boneCount; b++)
                massRange[b] = hasPrevious ? bodies[b].Mass : 0f;
            var bodyRange = NextBodies.GetSubArray(0, boneCount);
            var jointRange = NextJoints.GetSubArray(0, boneCount);
            var error = ShapePhysicalSync.RefitRig(
                range.AsSpan(),
                restRange.AsSpan(),
                affineRange.AsSpan(),
                massRange.AsSpan(),
                ShapePhysicalControl.PolicyOrDefault(physical.MassPolicy),
                bodyRange.AsSpan(),
                jointRange.AsSpan());
            if (error != AnimationError.None)
            {
                physical.PendingRebuild = 0;
                physical.Diagnostic = ShapePhysicalSync.RebuildFailedText(error);
                diagnostics.Diagnostic = physical.Diagnostic;
                return true;
            }
            if (bodies.Length != boneCount)
                bodies.ResizeUninitialized(boneCount);
            if (joints.Length != boneCount)
                joints.ResizeUninitialized(boneCount);
            for (var b = 0; b < boneCount; b++)
            {
                bodies[b] = NextBodies[b];
                joints[b] = NextJoints[b];
            }
            physical.AppliedRevision = shapeState.Revision;
            physical.PendingRebuild = 0;
            physical.Diagnostic = default;
            diagnostics.Rebuilt++;
            return true;
        }
    }
}
