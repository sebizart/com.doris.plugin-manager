using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Doris.PluginManager.Editor
{
    public sealed class DorisPlugin
    {
        public string PackageName;
        public string DisplayName;
        public string Version;
        public string Description;
        public string Define;
        public bool AllowInRelease;
        public string ResolvedPath;
        public bool Copyable;
        public string Source;
        public string GitSpec;

        public bool IsGit => GitSpec != null;
        public string GitUrl => DorisManifest.Url(GitSpec);

        public bool Enabled => DorisPluginRegistry.IsDefined(Define);
        public string ReleaseDefine => Define + "_RELEASE";
        public bool ReleaseForced => !AllowInRelease && DorisPluginRegistry.IsDefined(ReleaseDefine);
        public bool InRelease => AllowInRelease || ReleaseForced;
    }

    public static class DorisPluginRegistry
    {
        [Serializable]
        public class Manifest
        {
            public string name;
            public string displayName;
            public string version;
            public string description;
            public DorisSection doris;
        }

        [Serializable]
        public class DorisSection
        {
            public string define;
            public bool allowInRelease;
        }

        const string ProjectSettingsPath = "ProjectSettings/ProjectSettings.asset";

        static readonly NamedBuildTarget[] KnownTargets =
        {
            NamedBuildTarget.Standalone,
            NamedBuildTarget.Server,
            NamedBuildTarget.Android,
            NamedBuildTarget.iOS,
            NamedBuildTarget.WebGL,
        };

        public static List<DorisPlugin> Discover()
        {
            var result = new List<DorisPlugin>();
            foreach (var package in PackageInfo.GetAllRegisteredPackages())
            {
                var path = Path.Combine(package.resolvedPath, "package.json");
                if (!File.Exists(path))
                    continue;
                Manifest m;
                try
                {
                    m = JsonUtility.FromJson<Manifest>(File.ReadAllText(path));
                }
                catch (ArgumentException)
                {
                    continue;
                }
                if (m?.doris == null || string.IsNullOrWhiteSpace(m.doris.define))
                    continue;
                var plugin = new DorisPlugin
                {
                    PackageName = m.name,
                    DisplayName = string.IsNullOrEmpty(m.displayName) ? m.name : m.displayName,
                    Version = m.version,
                    Description = m.description,
                    Define = m.doris.define.Trim(),
                    AllowInRelease = m.doris.allowInRelease,
                };
                FillSource(plugin, package);
                result.Add(plugin);
            }
            return result.OrderBy(p => p.DisplayName).ToList();
        }

        public static void FillSource(DorisPlugin plugin, PackageInfo package)
        {
            plugin.ResolvedPath = package.resolvedPath;
            plugin.Copyable = package.source == UnityEditor.PackageManager.PackageSource.Embedded || package.source == UnityEditor.PackageManager.PackageSource.Local;
            plugin.Source = package.source switch
            {
                UnityEditor.PackageManager.PackageSource.Embedded => "Embedded",
                UnityEditor.PackageManager.PackageSource.Local => "Local",
                UnityEditor.PackageManager.PackageSource.Git => "GitHub",
                _ => package.source.ToString(),
            };
            if (package.source == UnityEditor.PackageManager.PackageSource.Git)
            {
                int at = package.packageId.IndexOf('@');
                plugin.GitSpec = at < 0 ? package.packageId : package.packageId.Substring(at + 1);
            }
        }

        static NamedBuildTarget ActiveTarget =>
            NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget));

        static IEnumerable<NamedBuildTarget> Targets()
        {
            var seen = new HashSet<string>();
            foreach (var t in KnownTargets.Append(ActiveTarget))
                if (seen.Add(t.TargetName))
                    yield return t;
        }

        public static bool IsDefined(string define) =>
            PlayerSettings.GetScriptingDefineSymbols(ActiveTarget).Split(';').Any(d => d.Trim() == define);

        public static void SetEnabled(IEnumerable<(string define, bool enabled)> changes)
        {
            var list = changes.Where(c => !string.IsNullOrEmpty(c.define)).ToList();
            if (list.Count == 0)
                return;
            AssetDatabase.MakeEditable(ProjectSettingsPath);
            bool changed = false;
            foreach (var target in Targets())
            {
                string current;
                try
                {
                    current = PlayerSettings.GetScriptingDefineSymbols(target);
                }
                catch (ArgumentException)
                {
                    continue;
                }
                var symbols = current.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
                foreach (var (define, enabled) in list)
                {
                    bool has = symbols.Contains(define);
                    if (enabled && !has)
                        symbols.Add(define);
                    else if (!enabled && has)
                        symbols.RemoveAll(s => s == define);
                }
                var next = string.Join(";", symbols);
                if (next == current)
                    continue;
                PlayerSettings.SetScriptingDefineSymbols(target, next);
                changed = true;
            }
            if (changed)
            {
                foreach (var (define, enabled) in list)
                    Debug.Log($"[Doris Plugins] {define} {(enabled ? "activé" : "désactivé")} : recompilation en cours.");
                AssetDatabase.SaveAssets();
            }
        }
    }

    sealed class DorisPluginBuildCheck : IPreprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            bool development = (report.summary.options & BuildOptions.Development) != 0;
            foreach (var plugin in DorisPluginRegistry.Discover())
            {
                if (!plugin.Enabled)
                    continue;
                if (plugin.AllowInRelease)
                    Debug.Log($"[Doris Plugins] {plugin.DisplayName} inclus dans le build.");
                else if (plugin.ReleaseForced)
                    Debug.LogWarning($"[Doris Plugins] {plugin.DisplayName} (plugin de test) inclus dans ce build : option « Inclure dans les builds release » activée ({plugin.ReleaseDefine}).");
                else if (development)
                    Debug.LogWarning($"[Doris Plugins] {plugin.DisplayName} (plugin de test) inclus dans ce build Development.");
                else
                    Debug.Log($"[Doris Plugins] {plugin.DisplayName} (plugin de test) exclu de ce build release.");
            }
        }
    }
}
