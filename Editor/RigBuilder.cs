using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

namespace SA.Editor
{
    internal static class RigBuilder
    {
        const float TangentStep = 5e-4f;
        const float JumpFloor = 1e-4f;
        const float KeyTolerance = 1e-5f;
        const float PlayedTolerance = 0.02f;
        const int MaxRateFactor = 4;
        const float MiddleRotationTolerance = 0.05f;
        const float MiddlePositionTolerance = 5e-4f;
        const float ModelRetryRotationTolerance = 0.9f;
        const float ModelRetryPositionTolerance = 0.009f;

        public static uint Hash(string name)
        {
            var text = new FixedString64Bytes();
            text.CopyFromTruncated(name);
            return Names.Hash(text);
        }

        public static float ResolveSampleRate(AnimationClip clip, float sampleRate) =>
            sampleRate > 0f && float.IsFinite(sampleRate)
                ? sampleRate
                : (clip != null && clip.frameRate > 0f && clip.frameRate <= 240f && float.IsFinite(clip.frameRate) ? clip.frameRate : 30f);

        public static int FrameCount(AnimationClip clip, float sampleRate)
        {
            sampleRate = ResolveSampleRate(clip, sampleRate);
            var intervals = clip.length * (double)sampleRate;
            var tolerance = Math.Min(0.05, Math.Max(1e-2, intervals * 1e-5));
            var frames = Math.Ceiling(intervals - tolerance) + 1;
            return frames >= 0 && frames <= int.MaxValue ? math.max(2, (int)frames) : 0;
        }

        internal readonly struct ClipBudget
        {
            const long MaxBytes = 256L * 1024 * 1024;
            const long BytesPerSample = 384;
            public readonly float Rate;
            readonly float initialRate;
            public readonly int Frames;
            public readonly int Bones;

            public ClipBudget(AnimationClip clip, float rate, int bones, float initialRate = 0f)
            {
                Rate = ResolveSampleRate(clip, rate);
                this.initialRate = initialRate > 0f ? initialRate : Rate;
                Frames = FrameCount(clip, Rate);
                Bones = bones;
            }

            public long Samples => (long)Frames * Bones;
            public bool Fits => Frames > 0 && Samples <= MaxBytes / BytesPerSample;

            public string Rejection(AnimationClip clip)
            {
                var limit = Frames == 0
                    ? FormattableString.Invariant($"clip '{clip.name}' ({clip.length:R} s) cannot represent the frame count at {Rate:R} Hz for {Bones} bones (maximum {int.MaxValue} frames).")
                    : FormattableString.Invariant($"clip '{clip.name}' ({clip.length:R} s) exceeds the sampling memory limit at {Rate:R} Hz: {Bones} bones, {Frames} frames, {Samples} samples, estimated {(decimal)Samples * BytesPerSample} bytes requested, {MaxBytes} bytes allowed.");
                if (initialRate < Rate)
                    return limit + FormattableString.Invariant($" Adaptive sampling started at {initialRate:R} Hz. Set Sample Rate on Rig Authoring to {initialRate:R} Hz to bake at that rate, or split the clip.");
                return limit + " Lower Sample Rate on Rig Authoring or split the clip.";
            }
        }

        internal static bool FitsClipBudget(AnimationClip clip, float sampleRate, int boneCount) =>
            new ClipBudget(clip, sampleRate, boneCount).Fits;

        public static BonePose Local(Transform t) => new BonePose { Position = t.localPosition, Rotation = t.localRotation, Scale = t.localScale };

        public static float3x4 Affine(Matrix4x4 m) =>
            new float3x4(new float3(m.m00, m.m10, m.m20), new float3(m.m01, m.m11, m.m21), new float3(m.m02, m.m12, m.m22), new float3(m.m03, m.m13, m.m23));

        public static List<Transform> Skeleton(Transform root, IReadOnlyList<AnimationClip> clips, IReadOnlyList<SkinAuthoring> skins, List<string> errors, IReadOnlyList<Transform> extraBones = null)
        {
            var required = new HashSet<Transform>();
            var skinHolders = new HashSet<Transform>();
            if (skins.Count == 0)
                foreach (var bone in root.GetComponentsInChildren<Transform>(true))
                    if (bone != root && InRig(root, bone))
                        required.Add(bone);
            foreach (var skin in skins)
            {
                skinHolders.Add(skin.transform);
                foreach (var bone in skin.Bones)
                    if (bone != null)
                        required.Add(bone);
            }
            if (clips != null)
                foreach (var clip in clips)
                {
                    if (clip == null)
                        continue;
                    foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                    {
                        if (binding.type != typeof(Transform) || string.IsNullOrEmpty(binding.path))
                            continue;
                        var animated = root.Find(binding.path);
                        if (animated != null && animated != root && InRig(root, animated))
                            required.Add(animated);
                    }
                }
            if (extraBones != null)
                foreach (var bone in extraBones)
                    if (bone != null)
                        required.Add(bone);
                    else
                        errors.Add("ExtraBones contains a missing transform.");
            var animator = RigAnimator(root);
            if (animator != null && animator.avatar != null && animator.avatar.isHuman)
                foreach (var human in HumanBones(root, errors))
                    required.Add(human);
            else
                foreach (var clip in clips)
                    if (clip.isHumanMotion)
                    {
                        errors.Add("a humanoid clip needs an Animator with a humanoid Avatar on the rig root.");
                        break;
                    }
            var closure = new HashSet<Transform>();
            foreach (var bone in required)
            {
                if (bone == root || !bone.IsChildOf(root))
                {
                    errors.Add($"bone '{bone.name}' is not below the rig root. Put RigAuthoring on a common parent of every bone.");
                    continue;
                }
                if (!InRig(root, bone))
                {
                    errors.Add($"bone '{bone.name}' belongs to a nested rig. Remove it from this rig's skin or extra bones.");
                    continue;
                }
                for (var t = bone; t != root; t = t.parent)
                    closure.Add(t);
            }
            var branches = new List<Transform>(closure);
            foreach (var bone in branches)
                if (bone.parent == root)
                    foreach (var descendant in bone.GetComponentsInChildren<Transform>(true))
                        if (descendant.childCount != 0 || !skinHolders.Contains(descendant))
                            closure.Add(descendant);
            var ordered = new List<Transform>(closure.Count);
            Collect(root, closure, ordered);
            return ordered;
        }

        internal static bool InRig(Transform root, Transform bone)
        {
            for (var t = bone; t != null; t = t.parent)
            {
                if (t == root)
                    return true;
                if (t.TryGetComponent<RigAuthoring>(out _))
                    return false;
            }
            return false;
        }

        internal static Animator RigAnimator(Transform root)
        {
            foreach (var animator in root.GetComponentsInChildren<Animator>(true))
                if (InRig(root, animator.transform))
                    return animator;
            return null;
        }

        static void Collect(Transform parent, HashSet<Transform> keep, List<Transform> into)
        {
            var children = new List<Transform>();
            for (var i = 0; i < parent.childCount; i++)
                if (keep.Contains(parent.GetChild(i)) && !parent.GetChild(i).TryGetComponent<RigAuthoring>(out _))
                    children.Add(parent.GetChild(i));
            children.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            foreach (var child in children)
            {
                into.Add(child);
                Collect(child, keep, into);
            }
        }

