using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using HeadingClip = SA.Animation.ClipIndex;
using Select = SA.Animation.MotionSelect;
using Weigh = SA.Animation.MotionBlend;
using Rate = SA.Animation.PlayRate;
using Planar2 = SA.Motion.Numerics.Float2;

namespace SA
{
    public struct MotionRequest
    {
        public MotionKind Kind;
        public ClipId Clip;
        public int Selection;
        public bool Idle;
        public float Rate;
        public float Seconds;
        public Wrap Wrap;
        public bool Synced;
        public bool TimeDriven;
        public float Time;
        public bool Blended;
        public int Count;
    }

    public static class Motions
    {
        public const int MaxEntries = 64;
        public const int MaxBlendEntries = MaxEntries + 1;

        public static uint Key(MotionKind kind, ClipId clip) => math.hash(new uint2((uint)kind, clip.Index)) | 1u;

        public static float Matched(in MotionPlayback playback, float speed, float referenceSpeed) =>
            playback.Speed * (playback.MatchRate ? Rate.Match(speed, referenceSpeed, playback.MinRate, playback.MaxRate) : 1f);

        public static MotionRequest Single(in SingleMotion motion) => new MotionRequest
        {
            Kind = MotionKind.Single,
            Clip = motion.Clip,
            Rate = motion.Playback.Speed,
            Seconds = motion.Playback.TransitionSeconds,
            Wrap = motion.Wrap,
            TimeDriven = motion.TimeDriven,
            Time = motion.Time
        };

        public static MotionRequest Linear(in LinearMotion motion, ReadOnlySpan<LinearMotionClip> clips, int current)
        {
            Span<float> thresholds = stackalloc float[math.min(clips.Length, MaxEntries)];
            for (var i = 0; i < thresholds.Length; i++)
                thresholds[i] = clips[i].Threshold;
            var selection = Select.Linear(thresholds, motion.Value, current, motion.Hysteresis);
            if (selection < 0)
                return default;
            return Looping(MotionKind.Linear, clips[selection].Clip, selection, in motion.Playback, Matched(motion.Playback, math.abs(motion.Value), clips[selection].ReferenceSpeed));
        }

        public static MotionRequest Planar(in PlanarMotion motion, ReadOnlySpan<PlanarMotionClip> clips, int current)
        {
            Span<Planar2> points = stackalloc Planar2[math.min(clips.Length, MaxEntries)];
            for (var i = 0; i < points.Length; i++)
                points[i] = new Planar2(clips[i].Position.x, clips[i].Position.y);
            var selection = Select.Planar(points, new Planar2(motion.Value.x, motion.Value.y), current, motion.Hysteresis);
            if (selection < 0)
                return default;
            return Looping(MotionKind.Planar, clips[selection].Clip, selection, in motion.Playback, Matched(motion.Playback, math.length(motion.Value), clips[selection].ReferenceSpeed));
        }

        public static MotionRequest Directional(in DirectionalMotion motion, ReadOnlySpan<DirectionalMotionClip> clips, int current, bool wasIdle)
        {
            var speed = math.length(motion.Velocity);
            if (!motion.Idle.IsNone && Select.Idle(speed, wasIdle, motion.IdleSpeed, motion.SpeedHysteresis))
            {
                var idle = Looping(MotionKind.Directional, motion.Idle, -1, in motion.Playback, motion.Playback.Speed);
                idle.Idle = true;
                return idle;
            }
            Span<HeadingClip> headings = stackalloc HeadingClip[Select.Headings];
            for (var i = 0; i < Select.Headings; i++)
                headings[i] = i < clips.Length && !clips[i].Clip.IsNone ? new HeadingClip(clips[i].Clip.Index) : HeadingClip.None;
            var selection = Select.Directional(headings, new Planar2(motion.Velocity.x, motion.Velocity.y), wasIdle ? -1 : current, motion.AngleHysteresis);
            if (selection < 0)
                return default;
            return Looping(MotionKind.Directional, clips[selection].Clip, selection, in motion.Playback, Matched(motion.Playback, speed, clips[selection].ReferenceSpeed));
        }

