using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using DynamicExpresso;
using DynamicExpresso.Exceptions;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// Compiles a guard expression string from a definition into the
/// <see cref="Func{T, TResult}"/> shape the engine evaluates against token data.
///
/// The expression sees one parameter, <c>data</c> — the token's data dictionary — and references
/// fields by key: <c>(int)data["attempts"] &lt; 3 &amp;&amp; (bool)data["isValid"]</c>.
///
/// Security (#7): the interpreter is built with only primitive types and language keywords. No
/// reference types are imported, so an expression cannot reach <c>System.IO</c>, reflection, or any
/// host type — a hand-edited definition can compute over its own data and nothing else.
/// </summary>
public sealed class GuardCompiler
{
    private readonly ConcurrentDictionary<string, Func<IDictionary<string, object>, bool>> _cache = new();

    /// <summary>
    /// Compile <paramref name="expression"/> into a guard delegate. Results are cached by text, so
    /// the same expression appearing on multiple arcs compiles once. Throws
    /// <see cref="WorkflowDefinitionException"/> on a missing or unparseable expression.
    /// </summary>
    public Func<IDictionary<string, object>, bool> Compile(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            throw new WorkflowDefinitionException(
                "A non-empty guard expression is required (the 'when' of a decision branch or the 'while' of a repeat loop).");

        return _cache.GetOrAdd(expression, Build);
    }

    private static Func<IDictionary<string, object>, bool> Build(string expression)
    {
        // Minimal, sandboxed surface: primitive types + language keywords only.
        var interpreter = new Interpreter(InterpreterOptions.PrimitiveTypes | InterpreterOptions.SystemKeywords);

        try
        {
            // Parse once into a reusable delegate; "data" is the token-data parameter.
            return interpreter.ParseAsDelegate<Func<IDictionary<string, object>, bool>>(expression, "data");
        }
        catch (Exception ex) when (ex is DynamicExpressoException or InvalidOperationException)
        {
            throw new WorkflowDefinitionException(
                $"Guard expression failed to compile: \"{expression}\" — {ex.Message}", ex);
        }
    }
}