        static IEnumerable<Transform> HumanBones(Transform root, List<string> errors)
        {
            var animator = RigAnimator(root);
            if (animator == null || animator.avatar == null || !animator.avatar.isHuman)
            {
                errors.Add("a humanoid clip needs an Animator with a humanoid Avatar on the rig root.");
                yield break;
            }
            foreach (var human in animator.avatar.humanDescription.human)
            {
                var bone = Find(root, human.boneName);
                if (bone != null)
                    yield return bone;
            }
        }

        static Transform Find(Transform parent, string name)
        {
            if (parent.name == name)
                return parent;
            for (var i = 0; i < parent.childCount; i++)
            {
                var found = Find(parent.GetChild(i), name);
                if (found != null)
                    return found;
            }
            return null;
        }

        public static unsafe Hash128 RigId(Transform root, List<Transform> skeleton)
        {
            var hasher = new xxHash3.StreamingState(false);
            Feed(ref hasher, "SA.Skeleton.4");
            foreach (var mirror in MirrorTable(root, skeleton))
            {
                var entry = mirror;
                hasher.Update(&entry, sizeof(BoneMirror));
            }
            foreach (var bone in skeleton)
            {
                Feed(ref hasher, AnimationUtility.CalculateTransformPath(bone, root));
                var pose = Local(bone);
                hasher.Update(&pose, sizeof(BonePose));
            }
            return new Hash128(hasher.DigestHash128());
        }

        public static unsafe Hash128 ClipKey(Transform root, AnimationClip clip, float sampleRate, Hash128 rigId, bool inPlace = false, Transform motionBone = null, bool footIK = false)
        {
            var adaptive = !(sampleRate > 0f && float.IsFinite(sampleRate));
            sampleRate = ResolveSampleRate(clip, sampleRate);
            var hasher = new xxHash3.StreamingState(false);
            Feed(ref hasher, "SA.Clip.11");
            if (adaptive)
                Feed(ref hasher, "Adaptive.3");
            hasher.Update(&rigId, sizeof(Hash128));
            hasher.Update(&sampleRate, sizeof(float));
            var frames = clip != null ? FrameCount(clip, sampleRate) : 0;
            hasher.Update(&frames, sizeof(int));
            hasher.Update(&inPlace, sizeof(bool));
            if (inPlace)
            {
                Feed(ref hasher, "SA.InPlace.2");
                Feed(ref hasher, motionBone != null ? AnimationUtility.CalculateTransformPath(motionBone, root) : "auto");
            }
            FeedClip(ref hasher, clip);
            if (footIK && clip != null && clip.isHumanMotion)
                Feed(ref hasher, "SA.FootIK");
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            var referenceTime = settings.additiveReferencePoseTime;
            var hasReference = settings.hasAdditiveReferencePose;
            hasher.Update(&hasReference, sizeof(bool));
            hasher.Update(&referenceTime, sizeof(float));
            FeedClip(ref hasher, settings.additiveReferencePoseClip);
            var animator = RigAnimator(root);
            Feed(ref hasher, AssetKey(animator != null ? animator.avatar : null));
            if (clip.isHumanMotion || (settings.additiveReferencePoseClip != null && settings.additiveReferencePoseClip.isHumanMotion))
            {
                var scale = root.lossyScale;
                hasher.Update(&scale, sizeof(Vector3));
                var applyRootMotion = animator != null && animator.applyRootMotion;
                hasher.Update(&applyRootMotion, sizeof(bool));
            }
            return new Hash128(hasher.DigestHash128());
        }

        public static unsafe Hash128 MaskKey(AvatarMask mask, Hash128 rigId)
        {
            var hasher = new xxHash3.StreamingState(false);
            Feed(ref hasher, "SA.Mask.3");
            hasher.Update(&rigId, sizeof(Hash128));
            Feed(ref hasher, AssetKey(mask));
            if (mask != null)
                for (var i = 0; i < mask.transformCount; i++)
                {
                    Feed(ref hasher, mask.GetTransformPath(i));
                    var active = mask.GetTransformActive(i);
                    hasher.Update(&active, sizeof(bool));
                }
            return new Hash128(hasher.DigestHash128());
        }

        public static unsafe Hash128 SkinId(Mesh mesh, Hash128 rigId, float3x4 meshFromRig, Transform[] bones, Transform root)
        {
            var hasher = new xxHash3.StreamingState(false);
            Feed(ref hasher, "SA.Skin.2");
            Feed(ref hasher, AssetKey(mesh));
            hasher.Update(&rigId, sizeof(Hash128));
            hasher.Update(&meshFromRig, sizeof(float3x4));
            foreach (var bone in bones)
                Feed(ref hasher, bone != null ? AnimationUtility.CalculateTransformPath(bone, root) : "null");
            return new Hash128(hasher.DigestHash128());
        }

        static string AssetKey(UnityEngine.Object asset)
        {
            if (asset == null)
                return "null";
            var path = AssetDatabase.GetAssetPath(asset);
            if (!string.IsNullOrEmpty(path) && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long localId))
                return $"{guid}:{localId}:{asset.name}:{AssetDatabase.GetAssetDependencyHash(path)}";
            return asset is AnimationClip ? $"{asset.GetHashCode()}:{asset.name}" : $"{asset.GetHashCode()}:{asset.name}:{EditorJsonUtility.ToJson(asset)}";
        }

