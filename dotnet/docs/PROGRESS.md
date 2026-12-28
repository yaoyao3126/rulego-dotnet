# Porting status

## Results
The table was measured on 2026-12-12 unless a row gives another date.

| Suite | Result |
|---|---|
| `RuleGo.Tests` (Linux, Debian 13) | 2026-12-28, with MySQL and PostgreSQL running: 1791 tests, all pass, none skipped |
| `RuleGo.Tests` MySQL cases (Linux) | 2026-12-27: both pass against a local MySQL 8.4.3 server with `RULEGO_TEST_MYSQL=root:…@tcp(127.0.1.1:3306)/test` |
| `RuleGo.Tests` PostgreSQL case (Linux) | 2026-12-27: passes against a local PostgreSQL 17.12 server with `RULEGO_TEST_PG=postgres://postgres:…@127.0.0.1:5432/test?sslmode=disable` |
| `RuleGo.Server.Tests` (Linux) | 2026-12-27: 23 passed |
| `RuleGo.Tests` (Windows 11) | 2026-12-06, not rerun since the suite grew: 485 tests: 480 pass, 5 skipped (MySQL ×2, PostgreSQL: no DSN set; sshd and the `ls`/`sleep` exec test are Linux only and pass there) |
| `RuleGo.Server.Tests` (Windows 11) | 2026-12-06: 18 passed |
| `RuleGo.AI.Tests` (Linux) | 2026-12-27: 76 passed, including the browser tool against a real headless Chromium 156 |

Go baseline on the same machine: root module 892 passed, 2 failed (TestDbClientNode needs MySQL/PostgreSQL;
TestSkipFallbackAspect fails here), 2 skipped.

### Upstream version
The library follows upstream `main` at `b9327a6` (2026-12-24, eight commits after v1.1.0). Brought over on 2026-12-24, on top
of `a8aedb9`:

| Upstream | Change | .NET |
|---|---|---|
| `61b1034`, `c8d414b`, `ec38761` | nested joins no longer complete the chain early or lose a branch; a join waits for a suspended branch | `ContextObserver`, `DefaultRuleContext` |
| `c6eede9` | one definition as several instances with their own vars | `Options.WithVars`, `DslUtil.BindInstanceDef` |
| `b60e5e7` | host state as an expression scope | `Config.RegisterStateScope`, `IStateProvider` |
| `db0fdeb` | restApiCall verifies TLS certificates by default (**existing chains that call a server with a self-signed certificate must now set `insecureSkipVerify`**); sendEmail already did here | `RestApiCallNode` |
| `5110cd5` | compiled scripts are shared between engines | `JsEngine.Prepare` |
| `b9327a6` | delimiter `0x` is rejected (it already was here; test added) | `PacketSplitter` |
| `0308cd9`, `565ff1f` | tests moved; Go 1.18 compatibility | nothing to port |

The new restApiCall default does not reach chains drawn in the UI before: the editor saves every form default with a node, so
those chains hold `insecureSkipVerify: true` and still accept any certificate until it is switched off in them.

### Traceability: every Go test function is accounted for
`python dotnet/tests/coverage/trace.py` walks all 947 `Test*` functions of the Go module at that commit (excluding `server/`
and `examples/`) and writes [`GO-TESTS.md`](GO-TESTS.md): **875 covered** (by replayed recordings and/or a named .NET
test, mapped in `tests/coverage/coverage.json`), **72 not applicable** with a reason each (Go test helpers, `unsafe`,
goroutine/stack internals, Go error classifiers, timing benchmarks, tests Go itself skips), **0 uncovered**.

Every Go test now has its own entry: no file is mapped by a wildcard alone any more. For each Go test the assertions were
compared with the .NET test it names; missing assertions were added (and, where they exposed a gap, the source was
ported: router null guards, `RestEndpoint.GlobalOptions` and `RestartAsync`, `GracefulShutdown` timeout and
`CheckShutdownContext`, `Template.ExecuteFn`, public `Lca.IsAncestor`, `Cast.TryToDuration` for `ulong`, `Fs`/`IFileStorage`,
`Cast.ConvertIntToTime`).

Two techniques cover them:

