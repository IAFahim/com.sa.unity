using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using SA.Animation;
using SA.Animation.Content;
using SA.Motion.Numerics;
using Pose = SA.Motion.Numerics.Pose;
using Quaternion = SA.Motion.Numerics.Quaternion;

namespace SA.Editor
{
    public readonly struct ClipSweepLimits
    {
        public readonly float Degrees;
        public readonly float Metres;
        public readonly float RootMetres;
        public readonly float RootDegrees;

        public ClipSweepLimits(float degrees, float metres, float rootMetres, float rootDegrees)
        {
            Degrees = degrees;
            Metres = metres;
            RootMetres = rootMetres;
            RootDegrees = rootDegrees;
        }

        public static ClipSweepLimits Default => new ClipSweepLimits(1f, 0.01f, 0.01f, 1f);
    }

    public sealed class ClipSweepRow
    {
        public string Clip = string.Empty;
        public string Take = string.Empty;
        public string Character = string.Empty;
        public string Status = string.Empty;
        public string WorstBone = string.Empty;
        public string Reason = string.Empty;
        public string Flags = string.Empty;
        public string MidWorst = string.Empty;
        public int Frames;
        public float Hz;
        public int Multiplier = 1;
        public int JumpIntervals;
        public float Degrees;
        public float Centimetres;
        public float RootCentimetres;
        public float RootDegrees;
        public float MidDegrees;
        public float MidCentimetres;
        public float MidJumpDegrees;
               public float UnityRootCentimetres;
        public double Length;
        public double EncodedDuration;
        public bool Loop;
        public bool EncodedLoop;
        public int Bytes;
        public float Seconds;
        public string JumpKinds = string.Empty;
        public string JumpEvidence = string.Empty;
        public readonly Dictionary<string, float> BoneDegrees = new Dictionary<string, float>(StringComparer.Ordinal);
    }

    public sealed class JumpSource
    {
        public string Kind = string.Empty;
        public string Muscle = string.Empty;
        public float From;
        public float To;
        public float Min;
        public float Max;
        public string Extreme = string.Empty;
        public float ExtremeValue;
        public float RootDegrees;
        public float ChainDegrees;
        public int Muscles;

        public float Step => Max - Min;
    }

