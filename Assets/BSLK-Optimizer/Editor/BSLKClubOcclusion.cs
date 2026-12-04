using System.Collections.Generic;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BSLK.Optimizer
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using UnityEngine;
    using UnityEngine.Rendering;
    using Object = UnityEngine.Object;

    // Removes body triangles that no viewer can see because always-visible clothing covers them.
    // Works on the club copy only: new meshes are created and saved, the source meshes are never written.
    internal static class BSLKClubOcclusion
    {
        // World-space triangles of one renderer in the current pose.
        private sealed class Geometry
        {
            public Renderer renderer;
            public Mesh readable;          // the mesh itself or a readable copy we own
            public bool ownsReadable;
            public Vector3[] positions;    // world space
            public int[] triangles;        // all submeshes flattened, 3 per triangle
            public int[] triangleSubmesh;
            public int[] welded;           // vertex -> position id (UV/normal seams split vertices)
            public bool[] moved;           // per welded id: some live blend shape moves it
            public bool[] dynamic;         // per triangle: mostly skinned to a PhysBone chain (hair, skirts, tails)
            public bool candidate, cover;
            public int TriangleCount { get { return triangles.Length / 3; } }
        }

        // Viewing directions in a local frame where +z is the outward normal: a dense, even spiral over the
        // cone a viewer can see a single-sided face from (up to 80° off the normal; flatter is edge-on).
        // Ordered from the normal outward, so the usual visible case exits on the first rays.
        private static readonly Vector3[] Directions = MakeDirections(160, 80f);

        private static Vector3[] MakeDirections(int count, float maxAngle)
        {
            var result = new Vector3[count];
            float minZ = Mathf.Cos(maxAngle * Mathf.Deg2Rad), golden = Mathf.PI * (3f - Mathf.Sqrt(5f));
            for (int i = 0; i < count; i++)
            {
                float z = 1f - (1f - minZ) * i / (count - 1), radius = Mathf.Sqrt(Mathf.Max(0f, 1f - z * z)), azimuth = golden * i;
                result[i] = new Vector3(radius * Mathf.Cos(azimuth), radius * Mathf.Sin(azimuth), z);
            }
            return result;
        }

        // The base body: the viseme mesh when it spans the skeleton, otherwise the skinned mesh weighted to
        // most core humanoid bones (largest first). Clothing covers only part of the skeleton and is never picked.
        internal static List<Renderer> DetectBodies(GameObject avatar)
        {
            var result = new List<Renderer>();
            if (avatar == null) return result;
            Animator animator = avatar.GetComponent<Animator>();
            var core = new HashSet<Transform>();
            if (animator != null && animator.isHuman)
                foreach (HumanBodyBones bone in new[] { HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg,
                    HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot, HumanBodyBones.LeftHand, HumanBodyBones.RightHand })
                {
                    Transform t = animator.GetBoneTransform(bone);
                    if (t != null) core.Add(t);
                }
            Func<SkinnedMeshRenderer, int> coverage = renderer =>
            {
                Mesh mesh = renderer.sharedMesh;
                if (mesh == null) return 0;
                Transform[] bones = renderer.bones;
                var used = new HashSet<int>();
                var weights = mesh.GetAllBoneWeights();
                for (int i = 0; i < weights.Length; i++) if (weights[i].weight > 0.3f) used.Add(weights[i].boneIndex);
                var hits = new HashSet<string>();
                foreach (int index in used)
                {
                    if (index < 0 || index >= bones.Length || bones[index] == null) continue;
                    if (core.Count > 0) { if (core.Contains(bones[index])) hits.Add(bones[index].name); continue; }
                    // No humanoid rig: recognise core bone kinds by name.
                    string name = bones[index].name.ToLowerInvariant();
                    foreach (string kind in new[] { "hip", "spine", "chest", "thigh|upperleg|upleg|leg", "foot", "hand" })
                        if (kind.Split('|').Any(name.Contains)) hits.Add(kind);
                }
                return hits.Count;
            };
            int required = core.Count > 0 ? Math.Max(1, core.Count - 2) : 5;
            var skinned = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(r => r.enabled && r.sharedMesh != null && BSLKClubGeometry.ActiveInAvatar(r.gameObject, avatar.transform)).ToList();
            Component descriptor = avatar.GetComponents<Component>().FirstOrDefault(x => x != null && x.GetType().Name == "VRCAvatarDescriptor");
            if (descriptor != null)
                using (var serialized = new UnityEditor.SerializedObject(descriptor))
                    if (serialized.FindProperty("VisemeSkinnedMesh")?.objectReferenceValue is SkinnedMeshRenderer face && skinned.Contains(face) && coverage(face) >= required)
                    {
                        result.Add(face);
                        return result;
                    }
            SkinnedMeshRenderer best = skinned.Where(r => coverage(r) >= required).OrderByDescending(coverage).ThenByDescending(r => BSLKClubGeometry.TriangleCount(r.sharedMesh)).FirstOrDefault();
            if (best != null) result.Add(best);
            return result;
        }

        // liveShapes: blend shapes that can change at runtime (animated, named by components, non-zero
        // weight). Unused shapes cannot uncover anything; null treats every shape as live.
        internal static int RemoveHiddenTriangles(GameObject avatar, ICollection<Renderer> candidates, Func<Renderer, bool> occluderAllowed,
            Func<Mesh, Mesh> save, List<string> notes, ISet<string> liveShapes = null)
        {
            var geometries = new List<Geometry>();
            try
            {
                Dictionary<Geometry, bool[]> cuts = Run(avatar, candidates, occluderAllowed, liveShapes, geometries, notes);
                if (cuts == null) return 0;
                int removed = 0;
                var changed = new List<string>();
                foreach (var entry in cuts)
                {
                    int count = entry.Value.Count(x => x);
                    if (count == 0) continue;
                    Apply(entry.Key, entry.Value, save);
                    changed.Add(entry.Key.renderer.name + " " + entry.Key.TriangleCount + " → " + (entry.Key.TriangleCount - count));
                    removed += count;
                }
                notes.Add("Удалено треугольников тела, полностью закрытых одеждой: " + removed + (changed.Count > 0 ? " (" + string.Join(", ", changed) + ")" : "") + ".");
                return removed;
            }
            finally { Release(geometries); }
        }

        // Same analysis without changing anything: per candidate, the triangles that would be removed.
        internal static Dictionary<Renderer, bool[]> Analyze(GameObject avatar, ICollection<Renderer> candidates, Func<Renderer, bool> occluderAllowed, ISet<string> liveShapes = null)
        {
            var geometries = new List<Geometry>();
            try
            {
                Dictionary<Geometry, bool[]> cuts = Run(avatar, candidates, occluderAllowed, liveShapes, geometries, new List<string>());
                return cuts == null ? new Dictionary<Renderer, bool[]>() : cuts.ToDictionary(e => e.Key.renderer, e => e.Value);
            }
            finally { Release(geometries); }
        }

        private static void Release(List<Geometry> geometries)
        {
            foreach (Geometry g in geometries)
                if (g.ownsReadable && g.readable != null) Object.DestroyImmediate(g.readable);
        }

        // A candidate triangle goes only if, from every direction a viewer could see its front from, the line of
        // sight is blocked by cover: opaque, static clothing of other renderers. The candidate never covers
        // itself (mouth, armpits, eye sockets stay), distance is unlimited, and two rings around anything
        // visible stay as a margin.
        private static Dictionary<Geometry, bool[]> Run(GameObject avatar, ICollection<Renderer> candidates, Func<Renderer, bool> occluderAllowed,
            ISet<string> liveShapes, List<Geometry> geometries, List<string> notes)
        {
            Renderer[] renderers = avatar.GetComponentsInChildren<Renderer>(false)
                .Where(r => r.enabled && r.gameObject.activeInHierarchy && (r is SkinnedMeshRenderer || r is MeshRenderer)).ToArray();
            if (candidates == null || !candidates.Any(c => c is SkinnedMeshRenderer && renderers.Contains(c)))
            {
                notes.Add("Скрытые под одеждой треугольники: не выбран меш тела.");
                return null;
            }
            Bounds bounds = renderers[0].bounds;
            foreach (Renderer r in renderers) bounds.Encapsulate(r.bounds);
            HashSet<Transform> chains = DynamicTransforms(avatar);
            for (int i = 0; i < renderers.Length; i++)
            {
                BSLKClubOptimizer.Progress("Скрытые треугольники: поза " + renderers[i].name, 0.1f * i / renderers.Length);
                Renderer renderer = renderers[i];
                bool candidate = candidates.Contains(renderer) && renderer is SkinnedMeshRenderer;
                bool cover = !candidate && occluderAllowed(renderer);
                if (!candidate && !cover) continue;
                Geometry g = Capture(renderer, bounds.center, liveShapes, cover ? chains : null);
                if (g == null) continue;
                g.candidate = candidate;
                g.cover = cover;
                geometries.Add(g);
            }
            List<Geometry> bodies = geometries.Where(g => g.candidate).ToList();
            if (bodies.Count == 0 || !geometries.Any(g => g.cover))
            {
                notes.Add("Скрытые под одеждой треугольники: нечего удалять (нет тела или подходящей одежды).");
                return null;
            }
            float offset = Mathf.Max(bounds.size.y, 0.1f) * 1e-4f;
            var bvh = new Bvh(geometries);
            var tester = new Tester(bvh, float.MaxValue, offset);
            var cuts = new Dictionary<Geometry, bool[]>();
            for (int c = 0; c < bodies.Count; c++)
            {
                bool[] hidden = tester.Hidden(bodies[c], geometries.IndexOf(bodies[c]), null, null, 0.1f + 0.85f * c / bodies.Count);
                cuts[bodies[c]] = Dilate(bodies[c], hidden, 2);
            }
            return cuts;
        }

        // Transforms simulated by active PhysBones (hair, skirts, tails, coat tails): geometry on them moves
        // away at runtime and cannot be trusted to keep covering the body.
        private static HashSet<Transform> DynamicTransforms(GameObject avatar)
        {
            var result = new HashSet<Transform>();
            foreach (Component component in avatar.GetComponentsInChildren<Component>(false))
            {
                if (component == null || component.GetType().FullName != "VRC.SDK3.Dynamics.PhysBone.Components.VRCPhysBone") continue;
                if (component is Behaviour behaviour && !behaviour.enabled) continue;
                using (var serialized = new UnityEditor.SerializedObject(component))
                {
                    Transform root = serialized.FindProperty("rootTransform")?.objectReferenceValue as Transform;
                    if (root == null) root = component.transform;
                    var ignored = new HashSet<Transform>();
                    UnityEditor.SerializedProperty list = serialized.FindProperty("ignoreTransforms");
                    if (list != null && list.isArray)
                        for (int i = 0; i < list.arraySize; i++)
                            if (list.GetArrayElementAtIndex(i).objectReferenceValue is Transform t) ignored.Add(t);
                    var pending = new Stack<Transform>();
                    // The chain root itself stays put; its descendants swing.
                    foreach (Transform child in root) pending.Push(child);
                    while (pending.Count > 0)
                    {
                        Transform t = pending.Pop();
                        if (ignored.Contains(t)) continue;
                        result.Add(t);
                        foreach (Transform child in t) pending.Push(child);
                    }
                }
            }
            return result;
        }

        // Positions are kept relative to the avatar centre: an avatar placed far from the origin
        // must not lose float precision in ray tests.
        private static Geometry Capture(Renderer renderer, Vector3 centre, ISet<string> liveShapes, HashSet<Transform> chains)
        {
            Mesh mesh = BSLKClubGeometry.MeshOf(renderer);
            if (mesh == null) return null;
            for (int s = 0; s < mesh.subMeshCount; s++)
                if (mesh.GetTopology(s) != MeshTopology.Triangles) return null;
            var g = new Geometry { renderer = renderer, readable = mesh };
            if (!mesh.isReadable) { g.readable = BSLKClubGeometry.ReadableCopy(mesh); g.ownsReadable = true; }
            g.positions = WorldVertices(renderer, g.readable);
            if (g.positions == null) return null;
            for (int v = 0; v < g.positions.Length; v++) g.positions[v] -= centre;

            var triangles = new List<int>();
            var submeshOf = new List<int>();
            for (int s = 0; s < g.readable.subMeshCount; s++)
            {
                int[] indices = g.readable.GetIndices(s);
                triangles.AddRange(indices);
                for (int t = 0; t < indices.Length / 3; t++) submeshOf.Add(s);
            }
            g.triangles = triangles.ToArray();
            g.triangleSubmesh = submeshOf.ToArray();

            Vector3[] local = g.readable.vertices;
            var ids = new Dictionary<Vector3, int>();
            g.welded = new int[local.Length];
            for (int v = 0; v < local.Length; v++)
            {
                if (!ids.TryGetValue(local[v], out int id)) ids[local[v]] = id = ids.Count;
                g.welded[v] = id;
            }
            g.moved = new bool[ids.Count];
            if (g.readable.blendShapeCount > 0)
            {
                var delta = new Vector3[local.Length];
                var normals = new Vector3[local.Length];
                var tangents = new Vector3[local.Length];
                var skinned = renderer as SkinnedMeshRenderer;
                for (int s = 0; s < g.readable.blendShapeCount; s++)
                {
                    if (liveShapes != null && !liveShapes.Contains(g.readable.GetBlendShapeName(s)) && (skinned == null || skinned.GetBlendShapeWeight(s) == 0)) continue;
                    for (int f = 0; f < g.readable.GetBlendShapeFrameCount(s); f++)
                    {
                        g.readable.GetBlendShapeFrameVertices(s, f, delta, normals, tangents);
                        // Shrink keys and expressions move vertices out from under the clothing: never cut them.
                        for (int v = 0; v < delta.Length; v++)
                            if (delta[v].sqrMagnitude > 1e-12f) g.moved[g.welded[v]] = true;
                    }
                }
            }
            g.dynamic = new bool[g.TriangleCount];
            if (chains != null && chains.Count > 0)
            {
                var vertexDynamic = new bool[local.Length];
                var skinnedRenderer = renderer as SkinnedMeshRenderer;
                if (skinnedRenderer != null && g.readable.GetBonesPerVertex().Length == local.Length)
                {
                    Transform[] bones = skinnedRenderer.bones;
                    var perVertex = g.readable.GetBonesPerVertex();
                    var weights = g.readable.GetAllBoneWeights();
                    for (int v = 0, w = 0; v < local.Length; w += perVertex[v], v++)
                    {
                        float moving = 0f;
                        for (int k = w; k < w + perVertex[v]; k++)
                        {
                            int bone = weights[k].boneIndex;
                            if (bone >= 0 && bone < bones.Length && bones[bone] != null && chains.Contains(bones[bone])) moving += weights[k].weight;
                        }
                        vertexDynamic[v] = moving > 0.1f;
                    }
                }
                else
                    for (Transform t = renderer.transform; t != null; t = t.parent)
                        if (chains.Contains(t)) { for (int v = 0; v < local.Length; v++) vertexDynamic[v] = true; break; }
                for (int t = 0; t < g.TriangleCount; t++)
                    g.dynamic[t] = vertexDynamic[g.triangles[t * 3]] || vertexDynamic[g.triangles[t * 3 + 1]] || vertexDynamic[g.triangles[t * 3 + 2]];
            }
            return g;
        }

        // Current pose in world space. BakeMesh(useScale: true) returns the posed mesh in the renderer's local
        // space (verified against manual skinning), so the full localToWorldMatrix applies, including scale.
        internal static Vector3[] WorldVertices(Renderer renderer, Mesh readable)
        {
            Transform t = renderer.transform;
            if (renderer is SkinnedMeshRenderer skinned)
            {
                Mesh original = skinned.sharedMesh;
                var weights = new float[original.blendShapeCount];
                for (int s = 0; s < weights.Length; s++) weights[s] = skinned.GetBlendShapeWeight(s);
                var baked = new Mesh();
                try
                {
                    if (original != readable) skinned.sharedMesh = readable;
                    skinned.BakeMesh(baked, true);
                }
                finally
                {
                    if (skinned.sharedMesh != original) skinned.sharedMesh = original;
                    for (int s = 0; s < weights.Length; s++) skinned.SetBlendShapeWeight(s, weights[s]);
                }
                Vector3[] vertices = baked.vertices;
                Object.DestroyImmediate(baked);
                if (vertices.Length != readable.vertexCount) return null;
                Matrix4x4 m = t.localToWorldMatrix;
                for (int v = 0; v < vertices.Length; v++) vertices[v] = m.MultiplyPoint3x4(vertices[v]);
                return vertices;
            }
            Vector3[] result = readable.vertices;
            Matrix4x4 world = t.localToWorldMatrix;
            for (int v = 0; v < result.Length; v++) result[v] = world.MultiplyPoint3x4(result[v]);
            return result;
        }

        // Vector3.normalized returns zero below 1e-5: cross products of millimetre-sized triangles are smaller.
        private static Vector3 Unit(Vector3 v)
        {
            float length = v.magnitude;
            return length > 0f ? v / length : Vector3.zero;
        }

        private static bool TouchesMoved(Geometry g, int triangle)
        {
            return g.moved[g.welded[g.triangles[triangle * 3]]] || g.moved[g.welded[g.triangles[triangle * 3 + 1]]] || g.moved[g.welded[g.triangles[triangle * 3 + 2]]];
        }

        // Safety rings: hidden triangles within the given number of steps from anything kept stay, so sampling
        // gaps and small pose changes at clothing edges never open cracks. Triangles moved by live shapes stay.
        private static bool[] Dilate(Geometry g, bool[] hidden, int rings)
        {
            int count = g.TriangleCount;
            var keep = new bool[count];
            for (int t = 0; t < count; t++) keep[t] = !hidden[t] || TouchesMoved(g, t);
            for (int ring = 0; ring < rings; ring++)
            {
                var nearKept = new bool[g.moved.Length];
                for (int t = 0; t < count; t++)
                    if (keep[t])
                        for (int k = 0; k < 3; k++) nearKept[g.welded[g.triangles[t * 3 + k]]] = true;
                for (int t = 0; t < count; t++)
                    if (!keep[t] && (nearKept[g.welded[g.triangles[t * 3]]] || nearKept[g.welded[g.triangles[t * 3 + 1]]] || nearKept[g.welded[g.triangles[t * 3 + 2]]]))
                        keep[t] = true;
            }
            return keep.Select(k => !k).ToArray();
        }

        // Only index buffers change: vertices, weights, bind poses, blend shapes and slots stay as they are.
        private static void Apply(Geometry g, bool[] cut, Func<Mesh, Mesh> save)
        {
            var skinned = (SkinnedMeshRenderer)g.renderer;
            Mesh original = skinned.sharedMesh;
            Mesh result = g.ownsReadable ? g.readable : BSLKClubGeometry.ReadableCopy(original);
            if (g.ownsReadable) g.readable = null;
            result.name = original.name;
            var submeshes = Enumerable.Range(0, result.subMeshCount).Select(_ => new List<int>()).ToList();
            for (int t = 0; t < cut.Length; t++)
                if (!cut[t])
                    for (int k = 0; k < 3; k++) submeshes[g.triangleSubmesh[t]].Add(g.triangles[t * 3 + k]);
            Bounds bounds = result.bounds;
            for (int s = 0; s < submeshes.Count; s++) result.SetIndices(submeshes[s], MeshTopology.Triangles, s, false);
            result.bounds = bounds;
            var weights = new float[original.blendShapeCount];
            for (int s = 0; s < weights.Length; s++) weights[s] = skinned.GetBlendShapeWeight(s);
            skinned.sharedMesh = save(result);
            for (int s = 0; s < weights.Length && s < result.blendShapeCount; s++) skinned.SetBlendShapeWeight(s, weights[s]);
        }

        // Visibility sampling for one candidate renderer.
        private sealed class Tester
        {
            private readonly Bvh bvh;
            private readonly float reach, offset;

            public Tester(Bvh bvh, float reach, float offset)
            {
                this.bvh = bvh;
                this.reach = reach;
                this.offset = offset;
            }

            // only == null: test every triangle; otherwise only triangles marked there. skip: triangles already known hidden.
            public bool[] Hidden(Geometry g, int owner, bool[] ignore, bool[] only, float progress, bool[] skip = null)
            {
                int count = g.TriangleCount;
                Vector3[] p = g.positions;
                int[] tri = g.triangles;
                // Smooth per-position normals so every copy of a seam vertex is sampled the same way.
                var normals = new Vector3[g.moved.Length];
                var faces = new Vector3[count];
                for (int t = 0; t < count; t++)
                {
                    Vector3 a = p[tri[t * 3]], b = p[tri[t * 3 + 1]], c = p[tri[t * 3 + 2]];
                    Vector3 n = Vector3.Cross(b - a, c - a);
                    faces[t] = n;
                    for (int k = 0; k < 3; k++) normals[g.welded[tri[t * 3 + k]]] += n;
                }
                var result = new bool[count];
                // Rays are independent: vertices and then triangles are traced in parallel, in chunks so the
                // cancelable progress bar (main thread only) stays responsive.
                var position = new Vector3[g.moved.Length];
                var needed = new bool[g.moved.Length];
                for (int t = 0; t < count; t++)
                {
                    if ((skip != null && skip[t]) || (only != null && !only[t])) continue;
                    for (int k = 0; k < 3; k++) { int v = tri[t * 3 + k]; position[g.welded[v]] = p[v]; needed[g.welded[v]] = true; }
                }
                int[] ids = Enumerable.Range(0, needed.Length).Where(id => needed[id]).ToArray();
                var state = new sbyte[g.moved.Length]; // 0 unknown, 1 hidden, -1 visible
                const int Chunk = 8192;
                for (int start = 0; start < ids.Length; start += Chunk)
                {
                    BSLKClubOptimizer.Progress("Скрытые треугольники: " + g.renderer.name, progress);
                    System.Threading.Tasks.Parallel.For(start, Math.Min(ids.Length, start + Chunk), i =>
                    {
                        int id = ids[i];
                        state[id] = (sbyte)(PointHidden(position[id], Unit(normals[id]), owner, ignore) ? 1 : -1);
                    });
                }
                for (int start = 0; start < count; start += Chunk)
                {
                    BSLKClubOptimizer.Progress("Скрытые треугольники: " + g.renderer.name, progress);
                    System.Threading.Tasks.Parallel.For(start, Math.Min(count, start + Chunk), t =>
                    {
                        if (skip != null && skip[t]) { result[t] = true; return; }
                        if (only != null && !only[t]) return;
                        if (state[g.welded[tri[t * 3]]] < 0 || state[g.welded[tri[t * 3 + 1]]] < 0 || state[g.welded[tri[t * 3 + 2]]] < 0) return;
                        Vector3 face = faces[t];
                        float area = face.magnitude;
                        if (area < 1e-12f) return;
                        face /= area;
                        Vector3 v0 = p[tri[t * 3]], v1 = p[tri[t * 3 + 1]], v2 = p[tri[t * 3 + 2]], centre = (v0 + v1 + v2) / 3f;
                        result[t] = PointHidden(centre, face, owner, ignore) && PointHidden((v0 + centre) * 0.5f, face, owner, ignore) &&
                            PointHidden((v1 + centre) * 0.5f, face, owner, ignore) && PointHidden((v2 + centre) * 0.5f, face, owner, ignore);
                    });
                }
                return result;
            }

            private bool PointHidden(Vector3 point, Vector3 normal, int owner, bool[] ignore)
            {
                if (normal.sqrMagnitude < 0.5f) return false;
                Vector3 tangent = Vector3.Cross(normal, Mathf.Abs(normal.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                Vector3 bitangent = Vector3.Cross(normal, tangent);
                Vector3 origin = point + normal * offset;
                foreach (Vector3 d in Directions)
                {
                    Vector3 direction = tangent * d.x + bitangent * d.y + normal * d.z;
                    if (!bvh.AnyHit(origin, direction, reach, owner, ignore)) return false;
                }
                return true;
            }
        }

        // Bounding volume hierarchy over all cover triangles with a filtered any-hit query.
        private sealed class Bvh
        {
            private const int LeafSize = 4;
            private readonly float[] tri;      // v0, edge1, edge2, normal: 12 floats per triangle
            private readonly bool[] twoSided;
            public readonly int[] Owners, Local;
            private readonly int[] order;
            private readonly float[] boxes;  // min xyz, max xyz per node
            private readonly int[] first, count, left, right;
            // Per thread: visibility rays are traced in parallel.
            [ThreadStatic] private static int[] stack;

            public Bvh(List<Geometry> geometries)
            {
                var data = new List<float>();
                var sided = new List<bool>();
                var owners = new List<int>();
                var local = new List<int>();
                for (int o = 0; o < geometries.Count; o++)
                {
                    Geometry g = geometries[o];
                    if (!g.cover) continue;
                    Material[] materials = g.renderer.sharedMaterials;
                    for (int t = 0; t < g.TriangleCount; t++)
                    {
                        int s = g.triangleSubmesh[t];
                        // Missing slots do not draw; see-through materials do not hide what is behind them.
                        Material material = s < materials.Length ? materials[s] : null;
                        if (material == null || SeeThrough(material) || TouchesMoved(g, t) || g.dynamic[t]) continue;
                        Vector3 a = g.positions[g.triangles[t * 3]], b = g.positions[g.triangles[t * 3 + 1]], c = g.positions[g.triangles[t * 3 + 2]];
                        Vector3 e1 = b - a, e2 = c - a, n = Vector3.Cross(e1, e2);
                        if (n.sqrMagnitude < 1e-20f) continue;
                        n = Unit(n);
                        data.Add(a.x); data.Add(a.y); data.Add(a.z);
                        data.Add(e1.x); data.Add(e1.y); data.Add(e1.z);
                        data.Add(e2.x); data.Add(e2.y); data.Add(e2.z);
                        data.Add(n.x); data.Add(n.y); data.Add(n.z);
                        sided.Add(material.HasProperty("_Cull") && material.GetFloat("_Cull") == 0f);
                        owners.Add(o);
                        local.Add(t);
                    }
                }
                tri = data.ToArray();
                twoSided = sided.ToArray();
                Owners = owners.ToArray();
                Local = local.ToArray();
                order = Enumerable.Range(0, Owners.Length).ToArray();
                var centres = new float[Owners.Length * 3];
                for (int t = 0; t < Owners.Length; t++)
                    for (int k = 0; k < 3; k++)
                        centres[t * 3 + k] = tri[t * 12 + k] + (tri[t * 12 + 3 + k] + tri[t * 12 + 6 + k]) / 3f;
                var nodes = new Nodes();
                if (Owners.Length > 0) Build(0, Owners.Length, centres, nodes);
                boxes = nodes.boxes.ToArray();
                first = nodes.first.ToArray();
                count = nodes.count.ToArray();
                left = nodes.left.ToArray();
                right = nodes.right.ToArray();
            }

            private sealed class Nodes
            {
                public readonly List<float> boxes = new List<float>();
                public readonly List<int> first = new List<int>(), count = new List<int>(), left = new List<int>(), right = new List<int>();
            }

            // Cutout, blended and refractive materials let the body show through. Besides the standard queue,
            // tag and keywords, toon shaders expose their mode as properties (Poiyomi _Mode, lilToon
            // _TransparentMode and shader variants, UTS _ClippingMode, alpha-to-coverage switches).
            internal static bool SeeThrough(Material material)
            {
                if (material.renderQueue >= (int)RenderQueue.AlphaTest) return true;
                string type = material.GetTag("RenderType", true, "");
                foreach (string word in new[] { "Transparent", "Cutout", "Fade" })
                    if (type.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                foreach (string keyword in material.shaderKeywords)
                    foreach (string word in new[] { "ALPHATEST", "ALPHABLEND", "ALPHAPREMULTIPLY", "CUTOUT" })
                        if (keyword.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                foreach (string property in new[] { "_Mode", "_TransparentMode", "_ClippingMode", "_AlphaToMask", "_AlphaToCoverage", "_TransparentEnabled" })
                    if (material.HasProperty(property) && material.GetFloat(property) > 0f) return true;
                string shader = material.shader != null ? material.shader.name : "";
                foreach (string word in new[] { "cutout", "transparent", "fade", "fur", "gem", "refraction", "glass", "trans" })
                    if (shader.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return false;
            }

            private int Build(int start, int length, float[] centres, Nodes nodes)
            {
                int node = nodes.count.Count;
                nodes.first.Add(start); nodes.count.Add(length); nodes.left.Add(-1); nodes.right.Add(-1);
                float[] min = { float.MaxValue, float.MaxValue, float.MaxValue }, max = { float.MinValue, float.MinValue, float.MinValue };
                float[] cmin = { float.MaxValue, float.MaxValue, float.MaxValue }, cmax = { float.MinValue, float.MinValue, float.MinValue };
                for (int i = start; i < start + length; i++)
                {
                    int t = order[i] * 12;
                    for (int k = 0; k < 3; k++)
                    {
                        float a = tri[t + k], b = a + tri[t + 3 + k], c = a + tri[t + 6 + k], centre = centres[order[i] * 3 + k];
                        min[k] = Math.Min(min[k], Math.Min(a, Math.Min(b, c)));
                        max[k] = Math.Max(max[k], Math.Max(a, Math.Max(b, c)));
                        cmin[k] = Math.Min(cmin[k], centre);
                        cmax[k] = Math.Max(cmax[k], centre);
                    }
                }
                nodes.boxes.AddRange(min);
                nodes.boxes.AddRange(max);
                if (length <= LeafSize) return node;
                int axis = 0;
                for (int k = 1; k < 3; k++) if (cmax[k] - cmin[k] > cmax[axis] - cmin[axis]) axis = k;
                float split = (cmin[axis] + cmax[axis]) * 0.5f;
                int lo = start, hi = start + length - 1;
                while (lo <= hi)
                {
                    if (centres[order[lo] * 3 + axis] < split) lo++;
                    else { int swap = order[lo]; order[lo] = order[hi]; order[hi] = swap; hi--; }
                }
                int half = lo - start;
                if (half == 0 || half == length) half = length / 2; // identical centres
                nodes.count[node] = 0;
                int l = Build(start, half, centres, nodes), r = Build(start + half, length - half, centres, nodes);
                nodes.left[node] = l;
                nodes.right[node] = r;
                return node;
            }

            public bool AnyHit(Vector3 origin, Vector3 direction, float reach, int skipOwner, bool[] ignore)
            {
                if (Owners.Length == 0) return false;
                float ox = origin.x, oy = origin.y, oz = origin.z, dx = direction.x, dy = direction.y, dz = direction.z;
                float ix = 1f / (Math.Abs(dx) > 1e-12f ? dx : 1e-12f), iy = 1f / (Math.Abs(dy) > 1e-12f ? dy : 1e-12f), iz = 1f / (Math.Abs(dz) > 1e-12f ? dz : 1e-12f);
                int sp = 0;
                if (stack == null) stack = new int[256];
                stack[sp++] = 0;
                while (sp > 0)
                {
                    int node = stack[--sp], b = node * 6;
                    float t1 = (boxes[b] - ox) * ix, t2 = (boxes[b + 3] - ox) * ix;
                    float near = Math.Min(t1, t2), far = Math.Max(t1, t2);
                    t1 = (boxes[b + 1] - oy) * iy; t2 = (boxes[b + 4] - oy) * iy;
                    near = Math.Max(near, Math.Min(t1, t2)); far = Math.Min(far, Math.Max(t1, t2));
                    t1 = (boxes[b + 2] - oz) * iz; t2 = (boxes[b + 5] - oz) * iz;
                    near = Math.Max(near, Math.Min(t1, t2)); far = Math.Min(far, Math.Max(t1, t2));
                    if (far < Math.Max(near, 0f) || near > reach) continue;
                    if (left[node] >= 0)
                    {
                        if (sp + 2 > stack.Length) return false; // pathological depth: treat as visible
                        stack[sp++] = left[node];
                        stack[sp++] = right[node];
                        continue;
                    }
                    for (int i = first[node], end = first[node] + count[node]; i < end; i++)
                    {
                        int id = order[i];
                        if (Owners[id] == skipOwner || ignore != null && ignore[id]) continue;
                        int t = id * 12;
                        // A single-sided face is drawn only toward its normal; the viewer looks back along the ray.
                        if (!twoSided[id] && tri[t + 9] * dx + tri[t + 10] * dy + tri[t + 11] * dz <= 0f) continue;
                        float e1x = tri[t + 3], e1y = tri[t + 4], e1z = tri[t + 5], e2x = tri[t + 6], e2y = tri[t + 7], e2z = tri[t + 8];
                        float px = dy * e2z - dz * e2y, py = dz * e2x - dx * e2z, pz = dx * e2y - dy * e2x;
                        float det = e1x * px + e1y * py + e1z * pz;
                        if (Math.Abs(det) < 1e-14f) continue;
                        float inv = 1f / det;
                        float sx = ox - tri[t], sy = oy - tri[t + 1], sz = oz - tri[t + 2];
                        float u = (sx * px + sy * py + sz * pz) * inv;
                        // A small overlap keeps rays through shared edges and vertices from slipping between
                        // neighbouring triangles because of rounding; 0.1% of a triangle cannot hide a real gap.
                        if (u < -1e-3f || u > 1.001f) continue;
                        float qx = sy * e1z - sz * e1y, qy = sz * e1x - sx * e1z, qz = sx * e1y - sy * e1x;
                        float v = (dx * qx + dy * qy + dz * qz) * inv;
                        if (v < -1e-3f || u + v > 1.001f) continue;
                        float distance = (e2x * qx + e2y * qy + e2z * qz) * inv;
                        if (distance > 0f && distance <= reach) return true;
                    }
                }
                return false;
            }
        }
    }
}
