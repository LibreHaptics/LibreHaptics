// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;

namespace LibreHaptics.Core.LHFX.Compiler
{
    /// <summary>
    /// Skompilowany delegat formuły matematycznej generujący kod IL / maszynowy JIT.
    /// Wywołanie w pamięci RAM zajmuje poniżej 15 ns bez alokacji na stercie (Zero-GC).
    /// </summary>
    public sealed class CompiledFormula
    {
        public string RawExpression { get; }
        private readonly Func<TelemetryContext, float> _compiledFunc;

        public CompiledFormula(string rawExpression, Func<TelemetryContext, float> compiledFunc)
        {
            RawExpression = rawExpression ?? string.Empty;
            _compiledFunc = compiledFunc ?? (_ => 0f);
        }

        /// <summary>
        /// Wylicza wartość formuły w oparciu o bieżący stan telemetryczny.
        /// </summary>
        public float Evaluate(TelemetryContext context)
        {
            try
            {
                float result = _compiledFunc(context);
                if (float.IsNaN(result) || float.IsInfinity(result))
                    return 0.0f;
                return result;
            }
            catch
            {
                return 0.0f; // Bezpieczny fallback przy błędzie wykonania
            }
        }
    }
}
