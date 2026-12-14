using System.Text.Json;
using Orbweaver;

namespace Orbweaver.Tests
{
    // Two things that turn text nobody controls into things the panel shows,
    // and both fail quietly when they fail.
    //
    // The transcript mapper decides what a conversation *was*, and its failure
    // mode is a message silently missing - a row type it didn't recognise, a
    // filter that caught too much. Nothing on screen says so.
    //
    // The dialog parser is worse. Its output becomes buttons that send
    // keystrokes into a live session, so a mis-parse doesn't show a wrong label,
    // it *presses the wrong thing*. Most of the cases below are attempts to make
    // it do that.
    //
    // **Why the cases live here rather than in Program.cs.**
    // tests/TranscriptTests is a plain console exe with no test SDK reference,
    // so tools/coverage.sh never counted a line of what it verifies:
    // ChatTranscript.cs read 0.5% and CodexTranscript.cs 30% while both were
    // being checked here in detail. tests/UnitTests compiles this file in and
    // runs the identical cases, which puts those lines in the denominator.
    // `dotnet run --project tests/TranscriptTests` still prints the same report,
    // and still takes a file to parse by hand - that half stayed in Program.cs.
    //
    // Every fixture below was confirmed against live output before being written
    // down, which is the only reason they match real output rather than
    // plausible output. The first version of the dialog parser was written
    // against an invented fixture and got the shape wrong three ways.
    internal static class TranscriptSuite
    {
        internal static List<string> RunAll()
        {
            var failures = new List<string>();

            void Check(string name, bool ok, string detail = "")
            {
                if (ok) return;
                failures.Add(detail.Length > 0 ? $"{name}\n      {detail}" : name);
            }

            // CB-353: a mod pane docked beside the chat. Each real capture reads exactly as its
            // hand-cut twin does, and none of the board lands in a form's labels.
            foreach (var (name, screen) in SidePanelFixtures.All)
            {
                var twin = SidePanelFixtures.HandCut(screen);
                Check($"side panel: {name} parses as its hand-cut twin",
                    JsonSerializer.Serialize(ChatTranscript.ParseAskForm(screen)) == JsonSerializer.Serialize(ChatTranscript.ParseAskForm(twin))
                    && JsonSerializer.Serialize(ChatTranscript.ParseDialog(screen)) == JsonSerializer.Serialize(ChatTranscript.ParseDialog(twin))
                    && PaneScreen.Read(screen) == PaneScreen.Read(twin));
            }
            Check("side panel: a form beside the board has its tabs and its Submit row",
                ChatTranscript.ParseAskForm(SidePanelFixtures.FormTwoTabMulti) is { HasSubmitRow: true, Tabs.Count: 3 });
            Check("side panel: the idle board leaves the session at its prompt",
                PaneScreen.Classify(SidePanelFixtures.IdleBoard) == PaneReading.Prompt);
            Cb327Captures.Run(Check);
            Cb330Captures.Run(Check);
            Cb356Captures.Run(Check);
            Cb403Captures.Run(Check);
            Cb527Captures.Run(Check);
            Cb552Captures.Run(Check);
            Cb545Captures.Run(Check);
            Cb412Checks.Run(Check);

            // --- the transcript ---

            // Real row shapes, trimmed of the fields none of this reads.
            const string UserSaid =
                """{"type":"user","uuid":"u1","timestamp":"2026-08-16T10:00:00Z","message":{"role":"user","content":"fix the arrangement test"}}""";

            const string AssistantSaid =
                """{"type":"assistant","uuid":"a1","timestamp":"2026-08-16T10:00:09Z","message":{"role":"assistant","content":[{"type":"text","text":"Fixed the nested-team case."}]}}""";

            const string AssistantThought =
                """{"type":"assistant","uuid":"a2","timestamp":"2026-08-16T10:00:04Z","message":{"role":"assistant","content":[{"type":"thinking","thinking":"The clamp runs before the flip."}]}}""";

            const string AssistantRead =
                """{"type":"assistant","uuid":"a3","timestamp":"2026-08-16T10:00:05Z","message":{"role":"assistant","content":[{"type":"tool_use","name":"Read","input":{"file_path":"/Users/w/Source/Claude-Buddy/OrbArrangement.cs"}}]}}""";

            const string ToolResult =
                """{"type":"user","uuid":"u2","timestamp":"2026-08-16T10:00:06Z","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"1200 lines of file"}]}}""";

            const string SidechainChatter =
                """{"type":"assistant","uuid":"s1","isSidechain":true,"timestamp":"2026-08-16T10:00:07Z","message":{"role":"assistant","content":[{"type":"text","text":"subagent progress"}]}}""";

            const string SystemReminder =
                """{"type":"user","uuid":"u3","timestamp":"2026-08-16T10:00:08Z","message":{"role":"user","content":"<system-reminder>\nremember the thing\n</system-reminder>"}}""";

            const string SlashCommand =
                """{"type":"user","uuid":"u4","timestamp":"2026-08-16T10:00:08Z","message":{"role":"user","content":"<command-name>/clear</command-name>"}}""";

            const string MetaRow =
                """{"type":"user","uuid":"u5","isMeta":true,"timestamp":"2026-08-16T10:00:08Z","message":{"role":"user","content":"hook output"}}""";

            // A picture pasted into the chat panel (see LocalCliChatSession and
            // ChatAttachments), typed into the pane as a caption plus the file's path.
            // This shape — a "text" block carrying Claude Code's own "[Image #1]"
            // placeholder, alongside a sibling "image" block — is transcribed from the
            // real row a live paste produced, not composed here; only the picture's own
            // bytes are swapped for a one-pixel PNG, since the pixels aren't what this
            // tests. The companion "isMeta" row Claude Code also writes alongside it
            // (its own note of the picture's source path, meant for its own bookkeeping
            // rather than the model) is covered separately below.
            const string PastedImage =
                """{"type":"user","uuid":"u6","timestamp":"2026-08-16T10:00:09Z","message":{"role":"user","content":[{"type":"text","text":"[Image #1]cam you see this image?"},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGMAAQAABQABDQottAAAAABJRU5ErkJggg=="}}]}}""";

            const string PastedImageCompanion =
                """{"type":"user","uuid":"u7","isMeta":true,"turnCompanion":true,"timestamp":"2026-08-16T10:00:09Z","message":{"role":"user","content":[{"type":"text","text":"[Image: source: /tmp/claude_buddy_pasted_images/paste-abc123.png]"}]}}""";

            const string PastedImageNoCaption =
                """{"type":"user","uuid":"u8","timestamp":"2026-08-16T10:00:10Z","message":{"role":"user","content":[{"type":"text","text":"[Image #1]"},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGMAAQAABQABDQottAAAAABJRU5ErkJggg=="}}]}}""";

            const string Queued =
                """{"type":"queue-operation","operation":"enqueue","uuid":"q1","timestamp":"2026-08-16T10:00:10Z","content":"and run the tests"}""";

            const string Dequeued =
                """{"type":"queue-operation","operation":"dequeue","uuid":"q2","timestamp":"2026-08-16T10:00:11Z"}""";

            const string Snapshot =
                """{"type":"file-history-snapshot","uuid":"f1","snapshot":{"a":"lots and lots of bytes"}}""";

            var all = ChatTranscript.Map(new[]
            {
                UserSaid, AssistantThought, AssistantRead, AssistantSaid, ToolResult,
                SidechainChatter, SystemReminder, SlashCommand, MetaRow, Queued, Dequeued, Snapshot
            });

            // Five of the twelve rows above are things a person said or watched happen;
            // the other seven are scaffolding, and every one of them has a reason to be
            // dropped listed against it below.
            Check("maps exactly the five displayable rows", all.Count == 5,
                "got " + all.Count + ": " + string.Join(" | ", all.Select(r => r.Turn.Role + ":" + Head(r.Turn.Text))));

            Check("keeps file order", all.Count == 5 && all[0].Turn.Text.StartsWith("fix the")
                && all[3].Turn.Text.StartsWith("Fixed the"));

            Check("user text becomes a user turn",
                all.Any(r => r.Turn.Role == ChatRole.User && r.Turn.Text == "fix the arrangement test"));

            Check("assistant text becomes an assistant turn",
                all.Any(r => r.Turn.Role == ChatRole.Assistant && r.Turn.Text == "Fixed the nested-team case."));

            // Thinking is shown, but as a system line rather than as something the
            // assistant said — the panel styles the two differently and the difference is
            // the point.
            Check("thinking becomes a system turn",
                all.Any(r => r.Turn.Role == ChatRole.System && r.Turn.Text == "The clamp runs before the flip."));

            Check("tool_use is summarised to its basename",
                all.Any(r => r.Turn.Text == "· Read  OrbArrangement.cs"),
                string.Join(" | ", all.Where(r => r.Turn.Role == ChatRole.System).Select(r => r.Turn.Text)));

            Check("queued message is shown",
                all.Any(r => r.Turn.Role == ChatRole.User && r.Turn.Text == "and run the tests"));

            // Each of these has cost a version of this panel a screenful of noise.
            Check("tool_result is dropped", all.All(r => !r.Turn.Text.Contains("1200 lines")));
            Check("sidechain is dropped", all.All(r => r.Turn.Text != "subagent progress"));
            Check("system-reminder is dropped", all.All(r => !r.Turn.Text.Contains("remember the thing")));
            Check("slash command scaffolding is dropped", all.All(r => !r.Turn.Text.Contains("/clear")));
            Check("isMeta row is dropped", all.All(r => r.Turn.Text != "hook output"));
            Check("dequeue adds nothing", all.Count(r => r.Turn.Text.Contains("run the tests")) == 1);

            // A pasted picture: one turn, not two, with the picture's own placeholder
            // gone from the text it rides on.
            var pasted = ChatTranscript.Map(new[] { PastedImage });
            Check("a pasted picture becomes exactly one turn", pasted.Count == 1, "got " + pasted.Count);
            Check("its placeholder is stripped from the caption",
                pasted.Count == 1 && pasted[0].Turn.Text == "cam you see this image?",
                pasted.Count == 1 ? pasted[0].Turn.Text : "");
            Check("its picture decodes to real bytes",
                pasted.Count == 1 && pasted[0].Turn.ImageBytes is { Length: 67 },
                pasted.Count == 1 ? (pasted[0].Turn.ImageBytes?.Length.ToString() ?? "null") : "");

            Check("the companion row Claude Code writes alongside it is dropped, same as any isMeta row",
                ChatTranscript.Map(new[] { PastedImage, PastedImageCompanion })
                    .All(r => !r.Turn.Text.Contains("source:")));

            // A picture pasted with nothing typed: still a turn, just with no caption —
            // the emptiness check that drops a blank text row must not also drop this.
            var pastedBare = ChatTranscript.Map(new[] { PastedImageNoCaption });
            Check("a caption-less picture still produces a turn", pastedBare.Count == 1, "got " + pastedBare.Count);
            Check("its caption is empty rather than the placeholder",
                pastedBare.Count == 1 && pastedBare[0].Turn.Text == "",
                pastedBare.Count == 1 ? pastedBare[0].Turn.Text : "");
            Check("it still carries the picture",
                pastedBare.Count == 1 && pastedBare[0].Turn.ImageBytes is { Length: 67 });

            // The cheap pre-filter and the real mapper have to agree about which rows
            // matter. If IsInteresting ever says no to something MapRow would have mapped,
            // that message is dropped and nothing anywhere reports it.
            foreach (var (row, label) in new[]
                     {
                         (UserSaid, "user"), (AssistantSaid, "assistant text"),
                         (AssistantThought, "thinking"), (AssistantRead, "tool_use"), (Queued, "enqueue")
                     })
            {
                Check($"pre-filter admits {label}", ChatTranscript.IsInteresting(row));
                Check($"pre-filter agrees with mapper for {label}",
                    ChatTranscript.IsInteresting(row) == ChatTranscript.Map(new[] { row }).Count > 0
                    || ChatTranscript.Map(new[] { row }).Count > 0);
            }

            Check("pre-filter rejects a file-history snapshot", !ChatTranscript.IsInteresting(Snapshot));

            // Rows arrive half-written, and Claude Code's format changes between versions.
            // Neither may throw — the panel would stop updating for the life of the process.
            Check("a truncated row is skipped, not thrown",
                ChatTranscript.Map(new[] { """{"type":"assistant","message":{"content":[{"typ""" }).Count == 0);

            Check("an unknown row type is skipped",
                ChatTranscript.Map(new[] { """{"type":"something-new","uuid":"x","payload":42}""" }).Count == 0);

            Check("a row with no message is skipped",
                ChatTranscript.Map(new[] { """{"type":"assistant","uuid":"x"}""" }).Count == 0);

            Check("empty text produces no turn",
                ChatTranscript.Map(new[]
                {
                    """{"type":"assistant","uuid":"x","message":{"content":[{"type":"text","text":"   "}]}}"""
                }).Count == 0);

            // One assistant row routinely carries several blocks, and each is its own row
            // in the panel.
            var multi = ChatTranscript.Map(new[]
            {
                """{"type":"assistant","uuid":"m1","message":{"content":[{"type":"thinking","thinking":"weigh it"},{"type":"tool_use","name":"Bash","input":{"command":"dotnet build --nologo /p:Foo=bar"}},{"type":"text","text":"done"}]}}"""
            });

            Check("one row can become three turns", multi.Count == 3, "got " + multi.Count);
            Check("bash summary collapses whitespace and keeps the command",
                multi.Count == 3 && multi[1].Turn.Text == "· Bash  dotnet build --nologo /p:Foo=bar",
                multi.Count == 3 ? multi[1].Turn.Text : "");

            var longArg = ChatTranscript.Map(new[]
            {
                """{"type":"assistant","uuid":"m2","message":{"content":[{"type":"tool_use","name":"Bash","input":{"command":"echo aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}]}}"""
            });
            Check("a long tool argument is truncated", longArg.Count == 1 && longArg[0].Turn.Text.EndsWith("…")
                && longArg[0].Turn.Text.Length < 70, longArg.Count == 1 ? longArg[0].Turn.Text : "");

            Check("a tool with no recognised argument still names itself",
                ChatTranscript.Map(new[]
                {
                    """{"type":"assistant","uuid":"m3","message":{"content":[{"type":"tool_use","name":"TodoWrite","input":{"todos":[]}}]}}"""
                })[0].Turn.Text == "· TodoWrite");

            // --- the dialog ---

            // These two are transcribed from `tmux capture-pane -p` against a real Claude
            // Code 2.1.233 pane, not composed here. That distinction earned its keep: the
            // first version of this parser was written against an invented fixture with a
            // box around it and a question directly above the options, and it failed on
            // every real dialog — there is no box, and there are lines *below* the options.
            const string BashApproval = """
                 Bash command

                   pid=$$; for i in 1 2 3 4 5 6 7 8; do line=$(ps -o pid=,ppid= -p $pid)
                   Walk the process ancestry of this shell

                 Contains simple_expansion

                 Do you want to proceed?
                 ❯ 1. Yes
                   2. No

                 Esc to cancel · Tab to amend · ctrl+e to explain
                """;

            var bash = ChatTranscript.ParseDialog(BashApproval);
            Check("a real Bash approval parses", bash is not null);
            Check("it finds both options", bash?.Options.Count == 2, "got " + (bash?.Options.Count.ToString() ?? "null"));
            Check("the title is the question", bash?.Title == "Do you want to proceed?", bash?.Title ?? "null");
            Check("labels are the dialog's own words", bash?.Options[1].Label == "No", bash?.Options[1].Label ?? "null");
            Check("keys are the digits to press",
                bash is not null && bash.Options.Select(o => o.Key).SequenceEqual(new[] { "1", "2" }));

            // The footer under the options is the thing that broke reading upward from the
            // bottom, so it gets an assertion of its own rather than only being present in
            // the fixture above.
            Check("a footer below the options doesn't hide them",
                ChatTranscript.ParseDialog(BashApproval + "\n\n\n")?.Options.Count == 2);

            // A plan prompt: the question is separated from the options by a blank line,
            // and the last option carries an indented continuation underneath it.
            const string PlanApproval = """
                   ls -ld /tmp/cb-probe-nonexistent   # expect: No such file or directory

                ╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌
                ────────────────────────────────────────────────────────────────────
                 Claude has written up a plan and is ready to execute. Would you like to proceed?

                 ❯ 1. Yes, and use auto mode
                   2. Yes, manually approve edits
                   3. Tell Claude what to change
                      shift+tab to approve with this feedback

                 ctrl+g to edit in nano · ~/.claude/plans/run-the-shell-command.md
                """;

            var plan = ChatTranscript.ParseDialog(PlanApproval);
            Check("a real plan prompt parses", plan is not null);
            Check("it finds all three options", plan?.Options.Count == 3, "got " + (plan?.Options.Count.ToString() ?? "null"));
            Check("an indented continuation isn't read as a fourth option",
                plan?.Options.Count == 3 && plan.Options[2].Label == "Tell Claude what to change",
                plan?.Options.Count == 3 ? plan.Options[2].Label : "");
            Check("a blank line between question and options doesn't lose the title",
                plan?.Title.StartsWith("Claude has written up a plan") == true, plan?.Title ?? "null");

            // Everything below must refuse rather than guess. A wrong answer here presses a
            // key in a live session.

            Check("an ordinary working pane is not a dialog",
                ChatTranscript.ParseDialog("""
                    ⏺ Fixed the nested-team case.

                    ✻ Cogitated for 37s
                    ────────────────────────────────────────────────────────────────────
                    ❯
                    ────────────────────────────────────────────────────────────────────
                      Opus 5 | ~/probe | 29% | [.claude]
                    """) is null);

            // The important false positive, and the reason the input box is what's tested
            // for: the assistant writes numbered lists all the time. What makes this prose
            // rather than a dialog is that the input box is still drawn below it — a real
            // dialog replaces the box while it is up.
            Check("a numbered list in prose is not a dialog",
                ChatTranscript.ParseDialog("""
                    ⏺ Three things worth doing:

                      1. Extract the geometry
                      2. Add the test
                      3. Delete the old path

                    ────────────────────────────────────────────────────────────────────
                    ❯
                    ────────────────────────────────────────────────────────────────────
                      Opus 5 | ~/probe | 29% | [.claude]
                    """) is null,
                "a numbered list above a live input box must not be read as options");

            Check("a single option is not a dialog", ChatTranscript.ParseDialog("""
                 Do you want to proceed?
                 ❯ 1. Yes
                """) is null);

            // CB-400: `/mobile`'s screen is not a dialog but only Esc closes it, so it
            // reads as one Close option with its rows; the idle prompt after Esc does not.
            Check("an Esc-to-close overlay reads as one Close option carrying its body",
                ChatTranscript.ParseDialog(PaneFixtures.MobileOverlay80x50) is { Body: not null } overlay
                && overlay.Options.Count == 1 && overlay.Options[0].Key == "Escape" && overlay.Options[0].Label == "Close"
                && overlay.Title == "Get the Claude app on your phone");
            Check("the screen after Esc is not an overlay", ChatTranscript.ParseDialog(PaneFixtures.MobileAfterEsc) is null);
            Check("a numbered dialog that also shows the footer is that dialog",
                ChatTranscript.ParseDialog(PaneFixtures.MacModelSwitchDialog + "\n  Esc to close\n") is { Body: null, Options.Count: >= 2 });

            Check("options that don't start at 1 are refused", ChatTranscript.ParseDialog("""
                 Do you want to proceed?
                 ❯ 2. Yes
                   3. No
                """) is null);

            Check("a gap in the numbering is refused", ChatTranscript.ParseDialog("""
                 Do you want to proceed?
                 ❯ 1. Yes
                   2. Maybe
                   4. No
                """) is null);

            Check("an empty screen is refused", ChatTranscript.ParseDialog("") is null);
            Check("whitespace is refused", ChatTranscript.ParseDialog("\n\n   \n") is null);

            // A framed dialog with nothing above the options: the frame is not a question.
            var noQuestion = ChatTranscript.ParseDialog("""
                ╭─────────────╮
                │ ❯ 1. Yes    │
                │   2. No     │
                ╰─────────────╯
                """);
            Check("a frame edge doesn't become the title", noQuestion?.Title == "Waiting for input",
                noQuestion?.Title ?? "null");

            // --- markdown ---

            // The failure mode here is visible rather than silent — you see the asterisks —
            // but the mis-fires are not: a rule that eats `snake_case`, or an unclosed
            // delimiter in a half-streamed reply swallowing the rest of the paragraph.

            static ChatMarkdown.MdBlock[] Blocks(string s) => ChatMarkdown.Parse(s).ToArray();
            static ChatMarkdown.MdSpan[] Spans(string s) => ChatMarkdown.Inline(s).ToArray();

            var spans = Spans("Fixed **the clamp** in `OrbArrangement.cs` — see *why* below.");
            Check("bold is found", spans.Any(s => s.Style == ChatMarkdown.MdStyle.Bold && s.Text == "the clamp"));
            Check("inline code is found",
                spans.Any(s => s.Style == ChatMarkdown.MdStyle.Code && s.Text == "OrbArrangement.cs"));
            Check("italic is found", spans.Any(s => s.Style == ChatMarkdown.MdStyle.Italic && s.Text == "why"));
            Check("delimiters are not in the output", spans.All(s => !s.Text.Contains('*') && !s.Text.Contains('`')));
            Check("nothing is lost", string.Concat(spans.Select(s => s.Text))
                == "Fixed the clamp in OrbArrangement.cs — see why below.");

            // The reason underscores are not emphasis. This is the single most common
            // string in this app's own conversations.
            var snake = Spans("the file_path and session_pid fields");
            Check("underscores are left alone", snake.Length == 1 && snake[0].Style == ChatMarkdown.MdStyle.Normal,
                string.Join(" | ", snake.Select(s => s.Style + ":" + s.Text)));

            // A reply being streamed is half-written by definition.
            var unclosed = Spans("this is **not finished");
            Check("an unclosed delimiter stays literal",
                unclosed.Length == 1 && unclosed[0].Text == "this is **not finished",
                string.Join(" | ", unclosed.Select(s => s.Style + ":" + s.Text)));

            Check("an unclosed backtick stays literal",
                Spans("run `dotnet buil").Single().Text == "run `dotnet buil");

            // Markup inside a code span is text, which is why code is matched first.
            var literal = Spans("write `**bold**` like that");
            Check("markup inside code is literal",
                literal.Any(s => s.Style == ChatMarkdown.MdStyle.Code && s.Text == "**bold**"),
                string.Join(" | ", literal.Select(s => s.Style + ":" + s.Text)));

            Check("bold-italic is three stars",
                Spans("***very***").Single().Style == ChatMarkdown.MdStyle.BoldItalic);

            // Links (CB-284). A link keeps its destination when the launcher
            // would open it; anything else keeps only its label, as plain text.
            static string Show(ChatMarkdown.MdSpan[] s) =>
                string.Join(" | ", s.Select(x => x.Style + ":" + x.Text + (x.Url is null ? "" : "->" + x.Url)));

            var link = Spans("see [the findings](https://example.com/findings) for more");
            Check("a link keeps its label and its url",
                link.Any(s => s.Style == ChatMarkdown.MdStyle.Link && s.Text == "the findings"
                              && s.Url == "https://example.com/findings"),
                Show(link));

            var relative = Spans("see [the findings](docs/openclaw-findings.md) for more");
            Check("a relative link is its label as plain text",
                relative.Length == 1 && relative[0].Style == ChatMarkdown.MdStyle.Normal
                && relative[0].Text == "see the findings for more",
                Show(relative));

            var scheme = Spans("[open](ms-settings:privacy)");
            Check("a non-http scheme is plain text",
                scheme.Length == 1 && scheme[0].Style == ChatMarkdown.MdStyle.Normal && scheme[0].Url is null,
                Show(scheme));

            // File links (CB-363): the three an agent really emitted, home
            // directory replaced. Each stays whole, spaces and parentheses
            // included, and carries its raw destination.
            const string D = "/Users/someone/Documents/GTD/Evidence/01_CASES/X/01_Filings/";
            var f1 = Spans("[Response](vscode://file/" + D + "Opp/1_Response_Opposing_Extension_and_Alternative_Motion.pdf)");
            Check("a vscode://file// link is a link",
                f1.Length == 1 && f1[0].Style == ChatMarkdown.MdStyle.Link && f1[0].Text == "Response"
                && FileLink.TryParse(f1[0].Url)?.Path == D + "Opp/1_Response_Opposing_Extension_and_Alternative_Motion.pdf",
                Show(f1));
            var f2 = Spans("[Stoel's motion](vscode://file" + D + "Stoel_Motion/2026.11.17%20Motion%20for%20Extension%20of%20Time%20(Adoreal-Thompson)%20env14901649.pdf)");
            Check("an encoded link with parentheses is one link",
                f2.Length == 1 && f2[0].Style == ChatMarkdown.MdStyle.Link
                && FileLink.TryParse(f2[0].Url)?.Path == D + "Stoel_Motion/2026.11.17 Motion for Extension of Time (Adoreal-Thompson) env14901649.pdf",
                Show(f2));
            var f3 = Spans("[Checklist](vscode://file/" + D + "Opp/README.md)");
            Check("a vscode://file/ link to a markdown file is a link",
                f3.Length == 1 && f3[0].Style == ChatMarkdown.MdStyle.Link && f3[0].Url!.EndsWith("Opp/README.md"),
                Show(f3));

            var bareUrl = Spans("go to https://example.com/a now");
            Check("a bare url is a link",
                bareUrl.Length == 3 && bareUrl[1].Url == "https://example.com/a",
                Show(bareUrl));

            var trailing = Spans("see https://example.com/a.");
            Check("trailing punctuation is outside the link",
                trailing.Any(s => s.Url == "https://example.com/a") && trailing[^1].Text == ".",
                Show(trailing));

            var parens = Spans("(see https://en.wikipedia.org/wiki/A_(b))");
            Check("balanced parens stay inside the link",
                parens.Any(s => s.Url == "https://en.wikipedia.org/wiki/A_(b)") && parens[^1].Text == ")",
                Show(parens));

            var code = Spans("run `curl https://example.com/a` first");
            Check("a url in code is not a link",
                code.All(s => s.Style != ChatMarkdown.MdStyle.Link),
                Show(code));

            // Blocks.
            var fenced = Blocks("""
                Here is the fix:

                ```csharp
                var x = 1;
                if (x > 0) return;
                ```

                That's it.
                """);

            Check("a fence becomes one code block", fenced.Count(b => b.Kind == ChatMarkdown.MdKind.Code) == 1);
            Check("the code keeps its line breaks",
                fenced.Single(b => b.Kind == ChatMarkdown.MdKind.Code).Text == "var x = 1;\nif (x > 0) return;",
                fenced.Single(b => b.Kind == ChatMarkdown.MdKind.Code).Text.Replace("\n", "\\n"));
            Check("the language is kept",
                fenced.Single(b => b.Kind == ChatMarkdown.MdKind.Code).Marker == "csharp");
            Check("prose around the fence survives",
                fenced.Count(b => b.Kind == ChatMarkdown.MdKind.Paragraph) == 2);

            // Indented code inside an already-indented bubble reads as doubly indented.
            Check("a code block is dedented",
                Blocks("```\n    one\n      two\n```").Single().Text == "one\n  two");

            // A fence that hasn't closed yet is the normal case mid-reply.
            Check("an unclosed fence is still a code block",
                Blocks("```\nvar x = 1;").Single().Kind == ChatMarkdown.MdKind.Code);

            var list = Blocks("""
                Three things:

                - extract the geometry
                - add the test
                - delete the old path
                """);
            Check("bullets become bullet blocks", list.Count(b => b.Kind == ChatMarkdown.MdKind.Bullet) == 3);
            Check("the bullet glyph is not the source dash",
                list.First(b => b.Kind == ChatMarkdown.MdKind.Bullet).Marker == "•");
            Check("bullet text loses its marker",
                list.First(b => b.Kind == ChatMarkdown.MdKind.Bullet).Text == "extract the geometry");

            var ordered = Blocks("4. fourth\n5. fifth");
            Check("an ordered list keeps its own numbering",
                ordered.Length == 2 && ordered[0].Marker == "4." && ordered[1].Marker == "5.",
                string.Join(" | ", ordered.Select(b => b.Marker)));

            Check("a heading is a heading",
                Blocks("## Findings").Single() is { Kind: ChatMarkdown.MdKind.Heading, Text: "Findings", Depth: 2 });

            Check("a hash with no space is not a heading",
                Blocks("#hashtag not a heading").Single().Kind == ChatMarkdown.MdKind.Paragraph);

            // Reflowing a table destroys it; monospace at least keeps the columns.
            var table = Blocks("| a | b |\n| - | - |\n| 1 | 2 |");
            Check("a table is kept verbatim as a table block",
                table.Single().Kind == ChatMarkdown.MdKind.Table && table.Single().Text.Split('\n').Length == 3);

            var box = Blocks("┌───┬───┐\n│ a │ b │\n└───┴───┘");
            Check("a box-drawn table is one verbatim table block",
                box.Single().Kind == ChatMarkdown.MdKind.Table && box.Single().Text.Split('\n').Length == 3);

            var ascii = Blocks("+----+----+\n| id | n  |\n+----+----+\n|  1 | a  |\n+----+----+");
            Check("an ASCII +---+ table is one verbatim table block, borders included",
                ascii.Single().Kind == ChatMarkdown.MdKind.Table && ascii.Single().Text.Split('\n').Length == 5);

            // The GFM spec's own example: no real pipe-less sample exists on the
            // machine this was written on.
            var pipeless = Blocks("foo | bar\n--- | ---\nbaz | bim");
            Check("a pipe table without a leading pipe is a table when a delimiter row follows",
                pipeless.Single().Kind == ChatMarkdown.MdKind.Table && pipeless.Single().Text.Split('\n').Length == 3);

            Check("a lone pipe in prose is not a table",
                Blocks("a | b\nand more prose").Single().Kind == ChatMarkdown.MdKind.Paragraph);

            Check("a lone box glyph line in prose is a paragraph, not a table",
                Blocks("prose\n│ lone\nprose").All(b => b.Kind == ChatMarkdown.MdKind.Paragraph));

            Check("a heading with a pipe over a delimiter row stays a heading",
                Blocks("# a | b\n--- | ---\n1 | 2")[0].Kind == ChatMarkdown.MdKind.Heading);

            var fencedBox = Blocks("```text\n┌─┐\n│a│\n└─┘\n```");
            Check("a fenced box table is a table block",
                fencedBox.Single().Kind == ChatMarkdown.MdKind.Table && fencedBox.Single().Marker == "text");

            Check("a fence with any other line stays code",
                Blocks("```\n┌─┐\nplain\n└─┘\n```").Single().Kind == ChatMarkdown.MdKind.Code);

            Check("a rule draws nothing", Blocks("one\n\n---\n\ntwo").All(b => b.Text != "---"));

            Check("wrapped prose joins into one paragraph",
                Blocks("a line\nand its continuation").Single().Text == "a line and its continuation");

            Check("a blank line separates paragraphs", Blocks("first\n\nsecond").Length == 2);

            Check("empty text is no blocks", Blocks("").Length == 0 && Blocks("   \n  ").Length == 0);

            // --- agent colours ---

            // The property that matters is stability: an agent that changed colour between
            // launches would be worse than every agent sharing one, because the ring would
            // be actively misleading rather than merely uninformative. That rules out
            // string.GetHashCode(), which is randomised per process — a test can't catch
            // that within one process, so the hash is hand-written and pinned below.
            var agents = new[] { "main", "aurora", "nova", "asher", "main-2", "ops", "scribe", "warden" };

            Check("a colour is stable within a run",
                agents.All(a => AgentPalette.HexFor(a) == AgentPalette.HexFor(a)));

            // Pinned. If these change, every agent silently changes colour on upgrade —
            // which is the thing the whole derived-not-stored design exists to prevent. A
            // deliberate change to the palette means updating these on purpose.
            Check("the hash is pinned to known values",
                AgentPalette.HexFor("main") == "#5FBFD7"
                && AgentPalette.HexFor("aurora") == "#D7915F"
                && AgentPalette.HexFor("nova") == "#5F91D7",
                $"main={AgentPalette.HexFor("main")} aurora={AgentPalette.HexFor("aurora")} "
                + $"nova={AgentPalette.HexFor("nova")}");

            // The reason Assign exists: agents whose hashes land on the same anchor must
            // not ship as identical orbs.
            var pair = AgentPalette.Assign(new[] { "warden", "main-3" });
            Check("colliding agents are separated", pair["warden"] != pair["main-3"],
                $"warden={pair["warden"]} main-3={pair["main-3"]}");

            var assigned = AgentPalette.Assign(agents);
            Check("every agent in a set gets a colour", assigned.Count == agents.Length);
            Check("a set's colours are all distinct", assigned.Values.Distinct().Count() == agents.Length,
                string.Join(" ", assigned.Select(kv => kv.Key + "=" + kv.Value)));

            Check("assignment doesn't depend on listing order",
                AgentPalette.Assign(agents.Reverse()).OrderBy(kv => kv.Key).SequenceEqual(
                    assigned.OrderBy(kv => kv.Key)));

            Check("duplicates in the input are harmless",
                AgentPalette.Assign(new[] { "main", "main", "nova" }).Count == 2);

            // Separation has to hold across the wrap: hue 350 and hue 10 are 20 apart.
            static int HueOf(string hex)
            {
                int r = Convert.ToInt32(hex[1..3], 16), g = Convert.ToInt32(hex[3..5], 16), b = Convert.ToInt32(hex[5..7], 16);
                int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
                if (max == min) return 0;
                double h = max == r ? (g - b) / (double)(max - min)
                    : max == g ? 2 + (b - r) / (double)(max - min)
                    : 4 + (r - g) / (double)(max - min);
                return ((int)Math.Round(h * 60) + 360) % 360;
            }

            var hues = assigned.Values.Select(HueOf).ToList();
            var closest = 360;
            for (var a = 0; a < hues.Count; a++)
                for (var b = a + 1; b < hues.Count; b++)
                {
                    var d = Math.Abs(hues[a] - hues[b]) % 360;
                    closest = Math.Min(closest, Math.Min(d, 360 - d));
                }

            // Thirty degrees, not the 45 that dividing the circle by eight suggests:
            // placement starts from wherever each id hashes to rather than from an even
            // grid, so the achievable separation is well below the theoretical one. What
            // matters is that it is a real step — this is the assertion that would have
            // caught the 13° pair a person called "the same colour".
            Check("eight agents are at least 30° apart", closest >= 30,
                $"closest pair is {closest}° apart in {string.Join(",", hues.OrderBy(h => h))}");

            // Separation scales with the count rather than being a fixed number: fewer
            // agents must be spread *further*, not the same distance with gaps left over.
            var three = AgentPalette.Assign(new[] { "one", "two", "three" }).Values.Select(HueOf).ToList();
            var threeClosest = 360;
            for (var a = 0; a < three.Count; a++)
                for (var b = a + 1; b < three.Count; b++)
                {
                    var d = Math.Abs(three[a] - three[b]) % 360;
                    threeClosest = Math.Min(threeClosest, Math.Min(d, 360 - d));
                }

            Check("three agents are spread further than eight", threeClosest >= 55,
                $"closest of three is {threeClosest}°");

            // Crowded, but every one still distinct and nobody dropped.
            var crowd = AgentPalette.Assign(Enumerable.Range(0, 40).Select(n => "agent-" + n));
            Check("forty agents are all handled", crowd.Count == 40);
            Check("forty agents are all distinct", crowd.Values.Distinct().Count() == 40,
                crowd.Values.Distinct().Count().ToString());

            // The whole wheel is in use — not a fixed set of named colours.
            var manyHues = crowd.Values.Select(HueOf).ToList();
            Check("colours are spread across the spectrum",
                manyHues.Any(h => h < 60) && manyHues.Any(h => h is >= 60 and < 180)
                && manyHues.Any(h => h is >= 180 and < 300) && manyHues.Any(h => h >= 300),
                string.Join(",", manyHues.OrderBy(h => h)));

            Check("every colour is a valid #RRGGBB",
                agents.All(a =>
                {
                    var hex = AgentPalette.HexFor(a);
                    return hex.Length == 7 && hex[0] == '#'
                        && hex[1..].All(Uri.IsHexDigit) && hex[1..] == hex[1..].ToUpperInvariant();
                }));

            Check("different agents get different colours",
                agents.Select(AgentPalette.HexFor).Distinct().Count() == agents.Length,
                string.Join(" ", agents.Select(a => a + "=" + AgentPalette.HexFor(a))));

            // Ids that differ only in their last character are the realistic collision:
            // "main", "main-1", "main-2" is exactly the case that made four orbs read "M".
            Check("near-identical ids are well separated",
                new[] { "main", "main-1", "main-2", "main-3" }.Select(AgentPalette.HexFor).Distinct().Count() == 4);

            // Every generated colour sits on Claude Code's own saturation/value surface, so
            // it reads as the same kind of colour as a /color one — see AgentPalette.
            foreach (var agent in agents)
            {
                var hex = AgentPalette.HexFor(agent);
                var r = Convert.ToInt32(hex[1..3], 16);
                var g = Convert.ToInt32(hex[3..5], 16);
                var b = Convert.ToInt32(hex[5..7], 16);

                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));

