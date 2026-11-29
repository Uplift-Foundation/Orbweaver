using System;

namespace Orbweaver
{
    // CB-521 round 2: what the relay (a phone) and the peer link (a remote Buddy) serve a Muse chat from.
    // One headless thread per chat, shared by every holder and counted; see MuseRemoteThread. This file is the
    // interface only, pushed first so the peer side can build against it with a fake.
    internal interface IMuseRemoteHost
    {
        // This desk can serve a Muse chat right now: Muse is enabled and signed in, and a gateway is open.
        bool Available { get; }

        // The desk's one send gate, asked now: ReplyEnabled for Muse (Settings "Replying from Orbweaver").
        // `muse_send` on the relay and `muse.send` on the peer link are this value, not a second read.
        bool SendEnabled { get; }

        // The thread for a chat or task key (muse:main, muse:<id>, muse:task:<id>), held until the caller calls
        // Release() on it. Null when unavailable or when the key is not a Muse row.
        MuseRemoteThread? Acquire(string key);
    }
}
