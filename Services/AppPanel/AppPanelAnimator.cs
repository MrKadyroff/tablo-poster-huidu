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
    /// <summary>Высота блока, px. 0 = авто (≈1.6 × ширины).</summary>
    public int Height { get; set; }
    /// <summary>"bottom" (по умолчанию) или "top".</summary>
    public string Position { get; set; } = "bottom";
    /// <summary>Картинка QR (путь от папки приложения). Сам QR не анимируется — всегда читается.</summary>
    public string QrFile { get; set; } = "content/common/qr-app.png";
    /// <summary>Логотип над заголовком (путь от папки приложения). Пусто — без логотипа.</summary>
    public string LogoFile { get; set; } = "content/common/logo.png";
    public string Title1 { get; set; } = "Скачайте";
    public string Title2 { get; set; } = "приложение";
    /// <summary>Значки App Store и Google Play под QR.</summary>
    public bool Badges { get; set; } = true;
    /// <summary>
    /// "auto" (по умолчанию): блок шире своей высоты — QR слева, текст и значки справа; иначе всё друг под другом.
    /// "horizontal" / "vertical" — принудительно.
    /// </summary>
    public string Layout { get; set; } = "auto";
    /// <summary>Как часто «вспыхивает» привлекающая анимация, секунды.</summary>
    public double PeriodSec { get; set; } = 2.5;
    public string Accent { get; set; } = "#F58220";
    public string Background { get; set; } = "#0B0B0E";
    /// <summary>Цветов в палитре GIF (QR с градиентом — нужно больше обычного).</summary>
    public int Colors { get; set; } = 128;

    public int ResolveHeight(int width) => Height > 0 ? Height : (int)Math.Round(width * 1.6);
}

