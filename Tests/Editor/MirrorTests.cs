using System.Collections.Generic;
using NUnit.Framework;
using SA.Editor;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

namespace SA.Tests
{
    public class MirrorTests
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

        Transform Node(string name, Transform parent, Vector3 position, Vector3 euler)
        {
            var go = new GameObject(name);
            if (parent == null)
                created.Add(go);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = position;
            go.transform.localEulerAngles = euler;
            return go.transform;
        }

        static void Euler(AnimationClip clip, string path, Vector3 from, Vector3 to)
        {
            clip.SetCurve(path, typeof(Transform), "localEulerAnglesRaw.x", AnimationCurve.Linear(0f, from.x, 1f, to.x));
            clip.SetCurve(path, typeof(Transform), "localEulerAnglesRaw.y", AnimationCurve.Linear(0f, from.y, 1f, to.y));
            clip.SetCurve(path, typeof(Transform), "localEulerAnglesRaw.z", AnimationCurve.Linear(0f, from.z, 1f, to.z));
        }

        [TestCase("mixamorig:LeftArm", "mixamorig:RightArm")]
        [TestCase("Bip001 R Thigh", "Bip001 L Thigh")]
        [TestCase("thigh_l", "thigh_r")]
        [TestCase("Hand.L", "Hand.R")]
        [TestCase("L_Finger2", "R_Finger2")]
        [TestCase("LEFT_FOOT", "RIGHT_FOOT")]
        [TestCase("Spine1", "Spine1")]
        [TestCase("Lowerarm", "Lowerarm")]
        public void SwapSideFindsTheOtherSideName(string name, string expected)
        {
            Assert.AreEqual(expected, MirrorPairs.SwapSide(name));
        }

