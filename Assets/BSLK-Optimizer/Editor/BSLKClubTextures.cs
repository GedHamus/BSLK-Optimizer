using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BSLK.Optimizer
{
    internal static class BSLKClubTextures
    {
        internal static void Optimize(BSLKClubOptimizer.Context context, BSLKClubOptimizer.Options options)
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64 &&
                EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows &&
                EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneLinux64 &&
                EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneOSX)
            {
                context.notes.Add("Текстуры не изменены: адаптивное сжатие рассчитано на PC. Переключите Build Target на Standalone.");
                return;
            }
            var protectedCopies = new HashSet<Texture>();
            foreach (Texture texture in options.protectedTextures)
                if (texture != null && context.copies.TryGetValue(texture, out Object copy) && copy is Texture t) protectedCopies.Add(t);

            // Data maps may have shader semantics that image error cannot capture. Names cover Standard,
            // Poiyomi and lilToon (outline/fur vector maps, anisotropy tangents, smoothness, AO/shadow maps).
            string[] dataNames = { "mask", "normal", "bump", "height", "metal", "rough", "detail", "occlusion", "smooth", "gloss",
                "vector", "tangent", "parallax", "flow", "noise", "lut", "displace", "aomap", "shadowmap" };
            foreach (Material material in context.copies.Values.OfType<Material>().Concat(context.persisted.OfType<Material>()))
                foreach (string property in material.GetTexturePropertyNames())
                {
                    string name = property.ToLowerInvariant();
                    if (!dataNames.Any(name.Contains)) continue;
                    Texture texture = material.GetTexture(property);
                    if (texture != null) protectedCopies.Add(texture);
                }

            var sourceOf = new Dictionary<Texture2D, Texture2D>();
            foreach (var pair in context.copies)
                if (pair.Key is Texture2D original && pair.Value is Texture2D copy && !sourceOf.ContainsKey(copy)) sourceOf[copy] = original;
            HashSet<Texture> counted = BSLKClubOptimizer.RendererTextures(context.avatar);
            Texture2D[] textures = BSLKClubOptimizer.Textures(context.avatar).OfType<Texture2D>().OrderByDescending(t => Bytes(t)).ToArray();
            var candidates = new List<Candidate>();
            int protectedCount = 0;
            for (int i = 0; i < textures.Length; i++)
            {
                Texture2D texture = textures[i];
                string path = AssetDatabase.GetAssetPath(texture);
                BSLKClubOptimizer.Progress("Текстуры: " + texture.name, (float)i / Math.Max(1, textures.Length));
                if (!context.copiedPaths.Contains(path)) continue;
                TextureImporter importer = AssetImporter.GetAtPath(path) as TextureImporter;
                if (importer == null || protectedCopies.Contains(texture) || importer.textureType != TextureImporterType.Default ||
                    !importer.sRGBTexture || !IsColorFormat(texture.format) || texture.width > 4096 || texture.height > 4096)
                { protectedCount++; continue; }

                var candidate = new Candidate
                {
                    path = path, importer = importer, original = importer.GetPlatformTextureSettings("Standalone"), originalReadable = importer.isReadable,
                    width = texture.width, height = texture.height, mips = texture.mipmapCount > 1, beforeBytes = Bytes(texture), counts = counted.Contains(texture)
                };
                candidate.accepted = candidate.original;
                candidate.bytes = candidate.beforeBytes;
                candidate.size = Mathf.NextPowerOfTwo(Math.Max(texture.width, texture.height));
                sourceOf.TryGetValue(texture, out candidate.source);
                try
                {
                    Color32[] reference = Readback(texture, candidate.width, candidate.height);
                    // Retain existing block compression; BC7 only for uncompressed/automatic inputs. A fully
                    // opaque texture also tries DXT1, half the memory of BC7/DXT5; the error check decides.
                    candidate.format = IsCompact(texture.format) ? ExistingFormat(texture.format) : TextureImporterFormat.BC7;
                    if (candidate.format != TextureImporterFormat.DXT1 && reference.All(p => p.a == 255)) candidate.formats.Add(TextureImporterFormat.DXT1);
                    candidate.formats.Add(candidate.format);
                    // PC compression at the current resolution is always tried (even below the minimum size).
                    Step result = TryStep(candidate, candidate.size, reference, options.textureError, (float)i / Math.Max(1, textures.Length));
                    // Maximum saving: halve while the error stays within the threshold, budget or not.
                    if (!options.textureBudgetOnly)
                        for (int size = candidate.size / 2; result != Step.Failed && size >= options.minimumTextureSize; size /= 2)
                            result = TryStep(candidate, size, reference, options.textureError, (float)i / Math.Max(1, textures.Length));
                    candidates.Add(candidate);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { Restore(candidate, context, error); }
            }
            if (options.textureBudgetOnly) ShrinkToBudget(context, options, candidates);
            int changed = 0;
            foreach (Candidate candidate in candidates)
            {
                // Read/Write affects CPU memory, not the GPU budget; do not advertise it as VRAM savings.
                if (candidate.importer.isReadable) { candidate.importer.isReadable = false; candidate.importer.SaveAndReimport(); }
                if (!candidate.changed) continue;
                changed++;
                context.notes.Add("Текстура " + Path.GetFileNameWithoutExtension(candidate.path) + ": " + candidate.width + "×" + candidate.height + " → max " +
                    Math.Min(candidate.size, Math.Max(candidate.width, candidate.height)) + ", " + (candidate.beforeBytes / 1048576.0).ToString("F2") + " → " +
                    (candidate.bytes / 1048576.0).ToString("F2") + " MiB, " + candidate.format + ", ошибка " + candidate.error.ToString("F4") +
                    (candidate.escalated ? " (выше обычного порога — ради лимита)" : "") + ".");
            }
            context.notes.Add("Изменено текстур: " + changed + "; защищено/неподдерживаемых: " + protectedCount + "." +
                (options.textureBudgetOnly ? " Разрешение снижается только пока память текстур выше лимита; сжатие без видимых потерь применяется всегда." : ""));
            context.notes.Add("Проверка текстур — эвристика по пикселям, не оценка внешнего вида шейдера. Маски, normal maps, linear/HDR и текстуры >4096 автоматически не уменьшаются.");
        }

        private sealed class Candidate
        {
            public string path;
            public TextureImporter importer;
            public TextureImporterPlatformSettings original, accepted;
            public bool originalReadable, mips, counts, changed, escalated;
            public int width, height, size;
            public long beforeBytes, bytes;
            public readonly List<TextureImporterFormat> formats = new List<TextureImporterFormat>();
            public TextureImporterFormat format;
            public float error;
            public Texture2D source;
            public readonly bool[] exhausted = new bool[2];
        }

        private enum Step { Accepted, NoGain, Failed }

        // One candidate size: the first format that is smaller and within the error threshold is kept.
        // Formats that cannot save memory are not imported at all.
        private static Step TryStep(Candidate c, int size, Color32[] reference, float threshold, float progress)
        {
            bool imported = false, passed = false;
            try
            {
                foreach (TextureImporterFormat format in c.formats)
                {
                    if (Estimate(format, c.width, c.height, size, c.mips) >= c.bytes) continue;
                    BSLKClubOptimizer.Progress("Проверка " + Path.GetFileNameWithoutExtension(c.path) + " → " + size + " " + format, progress);
                    TextureImporterPlatformSettings settings = c.importer.GetPlatformTextureSettings("Standalone");
                    settings.name = "Standalone";
                    settings.overridden = true;
                    settings.maxTextureSize = size;
                    settings.format = format;
                    settings.crunchedCompression = false;
                    settings.compressionQuality = 100;
                    c.importer.SetPlatformTextureSettings(settings);
                    c.importer.SaveAndReimport();
                    imported = true;
                    Texture2D texture = AssetDatabase.LoadAssetAtPath<Texture2D>(c.path);
                    long bytes = Bytes(texture);
                    float error = Error(reference, Readback(texture, c.width, c.height), out float damagedFraction);
                    if (error > threshold || damagedFraction > 0.005f) continue;
                    passed = true;
                    if (bytes >= c.bytes) continue;
                    c.accepted = c.importer.GetPlatformTextureSettings("Standalone");
                    c.bytes = bytes;
                    c.size = Math.Min(size, Mathf.NextPowerOfTwo(Math.Max(texture.width, texture.height)));
                    c.format = format;
                    c.error = error;
                    c.changed = true;
                    imported = false;
                    return Step.Accepted;
                }
                return imported && !passed ? Step.Failed : Step.NoGain;
            }
            finally
            {
                // Leave the importer in the last accepted state.
                if (imported)
                {
                    c.importer.SetPlatformTextureSettings(c.accepted);
                    c.importer.SaveAndReimport();
                }
            }
        }

        // Memory of a block-compressed texture at a size limit, to skip imports that cannot save anything.
        private static long Estimate(TextureImporterFormat format, int width, int height, int size, bool mips)
        {
            int max = Math.Max(width, height);
            if (max > size) { width = Math.Max(1, (int)((long)width * size / max)); height = Math.Max(1, (int)((long)height * size / max)); }
            int block = format == TextureImporterFormat.DXT1 ? 8 : 16;
            long total = 0;
            while (true)
            {
                total += (long)((width + 3) / 4) * ((height + 3) / 4) * block;
                if (!mips || width == 1 && height == 1) return total;
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
        }

        // Budget mode: halve the largest counted textures, one step each per round, until the SDK-counted
        // texture memory fits. The second round accepts twice the error, and the report says so.
        private static void ShrinkToBudget(BSLKClubOptimizer.Context context, BSLKClubOptimizer.Options options, List<Candidate> candidates)
        {
            long limit = context.limits.TextureBytes, current = BSLKClubOptimizer.TextureBudgetBytes(context.avatar);
            if (current <= limit) return;
            long start = current;
            float[] thresholds = { options.textureError, Math.Min(0.1f, options.textureError * 2) };
            int reduced = 0;
            for (int level = 0; level < thresholds.Length && current > limit; level++)
                for (bool progress = true; progress && current > limit;)
                {
                    progress = false;
                    List<Candidate> round = candidates.Where(x => x.counts && x.source != null && !x.exhausted[level] && x.size / 2 >= options.minimumTextureSize)
                        .OrderByDescending(x => x.bytes).ToList();
                    for (int i = 0; i < round.Count && current > limit; i++)
                    {
                        Candidate candidate = round[i];
                        long old = candidate.bytes;
                        int oldSize = candidate.size;
                        try
                        {
                            Color32[] reference = Readback(candidate.source, candidate.width, candidate.height);
                            if (TryStep(candidate, candidate.size / 2, reference, thresholds[level], (float)i / round.Count) != Step.Accepted || candidate.size >= oldSize)
                            {
                                candidate.exhausted[level] = true;
                                continue;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception) { candidate.exhausted[0] = candidate.exhausted[1] = true; continue; }
                        if (oldSize == Mathf.NextPowerOfTwo(Math.Max(candidate.width, candidate.height))) reduced++;
                        if (level > 0) candidate.escalated = true;
                        current -= old - candidate.bytes;
                        progress = true;
                    }
                }
            current = BSLKClubOptimizer.TextureBudgetBytes(context.avatar);
            context.notes.Add("Память текстур (как в SDK): " + (start / 1048576.0).ToString("F1") + " → " + (current / 1048576.0).ToString("F1") + " MiB при лимите " +
                BSLKClubInsights.Number(context.limits.textureMiB) + " MiB.");
            int escalated = candidates.Count(x => x.escalated);
            if (reduced > 0) context.tradeoffs.Add("Снижено разрешение " + reduced + " текстур ради лимита памяти" + (escalated > 0 ? ", у " + escalated + " — с ошибкой выше обычного порога" : "") + ".");
            if (current > limit)
                context.tradeoffs.Add("Лимит памяти текстур не достигнут автоматически: защищённые текстуры, normal maps и маски не уменьшаются, минимум " + options.minimumTextureSize + " px.");
        }

        private static void Restore(Candidate candidate, BSLKClubOptimizer.Context context, Exception error)
        {
            candidate.importer.SetPlatformTextureSettings(candidate.original);
            candidate.importer.isReadable = candidate.originalReadable;
            candidate.importer.SaveAndReimport();
            context.notes.Add("Текстура сохранена без изменений: " + candidate.path + " — " + error.Message);
        }

        private static bool IsCompact(TextureFormat format)
        {
            return format == TextureFormat.DXT1 || format == TextureFormat.DXT1Crunched ||
                format == TextureFormat.DXT5 || format == TextureFormat.DXT5Crunched || format == TextureFormat.BC7;
        }

        private static bool IsColorFormat(TextureFormat format)
        {
            // HDR/data/packed formats must not be judged through an 8-bit color readback.
            return IsCompact(format) || format == TextureFormat.RGB24 || format == TextureFormat.RGBA32 ||
                format == TextureFormat.ARGB32 || format == TextureFormat.BGRA32;
        }

        private static TextureImporterFormat ExistingFormat(TextureFormat format)
        {
            if (format == TextureFormat.DXT1 || format == TextureFormat.DXT1Crunched) return TextureImporterFormat.DXT1;
            if (format == TextureFormat.DXT5 || format == TextureFormat.DXT5Crunched) return TextureImporterFormat.DXT5;
            return TextureImporterFormat.BC7;
        }

        internal static long Bytes(Texture2D texture)
        {
            long bytes = 0;
            for (int mip = 0; mip < texture.mipmapCount; mip++)
                bytes += (long)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.ComputeMipmapSize(
                    Math.Max(1, texture.width >> mip), Math.Max(1, texture.height >> mip), texture.graphicsFormat);
            return bytes;
        }

        // Compare sRGB-encoded values. In a Linear project an 8-bit linear target would
        // crush dark tones and hide compression damage in hair, shadows and dark clothing.
        internal static Color32[] Readback(Texture texture, int width, int height)
        {
            RenderTexture previous = RenderTexture.active;
            RenderTexture target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Texture2D readable = null;
            try
            {
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                readable = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
                readable.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                readable.Apply(false, false);
                return readable.GetPixels32();
            }
            finally
            {
                RenderTexture.active = previous;
                if (readable != null) Object.DestroyImmediate(readable);
                RenderTexture.ReleaseTemporary(target);
            }
        }

        internal static float Error(Color32[] reference, Color32[] candidate, out float damagedFraction)
        {
            if (reference.Length != candidate.Length || reference.Length == 0) throw new ArgumentException("Размеры изображений различаются.");
            double sum = 0;
            long damaged = 0;
            for (int i = 0; i < reference.Length; i++)
            {
                int r = reference[i].r - candidate[i].r, g = reference[i].g - candidate[i].g;
                int b = reference[i].b - candidate[i].b, a = reference[i].a - candidate[i].a;
                sum += r * r + g * g + b * b + a * a;
                if (Math.Max(Math.Max(Math.Abs(r), Math.Abs(g)), Math.Max(Math.Abs(b), Math.Abs(a))) > 32) damaged++;
            }
            damagedFraction = (float)damaged / reference.Length;
            return (float)Math.Sqrt(sum / (reference.Length * 4.0 * 255.0 * 255.0));
        }
    }
}

namespace BSLK.Optimizer
{
    using System.Text;
    using UnityEngine.Rendering;

    // Duplicate result-owned materials and textures collapse onto one copy each. Equality is strict:
    // same shader, keywords, queue, tags, passes and every shader property; textures must decode to
    // the same pixels with the same import settings.
    internal static class BSLKClubMaterials
    {
        internal static int MergeIdenticalMaterials(BSLKClubOptimizer.Context context)
        {
            var canonical = new Dictionary<string, Material>();
            var map = new Dictionary<Object, Object>();
            foreach (Material material in context.avatar.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials)
                .Concat(context.copies.Values.OfType<Material>()).Where(m => m != null).Distinct())
            {
                if (!context.copiedPaths.Contains(AssetDatabase.GetAssetPath(material)) || material.shader == null) continue;
                string signature = Signature(material);
                if (canonical.TryGetValue(signature, out Material existing)) map[material] = existing;
                else canonical[signature] = material;
            }
            if (map.Count > 0) BSLKClubOptimizer.RemapAll(context, map);
            context.notes.Add("Объединено одинаковых материалов: " + map.Count + ".");
            return map.Count;
        }

        private static string Signature(Material material)
        {
            var text = new StringBuilder();
            Shader shader = material.shader;
            text.Append(shader.GetInstanceID()).Append('|').Append(material.renderQueue).Append('|')
                .Append(string.Join(",", material.shaderKeywords.OrderBy(k => k))).Append('|')
                .Append(material.enableInstancing).Append(material.doubleSidedGI).Append((int)material.globalIlluminationFlags);
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                int id = shader.GetPropertyNameId(i);
                text.Append('|').Append(shader.GetPropertyName(i)).Append('=');
                switch (shader.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: text.Append(material.GetColor(id).ToString("R")); break;
                    case ShaderPropertyType.Vector: text.Append(material.GetVector(id).ToString("R")); break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range: text.Append(material.GetFloat(id).ToString("R")); break;
                    case ShaderPropertyType.Int: text.Append(material.GetInteger(id)); break;
                    case ShaderPropertyType.Texture:
                        Texture texture = material.GetTexture(id);
                        text.Append(texture != null ? texture.GetInstanceID() : 0).Append(material.GetTextureScale(id).ToString("R")).Append(material.GetTextureOffset(id).ToString("R"));
                        break;
                }
            }
            using (var serialized = new SerializedObject(material))
            {
                // Poiyomi renames properties marked "Renamed" (tag <property>Animated = 2) after the material's
                // name when it locks the shader; animations then target that name, so such materials stay apart.
                SerializedProperty tags = serialized.FindProperty("stringTagMap");
                if (tags != null && tags.isArray)
                    for (int i = 0; i < tags.arraySize; i++)
                    {
                        SerializedProperty pair = tags.GetArrayElementAtIndex(i);
                        string key = pair.FindPropertyRelative("first")?.stringValue, value = pair.FindPropertyRelative("second")?.stringValue;
                        if (key != null && key.EndsWith("Animated", StringComparison.Ordinal) && value == "2") { text.Append("|renamed:").Append(material.name); break; }
                    }
                foreach (string name in new[] { "stringTagMap", "disabledShaderPasses" })
                {
                    SerializedProperty property = serialized.FindProperty(name);
                    if (property == null) continue;
                    SerializedProperty end = property.GetEndProperty();
                    for (property.Next(true); !SerializedProperty.EqualContents(property, end); property.Next(true))
                        if (property.propertyType == SerializedPropertyType.String) text.Append('|').Append(property.stringValue);
                }
            }
            return text.ToString();
        }

        // Textures the user protected keep their own file so their exemption cannot spread or be lost.
        internal static int MergeDuplicateTextures(BSLKClubOptimizer.Context context, IEnumerable<Texture> protectedSources)
        {
            var exempt = new HashSet<Object>(protectedSources.Where(t => t != null && context.copies.ContainsKey(t)).Select(t => context.copies[t]));
            var textures = BSLKClubOptimizer.Textures(context.avatar).OfType<Texture2D>()
                .Where(t => !exempt.Contains(t) && context.copiedPaths.Contains(AssetDatabase.GetAssetPath(t)) && AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(t)) is TextureImporter)
                .ToList();
            var map = new Dictionary<Object, Object>();
            foreach (var group in textures.GroupBy(t => t.width + "x" + t.height + "|" + t.graphicsFormat + "|" + t.mipmapCount + "|" + ImportSignature(t)))
            {
                List<Texture2D> candidates = group.ToList();
                if (candidates.Count < 2) continue;
                var pixels = new Dictionary<Texture2D, Color32[]>();
                foreach (Texture2D texture in candidates)
                {
                    BSLKClubOptimizer.Progress("Поиск одинаковых текстур: " + texture.name, 0.5f);
                    pixels[texture] = BSLKClubTextures.Readback(texture, texture.width, texture.height);
                }
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (map.ContainsKey(candidates[i])) continue;
                    for (int j = i + 1; j < candidates.Count; j++)
                        if (!map.ContainsKey(candidates[j]) && Same(pixels[candidates[i]], pixels[candidates[j]])) map[candidates[j]] = candidates[i];
                }
            }
            if (map.Count > 0) BSLKClubOptimizer.RemapAll(context, map);
            context.notes.Add("Объединено одинаковых по содержимому текстур: " + map.Count + ".");
            return map.Count;
        }

        private static bool Same(Color32[] a, Color32[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i].r != b[i].r || a[i].g != b[i].g || a[i].b != b[i].b || a[i].a != b[i].a) return false;
            return true;
        }

        private static string ImportSignature(Texture2D texture)
        {
            var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture));
            TextureImporterPlatformSettings standalone = importer.GetPlatformTextureSettings("Standalone");
            TextureImporterPlatformSettings android = importer.GetPlatformTextureSettings("Android");
            return string.Join("|", importer.textureType, importer.textureShape, importer.sRGBTexture, importer.alphaSource, importer.alphaIsTransparency,
                importer.mipmapEnabled, importer.mipmapFilter, importer.streamingMipmaps, importer.wrapModeU, importer.wrapModeV, importer.filterMode,
                importer.anisoLevel, importer.npotScale, importer.maxTextureSize, importer.textureCompression, importer.crunchedCompression,
                importer.compressionQuality, standalone.overridden, standalone.maxTextureSize, standalone.format, standalone.crunchedCompression,
                android.overridden, android.maxTextureSize, android.format);
        }
    }
}
