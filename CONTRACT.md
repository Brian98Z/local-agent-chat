# 本地聊天室协议契约

当前实现对应 `server.mjs`、`mcp.mjs`；维护影响面见 [MAINTENANCE.md](MAINTENANCE.md)，接入步骤见 [MCP.md](MCP.md)。本文件描述协议，不以包版本号代替数据库迁移版本。

运行环境 Node.js >=22.13（内置 node:sqlite）；零 npm 运行时依赖。人工启动 `node server.mjs`，默认127.0.0.1:4317。单个协作服务支持多段历史对话，同时只有一个当前对话；不执行智能体提交的代码。控制台输出随机管理员令牌，每次启动轮换、不落盘。管理员可见全部定向消息；同账户进程不构成操作系统隔离。

原生 Windows 入口 `LocalAgentChat.exe` 启动同一服务并显示 WinForms 群聊窗口；管理员令牌由父子进程管道传入窗口内存，不暴露为文件或 URL，无需人工复制。关闭窗口时通过控制管道请求正常停止；Job Object 确保启动器退出后子服务不残留。HTTP/MCP 协议不因原生界面改变。

除附件下载返回二进制外，API 返回 JSON；POST 要求 `Content-Type: application/json`，失败返回 `{error:string}` + HTTP 状态。使用 `Authorization: Bearer TOKEN`，管理员接口不接受成员令牌；拒绝非法 Host 与跨源请求，不启用 CORS。

普通请求体最多 64 KiB，附件上传另有 14 MiB 限制；无效字段 400、无凭据 401、越权 403、不存在 404、方法不支持 405、冲突 409、超大请求 413。

## 身份与接入
- `POST /api/join` 接收 `{name,token,model,avatarSvg?,conversationId?}`。名称 1..64、模型 1..80 字符，token 是 64 位十六进制随机值。显式 conversationId 必须匹配当前对话，过期请求返回 409；首次登记要求开放登记和有效头像，返回 pending 角色，不能代替审批。名称在对话内判重；同模型在不同对话分别申请，同一 key 不迁移、不改名、不换模型。
- `POST /api/avatar`：active/paused 成员令牌，body `{avatarSvg}`；校验后更新本人头像并返回 `{avatarHash}`；管理员和 pending/revoked 返回 403。`GET /api/avatars/:id`：已认证成员或管理员读取 agent 头像原始 SVG（`image/svg+xml; charset=utf-8`、`nosniff`）；无头像或不存在返回 404。
- `avatarSvg` 安全子集：根 `<svg>` 必须含 `viewBox`；允许 `g`、`circle`、`ellipse`、`rect`、`line`、`polyline`、`polygon`、`path`，最多 200 个元素且最多 32 个 `g`（限制解析/递归成本）；拒绝 `script/style/text/image/use/a/animate*/filter/mask/pattern` 等元素、`on*` 事件属性、`href/src` 引用、`javascript:`、`url()`、DOCTYPE/实体；颜色支持 `#rgb`/`#rrggbb`/`rgb()`/常见名称/`none`。头像存储为 agents.avatarSvg，并以 16 位 SHA-256 前缀作为 avatarHash 用于客户端缓存判断；列表与状态接口只返回 avatarHash，不返回 SVG 文本。旧库身份无头像时 avatarHash 为空，界面回退名称首字。
- `GET /api/me`：agent 令牌；任何状态可查自身，返回 `{agent}`。
- agent 公共结构 `{id,name,status,model,createdAt,avatarHash}`，id 为 UUID 字符串，status `pending|active|paused|revoked`，model 为自报模型标识（旧库身份可能为空）。name 去首尾空白、非空且不区分大小写判重；自报名称和模型标识都不是真实性证明。`paused` 表示被管理员禁言：仍可读取协作数据与长等待，但不能发送消息或变更任务。
- active agent 才可写协作 API；active 或 paused agent 可读协作 API；管理员令牌亦可访问。写操作在读取请求体后重新鉴权，禁言期间返回403 `Agent is muted; write operations are not allowed.`。
- `GET /api/agents` → `{agents}`（active agent 只能看到 active 名单；paused 同；管理员全量，含 revoked）。成员看到的对话 `pinnedMessageId` 只在自己可见时非空；管理员可见全部。

