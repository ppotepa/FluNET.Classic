using FluNET.Classic.Binding;
using FluNET.Classic.Hosting;
using FluNET.Classic.Runtime;
using FluNET.Classic.Syntax;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace FluNET.Classic.Tests;

public sealed class DiagnosticLocationTests
{
    [TestCase("\n")]
    [TestCase("\r\n")]
    public void Line_map_reports_the_same_positions_for_lf_and_crlf(string newline)
    {
        string text = $"SAY \"a\".{newline}{newline}  SAY \"b\".{newline}";
        var map = new SourceLineMap(text);

        Assert.That(map.LineCount, Is.EqualTo(4));
        Assert.That(map.GetPosition(0), Is.EqualTo(new SourceLinePosition(0, 0)));
        Assert.That(map.GetPosition(text.IndexOf("SAY \"b\"", StringComparison.Ordinal)), Is.EqualTo(new SourceLinePosition(2, 2)));
        Assert.That(map.GetPosition(text.IndexOf(newline, StringComparison.Ordinal)), Is.EqualTo(new SourceLinePosition(0, 8)), "The line terminator sits after the last character of its line.");
        Assert.That(map.GetPosition(text.Length), Is.EqualTo(new SourceLinePosition(3, 0)));
        Assert.That(map.GetPosition(text.Length + 10), Is.EqualTo(new SourceLinePosition(3, 0)), "Offsets past the end are clamped.");
        Assert.That(map.GetPosition(-5), Is.EqualTo(new SourceLinePosition(0, 0)));
    }

    [TestCase("\n")]
    [TestCase("\r\n")]
    public void Line_map_converts_positions_back_to_offsets(string newline)
    {
        string text = $"SAY \"a\".{newline}  SAY \"b\".";
        var map = new SourceLineMap(text);

        for (int offset = 0; offset <= text.Length; offset++)
        {
            if (newline == "\r\n" && offset < text.Length && text[offset] == '\n')
                continue; // the '\n' of a CRLF pair shares the position of its '\r'
            Assert.That(map.GetOffset(map.GetPosition(offset)), Is.EqualTo(offset), $"offset {offset}");
        }
        Assert.That(map.GetOffset(new SourceLinePosition(0, 99)), Is.EqualTo(8), "Characters past the line end clamp before the terminator.");
        Assert.That(map.GetOffset(new SourceLinePosition(99, 0)), Is.EqualTo(text.Length - 10));
    }

    [Test]
    public void Positions_are_one_based_for_display()
    {
        var position = new SourceLinePosition(0, 0);

        Assert.That((position.DisplayLine, position.DisplayColumn), Is.EqualTo((1, 1)));
    }

    [Test]
    public void Combined_offsets_map_back_to_the_owning_file_line_and_column()
    {
        SourceComposition sources = SourceComposition.Create(SourceOrigin.Project,
        [
            new SourceDocument("lib/a.flu", "# library\r\nSAY \"a\".\r\n"),
            new SourceDocument("lib/b.flu", "SAY \"b\".\r\n\r\n   SAY \"b2\"."),
            new SourceDocument("main.flu", "SAY \"main\".\n\tSAY \"m2\".\n")
        ]);

        Assert.That(Locate(sources, "SAY \"a\""), Is.EqualTo("lib/a.flu(2,1)"));
        Assert.That(Locate(sources, "SAY \"b\""), Is.EqualTo("lib/b.flu(1,1)"));
        Assert.That(Locate(sources, "SAY \"b2\""), Is.EqualTo("lib/b.flu(3,4)"));
        Assert.That(Locate(sources, "SAY \"main\""), Is.EqualTo("main.flu(1,1)"));
        Assert.That(Locate(sources, "SAY \"m2\""), Is.EqualTo("main.flu(2,2)"));
        Assert.That(sources.GetLocation(sources.Text.Length).ToString(), Is.EqualTo("main.flu(3,1)"));
    }

