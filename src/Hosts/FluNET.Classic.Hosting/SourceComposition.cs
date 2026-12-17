using FluNET.Classic.Syntax;
using System.Text;

namespace FluNET.Classic.Hosting;

/// <summary>Where a composed program came from. Hosts use it for presentation rules such as result echo.</summary>
public enum SourceOrigin
{
    /// <summary>Source passed on the command line or read from standard input.</summary>
    Inline,
    /// <summary>A single script file.</summary>
    File,
    /// <summary>The sources of a <c>flu.json</c> project.</summary>
    Project
}

/// <summary>One source text that participates in a program.</summary>
/// <param name="Name">Display name used in diagnostics: a path, or <see cref="SourceComposition.InlineName"/>.</param>
/// <param name="Text">The source text exactly as read.</param>
/// <param name="FilePath">Absolute path when the document is file-backed; otherwise <see langword="null"/>.</param>
public sealed record SourceDocument(string Name, string Text, string? FilePath = null);

/// <summary>A zero-based line and character (UTF-16 code unit) position, the convention used by LSP.</summary>
public readonly record struct SourceLinePosition(int Line, int Character)
{
    /// <summary>One-based line number for human-facing output.</summary>
    public int DisplayLine => Line + 1;

    /// <summary>One-based column number for human-facing output.</summary>
    public int DisplayColumn => Character + 1;
}

/// <summary>
/// Maps offsets in one text to line/character positions and back. Lines end at <c>\n</c>; the <c>\r</c> of a
/// <c>\r\n</c> pair belongs to the line terminator, so CRLF and LF files report the same positions.
/// </summary>
public sealed class SourceLineMap
{
    private readonly int[] _lineStarts;
    private readonly int[] _lineEnds;

    public SourceLineMap(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Length = text.Length;
        var starts = new List<int> { 0 };
        var ends = new List<int>();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n')
                continue;
            ends.Add(i > 0 && text[i - 1] == '\r' ? i - 1 : i);
            starts.Add(i + 1);
        }
        ends.Add(text.Length);
        _lineStarts = starts.ToArray();
        _lineEnds = ends.ToArray();
    }

    /// <summary>Length of the mapped text.</summary>
    public int Length
    {
        get;
    }

    /// <summary>Number of lines; an empty text and a text ending with a newline both count the final (empty) line.</summary>
    public int LineCount => _lineStarts.Length;

    /// <summary>Returns the position of <paramref name="offset"/>, clamped to the text.</summary>
    public SourceLinePosition GetPosition(int offset)
    {
        offset = Math.Clamp(offset, 0, Length);
        int index = Array.BinarySearch(_lineStarts, offset);
        int line = index >= 0 ? index : ~index - 1;
        return new(line, offset - _lineStarts[line]);
    }

    /// <summary>Returns the offset of <paramref name="position"/>; lines and characters past the end are clamped.</summary>
    public int GetOffset(SourceLinePosition position)
    {
        int line = Math.Clamp(position.Line, 0, _lineStarts.Length - 1);
        int start = _lineStarts[line];
        return start + Math.Clamp(position.Character, 0, _lineEnds[line] - start);
    }
}

/// <summary>A document placed inside a <see cref="SourceComposition"/>.</summary>
public sealed class SourceSegment
{
    internal SourceSegment(SourceDocument document, int start)
    {
        Document = document;
        Start = start;
        Lines = new SourceLineMap(document.Text);
    }

    public SourceDocument Document
    {
        get;
    }

    /// <summary>Offset of the document's first character in the composed text.</summary>
    public int Start
    {
        get;
    }

    public int Length => Document.Text.Length;

    /// <summary>Exclusive end offset of the document in the composed text.</summary>
    public int End => Start + Length;

    public SourceLineMap Lines
    {
        get;
    }
}

/// <summary>A location inside one document of a composition.</summary>
/// <param name="Document">The document that contains the location.</param>
/// <param name="Offset">Offset relative to the start of <paramref name="Document"/>.</param>
/// <param name="Position">Zero-based line/character position inside <paramref name="Document"/>.</param>
public readonly record struct SourceLocation(SourceDocument Document, int Offset, SourceLinePosition Position)
{
    /// <summary>One-based line number.</summary>
    public int Line => Position.DisplayLine;

    /// <summary>One-based column number.</summary>
    public int Column => Position.DisplayColumn;

    /// <summary>Compiler-style location text: <c>name(line,column)</c>.</summary>
    public override string ToString() => $"{Document.Name}({Line},{Column})";
}

