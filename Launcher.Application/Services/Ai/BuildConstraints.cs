/* BlockHelm Launcher | SPDX-License-Identifier: GPL-3.0-only */

using System.Text.RegularExpressions;

namespace Launcher.Application.Services.Ai;

// User constraints survive follow-up turns. Only explicit user instructions change them.
internal sealed record BuildConstraints(string? Minecraft = null, string? LoaderVersion = null,
    string? InstanceName = null, bool NeedsMods = false, bool? FabricApiRequired = null);

// Only the host's BuildStatus can establish a version conflict. The suggested minimum
// still needs a fresh catalog lookup after the user accepts it.
internal sealed record BuildVersionConflict(string LoaderVersion, string Minimum, string Component)
{
    private static readonly Regex Version = new(@"^\d{1,3}\.\d{1,3}\.\d{1,3}(?:-[a-zA-Z0-9.-]{1,24})?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static BuildVersionConflict? Parse(string? status)
    {
        var lines = status?.Split('\n', StringSplitOptions.TrimEntries);
        return lines is ["loader_incompatible", var current, var minimum, "Fabric API"] &&
            Version.IsMatch(current) && Version.IsMatch(minimum) &&
            TargetVersionCatalog.TryCompareLoader(current, minimum, out var comparison) && comparison < 0
            ? new(current, minimum, "Fabric API") : null;
    }

    internal static BuildVersionConflict? ParseRollback(string? status)
    {
        var lines = status?.Split('\n', StringSplitOptions.TrimEntries);
        return lines is ["mod_rollback", var current, var minimum, var file] &&
            Version.IsMatch(current) && Version.IsMatch(minimum) && (file == "mod" || SafeModFile.IsMatch(file)) &&
            !file.Contains("..", StringComparison.Ordinal) && SensitiveLogText.Redact(file) == file &&
            TargetVersionCatalog.TryCompareLoader(current, minimum, out var comparison) && comparison < 0
            ? new(current, minimum, file) : null;
    }

    private static readonly Regex SafeModFile = new(@"^[a-zA-Z0-9][a-zA-Z0-9 ._+()\[\]-]{0,115}\.jar$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static BuildVersionConflict? FromModFailure(string? code, object? detail, string? loader)
    {
        if (code != "loader_incompatible" || detail is null || loader is null)
            return null;
        var data = System.Text.Json.JsonSerializer.SerializeToElement(detail, AgentPrompt.Json);
        if (data.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !data.TryGetProperty("loader", out var current) || current.ValueKind != System.Text.Json.JsonValueKind.String ||
            !data.TryGetProperty("minimum", out var minimum) || minimum.ValueKind != System.Text.Json.JsonValueKind.String ||
            !data.TryGetProperty("conflictMod", out var file) || file.ValueKind != System.Text.Json.JsonValueKind.String ||
            current.GetString() != loader)
            return null;
        var name = file.GetString()!;
        var safeName = SafeModFile.IsMatch(name) && !name.Contains("..", StringComparison.Ordinal) &&
            SensitiveLogText.Redact(name) == name ? name : "mod";
        return ParseRollback($"mod_rollback\n{loader}\n{minimum.GetString()}\n{safeName}");
    }

    internal string RollbackStatus => $"mod_rollback\n{LoaderVersion}\n{Minimum}\n{Component}";
}

internal static class BuildConstraintConsent
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Consent = new(
        @"^(?:同意|允许|可以|我同意|我允许)(?:你)?(?:更改|修改|调整|升级|改动)(?:该|这个|当前的?|所选的?)?\s*(?:版本|(?:fabric\s*)?loader|加载器)(?:版本)?(?:$|[\s，。,！!；;]|并|且|到|至|为|改)|^(?:yes[, ]+)?(?:i (?:agree|approve|allow) (?:to )?(?:change|changing|update|updating|upgrade|upgrading)|(?:please )?(?:change|update|upgrade))\s+(?:the )?(?:fabric )?loader(?: version)?\b",
        Options);
    private static readonly Regex Negated = new(
        @"不同意|不允许|不能|不要|别(?:改|升级|调整)|不(?:更改|修改|调整|升级|变更)|不想(?:改|升级)|\b(?:not|never|don't|cannot|can't|no)\b",
        Options);
    private static readonly Regex ExplicitVersion = new(@"\d{1,3}\.\d{1,3}\.\d{1,3}(?:-[a-zA-Z0-9.-]+)?", Options);
    private static readonly Regex AcceptPrompt = new(
        @"^(?:我)?同意将(?:Fabric\s*)?(?:加载器|Loader)版本(?:更改|调整|修改)为\s*\d+\.\d+\.\d+[。.!！]?$", Options);

    internal static bool Accepts(string text, BuildVersionConflict conflict)
    {
        if (!(Consent.IsMatch(text) || AcceptPrompt.IsMatch(text)) || Negated.IsMatch(text) ||
            text.Contains('？') || text.Contains('?'))
            return false;
        var versions = ExplicitVersion.Matches(text);
        return versions.Count == 0 || versions.Count == 1 && versions[0].Value == conflict.Minimum;
    }
}
