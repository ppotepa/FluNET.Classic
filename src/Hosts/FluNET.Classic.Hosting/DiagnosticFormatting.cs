using FluNET.Classic.Binding;
using FluNET.Classic.Runtime;
using FluNET.Classic.Syntax;

namespace FluNET.Classic.Hosting;

/// <summary>
/// Renders parse, binding and runtime diagnostics as compiler-style lines:
/// <c>file(line,column): CODE: message</c>, followed by indented candidate details when a binding diagnostic has them.
/// </summary>
public static class FluNetDiagnosticFormatter
{
    /// <summary>Default number of candidate lines printed under a diagnostic before the rest are summarized.</summary>
    public const int DefaultCandidateLimit = 8;

    private const string CandidateIndent = "    ";

    public static IReadOnlyList<string> Format(SourceComposition sources, SyntaxDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return [FormatLine(sources, diagnostic.Code, diagnostic.Message, diagnostic.Span)];
    }

    /// <summary>
    /// Formats a binding diagnostic. Candidate details (for example the per-overload rejection reasons of
    /// <c>FLU-BIND-010</c> and the tied overloads of <c>FLU-BIND-011</c>) are listed under it, at most
    /// <paramref name="candidateLimit"/> lines, then <c>... and N more</c>.
    /// </summary>
    public static IReadOnlyList<string> Format(SourceComposition sources, BindingDiagnostic diagnostic, int candidateLimit = DefaultCandidateLimit)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var lines = new List<string> { FormatLine(sources, diagnostic.Code, diagnostic.Message, diagnostic.Span) };
        if (diagnostic.Candidates is { Count: > 0 } candidates)
            lines.AddRange(FormatCandidates(candidates, candidateLimit));
        return lines;
    }

    /// <summary>Formats a runtime diagnostic; without a span it has no location prefix.</summary>
    public static IReadOnlyList<string> Format(SourceComposition sources, RuntimeDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return [FormatLine(sources, diagnostic.Code, diagnostic.Message, diagnostic.Span)];
    }

    /// <summary>
    /// Formats the parse diagnostics, binding errors and binding warnings of a check, in that order. Warnings carry
    /// a <c>warning</c> marker before the code, as in <c>file(3,1): warning FLU-BIND-244: ...</c>.
    /// </summary>
    public static IReadOnlyList<string> Format(SourceComposition sources, CheckResult check, int candidateLimit = DefaultCandidateLimit)
    {
        ArgumentNullException.ThrowIfNull(check);
        var lines = new List<string>();
        foreach (SyntaxDiagnostic diagnostic in check.Parse.Diagnostics)
            lines.AddRange(Format(sources, diagnostic));
        foreach (BindingDiagnostic diagnostic in check.Bound?.Diagnostics ?? [])
            lines.AddRange(Format(sources, diagnostic, candidateLimit));
        foreach (BindingDiagnostic diagnostic in check.Bound?.Warnings ?? [])
            lines.Add(FormatLine(sources, "warning " + diagnostic.Code, diagnostic.Message, diagnostic.Span));
        return lines;
    }

    /// <summary>Formats one diagnostic line, prefixed with its location when <paramref name="span"/> is known.</summary>
    public static string FormatLine(SourceComposition sources, string code, string message, TextSpan? span)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return span is { } known ? $"{sources.GetLocation(known)}: {code}: {message}" : $"{code}: {message}";
    }

    /// <summary>Indents candidate details, listing at most <paramref name="limit"/> and summarizing the remainder.</summary>
    public static IReadOnlyList<string> FormatCandidates(IReadOnlyList<string> candidates, int limit = DefaultCandidateLimit)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        limit = Math.Max(1, limit);
        var lines = candidates.Take(limit).Select(candidate => CandidateIndent + candidate).ToList();
        if (candidates.Count > limit)
            lines.Add($"{CandidateIndent}... and {candidates.Count - limit} more");
        return lines;
    }
}

/// <summary>Presentation rules for the result of a run.</summary>
public static class FluNetRunOutput
{
    /// <summary>
    /// Inline and standard-input scripts echo the final pipeline value (so <c>fluc run "GET NOW."</c> shows the time)
    /// unless the program's last top-level statement already printed it with <c>SAY</c>. File and project runs never
    /// echo: their output is the program's own output.
    /// </summary>
    public static bool ShouldEchoResult(SourceOrigin origin, object? result, BoundScript? bound) =>
        origin == SourceOrigin.Inline && result is not null && !EndsWithSay(bound);

    /// <summary>True when the last top-level statement is a pipeline whose last stage is a <c>SAY</c> sentence.</summary>
    public static bool EndsWithSay(BoundScript? bound) =>
        bound is not null
        && bound.Statements.Count > 0
        && bound.Statements[^1] is BoundPipeline { Stages.Count: > 0 } pipeline
        && pipeline.Stages[^1] is BoundSentence sentence
        && string.Equals(sentence.Verb.Name, "SAY", StringComparison.OrdinalIgnoreCase);
}
