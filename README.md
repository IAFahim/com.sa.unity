SA - Simple Animation
=====================

Skeletal animation for unmanaged ECS (Entities 6.7, Unity 7000.0).
One list of `ClipState` per character is the whole animation state.
No state machines, no parameters, no graphs.

Setup
-----

0. Add the portable motion bridge to the project's `Packages/manifest.json`, next to this package: `"com.sa.motion.unity": "<path or git url of sa-motion>/packages/com.sa.motion.unity"`. `SA.Runtime` references it.

1. Select a model, prefab or scene character and run `Tools/SA/Set Up Character`. For physics use `Tools/SA/Set Up Ragdoll` from the Reactions package. Selecting an asset creates an SA prefab; the imported model is preserved.
2. Drop additional models, Animator Controllers or folders into **Animation packs**. Clips, the Avatar, skin bones and materials are discovered. Runtime playback uses ECS without Animator Controller evaluation.
3. Choose **Start animation**, **In place by default**, **Smooth transitions**, and optionally **Plant feet on ground**. Smooth transitions and foot IK enable CPU bones automatically. Foot IK needs the Reactions package and Unity Physics ground colliders.
4. Put the resulting prefab in a subscene and press Play.

Open **Resolved animations** to rename a clip or toggle **In place** for it. Packs may contain clips with the same name: later entries get a source-qualified name; changing that name does not duplicate their sampled data. Imported source clips are preserved. Humanoid animation packs use the character's Humanoid Avatar; generic clips require a compatible hierarchy.

Bone overrides, masks, sample rate and engine selection live under **Advanced**. The setup action keeps textures, colors and every material slot. A material on a URP Shader Graph keeps its graph: setup writes a skinned copy to `Assets/SA/Shaders/<graph guid>/` that passes the graph's vertex position, normal and tangent through `Skin_float` from `Runtime/Shaders/Skinning.hlsl` and adds the `_SaSkin` per-instance property, leaving every other node as it was. Other materials use the bundled URP skinning shader.

Why the conversion: a `SkinnedMeshRenderer` is always baked by someone else's deformation pipeline. A `MeshRenderer` goes through the standard Entities Graphics baker and SA owns the skinning.

Shared-family rigs
------------------

In **Shared Family Authoring**, **Bones** defaults to **Entities**. Select **PoseOnly** for rigs whose bones are only used for skinning. Select **Entities** for Shape, foot planting, pose features, or rigid renderers attached to bones. Both settings expose the evaluated pose through `SharedFamilyPose`.

Shape and shared playback use the same Avatar calibration for a Humanoid target. If a definition created from a posed skeleton reports a different target rig ID, regenerate the definition against the calibrated family, then rebake the SubScene. Existing definitions are never rewritten on import.

Call `SharedFamilyControl.SetCulled(entityManager, rig, true)` to advance a shared-family rig's clip clock while holding its last pose and skin. Call it with `false` to evaluate the current clip time on the next animation update. Culling applies to shared-family rigs in both bone modes. Shape rigs keep evaluating while their Shape component is active.

Other rigs
----------

Call `RigControl.SetCulled(entityManager, rig, true)` to keep a CPU or GPU rig's clips advancing while its pose and skin palette stay frozen. `RigControl.IsCulled` reports the flag, and `SetCulled(..., false)` evaluates the current clip time on the next animation update. Three differences from shared-family culling:

- A skin culled before its first palette was written draws unskinned, in bind pose. Shared-family rigs hold their rest palette instead.
- A transition that was blending when the rig was culled stays frozen and resumes from the same point when the rig is unculled.
- Transition requests made while culled wait and start on uncull.

`RigControl.EnableGpuSkinning` adds the GPU pose slot to a rig from ECS code, without going through the authoring setup.

For a rig that only needs a skin palette, add `CpuPaletteSampling` to sample clips and compose the skeleton in the Burst skinning job. Remove it to switch back to compute sampling. This preserves clip state and uses the same GPU skin pass in both modes. The CPU option needs no bone entities, uses a parent-first order cached per rig, and supports masks, mirroring, additive layers and inertial offsets. Rigs with `BoneEntity` or `SharedTimeline` retain their existing paths. Both paths require a compute-capable graphics device for drawing. Check performance on the target device with the same visible rigs and geometry.

