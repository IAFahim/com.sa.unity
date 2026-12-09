using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using SA.Editor;
using Unity.Collections;
using Unity.Entities;
using Unity.Entities.Hybrid.Baking;
using Unity.Mathematics;
using Unity.Rendering;
using UnityEditor.Animations;
using UnityEngine;

namespace SA.Tests
{
    public class AuthoringTests
    {
        readonly List<Object> objects = new List<Object>();

        T Own<T>(T value) where T : Object { objects.Add(value); return value; }

        [TearDown]
        public void Cleanup()
        {
            foreach (var item in objects)
                if (item != null)
                    Object.DestroyImmediate(item);
            objects.Clear();
        }

        [Test]
        public void NewAndResetRigsUseTheFamilySampleRate()
        {
            var root = Own(new GameObject("Character") { hideFlags = HideFlags.HideAndDontSave });
            var rig = root.AddComponent<RigAuthoring>();
            Assert.AreEqual(FamilyClips.DefaultSampleRate, rig.SampleRate);

            rig.SampleRate = 0f;
            var saved = UnityEditor.EditorJsonUtility.ToJson(rig);
            rig.SampleRate = FamilyClips.DefaultSampleRate;
            UnityEditor.EditorJsonUtility.FromJsonOverwrite(saved, rig);
            Assert.AreEqual(0f, rig.SampleRate);
            rig.Reset();
            Assert.AreEqual(FamilyClips.DefaultSampleRate, rig.SampleRate);
        }

        [Test]
        public void APrefabSavedWithoutSampleRateLoadsWithAdaptiveSampling()
        {
            var name = "SA_LegacySampleRate_" + System.Guid.NewGuid().ToString("N");
            var folder = "Assets/" + name;
            var disk = Path.Combine(Application.dataPath, name);
            var previousSerialization = UnityEditor.EditorSettings.serializationMode;
            UnityEditor.AssetDatabase.CreateFolder("Assets", name);
            try
            {
                UnityEditor.EditorSettings.serializationMode = UnityEditor.SerializationMode.ForceText;
                var rig = Own(new GameObject("LegacyRig")).AddComponent<RigAuthoring>();
                rig.SampleRate = 47f;
                rig.TimeScale = 2.5f;
                var modern = UnityEditor.PrefabUtility.SaveAsPrefabAsset(rig.gameObject, folder + "/Current.prefab");
                Assert.IsNotNull(modern);
                Assert.AreEqual(47f, modern.GetComponent<RigAuthoring>().SampleRate);

                var lines = File.ReadAllLines(Path.Combine(disk, "Current.prefab"));
                var withoutSampleRate = System.Array.FindAll(lines, line => !IsSampleRate(line));
                Assert.AreEqual(1, lines.Length - withoutSampleRate.Length, "fixture must remove exactly one field");

                var legacyPath = folder + "/Legacy.prefab";
                var legacyFile = Path.Combine(disk, "Legacy.prefab");
                File.WriteAllLines(legacyFile, withoutSampleRate);
                UnityEditor.AssetDatabase.ImportAsset(legacyPath, UnityEditor.ImportAssetOptions.ForceSynchronousImport);
                Assert.IsFalse(System.Array.Exists(File.ReadAllLines(legacyFile), IsSampleRate), "legacy prefab must omit SampleRate");

                var legacy = UnityEditor.PrefabUtility.LoadPrefabContents(legacyPath);
                try
                {
                    var loaded = legacy.GetComponent<RigAuthoring>();
                    Assert.IsNotNull(loaded);
                    Assert.AreEqual(2.5f, loaded.TimeScale, "the other saved field must survive import");
                    Assert.AreEqual(0f, loaded.SampleRate, "a rig saved without SampleRate must use adaptive sampling");
                }
                finally
                {
                    UnityEditor.PrefabUtility.UnloadPrefabContents(legacy);
                }
            }
            finally
            {
                UnityEditor.EditorSettings.serializationMode = previousSerialization;
                UnityEditor.AssetDatabase.DeleteAsset(folder);
            }

            static bool IsSampleRate(string line) => line.TrimStart().StartsWith("SampleRate:", System.StringComparison.Ordinal);
        }

