using NUnit.Framework;
using SA.Motion.Inertialization;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;

namespace SA.Tests
{
    public class TransitionTests
    {
        const float Frame = 1f / 60f;

        static BonePose Pose(float3 position, quaternion rotation) => new BonePose { Position = position, Rotation = rotation, Scale = 1f };

        static string Show(BonePose p) => $"p=({p.Position.x:F3},{p.Position.y:F3},{p.Position.z:F3}) q=({p.Rotation.value.x:F3},{p.Rotation.value.y:F3},{p.Rotation.value.z:F3},{p.Rotation.value.w:F3}) s=({p.Scale.x:F3},{p.Scale.y:F3},{p.Scale.z:F3})";

        static BonePose Read(LocalTransform transform) => new BonePose { Position = transform.Position, Rotation = transform.Rotation, Scale = transform.Scale };

        [Test]
        public void LocomotionSwitchPreservesGaitPhaseWithoutRestartingRepeatedCalls()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.Gait");
            var entity = world.EntityManager.CreateEntity(typeof(ClipState), typeof(TransitionIntent));
            var states = world.EntityManager.GetBuffer<ClipState>(entity);
            var intents = world.EntityManager.GetBuffer<TransitionIntent>(entity);
            TransitionPlayback.Play(ref states, ref intents, 1, TestRigs.Clip(rig, 0), 0.4f, PlayOptions.Default);
            Playback.Step(ref states, rig.Clips, 0.73f);
            Assert.AreEqual(RequestDecision.Start, TransitionPlayback.PlaySynced(ref states, ref intents, 2, TestRigs.Clip(rig, 1), 0.4f, PlayOptions.Default));
            Assert.AreEqual(0.73f, states[0].Phase, 1e-5f);
            Playback.Step(ref states, rig.Clips, 0.1f);
            var phase = states[0].Phase;
            Assert.AreEqual(RequestDecision.Keep, TransitionPlayback.PlaySynced(ref states, ref intents, 2, TestRigs.Clip(rig, 1), 0.4f, PlayOptions.Default));
            Assert.AreEqual(phase, states[0].Phase);
        }

