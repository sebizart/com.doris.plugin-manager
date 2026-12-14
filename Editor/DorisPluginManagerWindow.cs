using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

namespace Doris.PluginManager.Editor
{
    public class DorisPluginManagerWindow : EditorWindow
    {
        List<DorisPlugin> _plugins = new List<DorisPlugin>();
        Vector2 _scroll;
        GUIStyle _title;
        GUIStyle _small;
        bool _deployOpen;
        string _deployPath;
        DorisDeployTarget _target;
        List<DorisDeployItem> _deployItems;
        DorisDeployReport _deployReport;
        readonly DorisDeployOptions _deployOptions = new DorisDeployOptions();
        HashSet<string> _deploySelection;
        bool _gitOpen = true;
        string _org;
        readonly Dictionary<string, DorisRemote> _remotes = new Dictionary<string, DorisRemote>();
        readonly ConcurrentQueue<Action> _main = new ConcurrentQueue<Action>();
        string _gitBusy;
        string _gitMessage;
        MessageType _gitMessageType;
        string _publishPackage;
        DorisPublishPreview _preview;

        const string PrefsOrg = "Doris.PluginManager.GitHub.Org";
        const string SessionChecked = "Doris.PluginManager.GitHub.Checked";

        const string PrefsPath = "Doris.PluginManager.Deploy.Path";
        const string PrefsSelection = "Doris.PluginManager.Deploy.Selection";
        const string PrefsOptions = "Doris.PluginManager.Deploy.Options";

        [MenuItem("Doris/Plugin Manager")]
        static void Open()
        {
            var w = GetWindow<DorisPluginManagerWindow>("Plugins Doris");
            w.minSize = new Vector2(380f, 220f);
        }

        void OnEnable()
        {
            _deployPath = EditorPrefs.GetString(PrefsPath, "");
            _deploySelection = new HashSet<string>(EditorPrefs.GetString(PrefsSelection, "").Split(';').Where(x => x.Length > 0));
            var o = EditorPrefs.GetString(PrefsOptions, "101");
            _deployOptions.Activate = o.Length > 0 && o[0] == '1';
            _deployOptions.CopyRelease = o.Length > 1 && o[1] == '1';
            _deployOptions.Perforce = o.Length > 2 && o[2] == '1';
            _org = EditorPrefs.GetString(PrefsOrg, "");
            if (string.IsNullOrWhiteSpace(_org))
                _org = DorisGit.GitHubOwner(DorisPluginDeployer.ManagerPlugin()?.GitUrl) ?? "";
            Refresh();
            if (!SessionState.GetBool(SessionChecked, false))
            {
                SessionState.SetBool(SessionChecked, true);
                CheckUpdates();
            }
        }

        void OnInspectorUpdate()
        {
            bool any = false;
            while (_main.TryDequeue(out var action))
            {
                action();
                any = true;
            }
            if (any || _gitBusy != null || _remotes.Values.Any(r => r.Loading))
                Repaint();
        }

        void OnFocus() => Refresh();

        void Refresh()
        {
            _plugins = DorisPluginRegistry.Discover();
            Repaint();
        }

        void OnGUI()
        {
            _title ??= new GUIStyle(EditorStyles.boldLabel) { fontSize = 13 };
            _small ??= new GUIStyle(EditorStyles.miniLabel) { wordWrap = true };

            EditorGUILayout.HelpBox(
                "Un plugin désactivé n'est plus compilé : son code disparaît du projet et des builds.\n" +
                "Les plugins de test sont inclus dans l'éditeur et les builds Development ; cochez « Inclure dans les builds release » pour les inclure aussi dans un build release.",
                MessageType.Info);

            bool busy = EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode;
            if (EditorApplication.isCompiling)
                EditorGUILayout.HelpBox("Compilation en cours…", MessageType.None);
            else if (EditorApplication.isPlayingOrWillChangePlaymode)
                EditorGUILayout.HelpBox("Quittez le mode Play pour changer l'état des plugins.", MessageType.Warning);

            using (new EditorGUI.DisabledScope(busy))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Tout désactiver", GUILayout.Height(24f)))
                        DorisPluginRegistry.SetEnabled(_plugins.Select(p => (p.Define, false)));
                    if (GUILayout.Button("Tout activer", GUILayout.Height(24f)))
                        DorisPluginRegistry.SetEnabled(_plugins.Select(p => (p.Define, true)));
                    if (GUILayout.Button("Rafraîchir", GUILayout.Width(90f), GUILayout.Height(24f)))
                        Refresh();
                }

