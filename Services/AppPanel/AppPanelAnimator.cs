using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.Processing.Processors.Quantization;
using Color = SixLabors.ImageSharp.Color;
using Font = SixLabors.Fonts.Font;
using FontFamily = SixLabors.Fonts.FontFamily;
using Path = System.IO.Path;
using VerticalAlignment = SixLabors.Fonts.VerticalAlignment;
using FontStyle = SixLabors.Fonts.FontStyle;
using HorizontalAlignment = SixLabors.Fonts.HorizontalAlignment;
using Image = SixLabors.ImageSharp.Image;
using Point = SixLabors.ImageSharp.Point;
using PointF = SixLabors.ImageSharp.PointF;
using RectangleF = SixLabors.ImageSharp.RectangleF;
using Size = SixLabors.ImageSharp.Size;
using SystemFonts = SixLabors.Fonts.SystemFonts;

namespace LedImageUpdaterService.Services.AppPanel;

/// <summary>
/// Секция <c>appPanel</c> compose.json: блок «Скачайте приложение» с QR под (или над) курсами.
/// Холст (canvas) — это зона курсов; блок добавляется к нему, экран = width × (height + appPanel.height).
/// </summary>
public sealed class AppPanelOptions
{
    public bool Enabled { get; set; }
    /// <summary>Высота блока, px. 0 = авто (≈1.45 × ширины).</summary>
    public int Height { get; set; }
    /// <summary>"bottom" (по умолчанию) или "top".</summary>
    public string Position { get; set; } = "bottom";
    /// <summary>Картинка QR (путь от папки приложения). Сам QR не анимируется — всегда читается.</summary>
    public string QrFile { get; set; } = "content/common/qr-app.png";
    public string Title1 { get; set; } = "СКАЧАЙТЕ";
    public string Title2 { get; set; } = "ПРИЛОЖЕНИЕ";
    /// <summary>Подпись под QR. Пусто — без подписи.</summary>
    public string Footer { get; set; } = "App Store · Google Play";
    /// <summary>Как часто «вспыхивает» привлекающая анимация, секунды.</summary>
    public double PeriodSec { get; set; } = 2.5;
    public string Accent { get; set; } = "#F58220";
    public string Background { get; set; } = "#000000";
    /// <summary>Цветов в палитре GIF (QR с градиентом — нужно больше обычного).</summary>
    public int Colors { get; set; } = 128;

    public int ResolveHeight(int width) => Height > 0 ? Height : (int)Math.Round(width * 1.45);
}

/// <summary>
/// Приклеивает к готовой картинке курсов блок с QR и делает GIF-петлю. QR стоит неподвижно на белой
/// карточке; вокруг неё бежит оранжевый огонёк, а каждые <see cref="AppPanelOptions.PeriodSec"/> секунд
/// заголовок «подпрыгивает» с перекраской, от карточки расходится волна и мигают стрелки «вниз».
/// Если курсы уже анимированы (прокрутка, заставка), их кадры сохраняются, блок рисуется поверх таймлайна.
/// </summary>
public static class AppPanelAnimator
{
    private const int StepMs = 80;

