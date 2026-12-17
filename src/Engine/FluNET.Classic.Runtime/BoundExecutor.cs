using FluNET.Classic.Binding;
using FluNET.Classic.Core;
using FluNET.Classic.Syntax;
using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace FluNET.Classic.Runtime;

public sealed record RuntimeDiagnostic(string Code, string Message, TextSpan? Span = null);
public sealed record RuntimeResult(RuntimeState State, IReadOnlyList<RuntimeDiagnostic> Diagnostics, IReadOnlyList<ExecutionTraceEntry>? Trace = null)
{
    public bool Success => Diagnostics.Count == 0;
    public object? Result => State.PipelineValue;
}

public sealed class BoundExecutor : IDisposable
{
    private readonly IServiceProvider? _services; private readonly ValueConversionRegistry _conversions; private readonly PredicateRegistry _predicates; private readonly ICapabilityPolicy _capabilities; private readonly ExecutionPolicy _policy; private readonly OperatorEvaluatorRegistry _operatorEvaluators; private readonly IExecutionObserver _observer; private readonly SemaphoreSlim _observerGate = new(1, 1); private readonly AsyncLocal<ExecutionRun?> _run = new();
    public BoundExecutor(ValueConversionRegistry conversions, PredicateRegistry predicates, ICapabilityPolicy capabilities, IServiceProvider? services = null, ExecutionPolicy? policy = null, OperatorEvaluatorRegistry? operatorEvaluators = null, IExecutionObserver? observer = null)
    {
        _conversions = conversions;
        _predicates = predicates;
        _capabilities = capabilities;
        _services = services;
        _policy = policy ?? new ExecutionPolicy();
        _operatorEvaluators = operatorEvaluators ?? new OperatorEvaluatorRegistry();
        _observer = observer ?? NullExecutionObserver.Instance;
    }

