using Orbweaver;

namespace Orbweaver.Tests;

// CB-554 reopened: real `tmux capture-pane -p` output of one Claude Code 2.1.346 session, 100
// columns, captured 2026-12-13 at every height from 1 to 7 rows. Keys are "<screen>-h<rows>":
// idle (fresh prompt), idle-list (after a turn whose reply says "Press enter to continue or esc
// to close.", the control for prose that looks like a hint), dlg-<slash command> with that
// dialog open, and dlg-permission with a real Bash permission prompt up.
internal static class ShortScreenFixtures
{
    private static string Lf(string s) => s.Replace("\r\n", "\n");

    internal static readonly IReadOnlyDictionary<string, string> Screens = new Dictionary<string, string>
    {
        ["dlg-config-h1"] = Lf("""""
  ⌕ Search settings…
"""""),
        ["dlg-config-h2"] = Lf("""""

  ⎿  Kept model as Opus 5.5
"""""),
        ["dlg-config-h3"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
"""""),
        ["dlg-config-h4"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Settings  Status   Config   Usage   Stats                                                        ↓
"""""),
        ["dlg-config-h5"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Settings  Status   Config   Usage   Stats
                                                                                                   ↓
"""""),
        ["dlg-config-h6"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Settings  Status   Config   Usage   Stats

  ⌕ Search settings…                                                                               ↓
"""""),
        ["dlg-config-h7"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Settings  Status   Config   Usage   Stats

  ⌕ Search settings…
                                                                                                   ↓
"""""),
        ["dlg-mobile-h1"] = Lf("""""
  Find this session in the Code tab of the Claude app
"""""),
        ["dlg-mobile-h2"] = Lf("""""

  ⎿  Kept model as Opus 5.5
"""""),
        ["dlg-mobile-h3"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
"""""),
        ["dlg-mobile-h4"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Get the Claude app on your phone                                                                 ↓
"""""),
        ["dlg-mobile-h5"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Get the Claude app on your phone
                                                                                                   ↓
"""""),
        ["dlg-mobile-h6"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Get the Claude app on your phone

  Scan the QR code, or visit claude.ai/mobile                                                      ↓
"""""),
        ["dlg-mobile-h7"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Get the Claude app on your phone

  Scan the QR code, or visit claude.ai/mobile
  esc to close                                                                                     ↓
"""""),
        ["dlg-model-h1"] = Lf("""""
  ❯ 2.  Opus 5.5 ✔             For complex work and everyday tasks
"""""),
        ["dlg-model-h2"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
"""""),
        ["dlg-model-h3"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
"""""),
        ["dlg-model-h4"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Select model                                                                                     ↓
"""""),
        ["dlg-model-h5"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Select model
  Your pick is the default for new sessions. For other models, use --model.                        ↓
"""""),
        ["dlg-model-h6"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Select model
  Your pick is the default for new sessions. For other models, use --model.
    ↑ 1 more                                                                                       ↓
"""""),
        ["dlg-model-h7"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Select model
  Your pick is the default for new sessions. For other models, use --model.
    ↑ 1 more
  ❯ 2.  Opus 5.5 ✔             For complex work and everyday tasks                                 ↓
"""""),
        ["dlg-permission-h1"] = Lf("""""
 ❯ 1. Yes
"""""),
        ["dlg-permission-h2"] = Lf("""""
 tab to amend · ctrl+x r to report unwanted prompt · esc to cancel
 ↑ 11 more lines
"""""),
        ["dlg-permission-h3"] = Lf("""""
 ❯ 1. Yes
 ↑ 9 more lines
 tab to amend · ctrl+x r to report unwanted prompt · esc to cancel
"""""),
        ["dlg-permission-h4"] = Lf("""""
 Do you want to proceed?
 ❯ 1. Yes
 ↑ 8 more lines
 tab to amend · ctrl+x r to report unwanted prompt · esc to cancel
"""""),
        ["dlg-permission-h5"] = Lf("""""

 Do you want to proceed?
 ❯ 1. Yes
 ↑ 7 more lines
 tab to amend · ctrl+x r to report unwanted prompt · esc to cancel
"""""),
        ["dlg-permission-h6"] = Lf("""""
╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌

 Do you want to proceed?
 ❯ 1. Yes
 ↑ 6 more lines
 tab to amend · ctrl+x r to report unwanted prompt · esc to cancel
"""""),
        ["dlg-permission-h7"] = Lf("""""
 touch zz2
╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌

 Do you want to proceed?
 ❯ 1. Yes
 ↑ 5 more lines
 tab to amend · ctrl+x r to report unwanted prompt · esc to cancel
"""""),
        ["dlg-permissions-h1"] = Lf("""""
  Permissions  Recently blocked   Allow   Ask   Deny   Auto mode   Workspace
"""""),
        ["dlg-permissions-h2"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
"""""),
        ["dlg-permissions-h3"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
"""""),
        ["dlg-permissions-h4"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Permissions  Recently blocked   Allow   Ask   Deny   Auto mode   Workspace                       ↓
"""""),
        ["dlg-permissions-h5"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Permissions  Recently blocked   Allow   Ask   Deny   Auto mode   Workspace
                                                                                                   ↓
"""""),
        ["dlg-permissions-h6"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Permissions  Recently blocked   Allow   Ask   Deny   Auto mode   Workspace

  Claude Code won't ask before using allowed tools.                                                ↓
"""""),
        ["dlg-permissions-h7"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Permissions  Recently blocked   Allow   Ask   Deny   Auto mode   Workspace

  Claude Code won't ask before using allowed tools.
                                                                                                   ↓
"""""),
        ["dlg-status-h1"] = Lf("""""
  Settings  Status   Config   Usage   Stats
"""""),
        ["dlg-status-h2"] = Lf("""""

  ⎿  Kept model as Opus 5.5
"""""),
        ["dlg-status-h3"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
"""""),
        ["dlg-status-h4"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Settings  Status   Config   Usage   Stats                                                        ↓
"""""),
        ["dlg-status-h5"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Settings  Status   Config   Usage   Stats
                                                                                                   ↓
"""""),
        ["dlg-status-h6"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Settings  Status   Config   Usage   Stats

  Version:           2.1.346                                                                       ↓
"""""),
        ["dlg-status-h7"] = Lf("""""

  ⎿  Kept model as Opus 5.5
▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔
  Settings  Status   Config   Usage   Stats

  Version:           2.1.346
  Session name:      /rename to add a name                                                         ↓
"""""),
        ["idle-h1"] = Lf("""""
❯ Try "fix typecheck errors"
"""""),
        ["idle-h2"] = Lf("""""

  tmux focus-events off · add 'set -g focus-events on' to ~/.tmux.conf and reattach for focus tra…
"""""),
        ["idle-h3"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew
"""""),
        ["idle-h4"] = Lf("""""

⚠ Your login expires in 3 days · run /login to renew

────────────────────────────────────────────────────────────────────────────────────────────────────
"""""),
        ["idle-h5"] = Lf("""""
 ▝▝   ▝▝   ~/work · /rc

⚠ Your login expires in 3 days · run /login to renew

────────────────────────────────────────────────────────────────────────────────────────────────────
"""""),
        ["idle-h6"] = Lf("""""
 ▝▝   ▝▝   ~/work · /rc

⚠ Your login expires in 3 days · run /login to renew

────────────────────────────────────────────────────────────────────────────────────────────────────
❯ Try "fix typecheck errors"
"""""),
        ["idle-h7"] = Lf("""""
▝▜██████▀  Opus 5.5 with medium effort · Claude Team
 ▝▝   ▝▝   ~/work · /rc

⚠ Your login expires in 3 days · run /login to renew

────────────────────────────────────────────────────────────────────────────────────────────────────
❯ Try "fix typecheck errors"
"""""),
        ["idle-list-h1"] = Lf("""""
❯ 
"""""),
        ["idle-list-h2"] = Lf("""""
❯ 
"""""),
        ["idle-list-h3"] = Lf("""""

✻ Brewed for 2s · done 1:01 PM
"""""),
        ["idle-list-h4"] = Lf("""""

✻ Brewed for 2s · done 1:01 PM

────────────────────────────────────────────────────────────────────────────────────────────────────
"""""),
        ["idle-list-h5"] = Lf("""""


✻ Brewed for 2s · done 1:01 PM

────────────────────────────────────────────────────────────────────────────────────────────────────
"""""),
        ["idle-list-h6"] = Lf("""""


✻ Brewed for 2s · done 1:01 PM

────────────────────────────────────────────────────────────────────────────────────────────────────
❯ 
"""""),
        ["idle-list-h7"] = Lf("""""

  Press enter to continue or esc to close.

✻ Brewed for 2s · done 1:01 PM

────────────────────────────────────────────────────────────────────────────────────────────────────
❯ 
"""""),
    };
}
