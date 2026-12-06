using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace SA.Editor
{
    public static class SkinnedMeshConversion
    {
        [MenuItem("Tools/SA/Convert Skinned Mesh Renderers")]
        static void ConvertSelection()
        {
            foreach (var selected in Selection.gameObjects)
            {
                var path = AssetDatabase.GetAssetPath(selected);
                if (string.IsNullOrEmpty(path))
                    Convert(selected);
                else
                    ConvertPrefab(path);
            }
        }

        public static int ConvertPrefab(string path)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null || !EditorUtility.DisplayDialog("Convert Skinned Mesh Renderers",
                $"Replace the skinned renderers in the saved prefab '{path}'?", "Convert Prefab", "Cancel"))
                return 0;
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                var converted = Convert(contents);
                if (converted > 0)
                    PrefabUtility.SaveAsPrefabAsset(contents, path);
                return converted;
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        public static int Convert(GameObject selected)
        {
            var rig = selected.GetComponentInParent<RigAuthoring>(true);
            if (rig == null)
                rig = selected.GetComponentInChildren<RigAuthoring>(true);
            if (rig == null)
            {
                Debug.LogError($"SA: {selected.name}: no RigAuthoring on the selection or its parents. Add RigAuthoring to the character root first.", selected);
                return 0;
            }
            foreach (var animator in rig.GetComponentsInChildren<Animator>(true))
            {
                if (animator.hasTransformHierarchy)
                    continue;
                Undo.RegisterFullObjectHierarchyUndo(animator.gameObject, "Deoptimize Transform Hierarchy");
                AnimatorUtility.DeoptimizeTransformHierarchy(animator.gameObject);
            }
            var groups = new Dictionary<LODGroup, LOD[]>();
            foreach (var group in rig.GetComponentsInParent<LODGroup>(true))
                groups[group] = group.GetLODs();
            foreach (var group in rig.GetComponentsInChildren<LODGroup>(true))
                groups[group] = group.GetLODs();
            var converted = 0;
            foreach (var smr in rig.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!RigBuilder.InRig(rig.transform, smr.transform))
                    continue;
                var target = smr.gameObject;
                var enabled = smr.enabled;
                var mesh = smr.sharedMesh;
                var materials = smr.sharedMaterials;
                var bones = smr.bones;
                if (bones == null || bones.Length == 0)
                    bones = new[] { target.transform };
                var bounds = MeshSpaceBounds(smr);
                var shadows = smr.shadowCastingMode;
                var receiveShadows = smr.receiveShadows;
                var layers = smr.renderingLayerMask;
                var probes = smr.lightProbeUsage;
                var reflections = smr.reflectionProbeUsage;
                var mappings = new List<(Renderer[] renderers, int index)>();
                foreach (var group in groups)
                    foreach (var lod in group.Value)
                        for (var i = 0; i < lod.renderers.Length; i++)
                            if (lod.renderers[i] == smr)
                                mappings.Add((lod.renderers, i));
                Undo.DestroyObjectImmediate(smr);
                if (!target.TryGetComponent(out MeshFilter filter))
                    filter = Undo.AddComponent<MeshFilter>(target);
                Undo.RecordObject(filter, "Convert Skinned Mesh Renderer");
                filter.sharedMesh = mesh;
                if (!target.TryGetComponent(out MeshRenderer renderer))
                    renderer = Undo.AddComponent<MeshRenderer>(target);
                Undo.RecordObject(renderer, "Convert Skinned Mesh Renderer");
                renderer.enabled = enabled;
                foreach (var mapping in mappings)
                    mapping.renderers[mapping.index] = renderer;
                renderer.sharedMaterials = materials;
                renderer.shadowCastingMode = shadows;
                renderer.receiveShadows = receiveShadows;
                renderer.renderingLayerMask = layers;
                renderer.lightProbeUsage = probes;
                renderer.reflectionProbeUsage = reflections;
                if (!target.TryGetComponent(out SkinAuthoring skin))
                    skin = Undo.AddComponent<SkinAuthoring>(target);
                Undo.RecordObject(skin, "Convert Skinned Mesh Renderer");
                skin.Rig = rig;
                skin.Bones = bones;
                skin.LocalBounds = bounds;
                EditorUtility.SetDirty(target);
                converted++;
            }
            if (converted > 0)
                foreach (var group in groups)
                {
                    Undo.RecordObject(group.Key, "Preserve Character LODs");
                    group.Key.SetLODs(group.Value);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(group.Key);
                }
            foreach (var mr in rig.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (mr.transform == rig.transform || !RigBuilder.InRig(rig.transform, mr.transform) || mr.TryGetComponent<SkinAuthoring>(out _))
                    continue;
                if (!mr.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null || filter.sharedMesh.vertexCount == 0)
                    continue;
                var skin = Undo.AddComponent<SkinAuthoring>(mr.gameObject);
                skin.Rig = rig;
                skin.Bones = new[] { mr.transform };
                var bounds = filter.sharedMesh.bounds;
                bounds.Expand(Mathf.Max(2f, Vector3.Distance(mr.transform.position, rig.transform.position) * 2f));
                skin.LocalBounds = bounds;
                EditorUtility.SetDirty(mr.gameObject);
                converted++;
            }
            return converted;
        }

        static Bounds MeshSpaceBounds(SkinnedMeshRenderer smr)
        {
            var local = smr.localBounds;
            if (smr.rootBone == null)
                return local;
            var toMesh = smr.transform.worldToLocalMatrix * smr.rootBone.localToWorldMatrix;
            var result = new Bounds(toMesh.MultiplyPoint3x4(local.center), Vector3.zero);
            for (var i = 0; i < 8; i++)
            {
                var corner = local.center + Vector3.Scale(local.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                result.Encapsulate(toMesh.MultiplyPoint3x4(corner));
            }
            return result;
        }
    }
}
