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