    public static async Task<string> ApplyAsync(string boardPath, AppPanelOptions o, string root, CancellationToken ct)
    {
        using var src = await Image.LoadAsync<Rgba32>(boardPath, ct);
        int w = src.Width, bh = src.Height;
        int ph = Math.Clamp(o.ResolveHeight(w), 16, 4096);
        bool top = string.Equals(o.Position, "top", StringComparison.OrdinalIgnoreCase);
        int boardY = top ? ph : 0, panelY = top ? 0 : bh;

        var qrPath = Path.IsPathRooted(o.QrFile) ? o.QrFile : Path.Combine(root, o.QrFile);
        using var qr = await Image.LoadAsync<Rgba32>(qrPath, ct);
        using var panel = new PanelRenderer(w, ph, qr, o);

        // Таймлайн: кадры курсов (или один «вечный» кадр) режутся на шаги ≤ StepMs, чтобы блок жил плавно.
        var boardFrames = new List<(int Index, int DelayMs)>();
        for (int i = 0; i < src.Frames.Count; i++)
        {
            int d = src.Frames.Count > 1 ? Math.Max(20, src.Frames[i].Metadata.GetGifMetadata().FrameDelay * 10) : 0;
            boardFrames.Add((i, d));
        }
        int boardLoop = boardFrames.Sum(f => f.DelayMs);
        double periodMs = Math.Clamp(o.PeriodSec, 1.0, 30.0) * 1000;
        int loopMs;
        int repeats = 1;
        if (boardLoop <= 0)
        {
            loopMs = (int)periodMs;                     // курсы статичны — петля = один период блока
            boardFrames[0] = (0, loopMs);
        }
        else
        {
            while (boardLoop * repeats < periodMs && repeats < 8) repeats++;
            loopMs = boardLoop * repeats;
        }
        // Период подгоняется так, чтобы в петлю влезло целое число вспышек — без рывка на стыке.
        int cycles = Math.Max(1, (int)Math.Round(loopMs / periodMs));
        double cycleMs = (double)loopMs / cycles;

        Image<Rgba32>? result = null;
        var delays = new List<int>();
        try
        {
            int t = 0;
            for (int r = 0; r < repeats; r++)
            {
                foreach (var (index, delay) in boardFrames)
                {
                    using var boardFrame = src.Frames.CloneFrame(index);
                    int left = delay;
                    while (left > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int step = left <= StepMs * 3 / 2 ? left : StepMs;
                        float phase = (float)((t % cycleMs) / cycleMs);
                        using var frame = new Image<Rgba32>(w, bh + ph);
                        frame.Mutate(c =>
                        {
                            c.DrawImage(boardFrame, new Point(0, boardY), 1f);
                        });
                        using (var p = panel.Render(phase))
                            frame.Mutate(c => c.DrawImage(p, new Point(0, panelY), 1f));
                        if (result is null) result = frame.Clone();
                        else result.Frames.AddFrame(frame.Frames.RootFrame);
                        delays.Add(Math.Max(2, (int)Math.Round(step / 10.0)));
                        t += step;
                        left -= step;
                    }
                }
            }

            result!.Metadata.GetGifMetadata().RepeatCount = 0;
            for (int i = 0; i < delays.Count; i++)
            {
                var m = result.Frames[i].Metadata.GetGifMetadata();
                m.FrameDelay = delays[i];
                m.DisposalMethod = GifDisposalMethod.NotDispose;
            }

            var outPath = Path.ChangeExtension(boardPath, ".gif");
            await SaveAsync(result, outPath, Math.Clamp(o.Colors, 16, 256), ct);
            return outPath;
        }
        finally { result?.Dispose(); }
    }

    private static async Task SaveAsync(Image<Rgba32> image, string outPath, int colors, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(outPath) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".{Path.GetFileName(outPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await image.SaveAsGifAsync(temp, new GifEncoder
            {
                ColorTableMode = GifColorTableMode.Global,
                Quantizer = new OctreeQuantizer(new QuantizerOptions { MaxColors = colors, Dither = null }),
            }, ct);
            for (int attempt = 1; ; attempt++)
            {
                try { File.Copy(temp, outPath, overwrite: true); return; }
                catch (IOException) when (attempt < 10) { await Task.Delay(150 * attempt, ct); }
            }
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    /// <summary>Рисует блок для фазы 0..1 внутри цикла. Всё неподвижное строится один раз.</summary>
    private sealed class PanelRenderer : IDisposable
    {
        private const int TitleOs = 3;   // заголовок рисуется крупнее и ужимается — чище при масштабировании

        private readonly int _w, _h;
        private readonly Color _accent, _bg;
        private readonly Image<Rgba32> _static;          // фон, рамка карточки, QR, подпись
        private readonly Image<Rgba32>? _title, _titleFlash;
        private readonly RectangleF _titleBox;
        private readonly RectangleF _card;
        private readonly float _radius, _border;
        private readonly List<PointF> _ring;              // точки по контуру рамки
        private readonly float[] _ringLen;                // накопленная длина по контуру
        private readonly RectangleF _arrows;               // зона стрелок между заголовком и QR (может быть пустой)