    [Test]
    public void Separator_offsets_belong_to_the_end_of_the_preceding_document()
    {
        SourceComposition sources = SourceComposition.Create(SourceOrigin.Project,
        [
            new SourceDocument("a.flu", "SAY \"a\"."),
            new SourceDocument("b.flu", "SAY \"b\".")
        ]);
        int separator = sources.Segments[0].End;

        SourceLocation location = sources.GetLocation(separator);

        Assert.That(sources.Text[separator], Is.EqualTo('\n'));
        Assert.That(location.Document.Name, Is.EqualTo("a.flu"));
        Assert.That((location.Line, location.Column, location.Offset), Is.EqualTo((1, 9, 8)));
        Assert.That(sources.GetLocation(separator + 1).ToString(), Is.EqualTo("b.flu(1,1)"));
    }

    [Test]
    public void Binding_diagnostics_are_reported_in_the_file_that_contains_them_with_candidates()
    {
        SourceComposition sources = SourceComposition.Create(SourceOrigin.Project,
        [
            new SourceDocument("lib.flu", "SAY \"ok\".\r\n"),
            new SourceDocument("main.flu", "SAY \"ok\".\r\n  SAY 1 2 3 FROM.\r\n")
        ]);
        using ServiceProvider host = FluNetHost.Create();

        CheckResult check = host.GetRequiredService<ClassicEngine>().Check(sources.Text);
        IReadOnlyList<string> lines = FluNetDiagnosticFormatter.Format(sources, check);

        Assert.That(check.Success, Is.False);
        Assert.That(lines[0], Is.EqualTo("main.flu(2,3): FLU-BIND-010: No overload of SAY matches this sentence."));
        BindingDiagnostic diagnostic = check.Bound!.Diagnostics.Single();
        Assert.That(lines.Skip(1), Is.EqualTo(diagnostic.Candidates!.Select(x => "    " + x)));
        Assert.That(lines, Has.Count.GreaterThan(1));
    }

    [Test]
    public void Parse_diagnostics_are_located_and_inline_scripts_use_the_inline_name()
    {
        SourceComposition sources = SourceComposition.FromText("SAY \"a\".\nSAY {unterminated.");
        using ServiceProvider host = FluNetHost.Create();

        CheckResult check = host.GetRequiredService<ClassicEngine>().Check(sources.Text);
        IReadOnlyList<string> lines = FluNetDiagnosticFormatter.Format(sources, check);

        Assert.That(check.Parse.Success, Is.False);
        Assert.That(lines, Is.Not.Empty);
        Assert.That(lines, Has.All.StartWith("<inline>(2,"));
    }

    [Test]
    public void Check_output_lists_warnings_after_errors_with_a_warning_marker()
    {
        SourceComposition sources = SourceComposition.FromText("COLLECT 1 INTO [xs].\nFOR EACH [x] IN [xs], COLLECT INTO [ys], DO\n    SAY \"no yield\".\nEND FOR.");
        using ServiceProvider host = FluNetHost.Create();

        CheckResult check = host.GetRequiredService<ClassicEngine>().Check(sources.Text);
        IReadOnlyList<string> lines = FluNetDiagnosticFormatter.Format(sources, check);

        Assert.That(check.Success, Is.True);
        Assert.That(lines, Is.EqualTo(new[] { "<inline>(2,1): warning FLU-BIND-244: FOR EACH ..., COLLECT INTO [ys] has no YIELD; the list is always empty." }));
    }

    [Test]
    public async Task Runtime_results_carry_the_span_of_static_diagnostics()
    {
        SourceComposition sources = SourceComposition.Create(SourceOrigin.Project,
        [
            new SourceDocument("lib.flu", "SAY \"ok\"."),
            new SourceDocument("main.flu", "\r\n\r\n    FROBNICATE \"x\".")
        ]);
        using ServiceProvider host = FluNetHost.Create();

        RuntimeResult result = await host.GetRequiredService<ClassicEngine>().RunAsync(sources.Text);
        RuntimeDiagnostic diagnostic = result.Diagnostics.Single();

        Assert.That(diagnostic.Span, Is.Not.Null);
        Assert.That(FluNetDiagnosticFormatter.Format(sources, diagnostic).Single(), Is.EqualTo("main.flu(3,5): FLU-BIND-001: Unknown verb 'FROBNICATE'."));
    }