        static unsafe void FeedClip(ref xxHash3.StreamingState hasher, AnimationClip clip)
        {
            Feed(ref hasher, AssetKey(clip));
            if (clip == null)
                return;
            var metadata = new float4(clip.length, clip.frameRate, clip.legacy ? 1f : 0f, clip.isLooping ? 1f : 0f);
            hasher.Update(&metadata, sizeof(float4));
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            var timing = new float4(settings.startTime, settings.stopTime, settings.orientationOffsetY, settings.level);
            var cycle = settings.cycleOffset;
            var flags = (settings.loopTime ? 1 : 0) | (settings.loopBlend ? 2 : 0) | (settings.loopBlendOrientation ? 4 : 0)
                | (settings.loopBlendPositionY ? 8 : 0) | (settings.loopBlendPositionXZ ? 16 : 0) | (settings.keepOriginalOrientation ? 32 : 0)
                | (settings.keepOriginalPositionY ? 64 : 0) | (settings.keepOriginalPositionXZ ? 128 : 0) | (settings.heightFromFeet ? 256 : 0) | (settings.mirror ? 512 : 0);
            hasher.Update(&timing, sizeof(float4));
            hasher.Update(&cycle, sizeof(float));
            hasher.Update(&flags, sizeof(int));
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                Feed(ref hasher, binding.path);
                Feed(ref hasher, binding.propertyName);
                Feed(ref hasher, binding.type.FullName);
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                var wrap = new int2((int)curve.preWrapMode, (int)curve.postWrapMode);
                hasher.Update(&wrap, sizeof(int2));
                var keys = curve.keys;
                fixed (Keyframe* data = keys)
                    hasher.Update(data, keys.Length * sizeof(Keyframe));
            }
        }

        static unsafe void Feed(ref xxHash3.StreamingState hasher, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text + "\n");
            fixed (byte* data = bytes)
                hasher.Update(data, bytes.Length);
        }

        public static BlobAssetReference<RigBlob> BuildRig(List<Transform> skeleton, Hash128 id, Transform root = null)
        {
            using var builder = new BlobBuilder(Allocator.Temp);
            ref var rig = ref builder.ConstructRoot<RigBlob>();
            rig.Id = id;
            var parents = Parents(skeleton);
            var bones = builder.Allocate(ref rig.Bones, skeleton.Count);
            for (var i = 0; i < skeleton.Count; i++)
                bones[i] = new Bone { Parent = parents[i], Rest = Local(skeleton[i]), NameHash = Hash(skeleton[i].name) };
            var table = MirrorTable(root, skeleton);
            var mirror = builder.Allocate(ref rig.Mirror, table.Length);
            for (var i = 0; i < table.Length; i++)
                mirror[i] = table[i];
            return builder.CreateBlobAssetReference<RigBlob>(Allocator.Persistent);
        }

        static int[] Parents(List<Transform> skeleton)
        {
            var index = new Dictionary<Transform, int>(skeleton.Count);
            for (var i = 0; i < skeleton.Count; i++)
                index[skeleton[i]] = i;
            var parents = new int[skeleton.Count];
            for (var i = 0; i < skeleton.Count; i++)
                parents[i] = skeleton[i].parent != null && index.TryGetValue(skeleton[i].parent, out var parent) ? parent : -1;
            return parents;
        }

        public static BoneMirror[] MirrorTable(Transform root, List<Transform> skeleton)
        {
            var count = skeleton.Count;
            if (count == 0)
                return Array.Empty<BoneMirror>();
            root ??= skeleton[0].root;
            var parents = Parents(skeleton);
            var rests = new BonePose[count];
            var frames = new quaternion[count];
            var rootRotation = Quaternion.Inverse(root.rotation);
            for (var i = 0; i < count; i++)
            {
                rests[i] = Local(skeleton[i]);
                var parent = skeleton[i].parent;
                frames[i] = parents[i] < 0 && parent != null ? (quaternion)(rootRotation * parent.rotation) : quaternion.identity;
            }
            var partners = MirrorPairs.Find(root, skeleton, out var centre);
            var flat = new int[count];
            for (var i = 0; i < count; i++)
                flat[i] = partners[i] == i && !centre[i] ? FlatAxis(skeleton[i]) : -1;
            var table = new BoneMirror[count];
            Mirroring.Build(parents, rests, frames, partners, table, flat);
            return table;
        }

        static int FlatAxis(Transform bone)
        {
            var filter = bone.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null)
                return -1;
            var size = Vector3.Scale(filter.sharedMesh.bounds.size, bone.lossyScale);
            size = new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z));
            return size.x <= size.y && size.x <= size.z ? 0 : size.y <= size.z ? 1 : 2;
        }

        public static BlobAssetReference<Clip> BuildClip(Transform root, List<Transform> skeleton, AnimationClip clip, float sampleRate, Hash128 rigId, Hash128 id, bool inPlace = false, Transform motionBone = null, List<string> notes = null, bool footIK = false) =>
            BuildClipWithBudget(root, skeleton, clip, sampleRate, rigId, id, out _, inPlace, motionBone, notes, footIK);

        internal static BlobAssetReference<Clip> BuildClipWithBudget(Transform root, List<Transform> skeleton, AnimationClip clip, float sampleRate, Hash128 rigId, Hash128 id, out ClipBudget budget, bool inPlace = false, Transform motionBone = null, List<string> notes = null, bool footIK = false)
        {
            var adaptive = !(sampleRate > 0f && float.IsFinite(sampleRate));
            var rate = ResolveSampleRate(clip, sampleRate);
            for (var factor = 1; ; factor *= 2)
            {
                var attemptRate = rate * factor;
                budget = new ClipBudget(clip, attemptRate, skeleton.Count, rate);
                if (!budget.Fits)
                    return default;
                var attemptNotes = notes != null ? new List<string>() : null;
                var measure = adaptive && factor < MaxRateFactor;
                var baked = BuildClipAt(root, skeleton, clip, attemptRate, rigId, id, inPlace, motionBone, attemptNotes, footIK, measure, out var gap);
                if (!measure || gap <= 1f)
                {
                    if (attemptNotes != null)
                        notes.AddRange(attemptNotes);
                    return baked;
                }
                baked.Dispose();
            }
        }

        static BlobAssetReference<Clip> BuildClipAt(Transform root, List<Transform> skeleton, AnimationClip clip, float sampleRate, Hash128 rigId, Hash128 id, bool inPlace, Transform motionBone, List<string> notes, bool footIK, bool measure, out float gap)
        {
            gap = 0f;
            sampleRate = ResolveSampleRate(clip, sampleRate);
            using var builder = new BlobBuilder(Allocator.Temp);
            ref var target = ref builder.ConstructRoot<Clip>();
            target.Id = id;
            target.RigId = rigId;
            target.NameHash = Hash(clip.name);
            target.Duration = clip.length;
            target.FrameCount = FrameCount(clip, sampleRate);
            var frames = target.FrameCount;
            var boneCount = skeleton.Count;
            var poses = new BonePose[frames * boneCount];
            var curveOut = new float4?[poses.Length];
            var curveIn = new float4?[poses.Length];
            var middle = measure ? new BonePose[frames * boneCount] : null;
            var before = new BonePose[frames * boneCount];
            var after = new BonePose[frames * boneCount];
            var beforeHalf = new BonePose[frames * boneCount];
            var afterHalf = new BonePose[frames * boneCount];
            var referencePose = new BonePose[boneCount];
            var frameSeconds = clip.length / (frames - 1);
            var step = math.min(TangentStep, frameSeconds * 0.25f);
            var copy = UnityEngine.Object.Instantiate(root.gameObject);
            copy.hideFlags = HideFlags.HideAndDontSave;
            copy.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            try
            {
                var all = copy.GetComponentsInChildren<Transform>(true);
                var rest = new BonePose[all.Length];
                for (var i = 0; i < all.Length; i++)
                    rest[i] = Local(all[i]);
                var mapped = new Transform[boneCount];
                for (var b = 0; b < boneCount; b++)
                    mapped[b] = copy.transform.Find(AnimationUtility.CalculateTransformPath(skeleton[b], root));
                var animationRoot = RigAnimator(copy.transform);
                var sampleTarget = animationRoot != null ? animationRoot.gameObject : copy;
                var resting = new BonePose[boneCount];
                for (var b = 0; b < boneCount; b++)
                    resting[b] = Local(skeleton[b]);
                var moves = false;
                var up = copy.transform.up;
                var restHeight = Vector3.Dot(sampleTarget.transform.position, up);
                var restCopyWorldToLocal = copy.transform.worldToLocalMatrix;
                var restCopyRotationInv = math.inverse((quaternion)copy.transform.rotation);
                var top = new bool[boneCount];
                var restParentScale = new float3[boneCount];
                for (var b = 0; b < boneCount; b++)
                {
                    top[b] = mapped[b] != null && mapped[b].parent != null && skeleton.IndexOf(skeleton[b].parent) < 0;
                    if (top[b])
                        restParentScale[b] = mapped[b].parent.lossyScale;
                }
                var rotationCurves = RotationCurves.Find(clip, sampleTarget.transform, mapped, top);
                var carries = Carriers(clip, sampleTarget.transform, mapped, top);
                using var goals = footIK ? FootGoals.Create(animationRoot, clip) : null;

                void Capture(float time, BonePose[] output, int start)
                {
                    goals?.Evaluate(time);
                    Restore(all, rest);
                    clip.SampleAnimation(sampleTarget, time);
                    goals?.Apply();
                    var lift = Vector3.Dot(sampleTarget.transform.position, up) - restHeight;
                    for (var b = 0; b < boneCount; b++)
                    {
                        var pose = mapped[b] != null ? Local(mapped[b]) : Local(skeleton[b]);
                        if (top[b])
                        {
                            var grown = math.select((float3)mapped[b].parent.lossyScale / restParentScale[b], 1f, restParentScale[b] == 0f);
                            pose.Scale *= grown;
                            if (carries[b] && !inPlace)
                            {
                                var parentDelta = (float4x4)(restCopyWorldToLocal * mapped[b].parent.localToWorldMatrix);
                                pose.Position = math.transform(parentDelta, pose.Position);
                                pose.Rotation = math.normalize(math.mul(math.mul(restCopyRotationInv, (quaternion)mapped[b].parent.rotation), pose.Rotation));
                            }
                            else
                            {
                                if (carries[b])
                                    pose.Position += (float3)mapped[b].parent.InverseTransformVector(up * lift);
                                pose.Position *= grown;
                            }
                        }
                        output[start + b] = pose;
                    }
                }

                for (var f = 0; f < frames; f++)
                {
                    var time = clip.length * f / (frames - 1);
                    var start = f * boneCount;
                    Capture(time, poses, start);
                    for (var b = 0; b < boneCount; b++)
                    {
                        moves |= ClipCompatibility.Differs(poses[start + b], resting[b]);
                        if (f > 0 && math.dot(poses[start + b].Rotation.value, poses[start - boneCount + b].Rotation.value) < 0f)
                            poses[start + b].Rotation = new quaternion(-poses[start + b].Rotation.value);
                    }
                    if (step <= 0f)
                        continue;
                    for (var b = 0; b < boneCount; b++)
                    {
                        if (rotationCurves[b] == null)
                            continue;
                        var at = poses[start + b].Rotation.value;
                        if (f < frames - 1)
                            curveOut[start + b] = rotationCurves[b].Slope(at, time, step);
                        if (f > 0)
                            curveIn[start + b] = rotationCurves[b].Slope(at, time, -step);
                    }
                    if (f > 0)
                    {
                        Capture(time - step, before, start);
                        Capture(time - step * 0.5f, beforeHalf, start);
                    }
                    if (f < frames - 1)
                    {
                        Capture(time + step, after, start);
                        Capture(time + step * 0.5f, afterHalf, start);
                        if (middle != null)
                            Capture(time + frameSeconds * 0.5f, middle, start);
                    }
                }
                if (!moves && notes != null)
                    notes.Add(ClipCompatibility.NoMovement);
                var motion = MotionIndex(root, skeleton, motionBone);
                var parents = new int[boneCount];
                for (var b = 0; b < boneCount; b++)
                    parents[b] = skeleton.IndexOf(skeleton[b].parent);
                var carriers = inPlace && motion >= 0 ? TravelCarriers(poses, frames, boneCount, motion, parents) : Array.Empty<int>();
                var origin = carriers.Length > 0 ? ModelPosition(poses, 0, motion, parents) : float3.zero;
                if (carriers.Length > 0)
                {
                    for (var f = 0; f < frames; f++)
                    {
                        RemoveTravel(poses, f * boneCount, motion, carriers, parents, origin);
                        if (step <= 0f)
                            continue;
                        if (f > 0)
                        {
                            RemoveTravel(before, f * boneCount, motion, carriers, parents, origin);
                            RemoveTravel(beforeHalf, f * boneCount, motion, carriers, parents, origin);
                        }
                        if (f < frames - 1)
                        {
                            RemoveTravel(after, f * boneCount, motion, carriers, parents, origin);
                            RemoveTravel(afterHalf, f * boneCount, motion, carriers, parents, origin);
                            if (middle != null)
                                RemoveTravel(middle, f * boneCount, motion, carriers, parents, origin);
                        }
                    }
                }
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                if (settings.hasAdditiveReferencePose && settings.additiveReferencePoseClip != null)
                {
                    Restore(all, rest);
                    settings.additiveReferencePoseClip.SampleAnimation(sampleTarget, settings.additiveReferencePoseTime);
                    for (var b = 0; b < boneCount; b++)
                        referencePose[b] = mapped[b] != null ? Local(mapped[b]) : Local(skeleton[b]);
                    if (carriers.Length > 0)
                    {
                        var current = ModelPosition(referencePose, 0, motion, parents);
                        Restore(all, rest);
                        settings.additiveReferencePoseClip.SampleAnimation(sampleTarget, 0f);
                        var start = float3.zero;
                        for (var b = motion; b >= 0; b = parents[b])
                        {
                            var pose = mapped[b] != null ? Local(mapped[b]) : Local(skeleton[b]);
                            start = pose.Position + math.rotate(pose.Rotation, start * pose.Scale);
                        }
                        var delta = current - start;
                        delta.y = 0f;
                        foreach (var carrier in carriers)
                            Shift(referencePose, 0, carrier, parents, delta);
                    }
                }
                else
                    Array.Copy(poses, referencePose, boneCount);

                var samples = builder.Allocate(ref target.Samples, poses.Length);
                for (var i = 0; i < poses.Length; i++)
                    samples[i] = poses[i];
                var tangents = builder.Allocate(ref target.Tangents, poses.Length);
                var perFrame = step > 0f ? frameSeconds / step : 0f;
                for (var i = 0; i + boneCount < poses.Length; i++)
                {
                    tangents[i] = Tangent(poses[i], poses[i + boneCount], afterHalf[i], after[i], beforeHalf[i + boneCount], before[i + boneCount], perFrame);
                    if (curveOut[i] is float4 slopeOut && RotationCurves.Played(slopeOut, poses[i].Rotation, afterHalf[i].Rotation, after[i].Rotation, 1f))
                        tangents[i].RotationOut = new half4(slopeOut * perFrame);
                    if (curveIn[i + boneCount] is float4 slopeIn && RotationCurves.Played(slopeIn, poses[i + boneCount].Rotation, beforeHalf[i + boneCount].Rotation, before[i + boneCount].Rotation, -1f))
                        tangents[i].RotationIn = new half4(slopeIn * perFrame);
                }

                if (middle != null && step > 0f)
                {
                    var cuts = new bool[boneCount];
                    var modelCuts = new bool[boneCount];
                    var source = new BonePose[boneCount];
                    var expected = new float3x4[boneCount];
                    var actual = new float3x4[boneCount];
                    var expectedRotations = new quaternion[boneCount];
                    var actualRotations = new quaternion[boneCount];

                    float Score(BlobBuilderArray<BoneTangent> slopes, int start, float fraction, BonePose[] referencePoses, int referenceStart, bool midpoint)
                    {
                        var worst = 0f;
                        for (var b = 0; b < boneCount; b++)
                        {
                            var index = start + b;
                            ref var reference = ref referencePoses[referenceStart + b];
                            var played = PoseAlgebra.Hermite(poses[index], poses[index + boneCount], slopes[index], fraction);
                            if (midpoint && !cuts[b])
                                worst = math.max(worst, PoseGap(played, reference, MiddleRotationTolerance, MiddlePositionTolerance));
                            if (modelCuts[b])
                                continue;

                            var parent = parents[b];
                            expected[b] = PoseAlgebra.Affine(reference);
                            actual[b] = PoseAlgebra.Affine(played);
                            expectedRotations[b] = reference.Rotation;
                            actualRotations[b] = played.Rotation;
                            if (parent >= 0)
                            {
                                expected[b] = PoseAlgebra.Mul(expected[parent], expected[b]);
                                actual[b] = PoseAlgebra.Mul(actual[parent], actual[b]);
                                expectedRotations[b] = math.mul(expectedRotations[parent], expectedRotations[b]);
                                actualRotations[b] = math.mul(actualRotations[parent], actualRotations[b]);
                            }
                            worst = math.max(worst, math.max(
                                RotationGap(actualRotations[b], expectedRotations[b]) / ModelRetryRotationTolerance,
                                math.distance(actual[b].c3, expected[b].c3) / ModelRetryPositionTolerance));
                        }
                        return worst;
                    }

                    for (var f = 0; f < frames - 1 && gap <= 1f; f++)
                    {
                        var start = f * boneCount;
                        for (var b = 0; b < boneCount; b++)
                        {
                            var index = start + b;
                            var next = index + boneCount;
                            cuts[b] = Cut(poses[index], poses[next], afterHalf[index], after[index], beforeHalf[next], before[next]);
                            modelCuts[b] = cuts[b] || (parents[b] >= 0 && modelCuts[parents[b]]);
                        }
                        gap = math.max(gap, Score(tangents, start, 0.5f, middle, start, true));
                        for (var quarter = 1; quarter <= 3 && gap <= 1f; quarter += 2)
                        {
                            var fraction = quarter * 0.25f;
                            Capture(clip.length * (f + fraction) / (frames - 1), source, 0);
                            if (carriers.Length > 0)
                                RemoveTravel(source, 0, motion, carriers, parents, origin);
                            gap = math.max(gap, Score(tangents, start, fraction, source, 0, false));
                        }
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(copy);
            }
            var reference = builder.Allocate(ref target.Reference, boneCount);
            for (var b = 0; b < boneCount; b++)
                reference[b] = referencePose[b];
            return builder.CreateBlobAssetReference<Clip>(Allocator.Persistent);
        }

        static float PoseGap(in BonePose played, in BonePose reference, float rotationTolerance, float positionTolerance) =>
            math.max(RotationGap(played.Rotation, reference.Rotation) / rotationTolerance,
                math.distance(played.Position, reference.Position) / positionTolerance);

        static float RotationGap(quaternion played, quaternion reference)
        {
            var relative = math.mul(math.conjugate(played), reference).value;
            return math.degrees(2f * math.atan2(math.length(relative.xyz), math.abs(relative.w)));
        }

        public static BoneTangent Tangent(in BonePose a, in BonePose b, in BonePose afterHalfA, in BonePose afterA, in BonePose beforeHalfB, in BonePose beforeB, float perFrame)
        {
            var secant = BoneTangent.Secant(a, b);
            if (perFrame <= 0f)
                return secant;
            var secantOut = PoseAlgebra.Align(b.Rotation, a.Rotation).value - a.Rotation.value;
            var secantIn = b.Rotation.value - PoseAlgebra.Align(a.Rotation, b.Rotation).value;
            return new BoneTangent
            {
                PositionOut = new half3(Slope(afterHalfA.Position - a.Position, afterA.Position - a.Position, b.Position - a.Position, perFrame)),
                RotationOut = new half4(Slope(PoseAlgebra.Align(afterHalfA.Rotation, a.Rotation).value - a.Rotation.value, PoseAlgebra.Align(afterA.Rotation, a.Rotation).value - a.Rotation.value, secantOut, perFrame)),
                ScaleOut = new half3(Slope(afterHalfA.Scale - a.Scale, afterA.Scale - a.Scale, b.Scale - a.Scale, perFrame)),
                PositionIn = new half3(Slope(b.Position - beforeHalfB.Position, b.Position - beforeB.Position, b.Position - a.Position, perFrame)),
                RotationIn = new half4(Slope(b.Rotation.value - PoseAlgebra.Align(beforeHalfB.Rotation, b.Rotation).value, b.Rotation.value - PoseAlgebra.Align(beforeB.Rotation, b.Rotation).value, secantIn, perFrame)),
                ScaleIn = new half3(Slope(b.Scale - beforeHalfB.Scale, b.Scale - beforeB.Scale, b.Scale - a.Scale, perFrame))
            };
        }

        static bool Cut(in BonePose a, in BonePose b, in BonePose afterHalfA, in BonePose afterA, in BonePose beforeHalfB, in BonePose beforeB)
        {
            var rotationOut = PoseAlgebra.Align(afterA.Rotation, a.Rotation).value - a.Rotation.value;
            var rotationIn = b.Rotation.value - PoseAlgebra.Align(beforeB.Rotation, b.Rotation).value;
            return Jump(2f * (afterHalfA.Position - a.Position) - (afterA.Position - a.Position), afterA.Position - a.Position)
                || Jump(2f * (b.Position - beforeHalfB.Position) - (b.Position - beforeB.Position), b.Position - beforeB.Position)
                || Jump(2f * (afterHalfA.Scale - a.Scale) - (afterA.Scale - a.Scale), afterA.Scale - a.Scale)
                || Jump(2f * (b.Scale - beforeHalfB.Scale) - (b.Scale - beforeB.Scale), b.Scale - beforeB.Scale)
                || Jump(2f * (PoseAlgebra.Align(afterHalfA.Rotation, a.Rotation).value - a.Rotation.value) - rotationOut, rotationOut)
                || Jump(2f * (b.Rotation.value - PoseAlgebra.Align(beforeHalfB.Rotation, b.Rotation).value) - rotationIn, rotationIn);
        }

        static bool Jump(float3 residual, float3 full) => math.length(residual) > math.max(JumpFloor, 0.75f * math.length(full));
        static bool Jump(float4 residual, float4 full) => math.length(residual) > math.max(JumpFloor, 0.75f * math.length(full));

        static float3 Slope(float3 half, float3 full, float3 secant, float perFrame) =>
            Jump(2f * half - full, full) ? secant : (4f * half - full) * perFrame;

        static float4 Slope(float4 half, float4 full, float4 secant, float perFrame) =>
            Jump(2f * half - full, full) ? secant : (4f * half - full) * perFrame;

        sealed class RotationCurves
        {
            readonly AnimationCurve[] curves;
            readonly Keyframe[][] keys;

            RotationCurves(AnimationCurve[] curves)
            {
                this.curves = curves;
                keys = Array.ConvertAll(curves, curve => curve.keys);
            }

            public static RotationCurves[] Find(AnimationClip clip, Transform animationRoot, Transform[] mapped, bool[] top)
            {
                var found = new AnimationCurve[mapped.Length][];
                var bones = new Dictionary<string, int>();
                for (var b = 0; b < mapped.Length; b++)
                    if (mapped[b] != null && !top[b] && mapped[b].IsChildOf(animationRoot))
                        bones[AnimationUtility.CalculateTransformPath(mapped[b], animationRoot)] = b;
                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    if (binding.type != typeof(Transform) || !binding.propertyName.StartsWith("m_LocalRotation.") || !bones.TryGetValue(binding.path, out var bone))
                        continue;
                    var component = "xyzw".IndexOf(binding.propertyName[binding.propertyName.Length - 1]);
                    if (component < 0)
                        continue;
                    found[bone] ??= new AnimationCurve[4];
                    found[bone][component] = AnimationUtility.GetEditorCurve(clip, binding);
                }
                var result = new RotationCurves[mapped.Length];
                for (var b = 0; b < mapped.Length; b++)
                    if (found[b] != null && Array.IndexOf(found[b], null) < 0)
                        result[b] = new RotationCurves(found[b]);
                return result;
            }

            public float4? Slope(float4 at, float time, float step)
            {
                var low = math.min(time, time + step);
                var high = math.max(time, time + step);
                foreach (var list in keys)
                {
                    var j = KeyAtOrBefore(list, low + KeyTolerance);
                    if (j < 0 || j + 1 >= list.Length || list[j + 1].time < high - KeyTolerance)
                        return null;
                    if (float.IsInfinity(list[j].outTangent) || float.IsInfinity(list[j + 1].inTangent))
                        return null;
                }
                var origin = Raw(time);
                var length = math.length(origin);
                if (length < 1e-6f)
                    return null;
                var slope = (4f * (Raw(time + step * 0.5f) - origin) - (Raw(time + step) - origin)) * math.sign(step);
                return slope * (math.dot(origin, at) < 0f ? -1f : 1f) / length;
            }

            public static bool Played(float4 slope, quaternion at, quaternion half, quaternion full, float direction)
            {
                var origin = at.value;
                var sampled = direction * (4f * (PoseAlgebra.Align(half, at).value - origin) - (PoseAlgebra.Align(full, at).value - origin));
                var along = slope - math.dot(slope, origin) * origin;
                return math.length(along - sampled) <= PlayedTolerance * math.length(sampled) + 1e-6f;
            }

            float4 Raw(float time) => new float4(curves[0].Evaluate(time), curves[1].Evaluate(time), curves[2].Evaluate(time), curves[3].Evaluate(time));

            static int KeyAtOrBefore(Keyframe[] list, float time)
            {
                int low = 0, high = list.Length - 1, found = -1;
                while (low <= high)
                {
                    var mid = (low + high) >> 1;
                    if (list[mid].time <= time)
                    {
                        found = mid;
                        low = mid + 1;
                    }
                    else
                        high = mid - 1;
                }
                return found;
            }
        }

        static bool[] Carriers(AnimationClip clip, Transform animationRoot, Transform[] mapped, bool[] top)
        {
            var animator = animationRoot.GetComponent<Animator>();
            if (animator != null && animator.applyRootMotion)
                return top;
            var animated = new List<Transform>();
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (binding.type != typeof(Transform))
                    continue;
                if (binding.path.Length == 0)
                    return top;
                if (animationRoot.Find(binding.path) is { } bone)
                    animated.Add(bone);
            }
            if (clip.isHumanMotion && animator != null && animator.avatar != null && animator.avatar.isHuman)
                foreach (var human in animator.avatar.humanDescription.human)
                    if (Find(animationRoot, human.boneName) is { } bone)
                        animated.Add(bone);
            var carries = new bool[mapped.Length];
            for (var b = 0; b < mapped.Length; b++)
                if (top[b])
                    carries[b] = animated.Exists(bone => bone.IsChildOf(mapped[b]));
            return carries;
        }

        static int MotionIndex(Transform root, List<Transform> skeleton, Transform requested)
        {
            if (requested != null)
                return skeleton.IndexOf(requested);
            var animator = root.GetComponentInChildren<Animator>(true);
            if (animator != null && animator.avatar != null && animator.avatar.isHuman)
                foreach (var human in animator.avatar.humanDescription.human)
                    if (human.humanName == "Hips")
                        return skeleton.IndexOf(Find(root, human.boneName));
            for (var i = 0; i < skeleton.Count; i++)
            {
                var name = skeleton[i].name.ToLowerInvariant();
                if (name == "hip" || name == "hips" || name == "pelvis" || name.EndsWith(":hips"))
                    return i;
            }
            return skeleton.Count > 0 ? 0 : -1;
        }

        static int[] TravelCarriers(BonePose[] poses, int frames, int boneCount, int motion, int[] parents)
        {
            var ground = new float3[frames * boneCount];
            for (var f = 0; f < frames; f++)
                for (var b = 0; b < boneCount; b++)
                {
                    var position = ModelPosition(poses, f * boneCount, b, parents);
                    ground[f * boneCount + b] = new float3(position.x, 0f, position.z);
                }
            var moving = new bool[boneCount];
            for (var b = 0; b < boneCount; b++)
                for (var f = 1; f < frames && !moving[b]; f++)
                    moving[b] = ClipCompatibility.Turns(poses[f * boneCount + b], poses[b]) || ClipCompatibility.Shifts(ground[f * boneCount + b], ground[b]);
            var carriesMotion = new bool[boneCount];
            for (var b = motion; b >= 0; b = parents[b])
                carriesMotion[b] = true;
            var body = new List<int>();
            for (var b = 0; b < boneCount; b++)
            {
                var a = b;
                while (a >= 0 && a != motion)
                    a = parents[a];
                if (a == motion)
                    body.Add(b);
            }
            var carriers = new List<int>();
            for (var b = 0; b < boneCount; b++)
            {
                if (!moving[b])
                    continue;
                var topmost = true;
                for (var a = parents[b]; a >= 0 && topmost; a = parents[a])
                    topmost = !moving[a];
                if (topmost && (carriesMotion[b] || FollowsBody(ground, frames, boneCount, b, body)))
                    carriers.Add(b);
            }
            return carriers.ToArray();
        }

        static bool FollowsBody(float3[] ground, int frames, int boneCount, int helper, List<int> body)
        {
            var standingStill = Drift(ground, frames, boneCount, helper, -1);
            foreach (var part in body)
                if (Drift(ground, frames, boneCount, helper, part) < standingStill)
                    return true;
            return false;
        }

        static float Drift(float3[] ground, int frames, int boneCount, int helper, int part)
        {
            var largest = 0f;
            for (var f = 1; f < frames; f++)
            {
                var moved = ground[f * boneCount + helper] - ground[helper];
                if (part >= 0)
                    moved -= ground[f * boneCount + part] - ground[part];
                largest = math.max(largest, math.lengthsq(moved));
            }
            return largest;
        }

        static void RemoveTravel(BonePose[] poses, int start, int motion, int[] carriers, int[] parents, float3 origin)
        {
            var delta = ModelPosition(poses, start, motion, parents) - origin;
            delta.y = 0f;
            foreach (var carrier in carriers)
                Shift(poses, start, carrier, parents, delta);
        }

        static void Shift(BonePose[] poses, int start, int bone, int[] parents, float3 delta)
        {
            var chain = new List<int>();
            for (var b = parents[bone]; b >= 0; b = parents[b])
                chain.Add(b);
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                var pose = poses[start + chain[i]];
                delta = math.rotate(math.inverse(pose.Rotation), delta) / pose.Scale;
            }
            poses[start + bone].Position -= delta;
        }

        static float3 ModelPosition(BonePose[] poses, int start, int bone, int[] parents)
        {
            var position = float3.zero;
            for (var b = bone; b >= 0; b = parents[b])
            {
                var pose = poses[start + b];
                position = pose.Position + math.rotate(pose.Rotation, position * pose.Scale);
            }
            return position;
        }

        public static BlobAssetReference<BoneMask> BuildMask(Transform root, List<Transform> skeleton, AvatarMask mask, Hash128 rigId, Hash128 id)
        {
            using var builder = new BlobBuilder(Allocator.Temp);
            ref var target = ref builder.ConstructRoot<BoneMask>();
            target.Id = id;
            target.RigId = rigId;
            target.NameHash = mask != null ? Hash(mask.name) : 0;
            var weights = builder.Allocate(ref target.Weights, skeleton.Count);
            var active = new Dictionary<string, bool>();
            if (mask != null)
                for (var i = 0; i < mask.transformCount; i++)
                    active[mask.GetTransformPath(i)] = mask.GetTransformActive(i);
            for (var b = 0; b < skeleton.Count; b++)
                weights[b] = MaskWeight(root, skeleton[b], active);
            return builder.CreateBlobAssetReference<BoneMask>(Allocator.Persistent);
        }

        public static int UpperBody(Transform root, List<Transform> skeleton)
        {
            var animator = root.GetComponentInChildren<Animator>(true);
            if (animator != null && animator.avatar != null && animator.avatar.isHuman)
                foreach (var human in animator.avatar.humanDescription.human)
                    if (human.humanName == "Spine")
                        return skeleton.IndexOf(Find(root, human.boneName));
            for (var i = 0; i < skeleton.Count; i++)
            {
                var name = skeleton[i].name.ToLowerInvariant();
                if (name == "ribs" || name == "spine" || name.EndsWith(":spine") || name == "chest")
                    return i;
            }
            return -1;
        }

        public static BlobAssetReference<BoneMask> BuildUpperMask(List<Transform> skeleton, int upper, Hash128 rigId, Hash128 id)
        {
            using var builder = new BlobBuilder(Allocator.Temp);
            ref var mask = ref builder.ConstructRoot<BoneMask>();
            mask.Id = id;
            mask.RigId = rigId;
            mask.NameHash = Hash("UpperBody");
            var weights = builder.Allocate(ref mask.Weights, skeleton.Count);
            for (var b = 0; b < skeleton.Count; b++)
                weights[b] = b == upper || skeleton[b].IsChildOf(skeleton[upper]) ? 1f : 0f;
            return builder.CreateBlobAssetReference<BoneMask>(Allocator.Persistent);
        }

        public static float MaskWeight(Transform root, Transform bone, Dictionary<string, bool> active)
        {
            for (var t = bone; t != null; t = t.parent)
            {
                var path = t == root ? "" : AnimationUtility.CalculateTransformPath(t, root);
                if (active.TryGetValue(path, out var included))
                    return included ? 1f : 0f;
                if (t == root)
                    break;
            }
            return 1f;
        }

        static void Restore(Transform[] all, BonePose[] rest)
        {
            for (var i = 0; i < all.Length; i++)
            {
                all[i].localPosition = rest[i].Position;
                all[i].localRotation = rest[i].Rotation;
                all[i].localScale = rest[i].Scale;
            }
        }

        public static float3x4 MeshFromRig(Transform root, Transform mesh) =>
            Affine((root.worldToLocalMatrix * mesh.localToWorldMatrix).inverse);

        public static void ValidateSkin(SkinAuthoring skin, Mesh mesh, HashSet<Transform> skeleton, List<string> errors)
        {
            var name = skin.name;
            if (mesh == null)
            {
                errors.Add($"skin '{name}' has no mesh in its MeshFilter.");
                return;
            }
            var rigid = skin.Bones.Length == 1 && mesh.bindposes.Length == 0 && mesh.GetBonesPerVertex().Length == 0;
            if (rigid)
            {
                if (mesh.vertexCount == 0)
                    errors.Add($"mesh '{mesh.name}' on '{name}' has no vertices.");
            }
            else
            {
                if (mesh.GetBonesPerVertex().Length == 0)
                    errors.Add($"mesh '{mesh.name}' on '{name}' has no bone weights.");
                if (skin.Bones.Length != mesh.bindposes.Length)
                    errors.Add($"skin '{name}' has {skin.Bones.Length} bones but mesh '{mesh.name}' has {mesh.bindposes.Length} bindposes. Re-run Tools/SA/Convert Skinned Mesh Renderers.");
            }
            if (skin.Bones.Length > ushort.MaxValue)
                errors.Add($"skin '{name}' has more than {ushort.MaxValue} bones.");
            foreach (var bone in skin.Bones)
                if (bone == null || !skeleton.Contains(bone))
                    errors.Add($"skin '{name}' references a bone that is missing or outside the rig.");
            for (var i = 0; i < mesh.subMeshCount; i++)
                if (mesh.GetSubMesh(i).baseVertex != 0)
                    errors.Add($"mesh '{mesh.name}' submesh {i} has baseVertex {mesh.GetSubMesh(i).baseVertex}; SA skins by vertex index and needs 0.");
        }

        public static uint4 Pack(ReadOnlySpan<BoneWeight1> weights)
        {
            var count = math.min(4, weights.Length);
            var indices = uint4.zero;
            var amounts = float4.zero;
            for (var i = 0; i < count; i++)
            {
                indices[i] = (uint)weights[i].boneIndex;
                amounts[i] = math.max(0f, weights[i].weight);
            }
            var sum = math.csum(amounts);
            var quantized = sum > 0f ? (uint4)math.round(amounts / sum * 65535f) : new uint4(65535, 0, 0, 0);
            quantized.x += 65535u - math.csum(quantized);
            return new uint4(indices.x | indices.y << 16, indices.z | indices.w << 16, quantized.x | quantized.y << 16, quantized.z | quantized.w << 16);
        }

        public static BlobAssetReference<SkinBlob> BuildSkin(Transform root, List<Transform> skeleton, SkinAuthoring skin, Mesh mesh, Hash128 id)
        {
            var index = new Dictionary<Transform, int>(skeleton.Count);
            for (var i = 0; i < skeleton.Count; i++)
                index[skeleton[i]] = i;
            var builder = new BlobBuilder(Allocator.Temp);
            ref var blob = ref builder.ConstructRoot<SkinBlob>();
            blob.Id = id;
            blob.MeshFromRig = MeshFromRig(root, skin.transform);
            var bones = builder.Allocate(ref blob.Bones, skin.Bones.Length);
            var bindposes = builder.Allocate(ref blob.Bindposes, skin.Bones.Length);
            var meshBindposes = mesh.bindposes;
            for (var i = 0; i < skin.Bones.Length; i++)
            {
                bones[i] = index[skin.Bones[i]];
                bindposes[i] = meshBindposes.Length == 0 && skin.Bones.Length == 1
                    ? Affine(skin.Bones[0].worldToLocalMatrix * skin.transform.localToWorldMatrix)
                    : Affine(meshBindposes[i]);
            }
            var perVertex = mesh.GetBonesPerVertex();
            if (perVertex.Length == 0 && mesh.vertexCount > 0)
            {
                var influences = builder.Allocate(ref blob.Influences, mesh.vertexCount);
                for (var v = 0; v < mesh.vertexCount; v++)
                    influences[v] = new uint4(0u, 0u, 65535u, 0u);
            }
            else
            {
                var weights = mesh.GetAllBoneWeights();
                var influences = builder.Allocate(ref blob.Influences, perVertex.Length);
                var offset = 0;
                for (var v = 0; v < perVertex.Length; v++)
                {
                    influences[v] = Pack(weights.AsReadOnlySpan().Slice(offset, perVertex[v]));
                    offset += perVertex[v];
                }
            }
            var result = builder.CreateBlobAssetReference<SkinBlob>(Allocator.Persistent);
            builder.Dispose();
            return result;
        }

        public static void MotionEnvelope(ref RigBlob rig, List<BlobAssetReference<Clip>> clips, out float3 minDelta, out float3 maxDelta)
        {
            minDelta = float3.zero;
            maxDelta = float3.zero;
            var boneCount = rig.Bones.Length;
            if (boneCount == 0 || clips == null || clips.Count == 0)
                return;
            var restPos = new float3[boneCount];
            var restRot = new quaternion[boneCount];
            var restScale = new float3[boneCount];
            for (var b = 0; b < boneCount; b++)
            {
                var bone = rig.Bones[b];
                var p = bone.Parent;
                if (p < 0)
                {
                    restPos[b] = bone.Rest.Position;
                    restRot[b] = bone.Rest.Rotation;
                    restScale[b] = bone.Rest.Scale;
                }
                else
                {
                    restPos[b] = restPos[p] + math.rotate(restRot[p], bone.Rest.Position * restScale[p]);
                    restRot[b] = math.mul(restRot[p], bone.Rest.Rotation);
                    restScale[b] = restScale[p] * bone.Rest.Scale;
                }
            }
            var pos = new float3[boneCount];
            var rot = new quaternion[boneCount];
            var scale = new float3[boneCount];
            for (var c = 0; c < clips.Count; c++)
            {
                var clipRef = clips[c];
                if (!clipRef.IsCreated)
                    continue;
                ref var clip = ref clipRef.Value;
                var frames = clip.FrameCount;
                if (frames <= 0 || clip.Samples.Length < frames * boneCount)
                    continue;
                for (var f = 0; f < frames; f++)
                {
                    var offset = f * boneCount;
                    for (var b = 0; b < boneCount; b++)
                    {
                        var sample = clip.Samples[offset + b];
                        var p = rig.Bones[b].Parent;
                        if (p < 0)
                        {
                            pos[b] = sample.Position;
                            rot[b] = sample.Rotation;
                            scale[b] = sample.Scale;
                        }
                        else
                        {
                            pos[b] = pos[p] + math.rotate(rot[p], sample.Position * scale[p]);
                            rot[b] = math.mul(rot[p], sample.Rotation);
                            scale[b] = scale[p] * sample.Scale;
                        }
                        var delta = pos[b] - restPos[b];
                        minDelta = math.min(minDelta, delta);
                        maxDelta = math.max(maxDelta, delta);
                    }
                }
            }
        }

        internal static AABB SkinBounds(AABB bounds, Mesh mesh, ref SkinBlob skin, float[] translationLimits, float[] scaleLimits)
        {
            var radii = new float[skin.Bones.Length];
            if (mesh.isReadable)
            {
                var vertices = mesh.vertices;
                for (var v = 0; v < skin.Influences.Length && v < vertices.Length; v++)
                {
                    var packed = skin.Influences[v];
                    var indices = new uint4(packed.x & 65535u, packed.x >> 16, packed.y & 65535u, packed.y >> 16);
                    var weights = new uint4(packed.z & 65535u, packed.z >> 16, packed.w & 65535u, packed.w >> 16);
                    for (var i = 0; i < 4; i++)
                        if (weights[i] != 0u && indices[i] < (uint)radii.Length)
                        {
                            var bone = (int)indices[i];
                            radii[bone] = math.max(radii[bone], Distance(skin.Bindposes[bone], vertices[v]));
                        }
                }
            }
            else
            {
                var box = mesh.bounds;
                for (var b = 0; b < radii.Length; b++)
                    for (var i = 0; i < 8; i++)
                    {
                        var signs = new float3((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? -1f : 1f);
                        var corner = (float3)box.center + signs * (float3)box.extents;
                        radii[b] = math.max(radii[b], Distance(skin.Bindposes[b], corner));
                    }
            }
            var radius = 0f;
            for (var b = 0; b < radii.Length; b++)
            {
                var bone = skin.Bones[b];
                radius = math.max(radius, translationLimits[bone] + scaleLimits[bone] * radii[b]);
            }
            var frame = skin.MeshFromRig;
            var extents = new float3(
                math.length(new float3(frame.c0.x, frame.c1.x, frame.c2.x)),
                math.length(new float3(frame.c0.y, frame.c1.y, frame.c2.y)),
                math.length(new float3(frame.c0.z, frame.c1.z, frame.c2.z))) * radius;
            var lo = math.min(bounds.Center - bounds.Extents, frame.c3 - extents);
            var hi = math.max(bounds.Center + bounds.Extents, frame.c3 + extents);
            return new AABB { Center = (lo + hi) * 0.5f, Extents = (hi - lo) * 0.5f };
        }

        static float Distance(in float3x4 frame, float3 point) =>
            math.length(frame.c3 + frame.c0 * point.x + frame.c1 * point.y + frame.c2 * point.z);

        internal static void BoneMotionLimits(ref RigBlob rig, List<BlobAssetReference<Clip>> clips, out float[] translation, out float[] scale)
        {
            var count = rig.Bones.Length;
            translation = new float[count];
            scale = new float[count];
            for (var b = 0; b < count; b++)
                IncludePose(rig.Bones[b].Rest, ref translation[b], ref scale[b]);
            foreach (var clipReference in clips)
            {
                if (!clipReference.IsCreated)
                    continue;
                ref var clip = ref clipReference.Value;
                for (var b = 0; b < count; b++)
                {
                    IncludePose(clip.Reference[b], ref translation[b], ref scale[b]);
                    for (var i = b; i < clip.Samples.Length; i += count)
                    {
                        IncludePose(clip.Samples[i], ref translation[b], ref scale[b]);
                        if (i < clip.Tangents.Length && i + count < clip.Samples.Length)
                        {
                            var tangent = clip.Tangents[i];
                            translation[b] = math.max(translation[b], math.length(clip.Samples[i].Position + new float3(tangent.PositionOut) / 3f));
                            translation[b] = math.max(translation[b], math.length(clip.Samples[i + count].Position - new float3(tangent.PositionIn) / 3f));
                            scale[b] = math.max(scale[b], math.cmax(math.abs(clip.Samples[i].Scale + new float3(tangent.ScaleOut) / 3f)));
                            scale[b] = math.max(scale[b], math.cmax(math.abs(clip.Samples[i + count].Scale - new float3(tangent.ScaleIn) / 3f)));
                        }
                    }
                }
            }
            for (var b = 0; b < count; b++)
            {
                var parent = rig.Bones[b].Parent;
                if (parent < 0)
                    continue;
                translation[b] = translation[parent] + scale[parent] * translation[b];
                scale[b] *= scale[parent];
            }
        }

        static void IncludePose(in BonePose pose, ref float translation, ref float scale)
        {
            translation = math.max(translation, math.length(pose.Position));
            scale = math.max(scale, math.cmax(math.abs(pose.Scale)));
        }

        public static AABB ExpandedBounds(Bounds localBounds, float3x4 meshFromRig, float3 minDelta, float3 maxDelta)
        {
            var basis = new float3x3(meshFromRig.c0, meshFromRig.c1, meshFromRig.c2);
            var minMesh = float3.zero;
            var maxMesh = float3.zero;
            for (var i = 0; i < 8; i++)
            {
                var corner = new float3(
                    (i & 1) == 0 ? minDelta.x : maxDelta.x,
                    (i & 2) == 0 ? minDelta.y : maxDelta.y,
                    (i & 4) == 0 ? minDelta.z : maxDelta.z);
                var mapped = math.mul(basis, corner);
                minMesh = math.min(minMesh, mapped);
                maxMesh = math.max(maxMesh, mapped);
            }
            var lo = (float3)localBounds.min + minMesh;
            var hi = (float3)localBounds.max + maxMesh;
            return new AABB { Center = (lo + hi) * 0.5f, Extents = (hi - lo) * 0.5f };
        }
    }
}
