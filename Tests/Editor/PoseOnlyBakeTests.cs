using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Scenes;
using Unity.Scenes.Editor;
using Unity.Transforms;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using SA.Editor;
using Hash128 = Unity.Entities.Hash128;

namespace SA.Tests
{
    public class PoseOnlyBakeTests
    {
        const string Folder = "Assets/SA.BakeProbe";
        const string MeshPath = Folder + "/Mesh.asset";
        const string WithBones = "SaBakeEntities";
        const string PoseOnly = "SaBakePoseOnly";
        const string VisualsRig = "SaBakeVisuals";
        const string Attached = "SaBakeAttached";
        const string Cache = "Assets/SceneDependencyCache";

        bool single;
        bool hadCache;
        readonly HashSet<string> cached = new HashSet<string>();

        static IEnumerable<string> CacheEntries()
        {
            if (!AssetDatabase.IsValidFolder(Cache))
                yield break;
            foreach (var guid in AssetDatabase.FindAssets(string.Empty, new[] { Cache }))
                yield return AssetDatabase.GUIDToAssetPath(guid);
        }

        [SetUp]
        public void SetUp()
        {
            hadCache = AssetDatabase.IsValidFolder(Cache);
            cached.Clear();
            foreach (var entry in CacheEntries())
                cached.Add(entry);
            Remove();
        }

        [TearDown]
        public void TearDown()
        {
            if (single)
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            single = false;
            Remove();
            foreach (var entry in new List<string>(CacheEntries()))
                if (!cached.Contains(entry))
                    AssetDatabase.DeleteAsset(entry);
            if (!hadCache && AssetDatabase.IsValidFolder(Cache) && AssetDatabase.FindAssets(string.Empty, new[] { Cache }).Length == 0)
                AssetDatabase.DeleteAsset(Cache);
        }

        static void Remove()
        {
            if (AssetDatabase.IsValidFolder(Folder))
                AssetDatabase.DeleteAsset(Folder);
        }

        Scene NewScene()
        {
            for (var i = 0; !Application.isBatchMode && i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).isDirty)
                    Assert.Ignore("An open scene has unsaved changes. This test creates and closes scenes, so in a windowed Editor it will not run over unsaved work.");
            var active = SceneManager.GetActiveScene();
            if (!string.IsNullOrEmpty(active.path))
                return EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            single = true;
            return EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        void Close(Scene scene)
        {
            if (single)
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                single = false;
            }
            else
                EditorSceneManager.CloseScene(scene, true);
        }

        static Mesh SkinMesh(Transform holder, Transform[] bones)
        {
            var vertices = new Vector3[bones.Length];
            var weights = new BoneWeight[bones.Length];
            var bindposes = new Matrix4x4[bones.Length];
            for (var i = 0; i < bones.Length; i++)
            {
                vertices[i] = holder.InverseTransformPoint(bones[i].position);
                weights[i] = new BoneWeight { boneIndex0 = i, weight0 = 1f };
                bindposes[i] = bones[i].worldToLocalMatrix * holder.localToWorldMatrix;
            }
            var triangles = new int[(bones.Length - 2) * 3];
            for (var i = 0; i < bones.Length - 2; i++)
            {
                triangles[i * 3] = i;
                triangles[i * 3 + 1] = i + 1;
                triangles[i * 3 + 2] = i + 2;
            }
            var mesh = new Mesh { name = "SaBakeMesh", vertices = vertices, triangles = triangles, boneWeights = weights, bindposes = bindposes };
            mesh.RecalculateBounds();
            return mesh;
        }

