using FluNET.Classic.Core;
using System.Globalization;
using System.Text;

namespace FluNET.Classic.Syntax;

public sealed class ClassicFormatter
{
    private readonly LanguageSnapshot? _language;
    // Source text the formatted script was parsed from; null renders the canonical form only.
    private readonly string? _source;

    public ClassicFormatter()
    {
    }
    public ClassicFormatter(LanguageSnapshot language) => _language = language;
    private ClassicFormatter(LanguageSnapshot? language, string source)
    {
        _language = language;
        _source = source;
    }

    /// <summary>Renders the canonical form: no blank lines, string literals re-escaped.</summary>
    public string Format(ScriptNode script) => FormatStatements(script.Statements);

    /// <summary>
    /// Renders <paramref name="script"/>, which must have been parsed from <paramref name="source"/>.
    /// Single blank lines between statements and the verbatim text of string literals are kept.
    /// </summary>
    public string Format(ScriptNode script, string? source) => source is null ? Format(script) : new ClassicFormatter(_language, source).Format(script);
    private string FormatStatements(IReadOnlyList<StatementNode> statements)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < statements.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(Environment.NewLine);
                if (HasBlankLineBetween(statements[i - 1], statements[i]))
                    sb.Append(Environment.NewLine);
            }
            sb.Append(FormatStatement(statements[i]));
        }
        return sb.ToString();
    }
    // A blank line counts only in the whitespace that directly precedes the next statement, so runs collapse to one.
    private bool HasBlankLineBetween(StatementNode previous, StatementNode next)
    {
        if (_source is null || previous.Span.End > next.Span.Start || next.Span.Start > _source.Length)
            return false;
        int newLines = 0;
        for (int i = next.Span.Start - 1; i >= previous.Span.End && char.IsWhiteSpace(_source[i]); i--)
        {
            if (_source[i] == '\n' && ++newLines == 2)
                return true;
        }
        return false;
    }
    private string FormatStatement(StatementNode statement) => statement switch
    {
        PipelineNode pipeline => FormatPipeline(pipeline) + ".",
        IfNode conditional => FormatIf(conditional),
        ForEachNode loop => FormatForEach(loop),
        TryNode @try => FormatTry(@try),
        DefinitionNode definition => FormatDefinition(definition),
        RecordDefinitionNode record => FormatRecordDefinition(record),
        ReturnNode @return => _language is null ? "RETURN." : $"RETURN{(@return.Value is null ? string.Empty : " " + FormatExpression(@return.Value))}.",
        CommentStatementNode comment => $"# {comment.Text}".TrimEnd(),
        SetNode set => $"SET [{set.Variable}] TO {FormatExpression(set.Value)}.",
        YieldNode yield => $"YIELD {FormatExpression(yield.Value)}.",
        _ => string.Empty
    };
    private string FormatPipeline(PipelineNode pipeline)
    {
        if (pipeline.Stages.Count == 0)
            return string.Empty;
        var sb = new StringBuilder(FormatStage(pipeline.Stages[0]));
        foreach (PipelineStageNode stage in pipeline.Stages.Skip(1))
            sb.Append(",").AppendLine().Append("THEN ").Append(FormatStage(stage));
        return sb.ToString();
    }
    private string FormatStage(PipelineStageNode stage) => stage switch { SentenceNode sentence => FormatSentence(sentence), FilterStageNode filter => FormatFilter(filter), CheckStageNode check => FormatCheck(check), CollectionStageNode collection => FormatCollection(collection), CalculateStageNode calculate => FormatCalculate(calculate), CollectStageNode collect => FormatCollect(collect), _ => string.Empty };
    private string FormatCalculate(CalculateStageNode node) => $"CALCULATE {FormatExpression(node.Expression)}{Alias(node.ResultAlias)}";
    private string FormatCollect(CollectStageNode node)
    {
        var sb = new StringBuilder("COLLECT");
        if (node.Values.Count > 0)
            sb.Append(' ').Append(string.Join(", ", node.Values.Select(x => FormatExpression(x))));
        if (node.ElementTypeName is not null)
            sb.Append(" AS ").Append(node.ElementTypeName.ToUpperInvariant());
        return sb.Append(Alias(node.ResultAlias)).ToString();
    }
    private static string Alias(string? alias) => string.IsNullOrWhiteSpace(alias) ? string.Empty : $" INTO [{alias}]";
    private string FormatSentence(SentenceNode sentence)
    {
        string verb = _language is not null && _language.TryGetVerb(sentence.Verb, out VerbDescriptor descriptor)
            ? descriptor.Name
            : sentence.Verb.ToUpperInvariant();
        if (sentence.Verb.Equals("READ", StringComparison.OrdinalIgnoreCase)
            && sentence.Clauses.FirstOrDefault(x => x.RoleName.Equals(LanguageRoleNames.As, StringComparison.OrdinalIgnoreCase)) is { Values.Count: 1 } representationClause
            && sentence.Clauses.FirstOrDefault(x => x.RoleName.Equals(LanguageRoleNames.From, StringComparison.OrdinalIgnoreCase)) is { Values.Count: 1 } sourceClause)
        {
            string representation = FormatExpression(representationClause.Values[0]);
            string source = FormatExpression(sourceClause.Values[0]);
            string? alias = string.IsNullOrWhiteSpace(sentence.ResultAlias) ? null : $" INTO [{sentence.ResultAlias}]";
            return $"{verb} {representation} FROM {source}{alias}";
        }
        var sb = new StringBuilder(verb);
        if (!string.IsNullOrWhiteSpace(sentence.Qualifier))
            sb.Append(' ').Append(sentence.Qualifier!.ToUpperInvariant());
        foreach (ClauseNode clause in sentence.Clauses)
        {
            if (clause.Values.Count == 0)
                continue;
            if (clause.RoleName.Equals("WHAT", StringComparison.OrdinalIgnoreCase))
                sb.Append(' ').Append(string.Join(", ", clause.Values.Select(FormatExpression)));
            else
                sb.Append(' ').Append(clause.RoleName.ToUpperInvariant()).Append(' ').Append(string.Join(", ", clause.Values.Select(FormatExpression)));
        }
        if (!string.IsNullOrWhiteSpace(sentence.ResultAlias))
            sb.Append(" INTO [").Append(sentence.ResultAlias).Append(']');
        return sb.ToString();
    }
    private string FormatFilter(FilterStageNode filter)
    {
        var sb = new StringBuilder("FILTER");
        if (filter.Source is not null)
            sb.Append(' ').Append(FormatExpression(filter.Source));
        sb.Append(" WHERE ").Append(FormatExpression(filter.Predicate));
        if (!string.IsNullOrWhiteSpace(filter.ResultAlias))
            sb.Append(" INTO [").Append(filter.ResultAlias).Append(']');
        return sb.ToString();
    }
    private string FormatCheck(CheckStageNode check)
    {
        var sb = new StringBuilder(check.IsRequirement ? "REQUIRE " : "CHECK IF ").Append(FormatExpression(check.Condition));
        if (!string.IsNullOrWhiteSpace(check.ResultAlias))
            sb.Append(" INTO [").Append(check.ResultAlias).Append(']');
        return sb.ToString();
    }
    private string FormatCollection(CollectionStageNode node)
    {
        IntrinsicDescriptor? intrinsic = ResolveIntrinsic(node.Operation);
        var sb = new StringBuilder(intrinsic?.Name ?? node.Operation.ToUpperInvariant());
        switch (intrinsic?.Syntax)
        {
            case IntrinsicSyntaxKind.CollectionBy:
                if (node.Source is not null)
                    sb.Append(' ').Append(FormatExpression(node.Source));
                sb.Append(" BY ").Append(FormatExpression(node.Argument!));
                break;
            case IntrinsicSyntaxKind.CollectionAmountFrom:
                sb.Append(' ').Append(FormatExpression(node.Argument!));
                if (node.Source is not null)
                    sb.Append(" FROM ").Append(FormatExpression(node.Source));
                break;
            case IntrinsicSyntaxKind.CollectionDistinct:
            case IntrinsicSyntaxKind.CollectionSelectorOptional:
                if (node.Source is not null)
                    sb.Append(' ').Append(FormatExpression(node.Source));
                if (node.Argument is not null)
                    sb.Append(" BY ").Append(FormatExpression(node.Argument));
                break;
            case IntrinsicSyntaxKind.CollectionSourceOptional:
                if (node.Source is not null)
                    sb.Append(' ').Append(FormatExpression(node.Source));
                break;
            default:
                if (node.Source is not null)
                    sb.Append(' ').Append(FormatExpression(node.Source));
                if (node.Argument is not null)
                    sb.Append(' ').Append(FormatExpression(node.Argument));
                break;
        }
        if (node.Strategy is not null)
        {
            string strategyRole = intrinsic?.StrategyRole ?? "USING";
            sb.Append(' ').Append(strategyRole.ToUpperInvariant()).Append(' ').Append(FormatStrategy(node.Strategy));
        }
        if (!string.IsNullOrWhiteSpace(node.ResultAlias))
            sb.Append(" INTO [").Append(node.ResultAlias).Append(']');
        return sb.ToString();
    }
    private string FormatIf(IfNode conditional)
    {
        var sb = new StringBuilder("IF ").Append(FormatExpression(conditional.Condition)).AppendLine(", THEN");
        sb.Append(Indent(FormatBlock(conditional.Then))).AppendLine();
        if (conditional.Else is not null)
        {
            sb.AppendLine("ELSE");
            sb.Append(Indent(FormatBlock(conditional.Else))).AppendLine();
        }
        return sb.Append("END IF.").ToString();
    }
    private string FormatForEach(ForEachNode loop)
    {
        var sb = new StringBuilder("FOR EACH [").Append(loop.Variable).Append("] IN ").Append(FormatExpression(loop.Source));
        if (loop.Parallelism is { } parallelism)
            sb.Append(", PARALLEL ").Append(parallelism);
        if (loop.CollectInto is not null)
            sb.Append(", COLLECT INTO [").Append(loop.CollectInto).Append(']');
        sb.AppendLine(", DO");
        sb.Append(Indent(FormatBlock(loop.Body))).AppendLine();
        return sb.Append("END FOR.").ToString();
    }
    private string FormatTry(TryNode @try)
    {
        var sb = new StringBuilder("TRY, DO").AppendLine();
        sb.Append(Indent(FormatBlock(@try.Body))).AppendLine();
        if (@try.Failure is not null)
        {
            sb.AppendLine("ON FAILURE");
            sb.Append(Indent(FormatBlock(@try.Failure))).AppendLine();
        }
        if (@try.Finally is not null)
        {
            sb.AppendLine("FINALLY");
            sb.Append(Indent(FormatBlock(@try.Finally))).AppendLine();
        }
        return sb.Append("END TRY.").ToString();
    }
    private string FormatDefinition(DefinitionNode definition)
    {
        var sb = new StringBuilder("DEFINE ").Append(definition.Kind.ToString().ToUpperInvariant()).Append(' ').Append(definition.Name.ToUpperInvariant());
        if (definition.Qualifier is not null)
            sb.Append(' ').Append(definition.Qualifier.ToUpperInvariant());
        foreach (DefinitionParameterNode parameter in definition.Parameters)
            sb.Append(", ").Append(parameter.RoleName).Append(" [").Append(parameter.Name).Append("] AS ").Append(parameter.TypeName.ToUpperInvariant());
        sb.Append(", RETURNING ").Append(definition.ReturnTypeName.ToUpperInvariant()).AppendLine(", DO");
        sb.Append(Indent(FormatBlock(definition.Body))).AppendLine();
        return sb.Append("END ").Append(definition.Kind.ToString().ToUpperInvariant()).Append('.').ToString();
    }
    private string FormatRecordDefinition(RecordDefinitionNode record) => $"DEFINE RECORD {record.Name.ToUpperInvariant()}{string.Concat(record.Fields.Select(field => $", {field.Name.ToUpperInvariant()} AS {field.TypeName.ToUpperInvariant()}"))}.";
    private string FormatBlock(BlockNode block) => FormatStatements(block.Statements);
    private string FormatStrategy(ExpressionNode expression) => expression is IdentifierExpression identifier ? identifier.Name.ToUpperInvariant() : FormatExpression(expression);
    // Indents each line except empty lines and continuation lines of a multi-line string literal, whose text must stay verbatim.
    private string Indent(string text)
    {
        TextSpan[] multiLineStrings = _source is null
            ? Array.Empty<TextSpan>()
            : new ClassicLexer().Lex(text).Where(x => x.Kind == TokenKind.String && x.Text.Contains('\n')).Select(x => x.Span).ToArray();
        var sb = new StringBuilder(text.Length + 64);
        int lineStart = 0;
        while (true)
        {
            int newLine = text.IndexOf('\n', lineStart);
            int lineEnd = newLine < 0 ? text.Length : newLine + 1;
            bool insideString = multiLineStrings.Any(x => x.Start < lineStart && lineStart < x.End);
            bool empty = text.AsSpan(lineStart, lineEnd - lineStart).TrimEnd("\r\n").IsEmpty;
            if (!insideString && !empty)
                sb.Append("    ");
            sb.Append(text, lineStart, lineEnd - lineStart);
            if (newLine < 0)
                return sb.ToString();
            lineStart = lineEnd;
        }
    }
    private string FormatExpression(ExpressionNode expression, int parentPrecedence = 0) => expression switch { LiteralExpression { Value: string } literal => FormatString(literal), LiteralExpression literal => FormatLiteral(literal.Value), VariableExpression variable => $"[{variable.Name}]", PropertyExpression property => FormatProperty(property), ReferenceExpression reference => FormatReference(reference), InterpolatedReferenceExpression reference => FormatReference(reference), IdentifierExpression identifier => identifier.Name, InterpolatedStringExpression interpolated => FormatString(interpolated), PredicateExpression predicate => FormatPredicate(predicate, parentPrecedence), UnaryExpression unary => FormatUnary(unary, parentPrecedence), BinaryExpression binary => FormatBinary(binary, parentPrecedence), BetweenExpression between => FormatBetween(between, parentPrecedence), _ => string.Empty };
    private string FormatBinary(BinaryExpression binary, int parentPrecedence)
    {
        OperatorDescriptor? descriptor = ResolveOperator(binary.Operator);
        int precedence = descriptor?.Precedence ?? 0;
        string surface = descriptor?.Name ?? binary.Operator.ToUpperInvariant();
        // A right operand at the same level only appears when the source grouped it, as in [a] - ([b] - [c]).
        int rightPrecedence = descriptor?.Associativity == OperatorAssociativity.Right ? precedence : precedence + 1;
        string text = $"{FormatExpression(binary.Left, precedence)} {surface} {FormatExpression(binary.Right, rightPrecedence)}";
        return precedence < parentPrecedence ? $"({text})" : text;
    }
    /// <summary>
    /// With source text a reference is emitted exactly as written; the canonical form escapes every literal bracket
    /// so that no literal text can be read back as a [variable].
    /// </summary>
    private string FormatReference(ExpressionNode reference)
    {
        TextSpan span = reference.Span;
        if (_source is not null && span.Length >= 2 && span.End <= _source.Length && _source[span.Start] == '{' && _source[span.End - 1] == '}')
            return _source.Substring(span.Start, span.Length);
        if (reference is ReferenceExpression plain)
            return "{" + EscapeBrackets(plain.Value) + "}";
        return "{" + string.Concat(((InterpolatedReferenceExpression)reference).Parts.Select(part => part switch
        {
            LiteralExpression literal => EscapeBrackets(literal.Value?.ToString() ?? string.Empty),
            VariableExpression variable => $"[{variable.Name}]",
            PropertyExpression property => FormatProperty(property),
            _ => FormatExpression(part)
        })) + "}";
    }
    private string FormatBetween(BetweenExpression between, int parentPrecedence)
    {
        OperatorDescriptor? descriptor = ResolveOperator(between.Operator);
        int precedence = descriptor?.Precedence ?? 0;
        string surface = descriptor?.Name ?? between.Operator.ToUpperInvariant();
        string text = $"{FormatExpression(between.Operand, precedence)} {surface} {FormatExpression(between.Lower, precedence)} AND {FormatExpression(between.Upper, precedence)}";
        return precedence < parentPrecedence ? $"({text})" : text;
    }
    private string FormatUnary(UnaryExpression unary, int parentPrecedence)
    {
        OperatorDescriptor? descriptor = ResolveOperator(unary.Operator);
        int precedence = descriptor?.Precedence ?? 0;
        string surface = descriptor?.Name ?? unary.Operator.ToUpperInvariant();
        string text = $"{surface} {FormatExpression(unary.Operand, precedence)}";
        return precedence < parentPrecedence ? $"({text})" : text;
    }
    private string FormatPredicate(PredicateExpression predicate, int parentPrecedence)
    {
        PredicateDescriptor? descriptor = ResolvePredicate(predicate.Predicate);
        int precedence = descriptor?.Precedence ?? 7;
        string surface = descriptor?.Name ?? predicate.Predicate.ToUpperInvariant();
        string operand = FormatExpression(predicate.Operand, precedence);
        string text = descriptor?.Syntax == PredicateSyntaxKind.Postfix ? $"{operand} {surface}" : $"{operand} IS {surface}";
        return precedence < parentPrecedence ? $"({text})" : text;
    }
    private string FormatProperty(PropertyExpression property)
    {
        var parts = new Stack<string>();
        ExpressionNode current = property;
        while (current is PropertyExpression p)
        {
            parts.Push(p.Property);
            current = p.Target;
        }
        if (current is VariableExpression variable)
        {
            parts.Push(variable.Name);
            return $"[{string.Join(".", parts)}]";
        }
        return $"{FormatExpression(current)}.{string.Join(".", parts)}";
    }
    /// <summary>
    /// The single rendering path for string literals (plain or interpolated). With source text, a node whose span
    /// covers a quoted string token is emitted exactly as written (quotes, escapes and real newlines included);
    /// otherwise the canonical double-quoted, escaped form is produced.
    /// </summary>
    private string FormatString(ExpressionNode node)
    {
        TextSpan span = node.Span;
        if (_source is not null && span.Length >= 2 && span.End <= _source.Length
            && _source[span.Start] is '"' or '\'' && _source[span.End - 1] == _source[span.Start])
            return _source.Substring(span.Start, span.Length);
        IReadOnlyList<ExpressionNode> parts = node is InterpolatedStringExpression interpolated ? interpolated.Parts : new[] { node };
        var sb = new StringBuilder("\"");
        foreach (ExpressionNode part in parts)
        {
            switch (part)
            {
                case LiteralExpression literal:
                    sb.Append(EscapeBrackets(Escape(literal.Value?.ToString() ?? string.Empty)));
                    break;
                case VariableExpression variable:
                    sb.Append('[').Append(variable.Name).Append(']');
                    break;
                case PropertyExpression property:
                    sb.Append(FormatProperty(property));
                    break;
                default:
                    sb.Append(FormatExpression(part));
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
    private OperatorDescriptor? ResolveOperator(string surface)
    {
        if (_language is not null && _language.TryGetOperator(surface, out OperatorDescriptor descriptor))
            return descriptor;
        return StandardLanguageSurface.Operators.FirstOrDefault(x => x.AllSurfaceNames.Contains(surface, StringComparer.OrdinalIgnoreCase));
    }
    private PredicateDescriptor? ResolvePredicate(string surface)
    {
        if (_language is not null && _language.TryGetPredicate(surface, out PredicateDescriptor descriptor))
            return descriptor;
        return StandardLanguageSurface.Predicates.FirstOrDefault(x => x.AllSurfaceNames.Contains(surface, StringComparer.OrdinalIgnoreCase));
    }
    private IntrinsicDescriptor? ResolveIntrinsic(string surface)
    {
        if (_language is not null && _language.TryGetIntrinsic(surface, out IntrinsicDescriptor descriptor))
            return descriptor;
        return null;
    }
    private static string FormatLiteral(object? value) => value switch { null => "null", bool boolean => boolean ? "true" : "false", IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty, _ => value.ToString() ?? string.Empty };
    /// <summary>Escapes every literal bracket, so literal text next to an interpolation (as in "\[[x]\]") cannot be read back as one.</summary>
    private static string EscapeBrackets(string text) => text.Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);
    private static string Escape(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);
}
