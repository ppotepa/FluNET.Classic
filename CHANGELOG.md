# Changelog

All notable user-visible changes to FluNET.Classic are recorded here.

The format follows the spirit of [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and package versions follow semantic-versioning conventions. FluNET.Classic is pre-1.0, so breaking improvements may still occur while the public language/runtime/SDK contract is being refined.

## [Unreleased]

### Added

- Zero-role `IQuery<TResult>` verbs for context-backed queries such as `GET PRINCIPAL`.
- `REQUIRE` assertions with stable `FLU-RUN-040` runtime diagnostics.
- Stable `FLU-PROC-002` diagnostics for native-process start failures.
- Stable `FLU-PROC-003` diagnostics for native-process timeouts.
- Stable `FLU-RUN-021` diagnostics for stage execution timeouts, distinct from caller cancellation.
- Host execution policies now reject invalid retry, timeout, and concurrency settings at composition time.
- Network-backed HTTP, DNS, SQL, storage, and email operations now participate in the long-running timeout policy.
- Changing the process working directory now requires the dedicated `os.system.write` capability.
- Parallel execution traces and observer callbacks now remain thread-safe and use unique sequence numbers.
- Parallel loop failures now cancel sibling iterations while preserving the original failure diagnostic.
- Concurrent runs on a shared executor now keep trace and observer state isolated per run.
- `BoundExecutor` now releases its observer synchronization resource with the host lifecycle.
- Concurrent checks on one engine now serialize access to the stateful semantic binder.
- Empty environment variable names are rejected during binding.
- `GET ENV` no longer requires an unused output-side `WHAT` constructor parameter.
- Base `GET ... FROM ...` verbs no longer force unused output-side `WHAT` parameters.
- `LOAD`, `DOWNLOAD`, and JSON list operations no longer force unused output-side `WHAT` parameters.
- Language snapshots now expose immutable collection implementations and copy nested descriptor inputs for tooling consumers.
- SDK compatibility and module-validation reports now snapshot diagnostic collections defensively.
- Module-quality analyzer results now return a true read-only collection.
- Document-tooling analysis and signature-help results now snapshot returned collections defensively.
- Execution-plan results now expose a read-only snapshot of their complete nested result tree.
- Generated module manifests and documentation now use stable ordering for collections and overloads.
- `HttpEndpoint` now accepts only absolute HTTP and HTTPS URIs and rejects invalid schemes during binding.
- Invalid textual HTTP endpoints now expose a stable `FormatException` domain error.
- HTTP header values are normalized to case-insensitive, defensive snapshots.
- HTTP responses expose raw body bytes through the typed `GET BODY` projection.
- Process results expose elapsed execution time through the typed `GET DURATION` projection.
- Process specifications now validate file names/timeouts and snapshot argument/environment collections.
- File metadata now supports typed `GET LENGTH`, `GET EXTENSION`, and `GET READONLY` projections.
- Directory metadata now supports typed count/existence projections.
- OS, current-user, and working-directory values now expose typed field projections.
- JSON properties and items now expose scalar and collection-aware typed field projections.
- JSON validation results now expose typed validation-error projections.
- Background process handles now expose typed `ID`, `SPEC`, and `STARTEDAT` projections.
- Resolver and converter planning results now expose read-only snapshots of candidate and plan collections.
- Storage objects and metadata now expose typed key, length, modification-time, content-type, and ETag projections.
- Network connectivity results and endpoints now expose typed state, duration, host, and port projections.
- System memory and runtime information now expose typed diagnostic projections.
- Cache values and expiration settings now expose typed content, existence, data, and duration projections.
- Archive documents and entries now expose typed format, name, and length projections.
- Storage and archive field projections now support collection-valued pipeline results.
- SQL results and rows now expose typed affected-row, row, and value projections.
- CSV documents and rows now expose typed header, row, and value projections.
- HTML documents and web links now expose typed source, validity, href, and text projections.
- Module discovery is now deterministic and returns an immutable snapshot.
- Module graph validation is now deterministic and returns an immutable diagnostic snapshot.
- Identity principals now expose typed name, authentication, and claims projections.
- Hash values now expose typed byte, algorithm, and validity projections.
- Email addresses and messages now expose typed address, subject, body, HTML, and attachment projections.
- Conflicting shared qualifier surfaces now merge deterministically and omit misleading target types.
- Public demo and executable documentation examples now pass the production CLI `check`, `format`, `plan`, and `run` audit.
- CLI text introspection now includes stable IDs and module, qualifier, overload, capability, and execution metadata.
- The language-server host now has an end-to-end JSON-RPC lifecycle test covering initialization, document diagnostics, completion, and shutdown through `ClassicDocumentService`.
- Generated module artifacts now declare the `flunet.module` v1 schema and reuse the compiled module stable ID in both manifest and documentation.
- Test fixture projects are now explicitly excluded from solution NuGet packing, keeping release output limited to runtime, module, tooling, host, CLI, and language-server packages.
- Resolver and converter registrations now support explicit stable IDs and deterministic fallback IDs for explainable diagnostics and execution plans.
- Predicate evaluator registration now supports priorities and stable IDs; equal-priority matches fail explicitly instead of depending on registration order.
- Architecture and packaging audits now verify the document service/LSP boundary and exclude test-only projects from release output.
- The SDK public-surface contract now explicitly excludes Syntax and Runtime implementation types from exported signatures and is enforced by reflection-based tests.
- NuGet packages now share explicit product description, tags, license-acceptance, and README metadata; the SDK adds its module-authoring-specific description.
- Native-process documentation now matches the current 0.2 contract, including background handles, typed projections, and deferred interactive-shell features.
- HTTP requests now expose typed method, endpoint, headers, body, and condition projections through ordinary `GET` overloads.
- The standard vocabulary audit now covers composite result projections across the existing reference domains without introducing parser-specific syntax.
- The 0.2 stable-gate audit now verifies grammar/formatter round trips, deterministic binding, runtime policy semantics, typed standard domains, intentional SDK/tooling boundaries, and aligned distribution documentation.
- Prepared 0.2 release notes are generated reproducibly from the accumulated `[Unreleased]` changelog entries by `tools/Generate-ReleaseNotes.ps1`.
- The changelog audit confirms that the documented alpha.1 baseline, alpha.2 milestone, and subsequent Unreleased changes provide the complete user-visible 0.2 delta.
- The beta.2 roadmap now classifies required 0.2 contract fixes separately from deferred 0.3 shell and ecosystem work.
- Explicit qualifier surfaces no longer match unrelated verbs solely because their result types happen to be equal.
- Typed HTTP status and ETag values now reject invalid CLR construction inputs.
- HTTP responses and statuses now expose typed `CODE`, `REASON`, and `CONTENTTYPE` projections.
- Non-idempotent HTTP operations no longer opt into automatic retries that could duplicate side effects.
- Previous-pipeline (`THEM`) and current-loop-item (`IT`) bindings.
- Exact native-process argument lists backed by `ProcessStartInfo.ArgumentList`.
- All NuGet packages now include the repository README as package documentation.
- Arithmetic operators `+`, `-`, `*`, `/` and `%` with precedence, parentheses and typed results: whole numbers stay `int`/`long`, `/` gives an exact `NUMBER`, `+` joins text and appends to lists, and dates and durations support addition and subtraction. Failures use `FLU-RUN-050` (null or text operand), `FLU-RUN-051` (division by zero) and `FLU-RUN-052` (overflow).
- `CALCULATE expression INTO [x].` evaluates an expression into a variable.
- `SET [x] TO expression.` replaces the value of an existing variable in the scope that defined it, keeping its type; it is rejected for undefined variables (`FLU-BIND-245`), loop variables (`FLU-BIND-246`), outer variables inside `PARALLEL` loops (`FLU-BIND-247`) and unconvertible values (`FLU-BIND-248`).
- `COLLECT a, b [AS TYPE] INTO [list].` builds a typed list, spreading list values; `COLLECT AS TEXT INTO [empty].` makes a typed empty list.
- `FOR EACH ..., COLLECT INTO [list], DO ... YIELD value. ... END FOR.` builds a list from a loop; `PARALLEL` loops keep the order of their source.
- `SUM`, `MIN`, `MAX` and `AVERAGE` aggregates, with an optional `BY` selector. `BY` selectors and `TAKE`/`SKIP` amounts accept whole expressions, such as `SORT [items] BY Size * 2`.
- `IT` refers to the element itself in `FILTER`, `SORT`, `GROUP`, `DISTINCT` and aggregate expressions; `IT.Property` is accepted as well.
- Record fields keep their declared types through interpolation, arithmetic, typed arguments and item expressions; record names can be used as parameter, `RETURNING` and `COLLECT AS` types. Unknown fields report `FLU-BIND-235` with a suggestion, and a mismatched record type reports `FLU-BIND-236`.
- Text variables convert to typed role values (files, directories, numbers, enumerations and other resolvable types) when the statement runs; failures report `FLU-RUN-032`. An unqualified sentence prefers the overload that needs no qualifier, and remaining ties list the qualifiers that select one.
- Resource references interpolate variables, for example `{[dir]/report.txt}`. This changes the meaning of existing references that contain a bracketed name, such as `{https://example.com/?page[size]=10}`; escape those brackets as `\[` and `\]`.
- String escapes `\[` and `\]` write literal brackets; brackets that cannot hold a variable name, such as `[ ]`, stay literal text.
- Undefined variables are reported as `FLU-BIND-135` at the variable, with an escape hint inside text, and statements that fail only because an earlier statement failed no longer repeat the error.
- `flu.json` `sources` are composed with the entry file for `fluc check`, `run`, `plan` and `format`, and diagnostics map back to the right file.
- Diagnostics printed by `fluc` carry `file(line,column)` locations, including the innermost failing statement for runtime failures; failures handled by `TRY ... ON FAILURE` no longer leave a stale location.
- Writes to the same path from the standard file, JSON and HTTP download verbs and from file-system storage are serialized, so parallel appends no longer fail with sharing violations. `MOVE FILE` and `COPY FILE` hold both the source and the destination.
- `fluc check` prints binding warnings after the errors, marked `warning`.

### Changed

- SDK documentation now includes concrete resolver, converter, predicate, and anti-pattern guidance.
- Explicit execution traits now override conflicting inferred traits.
- Context-backed standard queries now use `IQuery<TResult>` without dummy `WHAT` parameters.
- Context-backed date/time queries now follow the same zero-input `IQuery<TResult>` contract.
- Zero-input `LIST` operations now use the generic `IContextQuery<TResult>` contract without dummy `WHAT` parameters.
- `READ` is accepted as a GET surface alias and formatter output uses the canonical GET form.
- Native process arguments use the canonical `WITH` role while accepting `ARGUMENTS` as a surface alias.
- The native-process demo now uses the production typed process contract and current result/property names.

### Fixed

- `fluc run` no longer prints the final statement result a second time for file and project runs.
- `fluc format` keeps blank lines, comments, multi-line strings and resource references as written, and keeps parentheses that change the meaning of an arithmetic expression. The canonical form escapes literal brackets in text so it always parses back to the same script.
- A stray token, such as a doubled `.`, no longer makes the parser loop forever.
- The documented `DELETE AT {./old.log}` example no longer uses a `FILE` qualifier the standard vocabulary does not define.
- Properties inherited through interfaces, such as `Count` on a group's items, are visible in item expressions and interpolation, so groups can be sorted with `SORT [groups] BY Items.Count`.

## [0.2.0-alpha.2] - 2026-08-31

`0.2.0-alpha.2` is the language-surface-consistency milestone. It turns the sentence conventions established during early `0.2` development into explicit compiler, SDK, tooling, test, and documentation contracts.

### Added

- Canonical `LanguageRoleNames` catalog for `WHAT`, `FROM`, `TO`, `USING`, `WITH`, `AS`, `IN`, `AT`, `FOR`, `UNTIL`, and `BY`.
- Shared `LanguageSurfaceValidation` used by language compilation to reject non-canonical roles, structural role surfaces, and invalid transformation role shapes.
- SDK module-quality checks for canonical roles, structural-word misuse, cross-role aliases, transformation semantics, execution traits, capabilities, and streaming shape.
- Formatter idempotence checks in the module test harness using the compiled `LanguageSnapshot`.
- Structural language-surface regression coverage across pipelines, conditions, loops, failure handling, definitions, records, and collection intrinsics.
- Executable documentation fixture at `docs/examples/language-surface.flu`, copied into the test output and executed through the production engine.
- Project roadmap, changelog baseline, and documentation index introduced after the `alpha.1` baseline.

### Changed

- `THEN` is structural syntax only; the obsolete CLR `ThenAttribute`/`IThen<T>` semantic-role surface was removed.
- The parser now derives generic script-call roles from the canonical role catalog instead of maintaining a second hard-coded role list.
- Script definitions reject role names outside the canonical contextual vocabulary.
- `CHECK IF` and `FILTER ... WHERE` no longer carry the old parser stop-word accommodation for `AS` result binding; `INTO` is the only result-binding form.
- `TRANSFORM` conventions are enforced: `TO` selects target representation/state, `USING` selects method/strategy, and produced values are bound with language-level `INTO`.
- Standard Files and Storage sentences use one canonical location/container spelling: `LIST ... IN ...` and `DELETE ... AT ...` rather than accepting accidental `FROM` aliases.
- Standard HTTP operations use typed `HttpEndpoint` values instead of raw `Uri` parameters for JSON GET, download, and POST endpoint semantics.
- HTTP JSON GET explicitly declares its network capability after adopting the typed endpoint value.
- Tooling diagnostics now carry explicit `Info`, `Warning`, and `Error` severity; binding warnings/infos are preserved instead of being dropped.
- The language server maps document diagnostic severity to LSP severity rather than guessing severity from the diagnostic source.
- Module example validation now preserves binding severity and checks parse/format idempotence with the production language snapshot.
- Root README, SDK, language, and tooling documentation are aligned to the canonical surface instead of duplicating or describing superseded behavior.

### Removed

- Accidental `FROM` aliases from standard Files/Storage `IN` and `AT` roles.
- Redundant `docs/EXTENDING.md`; its unique module-authoring material is consolidated into `docs/SDK.md`.
- Legacy notion of `THEN` as a CLR role.

### Notes

- `Directory.Build.props` is the package-version source and defines `0.2.0-alpha.2` for this milestone.
- The language-contract identity remains `flunet.classic`; the package-version change does not introduce a parallel grammar/runtime mode.
- GitHub Actions runs during this work did not receive a hosted runner (`runner_id: 0`, no workflow steps executed), so those failed/cancelled run records are infrastructure allocation results rather than test failures.

## [0.2.0-alpha.1] - 2026-08-31

This entry establishes the first explicit changelog baseline for the existing `0.2.x` development line. It summarizes the state of `main` at the baseline date; it does not claim that `0.2.0-alpha.1` was previously published as a GitHub Release.

### Added

- Typed controlled-natural-language compiler/runtime with lexer, parser, immutable AST, semantic binding, execution planning, and runtime execution.
- Canonical `INTO` result binding, contextual sentence roles, strict statement termination, and typed `, THEN` pipelines.
- Shared typed expression and predicate semantics used by conditions and filtering.
- Script functions/tasks, immutable records, iteration with bounded parallelism, and structured failure handling.
- Standard text, files, date/time, OS, process, JSON, HTTP, and collection semantics.
- Typed resource/value abstractions plus resolver, converter, predicate, capability, and execution-trait extension points.
- CLI for running, checking, formatting, planning, explaining, and introspecting FluNET programs and the compiled language surface.
- `flu.json` project manifests and runnable demo programs.
- Module-authoring SDK with contract validation and generated machine/human-readable artifacts.
- Transport-neutral document services for diagnostics, completion, hover, formatting, planning, semantic tokens, symbols, definition, references, rename, and signature help.
- Language-server host built on the production document service.
- Side-by-side `fluc` installer scripts for Windows, macOS, and Linux development checkouts.
- Layered repository structure separating Engine, Modules, Tooling, Hosts, tests, and demos.

### Notes

- `Directory.Build.props` was the canonical package-version source for this baseline and defined `0.2.0-alpha.1`.
- `main` is the active development line.
- The project has one language-contract identity, `flunet.classic`; package releases do not select parallel grammar versions.
- Earlier development remains available in Git history rather than being reconstructed into artificial historical changelog entries.