### 1. Recorded from Go and replayed (`tests/RuleGo.Tests/Golden`)
The Go suite was run in a scratch copy with a recorder added; its inputs and outputs are stored as JSON and replayed
against .NET. The recorders are in `Golden/generator/*.txt`. The recordings were made at `a8aedb9`. At `b9327a6` `golden.json`
was recorded again: only the restApiCall and sendEmail forms differ, and were taken over. So were the values of those two
nodes in `components.json` (generator/inits.go.txt).

| Data | Cases | Source |
|---|---|---|
| `components.json` inits | 353 replayed of 354 recorded node configurations: accept/reject, resulting values | Go `components/**` tests |
| `components.json` runs | 373 replayed of 383 recorded node executions: relation, data, metadata, error or not | Go action, common, filter, flow, transform tests |
| `engine.json` news | 117 chains: load or fail | Go engine, flow, integration, root tests |
| `engine.json` runs | 185 replayed of 188 recorded chain runs: every end event and completion count | same |
| `el.json` | 53 of 63 expressions and templates (file and include cases are not compared), 29 node-reference scans | Go utils/el, utils/dsl, components |
| `golden.json` | expressions, templates, JSON, sample chains, 37 component forms, all endpoint forms | generator/main.go.txt |
| `expr.json` | 300 expressions: result type and value, or "failed" | generator/expr.go.txt |
| `gojson.json` | 152 cases: JSON round-trips, float64/float32 text, time.ParseDuration, time.Time JSON, Unmarshal results and errors | generator/gojson.go.txt |
| `maps.json` | 390 configuration decodes: 15 field types × 26 values, the result or "failed" | generator/maps.go.txt |
| `gotemplate.json` | 237 text/template cases (control flow, variables, constants, parse errors, built-ins, value printing), 32 fmt.Sprintf cases | generator/gotemplate.go.txt |

Comparisons mask what cannot be equal between runs: ids, clocks, random numbers, Go map order, JS engine positions in
error text. Errors are compared as "failed or not", not word for word. Excluded: runs that use Go-only test components,
network nodes, custom aspects, `ls`/`sleep`, and runs started inside another run. 715 recorded contexts of the group
filter stress tests could not be recorded and are covered by `ComponentTests.GroupFilter_ConcurrencyAndTimeout`.

