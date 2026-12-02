using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace SA.Editor
{
    internal static class MirrorPairs
    {
        static readonly Regex SideWord = new Regex("Left|Right|left|right|LEFT|RIGHT", RegexOptions.CultureInvariant);
        static readonly Regex SideLetter = new Regex(@"(?<=^|[\s_.\-:|])[LlRr](?=$|[\s_.\-:|\d])", RegexOptions.CultureInvariant);

        public static string SwapSide(string name)
        {
            var swapped = SideWord.Replace(name, m => m.Value switch
            {
                "Left" => "Right", "Right" => "Left", "left" => "right", "right" => "left", "LEFT" => "RIGHT", _ => "LEFT"
            });
            if (swapped != name)
                return swapped;
            return SideLetter.Replace(name, m => m.Value switch { "L" => "R", "R" => "L", "l" => "r", _ => "l" });
        }

        public static int[] Find(Transform root, List<Transform> skeleton, out bool[] centre)
        {
            var count = skeleton.Count;
            var partners = new int[count];
            centre = new bool[count];
            var index = new Dictionary<Transform, int>(count);
            var byName = new Dictionary<string, int>(count);
            for (var b = 0; b < count; b++)
            {
                partners[b] = -1;
                index[skeleton[b]] = b;
                byName.TryAdd(skeleton[b].name, b);
            }

            var animator = root.GetComponentInChildren<Animator>(true);
            if (animator != null && animator.avatar != null && animator.avatar.isHuman)
                foreach (var human in animator.avatar.humanDescription.human)
                {
                    if (!human.humanName.StartsWith("Left"))
                        continue;
                    var other = "Right" + human.humanName.Substring(4);
                    foreach (var right in animator.avatar.humanDescription.human)
                        if (right.humanName == other && byName.TryGetValue(human.boneName, out var l) && byName.TryGetValue(right.boneName, out var r) && l != r)
                            Pair(partners, l, r);
                }

            for (var b = 0; b < count; b++)
            {
                if (partners[b] >= 0)
                    continue;
                var name = skeleton[b].name;
                var swapped = SwapSide(name);
                if (swapped != name && byName.TryGetValue(swapped, out var other) && other != b && partners[other] < 0 && SwapSide(skeleton[other].name) == name)
                    Pair(partners, b, other);
            }

            var positions = new Vector3[count];
            var extent = 0f;
            for (var b = 0; b < count; b++)
            {
                positions[b] = root.InverseTransformPoint(skeleton[b].position);
                extent = Mathf.Max(extent, positions[b].magnitude);
            }
            var tolerance = Mathf.Max(1e-4f, 0.005f * extent);
            for (var b = 0; b < count; b++)
            {
                if (partners[b] >= 0)
                    continue;
                if (Mathf.Abs(positions[b].x) <= tolerance)
                {
                    partners[b] = b;
                    centre[b] = true;
                    continue;
                }
                var reflected = new Vector3(-positions[b].x, positions[b].y, positions[b].z);
                var parent = skeleton[b].parent != null && index.TryGetValue(skeleton[b].parent, out var p) ? p : -1;
                var best = -1;
                var bestDistance = tolerance;
                for (var c = 0; c < count; c++)
                {
                    if (c == b || partners[c] >= 0)
                        continue;
                    var otherParent = skeleton[c].parent != null && index.TryGetValue(skeleton[c].parent, out var q) ? q : -1;
                    if (parent >= 0 ? otherParent < 0 || partners[parent] != otherParent : otherParent >= 0)
                        continue;
                    var distance = Vector3.Distance(reflected, positions[c]);
                    if (distance <= bestDistance)
                    {
                        best = c;
                        bestDistance = distance;
                    }
                }
                if (best >= 0)
                    Pair(partners, b, best);
            }
            for (var b = 0; b < count; b++)
                if (partners[b] < 0)
                    partners[b] = b;
            return partners;
        }

        static void Pair(int[] partners, int a, int b)
        {
            partners[a] = b;
            partners[b] = a;
        }
    }
}