        [Test]
        public void RepeatingTheSameRequestKeepsRevisionAndPhase()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.Keep");
            var entity = world.EntityManager.CreateEntity(typeof(ClipState), typeof(TransitionIntent));
            var states = world.EntityManager.GetBuffer<ClipState>(entity);
            var intents = world.EntityManager.GetBuffer<TransitionIntent>(entity);
            var clip = TestRigs.Clip(rig, 0);
            Assert.AreEqual(RequestDecision.Start, TransitionPlayback.Play(ref states, ref intents, 7u, clip, 0.3f, PlayOptions.Default));
            Assert.IsTrue(intents[0].Pending);
            Assert.AreEqual(1u, intents[0].Request.Revision);
            Assert.AreEqual(0.3f, intents[0].Seconds, 1e-6f);
            Playback.Step(ref states, rig.Clips, 0.4f);
            Inertial.Consume(ref intents);
            Assert.AreEqual(RequestDecision.Keep, TransitionPlayback.Play(ref states, ref intents, 7u, clip, 0.3f, PlayOptions.Default));
            Assert.IsFalse(intents[0].Pending);
            Assert.AreEqual(1u, intents[0].Request.Revision);
            Assert.AreEqual(1, states.Length);
            Assert.AreEqual(0.4f, states[0].Phase, 1e-6f);
        }

        [Test]
        public void ANewKeyCutsToTheDestinationAndLeavesNoOutgoingState()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.Cut");
            var entity = world.EntityManager.CreateEntity(typeof(ClipState), typeof(TransitionIntent));
            var states = world.EntityManager.GetBuffer<ClipState>(entity);
            var intents = world.EntityManager.GetBuffer<TransitionIntent>(entity);
            TransitionPlayback.Play(ref states, ref intents, 1u, TestRigs.Clip(rig, 0), 0.5f, PlayOptions.Default);
            Playback.Step(ref states, rig.Clips, 0.3f);
            Inertial.Consume(ref intents);
            var next = TestRigs.Clip(rig, 1);
            Assert.AreEqual(RequestDecision.Start, TransitionPlayback.Play(ref states, ref intents, 2u, next, 0.5f, PlayOptions.Default));
            Assert.AreEqual(2u, intents[0].Request.Revision);
            Assert.IsTrue(intents[0].Pending);
            Assert.AreEqual(1, states.Length);
            Assert.IsTrue(states[0].Clip.Is(next));
            Assert.AreEqual(0f, states[0].Phase);
            Assert.AreEqual(1f, states[0].Fade);
            Assert.GreaterOrEqual(states[0].FadeRate, 0f);
        }

        [Test]
        public void ReusingAKeyForADifferentRecipeIsMisuseAndChangesNothing()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.Misuse");
            var entity = world.EntityManager.CreateEntity(typeof(ClipState), typeof(TransitionIntent));
            var states = world.EntityManager.GetBuffer<ClipState>(entity);
            var intents = world.EntityManager.GetBuffer<TransitionIntent>(entity);
            TransitionPlayback.Play(ref states, ref intents, 5u, TestRigs.Clip(rig, 0), 0.5f, PlayOptions.Default);
            Inertial.Consume(ref intents);
            var before = intents[0];
            Assert.AreEqual(RequestDecision.Misuse, TransitionPlayback.Play(ref states, ref intents, 5u, TestRigs.Clip(rig, 1), 0.5f, PlayOptions.Default));
            Assert.AreEqual(before.Request, intents[0].Request);
            Assert.IsFalse(intents[0].Pending);
            Assert.AreEqual(1, states.Length);
            Assert.IsTrue(states[0].Clip.Is(TestRigs.Clip(rig, 0)));
        }

        [Test]
        public void ChangingBlendWeightsInsideOneRecipeIsNotANewTransition()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.Blend");
            var entity = world.EntityManager.CreateEntity(typeof(ClipState), typeof(TransitionIntent));
            var states = world.EntityManager.GetBuffer<ClipState>(entity);
            var intents = world.EntityManager.GetBuffer<TransitionIntent>(entity);
            var clips = new[] { TestRigs.Clip(rig, 0), TestRigs.Clip(rig, 1) };
            Assert.AreEqual(RequestDecision.Start, TransitionPlayback.Blend(ref states, ref intents, 9u, clips, new[] { 0.3f, 0.7f }, 0.4f, PlayOptions.Default));
            Inertial.Consume(ref intents);
            Assert.AreEqual(RequestDecision.Keep, TransitionPlayback.Blend(ref states, ref intents, 9u, clips, new[] { 0.6f, 0.4f }, 0.4f, PlayOptions.Default));
            Assert.IsFalse(intents[0].Pending);
            Assert.AreEqual(1u, intents[0].Request.Revision);
            Assert.AreEqual(2, states.Length);
            Assert.AreEqual(0.6f, states[0].Weight, 1e-6f);
            Assert.AreEqual(0.4f, states[1].Weight, 1e-6f);
        }

        [Test]
        public void StepIsContinuousAtTheSwitchConvergesAndSurvivesAnInterruption()
        {
            var bone = new BoneTransition();
            var a = Pose(new float3(1f, 2f, 3f), quaternion.RotateY(0.5f));
            var b = Pose(new float3(-2f, 0f, 1f), quaternion.RotateX(1.2f));
            var c = Pose(new float3(0.5f, -1f, 4f), quaternion.RotateZ(-0.8f));
            var last = a;
            for (var i = 0; i < 3; i++)
                last = Inertial.Step(ref bone, a, false, 0f, Frame);
            var start = Inertial.Step(ref bone, b, true, 0.5f, Frame);
            Assert.Less(TestRigs.Distance(last, start), 0.01f, "a resting bone barely moves on the switch frame");
            var previous = TestRigs.Distance(start, b);
            Assert.Greater(previous, 1f);
            var before = start;
            var output = start;
            for (var elapsed = Frame; elapsed < 0.2f; elapsed += Frame)
            {
                before = output;
                output = Inertial.Step(ref bone, b, false, 0.5f, Frame);
                var distance = TestRigs.Distance(output, b);
                Assert.LessOrEqual(distance, previous + 1e-6f);
                previous = distance;
            }
            var step = TestRigs.Distance(before, output);
            var interrupted = Inertial.Step(ref bone, c, true, 0.5f, Frame);
            Assert.Less(TestRigs.Distance(output, interrupted), step + 0.01f, "the interrupting frame continues at the old speed instead of jumping");
            for (var elapsed = 0f; elapsed < 0.6f; elapsed += Frame)
                output = Inertial.Step(ref bone, c, false, 0.5f, Frame);
            Assert.Less(TestRigs.Distance(output, c), 1e-6f);
        }

        static (Entity Owner, Entity Child) CpuRig(EntityManager manager, TestRig rig, bool inertial)
        {
            var boneEntities = new Entity[rig.Value.Bones.Length];
            for (var b = 0; b < boneEntities.Length; b++)
                boneEntities[b] = manager.CreateEntity(typeof(LocalTransform), typeof(PoseDriven));
            var owner = manager.CreateEntity(typeof(Rig), typeof(TimeScale), typeof(ClipState), typeof(CpuEngine), typeof(BoneEntity));
            rig.Attach(manager, owner);
            manager.SetComponentData(owner, new Rig { Value = rig.Skeleton });
            manager.SetComponentData(owner, new TimeScale { Value = 1f });
            var bones = manager.GetBuffer<BoneEntity>(owner);
            foreach (var bone in boneEntities)
                bones.Add(new BoneEntity { Value = bone });
            if (inertial)
            {
                manager.AddBuffer<TransitionIntent>(owner);
                manager.AddBuffer<BoneTransition>(owner).Resize(boneEntities.Length, NativeArrayOptions.ClearMemory);
            }
            return (owner, boneEntities[1]);
        }

        static Entity GpuRig(EntityManager manager, TestRig rig)
        {
            var owner = manager.CreateEntity(typeof(Rig), typeof(TimeScale), typeof(ClipState), typeof(TransitionIntent), typeof(RecentClipState), typeof(RecentFrames));
            rig.Attach(manager, owner);
            manager.SetComponentData(owner, new Rig { Value = rig.Skeleton });
            manager.SetComponentData(owner, new TimeScale { Value = 1f });
            manager.AddBuffer<GpuBoneTransition>(owner).Resize(rig.Value.Bones.Length, NativeArrayOptions.ClearMemory);
            return owner;
        }

        static BonePose GpuOutput(EntityManager manager, TestRig rig, Entity owner, int bone) => GpuOutputs(manager, rig, owner)[bone];

        static BonePose[] GpuOutputs(EntityManager manager, TestRig rig, Entity owner)
        {
            var count = rig.Value.Bones.Length;
            var drawn = new BonePose[count];
            var linear = new float3x3[count];
            var live = (manager.GetComponentData<RecentFrames>(owner).Offsets & RecentFrames.Added) != 0;
            var transitions = manager.GetBuffer<GpuBoneTransition>(owner);
            for (var b = 0; b < count; b++)
            {
                var raw = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, TestRigs.View(manager.GetBuffer<ClipState>(owner)), b);
                var parent = rig.Value.Bones[b].Parent;
                var parentLinear = parent >= 0 ? linear[parent] : float3x3.identity;
                var pose = raw;
                if (live)
                {
                    var added = transitions[b].Added;
                    pose = PoseAlgebra.Offset(raw, new BonePose { Position = float3.zero, Rotation = added.Rotation, Scale = added.Scale });
                    pose.Position = raw.Position + math.mul(math.inverse(parentLinear), added.Position);
                }
                drawn[b] = pose;
                linear[b] = math.mul(parentLinear, math.mul(new float3x3(pose.Rotation), float3x3.Scale(pose.Scale)));
            }
            return drawn;
        }

        [Test]
        public void ALargeTranslationOffsetShrinksInRigSpaceInsteadOfSwingingWithItsParent()
        {
            using var rig = TestRigs.Lever();
            using var world = new World("SA.Transition.Lever");
            var manager = world.EntityManager;
            var (owner, child) = CpuRig(manager, rig, true);
            var root = manager.GetBuffer<BoneEntity>(owner)[0].Value;
            var playback = world.GetOrCreateSystem<PlaybackSystem>();
            var cpuPose = world.GetOrCreateSystem<CpuPoseSystem>();
            var time = 0.0;
            void Tick()
            {
                time += Frame;
                world.SetTime(new TimeData(time, Frame));
                playback.Update(world.Unmanaged);
                cpuPose.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
            }

            void Request(uint key, int clip)
            {
                var states = manager.GetBuffer<ClipState>(owner);
                var intents = manager.GetBuffer<TransitionIntent>(owner);
                TransitionPlayback.Play(ref states, ref intents, key, TestRigs.Clip(rig, clip), 0.5f, PlayOptions.Default.WithWrap(Wrap.Clamp));
            }

            Request(1u, 0);
            for (var i = 0; i < 10; i++)
                Tick();
            var held = Read(manager.GetComponentData<LocalTransform>(child)).Position;
            Request(2u, 1);
            var first = float3.zero;
            var swing = 0f;
            var turned = 0f;
            for (var i = 0; i < 40; i++)
            {
                Tick();
                var drawnRoot = Read(manager.GetComponentData<LocalTransform>(root));
                var drawnChild = Read(manager.GetComponentData<LocalTransform>(child));
                var destination = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, TestRigs.View(manager.GetBuffer<ClipState>(owner)), 1);
                var offset = math.rotate(drawnRoot.Rotation, drawnChild.Position - destination.Position);
                if (i == 0)
                    first = offset;
                else if (math.length(offset) > 1e-3f)
                    swing = math.max(swing, math.acos(math.clamp(math.dot(math.normalize(offset), math.normalize(first)), -1f, 1f)));
                turned = math.max(turned, 2f * math.acos(math.min(1f, math.abs(drawnRoot.Rotation.value.w))));
            }
            Assert.AreEqual(3f, held.x, 1e-4f, "the child was held 3 m out before the switch");
            Assert.Greater(math.length(first), 2.5f, "the child started the blend far out");
            Assert.Greater(turned, 1.2f, "the parent turned during the blend");
            Assert.Less(swing, 1e-3f, "the child's offset kept its direction in rig space while it shrank");
            Assert.Less(math.distance(Read(manager.GetComponentData<LocalTransform>(child)).Position, new float3(0.1f, 0f, 0f)), 1e-5f, "the blend finished on the destination");
        }

        [TestCase(false, 2)]
        [TestCase(true, 2)]
        [TestCase(false, 257)]
        public void GpuTransitionsMatchTheCpuPathFrameByFrame(bool lever, int boneCount)
        {
            using var rig = lever ? TestRigs.Lever() : TestRigs.Build(boneCount: boneCount);
            using var world = new World("SA.Transition.Gpu");
            var manager = world.EntityManager;
            var (cpu, _) = CpuRig(manager, rig, true);
            var gpu = GpuRig(manager, rig);
            var playback = world.GetOrCreateSystem<PlaybackSystem>();
            var cpuPose = world.GetOrCreateSystem<CpuPoseSystem>();
            var gpuTransitions = world.GetOrCreateSystem<GpuTransitionSystem>();
            var time = 0.0;
            var frames = 0;
            var smoothed = 0;
            void Tick()
            {
                time += Frame;
                world.SetTime(new TimeData(time, Frame));
                playback.Update(world.Unmanaged);
                cpuPose.Update(world.Unmanaged);
                gpuTransitions.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
                frames++;
                if ((manager.GetComponentData<RecentFrames>(gpu).Offsets & RecentFrames.Added) != 0)
                    smoothed++;
                var bones = manager.GetBuffer<BoneEntity>(cpu, true);
                var drawn = GpuOutputs(manager, rig, gpu);
                for (var b = 0; b < bones.Length; b++)
                {
                    var expected = Read(manager.GetComponentData<LocalTransform>(bones[b].Value));
                    var actual = drawn[b];
                    Assert.Less(TestRigs.Distance(expected, actual), 1e-4f, $"frame {frames} bone {b}: cpu {Show(expected)} gpu {Show(actual)}");
                }
            }

            void Request(uint key, int clip, in PlayOptions options)
            {
                foreach (var owner in new[] { cpu, gpu })
                {
                    var states = manager.GetBuffer<ClipState>(owner);
                    var intents = manager.GetBuffer<TransitionIntent>(owner);
                    TransitionPlayback.Play(ref states, ref intents, key, TestRigs.Clip(rig, clip), 0.5f, options);
                }
            }

            void Scale(float value)
            {
                manager.SetComponentData(cpu, new TimeScale { Value = value });
                manager.SetComponentData(gpu, new TimeScale { Value = value });
            }

            Request(1u, 0, PlayOptions.Default);
            for (var i = 0; i < 10; i++)
                Tick();
            Request(2u, 1, PlayOptions.Default);
            for (var i = 0; i < 6; i++)
                Tick();
            Request(3u, 0, PlayOptions.Default);
            for (var i = 0; i < 4; i++)
                Tick();
            Request(4u, 1, PlayOptions.Default.WithLayer(1).WithMask(TestRigs.Mask(rig, 1)));
            for (var i = 0; i < 5; i++)
                Tick();
            Scale(0f);
            Tick();
            Request(5u, 1, PlayOptions.Default);
            for (var i = 0; i < 3; i++)
                Tick();
            Scale(0.5f);
            for (var i = 0; i < 80; i++)
                Tick();
            Assert.Greater(smoothed, 20, "the switches were smoothed");
            Assert.AreEqual(0, manager.GetComponentData<RecentFrames>(gpu).Offsets & RecentFrames.Added, "every blend finished");
        }

        [Test]
        public void AnimationSystemsRunOnlyWhenTheirQueriesMatch()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.QueryGate");
            var manager = world.EntityManager;
            var motion = world.GetOrCreateSystem<MotionSystem>();
            var playback = world.GetOrCreateSystem<PlaybackSystem>();
            var cpuPose = world.GetOrCreateSystem<CpuPoseSystem>();
            var gpuTransition = world.GetOrCreateSystem<GpuTransitionSystem>();

            bool Runs(SystemHandle system) => world.Unmanaged.ResolveSystemStateRef(system).ShouldRunSystem();

            Assert.IsFalse(Runs(motion));
            Assert.IsFalse(Runs(playback));
            Assert.IsFalse(Runs(cpuPose));
            Assert.IsFalse(Runs(gpuTransition));

            var gpu = GpuRig(manager, rig);
            Assert.IsTrue(Runs(playback));
            Assert.IsTrue(Runs(gpuTransition));
            Assert.IsFalse(Runs(cpuPose));
            Assert.IsFalse(Runs(motion));

            var (cpu, _) = CpuRig(manager, rig, false);
            manager.AddComponent<MotionDriver>(cpu);
            Assert.IsTrue(Runs(cpuPose));
            Assert.IsTrue(Runs(motion));

            manager.DestroyEntity(gpu);
            Assert.IsFalse(Runs(gpuTransition));
            Assert.IsTrue(Runs(playback));
            manager.DestroyEntity(cpu);
            Assert.IsFalse(Runs(playback));
            Assert.IsFalse(Runs(cpuPose));
            Assert.IsFalse(Runs(motion));
        }

        [Test]
        public void AGpuRequestMadeAfterTheSimulationGroupIsSmoothedTheFrameItIsDrawn()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.GpuOrder");
            DefaultWorldInitialization.AddSystemsToRootLevelSystemGroups(world, new[]
            {
                typeof(AnimationSystemGroup), typeof(PlaybackSystem), typeof(TransformSystemGroup),
                typeof(GpuTransitionSystem), typeof(SkinningSystem),
                typeof(StructuralChangePresentationSystemGroup), typeof(UpdatePresentationSystemGroup), typeof(EntitiesGraphicsSystem)
            });
            var simulation = world.GetExistingSystemManaged<SimulationSystemGroup>();
            var presentation = world.GetExistingSystemManaged<PresentationSystemGroup>();
            var manager = world.EntityManager;
            var gpu = GpuRig(manager, rig);
            var time = 0.0;
            void Simulate()
            {
                time += Frame;
                world.SetTime(new TimeData(time, Frame));
                simulation.Update();
                manager.CompleteAllTrackedJobs();
            }

            void Present()
            {
                presentation.Update();
                manager.CompleteAllTrackedJobs();
            }

            void Request(uint key, int clip)
            {
                var states = manager.GetBuffer<ClipState>(gpu);
                var intents = manager.GetBuffer<TransitionIntent>(gpu);
                TransitionPlayback.Play(ref states, ref intents, key, TestRigs.Clip(rig, clip), 0.5f, PlayOptions.Default);
            }

            Request(1u, 0);
            for (var i = 0; i < 9; i++)
            {
                Simulate();
                Present();
            }
            var earlier = GpuOutput(manager, rig, gpu, 1);
            Simulate();
            Present();
            var before = GpuOutput(manager, rig, gpu, 1);
            Simulate();
            Request(2u, 1);
            var raw = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, TestRigs.View(manager.GetBuffer<ClipState>(gpu)), 1);
            Present();
            var drawn = GpuOutput(manager, rig, gpu, 1);
            Assert.Greater(TestRigs.Distance(before, raw), 0.1f, "without inertialization the switch would pop");
            Assert.Less(TestRigs.Distance(before, drawn), TestRigs.Distance(earlier, before) + 0.01f, $"before {Show(before)} drawn {Show(drawn)} raw {Show(raw)}");
        }

        [Test]
        public void CpuSystemWritesBonePosesForRigsWithoutTransitions()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.Control");
            var manager = world.EntityManager;
            var (owner, child) = CpuRig(manager, rig, false);
            var states = manager.GetBuffer<ClipState>(owner);
            Playback.Play(ref states, TestRigs.Clip(rig, 0), PlayOptions.Default);
            world.SetTime(new TimeData(Frame, Frame));
            world.GetOrCreateSystem<PlaybackSystem>().Update(world.Unmanaged);
            world.GetOrCreateSystem<CpuPoseSystem>().Update(world.Unmanaged);
            manager.CompleteAllTrackedJobs();
            var written = Read(manager.GetComponentData<LocalTransform>(child));
            var expected = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, TestRigs.View(manager.GetBuffer<ClipState>(owner)), 1);
            Assert.Less(TestRigs.Distance(written, expected), 1e-4f, $"written {Show(written)} expected {Show(expected)}");
        }

        [Test]
        public void CpuSystemSwitchesClipsWithoutAPopAndLandsOnTheDestination()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.System");
            var manager = world.EntityManager;
            var (owner, child) = CpuRig(manager, rig, true);
            var playback = world.GetOrCreateSystem<PlaybackSystem>();
            var pose = world.GetOrCreateSystem<CpuPoseSystem>();
            var time = 0.0;
            void Tick()
            {
                time += Frame;
                world.SetTime(new TimeData(time, Frame));
                playback.Update(world.Unmanaged);
                pose.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
            }

            void Request(uint key, int clip)
            {
                var states = manager.GetBuffer<ClipState>(owner);
                var intents = manager.GetBuffer<TransitionIntent>(owner);
                TransitionPlayback.Play(ref states, ref intents, key, TestRigs.Clip(rig, clip), 0.5f, PlayOptions.Default);
            }

            Request(1u, 0);
            for (var i = 0; i < 9; i++)
                Tick();
            var earlier = Read(manager.GetComponentData<LocalTransform>(child));
            Tick();
            var before = Read(manager.GetComponentData<LocalTransform>(child));

            Request(2u, 1);
            Tick();
            var switched = Read(manager.GetComponentData<LocalTransform>(child));
            var raw = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, TestRigs.View(manager.GetBuffer<ClipState>(owner)), 1);
            Assert.Greater(TestRigs.Distance(before, raw), 0.1f, "without inertialization the switch would pop");
            Assert.Less(TestRigs.Distance(before, switched), TestRigs.Distance(earlier, before) + 0.01f, $"before {Show(before)} switched {Show(switched)} raw {Show(raw)}");

            for (var i = 0; i < 40; i++)
                Tick();
            var landed = Read(manager.GetComponentData<LocalTransform>(child));
            var expected = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, TestRigs.View(manager.GetBuffer<ClipState>(owner)), 1);
            Assert.Less(TestRigs.Distance(landed, expected), 1e-4f, $"landed {Show(landed)} expected {Show(expected)}");
            Assert.IsFalse(manager.GetBuffer<TransitionIntent>(owner)[0].Pending);
        }

        [Test]
        public void AnUpperLayerSwitchSmoothsOnlyTheBonesItsMaskCovers()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.Layers");
            var manager = world.EntityManager;
            var (owner, child) = CpuRig(manager, rig, true);
            var root = manager.GetBuffer<BoneEntity>(owner)[0].Value;
            var playback = world.GetOrCreateSystem<PlaybackSystem>();
            var pose = world.GetOrCreateSystem<CpuPoseSystem>();
            var time = 0.0;
            void Tick()
            {
                time += Frame;
                world.SetTime(new TimeData(time, Frame));
                playback.Update(world.Unmanaged);
                pose.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
            }

            void Request(uint key, int clip, in PlayOptions options)
            {
                var states = manager.GetBuffer<ClipState>(owner);
                var intents = manager.GetBuffer<TransitionIntent>(owner);
                TransitionPlayback.Play(ref states, ref intents, key, TestRigs.Clip(rig, clip), 0.5f, options);
            }

            Request(1u, 0, PlayOptions.Default);
            for (var i = 0; i < 9; i++)
                Tick();
            var earlier = Read(manager.GetComponentData<LocalTransform>(child));
            Tick();
            var before = Read(manager.GetComponentData<LocalTransform>(child));

            Request(2u, 1, PlayOptions.Default.WithLayer(1).WithMask(TestRigs.Mask(rig, 1)));
            Assert.AreEqual(2, manager.GetBuffer<TransitionIntent>(owner).Length, "each layer keeps its own request");
            Tick();
            var view = TestRigs.View(manager.GetBuffer<ClipState>(owner));
            var rawRoot = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, view, 0);
            var rawChild = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, view, 1);
            Assert.Less(TestRigs.Distance(Read(manager.GetComponentData<LocalTransform>(root)), rawRoot), 1e-5f, "the base layer did not change, so the root plays raw");
            Assert.Greater(TestRigs.Distance(before, rawChild), 0.1f, "without inertialization the upper layer would pop");
            var switched = Read(manager.GetComponentData<LocalTransform>(child));
            Assert.Less(TestRigs.Distance(before, switched), TestRigs.Distance(earlier, before) + 0.01f, $"before {Show(before)} switched {Show(switched)}");
        }

        [Test]
        public void CpuBlendFollowsTheCharacterTimeScale()
        {
            using var rig = TestRigs.Build();
            using var world = new World("SA.Transition.TimeScale");
            var manager = world.EntityManager;
            var (owner, child) = CpuRig(manager, rig, true);
            manager.SetComponentData(owner, new TimeScale { Value = 0.5f });
            var playback = world.GetOrCreateSystem<PlaybackSystem>();
            var pose = world.GetOrCreateSystem<CpuPoseSystem>();
            var time = 0.0;
            void Tick()
            {
                time += Frame;
                world.SetTime(new TimeData(time, Frame));
                playback.Update(world.Unmanaged);
                pose.Update(world.Unmanaged);
                manager.CompleteAllTrackedJobs();
            }

            void Request(uint key, int clip)
            {
                var states = manager.GetBuffer<ClipState>(owner);
                var intents = manager.GetBuffer<TransitionIntent>(owner);
                TransitionPlayback.Play(ref states, ref intents, key, TestRigs.Clip(rig, clip), 0.5f, PlayOptions.Default);
            }

            Request(1u, 0);
            for (var i = 0; i < 10; i++)
                Tick();
            Request(2u, 1);
            var ticks = (int)math.round(0.5f / Frame);
            for (var i = 0; i < ticks; i++)
                Tick();
            var bone = manager.GetBuffer<BoneTransition>(owner)[1];
            Assert.AreEqual(math.min(0.25f, Inertial.Length(bone.Offset)), bone.Elapsed, 1e-3f, "half speed advances the blend by half the frame time");
            var midway = Read(manager.GetComponentData<LocalTransform>(child));
            var raw = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, TestRigs.View(manager.GetBuffer<ClipState>(owner)), 1);
            Assert.Greater(TestRigs.Distance(midway, raw), 1e-3f, "the blend must still be running after half its real-time length");

            manager.SetComponentData(owner, new TimeScale { Value = 0f });
            var paused = manager.GetBuffer<BoneTransition>(owner)[1].Elapsed;
            Tick();
            Assert.AreEqual(paused, manager.GetBuffer<BoneTransition>(owner)[1].Elapsed, "a paused character holds its blend");

            manager.SetComponentData(owner, new TimeScale { Value = 0.5f });
            for (var i = 0; i < ticks + 2; i++)
                Tick();
            var landed = Read(manager.GetComponentData<LocalTransform>(child));
            var expected = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, TestRigs.View(manager.GetBuffer<ClipState>(owner)), 1);
            Assert.Less(TestRigs.Distance(landed, expected), 1e-4f, $"landed {Show(landed)} expected {Show(expected)}");
        }
    }
}
