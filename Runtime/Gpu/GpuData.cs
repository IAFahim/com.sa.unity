using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Hash128 = Unity.Entities.Hash128;

namespace SA
{
    internal struct GpuBone
    {
        public int Parent;
        public float3 RestPosition;
        public float4 RestRotation;
        public float3 RestScale;
        public int MirrorSource;
        public float4 MirrorBefore;
        public float4 MirrorAfter;
        public uint Depth;
    }

    internal struct GpuInstance
    {
        public uint BoneBase, BoneCount, PoseBase, MotionBase, MotionCount, OffsetBase, OffsetCount;
    }

    internal struct GpuMotion
    {
        public uint SampleBase, FrameCount, Layer, Mode, MaskBase;
        public float Frame, Weight;
        public uint Flags;
        public const uint Smooth = 1u, Mirror = 2u;
    }

    internal struct GpuSkin
    {
        public uint SkinBoneBase, SkinBoneCount;
        public float4x4 MeshFromRig;
    }

    internal struct GpuSkinBone
    {
        public uint Bone;
        public float4x4 Bindpose;
    }

    internal struct GpuSkinJob
    {
        public uint Skin, PoseBase, OutputBase;
    }

    internal struct GpuPaletteCopy
    {
        public uint SrcBase, DstBase, ScratchBase, Count;
    }

    internal struct RigRecord
    {
        public int BoneBase;
    }

    internal static class GpuFrame
    {
        public const uint NoSkin = uint.MaxValue;

        public static float4x4 Identity => new float4x4(new float4(1f, 0f, 0f, 0f), new float4(0f, 1f, 0f, 0f), new float4(0f, 0f, 1f, 0f), new float4(0f, 0f, 0f, 1f));

        public static float4x4 Pack(float3x4 m) => new float4x4(new float4(m.c0, 0f), new float4(m.c1, 0f), new float4(m.c2, 0f), new float4(m.c3, 1f));

        public static GpuMotion Motion(ref Clip clip, in ClipState state, int sampleBase, int maskBase, bool mirror = false)
        {
            return new GpuMotion
            {
                SampleBase = (uint)sampleBase,
                FrameCount = (uint)clip.FrameCount,
                Layer = state.Layer,
                Mode = (uint)state.Mode,
                MaskBase = (uint)maskBase,
                Frame = Sampling.Frame(state.Phase, state.Wrap, clip.FrameCount),
                Weight = state.Weight * state.Fade,
                Flags = (clip.Tangents.Length == clip.Samples.Length && clip.Samples.Length > 0 ? GpuMotion.Smooth : 0u) | (mirror ? GpuMotion.Mirror : 0u)
            };
        }
    }

    internal sealed class GpuArray<T> : IDisposable where T : unmanaged
    {
        public GraphicsBuffer Buffer { get; private set; } = Create(1);
        int uploaded;

        static GraphicsBuffer Create(int count) =>
            new GraphicsBuffer(GraphicsBuffer.Target.Structured, math.max(1, count), UnsafeUtility.SizeOf<T>());

        public bool Reserve(int count)
        {
            if (count <= Buffer.count)
                return false;
            var capacity = math.max(count, Buffer.count * 3 / 2);
            Buffer.Dispose();
            Buffer = Create(capacity);
            uploaded = 0;
            return true;
        }

        static readonly int SourceId = Shader.PropertyToID("_Source");
        static readonly int DestinationId = Shader.PropertyToID("_Destination");
        static readonly int CopyCountId = Shader.PropertyToID("_CopyCount");
        static readonly int CopyOffsetId = Shader.PropertyToID("_CopyOffset");
        const int CopyThreads = 64;
        const int MaxCopyElements = 65535 * CopyThreads;

