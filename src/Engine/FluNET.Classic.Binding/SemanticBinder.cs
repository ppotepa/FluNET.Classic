using FluNET.Classic.Core;
using FluNET.Classic.Syntax;
using System.Collections;
using System.Globalization;
using System.Reflection;

namespace FluNET.Classic.Binding;

public sealed class SemanticBinder
{
    private readonly LanguageSnapshot _language;
    private readonly ValueResolverRegistry _resolvers;
    private readonly ValueConversionRegistry _conversions;
    private readonly PredicateRegistry _predicates;
    private readonly IServiceProvider? _services;
    private readonly List<BindingDiagnostic> _diagnostics = [];
    private readonly Dictionary<string, BoundScriptCallable> _scriptCallables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FluRecordSchema> _recordSchemas = new(StringComparer.OrdinalIgnoreCase);
    private Type? _activeReturnType;
    private FluRecordSchema? _activeReturnSchema;
    private readonly HashSet<string> _recordNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<object, FluRecordSchema> _valueSchemas = new(ReferenceEqualityComparer.Instance);
    private FluRecordSchema? _pipelineSchema;
    private FluRecordSchema? _itemSchema;
    private int _interpolationDepth;
    private List<BindingDiagnostic> _pendingUndefined = [];
    private bool _usedFailedResult;

    public SemanticBinder(LanguageSnapshot language, ValueResolverRegistry resolvers, ValueConversionRegistry conversions, PredicateRegistry predicates, IServiceProvider? services = null)
    {
        _language = language;
        _resolvers = resolvers;
        _conversions = conversions;
        _predicates = predicates;
        _services = services;
    }

    public BoundScript Bind(ScriptNode script, IReadOnlyDictionary<string, Type>? initialVariables = null)
    {
        _diagnostics.Clear();
        _scriptCallables.Clear();
        _recordSchemas.Clear();
        _recordNames.Clear();
        _valueSchemas.Clear();
        _pipelineSchema = null;
        _itemSchema = null;
        _interpolationDepth = 0;
        _pendingUndefined = [];
        _usedFailedResult = false;
        _activeReturnType = null;
        _activeReturnSchema = null;
        foreach (RecordDefinitionNode record in script.Statements.OfType<RecordDefinitionNode>())
            _recordNames.Add(record.Name);
        foreach (RecordDefinitionNode record in script.Statements.OfType<RecordDefinitionNode>())
            RegisterRecord(record);
        foreach (DefinitionNode definition in script.Statements.OfType<DefinitionNode>())
            RegisterDefinition(definition);
        foreach (DefinitionNode definition in script.Statements.OfType<DefinitionNode>())
            BindDefinition(definition);
        DiagnoseDefinitionCycles();
        var symbols = new SymbolScope(null);
        if (initialVariables is not null)
            foreach ((string name, Type type) in initialVariables)
                symbols.Define(name, type);
        BoundStatement[] statements = BindStatements(script.Statements.Where(x => x is not DefinitionNode and not RecordDefinitionNode), symbols);
        BindingDiagnostic[] diagnostics = _diagnostics.GroupBy(x => (x.Code, x.Message, x.Span)).Select(x => x.First()).ToArray();
        return new(statements, diagnostics, _scriptCallables);
    }

    private BoundStatement[] BindStatements(IEnumerable<StatementNode> source, SymbolScope symbols)
    {
        var bound = new List<BoundStatement>();
        Type? previousPipelineType = null;
        FluRecordSchema? previousPipelineSchema = null;
        foreach (StatementNode statement in source)
        {
            BoundStatement? item = BindStatement(statement, symbols, previousPipelineType, previousPipelineSchema);
            if (item is null)
                continue;
            bound.Add(item);
            previousPipelineType = item is BoundPipeline pipeline ? pipeline.ResultType : null;
            previousPipelineSchema = item is BoundPipeline boundPipeline ? _valueSchemas.GetValueOrDefault(boundPipeline) : null;
        }
        return bound.ToArray();
    }

    /// <summary>
    /// Binds one statement. Undefined variables noticed while binding are reported only when the statement
    /// fails, ahead of its other errors, so the precise cause comes first and overload probing stays quiet.
    /// The results of a statement that failed to bind are marked as failed in scope: a later simple statement
    /// that fails only because it reads one of them reports nothing, so one mistake gives one error.
    /// </summary>
    private BoundStatement? BindStatement(StatementNode statement, SymbolScope symbols, Type? previousPipelineType = null, FluRecordSchema? previousPipelineSchema = null)
    {
        List<BindingDiagnostic> outerPending = _pendingUndefined;
        bool outerUsedFailed = _usedFailedResult;
        _pendingUndefined = [];
        _usedFailedResult = false;
        int diagnosticsBefore = _diagnostics.Count;
        try
        {
            return statement switch
            {
                PipelineNode pipeline => BindPipeline(pipeline, symbols),
                IfNode conditional => BindIf(conditional, symbols),
                ForEachNode loop => BindForEach(loop, symbols, previousPipelineType, previousPipelineSchema),
                TryNode @try => BindTry(@try, symbols),
                ReturnNode @return => BindReturn(@return, symbols),
                SetNode set => BindSet(set, symbols),
                YieldNode yield => BindYield(yield, symbols),
                DefinitionNode or RecordDefinitionNode => null,
                _ => null
            };
        }
        finally
        {
            BindingDiagnostic[] added = _diagnostics.Skip(diagnosticsBefore).ToArray();
            if (added.Any(x => x.Severity == BindingDiagnosticSeverity.Error))
            {
                bool simple = statement is PipelineNode or SetNode or YieldNode or ReturnNode;
                if (simple && _usedFailedResult && _pendingUndefined.Count == 0)
                    _diagnostics.RemoveAll(x => x.Severity == BindingDiagnosticSeverity.Error && added.Contains(x) && CascadeCodes.Contains(x.Code));
                else
                    _diagnostics.InsertRange(diagnosticsBefore, _pendingUndefined.Where(pending => !added.Any(existing => existing.Code == pending.Code && existing.Message == pending.Message)));
                foreach (string alias in ResultAliases(statement))
                    if (!symbols.TryGet(alias, out _))
                        symbols.MarkFailed(alias);
            }
            _pendingUndefined = outerPending;
            _usedFailedResult = outerUsedFailed;
        }
    }

    private void RegisterRecord(RecordDefinitionNode record)
    {
        if (_recordSchemas.ContainsKey(record.Name))
        {
            _diagnostics.Add(new("FLU-BIND-230", $"Record '{record.Name}' is already defined.", record.Span));
            return;
        }
        var fields = new List<FluRecordField>();
        foreach (RecordFieldNode field in record.Fields)
        {
            if (!TryResolveType(field.TypeName, out Type? type, out string? recordType))
            {
                _diagnostics.Add(new("FLU-BIND-231", $"Unknown type '{field.TypeName}' in record '{record.Name}'.", field.Span));
                type = typeof(object);
            }
            fields.Add(new(field.Name, type!, recordType));
        }
        try
        {
            _recordSchemas.Add(record.Name, new FluRecordSchema(record.Name, fields));
        }
        catch (ArgumentException exception) { _diagnostics.Add(new("FLU-BIND-232", exception.Message, record.Span)); }
    }

    private void RegisterDefinition(DefinitionNode definition)
    {
        if (_scriptCallables.ContainsKey(definition.Name))
        {
            _diagnostics.Add(new("FLU-BIND-200", $"Definition '{definition.Name}' is already defined.", definition.Span));
            return;
        }
        var parameters = new List<BoundScriptParameter>();
        foreach (DefinitionParameterNode parameter in definition.Parameters)
        {
            if (!TryResolveType(parameter.TypeName, out Type? type, out string? parameterRecord))
            {
                _diagnostics.Add(new("FLU-BIND-201", $"Unknown type '{parameter.TypeName}' in definition '{definition.Name}'.", parameter.Span));
                type = typeof(object);
            }
            parameters.Add(new(parameter.RoleName, parameter.Name, type!, SchemaByName(parameterRecord)));
        }
        if (!TryResolveType(definition.ReturnTypeName, out Type? returnType, out string? returnRecord))
        {
            _diagnostics.Add(new("FLU-BIND-202", $"Unknown return type '{definition.ReturnTypeName}' in definition '{definition.Name}'.", definition.Span));
            returnType = typeof(object);
        }
        _scriptCallables.Add(definition.Name, new(definition.Name, definition.Qualifier, definition.Kind, parameters, returnType!, new BoundBlock(Array.Empty<BoundStatement>(), definition.Body.Span), definition.Span)
        {
            ReturnSchema = SchemaByName(returnRecord)
        });
    }

    private void BindDefinition(DefinitionNode definition)
    {
        if (!_scriptCallables.TryGetValue(definition.Name, out BoundScriptCallable? callable))
            return;
        var symbols = new SymbolScope(null);
        foreach (BoundScriptParameter parameter in callable.Parameters)
            symbols.Define(parameter.Name, parameter.Type, parameter.Schema);
        Type? previous = _activeReturnType;
        FluRecordSchema? previousSchema = _activeReturnSchema;
        _activeReturnType = callable.ReturnType;
        _activeReturnSchema = callable.ReturnSchema;
        BoundBlock body = BindBlock(definition.Body, symbols);
        _activeReturnType = previous;
        _activeReturnSchema = previousSchema;
        if (callable.ReturnType != typeof(void) && !ContainsReturn(body))
            _diagnostics.Add(new("FLU-BIND-206", $"Definition '{callable.Name}' does not return {Friendly(callable.ReturnType)}.", definition.Span));
        callable.Body = body;
    }

    private static bool ContainsReturn(BoundBlock block) => block.Statements.Any(statement => statement switch
    {
        BoundReturn => true,
        BoundIf conditional => ContainsReturn(conditional.Then) || conditional.Else is not null && ContainsReturn(conditional.Else),
        BoundForEach loop => ContainsReturn(loop.Body),
        BoundTry @try => ContainsReturn(@try.Body) || @try.Failure is not null && ContainsReturn(@try.Failure) || @try.Finally is not null && ContainsReturn(@try.Finally),
        _ => false
    });

    private void DiagnoseDefinitionCycles()
    {
        var visited = new HashSet<BoundScriptCallable>();
        var active = new HashSet<BoundScriptCallable>();
        foreach (BoundScriptCallable callable in _scriptCallables.Values)
            Visit(callable);

        void Visit(BoundScriptCallable callable)
        {
            if (active.Contains(callable))
            {
                _diagnostics.Add(new("FLU-BIND-208", $"Definition cycle detected at '{callable.Name}'.", callable.Span));
                return;
            }
            if (!visited.Add(callable))
                return;
            active.Add(callable);
            foreach (BoundScriptCallable child in Calls(callable.Body))
                Visit(child);
            active.Remove(callable);
        }
    }

    private static IEnumerable<BoundScriptCallable> Calls(BoundBlock block)
    {
        foreach (BoundStatement statement in block.Statements)
        {
            switch (statement)
            {
                case BoundPipeline pipeline:
                    foreach (BoundScriptCall call in pipeline.Stages.OfType<BoundScriptCall>())
                        yield return call.Callable;
                    break;
                case BoundIf conditional:
                    foreach (BoundScriptCallable call in Calls(conditional.Then))
                        yield return call;
                    if (conditional.Else is not null)
                        foreach (BoundScriptCallable call in Calls(conditional.Else))
                            yield return call;
                    break;
                case BoundForEach loop:
                    foreach (BoundScriptCallable call in Calls(loop.Body))
                        yield return call;
                    break;
                case BoundTry @try:
                    foreach (BoundScriptCallable call in Calls(@try.Body))
                        yield return call;
                    if (@try.Failure is not null)
                        foreach (BoundScriptCallable call in Calls(@try.Failure))
                            yield return call;
                    if (@try.Finally is not null)
                        foreach (BoundScriptCallable call in Calls(@try.Finally))
                            yield return call;
                    break;
            }
        }
    }

