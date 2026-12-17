using FluNET.Classic.Hosting;
using FluNET.Classic.Runtime;
using FluNET.Classic.Standard.Text;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace FluNET.Classic.Tests;

public sealed class ProjectSourcesTests
{
    [Test]
    public void Project_sources_compose_in_manifest_order_with_the_entry_last()
    {
        using var project = TempProject.Create(
            """{ "entry": "main.flu", "sources": ["lib/b.flu", "main.flu", "a.flu", "lib/b.flu"] }""",
            ("main.flu", "SAY \"main\"."),
            ("a.flu", "SAY \"a\"."),
            ("lib/b.flu", "SAY \"b\"."));

        FluNetProject loaded = FluNetProjectLoader.Load(project.Root);
        SourceComposition sources = SourceComposition.FromProject(loaded);

        Assert.That(sources.Origin, Is.EqualTo(SourceOrigin.Project));
        Assert.That(sources.Documents.Select(x => x.Name.Replace('\\', '/')), Is.EqualTo(new[] { "lib/b.flu", "a.flu", "main.flu" }));
        Assert.That(sources.Documents.Select(x => x.FilePath), Is.EqualTo(SourceComposition.ProgramOrder(loaded)));
        Assert.That(sources.Text, Is.EqualTo("SAY \"b\".\nSAY \"a\".\nSAY \"main\"."));
        Assert.That(sources.Segments.Select(x => x.Start), Is.EqualTo(new[] { 0, 9, 18 }));
    }

    [Test]
    public void Project_document_names_are_relative_to_the_display_root()
    {
        using var project = TempProject.Create("""{ "entry": "main.flu", "sources": ["lib.flu"] }""", ("main.flu", "SAY \"x\"."), ("lib.flu", "SAY \"y\"."));

        SourceComposition sources = SourceComposition.FromProject(FluNetProjectLoader.Load(project.Root), Path.GetDirectoryName(project.Root));

        string folder = Path.GetFileName(project.Root);
        Assert.That(sources.Documents.Select(x => x.Name), Is.EqualTo(new[] { Path.Combine(folder, "lib.flu"), Path.Combine(folder, "main.flu") }));
    }

    [Test]
    public async Task Library_definitions_are_visible_to_the_entry_and_library_statements_run_first()
    {
        using var project = TempProject.Create(
            """{ "entry": "main.flu", "sources": ["lib.flu"], "modules": { "standard": "1.0.0" } }""",
            ("lib.flu", "DEFINE FUNCTION SHOUT, WHAT [v] AS TEXT, RETURNING TEXT, DO TRANSFORM [v] USING UPPER INTO [u]. RETURN [u]. END FUNCTION.\r\nSAY \"library loaded\".\r\n# no trailing newline after this comment"),
            ("main.flu", "SHOUT \"from lib\" INTO [x]. SAY [x]."));
        var output = new RecordingOutputWriter();
        using ServiceProvider host = FluNetHost.Create(configure: services => services.AddSingleton<IOutputWriter>(output));
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();

        SourceComposition sources = SourceComposition.FromProject(FluNetProjectLoader.Load(project.Root));
        RuntimeResult result = await engine.RunAsync(sources.Text);

        Assert.That(result.Diagnostics, Is.Empty, string.Join("; ", result.Diagnostics.Select(x => $"{x.Code}: {x.Message}")));
        Assert.That(output.Lines, Is.EqualTo(new[] { "library loaded", "FROM LIB" }));
    }

    [Test]
    public void A_trailing_comment_cannot_swallow_the_first_line_of_the_next_document()
    {
        SourceComposition sources = SourceComposition.Create(SourceOrigin.Project,
        [
            new SourceDocument("a.flu", "SAY \"a\". # comment without newline"),
            new SourceDocument("b.flu", "SAY \"b\".")
        ]);
        using ServiceProvider host = FluNetHost.Create();

        CheckResult check = host.GetRequiredService<ClassicEngine>().Check(sources.Text);

        Assert.That(check.Success, Is.True);
        Assert.That(check.Bound!.Statements, Has.Count.EqualTo(2));
    }

    [Test]
    public void A_single_document_composition_is_the_document_text_unchanged()
    {
        const string text = "SAY \"a\".\r\nSAY \"b\".\r\n";

        SourceComposition sources = SourceComposition.FromText(text);

        Assert.That(sources.Origin, Is.EqualTo(SourceOrigin.Inline));
        Assert.That(sources.Text, Is.EqualTo(text));
        Assert.That(sources.Documents.Single().Name, Is.EqualTo(SourceComposition.InlineName));
    }

    [Test]
    public void A_single_file_keeps_the_path_it_was_given()
    {
        using var project = TempProject.Create("""{ "entry": "main.flu" }""", ("main.flu", "SAY \"x\"."));
        string path = Path.Combine(project.Root, "main.flu");

        SourceComposition sources = SourceComposition.FromFile(path);

        Assert.That(sources.Origin, Is.EqualTo(SourceOrigin.File));
        Assert.That(sources.Documents.Single().Name, Is.EqualTo(path));
        Assert.That(sources.Text, Is.EqualTo("SAY \"x\"."));
    }

    private sealed class RecordingOutputWriter : IOutputWriter
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines)
                    return _lines.ToArray();
            }
        }

        public ValueTask WriteLineAsync(string text, CancellationToken cancellationToken = default)
        {
            lock (_lines)
                _lines.Add(text);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TempProject : IDisposable
    {
        private TempProject(string root) => Root = root;

        public string Root
        {
            get;
        }

        public static TempProject Create(string manifest, params (string Path, string Text)[] files)
        {
            string root = Path.Combine(Path.GetTempPath(), "flunet-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, FluNetProjectLoader.ManifestFileName), manifest);
            foreach ((string path, string text) in files)
            {
                string full = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            return new TempProject(root);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