                EditorGUILayout.Space(6f);
                if (_plugins.Count == 0)
                {
                    EditorGUILayout.LabelField("Aucun plugin Doris trouvé dans les packages du projet.", _small);
                    return;
                }

                _scroll = EditorGUILayout.BeginScrollView(_scroll);
                DrawPlugins();
                EditorGUILayout.Space(8f);
                DrawGitHub();
                EditorGUILayout.Space(8f);
                DrawDeploy();
                EditorGUILayout.EndScrollView();
            }
        }

        void DrawPlugins()
        {
            foreach (var p in _plugins)
            {
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    bool enabled = p.Enabled;
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        bool next = EditorGUILayout.ToggleLeft($"{p.DisplayName}  {p.Version}", enabled, _title);
                        if (next != enabled)
                            DorisPluginRegistry.SetEnabled(new[] { (p.Define, next) });
                        GUILayout.FlexibleSpace();
                        var state = enabled ? "Activé" : "Désactivé";
                        var color = GUI.contentColor;
                        GUI.contentColor = enabled ? new Color(0.45f, 0.85f, 0.45f) : new Color(0.65f, 0.65f, 0.65f);
                        GUILayout.Label(state, EditorStyles.miniBoldLabel);
                        GUI.contentColor = color;
                    }
                    if (!string.IsNullOrEmpty(p.Description))
                        EditorGUILayout.LabelField(p.Description, _small);
                    if (!p.AllowInRelease)
                    {
                        using (new EditorGUI.DisabledScope(!enabled))
                        {
                            bool forced = p.ReleaseForced;
                            bool nextForced = EditorGUILayout.ToggleLeft($"Inclure dans les builds release ({p.ReleaseDefine})", forced);
                            if (nextForced != forced)
                                DorisPluginRegistry.SetEnabled(new[] { (p.ReleaseDefine, nextForced) });
                        }
                    }
                    var scope = p.AllowInRelease ? "Inclus dans tous les builds"
                        : p.ReleaseForced ? "Test : inclus aussi dans les builds release"
                        : "Test : éditeur et builds Development uniquement";
                    EditorGUILayout.LabelField($"{p.PackageName} · symbole {p.Define} · {scope}", _small);
                }
            }
        }

        List<DorisPlugin> AllPlugins()
        {
            var list = new List<DorisPlugin>();
            var manager = DorisPluginDeployer.ManagerPlugin();
            if (manager != null)
                list.Add(manager);
            list.AddRange(_plugins.Where(p => manager == null || p.PackageName != manager.PackageName));
            return list;
        }

        bool IsManager(DorisPlugin p) => p.PackageName == DorisPluginDeployer.ManagerPlugin()?.PackageName;

        string RepoUrl(DorisPlugin p) =>
            p.GitUrl ?? DorisGit.RepositoryUrl(p.ResolvedPath) ?? DorisGit.GitHubUrl(_org, p.PackageName);

        void Run<T>(string busy, Func<T> work, Action<T> done)
        {
            _gitBusy = busy;
            _gitMessage = null;
            Task.Run(() =>
            {
                T result = default;
                Exception error = null;
                try
                {
                    result = work();
                }
                catch (Exception e)
                {
                    error = e;
                }
                _main.Enqueue(() =>
                {
                    _gitBusy = null;
                    if (error != null)
                    {
                        Message($"Erreur : {error.Message}", MessageType.Error);
                        Debug.LogException(error);
                    }
                    else
                        done(result);
                });
            });
        }

        void Message(string text, MessageType type)
        {
            _gitMessage = text;
            _gitMessageType = type;
            if (type == MessageType.Error || type == MessageType.Warning)
                Debug.LogWarning($"[Doris Plugins] {text}");
            else
                Debug.Log($"[Doris Plugins] {text}");
        }

        void CheckUpdates()
        {
            foreach (var p in AllPlugins())
            {
                var url = RepoUrl(p);
                if (url == null)
                {
                    _remotes.Remove(p.PackageName);
                    continue;
                }
                var remote = new DorisRemote { Url = url, Loading = true };
                _remotes[p.PackageName] = remote;
                Task.Run(() =>
                {
                    var versions = DorisGit.RemoteVersions(url, out var error);
                    _main.Enqueue(() =>
                    {
                        remote.Versions = versions;
                        remote.Error = error;
                        remote.Loading = false;
                    });
                });
            }
        }

        void DrawGitHub()
        {
            _gitOpen = EditorGUILayout.Foldout(_gitOpen, "Mises à jour GitHub", true, EditorStyles.foldoutHeader);
            if (!_gitOpen)
                return;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("Organisation GitHub", GUILayout.Width(130f));
                    EditorGUI.BeginChangeCheck();
                    _org = EditorGUILayout.TextField(_org);
                    if (EditorGUI.EndChangeCheck())
                    {
                        EditorPrefs.SetString(PrefsOrg, _org.Trim());
                        _preview = null;
                    }
                    using (new EditorGUI.DisabledScope(_gitBusy != null))
                    {
                        if (GUILayout.Button("Vérifier les mises à jour", GUILayout.Width(170f)))
                            CheckUpdates();
                    }
                }

                var all = AllPlugins();
                var manager = all.FirstOrDefault(IsManager);
                bool managerFirst = manager != null && manager.IsGit && Newer(manager) != null;

                EditorGUILayout.Space(4f);
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label("Plugin", EditorStyles.miniBoldLabel);
                    GUILayout.Label("Source", EditorStyles.miniBoldLabel, GUILayout.Width(70f));
                    GUILayout.Label("Installée", EditorStyles.miniBoldLabel, GUILayout.Width(60f));
                    GUILayout.Label("Disponible", EditorStyles.miniBoldLabel, GUILayout.Width(80f));
                    GUILayout.Space(124f);
                }
                foreach (var p in all)
                    DrawRemoteRow(p, managerFirst && p != manager);
                if (managerFirst)
                    EditorGUILayout.LabelField("Mettez d'abord à jour le Plugin Manager : il gère la mise à jour des autres plugins.", _small);
                EditorGUILayout.LabelField("Mise à jour : manifest.json et packages-lock.json sont ouverts dans une changelist Perforce numérotée, puis Unity installe la version choisie.", _small);

                if (_gitBusy != null)
                    EditorGUILayout.HelpBox(_gitBusy, MessageType.None);
                if (_gitMessage != null)
                    EditorGUILayout.HelpBox(_gitMessage, _gitMessageType);

                EditorGUILayout.Space(6f);
                DrawPublish(all);
            }
        }

        string Newer(DorisPlugin p)
        {
            if (!_remotes.TryGetValue(p.PackageName, out var r) || r.Latest == null)
                return null;
            return DorisPluginDeployer.CompareVersions(r.Latest, p.Version) > 0 ? r.Latest : null;
        }

        void DrawRemoteRow(DorisPlugin p, bool blocked)
        {
            _remotes.TryGetValue(p.PackageName, out var r);
            var url = RepoUrl(p);
            var newer = Newer(p);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(IsManager(p) ? $"{p.DisplayName} (en premier)" : p.DisplayName);
                var color = GUI.contentColor;
                if (!p.IsGit)
                    GUI.contentColor = new Color(1f, 0.75f, 0.35f);
                GUILayout.Label(p.Source, GUILayout.Width(70f));
                GUI.contentColor = color;
                GUILayout.Label(p.Version, GUILayout.Width(60f));
                string available = url == null ? "—"
                    : r == null ? "?"
                    : r.Loading ? "…"
                    : r.Error != null ? "erreur"
                    : r.Latest == null ? "aucune"
                    : newer ?? "à jour";
                if (newer != null)
                    GUI.contentColor = new Color(0.45f, 0.85f, 0.45f);
                GUILayout.Label(available, GUILayout.Width(80f));
                GUI.contentColor = color;

                using (new EditorGUI.DisabledScope(_gitBusy != null || EditorApplication.isCompiling))
                {
                    if (p.IsGit && newer != null)
                    {
                        using (new EditorGUI.DisabledScope(blocked))
                        {
                            if (GUILayout.Button("Mettre à jour", GUILayout.Width(120f)))
                            {
                                UpdateTo(p, newer);
                                GUIUtility.ExitGUI();
                            }
                        }
                    }
                    else if (p.IsGit)
                    {
                        using (new EditorGUI.DisabledScope(r?.Versions == null || r.Versions.Count == 0 || blocked))
                        {
                            if (GUILayout.Button("Version…", GUILayout.Width(120f)))
                            {
                                var menu = new GenericMenu();
                                foreach (var v in r.Versions)
                                {
                                    var version = v;
                                    menu.AddItem(new GUIContent("v" + v), v == p.Version, () => UpdateTo(p, version));
                                }
                                menu.ShowAsContext();
                            }
                        }
                    }
                    else if (p.Copyable && newer != null)
                    {
                        using (new EditorGUI.DisabledScope(blocked))
                        {
                            if (GUILayout.Button("Mettre à jour", GUILayout.Width(120f)))
                            {
                                ReplaceLocal(p, url, newer);
                                GUIUtility.ExitGUI();
                            }
                        }
                    }
                    else if (p.Copyable && r?.Versions != null && r.Versions.Contains(p.Version))
                    {
                        if (GUILayout.Button("Passer à GitHub", GUILayout.Width(120f)))
                            SwitchToGit(p, url);
                    }
                    else
                        GUILayout.Label(url == null ? "dépôt inconnu" : r?.Versions != null ? $"{p.Version} non publiée" : "", _small, GUILayout.Width(120f));
                }
            }
            if (r?.Error != null)
                EditorGUILayout.LabelField($"{url} : {r.Error}", _small);
        }

        void UpdateTo(DorisPlugin p, string version)
        {
            if (version == p.Version)
                return;
            var spec = DorisManifest.Spec(p.GitUrl, version);
            var verb = DorisPluginDeployer.CompareVersions(version, p.Version) > 0 ? "Mettre à jour" : "Revenir à une version précédente de";
            if (!EditorUtility.DisplayDialog("Plugins Doris", $"{verb} {p.DisplayName} : {p.Version} → {version} ?\n\n{spec}\n\nmanifest.json et packages-lock.json seront ouverts dans une nouvelle changelist Perforce.", "Valider", "Annuler"))
                return;
            ApplySpec(p, spec, null, $"Doris plugins : {p.DisplayName} {version}");
        }

        void SwitchToGit(DorisPlugin p, string url)
        {
            Run("Comparaison de la copie locale avec GitHub…", () => (same: DorisGit.SameAsVersion(p, url, p.Version, out var error), error), result =>
            {
                if (!result.same)
                {
                    Message($"{p.DisplayName} : {result.error}", MessageType.Warning);
                    return;
                }
                var spec = DorisManifest.Spec(url, p.Version);
                if (!EditorUtility.DisplayDialog("Plugins Doris", $"Passer {p.DisplayName} {p.Version} sur GitHub ?\n\nLa copie locale est identique à v{p.Version}. Elle sera supprimée de Perforce (Packages/{p.PackageName}) et remplacée dans manifest.json par :\n{spec}", "Passer à GitHub", "Annuler"))
                    return;
                ApplySpec(p, spec, p.ResolvedPath, $"Doris plugins : {p.DisplayName} {p.Version} depuis GitHub");
            });
        }

        void ReplaceLocal(DorisPlugin p, string url, string version)
        {
            var spec = DorisManifest.Spec(url, version);
            if (!EditorUtility.DisplayDialog("Plugins Doris", $"Mettre à jour {p.DisplayName} : {p.Version} → {version} ?\n\nLa copie locale (Packages/{p.PackageName}) sera supprimée de Perforce et remplacée dans manifest.json par la version GitHub :\n{spec}\n\nLes modifications locales non publiées seront perdues.", "Mettre à jour", "Annuler"))
                return;
            ApplySpec(p, spec, p.ResolvedPath, $"Doris plugins : {p.DisplayName} {version} depuis GitHub");
        }

        void ApplySpec(DorisPlugin p, string spec, string embeddedDir, string description)
        {
            try
            {
                var lines = DorisManifest.Switch(DorisPluginDeployer.CurrentProject, p.PackageName, spec, embeddedDir, description);
                Message(string.Join("\n", lines), MessageType.Info);
                Client.Resolve();
            }
            catch (Exception e)
            {
                Message($"{p.DisplayName} : {e.Message}", MessageType.Error);
                Debug.LogException(e);
            }
        }

        void DrawPublish(List<DorisPlugin> all)
        {
            EditorGUILayout.LabelField("Publier une version", EditorStyles.boldLabel);
            var candidates = all.Where(p => p.Copyable && RepoUrl(p) != null).ToList();
            if (candidates.Count == 0)
            {
                EditorGUILayout.LabelField(string.IsNullOrWhiteSpace(_org)
                    ? "Renseignez l'organisation GitHub pour publier les plugins locaux de ce projet (un dépôt par plugin, nommé comme le package)."
                    : "Aucun plugin local à publier dans ce projet.", _small);
                return;
            }
            int index = Mathf.Max(0, candidates.FindIndex(p => p.PackageName == _publishPackage));
            EditorGUI.BeginChangeCheck();
            index = EditorGUILayout.Popup("Plugin", index, candidates.Select(p => $"{p.DisplayName} · package.json {p.Version}").ToArray());
            var plugin = candidates[index];
            if (EditorGUI.EndChangeCheck() || _publishPackage != plugin.PackageName)
            {
                _publishPackage = plugin.PackageName;
                _preview = null;
            }
            var url = RepoUrl(plugin);
            EditorGUILayout.LabelField("Dépôt", url);

            var preview = _preview != null && _preview.Package == plugin.PackageName && _preview.Version == plugin.Version && _preview.Url == url ? _preview : null;
            if (preview != null)
            {
                var last = preview.LastVersion == null ? "aucune version publiée" : $"dernière version : v{preview.LastVersion}";
                EditorGUILayout.LabelField($"{last} · {preview.Changed} fichier(s) modifié(s) · CHANGELOG.md {(preview.Changelog ? $"mentionne {plugin.Version}" : $"ne mentionne pas {plugin.Version}")}", _small);
                if (preview.Error != null)
                    EditorGUILayout.HelpBox(preview.Error, MessageType.Warning);
                else if (!preview.Changelog)
                    EditorGUILayout.HelpBox($"Ajoutez une entrée {plugin.Version} dans CHANGELOG.md pour décrire cette version.", MessageType.Info);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(_gitBusy != null))
                {
                    if (GUILayout.Button("Comparer", GUILayout.Width(100f), GUILayout.Height(24f)))
                        Run($"Comparaison de {plugin.DisplayName} avec {url}…", () => DorisGit.Preview(plugin, url), r => _preview = r);
                    using (new EditorGUI.DisabledScope(preview == null || !preview.CanPublish))
                    {
                        if (GUILayout.Button($"Publier v{plugin.Version}", GUILayout.Width(130f), GUILayout.Height(24f)))
                            Publish(plugin, url, preview);
                    }
                }
            }
        }

        void Publish(DorisPlugin plugin, string url, DorisPublishPreview preview)
        {
            var last = preview.LastVersion == null ? "première version" : $"après v{preview.LastVersion}";
            if (!EditorUtility.DisplayDialog("Publier sur GitHub", $"Publier {plugin.DisplayName} v{plugin.Version} ({last}) ?\n\n{url}\n{preview.Changed} fichier(s) modifié(s).\n\nUn commit et l'étiquette v{plugin.Version} seront poussés sur GitHub. Tous les projets pourront ensuite installer cette version.", "Publier", "Annuler"))
                return;
            Run($"Publication de {plugin.DisplayName} v{plugin.Version}…", () => (tag: DorisGit.Publish(plugin, url, out var error), error), result =>
            {
                _preview = null;
                if (result.tag == null)
                    Message($"Publication impossible : {result.error}", MessageType.Error);
                else
                {
                    Message($"{plugin.DisplayName} {result.tag} publié sur {url}.", MessageType.Info);
                    CheckUpdates();
                }
            });
        }

        void SavePrefs()
        {
            EditorPrefs.SetString(PrefsPath, _deployPath ?? "");
            EditorPrefs.SetString(PrefsSelection, string.Join(";", _deploySelection));
            EditorPrefs.SetString(PrefsOptions, $"{(_deployOptions.Activate ? 1 : 0)}{(_deployOptions.CopyRelease ? 1 : 0)}{(_deployOptions.Perforce ? 1 : 0)}");
        }

        void Compare()
        {
            _deployReport = null;
            _target = DorisPluginDeployer.Inspect(_deployPath);
            _deployItems = _target.Valid ? DorisPluginDeployer.Plan(_target, _plugins, _deploySelection) : null;
            SavePrefs();
        }

        void DrawDeploy()
        {
            _deployOpen = EditorGUILayout.Foldout(_deployOpen, "Déployer dans un autre projet Unity", true, EditorStyles.foldoutHeader);
            if (!_deployOpen)
                return;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("Projet", GUILayout.Width(50f));
                    EditorGUI.BeginChangeCheck();
                    _deployPath = EditorGUILayout.TextField(_deployPath);
                    if (EditorGUI.EndChangeCheck())
                    {
                        _target = null;
                        _deployItems = null;
                        _deployReport = null;
                    }
                    if (GUILayout.Button("Parcourir…", GUILayout.Width(90f)))
                    {
                        var start = string.IsNullOrEmpty(_deployPath) ? System.IO.Path.GetDirectoryName(DorisPluginDeployer.CurrentProject) : _deployPath;
                        var picked = EditorUtility.OpenFolderPanel("Projet Unity cible", start, "");
                        if (!string.IsNullOrEmpty(picked))
                        {
                            _deployPath = picked.Replace('/', '\\');
                            Compare();
                            GUIUtility.ExitGUI();
                        }
                    }
                }

                if (_target != null && !_target.Valid)
                    EditorGUILayout.HelpBox(_target.Error, MessageType.Error);
                else if (_target != null)
                {
                    var current = Application.unityVersion;
                    var version = _target.UnityVersion == null ? "version Unity inconnue"
                        : _target.UnityVersion == current ? $"Unity {_target.UnityVersion}"
                        : $"Unity {_target.UnityVersion} (ce projet : {current})";
                    var color = GUI.contentColor;
                    GUI.contentColor = new Color(0.45f, 0.85f, 0.45f);
                    EditorGUILayout.LabelField($"Projet Unity valide · {version} · {(_target.Open ? "ouvert dans Unity" : "fermé")}", _small);
                    GUI.contentColor = color;
                    if (_target.Open)
                        EditorGUILayout.HelpBox("Ce projet est ouvert dans Unity : les fichiers seront copiés, mais l'activation sera ignorée car Unity écraserait ProjectSettings à la fermeture. Fermez-le pour tout faire en une fois.", MessageType.Warning);
                }

                if (_deployItems != null)
                {
                    EditorGUILayout.Space(4f);
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Space(22f);
                        GUILayout.Label("Plugin", EditorStyles.miniBoldLabel);
                        GUILayout.Label("Ici", EditorStyles.miniBoldLabel, GUILayout.Width(60f));
                        GUILayout.Label("Dans la cible", EditorStyles.miniBoldLabel, GUILayout.Width(190f));
                    }
                    foreach (var item in _deployItems)
                    {
                        using (new EditorGUILayout.HorizontalScope())
                        {
                            using (new EditorGUI.DisabledScope(item.Forced))
                            {
                                bool next = EditorGUILayout.Toggle(item.Selected, GUILayout.Width(18f));
                                if (next != item.Selected)
                                {
                                    item.Selected = next;
                                    if (next)
                                        _deploySelection.Add(item.Plugin.PackageName);
                                    else
                                        _deploySelection.Remove(item.Plugin.PackageName);
                                    SavePrefs();
                                }
                            }
                            GUILayout.Label(item.Forced ? $"{item.Plugin.DisplayName} (toujours)" : item.Plugin.DisplayName);
                            GUILayout.Label(item.Plugin.Version, GUILayout.Width(60f));
                            var color = GUI.contentColor;
                            if (item.Action == DorisDeployAction.Downgrade)
                                GUI.contentColor = new Color(1f, 0.6f, 0.3f);
                            else if (item.Action == DorisDeployAction.Update || item.Action == DorisDeployAction.Replace)
                                GUI.contentColor = new Color(1f, 0.85f, 0.4f);
                            GUILayout.Label(item.ActionText, _small, GUILayout.Width(190f));
                            GUI.contentColor = color;
                        }
                    }
                    foreach (var item in _deployItems.Where(i => i.Selected))
                    {
                        if (item.Action == DorisDeployAction.Downgrade)
                            EditorGUILayout.HelpBox($"{item.Plugin.DisplayName} : la cible a une version plus récente ({item.TargetVersion}) qui sera remplacée par {item.Plugin.Version}.", MessageType.Warning);
                        foreach (var r in item.Requires)
                            EditorGUILayout.HelpBox(item.MissingRequires.Contains(r)
                                ? $"{item.Plugin.DisplayName} a besoin de {r} : absent de la cible, la partie qui en dépend ne sera pas compilée."
                                : $"{item.Plugin.DisplayName} a besoin de {r} : présent dans la cible.",
                                item.MissingRequires.Contains(r) ? MessageType.Warning : MessageType.None);
                    }
                }

                EditorGUILayout.Space(4f);
                EditorGUI.BeginChangeCheck();
                _deployOptions.Activate = EditorGUILayout.ToggleLeft("Activer les plugins copiés dans la cible", _deployOptions.Activate);
                _deployOptions.CopyRelease = EditorGUILayout.ToggleLeft("Reprendre aussi « Inclure dans les builds release » d'ici", _deployOptions.CopyRelease);
                var change = _target != null && _target.Valid ? $"nouvelle changelist « Doris plugins -> {_target.Name} »" : "nouvelle changelist dédiée";
                _deployOptions.Perforce = EditorGUILayout.ToggleLeft($"Ouvrir les fichiers dans Perforce ({change})", _deployOptions.Perforce);
                if (EditorGUI.EndChangeCheck())
                    SavePrefs();

                if (_deployReport != null)
                {
                    EditorGUILayout.HelpBox(string.Join("\n", _deployReport.Lines), MessageType.Info);
                    foreach (var w in _deployReport.Warnings)
                        EditorGUILayout.HelpBox(w, MessageType.Warning);
                }

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Comparer", GUILayout.Width(100f), GUILayout.Height(24f)))
                        Compare();
                    using (new EditorGUI.DisabledScope(_target == null || !_target.Valid || _deployItems == null))
                    {
                        if (GUILayout.Button("Déployer", GUILayout.Width(100f), GUILayout.Height(24f)))
                        {
                            Deploy();
                            GUIUtility.ExitGUI();
                        }
                    }
                }
            }
        }

        void Deploy()
        {
            Compare();
            if (!_target.Valid)
                return;
            var copies = _deployItems.Where(i => i.Selected && i.Action != DorisDeployAction.Same).Select(i => $"• {i.Plugin.DisplayName} {i.Plugin.Version} : {i.ActionText}").ToList();
            var activations = _deployOptions.Activate ? _deployItems.Where(i => i.Selected && !string.IsNullOrEmpty(i.Plugin.Define)).Select(i => i.Plugin.Define).ToList() : new List<string>();
            var message = $"Projet : {_target.Path}\n\n"
                + (copies.Count > 0 ? "Copie :\n" + string.Join("\n", copies) : "Aucun fichier à copier (déjà à jour).")
                + (activations.Count > 0 ? $"\n\nActivation : {string.Join(", ", activations)}" : "")
                + (_deployOptions.Perforce ? "\n\nPerforce : nouvelle changelist." : "\n\nSans Perforce.");
            if (!EditorUtility.DisplayDialog("Déployer les plugins Doris", message, "Déployer", "Annuler"))
                return;
            try
            {
                _deployReport = DorisPluginDeployer.Deploy(_target, _deployItems, _deployOptions, (text, progress) => EditorUtility.DisplayProgressBar("Déploiement des plugins Doris", text, progress));
            }
            catch (System.Exception e)
            {
                _deployReport = new DorisDeployReport();
                _deployReport.Warnings.Add($"Échec du déploiement : {e.Message}");
                Debug.LogException(e);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
            foreach (var line in _deployReport.Lines)
                Debug.Log($"[Doris Plugins] {line}");
            foreach (var w in _deployReport.Warnings)
                Debug.LogWarning($"[Doris Plugins] {w}");
            var report = _deployReport;
            _target = DorisPluginDeployer.Inspect(_deployPath);
            _deployItems = _target.Valid ? DorisPluginDeployer.Plan(_target, _plugins, _deploySelection) : null;
            _deployReport = report;
        }
    }
}
