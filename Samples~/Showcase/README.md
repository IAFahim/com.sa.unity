Showcase and Crowd
==================

Needs URP and the `com.humanoid.clips` package. After importing, choose **Tools/SA/Build Showcase and Crowd**. It makes `Showcase Character.prefab` (the Humanoid Clips mannequin with Rig Authoring and Showcase Actor Authoring), a `Showcase Characters` SubScene with a hero and a Crowd, and `Showcase.unity`, then opens it. Press Play. The builder keeps any file that already exists, so your edits stay; delete `Showcase.unity` to make the scene again.

Showcase Actor Authoring marks a character the sample drives and says what it plays. Rigs without it are left alone, so the sample can sit in a project with other characters.
- **Idle, Walk, Run, Sprint**: clips from the character's Rig Authoring, blended by a speed that swings from 0 to 6 m/s and back every 24 seconds (0, 2, 4 and 6 m/s). An empty slot is left out of the blend; with all four empty the character fades out of its clips.
- **Gesture**: a clip added on top, on layer 1, from second 8 to 14. Empty: no gesture.
- **Gesture Mask**: an Avatar Mask from Rig Authoring > Masks. Empty: the rig's own Upper Body mask, from the spine up.

HeadLookSystem turns the head bone of showcase characters on the CPU engine (the builder's hero), showing that bone edits reach the skinned mesh.
Crowd Authoring plus CrowdSpawnSystem spawn a grid of copies of a prefab that has Showcase Actor Authoring; change **Count** and **Spacing** on the Crowd object in the SubScene. CrowdWaveSystem offsets the script by grid position.
Benchmark writes frame statistics to Temp/sa when a Crowd subscene is present.
SA Skinned Lit.shader is an optional lit shader for the converted renderer.
