using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Doris.PluginManager.Editor
{
    public sealed class DorisRemote
    {
        public string Url;
        public bool Loading;
        public List<string> Versions;
        public string Error;

        public string Latest => Versions != null && Versions.Count > 0 ? Versions[0] : null;
    }

    public sealed class DorisPublishPreview
    {
        public string Package;
        public string Version;
        public string Url;
        public string LastVersion;
        public int Changed;
        public bool Changelog;
        public string Error;

        public bool CanPublish => Error == null && Changed > 0;
    }

    public static class DorisManifest
    {
        public static string PathFor(string project) => System.IO.Path.Combine(project, "Packages", "manifest.json");

        public static string LockFor(string project) => System.IO.Path.Combine(project, "Packages", "packages-lock.json");

        static Regex Entry(string package) => new Regex("(\"" + Regex.Escape(package) + "\"\\s*:\\s*\")([^\"]*)(\")");

        public static string Get(string text, string package)
        {
            var m = Entry(package).Match(text ?? "");
            return m.Success ? m.Groups[2].Value : null;
        }

        public static string Set(string text, string package, string value)
        {
            var rx = Entry(package);
            if (rx.IsMatch(text))
                return rx.Replace(text, m => m.Groups[1].Value + value + m.Groups[3].Value, 1);
            var dep = Regex.Match(text, "\"dependencies\"\\s*:\\s*\\{");
            if (!dep.Success)
                throw new InvalidOperationException("section « dependencies » introuvable dans manifest.json.");
            var nl = text.Contains("\r\n") ? "\r\n" : "\n";
            var after = text.Substring(dep.Index + dep.Length);
            var empty = Regex.IsMatch(after, "^\\s*\\}");
            var indent = Regex.Match(after, "^\\r?\\n([ \\t]*)\"");
            var pad = indent.Success ? indent.Groups[1].Value : "    ";
            var line = nl + pad + "\"" + package + "\": \"" + value + "\"" + (empty ? nl + "  " : ",");
            return text.Insert(dep.Index + dep.Length, line);
        }

        public static bool IsGit(string spec) =>
            !string.IsNullOrEmpty(spec) && (spec.StartsWith("git") || spec.Contains(".git") || spec.StartsWith("https://github.com/"));

        public static string Url(string spec)
        {
            if (!IsGit(spec))
                return null;
            int hash = spec.IndexOf('#');
            return hash < 0 ? spec : spec.Substring(0, hash);
        }

        public static string TagVersion(string spec)
        {
            if (!IsGit(spec))
                return null;
            int hash = spec.IndexOf('#');
            if (hash < 0)
                return null;
            var m = Regex.Match(spec.Substring(hash + 1), @"^v?(\d+\.\d+\.\d+\S*)$");
            return m.Success ? m.Groups[1].Value : null;
        }

        public static string Spec(string url, string version) => $"{url}#v{version}";

        public static void Apply(string project, string package, string spec, string embeddedDir, DorisP4 p4, int change, List<string> lines)
        {
            var manifest = PathFor(project);
            var lockFile = LockFor(project);
            if (p4 != null)
                p4.RunList("edit", new[] { manifest, lockFile }.Where(File.Exists), change);
            var text = File.ReadAllText(manifest);
            var next = Set(text, package, spec);
            if (next != text)
            {
                DorisPluginDeployer.MakeWritable(manifest);
                File.WriteAllText(manifest, next, new UTF8Encoding(false));
            }
            lines.Add($"{package} : {spec}");
            if (string.IsNullOrEmpty(embeddedDir) || !Directory.Exists(embeddedDir))
                return;
            var files = Directory.GetFiles(embeddedDir, "*", SearchOption.AllDirectories).ToList();
            if (p4 != null)
            {
                p4.RevertKeep(files);
                p4.RunList("delete", files, change);
            }
            foreach (var f in files.Where(File.Exists))
            {
                DorisPluginDeployer.MakeWritable(f);
                File.Delete(f);
            }
            if (Directory.Exists(embeddedDir))
                Directory.Delete(embeddedDir, true);
            lines.Add($"Copie locale retirée : {embeddedDir} ({files.Count} fichier(s)).");
        }

        public static List<string> Switch(string project, string package, string spec, string embeddedDir, string description)
        {
            var lines = new List<string>();
            var p4 = DorisP4.Find(project, out var error);
            int change = 0;
            if (p4 != null)
            {
                change = p4.NewChange(description, out error);
                if (change == 0)
                    p4 = null;
            }
            if (p4 == null)
                lines.Add($"Perforce : {error} Fichiers modifiés sans être ouverts dans Perforce.");
            Apply(project, package, spec, embeddedDir, p4, change, lines);
            if (p4 != null)
            {
                int opened = p4.Opened(change);
                if (opened == 0)
                    p4.DeleteChange(change);
                else
                    lines.Add($"Perforce : {opened} fichier(s) dans la changelist {change} ({p4.Client}).");
            }
            return lines;
        }
    }

    public static class DorisGit
    {
        public static string CacheRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Doris", "PluginManager", "repos");

        public static string Tag(string version) => "v" + version;

        public static string RepositoryUrl(string resolvedPath)
        {
            var path = Path.Combine(resolvedPath ?? "", "package.json");
            if (!File.Exists(path))
                return null;
            var m = Regex.Match(File.ReadAllText(path), "\"repository\"\\s*:\\s*(?:\\{[^}]*?\"url\"\\s*:\\s*\"([^\"]+)\"|\"([^\"]+)\")", RegexOptions.Singleline);
            if (!m.Success)
                return null;
            var url = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return url.StartsWith("git+") ? url.Substring(4) : url;
        }

        public static string GitHubOwner(string url)
        {
            var m = Regex.Match(url ?? "", @"github\.com[/:]([^/]+)/");
            return m.Success ? m.Groups[1].Value : null;
        }

        public static string GitHubUrl(string org, string package) =>
            string.IsNullOrWhiteSpace(org) ? null : $"https://github.com/{org.Trim().Trim('/')}/{package}.git";

        public static List<string> RemoteVersions(string url, out string error)
        {
            var (code, output) = Run(null, "ls-remote", "--tags", "--refs", url);
            if (code != 0)
            {
                error = FirstLine(output);
                return null;
            }
            error = null;
            return Versions(output.Split('\n').Select(l => Regex.Match(l.Trim(), @"refs/tags/v(\d+\.\d+\.\d+\S*)$")).Where(m => m.Success).Select(m => m.Groups[1].Value));
        }

        static List<string> Versions(IEnumerable<string> raw) =>
            raw.Distinct().OrderByDescending(v => v, Comparer<string>.Create(DorisPluginDeployer.CompareVersions)).ToList();

        public static string Prepare(string url, string package, string version, out string branch, out string error)
        {
            branch = "main";
            var dir = Path.Combine(CacheRoot, package);
            if (!Directory.Exists(Path.Combine(dir, ".git")))
            {
                if (Directory.Exists(dir))
                    DeleteDirectory(dir);
                Directory.CreateDirectory(CacheRoot);
                var (c, o) = Run(CacheRoot, "-c", "core.autocrlf=false", "clone", "--no-checkout", url, package);
                if (c != 0)
                {
                    error = FirstLine(o);
                    return null;
                }
                Run(dir, "config", "core.autocrlf", "false");
            }
            else
            {
                Run(dir, "remote", "set-url", "origin", url);
                var (c, o) = Run(dir, "fetch", "--prune", "--prune-tags", "--tags", "--force", "origin");
                if (c != 0)
                {
                    error = FirstLine(o);
                    return null;
                }
            }
            var (hc, head) = Run(dir, "ls-remote", "--symref", "origin", "HEAD");
            var hm = Regex.Match(hc == 0 ? head : "", @"ref:\s*refs/heads/(\S+)\s+HEAD");
            if (hm.Success)
                branch = hm.Groups[1].Value;
            string target = version != null ? "refs/tags/" + Tag(version) : "refs/remotes/origin/" + branch;
            var (vc, _) = Run(dir, "rev-parse", "--verify", "--quiet", target);
            if (vc == 0)
            {
                var (cc, co) = version != null
                    ? Run(dir, "checkout", "--force", "--detach", target)
                    : Run(dir, "checkout", "--force", "-B", branch, target);
                if (cc != 0)
                {
                    error = FirstLine(co);
                    return null;
                }
                Run(dir, "clean", "-fdx");
            }
            else if (version != null)
            {
                error = $"la version {Tag(version)} n'existe pas sur le dépôt.";
                return null;
            }
            else
            {
                Run(dir, "checkout", "--force", "--orphan", branch);
                Run(dir, "rm", "-rf", "--cached", "--quiet", ".");
                ClearWorkTree(dir);
            }
            error = null;
            return dir;
        }

        public static List<string> LocalVersions(string dir)
        {
            var (code, output) = Run(dir, "tag", "--list", "v*");
            return code != 0 ? new List<string>() : Versions(output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 1).Select(l => l.Substring(1)).Where(v => Regex.IsMatch(v, @"^\d+\.\d+\.\d+")));
        }

        public static DorisPublishPreview Preview(DorisPlugin plugin, string url)
        {
            var p = new DorisPublishPreview { Package = plugin.PackageName, Version = plugin.Version, Url = url };
            var dir = Prepare(url, plugin.PackageName, null, out _, out var error);
            if (dir == null)
            {
                p.Error = $"Dépôt inaccessible : {error}";
                return p;
            }
            var versions = LocalVersions(dir);
            p.LastVersion = versions.FirstOrDefault();
            DorisPluginDeployer.Diff(plugin.ResolvedPath, dir, out var write, out var delete);
            p.Changed = write.Count + delete.Count;
            var changelog = Path.Combine(plugin.ResolvedPath, "CHANGELOG.md");
            p.Changelog = File.Exists(changelog) && File.ReadAllText(changelog).Contains(plugin.Version);
            if (versions.Contains(plugin.Version))
                p.Error = $"La version {plugin.Version} est déjà publiée : augmentez la version du package.json avant de publier.";
            else if (p.LastVersion != null && DorisPluginDeployer.CompareVersions(plugin.Version, p.LastVersion) <= 0)
                p.Error = $"La version {plugin.Version} du package.json doit être supérieure à la dernière publiée ({p.LastVersion}).";
            else if (p.Changed == 0)
                p.Error = "Aucune différence avec le dépôt.";
            return p;
        }

        public static string Publish(DorisPlugin plugin, string url, out string error)
        {
            var dir = Prepare(url, plugin.PackageName, null, out var branch, out error);
            if (dir == null)
                return null;
            var tag = Tag(plugin.Version);
            if (LocalVersions(dir).Contains(plugin.Version))
            {
                error = $"{tag} existe déjà sur le dépôt.";
                return null;
            }
            var (ec, email) = Run(dir, "config", "user.email");
            var (nc, name) = Run(dir, "config", "user.name");
            if (ec != 0 || nc != 0 || email.Trim().Length == 0 || name.Trim().Length == 0)
            {
                error = "identité git absente : exécutez git config --global user.name \"Prénom Nom\" et git config --global user.email \"adresse\".";
                return null;
            }
            Mirror(plugin.ResolvedPath, dir);
            Run(dir, "add", "--all");
            var message = $"{plugin.DisplayName} {plugin.Version}";
            var (cc, co) = Run(dir, "-c", "core.autocrlf=false", "commit", "--quiet", "-m", message);
            if (cc != 0)
            {
                error = FirstLine(co);
                return null;
            }
            var (tc, to) = Run(dir, "tag", "-a", tag, "-m", message);
            if (tc != 0)
            {
                error = FirstLine(to);
                return null;
            }
            var (pc, po) = Run(dir, "push", "--porcelain", "origin", $"HEAD:refs/heads/{branch}", $"refs/tags/{tag}");
            if (pc != 0)
            {
                Run(dir, "tag", "-d", tag);
                error = FirstLine(po);
                return null;
            }
            error = null;
            return tag;
        }

        public static bool SameAsVersion(DorisPlugin plugin, string url, string version, out string error)
        {
            var dir = Prepare(url, plugin.PackageName, version, out _, out error);
            if (dir == null)
                return false;
            bool differs = DorisPluginDeployer.Diff(plugin.ResolvedPath, dir, out var write, out var delete);
            if (differs)
                error = $"la copie locale diffère de {Tag(version)} ({write.Count + delete.Count} fichier(s)) : publiez d'abord une nouvelle version.";
            return !differs;
        }

        static void Mirror(string src, string dst)
        {
            DorisPluginDeployer.Diff(src, dst, out var write, out var delete);
            foreach (var rel in write)
            {
                var to = Path.Combine(dst, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                DorisPluginDeployer.MakeWritable(to);
                File.Copy(Path.Combine(src, rel), to, true);
                File.SetAttributes(to, File.GetAttributes(to) & ~FileAttributes.ReadOnly);
            }
            foreach (var rel in delete)
            {
                var path = Path.Combine(dst, rel);
                DorisPluginDeployer.MakeWritable(path);
                File.Delete(path);
            }
        }

        static void ClearWorkTree(string dir)
        {
            foreach (var f in Directory.GetFiles(dir))
            {
                DorisPluginDeployer.MakeWritable(f);
                File.Delete(f);
            }
            foreach (var d in Directory.GetDirectories(dir).Where(d => Path.GetFileName(d) != ".git"))
                DeleteDirectory(d);
        }

        static void DeleteDirectory(string dir)
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }

        static string FirstLine(string text)
        {
            var lines = (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("hint:")).ToList();
            return lines.Count > 0 ? string.Join(" ", lines.Take(3)) : "erreur inconnue";
        }

        static string Quote(string a) =>
            a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\"";

        public static (int code, string output) Run(string workDir, params string[] args)
        {
            var psi = new ProcessStartInfo("git", string.Join(" ", args.Select(Quote)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (!string.IsNullOrEmpty(workDir))
                psi.WorkingDirectory = workDir;
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            try
            {
                using var process = Process.Start(psi);
                var errTask = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(600000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    return (-1, "git ne répond pas (10 min).");
                }
                return (process.ExitCode, output + errTask.Result);
            }
            catch (Exception e)
            {
                return (-1, $"git introuvable ou impossible à lancer ({e.Message}) : installez Git for Windows.");
            }
        }
    }
}