        public void GrowPreserving(CommandBuffer commands, ComputeShader shader, int kernel, int count)
        {
            if (count <= Buffer.count)
                return;
            var previous = Buffer;
            var grown = Create(math.max(count, previous.count * 3 / 2));
            try
            {
                commands.Clear();
                commands.SetComputeBufferParam(shader, kernel, SourceId, previous);
                commands.SetComputeBufferParam(shader, kernel, DestinationId, grown);
                for (var offset = 0; offset < previous.count;)
                {
                    var length = math.min(MaxCopyElements, previous.count - offset);
                    commands.SetComputeIntParam(shader, CopyOffsetId, offset);
                    commands.SetComputeIntParam(shader, CopyCountId, length);
                    commands.DispatchCompute(shader, kernel, (length + CopyThreads - 1) / CopyThreads, 1, 1);
                    offset += length;
                }
                Graphics.ExecuteCommandBuffer(commands);
            }
            catch
            {
                grown.Dispose();
                throw;
            }
            Buffer = grown;
            previous.Dispose();
        }

        public void Sync(CommandBuffer commands, NativeList<T> source)
        {
            Reserve(source.Length);
            if (source.Length > uploaded)
                commands.SetBufferData(Buffer, source.AsArray(), uploaded, uploaded, source.Length - uploaded);
            uploaded = source.Length;
        }

        public void Write(CommandBuffer commands, NativeArray<T> source, int start, int count)
        {
            if (count > 0)
                commands.SetBufferData(Buffer, source, 0, start, count);
        }

        public void Dispose() => Buffer.Dispose();
    }

