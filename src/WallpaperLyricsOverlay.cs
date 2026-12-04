using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Color = System.Drawing.Color;
using Vector4 = System.Numerics.Vector4;

namespace DiffuseWindows
{
    /// <summary>Visual settings for the wallpaper lyrics overlay.</summary>
    public sealed class WallpaperLyricsStyle
    {
        public bool Enabled;
        /// <summary>Text size in 1080p-relative units (scaled with the monitor's shorter side).</summary>
        public float TextSize = 24f;
        /// <summary>sRGB color the white line textures are tinted with.</summary>
        public Color Color = Color.White;
        public float Opacity = 1f;
        /// <summary>Vertical center of the active line, 0 = top of the screen, 1 = bottom.</summary>
        public float VerticalPosition = 0.5f;
        public string Alignment = "center";
        /// <summary>Number of lines shown before and after the active one.</summary>
        public int ContextLines = 1;
        public bool WordSweep = true;
        public bool Shadow = true;
        /// <summary>light | regular | semibold | bold | black</summary>
        public string Weight = "bold";
        /// <summary>Installed font family for the lyrics; empty = the built-in script-aware default.</summary>
        public string Font = "";
        /// <summary>Glow around sung words, 0 = off, 1 = strongest.</summary>
        public float Glow = 0.6f;
        /// <summary>Shifts lyrics timing; positive shows lyrics earlier.</summary>
        public int OffsetMs;
        public bool HideWhenPaused;

        public static WallpaperLyricsStyle FromSettings(AppSettings s, Color paletteColor)
        {
            return new WallpaperLyricsStyle
            {
                Enabled = s.WallpaperLyricsEnabled,
                TextSize = s.WallpaperLyricsSize,
                Color = s.WallpaperLyricsMatchPalette ? paletteColor : Color.White,
                Opacity = s.WallpaperLyricsOpacity,
                VerticalPosition = s.WallpaperLyricsPosition,
                Alignment = s.WallpaperLyricsAlignment,
                ContextLines = s.WallpaperLyricsContextLines,
                WordSweep = s.WallpaperLyricsWordSweep,
                Shadow = s.WallpaperLyricsShadow,
                Weight = s.WallpaperLyricsWeight,
                Font = s.WallpaperLyricsFont ?? "",
                Glow = s.WallpaperLyricsGlow,
                OffsetMs = s.WallpaperLyricsOffsetMs,
                HideWhenPaused = s.WallpaperLyricsHideWhenPaused
            };
        }

        public bool SameAs(WallpaperLyricsStyle o)
        {
            return o != null &&
                   Enabled == o.Enabled &&
                   TextSize == o.TextSize &&
                   Color.ToArgb() == o.Color.ToArgb() &&
                   Opacity == o.Opacity &&
                   VerticalPosition == o.VerticalPosition &&
                   Alignment == o.Alignment &&
                   ContextLines == o.ContextLines &&
                   WordSweep == o.WordSweep &&
                   Shadow == o.Shadow &&
                   Weight == o.Weight &&
                   Font == o.Font &&
                   Glow == o.Glow &&
                   OffsetMs == o.OffsetMs &&
                   HideWhenPaused == o.HideWhenPaused;
        }
    }

    /// <summary>
    /// Draws synced lyrics on top of the wallpaper. Each line is laid out once with GDI+ into a
    /// premultiplied white texture (text + soft shadow). Per frame each line follows its own spring
    /// (staggered so a line change ripples down the list), inactive lines shrink, dim and blur with
    /// distance, the top and bottom rows melt toward the block's edges, and the shader lights the
    /// active line word by word with a soft, slightly lifted edge.
    ///
    /// All methods must be called on the renderer's thread.
    /// </summary>
    internal sealed class WallpaperLyricsOverlay : IDisposable
    {
        private const long LookaheadMs = 150;

        private const int MaxSweepRows = 8;

        // Line motion: each line follows its own pair of chained, critically damped springs (a lead
        // point eases toward the target and the line follows the lead), which gives an S-curve:
        // a soft start, no overshoot, ~0.45 s to settle. Lines below the active one start later,
        // so a line change ripples down the list instead of scrolling as one block.
        private const float LeadOmega = 24f;
        private const float MoveOmega = 14f;
        private const float ScaleOmega = 12f;
        // Per-60 fps-frame approach rate for alpha, blur and glow fades.
        private const double FadeRate = 0.09;
        private const float StaggerSeconds = 0.05f;
        private const float InactiveScale = 0.94f;
        // The top and bottom rows of a 3 or 5 line view melt away: on top of the per-distance
        // blur, they blur progressively toward the outer edge of the block.
        private const float EdgeBlurEm = 0.16f;
        // Glow: a soft halo (baked blur of the glyphs) added around sung text. Every sung word gets
        // GlowBase; long held words (Apple Music / Cider style) swell up to full strength.
        private const int MaxGlowSegments = 4;
        private const float GlowRadiusEm = 0.3f;
        private const float GlowBase = 0.35f;
        // Duets: each singer's lines sit on one side of the column (Apple Music style) and wrap
        // narrower than the column so the sides read apart.
        private const float DuetWrapFraction = 0.8f;
        // How far back a still-sounding line can stay lit next to the newest one.
        private const int MaxOverlapLines = 3;
        private const float SideColumnFraction = 0.5f;  // max column width for left/right alignment (long lines wrap to two rows)
        private const float SungDimAlpha = 0.5f;  // unsung part of the active line

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct SpriteParams
        {
            public Vector4 Dst;     // x, y, w, h in pixels (y-down)
            public Vector4 Uv;      // u0, v0, u1, v1
            public Vector4 Tint;    // premultiplied rgba
            public float ScreenW;
            public float ScreenH;
            public float RgbScale;
            public float Blur;      // blur radius in texels
            public Vector4 Tex;     // texture w, h, unsung alpha factor, lift in texels
            public Vector4 Sweep;   // feather in texels, row count, sweep enabled, row shadow margin in texels
            public fixed float Rows[MaxSweepRows * 4]; // per row: top, bottom, sweep x, unused
            public Vector4 Glow;    // base glow, segment count, unused, falloff in texels
            public fixed float GlowSegs[MaxGlowSegments * 8]; // per segment: left, right, top, bottom; intensity, 0, 0, 0
            public Vector4 Edge;    // edge blur in texels (< 0 grows toward the top, > 0 toward the bottom), ramp start y, ramp end y, unused
        }

        private sealed class LineAnim
        {
            public float Y, VelocityY, LeadY, LeadVelocity, SpringTargetY, PendingY;
            public float Delay;
            public float Scale = InactiveScale, VelocityScale;
            public float Blur;
            public float Alpha;
            public float GlowLevel;
            public float Edge; // -1 = top row of the block, +1 = bottom row, 0 = inside it
        }

        private const string SpriteVsHlsl = @"
cbuffer SpriteParams : register(b0) {
    float4 u_dst;
    float4 u_uv;
    float4 u_tint;
    float2 u_screen;
    float  u_rgbScale;
    float  u_blur;
    float4 u_tex;
    float4 u_sweep;
    float4 u_rows[8];
    float4 u_glow;
    float4 u_glowSeg[8];
    float4 u_edge;
};
struct VSOut {
    float4 pos : SV_Position;
    float2 uv  : TEXCOORD0;
};
VSOut main(uint id : SV_VertexID) {
    VSOut o;
    float2 corner = float2(id & 1, id >> 1);
    float2 px = u_dst.xy + corner * u_dst.zw;
    o.pos = float4(px.x / u_screen.x * 2.0 - 1.0, 1.0 - px.y / u_screen.y * 2.0, 0.0, 1.0);
    o.uv = lerp(u_uv.xy, u_uv.zw, corner);
    return o;
}";