        [Test]
        public void SetupFindsSkinBonesAndConvertsAllMaterialSlotsInOneAction()
        {
            var root = Own(new GameObject("Character"));
            var bone = new GameObject("Hips").transform;
            bone.SetParent(root.transform);
            var meshObject = new GameObject("Body");
            meshObject.transform.SetParent(root.transform);
            var mesh = Own(new Mesh());
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.bindposes = new[] { Matrix4x4.identity };
            mesh.subMeshCount = 2;
            mesh.SetTriangles(new[] { 0, 1, 2 }, 0);
            mesh.SetTriangles(new[] { 0, 1, 2 }, 1);
            var skin = meshObject.AddComponent<SkinnedMeshRenderer>();
            skin.sharedMesh = mesh;
            skin.bones = new[] { bone };
            skin.sharedMaterials = new Material[2];
            var rig = CharacterSetup.Configure(root);
            Assert.IsNull(meshObject.GetComponent<SkinnedMeshRenderer>());
            Assert.AreEqual(2, meshObject.GetComponent<MeshRenderer>().sharedMaterials.Length);
            Assert.AreEqual(rig, meshObject.GetComponent<SkinAuthoring>().Rig);
            CollectionAssert.AreEqual(new[] { bone }, meshObject.GetComponent<SkinAuthoring>().Bones);
            Assert.AreEqual(0, rig.ExtraBones.Count);
            Assert.IsTrue(rig.InPlace);
        }

        [Test]
        public void DiscoversChildAnimatorClipsWithoutChangingExplicitChoices()
        {
            var root = Own(new GameObject("Character"));
            var rig = root.AddComponent<RigAuthoring>();
            var child = new GameObject("Model");
            child.transform.SetParent(root.transform);
            var animator = child.AddComponent<Animator>();
            var controller = Own(new AnimatorController());
            controller.AddLayer("Base");
            Own(controller.layers[0].stateMachine);
            var idle = Own(new AnimationClip { name = "Idle" });
            var run = Own(new AnimationClip { name = "Run" });
            Own(controller.layers[0].stateMachine.AddState("Idle")).motion = idle;
            Own(controller.layers[0].stateMachine.AddState("Run")).motion = run;
            animator.runtimeAnimatorController = controller;
            rig.Clips.Add(run);
            CollectionAssert.AreEqual(new[] { run, idle }, AnimationDiscovery.Clips(rig));
            rig.DiscoverClips = false;
            CollectionAssert.AreEqual(new[] { run }, AnimationDiscovery.Clips(rig));
        }

        [Test]
        public void PacksWithDuplicateClipNamesStaySelectableAndCanBeRenamed()
        {
            var root = Own(new GameObject("Character"));
            var rig = root.AddComponent<RigAuthoring>();
            var first = Own(new AnimationClip { name = "Idle" });
            var second = Own(new AnimationClip { name = "Idle" });
            rig.AnimationLibraries.Add(first);
            rig.AnimationLibraries.Add(second);
            var clips = AnimationDiscovery.Clips(rig);
            Assert.AreEqual(2, clips.Count);
            Assert.AreEqual("Idle", AnimationDiscovery.Name(rig, first, clips));
            Assert.AreNotEqual("Idle", AnimationDiscovery.Name(rig, second, clips));
            rig.ClipOptions.Add(new ClipSettings { Clip = second, Name = "Combat Idle", InPlace = true });
            Assert.AreEqual("Combat Idle", AnimationDiscovery.Name(rig, second, clips));
            Assert.IsTrue(rig.IsInPlace(second));
        }

