using System;
using System.IO;
using System.Linq;
using SA;
using SA.Editor;
using Unity.Scenes;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class ShowcaseBuilder
{
    public const string Menu = "Tools/SA/Build Showcase and Crowd";
    const string Models = "Packages/com.humanoid.clips/Models/";
    const string SceneFile = "Showcase.unity";
    const string CharactersSceneFile = "Showcase Characters.unity";
    const string PrefabFile = "Showcase Character.prefab";
    static readonly string[] Libraries = { "UAL1_Standard.fbx", "UAL2_Standard.fbx" };

    [MenuItem(Menu)]
    public static void BuildAndOpen()
    {
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            return;
        var scene = Build();
        if (EditorSceneManager.GetActiveScene().path != scene)
            EditorSceneManager.OpenScene(scene);
        Debug.Log($"SA: opened '{scene}'.");
    }

    public static string Build()
    {
        var folder = Folder();
        var scene = folder + "/" + SceneFile;
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(scene) != null)
            return scene;
        var prefab = CharacterAt(folder);

        var charactersScene = folder + "/" + CharactersSceneFile;
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(charactersScene) == null)
        {
            var objects = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var hero = (GameObject)PrefabUtility.InstantiatePrefab(prefab, objects);
            hero.name = "Showcase Hero";
            hero.transform.position = new Vector3(0f, 0f, 17f);
            hero.GetComponentInChildren<RigAuthoring>(true).Engine = Engine.Cpu;
            var crowd = new GameObject("Crowd");
            var spawner = crowd.AddComponent<CrowdAuthoring>();
            spawner.Prefab = prefab;
            spawner.Count = 100;
            spawner.Spacing = 1.5f;
            EditorSceneManager.SaveScene(objects, charactersScene);
        }

        var main = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        var camera = Camera.main;
        camera.transform.position = new Vector3(0f, 3f, 23f);
        camera.transform.LookAt(new Vector3(0f, 1f, 9f));
        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.name = "Ground";
        ground.transform.position = new Vector3(0f, 0f, 9f);
        ground.transform.localScale = new Vector3(3f, 1f, 3f);
        var host = new GameObject("Showcase Characters");
        var subScene = host.AddComponent<SubScene>();
        subScene.SceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(charactersScene);
        subScene.AutoLoadScene = true;
        EditorSceneManager.SaveScene(main, scene);
        AssetDatabase.SaveAssets();
        if (GraphicsSettings.currentRenderPipeline == null)
            Debug.LogWarning("This project uses the Built-in render pipeline, so the SubScene characters stay invisible. Use a Universal render pipeline project.");
        return scene;
    }

    static GameObject CharacterAt(string folder)
    {
        var path = folder + "/" + PrefabFile;
        var existing = AssetDatabase.LoadAssetAtPath<GameObject>(path);
        if (existing != null)
            return existing;
        var model = AssetDatabase.LoadAssetAtPath<GameObject>(Models + "Mannequin_F.fbx");
        var libraries = Libraries.Select(file => AssetDatabase.LoadAssetAtPath<GameObject>(Models + file)).ToArray();
        if (model == null || libraries.Any(library => library == null))
            throw new InvalidOperationException("The Showcase and Crowd sample needs the com.humanoid.clips package. Add it in the Package Manager, then build again.");
        if (File.Exists(path))
            throw new InvalidOperationException($"'{path}' is already in use. Move that file before building the Showcase.");

        var instance = (GameObject)PrefabUtility.InstantiatePrefab(model);
        try
        {
            PrefabUtility.UnpackPrefabInstance(instance, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            instance.name = "Showcase Character";
            var rig = CharacterSetup.Configure(instance);
            rig.AnimationLibraries.AddRange(libraries);
            rig.InPlace = true;
            var clips = AnimationDiscovery.Clips(rig).ToArray();
            var actor = rig.gameObject.AddComponent<ShowcaseActorAuthoring>();
            actor.Idle = RequiredClip(clips, "Idle_Loop");
            actor.Walk = RequiredClip(clips, "Walk_Loop");
            actor.Run = RequiredClip(clips, "Jog_Fwd_Loop");
            actor.Sprint = RequiredClip(clips, "Sprint_Loop");
            actor.Gesture = RequiredClip(clips, "Idle_Talking_Loop");
            rig.Autoplay = actor.Idle;
            var saved = PrefabUtility.SaveAsPrefabAsset(instance, path);
            if (saved == null)
                throw new InvalidOperationException($"Could not save the Showcase character prefab at '{path}'.");
            return saved;
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(instance);
        }
    }

    static AnimationClip RequiredClip(AnimationClip[] clips, string name) =>
        clips.FirstOrDefault(clip => clip.name == name)
        ?? throw new InvalidOperationException($"The Showcase needs the clip '{name}' from com.humanoid.clips. Add its model to Rig Authoring > Animation packs.");

    static string Folder()
    {
        foreach (var guid in AssetDatabase.FindAssets(nameof(ShowcaseBuilder) + " t:MonoScript"))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (Path.GetFileNameWithoutExtension(path) == nameof(ShowcaseBuilder))
                return Path.GetDirectoryName(Path.GetDirectoryName(path)).Replace(Path.DirectorySeparatorChar, '/');
        }
        throw new InvalidOperationException("Import the Showcase and Crowd sample first.");
    }
}
