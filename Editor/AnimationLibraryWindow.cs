using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace SA.Editor
{
    public class AnimationLibraryWindow : EditorWindow
    {
        const string ManifestPath = "Temp/sa/c08/_manifest.json";

        [Serializable]
        sealed class AuditSource
        {
            public GameObject Model;
            public List<AnimationClip> Clips = new List<AnimationClip>();
        }

        sealed class RigRow
        {
            public AuditSource Source;
            public string Avatar;
            public bool CanBake;
            public bool Approved;
        }

        [SerializeField] List<AuditSource> sources = new List<AuditSource>();
        List<RigRow> rows;
        string result;
        Vector2 scroll;

        [MenuItem("Tools/SA/Animation Library/Audit and Bake")]
        static void Open()
        {
            var window = GetWindow<AnimationLibraryWindow>();
            window.titleContent = new GUIContent("Animation Audit and Bake");
            window.Show();
        }

        void OnEnable()
        {
            if (sources.Count != 0)
                return;
            sources.Add(DefaultSource(CanonicalBakeExtract.Ual1Path, "Idle_Loop", "Walk_Loop", "Sprint_Loop", "Jump_Start"));
            sources.Add(DefaultSource(CanonicalBakeExtract.Ual2Path, "Idle_Rail_Loop", "Walk_Carry_Loop", "Zombie_Walk_Fwd_Loop", "NinjaJump_Start"));
        }

        static AuditSource DefaultSource(string path, params string[] takes)
        {
            var source = new AuditSource { Model = AssetDatabase.LoadAssetAtPath<GameObject>(path) };
            if (source.Model == null)
                return source;
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (asset is AnimationClip clip)
                    foreach (var take in takes)
                        if (clip.name == take || clip.name.EndsWith("|" + take, StringComparison.Ordinal))
                            source.Clips.Add(clip);
            return source;
        }

        void OnGUI()
        {
            var settings = new SerializedObject(this);
            var items = settings.FindProperty(nameof(sources));
            scroll = EditorGUILayout.BeginScrollView(scroll);
            for (var i = 0; i < items.arraySize; i++)
            {
                var source = items.GetArrayElementAtIndex(i);
                EditorGUILayout.PropertyField(source.FindPropertyRelative(nameof(AuditSource.Model)), new GUIContent("Character model"));
                if (source.FindPropertyRelative(nameof(AuditSource.Model)).objectReferenceValue == null)
                    EditorGUILayout.HelpBox("Assign a Humanoid model from the Project window.", MessageType.Info);
                EditorGUILayout.PropertyField(source.FindPropertyRelative(nameof(AuditSource.Clips)), new GUIContent("Clips"), true);
                if (rows != null && i < rows.Count)
                {
                    var row = rows[i];
                    EditorGUILayout.HelpBox(row.Avatar, row.CanBake ? MessageType.Info : MessageType.Warning);
                    using (new EditorGUI.DisabledScope(!row.CanBake))
                        row.Approved = EditorGUILayout.ToggleLeft("Approve for bake", row.Approved);
                }
                EditorGUILayout.Space();
            }
            EditorGUILayout.EndScrollView();
            if (settings.ApplyModifiedProperties())
            {
                rows = null;
                result = null;
            }
            if (GUILayout.Button("Audit"))
                Audit();
            using (new EditorGUI.DisabledScope(rows == null || !rows.Exists(row => row.Approved)))
                if (GUILayout.Button("Bake Approved"))
                    Bake();
            if (!string.IsNullOrEmpty(result))
                EditorGUILayout.HelpBox(result, MessageType.Info);
        }

        void Audit()
        {
            result = null;
            rows = new List<RigRow>(sources.Count);
            foreach (var source in sources)
            {
                var avatar = source.Model == null ? null : CanonicalBakeExtract.FindAvatar(AssetDatabase.GetAssetPath(source.Model));
                var clips = source.Clips.FindAll(clip => clip != null);
                var validAvatar = avatar != null && avatar.isHuman && avatar.isValid;
                var canBake = validAvatar && clips.Count > 0 && !clips.Exists(clip => !clip.isHumanMotion || clip.frameRate <= 0f);
                var message = source.Model == null ? "Assign a Humanoid model from the Project window."
                    : !validAvatar ? "Set the character model’s Rig to Humanoid and Apply."
                    : clips.Count == 0 ? "Assign Humanoid animation clips."
                    : !canBake ? "Use Humanoid animation clips with a positive import frame rate."
                    : $"Avatar '{avatar.name}' is Humanoid and valid. {clips.Count} clips ready.";
                rows.Add(new RigRow { Source = source, Avatar = message, CanBake = canBake, Approved = canBake });
            }
        }

        void Bake()
        {
            var approved = new List<(GameObject Model, List<AnimationClip> Clips)>();
            foreach (var row in rows)
                if (row.Approved)
                    approved.Add((row.Source.Model, row.Source.Clips));
            EditorUtility.DisplayProgressBar("SA: Baking approved animations", "Sampling the assigned clips", 0.5f);
            try
            {
                var wrote = CanonicalBakeExtract.Extract(approved);
                result = wrote > 0 ? $"Wrote {wrote} clips. Manifest at {ManifestPath}." : "No clips written. See the Console for details.";
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }
    }
}