### 2. Ported by hand
| Go | .NET |
|---|---|
| engine: join_branch_semantics, engine, chain, rule_context, pool, registry, business_log, dynamic_node, parser, node, node_output_cache, plugin | `Engine/*Tests.cs` |
| builtin/aspect, builtin/processor | `Engine/AspectTests`, `Engine/IntegrationTests`, `Endpoints/EndpointCoreTests` |
| node_pool, components/base, test/integration | `Engine/SharedResourceTests`, `Engine/IntegrationTests` |
| components/external | `Endpoints/NetworkTests`, `Engine/ComponentTests` |
| endpoint/{rest,websocket,net,mqtt,schedule,impl} | `Endpoints/*Tests.cs` |
| api/types | `Types/TypesTests.cs` |
| utils/* | `Utils/UtilsTests.cs` |

Network tests use real transports: sockets, Kestrel, an in-process MQTT broker, SQLite, an unprivileged local sshd
(skipped when not installed) and a scripted SMTP server.

## Verified beyond the default run
- dbClient against live MySQL 8 (`RULEGO_TEST_MYSQL`) and PostgreSQL 16 (`RULEGO_TEST_PG`); SQLite always runs.
- TLS: HTTPS endpoint, restApiCall with and without certificate checks, sendEmail implicit TLS and STARTTLS with
  certificate checks, MQTT TLS handshake with a CA file (`Endpoints/TransportPathTests`, `RestMoreTests.Tls`); net endpoint
  and node over unix sockets; restApiCall through an authenticating HTTP proxy.
- The reused rulego-server UI (`ui/`, built with `vite build --base=/ui/`) served by the ASP.NET Core server and driven in
  a browser: login with the generated admin password, chain list, create a chain, open the designer canvas, save it
  ("保存成功"); `GET /api/v1/rules` then returns the saved chain; run a chain from the test panel and see its log, with
  `require_auth` on and off. No console errors.

## Not verified
- macOS. Linux and Windows 11 are both verified.
- Performance: no benchmark was ported.

## Not ported
- `utils/reflect`, `utils/runtime`, `utils/str` unsafe conversion, `test/*` helper tests: Go implementation details with no .NET counterpart (forms are covered by `golden.json`). Each is listed with its reason in `GO-TESTS.md`.
- `server/` in this repository (361 tests): the server follows rulego-server instead, as requested. rulego-server has no tests of its own; `RuleGo.Server.Tests` covers the ASP.NET Core port.
- The separate extension repositories (Redis, Kafka, NATS, ...), except AI: see below. The Go `examples/` are ported to
  `examples/` (see its README).

## Bugs found by the replay and integration tests, now fixed
- `TellNext` without relation types never completed.
- groupAction's list form merged branch metadata; Go does not.
- Hop budget error text order.
- A ws or http endpoint published its inner connection under its own id, breaking `ref://` push to a ws endpoint.
- Two chains sharing one HTTP server lost routes when their router ids were equal.
- A response status set after the body overrode the first one.
- Many messages at once stalled a node whose connection was not open yet (`net`, `ws`, `mqttClient`, `dbClient`): each held a
  pool thread waiting for the connection, and the connect had none left to finish on. 200 messages to a new `net` or `ws` node
  got no answer within 30 s. The same happened through `ref://`, and in `net` after the server dropped the connection, when
  every message also dialled on its own. Messages now wait without a thread and share one connect (`SharedNode.GetAsync`,
  `ReopenAsync`). A shared node of your own that connects asynchronously should use `SharedNode.InitAsyncOpen` and implement
  `ISharedNode.GetInstanceAsync`; the blocking `GetInstance` is for code that is not on a message's path.
- Destroying a node while it connects waited for the connect to end, up to its timeout. It now cancels it, and waiting
  messages fail at once.
- ssh: a command that lost its connection closed the current one, even if another message had already reopened it.
- dbClient sent metadata values to PostgreSQL as typed text, so integer columns rejected them.
- restApiCall picked up the machine's proxy variables without being asked to.
- Windows: `exec` with shell built-ins, server log file locked against readers, a race between DynamicEndpoint destroy and
  its start retry, and HTTPS/MQTT client certificates loaded from PEM (SChannel needs them re-imported as PKCS#12).
- The ws client had no custom heartbeat callback (Go's `OnHeartbeat`); added.
- The ssh node never used `password` as the passphrase of an encrypted private key; it now does, as Go's parseSigner.
- `GracefulShutdown` gained the two-phase `GracefulStopAsync` (block new work, wait, then cancel and stop).

## Known difference found while porting
- The net splitters drop a trailing partial packet at end of stream; Go returns it together with the EOF error, and its
  read loop then disconnects without dispatching it, so the observable endpoint behaviour is the same.
- Go's `TestSwitchWithInternalJoin` / `TestInclusiveWithInternalJoin` / `TestDoubleNestedJoin` wire fork outputs with
  relation `default`, which no node emits, so in Go those chains end at the fork. .NET behaves the same; the port also
  runs the intended `Success` wiring to check nested joins.

## Deliberate differences from Go
- `INode.OnMsgAsync` / async Around aspects replace blocking goroutines.
- Chain id is stable across reload (Go adopts the new DSL's id mid-reload).
- Builtin MetricsAspect is per engine (Go shares one instance across all engines).
- `for` mode 3 (fire-and-forget) does not cancel its children when the node returns.
- A node that emits an empty relation list ends its branch (Go leaves the message hanging for a non-nil empty slice).
- `dataType == 'JSON'` in expressions is true for JSON messages (always false in Go).
- Plugins are .NET assemblies instead of Go `.so`.
- Line and delimiter packets respect `maxPacketSize` (unbounded in Go).
- SQL placeholders inside quoted text are left alone; values are always bound parameters.
- sendEmail upgrades to STARTTLS when offered and refuses to send a password over plain text except to this machine.
  Certificate checks are turned off in one place only, `Tls.ServerCertificateCheck`.
- When a node throws after it has passed its message on, the chain completes after the failure is reported; in Go the
  completion callback can come first.
- `WithVars`: a reload that fails keeps the running definition and its vars. Go restores the vars only when one is missing,
  not when the new chain does not build.
- State scopes: `RegisterStateScope` throws for an unusable name (Go's `NewConfig` drops the error), and a reload checks the
  names too, not only the first load. Scripts get a copy of a scope, so they cannot change the host's snapshot. A component
  run without a chain (an endpoint's `component:` route, the server's MCP tools) resolves scopes from its message; in Go its
  scripts resolve them from an empty one.
- JS and Go-template errors differ in wording.
- A function registered with `RegisterUdf`, or a method of a registered object (`tool.Set(msg)`), gets a copy of a script's
  map, list or bytes, and its changes are copied back when it returns or throws. Go shares the message's own data and copies
  objects the script made itself, so there a change to such an object is lost; here it shows.
- A script must call a registered object's method with as many arguments as it takes. Go fills in missing ones with zero
  values and ignores extra ones.
- A script that calls itself without end fails with `RangeError: Maximum call stack size exceeded`, which the script can catch. Go
  lets its stack grow until the script times out. How deep a script may go depends on the thread's stack: about 4,000 plain calls
  or 1,700 through a registered object with 8 MB (Linux), about 700 and 300 with 1.5 MB (Windows, macOS, Alpine).
- Configuration decoding reports an integer that does not fit its field (300 into a byte, -1 into an unsigned) as an
  error; Go's mapstructure wraps it silently. Durations decoded from numbers keep TimeSpan's 100ns resolution.
- Go `fmt` hex and binary float forms (`%x`, `%b` of a float) and Go-syntax `%#v` are not supported in templates.

## AI module (`src/RuleGo.AI`, from rulego-components-ai)
Ported feature for feature from github.com/rulego/rulego-components-ai. It follows upstream `main` at `b5b30ae` (2026-12-21),
seven commits after v1.0.0. `AiComponents.Register()` registers everything:
- nodes `ai/llm`, `ai/createImage`, `ai/intent`, `ai/localIntent`, `ai/jev`, `ai/jevFilter`, `ai/agent` (ReAct agent),
  `ai/mcpClient`;
- tools `read`, `write`, `edit`, `glob`, `grep`, `bash`, `skill`, `mcp_tool`, `browser_use`, and rule chains as tools;
- agent aspects, sessions and the doom-loop detector;
- the MCP client (streamable HTTP and stdio) and the `endpoint/mcpServer` endpoint (mcp-go's SSE transport);
- the `openaiStreamingResponse` out processor.

Brought over on 2026-12-26, on top of `ea05ea6`:

| Upstream | Change | .NET |
|---|---|---|
| `420f431` | images in a user message always go to the model, whatever its name; `ai/agent` sends the images of its `images` setting with the last user message | `AgentInputs` |
| `c09685a` | the `visionModel` setting is gone (**a chain that has it still loads, without effect**); a model that refuses a tool's image gets the request again without it and no tool images for 30 minutes | `ChatRouter`, `ImageRejections` |
| `b5b30ae` | Go 1.26 and dependency versions; the changes in eino 0.9.24 touch nothing that was ported | nothing to port |

A model that cannot read images now answers a user's image with its provider's error. Before, the image was left out without
a word, also for models that can read it but whose name contains a text-only one (`glm-5v-turbo` contains `glm-5`).

`RuleGo.AI.Tests` drives each part end to end against local fakes: an OpenAI-compatible server (chat, streaming,
tool calls), an embeddings server, a System One server, streamable-HTTP and stdio MCP servers, an MCP client over SSE
against the endpoint, and a real headless Chromium for `browser_use`.

Traceability: the Go module's 735 `Test*` functions live in another repository, which `trace.py` does not walk, so
they are not in `coverage.json`, and no wildcard was added to stand in for them. The .NET tests cover behaviour, not each
Go test one by one.

Deliberate differences from the Go module:
- Local and downloaded images go to the model as they are; Go scales them down to 1024px and re-encodes them, which
  needs an image codec .NET does not ship.
- A refused tool image is handled per endpoint, as in Go's `agent/lite`: the same endpoint gets the request again, without a
  failover or a cooldown, and the model that ran there is remembered. Go's `ai/agent` remembers none when a failover endpoint
  has another model, because it cannot tell which one answered.
- Tool results loaded from a session's history lose their `[图片引用:img-N]` lines. The numbers start again in every run, so in
  Go an old line can show the model an image of the new run.
- The doom-loop detector fingerprints tool calls with SHA-256 (Go: SHA-1); only equality is compared.
- User-supplied regular expressions in edit and read search, and in grep when ripgrep is not installed, run on .NET
  `Regex` instead of Go RE2: RE2 patterns work, and backtracking constructs that RE2 rejects are accepted too.
- `browser_use`'s optional search backend for `web_search` is an `IWebSearch` (`BrowserUseConfig.SearchTool`); Go takes an
  eino DuckDuckGo client (`DDGSearchTool`), which is not bundled here. Without one, both open the search engine's
  results page.
- Browser navigation and element waits are bounded by the tool timeout (chromedp's waits are bounded only by the context).
- On a loaded page without a link, button or input, `browser_use` answers `(none)` after 3 seconds. Go waits for one until the
  tool timeout (30 seconds by default) and then fails the action.
- `ai/mcpClient` connects on its first message if it was not started (Go connects only in `Start`).
- `endpoint/mcpServer` always adds itself to the server pool after start; an invalid `inputSchema` fails in `AddRouter`
  instead of on the first `tools/list`.
- Truncation of tool output and logged text never splits a UTF-8 character.
- `agent/lite` (the experimental lightweight agent) is not ported.

Environment note: where the D-Bus session has no secret service (headless Linux servers), Chromium waits D-Bus's 25s
timeout on its keyring before the first navigation. Go's tool passes no flag for this either; set
`chromiumFlags: {"password-store": "basic"}`, as the tests do.

The server leaves the AI components out unless built with `-p:WithAi=true` (Go: `go build -tags with_ai`). Such a build
was driven from the UI against DeepSeek: `ai/llm`, `ai/intent` (three branches) and `ai/agent` with `browser_use`.

## Server: security changes relative to rulego-server
Unknown user with empty password no longer logs in; JWT secret and API keys are generated into `{data_dir}/secrets.json`
instead of hard coded; management API is same-origin unless `cors_allow_origins` is set; ids are validated against path
traversal; an empty chain id no longer deletes all run logs; the UI no longer points at a third-party address.

Kept from upstream: `require_auth = false` by default, so an anonymous caller acts as `default_username`. The server
warns at start when that is combined with a non-loopback address. Set `require_auth = true` before exposing it.

## UI: bug fixes relative to rulego-server
- A select field in the node form only falls back to its first option when it has no value. Upstream replaced any value
  that is not one of the options (a typed-in model or address, `${global.x}`, a sub-chain id, the list of a multiple
  select); the next edit of that node then saved the loss.
- The test panel waits for `execute` without a time limit. Upstream gave up after 5 s, which made the server cancel the
  chain. It also reports a request that got no response, or a body that is not JSON, instead of failing on the missing one.
- The lists of nodes (`groupAction`, `groupFilter`, `for`, `ref`) and of sub-chains (`flow`) to choose from are filled.
  Upstream's `loadData` functions were never called and could not have been: LogicFlow copies node properties through
  JSON. A field now names its loader (`optionsFrom`, loaders in `app-design.vue`). The sub-chain list has every enabled
  chain but the open one, not only `root: false` ones, because this UI creates every chain as a root chain.

## Build and test
    export RULEGO_ARTIFACTS=$HOME/rulego-artifacts DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
    dotnet build dotnet/RuleGo.slnx
    dotnet $RULEGO_ARTIFACTS/bin/RuleGo.Tests/debug/RuleGo.Tests.dll
    dotnet $RULEGO_ARTIFACTS/bin/RuleGo.Server.Tests/debug/RuleGo.Server.Tests.dll
    dotnet $RULEGO_ARTIFACTS/bin/RuleGo.AI.Tests/debug/RuleGo.AI.Tests.dll

The test projects use the Microsoft.Testing.Platform runner, so `dotnet test` also works and the test executables take
its options (`--filter-method`, `--coverage`, ...; `--help` lists them).

## Code quality gates
    bash dotnet/tools/metrics.sh            # tests with coverage, then every function at CRAP >= 10
    bash dotnet/tools/metrics.sh --all      # every function

`tools/crap.cs` is the C# counterpart of unclebob/crapper (which has no C# support): cyclomatic complexity from the
source (Roslyn), line coverage merged from both suites' Cobertura reports, CRAP = CC² × (1 − cov)³ + CC. The goal is no
function at CRAP ≥ 10; `--gate` exits non-zero while any remains. Progress is in [REFACTOR-LOG.md](REFACTOR-LOG.md).