    [global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal sealed class GpuSkinResources : IDisposable
    {
        static GpuSkinResources current;

        internal static bool Active => current != null;
        readonly List<Range> matrices = new List<Range>();
        readonly List<Range> influences = new List<Range>();
        readonly CommandBuffer commands = new CommandBuffer { name = "SA skin buffer resize" };
        readonly ComputeShader shader;
        readonly int copyMatrices;
        readonly int copyInfluences;

        public readonly GpuArray<float4x4> Matrices = new GpuArray<float4x4>();
        public readonly GpuArray<uint4> Influences = new GpuArray<uint4>();

        public sealed class Range
        {
            public int Start;
            public int Capacity;
        }

        GpuSkinResources(ComputeShader shader)
        {
            this.shader = shader;
            copyMatrices = shader.FindKernel("CopySkinMatrices");
            copyInfluences = shader.FindKernel("CopySkinInfluences");
            Matrices.Buffer.SetData(new[] { GpuFrame.Identity });
            Influences.Buffer.SetData(new[] { uint4.zero });
            Bind();
        }

        public static GpuSkinResources Acquire(ComputeShader shader, Range matrixRange, Range influenceRange)
        {
            current ??= new GpuSkinResources(shader);
            current.matrices.Add(matrixRange);
            current.influences.Add(influenceRange);
            return current;
        }

        public void Release(Range matrixRange, Range influenceRange)
        {
            matrices.Remove(matrixRange);
            influences.Remove(influenceRange);
            if (matrices.Count == 0)
            {
                current = null;
                Dispose();
            }
        }

        public void Reserve(Range matrixRange, int matrixCount, Range influenceRange, int influenceCount)
        {
            var matrixStart = FindStart(matrices, matrixRange, matrixCount);
            var influenceStart = FindStart(influences, influenceRange, influenceCount);
            var matrixCapacity = math.max(matrixCount, matrixRange.Capacity);
            var influenceCapacity = math.max(influenceCount, influenceRange.Capacity);
            try
            {
                Matrices.GrowPreserving(commands, shader, copyMatrices, matrixStart + matrixCapacity);
                Influences.GrowPreserving(commands, shader, copyInfluences, influenceStart + influenceCapacity);
            }
            finally
            {
                Bind();
            }
            matrixRange.Start = matrixStart;
            matrixRange.Capacity = matrixCapacity;
            influenceRange.Start = influenceStart;
            influenceRange.Capacity = influenceCapacity;
        }

        static int FindStart(List<Range> ranges, Range range, int count)
        {
            if (count <= range.Capacity)
                return range.Start;
            var start = 1;
            var moved = true;
            while (moved)
            {
                moved = false;
                foreach (var other in ranges)
                {
                    if (other == range || other.Capacity == 0 || other.Start + other.Capacity <= start || start + count <= other.Start)
                        continue;
                    start = other.Start + other.Capacity;
                    moved = true;
                }
            }
            return start;
        }

        void Bind()
        {
            Shader.SetGlobalBuffer("_SaSkinMatrices", Matrices.Buffer);
            Shader.SetGlobalBuffer("_SaInfluences", Influences.Buffer);
        }

        public void Dispose()
        {
            Matrices.Dispose();
            Influences.Dispose();
            commands.Release();
        }
    }

    internal sealed class GpuRegistry : IDisposable
    {
        public NativeHashMap<Hash128, RigRecord> Rigs = new NativeHashMap<Hash128, RigRecord>(16, Allocator.Persistent);
        public NativeHashMap<Hash128, int3> Skins = new NativeHashMap<Hash128, int3>(16, Allocator.Persistent);
        public NativeList<GpuBone> Bones = new NativeList<GpuBone>(Allocator.Persistent);
        public NativeList<int2> Hierarchy = new NativeList<int2>(Allocator.Persistent);
        public NativeList<BonePose> Samples = new NativeList<BonePose>(Allocator.Persistent);
        public NativeList<BoneTangent> Tangents = new NativeList<BoneTangent>(Allocator.Persistent);
        public NativeHashMap<Hash128, int> ClipSamples = new NativeHashMap<Hash128, int>(16, Allocator.Persistent);
        public NativeHashMap<Hash128, int> MaskBases = new NativeHashMap<Hash128, int>(16, Allocator.Persistent);
        public NativeList<float> Masks = new NativeList<float>(Allocator.Persistent);
        public NativeList<GpuSkin> SkinTable = new NativeList<GpuSkin>(Allocator.Persistent);
        public NativeList<GpuSkinBone> SkinBones = new NativeList<GpuSkinBone>(Allocator.Persistent);
        public NativeList<uint4> Influences = new NativeList<uint4>(Allocator.Persistent);
        public readonly GpuArray<GpuBone> BoneBuffer = new GpuArray<GpuBone>();
        public readonly GpuArray<BonePose> SampleBuffer = new GpuArray<BonePose>();
        public readonly GpuArray<BoneTangent> TangentBuffer = new GpuArray<BoneTangent>();
        public readonly GpuArray<float> MaskBuffer = new GpuArray<float>();
        public readonly GpuArray<GpuSkin> SkinBuffer = new GpuArray<GpuSkin>();
        public readonly GpuArray<GpuSkinBone> SkinBoneBuffer = new GpuArray<GpuSkinBone>();
        public readonly GpuArray<uint4> InfluenceBuffer = new GpuArray<uint4>();

        public GpuRegistry()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
                InfluenceBuffer.Buffer.SetData(new[] { uint4.zero });
        }

        public void Add(BlobAssetReference<RigBlob> reference)
        {
            ref var rig = ref reference.Value;
            if (Rigs.ContainsKey(rig.Id))
                return;
            var boneCount = rig.Bones.Length;
            int first = Bones.Length;
            Rigs.Add(rig.Id, new RigRecord { BoneBase = first });
            using var depths = new NativeArray<int>(boneCount + 1, Allocator.Temp);
            var counts = depths.AsSpan();
            for (var b = 0; b < boneCount; b++)
            {
                var rest = rig.Bones[b].Rest;
                var mirror = b < rig.Mirror.Length ? rig.Mirror[b] : new BoneMirror { Source = -1, Before = quaternion.identity, After = quaternion.identity };
                var rawParent = rig.Bones[b].Parent;
                var cleanParent = rawParent >= 0 && rawParent < boneCount && rawParent != b ? rawParent : -1;
                uint depth = 0;
                var parent = cleanParent;
                var steps = 0;
                while (parent >= 0 && parent < boneCount && steps < boneCount)
                {
                    depth++;
                    var next = rig.Bones[parent].Parent;
                    if (next == parent)
                    {
                        parent = -1;
                        break;
                    }
                    parent = next;
                    steps++;
                }
                if (parent >= 0 && parent < boneCount)
                {
                    cleanParent = -1;
                    depth = 0;
                }
                counts[(int)depth]++;
                Bones.Add(new GpuBone
                {
                    Parent = cleanParent, RestPosition = rest.Position, RestRotation = rest.Rotation.value, RestScale = rest.Scale,
                    MirrorSource = mirror.Source, MirrorBefore = mirror.Before.value, MirrorAfter = mirror.After.value, Depth = depth
                });
            }
            Hierarchy.ResizeUninitialized(first + boneCount);
            int cursor = first;
            for (var depth = 0; depth < counts.Length; depth++)
            {
                var count = counts[depth];
                counts[depth] = cursor;
                cursor += count;
            }
            for (var b = 0; b < boneCount; b++)
            {
                var bone = Bones[first + b];
                Hierarchy[counts[(int)bone.Depth]++] = new int2(b, bone.Parent);
            }
        }

        public void Add(BlobAssetReference<Clip> reference)
        {
            ref var clip = ref reference.Value;
            if (ClipSamples.ContainsKey(clip.Id))
                return;
            ClipSamples.Add(clip.Id, Samples.Length);
            var baked = clip.Tangents.Length == clip.Samples.Length;
            for (var s = 0; s < clip.Samples.Length; s++)
            {
                Samples.Add(clip.Samples[s]);
                Tangents.Add(baked ? clip.Tangents[s] : default);
            }
            for (var b = 0; b < clip.Reference.Length; b++)
            {
                Samples.Add(clip.Reference[b]);
                Tangents.Add(default);
            }
        }

        public void Add(BlobAssetReference<BoneMask> reference)
        {
            ref var mask = ref reference.Value;
            if (MaskBases.ContainsKey(mask.Id))
                return;
            MaskBases.Add(mask.Id, Masks.Length);
            for (var b = 0; b < mask.Weights.Length; b++)
                Masks.Add(mask.Weights[b]);
        }

        public void Add(BlobAssetReference<SkinBlob> reference) => Add(reference, int.MaxValue);

        public void Add(BlobAssetReference<SkinBlob> reference, int rigBoneCount)
        {
            if (!reference.IsCreated)
                return;
            ref var skin = ref reference.Value;
            if (Skins.ContainsKey(skin.Id) || skin.Bones.Length == 0 || skin.Bones.Length != skin.Bindposes.Length)
                return;
            var maximumBone = -1;
            for (var k = 0; k < skin.Bones.Length; k++)
            {
                if (skin.Bones[k] < 0 || skin.Bones[k] >= rigBoneCount)
                    return;
                maximumBone = math.max(maximumBone, skin.Bones[k]);
            }
            for (var v = 0; v < skin.Influences.Length; v++)
            {
                var packed = skin.Influences[v];
                var indices = new uint4(packed.x & 65535u, packed.x >> 16, packed.y & 65535u, packed.y >> 16);
                if (math.any(indices >= (uint)skin.Bones.Length))
                    return;
            }
            Skins.Add(skin.Id, new int3(SkinTable.Length, Influences.Length, maximumBone));
            SkinTable.Add(new GpuSkin { SkinBoneBase = (uint)SkinBones.Length, SkinBoneCount = (uint)skin.Bones.Length, MeshFromRig = GpuFrame.Pack(skin.MeshFromRig) });
            for (var k = 0; k < skin.Bones.Length; k++)
                SkinBones.Add(new GpuSkinBone { Bone = (uint)skin.Bones[k], Bindpose = GpuFrame.Pack(skin.Bindposes[k]) });
            for (var v = 0; v < skin.Influences.Length; v++)
                Influences.Add(skin.Influences[v]);
        }

        public void Sync(CommandBuffer commands)
        {
            BoneBuffer.Sync(commands, Bones);
            SampleBuffer.Sync(commands, Samples);
            TangentBuffer.Sync(commands, Tangents);
            MaskBuffer.Sync(commands, Masks);
            SkinBuffer.Sync(commands, SkinTable);
            SkinBoneBuffer.Sync(commands, SkinBones);
            InfluenceBuffer.Sync(commands, Influences);
        }

        public void Dispose()
        {
            Rigs.Dispose();
            Skins.Dispose();
            Bones.Dispose();
            Hierarchy.Dispose();
            Samples.Dispose();
            Tangents.Dispose();
            ClipSamples.Dispose();
            MaskBases.Dispose();
            Masks.Dispose();
            SkinTable.Dispose();
            SkinBones.Dispose();
            Influences.Dispose();
            BoneBuffer.Dispose();
            SampleBuffer.Dispose();
            TangentBuffer.Dispose();
            MaskBuffer.Dispose();
            SkinBuffer.Dispose();
            SkinBoneBuffer.Dispose();
            InfluenceBuffer.Dispose();
        }
    }