    private BoundReturn? BindReturn(ReturnNode node, SymbolScope symbols)
    {
        if (_activeReturnType is null)
        {
            _diagnostics.Add(new("FLU-BIND-203", "RETURN is only valid inside a task or function.", node.Span));
            return null;
        }
        if (node.Value is null)
        {
            if (_activeReturnType != typeof(void))
                _diagnostics.Add(new("FLU-BIND-204", $"This definition must return {Friendly(_activeReturnType)}.", node.Span));
            return new(null, node.Span);
        }
        if (!TryBindValue(node.Value, _activeReturnType == typeof(void) ? null : _activeReturnType, RoleDirection.Input, "RETURN", null, symbols, out BoundValue? value, out _, "WHAT"))
            _diagnostics.Add(new("FLU-BIND-205", $"RETURN value cannot be converted to {Friendly(_activeReturnType)}.", node.Span));
        else
            CheckRecordSchema(_activeReturnSchema, value, symbols, "RETURN", node.Span);
        return new(value, node.Span);
    }

    private BoundTry BindTry(TryNode node, SymbolScope symbols)
    {
        BoundBlock body = BindBlock(node.Body, new SymbolScope(symbols));
        BoundBlock? failure = node.Failure is null ? null : BindBlock(node.Failure, new SymbolScope(symbols));
        BoundBlock? @finally = node.Finally is null ? null : BindBlock(node.Finally, new SymbolScope(symbols));
        return new(body, failure, @finally, node.Span);
    }

    private BoundPipeline BindPipeline(PipelineNode pipeline, SymbolScope symbols)
    {
        var stages = new List<BoundStage>();
        Type? pipelineType = null;
        _pipelineSchema = null;
        foreach (PipelineStageNode stage in pipeline.Stages)
        {
            int diagnosticsBefore = _diagnostics.Count;
            BoundStage? bound = stage switch
            {
                SentenceNode sentence => BindSentence(sentence, symbols, pipelineType),
                FilterStageNode filter => BindFilter(filter, symbols, pipelineType),
                CheckStageNode check => BindCheck(check, symbols),
                CollectionStageNode collection => BindCollection(collection, symbols, pipelineType),
                CalculateStageNode calculate => BindCalculate(calculate, symbols),
                CollectStageNode collect => BindCollect(collect, symbols, pipelineType),
                _ => null
            };
            // A stage that reported an error defines no result, so its INTO variable is marked as failed instead of
            // carrying a guessed type into later statements.
            if (bound is null || _diagnostics.Skip(diagnosticsBefore).Any(x => x.Severity == BindingDiagnosticSeverity.Error))
                continue;
            stages.Add(bound);
            pipelineType = bound.ResultType;
            FluRecordSchema? stageSchema = StageSchema(bound, symbols);
            _pipelineSchema = stageSchema;
            if (stageSchema is not null)
                _valueSchemas[bound] = stageSchema;
            if (bound is BoundSentence boundSentence)
                RegisterOutputs(boundSentence, symbols);
            if (bound is BoundScriptCall scriptCall && scriptCall.ResultAlias is { Length: > 0 })
                DefineBinding(symbols, scriptCall.ResultAlias, scriptCall.ResultType, scriptCall.Span, stageSchema);
            if (bound is BoundRecordCreate recordCreate && recordCreate.ResultAlias is { Length: > 0 })
                DefineBinding(symbols, recordCreate.ResultAlias, recordCreate.ResultType, recordCreate.Span, stageSchema);
            if (bound is BoundFilter { ResultAlias: { Length: > 0 } filterAlias })
                DefineBinding(symbols, filterAlias, bound.ResultType, bound.Span, stageSchema);
            if (bound is BoundCheck { ResultAlias: { Length: > 0 } checkAlias })
                DefineBinding(symbols, checkAlias, typeof(bool), bound.Span);
            if (bound is BoundCollection { ResultAlias: { Length: > 0 } collectionAlias })
                DefineBinding(symbols, collectionAlias, bound.ResultType, bound.Span, stageSchema);
            if (bound is BoundCalculate { ResultAlias: { Length: > 0 } calculateAlias })
                DefineBinding(symbols, calculateAlias, bound.ResultType, bound.Span, stageSchema);
            if (bound is BoundCollect { ResultAlias: { Length: > 0 } collectAlias })
                DefineBinding(symbols, collectAlias, bound.ResultType, bound.Span, stageSchema);
        }
        var result = new BoundPipeline(stages, pipelineType, pipeline.Span);
        if (_pipelineSchema is not null)
            _valueSchemas[result] = _pipelineSchema;
        _pipelineSchema = null;
        return result;
    }

    private BoundStage? BindSentence(SentenceNode sentence, SymbolScope symbols, Type? pipelineType)
    {
        if (sentence.Verb.Equals("MAKE", StringComparison.OrdinalIgnoreCase) && sentence.Qualifier is not null && _recordSchemas.TryGetValue(sentence.Qualifier, out FluRecordSchema? schema))
            return BindRecordCreate(sentence, schema, symbols);
        if (!_language.TryGetVerb(sentence.Verb, out VerbDescriptor verb) && _scriptCallables.TryGetValue(sentence.Verb, out BoundScriptCallable? callable))
        {
            if (callable.Qualifier is not null && !callable.Qualifier.Equals(sentence.Qualifier, StringComparison.OrdinalIgnoreCase))
            {
                _diagnostics.Add(new("FLU-BIND-207", $"Call to {callable.Name} requires qualifier {callable.Qualifier}.", sentence.Span));
                return null;
            }
            return BindScriptCall(sentence, callable, symbols, pipelineType);
        }
        if (!_language.TryGetVerb(sentence.Verb, out verb))
        {
            _diagnostics.Add(new("FLU-BIND-001", $"Unknown verb '{sentence.Verb}'.", sentence.Span));
            return null;
        }
        QualifierDescriptor? qualifier = null;
        if (sentence.Qualifier is not null && !_language.TryGetQualifier(sentence.Qualifier, out qualifier!))
        {
            _diagnostics.Add(new("FLU-BIND-002", $"Unknown qualifier '{sentence.Qualifier}'.", sentence.Span));
            return null;
        }
        var candidates = new List<Candidate>();
        var rejected = new List<string>();
        foreach (VerbImplementationDescriptor implementation in verb.Implementations)
            foreach (SentencePattern pattern in implementation.Patterns)
            {
                if (!QualifierMatches(qualifier, implementation, pattern))
                {
                    rejected.Add($"{Signature(implementation, pattern)}: qualifier mismatch");
                    continue;
                }
                CandidateResult attempt = TryCandidate(sentence, verb, implementation, pattern, symbols, pipelineType, qualifier);
                if (attempt.Candidate is not null)
                    candidates.Add(attempt.Candidate);
                else
                    rejected.Add($"{Signature(implementation, pattern)}: {attempt.Reason}");
            }
        if (candidates.Count == 0)
        {
            _diagnostics.Add(new("FLU-BIND-010", $"No overload of {verb.Name} matches this sentence.", sentence.Span, rejected));
            return null;
        }
        Candidate[] ordered = candidates.OrderBy(x => x.Cost).ThenByDescending(CandidateFit).ThenBy(x => x.Implementation.StableId, StringComparer.Ordinal).ThenBy(x => x.Pattern.StableId, StringComparer.Ordinal).ToArray();
        if (ordered.Length > 1 && ordered[0].Cost == ordered[1].Cost && CandidateFit(ordered[0]) == CandidateFit(ordered[1]))
        {
            Candidate[] tied = ordered.Where(x => x.Cost == ordered[0].Cost && CandidateFit(x) == CandidateFit(ordered[0])).ToArray();
            string[] qualifiers = tied.SelectMany(x => x.Implementation.Qualifiers).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            bool runtimeText = tied.SelectMany(x => x.Roles).SelectMany(x => x.Values).Any(x => x is BoundTextResolutionValue);
            string hint = runtimeText
                ? $" The value is text known only at run time; {(qualifiers.Length > 0 ? $"add a qualifier ({string.Join(", ", qualifiers)}) to choose the overload" : "add a qualifier to choose the overload")}."
                : string.Empty;
            // With text known only at run time, an unqualified sentence takes the one overload that needs no
            // qualifier: the qualified ones (DELETE DIRECTORY ...) are the opt-in variants.
            Candidate[] unqualified = runtimeText && qualifier is null ? tied.Where(x => x.Implementation.Qualifiers.Count == 0).ToArray() : [];
            if (unqualified.Length != 1)
            {
                _diagnostics.Add(new("FLU-BIND-011", $"Ambiguous overload for {verb.Name} at cost {ordered[0].Cost}.{hint}", sentence.Span, ordered.Where(x => x.Cost == ordered[0].Cost).Select(x => Signature(x.Implementation, x.Pattern)).ToArray()));
                return null;
            }
            ordered = [unqualified[0], .. ordered.Where(x => !ReferenceEquals(x, unqualified[0]))];
        }
        Candidate selected = ordered[0];
        return new BoundSentence(verb, selected.Implementation, selected.Pattern, selected.Roles, sentence.ResultAlias, selected.Cost, sentence.Span);
    }

    private BoundRecordCreate BindRecordCreate(SentenceNode sentence, FluRecordSchema schema, SymbolScope symbols)
    {
        ExpressionNode[] values = sentence.Clauses.SelectMany(x => x.Values).ToArray();
        if (values.Length != schema.Fields.Count)
            _diagnostics.Add(new("FLU-BIND-233", $"MAKE {schema.Name} requires {schema.Fields.Count} values, got {values.Length}.", sentence.Span));
        var bound = new List<BoundRecordFieldValue>();
        for (int index = 0; index < Math.Min(values.Length, schema.Fields.Count); index++)
        {
            FluRecordField field = schema.Fields[index];
            if (!TryBindValue(values[index], field.Type, RoleDirection.Input, "MAKE", schema.Name, symbols, out BoundValue? value, out _, field.Name))
                _diagnostics.Add(new("FLU-BIND-234", $"Cannot bind record field {field.Name} to {DescribeType(field.Type, field.RecordType)}.", values[index].Span));
            else
            {
                CheckRecordSchema(SchemaByName(field.RecordType), value, symbols, $"field {field.Name}", values[index].Span);
                bound.Add(new(field, value!));
            }
        }
        return new BoundRecordCreate(schema, bound, sentence.ResultAlias, sentence.Span);
    }

