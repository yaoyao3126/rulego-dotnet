# Glossary

The words this port uses, what each means here, and where it lives. Terms follow RuleGo (Go) so that the two code
bases can be read side by side; where .NET differs, the entry says so.

## Messages and flow

| Term | Meaning | Code |
|---|---|---|
| **Rule message** (msg) | What flows through a chain: an id, a timestamp, a *message type* (`msgType`, free text such as `TELEMETRY`), the *data* (text or bytes) with its *data type* (`JSON`, `TEXT`, `BINARY`), and *metadata*. | `Types/RuleMsg` |
| **Metadata** | String-to-string pairs that travel with a message; nodes read and write them (`${metadata.key}`). Copy-on-write. | `Types/Metadata` |
| **Relation** (relation type) | The label on a connection between nodes, chosen by the node that finishes: `Success`, `Failure`, `True`, `False`, or any custom word (a switch's case). | `RelationTypes` |
| **Tell** | How a node hands its message on: `TellSuccess`, `TellFailure`, `TellNext(relation)`, `TellNode` (a specific node), `TellSelf` (to itself, after a delay). | `IRuleContext` |
| **Fork / join** | A fork sends one message down every outgoing connection; a join waits for the branches that lead to it and merges their messages. | `ForkNode`, `JoinNode` |
| **Suspend** | A node ends its branch to wait for something outside; a later run resumes it. A join behind it keeps waiting. | `DoOnEnd`, `RelationTypes.Suspend` |
| **End** | Where a branch of a run stops. An *end node* marks it explicitly; otherwise a node with no matching connection ends its branch. A run is *completed* when every branch has ended. | `Keys.NodeTypeEnd`, `OnEnd`, `OnAllNodeCompleted` |
| **Run snapshot** | The record of one run: each node's input, output, relation and error, in order. Kept by the server as the run log. | `RuleChainRunSnapshot`, `RunLogStore` |

## Chains and nodes

| Term | Meaning | Code |
|---|---|---|
| **Rule chain** | A graph of nodes and connections, defined in JSON (the *DSL*). A *root* chain receives messages from outside; others are called as *sub-chains*. | `Types/RuleChain`, `Engine/RuleChainCtx` |
| **DSL** | The JSON form of a chain: `ruleChain` (id, name, root, configuration with `vars`/`secrets`) and `metadata` (nodes, connections, endpoints). Field order and spelling follow Go's JSON. | `Types/Dsl` |
| **Rule node** (node, component) | One step in a chain, of a registered *type* (`jsFilter`, `restApiCall`, ...). Built from its *configuration*, then receives messages through `OnMsg`. | `INode`, `NodeBase`, `Components/*` |
| **Node context** | A node bound to its chain: its definition, its aspects and its place in the graph. | `Engine/RuleNodeCtx` |
| **Rule context** | The handle a node gets for one message: tells, the run's callbacks, shared data, cancellation. One per hop. | `Engine/DefaultRuleContext` |
| **Component registry** | Type name → node or endpoint factory. Plugins add to it. | `IComponentRegistry` |
| **Component form** | The description the visual editor shows for a type: label, category, fields (from the configuration class's `[Field]` attributes), relations, and for endpoints the *router form*. | `ComponentForm`, `Utils/Forms` |
| **Vars / secrets / global** | Values a node's configuration can refer to: `${vars.x}` from the chain, `${secrets.x}` (stored encrypted, decrypted at load), `${global.x}` from engine properties. | `RuleChainCtx.LoadVariables` |
| **State scope** | A name the host adds to every expression and script, such as `snap.x`, read from the host's own state for each message. | `Config.StateScopes`, `IStateProvider` |
| **Loop target** (`do`) | Where a `for` or `while` body runs: a node of this chain, or `chain:id`. | `LoopTarget` |

## Engines

| Term | Meaning | Code |
|---|---|---|
| **Rule engine** | One running chain: admits messages (`OnMsg`), runs them on the worker pool, reloads its definition in place. | `Engine/RuleEngine` |
| **Instance** | An engine bound to vars of its own, so one definition can run several times side by side. It is found by engine id only, and a `${vars.x}` without a value fails its load. | `Options.WithVars`, `IInstanceVars` |
| **Engine pool** | Engines by chain id; sub-chain calls look their target up here. | `RuleEnginePool` |
| **Config** | Engine-wide settings: worker pool, parser, registry, logger, cache, locker, properties, callbacks. | `Types/Config` |
| **Aspect** | Cross-cutting behaviour woven around nodes or chains: *before/after/around* a node, at chain *start/end/completed*, on create/reload/destroy. A *point cut* decides where it applies. Built-ins: debug, metrics, validation, limiter, skip-fallback, business log, endpoint. | `IAspect` and sub-interfaces, `Aspects/*` |
| **Business log** | An aspect that turns a node's `logConfig` templates into log events (phase `in`/`out`, chain `end`) and can forward them to a handler chain. | `BusinessLogAspect` |
| **Active guard** | Leader election over a *locker*: one instance holds a lease and renews it; losing it demotes the holder, and another instance is promoted. | `ActiveGuard`, `ILocker` |

## Shared resources

| Term | Meaning | Code |
|---|---|---|
| **Shared node** | A node whose connection (MQTT client, database, socket...) is kept in the *node pool* and used by many chains. | `ISharedNode`, `SharedNode<T>`, `NodePool` |
| **`ref://`** | A server setting that points at a shared resource instead of an address, e.g. `ref://mqtt1`. The node becomes a *borrower*; the resource's owner (a pool entry, an endpoint, or a node of the same chain) connects and reconnects. | `Keys.RefPrefix`, `IBorrower` |
| **Endpoint push** | A borrower of an endpoint (net, WebSocket) sends to that endpoint's connected *sessions* chosen by a *target* (IP, device id, `*`). | `EndpointPush`, `TargetResolver` |
| **Session** | One connected peer of a server endpoint, keyed first by its address and then, once a *session key* resolves (from the message or the raw packet), by that key. Idle sessions expire after the session TTL. | `Endpoints/Sessions` |

## Endpoints

| Term | Meaning | Code |
|---|---|---|
| **Endpoint** | A message source or sink outside the chain: REST, WebSocket (server and client), MQTT, TCP/UDP (net server and client), schedule (cron). Defined in the DSL or in code. | `IEndpoint`, `Endpoints/*` |
| **Router** | One route of an endpoint: *from* (a path, topic, pattern or cron spec, with *processors*) and *to* (a chain or node, with processors; optionally *wait* for the result). | `Router` |
| **Exchange** | One request/response through a router: an *in* message and an *out* message. | `Exchange` |
| **Processor / interceptor** | A step on an exchange: processors belong to a router's from/to; interceptors run for every router of an endpoint. Returning false stops the exchange. | `Process`, `Processors` |
| **Dynamic endpoint** | An endpoint built from its DSL definition, able to apply router changes without restarting, and to retry its start in the background. | `DynamicEndpoint` |
| **Packet splitter** | How a TCP stream is cut into messages: per line, fixed size, delimiter, or length prefix. | `PacketSplitter` |

## Expressions and templates

| Term | Meaning | Code |
|---|---|---|
| **Template** | A string with `${...}` placeholders over `msg`, `metadata`, `vars`, `global`... A *mixed* template interleaves text and expressions; an *expression template* is one expression. | `Utils/Template` |
| **expr** | The expression language of filters, switches and `${...}`, a port of Go's expr-lang: lexer, operators, runtime and built-in functions. | `Utils/Expr*` |
| **Go template** | `text/template` as used by the template node. | `Utils/GoTemplate*` |
| **Go oracle** (golden tests) | Go programs, run with the Go toolchain, that record what the original library does for a set of inputs; the .NET tests replay those cases. Generators are kept under `tests/RuleGo.Tests/Golden/generator`. | `tests/RuleGo.Tests/Golden` |

## Server

| Term | Meaning | Code |
|---|---|---|
| **Workspace** | One user's chains, engines, shared nodes, components and run logs, under the server's data directory. | `RuleGo.Server/Workspace` |
| **Marketplace** | A remote server whose shared chains and components can be listed and installed. | `Api.MarketUrl` |
| **MCP toolset** | The server's Model Context Protocol face: components, chains and chain-management operations offered as tools over JSON-RPC (SSE or streamable HTTP). | `McpToolset` |

## Quality tooling

| Term | Meaning | Code |
|---|---|---|
| **CRAP** | CC² × (1 − coverage)³ + CC per function; every function is kept under 10. | `tools/crap.cs`, `tools/metrics.sh` |
| **Dryer** | Near-duplicate functions by normalized-token similarity; pairs at 0.8 or more are reviewed. | `tools/dryer.cs` |
| **Refactor log** | What changed, why, and how it was proved, one entry per step. | `docs/REFACTOR-LOG.md` |