                // #D75F5F, #5F87D7 and the rest of Claude's palette are all max 215,
                // min 95 — the same numbers these must land on, within rounding.
                Check($"{agent} sits on Claude's palette surface",
                    Math.Abs(max - 215) <= 1 && Math.Abs(min - 95) <= 1,
                    $"{hex} -> max {max}, min {min}");
            }

            Check("an empty id doesn't throw", AgentPalette.HexFor("").StartsWith('#'));

            // --- session kinds ---

            // The mistake this can make is silent and directional: a channel shown as a
            // direct message says a room other people can read is private, and nothing on
            // screen contradicts it. So the unrecognised cases assert Unknown rather than a
            // guess at the commoner of the two.

            static SessionKind Kind(string key, string? chatType = null) =>
                OpenClawSessionKind.From(key, chatType);

            // Real keys, from docs/openclaw-findings.md.
            Check("a cron job is a cron job",
                Kind("agent:main:cron:2f54203e-1c2f-4a1e-9c0e-2b1d8e5a7c31") == SessionKind.Cron);

            Check("cron wins over anything attached to it",
                Kind("agent:main:cron:2f54203e", "direct") == SessionKind.Cron,
                "the key is structural; chatType must not override it");

            Check("an agent's own session is Main",
                Kind("agent:alexis:main") == SessionKind.Main);

