# Refactoring log

Work toward the ub-mode gates (unclebob/ub-mode): every function under CRAP 10, no near-duplicate code, no surviving
mutants, behaviour pinned by tests before structure changes. One entry per commit: what, why, how it was proved.

| Gate | Tool | Start (2026-12-09) |
|---|---|---|
| CRAP < 10 | `tools/metrics.sh` (crap.cs) | 133 of 2756 functions at ≥ 10, max 756 (`GoTemplate.Printf`, untested) |
| Coverage | Microsoft.Testing.Extensions.CodeCoverage | RuleGo 89.8% lines, 74.4% branches |

## Log

### 1. Measure first
- **What:** test projects switched to the Microsoft.Testing.Platform runner and given the code-coverage extension;
  `tools/crap.cs` (Roslyn complexity + merged Cobertura coverage) and `tools/metrics.sh`.
- **Why:** unclebob/crapper, dryer and mutator support Clojure, Java, Go, TypeScript, Rust, Python and Swift, not C#.
  Without a number there is no gate.
- **Proof:** both suites pass under the new runner (485: 0 failed, 3 skipped; 18 passed); the report names
  `GoTemplate.Printf` at 0% coverage, and no test or golden case uses `printf`, so the measurement is honest.

### 2. sendEmail verifies TLS certificates (CA5359)
- **What:** `Tls.ServerCertificateCheck(insecureSkipVerify)` is the only place certificate checks can be turned off;
  sendEmail gains `insecureSkipVerify` and verifies by default with `enableTls`.
- **Why:** the analyzer found sendEmail accepting any certificate whenever TLS was on (copied from Go), which exposes
  the SMTP password to a man in the middle. Breaking for servers with invalid certificates; listed in PROGRESS.md.
- **Proof:** test rewritten first, failed on the old code (Success instead of Failure), passes after; golden forms
  record the extra field as deliberate.

### 3. Disposable endpoints (CA1001)
- **What:** `EndpointBase`, `DynamicEndpoint`, `SessionRegistry` implement `IDisposable` (Dispose = Destroy /
  StopSweeping, repeatable); background loops own and dispose their token sources.
- **Why:** resource owners without `Dispose` cannot be used with `using`; the loops leaked token sources.
- **Proof:** three tests written first (did not compile), pass after; 177 endpoint tests pass on that commit alone.

