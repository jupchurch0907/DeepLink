using System.Text;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Automation;

public enum TargetFailureKind
{
    None,
    NotFound,
    Ambiguous,
    Stale,
    OutOfScope
}

public sealed class TargetResolutionException : Exception
{
    public TargetFailureKind Kind { get; }
    public string Code => Kind switch
    {
        TargetFailureKind.Ambiguous => "TARGET_AMBIGUOUS",
        TargetFailureKind.Stale => "TARGET_STALE",
        TargetFailureKind.OutOfScope => "TARGET_OUT_OF_SCOPE",
        _ => "TARGET_NOT_FOUND"
    };

    public TargetResolutionException(TargetFailureKind kind, string detail)
        : base($"{KindToCode(kind)}: {detail}")
    {
        Kind = kind;
    }

    private static string KindToCode(TargetFailureKind kind) => kind switch
    {
        TargetFailureKind.Ambiguous => "TARGET_AMBIGUOUS",
        TargetFailureKind.Stale => "TARGET_STALE",
        TargetFailureKind.OutOfScope => "TARGET_OUT_OF_SCOPE",
        _ => "TARGET_NOT_FOUND"
    };
}

public sealed class OcrPhraseSpan
{
    public string Text { get; init; } = string.Empty;
    public int LineIndex { get; init; }
    public int ScreenX { get; init; }
    public int ScreenY { get; init; }
    public int ScreenW { get; init; }
    public int ScreenH { get; init; }
    public int ImageX { get; init; }
    public int ImageY { get; init; }
    public int ImageW { get; init; }
    public int ImageH { get; init; }
    public int CenterScreenX => ScreenX + ScreenW / 2;
    public int CenterScreenY => ScreenY + ScreenH / 2;
    public int CenterImageX => ImageX + ImageW / 2;
    public int CenterImageY => ImageY + ImageH / 2;
}

/// <summary>
/// Separates permissive candidate discovery from strict execution/assertion target matching.
/// Preserves negations, numbers, and meaning-changing punctuation; enforces control_type,
/// automation_id, window, and unique near_text row/container constraints without silent first-duplicate picking.
/// </summary>
public static class TargetResolutionEngine
{
    /// <summary>
    /// Normalizes case, Unicode quotes/dashes, and whitespace runs WITHOUT dropping negations
    /// ("Don't", "Not", "Un-"), numbers ("1" vs "2"), or punctuation that changes meaning.
    /// </summary>
    public static string NormalizeSemanticLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var sb = new StringBuilder(raw.Length);
        bool prevSpace = true;

        foreach (char c in raw.Trim())
        {
            char mapped = c switch
            {
                '’' or '‘' or '`' or '´' => '\'',
                '“' or '”' => '"',
                '–' or '\u2014' or '−' => '-',
                '\u00A0' or '\t' or '\r' or '\n' => ' ',
                _ => char.ToLowerInvariant(c)
            };

            if (char.IsWhiteSpace(mapped))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(mapped);
                prevSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        return sb.ToString();
    }

    public static bool LabelsEqual(string? a, string? b)
    {
        string na = NormalizeSemanticLabel(a);
        string nb = NormalizeSemanticLabel(b);
        return na.Length > 0 && na == nb;
    }

    /// <summary>
    /// Segments an OCR line into standalone visual control phrases wherever inter-word horizontal
    /// spacing exceeds normal prose word spacing (e.g. two buttons on one row or "Warehouse 2      Edit"),
    /// while keeping multi-word labels like "Don't Save" or "Not saved" intact as one indivisible phrase.
    /// </summary>
    public static List<OcrPhraseSpan> SegmentOcrPhrases(IReadOnlyList<OcrLineInfo> lines)
    {
        var phrases = new List<OcrPhraseSpan>(lines.Count * 2);

        foreach (var line in lines)
        {
            if (line.Words == null || line.Words.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(line.Text))
                {
                    phrases.Add(new OcrPhraseSpan
                    {
                        Text = line.Text.Trim(),
                        LineIndex = line.LineIndex,
                        ScreenX = line.ScreenX, ScreenY = line.ScreenY, ScreenW = line.ScreenW, ScreenH = line.ScreenH,
                        ImageX = line.ImageX, ImageY = line.ImageY, ImageW = line.ImageW, ImageH = line.ImageH
                    });
                }
                continue;
            }

            int gapSplitPx = Math.Max(22, (int)Math.Round(Math.Max(12, line.ScreenH) * 1.15));
            int clusterStart = 0;

            for (int i = 0; i < line.Words.Count; i++)
            {
                bool splitAfter = i + 1 == line.Words.Count;
                if (!splitAfter)
                {
                    int curRight = line.Words[i].ScreenX + line.Words[i].ScreenW;
                    int nextLeft = line.Words[i + 1].ScreenX;
                    if (nextLeft - curRight >= gapSplitPx)
                        splitAfter = true;
                }

                if (splitAfter)
                {
                    phrases.Add(BuildPhraseFromWordRange(line.Words, clusterStart, i - clusterStart + 1, line.LineIndex));
                    clusterStart = i + 1;
                }
            }
        }

