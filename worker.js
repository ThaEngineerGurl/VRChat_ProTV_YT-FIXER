import { DurableObject } from "cloudflare:workers";

const NUM_SLOTS = 4096;
const EXCHANGE_TTL = 30;
const A2_WAIT = 3.0;
const MERGE_WINDOW = 12;
const FAIL_TTL = 60;
const MAX_OK_TTL = 5 * 3600;
const EXPIRY_MARGIN = 20 * 60;
const MAX_CHUNKS_PER_MINUTE = 60;
const MAX_LOOKUPS_PER_MINUTE = 30;

const YT_CLIENT = { clientName: "VISIONOS", clientVersion: "1.02", deviceMake: "Apple", deviceModel: "RealityDevice17,1", userAgent: "Mozilla/5.0 (Macintosh; Intel Mac OS X 15_7_3) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15", osName: "visionOS", osVersion: "26.5.23O471", hl: "en", timeZone: "UTC", utcOffsetMinutes: 0 };
const YT_CLIENT_ID = "101";

const PNG = new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0, 31, 21, 196, 137, 0, 0, 0, 11, 73, 68, 65, 84, 120, 156, 99, 96, 0, 2, 0, 0, 5, 0, 1, 122, 94, 171, 63, 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130]);

const B64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

export function chunksToId(c0, c1, c2, c3) {
  const b = [c0 >> 8, c0 & 255, c1 >> 8, c1 & 255, c2 >> 8, c2 & 255, c3 >> 8, c3 & 255];
  let s = "";
  for (let i = 0; i < 6; i += 3) {
    const n = (b[i] << 16) | (b[i + 1] << 8) | b[i + 2];
    s += B64[(n >> 18) & 63] + B64[(n >> 12) & 63] + B64[(n >> 6) & 63] + B64[n & 63];
  }
  const n = (b[6] << 8) | b[7];
  return s + B64[(n >> 10) & 63] + B64[(n >> 4) & 63] + B64[(n << 2) & 63];
}

export function idToChunks(id) {
  const v = [];
  for (let i = 0; i < 11; i++) v.push(B64.indexOf(id[i]));
  return [(v[0] << 10) | (v[1] << 4) | (v[2] >> 2), ((v[2] & 3) << 14) | (v[3] << 8) | (v[4] << 2) | (v[5] >> 4), ((v[5] & 15) << 12) | (v[6] << 6) | v[7], (v[8] << 10) | (v[9] << 4) | (v[10] >> 2)];
}

function now() { return Date.now() / 1000; }
function sleep(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }

function pathValue(u, key) {
  const m = u.match(new RegExp("/" + key + "/([^/]+)"));
  return m ? decodeURIComponent(m[1]) : null;
}