        static GameObject Character(string name, SharedBones mode, ref Mesh mesh, Material material, ref AnimationClip clip, bool attachment)
        {
            var root = FamilyClipsTests.MixamoRig(out var lookup, name, true);
            var armature = root.transform.Find("Armature");
            var bones = new List<Transform> { armature };
            foreach (var bone in armature.GetComponentsInChildren<Transform>(true))
                if (bone != armature)
                    bones.Add(bone);
            var holder = new GameObject("Skin");
            holder.transform.SetParent(lookup["RightHand"], false);
            holder.transform.localPosition = new Vector3(0.12f, -0.05f, 0.2f);
            holder.transform.localRotation = Quaternion.Euler(20f, 40f, -10f);
            holder.transform.localScale = new Vector3(1f, 0.8f, 1.2f);
            if (mesh == null)
            {
                mesh = SkinMesh(holder.transform, bones.ToArray());
                AssetDatabase.CreateAsset(mesh, MeshPath);
            }
            if (clip == null)
            {
                clip = FamilyClipsTests.SyntheticClip(lookup, root.transform);
                AssetDatabase.CreateAsset(clip, Folder + "/Clip.anim");
            }
            var renderer = holder.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = mesh;
            renderer.bones = bones.ToArray();
            renderer.rootBone = armature;
            renderer.sharedMaterial = material;
            var rig = root.AddComponent<RigAuthoring>();
            rig.DiscoverClips = false;
            rig.Engine = Engine.Cpu;
            Assert.AreEqual(1, SkinnedMeshConversion.Convert(root), "the skinned mesh was not converted");
            var family = root.AddComponent<SharedFamilyAuthoring>();
            family.Rig = rig;
            family.Clips = new List<AnimationClip> { clip };
            family.Autoplay = clip;
            family.Bones = mode;
            if (attachment)
            {
                var prop = GameObject.CreatePrimitive(PrimitiveType.Cube);
                prop.name = "Prop";
                UnityEngine.Object.DestroyImmediate(prop.GetComponent<Collider>());
                prop.transform.SetParent(lookup["RightHand"], false);
            }
            return root;
        }

        const double LoadSeconds = 600.0;

        static World Load(string scenePath, out Entity sceneEntity)
        {
            var world = new World("SA.BakeProbe", WorldFlags.Game);
            var kept = new List<Type> { typeof(TransformSystemGroup) };
            foreach (var type in DefaultWorldInitialization.GetAllSystems(WorldSystemFilterFlags.Default))
            {
                var space = type.Namespace ?? string.Empty;
                if (space.StartsWith("Unity.Entities") || space.StartsWith("Unity.Scenes"))
                    kept.Add(type);
            }
            DefaultWorldInitialization.AddSystemsToRootLevelSystemGroups(world, kept.ToArray());
            var guid = new Hash128(AssetDatabase.AssetPathToGUID(scenePath));
            sceneEntity = SceneSystem.LoadSceneAsync(world.Unmanaged, guid, new SceneSystem.LoadParameters { Flags = SceneLoadFlags.BlockOnImport | SceneLoadFlags.BlockOnStreamIn });
            return world;
        }

        static Entity Find(EntityManager manager, string name)
        {
            var hash = RigBuilder.Hash(name);
            using (var query = manager.CreateEntityQuery(typeof(SharedRig)))
            using (var entities = query.ToEntityArray(Allocator.Temp))
                foreach (var entity in entities)
                    if (manager.GetComponentData<SharedRig>(entity).NameHash == hash)
                        return entity;
            return Entity.Null;
        }

        static Entity SkinOf(EntityManager manager, Entity rig)
        {
            using (var query = manager.CreateEntityQuery(typeof(Skin), typeof(SkinBinding)))
            using (var entities = query.ToEntityArray(Allocator.Temp))
                foreach (var entity in entities)
                    if (manager.GetComponentData<Skin>(entity).Rig == rig)
                        return entity;
            return Entity.Null;
        }

        static int Below(EntityManager manager, Entity rig)
        {
            var count = 0;
            using (var query = manager.CreateEntityQuery(typeof(Parent)))
            using (var entities = query.ToEntityArray(Allocator.Temp))
                foreach (var entity in entities)
                {
                    var at = entity;
                    for (var depth = 0; depth < 64 && manager.HasComponent<Parent>(at); depth++)
                        at = manager.GetComponentData<Parent>(at).Value;
                    if (at == rig)
                        count++;
                }
            return count;
        }