### 4. Recommended analyzers, warnings as errors
- **What:** `AnalysisLevel=latest-recommended`, `TreatWarningsAsErrors`, `.editorconfig`; `NoWarn` removed. Every
  warning fixed (parameter names match interfaces, protected fields became properties, cached `SearchValues`, an
  unchecked `TryParse` made explicit, `Page.Of` moved off the generic type, test nullability via `Assert.IsType` /
  `Assert.NotNull`, blocking waits awaited, cancellation tokens passed). Rules off, each with its reason in
  `.editorconfig`: CA1716 (VB keyword clashes; the API keeps Go's names), and in tests only CA1707, CA1861, CA1859.
- **Why:** "do not silence the compiler"; before, 174 test warnings were ignored and CA2012 was suppressed.
- **Proof:** 0 warnings, 0 errors; RuleGo.Tests 488 (0 failed, 3 skipped), RuleGo.Server.Tests 18.

### 5. Examples and tools under the same gate
- **What:** records and partial classes in the examples and `tools/crap.cs` sealed (CA1852); CA1707 off for
  `examples/**` only, whose file-based apps keep snake_case names.
- **Why:** the gate covered the solution but not the code beside it; a gate with holes stops being one.
- **Proof:** every example, `my_plugin` and `tools/crap.cs` build with 0 warnings.

### 6. Go fmt and the template built-ins, pinned by Go
- **What:** `GoFmt` (Sprint, Sprintln, Sprintf, V, TypeName) replaces the hand-rolled `GoTemplate.Printf` and
  `GoFormat.V`/`G`; `GoTemplateBuiltins` holds the text/template functions as a table instead of `Call`'s switch.
  New oracle `Golden/gotemplate.json` from `generator/gotemplate.go.txt`: 146 template cases and 32 direct Sprintf
  cases over typed values.
- **Why:** the oracle, written first, failed 56 of 146 cases. Bugs fixed, all Go-compat:
  floats printed with JSON's 1e21 threshold instead of `%v`'s (1e6 is `1e+06`, also in expr `string()`); `print`
  never spaced non-string operands; `html` missed `"`, `js` escaped by .NET rules, both took only the first argument;
  `len`/`index`/`slice` of strings counted characters, not UTF-8 bytes; `slice x 2 1` and comparisons of
  different kinds (`eq 1 "a"`, `lt 1.5 1`) succeeded; `not 1 2` was accepted; printf lacked `%T %e %g %o %b %c %U
  %O`, `+ # space` flags, `*` and `[n]`, sign-aware zero padding, `%.Ns`, and Go's `%!verb(type=value)`, MISSING,
  EXTRA, BADINDEX, BADWIDTH, BADPREC forms; `"%5"` threw. Not supported, documented: `%x`/`%b` of floats, `%#v`.
- **Proof:** 178 of 178 oracle cases pass; RuleGo.Tests 666 (0 failed, 3 skipped), Server 18. CRAP: `Printf` (756)
  and `Call` gone; no function in `GoFmt.cs` or `GoTemplateBuiltins.cs` at ≥ 10 (type dispatch split by family,
  escape tables instead of switch arms); 127 functions at ≥ 10, down from 136.

### 7. GoTemplate redesigned: typed syntax, lexer, parser, executor
- **What:** `GoTemplateParser.cs` holds the syntax as records (one per node and operand kind, where operands were a
  string `Kind` plus optional fields), `TemplateLexer`, `TemplateParser` (keyword table), `PipeReader` and
  `GoNumber`; `GoTemplate` only executes. `{{break}}`/`{{continue}}` return a `Flow` value instead of throwing an
  exception through the tree.
- **Why:** pinned first with 91 more Go cases (control flow, scopes, pipelines, constants, trim markers, parse
  errors): 8 failed. Fixed: `{{break}}` outside range, hex/octal/binary/underscore/char constants (`0x10`, `1_000`,
  `'a'`), `{{and}}` without arguments, `{{nil}}` as a command, a field of a present nil (`.nil.x` fails while
  `.missing.x` has no value), two declarations outside range. Also now errors as Go does: `{{1 | 2}}`, a range or
  else without `{{end}}`, a second `{{else}}`.
- **Proof:** 269 of 269 oracle cases; RuleGo.Tests 757 (0 failed, 3 skipped), Server 18; no function in the
  template files at CRAP ≥ 10 (was 10, worst `ReadOperand` 47); 118 at ≥ 10 in all.

### 8. Configuration decoding pinned by mapstructure, split per target kind
- **What:** `Maps.Convert` (CC 81, CRAP 334) became a dispatch on the target type over one converter per kind
  (text, bool, duration, number, enum, map, list, object), sharing a `Conversion` value and a number-type set.
- **Why:** pinned first with a Go oracle, `Golden/maps.json` from `generator/maps.go.txt`: RuleGo's `Map2Struct`
  decoding 26 typed values into 15 field types. 22 of 390 differed. Five were the mirror's mistakes (Go's int is
  64-bit; float32 compares by its shortest form). Fixed to Go: an empty list is not a string, `""` into a list is
  `[""]`/`[0]` rather than empty, a bool decodes into a duration. Kept, now documented: integer overflow is an error
  where Go wraps, and TimeSpan's 100ns resolution.
- **Proof:** 390 of 390 (8 asserting the deliberate overflow error); RuleGo.Tests 1147 (0 failed, 3 skipped),
  Server 18. No function in `Maps.cs` at CRAP ≥ 7; 115 at ≥ 10 in all.

