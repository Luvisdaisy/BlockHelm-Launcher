/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using Launcher.Domain.Models;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

internal sealed record Candidate(string ProjectId, string Title, string VersionId, string VersionNumber, string VersionType);

// Rehydrate identifiers from completed tool exchanges only. Historical projects and versions
// are hints, never installable objects. No instance handles, approvals or callbacks are replayed.
internal sealed class AgentDiscovery
{
    private int sequence;
    private readonly Dictionary<string, string> preferred = new(StringComparer.Ordinal);
    internal ResolvedTarget? Target { get; private set; }
    internal bool ResolutionFailed { get; set; }
    internal bool RestoredTarget { get; set; }
    internal bool TargetChanged { get; private set; }
    internal Dictionary<string, ResourceProject> Projects { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, ModChoice> Choices { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Candidate> Historical { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> RestoredProjects { get; } = new(StringComparer.Ordinal);
    internal IReadOnlyList<ChatMessage> UserRequests { get; private set; } = [];
    internal VisiblePlan? ProposedPlan { get; private set; }
    internal InstancePlan? Draft { get; set; }

    internal ResolvedTarget Activate(string game, LoaderKind loader, string? version, ModrinthVersionInfo? api,
        string? restoredId = null)
    {
        ResolutionFailed = false;
        RestoredTarget = restoredId is not null;
        if (Target is { } previous && previous.Minecraft == game && previous.LoaderKind == loader &&
            previous.LoaderVersion == version && previous.Api?.VersionId == api?.VersionId)
            return Target = previous with { Api = api };

        TargetChanged = Target is not null;
        preferred.Clear();
        Projects.Clear();
        RestoredProjects.Clear();
        Choices.Clear();
        Historical.Clear();
        ProposedPlan = null;
        Draft = null;
        if (restoredId is not null && int.TryParse(restoredId.AsSpan(1), out var index))
            sequence = Math.Max(index, sequence);
        return Target = new(restoredId ?? $"t{++sequence}", game, loader, version, api);
    }

    internal void RecordPlan(string text)
    {
        if (Target is { } target && !string.IsNullOrWhiteSpace(text) &&
            VisiblePlanMatcher.HasTargetLine(text, target.PlanLine))
            ProposedPlan = new(target.TargetId, text);
    }

    internal bool HasAnyVersions => Choices.Count > 0 || Historical.Count > 0;

    internal bool HasVersion(string projectId) => Choices.Values.Any(c => c.Project.ProjectId == projectId)
        || Historical.Values.Any(c => c.ProjectId == projectId);

    internal IEnumerable<Candidate> Candidates() => Choices.Values.OrderByDescending(c => c.Version.PublishedAt)
        .Select(c => new Candidate(c.Project.ProjectId, c.Project.Title, c.Version.VersionId,
            c.Version.VersionNumber, c.Version.VersionType))
        .Concat(Historical.Values)
        .OrderByDescending(c => preferred.GetValueOrDefault(c.ProjectId) == c.VersionId)
        .DistinctBy(c => c.ProjectId)
        .Select(c => c with { Title = AgentPrompt.Limit(c.Title, 60) });

    internal void Prefer(string projectId, string versionId) => preferred[projectId] = versionId;

    internal void ForgetVersions(string projectId)
    {
        preferred.Remove(projectId);
        foreach (var key in Choices.Where(p => p.Value.Project.ProjectId == projectId).Select(p => p.Key).ToArray())
            Choices.Remove(key);
        foreach (var key in Historical.Where(p => p.Value.ProjectId == projectId).Select(p => p.Key).ToArray())
            Historical.Remove(key);
    }

    internal void Restore(ChatSession session)
    {
        // Keep the original constraints and recent corrections at user priority if the history budget drops them.
        var requests = session.Messages.Where(m => m.Role == ChatRole.User &&
            m.Parts.FirstOrDefault() is { Kind: ChatPartKind.Text, State: ChatPartState.Done }).ToArray();
        UserRequests = requests.Take(1).Concat(requests.TakeLast(4)).DistinctBy(m => m.Id).ToArray();
        foreach (var (message, part) in session.Messages.SelectMany(m => m.Parts.Select(p => (m, p))))
        {
            if (message.Role == ChatRole.Assistant && part is { Kind: ChatPartKind.Text, State: ChatPartState.Done })
                RecordPlan(part.Text);
            if (message.Role != ChatRole.Tool || part.Kind != ChatPartKind.ToolExecution || part.Tool is not { } tool)
                continue;
            if (tool.Name == "resolve_target_versions")
                ResolutionFailed = true;
            if (part.State != ChatPartState.Done || tool.Stage != ToolStage.Completed || tool.ErrorCode is not null)
            {
                if (tool.Name == "get_mod_versions" && Identifier(tool.Arguments, "projectId") is { } failed)
                    ForgetVersions(failed);
                continue;
            }
            if (tool.Name == "create_instance")
            {
                Draft = null;
                ProposedPlan = null;
                continue;
            }
            if (tool.Name == "prepare_instance" && tool.Preview?.Plan is { } plan &&
                plan.TargetId == Target?.TargetId && PreparedBuild.IsValid(plan))
                Draft = plan;
            if (tool.Name is not ("resolve_target_versions" or "search_mods" or "get_mod_versions") ||
                tool.Result is not { Length: <= 8192 } result)
                continue;
            try
            {
                using var document = JsonDocument.Parse(result);
                Replay(tool, document.RootElement);
            }
            catch (JsonException) { /* Older or truncated result. Rediscover on demand. */ }
        }
    }

    private void Replay(ToolExecution tool, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return;
        if (tool.Name == "resolve_target_versions" && Id(data, "targetId") is { } handle &&
            Id(data, "minecraftVersion") is { } game && Id(data, "loader") is { } kind &&
            Enum.TryParse<LoaderKind>(kind, true, out var loader) && Enum.IsDefined(loader) &&
            Id(data, "fabricApiVersion") is { } api)
        {
            Activate(game, loader, Id(data, "loaderVersion"), api == "none" ? null :
                new() { VersionId = api, VersionNumber = Id(data, "fabricApi") ?? "" }, handle);
            return;
        }
        if (Target is null)
            return;
        if (tool.Name == "search_mods" && data.TryGetProperty("projects", out var projects)
            && projects.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in projects.EnumerateArray().Take(10))
                if (Id(item, "projectId") is { } id && Id(item, "title") is { } title)
                {
                    Projects[id] = new() { ProjectId = id, Title = title, Source = ResourceProjectSource.Modrinth };
                    RestoredProjects.Add(id);
                }
        }
        if (tool.Name != "get_mod_versions" || Identifier(tool.Arguments, "projectId") is not { } projectId)
            return;
        ForgetVersions(projectId);
        if (Id(data, "projectId") != projectId || !Projects.TryGetValue(projectId, out var project) ||
            !data.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array ||
            data.TryGetProperty("alreadyIncluded", out var bundled) && bundled.ValueKind == JsonValueKind.True)
            return;
        if ((Id(data, "selectedVersionId") ?? Id(data, "latestCompatibleId")) is { } selected)
            Prefer(projectId, selected);
        foreach (var item in versions.EnumerateArray().Take(6))
            if (Id(item, "versionId") is { } id && Id(item, "versionNumber") is { } number)
                Historical[id] = new(projectId, project.Title, id, number, Id(item, "versionType") ?? "");
    }

    private static string? Identifier(string arguments, string field)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            return Id(document.RootElement, field);
        }
        catch (JsonException) { return null; }
    }

    private static string? Id(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 128 } text &&
        !text.Any(char.IsControl) ? text : null;
}