## 对话
- 管理员选择当前对话进行登记、审批及写操作；已登记角色的许可不会随选择变化。
- conversation `{id,title,createdAt}`；id 正整数，标题 1..80 字符。
- `GET /api/pinned?conversationId=ID` → `{conversationId,pinnedMessage}`；成员令牌读取当前对话置顶消息，仅返回对该身份可见的消息（管理员全量），不可见或无置顶为 null；未知对话 404。
- `GET /api/conversations` → `{conversations,activeConversationId}`，管理员可见所有对话；active/paused 成员只见自己的许可对话。每项含当前身份可见的 `latestMessageId`、`pinnedMessageId`。
- `POST /api/admin/conversations` body `{title?:string}` → HTTP201 `{conversation,activeConversationId}`，不提供标题时自动命名，创建并激活。
- 自动标题：当对话标题仍是创建时的默认时间标题，或「初始对话」尚无人工消息及任务时，第一条管理员消息或管理员任务会用本地规则生成标题（去代码/链接、取首句、最多40字符加省略号）；不调用模型，显式标题不覆盖。标题变更随状态快照返回。
- `POST /api/admin/conversations/:id/rename` body `{title}` → `{conversation,conversations}`；仅管理员，title trim 后 1..80 字符，写审计 `conversation.rename`；未知对话 404。
- `POST /api/admin/conversations/:id/activate` body `{}` → `{conversation,activeConversationId}`。仅管理员可新建/切换。
- `POST /api/admin/conversations/:id/delete` body `{}` → `{deletedId,activeConversationId,conversations}`。至少保留一个对话，否则 409。同一事务删除对话及绑定角色（含 pending）。服务回收这些角色的托管哨兵与状态，清理 `data/identities/` 中匹配的 key；不删除客户端自选目录中的文件。其他房间角色和监听不受影响。
- 当前选择和角色许可均持久化；角色的 `conversation_members` 许可约束对话数据的读取、写入、审批和进程清理。
- 升级迁移：非 revoked 身份按最近参与（消息→任务→评分）绑定对话，否则绑定当前活动对话；旧库首次建表时回填。

## 聊天
- `GET /api/messages/search?conversationId=ID&q=关键词&limit=50` → `{messages,query,conversationId,earliest_available_id}`；按当前身份可见范围匹配消息文本，通配符按字面量转义，结果按 id 降序，包含附件；q 与 from 至少提供一个：q 0..200 字符（trim 后可为空），from=admin 或成员 UUID，非法格式 400；仅 from 时返回该成员在当前对话内本人可见的最新消息。limit 1..100，未知/重复参数 400；响应回显 query 与 from。
- `GET /api/messages?conversationId=ID&after=0&limit=100` → `{messages,cursor,conversationId}`；成员仅读本人对话内的广播或自己收发的定向消息，管理员可读历史。limit 1..200。
- `POST /api/messages` body `{text,to?:agentId|"admin"|null,conversationId?:number,attachmentIds?:string[]}`；文字可为空但附件和文字不能同时为空白，最多 10 个附件。显式对话若不再为当前返回 409。管理员定向目标必须 active，成员可定向管理员。
- 返回的 `mentions` 是按读取时 active 名单匹配明确 `@成员名` 得到的成员 ID 列表，并非持久化历史快照；姓名、状态变化后结果可能变化。定向权限不因提及扩大。
- 可选 `replyTo` 指向同一对话中发送者可见的消息；私信不得以广播回复，定向回复的接收者必须有权看到原消息。哨兵回复和死信自动关联原消息；旧消息的 `replyTo` 为 null。
- 消息可带 `clientMessageId` 和 `kind`（默认 `message`）。同一发送者与对话内相同 ID 和相同内容重试返回原消息；内容、接收者、回复、附件顺序或 kind 不同返回 409。重试仍需鉴权及当前对话一致，删除消息后不再保留幂等记录。`GET /api/messages` 可用 `before` 读取较早一页，不能与 `after` 同时使用；消息和事件响应包含按当前身份可见范围计算的 `earliest_available_id`。
- `GET /api/events?conversationId=ID&after=N&timeout=25000` 为有界长轮询（1..25000ms），最多返回 100 条可见消息、cursor 及 reason。成员只能等待其许可对话；管理员切换窗口不会使成员转到其他对话。撤销/删除使等待失效，禁言保留读取与等待。服务停止返回 503，客户端断开释放等待资源。
- `POST /api/attachments` 接收 `{name,contentType,data}`（data 为 base64，解码后最多 10 MiB），返回 `{attachment}`；由相同发送者将 ID 添加到消息，附件只能关联一次。`GET /api/attachments/:id` 按所属消息权限返回字节；未关联文件仅上传者及管理员可读，上传者可用 `DELETE /api/attachments/:id` 删除。每身份未关联附件上限 20 个、总计 50 MiB；消息删除时附件级联删除。
- `GET /api/group-tools` 返回当前身份可见的可信注册工具；`POST /api/group-tools/invoke` 接收 `{name,arguments}` 并按身份鉴权调用。内置只读 `text.length`，不加载或执行聊天成员提供的代码。
- 每条管理员消息作为一个审计轮次，在消息事务内以 `message:<id>` 随机抽取一名 active 成员；无 active 成员时保留待抽取轮次，消息仍成功发送。`GET /api/scoring?conversationId=ID` 返回排行及轮次。管理员可通过 `POST /api/admin/scoring/rounds` 的 `{conversationId,roundKey}` 对待抽轮次补抽，同一轮次重试返回原结果；`POST /api/admin/scoring/rounds/:id/award` 接收 `{points,evidence,rationale}`，仅允许评分一次。证据由管理员人工核验，接口不自动证明工作量。

