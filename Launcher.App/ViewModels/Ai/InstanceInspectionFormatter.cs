/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Globalization;
using System.Text;
using Launcher.App.Resources;
using Launcher.Application.Services.Ai;

namespace Launcher.App.ViewModels.Ai;

public sealed class InstanceInspectionFormatter : IInstanceInspectionFormatter
{
    public string Format(InstanceInspectionReport report)
    {
        var sections = new List<string>
        {
            "## " + string.Format(Strings.Ai_InspectTitle, Escape(report.Name))
        };
        if (report.Files.Length == 0)
            sections.Add(Strings.Ai_InspectNoFiles);
        else
            sections.Add(List(report.Files));

        if (!report.HasPlan)
            sections.Add(Strings.Ai_InspectNoPlan);
        else
        {
            AddSection(sections, Strings.Ai_InspectMissing, report.Missing);
            AddSection(sections, Strings.Ai_InspectExtra, report.Extra);
            AddSection(sections, Strings.Ai_InspectDuplicates, report.Duplicates);
            if (report.Missing.Length == 0 && report.Extra.Length == 0 && report.Duplicates.Length == 0
                && report.Disabled.Length == 0)
                sections.Add(Strings.Ai_InspectMatch);
        }

        AddSection(sections, Strings.Ai_InspectDisabled, report.Disabled);
        if (!string.IsNullOrEmpty(report.ConflictMod))
            sections.Add(string.Format(Strings.Ai_InspectLoaderConflict, Escape(report.Loader ?? ""),
                Escape(report.Minimum ?? ""), Escape(report.ConflictMod)));
        return string.Join(Environment.NewLine + Environment.NewLine, sections);
    }

    private static void AddSection(List<string> sections, string title, string[] values)
    {
        if (values.Length != 0)
            sections.Add("**" + title + "**" + Environment.NewLine + List(values));
    }

    private static string List(string[] values) => string.Join(Environment.NewLine,
        values.Select(value => "- " + Escape(value)));

    private static string Escape(string value)
    {
        var result = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                result.Append(' ');
                continue;
            }
            // Escape ASCII punctuation so file names cannot introduce Markdown or links.
            if (c is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~')
                result.Append('\\');
            result.Append(c);
        }
        return result.ToString();
    }
}
