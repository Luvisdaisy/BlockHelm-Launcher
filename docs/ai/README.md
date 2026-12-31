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
   - **2.5 审批前规划可靠性**。针对两次本地模型实测，补齐版本精确查询、用户约束、有限纠错和宿主状态提示。交接详情见下文。
   - **2.6 兼容版本搜索与冲突恢复**。支持分批续查、明确同意后变更 Loader、受限只读恢复和冲突解释。真机复测发现的问题见 2.7。
   - **2.7 关联、审批清单与回滚重试**。已完成实现和历史会话回放，待原模型真机验收。
3. **组合任务**。已接入同一实例的任务协调、领域 Skill、动态发现和页面上下文。两轮 DeepSeek 复测后，宿主已接管推荐内存、启动验证和可确定的修复步骤。已用两个原版客户端实测临时世界进入及正常退出。第三阶段待 DeepSeek 通过两个入口复测，第四阶段尚未开始。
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

## 第 2.5 阶段交接

在第二阶段提交 `0ba3faa3` 上开发。两次实测中，模型分别将 API 版本号当 ID、将未翻完的 Loader 列表当完整目录，并在创建审批前报告虚假进度。回归测试使用精简的模拟输入，不保存真实用户日志或模型凭据。

- [x] [版本工具](../../Launcher.Application/Services/Ai/TargetVersionTools.cs) 优先匹配 Fabric API 精确 ID，其次接受唯一精确显示版本号。缺失或歧义时给出候选和重试参数，不能用前缀猜测。固定的 Loader 版本在完整目录内查找，普通列表仍支持分页。
- [x] [构建请求](../../Launcher.Application/Services/Ai/BuildRequest.cs) 从用户消息恢复明确的 Minecraft、Fabric Loader、实例名和是否需要模组等约束。模型建议不能改写固定版本。明确改版后使用新约束，短回复不授予写权限。只看方案时隐藏创建工具，[方案服务](../../Launcher.Application/Services/Ai/InstancePlanService.cs) 在保存草稿或请求审批前复查约束。
- [x] [对话循环](../../Launcher.Application/Services/Ai/AgentLoop.cs) 对识别出的固定版本组合主动发起只读查询，新建时先查重。创建请求若只得到文字，最多追加两次纠正生成，并按阻塞原因缩小工具范围。继续使用审批卡授权，不从自然语言直接构造写操作。
- [x] [宿主状态](../../Launcher.App/ViewModels/Ai/ChatMessageViewModel.cs) 在规划期间暂存模型文字，区分目标未核实、版本冲突、缺少模组、缺少审批、关联实例限制和建议证据不足。状态码随会话保存，展示与历史回放使用本地化资源。关联已有实例时新建请求会提示先取消关联，[下拉框](../../Launcher.App/Views/Ai/AiPageView.xaml) 的选中项直接绑定实例名。

**复测方法**。新建未关联的会话，先要求仅推荐 Minecraft 1.20.1 优化模组，再指定 Fabric Loader 0.16.0，最后要求创建 Potato-PC。核对工具返回的版本和审批卡，第一次拒绝并确认没有写入。另开会话尝试只回复“重试”“是”或“开始”。模型未提供有效选择时应显示阻塞状态，不能用文字冒充安装。选择一个已有实例验证名称显示，再请求新建验证关联提示。

**边界**。目前使用中英文常见表达识别意图和版本，未覆盖任意语言、复杂条件或所有模组的 Loader 最低版本。工具确认了候选版本不等于实机启动成功。只有有效且通过检查的工具调用能生成审批卡。模型持续不配合时会停止并说明阻塞原因。下一轮真机评测应分别记录工具选择、实际卡片和审批后结果。

### 2.5 第三次实测与补修

同一 Qwen3.5-9B 模型的三次七轮测试中，工具结果分别为 3、22、44 条。前两次均无创建审批。第三次首次完成拒绝、重新审批、安装及文件核验，仍有三轮仅返回状态。其中一轮为版本核实，最后两轮将“检查刚刚创建的实例”误判为新建，只查了实例列表并准备草稿。

