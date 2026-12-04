using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace BSLK.Optimizer
{
    // A set of limits the copy must fit. The default is the BELKA&STRELKA club; other clubs and events
    // use their own numbers through a custom profile.
    [Serializable]
    public sealed class BSLKClubLimits
    {
        public string name = "BELKA&STRELKA";
        public long triangles = BSLKClubOptimizer.TriangleLimit;
        public int slots = BSLKClubOptimizer.SlotLimit;
        public float textureMiB = BSLKClubOptimizer.TextureLimit / 1048576f;
        public int particles = BSLKClubOptimizer.ParticleLimit;
        public int collisions = BSLKClubOptimizer.CollisionLimit;

        private const string PrefsKey = "BSLK-Optimizer.CustomLimits";

        public long TextureBytes { get { return (long)(textureMiB * 1048576.0); } }

        public BSLKClubLimits Clone() { return (BSLKClubLimits)MemberwiseClone(); }

        public static BSLKClubLimits LoadCustom()
        {
            var limits = new BSLKClubLimits { name = "Свой профиль" };
            string json = EditorPrefs.GetString(PrefsKey, "");
            if (!string.IsNullOrEmpty(json))
                try { JsonUtility.FromJsonOverwrite(json, limits); } catch (ArgumentException) { }
            limits.Sanitize();
            return limits;
        }

        public static void SaveCustom(BSLKClubLimits limits)
        {
            limits.Sanitize();
            EditorPrefs.SetString(PrefsKey, JsonUtility.ToJson(limits));
        }

        public void Sanitize()
        {
            triangles = Math.Max(1000, triangles);
            slots = Math.Max(1, slots);
            textureMiB = Mathf.Max(1, textureMiB);
            particles = Math.Max(0, particles);
            collisions = Math.Max(0, collisions);
            if (string.IsNullOrWhiteSpace(name)) name = "Свой профиль";
        }

        public string Summary()
        {
            return (triangles % 1000 == 0 ? triangles / 1000 + "K" : triangles.ToString()) + " треуг. • " + slots + " слотов • " +
                BSLKClubInsights.Number(textureMiB) + " MiB • " + particles + " частиц • " + collisions + " коллизий";
        }
    }

    // Brings the triangle count under a budget by simplifying the meshes with the highest triangle
    // density first: a ring or a boot sole with tens of thousands of triangles gives them up long before
    // a dress or the body, whose triangles are spread over a large surface.
    internal static class BSLKClubAutoSimplify
    {
        internal const string OriginalMarker = "bslk-original:";

        internal sealed class Entry
        {
            public Renderer renderer;
            public int triangles, planned;
            public double area;
        }

        // Meshes the descriptor uses for visemes and eyelids: simplifying them breaks the face.
        internal static HashSet<Renderer> FaceRenderers(GameObject target)
        {
            var face = new HashSet<Renderer>();
            Component descriptor = target.GetComponents<Component>().FirstOrDefault(x => x != null && x.GetType().Name == "VRCAvatarDescriptor");
            if (descriptor == null) return face;
            using (var serialized = new SerializedObject(descriptor))
                foreach (string property in new[] { "VisemeSkinnedMesh", "customEyeLookSettings.eyelidsSkinnedMesh" })
                    if (serialized.FindProperty(property)?.objectReferenceValue is Renderer renderer) face.Add(renderer);
            return face;
        }

        // Surface of the renderer's world bounds: a cheap size measure that also works for meshes
        // without Read/Write. Small, dense items get a small area and therefore a high density.
        private static double Area(Renderer renderer, Mesh mesh)
        {
            Bounds bounds = renderer.bounds;
            if (bounds.size == Vector3.zero)
                bounds = new Bounds(mesh.bounds.center, Vector3.Scale(mesh.bounds.size, renderer.transform.lossyScale));
            Vector3 s = bounds.size;
            return Math.Max(1e-6, 2.0 * (Math.Abs(s.x * s.y) + Math.Abs(s.y * s.z) + Math.Abs(s.z * s.x)));
        }

        // Every eligible mesh may keep at most `cap × area` triangles, never less than `floor` of its own.
        // The cap is the largest that fits the budget, so the densest meshes are cut first and furthest.
        internal static List<Entry> Plan(GameObject target, long budget, bool includeInactive, Func<Renderer, Mesh> meshOf, out string note, float floor = 0.25f)
        {
            var renderers = target.GetComponentsInChildren<Renderer>(true)
                .Where(r => (r is SkinnedMeshRenderer || r is MeshRenderer) && meshOf(r) != null &&
                    (includeInactive || BSLKClubGeometry.ActiveInAvatar(r.gameObject, target.transform))).ToList();
            long total = renderers.Sum(r => (long)BSLKClubGeometry.TriangleCount(meshOf(r)));
            HashSet<Renderer> face = FaceRenderers(target);
            // Meshes under 0.5% of the avatar (at least 100 triangles) give too little to be worth the risk.
            long minimum = Math.Max(100, total / 200);
            var entries = renderers.Where(r => !face.Contains(r) && BSLKClubGeometry.TriangleCount(meshOf(r)) >= minimum)
                .Select(r => new Entry { renderer = r, triangles = BSLKClubGeometry.TriangleCount(meshOf(r)), area = Area(r, meshOf(r)) }).ToList();
            long eligibleTotal = entries.Sum(e => (long)e.triangles);
            var plan = new List<Entry>();
            if (total <= budget) { note = "Сейчас " + total + " треугольников — уже в пределах цели " + budget + "."; return plan; }
            if (eligibleTotal == 0) { note = "Нет мешей, которые можно упростить (лицо и мелкие меши не трогаются)."; return plan; }
            long room = budget - (total - eligibleTotal);
            Func<Entry, double, int> keep = (e, cap) => Math.Max((int)Math.Ceiling(e.triangles * floor), (int)Math.Min(e.triangles, cap * e.area));
            Func<double, long> kept = cap => entries.Sum(e => (long)keep(e, cap));
            double low = 0, high = entries.Max(e => e.triangles / e.area);
            if (kept(0) < room)
                for (int i = 0; i < 64; i++)
                {
                    double middle = (low + high) / 2;
                    if (kept(middle) <= room) low = middle; else high = middle;
                }
            foreach (Entry entry in entries.OrderByDescending(e => e.triangles / e.area))
            {
                entry.planned = keep(entry, low);
                if (entry.planned < entry.triangles) plan.Add(entry);
            }
            long after = total - plan.Sum(e => (long)(e.triangles - e.planned));
            note = "Сейчас " + total + ", цель " + budget + ". Упростить " + plan.Count + " мешей, сначала самые плотные (много треугольников на маленькой площади) → ~" + after + "." +
                (after > budget ? " Даже так цель не достигается: остальное — лицо, мелкие меши и минимум " + Mathf.RoundToInt(floor * 100) + "% у каждого меша." : "") +
                " Края, швы UV и участки, которые blend shapes двигают по-разному, не упрощаются, поэтому итог может быть выше плана.";
            return plan;
        }

        // Head, neck, jaw, eyes and all hand/finger bones of a humanoid rig, plus everything under the head.
        internal static HashSet<int> ProtectedBones(Renderer renderer)
        {
            var result = new HashSet<int>();
            var skinned = renderer as SkinnedMeshRenderer;
            Animator animator = renderer.GetComponentInParent<Animator>();
            if (skinned == null || animator == null || !animator.isHuman) return result;
            var protectedTransforms = new HashSet<Transform>();
            foreach (HumanBodyBones bone in Enum.GetValues(typeof(HumanBodyBones)))
            {
                if (bone == HumanBodyBones.LastBone) continue;
                string name = bone.ToString();
                if (bone != HumanBodyBones.Head && bone != HumanBodyBones.Neck && bone != HumanBodyBones.Jaw && !name.Contains("Eye") && !name.Contains("Hand") &&
                    !name.Contains("Thumb") && !name.Contains("Index") && !name.Contains("Middle") && !name.Contains("Ring") && !name.Contains("Little")) continue;
                Transform transform = animator.GetBoneTransform(bone);
                if (transform == null) continue;
                protectedTransforms.Add(transform);
                if (bone == HumanBodyBones.Head || bone == HumanBodyBones.LeftHand || bone == HumanBodyBones.RightHand)
                    foreach (Transform child in transform.GetComponentsInChildren<Transform>(true)) protectedTransforms.Add(child);
            }
            Transform[] bones = skinned.bones;
            for (int i = 0; i < bones.Length; i++) if (bones[i] != null && protectedTransforms.Contains(bones[i])) result.Add(i);
            return result;
        }

        // Remembers the mesh a simplified mesh was made from, so the window can restore it later.
        internal static void MarkOriginal(Mesh simplified, Mesh original)
        {
            string path = AssetDatabase.GetAssetPath(simplified);
            AssetImporter importer = string.IsNullOrEmpty(path) ? null : AssetImporter.GetAtPath(path);
            if (importer == null || original == null) return;
            importer.userData = OriginalMarker + GlobalObjectId.GetGlobalObjectIdSlow(original);
            AssetDatabase.WriteImportSettingsIfDirty(path);
        }

        // Club pipeline: simplify toward the triangle limit, re-planning from the unsimplified meshes when
        // locked seams and shapes leave the result above the budget.
        internal static void Run(BSLKClubOptimizer.Context c, long budget)
        {
            var originals = new Dictionary<Renderer, Mesh>();
            Func<Renderer, Mesh> original = r => originals.TryGetValue(r, out Mesh mesh) ? mesh : BSLKClubGeometry.MeshOf(r);
            long before = BSLKClubOptimizer.TriangleTotal(c.avatar), current = before, goal = budget;
            int simplified = 0, failed = 0;
            float floor = 0.25f;
            for (int pass = 0; pass < 4 && current > budget; pass++)
            {
                // The last pass may cut deeper than a quarter of a mesh: only reached when the limit is still missed.
                if (pass == 3) floor = 0.1f;
                List<Entry> plan = Plan(c.avatar, goal, true, original, out string _, floor);
                if (plan.Count == 0) break;
                for (int i = 0; i < plan.Count; i++)
                {
                    Entry entry = plan[i];
                    BSLKClubOptimizer.Progress("Автоупрощение: " + entry.renderer.name, (float)i / plan.Count);
                    Mesh source = original(entry.renderer);
                    try
                    {
                        Mesh mesh = BSLKClubGeometry.Simplify(source, (float)entry.planned / entry.triangles, true, ProtectedBones(entry.renderer));
                        BSLKClubOptimizer.SaveMesh(c, mesh);
                        if (!originals.ContainsKey(entry.renderer))
                        {
                            originals[entry.renderer] = source;
                            simplified++;
                        }
                        BSLKClubGeometry.Assign(entry.renderer, mesh);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error)
                    {
                        failed++;
                        c.notes.Add("Автоупрощение пропустило " + BSLKClubOptimizer.Relative(entry.renderer.transform, c) + ": " + error.Message);
                    }
                }
                current = BSLKClubOptimizer.TriangleTotal(c.avatar);
                // Seams and shape-locked areas stop short of the plan: aim lower next time by the overshoot.
                goal -= Math.Max(current - budget, budget / 100);
            }
            // Keep each unsimplified mesh next to its result so the window can restore any single item.
            foreach (var pair in originals)
            {
                Mesh mesh = BSLKClubGeometry.MeshOf(pair.Key);
                string path = AssetDatabase.GetAssetPath(pair.Value);
                if (mesh == pair.Value || !c.copiedPaths.Contains(path)) continue;
                c.keepPaths.Add(path);
                MarkOriginal(mesh, pair.Value);
            }
            c.notes.Add("Автоупрощение: треугольников " + before + " → " + current + " (лимит " + budget + "), упрощено мешей: " + simplified +
                (failed > 0 ? ", пропущено: " + failed : "") + ". Сначала упрощаются самые плотные меши; лицо, голова и кисти не трогаются. Вернуть любой меш можно на вкладке «Инструменты».");
            if (simplified > 0)
                c.tradeoffs.Add("Упрощена геометрия " + simplified + " мешей ради лимита треугольников" + (floor < 0.25f ? " (часть — до 10% исходного)" : "") + ".");
            if (current > budget) c.tradeoffs.Add("Лимит треугольников не достигнут автоматически: " + current + " / " + budget + ".");
        }
    }

    // Checks of the finished copy: animation bindings that lost their target, and how the copy looks
    // next to the source from four sides.
    internal static class BSLKClubVerify
    {
        // "path|Type" of every binding whose object or component is missing. Clips of nested Animators
        // resolve against another root and are skipped.
        internal static HashSet<string> BrokenBindings(GameObject avatar)
        {
            var broken = new HashSet<string>();
            Transform root = avatar.transform;
            var nested = new HashSet<AnimationClip>();
            foreach (Animator animator in avatar.GetComponentsInChildren<Animator>(true))
                if (animator.transform != root && animator.runtimeAnimatorController != null)
                    nested.UnionWith(animator.runtimeAnimatorController.animationClips);
            foreach (AnimationClip clip in BSLKClubOptimizer.AvatarClips(avatar))
            {
                if (clip == null || nested.Contains(clip)) continue;
                foreach (EditorCurveBinding binding in AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)))
                {
                    if (binding.type == null) continue;
                    Transform target = string.IsNullOrEmpty(binding.path) ? root : root.Find(binding.path);
                    bool found = target != null && (binding.type == typeof(GameObject) || binding.type == typeof(Transform) ||
                        !typeof(Component).IsAssignableFrom(binding.type) || target.GetComponent(binding.type) != null);
                    if (!found) broken.Add(binding.path + "|" + binding.type.Name);
                }
            }
            return broken;
        }

        internal static void ReportBindings(BSLKClubOptimizer.Context c, HashSet<string> before)
        {
            List<string> added = BrokenBindings(c.avatar).Except(before).OrderBy(x => x).ToList();
            if (added.Count == 0)
            {
                c.checks.Add("Анимации: новых привязок без цели нет" + (before.Count > 0 ? " (в исходнике их уже было " + before.Count + ", они не считаются)." : "."));
                return;
            }
            c.checks.Add("ПРОВЕРЬТЕ анимации: " + added.Count + " новых привязок без цели (объект или компонент удалён): " +
                string.Join(", ", added.Take(10).Select(x => x.Replace("|", " → "))) + (added.Count > 10 ? " …" : "") + ".");
        }

        // A skinned mesh whose bindposes no longer match the renderer's bones is not drawn at all.
        // Only breakage the copy added is reported.
        internal static void ReportSkinning(BSLKClubOptimizer.Context c, GameObject source)
        {
            Func<GameObject, HashSet<string>> broken = avatar => new HashSet<string>(avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(r => r.sharedMesh != null && r.sharedMesh.bindposes.Length > 0 && r.bones.Length != r.sharedMesh.bindposes.Length)
                .Select(r => AnimationUtility.CalculateTransformPath(r.transform, avatar.transform)));
            List<string> added = broken(c.avatar).Except(broken(source)).OrderBy(x => x).ToList();
            if (added.Count == 0)
            {
                c.checks.Add("Скиннинг: у всех мешей кости совпадают с bindposes.");
                return;
            }
            c.checks.Add("ОШИБКА скиннинга: " + added.Count + " мешей не будут видны (число костей не совпадает с bindposes): " +
                string.Join(", ", added.Take(10)) + (added.Count > 10 ? " …" : "") + ". Не загружайте эту копию и сообщите разработчику.");
        }

        private const int Width = 256, Height = 512;

        // Renders the source and the copy from the front, back and sides in a preview scene, so nothing in
        // the user's scene changes. Writes Compare.png (source | copy | differences) into the result folder.
        internal static void CompareViews(BSLKClubOptimizer.Context c, GameObject source)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                c.checks.Add("Визуальное сравнение: НЕ ВЫПОЛНЕНО (Unity запущен без графики).");
                return;
            }
            Scene scene = EditorSceneManager.NewPreviewScene();
            var made = new List<GameObject>();
            RenderTexture target = null;
            Texture2D readable = null, sheet = null;
            try
            {
                GameObject a = Clone(source, scene, made), b = Clone(c.avatar, scene, made);
                Bounds bounds = Bounds(a);
                if (bounds.size == Vector3.zero) { c.checks.Add("Визуальное сравнение: НЕ ВЫПОЛНЕНО (у аватара нет видимых мешей)."); return; }
                var lightObject = new GameObject("BSLK Compare Light");
                made.Add(lightObject);
                SceneManager.MoveGameObjectToScene(lightObject, scene);
                Light light = lightObject.AddComponent<Light>();
                light.type = LightType.Directional;
                light.shadows = LightShadows.None;
                lightObject.transform.rotation = Quaternion.LookRotation(-source.transform.forward + Vector3.down * 0.6f, Vector3.up);
                var cameraObject = new GameObject("BSLK Compare Camera");
                made.Add(cameraObject);
                SceneManager.MoveGameObjectToScene(cameraObject, scene);
                Camera camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.scene = scene;
                camera.cameraType = CameraType.Preview;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = new Color(0.25f, 0.25f, 0.25f, 0);
                camera.fieldOfView = 30;
                float distance = Mathf.Max(bounds.extents.y / Mathf.Tan(15 * Mathf.Deg2Rad), bounds.extents.x * 2.2f) * 1.1f + bounds.extents.magnitude;
                camera.nearClipPlane = 0.01f;
                camera.farClipPlane = distance * 3;
                target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                camera.targetTexture = target;
                readable = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
                sheet = new Texture2D(Width * 3, Height * 4, TextureFormat.RGBA32, false);
                string[] names = { "спереди", "сзади", "слева", "справа" };
                Vector3 forward = source.transform.forward, right = source.transform.right;
                Vector3[] directions = { forward, -forward, -right, right };
                var results = new List<string>();
                float worst = 0;
                for (int view = 0; view < 4; view++)
                {
                    cameraObject.transform.position = bounds.center + directions[view] * distance;
                    cameraObject.transform.rotation = Quaternion.LookRotation(-directions[view], Vector3.up);
                    Color32[] first = Render(camera, a, b, target, readable), second = Render(camera, b, a, target, readable);
                    Color32 background = camera.backgroundColor;
                    int figure = 0, different = 0;
                    var diff = new Color32[first.Length];
                    for (int i = 0; i < first.Length; i++)
                    {
                        bool inFigure = !Same(first[i], background) || !Same(second[i], background);
                        int delta = Math.Max(Math.Max(Math.Abs(first[i].r - second[i].r), Math.Abs(first[i].g - second[i].g)), Math.Abs(first[i].b - second[i].b));
                        byte grey = (byte)((second[i].r + second[i].g + second[i].b) / 6);
                        diff[i] = new Color32(grey, grey, grey, 255);
                        if (!inFigure) continue;
                        figure++;
                        if (delta <= 48) continue;
                        different++;
                        diff[i] = new Color32(255, 40, 40, 255);
                    }
                    int row = (3 - view) * Height;
                    sheet.SetPixels32(0, row, Width, Height, first);
                    sheet.SetPixels32(Width, row, Width, Height, second);
                    sheet.SetPixels32(Width * 2, row, Width, Height, diff);
                    float fraction = figure > 0 ? (float)different / figure : 0;
                    worst = Mathf.Max(worst, fraction);
                    results.Add(names[view] + " " + (fraction * 100).ToString("F1") + "%");
                }
                sheet.Apply(false);
                string path = c.folder + "/Compare.png";
                File.WriteAllBytes(path, sheet.EncodeToPNG());
                c.checks.Add((worst > 0.03f ? "ПРОВЕРЬТЕ внешний вид: " : "Визуальное сравнение: ") + "заметно отличаются " + string.Join(", ", results) +
                    " пикселей фигуры. Исходник | копия | отличия (красным): " + path + ".");
            }
            catch (Exception error) { c.checks.Add("Визуальное сравнение: НЕ ВЫПОЛНЕНО (" + error.Message + ")."); }
            finally
            {
                foreach (GameObject gameObject in made) if (gameObject != null) Object.DestroyImmediate(gameObject);
                if (target != null) { target.Release(); Object.DestroyImmediate(target); }
                if (readable != null) Object.DestroyImmediate(readable);
                if (sheet != null) Object.DestroyImmediate(sheet);
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        private static bool Same(Color32 a, Color32 b)
        {
            return Math.Abs(a.r - b.r) <= 2 && Math.Abs(a.g - b.g) <= 2 && Math.Abs(a.b - b.b) <= 2;
        }

        private static GameObject Clone(GameObject original, Scene scene, List<GameObject> made)
        {
            GameObject clone = Object.Instantiate(original);
            made.Add(clone);
            clone.transform.SetPositionAndRotation(original.transform.position, original.transform.rotation);
            clone.transform.localScale = original.transform.lossyScale;
            SceneManager.MoveGameObjectToScene(clone, scene);
            clone.SetActive(false);
            return clone;
        }

        private static Bounds Bounds(GameObject avatar)
        {
            avatar.SetActive(true);
            Bounds bounds = default;
            bool any = false;
            foreach (Renderer renderer in avatar.GetComponentsInChildren<Renderer>())
            {
                if (!renderer.enabled || !(renderer is SkinnedMeshRenderer || renderer is MeshRenderer)) continue;
                if (!any) { bounds = renderer.bounds; any = true; } else bounds.Encapsulate(renderer.bounds);
            }
            avatar.SetActive(false);
            return any ? bounds : new Bounds();
        }

        private static Color32[] Render(Camera camera, GameObject shown, GameObject hidden, RenderTexture target, Texture2D readable)
        {
            hidden.SetActive(false);
            shown.SetActive(true);
            camera.Render();
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = target;
            readable.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
            readable.Apply(false);
            RenderTexture.active = previous;
            shown.SetActive(false);
            return readable.GetPixels32();
        }
    }

    // Repeated runs for the same source replace the previous copy instead of piling up "Rae 1", "Rae 2"...
    internal static class BSLKClubCache
    {
        private const string MarkerFile = "Source.txt";

        // Only a saved scene object has a stable identity; others are never matched.
        private static string SourceId(GameObject source)
        {
            GlobalObjectId id = GlobalObjectId.GetGlobalObjectIdSlow(source);
            return id.targetObjectId == 0 || id.assetGUID.Empty() ? null : id.ToString();
        }

        internal static void WriteMarker(BSLKClubOptimizer.Context c, GameObject source)
        {
            string id = SourceId(source);
            if (id != null) File.WriteAllText(c.folder + "/" + MarkerFile, id);
        }

        // Earlier results of the same source go to the system trash (recoverable), their scene copies are
        // removed with Undo. A result still used by an unloaded scene or by another scene object is kept.
        internal static void ReplacePrevious(BSLKClubOptimizer.Context c, GameObject source)
        {
            string id = SourceId(source);
            if (id == null)
            {
                c.notes.Add("Прошлые версии не заменены: сохраните сцену с исходным аватаром, чтобы плагин мог их узнать.");
                return;
            }
            int replaced = 0;
            foreach (string folder in AssetDatabase.GetSubFolders(BSLKClubOptimizer.OutputRoot))
            {
                if (folder == c.folder || !File.Exists(folder + "/" + MarkerFile) || File.ReadAllText(folder + "/" + MarkerFile).Trim() != id) continue;
                string prefab = folder + "/Club.prefab";
                string guid = AssetDatabase.AssetPathToGUID(prefab);
                var instances = new List<GameObject>();
                bool blocked = false;
                var loaded = new HashSet<string>();
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    Scene scene = SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded) continue;
                    loaded.Add(scene.path);
                    foreach (GameObject root in scene.GetRootGameObjects())
                        foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                        {
                            if (instances.Any(x => t.IsChildOf(x.transform))) continue;
                            if (PrefabUtility.IsOutermostPrefabInstanceRoot(t.gameObject) && PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(t.gameObject) == prefab)
                                instances.Add(t.gameObject);
                            else if (t.GetComponents<Component>().Any(x => x != null && !(x is Transform) && UsesFolder(x, folder))) blocked = true;
                        }
                }
                // Saved scenes that are not open may still contain the old copy.
                if (!string.IsNullOrEmpty(guid))
                    foreach (string scenePath in AssetDatabase.FindAssets("t:Scene").Select(AssetDatabase.GUIDToAssetPath))
                        if (!loaded.Contains(scenePath) && File.Exists(scenePath) && File.ReadAllText(scenePath).Contains(guid)) blocked = true;
                if (blocked)
                {
                    c.notes.Add("Прошлая версия оставлена, она ещё используется в сценах: " + folder);
                    continue;
                }
                foreach (GameObject instance in instances) Undo.DestroyObjectImmediate(instance);
                if (AssetDatabase.MoveAssetToTrash(folder)) replaced++;
            }
            if (replaced > 0) c.notes.Add("Прошлые клубные версии этого аватара перемещены в корзину системы: " + replaced + ".");
        }

        private static bool UsesFolder(Component component, string folder)
        {
            using (var serialized = new SerializedObject(component))
            {
                SerializedProperty property = serialized.GetIterator();
                while (property.Next(true))
                    if (property.propertyType == SerializedPropertyType.ObjectReference && property.objectReferenceValue != null &&
                        AssetDatabase.GetAssetPath(property.objectReferenceValue).StartsWith(folder + "/", StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }

    // Runs the optimizer without the window: from the command line (-executeMethod) or from editor
    // automation (MCP, CI). Settings are JSON; every field is optional.
    public static class BSLKClubBatch
    {
        [Serializable]
        public sealed class Settings
        {
            public string scene = "";
            public string avatar = "";
            public string output = "";
            public bool singleOutfit = true, optimizeTextures = true, textureBudgetOnly = true, limitParticles = true;
            public bool mergeTextures = true, mergeMaterials = true, mergeMeshes = true, mergeAcrossItems = true;
            public bool removeUnusedShapesAndBones = true, keepMmdShapes = true, removeHiddenBody = false, hiddenUnderToggledClothing = true;
            public bool autoSimplify = true, autoCollisions = true, compareViews = true, replacePrevious = false;
            public string bake = "Auto";
            public int minimumTextureSize = 512;
            public float textureError = 0.02f;
            public BSLKClubLimits limits = new BSLKClubLimits();
        }

        [Serializable]
        private sealed class Summary
        {
            public bool success;
            public string folder = "", prefab = "", report = "", error = "";
        }

        // Unity -batchmode -projectPath <project> -executeMethod BSLK.Optimizer.BSLKClubBatch.Run -bslkSettings <settings.json>
        public static void Run()
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, "-bslkSettings");
            string json = index >= 0 && index + 1 < args.Length ? File.ReadAllText(args[index + 1]) : "{}";
            string summary = RunJson(json);
            Debug.Log("[BSLK-Optimizer] " + summary);
            if (Application.isBatchMode) EditorApplication.Exit(summary.Contains("\"success\":true") ? 0 : 1);
        }

        // Returns a JSON summary: success, folder, prefab, report, error.
        public static string RunJson(string json)
        {
            var summary = new Summary();
            Settings settings = new Settings();
            try
            {
                JsonUtility.FromJsonOverwrite(string.IsNullOrWhiteSpace(json) ? "{}" : json, settings);
                if (!string.IsNullOrEmpty(settings.scene)) EditorSceneManager.OpenScene(settings.scene, OpenSceneMode.Single);
                GameObject avatar = FindAvatar(settings.avatar);
                BSLKClubOptimizer.Result result = BSLKClubOptimizer.Create(avatar, ToOptions(settings));
                summary.success = true;
                summary.folder = result.folder;
                summary.prefab = result.folder + "/Club.prefab";
                summary.report = result.folder + "/Report.txt";
            }
            catch (Exception error) { summary.error = error.Message; }
            string text = JsonUtility.ToJson(summary);
            if (!string.IsNullOrEmpty(settings.output)) File.WriteAllText(settings.output, text);
            return text;
        }

        internal static BSLKClubOptimizer.Options ToOptions(Settings s)
        {
            BSLKClubOptimizer.BakeMode bake;
            if (!Enum.TryParse(s.bake, true, out bake)) bake = BSLKClubOptimizer.BakeMode.Auto;
            s.limits.Sanitize();
            return new BSLKClubOptimizer.Options
            {
                singleOutfit = s.singleOutfit, optimizeTextures = s.optimizeTextures, textureBudgetOnly = s.textureBudgetOnly, limitParticles = s.limitParticles,
                mergeTextures = s.mergeTextures, mergeMaterials = s.mergeMaterials, mergeMeshes = s.mergeMeshes, mergeAcrossItems = s.mergeAcrossItems,
                removeUnusedShapesAndBones = s.removeUnusedShapesAndBones, keepMmdShapes = s.keepMmdShapes, removeHiddenBody = s.removeHiddenBody,
                hiddenUnderToggledClothing = s.hiddenUnderToggledClothing, autoSimplify = s.autoSimplify, autoCollisions = s.autoCollisions,
                compareViews = s.compareViews, replacePrevious = s.replacePrevious, bake = bake,
                minimumTextureSize = s.minimumTextureSize, textureError = s.textureError, limits = s.limits
            };
        }

        // "Scene root/child/..." in any loaded scene; an empty path picks the only avatar descriptor.
        private static GameObject FindAvatar(string path)
        {
            var roots = new List<GameObject>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).isLoaded) roots.AddRange(SceneManager.GetSceneAt(i).GetRootGameObjects());
            if (string.IsNullOrEmpty(path))
            {
                List<GameObject> avatars = roots.Where(r => r.GetComponents<Component>().Any(x => x != null && x.GetType().Name == "VRCAvatarDescriptor") &&
                    !r.name.EndsWith("[" + BSLKClubOptimizer.Suffix + "]", StringComparison.Ordinal)).ToList();
                if (avatars.Count != 1) throw new ArgumentException("Укажите \"avatar\": в сцене " + avatars.Count + " аватаров.");
                return avatars[0];
            }
            string[] parts = path.Split(new[] { '/' }, 2);
            GameObject root = roots.FirstOrDefault(r => r.name == parts[0]);
            Transform found = root == null ? null : parts.Length == 1 ? root.transform : root.transform.Find(parts[1]);
            if (found == null) throw new ArgumentException("Аватар не найден в открытых сценах: " + path);
            return found.gameObject;
        }
    }
}
