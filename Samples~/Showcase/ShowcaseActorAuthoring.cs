using Unity.Entities;
using UnityEngine;

public struct ShowcaseActor : IComponentData { }

public class ShowcaseActorAuthoring : MonoBehaviour { }

public class ShowcaseActorBaker : Baker<ShowcaseActorAuthoring>
{
    public override void Bake(ShowcaseActorAuthoring authoring) =>
        AddComponent<ShowcaseActor>(GetEntity(TransformUsageFlags.None));
}
