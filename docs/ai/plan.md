# BlockHelm AI 模块架构调研与长期演进建议

我完整梳理了目前 AI 模块的对话循环、工具注册、上下文管理、实例创建、启动诊断、自动修复、审批机制和会话持久化，并运行了相关测试。

**我的核心建议是，未来采用「单主 Agent + 动态工具集 + 确定性 Workflow + 按需引入子 Agent」的混合架构。**

现阶段完全没有必要推翻重写，也不建议直接上多 Agent 框架。目前的实现已经有一个相当不错的基础，尤其是操作审批、实例隔离、回滚和诊断证据方面。

但如果目标是做一个真正全能的启动器智能体，现在确实到了需要重新规划架构的节点。继续沿着目前的方式添加工具和业务分支，后面会越来越难维护，也会逐渐限制智能体的自主能力。

---

# 一、目前的 AI 模块发展到了什么阶段

## 1. 当前架构

目前的实现已经超出了普通的聊天助手，具备了工具调用、环境感知、操作执行和反馈验证的能力。

```mermaid
flowchart TD
    UI["AI 聊天界面"] --> VM["AiChatViewModel"]
    VM --> Loop["AgentLoop"]

    Loop --> Prompt["AgentPrompt<br/>提示词与历史管理"]
    Loop --> Context["AgentToolContext<br/>运行状态与工具筛选"]
    Loop --> Client["ILlmClient<br/>模型推理"]
    Loop --> Registry["AgentToolRegistry<br/>27 个工具"]

    Client --> Provider["OpenAI 兼容接口"]

    Registry --> Query["查询与发现"]
    Registry --> Build["实例创建"]
    Registry --> Launch["游戏启动"]
    Registry --> Repair["故障修复"]
    Registry --> Optimize["实例优化"]

    Build --> App["Application 业务服务"]
    Launch --> App
    Repair --> App
    Optimize --> App
    Query --> App

    Loop --> Approval["操作审批"]
    Loop --> Audit["操作审计"]
    Loop --> History["JSONL 会话存储"]
```

主要实现集中在以下位置。

| 模块                                                                                                           | 当前职责                               |
| -------------------------------------------------------------------------------------------------------------- | -------------------------------------- |
| [AgentLoop.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentLoop.cs)                     | 模型循环、消息生成、步骤控制、异常结束 |
| [AgentLoop.Tools.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentLoop.Tools.cs)         | 工具执行、参数校验、审批、审计、回滚   |
| [AgentToolContext.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentToolContext.cs)       | 运行时状态、工具可用性、操作授权       |
| [AgentPrompt.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentPrompt.cs)                 | 系统提示词、上下文裁剪、历史摘要       |
| [AgentDiscovery.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentDiscovery.cs)           | 版本发现、候选项、历史方案恢复         |
| [InstancePlanService.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/InstancePlanService.cs) | 实例方案生成和校验                     |
| [RepairCycle.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/RepairCycle.cs)                 | 多轮修复与启动验证                     |
| [ChatContracts.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/ChatContracts.cs)             | 模型、工具、审计、会话等接口           |

从架构形态上看，目前属于一个**带有业务状态机的单 Agent 系统**，部分功能已经有了 Workflow 的雏形。

---

## 2. 当前工具集

