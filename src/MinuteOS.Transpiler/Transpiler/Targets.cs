using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// A parenthesized target is the target: `(p.P) = v` stores to `p.P`, and whatever reads a store's left side reads that.
/// The parentheses become spaces, so what follows keeps its place; the store itself begins at its target.
/// </summary>
sealed class Targets : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitAssignmentExpression(AssignmentExpressionSyntax node)
    {
        var visited = (AssignmentExpressionSyntax)base.VisitAssignmentExpression(node)!;
        return visited.WithLeft(Bare(visited.Left));
    }

    public override SyntaxNode? VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
    {
        var visited = (PrefixUnaryExpressionSyntax)base.VisitPrefixUnaryExpression(node)!;
        return Steps(visited) ? visited.WithOperand(Bare(visited.Operand)) : visited;
    }

    public override SyntaxNode? VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax node)
    {
        var visited = (PostfixUnaryExpressionSyntax)base.VisitPostfixUnaryExpression(node)!;
        return Steps(visited) ? visited.WithOperand(Bare(visited.Operand)) : visited;
    }

    private static bool Steps(ExpressionSyntax step)
        => step.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression;

    private static ExpressionSyntax Bare(ExpressionSyntax target)
    {
        while (target is ParenthesizedExpressionSyntax within)
            target = within.Expression
                .WithLeadingTrivia(within.OpenParenToken.LeadingTrivia.Add(SyntaxFactory.Space).AddRange(within.OpenParenToken.TrailingTrivia).AddRange(within.Expression.GetLeadingTrivia()))
                .WithTrailingTrivia(within.Expression.GetTrailingTrivia().AddRange(within.CloseParenToken.LeadingTrivia).Add(SyntaxFactory.Space).AddRange(within.CloseParenToken.TrailingTrivia));
        return target;
    }
}
