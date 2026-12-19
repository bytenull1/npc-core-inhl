using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Custom.Analyzers;

// Start at the read/write/call. A lookup alone can be required metadata for a Harmony hook.
internal sealed class ReflectionAccess
{
    private readonly ImmutableHashSet<string> publicized;

    internal ReflectionAccess(Compilation compilation)
    {
        publicized = compilation.Assembly.GetAttributes()
            .Where(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute")
            .Select(a => a.ConstructorArguments.FirstOrDefault().Value as string)
            .OfType<string>().ToImmutableHashSet(System.StringComparer.OrdinalIgnoreCase);
    }

    internal void Check(OperationAnalysisContext context)
    {
        var call = (IInvocationOperation)context.Operation;
        if (call.TargetMethod.Name is not ("GetValue" or "SetValue" or "Invoke")) return;
        string api = call.TargetMethod.ContainingType.ToDisplayString();
        if (api is not ("System.Reflection.FieldInfo" or "System.Reflection.PropertyInfo" or
            "System.Reflection.MethodBase" or "HarmonyLib.Traverse")) return;

        IOperation? instance = call.Instance;
        if (instance is IConditionalAccessInstanceOperation)
        {
            for (var parent = call.Parent; parent != null; parent = parent.Parent)
                if (parent is IConditionalAccessOperation access)
                {
                    instance = access.Operation;
                    break;
                }
        }
        if (instance is IFieldReferenceOperation { Field.IsReadOnly: true } field)
            instance = Initializer(field.Field, context);
        else if (instance is ILocalReferenceOperation local)
            instance = Initializer(local.Local, context);
        if (instance is not IInvocationOperation lookup) return;

        var (type, name, kind) = Target(lookup);
        if (type == null || name == null || kind == null || type.IsUnboundGenericType) return;
        var candidates = type.GetMembers(name).Where(m => m.Kind == kind).Take(2).ToArray();
        if (candidates.Length != 1) return;
        ISymbol member = candidates[0];
        bool write = call.TargetMethod.Name == "SetValue";
        if (member is IFieldSymbol f && write && (f.IsReadOnly || f.IsConst)) return;
        if (member is IMethodSymbol method && (method.MethodKind != MethodKind.Ordinary || method.IsGenericMethod)) return;
        if (member is IPropertySymbol property)
        {
            if (property.IsIndexer || (write ? property.SetMethod : property.GetMethod) is not { IsInitOnly: false } accessor) return;
            member = accessor;
        }
        ISymbol scope = context.ContainingSymbol.ContainingType ?? (ISymbol)context.Compilation.Assembly;
        if (!member.CanBeReferencedByName && member is not IMethodSymbol { AssociatedSymbol: IPropertySymbol }) return;
        if (!context.Compilation.IsSymbolAccessibleWithin(member, scope)) return;
        var rule = publicized.Contains(type.ContainingAssembly.Name) ? PluginAnalyzer.Publicized : PluginAnalyzer.Accessible;
        context.ReportDiagnostic(Diagnostic.Create(rule, call.Syntax.GetLocation(), type.Name + "." + name));
    }

    private static IOperation? Initializer(ISymbol symbol, OperationAnalysisContext context)
    {
        if (symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(context.CancellationToken)
            is not VariableDeclaratorSyntax { Initializer.Value: { } value }) return null;
        // A reassigned handle can refer to a different, runtime-selected member at the call.
        if (symbol is ILocalSymbol local)
        {
            var block = value.FirstAncestorOrSelf<BlockSyntax>();
            if (block == null || block.DescendantNodes().Any(node => node switch
            {
                AssignmentExpressionSyntax assignment => assignment.Left.DescendantNodesAndSelf()
                    .OfType<IdentifierNameSyntax>().Any(id => id.Identifier.ValueText == local.Name),
                ArgumentSyntax argument when argument.RefKindKeyword.RawKind != 0 =>
                    argument.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == local.Name,
                _ => false
            })) return null;
        }
        var model = context.Compilation.GetSemanticModel(value.SyntaxTree);
        return model.GetOperation(value, context.CancellationToken);
    }

    private static (INamedTypeSymbol?, string?, SymbolKind?) Target(IInvocationOperation lookup)
    {
        var method = lookup.TargetMethod;
        string owner = method.ContainingType.ToDisplayString();
        IOperation? receiver;
        int index = 0;
        if (owner == "System.Type") receiver = lookup.Instance;
        else if (owner == "HarmonyLib.AccessTools")
        {
            receiver = Argument(lookup, 0);
            index = 1;
        }
        else if (owner == "HarmonyLib.Traverse" && lookup.Instance is IInvocationOperation create &&
                 create.TargetMethod.Name == "Create" && create.TargetMethod.ContainingType.ToDisplayString() == owner)
            receiver = Argument(create, 0);
        else return default;

        var type = receiver is ITypeOfOperation t ? t.TypeOperand as INamedTypeSymbol : null;
        var name = Argument(lookup, index)?.ConstantValue.Value as string;
        SymbolKind? kind = method.Name switch
        {
            "GetField" or "Field" or "DeclaredField" => SymbolKind.Field,
            "GetProperty" or "Property" or "DeclaredProperty" => SymbolKind.Property,
            "GetMethod" or "Method" or "DeclaredMethod" => SymbolKind.Method,
            _ => null
        };
        return (type, name, kind);
    }

    private static IOperation? Argument(IInvocationOperation invocation, int ordinal) =>
        invocation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == ordinal)?.Value;
}