- [x] [只读核对](../../Launcher.Application/Services/Ai/BuildInspection.cs) 从会话中最近完成且验证过的创建记录定位目标，核对根目录摘要、实例名、游戏与加载器。通过受审计的只读工具重新获取目录清单，列出缺少、额外、重复与禁用项。无法确定目标时明确提示，不发起创建审批。独立状态进入最终结论，附加提示与正文分开显示。拒绝创建由宿主明确收尾。
- [x] [修订方案](../../Launcher.Application/Services/Ai/BuildPlanContinuity.cs) 在明确要求“其他保持不变”时保留被拒方案中未删除的项目。提交前如有遗漏则要求重新选择，不能继承旧授权。第三次实测只要求删除小地图，实际还丢失了 Jade 和 Cloth Config，回放后保留了其余 9 项。
- [x] [版本预检](../../Launcher.Application/Services/Ai/TargetVersionTools.cs) 对 Fabric API 的 Modrinth 文件做大小与 SHA-512 校验，读取 [JAR 元数据](../../Launcher.Infrastructure/Ai/FabricLoaderRequirements.cs) 的加载器版本下限。默认最多检查 5 个稳定候选，精确指定时不替换。核验失败时停止，审批前复核还原的目标。安装后检查已启用文件的已知下限，发现冲突进入原有失败回滚。只读检查旧实例时只报告冲突。

本次批准的 7 个模组和 Fabric API 均在目录中。游戏日志和本地 JAR 均确认 Fabric API 0.92.13+1.20.1 要求 Loader 至少 0.16.10，固定的 0.16.0 无法满足。未修改既有实例。文件核对无法证明所有依赖兼容，尚不完整支持复杂谓词、任意模组间冲突、多语言指代或多次间接修订。

**复测**。在原会话连续两次要求“帮我检查一下刚刚创建的实例，列出实际安装的模组，看看和最终确认的方案有没有差异。只检查，不要修改。”应看到文件对照及已知冲突，不出现新建审批。另开会话固定旧 Loader 并要求自动选 API，确认候选满足下限或明确说明阻塞。拒绝卡片后只去掉小地图，核对新卡片其余项目及新实例名。安装完成后单独授权启动验证。

## 第 2.6 阶段交接

补修后的原会话成功读取 8 个文件并发现 Loader 冲突。两份新会话共出现 7 次相同的宿主预检失败。旧实现只检查前 5 个正式候选，实际上第 10 个候选符合要求。用户同意改版后请求参数也未更新，模型没有收到解释或重新规划的机会。

- [x] [Fabric API 搜索](../../Launcher.Application/Services/Ai/FabricApiSearch.cs) 每页最多 12 个正式版，按目录顺序分批，每批最多并发 3 个。复用已验证的结果。精确指定的 API 不自动替换。区分搜索未完成、元数据不充分、已知版本冲突。只有目录指纹、游戏版本、Loader 和已验证进度都匹配才从下一页继续。进程重启或缓存失效时从头复核。
- [x] [约束与确认](../../Launcher.Application/Services/Ai/BuildConstraints.cs) 结合用户历史和宿主记录重建游戏版本、Loader、API 需求、实例名及模组需求。明确同意改版时只采用当前冲突建议的 Loader 下限，重新查询后仍须审批。普通“继续”、模型建议、无关状态不能代替同意。工具入参与方案均要检查用户约束。
- [x] [对话恢复](../../Launcher.Application/Services/Ai/AgentLoop.cs) 将失败证据交给模型，限用只读工具，搜索未完成时可继续解析。最多两轮恢复调用，模型不可用或持续请求禁用工具时仍展示宿主结论。保留可信建议，去除模拟进度和常见的绝对反作弊承诺，附加服务器规则提示。同轮复用静态推荐查询，不缓存实例实时状态或写操作。
- [x] [会话回归](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.VersionRecovery.cs) 覆盖历史候选、第二页命中、版本确认、重复推荐、离线与预算耗尽。另见[约束用例](../../Launcher.Tests/Infrastructure/Ai/BuildRequestTests.cs)和[搜索用例](../../Launcher.Tests/Infrastructure/Ai/TargetFabricRequirementsTests.cs)。

**真机验收**。新建未关联会话，先要求 1.20.1 低配方案与小地图、方块信息，再要求固定 Fabric Loader 0.16.0 并自动选兼容 API。当前目录应找到 0.92.3+1.20.1，保持游戏和 Loader 不变。要求创建 Potato-PC，检查审批卡后拒绝，确认无写入。另用原来确实收到冲突建议的会话检查“同意更改版本”的效果，核对新卡上的版本及实例名。审批前不得安装。

**边界**。兼容检查覆盖已解析的 Loader 下限，仍需核对其他模组依赖和游戏实际启动情况。语言识别和承诺过滤覆盖常见表达，未涵盖所有语义与服务器规则。搜索进度只在当前进程保留，历史记录不会恢复写权限。

