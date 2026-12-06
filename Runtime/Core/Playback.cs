using System;
using SA.Animation;
using Unity.Entities;
using Unity.Mathematics;
using PortablePlayback = SA.Animation.Playback;
using PortableOptions = SA.Animation.PlayOptions;

namespace SA
{
    public static class Playback
    {
        public static float Finite(float value) => math.isfinite(value) ? value : 0f;

        public static void Play(ref DynamicBuffer<ClipState> states, ClipId clip, in PlayOptions options) =>
            CrossFade(ref states, clip, 0f, options);

        public static void CrossFade(ref DynamicBuffer<ClipState> states, ClipId clip, float seconds, in PlayOptions options)
        {
            Span<ClipId> clips = stackalloc ClipId[1];
            Span<float> weights = stackalloc float[1];
            clips[0] = clip;
            weights[0] = 1f;
            Converge(ref states, options.Layer, clips, weights, seconds, false, options);
        }

        public static void Blend(ref DynamicBuffer<ClipState> states, ReadOnlySpan<ClipId> clips, ReadOnlySpan<float> weights, float seconds, in PlayOptions options) =>
            Converge(ref states, options.Layer, clips, weights, seconds, true, options);

        public static void Stop(ref DynamicBuffer<ClipState> states, byte layer, float seconds) =>
            Converge(ref states, layer, default, default, seconds, false, PlayOptions.Default.WithLayer(layer));

        public static int Find(in DynamicBuffer<ClipState> states, byte layer, ClipId clip) =>
            PortablePlayback.Find<ClipState, ClipStateAccess>(states.AsNativeArray().AsReadOnlySpan(), layer, new ClipIndex(clip.Index));

        public static bool IsPlaying(in DynamicBuffer<ClipState> states, byte layer, ClipId clip)
        {
            var index = Find(states, layer, clip);
            return index >= 0 && states[index].FadeRate >= 0f;
        }

        public static float NormalizedTime(in DynamicBuffer<ClipState> states, byte layer, ClipId clip)
        {
            var index = Find(states, layer, clip);
            return index < 0 ? 0f : Sampling.Shape(states[index].Phase, states[index].Wrap);
        }

        public static bool HasFinished(in DynamicBuffer<ClipState> states, byte layer, ClipId clip)
        {
            var index = Find(states, layer, clip);
            if (index < 0)
                return true;
            var state = states[index];
            return state.Wrap == Wrap.Clamp && (state.Speed >= 0f ? state.Phase >= 1f : state.Phase <= 0f);
        }

        public static float Rate(ReadOnlySpan<ClipAsset> clips, in ClipState state)
        {
            if (state.Clip.Index >= clips.Length || !clips[state.Clip.Index].Value.IsCreated)
                return 0f;
            return PortablePlayback.PhaseRate(clips[state.Clip.Index].Value.Value.Duration, state.Speed);
        }

        public static float SyncedRate(ReadOnlySpan<ClipAsset> clips, ReadOnlySpan<ClipState> states, byte layer)
        {
            var synced = new SynchronizedRate(cycleWeighted: true);
            for (var i = 0; i < states.Length; i++)
            {
                var state = states[i];
                if (!state.Synced || state.Layer != layer)
                    continue;
                synced.Add(Rate(clips, state), math.max(0f, state.Weight * state.Fade));
            }
            return synced.Value();
        }

        public static void Step(ref DynamicBuffer<ClipState> states, ReadOnlySpan<ClipAsset> clips, float deltaTime)
        {
            var dt = Finite(deltaTime);
            var view = states.AsNativeArray().AsReadOnlySpan();
            Span<float> rates = stackalloc float[states.Length];
            for (var i = 0; i < view.Length; i++)
                rates[i] = view[i].Synced ? SyncedRate(clips, view, view[i].Layer) : Rate(clips, view[i]);
            for (var i = states.Length - 1; i >= 0; i--)
            {
                var state = states[i];
                state.Phase = Sampling.Wrapped(state.Phase + rates[i] * dt, state.Wrap);
                state.Fade = math.saturate(state.Fade + state.FadeRate * dt);
                if (PortablePlayback.FadedOut(state.Fade, state.FadeRate))
                    states.RemoveAt(i);
                else
                    states[i] = state;
            }
        }

        static void Converge(ref DynamicBuffer<ClipState> states, byte layer, ReadOnlySpan<ClipId> clips, ReadOnlySpan<float> weights, float seconds, bool synced, in PlayOptions options)
        {
            if (options.Mask.IsNone)
                return;
            var count = math.min(clips.Length, weights.Length);
            Span<bool> keep = stackalloc bool[states.Length + count];
            keep.Clear();
            var groupPhase = LayerConvergence.GroupPhase<ClipState, ClipStateAccess>(states.AsNativeArray().AsReadOnlySpan(), layer);
            var convergence = new LayerConvergence(ToPortable(options), groupPhase, seconds, synced, options.Mirror, grows: true);
            for (var i = 0; i < count; i++)
                if (convergence.Select<ClipState, ClipStateAccess>(states.AsNativeArray().AsSpan(), keep, new ClipIndex(clips[i].Index),
                    math.max(0f, Finite(weights[i])), true, out var appended))
                    states.Add(appended);

            var kept = convergence.Finish<ClipState, ClipStateAccess>(states.AsNativeArray().AsSpan(), keep);
            if (kept < states.Length)
                states.ResizeUninitialized(kept);
        }

        internal static PortableOptions ToPortable(in PlayOptions options) => new PortableOptions(options.Layer,
            (SA.Animation.ClipMode)options.Mode, new MaskIndex(options.Mask.Index), (SA.Animation.Wrap)options.Wrap, options.Speed, options.Restart);
    }
}
