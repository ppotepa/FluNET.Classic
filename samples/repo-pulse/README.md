# repo-pulse

A repository health dashboard written entirely in FluNET.Classic, using only the
standard vocabulary that `fluc` composes (files, text, JSON, HTTP, process, OS,
date/time, collections).

It inspects the repository it runs in and writes three reports:

- `out/pulse.html` — a self-contained dark dashboard (KPI cards, bar charts, gates),
- `out/pulse.md` — the same content as Markdown,
- `out/pulse.json` — a machine-readable summary.

## What it does

1. Loads `pulse.config.json` (title, whether to run tests, online checks, target and
   recommended .NET channels, whether warnings fail the run).
2. Reads toolchain and machine facts (`dotnet --version`, `git --version`, OS, user).
3. Collects repository facts through `git` processes: branch, HEAD, commit count,
   history span, contributors, package version from `Directory.Build.props`.
4. Builds an activity histogram from `git shortlog --group=format:%as`.
5. Scans `src`, `tests`, `docs` and `demo`, excluding `bin`/`obj` with a regex filter,
   groups sources by area and lists the largest files with their line counts.
6. Runs quality gates: clean tree, required documents, version mentioned in README
   and CHANGELOG, closed roadmap, no TODO markers, file-size threshold, `dotnet test`.
7. Downloads the official .NET release index and checks whether the target channel is
   still supported and whether its latest patch is installed.
8. Prints a verdict, and assembles the HTML/Markdown with the verdict in the header.

## Run

From the repository root:

```text
fluc check samples/repo-pulse
fluc run samples/repo-pulse
```

Paths inside the script are relative to the current directory, so run it from the
repository root. Set `"runTests": false` or `"checkOnline": false` in the config for a
faster or offline run, and `"failOnWarnings": true` to make findings fail the process.

## Language techniques used

- `DEFINE TASK` renderers (`SECTION`, `METRIC`, `LINE`, `BAR`, `VERIFY`) that write to
  the console, Markdown and HTML at once; `DEFINE FUNCTION` helpers; a `DEFINE RECORD`.
- `, THEN` pipelines, `FILTER ... WHERE ... MATCHES`, `GROUP ... BY`, `SORT ... USING
  DESCENDING`, `TAKE`/`SKIP` + `JOIN` to extract columns from tool output.
- `TRY / ON FAILURE`, `REQUIRE`, `CHECK IF ... CONTAINS`, `FOR EACH ... PARALLEL 4`.
- An append-only ledger file (`out/issues.txt`) as the accumulator for findings,
  because bindings are immutable and the language has no list-building statement.