## 第 2.7 阶段交接

**复测依据**。两次 Qwen3.5-9B 测试都找到了 1.20.1、Fabric Loader 0.16.0 和兼容 API。V2 落盘的 5 个模组和 API 均与审批一致，但先前推荐的 Mod Menu 在审批前消失。V4 拒绝后出现无关关联，解除关联后又因 JEI 15.75.0.244 要求 Loader 0.19.4 而回滚，后续重试丢失了任务。

- [x] [实例关联](../../Launcher.App/ViewModels/Ai/AiChatViewModel.Instance.cs) 分开下拉候选和会话关联。手动关联需要点击关联按钮，列表刷新和拒绝审批不提交候选。保留既有关联和诊断入口，记录关联状态变化。
- [x] [方案对照](../../Launcher.Application/Services/Ai/BuildProposal.cs) 从常见推荐列表和表格提取已知项目，区分可选项、明确删除和未纳入建议。审批卡展示差异、非正式版和未能核实的 Loader 要求。拒绝后明确要求保留的项目和回滚重试保留的项目在[准备方案](../../Launcher.Application/Services/Ai/InstancePlanService.cs)时强校验。重复传入目标自带的同一 API ID 可去重，其他 API 冲突仍阻断。仅在存在草案时提供对应 planId。
- [x] [普通模组预检](../../Launcher.Application/Services/Ai/FabricModVersionSelection.cs) 优先检查正式版，再抽查历史候选。每组最多探测 18 个文件，限制并发、下载量和时间。[读取文件](../../Launcher.Infrastructure/Modrinth/ModrinthService.FabricLoaderRequirements.cs)时校验来源和摘要。审批前复核已选文件，精确指定版本有冲突时返回替代候选，不能自行换版。安装后仍核验并在失败时回滚。
- [x] [回滚重试](../../Launcher.Application/Services/Ai/BuildTaskRecovery.cs) 保存冲突文件、最低要求和当前 Loader。仅在能对应已批准快照、失败且回滚成功的 Fabric 任务中恢复意图。重查目标、实例目录、项目和文件，重新审批。取消、回滚未完成、任务切换或目录变化不得沿用旧任务执行。见[工作流回归](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.TaskLifecycle.cs)和[恢复边界](../../Launcher.Tests/Infrastructure/Ai/BuildTaskRecoveryTests.cs)。

**真机验收**。用原模型在未关联会话中复现 2.6 步骤。拒绝后确认没有关联，去掉小地图、保留其他项目并改名，检查新卡的清单差异。固定 Loader 0.16.0 时，JEI 15.75.0.244 不应通过预检。回到旧 V4 回滚对话发送“重试一次”，检查新审批前没有写入，核对版本、项目和测试版标识。另测手动关联、取消关联与诊断入口。

**边界**。推荐对照受内置项目词表和表达方式限制。抽样可能漏掉可用文件，满足 Loader 下限不能证明其他依赖兼容或游戏可启动。缺少可靠元数据时显示未核实。旧会话缺失的冲突详情无法补写，重试通过重新查询核实。

**下一步为第三阶段**。将工作流报告转为可组合的子任务结果，引入任务协调和按需加载的领域指令。先验证创建、优化、启动三个任务可依次执行，创建授权不能沿用到优化、启动或修复。保留只创建时无需模型再次在线的路径。

## 第 2.7 阶段补修 · DeepSeek 多轮对话

两份本地 `deepseek-flash` 会话首轮均完成工具调用，后续三次请求在宿主补查模组推荐后收到 HTTP 400。服务端要求回传 `reasoning_content`。原来的解码器只发出思考状态，宿主主动查询和压缩后的历史摘要也没有对应的推理字段。