    private BoundScriptCall? BindScriptCall(SentenceNode sentence, BoundScriptCallable callable, SymbolScope symbols, Type? pipelineType)
    {
        var supplied = sentence.Clauses.ToDictionary(x => x.RoleName, x => new Queue<ExpressionNode>(x.Values), StringComparer.OrdinalIgnoreCase);
        var arguments = new List<BoundScriptArgument>();
        bool pipelineUsed = false;
        foreach (BoundScriptParameter parameter in callable.Parameters)
        {
            supplied.TryGetValue(parameter.RoleName, out Queue<ExpressionNode>? values);
            ExpressionNode? expression = values is { Count: > 0 } ? values.Dequeue() : null;
            if (expression is null && parameter.RoleName.Equals("WHAT", StringComparison.OrdinalIgnoreCase) && pipelineType is not null && !pipelineUsed && _conversions.TryPlan(pipelineType, parameter.Type, out ConversionPlan? pipelinePlan))
            {
                BoundValue pipeline = new BoundPipelineValue(pipelineType, sentence.Span);
                if (pipelinePlan!.Kind != ConversionKind.Exact)
                    pipeline = new BoundConversionValue(pipeline, parameter.Type, pipelinePlan.Kind, pipelinePlan.Cost, sentence.Span, pipelinePlan);
                arguments.Add(new(parameter, pipeline));
                pipelineUsed = true;
                continue;
            }
            if (expression is null)
            {
                _diagnostics.Add(new("FLU-BIND-210", $"Call to {callable.Name} is missing {parameter.RoleName}.", sentence.Span));
                continue;
            }
            if (!TryBindValue(expression, parameter.Type, RoleDirection.Input, callable.Name, null, symbols, out BoundValue? value, out _, parameter.RoleName))
            {
                _diagnostics.Add(new("FLU-BIND-211", $"Cannot bind {parameter.RoleName} for {callable.Name} to {DescribeType(parameter.Type, parameter.Schema?.Name)}.", expression.Span));
                continue;
            }
            CheckRecordSchema(parameter.Schema, value, symbols, $"{parameter.RoleName} of {callable.Name}", expression.Span);
            arguments.Add(new(parameter, value!));
            if (values is { Count: > 0 })
                _diagnostics.Add(new("FLU-BIND-212", $"Call to {callable.Name} has too many values for {parameter.RoleName}.", values.Peek().Span));
        }
        foreach ((string role, Queue<ExpressionNode> values) in supplied.Where(x => x.Value.Count > 0))
            _diagnostics.Add(new("FLU-BIND-213", $"Role {role} is not declared by {callable.Name}.", values.Peek().Span));
        return new BoundScriptCall(callable, arguments, sentence.ResultAlias, sentence.Span);
    }

