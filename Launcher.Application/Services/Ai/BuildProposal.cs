/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.RegularExpressions;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

// Advisory selections never supply artifact IDs, grants, or an instruction to install.
// Limit extraction to recognizable list/table entries from the built-in catalog.
internal sealed record BuildProposal(string[] Suggested, string[] Optional)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Entry = new(@"^\s*(?:[*+-] |\d+[.)、]\s*|\|)\s*[*_]*\s*", Options);
    private static readonly Regex Excluded = new(@"排除|未包含|不推荐|不包含|不安装|不要安装|excluded|not included|not recommended", Options);
    private static readonly Regex OptionalItem = new(@"可选|可以额外添加|optional", Options);
    private static readonly Regex Heading = new(@"^\s*(?:#+\s*|[*]{2}[一二三四五六七八九\d]+[.、])", Options);
    private static readonly string[] Names = ModRecommendations.Performance.Concat(ModRecommendations.Convenience)
        .Concat(ModRecommendations.OnRequest).OrderByDescending(n => n.Length).ToArray();

    internal static BuildProposal Read(ChatSession session, string prompt)
    {
        var items = new Dictionary<string, bool>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in session.Messages)
        {
            if (message.Parts.Any(p => p.Kind is ChatPartKind.Rollback or ChatPartKind.Verification))
            {
                items.Clear();
                removed.Clear();
                continue;
            }
            if (message.Role == ChatRole.User)
                ApplyUser(message.Parts[0].Text);
            if (message.Role != ChatRole.Assistant || !message.IsFinal ||
                message.Parts[0] is not { Kind: ChatPartKind.Text, State: ChatPartState.Done } reply)
                continue;
            var excluded = false;
            var optional = false;
            foreach (var line in reply.Text.Split('\n'))
            {
                if (Heading.IsMatch(line))
                {
                    excluded = Excluded.IsMatch(line);
                    optional = OptionalItem.IsMatch(line);
                    continue;
                }
                if (excluded || Excluded.IsMatch(line) || !Entry.IsMatch(line))
                    continue;
                var title = Entry.Replace(line, "", 1).Replace("Entity Culling", "EntityCulling", StringComparison.OrdinalIgnoreCase);
                var name = Names.FirstOrDefault(n => title.StartsWith(n, StringComparison.OrdinalIgnoreCase) &&
                    (title.Length == n.Length || !char.IsAsciiLetterOrDigit(title[n.Length])));
                if (name is not null && !removed.Contains(name))
                    items[name] = optional || OptionalItem.IsMatch(line);
            }
        }
        ApplyUser(prompt);
        return new(items.Where(x => !x.Value).Select(x => x.Key).ToArray(),
            items.Where(x => x.Value).Select(x => x.Key).ToArray());

        void ApplyUser(string text)
        {
            foreach (var clause in Regex.Split(text, @"[，。；,;!?！？\r\n]+"))
            {
                if (!Regex.IsMatch(clause, @"去掉|不要|移除|删除|不需要|不装|remove|exclude|without", Options))
                    continue;
                foreach (var name in Names)
                    if (clause.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                        name == "Xaero's Minimap" && clause.Contains("小地图"))
                    {
                        removed.Add(name);
                        items.Remove(name);
                    }
            }
        }
    }

    internal string[] OmittedFrom(InstancePlan plan) => Suggested.Where(name => !plan.Mods.Any(m =>
        m.Title.Equals(name, StringComparison.OrdinalIgnoreCase) ||
        m.Title.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase) && name != "Sodium" ||
        m.Title.Contains("(" + name + ")", StringComparison.OrdinalIgnoreCase) ||
        m.Title.Replace(" ", "").Equals(name.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))).ToArray();
}
