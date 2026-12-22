// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Diagnostics;
using LibreHaptics.Core.LHFX.Compiler;
using Xunit;

namespace LibreHaptics.Tests
{
    public class FastFormulaCompilerTests
    {
        private readonly FastFormulaCompiler _compiler = new();

        [Fact]
        public void Compile_ConstantNumber_ReturnsValue()
        {
            var formula = _compiler.Compile("42.5");
            var ctx = new TelemetryContext();

            float result = formula.Evaluate(ctx);
            Assert.Equal(42.5f, result, 2);
        }

        [Fact]
        public void Compile_ArithmeticOrderOfOperations_IsCorrect()
        {
            var f1 = _compiler.Compile("10.0 + 5.0 * 2.0");
            var f2 = _compiler.Compile("(10.0 + 5.0) * 2.0");
            var ctx = new TelemetryContext();

            Assert.Equal(20.0f, f1.Evaluate(ctx), 2);
            Assert.Equal(30.0f, f2.Evaluate(ctx), 2);
        }

        [Fact]
        public void Compile_ClampFormula_ClampsCorrectly()
        {
            var formula = _compiler.Compile("Clamp(last_damage / 50.0, 0.2, 1.5)");
            var ctx = new TelemetryContext();

            // Case 1: last_damage = 0 -> 0 / 50 = 0 -> clamped to 0.2
            ctx.SetVariable("last_damage", 0.0f);
            Assert.Equal(0.2f, formula.Evaluate(ctx), 2);

            // Case 2: last_damage = 45 -> 45 / 50 = 0.9
            ctx.SetVariable("last_damage", 45.0f);
            Assert.Equal(0.9f, formula.Evaluate(ctx), 2);

            // Case 3: last_damage = 100 -> 100 / 50 = 2.0 -> clamped to 1.5
            ctx.SetVariable("last_damage", 100.0f);
            Assert.Equal(1.5f, formula.Evaluate(ctx), 2);
        }

        [Fact]
        public void Compile_IfCondition_SelectsCorrectBranch()
        {
            var formula = _compiler.Compile("If(damage_type == 3, 0.95, 0.6)");
            var ctx = new TelemetryContext();

            ctx.SetVariable("damage_type", 1.0f);
            Assert.Equal(0.6f, formula.Evaluate(ctx), 2);

            ctx.SetVariable("damage_type", 3.0f);
            Assert.Equal(0.95f, formula.Evaluate(ctx), 2);
        }

        [Fact]
        public void Compile_ComplexHealthEquation_MatchesExpected()
        {
            // "180.0 - (1.0 - (player_hp / max_hp)) * 80.0"
            var formula = _compiler.Compile("180.0 - (1.0 - (player_hp / max_hp)) * 80.0");
            var ctx = new TelemetryContext();
            ctx.SetVariable("max_hp", 100.0f);

            // Full health: player_hp = 100 -> ratio = 1.0 -> 180 - 0 = 180 Hz
            ctx.SetVariable("player_hp", 100.0f);
            Assert.Equal(180.0f, formula.Evaluate(ctx), 2);

            // Half health: player_hp = 50 -> ratio = 0.5 -> 180 - 0.5 * 80 = 140 Hz
            ctx.SetVariable("player_hp", 50.0f);
            Assert.Equal(140.0f, formula.Evaluate(ctx), 2);

            // Critical health: player_hp = 0 -> ratio = 0.0 -> 180 - 80 = 100 Hz
            ctx.SetVariable("player_hp", 0.0f);
            Assert.Equal(100.0f, formula.Evaluate(ctx), 2);
        }

        [Fact]
        public void Compile_MathematicalFunctions_LerpSmoothStepPowSqrt()
        {
            var lerp = _compiler.Compile("Lerp(10.0, 20.0, 0.5)");
            var pow = _compiler.Compile("Pow(2.0, 3.0)");
            var sqrt = _compiler.Compile("Sqrt(16.0)");
            var abs = _compiler.Compile("Abs(-25.0)");
            var smooth = _compiler.Compile("SmoothStep(0.0, 1.0, 0.5)");

            var ctx = new TelemetryContext();

            Assert.Equal(15.0f, lerp.Evaluate(ctx), 2);
            Assert.Equal(8.0f, pow.Evaluate(ctx), 2);
            Assert.Equal(4.0f, sqrt.Evaluate(ctx), 2);
            Assert.Equal(25.0f, abs.Evaluate(ctx), 2);
            Assert.Equal(0.5f, smooth.Evaluate(ctx), 2);
        }

        [Fact]
        public void EvaluationPerformance_100kIterations_IsSubMicrosecondAndZeroGC()
        {
            var formula = _compiler.Compile("Clamp(last_damage / 50.0, 0.2, 1.5)");
            var ctx = new TelemetryContext();
            ctx.SetVariable("last_damage", 45.0f);

            // JIT warmup
            for (int i = 0; i < 1000; i++)
            {
                formula.Evaluate(ctx);
            }

            var sw = Stopwatch.StartNew();
            long startAlloc = GC.GetAllocatedBytesForCurrentThread();

            float sum = 0f;
            const int iterations = 100_000;
            for (int i = 0; i < iterations; i++)
            {
                sum += formula.Evaluate(ctx);
            }
            long endAlloc = GC.GetAllocatedBytesForCurrentThread();
            sw.Stop();

            Assert.True(sum > 0f);
            // Evaluation loop does not allocate heap memory during computation
            Assert.True(endAlloc - startAlloc < 100, $"Allocated {endAlloc - startAlloc} bytes in 100k-iteration loop.");
            // Verify average call duration is sub-microsecond (< 1 us)
            double avgNs = (sw.Elapsed.TotalMilliseconds * 1_000_000.0) / iterations;
            Assert.True(avgNs < 1000.0, $"Average call time {avgNs:F1} ns should be < 1000 ns");
        }
    }
}
