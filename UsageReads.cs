namespace Orbweaver
{
    // CB-505 (frames-v19 usage_resend): "a usage read finished and its readings have been applied". Raised AFTER
    // the readings reached the relay's usage tracker (AccountOrbs.Apply once the orbs own the poll, HeadlessUsage
    // before the unlock), so a phone that asked for a refresh is sent a frame that already carries the new
    // reading, and never one raised for an icon bundle that merely finished building. One static event because
    // the pump has two owners across the unlock and the relay should not have to follow it.
    internal static class UsageReads
    {
        internal static event Action Applied = delegate { };

        internal static void RaiseApplied() => Applied();
    }
}
