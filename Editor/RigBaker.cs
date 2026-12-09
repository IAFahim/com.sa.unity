using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Entities.Hybrid.Baking;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;

namespace SA.Editor
{
    [TemporaryBakingType]
    internal struct BakedBone : IBufferElementData
    {
        public Entity Value;
        public bool NeedsPostTransform;
    }

    [TemporaryBakingType]
    internal struct BakedSkin : IBufferElementData
    {
        public Entity Renderer;
        public BlobAssetReference<SkinBlob> Skin;
        public AABB Bounds;
        public float4x4 RigFromMesh;
        public bool PoseOnly;
    }

    internal class RigBaker : Baker<RigAuthoring>
    {
        static void ReportBakeError(RigAuthoring authoring, string error) =>
            Debug.LogError($"SA: {authoring.name}: {error}", authoring);

        public override void Bake(RigAuthoring authoring)
        {
            var root = authoring.transform;
            DependsOn(root);
            foreach (var transform in GetComponentsInChildren<Transform>())
                DependsOn(transform);
            foreach (var bone in authoring.ExtraBones)
                if (bone != null)
                    DependsOn(bone);
            foreach (var nested in GetComponentsInChildren<RigAuthoring>())
                DependsOn(nested);
            var animator = RigBuilder.RigAnimator(root);
            if (animator != null)
            {
                DependsOn(animator);
                DependsOn(animator.avatar);
                DependsOn(animator.runtimeAnimatorController);
            }
            foreach (var source in authoring.AnimationLibraries)
                if (source != null)
                    DependsOn(source);
            foreach (var motion in authoring.GetComponents<IMotionClips>())
                DependsOn((UnityEngine.Object)motion);
            foreach (var source in authoring.GetComponents<IRigClipSource>())
                if (source is not IMotionClips)
                    DependsOn((UnityEngine.Object)source);
            var features = authoring.GetComponents<ICpuPoseFeature>();
            foreach (var feature in features)
                DependsOn((UnityEngine.Object)feature);
            var family = GetComponent<SharedFamilyAuthoring>();
            if (family != null)
                DependsOn(family);
            var poseOnly = family != null && family.Bones == SharedBones.PoseOnly && (family.Rig == null || family.Rig == authoring);
            var errors = new List<string>();
            var clips = new List<AnimationClip>();
            foreach (var clip in AnimationDiscovery.Clips(authoring))
                if (clip != null && !clips.Contains(clip))
                {
                    DependsOn(clip);
                    var reference = AnimationUtility.GetAnimationClipSettings(clip).additiveReferencePoseClip;
                    if (reference != null)
                        DependsOn(reference);
                    clips.Add(clip);
                }
            var masks = new List<AvatarMask>();
            foreach (var mask in authoring.Masks)
                if (mask != null && !masks.Contains(mask))
                {
                    DependsOn(mask);
                    masks.Add(mask);
                }
            var skins = new List<SkinAuthoring>();
            var meshes = new List<Mesh>();
            foreach (var skin in GetComponentsInChildren<SkinAuthoring>())
                if (skin.Rig == authoring && RigBuilder.InRig(root, skin.transform))
                {
                    DependsOn(skin);
                    var filter = GetComponent<MeshFilter>(skin);
                    var mesh = filter != null ? filter.sharedMesh : null;
                    DependsOn(mesh);
                    skins.Add(skin);
                    meshes.Add(mesh);
                }

            if (authoring.SampleRate < 0f || !math.isfinite(authoring.SampleRate))
                errors.Add("SampleRate must be 0 (native clip FPS) or greater.");
            if (authoring.Autoplay != null && !clips.Contains(authoring.Autoplay))
                errors.Add($"Autoplay clip '{authoring.Autoplay.name}' is not in Clips.");
            if (clips.Count >= ushort.MaxValue || masks.Count >= ushort.MaxValue)
                errors.Add("a rig supports fewer than 65535 clips and masks.");
            var names = new HashSet<string>();
            foreach (var clip in clips)
                if (!names.Add("clip:" + AnimationDiscovery.Name(authoring, clip, clips)))
                    errors.Add($"two clips resolve to the same name '{clip.name}'. Change an animation's name in the resolved animations list.");
            foreach (var mask in masks)
                if (!names.Add("mask:" + mask.name))
                    errors.Add($"two masks are named '{mask.name}'. Mask names must be unique per rig.");
            foreach (var meshRenderer in GetComponentsInChildren<SkinnedMeshRenderer>())
                if (RigBuilder.InRig(root, meshRenderer.transform))
                {
                    errors.Add("a SkinnedMeshRenderer is still under the rig. Run Tools/SA/Convert Skinned Mesh Renderers.");
                    break;
                }

            var skeleton = RigBuilder.Skeleton(root, clips, skins, errors, authoring.ExtraBones);
            var skeletonSet = new HashSet<Transform>(skeleton);
            if (authoring.MotionBone != null)
            {
                DependsOn(authoring.MotionBone);
                if (!skeletonSet.Contains(authoring.MotionBone))
                    errors.Add("MotionBone must be part of this rig's skeleton.");
            }
            foreach (var bone in skeleton)
                DependsOn(bone);
            for (var i = 0; i < skins.Count; i++)
                RigBuilder.ValidateSkin(skins[i], meshes[i], skeletonSet, errors);
            var cpu = authoring.Engine == Engine.Cpu || authoring.FootIK || features.Length > 0;
            if (!cpu)
                foreach (var renderer in GetComponentsInChildren<Renderer>())
                    if (RigBuilder.InRig(root, renderer.transform) && !renderer.TryGetComponent<SkinAuthoring>(out _) && Draws(renderer))
                        for (var t = renderer.transform; t != null && t != root; t = t.parent)
                            if (skeletonSet.Contains(t))
                            {
                                errors.Add($"renderer '{renderer.name}' sits under bone '{t.name}'. GPU rigs cannot carry rigid attachments; use Engine.Cpu or skin it.");
                                break;
                            }
            if (poseOnly)
            {
                const string fix = " Set Bones to Entities on SharedFamilyAuthoring";
                if (authoring.FootIK)
                    errors.Add("Bones is PoseOnly, but planting feet on the ground moves bone entities." + fix + ", or turn foot planting off.");
                foreach (var feature in features)
                    errors.Add($"Bones is PoseOnly, but '{feature.GetType().Name}' moves bone entities." + fix + ", or remove that component.");
                foreach (var renderer in GetComponentsInChildren<Renderer>())
                    if (RigBuilder.InRig(root, renderer.transform) && Draws(renderer)
                        && (!renderer.TryGetComponent<SkinAuthoring>(out var binding) || binding.Rig != authoring))
                        for (var t = renderer.transform; t != null && t != root; t = t.parent)
                            if (skeletonSet.Contains(t))
                            {
                                errors.Add($"Bones is PoseOnly, but renderer '{renderer.name}' sits under bone '{t.name}' and needs that bone entity to carry it." + fix + ", or skin the renderer.");
                                break;
                            }
            }

            foreach (var clip in clips)
            {
                var budget = new RigBuilder.ClipBudget(clip, authoring.SampleRate, skeleton.Count);
                if (!budget.Fits)
                    errors.Add(budget.Rejection(clip));
            }
            if (errors.Count > 0)
            {
                foreach (var error in errors)
                    ReportBakeError(authoring, error);
                return;
            }

            var rigId = RigBuilder.RigId(root, skeleton);
            if (!TryGetBlobAssetReference(rigId, out BlobAssetReference<RigBlob> rig))
            {
                rig = RigBuilder.BuildRig(skeleton, rigId, root);
                AddBlobAssetWithCustomHash(ref rig, rigId);
            }

            var resolvedClips = new List<ClipAsset>(clips.Count);
            var humanoid = animator != null && animator.avatar != null && animator.avatar.isHuman;
            var footIKClips = AnimationDiscovery.FootIKClips(authoring);
            var nonuniform = new bool[skeleton.Count];
            foreach (var clip in clips)
            {
                var inPlace = authoring.IsInPlace(clip);
                var footIK = authoring.AppliesFootIK(clip, footIKClips.Contains(clip));
                var sampleRate = authoring.SampleRate;
                var id = RigBuilder.ClipKey(root, clip, sampleRate, rigId, inPlace, authoring.MotionBone, footIK);
                var fit = ClipCompatibility.Of(clip.isHumanMotion, humanoid);
                if (fit != ClipFit.Fits)
                    Debug.LogWarning($"SA: {authoring.name}: clip '{clip.name}' {ClipCompatibility.Advice(fit)}", authoring);
                if (!TryGetBlobAssetReference(id, out BlobAssetReference<Clip> asset))
                {
                    var notes = fit == ClipFit.Fits ? new List<string>() : null;
                    asset = RigBuilder.BuildClipWithBudget(root, skeleton, clip, sampleRate, rigId, id, out var budget, inPlace, authoring.MotionBone, notes, footIK);
                    if (!asset.IsCreated)
                    {
                        ReportBakeError(authoring, budget.Rejection(clip));
                        return;
                    }
                    if (notes != null)
                        foreach (var note in notes)
                            Debug.LogWarning($"SA: {authoring.name}: clip '{clip.name}' {note}", authoring);
                    AddBlobAssetWithCustomHash(ref asset, id);
                }
                if (cpu)
                    RecordScaleChannels(ref asset.Value, nonuniform);
                resolvedClips.Add(new ClipAsset { Value = asset, NameHash = RigBuilder.Hash(AnimationDiscovery.Name(authoring, clip, clips)), FootIK = authoring.UsesFootIK(clip) ? 1f : 0f, Mirror = authoring.IsMirrored(clip) });
            }
            var entity = GetEntity(TransformUsageFlags.Dynamic);
            AddComponent(entity, new Rig { Value = rig });
            var clipAssets = AddBuffer<ClipAsset>(entity);
            foreach (var clip in resolvedClips)
                clipAssets.Add(clip);
            var maskAssets = AddBuffer<MaskAsset>(entity);
            for (var m = -1; m < masks.Count; m++)
            {
                var mask = m < 0 ? null : masks[m];
                var id = RigBuilder.MaskKey(mask, rigId);
                if (!TryGetBlobAssetReference(id, out BlobAssetReference<BoneMask> asset))
                {
                    asset = RigBuilder.BuildMask(root, skeleton, mask, rigId, id);
                    AddBlobAssetWithCustomHash(ref asset, id);
                }
                maskAssets.Add(new MaskAsset { Value = asset });
            }
            var upper = RigBuilder.UpperBody(root, skeleton);
            if (upper >= 0 && !masks.Exists(m => m.name == "UpperBody"))
            {
                var id = new Unity.Entities.Hash128(UnityEngine.Hash128.Compute(rigId + ":SA.UpperBody.1").ToString());
                if (!TryGetBlobAssetReference(id, out BlobAssetReference<BoneMask> asset))
                {
                    asset = RigBuilder.BuildUpperMask(skeleton, upper, rigId, id);
                    AddBlobAssetWithCustomHash(ref asset, id);
                }
                maskAssets.Add(new MaskAsset { Value = asset });
            }
            AddComponent(entity, new TimeScale { Value = authoring.TimeScale });
            if (AnimationDiscovery.MotionCount(authoring) > 0)
                AddComponent<MotionDriver>(entity);
            AddComponent(entity, new PoseSlot { Base = -1 });
            var states = AddBuffer<ClipState>(entity);
            if (authoring.Autoplay != null)
                states.Add(new ClipState
                {
                    Clip = new ClipId((ushort)clips.IndexOf(authoring.Autoplay)),
                    Mask = MaskId.Full,
                    Wrap = authoring.Autoplay.isLooping ? Wrap.Loop : Wrap.Clamp,
                    Speed = 1f,
                    Weight = 1f,
                    Fade = 1f
                });

            var keptForSkins = new HashSet<Transform>();
            foreach (var skinAuth in skins)
                keptForSkins.Add(skinAuth.transform);
            var boneEntities = new NativeArray<Entity>(skeleton.Count, Allocator.Temp);
            for (var b = 0; b < skeleton.Count; b++)
                boneEntities[b] = GetEntity(skeleton[b], (cpu && !poseOnly) || keptForSkins.Contains(skeleton[b]) ? TransformUsageFlags.Dynamic : TransformUsageFlags.None);
            if (cpu)
                AddComponent<CpuEngine>(entity);
            if (cpu && !poseOnly)
            {
                var bones = AddBuffer<BoneEntity>(entity);
                foreach (var bone in boneEntities)
                    bones.Add(new BoneEntity { Value = bone });
                if (authoring.Inertialize)
                    AddBuffer<BoneTransition>(entity).Resize(boneEntities.Length, NativeArrayOptions.ClearMemory);
            }
            else if (!poseOnly && authoring.Inertialize)
            {
                AddBuffer<GpuBoneTransition>(entity).Resize(boneEntities.Length, NativeArrayOptions.ClearMemory);
                AddBuffer<RecentClipState>(entity);
                AddComponent<RecentFrames>(entity);
            }
            if (!poseOnly && authoring.Inertialize)
                AddBuffer<TransitionIntent>(entity);
            var baked = AddBuffer<BakedBone>(entity);
            for (var b = 0; b < boneEntities.Length; b++)
                baked.Add(new BakedBone { Value = boneEntities[b], NeedsPostTransform = NeedsPostTransform(ref rig.Value, nonuniform, b) });

            var bakedClips = new List<BlobAssetReference<Clip>>(clipAssets.Length);
            for (var i = 0; i < clipAssets.Length; i++)
                bakedClips.Add(clipAssets[i].Value);
            RigBuilder.MotionEnvelope(ref rig.Value, bakedClips, out var minDelta, out var maxDelta);
            RigBuilder.BoneMotionLimits(ref rig.Value, bakedClips, out var translationLimits, out var scaleLimits);
            var skinEntries = new List<BakedSkin>();
            for (var i = 0; i < skins.Count; i++)
            {
                var renderer = skins[i].transform;
                var meshFromRig = RigBuilder.MeshFromRig(root, renderer);
                var skinId = RigBuilder.SkinId(meshes[i], rigId, meshFromRig, skins[i].Bones, root);
                if (!TryGetBlobAssetReference(skinId, out BlobAssetReference<SkinBlob> skin))
                {
                    skin = RigBuilder.BuildSkin(root, skeleton, skins[i], meshes[i], skinId);
                    AddBlobAssetWithCustomHash(ref skin, skinId);
                }
                skinEntries.Add(new BakedSkin
                {
                    Renderer = GetEntity(skins[i], TransformUsageFlags.Dynamic),
                    Skin = skin,
                    RigFromMesh = poseOnly ? (float4x4)(root.worldToLocalMatrix * renderer.localToWorldMatrix) : default,
                    PoseOnly = poseOnly,
                    Bounds = RigBuilder.SkinBounds(RigBuilder.ExpandedBounds(skins[i].LocalBounds, meshFromRig, minDelta, maxDelta),
                        meshes[i], ref skin.Value, translationLimits, scaleLimits)
                });
            }
            var bakedSkins = AddBuffer<BakedSkin>(entity);
            foreach (var entry in skinEntries)
                bakedSkins.Add(entry);
        }