/// <summary>
/// Приклеивает к готовой картинке курсов блок с QR и делает GIF-петлю. QR стоит неподвижно на белой
/// карточке; каждые <see cref="AppPanelOptions.PeriodSec"/> секунд уголки-«видоискатель» защёлкиваются,
/// вспыхивает свечение, по карточке проходит линия сканирования, по заголовку — блик.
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
        Image<Rgba32>? logo = null;
        if (!string.IsNullOrWhiteSpace(o.LogoFile))
        {
            var lp = Path.IsPathRooted(o.LogoFile) ? o.LogoFile : Path.Combine(root, o.LogoFile);
            if (File.Exists(lp)) logo = await Image.LoadAsync<Rgba32>(lp, ct);
        }
        using var _logo = logo;
        using var panel = new PanelRenderer(w, ph, qr, logo, o);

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

    /// <summary>
    /// Рисует блок для фазы 0..1 внутри цикла. Современный вид: тёмный градиент, QR на белой карточке
    /// с мягким оранжевым свечением, «видоискатель» по углам, значки App Store / Google Play.
    /// Каждый цикл: уголки «защёлкиваются» на QR, свечение вспыхивает, по карточке проходит линия
    /// сканирования, по заголовку — блик. Неподвижное строится один раз.
    /// </summary>
    private sealed class PanelRenderer : IDisposable
    {
        private const int TitleOs = 3;   // заголовок рисуется крупнее и ужимается — чище при масштабировании

        private readonly int _w, _h;
        private readonly Color _accent;
        private readonly Image<Rgba32> _bgLayer;          // фон, разделитель, значки магазинов
        private readonly Image<Rgba32> _cardLayer;        // белая карточка с QR
        private readonly Image<Rgba32> _glow;             // размытое свечение под карточкой
        private readonly Point _glowAt;
        private readonly Image<Rgba32>? _title;
        private readonly Point _titleAt;
        private RectangleF _card;
        private readonly float _radius, _gap, _stroke;

        public PanelRenderer(int w, int h, Image<Rgba32> qr, Image<Rgba32>? logo, AppPanelOptions o)
        {
            _w = w; _h = h;
            _accent = ParseColor(o.Accent) ?? Color.FromRgb(0xF5, 0x82, 0x20);
            var bg = ParseColor(o.Background) ?? Color.FromRgb(0x0B, 0x0B, 0x0E);

            float m = Math.Min(w, h);
            _stroke = MathF.Max(1.5f, MathF.Round(m * 0.018f * 2) / 2);
            _gap = MathF.Max(2, MathF.Round(m * 0.025f));               // зазор карточка ↔ уголки

            // Блок шире своей высоты — QR слева, текст и значки справа; иначе всё друг под другом.
            bool horizontal = (o.Layout ?? "auto").ToLowerInvariant() switch
            {
                "horizontal" => true,
                "vertical" => false,
                _ => h < w * 1.05f,
            };
            var (logoBox, titleBox, badgeRow, badges) = horizontal
                ? LayoutHorizontal(w, h, logo is not null, o.Badges)
                : LayoutVertical(w, h, logo is not null, o.Badges);
            _badgesStacked = horizontal;
            float logoH = logoBox.Height;
            float card = _card.Width;
            _radius = MathF.Max(2, card * 0.09f);

            // ── фон: вертикальный градиент + тонкий разделитель от курсов ──
            _bgLayer = new Image<Rgba32>(w, h, bg);
            var bottom = Blend(bg, _accent, 0.07f);
            _bgLayer.Mutate(c =>
            {
                c.Fill(new LinearGradientBrush(new PointF(0, 0), new PointF(0, h), GradientRepetitionMode.None,
                    new ColorStop(0, bg), new ColorStop(0.55f, bg), new ColorStop(1, bottom)),
                    new RectangularPolygon(0, 0, w, h));
                c.Fill(new LinearGradientBrush(new PointF(0, 0), new PointF(w, 0), GradientRepetitionMode.None,
                    new ColorStop(0, _accent.WithAlpha(0)), new ColorStop(0.5f, _accent), new ColorStop(1, _accent.WithAlpha(0))),
                    new RectangularPolygon(0, 0, w, MathF.Max(1, MathF.Round(h * 0.006f))));
            });
            if (badges) DrawBadges(_bgLayer, badgeRow, _badgesStacked);
            if (logo is not null && logoH > 0)
            {
                using var l = logo.Clone(c => c.Resize(new ResizeOptions
                {
                    Size = new Size((int)logoBox.Width, (int)logoH), Mode = ResizeMode.Max, Sampler = KnownResamplers.Bicubic,
                }));
                _bgLayer.Mutate(c => c.DrawImage(l, new Point((int)(logoBox.X + (logoBox.Width - l.Width) / 2), (int)logoBox.Y), 1f));
            }

            // ── свечение под карточкой ──
            int gr = (int)MathF.Max(3, card * 0.08f);
            _glow = new Image<Rgba32>((int)card + 4 * gr, (int)card + 4 * gr);
            var glowRect = new RectangleF(2 * gr, 2 * gr, card, card);
            _glow.Mutate(c => c.Fill(_accent, RoundedRect(Inflate(glowRect, gr * 0.3f), _radius + gr * 0.3f)).GaussianBlur(gr * 0.6f));
            _glowAt = new Point((int)_card.X - 2 * gr, (int)_card.Y - 2 * gr);

            // ── карточка с QR (белое поле = quiet zone) ──
            _cardLayer = new Image<Rgba32>((int)card, (int)card);
            int inset = (int)MathF.Max(2, MathF.Round(card * 0.07f));
            int qs = (int)card - 2 * inset;
            _cardLayer.Mutate(c => c.Fill(Color.White, RoundedRect(new RectangleF(0, 0, card, card), _radius)));
            using (var q = qr.Clone(c => c.Resize(new ResizeOptions
                   {
                       Size = new Size(qs, qs), Mode = ResizeMode.Pad, PadColor = Color.White,
                       Sampler = qs >= qr.Width ? KnownResamplers.NearestNeighbor : KnownResamplers.Bicubic,
                   })))
                _cardLayer.Mutate(c => c.DrawImage(q, new Point(inset, inset), 1f));

            // ── заголовок: «Скачайте» белым, «приложение» акцентом ──
            _title = BuildTitle(o.Title1, o.Title2, Color.White, _accent, titleBox);
            if (_title is not null)
                _titleAt = new Point((int)MathF.Round(titleBox.X + (titleBox.Width - _title.Width) / 2),
                                     (int)MathF.Round(titleBox.Y + (titleBox.Height - _title.Height) / 2));
        }

        private bool _badgesStacked;

        /// <summary>Всё друг под другом: лого | заголовок | карточка с QR (+ уголки) | значки магазинов.</summary>
        private (RectangleF Logo, RectangleF Title, RectangleF Badges, bool HasBadges) LayoutVertical(
            int w, int h, bool hasLogo, bool wantBadges)
        {
            float pad = MathF.Max(2, MathF.Round(w * 0.06f));
            bool badges = wantBadges && h >= w * 1.15f;
            float titleH = MathF.Round(Math.Clamp(h * 0.16f, 10, w * 0.36f));
            float badgeH = badges ? MathF.Round(Math.Clamp(w * 0.16f, 10, h * 0.11f)) : 0;
            float frame = _gap + _stroke;                                // уголки вокруг карточки
            float logoH = hasLogo ? MathF.Round(Math.Clamp(h * 0.08f, 10, w * 0.2f)) : 0;
            float avail = h - logoH - (logoH > 0 ? pad * 0.4f : 0) - titleH - badgeH - 2 * frame - pad * (badges ? 2.0f : 1.5f);
            float card = MathF.Floor(MathF.Max(8, MathF.Min(w - 2 * pad - 2 * frame, avail)));
            float slack = MathF.Max(0, avail - card);                    // лишняя высота — поровну в зазоры

            float y = pad * 0.7f + slack * 0.25f;
            var logoBox = new RectangleF(pad, y, w - 2 * pad, logoH);
            if (logoH > 0) y += logoH + pad * 0.4f;
            var titleBox = new RectangleF(pad * 0.6f, y, w - 1.2f * pad, titleH);
            y += titleH + pad * 0.5f + slack * 0.25f + frame;
            _card = new RectangleF(MathF.Round((w - card) / 2), MathF.Round(y), card, card);
            y += card + frame + pad * 0.6f + slack * 0.25f;
            var badgeRow = new RectangleF(pad * 0.6f, MathF.Round(y), w - 1.2f * pad, badgeH);
            return (logoBox, titleBox, badgeRow, badges);
        }

        /// <summary>
        /// QR слева на всю высоту блока, справа столбиком: лого, заголовок, значки магазинов друг под другом.
        /// Блок получается невысоким — курсам остаётся больше места.
        /// </summary>
        private (RectangleF Logo, RectangleF Title, RectangleF Badges, bool HasBadges) LayoutHorizontal(
            int w, int h, bool hasLogo, bool wantBadges)
        {
            float pad = MathF.Max(2, MathF.Round(h * 0.06f));
            float frame = _gap + _stroke;
            float card = MathF.Floor(MathF.Max(8, MathF.Min(h - 2 * pad - 2 * frame, w * 0.55f - pad - 2 * frame)));
            _card = new RectangleF(MathF.Round(pad + frame), MathF.Round((h - card) / 2), card, card);

            float x0 = _card.Right + frame + pad;
            float cw = MathF.Max(8, w - x0 - pad * 0.8f);
            float g = MathF.Max(2, h * 0.04f);
            float logoH = hasLogo ? MathF.Round(Math.Clamp(h * 0.15f, 8, cw * 0.4f)) : 0;
            float titleH = MathF.Round(Math.Clamp(h * 0.28f, 10, cw * 0.55f));
            float bh = MathF.Round(Math.Clamp(cw * 0.24f, 9, h * 0.15f));
            bool badges = wantBadges && cw >= 40;
            float badgesH = badges ? 2 * bh + g * 0.6f : 0;
            float total = logoH + (logoH > 0 ? g : 0) + titleH + (badges ? g * 1.5f + badgesH : 0);
            if (total > h - 2 * pad && logoH > 0) { total -= logoH + g; logoH = 0; }   // не влезает — без лого
            float y = MathF.Max(pad * 0.5f, (h - total) / 2);
            var logoBox = new RectangleF(x0, y, cw, logoH);
            if (logoH > 0) y += logoH + g;
            var titleBox = new RectangleF(x0, y, cw, titleH);
            y += titleH + g * 1.5f;
            var badgeCol = new RectangleF(x0 + cw * 0.06f, MathF.Round(y), cw * 0.88f, badgesH);
            return (logoBox, titleBox, badgeCol, badges);
        }

        private static Image<Rgba32>? BuildTitle(string l1, string l2, Color c1, Color c2, RectangleF box)
        {
            var lines = new[] { (l1, c1), (l2, c2) }.Where(x => !string.IsNullOrWhiteSpace(x.Item1)).ToArray();
            if (lines.Length == 0) return null;
            float bw = box.Width * TitleOs, bh = box.Height * TitleOs;
            // Первая строка крупнее (главное слово), вторая — чуть меньше.
            float[] share = lines.Length == 2 ? new[] { 0.55f, 0.45f } : new[] { 1f };
            var fonts = lines.Select((x, i) => FitFont(new[] { x.Item1 }, bw, bh * share[i] * 0.95f, FontStyle.Bold)).ToArray();
            if (fonts.Any(f => f is null)) return null;
            using var big = new Image<Rgba32>((int)bw, (int)bh);
            float y = 0;
            big.Mutate(c =>
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    float lh = bh * share[i];
                    c.DrawText(new RichTextOptions(fonts[i]!)
                    {
                        Origin = new PointF(bw / 2, y + lh / 2),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    }, lines[i].Item1, lines[i].Item2);
                    y += lh;
                }
            });
            return big.Clone(c => c.Resize((int)box.Width, (int)box.Height, KnownResamplers.Bicubic));
        }

        public Image<Rgba32> Render(float t)
        {
            var f = _bgLayer.Clone();

            // Импульс цикла: 0..0.35 быстро нарастает и плавно спадает.
            float pulse = t < 0.35f ? MathF.Sin(t / 0.35f * MathF.PI) : 0f;
            // Спокойное «дыхание» между импульсами, чтобы блок не замирал совсем.
            float breathe = 0.5f + 0.5f * MathF.Cos(t * 2 * MathF.PI);

            f.Mutate(c =>
            {
                c.DrawImage(_glow, _glowAt, Math.Clamp(0.15f + 0.1f * breathe + 0.45f * pulse, 0f, 1f));
                c.DrawImage(_cardLayer, new Point((int)_card.X, (int)_card.Y), 1f);
            });

            DrawScanLine(f, t);
            DrawBrackets(f, pulse);
            if (_title is not null) DrawTitle(f, t);
            return f;
        }

        /// <summary>Линия сканирования проходит карточку сверху вниз (0.05..0.6). QR остаётся читаемым.</summary>
        private void DrawScanLine(Image<Rgba32> f, float t)
        {
            if (t is <= 0.05f or >= 0.6f) return;
            float k = (t - 0.05f) / 0.55f;
            k = k * k * (3 - 2 * k);                                     // плавный старт и финиш
            float x0 = _card.X + _radius * 0.5f, x1 = _card.Right - _radius * 0.5f;
            float ly = _card.Y + _card.Height * (0.04f + 0.92f * k);
            float tail = _card.Height * 0.16f;
            float fade = MathF.Min(1f, MathF.Min(k, 1 - k) * 6f);         // появляется и исчезает мягко
            f.Mutate(c =>
            {
                float top = MathF.Max(_card.Y, ly - tail);
                c.Fill(new LinearGradientBrush(new PointF(0, top), new PointF(0, ly), GradientRepetitionMode.None,
                        new ColorStop(0, _accent.WithAlpha(0)), new ColorStop(1, _accent.WithAlpha(0.28f * fade))),
                    new RectangularPolygon(x0, top, x1 - x0, ly - top));
                c.DrawLine(_accent.WithAlpha(0.9f * fade), MathF.Max(1, _stroke * 0.8f), new PointF(x0, ly), new PointF(x1, ly));
            });
        }

        /// <summary>Уголки «видоискателя»: на импульсе отходят и защёлкиваются обратно, ярче.</summary>
        private void DrawBrackets(Image<Rgba32> f, float pulse)
        {
            float off = _gap + _stroke / 2 + pulse * _gap * 1.2f;
            var r = Inflate(_card, off);
            float len = _card.Width * 0.2f;
            float rad = MathF.Min(_radius + off * 0.5f, len * 0.6f);
            var col = Blend(_accent, Color.White, 0.35f * pulse).WithAlpha(0.85f + 0.15f * pulse);
            f.Mutate(c =>
            {
                foreach (var (cx, cy, sx, sy) in new[]
                         { (r.Left, r.Top, 1, 1), (r.Right, r.Top, -1, 1), (r.Right, r.Bottom, -1, -1), (r.Left, r.Bottom, 1, -1) })
                {
                    // Г-образный уголок со скруглением: вертикальный штрих → дуга → горизонтальный штрих.
                    var pts = new List<PointF> { new(cx, cy + sy * len) };
                    for (int i = 0; i <= 6; i++)
                    {
                        float a = MathF.PI / 2 * i / 6;
                        pts.Add(new PointF(cx + sx * rad * (1 - MathF.Cos(a)), cy + sy * rad * (1 - MathF.Sin(a))));
                    }
                    pts.Add(new PointF(cx + sx * len, cy));
                    c.DrawLine(col, _stroke, pts.ToArray());
                }
            });
        }

        /// <summary>Заголовок с бликом: светлая косая полоса пробегает по буквам (0.15..0.65).</summary>
        private void DrawTitle(Image<Rgba32> f, float t)
        {
            var img = _title!;
            if (t is <= 0.15f or >= 0.65f)
            {
                f.Mutate(c => c.DrawImage(img, _titleAt, 1f));
                return;
            }
            float k = (t - 0.15f) / 0.5f;
            using var lit = img.Clone();
            int iw = lit.Width, ih = lit.Height;
            float band = MathF.Max(3, iw * 0.18f);
            float center = -band + k * (iw + 2 * band + ih);
            lit.ProcessPixelRows(acc =>
            {
                for (int y = 0; y < acc.Height; y++)
                {
                    var row = acc.GetRowSpan(y);
                    for (int x = 0; x < row.Length; x++)
                    {
                        if (row[x].A == 0) continue;
                        float d = (x + (ih - y) * 0.6f - center) / band;
                        float a = MathF.Exp(-d * d * 2.5f) * 0.85f;
                        if (a < 0.01f) continue;
                        row[x] = new Rgba32(
                            (byte)(row[x].R + (255 - row[x].R) * a),
                            (byte)(row[x].G + (255 - row[x].G) * a),
                            (byte)(row[x].B + (255 - row[x].B) * a), row[x].A);
                    }
                }
            });
            f.Mutate(c => c.DrawImage(lit, _titleAt, 1f));
        }

        // ── значки магазинов ──────────────────────────────────────────────────

        private void DrawBadges(Image<Rgba32> img, RectangleF row, bool stacked)
        {
            if (stacked)
            {
                // Друг под другом: высота делится на два значка с небольшим зазором.
                float vg = MathF.Max(2, row.Height * 0.08f);
                float h1 = (row.Height - vg) / 2;
                DrawBadge(img, new RectangleF(row.X, row.Y, row.Width, h1), "App Store", DrawAppleIcon);
                DrawBadge(img, new RectangleF(row.X, row.Y + h1 + vg, row.Width, h1), "Google Play", DrawPlayIcon);
                return;
            }
            float gap = MathF.Max(2, row.Width * 0.04f);
            float bw = (row.Width - gap) / 2;
            DrawBadge(img, new RectangleF(row.X, row.Y, bw, row.Height), "App Store", DrawAppleIcon);
            DrawBadge(img, new RectangleF(row.X + bw + gap, row.Y, bw, row.Height), "Google Play", DrawPlayIcon);
        }

        private static void DrawBadge(Image<Rgba32> img, RectangleF r, string text,
            Action<Image<Rgba32>, RectangleF> icon)
        {
            // Рисуем в 3× и ужимаем — тонкие линии и мелкий текст остаются гладкими.
            const int s = 3;
            int bw = (int)MathF.Round(r.Width * s), bh = (int)MathF.Round(r.Height * s);
            using var big = new Image<Rgba32>(bw, bh);
            var box = new RectangleF(s * 0.5f, s * 0.5f, bw - s, bh - s);
            float rad = bh * 0.24f;
            big.Mutate(c =>
            {
                c.Fill(Color.FromRgb(0x1C, 0x1C, 0x1F), RoundedRect(box, rad));
                c.Draw(Color.FromRgb(0x6E, 0x6E, 0x73), MathF.Max(1, s * 0.6f), RoundedRect(box, rad));
            });
            float isz = bh * 0.58f;
            float px = bh * 0.22f;
            icon(big, new RectangleF(px, (bh - isz) / 2, isz, isz));
            float tx = px + isz + bh * 0.16f;
            var font = FitFont(new[] { text }, bw - tx - px * 0.8f, bh * 0.5f, FontStyle.Bold);
            if (font is not null)
                big.Mutate(c => c.DrawText(new RichTextOptions(font)
                {
                    Origin = new PointF(tx, bh / 2f),
                    VerticalAlignment = VerticalAlignment.Center,
                }, text, Color.White));
            using var small = big.Clone(c => c.Resize((int)MathF.Round(r.Width), (int)MathF.Round(r.Height), KnownResamplers.Bicubic));
            img.Mutate(c => c.DrawImage(small, new Point((int)MathF.Round(r.X), (int)MathF.Round(r.Y)), 1f));
        }

        // Контур яблока (24×24), свободная векторная форма для значка магазина.
        private const string ApplePath =
            "M12.152 6.896c-.948 0-2.415-1.078-3.96-1.04-2.04.027-3.91 1.183-4.961 3.014-2.117 3.675-.546 9.103 " +
            "1.519 12.09 1.013 1.454 2.208 3.09 3.792 3.039 1.52-.065 2.09-.987 3.935-.987 1.831 0 2.35.987 3.96.948 " +
            "1.637-.026 2.676-1.48 3.676-2.948 1.156-1.688 1.636-3.325 1.662-3.415-.039-.013-3.182-1.221-3.22-4.857" +
            "-.026-3.04 2.48-4.494 2.597-4.559-1.429-2.09-3.623-2.324-4.39-2.376-2-.156-3.675 1.09-4.61 1.09z" +
            "M15.53 3.83c.843-1.012 1.4-2.427 1.245-3.83-1.207.052-2.662.805-3.532 1.818-.78.896-1.454 2.338-1.273 " +
            "3.714 1.338.104 2.715-.688 3.559-1.701";

        private static void DrawAppleIcon(Image<Rgba32> img, RectangleF r)
        {
            if (!SixLabors.ImageSharp.Drawing.Path.TryParseSvgPath(NormalizeSvgPath(ApplePath), out var path)) return;
            float k = MathF.Min(r.Width, r.Height) / 24f;
            var m = System.Numerics.Matrix3x2.CreateScale(k) *
                    System.Numerics.Matrix3x2.CreateTranslation(r.X + (r.Width - 24 * k) / 2, r.Y + (r.Height - 24 * k) / 2);
            img.Mutate(c => c.Fill(Color.White, path.Transform(m)));
        }

        /// <summary>
        /// Разбирает сжатую запись SVG-пути («2.04.027», «-.948», повтор команды без буквы) в явную:
        /// каждое число через пробел и буква перед каждой группой — так её понимает парсер ImageSharp.
        /// </summary>
        private static string NormalizeSvgPath(string d)
        {
            var tokens = System.Text.RegularExpressions.Regex.Matches(d, @"[A-Za-z]|-?(?:\d+\.\d*|\.\d+|\d+)")
                .Select(m => m.Value).ToList();
            var sb = new System.Text.StringBuilder();
            char cmd = ' ';
            int i = 0;
            while (i < tokens.Count)
            {
                if (char.IsLetter(tokens[i][0])) { cmd = tokens[i][0]; i++; if (cmd is 'z' or 'Z') { sb.Append(cmd).Append(' '); continue; } }
                int n = char.ToLowerInvariant(cmd) switch { 'm' or 'l' or 't' => 2, 'h' or 'v' => 1, 's' or 'q' => 4, 'c' => 6, 'a' => 7, _ => 0 };
                if (n == 0 || i + n > tokens.Count) break;
                sb.Append(cmd).Append(' ').Append(string.Join(' ', tokens.Skip(i).Take(n))).Append(' ');
                i += n;
                if (cmd == 'm') cmd = 'l'; else if (cmd == 'M') cmd = 'L';   // повтор после M — это линия
            }
            return sb.ToString().Trim();
        }

        /// <summary>Четырёхцветный треугольник «Play»: синий слева, зелёный сверху, красный снизу, жёлтый справа.</summary>
        private static void DrawPlayIcon(Image<Rgba32> img, RectangleF r)
        {
            float s = MathF.Min(r.Width, r.Height);
            float x = r.X + (r.Width - s * 0.86f) / 2, y = r.Y;
            PointF P(float u, float v) => new(x + u * s, y + v * s);
            var a = P(0, 0); var b = P(0, 1); var tip = P(0.86f, 0.5f);
            var m = P(0.5f, 0.5f);
            var q1 = P(0.86f * 0.62f, 0.5f * 0.62f);                       // на верхнем ребре
            var q2 = P(0.86f * 0.62f, 1 - 0.5f * 0.62f);                   // на нижнем ребре
            img.Mutate(c =>
            {
                c.Fill(Color.FromRgb(0x00, 0xA0, 0xFF), new Polygon(new LinearLineSegment(a, m, b)));
                c.Fill(Color.FromRgb(0x00, 0xD8, 0x6F), new Polygon(new LinearLineSegment(a, q1, m)));
                c.Fill(Color.FromRgb(0xFF, 0x3A, 0x44), new Polygon(new LinearLineSegment(b, m, q2)));
                c.Fill(Color.FromRgb(0xFF, 0xD1, 0x09), new Polygon(new LinearLineSegment(q1, tip, q2, m)));
            });
        }

        public void Dispose()
        {
            _bgLayer.Dispose();
            _cardLayer.Dispose();
            _glow.Dispose();
            _title?.Dispose();
        }
    }

    private static Color Blend(Color a, Color b, float k)
    {
        var x = a.ToPixel<Rgba32>(); var y = b.ToPixel<Rgba32>();
        return Color.FromRgba(
            (byte)(x.R + (y.R - x.R) * k), (byte)(x.G + (y.G - x.G) * k),
            (byte)(x.B + (y.B - x.B) * k), (byte)(x.A + (y.A - x.A) * k));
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