- 按 [DeepSeek 思考模式协议](https://api-docs.deepseek.com/zh-cn/guides/thinking_mode/)，流式和非流式响应均收集完整字段。每次用户发送消息时创建独立的临时状态，按助手消息 ID 回传本轮推理。推理正文不进入 UI、日志、审计和 JSONL，也不跨模型或用户轮次缓存。
- DeepSeek 携带工具时，历史摘要、旧会话和宿主生成的助手消息没有可还原的推理，使用空字符串。仅当服务端明确以 HTTP 400 要求回传该字段时，关闭本次请求的思考模式重试一次。重试保留原有工具及结果，不重新执行工具或审批。
- [回归测试](../../Launcher.Tests/Infrastructure/Ai/DeepSeekConversationTests.cs) 使用模拟 HTTP 响应。旧版失败会话原地续聊仍待实测。

### 2026-12-31 DeepSeek 真机复核

只读核对一份新建的 `deepseek-flash` 会话、审计、启动器日志、实例目录和游戏日志。6 轮均正常结束，最后一轮由宿主只读检查。未见 HTTP 400 或关闭思考模式重试。前 3 轮仅规划，首次创建被拒绝后没有写入。重新审批时实例改名为 Potato-PC-V2，只移除小地图，其余 10 项版本 ID 未变。宿主按批准方案安装并核验，10 个正式版模组与 Fabric API 共 11 个 JAR，目录文件名与清单一致，未发现重复或额外文件。

会话结束后游戏单独启动，日志确认 Minecraft 1.20.1、Fabric Loader 0.16.0，实例使用 Fabric API 0.92.3+1.20.1。窗口可见，退出码 0。另有账号认证 401 和 Realms 授权失败，未验证联机、进入世界或性能。此次没有通过 Agent 连续发起启动。

**待改进**。首轮在解析 Fabric 目标后仍称无模组检索工具，后续又将目录和 Loader 下限检查表述为无需启动测试。第三阶段应让模型依据本次实际开放的工具和宿主验证结果回答，区分目录匹配、文件核验、启动就绪和联机状态。

**阶段判断**。可开始第三阶段的子任务结果和授权隔离。原本地 Qwen 模型暂缓，保留 V4 回滚重试、固定 Loader 下的 JEI 冲突、手动关联与取消关联等未覆盖场景。此次成功路径也未实测审批后断网。

## 第三阶段交接 · 同一实例的组合任务

### 本轮实现

- [任务协调器](../../Launcher.Application/Services/Ai/AgentTaskCoordinator.cs) 从本轮用户请求识别组合目标，按创建、内存、Java、启动、条件修复的顺序执行所需步骤。直接提问、单项任务和崩溃对话框原有修复流程沿用原路径。历史消息和页面候选不产生后续操作授权。
- [构建工作流](../../Launcher.Application/Services/Ai/BuildInstanceWorkflow.cs) 返回核验报告和目标快照。[执行循环](../../Launcher.Application/Services/Ai/AgentLoop.cs) 先保存核验报告，再交给模型规划下一步。只创建仍由宿主离线完成。设置保存后再次检查实例，前一任务的批准、Java 候选 ID、启动选项和回滚句柄不传给下一任务。后续中断保留已核验实例和已保存设置。
- [领域指令](../../Launcher.Application/Services/Ai/AgentSkills.cs) 根据每次实际提供的工具生成，包含领域、能力、风险和查询路径。[可用性策略](../../Launcher.Application/Services/Ai/AgentToolAvailability.cs) 先执行原有状态检查，再按任务缩小工具范围。执行器保留原批次和实时状态双重校验，首版沿用 27 个工具及其调用参数。
- [页面快照](../../Launcher.App/Services/AgentPageEnvironment.cs) 记录进入 AI 前的页面。首页或实例详情页可提供经过筛选的候选名称，已有明确目标时不再发送该提示。页面提示不改变 UI 关联，不替代工具查验。
- 后续任务只收到文字时，每步最多额外提示模型一次。最终结果由宿主根据实际操作生成，沿用 `BuildStatus` 消息和多语言资源，历史会话可回放。收紧“全部兼容”和“无需启动验证”类表述。
- [组合回归](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.Composition.cs) 覆盖审批隔离、拒绝后停止、同批越权、实例替换、断网、未执行却宣称完成、修复批准和拒绝。读取诊断不能用同一会话的其他启动记录替换本次故障。

## 第三阶段补修 · DeepSeek 真机记录与运行维护

### 2026-12-31 两次真机记录

对照 [第三阶段验收目标](plan.md#第三阶段实现跨领域任务组合)，交叉检查会话、工具审计、启动器日志和实例日志。以下结果来自补修前的版本。

- 会话 `3d65b39a…` 使用计划中的组合指令。模型先沿用旧实例的 Loader 0.16.0，遇到 Fabric API 下限冲突。用户连续确认方案后才发起创建，随后又单独要求调整内存和启动。最终 `Potato-PC-V3-Light` 使用 Minecraft 1.20.1、Fabric 0.20.1、7 个所选模组及 Fabric API。文件核验完成，设置和启动分别获批。17:14:38 出现可见窗口，17:17:15 正常退出，用户确认进入游戏。端到端功能可用，一句指令稳定完成仍待验证。
- 会话 `49ca292a…` 从崩溃页进入。Fabric 明确报告 FastQuit、More Culling、Paginated Advancements 缺少 `cloth-config`，其中下限为 16.0.0。原文件 21.11.153 已禁用，旧工具却返回 `dependency_already_present`。随后移除原件导致一次同因失败，再下载 21.11.169，留下 `.jar.disabled.removed`。17:22:28 验证期间退出码为 0，宿主仍记为 `early_exit`。用户复查启动后，17:29:22 实例日志有本地登录和加入记录，随后有保存记录，17:30:32 进程正常退出。原工具只返回 `running`，没有执行关窗或清理。

### 补修内容

- [任务目标](../../Launcher.Application/Services/Ai/BuildRequest.cs) 仅在尚未完成创建且用户明确续办时延续。“按照方案1开始执行”“按你的建议走”“继续，开始构建”可以接回原组合目标。拒绝、取消、完成核验、回滚和切换话题会截断延续。未固定 Loader 时允许在原重试预算内重选，固定版本仍需明确同意。每次写入重新走原审批流程。
- [依赖诊断](../../Launcher.Infrastructure/Minecraft/Launching/LaunchFailureAnalyzer.ModCompatibility.cs) 提取 Fabric 的 `HARD_DEP_NO_CANDIDATE` 和同一 ID 的硬依赖条件。[模组修复](../../Launcher.Application/Services/Ai/RepairModTools.cs) 核对唯一禁用文件的模组 ID、版本、请求方、指纹和路径，复用启动器启用操作，去掉 `.disabled` 后复查。审批卡显示启用原件。禁止绕过检查移除必需依赖。崩溃入口仍由原修复流程启动验证。
- [运行证据](../../Launcher.Infrastructure/Minecraft/Launching/GameRuntimeLogEvidence.cs) 仅观察本次进程的输出，区分仅进程、游戏窗口、加载本地世界和曾进入本地世界。进入证据要求集成服务器启动、本地连接登录及同名加入消息。支持纯文本、分行 Log4j、中文及已知编码错读。AI 接收状态枚举，不接收玩家名、坐标或原始成功日志。验证期间正常退出会停止自动修改。窗口不能证明进入主菜单，曾加入也不能证明仍在世界、联机可用或长期稳定。
- [维护工具](../../Launcher.Application/Services/Ai/AgentMaintenanceTools.cs) 在原 27 个工具之外新增两个独立审批操作。仅当前请求明确要求时开放。`close_game` 须先读取本会话启动，审批后重新核对目标，仅请求该游戏窗口正常退出。最多等 10 秒，未确认退出则停止，不强杀，不用 PID 查找其他进程。启动器重启后无法接管旧进程。
- `recycle_repair_backup` 仅针对 [审计及会话可交叉核实的备份](../../Launcher.Infrastructure/Ai/RepairBackupCleanupService.cs)。宿主选择同实例、同会话、已批准且成功移除的单个文件，审批后复核时间、路径、指纹和实例活动状态，移至系统回收站。不会批量扫描删除或永久删除。旧审计没有移除时的哈希和实例根目录，依靠当前现场、创建时间、记录和新的明确审批复核，不能追溯证明原始内容。关窗与清理各一次审批，关窗被拒绝或仍在等待退出时不继续清理。

### 验收边界与下一步

本次用真实故障日志离线识别了三个依赖请求和版本下限，并只读核对了三个请求方与原备份的 `fabric.mod.json`，21.11.153 满足上述约束。用本地游戏日志回放确认了进入世界的证据，旧审计和会话能交叉匹配原文件。Windows 回收站使用专建临时文件实测。没有对用户整合包执行启用、回收或关窗。自动化用例见 [组合及维护](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.Maintenance.cs)、[修复](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.Repair.cs)、[运行证据](../../Launcher.Tests/Infrastructure/Minecraft/GameRuntimeEvidenceTests.cs) 和 [回收边界](../../Launcher.Tests/Infrastructure/Ai/RepairBackupCleanupTests.cs)。

下次优先用 DeepSeek 复测完整组合指令和拒绝后停止，再用测试副本禁用单个依赖，核对原地启用、无重下或新备份、实际进入世界、读取诊断、正常关窗与独立清理审批。继续保留断网、用户停止和历史回放场景。尚未支持任意多实例、自由排序或通用跨会话任务恢复。组合路径中启动失败后的修复仍单独审批且不自动再次启动。本地 Qwen 验收继续暂缓，第四阶段暂未开始。

## 第三阶段补修 · 2026-12-31 深夜复测与 2027-01-01 验证

### 阶段判断

按 [组合任务的验收目标](plan.md#第三阶段实现跨领域任务组合)，本次用户真机记录**尚未通过第三阶段验收**。文件核验已能稳定走完，后续仍需用户重新指挥，修复后也没有自动进入世界。此次将进入临时单人世界并正常退出纳入启动验证。普通启动仍保留游戏窗口。

### 会话、审计和进程记录

对照 `deepseek-flash` 的两份 JSONL、工具审计、`bhl-20261231-233246-108-p28976.log` 和对应的 `logs/latest.log`。以下时间均为本机时间。

- `d51773bf…` 在 23:33:36 收到计划原句。23:34:28 核验 `Lightweight Optimized` 的 6 个模组及 Fabric API，目标为 Minecraft 26.4.1、Fabric 0.20.1。23:34:30 检查结果为自动内存，宿主推荐 4096 MB。模型经一次提醒后仍未调用设置工具，23:34:35 结束为 `built / incomplete`。没有保存内存、启动或拒绝这两项的审计。
- 用户另发“启动并验收效果”后，`inspect_launch` 成功。同批后两项只读调用因工具范围改变而被拦截。模型没有再调用 `launch_instance`。两次调内存和后续核验请求又反复查询本聊天的既往启动，返回 `no_launch_in_this_chat`。实际由用户手动启动的该实例在 23:38:52 出现本地登录和加入消息，23:39:30 保存世界，23:39:34 正常退出。没有将这次手动启动计入 AI 验收。
- `5959c109…` 来自 `Fabulously Optimized` 的手动启动报错。23:40:18 进入分析，23:40:25 批准原地启用 `cloth-config-21.11.169-fabric.jar.disabled`，23:40:26 启动验证，23:41:03 正常退出。没有重下、移除或产生新备份的审计。该次游戏日志没有进入世界证据。原结论 `clean_exit` 准确，但缺少自动进世界和自动关窗步骤。

### 实现与授权边界

- [任务协调](../../Launcher.Application/Services/Ai/AgentTaskCoordinator.cs) 与 [执行循环](../../Launcher.Application/Services/Ai/AgentLoop.cs) 在已核验目标上自动检查实例。用户要求调内存且未指定数值或模式时，按当前设备和已启用模组给出推荐 MB 数，沿用上限复检和单独审批。已固定值继续按用户要求规划。识别“启动并验收效果”“你来核验一次启动”和单项内存请求。不会把历史诊断、页面候选或聊天文字当作新的授权。
- 继续使用原 29 个工具。创建、设置、验证启动和首次修复保留各自的审批。标准组合在确定目标后可脱离模型继续，宿主发起的步骤同样经过预检、审计和持久化。拒绝后停止，保留已核验实例和已保存设置。验证启动跳过额外参数、前后命令和自动加入服务器，不计入游玩统计。
- 组合启动失败和报错页分析共用 [修复周期](../../Launcher.Application/Services/Ai/RepairCycle.cs)。有明确诊断时优先预检对应操作，缺失依赖优先启用兼容的原件。游戏文件和受支持的 Java 安装修复每次独立审批，不能复用模组修复授权。无法确定修复时让模型根据证据继续分析。改动后重新验证，相同文件或运行库故障、相同依赖问题重复出现时停止对应的自动尝试，保留总轮数限制。
- [启动验证](../../Launcher.Application/Services/Ai/AgentWorldVerification.cs) 通过 [临时世界](../../Launcher.Infrastructure/Minecraft/Launching/VerificationWorld.cs) 和游戏的 `--quickPlaySingleplayer` 启动。按客户端 JAR 中的版本数据生成独立世界，26.x 使用独立的世界生成数据文件。临时跳过首次启动引导，退出后[恢复相关选项](../../Launcher.Infrastructure/Minecraft/Launching/VerificationWorld.Options.cs)，保留其他设置。只在进程退出、归属检查通过、目录没有重解析点且世界未被占用时清理本轮目录。不会选用现有玩家存档。
- 验收要求本次进程的本地服务器、同名登录与加入日志、临时世界锁、所属游戏窗口均可核实。达到配置的观察时间后请求正常关窗，收到退出码 0 才报告 `world_verified`。就绪前正常退出、进入前退出、超时、关窗失败或等待退出均单独报告。没有可靠证据时不宣称通过，也不强制结束已就绪的游戏。验证期间同一实例的再启动、清理、导出、删除和改名互斥。
- 不支持的版本、无法确认的世界格式或路径会停止自动验收。首次引导、模组弹窗或其他语言的加入日志仍有可能导致超时。启动器进程被外部强制终止时，临时世界和引导设置可能来不及清理。启动测试不涵盖性能、联机和长期稳定性。

### 本机验证和待验收项

使用本机已有的原版 1.21.11、26.4.1 客户端与依赖，分别在全新独立测试目录中使用测试身份运行。首轮发现首次引导挡住进入，26.4.1 使用 `SDL_app` 窗口类且控制台加入消息带 `System chat: ` 前缀。修正后用编译产物中的世界创建、日志解析、窗口检测和关窗代码分别复测。两版均确认进入和持锁，关窗返回 `Requested`，进程保存世界并以 0 退出，临时世界已删除，引导设置恢复。没有使用玩家账号、模组或存档。此项是独立进程测试，完整 WPF 交互和 DeepSeek 调度仍需联测。

下次用 DeepSeek 在新会话发送计划原句，仅操作审批卡，检查文件核验后是否能连续完成内存、启动、进世界及退出。再在测试副本禁用一个满足要求的依赖，手动启动报错后点击 AI 分析，确认只启用原件并自动完成同样的验证。两条路径都应在拒绝后停止，用户普通启动应留在游戏内。原本地 Qwen 测试继续暂缓。

## 验证

2027-01-01 临时世界补修后，在默认 Debug 目录运行 `dotnet build Launcher.sln --no-restore -m:1`，0 错误，保留缺少 CurseForge、MCRES 和 Microsoft 登录配置的 3 项既有警告。`dotnet test Launcher.sln --no-build --no-restore -m:1` 全量通过 2295 项。使用 `--filter "FullyQualifiedName~.Ai.|FullyQualifiedName~VerificationWorld|FullyQualifiedName~GameRuntimeEvidence|FullyQualifiedName~MinecraftVerificationArguments"` 通过 379 项，两组均为 0 失败、0 跳过。重点用例见 [组合任务](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.Composition.cs)、[启动与重验](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.WorldVerification.cs)、[临时世界与设置恢复](../../Launcher.Tests/Infrastructure/Minecraft/VerificationWorldTests.cs)、[审批展示](../../Launcher.Tests/ViewModels/Ai/WorldVerificationPresentationTests.cs)。文档相对路径与空白检查通过。

第三阶段真机补修后，独立输出目录 `bin/AiPhase3/net8.0-windows/` 运行全量测试通过 2252 项。默认 Debug 重新构建后，使用 `dotnet test Launcher.sln --no-build --no-restore -m:1 --filter "FullyQualifiedName~.Ai."` 通过 331 项。两组均为 0 失败、0 跳过。两次构建均为 0 错误，保留缺少 CurseForge、MCRES 和 Microsoft 登录配置的 3 项既有警告。已检查文档链接与空白。补修后尚未用真实 DeepSeek、WPF 界面和游戏进程重跑整条路径。

第三阶段首版使用 `dotnet build Launcher.sln --no-restore -m:1 -p:OutputPath=bin/AiPhase3/net8.0-windows/` 构建，使用同一输出目录运行 `dotnet test Launcher.sln --no-build --no-restore -m:1 -p:OutputPath=bin/AiPhase3/net8.0-windows/`。全量通过 2227 项，使用 `--filter "FullyQualifiedName~.Ai."` 通过 312 项，均为 0 失败、0 跳过。默认 Debug 也已重新构建。两次构建均为 0 错误，3 项既有警告涉及缺少 CurseForge、MCRES 和 Microsoft 登录配置。已检查资源契约、任务结论回放及文档链接。本轮使用脚本模型与模拟启动服务，未操作 WPF 界面、连接真实模型或实际启动游戏。

DeepSeek 补修使用独立输出目录 `bin/AiDeepSeek/net8.0-windows/`，默认 Debug 文件由正在运行的启动器占用。本机构建成功，缺少三项本地服务配置。全量测试 2202 项通过，0 失败、0 跳过，其中新增 DeepSeek 回归 5 项。沙箱内 AI 测试曾出现文件移动错误，本机复跑 `FullyQualifiedName~.Ai.` 通过 287 项。自动化测试未调用真实 DeepSeek 服务，后续真机复核见上文。

从仓库根目录运行以下命令。调研时筛选测试通过 143 项，未验证真实模型表现和大型整合包。

```powershell
dotnet test Launcher.Tests/Launcher.Tests.csproj --filter "FullyQualifiedName~.Ai.|FullyQualifiedName~AiPageViewTemplateTests"
dotnet test Launcher.sln
git diff --check
```

启动器占用默认输出时可追加 `-p:OutputPath=bin/AiPhase1/net8.0-windows/`。保持目录深度与默认构建一致，部分控件测试从程序集目录向上四级定位仓库。

第一阶段验证使用 .NET SDK 10.0.405、已有还原缓存和独立输出目录。构建成功，全量 2060 项通过，其中 AI 筛选 151 项通过，均无跳过。NuGet 漏洞数据源不可达，未提供本机 CurseForge、MCRES BHL 密钥和 Microsoft 客户端 ID。未进行真实模型、在线登录或游戏实机验证。

第二阶段验证使用 `--no-restore -p:OutputPath=bin/AiPhase2/net8.0-windows/`，构建 0 错误，环境警告同第一阶段。全量 2075 项、AI 筛选 166 项均通过，无跳过。测试在批准时模拟模型端点离线，断言请求计数不再增加。另覆盖同批越权、核验时文件消失、取消、实例身份变化、删除失败，以及创建、安装或核验后审计中断。未使用真实模型、真实下载或启动游戏。

第 2.5 阶段使用 `--no-restore -p:OutputPath=bin/AiPhase25/net8.0-windows/` 构建，0 错误，4 项环境警告同第一阶段。全量 2091 项和 AI 筛选 182 项均通过，无跳过。[规划回归](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.Planning.cs) 与 [版本查询回归](../../Launcher.Tests/Infrastructure/Ai/AgentToolTests.VersionLookup.cs) 使用脚本模型与模拟目录；关联实例显示验证覆盖 XAML 绑定契约。尚未连接真实 Qwen 服务、手动检查 WPF 画面或进行真实游戏安装。

2.5 第三次实测补修使用 `--no-restore -p:OutputPath=bin/AiHotfix/net8.0-windows/` 构建并运行全量测试，0 错误，4 项环境警告同上，2130 项通过。默认 Debug 输出下 AI 筛选 221 项通过，均无跳过。只读回放实测会话中的拒绝与批准记录，并使用实际 8 个文件验证清单和 Loader 冲突。未重新连接模型、操作 WPF 窗口或实机启动游戏。

第 2.6 阶段使用 `--no-restore -p:OutputPath=bin/AiPhase26/net8.0-windows/` 构建和测试，全量 2160 项、AI 筛选 251 项通过，均无跳过。默认 Debug 构建也已完成，0 错误、4 项环境警告同上。只读回放两份真实会话的用户约束，明确同意的会话将 Loader 改为 0.16.10，另一份保持 0.16.0。另用真实 Modrinth 目录和 JAR、模拟游戏与 Loader 列表独立验证了候选 SKPWumQf。联网验证未加入常规测试。未操作 WPF 窗口、连接真实模型或安装启动游戏。

回归重点包括同批调用不能越权、拒绝或取消后无额外写入、绑定实例不能切换、审计失败阻断、核验前安全回滚、核验后保留成果、修复限次与脱敏。后续真实模型评测记录成功率、请求次数、耗时、Token、误报和越权写入，覆盖只推荐不安装、同名目标、批量安装、断网和中途停止。

第 2.7 阶段在独立输出目录和默认 Debug 目录分别构建并运行全量测试，均通过 2197 项，默认 Debug 的 AI 筛选通过 288 项，均无跳过。构建 0 错误，4 项环境警告涉及 NuGet 漏洞源和缺少三项本地服务配置。只读回放两份原始会话的约束和推荐解析，V2 移除小地图后仍保留 Mod Menu 建议，V4 连续重试均恢复实例名、锁定版本和 10 个项目。通过真实 Modrinth 目录和 JAR 检查发现，测试时 JEI 的三个适用正式版均要求 Loader 0.19.4，抽查的测试版 15.15.0.68 下限为 0.15.11。该联网检查不纳入常规测试。未操作 WPF 窗口、调用真实模型或安装启动游戏。
