# Language

FluNET.Classic has one active language contract, `flunet.classic`. Package version `0.2.0-alpha.2` identifies the current development package; it does not select a separate grammar version.

The structural grammar is implemented by `src/Engine/FluNET.Classic.Syntax/ClassicGrammar.cs`. The vocabulary layered onto that structure is compiled from CLR metadata into `LanguageSnapshot`.

A normal sentence follows the general shape:

```text
VERB [QUALIFIER] [WHAT] [ROLE value]... [INTO result].
```

Exact roles are supplied by typed sentence patterns rather than a global list of verb-specific parser rules. The same surface word can therefore be natural in different contexts while still binding to an explicit semantic role.

## Canonical role vocabulary

`0.2.0-alpha.2` defines one canonical contextual role catalog shared by the compiler, parser, SDK, tooling, and tests:

- `WHAT` — primary subject/value.
- `FROM` — source.
- `TO` — destination or target representation/state.
- `USING` — method, strategy, algorithm, encoding, or mode.
- `WITH` — additional arguments or options.
- `AS` — interpretation or presentation.
- `IN` — collection/container context.
- `AT` — location/resource point.
- `FOR` — awaited or target subject where natural, for example processes.
- `UNTIL` — temporal deadline.
- `BY` — selector/key/grouping criterion where the sentence pattern uses a role rather than structural intrinsic syntax.

`INTO` is not a CLR role. It is language-level result binding. `THEN` is not a CLR role either; it is structural pipeline/control-flow syntax.

## Result binding

`INTO` always binds the result of the current stage and is the only result-binding form:

```text
GET TEXT FROM {file.txt} INTO [text].
PARSE [text] AS JSON INTO [data].
CHECK IF [response] IS OK INTO [ok].
```

`AS` remains an interpretation or presentation role:

```text
GET {file.txt} AS TEXT INTO [text].
PARSE [text] AS JSON INTO [data].
FORMAT [data] AS JSON INTO [text].
```

`CHECK IF` and `FILTER ... WHERE` do not carry a legacy `AS [variable]` result-binding form. Use `INTO` consistently.