    public async ValueTask<RuntimeResult> ExecuteAsync(BoundScript script, RuntimeState? state = null, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        ExecutionRun run = new();
        ExecutionRun? previous = _run.Value;
        _run.Value = run;
        try
        {
            state ??= new RuntimeState();
            var diagnostics = script.Diagnostics.Select(x => new RuntimeDiagnostic(x.Code, x.Message, x.Span)).ToList();
            if (diagnostics.Count > 0)
                return new(state, diagnostics, run.Snapshot());
            foreach (string capability in CollectCapabilities(script).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!_capabilities.IsAllowed(capability))
                    diagnostics.Add(new("FLU-RUN-010", $"Capability '{capability}' is required by the program."));
            if (diagnostics.Count > 0)
                return new(state, diagnostics, run.Snapshot());
            await PublishAsync(new ExecutionEvent(NextSequence(), ExecutionEventKind.RunStarted));
            try
            {
                foreach (BoundStatement statement in script.Statements)
                    await ExecuteStatement(statement, state, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) { diagnostics.Add(new("FLU-RUN-020", "Execution was cancelled or timed out.", FailureSpanOf(ex))); }
            catch (UnauthorizedAccessException ex) { diagnostics.Add(new("FLU-RUN-010", ex.Message, FailureSpanOf(ex))); }
            catch (InvalidCastException ex) { diagnostics.Add(new("FLU-RUN-030", ex.Message, FailureSpanOf(ex))); }
            catch (KeyNotFoundException ex) { diagnostics.Add(new("FLU-RUN-031", ex.Message, FailureSpanOf(ex))); }
            catch (ExecutionFailureException ex) { diagnostics.Add(new(ex.Code, ex.Message, FailureSpanOf(ex))); }
            catch (Exception ex) { diagnostics.Add(new("FLU-RUN-001", ex.Message, FailureSpanOf(ex))); }
            await PublishAsync(new ExecutionEvent(NextSequence(), ExecutionEventKind.RunCompleted, Success: diagnostics.Count == 0, Duration: TimeSpan.Zero, Error: diagnostics.FirstOrDefault()?.Message));
            return new(state, diagnostics, run.Snapshot());
        }
        finally
        {
            _run.Value = previous;
        }
    }
    private async ValueTask ExecuteStatement(BoundStatement statement, RuntimeState state, CancellationToken ct)
    {
        try
        {
            await ExecuteStatementCore(statement, state, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (MarkFailure(exception, statement.Span))
        {
            throw;
        }
    }
    /// <summary>
    /// Records where a failure happened, on the exception itself. Exception filters run innermost first, so the first
    /// span recorded is the stage or statement that actually failed. Keeping it with the exception means a failure
    /// handled by TRY, or one in a cancelled sibling iteration, can never lend its location to another failure.
    /// </summary>
    private static bool MarkFailure(Exception exception, TextSpan span)
    {
        if (exception is not ReturnSignal && !FailureSpans.TryGetValue(exception, out _))
            FailureSpans.AddOrUpdate(exception, new StrongBox<TextSpan>(span));
        return false;
    }
    private static readonly ConditionalWeakTable<Exception, StrongBox<TextSpan>> FailureSpans = new();
    private static TextSpan? FailureSpanOf(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current is AggregateException { InnerExceptions.Count: 1 } aggregate ? aggregate.InnerExceptions[0] : current.InnerException)
            if (FailureSpans.TryGetValue(current, out StrongBox<TextSpan>? span))
                return span.Value;
        return null;
    }
    private async ValueTask ExecuteStage(BoundStage stage, RuntimeState state, CancellationToken ct)
    {
        try
        {
            switch (stage)
            {
                case BoundSentence sentence:
                    await ExecuteSentence(sentence, state, ct).ConfigureAwait(false);
                    break;
                case BoundScriptCall scriptCall:
                    await ExecuteScriptCall(scriptCall, state, ct).ConfigureAwait(false);
                    break;
                case BoundRecordCreate recordCreate:
                    ExecuteRecordCreate(recordCreate, state);
                    break;
                case BoundFilter filter:
                    await ExecuteFilterAsync(filter, state, ct).ConfigureAwait(false);
                    break;
                case BoundCheck check:
                    ExecuteCheck(check, state);
                    break;
                case BoundCollection collection:
                    await ExecuteCollectionAsync(collection, state, ct).ConfigureAwait(false);
                    break;
                case BoundCalculate calculate:
                    Publish(state, calculate.ResultAlias, EvaluateExpression(calculate.Expression, state, null));
                    break;
                case BoundCollect collect:
                    Publish(state, collect.ResultAlias, ExecuteCollect(collect, state));
                    break;
            }
        }
        catch (Exception exception) when (MarkFailure(exception, stage.Span))
        {
            throw;
        }
    }
    private static void Publish(RuntimeState state, string? alias, object? value)
    {
        state.PipelineValue = value;
        if (alias is { Length: > 0 })
            state.SetVariable(alias, value);
    }
    private Array ExecuteCollect(BoundCollect collect, RuntimeState state)
    {
        var values = new List<object?>();
        foreach (BoundCollectItem item in collect.Items)
        {
            object? value = Materialize(item.Value, state);
            if (item.Spread && value is IEnumerable sequence and not string)
                values.AddRange(sequence.Cast<object?>());
            else
                values.Add(value);
        }
        return ToCoercedArray(collect.ElementType, values);
    }
    private async ValueTask ExecuteStatementCore(BoundStatement statement, RuntimeState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (statement)
        {
            case BoundSet set:
                state.AssignVariable(set.Variable, Materialize(set.Value, state));
                break;
            case BoundYield yield:
                (state.YieldSink ?? throw new InvalidOperationException("YIELD has no enclosing FOR EACH ..., COLLECT INTO loop.")).Add(Materialize(yield.Value, state));
                break;
            case BoundPipeline pipeline:
                foreach (BoundStage stage in pipeline.Stages)
                {
                    ct.ThrowIfCancellationRequested();
                    await ExecuteStage(stage, state, ct).ConfigureAwait(false);
                }
                break;
            case BoundIf conditional:
                {
                    var promoted = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    using (state.PushScope())
                    {
                        if (ToBoolean(EvaluateExpression(conditional.Condition, state, null)))
                            await ExecuteBlock(conditional.Then, state, ct).ConfigureAwait(false);
                        else if (conditional.Else is not null)
                            await ExecuteBlock(conditional.Else, state, ct).ConfigureAwait(false);
                        foreach (BoundFlowVariable variable in conditional.PromotedVariables)
                            if (state.TryGetVariable(variable.Name, out object? value))
                                promoted[variable.Name] = value;
                    }
                    foreach ((string name, object? value) in promoted)
                        state.SetVariable(name, value);
                    state.PipelineValue = null;
                    break;
                }
            case BoundForEach loop:
                {
                    object? source = Materialize(loop.Source, state);
                    List<object?>? outerSink = state.YieldSink;
                    List<object?>? collected = loop.CollectInto is null ? null : new List<object?>();
                    if (loop.Parallelism is not null)
                    {
                        List<object?> items = await MaterializeSequenceAsync(source, "FOR EACH", ct).ConfigureAwait(false);
                        await ExecuteParallelLoop(loop, state, items, collected ?? outerSink, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        if (collected is not null)
                            state.YieldSink = collected;
                        try
                        {
                            if (source is IEnumerable enumerable)
                            {
                                foreach (object? item in enumerable)
                                    await ExecuteLoopItem(loop, state, item, ct).ConfigureAwait(false);
                            }
                            else if (source is not null && AsyncSequenceAdapter.CanEnumerate(source))
                            {
                                await AsyncSequenceAdapter.ForEachAsync(source, item => ExecuteLoopItem(loop, state, item, ct), ct).ConfigureAwait(false);
                            }
                            else
                                throw new InvalidOperationException("FOR EACH source is not enumerable.");
                        }
                        finally
                        {
                            state.YieldSink = outerSink;
                        }
                    }
                    if (collected is not null)
                        state.SetVariable(loop.CollectInto!, ToCoercedArray(loop.CollectElementType ?? typeof(object), collected));
                    state.PipelineValue = null;
                    break;
                }
            case BoundTry @try:
                try
                {
                    await ExecuteBlock(@try.Body, state, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (@try.Failure is not null && exception is not OperationCanceledException && exception is not ReturnSignal)
                {
                    await ExecuteBlock(@try.Failure!, state, ct).ConfigureAwait(false);
                }
                finally
                {
                    if (@try.Finally is not null)
                        await ExecuteBlock(@try.Finally, state, ct).ConfigureAwait(false);
                }
                break;
            case BoundReturn @return:
                throw new ReturnSignal(@return.Value is null ? null : Materialize(@return.Value, state));
        }
    }

    private async ValueTask ExecuteScriptCall(BoundScriptCall call, RuntimeState caller, CancellationToken ct)
    {
        var nested = new RuntimeState();
        foreach (BoundScriptArgument argument in call.Arguments)
            nested.SetVariable(argument.Parameter.Name, Materialize(argument.Value, caller));
        object? result = null;
        try
        {
            await ExecuteBlock(call.Callable.Body, nested, ct).ConfigureAwait(false);
            result = nested.PipelineValue;
        }
        catch (ReturnSignal signal)
        {
            result = signal.Value;
        }
        caller.PipelineValue = result;
        if (call.ResultAlias is { Length: > 0 } alias)
            caller.SetVariable(alias, result);
    }

    private void ExecuteRecordCreate(BoundRecordCreate create, RuntimeState state)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (BoundRecordFieldValue field in create.Fields)
            values[field.Field.Name] = Materialize(field.Value, state);
        var record = new FluRecord(create.Schema, values);
        state.PipelineValue = record;
        if (create.ResultAlias is { Length: > 0 } alias)
            state.SetVariable(alias, record);
    }
    private async ValueTask ExecuteLoopItem(BoundForEach loop, RuntimeState state, object? item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        object? previousPipeline = state.PipelineValue;
        using IDisposable scope = state.PushScope();
        state.SetVariable(loop.Variable, item);
        state.SetVariable("it", item);
        try
        {
            await ExecuteBlock(loop.Body, state, ct).ConfigureAwait(false);
        }
        finally
        {
            state.PipelineValue = previousPipeline;
        }
    }
    /// <summary>
    /// Runs a PARALLEL loop. When values are being collected each iteration yields into its own bucket, and the
    /// buckets are appended to <paramref name="sink"/> in source order once every iteration has finished.
    /// </summary>
    private async ValueTask ExecuteParallelLoop(BoundForEach loop, RuntimeState parent, IReadOnlyList<object?> items, List<object?>? sink, CancellationToken ct)
    {
        int workers = Math.Clamp(loop.Parallelism!.Value, 1, Math.Max(1, _policy.MaxParallelism));
        using var gate = new SemaphoreSlim(workers, workers);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken iterationToken = stop.Token;
        Exception? firstFailure = null;
        List<object?>[]? buckets = sink is null ? null : items.Select(_ => new List<object?>()).ToArray();
        Task[] tasks = items.Select(async (item, index) =>
        {
            bool entered = false;
            try
            {
                await gate.WaitAsync(iterationToken).ConfigureAwait(false);
                entered = true;
                var iteration = new RuntimeState();
                foreach ((string name, object? value) in parent.Variables)
                    iteration.SetVariable(name, value);
                iteration.PipelineValue = parent.PipelineValue;
                iteration.SetVariable(loop.Variable, item);
                iteration.SetVariable("it", item);
                iteration.YieldSink = buckets?[index];
                await ExecuteBlock(loop.Body, iteration, iterationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref firstFailure, exception, null);
                stop.Cancel();
                throw;
            }
            finally
            {
                if (entered)
                    gate.Release();
            }
        }).ToArray();
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            stop.Cancel();
            if (firstFailure is not null)
                throw firstFailure;
            throw;
        }
        if (buckets is not null)
            foreach (List<object?> bucket in buckets)
                sink!.AddRange(bucket);
    }
    private async ValueTask ExecuteBlock(BoundBlock block, RuntimeState state, CancellationToken ct)
    {
        foreach (BoundStatement statement in block.Statements)
            await ExecuteStatement(statement, state, ct).ConfigureAwait(false);
    }
    private async ValueTask ExecuteSentence(BoundSentence sentence, RuntimeState state, CancellationToken ct)
    {
        foreach (string capability in sentence.Implementation.Capabilities)
            if (!_capabilities.IsAllowed(capability))
                throw new UnauthorizedAccessException($"Capability '{capability}' is required by {sentence.Verb.Name}.");
        object?[] args = new object?[sentence.Pattern.Constructor.Parameters.Count];
        foreach (ParameterDescriptor parameter in sentence.Pattern.Constructor.Parameters)
        {
            if (parameter.IsService)
            {
                args[parameter.Position] = _services?.GetService(parameter.ParameterType) ?? throw new InvalidOperationException($"Service '{parameter.ParameterType.Name}' is not registered.");
                continue;
            }
            BoundRole? role = sentence.Roles.FirstOrDefault(x => x.Slot.Position == parameter.Position);
            args[parameter.Position] = role is null ? parameter.IsOptional ? parameter.DefaultValue : Default(parameter.ParameterType) : MaterializeRole(role, parameter, state);
        }
        ValidateScopedCapabilities(sentence, args);
        int attempts = _policy.AttemptsFor(sentence.Implementation.Traits);
        int used = 0;
        Exception? last = null;
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await PublishAsync(new ExecutionEvent(NextSequence(), ExecutionEventKind.StageStarted, Verb: sentence.Verb.Name, Implementation: sentence.Implementation.ImplementationType.FullName));
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            used = attempt;
            CancellationTokenSource? timeout = CreateTimeout(ct, _policy.TimeoutFor(sentence.Implementation.Traits));
            try
            {
                CancellationToken token = timeout?.Token ?? ct;
                object? result = await InvokeSentenceAttempt(sentence, args, state, token).ConfigureAwait(false);
                state.PipelineValue = result;
                StoreOutputs(sentence, result, state);
                if (sentence.ResultAlias is { Length: > 0 } alias)
                    state.SetVariable(alias, result);
                timer.Stop();
                AddTrace(new(NextSequence(), "sentence", sentence.Verb.Name, sentence.Implementation.ImplementationType.FullName, started, timer.Elapsed, true, used, sentence.ResultType.FullName, sentence.Implementation.Capabilities, sentence.Implementation.Traits));
                await PublishAsync(new ExecutionEvent(NextSequence(), ExecutionEventKind.StageCompleted, Verb: sentence.Verb.Name, Implementation: sentence.Implementation.ImplementationType.FullName, Success: true, Attempts: used, Duration: timer.Elapsed, Detail: sentence.Verb.Name));
                return;
            }
            catch (OperationCanceledException) when (timeout is not null && timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                last = new ExecutionFailureException("FLU-RUN-021", $"Stage '{sentence.Verb.Name}' exceeded its execution timeout.");
                break;
            }
            catch (Exception ex) when (attempt < attempts && ex is not OperationCanceledException && ex is not UnauthorizedAccessException) { last = ex; if (_policy.RetryDelay > TimeSpan.Zero) await Task.Delay(_policy.RetryDelay, ct).ConfigureAwait(false); }
            catch (Exception ex) { last = ex; break; }
            finally { timeout?.Dispose(); }
        }
        timer.Stop();
        AddTrace(new(NextSequence(), "sentence", sentence.Verb.Name, sentence.Implementation.ImplementationType.FullName, started, timer.Elapsed, false, used, sentence.ResultType.FullName, sentence.Implementation.Capabilities, sentence.Implementation.Traits, last?.Message));
        await PublishAsync(new ExecutionEvent(NextSequence(), ExecutionEventKind.StageCompleted, Verb: sentence.Verb.Name, Implementation: sentence.Implementation.ImplementationType.FullName, Success: false, Attempts: used, Duration: timer.Elapsed, Detail: sentence.Verb.Name, Error: last?.Message));
        throw last ?? new InvalidOperationException("Execution failed.");
    }
    private async ValueTask PublishAsync(ExecutionEvent item)
    {
        _ = CurrentRun();
        await _observerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _observer.OnEventAsync(item).ConfigureAwait(false);
        }
        catch { }
        finally { _observerGate.Release(); }
    }
    private int NextSequence() => Interlocked.Increment(ref CurrentRun().Sequence);
    private void AddTrace(ExecutionTraceEntry entry)
    {
        ExecutionRun run = CurrentRun();
        lock (run.TraceGate)
            run.Trace.Add(entry);
    }
    private ExecutionRun CurrentRun() => _run.Value ?? throw new InvalidOperationException("No execution run is active.");

    private sealed class ExecutionRun
    {
        public List<ExecutionTraceEntry> Trace { get; } = [];
        public object TraceGate { get; } = new();
        public int Sequence;

        public ExecutionTraceEntry[] Snapshot()
        {
            lock (TraceGate)
                return Trace.OrderBy(x => x.Sequence).ToArray();
        }

    }
    private async ValueTask<object?> InvokeSentenceAttempt(BoundSentence sentence, object?[] args, RuntimeState state, CancellationToken token)
    {
        IExecutionTransaction? transaction = null;
        if (sentence.Implementation.Traits.Contains(ExecutionTrait.Transactional))
        {
            ITransactionCoordinator? coordinator = _services?.GetService(typeof(ITransactionCoordinator)) as ITransactionCoordinator;
            if (coordinator is null && _policy.RequireTransactionCoordinatorForTransactional)
                throw new InvalidOperationException($"Transactional implementation '{sentence.Implementation.ImplementationType.FullName}' requires ITransactionCoordinator.");
            if (coordinator is not null)
                transaction = await coordinator.BeginAsync(sentence.Implementation.StableId, token).ConfigureAwait(false);
        }
        try
        {
            object verb = sentence.Pattern.Constructor.Activator(args);
            var context = new VerbExecutionContext(_services, state.Variables, state.PipelineValue, transaction);
            object? result = await sentence.Implementation.Invoker(verb, context, token).ConfigureAwait(false);
            if (transaction is not null)
                await transaction.CommitAsync(token).ConfigureAwait(false);
            return result;
        }
        catch { if (transaction is not null) { try { await transaction.RollbackAsync(token).ConfigureAwait(false); } catch { } } throw; }
        finally { if (transaction is not null) await transaction.DisposeAsync().ConfigureAwait(false); }
    }
    private void ValidateScopedCapabilities(BoundSentence sentence, object?[] args)
    {
        if (_capabilities is not IScopedCapabilityPolicy scoped)
            return;
        foreach (string capability in sentence.Implementation.Capabilities)
        {
            if (scoped.IsAllowed(capability, null))
                continue;
            bool allowed = sentence.Pattern.Constructor.Parameters.Where(parameter => !parameter.IsService).Select(parameter => args[parameter.Position]).Any(resource => ResourceAllowed(scoped, capability, resource));
            if (!allowed)
                throw new UnauthorizedAccessException($"Capability '{capability}' is not allowed for resources used by {sentence.Verb.Name}.");
        }
    }
    private static bool ResourceAllowed(IScopedCapabilityPolicy scoped, string capability, object? resource)
    {
        if (resource is null)
            return false;
        if (scoped.IsAllowed(capability, resource))
            return true;
        if (resource is string or byte[] or ReadOnlyMemory<byte>)
            return false;
        if (resource is IEnumerable enumerable)
            foreach (object? item in enumerable)
                if (ResourceAllowed(scoped, capability, item))
                    return true;
        return false;
    }
    private static CancellationTokenSource? CreateTimeout(CancellationToken parent, TimeSpan? duration)
    {
        if (duration is null || duration <= TimeSpan.Zero)
            return null;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
        cts.CancelAfter(duration.Value);
        return cts;
    }
    private object? MaterializeRole(BoundRole role, ParameterDescriptor parameter, RuntimeState state)
    {
        if (role.Slot.Direction == RoleDirection.Output)
            return Default(parameter.ParameterType);
        object?[] values = role.Values.Select(x => Materialize(x, state)).ToArray();
        if (parameter.IsParamArray || role.Slot.Cardinality is RoleCardinality.ZeroOrMore or RoleCardinality.OneOrMore)
        {
            Type elementType = parameter.TypeShape.ElementType ?? throw new InvalidOperationException($"Variadic parameter '{parameter.Name}' has no element type.");
            Array array = Array.CreateInstance(elementType, values.Length);
            for (int i = 0; i < values.Length; i++)
                array.SetValue(values[i], i);
            return array;
        }
        return values.FirstOrDefault();
    }
    private object? Materialize(BoundValue value, RuntimeState state) => value switch { BoundConstantValue constant => constant.Value, BoundVariableValue variable when !variable.IsOutput => state.TryGetVariable(variable.Name, out object? resolved) ? resolved : throw new KeyNotFoundException($"Variable '{variable.Name}' is not defined."), BoundPipelineValue => state.PipelineValue, BoundPropertyValue property => property.Accessor(Materialize(property.Target, state) ?? throw new NullReferenceException($"Cannot access '{property.Property}' on null.")), BoundInterpolatedValue interpolated => string.Concat(interpolated.Parts.Select(x => SensitiveValueFormatter.Format(Materialize(x, state)))), BoundExpressionValue expression => EvaluateExpression(expression.Expression, state, null), BoundConversionValue conversion => ConvertValue(Materialize(conversion.Source, state), conversion), BoundTextResolutionValue resolution => ResolveRuntimeText(resolution, state), _ => null };
    private object? ResolveRuntimeText(BoundTextResolutionValue resolution, RuntimeState state)
    {
        object? raw = Materialize(resolution.Source, state);
        if (raw is null)
            return null;
        string text = raw as string ?? Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
        ResolutionResult result = resolution.Resolve(text);
        if (result.Success)
            return result.Value;
        string shown = resolution.Source.IsSensitive ? "***" : text;
        throw new ExecutionFailureException("FLU-RUN-032", $"Value '{shown}' cannot be resolved to {resolution.TargetType.Name}.");
    }
    private object? ConvertValue(object? value, BoundConversionValue conversion)
    {
        bool converted = conversion.Plan is not null
            ? _conversions.TryConvert(value, conversion.Plan, out ConversionResult? result)
            : _conversions.TryConvert(value, conversion.TargetType, out result);
        if (converted)
            return result!.Value;
        throw new InvalidCastException($"Cannot convert {value?.GetType().Name ?? "null"} to {conversion.TargetType.Name} using the bound conversion plan.");
    }
    private async ValueTask ExecuteFilterAsync(BoundFilter filter, RuntimeState state, CancellationToken ct)
    {
        object? source = Materialize(filter.Source, state);
        if (source is not null && AsyncSequenceAdapter.CanEnumerate(source))
        {
            RuntimeState captured = SnapshotState(state);
            object result = AsyncSequenceAdapter.Where(source, item => ToBoolean(EvaluateExpression(filter.Predicate, captured, item)));
            state.PipelineValue = result;
            if (filter.ResultAlias is { Length: > 0 } alias)
                state.SetVariable(alias, result);
            return;
        }

        List<object?> items = await MaterializeSequenceAsync(source, "FILTER", ct).ConfigureAwait(false);
        var matches = new List<object?>();
        foreach (object? item in items)
            if (ToBoolean(EvaluateExpression(filter.Predicate, state, item)))
                matches.Add(item);
        Array array = ToTypedArray(filter.ElementType, matches);
        state.PipelineValue = array;
        if (filter.ResultAlias is { Length: > 0 } syncAlias)
            state.SetVariable(syncAlias, array);
    }
    private void ExecuteCheck(BoundCheck check, RuntimeState state)
    {
        bool result = ToBoolean(EvaluateExpression(check.Condition, state, null));
        if (check.IsRequirement && !result)
            throw new ExecutionFailureException("FLU-RUN-040", "Requirement was not satisfied.");
        state.PipelineValue = result;
        if (check.ResultAlias is { Length: > 0 } alias)
            state.SetVariable(alias, result);
    }
    private async ValueTask ExecuteCollectionAsync(BoundCollection operation, RuntimeState state, CancellationToken ct)
    {
        object? source = Materialize(operation.Source, state);
        if (source is not null && AsyncSequenceAdapter.CanEnumerate(source))
        {
            RuntimeState captured = SnapshotState(state);
            object? asyncResult = operation.Semantic switch
            {
                IntrinsicSemanticKind.Count => await AsyncSequenceAdapter.CountAsync(source, ct).ConfigureAwait(false),
                IntrinsicSemanticKind.Take => AsyncSequenceAdapter.Take(source, CollectionAmount(operation, captured)),
                IntrinsicSemanticKind.Skip => AsyncSequenceAdapter.Skip(source, CollectionAmount(operation, captured)),
                IntrinsicSemanticKind.Distinct => AsyncSequenceAdapter.Distinct(
                    source,
                    item => operation.Argument is null ? item : EvaluateExpression(operation.Argument, captured, item),
                    EqualsNormalized),
                IntrinsicSemanticKind.Sort or IntrinsicSemanticKind.Group or IntrinsicSemanticKind.Sum or IntrinsicSemanticKind.Min or IntrinsicSemanticKind.Max or IntrinsicSemanticKind.Average => await ExecuteMaterializingCollectionAsync(operation, source, captured, ct).ConfigureAwait(false),
                IntrinsicSemanticKind.Custom => throw MissingIntrinsicEvaluator(operation),
                _ => throw new InvalidOperationException($"Unsupported intrinsic semantic '{operation.Semantic}' for '{operation.Operation}'.")
            };
            state.PipelineValue = asyncResult;
            if (operation.ResultAlias is { Length: > 0 } asyncAlias)
                state.SetVariable(asyncAlias, asyncResult);
            return;
        }

        object? result = await ExecuteMaterializingCollectionAsync(operation, source, state, ct).ConfigureAwait(false);
        state.PipelineValue = result;
        if (operation.ResultAlias is { Length: > 0 } alias)
            state.SetVariable(alias, result);
    }
    private async ValueTask<object?> ExecuteMaterializingCollectionAsync(BoundCollection operation, object? source, RuntimeState state, CancellationToken ct)
    {
        if (operation.Semantic == IntrinsicSemanticKind.Custom)
            throw MissingIntrinsicEvaluator(operation);
        List<object?> items = await MaterializeSequenceAsync(source, operation.Operation, ct).ConfigureAwait(false);
        return operation.Semantic switch
        {
            IntrinsicSemanticKind.Count => items.Count,
            IntrinsicSemanticKind.Take => ToTypedArray(operation.ElementType, items.Take(CollectionAmount(operation, state)).ToList()),
            IntrinsicSemanticKind.Skip => ToTypedArray(operation.ElementType, items.Skip(CollectionAmount(operation, state)).ToList()),
            IntrinsicSemanticKind.Sort => Sort(items, operation, state),
            IntrinsicSemanticKind.Distinct => Distinct(items, operation, state),
            IntrinsicSemanticKind.Group => Group(items, operation, state),
            IntrinsicSemanticKind.Sum or IntrinsicSemanticKind.Min or IntrinsicSemanticKind.Max or IntrinsicSemanticKind.Average => Aggregate(items, operation, state),
            _ => throw new InvalidOperationException($"Unsupported intrinsic semantic '{operation.Semantic}' for '{operation.Operation}'.")
        };
    }
    /// <summary>SUM, MIN, MAX and AVERAGE. Null values are skipped; an empty collection gives 0 (or the type's default for MIN/MAX).</summary>
    private object? Aggregate(List<object?> items, BoundCollection operation, RuntimeState state)
    {
        List<object> values = items.Select(item => operation.Argument is null ? item : EvaluateExpression(operation.Argument, state, item)).Where(x => x is not null).Cast<object>().ToList();
        Type result = Nullable.GetUnderlyingType(operation.ResultType) ?? operation.ResultType;
        switch (operation.Semantic)
        {
            case IntrinsicSemanticKind.Sum when result == typeof(long):
                return values.Aggregate(0L, (total, value) => checked(total + Convert.ToInt64(value, CultureInfo.InvariantCulture)));
            case IntrinsicSemanticKind.Sum:
                return values.Aggregate(0m, (total, value) => total + Convert.ToDecimal(value, CultureInfo.InvariantCulture));
            case IntrinsicSemanticKind.Average:
                return values.Count == 0 ? 0m : values.Aggregate(0m, (total, value) => total + Convert.ToDecimal(value, CultureInfo.InvariantCulture)) / values.Count;
            default:
                if (values.Count == 0)
                    return Default(operation.ResultType);
                int direction = operation.Semantic == IntrinsicSemanticKind.Max ? 1 : -1;
                object best = values[0];
                foreach (object value in values.Skip(1))
                    if (direction * Compare(value, best) > 0)
                        best = value;
                return best;
        }
    }
    private static InvalidOperationException MissingIntrinsicEvaluator(BoundCollection operation) =>
        new($"Custom intrinsic '{operation.Operation}' ({operation.Descriptor?.StableId ?? "unknown"}) has no registered evaluator.");
    private int CollectionAmount(BoundCollection operation, RuntimeState state)
    {
        if (operation.Argument is null)
            throw new InvalidOperationException($"{operation.Operation} requires an amount.");
        int amount = Convert.ToInt32(EvaluateExpression(operation.Argument, state, null), CultureInfo.InvariantCulture);
        if (amount < 0)
            throw new InvalidOperationException($"{operation.Operation} requires a non-negative amount, got {amount}.");
        return amount;
    }
    private object Sort(List<object?> items, BoundCollection operation, RuntimeState state)
    {
        CollectionSortDirection direction = operation.Strategy is null
            ? CollectionSortDirection.ASCENDING
            : (CollectionSortDirection)(Materialize(operation.Strategy, state) ?? CollectionSortDirection.ASCENDING);
        int multiplier = direction == CollectionSortDirection.DESCENDING ? -1 : 1;
        items.Sort((a, b) => multiplier * Compare(EvaluateExpression(operation.Argument!, state, a), EvaluateExpression(operation.Argument!, state, b)));
        return ToTypedArray(operation.ElementType, items);
    }
    private object Distinct(List<object?> items, BoundCollection operation, RuntimeState state)
    {
        var distinct = new List<object?>();
        var keys = new List<object?>();
        foreach (object? item in items)
        {
            object? key = operation.Argument is null ? item : EvaluateExpression(operation.Argument, state, item);
            if (keys.Any(existing => EqualsNormalized(existing, key)))
                continue;
            keys.Add(key);
            distinct.Add(item);
        }
        return ToTypedArray(operation.ElementType, distinct);
    }
    private object Group(List<object?> items, BoundCollection operation, RuntimeState state)
    {
        if (operation.Argument is null)
            throw new InvalidOperationException($"{operation.Operation} requires a typed BY selector.");
        var groups = new List<(object? Key, List<object?> Items)>();
        foreach (object? item in items)
        {
            object? key = EvaluateExpression(operation.Argument, state, item);
            int index = groups.FindIndex(group => EqualsNormalized(group.Key, key));
            if (index < 0)
                groups.Add((key, new List<object?> { item }));
            else
                groups[index].Items.Add(item);
        }

        Type groupType = typeof(CollectionGroup<,>).MakeGenericType(operation.Argument.Type, operation.ElementType);
        Array result = Array.CreateInstance(groupType, groups.Count);
        for (int index = 0; index < groups.Count; index++)
        {
            Array typedItems = ToTypedArray(operation.ElementType, groups[index].Items);
            object group = Activator.CreateInstance(groupType, groups[index].Key, typedItems)
                ?? throw new InvalidOperationException($"Could not construct typed group '{groupType.Name}'.");
            result.SetValue(group, index);
        }
        return result;
    }
    private static RuntimeState SnapshotState(RuntimeState state)
    {
        var snapshot = new RuntimeState { PipelineValue = state.PipelineValue };
        foreach ((string name, object? value) in state.Variables)
            snapshot.SetVariable(name, value);
        return snapshot;
    }
    private static async ValueTask<List<object?>> MaterializeSequenceAsync(object? source, string operation, CancellationToken ct)
    {
        if (source is IEnumerable enumerable)
            return enumerable.Cast<object?>().ToList();
        if (source is not null && AsyncSequenceAdapter.CanEnumerate(source))
            return await AsyncSequenceAdapter.ToListAsync(source, ct).ConfigureAwait(false);
        throw new InvalidOperationException($"{operation} source is not enumerable.");
    }
    private object? EvaluateExpression(BoundExpression expression, RuntimeState state, object? item) => expression switch
    {
        BoundValueExpression value => Materialize(value.Value, state),
        BoundItemPropertyExpression property => item is null ? null : property.Accessor(item),
        BoundUnaryExpression unary => EvaluateUnaryExpression(unary, state, item),
        BoundPredicateExpression predicate => EvaluatePredicate(predicate, state, item),
        BoundBinaryExpression binary => EvaluateBinaryExpression(binary, state, item),
        BoundBetweenExpression between => EvaluateBetweenExpression(between, state, item),
        _ => null
    };
    private object? EvaluateUnaryExpression(BoundUnaryExpression unary, RuntimeState state, object? item)
    {
        object? operand = EvaluateExpression(unary.Operand, state, item);
        if (unary.Descriptor.Evaluation == OperatorEvaluationKind.Custom)
            return EvaluateCustom(unary.Descriptor, operand);
        return unary.Descriptor.Evaluation switch
        {
            OperatorEvaluationKind.LogicalNot => !ToBoolean(operand),
            _ => throw new InvalidOperationException($"Operator '{unary.Operator}' has no runtime evaluator for '{unary.Descriptor.Evaluation}'.")
        };
    }
    private object EvaluateBinaryExpression(BoundBinaryExpression binary, RuntimeState state, object? item)
    {
        if (binary.Descriptor.Evaluation == OperatorEvaluationKind.LogicalAnd)
        {
            object? left = EvaluateExpression(binary.Left, state, item);
            return ToBoolean(left) && ToBoolean(EvaluateExpression(binary.Right, state, item));
        }
        if (binary.Descriptor.Evaluation == OperatorEvaluationKind.LogicalOr)
        {
            object? left = EvaluateExpression(binary.Left, state, item);
            return ToBoolean(left) || ToBoolean(EvaluateExpression(binary.Right, state, item));
        }
        object? leftValue = EvaluateExpression(binary.Left, state, item);
        object? rightValue = EvaluateExpression(binary.Right, state, item);
        if (binary.Descriptor.Evaluation == OperatorEvaluationKind.Custom)
            return EvaluateCustom(binary.Descriptor, leftValue, rightValue)!;
        if (binary.Descriptor.Compatibility == OperatorCompatibilityRule.Arithmetic)
            return EvaluateArithmetic(binary, leftValue, rightValue);
        return EvaluateBinary(binary.Descriptor.Evaluation, leftValue, rightValue);
    }
    private object EvaluateBetweenExpression(BoundBetweenExpression between, RuntimeState state, object? item)
    {
        object? value = EvaluateExpression(between.Operand, state, item);
        object? lower = EvaluateExpression(between.Lower, state, item);
        object? upper = EvaluateExpression(between.Upper, state, item);
        if (between.Descriptor.Evaluation == OperatorEvaluationKind.Custom)
            return EvaluateCustom(between.Descriptor, value, lower, upper)!;
        if (between.Descriptor.Evaluation != OperatorEvaluationKind.Between)
            throw new InvalidOperationException($"Operator '{between.Operator}' is not a BETWEEN evaluator.");
        return Compare(value, lower) >= 0 && Compare(value, upper) <= 0;
    }
    private object? EvaluateCustom(OperatorDescriptor descriptor, params object?[] operands)
    {
        if (_operatorEvaluators.TryEvaluate(descriptor, operands, _services, out object? result))
            return result;
        throw new InvalidOperationException($"Custom operator '{descriptor.Name}' ({descriptor.StableId}) has no registered evaluator.");
    }
    private bool EvaluatePredicate(BoundPredicateExpression predicate, RuntimeState state, object? item)
    {
        object? value = EvaluateExpression(predicate.Operand, state, item);
        foreach (string capability in predicate.Descriptor.CapabilitiesFor(predicate.Operand.Type))
            if (!IsCapabilityAllowed(capability, value))
                throw new UnauthorizedAccessException($"Capability '{capability}' is required by predicate '{predicate.Predicate}'.");
        return _predicates.Evaluate(predicate.Predicate, value, new PredicateContext(_services));
    }
    private bool IsCapabilityAllowed(string capability, object? resource)
    {
        if (_capabilities is IScopedCapabilityPolicy scoped)
            return scoped.IsAllowed(capability, null) || scoped.IsAllowed(capability, resource);
        return _capabilities.IsAllowed(capability);
    }
    private static object EvaluateBinary(OperatorEvaluationKind operation, object? left, object? right)
    {
        return operation switch
        {
            OperatorEvaluationKind.Equal => EqualsNormalized(left, right),
            OperatorEvaluationKind.NotEqual => !EqualsNormalized(left, right),
            OperatorEvaluationKind.Contains => Contains(left, right),
            OperatorEvaluationKind.StartsWith => (left?.ToString() ?? string.Empty).StartsWith(right?.ToString() ?? string.Empty, StringComparison.Ordinal),
            OperatorEvaluationKind.EndsWith => (left?.ToString() ?? string.Empty).EndsWith(right?.ToString() ?? string.Empty, StringComparison.Ordinal),
            OperatorEvaluationKind.RegexMatch => Regex.IsMatch(left?.ToString() ?? string.Empty, right?.ToString() ?? string.Empty, RegexOptions.CultureInvariant),
            OperatorEvaluationKind.Membership => Contains(right, left),
            OperatorEvaluationKind.GreaterThan => Compare(left, right) > 0,
            OperatorEvaluationKind.LessThan => Compare(left, right) < 0,
            OperatorEvaluationKind.GreaterThanOrEqual => Compare(left, right) >= 0,
            OperatorEvaluationKind.LessThanOrEqual => Compare(left, right) <= 0,
            OperatorEvaluationKind.Before => Compare(left, right) < 0,
            OperatorEvaluationKind.After => Compare(left, right) > 0,
            _ => throw new InvalidOperationException($"No runtime evaluator is defined for '{operation}'.")
        };
    }
    /// <summary>Evaluates + - * / % using the result type chosen by the binder.</summary>
    private object EvaluateArithmetic(BoundBinaryExpression binary, object? left, object? right)
    {
        OperatorEvaluationKind operation = binary.Descriptor.Evaluation;
        Type result = Nullable.GetUnderlyingType(binary.Type) ?? binary.Type;
        if (result.IsArray)
        {
            var values = new List<object?>();
            if (left is IEnumerable leftItems)
                values.AddRange(leftItems.Cast<object?>());
            bool spreadRight = binary.Right.Type != typeof(string) && ClrTypeShape.GetElementType(binary.Right.Type) is not null;
            if (spreadRight && right is IEnumerable rightItems)
                values.AddRange(rightItems.Cast<object?>());
            else if (!spreadRight)
                values.Add(right);
            return ToCoercedArray(result.GetElementType()!, values);
        }
        if (result == typeof(string))
            return string.Concat(SensitiveValueFormatter.Format(left), SensitiveValueFormatter.Format(right));
        if (left is null || right is null)
            throw new ExecutionFailureException("FLU-RUN-050", $"Operator '{binary.Operator}' cannot be applied to an empty (null) value.");
        if (result == typeof(object))
        {
            if (left is string || right is string)
            {
                if (operation == OperatorEvaluationKind.Add)
                    return string.Concat(SensitiveValueFormatter.Format(left), SensitiveValueFormatter.Format(right));
                throw new ExecutionFailureException("FLU-RUN-050", $"Operator '{binary.Operator}' cannot be applied to text.");
            }
            if (!IsNumber(left) || !IsNumber(right))
                throw new ExecutionFailureException("FLU-RUN-050", $"Operator '{binary.Operator}' cannot be applied to {left.GetType().Name} and {right.GetType().Name}.");
            result = typeof(decimal);
        }
        try
        {
            if (result == typeof(int))
                return checked(Arithmetic(operation, Convert.ToInt32(left, CultureInfo.InvariantCulture), Convert.ToInt32(right, CultureInfo.InvariantCulture)));
            if (result == typeof(long))
                return checked(Arithmetic(operation, Convert.ToInt64(left, CultureInfo.InvariantCulture), Convert.ToInt64(right, CultureInfo.InvariantCulture)));
            if (result == typeof(decimal))
                return Arithmetic(operation, Convert.ToDecimal(left, CultureInfo.InvariantCulture), Convert.ToDecimal(right, CultureInfo.InvariantCulture));
            return (left, right, operation) switch
            {
                (DateTime date, TimeSpan duration, OperatorEvaluationKind.Add) => date + duration,
                (DateTime date, TimeSpan duration, OperatorEvaluationKind.Subtract) => date - duration,
                (DateTime date, DateTime other, OperatorEvaluationKind.Subtract) => date - other,
                (DateTimeOffset date, TimeSpan duration, OperatorEvaluationKind.Add) => date + duration,
                (DateTimeOffset date, TimeSpan duration, OperatorEvaluationKind.Subtract) => date - duration,
                (DateTimeOffset date, DateTimeOffset other, OperatorEvaluationKind.Subtract) => date - other,
                (DateOnly date, TimeSpan duration, OperatorEvaluationKind.Add) => AddWholeDays(date, duration, binary.Operator),
                (DateOnly date, TimeSpan duration, OperatorEvaluationKind.Subtract) => AddWholeDays(date, duration.Negate(), binary.Operator),
                (DateOnly date, DateOnly other, OperatorEvaluationKind.Subtract) => TimeSpan.FromDays(date.DayNumber - other.DayNumber),
                (TimeSpan duration, TimeSpan other, OperatorEvaluationKind.Add) => duration + other,
                (TimeSpan duration, TimeSpan other, OperatorEvaluationKind.Subtract) => duration - other,
                _ => throw new ExecutionFailureException("FLU-RUN-050", $"Operator '{binary.Operator}' cannot be applied to {left.GetType().Name} and {right.GetType().Name}.")
            };
        }
        catch (DivideByZeroException)
        {
            throw new ExecutionFailureException("FLU-RUN-051", $"Division by zero in '{binary.Operator}'.");
        }
        catch (OverflowException)
        {
            throw new ExecutionFailureException("FLU-RUN-052", $"Arithmetic overflow in '{binary.Operator}'.");
        }
    }
    /// <summary>A DATE has no time of day, so it moves only by whole days.</summary>
    private static DateOnly AddWholeDays(DateOnly date, TimeSpan duration, string surface)
    {
        if (duration.Ticks % TimeSpan.TicksPerDay != 0)
            throw new ExecutionFailureException("FLU-RUN-050", $"Operator '{surface}' can move a DATE only by whole days, got {duration}; use a DATETIME for times of day.");
        return date.AddDays(checked((int)(duration.Ticks / TimeSpan.TicksPerDay)));
    }
    private static T Arithmetic<T>(OperatorEvaluationKind operation, T left, T right) where T : System.Numerics.INumber<T> => operation switch
    {
        OperatorEvaluationKind.Add => checked(left + right),
        OperatorEvaluationKind.Subtract => checked(left - right),
        OperatorEvaluationKind.Multiply => checked(left * right),
        OperatorEvaluationKind.Divide => left / right,
        OperatorEvaluationKind.Modulo => left % right,
        _ => throw new InvalidOperationException($"No arithmetic evaluator is defined for '{operation}'.")
    };
    /// <summary>Builds a typed array, converting numbers, text and registered conversions to the element type.</summary>
    private Array ToCoercedArray(Type elementType, IReadOnlyList<object?> values)
    {
        Array array = Array.CreateInstance(elementType, values.Count);
        Type target = Nullable.GetUnderlyingType(elementType) ?? elementType;
        for (int i = 0; i < values.Count; i++)
        {
            object? value = values[i];
            if (value is not null && !elementType.IsInstanceOfType(value))
            {
                if (target == typeof(string))
                    value = SensitiveValueFormatter.Format(value);
                else if (IsNumber(value) && Type.GetTypeCode(target) is not TypeCode.Object)
                    value = Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
                else if (_conversions.TryConvert(value, elementType, out ConversionResult? converted))
                    value = converted!.Value;
            }
            array.SetValue(value, i);
        }
        return array;
    }
    private static bool Contains(object? container, object? value)
    {
        if (container is string text)
            return text.Contains(value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        if (container is IDictionary dictionary)
            return value is not null && dictionary.Contains(value);
        if (container is IEnumerable enumerable)
            return enumerable.Cast<object?>().Any(item => EqualsNormalized(item, value));
        return false;
    }
    private static bool EqualsNormalized(object? left, object? right)
    {
        if (left is null || right is null)
            return left is null && right is null;
        if (IsNumber(left) && IsNumber(right))
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture) == Convert.ToDecimal(right, CultureInfo.InvariantCulture);
        return Equals(left, right) || string.Equals(left.ToString(), right.ToString(), StringComparison.OrdinalIgnoreCase);
    }
    private static int Compare(object? left, object? right)
    {
        if (left is null && right is null)
            return 0;
        if (left is null)
            return -1;
        if (right is null)
            return 1;
        if (IsNumber(left) && IsNumber(right))
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
        if (left is IComparable comparable && left.GetType().IsInstanceOfType(right))
            return comparable.CompareTo(right);
        return string.Compare(left.ToString(), right.ToString(), StringComparison.OrdinalIgnoreCase);
    }
    private static bool ToBoolean(object? value) => Convert.ToBoolean(value, CultureInfo.InvariantCulture);
    private static bool IsNumber(object value) => Type.GetTypeCode(value.GetType()) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or TypeCode.Decimal;
    private static Array ToTypedArray(Type elementType, IReadOnlyList<object?> values)
    {
        Array array = Array.CreateInstance(elementType, values.Count);
        for (int i = 0; i < values.Count; i++)
            array.SetValue(values[i], i);
        return array;
    }

    private static void StoreOutputs(BoundSentence sentence, object? result, RuntimeState state)
    {
        var outputs = sentence.Roles
            .Where(role => role.Slot.Direction is RoleDirection.Output or RoleDirection.InputOutput)
            .SelectMany(role => role.Values.OfType<BoundVariableValue>()
                .Where(variable => variable.IsOutput)
                .Select(variable => (Slot: role.Slot, Variable: variable)))
            .ToArray();
        foreach ((RoleSlotDescriptor slot, BoundVariableValue variable) in outputs)
        {
            OutputProjectionDescriptor projection = slot.OutputProjection ?? OutputProjectionDescriptor.WholeResult;
            state.SetVariable(variable.Name, ProjectOutput(result, projection, variable.Name));
        }
    }

    private static object? ProjectOutput(object? result, OutputProjectionDescriptor projection, string outputName)
    {
        if (projection.Kind == OutputProjectionKind.WholeResult)
            return result;
        if (result is null)
            return null;

        if (projection.Kind == OutputProjectionKind.Member)
        {
            string memberName = projection.Member ?? throw new InvalidOperationException($"Output '{outputName}' has an empty member projection.");
            Type type = result.GetType();
            var property = type.GetProperty(memberName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (property is not null)
                return property.GetValue(result);
            var field = type.GetField(memberName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (field is not null)
                return field.GetValue(result);
            throw new InvalidOperationException($"Output '{outputName}' projects member '{memberName}', which does not exist on {type.Name}.");
        }

        int index = projection.Index ?? throw new InvalidOperationException($"Output '{outputName}' has no projection index.");
        if (result is System.Runtime.CompilerServices.ITuple tuple && index >= 0 && index < tuple.Length)
            return tuple[index];
        if (result is IList list && index >= 0 && index < list.Count)
            return list[index];
        throw new InvalidOperationException($"Output '{outputName}' projects index {index}, which is not available on {result.GetType().Name}.");
    }

    private static object? Default(Type type) => type.IsArray
        ? Array.CreateInstance(type.GetElementType()!, 0)
        : type.IsValueType ? Activator.CreateInstance(type) : null;
    private static IEnumerable<string> CollectCapabilities(BoundScript script)
    {
        foreach (BoundStatement statement in script.Statements)
            foreach (string capability in CollectCapabilities(statement))
                yield return capability;
    }
    private static IEnumerable<string> CollectCapabilities(BoundStatement statement)
    {
        switch (statement)
        {
            case BoundPipeline pipeline:
                foreach (BoundStage stage in pipeline.Stages)
                {
                    if (stage is BoundSentence sentence)
                        foreach (string capability in sentence.Implementation.Capabilities)
                            yield return capability;
                    if (stage is BoundScriptCall scriptCall)
                        foreach (BoundStatement child in scriptCall.Callable.Body.Statements)
                            foreach (string capability in CollectCapabilities(child))
                                yield return capability;
                    foreach (string capability in CollectExpressionCapabilities(stage))
                        yield return capability;
                }
                break;
            case BoundIf conditional:
                foreach (string capability in CollectExpressionCapabilities(conditional.Condition))
                    yield return capability;
                foreach (BoundStatement child in conditional.Then.Statements)
                    foreach (string capability in CollectCapabilities(child))
                        yield return capability;
                if (conditional.Else is not null)
                    foreach (BoundStatement child in conditional.Else.Statements)
                        foreach (string capability in CollectCapabilities(child))
                            yield return capability;
                break;
            case BoundForEach loop:
                foreach (BoundStatement child in loop.Body.Statements)
                    foreach (string capability in CollectCapabilities(child))
                        yield return capability;
                break;
            case BoundSet set:
                foreach (string capability in CollectValueCapabilities(set.Value))
                    yield return capability;
                break;
            case BoundYield yield:
                foreach (string capability in CollectValueCapabilities(yield.Value))
                    yield return capability;
                break;
            case BoundTry @try:
                foreach (BoundStatement child in @try.Body.Statements)
                    foreach (string capability in CollectCapabilities(child))
                        yield return capability;
                if (@try.Failure is not null)
                    foreach (BoundStatement child in @try.Failure.Statements)
                        foreach (string capability in CollectCapabilities(child))
                            yield return capability;
                if (@try.Finally is not null)
                    foreach (BoundStatement child in @try.Finally.Statements)
                        foreach (string capability in CollectCapabilities(child))
                            yield return capability;
                break;
        }
    }
    private static IEnumerable<string> CollectExpressionCapabilities(BoundStage stage)
    {
        if (stage is BoundFilter filter)
            return CollectExpressionCapabilities(filter.Predicate);
        if (stage is BoundCheck check)
            return CollectExpressionCapabilities(check.Condition);
        if (stage is BoundCalculate calculate)
            return CollectExpressionCapabilities(calculate.Expression);
        if (stage is BoundCollect collect)
            return collect.Items.SelectMany(x => CollectValueCapabilities(x.Value)).ToArray();
        return Array.Empty<string>();
    }
    private static IEnumerable<string> CollectValueCapabilities(BoundValue value) => value switch
    {
        BoundExpressionValue expression => CollectExpressionCapabilities(expression.Expression),
        BoundConversionValue conversion => CollectValueCapabilities(conversion.Source),
        BoundTextResolutionValue resolution => CollectValueCapabilities(resolution.Source),
        _ => Array.Empty<string>()
    };
    private static IEnumerable<string> CollectExpressionCapabilities(BoundExpression expression)
    {
        if (expression is BoundPredicateExpression predicate)
            foreach (string capability in predicate.Descriptor.CapabilitiesFor(predicate.Operand.Type))
                yield return capability;
        switch (expression)
        {
            case BoundUnaryExpression unary:
                foreach (string capability in CollectExpressionCapabilities(unary.Operand))
                    yield return capability;
                break;
            case BoundBinaryExpression binary:
                foreach (string capability in CollectExpressionCapabilities(binary.Left))
                    yield return capability;
                foreach (string capability in CollectExpressionCapabilities(binary.Right))
                    yield return capability;
                break;
            case BoundBetweenExpression between:
                foreach (string capability in CollectExpressionCapabilities(between.Operand))
                    yield return capability;
                foreach (string capability in CollectExpressionCapabilities(between.Lower))
                    yield return capability;
                foreach (string capability in CollectExpressionCapabilities(between.Upper))
                    yield return capability;
                break;
            case BoundPredicateExpression boundPredicate:
                foreach (string capability in CollectExpressionCapabilities(boundPredicate.Operand))
                    yield return capability;
                break;
            case BoundValueExpression value:
                foreach (string capability in CollectValueCapabilities(value.Value))
                    yield return capability;
                break;
        }
    }
    private sealed class ReturnSignal(object? value) : Exception
    {
        public object? Value { get; } = value;
    }

    public void Dispose() => _observerGate.Dispose();
}
