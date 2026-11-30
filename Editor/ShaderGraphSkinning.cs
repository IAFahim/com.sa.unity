using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace SA.Editor
{
    public static class ShaderGraphSkinning
    {
        public const string SkinProperty = "_SaSkin";
        public const string Folder = "Assets/SA/Shaders";
        const string SkinningInclude = "Packages/com.sa.unity/Runtime/Shaders/Skinning.hlsl";
        const string GraphType = "UnityEditor.ShaderGraph.GraphData";
        const string UniversalTarget = "UnityEditor.Rendering.Universal.ShaderGraph.UniversalTarget";
        const string Graph = "UnityEditor.ShaderGraph.";

        static readonly (string Block, string Slot, string Input, int Version)[] Vertex =
        {
            ("Position", "PositionMaterialSlot", "PositionNode", 1),
            ("Normal", "NormalMaterialSlot", "NormalVectorNode", 0),
            ("Tangent", "TangentMaterialSlot", "TangentVectorNode", 0),
        };

        public static Shader SkinnedShader(Shader source)
        {
            var sourcePath = AssetDatabase.GetAssetPath(source);
            if (!sourcePath.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase))
                return null;
            var include = AssetDatabase.AssetPathToGUID(SkinningInclude);
            var sourceGuid = AssetDatabase.AssetPathToGUID(sourcePath);
            var text = string.IsNullOrEmpty(include) ? null : Skin(File.ReadAllText(Path.GetFullPath(sourcePath)), sourceGuid, include);
            if (text == null)
                return null;
            var folder = Folder + "/" + sourceGuid;
            EnsureFolder(folder);
            var path = folder + "/" + Path.GetFileName(sourcePath);
            if (!File.Exists(path) || File.ReadAllText(path) != text)
            {
                File.WriteAllText(path, text);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            }
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (shader == null || ShaderUtil.ShaderHasError(shader) || shader.FindPropertyIndex(SkinProperty) < 0)
                return null;
            return shader;
        }

        internal static string Skin(string graphText, string seed, string includeGuid)
        {
            var objects = Parse(graphText);
            var graph = objects.FirstOrDefault(o => (string)o["m_Type"] == GraphType);
            if (graph == null || !(graph["m_VertexContext"]?["m_Blocks"] is JArray blocks))
                return null;
            var byId = new Dictionary<string, JObject>();
            foreach (var o in objects)
                if (o["m_ObjectId"] is JValue id)
                    byId[(string)id] = o;
            if (!objects.Any(o => (string)o["m_Type"] == UniversalTarget))
                return null;
            if (objects.Any(o => (string)o["m_OverrideReferenceName"] == SkinProperty || (string)o["m_DefaultReferenceName"] == SkinProperty))
                return null;

            var added = new List<JObject>();
            var nodes = (JArray)graph["m_Nodes"];
            var edges = (JArray)graph["m_Edges"];
            var origin = graph["m_VertexContext"]["m_Position"];
            var x = (float?)origin?["x"] ?? 0f;
            var y = (float?)origin?["y"] ?? 0f;
            string Id(string name) => Hash128.Compute(seed + "/SA.Skin/" + name).ToString();
            JObject Node(string type, string name, float px, float py, JObject[] slots, int version = 0)
            {
                var node = new JObject
                {
                    ["m_SGVersion"] = version,
                    ["m_Type"] = Graph + type,
                    ["m_ObjectId"] = Id(name),
                    ["m_Group"] = new JObject { ["m_Id"] = "" },
                    ["m_Name"] = name,
                    ["m_DrawState"] = new JObject { ["m_Expanded"] = true, ["m_Position"] = new JObject { ["serializedVersion"] = "2", ["x"] = x + px, ["y"] = y + py, ["width"] = 0f, ["height"] = 0f } },
                    ["m_Slots"] = new JArray(slots.Select(s => Ref((string)s["m_ObjectId"]))),
                    ["synonyms"] = new JArray(),
                    ["m_Precision"] = 0,
                    ["m_PreviewExpanded"] = false,
                    ["m_DismissedVersion"] = 0,
                    ["m_PreviewMode"] = 0,
                    ["m_CustomColors"] = new JObject { ["m_SerializableColors"] = new JArray() },
                };
                nodes.Add(Ref((string)node["m_ObjectId"]));
                added.Add(node);
                added.AddRange(slots);
                return node;
            }
            JObject Slot(string owner, string type, int slotId, string name, bool output, int width, JObject extra = null)
            {
                JToken Value() => width == 1 ? (JToken)0f : new JObject(new[] { "x", "y", "z", "w" }.Take(width).Select(axis => new JProperty(axis, 0f)));
                var slot = new JObject
                {
                    ["m_SGVersion"] = 0,
                    ["m_Type"] = Graph + type,
                    ["m_ObjectId"] = Id(owner + "/" + name),
                    ["m_Id"] = slotId,
                    ["m_DisplayName"] = name,
                    ["m_SlotType"] = output ? 1 : 0,
                    ["m_Hidden"] = false,
                    ["m_ShaderOutputName"] = name,
                    ["m_StageCapability"] = 3,
                    ["m_Value"] = Value(),
                    ["m_DefaultValue"] = Value(),
                    ["m_Labels"] = new JArray(),
                };
                if (extra != null)
                    slot.Merge(extra);
                return slot;
            }
            void Connect(string fromNode, int fromSlot, string toNode, int toSlot) => edges.Add(new JObject
            {
                ["m_OutputSlot"] = new JObject { ["m_Node"] = Ref(fromNode), ["m_SlotId"] = fromSlot },
                ["m_InputSlot"] = new JObject { ["m_Node"] = Ref(toNode), ["m_SlotId"] = toSlot },
            });

            const string skinName = "SA Skin";
            var skin = Node("CustomFunctionNode", skinName, -420f, 0f, new[]
            {
                Slot(skinName, "Vector2MaterialSlot", 0, "Skin", false, 2),
                Slot(skinName, "Vector1MaterialSlot", 1, "VertexId", false, 1),
                Slot(skinName, "Vector3MaterialSlot", 2, "Position", false, 3),
                Slot(skinName, "Vector3MaterialSlot", 3, "Normal", false, 3),
                Slot(skinName, "Vector3MaterialSlot", 4, "Tangent", false, 3),
                Slot(skinName, "Vector3MaterialSlot", 5, "SkinnedPosition", true, 3),
                Slot(skinName, "Vector3MaterialSlot", 6, "SkinnedNormal", true, 3),
                Slot(skinName, "Vector3MaterialSlot", 7, "SkinnedTangent", true, 3),
            }, 1);
            skin["m_Name"] = "Skin (Custom Function)";
            skin["m_Precision"] = 1;
            skin["m_SourceType"] = 0;
            skin["m_FunctionName"] = "Skin";
            skin["m_FunctionSource"] = includeGuid;
            skin["m_FunctionSourceUsePragmas"] = true;
            skin["m_FunctionBody"] = "";
            var skinId = (string)skin["m_ObjectId"];

            var property = new JObject
            {
                ["m_SGVersion"] = 1,
                ["m_Type"] = Graph + "Internal.Vector2ShaderProperty",
                ["m_ObjectId"] = Id(SkinProperty),
                ["m_Guid"] = new JObject { ["m_GuidSerialized"] = new Guid(Hash128.Compute(seed + "/SA.Skin/Guid").ToString()).ToString() },
                ["m_Name"] = "SA Skin",
                ["m_DefaultRefNameVersion"] = 1,
                ["m_RefNameGeneratedByDisplayName"] = "SA Skin",
                ["m_DefaultReferenceName"] = "_SA_Skin",
                ["m_OverrideReferenceName"] = SkinProperty,
                ["m_GeneratePropertyBlock"] = true,
                ["m_UseCustomSlotLabel"] = false,
                ["m_CustomSlotLabel"] = "",
                ["overrideHLSLDeclaration"] = true,
                ["hlslDeclarationOverride"] = 3,
                ["m_Hidden"] = true,
                ["m_Value"] = new JObject { ["x"] = 0f, ["y"] = 0f, ["z"] = 0f, ["w"] = 0f },
            };
            added.Add(property);
            ((JArray)graph["m_Properties"]).Add(Ref(Id(SkinProperty)));
            var category = (graph["m_CategoryData"] as JArray)?.FirstOrDefault()?["m_Id"];
            if (category != null && byId.TryGetValue((string)category, out var categoryData))
                ((JArray)categoryData["m_ChildObjectList"]).Add(Ref(Id(SkinProperty)));

            var skinInput = Node("PropertyNode", "SA Skin Property", -700f, -60f, new[] { Slot("SA Skin Property", "Vector2MaterialSlot", 0, "SA Skin", true, 2, new JObject { ["m_ShaderOutputName"] = "Out" }) });
            skinInput["m_Property"] = Ref(Id(SkinProperty));
            Connect((string)skinInput["m_ObjectId"], 0, skinId, 0);
            var vertexId = Node("VertexIDNode", "Vertex ID", -700f, 0f, new[] { Slot("Vertex ID", "Vector1MaterialSlot", 0, "Out", true, 1, new JObject { ["m_StageCapability"] = 1 }) });
            Connect((string)vertexId["m_ObjectId"], 0, skinId, 1);

            for (var i = 0; i < Vertex.Length; i++)
            {
                var (blockName, slotType, inputType, inputVersion) = Vertex[i];
                var descriptor = "VertexDescription." + blockName;
                var block = blocks.Select(b => byId.TryGetValue((string)b["m_Id"], out var node) ? node : null)
                    .FirstOrDefault(b => (string)b?["m_SerializedDescriptor"] == descriptor);
                int blockSlot;
                if (block == null)
                {
                    block = Node("BlockNode", descriptor, 0f, 60f * i, new[] { Slot(descriptor, slotType, 0, blockName, false, 3, new JObject { ["m_StageCapability"] = 1, ["m_Space"] = 0 }) });
                    block["m_SerializedDescriptor"] = descriptor;
                    blocks.Insert(i, Ref((string)block["m_ObjectId"]));
                    blockSlot = 0;
                }
                else
                    blockSlot = (int)byId[(string)block["m_Slots"][0]["m_Id"]]["m_Id"];
                var blockId = (string)block["m_ObjectId"];
                var feeding = edges.OfType<JObject>().FirstOrDefault(e => (string)e["m_InputSlot"]["m_Node"]["m_Id"] == blockId && (int)e["m_InputSlot"]["m_SlotId"] == blockSlot);
                if (feeding != null)
                    feeding["m_InputSlot"] = new JObject { ["m_Node"] = Ref(skinId), ["m_SlotId"] = 2 + i };
                else
                {
                    var input = Node(inputType, blockName + " (Object)", -700f, 80f + 80f * i, new[] { Slot(blockName + " (Object)", "Vector3MaterialSlot", 0, "Out", true, 3) }, inputVersion);
                    input["m_Space"] = 0;
                    Connect((string)input["m_ObjectId"], 0, skinId, 2 + i);
                }
                Connect(skinId, 5 + i, blockId, blockSlot);
            }

            graph["m_Path"] = "SA/Shader Graphs";
            return Write(objects.Concat(added));
        }

        static JObject Ref(string id) => new JObject { ["m_Id"] = id };

        static List<JObject> Parse(string text)
        {
            var objects = new List<JObject>();
            using var reader = new JsonTextReader(new StringReader(text)) { SupportMultipleContent = true, DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Double };
            while (reader.Read())
                if (reader.TokenType == JsonToken.StartObject)
                    objects.Add(JObject.Load(reader));
            return objects;
        }

        static string Write(IEnumerable<JObject> objects)
        {
            var text = new StringBuilder();
            foreach (var o in objects)
            {
                if (text.Length > 0)
                    text.Append("\n\n");
                text.Append(o.ToString(Formatting.Indented).Replace("\r\n", "\n"));
            }
            return text.Append('\n').ToString();
        }

        static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path))
                return;
            var parent = Path.GetDirectoryName(path).Replace('\\', '/');
            if (!AssetDatabase.IsValidFolder(parent))
                EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