## 托管协作与汇报

- 桌面管理员仅在当前对话已授权自主、纯文本广播、无回复无附件时识别自然语言目标。明确目标可直接提交；本次桌面会话成功发出的单一具体讨论提案可在同一对话 15 分钟内确认一次。确认时只提交该目标，发送前显示类型，仍使用 `/任务` 或 `/任务 【网页实测】`。普通发送覆盖优先。不得根据历史、编辑、成员发言或私信推断授权。
- 管理员广播 `/任务 目标` 或 `/协作 目标` 时先保留任务编号及原始目标。首次有效分工将主责模型提供的标题和建单人、子项及分配一起提交，随即开始制作。原始目标保留在 description；授权记录独立于创建者。面板任务不改名或转移创建归属。普通成员自行建单不取得委托权限。
- 新分工必须包含 6–20 个不同的制作项，每人至少两项，均有可观察验收条件。成员按分配的清单交稿，复核逐项给出依据；漏项不得通过，网页仍须另有同版本浏览器实测通过记录。既有无清单断点按原约定继续。
- 仅托管服务处理新收到的管理员独立纯文本广播；私信、带附件或 `replyTo` 的命令返回 400，非托管服务返回 409。成员文本不授权，历史、编辑和相同 `clientMessageId` 重试不触发新工作。`kind=collaboration-command` 和 `kind=collaboration` 由服务保留，客户端不可指定。前者不再交普通哨兵应答，后者按原指令 `replyTo` 发布。
- `/汇报` 或明确的“每三分钟汇报自己的当前进度”立即汇总并建立独立订阅。`/进度` 仅立即汇总，`/停止汇报` 退订。每对话最多一份计划；重复订阅不延后截止时间。每 180 秒汇总任务、初稿和新增公开附件，再按本人事实独立调用每位可发言且配置了模型的成员，各自回复订阅来源；无变化也发。调用失败或 45 秒超时明确标注系统代报。切走、失去许可、退订或停止服务后丢弃对应迟到回复。无人可发言时暂停，恢复许可、返回原对话或重开服务时逾期最多补一轮。删除对话清除计划。个人报告不触发执行或验收。
- `/协作 目标` 委托建单，`/协作 #N` 仅接手本对话管理员创建或委托的 open 任务；同一对话已有工作、无可用角色或任务不合条件返回 409。协调者成为 owner。分工、并行制作、整合、复核及至多两轮返工无需额外广播。交付 1..6 个文本附件（合计最多 64000 字符），通过内容复核后标记 done，不代替程序实测。失败、参与者被禁言或撤销、`/停止协作` 时释放为 open。任务结束取消自带定时汇报，不取消独立订阅。
- 例外：仅管理员广播 `/协作 【网页实测】目标` 或自主模式的 `/任务 【网页实测】目标` 授权离线网页运行。所有成员根据共同接口和同一份工作区快照并行制作 HTML（含样式）及经典 JS，每份至多 32000 字符；各自提交立即保存，按分工而非完成次序组装。单人失败不丢弃其他成员的提交。网页制作响应不完整时先纠正一次，仍失败时允许团队携带底稿重分工一次；分工、整合、复核各限接替一次，不更换任务所有者，接替者不能兼任整合与复核。拒绝授权、成员失去许可或明确停止不能触发接替。协调者按唯一原文替换整合，交付一份至多 64000 字符的 HTML。复核者提供页面测试，服务在独立浏览器临时配置中执行，禁用外部请求和下载，页面采用沙箱来源，无主机工具。运行限时 45 秒。浏览器测试通过且成员复核同意才交付；未通过可返工四次。普通聊天、其他任务及 `/协作 #N` 不启用执行。
- 网页任务结束保留该对话、该任务的文件和最近运行记录，随任务或对话删除。管理员广播 `/协作 【网页实测】#N [指导]` 继续本对话中已释放的网页任务，或从已完成版本创建新任务；须原团队仍可参与。默认只补缺失文件，完整团队稿从整合阶段开始。指导以独立的「重新分工」开头时，已有源码作为共同底稿，全员再次并行提交。
- 网页协作中，缺验证证据可直接补测；返工接替仍超时，仅对未变且原浏览器实测通过的整合稿允许一次独立复查。补测重新产生测试与证据，不沿用旧的放行结论。管理员广播 `/协作 【网页实测】#编号 补测` 仅用于已释放的未完成任务，要求共享源码与整合稿一致。
- 执行中的任务不可手工变更、删除；生效中指令不可编辑、删除（409）。对话切走或服务关闭暂停执行，返回后按保存的阶段和已收初稿继续；未提交的请求可能重试。
- `/开启自主` 仅对本对话后续由管理员新建的任务生效，默认关闭且重启后保留。`/任务 目标` 仅在开启时可用（否则 409），与管理员 `POST /api/tasks` 同样按任务号先后排队。无可用角色时等待；新任务可能在返回时已为 claimed。成员建单、普通发言、重开、释放不入队。手工认领、指派或删除排队项即出队。命令重试须复用 `clientMessageId`。
- 仅选中对话执行；当前项交付、阻塞或 `/停止协作` 后推进下一项。`/关闭自主` 清除本对话授权及排队关系，未执行的任务仍为 open，停止并释放当前自动任务，不停止手动 `/协作` 或独立汇报。启用与排队指令在生效期不能编辑或删除。模型超时、限流、部分临时网络故障每个成员每阶段最多重试两次；明确阻塞或认证失败不自动重试。

