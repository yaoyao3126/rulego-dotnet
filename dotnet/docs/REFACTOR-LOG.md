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