        internal static bool NeedsPostTransform(ref RigBlob rig, bool[] channels, int bone)
        {
            var source = Mirroring.Source(ref rig, bone);
            return channels[bone] || source >= 0 && channels[source];
        }

        internal static void RecordScaleChannels(ref Clip clip, bool[] channels)
        {
            for (var b = 0; b < channels.Length; b++)
            {
                var scale = clip.Reference[b].Scale;
                channels[b] |= scale.x != scale.y || scale.x != scale.z;
                for (var index = b; index < clip.Samples.Length && !channels[b]; index += channels.Length)
                {
                    scale = clip.Samples[index].Scale;
                    channels[b] = scale.x != scale.y || scale.x != scale.z;
                    if (index >= clip.Tangents.Length)
                        continue;
                    var tangent = clip.Tangents[index];
                    var before = new float3(tangent.ScaleIn);
                    var after = new float3(tangent.ScaleOut);
                    channels[b] |= before.x != before.y || before.x != before.z || after.x != after.y || after.x != after.z;
                }
            }
        }

        static bool Draws(Renderer renderer) =>
            renderer is not MeshRenderer || renderer.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh != null && filter.sharedMesh.vertexCount > 0;
    }

    [WorldSystemFilter(WorldSystemFilterFlags.BakingSystem)]
    [UpdateInGroup(typeof(BakingSystemGroup), OrderFirst = true)]
    internal partial class BoneBakingSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            var commands = new EntityCommandBuffer(Allocator.Temp);
            foreach (var (bones, bakedSkins, entity) in SystemAPI.Query<DynamicBuffer<BakedBone>, DynamicBuffer<BakedSkin>>().WithEntityAccess().WithOptions(EntityQueryOptions.IncludePrefab | EntityQueryOptions.IncludeDisabledEntities))
            {
                var kept = EntityManager.HasComponent<CpuEngine>(entity) && EntityManager.HasBuffer<BoneEntity>(entity);
                foreach (var bone in bones)
                {
                    if (!EntityManager.Exists(bone.Value))
                        continue;
                    if (kept)
                    {
                        commands.AddComponent<PoseDriven>(bone.Value);
                        continue;
                    }
                    var isSkinRenderer = false;
                    for (var i = 0; i < bakedSkins.Length; i++)
                        if (bakedSkins[i].Renderer == bone.Value)
                        {
                            isSkinRenderer = true;
                            break;
                        }
                    if (!isSkinRenderer)
                        commands.AddComponent<BakingOnlyEntity>(bone.Value);
                }
            }
            commands.Playback(EntityManager);
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.BakingSystem)]
    [UpdateInGroup(typeof(PostBakingSystemGroup))]
    internal partial class SkinBindingBakingSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            var commands = new EntityCommandBuffer(Allocator.Temp);
            var postTransforms = new HashSet<Entity>();
            foreach (var bones in SystemAPI.Query<DynamicBuffer<BakedBone>>().WithOptions(EntityQueryOptions.IncludePrefab | EntityQueryOptions.IncludeDisabledEntities))
                foreach (var bone in bones)
                    if (bone.NeedsPostTransform && EntityManager.Exists(bone.Value)
                        && !EntityManager.HasComponent<PostTransformMatrix>(bone.Value) && postTransforms.Add(bone.Value))
                        commands.AddComponent(bone.Value, new PostTransformMatrix { Value = float4x4.identity });
            foreach (var (skins, entity) in SystemAPI.Query<DynamicBuffer<BakedSkin>>().WithEntityAccess().WithOptions(EntityQueryOptions.IncludePrefab | EntityQueryOptions.IncludeDisabledEntities))
                foreach (var skin in skins)
                {
                    if (!EntityManager.Exists(skin.Renderer))
                        continue;
                    var reparent = skin.PoseOnly && HasStrippedParent(skin.Renderer, entity);
                    Bind(ref commands, skin.Renderer, skin, entity, reparent);
                    if (EntityManager.HasBuffer<AdditionalEntitiesBakingData>(skin.Renderer))
                        foreach (var additional in EntityManager.GetBuffer<AdditionalEntitiesBakingData>(skin.Renderer))
                        {
                            var reparentAdditional = reparent || (skin.PoseOnly && HasStrippedParent(additional.Value, entity));
                            Bind(ref commands, additional.Value, skin, entity, reparentAdditional);
                        }
                }
            commands.Playback(EntityManager);
        }

        bool HasStrippedParent(Entity renderer, Entity rig)
        {
            var entity = renderer;
            while (entity != rig && EntityManager.HasComponent<Parent>(entity))
            {
                entity = EntityManager.GetComponentData<Parent>(entity).Value;
                if (entity != rig && EntityManager.HasComponent<BakingOnlyEntity>(entity))
                    return true;
            }
            return false;
        }

        static void Reparent(ref EntityCommandBuffer commands, Entity renderer, Entity rig, float4x4 rigFromMesh)
        {
            commands.AddComponent(renderer, new Parent { Value = rig });
            commands.AddComponent(renderer, LocalTransform.FromPosition(rigFromMesh.c3.xyz));
            rigFromMesh.c3 = new float4(0f, 0f, 0f, 1f);
            commands.AddComponent(renderer, new PostTransformMatrix { Value = rigFromMesh });
        }

        void Bind(ref EntityCommandBuffer commands, Entity renderer, in BakedSkin skin, Entity rig, bool reparent)
        {
            if (!EntityManager.Exists(renderer))
                return;
            if (reparent)
                Reparent(ref commands, renderer, rig, skin.RigFromMesh);
            if (!EntityManager.HasComponent<MaterialMeshInfo>(renderer))
                return;
            commands.AddComponent(renderer, new Skin { Value = skin.Skin, Rig = rig });
            commands.AddComponent(renderer, new SkinBinding());
            if (EntityManager.HasComponent<RenderBounds>(renderer))
                commands.SetComponent(renderer, new RenderBounds { Value = skin.Bounds });
        }
    }
}