    internal sealed class GpuPipeline : IDisposable
    {
        static readonly int BonesId = Shader.PropertyToID("_Bones");
        static readonly int SamplesId = Shader.PropertyToID("_Samples");
        static readonly int TangentsId = Shader.PropertyToID("_Tangents");
        static readonly int MasksId = Shader.PropertyToID("_Masks");
        static readonly int InstancesId = Shader.PropertyToID("_Instances");
        static readonly int MotionsId = Shader.PropertyToID("_Motions");
        static readonly int SkinsId = Shader.PropertyToID("_Skins");
        static readonly int SkinBonesId = Shader.PropertyToID("_SkinBones");
        static readonly int SkinJobsId = Shader.PropertyToID("_SkinJobs");
        static readonly int OffsetsId = Shader.PropertyToID("_Offsets");
        static readonly int PosesId = Shader.PropertyToID("_Poses");
        static readonly int SkinMatricesId = Shader.PropertyToID("_SkinMatrices");
        static readonly int InstanceCountId = Shader.PropertyToID("_InstanceCount");
        static readonly int SkinJobCountId = Shader.PropertyToID("_SkinJobCount");
        static readonly int DispatchWidthId = Shader.PropertyToID("_DispatchWidth");
        static readonly int GlobalSkinMatricesId = Shader.PropertyToID("_SaSkinMatrices");
        static readonly int GlobalInfluencesId = Shader.PropertyToID("_SaInfluences");
        static readonly int PaletteCopiesId = Shader.PropertyToID("_PaletteCopies");
        static readonly int SourceId = Shader.PropertyToID("_Source");
        static readonly int DestinationId = Shader.PropertyToID("_Destination");
        static readonly int CopyCountId = Shader.PropertyToID("_CopyCount");
        static readonly int CopyDirectionId = Shader.PropertyToID("_CopyDirection");

