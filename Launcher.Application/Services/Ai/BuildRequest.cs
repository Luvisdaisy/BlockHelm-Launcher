/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Domain.Models.Ai;

namespace Launcher.Application.Services.Ai;

// Rebuild constraints from user turns only. A model's suggestion, a log or an old
// approval must never override a pin or serve as permission to write.
internal sealed class BuildRequest
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Game = new(@"(?:minecraft|mc|游戏版本|我的世界)\s*(?:版本|固定在?|改为|改成|为|是|[:：]|\s)*(1\.\d{1,2}(?:\.\d{1,2})?)", Options);
    private static readonly Regex Fabric = new(@"fabric\s*loader\s*(?:版本|固定在?|改为|改成|锁定|使用|为|是|[:：]|\s)*(0\.\d{1,3}\.\d{1,3})", Options);
    private static readonly Regex Name = new(@"(?:实例名(?:称)?|实例叫|named)\s*(?:改成|改为|叫|是|为|[:：])?\s*[""“‘'「]?([\p{L}\d_-]+(?:\.[\p{L}\d_-]+)*)", Options);
    private static readonly Regex Create = new(@"(?:创建|新建|构建|搭建).{0,18}(?:实例|整合包|客户端)|(?:create|build|make)\s+(?:a |an |the |new )*(?:instance|modpack)\b", Options);
    private static readonly Regex Question = new(@"怎么|如何|为什么|能否解释|how (?:do|can|to)|why ", Options);
    private static readonly Regex Advice = new(@"(?:先不|不要|暂不|不用|别|禁止|无需)(?:直接|立即|实际|自动)?(?:创建|安装|新建|执行|构建)|只(?:看|要|给|推荐|做)方案|do not (?:install|create)", Options);
    private static readonly Regex Continue = new(@"^(?:是|好的?|确认|继续|开始|重试|执行|重新开始|再试一次|按(?:照)?(?:你的|之前的)?(?:方案\s*[\d一二三四五六七八九A-C]?|建议)(?:走|开始执行|执行|继续)|继续[，, ]*(?:开始)?(?:构建|创建|执行)|继续(?:搜索|查找|查询)(?:兼容(?:的)?版本)?|yes|retry|continue|continue (?:searching|search)(?: for compatible versions)?)[。.!！]?$", Options);
    private static readonly Regex Modded = new(@"模组|mod[s]?\b|小地图|优化客户端|优化整合包", Options);
    private static readonly Regex FalseProgress = new(@"(?:正在|已经|已开始|即将|马上|立即|将为|准备好).{0,32}(?:安装|创建|构建|注入)|(?:实例|安装|创建|构建).{0,12}(?:成功|就绪|完成|创建中|安装中)|请稍候|请稍等|正在重新|creating|installing|created successfully|(?:instance|pack).{0,24}(?:created|ready|installed)|(?:successfully|already) (?:created|installed|built)", Options);
    private static readonly Regex Inspect = new(@"检查|核对|核验|验收|查看|列出|对比|比较|盘点|inspect\b|check\b|verify\b|list\b|compare\b", Options);
    private static readonly Regex InspectSubject = new(@"实例|模组|依赖|instance\b|mods?\b|dependenc(?:y|ies)\b", Options);
    private static readonly Regex PastCreation = new(@"(?:创建|新建|构建|搭建)的|(?:已|刚|刚刚)(?:经)?(?:创建|新建|构建|搭建)|(?:previously|just|already) (?:created|built)", Options);
    private static readonly Regex UnsupportedClaim = new(@"经(?:查询|核实|验证)|通过工具|已(?:经)?(?:查询|核实|验证)|不存在|不兼容|必须升级|严重兼容性|仅适用于|完美兼容|无法使用|无法用于", Options);
    private static readonly Regex UnverifiedReleaseClaim = new(
        @"(?:不需要|无需|不用).{0,6}启动(?:游戏)?.{0,4}(?:测试|验证)|(?:全部|均)与.{0,20}(?:loader|加载器).{0,12}兼容|" +
        @"(?:所有|全部|这些|上述|所选|每个).{0,12}(?:模组|推荐|mods?).{0,32}(?:完全兼容|完美兼容|100%兼容|正式版|稳定版|均可正常安装)|已严格匹配.{0,12}(?:loader|加载器)|(?:全部|完全|完美)(?:兼容|适配)|(?:all|every)\s+(?:the\s+)?mods?.{0,30}(?:are (?:stable|releases?|fully compatible)|fully compatible|100% compatible)|(?:fully|perfectly) compatible", Options);
    private static readonly Regex Sentences = new(@"[^。！？!?；;\r\n]+[。！？!?；;]?", Options);
    private static readonly Regex ApiMention = new(@"fabric\s*api", Options);
    private static readonly Regex NoApi = new(@"(?:不要|不使用|不用|不装|禁用|排除)\s*(?:使用|安装)?\s*fabric\s*api|(?:no|without|disable) fabric api\b", Options);
    private static readonly Regex SelectApi = new(@"(?:选择|使用|安装|需要|兼容|选用|搭配).{0,18}fabric\s*api|fabric\s*api.{0,18}(?:选择|选用|请选择|兼容|需要|使用)|(?:use|include|compatible).{0,18}fabric api\b", Options);
    private static readonly Regex ServerGuarantee = new(
        @"(?:不会|绝不|保证|无法).{0,18}(?:反作弊|反外挂|被封禁)|(?:完全|绝对)公平|无服务器检测风险|所有服务器(?:均|都)?(?:允许|可用)|(?:guaranteed?|always|never|won't|will not|undetectable).{0,30}(?:anti[\s-]?cheat|on all servers)|(?:allowed|safe) on (?:all|every) servers?", Options);
    private static readonly Regex NegativePin = new(@"不要|不同意|不允许|不能|不想|别|\b(?:not|never|don't|cannot|can't)\b", Options);

    internal BuildConstraints Constraints { get; private set; } = new();
    internal BuildVersionConflict? VersionConflict { get; private set; }
    internal InstancePlan? RecoveredPlan { get; private set; }
    internal string? RetryEdits { get; private set; }
    internal BuildVersionConflict? RecoveredConflict { get; private set; }
    internal string? Minecraft => Constraints.Minecraft;
    internal string? LoaderVersion => Constraints.LoaderVersion;
    internal string? InstanceName => Constraints.InstanceName;
    internal bool WantsCreation { get; private set; }
    internal string? PendingBuildGoal { get; private set; }
    internal bool AdviceOnly { get; private set; }
    internal bool InspectBuild { get; private set; }
    internal bool NeedsMods => Constraints.NeedsMods;
    internal bool Active { get; private set; }
    internal bool Conflict { get; private set; }
    internal bool HasPins => Minecraft is not null && LoaderVersion is not null;
    internal void Resolved()
    {
        Conflict = false;
        VersionConflict = null;
    }
    internal int Corrections { get; private set; }

    internal void Read(ChatSession session, string prompt)
    {
        if (BuildTaskRecovery.Find(session, prompt) is { } recovery)
        {
            RecoveredPlan = recovery.Plan;
            RecoveredConflict = VersionConflict = recovery.Conflict;
            Constraints = new(recovery.Plan.Minecraft, recovery.Plan.LoaderVersion, recovery.Plan.InstanceName,
                !recovery.Plan.Mods.IsEmpty, recovery.Plan.FabricApiId is not null);
            Active = WantsCreation = true;
            var edits = session.Messages.Skip(recovery.RollbackIndex + 1).Where(m => m.Role == ChatRole.User)
                .SelectMany(m => m.Parts.Where(p => p.Kind == ChatPartKind.Text).Select(p => p.Text)).Append(prompt).ToArray();
            RetryEdits = string.Join("\n", edits);
            foreach (var edit in edits)
                Apply(edit.Trim(), recovering: true);
            return;
        }
        var start = session.Messages.Count;
        while (start > 0 && !session.Messages[start - 1].Parts.Any(p =>
            p.Kind is ChatPartKind.Verification or ChatPartKind.Rollback))
            start--;
        foreach (var message in session.Messages.Skip(start))
        {
            if (message.Role == ChatRole.User && message.Parts.FirstOrDefault() is { Kind: ChatPartKind.Text } part)
                Apply(part.Text.Trim());
            if (message.Role == ChatRole.Assistant && message.IsFinal)
                VersionConflict = null;
            if (message.Role == ChatRole.Assistant && message.Parts.FirstOrDefault(p =>
                p.Kind == ChatPartKind.BuildStatus && p.Text != "server_rules_unverified") is { State: ChatPartState.Done } status)
                ObserveStatus(status.Text);
            if (message.Role == ChatRole.Tool && message.Parts.Any(p => p.Tool?.ErrorCode is "api_unavailable" or "api_search_pending"))
                VersionConflict = null;
            if (message.Parts.Any(p => p.Approval is ApprovalDecision.Rejected or ApprovalDecision.Cancelled))
            {
                WantsCreation = false;
                PendingBuildGoal = null;
            }
        }
        Apply(prompt.Trim());
    }

    private void ObserveStatus(string status)
    {
        var conflict = BuildVersionConflict.Parse(status);
        VersionConflict = conflict is not null && conflict.LoaderVersion == LoaderVersion ? conflict : null;
    }

    private void Apply(string text, bool recovering = false)
    {
        // Consent applies only to the current host-verified conflict and only to its
        // loader minimum. A plain continuation or an assistant suggestion cannot unpin.
        var accepted = VersionConflict is { } conflict && conflict.LoaderVersion == LoaderVersion &&
            BuildConstraintConsent.Accepts(text, conflict);
        if (accepted)
        {
            Constraints = Constraints with { LoaderVersion = VersionConflict!.Minimum };
            VersionConflict = null;
        }
        var previousCreation = WantsCreation;
        var game = PositivePin(Game, text);
        var fabric = PositivePin(Fabric, text);
        var past = PastCreation.IsMatch(text);
        var create = Create.IsMatch(PastCreation.Replace(text, "")) ||
            !past && Active && Name.IsMatch(text) && text.Contains("创建");
        var inspection = Inspect.Match(text);
        // A reference to a previously created instance must never grant creation intent.
        InspectBuild = inspection.Success && InspectSubject.IsMatch(text) &&
            past && !create && !Regex.IsMatch(text, @"启动|崩溃|报错|内存|更新|java|launch|crash|update|\bstart\b", Options);
        if (InspectBuild)
        {
            PendingBuildGoal = null;
            Active = WantsCreation = AdviceOnly = false;
            return;
        }
        var advice = Advice.IsMatch(text) || create && Question.IsMatch(text);
        var resume = Continue.IsMatch(text) || recovering;
        var mods = Modded.IsMatch(text);
        var releaseLoader = !fabric.Success && !NegativePin.IsMatch(text) && Regex.IsMatch(text,
            @"(?:取消|解除|放宽).{0,12}(?:loader|加载器).{0,6}(?:限制|固定|锁定)|(?:loader|加载器).{0,6}(?:改为自动|不再固定)", Options);
        if (game.Success)
        {
            if (Minecraft != game.Groups[1].Value)
                VersionConflict = null;
            Constraints = Constraints with { Minecraft = game.Groups[1].Value };
        }
        if (fabric.Success)
        {
            if (LoaderVersion != fabric.Groups[1].Value)
                VersionConflict = null;
            Constraints = Constraints with { LoaderVersion = fabric.Groups[1].Value };
        }
        else if (releaseLoader)
        {
            Constraints = Constraints with { LoaderVersion = null };
            VersionConflict = null;
        }

        if (Regex.IsMatch(text, @"不(?:要|装|需要)(?:任何)?模组|纯净实例|原版无模组|no mods", Options))
            Constraints = Constraints with { NeedsMods = false };
        else if (mods)
            Constraints = Constraints with { NeedsMods = true };
        if (NoApi.IsMatch(text))
            Constraints = Constraints with { FabricApiRequired = false };
        else if (ApiMention.IsMatch(text) && SelectApi.IsMatch(text))
            Constraints = Constraints with { FabricApiRequired = true };
        Active = create || fabric.Success || advice && (game.Success || mods || Active || text.Contains("客户端")) ||
            Active && (resume || mods || game.Success || text is "A" or "B" || text.Contains("方案") ||
                accepted || releaseLoader || VersionConflict is not null && Regex.IsMatch(text, "版本|loader|加载器", Options));
        WantsCreation = !advice && (create || (resume || accepted || releaseLoader) && previousCreation);
        // Carry goals through explicit continuations only. A new goal, rejection,
        // verification or unrelated user message breaks the chain.
        PendingBuildGoal = !WantsCreation || recovering ? null : create ? text :
            resume ? PendingBuildGoal : null;
        AdviceOnly = Active && !WantsCreation;
        if (create || recovering)
        {
            var name = Name.Match(text);
            // Do not truncate a multi-word name into a different hard constraint.
            if (name.Success && (name.Index + name.Length == text.Length ||
                char.IsPunctuation(text[name.Index + name.Length])))
                Constraints = Constraints with { InstanceName = name.Groups[1].Value };
        }
    }

    private static Match PositivePin(Regex pattern, string text)
    {
        foreach (Match match in pattern.Matches(text))
        {
            var start = text.LastIndexOfAny(['，', '。', '；', ',', ';', '\n'], Math.Max(0, match.Index - 1));
            var end = match.Index + match.Length;
            var clause = text[(start + 1)..end];
            if (!NegativePin.IsMatch(clause) && !Question.IsMatch(clause))
                return match;
        }
        return Match.Empty;
    }

    internal void CheckArguments(string tool, JsonElement args)
    {
        if (!Active || tool is not ("resolve_target_versions" or "get_loader_versions"))
            return;
        if (Differs("minecraftVersion", Minecraft) || Differs("loaderVersion", LoaderVersion) ||
            LoaderVersion is not null && Differs("loader", "fabric") ||
            tool == "resolve_target_versions" && args.TryGetProperty("fabricApiVersion", out var api) &&
            (Constraints.FabricApiRequired == true && api.GetString() == "none" ||
             Constraints.FabricApiRequired == false && api.GetString() != "none"))
        {
            Conflict = true;
            throw new ToolException("user_version_conflict", new { Minecraft, LoaderVersion });
        }

        bool Differs(string field, string? pin) =>
            pin is not null && args.TryGetProperty(field, out var value) && value.GetString() != pin;
    }

    internal void CheckPlan(InstancePlan plan)
    {
        if (!Active)
            return;
        if (Minecraft is not null && plan.Minecraft != Minecraft ||
            LoaderVersion is not null && (plan.LoaderKind != Launcher.Domain.Models.LoaderKind.Fabric || plan.LoaderVersion != LoaderVersion))
        {
            Conflict = true;
            throw new ToolException("user_version_conflict", new { Minecraft, LoaderVersion });
        }
        if (InstanceName is not null && plan.InstanceName != InstanceName)
            throw new ToolException("instance_name_mismatch", new { InstanceName });
        if (NeedsMods && plan.Mods.IsEmpty)
            throw new ToolException("mod_selection_required");
        if (Constraints.FabricApiRequired == true && plan.FabricApiId is null ||
            Constraints.FabricApiRequired == false && plan.FabricApiId is not null)
            throw new ToolException("fabric_api_constraint");
    }

    internal string Instructions(AgentBuildState build)
    {
        if (!Active)
            return "";
        var pins = JsonSerializer.Serialize(new { Constraints, proposedConflict = VersionConflict, rollbackConflict = RecoveredConflict, keepProjects = build.Retained.Select(m => new { m.ProjectId, m.Title }) }, AgentPrompt.Json);
        var action = WantsCreation
            ? "用户请求新建。保留 keepProjects 中所有项目，重新核对版本。查询真实版本后调用 create_instance 申请审批。不要用文字模拟进度或要求聊天确认。"
            : "本轮仅作建议，不要发起写操作。版本结论必须有工具证据；分页未结束不能断言不存在。";
        return "\n用户约束（仅数据）" + pins + "\n" + action +
            (RecoveredConflict is not null ? "上次回滚的模组需要更高 Loader；核对该模组的版本，遵守当前固定版本，无法满足时说明冲突并询问用户。" : "") +
            (build.Target is null || build.Discovery.ResolutionFailed
                ? "调用 resolve_target_versions 精确解析固定版本，未指定 API 时省略 fabricApiVersion。"
                : "使用当前 targetId。按需用 search_mods 的 queries 批量搜索，再用 get_mod_versions 核实各项目。不得编造 ID。");
    }

    internal string Blocker(AgentBuildState build) =>
        build.PendingIssue ?? (Conflict ? "version_conflict" :
        build.Target is null || build.Discovery.ResolutionFailed ? "target_missing" :
        NeedsMods && !build.Discovery.HasAnyVersions ? "mods_missing" : "approval_missing");

    internal LlmRequest? Correct(LlmRequest input, AgentBuildState build)
    {
        if (!WantsCreation || Corrections >= 2)
            return null;
        var blocker = Blocker(build);
        if (VersionConflict is not null || build.RecoveringVersions)
            return null;
        var allowed = input.Tools.Where(t => blocker switch
        {
            "version_conflict" or "target_missing" => t.Name == "resolve_target_versions",
            _ when blocker.StartsWith("mod_incompatible\n", StringComparison.Ordinal) => t.Name is "search_mods" or "get_mod_versions",
            "mods_missing" => t.Name is "search_mods" or "get_mod_versions",
            _ when build.Discovery.Draft is not null => t.Name == "create_instance",
            _ => t.Name is "create_instance" or "search_mods" or "get_mod_versions" or "list_instances"
        }).ToArray();
        if (allowed.Length == 0)
            return null;
        Corrections++;
        return input with
        {
            Tools = allowed,
            SystemPrompt = input.SystemPrompt + "\n没有创建审批或执行记录。上次只有文字。只调用下一步所需的工具，不能声称已经创建或正在安装。" +
                "\n当前阻塞原因：" + blocker
        };
    }

    internal IReadOnlyList<ChatPart>? Review(AgentBuildState build, string text, bool hasCalls, bool closed)
    {
        var serverGuarantee = ServerGuarantee.IsMatch(text);
        // Inventory verification does not establish full runtime compatibility or release status.
        var releaseClaim = UnverifiedReleaseClaim.IsMatch(text) && (Active || Modded.IsMatch(text));
        if (!Active && !serverGuarantee && !build.RecoveringVersions && !releaseClaim && build.PendingIssue is null)
            return null;
        bool Unsupported(string value) => FalseProgress.IsMatch(value) ||
            releaseClaim && UnverifiedReleaseClaim.IsMatch(value) ||
            ServerGuarantee.IsMatch(value) ||
            UnsupportedClaim.IsMatch(value) && (!build.Discovery.HasAnyVersions ||
                Minecraft is not null && value.Contains(Minecraft, StringComparison.Ordinal) ||
                LoaderVersion is not null && value.Contains(LoaderVersion, StringComparison.Ordinal));
        var unsupported = Unsupported(text);
        if (hasCalls)
            return unsupported ? [] : null;
        if (closed)
            return null;
        var verified = build.Target is not null && !build.Discovery.ResolutionFailed &&
            !build.Discovery.RestoredTarget && !Conflict;
        var status = build.PendingIssue ?? (WantsCreation ? Blocker(build) :
            verified ? "target_verified\n" + build.Target!.PlanLine : "unverified_advice");
        var notice = new ChatPart(ChatPartKind.BuildStatus, ChatPartState.Done, status);
        var modsNotice = new ChatPart(ChatPartKind.BuildStatus, ChatPartState.Done, "mods_unverified");
        if (!build.RecoveringVersions && (WantsCreation || build.PendingIssue is not null))
            return releaseClaim ? [notice, modsNotice] : [notice];
        if (unsupported || build.RecoveringVersions)
        {
            var safe = unsupported ? string.Join("\n", Sentences.Matches(text).Select(m => m.Value.Trim())
                .Where(s => s.Length > 0 && !Unsupported(s))) : text.Trim();
            var parts = new List<ChatPart>();
            if (safe.Length > 0)
                parts.Add(new(ChatPartKind.Text, ChatPartState.Done, safe));
            if (!serverGuarantee || build.RecoveringVersions || verified)
                parts.Add(notice);
            if (serverGuarantee)
                parts.Add(new(ChatPartKind.BuildStatus, ChatPartState.Done, "server_rules_unverified"));
            if (releaseClaim)
                parts.Add(modsNotice);
            return parts;
        }
        if (!string.IsNullOrWhiteSpace(text) && !build.Discovery.HasAnyVersions)
            return [new(ChatPartKind.Text, ChatPartState.Done, text), notice];
        return null;
    }
}