        public PanelRenderer(int w, int h, Image<Rgba32> qr, AppPanelOptions o)
        {
            _w = w; _h = h;
            _accent = ParseColor(o.Accent) ?? Color.FromRgb(0xF5, 0x82, 0x20);
            _bg = ParseColor(o.Background) ?? Color.Black;

            float pad = MathF.Max(1, MathF.Round(w * 0.05f));
            _border = MathF.Max(1, MathF.Round(w * 0.025f));

            // Вертикальная раскладка: заголовок | стрелки | карточка с QR | подпись.
            bool hasFooter = !string.IsNullOrWhiteSpace(o.Footer) && h >= w * 1.25f;
            float titleH = MathF.Round(Math.Clamp(h * 0.2f, 8, w * 0.42f));
            float footerH = hasFooter ? MathF.Round(Math.Clamp(h * 0.075f, 5, w * 0.12f)) : 0;
            float cardMax = MathF.Min(w - 2 * pad - 2 * _border, h - titleH - footerH - 2 * pad - 2 * _border);
            float card = MathF.Max(8, MathF.Floor(cardMax));
            float free = h - titleH - footerH - card - 2 * _border - pad;   // остаток высоты — под стрелки
            float arrowsH = free >= 6 ? MathF.Min(free - pad / 2, w * 0.14f) : 0;

            float y = pad / 2;
            _titleBox = new RectangleF(pad, y, w - 2 * pad, titleH);
            y += titleH;
            _arrows = arrowsH > 0 ? new RectangleF(0, y + (free - arrowsH) / 2 - pad / 4, w, arrowsH) : RectangleF.Empty;
            y += MathF.Max(0, free) + _border;
            _card = new RectangleF(MathF.Round((w - card) / 2), MathF.Round(y), card, card);
            _radius = MathF.Max(1, card * 0.06f);

            _static = new Image<Rgba32>(w, h, _bg);
            var cardPath = RoundedRect(_card, _radius);
            _static.Mutate(c =>
            {
                c.Fill(Color.White, cardPath);
                c.Draw(_accent.WithAlpha(0.35f), _border, RoundedRect(Inflate(_card, _border / 2), _radius + _border / 2));
            });

            // QR внутри карточки с белым полем (quiet zone), пиксели модулей — чёткие.
            int inset = (int)MathF.Max(1, MathF.Round(card * 0.04f));
            int qs = (int)card - 2 * inset;
            using (var q = qr.Clone(c => c.Resize(new ResizeOptions
                   {
                       Size = new Size(qs, qs), Mode = ResizeMode.Pad, PadColor = Color.White,
                       Sampler = qs >= qr.Width ? KnownResamplers.NearestNeighbor : KnownResamplers.Bicubic,
                   })))
                _static.Mutate(c => c.DrawImage(q, new Point((int)_card.X + inset, (int)_card.Y + inset), 1f));

            if (hasFooter)
            {
                var box = new RectangleF(pad, h - footerH - pad / 2, w - 2 * pad, footerH);
                var font = FitFont(new[] { o.Footer }, box.Width, box.Height, FontStyle.Regular);
                if (font is not null)
                    _static.Mutate(c => c.DrawText(new RichTextOptions(font)
                    {
                        Origin = new PointF(box.X + box.Width / 2, box.Y + box.Height / 2),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    }, o.Footer, Color.FromRgb(200, 200, 200)));
            }

            _title = BuildTitle(o.Title1, o.Title2, _accent, Color.White);
            _titleFlash = BuildTitle(o.Title1, o.Title2, Color.White, _accent);

            (_ring, _ringLen) = SampleRing(Inflate(_card, _border / 2), _radius + _border / 2, 160);
        }

