using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Orbweaver
{
    // The sign-in block of the Muse group (CB-521). Its own file, beside the rest of
    // the Muse rows, so the sign-in and the switches can change without touching one
    // another. Everything that decides anything lives in MuseSignInController; this
    // only lays out boxes and buttons and mirrors the controller's status line.
    //
    // Nothing here holds a secret past a click. The code box is cleared as soon as a
    // code is submitted, and the paste box as soon as an import is. What is typed
    // survives a Rebuild() (the settings window rebuilds its rows on many events), so
    // a rebuild mid-sign-in does not eat the email address or the code.
    internal sealed partial class SettingsWindow
    {
        internal const string MuseContactName = "Muse email or phone";
        internal const string MuseSendCodeName = "Send Muse sign-in code";
        internal const string MuseCodeName = "Muse sign-in code";
        internal const string MuseSignInName = "Sign in to Muse";
        internal const string MuseResendName = "Resend Muse sign-in code";
        internal const string MuseOtherWaysName = "Other ways to sign in";
        internal const string MusePasteName = "Muse sign-in to paste";
        internal const string MuseImportPasteName = "Import pasted Muse sign-in";
        internal const string MuseChooseFileName = "Choose a Muse cookies file";
        internal const string MuseStatusName = "MuseSignInStatus";

        // The seams a test replaces: how a controller is built (the real one opens
        // the real sign-in store and the real transport; nothing is sent until a
        // button is pressed) and how a cookies file is chosen (a native dialog).
        internal static Func<Action, MuseSignInController> MuseSignInFactory = onSignedIn =>
            new MuseSignInController(new MuseHttp(), SessionManager.MuseStoreFactory(), () => DateTime.UtcNow, onSignedIn,
                post: a => Dispatcher.UIThread.Post(a));

        internal static Func<Control, Task<string?>> MuseFilePicker = PickMuseCookiesFileAsync;

        private MuseSignInController? _museSignIn;
        private TextBlock? _museSignInStatus;
        private string _museContact = "";
        private string _museCode = "";
        private string _musePaste = "";
        private bool _museOtherOpen;

        internal string? MuseSignInStatusText => _museSignInStatus?.Text;

        private MuseSignInController MuseSignIn()
        {
            if (_museSignIn is { } existing) return existing;
            var c = MuseSignInFactory(() => MuseSessions.PollNow());
            // The controller raises Changed through the UI dispatcher (see the factory).
            c.Changed += MuseSignInChanged;
            return _museSignIn = c;
        }

        private void MuseSignInChanged()
        {
            if (_museSignInStatus is not null && _museSignIn is { } c && _museSignInStatus.Text != c.Status)
                _museSignInStatus.Text = c.Status;
            Rebuild();
        }

        // "Signed in, expires 27 Dec" / "Not signed in".
        internal static string MuseSignInSummary(MuseSignIn? signIn) => signIn switch
        {
            null => "Not signed in to Muse.",
            { ExpiresUtc: { } e } => "Signed in to Muse until " + e.ToLocalTime().ToString("d MMM yyyy") + ".",
            _ => "Signed in to Muse (expiry unknown).",
        };

        private static Button MuseButton(string content, string automationName)
        {
            var b = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(b, automationName);
            return b;
        }

        internal Control[] MuseSignInRows()
        {
            var c = MuseSignIn();
            // The first row is the summary line. MuseRows() leaves it out, because its own
            // status line says the same with the link state, so it relies on this order.
            var rows = new List<Control>
            {
                NoteRow(Note(MuseSignInSummary(c.Store.Load()))),
            };

            var contact = new TextBox { Text = _museContact, Watermark = "you@example.com or phone", Width = 240, IsEnabled = !c.Busy };
            AutomationProperties.SetName(contact, MuseContactName);
            contact.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) _museContact = contact.Text ?? ""; };
            rows.Add(Row("Email or phone", contact, "Muse emails or texts a one-time code. No password is asked for or kept."));

            var send = MuseButton(c.CodeRequested ? "Send a new code" : "Send code", MuseSendCodeName);
            send.IsEnabled = !c.Busy;
            send.Click += (_, _) => _ = OnMuseSendCodeAsync();
            rows.Add(Row("", send));

            if (c.CodeRequested)
            {
                var code = new TextBox { Text = _museCode, Watermark = "123456", Width = 120, IsEnabled = !c.Busy };
                AutomationProperties.SetName(code, MuseCodeName);
                code.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) _museCode = code.Text ?? ""; };
                rows.Add(Row("Code", code));

                var signIn = MuseButton("Sign in", MuseSignInName);
                signIn.Classes.Add("accent");
                signIn.IsEnabled = !c.Busy;
                signIn.Click += (_, _) => _ = OnMuseConfirmAsync();
                var resend = MuseButton("Resend", MuseResendName);
                resend.IsEnabled = !c.Busy;
                resend.Click += (_, _) => _ = OnMuseResendAsync();
                rows.Add(Row("", new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { signIn, resend },
                }));
            }

            _museSignInStatus = Note(c.Status);
            _museSignInStatus.Name = MuseStatusName;
            rows.Add(NoteRow(_museSignInStatus));

            rows.AddRange(MuseOtherWaysRows(c));
            return rows.ToArray();
        }

        private IEnumerable<Control> MuseOtherWaysRows(MuseSignInController c)
        {
            var header = new Avalonia.Controls.Primitives.ToggleButton
            {
                Classes = { "settings-disclosure" },
                Cursor = new Cursor(StandardCursorType.Hand),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(14, 4, 0, 4),
                IsChecked = _museOtherOpen,
                Content = new TextBlock { Text = MuseOtherWaysName, FontSize = 12, Opacity = 0.85 },
            };
            AutomationProperties.SetName(header, MuseOtherWaysName);
            yield return header;

            var paste = new TextBox
            {
                Text = _musePaste, Watermark = "hatch_sess value, cookie line, or cookies.txt contents",
                Width = 240, AcceptsReturn = false, IsEnabled = !c.Busy,
            };
            AutomationProperties.SetName(paste, MusePasteName);
            paste.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) _musePaste = paste.Text ?? ""; };
            var importPaste = MuseButton("Import", MuseImportPasteName);
            importPaste.IsEnabled = !c.Busy;
            importPaste.Click += (_, _) => _ = OnMuseImportPasteAsync();
            var file = MuseButton("Choose cookies file...", MuseChooseFileName);
            file.IsEnabled = !c.Busy;
            file.Click += (_, _) => _ = OnMuseImportFileAsync(file);

            var help = NoteRow(Note(MuseCookieSources.PasteHint));
            var pasteRow = Row("Paste", paste);
            var importRow = Row("", importPaste);
            var fileRow = Row("File", file);
            var hidden = new[] { help, pasteRow, importRow, fileRow };
            void Sync() { foreach (var r in hidden) r.IsVisible = header.IsChecked == true; }
            Sync();
            header.Click += (_, _) => { _museOtherOpen = header.IsChecked == true; Sync(); };
            foreach (var r in hidden) yield return r;
        }

        internal async Task OnMuseSendCodeAsync()
        {
            await MuseSignIn().RequestCodeAsync(_museContact, CancellationToken.None);
            Rebuild();
        }

        internal async Task OnMuseResendAsync()
        {
            await MuseSignIn().ResendAsync(CancellationToken.None);
            Rebuild();
        }

        internal async Task OnMuseConfirmAsync()
        {
            var code = _museCode;
            _museCode = "";                 // never kept past the click
            await MuseSignIn().ConfirmAsync(code, CancellationToken.None);
            Rebuild();
        }

        internal async Task OnMuseImportPasteAsync()
        {
            var text = _musePaste;
            _musePaste = "";
            await MuseSignIn().ImportPasteAsync(text, CancellationToken.None);
            Rebuild();
        }

        internal async Task OnMuseImportFileAsync(Control owner)
        {
            var path = await MuseFilePicker(owner);
            if (path is null) return;       // cancelled: nothing to say
            await MuseSignIn().ImportFileAsync(path, CancellationToken.None);
            Rebuild();
        }

        [ExcludeFromCodeCoverage] // a native file dialog; the seam above is what tests replace
        private static async Task<string?> PickMuseCookiesFileAsync(Control owner)
        {
            var storage = TopLevel.GetTopLevel(owner)?.StorageProvider;
            if (storage is null) return null;
            var result = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a cookies file",
                AllowMultiple = false,
            });
            return result.Count == 0 ? null : result[0].TryGetLocalPath();
        }
    }
}