        public static MotionRequest LinearBlend(in LinearMotion motion, ReadOnlySpan<LinearMotionClip> clips, Span<ClipId> ids, Span<float> weights)
        {
            var count = math.min(clips.Length, MaxEntries);
            Span<float> thresholds = stackalloc float[count];
            for (var i = 0; i < count; i++)
                thresholds[i] = clips[i].Threshold;
            Weigh.Linear(thresholds, motion.Value, weights.Slice(0, count));
            var reference = 0f;
            for (var i = 0; i < count; i++)
            {
                ids[i] = clips[i].Clip;
                reference += weights[i] * clips[i].ReferenceSpeed;
            }
            return Blended(MotionKind.Linear, ids, weights, count, ClipId.None, 0f, in motion.Playback, math.abs(motion.Value), reference);
        }

        public static MotionRequest PlanarBlend(in PlanarMotion motion, ReadOnlySpan<PlanarMotionClip> clips, Span<ClipId> ids, Span<float> weights)
        {
            var count = math.min(clips.Length, MaxEntries);
            Span<Planar2> points = stackalloc Planar2[count];
            for (var i = 0; i < count; i++)
                points[i] = new Planar2(clips[i].Position.x, clips[i].Position.y);
            Weigh.Planar(points, new Planar2(motion.Value.x, motion.Value.y), weights.Slice(0, count));
            var reference = 0f;
            for (var i = 0; i < count; i++)
            {
                ids[i] = clips[i].Clip;
                reference += weights[i] * clips[i].ReferenceSpeed;
            }
            return Blended(MotionKind.Planar, ids, weights, count, ClipId.None, 0f, in motion.Playback, math.length(motion.Value), reference);
        }

        public static MotionRequest DirectionalBlend(in DirectionalMotion motion, ReadOnlySpan<DirectionalMotionClip> clips, Span<ClipId> ids, Span<float> weights)
        {
            Span<HeadingClip> headings = stackalloc HeadingClip[Select.Headings];
            Span<float> speeds = stackalloc float[Select.Headings];
            for (var i = 0; i < Select.Headings; i++)
            {
                var present = i < clips.Length && !clips[i].Clip.IsNone;
                headings[i] = present ? new HeadingClip(clips[i].Clip.Index) : HeadingClip.None;
                speeds[i] = present ? clips[i].ReferenceSpeed : 0f;
                ids[i] = present ? clips[i].Clip : ClipId.None;
            }
            Weigh.Directional(headings, speeds, !motion.Idle.IsNone, new Planar2(motion.Velocity.x, motion.Velocity.y), weights.Slice(0, Select.Headings), out var idle);
            var reference = 0f;
            for (var i = 0; i < Select.Headings; i++)
                reference += weights[i] * speeds[i];
            ids[Select.Headings] = motion.Idle;
            weights[Select.Headings] = idle;
            return Blended(MotionKind.Directional, ids, weights, Select.Headings, motion.Idle, idle, in motion.Playback, math.length(motion.Velocity), reference);
        }

        static MotionRequest Blended(MotionKind kind, ReadOnlySpan<ClipId> ids, ReadOnlySpan<float> weights, int count, ClipId idle, float idleWeight, in MotionPlayback playback, float speed, float reference)
        {
            var selection = -1;
            var strongest = idle.IsNone ? -1f : idleWeight;
            for (var i = 0; i < count; i++)
                if (!ids[i].IsNone && weights[i] > strongest)
                {
                    selection = i;
                    strongest = weights[i];
                }
            var clip = selection >= 0 ? ids[selection] : idle;
            if (clip.IsNone)
                return default;
            return new MotionRequest
            {
                Kind = kind,
                Clip = clip,
                Selection = selection,
                Idle = !idle.IsNone && idleWeight > 0.5f,
                Rate = Matched(playback, speed, reference),
                Seconds = playback.TransitionSeconds,
                Wrap = Wrap.Loop,
                Synced = true,
                Blended = true,
                Count = idle.IsNone ? count : count + 1
            };
        }

        public static uint BlendKey(MotionKind kind, ReadOnlySpan<ClipId> ids, in PlayOptions options) =>
            math.hash(new uint2((uint)kind, Inertial.Membership(ids, options))) | 1u;

