using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DiffuseWindows
{
    public sealed class LyricsWord
    {
        public long StartTimeMs;
        public long EndTimeMs;
        public int StartOffset;
        public int EndOffset;

        public LyricsWord(long startTimeMs, long endTimeMs, int startOffset, int endOffset)
        {
            StartTimeMs = startTimeMs;
            EndTimeMs = endTimeMs;
            StartOffset = startOffset;
            EndOffset = endOffset;
        }

        public LyricsWord WithOffsets(int startOffset, int endOffset)
        {
            return new LyricsWord(StartTimeMs, EndTimeMs, startOffset, endOffset);
        }
    }

    public sealed class LyricsLine
    {
        /// <summary>Agents for sources that only flag the second voice (Cider's isDuet): the main voice always takes the primary side.</summary>
        public const string MainVoice = "voice:main";
        public const string DuetVoice = "voice:duet";

        public long Timestamp;
        public string Agent;
        public string Text = "";
        public string Background;
        public long EndTimestamp;
        public List<LyricsWord> Words = new List<LyricsWord>();
        public long BackgroundTimestamp;
        public long BackgroundEndTimestamp;
        public List<LyricsWord> BackgroundWords = new List<LyricsWord>();

        public LyricsLine Clone()
        {
            var copy = (LyricsLine)MemberwiseClone();
            copy.Words = new List<LyricsWord>(Words);
            copy.BackgroundWords = new List<LyricsWord>(BackgroundWords);
            return copy;
        }
    }

    /// <summary>
    /// Parses LRC (incl. enhanced &lt;mm:ss.xx&gt; word tags), NetEase YRC word-by-word lyrics
    /// and plain text. Port of the Android LyricsParser.
    /// </summary>
    internal static class LyricsParser
    {
        private static readonly Regex TimeTag = new Regex(@"\[(\d+):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
        private static readonly Regex InlineWordTag = new Regex(@"<(\d+):(\d{2})(?:[.:](\d{1,3}))?>", RegexOptions.Compiled);
        private static readonly Regex OffsetTag = new Regex(@"^\[offset:([+-]?\d+)\]$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VoicePrefix = new Regex(@"^(v1|v2|1|2|M|F|D)\s*:\s*(.*)$", RegexOptions.Compiled);
        private static readonly Regex BgBracket = new Regex(@"\[bg:\s*(.*?)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex YrcLineHeader = new Regex(@"^\[(\d+),(\d+)\]", RegexOptions.Compiled);
        private static readonly Regex YrcWord = new Regex(@"\((\d+),(\d+),-?\d+\)(.*?)(?=\(\d+,\d+,-?\d+\)|$)", RegexOptions.Compiled);

        public static List<LyricsLine> Parse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new List<LyricsLine>();
            string trimmed = raw.Trim();
            List<LyricsLine> lrc = ParseLrc(trimmed);
            if (lrc.Count > 0) return lrc;
            return ParsePlain(trimmed);
        }

        public static List<LyricsLine> ParseLrc(string raw)
        {
            var parsed = new List<LyricsLine>();
            if (string.IsNullOrEmpty(raw)) return parsed;
            long offsetMs = 0;

            foreach (string rawLine in SplitLines(raw))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;

                Match offsetMatch = OffsetTag.Match(line);
                if (offsetMatch.Success)
                {
                    long.TryParse(offsetMatch.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out offsetMs);
                    continue;
                }

                MatchCollection timeMatches = TimeTag.Matches(line);
                if (timeMatches.Count == 0) continue;

                Match lastTag = timeMatches[timeMatches.Count - 1];
                string rawBody = line.Substring(lastTag.Index + lastTag.Length).Trim();

                string background = null;
                Match bgMatch = BgBracket.Match(rawBody);
                if (bgMatch.Success)
                {
                    background = bgMatch.Groups[1].Value.Trim();
                    if (background.Length == 0) background = null;
                    rawBody = BgBracket.Replace(rawBody, "").Trim();
                }

                string agent = null;
                Match voiceMatch = VoicePrefix.Match(rawBody);
                if (voiceMatch.Success)
                {
                    agent = voiceMatch.Groups[1].Value;
                    rawBody = voiceMatch.Groups[2].Value.Trim();
                }

                List<RawWord> rawWords;
                string body = ExtractEnhancedLrcWords(rawBody, offsetMs, out rawWords).Trim();
                if (body.Length == 0 && string.IsNullOrEmpty(background)) continue;

                foreach (Match match in timeMatches)
                {
                    long ts = Math.Max(0, ParseTimeGroups(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value) - offsetMs);
                    var lineWords = new List<LyricsWord>();
                    for (int i = 0; i < rawWords.Count; i++)
                    {
                        RawWord w = rawWords[i];
                        long resolvedEnd;
                        if (w.End > w.Start) resolvedEnd = w.End;
                        else if (i + 1 < rawWords.Count && rawWords[i + 1].Start > w.Start) resolvedEnd = rawWords[i + 1].Start;
                        else resolvedEnd = w.Start + 450;
                        int s = Clamp(w.StartOffset, 0, body.Length);
                        int e = Clamp(w.EndOffset, 0, body.Length);
                        if (e > s) lineWords.Add(new LyricsWord(w.Start, resolvedEnd, s, e));
                    }

                    long endTs = ts;
                    for (int i = 0; i < lineWords.Count; i++) endTs = Math.Max(endTs, lineWords[i].EndTimeMs);

                    parsed.Add(new LyricsLine
                    {
                        Timestamp = ts,
                        Agent = agent,
                        Text = body.Length > 0 ? body : (background ?? ""),
                        Background = background,
                        EndTimestamp = endTs,
                        Words = lineWords,
                        BackgroundTimestamp = ts,
                        BackgroundEndTimestamp = ts
                    });
                }
            }

            SortStable(parsed);
            return parsed;
        }

        private struct RawWord
        {
            public long Start;
            public long End;
            public int StartOffset;
            public int EndOffset;
        }

        private static string ExtractEnhancedLrcWords(string rawBody, long offsetMs, out List<RawWord> rawWords)
        {
            rawWords = new List<RawWord>();
            MatchCollection matches = InlineWordTag.Matches(rawBody);
            if (matches.Count == 0) return rawBody;

            var text = new StringBuilder();
            int cursor = 0;
            if (matches[0].Index > 0)
            {
                text.Append(rawBody, 0, matches[0].Index);
                cursor = matches[0].Index;
            }

            for (int i = 0; i < matches.Count; i++)
            {
                Match tag = matches[i];
                long startTs = Math.Max(0, ParseTimeGroups(tag.Groups[1].Value, tag.Groups[2].Value, tag.Groups[3].Value) - offsetMs);
                int segStart = tag.Index + tag.Length;
                int segEnd = i + 1 < matches.Count ? matches[i + 1].Index : rawBody.Length;
                cursor = segEnd;
                if (segStart >= segEnd) continue;

                string segment = rawBody.Substring(segStart, segEnd - segStart);
                long endTs = 0;
                if (i + 1 < matches.Count)
                {
                    Match next = matches[i + 1];
                    endTs = Math.Max(startTs, ParseTimeGroups(next.Groups[1].Value, next.Groups[2].Value, next.Groups[3].Value) - offsetMs);
                }

                int leading = IndexOfNonWhitespace(segment);
                if (leading < 0)
                {
                    text.Append(segment);
                    continue;
                }
                text.Append(segment, 0, leading);
                string trimmedSeg = segment.Substring(leading);
                int trailing = LastIndexOfNonWhitespace(trimmedSeg) + 1;
                string core = trimmedSeg.Substring(0, trailing);
                int startOffset = text.Length;
                text.Append(core);
                int endOffset = text.Length;
                text.Append(trimmedSeg, trailing, trimmedSeg.Length - trailing);

                if (endOffset > startOffset)
                {
                    rawWords.Add(new RawWord { Start = startTs, End = endTs, StartOffset = startOffset, EndOffset = endOffset });
                }
            }

            if (cursor < rawBody.Length) text.Append(rawBody, cursor, rawBody.Length - cursor);
            return text.ToString();
        }

        /// <summary>
        /// Parses NetEase Cloud Music YRC word-by-word lyrics:
        /// <c>[lineStartMs,lineDurMs](wordStartMs,wordDurMs,0)word(wordStartMs,wordDurMs,0)word…</c>
        /// JSON metadata lines are skipped.
        /// </summary>
        public static List<LyricsLine> ParseNeteaseYrc(string raw)
        {
            var output = new List<LyricsLine>();
            if (string.IsNullOrWhiteSpace(raw)) return output;

            foreach (string rawLine in SplitLines(raw))
            {
                string line = rawLine.Trim();
                Match header = YrcLineHeader.Match(line);
                if (!header.Success) continue;
                long lineStart;
                if (!long.TryParse(header.Groups[1].Value, out lineStart)) continue;
                long lineDur;
                long.TryParse(header.Groups[2].Value, out lineDur);
                long lineEnd = lineStart + Math.Max(0, lineDur);
                string body = line.Substring(header.Index + header.Length);

                MatchCollection tokens = YrcWord.Matches(body);
                var sb = new StringBuilder();
                var rawWords = new List<LyricsWord>();
                if (tokens.Count == 0)
                {
                    sb.Append(body);
                }
                else
                {
                    foreach (Match tok in tokens)
                    {
                        long wordStart;
                        if (!long.TryParse(tok.Groups[1].Value, out wordStart)) continue;
                        long wordDur;
                        long.TryParse(tok.Groups[2].Value, out wordDur);
                        string chunk = tok.Groups[3].Value;
                        if (chunk.Length == 0) continue;
                        int chunkStart = sb.Length;
                        sb.Append(chunk);
                        if (string.IsNullOrWhiteSpace(chunk)) continue;
                        // Chunks carry their separating spaces ("been "); keep word ranges on the glyphs only.
                        int leadingWs = chunk.Length - chunk.TrimStart().Length;
                        int trailingWs = chunk.Length - chunk.TrimEnd().Length;
                        long wordEnd = Math.Max(wordStart + wordDur, wordStart + 80);
                        rawWords.Add(new LyricsWord(wordStart, wordEnd, chunkStart + leadingWs, sb.Length - trailingWs));
                    }
                }

                int shift;
                string lineText = TrimWithOffsetShift(sb.ToString(), out shift);
                if (lineText.Length == 0) continue;
                List<LyricsWord> words = ShiftWords(rawWords, shift, lineText.Length);

                LyricsLine splitBg = SplitTrailingBackground(lineText, words);
                if (splitBg != null)
                {
                    splitBg.Timestamp = lineStart;
                    splitBg.EndTimestamp = Math.Max(lineEnd, splitBg.EndTimestamp);
                    output.Add(splitBg);
                }
                else
                {
                    long wordsEnd = lineEnd;
                    for (int i = 0; i < words.Count; i++) wordsEnd = Math.Max(wordsEnd, words[i].EndTimeMs);
                    output.Add(new LyricsLine
                    {
                        Timestamp = lineStart,
                        Text = lineText,
                        EndTimestamp = wordsEnd,
                        Words = words,
                        BackgroundTimestamp = lineStart,
                        BackgroundEndTimestamp = lineStart
                    });
                }
            }

            SortStable(output);
            return output;
        }

        /// <summary>
        /// Splits trailing backing vocals — one or more "(…)" groups at the end of the line — into
        /// the background row. Several groups ("…back (it was our wedding day) (we were getting
        /// ready)") are joined with a space.
        /// </summary>
        internal static LyricsLine SplitTrailingBackground(string lineText, List<LyricsWord> words)
        {
            if (!lineText.EndsWith(")", StringComparison.Ordinal)) return null;
            // Walk back over the run of trailing groups.
            int openIdx = -1;
            int end = lineText.Length;
            while (end > 0 && lineText[end - 1] == ')')
            {
                int open = lineText.LastIndexOf('(', end - 1);
                if (open < 0 || lineText.IndexOf(')', open, end - 1 - open) >= 0) break; // unbalanced
                openIdx = open;
                end = open;
                while (end > 0 && char.IsWhiteSpace(lineText[end - 1])) end--;
            }
            if (openIdx <= 1) return null;
            string mainPart = lineText.Substring(0, openIdx).TrimEnd();
            if (mainPart.Length == 0) return null;

            // Background text without the parentheses (whitespace collapsed); map every kept
            // character back so word offsets follow.
            var bgBuilder = new StringBuilder();
            var map = new int[lineText.Length + 1];
            for (int i = 0; i < map.Length; i++) map[i] = -1;
            for (int i = openIdx; i < lineText.Length; i++)
            {
                char c = lineText[i];
                if (c == '(' || c == ')') { map[i] = bgBuilder.Length; continue; }
                if (char.IsWhiteSpace(c))
                {
                    map[i] = bgBuilder.Length;
                    if (bgBuilder.Length > 0 && bgBuilder[bgBuilder.Length - 1] != ' ') bgBuilder.Append(' ');
                    continue;
                }
                map[i] = bgBuilder.Length;
                bgBuilder.Append(c);
            }
            map[lineText.Length] = bgBuilder.Length;
            string bgRaw = bgBuilder.ToString().TrimEnd();
            if (bgRaw.Length == 0) return null;

            var mainWords = new List<LyricsWord>();
            for (int i = 0; i < words.Count; i++)
            {
                if (words[i].EndOffset <= mainPart.Length) mainWords.Add(words[i]);
            }

            var bgWords = new List<LyricsWord>();
            for (int i = 0; i < words.Count; i++)
            {
                LyricsWord w = words[i];
                if (w.StartOffset < openIdx) continue;
                int s = Clamp(map[Clamp(w.StartOffset, 0, lineText.Length)], 0, bgRaw.Length);
                int e = Clamp(map[Clamp(w.EndOffset, 0, lineText.Length)], 0, bgRaw.Length);
                // Word ranges ending on a ")" stop before it.
                while (e > s && (bgRaw[e - 1] == ' ')) e--;
                if (e > s) bgWords.Add(w.WithOffsets(s, e));
            }

            string bgFormatted = char.IsLower(bgRaw[0])
                ? char.ToUpper(bgRaw[0], CultureInfo.CurrentCulture) + bgRaw.Substring(1)
                : bgRaw;

            long bgStart;
            if (bgWords.Count > 0)
            {
                bgStart = long.MaxValue;
                for (int i = 0; i < bgWords.Count; i++) bgStart = Math.Min(bgStart, bgWords[i].StartTimeMs);
            }
            else
            {
                bgStart = mainWords.Count > 0 ? mainWords[mainWords.Count - 1].EndTimeMs : 0;
            }
            long bgEnd = bgStart;
            for (int i = 0; i < bgWords.Count; i++) bgEnd = Math.Max(bgEnd, bgWords[i].EndTimeMs);

            return new LyricsLine
            {
                Timestamp = mainWords.Count > 0 ? mainWords[0].StartTimeMs : bgStart,
                Text = mainPart,
                Background = bgFormatted,
                EndTimestamp = bgEnd,
                Words = mainWords,
                BackgroundTimestamp = bgStart,
                BackgroundEndTimestamp = bgEnd,
                BackgroundWords = bgWords
            };
        }

        private static List<LyricsLine> ParsePlain(string raw)
        {
            var result = new List<LyricsLine>();
            int index = 0;
            foreach (string l in SplitLines(raw))
            {
                string text = l.Trim();
                if (text.Length == 0) continue;
                long ts = index * 4000L;
                result.Add(new LyricsLine
                {
                    Timestamp = ts,
                    Text = text,
                    EndTimestamp = ts,
                    BackgroundTimestamp = ts,
                    BackgroundEndTimestamp = ts
                });
                index++;
            }
            return result;
        }

        private static List<LyricsWord> ShiftWords(List<LyricsWord> words, int shift, int length)
        {
            var result = new List<LyricsWord>(words.Count);
            for (int i = 0; i < words.Count; i++)
            {
                int s = Clamp(words[i].StartOffset - shift, 0, length);
                int e = Clamp(words[i].EndOffset - shift, 0, length);
                if (e > s) result.Add(words[i].WithOffsets(s, e));
            }
            return result;
        }

        private static string TrimWithOffsetShift(string raw, out int shift)
        {
            int leading = IndexOfNonWhitespace(raw);
            if (leading < 0)
            {
                shift = 0;
                return "";
            }
            int trailing = LastIndexOfNonWhitespace(raw) + 1;
            shift = leading;
            return raw.Substring(leading, trailing - leading);
        }

        private static long ParseTimeGroups(string minStr, string secStr, string fracStr)
        {
            long minutes, seconds, frac;
            long.TryParse(minStr, out minutes);
            long.TryParse(secStr, out seconds);
            long millis = 0;
            if (fracStr.Length == 1) { long.TryParse(fracStr, out frac); millis = frac * 100; }
            else if (fracStr.Length == 2) { long.TryParse(fracStr, out frac); millis = frac * 10; }
            else if (fracStr.Length >= 3) { long.TryParse(fracStr.Substring(0, 3), out frac); millis = frac; }
            return minutes * 60000L + seconds * 1000L + millis;
        }

        private static IEnumerable<string> SplitLines(string raw)
        {
            return raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        }

        private static void SortStable(List<LyricsLine> lines)
        {
            // List.Sort is unstable; keep source order for identical timestamps.
            var indexed = new List<KeyValuePair<int, LyricsLine>>(lines.Count);
            for (int i = 0; i < lines.Count; i++) indexed.Add(new KeyValuePair<int, LyricsLine>(i, lines[i]));
            indexed.Sort(delegate(KeyValuePair<int, LyricsLine> a, KeyValuePair<int, LyricsLine> b)
            {
                int c = a.Value.Timestamp.CompareTo(b.Value.Timestamp);
                return c != 0 ? c : a.Key.CompareTo(b.Key);
            });
            for (int i = 0; i < indexed.Count; i++) lines[i] = indexed[i].Value;
        }

        private static int IndexOfNonWhitespace(string s)
        {
            for (int i = 0; i < s.Length; i++) if (!char.IsWhiteSpace(s[i])) return i;
            return -1;
        }

        private static int LastIndexOfNonWhitespace(string s)
        {
            for (int i = s.Length - 1; i >= 0; i--) if (!char.IsWhiteSpace(s[i])) return i;
            return -1;
        }

        private static int Clamp(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }
}
