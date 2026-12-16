using ArchiTech.ProTV;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.Components.Video;
using VRC.SDK3.Image;
using VRC.SDK3.StringLoading;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

namespace ProTVYouTubeRelay
{
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class YouTubeRelay : TVPlugin
    {
        [Tooltip("Turn the relay on or off.")]
        public bool enableRelay = true;

        [Tooltip("Address of the Cloudflare Worker. Change it in the inspector, then click Rebuild Link Tables.")]
        public string relayBaseUrl = "https://tv.ytfix.workers.dev";

        [Tooltip("If a YouTube link has neither started nor reported an error this many seconds after it was loaded, use the relay anyway. 0 = off.")]
        public float silentFailSeconds = 15f;

        [Tooltip("Optional text that shows short relay messages.")]
        public UnityEngine.UI.Text statusText;

        [HideInInspector] public VRCUrl[] urlsA;
        [HideInInspector] public VRCUrl[] urlsB;
        [HideInInspector] public VRCUrl[] urlsP;

        private const string LOGP = "[YouTubeRelay] ";
        private const string B64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        private const int TABLE_AB = 65536;
        private const int TABLE_P = 4096;
        private const float EXCHANGE_TIMEOUT = 25f;
        private const float LOOP_GUARD = 60f;
        private const float APPLY_WAIT_MAX = 20f;
        private const float APPLY_ABORT_AFTER = 3f;

        private string baseUrl = "";
        private bool tablesOk;

        private bool running;
        private float startedAt;
        private string ytUrl = "";
        private string ytId = "";
        private string expA0 = "";
        private string expB1 = "";
        private string expB2 = "";
        private string expA3 = "";
        private VRCUrl urlB2;
        private VRCUrl urlA3;
        private bool a0Ok;
        private bool b1Done;
        private bool b2Started;
        private bool b2Done;
        private bool a3Started;
        private VRCImageDownloader imageDownloader;

        private string lastId = "";
        private float lastAt = -1000f;

        private bool applying;
        private float applyUntil;
        private VRCUrl applyUrl;
        private string applyUrlStr = "";
        private string applyTitle = "";
        private string applyFromUrl = "";
        private string approvedUrlStr = "";
        private float applyStartedAt;
        private bool applyAborted;

        private string watchUrl = "";
        private float watchAt;

        public override void Start()
        {
            if (init) return;
            base.Start();
            baseUrl = NormalizeBase(relayBaseUrl);
            if (baseUrl.Length == 0 && urlsP != null && urlsP.Length > 0 && urlsP[0] != null)
            {
                string p0 = urlsP[0].Get();
                int cut = p0.IndexOf("/p/");
                if (cut > 0) baseUrl = p0.Substring(0, cut);
            }

            tablesOk = urlsA != null && urlsA.Length == TABLE_AB
                       && urlsB != null && urlsB.Length == TABLE_AB
                       && urlsP != null && urlsP.Length == TABLE_P
                       && baseUrl.Length > 0;
            if (!tablesOk) RLog("Link tables missing or wrong size: run Tools/ProTV YT-FIXER/Install. Relay disabled.");
            else RLog("Ready, relay " + baseUrl);
        }

        private void OnDestroy()
        {
            if (imageDownloader != null) imageDownloader.Dispose();
        }

        public override void _TvVideoPlayerError()
        {
            if (!enableRelay || !tablesOk || !hasTV) return;
            if (OUT_ERROR == VideoError.RateLimited) return;
            if (!IsTVOwner) return;

            string failed = CurrentTvUrl();
            if (failed.Length == 0) return;
            if (IsRelayUrl(failed)) return;
            string id = ParseYouTubeId(failed);
            if (id.Length == 0) return;
            if (running || applying)
            {
                RLog("Exchange already running, ignoring error for " + failed);
                return;
            }

            if (id == lastId && Time.realtimeSinceStartup - lastAt < LOOP_GUARD)
            {
                RLog("Already relayed " + id + " less than 60 s ago, not trying again.");
                return;
            }

            StartExchange(failed, id);
        }

        public override void _TvMediaChange()
        {
            watchUrl = "";
            if (!enableRelay || !tablesOk || !hasTV || silentFailSeconds <= 0f) return;
            string u = CurrentTvUrl();
            if (u.Length == 0 || IsRelayUrl(u) || ParseYouTubeId(u).Length == 0) return;
            watchUrl = u;
            watchAt = Time.realtimeSinceStartup;
            SendCustomEventDelayedSeconds(nameof(_SilentFailCheck), silentFailSeconds + 0.1f);
        }

        public override void _TvMediaReady()
        {
            base._TvMediaReady();
            watchUrl = "";
        }

        public void _SilentFailCheck()
        {
            if (watchUrl.Length == 0) return;
            if (Time.realtimeSinceStartup - watchAt < silentFailSeconds) return;
            string u = watchUrl;
            watchUrl = "";
            if (!enableRelay || !tablesOk || !hasTV || !IsTVOwner) return;
            if (running || applying) return;
            if (CurrentTvUrl() != u) return;
            string id = ParseYouTubeId(u);
            if (id.Length == 0) return;
            if (id == lastId && Time.realtimeSinceStartup - lastAt < LOOP_GUARD) return;
            RLog("No picture and no error " + silentFailSeconds + " s after loading " + u + ": using the relay.");
            StartExchange(u, id);
        }

        public override bool IsPreApprovedUrl(VRCUrl main, VRCUrl alt)
        {
            if (approvedUrlStr.Length == 0 || main == null) return false;
            return main.Get() == approvedUrlStr;
        }

        public void _RelayNow()
        {
            if (!hasTV)
            {
                SetStatus("Relay failed: no TV");
                return;
            }

            if (!tablesOk)
            {
                SetStatus("Relay failed: URL tables missing");
                return;
            }

            if (running || applying)
            {
                RLog("Exchange already running.");
                return;
            }

            string u = CurrentTvUrl();
            string id = ParseYouTubeId(u);
            if (id.Length == 0)
            {
                string m = tv.urlMain != null ? tv.urlMain.Get() : "";
                id = ParseYouTubeId(m);
                if (id.Length > 0) u = m;
            }

            if (id.Length == 0)
            {
                SetStatus("Relay: the TV's current link is not a YouTube link");
                return;
            }

            StartExchange(u, id);
        }

        private void StartExchange(string url, string id)
        {
            int v0 = B64.IndexOf(id[0]);
            int v1 = B64.IndexOf(id[1]);
            int v2 = B64.IndexOf(id[2]);
            int v3 = B64.IndexOf(id[3]);
            int v4 = B64.IndexOf(id[4]);
            int v5 = B64.IndexOf(id[5]);
            int v6 = B64.IndexOf(id[6]);
            int v7 = B64.IndexOf(id[7]);
            int v8 = B64.IndexOf(id[8]);
            int v9 = B64.IndexOf(id[9]);
            int v10 = B64.IndexOf(id[10]);
            if ((v10 & 3) != 0)
            {
                SetStatus("Relay: link not supported (" + id + ")");
                return;
            }

            int c0 = (v0 << 10) | (v1 << 4) | (v2 >> 2);
            int c1 = ((v2 & 3) << 14) | (v3 << 8) | (v4 << 2) | (v5 >> 4);
            int c2 = ((v5 & 15) << 12) | (v6 << 6) | v7;
            int c3 = (v8 << 10) | (v9 << 4) | (v10 >> 2);

            VRCUrl a0 = urlsA[c0];
            VRCUrl b1 = urlsB[c1];
            VRCUrl b2 = urlsB[c2];
            VRCUrl a3 = urlsA[c3];
            if (a0 == null || b1 == null || b2 == null || a3 == null)
            {
                SetStatus("Relay failed: URL table has empty entries");
                return;
            }

            running = true;
            startedAt = Time.realtimeSinceStartup;
            ytUrl = url;
            ytId = id;
            lastId = id;
            lastAt = startedAt;
            expA0 = a0.Get();
            expB1 = b1.Get();
            expB2 = b2.Get();
            expA3 = a3.Get();
            urlB2 = b2;
            urlA3 = a3;
            a0Ok = false;
            b1Done = false;
            b2Started = false;
            b2Done = false;
            a3Started = false;

            if (imageDownloader != null) imageDownloader.Dispose();
            imageDownloader = new VRCImageDownloader();

            SetStatus("YouTube is down in VRChat: switching to the relay...");
            RLog("Relaying " + id + " from " + url);

            VRCStringDownloader.LoadUrl(a0, (IUdonEventReceiver)this);
            imageDownloader.DownloadImage(b1, null, (IUdonEventReceiver)this, null);
            SendCustomEventDelayedSeconds(nameof(_RelayTimeoutCheck), EXCHANGE_TIMEOUT + 0.1f);
        }

        public void _RelayTimeoutCheck()
        {
            if (!running) return;
            if (Time.realtimeSinceStartup - startedAt < EXCHANGE_TIMEOUT) return;
            Fail("no answer after 25 s");
        }

        private void TryStartLast()
        {
            if (!running || a3Started) return;
            if (!a0Ok || !b2Done) return;
            a3Started = true;
            VRCStringDownloader.LoadUrl(urlA3, (IUdonEventReceiver)this);
        }

        private void Fail(string reason)
        {
            running = false;
            SetStatus("Relay failed: " + reason);
        }

        public override void OnImageLoadSuccess(IVRCImageDownload result)
        {
            OnImageDone(result.Url);
        }

        public override void OnImageLoadError(IVRCImageDownload result)
        {
            OnImageDone(result.Url);
        }

        private void OnImageDone(VRCUrl url)
        {
            if (!running) return;
            string u = url != null ? url.Get() : "";
            if (!b1Done)
            {
                if (u != expB1) return;
                b1Done = true;
                b2Started = true;
                imageDownloader.DownloadImage(urlB2, null, (IUdonEventReceiver)this, null);
                return;
            }

            if (b2Started && !b2Done && u == expB2)
            {
                b2Done = true;
                TryStartLast();
            }
        }

        public override void OnStringLoadSuccess(IVRCStringDownload result)
        {
            if (!running) return;
            string u = result.Url != null ? result.Url.Get() : "";
            string text = result.Result;
            if (text == null) text = "";
            text = text.Trim();

            if (!a0Ok)
            {
                if (u != expA0) return;
                if (text == "OK")
                {
                    a0Ok = true;
                    TryStartLast();
                }
                else if (text.StartsWith("ERR")) Fail(text.Length > 4 ? text.Substring(4) : "relay error");
                else Fail("unexpected answer");
                return;
            }

            if (!a3Started || u != expA3) return;
            if (text.StartsWith("SLOT "))
            {
                int n;
                if (int.TryParse(text.Substring(5).Trim(), out n) && n >= 0 && n < TABLE_P && urlsP[n] != null)
                {
                    running = false;
                    BeginApply(urlsP[n]);
                }
                else Fail("bad slot");
            }
            else if (text.StartsWith("ERR")) Fail(text.Length > 4 ? text.Substring(4) : "relay error");
            else Fail("unexpected answer");
        }

        public override void OnStringLoadError(IVRCStringDownload result)
        {
            if (!running) return;
            string u = result.Url != null ? result.Url.Get() : "";
            bool mine = (!a0Ok && u == expA0) || (a3Started && u == expA3);
            if (!mine) return;
            Fail("could not reach the relay (" + result.Error + ")");
        }

        private void BeginApply(VRCUrl url)
        {
            applying = true;
            applyStartedAt = Time.realtimeSinceStartup;
            applyAborted = false;
            applyUntil = applyStartedAt + APPLY_WAIT_MAX;
            applyUrl = url;
            applyUrlStr = url.Get();
            applyTitle = ytUrl;
            applyFromUrl = ytUrl;
            approvedUrlStr = applyUrlStr;
            RLog("Relay answered for " + ytId + ": " + applyUrlStr);
            _ApplyRelay();
        }

        public void _ApplyRelay()
        {
            if (!applying) return;
            string main = tv.urlMain != null ? tv.urlMain.Get() : "";
            string cur = CurrentTvUrl();
            if (!applyAborted && main != applyFromUrl && cur != applyFromUrl)
            {
                applying = false;
                approvedUrlStr = "";
                SetStatus("Relay: the TV changed media meanwhile, not switching.");
                return;
            }

            if (tv.loading)
            {
                if (!applyAborted && Time.realtimeSinceStartup - applyStartedAt >= APPLY_ABORT_AFTER)
                {
                    applyAborted = true;
                    RLog("The TV is still waiting on the YouTube link: stopping that load.");
                    tv._Stop();
                    SendCustomEventDelayedSeconds(nameof(_ApplyRelay), 0.25f);
                    return;
                }

                if (Time.realtimeSinceStartup > applyUntil)
                {
                    applying = false;
                    approvedUrlStr = "";
                    SetStatus("Relay failed: the TV stayed busy");
                    return;
                }

                SendCustomEventDelayedSeconds(nameof(_ApplyRelay), 0.5f);
                return;
            }

            applying = false;
            SetStatus("Relay: playing " + ytId);
            tv.ChangeMedia(applyUrl, EMPTYURL, applyTitle, null, this);
            SendCustomEventDelayedSeconds(nameof(_ClearApproval), 30f);
        }

        public void _ClearApproval()
        {
            if (!applying) approvedUrlStr = "";
        }

        private string CurrentTvUrl()
        {
            if (!hasTV) return "";
            string u = tv.url != null ? tv.url.Get() : "";
            if (u == null || u.Length == 0) u = tv.urlMain != null ? tv.urlMain.Get() : "";
            if (u == null) u = "";
            return u.Trim();
        }

        private bool IsRelayUrl(string u)
        {
            if (baseUrl.Length == 0) return false;
            return u.StartsWith(baseUrl);
        }

        private string NormalizeBase(string b)
        {
            if (b == null) return "";
            b = b.Trim();
            while (b.Length > 0 && b.EndsWith("/")) b = b.Substring(0, b.Length - 1);
            return b;
        }

        private void SetStatus(string msg)
        {
            RLog(msg);
            if (statusText != null) statusText.text = msg;
        }

        private void RLog(string msg)
        {
            UnityEngine.Debug.Log(LOGP + msg);
        }

        public string ParseYouTubeId(string url)
        {
            if (url == null) return "";
            string s = url.Trim();
            if (s.Length == 0) return "";

            string rest = s;
            int scheme = s.IndexOf("://");
            if (scheme >= 0) rest = s.Substring(scheme + 3);

            int hostEnd = rest.Length;
            int k = rest.IndexOf('/');
            if (k >= 0 && k < hostEnd) hostEnd = k;
            k = rest.IndexOf('?');
            if (k >= 0 && k < hostEnd) hostEnd = k;
            k = rest.IndexOf('#');
            if (k >= 0 && k < hostEnd) hostEnd = k;
            string host = rest.Substring(0, hostEnd).ToLower();
            string tail = rest.Substring(hostEnd);
            int at = host.LastIndexOf('@');
            if (at >= 0) host = host.Substring(at + 1);
            int colon = host.IndexOf(':');
            if (colon >= 0) host = host.Substring(0, colon);
            while (host.EndsWith(".")) host = host.Substring(0, host.Length - 1);

            bool shortHost = host == "youtu.be" || host == "www.youtu.be";
            bool ytHost = host == "youtube.com" || host.EndsWith(".youtube.com")
                          || host == "youtube-nocookie.com" || host.EndsWith(".youtube-nocookie.com");
            if (!shortHost && !ytHost) return "";

            string path = tail;
            string query = "";
            int q = tail.IndexOf('?');
            int h = tail.IndexOf('#');
            if (q >= 0 && (h < 0 || q < h))
            {
                path = tail.Substring(0, q);
                query = h > q ? tail.Substring(q + 1, h - q - 1) : tail.Substring(q + 1);
            }
            else if (h >= 0) path = tail.Substring(0, h);

            if (shortHost) return ValidId(FirstSegment(path, 1));

            string lp = path.ToLower();
            if (lp == "/watch" || lp == "/watch/") return ValidId(QueryValue(query, "v"));
            if (lp.StartsWith("/shorts/")) return ValidId(FirstSegment(path, 8));
            if (lp.StartsWith("/embed/")) return ValidId(FirstSegment(path, 7));
            if (lp.StartsWith("/live/")) return ValidId(FirstSegment(path, 6));
            if (lp.StartsWith("/v/")) return ValidId(FirstSegment(path, 3));
            return "";
        }

        private string FirstSegment(string path, int from)
        {
            if (path.Length <= from) return "";
            string seg = path.Substring(from);
            int slash = seg.IndexOf('/');
            if (slash >= 0) seg = seg.Substring(0, slash);
            return seg;
        }

        private string QueryValue(string query, string key)
        {
            string prefix = key + "=";
            int pos = 0;
            while (pos <= query.Length)
            {
                int amp = query.IndexOf('&', pos);
                if (amp < 0) amp = query.Length;
                string part = query.Substring(pos, amp - pos);
                if (part.StartsWith(prefix)) return part.Substring(prefix.Length);
                pos = amp + 1;
            }

            return "";
        }

        private string ValidId(string id)
        {
            if (id == null || id.Length != 11) return "";
            for (int i = 0; i < 11; i++)
                if (B64.IndexOf(id[i]) < 0) return "";
            return id;
        }
    }
}