        static float4x4[] Palette(SkinningSystem skinning, EntityManager manager, Entity skin)
        {
            var binding = manager.GetComponentData<SkinBinding>(skin);
            var count = manager.GetComponentData<Skin>(skin).Value.Value.Bones.Length;
            Assert.Greater(binding.MatrixBase, 0u, "the skin has no place in the matrix buffer");
            var matrices = new float4x4[count];
            skinning.SkinMatrixBuffer.GetData(matrices, 0, (int)binding.MatrixBase, count);
            return matrices;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ALeafSkinHolderJoinsTheSkeletonOnlyWhenRequiredAsABone(bool usedAsBone)
        {
            var root = new GameObject("Rig");
            try
            {
                var joint = new GameObject("Joint").transform;
                joint.SetParent(root.transform, false);
                var socket = new GameObject("Socket").transform;
                socket.SetParent(joint, false);
                var holder = new GameObject("Skin").transform;
                holder.SetParent(joint, false);
                holder.localScale = new Vector3(1f, 0.8f, 1.2f);
                var skin = holder.gameObject.AddComponent<SkinAuthoring>();
                skin.Bones = new[] { usedAsBone ? holder : joint };
                var errors = new List<string>();

                var skeleton = RigBuilder.Skeleton(root.transform, Array.Empty<AnimationClip>(), new[] { skin }, errors);

                Assert.IsEmpty(errors);
                CollectionAssert.AreEqual(usedAsBone ? new[] { joint, holder, socket } : new[] { joint, socket }, skeleton);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ManualOverrideSkinKeepsItsRigRelativePlacementWhenABakedParentIsStripped(bool intermediateParent)
        {
            using var world = new World("SA.PoseOnly.ManualOverride");
            var manager = world.EntityManager;
            var rig = manager.CreateEntity();
            var bone = manager.CreateEntity(typeof(BakingOnlyEntity));
            manager.AddComponentData(bone, new Parent { Value = rig });
            var parent = bone;
            if (intermediateParent)
            {
                parent = manager.CreateEntity();
                manager.AddComponentData(parent, new Parent { Value = bone });
            }
            var renderer = manager.CreateEntity(typeof(MaterialMeshInfo));
            manager.AddComponentData(renderer, new TransformAuthoring { AuthoringParent = parent, RuntimeParent = Entity.Null });
            manager.AddComponentData(renderer, new Parent { Value = parent });
            manager.AddComponentData(renderer, LocalTransform.Identity);
            manager.AddComponentData(renderer, new PostTransformMatrix { Value = float4x4.identity });
            var rigFromMesh = float4x4.TRS(new float3(0.12f, -0.05f, 0.2f), quaternion.Euler(0.2f, 0.4f, -0.1f), new float3(1f, 0.8f, 1.2f));
            manager.AddBuffer<BakedSkin>(rig).Add(new BakedSkin { Renderer = renderer, PoseOnly = true, RigFromMesh = rigFromMesh });

            world.GetOrCreateSystemManaged<SkinBindingBakingSystem>().Update();

            Assert.AreEqual(rig, manager.GetComponentData<Parent>(renderer).Value);
            Assert.AreEqual(rig, manager.GetComponentData<Skin>(renderer).Rig);
            var local = manager.GetComponentData<LocalTransform>(renderer).ToMatrix();
            var post = manager.GetComponentData<PostTransformMatrix>(renderer).Value;
            Assert.AreEqual(rigFromMesh, math.mul(local, post));
        }

        [UnityTest]
        [Timeout(900000)]
        public IEnumerator ACharacterBakedWithoutBoneEntitiesPlaysLikeOneBakedWithThem()
        {
            TestRigs.RequireGpu();
            var scene = NewScene();
            AssetDatabase.CreateFolder("Assets", "SA.BakeProbe");
            var shader = Shader.Find("SA/Skinned Lit");
            Assert.IsNotNull(shader, "the SA skinned shader was not found");
            var material = new Material(shader);
            AssetDatabase.CreateAsset(material, Folder + "/Skin.mat");
            Mesh mesh = null;
            AnimationClip clip = null;
            SceneManager.MoveGameObjectToScene(Character(WithBones, SharedBones.Entities, ref mesh, material, ref clip, false), scene);
            var poseOnly = Character(PoseOnly, SharedBones.PoseOnly, ref mesh, material, ref clip, false);
            poseOnly.GetComponent<RigAuthoring>().SampleRate = 0f;
            var renderTransform = poseOnly.GetComponentInChildren<SkinAuthoring>().transform;
            float4x4 rigFromMesh = poseOnly.transform.worldToLocalMatrix * renderTransform.localToWorldMatrix;
            SceneManager.MoveGameObjectToScene(poseOnly, scene);
            var visualsRig = Character(VisualsRig, SharedBones.PoseOnly, ref mesh, material, ref clip, false);
            var visuals = new GameObject("Visuals");
            visuals.transform.SetParent(visualsRig.transform, false);
            visuals.AddComponent<MeshFilter>().sharedMesh = mesh;
            visuals.AddComponent<MeshRenderer>().sharedMaterial = material;
            visualsRig.GetComponentInChildren<SkinAuthoring>().transform.SetParent(visuals.transform, true);
            SceneManager.MoveGameObjectToScene(visualsRig, scene);
            SceneManager.MoveGameObjectToScene(Character(Attached, SharedBones.PoseOnly, ref mesh, material, ref clip, true), scene);
            var path = Folder + "/Sub.unity";
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, path), "the sub scene was not saved");
            Close(scene);
            AssetDatabase.Refresh();
            mesh = AssetDatabase.LoadAssetAtPath<Mesh>(MeshPath);
            Assert.IsTrue(mesh != null, "the saved skin mesh did not load");
            const string rejection = "SA: " + Attached + ": Bones is PoseOnly, but renderer 'Prop' sits under bone 'Prop' and needs that bone entity to carry it. Set Bones to Entities on SharedFamilyAuthoring, or skin the renderer.";
            LogAssert.Expect(LogType.Error, new Regex(@"\A(?:" + WorkerPrefix + ")?" + Regex.Escape(rejection) + @"\z"));
            var world = Load(path, out var sceneEntity);
            try
            {
                var waited = Stopwatch.StartNew();
                while (!SceneSystem.IsSceneLoaded(world.Unmanaged, sceneEntity))
                {
                    if (waited.Elapsed.TotalSeconds > LoadSeconds)
                        Assert.Fail("the baked sub scene did not load within " + LoadSeconds + " s; the Editor's import of it stalled");
                    world.Update();
                    yield return null;
                }
                world.Update();
                world.EntityManager.CompleteAllTrackedJobs();
                Check(world, rigFromMesh);
                CheckVisuals(world);
                GC.KeepAlive(mesh);
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                world.Dispose();
            }
        }


        const string BudgetPrefix = "SA: Budget rig: clip 'Long clip'";
        const string BudgetMismatch = "SA bake probe: the fresh SubScene baker diagnostic differed.";
        const string BudgetMissing = "SA bake probe: no fresh diagnostic from the SubScene baker.";
        const string WorkerPrefix = @"\[Worker[0-9]{1,3}\] ";
        const int MaxFreshLogBytes = 256 * 1024;

        static readonly Regex WorkerBudget = new Regex(@"\A(?<worker>" + WorkerPrefix + ")(?<body>" +
            Regex.Escape(BudgetPrefix) + @"[^\r\n]*)\z", RegexOptions.CultureInvariant);

        static bool HasBakerOrigin(string stack)
        {
            return HasFrame(stack, "SA.Editor.RigBaker", "ReportBakeError") &&
                HasFrame(stack, "SA.Editor.RigBaker", "Bake") &&
                HasFrame(stack, "Unity.Scenes.Editor.SubSceneImporter", "OnImportAsset");
        }

        static bool HasFrame(string stack, string type, string method)
        {
            return Regex.IsMatch(stack, @"^[ \t]*(?:" + WorkerPrefix + @")?(?:at[ \t]+)?" +
                Regex.Escape(type) + "[.:]" + method + @"[ \t]*\(", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        }

        static bool ReadBudgetDiagnostics(FileStream log, long start, string expected)
        {
            var size = log.Length - start;
            Assert.IsTrue(size >= 0 && size <= MaxFreshLogBytes, "SA bake probe: the fresh Editor log range was invalid.");
            var bytes = new byte[(int)size];
            log.Position = start;
            for (var read = 0; read < bytes.Length;)
            {
                var count = log.Read(bytes, read, bytes.Length - read);
                Assert.Greater(count, 0, "SA bake probe: the Editor log changed during capture.");
                read += count;
            }
            var lines = Encoding.UTF8.GetString(bytes).Split('\n');
            var found = false;
            for (var i = 0; i < lines.Length - 1; i++)
            {
                var hit = WorkerBudget.Match(lines[i].TrimEnd('\r'));
                if (!hit.Success)
                    continue;
                var worker = hit.Groups["worker"].Value;
                var stack = new StringBuilder();
                for (var j = i + 1; j < lines.Length - 1 && j <= i + 40; j++)
                {
                    var line = lines[j].TrimEnd('\r');
                    if (line.StartsWith("[Worker", StringComparison.Ordinal) &&
                        !line.StartsWith(worker, StringComparison.Ordinal))
                        break;
                    var body = line.StartsWith(worker, StringComparison.Ordinal) ? line.Substring(worker.Length) : line;
                    if (body.Length == 0 || body.StartsWith("SA:", StringComparison.Ordinal))
                        break;
                    stack.AppendLine(body);
                }
                if (!HasBakerOrigin(stack.ToString()))
                    continue;
                Assert.IsTrue(string.Equals(expected, hit.Groups["body"].Value, StringComparison.Ordinal), BudgetMismatch);
                found = true;
            }
            return found;
        }

        [UnityTest]
        [Timeout(120000)]
        public IEnumerator RealBakerReportsTheOverBudgetClip()
        {
            var folderName = "SA.ClipBudget." + Guid.NewGuid().ToString("N");
            var folder = "Assets/" + folderName;
            Scene scene = default;
            try
            {
                scene = NewScene();
                Assert.IsNotEmpty(AssetDatabase.CreateFolder("Assets", folderName));
                var root = new GameObject("Budget rig");
                SceneManager.MoveGameObjectToScene(root, scene);
                for (var i = 0; i < 69; i++)
                {
                    var bone = new GameObject("Bone" + i);
                    bone.transform.SetParent(root.transform, false);
                }
                const string clipName = "Long clip";
                var clipPath = folder + "/" + clipName + ".anim";
                var clip = new AnimationClip { name = clipName, frameRate = 30f };
                clip.SetCurve("Bone0", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 85f, 1f));
                AssetDatabase.CreateAsset(clip, clipPath);
                clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
                Assert.IsTrue(clip != null, "The persisted budget clip could not be loaded.");
                Assert.IsTrue(clip.name == clipName, "The persisted budget clip name changed.");
                Assert.IsTrue(clip.length == 85f, "The persisted budget clip duration changed.");
                var rig = root.AddComponent<RigAuthoring>();
                rig.Engine = Engine.Cpu;
                rig.DiscoverClips = false;
                rig.SampleRate = 120f;
                rig.Clips.Add(clip);
                const string diagnostic = "SA: Budget rig: clip 'Long clip' (85 s) exceeds the sampling memory limit at 120 Hz: 69 bones, 10201 frames, 703869 samples, estimated 270285696 bytes requested, 268435456 bytes allowed. Lower Sample Rate on Rig Authoring or split the clip.";
                var path = folder + "/Budget.unity";
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, path));
                Close(scene);
                scene = default;
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                var logPath = Application.consoleLogPath;
                Assert.IsFalse(string.IsNullOrEmpty(logPath), "SA bake probe: the Editor has no console log path.");
                using var log = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var start = log.Length;
                var messages = new List<(string Message, string Body)>();
                void Capture(string message, string stack, LogType type)
                {
                    if (type != LogType.Error || !HasBakerOrigin(stack))
                        return;
                    var hit = WorkerBudget.Match(message);
                    var body = hit.Success ? hit.Groups["body"].Value : message;
                    if (body.StartsWith(BudgetPrefix, StringComparison.Ordinal))
                        lock (messages)
                            messages.Add((message, body));
                }

                EntitySceneImporterDeterminismChecker.Result import;
                Application.logMessageReceivedThreaded += Capture;
                try
                {
                    import = EntitySceneImporterDeterminismChecker.Check(path);
                }
                finally
                {
                    Application.logMessageReceivedThreaded -= Capture;
                }
                bool found;
                lock (messages)
                {
                    foreach (var message in messages)
                        LogAssert.Expect(LogType.Error, message.Message);
                    foreach (var message in messages)
                        Assert.IsTrue(string.Equals(diagnostic, message.Body, StringComparison.Ordinal), BudgetMismatch);
                    found = messages.Count != 0;
                }
                Assert.IsTrue(import.Success, "SA bake probe: the synchronous SubScene import did not finish successfully.");

                var waited = Stopwatch.StartNew();
                while (!found && !(found = ReadBudgetDiagnostics(log, start, diagnostic)) && waited.Elapsed.TotalSeconds < 5)
                    yield return null;
                Assert.IsTrue(found, BudgetMissing);
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                if (scene.IsValid() && scene.isLoaded)
                    Close(scene);
                if (AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
            }
        }

