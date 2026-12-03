0.3.8
-----

- `SkinningSystem` switches itself off on the Null graphics device (`-nographics`). `SystemInfo.supportsComputeShaders` still reports true there, so the system built its GPU pipeline in every world, found no `EvaluatePose` kernel and logged an error that failed other libraries' tests in the same project (sv, tl.unity, tl.unity.ui and bond, seen in IAFahim/studio). The GPU tests skip on that device, and the TextMesh Pro shader-graph test skips when `com.unity.ugui` is not installed.
- GPU rigs support inertialized transitions. Ticking `Inertialize` no longer moves a rig to the CPU engine: the rig keeps one `GpuBoneTransition` per bone and the clip states of its last two frames, `GpuTransitionSystem` builds each bone's offset from the pose those frames produced and decays it on the character's clock, and the evaluate kernel adds the offset to the bone before building its model matrix. `GpuTransitionSystem` runs in the presentation group just before `SkinningSystem`, so a request made after the simulation group is smoothed on the frame it is drawn instead of showing the new clip raw for one frame. Rigs that are not switching upload nothing extra. The GPU path produces the same pose as the CPU path frame by frame through switches, interruptions, masked upper-layer switches and pauses.
- Inertialized transitions are per layer. `TransitionIntent` is now a buffer with one entry per layer, holding that layer's request, mask and blend time; `TransitionPlayback.Play`, `PlaySynced` and `Blend` take the buffer. A switch smooths only the bones the layer's mask covers, so a hit flinch on the upper body no longer re-blends the legs, and two layers that change in the same frame no longer restart each other's blend. `TransitionPlayback.Inertialize(ref intents, seconds)` smooths the whole body. The blend clock moved into each `BoneTransition`.
- The inertial blend clock runs on the character's time (frame time x `TimeScale`), not the world's, so a slowed or paused character no longer finishes its blend while its clip is still crawling. A finished blend returns the destination pose directly and only keeps recording velocity for the next switch.
- Playback between baked samples follows the clip's curves instead of a straight line. The bake records each bone's slope on both sides of every sample from Unity's curves, packed as halves in `Clip.Tangents`, and `Sampling.At` and the GPU evaluate kernel blend neighbouring samples with a cubic Hermite through those slopes. Each slope is read at a full and a half step: a change that does not shrink with the step is a hard cut (an infinite-tangent key) and keeps a one-frame blend with no overshoot, so a bone that swings out and back between two equal samples still follows its curve. Clips baked before this change have no tangents and still blend linearly. Measured against `SampleAnimation` at 240 Hz, Fantasy Iron Golem's 14 clips at 24 Hz went from up to 6.80 deg and 9.32 cm off to at most 0.14 deg and 0.12 cm.
- Bones a clip turns with `m_LocalRotation` curves take their slopes and cuts from those curves. Unity evaluates each component's cubic and normalizes, so a slope read from the sampled pose loses the part along the quaternion, and the fixed cut threshold read a fast smooth swing as a cut and fell back to a straight line. Guardians Bundle I's Cultist swings a flail whose chain links are bones that turn up to 160 deg in one 25 Hz frame: 16 of its 18 clips missed Unity by 13 to 27 deg on the chain bones, and all 18 now stay within 0.024 deg and 0.009 cm of `SampleAnimation` at 240 Hz. A curve's slope is used only where it matches the slope of Unity's own sampled playback: a clip imported with Optimal compression can play a curve as dense samples blended linearly, which the editor curves do not show (Guardians Bundle I's Troll `Attack1` missed by 5.96 deg on `Shoulder.L` until this check, 0.042 deg after). Other bones count a change as a cut only when it also keeps most of its size between a half and a full step.
- A rig with `SampleRate` 0 bakes each clip at its own rate, then also samples Unity halfway between samples; where playback would miss Unity's pose there by more than 0.05 deg or 0.5 mm (outside cuts), that clip is baked again at twice the rate, up to 4x. Euler-angle curves (`localEulerAnglesRaw`) take a path between keys that no cubic through quaternion samples follows when a bone turns far in one frame: Guardians Bundle I's beast `Attack1` missed by 2.6 deg on `AappleLower` at 25 Hz and stays within 0.012 deg at 100 Hz. An explicit `SampleRate` is kept as set.
- Clip frame count no longer gains a frame when an FBX clip length lands a float step above a whole frame (0.93335 s at 60 Hz is 56.001 frames): the extra frame stretched playback by up to one frame by clip end, which read 10.4 deg on the head in Frank Slash Pack `GreatSword_Die03`. `RigBuilder.FrameCount` absorbs up to 0.01-0.05 frames of overshoot; the clip key now includes the frame count, so cached clip blobs rebake. A `SampleRate` of 0 or less uses the clip's own frame rate (30 when it has none).
- Clips that share a name across files in one deep folder no longer fail to bake with "two clips resolve to the same name". A name past 60 characters is shortened with a hash suffix, and that hash kept only the first 61 bytes of the asset path, so in Frank Slash Pack all 32 whip clips repeated in `Frank_Whip_Weapon_Animation.FBX` and `Frank_Whip_Weapon_Animation 1.FBX` got the same suffix. The suffix now hashes the clip's asset GUID and local file id, which also keeps it the same across Editor sessions.
- Transforms that clips animate but no skin uses (sword roots, props) join the skeleton, so their motion plays.
- A `MeshRenderer` under a bone skins rigidly to that bone (one bone, no bindposes, weight 1).
- Root transform motion is sampled with the rig at the origin, so a character placed away from the origin plays the same clip.
- Render bounds grow by every clip's bone motion envelope, so a far-travelling clip is not culled.
- Converted materials copy the URP Lit inputs (workflow, metallic or specular maps, smoothness channel, normal, parallax, occlusion, emission, detail maps, cull, highlights, reflections, shadows) and refresh an existing SA material instead of keeping stale values.
- A Humanoid model whose clips are all Generic no longer gets the Humanoid avatar.
- A material on a URP Shader Graph keeps its graph. Setup writes a skinned copy of the graph to `Assets/SA/Shaders/<graph guid>/`: a Custom Function node calls `Skin_float` between the vertex inputs (or whatever the graph already fed its vertex blocks) and the Position, Normal and Tangent blocks, and the copy gains the `_SaSkin` property. The SA material copies every property of the original. Such a material used to become SA Skinned Lit and lose everything its graph computed: Low Poly Medieval Fantasy Heroes tints each hero from one RGB mask texture in its graph, and the heroes rendered the raw mask colors. A graph that does not target URP, or whose copy does not compile, still converts to Skinned Lit. The package now depends on `com.unity.nuget.newtonsoft-json` to edit the graph file.

0.3.7
-----

- `ShapeAuthoring` no longer appears in **Add Component**: SA.Shape (SH4 physical sync, wardrobe validation) is not part of the sa-inbetween designer playtest, so a designer setting up a character for Inbetween cannot add a half-built feature by accident. Existing scenes, prefabs and code that add the component are unchanged.

0.3.6
-----

- Unity jump rule: the probe also tests the windows of one top-rate step that straddle a clip frame's ends (one half-step before and after the frame), and a window over 90 deg leaves out every frame it overlaps. A spin that peaks at a frame boundary no longer leaves its tail in the next frame's in-between: `EllenCombo3` RightEye 28.4 to 0.43 deg, `KnockDown_Front` Head 5.75 to 1.28 deg; every left-out frame on the corpus still has a muscle beyond its limit. Test `JumpRuleCoversATurnThatCrossesAFrameBoundary`.
- SA.Tests compile again: `TestRigs` no longer imports `UnityEngine` next to `Unity.Entities` (`Hash128` was ambiguous in 0.3.5).
- `docs/clip-sweep.md`: final 9-character sweep of all 1382 Humanoid clips and fixed-rate 1x/2x/4x rows under the new rule.

0.3.1 to 0.3.5
--------------

- Per-bone twist option: `FamilyClips.TryPlan(character, HumanoidTwist.PerBone, ...)` and `SharedFamilyAuthoring.Twist` sample a Humanoid clip through a copy of the avatar whose upper/lower arm and leg twist settings are 1, so each twist muscle turns its own bone only. That is how engines that ignore the avatar twist settings play Humanoid clips; the default (`HumanoidTwist.Avatar`) stays Unity's Animator. `FamilyRigPlan` is now `IDisposable` (it owns that hidden avatar); `FamilyClips.PerBoneTwistAvatar` and `FamilyClips.SamplingCopy` are public. `FamilyClipSweep.Run` takes the twist mode.
- Unity jump rule: an in-between interval is left out only when Unity itself turns a mapped bone more than 90 deg within one sample step of the top rate (1/(8 x clip fps) s), measured by `FamilyClips.TryUnityJumps` inside every clip frame whose sampled path exceeds 90 deg. The old rule (90 deg along a whole clip frame) also left out fast spins that 4x and 8x follow; those now raise the sample rate like any other motion.
- `FamilyClipSweep` reports where each left-out jump comes from in the clip's own curves (`jump_kinds`, `jump_evidence`: the muscles of the jumping bone and its parents, their range in that frame, the largest value and the root turn; `FamilyClipSweep.SourceOf`).
- `PlayModeConformance.BuildScene(..., perBoneTwist)` adds a per-bone-twist SA rig per character, `Measure` compares every rig against Unity with the avatar as imported and with per-bone twist, and every other driver against both SA rigs; `HumanoidClips(folders)` lists the corpus in sweep order for batching.
- GPU readback tests are skipped with the reason on OpenGLCore, where compute results read back in a batchmode Editor came back stale in measured runs; run the Editor on Vulkan to test the GPU path.

- Adaptive sampling is the default for `FamilyClips.TrySample`/`TryConvert` and the shared-family baker: each clip starts at its own frame rate and doubles (up to 8x) until Unity's pose halfway between samples is within 1.5 deg (`FamilyClips.InBetweenDegrees`), leaving out Unity's own jumps (a bone turning more than 90 deg within one clip frame). `TrySampleFixed`, `TrySampleFrames` and `TrySampleAdaptive` give explicit control; `TryEncode(..., hz, ...)` writes the clip's exact length and loop flag for samples from `TrySample`. Corpus numbers in `docs/clip-sweep.md`.
- The shared-family baker samples through `FamilyClips` (same calibration, sample times and rate as the `.saclip` tools) and puts the planar root back into the hips, so a baked character moves as `SampleAnimation` moves it.
- `FamilyClipSweep` measures fixed rates (`rateScale` 1, 2, 4) or the default adaptive sampling (`rateScale` 0), reports `rate_x` and `jump_intervals`, and defines jumps by path length within a clip frame; the cubic estimate is gone.
- Conformance assembly `SA.Conformance`: bakes `SharedFamilyAuthoring` characters in a SubScene, enters Play mode and steps the world by hand against `SampleAnimation`; other animation systems plug in through `PlayModeConformance.ExtraRigs` and `ExtraDrivers`.

- Clip sweep fixes (`docs/clip-sweep.md`): model-space rows of `TargetToCanonical` used the inverse of the target parent instead of the canonical parent, which broke every clip whose root moves and every bone under an unmapped intermediate bone; looping clips whose last frame differs from the first now encode; Humanoid avatars calibrate human-bone positions from the avatar skeleton, as Unity writes them; canonical poses carry per-bone translation offsets (translation DoF, arm/leg stretch) through `CanonicalTranslation`, applied by `FamilyClips.TryApply` and `SharedFamilySystem`; the shared-family baker maps Humanoid avatars through `HumanBodyBones` and calibrates from the avatar like `FamilyClips`.
- `FamilyClips.TrySample` spaces frames evenly over the exact clip length; new `TryEncode(plan, canonical, root, duration, loop, lossless, ...)`, `TryConvert`, `SampleCount`, `SampleSeconds`, `EncodedDuration`.
- `FamilyClipSweep` and `FamilyClipRuntimeCheck` compare SA against `AnimationClip.SampleAnimation` per frame and through the timeline system; menu `Tools/SA/Animation Library/Check Clips Against Unity (Selected Character and Folders)`.
- Opt-in inertialized transitions on CPU rigs: `RigAuthoring.Inertialize`, `TransitionPlayback.Play` and `Blend`, `TransitionIntent`, `BoneTransition`. A new request cuts to its destination and decays the offset from the last output; no outgoing clip is kept alive.
- `SA.Runtime` now references the portable `SA.Motion` library through the `com.sa.motion.unity` package. Add that package to the project manifest.
- Optional shape addon assembly `SA.Shape.Unity`: per-character proportions from `.sashape` definitions with revisioned parameters, staged Prepare/Commit timeline evaluation and named channel controls. Shaped rigs are driven by the addon system; ordinary characters compile and behave as before. Needs `SA.Shape.dll` from the `com.sa.motion.unity` bridge next to the existing DLLs.
- Shape skin/contact pass: affine per-renderer palette upload through `ShapeSkinPalette.Build` with original inverse binds, inverse-transpose normal reference plus renderer-owned renormalize/orthogonalize/handedness, corrective morph weight upload through `ShapeMorphs.Evaluate`, and current-shape sole markers plus rotation-only contact wiring. The core palette route skips shape-driven rigs so each skin has one writer.
- Shape physical pass: kinematic-customize-then-one-rebuild through `ShapePhysical`, old/new snapshot collider/joint/mass refit from `ShapeInertia` with an explicit mass policy, visible refusal of shape edits while live-physical, and a wardrobe validation hook. Needs the repacked `SA.Shape.dll` with `ShapeInertia`.
- Shape bake/drive fixes: `.sashape` files import as `TextAsset` through a versioned `ScriptedImporter`; the shared-family name scorer maps shoulder/elbow joints and numbered mirror (`_1`) sides and drops topology-violating assignments; `ShapeBaker` publishes the initial `ShapeContactState`; the GPU skin job yields matrix ranges of shape-driven rigs to the shape palette upload so each skin keeps one writer.
- Public editor API `FamilyClips` (`TryPlan`, `TrySample`, `TryEncode`, `TryCapture`, `TryApply`) and `FamilyRigPlan`: an `AnimationClip` on a character becomes humanoid-v1 `.saclip` bytes with a planar root (hips ground projection and leg-line heading, the SOMA convention), and back to character locals. Humanoid avatars map through `HumanBodyBones` and calibrate from the avatar T-pose, reporting rest-pose differences above 5 degrees; Generic rigs use the name scorer plus Mixamo naming. `SharedFamilyBake.EncodeCanonicalSamples` gains a root policy overload; the shared-family baker is unchanged.

0.3.0
-----

- Share skeletons, clips and masks independently across character animation lists.
- Reuse GPU sample ranges when clip lists overlap, are reordered, or use different masks.
- Validate stable skeleton layouts and support explicit ExtraBones.
- Key persistent sub-assets by GUID/local file ID and include sampling/additive/Avatar dependencies.
- Store serializable external blob references in ClipAsset and MaskAsset buffers.
- Names.Clip/Mask and manual playback/evaluation now accept the corresponding asset tables; normal Playback commands and RigAuthoring clip/mask setup are unchanged.

0.2.0
-----

Rebuilt from scratch. Every API changed.

- Real GPU engine: compute kernel evaluates poses and skin matrices.
- Own skinning include and material property; no dependency on Unity.Deformations.
- CPU engine skins from bone entities, so bone edits show on the mesh.
- Layers stack; additive uses the correct reference pose; phase-synced blends.
- Idempotent commands; clips baked through Unity's own sampler.

0.1.0
-----

First prototype.
