using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
        public const string LyricsPlus = "lyricsplus";
        public const string LrcLib = "lrclib";
        public const string NetEase = "netease";
        public const string QqMusic = "qqmusic";
        public const string Cider = "cider";
        public const string Default = LyricsPlus;

        // Fallback order after the preferred provider. Cider only answers for tracks Cider is playing.
        public static readonly string[] All = { Cider, LyricsPlus, LrcLib, NetEase, QqMusic };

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
                case LrcLib: return "LRCLIB";
                case NetEase: return "NetEase";
                case QqMusic: return "QQ Music";
                case Cider: return "Cider";
                default: return "LyricsPlus";
            }
        }
    }

    /// <summary>
    /// Fetches synced lyrics from Cider (Apple Music, via its local API), LyricsPlus, LRCLIB,
    /// NetEase Cloud Music and QQ Music.
    /// Port of the Android LyricsRepository (LyricsPlus added on Windows).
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
        // LyricsPlus parses QQ Music credit lines ("混音工程：杨大纬") as voice tags, so the role lands in
        // metadata.agents and the person's name becomes a lyric line. Matches such role names.
        private static readonly Regex CreditRole = new Regex(
            @"(词|曲|编|录音|混音|母带|和声|合声|吉他|贝斯|鼓|弦|键盘|钢琴|制作|监制|策划|统筹|企划|出品|发行|版权|配唱|人声|" +
            @"lyricist|lyrics by|composer|composed|arranger|arranged|producer|produced|mixed|mixing|mastered|mastering|recorded|recording|engineer)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private const string UaDefault = "DiffuseWindows/1.3";
        private const string UaBrowser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";
        private const string NeteaseReferer = "https://music.163.com/";
        private const string QqReferer = "https://y.qq.com/portal/player.html";
        private const long MaxDurationDiffMs = 20000;
        private const int MaxCandidates = 3;
        private const int MaxCacheEntries = 64;
        private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(7);
        // LyricsPlus races several upstream sources on a cache miss (8 s per source server-side).
        private static readonly TimeSpan LyricsPlusRequestTimeout = TimeSpan.FromSeconds(12);

        // Public LyricsPlus instances (same list YouLy+ uses), tried in order until one answers.
        private static readonly string[] LyricsPlusServers =
        {
            "https://lyricsplus.binimum.org",
            "https://lyricsplus.prjktla.my.id",
            "https://lyricsplus.prjktla.workers.dev"
        };
        private static int _lyricsPlusServerIndex;

        private readonly HttpClient _http;
        private readonly CiderApi _cider;
        private readonly object _cacheLock = new object();
        private readonly Dictionary<string, LyricsLookupResult> _cache = new Dictionary<string, LyricsLookupResult>();
        private readonly LinkedList<string> _cacheOrder = new LinkedList<string>();

        public LyricsRepository(CiderApi cider)
        {
            _cider = cider;
            // Per-request timeouts are applied in SendGetAsync.
            _http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        }

        public void Dispose()
        {
            _http.Dispose();
        }

        /// <summary>
        /// Looks up lyrics with <paramref name="preferred"/> first. If it has no synced lyrics, the
        /// remaining providers are tried in order; the first synced result wins, otherwise the first
        /// plain-text result is returned. <paramref name="sourceApp"/> is the SMTC app id; Cider is only
        /// asked when it is the player. <paramref name="onStatus"/> reports waits the user should know about.
        /// </summary>
        public async Task<LyricsLookupResult> FetchAsync(string title, string artist, string album, long durationMs, string preferred,
            string sourceApp, Action<string> onStatus, CancellationToken ct)
        {
            bool fromCider = IsCiderSource(sourceApp);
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
            if (!fromCider) order.Remove(LyricsProviders.Cider);

            LyricsLookupResult fallbackPlain = null;
            LyricsLookupResult chosen = null;
            foreach (string provider in order)
            {
                ct.ThrowIfCancellationRequested();
                LyricsLookupResult result = null;
                try
                {
                    result = provider == LyricsProviders.Cider
                        ? await FetchFromCiderAsync(title ?? "", provider == preferred, onStatus, ct).ConfigureAwait(false)
                        : await FetchFromAsync(provider, cleanTitle, cleanArtist, cleanAlbum, durationMs, ct).ConfigureAwait(false);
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
                case LyricsProviders.LrcLib: return FetchFromLrcLibAsync(title, artist, album, durationMs, ct);
                default: return FetchFromLyricsPlusAsync(title, artist, album, durationMs, ct);
            }
        }

        // region Cider (https://taproom.cider.sh/docs/api/lyrics)

        private static readonly TimeSpan CiderNowPlayingTimeout = TimeSpan.FromSeconds(3);
        // Cider walks its providers in turn on a cold fetch and closes the socket after 30 s.
        private static readonly TimeSpan CiderLyricsTimeout = TimeSpan.FromSeconds(20);

        internal static bool IsCiderSource(string sourceApp)
        {
            return !string.IsNullOrEmpty(sourceApp) && sourceApp.IndexOf("cider", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Reads Cider's now-playing track, checks it is the track SMTC reported, then asks Cider for
        /// that song's lyrics (Apple Music word timing when available). Shows Cider's consent dialog
        /// for a token only when Cider is the preferred source (<paramref name="allowPrompt"/>).
        /// </summary>
        private async Task<LyricsLookupResult> FetchFromCiderAsync(string title, bool allowPrompt, Action<string> onStatus, CancellationToken ct)
        {
            if (_cider == null) return null;
            if (!_cider.HasToken)
            {
                if (!allowPrompt) return null;
                bool granted = await _cider.EnsureTokenAsync(
                    () => { if (onStatus != null) onStatus("Approve Diffuse in Cider to read its lyrics…"); }, ct).ConfigureAwait(false);
                if (!granted) return null;
                if (onStatus != null) onStatus("Searching Cider…");
            }

            CiderApi.Response np = await _cider.GetAsync("/api/v2/playback/now-playing", CiderNowPlayingTimeout, ct).ConfigureAwait(false);
            if (!np.Ok)
            {
                AppLogger.Info("Cider now-playing failed: " + CiderApi.Describe(np));
                return null;
            }
            string songId, ciderTitle;
            using (JsonDocument doc = JsonDocument.Parse(np.Body))
            {
                JsonElement data, playParams;
                if (!TryGetObject(doc.RootElement, "data", out data)) return null;
                ciderTitle = GetString(data, "name");
                songId = "";
                if (TryGetObject(data, "playParams", out playParams))
                {
                    songId = GetString(playParams, "catalogId");
                    if (songId.Length == 0) songId = GetString(playParams, "id");
                }
            }
            if (songId.Length == 0) return null;
            if (!IsSameTitle(title, ciderTitle))
            {
                // The track changed between the SMTC update and this call; the next update retries.
                AppLogger.Info("Cider is playing \"" + ciderTitle + "\", not \"" + title + "\"; skipping Cider lyrics");
                return null;
            }

            CiderApi.Response resp = await _cider.GetAsync("/api/v2/lyrics/" + Uri.EscapeDataString(songId) + "?words=true",
                CiderLyricsTimeout, ct).ConfigureAwait(false);
            if (!resp.Ok)
            {
                if (resp.ErrorCode != "LYRICS_NOT_FOUND") AppLogger.Info("Cider lyrics failed: " + CiderApi.Describe(resp));
                return null;
            }
            using (JsonDocument doc = JsonDocument.Parse(resp.Body))
            {
                JsonElement data;
                if (!TryGetObject(doc.RootElement, "data", out data)) return null;
                return ParseCiderLyrics(data, title);
            }
        }

        private static bool IsSameTitle(string a, string b)
        {
            string x = NormalizeKey(CleanTrackText(a)), y = NormalizeKey(CleanTrackText(b));
            if (x.Length == 0 || y.Length == 0) return false;
            return x == y || x.Contains(y) || y.Contains(x);
        }

        /// <summary>
        /// Parses Cider's lyrics payload: <c>lines[] = { start, end, text, empty, isDuet, isBackground, words[] }</c>
        /// with times in seconds and <c>words[] = { start, end, text }</c> tokens of the line text.
        /// Background lines become the background row of the main line they overlap; isDuet lines go
        /// to the second voice.
        /// </summary>
        internal static LyricsLookupResult ParseCiderLyrics(JsonElement data, string title)
        {
            JsonElement linesEl;
            if (!TryGetArray(data, "lines", out linesEl)) return null;
            string timing = "";
            JsonElement source;
            if (TryGetObject(data, "source", out source)) timing = GetString(source, "timingType");
            bool plain = string.Equals(timing, "None", StringComparison.OrdinalIgnoreCase);

            var lines = new List<LyricsLine>();
            bool anyTimed = false, anyDuet = false, anyMain = false;
            foreach (JsonElement item in linesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || GetBool(item, "empty")) continue;
                string text = GetString(item, "text").Trim();
                if (text.Length == 0) continue;
                long start = SecondsToMs(item, "start");
                long end = Math.Max(start, SecondsToMs(item, "end"));
                if (start > 0) anyTimed = true;
                List<LyricsWord> words = plain ? new List<LyricsWord>() : MapCiderWords(item, text);

                if (GetBool(item, "isBackground"))
                {
                    string bgText = StripBackgroundParens(text, words);
                    if (bgText.Length == 0) continue;
                    LyricsLine host = FindBackgroundHost(lines, start, end);
                    if (host != null)
                    {
                        AppendBackground(host, bgText, words, start, end);
                        continue;
                    }
                    text = bgText; // no main line to ride on: show it on its own
                }
                else if (GetBool(item, "isDuet")) anyDuet = true;
                else anyMain = true;

                lines.Add(new LyricsLine
                {
                    Timestamp = start,
                    EndTimestamp = end,
                    Text = text,
                    Words = words,
                    Agent = GetBool(item, "isDuet") ? LyricsLine.DuetVoice : LyricsLine.MainVoice
                });
            }

            // Only a song with both voices is a duet; otherwise leave lines without a singer.
            if (!(anyDuet && anyMain)) foreach (LyricsLine l in lines) l.Agent = null;

            lines = CleanLyrics(lines, title);
            if (lines.Count == 0) return null;
            bool synced = !plain && anyTimed;
            if (!synced)
            {
                foreach (LyricsLine l in lines)
                {
                    l.Words.Clear();
                    l.BackgroundWords.Clear();
                }
            }
            else
            {
                lines = lines.OrderBy(l => l.Timestamp).ToList(); // stable
            }
            return new LyricsLookupResult { Lines = lines, IsSynced = synced, HasWordTiming = synced && HasWordTiming(lines) };
        }

        /// <summary>Locates each word token in the line text, in order. Any token that cannot be found drops word timing for the line.</summary>
        private static List<LyricsWord> MapCiderWords(JsonElement item, string text)
        {
            var words = new List<LyricsWord>();
            JsonElement arr;
            if (!TryGetArray(item, "words", out arr)) return words;
            int cursor = 0;
            foreach (JsonElement w in arr.EnumerateArray())
            {
                string token = GetString(w, "text").Trim();
                if (token.Length == 0) continue;
                int at = text.IndexOf(token, cursor, StringComparison.Ordinal);
                if (at < 0) return new List<LyricsWord>();
                long s = SecondsToMs(w, "start");
                long e = Math.Max(SecondsToMs(w, "end"), s + 80);
                words.Add(new LyricsWord(s, e, at, at + token.Length));
                cursor = at + token.Length;
            }
            return words;
        }

        /// <summary>"(yes)" → "Yes", with word offsets moved onto the stripped text.</summary>
        private static string StripBackgroundParens(string text, List<LyricsWord> words)
        {
            int lead = 0;
            string t = text;
            if (t.Length >= 2 && t[0] == '(' && t[t.Length - 1] == ')')
            {
                string inner = t.Substring(1, t.Length - 2);
                lead = 1 + (inner.Length - inner.TrimStart().Length);
                t = inner.Trim();
            }
            if (t.Length == 0) return "";
            if (char.IsLower(t[0])) t = char.ToUpper(t[0], CultureInfo.CurrentCulture) + t.Substring(1);
            for (int i = words.Count - 1; i >= 0; i--)
            {
                int s = Math.Max(0, Math.Min(t.Length, words[i].StartOffset - lead));
                int e = Math.Max(0, Math.Min(t.Length, words[i].EndOffset - lead));
                if (e > s) words[i] = words[i].WithOffsets(s, e);
                else words.RemoveAt(i);
            }
            return t;
        }

        /// <summary>The latest main line whose time span overlaps the background vocal.</summary>
        private static LyricsLine FindBackgroundHost(List<LyricsLine> lines, long start, long end)
        {
            for (int i = lines.Count - 1; i >= 0 && i >= lines.Count - 3; i--)
            {
                LyricsLine l = lines[i];
                if (start < l.EndTimestamp + 500 && end > l.Timestamp) return l;
            }
            return null;
        }

        private static void AppendBackground(LyricsLine host, string text, List<LyricsWord> words, long start, long end)
        {
            if (string.IsNullOrEmpty(host.Background))
            {
                host.Background = text;
                host.BackgroundWords = words;
                host.BackgroundTimestamp = start;
                host.BackgroundEndTimestamp = end;
            }
            else
            {
                int shift = host.Background.Length + 1;
                host.Background += " " + text;
                foreach (LyricsWord w in words) host.BackgroundWords.Add(w.WithOffsets(w.StartOffset + shift, w.EndOffset + shift));
                host.BackgroundTimestamp = Math.Min(host.BackgroundTimestamp, start);
                host.BackgroundEndTimestamp = Math.Max(host.BackgroundEndTimestamp, end);
            }
            host.EndTimestamp = Math.Max(host.EndTimestamp, end);
        }

        private static long SecondsToMs(JsonElement obj, string name)
        {
            JsonElement el;
            double d;
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out el)) return 0;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out d)) return (long)Math.Round(d * 1000.0);
            if (el.ValueKind == JsonValueKind.String &&
                double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return (long)Math.Round(d * 1000.0);
            return 0;
        }

        private static bool GetBool(JsonElement obj, string name)
        {
            JsonElement el;
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out el) && el.ValueKind == JsonValueKind.True;
        }

        // region LyricsPlus (https://github.com/ibratabian17/LyricsPlus)

        private async Task<LyricsLookupResult> FetchFromLyricsPlusAsync(string title, string artist, string album, long durationMs, CancellationToken ct)
        {
            if (artist.Length == 0) return null; // the API needs both title and artist
            var q = new StringBuilder();
            q.Append("title=").Append(Uri.EscapeDataString(title));
            q.Append("&artist=").Append(Uri.EscapeDataString(artist));
            if (album.Length > 0) q.Append("&album=").Append(Uri.EscapeDataString(album));
            if (durationMs > 1000) q.Append("&duration=").Append((durationMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
            string query = q.ToString();

            int startIndex = Volatile.Read(ref _lyricsPlusServerIndex);
            for (int attempt = 0; attempt < LyricsPlusServers.Length; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                int index = (startIndex + attempt) % LyricsPlusServers.Length;
                HttpResult resp = await SendGetAsync(LyricsPlusServers[index] + "/v2/lyrics/get?" + query,
                    UaDefault, null, LyricsPlusRequestTimeout, ct).ConfigureAwait(false);
                bool jsonBody = resp.Body != null && resp.Body.TrimStart().StartsWith("{", StringComparison.Ordinal);
                if (resp.Status == 200 && jsonBody)
                {
                    Volatile.Write(ref _lyricsPlusServerIndex, index);
                    using (JsonDocument doc = JsonDocument.Parse(resp.Body))
                    {
                        return ParseLyricsPlusV2(doc.RootElement, title);
                    }
                }
                if (resp.Status == 404 && jsonBody)
                {
                    // The server answered and searched its sources: a real miss, not an outage.
                    Volatile.Write(ref _lyricsPlusServerIndex, index);
                    return null;
                }
                AppLogger.Info("LyricsPlus server " + LyricsPlusServers[index] + " unavailable (" +
                    (resp.Status == 0 ? "no response" : "HTTP " + resp.Status) + ")");
            }
            return null;
        }

        /// <summary>
        /// Parses a LyricsPlus V2 payload. "Word"/"syllable" payloads carry per-syllable timing in
        /// <c>syllabus</c>; syllables flagged <c>isBackground</c> become the line's background vocal.
        /// </summary>
        internal static LyricsLookupResult ParseLyricsPlusV2(JsonElement root, string title)
        {
            JsonElement lyrics;
            if (!TryGetArray(root, "lyrics", out lyrics)) return null;
            string type = GetString(root, "type");
            bool plain = string.Equals(type, "None", StringComparison.OrdinalIgnoreCase);

            var lines = new List<LyricsLine>();
            bool anyTimed = false;
            foreach (JsonElement item in lyrics.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                long lineStart = GetLong(item, "time");
                long lineEnd = lineStart + Math.Max(0, GetLong(item, "duration"));
                if (lineStart > 0) anyTimed = true;
                string singer = null;
                JsonElement element;
                if (TryGetObject(item, "element", out element))
                {
                    singer = GetString(element, "singer");
                    if (singer.Length == 0) singer = null;
                }

                var mainSyllables = new List<JsonElement>();
                var bgSyllables = new List<JsonElement>();
                JsonElement syllabus;
                if (!plain && TryGetArray(item, "syllabus", out syllabus))
                {
                    foreach (JsonElement s in syllabus.EnumerateArray())
                    {
                        if (s.ValueKind != JsonValueKind.Object) continue;
                        JsonElement bgFlag;
                        bool isBg = s.TryGetProperty("isBackground", out bgFlag) && bgFlag.ValueKind == JsonValueKind.True;
                        (isBg ? bgSyllables : mainSyllables).Add(s);
                    }
                }

                LyricsLine line;
                if (mainSyllables.Count == 0 && bgSyllables.Count == 0)
                {
                    string text = GetString(item, "text").Trim();
                    if (text.Length == 0) continue;
                    line = new LyricsLine { Timestamp = lineStart, Text = text, EndTimestamp = lineEnd };
                }
                else
                {
                    List<LyricsWord> words, bgWords;
                    string text = BuildSyllableText(mainSyllables, false, out words);
                    string bgText = BuildSyllableText(bgSyllables, true, out bgWords);
                    if (text.Length == 0)
                    {
                        // A background-only line: show it as the main text.
                        if (bgText.Length == 0) continue;
                        text = bgText;
                        words = bgWords;
                        bgText = "";
                        bgWords = new List<LyricsWord>();
                    }
                    long wordsEnd = lineEnd;
                    foreach (LyricsWord w in words) wordsEnd = Math.Max(wordsEnd, w.EndTimeMs);
                    long bgStart = lineStart, bgEnd = lineStart;
                    if (bgWords.Count > 0)
                    {
                        bgStart = long.MaxValue;
                        foreach (LyricsWord w in bgWords)
                        {
                            bgStart = Math.Min(bgStart, w.StartTimeMs);
                            bgEnd = Math.Max(bgEnd, w.EndTimeMs);
                        }
                    }
                    line = new LyricsLine
                    {
                        Timestamp = words.Count > 0 ? Math.Min(lineStart, words[0].StartTimeMs) : lineStart,
                        Text = text,
                        EndTimestamp = Math.Max(wordsEnd, bgEnd),
                        Words = words,
                        Background = bgText.Length > 0 ? bgText : null,
                        BackgroundTimestamp = bgStart,
                        BackgroundEndTimestamp = bgEnd,
                        BackgroundWords = bgWords
                    };
                    if (bgText.Length == 0)
                    {
                        // Sources without isBackground flags (Deezer, QQ) inline backing vocals as a
                        // trailing "(…)": show them as the smaller background row instead.
                        LyricsLine split = LyricsParser.SplitTrailingBackground(text, words);
                        if (split != null)
                        {
                            split.Timestamp = line.Timestamp;
                            split.EndTimestamp = Math.Max(line.EndTimestamp, split.EndTimestamp);
                            line = split;
                        }
                    }
                }
                line.Agent = singer;
                lines.Add(line);
            }

            Dictionary<string, AgentInfo> agents = ReadLyricsPlusAgents(root);
            lines = CleanLyrics(DropLeadingCreditAgents(lines, agents), title);
            foreach (LyricsLine l in lines)
            {
                // Group agents ("All", Apple's v1000) sing with everyone: no side of their own.
                AgentInfo info;
                if (l.Agent != null && agents.TryGetValue(l.Agent, out info) && info.IsGroup) l.Agent = null;
            }
            if (lines.Count == 0) return null;
            bool synced = !plain && anyTimed;
            if (!synced)
            {
                foreach (LyricsLine l in lines)
                {
                    l.Words.Clear();
                    l.BackgroundWords.Clear();
                }
            }
            else
            {
                lines = lines.OrderBy(l => l.Timestamp).ToList(); // stable
            }
            return new LyricsLookupResult { Lines = lines, IsSynced = synced, HasWordTiming = synced && HasWordTiming(lines) };
        }

        private sealed class AgentInfo
        {
            public string Name = "";
            public bool IsGroup;
        }

        /// <summary>Maps agent alias ("v1") to its name and type from <c>metadata.agents</c>.</summary>
        private static Dictionary<string, AgentInfo> ReadLyricsPlusAgents(JsonElement root)
        {
            var map = new Dictionary<string, AgentInfo>(StringComparer.OrdinalIgnoreCase);
            JsonElement metadata, agents;
            if (!TryGetObject(root, "metadata", out metadata) || !TryGetObject(metadata, "agents", out agents)) return map;
            foreach (JsonProperty p in agents.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                string alias = GetString(p.Value, "alias");
                if (alias.Length == 0) alias = p.Name;
                map[alias] = new AgentInfo
                {
                    Name = GetString(p.Value, "name"),
                    IsGroup = string.Equals(GetString(p.Value, "type"), "group", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(alias, "v1000", StringComparison.OrdinalIgnoreCase)
                };
            }
            return map;
        }

        /// <summary>
        /// Drops the leading lines that each introduce a new agent whose name is a credit role
        /// (see <see cref="CreditRole"/>). Stops at the first line that is real lyrics; a title
        /// header without an agent before or between the credits is left for CleanLyrics.
        /// </summary>
        private static List<LyricsLine> DropLeadingCreditAgents(List<LyricsLine> lines, Dictionary<string, AgentInfo> agents)
        {
            if (agents.Count == 0) return lines;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var drop = new HashSet<int>();
            for (int i = 0; i < lines.Count; i++)
            {
                string agent = lines[i].Agent;
                if (agent == null)
                {
                    if (i < 3) continue;
                    break;
                }
                AgentInfo info;
                if (seen.Contains(agent) || !agents.TryGetValue(agent, out info) || !CreditRole.IsMatch(info.Name)) break;
                seen.Add(agent);
                drop.Add(i);
            }
            if (drop.Count == 0) return lines;
            var kept = new List<LyricsLine>(lines.Count - drop.Count);
            for (int i = 0; i < lines.Count; i++) if (!drop.Contains(i)) kept.Add(lines[i]);
            return kept;
        }

        /// <summary>
        /// Concatenates syllable texts (which carry their own separating spaces) and returns word
        /// ranges covering only the glyphs. Background text loses its wrapping parentheses and gets
        /// a capitalised first letter, matching how the other parsers present background vocals.
        /// </summary>
        private static string BuildSyllableText(List<JsonElement> syllables, bool background, out List<LyricsWord> words)
        {
            words = new List<LyricsWord>();
            var sb = new StringBuilder();
            var raw = new List<LyricsWord>();
            foreach (JsonElement s in syllables)
            {
                string chunk = GetString(s, "text");
                if (chunk.Length == 0) continue;
                if (background && sb.Length > 0 && !char.IsWhiteSpace(sb[sb.Length - 1]) && !char.IsWhiteSpace(chunk[0]) &&
                    chunk[0] == '(')
                {
                    sb.Append(' '); // separate consecutive "(…)" groups
                }
                int chunkStart = sb.Length;
                sb.Append(chunk);
                if (string.IsNullOrWhiteSpace(chunk)) continue;
                int leadingWs = chunk.Length - chunk.TrimStart().Length;
                int trailingWs = chunk.Length - chunk.TrimEnd().Length;
                long start = GetLong(s, "time");
                long end = Math.Max(start + GetLong(s, "duration"), start + 80);
                raw.Add(new LyricsWord(start, end, chunkStart + leadingWs, sb.Length - trailingWs));
            }

            string full = sb.ToString();
            int lead = full.Length - full.TrimStart().Length;
            string text = full.Trim();
            if (background && text.Length >= 2 && text[0] == '(' && text[text.Length - 1] == ')')
            {
                text = text.Substring(1, text.Length - 2);
                int innerLead = text.Length - text.TrimStart().Length;
                text = text.Trim();
                lead += 1 + innerLead;
            }
            if (text.Length == 0) return "";
            if (background && char.IsLower(text[0]))
            {
                text = char.ToUpper(text[0], CultureInfo.CurrentCulture) + text.Substring(1);
            }
            foreach (LyricsWord w in raw)
            {
                int s = Math.Max(0, Math.Min(text.Length, w.StartOffset - lead));
                int e = Math.Max(0, Math.Min(text.Length, w.EndOffset - lead));
                if (e > s) words.Add(w.WithOffsets(s, e));
            }
            return text;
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
        /// Drops credit lines ("作词 : …", "Composed by：…"), speaker labels ("Pepa/Félix/Dolores：")
        /// and a leading "Title - Artist" or "Title (From …)" header line that NetEase and QQ Music
        /// prepend to their lyrics.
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
                if (IsSpeakerLabel(text)) continue;
                if (kept.Count == 0 && i < 3 && IsTitleHeader(text, title, normTitle)) continue;
                kept.Add(lines[i]);
            }
            if (kept.Count == 1 && kept[0].Text.Contains("纯音乐")) return new List<LyricsLine>();
            return kept;
        }

        private static readonly Regex SpeakerLabel = new Regex(@"^[^:：]{1,40}[:：]$", RegexOptions.Compiled);

        /// <summary>"Pepa:", "All:", "Pepa/Félix/Dolores：" — a singer name on a line of its own.</summary>
        private static bool IsSpeakerLabel(string text)
        {
            if (!SpeakerLabel.IsMatch(text)) return false;
            if (text.EndsWith("：", StringComparison.Ordinal) || text.IndexOf('/') >= 0) return true;
            return text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length <= 2;
        }

        private static bool IsTitleHeader(string text, string title, string normTitle)
        {
            if (normTitle.Length == 0) return false;
            if (text.Contains(" - ") && NormalizeKey(text).StartsWith(normTitle, StringComparison.Ordinal)) return true;
            // "We Don't Talk About Bruno (From "Encanto"/Soundtrack Version)"
            if (!text.StartsWith(title, StringComparison.OrdinalIgnoreCase)) return false;
            string rest = text.Substring(title.Length).TrimStart();
            return rest.StartsWith("(", StringComparison.Ordinal) || rest.StartsWith("（", StringComparison.Ordinal) ||
                   rest.StartsWith("-", StringComparison.Ordinal);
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

        private struct HttpResult
        {
            public int Status; // 0 = no response (network error or timeout)
            public string Body;
        }

        private async Task<string> HttpGetStringAsync(string url, string userAgent, string referer, CancellationToken ct)
        {
            HttpResult resp = await SendGetAsync(url, userAgent, referer, DefaultRequestTimeout, ct).ConfigureAwait(false);
            return resp.Status >= 200 && resp.Status < 300 ? resp.Body : null;
        }

        private async Task<HttpResult> SendGetAsync(string url, string userAgent, string referer, TimeSpan timeout, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);
                timeoutCts.CancelAfter(timeout);
                try
                {
                    using (HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false))
                    {
                        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
                        return new HttpResult { Status = (int)resp.StatusCode, Body = Encoding.UTF8.GetString(bytes) };
                    }
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    return new HttpResult(); // request timeout
                }
                catch (HttpRequestException)
                {
                    return new HttpResult();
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