A name bound with `INTO` keeps its type for the rest of its scope. Binding the same name again with `INTO` is an error (`FLU-BIND-131`); replacing the value is explicit and goes through `SET` (see [Calculation and variables](#calculation-and-variables)).

## Text, interpolation and literal brackets

Text literals interpolate variables and their properties with `[name]` and `[name.Property]`. Brackets that cannot hold a variable name, such as `"[ ]"` or `"[1]"`, stay literal text. Brackets around a name are always read as interpolation; to write them literally, escape them with `\[` and `\]`:

```text
SAY "Hello [user.Name]".
SAY "- [ ] open item".
SAY "- \[x\] done item".
```

A bracketed word inside text that names no defined variable is reported as `FLU-BIND-135` at the bracket, with a reminder of the escape. When a statement fails to bind, its `INTO` results are marked as failed: a later statement that cannot use such a value does not repeat the error, while its own unrelated errors, such as an unknown verb, are still reported. The formatter writes escaped brackets back as `\[`.

Resource references in braces interpolate too: `{[dir]/report.txt}` builds the path when the statement runs, and its literal part (`/report.txt`) still guides overload selection, so a reference with a file extension prefers a file overload. Brackets around a name in braces follow the same rule as in text, so a literal one, as in a query string, is escaped: `{https://example.com/items?page\[size\]=10}`. Other backslashes in braces stay as written.

## Calculation and variables

`CALCULATE` evaluates an expression into a new variable. Arithmetic is available wherever an expression is, including sentence values, conditions and `RETURN`:

```text
CALCULATE ([done] + [skipped]) * 100 / [total] INTO [percent].
COUNT [files] INTO [count].
SAY "next is " + ([count] + 1).
IF [n] % 2 = 0, THEN
    SAY "[n] is even".
END IF.
```

- `*`, `/` and `%` bind tighter than `+` and `-`; operators of one level apply from left to right; parentheses group.
- Write the operators with spaces around them. A `-` that follows a space and touches a digit starts a negative number, so `3 -4` is two values while `3 - 4` and `3-4` subtract; inside a word `-` stays part of the word (`utf-8`). Without spaces `2026-01-01` is the subtraction `2024`; write dates as text, for example `PARSE DATE FROM "2026-01-01"`. There is no unary minus on variables; write `0 - [x]`.
- Whole numbers stay whole: `int` with `int` gives `int`, anything with `long` gives `long`. `/` always gives an exact `NUMBER` (`7 / 2` is `3.5`). Any decimal operand gives `NUMBER`, including a literal written with a decimal point (`3 * 1.0`).
- `+` with text on either side joins text (`"n=" + 5` is `"n=5"`). `+` with a list on the left appends an item or a list of the same element type.
- Dates and durations: date `-` date gives a duration; date `+`/`-` duration gives a date; durations add and subtract. A `DATE` without a time of day (from `PARSE DATE`) moves only by whole days.
- Runtime failures: `FLU-RUN-050` for an empty (null) or text operand, `FLU-RUN-051` for division by zero, `FLU-RUN-052` for overflow. Incompatible operand types are rejected while binding.

`SET` replaces the value of an existing variable. It is the only mutation in the language and keeps the variable's type:

```text
CALCULATE 0 INTO [total].
FOR EACH [order] IN [orders], DO
    SET [total] TO [total] + [order.Amount].
END FOR.
```

`SET` writes to the scope that defined the variable, so a loop or branch can update a total declared before it. It reports `FLU-BIND-245` for an undefined variable, `FLU-BIND-246` for a loop variable, `FLU-BIND-248` for a value that does not convert to the variable's type, and `FLU-BIND-247` when a `PARALLEL` loop body would change a variable declared outside it (collect the values instead).

## Building lists

`COLLECT` makes a list from values. Lists among the values are spread into the result, and the element type is the common type of the values. `AS` names the element type explicitly, which an empty list needs:

```text
COLLECT "LANGUAGE", "SDK", "CLI" INTO [guides].
COLLECT [guides], "TOOLING" INTO [allGuides].
COLLECT AS TEXT INTO [findings].
SET [findings] TO [findings] + "README is missing".
```

A loop builds a list with `COLLECT INTO` in its header and `YIELD` in its body. Each `YIELD` adds one value; the list is defined after `END FOR`. A `PARALLEL` loop keeps the order of its source, not the order in which iterations finish:

```text
FOR EACH [file] IN [files], PARALLEL 4, COLLECT INTO [sizes], DO
    GET TEXT FROM [file] INTO [lines].
    COUNT [lines] INTO [count].
    YIELD [count].
END FOR.
```

`YIELD` belongs to the nearest collecting loop, so an inner loop without `COLLECT INTO` yields into the outer one. `YIELD` outside a collecting loop is `FLU-BIND-243`; a collecting loop without any `YIELD` is warned about with `FLU-BIND-244`.

## Transformation semantics

Transformation target, method, and result are deliberately separate:

```text
TRANSFORM [text] USING UPPER INTO [upper].
TRANSFORM [text] TO BINARY USING UTF8 INTO [bytes].
TRANSFORM [bytes] TO TEXT USING UTF8 INTO [text].
TRANSFORM [text] TO JSON INTO [json].
```

- `TO` describes what the value becomes.
- `USING` describes how the transformation happens.
- `INTO` names the produced result.
- `AS` is not a `TRANSFORM` role.

The compiler and SDK validate this convention so modules do not create competing transformation dialects.

## Pipelines and punctuation

```text
GET TEXT FROM {input.txt},
THEN TRANSFORM USING TRIM,
THEN TRANSFORM USING UPPER,
THEN SAVE TO {output.txt}.
```

- `, THEN` passes the typed result of the previous stage into one compatible missing input role of the next stage.
- `.` is mandatory and ends every complete statement, including the final statement in a file or block.
- `,` separates role values and introduces a pipeline continuation only when followed by `THEN`.
- Newlines are formatting whitespace and do not terminate statements.
- `;` and `AND THEN` are not canonical language constructs.
- Structured blocks use explicit endings such as `END IF.`, `END FOR.`, and `END TRY.`.

## Conditions

`IF`, `CHECK IF`, and `FILTER ... WHERE` share the same typed expression model and operator/predicate descriptors.

```text
IF [response.status] IS 200, THEN
    SAY "ok".
ELSE
    SAY "failed".
END IF.

CHECK IF [status] IS 200 AND [active] IS true INTO [ok].
FILTER [users] WHERE Active IS true AND Age >= 18 INTO [active].
```

The expression grammar includes boolean composition, equality, ordering, membership/string/temporal operators, and named typed predicates. Core surfaces include `NOT`, `AND`, `OR`, `IS`, `IS NOT`, `=`, `==`, `!=`, `>`, `<`, `>=`, and `<=`, with additional descriptors such as `CONTAINS`, `STARTS WITH`, `ENDS WITH`, `MATCHES`, `IN`, `BEFORE`, `AFTER`, and `BETWEEN` supplied through the compiled language surface.

Named predicates are extensible through `PredicateRegistry`:

```text
CHECK IF [file] EXISTS INTO [exists].
CHECK IF {config.json} EXISTS INTO [exists].
CHECK IF [operation] IS OK INTO [ok].
CHECK IF [document] IS VALID INTO [valid].
```

Predicate support is type-aware. `EXISTS`, `OK`, `VALID`, and other registered predicates bind only to compatible operand types.

## Iteration

```text
FOR EACH [user] IN [users], DO
    SAY "Processing [user.name]".
END FOR.
```

Bounded concurrency is explicit:

```text
FOR EACH [user] IN [users], PARALLEL 4, DO
    SAY "Processing [user.name]".
END FOR.
```

Parallel iterations use isolated local binding scopes rather than sharing mutable local state. A parallel body may `SET` its own local variables but not variables declared outside the loop (`FLU-BIND-247`); use `COLLECT INTO` and `YIELD` to bring results out.

### Item expressions and `IT`

`FILTER ... WHERE`, `SORT ... BY`, `GROUP ... BY`, `DISTINCT ... BY` and the aggregates read element properties by name. `IT` is the element itself, and `IT.Property` is the same as `Property`. Inside nested loops `IT` is the element of the innermost one:

```text
FILTER [lines] WHERE IT STARTS WITH "- \[x\]" INTO [done].
SORT [names] BY IT USING DESCENDING INTO [sorted].
GROUP [files] BY Extension INTO [groups].
SORT [groups] BY Items.Count USING DESCENDING INTO [largest].
```

A variable in an item expression, such as `Length > [limit]` or `[p.Length]`, reads the variable rather than the element. Properties inherited from interfaces, such as `Count` of a group's `IReadOnlyList` items, are visible in item expressions and in interpolation.

### Aggregates

```text
SUM [files] BY Length INTO [bytes].
AVERAGE [orders] BY Amount INTO [mean].
MIN [days] BY Commits INTO [quietest].
MAX [numbers] INTO [top].
```

- `SUM` of whole numbers is a `long`; otherwise `SUM` and `AVERAGE` give `NUMBER`. They require numeric values (`FLU-BIND-167`).
- `MIN` and `MAX` return the smallest or largest selected value, not the element that holds it. They require comparable values (`FLU-BIND-168`).
- On an empty list `SUM` and `AVERAGE` give `0`, and `MIN` and `MAX` give the default value of the selected type.

## Failure handling

```text
TRY, DO
    SEND EMAIL TO {ops@example.com} WITH "report".
ON FAILURE
    SAY "Could not send report".
FINALLY
    SAY "Finished".
END TRY.
```

Operational failure handling is represented as a structural language construct and executes through the same bound runtime model as ordinary sentences.

## Script definitions

Script functions and tasks use the same canonical role vocabulary as CLR sentence patterns:

```text
DEFINE FUNCTION NORMALIZE, WHAT [value] AS TEXT, RETURNING TEXT, DO
    RETURN [value].
END FUNCTION.

NORMALIZE "hello" INTO [normalized].
```

A definition parameter role outside the canonical catalog is a syntax error. Definitions execute in nested state and can participate in ordinary typed sentence binding. Non-void definitions must return a value through explicit `RETURN` behavior.

Immutable records are schema-backed values:

```text
DEFINE RECORD USER, NAME AS TEXT, AGE AS INTEGER.
MAKE USER WITH "Ada", 42 INTO [user].
```

Record fields keep their declared types. `[user.AGE]` is an `INTEGER` wherever it is used: in arithmetic, as a typed argument, and in item expressions such as `FILTER [users] WHERE AGE > 40` or `SUM [users] BY AGE`. A record name is also a type, for definition parameters, `RETURNING` and `COLLECT AS`:

```text
DEFINE FUNCTION OLDER, FOR [user] AS USER, RETURNING USER, DO
    MAKE USER [user.NAME], [user.AGE] + 1 INTO [next].
    RETURN [next].
END FUNCTION.
```

A misspelled field is `FLU-BIND-235` with a suggestion, and passing one record type where another is declared is `FLU-BIND-236`.

## Typed values from text

A value that arrives as text, for example from a file, a process or a JSON document, can be used where a typed value is expected. When a text variable meets a role that needs a path, a number, an enumeration value or another type with a registered resolver, the conversion happens when the statement runs:

```text
GET TEXT FROM [config] AT "outputDirectory" INTO [dir].
LIST FILES IN [dir] INTO [files].
SAVE "done" TO {[dir]/status.txt}.
CALCULATE "DESCENDING" INTO [order].
SORT [files] BY Name USING [order] INTO [sorted].
```

Text that does not convert fails with `FLU-RUN-032`, naming the value and the expected type (sensitive values are masked). When the same text could select two overloads equally well, a sentence without a qualifier takes the one overload that needs none (`DELETE AT [path]` deletes a file, `DELETE DIRECTORY AT [path]` a directory). If that does not decide, for example between a file and an environment variable, binding reports `FLU-BIND-011` and lists the qualifiers that choose one, such as `SAVE TEXT ...` or `SAVE ENV ...`. Typed definition parameters and record fields convert text the same way, so a small function such as `DEFINE FUNCTION ASNUMBER, WHAT [value] AS NUMBER, RETURNING NUMBER` turns text into a number.

## Diagnostics and locations

Parse and binding diagnostics carry the source span of the token or expression they report. A runtime failure carries the span of the innermost statement or stage that failed; when `TRY ... ON FAILURE` handles a failure, its location is discarded. `fluc` prints diagnostics as `file(line,column): CODE: message`; projects map locations back to the right source file (see [`CLI.md`](CLI.md)).

## Variadic values

A typed variadic role can accept multiple values naturally:

```text
GET TEXT FROM {a.txt}, {b.txt}, {c.txt} INTO [allLines].
```

On the CLR side, `params T[]` represents variadic sentence cardinality. A plain `T[]` is one collection-valued role rather than an automatically variadic role.

## Surface aliases

A CLR role has one stable semantic identity, but a parameter can declare a contextual surface alias with `[RoleAlias]`. The parser preserves the source spelling and the binder resolves it against the candidate pattern, so an alias is pattern-scoped rather than a global synonym.

Aliases are intentionally narrow. Do not add `FROM` merely to make an `IN` container or `AT` location accept more spellings. The standard Files and Storage surfaces use canonical `LIST ... IN ...` and `DELETE ... AT ...`. A cross-role alias should exist only when the alternate wording is genuinely natural for that specific pattern; HTTP resource reads, for example, can deliberately expose `AT` alongside the semantic `FROM` source role.

Structural-only words such as `INTO`, `THEN`, `ELSE`, `IF`, `WHERE`, `DO`, and `END` cannot be claimed by role metadata.

## Standard domains

The default host composes standard vocabulary for:

- text,
- files,
- date/time,
- operating-system values,
- processes,
- JSON,
- HTTP,
- collections.

Examples:

```text
GET NOW INTO [now].
PARSE DATE FROM "2026-08-17" INTO [date].
TRANSFORM [now] TO UTC INTO [utc].
WAIT UNTIL [deadline].

GET ENV {PATH} INTO [path].
GET OS INTO [os].
GET USER INTO [user].
GET CWD INTO [cwd].

LIST FILES IN {./logs} WITH "*.log" INTO [files].
DELETE AT {./old.log} INTO [deleted].

RUN {dotnet} WITH "--info" INTO [result].
GET STDOUT FROM [result] INTO [stdout].
CHECK IF [result] IS OK INTO [ok].

GET RESPONSE FROM {https://example.com} INTO [response],
THEN GET STATUS FROM [response] INTO [status],
THEN GET BODY FROM [response] INTO [body].
```

HTTP endpoint-oriented operations use the typed `HttpEndpoint` resource value rather than exposing raw `Uri` as the sentence-domain contract. `HttpEndpoint` requires an absolute `http` or `https` URI. More generally, domain semantics should live in typed CLR resource/value types whenever that improves binding, diagnostics, planning, or tooling.

## Executable documentation

[`examples/language-surface.flu`](examples/language-surface.flu) is a maintained executable fixture. The test project copies it into the test output and runs it through the production engine so the documented structural surface does not silently drift away from the parser/binder/runtime contract.

## Extension boundary

Most language growth should come from typed CLR values, canonical sentence roles, sentence patterns, modules, resolvers, converters, predicates, capabilities, and execution traits rather than parser changes. `LanguageSurfaceValidation` enforces the core role/structural/transform invariants during language compilation, and the SDK adds quality diagnostics for module authors.

See [`SDK.md`](SDK.md) for module authoring and [`ARCHITECTURE.md`](ARCHITECTURE.md) for compiler boundaries.
