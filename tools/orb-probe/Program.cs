using Orbweaver;

// CB-437: drives an orb's right-click menu in the running app, where synthetic input cannot open one. The app
// must have been started with ORBWEAVER_ORB_MENU_TEST_HOOKS=1 (OrbTestHooks); run this inside the same user session.
//
//   orb-probe menu  <key>                 every top-level row: header, visible, enabled, tooltip
//   orb-probe click <key> <header|end>    click a row through the app's own Click handler; on End it then
//                                         prints the row's text each time it changes until it is final
//                                         (anything but "Ending on …", or the orb gone) or 45 s
//   orb-probe read  <key> [header|end]    the row now (default: the End row)
//   orb-probe watch <key> [seconds]       read the End row until it stops saying "Ending on …" (default 40 s),
//                                         printing each wording it passes through
//   orb-probe close <key>                 the menu closing (releases a held "Couldn't end: …")
//
// <key> is the orb's session key or a substring naming exactly one orb. Exit 0 when the app answered ok, 1 when
// it refused, 2 when it did not answer (hooks off, app not running, or another settings directory).
var dir = OrbProbeClient.SettingsDir(Environment.GetEnvironmentVariable);
var verb = args.Length > 0 ? args[0] : "";
var key = args.Length > 1 ? args[1] : "";
var wait = TimeSpan.FromSeconds(10);
var poll = TimeSpan.FromMilliseconds(200);

if (verb is not ("menu" or "click" or "read" or "watch" or "close") || key.Length == 0)
{
    Console.Error.WriteLine("usage: orb-probe menu|click|read|watch|close <key> [header|seconds]");
    return 2;
}

if (verb == "watch")
{
    var until = DateTime.UtcNow + TimeSpan.FromSeconds(args.Length > 2 && int.TryParse(args[2], out var s) ? s : 40);
    string? last = null;
    while (DateTime.UtcNow < until)
    {
        var a = await OrbProbeClient.SendAsync(dir, "read", key, "end", wait, poll);
        if (a is null) { Console.Error.WriteLine("no answer"); return 2; }
        var header = OrbProbeClient.HeaderOf(a);
        if (header != last) { Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {header}"); last = header; }
        if (OrbProbeClient.Settled(header)) return 0;
        await Task.Delay(poll);
    }
    Console.Error.WriteLine("still working at the deadline");
    return 1;
}

var header2 = args.Length > 2 ? args[2] : "end";
var answer = await OrbProbeClient.SendAsync(dir, verb, key, header2, wait, poll);
if (answer is null) { Console.Error.WriteLine("no answer: is the app running with ORBWEAVER_ORB_MENU_TEST_HOOKS=1 and this settings directory?"); return 2; }
Console.WriteLine(answer);
if (!answer.Contains("\"ok\":true", StringComparison.Ordinal)) return 1;

if (verb == "click" && header2.Equals("end", StringComparison.OrdinalIgnoreCase))
{
    var id = System.Text.Json.JsonDocument.Parse(answer).RootElement.GetProperty("id").GetString()!;
    var last = await OrbProbeClient.AwaitFinalAsync(dir, id, TimeSpan.FromSeconds(45), poll, Console.WriteLine);
    if (last is null) { Console.Error.WriteLine("no final state before the deadline"); return 1; }
    return last.Contains("\"timed_out\":true", StringComparison.Ordinal) ? 1 : 0;
}
return 0;