            Check("a dashboard session is Main",
                Kind("agent:main:dashboard:9f1c2a3b-4d5e-4f60-8a7b-1c2d3e4f5a6b") == SessionKind.Main
                && Kind("agent:main:dashboard:9f1c2a3b", "direct") == SessionKind.Main);

            // CB-270: a WhatsApp group whose chatType contradicts its classification.
            // The gateway's classification is a second opinion in one direction only.
            Check("a WhatsApp group that says chatType direct is still a Channel",
                OpenClawSessionKind.From(
                    "agent:a:whatsapp:group:120000000000000001@g.us", "direct", "group") == SessionKind.Channel
                && OpenClawSessionKind.From(
                    "agent:a:whatsapp:direct:+15550000001", "direct", "direct") == SessionKind.Direct);

            Check("a DM is Direct",
                Kind("agent:main:discord:direct:200000000000000001") == SessionKind.Direct);

            Check("a channel is a Channel",
                Kind("agent:main:discord:channel:1900000000000000001") == SessionKind.Channel);

            // origin.chatType is what separates these two when the key says only the
            // surface, which is the usual case.
            Check("chatType decides when the key only names a surface",
                Kind("agent:main:discord", "channel") == SessionKind.Channel
                && Kind("agent:main:discord", "direct") == SessionKind.Direct);

            Check("chatType is preferred over the key's fourth segment",
                Kind("agent:main:discord:direct:2467", "channel") == SessionKind.Channel,
                "origin is the gateway's own word for the conversation");

