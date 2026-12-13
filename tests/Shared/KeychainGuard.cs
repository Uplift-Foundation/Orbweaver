using System.Diagnostics;
using System.Reflection;
using Xunit.Sdk;

// Compiled into every suite that links this file, so linking it is what turns
// the guard on.
[assembly: Orbweaver.TestSupport.NoTemporaryKeychains]

namespace Orbweaver.TestSupport;

// CB-559: fails a test run that creates a temporary keychain on macOS.
//
// On macOS, CertificateRequest.CreateSelfSigned, X509CertificateLoader
// .LoadPkcs12 and X509Certificate2.CopyWithPrivateKey each create a
// `<guid>.keychain` in the per-user temp directory and ask securityd to manage
// it, and so does an SslStream authenticating with a key-bearing certificate.
// A few hundred of them in one `tools/coverage.sh` run crashed securityd five
// times on 13 Dec 2026; every restart locked the login keychain, which meant
// endless "wants to use the login keychain" prompts and iMessage signed out.
// Nothing about that is visible in a test result, so nothing stopped the next
// test from adding one. This does.
//
// Applied to the whole assembly ([assembly: NoTemporaryKeychains]), it looks at
// the temp directory after every test and fails the test during which a
// keychain file appeared, naming the file. Files are matched by name and by
// being created after this process started, so a keychain another program left
// in the same per-user directory earlier is not charged to the suite. Tests
// run in parallel, so the failure lands on the test that finished first after
// the file appeared, which is the right neighbourhood and says so.
//
// It does nothing off macOS, where none of those calls touches a key store.
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class NoTemporaryKeychainsAttribute : BeforeAfterTestAttribute
{
    private readonly string? _directory;
    private readonly ISet<string>? _reported;
    private readonly KeychainWatch? _watch;

    // What xUnit uses: the real temp directory, one process-wide record of
    // what has been charged already.
    public NoTemporaryKeychainsAttribute() { }

    // A scratch directory and a record of its own, so a test of the guard
    // never puts a file where another test's guard would find it.
    internal NoTemporaryKeychainsAttribute(string directory, ISet<string> reported, KeychainWatch watch)
    {
        _directory = directory;
        _reported = reported;
        _watch = watch;
    }

    // Touching the guard starts its watcher, so it is running before the first
    // test's body rather than from its first look.
    public override void Before(MethodInfo methodUnderTest) => _ = (_watch ?? KeychainGuard.Watch);

    public override void After(MethodInfo methodUnderTest)
    {
        var directory = _directory ?? Path.GetTempPath();
        var made = KeychainGuard.TakeNew(directory, _reported ?? KeychainGuard.Reported, _watch ?? KeychainGuard.Watch);
        if (made.Count == 0) return;

        throw new InvalidOperationException(
            $"A temporary keychain was created in {directory} during or just before " +
            $"{methodUnderTest.DeclaringType?.Name}.{methodUnderTest.Name}: {string.Join(", ", made)}. " +
            "On macOS CreateSelfSigned, LoadPkcs12, CopyWithPrivateKey and SslStream with a private key " +
            "are keychain operations and crash securityd in bulk. Use TestCert (BouncyCastle) instead (CB-559).");
    }
}

internal static class KeychainGuard
{
    private static readonly DateTime Started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
    internal static readonly HashSet<string> Reported = [];

    // Started with the process, so a keychain a test makes and disposes inside
    // the test (`using var cert = ...`, the normal pattern) is still seen: the
    // directory scan would find it already gone.
    internal static readonly KeychainWatch Watch = new(Path.GetTempPath());

    // The keychain files in `directory` made at or after `since` that have not
    // been reported yet. Pure over the directory, so a test can point it at a
    // scratch one.
    internal static IReadOnlyList<string> NewIn(string directory, DateTime since, ISet<string> reported)
    {
        var found = new List<string>();

        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*.keychain*"))
        {
            if (Path.GetFileName(path).StartsWith(KeychainWatch.SentinelPrefix, StringComparison.Ordinal)) continue;
            if (File.GetCreationTimeUtc(path) < since) continue;
            if (reported.Add(path)) found.Add(Path.GetFileName(path));
        }

        return found;
    }

    internal static IReadOnlyList<string> TakeNew(string directory, ISet<string> reported, KeychainWatch watch)
    {
        if (!OperatingSystem.IsMacOS()) return [];

        lock (reported)
        {
            // Everything created before this moment is in the drain: FSEvents
            // delivers in order, so waiting for a sentinel's own event first
            // means no earlier keychain event is still in flight.
            watch.Flush(directory);

            // The scan is the backstop for anything the watcher missed; the
            // watcher's names cover what was gone by the time of the scan.
            var found = NewIn(directory, Started, reported).ToList();
            foreach (var name in watch.Drain())
                if (reported.Add(Path.Combine(directory, name))) found.Add(name);
            return found;
        }
    }
}

// Records the name of every keychain file that appears in a directory, as it
// appears, so one deleted a moment later is still on record. A FileSystemWatcher
// is FSEvents on macOS, which delivers a moment after the fact but in order.
// Flush uses that order: it creates a sentinel file and waits for the sentinel's
// own event, after which every keychain created before the flush has been
// delivered. (A process-exit check cannot do this job: under `dotnet test` the
// testhost's exit is not reliable and its exit code is not the run's.)
internal sealed class KeychainWatch : IDisposable
{
    internal const string SentinelPrefix = "cb559-sentinel-";

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _names = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ManualResetEventSlim> _sentinels = new();
    private readonly FileSystemWatcher? _watcher;

    internal KeychainWatch(string directory)
    {
        if (!OperatingSystem.IsMacOS()) return;

        _watcher = new FileSystemWatcher(directory, "*.keychain*") { InternalBufferSize = 64 * 1024 };
        _watcher.Created += (_, e) => Seen(e.Name ?? Path.GetFileName(e.FullPath));
        _watcher.Renamed += (_, e) => Seen(e.Name ?? Path.GetFileName(e.FullPath));
        _watcher.EnableRaisingEvents = true;
    }

    private void Seen(string name)
    {
        if (name.StartsWith(SentinelPrefix, StringComparison.Ordinal))
        {
            if (_sentinels.TryGetValue(name, out var signal)) signal.Set();
            return;
        }

        _names.Enqueue(name);
    }

    // Returns once every keychain created before the call has been recorded, or
    // after the bound if the watcher never answers (then the scan is what is left).
    internal bool Flush(string directory, int boundMs = 2000)
    {
        if (_watcher is null) return true;

        var name = $"{SentinelPrefix}{Guid.NewGuid():N}.keychain";
        using var signal = new ManualResetEventSlim();
        _sentinels[name] = signal;

        try
        {
            File.WriteAllText(Path.Combine(directory, name), "");
            return signal.Wait(boundMs);
        }
        finally
        {
            _sentinels.TryRemove(name, out _);
            try { File.Delete(Path.Combine(directory, name)); } catch (IOException) { }
        }
    }

    internal IReadOnlyList<string> Drain()
    {
        var names = new List<string>();
        while (_names.TryDequeue(out var name)) names.Add(name);
        return names;
    }

    public void Dispose() => _watcher?.Dispose();
}
