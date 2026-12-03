using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DiffuseWindows
{
    internal sealed class LyricsLookupResult
    {
        public List<LyricsLine> Lines = new List<LyricsLine>();
        public bool IsSynced;
        public bool HasWordTiming;
        public string Provider = "";
    }

    internal static class LyricsProviders
    {
        public const string LrcLib = "lrclib";
        public const string NetEase = "netease";
        public const string QqMusic = "qqmusic";
        public const string Default = LrcLib;

        public static readonly string[] All = { LrcLib, NetEase, QqMusic };

        public static string FromKey(string key)
        {
            for (int i = 0; i < All.Length; i++)
            {
                if (string.Equals(All[i], key, StringComparison.OrdinalIgnoreCase)) return All[i];
            }
            return Default;
        }

        public static string DisplayName(string key)
        {
            switch (FromKey(key))
            {
                case NetEase: return "NetEase";
                case QqMusic: return "QQ Music";
                default: return "LRCLIB";
            }
        }
    }

    /// <summary>
    /// Fetches synced lyrics from LRCLIB, NetEase Cloud Music and QQ Music.
    /// Port of the Android LyricsRepository.
    /// </summary>
    internal sealed class LyricsRepository : IDisposable
    {
        private static readonly Regex MiddotSuffixNoise = new Regex(@"\s*[·•]\s+.*$", RegexOptions.Compiled);
        private static readonly Regex ParenNoise = new Regex(@"\s*[\(\[].*?[\)\]]", RegexOptions.Compiled);
        private static readonly Regex FeatNoise = new Regex(@"\s+(feat\.?|ft\.?)\s+.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NonWord = new Regex(@"[^\p{L}\p{N}\s]+", RegexOptions.Compiled);
        private static readonly Regex MultiSpace = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex CreditLine = new Regex(
            @"^(作词|作曲|编曲|制作人|监制|混音|母带|录音|和声|吉他|贝斯|鼓|弦乐|词|曲|编|" +
            @"lyrics|lyricist|lyrics by|words by|written by|composed by|composer|composition|" +
            @"music by|produced by|producer|arranged by|arranger|mixed by|mastered by|recorded by)" +
            @"\s*[:：]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NumericEntity = new Regex(@"&#(\d+);", RegexOptions.Compiled);

        private const string UaDefault = "DiffuseWindows/1.3";
        private const string UaBrowser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";
        private const string NeteaseReferer = "https://music.163.com/";
        private const string QqReferer = "https://y.qq.com/portal/player.html";
        private const long MaxDurationDiffMs = 20000;
        private const int MaxCandidates = 3;
        private const int MaxCacheEntries = 64;

        private readonly HttpClient _http;
        private readonly object _cacheLock = new object();
        private readonly Dictionary<string, LyricsLookupResult> _cache = new Dictionary<string, LyricsLookupResult>();
        private readonly LinkedList<string> _cacheOrder = new LinkedList<string>();

        public LyricsRepository()
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        }

        public void Dispose()
        {
            _http.Dispose();
        }

        /// <summary>
        /// Looks up lyrics with <paramref name="preferred"/> first. If it has no synced lyrics, the
        /// remaining providers are tried in order; the first synced result wins, otherwise the first
        /// plain-text result is returned.
        /// </summary>
        public async Task<LyricsLookupResult> FetchAsync(string title, string artist, string album, long durationMs, string preferred, CancellationToken ct)
        {
            string cleanTitle = CleanTrackText(title ?? "");
            string cleanArtist = CleanTrackText(StripSourceSuffix(artist ?? ""));
            string cleanAlbum = CleanTrackText(album ?? "");
            preferred = LyricsProviders.FromKey(preferred);
            if (cleanTitle.Length == 0) return new LyricsLookupResult();

            string key = preferred + "|" + NormalizeKey(cleanArtist) + "|" + NormalizeKey(cleanTitle);
            LyricsLookupResult cached = GetCached(key);
            if (cached != null) return cached;

            var order = new List<string> { preferred };
            foreach (string p in LyricsProviders.All) if (p != preferred) order.Add(p);

            LyricsLookupResult fallbackPlain = null;
            LyricsLookupResult chosen = null;
            foreach (string provider in order)
            {
                ct.ThrowIfCancellationRequested();
                LyricsLookupResult result = null;
                try
                {
                    result = await FetchFromAsync(provider, cleanTitle, cleanArtist, cleanAlbum, durationMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                }
                catch (Exception ex)
                {
                    AppLogger.Info("Lyrics provider " + provider + " failed: " + ex.Message);
                }
                if (result == null || result.Lines.Count == 0) continue;
                result.Provider = provider;
                if (result.IsSynced)
                {
                    chosen = result;
                    break;
                }
                if (fallbackPlain == null) fallbackPlain = result;
            }

            LyricsLookupResult final = chosen ?? fallbackPlain ?? new LyricsLookupResult();
            if (final.Lines.Count > 0) PutCached(key, final);
            return final;
        }

        private Task<LyricsLookupResult> FetchFromAsync(string provider, string title, string artist, string album, long durationMs, CancellationToken ct)
        {
            switch (provider)
            {
                case LyricsProviders.NetEase: return FetchFromNeteaseAsync(title, artist, durationMs, ct);
                case LyricsProviders.QqMusic: return FetchFromQqMusicAsync(title, artist, durationMs, ct);
                default: return FetchFromLrcLibAsync(title, artist, album, durationMs, ct);
            }
        }

        // region LRCLIB

        private async Task<LyricsLookupResult> FetchFromLrcLibAsync(string title, string artist, string album, long durationMs, CancellationToken ct)
        {
            if (artist.Length > 0)
            {
                var q = new StringBuilder();
                q.Append("track_name=").Append(Uri.EscapeDataString(title));
                q.Append("&artist_name=").Append(Uri.EscapeDataString(artist));
                if (album.Length > 0) q.Append("&album_name=").Append(Uri.EscapeDataString(album));
                if (durationMs > 1000) q.Append("&duration=").Append((durationMs / 1000).ToString(CultureInfo.InvariantCulture));
                string directJson = await HttpGetStringAsync("https://lrclib.net/api/get?" + q, UaDefault, null, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(directJson))
                {
                    using (JsonDocument doc = JsonDocument.Parse(directJson))
                    {
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            LyricsLookupResult direct = ExtractFromLrcLibObject(doc.RootElement);
                            if (direct != null) return direct;
                        }
                    }
                }
            }

            string searchQuery = artist.Length > 0
                ? "track_name=" + Uri.EscapeDataString(title) + "&artist_name=" + Uri.EscapeDataString(artist)
                : "q=" + Uri.EscapeDataString(title);
            string searchJson = await HttpGetStringAsync("https://lrclib.net/api/search?" + searchQuery, UaDefault, null, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(searchJson))
            {
                using (JsonDocument doc = JsonDocument.Parse(searchJson))
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
                    LyricsLookupResult fallbackPlain = null;
                    foreach (JsonElement obj in doc.RootElement.EnumerateArray())
                    {
                        if (obj.ValueKind != JsonValueKind.Object) continue;
                        if (!IsCandidateMatch(artist, title, GetString(obj, "artistName"), GetString(obj, "trackName"))) continue;
                        LyricsLookupResult parsed = ExtractFromLrcLibObject(obj);
                        if (parsed == null) continue;
                        if (parsed.IsSynced) return parsed;
                        if (fallbackPlain == null) fallbackPlain = parsed;
                    }
                    if (fallbackPlain != null) return fallbackPlain;
                }
            }
            return null;
        }

        private static LyricsLookupResult ExtractFromLrcLibObject(JsonElement obj)
        {
            string synced = GetString(obj, "syncedLyrics");
            if (!string.IsNullOrWhiteSpace(synced))
            {
                List<LyricsLine> parsed = LyricsParser.ParseLrc(synced);
                if (parsed.Count > 0)
                {
                    return new LyricsLookupResult { Lines = parsed, IsSynced = true, HasWordTiming = HasWordTiming(parsed) };
                }
            }
            string plain = GetString(obj, "plainLyrics");
            if (!string.IsNullOrWhiteSpace(plain))
            {
                List<LyricsLine> parsed = LyricsParser.Parse(plain);
                if (parsed.Count > 0)
                {
                    return new LyricsLookupResult { Lines = parsed, IsSynced = false };
                }
            }
            return null;
        }

        // region NetEase Cloud Music

        private async Task<LyricsLookupResult> FetchFromNeteaseAsync(string title, string artist, long durationMs, CancellationToken ct)
        {
            string term = artist.Length == 0 ? title : title + " " + artist;
            string json = await HttpGetStringAsync(
                "https://music.163.com/api/search/get?s=" + Uri.EscapeDataString(term) + "&type=1&limit=10&offset=0",
                UaBrowser, NeteaseReferer, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;

            var candidates = new List<Candidate>();
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement result, songs;
                if (!TryGetObject(doc.RootElement, "result", out result) || !TryGetArray(result, "songs", out songs)) return null;
                foreach (JsonElement song in songs.EnumerateArray())
                {
                    if (song.ValueKind != JsonValueKind.Object) continue;
                    var names = new List<string>();
                    JsonElement artists;
                    if (TryGetArray(song, "artists", out artists))
                    {
                        foreach (JsonElement a in artists.EnumerateArray())
                        {
                            if (a.ValueKind == JsonValueKind.Object) names.Add(GetString(a, "name"));
                        }
                    }
                    string songTitle = GetString(song, "name");
                    candidates.Add(new Candidate
                    {
                        Id = GetLong(song, "id").ToString(CultureInfo.InvariantCulture),
                        Title = songTitle,
                        FullTitle = songTitle,
                        Artists = names,
                        DurationMs = GetLong(song, "duration")
                    });
                }
            }

            foreach (Candidate cand in RankCandidates(candidates, title, artist, durationMs))
            {
                string lyricJson = await HttpGetStringAsync(
                    "https://music.163.com/api/song/lyric/v1?id=" + cand.Id +
                    "&cp=false&lv=-1&kv=-1&tv=-1&rv=-1&yv=-1&ytv=-1&yrv=-1",
                    UaBrowser, NeteaseReferer, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(lyricJson)) continue;

                string yrc = null, lrc = null;
                using (JsonDocument doc = JsonDocument.Parse(lyricJson))
                {
                    JsonElement el;
                    if (TryGetObject(doc.RootElement, "yrc", out el)) yrc = GetString(el, "lyric");
                    if (TryGetObject(doc.RootElement, "lrc", out el)) lrc = GetString(el, "lyric");
                }

                if (!string.IsNullOrWhiteSpace(yrc))
                {
                    List<LyricsLine> yrcLines = LyricsParser.ParseNeteaseYrc(yrc);
                    if (!string.IsNullOrWhiteSpace(lrc)) yrcLines = RestoreYrcSpaces(yrcLines, LyricsParser.ParseLrc(lrc));
                    List<LyricsLine> parsed = CleanLyrics(yrcLines, title);
                    if (parsed.Count > 0)
                    {
                        return new LyricsLookupResult { Lines = parsed, IsSynced = true, HasWordTiming = HasWordTiming(parsed) };
                    }
                }

                if (!string.IsNullOrWhiteSpace(lrc))
                {
                    List<LyricsLine> parsed = CleanLyrics(LyricsParser.Parse(lrc), title);
                    if (parsed.Count > 0)
                    {
                        bool synced = LyricsParser.ParseLrc(lrc).Count > 0;
                        return new LyricsLookupResult { Lines = parsed, IsSynced = synced };
                    }
                }
            }
            return null;
        }

        // region QQ Music

        private async Task<LyricsLookupResult> FetchFromQqMusicAsync(string title, string artist, long durationMs, CancellationToken ct)
        {
            string term = artist.Length == 0 ? title : title + " " + artist;
            string json = await HttpGetStringAsync(
                "https://c.y.qq.com/soso/fcgi-bin/client_search_cp?w=" + Uri.EscapeDataString(term) +
                "&format=json&p=1&n=10&cr=1&new_json=1",
                UaBrowser, QqReferer, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;

            var candidates = new List<Candidate>();
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement data, song, list;
                if (!TryGetObject(doc.RootElement, "data", out data) ||
                    !TryGetObject(data, "song", out song) ||
                    !TryGetArray(song, "list", out list))
                {
                    return null;
                }
                foreach (JsonElement s in list.EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    string mid = GetString(s, "mid");
                    if (string.IsNullOrWhiteSpace(mid)) continue;
                    var names = new List<string>();
                    JsonElement singers;
                    if (TryGetArray(s, "singer", out singers))
                    {
                        foreach (JsonElement a in singers.EnumerateArray())
                        {
                            if (a.ValueKind == JsonValueKind.Object) names.Add(GetString(a, "name"));
                        }
                    }
                    string name = GetString(s, "name");
                    string full = GetString(s, "title");
                    candidates.Add(new Candidate
                    {
                        Id = mid,
                        Title = name,
                        FullTitle = string.IsNullOrEmpty(full) ? name : full,
                        Artists = names,
                        DurationMs = GetLong(s, "interval") * 1000L
                    });
                }
            }

            foreach (Candidate cand in RankCandidates(candidates, title, artist, durationMs))
            {
                string lyricJson = await HttpGetStringAsync(
                    "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=" + Uri.EscapeDataString(cand.Id) +
                    "&format=json&nobase64=1&g_tk=5381&inCharset=utf8&outCharset=utf-8&platform=yqq.json&needNewCode=0",
                    UaBrowser, QqReferer, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(lyricJson)) continue;

                string raw;
                using (JsonDocument doc = JsonDocument.Parse(lyricJson))
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    long code = GetLong(doc.RootElement, "code", -1);
                    if (code != 0) continue;
                    raw = DecodeHtmlEntities(GetString(doc.RootElement, "lyric"));
                }
                if (string.IsNullOrWhiteSpace(raw)) continue;
                List<LyricsLine> parsed = CleanLyrics(LyricsParser.Parse(raw), title);
                if (parsed.Count == 0) continue;
                bool synced = LyricsParser.ParseLrc(raw).Count > 0;
                return new LyricsLookupResult { Lines = parsed, IsSynced = synced, HasWordTiming = HasWordTiming(parsed) };
            }
            return null;
        }

        // region Candidate matching

        private sealed class Candidate
        {
            public string Id;
            public string Title;
            public string FullTitle;
            public List<string> Artists;
            public long DurationMs;
        }

        private static List<Candidate> RankCandidates(List<Candidate> candidates, string title, string artist, long durationMs)
        {
            string expTitle = NormalizeKey(title);
            var scored = new List<KeyValuePair<long, Candidate>>();
            foreach (Candidate cand in candidates)
            {
                if (!IsCandidateMatch(artist, title, string.Join(" ", cand.Artists), cand.Title)) continue;
                long durDiff = (durationMs > 1000 && cand.DurationMs > 1000) ? Math.Abs(durationMs - cand.DurationMs) : 0;
                if (durDiff > MaxDurationDiffMs) continue;
                bool exactTitle = NormalizeKey(CleanTrackText(cand.Title)) == expTitle;
                long variantPenalty = NormalizeKey(cand.FullTitle) != NormalizeKey(cand.Title) ? 2000 : 0;
                long score = durDiff + variantPenalty + (exactTitle ? 0 : 5000);
                scored.Add(new KeyValuePair<long, Candidate>(score, cand));
            }
            // Stable sort by score, preserving the provider's relevance order on ties.
            var ordered = new List<Candidate>();
            var indexed = new List<Tuple<long, int, Candidate>>();
            for (int i = 0; i < scored.Count; i++) indexed.Add(Tuple.Create(scored[i].Key, i, scored[i].Value));
            indexed.Sort(delegate(Tuple<long, int, Candidate> a, Tuple<long, int, Candidate> b)
            {
                int c = a.Item1.CompareTo(b.Item1);
                return c != 0 ? c : a.Item2.CompareTo(b.Item2);
            });
            for (int i = 0; i < indexed.Count && ordered.Count < MaxCandidates; i++) ordered.Add(indexed[i].Item3);
            return ordered;
        }

        private static bool IsCandidateMatch(string expectedArtist, string expectedTitle, string candArtist, string candTitle)
        {
            string expTitle = NormalizeKey(CleanTrackText(expectedTitle));
            string gotTitle = NormalizeKey(CleanTrackText(candTitle ?? ""));
            if (expTitle.Length == 0 || gotTitle.Length == 0) return false;
            if (!gotTitle.Contains(expTitle) && !expTitle.Contains(gotTitle)) return false;

            string expArtist = NormalizeKey(CleanTrackText(expectedArtist));
            if (expArtist.Length == 0) return true;
            string gotArtist = NormalizeKey(CleanTrackText(candArtist ?? ""));
            return gotArtist.Length > 0 && (gotArtist.Contains(expArtist) || expArtist.Contains(gotArtist));
        }

        // region Cleanup helpers

        /// <summary>
        /// Drops credit lines ("作词 : …", "Composed by：…") and a leading "Title - Artist"
        /// header line that NetEase and QQ Music prepend to their lyrics.
        /// </summary>
        internal static List<LyricsLine> CleanLyrics(List<LyricsLine> lines, string title)
        {
            if (lines.Count == 0) return lines;
            string normTitle = NormalizeKey(title);
            var kept = new List<LyricsLine>();
            for (int i = 0; i < lines.Count; i++)
            {
                string text = (lines[i].Text ?? "").Trim();
                if (CreditLine.IsMatch(text)) continue;
                if (i == 0 && text.Contains(" - ") && normTitle.Length > 0 && NormalizeKey(text).StartsWith(normTitle, StringComparison.Ordinal))
                {
                    continue;
                }
                kept.Add(lines[i]);
            }
            if (kept.Count == 1 && kept[0].Text.Contains("纯音乐")) return new List<LyricsLine>();
            return kept;
        }

        /// <summary>
        /// NetEase YRC drops the spaces its LRC encodes as U+2005 ("how(…)to" instead of "how to").
        /// When a YRC line matches an LRC line at about the same time except for whitespace, take the
        /// LRC spacing and remap the word offsets onto it.
        /// </summary>
        internal static List<LyricsLine> RestoreYrcSpaces(List<LyricsLine> yrcLines, List<LyricsLine> lrcLines)
        {
            if (yrcLines.Count == 0 || lrcLines.Count == 0) return yrcLines;
            var result = new List<LyricsLine>(yrcLines.Count);
            foreach (LyricsLine line in yrcLines)
            {
                string spaced = line.Background == null ? FindSpacedText(line, lrcLines) : null;
                if (spaced == null || spaced == line.Text)
                {
                    result.Add(line);
                    continue;
                }
                int[] map = MapNonWhitespace(line.Text, spaced);
                LyricsLine copy = line.Clone();
                copy.Text = spaced;
                copy.Words = new List<LyricsWord>(line.Words.Count);
                foreach (LyricsWord w in line.Words)
                {
                    int s = w.StartOffset;
                    while (s < line.Text.Length && map[s] < 0) s++;
                    int e = w.EndOffset - 1;
                    while (e >= 0 && e < line.Text.Length && map[e] < 0) e--;
                    if (s >= line.Text.Length || e < 0 || e >= line.Text.Length || map[e] < map[s]) continue;
                    copy.Words.Add(w.WithOffsets(map[s], map[e] + 1));
                }
                result.Add(copy);
            }
            return result;
        }

        private static string FindSpacedText(LyricsLine line, List<LyricsLine> lrcLines)
        {
            string compact = CompactWhitespace(line.Text);
            if (compact.Length == 0) return null;
            string best = null;
            long bestDiff = long.MaxValue;
            foreach (LyricsLine candidate in lrcLines)
            {
                long diff = Math.Abs(candidate.Timestamp - line.Timestamp);
                if (diff > 2000 || diff >= bestDiff) continue;
                if (CompactWhitespace(candidate.Text) != compact) continue;
                best = MultiSpace.Replace(candidate.Text, " ").Trim();
                bestDiff = diff;
            }
            return best;
        }

        private static string CompactWhitespace(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text) if (!char.IsWhiteSpace(c)) sb.Append(c);
            return sb.ToString();
        }

        /// <summary>For each non-whitespace char of <paramref name="from"/>, its index in <paramref name="to"/>; -1 for whitespace.</summary>
        private static int[] MapNonWhitespace(string from, string to)
        {
            var map = new int[from.Length];
            int j = 0;
            for (int i = 0; i < from.Length; i++)
            {
                if (char.IsWhiteSpace(from[i]))
                {
                    map[i] = -1;
                    continue;
                }
                while (j < to.Length && char.IsWhiteSpace(to[j])) j++;
                map[i] = j < to.Length ? j : to.Length - 1;
                j++;
            }
            return map;
        }

        private static string DecodeHtmlEntities(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('&') < 0) return text ?? "";
            string decoded = NumericEntity.Replace(text, delegate(Match m)
            {
                int cp;
                if (int.TryParse(m.Groups[1].Value, out cp) && cp >= 0 && cp <= 0x10FFFF)
                {
                    try { return char.ConvertFromUtf32(cp); } catch { }
                }
                return m.Value;
            });
            return decoded
                .Replace("&apos;", "'")
                .Replace("&quot;", "\"")
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&nbsp;", " ")
                .Replace("&amp;", "&");
        }

        private static bool HasWordTiming(List<LyricsLine> lines)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Words.Count > 0 || lines[i].BackgroundWords.Count > 0) return true;
            }
            return false;
        }

        private async Task<string> HttpGetStringAsync(string url, string userAgent, string referer, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);
                try
                {
                    using (HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return null;
                        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                        return Encoding.UTF8.GetString(bytes);
                    }
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    return null; // HttpClient timeout
                }
                catch (HttpRequestException)
                {
                    return null;
                }
            }
        }

        private LyricsLookupResult GetCached(string key)
        {
            lock (_cacheLock)
            {
                LyricsLookupResult value;
                if (!_cache.TryGetValue(key, out value)) return null;
                _cacheOrder.Remove(key);
                _cacheOrder.AddLast(key);
                return value;
            }
        }

        private void PutCached(string key, LyricsLookupResult value)
        {
            lock (_cacheLock)
            {
                if (_cache.ContainsKey(key)) _cacheOrder.Remove(key);
                _cache[key] = value;
                _cacheOrder.AddLast(key);
                while (_cache.Count > MaxCacheEntries && _cacheOrder.First != null)
                {
                    _cache.Remove(_cacheOrder.First.Value);
                    _cacheOrder.RemoveFirst();
                }
            }
        }

        private static string GetString(JsonElement obj, string name)
        {
            JsonElement el;
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out el)) return "";
            if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? "";
            if (el.ValueKind == JsonValueKind.Number) return el.GetRawText();
            return "";
        }

        private static long GetLong(JsonElement obj, string name, long fallback = 0)
        {
            JsonElement el;
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out el)) return fallback;
            long v;
            if (el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out v)) return v;
                double d;
                if (el.TryGetDouble(out d)) return (long)d;
            }
            if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            return fallback;
        }

        private static bool TryGetObject(JsonElement obj, string name, out JsonElement value)
        {
            value = default(JsonElement);
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
        }

        private static bool TryGetArray(JsonElement obj, string name, out JsonElement value)
        {
            value = default(JsonElement);
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array;
        }

        private static string StripSourceSuffix(string text)
        {
            return MiddotSuffixNoise.Replace(text, "").Trim();
        }

        private static string CleanTrackText(string text)
        {
            string s = ParenNoise.Replace(text ?? "", "");
            s = FeatNoise.Replace(s, "");
            return s.Trim();
        }

        private static string NormalizeKey(string text)
        {
            string lower = NonWord.Replace((text ?? "").ToLowerInvariant(), " ");
            return MultiSpace.Replace(lower, " ").Trim();
        }
    }
}
