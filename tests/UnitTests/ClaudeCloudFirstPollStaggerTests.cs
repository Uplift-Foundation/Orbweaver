using System;
using Orbweaver;
using Xunit;

namespace UnitTests
{
    // CB-424: on the Windows PC the 2nd to 4th Claude account's orbs came 3 s apart
    // because each account's first poll waited 3 s per index, for a Keychain prompt
    // Windows does not have.
    public class ClaudeCloudFirstPollStaggerTests
    {
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(6)]
        public void On_Windows_no_account_waits_before_its_first_poll(int index)
        {
            Assert.Equal(TimeSpan.Zero, ClaudeCloudSessions.FirstPollStagger(index, onWindows: true));
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(1, 3)]
        [InlineData(4, 12)]
        public void Elsewhere_accounts_keep_the_three_second_Keychain_stagger(int index, int seconds)
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds), ClaudeCloudSessions.FirstPollStagger(index, onWindows: false));
        }
    }
}
