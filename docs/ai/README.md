# Blocker 架构决策与开发进度

调研基线为 `12a21599`。跨设备接手时先核对当前分支、提交和工作树，再按下方进度继续。每次合并一批改动时同步更新本页，写明已验证的范围、未解决的问题和下一步。测试结果以对应提交为准。

## 架构决策

保留单主 Agent，按任务提供领域工具和指令。模型负责理解目标、比较候选、解释证据和重新规划。Application 负责权限、审批、业务工作流、验证与恢复。App 负责交互和本地化，Infrastructure 负责模型协议、文件及审计落盘。沿用现有五项目依赖方向。

例如用户要求创建轻量实例、优化内存并启动验证，主 Agent 可依次规划构建、优化、启动三个子任务。每个子任务拥有独立状态和授权，返回实际效果和证据。启动失败后再根据最新证据决定是否提出修复。一次审批不能授权后续无关任务。

固定工作流适合执行已批准的计划，难以预设用户所有组合需求。完全交给模型逐步调度又会把安装可靠性绑定到模型网络和能力。当前领域间可共享上下文，暂不引入多 Agent 框架。未来仅在大型日志独立分析、方案比较等场景经评测有收益后考虑只读子 Agent，写入和审批仍由宿主统一控制。

## 调研基线

| 现状与代码入口 | 局限与方向 |
| --- | --- |
| [组合根](../../Launcher.App/App.xaml.cs) 注册 27 个工具，覆盖版本、实例、模组、启动、诊断、修复和优化 | 按领域、能力和风险描述工具，保留动态筛选和执行前复检 |
| [AgentLoop](../../Launcher.Application/Services/Ai/AgentLoop.cs) 同时协调流式对话、工具、审批和失败处理，单轮上限 80 步 | 将通用工具执行从模型循环拆出，后续增加任务预算 |
| [AgentToolContext](../../Launcher.Application/Services/Ai/AgentToolContext.cs) 集中保存业务状态并决定可用工具，核验后停止提供工具 | 拆分领域状态和策略，区分子任务结束与整次请求结束 |
| [实例方案](../../Launcher.Application/Services/Ai/InstancePlanService.cs) 已有结构化快照、版本和范围校验，旧路径仍匹配文字，批准后模型逐项调度安装 | 逐步统一为生成方案、预览审批、执行、核验，复用安装事务和实例锁 |
| [自动修复](../../Launcher.Application/Services/Ai/RepairCycle.cs) 已按最新证据逐轮修改和启动验证 | 保留轮次限制与已执行效果，后续细分授权、识别重复无效修改 |
| [提示词](../../Launcher.Application/Services/Ai/AgentPrompt.cs) 使用 48000 字符上下文和 3600 字符工具结果预算 | 分开管理历史、任务、实时事实、可管理偏好与知识，按需检索 |
| [会话](../../Launcher.Infrastructure/Ai/JsonlChatSessionStore.cs) 和审计使用 JSONL，审批和回滚委托存在内存中 | 单独记录任务检查点，重启后复查现场，历史不能恢复权限或下载地址 |

