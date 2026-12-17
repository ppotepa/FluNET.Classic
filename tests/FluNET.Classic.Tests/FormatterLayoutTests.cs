using FluNET.Classic.Hosting;
using FluNET.Classic.Runtime;
using FluNET.Classic.Syntax;
using FluNET.Classic.Tooling;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace FluNET.Classic.Tests;

public sealed class FormatterLayoutTests
{
    private static string Lines(params string[] lines) => string.Join(Environment.NewLine, lines);

    [Test]
    public void Blank_lines_between_statements_are_kept_once_and_never_invented()
    {
        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        string source = "# setup\nCHECK IF true INTO [ok].\n\n\n\nCHECK IF false INTO [no].\nCHECK IF true.\n  \t\n# next section\nIF [ok] IS true, THEN\n    CHECK IF true.\n\n\n    CHECK IF false.\n    CHECK IF true.\nEND IF.\n";

        string formatted = engine.Format(source);

        Assert.That(formatted, Is.EqualTo(Lines(
            "# setup",
            "CHECK IF true INTO [ok].",
            "",
            "CHECK IF false INTO [no].",
            "CHECK IF true.",
            "",
            "# next section",
            "IF [ok] IS true, THEN",
            "    CHECK IF true.",
            "",
            "    CHECK IF false.",
            "    CHECK IF true.",
            "END IF.")));
        Assert.That(engine.Format(formatted), Is.EqualTo(formatted));
    }

    [Test]
    public void Blank_lines_are_kept_with_crlf_sources_and_trailing_comments()
    {
        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        string source = "CHECK IF true INTO [ok]. # trailing\r\n\r\n\r\nCHECK IF false.\r\n";

        string formatted = engine.Format(source);

        Assert.That(formatted, Is.EqualTo(Lines("CHECK IF true INTO [ok].", "# trailing", "", "CHECK IF false.")));
        Assert.That(engine.Format(formatted), Is.EqualTo(formatted));
    }

    [Test]
    public void String_literals_are_emitted_exactly_as_written()
    {
        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        string source = "SAY \"first line\nsecond [name] line\\twith \\\"escapes\\\"\".\nFOR EACH [x] IN [xs], DO\n    SAY 'single\n  quoted\\n'.\n    SAY \"[x.Name]\\n\".\nEND FOR.\n";

        string formatted = engine.Format(source);

        Assert.That(formatted, Is.EqualTo(Lines(
            "SAY \"first line\nsecond [name] line\\twith \\\"escapes\\\"\".",
            "FOR EACH [x] IN [xs], DO",
            "    SAY 'single\n  quoted\\n'.",
            "    SAY \"[x.Name]\\n\".",
            "END FOR.")));
        Assert.That(engine.Format(formatted), Is.EqualTo(formatted));
    }

    [Test]
    public void Nested_blocks_do_not_indent_multi_line_string_continuations()
    {
        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        string source = "IF true IS true, THEN\nFOR EACH [x] IN [xs], DO\nSAY \"top\n    kept as written\n\".\nEND FOR.\nEND IF.";

        string formatted = engine.Format(source);

        Assert.That(formatted, Is.EqualTo(Lines(
            "IF true IS true, THEN",
            "    FOR EACH [x] IN [xs], DO",
            "        SAY \"top\n    kept as written\n\".",
            "    END FOR.",
            "END IF.")));
        Assert.That(engine.Format(formatted), Is.EqualTo(formatted));
    }

    [Test]
    public void Formatting_without_source_keeps_the_canonical_rendering()
    {
        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        string source = "SAY 'a\nb'.\n\nSAY \"c\".";
        ScriptNode script = engine.Parse(source).Script;

        Assert.That(engine.Format(script), Is.EqualTo(Lines("SAY \"a\\nb\".", "SAY \"c\".")));
        Assert.That(engine.Format(script, source), Is.EqualTo(Lines("SAY 'a\nb'.", "", "SAY \"c\".")));
    }

    [Test]
    public void Verbatim_text_is_used_only_when_the_span_covers_a_quoted_string()
    {
        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        ScriptNode script = engine.Parse("SAY 'x'.").Script;

        // Same spans, but the text under the literal is no longer a quoted string token.
        Assert.That(engine.Format(script, "SAY (x)."), Is.EqualTo("SAY \"x\"."));
        Assert.That(engine.Format(script, "SAY 'x'."), Is.EqualTo("SAY 'x'."));
    }

    [Test]
    public void Document_service_formatting_keeps_blank_lines_and_strings()
    {
        using ServiceProvider host = FluNetHost.Create();
        ClassicDocumentService documents = host.GetRequiredService<ClassicDocumentService>();
        string source = "SAY \"a\nb\".\n\n\nSAY \"c\".";

        Assert.That(documents.Format(source), Is.EqualTo(Lines("SAY \"a\nb\".", "", "SAY \"c\".")));
    }

    [TestCase("demo")]
    [TestCase("docs/examples")]
    public void Shipped_programs_format_idempotently_and_keep_their_blank_lines(string folder)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, folder);
        string[] files = Directory.GetFiles(directory, "*.flu").OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.That(files, Is.Not.Empty, $"No programs were copied to {directory}.");

        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        foreach (string file in files)
        {
            string source = File.ReadAllText(file);
            string formatted = engine.Format(source);

            Assert.That(engine.Format(formatted), Is.EqualTo(formatted), $"Formatter is not idempotent for {Path.GetFileName(file)}.");
            Assert.That(BlankLineRuns(formatted), Is.EqualTo(BlankLineRuns(source)), $"Blank-line layout changed for {Path.GetFileName(file)}.");
        }
    }

    private static int BlankLineRuns(string text)
    {
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        int runs = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]) && !string.IsNullOrWhiteSpace(lines[i - 1]))
                runs++;
        }
        return runs;
    }
}