/// <summary>
/// Composes one or more source documents into the single program text the engine compiles, and maps offsets in
/// that text back to the originating document, line and column.
/// </summary>
/// <remarks>
/// Documents are joined with <see cref="Separator"/> so that a statement or a trailing comment in one document
/// cannot merge with the first line of the next. A single-document composition is the document text unchanged.
/// For a project, additional sources come first in manifest order and the entry file comes last, so library
/// definitions and records are visible to the entry and library top-level statements run before the entry's.
/// </remarks>
public sealed class SourceComposition
{
    /// <summary>Display name of a script passed inline or through standard input.</summary>
    public const string InlineName = "<inline>";

    /// <summary>Text inserted between documents.</summary>
    public const string Separator = "\n";

    private readonly SourceSegment[] _segments;

    private SourceComposition(SourceOrigin origin, IEnumerable<SourceDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var text = new StringBuilder();
        var segments = new List<SourceSegment>();
        foreach (SourceDocument document in documents)
        {
            ArgumentNullException.ThrowIfNull(document);
            if (segments.Count > 0)
                text.Append(Separator);
            segments.Add(new SourceSegment(document, text.Length));
            text.Append(document.Text);
        }
        if (segments.Count == 0)
            throw new ArgumentException("A composition requires at least one source document.", nameof(documents));
        Origin = origin;
        Text = text.ToString();
        _segments = segments.ToArray();
    }

    public SourceOrigin Origin
    {
        get;
    }

    /// <summary>The composed program text passed to the engine.</summary>
    public string Text
    {
        get;
    }

    /// <summary>Documents in composition order with their offsets in <see cref="Text"/>.</summary>
    public IReadOnlyList<SourceSegment> Segments => _segments;

    public IReadOnlyList<SourceDocument> Documents => _segments.Select(x => x.Document).ToArray();

    public static SourceComposition Create(SourceOrigin origin, IEnumerable<SourceDocument> documents) => new(origin, documents);

    /// <summary>Composes a script that is not backed by a file.</summary>
    public static SourceComposition FromText(string text, string name = InlineName) =>
        new(SourceOrigin.Inline, [new SourceDocument(name, text ?? string.Empty)]);

    /// <summary>Reads a single script file. Diagnostics use <paramref name="name"/>, or the path as given.</summary>
    public static SourceComposition FromFile(string path, string? name = null)
    {
        string fullPath = Path.GetFullPath(path);
        return new(SourceOrigin.File, [new SourceDocument(name ?? path, File.ReadAllText(fullPath), fullPath)]);
    }

    /// <summary>
    /// Reads a project's sources in program order: additional sources in manifest order, then the entry file.
    /// Document names are paths relative to <paramref name="displayRoot"/> (default: the project root).
    /// </summary>
    public static SourceComposition FromProject(FluNetProject project, string? displayRoot = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        string root = Path.GetFullPath(displayRoot ?? project.RootDirectory);
        return new(SourceOrigin.Project, ProgramOrder(project).Select(path => new SourceDocument(Path.GetRelativePath(root, path), File.ReadAllText(path), path)).ToArray());
    }

    /// <summary>The project's source files in program order: additional sources in manifest order, entry last.</summary>
    public static IReadOnlyList<string> ProgramOrder(FluNetProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        string entry = Path.GetFullPath(project.EntryFile);
        return project.SourceFiles
            .Select(Path.GetFullPath)
            .Where(path => !string.Equals(path, entry, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Append(entry)
            .ToArray();
    }

    /// <summary>Returns the segment that owns <paramref name="offset"/>. Separator offsets belong to the preceding document.</summary>
    public SourceSegment GetSegment(int offset)
    {
        for (int i = _segments.Length - 1; i > 0; i--)
            if (offset >= _segments[i].Start)
                return _segments[i];
        return _segments[0];
    }

    /// <summary>Maps an offset in <see cref="Text"/> to its document, line and column.</summary>
    public SourceLocation GetLocation(int offset)
    {
        SourceSegment segment = GetSegment(offset);
        int local = Math.Clamp(offset - segment.Start, 0, segment.Length);
        return new(segment.Document, local, segment.Lines.GetPosition(local));
    }

    /// <summary>Maps the start of <paramref name="span"/> to its document, line and column.</summary>
    public SourceLocation GetLocation(TextSpan span) => GetLocation(span.Start);
}
