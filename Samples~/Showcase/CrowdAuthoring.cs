using Unity.Entities;
using UnityEngine;

public struct Crowd : IComponentData
{
    public Entity Prefab;
    public int Count;
    public float Spacing;
}

public struct CrowdMember : IComponentData { }

public class CrowdAuthoring : MonoBehaviour
{
    [Tooltip("The character to copy. It needs Rig Authoring and Showcase Actor Authoring, which say what each copy plays.")]
    public GameObject Prefab;
    [Tooltip("How many copies to spawn when Play starts.")]
    [Min(0)]
    public int Count;
    [Tooltip("Metres between neighbours on the grid.")]
    [Min(0f)]
    public float Spacing = 1.5f;
}

public class CrowdBaker : Baker<CrowdAuthoring>
{
    public override void Bake(CrowdAuthoring authoring)
    {
        if (authoring.Prefab == null || GetComponent<ShowcaseActorAuthoring>(authoring.Prefab) == null)
        {
            Debug.LogError($"Crowd '{authoring.name}': assign a Prefab that has Showcase Actor Authoring, which says what the crowd plays.", authoring);
            return;
        }
        AddComponent(GetEntity(TransformUsageFlags.None), new Crowd
        {
            Prefab = GetEntity(authoring.Prefab, TransformUsageFlags.Dynamic),
            Count = authoring.Count,
            Spacing = authoring.Spacing
        });
    }
}