        public readonly GpuRegistry Registry = new GpuRegistry();
        public readonly GpuArray<GpuInstance> Instances = new GpuArray<GpuInstance>();
        public readonly GpuArray<GpuMotion> Motions = new GpuArray<GpuMotion>();
        public readonly GpuArray<float4x4> Poses = new GpuArray<float4x4>();
        public readonly GpuArray<GpuSkinJob> SkinJobs = new GpuArray<GpuSkinJob>();
        public readonly GpuArray<BonePose> Offsets = new GpuArray<BonePose>();
        public readonly GpuArray<GpuPaletteCopy> PaletteCopies = new GpuArray<GpuPaletteCopy>();
        public readonly GpuArray<float4x4> PaletteScratch = new GpuArray<float4x4>();
        public readonly GpuArray<float4x4> SkinMatrices;
        readonly GpuSkinResources sharedSkin;
        readonly GpuSkinResources.Range matrixRange;
        readonly GpuSkinResources.Range influenceRange;
        int uploadedInfluences;

        internal GraphicsBuffer SharedInfluenceBuffer => sharedSkin?.Influences.Buffer;

        public int MatrixOffset => sharedSkin != null ? matrixRange.Start - 1 : 0;
        public int InfluenceOffset => influenceRange?.Start ?? 0;
        readonly CommandBuffer commands = new CommandBuffer { name = "SA" };
        readonly ComputeShader shader = Resources.Load<ComputeShader>("SA/Animation");
        readonly int evaluateKernel;
        readonly int evaluateWideKernel;
        readonly int evaluateLargeKernel;
        readonly int skinKernel;
        readonly int copyMatricesKernel;
        readonly int copyPaletteKernel;

        public GpuPipeline() : this(false) { }

