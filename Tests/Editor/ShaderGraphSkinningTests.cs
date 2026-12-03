using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SA.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace SA.Tests
{
    public class ShaderGraphSkinningTests
    {
        const string SpeedTree = "Packages/com.unity.render-pipelines.universal/Shaders/Nature/SpeedTree8_PBRLit.shadergraph";
        const string TextMesh = "Packages/com.unity.ugui/Package Resources/Shaders/TMP_SDF-URP Lit.shadergraph";
        const string Include = "Packages/com.sa.unity/Runtime/Shaders/Skinning.hlsl";

        [Test]
        public void SkinnedGraphsRouteTheirOwnVertexMotionThroughSkin()
        {
            var include = AssetDatabase.AssetPathToGUID(Include);
            var source = Objects(File.ReadAllText(Path.GetFullPath(SpeedTree)));
            var sourceEdges = (JArray)source[0]["m_Edges"];
            var sourceBlocks = Blocks(source);
            var moved = sourceEdges.Single(e => Target(e) == (sourceBlocks["Position"], 0));

            var text = ShaderGraphSkinning.Skin(File.ReadAllText(Path.GetFullPath(SpeedTree)), "test", include);
            Assert.IsNotNull(text);
            Assert.IsFalse(text.Contains("\n\n\n"));
            var skinned = Objects(text);
            var edges = (JArray)skinned[0]["m_Edges"];
            var property = skinned.Single(o => (string)o["m_OverrideReferenceName"] == "_SaSkin");
            Assert.AreEqual(3, (int)property["hlslDeclarationOverride"]);
            Assert.IsTrue((bool)property["overrideHLSLDeclaration"]);
            var skin = skinned.Single(o => (string)o["m_FunctionName"] == "Skin");
            Assert.AreEqual(include, (string)skin["m_FunctionSource"]);
            var skinId = (string)skin["m_ObjectId"];
            var blocks = Blocks(skinned);
            string[] names = { "Position", "Normal", "Tangent" };
            for (var i = 0; i < names.Length; i++)
            {
                var feeding = edges.Where(e => Target(e).Node == blocks[names[i]]).ToArray();
                Assert.AreEqual(1, feeding.Length, names[i]);
                Assert.AreEqual((skinId, 5 + i), Source(feeding[0]), names[i]);
                Assert.AreEqual(1, edges.Count(e => Target(e) == (skinId, 2 + i)), names[i]);
            }
            Assert.IsTrue(edges.Any(e => Source(e) == Source(moved) && Target(e) == (skinId, 2)));
            var unfed = names.Count(n => !sourceEdges.Any(e => Target(e).Node == sourceBlocks[n]));
            Assert.AreEqual(sourceEdges.Count + 2 + names.Length + unfed, edges.Count);
            Assert.IsNull(ShaderGraphSkinning.Skin(text, "test", include));
            Assert.AreEqual(text, ShaderGraphSkinning.Skin(File.ReadAllText(Path.GetFullPath(SpeedTree)), "test", include));
        }

        [Test]
        public void GraphMaterialsKeepTheirShaderAndValuesWhenSkinned()
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(TextMesh);
            if (shader == null)
                Assert.Ignore("needs com.unity.ugui for its TextMesh Pro shader graph, and this project does not install it");
            var color = Enumerable.Range(0, shader.GetPropertyCount()).First(i => shader.GetPropertyType(i) == ShaderPropertyType.Color);
            var colorName = shader.GetPropertyName(color);
            var value = new Color(0.25f, 0.5f, 0.75f, 1f);
            var source = new Material(shader) { name = "SA Graph Source" };
            source.SetColor(colorName, value);
            var sourcePath = "Assets/SA_TestGraph_" + System.Guid.NewGuid().ToString("N") + ".mat";
            var folder = ShaderGraphSkinning.Folder + "/" + AssetDatabase.AssetPathToGUID(TextMesh);
            var existed = AssetDatabase.IsValidFolder(folder);
            string skinnedPath = null;
            try
            {
                AssetDatabase.CreateAsset(source, sourcePath);
                var skinned = CharacterSetup.SkinMaterial(source);
                skinnedPath = AssetDatabase.GetAssetPath(skinned);
                Assert.AreNotSame(source, skinned);
                StringAssert.StartsWith(folder + "/", AssetDatabase.GetAssetPath(skinned.shader));
                Assert.AreEqual("SA/Shader Graphs/TMP_SDF-URP Lit", skinned.shader.name);
                Assert.IsTrue(skinned.HasProperty("_SaSkin"));
                Assert.IsTrue(skinned.enableInstancing);
                Assert.AreEqual(value, skinned.GetColor(colorName));
                for (var pass = 0; pass < skinned.passCount; pass++)
                    ShaderUtil.CompilePass(skinned, pass, true);
                var errors = ShaderUtil.GetShaderMessages(skinned.shader).Where(m => m.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error).Select(m => m.message).ToArray();
                CollectionAssert.IsEmpty(errors);
                Assert.AreSame(skinned.shader, CharacterSetup.SkinMaterial(source).shader);
            }
            finally
            {
                AssetDatabase.DeleteAsset(sourcePath);
                if (!string.IsNullOrEmpty(skinnedPath))
                    AssetDatabase.DeleteAsset(skinnedPath);
                if (!existed)
                    AssetDatabase.DeleteAsset(folder);
            }
        }

        static List<JObject> Objects(string text)
        {
            var objects = new List<JObject>();
            using var reader = new JsonTextReader(new StringReader(text)) { SupportMultipleContent = true, DateParseHandling = DateParseHandling.None };
            while (reader.Read())
                if (reader.TokenType == JsonToken.StartObject)
                    objects.Add(JObject.Load(reader));
            return objects;
        }

        static Dictionary<string, string> Blocks(List<JObject> objects) => objects
            .Where(o => ((string)o["m_SerializedDescriptor"])?.StartsWith("VertexDescription.") == true)
            .ToDictionary(o => ((string)o["m_SerializedDescriptor"]).Substring("VertexDescription.".Length), o => (string)o["m_ObjectId"]);

        static (string Node, int Slot) Target(JToken edge) => ((string)edge["m_InputSlot"]["m_Node"]["m_Id"], (int)edge["m_InputSlot"]["m_SlotId"]);

        static (string Node, int Slot) Source(JToken edge) => ((string)edge["m_OutputSlot"]["m_Node"]["m_Id"], (int)edge["m_OutputSlot"]["m_SlotId"]);
    }
}