    private bool TryResolveType(string name, out Type? type, out string? recordType)
    {
        recordType = _recordNames.FirstOrDefault(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (recordType is not null)
        {
            type = typeof(FluRecord);
            return true;
        }
        type = name.ToUpperInvariant() switch
        {
            "TEXT" or "STRING" or "URI" => typeof(string),
            "BOOLEAN" or "BOOL" => typeof(bool),
            "NUMBER" or "DECIMAL" => typeof(decimal),
            "INTEGER" or "INT" => typeof(int),
            "BYTES" => typeof(byte[]),
            "FILE" => typeof(FileInfo),
            "ANY" or "OBJECT" => typeof(object),
            "NONE" or "VOID" => typeof(void),
            _ => Type.GetType(name, throwOnError: false, ignoreCase: true)
        };
        return type is not null;
    }

    private CandidateResult TryCandidate(SentenceNode sentence, VerbDescriptor verb, VerbImplementationDescriptor implementation, SentencePattern pattern, SymbolScope symbols, Type? pipelineType, QualifierDescriptor? qualifier)
    {
        var supplied = new Dictionary<string, Queue<ExpressionNode>>(StringComparer.OrdinalIgnoreCase);
        foreach (ClauseNode clause in sentence.Clauses)
        {
            RoleSlotDescriptor[] matches = pattern.Roles.Where(role => role.AllSurfaceNames.Contains(clause.RoleName, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0)
                return CandidateResult.Fail($"role {clause.RoleName} is not valid for this pattern");
            if (matches.Length > 1)
                return CandidateResult.Fail($"role {clause.RoleName} is ambiguous in this pattern");
            if (!supplied.TryGetValue(matches[0].Name, out Queue<ExpressionNode>? values))
                supplied[matches[0].Name] = values = new Queue<ExpressionNode>();
            foreach (ExpressionNode value in clause.Values)
                values.Enqueue(value);
        }
        var roles = new List<BoundRole>();
        int cost = pattern.Roles.Count(x => x.Cardinality is RoleCardinality.ZeroOrMore or RoleCardinality.OneOrMore);
        bool pipelineUsed = false;
        foreach (RoleSlotDescriptor slot in pattern.Roles.OrderBy(x => x.Position))
        {
            supplied.TryGetValue(slot.Name, out Queue<ExpressionNode>? queue);
            queue ??= new Queue<ExpressionNode>();
            var expressions = new List<ExpressionNode>();
            if (slot.Cardinality is RoleCardinality.ZeroOrMore or RoleCardinality.OneOrMore)
                while (queue.Count > 0)
                    expressions.Add(queue.Dequeue());
            else if (queue.Count > 0)
                expressions.Add(queue.Dequeue());
            if (expressions.Count == 0 && slot.Direction == RoleDirection.Input && pipelineType is not null && slot.Required && !pipelineUsed && _conversions.TryPlan(pipelineType, SlotBindingType(slot), out ConversionPlan? pipelinePlan))
            {
                BoundValue pipeline = new BoundPipelineValue(pipelineType, sentence.Span);
                if (pipelinePlan!.Kind != ConversionKind.Exact)
                    pipeline = new BoundConversionValue(pipeline, SlotBindingType(slot), pipelinePlan.Kind, pipelinePlan.Cost, sentence.Span, pipelinePlan);
                roles.Add(new(slot, new[] { pipeline }, sentence.Span));
                cost += pipelinePlan.Cost + 1;
                pipelineUsed = true;
                continue;
            }
            if (expressions.Count == 0)
            {
                if (slot.Direction == RoleDirection.Output)
                    continue;
                if (slot.Required && slot.Cardinality is RoleCardinality.One or RoleCardinality.OneOrMore)
                    return CandidateResult.Fail($"missing {slot.Name}");
                continue;
            }
            var values = new List<BoundValue>();
            Type expected = SlotBindingType(slot);
            foreach (ExpressionNode expression in expressions)
            {
                if (expression is LiteralExpression { Value: null } && !slot.TypeShape.IsNullable)
                    return CandidateResult.Fail($"{slot.Name} does not accept null");
                if (!TryBindValue(expression, expected, slot.Direction, verb.Name, qualifier?.Name, symbols, out BoundValue? value, out int valueCost, slot.Name))
                    return CandidateResult.Fail($"cannot bind {slot.Name} value to {expected.Name}");
                values.Add(value!);
                cost += valueCost;
            }
            roles.Add(new(slot, values, sentence.Span));
        }
        if (supplied.Values.Any(x => x.Count > 0))
            return CandidateResult.Fail("too many role values");
        return CandidateResult.Ok(new Candidate(implementation, pattern, roles, cost));
    }

    private BoundFilter? BindFilter(FilterStageNode filter, SymbolScope symbols, Type? pipelineType)
    {
        BoundValue? source = BindCollectionSource(filter.Source, symbols, pipelineType, filter.Span, "FILTER", "FLU-BIND-120");
        if (source is null)
            return null;
        Type? element = ClrTypeShape.GetElementType(source.Type);
        if (element is null)
        {
            _diagnostics.Add(new("FLU-BIND-122", $"FILTER requires a collection, got {source.Type.Name}.", filter.Source?.Span ?? filter.Span));
            return null;
        }
        BoundExpression predicate = WithItemSchema(SchemaOf(source, symbols), () => BindExpression(filter.Predicate, symbols, element));
        if (predicate.Type != typeof(bool))
            _diagnostics.Add(new("FLU-BIND-123", "WHERE expression must be BOOLEAN.", filter.Predicate.Span));
        return new(source, predicate, element, filter.ResultAlias, filter.Span);
    }
    private BoundCollection? BindCollection(CollectionStageNode node, SymbolScope symbols, Type? pipelineType)
    {
        string op = node.Operation.ToUpperInvariant();
        if (!_language.TryGetIntrinsic(op, out IntrinsicDescriptor intrinsic))
        {
            _diagnostics.Add(new("FLU-BIND-164", $"Unknown intrinsic '{op}'.", node.Span));
            return null;
        }

        BoundValue? source = BindCollectionSource(node.Source, symbols, pipelineType, node.Span, intrinsic.Name, "FLU-BIND-160");
        if (source is null)
            return null;
        Type? element = ClrTypeShape.GetElementType(source.Type);
        if (element is null)
        {
            _diagnostics.Add(new("FLU-BIND-161", $"{intrinsic.Name} requires a collection, got {source.Type.Name}.", node.Span));
            return null;
        }

        IntrinsicSemanticKind semantic = intrinsic.Semantic;
        BoundExpression? argument = null;
        bool selector = semantic is IntrinsicSemanticKind.Sort or IntrinsicSemanticKind.Group or IntrinsicSemanticKind.Distinct or IntrinsicSemanticKind.Sum or IntrinsicSemanticKind.Min or IntrinsicSemanticKind.Max or IntrinsicSemanticKind.Average;
        if (node.Argument is not null)
            argument = selector
                ? WithItemSchema(SchemaOf(source, symbols), () => BindExpression(node.Argument, symbols, element))
                : BindExpression(node.Argument, symbols, null);
        Type valueType = Nullable.GetUnderlyingType(argument?.Type ?? element) ?? argument?.Type ?? element;
        if (semantic is IntrinsicSemanticKind.Sum or IntrinsicSemanticKind.Average && !IsNumeric(valueType) && valueType != typeof(object))
            _diagnostics.Add(new("FLU-BIND-167", $"{intrinsic.Name} requires numeric values, got {Friendly(valueType)}; use BY to select a number.", node.Argument?.Span ?? node.Span));
        if (semantic is IntrinsicSemanticKind.Min or IntrinsicSemanticKind.Max && !IsNumeric(valueType) && !IsTemporal(valueType) && valueType != typeof(object) && !typeof(IComparable).IsAssignableFrom(valueType))
            _diagnostics.Add(new("FLU-BIND-168", $"{intrinsic.Name} requires comparable values, got {Friendly(valueType)}.", node.Argument?.Span ?? node.Span));

        if (semantic is IntrinsicSemanticKind.Take or IntrinsicSemanticKind.Skip && (argument is null || !IsNumeric(argument.Type)))
            _diagnostics.Add(new("FLU-BIND-162", $"{intrinsic.Name} requires a numeric amount.", node.Argument?.Span ?? node.Span));
        if (semantic is IntrinsicSemanticKind.Take or IntrinsicSemanticKind.Skip && argument is not null && TryGetConstantDecimal(argument, out decimal amount) && amount < 0)
            _diagnostics.Add(new("FLU-BIND-166", $"{intrinsic.Name} requires a non-negative amount, got {amount.ToString(CultureInfo.InvariantCulture)}.", node.Argument?.Span ?? node.Span));
        if (semantic is IntrinsicSemanticKind.Sort or IntrinsicSemanticKind.Group && argument is null)
            _diagnostics.Add(new("FLU-BIND-163", $"{intrinsic.Name} requires BY selector.", node.Span));

        BoundValue? strategy = null;
        if (node.Strategy is not null)
        {
            if (intrinsic.StrategyType is null)
            {
                _diagnostics.Add(new("FLU-BIND-164", $"Intrinsic '{intrinsic.Name}' does not accept {intrinsic.StrategyRole} strategy.", node.Strategy.Span));
            }
            else if (!TryBindValue(node.Strategy, intrinsic.StrategyType, RoleDirection.Input, intrinsic.Name, null, symbols, out strategy, out _, intrinsic.StrategyRole))
            {
                _diagnostics.Add(new("FLU-BIND-165", $"Cannot bind {intrinsic.StrategyRole} strategy for {intrinsic.Name} to {Friendly(intrinsic.StrategyType)}.", node.Strategy.Span));
            }
        }

        Type resultType = semantic switch
        {
            IntrinsicSemanticKind.Count => typeof(int),
            IntrinsicSemanticKind.Sum => IsIntegral(valueType) ? typeof(long) : typeof(decimal),
            IntrinsicSemanticKind.Average => typeof(decimal),
            IntrinsicSemanticKind.Min or IntrinsicSemanticKind.Max => argument?.Type ?? element,
            IntrinsicSemanticKind.Group when argument is not null => typeof(CollectionGroup<,>).MakeGenericType(argument.Type, element).MakeArrayType(),
            IntrinsicSemanticKind.Group => typeof(object[]),
            _ => element.MakeArrayType()
        };
        return new(intrinsic.Name, source, element, argument, node.ResultAlias, resultType, node.Span, strategy, intrinsic);
    }
    private BoundValue? BindCollectionSource(ExpressionNode? sourceExpression, SymbolScope symbols, Type? pipelineType, TextSpan span, string operation, string code)
    {
        if (sourceExpression is null)
        {
            if (pipelineType is null)
            {
                _diagnostics.Add(new(code, $"{operation} requires a source or pipeline value.", span));
                return null;
            }
            return new BoundPipelineValue(pipelineType, span);
        }
        if (!TryBindValue(sourceExpression, null, RoleDirection.Input, operation, null, symbols, out BoundValue? source, out _))
        {
            _diagnostics.Add(new(code, $"{operation} source cannot be bound.", sourceExpression.Span));
            return null;
        }
        return source;
    }
    private BoundCheck BindCheck(CheckStageNode check, SymbolScope symbols)
    {
        BoundExpression condition = BindExpression(check.Condition, symbols, null);
        if (condition.Type != typeof(bool))
            _diagnostics.Add(new("FLU-BIND-124", "CHECK IF condition must be BOOLEAN.", check.Condition.Span));
        return new(condition, check.ResultAlias, check.Span, check.IsRequirement);
    }

    private BoundIf BindIf(IfNode node, SymbolScope symbols)
    {
        BoundExpression condition = BindExpression(node.Condition, symbols, null);
        if (condition.Type != typeof(bool))
            _diagnostics.Add(new("FLU-BIND-130", "IF condition must be BOOLEAN.", node.Condition.Span));

        var thenScope = new SymbolScope(symbols);
        BoundBlock thenBlock = BindBlock(node.Then, thenScope);
        BoundBlock? elseBlock = null;
        IReadOnlyList<BoundFlowVariable> promoted = Array.Empty<BoundFlowVariable>();
        if (node.Else is not null)
        {
            var elseScope = new SymbolScope(symbols);
            elseBlock = BindBlock(node.Else, elseScope);
            promoted = MergeBranchSymbols(symbols, thenScope, elseScope, node.Span);
        }

        return new(condition, thenBlock, elseBlock, promoted, node.Span);
    }

    private IReadOnlyList<BoundFlowVariable> MergeBranchSymbols(SymbolScope parent, SymbolScope thenScope, SymbolScope elseScope, TextSpan span)
    {
        var promoted = new List<BoundFlowVariable>();
        foreach ((string name, Type thenType) in thenScope.LocalSymbols)
        {
            if (!elseScope.TryGetLocal(name, out Type elseType))
                continue;
            if (TryCommonBranchType(thenType, elseType, out Type commonType))
            {
                FluRecordSchema? thenSchema = thenScope.SchemaOf(name);
                if (!parent.Define(name, commonType, thenSchema is not null && ReferenceEquals(thenSchema, elseScope.SchemaOf(name)) ? thenSchema : null))
                {
                    _diagnostics.Add(new("FLU-BIND-133", $"Variable '[{name}]' is already defined in an enclosing scope.", span));
                    continue;
                }
                promoted.Add(new(name, commonType));
                continue;
            }
            _diagnostics.Add(new("FLU-BIND-132", $"Variable '[{name}]' has incompatible branch types {Friendly(thenType)} and {Friendly(elseType)}.", span, new[] { Friendly(thenType), Friendly(elseType) }));
        }
        return promoted;
    }

    private static bool TryCommonBranchType(Type left, Type right, out Type common)
    {
        if (left == right)
        {
            common = left;
            return true;
        }
        if (left.IsAssignableFrom(right))
        {
            common = left;
            return true;
        }
        if (right.IsAssignableFrom(left))
        {
            common = right;
            return true;
        }
        common = null!;
        return false;
    }

    private BoundForEach? BindForEach(ForEachNode node, SymbolScope symbols, Type? previousPipelineType = null, FluRecordSchema? previousPipelineSchema = null)
    {
        BoundValue? source;
        FluRecordSchema? sourceSchema;
        if (node.Source is IdentifierExpression { Name: var name } && name.Equals("THEM", StringComparison.OrdinalIgnoreCase))
        {
            if (previousPipelineType is null)
            {
                _diagnostics.Add(new("FLU-BIND-181", "THEM refers to the previous pipeline, but no previous pipeline is available.", node.Source.Span));
                return null;
            }
            source = new BoundPipelineValue(previousPipelineType, node.Source.Span);
            sourceSchema = previousPipelineSchema;
        }
        else if (!TryBindValue(node.Source, null, RoleDirection.Input, "FOR EACH", null, symbols, out source, out _))
        {
            _diagnostics.Add(new("FLU-BIND-140", "FOR EACH source cannot be bound.", node.Source.Span));
            return null;
        }
        else
            sourceSchema = SchemaOf(source, symbols);
        Type? element = ClrTypeShape.GetElementType(source!.Type);
        if (element is null)
        {
            _diagnostics.Add(new("FLU-BIND-141", $"FOR EACH requires a collection, got {source.Type.Name}.", node.Source.Span));
            return null;
        }
        CollectTarget? target = node.CollectInto is { Length: > 0 } ? new CollectTarget(node.CollectInto) : null;
        var child = new SymbolScope(symbols, node.Parallelism is not null, target);
        FluRecordSchema? elementSchema = ContainsRecord(element) ? sourceSchema : null;
        if (!child.Define(node.Variable, element, elementSchema, iterator: true))
        {
            _diagnostics.Add(new("FLU-BIND-142", $"Iterator '[{node.Variable}]' conflicts with an existing binding.", node.Span));
            child.DefineLocal(node.Variable, element, elementSchema, iterator: true);
        }
        // IT always means the innermost loop's element; an outer loop's IT is shadowed, not reused.
        child.DefineLocal("IT", element, elementSchema, iterator: true);
        BoundBlock body = BindBlock(node.Body, child);
        Type? collectElement = null;
        if (target is not null)
        {
            if (target.Yields.Count == 0)
                _diagnostics.Add(new("FLU-BIND-244", $"FOR EACH ..., COLLECT INTO [{target.Name}] has no YIELD; the list is always empty.", node.Span, Severity: BindingDiagnosticSeverity.Warning));
            collectElement = CommonType(target.Yields.Select(x => x.Type));
            FluRecordSchema? collectSchema = CommonSchema(target.Yields.Select(x => x.Schema));
            DefineBinding(symbols, target.Name, collectElement.MakeArrayType(), node.Span, ContainsRecord(collectElement) ? collectSchema : null);
        }
        return new(node.Variable, source, element, node.Parallelism, body, node.Span, target?.Name, collectElement);
    }

    private BoundSet? BindSet(SetNode node, SymbolScope symbols)
    {
        if (!symbols.TryGet(node.Variable, out Type type))
        {
            _diagnostics.Add(new("FLU-BIND-245", $"SET [{node.Variable}] requires an existing variable; create it first, for example with CALCULATE ... INTO [{node.Variable}].", node.Span));
            return null;
        }
        if (symbols.IsIterator(node.Variable))
        {
            _diagnostics.Add(new("FLU-BIND-246", $"Loop variable '[{node.Variable}]' cannot be changed with SET.", node.Span));
            return null;
        }
        if (symbols.IsOutsideParallel(node.Variable))
        {
            _diagnostics.Add(new("FLU-BIND-247", $"SET [{node.Variable}] inside a PARALLEL loop would race with other iterations; use FOR EACH ..., COLLECT INTO [list] with YIELD instead.", node.Span));
            return null;
        }
        if (!TryBindValue(node.Value, type, RoleDirection.Input, "SET", null, symbols, out BoundValue? value, out _, "TO"))
        {
            _diagnostics.Add(new("FLU-BIND-248", $"SET value cannot be converted to {DescribeType(type, symbols.SchemaOf(node.Variable)?.Name)} for '[{node.Variable}]'.", node.Value.Span));
            return null;
        }
        CheckRecordSchema(symbols.SchemaOf(node.Variable), value, symbols, $"[{node.Variable}]", node.Value.Span);
        return new(node.Variable, value!, node.Span);
    }

    private BoundYield? BindYield(YieldNode node, SymbolScope symbols)
    {
        CollectTarget? target = symbols.NearestCollect();
        if (target is null)
        {
            _diagnostics.Add(new("FLU-BIND-243", "YIELD is only valid inside FOR EACH ..., COLLECT INTO [list], DO.", node.Span));
            return null;
        }
        if (!TryBindValue(node.Value, null, RoleDirection.Input, "YIELD", null, symbols, out BoundValue? value, out _))
        {
            _diagnostics.Add(new("FLU-BIND-249", "YIELD value cannot be bound.", node.Value.Span));
            return null;
        }
        target.Yields.Add((value!.Type, SchemaOf(value, symbols)));
        return new(value, node.Span);
    }

    private BoundCalculate BindCalculate(CalculateStageNode node, SymbolScope symbols) => new(BindExpression(node.Expression, symbols, null), node.ResultAlias, node.Span);

    private BoundCollect? BindCollect(CollectStageNode node, SymbolScope symbols, Type? pipelineType)
    {
        Type? declared = null;
        string? declaredRecord = null;
        if (node.ElementTypeName is not null && !TryResolveType(node.ElementTypeName, out declared, out declaredRecord))
        {
            _diagnostics.Add(new("FLU-BIND-240", $"Unknown COLLECT element type '{node.ElementTypeName}'.", node.Span));
            return null;
        }
        var values = new List<(BoundValue Value, Type ItemType, bool Spread)>();
        if (node.Values.Count == 0 && pipelineType is not null)
            values.Add(Item(new BoundPipelineValue(pipelineType, node.Span)));
        foreach (ExpressionNode expression in node.Values)
        {
            if (!TryBindValue(expression, null, RoleDirection.Input, "COLLECT", null, symbols, out BoundValue? value, out _))
            {
                _diagnostics.Add(new("FLU-BIND-242", "COLLECT value cannot be bound.", expression.Span));
                return null;
            }
            values.Add(Item(value!));
        }
        if (declared is null && values.Count == 0)
        {
            _diagnostics.Add(new("FLU-BIND-241", "COLLECT without values needs an element type, for example COLLECT AS TEXT INTO [lines].", node.Span));
            return null;
        }
        Type elementType = declared ?? CommonType(values.Select(x => x.ItemType));
        foreach ((BoundValue value, Type itemType, _) in values)
            if (!CanCoerce(itemType, elementType))
                _diagnostics.Add(new("FLU-BIND-242", $"COLLECT cannot add {Friendly(itemType)} to a list of {Friendly(elementType)}.", value.Span));
        var result = new BoundCollect(values.Select(x => new BoundCollectItem(x.Value, x.Spread)).ToArray(), elementType, node.ResultAlias, node.Span);
        FluRecordSchema? schema = SchemaByName(declaredRecord) ?? CommonSchema(values.Select(x => SchemaOf(x.Value, symbols)));
        if (schema is not null && ContainsRecord(elementType))
            _valueSchemas[result] = schema;
        return result;

        (BoundValue Value, Type ItemType, bool Spread) Item(BoundValue value)
        {
            Type? element = value.Type == typeof(string) ? null : ClrTypeShape.GetElementType(value.Type);
            // A list is spread unless the declared element type takes the list itself; CanCoerce alone is not
            // enough because anything converts to TEXT.
            bool spread = element is not null && (declared is null || (!declared.IsAssignableFrom(value.Type) && CanCoerce(element, declared)));
            return (value, spread ? element! : value.Type, spread);
        }
    }
    private BoundBlock BindBlock(BlockNode block, SymbolScope symbols) => new(BindStatements(block.Statements, symbols), block.Span);

    private BoundExpression BindExpression(ExpressionNode expression, SymbolScope symbols, Type? itemType) => expression switch
    {
        BinaryExpression binary => BindBinary(binary, symbols, itemType),
        BetweenExpression between => BindBetween(between, symbols, itemType),
        UnaryExpression unary => BindUnary(unary, symbols, itemType),
        PredicateExpression predicate => BindPredicate(predicate, symbols, itemType),
        IdentifierExpression { Name: var name } when itemType is not null && name.Equals("IT", StringComparison.OrdinalIgnoreCase) => ItemSelf(itemType, expression.Span),
        PropertyExpression property when itemType is not null && IsItemPath(property) => BindItemPropertyPath(property, itemType),
        IdentifierExpression identifier when itemType is not null => BindItemPropertyPath(identifier, itemType),
        _ => TryBindValue(expression, null, RoleDirection.Input, "EXPRESSION", null, symbols, out BoundValue? value, out _) ? new BoundValueExpression(value!, expression.Span) : ErrorExpression(expression)
    };

    private BoundExpression BindUnary(UnaryExpression unary, SymbolScope symbols, Type? itemType)
    {
        BoundExpression operand = BindExpression(unary.Operand, symbols, itemType);
        if (!_language.TryGetOperator(unary.Operator, out OperatorDescriptor descriptor) || descriptor.Arity != OperatorArity.Unary)
        {
            descriptor = new OperatorDescriptor($"operator:unknown:{unary.Operator.ToLowerInvariant()}", unary.Operator, 1, OperatorArity.Unary);
            _diagnostics.Add(new("FLU-BIND-154", $"Unknown unary operator '{unary.Operator}'.", unary.Span));
        }
        ValidateOperatorCompatibility(descriptor, operand, null, unary.Span);
        return new BoundUnaryExpression(descriptor, operand, unary.Span);
    }
    private BoundExpression BindPredicate(PredicateExpression predicate, SymbolScope symbols, Type? itemType)
    {
        if (!_language.TryGetPredicate(predicate.Predicate, out PredicateDescriptor descriptor))
        {
            BoundExpression unknownOperand = BindExpression(predicate.Operand, symbols, itemType);
            _diagnostics.Add(new("FLU-BIND-152", $"Unknown predicate '{predicate.Predicate}'.", predicate.Span));
            return new BoundPredicateExpression(new PredicateDescriptor($"predicate:unknown:{predicate.Predicate.ToLowerInvariant()}", predicate.Predicate, PredicateSyntaxKind.IsState), unknownOperand, predicate.Span);
        }
        BoundExpression operand = BindPredicateOperand(predicate.Operand, descriptor, symbols, itemType);
        if (!descriptor.CanApplyTo(operand.Type))
            _diagnostics.Add(new("FLU-BIND-152", $"Predicate '{descriptor.Name}' cannot evaluate {Friendly(operand.Type)}; expected {DescribeTypes(descriptor.SupportedOperandTypes)}.", predicate.Span));
        else if (!_predicates.CanEvaluate(descriptor.Name, operand.Type))
            _diagnostics.Add(new("FLU-BIND-153", $"Predicate '{descriptor.Name}' has no registered evaluator for {Friendly(operand.Type)}.", predicate.Span));
        return new BoundPredicateExpression(descriptor, operand, predicate.Span);
    }
    private BoundExpression BindPredicateOperand(ExpressionNode expression, PredicateDescriptor descriptor, SymbolScope symbols, Type? itemType)
    {
        if (expression is ReferenceExpression or InterpolatedReferenceExpression && descriptor.ReferenceOperandType is { } referenceType && TryBindValue(expression, referenceType, RoleDirection.Input, "EXPRESSION", null, symbols, out BoundValue? resolved, out _))
            return new BoundValueExpression(resolved!, expression.Span);
        BoundExpression operand = BindExpression(expression, symbols, itemType);
        if (descriptor.ReferenceOperandType is { } textTarget && operand.Type == typeof(string) && !descriptor.CanApplyTo(typeof(string)) && _resolvers.CanResolveText(textTarget))
        {
            BoundValue? text = operand is BoundValueExpression { Value: var value } ? value : new BoundExpressionValue(operand, operand.Span);
            if (TryRuntimeText(ref text, textTarget, "EXPRESSION", null, descriptor.Name, ResolutionSourceKind.Interpolation))
                return new BoundValueExpression(text!, expression.Span);
        }
        return operand;
    }
    private BoundExpression BindBinary(BinaryExpression binary, SymbolScope symbols, Type? itemType)
    {
        BoundExpression left = BindExpression(binary.Left, symbols, itemType);
        BoundExpression right = BindExpression(binary.Right, symbols, itemType);
        if (!_language.TryGetOperator(binary.Operator, out OperatorDescriptor descriptor) || descriptor.Arity != OperatorArity.Binary)
        {
            descriptor = new OperatorDescriptor($"operator:unknown:{binary.Operator.ToLowerInvariant()}", binary.Operator, 1);
            _diagnostics.Add(new("FLU-BIND-156", $"Unknown binary operator '{binary.Operator}'.", binary.Span));
        }
        if (descriptor.Compatibility == OperatorCompatibilityRule.Arithmetic)
        {
            if (!TryArithmeticType(descriptor.Evaluation, left, right, out Type resultType))
            {
                _diagnostics.Add(new("FLU-BIND-158", $"Operator '{descriptor.Name}' is not valid for {Friendly(left.Type)} and {Friendly(right.Type)}.", binary.Span));
                resultType = typeof(object);
            }
            var arithmetic = new BoundBinaryExpression(left, descriptor, right, binary.Span, resultType);
            if (resultType.IsArray && SchemaOf(left, symbols) is { } listSchema)
                _valueSchemas[arithmetic] = listSchema;
            return arithmetic;
        }
        ValidateOperatorCompatibility(descriptor, left, right, binary.Span);
        return new BoundBinaryExpression(left, descriptor, right, binary.Span);
    }
    private BoundExpression BindBetween(BetweenExpression between, SymbolScope symbols, Type? itemType)
    {
        BoundExpression operand = BindExpression(between.Operand, symbols, itemType);
        BoundExpression lower = BindExpression(between.Lower, symbols, itemType);
        BoundExpression upper = BindExpression(between.Upper, symbols, itemType);
        if (!_language.TryGetOperator(between.Operator, out OperatorDescriptor descriptor) || descriptor.Arity != OperatorArity.Ternary)
        {
            descriptor = new OperatorDescriptor($"operator:unknown:{between.Operator.ToLowerInvariant()}", between.Operator, 1, OperatorArity.Ternary);
            _diagnostics.Add(new("FLU-BIND-159", $"Unknown ternary operator '{between.Operator}'.", between.Span));
        }
        bool valid = IsOperatorCompatible(descriptor.Compatibility, operand.Type, lower.Type) && IsOperatorCompatible(descriptor.Compatibility, operand.Type, upper.Type);
        if (!valid)
            _diagnostics.Add(new("FLU-BIND-157", $"Operator '{descriptor.Name}' requires compatible bounds; got {Friendly(operand.Type)}, {Friendly(lower.Type)}, {Friendly(upper.Type)}.", between.Span));
        return new BoundBetweenExpression(descriptor, operand, lower, upper, between.Span);
    }
    private void ValidateOperatorCompatibility(OperatorDescriptor descriptor, BoundExpression left, BoundExpression? right, TextSpan span)
    {
        bool valid = right is null
            ? descriptor.Compatibility is OperatorCompatibilityRule.Any || descriptor.Compatibility == OperatorCompatibilityRule.BooleanOperand && left.Type == typeof(bool)
            : IsOperatorCompatible(descriptor.Compatibility, left.Type, right.Type);
        if (!valid)
        {
            string operands = right is null ? Friendly(left.Type) : $"{Friendly(left.Type)} and {Friendly(right.Type)}";
            _diagnostics.Add(new("FLU-BIND-158", $"Operator '{descriptor.Name}' is not valid for {operands}.", span));
        }
    }
    private bool IsOperatorCompatible(OperatorCompatibilityRule rule, Type left, Type right) => rule switch
    {
        OperatorCompatibilityRule.Any => true,
        OperatorCompatibilityRule.BooleanOperand => left == typeof(bool),
        OperatorCompatibilityRule.BooleanPair => left == typeof(bool) && right == typeof(bool),
        OperatorCompatibilityRule.ComparablePair => AreComparable(left, right),
        OperatorCompatibilityRule.OrderedPair => AreOrderCompatible(left, right),
        OperatorCompatibilityRule.ContainerContainsValue => CanContain(left, right),
        OperatorCompatibilityRule.ValueInContainer => right != typeof(string) && CanContain(right, left),
        OperatorCompatibilityRule.StringPair => left == typeof(string) && right == typeof(string),
        OperatorCompatibilityRule.TemporalPair => IsTemporal(left) && IsTemporal(right) && AreComparable(left, right),
        _ => false
    };
    private bool CanContain(Type containerType, Type valueType)
    {
        Type container = Nullable.GetUnderlyingType(containerType) ?? containerType;
        Type value = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (container == typeof(string))
            return value == typeof(string);
        if (typeof(IDictionary).IsAssignableFrom(container))
            return true;
        Type? element = ClrTypeShape.GetElementType(container);
        return element is not null && AreComparable(element, value);
    }
    private bool AreComparable(Type left, Type right)
    {
        Type a = Nullable.GetUnderlyingType(left) ?? left;
        Type b = Nullable.GetUnderlyingType(right) ?? right;
        if (a == typeof(object) || b == typeof(object))
            return true;
        if (a == b || a.IsAssignableFrom(b) || b.IsAssignableFrom(a))
            return true;
        if (IsNumeric(a) && IsNumeric(b))
            return true;
        return _conversions.CanConvert(a, b, out _, out _) || _conversions.CanConvert(b, a, out _, out _);
    }
    private bool AreOrderCompatible(Type left, Type right)
    {
        if (!AreComparable(left, right))
            return false;
        Type a = Nullable.GetUnderlyingType(left) ?? left;
        Type b = Nullable.GetUnderlyingType(right) ?? right;
        return IsNumeric(a) && IsNumeric(b) || IsTemporal(a) && IsTemporal(b) || typeof(IComparable).IsAssignableFrom(a) && (a == b || a.IsAssignableFrom(b) || b.IsAssignableFrom(a));
    }
    private static bool IsTemporal(Type type)
    {
        Type effective = Nullable.GetUnderlyingType(type) ?? type;
        return effective == typeof(DateOnly) || effective == typeof(TimeOnly) || effective == typeof(DateTime) || effective == typeof(DateTimeOffset) || effective == typeof(TimeSpan);
    }

    private BoundExpression BindItemPropertyPath(ExpressionNode expression, Type itemType)
    {
        string[] segments = PropertySegments(expression).ToArray();
        if (segments.Length > 1 && segments[0].Equals("IT", StringComparison.OrdinalIgnoreCase))
            segments = segments[1..];
        if (segments.Length == 0)
            return ErrorExpression(expression);
        Type currentType = itemType;
        FluRecordSchema? schema = ContainsRecord(itemType) ? _itemSchema : null;
        var steps = new List<Func<object, object?>>();
        foreach (string segment in segments)
        {
            if (currentType == typeof(FluRecord))
            {
                if (schema is null)
                {
                    string dynamicName = segment;
                    steps.Add(instance => ((FluRecord)instance).Get(dynamicName));
                    currentType = typeof(object);
                    continue;
                }
                if (!schema.TryGetField(segment, out FluRecordField field))
                {
                    _diagnostics.Add(new("FLU-BIND-150", $"Record '{schema.Name}' has no field '{segment}'.", expression.Span, Closest(schema.Fields.Select(x => x.Name), segment)));
                    return new BoundValueExpression(new BoundConstantValue(null, typeof(object), expression.Span), expression.Span);
                }
                string fieldName = field.Name;
                steps.Add(instance => ((FluRecord)instance).Get(fieldName));
                currentType = field.Type;
                schema = SchemaByName(field.RecordType);
                continue;
            }
            PropertyInfo? property = FindProperty(currentType, segment);
            if (property is null)
            {
                string[] suggestions = ClosestProperties(currentType, segment);
                _diagnostics.Add(new("FLU-BIND-150", $"'{Friendly(currentType)}' has no property '{segment}'.", expression.Span, suggestions));
                return new BoundValueExpression(new BoundConstantValue(null, typeof(object), expression.Span), expression.Span);
            }
            steps.Add(instance => property.GetValue(instance));
            currentType = property.PropertyType;
            if (!ContainsRecord(currentType))
                schema = null;
        }
        object? Access(object instance)
        {
            object? current = instance;
            foreach (Func<object, object?> step in steps)
            {
                if (current is null)
                    return null;
                current = step(current);
            }
            return current;
        }
        var result = new BoundItemPropertyExpression(string.Join('.', segments), currentType, Access, expression.Span);
        if (schema is not null && ContainsRecord(currentType))
            _valueSchemas[result] = schema;
        return result;
    }
    private static IEnumerable<string> PropertySegments(ExpressionNode expression)
    {
        switch (expression)
        {
            case IdentifierExpression identifier:
                yield return identifier.Name;
                break;
            case PropertyExpression property:
                foreach (string segment in PropertySegments(property.Target))
                    yield return segment;
                yield return property.Property;
                break;
        }
    }
    private static string[] ClosestProperties(Type type, string requested) => Closest(AllProperties(type).Select(x => x.Name), requested);
    private static string[] Closest(IEnumerable<string> names, string requested) => names.Distinct(StringComparer.OrdinalIgnoreCase).Select(name => (Name: name, Distance: EditDistance(name, requested))).OrderBy(x => x.Distance).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(3).Select(x => x.Name).ToArray();
    private static IEnumerable<PropertyInfo> AllProperties(Type type)
    {
        IEnumerable<PropertyInfo> properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        if (type.IsInterface)
            properties = properties.Concat(type.GetInterfaces().SelectMany(x => x.GetProperties(BindingFlags.Public | BindingFlags.Instance)));
        return properties.Where(x => x.GetIndexParameters().Length == 0);
    }
    /// <summary>Finds a public instance property, including one an interface inherits from its base interfaces.</summary>
    private static PropertyInfo? FindProperty(Type type, string name)
    {
        PropertyInfo[] matches = AllProperties(type).Where(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.FirstOrDefault(x => x.Name.Equals(name, StringComparison.Ordinal)) ?? matches.FirstOrDefault();
    }
    private static bool IsItemPath(ExpressionNode expression) => expression switch
    {
        IdentifierExpression => true,
        PropertyExpression property => IsItemPath(property.Target),
        _ => false
    };
    private static BoundItemPropertyExpression ItemSelf(Type itemType, TextSpan span) => new("IT", itemType, static instance => instance, span);
    private BoundExpression WithItemSchema(FluRecordSchema? schema, Func<BoundExpression> bind)
    {
        FluRecordSchema? previous = _itemSchema;
        _itemSchema = schema;
        try
        {
            return bind();
        }
        finally
        {
            _itemSchema = previous;
        }
    }
    private static int EditDistance(string left, string right)
    {
        left = left.ToUpperInvariant();
        right = right.ToUpperInvariant();
        int[,] matrix = new int[left.Length + 1, right.Length + 1];
        for (int i = 0; i <= left.Length; i++)
            matrix[i, 0] = i;
        for (int j = 0; j <= right.Length; j++)
            matrix[0, j] = j;
        for (int i = 1; i <= left.Length; i++)
            for (int j = 1; j <= right.Length; j++)
                matrix[i, j] = Math.Min(Math.Min(matrix[i - 1, j] + 1, matrix[i, j - 1] + 1), matrix[i - 1, j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
        return matrix[left.Length, right.Length];
    }

    private BoundExpression ErrorExpression(ExpressionNode expression)
    {
        _diagnostics.Add(new("FLU-BIND-151", "Expression cannot be bound.", expression.Span));
        return new BoundValueExpression(new BoundConstantValue(null, typeof(object), expression.Span), expression.Span);
    }

    private bool TryBindValue(ExpressionNode expression, Type? expected, RoleDirection direction, string verb, string? qualifier, SymbolScope symbols, out BoundValue? bound, out int cost, string? roleName = null)
    {
        if (direction == RoleDirection.Output)
        {
            if (expression is VariableExpression output)
            {
                bound = new BoundVariableValue(output.Name, expected ?? typeof(object), true, output.Span);
                cost = 0;
                return true;
            }
            bound = null;
            cost = 0;
            return false;
        }
        switch (expression)
        {
            case BinaryExpression or BetweenExpression or UnaryExpression or PredicateExpression:
                BoundExpression expressionValue = BindExpression(expression, symbols, null);
                bound = new BoundExpressionValue(expressionValue, expression.Span);
                return ApplyExpectedOrResolve(ref bound, expected, expression.Span, verb, qualifier, roleName, out cost);
            case VariableExpression variable:
                if (!symbols.TryGet(variable.Name, out Type variableType))
                {
                    NoteUndefined(variable.Name, variable.Span, symbols);
                    bound = null;
                    cost = 0;
                    return false;
                }
                bound = new BoundVariableValue(variable.Name, variableType, false, variable.Span);
                return ApplyExpectedOrResolve(ref bound, expected, variable.Span, verb, qualifier, roleName, out cost);
            case PropertyExpression property:
                if (TryBindProperty(property, symbols, out BoundPropertyValue? propertyValue))
                {
                    bound = propertyValue;
                    return ApplyExpectedOrResolve(ref bound, expected, property.Span, verb, qualifier, roleName, out cost);
                }
                if (RootVariable(property) is not null)
                {
                    bound = null;
                    cost = 0;
                    return false;
                }
                if (expected is not null && ResolveText(string.Join('.', PropertySegments(property)), expected, property.Span, verb, qualifier, roleName, ResolutionSourceKind.Identifier, out bound, out cost))
                    return true;
                bound = null;
                cost = 0;
                return false;
            case InterpolatedStringExpression interpolation:
                if (!TryBindInterpolation(interpolation.Parts, interpolation.Span, verb, qualifier, symbols, out bound))
                {
                    cost = 0;
                    return false;
                }
                return ApplyExpectedOrResolve(ref bound, expected, interpolation.Span, verb, qualifier, roleName, out cost);
            case InterpolatedReferenceExpression interpolatedReference:
                if (!TryBindInterpolation(interpolatedReference.Parts, interpolatedReference.Span, verb, qualifier, symbols, out bound))
                {
                    cost = 0;
                    return false;
                }
                if (expected is null || expected == typeof(string) || expected == typeof(object))
                {
                    cost = 0;
                    return true;
                }
                cost = 4;
                return TryRuntimeText(ref bound, expected, verb, qualifier, roleName, ResolutionSourceKind.Reference);
            case LiteralExpression literal:
                if (literal.Value is null)
                {
                    if (expected is null)
                    {
                        bound = new BoundConstantValue(null, typeof(object), literal.Span);
                        cost = 0;
                        return true;
                    }
                    bool acceptsNull = !expected.IsValueType || Nullable.GetUnderlyingType(expected) is not null;
                    if (!acceptsNull)
                    {
                        bound = null;
                        cost = 0;
                        return false;
                    }
                    bound = new BoundConstantValue(null, expected, literal.Span, ConversionKind.Assignable, 1);
                    cost = 1;
                    return true;
                }
                if (expected is null)
                {
                    Type literalType = literal.Value.GetType();
                    bound = new BoundConstantValue(literal.Value, literalType, literal.Span);
                    cost = 0;
                    return true;
                }
                if (_conversions.TryConvert(literal.Value, expected, out ConversionResult? conversion))
                {
                    bound = new BoundConstantValue(conversion!.Value, expected, literal.Span, conversion.Kind, conversion.Cost);
                    cost = conversion.Cost;
                    return true;
                }
                return ResolveText(literal.Value.ToString() ?? string.Empty, expected, literal.Span, verb, qualifier, roleName, ResolutionSourceKind.Literal, out bound, out cost);
            case ReferenceExpression reference:
                if (expected is null)
                {
                    bound = new BoundConstantValue(reference.Value, typeof(string), reference.Span);
                    cost = 0;
                    return true;
                }
                return ResolveText(reference.Value, expected, reference.Span, verb, qualifier, roleName, ResolutionSourceKind.Reference, out bound, out cost);
            case IdentifierExpression identifier:
                if (identifier.Name.Equals("IT", StringComparison.OrdinalIgnoreCase) && symbols.TryGet("IT", out Type itemType))
                {
                    bound = new BoundVariableValue("it", itemType, false, identifier.Span);
                    return ApplyExpectedOrResolve(ref bound, expected, identifier.Span, verb, qualifier, roleName, out cost);
                }
                if (expected is null)
                {
                    bound = new BoundConstantValue(identifier.Name, typeof(string), identifier.Span);
                    cost = 0;
                    return true;
                }
                return ResolveText(identifier.Name, expected, identifier.Span, verb, qualifier, roleName, ResolutionSourceKind.Identifier, out bound, out cost);
            default:
                bound = null;
                cost = 0;
                return false;
        }
    }

    private bool ResolveText(string text, Type expected, TextSpan span, string verb, string? qualifier, string? roleName, ResolutionSourceKind sourceKind, out BoundValue? bound, out int cost)
    {
        var context = new ResolutionContext(expected, roleName, verb, qualifier, _services, SourceKind: sourceKind);
        ResolutionResult resolution = _resolvers.Resolve(text, expected, context);
        if (resolution.Success)
        {
            bound = new BoundConstantValue(resolution.Value, expected, span, ConversionKind.Resolution, 4);
            cost = 4;
            return true;
        }
        if (resolution.Status == ResolutionStatus.Ambiguous)
        {
            _diagnostics.Add(new("FLU-BIND-171", $"Value '{text}' has multiple matching resolvers for {Friendly(expected)}.", span, resolution.Candidates.Select(x => x.Resolver).ToArray()));
        }
        bound = null;
        cost = 0;
        return false;
    }
    /// <summary>
    /// Applies the conversion planner and, when no conversion exists, accepts run-time text for a type the
    /// resolvers understand (FILE, DIRECTORY, URI, enums, parseable values). Run-time resolution costs more than
    /// any literal or conversion so exact overloads still win.
    /// </summary>
    private bool ApplyExpectedOrResolve(ref BoundValue? value, Type? expected, TextSpan span, string verb, string? qualifier, string? roleName, out int cost)
    {
        BoundValue? original = value;
        if (ApplyExpected(ref value, expected, span, out cost))
            return true;
        value = original;
        cost = RuntimeResolutionCost;
        return TryRuntimeText(ref value, expected, verb, qualifier, roleName, ResolutionSourceKind.Interpolation);
    }
    private const int RuntimeResolutionCost = 8;
    private bool TryRuntimeText(ref BoundValue? value, Type? expected, string verb, string? qualifier, string? roleName, ResolutionSourceKind sourceKind)
    {
        if (value is null || expected is null || value.Type != typeof(string) || !_resolvers.CanResolveText(expected))
            return false;
        var context = new ResolutionContext(expected, roleName, verb, qualifier, _services, SourceKind: sourceKind);
        ValueResolverRegistry resolvers = _resolvers;
        Type target = expected;
        value = new BoundTextResolutionValue(value, target, text => resolvers.Resolve(text, target, context), value.Span, ProbeShape(value, target, context));
        return true;
    }
    /// <summary>
    /// Resolves the literal skeleton of an interpolation ("[dir]/report.md" becomes "x/report.md") so overload
    /// ranking can see that the text is shaped like a file path. Returns null when there is no literal text.
    /// </summary>
    private object? ProbeShape(BoundValue value, Type target, ResolutionContext context)
    {
        if (value is not BoundInterpolatedValue interpolated || !interpolated.Parts.Any(x => x is BoundConstantValue { Value: string { Length: > 0 } }))
            return null;
        string skeleton = string.Concat(interpolated.Parts.Select(x => x is BoundConstantValue { Value: string text } ? text : "x"));
        try
        {
            ResolutionResult result = _resolvers.Resolve(skeleton, target, context);
            return result.Success ? result.Value : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or FormatException or IOException)
        {
            return null;
        }
    }
    private bool TryBindInterpolation(IReadOnlyList<ExpressionNode> source, TextSpan span, string verb, string? qualifier, SymbolScope symbols, out BoundValue? bound)
    {
        var parts = new List<BoundValue>();
        _interpolationDepth++;
        try
        {
            foreach (ExpressionNode part in source)
            {
                if (!TryBindValue(part, null, RoleDirection.Input, verb, qualifier, symbols, out BoundValue? partValue, out _))
                {
                    bound = null;
                    return false;
                }
                parts.Add(partValue!);
            }
        }
        finally
        {
            _interpolationDepth--;
        }
        bound = new BoundInterpolatedValue(parts, span);
        return true;
    }
    /// <summary>
    /// Errors that only say a value could not be used. When a statement reads the result of a statement that already
    /// failed, these follow from the first error and are dropped; errors about names, fields or structure are kept.
    /// </summary>
    private static readonly HashSet<string> CascadeCodes = new(StringComparer.Ordinal)
    {
        "FLU-BIND-010", "FLU-BIND-011", "FLU-BIND-120", "FLU-BIND-122", "FLU-BIND-123", "FLU-BIND-124", "FLU-BIND-130",
        "FLU-BIND-140", "FLU-BIND-141", "FLU-BIND-151", "FLU-BIND-152", "FLU-BIND-153", "FLU-BIND-157", "FLU-BIND-158",
        "FLU-BIND-160", "FLU-BIND-161", "FLU-BIND-162", "FLU-BIND-165", "FLU-BIND-167", "FLU-BIND-168", "FLU-BIND-170",
        "FLU-BIND-205", "FLU-BIND-211", "FLU-BIND-234", "FLU-BIND-242", "FLU-BIND-248", "FLU-BIND-249"
    };
    private static IEnumerable<string> ResultAliases(StatementNode statement) => statement switch
    {
        PipelineNode pipeline => pipeline.Stages.Select(stage => stage switch
        {
            SentenceNode sentence => sentence.ResultAlias,
            FilterStageNode filter => filter.ResultAlias,
            CheckStageNode check => check.ResultAlias,
            CollectionStageNode collection => collection.ResultAlias,
            CalculateStageNode calculate => calculate.ResultAlias,
            CollectStageNode collect => collect.ResultAlias,
            _ => null
        }).OfType<string>(),
        ForEachNode { CollectInto: { } target } => [target],
        _ => []
    };
    private void NoteUndefined(string name, TextSpan span, SymbolScope symbols)
    {
        if (symbols.IsFailed(name))
        {
            _usedFailedResult = true;
            return;
        }
        string message = _interpolationDepth > 0
            ? $"Variable '[{name}]' is not defined. To write literal brackets in text, escape them as \\[ and \\]."
            : $"Variable '[{name}]' is not defined.";
        if (!_pendingUndefined.Any(x => x.Message == message && x.Span == span))
            _pendingUndefined.Add(new("FLU-BIND-135", message, span));
    }
    private static VariableExpression? RootVariable(ExpressionNode expression) => expression switch
    {
        VariableExpression variable => variable,
        PropertyExpression property => RootVariable(property.Target),
        _ => null
    };
    private bool ApplyExpected(ref BoundValue? value, Type? expected, TextSpan span, out int cost)
    {
        if (expected is null)
        {
            cost = 0;
            return true;
        }
        ConversionPlanningResult planning = _conversions.Plan(value!.Type, expected);
        if (!planning.Success)
        {
            if (planning.Status == ConversionPlanningStatus.Ambiguous)
                _diagnostics.Add(new("FLU-BIND-170", $"Conversion from {Friendly(value.Type)} to {Friendly(expected)} is ambiguous.", span, planning.Alternatives.Select(x => x.Signature).ToArray()));
            cost = 0;
            return false;
        }
        ConversionPlan plan = planning.Plan!;
        cost = plan!.Cost;
        if (plan.Kind != ConversionKind.Exact)
            value = new BoundConversionValue(value, expected, plan.Kind, plan.Cost, value.Span, plan);
        return true;
    }
    private static Type SlotBindingType(RoleSlotDescriptor slot) => slot.Cardinality is RoleCardinality.OneOrMore or RoleCardinality.ZeroOrMore ? slot.TypeShape.ElementType ?? slot.ValueType : slot.ValueType;
    private static bool QualifierMatches(QualifierDescriptor? qualifier, VerbImplementationDescriptor implementation, SentencePattern pattern)
    {
        if (qualifier is null)
            return true;
        if (implementation.Qualifiers.Contains(qualifier.Name, StringComparer.OrdinalIgnoreCase))
            return true;
        if (implementation.Qualifiers.Count > 0)
            return false;
        if (qualifier.TargetType is null)
            return false;
        Type target = qualifier.TargetType;
        if (target == implementation.ResultType || target.IsAssignableFrom(implementation.ResultType) || ClrTypeShape.GetElementType(implementation.ResultType) == target)
            return true;
        return pattern.Roles.Any(role => role.Name.Equals("WHAT", StringComparison.OrdinalIgnoreCase) && (role.ValueType == target || role.TypeShape.ElementType == target));
    }
    private void RegisterOutputs(BoundSentence sentence, SymbolScope symbols)
    {
        foreach (BoundVariableValue variable in sentence.Roles.Where(x => x.Slot.Direction is RoleDirection.Output or RoleDirection.InputOutput).SelectMany(x => x.Values).OfType<BoundVariableValue>().Where(x => x.IsOutput))
            DefineBinding(symbols, variable.Name, variable.VariableType, variable.Span);
        if (sentence.ResultAlias is { Length: > 0 } alias)
            DefineBinding(symbols, alias, sentence.ResultType, sentence.Span);
    }
    private void DefineBinding(SymbolScope symbols, string name, Type type, TextSpan span, FluRecordSchema? schema = null)
    {
        if (!symbols.Define(name, type, schema))
            _diagnostics.Add(new("FLU-BIND-131", $"Variable '[{name}]' is already defined; bindings are immutable.", span));
    }

    private static int CandidateFit(Candidate candidate) => candidate.Roles.SelectMany(x => x.Values).Sum(value => value switch
    {
        BoundConstantValue constant => constant.Value switch
        {
            FileInfo file when file.Exists => 3,
            DirectoryInfo directory when directory.Exists => 3,
            FileInfo file when !string.IsNullOrEmpty(file.Extension) => 1,
            _ => 0
        },
        BoundTextResolutionValue { Probe: FileInfo probe } when !string.IsNullOrEmpty(probe.Extension) => 1,
        _ => 0
    });
    private bool TryBindProperty(PropertyExpression property, SymbolScope symbols, out BoundPropertyValue? bound)
    {
        bound = null;
        return TryRoot(property.Target, symbols, out BoundValue? target) && TryAccessor(target!, property.Property, property.Span, symbols, out bound);
    }
    private bool TryRoot(ExpressionNode expression, SymbolScope symbols, out BoundValue? value)
    {
        if (expression is VariableExpression variable)
        {
            if (symbols.TryGet(variable.Name, out Type type))
            {
                value = new BoundVariableValue(variable.Name, type, false, variable.Span);
                return true;
            }
            NoteUndefined(variable.Name, variable.Span, symbols);
        }
        if (expression is PropertyExpression property && TryRoot(property.Target, symbols, out BoundValue? nested) && TryAccessor(nested!, property.Property, property.Span, symbols, out BoundPropertyValue? access))
        {
            value = access;
            return true;
        }
        value = null;
        return false;
    }
    /// <summary>Binds one member access. Record fields are typed by the record declaration when it is known.</summary>
    private bool TryAccessor(BoundValue target, string name, TextSpan span, SymbolScope symbols, out BoundPropertyValue? bound)
    {
        if (target.Type == typeof(FluRecord))
        {
            FluRecordSchema? schema = SchemaOf(target, symbols);
            if (schema is null)
            {
                bound = new(target, name, typeof(object), instance => ((FluRecord)instance).Get(name), span);
                return true;
            }
            if (!schema.TryGetField(name, out FluRecordField field))
            {
                _diagnostics.Add(new("FLU-BIND-235", $"Record '{schema.Name}' has no field '{name}'.", span, Closest(schema.Fields.Select(x => x.Name), name)));
                bound = null;
                return false;
            }
            string fieldName = field.Name;
            bound = new(target, field.Name, field.Type, instance => ((FluRecord)instance).Get(fieldName), span);
            if (SchemaByName(field.RecordType) is { } nested)
                _valueSchemas[bound] = nested;
            return true;
        }
        if (!TryCompileAccessor(target.Type, name, out Type? type, out Func<object, object?>? accessor))
        {
            bound = null;
            return false;
        }
        bound = new(target, name, type!, accessor!, span);
        if (ContainsRecord(type!) && SchemaOf(target, symbols) is { } inherited)
            _valueSchemas[bound] = inherited;
        return true;
    }
    private static bool TryCompileAccessor(Type type, string propertyName, out Type? propertyType, out Func<object, object?>? accessor)
    {
        if (type == typeof(FluRecord))
        {
            propertyType = typeof(object);
            accessor = instance => ((FluRecord)instance).Get(propertyName);
            return true;
        }
        PropertyInfo? property = FindProperty(type, propertyName);
        if (property is null)
        {
            propertyType = null;
            accessor = null;
            return false;
        }
        var instanceParameter = System.Linq.Expressions.Expression.Parameter(typeof(object), "instance");
        var cast = System.Linq.Expressions.Expression.Convert(instanceParameter, property.DeclaringType ?? type);
        var read = System.Linq.Expressions.Expression.Property(cast, property);
        accessor = System.Linq.Expressions.Expression.Lambda<Func<object, object?>>(System.Linq.Expressions.Expression.Convert(read, typeof(object)), instanceParameter).Compile();
        propertyType = property.PropertyType;
        return true;
    }
    private static bool TryGetConstantDecimal(BoundExpression expression, out decimal value)
    {
        if (expression is BoundValueExpression { Value: BoundConstantValue constant } && constant.Value is not null && IsNumeric(constant.Value.GetType()))
        {
            try
            {
                value = Convert.ToDecimal(constant.Value, CultureInfo.InvariantCulture);
                return true;
            }
            catch { }
        }
        value = 0;
        return false;
    }
    private static bool IsNumeric(Type type) => Type.GetTypeCode(Nullable.GetUnderlyingType(type) ?? type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or TypeCode.Decimal;
    private static bool IsIntegral(Type type) => Type.GetTypeCode(Nullable.GetUnderlyingType(type) ?? type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64;

    /// <summary>
    /// Integer width of an arithmetic operand: 32 or 64 for integers and for literals written without a decimal point,
    /// 0 otherwise. A literal such as 1.0 keeps its scale, so it stays a NUMBER.
    /// </summary>
    private static int IntegralWidth(BoundExpression expression)
    {
        Type type = Nullable.GetUnderlyingType(expression.Type) ?? expression.Type;
        if (expression is BoundValueExpression { Value: BoundConstantValue { Value: decimal literal } } && literal.Scale == 0)
            return literal is >= int.MinValue and <= int.MaxValue ? 32 : literal is >= long.MinValue and <= long.MaxValue ? 64 : 0;
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 => 32,
            TypeCode.UInt32 or TypeCode.Int64 => 64,
            _ => 0
        };
    }

    /// <summary>
    /// Result type of + - * / %. Whole numbers stay whole (INTEGER, widening to 64 bits) except for division,
    /// which is always NUMBER. + joins text when either side is text and appends to a list when the left side
    /// is a list. Dates and durations support date ± duration, date - date and duration ± duration.
    /// </summary>
    private bool TryArithmeticType(OperatorEvaluationKind operation, BoundExpression left, BoundExpression right, out Type result)
    {
        Type l = Nullable.GetUnderlyingType(left.Type) ?? left.Type;
        Type r = Nullable.GetUnderlyingType(right.Type) ?? right.Type;
        Type? leftElement = l == typeof(string) ? null : ClrTypeShape.GetElementType(l);
        if (operation == OperatorEvaluationKind.Add && leftElement is not null)
        {
            Type? rightElement = r == typeof(string) ? null : ClrTypeShape.GetElementType(r);
            result = leftElement.MakeArrayType();
            return CanCoerce(rightElement ?? r, leftElement);
        }
        if (operation == OperatorEvaluationKind.Add && (l == typeof(string) || r == typeof(string)))
        {
            result = typeof(string);
            return true;
        }
        if (l == typeof(object) || r == typeof(object))
        {
            result = typeof(object);
            return true;
        }
        if (IsNumeric(l) && IsNumeric(r))
        {
            int width = Math.Min(IntegralWidth(left), IntegralWidth(right)) == 0 ? 0 : Math.Max(IntegralWidth(left), IntegralWidth(right));
            result = operation == OperatorEvaluationKind.Divide || width == 0 ? typeof(decimal) : width == 64 ? typeof(long) : typeof(int);
            return true;
        }
        if (operation is OperatorEvaluationKind.Add or OperatorEvaluationKind.Subtract)
        {
            bool leftDate = l == typeof(DateTime) || l == typeof(DateTimeOffset) || l == typeof(DateOnly);
            if (leftDate && r == typeof(TimeSpan) || l == typeof(TimeSpan) && r == typeof(TimeSpan))
            {
                result = l;
                return true;
            }
            if (operation == OperatorEvaluationKind.Subtract && leftDate && l == r)
            {
                result = typeof(TimeSpan);
                return true;
            }
        }
        result = typeof(object);
        return false;
    }

    private bool CanCoerce(Type source, Type target)
    {
        Type s = Nullable.GetUnderlyingType(source) ?? source;
        Type t = Nullable.GetUnderlyingType(target) ?? target;
        if (t == typeof(object) || s == t || t.IsAssignableFrom(s) || IsNumeric(s) && IsNumeric(t) || t == typeof(string))
            return true;
        return _conversions.CanConvert(s, t, out _, out _);
    }

    private static Type CommonType(IEnumerable<Type> source)
    {
        Type[] types = source.Distinct().ToArray();
        if (types.Length == 0)
            return typeof(object);
        if (types.Length == 1)
            return types[0];
        if (types.All(IsNumeric))
            return types.All(IsIntegral) ? typeof(long) : typeof(decimal);
        Type common = types[0];
        foreach (Type type in types.Skip(1))
        {
            if (!TryCommonBranchType(common, type, out Type next))
                return typeof(object);
            common = next;
        }
        return common;
    }

    private static FluRecordSchema? CommonSchema(IEnumerable<FluRecordSchema?> source)
    {
        FluRecordSchema?[] schemas = source.Distinct().ToArray();
        return schemas.Length == 1 ? schemas[0] : null;
    }

    private static bool ContainsRecord(Type type)
    {
        if (type == typeof(FluRecord))
            return true;
        if (type.IsArray)
            return ContainsRecord(type.GetElementType()!);
        return type.IsGenericType && type.GetGenericArguments().Any(ContainsRecord);
    }

    private FluRecordSchema? SchemaByName(string? name) => name is not null && _recordSchemas.TryGetValue(name, out FluRecordSchema? schema) ? schema : null;

    private FluRecordSchema? SchemaOf(BoundValue? value, SymbolScope symbols)
    {
        if (value is null || !ContainsRecord(value.Type) && value is not BoundConversionValue)
            return null;
        if (_valueSchemas.TryGetValue(value, out FluRecordSchema? annotated))
            return annotated;
        return value switch
        {
            BoundVariableValue variable => symbols.SchemaOf(variable.Name),
            BoundPipelineValue => _pipelineSchema,
            BoundConversionValue conversion => SchemaOf(conversion.Source, symbols),
            BoundExpressionValue expression => SchemaOf(expression.Expression, symbols),
            _ => null
        };
    }

    private FluRecordSchema? SchemaOf(BoundExpression expression, SymbolScope symbols)
    {
        if (_valueSchemas.TryGetValue(expression, out FluRecordSchema? annotated))
            return annotated;
        return expression switch
        {
            BoundValueExpression value => SchemaOf(value.Value, symbols),
            BoundItemPropertyExpression { Property: "IT" } when ContainsRecord(expression.Type) => _itemSchema,
            _ => null
        };
    }

    private FluRecordSchema? StageSchema(BoundStage stage, SymbolScope symbols)
    {
        if (!ContainsRecord(stage.ResultType))
            return null;
        return stage switch
        {
            BoundRecordCreate create => create.Schema,
            BoundScriptCall call => call.Callable.ReturnSchema,
            BoundFilter filter => SchemaOf(filter.Source, symbols),
            BoundCollection collection => collection.Argument is not null && collection.Semantic is IntrinsicSemanticKind.Min or IntrinsicSemanticKind.Max ? SchemaOf(collection.Argument, symbols) : SchemaOf(collection.Source, symbols),
            BoundCollect collect => _valueSchemas.GetValueOrDefault(collect),
            BoundCalculate calculate => SchemaOf(calculate.Expression, symbols),
            _ => null
        };
    }

    private void CheckRecordSchema(FluRecordSchema? expected, BoundValue? value, SymbolScope symbols, string target, TextSpan span)
    {
        if (expected is null || value is null)
            return;
        FluRecordSchema? actual = SchemaOf(value, symbols);
        if (actual is not null && !ReferenceEquals(actual, expected))
            _diagnostics.Add(new("FLU-BIND-236", $"{target} expects record {expected.Name}, got {actual.Name}.", span));
    }

    private static string DescribeType(Type type, string? recordName) => recordName ?? Friendly(type);
    private static string Friendly(Type type) => type.IsGenericType ? $"{type.Name[..type.Name.IndexOf('`')]}<{string.Join(',', type.GetGenericArguments().Select(Friendly))}>" : type.Name;
    private static string DescribeTypes(IReadOnlyList<Type> types) => types.Count == 0 ? "any" : string.Join(", ", types.Select(Friendly));
    private static string Signature(VerbImplementationDescriptor implementation, SentencePattern pattern) => $"{implementation.Name}({string.Join(", ", pattern.Roles.Select(role => $"{role.Name}:{role.ValueType.Name}:{role.Cardinality}"))})";
    private sealed record Candidate(VerbImplementationDescriptor Implementation, SentencePattern Pattern, IReadOnlyList<BoundRole> Roles, int Cost);
    private sealed record CandidateResult(Candidate? Candidate, string Reason)
    {
        public static CandidateResult Ok(Candidate candidate) => new(candidate, string.Empty); public static CandidateResult Fail(string reason) => new(null, reason);
    }
    /// <summary>A FOR EACH ..., COLLECT INTO target and the static types of the values its body yields.</summary>
    private sealed class CollectTarget(string name)
    {
        public string Name { get; } = name;
        public List<(Type Type, FluRecordSchema? Schema)> Yields { get; } = [];
    }

    private sealed class SymbolScope(SymbolScope? parent, bool parallelBoundary = false, CollectTarget? collect = null)
    {
        private readonly Dictionary<string, Type> _symbols = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FluRecordSchema> _schemas = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _iterators = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, Type> LocalSymbols => _symbols;
        /// <summary>Records that the statement meant to define the variable failed to bind.</summary>
        public void MarkFailed(string name) => _failed.Add(name);
        public bool IsFailed(string name) => !_symbols.ContainsKey(name) && (_failed.Contains(name) || parent?.IsFailed(name) == true);
        public bool Define(string name, Type type, FluRecordSchema? schema = null, bool iterator = false)
        {
            if (_symbols.ContainsKey(name) || (parent is not null && parent.TryGet(name, out _)))
                return false;
            DefineLocal(name, type, schema, iterator);
            return true;
        }
        public void DefineLocal(string name, Type type, FluRecordSchema? schema = null, bool iterator = false)
        {
            _symbols[name] = type;
            if (schema is not null)
                _schemas[name] = schema;
            else
                _schemas.Remove(name);
            if (iterator)
                _iterators.Add(name);
        }
        public bool TryGetLocal(string name, out Type type) => _symbols.TryGetValue(name, out type!);
        public bool TryGet(string name, out Type type)
        {
            if (_symbols.TryGetValue(name, out type!))
                return true;
            if (parent is not null)
                return parent.TryGet(name, out type!);
            type = null!;
            return false;
        }
        public FluRecordSchema? SchemaOf(string name) => _symbols.ContainsKey(name) ? _schemas.GetValueOrDefault(name) : parent?.SchemaOf(name);
        public bool IsIterator(string name) => _symbols.ContainsKey(name) ? _iterators.Contains(name) : parent?.IsIterator(name) == true;
        /// <summary>True when the variable is defined outside the nearest enclosing PARALLEL loop body.</summary>
        public bool IsOutsideParallel(string name)
        {
            bool crossed = false;
            for (SymbolScope? scope = this; scope is not null; scope = scope.Parent)
            {
                if (scope._symbols.ContainsKey(name))
                    return crossed;
                if (scope.ParallelBoundary)
                    crossed = true;
            }
            return false;
        }
        public CollectTarget? NearestCollect()
        {
            for (SymbolScope? scope = this; scope is not null; scope = scope.Parent)
                if (scope.Collect is not null)
                    return scope.Collect;
            return null;
        }
        private SymbolScope? Parent => parent;
        private bool ParallelBoundary => parallelBoundary;
        private CollectTarget? Collect => collect;
    }
}
