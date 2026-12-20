using System;
using SA;
using Unity.Entities;
using Unity.Mathematics;

public static class ShowcaseScript
{
    public const float CycleSeconds = 24f;

    public static void Apply(in DynamicBuffer<ClipAsset> clips, in DynamicBuffer<MaskAsset> masks, in ShowcaseActor actor, ref DynamicBuffer<ClipState> states, float seconds)
    {
        var speed = 3f - 3f * math.cos(seconds / CycleSeconds * math.PI * 2f);
        var clipAssets = clips.AsNativeArray().AsReadOnlySpan();
        Span<ClipId> locomotion = stackalloc ClipId[4];
        Span<float> thresholds = stackalloc float[4];
        var count = 0;
        AddIfFound(clipAssets, actor.Idle, 0f, locomotion, thresholds, ref count);
        AddIfFound(clipAssets, actor.Walk, 2f, locomotion, thresholds, ref count);
        AddIfFound(clipAssets, actor.Run, 4f, locomotion, thresholds, ref count);
        AddIfFound(clipAssets, actor.Sprint, 6f, locomotion, thresholds, ref count);
        if (count > 0)
        {
            Span<float> weights = stackalloc float[4];
            BlendSpace.Linear(thresholds.Slice(0, count), speed, weights.Slice(0, count));
            Playback.Blend(ref states, locomotion.Slice(0, count), weights.Slice(0, count), 0.2f, PlayOptions.Default);
        }
        else
            Playback.Stop(ref states, 0, 0.2f);

        var gesture = actor.Gesture == 0u ? ClipId.None : Names.Clip(clipAssets, actor.Gesture);
        if (!gesture.IsNone && seconds >= 8f && seconds < 14f)
        {
            var mask = Names.Mask(masks.AsNativeArray().AsReadOnlySpan(), actor.GestureMask);
            Playback.CrossFade(ref states, gesture, 0.3f, PlayOptions.Default.WithLayer(1).WithMode(ClipMode.Additive).WithMask(mask));
        }
        else
            Playback.Stop(ref states, 1, 0.3f);
    }

    static void AddIfFound(ReadOnlySpan<ClipAsset> clips, uint nameHash, float speed, Span<ClipId> locomotion, Span<float> thresholds, ref int count)
    {
        var clip = nameHash == 0u ? ClipId.None : Names.Clip(clips, nameHash);
        if (clip.IsNone)
            return;
        locomotion[count] = clip;
        thresholds[count] = speed;
        count++;
    }
}
