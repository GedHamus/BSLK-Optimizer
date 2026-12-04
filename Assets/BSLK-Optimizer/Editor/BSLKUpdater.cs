using System;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.Networking;

namespace BSLK.Optimizer
{
    // Updates install silently: once per editor session in the background, or from the window button.
    [InitializeOnLoad]
    public static class BSLKUpdater
    {
        public const string Repo = "GedHamus/BSLK-Optimizer";
        private const string SessionKey = "BSLK-Optimizer.AutoUpdateChecked";

        static BSLKUpdater()
        {
            // Never in batch mode: regression projects and CI must not rewrite their sources.
            if (Application.isBatchMode || SessionState.GetBool(SessionKey, false)) return;
            SessionState.SetBool(SessionKey, true);
            EditorApplication.delayCall += () =>
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling) return;
                CheckForUpdates(Repo, status => { });
            };
        }

        [Serializable]
        private class GitHubRelease
        {
            public string tag_name;
        }

        private static readonly string[] UpdateFiles =
        {
            "Assets/BSLK-Optimizer/Editor/BSLKOptimizer.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKOptimizerWindow.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKClubOptimizer.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKClubTextures.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKClubSdk.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKClubAnimation.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKClubGeometry.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKClubOcclusion.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKClubAutomation.cs",
            "Assets/BSLK-Optimizer/Editor/BSLKUpdater.cs"
        };

        private const string ContentMarker = "namespace BSLK.Optimizer";

        public static void CheckForUpdates(string repo, Action<string> onStatus, Action onComplete = null)
        {
            if (string.IsNullOrEmpty(repo) || repo.IndexOf('/') <= 0)
            {
                onStatus("Укажите репозиторий в формате owner/repo.");
                onComplete?.Invoke();
                return;
            }

            onStatus("Проверка обновлений...");

            string url = "https://api.github.com/repos/" + repo + "/releases/latest";
            UnityWebRequest request = UnityWebRequest.Get(url);
            request.timeout = 15;
            request.SetRequestHeader("User-Agent", "BSLK-Optimizer");
            request.SendWebRequest().completed += operation =>
            {
                bool downloading = false;
                try
                {
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        onStatus("Ошибка проверки: " + request.error);
                        return;
                    }

                    GitHubRelease release = JsonUtility.FromJson<GitHubRelease>(request.downloadHandler.text);
                    // The tag becomes part of download URLs and of the Version constant: only plain versions.
                    if (release == null || string.IsNullOrEmpty(release.tag_name) ||
                        !System.Text.RegularExpressions.Regex.IsMatch(release.tag_name, @"^[vV]?\d+\.\d+\.\d+$"))
                    {
                        onStatus("Ошибка: не удалось прочитать данные релиза.");
                        return;
                    }

                    int comparison = CompareVersions(release.tag_name, BSLKOptimizer.Version);
                    if (comparison <= 0)
                    {
                        onStatus("Установлена актуальная версия " + BSLKOptimizer.Version);
                        return;
                    }

                    downloading = true;
                    DownloadAndUpdate(repo, release.tag_name, onStatus, onComplete);
                }
                finally
                {
                    request.Dispose();
                    if (!downloading) onComplete?.Invoke();
                }
            };
        }

        private static void DownloadAndUpdate(string repo, string tag, Action<string> onStatus, Action onComplete)
        {
            onStatus("Скачивание " + tag + "...");

            int slash = repo.IndexOf('/');
            string owner = repo.Substring(0, slash);
            string repository = repo.Substring(slash + 1);

            string folder;
            try { folder = InstallFolder(); }
            catch (Exception e) { onStatus("Обновление не установлено: " + e.Message); onComplete?.Invoke(); return; }

            // The release's own updater lists its file set, so a release may add, rename or drop editor files.
            string updater = RepoFolder + "BSLKUpdater.cs";
            Download(owner, repository, tag, updater, text =>
            {
                string[] files = System.Text.RegularExpressions.Regex.Matches(text, "\"(" + System.Text.RegularExpressions.Regex.Escape(RepoFolder) + "[A-Za-z0-9_]+\\.cs)\"")
                    .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value).Append(updater).Distinct().ToArray();
                DownloadFiles(owner, repository, tag, files, 0, new string[files.Length], folder, onStatus, onComplete);
            }, () => { onStatus("Ошибка при скачивании: " + updater); onComplete?.Invoke(); });
        }

        // Path in the repository; files are installed wherever this updater itself lives in the project.
        private const string RepoFolder = "Assets/BSLK-Optimizer/Editor/";

        // The folder the plugin was installed into, found from this script. Writing to a fixed path would
        // put a second copy of every class next to a moved install and break compilation for good.
        private static string InstallFolder()
        {
            string[] paths = AssetDatabase.FindAssets("BSLKUpdater t:MonoScript").Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => System.IO.Path.GetFileName(p) == "BSLKUpdater.cs").ToArray();
            if (paths.Length != 1 || !paths[0].StartsWith("Assets/", StringComparison.Ordinal))
                throw new InvalidOperationException("в проекте найдено " + paths.Length + " копий BSLKUpdater.cs; оставьте одну папку плагина.");
            string folder = System.IO.Path.GetDirectoryName(paths[0]).Replace('\\', '/') + "/";
            foreach (string name in UpdateFiles.Select(System.IO.Path.GetFileName))
                foreach (string other in AssetDatabase.FindAssets(System.IO.Path.GetFileNameWithoutExtension(name) + " t:MonoScript").Select(AssetDatabase.GUIDToAssetPath))
                    if (System.IO.Path.GetFileName(other) == name && other != folder + name)
                        throw new InvalidOperationException("файл " + other + " лежит отдельно от " + folder + "; соберите файлы плагина в одну папку.");
            return folder;
        }

        private static void Download(string owner, string repository, string tag, string relative, Action<string> onText, Action onError)
        {
            string url = "https://raw.githubusercontent.com/" + owner + "/" + repository + "/" + tag + "/" + relative;
            UnityWebRequest request = UnityWebRequest.Get(url);
            request.timeout = 20;
            request.SetRequestHeader("User-Agent", "BSLK-Optimizer");
            request.SendWebRequest().completed += operation =>
            {
                string text = request.result == UnityWebRequest.Result.Success ? request.downloadHandler.text : null;
                request.Dispose();
                if (text == null || !text.Contains(ContentMarker)) onError();
                else onText(text);
            };
        }

        private static void DownloadFiles(string owner, string repository, string tag, string[] files, int index, string[] contents, string folder, Action<string> onStatus, Action onComplete)
        {
            if (index >= files.Length)
            {
                try { WriteFiles(files, contents, folder, tag, onStatus); }
                catch (Exception e) { onStatus("Обновление не установлено: " + e.Message); }
                finally { onComplete?.Invoke(); }
                return;
            }
            Download(owner, repository, tag, files[index], text =>
            {
                contents[index] = text;
                DownloadFiles(owner, repository, tag, files, index + 1, contents, folder, onStatus, onComplete);
            }, () => { onStatus("Ошибка при скачивании: " + files[index]); onComplete?.Invoke(); });
        }

        // Previous contents of every file the last update touched (null: the file did not exist), kept in
        // memory until the new code compiles. A failed compilation keeps this domain loaded, so the
        // handler below can still put the working version back.
        private static System.Collections.Generic.Dictionary<string, string> pendingRestore;

        private static void WriteFiles(string[] files, string[] contents, string folder, string tag, Action<string> onStatus)
        {
            string version = tag.TrimStart('v', 'V');
            string[] targets = files.Select(f => folder + System.IO.Path.GetFileName(f)).ToArray();
            for (int i = 0; i < files.Length; i++)
                if (string.IsNullOrEmpty(contents[i]) || !contents[i].Contains(ContentMarker))
                    throw new InvalidOperationException("Неполный комплект файлов обновления.");
            // Files of this install that the release no longer has: left behind, they would duplicate moved classes.
            string[] dropped = UpdateFiles.Select(f => folder + System.IO.Path.GetFileName(f)).Except(targets)
                .Where(f => System.IO.File.Exists(f) && System.IO.File.ReadAllText(f).Contains(ContentMarker)).ToArray();

            var previous = new System.Collections.Generic.Dictionary<string, string>();
            foreach (string file in targets.Concat(dropped))
                previous[file] = System.IO.File.Exists(file) ? System.IO.File.ReadAllText(file) : null;
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                for (int i = 0; i < targets.Length; i++) System.IO.File.WriteAllText(targets[i], PatchVersionInContent(contents[i], version));
                foreach (string file in dropped) AssetDatabase.DeleteAsset(file);
            }
            catch
            {
                Restore(previous);
                throw;
            }
            finally { AssetDatabase.AllowAutoRefresh(); }

            // Backups of older versions were written next to the sources; they are no longer needed.
            foreach (string backup in System.IO.Directory.GetFiles(folder, "*.cs.bak"))
            {
                System.IO.File.Delete(backup);
                if (System.IO.File.Exists(backup + ".meta")) System.IO.File.Delete(backup + ".meta");
            }

            pendingRestore = previous;
            CompilationPipeline.assemblyCompilationFinished -= RollBackOnErrors;
            CompilationPipeline.assemblyCompilationFinished += RollBackOnErrors;
            Debug.Log("[BSLK-Optimizer] Установлена версия " + version + ".");
            onStatus("Установлена версия " + version + ".");
            AssetDatabase.Refresh();
        }

        // Runs only while the new code fails to compile (a successful compilation reloads the domain):
        // errors in the plugin's own files put the previous version back.
        private static void RollBackOnErrors(string assembly, CompilerMessage[] messages)
        {
            if (pendingRestore == null) return;
            var files = new System.Collections.Generic.HashSet<string>(pendingRestore.Keys);
            if (!messages.Any(m => m.type == CompilerMessageType.Error && files.Contains((m.file ?? "").Replace('\\', '/')))) return;
            System.Collections.Generic.Dictionary<string, string> previous = pendingRestore;
            pendingRestore = null;
            CompilationPipeline.assemblyCompilationFinished -= RollBackOnErrors;
            EditorApplication.delayCall += () =>
            {
                Restore(previous);
                Debug.LogWarning("[BSLK-Optimizer] Новая версия не скомпилировалась в этом проекте; возвращена предыдущая версия.");
                AssetDatabase.Refresh();
            };
        }

        private static void Restore(System.Collections.Generic.Dictionary<string, string> previous)
        {
            foreach (var entry in previous)
            {
                if (entry.Value != null) System.IO.File.WriteAllText(entry.Key, entry.Value);
                else if (System.IO.File.Exists(entry.Key)) System.IO.File.Delete(entry.Key);
            }
        }

        private static string PatchVersionInContent(string content, string version)
        {
            const string marker = "public const string Version = \"";
            int start = content.IndexOf(marker);
            if (start < 0)
                return content;

            int valueStart = start + marker.Length;
            int valueEnd = content.IndexOf('"', valueStart);
            if (valueEnd < 0)
                return content;

            return content.Substring(0, valueStart) + version + content.Substring(valueEnd);
        }

        public static int CompareVersions(string a, string b)
        {
            int[] av = ParseVersion(a);
            int[] bv = ParseVersion(b);
            for (int i = 0; i < 3; i++)
            {
                if (av[i] != bv[i])
                    return av[i].CompareTo(bv[i]);
            }
            return 0;
        }

        private static int[] ParseVersion(string version)
        {
            string clean = version.TrimStart('v', 'V');
            string[] parts = clean.Split('.');
            int[] result = { 0, 0, 0 };
            for (int i = 0; i < parts.Length && i < 3; i++)
            {
                int value;
                if (int.TryParse(parts[i], out value))
                    result[i] = value;
            }
            return result;
        }
    }
}
