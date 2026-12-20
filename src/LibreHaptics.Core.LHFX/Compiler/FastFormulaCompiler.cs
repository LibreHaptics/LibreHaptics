// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace LibreHaptics.Core.LHFX.Compiler
{
    /// <summary>
    /// Wysokowydajny kompilator wyrażeń matematycznych sekcji telemetry_bindings.
    /// Parsuje formuły LHFX i kompiluje je do delegatów drzew wyrażeń (Expression Trees / AST).
    /// </summary>
    public sealed class FastFormulaCompiler
    {
        private static readonly MethodInfo GetVariableMethod =
            typeof(TelemetryContext).GetMethod(nameof(TelemetryContext.GetVariable), new[] { typeof(string) })!;

        private static readonly MethodInfo ClampMethod =
            typeof(FastFormulaCompiler).GetMethod(nameof(FormulaClamp), BindingFlags.Public | BindingFlags.Static)!;

        private static readonly MethodInfo LerpMethod =
            typeof(FastFormulaCompiler).GetMethod(nameof(FormulaLerp), BindingFlags.Public | BindingFlags.Static)!;

        private static readonly MethodInfo SmoothStepMethod =
            typeof(FastFormulaCompiler).GetMethod(nameof(FormulaSmoothStep), BindingFlags.Public | BindingFlags.Static)!;

        private static readonly MethodInfo IfMethod =
            typeof(FastFormulaCompiler).GetMethod(nameof(FormulaIf), BindingFlags.Public | BindingFlags.Static)!;

        private static readonly MethodInfo AbsMethod =
            typeof(MathF).GetMethod(nameof(MathF.Abs), new[] { typeof(float) })!;

        private static readonly MethodInfo SqrtMethod =
            typeof(FastFormulaCompiler).GetMethod(nameof(FormulaSqrt), BindingFlags.Public | BindingFlags.Static)!;

        private static readonly MethodInfo SinMethod =
            typeof(MathF).GetMethod(nameof(MathF.Sin), new[] { typeof(float) })!;

        private static readonly MethodInfo CosMethod =
            typeof(MathF).GetMethod(nameof(MathF.Cos), new[] { typeof(float) })!;

        private static readonly MethodInfo PowMethod =
            typeof(FastFormulaCompiler).GetMethod(nameof(FormulaPow), BindingFlags.Public | BindingFlags.Static)!;

        private static readonly MethodInfo SafeDivideMethod =
            typeof(FastFormulaCompiler).GetMethod(nameof(FormulaSafeDivide), BindingFlags.Public | BindingFlags.Static)!;

        public static float FormulaClamp(float val, float min, float max) => Math.Clamp(val, min, max);

        public static float FormulaLerp(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0.0f, 1.0f);

        public static float FormulaSmoothStep(float edge0, float edge1, float x)
        {
            if (Math.Abs(edge1 - edge0) < 1e-7f)
                return x >= edge1 ? 1.0f : 0.0f;
            float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0f, 1.0f);
            return t * t * (3.0f - 2.0f * t);
        }

        public static float FormulaIf(float cond, float trueVal, float falseVal) => Math.Abs(cond) > 1e-6f ? trueVal : falseVal;

        public static float FormulaSqrt(float val) => MathF.Sqrt(Math.Max(0.0f, val));

        public static float FormulaPow(float b, float exp) => MathF.Pow(b, exp);

        public static float FormulaSafeDivide(float num, float den)
        {
            if (Math.Abs(den) < 1e-7f) return 0.0f;
            return num / den;
        }

        /// <summary>
        /// Kompiluje wyrażenie do obiektu CompiledFormula.
        /// </summary>
        public CompiledFormula Compile(string expressionText)
        {
            if (string.IsNullOrWhiteSpace(expressionText))
            {
                return new CompiledFormula(expressionText ?? string.Empty, _ => 0.0f);
            }

            // Sprawdzenie, czy wyrażenie to po prostu stała liczba
            if (float.TryParse(expressionText, NumberStyles.Float, CultureInfo.InvariantCulture, out float constVal))
            {
                return new CompiledFormula(expressionText, _ => constVal);
            }

            var tokens = Tokenize(expressionText);
            var parser = new ExpressionParser(tokens);
            var contextParam = Expression.Parameter(typeof(TelemetryContext), "ctx");

            Expression body = parser.ParseExpression(contextParam);
            parser.ExpectEnd();
            var lambda = Expression.Lambda<Func<TelemetryContext, float>>(body, contextParam);

            return new CompiledFormula(expressionText, lambda.Compile());
        }

        #region Lekser (Tokenizacja)

        private enum TokenType
        {
            Number,
            Identifier,
            Plus,
            Minus,
            Multiply,
            Divide,
            Modulo,
            Power,
            Equal,
            NotEqual,
            Less,
            LessOrEqual,
            Greater,
            GreaterOrEqual,
            And,
            Or,
            OpenParen,
            CloseParen,
            Comma,
            End
        }

        private readonly struct Token
        {
            public readonly TokenType Type;
            public readonly string Value;

            public Token(TokenType type, string value)
            {
                Type = type;
                Value = value;
            }

            public override string ToString() => $"{Type}: {Value}";
        }

        private static List<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            int i = 0;
            int len = text.Length;

            while (i < len)
            {
                char c = text[i];

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (char.IsDigit(c) || (c == '.' && i + 1 < len && char.IsDigit(text[i + 1])))
                {
                    int start = i;
                    // Liczba: cyfry, opcjonalnie jeden '.' w części ułamkowej, opcjonalnie sufiks 'f'
                    while (i < len && (char.IsDigit(text[i]) || text[i] == '.'))
                    {
                        i++;
                    }
                    // Notacja naukowa: e/E [+/-] cyfry
                    if (i < len && (text[i] == 'e' || text[i] == 'E'))
                    {
                        int expStart = i + 1;
                        if (expStart < len && (text[expStart] == '+' || text[expStart] == '-')) expStart++;
                        if (expStart < len && char.IsDigit(text[expStart]))
                        {
                            i = expStart;
                            while (i < len && char.IsDigit(text[i])) i++;
                        }
                    }
                    if (i < len && (text[i] == 'f' || text[i] == 'F')) i++;
                    string numStr = text[start..i].TrimEnd('f', 'F');
                    tokens.Add(new Token(TokenType.Number, numStr));
                    continue;
                }

                if (char.IsLetter(c) || c == '_' || c == '$')
                {
                    int start = i;
                    while (i < len && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '$'))
                    {
                        i++;
                    }
                    string idStr = text[start..i];
                    tokens.Add(new Token(TokenType.Identifier, idStr));
                    continue;
                }

                if (c == '=' && i + 1 < len && text[i + 1] == '=')
                {
                    tokens.Add(new Token(TokenType.Equal, "=="));
                    i += 2;
                    continue;
                }

                if (c == '!' && i + 1 < len && text[i + 1] == '=')
                {
                    tokens.Add(new Token(TokenType.NotEqual, "!="));
                    i += 2;
                    continue;
                }

                if (c == '<' && i + 1 < len && text[i + 1] == '=')
                {
                    tokens.Add(new Token(TokenType.LessOrEqual, "<="));
                    i += 2;
                    continue;
                }

                if (c == '>' && i + 1 < len && text[i + 1] == '=')
                {
                    tokens.Add(new Token(TokenType.GreaterOrEqual, ">="));
                    i += 2;
                    continue;
                }

                if (c == '&' && i + 1 < len && text[i + 1] == '&')
                {
                    tokens.Add(new Token(TokenType.And, "&&"));
                    i += 2;
                    continue;
                }

                if (c == '|' && i + 1 < len && text[i + 1] == '|')
                {
                    tokens.Add(new Token(TokenType.Or, "||"));
                    i += 2;
                    continue;
                }

                switch (c)
                {
                    case '+': tokens.Add(new Token(TokenType.Plus, "+")); break;
                    case '-': tokens.Add(new Token(TokenType.Minus, "-")); break;
                    case '*': tokens.Add(new Token(TokenType.Multiply, "*")); break;
                    case '/': tokens.Add(new Token(TokenType.Divide, "/")); break;
                    case '%': tokens.Add(new Token(TokenType.Modulo, "%")); break;
                    case '^': tokens.Add(new Token(TokenType.Power, "^")); break;
                    case '<': tokens.Add(new Token(TokenType.Less, "<")); break;
                    case '>': tokens.Add(new Token(TokenType.Greater, ">")); break;
                    case '(': tokens.Add(new Token(TokenType.OpenParen, "(")); break;
                    case ')': tokens.Add(new Token(TokenType.CloseParen, ")")); break;
                    case ',': tokens.Add(new Token(TokenType.Comma, ",")); break;
                    default:
                        throw new FormatException($"Nieznany znak w formule: '{c}' na pozycji {i}");
                }
                i++;
            }

            tokens.Add(new Token(TokenType.End, string.Empty));
            return tokens;
        }

        #endregion

        #region Parser Składniowy

        private sealed class ExpressionParser
        {
            private readonly List<Token> _tokens;
            private int _pos;

            public ExpressionParser(List<Token> tokens)
            {
                _tokens = tokens;
                _pos = 0;
            }

            private Token Current => _pos < _tokens.Count ? _tokens[_pos] : new Token(TokenType.End, "");

            private Token Consume(TokenType expected)
            {
                var tok = Current;
                if (tok.Type != expected)
                    throw new FormatException($"Oczekiwano tokenu {expected}, ale znaleziono {tok.Type} ('{tok.Value}').");
                _pos++;
                return tok;
            }

            public Expression ParseExpression(ParameterExpression contextParam)
            {
                return ParseLogicalOr(contextParam);
            }

            public void ExpectEnd()
            {
                if (Current.Type != TokenType.End)
                    throw new FormatException($"Nieoczekiwane znaki na końcu formuły: '{Current.Value}' ({Current.Type}) na pozycji {_pos}");
            }

            private Expression ParseLogicalOr(ParameterExpression ctx)
            {
                var left = ParseLogicalAnd(ctx);
                while (Current.Type == TokenType.Or)
                {
                    _pos++;
                    var right = ParseLogicalAnd(ctx);
                    var cond = Expression.OrElse(
                        Expression.NotEqual(left, Expression.Constant(0.0f)),
                        Expression.NotEqual(right, Expression.Constant(0.0f)));
                    left = Expression.Condition(cond, Expression.Constant(1.0f), Expression.Constant(0.0f));
                }
                return left;
            }

            private Expression ParseLogicalAnd(ParameterExpression ctx)
            {
                var left = ParseEquality(ctx);
                while (Current.Type == TokenType.And)
                {
                    _pos++;
                    var right = ParseEquality(ctx);
                    var cond = Expression.AndAlso(
                        Expression.NotEqual(left, Expression.Constant(0.0f)),
                        Expression.NotEqual(right, Expression.Constant(0.0f)));
                    left = Expression.Condition(cond, Expression.Constant(1.0f), Expression.Constant(0.0f));
                }
                return left;
            }

            private Expression ParseEquality(ParameterExpression ctx)
            {
                var left = ParseRelational(ctx);
                while (Current.Type is TokenType.Equal or TokenType.NotEqual)
                {
                    var op = Current.Type;
                    _pos++;
                    var right = ParseRelational(ctx);

                    var cond = op == TokenType.Equal
                        ? Expression.Equal(left, right)
                        : Expression.NotEqual(left, right);

                    left = Expression.Condition(cond, Expression.Constant(1.0f), Expression.Constant(0.0f));
                }
                return left;
            }

            private Expression ParseRelational(ParameterExpression ctx)
            {
                var left = ParseAdditive(ctx);
                while (Current.Type is TokenType.Less or TokenType.LessOrEqual or TokenType.Greater or TokenType.GreaterOrEqual)
                {
                    var op = Current.Type;
                    _pos++;
                    var right = ParseAdditive(ctx);

                    BinaryExpression cond = op switch
                    {
                        TokenType.Less => Expression.LessThan(left, right),
                        TokenType.LessOrEqual => Expression.LessThanOrEqual(left, right),
                        TokenType.Greater => Expression.GreaterThan(left, right),
                        TokenType.GreaterOrEqual => Expression.GreaterThanOrEqual(left, right),
                        _ => throw new InvalidOperationException()
                    };

                    left = Expression.Condition(cond, Expression.Constant(1.0f), Expression.Constant(0.0f));
                }
                return left;
            }

            private Expression ParseAdditive(ParameterExpression ctx)
            {
                var left = ParseMultiplicative(ctx);
                while (Current.Type is TokenType.Plus or TokenType.Minus)
                {
                    var op = Current.Type;
                    _pos++;
                    var right = ParseMultiplicative(ctx);

                    left = op == TokenType.Plus
                        ? Expression.Add(left, right)
                        : Expression.Subtract(left, right);
                }
                return left;
            }

            private Expression ParseMultiplicative(ParameterExpression ctx)
            {
                var left = ParsePower(ctx);
                while (Current.Type is TokenType.Multiply or TokenType.Divide or TokenType.Modulo)
                {
                    var op = Current.Type;
                    _pos++;
                    var right = ParsePower(ctx);

                    left = op switch
                    {
                        TokenType.Multiply => Expression.Multiply(left, right),
                        TokenType.Divide => Expression.Call(SafeDivideMethod, left, right),
                        TokenType.Modulo => Expression.Modulo(left, right),
                        _ => throw new InvalidOperationException()
                    };
                }
                return left;
            }

            private Expression ParsePower(ParameterExpression ctx)
            {
                var left = ParseUnary(ctx);
                if (Current.Type == TokenType.Power)
                {
                    _pos++;
                    var right = ParsePower(ctx); // Right-associative
                    return Expression.Call(PowMethod, left, right);
                }
                return left;
            }

            private Expression ParseUnary(ParameterExpression ctx)
            {
                if (Current.Type == TokenType.Minus)
                {
                    _pos++;
                    var operand = ParseUnary(ctx);
                    return Expression.Negate(operand);
                }
                if (Current.Type == TokenType.Plus)
                {
                    _pos++;
                    return ParseUnary(ctx);
                }
                return ParsePrimary(ctx);
            }

            private Expression ParsePrimary(ParameterExpression ctx)
            {
                var tok = Current;

                if (tok.Type == TokenType.Number)
                {
                    _pos++;
                    float val = float.Parse(tok.Value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    return Expression.Constant(val);
                }

                if (tok.Type == TokenType.OpenParen)
                {
                    _pos++;
                    var expr = ParseExpression(ctx);
                    Consume(TokenType.CloseParen);
                    return expr;
                }

                if (tok.Type == TokenType.Identifier)
                {
                    _pos++;
                    string idName = tok.Value;

                    // Czy to wywołanie funkcji? (np. Clamp(...))
                    if (Current.Type == TokenType.OpenParen)
                    {
                        _pos++;
                        var args = new List<Expression>();
                        if (Current.Type != TokenType.CloseParen)
                        {
                            while (true)
                            {
                                args.Add(ParseExpression(ctx));
                                if (Current.Type == TokenType.Comma)
                                {
                                    _pos++;
                                    continue;
                                }
                                break;
                            }
                        }
                        Consume(TokenType.CloseParen);

                        return BuildFunctionCall(idName, args);
                    }

                    // Inaczej: to zmienna ze środowiska telemetrycznego
                    string cleanVar = idName.StartsWith('$') ? idName[1..] : idName;
                    return Expression.Call(ctx, GetVariableMethod, Expression.Constant(cleanVar));
                }

                throw new FormatException($"Nieoczekiwany token w formule: {tok.Type} ('{tok.Value}') na pozycji {_pos}");
            }

            private static Expression BuildFunctionCall(string funcName, List<Expression> args)
            {
                string upperName = funcName.ToUpperInvariant();
                return upperName switch
                {
                    "CLAMP" when args.Count == 3 => Expression.Call(ClampMethod, args[0], args[1], args[2]),
                    "LERP" when args.Count == 3 => Expression.Call(LerpMethod, args[0], args[1], args[2]),
                    "SMOOTHSTEP" when args.Count == 3 => Expression.Call(SmoothStepMethod, args[0], args[1], args[2]),
                    "IF" when args.Count == 3 => Expression.Call(IfMethod, args[0], args[1], args[2]),
                    "ABS" when args.Count == 1 => Expression.Call(AbsMethod, args[0]),
                    "SQRT" when args.Count == 1 => Expression.Call(SqrtMethod, args[0]),
                    "SIN" when args.Count == 1 => Expression.Call(SinMethod, args[0]),
                    "COS" when args.Count == 1 => Expression.Call(CosMethod, args[0]),
                    "POW" when args.Count == 2 => Expression.Call(PowMethod, args[0], args[1]),
                    _ => throw new FormatException($"Nieznana funkcja lub nieprawidłowa liczba argumentów: '{funcName}' ({args.Count} arg)")
                };
            }
        }

        #endregion
    }
}
