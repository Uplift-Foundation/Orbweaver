using System.Collections.Generic;
using Orbweaver;
using Xunit;

namespace UnitTests
{
    public class StartupTimelineTests
    {
        private static (StartupTimeline Timeline, List<string> Lines) Make(double[] clock)
        {
            var lines = new List<string>();
            var i = 0;
            return (new StartupTimeline(() => clock[i++ % clock.Length], lines.Add), lines);
        }

        [Fact]
        public void A_step_is_written_with_its_offset_from_process_start()
        {
            var (t, lines) = Make([1234.9]);
            t.Mark("first scan requested");
            Assert.Equal(["startup: +1234 ms first scan requested"], lines);
        }

        [Fact]
        public void It_covers_orbs_shown_on_the_second_scan_and_stops_after_it()
        {
            var (t, lines) = Make([1]);
            t.ApplyDone();
            t.OrbShown(1);
            Assert.False(t.Finished);
            t.OrbShown(2);
            t.ApplyDone();
            Assert.True(t.Finished);
            var written = lines.Count;
            t.Mark("later step");
            t.OrbShown(3);
            Assert.Equal(written, lines.Count);
            Assert.Contains("orb window shown (#2)", lines[^2]);
            Assert.Contains("apply #2 done", lines[^1]);
        }

        [Fact]
        public void An_orb_first_shown_after_two_applies_is_written_and_ends_the_timeline()
        {
            // The Windows PC's launch showed its first orb on the third scan.
            var (t, lines) = Make([1]);
            t.ApplyDone();
            t.ApplyDone();
            Assert.False(t.Finished);
            t.OrbShown(1);
            Assert.Contains("orb window shown (#1)", lines[^1]);
            Assert.True(t.Finished);
        }

        [Fact]
        public void A_late_step_is_written_after_the_timeline_ends_up_to_MaxLateLines()
        {
            var (t, lines) = Make([1]);
            t.ApplyDone();
            t.ApplyDone();
            t.OrbShown(1);
            Assert.True(t.Finished);
            var written = lines.Count;
            for (var n = 0; n < StartupTimeline.MaxLateLines + 5; n++) t.MarkLate("cloud account published");
            Assert.Equal(written + StartupTimeline.MaxLateLines, lines.Count);
        }

        [Fact]
        public void It_writes_at_most_MaxLines()
        {
            var (t, lines) = Make([1]);
            for (var n = 0; n < StartupTimeline.MaxLines + 10; n++) t.Mark("step");
            Assert.Equal(StartupTimeline.MaxLines, lines.Count);
            Assert.True(t.Finished);
        }
    }
}