    [global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public static class FamilyClipSweep
    {
        public const string Pass = "PASS";
        public const string Fail = "FAIL";
        public const string NonHumanoid = "NONHUMANOID";
        public const string Header = "clip,take,character,frames,hz,rate_x,status,worst_bone,degrees,cm,root_cm,root_deg,mid_worst,mid_degrees,mid_cm,mid_jump_degrees,jump_intervals,unity_root_cm,length_s,encoded_s,loop,encoded_loop,bytes,seconds,flags,reason,jump_kinds,jump_evidence";

        public const string BeyondLimit = "beyond-limit";
        public const string FastSource = "fast-source";
        public const string InRange = "in-range";

        public const float LimitMuscle = 1f;

        const int EvidenceSteps = 32;
        const int EvidenceListed = 4;

        static HashSet<string> muscleBindings;

        public const float JumpDegrees = FamilyClips.JumpDegrees;

        static readonly int[] TrackedPositions = { 1, 6, 13, 32, 50, 54 };

        public static float ClipRate(AnimationClip clip) => FamilyClips.ClipRate(clip);

        public static List<string> FindClipAssets(string[] folders)
        {
            var found = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var guid in AssetDatabase.FindAssets("t:AnimationClip", folders))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path))
                    found.Add(path);
            }
            foreach (var guid in AssetDatabase.FindAssets("t:Model", folders))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path))
                    continue;
                foreach (var asset in AssetDatabase.LoadAllAssetRepresentationsAtPath(path))
                    if (asset is AnimationClip)
                    {
                        found.Add(path);
                        break;
                    }
            }
            return new List<string>(found);
        }

        public static List<AnimationClip> Takes(string path)
        {
            var takes = new List<AnimationClip>();
            if (path.EndsWith(".anim", StringComparison.OrdinalIgnoreCase))
            {
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                if (clip != null)
                    takes.Add(clip);
                return takes;
            }
            foreach (var asset in AssetDatabase.LoadAllAssetRepresentationsAtPath(path))
                if (asset is AnimationClip clip && !clip.name.StartsWith("__preview__", StringComparison.Ordinal))
                    takes.Add(clip);
            takes.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            return takes;
        }

        public static string NonHumanoidProof(string path, AnimationClip clip)
        {
            var proof = new StringBuilder();
            proof.Append("humanMotion=").Append(clip.humanMotion).Append(" legacy=").Append(clip.legacy);
            if (AssetImporter.GetAtPath(path) is ModelImporter importer)
            {
                proof.Append(" animationType=").Append(importer.animationType);
                var avatar = AssetDatabase.LoadAssetAtPath<Avatar>(path);
                if (avatar == null && importer.sourceAvatar != null)
                    avatar = importer.sourceAvatar;
                proof.Append(" avatar.isHuman=").Append(avatar != null && avatar.isHuman);
            }
            var animatorCurves = 0;
            var transforms = 0;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (binding.type == typeof(Animator))
                    animatorCurves++;
                else if (binding.type == typeof(Transform))
                    transforms++;
            }
            proof.Append(" animatorCurves=").Append(animatorCurves).Append(" transformCurves=").Append(transforms);
            return proof.ToString();
        }

        public static string Describe(string path, AnimationClip clip)
        {
            var flags = new List<string>();
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            if (settings.loopTime)
                flags.Add("loop");
            if (settings.mirror)
                flags.Add("mirror");
            if (settings.hasAdditiveReferencePose)
                flags.Add("additive");
            if (settings.loopBlendOrientation)
                flags.Add("bakeRotation");
            if (settings.loopBlendPositionY)
                flags.Add("bakeY");
            if (settings.loopBlendPositionXZ)
                flags.Add("bakeXZ");
            var speed = clip.averageSpeed;
            if (speed.magnitude * clip.length > 0.05f || Math.Abs(clip.averageAngularSpeed) * clip.length > 5f)
                flags.Add("rootMotion");
            else
                flags.Add("inPlace");
            if (clip.frameRate >= 59f)
                flags.Add("fps" + Mathf.RoundToInt(clip.frameRate).ToString(CultureInfo.InvariantCulture));
            if (clip.length < 0.2f)
                flags.Add("veryShort");
            if (clip.length > 30f)
                flags.Add("veryLong");
            if (AssetImporter.GetAtPath(path) is ModelImporter importer)
            {
                var clips = importer.clipAnimations;
                if (clips == null || clips.Length == 0)
                    clips = importer.defaultClipAnimations;
                foreach (var take in clips)
                {
                    if (take.name != clip.name)
                        continue;
                    foreach (var info in importer.importedTakeInfos)
                    {
                        if (info.name != take.takeName)
                            continue;
                        var first = info.startTime * info.sampleRate;
                        var last = info.stopTime * info.sampleRate;
                        if (take.firstFrame > first + 0.5f || take.lastFrame < last - 0.5f)
                            flags.Add("subRange");
                    }
                    if (take.hasAdditiveReferencePose && !flags.Contains("additive"))
                        flags.Add("additive");
                }
                if (Math.Abs(importer.globalScale - 1f) > 1e-4f || !importer.useFileScale)
                    flags.Add("importScale");
            }
            return string.Join(";", flags);
        }

        public static bool TryMeasure(FamilyRigPlan plan, AnimationClip clip, float hz, float scale, in ClipSweepLimits limits, ClipSweepRow row, out string error) =>
            TryMeasure(plan, clip, hz, 0, scale, limits, row, out error);

        public static bool TryMeasure(FamilyRigPlan plan, AnimationClip clip, float hz, int fixedMultiplier, float scale, in ClipSweepLimits limits, ClipSweepRow row,
            out string error)
        {
            error = string.Empty;
            var started = System.Diagnostics.Stopwatch.StartNew();
            row.Length = clip.length;
            row.Loop = clip.isLooping;
            var baseFrames = FamilyClips.SampleCount(clip, hz);
            Pose[] canonical;
            RigidPose[] root;
            RigidPose start;
            int frames;
            if (fixedMultiplier > 0)
            {
                if (!FamilyClips.TrySampleFrames(plan, clip, fixedMultiplier * (baseFrames - 1) + 1, out canonical, out root, out start, out frames, out error))
                    return false;
                row.Multiplier = fixedMultiplier;
            }
            else
            {
                if (!FamilyClips.TrySampleAdaptive(plan, clip, hz, FamilyClips.InBetweenDegrees, FamilyClips.MaxRateMultiplier, out canonical, out root, out start,
                        out frames, out var report, out error))
                    return false;
                row.Multiplier = report.Multiplier;
            }
            row.Hz = hz * row.Multiplier;
            row.Frames = frames;
            var duration = FamilyClips.EncodedDuration(clip, hz);
            if (!FamilyClips.TryEncode(plan, canonical, root, duration, clip.isLooping, false, out var bytes, out error))
                return false;
            row.Bytes = bytes.Length;
            var reference = SharedFamilyBake.CanonicalReferencePoses();
            if (SharedClipReader.Load(bytes, plan.Family, reference, out var loaded) != AnimationError.None || loaded == null)
            {
                error = "encoded clip failed to reload.";
                return false;
            }
            row.EncodedDuration = loaded.Duration;
            row.EncodedLoop = loaded.Loop;
            if (loaded.SampleCount != frames)
            {
                error = "encoded clip has " + loaded.SampleCount + " samples for " + frames + " frames.";
                return false;
            }
            var copy = FamilyClips.SamplingCopy(plan);
            try
            {
                if (!Measure(plan, clip, copy, scale, loaded, reference, start, frames, baseFrames, row.Multiplier, row, out error))
                    return false;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(copy);
            }
            var reasons = new List<string>();
            if (row.Degrees > limits.Degrees)
                reasons.Add("rotation " + F(row.Degrees) + " deg on " + row.WorstBone);
            if (row.Centimetres > limits.Metres * 100f)
                reasons.Add("position " + F(row.Centimetres) + " cm");
            if (row.RootCentimetres > limits.RootMetres * 100f)
                reasons.Add("root path " + F(row.RootCentimetres) + " cm");
            if (row.RootDegrees > limits.RootDegrees)
                reasons.Add("heading " + F(row.RootDegrees) + " deg");
            if (Math.Abs(row.EncodedDuration - duration) > 1e-6)
                reasons.Add("duration " + row.EncodedDuration.ToString("0.######", CultureInfo.InvariantCulture) + " s for " + duration.ToString("0.######", CultureInfo.InvariantCulture) + " s");
            if (row.EncodedLoop != row.Loop)
                reasons.Add("loop flag " + row.EncodedLoop + " for " + row.Loop);
            if (!float.IsFinite(row.Degrees) || !float.IsFinite(row.Centimetres) || !float.IsFinite(row.RootCentimetres) || !float.IsFinite(row.RootDegrees))
                reasons.Add("non-finite result");
            row.Status = reasons.Count == 0 ? Pass : Fail;
            row.Reason = string.Join("; ", reasons);
            row.Seconds = (float)started.Elapsed.TotalSeconds;
            return true;
        }

        static bool Measure(FamilyRigPlan plan, AnimationClip clip, GameObject copy, float scale, SharedClip loaded, Pose[] reference, RigidPose start,
            int frames, int baseFrames, int multiplier, ClipSweepRow row, out string error)
        {
            error = string.Empty;
            var count = plan.bones.Length;
            var top = copy.transform;
            top.localPosition = Vector3.zero;
            top.localRotation = UnityEngine.Quaternion.identity;
            top.localScale = new Vector3(scale, scale, scale);
            var all = copy.GetComponentsInChildren<Transform>(true);
            var restPositions = new Vector3[all.Length];
            var restRotations = new UnityEngine.Quaternion[all.Length];
            var restScales = new Vector3[all.Length];
            for (var i = 0; i < all.Length; i++)
            {
                restPositions[i] = all[i].localPosition;
                restRotations[i] = all[i].localRotation;
                restScales[i] = all[i].localScale;
            }
            var mapped = new Transform[count];
            mapped[0] = top;
            for (var b = 1; b < count; b++)
            {
                mapped[b] = top.Find(plan.paths[b]);
                if (mapped[b] == null)
                {
                    error = "bone '" + plan.paths[b] + "' is missing on the ground-truth copy.";
                    return false;
                }
            }
            var animator = copy.GetComponentInChildren<Animator>(true);
            var driven = animator != null ? animator.gameObject : copy;
            var canonicalFrame = new Pose[FamilyClips.CanonicalBones];
            var placedRoot = new RigidPose[1];
            var model = new RigidPose[count];
            var truthModel = new RigidPose[count];
            var truthLocal = new Pose[count];
            var rootTruth = new RigidPose[frames];
            var rootLocals = new Pose[frames * count];
            var steps = 2 * frames - 1;
            var duration = loaded.Duration;
            multiplier = Math.Max(1, multiplier);
            var intervals = Math.Max(1, (frames - 1 + multiplier - 1) / multiplier);
            var path = new float[intervals * count];
            var previousTruth = new Quaternion[count];
            var middles = new List<(int frame, float degrees, int worst, float centimetres)>();
            for (var s = 0; s < steps; s++)
            {
                var mid = (s & 1) == 1;
                var frame = s / 2;
                var seconds = mid ? duration * (frame + 0.5) / (frames - 1) : duration * frame / (frames - 1);
                var clipSeconds = clip.length > 0f ? Math.Min(clip.length, seconds) : 0.0;
                if (loaded.Loop && frame == frames - 1)
                    seconds = duration * (1.0 - 1e-9);
                for (var i = 0; i < all.Length; i++)
                {
                    all[i].localPosition = restPositions[i];
                    all[i].localRotation = restRotations[i];
                    all[i].localScale = restScales[i];
                }
                top.localScale = new Vector3(scale, scale, scale);
                clip.SampleAnimation(driven, (float)clipSeconds);
                if (!mid && frame == frames - 1)
                    row.UnityRootCentimetres = top.localPosition.magnitude * 100f;
                for (var b = 0; b < count; b++)
                {
                    var position = mapped[b].position / scale;
                    var rotation = mapped[b].rotation;
                    truthModel[b] = new RigidPose(new Float3(position.x, position.y, position.z),
                        Quaternion.Normalize(new Quaternion(rotation.x, rotation.y, rotation.z, rotation.w)));
                }
                if (loaded.Sample(seconds, reference, canonicalFrame) != AnimationError.None)
                {
                    error = "decode failed at " + seconds.ToString("0.###", CultureInfo.InvariantCulture) + " s.";
                    return false;
                }
                if (!RootAt(loaded, seconds, out var rootPose) || !RigidMath.TryCompose(start, rootPose, out placedRoot[0]))
                {
                    error = "root is invalid at " + seconds.ToString("0.###", CultureInfo.InvariantCulture) + " s.";
                    return false;
                }
                if (!FamilyClips.TryApply(plan, canonicalFrame, placedRoot, out var locals, out error))
                    return false;
                if (RigidMath.Model(plan.parents, locals, model) != AnimationError.None)
                {
                    error = "applied pose failed to compose at " + seconds.ToString("0.###", CultureInfo.InvariantCulture) + " s.";
                    return false;
                }
                var interval = Math.Min(intervals - 1, Math.Max(0, mid ? frame : frame - 1) / multiplier);
                for (var b = 1; s > 0 && b < count; b++)
                    if (plan.canonicalOfBone[b] > 0)
                        path[interval * count + b] += Degrees(previousTruth[b], truthModel[b].Rotation);
                for (var b = 1; b < count; b++)
                    previousTruth[b] = truthModel[b].Rotation;
                var midDegrees = 0f;
                var midWorst = -1;
                for (var b = 1; b < count; b++)
                {
                    var c = plan.canonicalOfBone[b];
                    if (c <= 0)
                        continue;
                    var degrees = Degrees(truthModel[b].Rotation, model[b].Rotation);
                    if (!float.IsFinite(degrees))
                        degrees = float.PositiveInfinity;
                    if (mid)
                    {
                        if (degrees > midDegrees || float.IsInfinity(degrees))
                        {
                            midDegrees = degrees;
                            midWorst = c;
                        }
                        continue;
                    }
                    var name = SharedFamilyBake.CanonicalNames[c];
                    if (!row.BoneDegrees.TryGetValue(name, out var worst) || degrees > worst)
                        row.BoneDegrees[name] = degrees;
                    if (degrees > row.Degrees || float.IsInfinity(degrees))
                    {
                        row.Degrees = degrees;
                        row.WorstBone = name + "@" + frame.ToString(CultureInfo.InvariantCulture);
                    }
                }
                var midCentimetres = 0f;
                foreach (var c in TrackedPositions)
                {
                    var b = plan.boneOfCanonical[c];
                    if (b < 0)
                        continue;
                    var centimetres = SharedFamilyBake.Distance(truthModel[b].Position, model[b].Position) * 100f * scale;
                    if (!float.IsFinite(centimetres))
                        centimetres = float.PositiveInfinity;
                    if (mid)
                        midCentimetres = Math.Max(midCentimetres, centimetres);
                    else
                        row.Centimetres = Math.Max(row.Centimetres, centimetres);
                }
                if (mid)
                {
                    middles.Add((frame, midDegrees, midWorst, midCentimetres));
                    continue;
                }
                rootTruth[frame] = placedRoot[0];
                if (!TruthLocals(plan, truthModel, truthLocal))
                {
                    error = "ground truth is not a rigid pose at frame " + frame + ".";
                    return false;
                }
                Array.Copy(truthLocal, 0, rootLocals, frame * count, count);
            }
            var candidates = new bool[intervals];
            for (var j = 0; j < intervals; j++)
                for (var b = 1; b < count && !candidates[j]; b++)
                    if (plan.canonicalOfBone[b] > 0 && path[j * count + b] > JumpDegrees)
                        candidates[j] = true;
            if (!FamilyClips.TryUnityJumps(plan, clip, baseFrames, candidates, null, out var jumps, out var stepDegrees, out var jumpBone, out error))
                return false;
            for (var j = 0; j < intervals; j++)
                if (jumps[j])
                    row.JumpIntervals++;
            var excluded = new float[intervals];
            foreach (var (frame, degrees, worst, centimetres) in middles)
            {
                var interval = Math.Min(intervals - 1, frame / multiplier);
                if (jumps[interval])
                {
                    row.MidJumpDegrees = Math.Max(row.MidJumpDegrees, degrees);
                    excluded[interval] = Math.Max(excluded[interval], float.IsFinite(degrees) ? degrees : float.PositiveInfinity);
                    continue;
                }
                if (degrees > row.MidDegrees || float.IsInfinity(degrees))
                {
                    row.MidDegrees = degrees;
                    row.MidWorst = (worst > 0 ? SharedFamilyBake.CanonicalNames[worst] : "-") + "@" + frame.ToString(CultureInfo.InvariantCulture) + ".5";
                }
                row.MidCentimetres = Math.Max(row.MidCentimetres, centimetres);
            }
            var kinds = new SortedDictionary<string, (int frames, float excluded)>(StringComparer.Ordinal);
            var listed = new List<(float excluded, bool inRange, string text)>();
            for (var j = 0; j < intervals; j++)
            {
                if (!jumps[j])
                    continue;
                var bone = jumpBone[j];
                var first = duration * Math.Min(frames - 1, j * multiplier) / (frames - 1);
                var last = duration * Math.Min(frames - 1, (j + 1) * multiplier) / (frames - 1);
                var source = SourceOf(clip, first, Math.Min(clip.length, last), HumanBone(plan.canonicalOfBone[bone]));
                kinds.TryGetValue(source.Kind, out var seen);
                kinds[source.Kind] = (seen.frames + 1, Math.Max(seen.excluded, excluded[j]));
                listed.Add((excluded[j], source.Kind == InRange, "frame " + j.ToString(CultureInfo.InvariantCulture) + " " + SharedFamilyBake.CanonicalNames[plan.canonicalOfBone[bone]]
                    + " turns " + F(stepDegrees[j]) + " deg within 1/" + (FamilyClips.MaxRateMultiplier * FamilyClips.ClipRate(clip)).ToString("0", CultureInfo.InvariantCulture)
                    + " s in Unity, SA in-between off by " + F(excluded[j]) + " deg: " + Describe(source)));
            }
            listed.Sort((a, b) => a.inRange != b.inRange ? (a.inRange ? -1 : 1) : b.excluded.CompareTo(a.excluded));
            var evidence = new StringBuilder();
            for (var i = 0; i < listed.Count && i < EvidenceListed; i++)
                evidence.Append(i > 0 ? " | " : string.Empty).Append(listed[i].text);
            if (listed.Count > EvidenceListed)
                evidence.Append(" | +").Append((listed.Count - EvidenceListed).ToString(CultureInfo.InvariantCulture)).Append(" more");
            var kindText = new StringBuilder();
            foreach (var pair in kinds)
                kindText.Append(kindText.Length > 0 ? ";" : string.Empty).Append(pair.Key).Append(':').Append(pair.Value.frames.ToString(CultureInfo.InvariantCulture))
                    .Append('@').Append(F(pair.Value.excluded));
            row.JumpKinds = kindText.ToString();
            row.JumpEvidence = evidence.ToString();
            if (!FamilyClips.TryCanonical(plan, rootLocals, frames, out _, out var truthRoot, out var truthStart, out error))
                return false;
            for (var f = 0; f < frames; f++)
            {
                if (!RigidMath.TryCompose(truthStart, truthRoot[f], out var expected))
                {
                    error = "ground-truth root is invalid at frame " + f + ".";
                    return false;
                }
                var centimetres = SharedFamilyBake.Distance(expected.Position, rootTruth[f].Position) * 100f * scale;
                var degrees = Degrees(expected.Rotation, rootTruth[f].Rotation);
                row.RootCentimetres = Math.Max(row.RootCentimetres, float.IsFinite(centimetres) ? centimetres : float.PositiveInfinity);
                row.RootDegrees = Math.Max(row.RootDegrees, float.IsFinite(degrees) ? degrees : float.PositiveInfinity);
            }
            return true;
        }

        public static int HumanBone(int canonical)
        {
            var names = SharedFamilyBake.CanonicalNames;
            return canonical > 0 && canonical < names.Length && Enum.TryParse<HumanBodyBones>(names[canonical], out var bone) ? (int)bone : -1;
        }

        public static JumpSource SourceOf(AnimationClip clip, double start, double end) => SourceOf(clip, start, end, -1);

        public static JumpSource SourceOf(AnimationClip clip, double start, double end, int humanBone)
        {
            var source = new JumpSource { Kind = InRange };
            if (clip == null)
                return source;
            if (end < start)
                (start, end) = (end, start);
            var names = humanBone >= 0 ? ChainMuscles(humanBone) : MuscleBindings();
            var rootCurves = new AnimationCurve[4];
            var bestStep = -1f;
            var bestAbs = -1f;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (binding.type != typeof(Animator))
                    continue;
                var name = binding.propertyName;
                var rootAxis = name.StartsWith("RootQ.", StringComparison.Ordinal) ? "xyzw".IndexOf(name[name.Length - 1]) : -1;
                if (rootAxis < 0 && !names.Contains(name))
                    continue;
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                if (curve == null || curve.length == 0)
                    continue;
                if (rootAxis >= 0)
                {
                    rootCurves[rootAxis] = curve;
                    continue;
                }
                source.Muscles++;
                var min = float.PositiveInfinity;
                var max = float.NegativeInfinity;
                var travel = 0f;
                var previousValue = curve.Evaluate((float)start);
                for (var i = 0; i <= EvidenceSteps; i++)
                {
                    var value = curve.Evaluate((float)(start + (end - start) * i / EvidenceSteps));
                    min = Math.Min(min, value);
                    max = Math.Max(max, value);
                    travel += Math.Abs(value - previousValue);
                    previousValue = value;
                }
                source.ChainDegrees += travel * MuscleDegrees(name);
                if (max - min > bestStep)
                {
                    bestStep = max - min;
                    source.Muscle = name;
                    source.Min = min;
                    source.Max = max;
                    source.From = curve.Evaluate((float)start);
                    source.To = curve.Evaluate((float)end);
                }
                var extreme = Math.Abs(min) > Math.Abs(max) ? min : max;
                if (Math.Abs(extreme) > bestAbs)
                {
                    bestAbs = Math.Abs(extreme);
                    source.Extreme = name;
                    source.ExtremeValue = extreme;
                }
            }
            if (rootCurves[0] != null && rootCurves[1] != null && rootCurves[2] != null && rootCurves[3] != null)
            {
                var previous = RootRotation(rootCurves, start);
                for (var i = 1; i <= EvidenceSteps; i++)
                {
                    var next = RootRotation(rootCurves, start + (end - start) * i / EvidenceSteps);
                    source.RootDegrees += Degrees(previous, next);
                    previous = next;
                }
            }
            source.ChainDegrees += source.RootDegrees;
            source.Kind = Classify(source);
            return source;
        }

        public static string Classify(JumpSource source)
        {
            if (source == null)
                return InRange;
            if (Math.Abs(source.ExtremeValue) > LimitMuscle)
                return BeyondLimit;
            if (source.ChainDegrees > JumpDegrees)
                return FastSource;
            return InRange;
        }

        static Dictionary<string, float> muscleDegrees;

        static float MuscleDegrees(string binding)
        {
            if (muscleDegrees == null)
            {
                var table = new Dictionary<string, float>(StringComparer.Ordinal);
                for (var m = 0; m < HumanTrait.MuscleCount; m++)
                    table[BindingOf(HumanTrait.MuscleName[m])] = Math.Max(Math.Abs(HumanTrait.GetMuscleDefaultMin(m)), Math.Abs(HumanTrait.GetMuscleDefaultMax(m)));
                muscleDegrees = table;
            }
            return muscleDegrees.TryGetValue(binding, out var degrees) ? degrees : 0f;
        }

        public static string Describe(JumpSource source)
        {
            var text = new StringBuilder();
            text.Append(source.Kind).Append("; largest change ").Append(source.Muscle).Append(' ').Append(F(source.From)).Append(" to ").Append(F(source.To))
                .Append(" (range ").Append(F(source.Min)).Append("..").Append(F(source.Max)).Append(")");
            text.Append("; largest value ").Append(source.Extreme).Append(' ').Append(F(source.ExtremeValue));
            if (source.RootDegrees > 0f)
                text.Append("; root turn ").Append(F(source.RootDegrees)).Append(" deg");
            text.Append("; source travel ").Append(F(source.ChainDegrees)).Append(" deg");
            return text.ToString();
        }

        static Quaternion RootRotation(AnimationCurve[] curves, double seconds)
        {
            var t = (float)seconds;
            return Quaternion.Normalize(new Quaternion(curves[0].Evaluate(t), curves[1].Evaluate(t), curves[2].Evaluate(t), curves[3].Evaluate(t)));
        }

        static string BindingOf(string muscle)
        {
            string[] fingers = { "Thumb", "Index", "Middle", "Ring", "Little" };
            foreach (var side in new[] { "Left", "Right" })
                foreach (var finger in fingers)
                {
                    var prefix = side + " " + finger + " ";
                    if (muscle.StartsWith(prefix, StringComparison.Ordinal))
                        return side + "Hand." + finger + "." + muscle.Substring(prefix.Length);
                }
            return muscle;
        }

        static HashSet<string> MuscleBindings()
        {
            if (muscleBindings != null)
                return muscleBindings;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var muscle in HumanTrait.MuscleName)
                names.Add(BindingOf(muscle));
            muscleBindings = names;
            return names;
        }

        public static HashSet<string> ChainMuscles(int humanBone)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (var bone = humanBone; bone >= 0 && bone < HumanTrait.BoneCount; bone = HumanTrait.GetParentBone(bone))
                for (var dof = 0; dof < 3; dof++)
                {
                    var muscle = HumanTrait.MuscleFromBone(bone, dof);
                    if (muscle >= 0 && muscle < HumanTrait.MuscleCount)
                        names.Add(BindingOf(HumanTrait.MuscleName[muscle]));
                }
            return names;
        }

        static bool TruthLocals(FamilyRigPlan plan, RigidPose[] truthModel, Pose[] truthLocal)
        {
            truthLocal[0] = Pose.Identity;
            for (var b = 1; b < truthModel.Length; b++)
            {
                var parent = plan.parents[b] <= 0 ? RigidPose.Identity : truthModel[plan.parents[b]];
                if (!RigidMath.TryInverse(parent, out var inverse) || !RigidMath.TryCompose(inverse, truthModel[b], out var local))
                    return false;
                truthLocal[b] = new Pose { Position = local.Position, Rotation = Quaternion.Normalize(local.Rotation), Scale = Float3.One };
            }
            return true;
        }

        public static bool RootAt(SharedClip clip, double seconds, out RigidPose root)
        {
            root = RigidPose.Identity;
            if (clip == null || clip.Root.Length == 0)
                return false;
            if (SampleLocator.Locate(clip.Duration, clip.SampleCount, seconds, false, out var window) != AnimationError.None)
                return false;
            var a = clip.Root[window.First];
            var b = clip.Root[window.Second];
            var t = window.Alpha;
            var qa = new UnityEngine.Quaternion(a.Rotation.X, a.Rotation.Y, a.Rotation.Z, a.Rotation.W);
            var qb = new UnityEngine.Quaternion(b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W);
            var q = UnityEngine.Quaternion.Slerp(qa, qb, t);
            root = new RigidPose(a.Position + (b.Position - a.Position) * t, Quaternion.Normalize(new Quaternion(q.x, q.y, q.z, q.w)));
            return true;
        }

        public static float Degrees(Quaternion a, Quaternion b)
        {
            var x = (double)a.X;
            var y = (double)a.Y;
            var z = (double)a.Z;
            var w = (double)a.W;
            var la = Math.Sqrt(x * x + y * y + z * z + w * w);
            var lb = Math.Sqrt((double)b.X * b.X + (double)b.Y * b.Y + (double)b.Z * b.Z + (double)b.W * b.W);
            var rw = (w * b.W + x * b.X + y * b.Y + z * b.Z) / (la * lb);
            var rx = (w * b.X - x * b.W - y * b.Z + z * b.Y) / (la * lb);
            var ry = (w * b.Y + x * b.Z - y * b.W - z * b.X) / (la * lb);
            var rz = (w * b.Z - x * b.Y + y * b.X - z * b.W) / (la * lb);
            return (float)(2.0 * Math.Atan2(Math.Sqrt(rx * rx + ry * ry + rz * rz), Math.Abs(rw)) * 180.0 / Math.PI);
        }

        public static string ToCsv(ClipSweepRow row)
        {
            var text = new StringBuilder();
            text.Append(Quote(row.Clip)).Append(',').Append(Quote(row.Take)).Append(',').Append(Quote(row.Character)).Append(',')
                .Append(row.Frames.ToString(CultureInfo.InvariantCulture)).Append(',').Append(F(row.Hz)).Append(',')
                .Append(row.Multiplier.ToString(CultureInfo.InvariantCulture)).Append(',').Append(row.Status).Append(',')
                .Append(Quote(row.WorstBone)).Append(',').Append(F(row.Degrees)).Append(',').Append(F(row.Centimetres)).Append(',')
                .Append(F(row.RootCentimetres)).Append(',').Append(F(row.RootDegrees)).Append(',').Append(Quote(row.MidWorst)).Append(',').Append(F(row.MidDegrees)).Append(',')
                .Append(F(row.MidCentimetres)).Append(',').Append(F(row.MidJumpDegrees)).Append(',')
                .Append(row.JumpIntervals.ToString(CultureInfo.InvariantCulture)).Append(',').Append(F(row.UnityRootCentimetres)).Append(',')
                .Append(row.Length.ToString("0.######", CultureInfo.InvariantCulture)).Append(',')
                .Append(row.EncodedDuration.ToString("0.######", CultureInfo.InvariantCulture)).Append(',')
                .Append(row.Loop ? '1' : '0').Append(',').Append(row.EncodedLoop ? '1' : '0').Append(',')
                .Append(row.Bytes.ToString(CultureInfo.InvariantCulture)).Append(',').Append(F(row.Seconds)).Append(',')
                .Append(Quote(row.Flags)).Append(',').Append(Quote(row.Reason)).Append(',').Append(Quote(row.JumpKinds)).Append(',').Append(Quote(row.JumpEvidence));
            return text.ToString();
        }

        public static string F(float value) => float.IsFinite(value) ? value.ToString("0.#####", CultureInfo.InvariantCulture) : "inf";

        static string Quote(string value)
        {
            value ??= string.Empty;
            return "\"" + value.Replace("\"", "\"\"").Replace("\n", " ") + "\"";
        }

        [MenuItem("Tools/SA/Animation Library/Check Clips Against Unity (Selected Character and Folders)")]
        static void RunOnSelection()
        {
            var characters = new List<string>();
            var folders = new List<string>();
            foreach (var selected in Selection.objects)
            {
                var path = AssetDatabase.GetAssetPath(selected);
                if (string.IsNullOrEmpty(path))
                    continue;
                if (AssetDatabase.IsValidFolder(path))
                    folders.Add(path);
                else if (selected is GameObject)
                    characters.Add(path);
            }
            if (characters.Count == 0 || folders.Count == 0)
            {
                Debug.LogWarning("SA: select one or more Humanoid characters (model or prefab) and one or more folders with clips in the Project window, then run Tools/SA/Animation Library/Check Clips Against Unity again.");
                return;
            }
            var csv = Path.Combine(Application.dataPath, "..", "Temp", "sa", "sweep", "selection.csv");
            var report = Run(characters.ToArray(), null, folders.ToArray(), csv, 0, int.MaxValue, false);
            Debug.Log("SA: clip check against Unity's SampleAnimation finished; rows in " + Path.GetFullPath(csv) + "\n" + report);
        }

        public static string Run(string[] characters, float[] scales, string[] folders, string csvPath, int first, int count, bool append) =>
            Run(characters, scales, folders, csvPath, first, count, append, 0f);

        public static string Run(string[] characters, float[] scales, string[] folders, string csvPath, int first, int count, bool append, float rateScale) =>
            Run(characters, scales, folders, csvPath, first, count, append, rateScale, HumanoidTwist.Avatar);

        public static string Run(string[] characters, float[] scales, string[] folders, string csvPath, int first, int count, bool append, float rateScale, HumanoidTwist twist)
        {
            var multiplier = rateScale > 0f && float.IsFinite(rateScale) ? Math.Max(1, (int)Math.Round(rateScale)) : 0;
            var limits = ClipSweepLimits.Default;
            var plans = new List<FamilyRigPlan>();
            var labels = new List<string>();
            var planScales = new List<float>();
            var instances = new List<GameObject>();
            var report = new StringBuilder();
            try
            {
                for (var i = 0; i < characters.Length; i++)
                {
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(characters[i]);
                    if (asset == null)
                    {
                        report.Append("character missing: ").Append(characters[i]).Append('\n');
                        continue;
                    }
                    var instance = UnityEngine.Object.Instantiate(asset);
                    instance.name = asset.name;
                    instance.hideFlags = HideFlags.HideAndDontSave;
                    instances.Add(instance);
                    if (!FamilyClips.TryPlan(instance, twist, out var plan, out var error))
                    {
                        report.Append("plan failed for ").Append(characters[i]).Append(": ").Append(error).Append('\n');
                        continue;
                    }
                    plans.Add(plan);
                    var scale = scales != null && i < scales.Length && scales[i] > 0f ? scales[i] : 1f;
                    planScales.Add(scale);
                    labels.Add(asset.name + (Math.Abs(scale - 1f) > 1e-6f ? "@x" + scale.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty));
                }
                var assets = FindClipAssets(folders);
                Directory.CreateDirectory(Path.GetDirectoryName(csvPath));
                using var writer = new StreamWriter(csvPath, append);
                if (!append)
                    writer.WriteLine(Header);
                var last = (int)Math.Min(assets.Count, (long)first + count);
                var rows = 0;
                var summary = new ClipSweepSummary(labels);
                for (var a = first; a < last; a++)
                {
                    var path = assets[a];
                    foreach (var clip in Takes(path))
                    {
                        if (!clip.humanMotion)
                        {
                            var skip = new ClipSweepRow { Clip = path, Take = clip.name, Character = "-", Status = NonHumanoid, Length = clip.length, Loop = clip.isLooping };
                            skip.Reason = NonHumanoidProof(path, clip);
                            writer.WriteLine(ToCsv(skip));
                            summary.NonHumanoid++;
                            rows++;
                            continue;
                        }
                        var flags = Describe(path, clip);
                        for (var p = 0; p < plans.Count; p++)
                        {
                            var row = new ClipSweepRow { Clip = path, Take = clip.name, Character = labels[p], Flags = flags };
                            try
                            {
                                if (!TryMeasure(plans[p], clip, ClipRate(clip), multiplier, planScales[p], limits, row, out var error))
                                {
                                    row.Status = Fail;
                                    row.Reason = "error: " + error;
                                }
                            }
                            catch (Exception exception)
                            {
                                row.Status = Fail;
                                row.Reason = "exception: " + exception.GetType().Name + " " + exception.Message;
                            }
                            writer.WriteLine(ToCsv(row));
                            summary.Add(p, row);
                            rows++;
                        }
                        summary.Humanoid++;
                    }
                    writer.Flush();
                }
                report.Append("assets ").Append(first).Append("..").Append(last).Append(" of ").Append(assets.Count).Append(", rows ").Append(rows).Append('\n');
                var text = summary.ToText();
                File.WriteAllText(Path.ChangeExtension(csvPath, ".summary.txt"), text);
                report.Append(text);
            }
            finally
            {
                foreach (var plan in plans)
                    plan.Dispose();
                foreach (var instance in instances)
                    if (instance != null)
                        UnityEngine.Object.DestroyImmediate(instance);
            }
            return report.ToString();
        }
    }
    public sealed class ClipSweepSummary
    {
        public int Humanoid;
        public int NonHumanoid;
        readonly List<string> labels;
        readonly int[] passed;
        readonly int[] failed;
        readonly float[] degrees;
        readonly float[] centimetres;
        readonly float[] rootCentimetres;
        readonly float[] rootDegrees;
        readonly float[] midDegrees;
        readonly long[] bytes;
        readonly long[] multipliers;
        readonly List<float>[] mids;
        readonly SortedDictionary<string, float> bones = new SortedDictionary<string, float>(StringComparer.Ordinal);

        public ClipSweepSummary(List<string> labels)
        {
            this.labels = labels;
            var n = labels.Count;
            passed = new int[n];
            failed = new int[n];
            degrees = new float[n];
            centimetres = new float[n];
            rootCentimetres = new float[n];
            rootDegrees = new float[n];
            midDegrees = new float[n];
            bytes = new long[n];
            multipliers = new long[n];
            mids = new List<float>[n];
            for (var i = 0; i < n; i++)
                mids[i] = new List<float>();
        }

        static string Percentile(List<float> values, double q)
        {
            if (values.Count == 0)
                return "0";
            var sorted = new List<float>(values);
            sorted.Sort();
            var index = (int)Math.Min(sorted.Count - 1, Math.Max(0, Math.Ceiling(q * sorted.Count) - 1));
            return FamilyClipSweep.F(sorted[index]);
        }

        public void Add(int character, ClipSweepRow row)
        {
            if (row.Status == FamilyClipSweep.Pass)
                passed[character]++;
            else
                failed[character]++;
            degrees[character] = Math.Max(degrees[character], row.Degrees);
            centimetres[character] = Math.Max(centimetres[character], row.Centimetres);
            rootCentimetres[character] = Math.Max(rootCentimetres[character], row.RootCentimetres);
            rootDegrees[character] = Math.Max(rootDegrees[character], row.RootDegrees);
            midDegrees[character] = Math.Max(midDegrees[character], row.MidDegrees);
            bytes[character] += row.Bytes;
            multipliers[character] += row.Multiplier;
            mids[character].Add(row.MidDegrees);
            foreach (var pair in row.BoneDegrees)
                if (!bones.TryGetValue(pair.Key, out var worst) || pair.Value > worst)
                    bones[pair.Key] = pair.Value;
        }

        public string ToText()
        {
            var text = new StringBuilder();
            text.Append("humanoid clips ").Append(Humanoid).Append(", non-humanoid clips ").Append(NonHumanoid).Append('\n');
            text.Append("character,passed,failed,worst_deg,worst_cm,worst_root_cm,worst_root_deg,worst_mid_deg,mean_bytes,mid_p50_deg,mid_p90_deg,mid_p99_deg,mean_rate_x\n");
            for (var i = 0; i < labels.Count; i++)
            {
                var rows = passed[i] + failed[i];
                text.Append(labels[i]).Append(',').Append(passed[i]).Append(',').Append(failed[i]).Append(',')
                    .Append(FamilyClipSweep.F(degrees[i])).Append(',').Append(FamilyClipSweep.F(centimetres[i])).Append(',')
                    .Append(FamilyClipSweep.F(rootCentimetres[i])).Append(',').Append(FamilyClipSweep.F(rootDegrees[i])).Append(',')
                    .Append(FamilyClipSweep.F(midDegrees[i])).Append(',')
                    .Append(rows > 0 ? (bytes[i] / rows).ToString(CultureInfo.InvariantCulture) : "0").Append(',')
                    .Append(Percentile(mids[i], 0.5)).Append(',').Append(Percentile(mids[i], 0.9)).Append(',').Append(Percentile(mids[i], 0.99)).Append(',')
                    .Append(rows > 0 ? (multipliers[i] / (double)rows).ToString("0.00", CultureInfo.InvariantCulture) : "0").Append('\n');
            }
            text.Append("bone,worst_deg_on_frames\n");
            foreach (var pair in bones)
                text.Append(pair.Key).Append(',').Append(FamilyClipSweep.F(pair.Value)).Append('\n');
            return text.ToString();
        }
    }
}
