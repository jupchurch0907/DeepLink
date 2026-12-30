using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using GeminiDesktop.Models;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace GeminiDesktop.Automation;

/// <summary>
/// Built-in offline Windows 10/11 Native OCR engine (Windows.Media.Ocr).
/// Runs on native 1:1 desktop pixels (up to 2560px) in parallel with UIA3 & resize with zero
/// external dependencies, giving crisp, pixel-exact clickable word & phrase bounding boxes
/// across native apps, hybrid/WebView/Rust/Electron UIs, browsers, RDP, BeyondTrust, VMs,
/// and elevated security dialogs.
/// </summary>
public sealed class NativeOcrService
{
    private readonly OcrEngine? _engine;

    public bool IsAvailable => _engine != null;

    public NativeOcrService()
    {
        try
        {
            _engine = OcrEngine.TryCreateFromUserProfileLanguages()
                ?? OcrEngine.TryCreateFromLanguage(new Language("en-US"));
        }
        catch
        {
            _engine = null;
        }
    }

    /// <summary>
    /// Fast zero-lock snapshot of a GDI+ Bitmap into a WinRT SoftwareBitmap (~1-3ms for 32bpp DXGI)
    /// so WinRT OCR can execute concurrently on a background thread while the caller resizes/encodes
    /// the original Bitmap on another thread without GDI+ thread contention.
    /// </summary>
    public static unsafe SoftwareBitmap? CreateSoftwareBitmap(Bitmap bmp)
    {
        if (bmp.Width < 16 || bmp.Height < 16)
            return null;

        int w = bmp.Width;
        int h = bmp.Height;
        byte[] bgra = new byte[w * h * 4];

        if (bmp.PixelFormat == PixelFormat.Format32bppArgb ||
            bmp.PixelFormat == PixelFormat.Format32bppRgb ||
            bmp.PixelFormat == PixelFormat.Format32bppPArgb)
        {
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, bmp.PixelFormat);
            try
            {
                int rowBytes = w * 4;
                int stride = Math.Abs(data.Stride);
                fixed (byte* dst = bgra)
                {
                    byte* src = (byte*)data.Scan0;
                    if (stride == rowBytes)
                    {
                        Buffer.MemoryCopy(src, dst, bgra.Length, bgra.Length);
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(src + (long)y * stride, dst + (long)y * rowBytes, rowBytes, rowBytes);
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
        else
        {
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                fixed (byte* dstBase = bgra)
                {
                    byte* srcBase = (byte*)data.Scan0;
                    for (int y = 0; y < h; y++)
                    {
                        byte* s = srcBase + (long)y * stride;
                        byte* d = dstBase + (long)y * w * 4;
                        for (int x = 0; x < w; x++)
                        {
                            d[0] = s[0];
                            d[1] = s[1];
                            d[2] = s[2];
                            d[3] = 255;
                            s += 3;
                            d += 4;
                        }
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        var ibuf = bgra.AsBuffer();
        return SoftwareBitmap.CreateCopyFromBuffer(ibuf, BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
    }

    /// <summary>
    /// Runs native Windows OCR directly over a pre-copied SoftwareBitmap (takes ownership & disposes it)
    /// and returns explicit OcrCompleteness status so failed or partial recognition can never masquerade
    /// as verified absence of text.
    /// </summary>
    public async Task<OcrRecognitionResult> RecognizeWithStatusAsync(
        SoftwareBitmap? softwareBmp,
        MonitorInfoDto monitor,
        int cropOffsetMonitorX,
        int cropOffsetMonitorY,
        double ocrToPhysX,
        double ocrToPhysY,
        double imageScaleX,
        double imageScaleY,
        CancellationToken ct = default)
    {
        var lines = new List<OcrLineInfo>();
        if (_engine == null)
        {
            softwareBmp?.Dispose();
            return new OcrRecognitionResult(lines, OcrCompleteness.Unavailable, "Windows Native OCR engine is unavailable.");
        }

        if (softwareBmp == null)
        {
            return new OcrRecognitionResult(lines, OcrCompleteness.Failed, "Could not prepare SoftwareBitmap for OCR.");
        }

        using (softwareBmp)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var ocrResult = await _engine.RecognizeAsync(softwareBmp).AsTask(ct);
                if (ocrResult == null)
                    return new OcrRecognitionResult(lines, OcrCompleteness.Failed, "Windows Native OCR returned null result.");

                if (ocrResult.Lines.Count == 0)
                    return new OcrRecognitionResult(lines, OcrCompleteness.Complete);

                int clipLeft = monitor.X + cropOffsetMonitorX;
                int clipTop = monitor.Y + cropOffsetMonitorY;
                double toImgX = ocrToPhysX / Math.Max(0.0001, imageScaleX);
                double toImgY = ocrToPhysY / Math.Max(0.0001, imageScaleY);

                int lineIdx = 0;
                foreach (var line in ocrResult.Lines)
                {
                    string lineText = (line.Text ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(lineText) || line.Words.Count == 0)
                        continue;

                    double minX = double.MaxValue, minY = double.MaxValue;
                    double maxX = double.MinValue, maxY = double.MinValue;
                    var wordList = new List<OcrWordInfo>(line.Words.Count);

                    foreach (var w in line.Words)
                    {
                        var r = w.BoundingRect;
                        if (r.Width <= 0 || r.Height <= 0) continue;

                        minX = Math.Min(minX, r.X);
                        minY = Math.Min(minY, r.Y);
                        maxX = Math.Max(maxX, r.X + r.Width);
                        maxY = Math.Max(maxY, r.Y + r.Height);

                        wordList.Add(new OcrWordInfo
                        {
                            Text = w.Text,
                            LineIndex = lineIdx,
                            ImageX = (int)Math.Round(r.X * toImgX),
                            ImageY = (int)Math.Round(r.Y * toImgY),
                            ImageW = Math.Max(1, (int)Math.Round(r.Width * toImgX)),
                            ImageH = Math.Max(1, (int)Math.Round(r.Height * toImgY)),
                            ScreenX = clipLeft + (int)Math.Round(r.X * ocrToPhysX),
                            ScreenY = clipTop + (int)Math.Round(r.Y * ocrToPhysY),
                            ScreenW = Math.Max(2, (int)Math.Round(r.Width * ocrToPhysX)),
                            ScreenH = Math.Max(2, (int)Math.Round(r.Height * ocrToPhysY))
                        });
                    }

                    if (wordList.Count == 0) continue;

                    double lw = maxX - minX;
                    double lh = maxY - minY;

                    lines.Add(new OcrLineInfo
                    {
                        LineIndex = lineIdx,
                        Text = lineText,
                        ImageX = (int)Math.Round(minX * toImgX),
                        ImageY = (int)Math.Round(minY * toImgY),
                        ImageW = Math.Max(1, (int)Math.Round(lw * toImgX)),
                        ImageH = Math.Max(1, (int)Math.Round(lh * toImgY)),
                        ScreenX = clipLeft + (int)Math.Round(minX * ocrToPhysX),
                        ScreenY = clipTop + (int)Math.Round(minY * ocrToPhysY),
                        ScreenW = Math.Max(2, (int)Math.Round(lw * ocrToPhysX)),
                        ScreenH = Math.Max(2, (int)Math.Round(lh * ocrToPhysY)),
                        Words = wordList
                    });
                    lineIdx++;
                }

                // Order naturally top-to-bottom (row-grouped within 8px), then left-to-right
                lines.Sort((a, b) =>
                {
                    int rowA = a.ScreenY / 10;
                    int rowB = b.ScreenY / 10;
                    int cmp = rowA.CompareTo(rowB);
                    return cmp != 0 ? cmp : a.ScreenX.CompareTo(b.ScreenX);
                });
                for (int i = 0; i < lines.Count; i++)
                {
                    lines[i].LineIndex = i;
                    foreach (var w in lines[i].Words) w.LineIndex = i;
                }

                return new OcrRecognitionResult(lines, OcrCompleteness.Complete);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Return explicit Failed status instead of masquerading as complete empty OCR!
                return new OcrRecognitionResult(lines, OcrCompleteness.Failed, ex.Message);
            }
        }
    }

    public Task<OcrRecognitionResult> RecognizeWithStatusAsync(
        Bitmap bmp,
        MonitorInfoDto monitor,
        int cropOffsetMonitorX,
        int cropOffsetMonitorY,
        double ocrToPhysX,
        double ocrToPhysY,
        double imageScaleX,
        double imageScaleY,
        CancellationToken ct = default)
    {
        if (_engine == null)
            return Task.FromResult(new OcrRecognitionResult(new List<OcrLineInfo>(), OcrCompleteness.Unavailable, "Windows Native OCR engine is unavailable."));
        var soft = CreateSoftwareBitmap(bmp);
        return RecognizeWithStatusAsync(soft, monitor, cropOffsetMonitorX, cropOffsetMonitorY, ocrToPhysX, ocrToPhysY, imageScaleX, imageScaleY, ct);
    }

    public async Task<List<OcrLineInfo>> RecognizeAsync(
        SoftwareBitmap? softwareBmp,
        MonitorInfoDto monitor,
        int cropOffsetMonitorX,
        int cropOffsetMonitorY,
        double ocrToPhysX,
        double ocrToPhysY,
        double imageScaleX,
        double imageScaleY,
        CancellationToken ct = default)
    {
        var res = await RecognizeWithStatusAsync(
            softwareBmp, monitor, cropOffsetMonitorX, cropOffsetMonitorY,
            ocrToPhysX, ocrToPhysY, imageScaleX, imageScaleY, ct);
        return res.Lines;
    }

    public async Task<List<OcrLineInfo>> RecognizeAsync(
        Bitmap bmp,
        MonitorInfoDto monitor,
        int cropOffsetMonitorX,
        int cropOffsetMonitorY,
        double ocrToPhysX,
        double ocrToPhysY,
        double imageScaleX,
        double imageScaleY,
        CancellationToken ct = default)
    {
        var res = await RecognizeWithStatusAsync(
            bmp, monitor, cropOffsetMonitorX, cropOffsetMonitorY,
            ocrToPhysX, ocrToPhysY, imageScaleX, imageScaleY, ct);
        return res.Lines;
    }

    /// <summary>
    /// Finds all pixel-exact bounding boxes matching a single word or multi-word phrase across
    /// OCR lines, ranked by match precision (exact phrase > exact word > starts-with > contains
    /// > proportional line span > conservative 1-edit fuzzy fallback for OCR glyph confusables).
    /// When preferredBounds is provided (e.g. active foreground window), matches inside those bounds
    /// receive a priority bonus so background windows and the Windows taskbar don't hijack clicks.
    /// When nearScreenPoint is provided, matches are re-ranked by row-weighted proximity to that anchor.
    /// </summary>
    public static List<OcrTextMatch> FindMatches(
        IReadOnlyList<OcrLineInfo> lines,
        string query,
        (int ScreenX, int ScreenY)? nearScreenPoint = null,
        Native.Win32.RECT? preferredBounds = null)
    {
        var matches = new List<OcrTextMatch>();
        if (string.IsNullOrWhiteSpace(query) || lines.Count == 0)
            return matches;

        string trimmed = query.Trim();
        var tokens = SplitTokens(trimmed);
        if (tokens.Length == 0) return matches;

        string compactQuery = StripPunctuationAndSpaces(trimmed);

        foreach (var line in lines)
        {
            if (line.Words.Count == 0) continue;

            // 1. Multi-word contiguous token match on this line (returns tight union rect of ONLY the matched words)
            if (tokens.Length > 1 && line.Words.Count >= tokens.Length)
            {
                for (int start = 0; start <= line.Words.Count - tokens.Length; start++)
                {
                    int score = 0;
                    bool allMatch = true;
                    for (int k = 0; k < tokens.Length; k++)
                    {
                        string wNorm = TrimPunctuation(line.Words[start + k].Text);
                        string tNorm = TrimPunctuation(tokens[k]);
                        if (wNorm.Equals(tNorm, StringComparison.OrdinalIgnoreCase))
                            score += 100;
                        else if (StripPunctuationAndSpaces(wNorm).Equals(StripPunctuationAndSpaces(tNorm), StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(tNorm))
                            score += 90;
                        else if (line.Words[start + k].Text.Contains(tokens[k], StringComparison.OrdinalIgnoreCase))
                            score += 65;
                        else
                        {
                            allMatch = false;
                            break;
                        }
                    }

                    if (allMatch)
                    {
                        matches.Add(BuildSpanMatch(line.Words, start, tokens.Length, score + 40));
                    }
                }
            }

            // 2. Single-word match (also handles hyphenated words like "Add-ons" vs split tokens)
            if (tokens.Length == 1)
            {
                string tNorm = TrimPunctuation(tokens[0]);
                for (int i = 0; i < line.Words.Count; i++)
                {
                    var w = line.Words[i];
                    string wNorm = TrimPunctuation(w.Text);
                    int score = 0;
                    if (w.Text.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) score = 150;
                    else if (wNorm.Equals(tNorm, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(tNorm)) score = 135;
                    else if (compactQuery.Length >= 3 && StripPunctuationAndSpaces(wNorm).Equals(compactQuery, StringComparison.OrdinalIgnoreCase)) score = 125;
                    else if (wNorm.StartsWith(tNorm, StringComparison.OrdinalIgnoreCase) && tNorm.Length >= 2) score = 95;
                    else if (w.Text.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) score = 70;

                    if (score > 0)
                    {
                        matches.Add(BuildSpanMatch(line.Words, i, 1, score));
                    }
                }
            }

            // 3. Fallback substring match across full line text (handles OCR merged/split punctuation)
            // Uses proportional horizontal span interpolation so clicking a substring at the right end of a line hits that exact word!
            if (!matches.Any(m => m.LineIndex == line.LineIndex))
            {
                int idx = line.Text.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    bool exactLine = line.Text.Equals(trimmed, StringComparison.OrdinalIgnoreCase);
                    matches.Add(BuildProportionalLineMatch(line, idx, trimmed.Length, exactLine ? 145 : 65));
                }
                else if (compactQuery.Length >= 4)
                {
                    string compactLine = StripPunctuationAndSpaces(line.Text);
                    int cIdx = compactLine.IndexOf(compactQuery, StringComparison.OrdinalIgnoreCase);
                    if (cIdx >= 0 && compactLine.Length > 0)
                    {
                        double startFrac = (double)cIdx / compactLine.Length;
                        double widthFrac = Math.Clamp((double)compactQuery.Length / compactLine.Length, 0.08, 1.0);
                        matches.Add(BuildFractionalLineMatch(line, startFrac, widthFrac, 58));
                    }
                }
            }
        }

        // 4. Conservative 1-edit / OCR-confusable fuzzy fallback ONLY if zero exact/substring matches exist
        if (matches.Count == 0 && compactQuery.Length >= 4)
        {
            string queryConf = NormalizeOcrConfusables(compactQuery);
            foreach (var line in lines)
            {
                if (line.Words.Count == 0) continue;

                if (tokens.Length == 1)
                {
                    for (int i = 0; i < line.Words.Count; i++)
                    {
                        string wCompact = StripPunctuationAndSpaces(line.Words[i].Text);
                        if (wCompact.Length < 4 || Math.Abs(wCompact.Length - compactQuery.Length) > 1) continue;

                        if (NormalizeOcrConfusables(wCompact).Equals(queryConf, StringComparison.OrdinalIgnoreCase))
                        {
                            matches.Add(BuildSpanMatch(line.Words, i, 1, 52));
                        }
                        else if (compactQuery.Length >= 5 && LevenshteinDistanceAtMostOne(wCompact, compactQuery))
                        {
                            matches.Add(BuildSpanMatch(line.Words, i, 1, 45));
                        }
                    }
                }
                else if (line.Words.Count >= tokens.Length)
                {
                    for (int start = 0; start <= line.Words.Count - tokens.Length; start++)
                    {
                        var sb = new StringBuilder();
                        for (int k = 0; k < tokens.Length; k++)
                            sb.Append(StripPunctuationAndSpaces(line.Words[start + k].Text));
                        string spanCompact = sb.ToString();
                        if (Math.Abs(spanCompact.Length - compactQuery.Length) > 1) continue;

                        if (NormalizeOcrConfusables(spanCompact).Equals(queryConf, StringComparison.OrdinalIgnoreCase) ||
                            (compactQuery.Length >= 6 && LevenshteinDistanceAtMostOne(spanCompact, compactQuery)))
                        {
                            matches.Add(BuildSpanMatch(line.Words, start, tokens.Length, 48));
                        }
                    }
                }
            }
        }

        if (nearScreenPoint.HasValue)
        {
            var anchor = nearScreenPoint.Value;
            // Filter out clearly inferior weak matches if high-confidence matches exist, then sort by row-weighted proximity!
            int bestScore = matches.Count > 0 ? matches.Max(m => m.Score) : 0;
            int minKeepScore = bestScore >= 120 ? 85 : 0;
            return matches
                .Where(m => m.Score >= minKeepScore)
                .OrderBy(m => RowWeightedDistance(m.CenterScreenX, m.CenterScreenY, anchor.ScreenX, anchor.ScreenY))
                .ThenByDescending(m => m.Score)
                .ToList();
        }

        // Prioritize matches inside the active foreground window over background windows / taskbar
        if (preferredBounds.HasValue && matches.Count > 1)
        {
            var b = preferredBounds.Value;
            foreach (var m in matches)
            {
                if (m.CenterScreenX >= b.Left && m.CenterScreenX < b.Right &&
                    m.CenterScreenY >= b.Top && m.CenterScreenY < b.Bottom)
                {
                    m.Score += 40;
                }
            }
        }

        // Default order: best match first, then top-to-bottom, left-to-right
        return matches
            .OrderByDescending(m => m.Score)
            .ThenBy(m => m.ScreenY)
            .ThenBy(m => m.ScreenX)
            .ToList();
    }

    /// <summary>
    /// Row-weighted Euclidean distance: weights vertical delta 3x so controls on the same horizontal row
    /// as a label (e.g. "Use Ferry ....... [Turn on]") strongly beat controls on different rows.
    /// </summary>
    public static double RowWeightedDistance(int x1, int y1, int x2, int y2)
    {
        double dx = x1 - x2;
        double dy = (y1 - y2) * 3.0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static string[] SplitTokens(string s) =>
        s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static OcrTextMatch BuildProportionalLineMatch(OcrLineInfo line, int charStart, int charLen, int score)
    {
        if (line.Text.Length <= 0 || charLen >= line.Text.Length)
        {
            return BuildFractionalLineMatch(line, 0.0, 1.0, score);
        }

        double startFrac = Math.Clamp((double)charStart / line.Text.Length, 0.0, 0.95);
        double widthFrac = Math.Clamp((double)charLen / line.Text.Length, 0.05, 1.0 - startFrac);
        return BuildFractionalLineMatch(line, startFrac, widthFrac, score);
    }

    private static OcrTextMatch BuildFractionalLineMatch(OcrLineInfo line, double startFrac, double widthFrac, int score)
    {
        int imgX = line.ImageX + (int)Math.Round(line.ImageW * startFrac);
        int imgW = Math.Max(4, (int)Math.Round(line.ImageW * widthFrac));
        int scrX = line.ScreenX + (int)Math.Round(line.ScreenW * startFrac);
        int scrW = Math.Max(6, (int)Math.Round(line.ScreenW * widthFrac));

        return new OcrTextMatch
        {
            Text = line.Text,
            LineIndex = line.LineIndex,
            Score = score,
            ImageX = imgX,
            ImageY = line.ImageY,
            ImageW = imgW,
            ImageH = line.ImageH,
            ScreenX = scrX,
            ScreenY = line.ScreenY,
            ScreenW = scrW,
            ScreenH = line.ScreenH
        };
    }

    private static OcrTextMatch BuildSpanMatch(List<OcrWordInfo> words, int start, int count, int score)
    {
        int minIx = int.MaxValue, minIy = int.MaxValue, maxIx = int.MinValue, maxIy = int.MinValue;
        int minSx = int.MaxValue, minSy = int.MaxValue, maxSx = int.MinValue, maxSy = int.MinValue;
        var parts = new string[count];

        for (int i = 0; i < count; i++)
        {
            var w = words[start + i];
            parts[i] = w.Text;
            minIx = Math.Min(minIx, w.ImageX);
            minIy = Math.Min(minIy, w.ImageY);
            maxIx = Math.Max(maxIx, w.ImageX + w.ImageW);
            maxIy = Math.Max(maxIy, w.ImageY + w.ImageH);
            minSx = Math.Min(minSx, w.ScreenX);
            minSy = Math.Min(minSy, w.ScreenY);
            maxSx = Math.Max(maxSx, w.ScreenX + w.ScreenW);
            maxSy = Math.Max(maxSy, w.ScreenY + w.ScreenH);
        }

        return new OcrTextMatch
        {
            Text = string.Join(' ', parts),
            LineIndex = words[start].LineIndex,
            Score = score,
            ImageX = minIx,
            ImageY = minIy,
            ImageW = Math.Max(1, maxIx - minIx),
            ImageH = Math.Max(1, maxIy - minIy),
            ScreenX = minSx,
            ScreenY = minSy,
            ScreenW = Math.Max(2, maxSx - minSx),
            ScreenH = Math.Max(2, maxSy - minSy)
        };
    }

    private static string TrimPunctuation(string s) =>
        s.Trim(' ', '.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '"', '\'', '…', '-', '–', '\u2014', '•', '·');

    private static string StripPunctuationAndSpaces(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string NormalizeOcrConfusables(string s) =>
        s.ToLowerInvariant()
         .Replace('1', 'l')
         .Replace('i', 'l')
         .Replace('0', 'o');

    private static bool LevenshteinDistanceAtMostOne(string a, string b)
    {
        int lenA = a.Length, lenB = b.Length;
        if (Math.Abs(lenA - lenB) > 1) return false;
        int i = 0, j = 0, edits = 0;
        while (i < lenA && j < lenB)
        {
            if (char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[j]))
            {
                i++;
                j++;
            }
            else
            {
                if (++edits > 1) return false;
                if (lenA > lenB) i++;
                else if (lenB > lenA) j++;
                else { i++; j++; }
            }
        }
        if (i < lenA || j < lenB) edits++;
        return edits <= 1;
    }
}

public sealed class OcrTextMatch
{
    public string Text { get; set; } = string.Empty;
    public int LineIndex { get; set; }
    public int Score { get; set; }
    public int ImageX { get; set; }
    public int ImageY { get; set; }
    public int ImageW { get; set; }
    public int ImageH { get; set; }
    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
    public int ScreenW { get; set; }
    public int ScreenH { get; set; }
    public int CenterImageX => ImageX + ImageW / 2;
    public int CenterImageY => ImageY + ImageH / 2;
    public int CenterScreenX => ScreenX + ScreenW / 2;
    public int CenterScreenY => ScreenY + ScreenH / 2;
}
