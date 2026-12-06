using UnityEngine;

namespace SA.Shape.Unity
{
    [CreateAssetMenu(menuName = "SA/Shape Definition", fileName = "Shape Definition")]
    public class ShapeDefinitionAsset : ScriptableObject
    {
        public TextAsset Source;
    }
}