        [Test]
        public void MirroredClipIsTheReflectionOfThePlainClip()
        {
            var root = Node("Root", null, Vector3.zero, Vector3.zero);
            var armature = Node("Armature", root, Vector3.zero, new Vector3(-90f, 0f, 0f));
            var hips = Node("Hips", armature, new Vector3(0f, 0f, 1f), new Vector3(5f, 0f, 0f));
            var spine = Node("Spine", hips, new Vector3(0f, 0f, 0.3f), new Vector3(3f, 0f, 0f));
            var leftArm = Node("LeftArm", spine, new Vector3(0.2f, 0f, 0.2f), new Vector3(10f, 20f, 30f));
            var leftHand = Node("LeftHand", leftArm, new Vector3(0.3f, 0f, 0f), new Vector3(0f, 15f, 5f));
            var rightArm = Node("RightArm", spine, new Vector3(-0.2f, 0f, 0.2f), new Vector3(-40f, 5f, 70f));
            var rightHand = Node("RightHand", rightArm, new Vector3(-0.3f, 0f, 0f), new Vector3(20f, 0f, -10f));
            Node("Sword", rightHand, new Vector3(0.1f, 0.05f, 0f), new Vector3(0f, 90f, 0f));

            var clip = new AnimationClip { name = "Stab" };
            created.Add(clip);
            clip.SetCurve("Armature/Hips", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 0.2f));
            clip.SetCurve("Armature/Hips", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 0f, 1f, 0.5f));
            clip.SetCurve("Armature/Hips", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0f, 1f, 1f, 0.9f));
            Euler(clip, "Armature/Hips", new Vector3(5f, 0f, 0f), new Vector3(-10f, 25f, 12f));
            Euler(clip, "Armature/Hips/Spine", new Vector3(3f, 0f, 0f), new Vector3(8f, -12f, 15f));
            Euler(clip, "Armature/Hips/Spine/LeftArm", new Vector3(10f, 20f, 30f), new Vector3(60f, -10f, -20f));
            Euler(clip, "Armature/Hips/Spine/LeftArm/LeftHand", new Vector3(0f, 15f, 5f), new Vector3(30f, 40f, -25f));
            Euler(clip, "Armature/Hips/Spine/RightArm", new Vector3(-40f, 5f, 70f), new Vector3(-5f, 35f, 10f));
            Euler(clip, "Armature/Hips/Spine/RightArm/RightHand/Sword", new Vector3(0f, 90f, 0f), new Vector3(20f, 60f, 10f));

            var skeleton = new List<Transform> { hips, spine, leftArm, leftHand, rightArm, rightHand, rightHand.Find("Sword") };
            var rigId = RigBuilder.RigId(root, skeleton);
            using var rig = RigBuilder.BuildRig(skeleton, rigId, root);
            using var baked = RigBuilder.BuildClip(root, skeleton, clip, 30f, rigId, RigBuilder.ClipKey(root, clip, 30f, rigId));
            ref var blob = ref rig.Value;
            Assert.AreEqual(skeleton.Count, blob.Mirror.Length);
            var expectedSource = new[] { 0, 1, 4, 5, 2, 3, -1 };
            for (var b = 0; b < skeleton.Count; b++)
                Assert.AreEqual(expectedSource[b], blob.Mirror[b].Source, skeleton[b].name);

            var count = skeleton.Count;
            var frameRotation = (quaternion)armature.localRotation;
            var rest = new BonePose[count];
            for (var b = 0; b < count; b++)
                rest[b] = blob.Bones[b].Rest;
            Model(ref blob, rest, frameRotation, out _, out var restModel);
            var clips = new[] { new ClipAsset { Value = baked, NameHash = 1 } };
            foreach (var phase in new[] { 0f, 0.37f, 0.81f })
            {
                var state = new ClipState { Clip = Names.ClipAt(clips, 0), Mask = MaskId.Full, Wrap = Wrap.Clamp, Phase = phase, Weight = 1f, Fade = 1f, Speed = 1f };
                var mirroredState = state;
                mirroredState.Mirror = true;
                var plain = new BonePose[count];
                var mirrored = new BonePose[count];
                for (var b = 0; b < count; b++)
                {
                    plain[b] = Evaluation.Sample(ref blob, clips, state, b);
                    mirrored[b] = Evaluation.Sample(ref blob, clips, mirroredState, b);
                }
                Model(ref blob, plain, frameRotation, out var plainPosition, out var plainRotation);
                Model(ref blob, mirrored, frameRotation, out var mirroredPosition, out var mirroredRotation);
                for (var b = 0; b < count; b++)
                {
                    var source = expectedSource[b];
                    if (source < 0)
                    {
                        Assert.Less(TestRigs.Distance(plain[b], mirrored[b]), 1e-5f, $"{skeleton[b].name} keeps its own pose");
                        continue;
                    }
                    var reflected = plainPosition[source] * new float3(-1f, 1f, 1f);
                    Assert.Less(math.distance(reflected, mirroredPosition[b]), 1e-4f, $"{skeleton[b].name} position at phase {phase}");
                    var turn = Mirroring.Reflect(math.mul(plainRotation[source], math.inverse(restModel[source])));
                    var mirroredTurn = math.mul(mirroredRotation[b], math.inverse(restModel[b]));
                    Assert.Greater(math.abs(math.dot(turn.value, mirroredTurn.value)), 1f - 1e-5f, $"{skeleton[b].name} rotation at phase {phase}");
                }

                clips[0].Mirror = true;
                for (var b = 0; b < count; b++)
                {
                    Assert.Less(TestRigs.Distance(mirrored[b], Evaluation.Sample(ref blob, clips, state, b)), 1e-6f);
                    Assert.Less(TestRigs.Distance(plain[b], Evaluation.Sample(ref blob, clips, mirroredState, b)), 1e-6f);
                }
                clips[0].Mirror = false;
            }
        }

        static void Model(ref RigBlob rig, BonePose[] local, quaternion frame, out float3[] position, out quaternion[] rotation)
        {
            position = new float3[local.Length];
            rotation = new quaternion[local.Length];
            for (var b = 0; b < local.Length; b++)
            {
                var parent = rig.Bones[b].Parent;
                var parentRotation = parent >= 0 ? rotation[parent] : frame;
                var parentPosition = parent >= 0 ? position[parent] : float3.zero;
                position[b] = parentPosition + math.mul(parentRotation, local[b].Position);
                rotation[b] = math.mul(parentRotation, local[b].Rotation);
            }
        }

        [Test]
        public void PropNothingPairsWithMirrorsOntoItself()
        {
            var root = Node("Root", null, Vector3.zero, Vector3.zero);
            var hips = Node("Hips", root, new Vector3(0f, 1f, 0f), new Vector3(5f, 0f, 0f));
            var scythe = Node("Scythe", root, new Vector3(0.15f, 0.02f, 0.1f), new Vector3(0f, 30f, 90f));

            var clip = new AnimationClip { name = "Throw" };
            created.Add(clip);
            clip.SetCurve("Scythe", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0.15f, 1f, 0.4f));
            clip.SetCurve("Scythe", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 0.02f, 1f, 1.2f));
            clip.SetCurve("Scythe", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0f, 0.1f, 1f, 0.6f));
            Euler(clip, "Scythe", new Vector3(0f, 30f, 90f), new Vector3(45f, -20f, 10f));

            var skeleton = new List<Transform> { hips, scythe };
            var rigId = RigBuilder.RigId(root, skeleton);
            using var rig = RigBuilder.BuildRig(skeleton, rigId, root);
            using var baked = RigBuilder.BuildClip(root, skeleton, clip, 30f, rigId, RigBuilder.ClipKey(root, clip, 30f, rigId));
            ref var blob = ref rig.Value;
            Assert.AreEqual(1, blob.Mirror[1].Source);

            var rest = new BonePose[2];
            for (var b = 0; b < 2; b++)
                rest[b] = blob.Bones[b].Rest;
            Model(ref blob, rest, quaternion.identity, out _, out var restModel);
            var clips = new[] { new ClipAsset { Value = baked, NameHash = 1 } };
            foreach (var phase in new[] { 0f, 0.37f, 0.81f })
            {
                var state = new ClipState { Clip = Names.ClipAt(clips, 0), Mask = MaskId.Full, Wrap = Wrap.Clamp, Phase = phase, Weight = 1f, Fade = 1f, Speed = 1f };
                var mirroredState = state;
                mirroredState.Mirror = true;
                var plain = new BonePose[2];
                var mirrored = new BonePose[2];
                for (var b = 0; b < 2; b++)
                {
                    plain[b] = Evaluation.Sample(ref blob, clips, state, b);
                    mirrored[b] = Evaluation.Sample(ref blob, clips, mirroredState, b);
                }
                Model(ref blob, plain, quaternion.identity, out var plainPosition, out var plainRotation);
                Model(ref blob, mirrored, quaternion.identity, out var mirroredPosition, out var mirroredRotation);
                Assert.Less(math.distance(plainPosition[1] * new float3(-1f, 1f, 1f), mirroredPosition[1]), 1e-4f, $"position at phase {phase}");
                var turn = Mirroring.Reflect(math.mul(plainRotation[1], math.inverse(restModel[1])));
                var mirroredTurn = math.mul(mirroredRotation[1], math.inverse(restModel[1]));
                Assert.Greater(math.abs(math.dot(turn.value, mirroredTurn.value)), 1f - 1e-5f, $"rotation at phase {phase}");
            }
        }

        [Test]
        public void FlatPropMirrorsItsShape()
        {
            var root = Node("Root", null, Vector3.zero, Vector3.zero);
            var hips = Node("Hips", root, new Vector3(0f, 1f, 0f), Vector3.zero);
            var scythe = Node("Scythe", root, new Vector3(0.149f, 0.014f, 0.011f), new Vector3(3f, 191.4f, 285.4f));
            var mesh = new Mesh { name = "Blade" };
            created.Add(mesh);
            mesh.vertices = new[] { new Vector3(-0.15f, 0f, -0.017f), new Vector3(0.15f, 0f, 0.017f), new Vector3(0.15f, 1.32f, -0.017f), new Vector3(-0.15f, 1.32f, 0.017f) };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            mesh.RecalculateBounds();
            scythe.gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;

            var clip = new AnimationClip { name = "Throw" };
            created.Add(clip);
            clip.SetCurve("Scythe", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0.149f, 1f, 0.4f));
            clip.SetCurve("Scythe", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 0.014f, 1f, 1.2f));
            clip.SetCurve("Scythe", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0f, 0.011f, 1f, 0.6f));
            Euler(clip, "Scythe", new Vector3(3f, 191.4f, 285.4f), new Vector3(45f, -20f, 10f));

            var skeleton = new List<Transform> { hips, scythe };
            var rigId = RigBuilder.RigId(root, skeleton);
            using var rig = RigBuilder.BuildRig(skeleton, rigId, root);
            using var baked = RigBuilder.BuildClip(root, skeleton, clip, 30f, rigId, RigBuilder.ClipKey(root, clip, 30f, rigId));
            ref var blob = ref rig.Value;
            Assert.AreEqual(1, blob.Mirror[1].Source);

            var clips = new[] { new ClipAsset { Value = baked, NameHash = 1 } };
            var points = new[] { new float3(0.15f, 1.32f, 0f), new float3(-0.15f, 0f, 0f), new float3(0f, 0.66f, 0f) };
            foreach (var phase in new[] { 0f, 0.37f, 0.81f })
            {
                var state = new ClipState { Clip = Names.ClipAt(clips, 0), Mask = MaskId.Full, Wrap = Wrap.Clamp, Phase = phase, Weight = 1f, Fade = 1f, Speed = 1f };
                var mirroredState = state;
                mirroredState.Mirror = true;
                var plain = new BonePose[2];
                var mirrored = new BonePose[2];
                for (var b = 0; b < 2; b++)
                {
                    plain[b] = Evaluation.Sample(ref blob, clips, state, b);
                    mirrored[b] = Evaluation.Sample(ref blob, clips, mirroredState, b);
                }
                Model(ref blob, plain, quaternion.identity, out var plainPosition, out var plainRotation);
                Model(ref blob, mirrored, quaternion.identity, out var mirroredPosition, out var mirroredRotation);
                foreach (var point in points)
                {
                    var image = (plainPosition[1] + math.mul(plainRotation[1], point)) * new float3(-1f, 1f, 1f);
                    var drawn = mirroredPosition[1] + math.mul(mirroredRotation[1], point);
                    Assert.Less(math.distance(image, drawn), 1e-4f, $"blade point {point} at phase {phase}");
                }
            }
        }

        [Test]
        public void MirroredBoneWithoutAMirroredParentKeepsItsOwnPose()
        {
            var parents = new[] { -1, 0, 0, 1 };
            var rests = new[] { BonePose.Identity, BonePose.Identity, BonePose.Identity, BonePose.Identity };
            var frames = new[] { quaternion.identity, quaternion.identity, quaternion.identity, quaternion.identity };
            var partners = new[] { 0, -1, 3, 2 };
            var output = new BoneMirror[4];
            Mirroring.Build(parents, rests, frames, partners, output);
            Assert.AreEqual(0, output[0].Source);
            Assert.AreEqual(-1, output[1].Source);
            Assert.AreEqual(-1, output[2].Source);
            Assert.AreEqual(-1, output[3].Source);
        }
    }
}
