# RuleGo 功能梳理（Go 版 → .NET 10 对照）

状态：✅ 已实现并有测试　🟡 已实现，但有部分路径没有自动化验证（见备注）

测试覆盖方式与未验证项见 [PROGRESS.md](PROGRESS.md)。

## 1. 核心类型 `api/types` → `RuleGo.Types`
| 功能 | 状态 | .NET 对应 |
|---|---|---|
| 消息 RuleMsg、写时复制 Metadata/SharedData、JSON 解析缓存、跳数预算 | ✅ | `Msg.cs` |
| 规则链 DSL（节点/连接/子链连接/端点/路由/日志配置/运行快照） | ✅ | `Dsl.cs` |
| Config、UDF、运行日志级别 | ✅ | `Config.cs` |
| 请求上下文（取消、截止时间、携带值） | ✅ | `Context.cs`（CancellationToken 无法携带值） |
| 切面接口 11 种 | ✅ | `Aspects.cs`（Around 为异步） |
| 锁、一次性守卫、主备选举 | ✅ | `Locker.cs` |
| 组件表单/分页 | ✅ | `Component.cs`、`Forms.cs` |

## 2. 引擎 `engine` → `RuleGo.Engine`
| 功能 | 状态 |
|---|---|
| 规则链图、路由缓存、LCA、join 祖先、节点依赖与输出缓存 | ✅ |
| TellNext/TellSelf/TellNode/TellChainNode/TellFlow、默认关系、跳过后续 | ✅ |
| 完成计数、join 汇聚（含旁路/条件/多级/超时/嵌套续流/挂起分支） | ✅ |
| 多实例：同一份定义绑定不同参数（`WithVars`），缺变量时加载报错 | ✅ |
| 宿主状态作用域（`StateScopes`），表达式与脚本按消息实时读取 | ✅ |
| 断点恢复执行、指定起始节点 | ✅ |
| 热更新（整链/单节点）、背压、优雅停机 | ✅ |
| 引擎池、别名、目录加载、回调 | ✅ |
| 组件注册、别名、插件（.NET 程序集）、自定义注册表 | ✅ |
| 动态组件（DSL 定义组件） | ✅ |

## 3. 内置切面 `builtin/aspect`
校验 ✅、调试 ✅、指标 ✅、限流 ✅、降级跳过 ✅、业务日志 ✅、端点 ✅

## 4. 组件
| 分类 | 组件 | 状态 |
|---|---|---|
| action | delay、exec、functions、log、fetchNodeOutput | ✅ |
| filter | exprFilter、fieldFilter、groupFilter、jsFilter、jsSwitch、msgTypeSwitch、switch、inclusive | ✅ |
| transform | exprTransform、jsTransform、metadataTransform、text/template | ✅ |
| common | break、comment、end、fork、for、while、groupAction、join、ref | ✅ |
| flow | flow | ✅ |
| external | cacheGet/Set/Delete、mqttClient、net、restApiCall、ssh、ws | ✅ |
| external | dbClient（SQLite 实测；PostgreSQL 16 实测；MySQL 只测到 DSN 解析与连接失败）、sendEmail（明文 SMTP 实测；TLS 未测） | 🟡 |

## 5. 端点 `endpoint`
rest（含 TLS）、websocket、ws_client、net(tcp/udp)、net_client、mqtt、schedule；动态端点、端点池、路由/处理器、会话注册表与推送 ✅

net 的 unix 域套接字、mqtt 的 TLS 已实现、未测 🟡

## 6. 公共能力
| 功能 | 状态 | 说明 |
|---|---|---|
| Go 兼容 JSON | ✅ | 字段顺序、键排序、omitempty、浮点格式一致 |
| expr-lang 表达式 | ✅ | 自研解释器（.NET 无等价库） |
| Go text/template | ✅ | 自研解释器 |
| JS 引擎 | ✅ | Jint 替代 goja，含超时与池化；编译结果跨引擎共享 |
| 内存/命名空间缓存、AES、文件、工作池、JSON Schema | ✅ | |
| 共享节点池 `node_pool`、`ref://` 引用 | ✅ | 含别名、循环引用检测、热更新后重连 |

## 7. 服务端
以 <https://github.com/rulego/rulego-server> 为蓝本，用 ASP.NET Core 重构并引用本库；前端 `ui/`（Vue）原样复用，仅把接口地址改为同源。✅

功能面：登录/JWT/API Key、规则链 CRUD 与启停、节点调试数据（WebSocket）、运行日志、组件与动态组件、共享节点、
组件/规则链市场、MCP 工具、国际化、多用户工作区、静态资源映射。

> 许可：rulego-server 为改版 Apache 2.0——未经书面授权不得用其源码运营多租户环境；前端 LOGO 与版权信息不得修改。
