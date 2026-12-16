#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using ArchiTech.ProTV;
using UdonSharp;
using UdonSharp.Compiler;
using UdonSharpEditor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.SDKBase;

namespace ProTVYouTubeRelay.EditorTools
{
    public static class YouTubeRelayTools
    {
        public const string DefaultBase = "https://tv.ytfix.workers.dev";
        public const string ObjectName = "ProTV YT-FIXER";
        public const string AddressPref = "ProTVYTFixer.WorkerAddress";
        public const int TableAB = 65536;
        public const int TableP = 4096;
        private const string P = "[YT-FIXER] ";
        private const string UndoName = "Install ProTV YT-FIXER";

        [MenuItem("Tools/ProTV YT-FIXER/Install")]
        public static void Install()
        {
            if (EditorApplication.isPlaying)
            {
                Debug.LogWarning(P + "Stop Play mode first.");
                return;
            }

            if (!EnsureCompiled()) return;
            WireLoose();
            var tvs = FindTVs();
            if (tvs.Count == 0)
            {
                Debug.LogError(P + "No ProTV TVManager found in the open scene.");
                return;
            }

            int added = 0;
            foreach (var tv in tvs)
            {
                if (RelayFor(tv, FindRelays()) != null) continue;
                if (AddRelay(tv) != null) added++;
            }

            var relays = FindRelays();
            int built = 0;
            foreach (var r in relays)
            {
                if (r.tv == null) continue;
                if (IsInstalled(r)) continue;
                r.relayBaseUrl = KnownAddress(relays);
                Generate(r);
                built++;
            }

            if (relays.Count > 0) Selection.activeGameObject = relays[0].gameObject;
            Debug.Log(P + "Installed on " + relays.Count + " ProTV player(s): " + added + " added, " + built + " link table set(s) built. Save the scene.");
        }

        [MenuItem("Tools/ProTV YT-FIXER/Add To Selected ProTV")]
        public static void AddToScene()
        {
            if (EditorApplication.isPlaying)
            {
                Debug.LogWarning(P + "Stop Play mode first.");
                return;
            }

            TVManager tv = null;
            if (Selection.activeGameObject != null) tv = Selection.activeGameObject.GetComponentInParent<TVManager>(true);
            if (tv == null)
            {
                var tvs = FindTVs();
                if (tvs.Count > 0) tv = tvs[0];
            }

            if (tv == null)
            {
                Debug.LogError(P + "No ProTV TVManager found in the open scene.");
                return;
            }

            var existing = RelayFor(tv, FindRelays());
            if (existing != null)
            {
                Debug.Log(P + "'" + tv.name + "' already has it: " + GetPath(existing.transform));
                Selection.activeGameObject = existing.gameObject;
                return;
            }

            var relay = AddRelay(tv);
            if (relay == null) return;
            relay.relayBaseUrl = KnownAddress(FindRelays());
            Generate(relay);
            Selection.activeGameObject = relay.gameObject;
        }

        [MenuItem("Tools/ProTV YT-FIXER/Rebuild Link Tables")]
        public static void GenerateAll()
        {
            if (EditorApplication.isPlaying)
            {
                Debug.LogWarning(P + "Stop Play mode first.");
                return;
            }

            var relays = FindRelays();
            if (relays.Count == 0)
            {
                Debug.LogWarning(P + "Nothing installed in the open scene. Run Tools/ProTV YT-FIXER/Install first.");
                return;
            }

            foreach (var r in relays) Generate(r);
        }

