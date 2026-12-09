using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using NUnit.Framework;
using SA.Editor;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Object = UnityEngine.Object;

namespace SA.Tests
{
    public class InterKnotBakeProbeTests
    {
        const float Start = 0.2f;
        const float Middle = 0.22f;
        const float End = 0.24f;
        const float AngleLimit = 1f;
        const float PositionLimit = 0.01f;

        public enum Shape { Burst, BurstPlain, Quarter, Step, Ordinary }

        static Transform Node(string name, Transform parent, Vector3 position)
        {
            var node = new GameObject(name).transform;
            node.SetParent(parent, false);
            node.localPosition = position;
            return node;
        }

        static AnimationClip MakeClip(Shape shape)
        {
            var clip = new AnimationClip { name = shape.ToString(), frameRate = 25f, wrapMode = WrapMode.ClampForever };
            const string arm = "Hips/Arm";
            if (shape == Shape.Step)
            {
                clip.SetCurve(arm, typeof(Transform), "m_LocalPosition.x", new AnimationCurve(
                    new Keyframe(0f, 0f, 0f, float.PositiveInfinity),
                    new Keyframe(End, 1f, float.PositiveInfinity, 0f),
                    new Keyframe(1f, 1f)));
            }
            else if (shape == Shape.Ordinary)
            {
                clip.SetCurve(arm, typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 0.3f));
                clip.SetCurve(arm, typeof(Transform), "localEulerAnglesRaw.z", AnimationCurve.Linear(0f, 0f, 1f, 30f));
            }
            else if (shape == Shape.Quarter)
            {
                clip.SetCurve(arm, typeof(Transform), "localEulerAnglesRaw.z", new AnimationCurve(
                    new Keyframe(0f, 0f), new Keyframe(Start, 0f), new Keyframe(0.21f, 0.8f),
                    new Keyframe(Middle, 0f), new Keyframe(0.23f, -0.8f), new Keyframe(End, 0f), new Keyframe(1f, 0f)));
            }
            else
            {
                var peak = Quaternion.AngleAxis(123f, Vector3.forward);
                for (var c = 0; c < 4; c++)
                {
                    var rest = Quaternion.identity[c];
                    clip.SetCurve(arm, typeof(Transform), "m_LocalRotation." + "xyzw"[c], new AnimationCurve(
                        new Keyframe(0f, rest), new Keyframe(Start, rest), new Keyframe(Middle, peak[c]),
                        new Keyframe(End, rest), new Keyframe(1f, rest)));
                }
                clip.EnsureQuaternionContinuity();
                if (shape == Shape.Burst)
                    clip.SetCurve(arm, typeof(Transform), "m_LocalPosition.x", new AnimationCurve(
                        new Keyframe(0f, 0f), new Keyframe(Start + 0.00025f, 0f),
                        new Keyframe(Start + 0.0005f, 0.0004f), new Keyframe(Start + 0.001f, 0f),
                        new Keyframe(1f, 0f)));
            }
            return clip;
        }

        static float2 Gap(Transform a, Transform b)
        {
            quaternion qa = a.rotation, qb = b.rotation;
            var relative = math.mul(math.conjugate(qa), qb).value;
            var radians = 2f * math.atan2(math.length(relative.xyz), math.abs(relative.w));
            return new float2(Vector3.Distance(a.position, b.position), math.degrees(radians));
        }

        static void Apply(Transform target, in BonePose pose)
        {
            target.SetLocalPositionAndRotation(pose.Position, pose.Rotation);
            target.localScale = pose.Scale;
        }

        sealed class Rig : IDisposable
        {
            public readonly Transform Root;
            public readonly Transform SampleClone;
            public readonly Transform Output;
            public readonly Transform AnimatorCopy;
            public readonly Transform[] ReferenceBones;
            public readonly Transform[] CloneBones;
            public readonly Transform[] OutputBones;
            public readonly Transform[] AnimatorBones;
            public readonly List<Transform> Skeleton;
            public readonly int Arm;
            public readonly int Tip;
            PlayableGraph graph;
            readonly AnimationClipPlayable playable;