    [Test]
    public async Task Parse_failures_in_a_run_carry_their_span()
    {
        SourceComposition sources = SourceComposition.FromText("SAY [unterminated.");
        using ServiceProvider host = FluNetHost.Create();

        RuntimeResult result = await host.GetRequiredService<ClassicEngine>().RunAsync(sources.Text);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics, Has.All.Matches<RuntimeDiagnostic>(x => x.Span is not null));
        Assert.That(FluNetDiagnosticFormatter.Format(sources, result.Diagnostics[0]).Single(), Does.StartWith("<inline>(1,"));
    }

    [Test]
    public void Runtime_diagnostics_without_a_span_have_no_location_prefix()
    {
        SourceComposition sources = SourceComposition.FromText("SAY \"x\".");

        Assert.That(FluNetDiagnosticFormatter.Format(sources, new RuntimeDiagnostic("FLU-RUN-001", "boom")).Single(), Is.EqualTo("FLU-RUN-001: boom"));
        Assert.That(FluNetDiagnosticFormatter.Format(sources, new RuntimeDiagnostic("FLU-RUN-001", "boom", new TextSpan(4, 3))).Single(), Is.EqualTo("<inline>(1,5): FLU-RUN-001: boom"));
    }

    [Test]
    public void Candidate_lists_are_capped_with_a_remainder_line()
    {
        string[] candidates = Enumerable.Range(1, 11).Select(x => $"SAY(overload {x}): rejected").ToArray();

        IReadOnlyList<string> capped = FluNetDiagnosticFormatter.FormatCandidates(candidates);
        IReadOnlyList<string> all = FluNetDiagnosticFormatter.FormatCandidates(candidates.Take(8).ToArray());

        Assert.That(capped, Has.Count.EqualTo(FluNetDiagnosticFormatter.DefaultCandidateLimit + 1));
        Assert.That(capped[0], Is.EqualTo("    SAY(overload 1): rejected"));
        Assert.That(capped[^1], Is.EqualTo("    ... and 3 more"));
        Assert.That(all, Has.Count.EqualTo(8));
        Assert.That(all, Has.None.Contains("more"));
    }

    [TestCase("SAY \"hi\".", true)]
    [TestCase("GET NOW.", false)]
    [TestCase("SAY \"a\".\nGET NOW.", false)]
    [TestCase("GET NOW.\nSAY \"a\". # trailing comment", true)]
    [TestCase("TRANSFORM \"x\" USING UPPER INTO [u], THEN SAY [u].", true)]
    [TestCase("SAY \"a\", THEN TRANSFORM USING UPPER.", false)]
    public void Run_output_detects_programs_that_end_with_say(string source, bool endsWithSay)
    {
        using ServiceProvider host = FluNetHost.Create();
        CheckResult check = host.GetRequiredService<ClassicEngine>().Check(source);

        Assert.That(check.Success, Is.True, string.Join("; ", FluNetDiagnosticFormatter.Format(SourceComposition.FromText(source), check)));
        Assert.That(FluNetRunOutput.EndsWithSay(check.Bound), Is.EqualTo(endsWithSay));
        Assert.That(FluNetRunOutput.ShouldEchoResult(SourceOrigin.Inline, "value", check.Bound), Is.EqualTo(!endsWithSay));
    }

    [Test]
    public void Only_inline_runs_with_a_value_echo_the_result()
    {
        Assert.That(FluNetRunOutput.ShouldEchoResult(SourceOrigin.Inline, "value", null), Is.True);
        Assert.That(FluNetRunOutput.ShouldEchoResult(SourceOrigin.Inline, null, null), Is.False);
        Assert.That(FluNetRunOutput.ShouldEchoResult(SourceOrigin.File, "value", null), Is.False);
        Assert.That(FluNetRunOutput.ShouldEchoResult(SourceOrigin.Project, "value", null), Is.False);
    }

    private static string Locate(SourceComposition sources, string fragment) =>
        sources.GetLocation(sources.Text.IndexOf(fragment, StringComparison.Ordinal)).ToString();
}