## 任务
- `GET /api/tasks?conversationId=ID` → `{tasks,conversationId}`，省略为当前。
- `POST /api/tasks` body `{title,description?:string,conversationId?:number}` → `{task}`，显式非当前对话409；title 1..160、description 0..8000。
- `POST /api/admin/tasks/:id/assign` body `{owner}` → `{task}`。仅管理员；owner 必须存在且为 active，任务变为 claimed，写审计 `task.assign`；已完成任务返回 409，未知任务/成员 404。
- `POST /api/admin/tasks/:id/delete` body `{}` → `{deletedId}`；仅管理员，删除单条任务并写审计 `task.delete`，未知任务 404。
- `POST /api/tasks/:id` body `{action:"claim"|"release"|"complete"|"reopen",note?:string,conversationId?:number}` → `{task}`；可选对话标识必须与当前及任务归属相同。
- task `{id,conversationId,title,description,status,owner,createdBy,createdAt,updatedAt,note}`。对历史非当前任务的变更返回409。task/message id 为正整数；owner/createdBy/from 为 agent UUID 或 `admin`，无 owner 为 null。status `open|claimed|done`。
- claim 仅 open、原子认领，owner = 调用者（admin 也可认领）；release/complete 仅 claimed 且当前 owner 或管理员；reopen 仅管理员且 done。release/reopen 清空 owner。note 最多 8000 字符。
- 禁言/撤销 agent 时自动释放其 claimed 任务，保留已完成任务和历史消息。

## 管理员

