using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace SA.Editor
{
    public static class CharacterSetup
    {
        [MenuItem("Tools/SA/Set Up Character")]
        static void MenuSetup() => SetUpSelection();

        public static void SetUpSelection(Action<GameObject> extra = null)
        {
            if (Selection.gameObjects.Length == 0)
            {
                Debug.LogWarning("SA: select a character in the Hierarchy or the Project window, then run Set Up Character again.");
                return;
            }
            foreach (var selected in Selection.gameObjects)
            {
                if (!EditorUtility.IsPersistent(selected))
                {
                    var configured = Configure(selected);
                    Report(configured, selected);
                    extra?.Invoke(configured.gameObject);
                    continue;
                }
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(selected);
                try
                {
                    var configured = Configure(instance);
                    extra?.Invoke(instance);
                    EnsureFolder("Assets/SA/Characters");
                    var path = AssetDatabase.GenerateUniqueAssetPath("Assets/SA/Characters/" + selected.name + " SA.prefab");
                    var saved = PrefabUtility.SaveAsPrefabAsset(instance, path);
                    Report(configured, saved, "Saved as " + path + ". Your original model was not changed.");
                    Selection.activeObject = saved;
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(instance);
                }
            }
        }

        public static RigAuthoring Configure(GameObject root)
        {
            var owner = root.GetComponentInParent<RigAuthoring>(true) ?? root.GetComponentInChildren<RigAuthoring>(true);
            if (owner != null)
                root = owner.gameObject;
            else
            {
                var animationRoot = root.GetComponentInParent<Animator>(true);
                if (animationRoot != null)
                    root = animationRoot.gameObject;
            }
            if (PrefabUtility.IsPartOfPrefabInstance(root))
            {
                var outer = PrefabUtility.GetNearestPrefabInstanceRoot(root);
                PrefabUtility.UnpackPrefabInstance(outer, PrefabUnpackMode.Completely, InteractionMode.UserAction);
            }
            Undo.RegisterFullObjectHierarchyUndo(root, "Set Up SA Character");
            var rig = root.GetComponent<RigAuthoring>();
            if (rig == null)
            {
                rig = Undo.AddComponent<RigAuthoring>(root);
                rig.InPlace = true;
            }
            var animator = root.GetComponentInChildren<Animator>(true);
            var initialClips = AnimationDiscovery.Clips(rig);
            var genericOnly = initialClips.Count > 0 && !initialClips.Exists(c => c.isHumanMotion);
            if (animator == null || animator.avatar == null)
            {
                var avatar = AnimationDiscovery.ModelAvatar(root);
                if (avatar != null && !(avatar.isHuman && genericOnly))
                {
                    if (animator == null)
                        animator = Undo.AddComponent<Animator>(root);
                    Undo.RecordObject(animator, "Discover Character Avatar");
                    animator.avatar = avatar;
                }
            }
            var clips = AnimationDiscovery.Clips(rig);
            SkinnedMeshConversion.Convert(root);
            foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>(true))
                if (renderer.TryGetComponent<SkinAuthoring>(out _))
                {
                    var materials = renderer.sharedMaterials;
                    for (var i = 0; i < materials.Length; i++)
                        materials[i] = SkinMaterial(materials[i]);
                    renderer.sharedMaterials = materials;
                }
            if (rig.Autoplay == null && clips.Count > 0)
                rig.Autoplay = clips.Find(c => c.name.IndexOf("idle", StringComparison.OrdinalIgnoreCase) >= 0) ?? clips[0];
            EditorUtility.SetDirty(rig);
            return rig;
        }

        public static string Describe(RigAuthoring rig)
        {
            var animator = rig.GetComponentInChildren<Animator>(true);
            var avatar = animator != null ? animator.avatar : null;
            var clips = AnimationDiscovery.Clips(rig);
            var skins = rig.GetComponentsInChildren<SkinAuthoring>(true).Length;
            var motions = rig.GetComponents<IMotionClips>().Length;
            var text = new System.Text.StringBuilder("SA: set up '" + rig.name + "'.");
            text.Append(avatar != null ? " Avatar '" + avatar.name + (avatar.isHuman ? "' (humanoid)." : "' (not humanoid: Leg IK then needs bones named like a humanoid).") : " NO AVATAR FOUND: Leg IK and retargeting need one. Assign it on the Animator.");
            text.Append(skins > 0 ? " " + skins + " skinned mesh" + (skins == 1 ? "" : "es") + " converted." : " NO SKINNED MESH converted: the character will be invisible. Check that the model has a Skinned Mesh Renderer.");
            text.Append(clips.Count > 0 ? " " + clips.Count + " clips found." : " NO CLIPS FOUND: drop a model, controller or folder into Animation packs.");
            if (rig.Autoplay != null)
                text.Append(" Starts with '" + rig.Autoplay.name + "'.");
            text.Append(motions == 0 ? " Next: add a motion with the Add buttons on Rig Authoring (Single, 1D, 2D or 8-way)." : " Motions: " + motions + ".");
            text.Append(rig.FootIK || rig.GetComponent<IFootIKSettings>() != null ? " Feet are planted." : " Tick Plant feet on ground to keep feet from sliding.");
            return text.ToString();
        }

        public static void Report(RigAuthoring rig, UnityEngine.Object context, string extra = null)
        {
            var text = Describe(rig) + (extra != null ? " " + extra : "");
            if (text.Contains("NO "))
                Debug.LogWarning(text, context);
            else
                Debug.Log(text, context);
        }

        public static Material SkinMaterial(Material source)
        {
            if (source == null || source.HasProperty("_SaSkin"))
                return source;
            return ConvertMaterial(source, false);
        }

        [MenuItem("Assets/Refresh SA Material from Source…", true)]
        static bool CanRefreshMaterial() =>
            Selection.activeObject is Material source && !source.HasProperty("_SaSkin")
            && AssetDatabase.LoadAssetAtPath<Material>(MaterialPath(source)) != null;

        [MenuItem("Assets/Refresh SA Material from Source…")]
        static void RefreshMaterial()
        {
            if (!(Selection.activeObject is Material source))
                return;
            var path = MaterialPath(source);
            var target = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (target == null || !EditorUtility.DisplayDialog("Refresh SA Material from Source",
                $"Replace the saved properties of '{target.name}' at '{path}' with properties from '{source.name}'?",
                "Refresh Material", "Cancel"))
                return;
            var refreshed = ConvertMaterial(source, true);
            if (refreshed == target)
                Debug.Log($"SA: refreshed '{target.name}' from '{source.name}'.", target);
        }

        static string MaterialPath(Material source)
        {
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string guid, out long localId);
            var key = string.IsNullOrEmpty(guid) ? source.GetEntityId().GetHashCode().ToString() : guid + "_" + localId;
            return "Assets/SA/Materials/" + key + ".mat";
        }

        static Material ConvertMaterial(Material source, bool refresh)
        {
            var path = MaterialPath(source);
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material != null && !refresh)
                return material;
            var graph = ShaderGraphSkinning.SkinnedShader(source.shader);
            var shader = graph != null ? graph : AssetDatabase.LoadAssetAtPath<Shader>("Packages/com.sa.unity/Runtime/Shaders/Skinned Lit.shader");
            if (shader == null)
                return source;
            var created = material == null;
            if (created)
                material = new Material(shader);
            else
                Undo.RecordObject(material, "Refresh SA Material from Source");
            material.shader = shader;
            material.name = source.name + " SA";
            if (graph != null)
                material.CopyPropertiesFromMaterial(source);
            else
                CopyLitProperties(source, material);
            material.enableInstancing = true;
            if (created)
            {
                EnsureFolder("Assets/SA/Materials");
                AssetDatabase.CreateAsset(material, path);
            }
            else
                EditorUtility.SetDirty(material);
            return material;
        }

        static void CopyLitProperties(Material source, Material target)
        {
            var textureProperty = source.HasProperty("_BaseMap") ? "_BaseMap" : "_MainTex";
            if (source.HasProperty(textureProperty))
            {
                target.SetTexture("_BaseMap", source.GetTexture(textureProperty));
                target.SetTextureScale("_BaseMap", source.GetTextureScale(textureProperty));
                target.SetTextureOffset("_BaseMap", source.GetTextureOffset(textureProperty));
            }
            target.SetColor("_BaseColor", source.HasProperty("_BaseColor") ? source.GetColor("_BaseColor") : source.HasProperty("_Color") ? source.GetColor("_Color") : Color.white);

            var specular = (source.HasProperty("_WorkflowMode") && source.GetFloat("_WorkflowMode") < 0.5f)
                || source.IsKeywordEnabled("_SPECULAR_SETUP")
                || (!source.HasProperty("_Metallic") && source.HasProperty("_SpecGlossMap"));
            target.SetFloat("_WorkflowMode", specular ? 0f : 1f);
            SetKeyword(target, "_SPECULAR_SETUP", specular);

            if (source.HasProperty("_Metallic"))
                target.SetFloat("_Metallic", source.GetFloat("_Metallic"));
            if (source.HasProperty("_SpecColor"))
                target.SetColor("_SpecColor", source.GetColor("_SpecColor"));

            var smoothness = source.HasProperty("_Smoothness") ? source.GetFloat("_Smoothness")
                : source.HasProperty("_Glossiness") ? source.GetFloat("_Glossiness")
                : source.HasProperty("_GlossMapScale") ? source.GetFloat("_GlossMapScale") : 0.5f;
            target.SetFloat("_Smoothness", smoothness);

            var channel = source.HasProperty("_SmoothnessTextureChannel") ? source.GetFloat("_SmoothnessTextureChannel") : 0f;
            target.SetFloat("_SmoothnessTextureChannel", channel);
            var albedoAlphaSmoothness = channel > 0.5f || source.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A");
            SetKeyword(target, "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A", albedoAlphaSmoothness);

            var specGlossMap = specular
                ? (source.HasProperty("_SpecGlossMap") ? source.GetTexture("_SpecGlossMap") : null)
                : (source.HasProperty("_MetallicGlossMap") ? source.GetTexture("_MetallicGlossMap") : null);
            target.SetTexture(specular ? "_SpecGlossMap" : "_MetallicGlossMap", specGlossMap);
            SetKeyword(target, "_METALLICSPECGLOSSMAP", specGlossMap != null);

            var bumpMap = source.HasProperty("_BumpMap") ? source.GetTexture("_BumpMap") : null;
            target.SetTexture("_BumpMap", bumpMap);
            if (source.HasProperty("_BumpScale"))
                target.SetFloat("_BumpScale", source.GetFloat("_BumpScale"));
            SetKeyword(target, "_NORMALMAP", bumpMap != null || source.IsKeywordEnabled("_NORMALMAP"));

            var parallaxMap = source.HasProperty("_ParallaxMap") ? source.GetTexture("_ParallaxMap") : null;
            target.SetTexture("_ParallaxMap", parallaxMap);
            if (source.HasProperty("_Parallax"))
                target.SetFloat("_Parallax", source.GetFloat("_Parallax"));
            SetKeyword(target, "_PARALLAXMAP", parallaxMap != null || source.IsKeywordEnabled("_PARALLAXMAP"));

            var occlusionMap = source.HasProperty("_OcclusionMap") ? source.GetTexture("_OcclusionMap") : null;
            target.SetTexture("_OcclusionMap", occlusionMap);
            if (source.HasProperty("_OcclusionStrength"))
                target.SetFloat("_OcclusionStrength", source.GetFloat("_OcclusionStrength"));
            SetKeyword(target, "_OCCLUSIONMAP", occlusionMap != null || source.IsKeywordEnabled("_OCCLUSIONMAP"));

            var emissionMap = source.HasProperty("_EmissionMap") ? source.GetTexture("_EmissionMap") : null;
            var emissionColor = source.HasProperty("_EmissionColor") ? source.GetColor("_EmissionColor") : Color.black;
            target.SetTexture("_EmissionMap", emissionMap);
            target.SetColor("_EmissionColor", emissionColor);
            var supportsEmissionKeyword = source.shader != null && source.shader.keywordSpace.FindKeyword("_EMISSION").isValid;
            var hasEmission = supportsEmissionKeyword
                ? source.IsKeywordEnabled("_EMISSION")
                : (source.IsKeywordEnabled("_EMISSION") || emissionMap != null || emissionColor.maxColorComponent > 0f);
            SetKeyword(target, "_EMISSION", hasEmission);
            target.globalIlluminationFlags = hasEmission
                ? (source.globalIlluminationFlags | MaterialGlobalIlluminationFlags.RealtimeDirectEmission)
                : (source.globalIlluminationFlags & ~MaterialGlobalIlluminationFlags.RealtimeDirectEmission);

            var detailMask = source.HasProperty("_DetailMask") ? source.GetTexture("_DetailMask") : null;
            var detailAlbedo = source.HasProperty("_DetailAlbedoMap") ? source.GetTexture("_DetailAlbedoMap") : null;
            var detailNormal = source.HasProperty("_DetailNormalMap") ? source.GetTexture("_DetailNormalMap") : null;
            target.SetTexture("_DetailMask", detailMask);
            target.SetTexture("_DetailAlbedoMap", detailAlbedo);
            if (source.HasProperty("_DetailAlbedoMap"))
            {
                target.SetTextureScale("_DetailAlbedoMap", source.GetTextureScale("_DetailAlbedoMap"));
                target.SetTextureOffset("_DetailAlbedoMap", source.GetTextureOffset("_DetailAlbedoMap"));
            }
            if (source.HasProperty("_DetailAlbedoMapScale"))
                target.SetFloat("_DetailAlbedoMapScale", source.GetFloat("_DetailAlbedoMapScale"));
            target.SetTexture("_DetailNormalMap", detailNormal);
            if (source.HasProperty("_DetailNormalMapScale"))
                target.SetFloat("_DetailNormalMapScale", source.GetFloat("_DetailNormalMapScale"));
            var hasDetail = detailAlbedo != null || detailNormal != null;
            SetKeyword(target, "_DETAIL_MULX2", source.IsKeywordEnabled("_DETAIL_MULX2") || (hasDetail && !source.IsKeywordEnabled("_DETAIL_SCALED")));
            SetKeyword(target, "_DETAIL_SCALED", source.IsKeywordEnabled("_DETAIL_SCALED"));

            var cull = source.HasProperty("_Cull") ? source.GetFloat("_Cull") : 2f;
            target.SetFloat("_Cull", cull);

            var specHighlights = !source.HasProperty("_SpecularHighlights") || source.GetFloat("_SpecularHighlights") > 0.5f;
            target.SetFloat("_SpecularHighlights", specHighlights ? 1f : 0f);
            SetKeyword(target, "_SPECULARHIGHLIGHTS_OFF", !specHighlights || source.IsKeywordEnabled("_SPECULARHIGHLIGHTS_OFF"));

            var envReflections = !source.HasProperty("_EnvironmentReflections") || source.GetFloat("_EnvironmentReflections") > 0.5f;
            target.SetFloat("_EnvironmentReflections", envReflections ? 1f : 0f);
            SetKeyword(target, "_ENVIRONMENTREFLECTIONS_OFF", !envReflections || source.IsKeywordEnabled("_ENVIRONMENTREFLECTIONS_OFF"));

            var receiveShadows = !source.HasProperty("_ReceiveShadows") || source.GetFloat("_ReceiveShadows") > 0.5f;
            target.SetFloat("_ReceiveShadows", receiveShadows ? 1f : 0f);
            SetKeyword(target, "_RECEIVE_SHADOWS_OFF", !receiveShadows || source.IsKeywordEnabled("_RECEIVE_SHADOWS_OFF"));

            var builtInMode = source.HasProperty("_Mode") ? Mathf.RoundToInt(source.GetFloat("_Mode")) : -1;
            var alphaClip = (source.HasProperty("_AlphaClip") && source.GetFloat("_AlphaClip") > 0.5f)
                || source.IsKeywordEnabled("_ALPHATEST_ON")
                || builtInMode == 1;
            var transparent = (source.HasProperty("_Surface") && source.GetFloat("_Surface") > 0.5f)
                || source.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT")
                || builtInMode == 2
                || builtInMode == 3;
            var cutoff = source.HasProperty("_Cutoff") ? source.GetFloat("_Cutoff") : 0.5f;
            var blend = source.HasProperty("_Blend") ? Mathf.RoundToInt(source.GetFloat("_Blend")) : (builtInMode == 3 ? 1 : 0);

            target.SetFloat("_AlphaClip", alphaClip ? 1f : 0f);
            target.SetFloat("_Cutoff", cutoff);
            target.SetFloat("_Surface", transparent ? 1f : 0f);
            target.SetFloat("_Blend", blend);
            SetKeyword(target, "_ALPHATEST_ON", alphaClip);
            SetKeyword(target, "_SURFACE_TYPE_TRANSPARENT", transparent);

            if (transparent)
            {
                target.SetOverrideTag("RenderType", "Transparent");
                target.SetFloat("_ZWrite", 0f);
                target.SetFloat("_AlphaToMask", 0f);
                target.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                if (blend == 1)
                {
                    target.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
                    target.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    target.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
                    target.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    SetKeyword(target, "_ALPHAPREMULTIPLY_ON", true);
                    SetKeyword(target, "_ALPHAMODULATE_ON", false);
                }
                else if (blend == 2)
                {
                    target.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
                    target.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);
                    target.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
                    target.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
                    SetKeyword(target, "_ALPHAPREMULTIPLY_ON", false);
                    SetKeyword(target, "_ALPHAMODULATE_ON", false);
                }
                else if (blend == 3)
                {
                    target.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.DstColor);
                    target.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.Zero);
                    target.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.Zero);
                    target.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
                    SetKeyword(target, "_ALPHAPREMULTIPLY_ON", false);
                    SetKeyword(target, "_ALPHAMODULATE_ON", true);
                }
                else
                {
                    target.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    target.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    target.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
                    target.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    SetKeyword(target, "_ALPHAPREMULTIPLY_ON", false);
                    SetKeyword(target, "_ALPHAMODULATE_ON", false);
                }
            }
            else
            {
                target.SetOverrideTag("RenderType", alphaClip ? "TransparentCutout" : "Opaque");
                target.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
                target.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.Zero);
                target.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
                target.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.Zero);
                target.SetFloat("_ZWrite", 1f);
                target.SetFloat("_AlphaToMask", source.HasProperty("_AlphaToMask") ? source.GetFloat("_AlphaToMask") : 0f);
                target.renderQueue = alphaClip ? (int)UnityEngine.Rendering.RenderQueue.AlphaTest : (int)UnityEngine.Rendering.RenderQueue.Geometry;
                SetKeyword(target, "_ALPHAPREMULTIPLY_ON", false);
                SetKeyword(target, "_ALPHAMODULATE_ON", false);
            }
        }

        static void SetKeyword(Material material, string keyword, bool enabled)
        {
            if (enabled)
                material.EnableKeyword(keyword);
            else
                material.DisableKeyword(keyword);
        }

        static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path))
                return;
            var parent = Path.GetDirectoryName(path).Replace('\\', '/');
            if (!AssetDatabase.IsValidFolder(parent))
                EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
