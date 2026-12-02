using System;

namespace BlazorNative
{
    /// <summary>
    /// The engine's performance measurements, off by default (Design.md §3.2): each stage's allocated bytes, the layout and
    /// style counters, the boxes paint classified, what an event cost Razor. Off, none of them runs and their readers give
    /// 0; stage times are not among them and are always kept.
    /// </summary>
    /// <remarks>
    /// On only by explicit configuration: the AppContext switch <c>BlazorNative.Diagnostics</c> (runtimeconfig
    /// <c>"configProperties"</c>, or <see cref="Enable"/> before the engine first reads it), else
    /// <c>BLAZOR_NATIVE_DIAGNOSTICS=1</c>; the switch wins when both are set. Read once per process: a
    /// <c>static readonly</c> the JIT folds, so off leaves only the code that ran before the measurements.
    /// </remarks>
    public static class PerformanceDiagnostics
    {
        public const string SwitchName = "BlazorNative.Diagnostics";
        public const string EnvironmentVariable = "BLAZOR_NATIVE_DIAGNOSTICS";

        private static bool s_read;

        public static bool Enabled => State.Enabled;

        /// <summary>Turns the measurements on, for an app that shows them (UiDemo's Tests tab); before the engine first reads the setting.</summary>
        /// <exception cref="InvalidOperationException">The engine has already read the setting as off.</exception>
        public static void Enable()
        {
            AppContext.SetSwitch(SwitchName, true);
            if (s_read && !Enabled)
                throw new InvalidOperationException($"{SwitchName} was read as off before it was set: set it before the engine runs");
        }

        /// <summary>
        /// For a tool whose output is the measurements (htmlview's <c>--frames</c>, the benches in common/tests/perf): turns them on
        /// unless the switch or the variable says either way, so an A/B run can still turn them off.
        /// </summary>
        /// <exception cref="InvalidOperationException">The engine has already read the setting as off, and nothing configured it.</exception>
        public static void EnableUnlessConfigured()
        {
            if (AppContext.TryGetSwitch(SwitchName, out _) || Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 })
                return;
            Enable();
        }

        private static bool Read()
        {
            s_read = true;
            if (AppContext.TryGetSwitch(SwitchName, out bool on))
                return on;
            return Environment.GetEnvironmentVariable(EnvironmentVariable) is "1" or "true";
        }

        private static class State
        {
            public static readonly bool Enabled = Read();

            // Not beforefieldinit: the setting is read at first use, after a tool's EnableUnlessConfigured, never ahead of it.
            static State()
            {
            }
        }
    }
}