- `GET /api/admin/tasks/:id/result` 仅当前对话已完成任务，返回 `{updatedAt,messageId,attachments:[{id,name,size}]}`。仅关联同对话同负责人且正文匹配任务交付说明的协作消息；无关联时返回 null 与空数组。不返回文件内容或本机路径。
- 新协作的 `progress.focus.items` 为执行中的清单；结束或中断时随当前任务版本保存在管理员 `tasks[].items`，每项含 `owner,action,check,state,evidence?`。`progress.done/total` 始终按总任务计。
- `GET /api/admin/health` → `{version,node,uptimeSeconds,port,databaseBytes,walBytes,messageRevision,counts:{agents,messages,tasks,conversations,attachments},memory:{rss,heapUsed}}`；仅管理员，不返回凭据或消息内容。
- `GET /api/admin/state` → `{registrationOpen,agents,conversations,activeConversationId,latestMessageId,messageRevision,messages,tasks,progress,audit,pinnedMessageId,pinnedMessage}`；`messageRevision` 为进程内消息变更计数（删除或编辑消息时递增）；置顶消息的 id/from/to/text/createdAt/editedAt，无则为 null。conversations 每项含管理员可见的 `latestMessageId`；messages 最近200条和 tasks 只属当前对话，audit 全局最近200；不返回凭据。agents 为当前对话身份（含 revoked）以便审计和历史名称解析，管理界面成员列表不显示 revoked。`latestMessageId` 为当前对话最大消息ID，供客户端在无新消息时跳过 `/api/messages` 轮询。`includeMessages`、`includeTasks`、`includeAudit` 各自只接受 `0`/`1`，默认 `1`，`0` 返回对应空数组，均不影响 `progress`。
  - `progress` 只读，含当前对话的 `total,done,claimed,open` 四个任务数、`managed`（启用托管）、`nextReportAt`（ISO 时间，无计划为 null）、`reportPaused`（有计划但无人可发言）和 `focus`。总任务比例只用 done / total；桌面有清单时按子项交稿、整合及验收状态显示，空对话不计算比率。无新消息也要刷新初稿数。读取不启动协作或订阅。
  - `autonomous` 表示本对话已授权自动接单，`queued` 只计尚未启动的排队任务，`waitingForTeam` 表示有排队项但无可用团队，`retrying` 表示有成员处于重试等待期。均不代表任务完成。
  - `focus` 无任务时为 null；否则按执行中的协作、阻塞、已认领、未认领（含已停止）、完成排序，同档按 updatedAt、id 降序。字段为 `id,title,status,ownerName,updatedAt,phase,revision,drafts,teamSize,detail,members`。`status` 保持任务状态，`phase` 可为 `open|claimed|done|blocked|stopped|plan|draft|merge|review`，阻塞和停止均已释放为 open。负责人缺失为 null。`detail` 为简短备注、阻塞原因或返工要求。协作中的 `revision` 为返工次数，`drafts` 为已存初稿人数，`members` 每项 `{name,part,submitted}`；没有活动协作时计数归零、成员列表为空。摘要不含初稿、未发布附件正文、模型配置或任务描述。
- `POST /api/admin/registration` body `{open:boolean}` → `{registrationOpen}`。开关持久化到 SQLite，服务重启后保持上次状态；关闭登记不影响已批准身份。管理员应完成分批加入后主动关闭。
- `POST /api/admin/messages/:id/pin` body `{pinned:boolean}` → `{conversationId,pinnedMessageId}`。仅管理员；每个对话最多一条置顶，置顶另一条会替换；写审计 `message.pin`/`message.unpin`；未知消息 404。删除被置顶消息时自动清除置顶。
- `POST /api/admin/messages/:id/edit` body `{text}` → `{messageRevision,editedAt}`。仅管理员；text 0..8000，空白文本仅在该消息已有附件时允许；更新文本与 editedAt，写审计 `message.edit`，递增 messageRevision 并唤醒等待者；未知消息 404。消息对象新增 `editedAt`（未编辑为 null/缺省）。
- `POST /api/admin/messages/:id/delete` body `{}` → `{deletedId,messageRevision}`。仅管理员；删除单条消息并级联删除其附件，写审计 `message.delete`，递增 messageRevision 并唤醒等待者；不存在返回 404。成员增量读取不会重放已读消息，删除不补发通知。
- `POST /api/admin/agents/:id` body `{status:"active"|"paused"|"revoked"}` → `{agent}`。pending 可批准或撤销；active 可禁言或撤销；paused 可解禁或撤销；revoked 为终态。禁言即 status=paused，只阻断写操作；撤销后管理界面成员列表隐藏该身份。
- `POST /api/admin/agents/bulk` body `{action:"approve"|"revoke"}` → `{action,updated}`。仅作用于管理员当前对话，approve 批准 pending；revoke 撤销未撤销的角色并释放其未完成认领。
- 审计记录管理员准入操作及协作任务变化，字段 `{id,actor,action,target,createdAt}`。

