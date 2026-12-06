using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace SA.Editor
{
    public static class AnimationDiscovery
    {
        public static Avatar ModelAvatar(GameObject root)
        {
            var paths = new HashSet<string>();
            foreach (var skin in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (skin.sharedMesh != null)
                    paths.Add(AssetDatabase.GetAssetPath(skin.sharedMesh));
            foreach (var mesh in root.GetComponentsInChildren<MeshFilter>(true))
                if (mesh.sharedMesh != null)
                    paths.Add(AssetDatabase.GetAssetPath(mesh.sharedMesh));
            foreach (var path in paths)
                if (!string.IsNullOrEmpty(path))
                    foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                        if (asset is Avatar avatar && avatar.isValid)
                            return avatar;
            return null;
        }

        public static List<AnimationClip> Clips(RigAuthoring rig)
        {
            var result = new List<AnimationClip>();
            var names = new HashSet<string>();
            foreach (var clip in rig.Clips)
                if (clip != null && !result.Contains(clip))
                {
                    result.Add(clip);
                    names.Add(clip.name);
                }
            Add(rig.Autoplay, result, names);
            if (rig.DiscoverClips)
            {
                foreach (var animator in rig.GetComponentsInChildren<Animator>(true))
                {
                    Load(animator.runtimeAnimatorController, result, names);
                    Load(animator.avatar, result, names);
                }
                Load(PrefabUtility.GetCorrespondingObjectFromOriginalSource(rig.gameObject), result, names);
                foreach (var mesh in rig.GetComponentsInChildren<MeshFilter>(true))
                    Load(mesh.sharedMesh, result, names);
                foreach (var skin in rig.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    Load(skin.sharedMesh, result, names);
            }
            foreach (var source in rig.AnimationLibraries)
                Load(source, result, names);
            var referenced = new List<AnimationClip>();
            foreach (var motion in rig.GetComponents<IMotionClips>())
                motion.CollectClips(referenced);
            foreach (var source in rig.GetComponents<IRigClipSource>())
                if (source is not IMotionClips)
                    source.CollectClips(referenced);
            foreach (var clip in referenced)
                Add(clip, result, names);
            return result;
        }

        internal static int MotionCount(RigAuthoring rig)
        {
            var count = 0;
            foreach (var motion in rig.GetComponents<IMotionClips>())
                if (motion is not IRigClipSource)
                    count++;
            return count;
        }

        public static HashSet<AnimationClip> FootIKClips(RigAuthoring rig)
        {
            var result = new HashSet<AnimationClip>();
            if (rig.DiscoverClips)
                foreach (var animator in rig.GetComponentsInChildren<Animator>(true))
                    FootIKClips(animator.runtimeAnimatorController, result);
            foreach (var source in rig.AnimationLibraries)
                if (source is RuntimeAnimatorController controller)
                    FootIKClips(controller, result);
                else if (source is GameObject model)
                    foreach (var animator in model.GetComponentsInChildren<Animator>(true))
                        FootIKClips(animator.runtimeAnimatorController, result);
            return result;
        }

        public static void FootIKClips(RuntimeAnimatorController source, HashSet<AnimationClip> result)
        {
            var overrides = new Dictionary<AnimationClip, AnimationClip>();
            var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
            for (var depth = 0; source is AnimatorOverrideController layered && depth < 16; depth++)
            {
                layered.GetOverrides(pairs);
                foreach (var pair in pairs)
                    if (pair.Key != null && pair.Value != null)
                        overrides.TryAdd(pair.Key, pair.Value);
                source = layered.runtimeAnimatorController;
            }
            if (source is not AnimatorController controller)
                return;
            var layers = controller.layers;
            foreach (var layer in layers)
            {
                var synced = layer.syncedLayerIndex >= 0 && layer.syncedLayerIndex < layers.Length;
                var machine = synced ? layers[layer.syncedLayerIndex].stateMachine : layer.stateMachine;
                FootIKStates(machine, synced ? layer : null, overrides, result);
            }
        }

        static void FootIKStates(AnimatorStateMachine machine, AnimatorControllerLayer synced, Dictionary<AnimationClip, AnimationClip> overrides, HashSet<AnimationClip> result)
        {
            if (machine == null)
                return;
            foreach (var child in machine.states)
                if (child.state != null && child.state.iKOnFeet)
                    FootIKMotion(synced != null ? synced.GetOverrideMotion(child.state) : child.state.motion, overrides, result);
            foreach (var child in machine.stateMachines)
                FootIKStates(child.stateMachine, synced, overrides, result);
        }

        static void FootIKMotion(UnityEngine.Motion motion, Dictionary<AnimationClip, AnimationClip> overrides, HashSet<AnimationClip> result)
        {
            if (motion is AnimationClip clip)
                result.Add(overrides.TryGetValue(clip, out var replaced) ? replaced : clip);
            else if (motion is BlendTree tree)
                foreach (var child in tree.children)
                    FootIKMotion(child.motion, overrides, result);
        }

        static void Add(AnimationClip clip, List<AnimationClip> result, HashSet<string> names)
        {
            if (clip != null && !clip.name.StartsWith("__preview__", StringComparison.Ordinal) && !result.Contains(clip))
                result.Add(clip);
        }

        public static string Name(RigAuthoring rig, AnimationClip clip, IReadOnlyList<AnimationClip> clips)
        {
            foreach (var option in rig.ClipOptions)
                if (option.Clip == clip && !string.IsNullOrWhiteSpace(option.Name))
                    return option.Name;
            AnimationClip first = null;
            foreach (var candidate in clips)
                if (candidate.name == clip.name)
                {
                    first = candidate;
                    break;
                }
            if (first == clip)
                return clip.name;
            var path = AssetDatabase.GetAssetPath(clip);
            var name = Labelled(clip, path);
            var shared = false;
            foreach (var candidate in clips)
            {
                if (candidate == clip)
                    break;
                if (candidate != first && candidate.name == clip.name && Labelled(candidate, AssetDatabase.GetAssetPath(candidate)) == name)
                {
                    shared = true;
                    break;
                }
            }
            if (!shared && name.Length <= 60)
                return name;
            return (name.Length > 50 ? name.Substring(0, 50) : name) + "_" + Identity(clip, path).ToString().Substring(0, 8);
        }

        static string Labelled(AnimationClip clip, string path) =>
            clip.name + "@" + (string.IsNullOrEmpty(path) ? clip.GetEntityId().GetHashCode().ToString() : Path.GetFileName(Path.GetDirectoryName(path)) + "/" + Path.GetFileNameWithoutExtension(path));

        static Hash128 Identity(AnimationClip clip, string path) =>
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(clip, out var guid, out long localId)
                ? Hash128.Compute(guid + ":" + localId)
                : Hash128.Compute(path + ":" + clip.GetEntityId().GetHashCode());

        static void Load(UnityEngine.Object source, List<AnimationClip> result, HashSet<string> names)
        {
            if (source == null)
                return;
            if (source is AnimationClip clip)
            {
                Add(clip, result, names);
                return;
            }
            else if (source is RuntimeAnimatorController controller)
            {
                foreach (var animation in controller.animationClips)
                    Add(animation, result, names);
                return;
            }
            else if (source is GameObject model)
            {
                foreach (var animator in model.GetComponentsInChildren<Animator>(true))
                {
                    Load(animator.runtimeAnimatorController, result, names);
                    Load(animator.avatar, result, names);
                }
                foreach (var skin in model.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    Load(skin.sharedMesh, result, names);
                foreach (var mesh in model.GetComponentsInChildren<MeshFilter>(true))
                    Load(mesh.sharedMesh, result, names);
            }
            var path = AssetDatabase.GetAssetPath(source);
            if (string.IsNullOrEmpty(path))
                return;
            if (AssetDatabase.IsValidFolder(path))
            {
                var paths = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var guid in AssetDatabase.FindAssets("t:AnimationClip", new[] { path }))
                    paths.Add(AssetDatabase.GUIDToAssetPath(guid));
                foreach (var child in paths)
                    LoadPath(child, result, names);
            }
            else
                LoadPath(path, result, names);
        }

        static void LoadPath(string path, List<AnimationClip> result, HashSet<string> names)
        {
            var clips = new List<AnimationClip>();
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (asset is AnimationClip clip)
                    clips.Add(clip);
            clips.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            foreach (var clip in clips)
                Add(clip, result, names);
        }
    }
}