        // Per pixel: find the text row, compute how far the word sweep has lit it (soft leading
        // edge), lift lit glyphs slightly, and blur lines away from the active one. Glyphs take
        // the state of their own row; shadow and glow spill into the neighbouring rows, so they
        // blend the rows' states across the boundary instead of switching at a hard line.
        private const string SpritePsHlsl = @"
cbuffer SpriteParams : register(b0) {
    float4 u_dst;
    float4 u_uv;
    float4 u_tint;
    float2 u_screen;
    float  u_rgbScale;
    float  u_blur;
    float4 u_tex;
    float4 u_sweep;
    float4 u_rows[8];
    float4 u_glow;
    float4 u_glowSeg[8];
    float4 u_edge;
};
Texture2D tex0 : register(t0);
SamplerState samp0 : register(s0);

// Blur radius in texels at texture row y: the line's own blur plus, on the block's top and
// bottom rows, a ramp that grows toward the outer edge.
float BlurRadius(float y) {
    float ramp = smoothstep(u_edge.y, u_edge.z, y);
    if (u_edge.x < 0.0) ramp = 1.0 - ramp;
    return u_blur + abs(u_edge.x) * ramp;
}

// Golden-angle spiral directions.
static const float2 BlurDir[16] = {
    float2(1.00000, 0.00000), float2(-0.73737, 0.67549), float2(0.08743, -0.99617), float2(0.60844, 0.79360),
    float2(-0.98471, -0.17418), float2(0.84376, -0.53673), float2(-0.25960, 0.96572), float2(-0.46091, -0.88745),
    float2(0.93932, 0.34304), float2(-0.92435, 0.38156), float2(0.42385, -0.90573), float2(0.29928, 0.95416),
    float2(-0.86521, -0.50141), float2(0.97668, -0.21472), float2(-0.57513, 0.81806), float2(-0.12851, -0.99171)
};

// Gaussian-weighted spiral of taps. Wide blurs read a slightly coarser mip so each tap covers
// the gap to its neighbours; the level stays near full size, because a blur built from a
// much smaller mip shows that mip's texel grid as blocks. The tap count follows the line's
// widest blur, so it is constant across the line and lightly blurred lines stay cheap.
float4 SampleBlurred(float2 uv, float radius) {
    if (radius < 0.35) return tex0.SampleLevel(samp0, uv, 0);
    float lod = clamp(log2(radius) - 2.5, 0.0, 1.5);
    float2 texel = 1.0 / u_tex.xy;
    float taps = clamp(floor((u_blur + abs(u_edge.x)) * 1.5 + 4.0), 6.0, 16.0);
    float4 acc = tex0.SampleLevel(samp0, uv, lod);
    float wsum = 1.0;
    [loop] for (int i = 0; i < 16; i++) {
        if (i >= taps) break;
        float r = sqrt((i + 0.5) / taps) * radius;
        float w = exp(-2.0 * r * r / (radius * radius));
        acc += tex0.SampleLevel(samp0, uv + BlurDir[i] * r * texel, lod) * w;
        wsum += w;
    }
    return acc / wsum;
}

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    float litText = 1.0;
    float litSoft = 1.0;
    float2 tp = uv * u_tex.xy;
    bool sweeping = u_sweep.z > 0.5;
    if (sweeping) {
        int rowCount = (int)u_sweep.y;
        float f = u_sweep.x;
        float margin = u_sweep.w;
        float band = max(f * 0.5, 1.0);
        float bestD = 1e9;
        float wsum = 0.0;
        float lsum = 0.0;
        [loop] for (int i = 0; i < 8; i++) {
            if (i >= rowCount) break;
            float4 r = u_rows[i];
            // The row's own glyph cell, without the shadow margin (margins of stacked rows overlap).
            float top = r.x + margin;
            float bottom = r.y - margin;
            float d = tp.y < top ? top - tp.y : (tp.y > bottom ? tp.y - bottom : 0.0);
            float l = 1.0 - smoothstep(r.z - f * 0.35, r.z + f * 0.65, tp.x);
            if (d < bestD) { bestD = d; litText = l; }
            float w = saturate(1.0 - d / band);
            w *= w;
            wsum += w;
            lsum += w * l;
        }
        litSoft = wsum > 1e-4 ? lsum / wsum : litText;
    }
    float2 lift = float2(0.0, u_tex.w / u_tex.y);
    // b = text coverage, g = glow halo, a = text + shadow coverage.
    float radius = BlurRadius(tp.y);
    float4 s = SampleBlurred(uv + lift * litText, radius);
    float4 sh = s;
    if (sweeping) sh = SampleBlurred(uv + lift * litSoft, radius);
    float textDim = lerp(u_tex.z, 1.0, litText);
    float shadowDim = lerp(u_tex.z, 1.0, litSoft);
    float4 c;
    c.rgb = u_tint.rgb * s.b * textDim;
    c.a = u_tint.a * (s.b * textDim + max(sh.a - sh.b, 0.0) * shadowDim);

    float glow = u_glow.x * litSoft;
    int segs = (int)u_glow.y;
    float R = u_glow.w;
    [loop] for (int k = 0; k < 4; k++) {
        if (k >= segs) break;
        float4 r = u_glowSeg[k * 2];
        float wx = smoothstep(r.x - R, r.x, tp.x) * (1.0 - smoothstep(r.y, r.y + R, tp.x));
        float wy = smoothstep(r.z - R, r.z, tp.y) * (1.0 - smoothstep(r.w, r.w + R, tp.y));
        glow += u_glowSeg[k * 2 + 1].x * wx * wy;
    }
    // Additive light (alpha untouched) so the halo brightens whatever is behind it. Kept off
    // the glyphs themselves so held words glow without washing out.
    c.rgb += u_tint.rgb * sh.g * (1.0 - s.b) * min(glow, 1.0) * 0.8;
    c.rgb *= u_rgbScale;
    return c;
}";

        private sealed class Segment
        {
            public float Left, Right;
            public long StartMs, EndMs;
        }

        private sealed class Row
        {
            public float Top, Bottom, Left, Right;
            public List<Segment> Segments = new List<Segment>();
        }

        private sealed class LineTexture : IDisposable
        {
            public ID3D11Texture2D Texture;
            public ID3D11ShaderResourceView Srv;
            public int Width;
            public int Height;
            public string Align = "center";
            public List<Row> Rows = new List<Row>();
            /// <summary>How far each row's box is extended past its glyphs to cover their shadow.</summary>
            public float RowPad;
            /// <summary>Empty border around the text, room for its shadow and glow.</summary>
            public int Pad;
            /// <summary>
            /// Horizontal span that holds the text plus its shadow, glow and blur. The texture is
            /// as wide as the whole column; drawing only this span skips the empty rest.
            /// </summary>
            public float DrawLeft, DrawRight;

            public void Dispose()
            {
                if (Srv != null) { Srv.Dispose(); Srv = null; }
                if (Texture != null) { Texture.Dispose(); Texture = null; }
            }
        }

        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private ID3D11VertexShader _vs;
        private ID3D11PixelShader _ps;
        private ID3D11Buffer _cb;
        private ID3D11BlendState _blend;
        private ID3D11SamplerState _sampler;

        private List<LyricsLine> _lines = new List<LyricsLine>();
        private WallpaperLyricsStyle _style = new WallpaperLyricsStyle();
        private MediaTimelineSnapshot _timeline = new MediaTimelineSnapshot();

        private readonly Dictionary<int, LineTexture> _textures = new Dictionary<int, LineTexture>();
        private readonly Dictionary<int, LineAnim> _anim = new Dictionary<int, LineAnim>();
        private string _layoutKey = "";
        private int _anchorIndex = -1;
        private float _visibility;
        // Singer -> 0 (primary side) or 1 (opposite side); empty unless the song has 2+ singers.
        private readonly Dictionary<string, int> _agentSide = new Dictionary<string, int>(StringComparer.Ordinal);
        // Indexes (into _lines) of "(…)" responses split off into their own opposite-side line.
        private readonly HashSet<int> _responseLines = new HashSet<int>();
        // Waiting dots (intro / instrumental break); _dotsSlot is the line they follow (-1 = intro).
        private const int NoDots = int.MinValue;
        private const long IntroDotsMinMs = 3000;
        private const long GapDotsMinMs = 7000;
        private int _dotsSlot = NoDots;
        private float _dotsY, _dotsVelocity, _dotsLead, _dotsLeadVelocity, _dotsLevel;
        private long _dotsFrom, _dotsTo;
        private string _dotsAlign = "left";
        private LineTexture _dotTexture;
        private float _dotTexturePx;