        public static void ApplyBlend(ref DynamicBuffer<ClipState> states, ref DynamicBuffer<TransitionIntent> intents, bool inertialized, bool entering, ReadOnlySpan<ClipId> ids, ReadOnlySpan<float> weights, in MotionRequest request)
        {
            var options = PlayOptions.Default.WithWrap(Wrap.Loop).WithSpeed(request.Rate);
            var carried = -1f;
            var phase = 0f;
            if (entering)
                foreach (var state in states)
                    if (state.Layer == options.Layer && state.Wrap == Wrap.Loop && state.Weight * state.Fade > carried)
                    {
                        carried = state.Weight * state.Fade;
                        phase = state.Phase;
                    }
            if (inertialized)
                TransitionPlayback.Blend(ref states, ref intents, BlendKey(request.Kind, ids, options), ids, weights, request.Seconds, options);
            else
                Playback.Blend(ref states, ids, weights, request.Seconds, options);
            if (carried < 0f)
                return;
            for (var i = 0; i < states.Length; i++)
            {
                var state = states[i];
                if (state.Layer != options.Layer || !state.Synced || state.FadeRate < 0f)
                    continue;
                state.Phase = phase;
                states[i] = state;
            }
        }

        static MotionRequest Looping(MotionKind kind, ClipId clip, int selection, in MotionPlayback playback, float rate) => new MotionRequest
        {
            Kind = kind,
            Clip = clip,
            Selection = selection,
            Rate = rate,
            Seconds = playback.TransitionSeconds,
            Wrap = Wrap.Loop,
            Synced = true
        };

        public static void Apply(ref DynamicBuffer<ClipState> states, ReadOnlySpan<ClipAsset> clips, ref DynamicBuffer<TransitionIntent> intents, bool inertialized, in MotionRequest request)
        {
            var options = PlayOptions.Default.WithWrap(request.Wrap).WithSpeed(request.TimeDriven ? 0f : request.Rate);
            var key = Key(request.Kind, request.Clip);
            if (!inertialized)
                Playback.CrossFade(ref states, request.Clip, request.Seconds, options);
            else if (request.Synced)
                TransitionPlayback.PlaySynced(ref states, ref intents, key, request.Clip, request.Seconds, options);
            else
                TransitionPlayback.Play(ref states, ref intents, key, request.Clip, request.Seconds, options);
            if (request.TimeDriven)
                Seek(ref states, clips, request.Clip, request.Time);
        }

        public static void Seek(ref DynamicBuffer<ClipState> states, ReadOnlySpan<ClipAsset> clips, ClipId clip, float seconds)
        {
            var index = Playback.Find(states, 0, clip);
            if (index < 0 || clip.Index >= clips.Length || !clips[clip.Index].Value.IsCreated)
                return;
            var duration = clips[clip.Index].Value.Value.Duration;
            var state = states[index];
            state.Phase = Sampling.Wrapped(duration > 0f ? Playback.Finite(seconds) / duration : 0f, state.Wrap);
            states[index] = state;
        }
    }