            Check("the surfaces' other words for a group are all Channel",
                new[] { "channel", "group", "guild" }.All(t => Kind("agent:m:slack", t) == SessionKind.Channel));

            Check("the surfaces' other words for a DM are all Direct",
                new[] { "direct", "dm", "im" }.All(t => Kind("agent:m:slack", t) == SessionKind.Direct));

            Check("case doesn't matter", Kind("agent:m:CRON:x") == SessionKind.Cron
                && Kind("agent:m:slack", "Direct") == SessionKind.Direct);

            // Everything below must decline to guess.
            Check("an unrecognised chatType is Unknown",
                Kind("agent:main:discord", "thread") == SessionKind.Unknown);
            Check("a surface with no chatType is Unknown",
                Kind("agent:main:discord") == SessionKind.Unknown);
            Check("an empty key is Unknown", Kind("") == SessionKind.Unknown);
            Check("a non-agent key is Unknown", Kind("something:else:entirely") == SessionKind.Unknown);
            Check("a null key is Unknown", OpenClawSessionKind.From(null, null) == SessionKind.Unknown);

            // --- heartbeat sessions ---

            // Which sessions the gateway's heartbeat drives. See OpenClawHeartbeat for why
            // this is answered from the key's shape rather than from anything the gateway
            // says about a turn: it says nothing about them at all.
            //
            // The keys below are real, read off a live gateway rather than invented — the
            // same rule the dialog fixtures follow, and for the same reason.

            Check("an agent's main session is where its heartbeat lands",
                OpenClawHeartbeat.Is("agent:main:main"));

            Check("every agent's main session, not just the one called main",
                new[] { "agent:alexis:main", "agent:comfyui:main", "agent:ea-hope:main" }
                    .All(k => OpenClawHeartbeat.Is(k)));

            // The distinction the badge exists to draw: these are the orbs that light up
            // because somebody typed something.
            Check("a discord channel is not a heartbeat",
                !OpenClawHeartbeat.Is("agent:main:discord:channel:1900000000000000001"));

            Check("a discord DM is not a heartbeat",
                !OpenClawHeartbeat.Is("agent:main:discord:direct:200000000000000001"));

            // A cron job is scheduled too, and is deliberately *not* a heartbeat: it has its
            // own session, its own label and its own clock badge, and the two would be
            // telling you the same thing twice while hiding which one you had.
            Check("a cron session is not a heartbeat",
                !OpenClawHeartbeat.Is(
                    "agent:main:cron:2f54203e-6099-4c31-b9f4-d70b04e82ae6",
                    "Cron: stalled-session-watchdog"));

            Check("nor are the other surfaces a real gateway had",
                new[] { "agent:main:avatar", "agent:main:clitest", "agent:comfyui:avatar-build",
                        "agent:main:subagent:b0bcedf4-08ca-468d-9800-cfeed922400e" }
                    .All(k => !OpenClawHeartbeat.Is(k)));

            // Untested against a real payload — the gateway's system-owned job is behind a
            // scope this app doesn't hold, so this is the shape its documented name would
            // arrive in rather than one that was observed. Asserted anyway so the intent
            // survives somebody rewriting the label handling.
            Check("a session labelled with the gateway's own job name is a heartbeat",
                OpenClawHeartbeat.Is("agent:main:cron:1d82", "Heartbeat (main)")
                && OpenClawHeartbeat.Is("agent:main:cron:1d82", "Cron: heartbeat"));

            Check("a heartbeat keyed on the surface is one too",
                OpenClawHeartbeat.Is("agent:main:heartbeat"));

            Check("case doesn't matter to either half",
                OpenClawHeartbeat.Is("agent:main:MAIN") && OpenClawHeartbeat.Is("x", "HEARTBEAT (main)"));

            // Prefix, not substring: a job somebody named after the heartbeat is not it.
            Check("a job that merely mentions the word is not the heartbeat",
                !OpenClawHeartbeat.Is("agent:main:cron:1d82", "Cron: check-heartbeat-health"));

            Check("an empty or null key is not a heartbeat",
                !OpenClawHeartbeat.Is("") && !OpenClawHeartbeat.Is(null) && !OpenClawHeartbeat.Is(null, null));

            // A local Claude Code session never reaches this, but a key that isn't the
            // gateway's shape at all must not be read as one.
            Check("a non-agent key is not a heartbeat",
                !OpenClawHeartbeat.Is("something:else:main"));

            // --- the beat itself ---

            // The curve both the orb badge and the panel chip beat on. Asserted because it
            // is the whole of the signal — a heart that came out flat, or that never rested,
            // would look like a rendering bug rather than a wrong number.

            Check("the heart rests for most of the cycle",
                OpenClawHeartbeat.Beat(0.75) == 0 && OpenClawHeartbeat.Beat(0.95) == 0);

            Check("it peaks near the start of the cycle",
                Math.Abs(OpenClawHeartbeat.Beat(0.11) - 1.0) < 0.001);

            // Lub-dub: the second contraction is real, and smaller than the first.
            Check("there is a second, smaller beat",
                OpenClawHeartbeat.Beat(0.37) > 0.5 && OpenClawHeartbeat.Beat(0.37) < OpenClawHeartbeat.Beat(0.11));

            Check("it never leaves 0..1",
                Enumerable.Range(0, 400).Select(i => OpenClawHeartbeat.Beat(i / 100.0))
                    .All(v => v is >= 0 and <= 1));

            // The callers hand it elapsed-time-over-period rather than a wrapped phase, so
            // wrapping is part of the contract and not the caller's job.
            Check("the phase wraps, so successive cycles are identical",
                Math.Abs(OpenClawHeartbeat.Beat(3.11) - OpenClawHeartbeat.Beat(0.11)) < 1e-9);

            // --- rooms ---

            // Every agent in a channel has to agree on the room key, or a room fragments
            // into one orb per agent and the grouping is worse than none.
            static string? Room(string key) => OpenClawSessionKind.RoomOf(key);

            Check("agents in one channel agree on the room",
                Room("agent:aurora:discord:channel:1900000000000000001")
                == Room("agent:nova:discord:channel:1900000000000000001")
                && Room("agent:nova:discord:channel:1900000000000000001") == "discord:1900000000000000001");

            Check("different channels are different rooms",
                Room("agent:nova:discord:channel:111") != Room("agent:nova:discord:channel:222"));

            // The same channel id on two surfaces is not the same room.
            Check("the surface is part of the room",
                Room("agent:z:discord:channel:111") != Room("agent:z:slack:channel:111"));

            // A DM is not a room: two people talking privately is not somewhere others
            // can be standing.
            Check("a direct message is not a room", Room("agent:main:discord:direct:2467") is null);
            Check("a cron job is not a room", Room("agent:main:cron:2f54203e") is null);
            Check("an agent's own session is not a room", Room("agent:alexis:main") is null);
            Check("a malformed key is not a room",
                Room("") is null && Room("agent:z:discord") is null && Room("nonsense") is null);

            // A session whose "channel" is another session's key, seen on a real gateway.
            // It reports itself as a group and carries no channel name, and treating it as
            // a room split #arch into two — the real one and a nameless twin.
            Check("a key nested inside a key is not a room",
                Room("agent:main:discord:channel:agent:ea-hope:discord:channel:1900000000000000002") is null);

            Check("the real session for that channel still is a room",
                Room("agent:ea-hope:discord:channel:1900000000000000002") == "discord:1900000000000000002");

            // A channel id containing a colon must not be truncated into a different room.
            Check("a colon in the channel id survives",
                Room("agent:z:matrix:channel:!abc:server.org") == "matrix:!abc:server.org");

            // --- the codex transcript ---

            // Real rows from ~/.codex/sessions/2026/08/19/rollout-*.jsonl, trimmed of the
            // fields none of this reads. Ordinals and timestamps are the originals: the
            // ordinal is what the reader dedupes on, so a fixture that invented one would
            // be testing the wrong thing.
            //
            // Codex writes the same conversation twice — see CodexTranscript's header —
            // so the response_item row below is here to be ignored, and it is the largest
            // single reason this parser exists as its own file rather than a mode of
            // ChatTranscript.
            const string CxUser =
                """{"timestamp":"2026-08-19T16:57:08.663Z","ordinal":9,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","id":"01a01af4-8937","content":[{"type":"text","text":"convert this from a claude project to codex","text_elements":[]}]}}}""";

            const string CxAgent =
                """{"timestamp":"2026-08-19T16:57:11.063Z","ordinal":12,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","id":"msg_000c72","content":[{"type":"Text","text":"I'll inventory the repository's Claude-specific files."}],"phase":"commentary"}}}""";

            const string CxAgentFinal =
                """{"timestamp":"2026-08-19T17:03:05.443Z","ordinal":310,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","id":"msg_000c73","content":[{"type":"Text","text":"Converted the workspace from Claude to Codex."}],"phase":"final_answer"}}}""";

            const string CxReasoning =
                """{"timestamp":"2026-08-19T16:57:10.334Z","ordinal":10,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"Reasoning","id":"rs_000c72","summary_text":[],"raw_content":[]}}}""";

            const string CxExec =
                """{"timestamp":"2026-08-19T16:57:14.073Z","ordinal":15,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"CommandExecution","id":"exec-a5a4bb49","process_id":"65218","command":["/bin/zsh","-lc","sed -n '1,240p' SKILL.md"],"cwd":"file:///Users/w/Source/AIEA","parsed_cmd":[{"type":"read","cmd":"sed -n '1,240p' SKILL.md","name":"SKILL.md"}],"aggregated_output":"...240 lines..."}}}""";

            const string CxEdit =
                """{"timestamp":"2026-08-19T16:58:45.136Z","ordinal":113,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"FileChange","id":"exec-4c46b3cb","changes":{"/Users/w/Source/AIEA/backend/utils/config.py":{"type":"update","unified_diff":"@@ -1,3 +1,3 @@\n-import anthropic\n+from openai import OpenAI\n"}}}}}""";

            const string CxSearch =
                """{"timestamp":"2026-08-19T16:57:28.434Z","ordinal":37,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"Extension","kind":"web.search","id":"exec-9b827849","query":"site:developers.openai.com/codex AGENTS.md","action":{"type":"search"},"results":[{"type":"text_result","snippet":"lots of bytes"}]}}}""";

            // The wire log. Same content, and on a real rollout it is half the rows and
            // nearly all the bytes.
            const string CxResponseItem =
                """{"timestamp":"2026-08-19T16:57:11.064Z","ordinal":13,"type":"response_item","payload":{"type":"message","id":"msg_000c72","role":"assistant","content":[{"type":"output_text","text":"I'll inventory the repository's Claude-specific files."}]}}""";

            // Not a conversation: the session header, which carries the whole system
            // prompt and is the first row of every rollout.
            const string CxSessionMeta =
                """{"timestamp":"2026-08-19T16:57:08.290Z","ordinal":0,"type":"session_meta","payload":{"session_id":"01a01af4","cwd":"/Users/w/Source/AIEA","originator":"codex-tui","cli_version":"0.148.0"}}""";

            var cx = CodexTranscript.Map(new[]
            {
                CxSessionMeta, CxUser, CxReasoning, CxAgent, CxExec, CxSearch, CxEdit,
                CxResponseItem, CxAgentFinal
            });

            // Six of the nine rows are things a person said or watched happen. The empty
            // Reasoning, the response_item duplicate and the session header are not.
            Check("codex maps exactly the six displayable rows", cx.Count == 6,
                "got " + cx.Count + ": " + string.Join(" | ", cx.Select(r => r.Turn.Role + ":" + Head(r.Turn.Text))));

            Check("codex keeps file order",
                cx.Count == 6 && cx[0].Turn.Role == ChatRole.User && cx[5].Turn.Role == ChatRole.Assistant,
                string.Join(" | ", cx.Select(r => r.Turn.Role.ToString())));

            // The one that would cost every reply. UserMessage content blocks are typed
            // "text" and AgentMessage content blocks are typed "Text", which is not a
            // transcription slip in the fixtures above — it is what Codex writes. A parser
            // that assumes either casing applies to both drops half the conversation and
            // says nothing about it.
            Check("a user message uses lowercase \"text\"",
                cx.Any(r => r.Turn.Role == ChatRole.User && r.Turn.Text.StartsWith("convert this")));

            Check("an agent message uses capital \"Text\"",
                cx.Any(r => r.Turn.Role == ChatRole.Assistant && r.Turn.Text.StartsWith("I'll inventory")));

