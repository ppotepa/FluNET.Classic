using FluNET.Classic.Binding;
using FluNET.Classic.Core;
using FluNET.Classic.Hosting;
using FluNET.Classic.Runtime;
using FluNET.Classic.Standard.Text;
using FluNET.Classic.Syntax;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace FluNET.Classic.Tests;

/// <summary>
/// Arithmetic, explicit mutation (SET), list building (COLLECT, FOR EACH ..., COLLECT INTO with YIELD),
/// aggregates, IT in item expressions, typed record fields, interface-inherited properties, run-time text
/// resolution for typed roles, literal brackets in strings and runtime failure locations.
/// </summary>
[TestFixture]
public sealed class ScriptingEssentialsTests
{
    private ServiceProvider _host = null!;
    private ClassicEngine _engine = null!;
    private CapturingOutput _output = null!;

    [SetUp]
    public void SetUp()
    {
        _output = new CapturingOutput();
        _host = FluNetHost.Create(configure: services => services.AddSingleton<IOutputWriter>(_output));
        _engine = _host.GetRequiredService<ClassicEngine>();
    }

    [TearDown]
    public void TearDown() => _host.Dispose();

    private async Task<RuntimeResult> RunOk(string script)
    {
        RuntimeResult result = await _engine.RunAsync(script);
        Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics.Select(x => $"{x.Code}: {x.Message}")));
        return result;
    }

    private static object? Variable(RuntimeResult result, string name)
    {
        Assert.That(result.State.TryGetVariable(name, out object? value), Is.True, $"[{name}] is not defined.");
        return value;
    }

    private string[] CheckCodes(string script) => _engine.Check(script).Bound?.AllDiagnostics.Select(x => x.Code).ToArray() ?? _engine.Check(script).Parse.Diagnostics.Select(x => x.Code).ToArray();

    [Test]
    public async Task Arithmetic_keeps_whole_numbers_whole_and_divides_exactly()
    {
        RuntimeResult result = await RunOk("""
            CALCULATE 7 / 2 INTO [half].
            CALCULATE 7 % 3 INTO [rest].
            CALCULATE 2 + 3 * 4 INTO [precedence].
            CALCULATE (2 + 3) * 4 INTO [grouped].
            CALCULATE 10 - 2 - 3 INTO [leftToRight].
            CALCULATE 1.5 * 2 INTO [scaled].
            """);

        Assert.That(Variable(result, "half"), Is.EqualTo(3.5m));
        Assert.That(Variable(result, "rest"), Is.EqualTo(1).And.TypeOf<int>());
        Assert.That(Variable(result, "precedence"), Is.EqualTo(14).And.TypeOf<int>());
        Assert.That(Variable(result, "grouped"), Is.EqualTo(20));
        Assert.That(Variable(result, "leftToRight"), Is.EqualTo(5));
        Assert.That(Variable(result, "scaled"), Is.EqualTo(3.0m).And.TypeOf<decimal>());
    }

    [Test]
    public async Task Arithmetic_works_in_sentence_roles_and_with_counts()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "a", "bb", "ccc" INTO [words].
            COUNT [words] INTO [count].
            CALCULATE [count] + 1 INTO [next].
            SAY "next is " + [next].
            """);

        Assert.That(Variable(result, "next"), Is.EqualTo(4).And.TypeOf<int>());
        Assert.That(_output.Lines, Is.EqualTo(new[] { "next is 4" }));
    }

    [Test]
    public async Task Plus_joins_text_and_appends_to_lists()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "a", "b" INTO [letters].
            CALCULATE [letters] + "c" INTO [more].
            CALCULATE [more] + [letters] INTO [all].
            CALCULATE "n=" + 5 INTO [label].
            """);

        Assert.That(Variable(result, "more"), Is.EqualTo(new[] { "a", "b", "c" }));
        Assert.That(Variable(result, "all"), Is.EqualTo(new[] { "a", "b", "c", "a", "b" }));
        Assert.That(Variable(result, "label"), Is.EqualTo("n=5"));
    }

    [Test]
    public async Task Dates_and_durations_support_arithmetic()
    {
        var state = new RuntimeState();
        state.SetVariable("start", new DateTime(2026, 1, 1));
        state.SetVariable("end", new DateTime(2026, 1, 3));
        state.SetVariable("step", TimeSpan.FromHours(12));
        RuntimeResult result = await _engine.RunAsync("CALCULATE [end] - [start] INTO [span]. CALCULATE [start] + [step] INTO [noon].", state);

        Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics.Select(x => x.Message)));
        Assert.That(Variable(result, "span"), Is.EqualTo(TimeSpan.FromDays(2)));
        Assert.That(Variable(result, "noon"), Is.EqualTo(new DateTime(2026, 1, 1, 12, 0, 0)));
    }

    [Test]
    public void Arithmetic_rejects_incompatible_operands()
    {
        Assert.That(CheckCodes("CALCULATE \"a\" - 1 INTO [bad]."), Does.Contain("FLU-BIND-158"));
    }

    [Test]
    public async Task Division_by_zero_reports_the_failing_stage()
    {
        string script = "COLLECT 1, 0 INTO [values].\nFOR EACH [n] IN [values], DO\n    CALCULATE 10 / [n] INTO [q].\nEND FOR.";
        RuntimeResult result = await _engine.RunAsync(script);

        RuntimeDiagnostic failure = result.Diagnostics.Single();
        Assert.That(failure.Code, Is.EqualTo("FLU-RUN-051"));
        Assert.That(failure.Span, Is.Not.Null);
        Assert.That(script.Substring(failure.Span!.Value.Start, failure.Span.Value.Length), Does.StartWith("CALCULATE 10 / [n]"));
    }

    [Test]
    public async Task Failures_handled_by_try_do_not_leak_their_location()
    {
        string script = "TRY, DO\n    CALCULATE 1 / 0 INTO [boom].\nON FAILURE\n    SAY \"recovered\".\nEND TRY.\nREQUIRE false.";
        RuntimeResult result = await _engine.RunAsync(script);

        RuntimeDiagnostic failure = result.Diagnostics.Single();
        Assert.That(failure.Code, Is.EqualTo("FLU-RUN-040"));
        Assert.That(script.Substring(failure.Span!.Value.Start, failure.Span.Value.Length), Does.StartWith("REQUIRE false"));
        Assert.That(_output.Lines, Is.EqualTo(new[] { "recovered" }));
    }

    [Test]
    public async Task Set_replaces_a_variable_from_inside_loops_and_branches()
    {
        RuntimeResult result = await RunOk("""
            COLLECT 1, 2, 3, 4 INTO [values].
            CALCULATE 0 INTO [total].
            CALCULATE 0 INTO [even].
            FOR EACH [n] IN [values], DO
                SET [total] TO [total] + [n].
                IF [n] % 2 = 0, THEN
                    SET [even] TO [even] + 1.
                END IF.
            END FOR.
            """);

        Assert.That(Variable(result, "total"), Is.EqualTo(10));
        Assert.That(Variable(result, "even"), Is.EqualTo(2));
    }

    [Test]
    public void Set_requires_an_existing_variable_and_protects_loops()
    {
        Assert.That(CheckCodes("SET [missing] TO 1."), Does.Contain("FLU-BIND-245"));
        Assert.That(CheckCodes("COLLECT 1 INTO [xs]. FOR EACH [x] IN [xs], DO SET [x] TO 2. END FOR."), Does.Contain("FLU-BIND-246"));
        Assert.That(CheckCodes("COLLECT 1 INTO [xs]. CALCULATE 0 INTO [sum]. FOR EACH [x] IN [xs], PARALLEL 2, DO SET [sum] TO [sum] + [x]. END FOR."), Does.Contain("FLU-BIND-247"));
        Assert.That(CheckCodes("CALCULATE 1 INTO [n]. SET [n] TO \"text\"."), Does.Contain("FLU-BIND-248"));
    }

    [Test]
    public async Task Set_inside_a_parallel_body_may_change_its_own_locals()
    {
        RuntimeResult result = await RunOk("""
            COLLECT 1, 2, 3 INTO [values].
            FOR EACH [n] IN [values], PARALLEL 3, COLLECT INTO [doubled], DO
                CALCULATE [n] INTO [local].
                SET [local] TO [local] * 2.
                YIELD [local].
            END FOR.
            """);

        Assert.That(Variable(result, "doubled"), Is.EqualTo(new long[] { 2, 4, 6 }).Or.EqualTo(new[] { 2, 4, 6 }));
    }

    [Test]
    public async Task Collect_into_keeps_source_order_for_parallel_loops()
    {
        RuntimeResult result = await RunOk("""
            COLLECT 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 INTO [values].
            FOR EACH [n] IN [values], PARALLEL 6, COLLECT INTO [squares], DO
                YIELD [n] * [n].
            END FOR.
            FOR EACH [n] IN [values], COLLECT INTO [odd], DO
                IF [n] % 2 = 1, THEN
                    YIELD "n[n]".
                END IF.
            END FOR.
            """);

        Assert.That(Variable(result, "squares"), Is.EqualTo(Enumerable.Range(1, 12).Select(x => (decimal)(x * x)).ToArray()));
        Assert.That(Variable(result, "odd"), Is.EqualTo(new[] { "n1", "n3", "n5", "n7", "n9", "n11" }));
    }

    [Test]
    public async Task Yield_in_a_nested_loop_reaches_the_nearest_collecting_loop()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "a", "b" INTO [outer].
            COLLECT "1", "2" INTO [inner].
            FOR EACH [x] IN [outer], COLLECT INTO [pairs], DO
                FOR EACH [y] IN [inner], PARALLEL 2, DO
                    YIELD "[x][y]".
                END FOR.
            END FOR.
            """);

        Assert.That(Variable(result, "pairs"), Is.EqualTo(new[] { "a1", "a2", "b1", "b2" }));
    }

    [Test]
    public void Yield_requires_a_collecting_loop()
    {
        Assert.That(CheckCodes("YIELD 1."), Does.Contain("FLU-BIND-243"));
        CheckResult empty = _engine.Check("COLLECT 1 INTO [xs]. FOR EACH [x] IN [xs], COLLECT INTO [ys], DO SAY \"no yield\". END FOR.");
        Assert.That(empty.Success, Is.True);
        Assert.That(empty.Bound!.Warnings.Select(x => x.Code), Does.Contain("FLU-BIND-244"));
    }

    [Test]
    public async Task Collect_spreads_lists_and_types_empty_lists()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "a", "b" INTO [first].
            COLLECT [first], "c" INTO [joined].
            COLLECT AS TEXT INTO [empty].
            COLLECT 1, 2.5 INTO [mixed].
            """);

        Assert.That(Variable(result, "joined"), Is.EqualTo(new[] { "a", "b", "c" }));
        Assert.That(Variable(result, "empty"), Is.TypeOf<string[]>().And.Empty);
        Assert.That(Variable(result, "mixed"), Is.EqualTo(new[] { 1m, 2.5m }));
        Assert.That(CheckCodes("COLLECT INTO [nothing]."), Does.Contain("FLU-BIND-241"));
    }

    [Test]
    public async Task Aggregates_sum_min_max_and_average()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "a", "bbb", "cc" INTO [words].
            SUM [words] BY Length INTO [chars].
            MIN [words] BY Length INTO [shortest].
            MAX [words] BY Length INTO [longest].
            AVERAGE [words] BY Length INTO [mean].
            COLLECT 4, 1, 7 INTO [numbers].
            MAX [numbers] INTO [top].
            COLLECT AS NUMBER INTO [none].
            SUM [none] INTO [zero].
            AVERAGE [none] INTO [zeroMean].
            """);

        Assert.That(Variable(result, "chars"), Is.EqualTo(6L));
        Assert.That(Variable(result, "shortest"), Is.EqualTo(1));
        Assert.That(Variable(result, "longest"), Is.EqualTo(3));
        Assert.That(Variable(result, "mean"), Is.EqualTo(2m));
        Assert.That(Variable(result, "top"), Is.EqualTo(7m));
        Assert.That(Variable(result, "zero"), Is.EqualTo(0m));
        Assert.That(Variable(result, "zeroMean"), Is.EqualTo(0m));
        Assert.That(CheckCodes("COLLECT \"a\" INTO [xs]. SUM [xs] INTO [bad]."), Does.Contain("FLU-BIND-167"));
    }

    [Test]
    public async Task It_refers_to_the_element_itself_in_item_expressions()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "apple", "banana", "avocado", "apple" INTO [fruit].
            FILTER [fruit] WHERE IT STARTS WITH "a" INTO [a].
            SORT [fruit] BY IT USING DESCENDING INTO [descending].
            DISTINCT [fruit] BY IT INTO [unique].
            FILTER [fruit] WHERE IT.Length > 5 INTO [long].
            """);

        Assert.That(Variable(result, "a"), Is.EqualTo(new[] { "apple", "avocado", "apple" }));
        Assert.That(Variable(result, "descending"), Is.EqualTo(new[] { "banana", "avocado", "apple", "apple" }));
        Assert.That(Variable(result, "unique"), Is.EqualTo(new[] { "apple", "banana", "avocado" }));
        Assert.That(Variable(result, "long"), Is.EqualTo(new[] { "banana", "avocado" }));
    }

    [Test]
    public async Task Item_expressions_can_still_read_outer_variables_with_properties()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "a", "bbb", "cc" INTO [words].
            COLLECT "xx" INTO [probe].
            FILTER [probe] WHERE true INTO [same].
            FOR EACH [p] IN [same], DO
                FILTER [words] WHERE Length = [p.Length] INTO [matching].
                SAY [matching.Length] + " match".
            END FOR.
            """);

        Assert.That(_output.Lines, Is.EqualTo(new[] { "1 match" }));
    }

    [Test]
    public async Task Record_fields_are_typed_by_their_declaration()
    {
        RuntimeResult result = await RunOk("""
            DEFINE RECORD PERSON, NAME AS TEXT, AGE AS INTEGER.
            DEFINE FUNCTION OLDER, FOR [p] AS PERSON, RETURNING PERSON, DO
                MAKE PERSON [p.NAME], [p.AGE] + 1 INTO [q].
                RETURN [q].
            END FUNCTION.
            MAKE PERSON "Ada", 36 INTO [ada].
            MAKE PERSON "Alan", 41 INTO [alan].
            TRANSFORM [ada.NAME] USING UPPER INTO [upper].
            OLDER FOR [ada] INTO [older].
            COLLECT [ada], [alan] INTO [people].
            FILTER [people] WHERE AGE > 40 INTO [senior].
            SORT [people] BY AGE USING DESCENDING INTO [byAge].
            SUM [people] BY AGE INTO [years].
            FOR EACH [p] IN [byAge], COLLECT INTO [names], DO
                YIELD [p.NAME].
            END FOR.
            """);

        Assert.That(Variable(result, "upper"), Is.EqualTo("ADA"));
        Assert.That(((FluRecord)Variable(result, "older")!).Get("AGE"), Is.EqualTo(37));
        Assert.That(((FluRecord[])Variable(result, "senior")!).Select(x => x.Get("NAME")), Is.EqualTo(new[] { "Alan" }));
        Assert.That(Variable(result, "years"), Is.EqualTo(77L));
        Assert.That(Variable(result, "names"), Is.EqualTo(new[] { "Alan", "Ada" }));
    }

    [Test]
    public void Record_field_errors_are_reported_at_bind_time()
    {
        const string declarations = "DEFINE RECORD PERSON, NAME AS TEXT. DEFINE RECORD CITY, NAME AS TEXT. MAKE PERSON \"Ada\" INTO [ada]. MAKE CITY \"Paris\" INTO [paris].";
        Assert.That(CheckCodes(declarations + " SAY [ada.NAEM]."), Does.Contain("FLU-BIND-235"));
        Assert.That(CheckCodes(declarations + " COLLECT [ada] INTO [people]. FILTER [people] WHERE NAEM = \"x\" INTO [none]."), Does.Contain("FLU-BIND-150"));
        Assert.That(CheckCodes(declarations + " DEFINE TASK GREET, FOR [p] AS PERSON, RETURNING NONE, DO SAY [p.NAME]. END TASK. GREET FOR [paris]."), Does.Contain("FLU-BIND-236"));
    }

    [Test]
    public async Task Properties_inherited_by_interfaces_are_visible()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "a", "b", "a", "a", "c", "b" INTO [letters].
            GROUP [letters] BY IT INTO [groups].
            SORT [groups] BY Items.Count USING DESCENDING INTO [ranked].
            FOR EACH [g] IN [ranked], COLLECT INTO [summary], DO
                YIELD "[g.Key]=[g.Items.Count]".
            END FOR.
            """);

        Assert.That(Variable(result, "summary"), Is.EqualTo(new[] { "a=3", "b=2", "c=1" }));
    }

    [Test]
    public async Task Runtime_text_resolves_to_files_directories_and_enums()
    {
        string directory = Path.Combine(Path.GetTempPath(), "flunet-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var state = new RuntimeState();
            state.SetVariable("dir", directory.Replace('\\', '/'));
            RuntimeResult result = await _engine.RunAsync("""
                SAVE "hello" TO {[dir]/note.txt}.
                CALCULATE "[dir]/note.txt" INTO [file].
                CHECK IF [file] EXISTS INTO [exists].
                GET TEXT FROM [file] INTO [lines].
                SAVE TEXT "copy" TO "[dir]/note [1].txt".
                LIST FILES IN [dir] INTO [files].
                COUNT [files] INTO [count].
                CALCULATE "DESCENDING" INTO [direction].
                SORT [files] BY Name USING [direction] INTO [sorted].
                """, state);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics.Select(x => $"{x.Code}: {x.Message}")));
            Assert.That(Variable(result, "exists"), Is.EqualTo(true));
            Assert.That(Variable(result, "lines"), Is.EqualTo(new[] { "hello" }));
            Assert.That(Variable(result, "count"), Is.EqualTo(2));
            Assert.That(((FileInfo[])Variable(result, "sorted")!).Select(x => x.Name), Is.EqualTo(new[] { "note.txt", "note [1].txt" }));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Unresolvable_runtime_text_fails_with_its_own_code()
    {
        RuntimeResult result = await _engine.RunAsync("COLLECT 2, 1 INTO [xs]. CALCULATE \"SIDEWAYS\" INTO [direction]. SORT [xs] BY IT USING [direction] INTO [sorted].");

        Assert.That(result.Diagnostics.Single().Code, Is.EqualTo("FLU-RUN-032"));
        Assert.That(result.Diagnostics.Single().Message, Does.Contain("SIDEWAYS"));
    }

    [Test]
    public void Runtime_text_ties_ask_for_a_qualifier()
    {
        CheckResult check = _engine.Check("CALCULATE \"target\" INTO [where]. SAVE \"x\" TO [where].");

        Assert.That(check.Success, Is.False);
        Assert.That(check.Bound!.Errors.Single(x => x.Code == "FLU-BIND-011").Message, Does.Contain("ENV").And.Contain("TEXT"));
    }

    [Test]
    public async Task Brackets_without_a_variable_name_are_plain_text()
    {
        CheckResult parse = _engine.Check("SAY \"- [ ] open\".");
        Assert.That(parse.Success, Is.True);
        Assert.That(((PipelineNode)parse.Parse.Script.Statements[0]).Stages[0] is SentenceNode { Clauses: [{ Values: [LiteralExpression { Value: "- [ ] open" }] }] }, Is.True);

        await RunOk("SAY \"- \\[x\\] done and [ ] open\".");
        Assert.That(_output.Lines, Is.EqualTo(new[] { "- [x] done and [ ] open" }));
    }

    [Test]
    public void Undefined_interpolations_point_at_the_variable_and_suggest_escaping()
    {
        CheckResult check = _engine.Check("SAY \"- [x] done\".");

        Assert.That(check.Success, Is.False);
        var undefined = check.Bound!.Errors.First();
        Assert.That(undefined.Code, Is.EqualTo("FLU-BIND-135"));
        Assert.That(undefined.Message, Does.Contain("[x]").And.Contain("\\["));
    }

    [Test]
    public void A_failed_statement_does_not_cascade_into_statements_that_use_its_result()
    {
        string[] codes = CheckCodes("COLLECT \"- [x] a\" INTO [lines]. FILTER [lines] WHERE IT STARTS WITH \"x\" INTO [done]. COUNT [done] INTO [n]. SAY [n] + [missing].");

        Assert.That(codes.Count(x => x == "FLU-BIND-135"), Is.EqualTo(2), string.Join(", ", codes));
        Assert.That(codes, Does.Not.Contain("FLU-BIND-120"));
        CheckResult check = _engine.Check("COLLECT \"- [x] a\" INTO [lines]. FILTER [lines] WHERE IT STARTS WITH \"x\" INTO [done]. SAY [missing].");
        Assert.That(check.Bound!.Errors.Select(x => x.Message), Has.Some.Contains("[x]").And.Some.Contains("[missing]").And.None.Contains("[lines]"));
    }

    [Test]
    public void Lexer_keeps_hyphenated_words_globs_and_negative_numbers()
    {
        IReadOnlyList<SyntaxToken> tokens = new ClassicLexer().Lex("utf-8 *x -1 [a]-1 [a] * 2 3 -4 3 - 4 [a] -1");
        Assert.That(tokens.Where(x => x.Kind != TokenKind.End).Select(x => $"{x.Kind}:{x.Text}"), Is.EqualTo(new[]
        {
            "Word:utf-8", "Word:*x", "Number:-1", "Variable:[a]", "Operator:-", "Number:1", "Variable:[a]", "Operator:*", "Number:2",
            "Number:3", "Number:-4", "Number:3", "Operator:-", "Number:4", "Variable:[a]", "Number:-1"
        }));
    }

    [Test]
    public void Formatter_renders_new_syntax_canonically_and_keeps_grouping()
    {
        const string source = """
            COLLECT 1, 2 AS NUMBER INTO [xs].
            CALCULATE [a] - ([b] - [c]) INTO [d].
            FOR EACH [x] IN [xs], PARALLEL 2, COLLECT INTO [ys], DO
                SET [d] TO [d] + 1.
                YIELD [x] * 2.
            END FOR.
            SUM [xs] BY IT INTO [total].
            SAVE "q" TO {[d]/x.txt}.
            SAY "\[x] literal".
            """;
        ParseResult parsed = _engine.Parse(source);
        Assert.That(parsed.Success, Is.True);

        string canonical = _engine.Format(parsed.Script);
        Assert.That(canonical, Does.Contain("CALCULATE [a] - ([b] - [c]) INTO [d]."));
        Assert.That(canonical, Does.Contain("FOR EACH [x] IN [xs], PARALLEL 2, COLLECT INTO [ys], DO"));
        Assert.That(canonical, Does.Contain("SET [d] TO [d] + 1."));
        Assert.That(canonical, Does.Contain("YIELD [x] * 2."));
        Assert.That(canonical, Does.Contain("SAVE \"q\" TO {[d]/x.txt}."));
        Assert.That(canonical, Does.Contain("SAY \"\\[x\\] literal\"."));
        Assert.That(_engine.Format(_engine.Parse(canonical).Script), Is.EqualTo(canonical));
    }

    [Test, CancelAfter(10_000)]
    public void Recovery_from_a_stray_token_terminates()
    {
        Assert.That(_engine.Parse("SAY \"a\"..").Success, Is.False);
        Assert.That(_engine.Parse("COLLECT 1 INTO [n]. FILTER [n] WHERE IT ) INTO [m].").Success, Is.False);
    }

    [Test]
    public async Task Selectors_and_amounts_are_whole_expressions()
    {
        RuntimeResult result = await RunOk("""
            COLLECT 3, 1, 2 INTO [n].
            SORT [n] BY IT * -1 INTO [descending].
            SUM [n] BY IT * 2 INTO [doubled].
            COUNT [n] INTO [count].
            TAKE [count] - 1 FROM [n] INTO [firstTwo].
            MAX [n] BY (IT % 3) INTO [maxRest].
            """);

        Assert.That(Variable(result, "descending"), Is.EqualTo(new[] { 3m, 2m, 1m }));
        Assert.That(Variable(result, "doubled"), Is.EqualTo(12m));
        Assert.That(Variable(result, "firstTwo"), Is.EqualTo(new[] { 3m, 1m }));
        Assert.That(Variable(result, "maxRest"), Is.EqualTo(2m));
        string canonical = _engine.Format(_engine.Parse("MAX [items] BY (Size * 2) INTO [mx]. TAKE (1 + 1) FROM [items] INTO [two].").Script);
        Assert.That(_engine.Parse(canonical).Success, Is.True, canonical);
        Assert.That(_engine.Format(_engine.Parse(canonical).Script), Is.EqualTo(canonical));
    }

    [Test]
    public async Task Collect_as_a_type_still_spreads_lists()
    {
        RuntimeResult result = await RunOk("""
            COLLECT "a", "b" INTO [names].
            COLLECT [names], "c" AS TEXT INTO [all].
            COLLECT 1, 2 INTO [numbers].
            COLLECT [numbers], "x" AS TEXT INTO [labels].
            """);

        Assert.That(Variable(result, "all"), Is.EqualTo(new[] { "a", "b", "c" }));
        Assert.That(Variable(result, "labels"), Is.EqualTo(new[] { "1", "2", "x" }));
    }

    [Test]
    public void It_is_the_innermost_loop_element()
    {
        const string script = """
            COLLECT 1, 2 INTO [nums].
            COLLECT "a", "b" INTO [words].
            FOR EACH [n] IN [nums], DO
                FOR EACH [w] IN [words], DO
                    CALCULATE IT * 2 INTO [d].
                END FOR.
            END FOR.
            """;
        Assert.That(CheckCodes(script), Does.Contain("FLU-BIND-158"));
        Assert.That(_engine.Check(script.Replace("IT * 2", "IT + \"!\"")).Success, Is.True);
    }

    [Test]
    public async Task Cancelled_parallel_iterations_do_not_lend_their_location_to_later_failures()
    {
        string script = """
            DEFINE FUNCTION PICK, WHAT [x] AS NUMBER, RETURNING NUMBER, DO
                COLLECT 1, 2, 3, 4 INTO [nums].
                FOR EACH [n] IN [nums], PARALLEL 4, DO
                    IF [n] = 4, THEN
                        RETURN [n].
                    END IF.
                    GET NOW INTO [now].
                    PARSE DURATION FROM "00:00:05" INTO [d].
                    WAIT UNTIL [now] + [d].
                END FOR.
                RETURN 0.
            END FUNCTION.
            PICK 1 INTO [r].
            CALCULATE 1 / 0 INTO [z].
            """.Replace("\r\n", "\n");
        RuntimeResult result = await _engine.RunAsync(script);

        RuntimeDiagnostic failure = result.Diagnostics.Single();
        Assert.That(failure.Code, Is.EqualTo("FLU-RUN-051"));
        Assert.That(script.Substring(failure.Span!.Value.Start, failure.Span.Value.Length), Does.StartWith("CALCULATE 1 / 0"));
    }

    [Test]
    public async Task Braces_interpolate_variables_and_accept_escaped_brackets()
    {
        RuntimeResult result = await RunOk("""
            CALCULATE "big" INTO [size].
            SAY {page\[size\]=10}.
            SAY {page[size]}.
            """);
        Assert.That(_output.Lines, Is.EqualTo(new[] { "page[size]=10", "pagebig" }));
        Assert.That(CheckCodes("SAY {page[size]=10}."), Does.Contain("FLU-BIND-135"));
    }

    [Test]
    public void Canonical_text_escapes_brackets_next_to_interpolations()
    {
        foreach (string source in new[] { "CALCULATE \"v\" INTO [x]. SAY \"a \\[[x]\\] b\".", "CALCULATE \"v\" INTO [x]. SAY {a\\[[x]\\]b}." })
        {
            string canonical = _engine.Format(_engine.Parse(source).Script);
            Assert.That(_engine.Format(_engine.Parse(canonical).Script), Is.EqualTo(canonical), canonical);
            Assert.That(_engine.Parse(canonical).Script.Statements, Has.Count.EqualTo(2), canonical);
        }
        Assert.That(_engine.Format(_engine.Parse("SAY {a\\[1\\]}.").Script, "SAY {a\\[1\\]}."), Does.Contain("{a\\[1\\]}"));
    }

    [Test]
    public async Task Decimal_literals_keep_arithmetic_decimal_and_dates_move_by_days()
    {
        RuntimeResult result = await RunOk("""
            CALCULATE 3 * 1.0 INTO [scaled].
            PARSE DATE FROM "2026-01-31" INTO [start].
            PARSE DATE FROM "2026-03-01" INTO [end].
            CALCULATE [end] - [start] INTO [span].
            PARSE DURATION FROM "2.00:00:00" INTO [twoDays].
            CALCULATE [start] + [twoDays] INTO [later].
            """);

        Assert.That(Variable(result, "scaled"), Is.TypeOf<decimal>());
        Assert.That(Variable(result, "span"), Is.EqualTo(TimeSpan.FromDays(29)));
        Assert.That(Variable(result, "later"), Is.EqualTo(new DateOnly(2026, 2, 2)));
        RuntimeResult partial = await _engine.RunAsync("PARSE DATE FROM \"2026-01-31\" INTO [d]. PARSE DURATION FROM \"01:00:00\" INTO [h]. CALCULATE [d] + [h] INTO [x].");
        Assert.That(partial.Diagnostics.Single().Code, Is.EqualTo("FLU-RUN-050"));
    }

    [Test]
    public void Statements_reading_a_failed_result_keep_their_own_independent_errors()
    {
        string[] codes = CheckCodes("CALCULATE \"a\" - 1 INTO [bad]. CALCULATE [bad] + 1 INTO [worse]. FROBNICATE [bad] INTO [x].");

        Assert.That(codes, Does.Contain("FLU-BIND-158"));
        Assert.That(codes.Count(x => x == "FLU-BIND-158"), Is.EqualTo(1), string.Join(", ", codes));
        Assert.That(codes, Does.Contain("FLU-BIND-001"));
        Assert.That(codes, Does.Not.Contain("FLU-BIND-135"));
    }

    [Test]
    public void Unqualified_sentences_take_the_unqualified_overload_for_runtime_text()
    {
        CheckResult file = _engine.Check("CALCULATE \"x/a.txt\" INTO [d]. DELETE AT [d] INTO [r].");
        Assert.That(file.Success, Is.True, string.Join("; ", file.Bound!.Errors.Select(x => x.Message)));
        Assert.That(_engine.Check("CALCULATE \"x\" INTO [d]. DELETE DIRECTORY AT [d] INTO [r].").Success, Is.True);
    }

    [Test]
    public async Task Locks_for_several_paths_are_taken_once_each_in_a_fixed_order()
    {
        string a = Path.Combine(Path.GetTempPath(), "flunet-a.txt");
        string b = Path.Combine(Path.GetTempPath(), "flunet-b.txt");
        using (await FileWriteLock.AcquireAllAsync([b, a, a]))
        {
            Task<IDisposable> waiting = FileWriteLock.AcquireAllAsync([a, b]).AsTask();
            await Task.Delay(50);
            Assert.That(waiting.IsCompleted, Is.False);
            _ = waiting.ContinueWith(task => task.Result.Dispose(), TaskScheduler.Default);
        }
        using IDisposable again = await FileWriteLock.AcquireAllAsync([a, b]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class CapturingOutput : IOutputWriter
    {
        public List<string> Lines { get; } = [];
        public ValueTask WriteLineAsync(string text, CancellationToken cancellationToken = default)
        {
            lock (Lines)
                Lines.Add(text);
            return ValueTask.CompletedTask;
        }
    }
}