### 9. Expressions pinned by expr-lang
- **What:** `Golden/expr.json` from `generator/expr.go.txt`: 265 expressions run by expr-lang v1.17.8 the way RuleGo's
  el package runs them (literals and lexing, arithmetic, comparison, strings, membership, ranges, slices, members,
  nil handling, let, if, predicates, built-ins, time). Fixed what it found: `-n`, `3 - - 2` and `abs(-2)` returned
  floats (a C# conditional of long and double is double); strings index to a byte and slice by bytes; indexing a
  string literal and members of `nil` are compile errors; `min([])`/`max([])` are nil instead of an unhandled .NET
  exception; `1 < 2 < 3` chains.
- **Why:** Expr.cs holds 19 functions at CRAP ≥ 10; the structure changes next, so the behaviour is pinned first.
- **Proof:** 265 of 265, stable over repeated runs (`keys` is sorted in the case, as Go's map order is random);
  RuleGo.Tests 1412 (0 failed, 3 skipped), Server 18.

### 10. Expressions split by responsibility
- **What:** Expr.cs (932 lines, 19 functions at CRAP ≥ 10, worst `MakeBinary` CC 90) became `ExprLexer` (tokens;
  escapes and numbers in small readers), `ExprParser` in Expr.cs (grammar only; `BinaryChain`/`NextOperator`,
  `Primary` split into literals, pointers, identifiers; `Postfix` into member, field, method), `ExprOperators`
  (each binary operator with its static type check and evaluator, in a table), `ExprRuntime` (arithmetic,
  comparison, equality, membership and member access as small functions) and `ExprBuiltins` (built-ins grouped by
  theme with branching bodies named; predicates and time methods as tables over a `PredicateRun`).
- **Why:** one decision in one place: adding an operator or built-in is a table entry, and its type rule sits next
  to its evaluator.
- **Proof:** oracle grown to 300 cases for the uncovered paths, which found four more differences, now fixed:
  `get` only forgives positions out of range (a nil source or wrong key type fails), `replace` with an empty
  pattern inserts between runes, `type(now())` is `time.Time`. A unit test pins maps of other CLR types.
  RuleGo.Tests 1448 (0 failed, 3 skipped), Server 18. No function in the Expr files at CRAP ≥ 10; 96 at ≥ 10 in
  all, max 59.6 (was 756 at the start). `ActiveGuard_ElectsOneLeader…` failed once under full-suite load and
  passed alone three times: a timing flake, logged to investigate.

### 11. GoJson split into reader, writer, binder, strconv and time
- **What:** GoJson.cs (11 functions at CRAP ≥ 10; `Write` CC 52, `Bind` CC 42) became `GoJson` (facade and
  reader), `GoJsonWriter` (scalar writers in a table by exact type; maps, lists and structs share one `Container`),
  `GoJsonBinder` (a binder per kind, chosen once; a `BindPath` tracks where a value sits), `GoStrconv` (float digits,
  now shared with `GoFmt`, which lost its private copy), `GoTime` (its own file, `time.ParseDuration` ported step for
  step in integer nanoseconds) and `JsonProps`/`GoTypes`.
- **Why:** the writer and binder each decided every type in one long chain; the float digit code existed twice.
- **Proof:** a new oracle, `gojson.json` (152 cases from Go 1.27's encoding/json and time), pinned first. It found:
  binding errors without Go's wording (paths such as `T.l.0`, "Go value" at the top, the number for out-of-range
  values, Go type names such as `map[string]int`); `time.ParseDuration` errors always "invalid duration" (Go also has
  "missing unit" and "unknown unit"), and an overflow it accepted; float32 near 1e-6 judged at float64 precision;
  `null` into a struct gave null, not a zero struct. All fixed. The duration error text now reaches config decoding
  and `@every` schedules unchanged. Enum binding (.NET only) pinned by a unit test. RuleGo.Tests 1605, Server 18,
  0 failed; no GoJson/GoTime function at CRAP ≥ 10; 85 at ≥ 10 in all, max 34.1.

### 12. Request parameters: one lookup for REST and WebSocket
- **What:** `RequestParams.Get` is Go's rule (path argument when non-empty, else `Request.FormValue`: url-encoded
  body, then query, first value), used by `RestRequestMessage` and `WsRequest`. `WsRequest` had a nullable
  `HttpContext` meaning "client frame"; it is now two types over a shared `WsFrameMessage`: `WsRequest` (server,
  request required) and `WsClientRequest` (parameters from metadata, like Go's `WsClientRequestMessage`).
- **Why:** the same decision was written twice, differently; a null request was a hidden mode.
- **Proof:** `RequestParamTests` (11 cases) pinned first; it found the WebSocket server joining repeated query
  values ("a,b") where Go takes the first. Fixed. Both suites green.

### 13. Message text, JS transform result, loop and group nodes
- **What:** `Str.ToStringOrThrow` uses a table by exact type (CC 22 → 5). `JsTransformNode` names its steps
  (`SetData`, `ToBytes`, `ToByte`). `ForNode.OnMsgAsync` (CC 24) became `Source`, `Items`, `Expose`, `StepAsync`,
  `StartAsync`, `Finish`; `WhileNode` got its `Finish`; both use `LoopTarget.Merged`. `GroupActionNode`'s shared
  counters, slots and result moved into a `GroupRun` that owns the lock, so the concurrent callbacks have one writer.
- **Why:** long methods mixing iteration, mode handling and output; state shared by closures with no owner.
- **Proof:** `JsTransformResultTests` (7) pinned the array result against js_transform_node.go first; it found
  `[-1,'a']` turned into text where Go fails at index 0 (Go checks elements in order). Fixed. The loop and group
  nodes are pinned by the component replays and engine tests. RuleGo.Tests 1623, Server 18, 0 failed; 78 functions
  at CRAP ≥ 10, max 22.

### 14. Database client: drivers and DSN keywords as tables, statement steps named
- **What:** `Database` picks drivers from a table (`OpenMySql`, `OpenPostgres`, `SqliteConnectionString`); TLS and
  SSL modes and Postgres DSN keywords are tables; the URL form is `FromPostgresUrl`. `DbClientNode.Init` became
  `PrepareStatement` and `Connect`; `Expand` became a `SqlExpander` (`Step`, `Quoted`, `Placeholder`, `Bind`);
  `OnMsgAsync` lost parameter binding (`Parameter`), execution (`RunAsync`) and row reading (`Row`, `Column`).
- **Why:** seven functions at CRAP 11–22 in one file, each a long switch or loop doing several jobs.
- **Proof:** covered at 97–100% by the existing SQLite, DSN and placeholder tests, unchanged and green; no function
  in the file at CRAP ≥ 10. RuleGo.Tests 1623, Server 18.

### 15. Engine dispatch: routes, admission and lifecycle steps named
- **What:** `DefaultRuleContext.TellOrElse` (CC 22) became `Routes` (after-advice per relation, default-relation
  fallback via `Targets`), the child count, and `Dispatch` with `RunsInline`. `RuleEngine.Process` (CC 20) became
  `RejectUninitialized`, `AdmitAsync` (shutdown and reload gate), `Start` and the `WrapEnd`/`WrapCompleted` hooks;
  `ReloadLocked` split into `ReloadRunning` and `Load`; the run snapshot's output recording is `RecordOut`.
- **Why:** the engine's hot path read as one block of interleaved concerns; each step now has a name and a reason.
- **Proof:** `CallbackFuncTests` pins the previously untested `GetCallbackFunc` (set by option, read back by name,
  null for unknown, as in test_rule_context_test.go). Engine, branch/join and replay tests unchanged and green:
  RuleGo.Tests 1624, Server 18.

### 16. JavaScript engine: conversions by kind; integral numbers really are int64
- **What:** `ToJs` became scalars plus `Composite` (bytes, maps through one `Object` builder, lists); `FromJs`
  switches on the JS type, with `FromObject`, `Bytes` and `Properties` for objects; VM setup's user-function loop
  is `LoadUdf`.
- **Why:** two 20-arm conversions and a setup loop with nested branches.
- **Proof:** splitting exposed a bug the old shape hid: `d == Math.Truncate(d) ? (long)d : d` is a `double`
  expression, so integral JS numbers came back as float64, not int64 as the comment (and goja) said. The analyzer
  then suggested narrowing the return to `double`, which would have restored the bug; the int64 choice now sits in
  its own switch arm instead. `JsValueTests` (5) pins it. RuleGo.Tests 1629, Server 18. One test failed once under
  coverage load and passed on rerun (the known timing flake).

### 17. Server API: routes grouped by area; marketplace, run and auth steps named
- **What:** `MapRuleGoApi` maps through `MapLogin`, the `InWorkspace` filter, `MapLogs`, `MapLocales` and
  `MapSharedNodes`; the marketplace URL is `MarketUrl`; `Run` became `RequestMetadata`, `RunOptions` and
  `RunAndWaitAsync`; authentication reads its header in `AuthorizationHeader` and validates JWTs in `JwtUsername`.
- **Why:** one registration method held every area's routes; the run endpoint built metadata, options and the wait
  in one body; `Market` (CRAP 20) was never exercised by a test.
- **Proof:** `MarketplaceTests` pins the proxy first, with a second server process as the marketplace (search and
  root filter passed on, results returned) and an unreachable one (error, not 200). Server tests 20, RuleGo.Tests
  1629, 0 failed; no Api.cs function at CRAP ≥ 10; 59 at ≥ 10 overall.

### 18. REST call, cache get and cron: steps named
- **What:** `RestApiCallNode.OnMsgAsync` (CC 20) became `BuildRequest`, `IsRequestFailure`, `FailAsync` and
  `RespondAsync`. `CacheGetNode.OnMsg` (CC 17) became `Lookup`, `GetOrNull`, `MissIsFailure`, `Output` and
  `MergeInto`. `Cron.Parse` uses a descriptor table and `Every`; `Field` delegates to `Range` and `Bounds`; `Next`
  asks `Skip`/`DayMatches` which unit to jump.
- **Why:** request building, error mapping and response routing in one method; parsing rules and their checks
  interleaved.
- **Proof:** existing REST call, SSE, cache and cron tests (81–100% coverage) unchanged and green: 1629 + 20; no
  function in these files at CRAP ≥ 10; 54 at ≥ 10 overall, max 18.8.

### 19. Cast on shared numeric kinds; the untested small functions get tests
- **What:** `Cast` decides "is an integer / is a number" once (`IsInteger`, `IsNumber`) instead of five long
  `or` patterns; `TryParseBool` uses word sets. Tests now cover five functions that had none: shared pool entries'
  `Config`, `RuleEnginePool.Reload`, `MemoryCache.StartGc` (collects only once something can expire),
  `MqttClientNode.ConnectionStatus` (connected vs unreachable) and `WorkspaceManager.Dispose` (stops every
  workspace's engines).
- **Why:** the same numeric-kind decision written per method; CRAP 12 on functions at 0% coverage.
- **Proof:** existing Cast tests unchanged; new tests pass. RuleGo.Tests 1632, Server 21; 44 functions at CRAP ≥
  10, none of them uncovered; max 18.8.

### 20. Network endpoints and nodes: one packet loop, named steps, the reconnect path tested
- **What:** `PacketSplitter` modes are a factory table, and `ReadAllAsync` is the one read-until-end loop the TCP
  server and client both used to write out. `NetEndpointBase.Matches` became `WithinFilters` + `PatternMatches`;
  `Resolve` delegates to `Address`; the server's `Listen` and the client's `ReceiveDatagramsAsync` are separate
  steps; `IsDisconnect` and `WsReader.IsClosed` name the "connection ended" exception sets. `NetNode.OnMsg` became
  `Frame`, `TrySend`, `SendOnce` and `RetryAfterReconnect`; `WsNode` gained `Configure`, `ReconnectAsync`,
  `FrameType` and `TrySendAsync`. The WebSocket server's handler became `Refusal`, `ServeAsync`, `OnFrameAsync`
  and a `Peer` class (replacing a capturing local function); the client's loop became `Accepts`, `RouteAsync`,
  `ReconnectAsync`, `DialHeaders` and `CustomHeartbeat`.
- **Why:** reading, dispatching, error handling and reconnecting were interleaved (CC 13-17), and the same packet
  loop and exception filters were written several times.
- **Found:** splitting exposed that `NetNode`'s immediate reconnect on a dropped connection was never exercised
  by any test, and nor was the DNS branch of address resolution.
- **Proof:** new tests: the node reconnects at once and delivers after the server resets the connection (run 3×,
  stable); `Resolve` for listen-any, dial-loopback, IPv6 literal, DNS name, IPv6 preference and a missing port.
  All 1638 + 21 pass; no function in these files at CRAP ≥ 10; 30 overall, max 16.

### 21. Email, SSH, REST routing, chain/node build and endpoint dispatch: steps named
- **What:** `SendEmailNode` became `Compose`, `AddAll`, `DeliverAsync`, `AuthenticateAsync` and `IsLocalHost`.
  `SshNode` became `Validate`, `ReadPem`, `ParseKey`, `ParseEncryptedKey`, `IsKeyFormatError`, `RunAsync`,
  `ConnectedClient`, `IsSshFailure` and `Failed`. `RestEndpoint.TryHandleAsync` became `IsDefaultPreflight`,
  `AllowAnyCors`, `OtherMethodsAsync` and `RedirectSlash`; `Rebuild` became `AddRouters`, `Method`,
  `AddStaticFiles` and `StaticBase`. `RouteTable` got `Child`/`Named` for building and `Handler`, `FindParam`
  and `FindCatchAll` for matching. `RuleChainCtx.Build` became `LoadVariables`, `Decrypt`, `InitNodes` and
  `DestroyAll`; `RuleNodeCtx.Build` became `Step`, `Failure`, `NodeConfiguration` and `RecordDependencies`
  (no more capturing local functions). `EndpointBase.DoProcessAsync` became `RouterContext`,
  `PassesInterceptors` and a static `Cancelled`.
- **Why:** each did validation, building, I/O and error mapping together (CC 10-16), and some used local
  functions that captured mutable state.
- **Proof:** the existing tests (SSH against a real server, SMTP with a fake server, REST routing including
  405/OPTIONS/redirects, chain and node init failures, interceptors and cancellation) are unchanged and pass:
  1638 + 21. No function in these files at CRAP ≥ 10; 19 overall, max 14.

### 22. The last 19: every function under CRAP 10
- **What:** `DynamicEndpoint` (`EndpointConfiguration`, `Processor`, `NeedsRebuild`, `Rebuild`, `SyncRouters`,
  `BuildRouter`); `EndpointAspect` (`Register`, `Bind`, `Release`); `Forms` (`Outputs`, `Category`, `Field`,
  `Rules`, `ParseObject`); `McpToolset` (`JsonSchemaType` table, `RunComponentAsync`, `Initialize`,
  `CallToolAsync`, the method switch as an expression); `ServerConfig` (`Raw`, `Set`, `ReadSecrets`, `Generated`,
  `WarnAboutWeakUsers`, `WriteSecrets`; "changed" is now a before/after comparison instead of a flag mutated by a
  local function); `ChainStore.List` (`Matches`, `Load`); `MqttClientWrapper` (`Options`, `WithTls`,
  `TrustChain`); `DelayNode` (`Release`, `Admit`, `Hold`); `ExecCommandNode.Refusal`; `SharedNode.Borrow`
  (`FromChain`, `InitOwner`, `FromPool`); `GroupFilterNode` (a `Vote` class owns the counters and verdict,
  `DecideAsync`); `CheckCycles` (`Sortable`); `ExprTemplate.Unwrap` (`Escaped`, `WrapperEnd`);
  `BusinessLogAspect.Emit` (`SetIfAny`, `Forward`).
- **Kept on purpose:** `Forms.Rules` still returns an empty list (not null) when an attribute's JSON rules are
  `[]`, matching Go's unmarshal of an empty array.
- **Proof:** existing tests unchanged and green: 1638 + 21. **3220 functions, 0 at CRAP ≥ 10, max 9.9** (from
  96 at ≥ 10 and max 59.6 when this refactor began).

### 23. Dryer: a duplication lever for C#, and the real copies merged
- **Built:** `tools/dryer.cs`, the C# counterpart of unclebob/dryer (which has no C# support). Roslyn reads every
  function body; tokens are normalized (identifiers → ID, literals → LIT) and pairs are scored 2·LCS/(|a|+|b|),
  with a token-bag bound to skip hopeless pairs. A second column, RAW, scores the same pair with names kept: real
  copies are high on both, functions that only share a shape are high on SIM alone. Run:
  `dotnet run tools/dryer.cs -- src` (`--gate` fails on any pair; `--min-tokens 40` by default).
- **First run:** 871 functions of 40+ tokens, 42 pairs ≥ 0.80.
- **Merged (one decision, one place):** the five endpoint router forms → `ComponentForm.ForEndpoint` and
  `RouterFormField.RequiredPath` (also used by the schedule endpoint); `GoFmt.TypeName` and
  `ExprRuntime.TypeName` → `GoTypes.OfValue` (callers keep their own nil spelling; side effect: %T of a float now
  says float32 in expressions too, and a delegate says func in fmt, both as Go does); business-log Before/After →
  `LogNode` with a `LogTemplate` record (compiled template + source travel together); For/While "do is required"
  → `LoopTarget.Required`; TCP server/client framing defaults → `FramingDefaults`; template if/range bodies →
  `ParseBody`; the two chain-graph searches → one `Reachable` walk; seven spellings of "wrap as RuleGoException" →
  `Errors.From`.
- **Accepted (28 pairs left):** two-line `Init`s that decode configuration and compile a list (switch, cache
  get/set/delete), node `Init`s with their own defaults (net/ws node, chain/ref node), type switches with different
  answers (`Cast`/`Maps` bool vs duration, `ExprBuiltins.TypeOf` kind names vs Go type names), Go-vs-JS escaping,
  and shape-only matches with RAW 0.56-0.67 (e.g. `RunLogStore.Get` ~ `ConfigKey.Of`). Merging these would couple
  unrelated components or hide differences that are the point.
- **Proof:** 1638 + 21 tests pass (component-form and template golden tests included); still 0 functions at CRAP ≥
  10, max 9.9; dryer 42 → 28 pairs, none of the remaining with a shared decision.

### 24. Mutation testing: a mutator lever, survivors killed
- **Tried first:** Stryker.NET 5.2 with its Microsoft.Testing.Platform runner (preview). It created the mutants
  and captured per-test coverage, but did not finish a single one of 330 mutants in 45 minutes, so it was dropped.
- **Built:** `tools/mutate.cs`, one operator mutation at a time (`==`/`!=`, `<`/`<=`, `>`/`>=`, `&&`/`||`,
  `+`/`-`, `*`/`/`, `!` removed, `true`/`false`): rewrite the file, rebuild, run the named test classes, restore.
  About 30 s a mutant. Run: `dotnet run tools/mutate.cs -- <file> tests/RuleGo.Tests '<class filter>'...
  [--lines a-b]`.
- **Cron.cs:** 34 mutants, 30 killed. Survivors: parsing a field name at index 0 (`JAN`, `SUN`) and the month
  offset were untested, so cases `0 0 0 1 JAN *`, `0 0 0 1 mar *` and `0 0 0 * * SUN` were added (both killed). Two
  equivalent mutants stay: `d < 1s` vs `<=` (same result at 1 s) and the five-year search limit (every cron spec
  repeats within four years or never).
- **Cast.cs:** 12 tested, 10 killed. `ToBool` of a false value (`"false"`, `0`) was never checked, and nor was the
  false out value on a failed conversion (Go's `ToBoolE` returns false with its error); both pinned and killed.
- **RouteTable.cs:** 11 tested, 10 killed. An empty request path was untested (the mutant threw on it); pinned
  and killed.
- **Proof:** each survivor rerun after its test: killed. Sources restored (`git status` clean for src).

### 25. ActiveGuard flake: not reproduced, left alone; final state
- **ActiveGuard:** suspected of the one failure seen in an earlier coverage run (300 ms lease, 50 ms renewal).
  Run 12 times under a parallel full-suite load and 10 times with coverage on plus load: 0 failures in 22. Not
  reproduced, so not changed (a longer lease would only hide a cause nobody has seen). The earlier failing test was
  never identified: `metrics.sh` prints the failing log's tail, but the caller's output filter dropped it. If it
  recurs, read `$RULEGO_METRICS/RuleGo.Tests.log`.
- **Final verification:** build with warnings as errors: 0 warnings. RuleGo.Tests 1642 (1639 passed, 3 skipped:
  PostgreSQL/MySQL tests that need `RULEGO_TEST_PG` / `RULEGO_TEST_MYSQL`), RuleGo.Server.Tests 21 passed.
  `tools/metrics.sh --gate`: 3229 functions, 0 at CRAP ≥ 10, max 9.9 (gate passes). `tools/dryer.cs`: 28 pairs
  ≥ 0.80, all reviewed as shape-only (entry 23).