        public WallpaperLyricsOverlay(ID3D11Device device, ID3D11DeviceContext context)
        {
            _device = device;
            _context = context;

            ReadOnlyMemory<byte> vsCode = Compiler.Compile(SpriteVsHlsl, "main", "LyricsVS.hlsl", "vs_4_0");
            _vs = _device.CreateVertexShader(vsCode.Span);
            ReadOnlyMemory<byte> psCode = Compiler.Compile(SpritePsHlsl, "main", "LyricsPS.hlsl", "ps_4_0");
            _ps = _device.CreatePixelShader(psCode.Span);
            _cb = _device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<SpriteParams>(), BindFlags.ConstantBuffer, ResourceUsage.Default));
            _blend = _device.CreateBlendState(new BlendDescription(Blend.One, Blend.InverseSourceAlpha));
            _sampler = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Vortice.Direct3D11.Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaxLOD = float.MaxValue
            });
        }

        public bool IsActive
        {
            get { return _style.Enabled && _lines.Count > 0; }
        }

        public void SetLyrics(List<LyricsLine> lines)
        {
            _lines = lines ?? new List<LyricsLine>();
            ClearTextures();
            _anim.Clear();
            _anchorIndex = -1;
            _responseLines.Clear();

            // Singers alternate sides in order of first appearance; lines without a singer (or
            // sung by a group) stay on the primary side.
            _agentSide.Clear();
            var order = new List<string>();
            foreach (LyricsLine line in _lines)
            {
                if (line.Agent != null && !order.Contains(line.Agent)) order.Add(line.Agent);
            }
            // A duet voice can sing first; it still belongs on the secondary side.
            if (order.Remove(LyricsLine.MainVoice)) order.Insert(0, LyricsLine.MainVoice);
            if (order.Count >= 2)
            {
                for (int i = 0; i < order.Count; i++) _agentSide[order[i]] = i % 2;
            }
            else
            {
                SplitResponses();
            }
        }

        /// <summary>
        /// Lyrics without singer data still carry other voices as "(…)" parts, e.g.
        /// "Like the grapes that thrive on the vine (Oye, Mariano's on his way)". When that part is a
        /// different phrase rather than an echo of the line, it becomes a line of its own on the
        /// opposite side, so the voices answer each other like an Apple Music duet.
        /// </summary>
        private void SplitResponses()
        {
            var result = new List<LyricsLine>(_lines.Count + 8);
            var responses = new HashSet<LyricsLine>();
            foreach (LyricsLine line in _lines)
            {
                if (string.IsNullOrWhiteSpace(line.Background) || !IsResponse(line.Text, line.Background))
                {
                    result.Add(line);
                    continue;
                }

                LyricsLine main = line.Clone();
                main.Background = null;
                main.BackgroundWords = new List<LyricsWord>();
                main.BackgroundTimestamp = 0;
                main.BackgroundEndTimestamp = 0;

                long start = line.BackgroundWords.Count > 0 ? line.BackgroundWords[0].StartTimeMs
                    : line.BackgroundTimestamp > 0 ? line.BackgroundTimestamp : line.Timestamp;
                long end = line.BackgroundEndTimestamp > start ? line.BackgroundEndTimestamp : line.EndTimestamp;
                var response = new LyricsLine
                {
                    Timestamp = Math.Max(start, line.Timestamp),
                    EndTimestamp = end,
                    Text = line.Background,
                    Words = new List<LyricsWord>(line.BackgroundWords),
                };
                result.Add(main);
                result.Add(response);
                responses.Add(response);
            }
            if (responses.Count == 0) return;

            // Keep the list in start order (the active-line search depends on it); ties keep the
            // main line first.
            var indexed = new List<KeyValuePair<int, LyricsLine>>(result.Count);
            for (int i = 0; i < result.Count; i++) indexed.Add(new KeyValuePair<int, LyricsLine>(i, result[i]));
            indexed.Sort((x, y) =>
            {
                int c = x.Value.Timestamp.CompareTo(y.Value.Timestamp);
                return c != 0 ? c : x.Key.CompareTo(y.Key);
            });
            _lines = new List<LyricsLine>(indexed.Count);
            foreach (KeyValuePair<int, LyricsLine> kv in indexed)
            {
                if (responses.Contains(kv.Value)) _responseLines.Add(_lines.Count);
                _lines.Add(kv.Value);
            }
        }

        private static readonly HashSet<string> Vocalizations = new HashSet<string>(StringComparer.Ordinal)
        {
            "oh", "ohh", "ooh", "oooh", "ah", "ahh", "aah", "uh", "uhh", "mm", "mmm", "hmm", "la", "na", "da",
            "yeah", "yeh", "yea", "ya", "woah", "whoa", "woo", "ooo", "hey", "ay", "ayy", "eh", "ha", "huh", "no",
        };

        /// <summary>True when <paramref name="background"/> is its own phrase, not an echo or ad-lib of the line.</summary>
        private static bool IsResponse(string main, string background)
        {
            var mainWords = new HashSet<string>(WordsOf(main), StringComparer.Ordinal);
            int content = 0, echoed = 0;
            foreach (string w in WordsOf(background))
            {
                if (Vocalizations.Contains(w)) continue;
                content++;
                if (mainWords.Contains(w)) echoed++;
            }
            return content > 0 && echoed * 2 < content;
        }

        private static IEnumerable<string> WordsOf(string text)
        {
            var sb = new StringBuilder();
            foreach (char ch in (text ?? "").ToLowerInvariant() + " ")
            {
                if (char.IsLetterOrDigit(ch) || ch == '\'' || ch == '’') { sb.Append(ch == '’' ? '\'' : ch); continue; }
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
            }
        }

        /// <summary>True when lines sit on two sides of the column (a duet or split-off responses).</summary>
        private bool IsDuet
        {
            get { return _agentSide.Count > 0 || _responseLines.Count > 0; }
        }

        /// <summary>Alignment of one line: the user's alignment, or its singer's side in a duet.</summary>
        private string LineAlign(int index)
        {
            if (!IsDuet) return _style.Alignment;
            string primary = _style.Alignment == "right" ? "right" : "left";
            string secondary = primary == "right" ? "left" : "right";
            if (_responseLines.Contains(index)) return secondary;
            string agent = _lines[index].Agent;
            int side;
            return agent != null && _agentSide.TryGetValue(agent, out side) && side == 1 ? secondary : primary;
        }

        public void SetStyle(WallpaperLyricsStyle style)
        {
            _style = style ?? new WallpaperLyricsStyle();
            if (!_style.Enabled) ClearTextures();
        }

        public void SetPlayback(MediaTimelineSnapshot timeline)
        {
            _timeline = timeline ?? new MediaTimelineSnapshot();
        }

        /// <summary>Draws onto <paramref name="rtv"/>, blending over the already rendered wallpaper.</summary>
        public void Render(ID3D11RenderTargetView rtv, int screenWidth, int screenHeight, float delta, bool hdr, float hdrPaperWhite)
        {
            if (!_style.Enabled || _lines.Count == 0 || screenWidth <= 0 || screenHeight <= 0)
            {
                _visibility = 0f;
                return;
            }

            float frameAlpha = 1f - (float)Math.Pow(1.0 - 0.12, delta * 60.0);
            bool wantVisible = !(_style.HideWhenPaused && !_timeline.IsPlaying);
            _visibility += ((wantVisible ? 1f : 0f) - _visibility) * frameAlpha;
            if (_visibility < 0.01f) return;

            float scale = Math.Min(screenWidth, screenHeight) / 1080f;
            float textPx = Math.Max(10f, _style.TextSize * 2f * scale);
            float margin = Math.Max(textPx, screenWidth * 0.05f);
            float columnWidth = Math.Min(screenWidth - 2f * margin, textPx * 30f);
            // Left/right lyrics share the screen with desktop widgets: keep them to one side and
            // let long lines wrap onto a second row instead of running across the screen.
            if (_style.Alignment == "left" || _style.Alignment == "right")
            {
                columnWidth = Math.Min(columnWidth, screenWidth * SideColumnFraction);
            }
            int maxWidth = (int)Math.Max(1f, columnWidth);
            string key = maxWidth + "|" + textPx + "|" + _style.Weight + "|" + _style.Font + "|" + _style.Alignment + "|" + _style.Shadow;
            if (key != _layoutKey)
            {
                ClearTextures();
                _anim.Clear(); // snap to the new layout
                _layoutKey = key;
            }

            float dt = Math.Max(0f, Math.Min(0.1f, delta));
            long position = CurrentPositionMs();
            int active = -1;
            for (int i = _lines.Count - 1; i >= 0; i--)
            {
                if (_lines[i].Timestamp <= position) { active = i; break; }
            }

            // Several lines can sound at once (duets, call-and-response, overlapping parts): the
            // newest started line plus any earlier one that has not finished yet. The list scrolls
            // to the earliest of them, like Apple Music.
            var activeSet = new HashSet<int>();
            if (active >= 0 && !IsInGap(active, position)) activeSet.Add(active);
            for (int i = active - 1; i >= 0 && i >= active - MaxOverlapLines; i--)
            {
                LyricsLine prev = _lines[i];
                long end = Math.Max(prev.EndTimestamp, prev.BackgroundEndTimestamp);
                if (end > prev.Timestamp && position < end) activeSet.Add(i);
            }
            int anchor = Math.Max(0, active);
            foreach (int i in activeSet) anchor = Math.Min(anchor, i);
            float gap = textPx * 0.45f;

            // Instrumental intro or long break: Apple Music's three dots take the active slot,
            // between the last sung line and the next one.
            int dotsAfter = NoDots;
            long dotsFrom = 0, dotsTo = 0;
            if (active < 0)
            {
                if (_lines[0].Timestamp >= IntroDotsMinMs)
                {
                    dotsAfter = -1;
                    dotsTo = _lines[0].Timestamp;
                }
            }
            else if (active + 1 < _lines.Count)
            {
                long end = 0;
                for (int i = active; i >= 0 && i >= active - MaxOverlapLines; i--)
                {
                    end = Math.Max(end, Math.Max(_lines[i].EndTimestamp, _lines[i].BackgroundEndTimestamp));
                }
                long next = _lines[active + 1].Timestamp;
                if (end > _lines[active].Timestamp && next - end >= GapDotsMinMs && position >= end + 400)
                {
                    dotsAfter = active;
                    dotsFrom = end + 400;
                    dotsTo = next;
                }
            }
            if (dotsAfter != NoDots)
            {
                activeSet.Clear();
                anchor = dotsAfter + 1;
            }

            bool anchorChanged = false;
            float enterShift = 0f;
            int direction = 0;
            if (anchor != _anchorIndex)
            {
                int previous = _anchorIndex;
                _anchorIndex = anchor;
                if (previous >= 0 && Math.Abs(previous - anchor) <= 3 && _anim.Count > 0)
                {
                    anchorChanged = true;
                    direction = anchor > previous ? 1 : -1;
                    // Lines entering the window start where the old layout would have put them.
                    enterShift = DistanceBetween(previous, anchor, textPx, maxWidth, gap);
                }
                else
                {
                    _anim.Clear(); // first show or a seek: no animation
                }
            }

            int context = Math.Max(0, Math.Min(3, _style.ContextLines));
            int first = Math.Max(0, anchor - context - 1);
            int last = Math.Min(_lines.Count - 1, Math.Max(anchor + context + 1, active + 1));

            // Target layout around the anchor line (y-down screen coordinates, unscaled heights).
            var tops = new Dictionary<int, float>();
            LineTexture anchorTex = ObtainTexture(anchor, textPx, maxWidth);
            if (anchorTex == null) return;
            float vpos = Math.Max(0.05f, Math.Min(0.95f, _style.VerticalPosition));
            float anchorTop;
            float cursor;
            float dotsTop = 0f;
            if (dotsAfter != NoDots)
            {
                // The dots sit centred on the active slot; the next line waits just below them.
                float dotsH = DotsBlockHeight(textPx);
                dotsTop = screenHeight * vpos - dotsH / 2f;
                anchorTop = dotsTop + dotsH + gap;
                cursor = dotsTop;
            }
            else
            {
                anchorTop = screenHeight * vpos - anchorTex.Height / 2f;
                cursor = anchorTop;
            }
            tops[anchor] = anchorTop;
            for (int i = anchor - 1; i >= first; i--)
            {
                LineTexture tex = ObtainTexture(i, textPx, maxWidth);
                if (tex == null) break;
                cursor -= gap + tex.Height;
                tops[i] = cursor;
            }
            cursor = anchorTop + anchorTex.Height;
            for (int i = anchor + 1; i <= last; i++)
            {
                LineTexture tex = ObtainTexture(i, textPx, maxWidth);
                if (tex == null) break;
                tops[i] = cursor + gap;
                cursor += gap + tex.Height;
            }

            float r = _style.Color.R / 255f;
            float g = _style.Color.G / 255f;
            float b = _style.Color.B / 255f;
            float rgbScale = 1f;
            if (hdr)
            {
                r = SrgbToLinear(r);
                g = SrgbToLinear(g);
                b = SrgbToLinear(b);
                rgbScale = hdrPaperWhite;
            }
            float globalAlpha = Math.Max(0f, Math.Min(1f, _style.Opacity)) * _visibility;
            float fade = 1f - (float)Math.Pow(1.0 - FadeRate, dt * 60.0);

            BeginDraw(rtv, screenWidth, screenHeight);
            try
            {
                foreach (KeyValuePair<int, float> entry in tops)
                {
                    int index = entry.Key;
                    float targetY = entry.Value;
                    LineTexture tex;
                    if (!_textures.TryGetValue(index, out tex)) continue;
                    int distance = Math.Abs(index - anchor);
                    bool isActive = activeSet.Contains(index);

                    // Delay grows with distance in the direction of travel, so the list ripples.
                    float stagger = direction > 0 ? Math.Max(0, index - anchor) * StaggerSeconds
                        : direction < 0 ? Math.Max(0, anchor - index) * StaggerSeconds
                        : 0f;

                    LineAnim a;
                    if (!_anim.TryGetValue(index, out a))
                    {
                        float startY = targetY + (anchorChanged ? enterShift : 0f);
                        a = new LineAnim { Y = startY, LeadY = startY, SpringTargetY = startY, PendingY = targetY, Delay = anchorChanged ? stagger : 0f };
                        if (isActive) a.Scale = 1f;
                        a.Edge = EdgeTarget(index, anchor, context, isActive); // lines enter already melted
                        _anim[index] = a;
                    }
                    else if (Math.Abs(a.PendingY - targetY) > 0.5f)
                    {
                        a.PendingY = targetY;
                        a.Delay = anchorChanged ? stagger : 0f;
                    }

                    if (a.Delay > 0f) a.Delay -= dt;
                    if (a.Delay <= 0f) a.SpringTargetY = a.PendingY;
                    StepSpring(ref a.LeadY, ref a.LeadVelocity, a.SpringTargetY, LeadOmega * LeadOmega, 2f * LeadOmega, dt);
                    StepSpring(ref a.Y, ref a.VelocityY, a.LeadY, MoveOmega * MoveOmega, 2f * MoveOmega, dt);
                    StepSpring(ref a.Scale, ref a.VelocityScale, isActive ? 1f : InactiveScale, ScaleOmega * ScaleOmega, 2f * ScaleOmega, dt);

                    float targetAlpha;
                    if (isActive) targetAlpha = 1f;
                    else if (distance == 0) targetAlpha = 0.42f;
                    else if (distance <= context) targetAlpha = Math.Max(0.12f, 0.34f - 0.07f * (distance - 1));
                    else targetAlpha = 0f;
                    float targetBlur = isActive || distance == 0 ? 0f : Math.Min(textPx * 0.12f, textPx * 0.035f * distance);
                    a.Alpha += (targetAlpha - a.Alpha) * fade;
                    a.Blur += (targetBlur - a.Blur) * fade;
                    a.GlowLevel += ((isActive ? 1f : 0f) - a.GlowLevel) * fade;
                    a.Edge += (EdgeTarget(index, anchor, context, isActive) - a.Edge) * fade;
                    if (a.Alpha < 0.01f) continue;

                    float x = LineX(screenWidth, margin, maxWidth, tex);
                    float s = a.Scale;
                    int pad = (tex.Width - maxWidth) / 2;
                    float originX = tex.Align == "left" ? x + pad
                        : tex.Align == "right" ? x + tex.Width - pad
                        : x + tex.Width / 2f;
                    float originY = a.Y + tex.Height / 2f;
                    var dst = new Vector4(
                        originX + (x - originX) * s,
                        originY + (a.Y - originY) * s,
                        tex.Width * s,
                        tex.Height * s);

                    bool sweeping = isActive && _style.WordSweep && HasSegments(tex);
                    float lineAlpha = a.Alpha * globalAlpha;
                    DrawLine(tex, dst, r, g, b, lineAlpha, rgbScale, a.Blur / Math.Max(0.1f, s),
                        sweeping ? SungDimAlpha : 1f, textPx * 0.05f, sweeping, position, textPx * 0.6f,
                        _style.Glow * a.GlowLevel, textPx * GlowRadiusEm, screenWidth, screenHeight,
                        a.Edge * textPx * EdgeBlurEm / Math.Max(0.1f, s));
                }

                DrawDots(dotsAfter, dotsTop, dotsFrom, dotsTo, position, dt, textPx, margin, maxWidth,
                    r, g, b, rgbScale, globalAlpha, screenWidth, screenHeight);
            }
            finally
            {
                EndDraw();
            }

            EvictTextures(anchor - context - 3, Math.Max(anchor + context + 3, last + 2));
        }

        /// <summary>
        /// -1 for the top row of the visible block, +1 for the bottom row (and for the rows just
        /// outside it, which are fading in or out), 0 inside the block. A single-line view has
        /// no rows to melt.
        /// </summary>
        private static float EdgeTarget(int index, int anchor, int context, bool isActive)
        {
            if (context < 1 || isActive) return 0f;
            if (index <= anchor - context) return -1f;
            if (index >= anchor + context) return 1f;
            return 0f;
        }

        private static float DotSize(float textPx)
        {
            return textPx * 0.6f;
        }

        private static float DotsBlockHeight(float textPx)
        {
            return textPx * 1.25f;
        }

        /// <summary>
        /// Apple Music style waiting dots: three dots fill in one after another over the intro or
        /// break, breathe gently, then swell and shrink away just before the next line.
        /// </summary>
        private void DrawDots(int dotsAfter, float dotsTop, long from, long to, long position, float dt,
            float textPx, float margin, int maxWidth, float r, float g, float b, float rgbScale,
            float globalAlpha, int screenWidth, int screenHeight)
        {
            bool showing = dotsAfter != NoDots;
            if (showing)
            {
                if (_dotsSlot != dotsAfter || _dotsLevel <= 0.01f)
                {
                    // A new intro/break: appear in place (the lines move around them).
                    _dotsSlot = dotsAfter;
                    _dotsY = _dotsLead = dotsTop;
                    _dotsVelocity = _dotsLeadVelocity = 0f;
                }
                _dotsFrom = from;
                _dotsTo = to;
                _dotsAlign = LineAlign(Math.Min(_lines.Count - 1, dotsAfter + 1));
                StepSpring(ref _dotsLead, ref _dotsLeadVelocity, dotsTop, LeadOmega * LeadOmega, 2f * LeadOmega, dt);
                StepSpring(ref _dotsY, ref _dotsVelocity, _dotsLead, MoveOmega * MoveOmega, 2f * MoveOmega, dt);
            }
            // Fade in over ~0.3 s; once the line starts, the exit below has already shrunk them.
            float rate = 1f - (float)Math.Pow(1.0 - 0.12, dt * 60.0);
            _dotsLevel += ((showing ? 1f : 0f) - _dotsLevel) * rate;
            if (_dotsLevel < 0.01f) { _dotsSlot = NoDots; return; }

            long span = Math.Max(1, _dotsTo - _dotsFrom);
            const long ExitMs = 650;
            float progress = Clamp01((position - _dotsFrom) / (float)Math.Max(1, span - ExitMs));
            // Breathing, then a short swell and shrink right before the line comes in.
            float breathe = 1f + 0.07f * (float)Math.Sin(position / 1000.0 * Math.PI * 2.0 / 2.4);
            float exitT = Clamp01((position - (_dotsTo - ExitMs)) / (float)ExitMs);
            float exitScale = exitT < 0.35f
                ? 1f + 0.18f * SmoothStep(exitT / 0.35f)
                : 1.18f * (1f - SmoothStep((exitT - 0.35f) / 0.65f));
            float groupScale = breathe * exitScale * (0.6f + 0.4f * _dotsLevel);
            float groupAlpha = _dotsLevel * (1f - SmoothStep(Math.Max(0f, exitT - 0.5f) / 0.5f));
            if (groupScale <= 0.01f || groupAlpha <= 0.01f) return;

            LineTexture dot = ObtainDotTexture(textPx);
            if (dot == null) return;
            float size = DotSize(textPx);
            float spacing = size * 0.55f;
            float groupWidth = 3f * size + 2f * spacing;
            float columnLeft;
            switch (_style.Alignment)
            {
                case "left": columnLeft = margin; break;
                case "right": columnLeft = screenWidth - margin - maxWidth; break;
                default: columnLeft = (screenWidth - maxWidth) / 2f; break;
            }
            // Grow from the aligned edge, like the lines do.
            float originX = _dotsAlign == "left" ? columnLeft
                : _dotsAlign == "right" ? columnLeft + maxWidth
                : columnLeft + maxWidth / 2f;
            float groupLeft = _dotsAlign == "left" ? columnLeft
                : _dotsAlign == "right" ? columnLeft + maxWidth - groupWidth
                : columnLeft + (maxWidth - groupWidth) / 2f;
            float centerY = _dotsY + DotsBlockHeight(textPx) / 2f;
            float texScale = dot.Height / (float)Math.Max(1, dot.Width); // square, kept for clarity

            for (int k = 0; k < 3; k++)
            {
                float fill = SmoothStep(Clamp01(progress * 3f - k));
                float alpha = (0.28f + 0.72f * fill) * groupAlpha * globalAlpha;
                float cx = groupLeft + size / 2f + k * (size + spacing);
                cx = originX + (cx - originX) * groupScale;
                float drawn = dot.Width * groupScale;
                var dst = new Vector4(cx - drawn / 2f, centerY - drawn / 2f, drawn, drawn * texScale);
                DrawLine(dot, dst, r, g, b, alpha, rgbScale, 0f, 1f, 0f, false, position, 0f,
                    _style.Glow * fill * 0.8f, textPx * GlowRadiusEm, screenWidth, screenHeight);
            }
        }

        private LineTexture ObtainDotTexture(float textPx)
        {
            if (_dotTexture != null && _dotTexturePx == textPx) return _dotTexture;
            if (_dotTexture != null) { try { _dotTexture.Dispose(); } catch { } _dotTexture = null; }
            try
            {
                float size = DotSize(textPx);
                float shadowRadius = _style.Shadow ? textPx * 0.22f : 0f;
                int pad = (int)Math.Ceiling(Math.Max(textPx * 0.38f, shadowRadius * 1.6f));
                int side = (int)Math.Ceiling(size) + pad * 2;
                var tex = new LineTexture { Width = side, Height = side, Align = "center" };
                using (var bmp = new Bitmap(side, side, PixelFormat.Format32bppArgb))
                {
                    using (Graphics gr = Graphics.FromImage(bmp))
                    {
                        gr.Clear(Color.Transparent);
                        gr.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        gr.FillEllipse(Brushes.White, pad, pad, size, size);
                    }
                    byte[] pixels = ComposePremultiplied(bmp, shadowRadius, textPx * 0.06f, textPx * GlowRadiusEm);
                    UploadTexture(tex, pixels, side, side);
                }
                _dotTexture = tex;
                _dotTexturePx = textPx;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Lyrics dot texture failed", ex);
            }
            return _dotTexture;
        }

        private static float Clamp01(float v)
        {
            return v < 0f ? 0f : v > 1f ? 1f : v;
        }

        private static float SmoothStep(float t)
        {
            t = Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        /// <summary>Damped spring step (semi-implicit Euler, sub-stepped for stability).</summary>
        private static void StepSpring(ref float x, ref float v, float target, float stiffness, float damping, float dt)
        {
            if (dt <= 0f) return;
            int steps = Math.Max(1, (int)Math.Ceiling(dt * 240f));
            float h = dt / steps;
            for (int i = 0; i < steps; i++)
            {
                float accel = -stiffness * (x - target) - damping * v;
                v += accel * h;
                x += v * h;
            }
            if (Math.Abs(x - target) < 0.001f && Math.Abs(v) < 0.001f)
            {
                x = target;
                v = 0f;
            }
        }

        private float LineX(int screenWidth, float margin, int maxWidth, LineTexture tex)
        {
            // Every texture spans the whole column (plus padding) with its line's alignment baked
            // in, so all lines share the column's left edge.
            int pad = (tex.Width - maxWidth) / 2;
            float columnLeft;
            switch (_style.Alignment)
            {
                case "left": columnLeft = margin; break;
                case "right": columnLeft = screenWidth - margin - maxWidth; break;
                default: columnLeft = (screenWidth - maxWidth) / 2f; break;
            }
            return (float)Math.Round(columnLeft - pad);
        }

        private static bool HasSegments(LineTexture tex)
        {
            for (int i = 0; i < tex.Rows.Count; i++) if (tex.Rows[i].Segments.Count > 0) return true;
            return false;
        }

        private long CurrentPositionMs()
        {
            long pos = _timeline.PositionAt(DateTime.UtcNow) + _style.OffsetMs;
            return _timeline.IsPlaying ? pos + LookaheadMs : pos;
        }

        /// <summary>True during a long instrumental break after <paramref name="index"/> finished.</summary>
        private bool IsInGap(int index, long position)
        {
            LyricsLine line = _lines[index];
            long end = Math.Max(line.EndTimestamp, line.BackgroundEndTimestamp);
            if (end <= line.Timestamp) return false;
            long next = index + 1 < _lines.Count ? _lines[index + 1].Timestamp : long.MaxValue;
            return position > end + 2500 && next - position > 2000;
        }

        private float DistanceBetween(int from, int to, float textPx, int maxWidth, float gap)
        {
            if (from == to) return 0f;
            int lo = Math.Min(from, to);
            int hi = Math.Max(from, to);
            LineTexture loTex = ObtainTexture(lo, textPx, maxWidth);
            if (loTex == null) return 0f;
            float distance = loTex.Height / 2f;
            for (int i = lo + 1; i < hi; i++)
            {
                LineTexture mid = ObtainTexture(i, textPx, maxWidth);
                distance += gap + (mid != null ? mid.Height : 0);
            }
            LineTexture hiTex = ObtainTexture(hi, textPx, maxWidth);
            if (hiTex == null) return 0f;
            distance += gap + hiTex.Height / 2f;
            // Moving forward: the new anchor starts lower on screen and scrolls up.
            return to > from ? distance : -distance;
        }

        private const float SweepNone = -1e6f;
        private const float SweepAll = 1e6f;

        /// <summary>Sweep edge x in texture pixels; rows without timed words count as fully sung.</summary>
        private static float SweepPosition(Row row, long position)
        {
            if (row.Segments.Count == 0) return SweepAll;
            if (position < row.Segments[0].StartMs) return SweepNone;
            float x = row.Left;
            for (int i = 0; i < row.Segments.Count; i++)
            {
                Segment seg = row.Segments[i];
                if (position >= seg.EndMs)
                {
                    x = seg.Right;
                }
                else if (position >= seg.StartMs)
                {
                    long span = Math.Max(1, seg.EndMs - seg.StartMs);
                    float t = (float)(position - seg.StartMs) / span;
                    return seg.Left + (seg.Right - seg.Left) * t;
                }
                else
                {
                    break;
                }
            }
            if (position >= row.Segments[row.Segments.Count - 1].EndMs) return SweepAll;
            return x;
        }

        /// <summary>
        /// Long held words get an extra glow that swells while the word is sung and fades out
        /// shortly after. Returns (intensity, word rect in texture pixels), strongest first.
        /// </summary>
        private static List<KeyValuePair<float, RectangleF>> HeldWordGlows(LineTexture tex, long position)
        {
            var result = new List<KeyValuePair<float, RectangleF>>();
            const float fadeOutMs = 600f;
            for (int ri = 0; ri < tex.Rows.Count; ri++)
            {
                Row row = tex.Rows[ri];
                for (int si = 0; si < row.Segments.Count; si++)
                {
                    Segment seg = row.Segments[si];
                    if (position < seg.StartMs || position > seg.EndMs + fadeOutMs) continue;
                    float duration = seg.EndMs - seg.StartMs;
                    float emphasis = Math.Max(0f, Math.Min(1f, (duration - 350f) / 1150f));
                    if (emphasis <= 0f) continue;
                    float rise = Math.Min(1f, (position - seg.StartMs) / Math.Min(duration, 700f));
                    float fall = position > seg.EndMs ? 1f - (position - seg.EndMs) / fadeOutMs : 1f;
                    float intensity = emphasis * rise * fall;
                    if (intensity <= 0.01f) continue;
                    result.Add(new KeyValuePair<float, RectangleF>(intensity,
                        RectangleF.FromLTRB(seg.Left, row.Top, seg.Right, row.Bottom)));
                }
            }
            result.Sort((x, y) => y.Key.CompareTo(x.Key));
            return result;
        }

        // region D3D drawing

        private void BeginDraw(ID3D11RenderTargetView rtv, int screenWidth, int screenHeight)
        {
            _context.OMSetRenderTargets(rtv);
            _context.OMSetBlendState(_blend);
            _context.RSSetViewport(new Viewport(0, 0, screenWidth, screenHeight));
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            _context.IASetInputLayout(null);
            _context.VSSetShader(_vs);
            _context.PSSetShader(_ps);
            _context.VSSetConstantBuffer(0, _cb);
            _context.PSSetConstantBuffer(0, _cb);
            _context.PSSetSampler(0, _sampler);
        }

        private void EndDraw()
        {
            _context.PSSetShaderResource(0, null);
            _context.OMSetBlendState(null);
        }

        /// <summary>
        /// Draws a whole line texture into <paramref name="dst"/>. When <paramref name="sweeping"/>,
        /// the shader lights each row up to its sweep edge and dims the rest to <paramref name="unsungAlpha"/>.
        /// </summary>
        private unsafe void DrawLine(
            LineTexture tex, Vector4 dst,
            float r, float g, float b, float alpha, float rgbScale,
            float blurTexels, float unsungAlpha, float liftTexels,
            bool sweeping, long position, float featherTexels,
            float glowStrength, float glowRadiusTexels, int screenWidth, int screenHeight,
            float edgeBlurTexels = 0f)
        {
            if (alpha <= 0f || dst.Z <= 0f || dst.W <= 0f) return;
            float u0 = 0f, u1 = 1f;
            if (tex.DrawRight > tex.DrawLeft)
            {
                u0 = tex.DrawLeft / tex.Width;
                u1 = tex.DrawRight / tex.Width;
            }
            var p = new SpriteParams
            {
                Dst = new Vector4(dst.X + dst.Z * u0, dst.Y, dst.Z * (u1 - u0), dst.W),
                Uv = new Vector4(u0, 0f, u1, 1f),
                Tint = new Vector4(r * alpha, g * alpha, b * alpha, alpha),
                ScreenW = screenWidth,
                ScreenH = screenHeight,
                RgbScale = rgbScale,
                Blur = blurTexels,
                Tex = new Vector4(tex.Width, tex.Height, unsungAlpha, sweeping ? liftTexels : 0f),
                Sweep = new Vector4(featherTexels, 0f, sweeping ? 1f : 0f, tex.RowPad),
                // The ramp spans the text itself, not the padding around it.
                Edge = new Vector4(edgeBlurTexels, tex.Pad, Math.Max(tex.Pad + 1f, tex.Height - tex.Pad), 0f)
            };
            if (sweeping)
            {
                int count = Math.Min(MaxSweepRows, tex.Rows.Count);
                for (int i = 0; i < count; i++)
                {
                    Row row = tex.Rows[i];
                    p.Rows[i * 4] = row.Top;
                    p.Rows[i * 4 + 1] = row.Bottom;
                    p.Rows[i * 4 + 2] = SweepPosition(row, position);
                }
                p.Sweep.Y = count;
            }
            if (glowStrength > 0.005f)
            {
                p.Glow = new Vector4(glowStrength * GlowBase, 0f, 0f, glowRadiusTexels);
                if (sweeping)
                {
                    List<KeyValuePair<float, RectangleF>> held = HeldWordGlows(tex, position);
                    int n = Math.Min(MaxGlowSegments, held.Count);
                    for (int i = 0; i < n; i++)
                    {
                        RectangleF rect = held[i].Value;
                        p.GlowSegs[i * 8] = rect.Left;
                        p.GlowSegs[i * 8 + 1] = rect.Right;
                        p.GlowSegs[i * 8 + 2] = rect.Top;
                        p.GlowSegs[i * 8 + 3] = rect.Bottom;
                        p.GlowSegs[i * 8 + 4] = held[i].Key * glowStrength;
                    }
                    p.Glow.Y = n;
                }
            }
            _context.UpdateSubresource(p, _cb);
            _context.PSSetShaderResource(0, tex.Srv);
            _context.Draw(4, 0);
        }

        // region Line textures

        private LineTexture ObtainTexture(int index, float textPx, int maxWidth)
        {
            LineTexture existing;
            if (_textures.TryGetValue(index, out existing)) return existing;
            if (index < 0 || index >= _lines.Count) return null;
            LineTexture created = null;
            try
            {
                created = CreateLineTexture(_lines[index], LineAlign(index), textPx, maxWidth);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Lyrics line texture failed", ex);
            }
            if (created == null) return null;
            _textures[index] = created;
            return created;
        }

        private LineTexture CreateLineTexture(LyricsLine line, string lineAlign, float textPx, int maxWidth)
        {
            string mainText = line.Text ?? "";
            string bgText = line.Background;
            bool hasMain = !string.IsNullOrWhiteSpace(mainText);
            bool hasBg = !string.IsNullOrWhiteSpace(bgText);
            if (!hasMain && !hasBg) return null;

            StringAlignment align = lineAlign == "left" ? StringAlignment.Near
                : lineAlign == "right" ? StringAlignment.Far
                : StringAlignment.Center;
            int wrapMax = IsDuet ? (int)(maxWidth * DuetWrapFraction) : maxWidth;
            float shadowRadius = _style.Shadow ? textPx * 0.22f : 0f;
            // Room for the drop shadow and the glow halo baked into the texture.
            int pad = (int)Math.Ceiling(Math.Max(textPx * 0.38f, shadowRadius * 1.6f));

            using (var format = (StringFormat)StringFormat.GenericTypographic.Clone())
            // Background vocals use the same weight as the main line, just smaller.
            using (Font mainFont = CreateFont(mainText + (bgText ?? ""), textPx, _style.Weight, _style.Font))
            using (Font bgFont = CreateFont(bgText ?? mainText, textPx * 0.72f, _style.Weight, _style.Font))
            using (var measureBmp = new Bitmap(1, 1, PixelFormat.Format32bppArgb))
            using (Graphics mg = Graphics.FromImage(measureBmp))
            {
                format.Alignment = align;
                format.LineAlignment = StringAlignment.Near;
                format.Trimming = StringTrimming.None;
                // No MeasureTrailingSpaces: a space at a wrap point would push right-aligned rows inward.
                format.FormatFlags = (format.FormatFlags & ~StringFormatFlags.MeasureTrailingSpaces) & ~StringFormatFlags.LineLimit;
                mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                float mainW = hasMain ? BalancedWrapWidth(mg, mainText, mainFont, wrapMax, format, textPx) : wrapMax;
                float bgW = hasBg ? BalancedWrapWidth(mg, bgText, bgFont, wrapMax, format, textPx * 0.72f) : wrapMax;
                float mainH = hasMain ? (float)Math.Ceiling(mg.MeasureString(mainText, mainFont, new SizeF(mainW, 100000f), format).Height) : 0f;
                float bgH = hasBg ? (float)Math.Ceiling(mg.MeasureString(bgText, bgFont, new SizeF(bgW, 100000f), format).Height) : 0f;
                float bgGap = hasMain && hasBg ? textPx * 0.15f : 0f;
                int width = maxWidth + pad * 2;
                int height = Math.Max(1, (int)Math.Ceiling(mainH + bgGap + bgH) + pad * 2);
                float shadowPad = shadowRadius * 1.2f;

                var result = new LineTexture { Width = width, Height = height, Align = lineAlign, RowPad = shadowPad, Pad = pad };
                // The narrower wrap box sits on the aligned side of the full-width column.
                var mainRect = new RectangleF(pad + AlignOffset(lineAlign, maxWidth, mainW), pad, mainW, mainH + textPx);
                var bgRect = new RectangleF(pad + AlignOffset(lineAlign, maxWidth, bgW), pad + mainH + bgGap, bgW, bgH + textPx);

                using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.Transparent);
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        if (hasMain)
                        {
                            g.DrawString(mainText, mainFont, Brushes.White, mainRect, format);
                            result.Rows.AddRange(BuildRows(g, mainText, mainFont, mainRect, format, line.Words, shadowPad, textPx));
                        }
                        if (hasBg)
                        {
                            using (var bgBrush = new SolidBrush(Color.FromArgb(210, 255, 255, 255)))
                            {
                                g.DrawString(bgText, bgFont, bgBrush, bgRect, format);
                            }
                            result.Rows.AddRange(BuildRows(g, bgText, bgFont, bgRect, format, line.BackgroundWords, shadowPad, textPx * 0.72f));
                        }
                    }

                    byte[] pixels = ComposePremultiplied(bmp, shadowRadius, textPx * 0.06f, textPx * GlowRadiusEm);
                    UploadTexture(result, pixels, width, height);
                }

                // Rows are already widened by shadowPad; measure from the glyphs themselves.
                float inkLeft = float.MaxValue, inkRight = float.MinValue;
                for (int i = 0; i < result.Rows.Count; i++)
                {
                    inkLeft = Math.Min(inkLeft, result.Rows[i].Left + shadowPad);
                    inkRight = Math.Max(inkRight, result.Rows[i].Right - shadowPad);
                }
                if (inkRight > inkLeft)
                {
                    float spill = pad + textPx * (EdgeBlurEm + 0.12f);
                    result.DrawLeft = (float)Math.Max(0.0, Math.Floor(inkLeft - spill));
                    result.DrawRight = (float)Math.Min(width, Math.Ceiling(inkRight + spill));
                }
                return result;
            }
        }

        private static float AlignOffset(string align, int columnWidth, float boxWidth)
        {
            float spare = Math.Max(0f, columnWidth - boxWidth);
            switch (align)
            {
                case "left": return 0f;
                case "right": return spare;
                default: return spare / 2f;
            }
        }

        /// <summary>
        /// Width to wrap <paramref name="text"/> at so its rows come out about equally long
        /// ("how you pick me up, pull 'em down," / "turn me 'round, oh, it just makes sense")
        /// instead of a full row followed by a short leftover. Never wider than <paramref name="maxWidth"/>.
        /// </summary>
        private static float BalancedWrapWidth(Graphics g, string text, Font font, int maxWidth, StringFormat format, float fontPx)
        {
            int chars, rows;
            var unbounded = new SizeF(100000f, 100000f);
            float single = g.MeasureString(text, font, unbounded, format, out chars, out rows).Width;
            if (single <= maxWidth) return maxWidth;

            var full = new SizeF(maxWidth, 100000f);
            g.MeasureString(text, font, full, format, out chars, out rows);
            int targetRows = Math.Max(1, rows);
            float width = Math.Min(maxWidth, single / targetRows + fontPx);
            while (width < maxWidth)
            {
                g.MeasureString(text, font, new SizeF(width, 100000f), format, out chars, out rows);
                if (rows <= targetRows) return (float)Math.Ceiling(width);
                width += fontPx * 0.5f;
            }
            return maxWidth;
        }

        /// <summary>
        /// Measures each glyph, groups glyphs into visual rows and maps timed words onto row x-ranges.
        /// </summary>
        private static List<Row> BuildRows(Graphics g, string text, Font font, RectangleF rect, StringFormat format, List<LyricsWord> words, float shadowPad, float fontPx)
        {
            int n = text.Length;
            var charRects = new RectangleF?[n];
            var indices = new List<int>();
            for (int i = 0; i < n; i++)
            {
                if (char.IsWhiteSpace(text[i]) || char.IsLowSurrogate(text[i])) continue;
                indices.Add(i);
            }

            const int batch = 32; // GDI+ limit for SetMeasurableCharacterRanges
            for (int start = 0; start < indices.Count; start += batch)
            {
                int count = Math.Min(batch, indices.Count - start);
                var ranges = new CharacterRange[count];
                for (int k = 0; k < count; k++)
                {
                    int idx = indices[start + k];
                    int len = char.IsHighSurrogate(text[idx]) && idx + 1 < n ? 2 : 1;
                    ranges[k] = new CharacterRange(idx, len);
                }
                using (var f = (StringFormat)format.Clone())
                {
                    f.SetMeasurableCharacterRanges(ranges);
                    Region[] regions = g.MeasureCharacterRanges(text, font, rect, f);
                    for (int k = 0; k < regions.Length; k++)
                    {
                        RectangleF bounds = regions[k].GetBounds(g);
                        regions[k].Dispose();
                        if (bounds.Width > 0 && bounds.Height > 0) charRects[indices[start + k]] = bounds;
                    }
                }
            }

            // Group glyphs into rows (they come in reading order).
            var rows = new List<Row>();
            var charRow = new int[n];
            for (int i = 0; i < n; i++) charRow[i] = -1;
            Row currentRow = null;
            float rowCenter = 0f;
            for (int i = 0; i < n; i++)
            {
                if (!charRects[i].HasValue) continue;
                RectangleF cr = charRects[i].Value;
                float center = cr.Top + cr.Height / 2f;
                if (currentRow == null || Math.Abs(center - rowCenter) > fontPx * 0.5f)
                {
                    currentRow = new Row { Top = cr.Top, Bottom = cr.Bottom, Left = cr.Left, Right = cr.Right };
                    rowCenter = center;
                    rows.Add(currentRow);
                }
                else
                {
                    currentRow.Top = Math.Min(currentRow.Top, cr.Top);
                    currentRow.Bottom = Math.Max(currentRow.Bottom, cr.Bottom);
                    currentRow.Left = Math.Min(currentRow.Left, cr.Left);
                    currentRow.Right = Math.Max(currentRow.Right, cr.Right);
                }
                charRow[i] = rows.Count - 1;
            }

            if (words != null)
            {
                for (int w = 0; w < words.Count; w++)
                {
                    LyricsWord word = words[w];
                    int s = Math.Max(0, Math.Min(n, word.StartOffset));
                    int e = Math.Max(0, Math.Min(n, word.EndOffset));
                    int rowIdx = -1;
                    float left = float.MaxValue, right = float.MinValue;
                    for (int i = s; i < e; i++)
                    {
                        if (!charRects[i].HasValue) continue;
                        if (rowIdx < 0) rowIdx = charRow[i];
                        else if (charRow[i] != rowIdx) break;
                        left = Math.Min(left, charRects[i].Value.Left);
                        right = Math.Max(right, charRects[i].Value.Right);
                    }
                    if (rowIdx < 0 || right <= left) continue;
                    rows[rowIdx].Segments.Add(new Segment
                    {
                        Left = left,
                        Right = right,
                        StartMs = word.StartTimeMs,
                        EndMs = Math.Max(word.EndTimeMs, word.StartTimeMs + 1)
                    });
                }
            }

            // Extend each row so the swept region also covers the glyphs' baked-in shadow.
            for (int i = 0; i < rows.Count; i++)
            {
                Row row = rows[i];
                row.Top -= shadowPad;
                row.Bottom += shadowPad;
                row.Left -= shadowPad;
                row.Right += shadowPad;
                row.Segments.Sort(delegate(Segment a, Segment b) { return a.StartMs.CompareTo(b.StartMs); });
            }
            return rows;
        }

        /// <summary>
        /// Turns the white-on-transparent text bitmap into premultiplied BGRA with a soft drop shadow
        /// (white text over a blurred black shadow), ready to be tinted in the shader. Red and blue
        /// hold the text coverage; green holds a wide blur of it, the glow halo the shader adds.
        /// </summary>
        private static unsafe byte[] ComposePremultiplied(Bitmap bmp, float shadowRadius, float shadowDy, float glowRadius)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            var textA = new float[w * h];
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    byte* row = (byte*)data.Scan0 + y * data.Stride;
                    int o = y * w;
                    for (int x = 0; x < w; x++) textA[o + x] = row[x * 4 + 3] / 255f;
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            float[] shadowA = null;
            if (shadowRadius > 0.5f)
            {
                shadowA = new float[w * h];
                int dy = (int)Math.Round(shadowDy);
                for (int y = 0; y < h; y++)
                {
                    int sy = y - dy;
                    if (sy < 0 || sy >= h) continue;
                    Array.Copy(textA, sy * w, shadowA, y * w, w);
                }
                int radius = Math.Max(1, (int)Math.Round(shadowRadius * 0.5f));
                var tmp = new float[w * h];
                for (int pass = 0; pass < 3; pass++)
                {
                    BoxBlurH(shadowA, tmp, w, h, radius);
                    BoxBlurV(tmp, shadowA, w, h, radius);
                }
            }

            var glowA = (float[])textA.Clone();
            {
                int radius = Math.Max(1, (int)Math.Round(glowRadius / 3f));
                var tmp = new float[w * h];
                for (int pass = 0; pass < 3; pass++)
                {
                    BoxBlurH(glowA, tmp, w, h, radius);
                    BoxBlurV(tmp, glowA, w, h, radius);
                }
            }

            var outBytes = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                float ta = textA[i];
                float sa = shadowA != null ? shadowA[i] * 0.55f : 0f;
                float outA = ta + sa * (1f - ta);
                byte c = (byte)Math.Round(Math.Min(1f, ta) * 255f);
                int o = i * 4;
                outBytes[o] = c;
                outBytes[o + 1] = (byte)Math.Round(Math.Min(1f, glowA[i] * 1.5f) * 255f);
                outBytes[o + 2] = c;
                outBytes[o + 3] = (byte)Math.Round(Math.Min(1f, outA) * 255f);
            }
            return outBytes;
        }

        private static void BoxBlurH(float[] src, float[] dst, int w, int h, int r)
        {
            float inv = 1f / (2 * r + 1);
            for (int y = 0; y < h; y++)
            {
                int o = y * w;
                float acc = 0f;
                for (int x = -r; x <= r; x++) acc += src[o + Math.Max(0, Math.Min(w - 1, x))];
                for (int x = 0; x < w; x++)
                {
                    dst[o + x] = acc * inv;
                    int addX = Math.Min(w - 1, x + r + 1);
                    int subX = Math.Max(0, x - r);
                    acc += src[o + addX] - src[o + subX];
                }
            }
        }

        private static void BoxBlurV(float[] src, float[] dst, int w, int h, int r)
        {
            float inv = 1f / (2 * r + 1);
            for (int x = 0; x < w; x++)
            {
                float acc = 0f;
                for (int y = -r; y <= r; y++) acc += src[Math.Max(0, Math.Min(h - 1, y)) * w + x];
                for (int y = 0; y < h; y++)
                {
                    dst[y * w + x] = acc * inv;
                    int addY = Math.Min(h - 1, y + r + 1);
                    int subY = Math.Max(0, y - r);
                    acc += src[addY * w + x] - src[subY * w + x];
                }
            }
        }

        // The blur reads at most level 1.5 (see SampleBlurred).
        private const int MaxMipLevels = 3;

        private void UploadTexture(LineTexture target, byte[] pixels, int width, int height)
        {
            // Mip chain by 2x2 averaging; the pixels are premultiplied, so averaging is exact.
            var levels = new List<byte[]> { pixels };
            var widths = new List<int> { width };
            int w = width, h = height;
            while (levels.Count < MaxMipLevels && (w > 1 || h > 1))
            {
                int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
                byte[] src = levels[levels.Count - 1];
                var dst = new byte[nw * nh * 4];
                for (int y = 0; y < nh; y++)
                {
                    int y0 = Math.Min(h - 1, y * 2) * w, y1 = Math.Min(h - 1, y * 2 + 1) * w;
                    for (int x = 0; x < nw; x++)
                    {
                        int x0 = Math.Min(w - 1, x * 2), x1 = Math.Min(w - 1, x * 2 + 1);
                        int a = (y0 + x0) * 4, b = (y0 + x1) * 4, c = (y1 + x0) * 4, d = (y1 + x1) * 4;
                        int o = (y * nw + x) * 4;
                        for (int k = 0; k < 4; k++) dst[o + k] = (byte)((src[a + k] + src[b + k] + src[c + k] + src[d + k] + 2) >> 2);
                    }
                }
                levels.Add(dst);
                widths.Add(nw);
                w = nw;
                h = nh;
            }

            var desc = new Texture2DDescription(
                Format.B8G8R8A8_UNorm,
                (uint)width,
                (uint)height,
                1,
                (uint)levels.Count,
                BindFlags.ShaderResource,
                ResourceUsage.Immutable
            );
            var handles = new GCHandle[levels.Count];
            try
            {
                var subs = new SubresourceData[levels.Count];
                for (int i = 0; i < levels.Count; i++)
                {
                    handles[i] = GCHandle.Alloc(levels[i], GCHandleType.Pinned);
                    subs[i] = new SubresourceData(handles[i].AddrOfPinnedObject(), (uint)(widths[i] * 4));
                }
                target.Texture = _device.CreateTexture2D(desc, subs);
            }
            finally
            {
                for (int i = 0; i < handles.Length; i++)
                {
                    if (handles[i].IsAllocated) handles[i].Free();
                }
            }
            target.Srv = _device.CreateShaderResourceView(target.Texture);
        }

        private static readonly Dictionary<string, FontFamily> FamilyCache = new Dictionary<string, FontFamily>();

        /// <summary>
        /// Creates the font for one line: the user's font when one is chosen and it has the line's
        /// letters, otherwise a UI font that covers the script (GDI+ font fallback for CJK is
        /// unreliable). GDI+ only knows regular/bold, so lighter and heavier weights use the fonts'
        /// separate weight families ("Segoe UI Semibold", ...), falling back to regular/bold.
        /// </summary>
        private static Font CreateFont(string text, float px, string weight, string customFamily)
        {
            if (!string.IsNullOrEmpty(customFamily))
            {
                try
                {
                    Font custom = TryCreateCustomFont(text, px, weight, customFamily);
                    if (custom != null) return custom;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Lyrics font '" + customFamily + "' failed", ex);
                }
            }

            bool hangul = false, kana = false, han = false;
            foreach (char c in text ?? "")
            {
                if ((c >= 0xAC00 && c <= 0xD7AF) || (c >= 0x1100 && c <= 0x11FF) || (c >= 0x3130 && c <= 0x318F)) hangul = true;
                else if (c >= 0x3040 && c <= 0x30FF) kana = true;
                else if ((c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0xF900 && c <= 0xFAFF)) han = true;
            }
            string baseName = hangul ? "Malgun Gothic" : kana ? "Yu Gothic UI" : han ? "Microsoft YaHei UI" : "Segoe UI";

            string variant = null;
            bool bold;
            switch (weight)
            {
                case "light":
                    variant = hangul ? "Malgun Gothic Semilight" : baseName + " Light";
                    bold = false;
                    break;
                case "regular":
                    bold = false;
                    break;
                case "semibold":
                    variant = hangul || han ? null : baseName + " Semibold";
                    bold = variant == null;
                    break;
                case "black":
                    variant = hangul || han || kana ? null : baseName + " Black";
                    bold = variant == null;
                    break;
                default: // bold
                    bold = true;
                    break;
            }

            FontFamily family = variant != null ? TryGetFamily(variant) : null;
            if (family == null)
            {
                family = TryGetFamily(baseName) ?? FontFamily.GenericSansSerif;
                // A missing light variant degrades to regular, a missing heavy one to bold.
                if (variant != null) bold = weight != "light";
            }
            FontStyle style = bold && family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
            return new Font(family, px, style, GraphicsUnit.Pixel);
        }

        // How font families name their separate weight families; GDI+ matches names ignoring case.
        private static readonly string[] LightSuffixes = { " Light", " Semilight", " Semi Light" };
        private static readonly string[] SemiboldSuffixes = { " Semibold", " Semi Bold", " Demibold", " Demi Bold", " Demi" };
        private static readonly string[] BlackSuffixes = { " Black", " Heavy", " ExtraBold", " Extra Bold", " UltraBold", " Ultra Bold" };

        /// <summary>
        /// The user's font at the requested weight, or null when it cannot draw this line: the
        /// font is no longer installed, or it lacks some of the line's letters (a Latin display
        /// font on a Japanese line), in which case the whole line uses the default font instead
        /// of a mix of fallback glyphs.
        /// </summary>
        private static Font TryCreateCustomFont(string text, float px, string weight, string familyName)
        {
            FontFamily baseFamily = TryGetFamily(familyName);
            if (baseFamily == null) return null;

            string[] suffixes = null;
            bool bold = false;
            switch (weight)
            {
                case "light": suffixes = LightSuffixes; break;
                case "regular": break;
                case "semibold": suffixes = SemiboldSuffixes; break;
                case "black": suffixes = BlackSuffixes; break;
                default: bold = true; break;
            }

            FontFamily family = null;
            if (suffixes != null)
            {
                for (int i = 0; i < suffixes.Length && family == null; i++) family = TryGetFamily(familyName + suffixes[i]);
            }
            if (family == null)
            {
                family = baseFamily;
                // A missing light variant degrades to regular, a missing heavy one to bold.
                if (suffixes != null) bold = weight != "light";
            }

            FontStyle style;
            if (!TryPickStyle(family, bold, out style))
            {
                if (family == baseFamily || !TryPickStyle(baseFamily, bold, out style)) return null;
                family = baseFamily;
            }
            if (!HasLetters(family, style, text)) return null;
            return new Font(family, px, style, GraphicsUnit.Pixel);
        }

        /// <summary>Some families ship without a regular (or bold) face; take the nearest one they have.</summary>
        private static bool TryPickStyle(FontFamily family, bool bold, out FontStyle style)
        {
            FontStyle[] order = bold
                ? new[] { FontStyle.Bold, FontStyle.Regular, FontStyle.Bold | FontStyle.Italic, FontStyle.Italic }
                : new[] { FontStyle.Regular, FontStyle.Bold, FontStyle.Italic, FontStyle.Bold | FontStyle.Italic };
            for (int i = 0; i < order.Length; i++)
            {
                if (family.IsStyleAvailable(order[i])) { style = order[i]; return true; }
            }
            style = FontStyle.Regular;
            return false;
        }

        // Family + style -> letter -> whether the font has a glyph for it.
        private static readonly Dictionary<string, Dictionary<char, bool>> GlyphCache = new Dictionary<string, Dictionary<char, bool>>();

        /// <summary>True when the font itself (no fallback) has a glyph for every letter of <paramref name="text"/>.</summary>
        private static bool HasLetters(FontFamily family, FontStyle style, string text)
        {
            if (string.IsNullOrEmpty(text)) return true;
            lock (GlyphCache)
            {
                string key = family.Name + "|" + (int)style;
                Dictionary<char, bool> known;
                if (!GlyphCache.TryGetValue(key, out known))
                {
                    known = new Dictionary<char, bool>();
                    GlyphCache[key] = known;
                }

                // Letters only: punctuation and symbols a font lacks are fine as fallback glyphs.
                bool missing = false;
                StringBuilder unknown = null;
                foreach (char c in text)
                {
                    if (!char.IsLetter(c)) continue;
                    bool has;
                    if (known.TryGetValue(c, out has))
                    {
                        if (!has) missing = true;
                        continue;
                    }
                    if (unknown == null) unknown = new StringBuilder();
                    known[c] = true; // dedupes repeats; set for real below
                    unknown.Append(c);
                }
                if (unknown == null) return !missing;

                string chars = unknown.ToString();
                var glyphs = new ushort[chars.Length];
                bool measured = false;
                using (var font = new Font(family, 32f, style, GraphicsUnit.Pixel))
                {
                    IntPtr hfont = font.ToHfont();
                    IntPtr hdc = CreateCompatibleDC(IntPtr.Zero);
                    try
                    {
                        IntPtr previous = SelectObject(hdc, hfont);
                        measured = GetGlyphIndicesW(hdc, chars, chars.Length, glyphs, GgiMarkNonexistingGlyphs) != GdiError;
                        SelectObject(hdc, previous);
                    }
                    finally
                    {
                        DeleteDC(hdc);
                        DeleteObject(hfont);
                    }
                }
                // If GDI cannot tell, trust the user's choice.
                if (!measured) return !missing;

                for (int i = 0; i < chars.Length; i++)
                {
                    bool has = glyphs[i] != MissingGlyph;
                    known[chars[i]] = has;
                    if (!has) missing = true;
                }
                return !missing;
            }
        }

        private const uint GgiMarkNonexistingGlyphs = 1;
        private const uint GdiError = 0xFFFFFFFF;
        private const ushort MissingGlyph = 0xFFFF;

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetGlyphIndicesW(IntPtr hdc, string text, int count, [Out] ushort[] glyphs, uint flags);

        private static FontFamily TryGetFamily(string name)
        {
            lock (FamilyCache)
            {
                FontFamily family;
                if (FamilyCache.TryGetValue(name, out family)) return family;
                try
                {
                    family = new FontFamily(name);
                }
                catch (ArgumentException)
                {
                    family = null;
                }
                FamilyCache[name] = family;
                return family;
            }
        }

        private void EvictTextures(int keepFrom, int keepTo)
        {
            if (_textures.Count <= keepTo - keepFrom + 1) return;
            var remove = new List<int>();
            foreach (KeyValuePair<int, LineTexture> entry in _textures)
            {
                if (entry.Key < keepFrom || entry.Key > keepTo) remove.Add(entry.Key);
            }
            for (int i = 0; i < remove.Count; i++)
            {
                _textures[remove[i]].Dispose();
                _textures.Remove(remove[i]);
                _anim.Remove(remove[i]);
            }
        }

        private void ClearTextures()
        {
            foreach (LineTexture tex in _textures.Values)
            {
                try { tex.Dispose(); } catch { }
            }
            _textures.Clear();
            if (_dotTexture != null) { try { _dotTexture.Dispose(); } catch { } _dotTexture = null; }
            _layoutKey = "";
        }

        private static float SrgbToLinear(float c)
        {
            return c <= 0.04045f ? c / 12.92f : (float)Math.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        public void Dispose()
        {
            ClearTextures();
            if (_sampler != null) { _sampler.Dispose(); _sampler = null; }
            if (_blend != null) { _blend.Dispose(); _blend = null; }
            if (_cb != null) { _cb.Dispose(); _cb = null; }
            if (_ps != null) { _ps.Dispose(); _ps = null; }
            if (_vs != null) { _vs.Dispose(); _vs = null; }
        }
    }
}