    [UpdateInGroup(typeof(AnimationSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(PlaybackSystem))]
    [RequireMatchingQueriesForUpdate]
    public partial struct MotionSystem : ISystem
    {
        [BurstCompile]
        public void OnUpdate(ref SystemState state) =>
            state.Dependency = new DriveJob
            {
                Singles = SystemAPI.GetComponentLookup<SingleMotion>(true),
                Linears = SystemAPI.GetComponentLookup<LinearMotion>(true),
                LinearClips = SystemAPI.GetBufferLookup<LinearMotionClip>(true),
                Planars = SystemAPI.GetComponentLookup<PlanarMotion>(true),
                PlanarClips = SystemAPI.GetBufferLookup<PlanarMotionClip>(true),
                Directionals = SystemAPI.GetComponentLookup<DirectionalMotion>(true),
                DirectionalClips = SystemAPI.GetBufferLookup<DirectionalMotionClip>(true),
                Intents = SystemAPI.GetBufferLookup<TransitionIntent>()
            }.ScheduleParallel(state.Dependency);

        [BurstCompile]
        [WithNone(typeof(SharedTimeline))]
        partial struct DriveJob : IJobEntity
        {
            [ReadOnly] public ComponentLookup<SingleMotion> Singles;
            [ReadOnly] public ComponentLookup<LinearMotion> Linears;
            [ReadOnly] public BufferLookup<LinearMotionClip> LinearClips;
            [ReadOnly] public ComponentLookup<PlanarMotion> Planars;
            [ReadOnly] public BufferLookup<PlanarMotionClip> PlanarClips;
            [ReadOnly] public ComponentLookup<DirectionalMotion> Directionals;
            [ReadOnly] public BufferLookup<DirectionalMotionClip> DirectionalClips;
            [NativeDisableParallelForRestriction] public BufferLookup<TransitionIntent> Intents;

            void Execute(Entity entity, in DynamicBuffer<ClipAsset> clips, ref DynamicBuffer<ClipState> states, ref MotionDriver driver)
            {
                var kind = MotionKind.None;
                var priority = -1;
                if (Singles.HasComponent(entity) && Singles.IsComponentEnabled(entity))
                    Pick(MotionKind.Single, Singles[entity].Playback.Priority, ref kind, ref priority);
                if (Linears.HasComponent(entity) && Linears.IsComponentEnabled(entity) && LinearClips.HasBuffer(entity))
                    Pick(MotionKind.Linear, Linears[entity].Playback.Priority, ref kind, ref priority);
                if (Planars.HasComponent(entity) && Planars.IsComponentEnabled(entity) && PlanarClips.HasBuffer(entity))
                    Pick(MotionKind.Planar, Planars[entity].Playback.Priority, ref kind, ref priority);
                if (Directionals.HasComponent(entity) && Directionals.IsComponentEnabled(entity) && DirectionalClips.HasBuffer(entity))
                    Pick(MotionKind.Directional, Directionals[entity].Playback.Priority, ref kind, ref priority);
                var current = driver.Active == kind ? driver.Selection : -1;
                var blend = kind switch
                {
                    MotionKind.Linear => Linears[entity].Blend,
                    MotionKind.Planar => Planars[entity].Blend,
                    MotionKind.Directional => Directionals[entity].Blend,
                    _ => false
                };
                if (blend)
                {
                    Blend(entity, kind, ref states, ref driver);
                    return;
                }
                var request = kind switch
                {
                    MotionKind.Single => Motions.Single(Singles[entity]),
                    MotionKind.Linear => Motions.Linear(Linears[entity], LinearClips[entity].AsNativeArray().AsReadOnlySpan(), current),
                    MotionKind.Planar => Motions.Planar(Planars[entity], PlanarClips[entity].AsNativeArray().AsReadOnlySpan(), current),
                    MotionKind.Directional => Motions.Directional(Directionals[entity], DirectionalClips[entity].AsNativeArray().AsReadOnlySpan(), current, driver.Active == kind && driver.Idle),
                    _ => default
                };
                if (request.Kind == MotionKind.None || request.Clip.IsNone)
                {
                    driver = default;
                    return;
                }
                var inertialized = Intents.TryGetBuffer(entity, out var intents);
                Motions.Apply(ref states, clips.AsNativeArray().AsReadOnlySpan(), ref intents, inertialized, request);
                driver = new MotionDriver { Active = request.Kind, Selection = request.Selection, Idle = request.Idle };
            }

            void Blend(Entity entity, MotionKind kind, ref DynamicBuffer<ClipState> states, ref MotionDriver driver)
            {
                Span<ClipId> ids = stackalloc ClipId[Motions.MaxBlendEntries];
                Span<float> weights = stackalloc float[Motions.MaxBlendEntries];
                var request = kind switch
                {
                    MotionKind.Linear => Motions.LinearBlend(Linears[entity], LinearClips[entity].AsNativeArray().AsReadOnlySpan(), ids, weights),
                    MotionKind.Planar => Motions.PlanarBlend(Planars[entity], PlanarClips[entity].AsNativeArray().AsReadOnlySpan(), ids, weights),
                    _ => Motions.DirectionalBlend(Directionals[entity], DirectionalClips[entity].AsNativeArray().AsReadOnlySpan(), ids, weights)
                };
                if (request.Kind == MotionKind.None)
                {
                    driver = default;
                    return;
                }
                var inertialized = Intents.TryGetBuffer(entity, out var intents);
                var entering = driver.Active != kind || !driver.Blended;
                Motions.ApplyBlend(ref states, ref intents, inertialized, entering, ids.Slice(0, request.Count), weights.Slice(0, request.Count), request);
                driver = new MotionDriver { Active = kind, Selection = request.Selection, Idle = request.Idle, Blended = true };
            }

            static void Pick(MotionKind candidate, byte candidatePriority, ref MotionKind kind, ref int priority)
            {
                if (candidatePriority < priority)
                    return;
                kind = candidate;
                priority = candidatePriority;
            }
        }
    }
}