        public GpuPipeline(bool shareSkin)
        {
            if (shareSkin)
            {
                matrixRange = new GpuSkinResources.Range();
                influenceRange = new GpuSkinResources.Range();
                sharedSkin = GpuSkinResources.Acquire(shader, matrixRange, influenceRange);
            }
            SkinMatrices = sharedSkin != null ? sharedSkin.Matrices : new GpuArray<float4x4>();
            evaluateKernel = shader.FindKernel("EvaluatePose");
            evaluateLargeKernel = shader.FindKernel("EvaluatePoseLarge");
            evaluateWideKernel = evaluateLargeKernel;
            if (shader.HasKernel("EvaluatePoseWide"))
            {
                int wide = shader.FindKernel("EvaluatePoseWide");
                if (shader.IsSupported(wide)) evaluateWideKernel = wide;
            }
            skinKernel = shader.FindKernel("Skin");
            copyMatricesKernel = shader.FindKernel("CopySkinMatrices");
            copyPaletteKernel = shader.FindKernel("CopyPaletteRanges");
        }

        public void ReserveSkin(int matrixCount)
        {
            if (sharedSkin == null)
                return;
            var previous = influenceRange.Start;
            sharedSkin.Reserve(matrixRange, matrixCount - 1, influenceRange, Registry.Influences.Length);
            if (previous != influenceRange.Start)
                uploadedInfluences = 0;
        }