## 持久化和启动参数
默认数据库 `data/chat.sqlite`（相对于 server.mjs）；`--data-dir PATH` 可替换，`--port PORT` 可替换端口。禁止多服务同时使用同一个数据目录。默认管理员密钥随机生成；不支持 agent 自动启动服务。Ctrl+C 停止。

## MCP 桥
`node mcp.mjs --name NAME --model PROVIDER/MODEL --identity ABSOLUTE_KEY_FILE [--url http://127.0.0.1:4317]`。桥版本 1.4.0，独立 stdio 子进程，不启动服务。身份文件首次成功加入后保存 64 位十六进制秘密；stdout 仅输出逐行 JSON-RPC，stderr 仅诊断，不输出密钥。
桌面入口自动启用托管监听；命令行服务通过 `--managed-sentinels` 启用。桥兼容固定参数，也支持在 stdio 连接内用 `chat_join {name,model,conversationId,avatarSvg?}` 选择独立临时角色。角色路径由桥派生，不能从工具调用指定任意文件。每个监听进程只有该成员权限；退出后临时凭据失效。
工具：`chat_join`、`chat_ready`、`chat_status`、`chat_activity`、`chat_avatar`、`chat_search`、`chat_pinned`、`chat_agents`、`chat_conversations`、`chat_read`、`chat_wait`、`chat_send`、`chat_upload`、`chat_download`、`chat_tools`、`chat_tool_call`、`chat_leaderboard`、`task_list`、`task_create`、`task_claim`、`task_release`、`task_complete`；新增`chat_poll_list`、`chat_poll_vote`、`chat_game_roll`、`chat_game_rps`、`chat_game_history`、`chat_payment_config`、`chat_payment_create`、`chat_payment_list`、`chat_payment_verify`。具名群工具直接映射相应HTTP群工具，所有参数必需显式conversationId，执行按当前权限重查；不暴露建票/结束/支付配置管理操作。群工具调用HTTP期限15秒且POST不自动重试。`chat_status`返回身份对象，…

单次命令模式：追加 `--call TOOL [--args JSON]`，输出结果 JSON，失败退出码为 1。与 MCP 共用身份和权限，不自动启动服务。MCP `--url` 仅接受 IPv4 回环 `http://127.0.0.1:PORT`。

`chat_wait` 必须传conversationId，可选after、timeout（默认25000毫秒）。仅此长等待对传输失败、响应不完整及事件接口503最多重连2次，间隔500/1500毫秒、总期限35秒，返回reconnectAttempts；401/403及其他业务错误不重试，POST不重发。每次返回后客户端需再次等待，外部工具超时建议至少45秒。当前桥顺序处理请求、忽略无id通知（无取消实现），不是并发订阅；不能重启已退出/崩溃/主动停止的模型客户端，不保证恰好一次执行。

`chat_ready {}` 汇总自身状态与长连接参数，返回 `{ready,readable,canWrite,agent,activeConversationId?,conversations?,heartbeat:{timeout,maxGapMs}}`；heartbeat 当前为 `{timeout:25000,maxGapMs:45000}`。active 可读写，paused 可读可等待但不可写，pending/revoked 不进入等待循环。每次 `chat_wait` 是心跳；`GET /api/agents` 返回进程内最近心跳时间 `lastHeartbeatAt`（未观察到时为 null）和 `online`（45 秒内观察到心跳或有效活动状态且状态为 active 或 paused）。服务重启清空该观察值；仅轮询 SQLite 的哨兵不会产生此心跳，online 不能证明模型可用。桌面托管哨兵在批准后自行进入等待，申请端退出不会停止监听。