参考 [OpenAI 智能体构建指南](https://openai.com/business/guides-and-resources/a-practical-guide-to-building-agents/)、[Anthropic 工作流与智能体](https://www.anthropic.com/research/building-effective-agents)、[工具设计实践](https://www.anthropic.com/research/writing-tools-for-agents)。性能收益仍需实测。

## 开发计划

1. **稳定核心**。下方清单逐项验收，保留原有名称、参数、事件、审批、拒绝、取消、审计、回滚和会话兼容性。
2. **实例构建工作流**。批量筛选候选、解析依赖冲突，审批绑定结构化方案。宿主完成安装和核验，处理取消、部分失败和回滚。验收时在批准后断开模型服务，验证已批准任务仍可独立结束。
3. **组合任务**。引入任务协调、领域 Skill、动态发现与当前页面上下文。以创建、优化、启动、失败后按需修复的连续请求验收，验证权限不跨任务。
4. **扩充领域能力**。优先批量模组管理、整合包、备份恢复，再覆盖资源包、光影、存档、设置和性能。优先复用普通 UI 调用的业务服务。
5. **长期能力**。任务恢复、用户偏好、知识检索、多模态及可选外部扩展。以真实场景对照评测决定是否引入向量索引或只读专家。

## 第一阶段交接

- [x] [AgentToolExecutor](../../Launcher.Application/Services/Ai/AgentToolExecutor.cs) 接管工具执行、审批等待、审计和回滚，通过组合根注入。对话入口仍为 `IAgentLoop`。
- [x] [AgentToolAvailability](../../Launcher.Application/Services/Ai/AgentToolAvailability.cs) 统一筛选和同批限制，执行时复核提供范围和实时状态。
- [x] [AgentApprovalPolicy](../../Launcher.Application/Services/Ai/AgentApprovalPolicy.cs) 区分只读、批准方案和待询问操作。执行器和领域工具仍校验创建快照、修复范围和单次授权。
- [x] [AgentBuildState](../../Launcher.Application/Services/Ai/AgentBuildState.cs) 保存构建与发现状态，启动和修复分别使用 `AgentLaunchState` 和 `AgentRepairState`。
- [x] [工具元数据](../../Launcher.Application/Services/Ai/AgentToolMetadata.cs) 覆盖 27 个工具。分类仅供描述，授权继续以宿主策略为准，未知工具不获得额外权限。
- [x] [AgentTaskLifetime](../../Launcher.Application/Services/Ai/AgentToolContext.cs) 分开记录任务关闭和运行停止。修复验证只能重开任务，不能撤销运行停止。构建核验后仍禁用工具。

## 第二阶段交接

在第一阶段提交 `2614d497` 上完成。仍注册 27 个工具，沿用旧会话格式、操作卡片和单次审批。

- [x] [批量搜索](../../Launcher.Application/Services/Ai/FabricQueryTools.cs) 保留 `search_mods(query)`，支持互斥的 `queries` 数组，每批 1–5 个不同关键词。按当前游戏和加载器串行查询，每项最多取 2 个候选，去重并用 `projectIndices` 关联。全部成功后才更新候选，结果受 3600 字符预算限制。具体版本仍由 `get_mod_versions` 查询。
- [x] [方案预检](../../Launcher.Application/Services/Ai/InstancePlanService.cs) 在审批前检查已选模组和 Fabric API 的明确依赖版本冲突。未指定版本、未选依赖与传递依赖仍由安装阶段结合真实实例处理。审批范围沿用新实例及其必要依赖。
- [x] [BuildInstanceWorkflow](../../Launcher.Application/Services/Ai/BuildInstanceWorkflow.cs) 在创建成功后按审批快照顺序调度安装和最终核验。复用 [安装工具](../../Launcher.Application/Services/Ai/FabricWriteTools.cs)、核验工具和执行器，不重复实现写入逻辑。审批后的安装、核验和最终文件清单均无需再请求模型。
- [x] 模型在创建同批排队的操作不能接管安装或核验。宿主步骤保留配对调用与结果，调用 ID 使用 `host_` 前缀便于追踪。执行权限来自本次有效授权与执行入口，历史记录和调用 ID 均不能授权。
- [x] 核验、审计、结果落盘完成后才解除回滚。此前失败或取消会尝试清理本次创建且身份未变的实例。删除失败时保留人工处理提示。最终报告保存失败不会删除已经提交的实例。

**边界**。模型端点离线不影响已批准的宿主步骤。游戏和模组下载仍依赖资源服务。当前没有实现启动器退出后的断点恢复、任意规模依赖图求解或自动跨任务写入。

**下一步为第三阶段**。将工作流报告转为可组合的子任务结果，引入任务协调和按需加载的领域指令。先验证创建、优化、启动三个任务可依次执行，创建授权不能沿用到优化、启动或修复。保留只创建时无需模型再次在线的路径。

## 验证

从仓库根目录运行以下命令。调研时筛选测试通过 143 项，未验证真实模型表现和大型整合包。

```powershell
dotnet test Launcher.Tests/Launcher.Tests.csproj --filter "FullyQualifiedName~.Ai.|FullyQualifiedName~AiPageViewTemplateTests"
dotnet test Launcher.sln
git diff --check
```

启动器占用默认输出时可追加 `-p:OutputPath=bin/AiPhase1/net8.0-windows/`。保持目录深度与默认构建一致，部分控件测试从程序集目录向上四级定位仓库。

第一阶段验证使用 .NET SDK 10.0.405、已有还原缓存和独立输出目录。构建成功，全量 2060 项通过，其中 AI 筛选 151 项通过，均无跳过。NuGet 漏洞数据源不可达，未提供本机 CurseForge、MCRES BHL 密钥和 Microsoft 客户端 ID。未进行真实模型、在线登录或游戏实机验证。

第二阶段验证使用 `--no-restore -p:OutputPath=bin/AiPhase2/net8.0-windows/`，构建 0 错误，环境警告同第一阶段。全量 2075 项、AI 筛选 166 项均通过，无跳过。测试在批准时模拟模型端点离线，断言请求计数不再增加。另覆盖同批越权、核验时文件消失、取消、实例身份变化、删除失败，以及创建、安装或核验后审计中断。未使用真实模型、真实下载或启动游戏。

回归重点包括同批调用不能越权、拒绝或取消后无额外写入、绑定实例不能切换、审计失败阻断、核验前安全回滚、核验后保留成果、修复限次与脱敏。后续真实模型评测记录成功率、请求次数、耗时、Token、误报和越权写入，覆盖只推荐不安装、同名目标、批量安装、断网和中途停止。