Use
---

```csharp
void Execute(in DynamicBuffer<ClipAsset> assets, ref DynamicBuffer<ClipState> states, in Speed speed)
{
    var clips = new FixedList64Bytes<ClipId> { Names.Clip(assets, "Idle"), Names.Clip(assets, "Walk"), Names.Clip(assets, "Run") };
    Span<float> weights = stackalloc float[3];
    BlendSpace.Linear(stackalloc float[] { 0f, 2f, 5f }, speed.Value, weights);
    Playback.Blend(ref states, clips.AsReadOnlySpan(), weights, 0.2f, PlayOptions.Default);
}
```

Commands state the desired end state of a layer, so calling them every frame is correct.

| Call | Meaning |
|------|---------|
| `Play(clip, options)` | the layer plays this clip now |
| `CrossFade(clip, seconds, options)` | the layer fades to this clip |
| `Blend(clips, weights, seconds, options)` | phase-synced weighted blend |
| `Stop(layer, seconds)` | the layer fades out |
| `IsPlaying`, `NormalizedTime`, `HasFinished` | queries |
| `BlendSpace.Linear / Cartesian / Directional` | weights for `Blend` |
| `Names.Clip / Mask / Bone` | lookups, `None` on a miss |

`PlayOptions` carries layer, mode (`Override` or `Additive`), mask, wrap (`Loop`, `Clamp`, `PingPong`) and speed. Speed 0 pauses. `TimeScale` scales one character.

`PlayOptions.WithMirror(true)` plays a clip reflected left to right, so a right-hand stab becomes a left-hand one with no second clip. The **Mirror** tick next to a clip in **Resolved animations** does the same for every play of that clip; the two flip each other, so a clip ticked Mirror plays unmirrored with `WithMirror(true)`. Each bone plays its partner's motion reflected across the character's left/right plane and turned into its own rest frame, so a rig whose arms rest asymmetrically still mirrors cleanly. Partners come from the Humanoid Avatar's Left/Right bones, then from names that swap the side word (`LeftArm`/`RightArm`, `Bip001 L Thigh`/`Bip001 R Thigh`, `thigh_l`/`thigh_r`, `Hand.L`/`Hand.R`), then from the bone at the reflected rest position. A bone nothing pairs with mirrors onto itself when it hangs from the root or from a centre bone, so a prop such as Neophyte's scythe moves to the other side with the body. A rotation cannot mirror a mesh, so such a prop off the centre plane that carries its own mesh is flipped across the mesh's thinnest local axis: a flat prop (a scythe, a sword, a shield) lands on its mirror image. A bone under a parent that mirrors onto another bone keeps its own pose, so a sword held in one hand stays in that hand and follows it. Mirroring costs one sample and two quaternion products per bone on both engines.

Shared data
-----------

Skeletons, sampled clips and masks are separate immutable blobs. Characters with compatible skeletons share each clip independently: Idle/Walk/Run and Idle/Walk/Run/Attack require four clip datasets. Reordering clips or changing masks keeps existing clip data. The GPU registry uploads each unique asset once, apart from buffer growth, and retains it until its world is disposed.

`Rig.Value` contains only skeleton data. `ClipAsset` and `MaskAsset` buffers contain small references; each character owns its playback states and output pose. Look up clips with `Names.Clip(assets, name)` and masks with `Names.Mask(masks, name)`. Clip and mask IDs are local to those tables.

With skins, the skeleton includes the skin/Avatar skeleton branches and their descendants, including unskinned sockets and helpers. ExtraBones is an optional override. Without skins, all descendants are included. Clip lists never select the skeleton.

Sharing requires matching hierarchy/rest pose, clip source/sub-asset/content, sampling rate and sampler context, including Avatar and additive reference. Different compatible character placements do not duplicate generic clips. See `Documentation~/sharing.md` for migration and cache limits.

The algebra
-----------

Layers compose in ascending order. Per bone, override states of a layer form a weighted mean that is lerped over the pose below by `min(1, total weight)`. Additive states add `Delta(sample, reference)`, where the reference is the clip's first frame. `Evaluation.Bone` is the whole rule; the compute kernel mirrors it line for line.

