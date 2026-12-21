using System;
using System.Collections.Generic;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Analysis.Services;

/// <summary>
/// Source location of a symbol declared within a single ETL-SQL / Report-SQL script.
/// </summary>
public sealed record ScriptDeclaration(string Name, int Line, int Column);

/// <summary>
/// Shared AST-backed declaration indexer used by the language server and Studio hover endpoints
/// so variable, connection, table, and label declarations are resolved from one implementation.
/// </summary>
public static class ScriptDeclarationIndex
{
    public static IReadOnlyDictionary<string, ScriptDeclaration> Build(Script? script)
    {
        var declarations = new Dictionary<string, ScriptDeclaration>(StringComparer.OrdinalIgnoreCase);
        if (script?.Statements is null)
            return declarations;

        foreach (var statement in script.Statements)
            AddDeclarations(statement, declarations);

        return declarations;
    }

    /// <summary>
    /// Looks up a declaration for <paramref name="name"/> within <paramref name="scriptText"/> only.
    /// Returns null when the script is empty, unparseable, or does not declare <paramref name="name"/>.
    /// </summary>
    public static ScriptDeclaration? FindInScript(string? scriptText, string? name)
    {
        if (string.IsNullOrWhiteSpace(scriptText) || string.IsNullOrWhiteSpace(name))
            return null;

        try
        {
            var tokens = new Lexer(scriptText).Tokenize();
            var script = new Parser(tokens, scriptText).Parse();
            var index = Build(script);
            return index.TryGetValue(name.Trim(), out var decl) ? decl : null;
        }
        catch
        {
            return null;
        }
    }

    private static void AddDeclarations(Statement stmt, Dictionary<string, ScriptDeclaration> declarations)
    {
        switch (stmt)
        {
            case SectionLabelStatement sls:
                AddDeclaration(declarations, sls.LabelName, sls.Line, sls.Column);
                break;
            case DeclareStatement ds:
                AddDeclaration(declarations, ds.VariableName, ds.Line, ds.Column);
                break;
            case CreateTableStatement cts:
                AddDeclaration(declarations, cts.TargetTable.TableName, cts.Line, cts.Column);
                break;
            case CreateConnectionStatement ccs:
                AddDeclaration(declarations, ccs.ConnectionName, ccs.Line, ccs.Column);
                break;
            case ForStatement fs:
                AddDeclaration(declarations, fs.VariableName, fs.Line, fs.Column);
                AddDeclarations(fs.Body, declarations);
                break;
            case ForeachStatement fes:
                AddDeclaration(declarations, fes.VariableName, fes.Line, fes.Column);
                AddDeclarations(fes.Body, declarations);
                break;
            case BlockStatement block:
                foreach (var child in block.Statements)
                    AddDeclarations(child, declarations);
                break;
            case IfStatement ifStmt:
                AddDeclarations(ifStmt.IfBody, declarations);
                if (ifStmt.ElseIfClauses != null)
                {
                    foreach (var elseIf in ifStmt.ElseIfClauses)
                        AddDeclarations(elseIf.Body, declarations);
                }
                if (ifStmt.ElseBody != null)
                    AddDeclarations(ifStmt.ElseBody, declarations);
                break;
            case WhileStatement whileStmt:
                AddDeclarations(whileStmt.Body, declarations);
                break;
            case TryCatchStatement tryCatch:
                AddDeclarations(tryCatch.TryBody, declarations);
                AddDeclarations(tryCatch.CatchBody, declarations);
                break;
        }
    }

    private static void AddDeclaration(Dictionary<string, ScriptDeclaration> declarations, string name, int line, int column)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        declarations.TryAdd(name, new ScriptDeclaration(name, line, column));
    }
}
