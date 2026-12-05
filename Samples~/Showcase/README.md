Showcase and Crowd
==================

Add ShowcaseActorAuthoring to each character the sample should drive. Rigs without it are left alone, so the sample can sit in a project with other characters.
ShowcaseSystem drives those characters through one 24-second script: a speed-driven Idle/Walk/Run/Sprint blend and a masked additive Clap.
HeadLookSystem turns the head bone entity of those characters when they are CPU rigs, showing that bone edits reach the skinned mesh.
CrowdAuthoring plus CrowdSpawnSystem spawn a grid of prefab instances and mark them as showcase characters. CrowdWaveSystem offsets the script by grid position.
Benchmark writes frame statistics to Temp/sa when a Crowd subscene is present.
Use SA Skinned Lit.shader on the converted renderer.
