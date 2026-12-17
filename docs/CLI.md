# `fluc` CLI output

FluNET has one command-line host for the current language: `fluc`.

## Inputs

`run`, `check`, `format`, `plan`, and `explain` accept one of:

- a script file: `fluc run script.flu`;
- a project: a directory containing `flu.json`, or the `flu.json` path itself
  (`fluc run demo`); with no argument, `flu.json` in the current directory;
- an inline script: `fluc run "SAY \"hi\"."`; with no argument and no
  `flu.json`, the script is read from standard input.

## Projects and `sources`

A project is compiled as one program. `fluc` reads every file listed in
`flu.json` and composes them: the files in `sources` come first, in manifest
order, and the `entry` file comes last (listing the entry in `sources` too is
harmless; each file is used once). Files are joined with a newline, so a
statement or a trailing comment cannot run into the next file.

Because the files form one program, definitions and records from any source
file are visible to the entry, top-level variables are shared, and a source
file's top-level statements run before the entry's:

```text
flu.json   { "entry": "main.flu", "sources": ["lib.flu"], "modules": { "standard": "1.0.0" } }
lib.flu    DEFINE FUNCTION SHOUT, WHAT [v] AS TEXT, RETURNING TEXT, DO TRANSFORM [v] USING UPPER INTO [u]. RETURN [u]. END FUNCTION.
main.flu   SHOUT "from lib" INTO [x]. SAY [x].

> fluc run .
FROM LIB
```

`run`, `check`, `plan`, and `explain` use the composed program. `format`
formats each file on its own; when a project has more than one file, each
file's output starts with a `# file: <path relative to flu.json>` comment.

## Diagnostics

Diagnostics go to stderr, one per line, in compiler style:

```text
<file>(<line>,<column>): CODE: message
```

Lines and columns are 1-based. For a project, the location is mapped back to
the source file that contains it (paths are relative to the current
directory); a single script uses the path as given; inline and stdin scripts
use `<inline>`. Parse and binding diagnostics are always located; a runtime
diagnostic is located when the engine reports the failing position and
otherwise prints `CODE: message`. A runtime failure is located at the
innermost statement or stage that failed.

Binding warnings follow the errors and carry a `warning` marker; they do not
make `fluc check` fail:

```text
main.flu(4,1): warning FLU-BIND-244: FOR EACH ..., COLLECT INTO [ys] has no YIELD; the list is always empty.
```

When binding cannot choose an overload, the per-candidate reasons are listed
underneath, indented, up to eight lines followed by `... and N more`:

```text
main.flu(2,1): FLU-BIND-010: No overload of SAY matches this sentence.
    SAY(WHAT:Boolean:One): cannot bind WHAT value to Boolean
    SAY(WHAT:String:One): too many role values
```

`check` also prints `OK` or `FAILED` on stdout. Exit codes: `0` success, `1`
diagnostics or a failed run, `2` invalid arguments or an unreadable project.

## Output of `run`

File and project runs print only the program's own output, such as `SAY`.
Inline and stdin scripts also print the final pipeline value, so
`fluc run "GET NOW."` shows the time, unless the last top-level statement is a
pipeline ending in `SAY`, which has already printed it: `fluc run "SAY \"hi\"."`
prints `hi` once. Non-text values are printed as indented JSON.

## Verbosity

The default output is intentionally quiet: program output goes to stdout and
errors go to stderr. Add verbosity only when inspecting execution:

- `-v` prints run start/completion summaries.
- `-vv` adds stage progress.
- `-vvv` adds selected implementation metadata and timing details.

The flags can appear before or after the command. `-v`, `-vv`, and `-vvv` are
monotonic, so the most detailed flag wins.

## Color

`--color auto` is the default. It uses ANSI colors only when stderr is an
interactive terminal and honors `NO_COLOR`. `--color always` is useful for a
terminal wrapper; `--color never` is useful for logs and snapshot tests.

Green means successful progress, red means failure, yellow means handled
warning/failure, cyan means active progress, and gray is low-priority detail.
FluNET program output is never decorated by the renderer.