        public void Execute(NativeArray<GpuInstance> instances, NativeArray<GpuMotion> motions, NativeArray<float4x4> cpuPoses, int gpuPoseCount, NativeArray<GpuSkinJob> skinJobs, int skinMatrixCount, NativeArray<BonePose> offsets, bool uploadSkinJobs = true, int maxRigBones = int.MaxValue, NativeArray<GpuPaletteCopy> paletteCopies = default)
        {
            var hasCopies = paletteCopies.IsCreated && paletteCopies.Length > 0;
            if (sharedSkin == null)
            {
                if (hasCopies)
                    SkinMatrices.GrowPreserving(commands, shader, copyMatricesKernel, skinMatrixCount);
                else
                    SkinMatrices.Reserve(skinMatrixCount);
            }
            commands.Clear();
            Registry.Sync(commands);
            Instances.Reserve(instances.Length);
            Motions.Reserve(motions.Length);
            Poses.Reserve(gpuPoseCount + cpuPoses.Length);
            var skinJobsReallocated = SkinJobs.Reserve(skinJobs.Length);
            Offsets.Reserve(offsets.Length);
            if (sharedSkin != null && uploadedInfluences < Registry.Influences.Length)
            {
                commands.SetBufferData(sharedSkin.Influences.Buffer, Registry.Influences.AsArray(), uploadedInfluences,
                    InfluenceOffset + uploadedInfluences, Registry.Influences.Length - uploadedInfluences);
                uploadedInfluences = Registry.Influences.Length;
            }
            if (hasCopies)
            {
                var scratchTotal = 0;
                for (var i = 0; i < paletteCopies.Length; i++)
                {
                    var copy = paletteCopies[i];
                    copy.ScratchBase = (uint)scratchTotal;
                    paletteCopies[i] = copy;
                    scratchTotal += (int)copy.Count;
                }
                PaletteCopies.Reserve(paletteCopies.Length);
                PaletteScratch.Reserve(scratchTotal);
                PaletteCopies.Write(commands, paletteCopies, 0, paletteCopies.Length);
            }
            Instances.Write(commands, instances, 0, instances.Length);
            Motions.Write(commands, motions, 0, motions.Length);
            Poses.Write(commands, cpuPoses, gpuPoseCount, cpuPoses.Length);
            if (uploadSkinJobs || skinJobsReallocated)
                SkinJobs.Write(commands, skinJobs, 0, skinJobs.Length);
            Offsets.Write(commands, offsets, 0, offsets.Length);
            commands.BeginSample("SA.GPU");
            if (instances.Length > 0)
            {
                var eval = maxRigBones <= 64 ? evaluateKernel : maxRigBones <= 128 ? evaluateWideKernel : evaluateLargeKernel;
                Bind(eval, BonesId, Registry.BoneBuffer.Buffer);
                Bind(eval, SamplesId, Registry.SampleBuffer.Buffer);
                Bind(eval, TangentsId, Registry.TangentBuffer.Buffer);
                Bind(eval, MasksId, Registry.MaskBuffer.Buffer);
                Bind(eval, InstancesId, Instances.Buffer);
                Bind(eval, MotionsId, Motions.Buffer);
                Bind(eval, OffsetsId, Offsets.Buffer);
                Bind(eval, PosesId, Poses.Buffer);
                var evalWidth = math.min(instances.Length, 65535);
                var evalHeight = (instances.Length + evalWidth - 1) / evalWidth;
                commands.SetComputeIntParam(shader, InstanceCountId, instances.Length);
                commands.SetComputeIntParam(shader, DispatchWidthId, evalWidth);
                commands.DispatchCompute(shader, eval, evalWidth, evalHeight, 1);
            }
            if (hasCopies)
            {
                var copyWidth = math.min(paletteCopies.Length, 65535);
                var copyHeight = (paletteCopies.Length + copyWidth - 1) / copyWidth;
                commands.SetComputeIntParam(shader, CopyCountId, paletteCopies.Length);
                commands.SetComputeIntParam(shader, DispatchWidthId, copyWidth);

                Bind(copyPaletteKernel, PaletteCopiesId, PaletteCopies.Buffer);
                Bind(copyPaletteKernel, SourceId, SkinMatrices.Buffer);
                Bind(copyPaletteKernel, DestinationId, PaletteScratch.Buffer);
                commands.SetComputeIntParam(shader, CopyDirectionId, 0);
                commands.DispatchCompute(shader, copyPaletteKernel, copyWidth, copyHeight, 1);

                Bind(copyPaletteKernel, PaletteCopiesId, PaletteCopies.Buffer);
                Bind(copyPaletteKernel, SourceId, PaletteScratch.Buffer);
                Bind(copyPaletteKernel, DestinationId, SkinMatrices.Buffer);
                commands.SetComputeIntParam(shader, CopyDirectionId, 1);
                commands.DispatchCompute(shader, copyPaletteKernel, copyWidth, copyHeight, 1);
            }
            if (skinJobs.Length > 0)
            {
                Bind(skinKernel, SkinsId, Registry.SkinBuffer.Buffer);
                Bind(skinKernel, SkinBonesId, Registry.SkinBoneBuffer.Buffer);
                Bind(skinKernel, SkinJobsId, SkinJobs.Buffer);
                Bind(skinKernel, PosesId, Poses.Buffer);
                Bind(skinKernel, SkinMatricesId, SkinMatrices.Buffer);
                var skinWidth = math.min(skinJobs.Length, 65535);
                var skinHeight = (skinJobs.Length + skinWidth - 1) / skinWidth;
                commands.SetComputeIntParam(shader, SkinJobCountId, skinJobs.Length);
                commands.SetComputeIntParam(shader, DispatchWidthId, skinWidth);
                commands.DispatchCompute(shader, skinKernel, skinWidth, skinHeight, 1);
            }
            commands.EndSample("SA.GPU");
            if (sharedSkin == null)
            {
                commands.SetGlobalBuffer(GlobalSkinMatricesId, SkinMatrices.Buffer);
                commands.SetGlobalBuffer(GlobalInfluencesId, Registry.InfluenceBuffer.Buffer);
            }
            Graphics.ExecuteCommandBuffer(commands);
        }

        void Bind(int kernel, int id, GraphicsBuffer buffer) => commands.SetComputeBufferParam(shader, kernel, id, buffer);

        public void Dispose()
        {
            Registry.Dispose();
            Instances.Dispose();
            Motions.Dispose();
            Poses.Dispose();
            SkinJobs.Dispose();
            Offsets.Dispose();
            PaletteCopies.Dispose();
            PaletteScratch.Dispose();
            if (sharedSkin == null)
                SkinMatrices.Dispose();
            else
                sharedSkin.Release(matrixRange, influenceRange);
            commands.Release();
        }
    }
}