        static void CheckVisuals(World world)
        {
            var manager = world.EntityManager;
            var rig = Find(manager, VisualsRig);
            Assert.AreNotEqual(Entity.Null, rig);
            Assert.IsFalse(manager.HasBuffer<BoneEntity>(rig));
            var skin = SkinOf(manager, rig);
            Assert.AreNotEqual(Entity.Null, skin);
            var visuals = manager.GetComponentData<Parent>(skin).Value;
            Assert.AreNotEqual(rig, visuals);
            Assert.AreEqual(rig, manager.GetComponentData<Parent>(visuals).Value);

            var transforms = world.GetOrCreateSystemManaged<TransformSystemGroup>();
            transforms.AddSystemToUpdateList(world.GetOrCreateSystem<ParentSystem>());
            transforms.AddSystemToUpdateList(world.GetOrCreateSystem<LocalToWorldSystem>());
            transforms.SortSystems();
            transforms.Update();
            var before = manager.GetComponentData<LocalToWorld>(skin).Position;
            var translation = new float3(0.5f, -0.75f, 1.25f);
            var local = manager.GetComponentData<LocalTransform>(visuals);
            local.Position += translation;
            manager.SetComponentData(visuals, local);
            transforms.Update();
            var after = manager.GetComponentData<LocalToWorld>(skin).Position;
            Assert.Less(math.distance(before + translation, after), 1e-6f);
        }