export function filterMaster(text) {
  const lines = text.split("\n");
  const media = {};
  const variants = [];
  for (let i = 0; i < lines.length; i++) {
    const l = lines[i].trim();
    if (l.startsWith("#EXT-X-MEDIA:") && /TYPE=AUDIO/.test(l)) {
      const g = (l.match(/GROUP-ID="([^"]+)"/) || [])[1];
      if (g && !media[g]) media[g] = l;
    } else if (l.startsWith("#EXT-X-STREAM-INF:")) {
      const uri = (lines[i + 1] || "").trim();
      const codecs = (l.match(/CODECS="([^"]+)"/) || [])[1] || "";
      const res = (l.match(/RESOLUTION=(\d+)x(\d+)/) || []);
      if (!uri || uri[0] === "#" || !/avc1/.test(codecs) || !res.length) continue;
      const h = Number(res[2]);
      if (h > 1080) continue;
      variants.push({ line: l, uri: uri, w: Number(res[1]), h: h, bw: Number((l.match(/BANDWIDTH=(\d+)/) || [])[1] || 0), group: (l.match(/AUDIO="([^"]+)"/) || [])[1] || null, codecs: codecs });
    }
  }
  const byH = {};
  for (const v of variants) if (!byH[v.h] || v.bw > byH[v.h].bw) byH[v.h] = v;
  const keep = Object.keys(byH).map(Number).sort(function (a, b) { return a - b; }).map(function (h) { return byH[h]; });
  if (!keep.length) return null;
  const out = ["#EXTM3U", "#EXT-X-INDEPENDENT-SEGMENTS"];
  const groups = {};
  for (const v of keep) if (v.group && media[v.group] && !groups[v.group]) { groups[v.group] = 1; out.push(media[v.group]); }
  for (const v of keep) { out.push(v.line); out.push(v.uri); }
  const best = keep[keep.length - 1];
  return { body: out.join("\n") + "\n", best: { w: best.w, h: best.h, bw: best.bw, codecs: best.codecs }, sizes: keep.map(function (v) { return v.h; }) };
}

async function lookup(videoId) {
  const ua = YT_CLIENT.userAgent;
  let r = await fetch("https://www.youtube.com/sw.js_data", { headers: { "user-agent": ua } });
  const vm = (await r.text()).match(/"(Cg[A-Za-z0-9_%-]{20,})"/);
  const visitor = vm ? decodeURIComponent(vm[1]) : null;
  const client = Object.assign({}, YT_CLIENT);
  const headers = { "content-type": "application/json", "x-youtube-client-name": YT_CLIENT_ID, "x-youtube-client-version": YT_CLIENT.clientVersion, "origin": "https://www.youtube.com", "user-agent": ua };
  if (visitor) { client.visitorData = visitor; headers["x-goog-visitor-id"] = visitor; }
  r = await fetch("https://www.youtube.com/youtubei/v1/player?prettyPrint=false", { method: "POST", headers: headers, body: JSON.stringify({ context: { client: client }, videoId: videoId, playbackContext: { contentPlaybackContext: { html5Preference: "HTML5_PREF_WANTS" } }, contentCheckOk: true, racyCheckOk: true }) });
  let j;
  try { j = JSON.parse(await r.text()); } catch (e) { return { ok: false, err: "youtube answered http " + r.status }; }
  const ps = j.playabilityStatus || {};
  if (ps.status !== "OK") {
    const reason = String(ps.reason || ps.status || "no answer");
    if (ps.status === "LOGIN_REQUIRED" && /bot/i.test(reason)) return { ok: false, err: "youtube refused this lookup (bot check)" };
    return { ok: false, err: "youtube: " + reason.replace(/[^\x20-\x7e]/g, "'").slice(0, 80) };
  }
  const m = j.streamingData && j.streamingData.hlsManifestUrl;
  if (!m || j.videoDetails && j.videoDetails.videoId !== videoId) return { ok: false, err: "youtube gave no playlist for this video" };
  r = await fetch(m, { headers: { "user-agent": ua } });
  if (r.status !== 200) return { ok: false, err: "youtube playlist http " + r.status };
  const f = filterMaster(await r.text());
  if (!f) return { ok: false, err: "no H.264 stream in youtube's playlist" };
  const exp = Number(pathValue(m, "expire")) || 0;
  let ttl = MAX_OK_TTL;
  if (exp) ttl = Math.min(ttl, exp - now() - EXPIRY_MARGIN);
  return { ok: true, body: f.body, best: f.best, sizes: f.sizes, ttl: Math.max(60, ttl), live: !!(j.videoDetails && j.videoDetails.isLive) };
}

const MUX_MAX_HEIGHT = 720;
const MAX_MUX_SEGMENTS = 6000;
const muxCache = new Map();

export function pickMux(body) {
  const lines = body.split("\n");
  const media = {};
  let best = null, lowest = null;
  for (let i = 0; i < lines.length; i++) {
    const l = lines[i];
    if (l.startsWith("#EXT-X-MEDIA:")) media[(l.match(/GROUP-ID="([^"]+)"/) || [])[1]] = (l.match(/URI="([^"]+)"/) || [])[1];
    else if (l.startsWith("#EXT-X-STREAM-INF:")) {
      const h = Number((l.match(/RESOLUTION=\d+x(\d+)/) || [])[1] || 0);
      const v = { uri: lines[i + 1], group: (l.match(/AUDIO="([^"]+)"/) || [])[1] || null, h: h, w: Number((l.match(/RESOLUTION=(\d+)x/) || [])[1] || 0), bw: Number((l.match(/BANDWIDTH=(\d+)/) || [])[1] || 0), codecs: (l.match(/CODECS="([^"]+)"/) || [])[1] || "" };
      if (h <= MUX_MAX_HEIGHT && (!best || h > best.h)) best = v;
      if (!lowest || h < lowest.h) lowest = v;
    }
  }
  const v = best || lowest;
  if (!v || !v.group || !media[v.group]) return null;
  return { v: v.uri, a: media[v.group], h: v.h, w: v.w, bw: v.bw, codecs: v.codecs };
}

function parseMedia(text, base) {
  const durs = [], urls = [];
  let d = null;
  for (const raw of text.split("\n")) {
    const l = raw.trim();
    if (l.startsWith("#EXTINF:")) d = l.slice(8).split(",")[0];
    else if (l && l[0] !== "#") { urls.push(l.indexOf("://") > 0 ? l : new URL(l, base).toString()); durs.push(d || "0"); d = null; }
  }
  return { durs: durs, urls: urls, target: (text.match(/#EXT-X-TARGETDURATION:(\d+)/) || [])[1] || "10", ended: text.indexOf("#EXT-X-ENDLIST") >= 0 };
}

function squeeze(urls) {
  const a = urls[0], b = urls[urls.length > 1 ? 1 : 0];
  let pl = 0;
  while (pl < a.length && pl < b.length && a[pl] === b[pl]) pl++;
  let sl = 0;
  while (sl < a.length - pl && sl < b.length - pl && a[a.length - 1 - sl] === b[b.length - 1 - sl]) sl++;
  let pre = a.slice(0, pl), suf = sl ? a.slice(a.length - sl) : "";
  for (const u of urls) {
    while (pre.length && !u.startsWith(pre)) pre = pre.slice(0, -1);
    while (suf.length && !(u.endsWith(suf) && u.length >= pre.length + suf.length)) suf = suf.slice(1);
  }
  return { p: pre, s: suf, m: urls.map(function (u) { return u.slice(pre.length, u.length - suf.length); }) };
}

async function buildMux(pick, expires) {
  const ua = YT_CLIENT.userAgent;
  const rs = await Promise.all([fetch(pick.v, { headers: { "user-agent": ua } }), fetch(pick.a, { headers: { "user-agent": ua } })]);
  if (rs[0].status !== 200 || rs[1].status !== 200) return null;
  const v = parseMedia(await rs[0].text(), pick.v), a = parseMedia(await rs[1].text(), pick.a);
  if (!v.ended || !v.urls.length || v.urls.length !== a.urls.length || v.urls.length > MAX_MUX_SEGMENTS) return null;
  return { dur: v.durs, target: v.target, v: squeeze(v.urls), a: squeeze(a.urls), expires: expires };
}

const CRC_TABLE = (function () {
  const t = new Uint32Array(256);
  for (let i = 0; i < 256; i++) {
    let c = i << 24;
    for (let k = 0; k < 8; k++) c = (c & 0x80000000) ? ((c << 1) ^ 0x04c11db7) : (c << 1);
    t[i] = c >>> 0;
  }
  return t;
})();

function crc32mpeg(b, from, to) {
  let c = 0xffffffff;
  for (let i = from; i < to; i++) c = ((c << 8) ^ CRC_TABLE[((c >>> 24) ^ b[i]) & 255]) >>> 0;
  return c;
}

const AAC_RATES = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

export function muxSegment(v, a) {
  if (v.length < 376 || v[0] !== 0x47 || v.length % 188 !== 0) return null;
  let pmtPid = -1, pmtAt = [], vPid = -1, firstPts = null;
  let sec = null;
  for (let o = 0; o + 188 <= v.length; o += 188) {
    if (v[o] !== 0x47) return null;
    const pid = ((v[o + 1] & 0x1f) << 8) | v[o + 2];
    const pusi = (v[o + 1] & 0x40) !== 0;
    if (!pusi) continue;
    const afc = (v[o + 3] >> 4) & 3;
    if (!(afc & 1)) continue;
    let p = o + 4;
    if (afc & 2) p += 1 + v[p];
    if (pid === 0 && pmtPid < 0) {
      p += 1 + v[p];
      const len = ((v[p + 1] & 0x0f) << 8) | v[p + 2];
      for (let q = p + 8; q + 4 <= p + 3 + len - 4; q += 4) {
        if (((v[q] << 8) | v[q + 1]) !== 0) { pmtPid = ((v[q + 2] & 0x1f) << 8) | v[q + 3]; break; }
      }
    } else if (pid === pmtPid) {
      pmtAt.push(o);
      if (!sec) {
        p += 1 + v[p];
        const len = ((v[p + 1] & 0x0f) << 8) | v[p + 2];
        if (p + 3 + len > o + 188) return null;
        sec = v.slice(p, p + 3 + len);
        const info = ((sec[10] & 0x0f) << 8) | sec[11];
        for (let q = 12 + info; q + 5 <= sec.length - 4;) {
          const st = sec[q], ep = ((sec[q + 1] & 0x1f) << 8) | sec[q + 2];
          if (vPid < 0 && (st === 0x1b || st === 0x24 || st === 0x02)) vPid = ep;
          q += 5 + (((sec[q + 3] & 0x0f) << 8) | sec[q + 4]);
        }
      }
    } else if (pid === vPid && firstPts === null && v[p] === 0 && v[p + 1] === 0 && v[p + 2] === 1 && (v[p + 7] & 0x80)) {
      const q = p + 9;
      firstPts = (v[q] & 0x0e) * 536870912 + (v[q + 1] << 22) + ((v[q + 2] & 0xfe) << 14) + (v[q + 3] << 7) + (v[q + 4] >> 1);
    }
  }
  if (pmtPid < 0 || !sec || vPid < 0 || !pmtAt.length) return null;
  let aPid = 0x101;
  while (aPid === vPid || aPid === pmtPid) aPid++;

  let p = 0, pts = null;
  while (p + 10 <= a.length && a[p] === 0x49 && a[p + 1] === 0x44 && a[p + 2] === 0x33) {
    const size = ((a[p + 6] & 0x7f) << 21) | ((a[p + 7] & 0x7f) << 14) | ((a[p + 8] & 0x7f) << 7) | (a[p + 9] & 0x7f);
    const end = Math.min(a.length, p + 10 + size);
    for (let i = p + 10; pts === null && i + 53 <= end; i++) {
      if (a[i] === 0x63 && a[i + 1] === 0x6f && a[i + 2] === 0x6d && a[i + 3] === 0x2e && a[i + 4] === 0x61 && a[i + 43] === 0x70 && a[i + 44] === 0) {
        const k = i + 45;
        pts = (a[k + 3] & 1) * 4294967296 + a[k + 4] * 16777216 + (a[k + 5] << 16) + (a[k + 6] << 8) + a[k + 7];
      }
    }
    p = end;
  }
  if (pts === null) pts = firstPts === null ? 0 : firstPts;
  const frames = [];
  let rate = 0;
  while (p + 7 <= a.length) {
    if (a[p] !== 0xff || (a[p + 1] & 0xf6) !== 0xf0) return null;
    const len = ((a[p + 3] & 3) << 11) | (a[p + 4] << 3) | (a[p + 5] >> 5);
    if (len < 7 || p + len > a.length) break;
    if (!rate) rate = AAC_RATES[(a[p + 2] >> 2) & 15] || 0;
    frames.push(p);
    p += len;
  }
  if (!frames.length || !rate) return null;
  frames.push(p);
  const nFrames = frames.length - 1;

  const PER = 6;
  let packets = 0;
  for (let f = 0; f < nFrames; f += PER) packets += Math.ceil((14 + frames[Math.min(nFrames, f + PER)] - frames[f]) / 184);
  const out = new Uint8Array(v.length + packets * 188);
  out.set(v, 0);

  const ns = new Uint8Array(sec.length + 5);
  ns.set(sec.subarray(0, sec.length - 4), 0);
  const nl = (((sec[1] & 0x0f) << 8) | sec[2]) + 5;
  ns[1] = (sec[1] & 0xf0) | (nl >> 8);
  ns[2] = nl & 255;
  let q = sec.length - 4;
  ns[q++] = 0x0f; ns[q++] = 0xe0 | (aPid >> 8); ns[q++] = aPid & 255; ns[q++] = 0xf0; ns[q++] = 0x00;
  const crc = crc32mpeg(ns, 0, q);
  ns[q++] = crc >>> 24; ns[q++] = (crc >>> 16) & 255; ns[q++] = (crc >>> 8) & 255; ns[q++] = crc & 255;
  if (ns.length > 183) return null;
  for (const o of pmtAt) {
    out[o + 1] = 0x40 | (pmtPid >> 8); out[o + 2] = pmtPid & 255; out[o + 3] = 0x10 | (v[o + 3] & 0x0f);
    out[o + 4] = 0;
    out.set(ns, o + 5);
    out.fill(0xff, o + 5 + ns.length, o + 188);
  }

  let w = v.length, cc = 0;
  const hdr = new Uint8Array(14);
  hdr[2] = 1; hdr[3] = 0xc0; hdr[6] = 0x80; hdr[7] = 0x80; hdr[8] = 5;
  for (let f = 0; f < nFrames; f += PER) {
    const from = frames[f], to = frames[Math.min(nFrames, f + PER)];
    const t = (pts + Math.round(f * 1024 * 90000 / rate)) % 8589934592;
    const hi = Math.floor(t / 1073741824) & 7, mid = Math.floor(t / 32768) & 0x7fff, lo = t % 32768;
    const plen = to - from + 8;
    hdr[4] = plen >> 8; hdr[5] = plen & 255;
    hdr[9] = 0x21 | (hi << 1); hdr[10] = mid >> 7; hdr[11] = ((mid & 0x7f) << 1) | 1; hdr[12] = lo >> 7; hdr[13] = ((lo & 0x7f) << 1) | 1;
    let left = 14 + to - from, src = from, first = true;
    while (left > 0) {
      out[w] = 0x47; out[w + 1] = (first ? 0x40 : 0) | (aPid >> 8); out[w + 2] = aPid & 255;
      let room = 184, at = w + 4;
      if (left < 184) {
        const al = 183 - left;
        out[w + 3] = 0x30 | cc;
        out[at++] = al;
        if (al > 0) { out[at++] = 0; out.fill(0xff, at, at + al - 1); at += al - 1; }
        room = left;
      } else out[w + 3] = 0x10 | cc;
      cc = (cc + 1) & 15;
      if (first) { out.set(hdr, at); at += 14; room -= 14; left -= 14; first = false; }
      out.set(a.subarray(src, src + room), at);
      src += room; left -= room; w += 188;
    }
  }
  return out;
}

export class RelayState extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this.st = ctx.storage;
    this.claims = new Map();
    this.lastPrune = 0;
    this.rate = new Map();
    this.lookups = [0, 0];
    this.counters = { exchanges: 0, merged: 0, lookupsOk: 0, lookupsRefused: 0, lookupsFailed: 0, plays: 0, since: now() };
  }

  allowChunk(k) {
    const t = now();
    if (this.rate.size > 5000) this.rate.clear();
    const r = this.rate.get(k);
    if (!r || t - r[0] >= 60) { this.rate.set(k, [t, 1]); return true; }
    r[1]++;
    return r[1] <= MAX_CHUNKS_PER_MINUTE;
  }

  async exGet(k, t) {
    if (t - this.lastPrune > 5) {
      this.lastPrune = t;
      const all = await this.st.list({ prefix: "ex:" });
      for (const [key, e] of all) if (t - e.t > EXCHANGE_TTL) await this.st.delete(key);
    }
    let e = await this.st.get("ex:" + k);
    if (!e || t - e.t > EXCHANGE_TTL) { e = { t: t, a: [], b: [] }; await this.st.put("ex:" + k, e); }
    return e;
  }

  async chunkB(k, val) {
    if (!this.allowChunk(k)) return false;
    const e = await this.exGet(k, now());
    if (e.b.length >= 2) { await this.st.delete("ex:" + k); return false; }
    e.b.push(val);
    await this.st.put("ex:" + k, e);
    return true;
  }

  async chunkA(k, val) {
    if (!this.allowChunk(k)) return "ERR rate";
    let e = await this.exGet(k, now());
    if (e.a.length === 0) { e.a.push(val); await this.st.put("ex:" + k, e); return "OK"; }
    if (e.a.length >= 2) { await this.st.delete("ex:" + k); return "ERR restart"; }
    e.a.push(val);
    await this.st.put("ex:" + k, e);
    const started = e.t;
    const a = e.a;
    const deadline = Date.now() + A2_WAIT * 1000;
    let ours = true;
    for (;;) {
      const cur = await this.st.get("ex:" + k);
      if (!cur || cur.t !== started) { ours = false; break; }
      e = cur;
      if (e.b.length >= 2 || Date.now() >= deadline) break;
      await sleep(120);
    }
    if (ours) await this.st.delete("ex:" + k);
    let b = e.b;
    let merged = false;
    if (ours && a.length === 2 && b.length === 0) {
      const t = now();
      const all = await this.st.list({ prefix: "ex:" });
      const cands = [];
      for (const [key, o] of all) if (key !== "ex:" + k && t - o.t <= EXCHANGE_TTL && Math.abs(o.t - started) <= MERGE_WINDOW && o.b.length === 2 && o.a.length === 0) cands.push([key, o]);
      if (cands.length === 1) { b = cands[0][1].b; await this.st.delete(cands[0][0]); merged = true; }
    }
    if (b.length < 2 || a.length !== 2) return "ERR incomplete";
    const vid = chunksToId(a[0], b[0], b[1], a[1]);
    const slot = await this.assign(vid);
    this.counters.exchanges++;
    if (merged) this.counters.merged++;
    return "SLOT " + slot;
  }

  async assign(vid) {
    const t = now();
    const have = await this.st.get("vid:" + vid);
    if (have !== undefined) { await this.st.put("slot:" + have, { vid: vid, used: t }); return have; }
    const meta = (await this.st.get("meta")) || { count: 0, next: 0 };
    let slot;
    if (meta.count < NUM_SLOTS) {
      slot = meta.next % NUM_SLOTS;
      while ((await this.st.get("slot:" + slot)) !== undefined) slot = (slot + 1) % NUM_SLOTS;
      meta.count++;
      meta.next = (slot + 1) % NUM_SLOTS;
    } else {
      const all = await this.st.list({ prefix: "slot:" });
      let oldKey = null, old = null;
      for (const [key, s] of all) if (!old || s.used < old.used) { old = s; oldKey = key; }
      slot = Number(oldKey.slice(5));
      await this.st.delete("vid:" + old.vid);
      await this.st.delete("res:" + old.vid);
      await this.st.delete("mux:" + old.vid);
    }
    await this.st.put("slot:" + slot, { vid: vid, used: t });
    await this.st.put("vid:" + vid, slot);
    await this.st.put("meta", meta);
    return slot;
  }

  async begin(slot) {
    const s = await this.st.get("slot:" + slot);
    if (!s) return { status: "none" };
    this.counters.plays++;
    const t = now();
    const have = await this.st.get("res:" + s.vid);
    if (have && have.expires > t) return { status: "cached", rec: have, vid: s.vid };
    const c = this.claims.get(s.vid);
    if (c && t - c < 8) return { status: "wait", vid: s.vid };
    if (t - this.lookups[0] >= 60) this.lookups = [t, 0];
    if (++this.lookups[1] > MAX_LOOKUPS_PER_MINUTE) return { status: "cached", rec: { ok: false, err: "too many lookups, try again in a minute" } };
    if (this.claims.size > 2000) this.claims.clear();
    this.claims.set(s.vid, t);
    return { status: "go", vid: s.vid };
  }

  async peek(vid) {
    const have = await this.st.get("res:" + vid);
    return have && have.expires > now() ? have : null;
  }

  async store(vid, r) {
    const rec = r.ok ? { ok: true, body: r.body, best: r.best, sizes: r.sizes, live: r.live, expires: now() + r.ttl } : { ok: false, err: r.err, expires: now() + FAIL_TTL };
    if (r.ok) this.counters.lookupsOk++; else if (/bot check/.test(r.err)) this.counters.lookupsRefused++; else this.counters.lookupsFailed++;
    await this.st.put("res:" + vid, rec);
    this.claims.delete(vid);
    return rec;
  }

  async getMux(vid) {
    const m = await this.st.get("mux:" + vid);
    return m && m.expires > now() ? m : null;
  }

  async putMux(vid, m) { await this.st.put("mux:" + vid, m); }

  async salt() {
    let s = await this.st.get("salt");
    if (!s) {
      const b = crypto.getRandomValues(new Uint8Array(16));
      s = "";
      for (let i = 0; i < b.length; i++) s += (b[i] < 16 ? "0" : "") + b[i].toString(16);
      await this.st.put("salt", s);
    }
    return s;
  }

  async health() {
    const meta = (await this.st.get("meta")) || { count: 0 };
    const c = this.counters;
    return "protv youtube relay (cloudflare)\nslots: " + meta.count + " of " + NUM_SLOTS + "\nexchanges: " + c.exchanges + " (merged " + c.merged + ")\nlookups ok: " + c.lookupsOk + "\nlookups refused by youtube: " + c.lookupsRefused + "\nlookups failed: " + c.lookupsFailed + "\nplaylist requests: " + c.plays + "\ncounting for: " + Math.round(now() - c.since) + " s\n";
  }
}

function text(status, body, extra) {
  const h = { "content-type": "text/plain; charset=utf-8", "cache-control": "no-store", "access-control-allow-origin": "*" };
  if (extra) for (const n in extra) h[n] = extra[n];
  return new Response(body + "\n", { status: status, headers: h });
}

function png(status) {
  return new Response(PNG, { status: status, headers: { "content-type": "image/png", "cache-control": "no-store", "access-control-allow-origin": "*" } });
}

function playlist(body) {
  return new Response(body, { status: 200, headers: { "content-type": "application/vnd.apple.mpegurl", "cache-control": "no-store", "access-control-allow-origin": "*" } });
}

let autoSalt = null;

async function callerKey(request, env, stub) {
  let salt = env && env.SALT;
  if (!salt) {
    if (!autoSalt) autoSalt = await stub.salt();
    salt = autoSalt;
  }
  let ip = request.headers.get("cf-connecting-ip") || "unknown";
  if (ip.indexOf(":") >= 0) ip = ip.split(":").slice(0, 4).join(":");
  const d = new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(salt + "|" + ip)));
  let s = "";
  for (let i = 0; i < 12; i++) s += (d[i] < 16 ? "0" : "") + d[i].toString(16);
  return s;
}

function fromRec(rec, vid) {
  return rec.ok ? { ok: true, body: rec.body, best: rec.best, vid: vid, expires: rec.expires } : { ok: false, status: 502, err: rec.err };
}

async function getMux(stub, vid, body, expires) {
  let m = muxCache.get(vid);
  if (m && m.expires > now()) return m;
  m = await stub.getMux(vid);
  if (!m && body) {
    const pick = pickMux(body);
    if (!pick) return null;
    m = await buildMux(pick, expires);
    if (m) await stub.putMux(vid, m);
  }
  if (m) { if (muxCache.size > 200) muxCache.clear(); muxCache.set(vid, m); }
  return m;
}

async function getPlaylist(stub, slot) {
  const b = await stub.begin(slot);
  if (b.status === "none") return { ok: false, status: 404, err: "no such slot" };
  if (b.status === "cached") return fromRec(b.rec, b.vid);
  if (b.status === "go") {
    let r;
    try { r = await lookup(b.vid); } catch (e) { r = { ok: false, err: "lookup failed" }; }
    return fromRec(await stub.store(b.vid, r), b.vid);
  }
  for (let i = 0; i < 12; i++) {
    await sleep(400);
    const rec = await stub.peek(b.vid);
    if (rec) return fromRec(rec, b.vid);
  }
  return { ok: false, status: 503, err: "lookup in progress, try again" };
}

function isDownloader(request) {
  return request.headers.get("sec-fetch-mode") === "navigate" && (request.headers.get("accept") || "").indexOf("text/html") >= 0;
}

export default {
  async fetch(request, env, ctx) {
    const url = new URL(request.url);
    const path = url.pathname;
    if (request.method === "OPTIONS") return new Response(null, { status: 204, headers: { "access-control-allow-origin": "*", "access-control-allow-methods": "GET, HEAD, OPTIONS" } });
    if (request.method !== "GET" && request.method !== "HEAD") return text(405, "method not allowed");
    if (path === "/") return text(200, "ProTV YT-FIXER by DjayLSD");
    const stub = env.RELAY.get(env.RELAY.idFromName("main"));
    if (path === "/health") return text(200, (await stub.health()).trimEnd());

    let m = path.match(/^\/([ab])\/([0-9a-f]{4})$/);
    if (m) {
      const k = await callerKey(request, env, stub);
      const val = parseInt(m[2], 16);
      if (m[1] === "b") { await stub.chunkB(k, val); return png(200); }
      const answer = await stub.chunkA(k, val);
      if (answer.startsWith("SLOT ")) {
        let r;
        try { r = await getPlaylist(stub, Number(answer.slice(5))); } catch (e) { r = { ok: false, err: "lookup failed" }; }
        if (!r.ok) return text(200, "ERR " + r.err);
      }
      return text(200, answer);
    }
    if (/^\/[ab]\//.test(path)) return path[1] === "b" ? png(400) : text(400, "ERR bad chunk");

    m = path.match(/^\/([pqm])\/(0|[1-9][0-9]{0,3})\.(m3u8|mp4)$/);
    if (m && Number(m[2]) < NUM_SLOTS) {
      const r = await getPlaylist(stub, Number(m[2]));
      if (!r.ok) return text(r.status, "ERR " + r.err, r.status !== 404 ? { "retry-after": "60" } : null);
      const pick = pickMux(r.body);
      if (m[1] === "p" && isDownloader(request)) {
        const b = pick || r.best;
        return playlist("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=" + (b.bw || 1000000) + ",CODECS=\"" + b.codecs + "\",RESOLUTION=" + b.w + "x" + b.h + "\n" + url.origin + "/" + (pick ? "m" : "q") + "/" + m[2] + ".m3u8\n");
      }
      if (m[1] === "m" && pick) {
        const mx = await getMux(stub, r.vid, r.body, r.expires);
        if (!mx) return text(502, "ERR could not prepare the joined stream", { "retry-after": "60" });
        const out = ["#EXTM3U", "#EXT-X-VERSION:3", "#EXT-X-PLAYLIST-TYPE:VOD", "#EXT-X-TARGETDURATION:" + mx.target, "#EXT-X-MEDIA-SEQUENCE:0"];
        for (let i = 0; i < mx.dur.length; i++) { out.push("#EXTINF:" + mx.dur[i] + ","); out.push(url.origin + "/s/" + r.vid + "/" + i + ".ts"); }
        out.push("#EXT-X-ENDLIST");
        return playlist(out.join("\n") + "\n");
      }
      return playlist(r.body);
    }

    m = path.match(/^\/s\/([A-Za-z0-9_-]{11})\/(0|[1-9][0-9]{0,4})\.ts$/);
    if (m) {
      const mx = await getMux(stub, m[1], null, 0);
      const i = Number(m[2]);
      if (!mx || i >= mx.dur.length) return text(404, "not found");
      const ua = { headers: { "user-agent": YT_CLIENT.userAgent } };
      const rs = await Promise.all([fetch(mx.v.p + mx.v.m[i] + mx.v.s, ua), fetch(mx.a.p + mx.a.m[i] + mx.a.s, ua)]);
      if (rs[0].status !== 200 || rs[1].status !== 200) return text(502, "ERR youtube segment http " + rs[0].status + "/" + rs[1].status);
      const bufs = await Promise.all([rs[0].arrayBuffer(), rs[1].arrayBuffer()]);
      const out = muxSegment(new Uint8Array(bufs[0]), new Uint8Array(bufs[1]));
      if (!out) return text(502, "ERR unexpected segment format");
      return new Response(out, { status: 200, headers: { "content-type": "video/mp2t", "content-length": String(out.length), "cache-control": "public, max-age=3600", "access-control-allow-origin": "*" } });
    }
    return text(404, "not found");
  },
};