        [MenuItem("Tools/ProTV YT-FIXER/Log Status")]
        public static void LogStatus()
        {
            var relays = FindRelays();
            if (relays.Count == 0)
            {
                Debug.Log(P + "Nothing installed in the open scene.");
                return;
            }

            foreach (var r in relays)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append(P).Append("Status of ").Append(GetPath(r.transform)).Append('\n');
                sb.Append("  TV: ").Append(r.tv != null ? GetPath(r.tv.transform) : "NOT LINKED").Append('\n');
                sb.Append("  enableRelay: ").Append(r.enableRelay).Append('\n');
                sb.Append("  silentFailSeconds: ").Append(r.silentFailSeconds).Append('\n');
                sb.Append("  Worker address: ").Append(string.IsNullOrEmpty(r.relayBaseUrl) ? "(empty)" : r.relayBaseUrl).Append('\n');
                AppendTable(sb, "urlsA", r.urlsA, TableAB);
                AppendTable(sb, "urlsB", r.urlsB, TableAB);
                AppendTable(sb, "urlsP", r.urlsP, TableP);
                var ub = UdonSharpEditorUtility.GetBackingUdonBehaviour(r);
                sb.Append("  backing UdonBehaviour: ").Append(ub != null ? "yes" : "MISSING").Append('\n');
                sb.Append("  program asset: ").Append(UdonSharpEditorUtility.GetUdonSharpProgramAsset(typeof(YouTubeRelay)) != null ? "yes" : "MISSING");
                Debug.Log(sb.ToString());
            }
        }

        public static YouTubeRelay AddRelay(TVManager tv)
        {
            if (tv == null) return null;
            if (!EnsureProgramAsset()) return null;
            if (!EnsureCompiled()) return null;

            var go = new GameObject(ObjectName);
            Undo.RegisterCreatedObjectUndo(go, UndoName);
            Undo.SetTransformParent(go.transform, tv.transform, UndoName);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            var relay = UdonSharpUndo.AddComponent<YouTubeRelay>(go);
            if (relay == null)
            {
                Debug.LogError(P + "Could not add the component.");
                return null;
            }

            relay.tv = tv;
            relay.enableRelay = true;
            if (string.IsNullOrEmpty(relay.relayBaseUrl)) relay.relayBaseUrl = DefaultBase;
            Commit(relay);
            Debug.Log(P + "Added to '" + GetPath(tv.transform) + "'.");
            return relay;
        }

        public static int WireLoose()
        {
            return WireLoose(null);
        }