        private Image<Rgba32>? BuildTitle(string l1, string l2, Color c1, Color c2)
        {
            var lines = new[] { l1, l2 }.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            if (lines.Length == 0) return null;
            float bw = _titleBox.Width * TitleOs, bh = _titleBox.Height * TitleOs;
            // Запас по ширине под «подпрыгивание» (×1.1), чтобы буквы не обрезались краем.
            var font = FitFont(lines, bw / 1.12f, bh / lines.Length * 0.92f, FontStyle.Bold, lines.Length);
            if (font is null) return null;
            var img = new Image<Rgba32>((int)bw, (int)bh);
            float lineH = bh / lines.Length;
            img.Mutate(c =>
            {
                for (int i = 0; i < lines.Length; i++)
                    c.DrawText(new RichTextOptions(font)
                    {
                        Origin = new PointF(bw / 2, lineH * (i + 0.5f)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    }, lines[i], i == 0 ? c1 : c2);
            });
            return img;
        }

        public Image<Rgba32> Render(float t)
        {
            var f = _static.Clone();

            // 1) Вспышка в начале цикла: 0..0.3 заголовок подпрыгивает и перекрашивается.
            float pop = t < 0.3f ? MathF.Sin(t / 0.3f * MathF.PI) : 0f;
            if (_title is not null)
            {
                float s = 1f + 0.1f * pop;
                int tw = Math.Max(1, (int)MathF.Round(_titleBox.Width * s));
                int th = Math.Max(1, (int)MathF.Round(_titleBox.Height * s));
                using var tt = _title.Clone(c => c.Resize(tw, th, KnownResamplers.Bicubic));
                var at = new Point((int)MathF.Round(_titleBox.X + (_titleBox.Width - tw) / 2),
                                   (int)MathF.Round(_titleBox.Y + (_titleBox.Height - th) / 2));
                f.Mutate(c => c.DrawImage(tt, at, 1f));
                if (pop > 0.02f && _titleFlash is not null)
                {
                    using var tf = _titleFlash.Clone(c => c.Resize(tw, th, KnownResamplers.Bicubic));
                    f.Mutate(c => c.DrawImage(tf, at, Math.Clamp(pop * 1.2f, 0f, 1f)));
                }
            }

            // 2) Стрелки «вниз к QR»: бегут сверху вниз в первой половине цикла.
            if (_arrows.Height > 0) DrawArrows(f, t);

            // 3) Волна от карточки: 0.05..0.55 расходится и гаснет.
            if (t is > 0.05f and < 0.55f)
            {
                float k = (t - 0.05f) / 0.5f;
                float grow = _border + k * MathF.Max(_border * 4, _w * 0.08f);
                float a = (1f - k) * 0.85f;
                f.Mutate(c => c.Draw(_accent.WithAlpha(a), MathF.Max(1, _border * (1.2f - k * 0.6f)),
                    RoundedRect(Inflate(_card, grow), _radius + grow)));
            }

            // 4) Огонёк, бегущий по рамке: один круг за цикл, с хвостом.
            DrawComet(f, t);
            return f;
        }

        private void DrawComet(Image<Rgba32> f, float t)
        {
            float total = _ringLen[^1];
            float head = t * total;
            float tail = total * 0.35f;
            const int segs = 28;
            f.Mutate(c =>
            {
                for (int i = segs - 1; i >= 0; i--)
                {
                    float d0 = head - tail * (i + 1) / segs, d1 = head - tail * i / segs;
                    float a = 1f - (float)i / segs;
                    var col = i < 3 ? Color.White : _accent.WithAlpha(MathF.Min(1f, a * 1.3f));
                    c.DrawLine(col, MathF.Max(1.5f, _border * (1f + 0.8f * a)), PointAt(d0), PointAt((d0 + d1) / 2), PointAt(d1));
                }
            });
        }

        private void DrawArrows(Image<Rgba32> f, float t)
        {
            const int n = 2;
            float cx = _w / 2f;
            float aw = MathF.Min(_w * 0.16f, _arrows.Height * 1.6f);
            float stepY = _arrows.Height / (n + 0.5f);
            float stroke = MathF.Max(1, _arrows.Height * 0.14f);
            f.Mutate(c =>
            {
                for (int i = 0; i < n; i++)
                {
                    // Каждая стрелка загорается по очереди, затем всё гаснет до спокойного уровня.
                    float local = t * 2.2f - i * 0.25f;
                    float lit = local is > 0 and < 1 ? MathF.Sin(local * MathF.PI) : 0f;
                    float a = 0.3f + 0.7f * lit;
                    float y0 = _arrows.Y + stepY * (i + 0.25f) + lit * stroke;
                    c.DrawLine(_accent.WithAlpha(a), stroke,
                        new PointF(cx - aw / 2, y0), new PointF(cx, y0 + aw * 0.4f), new PointF(cx + aw / 2, y0));
                }
            });
        }

        private PointF PointAt(float d)
        {
            float total = _ringLen[^1];
            d = ((d % total) + total) % total;
            int i = Array.BinarySearch(_ringLen, d);
            if (i < 0) i = ~i;
            i = Math.Clamp(i, 1, _ringLen.Length - 1);
            float seg = _ringLen[i] - _ringLen[i - 1];
            float k = seg > 0 ? (d - _ringLen[i - 1]) / seg : 0;
            var a = _ring[i - 1]; var b = _ring[i];
            return new PointF(a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k);
        }

        public void Dispose()
        {
            _static.Dispose();
            _title?.Dispose();
            _titleFlash?.Dispose();
        }
    }

