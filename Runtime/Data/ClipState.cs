using Unity.Entities;
using PortableClipState = SA.Animation.ClipState;

namespace SA
{
    public enum ClipMode : byte { Override, Additive }

    public enum Wrap : byte { Loop, Clamp, PingPong }

    public readonly struct ClipId
    {
        public readonly ushort Index;

        internal ClipId(ushort index) => Index = index;

        public static ClipId None => new ClipId(ushort.MaxValue);
        public bool IsNone => Index == ushort.MaxValue;
        public bool Is(ClipId other) => Index == other.Index;
    }

    public readonly struct MaskId
    {
        public readonly ushort Index;

        internal MaskId(ushort index) => Index = index;

        public static MaskId Full => new MaskId(0);
        public static MaskId None => new MaskId(ushort.MaxValue);
        public bool IsNone => Index == ushort.MaxValue;
        public bool Is(MaskId other) => Index == other.Index;
    }

    [InternalBufferCapacity(4)]
    public struct ClipState : IBufferElementData
    {
        public ClipId Clip;
        public byte Layer;
        public ClipMode Mode;
        public MaskId Mask;
        public Wrap Wrap;
        public bool Synced;
        public bool Mirror;
        public float Phase;
        public float Speed;
        public float Weight;
        public float Fade;
        public float FadeRate;
    }

    readonly struct ClipStateAccess : SA.Animation.IPlaybackState<ClipState>
    {
        public PortableClipState Read(in ClipState entry) => new PortableClipState
        {
            Clip = new SA.Animation.ClipIndex(entry.Clip.Index),
            Layer = entry.Layer,
            Mode = (SA.Animation.ClipMode)entry.Mode,
            Mask = new SA.Animation.MaskIndex(entry.Mask.Index),
            Wrap = (SA.Animation.Wrap)entry.Wrap,
            Synced = entry.Synced ? (byte)1 : (byte)0,
            Phase = entry.Phase,
            Speed = entry.Speed,
            Weight = entry.Weight,
            Fade = entry.Fade,
            FadeRate = entry.FadeRate
        };

        public bool Mirrored(in ClipState entry) => entry.Mirror;

        public void Write(ref ClipState entry, in PortableClipState state, bool mirrored)
        {
            entry.Clip = new ClipId(state.Clip.Value);
            entry.Layer = state.Layer;
            entry.Mode = (ClipMode)state.Mode;
            entry.Mask = new MaskId(state.Mask.Value);
            entry.Wrap = (Wrap)state.Wrap;
            entry.Synced = state.Synced != 0;
            entry.Mirror = mirrored;
            entry.Phase = state.Phase;
            entry.Speed = state.Speed;
            entry.Weight = state.Weight;
            entry.Fade = state.Fade;
            entry.FadeRate = state.FadeRate;
        }
    }

    public readonly struct PlayOptions
    {
        public readonly byte Layer;
        public readonly ClipMode Mode;
        public readonly MaskId Mask;
        public readonly Wrap Wrap;
        public readonly float Speed;
        public readonly bool Restart;
        public readonly bool Mirror;

        public PlayOptions(byte layer, ClipMode mode, MaskId mask, Wrap wrap, float speed, bool restart, bool mirror = false)
        {
            Layer = layer;
            Mode = mode;
            Mask = mask;
            Wrap = wrap;
            Speed = speed;
            Restart = restart;
            Mirror = mirror;
        }

        public static PlayOptions Default => new PlayOptions(0, ClipMode.Override, MaskId.Full, Wrap.Loop, 1f, false);

        public PlayOptions WithLayer(byte layer) => new PlayOptions(layer, Mode, Mask, Wrap, Speed, Restart, Mirror);
        public PlayOptions WithMode(ClipMode mode) => new PlayOptions(Layer, mode, Mask, Wrap, Speed, Restart, Mirror);
        public PlayOptions WithMask(MaskId mask) => new PlayOptions(Layer, Mode, mask, Wrap, Speed, Restart, Mirror);
        public PlayOptions WithWrap(Wrap wrap) => new PlayOptions(Layer, Mode, Mask, wrap, Speed, Restart, Mirror);
        public PlayOptions WithSpeed(float speed) => new PlayOptions(Layer, Mode, Mask, Wrap, speed, Restart, Mirror);
        public PlayOptions WithRestart(bool restart) => new PlayOptions(Layer, Mode, Mask, Wrap, Speed, restart, Mirror);
        public PlayOptions WithMirror(bool mirror) => new PlayOptions(Layer, Mode, Mask, Wrap, Speed, Restart, mirror);
    }
}
