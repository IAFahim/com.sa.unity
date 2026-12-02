using System.Runtime.CompilerServices;
using Unity.Entities;
using UnityEngine;

[assembly: InternalsVisibleTo("SA.Tests")]
[assembly: InternalsVisibleTo("SA.Conformance")]
[assembly: RegisterUnityEngineComponentType(typeof(Animator))]
[assembly: RegisterUnityEngineComponentType(typeof(MeshFilter))]
[assembly: RegisterUnityEngineComponentType(typeof(Renderer))]
[assembly: RegisterUnityEngineComponentType(typeof(SkinnedMeshRenderer))]
