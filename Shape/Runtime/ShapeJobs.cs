using System;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using SA.Animation;
using SA.Motion.Inertialization;
using SA.Motion.Mechanics;
using SA.Motion.Numerics;
using SA.Motion.Unity;
using SA.Shape;

namespace SA.Shape.Unity
{
    [BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
    internal unsafe struct ShapeRigJob : IJobChunk
    {
        const int CanonicalBones = ShapeTimelineSystem.CanonicalBones;
        const int MaxRigBones = ShapeTimelineSystem.MaxRigBones;
        const int BoneCountFault = ShapeTimelineSystem.BoneCountFault;
        const int DefinitionFault = ShapeTimelineSystem.DefinitionFault;
        const int ChannelFault = ShapeTimelineSystem.ChannelFault;
        const int RowsFault = ShapeTimelineSystem.RowsFault;
        const int StepFault = ShapeTimelineSystem.StepFault;
        const int PhysicalFault = ShapeTimelineSystem.PhysicalFault;
        const int GeometryFault = ShapeTimelineSystem.GeometryFault;
        const int MorphFault = ShapeTimelineSystem.MorphFault;
        const int BoneEntityFault = ShapeTimelineSystem.BoneEntityFault;
        const int FamilyFault = ShapeTimelineSystem.FamilyFault;
        const int SampleFault = ShapeTimelineSystem.SampleFault;
        const int BlendFault = ShapeTimelineSystem.BlendFault;
        const int RemapFault = ShapeTimelineSystem.RemapFault;
        const int SmoothFault = ShapeTimelineSystem.SmoothFault;
        public float DeltaTime;
        public uint Stamp;
        [ReadOnly] public EntityTypeHandle EntityType;
        [ReadOnly] public ComponentTypeHandle<Rig> RigType;
        [ReadOnly] public ComponentTypeHandle<SharedTableRef> TableType;
        [ReadOnly] public BufferTypeHandle<SharedClipAsset> ClipType;
        [ReadOnly] public BufferTypeHandle<SharedClipLayoutRef> LayoutType;
        public BufferTypeHandle<SharedContribution> ContributionType;
        [ReadOnly] public BufferTypeHandle<BoneEntity> BoneType;
        public ComponentTypeHandle<SharedClock> ClockType;
        [ReadOnly] public ComponentTypeHandle<ShapeDefinitionRef> DefinitionType;
        public BufferTypeHandle<ShapeChannelState> ChannelType;
        public ComponentTypeHandle<ShapeState> ShapeStateType;
        public ComponentTypeHandle<ShapePoseState> PoseStateType;
        public BufferTypeHandle<ShapeBoneFrame> BoneFrameType;
        public BufferTypeHandle<ShapeNeutralPose> NeutralType;
        public BufferTypeHandle<ShapeDisplayedPose> DisplayedType;
        public BufferTypeHandle<ShapeBoneOffset> OffsetType;
        public BufferTypeHandle<ShapeScalar> ScalarType;
        public BufferTypeHandle<ShapePreviousContribution> PreviousContributionType;
        public BufferTypeHandle<ShapePreviousLayer> PreviousLayerType;
        [ReadOnly] public NativeArray<Pose> FamilyReference;
        [ReadOnly] public NativeArray<int> CanonicalParents;
        [NativeDisableParallelForRestriction] public ComponentLookup<LocalTransform> Transforms;
        [NativeDisableParallelForRestriction] public ComponentLookup<PostTransformMatrix> PostTransforms;
        [NativeDisableParallelForRestriction] public ComponentLookup<ShapePhysical> Physicals;
        [NativeDisableParallelForRestriction] public ComponentLookup<ShapeContactState> Contacts;
        [NativeDisableParallelForRestriction] public ComponentLookup<ShapeRootMotion> RootMotions;
        [ReadOnly] public ComponentLookup<ShapeReachTargets> ReachTargets;
        [NativeDisableParallelForRestriction] public ComponentLookup<ShapeReachStatus> ReachStatuses;
        [ReadOnly] public ComponentLookup<Parent> Parents;
        [ReadOnly] public ComponentLookup<LocalToWorld> ParentWorlds;
        [NativeDisableParallelForRestriction] public BufferLookup<ShapeSkinDeformation> Deformations;
        [NativeDisableParallelForRestriction] public BufferLookup<ShapeMorphWeight> MorphWeights;
        public NativeQueue<SharedFault>.ParallelWriter Faults;
        [ReadOnly] public NativeParallelHashSet<Entity>.ReadOnly SerialRigs;
        public bool Serial;
        public bool PrepareBuffers;

        [BurstDiscard]
        static void MarkManaged(ref byte native) => native = 0;

        static ReadOnlySpan<T> View<T>(ref BlobArray<T> array) where T : unmanaged =>
            new ReadOnlySpan<T>(array.GetUnsafePtr(), array.Length);

        void Fault(Entity rig, int kind, int first, int second) =>
            Faults.Enqueue(new SharedFault { Rig = rig, Kind = kind, First = first, Second = second });

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var entities = chunk.GetNativeArray(EntityType);
            var rigs = chunk.GetNativeArray(ref RigType);
            var tables = chunk.GetNativeArray(ref TableType);
            var clips = chunk.GetBufferAccessor(ref ClipType);
            var layouts = chunk.GetBufferAccessor(ref LayoutType);
            var contributions = chunk.GetBufferAccessor(ref ContributionType);
            var bones = chunk.GetBufferAccessor(ref BoneType);
            var clocks = chunk.GetNativeArray(ref ClockType);
            var definitions = chunk.GetNativeArray(ref DefinitionType);
            var channels = chunk.GetBufferAccessor(ref ChannelType);
            var shapeStates = chunk.GetNativeArray(ref ShapeStateType);
            var poseStates = chunk.GetNativeArray(ref PoseStateType);
            var boneFrames = chunk.GetBufferAccessor(ref BoneFrameType);
            var neutralPoses = chunk.GetBufferAccessor(ref NeutralType);
            var displayedPoses = chunk.GetBufferAccessor(ref DisplayedType);
            var boneOffsets = chunk.GetBufferAccessor(ref OffsetType);
            var scalars = chunk.GetBufferAccessor(ref ScalarType);
            var previousContributions = chunk.GetBufferAccessor(ref PreviousContributionType);
            var previousLayers = chunk.GetBufferAccessor(ref PreviousLayerType);
            for (var i = 0; i < chunk.Count; i++)
            {
                if (!PrepareBuffers && SerialRigs.Contains(entities[i]) != Serial)
                    continue;
                var clock = clocks[i];
                var shapeState = shapeStates[i];
                var poseState = poseStates[i];
                var rigChannels = channels[i];
                var rigBoneFrames = boneFrames[i];
                var rigNeutral = neutralPoses[i];
                var rigDisplayed = displayedPoses[i];
                var rigOffsets = boneOffsets[i];
                var rigScalars = scalars[i];
                var rigPreviousContributions = previousContributions[i];
                var rigPreviousLayers = previousLayers[i];
                if (PrepareBuffers)
                {
                    if (PreparePose(rigs[i], tables[i], definitions[i], rigChannels, ref poseState, ref rigBoneFrames, ref rigNeutral,
                        ref rigDisplayed, ref rigOffsets, ref rigScalars, ref rigPreviousContributions, ref rigPreviousLayers))
                        poseStates[i] = poseState;
                    continue;
                }
                var rigContributions = contributions[i];
                Evaluate(entities[i], rigs[i], tables[i], clips[i], layouts[i], ref rigContributions, bones[i], ref clock, definitions[i],
                    ref rigChannels, ref shapeState, ref poseState, ref rigBoneFrames, ref rigNeutral, ref rigDisplayed, ref rigOffsets,
                    ref rigScalars, ref rigPreviousContributions, ref rigPreviousLayers);
                clocks[i] = clock;
                shapeStates[i] = shapeState;
                poseStates[i] = poseState;
            }
        }

        static bool PreparePose(in Rig rig, in SharedTableRef table, in ShapeDefinitionRef definition,
            in DynamicBuffer<ShapeChannelState> channels, ref ShapePoseState state, ref DynamicBuffer<ShapeBoneFrame> boneFrames,
            ref DynamicBuffer<ShapeNeutralPose> neutral, ref DynamicBuffer<ShapeDisplayedPose> displayed,
            ref DynamicBuffer<ShapeBoneOffset> offsets, ref DynamicBuffer<ShapeScalar> scalars,
            ref DynamicBuffer<ShapePreviousContribution> previousContributions, ref DynamicBuffer<ShapePreviousLayer> previousLayers)
        {
            if (!rig.Value.IsCreated || !table.Value.IsCreated || !definition.Value.IsCreated)
                return false;
            var boneCount = rig.Value.Value.Bones.Length;
            var channelCount = definition.Value.Value.Channels.Length;
            if (boneCount <= 0 || boneCount > MaxRigBones || channelCount > ShapeParameters.MaxChannels || channels.Length != channelCount
                || (state.BoneCount == boneCount && state.ChannelCount == channelCount))
                return false;
            state = new ShapePoseState { BoneCount = boneCount, ChannelCount = channelCount };
            SharedFamilySystem.ClearPoseBuffer(boneFrames, boneCount);
            SharedFamilySystem.ClearPoseBuffer(neutral, boneCount);
            SharedFamilySystem.ClearPoseBuffer(displayed, boneCount);
            SharedFamilySystem.ClearPoseBuffer(offsets, boneCount);
            SharedFamilySystem.ClearPoseBuffer(scalars, boneCount + channelCount);
            SharedFamilySystem.ClearPoseBuffer(previousContributions, SharedFamilyControl.MaxContributions);
            SharedFamilySystem.ClearPoseBuffer(previousLayers, SharedFamilyControl.MaxContributions);
            for (var i = 0; i < channelCount; i++)
                scalars[boneCount + i] = new ShapeScalar { Value = channels[i].Value };
            return true;
        }

        void Evaluate(Entity entity, in Rig rigReference, in SharedTableRef table, in DynamicBuffer<SharedClipAsset> clips,
            in DynamicBuffer<SharedClipLayoutRef> layouts, ref DynamicBuffer<SharedContribution> contributions, in DynamicBuffer<BoneEntity> bones,
            ref SharedClock clockData, in ShapeDefinitionRef definitionReference, ref DynamicBuffer<ShapeChannelState> channels,
            ref ShapeState shapeStateData, ref ShapePoseState state, ref DynamicBuffer<ShapeBoneFrame> boneFrames,
            ref DynamicBuffer<ShapeNeutralPose> neutralPoses, ref DynamicBuffer<ShapeDisplayedPose> displayedPoses,
            ref DynamicBuffer<ShapeBoneOffset> boneOffsets, ref DynamicBuffer<ShapeScalar> scalars,
            ref DynamicBuffer<ShapePreviousContribution> previousContributions, ref DynamicBuffer<ShapePreviousLayer> previousLayers)
        {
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
            var advance = SharedFamilySystem.AdvanceClock(ref clock, DeltaTime, out var seek);
            if (!table.Value.IsCreated)
                return;
            if (!definitionReference.Value.IsCreated)
            {
                Fault(entity, DefinitionFault, 0, 0);
                return;
            }
            ref var definitionData = ref definitionReference.Value.Value;
            var channelCount = definitionData.Channels.Length;
            if (channelCount > ShapeParameters.MaxChannels)
            {
                Fault(entity, StepFault, (int)AnimationError.CapacityExceeded, 0);
                return;
            }
            if (channels.Length != channelCount)
            {
                Fault(entity, ChannelFault, channels.Length, channelCount);
                return;
            }
            var scalarSpan = scalars.Reinterpret<float>().AsNativeArray().AsSpan();
            var motionScales = scalarSpan.Slice(0, boneCount);
            var committedValues = scalarSpan.Slice(boneCount, channelCount);
            var offsets = boneOffsets.Reinterpret<Float3>().AsNativeArray().AsSpan();
            if (state.HasGeometry != 0 && (state.BuiltDefinition != definitionData.Definition || state.BuiltTarget != definitionData.Target))
            {
                state.Frame = default;
                state.HasGeometry = 0;
                for (var i = 0; i < channelCount; i++)
                    committedValues[i] = channels[i].Value;
            }
            if (state.Table != table.Source)
            {
                state.Table = table.Source;
                state.Frame = default;
                state.HasGeometry = 0;
            }
            ref var tableLayout = ref table.Value.Value;
            var binding = tableLayout.Binding;
            var rows = View(ref tableLayout.Rows);
            if (rows.Length != boneCount)
            {
                Fault(entity, RowsFault, rows.Length, boneCount);
                return;
            }
            var shapeState = shapeStateData;
            var definitionChannels = View(ref definitionData.Channels);
            Span<float> requestedValues = stackalloc float[channelCount];
            Span<float> steppedValues = stackalloc float[channelCount];
            Span<ShapeParameter> currentParameters = stackalloc ShapeParameter[channelCount];
            Span<ShapeParameter> nextParameters = stackalloc ShapeParameter[channelCount];
            for (var i = 0; i < channelCount; i++)
            {
                requestedValues[i] = channels[i].Requested;
                currentParameters[i] = new ShapeParameter(channels[i].Value, channels[i].Velocity);
            }
            var stepError = ShapeParameters.Step(definitionChannels, requestedValues, currentParameters, advance, nextParameters);
            if (stepError != AnimationError.None)
            {
                Fault(entity, StepFault, (int)stepError, 0);
                return;
            }
            for (var i = 0; i < channelCount; i++)
                steppedValues[i] = nextParameters[i].Value;
            var shapeChanged = ShapeRevision.HasEffectiveChange(committedValues, steppedValues);
            var candidate = shapeState.Revision + (shapeChanged ? 1UL : 0UL);
            var livePhysical = Physicals.HasComponent(entity) && Physicals[entity].LivePhysical != 0;
            if (shapeChanged && livePhysical)
            {
                var physical = Physicals[entity];
                ShapePhysicalSync.RevertRequests(channels);
                physical.PendingRebuild = 0;
                physical.Diagnostic = ShapePhysicalSync.LivePhysicalRefusal;
                Physicals[entity] = physical;
                Fault(entity, PhysicalFault, 0, 0);
                return;
            }
            if (bones.Length < boneCount)
            {
                Fault(entity, BoneEntityFault, bones.Length, boneCount);
                return;
            }
            if (!SharedFamilySystem.ActiveClipsAvailable(contributions, clips, layouts))
            {
                Fault(entity, ShapeTimelineSystem.InvalidClipFault, 0, 0);
                return;
            }
            var hasRootMotion = RootMotions.HasComponent(entity);
            var rootMotion = hasRootMotion ? RootMotions[entity] : default;
            var publishGeometry = state.HasGeometry == 0 || shapeChanged || (hasRootMotion && !(rootMotion.StrideScale > 0f));
            var geometry = state.Geometry;
            Span<Float3> evaluatedOffsets = stackalloc Float3[publishGeometry ? boneCount : 0];
            Span<float> evaluatedScales = stackalloc float[publishGeometry ? boneCount : 0];
            Span<Affine> deformations = stackalloc Affine[publishGeometry ? boneCount : 0];
            Span<RigidPose> rigModels = stackalloc RigidPose[publishGeometry ? boneCount : 0];
            if (publishGeometry)
            {
                var profile = new ShapeProfile(definitionData.Definition, definitionData.Target,
                    definitionData.SupportA, definitionData.SupportB, definitionData.Grounding,
                    definitionData.MinimumLength, definitionData.MaximumLength,
                    definitionData.MinimumSkinScale, definitionData.MaximumSkinScale);
                var definition = new ShapeDefinition(profile, definitionChannels, View(ref definitionData.Offsets),
                    View(ref definitionData.Skin), View(ref definitionData.Frames));
                Span<float> lengthScales = stackalloc float[boneCount];
                Span<Float3> skinScales = stackalloc Float3[boneCount];
                var workspace = new ShapeWorkspace(evaluatedOffsets, lengthScales, evaluatedScales,
                    skinScales, deformations, rigModels);
                var geometryError = ShapeRig.Evaluate(definition, binding, rows, steppedValues, candidate, workspace, out geometry);
                if (geometryError != AnimationError.None)
                {
                    Fault(entity, GeometryFault, (int)geometryError, 0);
                    return;
                }
            }
            var poseOffsets = publishGeometry ? evaluatedOffsets : offsets;
            var poseScales = publishGeometry ? evaluatedScales : motionScales;
            Span<ClipContribution> ordered = stackalloc ClipContribution[SharedFamilyControl.MaxContributions];
            Span<int> sources = stackalloc int[SharedFamilyControl.MaxContributions];
            Span<double> samples = stackalloc double[SharedFamilyControl.MaxContributions];
            var active = SharedFamilySystem.GatherContributions(contributions, layouts, clock, advance, seek, ordered, sources, samples);
            ordered = ordered.Slice(0, active);
            Span<LayerInput> layers = stackalloc LayerInput[SharedFamilyControl.MaxContributions];
            layers = layers.Slice(0, LayerOrder.GroupShared(ordered, layers));
            var family = active > 0 ? clips[(int)ordered[0].Clip.Slot].Value.Value.Family : binding.Family;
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
                var error = SharedFamilySystem.SampleClip(layouts[(int)ordered[i].Clip.Slot], ordered[i].SampleSeconds,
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
            var remap = family == binding.Target && boneCount == CanonicalBones
                ? RetargetTable.ApplyReferenceGeometry(family, binding, geometry.Retarget, canonical, blended, rows, poseOffsets,
                    canonicalModel, targetModel, destination)
                : RetargetTable.ApplyGeometry(family, binding, geometry.Retarget, canonical, blended, rows, poseOffsets,
                    canonicalModel, targetModel, destination);
            if (remap != AnimationError.None)
            {
                Fault(entity, RemapFault, (int)remap, 0);
                return;
            }
            var previous = previousContributions.Reinterpret<ClipContribution>().AsNativeArray().AsSpan();
            var membershipChanged = !SharedFamilySystem.SameMembers(ordered, previous, state.Frame.Motion.ContributionCount);
            if (membershipChanged)
                clock.Continuity++;
            var pausedChange = advance == 0f && (publishGeometry || membershipChanged);
            if (advance == 0f && !seek && !pausedChange && state.Frame.Motion.Initialized != 0)
            {
                clockData = clock;
                return;
            }
            if (seek || pausedChange)
                clock.Tick++;
            var frame = new AnimationFrame(clock.Tick, 0, clock.Continuity, clock.Seconds, advance, clock.Transition,
                seek || pausedChange ? FrameMode.Seek : FrameMode.Advance, 0.1f);
            var moveRig = false;
            var rigTransform = default(LocalTransform);
            if (hasRootMotion)
            {
                if (publishGeometry)
                    rootMotion.StrideScale = StrideScale(rows, rigModels, reference, geometry.Retarget.HeightRatio);
                rootMotion.Tick = clock.Tick;
                rootMotion.Delta = RigidPose.Identity;
                if (advance > 0f && !livePhysical)
                {
                    var error = BlendRootMotion(contributions, layouts, sources.Slice(0, active), advance,
                        rootMotion.StrideScale, out rootMotion.Delta);
                    if (error != AnimationError.None)
                    {
                        Fault(entity, ShapeTimelineSystem.RootMotionFault, (int)error, 0);
                        return;
                    }
                    moveRig = rootMotion.ApplyToRig != 0 && Transforms.HasComponent(entity);
                    if (moveRig)
                    {
                        rigTransform = Transforms[entity];
                        rigTransform.Position = rigTransform.TransformPoint(Conversions.ToUnity(rootMotion.Delta.Position));
                        rigTransform.Rotation = math.normalize(math.mul(rigTransform.Rotation, Conversions.ToUnity(rootMotion.Delta.Rotation)));
                        if (!math.all(math.isfinite(rigTransform.Position)) || !math.all(math.isfinite(rigTransform.Rotation.value)))
                        {
                            Fault(entity, ShapeTimelineSystem.RootMotionFault, (int)AnimationError.InvalidFrame, 0);
                            return;
                        }
                    }
                }
            }
            Span<BoneFrameState> boneScratch = stackalloc BoneFrameState[boneCount];
            Span<Pose> destinationScratch = stackalloc Pose[boneCount];
            Span<Pose> neutralScratch = stackalloc Pose[boneCount];
            Span<Pose> displayScratch = stackalloc Pose[boneCount];
            Span<RigidPose> poseModels = stackalloc RigidPose[boneCount];
            Span<PoseVelocity> zeroVelocity = stackalloc PoseVelocity[boneCount];
            zeroVelocity.Clear();
            var displayed = displayedPoses.Reinterpret<Pose>().AsNativeArray();
            var workspacePose = new ShapePoseWorkspace(destinationScratch, neutralPoses.Reinterpret<Pose>().AsNativeArray().AsSpan(),
                neutralScratch, displayed.AsSpan(), displayScratch, poseModels);
            var committedBones = boneFrames.Reinterpret<BoneFrameState>().AsNativeArray().AsSpan();
            var committedLayers = previousLayers.Reinterpret<LayerInput>().AsNativeArray().AsSpan();
            var smooth = ShapeTimelinePose.Prepare(frame, ordered, layers, true, destination,
                zeroVelocity, geometry, binding, rows, poseOffsets, poseScales,
                state.Frame, committedBones, boneScratch, previous, committedLayers, workspacePose, out var prepared, out var action);
            var publishReach = false;
            var reach = default(ShapeReachStatus);
            if (smooth == AnimationError.None && action != FrameAction.Reused)
            {
                publishReach = ReachTargets.HasComponent(entity) && ReachStatuses.HasComponent(entity) && Transforms.HasComponent(entity);
                if (publishReach)
                {
                    reach = frame.Mode == FrameMode.Seek || membershipChanged ? default : ReachStatuses[entity];
                    if (livePhysical)
                        reach = default;
                    else
                    {
                        var targets = ReachTargets[entity];
                        var actor = moveRig ? rigTransform : Transforms[entity];
                        var world = actor.ToMatrix();
                        if (Parents.HasComponent(entity) && ParentWorlds.HasComponent(Parents[entity].Value))
                            world = math.mul(ParentWorlds[Parents[entity].Value].Value, world);
                        var skin = publishGeometry ? deformations : Deformations.HasBuffer(entity)
                            ? Deformations[entity].Reinterpret<Affine>().AsNativeArray().AsSpan() : default;
                        SolveContacts(targets, ref reach, ref definitionData, rows, contributions, layouts,
                            sources.Slice(0, active), samples.Slice(0, active), world, skin, displayScratch, poseModels);
                    }
                }
                smooth = ShapeTimelinePose.Commit(prepared, ordered, layers, boneScratch, workspacePose,
                    ref state.Frame, committedBones, previous, committedLayers);
            }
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
            if (action == FrameAction.Reused)
                return;
            if (publishGeometry)
            {
                state.Geometry = geometry;
                evaluatedOffsets.CopyTo(offsets);
                evaluatedScales.CopyTo(motionScales);
                state.HasGeometry = 1;
                state.BuiltDefinition = definitionData.Definition;
                state.BuiltTarget = definitionData.Target;
                if (shapeChanged)
                {
                    for (var i = 0; i < channelCount; i++)
                        committedValues[i] = steppedValues[i];
                    shapeState.Revision = candidate;
                }
                if (Deformations.HasBuffer(entity))
                {
                    var published = Deformations[entity];
                    if (published.Length != boneCount)
                        published.ResizeUninitialized(boneCount);
                    for (var b = 0; b < boneCount; b++)
                        published[b] = new ShapeSkinDeformation { Value = deformations[b] };
                }
                var morphCount = definitionData.Morphs.Length;
                if (morphCount > 0 && MorphWeights.HasBuffer(entity))
                {
                    using var weights = new NativeArray<float>(morphCount, Allocator.Temp);
                    var weightBuffer = MorphWeights[entity];
                    if (weightBuffer.Length != morphCount)
                        weightBuffer.ResizeUninitialized(morphCount);
                    if (ShapeMorphs.Evaluate(definitionChannels, steppedValues, View(ref definitionData.Morphs),
                        View(ref definitionData.MorphEffects), weights.AsSpan()) == AnimationError.None)
                    {
                        for (var m = 0; m < morphCount; m++)
                            weightBuffer[m] = new ShapeMorphWeight { Value = weights[m] };
                    }
                    else
                    {
                        Fault(entity, MorphFault, 0, 0);
                    }
                }
                var supportA = definitionData.SupportA;
                var supportB = definitionData.SupportB;
                if (Contacts.HasComponent(entity) && (uint)supportA.Bone < (uint)boneCount && (uint)supportB.Bone < (uint)boneCount)
                {
                    ShapeContactUpload.MarkerPoint(rigModels[supportA.Bone], deformations[supportA.Bone], supportA.Offset, out var soleA);
                    ShapeContactUpload.MarkerPoint(rigModels[supportB.Bone], deformations[supportB.Bone], supportB.Offset, out var soleB);
                    Contacts[entity] = new ShapeContactState
                    {
                        SoleA = soleA,
                        SoleB = soleB,
                        HipHeight = state.Geometry.HipHeight,
                        GroundY = state.Geometry.GroundY,
                        Revision = candidate
                    };
                }
            }
            SharedFamilySystem.CommitSamples(contributions, sources, samples.Slice(0, active));
            for (var b = 0; b < boneCount; b++)
            {
                var boneEntity = bones[b].Value;
                if (!Transforms.HasComponent(boneEntity))
                    continue;
                var pose = displayed[b];
                var uniform = pose.Scale.X;
                Transforms[boneEntity] = LocalTransform.FromPositionRotationScale(
                    Conversions.ToUnity(pose.Position), Conversions.ToUnity(pose.Rotation), uniform);
                if (PostTransforms.HasComponent(boneEntity))
                    PostTransforms[boneEntity] = new PostTransformMatrix
                    {
                        Value = float4x4.Scale(uniform != 0f ? Conversions.ToUnity(pose.Scale) / uniform : 1f)
                    };
            }
            for (var i = 0; i < channelCount; i++)
                channels[i] = new ShapeChannelState { Id = channels[i].Id, Requested = channels[i].Requested, Value = nextParameters[i].Value, Velocity = nextParameters[i].Velocity };
            shapeStateData = shapeState;
            clockData = clock;
            if (hasRootMotion)
                RootMotions[entity] = rootMotion;
            if (moveRig)
                Transforms[entity] = rigTransform;
            if (publishReach)
                ReachStatuses[entity] = reach;
        }

        const int LeftUpperLeg = 48;
        const int RightUpperLeg = 52;
        const int LeftUpperArm = 11;
        const int RightUpperArm = 30;

        static void SolveContacts(in ShapeReachTargets targets, ref ShapeReachStatus reach, ref ShapeDefinitionData definition,
            ReadOnlySpan<RetargetRow> rows, in DynamicBuffer<SharedContribution> contributions,
            in DynamicBuffer<SharedClipLayoutRef> layouts, ReadOnlySpan<int> sources, ReadOnlySpan<double> samples,
            float4x4 world, ReadOnlySpan<Affine> skin, Span<Pose> pose, Span<RigidPose> models)
        {
            if (targets.PlantFeet == 0 && targets.LeftHand.Enabled == 0 && targets.RightHand.Enabled == 0)
            {
                reach = default;
                return;
            }
            var determinant = math.determinant(world);
            if (!math.isfinite(determinant) || determinant <= 1e-12f)
            {
                reach = default;
                return;
            }
            var inverseWorld = math.inverse(world);
            Span<Pose> solved = stackalloc Pose[pose.Length];
            Span<RigidPose> solvedModels = stackalloc RigidPose[pose.Length];
            if (targets.PlantFeet != 0)
            {
                var left = MapLimb(rows, LeftUpperLeg);
                var right = MapLimb(rows, RightUpperLeg);
                var weights = ContactWeights(contributions, layouts, sources, samples);
                var worldRotation = new quaternion(math.orthonormalize(new float3x3(world)));
                var leftSole = MarkerForFoot(rows, left.End, definition.SupportA, definition.SupportB);
                var rightSole = MarkerForFoot(rows, right.End, definition.SupportA, definition.SupportB);
                SolveFoot(ref reach.LeftFoot, weights.x, left, leftSole, world, inverseWorld, worldRotation,
                    skin, rows, pose, models, solved, solvedModels);
                SolveFoot(ref reach.RightFoot, weights.y, right, rightSole, world, inverseWorld, worldRotation,
                    skin, rows, pose, models, solved, solvedModels);
            }
            else
            {
                reach.LeftFoot = default;
                reach.RightFoot = default;
            }
            reach.LeftHandResidual = SolveHand(targets.LeftHand, LeftUpperArm, world, inverseWorld, rows, pose, models, solved, solvedModels);
            reach.RightHandResidual = SolveHand(targets.RightHand, RightUpperArm, world, inverseWorld, rows, pose, models, solved, solvedModels);
        }

        static ShapeMarker MarkerForFoot(ReadOnlySpan<RetargetRow> rows, int foot, in ShapeMarker first, in ShapeMarker second)
        {
            if (IsOnFoot(rows, first.Bone, foot))
                return first;
            return IsOnFoot(rows, second.Bone, foot) ? second : new ShapeMarker(-1, Float3.Zero);
        }

        static bool IsOnFoot(ReadOnlySpan<RetargetRow> rows, int marker, int foot)
        {
            if (foot <= 0 || (uint)marker >= (uint)rows.Length)
                return false;
            while (marker > foot)
                marker = rows[marker].Parent;
            return marker == foot;
        }

        static void SolveFoot(ref ShapeFootAnchor anchor, float weight, in ShapeLimb limb, in ShapeMarker sole,
            float4x4 world, float4x4 inverseWorld, quaternion worldRotation, ReadOnlySpan<Affine> skin,
            ReadOnlySpan<RetargetRow> rows, Span<Pose> pose, Span<RigidPose> models, Span<Pose> solved, Span<RigidPose> solvedModels)
        {
            if (weight < 0.5f || limb.End == 0 || (uint)sole.Bone >= (uint)skin.Length)
            {
                anchor = default;
                return;
            }
            if (anchor.Released != 0)
                return;
            var foot = models[limb.End];
            if (!ShapeContactUpload.MarkerPoint(models[sole.Bone], skin[sole.Bone], sole.Offset, out var point))
            {
                anchor = default;
                return;
            }
            if (anchor.Planted == 0)
            {
                anchor.WorldPosition = math.transform(world, Conversions.ToUnity(point));
                anchor.WorldRotation = math.mul(worldRotation, Conversions.ToUnity(foot.Rotation));
                anchor.Planted = 1;
                return;
            }
            var localRotation = Conversions.ToMotion(math.mul(math.inverse(worldRotation), anchor.WorldRotation));
            var localPoint = Conversions.ToMotion(math.transform(inverseWorld, anchor.WorldPosition));
            var soleInAnkle = Quaternion.Rotate(Quaternion.InverseUnit(foot.Rotation), point - foot.Position);
            var ankle = localPoint - Quaternion.Rotate(localRotation, soleInAnkle);
            var target = new ShapeContactTarget(ankle, models[limb.Middle].Position, localRotation);
            var error = ShapeContactUpload.Reach(rows, pose, limb, target, solvedModels, solved, out _);
            if (error != AnimationError.None || !ShapeContactUpload.MarkerPoint(solvedModels[sole.Bone], skin[sole.Bone], sole.Offset, out var reached))
            {
                anchor = default;
                return;
            }
            anchor.Residual = math.distance(math.transform(world, Conversions.ToUnity(reached)), anchor.WorldPosition);
            if (anchor.Residual >= 0.01f)
            {
                anchor.Planted = 0;
                anchor.Released = 1;
                return;
            }
            solved.CopyTo(pose);
            solvedModels.CopyTo(models);
        }

        static float SolveHand(in ShapeReachTarget target, int canonicalUpper, float4x4 world, float4x4 inverseWorld,
            ReadOnlySpan<RetargetRow> rows, Span<Pose> pose, Span<RigidPose> models, Span<Pose> solved, Span<RigidPose> solvedModels)
        {
            if (target.Enabled == 0)
                return 0f;
            var limb = MapLimb(rows, canonicalUpper);
            if (limb.End == 0)
                return -1f;
            var position = Conversions.ToMotion(math.transform(inverseWorld, target.WorldPosition));
            var goal = new ShapeContactTarget(position, models[limb.Middle].Position, default, false);
            if (ShapeContactUpload.Reach(rows, pose, limb, goal, solvedModels, solved, out var result) != AnimationError.None)
                return -1f;
            solved.CopyTo(pose);
            solvedModels.CopyTo(models);
            return math.distance(math.transform(world, Conversions.ToUnity(result.Reached)), target.WorldPosition);
        }

        static float4 ContactWeights(in DynamicBuffer<SharedContribution> contributions, in DynamicBuffer<SharedClipLayoutRef> layouts,
            ReadOnlySpan<int> sources, ReadOnlySpan<double> samples)
        {
            var total = 0d;
            var weights = double4.zero;
            for (var i = 0; i < sources.Length; i++)
            {
                var contribution = contributions[sources[i]];
                if (contribution.Layer != 0)
                    continue;
                var clip = layouts[contribution.Clip];
                ref var layout = ref clip.Value.Value;
                var contacts = View(ref layout.ContactWeights);
                if (!contacts.IsEmpty && SampleLocator.Locate(layout.Duration, layout.SampleCount, samples[i], clip.Loop != 0,
                    out var frame) == AnimationError.None)
                    weights += (double4)math.lerp(contacts[frame.First], contacts[frame.Second], frame.Alpha) * contribution.Weight;
                total += contribution.Weight;
            }
            return total > 0d ? (float4)(weights / total) : float4.zero;
        }

        static float StrideScale(ReadOnlySpan<RetargetRow> rows, ReadOnlySpan<RigidPose> model,
            ReadOnlySpan<Pose> canonical, float fallback)
        {
            var left = MapLimb(rows, LeftUpperLeg);
            var right = MapLimb(rows, RightUpperLeg);
            var length = LimbLength(model, left) + LimbLength(model, right);
            var referenceLength = CanonicalLegLength(canonical, LeftUpperLeg, left)
                + CanonicalLegLength(canonical, RightUpperLeg, right);
            return length > 1e-5f && referenceLength > 1e-5f ? length / referenceLength : fallback;
        }

        static ShapeLimb MapLimb(ReadOnlySpan<RetargetRow> rows, int canonicalUpper)
        {
            var upper = 0;
            var middle = 0;
            var end = 0;
            for (var i = 1; i < rows.Length; i++)
            {
                var role = rows[i].Source - canonicalUpper;
                if (role == 0)
                    upper = i;
                else if (role == 1)
                    middle = i;
                else if (role == 2)
                    end = i;
            }
            return upper > 0 && middle > upper && end > middle ? new ShapeLimb(upper, middle, end) : default;
        }

        static float LimbLength(ReadOnlySpan<RigidPose> model, in ShapeLimb limb) =>
            (model[limb.Middle].Position - model[limb.Upper].Position).Length
            + (model[limb.End].Position - model[limb.Middle].Position).Length;

        static float CanonicalLegLength(ReadOnlySpan<Pose> canonical, int upper, in ShapeLimb limb) =>
            limb.End > 0 ? canonical[upper + 1].Position.Length + canonical[upper + 2].Position.Length : 0f;

        static AnimationError BlendRootMotion(in DynamicBuffer<SharedContribution> contributions,
            in DynamicBuffer<SharedClipLayoutRef> layouts, ReadOnlySpan<int> sources, float advance, float scale, out RigidPose result)
        {
            result = RigidPose.Identity;
            var totalWeight = 0d;
            var position = double3.zero;
            var rotation = double4.zero;
            foreach (var source in sources)
            {
                var contribution = contributions[source];
                if (contribution.Layer != 0)
                    continue;
                var clip = layouts[contribution.Clip];
                ref var layout = ref clip.Value.Value;
                var interval = RigidPose.Identity;
                if (layout.RootMotion.Length != 0)
                {
                    var seconds = contribution.Sample + advance * contribution.Speed;
                    var error = RootMotion.Delta(View(ref layout.RootMotion), layout.Duration, contribution.Sample, seconds,
                        clip.Loop != 0, scale, out interval);
                    if (error != AnimationError.None)
                        return error;
                }
                var direction = Conversions.ToUnity(interval.Rotation).value;
                position += (double3)Conversions.ToUnity(interval.Position) * contribution.Weight;
                rotation += (double4)(direction.w < 0f ? -direction : direction) * contribution.Weight;
                totalWeight += contribution.Weight;
            }
            if (totalWeight > 0d)
                result = new RigidPose(Conversions.ToMotion((float3)(position / totalWeight)),
                    Conversions.ToMotion(new quaternion(math.normalizesafe((float4)(rotation / totalWeight), quaternion.identity.value))));
            return result.IsValid ? AnimationError.None : AnimationError.InvalidFrame;
        }

    }

    [BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
    internal struct ShapeMeasureJob : IJobChunk
    {
        const int MaxBones = ShapeSkinPaletteSystem.MaxBones;
        [ReadOnly] public ComponentLookup<ShapeDriven> Shaped;
        [ReadOnly] public ComponentLookup<Rig> Rigs;
        [ReadOnly] public BufferLookup<BoneEntity> Bones;
        [ReadOnly] public BufferLookup<ShapeSkinDeformation> Deformations;
        public int Limit;
        public NativeList<PaletteRange>.ParallelWriter Ranges;
        [ReadOnly] public ComponentTypeHandle<Skin> SkinType;
        [ReadOnly] public ComponentTypeHandle<SkinBinding> BindingType;
        [ReadOnly] public NativeArray<int> ChunkBase;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var skins = chunk.GetNativeArray(ref SkinType);
            var bindings = chunk.GetNativeArray(ref BindingType);
            var first = ChunkBase[unfilteredChunkIndex];
            for (var i = 0; i < chunk.Count; i++)
                Measure(first + i, skins[i], bindings[i]);
        }

        void Measure(int index, in Skin skin, in SkinBinding binding)
        {
            if (!skin.Value.IsCreated || !Shaped.HasComponent(skin.Rig))
                return;
            if (!Bones.HasBuffer(skin.Rig) || !Deformations.HasBuffer(skin.Rig) || !Rigs.HasComponent(skin.Rig))
                return;
            ref var blob = ref skin.Value.Value;
            var boneCount = blob.Bones.Length;
            if (boneCount <= 0 || boneCount > MaxBones || blob.Bindposes.Length != boneCount)
                return;
            var rigCount = Bones[skin.Rig].Length;
            if (rigCount <= 0 || rigCount > MaxBones || Deformations[skin.Rig].Length != rigCount)
                return;
            var rigReference = Rigs[skin.Rig];
            if (!rigReference.Value.IsCreated || rigReference.Value.Value.Bones.Length != rigCount)
                return;
            var start = (int)binding.MatrixBase;
            if (start <= 0 || start > Limit - boneCount)
                return;
            Ranges.AddNoResize(new PaletteRange { Start = start, Count = boneCount, Index = index });
        }
    }

    [BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
    internal unsafe struct ShapePaletteJob : IJobChunk
    {
        [ReadOnly] public ComponentLookup<Rig> Rigs;
        [ReadOnly] public BufferLookup<BoneEntity> Bones;
        [ReadOnly] public BufferLookup<ShapeSkinDeformation> Deformations;
        [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
        [ReadOnly] public NativeArray<int> Offsets;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Built;
        [NativeDisableParallelForRestriction] public NativeArray<float4x4> Staging;
        [ReadOnly] public ComponentTypeHandle<Skin> SkinType;
        [ReadOnly] public NativeArray<int> ChunkBase;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var skins = chunk.GetNativeArray(ref SkinType);
            var first = ChunkBase[unfilteredChunkIndex];
            for (var i = 0; i < chunk.Count; i++)
                Build(first + i, skins[i]);
        }

        void Build(int index, in Skin skin)
        {
            var offset = Offsets[index];
            if (offset < 0)
                return;
            ref var blob = ref skin.Value.Value;
            var boneCount = blob.Bones.Length;
            var rigBones = Bones[skin.Rig];
            var rigCount = rigBones.Length;
            var rigReference = Rigs[skin.Rig];
            ref var rig = ref rigReference.Value.Value;
            Span<Pose> localPose = stackalloc Pose[rigCount];
            Span<int> parents = stackalloc int[rigCount];
            for (var b = 0; b < rigCount; b++)
            {
                if (!Transforms.TryGetComponent(rigBones[b].Value, out var transform))
                    return;
                localPose[b] = new Pose
                {
                    Position = Conversions.ToMotion(transform.Position),
                    Rotation = Conversions.ToMotion(transform.Rotation),
                    Scale = Float3.One
                };
                parents[b] = rig.Bones[b].Parent;
            }
            Span<RigidPose> model = stackalloc RigidPose[rigCount];
            if (RigidMath.Model(parents, localPose, model) != AnimationError.None)
                return;
            Span<Affine> bindMatrices = stackalloc Affine[boneCount];
            for (var b = 0; b < boneCount; b++)
                bindMatrices[b] = ToAffine(blob.Bindposes[b]);
            Span<Affine> affineModel = stackalloc Affine[rigCount];
            Span<Affine> palette = stackalloc Affine[boneCount];
            Span<Float3x3> normals = stackalloc Float3x3[boneCount];
            var paletteToRig = new ReadOnlySpan<int>(blob.Bones.GetUnsafePtr(), boneCount);
            var build = ShapeSkinUpload.BuildPalette(ToAffine(blob.MeshFromRig), model,
                Deformations[skin.Rig].Reinterpret<Affine>().AsNativeArray().AsReadOnlySpan(), paletteToRig, bindMatrices,
                affineModel, palette, normals);
            if (build != AnimationError.None)
                return;
            for (var b = 0; b < boneCount; b++)
            {
                var joint = palette[b];
                Staging[offset + b] = new float4x4(
                    new float4(Conversions.ToUnity(joint.C0), 0f), new float4(Conversions.ToUnity(joint.C1), 0f),
                    new float4(Conversions.ToUnity(joint.C2), 0f), new float4(Conversions.ToUnity(joint.C3), 1f));
            }
            Built[index] = 1;
        }

        static Affine ToAffine(in float3x4 matrix)
        {
            return new Affine(
                Conversions.ToMotion(matrix.c0), Conversions.ToMotion(matrix.c1),
                Conversions.ToMotion(matrix.c2), Conversions.ToMotion(matrix.c3));
        }
    }
}
