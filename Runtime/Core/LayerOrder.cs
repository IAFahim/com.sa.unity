using System;
using Unity.Mathematics;

namespace SA
{
    internal static class LayerOrder
    {
        internal static void Of(ReadOnlySpan<ClipState> states, Span<int> order)
        {
            for (var i = 0; i < states.Length; i++)
            {
                var at = i;
                while (at > 0 && Before(states[i], states[order[at - 1]]))
                {
                    order[at] = order[at - 1];
                    at--;
                }
                order[at] = i;
            }
        }

        static bool Before(in ClipState a, in ClipState b)
        {
            if (a.Layer != b.Layer)
                return a.Layer < b.Layer;
            if (a.Mode != ClipMode.Override || b.Mode != ClipMode.Override)
                return a.Mode == ClipMode.Override;
            if (a.Clip.Index != b.Clip.Index)
                return a.Clip.Index < b.Clip.Index;
            if (a.Mask.Index != b.Mask.Index)
                return a.Mask.Index < b.Mask.Index;
            if (a.Mirror != b.Mirror)
                return !a.Mirror;
            if (a.Wrap != b.Wrap)
                return a.Wrap < b.Wrap;
            var aPhase = math.asuint(a.Phase);
            var bPhase = math.asuint(b.Phase);
            if (aPhase != bPhase)
                return aPhase < bPhase;
            return math.asuint(a.Weight * a.Fade) < math.asuint(b.Weight * b.Fade);
        }
    }
}
