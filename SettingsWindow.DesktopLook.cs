using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Orbweaver
{
    // The Claude Desktop "look" controls of Settings (CB-598): per profile, a live
    // preview of the look, a state line, one switch per layer and Re-apply. Its own
    // file, like Muse's and Paperclip's; SettingsWindow.cs only mounts the card
    // (DesktopLookCard) and ticks it.
    //
    // Everything shown is read from, and written to, the look file's own text:
    // the preview parses what DesktopLookFiles.LookJson would write for the
    // profile now, the switches change the stored layers and rewrite the file
    // through DesktopLookWriter, and the state line is a DesktopLookReading put
    // into words. Colour and logo are not edited here: they have one editor each
    // already (the profile's colour picker above, the usage orb's editor for a
    // linked account), and a second would be a second answer for one question
    // (see AccountLookSource). The preview follows them on the next tick.
    internal sealed partial class SettingsWindow
    {
        internal const string LookReapplyName = "Re-apply look";
        internal const string LookHeading = "Look";
        internal const string LookPreviewNote =
            "The preview is drawn from the look file Orbweaver writes. Where a layer is off it shows a stand-in for the app's own colours.";

        internal static IDesktopLookStateSource LookStateSource { get; set; } = new DiskDesktopLookStateSource();

        // A test seam: the page is only drawn where Claude Desktop exists.
        internal static Func<bool> LookPlatformSupported { get; set; } = () => DesktopLookPlatform.Supported;

        private string _lookKey = "";
        private readonly Dictionary<string, string> _lookNotes = new(StringComparer.Ordinal);

        // The card for the profiles, or null where it cannot exist (no Claude
        // Desktop on the platform) or there is no profile to show.
        internal Control? DesktopLookCard()
        {
            _lookKey = "";
            if (!LookPlatformSupported()) return null;

            var profiles = LookProfiles();
            if (profiles.Count == 0) return null;

            _lookKey = DesktopLookKey(profiles);
            var rows = new List<Control>();
            foreach (var profile in profiles) rows.AddRange(DesktopLookRows(profile));
            rows.Add(NoteRow(Note(LookPreviewNote)));
            return Card(rows.ToArray());
        }

        // A test seam: the profiles the tray scan last published. A background
        // refresh from anywhere republishes the snapshot, so a test that needs a
        // fixed set of profiles hands the page its own.
        internal static Func<IReadOnlyList<ProfileView>> LookProfilesSource { get; set; } =
            () => ClaudeDesktopManager.Snapshot.Profiles;

        private static IReadOnlyList<ProfileView> LookProfiles() =>
            LookProfilesSource()
                .Where(p => DesktopLookPaths.IsProfileId(Path.GetFileName(p.Directory)))
                .ToList();

        private static DesktopLookEntry LookEntry(ProfileView profile) =>
            DesktopLookWriter.EntriesFor(new[] { profile }, AccountOrbIcons.IconsDirectory, DesktopLookLayerStore.For).Single();

        // What changes under the user's hands: the look the file would hold (name,
        // colour, logo and layers all feed it) and the state reading's words.
        internal static string DesktopLookKey(IReadOnlyList<ProfileView> profiles) =>
            string.Join("\n", profiles.Select(p =>
                DesktopLookFiles.LookJson(LookEntry(p)) + "|" + DesktopLookStateText.For(LookStateSource.Read(p)).Text));

        // Called from OnStatusTick.
        private void TickDesktopLook()
        {
            if (_lookKey != "" && DesktopLookKey(LookProfiles()) != _lookKey) Rebuild();
        }

        internal Control[] DesktopLookRows(ProfileView profile)
        {
            var id = Path.GetFileName(profile.Directory);
            var entry = LookEntry(profile);
            var layers = entry.Layers ?? new DesktopLookLayers();
            var rows = new List<Control>();

            rows.Add(NoteRow(new TextBlock
            {
                Text = LookHeading + ": " + entry.Look.Name,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold
            }));

            if (DesktopLookPreview.Parse(DesktopLookFiles.LookJson(entry)) is { } view)
            {
                rows.Add(NoteRow(PreviewPair(view, id)));
            }

            rows.AddRange(ColourRows(profile, id, entry));

            var line = DesktopLookStateText.For(LookStateSource.Read(profile));
            var state = Note(line.Text);
            state.Name = "LookState-" + id;
            state.Foreground = new SolidColorBrush(Color.Parse(line.Tone switch
            {
                DesktopLookTone.Good => "#4FA86B",
                DesktopLookTone.Warning => "#E0A030",
                _ => "#8A8F98"
            }));
            rows.Add(NoteRow(state));
            if (line.Detail is { Length: > 0 } detail) rows.Add(NoteRow(Note(detail)));

            foreach (var (key, label, help) in DesktopLookLayerStore.Layers)
            {
                var layerKey = key;
                rows.Add(Row(label, Switch(DesktopLookLayerStore.IsOn(layers, key),
                    on => OnDesktopLookLayer(profile, layerKey, on)), help));
            }

            var reapply = new Button { Content = "Re-apply", HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(reapply, LookReapplyName);
            reapply.Click += (_, _) => ReapplyDesktopLook(profile);
            var hint = "Writes this profile's look file again. A change takes effect in the next session; "
                + "the state line above describes the last one.";
            rows.Add(Row("", reapply, hint));

            if (_lookNotes.TryGetValue(id, out var note)) rows.Add(NoteRow(Note(note)));
            return rows.ToArray();
        }

        // A switch flipped: stored on the profile, then the file is rewritten so
        // the next session reads it.
        internal void OnDesktopLookLayer(ProfileView profile, string layer, bool on)
        {
            var id = Path.GetFileName(profile.Directory);
            DesktopLookLayerStore.Set(id, DesktopLookLayerStore.With(DesktopLookLayerStore.For(id), layer, on));
            ReapplyDesktopLook(profile);
        }

        // Rewrites the profile's look file whether or not its text changed (the
        // state file is the mod's and is never touched), and brings the index
        // and the other profiles' files up to date.
        internal void ReapplyDesktopLook(ProfileView profile)
        {
            var id = Path.GetFileName(profile.Directory);
            var failures = new List<Exception>();
            Action<Exception> collect = failures.Add;
            DesktopLookWriter.SyncFailed += collect;
            try
            {
                var entries = DesktopLookWriter.EntriesFor(LookProfiles(), AccountOrbIcons.IconsDirectory, DesktopLookLayerStore.For);
                DesktopLookWriter.Sync(OrbweaverSettings.Directory, entries);
                foreach (var entry in entries.Where(e => e.Id == id))
                    WriteLookFile(DesktopLookPaths.LookFile(OrbweaverSettings.Directory, id), DesktopLookFiles.LookJson(entry));
                _lookNotes[id] = failures.Count == 0
                    ? "The look file was written. The change takes effect in the next session in this profile."
                    : "The look file could not be written: " + failures[0].Message;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _lookNotes[id] = "The look file could not be written: " + e.Message;
            }
            finally
            {
                DesktopLookWriter.SyncFailed -= collect;
            }
            Rebuild();
        }

        // The writer's own atomic write (a temp file in the same folder, then a
        // rename), without its skip-when-unchanged: Re-apply means write.
        private static void WriteLookFile(string path, string content)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        // ---- colour and logo -------------------------------------------------

        private const string LookAuto = "auto";

        // One store, two doors: the picker sets what the profile's own picker and
        // the usage orb's editor set (StoreProfileColour), so a linked profile
        // changes its account's colour, and every profile linked to it follows.
        private IEnumerable<Control> ColourRows(ProfileView profile, string id, DesktopLookEntry entry)
        {
            var settings = OrbweaverSettings.For(id);
            var linkedKey = settings.Account is { Length: > 0 } key ? key : null;
            var options = new List<string> { LookAuto };
            options.AddRange(ClaudeDesktopColors.Names);
            var stored = linkedKey is null ? settings.Color : AccountOrbCustomization.Current(linkedKey)?.Color;
            var selected = Math.Max(0, options.FindIndex(o => string.Equals(o, stored, StringComparison.OrdinalIgnoreCase)));

            var combo = new ComboBox
            {
                ItemsSource = options.Select(n => n == LookAuto
                    ? SwatchItem(LookAuto, ClaudeDesktopColors.For(id, profile.IsDefault))
                    : SwatchItem(n, ClaudeDesktopColors.ByName(n))).ToList(),
                SelectedIndex = selected,
                Name = "LookColour-" + id
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex >= 0) OnLookColourPicked(profile, ChosenProfileColour(options, combo.SelectedIndex));
            };

            string? help = null;
            if (linkedKey is not null)
            {
                var others = AccountLooks.FoldersLinkedTo(linkedKey).Where(f => f != id)
                    .Select(AccountLooks.FolderDisplayName).OrderBy(n => n, StringComparer.Ordinal).ToList();
                help = "This colour belongs to the account " + entry.Look.Name + ". Changing it changes the account's orb"
                    + (others.Count > 0 ? " and " + string.Join(", ", others) + " too." : " too.");
            }
            yield return Row("Colour", combo, help);

            if (linkedKey is not null)
            {
                yield return NoteRow(Note(entry.Logo is null
                    ? "This account has no logo. A logo is set in the account's orb editor."
                    : "The logo is set in the account's orb editor."));
            }
        }

        internal void OnLookColourPicked(ProfileView profile, string? colour)
        {
            var id = Path.GetFileName(profile.Directory);
            StoreProfileColour(id, colour);
            // A linked profile's repaint comes from the account's change event.
            if (LinkedAccount(id) is null) ClaudeDesktopManager.Repaint(id);
            ReapplyDesktopLook(profile);
        }

        // ---- the picture -----------------------------------------------------

        private const double PreviewWidth = 280;
        private const double PreviewHeight = 170;

        private static Control PreviewPair(DesktopLookView view, string id)
        {
            var pair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            pair.Children.Add(PreviewOf(DesktopLookPreview.Compose(view, dark: false), "LookPreviewLight-" + id));
            pair.Children.Add(PreviewOf(DesktopLookPreview.Compose(view, dark: true), "LookPreviewDark-" + id));
            return pair;
        }

        // One mode of the look, drawn the way the scene is: the field is scaled
        // to cover the box and centred (`xMidYMid slice`), the discs and the
        // monogram sit on it by the scene's own numbers, and the conversation is
        // laid over it away from the middle, as the real window keeps it.
        internal static Control PreviewOf(PreviewFrame frame, string name)
        {
            var (scale, offsetX, offsetY) = DesktopLookPreview.Slice(PreviewWidth, PreviewHeight);
            var canvas = new Canvas { Width = PreviewWidth, Height = PreviewHeight, ClipToBounds = true, Name = name };
            canvas.Background = new SolidColorBrush(Color.Parse(frame.Background));

            var accent = Color.Parse(frame.Accent);
            foreach (var disc in frame.Discs)
            {
                var diameter = disc.Radius * 2 * scale;
                var ellipse = new Ellipse
                {
                    Width = diameter,
                    Height = diameter,
                    Fill = new SolidColorBrush(accent),
                    Opacity = disc.Opacity
                };
                Canvas.SetLeft(ellipse, (disc.Cx - disc.Radius) * scale + offsetX);
                Canvas.SetTop(ellipse, (disc.Cy - disc.Radius) * scale + offsetY);
                canvas.Children.Add(ellipse);
            }

            if (frame.Monogram is { } mono)
            {
                var width = DesktopLookPreview.SceneWidth * scale;
                var text = new TextBlock
                {
                    Text = mono.Text,
                    Width = width,
                    TextAlignment = TextAlignment.Right,
                    FontSize = mono.FontSize * scale,
                    FontWeight = FontWeight.Bold,
                    Foreground = new SolidColorBrush(accent),
                    Opacity = mono.Opacity
                };
                Canvas.SetLeft(text, mono.X * scale + offsetX - width);
                Canvas.SetTop(text, mono.Y * scale + offsetY - mono.FontSize * scale * 0.85);
                canvas.Children.Add(text);
            }

            var chat = new StackPanel { Spacing = 6, Width = PreviewWidth - 24 };
            chat.Children.Add(Bubble(frame.User, "You: hello", HorizontalAlignment.Right, "LookBubbleUser"));
            chat.Children.Add(Bubble(frame.Assistant, "Claude: hello", HorizontalAlignment.Left, "LookBubbleAssistant"));
            chat.Children.Add(Bubble(frame.Tool, "Read file", HorizontalAlignment.Left, "LookBubbleTool"));
            Canvas.SetLeft(chat, 12);
            Canvas.SetTop(chat, 10);
            canvas.Children.Add(chat);

            if (frame.Badge is { } badge)
            {
                var row = BadgeRow(badge);
                Canvas.SetLeft(row, 12);
                Canvas.SetTop(row, PreviewHeight - 26);
                canvas.Children.Add(row);
            }

            return canvas;
        }

        private static Border Bubble(PreviewBubble bubble, string text, HorizontalAlignment align, string name) => new()
        {
            Name = name,
            HorizontalAlignment = align,
            Background = new SolidColorBrush(Color.Parse(bubble.Fill)),
            BorderBrush = bubble.Border is { } b ? new SolidColorBrush(Color.Parse(b)) : null,
            BorderThickness = new Thickness(bubble.Border is null ? 0 : 1),
            CornerRadius = new CornerRadius(bubble.Radius * 0.7),
            Padding = new Thickness(bubble.PaddingX * 0.7, bubble.PaddingY * 0.6),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse(bubble.Text))
            }
        };

        private static Control BadgeRow(PreviewBadge badge)
        {
            var colour = new SolidColorBrush(Color.Parse(badge.Colour));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Name = "LookBadge" };
            Control mark = new TextBlock { Text = badge.Initials, FontWeight = FontWeight.Bold, FontSize = 11, Foreground = colour };
            if (badge.Logo is { } path && File.Exists(path))
            {
                try
                {
                    mark = new Image { Source = new Bitmap(path), Height = 14, Width = 14 };
                }
                catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
                {
                    // An unreadable logo falls back to the initials, as the mod's badge does.
                }
            }
            row.Children.Add(mark);
            row.Children.Add(new TextBlock { Text = badge.Name, FontSize = 11, Foreground = colour });
            return row;
        }
    }
}