        public static int WireLoose(HashSet<int> alreadyDone)
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null) return 0;
            var relays = FindRelays();
            if (!HasLoose(relays, alreadyDone)) return 0;
            if (!ProgramReady()) return 0;
            int wired = 0;
            foreach (var r in relays)
            {
                if (r.tv != null) continue;
                if (alreadyDone != null && alreadyDone.Contains(r.GetInstanceID())) continue;
                TVManager tv = r.GetComponentInParent<TVManager>(true);
                if (tv == null) tv = FirstFreeTV(r.gameObject.scene, relays);
                if (tv == null) continue;

                GameObject go = r.gameObject;
                if (PrefabUtility.IsPartOfPrefabInstance(go) && PrefabUtility.GetOutermostPrefabInstanceRoot(go) == go)
                {
                    PrefabUtility.UnpackPrefabInstance(go, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
                }

                if (!PrefabUtility.IsPartOfPrefabInstance(go) && go.transform.parent != tv.transform && !tv.transform.IsChildOf(go.transform))
                {
                    Undo.SetTransformParent(go.transform, tv.transform, UndoName);
                    go.transform.localPosition = Vector3.zero;
                    go.transform.localRotation = Quaternion.identity;
                    go.transform.localScale = Vector3.one;
                }

                Undo.RecordObject(r, UndoName);
                r.tv = tv;
                r.enableRelay = true;
                Commit(r);
                if (alreadyDone != null) alreadyDone.Add(r.GetInstanceID());
                wired++;
                if (!PrefabUtility.IsPartOfPrefabInstance(go) && !IsInstalled(r))
                {
                    r.relayBaseUrl = KnownAddress(relays);
                    Generate(r);
                }

                if (IsInstalled(r)) Debug.Log(P + "Linked to '" + GetPath(tv.transform) + "' and installed with " + r.relayBaseUrl + ". Save the scene.");
                else Debug.Log(P + "Linked to '" + GetPath(tv.transform) + "'. Select '" + go.name + "' and click Install.");
            }

            return wired;
        }

        public static void Generate(YouTubeRelay relay)
        {
            string b = NormalizeBase(relay.relayBaseUrl);
            if (b.Length == 0) b = DefaultBase;
            if (!IsRealBase(b))
            {
                Debug.LogError(P + "'" + b + "' is not a Worker address (https://...workers.dev).");
                return;
            }

            if (!EnsureCompiled()) return;

            relay.relayBaseUrl = b;
            var a = new VRCUrl[TableAB];
            var bb = new VRCUrl[TableAB];
            var p = new VRCUrl[TableP];
            string title = ObjectName + ": " + relay.name;
            try
            {
                for (int i = 0; i < TableAB; i++)
                {
                    if ((i & 2047) == 0) EditorUtility.DisplayProgressBar(title, "Link tables a and b (" + i + " / " + TableAB + ")", i / (float)(TableAB + TableP));
                    string hex = i.ToString("x4");
                    a[i] = new VRCUrl(b + "/a/" + hex);
                    bb[i] = new VRCUrl(b + "/b/" + hex);
                }

                for (int n = 0; n < TableP; n++)
                {
                    if ((n & 511) == 0) EditorUtility.DisplayProgressBar(title, "Link table p (" + n + " / " + TableP + ")", (TableAB + n) / (float)(TableAB + TableP));
                    p[n] = new VRCUrl(b + "/p/" + n + ".m3u8");
                }

                EditorUtility.DisplayProgressBar(title, "Copying to Udon...", 1f);
                relay.urlsA = a;
                relay.urlsB = bb;
                relay.urlsP = p;
                Commit(relay);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            Debug.Log(P + "Link tables built for " + GetPath(relay.transform) + " from " + b + " (" + TableAB + " + " + TableAB + " + " + TableP + " URLs). The scene is not saved.");
        }

        public static bool IsRealBase(string b)
        {
            b = NormalizeBase(b);
            if (b.Length < 12) return false;
            return b.StartsWith("https://") || b.StartsWith("http://");
        }

        public static bool TablesBuiltFor(YouTubeRelay r, string b)
        {
            b = NormalizeBase(b);
            if (r.urlsA == null || r.urlsA.Length != TableAB) return false;
            if (r.urlsB == null || r.urlsB.Length != TableAB) return false;
            if (r.urlsP == null || r.urlsP.Length != TableP) return false;
            return r.urlsP[0] != null && r.urlsP[0].Get() == b + "/p/0.m3u8";
        }

        public static bool IsInstalled(YouTubeRelay r)
        {
            return IsRealBase(r.relayBaseUrl) && TablesBuiltFor(r, r.relayBaseUrl);
        }

        public static string KnownAddress(List<YouTubeRelay> relays)
        {
            foreach (var r in relays)
            {
                if (IsInstalled(r)) return NormalizeBase(r.relayBaseUrl);
            }

            string saved = EditorPrefs.GetString(AddressPref, "");
            return IsRealBase(saved) ? NormalizeBase(saved) : DefaultBase;
        }

        public static string SuggestedAddress(YouTubeRelay relay)
        {
            if (IsInstalled(relay)) return NormalizeBase(relay.relayBaseUrl);
            return KnownAddress(FindRelays());
        }

        public static string HostOf(string b)
        {
            b = NormalizeBase(b);
            int i = b.IndexOf("://");
            if (i >= 0) b = b.Substring(i + 3);
            int j = b.IndexOf('/');
            if (j >= 0) b = b.Substring(0, j);
            return b;
        }

        public static int CountFreeTVs()
        {
            var relays = FindRelays();
            int n = 0;
            foreach (var tv in FindTVs())
            {
                if (RelayFor(tv, relays) == null) n++;
            }

            return n;
        }

        public static bool ProgramReady()
        {
            var pa = UdonSharpEditorUtility.GetUdonSharpProgramAsset(typeof(YouTubeRelay));
            if (pa == null) return false;
            pa.UpdateProgram();
            return pa.GetRealProgram() != null;
        }

        public static bool EnsureCompiled()
        {
            if (ProgramReady()) return true;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                Debug.LogWarning(P + "Unity is still compiling. Try again in a moment.");
                return false;
            }

            UdonSharpCompilerV1.CompileSync();
            if (ProgramReady()) return true;
            Debug.LogError(P + "UdonSharp could not compile its programs. Fix the errors shown in the Console, then run Tools/ProTV YT-FIXER/Install again.");
            return false;
        }

        public static bool HasLoose(HashSet<int> alreadyDone)
        {
            return HasLoose(FindRelays(), alreadyDone);
        }

        private static bool HasLoose(List<YouTubeRelay> relays, HashSet<int> alreadyDone)
        {
            foreach (var r in relays)
            {
                if (r.tv != null) continue;
                if (alreadyDone != null && alreadyDone.Contains(r.GetInstanceID())) continue;
                return true;
            }

            return false;
        }

        internal static void Commit(YouTubeRelay relay)
        {
            if (ProgramReady()) UdonSharpEditorUtility.CopyProxyToUdon(relay);
            EditorUtility.SetDirty(relay);
            var ub = UdonSharpEditorUtility.GetBackingUdonBehaviour(relay);
            if (ub != null) EditorUtility.SetDirty(ub);
            if (PrefabUtility.IsPartOfPrefabInstance(relay))
            {
                PrefabUtility.RecordPrefabInstancePropertyModifications(relay);
                if (ub != null) PrefabUtility.RecordPrefabInstancePropertyModifications(ub);
            }

            if (relay.gameObject.scene.IsValid()) EditorSceneManager.MarkSceneDirty(relay.gameObject.scene);
        }

        internal static string NormalizeBase(string b)
        {
            if (b == null) return "";
            b = b.Trim();
            while (b.EndsWith("/")) b = b.Substring(0, b.Length - 1);
            return b;
        }

        private static List<YouTubeRelay> FindRelays()
        {
            var list = new List<YouTubeRelay>();
            foreach (var r in Object.FindObjectsOfType<YouTubeRelay>(true))
            {
                if (EditorUtility.IsPersistent(r)) continue;
                if (!r.gameObject.scene.IsValid()) continue;
                list.Add(r);
            }

            return list;
        }

        private static List<TVManager> FindTVs()
        {
            var list = new List<TVManager>();
            foreach (var t in Object.FindObjectsOfType<TVManager>(true))
            {
                if (EditorUtility.IsPersistent(t)) continue;
                if (!t.gameObject.scene.IsValid()) continue;
                list.Add(t);
            }

            return list;
        }

        private static YouTubeRelay RelayFor(TVManager tv, List<YouTubeRelay> relays)
        {
            foreach (var r in relays)
            {
                if (r.tv == tv) return r;
            }

            return null;
        }

        private static TVManager FirstFreeTV(Scene scene, List<YouTubeRelay> relays)
        {
            foreach (var tv in FindTVs())
            {
                if (tv.gameObject.scene != scene) continue;
                if (RelayFor(tv, relays) == null) return tv;
            }

            return null;
        }

        private static void AppendTable(System.Text.StringBuilder sb, string name, VRCUrl[] t, int want)
        {
            int n = t != null ? t.Length : 0;
            sb.Append("  ").Append(name).Append(": ").Append(n).Append(n == want ? " (ok)" : " (WRONG, want " + want + ")");
            if (n > 0)
            {
                sb.Append(" first ").Append(t[0] != null ? t[0].Get() : "null");
                sb.Append(" last ").Append(t[n - 1] != null ? t[n - 1].Get() : "null");
            }

            sb.Append('\n');
        }

        private static string GetPath(Transform t)
        {
            string s = t.name;
            while (t.parent != null)
            {
                t = t.parent;
                s = t.name + "/" + s;
            }

            return s;
        }

        private static bool EnsureProgramAsset()
        {
            if (UdonSharpEditorUtility.GetUdonSharpProgramAsset(typeof(YouTubeRelay)) != null) return true;

            string scriptPath = null;
            MonoScript script = null;
            foreach (string guid in AssetDatabase.FindAssets("YouTubeRelay t:MonoScript"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var ms = AssetDatabase.LoadAssetAtPath<MonoScript>(path);
                if (ms != null && ms.GetClass() == typeof(YouTubeRelay))
                {
                    script = ms;
                    scriptPath = path;
                    break;
                }
            }

            if (script == null)
            {
                Debug.LogError(P + "YouTubeRelay.cs not found in the project.");
                return false;
            }

            string assetPath = Path.ChangeExtension(scriptPath, ".asset").Replace('\\', '/');
            var pa = AssetDatabase.LoadAssetAtPath<UdonSharpProgramAsset>(assetPath);
            if (pa == null)
            {
                pa = ScriptableObject.CreateInstance<UdonSharpProgramAsset>();
                pa.sourceCsScript = script;
                AssetDatabase.CreateAsset(pa, assetPath);
                AssetDatabase.SaveAssets();
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
                Debug.Log(P + "Created " + assetPath);
            }

            UdonSharpProgramAsset.CompileAllCsPrograms(true);

            if (UdonSharpEditorUtility.GetUdonSharpProgramAsset(typeof(YouTubeRelay)) == null)
            {
                Debug.LogWarning(P + "The program asset was created and U# is compiling. Run Tools/ProTV YT-FIXER/Install once more.");
                return false;
            }

            return true;
        }
    }

    [InitializeOnLoad]
    public static class YouTubeRelayAutoInstall
    {
        private static bool queued;
        private static bool waiting;
        private static double retryAt;
        private static int retries;
        private static readonly HashSet<int> done = new HashSet<int>();

        static YouTubeRelayAutoInstall()
        {
            EditorApplication.hierarchyChanged += Queue;
        }

        private static void Queue()
        {
            if (queued) return;
            queued = true;
            EditorApplication.delayCall += Run;
        }

        private static void Run()
        {
            queued = false;
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (BuildPipeline.isBuildingPlayer) return;
            if (!YouTubeRelayTools.HasLoose(done)) return;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || !YouTubeRelayTools.ProgramReady())
            {
                if (retries >= 120 || waiting) return;
                retries++;
                waiting = true;
                retryAt = EditorApplication.timeSinceStartup + 1.0;
                EditorApplication.update += Retry;
                return;
            }

            retries = 0;
            YouTubeRelayTools.WireLoose(done);
        }

        private static void Retry()
        {
            if (EditorApplication.timeSinceStartup < retryAt) return;
            EditorApplication.update -= Retry;
            waiting = false;
            Queue();
        }
    }

    [CustomEditor(typeof(YouTubeRelay))]
    public class YouTubeRelayInspector : UnityEditor.Editor
    {
        private string baseField;

        public override void OnInspectorGUI()
        {
            if (UdonSharpGUI.DrawDefaultUdonSharpBehaviourHeader(target)) return;
            var relay = (YouTubeRelay)target;
            if (baseField == null)
            {
                baseField = YouTubeRelayTools.SuggestedAddress(relay);
            }

            bool installed = YouTubeRelayTools.IsInstalled(relay);
            bool shared = YouTubeRelayTools.NormalizeBase(relay.relayBaseUrl) == YouTubeRelayTools.DefaultBase;

            EditorGUILayout.LabelField("ProTV YT-FIXER by DjayLSD", EditorStyles.boldLabel);
            if (relay.tv == null)
            {
                EditorGUILayout.HelpBox("Not linked to a ProTV player yet. Put this object in a scene that has a ProTV player, or set the TV field below.", MessageType.Warning);
                if (GUILayout.Button("Link to the ProTV player in this scene"))
                {
                    if (YouTubeRelayTools.EnsureCompiled()) YouTubeRelayTools.WireLoose();
                    GUIUtility.ExitGUI();
                }
            }
            else if (!installed)
            {
                EditorGUILayout.HelpBox("Click Install. It uses the shared Worker of DjayLSD unless you paste the address of your own Cloudflare Worker below.", MessageType.Warning);
            }
            else
            {
                EditorGUILayout.HelpBox("Installed. YouTube links that fail in this ProTV player are played through " + relay.relayBaseUrl + (shared ? "\nThis is the shared Worker of DjayLSD: free, with one daily allowance for all worlds together. For a busy world, deploy your own Worker, paste its address below and click Rebuild Link Tables." : ""), MessageType.Info);
            }

            baseField = EditorGUILayout.TextField(new GUIContent("Worker Address", "The https address of the Cloudflare Worker. Default: the shared Worker of DjayLSD. Your own looks like https://tv.your-name.workers.dev"), baseField);
            if (!string.IsNullOrEmpty(baseField) && baseField.Trim().StartsWith("http://"))
            {
                EditorGUILayout.HelpBox("Quest and iOS need an https address.", MessageType.Warning);
            }

            if (GUILayout.Button(installed ? "Rebuild Link Tables" : "Install", GUILayout.Height(28)))
            {
                string b = YouTubeRelayTools.NormalizeBase(baseField);
                if (!YouTubeRelayTools.IsRealBase(b))
                {
                    Debug.LogError("[YT-FIXER] That is not a Worker address (https://...workers.dev).");
                }
                else
                {
                    EditorPrefs.SetString(YouTubeRelayTools.AddressPref, b);
                    relay.relayBaseUrl = b;
                    YouTubeRelayTools.Generate(relay);
                    baseField = relay.relayBaseUrl;
                    GUIUtility.ExitGUI();
                }
            }

            int free = YouTubeRelayTools.CountFreeTVs();
            if (free > 0)
            {
                if (GUILayout.Button("Add to the " + free + " other ProTV player(s) in this scene"))
                {
                    YouTubeRelayTools.Install();
                    GUIUtility.ExitGUI();
                }
            }

            EditorGUILayout.Space();
            EditorGUI.BeginChangeCheck();
            var tv = (TVManager)EditorGUILayout.ObjectField("TV", relay.tv, typeof(TVManager), true);
            bool enable = EditorGUILayout.Toggle("Enabled", relay.enableRelay);
            float silent = EditorGUILayout.FloatField(new GUIContent("Silent Fail Seconds", "If a YouTube link has neither started nor reported an error after this many seconds, use the fix anyway. 0 = off."), relay.silentFailSeconds);
            var status = (UnityEngine.UI.Text)EditorGUILayout.ObjectField("Status Text (optional)", relay.statusText, typeof(UnityEngine.UI.Text), true);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(relay, "Edit ProTV YT-FIXER");
                relay.tv = tv;
                relay.enableRelay = enable;
                relay.silentFailSeconds = Mathf.Max(0f, silent);
                relay.statusText = status;
                YouTubeRelayTools.Commit(relay);
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Link tables", Count(relay.urlsA) + " + " + Count(relay.urlsB) + " + " + Count(relay.urlsP) + " of " + YouTubeRelayTools.TableAB + " + " + YouTubeRelayTools.TableAB + " + " + YouTubeRelayTools.TableP);
            EditorGUILayout.HelpBox("Visitors need 'Allow Untrusted URLs' on. For Public and Group Public instances, add " + YouTubeRelayTools.HostOf(installed ? relay.relayBaseUrl : baseField) + " to the world's Video Player Allowed Domains on the VRChat website.", MessageType.Info);
        }

        private static int Count(VRCUrl[] t)
        {
            return t != null ? t.Length : 0;
        }
    }
}
#endif