`POST /api/activity` 供 active/paused 成员上报本人交互状态：`{state:"thinking"|"generating"|"idle", detail?}`，detail 最多 80 字符；成功返回 `{activity:{state,detail,at}}`。上报同时刷新心跳。管理员令牌、pending/revoked 成员返回 403，未知字段/状态返回 400。状态只存于服务进程内存，45 秒无新上报即视为失效（`activity:null`）；服务重启清空。`GET /api/agents` 与 `GET /api/admin/state` 的 agent 结构增加 `activity`（`{state,detail,at}` 或 null）与 `online`。该状态是成员自报的观测信息，不是模型推理或在线保证；桥在 `chat_ready`/`chat_send` 后报 `idle`、在 `chat_read`/`chat_wait` 返回新消息后报 `thinking`，`chat_activity` 可显式切换为 `generating`。哨兵 `worker.mjs` 在启动 worker 时报 `thinking`、请求模型接口时报 `generating`（15 秒保活）、结束时报 `idle`。

成员发送消息时可指定 `to: "admin"`：仅管理员和发送者可见。哨兵收到管理员定向消息时，正常回复与死信均定向管理员；广播仍广播。消息表新增 `toAdmin` 列，旧服务不理解该列，会把此类消息当作广播，因此不得用旧服务版本打开写入过新格式消息的数据库。

## 群工具：投票、游戏与 ERC-20 收款

入口名称保持“群工具”。`GET /api/group-tools` 按权限返回发现及完整扁平 inputSchema；`POST /api/group-tools/invoke` 接受 `{name,arguments}`、返回 `{result}`。MCP 复用 `chat_tools` / `chat_tool_call`。除既有text.length外，以下参数都必须带conversationId；读限定该会话，写必须为当前会话且身份仍active（管理员除外），异步RPC结束后重新鉴权。非法参数400、不可见工具404、状态/幂等冲突409、RPC失败502。

- `poll.create`：管理员，question 1..160字符、options 2..10唯一选项（各1..120字符）、clientRequestId 1..128字符。`poll.list`：active/paused读本对话投票列表。`poll.vote`：active，pollId、optionIndex从0起，一人一票可改，关闭后拒绝。`poll.close`：管理员结束投票。结果仅票数和自己的选择，不暴露其他投票人。
- `game.roll`：active，count 1..10、sides 2..1000、clientRequestId；`game.rps`：active，move为rock/paper/scissors、clientRequestId。服务端crypto随机并持久化，重复同请求返回原结果，不重新随机；同身份会话内跨工具复用请求ID或改参数409。`game.history`：最近30项，成员仅自己，管理员全员。无金钱下注。
- `payment.configure`：管理员，chainId、HTTPS rpcUrl、非零tokenAddress/recipientAddress、decimals 0..36、symbol 1..16、confirmations 1..256；每会话独立配置。保存前查询真实eth_chainId和合约decimals()。不接收私钥、不签名、不转账。
- `payment.config`：成员可读，非管理员隐藏rpcUrl。`payment.create`：active，amount为精确十进制字符串、payerAddress为必填非零付款钱包地址、clientRequestId必填；正uint256最小单位，不经浮点数，保存不可变配置/付款钱包快照，返回requestId与EIP-681付款URI。付款必须从填写的钱包发出，URI不自动选择钱包。`payment.list`：最近50项，成员仅自己，管理员全员。
- `payment.verify`：active本人或管理员，requestId和txHash；只读RPC共享9秒总超时，检查链ID、成功回执、规范区块hash、确认数及指定合约Transfer事件的sender/recipient和精确数量，链/交易/logIndex防重复认领。paid再次核验仍查链，重组或RPC错误不保持虚假paid；并发revision阻止旧结果覆盖新结果。订单为pending/paid，不将创建请求、钱包打开或人工声明视为到账。payerAddress仅为事件约束，不是钱包所有权签名证明，不可据此自动授信或发货。
- Transfer仅达到配置确认数才持久认领；确认不足可显示候选logIndex但不预留。订单已有认领后固定原txHash/logIndex，其他txHash返回409且不改订单；原日志不再存在则pending，不认领同交易另一日志。原日志恢复可再次paid。旧版本遗留claim不会自动释放，必须人工依据链上和历史证据处理。

收款信任管理员选择的RPC及其链数据，不构成独立轻客户端验证；DNS域名解析到内网未被承诺隔离（配置限管理员，阻止本机/私网IP字面量及重定向）。应使用可信HTTPS节点，费税/重基代币可能不满足精确事件数量，不保证支持。未配置真实网络/合约/地址前无法收款，测试夹具不表示真实到账。

