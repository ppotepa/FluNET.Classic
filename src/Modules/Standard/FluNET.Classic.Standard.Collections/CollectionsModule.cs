using FluNET.Classic.Core;

namespace FluNET.Classic.Standard.Collections;

/// <summary>
/// Owns collection-oriented language semantics. FILTER/WHERE and the collection stages are
/// compiler intrinsics so they preserve the source element type without reflection-specific
/// verb wrappers. Their surface grammar and execution semantics are declared here rather than
/// hardcoded in the parser, binder, planner, formatter, or runtime.
/// </summary>
public sealed class CollectionsModule : LanguageModule
{
    public override string Name => "collections";

    public override IReadOnlyCollection<IntrinsicDescriptor> Intrinsics => new IntrinsicDescriptor[]
    {
        new("intrinsic:collections:sort", "SORT", IntrinsicSyntaxKind.CollectionBy, Execution: IntrinsicExecutionKind.Materializing, StrategyType: typeof(CollectionSortDirection), Semantic: IntrinsicSemanticKind.Sort),
        new("intrinsic:collections:group", "GROUP", IntrinsicSyntaxKind.CollectionBy, Execution: IntrinsicExecutionKind.Materializing, Semantic: IntrinsicSemanticKind.Group),
        new("intrinsic:collections:take", "TAKE", IntrinsicSyntaxKind.CollectionAmountFrom, Execution: IntrinsicExecutionKind.Streaming, Semantic: IntrinsicSemanticKind.Take),
        new("intrinsic:collections:skip", "SKIP", IntrinsicSyntaxKind.CollectionAmountFrom, Execution: IntrinsicExecutionKind.Streaming, Semantic: IntrinsicSemanticKind.Skip),
        new("intrinsic:collections:distinct", "DISTINCT", IntrinsicSyntaxKind.CollectionDistinct, Execution: IntrinsicExecutionKind.Streaming, StrategyType: typeof(CollectionEquality), Semantic: IntrinsicSemanticKind.Distinct),
        new("intrinsic:collections:count", "COUNT", IntrinsicSyntaxKind.CollectionSourceOptional, Execution: IntrinsicExecutionKind.Scalar, Semantic: IntrinsicSemanticKind.Count),
        new("intrinsic:collections:sum", "SUM", IntrinsicSyntaxKind.CollectionSelectorOptional, Execution: IntrinsicExecutionKind.Scalar, Semantic: IntrinsicSemanticKind.Sum),
        new("intrinsic:collections:min", "MIN", IntrinsicSyntaxKind.CollectionSelectorOptional, Execution: IntrinsicExecutionKind.Scalar, Semantic: IntrinsicSemanticKind.Min),
        new("intrinsic:collections:max", "MAX", IntrinsicSyntaxKind.CollectionSelectorOptional, Execution: IntrinsicExecutionKind.Scalar, Semantic: IntrinsicSemanticKind.Max),
        new("intrinsic:collections:average", "AVERAGE", IntrinsicSyntaxKind.CollectionSelectorOptional, Execution: IntrinsicExecutionKind.Scalar, Semantic: IntrinsicSemanticKind.Average)
    };
}