        [Test]
        public void LongDuplicateClipNamesFromFilesInOneDeepFolderStayDistinct()
        {
            var folderName = "SA_DuplicateNameTests_" + System.Guid.NewGuid().ToString("N");
            var root = "Assets/" + folderName;
            UnityEditor.AssetDatabase.CreateFolder("Assets", folderName);
            try
            {
                var folder = UnityEditor.AssetDatabase.GUIDToAssetPath(UnityEditor.AssetDatabase.CreateFolder(root, "Anim_FBX_Pack"));
                var rig = Own(new GameObject("Whip")).AddComponent<RigAuthoring>();
                var first = Own(new AnimationClip { name = "Frank_Whip_WPN_Attack01" });
                var a = ClipInAsset(folder + "/Frank_Whip_Weapon_Animation.anim", "Frank_Whip_WPN_Attack01");
                var b = ClipInAsset(folder + "/Frank_Whip_Weapon_Animation 1.anim", "Frank_Whip_WPN_Attack01");
                var clips = new List<AnimationClip> { first, a, b };
                var nameA = AnimationDiscovery.Name(rig, a, clips);
                Assert.AreNotEqual(nameA, AnimationDiscovery.Name(rig, b, clips));
                Assert.LessOrEqual(nameA.Length, 60);
                Assert.AreEqual(nameA, AnimationDiscovery.Name(rig, a, clips));
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(root);
            }
        }

        [Test]
        public void DuplicateClipsInSameNamedFoldersOfDifferentBranchesStayDistinct()
        {
            var folderName = "SA_DuplicateNameTests_" + System.Guid.NewGuid().ToString("N");
            var root = "Assets/" + folderName;
            UnityEditor.AssetDatabase.CreateFolder("Assets", folderName);
            try
            {
                var generic = UnityEditor.AssetDatabase.GUIDToAssetPath(UnityEditor.AssetDatabase.CreateFolder(UnityEditor.AssetDatabase.GUIDToAssetPath(UnityEditor.AssetDatabase.CreateFolder(root, "FBX")), "01_Attack_Speed"));
                var humanoid = UnityEditor.AssetDatabase.GUIDToAssetPath(UnityEditor.AssetDatabase.CreateFolder(UnityEditor.AssetDatabase.GUIDToAssetPath(UnityEditor.AssetDatabase.CreateFolder(root, "Humanoid")), "01_Attack_Speed"));
                var rig = Own(new GameObject("Dual Sword")).AddComponent<RigAuthoring>();
                var first = Own(new AnimationClip { name = "Attack_Speed_End" });
                var a = ClipInAsset(generic + "/Attack_Speed_End.anim", "Attack_Speed_End");
                var b = ClipInAsset(humanoid + "/Attack_Speed_End.anim", "Attack_Speed_End");
                var clips = new List<AnimationClip> { first, a, b };
                var names = new HashSet<string>();
                foreach (var clip in clips)
                    Assert.IsTrue(names.Add(AnimationDiscovery.Name(rig, clip, clips)));
                Assert.AreEqual("Attack_Speed_End", AnimationDiscovery.Name(rig, first, clips));
                Assert.AreEqual("Attack_Speed_End@01_Attack_Speed/Attack_Speed_End", AnimationDiscovery.Name(rig, a, clips));
                Assert.AreEqual(AnimationDiscovery.Name(rig, b, clips), AnimationDiscovery.Name(rig, b, clips));
                Assert.LessOrEqual(AnimationDiscovery.Name(rig, b, clips).Length, 60);
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(root);
            }
        }

        static AnimationClip ClipInAsset(string path, string name)
        {
            UnityEditor.AssetDatabase.CreateAsset(new AnimationClip(), path);
            var clip = new AnimationClip { name = name };
            UnityEditor.AssetDatabase.AddObjectToAsset(clip, path);
            UnityEditor.AssetDatabase.SaveAssets();
            return clip;
        }

