using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using SA.Editor;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

namespace SA.Tests
{
    public class BakeAndGpuTests
    {
        readonly List<Object> created = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            foreach (var item in created)
                if (item != null)
                    Object.DestroyImmediate(item);
            created.Clear();
        }

        Transform Node(string name, Transform parent, Vector3 position, Quaternion rotation)
        {
            var go = new GameObject(name);
            if (parent == null)
                created.Add(go);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = position;
            go.transform.localRotation = rotation;
            return go.transform;
        }

        AnimationClip TestClip()
        {
            var clip = new AnimationClip { name = "Wave" };
            created.Add(clip);
            clip.SetCurve("Hips/Arm", typeof(Transform), "localEulerAnglesRaw.z", AnimationCurve.Linear(0f, 0f, 1f, 90f));
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 1f, 1f, 2f));
            return clip;
        }

        [TestCase(typeof(Animator))]
        [TestCase(typeof(MeshFilter))]
        [TestCase(typeof(Renderer))]
        [TestCase(typeof(SkinnedMeshRenderer))]
        public void UnityTypesTheBakersLookUpAreRegistered(System.Type type)
        {
            Assert.DoesNotThrow(() => TypeManager.GetTypeIndex(type));
        }

        [Test]
        public void SkeletonWithoutSkinsIncludesAllDescendantsAndOrdersParentsFirst()
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var hips = Node("Hips", root, Vector3.up, Quaternion.Euler(10, 20, 30));
            Node("Arm", hips, Vector3.right, Quaternion.Euler(0, 45, 0));
            Node("Prop", root, Vector3.forward, Quaternion.identity);
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { TestClip() }, new SkinAuthoring[0], errors);
            Assert.IsEmpty(errors);
            Assert.AreEqual(new[] { "Hips", "Arm", "Prop" }, skeleton.ConvertAll(t => t.name).ToArray());
        }

        [Test]
        public void BakedFramesEqualUnitySampleAnimationIncludingEulerCurves()
        {
            var root = Node("Root", null, new Vector3(5, 0, 0), Quaternion.Euler(0, 90, 0));
            var hips = Node("Hips", root, Vector3.up, Quaternion.Euler(10, 20, 30));
            var arm = Node("Arm", hips, Vector3.right, Quaternion.Euler(0, 45, 0));
            var clip = TestClip();
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new SkinAuthoring[0], errors);
            var rigId = RigBuilder.RigId(root, skeleton);
            var rig = RigBuilder.BuildRig(skeleton, rigId);
            var sampled = RigBuilder.BuildClip(root, skeleton, clip, 30f, rigId, RigBuilder.ClipKey(root, clip, 30f, rigId));
            try
            {
                ref var baked = ref sampled.Value;
                Assert.AreEqual(31, baked.FrameCount);
                Assert.AreEqual(2, rig.Value.Bones.Length);
                foreach (var frame in new[] { 0, 7, 30 })
                {
                    clip.SampleAnimation(root.gameObject, frame / 30f);
                    Assert.Less(TestRigs.Distance(baked.Samples[frame * 2 + 0], RigBuilder.Local(hips)), 1e-5f);
                    Assert.Less(TestRigs.Distance(baked.Samples[frame * 2 + 1], RigBuilder.Local(arm)), 1e-5f);
                }
                Assert.Less(TestRigs.Distance(baked.Reference[1], baked.Samples[1]), 1e-6f);
            }
            finally
            {
                sampled.Dispose();
                rig.Dispose();
            }
        }

        [Test]
        public void BakedRotationsFollowUnityThroughFastQuaternionSwings()
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var hips = Node("Hips", root, Vector3.up, Quaternion.identity);
            var chain = Node("Chain", hips, new Vector3(0.3f, 0f, 0f), Quaternion.identity);
            var clip = new AnimationClip { name = "Chain", frameRate = 25f };
            created.Add(clip);
            float[][] keys =
            {
                new[] { 0.2980f, 0.5812f, 0.4799f, -1.71f, 2.27f, -3.51f },
                new[] { -0.6517f, 0.1877f, -0.2657f, 5.26f, 4.83f, -8.64f },
                new[] { -0.6383f, 0.1461f, -0.2076f, 6.46f, 5.38f, -6.46f },
                new[] { 0.2813f, 0.7782f, 0.8100f, 2.97f, 6.61f, -0.72f },
            };
            string[] components = { "x", "y", "z", "w" };
            for (var c = 0; c < 4; c++)
            {
                var k = keys[c];
                clip.SetCurve("Hips/Chain", typeof(Transform), "m_LocalRotation." + components[c], new AnimationCurve(
                    new Keyframe(0f, k[0], k[3], k[3]), new Keyframe(0.04f, k[1], k[4], k[4]), new Keyframe(0.08f, k[2], k[5], k[5])));
            }
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new SkinAuthoring[0], errors);
            var rigId = RigBuilder.RigId(root, skeleton);
            var sampled = RigBuilder.BuildClip(root, skeleton, clip, 0f, rigId, RigBuilder.ClipKey(root, clip, 0f, rigId));
            try
            {
                ref var baked = ref sampled.Value;
                Assert.AreEqual(3, baked.FrameCount);
                var bone = skeleton.IndexOf(chain);
                var hermite = 0f;
                var linear = 0f;
                for (var frame = 0.05f; frame < 2f; frame += 0.05f)
                {
                    clip.SampleAnimation(root.gameObject, frame / 25f);
                    var unity = RigBuilder.Local(chain);
                    var first = (int)frame;
                    hermite = math.max(hermite, Gap(Sampling.At(ref baked, skeleton.Count, bone, frame), unity).y);
                    linear = math.max(linear, Gap(PoseAlgebra.Lerp(baked.Samples[first * skeleton.Count + bone], baked.Samples[(first + 1) * skeleton.Count + bone], frame - first), unity).y);
                }
                Assert.Greater(linear, 5f);
                Assert.Less(hermite, 0.05f);
            }
            finally
            {
                sampled.Dispose();
            }
        }

        [TestCase("Idle", "Idle")]
        [TestCase("Idle", "idle")]
        [TestCase("Caf\u00e9", "Cafe\u0301")]
        [TestCase("Caf\u00e9", "CAFE\u0301")]
        public void CanonicalExtractionRejectsCollisionBeforeWritingTheManifest(string firstName, string secondName)
        {
            var first = new AnimationClip { name = firstName };
            var second = new AnimationClip { name = secondName };
            created.Add(first);
            created.Add(second);
            var path = Path.GetFullPath(Path.Combine(Application.dataPath, "../Temp/sa/c08/_manifest.json"));
            var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
            UnityEngine.TestTools.LogAssert.Expect(LogType.Error, new Regex(Regex.Escape($"both write 'Collision/{secondName}.json'")));
            Assert.AreEqual(0, CanonicalBakeExtract.Extract(new List<CanonicalBakeExtract.SliceEntry>
            {
                new CanonicalBakeExtract.SliceEntry { RigPath = "Assets/TestCollision.fbx", RigName = "Collision", Clip = first },
                new CanonicalBakeExtract.SliceEntry { RigPath = "Assets/TestCollision.fbx", RigName = "Collision", Clip = second }
            }));
            Assert.AreEqual(before != null, File.Exists(path));
            if (before != null)
                CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }

        [Test]
        public void LongClipRejectionReportsTheAttemptAndTheExactSamplingBudget()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/com.sa.unity");
            Assert.IsNotNull(package);
            var source = File.ReadAllText(Path.Combine(package.resolvedPath, "Editor", "RigBuilder.cs"));
            var entryPoints = Regex.Matches(source, @"\bstatic\s+BlobAssetReference<Clip>\s+BuildClip\s*\(([^)]*)\)");
            Assert.AreEqual(1, entryPoints.Count, "Showcase must find one BuildClip entry point.");
            var parameters = entryPoints[0].Groups[1].Value.Split(',');
            Assert.GreaterOrEqual(parameters.Length, 6);
            for (var i = 6; i < parameters.Length; i++)
                StringAssert.Contains("=", parameters[i]);

            var root = Node("Budget rig", null, Vector3.zero, Quaternion.identity);
            var skeleton = new List<Transform>();
            for (var i = 0; i < 69; i++)
                skeleton.Add(Node("Bone" + i, root, Vector3.zero, Quaternion.identity));
            var clip = new AnimationClip { name = "Long clip", frameRate = 30f };
            created.Add(clip);
            clip.SetCurve("Bone0", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 85f, 1f));

            var rigId = RigBuilder.RigId(root, skeleton);
            var rejected = RigBuilder.BuildClipWithBudget(root, skeleton, clip, 120f, rigId, RigBuilder.ClipKey(root, clip, 120f, rigId), out var budget);
            var createdBlob = rejected.IsCreated;
            if (createdBlob)
                rejected.Dispose();
            Assert.IsFalse(createdBlob);
            Assert.IsFalse(budget.Fits);
            Assert.IsTrue(RigBuilder.FitsClipBudget(clip, 120f, 68));
            Assert.AreEqual(693668L, new RigBuilder.ClipBudget(clip, 120f, 68).Samples);
            StringAssert.Contains("270285696 bytes requested, 268435456 bytes allowed", budget.Rejection(clip));

            var unrepresentable = new RigBuilder.ClipBudget(clip, float.MaxValue, 69);
            Assert.IsFalse(unrepresentable.Fits);
            StringAssert.Contains("cannot represent the frame count", unrepresentable.Rejection(clip));
        }

        [Test]
        public void LongClipBudgetDiagnosticDistinguishesAnAdaptiveRetryFromTheFirstAttempt()
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var skeleton = new List<Transform>();
            for (var i = 0; i < 138; i++)
                skeleton.Add(Node("Bone" + i, root, Vector3.zero, Quaternion.identity));
            var clip = new AnimationClip { name = "Long clip with a short rise", frameRate = 30f };
            created.Add(clip);
            clip.SetCurve("Bone0", typeof(Transform), "m_LocalPosition.x", new AnimationCurve(
                new Keyframe(0f, 0f), new Keyframe(0.003f, 0f), new Keyframe(0.008f, 0.01f), new Keyframe(85f, 0.01f)));
            Assert.IsTrue(RigBuilder.FitsClipBudget(clip, 30f, skeleton.Count));

            var id = RigBuilder.RigId(root, skeleton);
            var adaptive = RigBuilder.BuildClipWithBudget(root, skeleton, clip, 0f, id, RigBuilder.ClipKey(root, clip, 0f, id), out var retry);
            var fixedRate = RigBuilder.BuildClipWithBudget(root, skeleton, clip, 60f, id, RigBuilder.ClipKey(root, clip, 60f, id), out var first);
            var adaptiveCreated = adaptive.IsCreated;
            var fixedCreated = fixedRate.IsCreated;
            if (adaptiveCreated)
                adaptive.Dispose();
            if (fixedCreated)
                fixedRate.Dispose();
            Assert.IsFalse(adaptiveCreated || fixedCreated);
            Assert.IsFalse(retry.Fits || first.Fits);
            Assert.AreEqual(60f, retry.Rate);
            Assert.AreEqual(first.Rate, retry.Rate);
            Assert.AreEqual(5101, retry.Frames);
            Assert.AreEqual(first.Samples, retry.Samples);
            StringAssert.Contains("270312192 bytes requested, 268435456 bytes allowed", retry.Rejection(clip));
            StringAssert.Contains("270312192 bytes requested, 268435456 bytes allowed", first.Rejection(clip));
            StringAssert.Contains("Adaptive sampling started at 30 Hz", retry.Rejection(clip));
            StringAssert.Contains("Set Sample Rate on Rig Authoring to 30 Hz to bake at that rate, or split the clip.", retry.Rejection(clip));
            StringAssert.DoesNotContain("Lower Sample Rate", retry.Rejection(clip));
            StringAssert.DoesNotContain("Adaptive sampling", first.Rejection(clip));
            StringAssert.Contains("Lower Sample Rate on Rig Authoring or split the clip.", first.Rejection(clip));
        }

        [Test]
        public void SampleRateTooltipDescribesTheAdaptiveProbes()
        {
            var rig = Node("Root", null, Vector3.zero, Quaternion.identity).gameObject.AddComponent<RigAuthoring>();
            using var serialized = new SerializedObject(rig);
            using var property = serialized.FindProperty(nameof(RigAuthoring.SampleRate));
            var tooltip = property.tooltip;
            StringAssert.Contains("0 starts at the clip's own rate and can double it up to 4x", tooltip);
            StringAssert.Contains("0.05 deg or 0.5 mm of local error at midpoints", tooltip);
            StringAssert.Contains("0.9 deg or 9 mm of rig-space error at quarter points and midpoints", tooltip);
            StringAssert.Contains("1 deg / 1 cm", tooltip);
        }

        [Test]
        public void AdaptiveBakeCanAcceptNativeRateWhenTheMaximumRateWouldExceedTheBudget()
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var skeleton = new List<Transform>();
            for (var i = 0; i < 120; i++)
                skeleton.Add(Node("Bone" + i, root, Vector3.zero, Quaternion.identity));
            var clip = new AnimationClip { name = "Long linear clip", frameRate = 30f };
            created.Add(clip);
            clip.SetCurve("Bone0", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 60f, 0.6f));
            Assert.IsTrue(RigBuilder.FitsClipBudget(clip, 0f, skeleton.Count));
            Assert.IsFalse(RigBuilder.FitsClipBudget(clip, 120f, skeleton.Count));

            var id = RigBuilder.RigId(root, skeleton);
            using var adaptive = RigBuilder.BuildClip(root, skeleton, clip, 0f, id, RigBuilder.ClipKey(root, clip, 0f, id));
            using var fixedRate = RigBuilder.BuildClip(root, skeleton, clip, 30f, id, RigBuilder.ClipKey(root, clip, 30f, id));
            Assert.IsTrue(adaptive.IsCreated);
            Assert.AreEqual(1801, adaptive.Value.FrameCount);
            ref var actual = ref adaptive.Value;
            ref var expected = ref fixedRate.Value;
            for (var i = 0; i < expected.Samples.Length; i++)
                Assert.AreEqual(expected.Samples[i].Position, actual.Samples[i].Position);
        }

        [Test]
        public void NativeRateBakesRaiseTheRateWhereEulerCurvesOutrunTheCubic()
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var hips = Node("Hips", root, Vector3.up, Quaternion.identity);
            var jaw = Node("Jaw", hips, new Vector3(0f, 0.2f, 0.1f), Quaternion.identity);
            var clip = new AnimationClip { name = "Snap", frameRate = 10f };
            created.Add(clip);
            clip.SetCurve("Hips/Jaw", typeof(Transform), "localEulerAnglesRaw.x", new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(0.1f, 95f), new Keyframe(0.2f, -10f), new Keyframe(0.3f, 80f)));
            clip.SetCurve("Hips/Jaw", typeof(Transform), "localEulerAnglesRaw.y", new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(0.1f, -85f), new Keyframe(0.2f, 60f), new Keyframe(0.3f, 0f)));
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new SkinAuthoring[0], errors);
            var rigId = RigBuilder.RigId(root, skeleton);
            var bone = skeleton.IndexOf(jaw);
            using var fixedRate = RigBuilder.BuildClip(root, skeleton, clip, 10f, rigId, RigBuilder.ClipKey(root, clip, 10f, rigId));
            using var adaptive = RigBuilder.BuildClip(root, skeleton, clip, 0f, rigId, RigBuilder.ClipKey(root, clip, 0f, rigId));
            Assert.AreEqual(4, fixedRate.Value.FrameCount);
            Assert.AreEqual(13, adaptive.Value.FrameCount);
            var fixedGap = 0f;
            var adaptiveGap = 0f;
            for (var time = 0.004f; time < 0.3f; time += 0.0071f)
            {
                clip.SampleAnimation(root.gameObject, time);
                var unity = RigBuilder.Local(jaw);
                fixedGap = math.max(fixedGap, Gap(Sampling.At(ref fixedRate.Value, skeleton.Count, bone, time / 0.3f * (fixedRate.Value.FrameCount - 1)), unity).y);
                adaptiveGap = math.max(adaptiveGap, Gap(Sampling.At(ref adaptive.Value, skeleton.Count, bone, time / 0.3f * (adaptive.Value.FrameCount - 1)), unity).y);
            }
            Assert.Greater(fixedGap, 10f);
            Assert.Less(adaptiveGap, fixedGap * 0.01f);
        }

        [TestCase(1.5f, 0.02f, 0.022f)]
        [TestCase(0.68f, 0.009f, 0.01f)]
        public void AdaptiveBakeKeepsAnOffAxisTipWithinToleranceAtQuarterPoints(float tipDistance, float minimumFixedError, float maximumFixedError)
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var hips = Node("Hips", root, Vector3.up, Quaternion.identity);
            var arm = Node("Arm", hips, Vector3.zero, Quaternion.identity);
            var tip = Node("Tip", arm, new Vector3(tipDistance, 0f, 0f), Quaternion.identity);
            var clip = new AnimationClip { name = "Quarter points", frameRate = 25f };
            created.Add(clip);
            clip.SetCurve("Hips/Arm", typeof(Transform), "localEulerAnglesRaw.z", new AnimationCurve(
                new Keyframe(0f, 0f), new Keyframe(0.20f, 0f), new Keyframe(0.21f, 0.8f),
                new Keyframe(0.22f, 0f), new Keyframe(0.23f, -0.8f), new Keyframe(0.24f, 0f), new Keyframe(1f, 0f)));
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new SkinAuthoring[0], errors);
            Assert.IsEmpty(errors);
            var armIndex = skeleton.IndexOf(arm);
            var tipIndex = skeleton.IndexOf(tip);
            var id = RigBuilder.RigId(root, skeleton);
            using var fixedRate = RigBuilder.BuildClip(root, skeleton, clip, 25f, id, RigBuilder.ClipKey(root, clip, 25f, id));
            using var adaptive = RigBuilder.BuildClip(root, skeleton, clip, 0f, id, RigBuilder.ClipKey(root, clip, 0f, id));
            Assert.IsTrue(fixedRate.IsCreated && adaptive.IsCreated);

            float2 Measure(ref Clip baked, float time)
            {
                clip.SampleAnimation(root.gameObject, time);
                var frame = time / baked.Duration * (baked.FrameCount - 1);
                var playedArm = Sampling.At(ref baked, skeleton.Count, armIndex, frame);
                var playedTip = Sampling.At(ref baked, skeleton.Count, tipIndex, frame);
                var tipInHips = playedArm.Position + math.rotate(playedArm.Rotation, playedArm.Scale * playedTip.Position);
                var positionError = Vector3.Distance(hips.TransformPoint(tipInHips), tip.position);
                return new float2(positionError, Gap(playedArm, RigBuilder.Local(arm)).y);
            }

            foreach (var time in new[] { 0.20f, 0.22f, 0.24f })
                Assert.Less(Measure(ref fixedRate.Value, time).x, 0.0001f);
            foreach (var time in new[] { 0.21f, 0.23f })
                Assert.That(Measure(ref fixedRate.Value, time).x, Is.GreaterThan(minimumFixedError).And.LessThan(maximumFixedError));
            Assert.Greater(adaptive.Value.FrameCount, fixedRate.Value.FrameCount);

            var maximum = float2.zero;
            for (var tick = 80; tick <= 96; tick++)
                maximum = math.max(maximum, Measure(ref adaptive.Value, tick / 400f));
            TestContext.WriteLine(System.FormattableString.Invariant($"Frames {adaptive.Value.FrameCount}, maximum {maximum.y:F5} deg / {maximum.x * 100f:F5} cm"));
            Assert.LessOrEqual(maximum.y, 1f);
            Assert.LessOrEqual(maximum.x, 0.01f);
        }

        [Test]
        public void BakedClipsFollowUnityCurvesBetweenSamples()
        {
            var root = Node("Root", null, new Vector3(5, 0, 0), Quaternion.Euler(0, 90, 0));
            var hips = Node("Hips", root, Vector3.up, Quaternion.Euler(10, 20, 30));
            Node("Arm", hips, Vector3.right, Quaternion.Euler(0, 45, 0));
            var clip = new AnimationClip { name = "Swing", frameRate = 24f };
            created.Add(clip);
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.x", new AnimationCurve(new Keyframe(0f, 0f, 0f, 6f), new Keyframe(0.5f, 1f, 0f, 0f), new Keyframe(1f, -0.5f, -3f, 0f)));
            clip.SetCurve("Hips/Arm", typeof(Transform), "localEulerAnglesRaw.z", new AnimationCurve(new Keyframe(0f, 0f, 0f, 400f), new Keyframe(1f, 120f, 0f, 0f)));
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.z", new AnimationCurve(new Keyframe(0f, 0f, 0f, 3f), new Keyframe(1f / 24f, 0f, -3f, 0f), new Keyframe(1f, 0f)));
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new SkinAuthoring[0], errors);
            var rigId = RigBuilder.RigId(root, skeleton);
            var sampled = RigBuilder.BuildClip(root, skeleton, clip, 0f, rigId, RigBuilder.ClipKey(root, clip, 0f, rigId));
            try
            {
                ref var baked = ref sampled.Value;
                Assert.AreEqual(25, baked.FrameCount);
                var hipsIndex = skeleton.IndexOf(hips);
                Assert.AreEqual(baked.Samples[hipsIndex].Position.z, baked.Samples[skeleton.Count + hipsIndex].Position.z, 1e-5f);
                Assert.Greater(Sampling.At(ref baked, skeleton.Count, hipsIndex, 0.5f).Position.z, 0.025f);
                Assert.AreEqual(baked.Samples.Length, baked.Tangents.Length);
                var hermite = float2.zero;
                var linear = float2.zero;
                for (var frame = 0.1f; frame < 24f; frame += 0.37f)
                {
                    clip.SampleAnimation(root.gameObject, frame / 24f);
                    var first = (int)frame;
                    for (var b = 0; b < skeleton.Count; b++)
                    {
                        var unity = RigBuilder.Local(skeleton[b]);
                        hermite = math.max(hermite, Gap(Sampling.At(ref baked, skeleton.Count, b, frame), unity));
                        linear = math.max(linear, Gap(PoseAlgebra.Lerp(baked.Samples[first * skeleton.Count + b], baked.Samples[(first + 1) * skeleton.Count + b], frame - first), unity));
                    }
                }
                Assert.Less(hermite.x, 2e-4f);
                Assert.Less(hermite.y, 0.01f);
                Assert.Greater(linear.x, 10f * hermite.x);
                Assert.Greater(linear.y, 10f * hermite.y);
            }
            finally
            {
                sampled.Dispose();
            }
        }

        [Test]
        public void AStepKeyStaysAOneFrameBlendWithoutOvershoot()
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var hips = Node("Hips", root, Vector3.up, Quaternion.identity);
            Node("Arm", hips, Vector3.right, Quaternion.identity);
            var clip = new AnimationClip { name = "Cut", frameRate = 30f };
            created.Add(clip);
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.x", new AnimationCurve(new Keyframe(0f, 0f, 0f, float.PositiveInfinity), new Keyframe(0.5f, 1f, float.PositiveInfinity, 0f), new Keyframe(1f, 1f)));
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new SkinAuthoring[0], errors);
            var rigId = RigBuilder.RigId(root, skeleton);
            var sampled = RigBuilder.BuildClip(root, skeleton, clip, 0f, rigId, RigBuilder.ClipKey(root, clip, 0f, rigId));
            try
            {
                ref var baked = ref sampled.Value;
                var bone = skeleton.IndexOf(hips);
                var count = skeleton.Count;
                Assert.AreEqual(0f, baked.Samples[14 * count + bone].Position.x, 1e-5f);
                Assert.AreEqual(1f, baked.Samples[15 * count + bone].Position.x, 1e-5f);
                var previous = 0f;
                for (var x = 0.05f; x < 1f; x += 0.1f)
                {
                    var value = Sampling.At(ref baked, count, bone, 14f + x).Position.x;
                    Assert.GreaterOrEqual(value, previous - 1e-5f);
                    Assert.LessOrEqual(value, 1f + 1e-5f);
                    previous = value;
                    Assert.AreEqual(1f, Sampling.At(ref baked, count, bone, 15f + x).Position.x, 1e-4f);
                    Assert.AreEqual(0f, Sampling.At(ref baked, count, bone, 13f + x).Position.x, 1e-4f);
                }
            }
            finally
            {
                sampled.Dispose();
            }
        }

        [Test]
        public void TangentAndMotionLayoutsMatchTheComputeShader()
        {
            Assert.AreEqual(40, UnsafeUtility.SizeOf<BoneTangent>());
            Assert.AreEqual(32, UnsafeUtility.SizeOf<GpuMotion>());
        }

        static float2 Gap(in BonePose a, in BonePose b)
        {
            var relative = math.mul(math.conjugate(a.Rotation), b.Rotation).value;
            return new float2(math.distance(a.Position, b.Position), math.degrees(2f * math.atan2(math.length(relative.xyz), math.abs(relative.w))));
        }

        [Test]
        public void ARootObjectBouncedByTheClipLiftsTheBakedTopBones()
        {
            var root = Node("Root", null, new Vector3(5, 0, 0), Quaternion.Euler(0, 90, 0));
            var hips = Node("Hips", root, Vector3.up, Quaternion.identity);
            Node("Arm", hips, Vector3.right, Quaternion.identity);
            var clip = new AnimationClip { name = "Bounce" };
            created.Add(clip);
            clip.SetCurve("", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 0f, 1f, 0.5f));
            clip.SetCurve("Hips/Arm", typeof(Transform), "localEulerAnglesRaw.z", AnimationCurve.Linear(0f, 0f, 1f, 10f));
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new SkinAuthoring[0], errors);
            var rigId = RigBuilder.RigId(root, skeleton);
            var sampled = RigBuilder.BuildClip(root, skeleton, clip, 30f, rigId, RigBuilder.ClipKey(root, clip, 30f, rigId));
            try
            {
                ref var baked = ref sampled.Value;
                Assert.AreEqual(1f, baked.Samples[0].Position.y, 1e-5f);
                Assert.AreEqual(1.25f, baked.Samples[15 * 2].Position.y, 1e-4f);
                Assert.AreEqual(1.5f, baked.Samples[30 * 2].Position.y, 1e-5f);
                Assert.AreEqual(1f, baked.Samples[30 * 2 + 1].Position.x, 1e-5f);
            }
            finally
            {
                sampled.Dispose();
            }
        }

        [Test]
        public void InfluencesPackToFourWeightsThatSumExactly()
        {
            var packed = RigBuilder.Pack(new[]
            {
                new BoneWeight1 { boneIndex = 7, weight = 0.5f },
                new BoneWeight1 { boneIndex = 3, weight = 0.3f },
                new BoneWeight1 { boneIndex = 1, weight = 0.15f },
                new BoneWeight1 { boneIndex = 9, weight = 0.04f },
                new BoneWeight1 { boneIndex = 2, weight = 0.01f }
            });
            Assert.AreEqual(7u, packed.x & 0xFFFF);
            Assert.AreEqual(9u, packed.y >> 16);
            Assert.AreEqual(65535u, (packed.z & 0xFFFF) + (packed.z >> 16) + (packed.w & 0xFFFF) + (packed.w >> 16));
        }

        [Test]
        public void MaskWeightInheritsFromNearestListedAncestor()
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var hips = Node("Hips", root, Vector3.up, Quaternion.identity);
            var arm = Node("Arm", hips, Vector3.right, Quaternion.identity);
            var active = new Dictionary<string, bool> { { "Hips", false } };
            Assert.AreEqual(0f, RigBuilder.MaskWeight(root, arm, active));
            active["Hips/Arm"] = true;
            Assert.AreEqual(1f, RigBuilder.MaskWeight(root, arm, active));
            Assert.AreEqual(1f, RigBuilder.MaskWeight(root, hips, new Dictionary<string, bool>()));
        }

        [TestCase(false)]
        [TestCase(true)]
        [TestCase(true, true)]
        [TestCase(true, false, true)]
        public void GpuMatchesCpuEvaluationAndSkinning(bool tangents, bool offsets = false, bool mirror = false)
        {
            TestRigs.RequireGpu();
            var rig = TestRigs.Build(5, 0.8f, tangents, mirror);
            rig.Clips[1].Mirror = mirror;
            if (mirror)
            {
                ref var clip = ref rig.Clips[1].Value.Value;
                for (var i = 0; i < clip.Samples.Length; i += 2)
                    clip.Samples[i].Scale = new float3(1f, 2f, 1f);
                clip.Reference[0].Scale = new float3(1f, 2f, 1f);
                foreach (var asset in rig.Clips)
                {
                    ref var animated = ref asset.Value.Value;
                    for (var i = 1; i < animated.Tangents.Length; i += 2)
                    {
                        animated.Tangents[i].ScaleIn = default;
                        animated.Tangents[i].ScaleOut = default;
                    }
                }
            }
            var skinBuilder = new BlobBuilder(Allocator.Temp);
            ref var skinRoot = ref skinBuilder.ConstructRoot<SkinBlob>();
            skinRoot.Id = new Hash128(9, 9, 9, 9);
            skinRoot.MeshFromRig = PoseAlgebra.Affine(new BonePose { Position = new float3(0.2f, 0f, 0f), Rotation = quaternion.RotateZ(0.3f), Scale = 1f });
            var skinBones = skinBuilder.Allocate(ref skinRoot.Bones, 2);
            skinBones[0] = 1;
            skinBones[1] = 0;
            var bindposes = skinBuilder.Allocate(ref skinRoot.Bindposes, 2);
            bindposes[0] = PoseAlgebra.Affine(TestRigs.Pose(-1f, quaternion.RotateX(0.5f)));
            bindposes[1] = PoseAlgebra.Affine(GpuFrame.Identity);
            skinBuilder.Allocate(ref skinRoot.Influences, 1);
            var skin = skinBuilder.CreateBlobAssetReference<SkinBlob>(Allocator.Persistent);
            skinBuilder.Dispose();
            var world = new World("SA.Parity");
            var pipeline = new GpuPipeline();
            try
            {
                var states = world.EntityManager.AddBuffer<ClipState>(world.EntityManager.CreateEntity());
                Playback.Blend(ref states, new[] { TestRigs.Clip(rig, 0), TestRigs.Clip(rig, 1) }, new[] { 0.35f, 0.65f }, 0f, PlayOptions.Default);
                Playback.CrossFade(ref states, TestRigs.Clip(rig, 1), 1f, PlayOptions.Default.WithLayer(1).WithMask(TestRigs.Mask(rig, 1)).WithWrap(Wrap.PingPong));
                Playback.Play(ref states, TestRigs.Clip(rig, 0), PlayOptions.Default.WithLayer(2).WithMode(ClipMode.Additive).WithWrap(Wrap.Clamp).WithMirror(mirror));
                Playback.Step(ref states, rig.Clips, 0.43f);
                rig.Register(pipeline.Registry);
                pipeline.Registry.Add(skin);
                var record = pipeline.Registry.Rigs[rig.Value.Id];
                var motions = new NativeList<GpuMotion>(Allocator.Temp);
                System.Span<int> order = stackalloc int[states.Length];
                LayerOrder.Of(TestRigs.View(states), order);
                foreach (var i in order)
                    if (Evaluation.Contributes(ref rig.Value, rig.Clips, rig.Masks, states[i]))
                        motions.Add(GpuFrame.Motion(ref rig.Clips[states[i].Clip.Index].Value.Value, states[i], pipeline.Registry.ClipSamples[rig.Clips[states[i].Clip.Index].Value.Value.Id], pipeline.Registry.MaskBases[rig.Masks[states[i].Mask.Index].Value.Value.Id], Evaluation.Mirrored(rig.Clips, states[i])));
                var instances = new NativeArray<GpuInstance>(1, Allocator.Temp);
                instances[0] = new GpuInstance { BoneBase = (uint)record.BoneBase, BoneCount = 2, PoseBase = 0, MotionBase = 0, MotionCount = (uint)motions.Length, OffsetBase = 1, OffsetCount = offsets ? 2u : 0u };
                var added = new NativeArray<BonePose>(3, Allocator.Temp);
                added[0] = new BonePose { Position = 9f, Rotation = quaternion.RotateX(2f), Scale = 3f };
                added[1] = new BonePose { Position = new float3(0.1f, -0.2f, 0.05f), Rotation = quaternion.EulerXYZ(0.2f, -0.4f, 0.3f), Scale = new float3(1.1f, 0.9f, 1f) };
                added[2] = new BonePose { Position = new float3(-0.3f, 0.1f, 0.2f), Rotation = quaternion.EulerXYZ(-0.5f, 0.1f, 0.6f), Scale = 1.2f };
                var jobs = new NativeArray<GpuSkinJob>(1, Allocator.Temp);
                jobs[0] = new GpuSkinJob { Skin = 0, PoseBase = 0, OutputBase = 1 };
                pipeline.Execute(instances, motions.AsArray(), new NativeArray<float4x4>(0, Allocator.Temp), 2, jobs, 3, added);
                var poses = new float4x4[2];
                var matrices = new float4x4[3];
                pipeline.Poses.Buffer.GetData(poses, 0, 0, 2);
                pipeline.SkinMatrices.Buffer.GetData(matrices, 0, 0, 3);

                var view = states.AsNativeArray().AsReadOnlySpan();
                var local0 = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, view, 0);
                var local1 = Evaluation.Bone(ref rig.Value, rig.Clips, rig.Masks, view, 1);
                if (mirror)
                {
                    var plain = view.ToArray();
                    for (var i = 0; i < plain.Length; i++)
                        plain[i].Mirror = false;
                    var plainClips = (ClipAsset[])rig.Clips.Clone();
                    plainClips[1].Mirror = false;
                    Assert.Greater(TestRigs.Distance(Evaluation.Bone(ref rig.Value, plainClips, rig.Masks, plain, 0), local0), 1e-2f, "mirroring changed the pose");
                }
                if (offsets)
                {
                    local0 = PoseAlgebra.Offset(local0, new BonePose { Position = float3.zero, Rotation = added[1].Rotation, Scale = added[1].Scale });
                    local1 = PoseAlgebra.Offset(local1, new BonePose { Position = float3.zero, Rotation = added[2].Rotation, Scale = added[2].Scale });
                }
                var model0 = PoseAlgebra.Affine(local0);
                if (offsets)
                    model0.c3 += added[1].Position;
                var model1 = PoseAlgebra.Mul(model0, PoseAlgebra.Affine(local1));
                if (offsets)
                    model1.c3 += added[2].Position;
                AssertNear(model0, poses[0]);
                AssertNear(model1, poses[1]);
                AssertNear(PoseAlgebra.Mul(PoseAlgebra.Mul(skin.Value.MeshFromRig, model1), skin.Value.Bindposes[0]), matrices[1]);
                AssertNear(PoseAlgebra.Mul(skin.Value.MeshFromRig, model0), matrices[2]);
                if (mirror && !offsets)
                    AssertMirroredCpuMatrices(world, rig, view.ToArray(), poses);
            }
            finally
            {
                pipeline.Dispose();
                world.Dispose();
                rig.Dispose();
                skin.Dispose();
            }
        }

        static void AssertMirroredCpuMatrices(World world, TestRig rig, ClipState[] states, float4x4[] gpu)
        {
            var manager = world.EntityManager;
            var entity = manager.CreateEntity(typeof(Rig), typeof(CpuEngine));
            var root = manager.CreateEntity(typeof(LocalTransform), typeof(PoseDriven));
            var child = manager.CreateEntity(typeof(LocalTransform), typeof(PoseDriven));
            manager.SetComponentData(entity, new Rig { Value = rig.Skeleton });
            rig.Attach(manager, entity);
            var playback = manager.AddBuffer<ClipState>(entity);
            foreach (var state in states)
                playback.Add(state);
            var bones = manager.AddBuffer<BoneEntity>(entity);
            bones.Add(new BoneEntity { Value = root });
            bones.Add(new BoneEntity { Value = child });
            var channels = new bool[2];
            foreach (var asset in rig.Clips)
                RigBaker.RecordScaleChannels(ref asset.Value.Value, channels);
            Assert.IsTrue(channels[0]);
            Assert.IsFalse(channels[1]);
            var baked = manager.AddBuffer<BakedBone>(entity);
            baked.Add(new BakedBone { Value = root, NeedsPostTransform = RigBaker.NeedsPostTransform(ref rig.Value, channels, 0) });
            baked.Add(new BakedBone { Value = child, NeedsPostTransform = RigBaker.NeedsPostTransform(ref rig.Value, channels, 1) });
            world.GetOrCreateSystemManaged<SkinBindingBakingSystem>().Update();
            Assert.IsTrue(manager.HasComponent<PostTransformMatrix>(child));

            world.GetOrCreateSystem<CpuPoseSystem>().Update(world.Unmanaged);
            manager.CompleteAllTrackedJobs();
            var parent = math.mul(manager.GetComponentData<LocalTransform>(root).ToMatrix(), manager.GetComponentData<PostTransformMatrix>(root).Value);
            var local = math.mul(manager.GetComponentData<LocalTransform>(child).ToMatrix(), manager.GetComponentData<PostTransformMatrix>(child).Value);
            AssertNear(PoseAlgebra.Affine(parent), gpu[0]);
            AssertNear(PoseAlgebra.Affine(math.mul(parent, local)), gpu[1]);
        }

        static void AssertNear(float3x4 expected, float4x4 actual)
        {
            var packed = GpuFrame.Pack(expected);
            var error = math.cmax(math.abs(packed.c0 - actual.c0)) + math.cmax(math.abs(packed.c1 - actual.c1)) + math.cmax(math.abs(packed.c2 - actual.c2)) + math.cmax(math.abs(packed.c3 - actual.c3));
            Assert.Less(error, 1e-4f, $"expected {expected} got {actual}");
        }

        [Test]
        public void DiscoversExtraAnimatedSiblingBoneAndResolvesNativeClipSampleRate()
        {
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var hips = Node("Hips", root, Vector3.up, Quaternion.identity);
            var weapon = Node("Weapon", root, Vector3.right, Quaternion.identity);
            var mesh = new Mesh();
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.triangles = new[] { 0, 1, 2 };
            mesh.bindposes = new[] { Matrix4x4.identity };
            using (var counts = new NativeArray<byte>(new byte[] { 1, 1, 1 }, Allocator.Temp))
            using (var weights = new NativeArray<BoneWeight1>(new[] { new BoneWeight1 { boneIndex = 0, weight = 1f }, new BoneWeight1 { boneIndex = 0, weight = 1f }, new BoneWeight1 { boneIndex = 0, weight = 1f } }, Allocator.Temp))
                mesh.SetBoneWeights(counts, weights);
            created.Add(mesh);
            var mf = hips.gameObject.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var skin = hips.gameObject.AddComponent<SkinAuthoring>();
            skin.Bones = new[] { hips };
            var clip = new AnimationClip { frameRate = 60f };
            clip.SetCurve("Weapon", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 0f, 1f, 2f));
            created.Add(clip);
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new[] { skin }, errors);
            Assert.IsEmpty(errors);
            CollectionAssert.Contains(skeleton, weapon);
            Assert.AreEqual(60f, RigBuilder.ResolveSampleRate(clip, 0f));
            Assert.AreEqual(61, RigBuilder.FrameCount(clip, 0f));
            var rigId = RigBuilder.RigId(root, skeleton);
            var clipId = RigBuilder.ClipKey(root, clip, 0f, rigId, false, null);
            var baked = RigBuilder.BuildClip(root, skeleton, clip, 0f, rigId, clipId);
            try
            {
                Assert.AreEqual(61, baked.Value.FrameCount);
                var weaponIdx = skeleton.IndexOf(weapon);
                Assert.AreEqual(2f, baked.Value.Samples[60 * skeleton.Count + weaponIdx].Position.y, 1e-4f);
            }
            finally
            {
                baked.Dispose();
            }
        }

        [Test]
        public void RigidMeshRendererUnderBoneValidatesAndSkinsWithGpuPipeline()
        {
            TestRigs.RequireGpu();
            var root = Node("Root", null, Vector3.zero, Quaternion.identity);
            var hand = Node("Hand", root, new Vector3(1f, 2f, 0f), Quaternion.identity);
            var sword = Node("Sword", hand, new Vector3(0f, 0.5f, 0f), Quaternion.identity);
            var mesh = new Mesh();
            mesh.vertices = new[] { new Vector3(0f, 0f, 0f), new Vector3(0f, 1f, 0f), new Vector3(1f, 0f, 0f) };
            mesh.normals = new[] { Vector3.forward, Vector3.forward, Vector3.forward };
            mesh.triangles = new[] { 0, 1, 2 };
            created.Add(mesh);
            var mf = sword.gameObject.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var skin = sword.gameObject.AddComponent<SkinAuthoring>();
            skin.Bones = new[] { sword };
            var errors = new List<string>();
            var skeleton = RigBuilder.Skeleton(root, System.Array.Empty<AnimationClip>(), new[] { skin }, errors);
            RigBuilder.ValidateSkin(skin, mesh, new HashSet<Transform>(skeleton), errors);
            Assert.IsEmpty(errors);
            var skinBlob = RigBuilder.BuildSkin(root, skeleton, skin, mesh, new Hash128(11, 12, 13, 14));
            try
            {
                Assert.AreEqual(1, skinBlob.Value.Bones.Length);
                Assert.AreEqual(3, skinBlob.Value.Influences.Length);
                var meshFromRig = RigBuilder.MeshFromRig(root, sword);
                var expectedWorld = (float4x4)sword.localToWorldMatrix;
                var pose = new BonePose { Position = (float3)hand.localPosition + math.rotate((quaternion)hand.localRotation, (float3)sword.localPosition), Rotation = math.mul((quaternion)hand.localRotation, (quaternion)sword.localRotation), Scale = new float3(1f, 1f, 1f) };
                var worldFromBone = PoseAlgebra.Affine(pose);
                var combined = PoseAlgebra.Mul(meshFromRig, PoseAlgebra.Mul(worldFromBone, skinBlob.Value.Bindposes[0]));
                AssertNear(PoseAlgebra.Affine(float4x4.identity), new float4x4(new float4(combined.c0, 0f), new float4(combined.c1, 0f), new float4(combined.c2, 0f), new float4(combined.c3, 1f)));
                Assert.AreEqual(expectedWorld.c3.xyz.y, worldFromBone.c3.y, 1e-4f);
            }
            finally
            {
                skinBlob.Dispose();
            }
        }

        [Test]
        public void FrameCountAvoidsFloatCeilingOvershootOnExactThirtyFpsDurations()
        {
            var clip28 = new AnimationClip { frameRate = 30f };
            clip28.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 28f / 30f, 1f));
            var clip25 = new AnimationClip { frameRate = 30f };
            clip25.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 25f / 30f, 1f));
            var clip35 = new AnimationClip { frameRate = 30f };
            clip35.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 35f / 30f, 1f));
            var clip38 = new AnimationClip { frameRate = 30f };
            clip38.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 38f / 30f, 1f));
            var clip1s = new AnimationClip { frameRate = 30f };
            clip1s.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            var clip60 = new AnimationClip { frameRate = 60f };
            clip60.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            created.Add(clip28);
            created.Add(clip25);
            created.Add(clip35);
            created.Add(clip38);
            created.Add(clip1s);
            created.Add(clip60);
            Assert.AreEqual(29, RigBuilder.FrameCount(clip28, 0f));
            Assert.AreEqual(26, RigBuilder.FrameCount(clip25, 0f));
            Assert.AreEqual(36, RigBuilder.FrameCount(clip35, 0f));
            Assert.AreEqual(39, RigBuilder.FrameCount(clip38, 0f));
            Assert.AreEqual(31, RigBuilder.FrameCount(clip1s, 0f));
            Assert.AreEqual(61, RigBuilder.FrameCount(clip60, 0f));
        }

        [Test]
        public void FrameCountAbsorbsFbxQuantizationOvershootWithoutUndersamplingFractionalDurations()
        {
            var created = new List<UnityEngine.Object>();
            try
            {
                AnimationClip MakeClip(float length, float fps)
                {
                    var clip = new AnimationClip { frameRate = fps };
                    clip.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, length, 1f));
                    created.Add(clip);
                    return clip;
                }

                Assert.AreEqual(51, RigBuilder.FrameCount(MakeClip(54614f / 65536f, 60f), 0f));
                Assert.AreEqual(57, RigBuilder.FrameCount(MakeClip(61168f / 65536f, 60f), 0f));
                Assert.AreEqual(131, RigBuilder.FrameCount(MakeClip(141996f / 65536f, 60f), 0f));
                Assert.AreEqual(221, RigBuilder.FrameCount(MakeClip(240300f / 65536f, 60f), 0f));
                Assert.AreEqual(3, RigBuilder.FrameCount(MakeClip(1.4f / 30f, 30f), 0f));
                Assert.AreEqual(32, RigBuilder.FrameCount(MakeClip(30.3f / 30f, 30f), 0f));
                Assert.AreEqual(600001, RigBuilder.FrameCount(MakeClip(10000f, 60f), 0f));
            }
            finally
            {
                for (var i = 0; i < created.Count; i++)
                    UnityEngine.Object.DestroyImmediate(created[i]);
            }
        }

        [Test]
        public void BuildClipRootTransformAnimationIsInvariantToWorldRootOffset()
        {
            var root = new GameObject("Root").transform;
            root.SetPositionAndRotation(new Vector3(100f, 0f, 0f), Quaternion.Euler(0f, 90f, 0f));
            var child = new GameObject("Child").transform;
            child.SetParent(root, false);
            var meshObj = new GameObject("Mesh");
            meshObj.transform.SetParent(child, false);
            var mesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }, triangles = new[] { 0, 1, 2 }, bindposes = new[] { Matrix4x4.identity }, boneWeights = new[] { new BoneWeight { boneIndex0 = 0, weight0 = 1f }, new BoneWeight { boneIndex0 = 0, weight0 = 1f }, new BoneWeight { boneIndex0 = 0, weight0 = 1f } } };
            var mf = meshObj.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var skin = meshObj.AddComponent<SkinAuthoring>();
            skin.Bones = new[] { child };
            var clip = new AnimationClip { frameRate = 30f };
            clip.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Constant(0f, 1f, 1.8f));
            created.Add(root.gameObject);
            created.Add(mesh);
            created.Add(clip);
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new[] { skin }, new List<string>(), new[] { child });
            var rigId = RigBuilder.RigId(root, skeleton);
            var clipId = RigBuilder.ClipKey(root, clip, 0f, rigId, false, null);
            var baked = RigBuilder.BuildClip(root, skeleton, clip, 0f, rigId, clipId, false, null, null);
            try
            {
                Assert.AreEqual(1.8f, baked.Value.Samples[0].Position.x, 1e-3f);
                Assert.AreEqual(0f, baked.Value.Samples[0].Position.y, 1e-3f);
                Assert.AreEqual(0f, baked.Value.Samples[0].Position.z, 1e-3f);
            }
            finally
            {
                baked.Dispose();
            }
        }

        [Test]
        public void BuildClipScalingTheRootGrowsTheTopBones()
        {
            var root = new GameObject("Root").transform;
            var weapon = new GameObject("Weapon").transform;
            weapon.SetParent(root, false);
            weapon.localPosition = new Vector3(0f, 1f, 0.5f);
            var meshObj = new GameObject("Mesh");
            meshObj.transform.SetParent(root, false);
            var mesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }, triangles = new[] { 0, 1, 2 }, bindposes = new[] { Matrix4x4.identity }, boneWeights = new[] { new BoneWeight { boneIndex0 = 0, weight0 = 1f }, new BoneWeight { boneIndex0 = 0, weight0 = 1f }, new BoneWeight { boneIndex0 = 0, weight0 = 1f } } };
            meshObj.AddComponent<MeshFilter>().sharedMesh = mesh;
            var skin = meshObj.AddComponent<SkinAuthoring>();
            skin.Bones = new[] { weapon };
            var clip = new AnimationClip { frameRate = 30f };
            foreach (var axis in new[] { "x", "y", "z" })
                clip.SetCurve("", typeof(Transform), "m_LocalScale." + axis, AnimationCurve.Linear(0f, 0.25f, 1f, 1f));
            created.Add(root.gameObject);
            created.Add(mesh);
            created.Add(clip);
            var skeleton = RigBuilder.Skeleton(root, new[] { clip }, new[] { skin }, new List<string>(), null);
            var rigId = RigBuilder.RigId(root, skeleton);
            var baked = RigBuilder.BuildClip(root, skeleton, clip, 0f, rigId, RigBuilder.ClipKey(root, clip, 0f, rigId), false, null, null);
            try
            {
                ref var value = ref baked.Value;
                var w = skeleton.IndexOf(weapon);
                var count = skeleton.Count;
                var first = value.Samples[w];
                var last = value.Samples[(value.FrameCount - 1) * count + w];
                Assert.AreEqual(0.25f, first.Scale.x, 1e-3f);
                Assert.AreEqual(0.25f, first.Position.y, 1e-3f);
                Assert.AreEqual(0.125f, first.Position.z, 1e-3f);
                Assert.AreEqual(1f, last.Scale.y, 1e-3f);
                Assert.AreEqual(1f, last.Position.y, 1e-3f);
                Assert.AreEqual(0.5f, last.Position.z, 1e-3f);
            }
            finally
            {
                baked.Dispose();
            }
        }

        [Test]
        public void MotionEnvelopeAndExpandedBoundsCoverRootMotionAndRotatedSkinSpace()
        {
            var root = new GameObject("Root").transform;
            var hips = new GameObject("Hips").transform;
            hips.SetParent(root, false);
            hips.localPosition = new Vector3(0f, 1f, 0f);
            created.Add(root.gameObject);
            var clip = new AnimationClip { frameRate = 30f };
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, -10f));
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 1f, 1f, 9f));
            created.Add(clip);
            var skeleton = new List<Transform> { hips };
            var rigId = RigBuilder.RigId(root, skeleton);
            var clipId = RigBuilder.ClipKey(root, clip, 0f, rigId, false, null);
            using var rig = RigBuilder.BuildRig(skeleton, rigId);
            using var bakedClip = RigBuilder.BuildClip(root, skeleton, clip, 0f, rigId, clipId, false, null, null);
            RigBuilder.MotionEnvelope(ref rig.Value, new List<BlobAssetReference<Clip>> { bakedClip }, out var minDelta, out var maxDelta);
            Assert.LessOrEqual(minDelta.x, -9.9f);
            Assert.GreaterOrEqual(maxDelta.y, 7.9f);
            var rot = float3x3.RotateX(-math.PI * 0.5f);
            var expanded = RigBuilder.ExpandedBounds(new Bounds(Vector3.zero, new Vector3(1f, 2f, 1f)), new float3x4(rot.c0, rot.c1, rot.c2, float3.zero), minDelta, maxDelta);
            Assert.LessOrEqual(expanded.Min.x, -10.4f);
            Assert.LessOrEqual(expanded.Min.z, -8.4f);
        }

        [Test]
        public void PackageSourceHasNoCommentsReflectionLegacyInputOrRukhanka()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/com.sa.unity");
            Assert.IsNotNull(package);
            var root = package.resolvedPath;
            var offenders = new List<string>();
            foreach (var pattern in new[] { "*.cs", "*.hlsl", "*.compute", "*.shader" })
                foreach (var file in Directory.GetFiles(root, pattern, SearchOption.AllDirectories))
                {
                    var text = File.ReadAllText(file);
                    var code = Regex.Replace(text, "\"(\\\\.|[^\"\\\\])*\"", "\"\"");
                    if (code.Contains("//") || code.Contains("/*") || code.Contains("#region"))
                        offenders.Add($"{file}: comment");
                    if (!file.EndsWith("BakeAndGpuTests.cs") && Regex.IsMatch(text, "rukhanka", RegexOptions.IgnoreCase))
                        offenders.Add($"{file}: rukhanka");
                    if (file.EndsWith(".cs") && (code.Contains("System.Reflection") || code.Contains("Input.Get")))
                        offenders.Add($"{file}: reflection or legacy input");
                }
            Assert.IsEmpty(offenders, string.Join("\n", offenders));
            Assert.LessOrEqual(File.ReadAllLines(Path.Combine(root, "Runtime/Core/Evaluation.cs")).Length, 120);
        }
    }
}