        static void Check(World world, float4x4 rigFromMesh)
        {
            {
                var manager = world.EntityManager;
                var withBones = Find(manager, WithBones);
                var poseOnly = Find(manager, PoseOnly);
                var attached = Find(manager, Attached);
                Assert.AreNotEqual(Entity.Null, withBones, "the character with bone entities was not baked");
                Assert.AreNotEqual(Entity.Null, poseOnly, "the character without bone entities was not baked");
                Assert.IsTrue(manager.HasComponent<Rig>(withBones) && manager.HasComponent<Rig>(poseOnly));
                Assert.IsTrue(attached == Entity.Null || !manager.HasComponent<Rig>(attached), "a renderer under a bone must stop a PoseOnly rig from baking");
                var boneCount = manager.GetComponentData<Rig>(withBones).Value.Value.Bones.Length;
                Assert.AreEqual(boneCount, manager.GetComponentData<Rig>(poseOnly).Value.Value.Bones.Length);
                Assert.IsTrue(manager.HasBuffer<BoneEntity>(withBones));
                Assert.AreEqual(boneCount, manager.GetBuffer<BoneEntity>(withBones).Length);
                Assert.IsFalse(manager.HasBuffer<BoneEntity>(poseOnly), "a PoseOnly rig must not carry bone entities");
                Assert.IsTrue(manager.HasComponent<CpuEngine>(poseOnly) && manager.HasComponent<SharedTimeline>(poseOnly));
                Assert.IsTrue(manager.HasComponent<SharedCulled>(poseOnly) && !SharedFamilyControl.IsCulled(manager, poseOnly), "a baked rig carries the culling switch, turned off");
                using (var driven = manager.CreateEntityQuery(typeof(PoseDriven)))
                    Assert.AreEqual(boneCount, driven.CalculateEntityCount(), "only the character with bone entities may keep its bones");
                var belowWithBones = Below(manager, withBones);
                var belowPoseOnly = Below(manager, poseOnly);
                TestContext.WriteLine("PoseOnlyBakeEntities below the rig: " + belowWithBones + " with bone entities, " + belowPoseOnly + " without");
                Assert.GreaterOrEqual(belowWithBones, boneCount, "the character with bone entities lost its bones");
                Assert.Less(belowPoseOnly, 4, "the PoseOnly character still carries bone entities");
                var skinWithBones = SkinOf(manager, withBones);
                var skinPoseOnly = SkinOf(manager, poseOnly);
                Assert.AreNotEqual(Entity.Null, skinWithBones, "the skin of the character with bone entities was not baked");
                Assert.AreNotEqual(Entity.Null, skinPoseOnly, "the skin of the character without bone entities was not baked");
                Assert.AreEqual(poseOnly, manager.GetComponentData<Parent>(skinPoseOnly).Value);
                var skinLocal = manager.GetComponentData<LocalTransform>(skinPoseOnly).ToMatrix();
                var skinPost = manager.GetComponentData<PostTransformMatrix>(skinPoseOnly).Value;
                var actual = math.mul(skinLocal, skinPost);
                for (var column = 0; column < 4; column++)
                    Assert.Less(math.cmax(math.abs(rigFromMesh[column] - actual[column])), 1e-6f);
                var pose = world.GetOrCreateSystemManaged<SharedFamilySystem>();
                var skinning = world.GetOrCreateSystemManaged<SkinningSystem>();
                var palette = world.GetOrCreateSystemManaged<SharedFamilyPaletteSystem>();
                var elapsed = 0.0;
                float4x4[] first = null;
                var moved = 0f;
                for (var step = 0; step < 12; step++)
                {
                    var seconds = step == 0 ? 0f : 1f / 60f;
                    elapsed += seconds;
                    world.SetTime(new Unity.Core.TimeData(elapsed, seconds));
                    pose.Update();
                    manager.CompleteAllTrackedJobs();
                    skinning.Update();
                    palette.Update();
                    manager.CompleteAllTrackedJobs();
                    var a = Palette(skinning, manager, skinWithBones);
                    var b = Palette(skinning, manager, skinPoseOnly);
                    Assert.AreEqual(a.Length, b.Length);
                    for (var k = 0; k < a.Length; k++)
                        Assert.IsTrue(a[k].Equals(b[k]), "step " + step + " palette bone " + k + " differs between the two characters");
                    if (first == null)
                        first = a;
                    for (var k = 0; k < a.Length; k++)
                        moved = math.max(moved, math.cmax(math.abs(a[k].c3 - first[k].c3)));
                }
                Assert.Greater(moved, 0.001f, "the baked clip did not move the skin");
                Assert.AreEqual(1, manager.GetComponentData<SharedPoseState>(poseOnly).Native, "the rig job fell back to managed code");
                var local = new NativeArray<BonePose>(boneCount, Allocator.Temp);
                Assert.IsTrue(SharedFamilyPose.TryCopyLocal(manager, poseOnly, local));
                var entities = manager.GetBuffer<BoneEntity>(withBones).ToNativeArray(Allocator.Temp);
                for (var b = 0; b < boneCount; b++)
                {
                    var transform = manager.GetComponentData<LocalTransform>(entities[b].Value);
                    Assert.IsTrue(transform.Position.Equals(local[b].Position) && transform.Rotation.value.Equals(local[b].Rotation.value),
                        "bone " + b + " of the PoseOnly character is not where the bone entity of the other character is");
                }
                Assert.AreEqual(boneCount, skinning.CpuPoseCount, "only the character with bone entities sends bone matrices to the GPU");
                TestContext.WriteLine("PoseOnlyBake bones " + boneCount + " moved " + moved.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }
}