            public Rig(AnimationClip clip)
            {
                Root = Node("Probe", null, Vector3.zero);
                var hips = Node("Hips", Root, Vector3.up);
                var arm = Node("Arm", hips, Vector3.zero);
                var tip = Node("Tip", arm, new Vector3(1.5f, 0f, 0f));
                SampleClone = Object.Instantiate(Root.gameObject).transform;
                Output = Object.Instantiate(Root.gameObject).transform;
                AnimatorCopy = Object.Instantiate(Root.gameObject).transform;
                try
                {
                    var animator = AnimatorCopy.gameObject.AddComponent<Animator>();
                    animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                    animator.applyRootMotion = false;
                    graph = PlayableGraph.Create("SA Inter-Knot Probe");
                    graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                    playable = AnimationClipPlayable.Create(graph, clip);
                    playable.SetApplyFootIK(false);
                    playable.SetApplyPlayableIK(false);
                    var output = AnimationPlayableOutput.Create(graph, "Reference", animator);
                    output.SetSourcePlayable(playable);
                    graph.Play();
                    var errors = new List<string>();
                    Skeleton = RigBuilder.Skeleton(Root, new[] { clip }, Array.Empty<SkinAuthoring>(), errors);
                    Assert.That(errors, Is.Empty);
                    Assert.That(Skeleton.Count, Is.EqualTo(3));
                    Arm = Skeleton.IndexOf(arm);
                    Tip = Skeleton.IndexOf(tip);
                    Assert.That(Arm, Is.GreaterThanOrEqualTo(0));
                    Assert.That(Tip, Is.GreaterThanOrEqualTo(0));
                    ReferenceBones = Skeleton.ToArray();
                    CloneBones = Map(SampleClone);
                    OutputBones = Map(Output);
                    AnimatorBones = Map(AnimatorCopy);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            Transform[] Map(Transform target)
            {
                var bones = Array.ConvertAll(ReferenceBones,
                    bone => target.Find(UnityEditor.AnimationUtility.CalculateTransformPath(bone, Root)));
                foreach (var bone in bones)
                    Assert.That(bone, Is.Not.Null);
                return bones;
            }

            public void Evaluate(AnimationClip clip, float time)
            {
                clip.SampleAnimation(Root.gameObject, time);
                clip.SampleAnimation(SampleClone.gameObject, time);
                playable.SetTime(time);
                graph.Evaluate(0f);
            }

            public BonePose Probe(AnimationClip clip, float time)
            {
                clip.SampleAnimation(SampleClone.gameObject, time);
                return RigBuilder.Local(CloneBones[Arm]);
            }

            public void Dispose()
            {
                if (graph.IsValid())
                    graph.Destroy();
                foreach (var root in new[] { AnimatorCopy, Output, SampleClone, Root })
                    if (root != null)
                        Object.DestroyImmediate(root.gameObject);
            }
        }

        struct Result
        {
            public int Frames;
            public float2 Knot;
            public float2 Interior;
            public float2 Clone;
            public float2 Animator;
            public bool Cut;
            public bool? WitnessSegmentCut;
            public float2 WitnessMidpoint;
        }

        static string Text(float2 gap) => FormattableString.Invariant($"{gap.y:F5}deg,{100f * gap.x:F5}cm");

        static void Gate(float2 gap, string label)
        {
            Assert.That(gap.y, Is.LessThanOrEqualTo(AngleLimit), label + " " + Text(gap));
            Assert.That(gap.x, Is.LessThanOrEqualTo(PositionLimit), label + " " + Text(gap));
        }

        static void CheckReference(float2 gap, string label)
        {
            Assert.That(gap.y, Is.LessThanOrEqualTo(0.01f), label + " " + Text(gap));
            Assert.That(gap.x, Is.LessThanOrEqualTo(0.0001f), label + " " + Text(gap));
        }

        static Result Observe(AnimationClip clip, Rig rig, Shape shape, float rate)
        {
            var id = RigBuilder.RigId(rig.Root, rig.Skeleton);
            using var asset = RigBuilder.BuildClip(rig.Root, rig.Skeleton, clip, rate, id,
                RigBuilder.ClipKey(rig.Root, clip, rate, id), footIK: false);
            Assert.That(asset.IsCreated, Is.True);
            ref var baked = ref asset.Value;
            var intervals = baked.FrameCount - 1;
            var count = rig.Skeleton.Count;
            Assert.That(intervals, Is.GreaterThan(0));
            var result = new Result { Frames = baked.FrameCount };
            var cut = typeof(RigBuilder).GetMethod("Cut", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(cut, Is.Not.Null);
            var duration = clip.length;
            var step = Mathf.Min(0.0005f, duration / intervals * 0.25f);
            var stepFrame = Mathf.RoundToInt(End / duration * intervals);
            var previous = 0f;
            var label = shape + " rate=" + rate.ToString(CultureInfo.InvariantCulture) + " frames=" + baked.FrameCount;
            for (var f = 0; f < intervals; f++)
            {
                var from = duration * f / intervals;
                var to = duration * (f + 1) / intervals;
                var bypass = (bool)cut.Invoke(null, new object[]
                {
                    baked.Samples[f * count + rig.Arm], baked.Samples[(f + 1) * count + rig.Arm],
                    rig.Probe(clip, from + step * 0.5f), rig.Probe(clip, from + step),
                    rig.Probe(clip, to - step * 0.5f), rig.Probe(clip, to - step)
                });
                result.Cut |= bypass;
                var witness = Mathf.Abs(from - Start) < 0.000001f && Mathf.Abs(to - End) < 0.000001f;
                if (witness)
                    result.WitnessSegmentCut = bypass;
                for (var quarter = 0; quarter < 4; quarter++)
                {
                    var frame = f + quarter * 0.25f;
                    var time = duration * frame / intervals;
                    ObserveFrame(clip, rig, ref baked, frame, time, out var gap, out var clone, out var animator);
                    result.Clone = math.max(result.Clone, clone);
                    result.Animator = math.max(result.Animator, animator);
                    if (witness && quarter == 2)
                        result.WitnessMidpoint = gap;
                    if (quarter == 0)
                    {
                        result.Knot = math.max(result.Knot, gap);
                        for (var i = 0; i < count; i++)
                            Apply(rig.OutputBones[i], baked.Samples[f * count + i]);
                        result.Knot = math.max(result.Knot, Gap(rig.OutputBones[rig.Tip], rig.ReferenceBones[rig.Tip]));
                        result.Knot = math.max(result.Knot, Gap(rig.OutputBones[rig.Arm], rig.ReferenceBones[rig.Arm]));
                    }
                    else if (shape == Shape.Step && f == stepFrame - 1)
                    {
                        Assert.That(bypass, Is.True, label + " real stepped segment");
                        var x = rig.OutputBones[rig.Arm].localPosition.x;
                        Assert.That(x, Is.InRange(previous - 0.00001f, 1.00001f), label + " stepped blend");
                        previous = x;
                    }
                    else
                        result.Interior = math.max(result.Interior, gap);
                    if (to > Start && from < End)
                        TestContext.WriteLine(FormattableString.Invariant(
                            $"{label} frame={frame:F2} t={time:F6} cut={bypass} runtime={Text(gap)} clone={Text(clone)} animator={Text(animator)}"));
                }
            }
            ObserveFrame(clip, rig, ref baked, intervals, duration, out var last, out var finalClone, out var finalAnimator);
            result.Knot = math.max(result.Knot, last);
            result.Clone = math.max(result.Clone, finalClone);
            result.Animator = math.max(result.Animator, finalAnimator);
            TestContext.WriteLine($"{label}: knot={Text(result.Knot)} interior={Text(result.Interior)} clone={Text(result.Clone)} animator={Text(result.Animator)} anyCut={result.Cut}");
            if (result.WitnessSegmentCut.HasValue)
                TestContext.WriteLine($"{label}: exact 25 Hz segment [0.200,0.240] Cut={result.WitnessSegmentCut} midpoint={Text(result.WitnessMidpoint)}");
            Gate(result.Knot, label + " stored knots and runtime at knots");
            CheckReference(result.Clone, label + " sample-clone parity");
            CheckReference(result.Animator, label + " playable Animator parity");
            return result;
        }

        static void ObserveFrame(AnimationClip clip, Rig rig, ref Clip baked, float frame, float time,
            out float2 gap, out float2 clone, out float2 animator)
        {
            rig.Evaluate(clip, time);
            gap = clone = animator = float2.zero;
            for (var i = 0; i < rig.Skeleton.Count; i++)
            {
                Apply(rig.OutputBones[i], Sampling.At(ref baked, rig.Skeleton.Count, i, frame));
                var reference = rig.ReferenceBones[i];
                gap = math.max(gap, Gap(rig.OutputBones[i], reference));
                clone = math.max(clone, Gap(rig.CloneBones[i], reference));
                animator = math.max(animator, Gap(rig.AnimatorBones[i], reference));
            }
            Assert.That(math.all(math.isfinite(gap)) && math.all(math.isfinite(clone)) && math.all(math.isfinite(animator)), Is.True);
        }

        static void CheckSource(Rig rig, AnimationClip clip, Shape shape)
        {
            if (shape == Shape.Step || shape == Shape.Ordinary)
                return;
            clip.SampleAnimation(rig.Root.gameObject, Start);
            var atStart = rig.ReferenceBones[rig.Arm].rotation;
            var tip = rig.ReferenceBones[rig.Tip].position;
            clip.SampleAnimation(rig.Root.gameObject, shape == Shape.Quarter ? 0.21f : Middle);
            var degrees = Quaternion.Angle(atStart, rig.ReferenceBones[rig.Arm].rotation);
            var metres = Vector3.Distance(tip, rig.ReferenceBones[rig.Tip].position);
            Assert.That(degrees, Is.EqualTo(shape == Shape.Quarter ? 0.8f : 123f).Within(0.02f));
            Assert.That(metres, Is.EqualTo(3f * Mathf.Sin(degrees * Mathf.Deg2Rad * 0.5f)).Within(0.001f));
            clip.SampleAnimation(rig.Root.gameObject, Start + 0.0005f);
            Assert.That(rig.ReferenceBones[rig.Arm].localPosition.x,
                Is.EqualTo(shape == Shape.Burst ? 0.0004f : 0f).Within(0.00001f));
            foreach (var time in shape == Shape.Quarter ? new[] { Middle, End } : new[] { End })
            {
                clip.SampleAnimation(rig.Root.gameObject, time);
                Assert.That(Vector3.Distance(tip, rig.ReferenceBones[rig.Tip].position), Is.LessThan(0.00001f));
            }
        }

        [TestCase(Shape.Burst)]
        [TestCase(Shape.BurstPlain)]
        [TestCase(Shape.Quarter)]
        public void SyntheticInterKnotReceipt(Shape shape)
        {
            var clip = MakeClip(shape);
            try
            {
                using var rig = new Rig(clip);
                CheckSource(rig, clip, shape);
                foreach (var rate in new[] { 25f, 50f, 100f, 0f })
                    Observe(clip, rig, shape, rate);
            }
            finally { Object.DestroyImmediate(clip); }
        }

        static Result ObserveOne(Shape shape, float rate)
        {
            var clip = MakeClip(shape);
            try
            {
                using var rig = new Rig(clip);
                CheckSource(rig, clip, shape);
                return Observe(clip, rig, shape, rate);
            }
            finally { Object.DestroyImmediate(clip); }
        }

        [Test]
        [Explicit("Historical causal control for exact aca38e5; a classifier fix should overturn it.")]
        public void BaselineAcceptsMidpointBurstOnlyWhenTheSameSegmentIsCut()
        {
            var cut = ObserveOne(Shape.Burst, 0f);
            var plain = ObserveOne(Shape.BurstPlain, 0f);
            var plainNative = ObserveOne(Shape.BurstPlain, 25f);
            Assert.That(cut.WitnessSegmentCut, Is.EqualTo(true));
            Assert.That(plainNative.WitnessSegmentCut, Is.EqualTo(false));
            Assert.That(cut.Frames, Is.EqualTo(26));
            Assert.That(plain.Frames, Is.GreaterThan(26));
            Assert.That(cut.WitnessMidpoint.y, Is.GreaterThan(AngleLimit));
            Assert.That(cut.WitnessMidpoint.x, Is.GreaterThan(PositionLimit));
            Assert.That(cut.WitnessMidpoint.y, Is.EqualTo(plainNative.WitnessMidpoint.y).Within(0.01f));
            Assert.That(cut.WitnessMidpoint.x, Is.EqualTo(plainNative.WitnessMidpoint.x).Within(0.0001f));
        }

        [TestCase(Shape.Step)]
        [TestCase(Shape.Ordinary)]
        public void ControlsPreserveReferenceOutsideTheAuthoredStep(Shape shape)
        {
            var clip = MakeClip(shape);
            try
            {
                using var rig = new Rig(clip);
                var result = Observe(clip, rig, shape, 0f);
                Assert.That(result.Cut, Is.EqualTo(shape == Shape.Step));
                Gate(result.Interior, shape + " interior outside any true stepped interval");
            }
            finally { Object.DestroyImmediate(clip); }
        }

        [TestCase(Shape.Burst)]
        [TestCase(Shape.BurstPlain)]
        [TestCase(Shape.Quarter)]
        [Explicit("Synthetic promotion gate; run intentionally on baseline and candidate.")]
        public void AdaptiveRuntimeRetainsOffAxisChildBetweenStoredKnots(Shape shape)
        {
            var clip = MakeClip(shape);
            try
            {
                using var rig = new Rig(clip);
                CheckSource(rig, clip, shape);
                Gate(Observe(clip, rig, shape, 0f).Interior, shape + " adaptive inter-knot");
            }
            finally { Object.DestroyImmediate(clip); }
        }
    }
}
