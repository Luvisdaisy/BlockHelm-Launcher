/* BlockHelm Launcher | SPDX-License-Identifier: GPL-3.0-only */

using System.Text.RegularExpressions;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

// A completed rollback can supply selection hints. It never restores a draft or a grant.
internal static class BuildTaskRecovery
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Retry = new(
        @"^(?:请|帮我|我想|现在|可以)*(?:重试|再试一次|重新创建|重新构建|按照(?:目前|原来|之前|原有|这个)(?:的)?方案(?:重新)?创建|按(?:原|之前|刚才)(?:的)?方案(?:重新)?创建|retry\b|try again\b)|^确认(?:无误)?(?:[，,\s]*(?:安装|创建)实例)?[。.!！]?$", Options);
    private static readonly Regex RenameAndCreate = new(
        @"(?:实例名(?:称)?|实例叫|改名).{0,80}(?:重新创建|创建实例|创建并安装)|(?:重新创建|按照目前的方案创建实例).{0,80}(?:实例名(?:称)?|实例叫|改名)", Options);
    private static readonly Regex NewTask = new(@"新任务|创建新实例|全新方案|从头设计|重新设计|不要沿用|不沿用|不用之前|取消|停止|别创建|不要创建|只(?:看|检查|推荐)|为什么|怎么|如何|是否|能否|会怎样|\b(?:cancel|stop|new task|from scratch|do not|don't|why|how)\b", Options);
    private static readonly Regex Consent = new(@"^(?:我)?(?:同意|允许|可以)(?:你)?(?:更改|修改|调整|升级|改动|将)|^(?:yes[, ]+)?i (?:agree|approve|allow)\b", Options);

    internal static (InstancePlan Plan, BuildVersionConflict? Conflict, int RollbackIndex)? Find(ChatSession session, string prompt)
    {
        var consent = Consent.IsMatch(prompt);
        if (NewTask.IsMatch(prompt) || !(Retry.IsMatch(prompt) || RenameAndCreate.IsMatch(prompt) || consent))
            return null;

        for (var i = session.Messages.Count - 1; i >= 0; i--)
        {
            var message = session.Messages[i];
            if (message.Role == ChatRole.User)
            {
                // A different intervening request ends the recovery chain.
                var text = message.Parts.FirstOrDefault(p => p.Kind == ChatPartKind.Text)?.Text ?? "";
                if (NewTask.IsMatch(text) || !(Retry.IsMatch(text) || RenameAndCreate.IsMatch(text)))
                    return null;
                continue;
            }
            if (message.Parts.Any(p => p.Kind == ChatPartKind.Verification))
                return null;
            var rollback = message.Parts.FirstOrDefault(p => p.Kind == ChatPartKind.Rollback);
            if (rollback is null)
            {
                if (message.Role == ChatRole.Tool && message.Parts.Any(p => p.Tool is { RequiresApproval: true,
                    Stage: ToolStage.Completed or ToolStage.Failed or ToolStage.Cancelled or ToolStage.Rejected }))
                    return null;
                continue;
            }
            // Standalone rollbacks can follow cancellation or a storage failure. They do
            // not establish a resumable failed build.
            if (message.Role != ChatRole.Tool || !message.Parts.Any(p => p.Tool is
                    { Stage: ToolStage.Failed, ErrorCode: not null }) ||
                message.Parts.Any(p => p.Tool?.ErrorCode == "cancelled") ||
                message.Parts.Any(p => p.Approval is ApprovalDecision.Cancelled or ApprovalDecision.Rejected) ||
                rollback is not { State: ChatPartState.Done, Error: ChatError.RolledBack })
                return null;

            for (var j = i; j >= 0; j--)
            {
                var prior = session.Messages[j];
                if (j != i && (prior.Role == ChatRole.User || prior.Parts.Any(p =>
                    p.Kind is ChatPartKind.Rollback or ChatPartKind.Verification)))
                    return null;
                if (prior.Role != ChatRole.Tool ||
                    !prior.Parts.Any(p => p.Kind == ChatPartKind.Approval && p.Approval == ApprovalDecision.Once))
                    continue;
                var create = prior.Parts.Select(p => p.Tool).FirstOrDefault(t => t is
                    { Name: "create_instance", Stage: ToolStage.Completed, RequiresApproval: true, ErrorCode: null });
                if (create?.Preview?.Plan is not { } plan || !PreparedBuild.IsValid(plan) || plan.InstanceName != rollback.Text)
                    continue;
                if (plan.LoaderKind != Launcher.Domain.Models.LoaderKind.Fabric)
                    return null;
                var status = message.Parts.SkipWhile(p => p.Kind != ChatPartKind.Rollback).Skip(1)
                    .FirstOrDefault(p => p.Kind == ChatPartKind.BuildStatus && p.State == ChatPartState.Done);
                var conflict = message.Role == ChatRole.Tool && message.Parts.Any(p => p.Tool is
                    { Name: "get_instance_mods", Stage: ToolStage.Failed, ErrorCode: "loader_incompatible" })
                    ? BuildVersionConflict.ParseRollback(status?.Text) : null;
                if (conflict?.LoaderVersion != plan.LoaderVersion)
                    conflict = null;
                if (consent && (conflict is null || !BuildConstraintConsent.Accepts(prompt, conflict)))
                    return null;
                return (plan, conflict, i);
            }
            return null;
        }
        return null;
    }
}
