using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Custom.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PluginAnalyzer : DiagnosticAnalyzer
{
    internal static readonly DiagnosticDescriptor Publicized = new("CUST001", "Use the publicized member",
        "Access publicized member '{0}' directly", "Interop", DiagnosticSeverity.Warning, true);
    private static readonly DiagnosticDescriptor Lifetime = new("CUST002", "Respect Unity object lifetime",
        "Use a Unity equality check before reading '{0}' instead of a property pattern", "Unity", DiagnosticSeverity.Warning, true);
    private static readonly DiagnosticDescriptor Guard = new("CUST003", "Document nullable suppression",
        "Remove '!' or document the guard that makes this suppression safe", "Style", DiagnosticSeverity.Info, true);
    internal static readonly DiagnosticDescriptor Accessible = new("CUST004", "Use the accessible member",
        "Access '{0}' directly instead of using reflection", "Interop", DiagnosticSeverity.Warning, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Publicized, Lifetime, Guard, Accessible);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(CheckGuard, SyntaxKind.SuppressNullableWarningExpression);
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName("UnityEngine.Object") is { } unity)
                start.RegisterOperationAction(c => CheckPattern(c, unity), OperationKind.RecursivePattern);
            var reflection = new ReflectionAccess(start.Compilation);
            start.RegisterOperationAction(reflection.Check, OperationKind.Invocation);
        });
    }

    private static void CheckPattern(OperationAnalysisContext context, INamedTypeSymbol unity)
    {
        var pattern = (IRecursivePatternOperation)context.Operation;
        if (pattern.Syntax is not RecursivePatternSyntax { PropertyPatternClause: { } properties }) return;
        if (IsUnityObject(pattern.NarrowedType, unity) || IsUnityObject(pattern.InputType, unity))
            context.ReportDiagnostic(Diagnostic.Create(Lifetime, properties.GetLocation(), pattern.NarrowedType.Name));
    }

    private static bool IsUnityObject(ITypeSymbol? type, INamedTypeSymbol unity)
    {
        if (type is ITypeParameterSymbol parameter)
            return parameter.ConstraintTypes.Any(c => c is INamedTypeSymbol && IsUnityObject(c, unity));
        for (; type != null; type = type.BaseType)
            if (SymbolEqualityComparer.Default.Equals(type, unity)) return true;
        return false;
    }

    private static void CheckGuard(SyntaxNodeAnalysisContext context)
    {
        var suppression = (PostfixUnaryExpressionSyntax)context.Node;
        var owner = suppression.Ancestors().FirstOrDefault(n => n is StatementSyntax or MemberDeclarationSyntax);
        if (owner == null) return;
        while (owner.Parent is IfStatementSyntax parent && parent.Statement == owner) owner = parent;
        if (suppression.FirstAncestorOrSelf<PrimaryConstructorBaseTypeSyntax>()?.Parent?
            .GetLeadingTrivia().Any(IsComment) == true) return;
        if (owner.GetTrailingTrivia().Any(IsComment) || owner.GetLeadingTrivia().Any(IsComment) ||
            suppression.OperatorToken.LeadingTrivia.Any(IsComment) || suppression.GetTrailingTrivia().Any(IsComment)) return;

        // One lifecycle comment may cover a contiguous group of null-initialized fields or properties.
        if (InitializedLater(owner))
        {
            while (owner.GetFirstToken().GetPreviousToken().Parent?.FirstAncestorOrSelf<MemberDeclarationSyntax>() is { } previous &&
                   previous.Parent == owner.Parent && InitializedLater(previous) &&
                   owner.GetLocation().GetLineSpan().StartLinePosition.Line ==
                   previous.GetLocation().GetLineSpan().EndLinePosition.Line + 1)
            {
                if (previous.GetLeadingTrivia().Any(IsComment) || previous.GetTrailingTrivia().Any(IsComment)) return;
                owner = previous;
            }
        }
        context.ReportDiagnostic(Diagnostic.Create(Guard, suppression.OperatorToken.GetLocation()));
    }

    private static bool InitializedLater(SyntaxNode node) => node is FieldDeclarationSyntax or PropertyDeclarationSyntax &&
        node.DescendantNodes().OfType<EqualsValueClauseSyntax>().Any(e =>
            e.Value is PostfixUnaryExpressionSyntax p && p.Operand.IsKind(SyntaxKind.NullLiteralExpression));

    private static bool IsComment(SyntaxTrivia trivia) =>
        (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)) &&
        trivia.ToString().Trim('/', '*', ' ', '\t').Length > 0;
}
