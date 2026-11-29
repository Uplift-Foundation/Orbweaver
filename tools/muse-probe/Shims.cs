namespace Orbweaver
{
    // MuseGateway and MuseWebSocket log through the app's diagnostics.log, which
    // drags in CrashLog. The probe is a console program: its lines go to stderr.
    internal static class DiagnosticsLog
    {
        internal static void Write(string line) => Console.Error.WriteLine(line);
    }
}
