using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Doris.PluginManager.Editor
{
    public enum DorisDeployAction
    {
        Add,
        Update,
        Downgrade,
        Same,
        Replace,
    }

    public sealed class DorisDeployTarget
    {
        public string Path;
        public string Name;
        public bool Valid;
        public string Error;
        public string UnityVersion;
        public bool Open;
        public Dictionary<string, List<string>> Defines = new Dictionary<string, List<string>>();

        public bool HasDefine(string define) =>
            Defines.TryGetValue("Standalone", out var list) && list.Contains(define);
    }

    public sealed class DorisDeployItem
    {
        public DorisPlugin Plugin;
        public bool Forced;
        public bool Selected;
        public string TargetVersion;
        public DorisDeployAction Action;
        public List<string> Requires = new List<string>();
        public List<string> MissingRequires = new List<string>();

        public string ActionText => Action switch
        {
            DorisDeployAction.Add => "absent → ajout",
            DorisDeployAction.Update => $"{TargetVersion} → mise à jour",
            DorisDeployAction.Downgrade => $"{TargetVersion} → rétrogradation",
            DorisDeployAction.Replace => $"{TargetVersion} → remplacement (contenu différent)",
            _ => $"{TargetVersion} → identique",
        };
    }

    public sealed class DorisDeployOptions
    {
        public bool Activate = true;
        public bool CopyRelease;
        public bool Perforce = true;
    }

    public sealed class DorisDeployReport
    {
        public readonly List<string> Lines = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public int Change;
    }

    public static class DorisPluginDeployer
    {
        public static readonly string[] PlatformKeys = { "Standalone", "Server", "Android", "iPhone", "WebGL" };

        public static string CurrentProject => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        public static DorisPlugin ManagerPlugin()
        {
            var info = PackageInfo.FindForAssembly(typeof(DorisPluginDeployer).Assembly);
            if (info == null)
                return null;
            var plugin = new DorisPlugin
            {
                PackageName = info.name,
                DisplayName = string.IsNullOrEmpty(info.displayName) ? info.name : info.displayName,
                Version = info.version,
                Description = info.description,
            };
            DorisPluginRegistry.FillSource(plugin, info);
            return plugin;
        }

        public static DorisDeployTarget Inspect(string path)
        {
            var t = new DorisDeployTarget();
            if (string.IsNullOrWhiteSpace(path))
            {
                t.Error = "Choisissez le dossier d'un projet Unity.";
                return t;
            }
            try
            {
                t.Path = Path.GetFullPath(path.Trim()).TrimEnd('\\', '/');
            }
            catch (Exception e)
            {
                t.Error = $"Chemin invalide : {e.Message}";
                return t;
            }
            t.Name = System.IO.Path.GetFileName(t.Path);
            if (string.Equals(t.Path, CurrentProject.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                t.Error = "C'est le projet ouvert : choisissez un autre projet.";
                return t;
            }
            if (!Directory.Exists(System.IO.Path.Combine(t.Path, "Assets"))
                || !File.Exists(SettingsPath(t.Path))
                || !File.Exists(System.IO.Path.Combine(t.Path, "Packages", "manifest.json")))
            {
                t.Error = "Ce dossier n'est pas un projet Unity (Assets, ProjectSettings et Packages/manifest.json attendus).";
                return t;
            }
            var versionFile = System.IO.Path.Combine(t.Path, "ProjectSettings", "ProjectVersion.txt");
            if (File.Exists(versionFile))
            {
                var m = Regex.Match(File.ReadAllText(versionFile), @"m_EditorVersion:\s*(\S+)");
                if (m.Success)
                    t.UnityVersion = m.Groups[1].Value;
            }
            t.Open = IsOpen(t.Path);
            t.Defines = ReadDefines(File.ReadAllText(SettingsPath(t.Path)));
            t.Valid = true;
            return t;
        }

        public static List<DorisDeployItem> Plan(DorisDeployTarget target, IEnumerable<DorisPlugin> plugins, ICollection<string> selected)
        {
            var result = new List<DorisDeployItem>();
            var manager = ManagerPlugin();
            if (manager != null)
                result.Add(Item(target, manager, true, true));
            foreach (var p in plugins)
                if (manager == null || p.PackageName != manager.PackageName)
                    result.Add(Item(target, p, false, selected.Contains(p.PackageName)));
            return result;
        }

        static DorisDeployItem Item(DorisDeployTarget target, DorisPlugin plugin, bool forced, bool selected)
        {
            var item = new DorisDeployItem { Plugin = plugin, Forced = forced, Selected = forced || selected };
            var dst = PackageDir(target.Path, plugin.PackageName);
            var manifest = System.IO.Path.Combine(dst, "package.json");
            if (plugin.IsGit)
            {
                var spec = DorisManifest.Get(File.ReadAllText(DorisManifest.PathFor(target.Path)), plugin.PackageName);
                bool embedded = File.Exists(manifest);
                item.TargetVersion = embedded ? ReadVersion(manifest) : DorisManifest.TagVersion(spec);
                if (item.TargetVersion == null)
                    item.Action = spec == null && !embedded ? DorisDeployAction.Add : DorisDeployAction.Replace;
                else
                {
                    int cmp = CompareVersions(plugin.Version, item.TargetVersion);
                    item.Action = cmp > 0 ? DorisDeployAction.Update
                        : cmp < 0 ? DorisDeployAction.Downgrade
                        : embedded || spec != plugin.GitSpec ? DorisDeployAction.Replace
                        : DorisDeployAction.Same;
                }
                item.TargetVersion ??= "?";
            }
            else if (!File.Exists(manifest))
                item.Action = DorisDeployAction.Add;
            else
            {
                try
                {
                    item.TargetVersion = JsonUtility.FromJson<DorisPluginRegistry.Manifest>(File.ReadAllText(manifest))?.version ?? "?";
                }
                catch (ArgumentException)
                {
                    item.TargetVersion = "?";
                }
                int cmp = CompareVersions(plugin.Version, item.TargetVersion);
                item.Action = cmp > 0 ? DorisDeployAction.Update
                    : cmp < 0 ? DorisDeployAction.Downgrade
                    : Diff(plugin.ResolvedPath, dst, out _, out _) ? DorisDeployAction.Replace
                    : DorisDeployAction.Same;
            }
            if (!string.IsNullOrEmpty(plugin.Define))
            {
                item.Requires = Requirements(plugin);
                item.MissingRequires = item.Requires.Where(r => !target.HasDefine(r)).ToList();
            }
            return item;
        }

        static string ReadVersion(string manifest)
        {
            try
            {
                return JsonUtility.FromJson<DorisPluginRegistry.Manifest>(File.ReadAllText(manifest))?.version ?? "?";
            }
            catch (ArgumentException)
            {
                return "?";
            }
        }

        static List<string> Requirements(DorisPlugin plugin)
        {
            var set = new SortedSet<string>();
            if (string.IsNullOrEmpty(plugin.ResolvedPath) || !Directory.Exists(plugin.ResolvedPath))
                return set.ToList();
            foreach (var asmdef in Directory.GetFiles(plugin.ResolvedPath, "*.asmdef", SearchOption.AllDirectories))
            {
                var m = Regex.Match(File.ReadAllText(asmdef), "\"defineConstraints\"\\s*:\\s*\\[([^\\]]*)\\]");
                if (!m.Success)
                    continue;
                foreach (Match constraint in Regex.Matches(m.Groups[1].Value, "\"([^\"]*)\""))
                {
                    var name = constraint.Groups[1].Value.Trim();
                    if (!Regex.IsMatch(name, @"^DORIS_[A-Z0-9_]+$") || name == plugin.Define || name == plugin.ReleaseDefine)
                        continue;
                    set.Add(name);
                }
            }
            return set.ToList();
        }

        public static DorisDeployReport Deploy(DorisDeployTarget target, List<DorisDeployItem> items, DorisDeployOptions options, Action<string, float> progress)
        {
            var report = new DorisDeployReport();
            DorisP4 p4 = null;
            if (options.Perforce)
            {
                progress?.Invoke("Connexion à Perforce…", 0f);
                p4 = DorisP4.Find(target.Path, out var error);
                if (p4 == null)
                    report.Warnings.Add($"Perforce : {error} Les fichiers sont copiés sans être ouverts dans Perforce.");
                else
                {
                    report.Change = p4.NewChange($"Doris plugins -> {target.Name}", out error);
                    if (report.Change == 0)
                    {
                        report.Warnings.Add($"Perforce : impossible de créer la changelist ({error}). Les fichiers sont copiés sans être ouverts dans Perforce.");
                        p4 = null;
                    }
                }
            }

            var copies = items.Where(i => i.Selected && i.Action != DorisDeployAction.Same).OrderByDescending(i => i.Forced).ToList();
            for (int n = 0; n < copies.Count; n++)
            {
                var item = copies[n];
                progress?.Invoke($"Copie de {item.Plugin.DisplayName}…", 0.1f + 0.7f * n / Math.Max(1, copies.Count));
                if (item.Plugin.IsGit)
                {
                    var lines = new List<string>();
                    DorisManifest.Apply(target.Path, item.Plugin.PackageName, item.Plugin.GitSpec, PackageDir(target.Path, item.Plugin.PackageName), p4, report.Change, lines);
                    report.Lines.Add($"{item.Plugin.DisplayName} {item.Plugin.Version} depuis GitHub : {string.Join(" ", lines)}");
                    continue;
                }
                if (!item.Plugin.Copyable || string.IsNullOrEmpty(item.Plugin.ResolvedPath))
                {
                    report.Warnings.Add($"{item.Plugin.DisplayName} n'est pas un package local de ce projet : non copié.");
                    continue;
                }
                var dst = PackageDir(target.Path, item.Plugin.PackageName);
                Diff(item.Plugin.ResolvedPath, dst, out var toWrite, out var toDelete);
                var existing = toWrite.Where(r => File.Exists(System.IO.Path.Combine(dst, r))).Select(r => System.IO.Path.Combine(dst, r)).ToList();
                var deletions = toDelete.Select(r => System.IO.Path.Combine(dst, r)).ToList();
                if (p4 != null)
                {
                    p4.RunList("edit", existing, report.Change);
                    p4.RunList("delete", deletions, report.Change);
                }
                foreach (var rel in toWrite)
                {
                    var to = System.IO.Path.Combine(dst, rel);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to));
                    MakeWritable(to);
                    File.Copy(System.IO.Path.Combine(item.Plugin.ResolvedPath, rel), to, true);
                    File.SetAttributes(to, File.GetAttributes(to) & ~FileAttributes.ReadOnly);
                }
                foreach (var path in deletions.Where(File.Exists))
                {
                    MakeWritable(path);
                    File.Delete(path);
                }
                RemoveEmptyDirectories(dst);
                if (p4 != null)
                    p4.RunList("add", toWrite.Select(r => System.IO.Path.Combine(dst, r)), report.Change);
                var verb = item.Action == DorisDeployAction.Add ? "ajouté" : item.Action == DorisDeployAction.Downgrade ? "rétrogradé" : "mis à jour";
                report.Lines.Add($"{item.Plugin.DisplayName} {item.Plugin.Version} {verb} : {toWrite.Count} fichier(s) écrit(s), {toDelete.Count} supprimé(s).");
            }

            var changes = new List<(string define, bool enabled)>();
            foreach (var item in items.Where(i => i.Selected && !string.IsNullOrEmpty(i.Plugin.Define)))
            {
                if (options.Activate)
                    changes.Add((item.Plugin.Define, true));
                if (options.CopyRelease && !item.Plugin.AllowInRelease)
                    changes.Add((item.Plugin.ReleaseDefine, item.Plugin.ReleaseForced));
            }
            if (changes.Count > 0)
            {
                progress?.Invoke("Activation des plugins…", 0.85f);
                if (IsOpen(target.Path))
                    report.Warnings.Add($"Le projet {target.Name} est ouvert dans Unity : activation non faite (Unity écraserait la modification). Fermez-le et relancez « Déployer », ou activez les plugins depuis son Plugin Manager.");
                else
                {
                    var settings = SettingsPath(target.Path);
                    var text = File.ReadAllText(settings);
                    var next = WriteDefines(text, changes, out var summary);
                    if (next != text)
                    {
                        if (p4 != null)
                            p4.RunList("edit", new[] { settings }, report.Change);
                        MakeWritable(settings);
                        File.WriteAllText(settings, next, new UTF8Encoding(false));
                        report.Lines.Add($"Symboles dans {target.Name} : {summary}.");
                    }
                    else
                        report.Lines.Add($"Symboles déjà à jour dans {target.Name}.");
                }
            }

            foreach (var item in items.Where(i => i.Selected))
                foreach (var missing in item.MissingRequires)
                    report.Warnings.Add($"{item.Plugin.DisplayName} a besoin de {missing}, absent de {target.Name} : la partie qui en dépend ne sera pas compilée.");

            if (p4 != null)
            {
                progress?.Invoke("Vérification Perforce…", 0.95f);
                int opened = p4.Opened(report.Change);
                if (opened == 0)
                {
                    p4.DeleteChange(report.Change);
                    report.Lines.Add("Perforce : aucun fichier modifié, changelist supprimée.");
                    report.Change = 0;
                }
                else
                    report.Lines.Add($"Perforce : {opened} fichier(s) ouvert(s) dans la changelist {report.Change} ({p4.Client}).");
            }
            if (report.Lines.Count == 0)
                report.Lines.Add("Rien à faire : la cible est déjà à jour.");
            return report;
        }

        public static string PackageDir(string project, string package) => System.IO.Path.Combine(project, "Packages", package);

        static string SettingsPath(string project) => System.IO.Path.Combine(project, "ProjectSettings", "ProjectSettings.asset");

        static bool IsOpen(string project)
        {
            var lockPath = System.IO.Path.Combine(project, "Temp", "UnityLockfile");
            if (!File.Exists(lockPath))
                return false;
            try
            {
                using (File.Open(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    return false;
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        public static int CompareVersions(string a, string b)
        {
            if (Version.TryParse(Clean(a), out var va) && Version.TryParse(Clean(b), out var vb))
                return va.CompareTo(vb);
            return string.CompareOrdinal(a ?? "", b ?? "");
        }

        static string Clean(string v) => Regex.Match(v ?? "", @"^\d+(\.\d+){1,3}").Value;

        public static bool Diff(string src, string dst, out List<string> toWrite, out List<string> toDelete)
        {
            toWrite = new List<string>();
            toDelete = new List<string>();
            if (string.IsNullOrEmpty(src) || !Directory.Exists(src))
                return false;
            var srcFiles = Files(src);
            var dstFiles = Directory.Exists(dst) ? Files(dst) : new List<string>();
            var dstSet = new HashSet<string>(dstFiles, StringComparer.OrdinalIgnoreCase);
            var srcSet = new HashSet<string>(srcFiles, StringComparer.OrdinalIgnoreCase);
            foreach (var rel in srcFiles)
                if (!dstSet.Contains(rel) || !SameContent(System.IO.Path.Combine(src, rel), System.IO.Path.Combine(dst, rel)))
                    toWrite.Add(rel);
            foreach (var rel in dstFiles)
                if (!srcSet.Contains(rel))
                    toDelete.Add(rel);
            return toWrite.Count > 0 || toDelete.Count > 0;
        }

        static List<string> Files(string root) =>
            Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Select(f => f.Substring(root.TrimEnd('\\', '/').Length + 1))
                .Where(r => !r.StartsWith(".git\\") && r != ".git")
                .ToList();

        static bool SameContent(string a, string b)
        {
            var fa = new FileInfo(a);
            var fb = new FileInfo(b);
            if (fa.Length != fb.Length)
                return false;
            return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }

        public static void MakeWritable(string path)
        {
            if (File.Exists(path))
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }

        static void RemoveEmptyDirectories(string root)
        {
            if (!Directory.Exists(root))
                return;
            foreach (var dir in Directory.GetDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
        }

        static readonly Regex HeaderRx = new Regex(@"^  scriptingDefineSymbols:\s*(\{\})?\s*$");
        static readonly Regex EntryRx = new Regex(@"^    ([^:]+):\s?(.*)$");

        public static Dictionary<string, List<string>> ReadDefines(string text)
        {
            var result = new Dictionary<string, List<string>>();
            var lines = text.Split('\n');
            int i = Array.FindIndex(lines, l => HeaderRx.IsMatch(l.TrimEnd('\r')));
            if (i < 0)
                return result;
            for (int j = i + 1; j < lines.Length; j++)
            {
                var m = EntryRx.Match(lines[j].TrimEnd('\r'));
                if (!m.Success)
                    break;
                result[m.Groups[1].Value] = Split(m.Groups[2].Value);
            }
            return result;
        }

        static List<string> Split(string value) =>
            value.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        public static string WriteDefines(string text, IList<(string define, bool enabled)> changes, out string summary)
        {
            var nl = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            int header = lines.FindIndex(l => HeaderRx.IsMatch(l));
            if (header < 0)
            {
                summary = "bloc scriptingDefineSymbols introuvable";
                return text;
            }
            lines[header] = "  scriptingDefineSymbols:";
            int end = header + 1;
            while (end < lines.Count && EntryRx.IsMatch(lines[end]))
                end++;
            var added = new SortedSet<string>();
            var removed = new SortedSet<string>();
            foreach (var key in PlatformKeys)
            {
                int index = -1;
                for (int j = header + 1; j < end; j++)
                    if (EntryRx.Match(lines[j]).Groups[1].Value == key)
                        index = j;
                var symbols = index >= 0 ? Split(EntryRx.Match(lines[index]).Groups[2].Value) : new List<string>();
                bool changed = false;
                foreach (var (define, enabled) in changes)
                {
                    if (enabled && !symbols.Contains(define))
                    {
                        symbols.Add(define);
                        added.Add(define);
                        changed = true;
                    }
                    else if (!enabled && symbols.Contains(define))
                    {
                        symbols.RemoveAll(s => s == define);
                        removed.Add(define);
                        changed = true;
                    }
                }
                if (!changed)
                    continue;
                var line = $"    {key}: {string.Join(";", symbols)}";
                if (index >= 0)
                    lines[index] = line;
                else
                {
                    lines.Insert(end, line);
                    end++;
                }
            }
            var parts = new List<string>();
            if (added.Count > 0)
                parts.Add("ajouté " + string.Join(", ", added));
            if (removed.Count > 0)
                parts.Add("retiré " + string.Join(", ", removed));
            summary = parts.Count > 0 ? string.Join(" ; ", parts) + " (" + string.Join(", ", PlatformKeys) + ")" : "inchangés";
            if (parts.Count == 0)
                return text;
            return string.Join(nl, lines);
        }
    }

    public sealed class DorisP4
    {
        public string Port;
        public string User;
        public string Client;
        public string Root;

        static string Exe
        {
            get
            {
                var program = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var installed = Path.Combine(program, "Perforce", "p4.exe");
                return File.Exists(installed) ? installed : "p4";
            }
        }

        public static DorisP4 Find(string targetPath, out string error)
        {
            var connections = Connections();
            if (connections.Count == 0)
            {
                error = "aucune connexion P4V trouvée sur ce poste.";
                return null;
            }
            var target = Normalize(targetPath);
            string last = null;
            string noWorkspace = null;
            foreach (var (port, user, preferred) in connections)
            {
                var (code, output) = Run(new[] { "-p", port, "-u", user, "-ztag", "clients", "-u", user }, null);
                if (code != 0)
                {
                    last = FirstLine(output);
                    continue;
                }
                var candidates = new List<(string client, string root)>();
                string client = null, root = null, host = null;
                foreach (var raw in output.Split('\n').Select(l => l.TrimEnd('\r')).Append("... client "))
                {
                    if (raw.StartsWith("... client "))
                    {
                        if (client != null && root != null
                            && (string.IsNullOrEmpty(host) || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                            && (target + "\\").StartsWith(Normalize(root) + "\\", StringComparison.OrdinalIgnoreCase))
                            candidates.Add((client, root));
                        client = raw.Substring(11).Trim();
                        root = host = null;
                    }
                    else if (raw.StartsWith("... Root "))
                        root = raw.Substring(9).Trim();
                    else if (raw.StartsWith("... Host "))
                        host = raw.Substring(9).Trim();
                }
                if (candidates.Count == 0)
                {
                    noWorkspace = $"aucun workspace de {user} sur ce poste ({Environment.MachineName}) ne contient {targetPath}.";
                    continue;
                }
                var pick = candidates.FirstOrDefault(c => c.client == preferred);
                if (pick.client == null)
                    pick = candidates.OrderByDescending(c => Normalize(c.root).Length).First();
                error = null;
                return new DorisP4 { Port = port, User = user, Client = pick.client, Root = pick.root };
            }
            error = noWorkspace ?? last ?? "connexion impossible.";
            return null;
        }

        static List<(string port, string user, string client)> Connections()
        {
            var result = new List<(string, string, string)>();
            var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".p4qt", "ApplicationSettings.xml");
            if (File.Exists(settings))
            {
                var xml = File.ReadAllText(settings);
                var values = new List<string>();
                var last = Regex.Match(xml, "varName=\"LastConnection\">([^<]+)<");
                if (last.Success)
                    values.Add(last.Groups[1].Value);
                var recent = Regex.Match(xml, "varName=\"RecentConnections\">(.*?)</StringList>", RegexOptions.Singleline);
                if (recent.Success)
                    values.AddRange(Regex.Matches(recent.Groups[1].Value, "<String>([^<]+)</String>").Cast<Match>().Select(m => m.Groups[1].Value));
                foreach (var v in values)
                {
                    var parts = v.Split(',').Select(p => p.Trim()).ToArray();
                    if (parts.Length >= 2 && !result.Any(r => r.Item1 == parts[0] && r.Item2 == parts[1]))
                        result.Add((parts[0], parts[1], parts.Length > 2 ? parts[2] : null));
                }
            }
            var envPort = Environment.GetEnvironmentVariable("P4PORT");
            var envUser = Environment.GetEnvironmentVariable("P4USER");
            if (!string.IsNullOrEmpty(envPort) && !string.IsNullOrEmpty(envUser) && !result.Any(r => r.Item1 == envPort && r.Item2 == envUser))
                result.Add((envPort, envUser, null));
            return result;
        }

        static string Normalize(string path) => Path.GetFullPath(path.Replace('/', '\\')).TrimEnd('\\');

        static string FirstLine(string text)
        {
            var lines = (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.EndsWith("client error:")).ToList();
            return lines.Count > 0 ? string.Join(" ", lines) : "erreur inconnue";
        }

        string[] Base(params string[] args) => new[] { "-p", Port, "-u", User, "-c", Client }.Concat(args).ToArray();

        public int NewChange(string description, out string error)
        {
            var spec = $"Change: new\nClient: {Client}\nUser: {User}\nStatus: new\nDescription:\n\t{description}\n";
            var (code, output) = Run(Base("change", "-i"), spec);
            var m = Regex.Match(output, @"Change (\d+) created");
            error = m.Success ? null : FirstLine(output);
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }

        public void RunList(string command, IEnumerable<string> files, int change)
        {
            var list = files.ToList();
            if (list.Count == 0)
                return;
            var argFile = Path.GetTempFileName();
            try
            {
                File.WriteAllLines(argFile, list, new UTF8Encoding(false));
                var (_, output) = Run(Base("-x", argFile, command, "-c", change.ToString()), null);
                foreach (var line in output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
                    if (line.Contains("also opened by") || line.Contains("currently opened") || line.Contains("exclusive"))
                        UnityEngine.Debug.LogWarning($"[Doris Plugins] p4 {command} : {line}");
            }
            finally
            {
                File.Delete(argFile);
            }
        }

        public int Opened(int change)
        {
            var (code, output) = Run(Base("opened", "-c", change.ToString()), null);
            return code == 0 ? output.Split('\n').Count(l => l.StartsWith("//")) : 0;
        }

        public void RevertKeep(IEnumerable<string> files)
        {
            var list = files.ToList();
            if (list.Count == 0)
                return;
            var argFile = Path.GetTempFileName();
            try
            {
                File.WriteAllLines(argFile, list, new UTF8Encoding(false));
                Run(Base("-x", argFile, "revert", "-k"), null);
            }
            finally
            {
                File.Delete(argFile);
            }
        }

        public void DeleteChange(int change) => Run(Base("change", "-d", change.ToString()), null);

        static string Quote(string a) =>
            a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\"";

        static (int code, string output) Run(string[] args, string input)
        {
            var psi = new ProcessStartInfo(Exe, string.Join(" ", args.Select(Quote)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = input != null,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            try
            {
                using var process = Process.Start(psi);
                if (input != null)
                {
                    process.StandardInput.Write(input);
                    process.StandardInput.Close();
                }
                var errTask = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(60000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    return (-1, "p4 ne répond pas (60 s).");
                }
                return (process.ExitCode, output + errTask.Result);
            }
            catch (Exception e)
            {
                return (-1, $"p4 introuvable ou impossible à lancer : {e.Message}");
            }
        }
    }
}