    // ─── геометрия и шрифты ───────────────────────────────────────────────────

    private static RectangleF Inflate(RectangleF r, float d) => new(r.X - d, r.Y - d, r.Width + 2 * d, r.Height + 2 * d);

    private static List<PointF> RoundedPoints(RectangleF r, float rad, int perCorner = 8)
    {
        rad = MathF.Min(rad, MathF.Min(r.Width, r.Height) / 2);
        var pts = new List<PointF>();
        void Corner(float cx, float cy, float startDeg)
        {
            for (int i = 0; i <= perCorner; i++)
            {
                float a = (startDeg + 90f * i / perCorner) * MathF.PI / 180f;
                pts.Add(new PointF(cx + rad * MathF.Cos(a), cy + rad * MathF.Sin(a)));
            }
        }
        // По часовой, начиная с верхнего левого угла (экранные координаты: y вниз).
        Corner(r.Left + rad, r.Top + rad, 180);
        Corner(r.Right - rad, r.Top + rad, 270);
        Corner(r.Right - rad, r.Bottom - rad, 0);
        Corner(r.Left + rad, r.Bottom - rad, 90);
        return pts;
    }

    private static IPath RoundedRect(RectangleF r, float rad) => new Polygon(new LinearLineSegment(RoundedPoints(r, rad).ToArray()));

    private static (List<PointF>, float[]) SampleRing(RectangleF r, float rad, int _)
    {
        var pts = RoundedPoints(r, rad, 10);
        pts.Add(pts[0]);
        var len = new float[pts.Count];
        for (int i = 1; i < pts.Count; i++)
        {
            float dx = pts[i].X - pts[i - 1].X, dy = pts[i].Y - pts[i - 1].Y;
            len[i] = len[i - 1] + MathF.Sqrt(dx * dx + dy * dy);
        }
        return (pts, len);
    }

    /// <summary>Самый крупный шрифт, при котором каждая строка влезает в ширину, а строка — в высоту.</summary>
    private static Font? FitFont(IReadOnlyList<string> lines, float maxW, float maxLineH, FontStyle style, int _ = 1)
    {
        var fam = ResolveFamily();
        if (fam is null) return null;
        float size = MathF.Max(1, maxLineH);
        for (int guard = 0; guard < 40 && size >= 3; guard++)
        {
            var font = fam.Value.CreateFont(size, style);
            var opts = new TextOptions(font);
            bool fits = lines.All(l =>
            {
                var m = TextMeasurer.MeasureSize(l, opts);
                return m.Width <= maxW && m.Height <= maxLineH;
            });
            if (fits) return font;
            size *= 0.92f;
        }
        return size >= 3 ? fam.Value.CreateFont(size, style) : null;
    }

    private static FontFamily? ResolveFamily()
    {
        foreach (var name in new[] { "Arial", "Helvetica Neue", "Helvetica", "FreeSans", "DejaVu Sans" })
            if (SystemFonts.TryGet(name, out var fam)) return fam;
        var all = SystemFonts.Collection.Families.ToList();
        return all.Count > 0 ? all[0] : null;
    }

    private static Color? ParseColor(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        if (!t.StartsWith('#')) t = "#" + t;
        return Color.TryParseHex(t, out var c) ? c : null;
    }
}
