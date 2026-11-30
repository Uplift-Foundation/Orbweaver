using System;
using System.Diagnostics;

namespace Orbweaver
{
    // CB-424: orbs took 7 to 20 s to appear on the Windows PC and the slow-phase
    // log (SlowPhase) named only the phases over a second, which left the launch's
    // own gaps unexplained. This writes one line per step from process start to
    // the first orb window shown, so a launch can be read end to end.
    //
    // Limited to startup on purpose: it stops after the second scan has applied
    // and an orb has been shown (or after MaxLines), so a running app
    // writes nothing more. Lines hold step names and millisecond offsets, never
    // a path, a title or a command line.
    internal sealed class StartupTimeline
    {
        internal const int MaxLines = 120;

        private readonly Func<double> _sinceProcessStart;
        private readonly Action<string> _sink;
        private readonly object _gate = new();
        private int _lines;
        private int _applies;
        private bool _orbShown;

        internal StartupTimeline(Func<double> sinceProcessStart, Action<string> sink)
        {
            _sinceProcessStart = sinceProcessStart;
            _sink = sink;
        }

        internal static StartupTimeline Default { get; } = new(
            () =>
            {
                try { return (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds; }
                catch { return 0; }
            },
            DiagnosticsLog.Write);

        internal bool Finished
        {
            get { lock (_gate) return _lines >= MaxLines || (_applies >= 2 && _orbShown); }
        }

        // Thread-safe: the steps come from the UI thread and the scan's worker.
        internal void Mark(string step)
        {
            lock (_gate)
            {
                if (_lines >= MaxLines || (_applies >= 2 && _orbShown)) return;
                _lines++;
                _sink($"startup: +{(long)_sinceProcessStart()} ms {step}");
            }
        }

        // A step that can land after the timeline has ended (a cloud account's
        // first poll is staggered by seconds), so it is written for the first
        // MaxLateLines calls of the process whatever the timeline's state.
        internal const int MaxLateLines = 12;
        private int _late;

        internal void MarkLate(string step)
        {
            lock (_gate)
            {
                if (_late >= MaxLateLines) return;
                _late++;
                _sink($"startup: +{(long)_sinceProcessStart()} ms {step}");
            }
        }

        // A scan apply finished. The timeline covers the first two, so an orb that
        // only shows on the second scan (seen once on the Windows PC) is in it, and
        // ends once an orb has also shown.
        internal void ApplyDone()
        {
            lock (_gate)
            {
                // Written before the count moves, so the line that ends the
                // timeline is itself in it.
                Mark($"apply #{_applies + 1} done");
                _applies++;
            }
        }

        internal void OrbShown(int orbsSoFar)
        {
            // Written before the flag is set, so the line that ends the timeline
            // is itself in it (on the third apply the flag alone silences Mark).
            Mark($"orb window shown (#{orbsSoFar})");
            lock (_gate) _orbShown = true;
        }
    }
}