        return phrases;
    }

    private static readonly HashSet<string> NegationWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "not", "no", "never", "don't", "dont", "cannot", "can't", "cant",
        "non", "un", "without", "failed", "unable", "isn't", "isnt", "aren't", "arent"
    };

    public static bool WindowTitleMatchesExpected(string? actualTitle, string? expectedQuery)
    {
        string normQuery = NormalizeSemanticLabel(expectedQuery);
        if (normQuery.Length == 0) return true;

        string normTitle = NormalizeSemanticLabel(actualTitle);
        if (normTitle.Length == 0) return false;
        if (normTitle == normQuery) return true;

        var titleTokens = TokenizeWithClauses(normTitle);
        var queryTokens = TokenizeWithClauses(normQuery);
        if (queryTokens.Count == 0 || titleTokens.Count < queryTokens.Count)
            return false;

        bool singleClauseQuery = queryTokens[0].Clause == queryTokens[^1].Clause;
        int m = queryTokens.Count;

        for (int i = 0; i <= titleTokens.Count - m; i++)
        {
            bool wordsMatch = true;
            for (int j = 0; j < m; j++)
            {
                if (titleTokens[i + j].Word != queryTokens[j].Word)
                {
                    wordsMatch = false;
                    break;
                }
            }
            if (!wordsMatch) continue;

            if (singleClauseQuery && titleTokens[i].Clause != titleTokens[i + m - 1].Clause)
                continue;

            // Reject if immediately preceded in the same clause by a negation word (e.g. "Not saved", "Don't Save")
            if (i > 0 &&
                titleTokens[i - 1].Clause == titleTokens[i].Clause &&
                NegationWords.Contains(titleTokens[i - 1].Word))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    public static bool ProcessNameMatchesExpected(string? actualProcess, string? expectedProcess)
    {
        if (string.IsNullOrWhiteSpace(expectedProcess)) return true;
        if (string.IsNullOrWhiteSpace(actualProcess)) return false;

        static string CleanProc(string s)
        {
            string t = s.Trim();
            if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                t = t[..^4];
            return NormalizeSemanticLabel(t);
        }

        string act = CleanProc(actualProcess);
        string exp = CleanProc(expectedProcess);
        return act.Length > 0 && (act == exp || WindowTitleMatchesExpected(act, exp));
    }

    private static List<(string Word, int Clause)> TokenizeWithClauses(string normalized)
    {
        var result = new List<(string Word, int Clause)>();
        int clause = 0;
        var cur = new StringBuilder();

        void Flush()
        {
            if (cur.Length > 0)
            {
                result.Add((cur.ToString(), clause));
                cur.Clear();
            }
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];

            if (c is '(' or ')' or '[' or ']' or '{' or '}' or '|' or '•' or ';' or ',' or '/' or '\\')
            {
                Flush();
                clause++;
                continue;
            }

            if (c == ':' && (i + 1 == normalized.Length || normalized[i + 1] == ' '))
            {
                Flush();
                clause++;
                continue;
            }

            if (c == '-' && cur.Length == 0 && (i == 0 || normalized[i - 1] == ' ') &&
                (i + 1 < normalized.Length && normalized[i + 1] == ' '))
            {
                Flush();
                clause++;
                continue;
            }

            if (c == ' ')
            {
                Flush();
                continue;
            }

            cur.Append(c);
        }

        Flush();
        return result;
    }

    public static List<UiElementInfo> FindStrictUiaMatches(
        IReadOnlyList<UiElementInfo> elements,
        string? elementName,
        string? automationId,
        string? controlType,
        long? requiredWindowHandle = null,
        Win32.RECT? windowBounds = null,
        bool matchElementValue = false)
    {
        string normName = NormalizeSemanticLabel(elementName);
        string normAid = NormalizeSemanticLabel(automationId);
        bool hasName = normName.Length > 0;
        bool hasAid = normAid.Length > 0;
        bool hasCt = !string.IsNullOrWhiteSpace(controlType);

        var list = new List<UiElementInfo>();
        foreach (var el in elements)
        {
            if (requiredWindowHandle.HasValue && requiredWindowHandle.Value != 0 &&
                el.WindowHandle != 0 && el.WindowHandle != requiredWindowHandle.Value)
            {
                continue;
            }

            if (windowBounds.HasValue)
            {
                var b = windowBounds.Value;
                if (el.CenterScreenX < b.Left || el.CenterScreenX >= b.Right ||
                    el.CenterScreenY < b.Top || el.CenterScreenY >= b.Bottom)
                {
                    continue;
                }
            }

            if (hasCt && !el.ControlType.Equals(controlType!.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            if (hasAid && NormalizeSemanticLabel(el.AutomationId) != normAid)
                continue;

            if (hasName)
            {
                bool nameMatches = NormalizeSemanticLabel(el.Name) == normName;
                bool valueMatches = matchElementValue && NormalizeSemanticLabel(el.Value) == normName;
                if (!nameMatches && !valueMatches)
                    continue;
            }

            if (!hasName && !hasAid && !hasCt)
                continue;

            list.Add(el);
        }

        return list
            .OrderBy(e => e.ScreenY)
            .ThenBy(e => e.ScreenX)
            .ToList();
    }

    public static List<OcrPhraseSpan> FindStrictOcrMatches(
        IReadOnlyList<OcrLineInfo> lines,
        string query,
        Win32.RECT? windowBounds = null)
    {
        string normQuery = NormalizeSemanticLabel(query);
        if (normQuery.Length == 0 || lines.Count == 0)
            return new List<OcrPhraseSpan>();

        var phrases = SegmentOcrPhrases(lines);
        var matches = new List<OcrPhraseSpan>();

        foreach (var p in phrases)
        {
            if (windowBounds.HasValue)
            {
                var b = windowBounds.Value;
                if (p.CenterScreenX < b.Left || p.CenterScreenX >= b.Right ||
                    p.CenterScreenY < b.Top || p.CenterScreenY >= b.Bottom)
                {
                    continue;
                }
            }

            if (NormalizeSemanticLabel(p.Text) == normQuery)
            {
                matches.Add(p);
            }
        }

        return matches
            .OrderBy(m => m.ScreenY)
            .ThenBy(m => m.ScreenX)
            .ToList();
    }

    /// <summary>
    /// Filters candidates to the single row or tight form-field container identified by a unique anchor.
    /// </summary>
    public static List<T> FilterByAnchorRowOrContainer<T>(
        IReadOnlyList<T> candidates,
        (int ScreenX, int ScreenY, int ScreenW, int ScreenH) anchor,
        Func<T, (int CenterX, int CenterY, int Height)> selector)
    {
        int anchorCy = anchor.ScreenY + anchor.ScreenH / 2;
        int anchorCx = anchor.ScreenX + anchor.ScreenW / 2;

        // 1a. Primary tight band: controls strictly aligned on the same horizontal row (handles dense 36-44px tables
        //     without pulling in adjacent rows, while still returning all genuine duplicates on the same row).
        var strictRow = candidates
            .Where(c =>
            {
                var (_, cy, ch) = selector(c);
                int strictTol = Math.Max(14, (int)Math.Round(Math.Max(anchor.ScreenH, ch) * 0.65));
                return Math.Abs(cy - anchorCy) <= strictTol;
            })
            .OrderBy(c =>
            {
                var (cx, cy, _) = selector(c);
                return NativeOcrService.RowWeightedDistance(cx, cy, anchorCx, anchorCy);
            })
            .ToList();

        if (strictRow.Count > 0)
            return strictRow;

        // 1b. Secondary horizontal band: taller multi-line rows where anchor and control are vertically offset within one row
        var sameRow = candidates
            .Where(c =>
            {
                var (_, cy, ch) = selector(c);
                int rowTol = Math.Max(34, (int)Math.Round(Math.Max(anchor.ScreenH, ch) * 1.45));
                return Math.Abs(cy - anchorCy) <= rowTol;
            })
            .OrderBy(c =>
            {
                var (cx, cy, _) = selector(c);
                return NativeOcrService.RowWeightedDistance(cx, cy, anchorCx, anchorCy);
            })
            .ToList();

        if (sameRow.Count > 0)
            return sameRow;

        // 2. Secondary: tight vertical form label directly above its control (within 64px below & horizontally aligned)
        int anchorBottom = anchor.ScreenY + anchor.ScreenH;
        int horizTol = Math.Max(130, anchor.ScreenW);
        return candidates
            .Where(c =>
            {
                var (cx, cy, _) = selector(c);
                int dyBelow = cy - anchorBottom;
                return dyBelow >= -6 && dyBelow <= 64 && Math.Abs(cx - anchorCx) <= horizTol;
            })
            .OrderBy(c =>
            {
                var (cx, cy, _) = selector(c);
                return double.Hypot(cx - anchorCx, cy - anchorCy);
            })
            .ToList();
    }

    /// <summary>
    /// Formats up to 5 safe discovery candidates (truncated & sanitized) for error messages without executing anything.
    /// </summary>
    public static string FormatSafeCandidates(
        IReadOnlyList<UiElementInfo> uiaElements,
        IReadOnlyList<OcrLineInfo> ocrLines,
        string? query,
        string? automationId,
        string? controlType)
    {
        var items = new List<string>(5);

        if (!string.IsNullOrWhiteSpace(query) || !string.IsNullOrWhiteSpace(automationId))
        {
            var discUia = UiAutomationService.FindMatchingElements(uiaElements, query, automationId, null);
            foreach (var el in discUia.Take(4))
            {
                items.Add(DescribeUiaCandidate(el));
            }

            if (items.Count < 5 && !string.IsNullOrWhiteSpace(query))
            {
                var discOcr = NativeOcrService.FindMatches(ocrLines, query);
                foreach (var m in discOcr)
                {
                    if (items.Count >= 5) break;
                    string clean = SanitizeLabel(m.Text);
                    string entry = $"OCR \"{clean}\" @screen({m.CenterScreenX},{m.CenterScreenY})";
                    if (!items.Contains(entry, StringComparer.OrdinalIgnoreCase))
                        items.Add(entry);
                }
            }
        }

        if (items.Count == 0)
        {
            foreach (var el in uiaElements.Where(e => !string.IsNullOrWhiteSpace(e.Name)).Take(4))
                items.Add(DescribeUiaCandidate(el));

            foreach (var line in ocrLines.Take(3))
            {
                if (items.Count >= 5) break;
                items.Add($"OCR \"{SanitizeLabel(line.Text)}\" @screen({line.CenterScreenX},{line.CenterScreenY})");
            }
        }

        return items.Count > 0
            ? $"Candidates seen (not clicked): {string.Join("; ", items)}"
            : "No interactive candidates visible in scope.";
    }

    public static string DescribeUiaCandidate(UiElementInfo el)
    {
        string name = SanitizeLabel(el.Name);
        string aid = !string.IsNullOrWhiteSpace(el.AutomationId) ? $" aid={SanitizeLabel(el.AutomationId)}" : "";
        return $"{el.ControlType} \"{name}\"{aid} @screen({el.CenterScreenX},{el.CenterScreenY})";
    }

    public static string SanitizeLabel(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        string oneLine = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return oneLine.Length > 48 ? oneLine[..48] + "…" : oneLine;
    }

    private static OcrPhraseSpan BuildPhraseFromWordRange(List<OcrWordInfo> words, int start, int count, int lineIdx)
    {
        int minSx = int.MaxValue, minSy = int.MaxValue, maxSx = int.MinValue, maxSy = int.MinValue;
        int minIx = int.MaxValue, minIy = int.MaxValue, maxIx = int.MinValue, maxIy = int.MinValue;
        var parts = new string[count];

        for (int i = 0; i < count; i++)
        {
            var w = words[start + i];
            parts[i] = w.Text;
            minSx = Math.Min(minSx, w.ScreenX);
            minSy = Math.Min(minSy, w.ScreenY);
            maxSx = Math.Max(maxSx, w.ScreenX + w.ScreenW);
            maxSy = Math.Max(maxSy, w.ScreenY + w.ScreenH);
            minIx = Math.Min(minIx, w.ImageX);
            minIy = Math.Min(minIy, w.ImageY);
            maxIx = Math.Max(maxIx, w.ImageX + w.ImageW);
            maxIy = Math.Max(maxIy, w.ImageY + w.ImageH);
        }

        return new OcrPhraseSpan
        {
            Text = string.Join(' ', parts),
            LineIndex = lineIdx,
            ScreenX = minSx,
            ScreenY = minSy,
            ScreenW = Math.Max(2, maxSx - minSx),
            ScreenH = Math.Max(2, maxSy - minSy),
            ImageX = minIx,
            ImageY = minIy,
            ImageW = Math.Max(1, maxIx - minIx),
            ImageH = Math.Max(1, maxIy - minIy)
        };
    }
}
