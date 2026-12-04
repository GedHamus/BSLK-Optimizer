using System;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace BSLK.Optimizer
{
    // Optional integration: the optimizer also imports into a plain Unity project.
    internal static class BSLKClubSdk
    {
        internal sealed class Stats
        {
            public long triangles, slots, particles, collisions, lights;
            public double textureMegabytes;
        }

        private static Type FindType(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(name, false);
                if (type != null) return type;
            }
            return null;
        }

        private static object Member(object instance, string name)
        {
            if (instance == null) throw new InvalidOperationException("SDK не вернул " + name);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            FieldInfo field = instance.GetType().GetField(name, flags);
            if (field != null) return field.GetValue(instance);
            PropertyInfo property = instance.GetType().GetProperty(name, flags);
            if (property != null) return property.GetValue(instance);
            throw new MissingMemberException(instance.GetType().FullName, name);
        }

        private static MethodInfo PreprocessMethod()
        {
            Type callbacks = FindType("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks");
            return callbacks?.GetMethod("OnPreprocessAvatar", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(GameObject) }, null);
        }

        // Build-time components this tool does not interpret itself: anything marked IEditorOnly by the
        // SDK convention (Modular Avatar, NDMF plugins, Avatar Optimizer...) except VRCFury, which the
        // club pipeline reads directly, and the SDK's own components.
        internal static bool NeedsBake(GameObject avatar)
        {
            foreach (Component component in avatar.GetComponentsInChildren<Component>(true))
            {
                if (component == null) continue;
                Type type = component.GetType();
                string space = type.Namespace ?? "";
                if (space.StartsWith("VF", StringComparison.Ordinal) || space.StartsWith("VRC", StringComparison.Ordinal)) continue;
                if (space.StartsWith("nadena.dev", StringComparison.Ordinal) || type.GetInterfaces().Any(i => i.FullName == "VRC.SDKBase.IEditorOnly")) return true;
            }
            return false;
        }

        // Runs the upload preprocessors on the club copy itself, before it is optimized, so the result is
        // what VRChat would receive: the build components are gone and their output is plain data.
        internal static void Bake(BSLKClubOptimizer.Context c)
        {
            MethodInfo preprocess = PreprocessMethod();
            if (preprocess == null) throw new InvalidOperationException("Для запуска build-плагинов нужен VRChat SDK.");
            bool success;
            try { success = (bool)preprocess.Invoke(null, new object[] { c.avatar }); }
            catch (TargetInvocationException e) { throw new InvalidOperationException("Build-плагин завершился ошибкой: " + e.InnerException?.Message, e.InnerException); }
            if (!success) throw new InvalidOperationException("Сборка остановлена одним из build-плагинов. Подробности в консоли Unity.");
            c.baked = true;
            c.notes.Add("Build-плагины (Modular Avatar/NDMF, VRCFury и др.) выполнены на копии до оптимизации, как при загрузке: в копии больше нет их компонентов, оптимизирован итоговый аватар.");
        }

        // Runs the same preprocess callbacks as an upload (VRCFury, d4rkAvatarOptimizer, Modular
        // Avatar...) on a temporary clone, like VRCFury's "Build a Test Copy", and analyzes the output.
        // The clone is always destroyed; the avatar itself is not processed.
        internal static bool TryAnalyzeBuilt(GameObject avatar, out string report, out string reason, BSLKClubLimits limits = null)
        {
            report = null;
            reason = "";
            MethodInfo preprocess = PreprocessMethod();
            if (preprocess == null)
            {
                reason = "VRChat SDK не установлен или эта версия API сборки не поддерживается.";
                return false;
            }
            GameObject clone = UnityEngine.Object.Instantiate(avatar);
            clone.name = avatar.name + " (проверка сборки)";
            clone.SetActive(true);
            try
            {
                if (!(bool)preprocess.Invoke(null, new object[] { clone }))
                {
                    reason = "Сборка остановлена одним из build-плагинов. Подробности в консоли Unity.";
                    return false;
                }
                // Build plugins have already run, so the "check after build components" hint does not apply.
                string analysis = string.Join("\n", BSLKClubOptimizer.Analyze(clone, limits).Split('\n').Where(line => !line.StartsWith("Есть сборочные компоненты", StringComparison.Ordinal)));
                report = analysis + "\nКТО ЗАНИМАЕТ ЛИМИТЫ (ПОСЛЕ СБОРКИ)\n" + BSLKClubInsights.Format(BSLKClubInsights.Collect(clone, 8, limits));
                return true;
            }
            catch (Exception e)
            {
                reason = "Сборка завершилась ошибкой: " + (e.InnerException ?? e).Message;
                return false;
            }
            finally
            {
                if (clone != null) UnityEngine.Object.DestroyImmediate(clone);
            }
        }

        internal static bool TryRead(GameObject avatar, out Stats result, out string reason)
        {
            result = null;
            reason = "VRChat SDK не установлен или эта версия API не поддерживается.";
            try
            {
                Type statsType = FindType("VRC.SDKBase.Validation.Performance.Stats.AvatarPerformanceStats");
                Type calculator = FindType("VRC.SDKBase.Validation.Performance.AvatarPerformance");
                if (statsType == null || calculator == null) return false;
                MethodInfo method = calculator.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m =>
                    m.Name == "CalculatePerformanceStats" && m.GetParameters().Length == 4 &&
                    m.GetParameters()[0].ParameterType == typeof(string) && m.GetParameters()[1].ParameterType == typeof(GameObject) &&
                    m.GetParameters()[2].ParameterType == statsType && m.GetParameters()[3].ParameterType == typeof(bool));
                if (method == null) return false;
                // The SDK control panel normally initializes these resources. Our window may
                // be opened before that panel (and batch-mode tests never open the panel).
                statsType.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
                object stats = Activator.CreateInstance(statsType, new object[] { false });
                method.Invoke(null, new object[] { avatar.name, avatar, stats, false });
                // Do not turn missing/nullable stats into a false zero/pass.
                object physics = Member(stats, "physBone");
                object collision = Member(physics, "collisionCheckCount");
                object triangles = Member(stats, "polyCount"), slots = Member(stats, "materialCount");
                object particles = Member(stats, "particleTotalCount"), lights = Member(stats, "lightCount");
                object memory = Member(stats, "textureMegabytes");
                if (new[] { collision, triangles, slots, particles, lights, memory }.Any(x => x == null))
                    throw new InvalidOperationException("SDK не заполнил все показатели.");
                result = new Stats
                {
                    triangles = Convert.ToInt64(triangles), slots = Convert.ToInt64(slots),
                    particles = Convert.ToInt64(particles), collisions = Convert.ToInt64(collision),
                    lights = Convert.ToInt64(lights), textureMegabytes = Convert.ToDouble(memory)
                };
                reason = "";
                return true;
            }
            catch (Exception e)
            {
                reason = "Не удалось получить статистику SDK: " + (e.InnerException ?? e).Message;
                return false;
            }
        }
    }
}
