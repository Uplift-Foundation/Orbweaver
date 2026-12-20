using System.Diagnostics;

namespace Orbweaver
{
    // CB-514: environment for the tmux processes THIS code starts, set per async flow and never on
    // the process. The real-tmux integration tests need TMUX_TMPDIR (and a scratch HOME) so the
    // desk's `-L orbweaver` socket and any default server live in a scratch directory, never the
    // user's. Setting them on the process would leak into every other test class that starts tmux
    // in parallel; an AsyncLocal flows into the awaited code and the Task.Run calls of the one
    // test that set it and nowhere else. Nothing sets it in the app, so production behaviour is
    // unchanged: Apply does nothing when no scope is open.
    internal static class TmuxChildEnv
    {
        private static readonly AsyncLocal<IReadOnlyDictionary<string, string?>?> Current = new();

        // A null value removes the variable from the child.
        internal static IDisposable Use(IReadOnlyDictionary<string, string?> overrides)
        {
            var before = Current.Value;
            Current.Value = overrides;
            return new Scope(before);
        }

        internal static void Apply(ProcessStartInfo psi)
        {
            if (Current.Value is not { } overrides) return;
            foreach (var (name, value) in overrides)
            {
                if (value is null) psi.Environment.Remove(name);
                else psi.Environment[name] = value;
            }
        }

        private sealed class Scope(IReadOnlyDictionary<string, string?>? before) : IDisposable
        {
            public void Dispose() => Current.Value = before;
        }
    }
}