            Check("the casing is not accepted the other way round",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"Text","text":"wrong case"}]}}}""",
                    """{"ordinal":2,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","content":[{"type":"text","text":"wrong case"}]}}}"""
                }).Count == 0);

            Check("both agent phases are shown",
                cx.Count(r => r.Turn.Role == ChatRole.Assistant) == 2,
                "commentary and final_answer are both things the TUI drew");

            // --- what a tool call reads as ---

            Check("a command reads as its parsed form",
                cx.Any(r => r.Turn.Text == "· exec  sed -n '1,240p' SKILL.md"),
                string.Join(" | ", cx.Select(r => r.Turn.Text)));

            Check("a command with no parsed form loses the shell wrapper",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"CommandExecution","command":["/bin/zsh","-lc","git status --short"]}}}"""
                })[0].Turn.Text == "· exec  git status --short");

            Check("an edit names the file, not its path",
                cx.Any(r => r.Turn.Text == "· edit  config.py"),
                string.Join(" | ", cx.Select(r => r.Turn.Text)));

            Check("an edit touching several files says how many",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"FileChange","changes":{"/a/one.cs":{"type":"update"},"/b/two.cs":{"type":"add"},"/c/three.cs":{"type":"delete"}}}}}"""
                })[0].Turn.Text == "· edit  one.cs +2");

            // Not every web action has an argument: `action.type` "other" comes with an
            // empty query, and three of the fifteen Extension items on a real rollout were
            // that. A bare "· web.search" is the honest reading — the session did reach for
            // the web — and dropping the row would lose that it happened at all.
            Check("a web action with no query is still a row",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"Extension","kind":"web.search","query":"","action":{"type":"other"}}}}"""
                }) is { Count: 1 } bare && bare[0].Turn.Text == "· web.search");

            Check("a web search reads as its kind and query",
                cx.Any(r => r.Turn.Text == "· web.search  site:developers.openai.com/codex AGENTS.md"),
                string.Join(" | ", cx.Select(r => r.Turn.Text)));

            Check("a long command is truncated and its whitespace collapsed",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"CommandExecution","parsed_cmd":[{"cmd":"rg    --files   --hidden --glob '!**/node_modules/**' --glob '!**/target/**' ."}]}}}"""
                })[0].Turn.Text is { Length: < 70 } trimmed
                && trimmed.EndsWith('…')
                && !trimmed.Contains("  --files"));

            // --- reasoning ---

            Check("an empty reasoning summary adds nothing",
                !cx.Any(r => r.Turn.Role == ChatRole.System && r.Turn.Text.Length == 0));

            // Never observed populated on a real rollout — 109 reasoning items, all empty
            // — so this pins the behaviour for when it starts happening rather than
            // describing something seen.
            Check("a populated reasoning summary is a system turn",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"Reasoning","summary_text":["Checking the clamp order."]}}}"""
                }) is { Count: 1 } reasoned
                && reasoned[0].Turn.Role == ChatRole.System
                && reasoned[0].Turn.Text == "Checking the clamp order.");

            // --- what identifies a row ---

            // The ordinal, not the item id. Ids are absent on some items and shared
            // between a call and its output on others; the ordinal is dense and unique.
            Check("a row is keyed by its ordinal",
                cx.Any(r => r.Uuid == "9") && cx.Any(r => r.Uuid == "15"),
                string.Join(",", cx.Select(r => r.Uuid ?? "null")));

            // --- the pre-filter has to agree with the mapper ---

            // Same invariant the Claude suite pins, and for the same reason: if
            // IsInteresting says no to something MapRow would have mapped, that message is
            // dropped and nothing anywhere reports it.
            foreach (var row in new[]
                     {
                         CxSessionMeta, CxUser, CxReasoning, CxAgent, CxExec, CxSearch,
                         CxEdit, CxResponseItem, CxAgentFinal
                     })
            {
                if (CodexTranscript.IsInteresting(row)) continue;

                Check("the codex pre-filter drops a row the mapper would have shown",
                    CodexTranscript.Map(new[] { row }).Count == 0, Head(row));
            }

            Check("the wire log is filtered out before it is parsed",
                !CodexTranscript.IsInteresting(CxResponseItem));

            // --- rows too large to parse ---

            // A CommandExecution that ran something noisy. The largest measured on a real
            // rollout was 1,046,104 bytes, with the output starting at offset 503,008 and
            // the command itself at 311 — so the head is read and the rest is never
            // touched. Above two megabytes the parse is skipped entirely; this row is
            // deliberately over that line.
            var huge =
                """{"timestamp":"2026-08-19T16:57:14.073Z","ordinal":15,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"CommandExecution","id":"exec-1","command":["/bin/zsh","-lc","cat big.log"],"parsed_cmd":[{"type":"unknown","cmd":"cat big.log"}],"aggregated_output":"""
                + "\"" + new string('x', 3 * 1024 * 1024) + "\"}}}";

            var oversized = CodexTranscript.Map(new[] { huge });

            Check("a row too large to parse still names its command",
                oversized.Count == 1 && oversized[0].Turn.Text == "· exec  cat big.log",
                oversized.Count == 0 ? "dropped" : oversized[0].Turn.Text);

            Check("a row too large to parse keeps its ordinal",
                oversized.Count == 1 && oversized[0].Uuid == "15",
                oversized.Count == 0 ? "dropped" : oversized[0].Uuid ?? "null");

            Check("a row too large to parse keeps its timestamp",
                oversized.Count == 1 && oversized[0].Turn.At.Year == 2026 && oversized[0].Turn.At.Month == 8);

            // --- nothing here may throw ---

            Check("an unknown item type is skipped",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"SomethingNewInCodex","content":[{"type":"Text","text":"x"}]}}}"""
                }).Count == 0);

            Check("injected context arriving as a user message is dropped",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"text","text":"<environment_context>\n  <cwd>/Users/w</cwd>\n</environment_context>"}]}}}"""
                }).Count == 0);

            Check("a truncated row is skipped rather than thrown on",
                CodexTranscript.Map(new[] { """{"ordinal":1,"type":"event_msg","payload":{"type":"item_comple""" }).Count == 0);

            Check("a row that isn't json is skipped",
                CodexTranscript.Map(new[] { "item_completed but not json at all" }).Count == 0);

            Check("an item with no content is skipped",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage"}}}"""
                }).Count == 0);

            Check("whitespace-only text is not a turn",
                CodexTranscript.Map(new[]
                {
                    """{"ordinal":1,"type":"event_msg","payload":{"type":"item_completed","item":{"type":"AgentMessage","content":[{"type":"Text","text":"   "}]}}}"""
                }).Count == 0);

            Check("an empty list maps to nothing", CodexTranscript.Map(Array.Empty<string>()).Count == 0);

            // --- grok ---
            //
            // Shapes from a live grok 1.0.13 updates.jsonl. Consecutive chunks of
            // the same kind stitch; tool_call_update and the housekeeping kinds
            // do not become turns. See docs/grok-findings.md.

            static string GrokEnvelope(string update) =>
                "{\"timestamp\":1788198313,\"method\":\"session/update\","
                + "\"params\":{\"sessionId\":\"s1\",\"update\":" + update + "}}";

            var grok = GrokTranscript.Map(new[]
            {
                GrokEnvelope("{\"sessionUpdate\":\"user_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"Hello \"}}"),
                GrokEnvelope("{\"sessionUpdate\":\"user_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"world\"}}"),
                GrokEnvelope("{\"sessionUpdate\":\"tool_call\",\"toolCallId\":\"t1\",\"title\":\"grep\",\"kind\":\"search\"}"),
                GrokEnvelope("{\"sessionUpdate\":\"tool_call_update\",\"toolCallId\":\"t1\",\"status\":\"completed\"}"),
                GrokEnvelope("{\"sessionUpdate\":\"hook_execution\",\"event_name\":\"session_start\"}"),
                GrokEnvelope("{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"done\"}}"),
            });

            Check("grok stitches chunks and drops housekeeping", grok.Count == 3,
                "got " + grok.Count + ": " + string.Join(" | ", grok.Select(r => r.Turn.Role + ":" + Head(r.Turn.Text))));
            Check("grok user chunks become one turn",
                grok.Count == 3 && grok[0].Turn.Role == ChatRole.User && grok[0].Turn.Text == "Hello world");
            Check("grok tool_call is a system line",
                grok.Count == 3 && grok[1].Turn.Role == ChatRole.System && grok[1].Turn.Text == "· grep");

            // --- codex's approval dialog ---

            // Transcribed from `tmux capture-pane -p` against a real Codex 0.148 pane,
            // escalating a write outside its sandbox. Not composed here — the same rule
            // that produced the two Claude Code fixtures above, and it earned its keep
            // again: this parser was expected to need a Codex-specific rewrite, because the
            // strings in Codex's own binary advertise "Allow" / "Allow for this session"
            // wording with a description line under each, which would have broken the
            // contiguous-1..n rule outright. The TUI does not use that shape at all.
            const string CodexApproval = """
              Would you like to run the following command?

              Environment: local

              Reason: Allow creating the requested empty file cb-approval-probe in your home directory?

              $ touch $HOME/cb-approval-probe

            › 1. Yes, proceed (y)
              2. Yes, and don't ask again for commands that start with `touch $HOME/cb-approval-probe` (p)
              3. No, and tell Codex what to do differently (esc)

              Press enter to confirm or esc to cancel
            """;

            var codexDialog = ChatTranscript.ParseDialog(CodexApproval);

            Check("codex's approval prompt parses with the shared parser",
                codexDialog is not null,
                "a Codex-specific parser would be dead code if this holds, and a dead click if it doesn't");

            Check("codex's three options come through in order",
                codexDialog is { Options.Count: 3 }
                && codexDialog.Options[0].Key == "1"
                && codexDialog.Options[1].Key == "2"
                && codexDialog.Options[2].Key == "3",
                codexDialog is null ? "no dialog" : string.Join(" | ", codexDialog.Options.Select(o => o.Key + ":" + o.Label)));

            // The labels carry Codex's own key hints — (y), (p), (esc). Kept verbatim
            // rather than stripped: they are what the terminal shows, and a button whose
            // label differs from the terminal's is the start of pressing the wrong thing.
            Check("the option labels are the dialog's own wording",
                codexDialog is not null
                && codexDialog.Options[0].Label == "Yes, proceed (y)"
                && codexDialog.Options[2].Label.StartsWith("No, and tell Codex", StringComparison.Ordinal),
                codexDialog is null ? "no dialog" : codexDialog.Options[0].Label);

            // The hint line below the options must not be read as a fourth one, and must
            // not be mistaken for the input box's rule — which is what tells a real dialog
            // from a numbered list the model happened to write in prose.
            Check("the confirm hint below the options is not an option",
                codexDialog is { Options.Count: 3 });

            // Walking up past the blank line lands on the command rather than the
            // question. That is the more useful of the two — "Would you like to run the
            // following command?" says nothing a button doesn't — so it is pinned rather
            // than worked around.
            Check("the title is the command being approved",
                codexDialog?.Title == "$ touch $HOME/cb-approval-probe",
                codexDialog?.Title ?? "null");

            // --- OpenClaw native run history (CB-270) ---

            // The messages of a real tool-using run, scrubbed from the Phase 0
            // capture and reduced to the fields read here: a user turn, a step,
            // a message holding the toolcall and its tool_result, the closing
            // step, the `cli` rollup repeating both step texts, then a second
            // user turn answered by a lone rollup.
            const string NativeRun =
                """
                [{"role":"user","content":"Please run one shell command"},
                 {"role":"assistant","api":"anthropic-messages","content":[{"type":"text","text":"Hey Boss!"}]},
                 {"role":"assistant","api":"anthropic-messages","content":[{"type":"toolcall","id":"toolu_1","name":"mcp__openclaw__exec","arguments":{"command":"ls /home/op/workspace | wc -l","title":"Count workspace files"}},{"type":"tool_result","tool_use_id":"toolu_1","content":[{"type":"text","text":"18"}],"name":"mcp__openclaw__exec"}]},
                 {"role":"assistant","api":"anthropic-messages","content":[{"type":"text","text":"probe ok, 18 files"}]},
                 {"role":"assistant","api":"cli","idempotencyKey":"cli-assistant:run-1","content":[{"type":"text","text":"Hey Boss!\n\nprobe ok, 18 files"}]},
                 {"role":"user","content":"Reply with exactly: probe ok, deliver true"},
                 {"role":"assistant","api":"cli","idempotencyKey":"cli-assistant:run-2","content":[{"type":"text","text":"probe ok, deliver true"}]}]
                """;

            using (var runDoc = JsonDocument.Parse(NativeRun))
            {
                var run = runDoc.RootElement;
                var dropped = OpenClawHistoryShape.TextsToDrop(run);

                Check("the rollup repeating a run's steps is dropped",
                    dropped.Count == 1 && dropped.Contains(4),
                    string.Join(",", dropped));

                Check("a lone rollup, a run with no tools, is kept", !dropped.Contains(6));

                var calls = OpenClawHistoryShape.ToolCalls(run[2].GetProperty("content")).ToList();
                var line = calls.Count == 1 ? ChatTranscript.ToolSummary(calls[0].Name, calls[0].Args) : "";

                Check("the toolcall is read as one call with no error",
                    calls.Count == 1 && !calls[0].IsError, calls.Count.ToString());

                Check("the toolcall becomes the one-line tool row",
                    line == "· mcp__openclaw__exec  ls /home/op/workspace | wc -l", line);

                Check("the tool_result body is in no produced string", !line.Contains("18"));
            }

            // --- the screen, for the typing gate (CB-307 addendum) ---
            //
            // PaneScreen.Classify says whether a pane is at its prompt, where a
            // typed line becomes a message. Every fixture is a real capture
            // (PaneFixtures says which), and a wrong "Prompt" here types into a
            // dialog, so most of these are things that must not read as one.

            Check("the MacBook's fresh prompt, placeholder and all, is a prompt",
                PaneScreen.Classify(PaneFixtures.MacPromptStartup) == PaneReading.Prompt,
                PaneScreen.Classify(PaneFixtures.MacPromptStartup).ToString());
            Check("the prompt right after Esc closed /permissions is a prompt",
                PaneScreen.Classify(PaneFixtures.MacPromptAfterEsc) == PaneReading.Prompt,
                PaneScreen.Classify(PaneFixtures.MacPromptAfterEsc).ToString());
            Check("a prompt under a titled upper rule is a prompt (nothing is required above the box)",
                PaneScreen.Classify(PaneFixtures.MiniTitledPromptReconstructed) == PaneReading.Prompt,
                PaneScreen.Classify(PaneFixtures.MiniTitledPromptReconstructed).ToString());
            // The real prompt line is `❯` and a no-break space; a draft replaces
            // what follows it. The first check proves the replacement happened.
            var withDraft = PaneFixtures.MacPromptAfterEsc.Replace("❯\u00a0\n", "❯\u00a0half a thought the user left\n");
            Check("the draft fixture really carries the draft", withDraft.Contains("half a thought"));
            Check("a draft left in the box is still a prompt", PaneScreen.Classify(withDraft) == PaneReading.Prompt);

            var exit = ChatTranscript.ParseDialog(PaneFixtures.MiniExitDialog);
            Check("the real exit dialog parses as a dialog", exit is not null);
            Check("with keys 1 to 3",
                exit is not null && exit.Options.Select(o => o.Key).SequenceEqual(new[] { "1", "2", "3" }),
                string.Join(",", exit?.Options.Select(o => o.Key) ?? Array.Empty<string>()));
            Check("and the screen reads as a dialog",
                PaneScreen.Classify(PaneFixtures.MiniExitDialog) == PaneReading.Dialog);
            Check("a Bash approval reads as a dialog", PaneScreen.Classify(BashApproval) == PaneReading.Dialog);

            // A navigated list is not a dialog (ChatTranscript (4)): every
            // /permissions capture parses to nothing, populated tab included.
            foreach (var (name, screen) in new[]
                     {
                         ("Allow", PaneFixtures.PermissionsAllow), ("Ask", PaneFixtures.PermissionsAsk),
                         ("Deny", PaneFixtures.PermissionsDeny), ("Auto mode", PaneFixtures.PermissionsAutoMode),
                         ("Workspace", PaneFixtures.PermissionsWorkspace),
                         ("Recently blocked (empty)", PaneFixtures.PermissionsRecentlyBlockedEmpty),
                         ("Recently blocked (populated, stripped)", PaneFixtures.MiniRecentlyBlockedPopulatedStripped),
                     })
            {
                // CB-400: a tab with the `▔` edge and an `Esc to cancel` footer is a pane
                // Esc leaves (one Cancel option with a body); the populated Recently-blocked
                // tab ends `Esc to approve 1 blocked` and stays unknown. Never a numbered
                // dialog and never a prompt either way.
                var pane = ChatTranscript.ParseDialog(screen);
                Check($"/permissions {name} is not a numbered dialog", pane is null || pane.Body is not null,
                    $"{pane?.Options.Count} options");
                Check($"/permissions {name} is never a prompt",
                    PaneScreen.Classify(screen) == (pane is null ? PaneReading.Unknown : PaneReading.Dialog), PaneScreen.Classify(screen).ToString());
            }

            // The populated tab is the case that matters, and the tab bar is
            // what catches it. Its footer and its lack of a search box mean the
            // second signals alone do not — pinned so the key is never
            // "simplified" back to the footer.
            var blockedLines = PaneFixtures.MiniRecentlyBlockedPopulatedStripped.Split('\n');
            var withoutBar = blockedLines
                .Where(l => !l.TrimStart().StartsWith("Permissions  Recently blocked", StringComparison.Ordinal))
                .ToArray();
            Check("the populated tab really has its bar removed", withoutBar.Length == blockedLines.Length - 1);
            Check("without its tab bar, the populated tab trips no other signal",
                !ChatTranscript.IsNavigatedList(withoutBar.Select(l => l.Trim().Trim('│').Trim())));

            // With one blocked item it was already null by the single-option
            // rule; with two it was a dialog whose keys toggle approvals.
            // Derived from the real capture by repeating its item as item 2.
            var twoBlocked = PaneFixtures.MiniRecentlyBlockedPopulatedStripped.Replace(
                "   ❯ 1. ✔ Test-run Memory Dreaming autom…  Auto mode: [Real-World\n",
                "   ❯ 1. ✔ Test-run Memory Dreaming autom…  Auto mode: [Real-World\n"
                + "     2. ✔ Test-run Memory Dreaming autom…  Auto mode: [Real-World\n");
            Check("the two-item variant really has two items", twoBlocked.Contains("2. ✔"));
            Check("two blocked items are not a dialog", ChatTranscript.ParseDialog(twoBlocked) is null);
            Check("…and the tab bar is what stops them",
                ChatTranscript.ParseDialog(string.Join("\n", twoBlocked.Split('\n')
                    .Where(l => !l.TrimStart().StartsWith("Permissions  Recently blocked", StringComparison.Ordinal))))
                    ?.Options.Count == 2);

            // The other two signals, each alone.
            Check("a ←/→ footer alone marks a navigated list",
                ChatTranscript.IsNavigatedList(new[] { "1. a", "2. b", "←/→ to switch · Esc to cancel" }));
            // CB-557: 2.1.346's two-question form names the switch hint and then "space to toggle" (real capture).
            foreach (var w in new[] { 100, 64, 32 })
            {
                var cb557 = ChatTranscript.ParseAskForm(Cb557Captures.Screen($"c-two-tab1-w{w}"));
                Check($"2.1.346 two-question form tab 1 reads as a form at {w} columns",
                    cb557 is { MultiSelect: true, HasSubmitRow: true } && cb557.Prompt.Options.Count == 5
                    && cb557.Prompt.Options[4].Label == ChatTranscript.FreeTextRowLabel.TrimEnd('.') + " else");
            }
            Check("2.1.346's switch hint before a form action is not a list",
                !ChatTranscript.IsNavigatedList(new[] { "↑/↓ to navigate · ←/→ to switch · space to toggle · esc to cancel" }));
            Check("a search box alone marks a navigated list",
                ChatTranscript.IsNavigatedList(new[] { "⌕ Search…", "1. a", "2. b" }));
            Check("an ordinary dialog trips none of them",
                !ChatTranscript.IsNavigatedList(BashApproval.Split('\n').Select(l => l.Trim())));

            // QA's finding: a dialog the parser does not know, with the user's
            // echoed `❯ hi` a few lines above its top border. Never a prompt.
            Check("a real Model switch dialog is not a prompt",
                PaneScreen.Classify(PaneFixtures.MacModelSwitchDialog) != PaneReading.Prompt,
                PaneScreen.Classify(PaneFixtures.MacModelSwitchDialog).ToString());
            Check("…nor with a short echo that puts its border near a ❯",
                PaneScreen.Classify(PaneFixtures.MacModelSwitchDialogShortEcho) != PaneReading.Prompt,
                PaneScreen.Classify(PaneFixtures.MacModelSwitchDialogShortEcho).ToString());
            Check("a ❯ and a rule above a /permissions screen are not a prompt",
                PaneScreen.Classify("❯ x\n\n\n────────────────────────────────────────\n"
                                    + PaneFixtures.MiniRecentlyBlockedPopulatedStripped) != PaneReading.Prompt);
            Check("a prompt box with a dialog's options under it is not a prompt",
                PaneScreen.Classify("""
                    ────────────────────────────────────────
                    ❯ 
                    ────────────────────────────────────────
                      1. Yes
                    """) == PaneReading.Unknown);
            Check("a prompt box with a dialog hint under it is not a prompt",
                PaneScreen.Classify("""
                    ────────────────────────────────────────
                    ❯ 
                    ────────────────────────────────────────
                    Enter to select · Esc to cancel
                    """) == PaneReading.Unknown);
            Check("a prompt whose box top is a blank's width above it still counts",
                PaneScreen.Classify("""
                    ────────────────────────────────────────

                    ❯ 
                    ────────────────────────────────────────
                    """) == PaneReading.Prompt);
            // Only the box-top rule decides this one: a scrollback echo with a
            // rule below it and nothing option-like after — the shape of an
            // echo above a panel the parser has never seen.
            Check("an echoed message above a rule is not a prompt without a box top",
                PaneScreen.Classify("""
                    ✻ Brewed for 10s · done 1:59 PM

                    ❯ hi

                    ────────────────────────────────────────
                      Some panel this build has never seen
                    """) == PaneReading.Unknown);
            Check("a ❯ at the very top of the screen has no box top",
                PaneScreen.Classify("""
                    ❯ 
                    ────────────────────────────────────────
                    """) == PaneReading.Unknown);

            // A real AskUserQuestion dialog on the mini: descriptions under each
            // option, a rule between 4 and 5, and the session's titled rule as
            // the last line. The panel offers its five buttons; the screen is a
            // dialog, never a prompt — the titled rule below it is not a box.
            var question = ChatTranscript.ParseDialog(PaneFixtures.MiniOpenclawQuestionDialog);
            Check("a question dialog with descriptions under its options parses", question is not null);
            Check("with all five options, keys 1 to 5",
                question is not null && question.Options.Select(o => o.Key).SequenceEqual(new[] { "1", "2", "3", "4", "5" }),
                string.Join(",", question?.Options.Select(o => o.Key) ?? Array.Empty<string>()));
            Check("labels are the option lines, not their descriptions",
                question?.Options[0].Label == "Use claude-cli login (Recommended)"
                && question.Options[4].Label == "Chat about this",
                string.Join(" | ", question?.Options.Select(o => o.Label) ?? Array.Empty<string>()));
            Check("the title is the question above the options",
                question?.Title.EndsWith("21 automations?") == true, question?.Title ?? "null");
            Check("and the screen is a dialog",
                PaneScreen.Classify(PaneFixtures.MiniOpenclawQuestionDialog) == PaneReading.Dialog);

            // Gaps are crossed only toward the right number, and only short ones.
            Check("a gap is not crossed to an option with the wrong number",
                ChatTranscript.ParseDialog("""
                     Pick one
                     ❯ 1. Yes
                       2. Maybe
                          a description
                       4. No
                    """) is null);
            // CB-327: the gap is structural now. A narrow pane wraps a description over
            // as many rows as it needs, so any run of indented lines is crossed, up to a cap.
            Check("a description of any wrapped length is crossed to the right number",
                ChatTranscript.ParseDialog("""
                     Pick one
                     ❯ 1. Yes
                          one
                          two
                          three
                          four
                       2. No
                    """) is { } wrapped && wrapped.Options.Count == 2);
            Check("a gap past the cap is not crossed",
                ChatTranscript.ParseDialog("Pick one\n❯ 1. Yes\n"
                    + string.Concat(Enumerable.Range(0, 17).Select(i => "     line " + i + "\n"))
                    + "  2. No\n") is null);
            Check("a gap of exactly the cap is crossed",
                ChatTranscript.ParseDialog("Pick one\n❯ 1. Yes\n"
                    + string.Concat(Enumerable.Range(0, 16).Select(i => "     line " + i + "\n"))
                    + "  2. No\n") is { } atCap && atCap.Options.Count == 2);
            Check("a margin note between the right numbers is crossed, as on develop",
                ChatTranscript.ParseDialog("Pick one\n❯ 1. Yes\nRemaining output is hidden\n  2. No\n") is { } noted
                && noted.Options.Count == 2);
            Check("a run of margin lines past the old gap ends the run",
                ChatTranscript.ParseDialog("Pick one\n❯ 1. Yes\nprose\nprose\nprose\nprose\n  2. No\n") is null);
            Check("indented lines then a margin line then the right number past the old gap end the run",
                ChatTranscript.ParseDialog("Pick one\n❯ 1. Yes\n     one\n     two\nprose at the margin\n     three\n  2. No\n") is null);
            Check("blank lines and rules between options are crossed",
                ChatTranscript.ParseDialog("Pick one\n❯ 1. Yes\n\n  2. Maybe\n──────────────────────\n  3. No\n") is { } ruled
                && ruled.Options.Count == 3);
            Check("a cursor mark on a row between options is padding, not a margin",
                ChatTranscript.ParseDialog("Pick one\n  1. Yes\n❯    Submit\n  2. No\n") is { } cursored
                && cursored.Options.Count == 2);
            Check("a numbered list with descriptions above the input box is still prose",
                ChatTranscript.ParseDialog("""
                    ⏺ Two options:
                      1. Extract the geometry
                         keeps the arrangement pure
                      2. Add the test
                    ────────────────────────────────────────────────────────────────────
                    ❯ 
                    ────────────────────────────────────────────────────────────────────
                    """) is null);

            // The mini's real idle prompts (redacted): a titled top under the
            // "✔ Update installed" line, `❯`+NBSP, and an agent-team list drawn
            // under the box. Reported refused by an installed build; they read
            // as prompts here, and are pinned so they always do.
            Check("the mini's prompt under an update line is a prompt",
                PaneScreen.Read(PaneFixtures.MiniUpdateLinePrompt) == (PaneReading.Prompt, "prompt"),
                PaneScreen.Read(PaneFixtures.MiniUpdateLinePrompt).ToString());
            Check("a prompt with an agent-team list under its box is a prompt",
                PaneScreen.Read(PaneFixtures.MiniTeamListPrompt) == (PaneReading.Prompt, "prompt"),
                PaneScreen.Read(PaneFixtures.MiniTeamListPrompt).ToString());
            Check("the prompt's mark really is ❯ and a no-break space",
                PaneFixtures.MiniUpdateLinePrompt.Contains("❯\u00a0\n") && PaneFixtures.MiniTeamListPrompt.Contains("❯\u00a0\n"));

            // Read names the check that decided, one word per arm.
            Check("Read: empty", PaneScreen.Read("") == (PaneReading.Unknown, "empty"));
            Check("Read: dialog", PaneScreen.Read(PaneFixtures.MiniExitDialog).Check == "dialog");
            Check("Read: no prompt mark", PaneScreen.Read("⏺ working").Check == "no-prompt-mark");
            Check("Read: no box top", PaneScreen.Read("❯ \n────────────────────────────────────────").Check == "no-box-top");
            Check("Read: no box bottom",
                PaneScreen.Read("────────────────────────────────────────\n❯ \n\n\n\n────────────────────────────────────────").Check
                    == "no-box-bottom");
            Check("Read: options under the box",
                PaneScreen.Read("────────────────────────────────────────\n❯ \n────────────────────────────────────────\n1. Yes").Check
                    == "options-under-box");

            // --- AskUserQuestion forms (CB-307 addendum item 3) ---

            var form = ChatTranscript.ParseAskForm(PaneFixtures.MiniAskForm);
            Check("the mini's real AskUserQuestion form reads as a form", form is not null);
            Check("its six options, keys 1 to 6",
                form is not null && form.Prompt.Options.Select(o => o.Key).SequenceEqual(new[] { "1", "2", "3", "4", "5", "6" }),
                string.Join(",", form?.Prompt.Options.Select(o => o.Key) ?? Array.Empty<string>()));
            Check("the title is the whole wrapped question, not its last line",
                form?.Prompt.Title.StartsWith("xxxxx xx xxx xxxxx") == true
                && form.Prompt.Title.EndsWith("xx xxxxxx xxxxxxx.") == true,
                form?.Prompt.Title ?? "null");
            Check("its four tabs, in order, with their states",
                form is not null && form.Tabs.Select(t => t.State).SequenceEqual(new[]
                    { AskTabState.Answered, AskTabState.Open, AskTabState.Open, AskTabState.Submit }),
                string.Join(",", form?.Tabs.Select(t => $"{t.State}:{t.Name}") ?? Array.Empty<string>()));
            Check("tab names keep their spaces, and the last is Submit",
                form?.Tabs[1].Name == "xxx xxxx" && form.Tabs[3].Name == "Submit",
                string.Join("|", form?.Tabs.Select(t => t.Name) ?? Array.Empty<string>()));
            // QA's captures disproved "the first still-open tab is the one
            // showing": the bar reads ☒ on a multi-select question as soon as
            // one box is ticked, and ☐ on a later question after going back. So
            // a multi-question form's current tab is not claimed.
            Check("which question of several is showing is not claimed",
                form?.CurrentTab == -1, form?.CurrentTab.ToString() ?? "null");
            Check("Type something and Chat about this are found by label",
                form?.FreeTextKey == "5" && form.ChatAboutKey == "6",
                $"{form?.FreeTextKey}/{form?.ChatAboutKey}");
            Check("ParseDialog still reads the same six options",
                ChatTranscript.ParseDialog(PaneFixtures.MiniAskForm)?.Options.Count == 6);

            var single = ChatTranscript.ParseAskForm(PaneFixtures.MacModelSwitchDialog);
            Check("a single-question form with a ☐ header reads as a form", single is not null);
            Check("…with one open tab named by its header, showing",
                single is not null && single.Tabs.Count == 1 && single.Tabs[0].Name == "Model switch"
                && single.Tabs[0].State == AskTabState.Open && single.CurrentTab == 0,
                string.Join(",", single?.Tabs.Select(t => t.Name) ?? Array.Empty<string>()));
            Check("…its question joined across its frame lines",
                single?.Prompt.Title.StartsWith("Opus 5.5's safeguards flagged this session.") == true
                && single.Prompt.Title.EndsWith("You can change this later in /config.") == true,
                single?.Prompt.Title ?? "null");
            Check("…and its free-text and chat options by label",
                single?.FreeTextKey == "3" && single.ChatAboutKey == "4");

            // CB-323: the question a phone could not answer, captured live.
            var colour = ChatTranscript.ParseAskForm(PaneFixtures.MacColourQuestion);
            Check("the MacBook's live AskUserQuestion capture reads as a single-select form",
                colour is { MultiSelect: false, IsReview: false } && colour.Tabs.Count == 1 && colour.CurrentTab == 0);
            Check("…its question, and its three choices by their own labels",
                colour?.Prompt.Title == "Which colour should the orb be?"
                && colour.Prompt.Options.Take(3).Select(o => o.Label).SequenceEqual(new[] { "Red", "Green", "Blue" }),
                string.Join("|", colour?.Prompt.Options.Select(o => o.Key + ":" + o.Label) ?? Array.Empty<string>()));
            Check("…with Type something and Chat about this found by label",
                colour?.FreeTextKey == "4" && colour.ChatAboutKey == "5", $"{colour?.FreeTextKey}/{colour?.ChatAboutKey}");
            var two = ChatTranscript.ParseAskForm(PaneFixtures.MacTwoQuestionsFirst);
            Check("a live two-question form reads its question and its bar",
                two?.Prompt.Title == "Pick a size?" && two.Tabs.Select(t => t.Name).SequenceEqual(new[] { "Size", "Shape", "Submit" })
                && two.FreeTextKey == "3" && two.ChatAboutKey == "4",
                string.Join("|", two?.Tabs.Select(t => t.Name) ?? Array.Empty<string>()));

            var next = ChatTranscript.ParseAskForm(PaneFixtures.MacMultiSelectNext);
            Check("a live multi-select question that is not the last reads its Next row as its commit row",
                next is { MultiSelect: true, HasSubmitRow: true, IsReview: false } && next.Prompt.Title == "Which suites should run?"
                && next.Prompt.Options.Take(3).Select(o => o.Label).SequenceEqual(new[] { "Unit", "Integration", "UI" })
                && next.FreeTextKey == "4" && next.ChatAboutKey == "5" && next.Checked is { Count: 0 },
                $"{next?.MultiSelect}/{next?.HasSubmitRow}/{next?.FreeTextKey}/{next?.ChatAboutKey}");

            var bareForm = ChatTranscript.ParseAskForm(PaneFixtures.MiniOpenclawQuestionDialog);
            Check("a form with no bar or header in view is still a form by its Type something option",
                bareForm is not null && bareForm.Tabs.Count == 0 && bareForm.CurrentTab == -1
                && bareForm.FreeTextKey == "4" && bareForm.ChatAboutKey == "5");

            Check("the exit dialog is not a form", ChatTranscript.ParseAskForm(PaneFixtures.MiniExitDialog) is null);
            Check("a Bash approval is not a form", ChatTranscript.ParseAskForm(BashApproval) is null);
            Check("a plan prompt is not a form", ChatTranscript.ParseAskForm(PlanApproval) is null);
            Check("a prompt is not a form", ChatTranscript.ParseAskForm(PaneFixtures.MacPromptAfterEsc) is null);
            Check("a /permissions tab is not a form", ChatTranscript.ParseAskForm(PaneFixtures.PermissionsAllow) is null);

            // --- QA's real captures of every form state (qa307) ---

            var q1 = ChatTranscript.ParseAskForm(PaneFixtures.QaFormQ1)!;
            Check("an unframed question is the line above the options", q1.Prompt.Title == "Pick a color", q1.Prompt.Title);
            Check("a single-select question is not multi-select, with nothing ticked",
                !q1.MultiSelect && q1.Checked!.Count == 0 && !q1.HasSubmitRow && !q1.IsReview);
            Check("its cursor is on option 1", q1.CursorKey == "1", q1.CursorKey ?? "null");
            Check("its free text and chat keys", q1.FreeTextKey == "3" && q1.ChatAboutKey == "4");
            Check("two questions and a Submit tab, none claimed as showing",
                q1.Tabs.Count == 3 && q1.CurrentTab == -1);

            var onFree = ChatTranscript.ParseAskForm(PaneFixtures.QaCursorOnFreeText)!;
            Check("the cursor on Type something reads as that key", onFree.CursorKey == "3");
            var typed = ChatTranscript.ParseAskForm(PaneFixtures.QaFreeTextTyped)!;
            Check("typed text replaces the free-text row's label",
                typed.CursorKey == "3" && typed.Prompt.Options[2].Label == "my own answer" && typed.FreeTextKey is null,
                typed.Prompt.Options[2].Label);
            Check("the declined form's screen is no form at all",
                ChatTranscript.ParseAskForm(PaneFixtures.QaDeclinedByEmptyEnter) is null);

            var multiQ = ChatTranscript.ParseAskForm(PaneFixtures.QaMultiSelect)!;
            Check("a boxed question is multi-select with its Submit row",
                multiQ.MultiSelect && multiQ.HasSubmitRow && multiQ.Checked!.Count == 0);
            Check("boxes are state, not label",
                multiQ.Prompt.Options.Select(o => o.Label).Take(3).SequenceEqual(new[] { "Cheese", "Ham", "Olives" }),
                string.Join("|", multiQ.Prompt.Options.Select(o => o.Label)));
            Check("its free text is option 4 and chat option 5; Submit is no option",
                multiQ.FreeTextKey == "4" && multiQ.ChatAboutKey == "5" && multiQ.Prompt.Options.Count == 5
                && multiQ.Prompt.Options.All(o => o.Label != "Submit"));
            Check("one box ticked", ChatTranscript.ParseAskForm(PaneFixtures.QaMultiSelectOneTicked)!.Checked!
                .SequenceEqual(new[] { "1" }));
            Check("a digit toggles without advancing: three ticked, cursor stays",
                ChatTranscript.ParseAskForm(PaneFixtures.QaMultiSelectDigitToggled) is { } toggled
                && toggled.Checked!.SequenceEqual(new[] { "1", "2", "3" }) && toggled.CursorKey == "2");

            // A ❯ on a row that is not an option — derived from capture 06 by
            // moving the cursor to its unnumbered Submit row; that exact screen
            // was not captured — is no cursor key, and nothing claims one.
            var onSubmitRow = ChatTranscript.ParseAskForm(PaneFixtures.QaMultiSelect
                .Replace("❯ 1. [ ] Cheese", "  1. [ ] Cheese").Replace("     Submit", "❯    Submit"));
            Check("a cursor on a non-option row is no cursor key", onSubmitRow is { CursorKey: null },
                onSubmitRow?.CursorKey ?? "null");

            var back = ChatTranscript.ParseAskForm(PaneFixtures.QaBackOnQ1)!;
            Check("an earlier single-select choice is a mark, not part of the label",
                back.Prompt.Options[1].Label == "Blue" && back.Checked!.SequenceEqual(new[] { "2" }) && !back.MultiSelect);

            var review = ChatTranscript.ParseAskForm(PaneFixtures.QaReview)!;
            Check("the Submit tab's review screen is a form", review.IsReview);
            Check("its two options are found by label",
                review.SubmitAnswersKey == "1" && review.CancelKey == "2", $"{review.SubmitAnswersKey}/{review.CancelKey}");
            Check("it lists the answers to be submitted",
                review.Review!.Select(r => $"{r.Question}={r.Answer}").SequenceEqual(new[]
                    { "Pick a color=my own answer", "Pick toppings=Cheese, Ham, Olives" }));
            Check("and it is the Submit tab", review.CurrentTab == 2);
            Check("Submit answers and Cancel are matched by label, not position",
                ChatTranscript.ParseAskForm(PaneFixtures.QaReview
                    .Replace("1. Submit answers", "1. Cancel__").Replace("2. Cancel", "2. Submit answers")
                    .Replace("1. Cancel__", "1. Cancel")) is { SubmitAnswersKey: "2", CancelKey: "1" });
            Check("an ordinary form has no submit or cancel keys",
                q1.SubmitAnswersKey is null && q1.CancelKey is null && q1.Review!.Count == 0);

            // --- blank rows below a screen that is not full (QA, item 3) ---
            //
            // capture-pane returns every row of the pane. A form in a tall pane
            // with a short conversation ends near the top, and the empty rows
            // under it pushed it out of every reader's bottom window.

            var tall = ChatTranscript.ParseAskForm(PaneFixtures.MacLiveFormTallPane);
            Check("a live form near the top of a tall pane reads as a form",
                tall is not null && tall.Prompt.Options.Count == 4 && tall.FreeTextKey == "3",
                tall?.Prompt.Options.Count.ToString() ?? "null");
            Check("…and as a dialog, and its screen as a dialog",
                ChatTranscript.ParseDialog(PaneFixtures.MacLiveFormTallPane) is not null
                && PaneScreen.Classify(PaneFixtures.MacLiveFormTallPane) == PaneReading.Dialog);
            Check("the mini's full-height first form reads too",
                ChatTranscript.ParseAskForm(PaneFixtures.QaFormQ1FullHeight)?.Prompt.Options.Count == 4);
            Check("the full-height fixture really has its blank rows",
                PaneFixtures.QaFormQ1FullHeight.Split('\n').Length == 45
                && string.IsNullOrWhiteSpace(PaneFixtures.QaFormQ1FullHeight.Split('\n')[^1]));

            // Blank rows never make something a dialog or a prompt that is not.
            var blanks = string.Concat(Enumerable.Repeat("\n", 30));
            Check("/permissions with blank rows below is still not a numbered dialog",
                ChatTranscript.ParseDialog(PaneFixtures.PermissionsAllow + blanks) is { Body: not null }
                && ChatTranscript.ParseAskForm(PaneFixtures.PermissionsAllow + blanks) is null
                && PaneScreen.Classify(PaneFixtures.PermissionsAllow + blanks) == PaneReading.Dialog);
            Check("a numbered list above a live box with blank rows below is still prose",
                ChatTranscript.ParseDialog("""
                    ⏺ Three things worth doing:
                      1. Extract the geometry
                      2. Add the test
                    ────────────────────────────────────────────────────────────────────
                    ❯
                    ────────────────────────────────────────────────────────────────────
                    """ + blanks) is null);

            // A form at the top, blank rows, and the session's titled rule on the
            // last row (QA's mini capture on 2f8a228f): the window counts drawn
            // lines, so the blanks in between do not push the form out of it.
            var bottomRule = ChatTranscript.ParseAskForm(PaneFixtures.MiniFormTitledRuleAtBottom);
            Check("a form above blank rows and a bottom titled rule reads as a form",
                bottomRule is not null && bottomRule.Prompt.Options.Count == 4
                && bottomRule.Prompt.Title == "Which fruit? (qa-mini-d)" && bottomRule.FreeTextKey == "3",
                bottomRule?.Prompt.Title ?? "null");
            Check("…as a dialog, and its screen as a dialog",
                ChatTranscript.ParseDialog(PaneFixtures.MiniFormTitledRuleAtBottom) is not null
                && PaneScreen.Classify(PaneFixtures.MiniFormTitledRuleAtBottom) == PaneReading.Dialog);
            Check("the capture really has blank rows between the form and its last row",
                PaneFixtures.MiniFormTitledRuleAtBottom.Split('\n').Length == 45
                && !string.IsNullOrWhiteSpace(PaneFixtures.MiniFormTitledRuleAtBottom.Split('\n')[^1])
                && PaneFixtures.MiniFormTitledRuleAtBottom.Split('\n').Count(string.IsNullOrWhiteSpace) >= 15);

            // Named sessions (`claude -n`): the name drawn into the bottom border
            // under the form's footer. QA's three real captures, a wrapped
            // footer under it, and the name cut off entirely.
            foreach (var (name, screen, want) in new[]
                     {
                         ("mini", PaneFixtures.MiniNamedForm, "Which fruit? (qa-mini-d)"),
                         ("MacBook", PaneFixtures.MacNamedForm, "Which fruit? (qa-mac-d)"),
                         ("MacBook board", PaneFixtures.MacNamedFormBoard, "Which fruit? (qa-mac-b)"),
                         ("wrapped footer", PaneFixtures.MacNamedFormWrappedFooter, "Which fruit? (qa-mac-d)"),
                         ("name cut off", PaneFixtures.MacNamedFormClippedName, "Which fruit? (qa-mac-d)"),
                     })
            {
                var named = ChatTranscript.ParseAskForm(screen);
                Check($"a named session's form reads as a form ({name})",
                    named is not null && named.Prompt.Options.Count == 4 && named.Prompt.Title == want,
                    named?.Prompt.Title ?? "null");
                Check($"…and its screen as a dialog ({name})", PaneScreen.Classify(screen) == PaneReading.Dialog);
            }
            // CB-406: an agent team's lead, its pane cut to 35 columns by the
            // teammate's split. The form reads exactly as it does full width,
            // and an answer typed into "Type something." reads back whole even
            // where Claude Code wrapped a word that would have ended at the edge.
            var teamForm = ChatTranscript.ParseAskForm(PaneFixtures.TeamLeadNarrowForm);
            Check("a team lead's form in a 35-column pane reads as its five options",
                teamForm is not null && teamForm.Prompt.Title == "Which colour?" && teamForm.Prompt.Options.Count == 5
                && teamForm.FreeTextKey == "4",
                teamForm?.Prompt.Title ?? "null");
            var typedRow = ChatTranscript.ParseDialog(PaneFixtures.TeamLeadNarrowFreeTextTyped)?.Options.FirstOrDefault(o => o.Key == "4");
            Check("…and a long typed answer wrapped over four rows reads back whole",
                typedRow?.Label == "my own answer and this is a much longer reply that will not fit on one row of a narrow pane",
                typedRow?.Label ?? "null");

            // CB-406: the free-text row with text in it reads as being edited;
            // the same form untouched, or with the cursor on an empty
            // "Type something.", does not.
            Check("a form with text typed in its free-text row is being edited",
                ChatTranscript.ParseAskForm(PaneFixtures.TeamLeadNarrowFreeTextTyped) is { } editing
                && ChatTranscript.IsEditingFreeText(editing));
            Check("…and the untouched form is not",
                ChatTranscript.ParseAskForm(PaneFixtures.TeamLeadNarrowForm) is { } untouched
                && !ChatTranscript.IsEditingFreeText(untouched));

            // QA round 2: no real form reads as being edited unless text is in
            // its free-text row. Swept over every capture here, so a new
            // fixture is held to it too: of the forms, only the two typed-text
            // captures qualify (four multi-selects among the rest, cursor on
            // various rows, all with "Type something" still drawn).
            var editingForms = typeof(PaneFixtures)
                .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                .Where(f => f.GetValue(null) is string text && ChatTranscript.ParseAskForm(text) is { } f2 && ChatTranscript.IsEditingFreeText(f2))
                .Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
            Check("only the typed-text captures read as a free-text row being edited",
                editingForms.SequenceEqual(new[] { "QaFreeTextTyped", "QaTeamLeadShortPaneTyped", "TeamLeadNarrowFreeTextTyped" }),
                string.Join(",", editingForms));

            // QA's real 35x23 capture: the four-row answer reads back whole. The
            // old wrap test (no slack) cut it after "answer that wraps over" —
            // 27 + 1 + "several" ends at 35 — which is the type-failed QA saw.
            var qaRow = ChatTranscript.ParseDialog(PaneFixtures.QaTeamLeadShortPaneTyped)?.Options.FirstOrDefault(o => o.Key == "3")?.Label;
            Check("QA's 35x23 team-lead capture reads its typed row back whole",
                qaRow == "QA test, ignore: a long peer answer that wraps over several rows of the narrow pane", qaRow ?? "null");

            // QA round 1: the wrap test's boundary, on the real capture with only
            // the continuation's first word resized. The line above is 28 wide
            // on a 35-wide screen: a word of 5 would have fitted with room to
            // spare (34), so it is not a wrap; 6 ends exactly at the edge (35),
            // which Claude Code wraps; 7 runs past it (36).
            foreach (var (word, joined) in new[] { ("narro", false), ("narrow", true), ("narrowe", true) })
            {
                var screen = PaneFixtures.TeamLeadNarrowFreeTextTyped.Replace("     narrow pane", "     " + word + " pane");
                var row = ChatTranscript.ParseDialog(screen)?.Options.FirstOrDefault(o => o.Key == "4")?.Label ?? "";
                Check($"a continuation whose first word ends at {28 + 1 + word.Length} of 35 is {(joined ? "" : "not ")}joined",
                    row.EndsWith(word + " pane", StringComparison.Ordinal) == joined, row);
            }

            Check("the cut-off border really is a pure rule on the last line",
                ChatTranscript.IsHorizontalRule(PaneFixtures.MacNamedFormClippedName.TrimEnd().Split('\n')[^1].Trim()));

            // A bare trailing rule is still the input box everywhere else: with
            // no footer hint above it, or with something drawn below it.
            Check("a numbered list over a trailing rule with no footer hint is not a dialog",
                ChatTranscript.ParseDialog("""
                     Pick one
                     ❯ 1. Yes
                       2. No
                    ────────────────────────────────────────
                    """) is null);
            Check("a rule after the footer with a line under it is not a border",
                ChatTranscript.ParseDialog("""
                     Pick one
                     ❯ 1. Yes
                       2. No
                    Enter to select · Esc to cancel
                    ────────────────────────────────────────
                    ❯
                    """) is null);

            // Counting drawn lines widens the window only over blanks: a
            // /permissions tab, a prose list above a live box, and a prompt keep
            // their readings with blank rows and a titled rule under them.
            var spacer = string.Concat(Enumerable.Repeat("\n", 25)) + "──────────────────────────────── qa ─";
            // The titled rule carries letters, so it is not an input box and the pane still
            // reads as a pane to leave (CB-400), never as a numbered dialog or a prompt.
            Check("/permissions over blank rows and a bottom rule is still not a numbered dialog",
                ChatTranscript.ParseDialog(PaneFixtures.PermissionsAllow + spacer) is { Body: not null }
                && PaneScreen.Classify(PaneFixtures.PermissionsAllow + spacer) == PaneReading.Dialog);
            Check("the window holds thirty drawn lines, not thirty rows",
                ChatTranscript.WindowStart(Enumerable.Repeat("x", 40).Concat(Enumerable.Repeat("", 50)).ToArray()) == 10
                && ChatTranscript.WindowStart(new[] { "a", "", "b" }) == 0);

            // CRLF: a screen captured or pasted on Windows ends its lines with
            // \r\n. ScreenLines strips \r, so every real capture reads exactly as
            // its LF original does — form, dialog, prompt or nothing.
            foreach (var (name, screen) in new[]
                     {
                         ("live form", PaneFixtures.MiniAskForm), ("named form", PaneFixtures.MacNamedForm),
                         ("bottom rule form", PaneFixtures.MiniFormTitledRuleAtBottom),
                         ("tall pane form", PaneFixtures.MacLiveFormTallPane), ("exit dialog", PaneFixtures.MiniExitDialog),
                         ("prompt", PaneFixtures.MacPromptAfterEsc), ("titled prompt", PaneFixtures.MiniUpdateLinePrompt),
                         ("/permissions", PaneFixtures.PermissionsAllow), ("review", PaneFixtures.QaReview),
                     })
            {
                var lf = screen.Replace("\r\n", "\n");
                var crlf = lf.Replace("\n", "\r\n");
                Check($"CRLF reads as LF does ({name}): classifier", PaneScreen.Read(crlf) == PaneScreen.Read(lf),
                    $"{PaneScreen.Read(crlf)} vs {PaneScreen.Read(lf)}");
                Check($"CRLF reads as LF does ({name}): dialog",
                    ChatTranscript.ParseDialog(crlf)?.Options.Select(o => o.Key + o.Label).SequenceEqual(
                        ChatTranscript.ParseDialog(lf)?.Options.Select(o => o.Key + o.Label) ?? Array.Empty<string>())
                    ?? ChatTranscript.ParseDialog(lf) is null);
                Check($"CRLF reads as LF does ({name}): form",
                    ChatTranscript.ParseAskForm(crlf)?.Prompt.Title == ChatTranscript.ParseAskForm(lf)?.Prompt.Title);
            }
            Check("CRLF lines carry no trailing carriage return", ChatTranscript.ScreenLines("a\r\nb\r\n").SequenceEqual(new[] { "a", "b" }));

            // A cleared session in a 45-row pane, measured: the box is pinned to
            // the bottom, so a prompt never had blank rows below it.
            Check("a /clear'ed session in a tall pane is a prompt",
                PaneScreen.Read(PaneFixtures.MacClearedPrompt) == (PaneReading.Prompt, "prompt"),
                PaneScreen.Read(PaneFixtures.MacClearedPrompt).ToString());

            Check("ScreenLines drops only trailing blank rows",
                ChatTranscript.ScreenLines("a\r\n\nb\n  \n\n").SequenceEqual(new[] { "a", "", "b" }));
            Check("ScreenLines keeps a screen with no trailing blanks whole",
                ChatTranscript.ScreenLines("a\nb").SequenceEqual(new[] { "a", "b" }));
            Check("ScreenLines of an all-blank screen is empty",
                ChatTranscript.ScreenLines("\n \n").Length == 0);

            // Whatever the parser makes of /permissions, none of it is a prompt.
            foreach (var (name, screen) in new[]
                     {
                         ("Allow", PaneFixtures.PermissionsAllow), ("Ask", PaneFixtures.PermissionsAsk),
                         ("Deny", PaneFixtures.PermissionsDeny), ("Auto mode", PaneFixtures.PermissionsAutoMode),
                         ("Workspace", PaneFixtures.PermissionsWorkspace),
                         ("Recently blocked (empty)", PaneFixtures.PermissionsRecentlyBlockedEmpty),
                         ("Recently blocked (populated, stripped)", PaneFixtures.MiniRecentlyBlockedPopulatedStripped),
                     })
                Check($"/permissions {name} is not a prompt", PaneScreen.Classify(screen) != PaneReading.Prompt,
                    PaneScreen.Classify(screen).ToString());

            Check("a selected option is not a prompt, even with a rule under it",
                PaneScreen.Classify("""
                    ❯ 1. Yes
                    ────────────────────────────────────────────────────────────────────
                    """) == PaneReading.Unknown);
            Check("a prompt mark with no box edge below it is unknown",
                PaneScreen.Classify("""
                    ❯ 

                    nothing here



                    ────────────────────────────────────────────────────────────────────
                    """) == PaneReading.Unknown);
            Check("a prompt that scrolled out of the window is unknown",
                PaneScreen.Classify("❯ \n" + "────────────────────────────────────────\n"
                                    + string.Concat(Enumerable.Repeat("output\n", 40))) == PaneReading.Unknown);
            Check("no screen is unknown", PaneScreen.Classify(null) == PaneReading.Unknown);
            Check("an empty screen is unknown", PaneScreen.Classify("") == PaneReading.Unknown);
            Check("whitespace is unknown", PaneScreen.Classify(" \n \n") == PaneReading.Unknown);

            return failures;

            static string Head(string s)
            {
                var line = s.Split('\n')[0];
                return line.Length > 40 ? line[..40] + "…" : line;
            }
        }
    }
}
