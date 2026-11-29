using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orbweaver
{
    // How the stored value is wrapped on its way to disk. A seam so both arms are
    // testable on both runners (the DPAPI one only runs on Windows).
    internal interface IMuseSecretWrap
    {
        string Kind { get; }
        string? Wrap(string plain);
        string? Unwrap(string wrapped);
    }

    // Unix: the file itself is the protection (0600 from the first byte, see
    // OwnerOnlyFile), so the value is stored as is.
    internal sealed class MusePlainWrap : IMuseSecretWrap
    {
        public string Kind => "plain";
        public string? Wrap(string plain) => plain;
        public string? Unwrap(string wrapped) => wrapped;
    }

    // DPAPI, CurrentUser: only this Windows account on this machine can unwrap.
    [SupportedOSPlatform("windows")]
    internal sealed class MuseDpapiWrap : IMuseSecretWrap
    {
        internal static readonly byte[] Entropy = "orbweaver-muse-signin-v1"u8.ToArray();
        public string Kind => "dpapi";

        public string? Wrap(string plain)
        {
            try { return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { return null; }
        }

        public string? Unwrap(string wrapped)
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(wrapped), Entropy, DataProtectionScope.CurrentUser)); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
        }
    }

    // The one cookie Muse needs, on this machine only. A file of its own in the
    // settings directory, never settings.json (ordinary preferences, read by half
    // the app). Deliberately NOT the macOS Keychain: an item there is re-prompted
    // for after every upgrade, on a menu-bar app with nowhere to show the prompt,
    // which is the CB-301 freeze.
    internal sealed class MuseCookieStore : IMuseCookieStore
    {
        private sealed record Stored(int Version, string Wrap, string Value, DateTime? ExpiresUtc, string Source, DateTime ImportedUtc);

        private readonly object _gate = new();
        private readonly string _path;
        private readonly IMuseSecretWrap _wrap;
        private readonly Func<DateTime> _utcNow;

        internal MuseCookieStore(string directory, IMuseSecretWrap wrap, Func<DateTime> utcNow)
        {
            _path = Path.Combine(directory, SecretFiles.MuseSignIn);
            _wrap = wrap;
            _utcNow = utcNow;
        }

        [ExcludeFromCodeCoverage] // picks by OS; each arm is covered through the constructor above
        internal static MuseCookieStore Default() => new(OrbweaverSettings.Directory,
            OperatingSystem.IsWindows() ? new MuseDpapiWrap() : new MusePlainWrap(), () => DateTime.UtcNow);

        // The stored record if there is one this machine can read. A file written under
        // the other wrap (a profile copied between machines or operating systems)
        // cannot be read here: nothing stored, not an error.
        private Stored? Read()
        {
            if (!File.Exists(_path)) return null;
            var s = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_path));
            return s is null || s.Version != 1 || s.Wrap != _wrap.Kind || string.IsNullOrEmpty(s.Value) ? null : s;
        }

        // Answers without unwrapping, so DPAPI is not asked to decrypt the secret just
        // to say yes or no.
        public bool HasSignIn()
        {
            lock (_gate)
            {
                try { return Read() is not null; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
            }
        }

        public MuseSignInInfo? Peek()
        {
            lock (_gate)
            {
                try { return Read() is { } s ? new MuseSignInInfo(s.ExpiresUtc, s.ImportedUtc, s.Source) : null; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
            }
        }

        public MuseSignIn? Load()
        {
            lock (_gate)
            {
                try
                {
                    if (Read() is not { } s) return null;
                    var plain = _wrap.Unwrap(s.Value);
                    return string.IsNullOrEmpty(plain) ? null : new MuseSignIn(plain, s.ExpiresUtc, s.Source, s.ImportedUtc);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    return null;
                }
            }
        }

        public MuseSaveOutcome Save(MuseSignIn candidate)
        {
            if (!MuseCookies.IsCookieValue(candidate.HatchSess)) return MuseSaveOutcome.RefusedEmpty;
            if (candidate.ExpiresUtc is { } e && e <= _utcNow()) return MuseSaveOutcome.RefusedExpired;
            lock (_gate)
            {
                var wrapped = _wrap.Wrap(candidate.HatchSess);
                if (string.IsNullOrEmpty(wrapped)) return MuseSaveOutcome.RefusedEmpty;
                var json = JsonSerializer.Serialize(new Stored(1, _wrap.Kind, wrapped,
                    candidate.ExpiresUtc, candidate.Source, candidate.ImportedUtc));
                try { OwnerOnlyFile.WriteAllText(_path, json); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return MuseSaveOutcome.RefusedUnwritable; }
                return MuseSaveOutcome.Saved;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                try { File.Delete(_path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
