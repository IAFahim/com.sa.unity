using SA;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

public struct ShowcaseActor : IComponentData
{
    public uint Idle;
    public uint Walk;
    public uint Run;
    public uint Sprint;
    public uint Gesture;
    public uint GestureMask;
}

public class ShowcaseActorAuthoring : MonoBehaviour
{
    [Header("Locomotion: blended by a speed that swings 0 to 6 m/s and back every 24 s")]
    [Tooltip("Played at 0 m/s. Any clip this character's Rig Authoring plays. An empty slot is left out of the blend.")]
    public AnimationClip Idle;
    [Tooltip("Played at 2 m/s. An empty slot is left out of the blend.")]
    public AnimationClip Walk;
    [Tooltip("Played at 4 m/s. An empty slot is left out of the blend.")]
    public AnimationClip Run;
    [Tooltip("Played at 6 m/s. An empty slot is left out of the blend.")]
    public AnimationClip Sprint;

    [Header("Gesture: added on top from second 8 to 14")]
    [Tooltip("Played additively on layer 1. Empty: no gesture.")]
    public AnimationClip Gesture;
    [Tooltip("Limits the gesture to these bones. It must also be in Rig Authoring > Masks. Empty: the rig's own Upper Body mask, from the spine up.")]
    public AvatarMask GestureMask;
}

public class ShowcaseActorBaker : Baker<ShowcaseActorAuthoring>
{
    public override void Bake(ShowcaseActorAuthoring authoring)
    {
        var rig = GetComponent<RigAuthoring>();
        AddComponent(GetEntity(TransformUsageFlags.None), new ShowcaseActor
        {
            Idle = ClipName(rig, authoring.Idle),
            Walk = ClipName(rig, authoring.Walk),
            Run = ClipName(rig, authoring.Run),
            Sprint = ClipName(rig, authoring.Sprint),
            Gesture = ClipName(rig, authoring.Gesture),
            GestureMask = Hash(authoring.GestureMask != null ? authoring.GestureMask.name : "UpperBody")
        });
    }

    static uint ClipName(RigAuthoring rig, AnimationClip clip)
    {
        if (clip == null)
            return 0u;
        if (rig != null)
            foreach (var option in rig.ClipOptions)
                if (option.Clip == clip && !string.IsNullOrWhiteSpace(option.Name))
                    return Hash(option.Name);
        return Hash(clip.name);
    }

    static uint Hash(string name)
    {
        var text = new FixedString64Bytes();
        text.CopyFromTruncated(name);
        return Names.Hash(text);
    }
}