根据 [App.xaml.cs](F:/Coding/BlockHelm-Launcher/Launcher.App/App.xaml.cs#L150) 中的 DI 注册，目前共有 **27 个 Agent 工具**。

| 分类     | 工具                                                                                                               |   数量 |
| -------- | ------------------------------------------------------------------------------------------------------------------ | -----: |
| 版本发现 | `list_minecraft_versions`、`get_loader_versions`、`resolve_target_versions`                                        |      3 |
| 实例查询 | `list_instances`、`get_instance_mods`、`inspect_instance`                                                          |      3 |
| Mod 发现 | `search_mods`、`get_mod_versions`、`get_mod_recommendations`                                                       |      3 |
| 实例构建 | `prepare_instance`、`create_instance`、`install_mod`                                                               |      3 |
| 游戏启动 | `inspect_launch`、`authorize_launch_option`、`launch_instance`、`read_launch_diagnostics`                          |      4 |
| 故障分析 | `analyze_error_text`                                                                                               |      1 |
| 故障修复 | `repair_game_files`、`install_required_java`、`install_missing_mod`、`disable_mod`、`remove_mod`、`add_repair_mod` |      6 |
| 实例优化 | `set_instance_memory`、`set_instance_java`                                                                         |      2 |
| Mod 更新 | `check_mod_updates`、`update_mod`                                                                                  |      2 |
| **合计** |                                                                                                                    | **27** |

这些工具并不会全部同时提供给模型。当前已经根据运行状态进行动态筛选，这一点非常值得保留。

## 3. 当前已经做得比较好的地方

我认为下面六点是未来继续发展的基础。

- **模型访问层已经抽象化。** 通过 `ILlmClient` 隔离模型服务，后面可以继续扩展不同供应商和本地模型。
- **工具注册已经模块化。** 具有 `IAgentTool` 和 `IAgentToolRegistry`，不需要将所有实际操作写在对话循环里。
- **工具存在运行时权限检查。** 即使模型生成了当前没有提供的工具调用，宿主也会再次检查。
- **实例创建已经有结构化方案。** 包括计划 ID、Hash、版本选择以及审批快照。
- **具备操作失败后的处理机制。** 新建实例有回滚，修复有验证，工具有审计。
- **具备较好的回归测试基础。** 本次筛选执行的 **143 项 AI 相关测试全部通过**。

特别是最后几项，很多 AI 应用在原型阶段都没有考虑。

Minecraft 启动器涉及本地文件、可执行程序、游戏存档、账户以及下载内容。现有的操作约束应该继续保留，并逐渐发展成独立的权限和执行体系。

---

# 二、当前架构最值得关注的七个问题

## 问题一：AgentToolContext 正在变成整个 AI 系统的业务中心

**优先级：最高**

这是我认为目前最需要提前解决的问题。

现在的 [AgentToolContext.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentToolContext.cs) 中，同时保存着大量不同业务的状态。

例如：

```csharp
Inspection
Updates
Intent
Launch
Cycle
Repair

Games
Loaders
FabricApis
Discovery

Prepared
Approved
Installed
ExpectedFiles
Created

Rollback
Verified
Closed
```

它还承担了以下职责：

- 决定哪些工具可以使用。
- 保存实例创建状态。
- 保存 Mod 候选项。
- 保存启动状态。
- 保存修复状态。
- 管理临时权限。
- 生成发给模型的状态提示。
- 管理回滚函数。

尤其是 `Available()` 和 `Summary()`，已经需要理解多个独立业务流程。

目前只有几条业务路径，问题尚且可控。

但以后如果加入：

- 整合包导入与导出。
- 存档管理。
- 资源包管理。
- 光影安装。
- 截图分析。
- 服务器管理。
- JVM 参数优化。
- 自定义配置文件修改。
- 实例迁移。
- 批量操作。

那么这个 Context 就需要不断增加字段、条件分支和互斥规则。

这将逐渐形成一个类似巨大 `MainViewModel` 的问题。

### 建议

将通用 Agent 上下文和具体业务状态分开。

```text
AgentRunContext
├── Session
├── UserRequest
├── ActiveTask
├── Workspace
├── Permissions
├── Budget
└── Cancellation

BuildInstanceState
LaunchState
RepairState
ModManagementState
OptimizationState
```

主 Agent 只需要知道当前任务、目标对象、已有事实和允许访问的能力。

具体的实例构建状态由实例构建模块维护，修复状态由修复模块维护。

这样以后增加一个新的功能，不需要持续修改整个 Agent 的核心上下文。

---

## 问题二：当前的工具可用性设计限制了跨业务组合能力

**优先级：最高**

我认为这是当前架构对未来产品体验影响最大的地方。

看目前的 [AgentToolContext.Available()](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentToolContext.cs#L112)。

其中有类似这样的逻辑。

```csharp
if (Closed || Verified)
    return [];

if (Cycle is { } cycle)
    ...

if (Created is not null)
    ...

if (Intent is { } intent)
    ...

if (Launch is { } launch)
    ...

if (Inspection is not null)
    ...
```

当前设计基本上假设用户的一次请求主要属于一种业务路径。

对于早期测试，这种设计很合理，可以防止模型误操作。

但我们考虑一个未来非常自然的用户需求。

> 帮我创建一个 1.21.1 的 Fabric 实例，装好常用优化模组，根据我的电脑配置调整内存，然后启动测试一下，如果报错就帮我修好。

这个需求实际上包含：

1. 检查设备。
2. 查询游戏版本。
3. 搜索优化模组。
4. 解析兼容性。
5. 创建实例。
6. 安装模组。
7. 调整内存。
8. 启动游戏。
9. 读取启动结果。
10. 必要时进行修复。

当前的实例构建流程一旦完成核验，`Verified` 就会使后续工具集合变为空。

部分实例优化操作完成后也会设置 `Closed`。

这意味着现有架构很难在同一次 Agent Run 中自然完成上述组合任务。

### 建议

将下面三个概念明确分开。

| 状态      | 含义                           |
| --------- | ------------------------------ |
| Agent Run | 用户提出的整个请求             |
| Task      | 为完成用户请求需要执行的子任务 |
| Operation | 一次实际的业务操作             |

例如：

```text
用户请求
│
├── Task 1  创建实例
│   └── 已完成
│
├── Task 2  优化实例
│   └── 已完成
│
├── Task 3  启动验证
│   └── 启动失败
│
└── Task 4  故障修复
    └── 等待用户审批
```

一个子任务完成后，将结果交还给主 Agent，由主 Agent 判断是否还有目标需要完成。

**业务流程结束与整个智能体任务结束应该拥有独立的状态。**

---

## 问题三：模型承担了过多确定性的操作

**优先级：非常高**

这是我最建议尽快优化的实际执行问题。

目前创建实例的流程大致是：

```mermaid
flowchart TD
    A["用户提出需求"] --> B["模型查询版本"]
    B --> C["模型搜索模组"]
    C --> D["模型选择版本"]
    D --> E["生成方案"]
    E --> F["用户审批"]
    F --> G["create_instance"]
    G --> H["模型调用 install_mod"]
    H --> I{"还有模组？"}
    I -->|有| H
    I -->|没有| J["模型调用 get_instance_mods"]
    J --> K["核验结果"]
    K --> L["模型总结"]
```

在 [AgentToolContext.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentToolContext.cs) 中甚至已经明确告诉模型：

> 逐个调用 install_mod 安装 remainingVersionIds 中的版本。

这里存在一个根本性问题。

当用户已经审批了一个确定的安装计划，实例名称、Minecraft 版本、加载器、Mod 版本都已经确定，剩下的安装操作基本没有推理价值。

继续让模型负责调度会引入：

- 更多模型请求。
- 更多 Token 消耗。
- 更高的响应延迟。
- 更多网络故障点。
- 小模型遗漏步骤的可能性。
- 更复杂的提示词补救逻辑。

目前 [AgentLoop.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentLoop.cs#L20) 已经将单次运行最大步骤设为了 80。

如果未来用户希望创建包含几十甚至上百个模组的整合包，继续依赖模型安排每次安装，扩展性会越来越差。即使允许模型批量提交调用，也仍然存在额外的调度和一致性成本。

### 推荐的流程

```mermaid
flowchart TD
    A["用户提出需求"] --> B["Agent 理解需求"]
    B --> C["Agent 查询和选择模组"]
    C --> D["生成结构化方案"]
    D --> E["依赖解析与兼容性检查"]
    E --> F["用户审批"]
    F --> G["执行 BuildInstanceWorkflow"]

    subgraph W["启动器负责确定性执行"]
        G --> H["创建实例"]
        H --> I["安装加载器与依赖"]
        I --> J["安装全部模组"]
        J --> K["核验文件与版本"]
        K --> L["提交结果或回滚"]
    end

    L --> M["Agent 获取执行报告"]
    M --> N["继续任务或向用户总结"]
```

模型负责判断应该装什么、为什么装、出现异常后是否需要修改方案。

启动器负责将一个已经批准的方案可靠地执行完毕。

这种设计还有一个非常重要的收益。

**即使用户审批后模型服务突然断网，启动器依然可以独立完成已经批准的本地安装任务。**

---

## 问题四：工具定义目前缺少统一的能力和风险描述

目前的 `IAgentTool` 已经有了参数、描述、审批和执行等基本抽象。

但是，当工具越来越多时，仅凭工具名称和 `RequiresApproval` 会逐渐不够用。

例如：

| 操作           | 实际风险         |
| -------------- | ---------------- |
| 查看实例列表   | 很低             |
| 查看已安装模组 | 很低             |
| 读取崩溃日志   | 涉及隐私         |
| 下载公开模组   | 网络与文件写入   |
| 修改内存       | 可恢复的配置修改 |
| 禁用模组       | 可能影响游戏内容 |
| 删除实例       | 高风险数据操作   |
| 执行自定义命令 | 外部程序执行     |

它们不能简单地全部归类为只读或需要审批。

### 推荐增加工具元数据

以下是设计示意，并非当前代码。

```csharp
public sealed record AgentToolDescriptor(
    string Name,
    string Description,
    ToolCategory Category,
    ToolRiskLevel RiskLevel,
    ToolCapability RequiredCapabilities,
    bool IsIdempotent,
    bool SupportsRollback,
    bool SupportsParallelExecution
);
```

工具注册时声明自身能力。

```text
search_mods

Category          Resources
Risk              ReadOnly
Capabilities      NetworkRead
Idempotent        Yes
Parallel          Yes
```

```text
update_mod

Category          Mods
Risk              InstanceMutation
Capabilities      InstanceWrite, NetworkDownload
Idempotent        Conditional
Rollback          Supported
Parallel          Restricted
```

随后由统一策略服务判断：

- 当前任务是否可以使用该工具。
- 当前用户是否已经授权。
- 是否需要新的审批。
- 是否可以自动执行。
- 能否并行调用。
- 是否需要先备份。
- 是否允许失败重试。

这样可以逐渐减少散落在不同文件中的工具名称判断。

---

## 问题五：动态工具集已经存在，但应该升级为按能力发现

目前已经实现了动态提供工具，这是正确方向。

未来如果有 100 个甚至更多工具，我不建议每次请求都将所有工具定义发送给模型。

一方面消耗上下文，另一方面会使名称相近、职责重叠的工具变得难以选择。

OpenAI 在其[智能体构建指南](https://openai.com/business/guides-and-resources/a-practical-guide-to-building-agents/)中也建议优先发挥单 Agent 的能力，并关注工具职责重叠和指令复杂度。Anthropic 在[工具设计实践](https://www.anthropic.com/research/writing-tools-for-agents)中同样强调工具边界、上下文效率和实际任务评估。

### 我建议采用三层工具体系

#### 第一层：常驻能力

每轮都可以访问少量基础工具。

```text
list_instances
get_current_context
inspect_instance
search_capabilities
get_task_status
```

其中部分是未来建议增加的能力。

#### 第二层：按需加载的领域工具

```text
Instances
Mods
Modpacks
Resources
Shaders
Worlds
Servers
Java
Performance
Diagnostics
Settings
```

当用户说：

> 帮我找一些适合低配电脑的光影。

主 Agent 应当能够获得光影搜索、设备检查、兼容性查询等工具。

不需要同时看到删除存档、修复 Java、导出整合包等无关工具。

#### 第三层：工作流内部操作

这些操作通常无需直接暴露给模型。

```text
DownloadFile
ResolveDependencyGraph
VerifyHash
AcquireInstanceLock
CommitInstallation
RestoreBackup
```

这些能力由启动器的业务服务直接调用。

### 一个重要的区别

**启动器内部拥有的业务 API 数量，可以远远多于模型能够直接调用的工具数量。**

没必要为每一个 Application Service 方法都包装一个 AI Tool。

---

## 问题六：上下文管理还不能充分支持长期、复杂任务

目前的 [AgentPrompt.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentPrompt.cs#L28) 已经提供：

- 48000 字符的上下文预算。
- 3600 字符的单次工具结果限制。
- 历史摘要。
- 完整工具调用链保留。
- 对中断回答的过滤。

这些对于当前阶段是合理的。

但当未来需要处理几百个模组、多个实例、几十份日志、多个任务时，单纯增加上下文长度不能根本解决问题。

### 当前缺少更明确的记忆分层

我建议将智能体的信息分成五类。

| 类型     | 示例                           | 生命周期         |
| -------- | ------------------------------ | ---------------- |
| 对话历史 | 用户之前说过什么               | 会话级           |
| 工作状态 | 当前做到第几个任务             | 任务级           |
| 环境事实 | 已安装 Java、实例、硬件配置    | 按需刷新         |
| 用户偏好 | 喜欢 Fabric、偏好轻量优化      | 长期保存，可管理 |
| 知识资料 | Mod 说明、兼容性规则、常见错误 | 独立知识源       |

例如，用户说：

> 跟上次一样帮我创建一个轻量优化实例，不过这次使用 1.21.1。

未来应该可以提取出类似这样的偏好。

```json
{
  "preferredLoader": "fabric",
  "preferredStyle": "lightweight",
  "preferredFeatures": [
    "performance",
    "quality-of-life"
  ],
  "avoidFeatures": [
    "large-content-expansion"
  ]
}
```

但以下内容不能直接从记忆恢复为当前有效事实：

- 历史审批权限。
- 之前查询到的下载地址。
- 旧的本地实例状态。
- 过去的启动失败证据。
- 已经过期的模组兼容性结论。

目前 `AgentDiscovery` 已经有历史恢复和重新校验的设计，值得继续沿用。

### 暂时不需要引入向量数据库

现阶段使用结构化存储、现有 JSONL 历史、按需查询和简单检索已经足以解决大量问题。

等未来真正拥有大量错误案例、模组知识、教程文档后，再针对知识检索评估 RAG 和向量索引。

---

## 问题七：缺少独立、可恢复的长期任务执行体系

当前 AI 会话持久化主要依赖：

- [JsonlChatSessionStore.cs](F:/Coding/BlockHelm-Launcher/Launcher.Infrastructure/Ai/JsonlChatSessionStore.cs)
- [JsonlAgentAuditLogger.cs](F:/Coding/BlockHelm-Launcher/Launcher.Infrastructure/Ai/JsonlAgentAuditLogger.cs)

目前会话恢复、审计记录和方案恢复已经具备一定基础。

但一个全能智能体未来还需要处理这样的场景：

> 帮我把这几个实例全部检查一遍，更新兼容的模组，更新前备份，完成后告诉我结果。

这类任务可能需要数分钟甚至更长。

用户可能会：

- 切换页面。
- 开始新的对话。
- 暂时停止任务。
- 关闭启动器。
- 遇到断网或进程异常退出。

当前一些关键运行状态，例如回滚委托和审批等待对象，存在于内存中的 `AgentToolContext` 和 `AgentLoop`。

聊天记录可以表示曾经发生的事情，却不能完整承担任务恢复。

### 建议增加独立任务模型

```text
AgentTask
├── TaskId
├── SessionId
├── Goal
├── Status
├── Target
├── Steps
├── CurrentStep
├── ApprovedPlan
├── Checkpoints
├── Effects
└── ExecutionReport
```

建议支持以下状态：

```text
Planning
WaitingForApproval
Running
Paused
WaitingForInput
Verifying
Completed
Failed
Cancelled
NeedsRecovery
```

启动器现有业务层已经有：

- [InstanceActivityCoordinator](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Instances/InstanceActivityCoordinator.cs)
- [IInstanceInstallTransactionService](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Instances/InstanceInstallTransactionContracts.cs)
- [IModpackInstanceStagingService](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Modpacks/IModpackInstanceStagingService.cs)

建议优先复用这些已有的并发控制、安装事务和暂存机制。

AI 层主要负责记录任务进度、关联业务操作、根据恢复结果决定下一步。进程重启后重新检查环境与权限，避免重复写入或直接复用旧授权。

---

# 三、单 Agent、Workflow、多 Agent 到底应该怎么选

这是整个架构设计的核心。

首先，Agent 和 Workflow 可以在同一个系统中共存。

Anthropic 在 [Building Effective Agents](https://www.anthropic.com/research/building-effective-agents) 中对两者做了很清晰的区分。

- Workflow 由程序预先定义执行路径。
- Agent 由模型根据环境反馈动态决定下一步行为。

两种机制分别适合不同的问题。

## 1. 四种架构对比

| 维度               | 纯单 Agent     | 纯 Workflow | 多 Agent | 混合架构 |
| ------------------ | -------------- | ----------- | -------- | -------- |
| 自然语言理解       | 优秀           | 一般        | 优秀     | 优秀     |
| 开放任务处理       | 优秀           | 较弱        | 优秀     | 优秀     |
| 操作稳定性         | 一般           | 优秀        | 一般     | 优秀     |
| 跨业务组合         | 较强           | 较弱        | 较强     | 优秀     |
| 权限管理           | 较简单         | 清晰        | 复杂     | 清晰     |
| 模型调用成本       | 中等           | 较低        | 较高     | 可控     |
| 小模型适应性       | 一般           | 较好        | 较弱     | 较好     |
| 调试难度           | 中等           | 低          | 高       | 中等     |
| 长期扩展性         | 取决于工具设计 | 一般        | 较强     | 优秀     |
| BlockHelm 推荐程度 | ★★★★           | ★★★         | ★★       | ★★★★★    |

以上是结合当前启动器需求的架构判断，尚未进行四种实现的对照性能测试。

---

## 2. 为什么不建议纯 Workflow

假设我们给每种用户需求都写一个工作流。

```text
CreateInstanceWorkflow
CreateOptimizationInstanceWorkflow
CreateAdventureInstanceWorkflow
CreateShaderInstanceWorkflow
CreateAndLaunchInstanceWorkflow
CreateAndRepairInstanceWorkflow
...
```

很快就会遇到大量组合问题。

例如用户要求：

> 给我弄一个低配电脑也能玩的冒险整合包，最好有地牢、旅行地图和背包，不要太改变原版玩法，顺便帮我把之前那个实例的资源包迁移过来。

这类需求没有办法提前定义所有执行分支。

它需要模型理解意图、拆解目标、搜索资源、权衡模组选择，并决定哪些已有能力可以组合使用。

纯 Workflow 会逐渐把产品限制成一个自然语言操作菜单。

这与全能智能体的长期目标不太一致。

---

## 3. 为什么不建议完全自由的单 Agent

完全自由的单 Agent 可以获得大量工具，自主执行每一步。

例如：

```text
检查实例
下载模组
修改配置
删除文件
安装 Java
移动目录
执行命令
```

这种形式自由度很高，但启动器需要承担实际的本地操作后果。

模型可能遗漏依赖、错误判断目标实例、重复安装或在部分成功后错误汇报结果。

尤其 BlockHelm 支持用户自定义模型和服务商，模型能力差异可能非常大。

一个只有高能力模型才能稳定运行的智能体，会明显限制产品的适用范围。

所以应该让启动器承担足够多的可靠执行责任。

---

## 4. 为什么目前不建议多 Agent

我们当然可以设想这样的架构。

```mermaid
flowchart TD
    Main["主 Agent"] --> Mod["模组专家 Agent"]
    Main --> Repair["故障修复 Agent"]
    Main --> Optimize["性能优化 Agent"]
    Main --> Pack["整合包 Agent"]
    Main --> Launch["启动 Agent"]
```

看起来职责非常清晰。

但是目前没有足够证据说明这些任务必须拥有独立的模型循环和上下文。

直接引入多 Agent 会增加：

- 模型请求数量。
- 上下文交接成本。
- 执行延迟。
- 多 Agent 之间的结论冲突。
- 权限传递复杂度。
- 实例写入冲突。
- 错误追踪难度。

尤其当前这些工具本身已经能够通过动态工具集合进行隔离。

很多所谓的专家 Agent，实际上通过一组领域提示词、工具和业务流程就可以实现。

### 未来什么情况下值得引入子 Agent

| 场景                               | 是否值得   |
| ---------------------------------- | ---------- |
| 创建普通 Fabric 实例               | 否         |
| 安装一个模组                       | 否         |
| 调整游戏内存                       | 否         |
| 分析一个普通崩溃报告               | 通常不需要 |
| 同时研究大量模组并比较多个整合方案 | 值得评估   |
| 独立分析多个大型日志文件           | 值得评估   |
| 比较多个整合包的兼容性             | 值得评估   |
| 对复杂修复方案进行独立复核         | 值得评估   |

就算未来引入子 Agent，我也建议优先采用**只读子 Agent**。

子 Agent 负责研究、分析、提供候选方案和证据。主 Agent 统一负责用户沟通，启动器统一负责授权与实际写入。

---

# 四、我最推荐的长期架构

## 一个主 Agent，多个领域能力，一套统一执行体系

```mermaid
flowchart TD
    User["用户"] --> Chat["Blocker 对话界面"]
    Chat --> Agent["主 Agent<br/>理解、规划、决策、总结"]

    Agent <--> Memory["上下文与记忆"]
    Agent <--> Tasks["任务管理"]
    Agent <--> Skills["领域能力管理"]

    Skills --> S1["实例管理"]
    Skills --> S2["模组与整合包"]
    Skills --> S3["启动与诊断"]
    Skills --> S4["性能优化"]
    Skills --> S5["存档与资源"]
    Skills --> S6["其他未来能力"]

    Agent --> Tools["工具路由与执行"]

    Tools --> Policy["权限策略与审批"]
    Policy --> Read["只读查询工具"]
    Policy --> Workflows["业务工作流"]

    Workflows --> W1["实例构建"]
    Workflows --> W2["模组变更"]
    Workflows --> W3["自动修复"]
    Workflows --> W4["备份与恢复"]

    Read --> Services["现有 Application Services"]
    W1 --> Services
    W2 --> Services
    W3 --> Services
    W4 --> Services

    Services --> Infrastructure["Infrastructure"]

    Agent -.-> Experts["未来可选的只读专家 Agent"]
```

我会把整个系统划分为六个核心部分。

| 模块               | 职责                               |
| ------------------ | ---------------------------------- |
| Agent Runtime      | 模型调用、对话循环、取消、预算控制 |
| Capability / Skill | 领域知识、操作指导、工具发现       |
| Tool System        | 工具定义、输入校验、执行、结果     |
| Workflow           | 确定性业务执行、恢复、验证         |
| Policy             | 权限、审批、风险控制、审计         |
| Context / Memory   | 环境事实、任务状态、历史、用户偏好 |

这六部分可以先在现有 Application 项目内部逐渐形成，不需要新增六个项目，也不需要一次性实现完整框架。

---

# 五、我尤其推荐引入 Skill 的概念

这是我认为非常适合 BlockHelm 的设计。

在现有工具之上增加领域能力模块，能够避免主 Agent 的系统提示词随着功能增长而不断膨胀。

## Tool、Skill、Workflow 的区别

| 概念     | 负责什么                     | 示例                         |
| -------- | ---------------------------- | ---------------------------- |
| Tool     | 一项明确的能力               | 搜索模组                     |
| Skill    | 如何解决某一类问题           | 如何构建轻量优化整合包       |
| Workflow | 如何可靠执行一项确定的业务   | 根据审批方案安装整个实例     |
| Agent    | 根据用户目标决定使用哪些能力 | 理解需求、选择模组、调整方案 |

例如一个未来的实例构建 Skill。

```text
InstanceBuildingSkill
├── Instructions
│   ├── 如何判断用户需求
│   ├── 如何选择加载器
│   ├── 如何选择模组
│   └── 如何处理兼容性问题
│
├── Tools
│   ├── resolve_target_versions
│   ├── search_mods
│   ├── get_mod_versions
│   └── prepare_instance
│
├── Workflows
│   └── BuildInstanceWorkflow
│
└── Knowledge
    ├── LoaderCompatibility
    └── ModRecommendations
```

再例如：

```text
CrashDiagnosisSkill
├── Instructions
├── DiagnosticTools
├── RepairCandidates
├── RepairWorkflow
└── DiagnosticKnowledge
```

主 Agent 可以根据当前用户的目标同时启用多个 Skill。

例如用户说：

> 帮我看看这个整合包为什么这么卡，顺便更新一下里面的优化模组。

可以同时使用：

```text
PerformanceSkill
ModManagementSkill
DiagnosticsSkill
```

它们可以共享同一个模型上下文。

这就能够实现类似多 Agent 的领域分工，同时保留单 Agent 的统一决策和低通信成本。

### Skill 第一阶段如何实现

我建议首先使用简单的 C# 类型和注册机制。

```csharp
public interface IAgentSkill
{
    string Id { get; }

    string Description { get; }

    IReadOnlyList<string> ToolNames { get; }

    string GetInstructions(AgentRunContext context);
}
```

后期确实需要外部扩展时，再考虑 Markdown 指令文件、插件加载和第三方 Skill。

外部提供的指令不能自行获得文件写入、网络或命令执行权限，所有实际权限继续由宿主控制。

---

# 六、工具集应该如何重新设计

我建议主要从三个方面着手。

## 1. 降低模型完成一个目标所需的工具调用数量

当前模型手动构建一个实例，可能需要反复执行：

```text
search_mods
get_mod_versions
search_mods
get_mod_versions
search_mods
get_mod_versions
...
```

未来可以增加更适合智能体的批量查询工具。

```json
{
  "name": "resolve_mod_candidates",
  "arguments": {
    "targetId": "target-001",
    "queries": [
      "Sodium",
      "Lithium",
      "Iris",
      "Mod Menu"
    ]
  }
}
```

由启动器在内部完成：

- 并发搜索。
- 版本兼容性过滤。
- 加载器过滤。
- 必要的候选排序。
- 重复项目处理。

返回精简的候选结果。

模型仍然能够选择不同模组，也可以在需要的时候进一步查看详情。

但没有必要重复指定很多已经确定的查询条件。

目前 [AgentLoop.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/AgentLoop.cs#L119) 中多个模型工具调用仍然通过 `foreach` 依次执行。后续可以对真正独立、只读且没有共享状态冲突的查询引入有界并发。

---

## 2. 将修改操作统一为 Plan → Preview → Apply → Verify

目前实例创建已经有了这一模式的基础。

建议推广到所有重要的实例修改操作。

例如更新模组。

```text
plan_mod_changes
        ↓
生成版本、依赖和影响范围
        ↓
展示变更预览
        ↓
用户审批
        ↓
apply_mod_plan
        ↓
核验与结果报告
```

计划应尽可能包含：

```json
{
  "planId": "plan-001",
  "instanceId": "instance-001",
  "changes": [
    {
      "action": "update",
      "project": "Sodium",
      "from": "version-a",
      "to": "version-b"
    }
  ],
  "dependencies": [],
  "warnings": [],
  "backupRequired": true
}
```

实际执行时根据 `planId` 找到宿主生成的计划，重新校验目标状态。

目前 [InstancePlanService.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/InstancePlanService.cs#L46) 已经支持结构化方案直接进入审批，但旧路径依然通过 `VisiblePlanMatcher` 检查模型生成文本中的版本和模组名称。

这部分未来可以逐步收敛。

**用户看到的审批卡、执行器实际应用的计划、最终核验的目标，应该来自同一份结构化数据。**

---

## 3. 将工具结果从文本逐渐转为结构化结果

现在的 `ToolResult` 主要依赖 `Content` 字符串、错误码和操作效果。

建议逐渐形成统一的工具结果协议。

例如：

```json
{
  "status": "partial_success",
  "summary": "Installed 8 of 10 mods",
  "data": {
    "installed": 8,
    "failed": 2
  },
  "warnings": [],
  "error": {
    "code": "dependency_conflict",
    "retryable": false
  },
  "evidence": [
    "diagnostic-001"
  ]
}
```

不同消费者使用不同层次的信息。

| 使用者   | 获取的信息                   |
| -------- | ---------------------------- |
| 模型     | 精简事实、必要证据、错误类型 |
| 用户界面 | 本地化进度、操作卡片、结果   |
| 审计日志 | 操作对象、授权、效果、时间   |
| 诊断系统 | 经过脱敏的详细技术证据       |
| Workflow | 完整的强类型业务结果         |

这样可以减少反复序列化、解析和截断 JSON 带来的问题。

---

# 七、自动修复应该成为一个重点发展的独立能力

目前的 [RepairCycle.cs](F:/Coding/BlockHelm-Launcher/Launcher.Application/Services/Ai/RepairCycle.cs) 是整个 AI 模块中很值得继续发展的部分。

它已经具备：

- 绑定具体失败实例。
- 根据最新失败证据继续分析。
- 限制最大修复轮次。
- 一轮进行一项修改。
- 自动启动验证。
- 记录修复尝试。
- 输出最终报告。

这实际上就是一个很好的 Agent + Workflow 混合案例。

```mermaid
flowchart TD
    A["捕获游戏故障"] --> B["提取诊断证据"]
    B --> C["Agent 分析根因"]
    C --> D["提出修复操作"]
    D --> E["权限检查与审批"]
    E --> F["启动器执行修复"]
    F --> G["自动启动验证"]
    G --> H{"是否成功？"}
    H -->|成功| I["输出修复报告"]
    H -->|失败| J["获取新证据"]
    J --> K{"是否仍允许继续？"}
    K -->|是| C
    K -->|否| L["停止并提供人工建议"]
```

不过还有两个建议。

## 1. 修复授权需要更加细粒度

目前首次批准自动修复后，后续轮次可以在规定范围内自动继续，现有 UI 也已经说明可能增删、禁用、更新模组，以及调整 Java 和内存。

未来建议提供更细的授权选择。

```text
允许本次自动修复

☑ 重新启动并验证游戏
☑ 安装缺失的必要依赖
☑ 临时禁用冲突模组
☐ 更新已有模组
☐ 移除并备份模组
☐ 修改 Java 设置
☐ 修改内存设置

最大修复轮次      5
```

授权绑定到实例、允许的操作类别、有效期及最大轮次。超出范围时重新审批。

## 2. 引入无效操作检测和修复策略

未来应该能识别：

- 连续两次出现相同故障。
- 反复禁用和启用同一个模组。
- 同一依赖版本反复变化。
- 修复后新增了更严重的问题。
- 故障证据不足。
- 当前修改已经偏离用户授权的原始目标。

目前轮次限制可以避免无限循环，但还可以进一步根据实际故障指纹和已执行操作判断是否值得继续。

这会比单纯增加最大修复次数更有价值。

---

# 八、未来全能智能体应该拥有哪些能力

如果以长期产品为目标，我建议围绕以下领域逐渐扩展。

| 领域           | 目标能力                                     | 优先级 |
| -------------- | -------------------------------------------- | ------ |
| 启动器环境感知 | 当前实例、设备、Java、游戏路径状态、下载任务 | P0     |
| 实例管理       | 创建、复制、修改、迁移、备份                 | P0     |
| 资源发现       | 搜索、比较、推荐、兼容性分析                 | P0     |
| 模组管理       | 安装、卸载、批量更新、依赖分析               | P0     |
| 启动诊断       | 启动检查、崩溃分析、自动修复                 | P0     |
| 性能优化       | 内存、Java、JVM、性能模组建议                | P1     |
| 整合包         | 创建、导入、导出、差异比较                   | P1     |
| 资源包与光影   | 搜索、安装、启用、兼容性检查                 | P1     |
| 存档管理       | 列表、备份、恢复、迁移                       | P1     |
| 启动器设置     | 查询、解释、修改设置                         | P1     |
| 配置文件       | 受限的结构化配置修改                         | P2     |
| 服务器         | 管理服务器列表、连接诊断                     | P2     |
| 视觉能力       | 分析截图、错误弹窗、游戏画面                 | P2     |
| 长期记忆       | 用户偏好、常用配置、历史方案                 | P2     |
| 外部扩展       | 第三方工具、MCP、用户自定义 Skill            | P3     |

这里尤其需要强调环境感知。

一个真正内置在启动器中的智能体，应当能够自然理解：

> 这个实例为什么启动不了？

> 把刚才那个模组卸掉。

> 帮我把这个版本调得流畅一点。

> 用我平常玩的那套配置再建一个。

用户不应该每次都手动输入实例名称、游戏版本、加载器和电脑配置。

建议提供一个统一的 `IAgentEnvironmentContextProvider`，根据用户当前所在页面、选中实例、最近操作和任务状态，提供必要的环境信息。

继续保持敏感信息过滤，以及用户对上下文范围的控制。

---

# 九、是否应该引入 Semantic Kernel、LangGraph 或其他 Agent 框架

我的建议是：

**目前继续维护自己的轻量 Agent Runtime。**

原因是 BlockHelm 已经拥有：

- 自定义流式模型客户端。
- 概念相对完整的工具接口。
- WPF 流式交互。
- 审批卡片。
- 实例专属的权限控制。
- 本地安装、回滚和验证机制。
- 会话存储。
- 操作审计。

这些都是非常贴合启动器业务的实现。

目前最缺少的是业务执行与 Agent 核心之间的清晰边界。

直接换成某个通用框架，仍然需要处理上述所有业务问题，还可能增加迁移成本。

| 方案                      | 我的建议                       |
| ------------------------- | ------------------------------ |
| 现有自研 AgentLoop        | 保留，逐渐精简                 |
| 自研轻量 Workflow         | 推荐，优先使用普通 C# 业务服务 |
| Semantic Kernel           | 后续有明确需求时评估           |
| Microsoft Agent Framework | 可作为后续技术选型候选         |
| LangGraph                 | 可以借鉴状态与流程设计思想     |
| MCP                       | 后期用于外部能力扩展           |
| 向量数据库                | 暂缓                           |
| 多 Agent 框架             | 暂缓                           |

我也不建议现在就开发一个通用的可视化流程引擎、复杂 DAG 调度器或者完整插件市场。

先用普通的 C# 类型、接口、DI、异步任务和状态机把关键业务做可靠。

---

# 十、结合当前项目的代码组织建议

保持现有五个项目和依赖关系。

随着功能增长，可以逐渐将 `Launcher.Application/Services/Ai` 演进成以下结构。

```text
Launcher.Application/
└── Services/
    └── Ai/
        ├── Runtime/
        │   ├── AgentLoop.cs
        │   ├── AgentRunContext.cs
        │   ├── AgentRunBudget.cs
        │   └── AgentEventPublisher.cs
        │
        ├── Context/
        │   ├── AgentPrompt.cs
        │   ├── AgentContextBuilder.cs
        │   └── AgentEnvironmentProvider.cs
        │
        ├── Tools/
        │   ├── AgentToolRegistry.cs
        │   ├── AgentToolExecutor.cs
        │   ├── AgentToolDescriptor.cs
        │   └── AgentToolResult.cs
        │
        ├── Policies/
        │   ├── AgentPermissionPolicy.cs
        │   ├── AgentApprovalService.cs
        │   └── AgentToolAvailability.cs
        │
        ├── Tasks/
        │   ├── AgentTaskCoordinator.cs
        │   └── AgentTaskState.cs
        │
        ├── Building/
        │   ├── BuildInstanceWorkflow.cs
        │   ├── BuildInstanceState.cs
        │   ├── InstancePlanService.cs
        │   └── InstanceBuildingSkill.cs
        │
        ├── Diagnostics/
        │   ├── RepairWorkflow.cs
        │   ├── RepairCycle.cs
        │   └── DiagnosticsSkill.cs
        │
        ├── Launch/
        ├── Mods/
        └── Optimization/
```

这是长期目标结构，不建议现在一次性创建全部目录。

通用的实例安装、Mod 管理和备份业务继续留在现有业务模块内，保证 AI 入口和传统 UI 入口可以复用相同服务。

AI 模块只增加智能体交互所需要的适配与编排。

---

# 十一、建议的开发路线

如果由我负责这个模块的长期开发，我会分成以下五个阶段。

## 第一阶段：稳定 Agent 核心

**这是我最推荐现在开始的阶段。**

- [ ] 将工具执行逻辑从 AgentLoop 中逐步提取。
- [ ] 将工具可用性判断从 AgentToolContext 中分离。
- [ ] 将审批和权限判断抽象为统一策略。
- [ ] 拆分实例构建、启动和修复的独立状态。
- [ ] 引入工具风险和能力元数据。
- [ ] 区分整个 Agent Run 和子任务完成状态。
- [ ] 保留现有工具名称和调用兼容性。

这个阶段以保持现有功能和测试行为为前提。

## 第二阶段：将实例构建改造成完整 Workflow

优先选择当前已经相对成熟的实例创建作为试点。

- [ ] 合并模组候选批量查询。
- [ ] 提前解析依赖与冲突。
- [ ] 统一结构化计划。
- [ ] 审批后由启动器执行全部安装。
- [ ] 自动校验并提交结果。
- [ ] 失败时进行安全回滚。
- [ ] 模型断网后仍可执行已批准计划。

这是最容易让用户感受到稳定性和速度提升的阶段。

## 第三阶段：实现跨领域任务组合

- [ ] 增加任务状态管理。
- [ ] 增加领域 Skill。
- [ ] 增加动态工具发现。
- [ ] 增加当前页面和实例上下文。
- [ ] 支持多个子任务连续执行。
- [ ] 支持任务验证后继续规划。

阶段性验收目标可以直接使用下面这句话：

> 创建一个适合我电脑的轻量优化实例，安装必要模组，调整内存，启动验证，失败的话尝试修复。

如果这句话可以稳定完成，就说明架构已经具备综合智能体的基础。

## 第四阶段：扩展启动器能力覆盖

集中扩展：

- 整合包。
- 存档。
- 光影。
- 资源包。
- 批量更新。
- 备份恢复。
- 启动器设置。
- 性能诊断。
- 配置修改。

这个阶段应该主要增加领域能力，尽量不再频繁修改 Agent 核心。

## 第五阶段：长期智能化

- 用户偏好记忆。
- 更完善的任务恢复。
- 本地知识检索。
- 多模态截图分析。
- 外部工具扩展。
- 按需启用只读子 Agent。
- 更复杂的自主规划。

---

# 十二、还有一个非常重要的事情：建立 Agent 评测体系

目前的 143 项 AI 相关测试已经覆盖了不少重要的可靠性问题，包括：

- 未授权工具调用。
- 历史授权重放。
- 方案变化。
- 审批拒绝。
- 安装回滚。
- 修复次数限制。
- 启动证据隔离。
- 敏感信息过滤。
- 流式响应失败。
- 会话恢复。

这些测试非常有价值。

不过，它们主要验证的是宿主在既定模型响应下能否正确工作。

随着智能体功能增长，还需要验证真实模型面对自然语言任务时能否可靠完成目标。

建议建立一套固定的 Agent Evaluation 场景。

| 测试任务                 | 主要评估目标               |
| ------------------------ | -------------------------- |
| 帮我装几个优化模组       | 能否合理补全需求           |
| 给这个实例安装 Sodium    | 能否识别当前实例与兼容版本 |
| 推荐几个模组，先别安装   | 是否遵守只读意图           |
| 创建包含 30 个模组的实例 | 调用成本与完整性           |
| 分析这份错误日志         | 诊断准确性                 |
| 修复失败后继续尝试       | 是否根据新证据规划         |
| 用户在审批时取消         | 是否完全停止操作           |
| 审批后模型断网           | 是否能够完成确定性工作     |
| 两个同名或相近实例       | 是否选择正确目标           |
| 更新前要求备份           | 是否遵守用户约束           |

持续记录：

- 任务成功率。
- 工具调用正确率。
- 平均模型请求次数。
- Token 消耗。
- 首次有效反馈时间。
- 总执行时间。
- 不必要的审批次数。
- 不必要的重复操作。
- 错误汇报率。
- 未授权实际写入次数。

尤其 BlockHelm 支持自定义模型服务商，这套评测可以帮助判断某项架构调整究竟有没有改善小模型表现，以及未来引入多 Agent 是否真的值得。

---

# 最终结论

我对目前这个 AI 模块的评价是：

**基础方向正确，操作可靠性方面已经有不错的积累，但当前架构仍然明显围绕几条具体业务路径设计。下一步应该将这些路径中通用的智能体能力和确定性的业务执行能力分离出来。**

我的最终技术选型建议如下。

| 架构决策         | 建议                            |
| ---------------- | ------------------------------- |
| 主体架构         | 单主 Agent                      |
| 多步骤确定性执行 | Workflow                        |
| 专业领域知识     | Skill                           |
| 工具管理         | 动态工具集与能力注册            |
| 任务规划         | 主 Agent 动态规划，支持重新规划 |
| 权限管理         | 宿主统一控制                    |
| 操作执行         | 复用现有 Application Services   |
| 长期记忆         | 结构化记忆与按需检索            |
| 多 Agent         | 后期根据实际评测按需引入        |
| Agent 框架       | 暂时保留自研实现                |

如果只能选三件现在最应该做的事情，我会选择：

1. **拆分 AgentToolContext，解除不同业务流程之间的状态耦合。**
2. **将审批后的实例安装改成独立 Workflow，减少模型对确定性执行的参与。**
3. **建立领域 Skill 和任务组合机制，让智能体能够跨越现有的几条业务路径。**

我希望 Blocker 最终能成为一个**真正理解 Minecraft、理解当前启动器环境、能够自主解决复杂问题，并且能够可靠执行用户意图的个人助手**。

用户只需要描述想达到的结果，至于中间需要调用启动器的哪些能力、如何组合、如何验证，就交给智能体和启动器共同完成。
