using System;
using SA.Motion.Inertialization;
using Unity.Entities;
using Unity.Mathematics;
using PortableTransition = SA.Animation.TransitionPlayback;
using PortableIntent = SA.Animation.TransitionIntent;

namespace SA
{
    public static class TransitionPlayback
    {
        public static RequestDecision PlaySynced(ref DynamicBuffer<ClipState> states, ref DynamicBuffer<TransitionIntent> intents, uint key, ClipId clip, float seconds, in PlayOptions options)
        {
            var phase = PortableTransition.DominantLoopPhase<ClipState, ClipStateAccess>(states.AsNativeArray().AsReadOnlySpan(), options.Layer);
            var decision = Play(ref states, ref intents, key, clip, seconds, options);
            if (PortableTransition.CarriesPhase(decision, Playback.ToPortable(options)))
            {
                var index = Playback.Find(states, options.Layer, clip);
                if (index >= 0)
                {
                    var state = states[index];
                    state.Phase = phase;
                    states[index] = state;
                }
            }
            return decision;
        }

        public static RequestDecision Play(ref DynamicBuffer<ClipState> states, ref DynamicBuffer<TransitionIntent> intents, uint key, ClipId clip, float seconds, in PlayOptions options)
        {
            Span<ClipId> clips = stackalloc ClipId[1];
            clips[0] = clip;
            var decision = Decide(ref intents, key, clips, seconds, options, false);
            if (decision != RequestDecision.Misuse)
                Playback.Play(ref states, clip, Started(decision, options));
            return decision;
        }

        public static RequestDecision Blend(ref DynamicBuffer<ClipState> states, ref DynamicBuffer<TransitionIntent> intents, uint key, ReadOnlySpan<ClipId> clips, ReadOnlySpan<float> weights, float seconds, in PlayOptions options)
        {
            if (clips.Length != weights.Length)
                return RequestDecision.Misuse;
            var decision = Decide(ref intents, key, clips, seconds, options, true);
            if (decision != RequestDecision.Misuse)
                Playback.Blend(ref states, clips, weights, 0f, Started(decision, options));
            return decision;
        }

        public static void Inertialize(ref DynamicBuffer<TransitionIntent> intents, float seconds)
        {
            var index = Find(intents, 0);
            var intent = index >= 0 ? intents[index] : new TransitionIntent();
            intent.Mask = MaskId.Full;
            intent.Seconds = math.max(0f, Playback.Finite(seconds));
            intent.Pending = true;
            Store(ref intents, index, intent);
        }

        public static int Find(in DynamicBuffer<TransitionIntent> intents, byte layer)
        {
            for (var i = 0; i < intents.Length; i++)
                if (intents[i].Layer == layer)
                    return i;
            return -1;
        }

        static PlayOptions Started(RequestDecision decision, in PlayOptions options) =>
            options.WithRestart(PortableTransition.Restarts(decision, options.Restart));

        static RequestDecision Decide(ref DynamicBuffer<TransitionIntent> intents, uint key, ReadOnlySpan<ClipId> clips, float seconds, in PlayOptions options, bool blend)
        {
            if (options.Mask.IsNone)
                return RequestDecision.Misuse;
            var index = Find(intents, options.Layer);
            var intent = index >= 0 ? intents[index] : new TransitionIntent { Layer = options.Layer };
            var request = new PortableIntent { Request = intent.Request };
            var membership = PortableTransition.CommandMembership(Inertial.Membership(clips, options), blend, (SA.Animation.Wrap)options.Wrap);
            var decision = PortableTransition.Request(ref request, key, membership,
                math.max(0f, Playback.Finite(seconds)), options.Restart);
            if (decision != RequestDecision.Start)
                return decision;
            intent.Request = request.Request;
            intent.Mask = options.Mask;
            intent.Seconds = request.Seconds;
            intent.Pending = true;
            Store(ref intents, index, intent);
            return decision;
        }

        static void Store(ref DynamicBuffer<TransitionIntent> intents, int index, in TransitionIntent intent)
        {
            if (index >= 0)
                intents[index] = intent;
            else
                intents.Add(intent);
        }
    }
}