For override rotations, the clip with the greatest effective weight (including fade and bone mask) anchors the quaternion hemisphere. The lowest clip index wins ties. Portable CPU, Unity CPU and compute use the same rule. Rotations spread over more than half a turn have no well-defined mean, so the pose can jump when the anchor changes.

Engines
-------

| | `Engine.Gpu` | `Engine.Cpu` |
|-|--------------|--------------|
| bone entities | none | one per bone, `PoseDriven` enabled |
| pose computed by | compute kernel | `CpuPoseSystem` |
| skinning input | kernel pose | bone `LocalToWorld` |
| take over a bone | no | disable `PoseDriven` or write after `CpuPoseSystem` in `PoseConstraintSystemGroup` |

Both engines skin through the same vertex function. For a dispatch of at least 4,096 rigs with at most 64 bones each, the GPU can compose ancestors in doubling steps in workgroup memory. Rigs with eight bones or fewer or with live transition offsets use the direct parent walk. The 65–128 bone path still uses 64 threads on supported hardware.

Transitions without transition clips
------------------------------------

Tick `Inertialize` on a `RigAuthoring`. The rig then carries a `TransitionIntent` buffer (one entry per layer that has asked for a transition). A CPU rig adds one `BoneTransition` per bone (248 bytes each). A GPU rig adds one `GpuBoneTransition` per bone (280 bytes each) and the clip states of its last two frames; a Burst job computes each bone's decaying offset just before skinning, and the compute kernel adds it to the evaluated pose, so a switching character stays on the GPU. Because the offset is computed from the clip states about to be drawn, a request made anywhere before rendering, even after the simulation group, is smoothed on the frame it first shows.

```csharp
TransitionPlayback.Play(ref states, ref intents, key: 7, Names.Clip(assets, "Run"), seconds: 0.3f, PlayOptions.Default);
```

A new key cuts to the destination and the pose then decays from where it was. Each layer keeps its own request, and a switch smooths only the bones its mask covers, so an upper-body clip change leaves the legs alone. `TransitionPlayback.Inertialize` smooths the whole body from where it is now, for example when physics hands a ragdoll back. The blend runs on the character's clock (frame time x `TimeScale`), so a slowed or paused character keeps its blend in step with its clips. The same key again only updates speed and weights, so calling it every frame is correct. Reusing a key for a different clip set returns `RequestDecision.Misuse` and changes nothing. `TransitionPlayback.Blend` takes the same arguments plus weights, so locomotion blends keep working inside one request.

How long to blend. An inertialized switch eases in and out, so halfway through it moves about 1.9 times as fast as a linear cross-fade of the same length. The new clip also plays at full speed from the first frame instead of fading in. To move about as fast as a Unity cross-fade, give it about 1.9 times the cross-fade's length. Measured on the Vex dual sword pack (2 characters, 14 switches, GPU path, `run_pack.py --transitions`), against the rule "no switch moves a bone faster in one frame than Unity's cross-fade or the clips' own motion nearby": SA at 0.5625 s beside Unity's 0.3 s passed 11 of 14 switches, and SA at 0.3 s passed 8. The three that still fail are switches where the new clip itself moves that fast in its first frames. Each bone's translation offset decays in rig space, held to its parent's pose at the switch, so a prop far from its parent (a thrown sword) flies straight back instead of swinging with the arm.

Limits
------

`TransitionPlayback.PlaySynced` carries the gait phase into an incoming looping clip, useful for Walk/Run/Sprint. Ordinary `Play` keeps its restart semantics for one-shot actions.

The optional `com.sa.unity.ik` package supplies head look-at and two-bone target constraints. Reactions adds ground-aware foot planting and hit-flinch playback on a separate upper-body layer.

No extracted gameplay root motion, animation events, blend shapes, generic cross-skeleton retargeting or attachments to GPU rigs. In-place baking removes horizontal travel while preserving vertical movement; it does not move the gameplay entity.
Meshes need `baseVertex` 0 and at most 4 influences per vertex are kept.
GPU rigs are one 64-thread group per character. Rigs of up to 64 bones evaluate one bone per thread with the pose and matrices in shared memory; larger rigs stride the 64 threads across their bones. See `Documentation~/benchmark.md` for measured cost.