        [Test]
        public void ReadingEditorCurvesDoesNotChangeAClipCacheKey()
        {
            var root = Own(new GameObject("Character"));
            var hips = new GameObject("Hips").transform;
            hips.SetParent(root.transform);
            var clip = Own(new AnimationClip { name = "Idle" });
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0, 0, 1, 1));
            var id = RigBuilder.RigId(root.transform, new List<Transform> { hips });
            var first = RigBuilder.ClipKey(root.transform, clip, 30, id);
            foreach (var binding in UnityEditor.AnimationUtility.GetCurveBindings(clip))
                UnityEditor.AnimationUtility.GetEditorCurve(clip, binding);
            Assert.AreEqual(first, RigBuilder.ClipKey(root.transform, clip, 30, id));
        }

        [Test]
        public void InPlaceChangesOnlyTheClipCacheAndRemovesHorizontalTravel()
        {
            var root = Own(new GameObject("Character"));
            var hips = new GameObject("Hips").transform;
            hips.SetParent(root.transform);
            var foot = new GameObject("Foot").transform;
            foot.SetParent(hips);
            foot.localPosition = Vector3.down;
            var clip = Own(new AnimationClip { name = "Run" });
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, 4));
            clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 1, 1, 1.2f));
            clip.SetCurve("Hips/Foot", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0, 0, 1, 0.4f));
            var bones = new List<Transform> { hips, foot };
            var id = RigBuilder.RigId(root.transform, bones);
            var normal = RigBuilder.ClipKey(root.transform, clip, 30, id);
            var inplace = RigBuilder.ClipKey(root.transform, clip, 30, id, true);
            Assert.AreNotEqual(normal, inplace);
            using var original = RigBuilder.BuildClip(root.transform, bones, clip, 30, id, normal);
            using var baked = RigBuilder.BuildClip(root.transform, bones, clip, 30, id, inplace, true);
            var last = (baked.Value.FrameCount - 1) * bones.Count;
            Assert.AreEqual(4f, original.Value.Samples[last].Position.z, 1e-5f);
            Assert.AreEqual(0f, baked.Value.Samples[last].Position.z, 1e-5f);
            Assert.AreEqual(1.2f, baked.Value.Samples[last].Position.y, 1e-5f);
            Assert.AreEqual(0.4f, baked.Value.Samples[last + 1].Position.x, 1e-5f);
            Assert.AreEqual(id, RigBuilder.RigId(root.transform, bones));
        }

        [Test]
        public void InPlaceMovesBackTheBonesThatTravelAndLeavesTheRestWhereTheClipPutsThem()
        {
            var root = Own(new GameObject("Character"));
            var rig = new GameObject("Rig").transform;
            rig.SetParent(root.transform);
            rig.localRotation = Quaternion.Euler(0f, 90f, 0f);
            rig.localScale = Vector3.one * 2f;
            var body = new GameObject("Body").transform;
            body.SetParent(rig);
            var hips = new GameObject("Hips").transform;
            hips.SetParent(body);
            var proxy = new GameObject("Proxy").transform;
            proxy.SetParent(body);
            proxy.localPosition = new Vector3(0.3f, 0f, 0f);
            var clip = Own(new AnimationClip { name = "Run" });
            clip.SetCurve("Rig/Body/Hips", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, 2));
            clip.SetCurve("Rig/Body/Hips", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 1, 1, 1.2f));

            var ue = Own(new GameObject("Unreal"));
            var armature = new GameObject("Armature").transform;
            armature.SetParent(ue.transform);
            var travel = new GameObject("root").transform;
            travel.SetParent(armature);
            var pelvis = new GameObject("pelvis").transform;
            pelvis.SetParent(travel);
            var ik = new GameObject("ik_foot_l").transform;
            ik.SetParent(travel);
            ik.localPosition = new Vector3(0.2f, 0f, 0.1f);
            var ueClip = Own(new AnimationClip { name = "Walk" });
            ueClip.SetCurve("Armature/root", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, 4));
            ueClip.SetCurve("Armature/root/pelvis", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 1, 1, 0.9f));

            var still = Own(new GameObject("StillRoot"));
            var stillArmature = new GameObject("Armature").transform;
            stillArmature.SetParent(still.transform);
            var stillRoot = new GameObject("root").transform;
            stillRoot.SetParent(stillArmature);
            var stillPelvis = new GameObject("pelvis").transform;
            stillPelvis.SetParent(stillRoot);
            var target = new GameObject("ik_foot_l").transform;
            target.SetParent(stillRoot);
            var stillClip = Own(new AnimationClip { name = "Lunge" });
            stillClip.SetCurve("Armature/root/pelvis", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, 3));
            stillClip.SetCurve("Armature/root/pelvis", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 1, 1, 0.8f));
            stillClip.SetCurve("Armature/root/ik_foot_l", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Constant(0, 1, 0.2f));
            stillClip.SetCurve("Armature/root/ik_foot_l", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, 3));

            var lifted = Own(new GameObject("LiftedRoot"));
            var liftedArmature = new GameObject("Armature").transform;
            liftedArmature.SetParent(lifted.transform);
            var liftedRoot = new GameObject("root").transform;
            liftedRoot.SetParent(liftedArmature);
            var liftedPelvis = new GameObject("pelvis").transform;
            liftedPelvis.SetParent(liftedRoot);
            var spineProxy = new GameObject("spineProxy").transform;
            spineProxy.SetParent(liftedRoot);
            spineProxy.localPosition = new Vector3(0f, 1.1f, 0f);
            var helper = new GameObject("ik_hand_root").transform;
            helper.SetParent(liftedRoot);
            helper.localPosition = new Vector3(0.3f, 0f, 0.2f);
            var liftedClip = Own(new AnimationClip { name = "Leap" });
            liftedClip.SetCurve("Armature/root", typeof(Transform), "m_LocalPosition.y", AnimationCurve.EaseInOut(0, 0, 1, 0.5f));
            liftedClip.SetCurve("Armature/root/pelvis", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, 3));
            liftedClip.SetCurve("Armature/root/spineProxy", typeof(Transform), "m_LocalPosition.x", AnimationCurve.EaseInOut(0, 0, 1, 0.05f));

            var swing = Own(new GameObject("Swing"));
            var swingArmature = new GameObject("Armature").transform;
            swingArmature.SetParent(swing.transform);
            var swingRoot = new GameObject("root").transform;
            swingRoot.SetParent(swingArmature);
            var swingPelvis = new GameObject("pelvis").transform;
            swingPelvis.SetParent(swingRoot);
            var hand = new GameObject("hand_r").transform;
            hand.SetParent(swingPelvis);
            var handTargets = new GameObject("ik_hand_root").transform;
            handTargets.SetParent(swingRoot);
            var gun = new GameObject("ik_hand_gun").transform;
            gun.SetParent(handTargets);
            var swingClip = Own(new AnimationClip { name = "LungeAndSwingBack" });
            swingClip.SetCurve("Armature/root/pelvis", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, 1));
            swingClip.SetCurve("Armature/root/pelvis/hand_r", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, -2));
            swingClip.SetCurve("Armature/root/ik_hand_root/ik_hand_gun", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0, 0, 1, -1));

            foreach (var (character, bones, played, moved, travelBone) in new[]
            {
                (root.transform, new List<Transform> { rig, body, hips, proxy }, clip, new[] { 2 }, 2),
                (ue.transform, new List<Transform> { armature, travel, pelvis, ik }, ueClip, new[] { 1 }, 1),
                (still.transform, new List<Transform> { stillArmature, stillRoot, stillPelvis, target }, stillClip, new[] { 2, 3 }, 2),
                (lifted.transform, new List<Transform> { liftedArmature, liftedRoot, liftedPelvis, spineProxy, helper }, liftedClip, new[] { 2 }, 2),
                (swing.transform, new List<Transform> { swingArmature, swingRoot, swingPelvis, hand, handTargets, gun }, swingClip, new[] { 2, 5 }, 2)
            })
            {
                var id = RigBuilder.RigId(character, bones);
                using var original = RigBuilder.BuildClip(character, bones, played, 30, id, RigBuilder.ClipKey(character, played, 30, id));
                using var baked = RigBuilder.BuildClip(character, bones, played, 30, id, RigBuilder.ClipKey(character, played, 30, id, true), true);
                for (var f = 0; f < baked.Value.FrameCount; f++)
                    for (var b = 0; b < bones.Count; b++)
                    {
                        var drawn = baked.Value.Samples[f * bones.Count + b];
                        var source = original.Value.Samples[f * bones.Count + b];
                        var travelled = original.Value.Samples[f * bones.Count + travelBone].Position.z;
                        var expected = System.Array.IndexOf(moved, b) >= 0 ? new float3(source.Position.x, source.Position.y, source.Position.z - travelled) : source.Position;
                        Assert.That(math.distance(drawn.Position, expected), Is.LessThan(1e-5f), $"{played.name} frame {f} {bones[b].name}");
                        Assert.That(math.abs(math.dot(drawn.Rotation.value, source.Rotation.value)), Is.GreaterThan(1f - 1e-6f), $"{played.name} frame {f} {bones[b].name}");
                    }
            }
        }

        [Test]
        public void BindsEveryMaterialEntityButNotUnrelatedAdditionalEntities()
        {
            using var builder = new BlobBuilder(Allocator.Temp);
            builder.ConstructRoot<SkinBlob>();
            using var skin = builder.CreateBlobAssetReference<SkinBlob>(Allocator.Persistent);
            using var world = new World("SA.MultiMaterial");
            var manager = world.EntityManager;
            var rig = manager.CreateEntity();
            var renderer = manager.CreateEntity();
            var first = manager.CreateEntity(typeof(MaterialMeshInfo), typeof(RenderBounds));
            var second = manager.CreateEntity(typeof(MaterialMeshInfo), typeof(RenderBounds));
            var unrelated = manager.CreateEntity();
            var additional = manager.AddBuffer<AdditionalEntitiesBakingData>(renderer);
            additional.Add(new AdditionalEntitiesBakingData { Value = first });
            additional.Add(new AdditionalEntitiesBakingData { Value = second });
            additional.Add(new AdditionalEntitiesBakingData { Value = unrelated });
            manager.AddBuffer<BakedSkin>(rig).Add(new BakedSkin
            {
                Renderer = renderer, Skin = skin,
                Bounds = new AABB { Center = new float3(1, 2, 3), Extents = new float3(2) }
            });
            world.GetOrCreateSystemManaged<SkinBindingBakingSystem>().Update();
            foreach (var entity in new[] { first, second })
            {
                Assert.AreEqual(rig, manager.GetComponentData<Skin>(entity).Rig);
                Assert.AreEqual(skin, manager.GetComponentData<Skin>(entity).Value);
                Assert.IsTrue(manager.HasComponent<SkinBinding>(entity));
                Assert.AreEqual(new float3(1, 2, 3), manager.GetComponentData<RenderBounds>(entity).Value.Center);
            }
            Assert.IsFalse(manager.HasComponent<Skin>(renderer));
            Assert.IsFalse(manager.HasComponent<Skin>(unrelated));
        }

        [Test]
        public void SetupConvertsRigidMeshRenderersAndTransfersPbrMaterialProperties()
        {
            var root = Own(new GameObject("Character"));
            var hips = new GameObject("Hips").transform;
            hips.SetParent(root.transform, false);
            var sword = new GameObject("Sword").transform;
            sword.SetParent(hips, false);
            var mesh = Own(new Mesh { name = "SwordMesh" });
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.triangles = new[] { 0, 1, 2 };
            var filter = sword.gameObject.AddComponent<MeshFilter>();
            filter.sharedMesh = mesh;
            var urpLit = Shader.Find("Universal Render Pipeline/Lit");
            Assert.IsNotNull(urpLit);
            var sourceMat = new Material(urpLit) { name = "TestSwordMat" };
            sourceMat.SetColor("_BaseColor", new Color(0.2f, 0.4f, 0.8f, 1f));
            sourceMat.SetFloat("_Metallic", 0.85f);
            sourceMat.SetFloat("_Smoothness", 0.75f);
            sourceMat.SetFloat("_AlphaClip", 1f);
            sourceMat.SetFloat("_Cutoff", 0.42f);
            sourceMat.EnableKeyword("_ALPHATEST_ON");
            sourceMat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeDirectEmission;
            sourceMat.EnableKeyword("_EMISSION");
            sourceMat.SetColor("_EmissionColor", new Color(0.5f, 0.25f, 0.1f, 1f));
            var matPath = "Assets/SA_TestMat_" + System.Guid.NewGuid().ToString("N") + ".mat";
            string skinnedMatPath = null;
            try
            {
                UnityEditor.AssetDatabase.CreateAsset(sourceMat, matPath);
                UnityEditor.AssetDatabase.SaveAssets();
                var mr = sword.gameObject.AddComponent<MeshRenderer>();
                mr.sharedMaterial = sourceMat;
                var rig = CharacterSetup.Configure(root);
                Assert.IsNotNull(rig);
                var skinAuth = sword.GetComponent<SkinAuthoring>();
                Assert.IsNotNull(skinAuth);
                CollectionAssert.AreEqual(new[] { sword }, skinAuth.Bones);
                var skinnedMat = mr.sharedMaterial;
                Assert.IsNotNull(skinnedMat);
                skinnedMatPath = UnityEditor.AssetDatabase.GetAssetPath(skinnedMat);
                Assert.AreEqual("SA/Skinned Lit", skinnedMat.shader.name);
                Assert.AreEqual(0.85f, skinnedMat.GetFloat("_Metallic"), 1e-4f);
                Assert.AreEqual(0.75f, skinnedMat.GetFloat("_Smoothness"), 1e-4f);
                Assert.AreEqual(0.42f, skinnedMat.GetFloat("_Cutoff"), 1e-4f);
                Assert.IsTrue(skinnedMat.IsKeywordEnabled("_ALPHATEST_ON"));
                Assert.IsTrue(skinnedMat.IsKeywordEnabled("_EMISSION"));
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(matPath);
                if (!string.IsNullOrEmpty(skinnedMatPath))
                    UnityEditor.AssetDatabase.DeleteAsset(skinnedMatPath);
            }
        }

        [Test]
        public void SkinMaterialDoesNotEnableEmissionWhenSourceKeywordIsDisabled()
        {
            var urpLit = Shader.Find("Universal Render Pipeline/Lit");
            Assert.IsNotNull(urpLit);
            var sourceMat = new Material(urpLit) { name = "TestNoEmissionMat" };
            sourceMat.SetColor("_EmissionColor", new Color(0.7f, 0.7f, 0.7f, 1f));
            sourceMat.DisableKeyword("_EMISSION");
            var matPath = "Assets/SA_TestNoEm_" + System.Guid.NewGuid().ToString("N") + ".mat";
            string skinnedMatPath = null;
            try
            {
                UnityEditor.AssetDatabase.CreateAsset(sourceMat, matPath);
                UnityEditor.AssetDatabase.SaveAssets();
                var skinnedMat = CharacterSetup.SkinMaterial(sourceMat);
                Assert.IsNotNull(skinnedMat);
                skinnedMatPath = UnityEditor.AssetDatabase.GetAssetPath(skinnedMat);
                Assert.AreEqual("SA/Skinned Lit", skinnedMat.shader.name);
                Assert.IsFalse(skinnedMat.IsKeywordEnabled("_EMISSION"));
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(matPath);
                if (!string.IsNullOrEmpty(skinnedMatPath))
                    UnityEditor.AssetDatabase.DeleteAsset(skinnedMatPath);
            }
        }

        [Test]
        public void ConfigureDoesNotAttachHumanoidModelAvatarWhenClipsAreGeneric()
        {
            var root = Own(new GameObject("GenericCharacter"));
            var names = new[]
            {
                "Hips", "Spine", "Head",
                "LeftUpperArm", "LeftLowerArm", "LeftHand",
                "RightUpperArm", "RightLowerArm", "RightHand",
                "LeftUpperLeg", "LeftLowerLeg", "LeftFoot",
                "RightUpperLeg", "RightLowerLeg", "RightFoot"
            };
            var bones = new Dictionary<string, Transform>();
            foreach (var n in names)
            {
                var go = new GameObject(n);
                bones[n] = go.transform;
            }
            bones["Hips"].SetParent(root.transform, false);
            bones["Hips"].localPosition = new Vector3(0f, 1f, 0f);
            bones["Spine"].SetParent(bones["Hips"], false);
            bones["Spine"].localPosition = new Vector3(0f, 0.2f, 0f);
            bones["Head"].SetParent(bones["Spine"], false);
            bones["Head"].localPosition = new Vector3(0f, 0.4f, 0f);
            bones["LeftUpperArm"].SetParent(bones["Spine"], false);
            bones["LeftUpperArm"].localPosition = new Vector3(-0.2f, 0.25f, 0f);
            bones["LeftLowerArm"].SetParent(bones["LeftUpperArm"], false);
            bones["LeftLowerArm"].localPosition = new Vector3(-0.25f, 0f, 0f);
            bones["LeftHand"].SetParent(bones["LeftLowerArm"], false);
            bones["LeftHand"].localPosition = new Vector3(-0.25f, 0f, 0f);
            bones["RightUpperArm"].SetParent(bones["Spine"], false);
            bones["RightUpperArm"].localPosition = new Vector3(0.2f, 0.25f, 0f);
            bones["RightLowerArm"].SetParent(bones["RightUpperArm"], false);
            bones["RightLowerArm"].localPosition = new Vector3(0.25f, 0f, 0f);
            bones["RightHand"].SetParent(bones["RightLowerArm"], false);
            bones["RightHand"].localPosition = new Vector3(0.25f, 0f, 0f);
            bones["LeftUpperLeg"].SetParent(bones["Hips"], false);
            bones["LeftUpperLeg"].localPosition = new Vector3(-0.1f, -0.05f, 0f);
            bones["LeftLowerLeg"].SetParent(bones["LeftUpperLeg"], false);
            bones["LeftLowerLeg"].localPosition = new Vector3(0f, -0.4f, 0f);
            bones["LeftFoot"].SetParent(bones["LeftLowerLeg"], false);
            bones["LeftFoot"].localPosition = new Vector3(0f, -0.4f, 0f);
            bones["RightUpperLeg"].SetParent(bones["Hips"], false);
            bones["RightUpperLeg"].localPosition = new Vector3(0.1f, -0.05f, 0f);
            bones["RightLowerLeg"].SetParent(bones["RightUpperLeg"], false);
            bones["RightLowerLeg"].localPosition = new Vector3(0f, -0.4f, 0f);
            bones["RightFoot"].SetParent(bones["RightLowerLeg"], false);
            bones["RightFoot"].localPosition = new Vector3(0f, -0.4f, 0f);

            var skeletonBones = new List<SkeletonBone>
            {
                new SkeletonBone { name = root.name, position = Vector3.zero, rotation = Quaternion.identity, scale = Vector3.one }
            };
            var humanBones = new List<HumanBone>();
            foreach (var n in names)
            {
                var t = bones[n];
                skeletonBones.Add(new SkeletonBone { name = n, position = t.localPosition, rotation = t.localRotation, scale = t.localScale });
                humanBones.Add(new HumanBone { boneName = n, humanName = n, limit = new HumanLimit { useDefaultValues = true } });
            }
            var desc = new HumanDescription
            {
                human = humanBones.ToArray(),
                skeleton = skeletonBones.ToArray(),
                upperArmTwist = 0.5f,
                lowerArmTwist = 0.5f,
                upperLegTwist = 0.5f,
                lowerLegTwist = 0.5f,
                armStretch = 0.05f,
                legStretch = 0.05f,
                feetSpacing = 0f,
                hasTranslationDoF = false
            };
            var humanAvatar = AvatarBuilder.BuildHumanAvatar(root, desc);
            Assert.IsTrue(humanAvatar.isValid && humanAvatar.isHuman);
            var mesh = new Mesh { name = "GenBody" };
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.triangles = new[] { 0, 1, 2 };
            mesh.bindposes = new[] { Matrix4x4.identity };
            var assetPath = "Assets/SA_TestGenAvatar_" + System.Guid.NewGuid().ToString("N") + ".asset";
            try
            {
                UnityEditor.AssetDatabase.CreateAsset(mesh, assetPath);
                UnityEditor.AssetDatabase.AddObjectToAsset(humanAvatar, assetPath);
                UnityEditor.AssetDatabase.SaveAssets();
                var body = new GameObject("Body");
                body.transform.SetParent(root.transform, false);
                var smr = body.AddComponent<SkinnedMeshRenderer>();
                smr.sharedMesh = mesh;
                smr.bones = new[] { bones["Hips"] };
                var clip = Own(new AnimationClip { name = "GenericMove" });
                clip.SetCurve("Hips", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 1f));
                var rigInit = root.AddComponent<RigAuthoring>();
                rigInit.DiscoverClips = false;
                rigInit.Clips.Add(clip);
                Assert.IsNotNull(AnimationDiscovery.ModelAvatar(root));
                Assert.IsTrue(AnimationDiscovery.ModelAvatar(root).isHuman);
                CharacterSetup.Configure(root);
                Assert.IsNull(root.GetComponentInChildren<Animator>(true));
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(assetPath);
            }
        }
    }
}
