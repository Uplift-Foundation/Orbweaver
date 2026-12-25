using System;
using System.Collections.Generic;

namespace Orbweaver
{
    // What a profile's Claude Desktop look is doing, read back from the state
    // file the orbweaver-account-look mod writes (CB-598, look contract v1
    // section 3). One reading per profile, for the Settings page, the overlay
    // rule (CB-599) and the version-change rule (CB-600).
    //
    // Pure: the profile's current app version and its last launch time are
    // arguments, so nothing here reads settings or a clock. Read() is the only
    // part that touches the disk (one file read and its write time); Interpret()
    // is the whole rule over that file's text.
    internal enum DesktopLookStatus
    {
        // No usable state file for this launch: none, empty, half-written,
        // malformed, another contract version or profile, older than the last
        // launch, or not drawn yet. Reason says which.
        WaitingForSession,

        // The file describes another app version than the profile runs now.
        Rechecking,

        // The palette is `wont-paint` or `refused`: this app version does not
        // take the look.
        NotSupported,

        // The palette stands, but an enabled layer was refused; DroppedLayers
        // names each.
        LayerDropped,

        // Drawn, and nothing enabled was refused.
        Applied,
    }

    internal sealed record DesktopLookReading(
        string ProfileId,
        DesktopLookStatus Status,
        // Why, in a sentence a person can read: always set for
        // WaitingForSession and Rechecking, null otherwise.
        string? Reason,
        // The file's `appVersion` (null when the session was not started by
        // the desktop app, or there is no usable file).
        string? AppVersion,
        string? EngineVersion,
        bool Drawn,
        IReadOnlyList<string> Surfaces,
        // Every layer the file names, unknown names and values included.
        IReadOnlyDictionary<string, string> Layers,
        // The enabled layers the engine refused, in the file's order.
        IReadOnlyList<string> DroppedLayers,
        IReadOnlyList<string> Problems,
        // Layer names or values this contract version does not define, kept
        // and reported rather than dropped ("glow=set", "style=shimmering").
        IReadOnlyList<string> Unrecognised,
        // The file's own `at`, when it has a readable one.
        DateTimeOffset? WrittenAt);

    internal static class DesktopLookState
    {
        public const int ContractVersion = 1;

        // Reads `desktop-look/state/<id>.json` under `settingsDirectory`.
        // `currentAppVersion` is the version of the Claude Desktop the profile
        // runs now (null when unknown); `lastLaunch` is when Orbweaver last saw
        // it launched (null when unknown). Never throws for anything the file
        // holds or lacks.
        public static DesktopLookReading Read(
            string settingsDirectory,
            string profileId,
            string? currentAppVersion,
            DateTimeOffset? lastLaunch) =>
            throw new NotImplementedException();

        // The same, under Orbweaver's real settings directory.
        public static DesktopLookReading Read(
            string profileId,
            string? currentAppVersion,
            DateTimeOffset? lastLaunch) =>
            throw new NotImplementedException();

        // The rule itself, over a state file's text (null: no file) and its
        // write time on disk (used only when the file has no readable `at`).
        public static DesktopLookReading Interpret(
            string profileId,
            string? json,
            DateTimeOffset? fileWrittenAt,
            string? currentAppVersion,
            DateTimeOffset? lastLaunch) =>
            throw new NotImplementedException();
    }
}
