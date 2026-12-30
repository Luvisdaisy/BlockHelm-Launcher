/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text;

namespace Launcher.Application.Services.Ai;

// The visible plan is free-form Markdown written by a model. Compare its meaningful text
// instead of raw characters so emoji in Modrinth titles, Markdown emphasis and different
// dash/enumeration punctuation do not invalidate an otherwise correct plan.
internal static class VisiblePlanMatcher
{
    internal static string Normalize(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var builder = new StringBuilder(text.Length);
        var separator = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || rune.Value is '+' or '.')
            {
                if (separator && builder.Length > 0)
                    builder.Append(' ');
                separator = false;
                builder.Append(rune.ToString());
            }
            else
            {
                separator = true;
            }
        }
        return builder.ToString().ToLowerInvariant();
    }

    internal static bool HasTargetLine(string text, string planLine)
    {
        var expected = Normalize(planLine);
        if (expected.Length == 0)
            return false;
        var matches = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var normalized = Normalize(raw);
            if (normalized == expected ||
                raw.Contains('·') && normalized.StartsWith("minecraft ", StringComparison.Ordinal))
                matches.Add(normalized);
        }
        return matches.Count == 1 && matches[0] == expected;
    }

    internal static bool ContainsLabel(string text, string label)
    {
        var normalizedText = Normalize(text);
        var normalizedLabel = Normalize(label);
        if (normalizedText.Length == 0 || normalizedLabel.Length == 0)
            return false;
        var start = 0;
        while ((start = normalizedText.IndexOf(normalizedLabel, start, StringComparison.Ordinal)) >= 0)
        {
            var before = start == 0 || normalizedText[start - 1] == ' ';
            var end = start + normalizedLabel.Length;
            if (before && IsBoundary(normalizedText, end))
                return true;
            start++;
        }
        return false;
    }

    private static bool IsBoundary(string text, int index)
    {
        if (index == text.Length || text[index] == ' ')
            return true;
        // Keep sentence punctuation after a version without letting "1.2.3" match "1.2.3.1".
        return text[index] == '.' && (index + 1 == text.Length || text[index + 1] == ' ');
    }
}
